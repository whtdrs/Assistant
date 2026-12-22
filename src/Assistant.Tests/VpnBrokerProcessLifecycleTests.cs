extern alias VpnBrokerAssembly;
using System.Diagnostics;
using BrokerProgram = VpnBrokerAssembly::VpnBroker.Program;
using Xunit;

namespace Assistant.Tests;

public sealed class VpnBrokerProcessLifecycleTests
{
    [Fact]
    public async Task ClosingJobTerminatesProcessStartedThroughSuspendedLaunchPath()
    {
        Assert.True(OperatingSystem.IsWindows());

        var pingPath = Path.Combine(Environment.SystemDirectory, "ping.exe");
        Assert.True(File.Exists(pingPath));

        using var job = BrokerProgram.CreateKillOnCloseJob();
        using var process = BrokerProgram.StartEngineInKillOnCloseJob(
            pingPath,
            new[] { "-n", "30", "-w", "1000", "127.0.0.1" },
            job);

        Assert.False(process.HasExited);

        job.Dispose();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }

        Assert.True(process.HasExited);
    }

    [Fact]
    public async Task IcaclsUtilityRunsThroughTheKillOnCloseLaunchPath()
    {
        Assert.True(OperatingSystem.IsWindows());

        var icaclsPath = Path.Combine(Environment.SystemDirectory, "icacls.exe");
        Assert.True(File.Exists(icaclsPath));

        var testDirectory = Path.Combine(
            Path.GetTempPath(), $"Assistant VPN ACL Process Test {Guid.NewGuid():N}");
        Directory.CreateDirectory(testDirectory);

        try
        {
            using var job = BrokerProgram.CreateKillOnCloseJob();
            using var process = BrokerProgram.StartEngineInKillOnCloseJob(
                icaclsPath,
                new[] { testDirectory, "/verify" },
                job);

            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(0, process.ExitCode);
        }
        finally
        {
            if (Directory.Exists(testDirectory))
                Directory.Delete(testDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task SuspendedLaunchPathResumesSuccessfullyAssignedProcess()
    {
        Assert.True(OperatingSystem.IsWindows());

        var sourcePath = Path.Combine(Environment.SystemDirectory, "whoami.exe");
        var testDirectory = Path.Combine(
            Path.GetTempPath(), $"Assistant VPN Process Test {Guid.NewGuid():N}");
        Directory.CreateDirectory(testDirectory);

        try
        {
            var executablePath = Path.Combine(testDirectory, "whoami.exe");
            File.Copy(sourcePath, executablePath);

            using var job = BrokerProgram.CreateKillOnCloseJob();
            using var process = BrokerProgram.StartEngineInKillOnCloseJob(
                executablePath,
                new[] { "/user" },
                job);

            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(0, process.ExitCode);
        }
        finally
        {
            if (Directory.Exists(testDirectory))
                Directory.Delete(testDirectory, recursive: true);
        }
    }
    [Fact]
    public void ConfigCleanupRecognizesTheCurrentBrokerProcessInstance()
    {
        Assert.True(OperatingSystem.IsWindows());

        using var current = Process.GetCurrentProcess();
        var startTicks = current.StartTime.ToUniversalTime().Ticks;

        Assert.True(BrokerProgram.IsConfigOwnerProcessRunning(
            Environment.ProcessId, startTicks));
    }

    [Fact]
    public void ConfigCleanupRejectsAReusedProcessIdWithDifferentStartTime()
    {
        Assert.True(OperatingSystem.IsWindows());

        using var current = Process.GetCurrentProcess();
        var startTicks = current.StartTime.ToUniversalTime().Ticks;

        Assert.False(BrokerProgram.IsConfigOwnerProcessRunning(
            Environment.ProcessId, startTicks + TimeSpan.TicksPerSecond));
    }

}
