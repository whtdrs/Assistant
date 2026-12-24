using Assistant.Services;
using Xunit;

namespace Assistant.Tests;

public sealed class VpnSubscriptionStoreLimitsTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(1024, 1)]
    [InlineData(32 * 1024 * 1024, 128)]
    public void AcceptsValuesWithinStorageLimits(int bytes, int subscriptions)
    {
        VpnSubscriptionStore.ValidateStoreLimits(bytes, subscriptions);
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(32 * 1024 * 1024 + 1, 1)]
    [InlineData(1024, 129)]
    public void RejectsValuesOutsideStorageLimits(int bytes, int subscriptions)
    {
        Assert.Throws<InvalidOperationException>(() =>
            VpnSubscriptionStore.ValidateStoreLimits(bytes, subscriptions));
    }
}
