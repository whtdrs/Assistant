extern alias VpnBrokerAssembly;

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using Assistant.Services;
using System.Security.Principal;
using Assistant.Vpn.KillSwitch;
using Xunit;

namespace Assistant.Tests;

/// <summary>
/// Keeps destructive WFP integration tests out of ordinary unit-test runs.
/// They execute only when the dedicated disposable-runner script opts in explicitly.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class WfpRuntimeFactAttribute : FactAttribute
{
    public WfpRuntimeFactAttribute()
    {
        if (!OperatingSystem.IsWindows() ||
            !string.Equals(
                Environment.GetEnvironmentVariable("ASSISTANT_RUN_WFP_RUNTIME_TESTS"),
                "1",
                StringComparison.Ordinal))
        {
            Skip = "Destructive WFP tests require the explicit disposable-runner opt-in.";
        }
    }
}

/// <summary>
/// Destructive network-policy integration tests. Run only on an isolated, disposable,
/// elevated Windows runner. These tests install real persistent WFP filters and always
/// remove Assistant-owned filters in finally blocks.
/// </summary>
public sealed class WfpRuntimeIntegrationTests
{
    [WfpRuntimeFact]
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

    [WfpRuntimeFact]
    [Trait("Category", "WfpRuntime")]
    public async Task BrokerDisarmCommandRemovesThePersistentPolicy()
    {
        Assert.True(OperatingSystem.IsWindows(), "WFP runtime tests require Windows.");
        Assert.True(IsAdministrator(), "WFP runtime tests must run elevated.");
        Assert.False(
            WfpPolicyDiagnostics.HasAnyOwnedFilters(),
            "Assistant-owned WFP filters already exist. Refusing to modify an existing policy.");

        try
        {
            await ArmServiceBasePolicyAsync();
            Assert.True(WfpPolicyDiagnostics.HasAnyOwnedFilters());

            var exitCode = await VpnBrokerAssembly::VpnBroker.Program.DisarmKillSwitchAsync();

            Assert.Equal(0, exitCode);
            Assert.False(WfpPolicyDiagnostics.HasAnyOwnedFilters());
            Assert.False(WfpPolicyDiagnostics.HasAnyDynamicFilters());
        }
        finally
        {
            await CleanupServicePolicyAsync();
        }
    }

    [WfpRuntimeFact]
    [Trait("Category", "WfpRuntime")]
    public async Task BrokerWithoutKillSwitchReconcilesAStalePersistentPolicyBeforeConnecting()
    {
        Assert.True(OperatingSystem.IsWindows(), "WFP runtime tests require Windows.");
        Assert.True(IsAdministrator(), "WFP runtime tests must run elevated.");
        Assert.False(
            WfpPolicyDiagnostics.HasAnyOwnedFilters(),
            "Assistant-owned WFP filters already exist. Refusing to modify an existing policy.");

        try
        {
            await ArmServiceBasePolicyAsync();
            Assert.True(WfpPolicyDiagnostics.HasAnyOwnedFilters());

            await VpnBrokerAssembly::VpnBroker.Program.ReconcileDisabledKillSwitchPolicyAsync();

            Assert.False(WfpPolicyDiagnostics.HasAnyOwnedFilters());
            Assert.False(WfpPolicyDiagnostics.HasAnyDynamicFilters());
        }
        finally
        {
            await CleanupServicePolicyAsync();
        }
    }

    private static async Task ArmServiceBasePolicyAsync()
    {
        var enginePath = Environment.GetEnvironmentVariable("ASSISTANT_WFP_SERVICE_ENGINE_EXE");
        Assert.False(string.IsNullOrWhiteSpace(enginePath), "The protected test engine path is not configured.");
        enginePath = Path.GetFullPath(enginePath!);
        Assert.True(File.Exists(enginePath), $"Protected test engine was not found: {enginePath}");

        var bootstrapAddress = ResolveReachableIpv4("github.com");
        Assert.True(
            VpnBootstrapEndpoint.TryCreate(
                bootstrapAddress.ToString(),
                VpnTransportProtocol.Tcp,
                443,
                out var endpoint),
            "Could not create the literal bootstrap endpoint.");

        var response = await WfpKillSwitchServiceClient.SendAsync(
            new WfpKillSwitchServiceCommand(
                Guid.Empty,
                "arm-base",
                default,
                enginePath,
                bootstrapAddress.ToString(),
                443,
                VpnTransportProtocol.Tcp));

        Assert.True(response.Success, response.Message);
        Assert.True(response.BaseArmed);
        Assert.False(response.TunnelPermitsActive);
        Assert.False(response.NeedsRecovery);
    }

