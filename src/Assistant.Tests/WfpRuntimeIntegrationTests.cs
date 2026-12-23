using System.Net;
using System.Net.Sockets;
using System.Security.Principal;
using Assistant.Vpn.KillSwitch;
using Xunit;

namespace Assistant.Tests;

/// <summary>
/// Destructive network-policy integration test. Run only on an isolated, disposable,
/// elevated Windows runner. The test installs real persistent WFP filters and always
/// removes Assistant-owned filters in a finally block.
/// </summary>
public sealed class WfpRuntimeIntegrationTests
{
    [Fact]
    [Trait("Category", "WfpRuntime")]
    public void PersistentPolicyAllowsOnlyTheExactBootstrapEndpointAndCanBeRemoved()
    {
        Assert.True(OperatingSystem.IsWindows(), "WFP runtime tests require Windows.");
        Assert.True(IsAdministrator(), "WFP runtime tests must run elevated.");

        // Never overwrite or reconcile an existing Assistant policy on a developer machine.
        Assert.False(
            WfpFilterInstaller.HasAnyOwnedFilters(),
            "Assistant-owned WFP filters already exist. Refusing to modify an existing policy.");

        var bootstrapAddress = ResolveReachableIpv4("github.com");
        var deniedAddress = ResolveReachableIpv4("www.microsoft.com");
        Assert.NotEqual(bootstrapAddress, deniedAddress);

        var enginePath = Path.GetFullPath(
            Environment.ProcessPath ??
            throw new InvalidOperationException("Could not resolve the current test process path."));
        Assert.True(
            VpnBootstrapEndpoint.TryCreate(
                bootstrapAddress.ToString(),
                VpnTransportProtocol.Tcp,
                443,
                out var endpoint),
            "Could not create the literal bootstrap endpoint.");

        var plan = WfpPolicyPlanBuilder.CreateBase(
            enginePath,
            endpoint ?? throw new InvalidOperationException("Bootstrap endpoint was not created."));

        try
        {
            WfpFilterInstaller.InstallPersistentBasePolicy(plan);
            WfpFilterInstaller.VerifyPersistentBasePolicy(plan);

            Assert.True(
                CanConnect(bootstrapAddress, 443, TimeSpan.FromSeconds(8)),
                "The exact application/address/protocol/port bootstrap exception did not permit traffic.");

            Assert.False(
                CanConnect(deniedAddress, 443, TimeSpan.FromSeconds(4)),
                "WFP did not block outbound traffic to a different public endpoint.");
        }
        finally
        {
            // The test starts only after proving that no Assistant filters existed.
            // Therefore every owned filter observed here belongs to this test.
            if (WfpFilterInstaller.HasAnyOwnedFilters())
                WfpFilterInstaller.RemovePersistentBasePolicy();

            Assert.False(
                WfpFilterInstaller.HasAnyOwnedFilters(),
                "Assistant-owned WFP filters remain after runtime-test cleanup.");
        }
    }

    private static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static IPAddress ResolveReachableIpv4(string host)
    {
        var addresses = Dns.GetHostAddresses(host)
            .Where(address => address.AddressFamily == AddressFamily.InterNetwork)
            .Distinct()
            .ToArray();

        foreach (var address in addresses)
        {
            if (CanConnect(address, 443, TimeSpan.FromSeconds(6)))
                return address;
        }

        throw new InvalidOperationException(
            $"No IPv4 endpoint for {host}:443 was reachable before WFP policy installation. " +
            "The runtime test cannot establish a valid network baseline.");
    }

    private static bool CanConnect(IPAddress address, int port, TimeSpan timeout)
    {
        using var client = new TcpClient(address.AddressFamily);
        try
        {
            client.ConnectAsync(address, port)
                .WaitAsync(timeout)
                .GetAwaiter()
                .GetResult();
            return client.Connected;
        }
        catch (Exception exception) when (
            exception is SocketException or
            TimeoutException or
            OperationCanceledException)
        {
            return false;
        }
    }
}
