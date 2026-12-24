using Assistant.Services;
using Xunit;

namespace Assistant.Tests;

public sealed class VpnNetworkRecoveryGracePeriodTests
{
    [Fact]
    public void GracePeriodIsInactiveBeforeAnyNetworkEvent()
    {
        var grace = new VpnNetworkRecoveryGracePeriod();
        var now = DateTimeOffset.UtcNow;

        Assert.False(grace.IsActive(now));
    }

    [Fact]
    public void NetworkChangeExtendsGracePeriod()
    {
        var grace = new VpnNetworkRecoveryGracePeriod();
        var now = DateTimeOffset.UtcNow;

        grace.Extend(TimeSpan.FromSeconds(20), now);

        Assert.True(grace.IsActive(now.AddSeconds(19)));
        Assert.False(grace.IsActive(now.AddSeconds(20)));
    }

    [Fact]
    public void LaterEventNeverShortensExistingGracePeriod()
    {
        var grace = new VpnNetworkRecoveryGracePeriod();
        var now = DateTimeOffset.UtcNow;

        grace.Extend(TimeSpan.FromSeconds(30), now);
        grace.Extend(TimeSpan.FromSeconds(20), now.AddSeconds(5));

        Assert.True(grace.IsActive(now.AddSeconds(29)));
        Assert.False(grace.IsActive(now.AddSeconds(30)));
    }

    [Fact]
    public void ResumeGraceCanBeExtendedAfterNetworkChange()
    {
        var grace = new VpnNetworkRecoveryGracePeriod();
        var now = DateTimeOffset.UtcNow;

        grace.Extend(TimeSpan.FromSeconds(20), now);
        grace.Extend(TimeSpan.FromSeconds(30), now.AddSeconds(10));

        Assert.True(grace.IsActive(now.AddSeconds(39)));
        Assert.False(grace.IsActive(now.AddSeconds(40)));
    }

    [Fact]
    public void ConcurrentNetworkEventsKeepTheLongestGraceDeadline()
    {
        var grace = new VpnNetworkRecoveryGracePeriod();
        var now = DateTimeOffset.UtcNow;

        Parallel.ForEach(
            Enumerable.Range(1, 60),
            seconds => grace.Extend(TimeSpan.FromSeconds(seconds), now));

        Assert.True(grace.IsActive(now.AddSeconds(59)));
        Assert.False(grace.IsActive(now.AddSeconds(60)));
    }

    [Fact]
    public void NonPositiveGraceDurationIsRejected()
    {
        var grace = new VpnNetworkRecoveryGracePeriod();

        Assert.Throws<ArgumentOutOfRangeException>(
            () => grace.Extend(TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(
            () => grace.Extend(TimeSpan.FromSeconds(-1)));
    }
}
