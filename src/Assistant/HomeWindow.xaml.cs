using System;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using System.Globalization;
using System.Collections.Generic;
using System.Windows.Controls;
using System.Windows.Shapes;
using System.Threading.Tasks;

namespace Assistant;

public partial class HomeWindow : Window
{
    private bool _logoGlitchPlayed;
    private bool _isClosingAfterVpnShutdown;
    private bool _isShuttingDown;
    private HardwareMonitorService? _hardwareMonitor;
    private readonly DispatcherTimer _sensorTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool _sensorReadInProgress;
    private readonly Queue<double> _cpuHistory = new();
    private readonly Queue<double> _gpuHistory = new();
    private readonly Queue<double> _ramHistory = new();
    private UIElement? _activeContentPanel;
    private CancellationTokenSource? _navigationTransition;

    public HomeWindow()
    {
        InitializeComponent();
        _activeContentPanel = DashboardPanel;
        Loaded += HomeWindow_Loaded;
        Closing += HomeWindow_Closing;
        DashboardPanel.IsVisibleChanged += DashboardPanel_IsVisibleChanged;
    }

    private void HomeWindow_Loaded(object sender, RoutedEventArgs e)
    {
        PlayLogoGlitchOnce();
        PlayWelcomeSequence();
        StartHardwareMonitoring();
    }

