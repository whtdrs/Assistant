namespace Assistant;

/// <summary>
/// Shared motion timings and easing factories for all Assistant screens.
/// Keep interaction timing consistent; sequence-specific delays and chart sampling remain local.
/// </summary>
internal static class AssistantMotion
{
    public static readonly TimeSpan QuickDuration = TimeSpan.FromMilliseconds(120);
    public static readonly TimeSpan StandardDuration = TimeSpan.FromMilliseconds(220);
    public static readonly TimeSpan TransitionDuration = TimeSpan.FromMilliseconds(320);
    public static readonly TimeSpan EntranceDuration = TimeSpan.FromMilliseconds(550);

    public static System.Windows.Media.Animation.CubicEase CreateEaseOut() =>
        new() { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };

    public static System.Windows.Media.Animation.CubicEase CreateEaseIn() =>
        new() { EasingMode = System.Windows.Media.Animation.EasingMode.EaseIn };

    public static System.Windows.Media.Animation.CubicEase CreateEaseInOut() =>
        new() { EasingMode = System.Windows.Media.Animation.EasingMode.EaseInOut };
}
