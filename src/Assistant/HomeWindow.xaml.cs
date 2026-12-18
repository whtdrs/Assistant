using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using System.Threading.Tasks;
using Assistant.Services;

namespace Assistant;

public partial class HomeWindow : Window
{
    private readonly AuthSession _session;
    private readonly AuthService _authService = new();
    private bool _logoGlitchPlayed;
    private HardwareMonitorService? _hardwareMonitor;
    private readonly DispatcherTimer _sensorTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool _sensorReadInProgress;
    private readonly Queue<double> _cpuHistory = new();
    private readonly Queue<double> _gpuHistory = new();

    public HomeWindow(AuthSession session)
    {
        InitializeComponent();
        _session = session;
        SidebarUsernameText.Text = session.Username;
        Loaded += HomeWindow_Loaded;
        Closed += (_, _) => _sensorTimer.Stop();
    }

    private void HomeWindow_Loaded(object sender, RoutedEventArgs e)
    {
        PlayLogoGlitchOnce();
        PlayWelcomeSequence();
        StartHardwareMonitoring();
    }

    private async void StartHardwareMonitoring()
    {
        SensorStatusText.Text = "ЗАПУСК ЛОКАЛЬНЫХ ДАТЧИКОВ";
        try
        {
            _hardwareMonitor = await Task.Run(() => new HardwareMonitorService());
            await RefreshHardwareSnapshotAsync();
            _sensorTimer.Tick += async (_, _) => await RefreshHardwareSnapshotAsync();
            _sensorTimer.Start();
        }
        catch
        {
            SensorStatusText.Text = "ЧАСТЬ ДАТЧИКОВ НЕДОСТУПНА";
        }
    }

    private async Task RefreshHardwareSnapshotAsync()
    {
        if (_hardwareMonitor is null || _sensorReadInProgress) return;
        _sensorReadInProgress = true;
        try
        {
            var snapshot = await _hardwareMonitor.ReadSnapshotAsync();
            CpuNameText.Text = snapshot.CpuName;
            GpuNameText.Text = snapshot.GpuName;
            CpuUsageText.Text = FormatPercent(snapshot.CpuUsage);
            GpuUsageText.Text = FormatPercent(snapshot.GpuUsage);
            SetProgress(CpuUsageBar, snapshot.CpuUsage);
            SetProgress(GpuUsageBar, snapshot.GpuUsage);
            RamSummaryText.Text = FormatGb(snapshot.RamTotalGb) + " | " + snapshot.MemoryType;
            RamUsageText.Text = FormatGb(snapshot.RamUsedGb) + " / " + FormatGb(snapshot.RamTotalGb);
            SetProgress(RamUsageBar, snapshot.RamTotalGb > 0 ? snapshot.RamUsedGb / snapshot.RamTotalGb * 100 : null);
            DiskSummaryText.Text = snapshot.Disks.Count == 0
                ? "Накопители не обнаружены"
                : string.Join(Environment.NewLine, snapshot.Disks.Select(d => d.Name + " · " + FormatGb(d.FreeGb) + " свободно из " + FormatGb(d.TotalGb)));
            AddHistory(_cpuHistory, snapshot.CpuUsage);
            AddHistory(_gpuHistory, snapshot.GpuUsage);
            UpdateGraph(UsageGraphCpu, _cpuHistory);
            UpdateGraph(UsageGraphGpu, _gpuHistory);
            GraphEmptyText.Visibility = _cpuHistory.Count > 1 || _gpuHistory.Count > 1 ? Visibility.Collapsed : Visibility.Visible;
            SensorStatusText.Text = snapshot.CpuUsage.HasValue && snapshot.GpuUsage.HasValue ? "ДАТЧИКИ АКТИВНЫ" : "ЧАСТЬ ДАННЫХ НЕДОСТУПНА";
        }
        catch
        {
            SensorStatusText.Text = "ОШИБКА ЧТЕНИЯ ДАТЧИКОВ";
        }
        finally { _sensorReadInProgress = false; }
    }

    private static string FormatPercent(double? value) => value.HasValue ? value.Value.ToString("0", CultureInfo.GetCultureInfo("ru-RU")) + "%" : "Н/Д";
    private static string FormatGb(double value) => value.ToString("0.0", CultureInfo.GetCultureInfo("ru-RU")) + " ГБ";

    private static void SetProgress(System.Windows.Controls.Border bar, double? value)
    {
        var percentage = value.HasValue ? Math.Clamp(value.Value, 0, 100) : 0;
        bar.Width = bar.Parent is FrameworkElement parent ? Math.Max(0, parent.ActualWidth * percentage / 100) : 0;
    }

    private static void AddHistory(Queue<double> history, double? value)
    {
        if (!value.HasValue) return;
        history.Enqueue(Math.Clamp(value.Value, 0, 100));
        while (history.Count > 60) history.Dequeue();
    }

