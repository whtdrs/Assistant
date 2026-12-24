namespace Assistant.Services;

/// <summary>
/// Tracks consecutive route-monitor failures. A single healthy observation resets
/// the failure streak; network-roaming grace periods do not affect this security check.
/// </summary>
internal sealed class VpnRouteLossTracker
{
    internal const int RequiredConsecutiveMisses = 3;

    private int _consecutiveMisses;

    /// <returns>True when the route has failed for the required consecutive observations.</returns>
    public bool Register(bool routeIsValid)
    {
        if (routeIsValid)
        {
            _consecutiveMisses = 0;
            return false;
        }

        _consecutiveMisses++;
        return _consecutiveMisses >= RequiredConsecutiveMisses;
    }
}
