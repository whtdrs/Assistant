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
    public async Task BrokerCrashTerminatesEngineReleasesInstallLockAndLeavesConfigForStaleCleanup()
    {
        Assert.True(OperatingSystem.IsWindows());

        var powershell = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            @"WindowsPowerShell\v1.0\powershell.exe");
        Assert.True(File.Exists(powershell));

        var directory = Path.Combine(
            Path.GetTempPath(), "Assistant VPN Broker Crash " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        var scriptPath = Path.Combine(directory, "broker-fixture.ps1");
        var markerPath = Path.Combine(directory, "ready.json");
        var lockPath = Path.Combine(directory, "vpn.lock");
        var engineDirectory = Path.Combine(directory, "Engine");
        Directory.CreateDirectory(engineDirectory);

        const string script = """
            param([string]$Root, [string]$ReadyMarker)

            $nativeSource = @'
            using System;
            using System.Runtime.InteropServices;

            public static class BrokerCrashNative
            {
                [StructLayout(LayoutKind.Sequential)]
                public struct BasicLimitInformation
                {
                    public long PerProcessUserTimeLimit;
                    public long PerJobUserTimeLimit;
                    public uint LimitFlags;
                    public UIntPtr MinimumWorkingSetSize;
                    public UIntPtr MaximumWorkingSetSize;
                    public uint ActiveProcessLimit;
                    public UIntPtr Affinity;
                    public uint PriorityClass;
                    public uint SchedulingClass;
                }

                [StructLayout(LayoutKind.Sequential)]
                public struct IoCounters
                {
                    public ulong ReadOperationCount;
                    public ulong WriteOperationCount;
                    public ulong OtherOperationCount;
                    public ulong ReadTransferCount;
                    public ulong WriteTransferCount;
                    public ulong OtherTransferCount;
                }

                [StructLayout(LayoutKind.Sequential)]
                public struct ExtendedLimitInformation
                {
                    public BasicLimitInformation BasicLimitInformation;
                    public IoCounters IoInfo;
                    public UIntPtr ProcessMemoryLimit;
                    public UIntPtr JobMemoryLimit;
                    public UIntPtr PeakProcessMemoryUsed;
                    public UIntPtr PeakJobMemoryUsed;
                }

                [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
                public static extern IntPtr CreateJobObject(IntPtr attributes, string name);

                [DllImport("kernel32.dll", SetLastError = true)]
                public static extern bool SetInformationJobObject(
                    IntPtr job, int informationClass, IntPtr information, uint length);

                [DllImport("kernel32.dll", SetLastError = true)]
                public static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

                [DllImport("kernel32.dll", SetLastError = true)]
                public static extern IntPtr OpenProcess(uint access, bool inheritHandle, uint processId);

                [DllImport("kernel32.dll", SetLastError = true)]
                public static extern bool CloseHandle(IntPtr handle);
            }
            '@

            Add-Type -TypeDefinition $nativeSource
            $job = [BrokerCrashNative]::CreateJobObject([IntPtr]::Zero, $null)
            if ($job -eq [IntPtr]::Zero) { throw "CreateJobObject failed: $([Runtime.InteropServices.Marshal]::GetLastWin32Error())" }

            $limits = New-Object -TypeName 'BrokerCrashNative+ExtendedLimitInformation'
            $basic = $limits.BasicLimitInformation
            $basic.LimitFlags = 0x2000
            $limits.BasicLimitInformation = $basic
            $size = [Runtime.InteropServices.Marshal]::SizeOf($limits)
            $buffer = [Runtime.InteropServices.Marshal]::AllocHGlobal($size)
            try {
                [Runtime.InteropServices.Marshal]::StructureToPtr($limits, $buffer, $false)
                if (-not [BrokerCrashNative]::SetInformationJobObject($job, 9, $buffer, [uint32]$size)) {
                    throw "SetInformationJobObject failed: $([Runtime.InteropServices.Marshal]::GetLastWin32Error())"
                }
            }
            finally {
                [Runtime.InteropServices.Marshal]::FreeHGlobal($buffer)
            }

            $ping = Join-Path $env:SystemRoot "System32\ping.exe"
            $engine = Start-Process -FilePath $ping -ArgumentList @("-n", "120", "-w", "1000", "127.0.0.1") -PassThru
            $engineHandle = [BrokerCrashNative]::OpenProcess(0x0101, $false, [uint32]$engine.Id)
            if ($engineHandle -eq [IntPtr]::Zero) {
                throw "OpenProcess failed: $([Runtime.InteropServices.Marshal]::GetLastWin32Error())"
            }
            try {
                if (-not [BrokerCrashNative]::AssignProcessToJobObject($job, $engineHandle)) {
                    throw "AssignProcessToJobObject failed: $([Runtime.InteropServices.Marshal]::GetLastWin32Error())"
                }
            }
            finally {
                [void][BrokerCrashNative]::CloseHandle($engineHandle)
            }

            $lock = [IO.File]::Open(
                (Join-Path $Root "vpn.lock"),
                [IO.FileMode]::OpenOrCreate,
                [IO.FileAccess]::ReadWrite,
                [IO.FileShare]::None)

            $broker = [Diagnostics.Process]::GetCurrentProcess()
            $configPath = Join-Path $Root ("Engine\active-{0}-{1}-{2}.json" -f
                $broker.Id, $broker.StartTime.ToUniversalTime().Ticks, [Guid]::NewGuid().ToString("N"))
            [IO.File]::WriteAllText($configPath, '{"fixture":true}')
            [IO.File]::WriteAllText($ReadyMarker, (@{
                BrokerPid = $broker.Id
                EnginePid = $engine.Id
                ConfigPath = $configPath
            } | ConvertTo-Json -Compress))

            Start-Sleep -Seconds 120
            """;

        try
        {
            await File.WriteAllTextAsync(scriptPath, script);
            using var broker = Process.Start(new ProcessStartInfo
            {
                FileName = powershell,
                UseShellExecute = false,
                CreateNoWindow = true,
                ArgumentList = { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", scriptPath, directory, markerPath }
            }) ?? throw new InvalidOperationException("Could not start broker crash fixture.");

            try
            {
                var readyDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
                while (!File.Exists(markerPath) && !broker.HasExited && DateTime.UtcNow < readyDeadline)
                    await Task.Delay(50);

                Assert.True(File.Exists(markerPath), "Broker fixture did not publish its ready marker.");
                using var marker = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(markerPath));
                var enginePid = marker.RootElement.GetProperty("EnginePid").GetInt32();
                var configPath = marker.RootElement.GetProperty("ConfigPath").GetString()
                    ?? throw new InvalidOperationException("Broker fixture did not report its config path.");

                Assert.False(broker.HasExited);
                Assert.True(IsProcessRunning(enginePid), "Broker fixture did not keep its engine process alive.");
                Assert.Throws<IOException>(() => new FileStream(
                    lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None));

                broker.Kill();
                await broker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));

                var engineExitDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
                while (IsProcessRunning(enginePid) && DateTime.UtcNow < engineExitDeadline)
                    await Task.Delay(50);
                Assert.False(IsProcessRunning(enginePid), "Kill-on-close job left the VPN engine process running.");

                using (var releasedLock = new FileStream(
                    lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                {
                    Assert.True(releasedLock.CanWrite);
                }

                Assert.True(File.Exists(configPath), "Crash fixture should leave the config for stale cleanup.");
                BrokerProgram.CleanupStaleConfigFiles(engineDirectory);
                Assert.False(File.Exists(configPath), "Next broker startup cleanup should remove the stale config.");
            }
            finally
            {
                if (!broker.HasExited)
                {
                    broker.Kill(entireProcessTree: true);
                    await broker.WaitForExitAsync();
                }
            }
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    private static bool IsProcessRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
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