    private static void UpdateGraph(System.Windows.Shapes.Polyline graph, Queue<double> history)
    {
        if (history.Count < 2) return;
        var values = history.ToArray();
        var points = new PointCollection();
        for (var i = 0; i < values.Length; i++)
            points.Add(new Point(i * 100d / (values.Length - 1), 100d - values[i]));
        graph.Points = points;
    }

    private void PlayWelcomeSequence()
    {
        WelcomeUsernameText.Text = _session.Username;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        void Fade(UIElement element, int delay, int duration = 650)
        {
            element.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(duration))
            {
                BeginTime = TimeSpan.FromMilliseconds(delay),
                EasingFunction = ease
            });
        }


        Fade(WelcomeStatusText, 120, 600);
        Fade(WelcomeLogoText, 180, 800);
        WelcomeLogoScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.86, 1, TimeSpan.FromMilliseconds(1050)) { BeginTime = TimeSpan.FromMilliseconds(150), EasingFunction = ease });
        WelcomeLogoScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.86, 1, TimeSpan.FromMilliseconds(1050)) { BeginTime = TimeSpan.FromMilliseconds(150), EasingFunction = ease });

        WelcomeAccentLine.BeginAnimation(WidthProperty, new DoubleAnimation(0, 250, TimeSpan.FromMilliseconds(850))
        {
            BeginTime = TimeSpan.FromMilliseconds(700),
            EasingFunction = ease
        });
        Fade(WelcomeAccentLine, 700, 500);
        Fade(WelcomeMessageText, 1050, 700);
        Fade(WelcomeUserPlate, 1650, 700);

        var overlayFade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(850))
        {
            BeginTime = TimeSpan.FromMilliseconds(4300),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        overlayFade.Completed += (_, _) => WelcomeOverlay.Visibility = Visibility.Collapsed;
        WelcomeOverlay.BeginAnimation(OpacityProperty, overlayFade);
    }

    private void PlayLogoGlitchOnce()
    {
        if (_logoGlitchPlayed)
            return;

        _logoGlitchPlayed = true;
        const int cycleDurationMs = 3200;

        DoubleAnimationUsingKeyFrames Track(params (int Time, double Value)[] frames)
        {
            var animation = new DoubleAnimationUsingKeyFrames
            {
                Duration = TimeSpan.FromMilliseconds(cycleDurationMs),
                RepeatBehavior = RepeatBehavior.Forever,
                FillBehavior = FillBehavior.HoldEnd
            };

            foreach (var frame in frames)
            {
                animation.KeyFrames.Add(new EasingDoubleKeyFrame(
                    frame.Value,
                    KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(frame.Time)))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
                });
            }

            return animation;
        }

        // Start the first glitch immediately; keep later cycles evenly spaced.
        WelcomeLogoTopTransform.BeginAnimation(TranslateTransform.XProperty, Track(
            (0, -31), (130, 24), (270, -19), (410, 14),
            (570, -8), (760, 0), (cycleDurationMs, 0)));
        WelcomeLogoMiddleTransform.BeginAnimation(TranslateTransform.XProperty, Track(
            (0, 28), (150, -26), (290, 20), (430, -15),
            (590, 9), (780, 0), (cycleDurationMs, 0)));
        WelcomeLogoBottomTransform.BeginAnimation(TranslateTransform.XProperty, Track(
            (0, -25), (170, 30), (310, -18), (450, 13),
            (610, -7), (800, 0), (cycleDurationMs, 0)));

        WelcomeLogoSliceTop.BeginAnimation(OpacityProperty, Track(
            (0, 1), (130, 0.18), (270, 0.95), (410, 0.12),
            (570, 0.82), (760, 0), (cycleDurationMs, 0)));
        WelcomeLogoSliceMiddle.BeginAnimation(OpacityProperty, Track(
            (0, 0.96), (150, 0.14), (290, 1), (430, 0.10),
            (590, 0.78), (780, 0), (cycleDurationMs, 0)));
        WelcomeLogoSliceBottom.BeginAnimation(OpacityProperty, Track(
            (0, 1), (170, 0.16), (310, 0.92), (450, 0.12),
            (610, 0.84), (800, 0), (cycleDurationMs, 0)));
    }

    private async void SignOut_Click(object sender, RoutedEventArgs e)
    {
        _sensorTimer.Stop();
        SignOutButton.IsEnabled = false;
        SignOutButton.ToolTip = "Выход из аккаунта...";

        try
        {
            await _authService.SignOutAsync(_session);
        }
        catch
        {
            // Local credentials are still removed if the server is unreachable.
        }

        AuthSessionStore.Clear();

        var loginWindow = new MainWindow();
        loginWindow.Show();
        Close();
    }
}
