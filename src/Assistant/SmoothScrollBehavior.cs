using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Assistant;

/// <summary>
/// Adds eased wheel scrolling to ScrollViewer controls without changing their
/// layout or replacing their native scrollbars. Nested viewers are handled by
/// the innermost viewer under the pointer.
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
            state.StopTracking();
        viewer.ClearValue(StateProperty);
    }

    private static void OnViewerUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is not ScrollViewer viewer)
            return;

        if (viewer.GetValue(StateProperty) is ScrollAnimationState state)
            state.StopTracking();
        viewer.ClearValue(StateProperty);
    }

    private static void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer viewer || e.Handled ||
            viewer.ScrollableHeight <= 0)
            return;

        var nearestViewer = FindNearestScrollViewer(e.OriginalSource as DependencyObject);
        if (nearestViewer is not null &&
            !ReferenceEquals(nearestViewer, viewer) &&
            CanScroll(nearestViewer, e.Delta))
            return;

        if (!CanScroll(viewer, e.Delta))
            return;

        var direction = Math.Sign(e.Delta);

        var state = (ScrollAnimationState?)viewer.GetValue(StateProperty);
        if (state is null)
        {
            state = new ScrollAnimationState(viewer);
            viewer.SetValue(StateProperty, state);
        }

        var lines = Math.Max(1, SystemParameters.WheelScrollLines);
        var distance = lines == int.MaxValue ? 192 : lines * 48d;
        var target = Math.Clamp(state.TargetOffset - (direction * distance), 0, viewer.ScrollableHeight);
        state.AnimateTo(target);
        e.Handled = true;
    }

    private static bool CanScroll(ScrollViewer viewer, int delta)
    {
        const double edgeTolerance = 0.5;

        // During an eased wheel animation VerticalOffset can lag behind the
        // destination. Use the destination when deciding whether a nested
        // viewer should consume the wheel event or let its parent handle it.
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
            source = source is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }
        return null;
    }

    private sealed class ScrollAnimationState : Animatable
    {
        private readonly ScrollViewer _viewer;
        private bool _applyingAnimatedOffset;
        private long _animationGeneration;

        private static readonly DependencyProperty AnimatedOffsetProperty =
            DependencyProperty.Register(nameof(AnimatedOffset), typeof(double), typeof(ScrollAnimationState),
                new PropertyMetadata(0d, OnAnimatedOffsetChanged));

        public double AnimatedOffset
        {
            get => (double)GetValue(AnimatedOffsetProperty);
            private set => SetValue(AnimatedOffsetProperty, value);
        }

        public double TargetOffset { get; private set; }

        public ScrollAnimationState(ScrollViewer viewer)
        {
            _viewer = viewer;
            TargetOffset = viewer.VerticalOffset;
            AnimatedOffset = viewer.VerticalOffset;
            _viewer.ScrollChanged += Viewer_ScrollChanged;
        }

        public void AnimateTo(double target)
        {
            var generation = ++_animationGeneration;
            var currentOffset = AnimatedOffset;
            BeginAnimation(AnimatedOffsetProperty, null);
            AnimatedOffset = currentOffset;
            TargetOffset = target;

            var animation = new DoubleAnimation(currentOffset, target, TimeSpan.FromMilliseconds(Math.Clamp(170 + Math.Abs(target - currentOffset) * 0.22, 190, 250)))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.Stop
            };
            animation.Completed += (_, _) =>
            {
                if (generation != _animationGeneration)
                    return;

                AnimatedOffset = target;
                BeginAnimation(AnimatedOffsetProperty, null);
            };
            BeginAnimation(AnimatedOffsetProperty, animation, HandoffBehavior.SnapshotAndReplace);
        }

        public void StopTracking()
        {
            _animationGeneration++;
            _viewer.ScrollChanged -= Viewer_ScrollChanged;
            BeginAnimation(AnimatedOffsetProperty, null);
        }

        private void Viewer_ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            if (_applyingAnimatedOffset)
                return;

            // Extent/viewport changes are not user scrolling. Keep the active
            // animation alive, but clamp its destination to the new scroll range.
            if (Math.Abs(e.VerticalChange) < 0.01)
            {
                var clampedTarget = Math.Clamp(TargetOffset, 0, _viewer.ScrollableHeight);
                if (Math.Abs(clampedTarget - TargetOffset) >= 0.01)
                    AnimateTo(clampedTarget);
                return;
            }

            // Scrollbar dragging, keyboard navigation and external ScrollTo calls
            // must become the new origin for the next animated wheel movement.
            _animationGeneration++;
            BeginAnimation(AnimatedOffsetProperty, null);
            TargetOffset = _viewer.VerticalOffset;
            AnimatedOffset = TargetOffset;
        }

        private void ApplyAnimatedOffset(double offset)
        {
            _applyingAnimatedOffset = true;
            try
            {
                _viewer.ScrollToVerticalOffset(offset);
            }
            finally
            {
                _applyingAnimatedOffset = false;
            }
        }

        protected override Freezable CreateInstanceCore() => new ScrollAnimationState(_viewer);

        private static void OnAnimatedOffsetChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is ScrollAnimationState state)
                state.ApplyAnimatedOffset((double)e.NewValue);
        }
    }
}
