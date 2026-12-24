using Assistant.Services;
using Xunit;

namespace Assistant.Tests;

public sealed class VpnRouteLossTrackerTests
{
    [Fact]
    public void RouteLossRequiresThreeConsecutiveMisses()
    {
        var tracker = new VpnRouteLossTracker();

        Assert.False(tracker.Register(false));
        Assert.False(tracker.Register(false));
        Assert.True(tracker.Register(false));
        Assert.True(tracker.Register(false));
    }

    [Fact]
    public void HealthyRouteResetsConsecutiveMisses()
    {
        var tracker = new VpnRouteLossTracker();

        Assert.False(tracker.Register(false));
        Assert.False(tracker.Register(false));
        Assert.False(tracker.Register(true));
        Assert.False(tracker.Register(false));
        Assert.False(tracker.Register(false));
        Assert.True(tracker.Register(false));
    }

    [Fact]
    public void RecoveryGraceDoesNotChangeRouteLossThreshold()
    {
        var tracker = new VpnRouteLossTracker();
        var networkGrace = new VpnNetworkRecoveryGracePeriod();
        networkGrace.Extend(TimeSpan.FromSeconds(30));

        Assert.True(networkGrace.IsActive());
        Assert.False(tracker.Register(false));
        Assert.False(tracker.Register(false));
        Assert.True(tracker.Register(false));
    }

    [Fact]
    public void RouteLossThresholdIsExplicitlyThreeObservations()
    {
        Assert.Equal(3, VpnRouteLossTracker.RequiredConsecutiveMisses);
    }
}