    private async void HomeWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_isClosingAfterVpnShutdown)
            return;

        e.Cancel = true;
        if (_isShuttingDown)
            return;

        _isShuttingDown = true;
        try
        {
            await VpnPanelView.ShutdownAsync();
        }
        catch
        {
            // The broker also terminates its engine when the named pipe closes.
        }

        // Defer the final Close until the current Closing event has fully returned.
        // ShutdownAsync may complete synchronously, in which case calling Close here
        // would re-enter Window.Close while WPF is still processing the first close.
        _ = Dispatcher.BeginInvoke(new Action(() =>
        {
            StopBackgroundAnimations();
            _isClosingAfterVpnShutdown = true;
            Close();
        }), DispatcherPriority.Background);
    }

    private async void HomeWindow_Loaded(object sender, RoutedEventArgs e)
    {
        if (_session.MustChangePassword)
        {
            var passwordDialog = new PasswordChangeDialog(async password =>
            {
                await EnsureFreshSessionAsync();
                await _profileService.ChangePasswordAsync(_session, password);
                _session = _session with { MustChangePassword = false };
                AuthSessionStore.Save(_session);
            }) { Owner = this };

            if (passwordDialog.ShowDialog() != true)
            {
                AuthSessionStore.Clear();
                Close();
                return;
            }
        }

        PlayLogoGlitchOnce();
        PlayWelcomeSequence();
        StartHardwareMonitoring();
        _ = LoadAvatarAsync();
        _ = InitializeAdminAccessAsync();
    }

    private void StopBackgroundAnimations()
    {
        _sensorTimer.Stop();
        StopWelcomeAnimations();
        CancelContentCardEntrance();

        _navigationTransition?.Cancel();
        _navigationTransition?.Dispose();
        _navigationTransition = null;

        foreach (var panel in new UIElement[]
        {
            DashboardPanel, SettingsPanel, ForNewWindowsPanelView, WindowsBuildsPanelView, WindowsSettingsPanelView, VpnPanelView
        })
        {
            panel.BeginAnimation(UIElement.OpacityProperty, null);
            panel.Opacity = 1;

            if (panel.RenderTransform is TranslateTransform transform)
            {
                transform.BeginAnimation(TranslateTransform.XProperty, null);
                transform.BeginAnimation(TranslateTransform.YProperty, null);
                panel.RenderTransform = Transform.Identity;
            }
        }

        // Chart states are stored statically for efficient updates. Stop their
        // dispatcher timers, detach canvas lifecycle handlers, and release references
        // when this window closes.
        foreach (var entry in ChartStates)
        {
            var canvas = entry.Key;
            var state = entry.Value;
            state.Timer?.Stop();
            state.Timer = null;

            if (state.UnloadedHandler is not null)
                canvas.Unloaded -= state.UnloadedHandler;
            if (state.VisibilityChangedHandler is not null)
                canvas.IsVisibleChanged -= state.VisibilityChangedHandler;

            state.UnloadedHandler = null;
            state.VisibilityChangedHandler = null;
        }

        ChartStates.Clear();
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
            var fadeIn = new DoubleAnimation(currentOpacity, 1, AssistantMotion.StandardDuration)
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
        var fadeOut = new DoubleAnimation(currentOpacity, 0, AssistantMotion.QuickDuration)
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

    private async void Dashboard_Click(object sender, RoutedEventArgs e)
    {
        UpdateNavigationSelection(DashboardNavigationButton);
        await NavigateToPanelAsync(DashboardPanel);
    }

    private async void ForNewWindows_Click(object sender, RoutedEventArgs e)
    {
        UpdateNavigationSelection(ForNewWindowsNavigationButton);
        await NavigateToPanelAsync(ForNewWindowsPanelView);
    }

    private async void WindowsBuilds_Click(object sender, RoutedEventArgs e)
    {
        UpdateNavigationSelection(WindowsBuildsNavigationButton);
        await NavigateToPanelAsync(WindowsBuildsPanelView);
        await WindowsBuildsPanelView.RefreshAsync();
    }

    private async void WindowsSettings_Click(object sender, RoutedEventArgs e)
    {
        UpdateNavigationSelection(WindowsSettingsNavigationButton);
        await NavigateToPanelAsync(WindowsSettingsPanelView);
    }

    private async void Vpn_Click(object sender, RoutedEventArgs e)
    {
        UpdateNavigationSelection(VpnNavigationButton);
        await NavigateToPanelAsync(VpnPanelView);
    }

    private void UpdateNavigationSelection(Button? selectedButton)
    {
        var activeBackground = Color.FromRgb(27, 16, 40);
        var activeForeground = Color.FromRgb(233, 213, 255);
        var inactiveForeground = Color.FromRgb(191, 180, 201);

        foreach (var button in new[] { DashboardNavigationButton, ForNewWindowsNavigationButton, WindowsBuildsNavigationButton, WindowsSettingsNavigationButton, VpnNavigationButton })
        {
            var isSelected = ReferenceEquals(button, selectedButton);
            AnimateNavigationBrush(button, Control.BackgroundProperty,
                isSelected ? activeBackground : Colors.Transparent);
            AnimateNavigationBrush(button, Control.ForegroundProperty,
                isSelected ? activeForeground : inactiveForeground);
        }
    }

    private static void AnimateNavigationBrush(Control control, DependencyProperty property, Color targetColor)
    {
        var current = control.GetValue(property) as SolidColorBrush;
        var startColor = current?.Color ?? targetColor;
        var animatedBrush = new SolidColorBrush(startColor);
        control.SetValue(property, animatedBrush);
        animatedBrush.BeginAnimation(SolidColorBrush.ColorProperty,
            new ColorAnimation(startColor, targetColor, AssistantMotion.StandardDuration)
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            });
        animatedBrush.Color = targetColor;
    }

    private async Task NavigateToPanelAsync(UIElement target)
    {
        if (ReferenceEquals(_activeContentPanel, target) && target.Visibility == Visibility.Visible)
            return;

        // Card entrance animations belong to the panel being left. Stop them before
        // starting any other navigation so hidden cards never keep animating.
        CancelContentCardEntrance();

        UIElement[] panels = [DashboardPanel, ForNewWindowsPanelView, WindowsBuildsPanelView, WindowsSettingsPanelView, VpnPanelView];
        var states = panels.ToDictionary(panel => panel, panel => new
        {
            Visible = panel.Visibility == Visibility.Visible,
            Opacity = panel.Opacity,
            X = (panel.RenderTransform as TranslateTransform)?.X ?? 0
        });
        var outgoingPanels = panels.Where(panel => states[panel].Visible && !ReferenceEquals(panel, target)).ToArray();

        _navigationTransition?.Cancel();
        _navigationTransition?.Dispose();
        var transition = new CancellationTokenSource();
        _navigationTransition = transition;
        var token = transition.Token;

        foreach (var panel in panels)
        {
            panel.BeginAnimation(OpacityProperty, null);
            panel.Opacity = states[panel].Opacity;
            panel.RenderTransform = new TranslateTransform(states[panel].X, 0);
            if (!outgoingPanels.Contains(panel) && !ReferenceEquals(panel, target))
            {
                panel.Visibility = Visibility.Collapsed;
                panel.Opacity = 1;
                panel.RenderTransform = Transform.Identity;
            }
        }

        var exitEase = new CubicEase { EasingMode = EasingMode.EaseIn };
        foreach (var panel in outgoingPanels)
        {
            panel.BeginAnimation(OpacityProperty,
                new DoubleAnimation(states[panel].Opacity, 0, AssistantMotion.StandardDuration)
                {
                    EasingFunction = exitEase,
                    FillBehavior = FillBehavior.HoldEnd
                });
            panel.RenderTransform.BeginAnimation(TranslateTransform.XProperty,
                new DoubleAnimation(states[panel].X, -9, AssistantMotion.StandardDuration)
                {
                    EasingFunction = exitEase
                });
        }

        var targetState = states[target];
        var targetStartsVisible = targetState.Visible;
        var targetStartOpacity = targetStartsVisible ? targetState.Opacity : 0;
        var targetStartX = targetStartsVisible ? targetState.X : 13;
        target.Visibility = Visibility.Visible;
        target.Opacity = targetStartOpacity;
        target.RenderTransform = new TranslateTransform(targetStartX, 0);
        target.BeginAnimation(OpacityProperty,
            new DoubleAnimation(targetStartOpacity, 1, AssistantMotion.TransitionDuration)
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                BeginTime = targetStartsVisible ? TimeSpan.Zero : TimeSpan.FromMilliseconds(25),
                FillBehavior = FillBehavior.HoldEnd
            });
        target.RenderTransform.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(targetStartX, 0, AssistantMotion.TransitionDuration)
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });

        _activeContentPanel = target;

        if (ReferenceEquals(target, DashboardPanel))
            AnimateCards([CpuMetricCard, GpuMetricCard, RamMetricCard, DiskMetricCard]);

        try
        {
            await Task.Delay(245, token);
            foreach (var panel in outgoingPanels)
            {
                panel.Visibility = Visibility.Collapsed;
                panel.BeginAnimation(OpacityProperty, null);
                panel.RenderTransform = Transform.Identity;
                panel.Opacity = 1;
            }

            await Task.Delay(140, token);
            target.BeginAnimation(OpacityProperty, null);
            target.RenderTransform = Transform.Identity;
            target.Opacity = 1;
        }
        catch (OperationCanceledException)
        {
            // The next navigation request takes ownership and continues from the current visual state.
        }
    }

    private long _contentCardEntranceGeneration;

    private void CancelContentCardEntrance()
    {
        ++_contentCardEntranceGeneration;

        FrameworkElement[] cards =
        [
            CpuMetricCard, GpuMetricCard, RamMetricCard, DiskMetricCard,
        ];

        foreach (var card in cards)
        {
            card.BeginAnimation(UIElement.OpacityProperty, null);
            card.Opacity = 1;

            var transformGroup = GetMutableCardTransformGroup(card, create: false);
            if (transformGroup is null)
                continue;

            for (var index = 0; index < transformGroup.Children.Count; index++)
            {
                if (transformGroup.Children[index] is not TranslateTransform originalTransform)
                    continue;

                var transform = originalTransform.IsFrozen
                    ? (TranslateTransform)originalTransform.Clone()
                    : originalTransform;
                if (!ReferenceEquals(transform, originalTransform))
                    transformGroup.Children[index] = transform;

                transform.BeginAnimation(TranslateTransform.XProperty, null);
                transform.BeginAnimation(TranslateTransform.YProperty, null);
                transform.X = 0;
                transform.Y = 0;
            }
        }
    }

    private static TransformGroup? GetMutableCardTransformGroup(FrameworkElement card, bool create)
    {
        if (card.RenderTransform is TransformGroup existingGroup)
        {
            var mutableGroup = existingGroup.IsFrozen
                ? (TransformGroup)existingGroup.Clone()
                : existingGroup;
            if (!ReferenceEquals(mutableGroup, existingGroup))
                card.RenderTransform = mutableGroup;
            return mutableGroup;
        }

        if (!create)
            return null;

        var group = new TransformGroup();
        group.Children.Add(new ScaleTransform(1, 1));
        group.Children.Add(new TranslateTransform());
        card.RenderTransform = group;
        return group;
    }

    private static TranslateTransform GetMutableCardTranslateTransform(TransformGroup transformGroup)
    {
        for (var index = 0; index < transformGroup.Children.Count; index++)
        {
            if (transformGroup.Children[index] is not TranslateTransform originalTransform)
                continue;

            var mutableTransform = originalTransform.IsFrozen
                ? (TranslateTransform)originalTransform.Clone()
                : originalTransform;
            if (!ReferenceEquals(mutableTransform, originalTransform))
                transformGroup.Children[index] = mutableTransform;
            return mutableTransform;
        }

        var transform = new TranslateTransform();
        transformGroup.Children.Add(transform);
        return transform;
    }

    private void AnimateCards(FrameworkElement[] cards)
    {
        var generation = ++_contentCardEntranceGeneration;
        for (var index = 0; index < cards.Length; index++)
        {
            var card = cards[index];
            card.BeginAnimation(UIElement.OpacityProperty, null);
            var transformGroup = GetMutableCardTransformGroup(card, create: true)!;
            var transform = GetMutableCardTranslateTransform(transformGroup);

            transform.BeginAnimation(TranslateTransform.YProperty, null);
            transform.Y = 9;
            card.Opacity = 0;
            var delay = TimeSpan.FromMilliseconds(index * 55);
            var duration = AssistantMotion.StandardDuration;

            var fade = new DoubleAnimation(0, 1, duration)
            {
                BeginTime = delay,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            };
            fade.Completed += (_, _) =>
            {
                if (generation != _contentCardEntranceGeneration)
                    return;
                card.BeginAnimation(UIElement.OpacityProperty, null);
                card.Opacity = 1;
            };

            var slide = new DoubleAnimation(9, 0, duration)
            {
                BeginTime = delay,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            };
            slide.Completed += (_, _) =>
            {
                if (generation != _contentCardEntranceGeneration)
                    return;
                transform.BeginAnimation(TranslateTransform.YProperty, null);
                transform.Y = 0;
            };

            card.BeginAnimation(UIElement.OpacityProperty, fade);
            transform.BeginAnimation(TranslateTransform.YProperty, slide);
        }
    }

    private async void StartHardwareMonitoring()
    {
        try
        {
            var hardwareMonitor = await Task.Run(() => new HardwareMonitorService());
            if (_isShuttingDown || _isClosingAfterVpnShutdown)
                return;

            _hardwareMonitor = hardwareMonitor;
            _sensorTimer.Tick += async (_, _) => await RefreshHardwareSnapshotAsync();
            UpdateHardwarePollingState();
        }
        catch
        {
        }
    }

    private void DashboardPanel_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        UpdateHardwarePollingState();
    }

    private void UpdateHardwarePollingState()
    {
        if (DashboardPanel.IsVisible)
        {
            if (_hardwareMonitor is not null && !_isShuttingDown && !_isClosingAfterVpnShutdown)
            {
                _ = RefreshHardwareSnapshotAsync();
                _sensorTimer.Start();
            }
            return;
        }

        _sensorTimer.Stop();
    }

    private async Task RefreshHardwareSnapshotAsync()
    {
        if (_hardwareMonitor is null || _sensorReadInProgress) return;
        _sensorReadInProgress = true;
        try
        {
            var snapshot = await _hardwareMonitor.ReadSnapshotAsync();
            if (_isShuttingDown || _isClosingAfterVpnShutdown || !IsLoaded || !DashboardPanel.IsVisible)
                return;

            CpuNameText.Text = snapshot.CpuName;
            GpuNameText.Text = snapshot.GpuName + " | " + snapshot.GpuMemorySummary;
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

    private sealed class ChartAnimationState
    {
        public double[] DisplayedValues { get; set; } = Array.Empty<double>();
        public double[] TargetValues { get; set; } = Array.Empty<double>();
        public DateTime StartedAt { get; set; }
        public DispatcherTimer? Timer { get; set; }
        public bool VisualsInitialized { get; set; }
        public Line[] GridLines { get; set; } = Array.Empty<Line>();
        public System.Windows.Shapes.Path? FillPath { get; set; }
        public System.Windows.Shapes.Path? StrokePath { get; set; }
        public SolidColorBrush? StrokeBrush { get; set; }
        public LinearGradientBrush? FillBrush { get; set; }
        public RoutedEventHandler? UnloadedHandler { get; set; }
        public DependencyPropertyChangedEventHandler? VisibilityChangedHandler { get; set; }
    }

    private static readonly Dictionary<Canvas, ChartAnimationState> ChartStates = new();

    private static void UpdateChart(Canvas canvas, Queue<double> history, double? value, string color)
    {
        if (!value.HasValue)
            return;

        var target = Math.Clamp(value.Value, 0, 100);
        var previousSample = history.Count == 0 ? target : history.Last();
        var filtered = previousSample + (target - previousSample) * 0.18;

        if (history.Count == 0)
        {
            // Start with a full-width baseline so the first real update can animate smoothly.
            for (var i = 0; i < 36; i++)
                history.Enqueue(filtered);
        }
        else
        {
            history.Dequeue();
            history.Enqueue(filtered);
        }

        var targetValues = history.ToArray();
        if (!ChartStates.TryGetValue(canvas, out var state))
        {
            state = new ChartAnimationState
            {
                DisplayedValues = (double[])targetValues.Clone(),
                TargetValues = (double[])targetValues.Clone()
            };
            ChartStates[canvas] = state;
            state.UnloadedHandler = (_, _) =>
            {
                state.Timer?.Stop();
                state.Timer = null;

                // Detach both lifecycle handlers. Canvas instances can be unloaded and
                // loaded again; retaining this closure would let an obsolete chart state
                // redraw over the new state and accumulate event subscriptions.
                if (state.UnloadedHandler is not null)
                    canvas.Unloaded -= state.UnloadedHandler;
                if (state.VisibilityChangedHandler is not null)
                    canvas.IsVisibleChanged -= state.VisibilityChangedHandler;

                state.UnloadedHandler = null;
                state.VisibilityChangedHandler = null;

                if (ChartStates.TryGetValue(canvas, out var currentState) &&
                    ReferenceEquals(currentState, state))
                    ChartStates.Remove(canvas);
            };
            state.VisibilityChangedHandler = (_, args) =>
            {
                if (args.NewValue is true)
                {
                    if (state.DisplayedValues.Length > 1)
                        Render(state.DisplayedValues);
                    return;
                }

                state.Timer?.Stop();
                state.Timer = null;
                state.DisplayedValues = (double[])state.TargetValues.Clone();
            };

            canvas.Unloaded += state.UnloadedHandler;
            canvas.IsVisibleChanged += state.VisibilityChangedHandler;
        }

        state.Timer?.Stop();

        // Begin from the exact shape currently on screen, not from an old sensor sample.
        var fromValues = state.DisplayedValues.Length == targetValues.Length
            ? (double[])state.DisplayedValues.Clone()
            : (double[])targetValues.Clone();

        state.TargetValues = targetValues;
        state.StartedAt = DateTime.UtcNow;

        var accent = (Color)ColorConverter.ConvertFromString(color);

        void Render(IReadOnlyList<double> values)
        {
            var width = canvas.ActualWidth;
            var height = canvas.ActualHeight;
            if (width <= 1 || height <= 1 || values.Count < 2)
                return;

            if (!state.VisualsInitialized)
            {
                canvas.Children.Clear();
                state.GridLines = new Line[2];
                for (var row = 1; row <= 2; row++)
                {
                    var line = new Line
                    {
                        Stroke = new SolidColorBrush(Color.FromArgb(16, 190, 150, 225)),
                        StrokeThickness = 1,
                        StrokeDashArray = new DoubleCollection { 2, 6 },
                        IsHitTestVisible = false
                    };
                    state.GridLines[row - 1] = line;
                    canvas.Children.Add(line);
                }

                state.FillBrush = new LinearGradientBrush(
                    Color.FromArgb(24, accent.R, accent.G, accent.B),
                    Color.FromArgb(0, accent.R, accent.G, accent.B),
                    new Point(0, 0),
                    new Point(0, 1));
                state.StrokeBrush = new SolidColorBrush(accent);
                state.FillPath = new System.Windows.Shapes.Path
                {
                    Fill = state.FillBrush,
                    IsHitTestVisible = false
                };
                state.StrokePath = new System.Windows.Shapes.Path
                {
                    Stroke = state.StrokeBrush,
                    StrokeThickness = 2,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round,
                    IsHitTestVisible = false
                };
                canvas.Children.Add(state.FillPath);
                canvas.Children.Add(state.StrokePath);
                state.VisualsInitialized = true;
            }

            for (var row = 1; row <= state.GridLines.Length; row++)
            {
                var line = state.GridLines[row - 1];
                line.X2 = width;
                line.Y1 = line.Y2 = row * height / 3;
            }

            var points = new List<Point>(values.Count);
            for (var i = 0; i < values.Count; i++)
            {
                points.Add(new Point(
                    i * width / (values.Count - 1),
                    height - 5 - values[i] / 100d * (height - 10)));
            }

            var curve = new PathFigure { StartPoint = points[0], IsClosed = false };
            for (var i = 0; i < points.Count - 1; i++)
            {
                var p0 = points[Math.Max(0, i - 1)];
                var p1 = points[i];
                var p2 = points[i + 1];
                var p3 = points[Math.Min(points.Count - 1, i + 2)];

                var c1 = new Point(
                    p1.X + (p2.X - p0.X) / 6d,
                    p1.Y + (p2.Y - p0.Y) / 6d);
                var c2 = new Point(
                    p2.X - (p3.X - p1.X) / 6d,
                    p2.Y - (p3.Y - p1.Y) / 6d);

                curve.Segments.Add(new BezierSegment(c1, c2, p2, true));
            }

            var geometry = new PathGeometry(new[] { curve });
            var fill = new PathFigure
            {
                StartPoint = new Point(points[0].X, height),
                IsClosed = true
            };
            fill.Segments.Add(new LineSegment(points[0], true));
            foreach (var segment in curve.Segments)
                fill.Segments.Add(segment.Clone());
            fill.Segments.Add(new LineSegment(new Point(points[^1].X, height), true));

            state.FillPath!.Data = new PathGeometry(new[] { fill });
            state.StrokePath!.Data = geometry;
        }
        if (fromValues.Length != targetValues.Length)
            fromValues = (double[])targetValues.Clone();

        // Hidden dashboard charts should keep their latest sample without running
        // a frame timer for visuals that cannot currently be seen.
        if (!canvas.IsVisible || canvas.ActualWidth <= 1 || canvas.ActualHeight <= 1)
        {
            state.DisplayedValues = (double[])targetValues.Clone();
            state.Timer = null;
            return;
        }

        Render(fromValues);
        state.Timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        state.Timer.Tick += (_, _) =>
        {
            const double durationMs = 1900d;
            var progress = Math.Clamp(
                (DateTime.UtcNow - state.StartedAt).TotalMilliseconds / durationMs,
                0,
                1);

            // Smoothly interpolate every historical point so the whole curve scrolls,
            // rather than snapping the history and animating only its endpoint.
            var eased = progress * progress * (3d - 2d * progress);
            var frame = new double[targetValues.Length];
            for (var i = 0; i < frame.Length; i++)
                frame[i] = fromValues[i] + (targetValues[i] - fromValues[i]) * eased;

            state.DisplayedValues = frame;
            Render(frame);

            if (progress >= 1)
            {
                state.DisplayedValues = (double[])targetValues.Clone();
                state.Timer?.Stop();
                state.Timer = null;
            }
        };
        state.Timer.Start();
    }

    private static string FormatPercent(double? value) => value.HasValue ? value.Value.ToString("0", CultureInfo.GetCultureInfo("ru-RU")) + "%" : "Н/Д";
    private static string FormatGb(double value) => value.ToString("0.0", CultureInfo.GetCultureInfo("ru-RU")) + " ГБ";

    private void PlayWelcomeSequence()
    {

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        void Fade(UIElement element, int delay, int duration = 650)
        {
            element.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(Math.Max(180, duration * 0.65)))
            {
                BeginTime = TimeSpan.FromMilliseconds(delay),
                EasingFunction = ease
            });
        }


        Fade(WelcomeLogoText, 100, 520);
        WelcomeLogoScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.86, 1, TimeSpan.FromMilliseconds(680)) { BeginTime = TimeSpan.FromMilliseconds(90), EasingFunction = ease });
        WelcomeLogoScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.86, 1, TimeSpan.FromMilliseconds(680)) { BeginTime = TimeSpan.FromMilliseconds(90), EasingFunction = ease });

        WelcomeAccentLineScale.BeginAnimation(ScaleTransform.ScaleXProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(560))
            {
                BeginTime = TimeSpan.FromMilliseconds(450),
                EasingFunction = ease
            });
        Fade(WelcomeAccentLine, 450, 350);
        Fade(WelcomeMessageText, 700, 450);

        var overlayFade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(550))
        {
            BeginTime = TimeSpan.FromMilliseconds(2750),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        overlayFade.Completed += async (_, _) =>
        {
            // Closing the window can race the welcome animation's completion callback.
            if (_isShuttingDown || _isClosingAfterVpnShutdown)
                return;

            WelcomeOverlay.Visibility = Visibility.Collapsed;
            StopWelcomeAnimations();
            WelcomeOverlay.Opacity = 1;

            // The dashboard is already the active panel on first launch, so normal
            // navigation will not trigger its card entrance animation.
            AnimateCards([CpuMetricCard, GpuMetricCard, RamMetricCard, DiskMetricCard]);

            await VpnPanelView.StartupAsync();
        };
        WelcomeOverlay.BeginAnimation(OpacityProperty, overlayFade);
    }

    private void StopLogoGlitch()
    {
        WelcomeLogoTopTransform.BeginAnimation(TranslateTransform.XProperty, null);
        WelcomeLogoMiddleTransform.BeginAnimation(TranslateTransform.XProperty, null);
        WelcomeLogoBottomTransform.BeginAnimation(TranslateTransform.XProperty, null);
        WelcomeLogoSliceTop.BeginAnimation(OpacityProperty, null);
        WelcomeLogoSliceMiddle.BeginAnimation(OpacityProperty, null);
        WelcomeLogoSliceBottom.BeginAnimation(OpacityProperty, null);
    }

    private void StopWelcomeAnimations()
    {
        StopLogoGlitch();

        WelcomeOverlay.BeginAnimation(OpacityProperty, null);
        WelcomeLogoText.BeginAnimation(OpacityProperty, null);
        WelcomeLogoScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        WelcomeLogoScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        WelcomeAccentLine.BeginAnimation(OpacityProperty, null);
        WelcomeAccentLineScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        WelcomeMessageText.BeginAnimation(OpacityProperty, null);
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
