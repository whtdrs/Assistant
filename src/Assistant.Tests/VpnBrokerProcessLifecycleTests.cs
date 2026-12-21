using System.Diagnostics;
extern alias VpnBrokerAssembly;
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

        var configPath = Path.Combine(
            Path.GetTempPath(), $"active-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(configPath, "{}");
            Assert.True(BrokerProgram.IsConfigOwnerProcessRunning(
                Environment.ProcessId, configPath));
        }
        finally
        {
            if (File.Exists(configPath))
                File.Delete(configPath);
        }
    }

    [Fact]
    public async Task ConfigCleanupDoesNotTrustAReusedProcessId()
    {
        Assert.True(OperatingSystem.IsWindows());

        var configPath = Path.Combine(
            Path.GetTempPath(), $"active-{Environment.ProcessId}-{Guid.NewGuid():N}.json");
        File.WriteAllText(configPath, "{}");

        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "whoami.exe"),
                UseShellExecute = false,
                CreateNoWindow = true
            }) ?? throw new InvalidOperationException("Could not start test process.");

            Assert.False(BrokerProgram.IsConfigOwnerProcessRunning(
                process.Id, configPath));

            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            if (File.Exists(configPath))
                File.Delete(configPath);
        }
    }

}
