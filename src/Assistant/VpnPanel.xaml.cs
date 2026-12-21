using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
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

    public VpnPanel()
    {
        InitializeComponent();
        _engine.StatusChanged += Engine_StatusChanged;
        Unloaded += VpnPanel_Unloaded;
        LoadSubscriptions();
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
            SelectedServerText.Text = $"Выбран сервер: {server.Name}. Нажмите «Подключить», чтобы запустить системный туннель.";
        else
            SelectedServerText.Text = string.Empty;

        UpdateConnectionControls();
    }

    private async void ConnectVpn_Click(object sender, RoutedEventArgs e)
    {
        if (_isConnecting || _engine.IsConnected ||
            ServersList.SelectedItem is not VpnServer server)
            return;

        _isConnecting = true;
        UpdateConnectionControls();
        ConnectionStatusText.Text = "Подключаю VPN…";

        try
        {
            await _engine.ConnectAsync(server);
            ConnectionStatusText.Text = "VPN подключён";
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

    private async void DisconnectVpn_Click(object sender, RoutedEventArgs e)
    {
        DisconnectVpnButton.IsEnabled = false;
        try
        {
            await _engine.DisconnectAsync();
            ConnectionStatusText.Text = "VPN отключён";
        }
        catch
        {
            ConnectionStatusText.Text = "Не удалось корректно отключить VPN. Помощник завершит туннель при закрытии приложения.";
        }
        finally
        {
            UpdateConnectionControls();
        }
    }

    private void Engine_StatusChanged(string status)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.InvokeAsync(() => Engine_StatusChanged(status));
            return;
        }

        ConnectionStatusText.Text = status;
        UpdateConnectionControls();
    }

    private async void VpnPanel_Unloaded(object sender, RoutedEventArgs e)
    {
        await _engine.DisposeAsync();
    }

    private void UpdateConnectionControls()
    {
        var connected = _engine.IsConnected;
        ConnectVpnButton.IsEnabled =
            !_isConnecting && !connected && ServersList.SelectedItem is VpnServer;
        DisconnectVpnButton.IsEnabled = connected && !_isConnecting;
    }

    private async void AddSubscription_Click(object sender, RoutedEventArgs e)
    {
        if (_isRefreshing)
            return;

        var value = SubscriptionInput.Text.Trim();
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            SubscriptionStatusText.Text = "Введите корректную ссылку подписки или сервера.";
            return;
        }

        var scheme = uri.Scheme.ToLowerInvariant();
        var supportedSchemes = new[] { "https", "vless", "vmess", "trojan", "ss" };
        if (!supportedSchemes.Contains(scheme, StringComparer.Ordinal) ||
            string.IsNullOrWhiteSpace(uri.Host))
        {
            SubscriptionStatusText.Text =
                "Поддерживаются HTTPS-ссылки подписок и серверы VLESS, VMess, Trojan или Shadowsocks. Обычный HTTP не принимается.";
            return;
        }

        if (_subscriptions.Any(item =>
                string.Equals(item.Address, value, StringComparison.Ordinal)))
        {
            SubscriptionStatusText.Text = "Эта подписка уже добавлена.";
            return;
        }

        var isUrl = scheme == "https";
        var format = scheme switch
        {
            "vless" => "VLESS · отдельный сервер",
            "vmess" => "VMess · отдельный сервер",
            "trojan" => "Trojan · отдельный сервер",
            "ss" => "Shadowsocks · отдельный сервер",
            _ => "HTTPS · подписка"
        };
        var name = isUrl
            ? "VPN-подписка " + (_subscriptions.Count + 1)
            : scheme is "vmess" or "ss"
                ? scheme.ToUpperInvariant() + " сервер"
                : scheme.ToUpperInvariant() + " · " + uri.Host;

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
        SetBusy(true, isUrl ? "Загружаю подписку…" : "Проверяю сервер…");
        try
        {
            var servers = await _loader.LoadAsync(subscription);
            var updated = subscription with
            {
                Servers = servers,
                LastUpdatedAt = DateTimeOffset.UtcNow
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

    private async void RefreshSubscriptions_Click(object sender, RoutedEventArgs e)
    {
        if (_isRefreshing || _subscriptions.Count == 0)
            return;

        _isRefreshing = true;
        SetBusy(true, "Обновляю подписки…");
        var updatedCount = 0;
        var failedCount = 0;

        try
        {
            for (var index = 0; index < _subscriptions.Count; index++)
            {
                var current = _subscriptions[index];
                try
                {
                    var servers = await _loader.LoadAsync(current);
                    _subscriptions[index] = current with
                    {
                        Servers = servers,
                        LastUpdatedAt = DateTimeOffset.UtcNow
                    };
                    updatedCount++;
                }
                catch
                {
                    failedCount++;
                }
            }

            _store.Save(_subscriptions);
            RefreshList();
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
            RefreshList();
            SubscriptionStatusText.Text = "Подписка удалена.";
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
        if (!string.IsNullOrEmpty(message))
            SubscriptionStatusText.Text = message;
    }
}
