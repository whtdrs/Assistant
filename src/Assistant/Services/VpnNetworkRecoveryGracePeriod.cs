namespace Assistant.Services;

/// <summary>
/// Provides a short grace period for transient route changes during network roaming
/// and Windows resume. Thread-safe because operating-system notifications arrive
/// outside the VPN monitor task.
/// </summary>
internal sealed class VpnNetworkRecoveryGracePeriod
{
    private long _untilUtcTicks;

    public void Extend(TimeSpan duration, DateTimeOffset? now = null)
    {
        if (duration <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(duration));

        var candidate = (now ?? DateTimeOffset.UtcNow).Add(duration).UtcDateTime.Ticks;
        while (true)
        {
            var current = Interlocked.Read(ref _untilUtcTicks);
            if (current >= candidate)
                return;

            if (Interlocked.CompareExchange(ref _untilUtcTicks, candidate, current) == current)
                return;
        }
    }

    public bool IsActive(DateTimeOffset? now = null)
    {
        var until = Interlocked.Read(ref _untilUtcTicks);
        return until > (now ?? DateTimeOffset.UtcNow).UtcDateTime.Ticks;
    }
}
