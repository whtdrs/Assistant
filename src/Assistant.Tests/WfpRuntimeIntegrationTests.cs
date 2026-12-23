using System.Diagnostics;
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

    [Fact]
    [Trait("Category", "WfpRuntime")]
    public void DynamicTunnelPermitsDisappearAfterOwningProcessCrashesWhileBasePolicyRemains()
    {
        Assert.True(OperatingSystem.IsWindows(), "WFP runtime tests require Windows.");
        Assert.True(IsAdministrator(), "WFP runtime tests must run elevated.");
        Assert.False(
            WfpPolicyDiagnostics.HasAnyOwnedFilters(),
            "Assistant-owned WFP filters already exist. Refusing to modify an existing policy.");

        var probePath = Environment.GetEnvironmentVariable("ASSISTANT_WFP_PROBE_EXE");
        Assert.False(string.IsNullOrWhiteSpace(probePath), "The isolated WFP probe executable path is not configured.");
        probePath = Path.GetFullPath(probePath!);
        Assert.True(File.Exists(probePath), $"WFP probe executable was not found: {probePath}");

        var bootstrapAddress = ResolveReachableIpv4("github.com");
        var deniedAddress = ResolveReachableIpv4("www.microsoft.com");
        Assert.NotEqual(bootstrapAddress, deniedAddress);
        Assert.True(
            VpnBootstrapEndpoint.TryCreate(
                bootstrapAddress.ToString(),
                VpnTransportProtocol.Tcp,
                443,
                out var endpoint),
            "Could not create the literal bootstrap endpoint.");

        var basePlan = WfpPolicyPlanBuilder.CreateBase(
            probePath,
            endpoint ?? throw new InvalidOperationException("Bootstrap endpoint was not created."));

        var tempDirectory = Path.Combine(
            Path.GetTempPath(), $"Assistant-Wfp-Crash-Test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);
        var readyPath = Path.Combine(tempDirectory, "ready.txt");
        Process? probe = null;

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = probePath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("--hold-dynamic-session");
            startInfo.ArgumentList.Add(bootstrapAddress.ToString());
            startInfo.ArgumentList.Add(deniedAddress.ToString());
            startInfo.ArgumentList.Add(readyPath);

            probe = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Could not start the WFP runtime probe process.");

            var readyDeadline = DateTime.UtcNow.AddSeconds(45);
            while (!File.Exists(readyPath) &&
                !probe.HasExited &&
                DateTime.UtcNow < readyDeadline)
            {
                Thread.Sleep(100);
            }

            if (!File.Exists(readyPath))
            {
                var standardOutput = probe.HasExited ? probe.StandardOutput.ReadToEnd() : string.Empty;
                var standardError = probe.HasExited ? probe.StandardError.ReadToEnd() : string.Empty;
                throw new InvalidOperationException(
                    $"WFP probe did not become ready. Exit code: {(probe.HasExited ? probe.ExitCode : -1)}. " +
                    $"stdout: {standardOutput} stderr: {standardError}");
            }

            Assert.Equal(probe.Id.ToString(), File.ReadAllText(readyPath).Trim());
            Assert.True(WfpPolicyDiagnostics.HasAnyOwnedFilters());
            Assert.True(
                WfpPolicyDiagnostics.HasAnyDynamicFilters(),
                "The child process did not leave its dynamic TUN permit filters installed.");

            probe.Kill(entireProcessTree: true);
            Assert.True(probe.WaitForExit(15_000), "The WFP probe process did not terminate.");

            var cleanupDeadline = DateTime.UtcNow.AddSeconds(15);
            while (WfpPolicyDiagnostics.HasAnyDynamicFilters() &&
                DateTime.UtcNow < cleanupDeadline)
            {
                Thread.Sleep(100);
            }

            Assert.False(
                WfpPolicyDiagnostics.HasAnyDynamicFilters(),
                "Dynamic TUN permits remained after the owning process crashed.");
            Assert.True(
                WfpPolicyDiagnostics.HasAnyOwnedFilters(),
                "The persistent fail-closed base policy disappeared when the child process crashed.");

            WfpFilterInstaller.VerifyPersistentBasePolicy(basePlan);
        }
        finally
        {
            if (probe is not null)
            {
                if (!probe.HasExited)
                {
                    try { probe.Kill(entireProcessTree: true); }
                    catch (InvalidOperationException) { }
                    _ = probe.WaitForExit(15_000);
                }
                probe.Dispose();
            }

            var cleanupDeadline = DateTime.UtcNow.AddSeconds(15);
            while (WfpPolicyDiagnostics.HasAnyDynamicFilters() &&
                DateTime.UtcNow < cleanupDeadline)
            {
                Thread.Sleep(100);
            }

            if (WfpPolicyDiagnostics.HasAnyDynamicFilters())
                throw new InvalidOperationException(
                    "Dynamic WFP filters could not be cleared after terminating the probe process.");

            if (WfpPolicyDiagnostics.HasAnyOwnedFilters())
                WfpFilterInstaller.RemovePersistentBasePolicy();

            Assert.False(
                WfpPolicyDiagnostics.HasAnyOwnedFilters(),
                "Assistant-owned WFP filters remain after crash-test cleanup.");

            if (Directory.Exists(tempDirectory))
                Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Fact]
    [Trait("Category", "WfpRuntime")]
    public void ServiceRestartReconcilesArmedPersistentPolicyAfterProcessCrash()
    {
        Assert.True(OperatingSystem.IsWindows(), "WFP runtime tests require Windows.");
        Assert.True(IsAdministrator(), "WFP runtime tests must run elevated.");
        Assert.False(
            WfpPolicyDiagnostics.HasAnyOwnedFilters(),
            "Assistant-owned WFP filters already exist. Refusing to modify an existing policy.");

        var enginePath = Environment.GetEnvironmentVariable("ASSISTANT_WFP_SERVICE_ENGINE_EXE");
        Assert.False(string.IsNullOrWhiteSpace(enginePath), "The protected test engine path is not configured.");
        enginePath = Path.GetFullPath(enginePath!);
        Assert.True(File.Exists(enginePath), $"Protected test engine was not found: {enginePath}");

        var bootstrapAddress = ResolveReachableIpv4("github.com");
        var initialProcessId = FindServiceProcessId();

        try
        {
            var armResponse = WfpKillSwitchServiceClient.SendAsync(
                new WfpKillSwitchServiceCommand(
                    Guid.Empty,
                    "arm-base",
                    default,
                    enginePath,
                    bootstrapAddress.ToString(),
                    443,
                    VpnTransportProtocol.Tcp))
                .GetAwaiter()
                .GetResult();

            Assert.True(armResponse.Success, armResponse.Message);
            Assert.True(armResponse.BaseArmed);
            Assert.False(armResponse.NeedsRecovery);
            Assert.True(WfpPolicyDiagnostics.HasAnyOwnedFilters());
            Assert.False(WfpPolicyDiagnostics.HasAnyDynamicFilters());

            using (var serviceProcess = Process.GetProcessById(initialProcessId))
            {
                serviceProcess.Kill();
                Assert.True(
                    serviceProcess.WaitForExit(15_000),
                    "The service process did not terminate after the forced crash.");
            }

            var restartedProcessId = WaitForRestartedServiceProcess(initialProcessId, TimeSpan.FromSeconds(90));
            Assert.NotEqual(initialProcessId, restartedProcessId);
            Assert.True(
                WfpPolicyDiagnostics.HasAnyOwnedFilters(),
                "The persistent base policy disappeared during the service crash.");
            Assert.False(
                WfpPolicyDiagnostics.HasAnyDynamicFilters(),
                "Dynamic tunnel permits remained after service process termination.");

            var statusResponse = WfpKillSwitchServiceClient.SendAsync(
                new WfpKillSwitchServiceCommand(Guid.Empty, "status", default))
                .GetAwaiter()
                .GetResult();

            Assert.True(statusResponse.Success, statusResponse.Message);
            Assert.True(statusResponse.BaseArmed);
            Assert.False(statusResponse.TunnelPermitsActive);
            Assert.False(statusResponse.NeedsRecovery);

            var disarmResponse = WfpKillSwitchServiceClient.SendAsync(
                new WfpKillSwitchServiceCommand(Guid.Empty, "disarm-base", default))
                .GetAwaiter()
                .GetResult();

            Assert.True(disarmResponse.Success, disarmResponse.Message);
            Assert.False(disarmResponse.BaseArmed);
            Assert.False(disarmResponse.NeedsRecovery);
            Assert.False(WfpPolicyDiagnostics.HasAnyOwnedFilters());
        }
        finally
        {
            if (WfpPolicyDiagnostics.HasAnyDynamicFilters())
            {
                foreach (var process in Process.GetProcessesByName("AssistantVpnKillSwitchService"))
                {
                    using (process)
                    {
                        try { process.Kill(entireProcessTree: true); }
                        catch (InvalidOperationException) { }
                        _ = process.WaitForExit(15_000);
                    }
                }

                var dynamicDeadline = DateTime.UtcNow.AddSeconds(15);
                while (WfpPolicyDiagnostics.HasAnyDynamicFilters() &&
                    DateTime.UtcNow < dynamicDeadline)
                {
                    Thread.Sleep(100);
                }
            }

            if (WfpPolicyDiagnostics.HasAnyDynamicFilters())
                throw new InvalidOperationException(
                    "Dynamic WFP filters remained after the service crash-test cleanup.");

            if (WfpPolicyDiagnostics.HasAnyOwnedFilters())
            {
                try
                {
                    _ = WfpKillSwitchServiceClient.SendAsync(
                        new WfpKillSwitchServiceCommand(Guid.Empty, "disarm-base", default))
                        .GetAwaiter()
                        .GetResult();
                }
                catch
                {
                    // The disposable-runner script performs a final recovery and cleanup pass.
                }

                if (WfpPolicyDiagnostics.HasAnyOwnedFilters())
                    WfpFilterInstaller.RemovePersistentBasePolicy();
            }

            Assert.False(
                WfpPolicyDiagnostics.HasAnyOwnedFilters(),
                "Assistant-owned WFP filters remain after service crash-test cleanup.");
        }
    }

    private static int FindServiceProcessId()
    {
        var processes = Process.GetProcessesByName("AssistantVpnKillSwitchService");
        try
        {
            var process = processes.FirstOrDefault(candidate => !candidate.HasExited);
            return process?.Id ??
                throw new InvalidOperationException("Assistant VPN protection service process was not found.");
        }
        finally
        {
            foreach (var process in processes)
                process.Dispose();
        }
    }

    private static int WaitForRestartedServiceProcess(int previousProcessId, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow.Add(timeout);
        while (DateTime.UtcNow < deadline)
        {
            var processes = Process.GetProcessesByName("AssistantVpnKillSwitchService");
            try
            {
                var restarted = processes.FirstOrDefault(candidate =>
                    candidate.Id != previousProcessId && !candidate.HasExited);
                if (restarted is not null)
                    return restarted.Id;
            }
            finally
            {
                foreach (var process in processes)
                    process.Dispose();
            }

            Thread.Sleep(250);
        }

        throw new TimeoutException(
            "SCM did not restart Assistant VPN protection service after the forced process crash.");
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
