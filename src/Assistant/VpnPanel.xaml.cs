using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Assistant.Services;

namespace Assistant;

public partial class VpnPanel : UserControl
{
    private readonly VpnSubscriptionStore _store = new();
    private readonly VpnSubscriptionLoader _loader = new();
    private readonly IVpnEngine _engine = new VpnEngineService();
    private readonly List<VpnSubscription> _subscriptions = new();
    private bool _isRefreshing;
    private bool _isConnecting;
    private bool _isDisconnecting;
    private bool _isInitializingSettings = true;
    private bool _autoConnectAttempted;
    private DateTimeOffset? _connectedAt;
    private readonly DispatcherTimer _connectionTimer = new() { Interval = TimeSpan.FromSeconds(1) };

    public VpnPanel()
    {
        InitializeComponent();
        var vpnSettings = VpnSettingsStore.Load();
        DnsProfileCombo.SelectedValue = vpnSettings.DnsProfile;
        AutoReconnectCheckBox.IsChecked = vpnSettings.AutoReconnect;
        AutoConnectCheckBox.IsChecked = vpnSettings.AutoConnect;
        if (DnsProfileCombo.SelectedValue is null)
            DnsProfileCombo.SelectedIndex = 1;
        _isInitializingSettings = false;
        _engine.StatusChanged += Engine_StatusChanged;
        _connectionTimer.Tick += (_, _) => UpdateConnectionTimer();
        LoadSubscriptions();
    }

    private bool _shutdownStarted;

    public async Task ShutdownAsync()
    {
        if (_shutdownStarted)
            return;

        _shutdownStarted = true;
        _connectionTimer.Stop();
        _engine.StatusChanged -= Engine_StatusChanged;
        await _engine.DisposeAsync();
    }

    private void OpenVpnSettings_Click(object sender, RoutedEventArgs e)
    {
        VpnSettingsView.Visibility = Visibility.Visible;
    }

    private void CloseVpnSettings_Click(object sender, RoutedEventArgs e)
    {
        VpnSettingsView.Visibility = Visibility.Collapsed;
    }

