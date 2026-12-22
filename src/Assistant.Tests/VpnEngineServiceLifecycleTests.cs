using System.Diagnostics;
using Assistant.Services;
using Xunit;

namespace Assistant.Tests;

public sealed class VpnEngineServiceLifecycleTests
{
    [Fact]
    public async Task BrokerExitTimeoutTerminatesUnresponsiveBrokerProcess()
    {
        Assert.True(OperatingSystem.IsWindows());

        var pingPath = Path.Combine(Environment.SystemDirectory, "ping.exe");
        Assert.True(File.Exists(pingPath));

        using var broker = Process.Start(new ProcessStartInfo
        {
            FileName = pingPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "-n", "120", "-w", "1000", "127.0.0.1" }
        }) ?? throw new InvalidOperationException("Could not start broker lifecycle fixture.");

        Assert.False(broker.HasExited);

        await VpnEngineService.WaitForBrokerExitOrKillAsync(
            broker,
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromSeconds(5));

        Assert.True(broker.HasExited, "The broker process remained alive after the forced-stop timeout.");
    }

    [Fact]
    public async Task BrokerExitWaitDoesNotTerminateProcessThatExitsGracefully()
    {
        Assert.True(OperatingSystem.IsWindows());

        var whoamiPath = Path.Combine(Environment.SystemDirectory, "whoami.exe");
        Assert.True(File.Exists(whoamiPath));

        using var broker = Process.Start(new ProcessStartInfo
        {
            FileName = whoamiPath,
            UseShellExecute = false,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Could not start graceful broker lifecycle fixture.");

        await VpnEngineService.WaitForBrokerExitOrKillAsync(
            broker,
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(5));

        Assert.True(broker.HasExited);
        Assert.Equal(0, broker.ExitCode);
    }
}
