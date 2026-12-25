using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Assistant;

/// <summary>
/// A left-aligned wrapping panel that animates existing children to their new
/// positions whenever visibility or available width changes.
/// </summary>
public sealed class AnimatedWrapPanel : Panel
{
    private sealed class ChildAnimationState
    {
        public int Generation { get; set; }
    }

    private readonly Dictionary<UIElement, Point> _lastPositions = new();
    private readonly Dictionary<UIElement, ChildAnimationState> _animationStates = new();
    private bool _hasArranged;

    public static readonly DependencyProperty ItemSpacingProperty =
        DependencyProperty.Register(nameof(ItemSpacing), typeof(double), typeof(AnimatedWrapPanel),
            new FrameworkPropertyMetadata(10d, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty LineSpacingProperty =
        DependencyProperty.Register(nameof(LineSpacing), typeof(double), typeof(AnimatedWrapPanel),
            new FrameworkPropertyMetadata(10d, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public double ItemSpacing { get => (double)GetValue(ItemSpacingProperty); set => SetValue(ItemSpacingProperty, value); }
    public double LineSpacing { get => (double)GetValue(LineSpacingProperty); set => SetValue(LineSpacingProperty, value); }

    protected override Size MeasureOverride(Size availableSize)
    {
        var visible = GetVisibleChildren();
        var x = 0d;
        var y = 0d;
        var lineHeight = 0d;
        var maxWidth = double.IsInfinity(availableSize.Width) ? double.PositiveInfinity : availableSize.Width;

        foreach (UIElement child in visible)
        {
            child.Measure(new Size(maxWidth, double.PositiveInfinity));
            var desired = child.DesiredSize;
            var margin = child is FrameworkElement element ? element.Margin : new Thickness();
            var width = desired.Width + margin.Left + margin.Right;
            var height = desired.Height + margin.Top + margin.Bottom;

            if (x > 0 && x + width > maxWidth)
            {
                x = 0;
                y += lineHeight + LineSpacing;
                lineHeight = 0;
            }

            x += width + ItemSpacing;
            lineHeight = Math.Max(lineHeight, height);
        }

        var desiredWidth = double.IsInfinity(maxWidth) ? x : maxWidth;
        return new Size(desiredWidth, y + lineHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var visible = GetVisibleChildren();
        var x = 0d;
        var y = 0d;
        var lineHeight = 0d;
        var nextPositions = new Dictionary<UIElement, Point>();

        foreach (UIElement child in visible)
        {
            var desired = child.DesiredSize;
            var margin = child is FrameworkElement element ? element.Margin : new Thickness();
            var width = desired.Width + margin.Left + margin.Right;
            var height = desired.Height + margin.Top + margin.Bottom;

            if (x > 0 && x + width > finalSize.Width)
            {
                x = 0;
                y += lineHeight + LineSpacing;
                lineHeight = 0;
            }

            var location = new Point(x + margin.Left, y + margin.Top);
            child.Arrange(new Rect(location, desired));
            nextPositions[child] = location;

            if (_hasArranged &&
                (!_lastPositions.TryGetValue(child, out var previousLocation) ||
                 previousLocation != location))
            {
                AnimateChildToPosition(child, location);
            }

            x += width + ItemSpacing;
            lineHeight = Math.Max(lineHeight, height);
        }

        foreach (var child in _animationStates.Keys.Where(child => !nextPositions.ContainsKey(child)).ToArray())
        {
            // Removed and collapsed children are not being rendered. Invalidate callbacks
            // and detach their clocks now instead of animating invisible visuals until the
            // duration expires. A child shown again will enter as a fresh visible item.
            _animationStates[child].Generation++;
            child.BeginAnimation(UIElement.OpacityProperty, null);
            child.Opacity = 1;

            if (child.RenderTransform is TranslateTransform transform)
            {
                transform.BeginAnimation(TranslateTransform.XProperty, null);
                transform.BeginAnimation(TranslateTransform.YProperty, null);
                transform.X = 0;
                transform.Y = 0;
            }

            _animationStates.Remove(child);
        }

        _lastPositions.Clear();
        foreach (var entry in nextPositions)
            _lastPositions[entry.Key] = entry.Value;

        _hasArranged = true;
        return finalSize;
    }

    private void AnimateChildToPosition(UIElement child, Point location)
    {
        if (!_animationStates.TryGetValue(child, out var state))
        {
            state = new ChildAnimationState();
            _animationStates.Add(child, state);
        }

        var generation = ++state.Generation;
        var transform = child.RenderTransform as TranslateTransform;
        if (transform is null)
        {
            transform = new TranslateTransform();
            child.RenderTransform = transform;
        }

        // Read effective animated values before removing clocks so a new layout
        // animation continues from the currently rendered frame.
        var currentX = transform.X;
        var currentY = transform.Y;
        var hasPreviousPosition = _lastPositions.ContainsKey(child);
        var currentOpacity = hasPreviousPosition ? child.Opacity : 0;
        transform.BeginAnimation(TranslateTransform.XProperty, null);
        transform.BeginAnimation(TranslateTransform.YProperty, null);
        child.BeginAnimation(UIElement.OpacityProperty, null);
        transform.X = currentX;
        transform.Y = currentY;
        child.Opacity = currentOpacity;

        if (_lastPositions.TryGetValue(child, out var previous))
        {
            var fromX = previous.X + currentX - location.X;
            var fromY = previous.Y + currentY - location.Y;
            AnimateOffset(transform, fromX, fromY, state, generation);
        }
        else
        {
            // Newly visible children enter with a short horizontal movement and fade.
            child.Opacity = 0;
            AnimateOffset(transform, currentX == 0 ? 9 : currentX, currentY, state, generation);
        }

        if (currentOpacity < 0.999)
        {
            var opacityAnimation = new DoubleAnimation(currentOpacity, 1, AssistantMotion.StandardDuration)
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            opacityAnimation.Completed += (_, _) =>
            {
                if (state.Generation != generation)
                    return;

                child.BeginAnimation(UIElement.OpacityProperty, null);
                child.Opacity = 1;
            };
            child.BeginAnimation(UIElement.OpacityProperty, opacityAnimation, HandoffBehavior.SnapshotAndReplace);
        }
    }

    private static void AnimateOffset(
        TranslateTransform transform,
        double fromX,
        double fromY,
        ChildAnimationState state,
        int generation)
    {
        var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = AssistantMotion.TransitionDuration;

        if (Math.Abs(fromX) > 0.5)
        {
            transform.X = fromX;
            var animation = new DoubleAnimation(fromX, 0, duration) { EasingFunction = easing };
            animation.Completed += (_, _) =>
            {
                if (state.Generation != generation)
                    return;

                transform.BeginAnimation(TranslateTransform.XProperty, null);
                transform.X = 0;
            };
            transform.BeginAnimation(TranslateTransform.XProperty, animation, HandoffBehavior.SnapshotAndReplace);
        }
        else
        {
            transform.BeginAnimation(TranslateTransform.XProperty, null);
            transform.X = 0;
        }

        if (Math.Abs(fromY) > 0.5)
        {
            transform.Y = fromY;
            var animation = new DoubleAnimation(fromY, 0, duration) { EasingFunction = easing };
            animation.Completed += (_, _) =>
            {
                if (state.Generation != generation)
                    return;

                transform.BeginAnimation(TranslateTransform.YProperty, null);
                transform.Y = 0;
            };
            transform.BeginAnimation(TranslateTransform.YProperty, animation, HandoffBehavior.SnapshotAndReplace);
        }
        else
        {
            transform.BeginAnimation(TranslateTransform.YProperty, null);
            transform.Y = 0;
        }
    }

    private List<UIElement> GetVisibleChildren()
    {
        var result = new List<UIElement>(InternalChildren.Count);
        foreach (UIElement child in InternalChildren)
        {
            if (child.Visibility != Visibility.Collapsed)
                result.Add(child);
        }

        return result;
    }
}