    private void AutoReconnect_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializingSettings)
            return;

        try
        {
            var current = VpnSettingsStore.Load();
            var enabled = AutoReconnectCheckBox.IsChecked == true;
            VpnSettingsStore.Save(current with { AutoReconnect = enabled });
            if (!enabled)
                _engine.CancelPendingReconnect();
        }
        catch
        {
            AutoReconnectCheckBox.IsChecked = VpnSettingsStore.Load().AutoReconnect;
            DnsSettingsStatusText.Text = "Не удалось сохранить настройку автоподключения.";
        }
    }
    private void AutoConnect_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializingSettings)
            return;

        try
        {
            var current = VpnSettingsStore.Load();
            VpnSettingsStore.Save(current with { AutoConnect = AutoConnectCheckBox.IsChecked == true });
            DnsSettingsStatusText.Text = AutoConnectCheckBox.IsChecked == true
                ? "Автоподключение включено. При запуске будет восстановлен последний выбранный сервер."
                : "Автоподключение отключено.";
        }
        catch
        {
            AutoConnectCheckBox.IsChecked = VpnSettingsStore.Load().AutoConnect;
            DnsSettingsStatusText.Text = "Не удалось сохранить настройку автоподключения.";
        }
    }

    public async Task StartupAsync()
    {
        // The welcome animation can complete after the window has started shutting down.
        // Never initiate an auto-connect attempt after the VPN engine has been disposed.
        if (_shutdownStarted || _autoConnectAttempted)
            return;

        _autoConnectAttempted = true;
        var settings = VpnSettingsStore.Load();
        if (!settings.AutoConnect)
            return;

        if (settings.LastServerSubscriptionId is not { } subscriptionId ||
            string.IsNullOrWhiteSpace(settings.LastServerFingerprint))
        {
            ConnectionStatusText.Text = "Автоподключение включено. Сначала выберите сервер на экране VPN.";
            return;
        }

        var server = VpnServerIdentity.FindServer(
            _subscriptions, subscriptionId, settings.LastServerFingerprint);
        if (server is null)
        {
            ConnectionStatusText.Text = "Последний VPN-сервер больше не найден. Выберите сервер заново.";
            return;
        }

        SubscriptionsList.SelectedItem = _subscriptions.First(item => item.Id == subscriptionId);
        ServersList.SelectedItem = server;
        await ConnectToServerAsync(server);
    }


    private void DnsProfileCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializingSettings)
            return;

        if (DnsProfileCombo.SelectedItem is not ComboBoxItem { Tag: string profile })
            return;

        try
        {
            var current = VpnSettingsStore.Load();
            VpnSettingsStore.Save(current with { DnsProfile = profile });
            DnsSettingsStatusText.Text = _engine.IsConnected
                ? "DNS сохранён. Новая настройка применится после переподключения."
                : "Настройка DNS сохранена и будет применена при подключении.";
        }
        catch
        {
            // Keep the control aligned with the persisted value when a write fails.
            DnsProfileCombo.SelectedValue = VpnSettingsStore.Load().DnsProfile;
            DnsSettingsStatusText.Text = "Не удалось сохранить DNS-настройку. Восстановлено предыдущее значение.";
        }
    }

    private void LoadSubscriptions()
    {
        try
        {
            _subscriptions.Clear();
            _subscriptions.AddRange(_store.Load());
            RefreshList();
            SubscriptionStatusText.Text = string.Empty;
        }
        catch
        {
            SubscriptionStatusText.Text =
                "Не удалось открыть локальное хранилище VPN. Проверьте доступ к файлам приложения.";
        }
    }

    private void RefreshList()
    {
        var selectedId = (SubscriptionsList.SelectedItem as VpnSubscription)?.Id;
        SubscriptionsList.ItemsSource = null;
        SubscriptionsList.ItemsSource = _subscriptions.ToList();
        EmptySubscriptionsText.Visibility = _subscriptions.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (selectedId is { } id)
            SubscriptionsList.SelectedItem = _subscriptions.FirstOrDefault(item => item.Id == id);
        if (SubscriptionsList.SelectedItem is null)
        {
            ServersList.ItemsSource = null;
            EmptyServersText.Visibility = Visibility.Visible;
            SelectedServerText.Text = string.Empty;
        }
    }

    private void SubscriptionsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var subscription = SubscriptionsList.SelectedItem as VpnSubscription;
        var servers = subscription?.Servers ?? Array.Empty<VpnServer>();
        ServersList.ItemsSource = servers;
        EmptyServersText.Visibility = servers.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        EmptyServersText.Text = subscription is null
            ? "Выберите подписку выше."
            : "Для этой подписки серверы пока не загружены.";
        SelectedServerText.Text = string.Empty;
        UpdateConnectionControls();
    }

    private void ServersList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ServersList.SelectedItem is VpnServer server)
        {
            SelectedServerText.Text = $"Выбран сервер: {server.DisplayName}.";
            SelectedServerSummaryText.Text = server.DisplayName;
            try
            {
                if (Guid.TryParse(server.SourceSubscriptionId, out var subscriptionId))
                {
                    var current = VpnSettingsStore.Load();
                    VpnSettingsStore.Save(current with
                    {
                        LastServerSubscriptionId = subscriptionId,
                        LastServerFingerprint = VpnServerIdentity.CreateFingerprint(server.Address)
                    });
                }
            }
            catch
            {
                DnsSettingsStatusText.Text = "Не удалось сохранить выбранный VPN-сервер.";
            }
        }
        else
        {
            SelectedServerText.Text = string.Empty;
            SelectedServerSummaryText.Text = "Сервер не выбран";
        }

        UpdateConnectionControls();
    }

    private async void ConnectVpn_Click(object sender, RoutedEventArgs e)    {
        if (_isDisconnecting)
            return;

        // The power button becomes a cancellation control while connection preparation
        // is in progress (including package download and the UAC broker handshake).
        if (_isConnecting || _engine.IsConnected)
        {
            await DisconnectVpnAsync();
            return;
        }

        if (ServersList.SelectedItem is not VpnServer server)
            return;

        await ConnectToServerAsync(server);
    }

    private async Task ConnectToServerAsync(VpnServer server)
    {
        if (_isConnecting || _engine.IsConnected)
            return;

        _isConnecting = true;
        UpdateConnectionControls();
        ConnectionStatusText.Text = "Подключаю VPN…";

        try
        {
            await _engine.ConnectAsync(server);

            // The broker monitor can observe an immediate process exit just before
            // ConnectAsync returns. Do not start a stale connection timer if that
            // disconnect notification was already processed on the UI dispatcher.
            if (!_engine.IsConnected)
            {
                _connectionTimer.Stop();
                _connectedAt = null;
                ConnectionElapsedText.Text = string.Empty;
                if (ConnectionStatusText.Text == "Подключаю VPN…")
                    ConnectionStatusText.Text = "VPN-соединение завершено до подтверждения подключения.";
                return;
            }

            _connectedAt = DateTimeOffset.UtcNow;
            _connectionTimer.Start();
            UpdateConnectionTimer();
            // Keep the detailed status emitted by the engine (including unverified connectivity).
        }
        catch (OperationCanceledException)
        {
            ConnectionStatusText.Text = "Подключение отменено.";
        }
        catch (Exception exception)
        {
            ConnectionStatusText.Text = exception.Message;
        }
        finally
        {
            _isConnecting = false;
            UpdateConnectionControls();
        }
    }

    private async void DisconnectVpn_Click(object sender, RoutedEventArgs e) =>
        await DisconnectVpnAsync();

    private async Task DisconnectVpnAsync()
    {
        if (_isDisconnecting)
            return;

        _isDisconnecting = true;
        UpdateConnectionControls();
        try
        {
            // DisconnectAsync also cancels an in-flight ConnectAsync preparation.
            await _engine.DisconnectAsync();
            ConnectionStatusText.Text = "Не подключено";
        }
        catch
        {
            ConnectionStatusText.Text = "Не удалось корректно отключить VPN.";
        }
        finally
        {
            _connectionTimer.Stop();
            _connectedAt = null;
            ConnectionElapsedText.Text = string.Empty;
            _isDisconnecting = false;
            UpdateConnectionControls();
        }
    }

    private void UpdateConnectionTimer()
    {
        if (_connectedAt is not { } started)
            return;

        var elapsed = DateTimeOffset.UtcNow - started;
        ConnectionElapsedText.Text = $"Время подключения  {elapsed:hh\\:mm\\:ss}";
    }

    private void Engine_StatusChanged(string status)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.InvokeAsync(() => Engine_StatusChanged(status));
            return;
        }

        ConnectionStatusText.Text = status;
        if (!_engine.IsConnected && _connectedAt is not null)
        {
            _connectionTimer.Stop();
            _connectedAt = null;
            ConnectionElapsedText.Text = string.Empty;
        }
        else if (_engine.IsConnected &&
                 status.Contains("VPN подключён", StringComparison.OrdinalIgnoreCase) &&
                 _connectedAt is null)
        {
            _connectedAt = DateTimeOffset.UtcNow;
            _connectionTimer.Start();
            UpdateConnectionTimer();
        }
        UpdateConnectionControls();
    }

    private void UpdateConnectionControls()
    {
        var connected = _engine.IsConnected;
        ConnectVpnButton.Content = _isDisconnecting
            ? "ОТКЛЮЧЕНИЕ"            : _isConnecting
                ? "ОТМЕНИТЬ"
                : connected ? "ОТКЛЮЧИТЬ" : "ПОДКЛЮЧИТЬ";
        ConnectVpnButton.Background = connected || _isConnecting
            ? new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(54, 25, 76))
            : new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(36, 19, 58));
        ConnectVpnButton.ToolTip = _isConnecting
            ? "Отменить подключение"
            : connected ? "Отключить VPN" : "Подключить VPN";
        ConnectVpnButton.IsEnabled = !_isDisconnecting &&
            (_isConnecting || connected ||
             (!_isRefreshing && ServersList.SelectedItem is VpnServer));
        DisconnectVpnButton.IsEnabled = connected && !_isConnecting && !_isDisconnecting;
    }

    private async void AddSubscription_Click(object sender, RoutedEventArgs e)
    {
        if (_isRefreshing)
            return;

        var value = SubscriptionInput.Text.Trim().Trim('\uFEFF');
        if (string.IsNullOrWhiteSpace(value))
        {
            SubscriptionStatusText.Text = "Вставьте ссылку или конфигурацию VPN.";
            return;
        }

        try
        {
            VpnSubscriptionLoader.ValidateInputSize(value);
        }
        catch (InvalidOperationException exception)
        {
            SubscriptionStatusText.Text = exception.Message;
            return;
        }

        var isInlineConfig = LooksLikeConfigContent(value);
        Uri? uri = null;
        var hasUri = !isInlineConfig && Uri.TryCreate(value, UriKind.Absolute, out uri);
        var scheme = hasUri ? uri!.Scheme.ToLowerInvariant() : string.Empty;
        var isBase64Feed = !hasUri && !isInlineConfig && IsBase64Feed(value);

        if (!isInlineConfig && !isBase64Feed &&
            (!hasUri || !VpnSubscriptionLoader.IsSupportedInputScheme(scheme) ||
             (scheme == "https" && string.IsNullOrWhiteSpace(uri!.Host)) ||
             (scheme is "happ" or "v2raytun" && string.IsNullOrWhiteSpace(uri!.Host))))
        {
            SubscriptionStatusText.Text =
                "Поддерживаются HTTPS-подписки, HAPP crypt, v2rayTun crypt/import, VLESS, VMess, Trojan, Shadowsocks, Hysteria2, TUIC, sing-box JSON и Clash YAML.";
            return;
        }

        if (_subscriptions.Any(item =>
                string.Equals(item.Address, value, StringComparison.Ordinal)))
        {
            SubscriptionStatusText.Text = "Эта подписка уже добавлена.";
            return;
        }

        var isUrl = scheme == "https";
        var format = isInlineConfig
            ? value.TrimStart().StartsWith("{", StringComparison.Ordinal)
                ? "sing-box JSON"
                : "Clash YAML"
            : isBase64Feed
                ? "Base64 · подписка"
                : scheme switch
                {
                    "vless" => "VLESS · отдельный сервер",
                    "vmess" => "VMess · отдельный сервер",
                    "trojan" => "Trojan · отдельный сервер",
                    "ss" => "Shadowsocks · отдельный сервер",
                    "hysteria2" or "hy2" => "Hysteria2 · отдельный сервер",
                    "tuic" => "TUIC · отдельный сервер",
                    "happ" => "HAPP · зашифрованная подписка",
                    "v2raytun" => "v2rayTun · зашифрованная подписка",
                    _ => "HTTPS · подписка"
                };

        var name = isUrl || isBase64Feed || isInlineConfig
            ? "VPN-подписка " + (_subscriptions.Count + 1)
            : scheme is "vmess" or "ss" || string.IsNullOrWhiteSpace(uri?.Host)
                ? scheme.ToUpperInvariant() + " сервер"
                : scheme.ToUpperInvariant() + " · " + uri!.Host;

        var subscription = new VpnSubscription(
            Guid.NewGuid(), name, value, format, DateTimeOffset.UtcNow);

        _subscriptions.Add(subscription);
        try
        {
            _store.Save(_subscriptions);
        }
        catch
        {
            _subscriptions.Remove(subscription);
            SubscriptionStatusText.Text = "Не удалось сохранить подписку в защищённом локальном хранилище.";
            return;
        }

        SubscriptionInput.Clear();
        RefreshList();
        SubscriptionsList.SelectedItem = subscription;

        _isRefreshing = true;
        SetBusy(true, isUrl || isBase64Feed || isInlineConfig
            ? "Обрабатываю конфигурацию…"
            : "Проверяю сервер…");
        try
        {
            var servers = await _loader.LoadAsync(subscription);
            var updated = subscription with
            {
                Servers = servers,                LastUpdatedAt = DateTimeOffset.UtcNow
            };
            ReplaceSubscription(updated);
            _store.Save(_subscriptions);
            RefreshList();
            SubscriptionStatusText.Text = $"Подписка добавлена. Найдено серверов: {servers.Count}.";
        }
        catch (OperationCanceledException)
        {
            SubscriptionStatusText.Text = "Загрузка отменена.";
        }
        catch (HttpRequestException)
        {
            SubscriptionStatusText.Text =
                "Подписка сохранена, но сервер не ответил. Проверьте адрес и интернет, затем попробуйте обновить.";
        }
        catch (InvalidOperationException exception)
        {
            SubscriptionStatusText.Text = "Подписка сохранена. " + exception.Message;
        }
        catch (NotSupportedException exception)
        {
            SubscriptionStatusText.Text = "Подписка сохранена. " + exception.Message;
        }
        catch
        {
            SubscriptionStatusText.Text =
                "Подписка сохранена, но обработать её не удалось. Попробуйте обновить позже.";
        }
        finally
        {
            _isRefreshing = false;
            SetBusy(false, string.Empty);
            RefreshList();
        }
    }

    private static bool LooksLikeConfigContent(string value)
    {
        var candidate = value.Trim().Trim('\uFEFF');
        if (candidate.StartsWith("{", StringComparison.Ordinal))
            return true;

        return candidate.Split(new[] { '\r', '\n' },
                StringSplitOptions.RemoveEmptyEntries)
            .Any(line => !char.IsWhiteSpace(line[0]) &&
                         line.StartsWith("proxies:", StringComparison.Ordinal));
    }

    private static bool IsBase64Feed(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Contains("://", StringComparison.Ordinal))
            return false;

        try
        {
            var normalized = value.Trim().Replace('-', '+').Replace('_', '/');
            normalized = normalized.TrimEnd('=');
            normalized = normalized.PadRight(
                normalized.Length + ((4 - normalized.Length % 4) % 4), '=');
            var decoded = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(normalized));
            return LooksLikeConfigContent(decoded) ||
                   new[]
                   {
                       "vless://", "vmess://", "trojan://", "ss://",
                       "hysteria2://", "hy2://", "tuic://"
                   }.Any(prefix => decoded.Contains(prefix, StringComparison.OrdinalIgnoreCase));
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private async void RefreshSubscriptions_Click(object sender, RoutedEventArgs e)
    {
        if (_isRefreshing || _subscriptions.Count == 0)
            return;

        _isRefreshing = true;
        SetBusy(true, "Обновляю подписки…");
        var updatedCount = 0;
        var failedCount = 0;
        var selectedSubscriptionId = (SubscriptionsList.SelectedItem as VpnSubscription)?.Id;
        var selectedServerFingerprint = (ServersList.SelectedItem as VpnServer) is { } selectedServer
            ? VpnServerIdentity.CreateFingerprint(selectedServer.Address)
            : null;

        try
        {
            var refreshedSubscriptions = _subscriptions.ToList();
            var refreshedServerSets = new List<(Guid SubscriptionId, IReadOnlyList<VpnServer> Servers)>();

            for (var index = 0; index < refreshedSubscriptions.Count; index++)
            {
                var current = refreshedSubscriptions[index];
                try
                {
                    var servers = await _loader.LoadAsync(current);
                    refreshedSubscriptions[index] = current with
                    {
                        Servers = servers,
                        LastUpdatedAt = DateTimeOffset.UtcNow
                    };
                    refreshedServerSets.Add((current.Id, servers));
                    updatedCount++;
                }
                catch
                {
                    failedCount++;
                }
            }

            // Persist first. If saving fails, keep the previous in-memory list and reconnect target.
            _store.Save(refreshedSubscriptions);
            _subscriptions.Clear();
            _subscriptions.AddRange(refreshedSubscriptions);

            // A successful refresh can remove the currently selected endpoint even when
            // the subscription itself remains. Reconcile only after persistence succeeds.
            foreach (var refreshed in refreshedServerSets)
                _engine.ReconcileSubscriptionServers(refreshed.SubscriptionId, refreshed.Servers);

            RefreshList();
            if (selectedSubscriptionId is { } selectedId &&
                selectedServerFingerprint is not null)
            {
                ServersList.SelectedItem = VpnServerIdentity.FindServer(
                    _subscriptions, selectedId, selectedServerFingerprint);
            }

            SubscriptionStatusText.Text = failedCount == 0
                ? $"Обновление завершено. Обработано подписок: {updatedCount}."
                : $"Обновлено: {updatedCount}. Не удалось обновить: {failedCount}. Старые серверы сохранены.";
        }
        catch
        {
            SubscriptionStatusText.Text = "Не удалось сохранить результат обновления.";
        }
        finally
        {
            _isRefreshing = false;
            SetBusy(false, string.Empty);
        }
    }

    private void RenameSubscription_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: Guid id })
            return;

        var subscription = _subscriptions.FirstOrDefault(item => item.Id == id);
        if (subscription is null)
            return;

        var nameInput = new TextBox
        {
            Text = subscription.Name,
            Height = 38,
            Padding = new Thickness(11, 8, 11, 8),
            Background = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(16, 11, 24)),
            Foreground = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(245, 239, 250)),
            CaretBrush = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(192, 132, 252)),
            BorderBrush = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(57, 38, 75)),
            BorderThickness = new Thickness(1),
            FontSize = 13,
            VerticalContentAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 10, 0, 16)
        };

        var saveButton = new Button
        {
            Content = "Сохранить",
            Width = 108,
            Height = 36,
            IsDefault = true,
            Background = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(124, 58, 237)),
            Foreground = System.Windows.Media.Brushes.White,
            BorderThickness = new Thickness(0),
            Cursor = System.Windows.Input.Cursors.Hand,
            Margin = new Thickness(0, 0, 8, 0)
        };
        var cancelButton = new Button
        {
            Content = "Отмена",
            Width = 88,
            Height = 36,
            IsCancel = true,
            Background = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(19, 13, 28)),
            Foreground = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(216, 180, 254)),
            BorderBrush = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(57, 38, 75)),
            BorderThickness = new Thickness(1),
            Cursor = System.Windows.Input.Cursors.Hand
        };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        buttons.Children.Add(saveButton);
        buttons.Children.Add(cancelButton);

        var content = new StackPanel { Margin = new Thickness(20) };
        content.Children.Add(new TextBlock
        {
            Text = "Название подписки",
            Foreground = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(245, 239, 250)),
            FontSize = 15,
            FontWeight = FontWeights.SemiBold
        });
        content.Children.Add(nameInput);
        content.Children.Add(buttons);

        var dialog = new Window
        {
            Title = "Переименовать подписку",
            Width = 390,
            Height = 178,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            AllowsTransparency = true,
            Background = System.Windows.Media.Brushes.Transparent,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this),
            ShowInTaskbar = false,
            Content = new Border
            {
                Background = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(9, 7, 13)),
                BorderBrush = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(68, 43, 91)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(14),
                Child = content
            }
        };

        saveButton.Click += (_, _) => dialog.DialogResult = true;
        nameInput.SelectAll();
        nameInput.Focus();

        if (dialog.ShowDialog() != true)
            return;

        var newName = nameInput.Text.Trim();
        if (string.IsNullOrWhiteSpace(newName))
        {
            SubscriptionStatusText.Text = "Название подписки не может быть пустым.";
            return;
        }

        if (string.Equals(newName, subscription.Name, StringComparison.Ordinal))
            return;

        var index = _subscriptions.FindIndex(item => item.Id == id);
        if (index < 0)
            return;

        _subscriptions[index] = subscription with { Name = newName };
        try
        {
            _store.Save(_subscriptions);
            RefreshList();
            SubscriptionsList.SelectedItem = _subscriptions.FirstOrDefault(item => item.Id == id);
            SubscriptionStatusText.Text = "Название подписки изменено.";
        }
        catch
        {
            _subscriptions[index] = subscription;
            RefreshList();
            SubscriptionsList.SelectedItem = subscription;
            SubscriptionStatusText.Text = "Не удалось сохранить новое название подписки.";
        }
    }

    private void RemoveSubscription_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: Guid id })
            return;

        var subscription = _subscriptions.FirstOrDefault(item => item.Id == id);
        if (subscription is null)
            return;

        _subscriptions.Remove(subscription);
        try
        {
            _store.Save(_subscriptions);
            // Clear the in-memory reconnect target even if saving its preference previously failed.
            _engine.ForgetSubscription(id);

            var settings = VpnSettingsStore.Load();
            if (settings.LastServerSubscriptionId == id)
            {
                try
                {
                    VpnSettingsStore.Save(settings with
                    {
                        LastServerSubscriptionId = null,
                        LastServerFingerprint = null
                    });
                    SubscriptionStatusText.Text = "Подписка удалена. Сохранённый сервер очищен.";
                }
                catch
                {
                    // The encrypted subscription is already removed and the in-memory
                    // reconnect target is cleared. A stale preference cannot resolve at startup.
                    SubscriptionStatusText.Text =
                        "Подписка удалена, но не удалось очистить сохранённый сервер в настройках.";
                }
            }
            else
            {
                SubscriptionStatusText.Text = "Подписка удалена.";
            }

            RefreshList();
        }
        catch
        {
            _subscriptions.Add(subscription);
            RefreshList();
            SubscriptionStatusText.Text = "Не удалось изменить защищённое локальное хранилище.";
        }
    }

    private void ReplaceSubscription(VpnSubscription updated)
    {
        var index = _subscriptions.FindIndex(item => item.Id == updated.Id);
        if (index >= 0)
            _subscriptions[index] = updated;
    }

    private void SetBusy(bool busy, string message)
    {
        AddSubscriptionButton.IsEnabled = !busy;
        RefreshSubscriptionsButton.IsEnabled = !busy;
        SubscriptionInput.IsEnabled = !busy;
        SubscriptionsList.IsEnabled = !busy;
        ServersList.IsEnabled = !busy;
        UpdateConnectionControls();
        if (!string.IsNullOrEmpty(message))
            SubscriptionStatusText.Text = message;
    }
}