    private static async Task CleanupServicePolicyAsync()
    {
        if (WfpPolicyDiagnostics.HasAnyDynamicFilters())
            throw new InvalidOperationException(
                "Dynamic WFP filters remained during broker policy test cleanup.");

        if (WfpPolicyDiagnostics.HasAnyOwnedFilters())
        {
            try
            {
                _ = await WfpKillSwitchServiceClient.SendAsync(
                    new WfpKillSwitchServiceCommand(Guid.Empty, "disarm-base", default));
            }
            catch
            {
                // The disposable-runner script performs a final recovery pass.
            }
        }

        Assert.False(
            WfpPolicyDiagnostics.HasAnyOwnedFilters(),
            "Assistant-owned WFP filters remain after broker policy test cleanup.");
    }

    [WfpRuntimeFact]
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

    [WfpRuntimeFact]
    [Trait("Category", "WfpRuntime")]
    public async Task ServiceRestartReconcilesArmedPersistentPolicyAfterProcessCrash()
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
            var armResponse = await WfpKillSwitchServiceClient.SendAsync(
                new WfpKillSwitchServiceCommand(
                    Guid.Empty,
                    "arm-base",
                    default,
                    enginePath,
                    bootstrapAddress.ToString(),
                    443,
                    VpnTransportProtocol.Tcp));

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

            var statusResponse = await WfpKillSwitchServiceClient.SendAsync(
                new WfpKillSwitchServiceCommand(Guid.Empty, "status", default));

            Assert.True(statusResponse.Success, statusResponse.Message);
            Assert.True(statusResponse.BaseArmed);
            Assert.False(statusResponse.TunnelPermitsActive);
            Assert.False(statusResponse.NeedsRecovery);

            var disarmResponse = await WfpKillSwitchServiceClient.SendAsync(
                new WfpKillSwitchServiceCommand(Guid.Empty, "disarm-base", default));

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
                    _ = await WfpKillSwitchServiceClient.SendAsync(
                        new WfpKillSwitchServiceCommand(Guid.Empty, "disarm-base", default));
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

