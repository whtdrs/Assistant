using System.Net;
using System.Net.Sockets;
using Assistant.Services;
using Xunit;

namespace Assistant.Tests;

public sealed class VpnConnectivityProbeTests
{

    [Fact]
    public async Task ReachabilityTargetsAreStartedConcurrently()
    {
        var started = new bool[4];
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var probes = Enumerable.Range(0, started.Length)
            .Select(index => (Func<Task<bool>>)(() =>
            {
                started[index] = true;
                return release.Task;
            }))
            .ToArray();

        var pending = VpnConnectivityProbe.AnyProbeSucceededAsync(probes);

        Assert.All(started, value => Assert.True(value));
        release.SetResult(true);

        Assert.True(await pending);
    }

    [Fact]
    public async Task SynchronousProbeFailureDoesNotLeaveOtherProbesUnobserved()
    {
        var otherProbeStarted = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOtherProbe = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var pending = VpnConnectivityProbe.AnyProbeSucceededAsync(new Func<Task<bool>>[]
        {
            () => throw new InvalidOperationException("Probe setup failed."),
            async () =>
            {
                otherProbeStarted.SetResult(true);
                return await releaseOtherProbe.Task;
            }
        });

        await otherProbeStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(pending.IsCompleted);

        releaseOtherProbe.SetResult(false);
        await Assert.ThrowsAsync<InvalidOperationException>(() => pending);
    }

    [Fact]
    public async Task ReachabilityFailsOnlyWhenEveryTargetFails()
    {
        var result = await VpnConnectivityProbe.AnyProbeSucceededAsync(new Func<Task<bool>>[]
        {
            () => Task.FromResult(false),
            () => Task.FromResult(false),
            () => Task.FromResult(true),
            () => Task.FromResult(false)
        });

        Assert.True(result);
        Assert.False(await VpnConnectivityProbe.AnyProbeSucceededAsync(
            new Func<Task<bool>>[] { () => Task.FromResult(false), () => Task.FromResult(false) }));
    }

    [Fact]
    public void Ipv4InterfaceOptionUsesNetworkByteOrder()
    {
        const int interfaceIndex = 0x01020304;

        var value = VpnConnectivityProbe.GetOutgoingInterfaceOptionValue(
            AddressFamily.InterNetwork, interfaceIndex);

        Assert.Equal(IPAddress.HostToNetworkOrder(interfaceIndex), value);
    }

    [Fact]
    public void Ipv6InterfaceOptionUsesHostByteOrder()
    {
        const int interfaceIndex = 0x01020304;

        var value = VpnConnectivityProbe.GetOutgoingInterfaceOptionValue(
            AddressFamily.InterNetworkV6, interfaceIndex);

        Assert.Equal(interfaceIndex, value);
    }

    [Theory]
    [InlineData(AddressFamily.InterNetwork, SocketOptionLevel.IP)]
    [InlineData(AddressFamily.InterNetworkV6, SocketOptionLevel.IPv6)]
    public void InterfaceOptionUsesMatchingSocketLevel(
        AddressFamily addressFamily,
        SocketOptionLevel expectedLevel)
    {
        Assert.Equal(expectedLevel,
            VpnConnectivityProbe.GetOutgoingInterfaceOptionLevel(addressFamily));
    }

    [Theory]
    [InlineData(AddressFamily.Unspecified)]
    [InlineData(AddressFamily.InterNetwork)]
    [InlineData(AddressFamily.InterNetworkV6)]
    public void InvalidInterfaceIndexIsRejected(AddressFamily addressFamily)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            VpnConnectivityProbe.GetOutgoingInterfaceOptionValue(addressFamily, 0));
    }

    [Fact]
    public void UnsupportedAddressFamilyIsRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            VpnConnectivityProbe.GetOutgoingInterfaceOptionValue(AddressFamily.Unix, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            VpnConnectivityProbe.GetOutgoingInterfaceOptionLevel(AddressFamily.Unix));
    }
}
