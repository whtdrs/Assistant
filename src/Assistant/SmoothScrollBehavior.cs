using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace Assistant;

/// <summary>
/// Provides continuous, velocity-based wheel scrolling for ScrollViewer controls.
/// Wheel input updates a destination; a single render-loop spring follows it.
/// </summary>
public static class SmoothScrollBehavior
{
    public static readonly DependencyProperty IsEnabledProperty =
        DependencyProperty.RegisterAttached("IsEnabled", typeof(bool), typeof(SmoothScrollBehavior),
            new PropertyMetadata(false, OnIsEnabledChanged));

    private static readonly DependencyProperty StateProperty =
        DependencyProperty.RegisterAttached("State", typeof(ScrollAnimationState), typeof(SmoothScrollBehavior));

    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);
    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ScrollViewer viewer)
            return;

        if ((bool)e.NewValue)
        {
            viewer.PreviewMouseWheel += OnPreviewMouseWheel;
            viewer.Unloaded += OnViewerUnloaded;
            return;
        }

        viewer.PreviewMouseWheel -= OnPreviewMouseWheel;
        viewer.Unloaded -= OnViewerUnloaded;
        if (viewer.GetValue(StateProperty) is ScrollAnimationState state)
            state.Dispose();
        viewer.ClearValue(StateProperty);
    }

    private static void OnViewerUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is not ScrollViewer viewer)
            return;

        if (viewer.GetValue(StateProperty) is ScrollAnimationState state)
            state.Dispose();
        viewer.ClearValue(StateProperty);
    }

    private static void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer viewer || e.Handled || viewer.ScrollableHeight <= 0)
            return;

        var nearestViewer = FindNearestScrollViewer(e.OriginalSource as DependencyObject);
        if (nearestViewer is not null &&
            !ReferenceEquals(nearestViewer, viewer) &&
            CanScroll(nearestViewer, e.Delta))
            return;

        if (!CanScroll(viewer, e.Delta))
            return;

        var state = (ScrollAnimationState?)viewer.GetValue(StateProperty);
        if (state is null)
        {
            state = new ScrollAnimationState(viewer);
            viewer.SetValue(StateProperty, state);
        }

        // Match Windows wheel settings: the configured number of lines per notch,
        // with a conventional 16-DIP line height for pixel-scrolling surfaces.
        // "Scroll one screen at a time" follows the viewport height.
        var lines = SystemParameters.WheelScrollLines;
        var lineUnit = viewer.CanContentScroll ? 1d : 16d;
        var distance = lines == 0
            ? 0
            : lines == int.MaxValue
                ? Math.Max(1, viewer.ViewportHeight)
                : Math.Max(1, lines) * lineUnit;
        if (distance <= 0)
            return;

        var notches = e.Delta / 120d;
        state.AddWheelInput(-notches * distance);
        e.Handled = true;
    }

    private static bool CanScroll(ScrollViewer viewer, int delta)
    {
        const double edgeTolerance = 0.5;
        var state = (ScrollAnimationState?)viewer.GetValue(StateProperty);
        var effectiveOffset = state?.TargetOffset ?? viewer.VerticalOffset;
        var maxOffset = viewer.ScrollableHeight;

        return delta > 0
            ? effectiveOffset > edgeTolerance
            : delta < 0 && effectiveOffset < maxOffset - edgeTolerance;
    }

    private static ScrollViewer? FindNearestScrollViewer(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is ScrollViewer viewer)
                return viewer;

            source = source is Visual or Visual3D
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }

        return null;
    }

    private sealed class ScrollAnimationState : IDisposable
    {
        // Short, non-overshooting smoothing. The wheel distance remains native;
        // only the movement between offsets is eased.
        private const double SmoothingTimeSeconds = 0.055;
        private const double PositionEpsilon = 0.12;
        private const double VelocityEpsilon = 1.5;

        private readonly ScrollViewer _viewer;
        private TimeSpan? _lastRenderTime;
        private double _position;
        private double _velocity;
        private bool _isApplyingOffset;
        private bool _isRendering;

        public double TargetOffset { get; private set; }

        public ScrollAnimationState(ScrollViewer viewer)
        {
            _viewer = viewer;
            _position = viewer.VerticalOffset;
            TargetOffset = _position;
            _viewer.ScrollChanged += Viewer_ScrollChanged;
        }

        public void AddWheelInput(double delta)
        {
            TargetOffset = Math.Clamp(TargetOffset + delta, 0, _viewer.ScrollableHeight);
            if (Math.Abs(TargetOffset - _position) < PositionEpsilon &&
                Math.Abs(_velocity) < VelocityEpsilon)
            {
                StopRendering();
                return;
            }

            StartRendering();
        }

        private void StartRendering()
        {
            if (_isRendering)
                return;

            _isRendering = true;
            _lastRenderTime = null;
            CompositionTarget.Rendering += OnRendering;
        }

        private void StopRendering()
        {
            if (!_isRendering)
                return;

            CompositionTarget.Rendering -= OnRendering;
            _isRendering = false;
            _lastRenderTime = null;
        }

        private void OnRendering(object? sender, EventArgs e)
        {
            if (_viewer.IsLoaded is false)
            {
                StopRendering();
                return;
            }

            if (e is not System.Windows.Media.RenderingEventArgs renderingArgs)
                return;

            var now = renderingArgs.RenderingTime;
            var deltaTime = _lastRenderTime is null
                ? 1.0 / 60.0
                : Math.Clamp((now - _lastRenderTime.Value).TotalSeconds, 1.0 / 240.0, 0.05);
            _lastRenderTime = now;

            // Exponential ease toward the Windows-sized wheel destination.
            // No spring bounce, overshoot, or artificial momentum after input stops.
            var blend = 1d - Math.Exp(-deltaTime / SmoothingTimeSeconds);
            var previousPosition = _position;
            _position += (TargetOffset - _position) * blend;
            _velocity = deltaTime > 0 ? (_position - previousPosition) / deltaTime : 0;

            if (Math.Abs(TargetOffset - _position) <= PositionEpsilon &&
                Math.Abs(_velocity) <= VelocityEpsilon)
            {
                _position = TargetOffset;
                _velocity = 0;
                ApplyOffset(_position);
                StopRendering();
                return;
            }

            ApplyOffset(_position);
        }

        private void ApplyOffset(double offset)
        {
            _isApplyingOffset = true;
            try
            {
                _viewer.ScrollToVerticalOffset(Math.Clamp(offset, 0, _viewer.ScrollableHeight));
            }
            finally
            {
                _isApplyingOffset = false;
            }
        }

        private void Viewer_ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (_isApplyingOffset)
                return;

            if (Math.Abs(e.VerticalChange) > 0.01)
            {
                // Scrollbar dragging, keyboard navigation and external scrolling
                // immediately become the new spring origin.
                _position = _viewer.VerticalOffset;
                TargetOffset = _position;
                _velocity = 0;
                StopRendering();
                return;
            }

            // Keep the destination valid if content or viewport dimensions change.
            var clampedTarget = Math.Clamp(TargetOffset, 0, _viewer.ScrollableHeight);
            if (Math.Abs(clampedTarget - TargetOffset) > 0.01)
            {
                TargetOffset = clampedTarget;
                _position = Math.Clamp(_position, 0, _viewer.ScrollableHeight);
                _velocity = 0;
                if (Math.Abs(TargetOffset - _position) > PositionEpsilon)
                    StartRendering();
            }
        }

        public void Dispose()
        {
            StopRendering();
            _viewer.ScrollChanged -= Viewer_ScrollChanged;
        }
    }
}