    [WfpRuntimeFact]
    [Trait("Category", "WfpRuntime")]
    public async Task RealTunRouteRequiresDynamicWfpPermitsForTraffic()
    {
        Assert.True(OperatingSystem.IsWindows(), "WFP runtime tests require Windows.");
        Assert.True(IsAdministrator(), "WFP runtime tests must run elevated.");
        Assert.False(
            WfpPolicyDiagnostics.HasAnyOwnedFilters(),
            "Assistant-owned WFP filters already exist. Refusing to modify an existing policy.");

        var enginePath = Environment.GetEnvironmentVariable("ASSISTANT_WFP_SERVICE_ENGINE_EXE");
        Assert.False(string.IsNullOrWhiteSpace(enginePath), "The protected sing-box engine path is not configured.");
        enginePath = Path.GetFullPath(enginePath!);
        Assert.True(File.Exists(enginePath), $"Protected sing-box engine was not found: {enginePath}");

        var bootstrapAddress = ResolveReachableIpv4("github.com");
        var tempDirectory = Path.Combine(
            Path.GetTempPath(), $"Assistant-Wfp-Tun-Test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);
        var configPath = Path.Combine(tempDirectory, "tun-test.json");
        Process? engineProcess = null;

        var config = """
        {
          "log": { "level": "warn" },
          "inbounds": [
            {
              "type": "tun",
              "tag": "tun-in",
              "interface_name": "AssistantVPN",
              "address": ["172.19.0.1/30", "fdfe:dcba:9876::1/126"],
              "mtu": 1400,
              "auto_route": true,
              "strict_route": true,
              "stack": "system"
            }
          ],
          "outbounds": [
            { "type": "direct", "tag": "direct" }
          ],
          "route": {
            "auto_detect_interface": true,
            "final": "direct"
          }
        }
        """;

        try
        {
            var armResponse = await WfpKillSwitchServiceClient.SendAsync(
                new WfpKillSwitchServiceCommand(
                    Guid.Empty,
                    "arm-base",
                    default,
                    enginePath,
                    bootstrapAddress.ToString(),
                    443,
                    VpnTransportProtocol.Tcp));
            Assert.True(armResponse.Success, armResponse.Message);
            Assert.True(armResponse.BaseArmed);
            Assert.False(armResponse.NeedsRecovery);

            File.WriteAllText(configPath, config);
            var startInfo = new ProcessStartInfo
            {
                FileName = enginePath,
                WorkingDirectory = Path.GetDirectoryName(enginePath)!,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("run");
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add(configPath);

            engineProcess = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Could not start sing-box with the disposable TUN configuration.");
            var standardOutputTask = engineProcess.StandardOutput.ReadToEndAsync();
            var standardErrorTask = engineProcess.StandardError.ReadToEndAsync();

            var tunnel = await WaitForAssistantTunnelAsync(
                engineProcess,
                standardOutputTask,
                standardErrorTask,
                TimeSpan.FromSeconds(60));
            Assert.True(
                VpnRouteMonitor.IsTrafficRoutedThrough(tunnel),
                "Windows did not select the live Assistant TUN interface for public IPv4/IPv6 routes.");

            var ipv4 = tunnel.GetIPProperties().GetIPv4Properties()
                ?? throw new InvalidOperationException("The live Assistant TUN has no IPv4 interface index.");
            var luidStatus = ConvertInterfaceIndexToLuid(checked((uint)ipv4.Index), out var tunnelLuid);
            Assert.Equal(0u, luidStatus);
            Assert.NotEqual(0ul, tunnelLuid);

            Assert.False(
                CanConnect(bootstrapAddress, 443, TimeSpan.FromSeconds(4)),
                "Traffic escaped before dynamic TUN permits were activated.");

            var openResponse = await WfpKillSwitchServiceClient.SendAsync(
                new WfpKillSwitchServiceCommand(
                    Guid.Empty,
                    "open-tunnel",
                    default,
                    TunnelLuid: tunnelLuid));
            Assert.True(openResponse.Success, openResponse.Message);
            Assert.True(openResponse.BaseArmed);
            Assert.True(openResponse.TunnelPermitsActive);
            Assert.False(openResponse.NeedsRecovery);
            Assert.True(WfpPolicyDiagnostics.HasAnyDynamicFilters());

            Assert.True(
                CanConnect(bootstrapAddress, 443, TimeSpan.FromSeconds(12)),
                "Traffic did not pass through the live TUN interface while dynamic WFP permits were active.");

            var closeResponse = await WfpKillSwitchServiceClient.SendAsync(
                new WfpKillSwitchServiceCommand(Guid.Empty, "close-tunnel", default));
            Assert.True(closeResponse.Success, closeResponse.Message);
            Assert.False(closeResponse.TunnelPermitsActive);
            Assert.False(WfpPolicyDiagnostics.HasAnyDynamicFilters());

            Assert.False(
                CanConnect(bootstrapAddress, 443, TimeSpan.FromSeconds(4)),
                "Direct traffic was not blocked again after dynamic TUN permits were removed.");

            engineProcess.Kill(entireProcessTree: true);
            await engineProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            var engineOutput = await standardOutputTask;
            var engineError = await standardErrorTask;
            Assert.True(
                await WaitForAssistantTunnelGoneAsync(TimeSpan.FromSeconds(20)),
                $"The TUN interface remained after sing-box exited. stdout: {engineOutput} stderr: {engineError}");

            var disarmResponse = await WfpKillSwitchServiceClient.SendAsync(
                new WfpKillSwitchServiceCommand(Guid.Empty, "disarm-base", default));
            Assert.True(disarmResponse.Success, disarmResponse.Message);
            Assert.False(disarmResponse.BaseArmed);
            Assert.False(WfpPolicyDiagnostics.HasAnyOwnedFilters());
        }
        finally
        {
            if (engineProcess is not null)
            {
                if (!engineProcess.HasExited)
                {
                    try { engineProcess.Kill(entireProcessTree: true); }
                    catch (InvalidOperationException) { }
                    try { await engineProcess.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); }
                    catch (TimeoutException) { }
                }
                engineProcess.Dispose();
            }

            _ = await WaitForAssistantTunnelGoneAsync(TimeSpan.FromSeconds(20));

            if (WfpPolicyDiagnostics.HasAnyDynamicFilters())
            {
                try
                {
                    _ = await WfpKillSwitchServiceClient.SendAsync(
                        new WfpKillSwitchServiceCommand(Guid.Empty, "close-tunnel", default));
                }
                catch
                {
                    // The service may have crashed; the disposable-runner script performs final recovery.
                }

                var dynamicDeadline = DateTime.UtcNow.AddSeconds(15);
                while (WfpPolicyDiagnostics.HasAnyDynamicFilters() &&
                    DateTime.UtcNow < dynamicDeadline)
                {
                    await Task.Delay(100);
                }
            }

            if (WfpPolicyDiagnostics.HasAnyDynamicFilters())
                throw new InvalidOperationException(
                    "Dynamic WFP filters remained after the real TUN integration test.");

            if (WfpPolicyDiagnostics.HasAnyOwnedFilters())
            {
                try
                {
                    _ = await WfpKillSwitchServiceClient.SendAsync(
                        new WfpKillSwitchServiceCommand(Guid.Empty, "disarm-base", default));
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
                "Assistant-owned WFP filters remain after the real TUN integration test.");

            if (Directory.Exists(tempDirectory))
                Directory.Delete(tempDirectory, recursive: true);
        }
    }

    private static async Task<NetworkInterface> WaitForAssistantTunnelAsync(
        Process engineProcess,
        Task<string> standardOutputTask,
        Task<string> standardErrorTask,
        TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow.Add(timeout);
        while (DateTime.UtcNow < deadline)
        {
            if (engineProcess.HasExited)
            {
                var standardOutput = await standardOutputTask;
                var standardError = await standardErrorTask;
                throw new InvalidOperationException(
                    $"sing-box exited before creating the TUN interface (exit code {engineProcess.ExitCode}). " +
                    $"stdout: {standardOutput} stderr: {standardError}");
            }

            var candidates = NetworkInterface.GetAllNetworkInterfaces()
                .Where(network =>
                    network.Name.Contains("AssistantVPN", StringComparison.OrdinalIgnoreCase) ||
                    network.Description.Contains("Assistant VPN", StringComparison.OrdinalIgnoreCase))
                .ToArray();

            if (candidates.Length == 1)
            {
                var tunnel = candidates[0];
                if (tunnel.OperationalStatus == OperationalStatus.Up &&
                    tunnel.GetIPProperties().UnicastAddresses.Any(address =>
                        address.Address.Equals(IPAddress.Parse("172.19.0.1"))) &&
                    tunnel.GetIPProperties().UnicastAddresses.Any(address =>
                        address.Address.Equals(IPAddress.Parse("fdfe:dcba:9876::1"))) &&
                    VpnRouteMonitor.IsTrafficRoutedThrough(tunnel))
                {
                    return tunnel;
                }
            }

            await Task.Delay(250);
        }

        throw new TimeoutException("sing-box did not create an operational Assistant TUN interface with the expected routes.");
    }

    private static async Task<bool> WaitForAssistantTunnelGoneAsync(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow.Add(timeout);
        while (DateTime.UtcNow < deadline)
        {
            var tunnelIsRouting = NetworkInterface.GetAllNetworkInterfaces().Any(network =>
            {
                if (network.OperationalStatus != OperationalStatus.Up)
                    return false;

                var isAssistantTunnel =
                    network.Name.Contains("AssistantVPN", StringComparison.OrdinalIgnoreCase) ||
                    network.Description.Contains("Assistant VPN", StringComparison.OrdinalIgnoreCase);
                var hasTunnelAddress = network.GetIPProperties().UnicastAddresses.Any(unicast =>
                    unicast.Address.Equals(IPAddress.Parse("172.19.0.1")) ||
                    unicast.Address.Equals(IPAddress.Parse("fdfe:dcba:9876::1")));
                return (isAssistantTunnel || hasTunnelAddress) &&
                    VpnRouteMonitor.IsTrafficRoutedThrough(network);
            });
            if (!tunnelIsRouting)
                return true;

            await Task.Delay(250);
        }

        return false;
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint ConvertInterfaceIndexToLuid(
        uint interfaceIndex, out ulong interfaceLuid);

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
