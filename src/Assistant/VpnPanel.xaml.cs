using System.Net.Http;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Assistant.Services;

namespace Assistant;

public partial class VpnPanel : UserControl
{
    private sealed class ExpanderAnimationState
    {
        public long Generation { get; set; }
    }

    private static readonly ConditionalWeakTable<Expander, ExpanderAnimationState> ExpanderAnimationStates = new();

    private void VpnExpander_Expanded(object sender, RoutedEventArgs e)
    {
        if (sender is Expander expander)
            AnimateExpanderContent(expander, expanded: true);
    }

    private void VpnExpander_Collapsed(object sender, RoutedEventArgs e)
    {
        if (sender is Expander expander)
            AnimateExpanderContent(expander, expanded: false);
    }

    private void VpnExpanderHeader_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton header)
            return;

        DependencyObject? current = header;
        while (current is not null && current is not Expander)
            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : current is FrameworkContentElement contentElement
                    ? contentElement.Parent
                    : null;

        if (current is Expander expander)
        {
            expander.IsExpanded = header.IsChecked == true;
            e.Handled = true;
        }
    }

    private static void AnimateExpanderContent(Expander expander, bool expanded)
    {
        var animationState = ExpanderAnimationStates.GetValue(expander, static _ => new ExpanderAnimationState());
        var generation = ++animationState.Generation;

        expander.ApplyTemplate();
        if (expander.Template?.FindName("ExpandSite", expander) is not ContentPresenter presenter)
            return;

        if (presenter.RenderTransform is not TranslateTransform transform)
        {
            transform = new TranslateTransform(0, -6);
            presenter.RenderTransform = transform;
        }
        else if (transform.IsFrozen)
        {
            // Control templates may provide frozen transforms. Animation clocks require
            // a mutable instance, so clone it before reading or changing animated values.
            transform = transform.Clone();
            presenter.RenderTransform = transform;
        }

        var currentOpacity = presenter.Opacity;
        var currentY = transform.Y;
        presenter.BeginAnimation(UIElement.OpacityProperty, null);
        transform.BeginAnimation(TranslateTransform.YProperty, null);
        presenter.Opacity = currentOpacity;
        transform.Y = currentY;
        presenter.Visibility = Visibility.Visible;

        var duration = TimeSpan.FromMilliseconds(expanded ? 245 : 185);
        var easing = new CubicEase
        {
            EasingMode = expanded ? EasingMode.EaseOut : EasingMode.EaseIn
        };
        var opacityAnimation = new DoubleAnimation(currentOpacity, expanded ? 1 : 0, duration)
        {
            EasingFunction = easing,
            FillBehavior = FillBehavior.HoldEnd
        };
        var offsetAnimation = new DoubleAnimation(currentY, expanded ? 0 : -6, duration)
        {
            EasingFunction = easing,
            FillBehavior = FillBehavior.HoldEnd
        };

        opacityAnimation.Completed += (_, _) =>
        {
            if (animationState.Generation != generation || expander.IsExpanded != expanded)
                return;

            presenter.BeginAnimation(UIElement.OpacityProperty, null);
            transform.BeginAnimation(TranslateTransform.YProperty, null);
            presenter.Opacity = expanded ? 1 : 0;
            transform.Y = expanded ? 0 : -6;
            if (!expanded)
                presenter.Visibility = Visibility.Collapsed;
        };

        presenter.BeginAnimation(UIElement.OpacityProperty, opacityAnimation);
        transform.BeginAnimation(TranslateTransform.YProperty, offsetAnimation);
    }

    private sealed class AnimatedVisibilityState
    {
        public long Generation { get; set; }
    }

    private static readonly ConditionalWeakTable<FrameworkElement, AnimatedVisibilityState> AnimatedVisibilityStates = new();

    private static void SetAnimatedVisibility(FrameworkElement element, Visibility visibility)
    {
        var state = AnimatedVisibilityStates.GetValue(element, static _ => new AnimatedVisibilityState());
        var generation = ++state.Generation;
        var shouldShow = visibility == Visibility.Visible;
        var isVisible = element.Visibility == Visibility.Visible;
        var currentOpacity = element.Opacity;

        // Read the animated value before removing the clock, then always cancel the previous
        // transition before any early return. This prevents a stale fade-out hiding a reopened panel.
        element.BeginAnimation(UIElement.OpacityProperty, null);

        if (shouldShow && isVisible && currentOpacity >= 0.999)
        {
            element.Opacity = 1;
            return;
        }

        if (!shouldShow && !isVisible)
        {
            element.Opacity = 1;
            return;
        }

        if (shouldShow)
        {
            if (!isVisible)
                currentOpacity = 0;

            element.Visibility = Visibility.Visible;
            element.Opacity = currentOpacity;
            var fadeIn = new DoubleAnimation(currentOpacity, 1, TimeSpan.FromMilliseconds(175))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fadeIn.Completed += (_, _) =>
            {
                if (state.Generation != generation || element.Visibility != Visibility.Visible)
                    return;

                element.BeginAnimation(UIElement.OpacityProperty, null);
                element.Opacity = 1;
            };
            element.BeginAnimation(UIElement.OpacityProperty, fadeIn);
            return;
        }

        element.Opacity = currentOpacity;
        var fadeOut = new DoubleAnimation(currentOpacity, 0, TimeSpan.FromMilliseconds(185))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        fadeOut.Completed += (_, _) =>
        {
            if (state.Generation != generation || element.Visibility != Visibility.Visible)
                return;

            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Visibility = Visibility.Collapsed;
            element.Opacity = 1;
        };
        element.BeginAnimation(UIElement.OpacityProperty, fadeOut);
    }

    private readonly VpnSubscriptionStore _store = new();
    private readonly VpnSubscriptionLoader _loader = new();
    private readonly IVpnEngine _engine = new VpnEngineService();
    private readonly List<VpnSubscription> _subscriptions = new();
    private CancellationTokenSource? _vpnSettingsTransition;
    private CancellationTokenSource? _vpnModalTransition;
    private static readonly ConditionalWeakTable<FrameworkElement, object> AnimatedVpnListItems = new();
    private bool _isRefreshing;
    private bool _isConnecting;
    private bool _isDisconnecting;
    private bool _isInitializingSettings = true;
    private bool _isUpdatingKillSwitch;
    private bool _killSwitchEnabledForSession;
    private bool _killSwitchPolicyMayBeArmed;
    private bool _autoConnectAttempted;
    private DateTimeOffset? _connectedAt;
    private readonly DispatcherTimer _connectionTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _subscriptionUpdateTimer = new() { Interval = TimeSpan.FromMinutes(1) };
    private CancellationTokenSource? _pingCancellation;
    private bool _isPinging;
    private System.Windows.Point _subscriptionDragStart;
    private VpnSubscription? _draggedSubscription;
    private Guid? _pingSubscriptionId;
    private DateTimeOffset? _nextAutoUpdateAttemptAt;

    public VpnPanel()
    {
        InitializeComponent();
        Loaded += VpnPanel_Loaded;
        Unloaded += VpnPanel_Unloaded;
        SizeChanged += VpnPanel_SizeChanged;
        LoadNetworkMapImage();
        var vpnSettings = VpnSettingsStore.Load();
        VpnEngineModeCombo.SelectedValue = vpnSettings.EngineMode;
        DnsProfileCombo.SelectedValue = vpnSettings.DnsProfile;
        CustomDnsAddressesTextBox.Text = vpnSettings.CustomDnsAddresses;
        SetAnimatedVisibility(CustomDnsEditorPanel, vpnSettings.DnsProfile == "custom"
            ? Visibility.Visible : Visibility.Collapsed);
        AutoReconnectCheckBox.IsChecked = vpnSettings.AutoReconnect;
        AutoConnectCheckBox.IsChecked = vpnSettings.AutoConnect;
        KillSwitchCheckBox.IsChecked = vpnSettings.KillSwitchEnabled;
        AutoUpdateSubscriptionsCheckBox.IsChecked = vpnSettings.AutoUpdateSubscriptions;
        SubscriptionUpdateIntervalCombo.SelectedValue = vpnSettings.SubscriptionUpdateIntervalHours.ToString();
        SubscriptionUpdateIntervalCombo.IsEnabled = vpnSettings.AutoUpdateSubscriptions;
        AutoUpdateStatusText.Text = vpnSettings.AutoUpdateSubscriptions
            ? $"Автообновление включено: каждые {vpnSettings.SubscriptionUpdateIntervalHours} ч."
            : "Автообновление отключено.";
        _killSwitchPolicyMayBeArmed = vpnSettings.KillSwitchEnabled;
        if (DnsProfileCombo.SelectedValue is null)
            DnsProfileCombo.SelectedIndex = 1;
        _isInitializingSettings = false;
        _engine.StatusChanged += Engine_StatusChanged;
        _connectionTimer.Tick += (_, _) => UpdateConnectionTimer();
        _subscriptionUpdateTimer.Tick += SubscriptionUpdateTimer_Tick;
        UpdateKillSwitchStatus();
        LoadSubscriptions();
        _subscriptionUpdateTimer.Start();
    }

    private static VpnSubscription ApplySubscriptionMetadata(
        VpnSubscription subscription,
        VpnSubscriptionMetadata? metadata,
        bool clearWhenMissing = false)
    {
        if (metadata is null && !clearWhenMissing)
            return subscription;

        return subscription with
        {
            TrafficUploadBytes = metadata?.UploadBytes ?? (clearWhenMissing ? null : subscription.TrafficUploadBytes),
            TrafficDownloadBytes = metadata?.DownloadBytes ?? (clearWhenMissing ? null : subscription.TrafficDownloadBytes),
            TrafficTotalBytes = metadata?.TotalBytes ?? (clearWhenMissing ? null : subscription.TrafficTotalBytes),
            ExpiresAt = metadata?.ExpiresAt ?? (clearWhenMissing ? null : subscription.ExpiresAt)
        };
    }

    private void LoadNetworkMapImage()
    {
        var encodedMapPath = Path.Combine(AppContext.BaseDirectory, "Assets", "vpn-network-map.webp.b64");
        if (!File.Exists(encodedMapPath))
            return;

        var imageBytes = Convert.FromBase64String(File.ReadAllText(encodedMapPath));
        using var imageStream = new MemoryStream(imageBytes);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = imageStream;
        bitmap.EndInit();
        bitmap.Freeze();
        NetworkMapImage.Source = bitmap;
    }

    private bool _shutdownStarted;

    public async Task ShutdownAsync()
    {
        if (_shutdownStarted)
            return;

        _shutdownStarted = true;
        _connectionTimer.Stop();
        _subscriptionUpdateTimer.Stop();
        _pingCancellation?.Cancel();
        _pingCancellation?.Dispose();
        _pingCancellation = null;
        _engine.StatusChanged -= Engine_StatusChanged;
        try
        {
            await _engine.DisposeAsync();
        }
        catch
        {
            // If shutdown cannot confirm removal of a pending Kill Switch policy,
            // persist the enabled state so the next launch does not present it as off.
            var settings = VpnSettingsStore.Load();
            if (_killSwitchEnabledForSession && !settings.KillSwitchEnabled)
            {
                try
                {
                    VpnSettingsStore.Save(settings with { KillSwitchEnabled = true });
                }
                catch
                {
                }
            }

            throw;
        }
    }

    private void OpenVpnSettings_Click(object sender, RoutedEventArgs e) =>
        _ = SetVpnSettingsVisibilityAsync(true);

    private void CloseVpnSettings_Click(object sender, RoutedEventArgs e) =>
        _ = SetVpnSettingsVisibilityAsync(false);

    private async Task SetVpnSettingsVisibilityAsync(bool visible)
    {
        var currentOpacity = VpnSettingsView.Opacity;
        var currentX = (VpnSettingsView.RenderTransform as TranslateTransform)?.X ?? 0;

        _vpnSettingsTransition?.Cancel();
        _vpnSettingsTransition?.Dispose();
        var transition = new CancellationTokenSource();
        _vpnSettingsTransition = transition;
        var token = transition.Token;

        VpnSettingsView.BeginAnimation(UIElement.OpacityProperty, null);
        if (visible)
        {
            if (VpnSettingsView.Visibility != Visibility.Visible)
            {
                currentOpacity = 0;
                currentX = 12;
            }

            VpnSettingsView.Visibility = Visibility.Visible;
            VpnSettingsView.Opacity = currentOpacity;
            VpnSettingsView.RenderTransform = new TranslateTransform(currentX, 0);
            VpnSettingsView.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(currentOpacity, 1, TimeSpan.FromMilliseconds(280))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                });
            VpnSettingsView.RenderTransform.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(currentX, 0, TimeSpan.FromMilliseconds(340))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                });

            try
            {
                await Task.Delay(350, token);
                VpnSettingsView.BeginAnimation(UIElement.OpacityProperty, null);
                VpnSettingsView.RenderTransform = Transform.Identity;
                VpnSettingsView.Opacity = 1;
            }
            catch (OperationCanceledException) { }
            return;
        }

        if (VpnSettingsView.Visibility != Visibility.Visible)
            return;

        VpnSettingsView.Opacity = currentOpacity;
        VpnSettingsView.RenderTransform = new TranslateTransform(currentX, 0);
        VpnSettingsView.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(currentOpacity, 0, TimeSpan.FromMilliseconds(185))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
            });
        VpnSettingsView.RenderTransform.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(currentX, 8, TimeSpan.FromMilliseconds(205))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
            });
        try
        {
            await Task.Delay(210, token);
            VpnSettingsView.Visibility = Visibility.Collapsed;
            VpnSettingsView.BeginAnimation(UIElement.OpacityProperty, null);
            VpnSettingsView.RenderTransform = Transform.Identity;
            VpnSettingsView.Opacity = 1;
        }
        catch (OperationCanceledException) { }
    }

    private void VpnListItem_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement element ||
            AnimatedVpnListItems.TryGetValue(element, out _))
            return;

        AnimatedVpnListItems.GetValue(element, _ => new object());
        // New subscription cards and server rows enter with a short, low-amplitude motion.
        // A weak table prevents recycled/reloaded elements from replaying and avoids retaining them.
        element.Opacity = 0;
        var entranceTransform = new TranslateTransform(0, 7);
        element.RenderTransform = entranceTransform;
        var opacityEntrance = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(210))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        opacityEntrance.Completed += (_, _) =>
        {
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = 1;
        };
        element.BeginAnimation(UIElement.OpacityProperty, opacityEntrance);

        var offsetEntrance = new DoubleAnimation(7, 0, TimeSpan.FromMilliseconds(250))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        };
        offsetEntrance.Completed += (_, _) =>
        {
            entranceTransform.BeginAnimation(TranslateTransform.YProperty, null);
            entranceTransform.Y = 0;
        };
        entranceTransform.BeginAnimation(TranslateTransform.YProperty, offsetEntrance);
        element.Opacity = 1;
        entranceTransform.Y = 0;
        UpdateSubscriptionServerSelectionVisuals();
    }

    private Window? _modalOwnerWindow;

    private void VpnPanel_Loaded(object sender, RoutedEventArgs e)
    {
        _modalOwnerWindow = Window.GetWindow(this);
        if (_modalOwnerWindow is not null)
        {
            _modalOwnerWindow.SizeChanged -= ModalOwnerWindow_SizeChanged;
            _modalOwnerWindow.SizeChanged += ModalOwnerWindow_SizeChanged;
        }
        UpdateVpnModalCentering();
    }

    private void VpnPanel_Unloaded(object sender, RoutedEventArgs e)
    {
        if (_modalOwnerWindow is not null)
            _modalOwnerWindow.SizeChanged -= ModalOwnerWindow_SizeChanged;
        _modalOwnerWindow = null;
    }

    private void VpnPanel_SizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateVpnModalCentering();

    private void ModalOwnerWindow_SizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateVpnModalCentering();

    private void UpdateVpnModalCentering()
    {
        var window = _modalOwnerWindow ?? Window.GetWindow(this);
        if (window is null || !IsLoaded || ActualWidth <= 0 || window.ActualWidth <= 0)
            return;

        try
        {
            var panelOrigin = TransformToAncestor(window).Transform(new Point(0, 0));
            var windowCenterInPanel = window.ActualWidth / 2 - panelOrigin.X;
            var horizontalOffset = windowCenterInPanel - ActualWidth / 2;
            VpnModalSurface.Margin = new Thickness(horizontalOffset * 2, 0, 0, 0);
        }
        catch (InvalidOperationException)
        {
            // The visual tree may be reconnecting during navigation; Loaded/SizeChanged retries.
        }
    }

    private static FrameworkElement CreateSubscriptionToggleRow(CheckBox toggle, string label, Thickness margin)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = margin
        };
        row.Children.Add(toggle);
        row.Children.Add(new TextBlock
        {
            Text = label,
            Foreground = new SolidColorBrush(Color.FromRgb(216, 180, 254)),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0)
        });
        return row;
    }

    private void ShowVpnModal()
    {
        var wasVisible = VpnModalOverlay.Visibility == Visibility.Visible;
        var overlayOpacity = VpnModalOverlay.Opacity;
        var surfaceOpacity = VpnModalSurface.Opacity;
        var currentScale = VpnModalSurface.RenderTransform is ScaleTransform activeScale
            ? activeScale.ScaleX
            : 1;

        _vpnModalTransition?.Cancel();
        _vpnModalTransition?.Dispose();
        _vpnModalTransition = new CancellationTokenSource();

        VpnModalOverlay.BeginAnimation(UIElement.OpacityProperty, null);
        VpnModalSurface.BeginAnimation(UIElement.OpacityProperty, null);
        if (VpnModalSurface.RenderTransform is ScaleTransform previousScale)
        {
            previousScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            previousScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        }

        if (!wasVisible)
        {
            overlayOpacity = 0;
            surfaceOpacity = 0;
            currentScale = 0.965;
        }

        VpnModalOverlay.Visibility = Visibility.Visible;
        VpnModalOverlay.Opacity = overlayOpacity;
        VpnModalOverlay.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(overlayOpacity, 1, TimeSpan.FromMilliseconds(190))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });

        VpnModalSurface.Opacity = surfaceOpacity;
        VpnModalSurface.RenderTransformOrigin = new Point(0.5, 0.5);
        var scale = new ScaleTransform(currentScale, currentScale);
        VpnModalSurface.RenderTransform = scale;
        VpnModalSurface.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(surfaceOpacity, 1, TimeSpan.FromMilliseconds(240))
            {
                BeginTime = TimeSpan.FromMilliseconds(20),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        scale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(currentScale, 1, TimeSpan.FromMilliseconds(300))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty,
            new DoubleAnimation(currentScale, 1, TimeSpan.FromMilliseconds(300))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
        VpnModalOverlay.Focus();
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

    private async void KillSwitch_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializingSettings || _isUpdatingKillSwitch)
            return;

        var current = VpnSettingsStore.Load();
        var enabled = KillSwitchCheckBox.IsChecked == true;

        if (_isConnecting || _isDisconnecting ||
            (_engine.IsConnected && enabled && !_killSwitchEnabledForSession))
        {
            _isUpdatingKillSwitch = true;
            KillSwitchCheckBox.IsChecked = current.KillSwitchEnabled;
            _isUpdatingKillSwitch = false;
            KillSwitchStatusText.Text = _engine.IsConnected
                ? "Нельзя включить Kill Switch посреди VPN-сеанса. Отключите VPN и включите защиту перед следующим подключением."
                : "Дождитесь завершения операции VPN, затем измените настройку.";
            return;
        }

        try
        {
            if (!enabled && !_engine.IsConnected &&
                (current.KillSwitchEnabled || _killSwitchPolicyMayBeArmed))
            {
                KillSwitchStatusText.Text = "Проверяю службу и безопасно снимаю сетевую блокировку…";
                await DisarmKillSwitchWithElevationAsync();
                _killSwitchPolicyMayBeArmed = false;
                _killSwitchEnabledForSession = false;
            }

            VpnSettingsStore.Save(current with { KillSwitchEnabled = enabled });

            if (_engine.IsConnected && !enabled && _killSwitchEnabledForSession)
            {
                KillSwitchStatusText.Text =
                    "Выключение запрошено. Защита останется активной до отключения VPN; затем фильтры будут сняты.";
            }
            else
            {
                UpdateKillSwitchStatus();
            }
        }
        catch (OperationCanceledException)
        {
            _isUpdatingKillSwitch = true;
            KillSwitchCheckBox.IsChecked = current.KillSwitchEnabled;
            _isUpdatingKillSwitch = false;
            KillSwitchStatusText.Text = "Запрос прав администратора отменён. Настройка не изменена.";
        }
        catch (Exception exception)
        {
            _isUpdatingKillSwitch = true;
            KillSwitchCheckBox.IsChecked = current.KillSwitchEnabled;
            _isUpdatingKillSwitch = false;
            KillSwitchStatusText.Text =
                $"Не удалось подтвердить состояние Kill Switch. Настройка не изменена. {exception.Message}";
        }
    }

    private static async Task DisarmKillSwitchWithElevationAsync()
    {
        var programFilesRoots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
        };
        var brokerCandidates = programFilesRoots
            .Where(root => !string.IsNullOrWhiteSpace(root))
            .Select(root => Path.Combine(root, "Assistant", "VpnBroker", "VpnBroker.exe"));
        var brokerPath = VpnBrokerPathPolicy.GetTrustedBrokerPath(
            brokerCandidates, programFilesRoots);

        if (brokerPath is null)
            throw new InvalidOperationException(
                "Защищённый VPN-помощник не установлен. Повторно выполните scripts\\install-vpn-broker.ps1 от имени администратора.");

        var startInfo = new ProcessStartInfo
        {
            FileName = brokerPath,
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden
        };
        startInfo.ArgumentList.Add("--disarm-killswitch");

        Process process;
        try
        {
            process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Не удалось запустить защищённый VPN-помощник.");
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            throw new OperationCanceledException("Запрос прав администратора был отменён.", exception);
        }

        using (process)
        {
            await process.WaitForExitAsync();
            if (process.ExitCode == 0)
                return;

            var message = process.ExitCode switch
            {
                2 => "Нельзя снять защиту, пока VPN-движок или туннель ещё активен.",
                3 => "Служба не подтвердила восстановление состояния. Защитная блокировка сохранена.",
                5 => "Для снятия системной сетевой политики требуются права администратора.",
                6 => "Служба защиты не установлена. Повторно установите защищённый VPN-помощник.",
                _ => $"Служба не подтвердила снятие Kill Switch (код {process.ExitCode})."
            };
            throw new InvalidOperationException(message);
        }
    }

    private void UpdateKillSwitchStatus()
    {
        if (KillSwitchStatusText is null)
            return;

        var enabled = VpnSettingsStore.Load().KillSwitchEnabled;
        if (_engine.IsConnected && _killSwitchEnabledForSession && enabled)
        {
            KillSwitchStatusText.Text =
                "Активен. При потере VPN-туннеля внешний трафик будет заблокирован.";
        }
        else if (_engine.IsConnected && _killSwitchEnabledForSession && !enabled)
        {
            KillSwitchStatusText.Text =
                "Выключение запрошено. Защита остаётся активной до отключения VPN.";
        }
        else if (!_engine.IsConnected && enabled && _killSwitchEnabledForSession)
        {
            KillSwitchStatusText.Text =
                "Активен. VPN отключён, поэтому внешний сетевой трафик остаётся заблокированным до следующего подключения или снятия защиты.";
        }
        else if (!_engine.IsConnected && enabled && _killSwitchPolicyMayBeArmed)
        {
            KillSwitchStatusText.Text =
                "Настройка включена. Если политика уже активировалась ранее, внешний трафик может оставаться заблокированным; при следующем подключении защита будет восстановлена.";
        }
        else if (!_engine.IsConnected && enabled)
        {
            KillSwitchStatusText.Text =
                "Включён для следующего подключения. Политика защиты будет установлена до запуска VPN-движка.";
        }
        else if (!_engine.IsConnected && _killSwitchPolicyMayBeArmed)
        {
            KillSwitchStatusText.Text =
                "Снятие защиты не подтверждено. Повторите выключение, чтобы безопасно восстановить обычный сетевой доступ.";
        }
        else
        {
            KillSwitchStatusText.Text =
                "Выключен. Вне VPN-туннеля сетевой трафик не блокируется.";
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


    private void AutoUpdateSubscriptions_Changed(object sender, RoutedEventArgs e)
    {
        if (_isInitializingSettings)
            return;

        try
        {
            var current = VpnSettingsStore.Load();
            var enabled = AutoUpdateSubscriptionsCheckBox.IsChecked == true;
            VpnSettingsStore.Save(current with { AutoUpdateSubscriptions = enabled });
            SubscriptionUpdateIntervalCombo.IsEnabled = enabled;
            AutoUpdateStatusText.Text = enabled
                ? $"Автообновление включено: каждые {current.SubscriptionUpdateIntervalHours} ч. Пока Assistant закрыт, обновление не выполняется."
                : "Автообновление отключено. Подписки можно обновить вручную.";
        }
        catch
        {
            AutoUpdateSubscriptionsCheckBox.IsChecked = VpnSettingsStore.Load().AutoUpdateSubscriptions;
            AutoUpdateStatusText.Text = "Не удалось сохранить настройку автообновления.";
        }
    }

    private void SubscriptionUpdateInterval_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializingSettings || SubscriptionUpdateIntervalCombo.SelectedValue is null)
            return;

        if (!int.TryParse(SubscriptionUpdateIntervalCombo.SelectedValue.ToString(), out var hours))
            return;

        try
        {
            var current = VpnSettingsStore.Load();
            VpnSettingsStore.Save(current with { SubscriptionUpdateIntervalHours = hours });
            AutoUpdateStatusText.Text = $"Интервал обновления: каждые {hours} ч.";
        }
        catch
        {
            SubscriptionUpdateIntervalCombo.SelectedValue =
                VpnSettingsStore.Load().SubscriptionUpdateIntervalHours.ToString();
            AutoUpdateStatusText.Text = "Не удалось сохранить интервал обновления.";
        }
    }

    private async void SubscriptionUpdateTimer_Tick(object? sender, EventArgs e)
    {
        if (_shutdownStarted || _isRefreshing || _isConnecting || _isDisconnecting ||
            !VpnSettingsStore.Load().AutoUpdateSubscriptions || _subscriptions.Count == 0)
            return;

        var settings = VpnSettingsStore.Load();
        var now = DateTimeOffset.UtcNow;
        if (_nextAutoUpdateAttemptAt is { } retryAt && now < retryAt)
            return;

        var isDue = _subscriptions.Any(subscription =>
            now - (subscription.LastUpdatedAt ?? subscription.AddedAt) >=
            TimeSpan.FromHours(settings.SubscriptionUpdateIntervalHours));
        if (isDue)
            await RefreshSubscriptionsAsync(automatic: true);
    }

    private async void PingServers_Click(object sender, RoutedEventArgs e)
    {
        if (_isRefreshing || _isPinging || _subscriptions.Count == 0)
            return;

        // Keep each subscription's disclosure state while ping results replace the
        // server collections and RefreshList rebuilds the subscription item containers.
        var expandedSubscriptions = _subscriptions.ToDictionary(
            subscription => subscription.Id,
            subscription => subscription.IsExpanded);

        _isPinging = true;
        _pingCancellation?.Cancel();
        _pingCancellation?.Dispose();
        _pingCancellation = new CancellationTokenSource();
        var cancellationToken = _pingCancellation.Token;
        PingServersButton.IsEnabled = false;
        PingServersButton.ToolTip = "Проверка задержки серверов…";
        SubscriptionStatusText.Text = "Измеряю задержку серверов…";

        try
        {
            using var semaphore = new SemaphoreSlim(4, 4);
            var measured = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
            var servers = _subscriptions
                .Where(subscription => _pingSubscriptionId is null || subscription.Id == _pingSubscriptionId)
                .SelectMany(subscription => subscription.Servers ?? Array.Empty<VpnServer>())
                .ToList();
            await Task.WhenAll(servers.Select(async server =>
            {
                await semaphore.WaitAsync(cancellationToken);
                try
                {
                    var latency = await VpnServerLatencyProbe.MeasureAsync(server, cancellationToken);
                    measured[server.SourceSubscriptionId + "|" +
                             VpnServerIdentity.CreateFingerprint(server.Address)] = latency ?? -1;
                }
                finally
                {
                    semaphore.Release();
                }
            }));

            foreach (var subscription in _subscriptions.ToList())
            {
                var updatedServers = (subscription.Servers ?? Array.Empty<VpnServer>())
                    .Select(server =>
                    {
                        var key = server.SourceSubscriptionId + "|" +
                                  VpnServerIdentity.CreateFingerprint(server.Address);
                        if (!measured.TryGetValue(key, out var latency))
                            return server;

                        var history = (server.LatencyHistoryMs ?? Array.Empty<int>())
                            .Append(latency)
                            .TakeLast(20)
                            .ToArray();
                        return server with
                        {
                            LatencyMs = latency >= 0 ? latency : null,
                            LatencyHistoryMs = history
                        };
                    })
                    .ToList();
                var wasExpanded = expandedSubscriptions.TryGetValue(
                    subscription.Id, out var expanded) && expanded;
                ReplaceSubscription(subscription with
                {
                    Servers = updatedServers,
                    IsExpanded = wasExpanded
                });
            }

            _store.Save(_subscriptions);
            RefreshList();
            var reachable = measured.Values.Count(value => value >= 0);
            SubscriptionStatusText.Text = $"Проверка завершена: доступно {reachable} из {measured.Count} серверов. TCP для TCP-узлов, ICMP для UDP-узлов.";
        }
        catch (OperationCanceledException)
        {
            SubscriptionStatusText.Text = "Проверка задержки отменена.";
        }
        catch (Exception exception)
        {
            SubscriptionStatusText.Text = "Не удалось проверить серверы: " + exception.Message;
        }
        finally
        {
            _isPinging = false;
            _pingSubscriptionId = null;
            PingServersButton.ToolTip = "Проверить задержку серверов";
            PingServersButton.IsEnabled = !_isRefreshing;
        }
    }

    private void VpnEngineModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializingSettings)
            return;

        if (VpnEngineModeCombo.SelectedItem is not ComboBoxItem { Tag: string mode })
            return;

        try
        {
            var current = VpnSettingsStore.Load();
            VpnSettingsStore.Save(current with { EngineMode = mode });
            VpnEngineModeStatusText.Text = mode switch
            {
                "xray" => "Xray Core выбран. Поддерживаемые протоколы будут запускаться через него.",
                "sing-box" => "sing-box Core выбран. Поддерживаемые протоколы будут запускаться через него.",
                _ => "Автоматический режим выберет совместимое ядро для каждого сервера."
            };
        }
        catch
        {
            VpnEngineModeCombo.SelectedValue = VpnSettingsStore.Load().EngineMode;
            VpnEngineModeStatusText.Text = "Не удалось сохранить выбор движка. Восстановлено предыдущее значение.";
        }
    }

    private void DnsProfileCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializingSettings)
            return;

        if (DnsProfileCombo.SelectedItem is not ComboBoxItem { Tag: string profile })
            return;

        if (profile == "custom")
        {
            SetAnimatedVisibility(CustomDnsEditorPanel, Visibility.Visible);
            var saved = VpnSettingsStore.Load();
            CustomDnsAddressesTextBox.Text = saved.CustomDnsAddresses;
            DnsSettingsStatusText.Text =
                "Укажите адрес локального или собственного DNS-сервера и нажмите «Сохранить DNS».";
            return;
        }

        try
        {
            var current = VpnSettingsStore.Load();
            VpnSettingsStore.Save(current with { DnsProfile = profile });
            SetAnimatedVisibility(CustomDnsEditorPanel, Visibility.Collapsed);
            SetAnimatedVisibility(ApplyDnsNowButton, _engine.IsConnected
                ? Visibility.Visible
                : Visibility.Collapsed);
            DnsSettingsStatusText.Text = _engine.IsConnected
                ? "DNS сохранён. Нажмите кнопку ниже, чтобы переподключиться с новым DNS."
                : "Настройка DNS сохранена и будет применена при следующем подключении.";
        }
        catch
        {
            // Keep the control aligned with the persisted value when a write fails.
            DnsProfileCombo.SelectedValue = VpnSettingsStore.Load().DnsProfile;
            DnsSettingsStatusText.Text = "Не удалось сохранить DNS-настройку. Восстановлено предыдущее значение.";
        }
    }

    private void ApplyCustomDns_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var addresses = VpnDnsResolver.ParseCustomDnsAddresses(
                CustomDnsAddressesTextBox.Text);
            var normalized = string.Join(", ", addresses);
            var current = VpnSettingsStore.Load();
            VpnSettingsStore.Save(current with
            {
                DnsProfile = "custom",
                CustomDnsAddresses = normalized
            });
            CustomDnsAddressesTextBox.Text = normalized;
            DnsProfileCombo.SelectedValue = "custom";
            SetAnimatedVisibility(CustomDnsEditorPanel, Visibility.Visible);
            SetAnimatedVisibility(ApplyDnsNowButton, _engine.IsConnected
                ? Visibility.Visible
                : Visibility.Collapsed);
            DnsSettingsStatusText.Text = _engine.IsConnected
                ? "Собственный DNS сохранён. Переподключитесь, чтобы применить его к текущему сеансу."
                : "Собственный DNS сохранён и будет использоваться при следующем подключении.";
        }
        catch (InvalidOperationException exception)
        {
            DnsSettingsStatusText.Text = exception.Message;
        }
        catch
        {
            DnsSettingsStatusText.Text = "Не удалось сохранить собственные DNS-адреса.";
        }
    }

    private async void ApplyDnsNow_Click(object sender, RoutedEventArgs e)
    {
        if (!_engine.IsConnected || _isConnecting || _isDisconnecting ||
            ServersList.SelectedItem is not VpnServer server)
        {
            SetAnimatedVisibility(ApplyDnsNowButton, Visibility.Collapsed);
            return;
        }

        ApplyDnsNowButton.IsEnabled = false;
        ApplyDnsNowButton.Content = "Переподключение…";
        try
        {
            await DisconnectVpnAsync();
            if (_engine.IsConnected ||
                ConnectionStatusText.Text == "Не удалось корректно отключить VPN.")
            {
                DnsSettingsStatusText.Text =
                    "Не удалось подтвердить отключение VPN. Новая настройка DNS не применена.";
                return;
            }

            await ConnectToServerAsync(server);
            DnsSettingsStatusText.Text = _engine.IsConnected
                ? "VPN переподключён с выбранным DNS-профилем."
                : "Не удалось переподключить VPN. Проверьте соединение и попробуйте снова.";
        }
        finally
        {
            ApplyDnsNowButton.Content = "Переподключить с новым DNS";
            ApplyDnsNowButton.IsEnabled = true;
            SetAnimatedVisibility(ApplyDnsNowButton, _engine.IsConnected
                ? Visibility.Visible
                : Visibility.Collapsed);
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
        var selectedSubscriptionId = (SubscriptionsList.SelectedItem as VpnSubscription)?.Id;
        var selectedServer = ServersList.SelectedItem as VpnServer;
        var selectedServerSubscriptionId = selectedServer?.SourceSubscriptionId;
        var selectedServerFingerprint = selectedServer is null
            ? null
            : VpnServerIdentity.CreateFingerprint(selectedServer.Address);

        SubscriptionsList.ItemsSource = null;
        SubscriptionsList.ItemsSource = _subscriptions
            .OrderByDescending(item => item.IsPinned)
            .ThenBy(item => item.SortOrder)
            .ThenByDescending(item => item.AddedAt)
            .ToList();
        SetAnimatedVisibility(EmptySubscriptionsText, _subscriptions.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed);

        if (selectedSubscriptionId is { } id)
            SubscriptionsList.SelectedItem = _subscriptions.FirstOrDefault(item => item.Id == id);

        // The server browser is global: show endpoints from every saved subscription
        // immediately, without requiring the user to open each subscription first.
        var allServers = _subscriptions
            .SelectMany(subscription => subscription.Servers ?? Array.Empty<VpnServer>())
            .OrderBy(server => server.LatencyMs ?? int.MaxValue)
            .ToList();
        ServersList.ItemsSource = allServers;
        ApplyServerSearchFilter();
        SetAnimatedVisibility(EmptyServersText, allServers.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed);
        EmptyServersText.Text = _subscriptions.Count == 0
            ? "Добавьте подписку, чтобы загрузить серверы."
            : "Серверы ещё не загружены. Обновите подписки.";

        if (selectedServerSubscriptionId is not null && selectedServerFingerprint is not null)
        {
            ServersList.SelectedItem = allServers.FirstOrDefault(server =>
                string.Equals(server.SourceSubscriptionId, selectedServerSubscriptionId, StringComparison.Ordinal) &&
                string.Equals(VpnServerIdentity.CreateFingerprint(server.Address),
                    selectedServerFingerprint, StringComparison.Ordinal));
        }


        // Restore the last selected endpoint even when AutoConnect is disabled.
        // AutoConnect controls tunnel startup only; it must not control UI selection persistence.
        if (ServersList.SelectedItem is null)
            RestoreLastSelectedServer();

        if (ServersList.SelectedItem is null)
            SelectedServerText.Text = string.Empty;

        UpdateConnectionControls();
    }

    private void SubscriptionsList_PreviewMouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        _subscriptionDragStart = e.GetPosition(SubscriptionsList);
        _draggedSubscription = FindSubscriptionAt(e.OriginalSource as DependencyObject);
    }

    private void SubscriptionsList_PreviewMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (e.LeftButton != System.Windows.Input.MouseButtonState.Pressed ||
            _draggedSubscription is null)
            return;

        var position = e.GetPosition(SubscriptionsList);
        if (Math.Abs(position.X - _subscriptionDragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(position.Y - _subscriptionDragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        var dragged = _draggedSubscription;
        _draggedSubscription = null;
        System.Windows.DragDrop.DoDragDrop(SubscriptionsList, dragged, System.Windows.DragDropEffects.Move);
    }

    private void SubscriptionsList_Drop(object sender, System.Windows.DragEventArgs e)
    {
        if (e.Data.GetData(typeof(VpnSubscription)) is not VpnSubscription dragged ||
            FindSubscriptionAt(e.OriginalSource as DependencyObject) is not { } target ||
            dragged.Id == target.Id || dragged.IsPinned != target.IsPinned)
            return;

        var previous = _subscriptions.ToList();
        var orderedGroup = _subscriptions
            .Where(item => item.IsPinned == dragged.IsPinned)
            .OrderBy(item => item.SortOrder)
            .ThenByDescending(item => item.AddedAt)
            .ToList();
        var sourceIndex = orderedGroup.FindIndex(item => item.Id == dragged.Id);
        var targetIndex = orderedGroup.FindIndex(item => item.Id == target.Id);
        if (sourceIndex < 0 || targetIndex < 0)
            return;

        orderedGroup.RemoveAt(sourceIndex);
        orderedGroup.Insert(targetIndex, dragged);
        for (var index = 0; index < orderedGroup.Count; index++)
            ReplaceSubscription(orderedGroup[index] with { SortOrder = index });

        try
        {
            _store.Save(_subscriptions);
            RefreshList();
            SubscriptionsList.SelectedItem = _subscriptions.FirstOrDefault(item => item.Id == dragged.Id);
            SubscriptionStatusText.Text = "Порядок подписок сохранён.";
        }
        catch
        {
            _subscriptions.Clear();
            _subscriptions.AddRange(previous);
            RefreshList();
            SubscriptionStatusText.Text = "Не удалось сохранить порядок подписок. Предыдущий порядок восстановлен.";
        }
    }

    private VpnSubscription? FindSubscriptionAt(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is ListBoxItem item && item.DataContext is VpnSubscription subscription)
                return subscription;

            source = source is System.Windows.Media.Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(source)
                : source is FrameworkContentElement contentElement
                    ? contentElement.Parent
                    : null;
        }

        return null;
    }

    private void RestoreLastSelectedServer()
    {
        var settings = VpnSettingsStore.Load();
        if (settings.LastServerSubscriptionId is not { } subscriptionId ||
            string.IsNullOrWhiteSpace(settings.LastServerFingerprint))
            return;

        var server = VpnServerIdentity.FindServer(
            _subscriptions, subscriptionId, settings.LastServerFingerprint);
        if (server is not null)
            ServersList.SelectedItem = server;
    }

    private void SubscriptionsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Subscription selection is for managing the source only. The server browser
        // always contains servers from all subscriptions and is not filtered by this list.
        UpdateConnectionControls();
    }

    private void VpnServerSearchInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        ApplyServerSearchFilter();
    }

    private void ClearVpnServerSearch_Click(object sender, RoutedEventArgs e)
    {
        VpnServerSearchInput.Clear();
        VpnServerSearchInput.Focus();
    }

    private void ApplyServerSearchFilter()
    {
        var query = VpnServerSearchInput.Text.Trim();

        if (ServersList.ItemsSource is not null)
        {
            var serverView = CollectionViewSource.GetDefaultView(ServersList.ItemsSource);
            serverView.Filter = item => item is VpnServer server &&
                (string.IsNullOrWhiteSpace(query) ||
                 server.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                 server.Protocol.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                 server.Address.Contains(query, StringComparison.OrdinalIgnoreCase));
            serverView.Refresh();
        }

        if (SubscriptionsList.ItemsSource is not null)
        {
            var subscriptionView = CollectionViewSource.GetDefaultView(SubscriptionsList.ItemsSource);
            subscriptionView.Filter = item => item is VpnSubscription subscription &&
                (string.IsNullOrWhiteSpace(query) ||
                 subscription.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                 (subscription.Servers ?? Array.Empty<VpnServer>()).Any(server =>
                     server.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                     server.Protocol.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                     server.Address.Contains(query, StringComparison.OrdinalIgnoreCase)));
            subscriptionView.Refresh();
        }
    }

    private void ServersList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ServersList.SelectedItem is VpnServer server)
        {
            SelectedServerText.Text = $"Выбран сервер: {server.DisplayName}.";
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
        }

        UpdateConnectionControls();
        UpdateSubscriptionServerSelectionVisuals();
    }

    private void UpdateSubscriptionServerSelectionVisuals()
    {
        if (SubscriptionsList is null)
            return;

        var selected = ServersList?.SelectedItem as VpnServer;
        var selectedFingerprint = selected is null
            ? null
            : VpnServerIdentity.CreateFingerprint(selected.Address);
        var selectedSubscriptionId = selected?.SourceSubscriptionId;

        void Visit(DependencyObject parent)
        {
            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            {
                var child = VisualTreeHelper.GetChild(parent, index);
                if (child is Button button && button.Tag is VpnServer candidate)
                {
                    var isSelected = selected is not null &&
                        string.Equals(candidate.SourceSubscriptionId, selectedSubscriptionId,
                            StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(VpnServerIdentity.CreateFingerprint(candidate.Address),
                            selectedFingerprint, StringComparison.OrdinalIgnoreCase);

                    Border? FindNamedBorder(DependencyObject root, string name)
                    {
                        if (root is FrameworkElement element &&
                            string.Equals(element.Name, name, StringComparison.Ordinal))
                            return element as Border;

                        for (var childIndex = 0;
                             childIndex < VisualTreeHelper.GetChildrenCount(root);
                             childIndex++)
                        {
                            var match = FindNamedBorder(
                                VisualTreeHelper.GetChild(root, childIndex), name);
                            if (match is not null)
                                return match;
                        }

                        return null;
                    }

                    if (FindNamedBorder(button, "ServerCard") is Border card)
                    {
                        card.Background = isSelected
                            ? new SolidColorBrush(Color.FromRgb(23, 14, 32))
                            : new SolidColorBrush(Color.FromRgb(9, 6, 15));
                        card.BorderBrush = isSelected
                            ? new SolidColorBrush(Color.FromRgb(112, 78, 137))
                            : new SolidColorBrush(Color.FromRgb(40, 27, 53));
                        card.BorderThickness = isSelected
                            ? new Thickness(1.25)
                            : new Thickness(1);
                    }

                    if (FindNamedBorder(button, "ServerSelectedOverlay") is Border overlay)
                    {
                        overlay.BeginAnimation(UIElement.OpacityProperty, null);
                        overlay.Opacity = isSelected ? 0.07 : 0;
                    }

                    if (FindNamedBorder(button, "ServerSelectedMarker") is Border marker)
                    {
                        marker.BeginAnimation(UIElement.OpacityProperty, null);
                        marker.Opacity = isSelected ? 1 : 0;
                    }
                }

                Visit(child);
            }
        }

        Visit(SubscriptionsList);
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

    private static string FormatConnectionError(Exception exception)
    {
        var details = new List<string>();
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            var message = string.IsNullOrWhiteSpace(current.Message)
                ? current.GetType().Name
                : current.Message.Trim();
            details.Add($"{current.GetType().Name}: {message} (HRESULT 0x{current.HResult:X8})");
        }

        return "Не удалось подключиться к VPN. Подробности: " +
               string.Join(Environment.NewLine, details);
    }

    private async Task ConnectToServerAsync(VpnServer server)
    {
        if (_isConnecting || _engine.IsConnected)
            return;

        _isConnecting = true;
        _killSwitchEnabledForSession = VpnSettingsStore.Load().KillSwitchEnabled;
        if (_killSwitchEnabledForSession)
            _killSwitchPolicyMayBeArmed = true;
        UpdateConnectionControls();
        UpdateKillSwitchStatus();
        ConnectionStatusText.Text = "Подключаю VPN…";

        try
        {
            if (_engine is IVpnReconnectFailover failover)
            {
                // A manual connection request takes precedence over an automatic retry.
                // Cancel its delay or in-flight preparation before acquiring the engine gate.
                failover.CancelPendingReconnect();
                var fallbackServers = Guid.TryParse(server.SourceSubscriptionId, out var subscriptionId)
                    ? _subscriptions.FirstOrDefault(item => item.Id == subscriptionId)?.Servers
                        ?.ToArray() ?? Array.Empty<VpnServer>()
                    : Array.Empty<VpnServer>();
                failover.SetReconnectFallbackServers(server, fallbackServers);
            }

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
            if (!_killSwitchEnabledForSession)
                _killSwitchPolicyMayBeArmed = false;
            _connectionTimer.Start();
            UpdateConnectionTimer();
            UpdateKillSwitchStatus();
            // Keep the detailed status emitted by the engine (including unverified connectivity).
        }
        catch (OperationCanceledException)
        {
            ConnectionStatusText.Text = "Подключение отменено.";
        }
        catch (Exception exception)
        {
            ConnectionStatusText.Text = FormatConnectionError(exception);
            // Keep the complete exception, including the stack and nested Win32 error,
            // available from the status text's tooltip and a durable local log. The
            // failure may happen in the UI process before the broker receives a command,
            // so broker-only logging is not sufficient.
            ConnectionStatusText.ToolTip = exception.ToString();
            WriteConnectionFailureLog(exception);
        }
        finally
        {
            _isConnecting = false;
            UpdateConnectionControls();
            UpdateKillSwitchStatus();
        }
    }

    private static void WriteConnectionFailureLog(Exception exception)
    {
        try
        {
            var logDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Assistant", "Logs");
            Directory.CreateDirectory(logDirectory);
            var logPath = Path.Combine(logDirectory, "VpnConnection.log");
            var entry = $"[{DateTimeOffset.UtcNow:O}] VPN connection failed{Environment.NewLine}" +
                        exception + Environment.NewLine + Environment.NewLine;
            File.AppendAllText(logPath, entry, new System.Text.UTF8Encoding(false));
        }
        catch
        {
            // Diagnostics must never interfere with connection cleanup or Kill Switch.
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
            if (!_engine.IsConnected && !VpnSettingsStore.Load().KillSwitchEnabled)
            {
                _killSwitchEnabledForSession = false;
                _killSwitchPolicyMayBeArmed = false;
            }
            ConnectionStatusText.Text = "Не подключено";
        }
        catch
        {
            // If disabling protection could not be confirmed, restore the enabled
            // preference so the user can retry instead of displaying a false off state.
            var settings = VpnSettingsStore.Load();
            if (_killSwitchEnabledForSession && !settings.KillSwitchEnabled)
            {
                try
                {
                    VpnSettingsStore.Save(settings with { KillSwitchEnabled = true });
                    _isUpdatingKillSwitch = true;
                    KillSwitchCheckBox.IsChecked = true;
                    _isUpdatingKillSwitch = false;
                }
                catch
                {
                }
            }
            ConnectionStatusText.Text = "Не удалось корректно отключить VPN или подтвердить снятие Kill Switch.";
        }
        finally
        {
            _connectionTimer.Stop();
            _connectedAt = null;
            ConnectionElapsedText.Text = string.Empty;
            _isDisconnecting = false;
            UpdateConnectionControls();
            UpdateKillSwitchStatus();
        }
    }

    private void UpdateConnectionTimer()
    {
        if (_connectedAt is not { } started)
            return;

        var elapsed = DateTimeOffset.UtcNow - started;
        ConnectionElapsedText.Text = elapsed.ToString(@"hh\:mm\:ss");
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
        UpdateKillSwitchStatus();
    }

    private void UpdateConnectionControls()
    {
        var connected = _engine.IsConnected;
        var hasSelectedServer = ServersList.SelectedItem is VpnServer;
        SetAnimatedVisibility(SessionMetricPanel, connected
            ? Visibility.Visible
            : Visibility.Collapsed);
        SetAnimatedVisibility(ProtocolMetricPanel, hasSelectedServer
            ? Visibility.Visible
            : Visibility.Collapsed);
        SetAnimatedVisibility(SelectedNodeCard, hasSelectedServer
            ? Visibility.Visible
            : Visibility.Collapsed);
        SetAnimatedVisibility(RouteVpnNodePanel, hasSelectedServer
            ? Visibility.Visible
            : Visibility.Collapsed);
        UpdateCockpitVisualState(connected);
        ConnectButtonStateText.Text = _isDisconnecting
            ? "Отключение…"
            : _isConnecting
                ? "Подключение…"
                : connected ? "Подключён" : "Отключено";
        ConnectStatusIndicator.Fill = new System.Windows.Media.SolidColorBrush(
            connected
                ? System.Windows.Media.Color.FromRgb(74, 222, 128)
                : _isConnecting
                    ? System.Windows.Media.Color.FromRgb(192, 132, 252)
                    : System.Windows.Media.Color.FromRgb(102, 85, 111));
        ConnectVpnButton.Background = new System.Windows.Media.LinearGradientBrush
        {
            StartPoint = new System.Windows.Point(0, 0),
            EndPoint = new System.Windows.Point(1, 1),
            GradientStops = new System.Windows.Media.GradientStopCollection
            {
                new(System.Windows.Media.Color.FromRgb(connected ? (byte)31 : (byte)35,
                    connected ? (byte)42 : (byte)31, connected ? (byte)39 : (byte)47), 0),
                new(System.Windows.Media.Color.FromRgb(connected ? (byte)22 : (byte)24,
                    connected ? (byte)20 : (byte)19, connected ? (byte)32 : (byte)32), 0.55),
                new(System.Windows.Media.Color.FromRgb(12, 10, 18), 1)
            }
        };
        ConnectVpnButton.ToolTip = _isConnecting
            ? "Отменить подключение"
            : connected ? "Отключить VPN" : "Подключить VPN";
        ConnectVpnButton.IsEnabled = !_isDisconnecting &&
            (_isConnecting || connected ||
             (!_isRefreshing && ServersList.SelectedItem is VpnServer));
        DisconnectVpnButton.IsEnabled = connected && !_isConnecting && !_isDisconnecting;
        KillSwitchCheckBox.IsEnabled = !_isConnecting && !_isDisconnecting;
    }

    private void UpdateCockpitVisualState(bool connected)
    {
        var coreColor = connected
            ? System.Windows.Media.Color.FromRgb(192, 132, 252)
            : _isConnecting
                ? System.Windows.Media.Color.FromRgb(168, 85, 247)
                : System.Windows.Media.Color.FromRgb(109, 40, 217);
        var edgeColor = connected
            ? System.Windows.Media.Color.FromRgb(233, 213, 255)
            : System.Windows.Media.Color.FromRgb(46, 16, 80);

        CockpitCoreGlow.Fill = new System.Windows.Media.LinearGradientBrush(
            new System.Windows.Media.GradientStopCollection
            {
                new System.Windows.Media.GradientStop(
                    System.Windows.Media.Color.FromRgb(245, 208, 254), 0),
                new System.Windows.Media.GradientStop(coreColor, 0.36),
                new System.Windows.Media.GradientStop(edgeColor, 1)
            },
            new System.Windows.Point(0, 0),
            new System.Windows.Point(1, 1));
        ConnectStatusIndicator.Fill = new System.Windows.Media.SolidColorBrush(
            connected
                ? System.Windows.Media.Color.FromRgb(74, 222, 128)
                : _isConnecting
                    ? System.Windows.Media.Color.FromRgb(192, 132, 252)
                    : System.Windows.Media.Color.FromRgb(109, 70, 145));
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

        var allowInsecureConnection = AllowInsecureSubscriptionCheckBox.IsChecked == true;
        var isInlineConfig = LooksLikeConfigContent(value);
        Uri? uri = null;
        var hasUri = !isInlineConfig && Uri.TryCreate(value, UriKind.Absolute, out uri);
        var scheme = hasUri ? uri!.Scheme.ToLowerInvariant() : string.Empty;
        var isBase64Feed = !hasUri && !isInlineConfig && IsBase64Feed(value);

        if (!isInlineConfig && !isBase64Feed &&
            (!hasUri || !(VpnSubscriptionLoader.IsSupportedInputScheme(scheme) ||
                           (scheme == "http" && allowInsecureConnection)) ||
             (scheme == "https" && string.IsNullOrWhiteSpace(uri!.Host)) ||
             (scheme is "happ" or "v2raytun" && string.IsNullOrWhiteSpace(uri!.Host))))
        {
            SubscriptionStatusText.Text =
                "Поддерживаются HTTPS-подписки, HAPP crypt, v2rayTun crypt/import, VLESS, VMess, Trojan, Shadowsocks, Hysteria2, TUIC, sing-box JSON и Clash YAML. HTTP доступен только при явном разрешении.";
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
                : scheme == "http"
                    ? "HTTP · небезопасная подписка"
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
            Guid.NewGuid(), name, value, format, DateTimeOffset.UtcNow)
        {
            AllowInsecureConnection = allowInsecureConnection
        };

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
        AllowInsecureSubscriptionCheckBox.IsChecked = false;
        RefreshList();
        SubscriptionsList.SelectedItem = subscription;

        _isRefreshing = true;
        SetBusy(true, isUrl || isBase64Feed || isInlineConfig
            ? "Обрабатываю конфигурацию…"
            : "Проверяю сервер…");
        try
        {
            var loadResult = await _loader.LoadWithRoutingAsync(subscription);
            var updated = ApplySubscriptionMetadata(subscription with
            {
                Servers = loadResult.Servers,
                ImportedRoutingRules = loadResult.RoutingRules,
                LastUpdatedAt = DateTimeOffset.UtcNow
            }, loadResult.Metadata);
            ReplaceSubscription(updated);
            _store.Save(_subscriptions);
            RefreshList();
            SubscriptionStatusText.Text = $"Подписка добавлена. Найдено серверов: {loadResult.Servers.Count}; правил маршрутизации: {loadResult.RoutingRules.Count}.";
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

    private async void RefreshSubscriptions_Click(object sender, RoutedEventArgs e) =>
        await RefreshSubscriptionsAsync(automatic: false);

    private async Task RefreshSubscriptionsAsync(bool automatic)
    {
        if (_isRefreshing || _isPinging || _subscriptions.Count == 0)
            return;

        _isRefreshing = true;
        if (automatic)
            _nextAutoUpdateAttemptAt = DateTimeOffset.UtcNow.AddMinutes(15);
        SetBusy(true, automatic ? "Автоматически обновляю подписки…" : "Обновляю подписки…");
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
                    var loadResult = await _loader.LoadWithRoutingAsync(current);
                    refreshedSubscriptions[index] = ApplySubscriptionMetadata(current with
                    {
                        Servers = loadResult.Servers,
                        ImportedRoutingRules = loadResult.RoutingRules,
                        LastUpdatedAt = DateTimeOffset.UtcNow
                    }, loadResult.Metadata);
                    refreshedServerSets.Add((current.Id, loadResult.Servers));
                    updatedCount++;
                }
                catch
                {
                    failedCount++;
                }
            }

            _store.Save(refreshedSubscriptions);
            _subscriptions.Clear();
            _subscriptions.AddRange(refreshedSubscriptions);

            foreach (var refreshed in refreshedServerSets)
                _engine.ReconcileSubscriptionServers(refreshed.SubscriptionId, refreshed.Servers);

            RefreshList();
            if (selectedSubscriptionId is { } selectedId &&
                selectedServerFingerprint is not null)
            {
                ServersList.SelectedItem = VpnServerIdentity.FindServer(
                    _subscriptions, selectedId, selectedServerFingerprint);
            }

            var result = failedCount == 0
                ? $"Обновлено подписок: {updatedCount}."
                : $"Обновлено: {updatedCount}. Ошибок: {failedCount}. Старые серверы сохранены.";
            SubscriptionStatusText.Text = result;
            if (automatic)
            {
                if (failedCount == 0)
                {
                    _nextAutoUpdateAttemptAt = null;
                    AutoUpdateStatusText.Text = $"Последнее автообновление: {DateTimeOffset.Now:dd.MM.yyyy HH:mm}. {result}";
                }
                else
                {
                    AutoUpdateStatusText.Text = result + " Следующая попытка — не раньше чем через 15 минут.";
                }
            }
        }
        catch
        {
            SubscriptionStatusText.Text = "Не удалось сохранить результат обновления.";
            if (automatic)
                AutoUpdateStatusText.Text = "Автообновление не удалось сохранить. Старые данные не заменены.";
        }
        finally
        {
            _isRefreshing = false;
            SetBusy(false, string.Empty);
        }
    }

    private void EditSubscriptionName_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: Guid id, Parent: StackPanel row })
            return;

        var subscription = _subscriptions.FirstOrDefault(item => item.Id == id);
        var nameText = row.Children.OfType<TextBlock>().FirstOrDefault();
        var editor = row.Children.OfType<TextBox>().FirstOrDefault();
        if (subscription is null || nameText is null || editor is null)
            return;

        editor.Text = subscription.Name;
        SetAnimatedVisibility(nameText, Visibility.Collapsed);
        SetAnimatedVisibility(editor, Visibility.Visible);
        SetAnimatedVisibility((Button)sender, Visibility.Collapsed);
        editor.Focus();
        editor.SelectAll();
    }

    private void SubscriptionNameEditor_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (sender is not TextBox editor)
            return;

        if (e.Key == System.Windows.Input.Key.Enter)
        {
            e.Handled = true;
            SaveInlineSubscriptionName(editor);
        }
        else if (e.Key == System.Windows.Input.Key.Escape)
        {
            e.Handled = true;
            CloseInlineSubscriptionNameEditor(editor);
        }
    }

    private void SubscriptionNameEditor_LostKeyboardFocus(object sender, System.Windows.Input.KeyboardFocusChangedEventArgs e)
    {
        if (sender is TextBox editor && editor.Visibility == Visibility.Visible)
            SaveInlineSubscriptionName(editor);
    }

    private void SaveInlineSubscriptionName(TextBox editor)
    {
        if (editor.Tag is not Guid id || editor.Visibility != Visibility.Visible)
            return;

        var newName = editor.Text.Trim();
        if (string.IsNullOrWhiteSpace(newName))
        {
            SubscriptionStatusText.Text = "Название подписки не может быть пустым.";
            editor.Focus();
            return;
        }

        var index = _subscriptions.FindIndex(item => item.Id == id);
        if (index < 0)
        {
            CloseInlineSubscriptionNameEditor(editor);
            return;
        }

        var previous = _subscriptions[index];
        if (string.Equals(newName, previous.Name, StringComparison.Ordinal))
        {
            CloseInlineSubscriptionNameEditor(editor);
            return;
        }

        _subscriptions[index] = previous with { Name = newName };
        try
        {
            _store.Save(_subscriptions);
            RefreshList();
            SubscriptionsList.SelectedItem = _subscriptions.FirstOrDefault(item => item.Id == id);
            SubscriptionStatusText.Text = "Название подписки изменено.";
        }
        catch
        {
            _subscriptions[index] = previous;
            RefreshList();
            SubscriptionsList.SelectedItem = previous;
            SubscriptionStatusText.Text = "Не удалось сохранить новое название подписки.";
        }
    }

    private static void CloseInlineSubscriptionNameEditor(TextBox editor)
    {
        if (editor.Parent is not StackPanel row)
            return;

        var nameText = row.Children.OfType<TextBlock>().FirstOrDefault();
        var editButton = row.Children.OfType<Button>().FirstOrDefault();
        if (nameText is not null)
            SetAnimatedVisibility(nameText, Visibility.Visible);
        if (editButton is not null)
            SetAnimatedVisibility(editButton, Visibility.Visible);
        SetAnimatedVisibility(editor, Visibility.Collapsed);
    }

    private void VpnPanel_PreviewMouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source)
            return;

        DependencyObject? current = source;
        while (current is not null && current != this)
        {
            if (current is Button or TextBox or ComboBox or ComboBoxItem or
                CheckBox or System.Windows.Controls.Primitives.ScrollBar or Slider or PasswordBox)
                return;

            current = current is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : current is FrameworkContentElement contentElement
                    ? contentElement.Parent
                    : null;
        }

        // Empty panel space clears transient selection and keyboard focus.
        SubscriptionsList.SelectedItem = null;
        ServersList.SelectedItem = null;
        System.Windows.Input.Keyboard.ClearFocus();
    }

    private void SubscriptionMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.ContextMenu is ContextMenu menu)
        {
            if (button.DataContext is VpnSubscription subscription &&
                menu.Items.OfType<MenuItem>().FirstOrDefault(item =>
                    string.Equals(item.Tag as string, "pin", StringComparison.Ordinal)) is { } pinItem)
                pinItem.Header = subscription.IsPinned ? "Открепить" : "Закрепить";

            menu.PlacementTarget = button;
            menu.IsOpen = true;
        }
    }

    private VpnSubscription? GetSubscriptionFromMenu(object sender)
    {
        if (sender is not MenuItem { Parent: ContextMenu menu } ||
            menu.PlacementTarget is not Button { Tag: Guid id })
            return null;

        return _subscriptions.FirstOrDefault(item => item.Id == id);
    }

    private void SubscriptionMenuSettings_Click(object sender, RoutedEventArgs e) =>
        OpenVpnSettings_Click(sender, e);

    private void SubscriptionMenuRouting_Click(object sender, RoutedEventArgs e)
    {
        var subscription = GetSubscriptionFromMenu(sender);
        if (subscription is null)
            return;

        var importedRuleCount = subscription.ImportedRoutingRules?.Count ?? 0;

        var enabled = new CheckBox
        {
            Content = "Включить маршрутизацию приложений напрямую",
            IsChecked = subscription.RoutingEnabled,
            Foreground = new SolidColorBrush(Color.FromRgb(216, 180, 254)),
            Margin = new Thickness(0, 0, 0, 12),
            FontSize = 12
        };
        var ignoreImported = new CheckBox
        {
            Content = "Игнорировать импорт роутинга",
            IsChecked = subscription.IgnoreImportedRouting,
            IsEnabled = importedRuleCount > 0,
            ToolTip = importedRuleCount > 0
                ? $"Игнорировать импортированные правила ({importedRuleCount})."
                : "В этой подписке нет импортированных правил.",
            Foreground = new SolidColorBrush(Color.FromRgb(216, 180, 254)),
            Margin = new Thickness(0, 0, 0, 8),
            FontSize = 12
        };
        var processNames = new TextBox
        {
            Text = subscription.RoutingProcessNames,
            MinHeight = 86,
            Padding = new Thickness(12, 9, 12, 9),
            Background = new SolidColorBrush(Color.FromRgb(8, 6, 13)),
            Foreground = new SolidColorBrush(Color.FromRgb(248, 244, 250)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(57, 38, 75)),
            BorderThickness = new Thickness(1),
            CaretBrush = new SolidColorBrush(Color.FromRgb(192, 132, 252)),
            FontSize = 12,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        var note = new TextBlock
        {
            Text = "Профиль: RU apps direct. Укажите имена .exe через точку с запятой, например telegram.exe; vk.exe. Эти приложения пойдут напрямую, остальной трафик — через VPN. Требуются sing-box и штатный TUN backend; сейчас профиль применяется к Hysteria2 и TUIC.",
            Foreground = new SolidColorBrush(Color.FromRgb(169, 158, 175)),
            FontSize = 10,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 12)
        };
        var importNote = new TextBlock
        {
            Text = $"Импортировано правил: {importedRuleCount}. Поддерживаются ограниченные правила sing-box и Clash с одним proxy и завершающим MATCH; неподдерживаемые конструкции отклоняются при загрузке.",
            Foreground = new SolidColorBrush(Color.FromRgb(169, 158, 175)),
            FontSize = 10,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 14)
        };
        var save = new Button
        {
            Content = "Сохранить", Width = 112, Height = 36, IsDefault = true,
            Background = new SolidColorBrush(Color.FromRgb(124, 58, 237)),
            Foreground = Brushes.White, BorderThickness = new Thickness(0),
            Cursor = System.Windows.Input.Cursors.Hand
        };
        var cancel = new Button
        {
            Content = "Отмена", Width = 92, Height = 36, IsCancel = true,
            Background = new SolidColorBrush(Color.FromRgb(19, 13, 28)),
            Foreground = new SolidColorBrush(Color.FromRgb(216, 180, 254)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(57, 38, 75)),
            BorderThickness = new Thickness(1), Cursor = System.Windows.Input.Cursors.Hand
        };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(cancel);
        actions.Children.Add(save);
        var editorError = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113)),
            FontSize = 10,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12),
            Visibility = Visibility.Collapsed
        };
        var content = new StackPanel { Margin = new Thickness(20) };
        content.Children.Add(new TextBlock { Text = subscription.Name, Foreground = Brushes.White, FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 16) });
        content.Children.Add(enabled);
        content.Children.Add(new TextBlock { Text = "Имена процессов (.exe)", Foreground = new SolidColorBrush(Color.FromRgb(196, 160, 232)), FontSize = 11, Margin = new Thickness(0, 0, 0, 7) });
        content.Children.Add(processNames);
        content.Children.Add(note);
        content.Children.Add(ignoreImported);
        content.Children.Add(importNote);
        content.Children.Add(editorError);
        content.Children.Add(actions);
        VpnModalContent.Content = content;
        ShowVpnModal();
        cancel.Click += (_, _) => CloseSubscriptionEditor();
        save.Click += (_, _) =>
        {
            var names = processNames.Text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (enabled.IsChecked == true && names.Length == 0 &&
                (importedRuleCount == 0 || ignoreImported.IsChecked == true))
            {
                editorError.Text = "Укажите хотя бы один .exe-процесс или добавьте подписку с поддерживаемыми правилами маршрутизации.";
                SetAnimatedVisibility(editorError, Visibility.Visible);
                return;
            }
            var index = _subscriptions.FindIndex(item => item.Id == subscription.Id);
            if (index < 0)
                return;
            var previous = _subscriptions[index];
            var updated = previous with
            {
                RoutingEnabled = enabled.IsChecked == true,
                IgnoreImportedRouting = ignoreImported.IsChecked == true,
                RoutingRuleProfileId = "ru-apps-direct",
                RoutingProcessNames = string.Join(';', names)
            };
            _subscriptions[index] = updated;
            try
            {
                _store.Save(_subscriptions);
                RefreshList();
                SubscriptionsList.SelectedItem = updated;
                SubscriptionStatusText.Text = updated.RoutingEnabled
                    ? $"Маршрутизация для «{updated.Name}» сохранена. Правила применятся при следующем подключении через sing-box."
                    : $"Маршрутизация для «{updated.Name}» отключена.";
                CloseSubscriptionEditor();
            }
            catch
            {
                _subscriptions[index] = previous;
                editorError.Text = "Не удалось сохранить настройки маршрутизации. Предыдущие значения восстановлены.";
                SetAnimatedVisibility(editorError, Visibility.Visible);
            }
        };
    }

    private async void SubscriptionMenuConnectFastest_Click(object sender, RoutedEventArgs e)
    {
        var subscription = GetSubscriptionFromMenu(sender);
        if (subscription is null)
            return;

        if (_isConnecting || _isDisconnecting || _engine.IsConnected)
        {
            SubscriptionStatusText.Text = "Отключите текущее соединение перед выбором другого сервера.";
            return;
        }

        var fastest = (subscription.Servers ?? Array.Empty<VpnServer>())
            .Where(server => server.LatencyMs is > 0)
            .OrderBy(server => server.LatencyMs)
            .FirstOrDefault();
        if (fastest is null)
        {
            SubscriptionStatusText.Text = "Сначала проверьте задержку серверов этой подписки.";
            return;
        }

        SubscriptionsList.SelectedItem = subscription;
        ServersList.SelectedItem = fastest;
        await ConnectToServerAsync(fastest);
    }
    private void SubscriptionMenuPin_Click(object sender, RoutedEventArgs e)
    {
        if (GetSubscriptionFromMenu(sender) is not { } subscription)
            return;

        var index = _subscriptions.FindIndex(item => item.Id == subscription.Id);
        if (index < 0)
            return;

        var previous = _subscriptions[index];
        _subscriptions[index] = previous with { IsPinned = !previous.IsPinned };
        try
        {
            _store.Save(_subscriptions);
            RefreshList();
            SubscriptionsList.SelectedItem = _subscriptions.FirstOrDefault(item => item.Id == subscription.Id);
            SubscriptionStatusText.Text = _subscriptions[index].IsPinned
                ? $"«{subscription.Name}» закреплена в начале списка."
                : $"«{subscription.Name}» откреплена.";
        }
        catch
        {
            _subscriptions[index] = previous;
            RefreshList();
            SubscriptionsList.SelectedItem = previous;
            SubscriptionStatusText.Text = "Не удалось сохранить порядок подписок.";
        }
    }


    private async void SubscriptionMenuRefresh_Click(object sender, RoutedEventArgs e)
    {
        if (GetSubscriptionFromMenu(sender) is not { } subscription ||
            _isRefreshing || _isPinging || _isConnecting || _isDisconnecting)
            return;

        var index = _subscriptions.FindIndex(item => item.Id == subscription.Id);
        if (index < 0)
            return;

        var previous = _subscriptions[index];
        _isRefreshing = true;
        SetBusy(true, $"Обновляю «{subscription.Name}»…");
        try
        {
            var loadResult = await _loader.LoadWithRoutingAsync(previous);
            var updated = ApplySubscriptionMetadata(previous with
            {
                Servers = loadResult.Servers,
                ImportedRoutingRules = loadResult.RoutingRules,
                LastUpdatedAt = DateTimeOffset.UtcNow
            }, loadResult.Metadata);
            _subscriptions[index] = updated;
            _store.Save(_subscriptions);
            _engine.ReconcileSubscriptionServers(updated.Id, loadResult.Servers);
            RefreshList();
            SubscriptionsList.SelectedItem = updated;
            SubscriptionStatusText.Text = $"«{updated.Name}»: серверов — {loadResult.Servers.Count}; правил — {loadResult.RoutingRules.Count}.";
        }
        catch (Exception exception)
        {
            _subscriptions[index] = previous;
            RefreshList();
            SubscriptionsList.SelectedItem = previous;
            SubscriptionStatusText.Text =
                $"Не удалось обновить «{subscription.Name}». Предыдущие данные сохранены. {exception.Message}";
        }
        finally
        {
            _isRefreshing = false;
            SetBusy(false, string.Empty);
        }
    }
    private void SubscriptionMenuPing_Click(object sender, RoutedEventArgs e)
    {
        if (_isRefreshing || _isPinging ||
            GetSubscriptionFromMenu(sender) is not { } subscription)
            return;

        _pingSubscriptionId = subscription.Id;
        PingServers_Click(sender, e);
    }

    private void SubscriptionMenuEdit_Click(object sender, RoutedEventArgs e)
    {
        var subscription = GetSubscriptionFromMenu(sender);
        if (subscription is null)
            return;

        var nameInput = new TextBox
        {
            Text = subscription.Name,
            Style = (Style)FindResource("VpnInput"),
            Height = 42,
            Padding = new Thickness(12, 0, 12, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = new SolidColorBrush(Color.FromRgb(8, 6, 13)),
            Foreground = new SolidColorBrush(Color.FromRgb(248, 244, 250)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(57, 38, 75)),
            BorderThickness = new Thickness(1),
            CaretBrush = new SolidColorBrush(Color.FromRgb(192, 132, 252)),
            FontSize = 13,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        var addressInput = new TextBox
        {
            Text = subscription.Address,
            Style = (Style)FindResource("VpnInput"),
            Height = 112,
            MinHeight = 112,
            Padding = new Thickness(12, 10, 12, 10),
            VerticalContentAlignment = VerticalAlignment.Top,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = new SolidColorBrush(Color.FromRgb(8, 6, 13)),
            Foreground = new SolidColorBrush(Color.FromRgb(248, 244, 250)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(57, 38, 75)),
            BorderThickness = new Thickness(1),
            CaretBrush = new SolidColorBrush(Color.FromRgb(192, 132, 252)),
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalContentAlignment = VerticalAlignment.Top
        };
        var encryptionInfo = new TextBlock
        {
            Text = subscription.IsEncrypted
                ? "Формат источника: зашифрованная ссылка. Обработка выполняется поддерживаемым парсером."
                : "Формат источника: обычная ссылка или конфигурация. Поддержка зависит от формата.",
            Foreground = new SolidColorBrush(Color.FromRgb(196, 160, 232)),
            FontSize = 10,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10)
        };
        var encryptedSubscriptionStatus = new CheckBox
        {
            Content = "Зашифрованная подписка",
            IsChecked = subscription.IsEncrypted,
            IsEnabled = false,
            Style = (Style)FindResource("VpnSettingsToggle"),
            Margin = new Thickness(0)
        };
        var hideServerSettingsInput = new CheckBox
        {
            Content = "Скрыть настройки сервера",
            IsChecked = subscription.HideServerSettings,
            Style = (Style)FindResource("VpnSettingsToggle"),
            Margin = new Thickness(0),
            Cursor = System.Windows.Input.Cursors.Hand
        };
        var allowInsecureInput = new CheckBox
        {
            Content = "Разрешить небезопасное подключение (HTTP)",
            IsChecked = subscription.AllowInsecureConnection,
            Style = (Style)FindResource("VpnSettingsToggle"),
            Margin = new Thickness(0),
            Cursor = System.Windows.Input.Cursors.Hand
        };
        var securityInfo = new TextBlock
        {
            Text = subscription.AllowInsecureConnection
                ? "HTTP включён для этой подписки. Адрес и содержимое могут быть перехвачены или изменены в сети."
                : "HTTP заблокирован. Включайте разрешение только для источника, которому доверяете.",
            Foreground = new SolidColorBrush(Color.FromRgb(169, 158, 175)),
            FontSize = 10,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 18)
        };
        allowInsecureInput.Checked += (_, _) =>
            securityInfo.Text = "Внимание: HTTP не шифрует запросы и ответы. Содержимое подписки может быть подменено.";
        allowInsecureInput.Unchecked += (_, _) =>
            securityInfo.Text = "HTTP заблокирован. Включайте разрешение только для источника, которому доверяете.";
        var saveButton = new Button
        {
            Content = "Сохранить",
            Style = (Style)FindResource("VpnActionButton"),
            Width = 112,
            Height = 36,
            IsDefault = true,
            Background = new SolidColorBrush(Color.FromRgb(124, 58, 237)),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(12, 0, 12, 0),
            Cursor = System.Windows.Input.Cursors.Hand
        };
        var cancelButton = new Button
        {
            Content = "Отмена",
            Style = (Style)FindResource("VpnSecondaryButton"),
            Width = 92,
            Height = 36,
            IsCancel = true,
            Background = new SolidColorBrush(Color.FromRgb(19, 13, 28)),
            Foreground = new SolidColorBrush(Color.FromRgb(216, 180, 254)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(57, 38, 75)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 0, 12, 0),
            Cursor = System.Windows.Input.Cursors.Hand,
            Margin = new Thickness(0, 0, 8, 0)
        };

        var dialogContent = new StackPanel();
        dialogContent.Children.Add(new TextBlock
        {
            Text = "Параметры подписки",
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            Margin = new Thickness(0, 0, 0, 16)
        });
        dialogContent.Children.Add(new TextBlock
        {
            Text = "Название профиля",
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromRgb(169, 158, 175)),
            Margin = new Thickness(0, 0, 0, 7)
        });
        dialogContent.Children.Add(nameInput);
        dialogContent.Children.Add(new TextBlock
        {
            Text = "Ссылка или конфигурация подписки",
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromRgb(169, 158, 175)),
            Margin = new Thickness(0, 14, 0, 7)
        });
        dialogContent.Children.Add(addressInput);
        dialogContent.Children.Add(CreateSubscriptionToggleRow(encryptedSubscriptionStatus, "Зашифрованная подписка", new Thickness(0, 10, 0, 0)));
        dialogContent.Children.Add(CreateSubscriptionToggleRow(hideServerSettingsInput, "Скрыть настройки сервера", new Thickness(0, 12, 0, 0)));
        dialogContent.Children.Add(CreateSubscriptionToggleRow(allowInsecureInput, "Разрешить небезопасное подключение (HTTP)", new Thickness(0, 10, 0, 0)));
        dialogContent.Children.Add(encryptionInfo);
        dialogContent.Children.Add(securityInfo);
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        actions.Children.Add(cancelButton);
        actions.Children.Add(saveButton);
        dialogContent.Children.Add(actions);

        var editorError = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113)),
            FontSize = 10,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12),
            Visibility = Visibility.Collapsed
        };
        dialogContent.Children.Insert(dialogContent.Children.Count - 1, editorError);

        VpnModalContent.Content = dialogContent;
        ShowVpnModal();
        cancelButton.Click += (_, _) => CloseSubscriptionEditor();
        nameInput.Focus();

        saveButton.Click += async (_, _) =>
        {
            var name = nameInput.Text.Trim();
            var address = addressInput.Text.Trim();
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(address))
            {
                if (string.IsNullOrWhiteSpace(name))
                {
                    nameInput.BorderBrush = Brushes.OrangeRed;
                    nameInput.Focus();
                }
                else
                {
                    addressInput.BorderBrush = Brushes.OrangeRed;
                    addressInput.Focus();
                }
                return;
            }

            var index = _subscriptions.FindIndex(item => item.Id == subscription.Id);
            if (index < 0)
            {
                CloseSubscriptionEditor();
                return;
            }

            var previous = _subscriptions[index];
            saveButton.IsEnabled = false;
            cancelButton.IsEnabled = false;
            saveButton.Content = "Проверка…";
            try
            {
                var allowInsecureConnection = allowInsecureInput.IsChecked == true;
                var updated = previous with
                {
                    Name = name,
                    Address = address,
                    HideServerSettings = hideServerSettingsInput.IsChecked == true,
                    AllowInsecureConnection = allowInsecureConnection
                };
                if (!string.Equals(previous.Address, address, StringComparison.Ordinal) ||
                    previous.AllowInsecureConnection != allowInsecureConnection)
                {
                    var loadResult = await _loader.LoadWithRoutingAsync(updated);
                    updated = ApplySubscriptionMetadata(updated with
                    {
                        Servers = loadResult.Servers,
                        ImportedRoutingRules = loadResult.RoutingRules,
                        LastUpdatedAt = DateTimeOffset.UtcNow
                    }, loadResult.Metadata,
                        clearWhenMissing: !string.Equals(previous.Address, address, StringComparison.Ordinal));
                }

                _subscriptions[index] = updated;
                try
                {
                    _store.Save(_subscriptions);
                }
                catch
                {
                    _subscriptions[index] = previous;
                    throw;
                }

                if (!string.Equals(previous.Address, updated.Address, StringComparison.Ordinal))
                    _engine.ReconcileSubscriptionServers(updated.Id, updated.Servers ?? Array.Empty<VpnServer>());

                RefreshList();
                SubscriptionsList.SelectedItem = _subscriptions.FirstOrDefault(item => item.Id == subscription.Id);
                SubscriptionStatusText.Text = "Параметры подписки сохранены.";
                CloseSubscriptionEditor();
            }
            catch (Exception exception)
            {
                saveButton.IsEnabled = true;
                cancelButton.IsEnabled = true;
                saveButton.Content = "Сохранить";
                SubscriptionStatusText.Text = "Не удалось сохранить параметры подписки.";
                editorError.Text = $"Изменения не сохранены. Проверьте ссылку и доступ к источнику. {exception.Message}";
                SetAnimatedVisibility(editorError, Visibility.Visible);
            }
        };

    }

    private async void CloseSubscriptionEditor()
    {
        _vpnModalTransition?.Cancel();
        _vpnModalTransition?.Dispose();
        var transition = new CancellationTokenSource();
        _vpnModalTransition = transition;
        var token = transition.Token;

        if (VpnModalOverlay.Visibility != Visibility.Visible)
            return;

        VpnModalOverlay.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(VpnModalOverlay.Opacity, 0, TimeSpan.FromMilliseconds(145))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
            });
        VpnModalSurface.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(VpnModalSurface.Opacity, 0, TimeSpan.FromMilliseconds(125))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
            });
        if (VpnModalSurface.RenderTransform is ScaleTransform scale)
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(scale.ScaleX, 0.97, TimeSpan.FromMilliseconds(145)));
            scale.BeginAnimation(ScaleTransform.ScaleYProperty,
                new DoubleAnimation(scale.ScaleY, 0.97, TimeSpan.FromMilliseconds(145)));
        }

        try { await Task.Delay(150, token); }
        catch (OperationCanceledException) { return; }

        VpnModalOverlay.Visibility = Visibility.Collapsed;
        VpnModalOverlay.BeginAnimation(UIElement.OpacityProperty, null);
        VpnModalSurface.BeginAnimation(UIElement.OpacityProperty, null);
        VpnModalOverlay.Opacity = 1;
        VpnModalSurface.Opacity = 1;
        VpnModalSurface.RenderTransform = Transform.Identity;
        VpnModalContent.Content = null;
    }

    private void VpnModalOverlay_MouseDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, VpnModalOverlay))
            CloseSubscriptionEditor();
    }

    private void VpnModalOverlay_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Escape)
        {
            CloseSubscriptionEditor();
            e.Handled = true;
        }
    }

    private void SubscriptionServer_Click(object sender, RoutedEventArgs e)
    {
        // Clicking a server inside a subscription only selects it.
        // Establishing a VPN tunnel is an explicit action via the main Connect button.
        if (sender is not Button { Tag: VpnServer server } || _isRefreshing)
            return;

        var subscription = _subscriptions.FirstOrDefault(item =>
            string.Equals(item.Id.ToString("D"), server.SourceSubscriptionId, StringComparison.OrdinalIgnoreCase));
        if (subscription is not null)
            SubscriptionsList.SelectedItem = subscription;

        ServersList.SelectedItem = server;
        e.Handled = true;
    }

    private void SubscriptionMenuRemove_Click(object sender, RoutedEventArgs e)
    {
        if (GetSubscriptionFromMenu(sender) is not { } subscription)
            return;

        var answer = MessageBox.Show(
            Window.GetWindow(this),
            $"Удалить подписку «{subscription.Name}» и её сохранённые серверы?",
            "Удаление подписки",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
            return;

        RemoveSubscription_Click(new Button { Tag = subscription.Id }, e);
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
        PingServersButton.IsEnabled = !busy && !_isPinging;
        SubscriptionInput.IsEnabled = !busy;
        SubscriptionsList.IsEnabled = !busy;
        ServersList.IsEnabled = !busy;
        UpdateConnectionControls();
        if (!string.IsNullOrEmpty(message))
            SubscriptionStatusText.Text = message;
    }
}
