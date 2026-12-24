using System;
using System.Collections.Generic;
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
    private readonly Dictionary<UIElement, Point> _lastPositions = new();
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

            if (_hasArranged && SystemParameters.ClientAreaAnimation && _lastPositions.TryGetValue(child, out var previous))
            {
                var transform = child.RenderTransform as TranslateTransform;
                if (transform is null)
                {
                    transform = new TranslateTransform();
                    child.RenderTransform = transform;
                }

                var fromX = previous.X + transform.X - location.X;
                var fromY = previous.Y + transform.Y - location.Y;
                if (Math.Abs(fromX) > 0.5 || Math.Abs(fromY) > 0.5)
                {
                    transform.BeginAnimation(TranslateTransform.XProperty, null);
                    transform.BeginAnimation(TranslateTransform.YProperty, null);
                    transform.X = fromX;
                    transform.Y = fromY;
                    var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
                    var xAnimation = new DoubleAnimation(fromX, 0, TimeSpan.FromMilliseconds(420))
                    {
                        EasingFunction = easing,
                        FillBehavior = FillBehavior.Stop
                    };
                    var yAnimation = new DoubleAnimation(fromY, 0, TimeSpan.FromMilliseconds(420))
                    {
                        EasingFunction = easing,
                        FillBehavior = FillBehavior.Stop
                    };
                    xAnimation.Completed += (_, _) => { transform.X = 0; transform.BeginAnimation(TranslateTransform.XProperty, null); };
                    yAnimation.Completed += (_, _) => { transform.Y = 0; transform.BeginAnimation(TranslateTransform.YProperty, null); };
                    transform.BeginAnimation(TranslateTransform.XProperty, xAnimation, HandoffBehavior.SnapshotAndReplace);
                    transform.BeginAnimation(TranslateTransform.YProperty, yAnimation, HandoffBehavior.SnapshotAndReplace);
                }
            }
            else if (_hasArranged && SystemParameters.ClientAreaAnimation)
            {
                var transform = new TranslateTransform(9, 0);
                child.RenderTransform = transform;
                child.Opacity = 0;
                var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
                child.BeginAnimation(UIElement.OpacityProperty,
                    new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = easing });
                var entrance = new DoubleAnimation(9, 0, TimeSpan.FromMilliseconds(320))
                {
                    EasingFunction = easing,
                    FillBehavior = FillBehavior.Stop
                };
                entrance.Completed += (_, _) =>
                {
                    transform.X = 0;
                    transform.BeginAnimation(TranslateTransform.XProperty, null);
                    child.RenderTransform = Transform.Identity;
                    child.BeginAnimation(UIElement.OpacityProperty, null);
                    child.Opacity = 1;
                };
                transform.BeginAnimation(TranslateTransform.XProperty, entrance);
            }

            x += width + ItemSpacing;
            lineHeight = Math.Max(lineHeight, height);
        }

        _lastPositions.Clear();
        foreach (var entry in nextPositions)
            _lastPositions[entry.Key] = entry.Value;
        _hasArranged = true;
        return finalSize;
    }

    private List<UIElement> GetVisibleChildren()
    {
        var result = new List<UIElement>(InternalChildren.Count);
        foreach (UIElement child in InternalChildren)
            if (child.Visibility != Visibility.Collapsed)
                result.Add(child);
        return result;
    }
}
