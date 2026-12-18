using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using System.Globalization;
using System.Collections.Generic;
using System.Windows.Controls;
using System.Windows.Shapes;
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
    private readonly Queue<double> _ramHistory = new();

    public HomeWindow(AuthSession session)
    {
        InitializeComponent();
        _session = session;
        SidebarUsernameText.Text = session.Username;
        Loaded += HomeWindow_Loaded;
    }

    private void HomeWindow_Loaded(object sender, RoutedEventArgs e)
    {
        PlayLogoGlitchOnce();
        PlayWelcomeSequence();
        StartHardwareMonitoring();
    }

    private async void StartHardwareMonitoring()
    {
        try
        {
            _hardwareMonitor = await Task.Run(() => new HardwareMonitorService());
            await RefreshHardwareSnapshotAsync();
            _sensorTimer.Tick += async (_, _) => await RefreshHardwareSnapshotAsync();
            _sensorTimer.Start();
        }
        catch
        {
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
            RamSummaryText.Text = FormatGb(snapshot.RamTotalGb) + " | " + snapshot.MemoryType;
            RamUsageText.Text = FormatGb(snapshot.RamUsedGb) + " / " + FormatGb(snapshot.RamTotalGb);
            DiskSummaryText.Text = snapshot.Disks.Count == 0
                ? "Накопители не обнаружены"
                : string.Join(Environment.NewLine, snapshot.Disks.Select(d => d.Name + " · " + FormatGb(d.FreeGb) + " свободно из " + FormatGb(d.TotalGb)));
            UpdateChart(CpuChart, _cpuHistory, snapshot.CpuUsage, "#B56CFF");
            UpdateChart(GpuChart, _gpuHistory, snapshot.GpuUsage, "#D0A0FF");
            UpdateChart(RamChart, _ramHistory,
                snapshot.RamTotalGb > 0 ? snapshot.RamUsedGb / snapshot.RamTotalGb * 100 : null, "#9B6BFF");

        }
        catch
        {

        }
        finally { _sensorReadInProgress = false; }
    }

    private static void UpdateChart(Canvas canvas, Queue<double> history, double? value, string color)
    {
        if (value.HasValue)
        {
            history.Enqueue(Math.Clamp(value.Value, 0, 100));
            while (history.Count > 36)
                history.Dequeue();
        }

        canvas.Children.Clear();
        var width = canvas.ActualWidth;
        var height = canvas.ActualHeight;
        if (width <= 1 || height <= 1 || history.Count < 2)
            return;

        var values = history.ToArray();
        var accent = (Color)ColorConverter.ConvertFromString(color);

        for (var row = 1; row <= 2; row++)
        {
            canvas.Children.Add(new Line
            {
                X1 = 0,
                X2 = width,
                Y1 = row * height / 3,
                Y2 = row * height / 3,
                Stroke = new SolidColorBrush(Color.FromArgb(22, 190, 150, 225)),
                StrokeThickness = 1,
                StrokeDashArray = new DoubleCollection { 2, 5 }
            });
        }

        var points = new List<Point>(values.Length);
        for (var i = 0; i < values.Length; i++)
        {
            var pointX = i * width / (values.Length - 1);
            var pointY = height - 5 - values[i] / 100d * (height - 10);
            points.Add(new Point(pointX, pointY));
        }

        var smoothFigure = new PathFigure { StartPoint = points[0], IsClosed = false };
        for (var i = 0; i < points.Count - 1; i++)
        {
            var previous = points[Math.Max(0, i - 1)];
            var current = points[i];
            var next = points[i + 1];
            var following = points[Math.Min(points.Count - 1, i + 2)];
            var control1 = new Point(
                current.X + (next.X - previous.X) / 6d,
                current.Y + (next.Y - previous.Y) / 6d);
            var control2 = new Point(
                next.X - (following.X - current.X) / 6d,
                next.Y - (following.Y - current.Y) / 6d);
            smoothFigure.Segments.Add(new BezierSegment(control1, control2, next, true));
        }

        var glowGeometry = new PathGeometry(new[] { smoothFigure });
        var glow = new System.Windows.Shapes.Path
        {
            Data = glowGeometry,
            Stroke = new SolidColorBrush(Color.FromArgb(55, accent.R, accent.G, accent.B)),
            StrokeThickness = 8,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round
        };
        var line = new System.Windows.Shapes.Path
        {
            Data = glowGeometry,
            Stroke = new SolidColorBrush(accent),
            StrokeThickness = 2.2,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round
        };

        var fillFigure = new PathFigure { StartPoint = new Point(points[0].X, height), IsClosed = true };
        fillFigure.Segments.Add(new LineSegment(points[0], true));
        foreach (var segment in smoothFigure.Segments)
            fillFigure.Segments.Add(segment.Clone());
        fillFigure.Segments.Add(new LineSegment(new Point(points[^1].X, height), true));

        var fill = new System.Windows.Shapes.Path
        {
            Data = new PathGeometry(new[] { fillFigure }),
            Fill = new LinearGradientBrush(
                Color.FromArgb(48, accent.R, accent.G, accent.B),
                Color.FromArgb(0, accent.R, accent.G, accent.B),
                new Point(0, 0), new Point(0, 1))
        };

        var lastPoint = points[^1];
        var pointHalo = new Ellipse
        {
            Width = 12,
            Height = 12,
            Fill = new SolidColorBrush(Color.FromArgb(45, accent.R, accent.G, accent.B))
        };
        Canvas.SetLeft(pointHalo, lastPoint.X - 6);
        Canvas.SetTop(pointHalo, lastPoint.Y - 6);
        var pointCore = new Ellipse
        {
            Width = 5,
            Height = 5,
            Fill = new SolidColorBrush(Color.FromRgb(245, 225, 255))
        };
        Canvas.SetLeft(pointCore, lastPoint.X - 2.5);
        Canvas.SetTop(pointCore, lastPoint.Y - 2.5);

        canvas.Children.Add(fill);
        canvas.Children.Add(glow);
        canvas.Children.Add(line);
        canvas.Children.Add(pointHalo);
        canvas.Children.Add(pointCore);

        var fade = new DoubleAnimation(0.55, 1, TimeSpan.FromMilliseconds(520))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        canvas.BeginAnimation(UIElement.OpacityProperty, fade);
    }

    private static string FormatPercent(double? value) => value.HasValue ? value.Value.ToString("0", CultureInfo.GetCultureInfo("ru-RU")) + "%" : "Н/Д";
    private static string FormatGb(double value) => value.ToString("0.0", CultureInfo.GetCultureInfo("ru-RU")) + " ГБ";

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
