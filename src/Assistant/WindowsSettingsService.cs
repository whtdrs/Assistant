using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using System.Threading.Tasks;
using System.Management;
using System.Security.Cryptography;
using System.Threading;

namespace Assistant;

public sealed class WindowsRestartRequiredException : Exception
{
    public int ExitCode { get; }

    public WindowsRestartRequiredException(int exitCode)
        : base(exitCode == 1641
            ? "Операция завершилась успешно. Windows инициировала перезагрузку."
            : "Операция завершилась успешно. Для применения изменений требуется перезагрузка Windows.")
    {
        ExitCode = exitCode;
    }
}

public sealed record MemoryIntegrityState(bool Configured, bool? Running);
public sealed record UltimatePerformancePlanState(bool IsActive, bool HasPreviousPlanBackup);
public sealed record AdvancedBootOptionsState(bool? Enabled, bool HasBackup);
public sealed record WindowsUpdatePauseState(DateTimeOffset? PauseUntil, bool HasBackup);
public sealed record SystemDiskTypeInfo(double BonusScore, string DisplayName);

public sealed record WindowsPerformanceSnapshot(
    int ProcessorAcPercent,
    int ProcessorDcPercent,
    int SleepAcSeconds,
    int SleepDcSeconds,
    int DisplayAcSeconds,
    int DisplayDcSeconds,
    bool HasSavedPowerTimerBackup)
{
    public bool AllPowerTimersDisabled =>
        SleepAcSeconds == 0 && SleepDcSeconds == 0 && DisplayAcSeconds == 0 && DisplayDcSeconds == 0;
}

public sealed record WindowsSettingsSnapshot(
    bool HyperVEnabled,
    bool VbsEnabled,
    bool VbsRunning,
    bool IndexingEnabled,
    bool IndexingRunning,
    int? Ipv4Ttl,
    int? Ipv6HopLimit);

public sealed record WindowsUpdateSnapshot(
    bool UpdateDisabled,
    bool UpdateServiceRunning,
    bool UpdateServicePending,
    string UpdateServiceState,
    string UpdateServiceStartMode,
    bool DriverUpdatesDisabled,
    bool ReservedStorageDisabled,
    long CacheSizeBytes,
    string? TargetReleaseVersion);

public sealed record TaskManagerProcessSnapshot(int ProcessId, string Name, long MemoryBytes, TimeSpan? CpuTime, bool CanTerminate, bool? IsResponding, bool IsHiddenByDefault);

public sealed record UwpAppEntry(string Name, string PackageFullName, bool IsInstalled = true)
{
    public string DisplayName => IsInstalled ? Name : Name + " — уже удалено";
}

public sealed record ExplorerTweakState(
    bool ShowHiddenFiles,
    bool ShowFileExtensions,
    bool OpenThisPc,
    bool HideGallery,
    bool ShowThisPcDesktopIcon,
    bool RemoveShortcutSuffix,
    bool HideFrequentFolders,
    bool HideRecentFiles,
    bool UseItemCheckBoxes,
    bool ConfirmFileDelete,
    bool HideNonRemovableFolders);


public sealed record PcInfoEntry(string Title, string Value);
public sealed record DiskBenchmarkResult(string Drive, double WriteMegabytesPerSecond, double ReadMegabytesPerSecond, long BytesTested);

public sealed record WindowsInfoSnapshot(
    string ProductName,
    string Edition,
    string DisplayVersion,
    string Build,
    string Architecture,
    string InstallDate);


public sealed class WindowsSettingsService
{
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint CreateNew = 1;
    private const uint FileFlagNoBuffering = 0x20000000;
    private const uint FileFlagWriteThrough = 0x80000000;
    private const uint FileFlagSequentialScan = 0x08000000;
    private const int BenchmarkBufferAlignment = 65536;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    private static extern SafeFileHandle CreateBenchmarkFile(
        string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(
        SafeFileHandle file, IntPtr buffer, uint bytesToRead, out uint bytesRead, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(
        SafeFileHandle file, IntPtr buffer, uint bytesToWrite, out uint bytesWritten, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FlushFileBuffers(SafeFileHandle file);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFilePointerEx(SafeFileHandle file, long distance, out long newPosition, uint moveMethod);

    private const int EnumCurrentDisplaySettings = -1;
    private const uint DisplayDeviceAttachedToDesktop = 0x1;
    private const uint DisplayDevicePrimary = 0x4;
    private const uint DisplayDeviceInterfaceName = 0x1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeDisplayDevice
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string? DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string? DeviceString;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string? DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string? DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeDisplayMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string? dmDeviceName;
        public short dmSpecVersion;
        public short dmDriverVersion;
        public short dmSize;
        public short dmDriverExtra;
        public int dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public int dmDisplayOrientation;
        public int dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string? dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel;
        public int dmPelsWidth;
        public int dmPelsHeight;
        public int dmDisplayFlags;
        public int dmDisplayFrequency;
        public int dmICMMethod;
        public int dmICMIntent;
        public int dmMediaType;
        public int dmDitherType;
        public int dmReserved1;
        public int dmReserved2;
        public int dmPanningWidth;
        public int dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevices(string? lpDevice, uint iDevNum, ref NativeDisplayDevice lpDisplayDevice, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettings(string lpszDeviceName, int iModeNum, ref NativeDisplayMode lpDevMode);

    private static readonly HashSet<string> TaskManagerHiddenByDefaultProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "msedgewebview2", "startmenuexperiencehost", "taskmgr", "explorer", "ctfmon",
        "searchindexer", "searchhost", "searchapp", "backgroundtaskhost", "runtimebroker",
        "applicationframehost", "sihost", "widgets", "lockapp", "textinputhost",
        "phoneexperiencehost", "searchprotocolhost", "backgroundtransferhost"
    };

    private static readonly HashSet<string> TaskManagerProtectedProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "smss", "csrss", "wininit", "services",
        "lsass", "winlogon", "svchost", "Secure System", "Memory Compression",
        "dwm", "rundll32", "dllhost", "sihost", "smartscreen", "fontdrvhost",
        "shellhost", "useroobebroker", "shellexperiencehost", "runtimebroker",
        "StartMenuExperienceHost", "SearchHost", "ApplicationFrameHost",
        "TextInputHost", "explorer", "Assistant"
    };
    private static readonly string PowerTimerBackupPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "power-timer-backup.json");
    private static readonly string UltimatePerformanceBackupPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "WindowsSettings", "ultimate-performance-backup.txt");
    private static readonly string AdvancedBootOptionsBackupPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "WindowsSettings", "advanced-boot-options-backup.txt");
    private static readonly string WindowsUpdatePauseBackupPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "WindowsSettings", "windows-update-pause-backup.json");
    private static readonly string WindowsUpdateDisableBackupPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "WindowsSettings", "windows-update-disable-backup.json");
    private static readonly string HideNonRemovableFoldersBackupDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "WindowsSettings", "non-removable-folders-backup");
    private static readonly string VbsConfigurationBackupPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "WindowsSettings", "vbs-configuration-backup.json");

    private static bool ParseBooleanOutput(string output, string settingName)
    {
        if (!bool.TryParse(output.Trim(), out var value))
            throw new InvalidOperationException($"Не удалось достоверно прочитать состояние: {settingName}.");

        return value;
    }

    public WindowsInfoSnapshot ReadWindowsInfo()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion")
            ?? throw new InvalidOperationException("Не удалось прочитать сведения о версии Windows.");
        var product = Convert.ToString(key.GetValue("ProductName")) ?? "Неизвестно";
        var edition = Convert.ToString(key.GetValue("EditionID")) ?? "Неизвестно";
        var displayVersion = Convert.ToString(key.GetValue("DisplayVersion")) ?? Convert.ToString(key.GetValue("ReleaseId")) ?? "Неизвестно";
        var buildNumber = Convert.ToString(key.GetValue("CurrentBuildNumber")) ?? "Неизвестно";
        var revision = Convert.ToString(key.GetValue("UBR"));
        var build = string.IsNullOrWhiteSpace(revision) ? buildNumber : buildNumber + "." + revision;
        var installDateValue = key.GetValue("InstallDate");
        var installDate = installDateValue is null
            ? "Неизвестно"
            : DateTimeOffset.FromUnixTimeSeconds(Convert.ToInt64(installDateValue)).ToLocalTime().ToString("dd.MM.yyyy");
        return new WindowsInfoSnapshot(product, edition, displayVersion, build, Environment.Is64BitOperatingSystem ? "64-разрядная" : "32-разрядная", installDate);
    }


    private const string ExplorerPolicyPath = @"Software\\Microsoft\\Windows\\CurrentVersion\\Policies\\Explorer";

    public Task<string> ReadHiddenDriveLettersAsync() => Task.Run(() =>
    {
        using var key = Registry.CurrentUser.OpenSubKey(ExplorerPolicyPath, writable: false);
        var value = key?.GetValue("NoDrives", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (value is null)
            return string.Empty;
        if (key!.GetValueKind("NoDrives") != RegistryValueKind.DWord || value is not int mask || mask < 0)
            throw new InvalidOperationException("Политика NoDrives имеет неизвестный тип или значение.");

        var letters = new StringBuilder();
        for (var index = 0; index < 26; index++)
            if ((mask & (1 << index)) != 0)
                letters.Append((char)('A' + index));
        return letters.ToString();
    });

    public async Task SetHiddenDriveLettersAsync(string driveLetters)
    {
        var mask = 0;
        foreach (var character in driveLetters)
        {
            if (char.IsWhiteSpace(character) || character == ',' || character == ';')
                continue;
            var letter = char.ToUpperInvariant(character);
            if (letter < 'A' || letter > 'Z')
                throw new ArgumentException("Допустимы только буквы дисков от A до Z.", nameof(driveLetters));
            mask |= 1 << (letter - 'A');
        }

        using (var key = Registry.CurrentUser.CreateSubKey(ExplorerPolicyPath, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть пользовательскую политику Проводника."))
        {
            if (mask == 0)
                key.DeleteValue("NoDrives", throwOnMissingValue: false);
            else
                key.SetValue("NoDrives", mask, RegistryValueKind.DWord);
        }

        var actual = await ReadHiddenDriveLettersAsync();
        var expected = new StringBuilder();
        for (var index = 0; index < 26; index++)
            if ((mask & (1 << index)) != 0)
                expected.Append((char)('A' + index));
        if (!string.Equals(actual, expected.ToString(), StringComparison.Ordinal))
            throw new InvalidOperationException("Windows не подтвердила применение политики NoDrives.");
    }


    private static string DuplicateDriveFixBackupDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "WindowsSettings", "DuplicateDriveFix");

    private static readonly string[] DuplicateDriveNamespaceKeys =
    [
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\Desktop\NameSpace\DelegateFolders\{F5FB2C77-0E2F-4A16-A381-3E560C68BC83}",
        @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Explorer\Desktop\NameSpace\DelegateFolders\{F5FB2C77-0E2F-4A16-A381-3E560C68BC83}"
    ];

    public Task<bool> GetDuplicateDriveFixNeededAsync() => Task.Run(() =>
    {
        if (File.Exists(Path.Combine(DuplicateDriveFixBackupDirectory, "state.json")))
            return false;

        return DuplicateDriveNamespaceKeys.Any(path =>
        {
            using var key = Registry.LocalMachine.OpenSubKey(path, writable: false);
            return key is not null;
        });
    });

    public Task<bool> HasDuplicateDriveFixBackupAsync() =>
        Task.FromResult(File.Exists(Path.Combine(DuplicateDriveFixBackupDirectory, "state.json")));

    public Task ApplyDuplicateDriveFixAsync()
    {
        var directory = DuplicateDriveFixBackupDirectory.Replace("'", "''");
        return RunElevatedPowerShellAsync(@"
$backupDirectory = '" + directory + @"'
$statePath = Join-Path $backupDirectory 'state.json'
if (Test-Path -LiteralPath $statePath -ErrorAction Stop) {
    throw 'Резервная копия уже существует. Сначала восстановите исходные записи.'
}
New-Item -ItemType Directory -Path $backupDirectory -Force -ErrorAction Stop | Out-Null
$targets = @(
    @{ Path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\Desktop\NameSpace\DelegateFolders\{F5FB2C77-0E2F-4A16-A381-3E560C68BC83}'; File = 'native.reg' },
    @{ Path = 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Explorer\Desktop\NameSpace\DelegateFolders\{F5FB2C77-0E2F-4A16-A381-3E560C68BC83}'; File = 'wow6432.reg' }
)
$state = @()
foreach ($target in $targets) {
    $exists = Test-Path -LiteralPath $target.Path -ErrorAction Stop
    if ($exists) {
        $regPath = $target.Path -replace '^HKLM:\\', 'HKLM\'
        & reg.exe export $regPath (Join-Path $backupDirectory $target.File) /y | Out-Null
        if ($LASTEXITCODE -ne 0) { throw ('Не удалось сохранить запись реестра: ' + $target.Path) }
    }
    $state += [pscustomobject]@{ Path = $target.Path; File = $target.File; Existed = $exists }
}
$state | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $statePath -Encoding UTF8 -ErrorAction Stop
foreach ($target in $targets) {
    if (Test-Path -LiteralPath $target.Path -ErrorAction Stop) {
        Remove-Item -LiteralPath $target.Path -Recurse -Force -ErrorAction Stop
    }
}
foreach ($target in $targets) {
    if (Test-Path -LiteralPath $target.Path -ErrorAction Stop) {
        throw ('Windows не подтвердила удаление дублирующей записи: ' + $target.Path)
    }
}
");
    }

    public Task RestoreDuplicateDriveFixAsync()
    {
        var directory = DuplicateDriveFixBackupDirectory.Replace("'", "''");
        return RunElevatedPowerShellAsync(@"
$backupDirectory = '" + directory + @"'
$statePath = Join-Path $backupDirectory 'state.json'
if (-not (Test-Path -LiteralPath $statePath -ErrorAction Stop)) {
    throw 'Резервная копия исправления дублирования дисков не найдена.'
}
$state = @(Get-Content -LiteralPath $statePath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop)
foreach ($entry in $state) {
    if ($entry.Existed) {
        $backupFile = Join-Path $backupDirectory ([string]$entry.File)
        if (-not (Test-Path -LiteralPath $backupFile -ErrorAction Stop)) {
            throw ('Файл резервной копии отсутствует: ' + $backupFile)
        }
        & reg.exe import $backupFile | Out-Null
        if ($LASTEXITCODE -ne 0) { throw ('Не удалось восстановить запись реестра: ' + $entry.Path) }
    }
    elseif (Test-Path -LiteralPath ([string]$entry.Path) -ErrorAction Stop) {
        Remove-Item -LiteralPath ([string]$entry.Path) -Recurse -Force -ErrorAction Stop
    }
}
foreach ($entry in $state) {
    $exists = Test-Path -LiteralPath ([string]$entry.Path) -ErrorAction Stop
    if ([bool]$entry.Existed -ne $exists) {
        throw ('Windows не подтвердила восстановление исходного состояния: ' + $entry.Path)
    }
}
Remove-Item -LiteralPath $backupDirectory -Recurse -Force -ErrorAction Stop
");
    }


    public async Task<DiskBenchmarkResult> MeasureDriveSpeedAsync(string driveRoot, CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
        const int bufferSize = 1024 * 1024;
        const int totalMegabytes = 128;
        var normalizedRoot = Path.GetFullPath(driveRoot);
        var drive = DriveInfo.GetDrives().FirstOrDefault(candidate =>
            candidate.IsReady && (candidate.DriveType is DriveType.Fixed or DriveType.Removable) &&
            string.Equals(Path.GetFullPath(candidate.Name), normalizedRoot, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("Выберите доступный локальный диск или USB-накопитель.");

        var root = drive.RootDirectory.FullName;
        var userTemp = Path.GetFullPath(Path.GetTempPath());
        var targetDirectory = string.Equals(Path.GetPathRoot(userTemp), root, StringComparison.OrdinalIgnoreCase)
            ? userTemp
            : root;
        var path = Path.Combine(targetDirectory, "Assistant-disk-benchmark-" + Guid.NewGuid().ToString("N") + ".tmp");
        var requiredBytes = (long)totalMegabytes * bufferSize;
        if (drive.AvailableFreeSpace < requiredBytes * 2)
            throw new InvalidOperationException("На выбранном диске недостаточно свободного места для безопасного теста (требуется не менее 256 МБ).");

        var allocation = Marshal.AllocHGlobal(bufferSize + BenchmarkBufferAlignment);
        var rawAddress = allocation.ToInt64();
        var alignedBuffer = new IntPtr((rawAddress + BenchmarkBufferAlignment - 1) & ~(long)(BenchmarkBufferAlignment - 1));
        double writeSpeed;
        double readSpeed;
        Exception? benchmarkException = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using (var file = CreateBenchmarkFile(
                path,
                GenericRead | GenericWrite,
                0,
                IntPtr.Zero,
                CreateNew,
                FileFlagNoBuffering | FileFlagWriteThrough | FileFlagSequentialScan,
                IntPtr.Zero))
            {
                if (file.IsInvalid)
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Не удалось создать файл прямого теста накопителя.");

                var writeTimer = Stopwatch.StartNew();
                for (var i = 0; i < totalMegabytes; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var data = new byte[bufferSize];
                    RandomNumberGenerator.Fill(data);
                    Marshal.Copy(data, 0, alignedBuffer, bufferSize);
                    if (!WriteFile(file, alignedBuffer, bufferSize, out var written, IntPtr.Zero))
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "Ошибка прямой записи при тестировании накопителя.");
                    if (written != bufferSize)
                        throw new IOException("Накопитель выполнил неполную запись тестового блока.");
                }

                if (!FlushFileBuffers(file))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Не удалось принудительно записать тестовые данные на накопитель.");
                if (!SetFilePointerEx(file, 0, out _, 0))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Не удалось перейти к началу тестового файла.");
                writeTimer.Stop();
                writeSpeed = totalMegabytes / Math.Max(writeTimer.Elapsed.TotalSeconds, 0.001);

                var readTimer = Stopwatch.StartNew();
                long totalRead = 0;
                while (totalRead < requiredBytes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var remaining = (uint)Math.Min(bufferSize, requiredBytes - totalRead);
                    if (!ReadFile(file, alignedBuffer, remaining, out var read, IntPtr.Zero))
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "Ошибка прямого чтения при тестировании накопителя.");
                    if (read == 0)
                        break;
                    totalRead += read;
                    if (read != remaining)
                        throw new IOException("Накопитель вернул неполный блок при прямом чтении.");
                }
                readTimer.Stop();

                if (totalRead != requiredBytes)
                    throw new IOException("Накопитель вернул меньше данных, чем было записано в тестовом файле.");
                readSpeed = totalMegabytes / Math.Max(readTimer.Elapsed.TotalSeconds, 0.001);
            }
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode is 1 or 50 or 87)
        {
            var unsupported = new NotSupportedException(
                "Этот накопитель или файловая система не поддерживает выравнивание прямого ввода-вывода. Тест остановлен, чтобы не показывать скорость чтения из кэша Windows.",
                exception);
            benchmarkException = unsupported;
            throw unsupported;
        }
        catch (Exception exception)
        {
            benchmarkException = exception;
            throw;
        }
        finally
        {
            Marshal.FreeHGlobal(allocation);
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch (Exception cleanupException)
            {
                if (benchmarkException is null)
                    throw new IOException("Тест завершился, но временный файл не удалось удалить: " + path, cleanupException);

                benchmarkException.Data["TemporaryFileCleanupError"] =
                    "Не удалось удалить временный файл теста: " + path + ". " + cleanupException.Message;
            }
        }

        return new DiskBenchmarkResult(drive.Name, writeSpeed, readSpeed, requiredBytes);
        });
    }

    public Task<IReadOnlyList<PcInfoEntry>> ReadWindowsEnvironmentInfoAsync() => Task.Run<IReadOnlyList<PcInfoEntry>>(() =>
    {
        var entries = new List<PcInfoEntry>
        {
            new("Язык интерфейса", System.Globalization.CultureInfo.CurrentUICulture.DisplayName + " (" + System.Globalization.CultureInfo.CurrentUICulture.Name + ")"),
            new("Регион", System.Globalization.RegionInfo.CurrentRegion.DisplayName + " (" + System.Globalization.RegionInfo.CurrentRegion.Name + ")"),
            new("Часовой пояс", TimeZoneInfo.Local.DisplayName + " · " + TimeZoneInfo.Local.Id)
        };

        static string ReadRegistryValue(string path, string name, string fallback)
        {
            using var key = Registry.LocalMachine.OpenSubKey(path, writable: false);
            return Convert.ToString(key?.GetValue(name)) ?? fallback;
        }

        var uac = ReadRegistryValue(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "EnableLUA", "1");
        entries.Add(new PcInfoEntry("Контроль учётных записей (UAC)", uac == "0" ? "Отключён" : uac == "1" ? "Включён" : "Состояние не определено"));
        var smartScreen = ReadRegistryValue(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer", "SmartScreenEnabled", "Не задано");
        entries.Add(new PcInfoEntry("SmartScreen (параметр Проводника)", smartScreen));
        var vbs = ReadRegistryValue(@"SYSTEM\CurrentControlSet\Control\DeviceGuard", "EnableVirtualizationBasedSecurity", "Не задано");
        entries.Add(new PcInfoEntry("VBS", vbs == "1" ? "Включена в конфигурации" : vbs == "0" ? "Отключена в конфигурации" : "Состояние не определено"));
        var memoryIntegrity = ReadRegistryValue(@"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity", "Enabled", "Не задано");
        entries.Add(new PcInfoEntry("Целостность памяти", memoryIntegrity == "1" ? "Включена в конфигурации" : memoryIntegrity == "0" ? "Отключена в конфигурации" : "Состояние не определено"));
        var credentialGuard = ReadRegistryValue(@"SYSTEM\CurrentControlSet\Control\Lsa", "LsaCfgFlags", "Не задано");
        entries.Add(new PcInfoEntry("Credential Guard", credentialGuard switch
        {
            "0" => "Отключён",
            "1" => "Включён с UEFI lock",
            "2" => "Включён без UEFI lock",
            _ => "Не задано (значение: " + credentialGuard + ")"
        }));
        var dmaProtection = ReadRegistryValue(@"SYSTEM\CurrentControlSet\Control\DeviceGuard", "KernelDMAProtection", "Не задано");
        entries.Add(new PcInfoEntry("Kernel DMA Protection", dmaProtection == "1" ? "Включена в конфигурации" : dmaProtection == "0" ? "Отключена в конфигурации" : "Состояние не определено"));
        var signedBoot = ReadRegistryValue(@"SYSTEM\CurrentControlSet\Control\DeviceGuard", "RequireMicrosoftSignedBootChain", "Не задано");
        entries.Add(new PcInfoEntry("Microsoft signed boot chain", signedBoot == "1" ? "Требуется" : signedBoot == "0" ? "Не требуется" : "Состояние не определено"));
        var platformFeatures = ReadRegistryValue(@"SYSTEM\CurrentControlSet\Control\DeviceGuard", "RequirePlatformSecurityFeatures", "Не задано");
        entries.Add(new PcInfoEntry("VBS — требования к платформе", platformFeatures));

        try
        {
            using var searcher = new ManagementObjectSearcher(
                @"root\Microsoft\Windows\DeviceGuard",
                "SELECT CodeIntegrityPolicyEnforcementStatus, UsermodeCodeIntegrityPolicyEnforcementStatus FROM Win32_DeviceGuard");
            using var results = searcher.Get();
            var found = false;
            foreach (ManagementObject item in results)
            {
                using (item)
                {
                    found = true;
                    static string EnforcementState(object? raw) => Convert.ToInt32(raw ?? 0) switch
                    {
                        0 => "Отключено",
                        1 => "Режим аудита",
                        2 => "Принудительное применение",
                        _ => "Неизвестное состояние"
                    };
                    entries.Add(new PcInfoEntry("WDAC — политики режима ядра", EnforcementState(item["CodeIntegrityPolicyEnforcementStatus"])));
                    entries.Add(new PcInfoEntry("WDAC — политики пользовательского режима", EnforcementState(item["UsermodeCodeIntegrityPolicyEnforcementStatus"])));
                }
            }
            if (!found)
                entries.Add(new PcInfoEntry("WDAC", "Windows не предоставила сведения через Win32_DeviceGuard."));
        }
        catch (Exception exception)
        {
            entries.Add(new PcInfoEntry("WDAC", "Недоступно: " + exception.Message));
        }

        try
        {
            using var searcher = new ManagementObjectSearcher(
                @"root\Microsoft\Windows\Defender",
                "SELECT AMServiceEnabled, AntivirusEnabled, AntispywareEnabled, RealTimeProtectionEnabled, AntivirusSignatureLastUpdated FROM MSFT_MpComputerStatus");
            using var results = searcher.Get();
            var found = false;
            foreach (ManagementObject item in results)
            {
                using (item)
                {
                    found = true;
                    entries.Add(new PcInfoEntry("Microsoft Defender — антивирус", Convert.ToBoolean(item["AntivirusEnabled"] ?? false) ? "Включён" : "Выключен"));
                    entries.Add(new PcInfoEntry("Microsoft Defender — защита в реальном времени", Convert.ToBoolean(item["RealTimeProtectionEnabled"] ?? false) ? "Включена" : "Выключена"));
                    entries.Add(new PcInfoEntry("Microsoft Defender — служба", Convert.ToBoolean(item["AMServiceEnabled"] ?? false) ? "Работает" : "Не активна"));
                    var signature = item["AntivirusSignatureLastUpdated"]?.ToString() ?? string.Empty;
                    if (signature.Length >= 8)
                    {
                        try { signature = ManagementDateTimeConverter.ToDateTime(signature).ToString("dd.MM.yyyy HH:mm"); }
                        catch { }
                    }
                    entries.Add(new PcInfoEntry("Обновление сигнатур Defender", string.IsNullOrWhiteSpace(signature) ? "Недоступно" : signature));
                }
            }
            if (!found)
                entries.Add(new PcInfoEntry("Microsoft Defender", "Поставщик защиты не вернул состояние. Возможно, используется сторонний антивирус."));
        }
        catch (Exception exception)
        {
            entries.Add(new PcInfoEntry("Microsoft Defender", "Недоступно: " + exception.Message));
        }

        
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT LicenseStatus FROM SoftwareLicensingProduct WHERE PartialProductKey IS NOT NULL AND ApplicationID='55c92734-d682-4d71-983e-d6ec3f16059f'");
            using var results = searcher.Get();
            var statuses = new List<int>();
            foreach (ManagementObject item in results)
            {
                using (item)
                {
                    var status = Convert.ToInt32(item["LicenseStatus"] ?? 0);
                    statuses.Add(status);
                    if (status == 1)
                        break;
                }
            }
            var activation = statuses.Contains(1)
                ? "Windows активирована"
                : statuses.Count == 0
                    ? "Состояние активации не получено через WMI"
                    : "Не активирована или требуется проверка лицензии (код " + string.Join(", ", statuses.Distinct()) + ")";
            entries.Add(new PcInfoEntry("Активация Windows", activation));
        }
        catch (Exception exception)
        {
            entries.Add(new PcInfoEntry("Активация Windows", "Недоступно: " + exception.Message));
        }

        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT InstallState FROM Win32_OptionalFeature WHERE Name='Microsoft-Hyper-V-All'");
            using var results = searcher.Get();
            var found = false;
            foreach (ManagementObject item in results)
            {
                using (item)
                {
                    found = true;
                    var state = Convert.ToInt32(item["InstallState"] ?? 0);
                    entries.Add(new PcInfoEntry("Hyper-V", state switch
                    {
                        1 => "Включён",
                        2 => "Отключён",
                        3 => "Не установлен",
                        _ => "Состояние не определено (код " + state + ")"
                    }));
                }
            }
            if (!found)
                entries.Add(new PcInfoEntry("Hyper-V", "Компонент не обнаружен или WMI не вернула состояние."));
        }
        catch (Exception exception)
        {
            entries.Add(new PcInfoEntry("Hyper-V", "Недоступно: " + exception.Message));
        }

return entries;
    });

    private static SystemDiskTypeInfo ClassifyDiskType(int busType, int mediaType, string name, string mediaText, string deviceId)
    {
        var label = busType switch
        {
            8 => "RAID",
            17 => "NVMe SSD",
            10 => "SAS",
            1 => "SCSI",
            2 or 3 => mediaType == 4 ? "IDE SSD" : "IDE HDD",
            11 => mediaType == 4 ? "SATA SSD" : "SATA HDD",
            7 => "USB",
            12 or 13 => "SD",
            14 => "Virtual Disk",
            16 => "Storage Spaces",
            _ => mediaType switch
            {
                5 => "NVMe SSD",
                4 => "SSD",
                3 => "HDD",
                _ => string.Empty
            }
        };

        if (string.IsNullOrWhiteSpace(label))
        {
            var fallback = (name + " " + mediaText + " " + deviceId).ToLowerInvariant();
            if (new[] { "raid", "adaptec", "aacraid", "megaraid", "smart array", "perc", "lsi", "broadcom", "areca", "3ware" }.Any(part => fallback.Contains(part, StringComparison.Ordinal)))
                label = "RAID";
            else if (fallback.Contains("nvme", StringComparison.Ordinal))
                label = "NVMe SSD";
            else if (fallback.Contains("sas", StringComparison.Ordinal))
                label = "SAS";
            else if (fallback.Contains("scsi", StringComparison.Ordinal))
                label = "SCSI";
            else if (fallback.Contains("ide", StringComparison.Ordinal) || fallback.Contains("atapi", StringComparison.Ordinal) || fallback.Contains(" ata", StringComparison.Ordinal))
                label = "IDE";
            else if (fallback.Contains("sd card", StringComparison.Ordinal) || fallback.Contains("sdcard", StringComparison.Ordinal) || fallback.Contains("mmc", StringComparison.Ordinal))
                label = "SD";
            else if (fallback.Contains("storage spaces", StringComparison.Ordinal) || fallback.Contains("storage space", StringComparison.Ordinal))
                label = "Storage Spaces";
            else if (fallback.Contains("usb", StringComparison.Ordinal))
                label = "USB";
            else if (fallback.Contains("ssd", StringComparison.Ordinal) || fallback.Contains("solid", StringComparison.Ordinal))
                label = "SSD";
            else if (fallback.Contains("hdd", StringComparison.Ordinal) || fallback.Contains("hard disk", StringComparison.Ordinal) ||
                mediaText.Contains("Fixed hard disk", StringComparison.OrdinalIgnoreCase))
                label = "HDD";
        }

        var bonus = busType == 17 ? 2d :
            mediaType == 4 ? 1d :
            label.Equals("NVMe SSD", StringComparison.OrdinalIgnoreCase) ? 2d :
            label.Contains("SSD", StringComparison.OrdinalIgnoreCase) ? 1d : 0d;
        return new SystemDiskTypeInfo(bonus, string.IsNullOrWhiteSpace(label) ? "Тип не определён" : label);
    }

    private static SystemDiskTypeInfo DetectDiskType(string index, string model, string mediaText, string deviceId)
    {
        if (!string.IsNullOrWhiteSpace(index))
        {
            try
            {
                using var typeSearcher = new ManagementObjectSearcher(
                    @"root\Microsoft\Windows\Storage",
                    $"SELECT MediaType, BusType FROM MSFT_PhysicalDisk WHERE DeviceId='{index}'");
                using var physicalDisks = typeSearcher.Get();
                foreach (ManagementObject physicalDisk in physicalDisks)
                {
                    using (physicalDisk)
                    {
                        var busType = Convert.ToInt32(physicalDisk["BusType"] ?? 0);
                        var mediaType = Convert.ToInt32(physicalDisk["MediaType"] ?? 0);
                        var result = ClassifyDiskType(busType, mediaType, model, mediaText, deviceId);
                        if (result.DisplayName != "Тип не определён")
                            return result;
                    }
                }
            }
            catch
            {
            }
        }

        return ClassifyDiskType(0, 0, model, mediaText, deviceId);
    }

    public Task<SystemDiskTypeInfo> ReadSystemDiskTypeInfoAsync() => Task.Run(() =>
    {
        try
        {
            var systemDrive = Path.GetPathRoot(Environment.SystemDirectory)?.TrimEnd('\\');
            if (string.IsNullOrWhiteSpace(systemDrive))
                return new SystemDiskTypeInfo(0, "Тип не определён");

            using var partitionSearcher = new ManagementObjectSearcher(
                $"ASSOCIATORS OF {{Win32_LogicalDisk.DeviceID='{systemDrive}'}} WHERE AssocClass=Win32_LogicalDiskToPartition");
            using var partitions = partitionSearcher.Get();
            foreach (ManagementObject partition in partitions)
            {
                using (partition)
                {
                    var partitionId = Convert.ToString(partition["DeviceID"]);
                    if (string.IsNullOrWhiteSpace(partitionId))
                        continue;
                    using var driveSearcher = new ManagementObjectSearcher(
                        $"ASSOCIATORS OF {{Win32_DiskPartition.DeviceID='{partitionId}'}} WHERE AssocClass=Win32_DiskDriveToDiskPartition");
                    using var drives = driveSearcher.Get();
                    foreach (ManagementObject drive in drives)
                    {
                        using (drive)
                        {
                            var result = DetectDiskType(
                                Convert.ToString(drive["Index"]) ?? string.Empty,
                                Convert.ToString(drive["Model"]) ?? string.Empty,
                                Convert.ToString(drive["MediaType"]) ?? string.Empty,
                                Convert.ToString(drive["DeviceID"]) ?? string.Empty);
                            if (result.DisplayName != "Тип не определён")
                                return result;
                        }
                    }
                }
            }
        }
        catch
        {
        }
        return new SystemDiskTypeInfo(0, "Тип не определён");
    });

    public Task<IReadOnlyList<PcInfoEntry>> ReadPcHardwareInfoAsync() => Task.Run<IReadOnlyList<PcInfoEntry>>(() =>
    {
        var entries = new List<PcInfoEntry>();
        static string Bytes(ulong value)
        {
            string[] units = ["Б", "КБ", "МБ", "ГБ", "ТБ"];
            double amount = value; var index = 0;
            while (amount >= 1024 && index < units.Length - 1) { amount /= 1024; index++; }
            return amount.ToString("0.##") + " " + units[index];
        }
        static string V(ManagementBaseObject item, string name) =>
            Convert.ToString(item[name], System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
        void Query(string title, string query, Func<ManagementBaseObject, string> format, string? scope = null, bool separateItems = false)
        {
            try
            {
                var values = new List<string>();
                var itemNumber = 0;
                using var searcher = scope is null ? new ManagementObjectSearcher(query) : new ManagementObjectSearcher(scope, query);
                using var results = searcher.Get();
                foreach (ManagementObject item in results)
                {
                    using (item)
                    {
                        var value = format(item);
                        if (string.IsNullOrWhiteSpace(value))
                            continue;

                        if (separateItems)
                            entries.Add(new PcInfoEntry(title + " · " + (++itemNumber).ToString(System.Globalization.CultureInfo.InvariantCulture), value));
                        else
                            values.Add(value);
                    }
                }

                if (!separateItems || itemNumber == 0)
                    entries.Add(new PcInfoEntry(title, values.Count == 0 ? "Не обнаружено" : string.Join(Environment.NewLine, values)));
            }
            catch (Exception ex) { entries.Add(new PcInfoEntry(title, "Недоступно: " + ex.Message)); }
        }
        Query("Модель компьютера", "SELECT Manufacturer, Model FROM Win32_ComputerSystem",
            item => string.Join(" · ", new[] { V(item, "Manufacturer"), V(item, "Model") }.Where(value => !string.IsNullOrWhiteSpace(value))));
        Query("Процессор", "SELECT Name FROM Win32_Processor", item => V(item, "Name"));
        Query("Ядра и потоки", "SELECT NumberOfCores, NumberOfLogicalProcessors FROM Win32_Processor",
            item => $"{V(item, "NumberOfCores")} ядер / {V(item, "NumberOfLogicalProcessors")} логических потоков");
        Query("Частота и кэш CPU", "SELECT MaxClockSpeed, CurrentClockSpeed, L2CacheSize, L3CacheSize, SocketDesignation, VirtualizationFirmwareEnabled, VMMonitorModeExtensions, ProcessorId FROM Win32_Processor", item =>
        {
            static string Cache(string raw) => ulong.TryParse(raw, out var kb) && kb > 0 ? (kb / 1024d).ToString("0.##") + " МБ" : "н/д";
            var maxMhz = ulong.TryParse(V(item, "MaxClockSpeed"), out var maxSpeed) ? maxSpeed : 0;
            var currentMhz = ulong.TryParse(V(item, "CurrentClockSpeed"), out var currentSpeed) ? currentSpeed : 0;
            var virtualization = V(item, "VirtualizationFirmwareEnabled");
            var extensions = V(item, "VMMonitorModeExtensions");
            return string.Join(Environment.NewLine, new[]
            {
                "Максимальная частота: " + (maxMhz > 0 ? (maxMhz / 1000d).ToString("0.##") + " ГГц" : "н/д"),
                "Текущая частота: " + (currentMhz > 0 ? (currentMhz / 1000d).ToString("0.##") + " ГГц" : "н/д"),
                "Кэш L2: " + Cache(V(item, "L2CacheSize")) + " · L3: " + Cache(V(item, "L3CacheSize")),
                string.IsNullOrWhiteSpace(V(item, "SocketDesignation")) ? null : "Сокет: " + V(item, "SocketDesignation"),
                "Виртуализация в BIOS: " + (virtualization == "True" ? "включена" : virtualization == "False" ? "отключена" : "н/д"),
                "SLAT/VM extensions: " + (extensions == "True" ? "поддерживаются" : extensions == "False" ? "не поддерживаются" : "н/д"),
                string.IsNullOrWhiteSpace(V(item, "ProcessorId")) ? null : "ID: " + V(item, "ProcessorId")
            }.Where(z => !string.IsNullOrWhiteSpace(z)));
        });
        Query("Объём ОЗУ", "SELECT TotalPhysicalMemory FROM Win32_ComputerSystem",
            item => ulong.TryParse(V(item, "TotalPhysicalMemory"), out var value) ? Bytes(value) : "Недоступно");
        Query("Модули ОЗУ", "SELECT DeviceLocator, BankLabel, Manufacturer, PartNumber, Capacity, Speed, ConfiguredClockSpeed, SMBIOSMemoryType, FormFactor, DataWidth, TotalWidth, ConfiguredVoltage FROM Win32_PhysicalMemory", item =>
        {
            var type = V(item, "SMBIOSMemoryType") switch { "20" => "DDR", "21" => "DDR2", "24" => "DDR3", "26" => "DDR4", "34" => "DDR5", _ => "тип н/д" };
            var size = ulong.TryParse(V(item, "Capacity"), out var value) ? Bytes(value) : "объём н/д";
            var speed = V(item, "Speed");
            var configuredSpeed = V(item, "ConfiguredClockSpeed");
            var formFactor = V(item, "FormFactor") switch { "8" => "DIMM", "12" => "SO-DIMM", "21" => "BGA", _ => string.Empty };
            var dataWidth = V(item, "DataWidth");
            var totalWidth = V(item, "TotalWidth");
            var voltage = V(item, "ConfiguredVoltage");
            return string.Join(Environment.NewLine, new[]
            {
                string.Join(" · ", new[] { V(item, "DeviceLocator"), V(item, "BankLabel"), V(item, "Manufacturer").Trim(), V(item, "PartNumber").Trim() }.Where(z => !string.IsNullOrWhiteSpace(z))),
                "Ёмкость: " + size,
                string.Join(" · ", new[] { speed.Length > 0 ? "SPD " + speed + " МГц" : null, configuredSpeed.Length > 0 ? "настроено " + configuredSpeed + " МГц" : null, type, formFactor }.Where(z => !string.IsNullOrWhiteSpace(z))),
                dataWidth.Length > 0 || totalWidth.Length > 0 ? "Ширина данных: " + (dataWidth.Length > 0 ? dataWidth : "н/д") + " / " + (totalWidth.Length > 0 ? totalWidth : "н/д") + " бит" : null,
                voltage.Length > 0 && voltage != "0" ? "Напряжение: " + (int.TryParse(voltage, out var mv) ? (mv / 1000d).ToString("0.###") + " В" : voltage) : null
            }.Where(z => !string.IsNullOrWhiteSpace(z)));
        }, separateItems: true);
        static ulong? ReadDriverReportedVram(string adapterName)
        {
            if (string.IsNullOrWhiteSpace(adapterName))
                return null;

            try
            {
                const string adaptersPath = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
                using var adapters = Registry.LocalMachine.OpenSubKey(adaptersPath, writable: false);
                if (adapters is null)
                    return null;

                foreach (var subKeyName in adapters.GetSubKeyNames())
                {
                    if (subKeyName.Length != 4 || !subKeyName.All(char.IsAsciiHexDigit))
                        continue;

                    using var adapter = adapters.OpenSubKey(subKeyName, writable: false);
                    if (adapter is null)
                        continue;

                    var description = Convert.ToString(adapter.GetValue("DriverDesc")) ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(description) ||
                        (!string.Equals(description, adapterName, StringComparison.OrdinalIgnoreCase) &&
                         !adapterName.Contains(description, StringComparison.OrdinalIgnoreCase) &&
                         !description.Contains(adapterName, StringComparison.OrdinalIgnoreCase)))
                        continue;

                    var raw = adapter.GetValue("HardwareInformation.qwMemorySize");
                    if (raw is null)
                        continue;

                    try
                    {
                        var bytes = raw switch
                        {
                            ulong unsignedValue => unsignedValue,
                            long signedValue when signedValue > 0 => (ulong)signedValue,
                            byte[] binaryValue when binaryValue.Length >= sizeof(ulong) => BitConverter.ToUInt64(binaryValue, 0),
                            string text when ulong.TryParse(text, System.Globalization.NumberStyles.Integer,
                                System.Globalization.CultureInfo.InvariantCulture, out var parsedValue) => parsedValue,
                            _ => 0UL
                        };
                        if (bytes > 0)
                            return bytes;
                    }
                    catch (Exception exception) when (exception is FormatException or InvalidCastException or OverflowException or ArgumentException)
                    {
                        // Ignore malformed driver metadata and fall back to WMI below.
                    }
                }
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or System.Security.SecurityException or IOException)
            {
                // Registry access is optional; the WMI VRAM value remains available as a fallback.
            }

            return null;
        }

        Query("Видеокарты", "SELECT Name, AdapterCompatibility, VideoProcessor, DriverVersion, DriverDate, AdapterRAM, PNPDeviceID, CurrentBitsPerPixel, CurrentHorizontalResolution, CurrentVerticalResolution, CurrentRefreshRate FROM Win32_VideoController", item =>
        {
            var name = V(item, "Name");
            var wmiBytes = ulong.TryParse(V(item, "AdapterRAM"), out var value) && value > 0 ? value : 0UL;
            var driverBytes = ReadDriverReportedVram(name);
            var ram = driverBytes.HasValue
                ? "VRAM: " + Bytes(driverBytes.Value) + " (данные драйвера)"
                : wmiBytes > 0
                    ? "VRAM: " + Bytes(wmiBytes) + " (WMI; источник может ограничивать значения до 4 ГБ)"
                    : "VRAM: источник не предоставил объём";
            var driver = V(item, "DriverVersion");
            var driverDate = V(item, "DriverDate");
            if (driverDate.Length >= 8) { try { driverDate = ManagementDateTimeConverter.ToDateTime(driverDate).ToString("dd.MM.yyyy"); } catch { } }
            var width = V(item, "CurrentHorizontalResolution");
            var height = V(item, "CurrentVerticalResolution");
            var refresh = V(item, "CurrentRefreshRate");
            return string.Join(Environment.NewLine, new[]
            {
                name,
                string.Join(" · ", new[] { V(item, "AdapterCompatibility"), V(item, "VideoProcessor") }.Where(z => !string.IsNullOrWhiteSpace(z))),
                ram,
                driver.Length > 0 ? "Драйвер: " + driver : null,
                driverDate.Length > 0 ? "Дата драйвера: " + driverDate : null,
                width.Length > 0 && height.Length > 0 ? "Режим: " + width + " × " + height + (refresh.Length > 0 ? " · " + refresh + " Гц" : string.Empty) : null,
                string.IsNullOrWhiteSpace(V(item, "CurrentBitsPerPixel")) ? null : "Цветность: " + V(item, "CurrentBitsPerPixel") + " бит",
                string.IsNullOrWhiteSpace(V(item, "PNPDeviceID")) ? null : "Устройство: " + V(item, "PNPDeviceID")
            }.Where(z => !string.IsNullOrWhiteSpace(z)));
        }, separateItems: true);
        Query("PCI-устройства", "SELECT Name, Manufacturer, PNPDeviceID, PNPClass, Service, Status, ConfigManagerErrorCode FROM Win32_PnPEntity WHERE PNPDeviceID LIKE 'PCI%'", item =>
        {
            var name = V(item, "Name");
            var deviceId = V(item, "PNPDeviceID");
            var errorCode = V(item, "ConfigManagerErrorCode");
            var deviceState = errorCode switch
            {
                "0" => "Работает без ошибок по данным Plug and Play",
                "1" => "Устройство настроено некорректно",
                "2" => "Не удалось запустить драйвер устройства",
                "3" => "Драйвер устройства повреждён",
                "4" => "В реестре указана некорректная конфигурация устройства",
                "5" => "Для устройства требуется ресурс, который Windows не может назначить",
                "6" => "Конфликт загрузочной конфигурации устройства",
                "7" => "Не удалось выполнить фильтрацию устройства",
                "8" => "Не найден загрузчик устройства",
                "9" => "Драйвер не распознал устройство",
                "10" => "Устройство не запускается",
                "11" => "Устройство завершило работу с ошибкой",
                "12" => "Недостаточно свободных ресурсов",
                "13" => "Windows не удалось проверить ресурсы устройства",
                "14" => "Требуется перезагрузка",
                "15" => "Требуется повторное обнаружение устройства",
                "16" => "Не удалось завершить конфигурацию устройства",
                "17" => "Windows настраивает ресурсы устройства",
                "18" => "Требуется переустановка драйвера",
                "19" => "Конфликт конфигурации в реестре",
                "20" => "Не удалось запустить драйвер устройства",
                "21" => "Требуется перезагрузка",
                "22" => "Устройство отключено",
                "23" => "Не удалось запустить устройство",
                "24" => "Устройство отсутствует или работает некорректно",
                "25" => "Windows выполняет настройку устройства",
                "26" => "Устройство не настроено полностью",
                "27" => "Нет допустимой конфигурации ресурсов",
                "28" => "Не установлен драйвер",
                "29" => "Устройство отключено прошивкой",
                "30" => "Конфликт ресурсов устройства",
                "31" => "Windows не удалось загрузить драйвер",
                "32" => "Служба драйвера отключена",
                "33" => "Windows не может определить необходимые ресурсы",
                "34" => "Не найдена конфигурация устройства",
                "35" => "В прошивке отсутствует необходимая таблица конфигурации",
                "36" => "Не удалось назначить прерывание устройству",
                "37" => "Не удалось инициализировать драйвер",
                "38" => "Предыдущий экземпляр драйвера ещё не завершён",
                "39" => "Драйвер отсутствует или повреждён",
                "40" => "В реестре отсутствует необходимый ключ службы драйвера",
                "41" => "Windows не удалось загрузить драйвер устройства",
                "42" => "Обнаружено дублирующееся устройство",
                "43" => "Windows остановила устройство после сообщения об ошибке",
                "44" => "Приложение или служба остановили устройство",
                "45" => "Устройство не подключено",
                "46" => "Устройство недоступно во время завершения работы Windows",
                "47" => "Устройство подготовлено к безопасному извлечению",
                "48" => "Запуск устройства заблокирован из-за проблем с драйвером",
                "49" => "Системный раздел реестра достиг предельного размера",
                "52" => "Windows не может проверить цифровую подпись драйвера",
                _ => string.IsNullOrWhiteSpace(errorCode) ? "Код состояния не предоставлен" : "Неизвестный код состояния: " + errorCode
            };
            return string.Join(Environment.NewLine, new[]
            {
                name,
                string.IsNullOrWhiteSpace(V(item, "Manufacturer")) ? null : "Производитель: " + V(item, "Manufacturer"),
                string.IsNullOrWhiteSpace(V(item, "PNPClass")) ? null : "Класс: " + V(item, "PNPClass"),
                string.IsNullOrWhiteSpace(V(item, "Service")) ? null : "Служба драйвера: " + V(item, "Service"),
                "Состояние: " + deviceState,
                string.IsNullOrWhiteSpace(V(item, "Status")) ? null : "Статус PnP: " + V(item, "Status"),
                string.IsNullOrWhiteSpace(deviceId) ? null : "ID: " + deviceId
            }.Where(value => !string.IsNullOrWhiteSpace(value)));
        }, separateItems: true);
        Query("Материнская плата", "SELECT Manufacturer, Product, Version, SerialNumber, HostingBoard FROM Win32_BaseBoard",
            item => string.Join(Environment.NewLine, new[]
            {
                string.Join(" · ", new[] { V(item, "Manufacturer"), V(item, "Product"), V(item, "Version") }.Where(value => !string.IsNullOrWhiteSpace(value))),
                string.IsNullOrWhiteSpace(V(item, "SerialNumber")) || V(item, "SerialNumber") == "To be filled by O.E.M." ? null : "Серийный номер: " + V(item, "SerialNumber"),
                "Системная плата: " + (V(item, "HostingBoard") == "True" ? "да" : V(item, "HostingBoard") == "False" ? "нет" : "н/д")
            }.Where(value => !string.IsNullOrWhiteSpace(value))));
        Query("BIOS", "SELECT Manufacturer, Name, SMBIOSBIOSVersion, Version, ReleaseDate, BIOSVersion, SMBIOSMajorVersion, SMBIOSMinorVersion FROM Win32_BIOS", item =>
        {
            var date = V(item, "ReleaseDate");
            if (date.Length >= 8) { try { date = ManagementDateTimeConverter.ToDateTime(date).ToString("dd.MM.yyyy"); } catch { } }
            var versions = item["BIOSVersion"] as string[];
            return string.Join(Environment.NewLine, new[]
            {
                string.Join(" · ", new[] { V(item, "Manufacturer"), V(item, "Name"), V(item, "SMBIOSBIOSVersion"), V(item, "Version") }.Where(z => !string.IsNullOrWhiteSpace(z))),
                date.Length > 0 ? "Дата выпуска: " + date : null,
                versions is { Length: > 0 } ? "Версии: " + string.Join(", ", versions.Where(value => !string.IsNullOrWhiteSpace(value))) : null,
                "SMBIOS: " + V(item, "SMBIOSMajorVersion") + "." + V(item, "SMBIOSMinorVersion")
            }.Where(z => !string.IsNullOrWhiteSpace(z)));
        });
        Query("Накопители", "SELECT Model, Size, MediaType, DeviceID, Index, InterfaceType, FirmwareRevision, SerialNumber, Partitions, Status FROM Win32_DiskDrive", item =>
        {
            var size = ulong.TryParse(V(item, "Size"), out var value) ? Bytes(value) : "объём н/д";
            var diskType = DetectDiskType(V(item, "Index"), V(item, "Model"), V(item, "MediaType"), V(item, "DeviceID"));
            var mediaType = V(item, "MediaType");
            var serial = V(item, "SerialNumber").Trim();
            if (serial.Length == 0 || serial.All(ch => ch == '0')) serial = string.Empty;
            return string.Join(Environment.NewLine, new[]
            {
                V(item, "Model"),
                "Ёмкость: " + size + " · Тип: " + diskType.DisplayName,
                string.IsNullOrWhiteSpace(V(item, "InterfaceType")) ? null : "Интерфейс: " + V(item, "InterfaceType"),
                string.IsNullOrWhiteSpace(mediaType) ? null : "Носитель: " + mediaType,
                string.IsNullOrWhiteSpace(V(item, "FirmwareRevision")) ? null : "Прошивка: " + V(item, "FirmwareRevision"),
                string.IsNullOrWhiteSpace(V(item, "Partitions")) ? null : "Разделов: " + V(item, "Partitions"),
                string.IsNullOrWhiteSpace(V(item, "Status")) ? null : "Состояние: " + V(item, "Status"),
                serial.Length > 0 ? "Серийный номер: " + serial : null
            }.Where(z => !string.IsNullOrWhiteSpace(z)));
        }, separateItems: true);
        Query("Разделы и свободное место", "SELECT DeviceID, VolumeName, FileSystem, Size, FreeSpace FROM Win32_LogicalDisk WHERE DriveType = 3", item =>
        {
            var size = ulong.TryParse(V(item, "Size"), out var total) ? Bytes(total) : "общий объём н/д";
            var free = ulong.TryParse(V(item, "FreeSpace"), out var available) ? Bytes(available) : "свободное место н/д";
            var volume = V(item, "VolumeName");
            var fileSystem = V(item, "FileSystem");
            return string.Join(" · ", new[]
            {
                V(item, "DeviceID"),
                string.IsNullOrWhiteSpace(volume) ? null : volume,
                string.IsNullOrWhiteSpace(fileSystem) ? null : fileSystem,
                size,
                "свободно " + free
            }.Where(value => !string.IsNullOrWhiteSpace(value)));
        }, separateItems: true);
        Query("Режим видеоконтроллера", "SELECT CurrentHorizontalResolution, CurrentVerticalResolution, CurrentRefreshRate FROM Win32_VideoController", item =>
        {
            var width = V(item, "CurrentHorizontalResolution");
            var height = V(item, "CurrentVerticalResolution");
            var refresh = V(item, "CurrentRefreshRate");
            return width.Length > 0 && height.Length > 0
                ? $"{width} × {height}" + (refresh.Length > 0 ? $" · {refresh} Гц" : string.Empty)
                : "Разрешение не предоставлено WMI";
        });
        Query("TPM", "SELECT IsEnabled_InitialValue, IsActivated_InitialValue, SpecVersion FROM Win32_Tpm",
            item => $"Версия {V(item, "SpecVersion")} · включён: {V(item, "IsEnabled_InitialValue")} · активирован: {V(item, "IsActivated_InitialValue")}",
            @"root\CIMV2\Security\MicrosoftTpm");
        Query("Мониторы", "SELECT UserFriendlyName, ManufacturerName, ProductCodeID, SerialNumberID, WeekOfManufacture, YearOfManufacture, InstanceName FROM WmiMonitorID", item =>
        {
            static string DecodeMonitorField(ManagementBaseObject monitor, string propertyName)
            {
                var chars = monitor[propertyName] as ushort[];
                return chars is null ? string.Empty : new string(chars.Where(ch => ch != 0).Select(ch => (char)ch).ToArray()).Trim();
            }

            var name = DecodeMonitorField(item, "UserFriendlyName");
            var manufacturer = DecodeMonitorField(item, "ManufacturerName");
            var productCode = DecodeMonitorField(item, "ProductCodeID");
            var serial = DecodeMonitorField(item, "SerialNumberID");
            var week = V(item, "WeekOfManufacture");
            var year = V(item, "YearOfManufacture");
            return string.Join(Environment.NewLine, new[]
            {
                string.Join(" · ", new[] { name, manufacturer, productCode }.Where(value => !string.IsNullOrWhiteSpace(value))),
                serial.Length > 0 && serial.All(ch => ch == '0') ? null : serial.Length > 0 ? "Серийный номер: " + serial : null,
                week.Length > 0 && year.Length > 0 ? "Дата производства: неделя " + week + " / " + year : null,
                "ID: " + V(item, "InstanceName")
            }.Where(value => !string.IsNullOrWhiteSpace(value)));
        }, @"root\wmi", separateItems: true);

        void AddActiveDisplayEntries()
        {
            try
            {
                var monitorNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    using var monitorSearcher = new ManagementObjectSearcher(
                        @"root\wmi", "SELECT InstanceName, UserFriendlyName FROM WmiMonitorID");
                    using var monitorResults = monitorSearcher.Get();
                    foreach (ManagementObject monitorObject in monitorResults)
                    {
                        using (monitorObject)
                        {
                            var instance = V(monitorObject, "InstanceName");
                            var chars = monitorObject["UserFriendlyName"] as ushort[];
                            var name = chars is null
                                ? string.Empty
                                : new string(chars.Where(ch => ch != 0).Select(ch => (char)ch).ToArray()).Trim();
                            if (!string.IsNullOrWhiteSpace(instance) && !string.IsNullOrWhiteSpace(name))
                                monitorNames[instance] = name;
                        }
                    }
                }
                catch
                {
                    // Display enumeration still provides active modes if WMI monitor names are unavailable.
                }

                var activeDisplayCount = 0;
                for (uint adapterIndex = 0; ; adapterIndex++)
                {
                    var adapter = new NativeDisplayDevice { cb = Marshal.SizeOf<NativeDisplayDevice>() };
                    if (!EnumDisplayDevices(null, adapterIndex, ref adapter, 0))
                        break;
                    if ((adapter.StateFlags & DisplayDeviceAttachedToDesktop) == 0)
                        continue;

                    var adapterName = adapter.DeviceName ?? string.Empty;
                    var mode = new NativeDisplayMode { dmSize = (short)Marshal.SizeOf<NativeDisplayMode>() };
                    var hasMode = adapterName.Length > 0 &&
                        EnumDisplaySettings(adapterName, EnumCurrentDisplaySettings, ref mode);
                    var resolution = hasMode && mode.dmPelsWidth > 0 && mode.dmPelsHeight > 0
                        ? mode.dmPelsWidth + " × " + mode.dmPelsHeight
                        : "н/д";
                    var refreshRate = hasMode && mode.dmDisplayFrequency > 1
                        ? mode.dmDisplayFrequency + " Гц"
                        : "н/д";
                    var isPrimary = (adapter.StateFlags & DisplayDevicePrimary) != 0;
                    var foundMonitor = false;

                    for (uint monitorIndex = 0; ; monitorIndex++)
                    {
                        var monitor = new NativeDisplayDevice { cb = Marshal.SizeOf<NativeDisplayDevice>() };
                        if (!EnumDisplayDevices(adapterName, monitorIndex, ref monitor, DisplayDeviceInterfaceName))
                            break;

                        foundMonitor = true;
                        var monitorName = string.Empty;
                        var deviceId = monitor.DeviceID ?? string.Empty;
                        var idParts = deviceId.Split(new[] { '\\', '#' }, StringSplitOptions.RemoveEmptyEntries);
                        if (idParts.Length >= 3)
                        {
                            foreach (var pair in monitorNames)
                            {
                                if (pair.Key.Contains(idParts[1], StringComparison.OrdinalIgnoreCase) &&
                                    pair.Key.Contains(idParts[2], StringComparison.OrdinalIgnoreCase))
                                {
                                    monitorName = pair.Value;
                                    break;
                                }
                            }
                        }

                        if (string.IsNullOrWhiteSpace(monitorName))
                            monitorName = monitor.DeviceString ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(monitorName))
                            monitorName = "Неизвестный монитор";

                        entries.Add(new PcInfoEntry(
                            "Активный дисплей · " + (++activeDisplayCount).ToString(System.Globalization.CultureInfo.InvariantCulture),
                            string.Join(Environment.NewLine, new[]
                            {
                                monitorName,
                                "Разрешение: " + resolution,
                                "Частота обновления: " + refreshRate,
                                "Основной дисплей: " + (isPrimary ? "да" : "нет"),
                                string.IsNullOrWhiteSpace(adapter.DeviceString) ? null : "Видеоконтроллер: " + adapter.DeviceString,
                                deviceId.Length == 0 ? null : "ID: " + deviceId
                            }.Where(value => !string.IsNullOrWhiteSpace(value)))));
                    }

                    if (!foundMonitor)
                    {
                        entries.Add(new PcInfoEntry(
                            "Активный дисплей · " + (++activeDisplayCount).ToString(System.Globalization.CultureInfo.InvariantCulture),
                            string.Join(Environment.NewLine, new[]
                            {
                                adapter.DeviceString ?? "Неизвестный дисплей",
                                "Разрешение: " + resolution,
                                "Частота обновления: " + refreshRate,
                                "Основной дисплей: " + (isPrimary ? "да" : "нет")
                            })));
                    }
                }

                if (activeDisplayCount == 0)
                    entries.Add(new PcInfoEntry("Активные дисплеи", "Не обнаружено"));
            }
            catch (Exception exception)
            {
                entries.Add(new PcInfoEntry("Активные дисплеи", "Недоступно: " + exception.Message));
            }
        }

        AddActiveDisplayEntries();
        return entries;
    });


    public async Task SetNonRemovableFoldersHiddenAsync(bool hidden)
    {
        if (!hidden)
        {
            await RestoreNonRemovableFoldersAsync();
            return;
        }

        if (Directory.Exists(HideNonRemovableFoldersBackupDirectory))
            throw new InvalidOperationException("Резервная копия папок Проводника уже существует. Сначала восстановите её.");

        var backupDirectory = HideNonRemovableFoldersBackupDirectory.Replace("'", "''");
        var script = "$backupDirectory = '" + backupDirectory + @"'
if (Test-Path -LiteralPath $backupDirectory) { throw 'Резервная копия уже существует.' }
New-Item -ItemType Directory -Path $backupDirectory -Force -ErrorAction Stop | Out-Null
$paths = @(
'SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{A0953C92-50DC-43bf-BE83-3742FED03C9C}',
'SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{f86fa3ab-70d2-4fc7-9c99-fcbf05467f3a}',
'SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{A0953C92-50DC-43bf-BE83-3742FED03C9C}',
'SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{f86fa3ab-70d2-4fc7-9c99-fcbf05467f3a}',
'SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{A8CDFF1C-4878-43be-B5FD-F8091C1C60D0}',
'SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{d3162b92-9365-467a-956b-92703aca08af}',
'SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{A8CDFF1C-4878-43be-B5FD-F8091C1C60D0}',
'SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{d3162b92-9365-467a-956b-92703aca08af}',
'SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{374DE290-123F-4565-9164-39C4925E467B}',
'SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{088e3905-0323-4b02-9826-5d99428e115f}',
'SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{374DE290-123F-4565-9164-39C4925E467B}',
'SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{088e3905-0323-4b02-9826-5d99428e115f}',
'SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{3ADD1653-EB32-4cb0-BBD7-DFA0ABB5ACCA}',
'SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{24ad3ad4-a569-4530-98e1-ab02f9417aa8}',
'SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{3ADD1653-EB32-4cb0-BBD7-DFA0ABB5ACCA}',
'SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{24ad3ad4-a569-4530-98e1-ab02f9417aa8}',
'SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{1CF1260C-4DD0-4ebb-811F-33C572699FDE}',
'SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{3dfdf296-dbec-4fb4-81d1-6a3438bcf4de}',
'SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{1CF1260C-4DD0-4ebb-811F-33C572699FDE}',
'SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{3dfdf296-dbec-4fb4-81d1-6a3438bcf4de}',
'SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{B4BFCC3A-DB2C-424C-B029-7FE99A87C641}',
'SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{B4BFCC3A-DB2C-424C-B029-7FE99A87C641}',
'SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{0DB7E03F-FC29-4DC6-9020-FF41B59E513A}',
'SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{0DB7E03F-FC29-4DC6-9020-FF41B59E513A}'
)
$manifestPath = Join-Path $backupDirectory 'manifest.json'
$manifest = New-Object System.Collections.Generic.List[object]
$index = 0
foreach ($path in $paths) {
    $providerPath = 'Registry::HKEY_LOCAL_MACHINE\' + $path
    if (Test-Path -LiteralPath $providerPath) {
        $file = Join-Path $backupDirectory ($index.ToString('D2') + '.reg')
        & reg.exe export ('HKLM\' + $path) $file /y | Out-Null
        if ($LASTEXITCODE -ne 0) { throw ('Не удалось сохранить раздел реестра: ' + $path) }
        $manifest.Add([pscustomobject]@{ Path = $path; File = $file })
        ConvertTo-Json -InputObject @($manifest) -Depth 4 | Set-Content -LiteralPath $manifestPath -Encoding UTF8 -ErrorAction Stop
        Remove-Item -LiteralPath $providerPath -Recurse -Force -ErrorAction Stop
        $index++
    }
}
if (-not (Test-Path -LiteralPath $manifestPath)) { '[]' | Set-Content -LiteralPath $manifestPath -Encoding UTF8 -ErrorAction Stop }
$remaining = @($paths | Where-Object { Test-Path -LiteralPath ('Registry::HKEY_LOCAL_MACHINE\' + $_) })
if ($remaining.Count -gt 0) { throw ('Не удалось скрыть все папки: ' + ($remaining -join ', ')) }
";
        try
        {
            await RunElevatedPowerShellAsync(script);
            if (!Directory.Exists(HideNonRemovableFoldersBackupDirectory))
                throw new InvalidOperationException("Резервная копия папок Проводника не создана.");
            foreach (var registryPath in GetNonRemovableFolderRegistryPaths())
            {
                using var key = Registry.LocalMachine.OpenSubKey(registryPath, writable: false);
                if (key is not null)
                    throw new InvalidOperationException("Windows не подтвердила скрытие системной папки: " + registryPath);
            }
        }
        catch (Exception applyException)
        {
            try
            {
                if (Directory.Exists(HideNonRemovableFoldersBackupDirectory))
                {
                    var manifestPath = Path.Combine(HideNonRemovableFoldersBackupDirectory, "manifest.json");
                    if (File.Exists(manifestPath))
                        await RestoreNonRemovableFoldersAsync();
                    else
                        Directory.Delete(HideNonRemovableFoldersBackupDirectory, recursive: true);
                }
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException("Не удалось скрыть системные папки и подтвердить восстановление исходного реестра. Резервная копия сохранена.", applyException, rollbackException);
            }
            throw;
        }
    }

    private static IReadOnlyList<string> GetNonRemovableFolderRegistryPaths() =>
    [
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{A0953C92-50DC-43bf-BE83-3742FED03C9C}",
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{f86fa3ab-70d2-4fc7-9c99-fcbf05467f3a}",
        @"SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{A0953C92-50DC-43bf-BE83-3742FED03C9C}",
        @"SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{f86fa3ab-70d2-4fc7-9c99-fcbf05467f3a}",
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{A8CDFF1C-4878-43be-B5FD-F8091C1C60D0}",
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{d3162b92-9365-467a-956b-92703aca08af}",
        @"SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{A8CDFF1C-4878-43be-B5FD-F8091C1C60D0}",
        @"SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{d3162b92-9365-467a-956b-92703aca08af}",
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{374DE290-123F-4565-9164-39C4925E467B}",
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{088e3905-0323-4b02-9826-5d99428e115f}",
        @"SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{374DE290-123F-4565-9164-39C4925E467B}",
        @"SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{088e3905-0323-4b02-9826-5d99428e115f}",
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{3ADD1653-EB32-4cb0-BBD7-DFA0ABB5ACCA}",
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{24ad3ad4-a569-4530-98e1-ab02f9417aa8}",
        @"SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{3ADD1653-EB32-4cb0-BBD7-DFA0ABB5ACCA}",
        @"SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{24ad3ad4-a569-4530-98e1-ab02f9417aa8}",
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{1CF1260C-4DD0-4ebb-811F-33C572699FDE}",
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{3dfdf296-dbec-4fb4-81d1-6a3438bcf4de}",
        @"SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{1CF1260C-4DD0-4ebb-811F-33C572699FDE}",
        @"SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{3dfdf296-dbec-4fb4-81d1-6a3438bcf4de}",
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{B4BFCC3A-DB2C-424C-B029-7FE99A87C641}",
        @"SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{B4BFCC3A-DB2C-424C-B029-7FE99A87C641}",
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{0DB7E03F-FC29-4DC6-9020-FF41B59E513A}",
        @"SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace\{0DB7E03F-FC29-4DC6-9020-FF41B59E513A}"
    ];

    private async Task RestoreNonRemovableFoldersAsync()
    {
        if (!Directory.Exists(HideNonRemovableFoldersBackupDirectory))
            throw new InvalidOperationException("Резервная копия системных папок не найдена.");
        var backupDirectory = HideNonRemovableFoldersBackupDirectory.Replace("'", "''");
        var script = "$backupDirectory = '" + backupDirectory + @"'
$manifestPath = Join-Path $backupDirectory 'manifest.json'
if (-not (Test-Path -LiteralPath $manifestPath)) { throw 'Файл манифеста резервной копии не найден.' }
$manifest = Get-Content -LiteralPath $manifestPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
if ($null -ne $manifest) {
    foreach ($entry in $manifest) {
        if (-not (Test-Path -LiteralPath $entry.File)) { throw ('Файл резервной копии отсутствует: ' + $entry.File) }
        & reg.exe import $entry.File | Out-Null
        if ($LASTEXITCODE -ne 0) { throw ('Не удалось восстановить раздел реестра: ' + $entry.Path) }
    }
    foreach ($entry in $manifest) {
        $providerPath = 'Registry::HKEY_LOCAL_MACHINE\' + $entry.Path
        if (-not (Test-Path -LiteralPath $providerPath)) { throw ('Windows не подтвердила восстановление: ' + $entry.Path) }
    }
}
Remove-Item -LiteralPath $backupDirectory -Recurse -Force -ErrorAction Stop
";
        await RunElevatedPowerShellAsync(script);
        if (Directory.Exists(HideNonRemovableFoldersBackupDirectory))
            throw new InvalidOperationException("Резервная копия не удалена после восстановления.");
    }

    public ExplorerTweakState ReadExplorerTweakState()
    {
        const string advancedPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
        const string policiesPath = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";
        const string galleryPath = @"Software\Classes\CLSID\{e88865ea-0e1c-4e20-9aa6-edcd0212c87c}";
        const string desktopIconsPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\HideDesktopIcons\NewStartPanel";
        const string namingTemplatesPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\NamingTemplates";

        using var key = Registry.CurrentUser.OpenSubKey(advancedPath);
        using var policiesKey = Registry.CurrentUser.OpenSubKey(policiesPath);
        using var galleryKey = Registry.CurrentUser.OpenSubKey(galleryPath);
        using var desktopIconsKey = Registry.CurrentUser.OpenSubKey(desktopIconsPath);
        using var namingTemplatesKey = Registry.CurrentUser.OpenSubKey(namingTemplatesPath);

        var hidden = Convert.ToInt32(key?.GetValue("Hidden", 2) ?? 2) == 1;
        var hideExtensions = Convert.ToInt32(key?.GetValue("HideFileExt", 1) ?? 1) == 0;
        var launchTo = Convert.ToInt32(key?.GetValue("LaunchTo", 2) ?? 2) == 1;
        var hideGallery = Convert.ToInt32(galleryKey?.GetValue("System.IsPinnedToNameSpaceTree", 1) ?? 1) == 0;
        const string thisPcClsid = "{20D04FE0-3AEA-1069-A2D8-08002B30309D}";
        var showThisPc = Convert.ToInt32(desktopIconsKey?.GetValue(thisPcClsid, 0) ?? 0) == 0;
        var shortcutTemplate = Convert.ToString(namingTemplatesKey?.GetValue("ShortcutNameTemplate"));
        var removeShortcutSuffix = string.Equals(shortcutTemplate?.Trim('"'), "%s.lnk", StringComparison.OrdinalIgnoreCase);
        var hideFrequent = Convert.ToInt32(key?.GetValue("ShowFrequent", 1) ?? 1) == 0;
        var hideRecent = Convert.ToInt32(policiesKey?.GetValue("NoRecentDocsHistory", 0) ?? 0) == 1;
        var checkBoxes = Convert.ToInt32(key?.GetValue("AutoCheckSelect", 0) ?? 0) == 1;
        var confirmDelete = Convert.ToInt32(policiesKey?.GetValue("ConfirmFileDelete", 0) ?? 0) == 1;

        return new ExplorerTweakState(hidden, hideExtensions, launchTo, hideGallery, showThisPc,
            removeShortcutSuffix, hideFrequent, hideRecent, checkBoxes, confirmDelete,
            Directory.Exists(HideNonRemovableFoldersBackupDirectory));
    }

    public void SetExplorerTweak(string setting, bool enabled)
    {
        const string advancedPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
        const string policiesPath = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";
        const string galleryPath = @"Software\Classes\CLSID\{e88865ea-0e1c-4e20-9aa6-edcd0212c87c}";
        const string desktopIconsPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\HideDesktopIcons\NewStartPanel";
        const string namingTemplatesPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\NamingTemplates";
        const string thisPcClsid = "{20D04FE0-3AEA-1069-A2D8-08002B30309D}";

        switch (setting)
        {
            case "Hidden":
            case "HideFileExt":
            case "LaunchTo":
            case "ShowFrequent":
            case "AutoCheckSelect":
                using (var key = Registry.CurrentUser.CreateSubKey(advancedPath, true)
                    ?? throw new InvalidOperationException("Не удалось открыть пользовательские настройки Проводника."))
                {
                    switch (setting)
                    {
                        case "Hidden": key.SetValue("Hidden", enabled ? 1 : 2, RegistryValueKind.DWord); break;
                        case "HideFileExt": key.SetValue("HideFileExt", enabled ? 0 : 1, RegistryValueKind.DWord); break;
                        case "LaunchTo": key.SetValue("LaunchTo", enabled ? 1 : 2, RegistryValueKind.DWord); break;
                        case "ShowFrequent": key.SetValue("ShowFrequent", enabled ? 0 : 1, RegistryValueKind.DWord); break;
                        case "AutoCheckSelect": key.SetValue("AutoCheckSelect", enabled ? 1 : 0, RegistryValueKind.DWord); break;
                    }
                }
                break;
            case "HideGallery":
                using (var key = Registry.CurrentUser.CreateSubKey(galleryPath, true)
                    ?? throw new InvalidOperationException("Не удалось изменить видимость раздела «Галерея»."))
                    key.SetValue("System.IsPinnedToNameSpaceTree", enabled ? 0 : 1, RegistryValueKind.DWord);
                break;
            case "ShowThisPcDesktopIcon":
                using (var key = Registry.CurrentUser.CreateSubKey(desktopIconsPath, true)
                    ?? throw new InvalidOperationException("Не удалось изменить значки рабочего стола."))
                    key.SetValue(thisPcClsid, enabled ? 0 : 1, RegistryValueKind.DWord);
                break;
            case "RemoveShortcutSuffix":
                using (var key = Registry.CurrentUser.CreateSubKey(namingTemplatesPath, true)
                    ?? throw new InvalidOperationException("Не удалось изменить шаблон имени ярлыка."))
                {
                    if (enabled)
                        key.SetValue("ShortcutNameTemplate", "%s.lnk", RegistryValueKind.String);
                    else
                        key.DeleteValue("ShortcutNameTemplate", false);
                }
                break;
            case "ShowRecent":
                using (var key = Registry.CurrentUser.CreateSubKey(policiesPath, true)
                    ?? throw new InvalidOperationException("Не удалось изменить историю недавних документов."))
                    key.SetValue("NoRecentDocsHistory", enabled ? 1 : 0, RegistryValueKind.DWord);
                break;
            case "ConfirmFileDelete":
                using (var key = Registry.CurrentUser.CreateSubKey(policiesPath, true)
                    ?? throw new InvalidOperationException("Не удалось изменить подтверждение удаления файлов."))
                    key.SetValue("ConfirmFileDelete", enabled ? 1 : 0, RegistryValueKind.DWord);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(setting), "Неизвестная настройка Проводника.");
        }
    }

    public async Task<WindowsSettingsSnapshot> ReadSnapshotAsync()
    {
        const string script = @"
$hyperVFeature = Get-CimInstance -ClassName Win32_OptionalFeature -Filter ""Name='Microsoft-Hyper-V-All'"" -ErrorAction Stop
$hyperV = ($null -ne $hyperVFeature -and $hyperVFeature.InstallState -eq 1)
$deviceGuard = Get-CimInstance -Namespace 'root\Microsoft\Windows\DeviceGuard' -ClassName Win32_DeviceGuard -ErrorAction Stop
if ($null -eq $deviceGuard) { throw 'Windows не вернула состояние Device Guard / VBS.' }
$vbsStatus = [int]$deviceGuard.VirtualizationBasedSecurityStatus
if ($vbsStatus -notin @(0, 1, 2)) { throw ('Windows вернула неизвестное состояние VBS: ' + $vbsStatus) }
$vbsPolicyPath = 'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard'
$vbsPolicy = $null
if (Test-Path -LiteralPath $vbsPolicyPath -ErrorAction Stop) {
    $vbsPolicyKey = Get-Item -LiteralPath $vbsPolicyPath -ErrorAction Stop
    if ($vbsPolicyKey.GetValueNames() -contains 'EnableVirtualizationBasedSecurity') {
        $vbsPolicy = $vbsPolicyKey.GetValue('EnableVirtualizationBasedSecurity')
        if ($vbsPolicy -isnot [int] -or $vbsPolicy -notin @(0, 1)) {
            throw 'Windows вернула некорректную политику EnableVirtualizationBasedSecurity.'
        }
    }
}
$vbs = if ($null -ne $vbsPolicy) { $vbsPolicy -eq 1 } else { $vbsStatus -gt 0 }
$vbsRunning = $vbsStatus -eq 2
$indexingService = Get-CimInstance Win32_Service -Filter ""Name='WSearch'"" -ErrorAction Stop
$indexing = ($indexingService.StartMode -ne 'Disabled')
$indexingRunning = ($indexingService.State -eq 'Running')
function Get-OptionalRegistryDword([string]$path, [string]$name, [int]$defaultValue, [int]$minimum, [int]$maximum) {
    if (-not (Test-Path -LiteralPath $path -ErrorAction Stop)) { return $defaultValue }
    $key = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($key.GetValueNames() -notcontains $name) { return $defaultValue }
    $value = $key.GetValue($name)
    if ($value -isnot [int] -or $value -lt $minimum -or $value -gt $maximum) {
        throw ('Некорректное значение реестра: ' + $name)
    }
    return $value
}
$ttl = Get-OptionalRegistryDword 'HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters' 'DefaultTTL' 128 1 255
$hop = Get-OptionalRegistryDword 'HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters' 'DefaultHopLimit' 128 0 255
$ttlText = [string]$ttl
$hopText = [string]$hop
'{0}|{1}|{2}|{3}|{4}|{5}|{6}' -f $hyperV,$vbs,$vbsRunning,$indexing,$indexingRunning,$ttlText,$hopText
";
        var output = await RunPowerShellAsync(script);
        var values = output.Trim().Split('|');
        if (values.Length != 7)
            throw new InvalidOperationException("Не удалось прочитать состояние компонентов Windows.");

        var hyperV = ParseBooleanOutput(values[0], "Hyper-V");
        var vbs = ParseBooleanOutput(values[1], "конфигурация VBS");
        var vbsRunning = ParseBooleanOutput(values[2], "активность VBS");
        var indexing = ParseBooleanOutput(values[3], "служба индексирования");
        var indexingRunning = ParseBooleanOutput(values[4], "работа службы индексирования");
        if (!int.TryParse(values[5], out var ttl) || ttl is < 1 or > 255 ||
            !int.TryParse(values[6], out var hop) || hop is < 0 or > 255)
            throw new InvalidOperationException("Windows вернула некорректные значения IPv4 TTL или IPv6 Hop Limit.");

        return new WindowsSettingsSnapshot(hyperV, vbs, vbsRunning, indexing, indexingRunning, ttl, hop);
    }

    public async Task<WindowsUpdateSnapshot> ReadWindowsUpdateSnapshotAsync()
    {
        const string script = @"
$wu = Get-CimInstance Win32_Service -Filter ""Name='wuauserv'"" -ErrorAction Stop
if ($null -eq $wu) { throw 'Служба Windows Update (wuauserv) не найдена.' }
$serviceState = [string]$wu.State
$startMode = [string]$wu.StartMode
if ($serviceState -notin @('Stopped', 'Start Pending', 'Stop Pending', 'Running', 'Continue Pending', 'Pause Pending', 'Paused')) {
    throw ('Неизвестное состояние службы Windows Update: ' + $serviceState)
}
if ($startMode -notin @('Boot', 'System', 'Auto', 'Manual', 'Disabled')) {
    throw ('Неизвестный режим запуска службы Windows Update: ' + $startMode)
}
$policyPath = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate'
$driver = $null
$policy = $null
if (Test-Path -LiteralPath $policyPath -ErrorAction Stop) {
    $policy = Get-Item -LiteralPath $policyPath -ErrorAction Stop
    if ($policy.GetValueNames() -contains 'ExcludeWUDriversInQualityUpdate') {
        $driver = $policy.GetValue('ExcludeWUDriversInQualityUpdate')
    }
}
if ($null -eq $driver) {
    $driversDisabled = $false
} elseif ($driver -is [int] -and $driver -in @(0, 1)) {
    $driversDisabled = $driver -eq 1
} else {
    throw 'Windows вернула некорректное значение политики обновления драйверов.'
}
$reserved = Get-WindowsReservedStorageState -ErrorAction Stop
if ($null -eq $reserved -or $null -eq $reserved.ReservedStorageState) { throw 'Windows не вернула состояние Reserved Storage.' }
$reservedText = [string]$reserved.ReservedStorageState
if ($reservedText -notin @('Enabled', 'Disabled')) { throw ('Неизвестное состояние Reserved Storage: ' + $reservedText) }
$reservedState = $reservedText -eq 'Disabled'
$targetFlag = $null
$targetInfo = $null
if ($null -ne $policy) {
    if ($policy.GetValueNames() -contains 'TargetReleaseVersion') { $targetFlag = $policy.GetValue('TargetReleaseVersion') }
    if ($policy.GetValueNames() -contains 'TargetReleaseVersionInfo') { $targetInfo = $policy.GetValue('TargetReleaseVersionInfo') }
}
if ($null -eq $targetFlag -or ($targetFlag -is [int] -and $targetFlag -eq 0)) {
    $target = ''
} elseif ($targetFlag -is [int] -and $targetFlag -eq 1 -and $targetInfo -is [string] -and -not [string]::IsNullOrWhiteSpace($targetInfo)) {
    $target = $targetInfo
} else {
    throw 'Windows вернула неполную или некорректную политику целевого выпуска Windows.'
}
$auPath = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU'
$noAutoUpdate = 0
if (Test-Path -LiteralPath $auPath) {
    $au = Get-Item -LiteralPath $auPath -ErrorAction Stop
    if ($au.GetValueNames() -contains 'NoAutoUpdate') { $noAutoUpdate = $au.GetValue('NoAutoUpdate') }
}
$disableAccess = 0
if ($null -ne $policy -and $policy.GetValueNames() -contains 'DisableWindowsUpdateAccess') {
    $disableAccess = $policy.GetValue('DisableWindowsUpdateAccess')
}
$policyDisabled = ($noAutoUpdate -is [int] -and $noAutoUpdate -eq 1) -or ($disableAccess -is [int] -and $disableAccess -eq 1)
$servicePending = $serviceState -in @('Start Pending', 'Stop Pending', 'Continue Pending', 'Pause Pending')
'{0}|{1}|{2}|{3}|{4}|{5}|{6}|{7}|{8}' -f ($startMode -eq 'Disabled'),($serviceState -eq 'Running'),$servicePending,$serviceState,$startMode,$driversDisabled,$reservedState,$target,$policyDisabled
";
        var output = await RunPowerShellAsync(script);
        var values = output.Trim().Split('|');
        if (values.Length != 9)
            throw new InvalidOperationException("Не удалось прочитать параметры Windows Update.");

        if (!bool.TryParse(values[0].Trim(), out var updateDisabled) ||
            !bool.TryParse(values[1].Trim(), out var updateServiceRunning) ||
            !bool.TryParse(values[2].Trim(), out var updateServicePending) ||
            string.IsNullOrWhiteSpace(values[3]) ||
            string.IsNullOrWhiteSpace(values[4]) ||
            !bool.TryParse(values[5].Trim(), out var driversDisabled) ||
            !bool.TryParse(values[6].Trim(), out var reservedDisabled) ||
            !bool.TryParse(values[8].Trim(), out var policyDisabled))
        {
            throw new InvalidOperationException("Windows вернула некорректное состояние параметров Windows Update.");
        }

        updateDisabled = updateDisabled || policyDisabled || File.Exists(WindowsUpdateDisableBackupPath);

        return new WindowsUpdateSnapshot(
            updateDisabled,
            updateServiceRunning,
            updateServicePending,
            values[3].Trim(),
            values[4].Trim(),
            driversDisabled,
            reservedDisabled,
            0,
            string.IsNullOrWhiteSpace(values[7]) ? null : values[7].Trim());
    }


    private static readonly string[] WindowsUpdatePauseValueNames =
    [
        "PauseUpdatesStartTime",
        "PauseUpdatesExpiryTime",
        "PauseFeatureUpdatesStartTime",
        "PauseFeatureUpdatesEndTime",
        "PauseQualityUpdatesStartTime",
        "PauseQualityUpdatesEndTime"
    ];

    public Task<WindowsUpdatePauseState> ReadWindowsUpdatePauseStateAsync()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings", writable: false);
        var raw = Convert.ToString(key?.GetValue("PauseUpdatesExpiryTime"));
        DateTimeOffset? pauseUntil = DateTimeOffset.TryParse(
            raw,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
            out var parsed) ? parsed : null;
        return Task.FromResult(new WindowsUpdatePauseState(pauseUntil, File.Exists(WindowsUpdatePauseBackupPath)));
    }

    public async Task PauseWindowsUpdateAsync()
    {
        if (File.Exists(WindowsUpdatePauseBackupPath))
            throw new InvalidOperationException("Сначала восстановите предыдущие параметры приостановки Windows Update.");

        var previous = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        using (var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings", writable: false))
        {
            foreach (var name in WindowsUpdatePauseValueNames)
                previous[name] = Convert.ToString(key?.GetValue(name));
        }

        Directory.CreateDirectory(Path.GetDirectoryName(WindowsUpdatePauseBackupPath)!);
        await File.WriteAllTextAsync(WindowsUpdatePauseBackupPath, JsonSerializer.Serialize(previous));

        var now = DateTimeOffset.UtcNow;
        var start = now.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        var end = now.AddDays(35).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        const string registryPath = @"HKLM:\SOFTWARE\Microsoft\WindowsUpdate\UX\Settings";
        var script = "$path = '" + registryPath + @"'
New-Item -Path $path -Force -ErrorAction Stop | Out-Null
$start = '" + start + @"'
$end = '" + end + @"'
$values = @{
    PauseUpdatesStartTime = $start
    PauseUpdatesExpiryTime = $end
    PauseFeatureUpdatesStartTime = $start
    PauseFeatureUpdatesEndTime = $end
    PauseQualityUpdatesStartTime = $start
    PauseQualityUpdatesEndTime = $end
}
foreach ($entry in $values.GetEnumerator()) {
    New-ItemProperty -Path $path -Name $entry.Key -PropertyType String -Value $entry.Value -Force -ErrorAction Stop | Out-Null
}
";
        try
        {
            await RunElevatedPowerShellAsync(script);
            var state = await ReadWindowsUpdatePauseStateAsync();
            if (!state.PauseUntil.HasValue || state.PauseUntil.Value < now.AddDays(34) || state.PauseUntil.Value > now.AddDays(36))
                throw new InvalidOperationException("Windows не подтвердила приостановку обновлений на 35 дней.");
            using var verifyKey = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings", writable: false);
            foreach (var name in WindowsUpdatePauseValueNames)
            {
                var expected = name.EndsWith("StartTime", StringComparison.OrdinalIgnoreCase) ? start : end;
                var actual = Convert.ToString(verifyKey?.GetValue(name));
                if (!string.Equals(actual, expected, StringComparison.Ordinal))
                    throw new InvalidOperationException("Windows не подтвердила параметр " + name + ".");
            }
        }
        catch (OperationCanceledException cancellationException)
        {
            try
            {
                if (File.Exists(WindowsUpdatePauseBackupPath))
                    await RestoreWindowsUpdatePauseAsync();
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException("Операция приостановки Windows Update была отменена, но автоматический откат не завершился. Резервная копия сохранена.", cancellationException, rollbackException);
            }
            throw;
        }
        catch (Exception applyException)
        {
            try
            {
                await RestoreWindowsUpdatePauseAsync();
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException("Не удалось приостановить обновления и подтвердить восстановление исходных параметров. Резервная копия сохранена.", applyException, rollbackException);
            }
            throw;
        }
    }

    public async Task RestoreWindowsUpdatePauseAsync()
    {
        if (!File.Exists(WindowsUpdatePauseBackupPath))
            throw new InvalidOperationException("Резервная копия параметров Windows Update не найдена.");
        var backupJson = await File.ReadAllTextAsync(WindowsUpdatePauseBackupPath);
        var backup = JsonSerializer.Deserialize<Dictionary<string, string?>>(backupJson)
            ?? throw new InvalidOperationException("Резервная копия параметров Windows Update повреждена.");
        var backupPath = WindowsUpdatePauseBackupPath.Replace("'", "''");
        var names = string.Join(", ", WindowsUpdatePauseValueNames.Select(name => "'" + name + "'"));
        var script = "$backupPath = '" + backupPath + @"'
$path = 'HKLM:\SOFTWARE\Microsoft\WindowsUpdate\UX\Settings'
$backup = Get-Content -LiteralPath $backupPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
foreach ($name in @(" + names + @")) {
    $entry = $backup.PSObject.Properties[$name]
    if ($null -eq $entry -or $null -eq $entry.Value) {
        $current = Get-ItemProperty -LiteralPath $path -ErrorAction Stop
        if ($current.PSObject.Properties.Name -contains $name) {
            Remove-ItemProperty -LiteralPath $path -Name $name -ErrorAction Stop
        }
    } else {
        New-ItemProperty -Path $path -Name $name -PropertyType String -Value ([string]$entry.Value) -Force -ErrorAction Stop | Out-Null
    }
}
";
        await RunElevatedPowerShellAsync(script);

        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings", writable: false);
        foreach (var name in WindowsUpdatePauseValueNames)
        {
            backup.TryGetValue(name, out var expected);
            var actual = Convert.ToString(key?.GetValue(name));
            if (!string.Equals(actual, expected, StringComparison.Ordinal))
                throw new InvalidOperationException("Windows не подтвердила восстановление параметра " + name + ". Резервная копия сохранена.");
        }
        File.Delete(WindowsUpdatePauseBackupPath);
    }


    public bool HasWindowsUpdateDisableBackup() => File.Exists(WindowsUpdateDisableBackupPath);

    public async Task SetWindowsUpdateDisabledAsync(bool disabled)
    {
        if (!disabled)
        {
            if (File.Exists(WindowsUpdateDisableBackupPath))
            {
                await RestoreWindowsUpdateDisabledAsync();
                return;
            }

            await RunElevatedPowerShellAsync(@"
Set-Service -Name wuauserv -StartupType Manual -ErrorAction Stop
$service = Get-CimInstance Win32_Service -Filter ""Name='wuauserv'"" -ErrorAction Stop
if ($service.State -ne 'Running') { Start-Service -Name wuauserv -ErrorAction Stop }
$deadline = (Get-Date).AddSeconds(30)
do {
    $service = Get-CimInstance Win32_Service -Filter ""Name='wuauserv'"" -ErrorAction Stop
    if ($service.State -eq 'Running' -and $service.StartMode -eq 'Manual') { break }
    if ($service.State -notin @('Start Pending', 'Running')) { throw ('Не удалось запустить Windows Update: ' + $service.State) }
    Start-Sleep -Milliseconds 500
} while ((Get-Date) -lt $deadline)
if ($service.State -ne 'Running' -or $service.StartMode -ne 'Manual') { throw 'Windows Update не перешла в режим Manual/Running.' }
");
            return;
        }

        if (File.Exists(WindowsUpdateDisableBackupPath))
            throw new InvalidOperationException("Windows Update уже отключена Assistant. Сначала восстановите исходные параметры.");

        var backupPath = WindowsUpdateDisableBackupPath.Replace("'", "''");
        var script = "$backupPath = '" + backupPath + @"'
if (Test-Path -LiteralPath $backupPath) { throw 'Резервная копия Windows Update уже существует.' }
$items = @(
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate'; Name = 'DoNotConnectToWindowsUpdateInternetLocations' },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate'; Name = 'DisableWindowsUpdateAccess' },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate'; Name = 'DisableDualScan' },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU'; Name = 'NoAutoUpdate' }
)
$saved = @()
foreach ($item in $items) {
    $key = Get-ItemProperty -LiteralPath $item.Path -ErrorAction SilentlyContinue
    $property = if ($null -eq $key) { $null } else { $key.PSObject.Properties[$item.Name] }
    $exists = $null -ne $property
    $value = 0
    if ($exists) { $value = [int]$property.Value }
    $saved += [pscustomobject]@{
        Path = $item.Path
        Name = $item.Name
        Exists = $exists
        Value = $value
    }
}
$service = Get-CimInstance Win32_Service -Filter ""Name='wuauserv'"" -ErrorAction Stop
if ($service.State -notin @('Running', 'Stopped')) { throw ('Служба Windows Update сейчас меняет состояние: ' + $service.State + '. Повторите позже.') }
if ($service.StartMode -notin @('Auto', 'Manual', 'Disabled')) { throw ('Неподдерживаемый исходный режим запуска wuauserv: ' + $service.StartMode) }
$document = [pscustomobject]@{
    Registry = $saved
    ServiceStartMode = [string]$service.StartMode
    ServiceState = [string]$service.State
}
New-Item -ItemType Directory -Path (Split-Path -Parent $backupPath) -Force -ErrorAction Stop | Out-Null
ConvertTo-Json -InputObject $document -Depth 6 | Set-Content -LiteralPath $backupPath -Encoding UTF8 -ErrorAction Stop

$wuPath = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate'
$auPath = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU'
New-Item -Path $wuPath -Force -ErrorAction Stop | Out-Null
New-Item -Path $auPath -Force -ErrorAction Stop | Out-Null
New-ItemProperty -Path $wuPath -Name 'DoNotConnectToWindowsUpdateInternetLocations' -PropertyType DWord -Value 1 -Force -ErrorAction Stop | Out-Null
New-ItemProperty -Path $wuPath -Name 'DisableWindowsUpdateAccess' -PropertyType DWord -Value 1 -Force -ErrorAction Stop | Out-Null
New-ItemProperty -Path $wuPath -Name 'DisableDualScan' -PropertyType DWord -Value 1 -Force -ErrorAction Stop | Out-Null
New-ItemProperty -Path $auPath -Name 'NoAutoUpdate' -PropertyType DWord -Value 1 -Force -ErrorAction Stop | Out-Null
if ($service.State -ne 'Stopped') { Stop-Service -Name wuauserv -Force -ErrorAction Stop }
Set-Service -Name wuauserv -StartupType Disabled -ErrorAction Stop
$deadline = (Get-Date).AddSeconds(30)
do {
    $service = Get-CimInstance Win32_Service -Filter ""Name='wuauserv'"" -ErrorAction Stop
    if ($service.State -eq 'Stopped' -and $service.StartMode -eq 'Disabled') { break }
    if ($service.State -notin @('Stop Pending', 'Stopped')) { throw ('Не удалось остановить Windows Update: ' + $service.State) }
    Start-Sleep -Milliseconds 500
} while ((Get-Date) -lt $deadline)
if ($service.State -ne 'Stopped' -or $service.StartMode -ne 'Disabled') { throw 'Windows Update не перешла в режим Disabled/Stopped.' }
foreach ($item in $items) {
    $actual = (Get-ItemProperty -LiteralPath $item.Path -Name $item.Name -ErrorAction Stop).$($item.Name)
    if ([int]$actual -ne 1) { throw ('Windows не подтвердила политику ' + $item.Name) }
}
";
        try
        {
            await RunElevatedPowerShellAsync(script);
            if (!File.Exists(WindowsUpdateDisableBackupPath))
                throw new InvalidOperationException("Резервная копия Windows Update не найдена после применения настроек.");
            var snapshot = await ReadWindowsUpdateSnapshotAsync();
            if (!snapshot.UpdateDisabled || snapshot.UpdateServiceRunning || snapshot.UpdateServiceStartMode != "Disabled")
                throw new InvalidOperationException("Windows не подтвердила отключение службы Windows Update.");
        }
        catch (OperationCanceledException cancellationException)
        {
            try
            {
                if (File.Exists(WindowsUpdateDisableBackupPath))
                    await RestoreWindowsUpdateDisabledAsync();
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException("Операция отключения Windows Update была отменена, но автоматический откат не завершился. Резервная копия сохранена.", cancellationException, rollbackException);
            }
            throw;
        }
        catch (Exception applyException)
        {
            try
            {
                if (File.Exists(WindowsUpdateDisableBackupPath))
                    await RestoreWindowsUpdateDisabledAsync();
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException("Не удалось отключить Windows Update и подтвердить восстановление исходных параметров. Резервная копия сохранена.", applyException, rollbackException);
            }
            throw;
        }
    }

    private async Task RestoreWindowsUpdateDisabledAsync()
    {
        if (!File.Exists(WindowsUpdateDisableBackupPath))
            throw new InvalidOperationException("Резервная копия Windows Update не найдена.");
        var backupPath = WindowsUpdateDisableBackupPath.Replace("'", "''");
        var script = "$backupPath = '" + backupPath + @"'
$document = Get-Content -LiteralPath $backupPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
foreach ($item in $document.Registry) {
    if ($item.Exists) {
        New-Item -Path $item.Path -Force -ErrorAction Stop | Out-Null
        New-ItemProperty -Path $item.Path -Name $item.Name -PropertyType DWord -Value ([int]$item.Value) -Force -ErrorAction Stop | Out-Null
    } else {
        $key = Get-ItemProperty -LiteralPath $item.Path -ErrorAction SilentlyContinue
        if ($null -ne $key -and $key.PSObject.Properties.Name -contains $item.Name) {
            Remove-ItemProperty -LiteralPath $item.Path -Name $item.Name -ErrorAction Stop
        }
    }
}
$startupType = switch ([string]$document.ServiceStartMode) {
    'Auto' { 'Automatic' }
    'Manual' { 'Manual' }
    'Disabled' { 'Disabled' }
    default { throw ('Неизвестный исходный режим запуска wuauserv: ' + $document.ServiceStartMode) }
}
Set-Service -Name wuauserv -StartupType $startupType -ErrorAction Stop
$service = Get-CimInstance Win32_Service -Filter ""Name='wuauserv'"" -ErrorAction Stop
if ($document.ServiceState -eq 'Running' -and $service.State -ne 'Running') {
    Start-Service -Name wuauserv -ErrorAction Stop
} elseif ($document.ServiceState -eq 'Stopped' -and $service.State -ne 'Stopped') {
    Stop-Service -Name wuauserv -Force -ErrorAction Stop
}
$deadline = (Get-Date).AddSeconds(30)
do {
    $service = Get-CimInstance Win32_Service -Filter ""Name='wuauserv'"" -ErrorAction Stop
    $stateMatches = [string]$service.State -eq [string]$document.ServiceState
    $modeMatches = [string]$service.StartMode -eq [string]$document.ServiceStartMode
    if ($stateMatches -and $modeMatches) { break }
    Start-Sleep -Milliseconds 500
} while ((Get-Date) -lt $deadline)
if (-not $stateMatches -or -not $modeMatches) { throw 'Windows не подтвердила восстановление службы Windows Update.' }
foreach ($item in $document.Registry) {
    $key = Get-ItemProperty -LiteralPath $item.Path -ErrorAction SilentlyContinue
    $property = if ($null -eq $key) { $null } else { $key.PSObject.Properties[$item.Name] }
    if ($item.Exists -and ($null -eq $property -or [int]$property.Value -ne [int]$item.Value)) { throw ('Не восстановлена политика ' + $item.Name) }
    if (-not $item.Exists -and $null -ne $property) { throw ('Политика ' + $item.Name + ' должна отсутствовать после восстановления.') }
}
Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
";
        await RunElevatedPowerShellAsync(script);
        if (File.Exists(WindowsUpdateDisableBackupPath))
            throw new InvalidOperationException("Резервная копия Windows Update не удалена после восстановления.");
    }



    public Task<long> GetWindowsUpdateCacheSizeAsync() => GetWindowsUpdateCacheSizeCoreAsync();

    private static Task<long> GetWindowsUpdateCacheSizeCoreAsync() => Task.Run(() =>
    {
        var downloadPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "SoftwareDistribution", "Download");
        try
        {
            var attributes = File.GetAttributes(downloadPath);
            if ((attributes & FileAttributes.Directory) == 0)
                throw new IOException("Путь к кэшу Windows Update существует, но не является каталогом.");
        }
        catch (DirectoryNotFoundException)
        {
            return 0L;
        }
        catch (FileNotFoundException)
        {
            return 0L;
        }

        long totalBytes = 0;
        var pending = new Stack<string>();
        pending.Push(downloadPath);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            foreach (var file in Directory.EnumerateFiles(directory))
                totalBytes = checked(totalBytes + new FileInfo(file).Length);

            foreach (var child in Directory.EnumerateDirectories(directory))
                pending.Push(child);
        }

        return totalBytes;
    });

    public Task ClearWindowsUpdateCacheAsync() => RunElevatedPowerShellAsync(@"
$service = Get-CimInstance Win32_Service -Filter ""Name='wuauserv'"" -ErrorAction Stop
if ($null -eq $service) { throw 'Служба Windows Update не найдена.' }
if ($service.State -notin @('Running', 'Stopped')) {
    throw ('Очистка кэша отменена: служба Windows Update находится в переходном или неподдерживаемом состоянии: ' + $service.State)
}
$wasRunning = $service.State -eq 'Running'
$operationError = $null
$restoreError = $null
try {
    if ($wasRunning) {
        Stop-Service -Name wuauserv -Force -ErrorAction Stop
        $deadline = (Get-Date).AddSeconds(30)
        do {
            $current = Get-CimInstance Win32_Service -Filter ""Name='wuauserv'"" -ErrorAction Stop
            if ($current.State -eq 'Stopped') { break }
            if ($current.State -notin @('Stop Pending', 'Running')) {
                throw ('Неожиданное состояние Windows Update при остановке: ' + $current.State)
            }
            Start-Sleep -Milliseconds 500
        } while ((Get-Date) -lt $deadline)
        if ($current.State -ne 'Stopped') {
            throw ('Не удалось остановить Windows Update. Состояние: ' + $current.State)
        }
    }

    $downloadPath = Join-Path $env:windir 'SoftwareDistribution\Download'
    if (Test-Path -LiteralPath $downloadPath -PathType Container -ErrorAction Stop) {
        Get-ChildItem -LiteralPath $downloadPath -Force -ErrorAction Stop |
            Remove-Item -Recurse -Force -ErrorAction Stop
        $remaining = @(Get-ChildItem -LiteralPath $downloadPath -Force -ErrorAction Stop)
        if ($remaining.Count -gt 0) {
            throw ('После очистки в кэше осталось объектов: ' + $remaining.Count)
        }
    }
}
catch {
    $operationError = $_
}
finally {
    if ($wasRunning) {
        try {
            $current = Get-CimInstance Win32_Service -Filter ""Name='wuauserv'"" -ErrorAction Stop
            if ($current.StartMode -eq 'Disabled') {
                throw 'Служба Windows Update переведена в Disabled извне; Assistant не будет принудительно менять этот режим.'
            }
            if ($current.State -ne 'Running') {
                Start-Service -Name wuauserv -ErrorAction Stop
            }
            $deadline = (Get-Date).AddSeconds(30)
            do {
                $restored = Get-CimInstance Win32_Service -Filter ""Name='wuauserv'"" -ErrorAction Stop
                if ($restored.State -eq 'Running') { break }
                if ($restored.State -notin @('Start Pending', 'Stopped')) {
                    throw ('Неожиданное состояние Windows Update при восстановлении: ' + $restored.State)
                }
                Start-Sleep -Milliseconds 500
            } while ((Get-Date) -lt $deadline)
            if ($restored.State -ne 'Running') {
                throw ('Не удалось восстановить работу Windows Update. Состояние: ' + $restored.State)
            }
        }
        catch {
            $restoreError = $_
        }
    }
}
if ($null -ne $operationError -and $null -ne $restoreError) {
    throw ('Очистка кэша не выполнена: ' + $operationError.Exception.Message +
        '. Кроме того, не удалось восстановить службу Windows Update: ' + $restoreError.Exception.Message)
}
if ($null -ne $restoreError) {
    throw ('Не удалось восстановить службу Windows Update после очистки кэша: ' + $restoreError.Exception.Message)
}
if ($null -ne $operationError) {
    throw ('Очистка кэша не выполнена: ' + $operationError.Exception.Message)
}");

    public Task SetDriverUpdatesDisabledAsync(bool disabled) => RunElevatedPowerShellAsync(@"
$path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate'
New-Item -Path $path -Force -ErrorAction Stop | Out-Null
if (" + (disabled ? "$true" : "$false") + @") {
    New-ItemProperty -Path $path -Name ExcludeWUDriversInQualityUpdate -PropertyType DWord -Value 1 -Force -ErrorAction Stop | Out-Null
    $actual = (Get-Item -LiteralPath $path -ErrorAction Stop).GetValue('ExcludeWUDriversInQualityUpdate')
    if ($actual -isnot [int] -or $actual -ne 1) { throw 'Политика отключения обновлений драйверов не подтверждена.' }
} else {
    $key = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($key.GetValueNames() -contains 'ExcludeWUDriversInQualityUpdate') {
        Remove-ItemProperty -LiteralPath $path -Name ExcludeWUDriversInQualityUpdate -ErrorAction Stop
    }
    $verify = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($verify.GetValueNames() -contains 'ExcludeWUDriversInQualityUpdate') {
        throw 'Политика отключения обновлений драйверов не была удалена.'
    }
}");

    public Task SetReservedStorageDisabledAsync(bool disabled) => RunElevatedPowerShellAsync(@"
$requestedState = '" + (disabled ? "Disabled" : "Enabled") + @"'
Set-WindowsReservedStorageState -State $requestedState -Online -ErrorAction Stop | Out-Null
$actualState = [string](Get-WindowsReservedStorageState -ErrorAction Stop).ReservedStorageState
if ($actualState -ne $requestedState) {
    throw ('Windows не подтвердила состояние Reserved Storage. Запрошено: ' + $requestedState + '; фактически: ' + $actualState)
}
");

    public Task SetTargetReleaseVersionAsync(string version)
    {
        if (!Regex.IsMatch(version, @"^\d{2}H[12]$"))
            throw new ArgumentException("Выберите поддерживаемую версию Windows.", nameof(version));

        var script = @"
$path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate'
New-Item -Path $path -Force -ErrorAction Stop | Out-Null
New-ItemProperty -Path $path -Name ProductVersion -PropertyType String -Value 'Windows 11' -Force -ErrorAction Stop | Out-Null
New-ItemProperty -Path $path -Name TargetReleaseVersion -PropertyType DWord -Value 1 -Force -ErrorAction Stop | Out-Null
New-ItemProperty -Path $path -Name TargetReleaseVersionInfo -PropertyType String -Value '" + version + @"' -Force -ErrorAction Stop | Out-Null
$key = Get-Item -LiteralPath $path -ErrorAction Stop
if ($key.GetValue('ProductVersion') -ne 'Windows 11' -or
    $key.GetValue('TargetReleaseVersion') -isnot [int] -or
    $key.GetValue('TargetReleaseVersion') -ne 1 -or
    $key.GetValue('TargetReleaseVersionInfo') -ne '" + version + @"') {
    throw 'Windows не подтвердила политику целевого выпуска.'
}";
        return RunElevatedPowerShellAsync(script);
    }

    public Task ClearTargetReleaseVersionAsync() => RunElevatedPowerShellAsync(@"
$path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate'
if (Test-Path -LiteralPath $path -ErrorAction Stop) {
    $key = Get-Item -LiteralPath $path -ErrorAction Stop
    foreach ($name in @('ProductVersion', 'TargetReleaseVersion', 'TargetReleaseVersionInfo')) {
        if ($key.GetValueNames() -contains $name) {
            Remove-ItemProperty -LiteralPath $path -Name $name -ErrorAction Stop
        }
    }
    $verify = Get-Item -LiteralPath $path -ErrorAction Stop
    $remaining = @($verify.GetValueNames() | Where-Object { $_ -in @('ProductVersion', 'TargetReleaseVersion', 'TargetReleaseVersionInfo') })
    if ($remaining.Count -gt 0) {
        throw ('Не удалось снять политику целевого выпуска: ' + ($remaining -join ', '))
    }
}");

    public async Task<IReadOnlyList<UwpAppEntry>> GetUwpAppsAsync()
    {
        const string script = "Get-AppxPackage | Select-Object Name, PackageFullName | Sort-Object Name -Unique | ConvertTo-Json -Compress";
        var output = await RunPowerShellAsync(script);
        if (string.IsNullOrWhiteSpace(output))
            return Array.Empty<UwpAppEntry>();

        using var document = JsonDocument.Parse(output);
        if (document.RootElement.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return Array.Empty<UwpAppEntry>();

        var entries = new List<UwpAppEntry>();
        var elements = document.RootElement.ValueKind == JsonValueKind.Array
            ? document.RootElement.EnumerateArray().ToArray()
            : new[] { document.RootElement };

        foreach (var item in elements)
        {
            var name = item.TryGetProperty("Name", out var nameElement) ? nameElement.GetString() : null;
            var fullName = item.TryGetProperty("PackageFullName", out var fullNameElement) ? fullNameElement.GetString() : null;
            if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(fullName))
                entries.Add(new UwpAppEntry(name, fullName));
        }

        return entries.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public Task SetHyperVAsync(bool enabled) => RunElevatedPowerShellAsync(@"
$featureName = 'Microsoft-Hyper-V-All'
if (" + (enabled ? "$true" : "$false") + @") {
    $result = Enable-WindowsOptionalFeature -Online -FeatureName $featureName -All -NoRestart -ErrorAction Stop
    $state = [string](Get-WindowsOptionalFeature -Online -FeatureName $featureName -ErrorAction Stop).State
    if ($state -eq 'EnablePending') { exit 3010 }
    if ($state -ne 'Enabled') { throw ('Hyper-V не включён. Состояние: ' + $state) }
} else {
    $result = Disable-WindowsOptionalFeature -Online -FeatureName $featureName -NoRestart -ErrorAction Stop
    $state = [string](Get-WindowsOptionalFeature -Online -FeatureName $featureName -ErrorAction Stop).State
    if ($state -eq 'DisablePending') { exit 3010 }
    if ($state -notin @('Disabled', 'DisabledWithPayloadRemoved')) { throw ('Hyper-V не отключён. Состояние: ' + $state) }
}
");


    public bool HasVbsConfigurationBackup() => File.Exists(VbsConfigurationBackupPath);

    public async Task SetVbsAsync(bool enabled)
    {
        var backupPath = VbsConfigurationBackupPath.Replace("'", "''");
        var backupScript = "$backupPath = '" + backupPath + @"'
if (-not (Test-Path -LiteralPath $backupPath)) {
    $items = @(
        @{ Path = 'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard'; Name = 'EnableVirtualizationBasedSecurity' },
        @{ Path = 'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard'; Name = 'RequirePlatformSecurityFeatures' },
        @{ Path = 'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard'; Name = 'RequireMicrosoftSignedBootChain' },
        @{ Path = 'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard'; Name = 'KernelDMAProtection' },
        @{ Path = 'HKLM:\SYSTEM\CurrentControlSet\Control\Lsa'; Name = 'LsaCfgFlags' },
        @{ Path = 'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity'; Name = 'Enabled' }
    )
    $saved = @()
    foreach ($item in $items) {
        $key = Get-ItemProperty -LiteralPath $item.Path -ErrorAction SilentlyContinue
        $property = if ($null -eq $key) { $null } else { $key.PSObject.Properties[$item.Name] }
        $exists = $null -ne $property
        $value = 0
        if ($exists) { $value = [int]$property.Value }
        $saved += [pscustomobject]@{
            Path = $item.Path
            Name = $item.Name
            Exists = $exists
            Value = $value
        }
    }
    $bcd = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw ('Не удалось сохранить BCD: ' + ($bcd -join ' ')) }
    $bcdMatch = [regex]::Match(($bcd -join [Environment]::NewLine), '(?im)^\s*hypervisorlaunchtype\s+(\S+)\s*$')
    $bcdValue = ''
    if ($bcdMatch.Success) { $bcdValue = $bcdMatch.Groups[1].Value }
    $document = [pscustomobject]@{
        Registry = $saved
        BcdExists = $bcdMatch.Success
        BcdValue = $bcdValue
    }
    New-Item -ItemType Directory -Path (Split-Path -Parent $backupPath) -Force -ErrorAction Stop | Out-Null
    ConvertTo-Json -InputObject $document -Depth 6 | Set-Content -LiteralPath $backupPath -Encoding UTF8 -ErrorAction Stop
} else {
    $null = Get-Content -LiteralPath $backupPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
}
";
        var enableValue = enabled ? 1 : 0;
        var platformValue = enabled ? 3 : 0;
        var signedBootValue = enabled ? 1 : 0;
        var dmaValue = enabled ? 1 : 0;
        var lsaValue = enabled ? 2 : 0; // Enable Credential Guard without a UEFI lock so the saved configuration remains reversible.
        var hvciValue = enabled ? 1 : 0;
        var hypervisor = enabled ? "auto" : "off";
        var applyScript = "$values = @(\n" +
            "    @{ Path = 'HKLM:\\SYSTEM\\CurrentControlSet\\Control\\DeviceGuard'; Name = 'EnableVirtualizationBasedSecurity'; Value = " + enableValue + " },\n" +
            "    @{ Path = 'HKLM:\\SYSTEM\\CurrentControlSet\\Control\\DeviceGuard'; Name = 'RequirePlatformSecurityFeatures'; Value = " + platformValue + " },\n" +
            "    @{ Path = 'HKLM:\\SYSTEM\\CurrentControlSet\\Control\\DeviceGuard'; Name = 'RequireMicrosoftSignedBootChain'; Value = " + signedBootValue + " },\n" +
            "    @{ Path = 'HKLM:\\SYSTEM\\CurrentControlSet\\Control\\DeviceGuard'; Name = 'KernelDMAProtection'; Value = " + dmaValue + " },\n" +
            "    @{ Path = 'HKLM:\\SYSTEM\\CurrentControlSet\\Control\\Lsa'; Name = 'LsaCfgFlags'; Value = " + lsaValue + " },\n" +
            "    @{ Path = 'HKLM:\\SYSTEM\\CurrentControlSet\\Control\\DeviceGuard\\Scenarios\\HypervisorEnforcedCodeIntegrity'; Name = 'Enabled'; Value = " + hvciValue + " }\n" +
            ")\n" +
            "foreach ($item in $values) { New-Item -Path $item.Path -Force -ErrorAction Stop | Out-Null; New-ItemProperty -Path $item.Path -Name $item.Name -PropertyType DWord -Value $item.Value -Force -ErrorAction Stop | Out-Null }\n" +
            "& bcdedit.exe /set '{current}' hypervisorlaunchtype " + hypervisor + " 2>&1 | Out-Null\n" +
            "if ($LASTEXITCODE -ne 0) { throw 'BCDEdit не смог изменить hypervisorlaunchtype.' }\n" +
            "$bcd = & bcdedit.exe /enum '{current}' 2>&1\n" +
            "if ($LASTEXITCODE -ne 0 -or ($bcd -join [Environment]::NewLine) -notmatch ('(?im)^\\s*hypervisorlaunchtype\\s+' + [regex]::Escape('" + hypervisor + "') + '\\s*$')) { throw 'Windows не подтвердила hypervisorlaunchtype.' }\n" +
            "foreach ($item in $values) { $actual = (Get-ItemProperty -LiteralPath $item.Path -Name $item.Name -ErrorAction Stop).$($item.Name); if ([int]$actual -ne $item.Value) { throw ('Windows не подтвердила ' + $item.Name) } }\n";
        try
        {
            await RunElevatedPowerShellAsync(backupScript + Environment.NewLine + applyScript);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception applyException)
        {
            try
            {
                if (File.Exists(VbsConfigurationBackupPath))
                    await RestoreVbsConfigurationAsync();
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException("Не удалось изменить VBS и подтвердить восстановление исходной конфигурации. Резервная копия сохранена.", applyException, rollbackException);
            }
            throw;
        }
    }

    public async Task RestoreVbsConfigurationAsync()
    {
        if (!File.Exists(VbsConfigurationBackupPath))
            throw new InvalidOperationException("Резервная копия конфигурации VBS не найдена.");
        var backupPath = VbsConfigurationBackupPath.Replace("'", "''");
        var script = "$backupPath = '" + backupPath + @"'
$document = Get-Content -LiteralPath $backupPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
foreach ($item in $document.Registry) {
    if ($item.Exists) {
        New-Item -Path $item.Path -Force -ErrorAction Stop | Out-Null
        New-ItemProperty -Path $item.Path -Name $item.Name -PropertyType DWord -Value ([int]$item.Value) -Force -ErrorAction Stop | Out-Null
    } else {
        $key = Get-ItemProperty -LiteralPath $item.Path -ErrorAction SilentlyContinue
        if ($null -ne $key -and $key.PSObject.Properties.Name -contains $item.Name) {
            Remove-ItemProperty -LiteralPath $item.Path -Name $item.Name -ErrorAction Stop
        }
    }
}
if ($document.BcdExists) {
    & bcdedit.exe /set '{current}' hypervisorlaunchtype ([string]$document.BcdValue) 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось восстановить hypervisorlaunchtype.' }
} else {
    $currentBcd = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось проверить hypervisorlaunchtype перед восстановлением.' }
    $currentMatch = [regex]::Match(($currentBcd -join [Environment]::NewLine), '(?im)^\s*hypervisorlaunchtype\s+(\S+)\s*$')
    if ($currentMatch.Success) {
        & bcdedit.exe /deletevalue '{current}' hypervisorlaunchtype 2>&1 | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Не удалось удалить ранее отсутствовавший hypervisorlaunchtype.' }
    }
}
$verifyBcd = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw 'Не удалось проверить восстановление BCD.' }
$verifyMatch = [regex]::Match(($verifyBcd -join [Environment]::NewLine), '(?im)^\s*hypervisorlaunchtype\s+(\S+)\s*$')
if ($document.BcdExists -and (-not $verifyMatch.Success -or $verifyMatch.Groups[1].Value -ne [string]$document.BcdValue)) { throw 'Windows не подтвердила восстановление hypervisorlaunchtype.' }
if (-not $document.BcdExists -and $verifyMatch.Success) { throw 'hypervisorlaunchtype должен отсутствовать после восстановления.' }
foreach ($item in $document.Registry) {
    $key = Get-ItemProperty -LiteralPath $item.Path -ErrorAction SilentlyContinue
    $property = if ($null -eq $key) { $null } else { $key.PSObject.Properties[$item.Name] }
    if ($item.Exists -and ($null -eq $property -or [int]$property.Value -ne [int]$item.Value)) { throw ('Windows не подтвердила восстановление ' + $item.Name) }
    if (-not $item.Exists -and $null -ne $property) { throw ('Параметр ' + $item.Name + ' должен отсутствовать после восстановления.') }
}
Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
";
        await RunElevatedPowerShellAsync(script);
        if (File.Exists(VbsConfigurationBackupPath))
            throw new InvalidOperationException("Резервная копия VBS не удалена после восстановления.");
    }



    public Task SetIndexingAsync(bool enabled) => RunElevatedPowerShellAsync(enabled
        ? @"
Set-Service -Name WSearch -StartupType Automatic -ErrorAction Stop
$service = Get-CimInstance Win32_Service -Filter ""Name='WSearch'"" -ErrorAction Stop
if ($null -eq $service) { throw 'Служба индексирования Windows Search не найдена.' }
if ($service.State -ne 'Running') { Start-Service -Name WSearch -ErrorAction Stop }
$deadline = (Get-Date).AddSeconds(30)
do {
    $service = Get-CimInstance Win32_Service -Filter ""Name='WSearch'"" -ErrorAction Stop
    if ($service.State -eq 'Running' -and $service.StartMode -eq 'Auto') { break }
    if ($service.State -notin @('Start Pending', 'Stopped', 'Running')) {
        throw ('Неожиданное состояние Windows Search: ' + $service.State)
    }
    Start-Sleep -Milliseconds 500
} while ((Get-Date) -lt $deadline)
if ($service.State -ne 'Running' -or $service.StartMode -ne 'Auto') {
    throw ('Windows Search не перешла в состояние Running/Auto. State=' + $service.State + '; StartMode=' + $service.StartMode)
}
"
        : @"
$service = Get-CimInstance Win32_Service -Filter ""Name='WSearch'"" -ErrorAction Stop
if ($null -eq $service) { throw 'Служба индексирования Windows Search не найдена.' }
if ($service.State -ne 'Stopped') { Stop-Service -Name WSearch -Force -ErrorAction Stop }
Set-Service -Name WSearch -StartupType Disabled -ErrorAction Stop
$deadline = (Get-Date).AddSeconds(30)
do {
    $service = Get-CimInstance Win32_Service -Filter ""Name='WSearch'"" -ErrorAction Stop
    if ($service.State -eq 'Stopped' -and $service.StartMode -eq 'Disabled') { break }
    if ($service.State -notin @('Stop Pending', 'Stopped')) {
        throw ('Неожиданное состояние Windows Search: ' + $service.State)
    }
    Start-Sleep -Milliseconds 500
} while ((Get-Date) -lt $deadline)
if ($service.State -ne 'Stopped' -or $service.StartMode -ne 'Disabled') {
    throw ('Windows Search не перешла в состояние Stopped/Disabled. State=' + $service.State + '; StartMode=' + $service.StartMode)
}
");

    public Task SetTtlAsync(int value)
    {
        if (value is < 1 or > 255)
            throw new ArgumentOutOfRangeException(nameof(value), "TTL должен быть в диапазоне от 1 до 255.");

        var script = @"$v = " + value + @"
$targets = @(
    @{ Path = 'HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters'; Name = 'DefaultTTL' },
    @{ Path = 'HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters'; Name = 'DefaultHopLimit' }
)
$backup = foreach ($target in $targets) {
    $present = $false
    $kind = $null
    $previous = $null
    if (Test-Path -LiteralPath $target.Path -ErrorAction Stop) {
        $key = Get-Item -LiteralPath $target.Path -ErrorAction Stop
        if ($key.GetValueNames() -contains $target.Name) {
            $present = $true
            $kind = $key.GetValueKind($target.Name).ToString()
            $previous = $key.GetValue($target.Name)
        }
    }
    [pscustomobject]@{ Path = $target.Path; Name = $target.Name; Present = $present; Kind = $kind; Value = $previous }
}
try {
    foreach ($target in $targets) { New-Item -Path $target.Path -Force -ErrorAction Stop | Out-Null }
    New-ItemProperty -Path $targets[0].Path -Name $targets[0].Name -PropertyType DWord -Value $v -Force -ErrorAction Stop | Out-Null
    New-ItemProperty -Path $targets[1].Path -Name $targets[1].Name -PropertyType DWord -Value $v -Force -ErrorAction Stop | Out-Null
    foreach ($target in $targets) {
        $key = Get-Item -LiteralPath $target.Path -ErrorAction Stop
        if ($key.GetValueKind($target.Name).ToString() -ne 'DWord' -or $key.GetValue($target.Name) -ne $v) {
            throw ('Windows не подтвердила значение ' + $target.Name)
        }
    }
}
catch {
    $applyError = $_.Exception.Message
    try {
        foreach ($entry in $backup) {
            if ($entry.Present) {
                New-Item -Path $entry.Path -Force -ErrorAction Stop | Out-Null
                New-ItemProperty -Path $entry.Path -Name $entry.Name -PropertyType $entry.Kind -Value $entry.Value -Force -ErrorAction Stop | Out-Null
            } elseif (Test-Path -LiteralPath $entry.Path -ErrorAction Stop) {
                $key = Get-Item -LiteralPath $entry.Path -ErrorAction Stop
                if ($key.GetValueNames() -contains $entry.Name) {
                    Remove-ItemProperty -LiteralPath $entry.Path -Name $entry.Name -ErrorAction Stop
                }
            }
        }
        foreach ($entry in $backup) {
            $presentNow = $false
            if (Test-Path -LiteralPath $entry.Path -ErrorAction Stop) {
                $key = Get-Item -LiteralPath $entry.Path -ErrorAction Stop
                $presentNow = $key.GetValueNames() -contains $entry.Name
            }
            if ($entry.Present) {
                if (-not $presentNow) {
                    throw ('Не удалось восстановить исходное значение ' + $entry.Name)
                }
                $key = Get-Item -LiteralPath $entry.Path -ErrorAction Stop
                if ($key.GetValueKind($entry.Name).ToString() -ne $entry.Kind -or
                    $key.GetValue($entry.Name) -ne $entry.Value) {
                    throw ('Не удалось восстановить исходное значение ' + $entry.Name)
                }
            } elseif ($presentNow) {
                throw ('Не удалось удалить временно добавленное значение ' + $entry.Name)
            }
        }
    } catch {
        throw ('TTL не применён: ' + $applyError + '. Ошибка отката: ' + $_.Exception.Message)
    }
    throw ('TTL не применён; исходные значения IPv4/IPv6 восстановлены. Причина: ' + $applyError)
}
";
        return RunElevatedPowerShellAsync(script);
    }

    public Task RestoreDefaultTtlAsync() => RunElevatedPowerShellAsync(@"
$targets = @(
    @{ Path = 'HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters'; Name = 'DefaultTTL' },
    @{ Path = 'HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters'; Name = 'DefaultHopLimit' }
)
$backup = foreach ($target in $targets) {
    $present = $false
    $kind = $null
    $previous = $null
    if (Test-Path -LiteralPath $target.Path -ErrorAction Stop) {
        $key = Get-Item -LiteralPath $target.Path -ErrorAction Stop
        if ($key.GetValueNames() -contains $target.Name) {
            $present = $true
            $kind = $key.GetValueKind($target.Name).ToString()
            $previous = $key.GetValue($target.Name)
        }
    }
    [pscustomobject]@{ Path = $target.Path; Name = $target.Name; Present = $present; Kind = $kind; Value = $previous }
}
try {
    foreach ($target in $targets) {
        if (Test-Path -LiteralPath $target.Path -ErrorAction Stop) {
            $key = Get-Item -LiteralPath $target.Path -ErrorAction Stop
            if ($key.GetValueNames() -contains $target.Name) {
                Remove-ItemProperty -LiteralPath $target.Path -Name $target.Name -ErrorAction Stop
            }
        }
    }
    foreach ($target in $targets) {
        if (Test-Path -LiteralPath $target.Path -ErrorAction Stop) {
            $key = Get-Item -LiteralPath $target.Path -ErrorAction Stop
            if ($key.GetValueNames() -contains $target.Name) {
                throw ('Не удалось удалить значение ' + $target.Name)
            }
        }
    }
}
catch {
    $applyError = $_.Exception.Message
    try {
        foreach ($entry in $backup) {
            if ($entry.Present) {
                New-Item -Path $entry.Path -Force -ErrorAction Stop | Out-Null
                New-ItemProperty -Path $entry.Path -Name $entry.Name -PropertyType $entry.Kind -Value $entry.Value -Force -ErrorAction Stop | Out-Null
            }
        }
        foreach ($entry in $backup) {
            if ($entry.Present) {
                $key = Get-Item -LiteralPath $entry.Path -ErrorAction Stop
                if ($key.GetValueNames() -notcontains $entry.Name) {
                    throw ('Не удалось восстановить исходное значение ' + $entry.Name)
                }
                if ($key.GetValueKind($entry.Name).ToString() -ne $entry.Kind -or
                    $key.GetValue($entry.Name) -ne $entry.Value) {
                    throw ('Не удалось восстановить исходное значение ' + $entry.Name)
                }
            }
        }
    } catch {
        throw ('Не удалось восстановить стандартные TTL: ' + $applyError + '. Ошибка отката: ' + $_.Exception.Message)
    }
    throw ('Не удалось восстановить стандартные TTL; исходные значения возвращены. Причина: ' + $applyError)
}
");
    public async Task<MemoryIntegrityState> GetMemoryIntegrityStateAsync()
    {
        const string script = @"
$path = 'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity'
$registryValue = $null
if (Test-Path -LiteralPath $path -ErrorAction Stop) {
    $registryKey = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($registryKey.GetValueNames() -contains 'Enabled') {
        $registryValue = $registryKey.GetValue('Enabled')
    }
}
$deviceGuard = Get-CimInstance -Namespace 'root\Microsoft\Windows\DeviceGuard' -ClassName Win32_DeviceGuard -ErrorAction Stop
if ($null -eq $deviceGuard) { throw 'Windows не вернула состояние целостности памяти.' }
if ($null -ne $registryValue -and ($registryValue -isnot [int] -or $registryValue -notin @(0, 1))) {
    throw 'Windows вернула некорректное значение целостности памяти.'
}
if ($null -ne $registryValue) {
    $configured = $registryValue -eq 1
} else {
    $configured = @($deviceGuard.SecurityServicesConfigured) -contains 2
}
$running = @($deviceGuard.SecurityServicesRunning) -contains 2
[pscustomobject]@{ Configured = $configured; Running = $running } | ConvertTo-Json -Compress
";
        var json = (await RunPowerShellAsync(script)).Trim();
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (!root.TryGetProperty("Configured", out var configured) ||
            configured.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidOperationException("Windows не вернула достоверное состояние конфигурации целостности памяти.");

        var runningState = root.TryGetProperty("Running", out var running)
            && running.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? running.GetBoolean()
                : (bool?)null;
        return new MemoryIntegrityState(configured.GetBoolean(), runningState);
    }

    public Task SetMemoryIntegrityEnabledAsync(bool enabled)
    {
        const string path = "HKLM:\\SYSTEM\\CurrentControlSet\\Control\\DeviceGuard\\Scenarios\\HypervisorEnforcedCodeIntegrity";
        var value = enabled ? 1 : 0;
        var script = $"New-Item -Path '{path}' -Force | Out-Null; New-ItemProperty -Path '{path}' -Name Enabled -PropertyType DWord -Value {value} -Force | Out-Null";
        return RunElevatedPowerShellAsync(script);
    }

    public async Task<bool> GetAutomaticDeviceEncryptionPreventedAsync()
    {
        const string script = @"
$path = 'HKLM:\SYSTEM\CurrentControlSet\Control\BitLocker'
$value = $null
if (Test-Path -LiteralPath $path -ErrorAction Stop) {
    $key = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($key.GetValueNames() -contains 'PreventDeviceEncryption') {
        $value = $key.GetValue('PreventDeviceEncryption')
    }
}
if ($null -eq $value) { 'False' }
elseif ($value -is [int] -and $value -in @(0, 1)) { $value -eq 1 }
else { throw 'Windows вернула некорректное значение политики автошифрования.' }
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "автошифрование устройства");
    }

    public Task SetAutomaticDeviceEncryptionPreventedAsync(bool prevented)
    {
        const string path = "HKLM:\\SYSTEM\\CurrentControlSet\\Control\\BitLocker";
        var script = prevented
            ? $"New-Item -Path '{path}' -Force | Out-Null; New-ItemProperty -Path '{path}' -Name PreventDeviceEncryption -PropertyType DWord -Value 1 -Force | Out-Null"
            : $"if (Test-Path -LiteralPath '{path}' -ErrorAction Stop) {{ $key = Get-Item -LiteralPath '{path}' -ErrorAction Stop; if ($key.GetValueNames() -contains 'PreventDeviceEncryption') {{ Remove-ItemProperty -LiteralPath '{path}' -Name PreventDeviceEncryption -ErrorAction Stop }} }}";
        return RunElevatedPowerShellAsync(script);
    }

    public async Task<bool> GetUacEnabledAsync()
    {
        const string script = @"
$key = Get-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System' -ErrorAction Stop
$value = $key.EnableLUA
if ($null -eq $value) { 'True' }
elseif ($value -is [int] -and $value -in @(0, 1)) { $value -eq 1 }
else { throw 'Windows вернула некорректное значение EnableLUA.' }
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "состояние UAC");
    }

    public Task SetUacEnabledAsync(bool enabled)
    {
        var value = enabled ? 1 : 0;
        const string path = @"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
        return RunElevatedPowerShellAsync($"New-ItemProperty -Path '{path}' -Name EnableLUA -PropertyType DWord -Value {value} -Force | Out-Null");
    }

    public async Task<bool> GetSmartScreenEnabledAsync()
    {
        const string script = @"
$policyPath = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\System'
$policyKey = if (Test-Path -LiteralPath $policyPath -ErrorAction Stop) {
    Get-Item -LiteralPath $policyPath -ErrorAction Stop
} else { $null }
$policy = if ($null -ne $policyKey -and $policyKey.GetValueNames() -contains 'EnableSmartScreen') {
    $policyKey.GetValue('EnableSmartScreen')
} else { $null }
if ($null -ne $policy) {
    if ($policy -isnot [int] -or $policy -notin @(0, 1)) {
        throw 'Windows вернула некорректное значение политики SmartScreen.'
    }
    $policy -eq 1
    return
}
$explorerKey = Get-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer' -ErrorAction Stop
$explorer = [string]$explorerKey.SmartScreenEnabled
if ([string]::IsNullOrWhiteSpace($explorer)) { 'True' }
elseif ($explorer -in @('Warn', 'Block', 'RequireAdmin', 'On')) { 'True' }
elseif ($explorer -eq 'Off') { 'False' }
else { throw ('Windows вернула неизвестное состояние SmartScreen: ' + $explorer) }
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "параметр Windows");
    }

    public Task SetSmartScreenEnabledAsync(bool enabled)
    {
        const string policyPath = "HKLM:\\SOFTWARE\\Policies\\Microsoft\\Windows\\System";
        const string explorerPath = "HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Explorer";
        var script = enabled
            ? $"New-Item -Path '{policyPath}' -Force | Out-Null; New-ItemProperty -Path '{policyPath}' -Name EnableSmartScreen -PropertyType DWord -Value 1 -Force | Out-Null; New-ItemProperty -Path '{policyPath}' -Name ShellSmartScreenLevel -PropertyType String -Value 'Warn' -Force | Out-Null; New-Item -Path '{explorerPath}' -Force | Out-Null; New-ItemProperty -Path '{explorerPath}' -Name SmartScreenEnabled -PropertyType String -Value 'Warn' -Force | Out-Null"
            : $"New-Item -Path '{policyPath}' -Force | Out-Null; New-ItemProperty -Path '{policyPath}' -Name EnableSmartScreen -PropertyType DWord -Value 0 -Force | Out-Null; New-ItemProperty -Path '{policyPath}' -Name ShellSmartScreenLevel -PropertyType String -Value 'Off' -Force | Out-Null; New-Item -Path '{explorerPath}' -Force | Out-Null; New-ItemProperty -Path '{explorerPath}' -Name SmartScreenEnabled -PropertyType String -Value 'Off' -Force | Out-Null";
        return RunElevatedPowerShellAsync(script);
    }

    public Task<string> GetSelectionColorHexAsync()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Colors", writable: false);
        var hilight = key?.GetValue("Hilight") as string;
        var hightLight = key?.GetValue("HightLight") as string;
        if (!string.IsNullOrWhiteSpace(hilight) && !string.IsNullOrWhiteSpace(hightLight) &&
            !string.Equals(hilight, hightLight, StringComparison.Ordinal))
            throw new InvalidOperationException("Параметры Hilight и HightLight содержат разные цвета; состояние выделения неоднозначно.");

        var raw = !string.IsNullOrWhiteSpace(hilight) ? hilight : hightLight;
        if (string.IsNullOrWhiteSpace(raw))
            return Task.FromResult("#3399FF");

        var parts = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3 ||
            !byte.TryParse(parts[0], out var red) ||
            !byte.TryParse(parts[1], out var green) ||
            !byte.TryParse(parts[2], out var blue))
            throw new InvalidOperationException("В реестре сохранён некорректный цвет выделения.");

        return Task.FromResult($"#{red:X2}{green:X2}{blue:X2}");
    }

    public Task SetSelectionColorHexAsync(string hexColor)
    {
        if (hexColor is null || !Regex.IsMatch(hexColor, "^#[0-9A-Fa-f]{6}$"))
            throw new ArgumentException("Цвет должен быть указан в формате #RRGGBB.", nameof(hexColor));

        var red = Convert.ToByte(hexColor.Substring(1, 2), 16);
        var green = Convert.ToByte(hexColor.Substring(3, 2), 16);
        var blue = Convert.ToByte(hexColor.Substring(5, 2), 16);

        using var key = Registry.CurrentUser.CreateSubKey(@"Control Panel\Colors", writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть настройки цветов Windows.");
        var highlight = $"{red} {green} {blue}";
        var hotTracking = hexColor.ToUpperInvariant() switch
        {
            "#3399FF" => "0 102 204",
            "#B400B4" => "110 0 110",
            _ => highlight
        };
        var names = new[] { "Hilight", "HightLight", "HotTrackingColor" };
        var previous = names.ToDictionary(
            name => name,
            name =>
            {
                var exists = key.GetValueNames().Contains(name, StringComparer.OrdinalIgnoreCase);
                return (Exists: exists,
                    Value: exists ? key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) : null,
                    Kind: exists ? key.GetValueKind(name) : RegistryValueKind.String);
            });

        try
        {
            key.SetValue("Hilight", highlight, RegistryValueKind.String);
            key.SetValue("HightLight", highlight, RegistryValueKind.String);
            key.SetValue("HotTrackingColor", hotTracking, RegistryValueKind.String);

            foreach (var name in names)
            {
                if (!string.Equals(key.GetValue(name) as string,
                    name == "HotTrackingColor" ? hotTracking : highlight, StringComparison.Ordinal))
                    throw new InvalidOperationException("Windows не подтвердила запись параметра " + name + ".");
            }
        }
        catch (Exception applyException)
        {
            try
            {
                foreach (var name in names)
                {
                    var saved = previous[name];
                    if (saved.Exists)
                        key.SetValue(name, saved.Value!, saved.Kind);
                    else
                        key.DeleteValue(name, throwOnMissingValue: false);
                }

                foreach (var name in names)
                {
                    var saved = previous[name];
                    var exists = key.GetValueNames().Contains(name, StringComparer.OrdinalIgnoreCase);
                    if (exists != saved.Exists ||
                        (exists && (key.GetValueKind(name) != saved.Kind ||
                            !Equals(key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames), saved.Value))))
                        throw new InvalidOperationException("Не подтверждено восстановление параметра " + name + ".");
                }
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Не удалось изменить цвет выделения и подтвердить восстановление исходных параметров реестра.",
                    applyException, rollbackException);
            }

            throw;
        }

        _ = SendMessageTimeout(
            new IntPtr(0xFFFF),
            0x001A,
            UIntPtr.Zero,
            "Control Panel\\Colors",
            0x0002,
            5000,
            out _);

        return Task.CompletedTask;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = false)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hWnd,
        uint message,
        UIntPtr wParam,
        string lParam,
        uint flags,
        uint timeout,
        out UIntPtr result);

    public Task<string?> GetNewObjectNameTemplateAsync()
    {
        using var key = Registry.CurrentUser.OpenSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\NamingTemplates",
            writable: false);
        return Task.FromResult(key?.GetValue("RenameNameTemplate") as string);
    }

    public Task SetNewObjectNameTemplateAsync(string? template)
    {
        const string subKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\NamingTemplates";
        if (template is null)
        {
            using var existingKey = Registry.CurrentUser.OpenSubKey(subKeyPath, writable: true);
            existingKey?.DeleteValue("RenameNameTemplate", throwOnMissingValue: false);
            return Task.CompletedTask;
        }

        if (string.IsNullOrWhiteSpace(template))
            throw new ArgumentException("Шаблон имени не может быть пустым.", nameof(template));

        if (template.IndexOfAny(['\\', '/', '?', ':', '*', '"', '>', '<', '|']) >= 0)
            throw new ArgumentException("Шаблон содержит символы, запрещённые в именах файлов и папок.", nameof(template));

        using var key = Registry.CurrentUser.CreateSubKey(subKeyPath, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть раздел шаблонов именования Проводника.");
        key.SetValue("RenameNameTemplate", template, RegistryValueKind.String);
        return Task.CompletedTask;
    }

    public Task<bool> GetClassicContextMenuEnabledAsync()
    {
        const string keyPath = @"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}\InprocServer32";
        using var key = Registry.CurrentUser.OpenSubKey(keyPath, writable: false);
        if (key is null || !key.GetValueNames().Contains(string.Empty))
            return Task.FromResult(false);

        if (key.GetValueKind(string.Empty) != RegistryValueKind.String ||
            key.GetValue(string.Empty) is not string value)
            throw new InvalidOperationException("В реестре сохранено некорректное состояние классического контекстного меню.");

        return Task.FromResult(value.Length == 0);
    }

    public Task SetClassicContextMenuEnabledAsync(bool enabled)
    {
        const string clsidPath = @"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}";
        const string inprocPath = clsidPath + @"\InprocServer32";
        if (enabled)
        {
            using var key = Registry.CurrentUser.CreateSubKey(inprocPath, writable: true)
                ?? throw new InvalidOperationException("Не удалось создать параметр классического контекстного меню.");
            key.SetValue(string.Empty, string.Empty, RegistryValueKind.String);
        }
        else
        {
            using var key = Registry.CurrentUser.OpenSubKey(inprocPath, writable: false);
            if (key is not null &&
                key.GetValueKind(string.Empty) == RegistryValueKind.String &&
                string.Equals(key.GetValue(string.Empty) as string, string.Empty, StringComparison.Ordinal))
            {
                Registry.CurrentUser.DeleteSubKeyTree(clsidPath, throwOnMissingSubKey: false);
            }
        }

        return Task.CompletedTask;
    }

    public Task<int> GetContextMenuDelayAsync()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop", writable: false);
        var raw = key?.GetValue("MenuShowDelay")?.ToString();
        if (string.IsNullOrWhiteSpace(raw))
            return Task.FromResult(400);

        if (!int.TryParse(raw, System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var delay) || delay < 0)
            throw new InvalidOperationException("В Windows сохранено некорректное значение MenuShowDelay.");

        return Task.FromResult(delay);
    }

    public Task SetContextMenuDelayAsync(bool removeDelay)
    {
        using var key = Registry.CurrentUser.CreateSubKey(@"Control Panel\Desktop", writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть настройки рабочего стола Windows.");
        key.SetValue("MenuShowDelay", removeDelay ? "50" : "400", RegistryValueKind.String);
        return Task.CompletedTask;
    }

    public Task<bool> GetTaskbarEndTaskEnabledAsync()
    {
        using var key = Registry.CurrentUser.OpenSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced\TaskbarDeveloperSettings",
            writable: false);
        var value = key?.GetValue("TaskbarEndTask");
        if (value is null)
            return Task.FromResult(false);
        if (value is not int number || number is not (0 or 1))
            throw new InvalidOperationException("В реестре сохранено некорректное состояние команды «Завершить задачу».");

        return Task.FromResult(number == 1);
    }

    public Task SetTaskbarEndTaskEnabledAsync(bool enabled)
    {
        const string subKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced\TaskbarDeveloperSettings";
        using var key = Registry.CurrentUser.CreateSubKey(subKeyPath, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть настройки панели задач Windows.");
        key.SetValue("TaskbarEndTask", enabled ? 1 : 0, RegistryValueKind.DWord);
        return Task.CompletedTask;
    }

    public Task<bool> GetLockScreenBlurDisabledAsync()
    {
        using var key = Registry.LocalMachine.OpenSubKey(
            @"SOFTWARE\Policies\Microsoft\Windows\System", writable: false);
        var value = key?.GetValue("DisableAcrylicBackgroundOnLogon");
        if (value is null)
            return Task.FromResult(false);
        if (value is not int number || number is not (0 or 1))
            throw new InvalidOperationException("В реестре сохранено некорректное состояние размытия экрана входа.");

        return Task.FromResult(number == 1);
    }

    public Task SetLockScreenBlurDisabledAsync(bool disabled)
    {
        const string keyPath = @"HKLM:\SOFTWARE\Policies\Microsoft\Windows\System";
        const string valueName = "DisableAcrylicBackgroundOnLogon";
        var script = disabled
            ? $"New-Item -Path '{keyPath}' -Force | Out-Null; New-ItemProperty -Path '{keyPath}' -Name '{valueName}' -PropertyType DWord -Value 1 -Force | Out-Null"
            : $"if (Test-Path -LiteralPath '{keyPath}' -ErrorAction Stop) {{ $key = Get-Item -LiteralPath '{keyPath}' -ErrorAction Stop; if ($key.GetValueNames() -contains '{valueName}') {{ Remove-ItemProperty -LiteralPath '{keyPath}' -Name '{valueName}' -ErrorAction Stop }} }}";
        return RunElevatedPowerShellAsync(script);
    }

    public Task<bool> GetTransparencyEnabledAsync()
    {
        using var key = Registry.CurrentUser.OpenSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", writable: false);
        var value = key?.GetValue("EnableTransparency", 1) ?? 1;
        if (value is not int number || number is not (0 or 1))
            throw new InvalidOperationException("В реестре сохранено некорректное состояние прозрачности.");

        return Task.FromResult(number == 1);
    }

    public Task SetTransparencyEnabledAsync(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть параметры визуальных эффектов Windows.");
        key.SetValue("EnableTransparency", enabled ? 1 : 0, RegistryValueKind.DWord);
        NotifyPersonalizationChanged();
        return Task.CompletedTask;
    }

    public Task<bool> GetDarkThemeEnabledAsync()
    {
        using var key = Registry.CurrentUser.OpenSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", writable: false);
        var apps = key?.GetValue("AppsUseLightTheme", 1) ?? 1;
        var system = key?.GetValue("SystemUsesLightTheme", 1) ?? 1;

        if (apps is not int appValue || system is not int systemValue ||
            appValue is not (0 or 1) || systemValue is not (0 or 1))
            throw new InvalidOperationException("Windows вернула некорректные значения параметров темы.");

        if (appValue != systemValue)
            throw new InvalidOperationException("Тема приложений и тема Windows настроены по-разному; единое состояние определить нельзя.");

        return Task.FromResult(appValue == 0);
    }

    public Task SetDarkThemeEnabledAsync(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть параметры темы Windows.");
        var value = enabled ? 0 : 1;
        key.SetValue("AppsUseLightTheme", value, RegistryValueKind.DWord);
        key.SetValue("SystemUsesLightTheme", value, RegistryValueKind.DWord);
        NotifyPersonalizationChanged();
        return Task.CompletedTask;
    }

    public Task<bool> IsSmallTaskbarSupportedAsync()
    {
        using var key = Registry.LocalMachine.OpenSubKey(
            @"SOFTWARE\Microsoft\Windows NT\CurrentVersion", writable: false);
        var buildText = key?.GetValue("CurrentBuildNumber")?.ToString();
        var ubrValue = key?.GetValue("UBR");
        if (!int.TryParse(buildText, out var build) || ubrValue is not int ubr || build < 26100)
            return Task.FromResult(false);

        return Task.FromResult(build > 26200 || (build >= 26100 && ubr >= 9278));
    }

    public Task<bool?> ReadCompactWindowTitleBarsAsync()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop\WindowMetrics", writable: false);
        var height = Convert.ToString(key?.GetValue("CaptionHeight"));
        var width = Convert.ToString(key?.GetValue("CaptionWidth"));
        if (height == "-270" && width == "-270") return Task.FromResult<bool?>(true);
        if (height == "-330" && width == "-330") return Task.FromResult<bool?>(false);
        return Task.FromResult<bool?>(null);
    }

    public Task SetCompactWindowTitleBarsAsync(bool compact)
    {
        using var key = Registry.CurrentUser.CreateSubKey(@"Control Panel\Desktop\WindowMetrics", writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть параметры размеров окон.");
        var value = compact ? "-270" : "-330";
        key.SetValue("CaptionHeight", value, RegistryValueKind.String);
        key.SetValue("CaptionWidth", value, RegistryValueKind.String);
        var actualHeight = Convert.ToString(key.GetValue("CaptionHeight"));
        var actualWidth = Convert.ToString(key.GetValue("CaptionWidth"));
        if (actualHeight != value || actualWidth != value)
            throw new InvalidOperationException("Windows не подтвердила новые размеры заголовков окон.");
        return Task.CompletedTask;
    }

    public Task<bool> GetSmallTaskbarEnabledAsync()
    {
        using var key = Registry.CurrentUser.OpenSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", writable: false);
        var value = key?.GetValue("TaskbarSize");
        if (value is null)
            return Task.FromResult(false);
        if (value is not int number || number is not (0 or 1))
            throw new InvalidOperationException("В реестре сохранено некорректное состояние размера панели задач.");

        return Task.FromResult(number == 1);
    }

    public async Task SetSmallTaskbarEnabledAsync(bool enabled)
    {
        if (!await IsSmallTaskbarSupportedAsync())
            throw new NotSupportedException("Текущая сборка Windows не поддерживает новую настройку размера панели задач.");

        using var key = Registry.CurrentUser.CreateSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть настройки панели задач.");
        key.SetValue("TaskbarSize", enabled ? 1 : 0, RegistryValueKind.DWord);
    }

    public async Task<bool> GetBootLogoDisabledAsync()
    {
        const string script = """
$output = & bcdedit.exe /enum {globalsettings} 2>&1
if ($LASTEXITCODE -ne 0) { throw ($output -join [Environment]::NewLine) }
$elements = @('bootuxdisabled', 'custom:16000067', 'bootlogo', 'nobootlogo')
$enabled = $false
foreach ($line in $output) {
    $parts = @($line.Trim() -split ' +')
    if ($parts.Count -ge 2 -and $parts[0] -in $elements) {
        if ($parts[-1] -notin @('No', 'Off', '0', 'False')) { $enabled = $true }
    }
}
if ($enabled) { 'True' } else { 'False' }
""";
        return ParseBooleanOutput(await RunElevatedPowerShellWithOutputAsync(script), "параметр загрузки Windows");
    }

    public async Task<bool> SetBootLogoDisabledAsync(bool disabled)
    {
        var script = BuildBootBcdTransactionScript(disabled,
            ("{globalsettings}", "custom:16000067",
                new[] { "bootuxdisabled", "custom:16000067", "bootlogo", "nobootlogo" }));
        var actual = await RunElevatedPowerShellWithOutputAsync(script);
        return ParseBooleanOutput(actual, "проверка параметра загрузки Windows");
    }

    private static string BuildBootBcdTransactionScript(
        bool disabled,
        params (string Id, string Primary, string[] Elements)[] targets)
    {
        var targetDefinitions = string.Join("," + Environment.NewLine, targets.Select(target =>
            $"@{{ Id = '{target.Id}'; Primary = '{target.Primary}'; Elements = @({string.Join(", ", target.Elements.Select(element => $"'{element}'"))}) }}"));

        return @"
$targets = @(
__TARGETS__
)
$before = @{}
foreach ($target in $targets) {
    $output = & bcdedit.exe /enum $target.Id 2>&1
    if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD ' + $target.Id + ': ' + ($output -join ' ')) }
    foreach ($element in $target.Elements) {
        $key = $target.Id + '|' + $element
        $line = $output | Where-Object { $_ -match ('^\s*' + [regex]::Escape($element) + '\s+(.+?)\s*
    {
        const string script = """
$globalOutput = & bcdedit.exe /enum {globalsettings} 2>&1
if ($LASTEXITCODE -ne 0) { throw ($globalOutput -join [Environment]::NewLine) }
$currentOutput = & bcdedit.exe /enum {current} 2>&1
if ($LASTEXITCODE -ne 0) { throw ($currentOutput -join [Environment]::NewLine) }
$elements = @('custom:16000069', 'nobootuxprogress', 'quietboot')
$enabled = $false
foreach ($line in @($globalOutput) + @($currentOutput)) {
    $parts = @($line.Trim() -split ' +')
    if ($parts.Count -ge 2 -and $parts[0] -in $elements) {
        if ($parts[-1] -notin @('No', 'Off', '0', 'False')) { $enabled = $true }
    }
}
if ($enabled) { 'True' } else { 'False' }
""";
        return ParseBooleanOutput(await RunElevatedPowerShellWithOutputAsync(script), "параметр загрузки Windows");
    }

    public async Task<bool> SetBootAnimationDisabledAsync(bool disabled)
    {
        var script = BuildBootBcdTransactionScript(disabled,
            ("{globalsettings}", "custom:16000069",
                new[] { "custom:16000069", "nobootuxprogress", "quietboot" }),
            ("{current}", "", new[] { "quietboot" }));
        var actual = await RunElevatedPowerShellWithOutputAsync(script);
        return ParseBooleanOutput(actual, "проверка параметра загрузки Windows");
    }

    public async Task<bool> GetVerboseStatusEnabledAsync()
    {
        const string script = @"
$path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System'
$value = $null
if (Test-Path -LiteralPath $path -ErrorAction Stop) {
    $key = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($key.GetValueNames() -contains 'VerboseStatus') { $value = $key.GetValue('VerboseStatus') }
}
if ($null -eq $value) { 'False' }
elseif ($value -is [int] -and $value -in @(0, 1)) { $value -eq 1 }
else { throw 'Некорректное значение VerboseStatus.' }
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "подробные системные сообщения");
    }

    public Task SetVerboseStatusEnabledAsync(bool enabled)
    {
        const string path = @"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
        var script = enabled
            ? $"New-Item -Path '{path}' -Force | Out-Null; New-ItemProperty -Path '{path}' -Name VerboseStatus -PropertyType DWord -Value 1 -Force | Out-Null"
            : $"if (Test-Path -LiteralPath '{path}' -ErrorAction Stop) {{ $key = Get-Item -LiteralPath '{path}' -ErrorAction Stop; if ($key.GetValueNames() -contains 'VerboseStatus') {{ Remove-ItemProperty -LiteralPath '{path}' -Name VerboseStatus -ErrorAction Stop }} }}";
        return RunElevatedPowerShellAsync(script);
    }

    private static void NotifyPersonalizationChanged()
    {
        SendMessageTimeout(new IntPtr(0xFFFF), 0x001A, UIntPtr.Zero, "ImmersiveColorSet", 0x0002, 5000, out _);
    }

    public Task<bool> GetTelemetryRestrictedAsync()
    {
        var requirements = new (string Path, string Name, int Value)[]
        {
            (@"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "AllowTelemetry", 0),
            (@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "AllowTelemetry", 0),
            (@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "MaxTelemetryAllowed", 0),
            (@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "DoNotShowFeedbackNotifications", 1),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "AITEnable", 0),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "AllowTelemetry", 0),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisableEngine", 1),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisableInventory", 1),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisablePCA", 1),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisableUAR", 1)
        };

        var allRequirementsMatch = true;
        foreach (var requirement in requirements)
        {
            using var key = Registry.LocalMachine.OpenSubKey(requirement.Path, writable: false);
            var raw = key?.GetValue(requirement.Name);
            if (raw is null)
            {
                allRequirementsMatch = false;
                continue;
            }

            if (raw is not int value)
                throw new InvalidOperationException("Windows вернула некорректное значение политики " + requirement.Name + ".");
            if (value != requirement.Value)
                allRequirementsMatch = false;
        }

        return Task.FromResult(allRequirementsMatch);
    }

    public async Task SetTelemetryRestrictedAsync(bool restricted)
    {
        var script = "$restricted = " + (restricted ? "$true" : "$false") + @"
$items = @(
    @{ Path = 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Policies\DataCollection'; Name = 'AllowTelemetry'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection'; Name = 'AllowTelemetry'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection'; Name = 'MaxTelemetryAllowed'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection'; Name = 'DoNotShowFeedbackNotifications'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'AITEnable'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'AllowTelemetry'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisableEngine'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisableInventory'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisablePCA'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisableUAR'; Value = 1 }
)
foreach ($item in $items) {
    New-Item -Path $item.Path -Force -ErrorAction Stop | Out-Null
    $value = if ($restricted) { $item.Value } else { 1 - $item.Value }
    New-ItemProperty -Path $item.Path -Name $item.Name -PropertyType DWord -Value $value -Force -ErrorAction Stop | Out-Null
}
";
        await RunElevatedPowerShellAsync(script);
        if (await GetTelemetryRestrictedAsync() != restricted)
            throw new InvalidOperationException("Windows не подтвердила изменение полного набора политик телеметрии.");
    }

    public Task<bool> GetBingSearchDisabledAsync()
    {
        using var key = Registry.CurrentUser.OpenSubKey(
            @"Software\Policies\Microsoft\Windows\Explorer",
            writable: false);
        var value = key?.GetValue("DisableSearchBoxSuggestions");
        if (value is null)
            return Task.FromResult(false);
        if (value is not int number || number is not (0 or 1))
            throw new InvalidOperationException("В реестре сохранено некорректное значение Bing Search.");

        return Task.FromResult(number == 1);
    }

    public Task<bool> GetTaskViewAndWidgetsHiddenAsync()
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
        using var key = Registry.CurrentUser.OpenSubKey(path, writable: false);
        var taskView = key?.GetValue("ShowTaskViewButton", 1) ?? 1;
        var widgets = key?.GetValue("TaskbarDa", 1) ?? 1;
        var chat = key?.GetValue("TaskbarMn", 1) ?? 1;

        if (taskView is not int taskViewValue || taskViewValue is not (0 or 1) ||
            widgets is not int widgetsValue || widgetsValue is not (0 or 1) ||
            chat is not int chatValue || chatValue is not (0 or 1))
            throw new InvalidOperationException("Windows вернула некорректное состояние кнопок панели задач.");

        return Task.FromResult(taskViewValue == 0 && widgetsValue == 0 && chatValue == 0);
    }

    public Task SetTaskViewAndWidgetsHiddenAsync(bool hidden)
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
        using var key = Registry.CurrentUser.CreateSubKey(path, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть настройки панели задач.");
        var value = hidden ? 0 : 1;
        key.SetValue("ShowTaskViewButton", value, RegistryValueKind.DWord);
        key.SetValue("TaskbarDa", value, RegistryValueKind.DWord);
        key.SetValue("TaskbarMn", value, RegistryValueKind.DWord);
        return Task.CompletedTask;
    }

    public Task<bool> GetSearchAdsDisabledAsync()
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\SearchSettings";
        using var key = Registry.CurrentUser.OpenSubKey(path, writable: false);
        var value = key?.GetValue("IsDynamicSearchBoxEnabled", 1) ?? 1;
        if (value is not int number || number is not (0 or 1))
            throw new InvalidOperationException("Windows вернула некорректное состояние рекламы в поиске.");
        return Task.FromResult(number == 0);
    }

    public Task SetSearchAdsDisabledAsync(bool disabled)
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\SearchSettings";
        using var key = Registry.CurrentUser.CreateSubKey(path, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть настройки поиска Windows.");
        key.SetValue("IsDynamicSearchBoxEnabled", disabled ? 0 : 1, RegistryValueKind.DWord);
        return Task.CompletedTask;
    }

    public Task<bool> GetClipboardHistoryEnabledAsync()
    {
        const string path = @"Software\Microsoft\Clipboard";
        using var key = Registry.CurrentUser.OpenSubKey(path, writable: false);
        var value = key?.GetValue("EnableClipboardHistory", 0) ?? 0;
        if (value is not int number || number is not (0 or 1))
            throw new InvalidOperationException("Windows вернула некорректное состояние истории буфера обмена.");
        return Task.FromResult(number == 1);
    }

    public Task SetClipboardHistoryEnabledAsync(bool enabled)
    {
        const string path = @"Software\Microsoft\Clipboard";
        using var key = Registry.CurrentUser.CreateSubKey(path, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть настройки буфера обмена.");
        key.SetValue("EnableClipboardHistory", enabled ? 1 : 0, RegistryValueKind.DWord);
        return Task.CompletedTask;
    }

    public Task SetBingSearchDisabledAsync(bool disabled)
    {
        const string keyPath = @"HKCU\Software\Policies\Microsoft\Windows\Explorer";
        var script = disabled
            ? $"& reg.exe add '{keyPath}' /v DisableSearchBoxSuggestions /t REG_DWORD /d 1 /f; if ($LASTEXITCODE -ne 0) {{ exit $LASTEXITCODE }}"
            : $"& reg.exe query '{keyPath}' /v DisableSearchBoxSuggestions *> $null; if ($LASTEXITCODE -eq 0) {{ & reg.exe delete '{keyPath}' /v DisableSearchBoxSuggestions /f; if ($LASTEXITCODE -ne 0) {{ exit $LASTEXITCODE }} }}";
        return RunPowerShellAsync(script);
    }

    public async Task<bool> GetChkdskTimeoutIs60Async()
    {
        const string script = @"
$path = 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager'
$value = $null
if (Test-Path -LiteralPath $path -ErrorAction Stop) {
    $key = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($key.GetValueNames() -contains 'AutoChkTimeOut') { $value = $key.GetValue('AutoChkTimeOut') }
}
if ($null -eq $value) { 'False' }
elseif ($value -is [int] -and $value -ge 0 -and $value -le 600) { $value -eq 60 }
else { throw 'Некорректное значение AutoChkTimeOut.' }
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "таймаут CHKDSK");
    }

    public Task SetChkdskTimeoutIs60Async(bool enabled)
    {
        const string path = "HKLM:\\SYSTEM\\CurrentControlSet\\Control\\Session Manager";
        var script = enabled
            ? $"New-Item -Path '{path}' -Force | Out-Null; New-ItemProperty -Path '{path}' -Name AutoChkTimeOut -PropertyType DWord -Value 60 -Force | Out-Null"
            : $"if (Test-Path -LiteralPath '{path}' -ErrorAction Stop) {{ $key = Get-Item -LiteralPath '{path}' -ErrorAction Stop; if ($key.GetValueNames() -contains 'AutoChkTimeOut') {{ Remove-ItemProperty -LiteralPath '{path}' -Name AutoChkTimeOut -ErrorAction Stop }} }}";
        return RunElevatedPowerShellAsync(script);
    }

    public async Task<bool> GetStickyKeysEnabledAsync()
    {
        const string script = @"
$path = 'HKCU:\Control Panel\Accessibility\StickyKeys'
$flags = $null
if (Test-Path -LiteralPath $path -ErrorAction Stop) {
    $key = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($key.GetValueNames() -contains 'Flags') { $flags = $key.GetValue('Flags') }
}
if ($null -eq $flags) { 'False' }
elseif ($flags -is [string]) {
    $parsedFlags = 0
    if (-not [int]::TryParse($flags, [ref]$parsedFlags) -or $parsedFlags -lt 0 -or $parsedFlags -gt 65535) {
        throw 'Некорректное значение Flags для залипания клавиш.'
    }
    ($parsedFlags -band 1) -eq 1
} else { throw 'Некорректный тип Flags для залипания клавиш.' }
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "залипание клавиш");
    }

    public Task SetStickyKeysEnabledAsync(bool enabled)
    {
        var flags = enabled ? "511" : "506";
        var script = $"New-Item -Path 'HKCU:\\Control Panel\\Accessibility\\StickyKeys' -Force | Out-Null; New-ItemProperty -Path 'HKCU:\\Control Panel\\Accessibility\\StickyKeys' -Name Flags -PropertyType String -Value '{flags}' -Force | Out-Null";
        return RunPowerShellAsync(script);
    }

    public async Task<bool> GetHibernationEnabledAsync()
    {
        const string script = @"
$path = 'HKLM:\SYSTEM\CurrentControlSet\Control\Power'
$value = $null
if (Test-Path -LiteralPath $path -ErrorAction Stop) {
    $key = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($key.GetValueNames() -contains 'HibernateEnabled') { $value = $key.GetValue('HibernateEnabled') }
}
if ($null -eq $value) { 'False' }
elseif ($value -is [int] -and $value -in @(0, 1)) { $value -eq 1 }
else { throw 'Windows вернула некорректное значение HibernateEnabled.' }
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "гибернация");
    }

    public Task SetHibernationEnabledAsync(bool enabled) =>
        RunElevatedPowerShellAsync(enabled ? "powercfg.exe /hibernate on" : "powercfg.exe /hibernate off");

    public async Task RestartExplorerAsync()
    {
        var currentSession = Process.GetCurrentProcess().SessionId;

        static bool HasExplorerInSession(int sessionId)
        {
            var found = false;
            foreach (var process in Process.GetProcessesByName("explorer"))
            {
                try
                {
                    if (!process.HasExited && process.SessionId == sessionId)
                        found = true;
                }
                catch
                {
                }
                finally
                {
                    process.Dispose();
                }
            }
            return found;
        }

        var processes = Process.GetProcessesByName("explorer");
        foreach (var process in processes)
        {
            var shouldStop = false;
            try
            {
                shouldStop = !process.HasExited && process.SessionId == currentSession;
            }
            catch
            {
                shouldStop = false;
            }
            try
            {
                if (!shouldStop)
                    continue;
                process.Kill();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException("Не удалось корректно завершить Проводник. Перезапуск отменён: " + exception.Message, exception);
            }
            finally
            {
                process.Dispose();
            }
        }

        await Task.Delay(1500);
        if (!HasExplorerInSession(currentSession))
        {
            var explorerPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            if (!File.Exists(explorerPath))
                throw new FileNotFoundException("Не найден файл explorer.exe.", explorerPath);
            Process.Start(new ProcessStartInfo(explorerPath) { UseShellExecute = true });
        }

        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (HasExplorerInSession(currentSession))
                return;
            await Task.Delay(500);
        }
        throw new InvalidOperationException("Проводник не запустился после перезапуска. Запустите explorer.exe вручную.");
    }

    public Task RunSfcAsync() => RunElevatedPowerShellAsync("sfc.exe /scannow");

    public Task RunDismRestoreHealthAsync() => RunElevatedPowerShellAsync(
        "dism.exe /Online /Cleanup-Image /RestoreHealth");

    public async Task CleanupUserTempAsync()
    {
        const string script = @"
$tempPath = [System.IO.Path]::GetTempPath()
if (-not (Test-Path -LiteralPath $tempPath -PathType Container -ErrorAction Stop)) {
    throw 'Папка TEMP недоступна.'
}

$failures = [System.Collections.Generic.List[string]]::new()
$items = Get-ChildItem -LiteralPath $tempPath -Force -ErrorAction Stop
foreach ($item in $items) {
    try {
        Remove-Item -LiteralPath $item.FullName -Recurse -Force -ErrorAction Stop
    }
    catch {
        $failures.Add(('{0}: {1}' -f $item.Name, $_.Exception.Message))
    }
}

if ($failures.Count -gt 0) {
    $details = ($failures | Select-Object -First 5) -join '; '
    throw ('Не удалось удалить {0} объект(ов) TEMP. {1}' -f $failures.Count, $details)
}
";
        await RunPowerShellAsync(script);
    }


    private static string PipCacheDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "pip", "Cache");

    private static string ThumbnailCacheDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Windows", "Explorer");

    private static bool DirectoryExistsStrict(string directory)
    {
        try
        {
            var attributes = File.GetAttributes(directory);
            if ((attributes & FileAttributes.Directory) == 0)
                throw new IOException("Ожидался каталог: " + directory);
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static Task<long> GetDirectorySizeAsync(string directory, string searchPattern = "*") => Task.Run(() =>
    {
        if (!DirectoryExistsStrict(directory))
            return 0L;

        long total = 0;
        foreach (var file in Directory.EnumerateFiles(directory, searchPattern, SearchOption.AllDirectories))
            total = checked(total + new FileInfo(file).Length);
        return total;
    });

    public Task<long> GetPipCacheSizeAsync() => GetDirectorySizeAsync(PipCacheDirectory);

    public Task<long> GetThumbnailCacheSizeAsync() => GetDirectorySizeAsync(ThumbnailCacheDirectory, "thumbcache*.db");

    private static Task CleanDirectoryContentsAsync(string directory, string searchPattern = "*") => Task.Run(() =>
    {
        if (!DirectoryExistsStrict(directory))
            return;

        var failures = new List<string>();
        var files = Directory.EnumerateFiles(directory, searchPattern, SearchOption.AllDirectories).ToArray();
        foreach (var file in files)
        {
            try { File.Delete(file); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failures.Add(Path.GetFileName(file) + ": " + exception.Message);
            }
        }

        if (searchPattern == "*")
        {
            var subdirectories = Directory.EnumerateDirectories(directory, "*", SearchOption.AllDirectories)
                .OrderByDescending(path => path.Length).ToArray();
            foreach (var subdirectory in subdirectories)
            {
                try { Directory.Delete(subdirectory, false); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    failures.Add(Path.GetFileName(subdirectory) + ": " + exception.Message);
                }
            }
        }

        if (failures.Count > 0)
            throw new IOException("Не удалось удалить часть файлов кэша: " + string.Join("; ", failures.Take(5)));
    });

    public Task CleanPipCacheAsync() => CleanDirectoryContentsAsync(PipCacheDirectory);

    public Task CleanThumbnailCacheAsync() => CleanDirectoryContentsAsync(ThumbnailCacheDirectory, "thumbcache*.db");

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? rootPath, uint flags);

    public Task EmptyRecycleBinAsync() => Task.Run(() =>
    {
        const uint noConfirmation = 0x00000001;
        const uint noProgressUi = 0x00000002;
        const uint noSound = 0x00000004;
        var result = SHEmptyRecycleBin(IntPtr.Zero, null, noConfirmation | noProgressUi | noSound);
        if (result < 0)
            Marshal.ThrowExceptionForHR(result);
    });

    public async Task<string> CreateBatteryReportAsync()
    {
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (string.IsNullOrWhiteSpace(documents))
            throw new DirectoryNotFoundException("Не удалось определить папку «Документы».");

        var reportDirectory = Path.Combine(documents, "Assistant Reports");
        Directory.CreateDirectory(reportDirectory);
        var reportPath = Path.Combine(reportDirectory, "battery-report-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".html");
        var startInfo = new ProcessStartInfo
        {
            FileName = "powercfg.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("/batteryreport");
        startInfo.ArgumentList.Add("/output");
        startInfo.ArgumentList.Add(reportPath);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Не удалось запустить powercfg.exe.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        if (process.ExitCode != 0 || !File.Exists(reportPath) || new FileInfo(reportPath).Length == 0)
            throw new InvalidOperationException("powercfg не сформировал отчёт. " + (stderr + " " + stdout).Trim());
        return reportPath;
    }

    public Task<long> GetUserTempSizeAsync() => Task.Run(() =>
    {
        var tempPath = Path.GetTempPath();
        if (!Directory.Exists(tempPath))
            throw new DirectoryNotFoundException("Папка TEMP не найдена или недоступна.");

        long totalBytes = 0;
        var pending = new Stack<string>();
        pending.Push(tempPath);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            foreach (var file in Directory.EnumerateFiles(directory))
                totalBytes = checked(totalBytes + new FileInfo(file).Length);

            foreach (var child in Directory.EnumerateDirectories(directory))
                pending.Push(child);
        }

        return totalBytes;
    });


    private static async Task<string> RunPowerCfgAsync(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo { FileName = "powercfg.exe", UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Не удалось запустить powercfg.exe.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await outputTask;
        var error = await errorTask;
        if (process.ExitCode != 0) throw new InvalidOperationException(string.Join(" ", new[] { error, output }.Where(value => !string.IsNullOrWhiteSpace(value))).Trim());
        return output.Trim();
    }

    private static Guid ParsePowerCfgGuid(string output, string description)
    {
        var match = Regex.Match(output, @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
        return match.Success && Guid.TryParse(match.Value, out var value) ? value : throw new InvalidOperationException("Не удалось определить GUID: " + description + ".");
    }

    private static Guid? FindUltimatePerformanceGuid(string output)
    {
        foreach (var line in output.Split(new[] { "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.Contains("Ultimate Performance", StringComparison.OrdinalIgnoreCase) && !line.Contains("Максимальная производительность", StringComparison.OrdinalIgnoreCase)) continue;
            var match = Regex.Match(line, @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
            if (match.Success && Guid.TryParse(match.Value, out var value)) return value;
        }
        return null;
    }

    public async Task<UltimatePerformancePlanState> ReadUltimatePerformancePlanStateAsync()
    {
        var active = ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "активная схема");
        var target = FindUltimatePerformanceGuid(await RunPowerCfgAsync("/list"));
        return new UltimatePerformancePlanState(target.HasValue && active == target.Value, File.Exists(UltimatePerformanceBackupPath));
    }

    public async Task EnableUltimatePerformancePlanAsync()
    {
        if (File.Exists(UltimatePerformanceBackupPath)) throw new InvalidOperationException("Сначала восстановите предыдущую схему питания.");
        var previous = ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "активная схема");
        var target = FindUltimatePerformanceGuid(await RunPowerCfgAsync("/list"));
        if (!target.HasValue) target = ParsePowerCfgGuid(await RunPowerCfgAsync("/duplicatescheme", "e9a42b02-d5df-448d-aa00-03f14749eb61"), "созданная схема");
        if (target.Value == previous) return;
        Directory.CreateDirectory(Path.GetDirectoryName(UltimatePerformanceBackupPath)!);
        await File.WriteAllTextAsync(UltimatePerformanceBackupPath, previous.ToString("D"));
        try
        {
            await RunPowerCfgAsync("/setactive", target.Value.ToString("D"));
            if (ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "активная схема") != target.Value)
                throw new InvalidOperationException("Windows не подтвердила включение схемы максимальной производительности.");
        }
        catch (Exception applyException)
        {
            try
            {
                await RunPowerCfgAsync("/setactive", previous.ToString("D"));
                if (ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "восстановленная схема") != previous)
                    throw new InvalidOperationException("Исходная схема не восстановлена.");
                File.Delete(UltimatePerformanceBackupPath);
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException("Не удалось включить схему и подтвердить возврат предыдущей. Резервная копия сохранена.", applyException, rollbackException);
            }
            throw;
        }
    }

    public async Task RestorePreviousPowerPlanAsync()
    {
        if (!File.Exists(UltimatePerformanceBackupPath)) throw new InvalidOperationException("Резервная копия предыдущей схемы не найдена.");
        var value = (await File.ReadAllTextAsync(UltimatePerformanceBackupPath)).Trim();
        if (!Guid.TryParse(value, out var previous)) throw new InvalidOperationException("Резервная копия схемы повреждена.");
        await RunPowerCfgAsync("/setactive", previous.ToString("D"));
        if (ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "восстановленная схема") != previous)
            throw new InvalidOperationException("Windows не подтвердила восстановление предыдущей схемы.");
        File.Delete(UltimatePerformanceBackupPath);
    }

    public async Task<AdvancedBootOptionsState> ReadAdvancedBootOptionsStateAsync()
    {
        const string script = @"
$output = & bcdedit.exe /enum '{globalsettings}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($output -join ' ')) }
$match = [regex]::Match(($output -join [Environment]::NewLine), '(?im)^\s*advancedoptions\s+(Yes|No|true|false)\s*$')
if (-not $match.Success) { 'Absent' } else { $match.Groups[1].Value }
";
        var value = (await RunPowerShellAsync(script)).Trim();
        bool? enabled = value.Equals("Yes", StringComparison.OrdinalIgnoreCase) || value.Equals("true", StringComparison.OrdinalIgnoreCase) ? true :
            value.Equals("No", StringComparison.OrdinalIgnoreCase) || value.Equals("false", StringComparison.OrdinalIgnoreCase) ? false :
            value.Equals("Absent", StringComparison.OrdinalIgnoreCase) ? null :
            throw new InvalidOperationException("Не удалось распознать advancedoptions.");
        return new AdvancedBootOptionsState(enabled, File.Exists(AdvancedBootOptionsBackupPath));
    }

    private async Task ApplyAdvancedBootValueAsync(string value)
    {
        if (value is not ("Absent" or "Yes" or "No" or "true" or "false")) throw new InvalidOperationException("Недопустимое значение advancedoptions.");
        var script = value == "Absent"
            ? @"
$output = & bcdedit.exe /enum '{globalsettings}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($output -join ' ')) }
$match = [regex]::Match(($output -join [Environment]::NewLine), '(?im)^\s*advancedoptions\s+(Yes|No|true|false)\s*$')
if ($match.Success) {
    & bcdedit.exe /deletevalue '{globalsettings}' advancedoptions 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось удалить advancedoptions.' }
}
"
            : "$value = '" + value + @"'
& bcdedit.exe /set '{globalsettings}' advancedoptions $value 2>&1 | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'BCDEdit не смог изменить advancedoptions.' }
";
        await RunElevatedPowerShellAsync(script);
        var actual = await ReadAdvancedBootOptionsStateAsync();
        var expected = value == "Absent" ? (bool?)null : value == "Yes" || value == "true";
        if (actual.Enabled != expected) throw new InvalidOperationException("Windows не подтвердила advancedoptions.");
    }

    public async Task SetAdvancedBootOptionsAsync(bool enabled)
    {
        var previous = await ReadAdvancedBootOptionsStateAsync();
        var hadBackup = File.Exists(AdvancedBootOptionsBackupPath);
        if (!hadBackup)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(AdvancedBootOptionsBackupPath)!);
            await File.WriteAllTextAsync(AdvancedBootOptionsBackupPath, previous.Enabled switch { true => "Yes", false => "No", null => "Absent" });
        }
        try { await ApplyAdvancedBootValueAsync(enabled ? "Yes" : "No"); }
        catch (OperationCanceledException)
        {
            if (!hadBackup && File.Exists(AdvancedBootOptionsBackupPath))
                File.Delete(AdvancedBootOptionsBackupPath);
            throw;
        }
        catch (Exception applyException)
        {
            try
            {
                var rollbackValue = previous.Enabled switch { true => "Yes", false => "No", null => "Absent" };
                await ApplyAdvancedBootValueAsync(rollbackValue);
                if (!hadBackup && File.Exists(AdvancedBootOptionsBackupPath))
                    File.Delete(AdvancedBootOptionsBackupPath);
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException("Не удалось изменить advancedoptions и подтвердить возврат состояния до операции. Резервная копия сохранена.", applyException, rollbackException);
            }
            throw;
        }
    }

    public async Task RestoreAdvancedBootOptionsAsync()
    {
        if (!File.Exists(AdvancedBootOptionsBackupPath)) throw new InvalidOperationException("Резервная копия advancedoptions не найдена.");
        var saved = (await File.ReadAllTextAsync(AdvancedBootOptionsBackupPath)).Trim();
        await ApplyAdvancedBootValueAsync(saved);
        File.Delete(AdvancedBootOptionsBackupPath);
    }

    public async Task<WindowsPerformanceSnapshot> ReadPerformanceSnapshotAsync()
    {
        const string script = @"
function Read-Index($subgroup, $setting) {
  $query = & powercfg.exe /query SCHEME_CURRENT $subgroup $setting 2>&1
  if ($LASTEXITCODE -ne 0) { throw ('powercfg /query failed: ' + ($query -join ' ')) }
  $text = $query -join ' '
  $indexes = [regex]::Matches($text, '0x([0-9a-fA-F]+)')
  if ($indexes.Count -lt 2) {
    throw ('Could not parse AC/DC indexes from powercfg output: ' + $text)
  }
  $ac = $indexes[$indexes.Count - 2].Groups[1].Value
  $dc = $indexes[$indexes.Count - 1].Groups[1].Value
  return @([Convert]::ToInt64($ac, 16), [Convert]::ToInt64($dc, 16))
}
$processor = Read-Index '54533251-82be-4824-96c1-47b60b740d00' 'bc5038f7-23e0-4960-96da-33abaf5935ec'
$sleep = Read-Index '238c9fa8-0aad-41ed-83f4-97be242c8f20' '29f6c1db-86da-48c5-9fdb-f2b67b1f44da'
$display = Read-Index '7516b95f-f776-4464-8c53-06167f40cc99' '3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e'
'{0}|{1}|{2}|{3}|{4}|{5}' -f $processor[0],$processor[1],$sleep[0],$sleep[1],$display[0],$display[1]
";
        var output = (await RunPowerShellAsync(script)).Trim();
        var values = output.Split('|');
        if (values.Length != 6 || values.Any(value => !int.TryParse(value, out _)))
            throw new InvalidOperationException("Не удалось прочитать все параметры активной схемы электропитания.");

        var numbers = values.Select(value => int.Parse(value, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        if (numbers[0] is < 1 or > 100 || numbers[1] is < 1 or > 100 ||
            numbers.Skip(2).Any(value => value < 0))
            throw new InvalidOperationException("Windows вернула некорректные значения схемы электропитания.");

        return new WindowsPerformanceSnapshot(numbers[0], numbers[1], numbers[2], numbers[3],
            numbers[4], numbers[5], File.Exists(PowerTimerBackupPath));
    }

    public async Task SetProcessorLimitAsync(int percent)
    {
        if (percent is < 10 or > 100)
            throw new ArgumentOutOfRangeException(nameof(percent), "Процент должен быть от 10 до 100.");

        var before = await ReadPerformanceSnapshotAsync();
        try
        {
            await SetProcessorLimitValuesAsync(percent, percent);
            var actual = await ReadPerformanceSnapshotAsync();
            if (actual.ProcessorAcPercent != percent || actual.ProcessorDcPercent != percent)
                throw new InvalidOperationException("Windows не подтвердила новое ограничение процессора для обоих режимов питания.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception applyException)
        {
            try
            {
                await SetProcessorLimitValuesAsync(before.ProcessorAcPercent, before.ProcessorDcPercent);
                var restored = await ReadPerformanceSnapshotAsync();
                if (restored.ProcessorAcPercent != before.ProcessorAcPercent ||
                    restored.ProcessorDcPercent != before.ProcessorDcPercent)
                    throw new InvalidOperationException("Windows не подтвердила восстановление исходных ограничений процессора.");
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Не удалось применить ограничение процессора, а автоматическое восстановление исходных значений не подтверждено.",
                    applyException, rollbackException);
            }

            throw;
        }
    }

    private static Task SetProcessorLimitValuesAsync(int acPercent, int dcPercent)
    {
        if (acPercent is < 1 or > 100 || dcPercent is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(acPercent), "Исходные значения процессора вне допустимого диапазона.");

        const string subgroup = "54533251-82be-4824-96c1-47b60b740d00";
        const string setting = "bc5038f7-23e0-4960-96da-33abaf5935ec";
        var ac = acPercent.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var dc = dcPercent.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return RunElevatedPowerShellAsync(
            $"powercfg.exe /setacvalueindex SCHEME_CURRENT {subgroup} {setting} {ac}; " +
            $"if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось задать ограничение процессора для сети.' }}; " +
            $"powercfg.exe /setdcvalueindex SCHEME_CURRENT {subgroup} {setting} {dc}; " +
            $"if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось задать ограничение процессора для батареи.' }}; " +
            "powercfg.exe /setactive SCHEME_CURRENT; if ($LASTEXITCODE -ne 0) { throw 'Не удалось активировать схему электропитания.' }");
    }

    public async Task DisablePowerTimersAsync()
    {
        var current = await ReadPerformanceSnapshotAsync();
        if (current.AllPowerTimersDisabled)
            return;

        var directory = Path.GetDirectoryName(PowerTimerBackupPath)!;
        Directory.CreateDirectory(directory);
        var backup = new[]
        {
            current.SleepAcSeconds, current.SleepDcSeconds,
            current.DisplayAcSeconds, current.DisplayDcSeconds
        };
        var tempPath = PowerTimerBackupPath + ".tmp";
        await File.WriteAllTextAsync(tempPath, JsonSerializer.Serialize(backup));
        File.Move(tempPath, PowerTimerBackupPath, true);

        try
        {
            await SetPowerTimersAsync(0, 0, 0, 0);
            var applied = await ReadPerformanceSnapshotAsync();
            if (!applied.AllPowerTimersDisabled)
                throw new InvalidOperationException("Windows не подтвердила отключение всех таймеров сна и дисплея.");
        }
        catch (OperationCanceledException)
        {
            try { File.Delete(PowerTimerBackupPath); } catch (IOException) { }
            throw;
        }
        catch (Exception applyException)
        {
            try
            {
                await SetPowerTimersAsync(
                    current.SleepAcSeconds, current.SleepDcSeconds,
                    current.DisplayAcSeconds, current.DisplayDcSeconds);
                var restored = await ReadPerformanceSnapshotAsync();
                if (restored.SleepAcSeconds != current.SleepAcSeconds ||
                    restored.SleepDcSeconds != current.SleepDcSeconds ||
                    restored.DisplayAcSeconds != current.DisplayAcSeconds ||
                    restored.DisplayDcSeconds != current.DisplayDcSeconds)
                    throw new InvalidOperationException("Windows не подтвердила возврат исходных таймеров.");
                File.Delete(PowerTimerBackupPath);
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Не удалось отключить таймеры, а автоматический откат не подтверждён. Файл резервной копии сохранён: " +
                    PowerTimerBackupPath, applyException, rollbackException);
            }

            throw;
        }
    }

    public async Task RestorePowerTimersAsync()
    {
        if (!File.Exists(PowerTimerBackupPath))
            throw new InvalidOperationException("Assistant не сохранял исходные таймеры. Чтобы не подменять ваши настройки значениями по умолчанию, автоматическое восстановление отменено.");

        var backup = JsonSerializer.Deserialize<int[]>(await File.ReadAllTextAsync(PowerTimerBackupPath));
        if (backup is not { Length: 4 } || backup.Any(value => value < 0))
            throw new InvalidOperationException("Файл сохранённых таймеров повреждён. Исходные значения не применены.");

        var before = await ReadPerformanceSnapshotAsync();
        try
        {
            await SetPowerTimersAsync(backup[0], backup[1], backup[2], backup[3]);
            var actual = await ReadPerformanceSnapshotAsync();
            if (actual.SleepAcSeconds != backup[0] || actual.SleepDcSeconds != backup[1] ||
                actual.DisplayAcSeconds != backup[2] || actual.DisplayDcSeconds != backup[3])
                throw new InvalidOperationException("Windows не подтвердила восстановление всех сохранённых таймеров.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception applyException)
        {
            try
            {
                await SetPowerTimersAsync(
                    before.SleepAcSeconds, before.SleepDcSeconds,
                    before.DisplayAcSeconds, before.DisplayDcSeconds);
                var restored = await ReadPerformanceSnapshotAsync();
                if (restored.SleepAcSeconds != before.SleepAcSeconds ||
                    restored.SleepDcSeconds != before.SleepDcSeconds ||
                    restored.DisplayAcSeconds != before.DisplayAcSeconds ||
                    restored.DisplayDcSeconds != before.DisplayDcSeconds)
                    throw new InvalidOperationException("Windows не подтвердила возврат параметров, существовавших до восстановления.");
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Не удалось восстановить сохранённые таймеры, а возврат предыдущего состояния также не подтверждён. Резервная копия сохранена: " +
                    PowerTimerBackupPath, applyException, rollbackException);
            }

            throw;
        }

        File.Delete(PowerTimerBackupPath);
    }

    private static Task SetPowerTimersAsync(int sleepAc, int sleepDc, int displayAc, int displayDc)
    {
        const string sleepGroup = "238c9fa8-0aad-41ed-83f4-97be242c8f20";
        const string sleepSetting = "29f6c1db-86da-48c5-9fdb-f2b67b1f44da";
        const string displayGroup = "7516b95f-f776-4464-8c53-06167f40cc99";
        const string displaySetting = "3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e";
        return RunElevatedPowerShellAsync(
            $"powercfg.exe /setacvalueindex SCHEME_CURRENT {sleepGroup} {sleepSetting} {sleepAc}; if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось изменить таймер сна для сети.' }}; " +
            $"powercfg.exe /setdcvalueindex SCHEME_CURRENT {sleepGroup} {sleepSetting} {sleepDc}; if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось изменить таймер сна для батареи.' }}; " +
            $"powercfg.exe /setacvalueindex SCHEME_CURRENT {displayGroup} {displaySetting} {displayAc}; if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось изменить таймер дисплея для сети.' }}; " +
            $"powercfg.exe /setdcvalueindex SCHEME_CURRENT {displayGroup} {displaySetting} {displayDc}; if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось изменить таймер дисплея для батареи.' }}; " +
            "powercfg.exe /setactive SCHEME_CURRENT; if ($LASTEXITCODE -ne 0) { throw 'Не удалось активировать схему электропитания.' }");
    }
    public Task InstallLocalGroupPolicyEditorAsync() => RunElevatedPowerShellAsync(@"
$gpedit = Join-Path $env:SystemRoot 'System32\gpedit.msc'
if (Test-Path -LiteralPath $gpedit -ErrorAction Stop) { return }
$packageRoot = Join-Path $env:SystemRoot 'servicing\Packages'
$extensions = @(Get-ChildItem -LiteralPath $packageRoot -Filter 'Microsoft-Windows-GroupPolicy-ClientExtensions-Package~3*.mum' -File -ErrorAction Stop)
$tools = @(Get-ChildItem -LiteralPath $packageRoot -Filter 'Microsoft-Windows-GroupPolicy-ClientTools-Package~3*.mum' -File -ErrorAction Stop)
$packages = @($extensions + $tools)
if ($packages.Count -eq 0) { throw 'В локальном хранилище Windows не найдены пакеты редактора групповой политики.' }
$restartRequired = $false
$installedPackages = @()
foreach ($item in $packages) {
    & dism.exe /Online /Add-Package ('/PackagePath:' + $item.FullName) /NoRestart
    $code = $LASTEXITCODE
    if ($code -eq 0) {
        $installedPackages += $item.Name
    } elseif ($code -eq 3010) {
        $installedPackages += $item.Name
        $restartRequired = $true
    } else {
        $partial = if ($installedPackages.Count -gt 0) {
            ' Уже установлены пакеты: ' + ($installedPackages -join ', ') + '. Система находится в частично изменённом состоянии; проверьте компоненты после перезагрузки.'
        } else { '' }
        throw ('DISM не смог установить пакет ' + $item.Name + '. Код: ' + $code + '.' + $partial)
    }
}
if (-not (Test-Path -LiteralPath $gpedit -ErrorAction Stop) -and -not $restartRequired) { throw 'DISM завершился, но gpedit.msc не появился.' }
if ($restartRequired) { exit 3010 }
");

    public Task<bool> GetDirectPlayEnabledAsync()
    {
        using var searcher = new ManagementObjectSearcher(
            "SELECT InstallState FROM Win32_OptionalFeature WHERE Name='DirectPlay'");
        using var features = searcher.Get();
        foreach (ManagementObject feature in features)
        {
            using (feature)
                return Task.FromResult(Convert.ToInt32(feature["InstallState"] ?? 0) == 1);
        }

        return Task.FromResult(false);
    }

    public Task InstallDirectPlayAsync() => RunElevatedPowerShellAsync(@"
$result = Enable-WindowsOptionalFeature -Online -FeatureName DirectPlay -All -NoRestart -ErrorAction Stop
$state = [string](Get-WindowsOptionalFeature -Online -FeatureName DirectPlay -ErrorAction Stop).State
if ($state -eq 'EnablePending') { exit 3010 }
if ($state -ne 'Enabled') { throw ('DirectPlay не включён. Состояние: ' + $state) }
");

    public Task InstallNetFx3Async() => RunElevatedPowerShellAsync(@"
$result = Enable-WindowsOptionalFeature -Online -FeatureName NetFx3 -All -NoRestart -ErrorAction Stop
$state = [string](Get-WindowsOptionalFeature -Online -FeatureName NetFx3 -ErrorAction Stop).State
if ($state -eq 'EnablePending') { exit 3010 }
if ($state -ne 'Enabled') { throw ('.NET Framework 3.5 не включён. Состояние: ' + $state) }
");

    public Task EnablePhotoViewerAsync() => RunElevatedPowerShellAsync(@"
$applicationKey = 'HKLM:\SOFTWARE\Classes\Applications\photoviewer.dll\shell\open'
$commandKey = Join-Path $applicationKey 'command'
New-Item -Path $applicationKey -Force -ErrorAction Stop | Out-Null
New-ItemProperty -LiteralPath $applicationKey -Name 'MuiVerb' -Value '@photoviewer.dll,-3043' -PropertyType String -Force -ErrorAction Stop | Out-Null
New-Item -Path $commandKey -Force -ErrorAction Stop | Out-Null
$command = '%SystemRoot%\System32\rundll32.exe ""%ProgramFiles%\Windows Photo Viewer\PhotoViewer.dll"", ImageView_Fullscreen %1'
$commandRegistryKey = Get-Item -LiteralPath $commandKey -ErrorAction Stop
$commandRegistryKey.SetValue('', $command, [Microsoft.Win32.RegistryValueKind]::ExpandString)
$actualCommand = $commandRegistryKey.GetValue('', $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
$actualKind = $commandRegistryKey.GetValueKind('')
if ($actualCommand -ne $command -or $actualKind -ne [Microsoft.Win32.RegistryValueKind]::ExpandString) {
  throw 'Не удалось зарегистрировать команду запуска Windows Photo Viewer.'
}

$base = 'HKLM:\SOFTWARE\Microsoft\Windows Photo Viewer\Capabilities\FileAssociations'
New-Item -Path $base -Force -ErrorAction Stop | Out-Null
$extensions = @('.jpg','.jpeg','.png','.bmp','.gif','.tif','.tiff')
foreach ($extension in $extensions) {
  New-ItemProperty -LiteralPath $base -Name $extension -Value 'PhotoViewer.FileAssoc.Tiff' -PropertyType String -Force -ErrorAction Stop | Out-Null
}
$missing = @()
$associationKey = Get-Item -LiteralPath $base -ErrorAction Stop
foreach ($extension in $extensions) {
  if ($associationKey.GetValueNames() -notcontains $extension) {
    $missing += $extension
    continue
  }
  $actual = $associationKey.GetValue($extension)
  if ($actual -ne 'PhotoViewer.FileAssoc.Tiff') { $missing += $extension }
}
if ($missing.Count -gt 0) { throw ('Не удалось зарегистрировать расширения: ' + ($missing -join ', ')) }
");

    public Task EnablePowerShellScriptsAsync() => RunPowerShellAsync(@"
Set-ExecutionPolicy -Scope CurrentUser -ExecutionPolicy RemoteSigned -Force
$userPolicy = Get-ExecutionPolicy -Scope CurrentUser
$effectivePolicy = Get-ExecutionPolicy
if ($userPolicy -ne 'RemoteSigned') {
    throw ('Не удалось установить ExecutionPolicy для текущего пользователя. Текущее значение: ' + $userPolicy)
}
if ($effectivePolicy -notin @('RemoteSigned', 'Unrestricted', 'Bypass')) {
    throw ('Политика PowerShell более высокого приоритета блокирует запуск неподписанных сценариев. Эффективная политика: ' + $effectivePolicy)
}
");

    public async Task DisableXboxDvrAsync()
    {
        static (bool Exists, object? Value, RegistryValueKind Kind) ReadUserValue(string subKeyPath, string valueName)
        {
            using var key = Registry.CurrentUser.OpenSubKey(subKeyPath, writable: false);
            if (key is null || !key.GetValueNames().Contains(valueName, StringComparer.OrdinalIgnoreCase))
                return (false, null, RegistryValueKind.DWord);
            return (true, key.GetValue(valueName), key.GetValueKind(valueName));
        }

        static void RestoreUserValue(string subKeyPath, string valueName, (bool Exists, object? Value, RegistryValueKind Kind) previous)
        {
            using var key = Registry.CurrentUser.CreateSubKey(subKeyPath, writable: true)
                ?? throw new InvalidOperationException("Не удалось открыть пользовательский раздел реестра для отката.");
            if (previous.Exists)
                key.SetValue(valueName, previous.Value!, previous.Kind);
            else
                key.DeleteValue(valueName, throwOnMissingValue: false);
        }

        const string gameConfigPath = @"System\GameConfigStore";
        const string gameDvrPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR";
        var previousGameDvrEnabled = ReadUserValue(gameConfigPath, "GameDVR_Enabled");
        var previousAppCaptureEnabled = ReadUserValue(gameDvrPath, "AppCaptureEnabled");

        try
        {
            // Apply per-user settings in the interactive user's hive before requesting elevation.
            await RunPowerShellAsync(@"
$gameConfig = 'HKCU:\System\GameConfigStore'
$gameDvr = 'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR'
New-Item -Path $gameConfig -Force -ErrorAction Stop | Out-Null
New-Item -Path $gameDvr -Force -ErrorAction Stop | Out-Null
New-ItemProperty -LiteralPath $gameConfig -Name 'GameDVR_Enabled' -Value 0 -PropertyType DWord -Force -ErrorAction Stop | Out-Null
New-ItemProperty -LiteralPath $gameDvr -Name 'AppCaptureEnabled' -Value 0 -PropertyType DWord -Force -ErrorAction Stop | Out-Null
$a = (Get-ItemProperty -LiteralPath $gameConfig -Name 'GameDVR_Enabled' -ErrorAction Stop).GameDVR_Enabled
$b = (Get-ItemProperty -LiteralPath $gameDvr -Name 'AppCaptureEnabled' -ErrorAction Stop).AppCaptureEnabled
if ($a -ne 0 -or $b -ne 0) { throw 'Windows не подтвердила отключение Game DVR для текущего пользователя.' }
");

            await RunElevatedPowerShellAsync(@"
$gameDvrPolicy = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\GameDVR'
$keyExisted = Test-Path -LiteralPath $gameDvrPolicy -ErrorAction Stop
$previousKey = if ($keyExisted) { Get-Item -LiteralPath $gameDvrPolicy -ErrorAction Stop } else { $null }
$hadValue = $keyExisted -and $previousKey.GetValueNames() -contains 'AllowGameDVR'
$previousValue = if ($hadValue) { $previousKey.GetValue('AllowGameDVR') } else { $null }
$previousKind = if ($hadValue) { $previousKey.GetValueKind('AllowGameDVR') } else { [Microsoft.Win32.RegistryValueKind]::DWord }
try {
    New-Item -Path $gameDvrPolicy -Force -ErrorAction Stop | Out-Null
    New-ItemProperty -LiteralPath $gameDvrPolicy -Name 'AllowGameDVR' -Value 0 -PropertyType DWord -Force -ErrorAction Stop | Out-Null
    $actual = (Get-ItemProperty -LiteralPath $gameDvrPolicy -Name 'AllowGameDVR' -ErrorAction Stop).AllowGameDVR
    if ($actual -ne 0) { throw 'Windows не подтвердила отключение Game DVR в системной политике.' }
}
catch {
    $applyError = $_.Exception.Message
    try {
        if ($hadValue) {
            $restoreKey = Get-Item -LiteralPath $gameDvrPolicy -ErrorAction Stop
            $restoreKey.SetValue('AllowGameDVR', $previousValue, $previousKind)
        } else {
            Remove-ItemProperty -LiteralPath $gameDvrPolicy -Name 'AllowGameDVR' -ErrorAction SilentlyContinue
        }
        $verifyKey = Get-Item -LiteralPath $gameDvrPolicy -ErrorAction Stop
        $valueStillExists = $verifyKey.GetValueNames() -contains 'AllowGameDVR'
        if ($hadValue) {
            if (-not $valueStillExists -or $verifyKey.GetValue('AllowGameDVR') -ne $previousValue -or $verifyKey.GetValueKind('AllowGameDVR') -ne $previousKind) {
                throw 'Исходное значение системной политики Game DVR не восстановлено.'
            }
        } elseif ($valueStillExists) {
            throw 'Временная системная политика Game DVR осталась после отката.'
        }
    }
    catch {
        throw ('Не удалось применить системную политику Game DVR: ' + $applyError + '. Не удалось вернуть исходное значение: ' + $_.Exception.Message)
    }
    throw $applyError
}
");
        }
        catch (Exception applyException)
        {
            try
            {
                RestoreUserValue(gameConfigPath, "GameDVR_Enabled", previousGameDvrEnabled);
                RestoreUserValue(gameDvrPath, "AppCaptureEnabled", previousAppCaptureEnabled);
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Отключение Game DVR завершилось ошибкой; пользовательские параметры не удалось полностью вернуть. Проверьте GameDVR_Enabled и AppCaptureEnabled в HKCU.",
                    applyException,
                    rollbackException);
            }

            throw;
        }
    }

    private static string HyperVForceDisableBackupPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "WindowsSettings", "hyperv-force-disable-backup.json");

    public bool HasHyperVForceDisableBackup() => File.Exists(HyperVForceDisableBackupPath);

    public async Task ForceDisableHyperVAsync()
    {
        if (File.Exists(HyperVForceDisableBackupPath))
            throw new InvalidOperationException("Исходное значение BCD уже сохранено. Сначала восстановите его.");

        var backupPath = HyperVForceDisableBackupPath.Replace("'", "''");
        var script = "$backupPath = '" + backupPath + @"'
if (Test-Path -LiteralPath $backupPath) { throw 'Резервная копия BCD уже существует.' }
$bcdBeforeOutput = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD до изменения: ' + ($bcdBeforeOutput -join ' ')) }
$bcdBeforeText = $bcdBeforeOutput -join [Environment]::NewLine
$bcdBeforeMatch = [regex]::Match($bcdBeforeText, '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
$bcdHadExplicitValue = $bcdBeforeMatch.Success
$bcdPreviousValue = if ($bcdHadExplicitValue) { $bcdBeforeMatch.Groups[1].Value } else { $null }
$document = [pscustomobject]@{
    BcdHadExplicitValue = $bcdHadExplicitValue
    BcdPreviousValue = $bcdPreviousValue
}
New-Item -ItemType Directory -Path (Split-Path -Parent $backupPath) -Force -ErrorAction Stop | Out-Null
ConvertTo-Json -InputObject $document -Depth 3 | Set-Content -LiteralPath $backupPath -Encoding UTF8 -ErrorAction Stop
try {
    & bcdedit.exe /set '{current}' hypervisorlaunchtype Off
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось установить hypervisorlaunchtype Off в BCD.' }

    $verifyOutput = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD после изменения: ' + ($verifyOutput -join ' ')) }
    $verifyMatch = [regex]::Match(($verifyOutput -join [Environment]::NewLine), '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
    if (-not $verifyMatch.Success -or $verifyMatch.Groups[1].Value -ne 'Off') {
        throw 'Windows не подтвердила hypervisorlaunchtype Off.'
    }
}
catch {
    $applyError = $_.Exception.Message
    try {
        if ($bcdHadExplicitValue) {
            & bcdedit.exe /set '{current}' hypervisorlaunchtype ([string]$bcdPreviousValue)
            if ($LASTEXITCODE -ne 0) { throw 'Не удалось вернуть прежнее значение hypervisorlaunchtype.' }
        }
        else {
            & bcdedit.exe /deletevalue '{current}' hypervisorlaunchtype 2>$null
            if ($LASTEXITCODE -notin @(0, 1)) { throw 'Не удалось удалить временный hypervisorlaunchtype.' }
        }

        $rollbackOutput = & bcdedit.exe /enum '{current}' 2>&1
        if ($LASTEXITCODE -ne 0) { throw 'Не удалось проверить восстановленный BCD.' }
        $rollbackMatch = [regex]::Match(($rollbackOutput -join [Environment]::NewLine), '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
        if ($bcdHadExplicitValue) {
            if (-not $rollbackMatch.Success -or $rollbackMatch.Groups[1].Value -ne [string]$bcdPreviousValue) {
                throw 'Исходное значение hypervisorlaunchtype не подтверждено.'
            }
        }
        elseif ($rollbackMatch.Success) {
            throw 'Временный hypervisorlaunchtype остался в BCD.'
        }
        Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
    }
    catch {
        throw ('Отключение запуска гипервизора не выполнено: ' + $applyError +
            '. Ошибка восстановления BCD: ' + $_.Exception.Message + '. Резервная копия сохранена.')
    }
    throw ('Отключение запуска гипервизора отменено; исходный BCD восстановлен. Причина: ' + $applyError)
}
";
        await RunElevatedPowerShellAsync(script);
        if (!File.Exists(HyperVForceDisableBackupPath))
            throw new InvalidOperationException("Резервная копия BCD не найдена после изменения.");
    }

    public async Task RestoreHyperVStartupAsync()
    {
        if (!File.Exists(HyperVForceDisableBackupPath))
        {
            await RunElevatedPowerShellAsync(@"
$output = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD перед восстановлением: ' + ($output -join ' ')) }
if ($output | Where-Object { $_ -match '^\s*hypervisorlaunchtype\s+' }) {
    & bcdedit.exe /deletevalue '{current}' hypervisorlaunchtype
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось восстановить стандартное значение hypervisorlaunchtype.' }
}
$verify = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD после восстановления: ' + ($verify -join ' ')) }
if ($verify | Where-Object { $_ -match '^\s*hypervisorlaunchtype\s+' }) {
    throw 'Параметр hypervisorlaunchtype всё ещё присутствует в BCD.'
}
");
            return;
        }

        var backupPath = HyperVForceDisableBackupPath.Replace("'", "''");
        var script = "$backupPath = '" + backupPath + @"'
$document = Get-Content -LiteralPath $backupPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop

# Backward compatibility: older Assistant versions also changed the optional feature.
if ($document.PSObject.Properties.Name -contains 'FeatureState') {
    $currentFeature = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
    if ($currentFeature -in @('EnablePending', 'DisablePending')) {
        throw 'Сначала перезагрузите Windows, чтобы завершить прежнее изменение компонента Hyper-V.'
    }
    switch ([string]$document.FeatureState) {
        'Enabled' {
            if ($currentFeature -ne 'Enabled') {
                Enable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -All -NoRestart -ErrorAction Stop | Out-Null
            }
        }
        'Disabled' {
            if ($currentFeature -eq 'DisabledWithPayloadRemoved') {
                throw 'Hyper-V payload был удалён после создания резервной копии; для точного восстановления нужен исходный источник компонентов Windows.'
            }
            if ($currentFeature -ne 'Disabled') {
                Disable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -NoRestart -ErrorAction Stop | Out-Null
            }
        }
        'DisabledWithPayloadRemoved' {
            if ($currentFeature -ne 'DisabledWithPayloadRemoved') {
                Disable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -Remove -NoRestart -ErrorAction Stop | Out-Null
            }
        }
        default { throw ('Неизвестное сохранённое состояние Hyper-V: ' + $document.FeatureState) }
    }
    $featureAfter = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
    if ($featureAfter -in @('EnablePending', 'DisablePending')) { exit 3010 }
    if ($featureAfter -ne [string]$document.FeatureState) {
        throw ('Не восстановлено прежнее состояние компонента Hyper-V: ' + $featureAfter)
    }
}

$bcdOutput = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD перед восстановлением: ' + ($bcdOutput -join ' ')) }
$bcdText = $bcdOutput -join [Environment]::NewLine
$bcdMatch = [regex]::Match($bcdText, '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
if ($document.BcdHadExplicitValue) {
    & bcdedit.exe /set '{current}' hypervisorlaunchtype ([string]$document.BcdPreviousValue)
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось восстановить прежнее значение hypervisorlaunchtype.' }
}
elseif ($bcdMatch.Success) {
    & bcdedit.exe /deletevalue '{current}' hypervisorlaunchtype
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось удалить hypervisorlaunchtype.' }
}
$verifyOutput = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD после восстановления: ' + ($verifyOutput -join ' ')) }
$verifyMatch = [regex]::Match(($verifyOutput -join [Environment]::NewLine), '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
if ($document.BcdHadExplicitValue) {
    if (-not $verifyMatch.Success -or $verifyMatch.Groups[1].Value -ne [string]$document.BcdPreviousValue) {
        throw 'Исходное значение hypervisorlaunchtype не подтверждено.'
    }
}
elseif ($verifyMatch.Success) {
    throw 'Параметр hypervisorlaunchtype остался в BCD после восстановления.'
}
Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
";
        await RunElevatedPowerShellAsync(script);
        if (File.Exists(HyperVForceDisableBackupPath))
            throw new InvalidOperationException("Резервная копия BCD не удалена после восстановления.");
    }

    public Task CleanupWinSxsAsync() => RunElevatedPowerShellAsync(
        "dism.exe /Online /Cleanup-Image /StartComponentCleanup");

    public Task CleanupWinSxsResetBaseAsync() => RunElevatedPowerShellAsync(
        "dism.exe /Online /Cleanup-Image /StartComponentCleanup /ResetBase");

    private static string PagingFileBackupPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "paging-file-backup.json");

    public bool HasPagingFileBackup => File.Exists(PagingFileBackupPath);

    public async Task<string> ReadPagingFileStateAsync()
    {
        var output = await RunPowerShellAsync(@"
$computer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
$settings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
if ($computer.AutomaticManagedPagefile) { 'AUTOMATIC' }
elseif ($settings.Count -eq 0) { 'DISABLED' }
else { 'CUSTOM' }
");
        return output.Trim();
    }

    public Task DisablePagingFileAsync()
    {
        var backupPath = PagingFileBackupPath.Replace("'", "''");
        var script = @"
$backupPath = '" + backupPath + @"'
$directory = Split-Path -Parent $backupPath
New-Item -ItemType Directory -Path $directory -Force -ErrorAction Stop | Out-Null
if (Test-Path -LiteralPath $backupPath -ErrorAction Stop) {
    throw 'Резервная копия уже существует. Сначала восстановите исходную конфигурацию.'
}
$computer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
$settings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
$backup = [pscustomobject]@{
    AutomaticManagedPagefile = [bool]$computer.AutomaticManagedPagefile
    Settings = @($settings | ForEach-Object {
        [pscustomobject]@{ Name = [string]$_.Name; InitialSize = [uint32]$_.InitialSize; MaximumSize = [uint32]$_.MaximumSize }
    })
}
$backup | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $backupPath -Encoding UTF8 -ErrorAction Stop
try {
    Set-CimInstance -InputObject $computer -Property @{ AutomaticManagedPagefile = $false } -ErrorAction Stop | Out-Null
    $currentSettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
    foreach ($setting in $currentSettings) { Remove-CimInstance -InputObject $setting -ErrorAction Stop }
    $verifyComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
    $verifySettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
    if ($verifyComputer.AutomaticManagedPagefile -or $verifySettings.Count -ne 0) {
        throw 'Windows не подтвердила отключение файла подкачки.'
    }
}
catch {
    $applyError = $_.Exception.Message
    try {
        $restoreComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
        $existing = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
        foreach ($item in $existing) { Remove-CimInstance -InputObject $item -ErrorAction Stop }
        if ([bool]$backup.AutomaticManagedPagefile) {
            Set-CimInstance -InputObject $restoreComputer -Property @{ AutomaticManagedPagefile = $true } -ErrorAction Stop | Out-Null
        }
        else {
            Set-CimInstance -InputObject $restoreComputer -Property @{ AutomaticManagedPagefile = $false } -ErrorAction Stop | Out-Null
            foreach ($item in @($backup.Settings)) {
                New-CimInstance -ClassName Win32_PageFileSetting -Namespace root/cimv2 -Property @{
                    Name = [string]$item.Name; InitialSize = [uint32]$item.InitialSize; MaximumSize = [uint32]$item.MaximumSize
                } -ErrorAction Stop | Out-Null
            }
        }
        $restoredComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
        $restoredSettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
        if ([bool]$restoredComputer.AutomaticManagedPagefile -ne [bool]$backup.AutomaticManagedPagefile -or $restoredSettings.Count -ne @($backup.Settings).Count) {
            throw 'Проверка отката не совпала с резервной копией.'
        }
        Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
    }
    catch {
        throw ($applyError + ' Автоматический откат не завершился: ' + $_.Exception.Message + '. Резервная копия сохранена: ' + $backupPath)
    }
    throw ('Отключение отменено; исходная конфигурация восстановлена. Причина: ' + $applyError)
}
exit 3010
";
        return RunElevatedPowerShellAsync(script);
    }

    public Task RestorePagingFileAsync()
    {
        var backupPath = PagingFileBackupPath.Replace("'", "''");
        var script = @"
$backupPath = '" + backupPath + @"'
if (-not (Test-Path -LiteralPath $backupPath -ErrorAction Stop)) {
    throw 'Резервная копия файла подкачки не найдена. Нечего восстанавливать.'
}
$backup = Get-Content -LiteralPath $backupPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
$computer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
$currentSettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
$currentSnapshot = [pscustomobject]@{
    AutomaticManagedPagefile = [bool]$computer.AutomaticManagedPagefile
    Settings = @($currentSettings | ForEach-Object {
        [pscustomobject]@{ Name = [string]$_.Name; InitialSize = [uint32]$_.InitialSize; MaximumSize = [uint32]$_.MaximumSize }
    })
}
try {
    foreach ($item in $currentSettings) { Remove-CimInstance -InputObject $item -ErrorAction Stop }
    if ([bool]$backup.AutomaticManagedPagefile) {
        Set-CimInstance -InputObject $computer -Property @{ AutomaticManagedPagefile = $true } -ErrorAction Stop | Out-Null
    }
    else {
        Set-CimInstance -InputObject $computer -Property @{ AutomaticManagedPagefile = $false } -ErrorAction Stop | Out-Null
        foreach ($item in @($backup.Settings)) {
            New-CimInstance -ClassName Win32_PageFileSetting -Namespace root/cimv2 -Property @{
                Name = [string]$item.Name; InitialSize = [uint32]$item.InitialSize; MaximumSize = [uint32]$item.MaximumSize
            } -ErrorAction Stop | Out-Null
        }
    }
    $verifyComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
    $verifySettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
    if ([bool]$verifyComputer.AutomaticManagedPagefile -ne [bool]$backup.AutomaticManagedPagefile) {
        throw 'Windows не подтвердила исходный режим управления файлом подкачки.'
    }
    if ($verifySettings.Count -ne @($backup.Settings).Count) {
        throw 'Количество восстановленных файлов подкачки не совпадает с резервной копией.'
    }
    foreach ($expected in @($backup.Settings)) {
        $actual = @($verifySettings | Where-Object { $_.Name -eq $expected.Name })
        if ($actual.Count -ne 1 -or $actual[0].InitialSize -ne $expected.InitialSize -or $actual[0].MaximumSize -ne $expected.MaximumSize) {
            throw ('Не удалось подтвердить восстановление файла подкачки: ' + $expected.Name)
        }
    }
    Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
}
catch {
    $restoreError = $_.Exception.Message
    try {
        $rollbackComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
        $rollbackSettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
        foreach ($item in $rollbackSettings) { Remove-CimInstance -InputObject $item -ErrorAction Stop }
        if ([bool]$currentSnapshot.AutomaticManagedPagefile) {
            Set-CimInstance -InputObject $rollbackComputer -Property @{ AutomaticManagedPagefile = $true } -ErrorAction Stop | Out-Null
        }
        else {
            Set-CimInstance -InputObject $rollbackComputer -Property @{ AutomaticManagedPagefile = $false } -ErrorAction Stop | Out-Null
            foreach ($item in @($currentSnapshot.Settings)) {
                New-CimInstance -ClassName Win32_PageFileSetting -Namespace root/cimv2 -Property @{
                    Name = [string]$item.Name; InitialSize = [uint32]$item.InitialSize; MaximumSize = [uint32]$item.MaximumSize
                } -ErrorAction Stop | Out-Null
            }
        }
        $rollbackVerify = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
        $rollbackVerifySettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
        if ([bool]$rollbackVerify.AutomaticManagedPagefile -ne [bool]$currentSnapshot.AutomaticManagedPagefile -or $rollbackVerifySettings.Count -ne @($currentSnapshot.Settings).Count) {
            throw 'Проверка отката не совпала с исходным состоянием.'
        }
    }
    catch {
        throw ($restoreError + ' Откат не завершился: ' + $_.Exception.Message + '. Резервная копия сохранена: ' + $backupPath)
    }
    throw ('Восстановление отменено; предыдущее состояние сохранено. Причина: ' + $restoreError)
}
exit 3010
";
        return RunElevatedPowerShellAsync(script);
    }

    public async Task<bool> ReadBootLogEnabledAsync()
    {
        var output = await RunElevatedPowerShellWithOutputAsync(@"
$result = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($result -join ' ')) }
$result
");
        var match = Regex.Match(output, @"(?im)^\s*bootlog\s+(Yes|No)\s*$");
        if (!match.Success)
            throw new InvalidOperationException("BCDEdit не вернул явное значение bootlog. Состояние нельзя достоверно определить.");
        return string.Equals(match.Groups[1].Value, "Yes", StringComparison.OrdinalIgnoreCase);
    }

    public Task SetBootLogEnabledAsync(bool enabled)
    {
        var desired = enabled ? "Yes" : "No";
        var script = "$desired = '" + desired + "';" + Environment.NewLine + @"
$current = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($current -join ' ')) }
$currentText = $current -join [Environment]::NewLine
$match = [regex]::Match($currentText, '(?im)^\s*bootlog\s+(\S+)')
$hadValue = $match.Success
$previous = if ($hadValue) { $match.Groups[1].Value } else { $null }
try {
    & bcdedit.exe /set '{current}' bootlog $desired
    if ($LASTEXITCODE -ne 0) { throw 'BCDEdit не применил bootlog.' }
    $verify = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось повторно прочитать BCD.' }
    $verifyMatch = [regex]::Match(($verify -join [Environment]::NewLine), '(?im)^\s*bootlog\s+(\S+)')
    if (-not $verifyMatch.Success -or $verifyMatch.Groups[1].Value -ne $desired) {
        throw 'Новое значение bootlog не подтверждено.'
    }
}
catch {
    $applyError = $_.Exception.Message
    if ($hadValue) {
        & bcdedit.exe /set '{current}' bootlog $previous
        if ($LASTEXITCODE -ne 0) { throw ($applyError + ' Откат прежнего bootlog завершился ошибкой.') }
    }
    else {
        & bcdedit.exe /deletevalue '{current}' bootlog
        if ($LASTEXITCODE -notin @(0, 1)) { throw ($applyError + ' Не удалось удалить bootlog при откате.') }
    }
    $restored = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw ($applyError + ' Не удалось проверить откат BCD.') }
    $restoredMatch = [regex]::Match(($restored -join [Environment]::NewLine), '(?im)^\s*bootlog\s+(\S+)')
    if ($hadValue -and (-not $restoredMatch.Success -or $restoredMatch.Groups[1].Value -ne $previous)) {
        throw ($applyError + ' Прежнее значение bootlog не восстановлено.')
    }
    if (-not $hadValue -and $restoredMatch.Success) {
        throw ($applyError + ' Параметр bootlog остался после отката.')
    }
    throw ('Изменение отменено; исходное значение восстановлено. Причина: ' + $applyError)
}
";
        return RunElevatedPowerShellAsync(script);
    }
    private static void ValidateDomainName(string domain)
    {
        if (string.IsNullOrWhiteSpace(domain) || domain.Length > 253 ||
            !Regex.IsMatch(domain, @"^(?=.{1,253}$)(?:[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?)(?:\.(?:[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?))*$"))
            throw new ArgumentException("Введите корректное доменное имя без протокола и пути.", nameof(domain));
    }

    public Task BlockDomainAsync(string domain)
    {
        ValidateDomainName(domain);
        domain = domain.ToLowerInvariant();
        var begin = "# Assistant BEGIN " + domain;
        var end = "# Assistant END " + domain;
        var script = @"
$path = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
$lines = [System.Collections.Generic.List[string]]::new()
[IO.File]::ReadAllLines($path) | ForEach-Object { $lines.Add($_) }
$begin = '" + begin + @"'
$end = '" + end + @"'
if ($lines.Contains($begin) -or $lines.Contains($end)) { throw 'Этот домен уже имеет блокировку Assistant.' }
$lines.Add($begin)
$lines.Add('0.0.0.0 " + domain + @"')
$lines.Add(':: " + domain + @"')
$lines.Add($end)
[IO.File]::WriteAllLines($path, $lines, [Text.UTF8Encoding]::new($false))
$verify = [IO.File]::ReadAllLines($path)
if ($verify -notcontains $begin -or $verify -notcontains $end -or
    $verify -notcontains '0.0.0.0 " + domain + @"' -or $verify -notcontains ':: " + domain + @"') {
    throw 'Блокировка домена не прошла проверку hosts-файла.'
}
";
        return RunElevatedPowerShellAsync(script);
    }

    public Task UnblockDomainAsync(string domain)
    {
        ValidateDomainName(domain);
        domain = domain.ToLowerInvariant();
        var begin = "# Assistant BEGIN " + domain;
        var end = "# Assistant END " + domain;
        var script = @"
$path = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
$lines = [System.Collections.Generic.List[string]]::new()
[IO.File]::ReadAllLines($path) | ForEach-Object { $lines.Add($_) }
$start = $lines.IndexOf('" + begin + @"')
$finish = $lines.IndexOf('" + end + @"')
if ($start -lt 0 -or $finish -le $start) { throw 'Управляемая Assistant блокировка этого домена не найдена.' }
if ($lines.LastIndexOf('" + begin + @"') -ne $start -or $lines.LastIndexOf('" + end + @"') -ne $finish) {
    throw 'Найдены неоднозначные маркеры. Файл hosts не изменён.'
}
$lines.RemoveRange($start, $finish - $start + 1)
[IO.File]::WriteAllLines($path, $lines, [Text.UTF8Encoding]::new($false))
$verify = [IO.File]::ReadAllLines($path)
if ($verify -contains '" + begin + @"' -or $verify -contains '" + end + @"') {
    throw 'Удаление блокировки не прошло проверку hosts-файла.'
}
";
        return RunElevatedPowerShellAsync(script);
    }


    private const string DisallowRunPolicyPath = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";
    private const string DisallowRunSubKeyName = "DisallowRun";
    private const string AssistantDisallowRunMarker = "AssistantDisallowRunCreated";
    private const string AssistantDisallowRunPrefix = "Assistant_";

    private static readonly HashSet<string> ProtectedBlockedProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "assistant.exe", "explorer.exe", "system", "system idle process", "idle", "dwm.exe",
        "csrss.exe", "wininit.exe", "services.exe", "lsass.exe", "winlogon.exe", "smss.exe",
        "svchost.exe", "taskmgr.exe", "cmd.exe", "powershell.exe", "pwsh.exe", "regedit.exe",
        "mmc.exe", "conhost.exe", "userinit.exe", "logonui.exe", "sihost.exe",
        "startmenuexperiencehost.exe", "shellexperiencehost.exe", "runtimebroker.exe",
        "searchhost.exe", "applicationframehost.exe", "fontdrvhost.exe", "spoolsv.exe"
    };

    public Task<IReadOnlyList<string>> ReadAssistantBlockedProcessesAsync() => Task.Run<IReadOnlyList<string>>(() =>
    {
        using var parent = Registry.CurrentUser.OpenSubKey(DisallowRunPolicyPath, writable: false);
        using var rules = parent?.OpenSubKey(DisallowRunSubKeyName, writable: false);
        if (rules is null)
            return Array.Empty<string>();

        var result = new List<string>();
        foreach (var valueName in rules.GetValueNames().Where(name => name.StartsWith(AssistantDisallowRunPrefix, StringComparison.OrdinalIgnoreCase)))
        {
            if (rules.GetValueKind(valueName) != RegistryValueKind.String ||
                rules.GetValue(valueName) is not string processName ||
                !Regex.IsMatch(processName, @"^[A-Za-z0-9][A-Za-z0-9._-]{0,126}\.exe$", RegexOptions.IgnoreCase))
                throw new InvalidOperationException("Одна из записей блокировки Assistant имеет неизвестный формат.");
            result.Add(processName.ToLowerInvariant());
        }

        return result.OrderBy(name => name, StringComparer.Ordinal).ToArray();
    });

    public async Task SetAssistantBlockedProcessesAsync(string input)
    {
        var requested = Regex.Split(input ?? string.Empty, @"[,;\s]+")
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim().ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();

        foreach (var processName in requested)
        {
            if (!Regex.IsMatch(processName, @"^[a-z0-9][a-z0-9._-]{0,126}\.exe$", RegexOptions.IgnoreCase))
                throw new ArgumentException("Указывайте только имена файлов вида application.exe без пути.", nameof(input));
            if (ProtectedBlockedProcessNames.Contains(processName))
                throw new ArgumentException("Запрещено блокировать системный процесс или компонент Assistant: " + processName, nameof(input));
        }

        await Task.Run(() =>
        {
            using var parent = Registry.CurrentUser.CreateSubKey(DisallowRunPolicyPath, writable: true)
                ?? throw new InvalidOperationException("Не удалось открыть пользовательскую политику Проводника.");
            var policyValue = parent.GetValue(DisallowRunSubKeyName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            var markerValue = parent.GetValue(AssistantDisallowRunMarker, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            var createdPolicy = markerValue is int marker && marker == 1;

            if (requested.Length > 0)
            {
                if (policyValue is null)
                {
                    parent.SetValue(DisallowRunSubKeyName, 1, RegistryValueKind.DWord);
                    parent.SetValue(AssistantDisallowRunMarker, 1, RegistryValueKind.DWord);
                    createdPolicy = true;
                }
                else if (parent.GetValueKind(DisallowRunSubKeyName) != RegistryValueKind.DWord ||
                         policyValue is not int enabled || enabled != 1)
                {
                    throw new InvalidOperationException("В Windows уже задана другая политика DisallowRun. Assistant не будет перезаписывать её.");
                }
            }

            using var rules = parent.CreateSubKey(DisallowRunSubKeyName, writable: true);
            if (rules is null)
                throw new InvalidOperationException("Не удалось открыть список DisallowRun.");

            var previous = rules.GetValueNames()
                .Where(name => name.StartsWith(AssistantDisallowRunPrefix, StringComparison.OrdinalIgnoreCase))
                .ToDictionary(name => name, name => Convert.ToString(rules.GetValue(name)) ?? string.Empty, StringComparer.OrdinalIgnoreCase);

            try
            {
                foreach (var name in previous.Keys)
                    rules.DeleteValue(name, throwOnMissingValue: false);

                for (var index = 0; index < requested.Length; index++)
                    rules.SetValue(AssistantDisallowRunPrefix + (index + 1).ToString("D3"), requested[index], RegistryValueKind.String);
            }
            catch
            {
                foreach (var name in rules.GetValueNames()
                    .Where(name => name.StartsWith(AssistantDisallowRunPrefix, StringComparison.OrdinalIgnoreCase)).ToArray())
                    rules.DeleteValue(name, throwOnMissingValue: false);
                foreach (var entry in previous)
                    rules.SetValue(entry.Key, entry.Value, RegistryValueKind.String);
                throw;
            }

            if (requested.Length == 0)
            {
                var remaining = rules.GetValueNames().Length;
                if (remaining == 0 && createdPolicy)
                {
                    parent.DeleteValue(DisallowRunSubKeyName, throwOnMissingValue: false);
                    parent.DeleteValue(AssistantDisallowRunMarker, throwOnMissingValue: false);
                }
            }
        });

        var actual = await ReadAssistantBlockedProcessesAsync();
        if (!actual.OrderBy(value => value, StringComparer.Ordinal).SequenceEqual(requested, StringComparer.Ordinal))
            throw new InvalidOperationException("Список блокировки не совпадает с фактическими записями реестра.");
    }

    public Task<IReadOnlyList<TaskManagerProcessSnapshot>> ReadTaskManagerProcessesAsync()
    {
        return Task.Run<IReadOnlyList<TaskManagerProcessSnapshot>>(() =>
        {
            var result = new List<TaskManagerProcessSnapshot>();

            foreach (var process in Process.GetProcesses())
            {
                try
                {
                    var processId = process.Id;
                    var name = process.ProcessName;
                    long memoryBytes = 0;
                    TimeSpan? cpuTime = null;
                    bool? isResponding = null;
                    var sessionId = -1;

                    try { memoryBytes = process.WorkingSet64; }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }

                    try { cpuTime = process.TotalProcessorTime; }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }

                    try { sessionId = process.SessionId; }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }

                    try
                    {
                        isResponding = process.MainWindowHandle == IntPtr.Zero || process.Responding;
                    }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }

                    var canTerminate = processId > 4 &&
                        processId != Environment.ProcessId &&
                        !TaskManagerProtectedProcessNames.Contains(name);

                    result.Add(new TaskManagerProcessSnapshot(
                        processId, name, memoryBytes, cpuTime, canTerminate, isResponding,
                        sessionId == 0 || TaskManagerHiddenByDefaultProcessNames.Contains(name)));
                }
                catch (InvalidOperationException)
                {
                    // A process can exit while the snapshot is being collected.
                }
                catch (Win32Exception)
                {
                    // Some protected processes intentionally deny inspection.
                }
                finally
                {
                    process.Dispose();
                }
            }

            return result
                .OrderByDescending(process => process.MemoryBytes)
                .ThenBy(process => process.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        });
    }

    public async Task TerminateTaskManagerProcessAsync(int processId, string expectedProcessName)
    {
        if (processId <= 4 || processId == Environment.ProcessId)
            throw new InvalidOperationException("Завершение системного процесса или самого Assistant запрещено.");
        if (string.IsNullOrWhiteSpace(expectedProcessName))
            throw new ArgumentException("Не задано ожидаемое имя процесса.", nameof(expectedProcessName));

        using var process = Process.GetProcessById(processId);
        if (process.HasExited)
            return;

        var currentProcessName = process.ProcessName;
        if (!string.Equals(currentProcessName, expectedProcessName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Процесс с выбранным PID уже изменился. Обновите список и повторите действие.");

        if (TaskManagerProtectedProcessNames.Contains(currentProcessName))
            throw new InvalidOperationException("Этот системный или оболочечный процесс защищён от завершения.");

        process.Kill(entireProcessTree: false);
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));

        if (!process.HasExited)
            throw new InvalidOperationException("Windows не подтвердила завершение процесса.");
    }

    public Task RemoveUwpAppAsync(string packageName)
    {
        if (!Regex.IsMatch(packageName, "^[A-Za-z0-9._-]+$"))
            throw new ArgumentException("Некорректное имя UWP-пакета.", nameof(packageName));

        var script = $@"
$packages = @(Get-AppxPackage -Name '{packageName}' -ErrorAction Stop |
    Where-Object {{ $_.Name -eq '{packageName}' }})
if ($packages.Count -eq 0) {{
    throw 'Установленный пакет не найден для текущего пользователя.'
}}
foreach ($package in $packages) {{
    Remove-AppxPackage -Package $package.PackageFullName -ErrorAction Stop
}}
$remaining = @(Get-AppxPackage -Name '{packageName}' -ErrorAction Stop |
    Where-Object {{ $_.Name -eq '{packageName}' }})
if ($remaining.Count -gt 0) {{
    throw ('Пакет не удалён для текущего пользователя. Осталось экземпляров: ' + $remaining.Count)
}}";
        // Run in the interactive user's context: an elevated UAC credential prompt can switch HKCU
        // and the AppX package registration to a different administrator account.
        return RunPowerShellAsync(script);
    }

    public Task<bool> IsOneDriveClientInstalledAsync() => Task.Run(() =>
    {
        var localRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "OneDrive");
        var paths = new[]
        {
            Path.Combine(localRoot, "OneDrive.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft OneDrive", "OneDrive.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft OneDrive", "OneDrive.exe")
        };
        if (paths.Any(File.Exists))
            return true;
        try
        {
            return Directory.Exists(localRoot) &&
                Directory.EnumerateFiles(localRoot, "OneDrive.exe", SearchOption.AllDirectories).Any();
        }
        catch
        {
            return false;
        }
    });

    public async Task UninstallOneDriveAsync()
    {
        await RunElevatedPowerShellAsync(@"
$setupCandidates = @(
    (Join-Path $env:SystemRoot 'SysWOW64\OneDriveSetup.exe'),
    (Join-Path $env:SystemRoot 'System32\OneDriveSetup.exe'),
    (Join-Path $env:LocalAppData 'Microsoft\OneDrive\Update\OneDriveSetup.exe')
)
$setup = $setupCandidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $setup) {
    throw 'Не найден OneDriveSetup.exe. Клиент OneDrive не удалён.'
}
Stop-Process -Name OneDrive -Force -ErrorAction SilentlyContinue
$process = Start-Process -FilePath $setup -ArgumentList '/uninstall' -Wait -PassThru -ErrorAction Stop
if ($process.ExitCode -ne 0) {
    throw ('Удаление OneDrive завершилось с кодом ' + $process.ExitCode)
}
Start-Sleep -Seconds 2
if (Get-Process -Name OneDrive -ErrorAction SilentlyContinue) {
    throw 'Процесс OneDrive всё ещё работает после удаления.'
}
");
        if (await IsOneDriveClientInstalledAsync())
            throw new InvalidOperationException("OneDriveSetup завершился, но исполняемый файл OneDrive.exe остался. Папка синхронизации не удалялась.");
    }


    public Task ScheduleShutdownAsync(int seconds, bool restart)
    {
        if (seconds < 60 || seconds > 7 * 24 * 60 * 60)
            throw new ArgumentOutOfRangeException(nameof(seconds), "Таймер должен быть в диапазоне от 1 минуты до 7 дней.");

        return RunShutdownCommandAsync(false, restart ? "/r" : "/s", "/t", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "/c", "Запланированное действие Assistant");
    }

    public Task CancelScheduledShutdownAsync() => RunShutdownCommandAsync(true, "/a");

    private static async Task RunShutdownCommandAsync(bool ignoreNoPendingShutdown, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "shutdown.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Не удалось запустить системную команду shutdown.exe.");

        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await outputTask;
        var error = await errorTask;

        if (process.ExitCode == 1116 && ignoreNoPendingShutdown)
            return;

        if (process.ExitCode != 0)
        {
            var details = string.Join(" ", new[] { error, output }.Where(value => !string.IsNullOrWhiteSpace(value))).Trim();
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(details)
                ? $"Команда Windows завершилась с кодом {process.ExitCode}."
                : details);
        }
    }

    private static async Task<string> RunPowerShellAsync(string script)
    {
        script = "$ErrorActionPreference = 'Stop'; " + script;
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Не удалось запустить PowerShell.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await outputTask;
        var error = await errorTask;

        if (process.ExitCode != 0)
        {
            var cleanError = error;
            var clixmlError = Regex.Match(
                cleanError,
                @"<S S=""Error"">(?<message>.*?)</S>",
                RegexOptions.IgnoreCase | RegexOptions.Singleline);

            if (clixmlError.Success)
            {
                cleanError = System.Net.WebUtility.HtmlDecode(clixmlError.Groups["message"].Value);
            }
            else
            {
                var clixmlStart = cleanError.IndexOf("#< CLIXML", StringComparison.OrdinalIgnoreCase);
                if (clixmlStart >= 0)
                    cleanError = cleanError[..clixmlStart];

                cleanError = cleanError.Trim();
            }

            var firstLine = cleanError.Split(new[] { "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(line => !string.IsNullOrWhiteSpace(line));
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(firstLine)
                ? "Команда PowerShell не выполнена. Проверьте права администратора и доступность компонента Windows."
                : firstLine.Trim());
        }

        return output;
    }

    private static async Task RunElevatedPowerShellAsync(string script)
    {
        script = "$ErrorActionPreference = 'Stop'; " + script +
            "; if ($LASTEXITCODE -ne $null -and $LASTEXITCODE -ne 0) { exit $LASTEXITCODE }";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden
        };

        try
        {
            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Не удалось запустить процесс с правами администратора.");
            await process.WaitForExitAsync();
            if (process.ExitCode is 3010 or 1641)
                throw new WindowsRestartRequiredException(process.ExitCode);
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Операция завершилась с кодом {process.ExitCode}.");
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            throw new OperationCanceledException("Запрос прав администратора был отменён.");
        }
    }
    private static async Task<string> RunElevatedPowerShellWithOutputAsync(string script)
    {
        var outputPath = Path.Combine(Path.GetTempPath(), $"assistant-bcd-{Guid.NewGuid():N}.txt");
        var escapedOutputPath = outputPath.Replace("'", "''");
        script = "$ErrorActionPreference = 'Stop'; $captured = & { " + script +
            " }; $captured | Out-File -LiteralPath '" + escapedOutputPath + "' -Encoding Unicode -Force";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden
        };

        try
        {
            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Не удалось запустить процесс с правами администратора.");
            await process.WaitForExitAsync();
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Операция завершилась с кодом {process.ExitCode}.");
            if (!File.Exists(outputPath))
                throw new InvalidOperationException("Не удалось получить подтверждение от BCDEdit.");

            return await File.ReadAllTextAsync(outputPath, Encoding.Unicode);
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            throw new OperationCanceledException("Запрос прав администратора был отменён.");
        }
        finally
        {
            try
            {
                if (File.Exists(outputPath))
                    File.Delete(outputPath);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public Task UninstallMicrosoftEdgeAsync()
    {
        var script = @"
$programFilesX86 = [Environment]::GetEnvironmentVariable('ProgramFiles(x86)')
$roots = @()
if ($programFilesX86) { $roots += Join-Path $programFilesX86 'Microsoft\Edge\Application' }
if ($env:ProgramFiles) { $roots += Join-Path $env:ProgramFiles 'Microsoft\Edge\Application' }
if ($env:LOCALAPPDATA) { $roots += Join-Path $env:LOCALAPPDATA 'Microsoft\Edge\Application' }
$roots = @($roots | Where-Object { Test-Path -LiteralPath $_ -ErrorAction Stop } | Select-Object -Unique)
$installations = @()
foreach ($root in $roots) {
    $versions = @(Get-ChildItem -LiteralPath $root -Directory -ErrorAction Stop |
        Sort-Object { try { [version]$_.Name } catch { [version]'0.0' } } -Descending)
    foreach ($version in $versions) {
        $setup = Join-Path $version.FullName 'Installer\setup.exe'
        if (Test-Path -LiteralPath $setup -ErrorAction Stop) {
            $systemLevel = $root -like (Join-Path $env:ProgramFiles '*') -or
                ($programFilesX86 -and $root -like (Join-Path $programFilesX86 '*'))
            $installations += [pscustomobject]@{ Root = $root; Setup = $setup; SystemLevel = [bool]$systemLevel }
            break
        }
    }
}
if ($installations.Count -eq 0) { throw 'Не найден штатный установщик Microsoft Edge. Удаление невозможно.' }
foreach ($install in $installations) {
    $arguments = @('--uninstall', '--msedge', '--force-uninstall', '--verbose-logging')
    if ($install.SystemLevel) { $arguments += '--system-level' } else { $arguments += '--user-level' }
    $process = Start-Process -FilePath $install.Setup -ArgumentList $arguments -Wait -PassThru -WindowStyle Hidden
    if ($process.ExitCode -ne 0) { throw ('Деинсталлятор Edge завершился с кодом ' + $process.ExitCode) }
}
Start-Sleep -Seconds 2
$remaining = @()
foreach ($root in $roots) {
    $versionDirectories = @(Get-ChildItem -LiteralPath $root -Directory -ErrorAction Stop)
    foreach ($versionDirectory in $versionDirectories) {
        $browser = Join-Path $versionDirectory.FullName 'msedge.exe'
        if (Test-Path -LiteralPath $browser -ErrorAction Stop) { $remaining += $browser }
    }
}
if ($remaining.Count -gt 0) { throw ('Браузер Edge всё ещё присутствует: ' + ($remaining -join '; ') + '. Возможно, удаление запрещено версией Windows или политикой организации.') }
";
        return RunElevatedPowerShellAsync(script);
    }

    public Task SetLegacyBootMenuAsync(bool enabled)
    {
        var desired = enabled ? "Legacy" : "Standard";
        var script = "$desired = '" + desired + "';\n" + @"
$current = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($current -join ' ')) }
$currentText = $current -join [Environment]::NewLine
$match = [regex]::Match($currentText, '(?im)^\s*bootmenupolicy\s+(\S+)')
$hadValue = $match.Success
$previous = if ($hadValue) { $match.Groups[1].Value } else { $null }
try {
    & bcdedit.exe /set '{current}' bootmenupolicy $desired
    if ($LASTEXITCODE -ne 0) { throw 'BCDEdit не применил bootmenupolicy.' }
    $verify = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD: ' + ($verify -join ' ')) }
    $verifyText = $verify -join [Environment]::NewLine
    if ($verifyText -notmatch ('(?im)^\s*bootmenupolicy\s+' + [regex]::Escape($desired) + '\s*$')) {
        throw 'Новое значение bootmenupolicy не подтверждено.'
    }
}
catch {
    $applyError = $_.Exception.Message
    if ($hadValue) {
        & bcdedit.exe /set '{current}' bootmenupolicy $previous
        if ($LASTEXITCODE -ne 0) { throw ($applyError + ' Откат прежнего bootmenupolicy также завершился ошибкой.') }
    } else {
        & bcdedit.exe /deletevalue '{current}' bootmenupolicy
        if ($LASTEXITCODE -notin @(0, 1)) { throw ($applyError + ' Не удалось удалить параметр при откате.') }
    }
    $restored = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw ($applyError + ' Не удалось проверить откат BCD.') }
    $restoredText = $restored -join [Environment]::NewLine
    $restoredMatch = [regex]::Match($restoredText, '(?im)^\s*bootmenupolicy\s+(\S+)')
    if ($hadValue -and (-not $restoredMatch.Success -or $restoredMatch.Groups[1].Value -ne $previous)) {
        throw ($applyError + ' Прежнее значение BCD не восстановлено.')
    }
    if (-not $hadValue -and $restoredMatch.Success) {
        throw ($applyError + ' Параметр BCD остался после отката.')
    }
    throw ('Операция отменена; прежнее состояние BCD восстановлено. Причина: ' + $applyError)
}
";
        return RunElevatedPowerShellAsync(script);
    }


}) } | Select-Object -First 1
        if ($line -and $line -match ('^\s*' + [regex]::Escape($element) + '\s+(.+?)\s*
    {
        const string script = """
$globalOutput = & bcdedit.exe /enum {globalsettings} 2>&1
if ($LASTEXITCODE -ne 0) { throw ($globalOutput -join [Environment]::NewLine) }
$currentOutput = & bcdedit.exe /enum {current} 2>&1
if ($LASTEXITCODE -ne 0) { throw ($currentOutput -join [Environment]::NewLine) }
$elements = @('custom:16000069', 'nobootuxprogress', 'quietboot')
$enabled = $false
foreach ($line in @($globalOutput) + @($currentOutput)) {
    $parts = @($line.Trim() -split ' +')
    if ($parts.Count -ge 2 -and $parts[0] -in $elements) {
        if ($parts[-1] -notin @('No', 'Off', '0', 'False')) { $enabled = $true }
    }
}
if ($enabled) { 'True' } else { 'False' }
""";
        return ParseBooleanOutput(await RunElevatedPowerShellWithOutputAsync(script), "параметр загрузки Windows");
    }

    public async Task<bool> SetBootAnimationDisabledAsync(bool disabled)
    {
        var script = BuildBootBcdTransactionScript(disabled,
            ("{globalsettings}", "custom:16000069",
                new[] { "custom:16000069", "nobootuxprogress", "quietboot" }),
            ("{current}", "quietboot", new[] { "quietboot" }));
        var actual = await RunElevatedPowerShellWithOutputAsync(script);
        return ParseBooleanOutput(actual, "проверка параметра загрузки Windows");
    }

    public async Task<bool> GetVerboseStatusEnabledAsync()
    {
        const string script = @"
$path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System'
$value = $null
if (Test-Path -LiteralPath $path -ErrorAction Stop) {
    $key = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($key.GetValueNames() -contains 'VerboseStatus') { $value = $key.GetValue('VerboseStatus') }
}
if ($null -eq $value) { 'False' }
elseif ($value -is [int] -and $value -in @(0, 1)) { $value -eq 1 }
else { throw 'Некорректное значение VerboseStatus.' }
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "подробные системные сообщения");
    }

    public Task SetVerboseStatusEnabledAsync(bool enabled)
    {
        const string path = @"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
        var script = enabled
            ? $"New-Item -Path '{path}' -Force | Out-Null; New-ItemProperty -Path '{path}' -Name VerboseStatus -PropertyType DWord -Value 1 -Force | Out-Null"
            : $"if (Test-Path -LiteralPath '{path}' -ErrorAction Stop) {{ $key = Get-Item -LiteralPath '{path}' -ErrorAction Stop; if ($key.GetValueNames() -contains 'VerboseStatus') {{ Remove-ItemProperty -LiteralPath '{path}' -Name VerboseStatus -ErrorAction Stop }} }}";
        return RunElevatedPowerShellAsync(script);
    }

    private static void NotifyPersonalizationChanged()
    {
        SendMessageTimeout(new IntPtr(0xFFFF), 0x001A, UIntPtr.Zero, "ImmersiveColorSet", 0x0002, 5000, out _);
    }

    public Task<bool> GetTelemetryRestrictedAsync()
    {
        var requirements = new (string Path, string Name, int Value)[]
        {
            (@"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "AllowTelemetry", 0),
            (@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "AllowTelemetry", 0),
            (@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "MaxTelemetryAllowed", 0),
            (@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "DoNotShowFeedbackNotifications", 1),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "AITEnable", 0),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "AllowTelemetry", 0),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisableEngine", 1),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisableInventory", 1),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisablePCA", 1),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisableUAR", 1)
        };

        foreach (var requirement in requirements)
        {
            using var key = Registry.LocalMachine.OpenSubKey(requirement.Path, writable: false);
            var raw = key?.GetValue(requirement.Name);
            if (raw is null)
                return Task.FromResult(false);
            if (raw is not int value)
                throw new InvalidOperationException("Windows вернула некорректное значение политики " + requirement.Name + ".");
            if (value != requirement.Value)
                return Task.FromResult(false);
        }

        return Task.FromResult(true);
    }

    public async Task SetTelemetryRestrictedAsync(bool restricted)
    {
        var script = "$restricted = " + (restricted ? "$true" : "$false") + @"
$items = @(
    @{ Path = 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Policies\DataCollection'; Name = 'AllowTelemetry'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection'; Name = 'AllowTelemetry'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection'; Name = 'MaxTelemetryAllowed'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection'; Name = 'DoNotShowFeedbackNotifications'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'AITEnable'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'AllowTelemetry'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisableEngine'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisableInventory'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisablePCA'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisableUAR'; Value = 1 }
)
foreach ($item in $items) {
    New-Item -Path $item.Path -Force -ErrorAction Stop | Out-Null
    $value = if ($restricted) { $item.Value } else { 1 - $item.Value }
    New-ItemProperty -Path $item.Path -Name $item.Name -PropertyType DWord -Value $value -Force -ErrorAction Stop | Out-Null
}
";
        await RunElevatedPowerShellAsync(script);
        if (await GetTelemetryRestrictedAsync() != restricted)
            throw new InvalidOperationException("Windows не подтвердила изменение полного набора политик телеметрии.");
    }

    public Task<bool> GetBingSearchDisabledAsync()
    {
        using var key = Registry.CurrentUser.OpenSubKey(
            @"Software\Policies\Microsoft\Windows\Explorer",
            writable: false);
        var value = key?.GetValue("DisableSearchBoxSuggestions");
        if (value is null)
            return Task.FromResult(false);
        if (value is not int number || number is not (0 or 1))
            throw new InvalidOperationException("В реестре сохранено некорректное значение Bing Search.");

        return Task.FromResult(number == 1);
    }

    public Task<bool> GetTaskViewAndWidgetsHiddenAsync()
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
        using var key = Registry.CurrentUser.OpenSubKey(path, writable: false);
        var taskView = key?.GetValue("ShowTaskViewButton", 1) ?? 1;
        var widgets = key?.GetValue("TaskbarDa", 1) ?? 1;
        var chat = key?.GetValue("TaskbarMn", 1) ?? 1;

        if (taskView is not int taskViewValue || taskViewValue is not (0 or 1) ||
            widgets is not int widgetsValue || widgetsValue is not (0 or 1) ||
            chat is not int chatValue || chatValue is not (0 or 1))
            throw new InvalidOperationException("Windows вернула некорректное состояние кнопок панели задач.");

        return Task.FromResult(taskViewValue == 0 && widgetsValue == 0 && chatValue == 0);
    }

    public Task SetTaskViewAndWidgetsHiddenAsync(bool hidden)
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
        using var key = Registry.CurrentUser.CreateSubKey(path, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть настройки панели задач.");
        var value = hidden ? 0 : 1;
        key.SetValue("ShowTaskViewButton", value, RegistryValueKind.DWord);
        key.SetValue("TaskbarDa", value, RegistryValueKind.DWord);
        key.SetValue("TaskbarMn", value, RegistryValueKind.DWord);
        return Task.CompletedTask;
    }

    public Task<bool> GetSearchAdsDisabledAsync()
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\SearchSettings";
        using var key = Registry.CurrentUser.OpenSubKey(path, writable: false);
        var value = key?.GetValue("IsDynamicSearchBoxEnabled", 1) ?? 1;
        if (value is not int number || number is not (0 or 1))
            throw new InvalidOperationException("Windows вернула некорректное состояние рекламы в поиске.");
        return Task.FromResult(number == 0);
    }

    public Task SetSearchAdsDisabledAsync(bool disabled)
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\SearchSettings";
        using var key = Registry.CurrentUser.CreateSubKey(path, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть настройки поиска Windows.");
        key.SetValue("IsDynamicSearchBoxEnabled", disabled ? 0 : 1, RegistryValueKind.DWord);
        return Task.CompletedTask;
    }

    public Task<bool> GetClipboardHistoryEnabledAsync()
    {
        const string path = @"Software\Microsoft\Clipboard";
        using var key = Registry.CurrentUser.OpenSubKey(path, writable: false);
        var value = key?.GetValue("EnableClipboardHistory", 0) ?? 0;
        if (value is not int number || number is not (0 or 1))
            throw new InvalidOperationException("Windows вернула некорректное состояние истории буфера обмена.");
        return Task.FromResult(number == 1);
    }

    public Task SetClipboardHistoryEnabledAsync(bool enabled)
    {
        const string path = @"Software\Microsoft\Clipboard";
        using var key = Registry.CurrentUser.CreateSubKey(path, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть настройки буфера обмена.");
        key.SetValue("EnableClipboardHistory", enabled ? 1 : 0, RegistryValueKind.DWord);
        return Task.CompletedTask;
    }

    public Task SetBingSearchDisabledAsync(bool disabled)
    {
        const string keyPath = @"HKCU\Software\Policies\Microsoft\Windows\Explorer";
        var script = disabled
            ? $"& reg.exe add '{keyPath}' /v DisableSearchBoxSuggestions /t REG_DWORD /d 1 /f; if ($LASTEXITCODE -ne 0) {{ exit $LASTEXITCODE }}"
            : $"& reg.exe query '{keyPath}' /v DisableSearchBoxSuggestions *> $null; if ($LASTEXITCODE -eq 0) {{ & reg.exe delete '{keyPath}' /v DisableSearchBoxSuggestions /f; if ($LASTEXITCODE -ne 0) {{ exit $LASTEXITCODE }} }}";
        return RunPowerShellAsync(script);
    }

    public async Task<bool> GetChkdskTimeoutIs60Async()
    {
        const string script = @"
$path = 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager'
$value = $null
if (Test-Path -LiteralPath $path -ErrorAction Stop) {
    $key = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($key.GetValueNames() -contains 'AutoChkTimeOut') { $value = $key.GetValue('AutoChkTimeOut') }
}
if ($null -eq $value) { 'False' }
elseif ($value -is [int] -and $value -ge 0 -and $value -le 600) { $value -eq 60 }
else { throw 'Некорректное значение AutoChkTimeOut.' }
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "таймаут CHKDSK");
    }

    public Task SetChkdskTimeoutIs60Async(bool enabled)
    {
        const string path = "HKLM:\\SYSTEM\\CurrentControlSet\\Control\\Session Manager";
        var script = enabled
            ? $"New-Item -Path '{path}' -Force | Out-Null; New-ItemProperty -Path '{path}' -Name AutoChkTimeOut -PropertyType DWord -Value 60 -Force | Out-Null"
            : $"if (Test-Path -LiteralPath '{path}' -ErrorAction Stop) {{ $key = Get-Item -LiteralPath '{path}' -ErrorAction Stop; if ($key.GetValueNames() -contains 'AutoChkTimeOut') {{ Remove-ItemProperty -LiteralPath '{path}' -Name AutoChkTimeOut -ErrorAction Stop }} }}";
        return RunElevatedPowerShellAsync(script);
    }

    public async Task<bool> GetStickyKeysEnabledAsync()
    {
        const string script = @"
$path = 'HKCU:\Control Panel\Accessibility\StickyKeys'
$flags = $null
if (Test-Path -LiteralPath $path -ErrorAction Stop) {
    $key = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($key.GetValueNames() -contains 'Flags') { $flags = $key.GetValue('Flags') }
}
if ($null -eq $flags) { 'False' }
elseif ($flags -is [string]) {
    $parsedFlags = 0
    if (-not [int]::TryParse($flags, [ref]$parsedFlags) -or $parsedFlags -lt 0 -or $parsedFlags -gt 65535) {
        throw 'Некорректное значение Flags для залипания клавиш.'
    }
    ($parsedFlags -band 1) -eq 1
} else { throw 'Некорректный тип Flags для залипания клавиш.' }
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "залипание клавиш");
    }

    public Task SetStickyKeysEnabledAsync(bool enabled)
    {
        var flags = enabled ? "511" : "506";
        var script = $"New-Item -Path 'HKCU:\\Control Panel\\Accessibility\\StickyKeys' -Force | Out-Null; New-ItemProperty -Path 'HKCU:\\Control Panel\\Accessibility\\StickyKeys' -Name Flags -PropertyType String -Value '{flags}' -Force | Out-Null";
        return RunPowerShellAsync(script);
    }

    public async Task<bool> GetHibernationEnabledAsync()
    {
        const string script = @"
$path = 'HKLM:\SYSTEM\CurrentControlSet\Control\Power'
$value = $null
if (Test-Path -LiteralPath $path -ErrorAction Stop) {
    $key = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($key.GetValueNames() -contains 'HibernateEnabled') { $value = $key.GetValue('HibernateEnabled') }
}
if ($null -eq $value) { 'False' }
elseif ($value -is [int] -and $value -in @(0, 1)) { $value -eq 1 }
else { throw 'Windows вернула некорректное значение HibernateEnabled.' }
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "гибернация");
    }

    public Task SetHibernationEnabledAsync(bool enabled) =>
        RunElevatedPowerShellAsync(enabled ? "powercfg.exe /hibernate on" : "powercfg.exe /hibernate off");

    public async Task RestartExplorerAsync()
    {
        var currentSession = Process.GetCurrentProcess().SessionId;

        static bool HasExplorerInSession(int sessionId)
        {
            var found = false;
            foreach (var process in Process.GetProcessesByName("explorer"))
            {
                try
                {
                    if (!process.HasExited && process.SessionId == sessionId)
                        found = true;
                }
                catch
                {
                }
                finally
                {
                    process.Dispose();
                }
            }
            return found;
        }

        var processes = Process.GetProcessesByName("explorer");
        foreach (var process in processes)
        {
            var shouldStop = false;
            try
            {
                shouldStop = !process.HasExited && process.SessionId == currentSession;
            }
            catch
            {
                shouldStop = false;
            }
            try
            {
                if (!shouldStop)
                    continue;
                process.Kill();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException("Не удалось корректно завершить Проводник. Перезапуск отменён: " + exception.Message, exception);
            }
            finally
            {
                process.Dispose();
            }
        }

        await Task.Delay(1500);
        if (!HasExplorerInSession(currentSession))
        {
            var explorerPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            if (!File.Exists(explorerPath))
                throw new FileNotFoundException("Не найден файл explorer.exe.", explorerPath);
            Process.Start(new ProcessStartInfo(explorerPath) { UseShellExecute = true });
        }

        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (HasExplorerInSession(currentSession))
                return;
            await Task.Delay(500);
        }
        throw new InvalidOperationException("Проводник не запустился после перезапуска. Запустите explorer.exe вручную.");
    }

    public Task RunSfcAsync() => RunElevatedPowerShellAsync("sfc.exe /scannow");

    public Task RunDismRestoreHealthAsync() => RunElevatedPowerShellAsync(
        "dism.exe /Online /Cleanup-Image /RestoreHealth");

    public async Task CleanupUserTempAsync()
    {
        const string script = @"
$tempPath = [System.IO.Path]::GetTempPath()
if (-not (Test-Path -LiteralPath $tempPath -PathType Container -ErrorAction Stop)) {
    throw 'Папка TEMP недоступна.'
}

$failures = [System.Collections.Generic.List[string]]::new()
$items = Get-ChildItem -LiteralPath $tempPath -Force -ErrorAction Stop
foreach ($item in $items) {
    try {
        Remove-Item -LiteralPath $item.FullName -Recurse -Force -ErrorAction Stop
    }
    catch {
        $failures.Add(('{0}: {1}' -f $item.Name, $_.Exception.Message))
    }
}

if ($failures.Count -gt 0) {
    $details = ($failures | Select-Object -First 5) -join '; '
    throw ('Не удалось удалить {0} объект(ов) TEMP. {1}' -f $failures.Count, $details)
}
";
        await RunPowerShellAsync(script);
    }


    private static string PipCacheDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "pip", "Cache");

    private static string ThumbnailCacheDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Windows", "Explorer");

    private static bool DirectoryExistsStrict(string directory)
    {
        try
        {
            var attributes = File.GetAttributes(directory);
            if ((attributes & FileAttributes.Directory) == 0)
                throw new IOException("Ожидался каталог: " + directory);
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static Task<long> GetDirectorySizeAsync(string directory, string searchPattern = "*") => Task.Run(() =>
    {
        if (!DirectoryExistsStrict(directory))
            return 0L;

        long total = 0;
        foreach (var file in Directory.EnumerateFiles(directory, searchPattern, SearchOption.AllDirectories))
            total = checked(total + new FileInfo(file).Length);
        return total;
    });

    public Task<long> GetPipCacheSizeAsync() => GetDirectorySizeAsync(PipCacheDirectory);

    public Task<long> GetThumbnailCacheSizeAsync() => GetDirectorySizeAsync(ThumbnailCacheDirectory, "thumbcache*.db");

    private static Task CleanDirectoryContentsAsync(string directory, string searchPattern = "*") => Task.Run(() =>
    {
        if (!DirectoryExistsStrict(directory))
            return;

        var failures = new List<string>();
        var files = Directory.EnumerateFiles(directory, searchPattern, SearchOption.AllDirectories).ToArray();
        foreach (var file in files)
        {
            try { File.Delete(file); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failures.Add(Path.GetFileName(file) + ": " + exception.Message);
            }
        }

        if (searchPattern == "*")
        {
            var subdirectories = Directory.EnumerateDirectories(directory, "*", SearchOption.AllDirectories)
                .OrderByDescending(path => path.Length).ToArray();
            foreach (var subdirectory in subdirectories)
            {
                try { Directory.Delete(subdirectory, false); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    failures.Add(Path.GetFileName(subdirectory) + ": " + exception.Message);
                }
            }
        }

        if (failures.Count > 0)
            throw new IOException("Не удалось удалить часть файлов кэша: " + string.Join("; ", failures.Take(5)));
    });

    public Task CleanPipCacheAsync() => CleanDirectoryContentsAsync(PipCacheDirectory);

    public Task CleanThumbnailCacheAsync() => CleanDirectoryContentsAsync(ThumbnailCacheDirectory, "thumbcache*.db");

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? rootPath, uint flags);

    public Task EmptyRecycleBinAsync() => Task.Run(() =>
    {
        const uint noConfirmation = 0x00000001;
        const uint noProgressUi = 0x00000002;
        const uint noSound = 0x00000004;
        var result = SHEmptyRecycleBin(IntPtr.Zero, null, noConfirmation | noProgressUi | noSound);
        if (result < 0)
            Marshal.ThrowExceptionForHR(result);
    });

    public async Task<string> CreateBatteryReportAsync()
    {
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (string.IsNullOrWhiteSpace(documents))
            throw new DirectoryNotFoundException("Не удалось определить папку «Документы».");

        var reportDirectory = Path.Combine(documents, "Assistant Reports");
        Directory.CreateDirectory(reportDirectory);
        var reportPath = Path.Combine(reportDirectory, "battery-report-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".html");
        var startInfo = new ProcessStartInfo
        {
            FileName = "powercfg.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("/batteryreport");
        startInfo.ArgumentList.Add("/output");
        startInfo.ArgumentList.Add(reportPath);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Не удалось запустить powercfg.exe.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        if (process.ExitCode != 0 || !File.Exists(reportPath) || new FileInfo(reportPath).Length == 0)
            throw new InvalidOperationException("powercfg не сформировал отчёт. " + (stderr + " " + stdout).Trim());
        return reportPath;
    }

    public Task<long> GetUserTempSizeAsync() => Task.Run(() =>
    {
        var tempPath = Path.GetTempPath();
        if (!Directory.Exists(tempPath))
            throw new DirectoryNotFoundException("Папка TEMP не найдена или недоступна.");

        long totalBytes = 0;
        var pending = new Stack<string>();
        pending.Push(tempPath);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            foreach (var file in Directory.EnumerateFiles(directory))
                totalBytes = checked(totalBytes + new FileInfo(file).Length);

            foreach (var child in Directory.EnumerateDirectories(directory))
                pending.Push(child);
        }

        return totalBytes;
    });


    private static async Task<string> RunPowerCfgAsync(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo { FileName = "powercfg.exe", UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Не удалось запустить powercfg.exe.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await outputTask;
        var error = await errorTask;
        if (process.ExitCode != 0) throw new InvalidOperationException(string.Join(" ", new[] { error, output }.Where(value => !string.IsNullOrWhiteSpace(value))).Trim());
        return output.Trim();
    }

    private static Guid ParsePowerCfgGuid(string output, string description)
    {
        var match = Regex.Match(output, @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
        return match.Success && Guid.TryParse(match.Value, out var value) ? value : throw new InvalidOperationException("Не удалось определить GUID: " + description + ".");
    }

    private static Guid? FindUltimatePerformanceGuid(string output)
    {
        foreach (var line in output.Split(new[] { "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.Contains("Ultimate Performance", StringComparison.OrdinalIgnoreCase) && !line.Contains("Максимальная производительность", StringComparison.OrdinalIgnoreCase)) continue;
            var match = Regex.Match(line, @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
            if (match.Success && Guid.TryParse(match.Value, out var value)) return value;
        }
        return null;
    }

    public async Task<UltimatePerformancePlanState> ReadUltimatePerformancePlanStateAsync()
    {
        var active = ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "активная схема");
        var target = FindUltimatePerformanceGuid(await RunPowerCfgAsync("/list"));
        return new UltimatePerformancePlanState(target.HasValue && active == target.Value, File.Exists(UltimatePerformanceBackupPath));
    }

    public async Task EnableUltimatePerformancePlanAsync()
    {
        if (File.Exists(UltimatePerformanceBackupPath)) throw new InvalidOperationException("Сначала восстановите предыдущую схему питания.");
        var previous = ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "активная схема");
        var target = FindUltimatePerformanceGuid(await RunPowerCfgAsync("/list"));
        if (!target.HasValue) target = ParsePowerCfgGuid(await RunPowerCfgAsync("/duplicatescheme", "e9a42b02-d5df-448d-aa00-03f14749eb61"), "созданная схема");
        if (target.Value == previous) return;
        Directory.CreateDirectory(Path.GetDirectoryName(UltimatePerformanceBackupPath)!);
        await File.WriteAllTextAsync(UltimatePerformanceBackupPath, previous.ToString("D"));
        try
        {
            await RunPowerCfgAsync("/setactive", target.Value.ToString("D"));
            if (ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "активная схема") != target.Value)
                throw new InvalidOperationException("Windows не подтвердила включение схемы максимальной производительности.");
        }
        catch (Exception applyException)
        {
            try
            {
                await RunPowerCfgAsync("/setactive", previous.ToString("D"));
                if (ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "восстановленная схема") != previous)
                    throw new InvalidOperationException("Исходная схема не восстановлена.");
                File.Delete(UltimatePerformanceBackupPath);
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException("Не удалось включить схему и подтвердить возврат предыдущей. Резервная копия сохранена.", applyException, rollbackException);
            }
            throw;
        }
    }

    public async Task RestorePreviousPowerPlanAsync()
    {
        if (!File.Exists(UltimatePerformanceBackupPath)) throw new InvalidOperationException("Резервная копия предыдущей схемы не найдена.");
        var value = (await File.ReadAllTextAsync(UltimatePerformanceBackupPath)).Trim();
        if (!Guid.TryParse(value, out var previous)) throw new InvalidOperationException("Резервная копия схемы повреждена.");
        await RunPowerCfgAsync("/setactive", previous.ToString("D"));
        if (ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "восстановленная схема") != previous)
            throw new InvalidOperationException("Windows не подтвердила восстановление предыдущей схемы.");
        File.Delete(UltimatePerformanceBackupPath);
    }

    public async Task<AdvancedBootOptionsState> ReadAdvancedBootOptionsStateAsync()
    {
        const string script = @"
$output = & bcdedit.exe /enum '{globalsettings}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($output -join ' ')) }
$match = [regex]::Match(($output -join [Environment]::NewLine), '(?im)^\s*advancedoptions\s+(Yes|No|true|false)\s*$')
if (-not $match.Success) { 'Absent' } else { $match.Groups[1].Value }
";
        var value = (await RunPowerShellAsync(script)).Trim();
        bool? enabled = value.Equals("Yes", StringComparison.OrdinalIgnoreCase) || value.Equals("true", StringComparison.OrdinalIgnoreCase) ? true :
            value.Equals("No", StringComparison.OrdinalIgnoreCase) || value.Equals("false", StringComparison.OrdinalIgnoreCase) ? false :
            value.Equals("Absent", StringComparison.OrdinalIgnoreCase) ? null :
            throw new InvalidOperationException("Не удалось распознать advancedoptions.");
        return new AdvancedBootOptionsState(enabled, File.Exists(AdvancedBootOptionsBackupPath));
    }

    private async Task ApplyAdvancedBootValueAsync(string value)
    {
        if (value is not ("Absent" or "Yes" or "No" or "true" or "false")) throw new InvalidOperationException("Недопустимое значение advancedoptions.");
        var script = value == "Absent"
            ? @"
$output = & bcdedit.exe /enum '{globalsettings}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($output -join ' ')) }
$match = [regex]::Match(($output -join [Environment]::NewLine), '(?im)^\s*advancedoptions\s+(Yes|No|true|false)\s*$')
if ($match.Success) {
    & bcdedit.exe /deletevalue '{globalsettings}' advancedoptions 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось удалить advancedoptions.' }
}
"
            : "$value = '" + value + @"'
& bcdedit.exe /set '{globalsettings}' advancedoptions $value 2>&1 | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'BCDEdit не смог изменить advancedoptions.' }
";
        await RunElevatedPowerShellAsync(script);
        var actual = await ReadAdvancedBootOptionsStateAsync();
        var expected = value == "Absent" ? (bool?)null : value == "Yes" || value == "true";
        if (actual.Enabled != expected) throw new InvalidOperationException("Windows не подтвердила advancedoptions.");
    }

    public async Task SetAdvancedBootOptionsAsync(bool enabled)
    {
        var previous = await ReadAdvancedBootOptionsStateAsync();
        var hadBackup = File.Exists(AdvancedBootOptionsBackupPath);
        if (!hadBackup)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(AdvancedBootOptionsBackupPath)!);
            await File.WriteAllTextAsync(AdvancedBootOptionsBackupPath, previous.Enabled switch { true => "Yes", false => "No", null => "Absent" });
        }
        try { await ApplyAdvancedBootValueAsync(enabled ? "Yes" : "No"); }
        catch (OperationCanceledException)
        {
            if (!hadBackup && File.Exists(AdvancedBootOptionsBackupPath))
                File.Delete(AdvancedBootOptionsBackupPath);
            throw;
        }
        catch (Exception applyException)
        {
            try
            {
                var rollbackValue = previous.Enabled switch { true => "Yes", false => "No", null => "Absent" };
                await ApplyAdvancedBootValueAsync(rollbackValue);
                if (!hadBackup && File.Exists(AdvancedBootOptionsBackupPath))
                    File.Delete(AdvancedBootOptionsBackupPath);
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException("Не удалось изменить advancedoptions и подтвердить возврат состояния до операции. Резервная копия сохранена.", applyException, rollbackException);
            }
            throw;
        }
    }

    public async Task RestoreAdvancedBootOptionsAsync()
    {
        if (!File.Exists(AdvancedBootOptionsBackupPath)) throw new InvalidOperationException("Резервная копия advancedoptions не найдена.");
        var saved = (await File.ReadAllTextAsync(AdvancedBootOptionsBackupPath)).Trim();
        await ApplyAdvancedBootValueAsync(saved);
        File.Delete(AdvancedBootOptionsBackupPath);
    }

    public async Task<WindowsPerformanceSnapshot> ReadPerformanceSnapshotAsync()
    {
        const string script = @"
function Read-Index($subgroup, $setting) {
  $query = & powercfg.exe /query SCHEME_CURRENT $subgroup $setting 2>&1
  if ($LASTEXITCODE -ne 0) { throw ('powercfg /query failed: ' + ($query -join ' ')) }
  $text = $query -join ' '
  $indexes = [regex]::Matches($text, '0x([0-9a-fA-F]+)')
  if ($indexes.Count -lt 2) {
    throw ('Could not parse AC/DC indexes from powercfg output: ' + $text)
  }
  $ac = $indexes[$indexes.Count - 2].Groups[1].Value
  $dc = $indexes[$indexes.Count - 1].Groups[1].Value
  return @([Convert]::ToInt64($ac, 16), [Convert]::ToInt64($dc, 16))
}
$processor = Read-Index '54533251-82be-4824-96c1-47b60b740d00' 'bc5038f7-23e0-4960-96da-33abaf5935ec'
$sleep = Read-Index '238c9fa8-0aad-41ed-83f4-97be242c8f20' '29f6c1db-86da-48c5-9fdb-f2b67b1f44da'
$display = Read-Index '7516b95f-f776-4464-8c53-06167f40cc99' '3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e'
'{0}|{1}|{2}|{3}|{4}|{5}' -f $processor[0],$processor[1],$sleep[0],$sleep[1],$display[0],$display[1]
";
        var output = (await RunPowerShellAsync(script)).Trim();
        var values = output.Split('|');
        if (values.Length != 6 || values.Any(value => !int.TryParse(value, out _)))
            throw new InvalidOperationException("Не удалось прочитать все параметры активной схемы электропитания.");

        var numbers = values.Select(value => int.Parse(value, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        if (numbers[0] is < 1 or > 100 || numbers[1] is < 1 or > 100 ||
            numbers.Skip(2).Any(value => value < 0))
            throw new InvalidOperationException("Windows вернула некорректные значения схемы электропитания.");

        return new WindowsPerformanceSnapshot(numbers[0], numbers[1], numbers[2], numbers[3],
            numbers[4], numbers[5], File.Exists(PowerTimerBackupPath));
    }

    public async Task SetProcessorLimitAsync(int percent)
    {
        if (percent is < 10 or > 100)
            throw new ArgumentOutOfRangeException(nameof(percent), "Процент должен быть от 10 до 100.");

        var before = await ReadPerformanceSnapshotAsync();
        try
        {
            await SetProcessorLimitValuesAsync(percent, percent);
            var actual = await ReadPerformanceSnapshotAsync();
            if (actual.ProcessorAcPercent != percent || actual.ProcessorDcPercent != percent)
                throw new InvalidOperationException("Windows не подтвердила новое ограничение процессора для обоих режимов питания.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception applyException)
        {
            try
            {
                await SetProcessorLimitValuesAsync(before.ProcessorAcPercent, before.ProcessorDcPercent);
                var restored = await ReadPerformanceSnapshotAsync();
                if (restored.ProcessorAcPercent != before.ProcessorAcPercent ||
                    restored.ProcessorDcPercent != before.ProcessorDcPercent)
                    throw new InvalidOperationException("Windows не подтвердила восстановление исходных ограничений процессора.");
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Не удалось применить ограничение процессора, а автоматическое восстановление исходных значений не подтверждено.",
                    applyException, rollbackException);
            }

            throw;
        }
    }

    private static Task SetProcessorLimitValuesAsync(int acPercent, int dcPercent)
    {
        if (acPercent is < 1 or > 100 || dcPercent is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(acPercent), "Исходные значения процессора вне допустимого диапазона.");

        const string subgroup = "54533251-82be-4824-96c1-47b60b740d00";
        const string setting = "bc5038f7-23e0-4960-96da-33abaf5935ec";
        var ac = acPercent.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var dc = dcPercent.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return RunElevatedPowerShellAsync(
            $"powercfg.exe /setacvalueindex SCHEME_CURRENT {subgroup} {setting} {ac}; " +
            $"if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось задать ограничение процессора для сети.' }}; " +
            $"powercfg.exe /setdcvalueindex SCHEME_CURRENT {subgroup} {setting} {dc}; " +
            $"if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось задать ограничение процессора для батареи.' }}; " +
            "powercfg.exe /setactive SCHEME_CURRENT; if ($LASTEXITCODE -ne 0) { throw 'Не удалось активировать схему электропитания.' }");
    }

    public async Task DisablePowerTimersAsync()
    {
        var current = await ReadPerformanceSnapshotAsync();
        if (current.AllPowerTimersDisabled)
            return;

        var directory = Path.GetDirectoryName(PowerTimerBackupPath)!;
        Directory.CreateDirectory(directory);
        var backup = new[]
        {
            current.SleepAcSeconds, current.SleepDcSeconds,
            current.DisplayAcSeconds, current.DisplayDcSeconds
        };
        var tempPath = PowerTimerBackupPath + ".tmp";
        await File.WriteAllTextAsync(tempPath, JsonSerializer.Serialize(backup));
        File.Move(tempPath, PowerTimerBackupPath, true);

        try
        {
            await SetPowerTimersAsync(0, 0, 0, 0);
            var applied = await ReadPerformanceSnapshotAsync();
            if (!applied.AllPowerTimersDisabled)
                throw new InvalidOperationException("Windows не подтвердила отключение всех таймеров сна и дисплея.");
        }
        catch (OperationCanceledException)
        {
            try { File.Delete(PowerTimerBackupPath); } catch (IOException) { }
            throw;
        }
        catch (Exception applyException)
        {
            try
            {
                await SetPowerTimersAsync(
                    current.SleepAcSeconds, current.SleepDcSeconds,
                    current.DisplayAcSeconds, current.DisplayDcSeconds);
                var restored = await ReadPerformanceSnapshotAsync();
                if (restored.SleepAcSeconds != current.SleepAcSeconds ||
                    restored.SleepDcSeconds != current.SleepDcSeconds ||
                    restored.DisplayAcSeconds != current.DisplayAcSeconds ||
                    restored.DisplayDcSeconds != current.DisplayDcSeconds)
                    throw new InvalidOperationException("Windows не подтвердила возврат исходных таймеров.");
                File.Delete(PowerTimerBackupPath);
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Не удалось отключить таймеры, а автоматический откат не подтверждён. Файл резервной копии сохранён: " +
                    PowerTimerBackupPath, applyException, rollbackException);
            }

            throw;
        }
    }

    public async Task RestorePowerTimersAsync()
    {
        if (!File.Exists(PowerTimerBackupPath))
            throw new InvalidOperationException("Assistant не сохранял исходные таймеры. Чтобы не подменять ваши настройки значениями по умолчанию, автоматическое восстановление отменено.");

        var backup = JsonSerializer.Deserialize<int[]>(await File.ReadAllTextAsync(PowerTimerBackupPath));
        if (backup is not { Length: 4 } || backup.Any(value => value < 0))
            throw new InvalidOperationException("Файл сохранённых таймеров повреждён. Исходные значения не применены.");

        var before = await ReadPerformanceSnapshotAsync();
        try
        {
            await SetPowerTimersAsync(backup[0], backup[1], backup[2], backup[3]);
            var actual = await ReadPerformanceSnapshotAsync();
            if (actual.SleepAcSeconds != backup[0] || actual.SleepDcSeconds != backup[1] ||
                actual.DisplayAcSeconds != backup[2] || actual.DisplayDcSeconds != backup[3])
                throw new InvalidOperationException("Windows не подтвердила восстановление всех сохранённых таймеров.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception applyException)
        {
            try
            {
                await SetPowerTimersAsync(
                    before.SleepAcSeconds, before.SleepDcSeconds,
                    before.DisplayAcSeconds, before.DisplayDcSeconds);
                var restored = await ReadPerformanceSnapshotAsync();
                if (restored.SleepAcSeconds != before.SleepAcSeconds ||
                    restored.SleepDcSeconds != before.SleepDcSeconds ||
                    restored.DisplayAcSeconds != before.DisplayAcSeconds ||
                    restored.DisplayDcSeconds != before.DisplayDcSeconds)
                    throw new InvalidOperationException("Windows не подтвердила возврат параметров, существовавших до восстановления.");
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Не удалось восстановить сохранённые таймеры, а возврат предыдущего состояния также не подтверждён. Резервная копия сохранена: " +
                    PowerTimerBackupPath, applyException, rollbackException);
            }

            throw;
        }

        File.Delete(PowerTimerBackupPath);
    }

    private static Task SetPowerTimersAsync(int sleepAc, int sleepDc, int displayAc, int displayDc)
    {
        const string sleepGroup = "238c9fa8-0aad-41ed-83f4-97be242c8f20";
        const string sleepSetting = "29f6c1db-86da-48c5-9fdb-f2b67b1f44da";
        const string displayGroup = "7516b95f-f776-4464-8c53-06167f40cc99";
        const string displaySetting = "3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e";
        return RunElevatedPowerShellAsync(
            $"powercfg.exe /setacvalueindex SCHEME_CURRENT {sleepGroup} {sleepSetting} {sleepAc}; if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось изменить таймер сна для сети.' }}; " +
            $"powercfg.exe /setdcvalueindex SCHEME_CURRENT {sleepGroup} {sleepSetting} {sleepDc}; if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось изменить таймер сна для батареи.' }}; " +
            $"powercfg.exe /setacvalueindex SCHEME_CURRENT {displayGroup} {displaySetting} {displayAc}; if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось изменить таймер дисплея для сети.' }}; " +
            $"powercfg.exe /setdcvalueindex SCHEME_CURRENT {displayGroup} {displaySetting} {displayDc}; if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось изменить таймер дисплея для батареи.' }}; " +
            "powercfg.exe /setactive SCHEME_CURRENT; if ($LASTEXITCODE -ne 0) { throw 'Не удалось активировать схему электропитания.' }");
    }
    public Task InstallLocalGroupPolicyEditorAsync() => RunElevatedPowerShellAsync(@"
$gpedit = Join-Path $env:SystemRoot 'System32\gpedit.msc'
if (Test-Path -LiteralPath $gpedit -ErrorAction Stop) { return }
$packageRoot = Join-Path $env:SystemRoot 'servicing\Packages'
$extensions = @(Get-ChildItem -LiteralPath $packageRoot -Filter 'Microsoft-Windows-GroupPolicy-ClientExtensions-Package~3*.mum' -File -ErrorAction Stop)
$tools = @(Get-ChildItem -LiteralPath $packageRoot -Filter 'Microsoft-Windows-GroupPolicy-ClientTools-Package~3*.mum' -File -ErrorAction Stop)
$packages = @($extensions + $tools)
if ($packages.Count -eq 0) { throw 'В локальном хранилище Windows не найдены пакеты редактора групповой политики.' }
$restartRequired = $false
$installedPackages = @()
foreach ($item in $packages) {
    & dism.exe /Online /Add-Package ('/PackagePath:' + $item.FullName) /NoRestart
    $code = $LASTEXITCODE
    if ($code -eq 0) {
        $installedPackages += $item.Name
    } elseif ($code -eq 3010) {
        $installedPackages += $item.Name
        $restartRequired = $true
    } else {
        $partial = if ($installedPackages.Count -gt 0) {
            ' Уже установлены пакеты: ' + ($installedPackages -join ', ') + '. Система находится в частично изменённом состоянии; проверьте компоненты после перезагрузки.'
        } else { '' }
        throw ('DISM не смог установить пакет ' + $item.Name + '. Код: ' + $code + '.' + $partial)
    }
}
if (-not (Test-Path -LiteralPath $gpedit -ErrorAction Stop) -and -not $restartRequired) { throw 'DISM завершился, но gpedit.msc не появился.' }
if ($restartRequired) { exit 3010 }
");

    public Task<bool> GetDirectPlayEnabledAsync()
    {
        using var searcher = new ManagementObjectSearcher(
            "SELECT InstallState FROM Win32_OptionalFeature WHERE Name='DirectPlay'");
        using var features = searcher.Get();
        foreach (ManagementObject feature in features)
        {
            using (feature)
                return Task.FromResult(Convert.ToInt32(feature["InstallState"] ?? 0) == 1);
        }

        return Task.FromResult(false);
    }

    public Task InstallDirectPlayAsync() => RunElevatedPowerShellAsync(@"
$result = Enable-WindowsOptionalFeature -Online -FeatureName DirectPlay -All -NoRestart -ErrorAction Stop
$state = [string](Get-WindowsOptionalFeature -Online -FeatureName DirectPlay -ErrorAction Stop).State
if ($state -eq 'EnablePending') { exit 3010 }
if ($state -ne 'Enabled') { throw ('DirectPlay не включён. Состояние: ' + $state) }
");

    public Task InstallNetFx3Async() => RunElevatedPowerShellAsync(@"
$result = Enable-WindowsOptionalFeature -Online -FeatureName NetFx3 -All -NoRestart -ErrorAction Stop
$state = [string](Get-WindowsOptionalFeature -Online -FeatureName NetFx3 -ErrorAction Stop).State
if ($state -eq 'EnablePending') { exit 3010 }
if ($state -ne 'Enabled') { throw ('.NET Framework 3.5 не включён. Состояние: ' + $state) }
");

    public Task EnablePhotoViewerAsync() => RunElevatedPowerShellAsync(@"
$applicationKey = 'HKLM:\SOFTWARE\Classes\Applications\photoviewer.dll\shell\open'
$commandKey = Join-Path $applicationKey 'command'
New-Item -Path $applicationKey -Force -ErrorAction Stop | Out-Null
New-ItemProperty -LiteralPath $applicationKey -Name 'MuiVerb' -Value '@photoviewer.dll,-3043' -PropertyType String -Force -ErrorAction Stop | Out-Null
New-Item -Path $commandKey -Force -ErrorAction Stop | Out-Null
$command = '%SystemRoot%\System32\rundll32.exe ""%ProgramFiles%\Windows Photo Viewer\PhotoViewer.dll"", ImageView_Fullscreen %1'
$commandRegistryKey = Get-Item -LiteralPath $commandKey -ErrorAction Stop
$commandRegistryKey.SetValue('', $command, [Microsoft.Win32.RegistryValueKind]::ExpandString)
$actualCommand = $commandRegistryKey.GetValue('', $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
$actualKind = $commandRegistryKey.GetValueKind('')
if ($actualCommand -ne $command -or $actualKind -ne [Microsoft.Win32.RegistryValueKind]::ExpandString) {
  throw 'Не удалось зарегистрировать команду запуска Windows Photo Viewer.'
}

$base = 'HKLM:\SOFTWARE\Microsoft\Windows Photo Viewer\Capabilities\FileAssociations'
New-Item -Path $base -Force -ErrorAction Stop | Out-Null
$extensions = @('.jpg','.jpeg','.png','.bmp','.gif','.tif','.tiff')
foreach ($extension in $extensions) {
  New-ItemProperty -LiteralPath $base -Name $extension -Value 'PhotoViewer.FileAssoc.Tiff' -PropertyType String -Force -ErrorAction Stop | Out-Null
}
$missing = @()
$associationKey = Get-Item -LiteralPath $base -ErrorAction Stop
foreach ($extension in $extensions) {
  if ($associationKey.GetValueNames() -notcontains $extension) {
    $missing += $extension
    continue
  }
  $actual = $associationKey.GetValue($extension)
  if ($actual -ne 'PhotoViewer.FileAssoc.Tiff') { $missing += $extension }
}
if ($missing.Count -gt 0) { throw ('Не удалось зарегистрировать расширения: ' + ($missing -join ', ')) }
");

    public Task EnablePowerShellScriptsAsync() => RunPowerShellAsync(@"
Set-ExecutionPolicy -Scope CurrentUser -ExecutionPolicy RemoteSigned -Force
$userPolicy = Get-ExecutionPolicy -Scope CurrentUser
$effectivePolicy = Get-ExecutionPolicy
if ($userPolicy -ne 'RemoteSigned') {
    throw ('Не удалось установить ExecutionPolicy для текущего пользователя. Текущее значение: ' + $userPolicy)
}
if ($effectivePolicy -notin @('RemoteSigned', 'Unrestricted', 'Bypass')) {
    throw ('Политика PowerShell более высокого приоритета блокирует запуск неподписанных сценариев. Эффективная политика: ' + $effectivePolicy)
}
");

    public async Task DisableXboxDvrAsync()
    {
        static (bool Exists, object? Value, RegistryValueKind Kind) ReadUserValue(string subKeyPath, string valueName)
        {
            using var key = Registry.CurrentUser.OpenSubKey(subKeyPath, writable: false);
            if (key is null || !key.GetValueNames().Contains(valueName, StringComparer.OrdinalIgnoreCase))
                return (false, null, RegistryValueKind.DWord);
            return (true, key.GetValue(valueName), key.GetValueKind(valueName));
        }

        static void RestoreUserValue(string subKeyPath, string valueName, (bool Exists, object? Value, RegistryValueKind Kind) previous)
        {
            using var key = Registry.CurrentUser.CreateSubKey(subKeyPath, writable: true)
                ?? throw new InvalidOperationException("Не удалось открыть пользовательский раздел реестра для отката.");
            if (previous.Exists)
                key.SetValue(valueName, previous.Value!, previous.Kind);
            else
                key.DeleteValue(valueName, throwOnMissingValue: false);
        }

        const string gameConfigPath = @"System\GameConfigStore";
        const string gameDvrPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR";
        var previousGameDvrEnabled = ReadUserValue(gameConfigPath, "GameDVR_Enabled");
        var previousAppCaptureEnabled = ReadUserValue(gameDvrPath, "AppCaptureEnabled");

        try
        {
            // Apply per-user settings in the interactive user's hive before requesting elevation.
            await RunPowerShellAsync(@"
$gameConfig = 'HKCU:\System\GameConfigStore'
$gameDvr = 'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR'
New-Item -Path $gameConfig -Force -ErrorAction Stop | Out-Null
New-Item -Path $gameDvr -Force -ErrorAction Stop | Out-Null
New-ItemProperty -LiteralPath $gameConfig -Name 'GameDVR_Enabled' -Value 0 -PropertyType DWord -Force -ErrorAction Stop | Out-Null
New-ItemProperty -LiteralPath $gameDvr -Name 'AppCaptureEnabled' -Value 0 -PropertyType DWord -Force -ErrorAction Stop | Out-Null
$a = (Get-ItemProperty -LiteralPath $gameConfig -Name 'GameDVR_Enabled' -ErrorAction Stop).GameDVR_Enabled
$b = (Get-ItemProperty -LiteralPath $gameDvr -Name 'AppCaptureEnabled' -ErrorAction Stop).AppCaptureEnabled
if ($a -ne 0 -or $b -ne 0) { throw 'Windows не подтвердила отключение Game DVR для текущего пользователя.' }
");

            await RunElevatedPowerShellAsync(@"
$gameDvrPolicy = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\GameDVR'
$keyExisted = Test-Path -LiteralPath $gameDvrPolicy -ErrorAction Stop
$previousKey = if ($keyExisted) { Get-Item -LiteralPath $gameDvrPolicy -ErrorAction Stop } else { $null }
$hadValue = $keyExisted -and $previousKey.GetValueNames() -contains 'AllowGameDVR'
$previousValue = if ($hadValue) { $previousKey.GetValue('AllowGameDVR') } else { $null }
$previousKind = if ($hadValue) { $previousKey.GetValueKind('AllowGameDVR') } else { [Microsoft.Win32.RegistryValueKind]::DWord }
try {
    New-Item -Path $gameDvrPolicy -Force -ErrorAction Stop | Out-Null
    New-ItemProperty -LiteralPath $gameDvrPolicy -Name 'AllowGameDVR' -Value 0 -PropertyType DWord -Force -ErrorAction Stop | Out-Null
    $actual = (Get-ItemProperty -LiteralPath $gameDvrPolicy -Name 'AllowGameDVR' -ErrorAction Stop).AllowGameDVR
    if ($actual -ne 0) { throw 'Windows не подтвердила отключение Game DVR в системной политике.' }
}
catch {
    $applyError = $_.Exception.Message
    try {
        if ($hadValue) {
            $restoreKey = Get-Item -LiteralPath $gameDvrPolicy -ErrorAction Stop
            $restoreKey.SetValue('AllowGameDVR', $previousValue, $previousKind)
        } else {
            Remove-ItemProperty -LiteralPath $gameDvrPolicy -Name 'AllowGameDVR' -ErrorAction SilentlyContinue
        }
        $verifyKey = Get-Item -LiteralPath $gameDvrPolicy -ErrorAction Stop
        $valueStillExists = $verifyKey.GetValueNames() -contains 'AllowGameDVR'
        if ($hadValue) {
            if (-not $valueStillExists -or $verifyKey.GetValue('AllowGameDVR') -ne $previousValue -or $verifyKey.GetValueKind('AllowGameDVR') -ne $previousKind) {
                throw 'Исходное значение системной политики Game DVR не восстановлено.'
            }
        } elseif ($valueStillExists) {
            throw 'Временная системная политика Game DVR осталась после отката.'
        }
    }
    catch {
        throw ('Не удалось применить системную политику Game DVR: ' + $applyError + '. Не удалось вернуть исходное значение: ' + $_.Exception.Message)
    }
    throw $applyError
}
");
        }
        catch (Exception applyException)
        {
            try
            {
                RestoreUserValue(gameConfigPath, "GameDVR_Enabled", previousGameDvrEnabled);
                RestoreUserValue(gameDvrPath, "AppCaptureEnabled", previousAppCaptureEnabled);
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Отключение Game DVR завершилось ошибкой; пользовательские параметры не удалось полностью вернуть. Проверьте GameDVR_Enabled и AppCaptureEnabled в HKCU.",
                    applyException,
                    rollbackException);
            }

            throw;
        }
    }

    private static string HyperVForceDisableBackupPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "WindowsSettings", "hyperv-force-disable-backup.json");

    public bool HasHyperVForceDisableBackup() => File.Exists(HyperVForceDisableBackupPath);

    public async Task ForceDisableHyperVAsync()
    {
        if (File.Exists(HyperVForceDisableBackupPath))
            throw new InvalidOperationException("Исходное значение BCD уже сохранено. Сначала восстановите его.");

        var backupPath = HyperVForceDisableBackupPath.Replace("'", "''");
        var script = "$backupPath = '" + backupPath + @"'
if (Test-Path -LiteralPath $backupPath) { throw 'Резервная копия BCD уже существует.' }
$bcdBeforeOutput = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD до изменения: ' + ($bcdBeforeOutput -join ' ')) }
$bcdBeforeText = $bcdBeforeOutput -join [Environment]::NewLine
$bcdBeforeMatch = [regex]::Match($bcdBeforeText, '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
$bcdHadExplicitValue = $bcdBeforeMatch.Success
$bcdPreviousValue = if ($bcdHadExplicitValue) { $bcdBeforeMatch.Groups[1].Value } else { $null }
$document = [pscustomobject]@{
    BcdHadExplicitValue = $bcdHadExplicitValue
    BcdPreviousValue = $bcdPreviousValue
}
New-Item -ItemType Directory -Path (Split-Path -Parent $backupPath) -Force -ErrorAction Stop | Out-Null
ConvertTo-Json -InputObject $document -Depth 3 | Set-Content -LiteralPath $backupPath -Encoding UTF8 -ErrorAction Stop
try {
    & bcdedit.exe /set '{current}' hypervisorlaunchtype Off
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось установить hypervisorlaunchtype Off в BCD.' }

    $verifyOutput = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD после изменения: ' + ($verifyOutput -join ' ')) }
    $verifyMatch = [regex]::Match(($verifyOutput -join [Environment]::NewLine), '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
    if (-not $verifyMatch.Success -or $verifyMatch.Groups[1].Value -ne 'Off') {
        throw 'Windows не подтвердила hypervisorlaunchtype Off.'
    }
}
catch {
    $applyError = $_.Exception.Message
    try {
        if ($bcdHadExplicitValue) {
            & bcdedit.exe /set '{current}' hypervisorlaunchtype ([string]$bcdPreviousValue)
            if ($LASTEXITCODE -ne 0) { throw 'Не удалось вернуть прежнее значение hypervisorlaunchtype.' }
        }
        else {
            & bcdedit.exe /deletevalue '{current}' hypervisorlaunchtype 2>$null
            if ($LASTEXITCODE -notin @(0, 1)) { throw 'Не удалось удалить временный hypervisorlaunchtype.' }
        }

        $rollbackOutput = & bcdedit.exe /enum '{current}' 2>&1
        if ($LASTEXITCODE -ne 0) { throw 'Не удалось проверить восстановленный BCD.' }
        $rollbackMatch = [regex]::Match(($rollbackOutput -join [Environment]::NewLine), '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
        if ($bcdHadExplicitValue) {
            if (-not $rollbackMatch.Success -or $rollbackMatch.Groups[1].Value -ne [string]$bcdPreviousValue) {
                throw 'Исходное значение hypervisorlaunchtype не подтверждено.'
            }
        }
        elseif ($rollbackMatch.Success) {
            throw 'Временный hypervisorlaunchtype остался в BCD.'
        }
        Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
    }
    catch {
        throw ('Отключение запуска гипервизора не выполнено: ' + $applyError +
            '. Ошибка восстановления BCD: ' + $_.Exception.Message + '. Резервная копия сохранена.')
    }
    throw ('Отключение запуска гипервизора отменено; исходный BCD восстановлен. Причина: ' + $applyError)
}
";
        await RunElevatedPowerShellAsync(script);
        if (!File.Exists(HyperVForceDisableBackupPath))
            throw new InvalidOperationException("Резервная копия BCD не найдена после изменения.");
    }

    public async Task RestoreHyperVStartupAsync()
    {
        if (!File.Exists(HyperVForceDisableBackupPath))
        {
            await RunElevatedPowerShellAsync(@"
$output = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD перед восстановлением: ' + ($output -join ' ')) }
if ($output | Where-Object { $_ -match '^\s*hypervisorlaunchtype\s+' }) {
    & bcdedit.exe /deletevalue '{current}' hypervisorlaunchtype
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось восстановить стандартное значение hypervisorlaunchtype.' }
}
$verify = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD после восстановления: ' + ($verify -join ' ')) }
if ($verify | Where-Object { $_ -match '^\s*hypervisorlaunchtype\s+' }) {
    throw 'Параметр hypervisorlaunchtype всё ещё присутствует в BCD.'
}
");
            return;
        }

        var backupPath = HyperVForceDisableBackupPath.Replace("'", "''");
        var script = "$backupPath = '" + backupPath + @"'
$document = Get-Content -LiteralPath $backupPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop

# Backward compatibility: older Assistant versions also changed the optional feature.
if ($document.PSObject.Properties.Name -contains 'FeatureState') {
    $currentFeature = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
    if ($currentFeature -in @('EnablePending', 'DisablePending')) {
        throw 'Сначала перезагрузите Windows, чтобы завершить прежнее изменение компонента Hyper-V.'
    }
    switch ([string]$document.FeatureState) {
        'Enabled' {
            if ($currentFeature -ne 'Enabled') {
                Enable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -All -NoRestart -ErrorAction Stop | Out-Null
            }
        }
        'Disabled' {
            if ($currentFeature -eq 'DisabledWithPayloadRemoved') {
                throw 'Hyper-V payload был удалён после создания резервной копии; для точного восстановления нужен исходный источник компонентов Windows.'
            }
            if ($currentFeature -ne 'Disabled') {
                Disable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -NoRestart -ErrorAction Stop | Out-Null
            }
        }
        'DisabledWithPayloadRemoved' {
            if ($currentFeature -ne 'DisabledWithPayloadRemoved') {
                Disable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -Remove -NoRestart -ErrorAction Stop | Out-Null
            }
        }
        default { throw ('Неизвестное сохранённое состояние Hyper-V: ' + $document.FeatureState) }
    }
    $featureAfter = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
    if ($featureAfter -in @('EnablePending', 'DisablePending')) { exit 3010 }
    if ($featureAfter -ne [string]$document.FeatureState) {
        throw ('Не восстановлено прежнее состояние компонента Hyper-V: ' + $featureAfter)
    }
}

$bcdOutput = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD перед восстановлением: ' + ($bcdOutput -join ' ')) }
$bcdText = $bcdOutput -join [Environment]::NewLine
$bcdMatch = [regex]::Match($bcdText, '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
if ($document.BcdHadExplicitValue) {
    & bcdedit.exe /set '{current}' hypervisorlaunchtype ([string]$document.BcdPreviousValue)
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось восстановить прежнее значение hypervisorlaunchtype.' }
}
elseif ($bcdMatch.Success) {
    & bcdedit.exe /deletevalue '{current}' hypervisorlaunchtype
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось удалить hypervisorlaunchtype.' }
}
$verifyOutput = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD после восстановления: ' + ($verifyOutput -join ' ')) }
$verifyMatch = [regex]::Match(($verifyOutput -join [Environment]::NewLine), '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
if ($document.BcdHadExplicitValue) {
    if (-not $verifyMatch.Success -or $verifyMatch.Groups[1].Value -ne [string]$document.BcdPreviousValue) {
        throw 'Исходное значение hypervisorlaunchtype не подтверждено.'
    }
}
elseif ($verifyMatch.Success) {
    throw 'Параметр hypervisorlaunchtype остался в BCD после восстановления.'
}
Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
";
        await RunElevatedPowerShellAsync(script);
        if (File.Exists(HyperVForceDisableBackupPath))
            throw new InvalidOperationException("Резервная копия BCD не удалена после восстановления.");
    }

    public Task CleanupWinSxsAsync() => RunElevatedPowerShellAsync(
        "dism.exe /Online /Cleanup-Image /StartComponentCleanup");

    public Task CleanupWinSxsResetBaseAsync() => RunElevatedPowerShellAsync(
        "dism.exe /Online /Cleanup-Image /StartComponentCleanup /ResetBase");

    private static string PagingFileBackupPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "paging-file-backup.json");

    public bool HasPagingFileBackup => File.Exists(PagingFileBackupPath);

    public async Task<string> ReadPagingFileStateAsync()
    {
        var output = await RunPowerShellAsync(@"
$computer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
$settings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
if ($computer.AutomaticManagedPagefile) { 'AUTOMATIC' }
elseif ($settings.Count -eq 0) { 'DISABLED' }
else { 'CUSTOM' }
");
        return output.Trim();
    }

    public Task DisablePagingFileAsync()
    {
        var backupPath = PagingFileBackupPath.Replace("'", "''");
        var script = @"
$backupPath = '" + backupPath + @"'
$directory = Split-Path -Parent $backupPath
New-Item -ItemType Directory -Path $directory -Force -ErrorAction Stop | Out-Null
if (Test-Path -LiteralPath $backupPath -ErrorAction Stop) {
    throw 'Резервная копия уже существует. Сначала восстановите исходную конфигурацию.'
}
$computer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
$settings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
$backup = [pscustomobject]@{
    AutomaticManagedPagefile = [bool]$computer.AutomaticManagedPagefile
    Settings = @($settings | ForEach-Object {
        [pscustomobject]@{ Name = [string]$_.Name; InitialSize = [uint32]$_.InitialSize; MaximumSize = [uint32]$_.MaximumSize }
    })
}
$backup | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $backupPath -Encoding UTF8 -ErrorAction Stop
try {
    Set-CimInstance -InputObject $computer -Property @{ AutomaticManagedPagefile = $false } -ErrorAction Stop | Out-Null
    $currentSettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
    foreach ($setting in $currentSettings) { Remove-CimInstance -InputObject $setting -ErrorAction Stop }
    $verifyComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
    $verifySettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
    if ($verifyComputer.AutomaticManagedPagefile -or $verifySettings.Count -ne 0) {
        throw 'Windows не подтвердила отключение файла подкачки.'
    }
}
catch {
    $applyError = $_.Exception.Message
    try {
        $restoreComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
        $existing = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
        foreach ($item in $existing) { Remove-CimInstance -InputObject $item -ErrorAction Stop }
        if ([bool]$backup.AutomaticManagedPagefile) {
            Set-CimInstance -InputObject $restoreComputer -Property @{ AutomaticManagedPagefile = $true } -ErrorAction Stop | Out-Null
        }
        else {
            Set-CimInstance -InputObject $restoreComputer -Property @{ AutomaticManagedPagefile = $false } -ErrorAction Stop | Out-Null
            foreach ($item in @($backup.Settings)) {
                New-CimInstance -ClassName Win32_PageFileSetting -Namespace root/cimv2 -Property @{
                    Name = [string]$item.Name; InitialSize = [uint32]$item.InitialSize; MaximumSize = [uint32]$item.MaximumSize
                } -ErrorAction Stop | Out-Null
            }
        }
        $restoredComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
        $restoredSettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
        if ([bool]$restoredComputer.AutomaticManagedPagefile -ne [bool]$backup.AutomaticManagedPagefile -or $restoredSettings.Count -ne @($backup.Settings).Count) {
            throw 'Проверка отката не совпала с резервной копией.'
        }
        Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
    }
    catch {
        throw ($applyError + ' Автоматический откат не завершился: ' + $_.Exception.Message + '. Резервная копия сохранена: ' + $backupPath)
    }
    throw ('Отключение отменено; исходная конфигурация восстановлена. Причина: ' + $applyError)
}
exit 3010
";
        return RunElevatedPowerShellAsync(script);
    }

    public Task RestorePagingFileAsync()
    {
        var backupPath = PagingFileBackupPath.Replace("'", "''");
        var script = @"
$backupPath = '" + backupPath + @"'
if (-not (Test-Path -LiteralPath $backupPath -ErrorAction Stop)) {
    throw 'Резервная копия файла подкачки не найдена. Нечего восстанавливать.'
}
$backup = Get-Content -LiteralPath $backupPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
$computer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
$currentSettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
$currentSnapshot = [pscustomobject]@{
    AutomaticManagedPagefile = [bool]$computer.AutomaticManagedPagefile
    Settings = @($currentSettings | ForEach-Object {
        [pscustomobject]@{ Name = [string]$_.Name; InitialSize = [uint32]$_.InitialSize; MaximumSize = [uint32]$_.MaximumSize }
    })
}
try {
    foreach ($item in $currentSettings) { Remove-CimInstance -InputObject $item -ErrorAction Stop }
    if ([bool]$backup.AutomaticManagedPagefile) {
        Set-CimInstance -InputObject $computer -Property @{ AutomaticManagedPagefile = $true } -ErrorAction Stop | Out-Null
    }
    else {
        Set-CimInstance -InputObject $computer -Property @{ AutomaticManagedPagefile = $false } -ErrorAction Stop | Out-Null
        foreach ($item in @($backup.Settings)) {
            New-CimInstance -ClassName Win32_PageFileSetting -Namespace root/cimv2 -Property @{
                Name = [string]$item.Name; InitialSize = [uint32]$item.InitialSize; MaximumSize = [uint32]$item.MaximumSize
            } -ErrorAction Stop | Out-Null
        }
    }
    $verifyComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
    $verifySettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
    if ([bool]$verifyComputer.AutomaticManagedPagefile -ne [bool]$backup.AutomaticManagedPagefile) {
        throw 'Windows не подтвердила исходный режим управления файлом подкачки.'
    }
    if ($verifySettings.Count -ne @($backup.Settings).Count) {
        throw 'Количество восстановленных файлов подкачки не совпадает с резервной копией.'
    }
    foreach ($expected in @($backup.Settings)) {
        $actual = @($verifySettings | Where-Object { $_.Name -eq $expected.Name })
        if ($actual.Count -ne 1 -or $actual[0].InitialSize -ne $expected.InitialSize -or $actual[0].MaximumSize -ne $expected.MaximumSize) {
            throw ('Не удалось подтвердить восстановление файла подкачки: ' + $expected.Name)
        }
    }
    Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
}
catch {
    $restoreError = $_.Exception.Message
    try {
        $rollbackComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
        $rollbackSettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
        foreach ($item in $rollbackSettings) { Remove-CimInstance -InputObject $item -ErrorAction Stop }
        if ([bool]$currentSnapshot.AutomaticManagedPagefile) {
            Set-CimInstance -InputObject $rollbackComputer -Property @{ AutomaticManagedPagefile = $true } -ErrorAction Stop | Out-Null
        }
        else {
            Set-CimInstance -InputObject $rollbackComputer -Property @{ AutomaticManagedPagefile = $false } -ErrorAction Stop | Out-Null
            foreach ($item in @($currentSnapshot.Settings)) {
                New-CimInstance -ClassName Win32_PageFileSetting -Namespace root/cimv2 -Property @{
                    Name = [string]$item.Name; InitialSize = [uint32]$item.InitialSize; MaximumSize = [uint32]$item.MaximumSize
                } -ErrorAction Stop | Out-Null
            }
        }
        $rollbackVerify = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
        $rollbackVerifySettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
        if ([bool]$rollbackVerify.AutomaticManagedPagefile -ne [bool]$currentSnapshot.AutomaticManagedPagefile -or $rollbackVerifySettings.Count -ne @($currentSnapshot.Settings).Count) {
            throw 'Проверка отката не совпала с исходным состоянием.'
        }
    }
    catch {
        throw ($restoreError + ' Откат не завершился: ' + $_.Exception.Message + '. Резервная копия сохранена: ' + $backupPath)
    }
    throw ('Восстановление отменено; предыдущее состояние сохранено. Причина: ' + $restoreError)
}
exit 3010
";
        return RunElevatedPowerShellAsync(script);
    }

    public async Task<bool> ReadBootLogEnabledAsync()
    {
        var output = await RunElevatedPowerShellWithOutputAsync(@"
$result = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($result -join ' ')) }
$result
");
        var match = Regex.Match(output, @"(?im)^\s*bootlog\s+(Yes|No)\s*$");
        if (!match.Success)
            throw new InvalidOperationException("BCDEdit не вернул явное значение bootlog. Состояние нельзя достоверно определить.");
        return string.Equals(match.Groups[1].Value, "Yes", StringComparison.OrdinalIgnoreCase);
    }

    public Task SetBootLogEnabledAsync(bool enabled)
    {
        var desired = enabled ? "Yes" : "No";
        var script = "$desired = '" + desired + "';" + Environment.NewLine + @"
$current = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($current -join ' ')) }
$currentText = $current -join [Environment]::NewLine
$match = [regex]::Match($currentText, '(?im)^\s*bootlog\s+(\S+)')
$hadValue = $match.Success
$previous = if ($hadValue) { $match.Groups[1].Value } else { $null }
try {
    & bcdedit.exe /set '{current}' bootlog $desired
    if ($LASTEXITCODE -ne 0) { throw 'BCDEdit не применил bootlog.' }
    $verify = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось повторно прочитать BCD.' }
    $verifyMatch = [regex]::Match(($verify -join [Environment]::NewLine), '(?im)^\s*bootlog\s+(\S+)')
    if (-not $verifyMatch.Success -or $verifyMatch.Groups[1].Value -ne $desired) {
        throw 'Новое значение bootlog не подтверждено.'
    }
}
catch {
    $applyError = $_.Exception.Message
    if ($hadValue) {
        & bcdedit.exe /set '{current}' bootlog $previous
        if ($LASTEXITCODE -ne 0) { throw ($applyError + ' Откат прежнего bootlog завершился ошибкой.') }
    }
    else {
        & bcdedit.exe /deletevalue '{current}' bootlog
        if ($LASTEXITCODE -notin @(0, 1)) { throw ($applyError + ' Не удалось удалить bootlog при откате.') }
    }
    $restored = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw ($applyError + ' Не удалось проверить откат BCD.') }
    $restoredMatch = [regex]::Match(($restored -join [Environment]::NewLine), '(?im)^\s*bootlog\s+(\S+)')
    if ($hadValue -and (-not $restoredMatch.Success -or $restoredMatch.Groups[1].Value -ne $previous)) {
        throw ($applyError + ' Прежнее значение bootlog не восстановлено.')
    }
    if (-not $hadValue -and $restoredMatch.Success) {
        throw ($applyError + ' Параметр bootlog остался после отката.')
    }
    throw ('Изменение отменено; исходное значение восстановлено. Причина: ' + $applyError)
}
";
        return RunElevatedPowerShellAsync(script);
    }
    private static void ValidateDomainName(string domain)
    {
        if (string.IsNullOrWhiteSpace(domain) || domain.Length > 253 ||
            !Regex.IsMatch(domain, @"^(?=.{1,253}$)(?:[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?)(?:\.(?:[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?))*$"))
            throw new ArgumentException("Введите корректное доменное имя без протокола и пути.", nameof(domain));
    }

    public Task BlockDomainAsync(string domain)
    {
        ValidateDomainName(domain);
        domain = domain.ToLowerInvariant();
        var begin = "# Assistant BEGIN " + domain;
        var end = "# Assistant END " + domain;
        var script = @"
$path = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
$lines = [System.Collections.Generic.List[string]]::new()
[IO.File]::ReadAllLines($path) | ForEach-Object { $lines.Add($_) }
$begin = '" + begin + @"'
$end = '" + end + @"'
if ($lines.Contains($begin) -or $lines.Contains($end)) { throw 'Этот домен уже имеет блокировку Assistant.' }
$lines.Add($begin)
$lines.Add('0.0.0.0 " + domain + @"')
$lines.Add(':: " + domain + @"')
$lines.Add($end)
[IO.File]::WriteAllLines($path, $lines, [Text.UTF8Encoding]::new($false))
$verify = [IO.File]::ReadAllLines($path)
if ($verify -notcontains $begin -or $verify -notcontains $end -or
    $verify -notcontains '0.0.0.0 " + domain + @"' -or $verify -notcontains ':: " + domain + @"') {
    throw 'Блокировка домена не прошла проверку hosts-файла.'
}
";
        return RunElevatedPowerShellAsync(script);
    }

    public Task UnblockDomainAsync(string domain)
    {
        ValidateDomainName(domain);
        domain = domain.ToLowerInvariant();
        var begin = "# Assistant BEGIN " + domain;
        var end = "# Assistant END " + domain;
        var script = @"
$path = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
$lines = [System.Collections.Generic.List[string]]::new()
[IO.File]::ReadAllLines($path) | ForEach-Object { $lines.Add($_) }
$start = $lines.IndexOf('" + begin + @"')
$finish = $lines.IndexOf('" + end + @"')
if ($start -lt 0 -or $finish -le $start) { throw 'Управляемая Assistant блокировка этого домена не найдена.' }
if ($lines.LastIndexOf('" + begin + @"') -ne $start -or $lines.LastIndexOf('" + end + @"') -ne $finish) {
    throw 'Найдены неоднозначные маркеры. Файл hosts не изменён.'
}
$lines.RemoveRange($start, $finish - $start + 1)
[IO.File]::WriteAllLines($path, $lines, [Text.UTF8Encoding]::new($false))
$verify = [IO.File]::ReadAllLines($path)
if ($verify -contains '" + begin + @"' -or $verify -contains '" + end + @"') {
    throw 'Удаление блокировки не прошло проверку hosts-файла.'
}
";
        return RunElevatedPowerShellAsync(script);
    }


    private const string DisallowRunPolicyPath = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";
    private const string DisallowRunSubKeyName = "DisallowRun";
    private const string AssistantDisallowRunMarker = "AssistantDisallowRunCreated";
    private const string AssistantDisallowRunPrefix = "Assistant_";

    private static readonly HashSet<string> ProtectedBlockedProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "assistant.exe", "explorer.exe", "system", "system idle process", "idle", "dwm.exe",
        "csrss.exe", "wininit.exe", "services.exe", "lsass.exe", "winlogon.exe", "smss.exe",
        "svchost.exe", "taskmgr.exe", "cmd.exe", "powershell.exe", "pwsh.exe", "regedit.exe",
        "mmc.exe", "conhost.exe", "userinit.exe", "logonui.exe", "sihost.exe",
        "startmenuexperiencehost.exe", "shellexperiencehost.exe", "runtimebroker.exe",
        "searchhost.exe", "applicationframehost.exe", "fontdrvhost.exe", "spoolsv.exe"
    };

    public Task<IReadOnlyList<string>> ReadAssistantBlockedProcessesAsync() => Task.Run<IReadOnlyList<string>>(() =>
    {
        using var parent = Registry.CurrentUser.OpenSubKey(DisallowRunPolicyPath, writable: false);
        using var rules = parent?.OpenSubKey(DisallowRunSubKeyName, writable: false);
        if (rules is null)
            return Array.Empty<string>();

        var result = new List<string>();
        foreach (var valueName in rules.GetValueNames().Where(name => name.StartsWith(AssistantDisallowRunPrefix, StringComparison.OrdinalIgnoreCase)))
        {
            if (rules.GetValueKind(valueName) != RegistryValueKind.String ||
                rules.GetValue(valueName) is not string processName ||
                !Regex.IsMatch(processName, @"^[A-Za-z0-9][A-Za-z0-9._-]{0,126}\.exe$", RegexOptions.IgnoreCase))
                throw new InvalidOperationException("Одна из записей блокировки Assistant имеет неизвестный формат.");
            result.Add(processName.ToLowerInvariant());
        }

        return result.OrderBy(name => name, StringComparer.Ordinal).ToArray();
    });

    public async Task SetAssistantBlockedProcessesAsync(string input)
    {
        var requested = Regex.Split(input ?? string.Empty, @"[,;\s]+")
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim().ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();

        foreach (var processName in requested)
        {
            if (!Regex.IsMatch(processName, @"^[a-z0-9][a-z0-9._-]{0,126}\.exe$", RegexOptions.IgnoreCase))
                throw new ArgumentException("Указывайте только имена файлов вида application.exe без пути.", nameof(input));
            if (ProtectedBlockedProcessNames.Contains(processName))
                throw new ArgumentException("Запрещено блокировать системный процесс или компонент Assistant: " + processName, nameof(input));
        }

        await Task.Run(() =>
        {
            using var parent = Registry.CurrentUser.CreateSubKey(DisallowRunPolicyPath, writable: true)
                ?? throw new InvalidOperationException("Не удалось открыть пользовательскую политику Проводника.");
            var policyValue = parent.GetValue(DisallowRunSubKeyName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            var markerValue = parent.GetValue(AssistantDisallowRunMarker, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            var createdPolicy = markerValue is int marker && marker == 1;

            if (requested.Length > 0)
            {
                if (policyValue is null)
                {
                    parent.SetValue(DisallowRunSubKeyName, 1, RegistryValueKind.DWord);
                    parent.SetValue(AssistantDisallowRunMarker, 1, RegistryValueKind.DWord);
                    createdPolicy = true;
                }
                else if (parent.GetValueKind(DisallowRunSubKeyName) != RegistryValueKind.DWord ||
                         policyValue is not int enabled || enabled != 1)
                {
                    throw new InvalidOperationException("В Windows уже задана другая политика DisallowRun. Assistant не будет перезаписывать её.");
                }
            }

            using var rules = parent.CreateSubKey(DisallowRunSubKeyName, writable: true);
            if (rules is null)
                throw new InvalidOperationException("Не удалось открыть список DisallowRun.");

            var previous = rules.GetValueNames()
                .Where(name => name.StartsWith(AssistantDisallowRunPrefix, StringComparison.OrdinalIgnoreCase))
                .ToDictionary(name => name, name => Convert.ToString(rules.GetValue(name)) ?? string.Empty, StringComparer.OrdinalIgnoreCase);

            try
            {
                foreach (var name in previous.Keys)
                    rules.DeleteValue(name, throwOnMissingValue: false);

                for (var index = 0; index < requested.Length; index++)
                    rules.SetValue(AssistantDisallowRunPrefix + (index + 1).ToString("D3"), requested[index], RegistryValueKind.String);
            }
            catch
            {
                foreach (var name in rules.GetValueNames()
                    .Where(name => name.StartsWith(AssistantDisallowRunPrefix, StringComparison.OrdinalIgnoreCase)).ToArray())
                    rules.DeleteValue(name, throwOnMissingValue: false);
                foreach (var entry in previous)
                    rules.SetValue(entry.Key, entry.Value, RegistryValueKind.String);
                throw;
            }

            if (requested.Length == 0)
            {
                var remaining = rules.GetValueNames().Length;
                if (remaining == 0 && createdPolicy)
                {
                    parent.DeleteValue(DisallowRunSubKeyName, throwOnMissingValue: false);
                    parent.DeleteValue(AssistantDisallowRunMarker, throwOnMissingValue: false);
                }
            }
        });

        var actual = await ReadAssistantBlockedProcessesAsync();
        if (!actual.OrderBy(value => value, StringComparer.Ordinal).SequenceEqual(requested, StringComparer.Ordinal))
            throw new InvalidOperationException("Список блокировки не совпадает с фактическими записями реестра.");
    }

    public Task<IReadOnlyList<TaskManagerProcessSnapshot>> ReadTaskManagerProcessesAsync()
    {
        return Task.Run<IReadOnlyList<TaskManagerProcessSnapshot>>(() =>
        {
            var result = new List<TaskManagerProcessSnapshot>();

            foreach (var process in Process.GetProcesses())
            {
                try
                {
                    var processId = process.Id;
                    var name = process.ProcessName;
                    long memoryBytes = 0;
                    TimeSpan? cpuTime = null;
                    bool? isResponding = null;
                    var sessionId = -1;

                    try { memoryBytes = process.WorkingSet64; }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }

                    try { cpuTime = process.TotalProcessorTime; }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }

                    try { sessionId = process.SessionId; }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }

                    try
                    {
                        isResponding = process.MainWindowHandle == IntPtr.Zero || process.Responding;
                    }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }

                    var canTerminate = processId > 4 &&
                        processId != Environment.ProcessId &&
                        !TaskManagerProtectedProcessNames.Contains(name);

                    result.Add(new TaskManagerProcessSnapshot(
                        processId, name, memoryBytes, cpuTime, canTerminate, isResponding,
                        sessionId == 0 || TaskManagerHiddenByDefaultProcessNames.Contains(name)));
                }
                catch (InvalidOperationException)
                {
                    // A process can exit while the snapshot is being collected.
                }
                catch (Win32Exception)
                {
                    // Some protected processes intentionally deny inspection.
                }
                finally
                {
                    process.Dispose();
                }
            }

            return result
                .OrderByDescending(process => process.MemoryBytes)
                .ThenBy(process => process.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        });
    }

    public async Task TerminateTaskManagerProcessAsync(int processId, string expectedProcessName)
    {
        if (processId <= 4 || processId == Environment.ProcessId)
            throw new InvalidOperationException("Завершение системного процесса или самого Assistant запрещено.");
        if (string.IsNullOrWhiteSpace(expectedProcessName))
            throw new ArgumentException("Не задано ожидаемое имя процесса.", nameof(expectedProcessName));

        using var process = Process.GetProcessById(processId);
        if (process.HasExited)
            return;

        var currentProcessName = process.ProcessName;
        if (!string.Equals(currentProcessName, expectedProcessName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Процесс с выбранным PID уже изменился. Обновите список и повторите действие.");

        if (TaskManagerProtectedProcessNames.Contains(currentProcessName))
            throw new InvalidOperationException("Этот системный или оболочечный процесс защищён от завершения.");

        process.Kill(entireProcessTree: false);
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));

        if (!process.HasExited)
            throw new InvalidOperationException("Windows не подтвердила завершение процесса.");
    }

    public Task RemoveUwpAppAsync(string packageName)
    {
        if (!Regex.IsMatch(packageName, "^[A-Za-z0-9._-]+$"))
            throw new ArgumentException("Некорректное имя UWP-пакета.", nameof(packageName));

        var script = $@"
$packages = @(Get-AppxPackage -Name '{packageName}' -ErrorAction Stop |
    Where-Object {{ $_.Name -eq '{packageName}' }})
if ($packages.Count -eq 0) {{
    throw 'Установленный пакет не найден для текущего пользователя.'
}}
foreach ($package in $packages) {{
    Remove-AppxPackage -Package $package.PackageFullName -ErrorAction Stop
}}
$remaining = @(Get-AppxPackage -Name '{packageName}' -ErrorAction Stop |
    Where-Object {{ $_.Name -eq '{packageName}' }})
if ($remaining.Count -gt 0) {{
    throw ('Пакет не удалён для текущего пользователя. Осталось экземпляров: ' + $remaining.Count)
}}";
        // Run in the interactive user's context: an elevated UAC credential prompt can switch HKCU
        // and the AppX package registration to a different administrator account.
        return RunPowerShellAsync(script);
    }

    public Task<bool> IsOneDriveClientInstalledAsync() => Task.Run(() =>
    {
        var localRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "OneDrive");
        var paths = new[]
        {
            Path.Combine(localRoot, "OneDrive.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft OneDrive", "OneDrive.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft OneDrive", "OneDrive.exe")
        };
        if (paths.Any(File.Exists))
            return true;
        try
        {
            return Directory.Exists(localRoot) &&
                Directory.EnumerateFiles(localRoot, "OneDrive.exe", SearchOption.AllDirectories).Any();
        }
        catch
        {
            return false;
        }
    });

    public async Task UninstallOneDriveAsync()
    {
        await RunElevatedPowerShellAsync(@"
$setupCandidates = @(
    (Join-Path $env:SystemRoot 'SysWOW64\OneDriveSetup.exe'),
    (Join-Path $env:SystemRoot 'System32\OneDriveSetup.exe'),
    (Join-Path $env:LocalAppData 'Microsoft\OneDrive\Update\OneDriveSetup.exe')
)
$setup = $setupCandidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $setup) {
    throw 'Не найден OneDriveSetup.exe. Клиент OneDrive не удалён.'
}
Stop-Process -Name OneDrive -Force -ErrorAction SilentlyContinue
$process = Start-Process -FilePath $setup -ArgumentList '/uninstall' -Wait -PassThru -ErrorAction Stop
if ($process.ExitCode -ne 0) {
    throw ('Удаление OneDrive завершилось с кодом ' + $process.ExitCode)
}
Start-Sleep -Seconds 2
if (Get-Process -Name OneDrive -ErrorAction SilentlyContinue) {
    throw 'Процесс OneDrive всё ещё работает после удаления.'
}
");
        if (await IsOneDriveClientInstalledAsync())
            throw new InvalidOperationException("OneDriveSetup завершился, но исполняемый файл OneDrive.exe остался. Папка синхронизации не удалялась.");
    }


    public Task ScheduleShutdownAsync(int seconds, bool restart)
    {
        if (seconds < 60 || seconds > 7 * 24 * 60 * 60)
            throw new ArgumentOutOfRangeException(nameof(seconds), "Таймер должен быть в диапазоне от 1 минуты до 7 дней.");

        return RunShutdownCommandAsync(false, restart ? "/r" : "/s", "/t", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "/c", "Запланированное действие Assistant");
    }

    public Task CancelScheduledShutdownAsync() => RunShutdownCommandAsync(true, "/a");

    private static async Task RunShutdownCommandAsync(bool ignoreNoPendingShutdown, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "shutdown.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Не удалось запустить системную команду shutdown.exe.");

        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await outputTask;
        var error = await errorTask;

        if (process.ExitCode == 1116 && ignoreNoPendingShutdown)
            return;

        if (process.ExitCode != 0)
        {
            var details = string.Join(" ", new[] { error, output }.Where(value => !string.IsNullOrWhiteSpace(value))).Trim();
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(details)
                ? $"Команда Windows завершилась с кодом {process.ExitCode}."
                : details);
        }
    }

    private static async Task<string> RunPowerShellAsync(string script)
    {
        script = "$ErrorActionPreference = 'Stop'; " + script;
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Не удалось запустить PowerShell.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await outputTask;
        var error = await errorTask;

        if (process.ExitCode != 0)
        {
            var cleanError = error;
            var clixmlError = Regex.Match(
                cleanError,
                @"<S S=""Error"">(?<message>.*?)</S>",
                RegexOptions.IgnoreCase | RegexOptions.Singleline);

            if (clixmlError.Success)
            {
                cleanError = System.Net.WebUtility.HtmlDecode(clixmlError.Groups["message"].Value);
            }
            else
            {
                var clixmlStart = cleanError.IndexOf("#< CLIXML", StringComparison.OrdinalIgnoreCase);
                if (clixmlStart >= 0)
                    cleanError = cleanError[..clixmlStart];

                cleanError = cleanError.Trim();
            }

            var firstLine = cleanError.Split(new[] { "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(line => !string.IsNullOrWhiteSpace(line));
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(firstLine)
                ? "Команда PowerShell не выполнена. Проверьте права администратора и доступность компонента Windows."
                : firstLine.Trim());
        }

        return output;
    }

    private static async Task RunElevatedPowerShellAsync(string script)
    {
        script = "$ErrorActionPreference = 'Stop'; " + script +
            "; if ($LASTEXITCODE -ne $null -and $LASTEXITCODE -ne 0) { exit $LASTEXITCODE }";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden
        };

        try
        {
            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Не удалось запустить процесс с правами администратора.");
            await process.WaitForExitAsync();
            if (process.ExitCode is 3010 or 1641)
                throw new WindowsRestartRequiredException(process.ExitCode);
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Операция завершилась с кодом {process.ExitCode}.");
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            throw new OperationCanceledException("Запрос прав администратора был отменён.");
        }
    }
    private static async Task<string> RunElevatedPowerShellWithOutputAsync(string script)
    {
        var outputPath = Path.Combine(Path.GetTempPath(), $"assistant-bcd-{Guid.NewGuid():N}.txt");
        var escapedOutputPath = outputPath.Replace("'", "''");
        script = "$ErrorActionPreference = 'Stop'; $captured = & { " + script +
            " }; $captured | Out-File -LiteralPath '" + escapedOutputPath + "' -Encoding Unicode -Force";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden
        };

        try
        {
            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Не удалось запустить процесс с правами администратора.");
            await process.WaitForExitAsync();
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Операция завершилась с кодом {process.ExitCode}.");
            if (!File.Exists(outputPath))
                throw new InvalidOperationException("Не удалось получить подтверждение от BCDEdit.");

            return await File.ReadAllTextAsync(outputPath, Encoding.Unicode);
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            throw new OperationCanceledException("Запрос прав администратора был отменён.");
        }
        finally
        {
            try
            {
                if (File.Exists(outputPath))
                    File.Delete(outputPath);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public Task UninstallMicrosoftEdgeAsync()
    {
        var script = @"
$programFilesX86 = [Environment]::GetEnvironmentVariable('ProgramFiles(x86)')
$roots = @()
if ($programFilesX86) { $roots += Join-Path $programFilesX86 'Microsoft\Edge\Application' }
if ($env:ProgramFiles) { $roots += Join-Path $env:ProgramFiles 'Microsoft\Edge\Application' }
if ($env:LOCALAPPDATA) { $roots += Join-Path $env:LOCALAPPDATA 'Microsoft\Edge\Application' }
$roots = @($roots | Where-Object { Test-Path -LiteralPath $_ -ErrorAction Stop } | Select-Object -Unique)
$installations = @()
foreach ($root in $roots) {
    $versions = @(Get-ChildItem -LiteralPath $root -Directory -ErrorAction Stop |
        Sort-Object { try { [version]$_.Name } catch { [version]'0.0' } } -Descending)
    foreach ($version in $versions) {
        $setup = Join-Path $version.FullName 'Installer\setup.exe'
        if (Test-Path -LiteralPath $setup -ErrorAction Stop) {
            $systemLevel = $root -like (Join-Path $env:ProgramFiles '*') -or
                ($programFilesX86 -and $root -like (Join-Path $programFilesX86 '*'))
            $installations += [pscustomobject]@{ Root = $root; Setup = $setup; SystemLevel = [bool]$systemLevel }
            break
        }
    }
}
if ($installations.Count -eq 0) { throw 'Не найден штатный установщик Microsoft Edge. Удаление невозможно.' }
foreach ($install in $installations) {
    $arguments = @('--uninstall', '--msedge', '--force-uninstall', '--verbose-logging')
    if ($install.SystemLevel) { $arguments += '--system-level' } else { $arguments += '--user-level' }
    $process = Start-Process -FilePath $install.Setup -ArgumentList $arguments -Wait -PassThru -WindowStyle Hidden
    if ($process.ExitCode -ne 0) { throw ('Деинсталлятор Edge завершился с кодом ' + $process.ExitCode) }
}
Start-Sleep -Seconds 2
$remaining = @()
foreach ($root in $roots) {
    $versionDirectories = @(Get-ChildItem -LiteralPath $root -Directory -ErrorAction Stop)
    foreach ($versionDirectory in $versionDirectories) {
        $browser = Join-Path $versionDirectory.FullName 'msedge.exe'
        if (Test-Path -LiteralPath $browser -ErrorAction Stop) { $remaining += $browser }
    }
}
if ($remaining.Count -gt 0) { throw ('Браузер Edge всё ещё присутствует: ' + ($remaining -join '; ') + '. Возможно, удаление запрещено версией Windows или политикой организации.') }
";
        return RunElevatedPowerShellAsync(script);
    }

    public Task SetLegacyBootMenuAsync(bool enabled)
    {
        var desired = enabled ? "Legacy" : "Standard";
        var script = "$desired = '" + desired + "';\n" + @"
$current = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($current -join ' ')) }
$currentText = $current -join [Environment]::NewLine
$match = [regex]::Match($currentText, '(?im)^\s*bootmenupolicy\s+(\S+)')
$hadValue = $match.Success
$previous = if ($hadValue) { $match.Groups[1].Value } else { $null }
try {
    & bcdedit.exe /set '{current}' bootmenupolicy $desired
    if ($LASTEXITCODE -ne 0) { throw 'BCDEdit не применил bootmenupolicy.' }
    $verify = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD: ' + ($verify -join ' ')) }
    $verifyText = $verify -join [Environment]::NewLine
    if ($verifyText -notmatch ('(?im)^\s*bootmenupolicy\s+' + [regex]::Escape($desired) + '\s*$')) {
        throw 'Новое значение bootmenupolicy не подтверждено.'
    }
}
catch {
    $applyError = $_.Exception.Message
    if ($hadValue) {
        & bcdedit.exe /set '{current}' bootmenupolicy $previous
        if ($LASTEXITCODE -ne 0) { throw ($applyError + ' Откат прежнего bootmenupolicy также завершился ошибкой.') }
    } else {
        & bcdedit.exe /deletevalue '{current}' bootmenupolicy
        if ($LASTEXITCODE -notin @(0, 1)) { throw ($applyError + ' Не удалось удалить параметр при откате.') }
    }
    $restored = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw ($applyError + ' Не удалось проверить откат BCD.') }
    $restoredText = $restored -join [Environment]::NewLine
    $restoredMatch = [regex]::Match($restoredText, '(?im)^\s*bootmenupolicy\s+(\S+)')
    if ($hadValue -and (-not $restoredMatch.Success -or $restoredMatch.Groups[1].Value -ne $previous)) {
        throw ($applyError + ' Прежнее значение BCD не восстановлено.')
    }
    if (-not $hadValue -and $restoredMatch.Success) {
        throw ($applyError + ' Параметр BCD остался после отката.')
    }
    throw ('Операция отменена; прежнее состояние BCD восстановлено. Причина: ' + $applyError)
}
";
        return RunElevatedPowerShellAsync(script);
    }


})) {
            $before[$key] = $matches[1].Trim()
        }
    }
}
try {
    foreach ($target in $targets) {
        if (__DISABLED__) {
            if (-not [string]::IsNullOrWhiteSpace($target.Primary)) {
                $result = & bcdedit.exe /set $target.Id $target.Primary true 2>&1
                if ($LASTEXITCODE -ne 0) { throw ('Не удалось установить ' + $target.Primary + ': ' + ($result -join ' ')) }
            }
        }
        else {
            foreach ($element in $target.Elements) {
                $key = $target.Id + '|' + $element
                if ($before.ContainsKey($key)) {
                    $result = & bcdedit.exe /deletevalue $target.Id $element 2>&1
                    if ($LASTEXITCODE -ne 0) { throw ('Не удалось удалить ' + $element + ': ' + ($result -join ' ')) }
                }
            }
        }
    }

    $actual = $false
    foreach ($target in $targets) {
        $output = & bcdedit.exe /enum $target.Id 2>&1
        if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD ' + $target.Id + ': ' + ($output -join ' ')) }
        foreach ($element in $target.Elements) {
            $line = $output | Where-Object { $_ -match ('^\s*' + [regex]::Escape($element) + '\s+(.+?)\s*
    {
        const string script = """
$globalOutput = & bcdedit.exe /enum {globalsettings} 2>&1
if ($LASTEXITCODE -ne 0) { throw ($globalOutput -join [Environment]::NewLine) }
$currentOutput = & bcdedit.exe /enum {current} 2>&1
if ($LASTEXITCODE -ne 0) { throw ($currentOutput -join [Environment]::NewLine) }
$elements = @('custom:16000069', 'nobootuxprogress', 'quietboot')
$enabled = $false
foreach ($line in @($globalOutput) + @($currentOutput)) {
    $parts = @($line.Trim() -split ' +')
    if ($parts.Count -ge 2 -and $parts[0] -in $elements) {
        if ($parts[-1] -notin @('No', 'Off', '0', 'False')) { $enabled = $true }
    }
}
if ($enabled) { 'True' } else { 'False' }
""";
        return ParseBooleanOutput(await RunElevatedPowerShellWithOutputAsync(script), "параметр загрузки Windows");
    }

    public async Task<bool> SetBootAnimationDisabledAsync(bool disabled)
    {
        var script = BuildBootBcdTransactionScript(disabled,
            ("{globalsettings}", "custom:16000069",
                new[] { "custom:16000069", "nobootuxprogress", "quietboot" }),
            ("{current}", "quietboot", new[] { "quietboot" }));
        var actual = await RunElevatedPowerShellWithOutputAsync(script);
        return ParseBooleanOutput(actual, "проверка параметра загрузки Windows");
    }

    public async Task<bool> GetVerboseStatusEnabledAsync()
    {
        const string script = @"
$path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System'
$value = $null
if (Test-Path -LiteralPath $path -ErrorAction Stop) {
    $key = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($key.GetValueNames() -contains 'VerboseStatus') { $value = $key.GetValue('VerboseStatus') }
}
if ($null -eq $value) { 'False' }
elseif ($value -is [int] -and $value -in @(0, 1)) { $value -eq 1 }
else { throw 'Некорректное значение VerboseStatus.' }
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "подробные системные сообщения");
    }

    public Task SetVerboseStatusEnabledAsync(bool enabled)
    {
        const string path = @"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
        var script = enabled
            ? $"New-Item -Path '{path}' -Force | Out-Null; New-ItemProperty -Path '{path}' -Name VerboseStatus -PropertyType DWord -Value 1 -Force | Out-Null"
            : $"if (Test-Path -LiteralPath '{path}' -ErrorAction Stop) {{ $key = Get-Item -LiteralPath '{path}' -ErrorAction Stop; if ($key.GetValueNames() -contains 'VerboseStatus') {{ Remove-ItemProperty -LiteralPath '{path}' -Name VerboseStatus -ErrorAction Stop }} }}";
        return RunElevatedPowerShellAsync(script);
    }

    private static void NotifyPersonalizationChanged()
    {
        SendMessageTimeout(new IntPtr(0xFFFF), 0x001A, UIntPtr.Zero, "ImmersiveColorSet", 0x0002, 5000, out _);
    }

    public Task<bool> GetTelemetryRestrictedAsync()
    {
        var requirements = new (string Path, string Name, int Value)[]
        {
            (@"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "AllowTelemetry", 0),
            (@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "AllowTelemetry", 0),
            (@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "MaxTelemetryAllowed", 0),
            (@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "DoNotShowFeedbackNotifications", 1),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "AITEnable", 0),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "AllowTelemetry", 0),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisableEngine", 1),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisableInventory", 1),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisablePCA", 1),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisableUAR", 1)
        };

        foreach (var requirement in requirements)
        {
            using var key = Registry.LocalMachine.OpenSubKey(requirement.Path, writable: false);
            var raw = key?.GetValue(requirement.Name);
            if (raw is null)
                return Task.FromResult(false);
            if (raw is not int value)
                throw new InvalidOperationException("Windows вернула некорректное значение политики " + requirement.Name + ".");
            if (value != requirement.Value)
                return Task.FromResult(false);
        }

        return Task.FromResult(true);
    }

    public async Task SetTelemetryRestrictedAsync(bool restricted)
    {
        var script = "$restricted = " + (restricted ? "$true" : "$false") + @"
$items = @(
    @{ Path = 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Policies\DataCollection'; Name = 'AllowTelemetry'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection'; Name = 'AllowTelemetry'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection'; Name = 'MaxTelemetryAllowed'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection'; Name = 'DoNotShowFeedbackNotifications'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'AITEnable'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'AllowTelemetry'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisableEngine'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisableInventory'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisablePCA'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisableUAR'; Value = 1 }
)
foreach ($item in $items) {
    New-Item -Path $item.Path -Force -ErrorAction Stop | Out-Null
    $value = if ($restricted) { $item.Value } else { 1 - $item.Value }
    New-ItemProperty -Path $item.Path -Name $item.Name -PropertyType DWord -Value $value -Force -ErrorAction Stop | Out-Null
}
";
        await RunElevatedPowerShellAsync(script);
        if (await GetTelemetryRestrictedAsync() != restricted)
            throw new InvalidOperationException("Windows не подтвердила изменение полного набора политик телеметрии.");
    }

    public Task<bool> GetBingSearchDisabledAsync()
    {
        using var key = Registry.CurrentUser.OpenSubKey(
            @"Software\Policies\Microsoft\Windows\Explorer",
            writable: false);
        var value = key?.GetValue("DisableSearchBoxSuggestions");
        if (value is null)
            return Task.FromResult(false);
        if (value is not int number || number is not (0 or 1))
            throw new InvalidOperationException("В реестре сохранено некорректное значение Bing Search.");

        return Task.FromResult(number == 1);
    }

    public Task<bool> GetTaskViewAndWidgetsHiddenAsync()
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
        using var key = Registry.CurrentUser.OpenSubKey(path, writable: false);
        var taskView = key?.GetValue("ShowTaskViewButton", 1) ?? 1;
        var widgets = key?.GetValue("TaskbarDa", 1) ?? 1;
        var chat = key?.GetValue("TaskbarMn", 1) ?? 1;

        if (taskView is not int taskViewValue || taskViewValue is not (0 or 1) ||
            widgets is not int widgetsValue || widgetsValue is not (0 or 1) ||
            chat is not int chatValue || chatValue is not (0 or 1))
            throw new InvalidOperationException("Windows вернула некорректное состояние кнопок панели задач.");

        return Task.FromResult(taskViewValue == 0 && widgetsValue == 0 && chatValue == 0);
    }

    public Task SetTaskViewAndWidgetsHiddenAsync(bool hidden)
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
        using var key = Registry.CurrentUser.CreateSubKey(path, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть настройки панели задач.");
        var value = hidden ? 0 : 1;
        key.SetValue("ShowTaskViewButton", value, RegistryValueKind.DWord);
        key.SetValue("TaskbarDa", value, RegistryValueKind.DWord);
        key.SetValue("TaskbarMn", value, RegistryValueKind.DWord);
        return Task.CompletedTask;
    }

    public Task<bool> GetSearchAdsDisabledAsync()
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\SearchSettings";
        using var key = Registry.CurrentUser.OpenSubKey(path, writable: false);
        var value = key?.GetValue("IsDynamicSearchBoxEnabled", 1) ?? 1;
        if (value is not int number || number is not (0 or 1))
            throw new InvalidOperationException("Windows вернула некорректное состояние рекламы в поиске.");
        return Task.FromResult(number == 0);
    }

    public Task SetSearchAdsDisabledAsync(bool disabled)
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\SearchSettings";
        using var key = Registry.CurrentUser.CreateSubKey(path, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть настройки поиска Windows.");
        key.SetValue("IsDynamicSearchBoxEnabled", disabled ? 0 : 1, RegistryValueKind.DWord);
        return Task.CompletedTask;
    }

    public Task<bool> GetClipboardHistoryEnabledAsync()
    {
        const string path = @"Software\Microsoft\Clipboard";
        using var key = Registry.CurrentUser.OpenSubKey(path, writable: false);
        var value = key?.GetValue("EnableClipboardHistory", 0) ?? 0;
        if (value is not int number || number is not (0 or 1))
            throw new InvalidOperationException("Windows вернула некорректное состояние истории буфера обмена.");
        return Task.FromResult(number == 1);
    }

    public Task SetClipboardHistoryEnabledAsync(bool enabled)
    {
        const string path = @"Software\Microsoft\Clipboard";
        using var key = Registry.CurrentUser.CreateSubKey(path, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть настройки буфера обмена.");
        key.SetValue("EnableClipboardHistory", enabled ? 1 : 0, RegistryValueKind.DWord);
        return Task.CompletedTask;
    }

    public Task SetBingSearchDisabledAsync(bool disabled)
    {
        const string keyPath = @"HKCU\Software\Policies\Microsoft\Windows\Explorer";
        var script = disabled
            ? $"& reg.exe add '{keyPath}' /v DisableSearchBoxSuggestions /t REG_DWORD /d 1 /f; if ($LASTEXITCODE -ne 0) {{ exit $LASTEXITCODE }}"
            : $"& reg.exe query '{keyPath}' /v DisableSearchBoxSuggestions *> $null; if ($LASTEXITCODE -eq 0) {{ & reg.exe delete '{keyPath}' /v DisableSearchBoxSuggestions /f; if ($LASTEXITCODE -ne 0) {{ exit $LASTEXITCODE }} }}";
        return RunPowerShellAsync(script);
    }

    public async Task<bool> GetChkdskTimeoutIs60Async()
    {
        const string script = @"
$path = 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager'
$value = $null
if (Test-Path -LiteralPath $path -ErrorAction Stop) {
    $key = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($key.GetValueNames() -contains 'AutoChkTimeOut') { $value = $key.GetValue('AutoChkTimeOut') }
}
if ($null -eq $value) { 'False' }
elseif ($value -is [int] -and $value -ge 0 -and $value -le 600) { $value -eq 60 }
else { throw 'Некорректное значение AutoChkTimeOut.' }
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "таймаут CHKDSK");
    }

    public Task SetChkdskTimeoutIs60Async(bool enabled)
    {
        const string path = "HKLM:\\SYSTEM\\CurrentControlSet\\Control\\Session Manager";
        var script = enabled
            ? $"New-Item -Path '{path}' -Force | Out-Null; New-ItemProperty -Path '{path}' -Name AutoChkTimeOut -PropertyType DWord -Value 60 -Force | Out-Null"
            : $"if (Test-Path -LiteralPath '{path}' -ErrorAction Stop) {{ $key = Get-Item -LiteralPath '{path}' -ErrorAction Stop; if ($key.GetValueNames() -contains 'AutoChkTimeOut') {{ Remove-ItemProperty -LiteralPath '{path}' -Name AutoChkTimeOut -ErrorAction Stop }} }}";
        return RunElevatedPowerShellAsync(script);
    }

    public async Task<bool> GetStickyKeysEnabledAsync()
    {
        const string script = @"
$path = 'HKCU:\Control Panel\Accessibility\StickyKeys'
$flags = $null
if (Test-Path -LiteralPath $path -ErrorAction Stop) {
    $key = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($key.GetValueNames() -contains 'Flags') { $flags = $key.GetValue('Flags') }
}
if ($null -eq $flags) { 'False' }
elseif ($flags -is [string]) {
    $parsedFlags = 0
    if (-not [int]::TryParse($flags, [ref]$parsedFlags) -or $parsedFlags -lt 0 -or $parsedFlags -gt 65535) {
        throw 'Некорректное значение Flags для залипания клавиш.'
    }
    ($parsedFlags -band 1) -eq 1
} else { throw 'Некорректный тип Flags для залипания клавиш.' }
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "залипание клавиш");
    }

    public Task SetStickyKeysEnabledAsync(bool enabled)
    {
        var flags = enabled ? "511" : "506";
        var script = $"New-Item -Path 'HKCU:\\Control Panel\\Accessibility\\StickyKeys' -Force | Out-Null; New-ItemProperty -Path 'HKCU:\\Control Panel\\Accessibility\\StickyKeys' -Name Flags -PropertyType String -Value '{flags}' -Force | Out-Null";
        return RunPowerShellAsync(script);
    }

    public async Task<bool> GetHibernationEnabledAsync()
    {
        const string script = @"
$path = 'HKLM:\SYSTEM\CurrentControlSet\Control\Power'
$value = $null
if (Test-Path -LiteralPath $path -ErrorAction Stop) {
    $key = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($key.GetValueNames() -contains 'HibernateEnabled') { $value = $key.GetValue('HibernateEnabled') }
}
if ($null -eq $value) { 'False' }
elseif ($value -is [int] -and $value -in @(0, 1)) { $value -eq 1 }
else { throw 'Windows вернула некорректное значение HibernateEnabled.' }
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "гибернация");
    }

    public Task SetHibernationEnabledAsync(bool enabled) =>
        RunElevatedPowerShellAsync(enabled ? "powercfg.exe /hibernate on" : "powercfg.exe /hibernate off");

    public async Task RestartExplorerAsync()
    {
        var currentSession = Process.GetCurrentProcess().SessionId;

        static bool HasExplorerInSession(int sessionId)
        {
            var found = false;
            foreach (var process in Process.GetProcessesByName("explorer"))
            {
                try
                {
                    if (!process.HasExited && process.SessionId == sessionId)
                        found = true;
                }
                catch
                {
                }
                finally
                {
                    process.Dispose();
                }
            }
            return found;
        }

        var processes = Process.GetProcessesByName("explorer");
        foreach (var process in processes)
        {
            var shouldStop = false;
            try
            {
                shouldStop = !process.HasExited && process.SessionId == currentSession;
            }
            catch
            {
                shouldStop = false;
            }
            try
            {
                if (!shouldStop)
                    continue;
                process.Kill();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException("Не удалось корректно завершить Проводник. Перезапуск отменён: " + exception.Message, exception);
            }
            finally
            {
                process.Dispose();
            }
        }

        await Task.Delay(1500);
        if (!HasExplorerInSession(currentSession))
        {
            var explorerPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            if (!File.Exists(explorerPath))
                throw new FileNotFoundException("Не найден файл explorer.exe.", explorerPath);
            Process.Start(new ProcessStartInfo(explorerPath) { UseShellExecute = true });
        }

        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (HasExplorerInSession(currentSession))
                return;
            await Task.Delay(500);
        }
        throw new InvalidOperationException("Проводник не запустился после перезапуска. Запустите explorer.exe вручную.");
    }

    public Task RunSfcAsync() => RunElevatedPowerShellAsync("sfc.exe /scannow");

    public Task RunDismRestoreHealthAsync() => RunElevatedPowerShellAsync(
        "dism.exe /Online /Cleanup-Image /RestoreHealth");

    public async Task CleanupUserTempAsync()
    {
        const string script = @"
$tempPath = [System.IO.Path]::GetTempPath()
if (-not (Test-Path -LiteralPath $tempPath -PathType Container -ErrorAction Stop)) {
    throw 'Папка TEMP недоступна.'
}

$failures = [System.Collections.Generic.List[string]]::new()
$items = Get-ChildItem -LiteralPath $tempPath -Force -ErrorAction Stop
foreach ($item in $items) {
    try {
        Remove-Item -LiteralPath $item.FullName -Recurse -Force -ErrorAction Stop
    }
    catch {
        $failures.Add(('{0}: {1}' -f $item.Name, $_.Exception.Message))
    }
}

if ($failures.Count -gt 0) {
    $details = ($failures | Select-Object -First 5) -join '; '
    throw ('Не удалось удалить {0} объект(ов) TEMP. {1}' -f $failures.Count, $details)
}
";
        await RunPowerShellAsync(script);
    }


    private static string PipCacheDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "pip", "Cache");

    private static string ThumbnailCacheDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Windows", "Explorer");

    private static bool DirectoryExistsStrict(string directory)
    {
        try
        {
            var attributes = File.GetAttributes(directory);
            if ((attributes & FileAttributes.Directory) == 0)
                throw new IOException("Ожидался каталог: " + directory);
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static Task<long> GetDirectorySizeAsync(string directory, string searchPattern = "*") => Task.Run(() =>
    {
        if (!DirectoryExistsStrict(directory))
            return 0L;

        long total = 0;
        foreach (var file in Directory.EnumerateFiles(directory, searchPattern, SearchOption.AllDirectories))
            total = checked(total + new FileInfo(file).Length);
        return total;
    });

    public Task<long> GetPipCacheSizeAsync() => GetDirectorySizeAsync(PipCacheDirectory);

    public Task<long> GetThumbnailCacheSizeAsync() => GetDirectorySizeAsync(ThumbnailCacheDirectory, "thumbcache*.db");

    private static Task CleanDirectoryContentsAsync(string directory, string searchPattern = "*") => Task.Run(() =>
    {
        if (!DirectoryExistsStrict(directory))
            return;

        var failures = new List<string>();
        var files = Directory.EnumerateFiles(directory, searchPattern, SearchOption.AllDirectories).ToArray();
        foreach (var file in files)
        {
            try { File.Delete(file); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failures.Add(Path.GetFileName(file) + ": " + exception.Message);
            }
        }

        if (searchPattern == "*")
        {
            var subdirectories = Directory.EnumerateDirectories(directory, "*", SearchOption.AllDirectories)
                .OrderByDescending(path => path.Length).ToArray();
            foreach (var subdirectory in subdirectories)
            {
                try { Directory.Delete(subdirectory, false); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    failures.Add(Path.GetFileName(subdirectory) + ": " + exception.Message);
                }
            }
        }

        if (failures.Count > 0)
            throw new IOException("Не удалось удалить часть файлов кэша: " + string.Join("; ", failures.Take(5)));
    });

    public Task CleanPipCacheAsync() => CleanDirectoryContentsAsync(PipCacheDirectory);

    public Task CleanThumbnailCacheAsync() => CleanDirectoryContentsAsync(ThumbnailCacheDirectory, "thumbcache*.db");

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? rootPath, uint flags);

    public Task EmptyRecycleBinAsync() => Task.Run(() =>
    {
        const uint noConfirmation = 0x00000001;
        const uint noProgressUi = 0x00000002;
        const uint noSound = 0x00000004;
        var result = SHEmptyRecycleBin(IntPtr.Zero, null, noConfirmation | noProgressUi | noSound);
        if (result < 0)
            Marshal.ThrowExceptionForHR(result);
    });

    public async Task<string> CreateBatteryReportAsync()
    {
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (string.IsNullOrWhiteSpace(documents))
            throw new DirectoryNotFoundException("Не удалось определить папку «Документы».");

        var reportDirectory = Path.Combine(documents, "Assistant Reports");
        Directory.CreateDirectory(reportDirectory);
        var reportPath = Path.Combine(reportDirectory, "battery-report-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".html");
        var startInfo = new ProcessStartInfo
        {
            FileName = "powercfg.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("/batteryreport");
        startInfo.ArgumentList.Add("/output");
        startInfo.ArgumentList.Add(reportPath);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Не удалось запустить powercfg.exe.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        if (process.ExitCode != 0 || !File.Exists(reportPath) || new FileInfo(reportPath).Length == 0)
            throw new InvalidOperationException("powercfg не сформировал отчёт. " + (stderr + " " + stdout).Trim());
        return reportPath;
    }

    public Task<long> GetUserTempSizeAsync() => Task.Run(() =>
    {
        var tempPath = Path.GetTempPath();
        if (!Directory.Exists(tempPath))
            throw new DirectoryNotFoundException("Папка TEMP не найдена или недоступна.");

        long totalBytes = 0;
        var pending = new Stack<string>();
        pending.Push(tempPath);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            foreach (var file in Directory.EnumerateFiles(directory))
                totalBytes = checked(totalBytes + new FileInfo(file).Length);

            foreach (var child in Directory.EnumerateDirectories(directory))
                pending.Push(child);
        }

        return totalBytes;
    });


    private static async Task<string> RunPowerCfgAsync(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo { FileName = "powercfg.exe", UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Не удалось запустить powercfg.exe.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await outputTask;
        var error = await errorTask;
        if (process.ExitCode != 0) throw new InvalidOperationException(string.Join(" ", new[] { error, output }.Where(value => !string.IsNullOrWhiteSpace(value))).Trim());
        return output.Trim();
    }

    private static Guid ParsePowerCfgGuid(string output, string description)
    {
        var match = Regex.Match(output, @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
        return match.Success && Guid.TryParse(match.Value, out var value) ? value : throw new InvalidOperationException("Не удалось определить GUID: " + description + ".");
    }

    private static Guid? FindUltimatePerformanceGuid(string output)
    {
        foreach (var line in output.Split(new[] { "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.Contains("Ultimate Performance", StringComparison.OrdinalIgnoreCase) && !line.Contains("Максимальная производительность", StringComparison.OrdinalIgnoreCase)) continue;
            var match = Regex.Match(line, @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
            if (match.Success && Guid.TryParse(match.Value, out var value)) return value;
        }
        return null;
    }

    public async Task<UltimatePerformancePlanState> ReadUltimatePerformancePlanStateAsync()
    {
        var active = ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "активная схема");
        var target = FindUltimatePerformanceGuid(await RunPowerCfgAsync("/list"));
        return new UltimatePerformancePlanState(target.HasValue && active == target.Value, File.Exists(UltimatePerformanceBackupPath));
    }

    public async Task EnableUltimatePerformancePlanAsync()
    {
        if (File.Exists(UltimatePerformanceBackupPath)) throw new InvalidOperationException("Сначала восстановите предыдущую схему питания.");
        var previous = ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "активная схема");
        var target = FindUltimatePerformanceGuid(await RunPowerCfgAsync("/list"));
        if (!target.HasValue) target = ParsePowerCfgGuid(await RunPowerCfgAsync("/duplicatescheme", "e9a42b02-d5df-448d-aa00-03f14749eb61"), "созданная схема");
        if (target.Value == previous) return;
        Directory.CreateDirectory(Path.GetDirectoryName(UltimatePerformanceBackupPath)!);
        await File.WriteAllTextAsync(UltimatePerformanceBackupPath, previous.ToString("D"));
        try
        {
            await RunPowerCfgAsync("/setactive", target.Value.ToString("D"));
            if (ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "активная схема") != target.Value)
                throw new InvalidOperationException("Windows не подтвердила включение схемы максимальной производительности.");
        }
        catch (Exception applyException)
        {
            try
            {
                await RunPowerCfgAsync("/setactive", previous.ToString("D"));
                if (ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "восстановленная схема") != previous)
                    throw new InvalidOperationException("Исходная схема не восстановлена.");
                File.Delete(UltimatePerformanceBackupPath);
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException("Не удалось включить схему и подтвердить возврат предыдущей. Резервная копия сохранена.", applyException, rollbackException);
            }
            throw;
        }
    }

    public async Task RestorePreviousPowerPlanAsync()
    {
        if (!File.Exists(UltimatePerformanceBackupPath)) throw new InvalidOperationException("Резервная копия предыдущей схемы не найдена.");
        var value = (await File.ReadAllTextAsync(UltimatePerformanceBackupPath)).Trim();
        if (!Guid.TryParse(value, out var previous)) throw new InvalidOperationException("Резервная копия схемы повреждена.");
        await RunPowerCfgAsync("/setactive", previous.ToString("D"));
        if (ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "восстановленная схема") != previous)
            throw new InvalidOperationException("Windows не подтвердила восстановление предыдущей схемы.");
        File.Delete(UltimatePerformanceBackupPath);
    }

    public async Task<AdvancedBootOptionsState> ReadAdvancedBootOptionsStateAsync()
    {
        const string script = @"
$output = & bcdedit.exe /enum '{globalsettings}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($output -join ' ')) }
$match = [regex]::Match(($output -join [Environment]::NewLine), '(?im)^\s*advancedoptions\s+(Yes|No|true|false)\s*$')
if (-not $match.Success) { 'Absent' } else { $match.Groups[1].Value }
";
        var value = (await RunPowerShellAsync(script)).Trim();
        bool? enabled = value.Equals("Yes", StringComparison.OrdinalIgnoreCase) || value.Equals("true", StringComparison.OrdinalIgnoreCase) ? true :
            value.Equals("No", StringComparison.OrdinalIgnoreCase) || value.Equals("false", StringComparison.OrdinalIgnoreCase) ? false :
            value.Equals("Absent", StringComparison.OrdinalIgnoreCase) ? null :
            throw new InvalidOperationException("Не удалось распознать advancedoptions.");
        return new AdvancedBootOptionsState(enabled, File.Exists(AdvancedBootOptionsBackupPath));
    }

    private async Task ApplyAdvancedBootValueAsync(string value)
    {
        if (value is not ("Absent" or "Yes" or "No" or "true" or "false")) throw new InvalidOperationException("Недопустимое значение advancedoptions.");
        var script = value == "Absent"
            ? @"
$output = & bcdedit.exe /enum '{globalsettings}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($output -join ' ')) }
$match = [regex]::Match(($output -join [Environment]::NewLine), '(?im)^\s*advancedoptions\s+(Yes|No|true|false)\s*$')
if ($match.Success) {
    & bcdedit.exe /deletevalue '{globalsettings}' advancedoptions 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось удалить advancedoptions.' }
}
"
            : "$value = '" + value + @"'
& bcdedit.exe /set '{globalsettings}' advancedoptions $value 2>&1 | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'BCDEdit не смог изменить advancedoptions.' }
";
        await RunElevatedPowerShellAsync(script);
        var actual = await ReadAdvancedBootOptionsStateAsync();
        var expected = value == "Absent" ? (bool?)null : value == "Yes" || value == "true";
        if (actual.Enabled != expected) throw new InvalidOperationException("Windows не подтвердила advancedoptions.");
    }

    public async Task SetAdvancedBootOptionsAsync(bool enabled)
    {
        var previous = await ReadAdvancedBootOptionsStateAsync();
        var hadBackup = File.Exists(AdvancedBootOptionsBackupPath);
        if (!hadBackup)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(AdvancedBootOptionsBackupPath)!);
            await File.WriteAllTextAsync(AdvancedBootOptionsBackupPath, previous.Enabled switch { true => "Yes", false => "No", null => "Absent" });
        }
        try { await ApplyAdvancedBootValueAsync(enabled ? "Yes" : "No"); }
        catch (OperationCanceledException)
        {
            if (!hadBackup && File.Exists(AdvancedBootOptionsBackupPath))
                File.Delete(AdvancedBootOptionsBackupPath);
            throw;
        }
        catch (Exception applyException)
        {
            try
            {
                var rollbackValue = previous.Enabled switch { true => "Yes", false => "No", null => "Absent" };
                await ApplyAdvancedBootValueAsync(rollbackValue);
                if (!hadBackup && File.Exists(AdvancedBootOptionsBackupPath))
                    File.Delete(AdvancedBootOptionsBackupPath);
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException("Не удалось изменить advancedoptions и подтвердить возврат состояния до операции. Резервная копия сохранена.", applyException, rollbackException);
            }
            throw;
        }
    }

    public async Task RestoreAdvancedBootOptionsAsync()
    {
        if (!File.Exists(AdvancedBootOptionsBackupPath)) throw new InvalidOperationException("Резервная копия advancedoptions не найдена.");
        var saved = (await File.ReadAllTextAsync(AdvancedBootOptionsBackupPath)).Trim();
        await ApplyAdvancedBootValueAsync(saved);
        File.Delete(AdvancedBootOptionsBackupPath);
    }

    public async Task<WindowsPerformanceSnapshot> ReadPerformanceSnapshotAsync()
    {
        const string script = @"
function Read-Index($subgroup, $setting) {
  $query = & powercfg.exe /query SCHEME_CURRENT $subgroup $setting 2>&1
  if ($LASTEXITCODE -ne 0) { throw ('powercfg /query failed: ' + ($query -join ' ')) }
  $text = $query -join ' '
  $indexes = [regex]::Matches($text, '0x([0-9a-fA-F]+)')
  if ($indexes.Count -lt 2) {
    throw ('Could not parse AC/DC indexes from powercfg output: ' + $text)
  }
  $ac = $indexes[$indexes.Count - 2].Groups[1].Value
  $dc = $indexes[$indexes.Count - 1].Groups[1].Value
  return @([Convert]::ToInt64($ac, 16), [Convert]::ToInt64($dc, 16))
}
$processor = Read-Index '54533251-82be-4824-96c1-47b60b740d00' 'bc5038f7-23e0-4960-96da-33abaf5935ec'
$sleep = Read-Index '238c9fa8-0aad-41ed-83f4-97be242c8f20' '29f6c1db-86da-48c5-9fdb-f2b67b1f44da'
$display = Read-Index '7516b95f-f776-4464-8c53-06167f40cc99' '3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e'
'{0}|{1}|{2}|{3}|{4}|{5}' -f $processor[0],$processor[1],$sleep[0],$sleep[1],$display[0],$display[1]
";
        var output = (await RunPowerShellAsync(script)).Trim();
        var values = output.Split('|');
        if (values.Length != 6 || values.Any(value => !int.TryParse(value, out _)))
            throw new InvalidOperationException("Не удалось прочитать все параметры активной схемы электропитания.");

        var numbers = values.Select(value => int.Parse(value, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        if (numbers[0] is < 1 or > 100 || numbers[1] is < 1 or > 100 ||
            numbers.Skip(2).Any(value => value < 0))
            throw new InvalidOperationException("Windows вернула некорректные значения схемы электропитания.");

        return new WindowsPerformanceSnapshot(numbers[0], numbers[1], numbers[2], numbers[3],
            numbers[4], numbers[5], File.Exists(PowerTimerBackupPath));
    }

    public async Task SetProcessorLimitAsync(int percent)
    {
        if (percent is < 10 or > 100)
            throw new ArgumentOutOfRangeException(nameof(percent), "Процент должен быть от 10 до 100.");

        var before = await ReadPerformanceSnapshotAsync();
        try
        {
            await SetProcessorLimitValuesAsync(percent, percent);
            var actual = await ReadPerformanceSnapshotAsync();
            if (actual.ProcessorAcPercent != percent || actual.ProcessorDcPercent != percent)
                throw new InvalidOperationException("Windows не подтвердила новое ограничение процессора для обоих режимов питания.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception applyException)
        {
            try
            {
                await SetProcessorLimitValuesAsync(before.ProcessorAcPercent, before.ProcessorDcPercent);
                var restored = await ReadPerformanceSnapshotAsync();
                if (restored.ProcessorAcPercent != before.ProcessorAcPercent ||
                    restored.ProcessorDcPercent != before.ProcessorDcPercent)
                    throw new InvalidOperationException("Windows не подтвердила восстановление исходных ограничений процессора.");
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Не удалось применить ограничение процессора, а автоматическое восстановление исходных значений не подтверждено.",
                    applyException, rollbackException);
            }

            throw;
        }
    }

    private static Task SetProcessorLimitValuesAsync(int acPercent, int dcPercent)
    {
        if (acPercent is < 1 or > 100 || dcPercent is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(acPercent), "Исходные значения процессора вне допустимого диапазона.");

        const string subgroup = "54533251-82be-4824-96c1-47b60b740d00";
        const string setting = "bc5038f7-23e0-4960-96da-33abaf5935ec";
        var ac = acPercent.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var dc = dcPercent.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return RunElevatedPowerShellAsync(
            $"powercfg.exe /setacvalueindex SCHEME_CURRENT {subgroup} {setting} {ac}; " +
            $"if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось задать ограничение процессора для сети.' }}; " +
            $"powercfg.exe /setdcvalueindex SCHEME_CURRENT {subgroup} {setting} {dc}; " +
            $"if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось задать ограничение процессора для батареи.' }}; " +
            "powercfg.exe /setactive SCHEME_CURRENT; if ($LASTEXITCODE -ne 0) { throw 'Не удалось активировать схему электропитания.' }");
    }

    public async Task DisablePowerTimersAsync()
    {
        var current = await ReadPerformanceSnapshotAsync();
        if (current.AllPowerTimersDisabled)
            return;

        var directory = Path.GetDirectoryName(PowerTimerBackupPath)!;
        Directory.CreateDirectory(directory);
        var backup = new[]
        {
            current.SleepAcSeconds, current.SleepDcSeconds,
            current.DisplayAcSeconds, current.DisplayDcSeconds
        };
        var tempPath = PowerTimerBackupPath + ".tmp";
        await File.WriteAllTextAsync(tempPath, JsonSerializer.Serialize(backup));
        File.Move(tempPath, PowerTimerBackupPath, true);

        try
        {
            await SetPowerTimersAsync(0, 0, 0, 0);
            var applied = await ReadPerformanceSnapshotAsync();
            if (!applied.AllPowerTimersDisabled)
                throw new InvalidOperationException("Windows не подтвердила отключение всех таймеров сна и дисплея.");
        }
        catch (OperationCanceledException)
        {
            try { File.Delete(PowerTimerBackupPath); } catch (IOException) { }
            throw;
        }
        catch (Exception applyException)
        {
            try
            {
                await SetPowerTimersAsync(
                    current.SleepAcSeconds, current.SleepDcSeconds,
                    current.DisplayAcSeconds, current.DisplayDcSeconds);
                var restored = await ReadPerformanceSnapshotAsync();
                if (restored.SleepAcSeconds != current.SleepAcSeconds ||
                    restored.SleepDcSeconds != current.SleepDcSeconds ||
                    restored.DisplayAcSeconds != current.DisplayAcSeconds ||
                    restored.DisplayDcSeconds != current.DisplayDcSeconds)
                    throw new InvalidOperationException("Windows не подтвердила возврат исходных таймеров.");
                File.Delete(PowerTimerBackupPath);
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Не удалось отключить таймеры, а автоматический откат не подтверждён. Файл резервной копии сохранён: " +
                    PowerTimerBackupPath, applyException, rollbackException);
            }

            throw;
        }
    }

    public async Task RestorePowerTimersAsync()
    {
        if (!File.Exists(PowerTimerBackupPath))
            throw new InvalidOperationException("Assistant не сохранял исходные таймеры. Чтобы не подменять ваши настройки значениями по умолчанию, автоматическое восстановление отменено.");

        var backup = JsonSerializer.Deserialize<int[]>(await File.ReadAllTextAsync(PowerTimerBackupPath));
        if (backup is not { Length: 4 } || backup.Any(value => value < 0))
            throw new InvalidOperationException("Файл сохранённых таймеров повреждён. Исходные значения не применены.");

        var before = await ReadPerformanceSnapshotAsync();
        try
        {
            await SetPowerTimersAsync(backup[0], backup[1], backup[2], backup[3]);
            var actual = await ReadPerformanceSnapshotAsync();
            if (actual.SleepAcSeconds != backup[0] || actual.SleepDcSeconds != backup[1] ||
                actual.DisplayAcSeconds != backup[2] || actual.DisplayDcSeconds != backup[3])
                throw new InvalidOperationException("Windows не подтвердила восстановление всех сохранённых таймеров.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception applyException)
        {
            try
            {
                await SetPowerTimersAsync(
                    before.SleepAcSeconds, before.SleepDcSeconds,
                    before.DisplayAcSeconds, before.DisplayDcSeconds);
                var restored = await ReadPerformanceSnapshotAsync();
                if (restored.SleepAcSeconds != before.SleepAcSeconds ||
                    restored.SleepDcSeconds != before.SleepDcSeconds ||
                    restored.DisplayAcSeconds != before.DisplayAcSeconds ||
                    restored.DisplayDcSeconds != before.DisplayDcSeconds)
                    throw new InvalidOperationException("Windows не подтвердила возврат параметров, существовавших до восстановления.");
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Не удалось восстановить сохранённые таймеры, а возврат предыдущего состояния также не подтверждён. Резервная копия сохранена: " +
                    PowerTimerBackupPath, applyException, rollbackException);
            }

            throw;
        }

        File.Delete(PowerTimerBackupPath);
    }

    private static Task SetPowerTimersAsync(int sleepAc, int sleepDc, int displayAc, int displayDc)
    {
        const string sleepGroup = "238c9fa8-0aad-41ed-83f4-97be242c8f20";
        const string sleepSetting = "29f6c1db-86da-48c5-9fdb-f2b67b1f44da";
        const string displayGroup = "7516b95f-f776-4464-8c53-06167f40cc99";
        const string displaySetting = "3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e";
        return RunElevatedPowerShellAsync(
            $"powercfg.exe /setacvalueindex SCHEME_CURRENT {sleepGroup} {sleepSetting} {sleepAc}; if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось изменить таймер сна для сети.' }}; " +
            $"powercfg.exe /setdcvalueindex SCHEME_CURRENT {sleepGroup} {sleepSetting} {sleepDc}; if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось изменить таймер сна для батареи.' }}; " +
            $"powercfg.exe /setacvalueindex SCHEME_CURRENT {displayGroup} {displaySetting} {displayAc}; if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось изменить таймер дисплея для сети.' }}; " +
            $"powercfg.exe /setdcvalueindex SCHEME_CURRENT {displayGroup} {displaySetting} {displayDc}; if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось изменить таймер дисплея для батареи.' }}; " +
            "powercfg.exe /setactive SCHEME_CURRENT; if ($LASTEXITCODE -ne 0) { throw 'Не удалось активировать схему электропитания.' }");
    }
    public Task InstallLocalGroupPolicyEditorAsync() => RunElevatedPowerShellAsync(@"
$gpedit = Join-Path $env:SystemRoot 'System32\gpedit.msc'
if (Test-Path -LiteralPath $gpedit -ErrorAction Stop) { return }
$packageRoot = Join-Path $env:SystemRoot 'servicing\Packages'
$extensions = @(Get-ChildItem -LiteralPath $packageRoot -Filter 'Microsoft-Windows-GroupPolicy-ClientExtensions-Package~3*.mum' -File -ErrorAction Stop)
$tools = @(Get-ChildItem -LiteralPath $packageRoot -Filter 'Microsoft-Windows-GroupPolicy-ClientTools-Package~3*.mum' -File -ErrorAction Stop)
$packages = @($extensions + $tools)
if ($packages.Count -eq 0) { throw 'В локальном хранилище Windows не найдены пакеты редактора групповой политики.' }
$restartRequired = $false
$installedPackages = @()
foreach ($item in $packages) {
    & dism.exe /Online /Add-Package ('/PackagePath:' + $item.FullName) /NoRestart
    $code = $LASTEXITCODE
    if ($code -eq 0) {
        $installedPackages += $item.Name
    } elseif ($code -eq 3010) {
        $installedPackages += $item.Name
        $restartRequired = $true
    } else {
        $partial = if ($installedPackages.Count -gt 0) {
            ' Уже установлены пакеты: ' + ($installedPackages -join ', ') + '. Система находится в частично изменённом состоянии; проверьте компоненты после перезагрузки.'
        } else { '' }
        throw ('DISM не смог установить пакет ' + $item.Name + '. Код: ' + $code + '.' + $partial)
    }
}
if (-not (Test-Path -LiteralPath $gpedit -ErrorAction Stop) -and -not $restartRequired) { throw 'DISM завершился, но gpedit.msc не появился.' }
if ($restartRequired) { exit 3010 }
");

    public Task<bool> GetDirectPlayEnabledAsync()
    {
        using var searcher = new ManagementObjectSearcher(
            "SELECT InstallState FROM Win32_OptionalFeature WHERE Name='DirectPlay'");
        using var features = searcher.Get();
        foreach (ManagementObject feature in features)
        {
            using (feature)
                return Task.FromResult(Convert.ToInt32(feature["InstallState"] ?? 0) == 1);
        }

        return Task.FromResult(false);
    }

    public Task InstallDirectPlayAsync() => RunElevatedPowerShellAsync(@"
$result = Enable-WindowsOptionalFeature -Online -FeatureName DirectPlay -All -NoRestart -ErrorAction Stop
$state = [string](Get-WindowsOptionalFeature -Online -FeatureName DirectPlay -ErrorAction Stop).State
if ($state -eq 'EnablePending') { exit 3010 }
if ($state -ne 'Enabled') { throw ('DirectPlay не включён. Состояние: ' + $state) }
");

    public Task InstallNetFx3Async() => RunElevatedPowerShellAsync(@"
$result = Enable-WindowsOptionalFeature -Online -FeatureName NetFx3 -All -NoRestart -ErrorAction Stop
$state = [string](Get-WindowsOptionalFeature -Online -FeatureName NetFx3 -ErrorAction Stop).State
if ($state -eq 'EnablePending') { exit 3010 }
if ($state -ne 'Enabled') { throw ('.NET Framework 3.5 не включён. Состояние: ' + $state) }
");

    public Task EnablePhotoViewerAsync() => RunElevatedPowerShellAsync(@"
$applicationKey = 'HKLM:\SOFTWARE\Classes\Applications\photoviewer.dll\shell\open'
$commandKey = Join-Path $applicationKey 'command'
New-Item -Path $applicationKey -Force -ErrorAction Stop | Out-Null
New-ItemProperty -LiteralPath $applicationKey -Name 'MuiVerb' -Value '@photoviewer.dll,-3043' -PropertyType String -Force -ErrorAction Stop | Out-Null
New-Item -Path $commandKey -Force -ErrorAction Stop | Out-Null
$command = '%SystemRoot%\System32\rundll32.exe ""%ProgramFiles%\Windows Photo Viewer\PhotoViewer.dll"", ImageView_Fullscreen %1'
$commandRegistryKey = Get-Item -LiteralPath $commandKey -ErrorAction Stop
$commandRegistryKey.SetValue('', $command, [Microsoft.Win32.RegistryValueKind]::ExpandString)
$actualCommand = $commandRegistryKey.GetValue('', $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
$actualKind = $commandRegistryKey.GetValueKind('')
if ($actualCommand -ne $command -or $actualKind -ne [Microsoft.Win32.RegistryValueKind]::ExpandString) {
  throw 'Не удалось зарегистрировать команду запуска Windows Photo Viewer.'
}

$base = 'HKLM:\SOFTWARE\Microsoft\Windows Photo Viewer\Capabilities\FileAssociations'
New-Item -Path $base -Force -ErrorAction Stop | Out-Null
$extensions = @('.jpg','.jpeg','.png','.bmp','.gif','.tif','.tiff')
foreach ($extension in $extensions) {
  New-ItemProperty -LiteralPath $base -Name $extension -Value 'PhotoViewer.FileAssoc.Tiff' -PropertyType String -Force -ErrorAction Stop | Out-Null
}
$missing = @()
$associationKey = Get-Item -LiteralPath $base -ErrorAction Stop
foreach ($extension in $extensions) {
  if ($associationKey.GetValueNames() -notcontains $extension) {
    $missing += $extension
    continue
  }
  $actual = $associationKey.GetValue($extension)
  if ($actual -ne 'PhotoViewer.FileAssoc.Tiff') { $missing += $extension }
}
if ($missing.Count -gt 0) { throw ('Не удалось зарегистрировать расширения: ' + ($missing -join ', ')) }
");

    public Task EnablePowerShellScriptsAsync() => RunPowerShellAsync(@"
Set-ExecutionPolicy -Scope CurrentUser -ExecutionPolicy RemoteSigned -Force
$userPolicy = Get-ExecutionPolicy -Scope CurrentUser
$effectivePolicy = Get-ExecutionPolicy
if ($userPolicy -ne 'RemoteSigned') {
    throw ('Не удалось установить ExecutionPolicy для текущего пользователя. Текущее значение: ' + $userPolicy)
}
if ($effectivePolicy -notin @('RemoteSigned', 'Unrestricted', 'Bypass')) {
    throw ('Политика PowerShell более высокого приоритета блокирует запуск неподписанных сценариев. Эффективная политика: ' + $effectivePolicy)
}
");

    public async Task DisableXboxDvrAsync()
    {
        static (bool Exists, object? Value, RegistryValueKind Kind) ReadUserValue(string subKeyPath, string valueName)
        {
            using var key = Registry.CurrentUser.OpenSubKey(subKeyPath, writable: false);
            if (key is null || !key.GetValueNames().Contains(valueName, StringComparer.OrdinalIgnoreCase))
                return (false, null, RegistryValueKind.DWord);
            return (true, key.GetValue(valueName), key.GetValueKind(valueName));
        }

        static void RestoreUserValue(string subKeyPath, string valueName, (bool Exists, object? Value, RegistryValueKind Kind) previous)
        {
            using var key = Registry.CurrentUser.CreateSubKey(subKeyPath, writable: true)
                ?? throw new InvalidOperationException("Не удалось открыть пользовательский раздел реестра для отката.");
            if (previous.Exists)
                key.SetValue(valueName, previous.Value!, previous.Kind);
            else
                key.DeleteValue(valueName, throwOnMissingValue: false);
        }

        const string gameConfigPath = @"System\GameConfigStore";
        const string gameDvrPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR";
        var previousGameDvrEnabled = ReadUserValue(gameConfigPath, "GameDVR_Enabled");
        var previousAppCaptureEnabled = ReadUserValue(gameDvrPath, "AppCaptureEnabled");

        try
        {
            // Apply per-user settings in the interactive user's hive before requesting elevation.
            await RunPowerShellAsync(@"
$gameConfig = 'HKCU:\System\GameConfigStore'
$gameDvr = 'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR'
New-Item -Path $gameConfig -Force -ErrorAction Stop | Out-Null
New-Item -Path $gameDvr -Force -ErrorAction Stop | Out-Null
New-ItemProperty -LiteralPath $gameConfig -Name 'GameDVR_Enabled' -Value 0 -PropertyType DWord -Force -ErrorAction Stop | Out-Null
New-ItemProperty -LiteralPath $gameDvr -Name 'AppCaptureEnabled' -Value 0 -PropertyType DWord -Force -ErrorAction Stop | Out-Null
$a = (Get-ItemProperty -LiteralPath $gameConfig -Name 'GameDVR_Enabled' -ErrorAction Stop).GameDVR_Enabled
$b = (Get-ItemProperty -LiteralPath $gameDvr -Name 'AppCaptureEnabled' -ErrorAction Stop).AppCaptureEnabled
if ($a -ne 0 -or $b -ne 0) { throw 'Windows не подтвердила отключение Game DVR для текущего пользователя.' }
");

            await RunElevatedPowerShellAsync(@"
$gameDvrPolicy = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\GameDVR'
$keyExisted = Test-Path -LiteralPath $gameDvrPolicy -ErrorAction Stop
$previousKey = if ($keyExisted) { Get-Item -LiteralPath $gameDvrPolicy -ErrorAction Stop } else { $null }
$hadValue = $keyExisted -and $previousKey.GetValueNames() -contains 'AllowGameDVR'
$previousValue = if ($hadValue) { $previousKey.GetValue('AllowGameDVR') } else { $null }
$previousKind = if ($hadValue) { $previousKey.GetValueKind('AllowGameDVR') } else { [Microsoft.Win32.RegistryValueKind]::DWord }
try {
    New-Item -Path $gameDvrPolicy -Force -ErrorAction Stop | Out-Null
    New-ItemProperty -LiteralPath $gameDvrPolicy -Name 'AllowGameDVR' -Value 0 -PropertyType DWord -Force -ErrorAction Stop | Out-Null
    $actual = (Get-ItemProperty -LiteralPath $gameDvrPolicy -Name 'AllowGameDVR' -ErrorAction Stop).AllowGameDVR
    if ($actual -ne 0) { throw 'Windows не подтвердила отключение Game DVR в системной политике.' }
}
catch {
    $applyError = $_.Exception.Message
    try {
        if ($hadValue) {
            $restoreKey = Get-Item -LiteralPath $gameDvrPolicy -ErrorAction Stop
            $restoreKey.SetValue('AllowGameDVR', $previousValue, $previousKind)
        } else {
            Remove-ItemProperty -LiteralPath $gameDvrPolicy -Name 'AllowGameDVR' -ErrorAction SilentlyContinue
        }
        $verifyKey = Get-Item -LiteralPath $gameDvrPolicy -ErrorAction Stop
        $valueStillExists = $verifyKey.GetValueNames() -contains 'AllowGameDVR'
        if ($hadValue) {
            if (-not $valueStillExists -or $verifyKey.GetValue('AllowGameDVR') -ne $previousValue -or $verifyKey.GetValueKind('AllowGameDVR') -ne $previousKind) {
                throw 'Исходное значение системной политики Game DVR не восстановлено.'
            }
        } elseif ($valueStillExists) {
            throw 'Временная системная политика Game DVR осталась после отката.'
        }
    }
    catch {
        throw ('Не удалось применить системную политику Game DVR: ' + $applyError + '. Не удалось вернуть исходное значение: ' + $_.Exception.Message)
    }
    throw $applyError
}
");
        }
        catch (Exception applyException)
        {
            try
            {
                RestoreUserValue(gameConfigPath, "GameDVR_Enabled", previousGameDvrEnabled);
                RestoreUserValue(gameDvrPath, "AppCaptureEnabled", previousAppCaptureEnabled);
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Отключение Game DVR завершилось ошибкой; пользовательские параметры не удалось полностью вернуть. Проверьте GameDVR_Enabled и AppCaptureEnabled в HKCU.",
                    applyException,
                    rollbackException);
            }

            throw;
        }
    }

    private static string HyperVForceDisableBackupPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "WindowsSettings", "hyperv-force-disable-backup.json");

    public bool HasHyperVForceDisableBackup() => File.Exists(HyperVForceDisableBackupPath);

    public async Task ForceDisableHyperVAsync()
    {
        if (File.Exists(HyperVForceDisableBackupPath))
            throw new InvalidOperationException("Исходное значение BCD уже сохранено. Сначала восстановите его.");

        var backupPath = HyperVForceDisableBackupPath.Replace("'", "''");
        var script = "$backupPath = '" + backupPath + @"'
if (Test-Path -LiteralPath $backupPath) { throw 'Резервная копия BCD уже существует.' }
$bcdBeforeOutput = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD до изменения: ' + ($bcdBeforeOutput -join ' ')) }
$bcdBeforeText = $bcdBeforeOutput -join [Environment]::NewLine
$bcdBeforeMatch = [regex]::Match($bcdBeforeText, '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
$bcdHadExplicitValue = $bcdBeforeMatch.Success
$bcdPreviousValue = if ($bcdHadExplicitValue) { $bcdBeforeMatch.Groups[1].Value } else { $null }
$document = [pscustomobject]@{
    BcdHadExplicitValue = $bcdHadExplicitValue
    BcdPreviousValue = $bcdPreviousValue
}
New-Item -ItemType Directory -Path (Split-Path -Parent $backupPath) -Force -ErrorAction Stop | Out-Null
ConvertTo-Json -InputObject $document -Depth 3 | Set-Content -LiteralPath $backupPath -Encoding UTF8 -ErrorAction Stop
try {
    & bcdedit.exe /set '{current}' hypervisorlaunchtype Off
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось установить hypervisorlaunchtype Off в BCD.' }

    $verifyOutput = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD после изменения: ' + ($verifyOutput -join ' ')) }
    $verifyMatch = [regex]::Match(($verifyOutput -join [Environment]::NewLine), '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
    if (-not $verifyMatch.Success -or $verifyMatch.Groups[1].Value -ne 'Off') {
        throw 'Windows не подтвердила hypervisorlaunchtype Off.'
    }
}
catch {
    $applyError = $_.Exception.Message
    try {
        if ($bcdHadExplicitValue) {
            & bcdedit.exe /set '{current}' hypervisorlaunchtype ([string]$bcdPreviousValue)
            if ($LASTEXITCODE -ne 0) { throw 'Не удалось вернуть прежнее значение hypervisorlaunchtype.' }
        }
        else {
            & bcdedit.exe /deletevalue '{current}' hypervisorlaunchtype 2>$null
            if ($LASTEXITCODE -notin @(0, 1)) { throw 'Не удалось удалить временный hypervisorlaunchtype.' }
        }

        $rollbackOutput = & bcdedit.exe /enum '{current}' 2>&1
        if ($LASTEXITCODE -ne 0) { throw 'Не удалось проверить восстановленный BCD.' }
        $rollbackMatch = [regex]::Match(($rollbackOutput -join [Environment]::NewLine), '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
        if ($bcdHadExplicitValue) {
            if (-not $rollbackMatch.Success -or $rollbackMatch.Groups[1].Value -ne [string]$bcdPreviousValue) {
                throw 'Исходное значение hypervisorlaunchtype не подтверждено.'
            }
        }
        elseif ($rollbackMatch.Success) {
            throw 'Временный hypervisorlaunchtype остался в BCD.'
        }
        Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
    }
    catch {
        throw ('Отключение запуска гипервизора не выполнено: ' + $applyError +
            '. Ошибка восстановления BCD: ' + $_.Exception.Message + '. Резервная копия сохранена.')
    }
    throw ('Отключение запуска гипервизора отменено; исходный BCD восстановлен. Причина: ' + $applyError)
}
";
        await RunElevatedPowerShellAsync(script);
        if (!File.Exists(HyperVForceDisableBackupPath))
            throw new InvalidOperationException("Резервная копия BCD не найдена после изменения.");
    }

    public async Task RestoreHyperVStartupAsync()
    {
        if (!File.Exists(HyperVForceDisableBackupPath))
        {
            await RunElevatedPowerShellAsync(@"
$output = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD перед восстановлением: ' + ($output -join ' ')) }
if ($output | Where-Object { $_ -match '^\s*hypervisorlaunchtype\s+' }) {
    & bcdedit.exe /deletevalue '{current}' hypervisorlaunchtype
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось восстановить стандартное значение hypervisorlaunchtype.' }
}
$verify = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD после восстановления: ' + ($verify -join ' ')) }
if ($verify | Where-Object { $_ -match '^\s*hypervisorlaunchtype\s+' }) {
    throw 'Параметр hypervisorlaunchtype всё ещё присутствует в BCD.'
}
");
            return;
        }

        var backupPath = HyperVForceDisableBackupPath.Replace("'", "''");
        var script = "$backupPath = '" + backupPath + @"'
$document = Get-Content -LiteralPath $backupPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop

# Backward compatibility: older Assistant versions also changed the optional feature.
if ($document.PSObject.Properties.Name -contains 'FeatureState') {
    $currentFeature = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
    if ($currentFeature -in @('EnablePending', 'DisablePending')) {
        throw 'Сначала перезагрузите Windows, чтобы завершить прежнее изменение компонента Hyper-V.'
    }
    switch ([string]$document.FeatureState) {
        'Enabled' {
            if ($currentFeature -ne 'Enabled') {
                Enable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -All -NoRestart -ErrorAction Stop | Out-Null
            }
        }
        'Disabled' {
            if ($currentFeature -eq 'DisabledWithPayloadRemoved') {
                throw 'Hyper-V payload был удалён после создания резервной копии; для точного восстановления нужен исходный источник компонентов Windows.'
            }
            if ($currentFeature -ne 'Disabled') {
                Disable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -NoRestart -ErrorAction Stop | Out-Null
            }
        }
        'DisabledWithPayloadRemoved' {
            if ($currentFeature -ne 'DisabledWithPayloadRemoved') {
                Disable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -Remove -NoRestart -ErrorAction Stop | Out-Null
            }
        }
        default { throw ('Неизвестное сохранённое состояние Hyper-V: ' + $document.FeatureState) }
    }
    $featureAfter = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
    if ($featureAfter -in @('EnablePending', 'DisablePending')) { exit 3010 }
    if ($featureAfter -ne [string]$document.FeatureState) {
        throw ('Не восстановлено прежнее состояние компонента Hyper-V: ' + $featureAfter)
    }
}

$bcdOutput = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD перед восстановлением: ' + ($bcdOutput -join ' ')) }
$bcdText = $bcdOutput -join [Environment]::NewLine
$bcdMatch = [regex]::Match($bcdText, '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
if ($document.BcdHadExplicitValue) {
    & bcdedit.exe /set '{current}' hypervisorlaunchtype ([string]$document.BcdPreviousValue)
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось восстановить прежнее значение hypervisorlaunchtype.' }
}
elseif ($bcdMatch.Success) {
    & bcdedit.exe /deletevalue '{current}' hypervisorlaunchtype
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось удалить hypervisorlaunchtype.' }
}
$verifyOutput = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD после восстановления: ' + ($verifyOutput -join ' ')) }
$verifyMatch = [regex]::Match(($verifyOutput -join [Environment]::NewLine), '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
if ($document.BcdHadExplicitValue) {
    if (-not $verifyMatch.Success -or $verifyMatch.Groups[1].Value -ne [string]$document.BcdPreviousValue) {
        throw 'Исходное значение hypervisorlaunchtype не подтверждено.'
    }
}
elseif ($verifyMatch.Success) {
    throw 'Параметр hypervisorlaunchtype остался в BCD после восстановления.'
}
Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
";
        await RunElevatedPowerShellAsync(script);
        if (File.Exists(HyperVForceDisableBackupPath))
            throw new InvalidOperationException("Резервная копия BCD не удалена после восстановления.");
    }

    public Task CleanupWinSxsAsync() => RunElevatedPowerShellAsync(
        "dism.exe /Online /Cleanup-Image /StartComponentCleanup");

    public Task CleanupWinSxsResetBaseAsync() => RunElevatedPowerShellAsync(
        "dism.exe /Online /Cleanup-Image /StartComponentCleanup /ResetBase");

    private static string PagingFileBackupPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "paging-file-backup.json");

    public bool HasPagingFileBackup => File.Exists(PagingFileBackupPath);

    public async Task<string> ReadPagingFileStateAsync()
    {
        var output = await RunPowerShellAsync(@"
$computer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
$settings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
if ($computer.AutomaticManagedPagefile) { 'AUTOMATIC' }
elseif ($settings.Count -eq 0) { 'DISABLED' }
else { 'CUSTOM' }
");
        return output.Trim();
    }

    public Task DisablePagingFileAsync()
    {
        var backupPath = PagingFileBackupPath.Replace("'", "''");
        var script = @"
$backupPath = '" + backupPath + @"'
$directory = Split-Path -Parent $backupPath
New-Item -ItemType Directory -Path $directory -Force -ErrorAction Stop | Out-Null
if (Test-Path -LiteralPath $backupPath -ErrorAction Stop) {
    throw 'Резервная копия уже существует. Сначала восстановите исходную конфигурацию.'
}
$computer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
$settings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
$backup = [pscustomobject]@{
    AutomaticManagedPagefile = [bool]$computer.AutomaticManagedPagefile
    Settings = @($settings | ForEach-Object {
        [pscustomobject]@{ Name = [string]$_.Name; InitialSize = [uint32]$_.InitialSize; MaximumSize = [uint32]$_.MaximumSize }
    })
}
$backup | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $backupPath -Encoding UTF8 -ErrorAction Stop
try {
    Set-CimInstance -InputObject $computer -Property @{ AutomaticManagedPagefile = $false } -ErrorAction Stop | Out-Null
    $currentSettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
    foreach ($setting in $currentSettings) { Remove-CimInstance -InputObject $setting -ErrorAction Stop }
    $verifyComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
    $verifySettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
    if ($verifyComputer.AutomaticManagedPagefile -or $verifySettings.Count -ne 0) {
        throw 'Windows не подтвердила отключение файла подкачки.'
    }
}
catch {
    $applyError = $_.Exception.Message
    try {
        $restoreComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
        $existing = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
        foreach ($item in $existing) { Remove-CimInstance -InputObject $item -ErrorAction Stop }
        if ([bool]$backup.AutomaticManagedPagefile) {
            Set-CimInstance -InputObject $restoreComputer -Property @{ AutomaticManagedPagefile = $true } -ErrorAction Stop | Out-Null
        }
        else {
            Set-CimInstance -InputObject $restoreComputer -Property @{ AutomaticManagedPagefile = $false } -ErrorAction Stop | Out-Null
            foreach ($item in @($backup.Settings)) {
                New-CimInstance -ClassName Win32_PageFileSetting -Namespace root/cimv2 -Property @{
                    Name = [string]$item.Name; InitialSize = [uint32]$item.InitialSize; MaximumSize = [uint32]$item.MaximumSize
                } -ErrorAction Stop | Out-Null
            }
        }
        $restoredComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
        $restoredSettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
        if ([bool]$restoredComputer.AutomaticManagedPagefile -ne [bool]$backup.AutomaticManagedPagefile -or $restoredSettings.Count -ne @($backup.Settings).Count) {
            throw 'Проверка отката не совпала с резервной копией.'
        }
        Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
    }
    catch {
        throw ($applyError + ' Автоматический откат не завершился: ' + $_.Exception.Message + '. Резервная копия сохранена: ' + $backupPath)
    }
    throw ('Отключение отменено; исходная конфигурация восстановлена. Причина: ' + $applyError)
}
exit 3010
";
        return RunElevatedPowerShellAsync(script);
    }

    public Task RestorePagingFileAsync()
    {
        var backupPath = PagingFileBackupPath.Replace("'", "''");
        var script = @"
$backupPath = '" + backupPath + @"'
if (-not (Test-Path -LiteralPath $backupPath -ErrorAction Stop)) {
    throw 'Резервная копия файла подкачки не найдена. Нечего восстанавливать.'
}
$backup = Get-Content -LiteralPath $backupPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
$computer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
$currentSettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
$currentSnapshot = [pscustomobject]@{
    AutomaticManagedPagefile = [bool]$computer.AutomaticManagedPagefile
    Settings = @($currentSettings | ForEach-Object {
        [pscustomobject]@{ Name = [string]$_.Name; InitialSize = [uint32]$_.InitialSize; MaximumSize = [uint32]$_.MaximumSize }
    })
}
try {
    foreach ($item in $currentSettings) { Remove-CimInstance -InputObject $item -ErrorAction Stop }
    if ([bool]$backup.AutomaticManagedPagefile) {
        Set-CimInstance -InputObject $computer -Property @{ AutomaticManagedPagefile = $true } -ErrorAction Stop | Out-Null
    }
    else {
        Set-CimInstance -InputObject $computer -Property @{ AutomaticManagedPagefile = $false } -ErrorAction Stop | Out-Null
        foreach ($item in @($backup.Settings)) {
            New-CimInstance -ClassName Win32_PageFileSetting -Namespace root/cimv2 -Property @{
                Name = [string]$item.Name; InitialSize = [uint32]$item.InitialSize; MaximumSize = [uint32]$item.MaximumSize
            } -ErrorAction Stop | Out-Null
        }
    }
    $verifyComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
    $verifySettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
    if ([bool]$verifyComputer.AutomaticManagedPagefile -ne [bool]$backup.AutomaticManagedPagefile) {
        throw 'Windows не подтвердила исходный режим управления файлом подкачки.'
    }
    if ($verifySettings.Count -ne @($backup.Settings).Count) {
        throw 'Количество восстановленных файлов подкачки не совпадает с резервной копией.'
    }
    foreach ($expected in @($backup.Settings)) {
        $actual = @($verifySettings | Where-Object { $_.Name -eq $expected.Name })
        if ($actual.Count -ne 1 -or $actual[0].InitialSize -ne $expected.InitialSize -or $actual[0].MaximumSize -ne $expected.MaximumSize) {
            throw ('Не удалось подтвердить восстановление файла подкачки: ' + $expected.Name)
        }
    }
    Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
}
catch {
    $restoreError = $_.Exception.Message
    try {
        $rollbackComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
        $rollbackSettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
        foreach ($item in $rollbackSettings) { Remove-CimInstance -InputObject $item -ErrorAction Stop }
        if ([bool]$currentSnapshot.AutomaticManagedPagefile) {
            Set-CimInstance -InputObject $rollbackComputer -Property @{ AutomaticManagedPagefile = $true } -ErrorAction Stop | Out-Null
        }
        else {
            Set-CimInstance -InputObject $rollbackComputer -Property @{ AutomaticManagedPagefile = $false } -ErrorAction Stop | Out-Null
            foreach ($item in @($currentSnapshot.Settings)) {
                New-CimInstance -ClassName Win32_PageFileSetting -Namespace root/cimv2 -Property @{
                    Name = [string]$item.Name; InitialSize = [uint32]$item.InitialSize; MaximumSize = [uint32]$item.MaximumSize
                } -ErrorAction Stop | Out-Null
            }
        }
        $rollbackVerify = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
        $rollbackVerifySettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
        if ([bool]$rollbackVerify.AutomaticManagedPagefile -ne [bool]$currentSnapshot.AutomaticManagedPagefile -or $rollbackVerifySettings.Count -ne @($currentSnapshot.Settings).Count) {
            throw 'Проверка отката не совпала с исходным состоянием.'
        }
    }
    catch {
        throw ($restoreError + ' Откат не завершился: ' + $_.Exception.Message + '. Резервная копия сохранена: ' + $backupPath)
    }
    throw ('Восстановление отменено; предыдущее состояние сохранено. Причина: ' + $restoreError)
}
exit 3010
";
        return RunElevatedPowerShellAsync(script);
    }

    public async Task<bool> ReadBootLogEnabledAsync()
    {
        var output = await RunElevatedPowerShellWithOutputAsync(@"
$result = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($result -join ' ')) }
$result
");
        var match = Regex.Match(output, @"(?im)^\s*bootlog\s+(Yes|No)\s*$");
        if (!match.Success)
            throw new InvalidOperationException("BCDEdit не вернул явное значение bootlog. Состояние нельзя достоверно определить.");
        return string.Equals(match.Groups[1].Value, "Yes", StringComparison.OrdinalIgnoreCase);
    }

    public Task SetBootLogEnabledAsync(bool enabled)
    {
        var desired = enabled ? "Yes" : "No";
        var script = "$desired = '" + desired + "';" + Environment.NewLine + @"
$current = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($current -join ' ')) }
$currentText = $current -join [Environment]::NewLine
$match = [regex]::Match($currentText, '(?im)^\s*bootlog\s+(\S+)')
$hadValue = $match.Success
$previous = if ($hadValue) { $match.Groups[1].Value } else { $null }
try {
    & bcdedit.exe /set '{current}' bootlog $desired
    if ($LASTEXITCODE -ne 0) { throw 'BCDEdit не применил bootlog.' }
    $verify = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось повторно прочитать BCD.' }
    $verifyMatch = [regex]::Match(($verify -join [Environment]::NewLine), '(?im)^\s*bootlog\s+(\S+)')
    if (-not $verifyMatch.Success -or $verifyMatch.Groups[1].Value -ne $desired) {
        throw 'Новое значение bootlog не подтверждено.'
    }
}
catch {
    $applyError = $_.Exception.Message
    if ($hadValue) {
        & bcdedit.exe /set '{current}' bootlog $previous
        if ($LASTEXITCODE -ne 0) { throw ($applyError + ' Откат прежнего bootlog завершился ошибкой.') }
    }
    else {
        & bcdedit.exe /deletevalue '{current}' bootlog
        if ($LASTEXITCODE -notin @(0, 1)) { throw ($applyError + ' Не удалось удалить bootlog при откате.') }
    }
    $restored = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw ($applyError + ' Не удалось проверить откат BCD.') }
    $restoredMatch = [regex]::Match(($restored -join [Environment]::NewLine), '(?im)^\s*bootlog\s+(\S+)')
    if ($hadValue -and (-not $restoredMatch.Success -or $restoredMatch.Groups[1].Value -ne $previous)) {
        throw ($applyError + ' Прежнее значение bootlog не восстановлено.')
    }
    if (-not $hadValue -and $restoredMatch.Success) {
        throw ($applyError + ' Параметр bootlog остался после отката.')
    }
    throw ('Изменение отменено; исходное значение восстановлено. Причина: ' + $applyError)
}
";
        return RunElevatedPowerShellAsync(script);
    }
    private static void ValidateDomainName(string domain)
    {
        if (string.IsNullOrWhiteSpace(domain) || domain.Length > 253 ||
            !Regex.IsMatch(domain, @"^(?=.{1,253}$)(?:[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?)(?:\.(?:[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?))*$"))
            throw new ArgumentException("Введите корректное доменное имя без протокола и пути.", nameof(domain));
    }

    public Task BlockDomainAsync(string domain)
    {
        ValidateDomainName(domain);
        domain = domain.ToLowerInvariant();
        var begin = "# Assistant BEGIN " + domain;
        var end = "# Assistant END " + domain;
        var script = @"
$path = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
$lines = [System.Collections.Generic.List[string]]::new()
[IO.File]::ReadAllLines($path) | ForEach-Object { $lines.Add($_) }
$begin = '" + begin + @"'
$end = '" + end + @"'
if ($lines.Contains($begin) -or $lines.Contains($end)) { throw 'Этот домен уже имеет блокировку Assistant.' }
$lines.Add($begin)
$lines.Add('0.0.0.0 " + domain + @"')
$lines.Add(':: " + domain + @"')
$lines.Add($end)
[IO.File]::WriteAllLines($path, $lines, [Text.UTF8Encoding]::new($false))
$verify = [IO.File]::ReadAllLines($path)
if ($verify -notcontains $begin -or $verify -notcontains $end -or
    $verify -notcontains '0.0.0.0 " + domain + @"' -or $verify -notcontains ':: " + domain + @"') {
    throw 'Блокировка домена не прошла проверку hosts-файла.'
}
";
        return RunElevatedPowerShellAsync(script);
    }

    public Task UnblockDomainAsync(string domain)
    {
        ValidateDomainName(domain);
        domain = domain.ToLowerInvariant();
        var begin = "# Assistant BEGIN " + domain;
        var end = "# Assistant END " + domain;
        var script = @"
$path = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
$lines = [System.Collections.Generic.List[string]]::new()
[IO.File]::ReadAllLines($path) | ForEach-Object { $lines.Add($_) }
$start = $lines.IndexOf('" + begin + @"')
$finish = $lines.IndexOf('" + end + @"')
if ($start -lt 0 -or $finish -le $start) { throw 'Управляемая Assistant блокировка этого домена не найдена.' }
if ($lines.LastIndexOf('" + begin + @"') -ne $start -or $lines.LastIndexOf('" + end + @"') -ne $finish) {
    throw 'Найдены неоднозначные маркеры. Файл hosts не изменён.'
}
$lines.RemoveRange($start, $finish - $start + 1)
[IO.File]::WriteAllLines($path, $lines, [Text.UTF8Encoding]::new($false))
$verify = [IO.File]::ReadAllLines($path)
if ($verify -contains '" + begin + @"' -or $verify -contains '" + end + @"') {
    throw 'Удаление блокировки не прошло проверку hosts-файла.'
}
";
        return RunElevatedPowerShellAsync(script);
    }


    private const string DisallowRunPolicyPath = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";
    private const string DisallowRunSubKeyName = "DisallowRun";
    private const string AssistantDisallowRunMarker = "AssistantDisallowRunCreated";
    private const string AssistantDisallowRunPrefix = "Assistant_";

    private static readonly HashSet<string> ProtectedBlockedProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "assistant.exe", "explorer.exe", "system", "system idle process", "idle", "dwm.exe",
        "csrss.exe", "wininit.exe", "services.exe", "lsass.exe", "winlogon.exe", "smss.exe",
        "svchost.exe", "taskmgr.exe", "cmd.exe", "powershell.exe", "pwsh.exe", "regedit.exe",
        "mmc.exe", "conhost.exe", "userinit.exe", "logonui.exe", "sihost.exe",
        "startmenuexperiencehost.exe", "shellexperiencehost.exe", "runtimebroker.exe",
        "searchhost.exe", "applicationframehost.exe", "fontdrvhost.exe", "spoolsv.exe"
    };

    public Task<IReadOnlyList<string>> ReadAssistantBlockedProcessesAsync() => Task.Run<IReadOnlyList<string>>(() =>
    {
        using var parent = Registry.CurrentUser.OpenSubKey(DisallowRunPolicyPath, writable: false);
        using var rules = parent?.OpenSubKey(DisallowRunSubKeyName, writable: false);
        if (rules is null)
            return Array.Empty<string>();

        var result = new List<string>();
        foreach (var valueName in rules.GetValueNames().Where(name => name.StartsWith(AssistantDisallowRunPrefix, StringComparison.OrdinalIgnoreCase)))
        {
            if (rules.GetValueKind(valueName) != RegistryValueKind.String ||
                rules.GetValue(valueName) is not string processName ||
                !Regex.IsMatch(processName, @"^[A-Za-z0-9][A-Za-z0-9._-]{0,126}\.exe$", RegexOptions.IgnoreCase))
                throw new InvalidOperationException("Одна из записей блокировки Assistant имеет неизвестный формат.");
            result.Add(processName.ToLowerInvariant());
        }

        return result.OrderBy(name => name, StringComparer.Ordinal).ToArray();
    });

    public async Task SetAssistantBlockedProcessesAsync(string input)
    {
        var requested = Regex.Split(input ?? string.Empty, @"[,;\s]+")
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim().ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();

        foreach (var processName in requested)
        {
            if (!Regex.IsMatch(processName, @"^[a-z0-9][a-z0-9._-]{0,126}\.exe$", RegexOptions.IgnoreCase))
                throw new ArgumentException("Указывайте только имена файлов вида application.exe без пути.", nameof(input));
            if (ProtectedBlockedProcessNames.Contains(processName))
                throw new ArgumentException("Запрещено блокировать системный процесс или компонент Assistant: " + processName, nameof(input));
        }

        await Task.Run(() =>
        {
            using var parent = Registry.CurrentUser.CreateSubKey(DisallowRunPolicyPath, writable: true)
                ?? throw new InvalidOperationException("Не удалось открыть пользовательскую политику Проводника.");
            var policyValue = parent.GetValue(DisallowRunSubKeyName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            var markerValue = parent.GetValue(AssistantDisallowRunMarker, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            var createdPolicy = markerValue is int marker && marker == 1;

            if (requested.Length > 0)
            {
                if (policyValue is null)
                {
                    parent.SetValue(DisallowRunSubKeyName, 1, RegistryValueKind.DWord);
                    parent.SetValue(AssistantDisallowRunMarker, 1, RegistryValueKind.DWord);
                    createdPolicy = true;
                }
                else if (parent.GetValueKind(DisallowRunSubKeyName) != RegistryValueKind.DWord ||
                         policyValue is not int enabled || enabled != 1)
                {
                    throw new InvalidOperationException("В Windows уже задана другая политика DisallowRun. Assistant не будет перезаписывать её.");
                }
            }

            using var rules = parent.CreateSubKey(DisallowRunSubKeyName, writable: true);
            if (rules is null)
                throw new InvalidOperationException("Не удалось открыть список DisallowRun.");

            var previous = rules.GetValueNames()
                .Where(name => name.StartsWith(AssistantDisallowRunPrefix, StringComparison.OrdinalIgnoreCase))
                .ToDictionary(name => name, name => Convert.ToString(rules.GetValue(name)) ?? string.Empty, StringComparer.OrdinalIgnoreCase);

            try
            {
                foreach (var name in previous.Keys)
                    rules.DeleteValue(name, throwOnMissingValue: false);

                for (var index = 0; index < requested.Length; index++)
                    rules.SetValue(AssistantDisallowRunPrefix + (index + 1).ToString("D3"), requested[index], RegistryValueKind.String);
            }
            catch
            {
                foreach (var name in rules.GetValueNames()
                    .Where(name => name.StartsWith(AssistantDisallowRunPrefix, StringComparison.OrdinalIgnoreCase)).ToArray())
                    rules.DeleteValue(name, throwOnMissingValue: false);
                foreach (var entry in previous)
                    rules.SetValue(entry.Key, entry.Value, RegistryValueKind.String);
                throw;
            }

            if (requested.Length == 0)
            {
                var remaining = rules.GetValueNames().Length;
                if (remaining == 0 && createdPolicy)
                {
                    parent.DeleteValue(DisallowRunSubKeyName, throwOnMissingValue: false);
                    parent.DeleteValue(AssistantDisallowRunMarker, throwOnMissingValue: false);
                }
            }
        });

        var actual = await ReadAssistantBlockedProcessesAsync();
        if (!actual.OrderBy(value => value, StringComparer.Ordinal).SequenceEqual(requested, StringComparer.Ordinal))
            throw new InvalidOperationException("Список блокировки не совпадает с фактическими записями реестра.");
    }

    public Task<IReadOnlyList<TaskManagerProcessSnapshot>> ReadTaskManagerProcessesAsync()
    {
        return Task.Run<IReadOnlyList<TaskManagerProcessSnapshot>>(() =>
        {
            var result = new List<TaskManagerProcessSnapshot>();

            foreach (var process in Process.GetProcesses())
            {
                try
                {
                    var processId = process.Id;
                    var name = process.ProcessName;
                    long memoryBytes = 0;
                    TimeSpan? cpuTime = null;
                    bool? isResponding = null;
                    var sessionId = -1;

                    try { memoryBytes = process.WorkingSet64; }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }

                    try { cpuTime = process.TotalProcessorTime; }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }

                    try { sessionId = process.SessionId; }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }

                    try
                    {
                        isResponding = process.MainWindowHandle == IntPtr.Zero || process.Responding;
                    }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }

                    var canTerminate = processId > 4 &&
                        processId != Environment.ProcessId &&
                        !TaskManagerProtectedProcessNames.Contains(name);

                    result.Add(new TaskManagerProcessSnapshot(
                        processId, name, memoryBytes, cpuTime, canTerminate, isResponding,
                        sessionId == 0 || TaskManagerHiddenByDefaultProcessNames.Contains(name)));
                }
                catch (InvalidOperationException)
                {
                    // A process can exit while the snapshot is being collected.
                }
                catch (Win32Exception)
                {
                    // Some protected processes intentionally deny inspection.
                }
                finally
                {
                    process.Dispose();
                }
            }

            return result
                .OrderByDescending(process => process.MemoryBytes)
                .ThenBy(process => process.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        });
    }

    public async Task TerminateTaskManagerProcessAsync(int processId, string expectedProcessName)
    {
        if (processId <= 4 || processId == Environment.ProcessId)
            throw new InvalidOperationException("Завершение системного процесса или самого Assistant запрещено.");
        if (string.IsNullOrWhiteSpace(expectedProcessName))
            throw new ArgumentException("Не задано ожидаемое имя процесса.", nameof(expectedProcessName));

        using var process = Process.GetProcessById(processId);
        if (process.HasExited)
            return;

        var currentProcessName = process.ProcessName;
        if (!string.Equals(currentProcessName, expectedProcessName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Процесс с выбранным PID уже изменился. Обновите список и повторите действие.");

        if (TaskManagerProtectedProcessNames.Contains(currentProcessName))
            throw new InvalidOperationException("Этот системный или оболочечный процесс защищён от завершения.");

        process.Kill(entireProcessTree: false);
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));

        if (!process.HasExited)
            throw new InvalidOperationException("Windows не подтвердила завершение процесса.");
    }

    public Task RemoveUwpAppAsync(string packageName)
    {
        if (!Regex.IsMatch(packageName, "^[A-Za-z0-9._-]+$"))
            throw new ArgumentException("Некорректное имя UWP-пакета.", nameof(packageName));

        var script = $@"
$packages = @(Get-AppxPackage -Name '{packageName}' -ErrorAction Stop |
    Where-Object {{ $_.Name -eq '{packageName}' }})
if ($packages.Count -eq 0) {{
    throw 'Установленный пакет не найден для текущего пользователя.'
}}
foreach ($package in $packages) {{
    Remove-AppxPackage -Package $package.PackageFullName -ErrorAction Stop
}}
$remaining = @(Get-AppxPackage -Name '{packageName}' -ErrorAction Stop |
    Where-Object {{ $_.Name -eq '{packageName}' }})
if ($remaining.Count -gt 0) {{
    throw ('Пакет не удалён для текущего пользователя. Осталось экземпляров: ' + $remaining.Count)
}}";
        // Run in the interactive user's context: an elevated UAC credential prompt can switch HKCU
        // and the AppX package registration to a different administrator account.
        return RunPowerShellAsync(script);
    }

    public Task<bool> IsOneDriveClientInstalledAsync() => Task.Run(() =>
    {
        var localRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "OneDrive");
        var paths = new[]
        {
            Path.Combine(localRoot, "OneDrive.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft OneDrive", "OneDrive.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft OneDrive", "OneDrive.exe")
        };
        if (paths.Any(File.Exists))
            return true;
        try
        {
            return Directory.Exists(localRoot) &&
                Directory.EnumerateFiles(localRoot, "OneDrive.exe", SearchOption.AllDirectories).Any();
        }
        catch
        {
            return false;
        }
    });

    public async Task UninstallOneDriveAsync()
    {
        await RunElevatedPowerShellAsync(@"
$setupCandidates = @(
    (Join-Path $env:SystemRoot 'SysWOW64\OneDriveSetup.exe'),
    (Join-Path $env:SystemRoot 'System32\OneDriveSetup.exe'),
    (Join-Path $env:LocalAppData 'Microsoft\OneDrive\Update\OneDriveSetup.exe')
)
$setup = $setupCandidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $setup) {
    throw 'Не найден OneDriveSetup.exe. Клиент OneDrive не удалён.'
}
Stop-Process -Name OneDrive -Force -ErrorAction SilentlyContinue
$process = Start-Process -FilePath $setup -ArgumentList '/uninstall' -Wait -PassThru -ErrorAction Stop
if ($process.ExitCode -ne 0) {
    throw ('Удаление OneDrive завершилось с кодом ' + $process.ExitCode)
}
Start-Sleep -Seconds 2
if (Get-Process -Name OneDrive -ErrorAction SilentlyContinue) {
    throw 'Процесс OneDrive всё ещё работает после удаления.'
}
");
        if (await IsOneDriveClientInstalledAsync())
            throw new InvalidOperationException("OneDriveSetup завершился, но исполняемый файл OneDrive.exe остался. Папка синхронизации не удалялась.");
    }


    public Task ScheduleShutdownAsync(int seconds, bool restart)
    {
        if (seconds < 60 || seconds > 7 * 24 * 60 * 60)
            throw new ArgumentOutOfRangeException(nameof(seconds), "Таймер должен быть в диапазоне от 1 минуты до 7 дней.");

        return RunShutdownCommandAsync(false, restart ? "/r" : "/s", "/t", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "/c", "Запланированное действие Assistant");
    }

    public Task CancelScheduledShutdownAsync() => RunShutdownCommandAsync(true, "/a");

    private static async Task RunShutdownCommandAsync(bool ignoreNoPendingShutdown, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "shutdown.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Не удалось запустить системную команду shutdown.exe.");

        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await outputTask;
        var error = await errorTask;

        if (process.ExitCode == 1116 && ignoreNoPendingShutdown)
            return;

        if (process.ExitCode != 0)
        {
            var details = string.Join(" ", new[] { error, output }.Where(value => !string.IsNullOrWhiteSpace(value))).Trim();
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(details)
                ? $"Команда Windows завершилась с кодом {process.ExitCode}."
                : details);
        }
    }

    private static async Task<string> RunPowerShellAsync(string script)
    {
        script = "$ErrorActionPreference = 'Stop'; " + script;
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Не удалось запустить PowerShell.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await outputTask;
        var error = await errorTask;

        if (process.ExitCode != 0)
        {
            var cleanError = error;
            var clixmlError = Regex.Match(
                cleanError,
                @"<S S=""Error"">(?<message>.*?)</S>",
                RegexOptions.IgnoreCase | RegexOptions.Singleline);

            if (clixmlError.Success)
            {
                cleanError = System.Net.WebUtility.HtmlDecode(clixmlError.Groups["message"].Value);
            }
            else
            {
                var clixmlStart = cleanError.IndexOf("#< CLIXML", StringComparison.OrdinalIgnoreCase);
                if (clixmlStart >= 0)
                    cleanError = cleanError[..clixmlStart];

                cleanError = cleanError.Trim();
            }

            var firstLine = cleanError.Split(new[] { "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(line => !string.IsNullOrWhiteSpace(line));
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(firstLine)
                ? "Команда PowerShell не выполнена. Проверьте права администратора и доступность компонента Windows."
                : firstLine.Trim());
        }

        return output;
    }

    private static async Task RunElevatedPowerShellAsync(string script)
    {
        script = "$ErrorActionPreference = 'Stop'; " + script +
            "; if ($LASTEXITCODE -ne $null -and $LASTEXITCODE -ne 0) { exit $LASTEXITCODE }";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden
        };

        try
        {
            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Не удалось запустить процесс с правами администратора.");
            await process.WaitForExitAsync();
            if (process.ExitCode is 3010 or 1641)
                throw new WindowsRestartRequiredException(process.ExitCode);
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Операция завершилась с кодом {process.ExitCode}.");
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            throw new OperationCanceledException("Запрос прав администратора был отменён.");
        }
    }
    private static async Task<string> RunElevatedPowerShellWithOutputAsync(string script)
    {
        var outputPath = Path.Combine(Path.GetTempPath(), $"assistant-bcd-{Guid.NewGuid():N}.txt");
        var escapedOutputPath = outputPath.Replace("'", "''");
        script = "$ErrorActionPreference = 'Stop'; $captured = & { " + script +
            " }; $captured | Out-File -LiteralPath '" + escapedOutputPath + "' -Encoding Unicode -Force";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden
        };

        try
        {
            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Не удалось запустить процесс с правами администратора.");
            await process.WaitForExitAsync();
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Операция завершилась с кодом {process.ExitCode}.");
            if (!File.Exists(outputPath))
                throw new InvalidOperationException("Не удалось получить подтверждение от BCDEdit.");

            return await File.ReadAllTextAsync(outputPath, Encoding.Unicode);
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            throw new OperationCanceledException("Запрос прав администратора был отменён.");
        }
        finally
        {
            try
            {
                if (File.Exists(outputPath))
                    File.Delete(outputPath);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public Task UninstallMicrosoftEdgeAsync()
    {
        var script = @"
$programFilesX86 = [Environment]::GetEnvironmentVariable('ProgramFiles(x86)')
$roots = @()
if ($programFilesX86) { $roots += Join-Path $programFilesX86 'Microsoft\Edge\Application' }
if ($env:ProgramFiles) { $roots += Join-Path $env:ProgramFiles 'Microsoft\Edge\Application' }
if ($env:LOCALAPPDATA) { $roots += Join-Path $env:LOCALAPPDATA 'Microsoft\Edge\Application' }
$roots = @($roots | Where-Object { Test-Path -LiteralPath $_ -ErrorAction Stop } | Select-Object -Unique)
$installations = @()
foreach ($root in $roots) {
    $versions = @(Get-ChildItem -LiteralPath $root -Directory -ErrorAction Stop |
        Sort-Object { try { [version]$_.Name } catch { [version]'0.0' } } -Descending)
    foreach ($version in $versions) {
        $setup = Join-Path $version.FullName 'Installer\setup.exe'
        if (Test-Path -LiteralPath $setup -ErrorAction Stop) {
            $systemLevel = $root -like (Join-Path $env:ProgramFiles '*') -or
                ($programFilesX86 -and $root -like (Join-Path $programFilesX86 '*'))
            $installations += [pscustomobject]@{ Root = $root; Setup = $setup; SystemLevel = [bool]$systemLevel }
            break
        }
    }
}
if ($installations.Count -eq 0) { throw 'Не найден штатный установщик Microsoft Edge. Удаление невозможно.' }
foreach ($install in $installations) {
    $arguments = @('--uninstall', '--msedge', '--force-uninstall', '--verbose-logging')
    if ($install.SystemLevel) { $arguments += '--system-level' } else { $arguments += '--user-level' }
    $process = Start-Process -FilePath $install.Setup -ArgumentList $arguments -Wait -PassThru -WindowStyle Hidden
    if ($process.ExitCode -ne 0) { throw ('Деинсталлятор Edge завершился с кодом ' + $process.ExitCode) }
}
Start-Sleep -Seconds 2
$remaining = @()
foreach ($root in $roots) {
    $versionDirectories = @(Get-ChildItem -LiteralPath $root -Directory -ErrorAction Stop)
    foreach ($versionDirectory in $versionDirectories) {
        $browser = Join-Path $versionDirectory.FullName 'msedge.exe'
        if (Test-Path -LiteralPath $browser -ErrorAction Stop) { $remaining += $browser }
    }
}
if ($remaining.Count -gt 0) { throw ('Браузер Edge всё ещё присутствует: ' + ($remaining -join '; ') + '. Возможно, удаление запрещено версией Windows или политикой организации.') }
";
        return RunElevatedPowerShellAsync(script);
    }

    public Task SetLegacyBootMenuAsync(bool enabled)
    {
        var desired = enabled ? "Legacy" : "Standard";
        var script = "$desired = '" + desired + "';\n" + @"
$current = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($current -join ' ')) }
$currentText = $current -join [Environment]::NewLine
$match = [regex]::Match($currentText, '(?im)^\s*bootmenupolicy\s+(\S+)')
$hadValue = $match.Success
$previous = if ($hadValue) { $match.Groups[1].Value } else { $null }
try {
    & bcdedit.exe /set '{current}' bootmenupolicy $desired
    if ($LASTEXITCODE -ne 0) { throw 'BCDEdit не применил bootmenupolicy.' }
    $verify = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD: ' + ($verify -join ' ')) }
    $verifyText = $verify -join [Environment]::NewLine
    if ($verifyText -notmatch ('(?im)^\s*bootmenupolicy\s+' + [regex]::Escape($desired) + '\s*$')) {
        throw 'Новое значение bootmenupolicy не подтверждено.'
    }
}
catch {
    $applyError = $_.Exception.Message
    if ($hadValue) {
        & bcdedit.exe /set '{current}' bootmenupolicy $previous
        if ($LASTEXITCODE -ne 0) { throw ($applyError + ' Откат прежнего bootmenupolicy также завершился ошибкой.') }
    } else {
        & bcdedit.exe /deletevalue '{current}' bootmenupolicy
        if ($LASTEXITCODE -notin @(0, 1)) { throw ($applyError + ' Не удалось удалить параметр при откате.') }
    }
    $restored = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw ($applyError + ' Не удалось проверить откат BCD.') }
    $restoredText = $restored -join [Environment]::NewLine
    $restoredMatch = [regex]::Match($restoredText, '(?im)^\s*bootmenupolicy\s+(\S+)')
    if ($hadValue -and (-not $restoredMatch.Success -or $restoredMatch.Groups[1].Value -ne $previous)) {
        throw ($applyError + ' Прежнее значение BCD не восстановлено.')
    }
    if (-not $hadValue -and $restoredMatch.Success) {
        throw ($applyError + ' Параметр BCD остался после отката.')
    }
    throw ('Операция отменена; прежнее состояние BCD восстановлено. Причина: ' + $applyError)
}
";
        return RunElevatedPowerShellAsync(script);
    }


}) } | Select-Object -First 1
            if ($line -and $line -match ('^\s*' + [regex]::Escape($element) + '\s+(.+?)\s*
    {
        const string script = """
$globalOutput = & bcdedit.exe /enum {globalsettings} 2>&1
if ($LASTEXITCODE -ne 0) { throw ($globalOutput -join [Environment]::NewLine) }
$currentOutput = & bcdedit.exe /enum {current} 2>&1
if ($LASTEXITCODE -ne 0) { throw ($currentOutput -join [Environment]::NewLine) }
$elements = @('custom:16000069', 'nobootuxprogress', 'quietboot')
$enabled = $false
foreach ($line in @($globalOutput) + @($currentOutput)) {
    $parts = @($line.Trim() -split ' +')
    if ($parts.Count -ge 2 -and $parts[0] -in $elements) {
        if ($parts[-1] -notin @('No', 'Off', '0', 'False')) { $enabled = $true }
    }
}
if ($enabled) { 'True' } else { 'False' }
""";
        return ParseBooleanOutput(await RunElevatedPowerShellWithOutputAsync(script), "параметр загрузки Windows");
    }

    public async Task<bool> SetBootAnimationDisabledAsync(bool disabled)
    {
        var script = BuildBootBcdTransactionScript(disabled,
            ("{globalsettings}", "custom:16000069",
                new[] { "custom:16000069", "nobootuxprogress", "quietboot" }),
            ("{current}", "quietboot", new[] { "quietboot" }));
        var actual = await RunElevatedPowerShellWithOutputAsync(script);
        return ParseBooleanOutput(actual, "проверка параметра загрузки Windows");
    }

    public async Task<bool> GetVerboseStatusEnabledAsync()
    {
        const string script = @"
$path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System'
$value = $null
if (Test-Path -LiteralPath $path -ErrorAction Stop) {
    $key = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($key.GetValueNames() -contains 'VerboseStatus') { $value = $key.GetValue('VerboseStatus') }
}
if ($null -eq $value) { 'False' }
elseif ($value -is [int] -and $value -in @(0, 1)) { $value -eq 1 }
else { throw 'Некорректное значение VerboseStatus.' }
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "подробные системные сообщения");
    }

    public Task SetVerboseStatusEnabledAsync(bool enabled)
    {
        const string path = @"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
        var script = enabled
            ? $"New-Item -Path '{path}' -Force | Out-Null; New-ItemProperty -Path '{path}' -Name VerboseStatus -PropertyType DWord -Value 1 -Force | Out-Null"
            : $"if (Test-Path -LiteralPath '{path}' -ErrorAction Stop) {{ $key = Get-Item -LiteralPath '{path}' -ErrorAction Stop; if ($key.GetValueNames() -contains 'VerboseStatus') {{ Remove-ItemProperty -LiteralPath '{path}' -Name VerboseStatus -ErrorAction Stop }} }}";
        return RunElevatedPowerShellAsync(script);
    }

    private static void NotifyPersonalizationChanged()
    {
        SendMessageTimeout(new IntPtr(0xFFFF), 0x001A, UIntPtr.Zero, "ImmersiveColorSet", 0x0002, 5000, out _);
    }

    public Task<bool> GetTelemetryRestrictedAsync()
    {
        var requirements = new (string Path, string Name, int Value)[]
        {
            (@"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "AllowTelemetry", 0),
            (@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "AllowTelemetry", 0),
            (@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "MaxTelemetryAllowed", 0),
            (@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "DoNotShowFeedbackNotifications", 1),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "AITEnable", 0),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "AllowTelemetry", 0),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisableEngine", 1),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisableInventory", 1),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisablePCA", 1),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisableUAR", 1)
        };

        foreach (var requirement in requirements)
        {
            using var key = Registry.LocalMachine.OpenSubKey(requirement.Path, writable: false);
            var raw = key?.GetValue(requirement.Name);
            if (raw is null)
                return Task.FromResult(false);
            if (raw is not int value)
                throw new InvalidOperationException("Windows вернула некорректное значение политики " + requirement.Name + ".");
            if (value != requirement.Value)
                return Task.FromResult(false);
        }

        return Task.FromResult(true);
    }

    public async Task SetTelemetryRestrictedAsync(bool restricted)
    {
        var script = "$restricted = " + (restricted ? "$true" : "$false") + @"
$items = @(
    @{ Path = 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Policies\DataCollection'; Name = 'AllowTelemetry'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection'; Name = 'AllowTelemetry'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection'; Name = 'MaxTelemetryAllowed'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection'; Name = 'DoNotShowFeedbackNotifications'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'AITEnable'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'AllowTelemetry'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisableEngine'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisableInventory'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisablePCA'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisableUAR'; Value = 1 }
)
foreach ($item in $items) {
    New-Item -Path $item.Path -Force -ErrorAction Stop | Out-Null
    $value = if ($restricted) { $item.Value } else { 1 - $item.Value }
    New-ItemProperty -Path $item.Path -Name $item.Name -PropertyType DWord -Value $value -Force -ErrorAction Stop | Out-Null
}
";
        await RunElevatedPowerShellAsync(script);
        if (await GetTelemetryRestrictedAsync() != restricted)
            throw new InvalidOperationException("Windows не подтвердила изменение полного набора политик телеметрии.");
    }

    public Task<bool> GetBingSearchDisabledAsync()
    {
        using var key = Registry.CurrentUser.OpenSubKey(
            @"Software\Policies\Microsoft\Windows\Explorer",
            writable: false);
        var value = key?.GetValue("DisableSearchBoxSuggestions");
        if (value is null)
            return Task.FromResult(false);
        if (value is not int number || number is not (0 or 1))
            throw new InvalidOperationException("В реестре сохранено некорректное значение Bing Search.");

        return Task.FromResult(number == 1);
    }

    public Task<bool> GetTaskViewAndWidgetsHiddenAsync()
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
        using var key = Registry.CurrentUser.OpenSubKey(path, writable: false);
        var taskView = key?.GetValue("ShowTaskViewButton", 1) ?? 1;
        var widgets = key?.GetValue("TaskbarDa", 1) ?? 1;
        var chat = key?.GetValue("TaskbarMn", 1) ?? 1;

        if (taskView is not int taskViewValue || taskViewValue is not (0 or 1) ||
            widgets is not int widgetsValue || widgetsValue is not (0 or 1) ||
            chat is not int chatValue || chatValue is not (0 or 1))
            throw new InvalidOperationException("Windows вернула некорректное состояние кнопок панели задач.");

        return Task.FromResult(taskViewValue == 0 && widgetsValue == 0 && chatValue == 0);
    }

    public Task SetTaskViewAndWidgetsHiddenAsync(bool hidden)
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
        using var key = Registry.CurrentUser.CreateSubKey(path, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть настройки панели задач.");
        var value = hidden ? 0 : 1;
        key.SetValue("ShowTaskViewButton", value, RegistryValueKind.DWord);
        key.SetValue("TaskbarDa", value, RegistryValueKind.DWord);
        key.SetValue("TaskbarMn", value, RegistryValueKind.DWord);
        return Task.CompletedTask;
    }

    public Task<bool> GetSearchAdsDisabledAsync()
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\SearchSettings";
        using var key = Registry.CurrentUser.OpenSubKey(path, writable: false);
        var value = key?.GetValue("IsDynamicSearchBoxEnabled", 1) ?? 1;
        if (value is not int number || number is not (0 or 1))
            throw new InvalidOperationException("Windows вернула некорректное состояние рекламы в поиске.");
        return Task.FromResult(number == 0);
    }

    public Task SetSearchAdsDisabledAsync(bool disabled)
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\SearchSettings";
        using var key = Registry.CurrentUser.CreateSubKey(path, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть настройки поиска Windows.");
        key.SetValue("IsDynamicSearchBoxEnabled", disabled ? 0 : 1, RegistryValueKind.DWord);
        return Task.CompletedTask;
    }

    public Task<bool> GetClipboardHistoryEnabledAsync()
    {
        const string path = @"Software\Microsoft\Clipboard";
        using var key = Registry.CurrentUser.OpenSubKey(path, writable: false);
        var value = key?.GetValue("EnableClipboardHistory", 0) ?? 0;
        if (value is not int number || number is not (0 or 1))
            throw new InvalidOperationException("Windows вернула некорректное состояние истории буфера обмена.");
        return Task.FromResult(number == 1);
    }

    public Task SetClipboardHistoryEnabledAsync(bool enabled)
    {
        const string path = @"Software\Microsoft\Clipboard";
        using var key = Registry.CurrentUser.CreateSubKey(path, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть настройки буфера обмена.");
        key.SetValue("EnableClipboardHistory", enabled ? 1 : 0, RegistryValueKind.DWord);
        return Task.CompletedTask;
    }

    public Task SetBingSearchDisabledAsync(bool disabled)
    {
        const string keyPath = @"HKCU\Software\Policies\Microsoft\Windows\Explorer";
        var script = disabled
            ? $"& reg.exe add '{keyPath}' /v DisableSearchBoxSuggestions /t REG_DWORD /d 1 /f; if ($LASTEXITCODE -ne 0) {{ exit $LASTEXITCODE }}"
            : $"& reg.exe query '{keyPath}' /v DisableSearchBoxSuggestions *> $null; if ($LASTEXITCODE -eq 0) {{ & reg.exe delete '{keyPath}' /v DisableSearchBoxSuggestions /f; if ($LASTEXITCODE -ne 0) {{ exit $LASTEXITCODE }} }}";
        return RunPowerShellAsync(script);
    }

    public async Task<bool> GetChkdskTimeoutIs60Async()
    {
        const string script = @"
$path = 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager'
$value = $null
if (Test-Path -LiteralPath $path -ErrorAction Stop) {
    $key = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($key.GetValueNames() -contains 'AutoChkTimeOut') { $value = $key.GetValue('AutoChkTimeOut') }
}
if ($null -eq $value) { 'False' }
elseif ($value -is [int] -and $value -ge 0 -and $value -le 600) { $value -eq 60 }
else { throw 'Некорректное значение AutoChkTimeOut.' }
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "таймаут CHKDSK");
    }

    public Task SetChkdskTimeoutIs60Async(bool enabled)
    {
        const string path = "HKLM:\\SYSTEM\\CurrentControlSet\\Control\\Session Manager";
        var script = enabled
            ? $"New-Item -Path '{path}' -Force | Out-Null; New-ItemProperty -Path '{path}' -Name AutoChkTimeOut -PropertyType DWord -Value 60 -Force | Out-Null"
            : $"if (Test-Path -LiteralPath '{path}' -ErrorAction Stop) {{ $key = Get-Item -LiteralPath '{path}' -ErrorAction Stop; if ($key.GetValueNames() -contains 'AutoChkTimeOut') {{ Remove-ItemProperty -LiteralPath '{path}' -Name AutoChkTimeOut -ErrorAction Stop }} }}";
        return RunElevatedPowerShellAsync(script);
    }

    public async Task<bool> GetStickyKeysEnabledAsync()
    {
        const string script = @"
$path = 'HKCU:\Control Panel\Accessibility\StickyKeys'
$flags = $null
if (Test-Path -LiteralPath $path -ErrorAction Stop) {
    $key = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($key.GetValueNames() -contains 'Flags') { $flags = $key.GetValue('Flags') }
}
if ($null -eq $flags) { 'False' }
elseif ($flags -is [string]) {
    $parsedFlags = 0
    if (-not [int]::TryParse($flags, [ref]$parsedFlags) -or $parsedFlags -lt 0 -or $parsedFlags -gt 65535) {
        throw 'Некорректное значение Flags для залипания клавиш.'
    }
    ($parsedFlags -band 1) -eq 1
} else { throw 'Некорректный тип Flags для залипания клавиш.' }
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "залипание клавиш");
    }

    public Task SetStickyKeysEnabledAsync(bool enabled)
    {
        var flags = enabled ? "511" : "506";
        var script = $"New-Item -Path 'HKCU:\\Control Panel\\Accessibility\\StickyKeys' -Force | Out-Null; New-ItemProperty -Path 'HKCU:\\Control Panel\\Accessibility\\StickyKeys' -Name Flags -PropertyType String -Value '{flags}' -Force | Out-Null";
        return RunPowerShellAsync(script);
    }

    public async Task<bool> GetHibernationEnabledAsync()
    {
        const string script = @"
$path = 'HKLM:\SYSTEM\CurrentControlSet\Control\Power'
$value = $null
if (Test-Path -LiteralPath $path -ErrorAction Stop) {
    $key = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($key.GetValueNames() -contains 'HibernateEnabled') { $value = $key.GetValue('HibernateEnabled') }
}
if ($null -eq $value) { 'False' }
elseif ($value -is [int] -and $value -in @(0, 1)) { $value -eq 1 }
else { throw 'Windows вернула некорректное значение HibernateEnabled.' }
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "гибернация");
    }

    public Task SetHibernationEnabledAsync(bool enabled) =>
        RunElevatedPowerShellAsync(enabled ? "powercfg.exe /hibernate on" : "powercfg.exe /hibernate off");

    public async Task RestartExplorerAsync()
    {
        var currentSession = Process.GetCurrentProcess().SessionId;

        static bool HasExplorerInSession(int sessionId)
        {
            var found = false;
            foreach (var process in Process.GetProcessesByName("explorer"))
            {
                try
                {
                    if (!process.HasExited && process.SessionId == sessionId)
                        found = true;
                }
                catch
                {
                }
                finally
                {
                    process.Dispose();
                }
            }
            return found;
        }

        var processes = Process.GetProcessesByName("explorer");
        foreach (var process in processes)
        {
            var shouldStop = false;
            try
            {
                shouldStop = !process.HasExited && process.SessionId == currentSession;
            }
            catch
            {
                shouldStop = false;
            }
            try
            {
                if (!shouldStop)
                    continue;
                process.Kill();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException("Не удалось корректно завершить Проводник. Перезапуск отменён: " + exception.Message, exception);
            }
            finally
            {
                process.Dispose();
            }
        }

        await Task.Delay(1500);
        if (!HasExplorerInSession(currentSession))
        {
            var explorerPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            if (!File.Exists(explorerPath))
                throw new FileNotFoundException("Не найден файл explorer.exe.", explorerPath);
            Process.Start(new ProcessStartInfo(explorerPath) { UseShellExecute = true });
        }

        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (HasExplorerInSession(currentSession))
                return;
            await Task.Delay(500);
        }
        throw new InvalidOperationException("Проводник не запустился после перезапуска. Запустите explorer.exe вручную.");
    }

    public Task RunSfcAsync() => RunElevatedPowerShellAsync("sfc.exe /scannow");

    public Task RunDismRestoreHealthAsync() => RunElevatedPowerShellAsync(
        "dism.exe /Online /Cleanup-Image /RestoreHealth");

    public async Task CleanupUserTempAsync()
    {
        const string script = @"
$tempPath = [System.IO.Path]::GetTempPath()
if (-not (Test-Path -LiteralPath $tempPath -PathType Container -ErrorAction Stop)) {
    throw 'Папка TEMP недоступна.'
}

$failures = [System.Collections.Generic.List[string]]::new()
$items = Get-ChildItem -LiteralPath $tempPath -Force -ErrorAction Stop
foreach ($item in $items) {
    try {
        Remove-Item -LiteralPath $item.FullName -Recurse -Force -ErrorAction Stop
    }
    catch {
        $failures.Add(('{0}: {1}' -f $item.Name, $_.Exception.Message))
    }
}

if ($failures.Count -gt 0) {
    $details = ($failures | Select-Object -First 5) -join '; '
    throw ('Не удалось удалить {0} объект(ов) TEMP. {1}' -f $failures.Count, $details)
}
";
        await RunPowerShellAsync(script);
    }


    private static string PipCacheDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "pip", "Cache");

    private static string ThumbnailCacheDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Windows", "Explorer");

    private static bool DirectoryExistsStrict(string directory)
    {
        try
        {
            var attributes = File.GetAttributes(directory);
            if ((attributes & FileAttributes.Directory) == 0)
                throw new IOException("Ожидался каталог: " + directory);
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static Task<long> GetDirectorySizeAsync(string directory, string searchPattern = "*") => Task.Run(() =>
    {
        if (!DirectoryExistsStrict(directory))
            return 0L;

        long total = 0;
        foreach (var file in Directory.EnumerateFiles(directory, searchPattern, SearchOption.AllDirectories))
            total = checked(total + new FileInfo(file).Length);
        return total;
    });

    public Task<long> GetPipCacheSizeAsync() => GetDirectorySizeAsync(PipCacheDirectory);

    public Task<long> GetThumbnailCacheSizeAsync() => GetDirectorySizeAsync(ThumbnailCacheDirectory, "thumbcache*.db");

    private static Task CleanDirectoryContentsAsync(string directory, string searchPattern = "*") => Task.Run(() =>
    {
        if (!DirectoryExistsStrict(directory))
            return;

        var failures = new List<string>();
        var files = Directory.EnumerateFiles(directory, searchPattern, SearchOption.AllDirectories).ToArray();
        foreach (var file in files)
        {
            try { File.Delete(file); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failures.Add(Path.GetFileName(file) + ": " + exception.Message);
            }
        }

        if (searchPattern == "*")
        {
            var subdirectories = Directory.EnumerateDirectories(directory, "*", SearchOption.AllDirectories)
                .OrderByDescending(path => path.Length).ToArray();
            foreach (var subdirectory in subdirectories)
            {
                try { Directory.Delete(subdirectory, false); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    failures.Add(Path.GetFileName(subdirectory) + ": " + exception.Message);
                }
            }
        }

        if (failures.Count > 0)
            throw new IOException("Не удалось удалить часть файлов кэша: " + string.Join("; ", failures.Take(5)));
    });

    public Task CleanPipCacheAsync() => CleanDirectoryContentsAsync(PipCacheDirectory);

    public Task CleanThumbnailCacheAsync() => CleanDirectoryContentsAsync(ThumbnailCacheDirectory, "thumbcache*.db");

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? rootPath, uint flags);

    public Task EmptyRecycleBinAsync() => Task.Run(() =>
    {
        const uint noConfirmation = 0x00000001;
        const uint noProgressUi = 0x00000002;
        const uint noSound = 0x00000004;
        var result = SHEmptyRecycleBin(IntPtr.Zero, null, noConfirmation | noProgressUi | noSound);
        if (result < 0)
            Marshal.ThrowExceptionForHR(result);
    });

    public async Task<string> CreateBatteryReportAsync()
    {
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (string.IsNullOrWhiteSpace(documents))
            throw new DirectoryNotFoundException("Не удалось определить папку «Документы».");

        var reportDirectory = Path.Combine(documents, "Assistant Reports");
        Directory.CreateDirectory(reportDirectory);
        var reportPath = Path.Combine(reportDirectory, "battery-report-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".html");
        var startInfo = new ProcessStartInfo
        {
            FileName = "powercfg.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("/batteryreport");
        startInfo.ArgumentList.Add("/output");
        startInfo.ArgumentList.Add(reportPath);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Не удалось запустить powercfg.exe.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        if (process.ExitCode != 0 || !File.Exists(reportPath) || new FileInfo(reportPath).Length == 0)
            throw new InvalidOperationException("powercfg не сформировал отчёт. " + (stderr + " " + stdout).Trim());
        return reportPath;
    }

    public Task<long> GetUserTempSizeAsync() => Task.Run(() =>
    {
        var tempPath = Path.GetTempPath();
        if (!Directory.Exists(tempPath))
            throw new DirectoryNotFoundException("Папка TEMP не найдена или недоступна.");

        long totalBytes = 0;
        var pending = new Stack<string>();
        pending.Push(tempPath);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            foreach (var file in Directory.EnumerateFiles(directory))
                totalBytes = checked(totalBytes + new FileInfo(file).Length);

            foreach (var child in Directory.EnumerateDirectories(directory))
                pending.Push(child);
        }

        return totalBytes;
    });


    private static async Task<string> RunPowerCfgAsync(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo { FileName = "powercfg.exe", UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Не удалось запустить powercfg.exe.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await outputTask;
        var error = await errorTask;
        if (process.ExitCode != 0) throw new InvalidOperationException(string.Join(" ", new[] { error, output }.Where(value => !string.IsNullOrWhiteSpace(value))).Trim());
        return output.Trim();
    }

    private static Guid ParsePowerCfgGuid(string output, string description)
    {
        var match = Regex.Match(output, @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
        return match.Success && Guid.TryParse(match.Value, out var value) ? value : throw new InvalidOperationException("Не удалось определить GUID: " + description + ".");
    }

    private static Guid? FindUltimatePerformanceGuid(string output)
    {
        foreach (var line in output.Split(new[] { "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.Contains("Ultimate Performance", StringComparison.OrdinalIgnoreCase) && !line.Contains("Максимальная производительность", StringComparison.OrdinalIgnoreCase)) continue;
            var match = Regex.Match(line, @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
            if (match.Success && Guid.TryParse(match.Value, out var value)) return value;
        }
        return null;
    }

    public async Task<UltimatePerformancePlanState> ReadUltimatePerformancePlanStateAsync()
    {
        var active = ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "активная схема");
        var target = FindUltimatePerformanceGuid(await RunPowerCfgAsync("/list"));
        return new UltimatePerformancePlanState(target.HasValue && active == target.Value, File.Exists(UltimatePerformanceBackupPath));
    }

    public async Task EnableUltimatePerformancePlanAsync()
    {
        if (File.Exists(UltimatePerformanceBackupPath)) throw new InvalidOperationException("Сначала восстановите предыдущую схему питания.");
        var previous = ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "активная схема");
        var target = FindUltimatePerformanceGuid(await RunPowerCfgAsync("/list"));
        if (!target.HasValue) target = ParsePowerCfgGuid(await RunPowerCfgAsync("/duplicatescheme", "e9a42b02-d5df-448d-aa00-03f14749eb61"), "созданная схема");
        if (target.Value == previous) return;
        Directory.CreateDirectory(Path.GetDirectoryName(UltimatePerformanceBackupPath)!);
        await File.WriteAllTextAsync(UltimatePerformanceBackupPath, previous.ToString("D"));
        try
        {
            await RunPowerCfgAsync("/setactive", target.Value.ToString("D"));
            if (ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "активная схема") != target.Value)
                throw new InvalidOperationException("Windows не подтвердила включение схемы максимальной производительности.");
        }
        catch (Exception applyException)
        {
            try
            {
                await RunPowerCfgAsync("/setactive", previous.ToString("D"));
                if (ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "восстановленная схема") != previous)
                    throw new InvalidOperationException("Исходная схема не восстановлена.");
                File.Delete(UltimatePerformanceBackupPath);
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException("Не удалось включить схему и подтвердить возврат предыдущей. Резервная копия сохранена.", applyException, rollbackException);
            }
            throw;
        }
    }

    public async Task RestorePreviousPowerPlanAsync()
    {
        if (!File.Exists(UltimatePerformanceBackupPath)) throw new InvalidOperationException("Резервная копия предыдущей схемы не найдена.");
        var value = (await File.ReadAllTextAsync(UltimatePerformanceBackupPath)).Trim();
        if (!Guid.TryParse(value, out var previous)) throw new InvalidOperationException("Резервная копия схемы повреждена.");
        await RunPowerCfgAsync("/setactive", previous.ToString("D"));
        if (ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "восстановленная схема") != previous)
            throw new InvalidOperationException("Windows не подтвердила восстановление предыдущей схемы.");
        File.Delete(UltimatePerformanceBackupPath);
    }

    public async Task<AdvancedBootOptionsState> ReadAdvancedBootOptionsStateAsync()
    {
        const string script = @"
$output = & bcdedit.exe /enum '{globalsettings}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($output -join ' ')) }
$match = [regex]::Match(($output -join [Environment]::NewLine), '(?im)^\s*advancedoptions\s+(Yes|No|true|false)\s*$')
if (-not $match.Success) { 'Absent' } else { $match.Groups[1].Value }
";
        var value = (await RunPowerShellAsync(script)).Trim();
        bool? enabled = value.Equals("Yes", StringComparison.OrdinalIgnoreCase) || value.Equals("true", StringComparison.OrdinalIgnoreCase) ? true :
            value.Equals("No", StringComparison.OrdinalIgnoreCase) || value.Equals("false", StringComparison.OrdinalIgnoreCase) ? false :
            value.Equals("Absent", StringComparison.OrdinalIgnoreCase) ? null :
            throw new InvalidOperationException("Не удалось распознать advancedoptions.");
        return new AdvancedBootOptionsState(enabled, File.Exists(AdvancedBootOptionsBackupPath));
    }

    private async Task ApplyAdvancedBootValueAsync(string value)
    {
        if (value is not ("Absent" or "Yes" or "No" or "true" or "false")) throw new InvalidOperationException("Недопустимое значение advancedoptions.");
        var script = value == "Absent"
            ? @"
$output = & bcdedit.exe /enum '{globalsettings}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($output -join ' ')) }
$match = [regex]::Match(($output -join [Environment]::NewLine), '(?im)^\s*advancedoptions\s+(Yes|No|true|false)\s*$')
if ($match.Success) {
    & bcdedit.exe /deletevalue '{globalsettings}' advancedoptions 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось удалить advancedoptions.' }
}
"
            : "$value = '" + value + @"'
& bcdedit.exe /set '{globalsettings}' advancedoptions $value 2>&1 | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'BCDEdit не смог изменить advancedoptions.' }
";
        await RunElevatedPowerShellAsync(script);
        var actual = await ReadAdvancedBootOptionsStateAsync();
        var expected = value == "Absent" ? (bool?)null : value == "Yes" || value == "true";
        if (actual.Enabled != expected) throw new InvalidOperationException("Windows не подтвердила advancedoptions.");
    }

    public async Task SetAdvancedBootOptionsAsync(bool enabled)
    {
        var previous = await ReadAdvancedBootOptionsStateAsync();
        var hadBackup = File.Exists(AdvancedBootOptionsBackupPath);
        if (!hadBackup)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(AdvancedBootOptionsBackupPath)!);
            await File.WriteAllTextAsync(AdvancedBootOptionsBackupPath, previous.Enabled switch { true => "Yes", false => "No", null => "Absent" });
        }
        try { await ApplyAdvancedBootValueAsync(enabled ? "Yes" : "No"); }
        catch (OperationCanceledException)
        {
            if (!hadBackup && File.Exists(AdvancedBootOptionsBackupPath))
                File.Delete(AdvancedBootOptionsBackupPath);
            throw;
        }
        catch (Exception applyException)
        {
            try
            {
                var rollbackValue = previous.Enabled switch { true => "Yes", false => "No", null => "Absent" };
                await ApplyAdvancedBootValueAsync(rollbackValue);
                if (!hadBackup && File.Exists(AdvancedBootOptionsBackupPath))
                    File.Delete(AdvancedBootOptionsBackupPath);
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException("Не удалось изменить advancedoptions и подтвердить возврат состояния до операции. Резервная копия сохранена.", applyException, rollbackException);
            }
            throw;
        }
    }

    public async Task RestoreAdvancedBootOptionsAsync()
    {
        if (!File.Exists(AdvancedBootOptionsBackupPath)) throw new InvalidOperationException("Резервная копия advancedoptions не найдена.");
        var saved = (await File.ReadAllTextAsync(AdvancedBootOptionsBackupPath)).Trim();
        await ApplyAdvancedBootValueAsync(saved);
        File.Delete(AdvancedBootOptionsBackupPath);
    }

    public async Task<WindowsPerformanceSnapshot> ReadPerformanceSnapshotAsync()
    {
        const string script = @"
function Read-Index($subgroup, $setting) {
  $query = & powercfg.exe /query SCHEME_CURRENT $subgroup $setting 2>&1
  if ($LASTEXITCODE -ne 0) { throw ('powercfg /query failed: ' + ($query -join ' ')) }
  $text = $query -join ' '
  $indexes = [regex]::Matches($text, '0x([0-9a-fA-F]+)')
  if ($indexes.Count -lt 2) {
    throw ('Could not parse AC/DC indexes from powercfg output: ' + $text)
  }
  $ac = $indexes[$indexes.Count - 2].Groups[1].Value
  $dc = $indexes[$indexes.Count - 1].Groups[1].Value
  return @([Convert]::ToInt64($ac, 16), [Convert]::ToInt64($dc, 16))
}
$processor = Read-Index '54533251-82be-4824-96c1-47b60b740d00' 'bc5038f7-23e0-4960-96da-33abaf5935ec'
$sleep = Read-Index '238c9fa8-0aad-41ed-83f4-97be242c8f20' '29f6c1db-86da-48c5-9fdb-f2b67b1f44da'
$display = Read-Index '7516b95f-f776-4464-8c53-06167f40cc99' '3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e'
'{0}|{1}|{2}|{3}|{4}|{5}' -f $processor[0],$processor[1],$sleep[0],$sleep[1],$display[0],$display[1]
";
        var output = (await RunPowerShellAsync(script)).Trim();
        var values = output.Split('|');
        if (values.Length != 6 || values.Any(value => !int.TryParse(value, out _)))
            throw new InvalidOperationException("Не удалось прочитать все параметры активной схемы электропитания.");

        var numbers = values.Select(value => int.Parse(value, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        if (numbers[0] is < 1 or > 100 || numbers[1] is < 1 or > 100 ||
            numbers.Skip(2).Any(value => value < 0))
            throw new InvalidOperationException("Windows вернула некорректные значения схемы электропитания.");

        return new WindowsPerformanceSnapshot(numbers[0], numbers[1], numbers[2], numbers[3],
            numbers[4], numbers[5], File.Exists(PowerTimerBackupPath));
    }

    public async Task SetProcessorLimitAsync(int percent)
    {
        if (percent is < 10 or > 100)
            throw new ArgumentOutOfRangeException(nameof(percent), "Процент должен быть от 10 до 100.");

        var before = await ReadPerformanceSnapshotAsync();
        try
        {
            await SetProcessorLimitValuesAsync(percent, percent);
            var actual = await ReadPerformanceSnapshotAsync();
            if (actual.ProcessorAcPercent != percent || actual.ProcessorDcPercent != percent)
                throw new InvalidOperationException("Windows не подтвердила новое ограничение процессора для обоих режимов питания.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception applyException)
        {
            try
            {
                await SetProcessorLimitValuesAsync(before.ProcessorAcPercent, before.ProcessorDcPercent);
                var restored = await ReadPerformanceSnapshotAsync();
                if (restored.ProcessorAcPercent != before.ProcessorAcPercent ||
                    restored.ProcessorDcPercent != before.ProcessorDcPercent)
                    throw new InvalidOperationException("Windows не подтвердила восстановление исходных ограничений процессора.");
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Не удалось применить ограничение процессора, а автоматическое восстановление исходных значений не подтверждено.",
                    applyException, rollbackException);
            }

            throw;
        }
    }

    private static Task SetProcessorLimitValuesAsync(int acPercent, int dcPercent)
    {
        if (acPercent is < 1 or > 100 || dcPercent is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(acPercent), "Исходные значения процессора вне допустимого диапазона.");

        const string subgroup = "54533251-82be-4824-96c1-47b60b740d00";
        const string setting = "bc5038f7-23e0-4960-96da-33abaf5935ec";
        var ac = acPercent.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var dc = dcPercent.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return RunElevatedPowerShellAsync(
            $"powercfg.exe /setacvalueindex SCHEME_CURRENT {subgroup} {setting} {ac}; " +
            $"if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось задать ограничение процессора для сети.' }}; " +
            $"powercfg.exe /setdcvalueindex SCHEME_CURRENT {subgroup} {setting} {dc}; " +
            $"if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось задать ограничение процессора для батареи.' }}; " +
            "powercfg.exe /setactive SCHEME_CURRENT; if ($LASTEXITCODE -ne 0) { throw 'Не удалось активировать схему электропитания.' }");
    }

    public async Task DisablePowerTimersAsync()
    {
        var current = await ReadPerformanceSnapshotAsync();
        if (current.AllPowerTimersDisabled)
            return;

        var directory = Path.GetDirectoryName(PowerTimerBackupPath)!;
        Directory.CreateDirectory(directory);
        var backup = new[]
        {
            current.SleepAcSeconds, current.SleepDcSeconds,
            current.DisplayAcSeconds, current.DisplayDcSeconds
        };
        var tempPath = PowerTimerBackupPath + ".tmp";
        await File.WriteAllTextAsync(tempPath, JsonSerializer.Serialize(backup));
        File.Move(tempPath, PowerTimerBackupPath, true);

        try
        {
            await SetPowerTimersAsync(0, 0, 0, 0);
            var applied = await ReadPerformanceSnapshotAsync();
            if (!applied.AllPowerTimersDisabled)
                throw new InvalidOperationException("Windows не подтвердила отключение всех таймеров сна и дисплея.");
        }
        catch (OperationCanceledException)
        {
            try { File.Delete(PowerTimerBackupPath); } catch (IOException) { }
            throw;
        }
        catch (Exception applyException)
        {
            try
            {
                await SetPowerTimersAsync(
                    current.SleepAcSeconds, current.SleepDcSeconds,
                    current.DisplayAcSeconds, current.DisplayDcSeconds);
                var restored = await ReadPerformanceSnapshotAsync();
                if (restored.SleepAcSeconds != current.SleepAcSeconds ||
                    restored.SleepDcSeconds != current.SleepDcSeconds ||
                    restored.DisplayAcSeconds != current.DisplayAcSeconds ||
                    restored.DisplayDcSeconds != current.DisplayDcSeconds)
                    throw new InvalidOperationException("Windows не подтвердила возврат исходных таймеров.");
                File.Delete(PowerTimerBackupPath);
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Не удалось отключить таймеры, а автоматический откат не подтверждён. Файл резервной копии сохранён: " +
                    PowerTimerBackupPath, applyException, rollbackException);
            }

            throw;
        }
    }

    public async Task RestorePowerTimersAsync()
    {
        if (!File.Exists(PowerTimerBackupPath))
            throw new InvalidOperationException("Assistant не сохранял исходные таймеры. Чтобы не подменять ваши настройки значениями по умолчанию, автоматическое восстановление отменено.");

        var backup = JsonSerializer.Deserialize<int[]>(await File.ReadAllTextAsync(PowerTimerBackupPath));
        if (backup is not { Length: 4 } || backup.Any(value => value < 0))
            throw new InvalidOperationException("Файл сохранённых таймеров повреждён. Исходные значения не применены.");

        var before = await ReadPerformanceSnapshotAsync();
        try
        {
            await SetPowerTimersAsync(backup[0], backup[1], backup[2], backup[3]);
            var actual = await ReadPerformanceSnapshotAsync();
            if (actual.SleepAcSeconds != backup[0] || actual.SleepDcSeconds != backup[1] ||
                actual.DisplayAcSeconds != backup[2] || actual.DisplayDcSeconds != backup[3])
                throw new InvalidOperationException("Windows не подтвердила восстановление всех сохранённых таймеров.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception applyException)
        {
            try
            {
                await SetPowerTimersAsync(
                    before.SleepAcSeconds, before.SleepDcSeconds,
                    before.DisplayAcSeconds, before.DisplayDcSeconds);
                var restored = await ReadPerformanceSnapshotAsync();
                if (restored.SleepAcSeconds != before.SleepAcSeconds ||
                    restored.SleepDcSeconds != before.SleepDcSeconds ||
                    restored.DisplayAcSeconds != before.DisplayAcSeconds ||
                    restored.DisplayDcSeconds != before.DisplayDcSeconds)
                    throw new InvalidOperationException("Windows не подтвердила возврат параметров, существовавших до восстановления.");
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Не удалось восстановить сохранённые таймеры, а возврат предыдущего состояния также не подтверждён. Резервная копия сохранена: " +
                    PowerTimerBackupPath, applyException, rollbackException);
            }

            throw;
        }

        File.Delete(PowerTimerBackupPath);
    }

    private static Task SetPowerTimersAsync(int sleepAc, int sleepDc, int displayAc, int displayDc)
    {
        const string sleepGroup = "238c9fa8-0aad-41ed-83f4-97be242c8f20";
        const string sleepSetting = "29f6c1db-86da-48c5-9fdb-f2b67b1f44da";
        const string displayGroup = "7516b95f-f776-4464-8c53-06167f40cc99";
        const string displaySetting = "3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e";
        return RunElevatedPowerShellAsync(
            $"powercfg.exe /setacvalueindex SCHEME_CURRENT {sleepGroup} {sleepSetting} {sleepAc}; if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось изменить таймер сна для сети.' }}; " +
            $"powercfg.exe /setdcvalueindex SCHEME_CURRENT {sleepGroup} {sleepSetting} {sleepDc}; if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось изменить таймер сна для батареи.' }}; " +
            $"powercfg.exe /setacvalueindex SCHEME_CURRENT {displayGroup} {displaySetting} {displayAc}; if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось изменить таймер дисплея для сети.' }}; " +
            $"powercfg.exe /setdcvalueindex SCHEME_CURRENT {displayGroup} {displaySetting} {displayDc}; if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось изменить таймер дисплея для батареи.' }}; " +
            "powercfg.exe /setactive SCHEME_CURRENT; if ($LASTEXITCODE -ne 0) { throw 'Не удалось активировать схему электропитания.' }");
    }
    public Task InstallLocalGroupPolicyEditorAsync() => RunElevatedPowerShellAsync(@"
$gpedit = Join-Path $env:SystemRoot 'System32\gpedit.msc'
if (Test-Path -LiteralPath $gpedit -ErrorAction Stop) { return }
$packageRoot = Join-Path $env:SystemRoot 'servicing\Packages'
$extensions = @(Get-ChildItem -LiteralPath $packageRoot -Filter 'Microsoft-Windows-GroupPolicy-ClientExtensions-Package~3*.mum' -File -ErrorAction Stop)
$tools = @(Get-ChildItem -LiteralPath $packageRoot -Filter 'Microsoft-Windows-GroupPolicy-ClientTools-Package~3*.mum' -File -ErrorAction Stop)
$packages = @($extensions + $tools)
if ($packages.Count -eq 0) { throw 'В локальном хранилище Windows не найдены пакеты редактора групповой политики.' }
$restartRequired = $false
$installedPackages = @()
foreach ($item in $packages) {
    & dism.exe /Online /Add-Package ('/PackagePath:' + $item.FullName) /NoRestart
    $code = $LASTEXITCODE
    if ($code -eq 0) {
        $installedPackages += $item.Name
    } elseif ($code -eq 3010) {
        $installedPackages += $item.Name
        $restartRequired = $true
    } else {
        $partial = if ($installedPackages.Count -gt 0) {
            ' Уже установлены пакеты: ' + ($installedPackages -join ', ') + '. Система находится в частично изменённом состоянии; проверьте компоненты после перезагрузки.'
        } else { '' }
        throw ('DISM не смог установить пакет ' + $item.Name + '. Код: ' + $code + '.' + $partial)
    }
}
if (-not (Test-Path -LiteralPath $gpedit -ErrorAction Stop) -and -not $restartRequired) { throw 'DISM завершился, но gpedit.msc не появился.' }
if ($restartRequired) { exit 3010 }
");

    public Task<bool> GetDirectPlayEnabledAsync()
    {
        using var searcher = new ManagementObjectSearcher(
            "SELECT InstallState FROM Win32_OptionalFeature WHERE Name='DirectPlay'");
        using var features = searcher.Get();
        foreach (ManagementObject feature in features)
        {
            using (feature)
                return Task.FromResult(Convert.ToInt32(feature["InstallState"] ?? 0) == 1);
        }

        return Task.FromResult(false);
    }

    public Task InstallDirectPlayAsync() => RunElevatedPowerShellAsync(@"
$result = Enable-WindowsOptionalFeature -Online -FeatureName DirectPlay -All -NoRestart -ErrorAction Stop
$state = [string](Get-WindowsOptionalFeature -Online -FeatureName DirectPlay -ErrorAction Stop).State
if ($state -eq 'EnablePending') { exit 3010 }
if ($state -ne 'Enabled') { throw ('DirectPlay не включён. Состояние: ' + $state) }
");

    public Task InstallNetFx3Async() => RunElevatedPowerShellAsync(@"
$result = Enable-WindowsOptionalFeature -Online -FeatureName NetFx3 -All -NoRestart -ErrorAction Stop
$state = [string](Get-WindowsOptionalFeature -Online -FeatureName NetFx3 -ErrorAction Stop).State
if ($state -eq 'EnablePending') { exit 3010 }
if ($state -ne 'Enabled') { throw ('.NET Framework 3.5 не включён. Состояние: ' + $state) }
");

    public Task EnablePhotoViewerAsync() => RunElevatedPowerShellAsync(@"
$applicationKey = 'HKLM:\SOFTWARE\Classes\Applications\photoviewer.dll\shell\open'
$commandKey = Join-Path $applicationKey 'command'
New-Item -Path $applicationKey -Force -ErrorAction Stop | Out-Null
New-ItemProperty -LiteralPath $applicationKey -Name 'MuiVerb' -Value '@photoviewer.dll,-3043' -PropertyType String -Force -ErrorAction Stop | Out-Null
New-Item -Path $commandKey -Force -ErrorAction Stop | Out-Null
$command = '%SystemRoot%\System32\rundll32.exe ""%ProgramFiles%\Windows Photo Viewer\PhotoViewer.dll"", ImageView_Fullscreen %1'
$commandRegistryKey = Get-Item -LiteralPath $commandKey -ErrorAction Stop
$commandRegistryKey.SetValue('', $command, [Microsoft.Win32.RegistryValueKind]::ExpandString)
$actualCommand = $commandRegistryKey.GetValue('', $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
$actualKind = $commandRegistryKey.GetValueKind('')
if ($actualCommand -ne $command -or $actualKind -ne [Microsoft.Win32.RegistryValueKind]::ExpandString) {
  throw 'Не удалось зарегистрировать команду запуска Windows Photo Viewer.'
}

$base = 'HKLM:\SOFTWARE\Microsoft\Windows Photo Viewer\Capabilities\FileAssociations'
New-Item -Path $base -Force -ErrorAction Stop | Out-Null
$extensions = @('.jpg','.jpeg','.png','.bmp','.gif','.tif','.tiff')
foreach ($extension in $extensions) {
  New-ItemProperty -LiteralPath $base -Name $extension -Value 'PhotoViewer.FileAssoc.Tiff' -PropertyType String -Force -ErrorAction Stop | Out-Null
}
$missing = @()
$associationKey = Get-Item -LiteralPath $base -ErrorAction Stop
foreach ($extension in $extensions) {
  if ($associationKey.GetValueNames() -notcontains $extension) {
    $missing += $extension
    continue
  }
  $actual = $associationKey.GetValue($extension)
  if ($actual -ne 'PhotoViewer.FileAssoc.Tiff') { $missing += $extension }
}
if ($missing.Count -gt 0) { throw ('Не удалось зарегистрировать расширения: ' + ($missing -join ', ')) }
");

    public Task EnablePowerShellScriptsAsync() => RunPowerShellAsync(@"
Set-ExecutionPolicy -Scope CurrentUser -ExecutionPolicy RemoteSigned -Force
$userPolicy = Get-ExecutionPolicy -Scope CurrentUser
$effectivePolicy = Get-ExecutionPolicy
if ($userPolicy -ne 'RemoteSigned') {
    throw ('Не удалось установить ExecutionPolicy для текущего пользователя. Текущее значение: ' + $userPolicy)
}
if ($effectivePolicy -notin @('RemoteSigned', 'Unrestricted', 'Bypass')) {
    throw ('Политика PowerShell более высокого приоритета блокирует запуск неподписанных сценариев. Эффективная политика: ' + $effectivePolicy)
}
");

    public async Task DisableXboxDvrAsync()
    {
        static (bool Exists, object? Value, RegistryValueKind Kind) ReadUserValue(string subKeyPath, string valueName)
        {
            using var key = Registry.CurrentUser.OpenSubKey(subKeyPath, writable: false);
            if (key is null || !key.GetValueNames().Contains(valueName, StringComparer.OrdinalIgnoreCase))
                return (false, null, RegistryValueKind.DWord);
            return (true, key.GetValue(valueName), key.GetValueKind(valueName));
        }

        static void RestoreUserValue(string subKeyPath, string valueName, (bool Exists, object? Value, RegistryValueKind Kind) previous)
        {
            using var key = Registry.CurrentUser.CreateSubKey(subKeyPath, writable: true)
                ?? throw new InvalidOperationException("Не удалось открыть пользовательский раздел реестра для отката.");
            if (previous.Exists)
                key.SetValue(valueName, previous.Value!, previous.Kind);
            else
                key.DeleteValue(valueName, throwOnMissingValue: false);
        }

        const string gameConfigPath = @"System\GameConfigStore";
        const string gameDvrPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR";
        var previousGameDvrEnabled = ReadUserValue(gameConfigPath, "GameDVR_Enabled");
        var previousAppCaptureEnabled = ReadUserValue(gameDvrPath, "AppCaptureEnabled");

        try
        {
            // Apply per-user settings in the interactive user's hive before requesting elevation.
            await RunPowerShellAsync(@"
$gameConfig = 'HKCU:\System\GameConfigStore'
$gameDvr = 'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR'
New-Item -Path $gameConfig -Force -ErrorAction Stop | Out-Null
New-Item -Path $gameDvr -Force -ErrorAction Stop | Out-Null
New-ItemProperty -LiteralPath $gameConfig -Name 'GameDVR_Enabled' -Value 0 -PropertyType DWord -Force -ErrorAction Stop | Out-Null
New-ItemProperty -LiteralPath $gameDvr -Name 'AppCaptureEnabled' -Value 0 -PropertyType DWord -Force -ErrorAction Stop | Out-Null
$a = (Get-ItemProperty -LiteralPath $gameConfig -Name 'GameDVR_Enabled' -ErrorAction Stop).GameDVR_Enabled
$b = (Get-ItemProperty -LiteralPath $gameDvr -Name 'AppCaptureEnabled' -ErrorAction Stop).AppCaptureEnabled
if ($a -ne 0 -or $b -ne 0) { throw 'Windows не подтвердила отключение Game DVR для текущего пользователя.' }
");

            await RunElevatedPowerShellAsync(@"
$gameDvrPolicy = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\GameDVR'
$keyExisted = Test-Path -LiteralPath $gameDvrPolicy -ErrorAction Stop
$previousKey = if ($keyExisted) { Get-Item -LiteralPath $gameDvrPolicy -ErrorAction Stop } else { $null }
$hadValue = $keyExisted -and $previousKey.GetValueNames() -contains 'AllowGameDVR'
$previousValue = if ($hadValue) { $previousKey.GetValue('AllowGameDVR') } else { $null }
$previousKind = if ($hadValue) { $previousKey.GetValueKind('AllowGameDVR') } else { [Microsoft.Win32.RegistryValueKind]::DWord }
try {
    New-Item -Path $gameDvrPolicy -Force -ErrorAction Stop | Out-Null
    New-ItemProperty -LiteralPath $gameDvrPolicy -Name 'AllowGameDVR' -Value 0 -PropertyType DWord -Force -ErrorAction Stop | Out-Null
    $actual = (Get-ItemProperty -LiteralPath $gameDvrPolicy -Name 'AllowGameDVR' -ErrorAction Stop).AllowGameDVR
    if ($actual -ne 0) { throw 'Windows не подтвердила отключение Game DVR в системной политике.' }
}
catch {
    $applyError = $_.Exception.Message
    try {
        if ($hadValue) {
            $restoreKey = Get-Item -LiteralPath $gameDvrPolicy -ErrorAction Stop
            $restoreKey.SetValue('AllowGameDVR', $previousValue, $previousKind)
        } else {
            Remove-ItemProperty -LiteralPath $gameDvrPolicy -Name 'AllowGameDVR' -ErrorAction SilentlyContinue
        }
        $verifyKey = Get-Item -LiteralPath $gameDvrPolicy -ErrorAction Stop
        $valueStillExists = $verifyKey.GetValueNames() -contains 'AllowGameDVR'
        if ($hadValue) {
            if (-not $valueStillExists -or $verifyKey.GetValue('AllowGameDVR') -ne $previousValue -or $verifyKey.GetValueKind('AllowGameDVR') -ne $previousKind) {
                throw 'Исходное значение системной политики Game DVR не восстановлено.'
            }
        } elseif ($valueStillExists) {
            throw 'Временная системная политика Game DVR осталась после отката.'
        }
    }
    catch {
        throw ('Не удалось применить системную политику Game DVR: ' + $applyError + '. Не удалось вернуть исходное значение: ' + $_.Exception.Message)
    }
    throw $applyError
}
");
        }
        catch (Exception applyException)
        {
            try
            {
                RestoreUserValue(gameConfigPath, "GameDVR_Enabled", previousGameDvrEnabled);
                RestoreUserValue(gameDvrPath, "AppCaptureEnabled", previousAppCaptureEnabled);
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Отключение Game DVR завершилось ошибкой; пользовательские параметры не удалось полностью вернуть. Проверьте GameDVR_Enabled и AppCaptureEnabled в HKCU.",
                    applyException,
                    rollbackException);
            }

            throw;
        }
    }

    private static string HyperVForceDisableBackupPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "WindowsSettings", "hyperv-force-disable-backup.json");

    public bool HasHyperVForceDisableBackup() => File.Exists(HyperVForceDisableBackupPath);

    public async Task ForceDisableHyperVAsync()
    {
        if (File.Exists(HyperVForceDisableBackupPath))
            throw new InvalidOperationException("Исходное значение BCD уже сохранено. Сначала восстановите его.");

        var backupPath = HyperVForceDisableBackupPath.Replace("'", "''");
        var script = "$backupPath = '" + backupPath + @"'
if (Test-Path -LiteralPath $backupPath) { throw 'Резервная копия BCD уже существует.' }
$bcdBeforeOutput = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD до изменения: ' + ($bcdBeforeOutput -join ' ')) }
$bcdBeforeText = $bcdBeforeOutput -join [Environment]::NewLine
$bcdBeforeMatch = [regex]::Match($bcdBeforeText, '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
$bcdHadExplicitValue = $bcdBeforeMatch.Success
$bcdPreviousValue = if ($bcdHadExplicitValue) { $bcdBeforeMatch.Groups[1].Value } else { $null }
$document = [pscustomobject]@{
    BcdHadExplicitValue = $bcdHadExplicitValue
    BcdPreviousValue = $bcdPreviousValue
}
New-Item -ItemType Directory -Path (Split-Path -Parent $backupPath) -Force -ErrorAction Stop | Out-Null
ConvertTo-Json -InputObject $document -Depth 3 | Set-Content -LiteralPath $backupPath -Encoding UTF8 -ErrorAction Stop
try {
    & bcdedit.exe /set '{current}' hypervisorlaunchtype Off
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось установить hypervisorlaunchtype Off в BCD.' }

    $verifyOutput = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD после изменения: ' + ($verifyOutput -join ' ')) }
    $verifyMatch = [regex]::Match(($verifyOutput -join [Environment]::NewLine), '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
    if (-not $verifyMatch.Success -or $verifyMatch.Groups[1].Value -ne 'Off') {
        throw 'Windows не подтвердила hypervisorlaunchtype Off.'
    }
}
catch {
    $applyError = $_.Exception.Message
    try {
        if ($bcdHadExplicitValue) {
            & bcdedit.exe /set '{current}' hypervisorlaunchtype ([string]$bcdPreviousValue)
            if ($LASTEXITCODE -ne 0) { throw 'Не удалось вернуть прежнее значение hypervisorlaunchtype.' }
        }
        else {
            & bcdedit.exe /deletevalue '{current}' hypervisorlaunchtype 2>$null
            if ($LASTEXITCODE -notin @(0, 1)) { throw 'Не удалось удалить временный hypervisorlaunchtype.' }
        }

        $rollbackOutput = & bcdedit.exe /enum '{current}' 2>&1
        if ($LASTEXITCODE -ne 0) { throw 'Не удалось проверить восстановленный BCD.' }
        $rollbackMatch = [regex]::Match(($rollbackOutput -join [Environment]::NewLine), '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
        if ($bcdHadExplicitValue) {
            if (-not $rollbackMatch.Success -or $rollbackMatch.Groups[1].Value -ne [string]$bcdPreviousValue) {
                throw 'Исходное значение hypervisorlaunchtype не подтверждено.'
            }
        }
        elseif ($rollbackMatch.Success) {
            throw 'Временный hypervisorlaunchtype остался в BCD.'
        }
        Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
    }
    catch {
        throw ('Отключение запуска гипервизора не выполнено: ' + $applyError +
            '. Ошибка восстановления BCD: ' + $_.Exception.Message + '. Резервная копия сохранена.')
    }
    throw ('Отключение запуска гипервизора отменено; исходный BCD восстановлен. Причина: ' + $applyError)
}
";
        await RunElevatedPowerShellAsync(script);
        if (!File.Exists(HyperVForceDisableBackupPath))
            throw new InvalidOperationException("Резервная копия BCD не найдена после изменения.");
    }

    public async Task RestoreHyperVStartupAsync()
    {
        if (!File.Exists(HyperVForceDisableBackupPath))
        {
            await RunElevatedPowerShellAsync(@"
$output = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD перед восстановлением: ' + ($output -join ' ')) }
if ($output | Where-Object { $_ -match '^\s*hypervisorlaunchtype\s+' }) {
    & bcdedit.exe /deletevalue '{current}' hypervisorlaunchtype
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось восстановить стандартное значение hypervisorlaunchtype.' }
}
$verify = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD после восстановления: ' + ($verify -join ' ')) }
if ($verify | Where-Object { $_ -match '^\s*hypervisorlaunchtype\s+' }) {
    throw 'Параметр hypervisorlaunchtype всё ещё присутствует в BCD.'
}
");
            return;
        }

        var backupPath = HyperVForceDisableBackupPath.Replace("'", "''");
        var script = "$backupPath = '" + backupPath + @"'
$document = Get-Content -LiteralPath $backupPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop

# Backward compatibility: older Assistant versions also changed the optional feature.
if ($document.PSObject.Properties.Name -contains 'FeatureState') {
    $currentFeature = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
    if ($currentFeature -in @('EnablePending', 'DisablePending')) {
        throw 'Сначала перезагрузите Windows, чтобы завершить прежнее изменение компонента Hyper-V.'
    }
    switch ([string]$document.FeatureState) {
        'Enabled' {
            if ($currentFeature -ne 'Enabled') {
                Enable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -All -NoRestart -ErrorAction Stop | Out-Null
            }
        }
        'Disabled' {
            if ($currentFeature -eq 'DisabledWithPayloadRemoved') {
                throw 'Hyper-V payload был удалён после создания резервной копии; для точного восстановления нужен исходный источник компонентов Windows.'
            }
            if ($currentFeature -ne 'Disabled') {
                Disable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -NoRestart -ErrorAction Stop | Out-Null
            }
        }
        'DisabledWithPayloadRemoved' {
            if ($currentFeature -ne 'DisabledWithPayloadRemoved') {
                Disable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -Remove -NoRestart -ErrorAction Stop | Out-Null
            }
        }
        default { throw ('Неизвестное сохранённое состояние Hyper-V: ' + $document.FeatureState) }
    }
    $featureAfter = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
    if ($featureAfter -in @('EnablePending', 'DisablePending')) { exit 3010 }
    if ($featureAfter -ne [string]$document.FeatureState) {
        throw ('Не восстановлено прежнее состояние компонента Hyper-V: ' + $featureAfter)
    }
}

$bcdOutput = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD перед восстановлением: ' + ($bcdOutput -join ' ')) }
$bcdText = $bcdOutput -join [Environment]::NewLine
$bcdMatch = [regex]::Match($bcdText, '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
if ($document.BcdHadExplicitValue) {
    & bcdedit.exe /set '{current}' hypervisorlaunchtype ([string]$document.BcdPreviousValue)
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось восстановить прежнее значение hypervisorlaunchtype.' }
}
elseif ($bcdMatch.Success) {
    & bcdedit.exe /deletevalue '{current}' hypervisorlaunchtype
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось удалить hypervisorlaunchtype.' }
}
$verifyOutput = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD после восстановления: ' + ($verifyOutput -join ' ')) }
$verifyMatch = [regex]::Match(($verifyOutput -join [Environment]::NewLine), '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
if ($document.BcdHadExplicitValue) {
    if (-not $verifyMatch.Success -or $verifyMatch.Groups[1].Value -ne [string]$document.BcdPreviousValue) {
        throw 'Исходное значение hypervisorlaunchtype не подтверждено.'
    }
}
elseif ($verifyMatch.Success) {
    throw 'Параметр hypervisorlaunchtype остался в BCD после восстановления.'
}
Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
";
        await RunElevatedPowerShellAsync(script);
        if (File.Exists(HyperVForceDisableBackupPath))
            throw new InvalidOperationException("Резервная копия BCD не удалена после восстановления.");
    }

    public Task CleanupWinSxsAsync() => RunElevatedPowerShellAsync(
        "dism.exe /Online /Cleanup-Image /StartComponentCleanup");

    public Task CleanupWinSxsResetBaseAsync() => RunElevatedPowerShellAsync(
        "dism.exe /Online /Cleanup-Image /StartComponentCleanup /ResetBase");

    private static string PagingFileBackupPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "paging-file-backup.json");

    public bool HasPagingFileBackup => File.Exists(PagingFileBackupPath);

    public async Task<string> ReadPagingFileStateAsync()
    {
        var output = await RunPowerShellAsync(@"
$computer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
$settings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
if ($computer.AutomaticManagedPagefile) { 'AUTOMATIC' }
elseif ($settings.Count -eq 0) { 'DISABLED' }
else { 'CUSTOM' }
");
        return output.Trim();
    }

    public Task DisablePagingFileAsync()
    {
        var backupPath = PagingFileBackupPath.Replace("'", "''");
        var script = @"
$backupPath = '" + backupPath + @"'
$directory = Split-Path -Parent $backupPath
New-Item -ItemType Directory -Path $directory -Force -ErrorAction Stop | Out-Null
if (Test-Path -LiteralPath $backupPath -ErrorAction Stop) {
    throw 'Резервная копия уже существует. Сначала восстановите исходную конфигурацию.'
}
$computer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
$settings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
$backup = [pscustomobject]@{
    AutomaticManagedPagefile = [bool]$computer.AutomaticManagedPagefile
    Settings = @($settings | ForEach-Object {
        [pscustomobject]@{ Name = [string]$_.Name; InitialSize = [uint32]$_.InitialSize; MaximumSize = [uint32]$_.MaximumSize }
    })
}
$backup | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $backupPath -Encoding UTF8 -ErrorAction Stop
try {
    Set-CimInstance -InputObject $computer -Property @{ AutomaticManagedPagefile = $false } -ErrorAction Stop | Out-Null
    $currentSettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
    foreach ($setting in $currentSettings) { Remove-CimInstance -InputObject $setting -ErrorAction Stop }
    $verifyComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
    $verifySettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
    if ($verifyComputer.AutomaticManagedPagefile -or $verifySettings.Count -ne 0) {
        throw 'Windows не подтвердила отключение файла подкачки.'
    }
}
catch {
    $applyError = $_.Exception.Message
    try {
        $restoreComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
        $existing = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
        foreach ($item in $existing) { Remove-CimInstance -InputObject $item -ErrorAction Stop }
        if ([bool]$backup.AutomaticManagedPagefile) {
            Set-CimInstance -InputObject $restoreComputer -Property @{ AutomaticManagedPagefile = $true } -ErrorAction Stop | Out-Null
        }
        else {
            Set-CimInstance -InputObject $restoreComputer -Property @{ AutomaticManagedPagefile = $false } -ErrorAction Stop | Out-Null
            foreach ($item in @($backup.Settings)) {
                New-CimInstance -ClassName Win32_PageFileSetting -Namespace root/cimv2 -Property @{
                    Name = [string]$item.Name; InitialSize = [uint32]$item.InitialSize; MaximumSize = [uint32]$item.MaximumSize
                } -ErrorAction Stop | Out-Null
            }
        }
        $restoredComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
        $restoredSettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
        if ([bool]$restoredComputer.AutomaticManagedPagefile -ne [bool]$backup.AutomaticManagedPagefile -or $restoredSettings.Count -ne @($backup.Settings).Count) {
            throw 'Проверка отката не совпала с резервной копией.'
        }
        Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
    }
    catch {
        throw ($applyError + ' Автоматический откат не завершился: ' + $_.Exception.Message + '. Резервная копия сохранена: ' + $backupPath)
    }
    throw ('Отключение отменено; исходная конфигурация восстановлена. Причина: ' + $applyError)
}
exit 3010
";
        return RunElevatedPowerShellAsync(script);
    }

    public Task RestorePagingFileAsync()
    {
        var backupPath = PagingFileBackupPath.Replace("'", "''");
        var script = @"
$backupPath = '" + backupPath + @"'
if (-not (Test-Path -LiteralPath $backupPath -ErrorAction Stop)) {
    throw 'Резервная копия файла подкачки не найдена. Нечего восстанавливать.'
}
$backup = Get-Content -LiteralPath $backupPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
$computer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
$currentSettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
$currentSnapshot = [pscustomobject]@{
    AutomaticManagedPagefile = [bool]$computer.AutomaticManagedPagefile
    Settings = @($currentSettings | ForEach-Object {
        [pscustomobject]@{ Name = [string]$_.Name; InitialSize = [uint32]$_.InitialSize; MaximumSize = [uint32]$_.MaximumSize }
    })
}
try {
    foreach ($item in $currentSettings) { Remove-CimInstance -InputObject $item -ErrorAction Stop }
    if ([bool]$backup.AutomaticManagedPagefile) {
        Set-CimInstance -InputObject $computer -Property @{ AutomaticManagedPagefile = $true } -ErrorAction Stop | Out-Null
    }
    else {
        Set-CimInstance -InputObject $computer -Property @{ AutomaticManagedPagefile = $false } -ErrorAction Stop | Out-Null
        foreach ($item in @($backup.Settings)) {
            New-CimInstance -ClassName Win32_PageFileSetting -Namespace root/cimv2 -Property @{
                Name = [string]$item.Name; InitialSize = [uint32]$item.InitialSize; MaximumSize = [uint32]$item.MaximumSize
            } -ErrorAction Stop | Out-Null
        }
    }
    $verifyComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
    $verifySettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
    if ([bool]$verifyComputer.AutomaticManagedPagefile -ne [bool]$backup.AutomaticManagedPagefile) {
        throw 'Windows не подтвердила исходный режим управления файлом подкачки.'
    }
    if ($verifySettings.Count -ne @($backup.Settings).Count) {
        throw 'Количество восстановленных файлов подкачки не совпадает с резервной копией.'
    }
    foreach ($expected in @($backup.Settings)) {
        $actual = @($verifySettings | Where-Object { $_.Name -eq $expected.Name })
        if ($actual.Count -ne 1 -or $actual[0].InitialSize -ne $expected.InitialSize -or $actual[0].MaximumSize -ne $expected.MaximumSize) {
            throw ('Не удалось подтвердить восстановление файла подкачки: ' + $expected.Name)
        }
    }
    Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
}
catch {
    $restoreError = $_.Exception.Message
    try {
        $rollbackComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
        $rollbackSettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
        foreach ($item in $rollbackSettings) { Remove-CimInstance -InputObject $item -ErrorAction Stop }
        if ([bool]$currentSnapshot.AutomaticManagedPagefile) {
            Set-CimInstance -InputObject $rollbackComputer -Property @{ AutomaticManagedPagefile = $true } -ErrorAction Stop | Out-Null
        }
        else {
            Set-CimInstance -InputObject $rollbackComputer -Property @{ AutomaticManagedPagefile = $false } -ErrorAction Stop | Out-Null
            foreach ($item in @($currentSnapshot.Settings)) {
                New-CimInstance -ClassName Win32_PageFileSetting -Namespace root/cimv2 -Property @{
                    Name = [string]$item.Name; InitialSize = [uint32]$item.InitialSize; MaximumSize = [uint32]$item.MaximumSize
                } -ErrorAction Stop | Out-Null
            }
        }
        $rollbackVerify = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
        $rollbackVerifySettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
        if ([bool]$rollbackVerify.AutomaticManagedPagefile -ne [bool]$currentSnapshot.AutomaticManagedPagefile -or $rollbackVerifySettings.Count -ne @($currentSnapshot.Settings).Count) {
            throw 'Проверка отката не совпала с исходным состоянием.'
        }
    }
    catch {
        throw ($restoreError + ' Откат не завершился: ' + $_.Exception.Message + '. Резервная копия сохранена: ' + $backupPath)
    }
    throw ('Восстановление отменено; предыдущее состояние сохранено. Причина: ' + $restoreError)
}
exit 3010
";
        return RunElevatedPowerShellAsync(script);
    }

    public async Task<bool> ReadBootLogEnabledAsync()
    {
        var output = await RunElevatedPowerShellWithOutputAsync(@"
$result = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($result -join ' ')) }
$result
");
        var match = Regex.Match(output, @"(?im)^\s*bootlog\s+(Yes|No)\s*$");
        if (!match.Success)
            throw new InvalidOperationException("BCDEdit не вернул явное значение bootlog. Состояние нельзя достоверно определить.");
        return string.Equals(match.Groups[1].Value, "Yes", StringComparison.OrdinalIgnoreCase);
    }

    public Task SetBootLogEnabledAsync(bool enabled)
    {
        var desired = enabled ? "Yes" : "No";
        var script = "$desired = '" + desired + "';" + Environment.NewLine + @"
$current = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($current -join ' ')) }
$currentText = $current -join [Environment]::NewLine
$match = [regex]::Match($currentText, '(?im)^\s*bootlog\s+(\S+)')
$hadValue = $match.Success
$previous = if ($hadValue) { $match.Groups[1].Value } else { $null }
try {
    & bcdedit.exe /set '{current}' bootlog $desired
    if ($LASTEXITCODE -ne 0) { throw 'BCDEdit не применил bootlog.' }
    $verify = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось повторно прочитать BCD.' }
    $verifyMatch = [regex]::Match(($verify -join [Environment]::NewLine), '(?im)^\s*bootlog\s+(\S+)')
    if (-not $verifyMatch.Success -or $verifyMatch.Groups[1].Value -ne $desired) {
        throw 'Новое значение bootlog не подтверждено.'
    }
}
catch {
    $applyError = $_.Exception.Message
    if ($hadValue) {
        & bcdedit.exe /set '{current}' bootlog $previous
        if ($LASTEXITCODE -ne 0) { throw ($applyError + ' Откат прежнего bootlog завершился ошибкой.') }
    }
    else {
        & bcdedit.exe /deletevalue '{current}' bootlog
        if ($LASTEXITCODE -notin @(0, 1)) { throw ($applyError + ' Не удалось удалить bootlog при откате.') }
    }
    $restored = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw ($applyError + ' Не удалось проверить откат BCD.') }
    $restoredMatch = [regex]::Match(($restored -join [Environment]::NewLine), '(?im)^\s*bootlog\s+(\S+)')
    if ($hadValue -and (-not $restoredMatch.Success -or $restoredMatch.Groups[1].Value -ne $previous)) {
        throw ($applyError + ' Прежнее значение bootlog не восстановлено.')
    }
    if (-not $hadValue -and $restoredMatch.Success) {
        throw ($applyError + ' Параметр bootlog остался после отката.')
    }
    throw ('Изменение отменено; исходное значение восстановлено. Причина: ' + $applyError)
}
";
        return RunElevatedPowerShellAsync(script);
    }
    private static void ValidateDomainName(string domain)
    {
        if (string.IsNullOrWhiteSpace(domain) || domain.Length > 253 ||
            !Regex.IsMatch(domain, @"^(?=.{1,253}$)(?:[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?)(?:\.(?:[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?))*$"))
            throw new ArgumentException("Введите корректное доменное имя без протокола и пути.", nameof(domain));
    }

    public Task BlockDomainAsync(string domain)
    {
        ValidateDomainName(domain);
        domain = domain.ToLowerInvariant();
        var begin = "# Assistant BEGIN " + domain;
        var end = "# Assistant END " + domain;
        var script = @"
$path = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
$lines = [System.Collections.Generic.List[string]]::new()
[IO.File]::ReadAllLines($path) | ForEach-Object { $lines.Add($_) }
$begin = '" + begin + @"'
$end = '" + end + @"'
if ($lines.Contains($begin) -or $lines.Contains($end)) { throw 'Этот домен уже имеет блокировку Assistant.' }
$lines.Add($begin)
$lines.Add('0.0.0.0 " + domain + @"')
$lines.Add(':: " + domain + @"')
$lines.Add($end)
[IO.File]::WriteAllLines($path, $lines, [Text.UTF8Encoding]::new($false))
$verify = [IO.File]::ReadAllLines($path)
if ($verify -notcontains $begin -or $verify -notcontains $end -or
    $verify -notcontains '0.0.0.0 " + domain + @"' -or $verify -notcontains ':: " + domain + @"') {
    throw 'Блокировка домена не прошла проверку hosts-файла.'
}
";
        return RunElevatedPowerShellAsync(script);
    }

    public Task UnblockDomainAsync(string domain)
    {
        ValidateDomainName(domain);
        domain = domain.ToLowerInvariant();
        var begin = "# Assistant BEGIN " + domain;
        var end = "# Assistant END " + domain;
        var script = @"
$path = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
$lines = [System.Collections.Generic.List[string]]::new()
[IO.File]::ReadAllLines($path) | ForEach-Object { $lines.Add($_) }
$start = $lines.IndexOf('" + begin + @"')
$finish = $lines.IndexOf('" + end + @"')
if ($start -lt 0 -or $finish -le $start) { throw 'Управляемая Assistant блокировка этого домена не найдена.' }
if ($lines.LastIndexOf('" + begin + @"') -ne $start -or $lines.LastIndexOf('" + end + @"') -ne $finish) {
    throw 'Найдены неоднозначные маркеры. Файл hosts не изменён.'
}
$lines.RemoveRange($start, $finish - $start + 1)
[IO.File]::WriteAllLines($path, $lines, [Text.UTF8Encoding]::new($false))
$verify = [IO.File]::ReadAllLines($path)
if ($verify -contains '" + begin + @"' -or $verify -contains '" + end + @"') {
    throw 'Удаление блокировки не прошло проверку hosts-файла.'
}
";
        return RunElevatedPowerShellAsync(script);
    }


    private const string DisallowRunPolicyPath = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";
    private const string DisallowRunSubKeyName = "DisallowRun";
    private const string AssistantDisallowRunMarker = "AssistantDisallowRunCreated";
    private const string AssistantDisallowRunPrefix = "Assistant_";

    private static readonly HashSet<string> ProtectedBlockedProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "assistant.exe", "explorer.exe", "system", "system idle process", "idle", "dwm.exe",
        "csrss.exe", "wininit.exe", "services.exe", "lsass.exe", "winlogon.exe", "smss.exe",
        "svchost.exe", "taskmgr.exe", "cmd.exe", "powershell.exe", "pwsh.exe", "regedit.exe",
        "mmc.exe", "conhost.exe", "userinit.exe", "logonui.exe", "sihost.exe",
        "startmenuexperiencehost.exe", "shellexperiencehost.exe", "runtimebroker.exe",
        "searchhost.exe", "applicationframehost.exe", "fontdrvhost.exe", "spoolsv.exe"
    };

    public Task<IReadOnlyList<string>> ReadAssistantBlockedProcessesAsync() => Task.Run<IReadOnlyList<string>>(() =>
    {
        using var parent = Registry.CurrentUser.OpenSubKey(DisallowRunPolicyPath, writable: false);
        using var rules = parent?.OpenSubKey(DisallowRunSubKeyName, writable: false);
        if (rules is null)
            return Array.Empty<string>();

        var result = new List<string>();
        foreach (var valueName in rules.GetValueNames().Where(name => name.StartsWith(AssistantDisallowRunPrefix, StringComparison.OrdinalIgnoreCase)))
        {
            if (rules.GetValueKind(valueName) != RegistryValueKind.String ||
                rules.GetValue(valueName) is not string processName ||
                !Regex.IsMatch(processName, @"^[A-Za-z0-9][A-Za-z0-9._-]{0,126}\.exe$", RegexOptions.IgnoreCase))
                throw new InvalidOperationException("Одна из записей блокировки Assistant имеет неизвестный формат.");
            result.Add(processName.ToLowerInvariant());
        }

        return result.OrderBy(name => name, StringComparer.Ordinal).ToArray();
    });

    public async Task SetAssistantBlockedProcessesAsync(string input)
    {
        var requested = Regex.Split(input ?? string.Empty, @"[,;\s]+")
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim().ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();

        foreach (var processName in requested)
        {
            if (!Regex.IsMatch(processName, @"^[a-z0-9][a-z0-9._-]{0,126}\.exe$", RegexOptions.IgnoreCase))
                throw new ArgumentException("Указывайте только имена файлов вида application.exe без пути.", nameof(input));
            if (ProtectedBlockedProcessNames.Contains(processName))
                throw new ArgumentException("Запрещено блокировать системный процесс или компонент Assistant: " + processName, nameof(input));
        }

        await Task.Run(() =>
        {
            using var parent = Registry.CurrentUser.CreateSubKey(DisallowRunPolicyPath, writable: true)
                ?? throw new InvalidOperationException("Не удалось открыть пользовательскую политику Проводника.");
            var policyValue = parent.GetValue(DisallowRunSubKeyName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            var markerValue = parent.GetValue(AssistantDisallowRunMarker, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            var createdPolicy = markerValue is int marker && marker == 1;

            if (requested.Length > 0)
            {
                if (policyValue is null)
                {
                    parent.SetValue(DisallowRunSubKeyName, 1, RegistryValueKind.DWord);
                    parent.SetValue(AssistantDisallowRunMarker, 1, RegistryValueKind.DWord);
                    createdPolicy = true;
                }
                else if (parent.GetValueKind(DisallowRunSubKeyName) != RegistryValueKind.DWord ||
                         policyValue is not int enabled || enabled != 1)
                {
                    throw new InvalidOperationException("В Windows уже задана другая политика DisallowRun. Assistant не будет перезаписывать её.");
                }
            }

            using var rules = parent.CreateSubKey(DisallowRunSubKeyName, writable: true);
            if (rules is null)
                throw new InvalidOperationException("Не удалось открыть список DisallowRun.");

            var previous = rules.GetValueNames()
                .Where(name => name.StartsWith(AssistantDisallowRunPrefix, StringComparison.OrdinalIgnoreCase))
                .ToDictionary(name => name, name => Convert.ToString(rules.GetValue(name)) ?? string.Empty, StringComparer.OrdinalIgnoreCase);

            try
            {
                foreach (var name in previous.Keys)
                    rules.DeleteValue(name, throwOnMissingValue: false);

                for (var index = 0; index < requested.Length; index++)
                    rules.SetValue(AssistantDisallowRunPrefix + (index + 1).ToString("D3"), requested[index], RegistryValueKind.String);
            }
            catch
            {
                foreach (var name in rules.GetValueNames()
                    .Where(name => name.StartsWith(AssistantDisallowRunPrefix, StringComparison.OrdinalIgnoreCase)).ToArray())
                    rules.DeleteValue(name, throwOnMissingValue: false);
                foreach (var entry in previous)
                    rules.SetValue(entry.Key, entry.Value, RegistryValueKind.String);
                throw;
            }

            if (requested.Length == 0)
            {
                var remaining = rules.GetValueNames().Length;
                if (remaining == 0 && createdPolicy)
                {
                    parent.DeleteValue(DisallowRunSubKeyName, throwOnMissingValue: false);
                    parent.DeleteValue(AssistantDisallowRunMarker, throwOnMissingValue: false);
                }
            }
        });

        var actual = await ReadAssistantBlockedProcessesAsync();
        if (!actual.OrderBy(value => value, StringComparer.Ordinal).SequenceEqual(requested, StringComparer.Ordinal))
            throw new InvalidOperationException("Список блокировки не совпадает с фактическими записями реестра.");
    }

    public Task<IReadOnlyList<TaskManagerProcessSnapshot>> ReadTaskManagerProcessesAsync()
    {
        return Task.Run<IReadOnlyList<TaskManagerProcessSnapshot>>(() =>
        {
            var result = new List<TaskManagerProcessSnapshot>();

            foreach (var process in Process.GetProcesses())
            {
                try
                {
                    var processId = process.Id;
                    var name = process.ProcessName;
                    long memoryBytes = 0;
                    TimeSpan? cpuTime = null;
                    bool? isResponding = null;
                    var sessionId = -1;

                    try { memoryBytes = process.WorkingSet64; }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }

                    try { cpuTime = process.TotalProcessorTime; }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }

                    try { sessionId = process.SessionId; }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }

                    try
                    {
                        isResponding = process.MainWindowHandle == IntPtr.Zero || process.Responding;
                    }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }

                    var canTerminate = processId > 4 &&
                        processId != Environment.ProcessId &&
                        !TaskManagerProtectedProcessNames.Contains(name);

                    result.Add(new TaskManagerProcessSnapshot(
                        processId, name, memoryBytes, cpuTime, canTerminate, isResponding,
                        sessionId == 0 || TaskManagerHiddenByDefaultProcessNames.Contains(name)));
                }
                catch (InvalidOperationException)
                {
                    // A process can exit while the snapshot is being collected.
                }
                catch (Win32Exception)
                {
                    // Some protected processes intentionally deny inspection.
                }
                finally
                {
                    process.Dispose();
                }
            }

            return result
                .OrderByDescending(process => process.MemoryBytes)
                .ThenBy(process => process.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        });
    }

    public async Task TerminateTaskManagerProcessAsync(int processId, string expectedProcessName)
    {
        if (processId <= 4 || processId == Environment.ProcessId)
            throw new InvalidOperationException("Завершение системного процесса или самого Assistant запрещено.");
        if (string.IsNullOrWhiteSpace(expectedProcessName))
            throw new ArgumentException("Не задано ожидаемое имя процесса.", nameof(expectedProcessName));

        using var process = Process.GetProcessById(processId);
        if (process.HasExited)
            return;

        var currentProcessName = process.ProcessName;
        if (!string.Equals(currentProcessName, expectedProcessName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Процесс с выбранным PID уже изменился. Обновите список и повторите действие.");

        if (TaskManagerProtectedProcessNames.Contains(currentProcessName))
            throw new InvalidOperationException("Этот системный или оболочечный процесс защищён от завершения.");

        process.Kill(entireProcessTree: false);
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));

        if (!process.HasExited)
            throw new InvalidOperationException("Windows не подтвердила завершение процесса.");
    }

    public Task RemoveUwpAppAsync(string packageName)
    {
        if (!Regex.IsMatch(packageName, "^[A-Za-z0-9._-]+$"))
            throw new ArgumentException("Некорректное имя UWP-пакета.", nameof(packageName));

        var script = $@"
$packages = @(Get-AppxPackage -Name '{packageName}' -ErrorAction Stop |
    Where-Object {{ $_.Name -eq '{packageName}' }})
if ($packages.Count -eq 0) {{
    throw 'Установленный пакет не найден для текущего пользователя.'
}}
foreach ($package in $packages) {{
    Remove-AppxPackage -Package $package.PackageFullName -ErrorAction Stop
}}
$remaining = @(Get-AppxPackage -Name '{packageName}' -ErrorAction Stop |
    Where-Object {{ $_.Name -eq '{packageName}' }})
if ($remaining.Count -gt 0) {{
    throw ('Пакет не удалён для текущего пользователя. Осталось экземпляров: ' + $remaining.Count)
}}";
        // Run in the interactive user's context: an elevated UAC credential prompt can switch HKCU
        // and the AppX package registration to a different administrator account.
        return RunPowerShellAsync(script);
    }

    public Task<bool> IsOneDriveClientInstalledAsync() => Task.Run(() =>
    {
        var localRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "OneDrive");
        var paths = new[]
        {
            Path.Combine(localRoot, "OneDrive.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft OneDrive", "OneDrive.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft OneDrive", "OneDrive.exe")
        };
        if (paths.Any(File.Exists))
            return true;
        try
        {
            return Directory.Exists(localRoot) &&
                Directory.EnumerateFiles(localRoot, "OneDrive.exe", SearchOption.AllDirectories).Any();
        }
        catch
        {
            return false;
        }
    });

    public async Task UninstallOneDriveAsync()
    {
        await RunElevatedPowerShellAsync(@"
$setupCandidates = @(
    (Join-Path $env:SystemRoot 'SysWOW64\OneDriveSetup.exe'),
    (Join-Path $env:SystemRoot 'System32\OneDriveSetup.exe'),
    (Join-Path $env:LocalAppData 'Microsoft\OneDrive\Update\OneDriveSetup.exe')
)
$setup = $setupCandidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $setup) {
    throw 'Не найден OneDriveSetup.exe. Клиент OneDrive не удалён.'
}
Stop-Process -Name OneDrive -Force -ErrorAction SilentlyContinue
$process = Start-Process -FilePath $setup -ArgumentList '/uninstall' -Wait -PassThru -ErrorAction Stop
if ($process.ExitCode -ne 0) {
    throw ('Удаление OneDrive завершилось с кодом ' + $process.ExitCode)
}
Start-Sleep -Seconds 2
if (Get-Process -Name OneDrive -ErrorAction SilentlyContinue) {
    throw 'Процесс OneDrive всё ещё работает после удаления.'
}
");
        if (await IsOneDriveClientInstalledAsync())
            throw new InvalidOperationException("OneDriveSetup завершился, но исполняемый файл OneDrive.exe остался. Папка синхронизации не удалялась.");
    }


    public Task ScheduleShutdownAsync(int seconds, bool restart)
    {
        if (seconds < 60 || seconds > 7 * 24 * 60 * 60)
            throw new ArgumentOutOfRangeException(nameof(seconds), "Таймер должен быть в диапазоне от 1 минуты до 7 дней.");

        return RunShutdownCommandAsync(false, restart ? "/r" : "/s", "/t", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "/c", "Запланированное действие Assistant");
    }

    public Task CancelScheduledShutdownAsync() => RunShutdownCommandAsync(true, "/a");

    private static async Task RunShutdownCommandAsync(bool ignoreNoPendingShutdown, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "shutdown.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Не удалось запустить системную команду shutdown.exe.");

        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await outputTask;
        var error = await errorTask;

        if (process.ExitCode == 1116 && ignoreNoPendingShutdown)
            return;

        if (process.ExitCode != 0)
        {
            var details = string.Join(" ", new[] { error, output }.Where(value => !string.IsNullOrWhiteSpace(value))).Trim();
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(details)
                ? $"Команда Windows завершилась с кодом {process.ExitCode}."
                : details);
        }
    }

    private static async Task<string> RunPowerShellAsync(string script)
    {
        script = "$ErrorActionPreference = 'Stop'; " + script;
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Не удалось запустить PowerShell.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await outputTask;
        var error = await errorTask;

        if (process.ExitCode != 0)
        {
            var cleanError = error;
            var clixmlError = Regex.Match(
                cleanError,
                @"<S S=""Error"">(?<message>.*?)</S>",
                RegexOptions.IgnoreCase | RegexOptions.Singleline);

            if (clixmlError.Success)
            {
                cleanError = System.Net.WebUtility.HtmlDecode(clixmlError.Groups["message"].Value);
            }
            else
            {
                var clixmlStart = cleanError.IndexOf("#< CLIXML", StringComparison.OrdinalIgnoreCase);
                if (clixmlStart >= 0)
                    cleanError = cleanError[..clixmlStart];

                cleanError = cleanError.Trim();
            }

            var firstLine = cleanError.Split(new[] { "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(line => !string.IsNullOrWhiteSpace(line));
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(firstLine)
                ? "Команда PowerShell не выполнена. Проверьте права администратора и доступность компонента Windows."
                : firstLine.Trim());
        }

        return output;
    }

    private static async Task RunElevatedPowerShellAsync(string script)
    {
        script = "$ErrorActionPreference = 'Stop'; " + script +
            "; if ($LASTEXITCODE -ne $null -and $LASTEXITCODE -ne 0) { exit $LASTEXITCODE }";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden
        };

        try
        {
            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Не удалось запустить процесс с правами администратора.");
            await process.WaitForExitAsync();
            if (process.ExitCode is 3010 or 1641)
                throw new WindowsRestartRequiredException(process.ExitCode);
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Операция завершилась с кодом {process.ExitCode}.");
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            throw new OperationCanceledException("Запрос прав администратора был отменён.");
        }
    }
    private static async Task<string> RunElevatedPowerShellWithOutputAsync(string script)
    {
        var outputPath = Path.Combine(Path.GetTempPath(), $"assistant-bcd-{Guid.NewGuid():N}.txt");
        var escapedOutputPath = outputPath.Replace("'", "''");
        script = "$ErrorActionPreference = 'Stop'; $captured = & { " + script +
            " }; $captured | Out-File -LiteralPath '" + escapedOutputPath + "' -Encoding Unicode -Force";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden
        };

        try
        {
            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Не удалось запустить процесс с правами администратора.");
            await process.WaitForExitAsync();
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Операция завершилась с кодом {process.ExitCode}.");
            if (!File.Exists(outputPath))
                throw new InvalidOperationException("Не удалось получить подтверждение от BCDEdit.");

            return await File.ReadAllTextAsync(outputPath, Encoding.Unicode);
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            throw new OperationCanceledException("Запрос прав администратора был отменён.");
        }
        finally
        {
            try
            {
                if (File.Exists(outputPath))
                    File.Delete(outputPath);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public Task UninstallMicrosoftEdgeAsync()
    {
        var script = @"
$programFilesX86 = [Environment]::GetEnvironmentVariable('ProgramFiles(x86)')
$roots = @()
if ($programFilesX86) { $roots += Join-Path $programFilesX86 'Microsoft\Edge\Application' }
if ($env:ProgramFiles) { $roots += Join-Path $env:ProgramFiles 'Microsoft\Edge\Application' }
if ($env:LOCALAPPDATA) { $roots += Join-Path $env:LOCALAPPDATA 'Microsoft\Edge\Application' }
$roots = @($roots | Where-Object { Test-Path -LiteralPath $_ -ErrorAction Stop } | Select-Object -Unique)
$installations = @()
foreach ($root in $roots) {
    $versions = @(Get-ChildItem -LiteralPath $root -Directory -ErrorAction Stop |
        Sort-Object { try { [version]$_.Name } catch { [version]'0.0' } } -Descending)
    foreach ($version in $versions) {
        $setup = Join-Path $version.FullName 'Installer\setup.exe'
        if (Test-Path -LiteralPath $setup -ErrorAction Stop) {
            $systemLevel = $root -like (Join-Path $env:ProgramFiles '*') -or
                ($programFilesX86 -and $root -like (Join-Path $programFilesX86 '*'))
            $installations += [pscustomobject]@{ Root = $root; Setup = $setup; SystemLevel = [bool]$systemLevel }
            break
        }
    }
}
if ($installations.Count -eq 0) { throw 'Не найден штатный установщик Microsoft Edge. Удаление невозможно.' }
foreach ($install in $installations) {
    $arguments = @('--uninstall', '--msedge', '--force-uninstall', '--verbose-logging')
    if ($install.SystemLevel) { $arguments += '--system-level' } else { $arguments += '--user-level' }
    $process = Start-Process -FilePath $install.Setup -ArgumentList $arguments -Wait -PassThru -WindowStyle Hidden
    if ($process.ExitCode -ne 0) { throw ('Деинсталлятор Edge завершился с кодом ' + $process.ExitCode) }
}
Start-Sleep -Seconds 2
$remaining = @()
foreach ($root in $roots) {
    $versionDirectories = @(Get-ChildItem -LiteralPath $root -Directory -ErrorAction Stop)
    foreach ($versionDirectory in $versionDirectories) {
        $browser = Join-Path $versionDirectory.FullName 'msedge.exe'
        if (Test-Path -LiteralPath $browser -ErrorAction Stop) { $remaining += $browser }
    }
}
if ($remaining.Count -gt 0) { throw ('Браузер Edge всё ещё присутствует: ' + ($remaining -join '; ') + '. Возможно, удаление запрещено версией Windows или политикой организации.') }
";
        return RunElevatedPowerShellAsync(script);
    }

    public Task SetLegacyBootMenuAsync(bool enabled)
    {
        var desired = enabled ? "Legacy" : "Standard";
        var script = "$desired = '" + desired + "';\n" + @"
$current = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($current -join ' ')) }
$currentText = $current -join [Environment]::NewLine
$match = [regex]::Match($currentText, '(?im)^\s*bootmenupolicy\s+(\S+)')
$hadValue = $match.Success
$previous = if ($hadValue) { $match.Groups[1].Value } else { $null }
try {
    & bcdedit.exe /set '{current}' bootmenupolicy $desired
    if ($LASTEXITCODE -ne 0) { throw 'BCDEdit не применил bootmenupolicy.' }
    $verify = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD: ' + ($verify -join ' ')) }
    $verifyText = $verify -join [Environment]::NewLine
    if ($verifyText -notmatch ('(?im)^\s*bootmenupolicy\s+' + [regex]::Escape($desired) + '\s*$')) {
        throw 'Новое значение bootmenupolicy не подтверждено.'
    }
}
catch {
    $applyError = $_.Exception.Message
    if ($hadValue) {
        & bcdedit.exe /set '{current}' bootmenupolicy $previous
        if ($LASTEXITCODE -ne 0) { throw ($applyError + ' Откат прежнего bootmenupolicy также завершился ошибкой.') }
    } else {
        & bcdedit.exe /deletevalue '{current}' bootmenupolicy
        if ($LASTEXITCODE -notin @(0, 1)) { throw ($applyError + ' Не удалось удалить параметр при откате.') }
    }
    $restored = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw ($applyError + ' Не удалось проверить откат BCD.') }
    $restoredText = $restored -join [Environment]::NewLine
    $restoredMatch = [regex]::Match($restoredText, '(?im)^\s*bootmenupolicy\s+(\S+)')
    if ($hadValue -and (-not $restoredMatch.Success -or $restoredMatch.Groups[1].Value -ne $previous)) {
        throw ($applyError + ' Прежнее значение BCD не восстановлено.')
    }
    if (-not $hadValue -and $restoredMatch.Success) {
        throw ($applyError + ' Параметр BCD остался после отката.')
    }
    throw ('Операция отменена; прежнее состояние BCD восстановлено. Причина: ' + $applyError)
}
";
        return RunElevatedPowerShellAsync(script);
    }


})) {
                if ($matches[1].Trim() -notin @('No', 'Off', '0', 'False')) { $actual = $true }
            }
        }
    }
    if ($actual -ne [bool]__DISABLED__) { throw 'BCD не подтвердил ожидаемое состояние загрузки.' }
}
catch {
    $applyError = $_
    $rollbackErrors = @()
    foreach ($target in $targets) {
        $output = & bcdedit.exe /enum $target.Id 2>&1
        if ($LASTEXITCODE -ne 0) {
            $rollbackErrors += ('Не удалось прочитать BCD для отката ' + $target.Id)
            continue
        }
        foreach ($element in $target.Elements) {
            $key = $target.Id + '|' + $element
            try {
                if ($before.ContainsKey($key)) {
                    $savedValue = [string]$before[$key]
                    $result = & bcdedit.exe /set $target.Id $element $savedValue 2>&1
                    if ($LASTEXITCODE -ne 0) { throw ($result -join ' ') }
                }
                else {
                    $line = $output | Where-Object { $_ -match ('^\s*' + [regex]::Escape($element) + '\s+(.+?)\s*
    {
        const string script = """
$globalOutput = & bcdedit.exe /enum {globalsettings} 2>&1
if ($LASTEXITCODE -ne 0) { throw ($globalOutput -join [Environment]::NewLine) }
$currentOutput = & bcdedit.exe /enum {current} 2>&1
if ($LASTEXITCODE -ne 0) { throw ($currentOutput -join [Environment]::NewLine) }
$elements = @('custom:16000069', 'nobootuxprogress', 'quietboot')
$enabled = $false
foreach ($line in @($globalOutput) + @($currentOutput)) {
    $parts = @($line.Trim() -split ' +')
    if ($parts.Count -ge 2 -and $parts[0] -in $elements) {
        if ($parts[-1] -notin @('No', 'Off', '0', 'False')) { $enabled = $true }
    }
}
if ($enabled) { 'True' } else { 'False' }
""";
        return ParseBooleanOutput(await RunElevatedPowerShellWithOutputAsync(script), "параметр загрузки Windows");
    }

    public async Task<bool> SetBootAnimationDisabledAsync(bool disabled)
    {
        var script = BuildBootBcdTransactionScript(disabled,
            ("{globalsettings}", "custom:16000069",
                new[] { "custom:16000069", "nobootuxprogress", "quietboot" }),
            ("{current}", "quietboot", new[] { "quietboot" }));
        var actual = await RunElevatedPowerShellWithOutputAsync(script);
        return ParseBooleanOutput(actual, "проверка параметра загрузки Windows");
    }

    public async Task<bool> GetVerboseStatusEnabledAsync()
    {
        const string script = @"
$path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System'
$value = $null
if (Test-Path -LiteralPath $path -ErrorAction Stop) {
    $key = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($key.GetValueNames() -contains 'VerboseStatus') { $value = $key.GetValue('VerboseStatus') }
}
if ($null -eq $value) { 'False' }
elseif ($value -is [int] -and $value -in @(0, 1)) { $value -eq 1 }
else { throw 'Некорректное значение VerboseStatus.' }
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "подробные системные сообщения");
    }

    public Task SetVerboseStatusEnabledAsync(bool enabled)
    {
        const string path = @"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
        var script = enabled
            ? $"New-Item -Path '{path}' -Force | Out-Null; New-ItemProperty -Path '{path}' -Name VerboseStatus -PropertyType DWord -Value 1 -Force | Out-Null"
            : $"if (Test-Path -LiteralPath '{path}' -ErrorAction Stop) {{ $key = Get-Item -LiteralPath '{path}' -ErrorAction Stop; if ($key.GetValueNames() -contains 'VerboseStatus') {{ Remove-ItemProperty -LiteralPath '{path}' -Name VerboseStatus -ErrorAction Stop }} }}";
        return RunElevatedPowerShellAsync(script);
    }

    private static void NotifyPersonalizationChanged()
    {
        SendMessageTimeout(new IntPtr(0xFFFF), 0x001A, UIntPtr.Zero, "ImmersiveColorSet", 0x0002, 5000, out _);
    }

    public Task<bool> GetTelemetryRestrictedAsync()
    {
        var requirements = new (string Path, string Name, int Value)[]
        {
            (@"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "AllowTelemetry", 0),
            (@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "AllowTelemetry", 0),
            (@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "MaxTelemetryAllowed", 0),
            (@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "DoNotShowFeedbackNotifications", 1),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "AITEnable", 0),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "AllowTelemetry", 0),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisableEngine", 1),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisableInventory", 1),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisablePCA", 1),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisableUAR", 1)
        };

        foreach (var requirement in requirements)
        {
            using var key = Registry.LocalMachine.OpenSubKey(requirement.Path, writable: false);
            var raw = key?.GetValue(requirement.Name);
            if (raw is null)
                return Task.FromResult(false);
            if (raw is not int value)
                throw new InvalidOperationException("Windows вернула некорректное значение политики " + requirement.Name + ".");
            if (value != requirement.Value)
                return Task.FromResult(false);
        }

        return Task.FromResult(true);
    }

    public async Task SetTelemetryRestrictedAsync(bool restricted)
    {
        var script = "$restricted = " + (restricted ? "$true" : "$false") + @"
$items = @(
    @{ Path = 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Policies\DataCollection'; Name = 'AllowTelemetry'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection'; Name = 'AllowTelemetry'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection'; Name = 'MaxTelemetryAllowed'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection'; Name = 'DoNotShowFeedbackNotifications'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'AITEnable'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'AllowTelemetry'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisableEngine'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisableInventory'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisablePCA'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisableUAR'; Value = 1 }
)
foreach ($item in $items) {
    New-Item -Path $item.Path -Force -ErrorAction Stop | Out-Null
    $value = if ($restricted) { $item.Value } else { 1 - $item.Value }
    New-ItemProperty -Path $item.Path -Name $item.Name -PropertyType DWord -Value $value -Force -ErrorAction Stop | Out-Null
}
";
        await RunElevatedPowerShellAsync(script);
        if (await GetTelemetryRestrictedAsync() != restricted)
            throw new InvalidOperationException("Windows не подтвердила изменение полного набора политик телеметрии.");
    }

    public Task<bool> GetBingSearchDisabledAsync()
    {
        using var key = Registry.CurrentUser.OpenSubKey(
            @"Software\Policies\Microsoft\Windows\Explorer",
            writable: false);
        var value = key?.GetValue("DisableSearchBoxSuggestions");
        if (value is null)
            return Task.FromResult(false);
        if (value is not int number || number is not (0 or 1))
            throw new InvalidOperationException("В реестре сохранено некорректное значение Bing Search.");

        return Task.FromResult(number == 1);
    }

    public Task<bool> GetTaskViewAndWidgetsHiddenAsync()
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
        using var key = Registry.CurrentUser.OpenSubKey(path, writable: false);
        var taskView = key?.GetValue("ShowTaskViewButton", 1) ?? 1;
        var widgets = key?.GetValue("TaskbarDa", 1) ?? 1;
        var chat = key?.GetValue("TaskbarMn", 1) ?? 1;

        if (taskView is not int taskViewValue || taskViewValue is not (0 or 1) ||
            widgets is not int widgetsValue || widgetsValue is not (0 or 1) ||
            chat is not int chatValue || chatValue is not (0 or 1))
            throw new InvalidOperationException("Windows вернула некорректное состояние кнопок панели задач.");

        return Task.FromResult(taskViewValue == 0 && widgetsValue == 0 && chatValue == 0);
    }

    public Task SetTaskViewAndWidgetsHiddenAsync(bool hidden)
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
        using var key = Registry.CurrentUser.CreateSubKey(path, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть настройки панели задач.");
        var value = hidden ? 0 : 1;
        key.SetValue("ShowTaskViewButton", value, RegistryValueKind.DWord);
        key.SetValue("TaskbarDa", value, RegistryValueKind.DWord);
        key.SetValue("TaskbarMn", value, RegistryValueKind.DWord);
        return Task.CompletedTask;
    }

    public Task<bool> GetSearchAdsDisabledAsync()
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\SearchSettings";
        using var key = Registry.CurrentUser.OpenSubKey(path, writable: false);
        var value = key?.GetValue("IsDynamicSearchBoxEnabled", 1) ?? 1;
        if (value is not int number || number is not (0 or 1))
            throw new InvalidOperationException("Windows вернула некорректное состояние рекламы в поиске.");
        return Task.FromResult(number == 0);
    }

    public Task SetSearchAdsDisabledAsync(bool disabled)
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\SearchSettings";
        using var key = Registry.CurrentUser.CreateSubKey(path, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть настройки поиска Windows.");
        key.SetValue("IsDynamicSearchBoxEnabled", disabled ? 0 : 1, RegistryValueKind.DWord);
        return Task.CompletedTask;
    }

    public Task<bool> GetClipboardHistoryEnabledAsync()
    {
        const string path = @"Software\Microsoft\Clipboard";
        using var key = Registry.CurrentUser.OpenSubKey(path, writable: false);
        var value = key?.GetValue("EnableClipboardHistory", 0) ?? 0;
        if (value is not int number || number is not (0 or 1))
            throw new InvalidOperationException("Windows вернула некорректное состояние истории буфера обмена.");
        return Task.FromResult(number == 1);
    }

    public Task SetClipboardHistoryEnabledAsync(bool enabled)
    {
        const string path = @"Software\Microsoft\Clipboard";
        using var key = Registry.CurrentUser.CreateSubKey(path, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть настройки буфера обмена.");
        key.SetValue("EnableClipboardHistory", enabled ? 1 : 0, RegistryValueKind.DWord);
        return Task.CompletedTask;
    }

    public Task SetBingSearchDisabledAsync(bool disabled)
    {
        const string keyPath = @"HKCU\Software\Policies\Microsoft\Windows\Explorer";
        var script = disabled
            ? $"& reg.exe add '{keyPath}' /v DisableSearchBoxSuggestions /t REG_DWORD /d 1 /f; if ($LASTEXITCODE -ne 0) {{ exit $LASTEXITCODE }}"
            : $"& reg.exe query '{keyPath}' /v DisableSearchBoxSuggestions *> $null; if ($LASTEXITCODE -eq 0) {{ & reg.exe delete '{keyPath}' /v DisableSearchBoxSuggestions /f; if ($LASTEXITCODE -ne 0) {{ exit $LASTEXITCODE }} }}";
        return RunPowerShellAsync(script);
    }

    public async Task<bool> GetChkdskTimeoutIs60Async()
    {
        const string script = @"
$path = 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager'
$value = $null
if (Test-Path -LiteralPath $path -ErrorAction Stop) {
    $key = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($key.GetValueNames() -contains 'AutoChkTimeOut') { $value = $key.GetValue('AutoChkTimeOut') }
}
if ($null -eq $value) { 'False' }
elseif ($value -is [int] -and $value -ge 0 -and $value -le 600) { $value -eq 60 }
else { throw 'Некорректное значение AutoChkTimeOut.' }
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "таймаут CHKDSK");
    }

    public Task SetChkdskTimeoutIs60Async(bool enabled)
    {
        const string path = "HKLM:\\SYSTEM\\CurrentControlSet\\Control\\Session Manager";
        var script = enabled
            ? $"New-Item -Path '{path}' -Force | Out-Null; New-ItemProperty -Path '{path}' -Name AutoChkTimeOut -PropertyType DWord -Value 60 -Force | Out-Null"
            : $"if (Test-Path -LiteralPath '{path}' -ErrorAction Stop) {{ $key = Get-Item -LiteralPath '{path}' -ErrorAction Stop; if ($key.GetValueNames() -contains 'AutoChkTimeOut') {{ Remove-ItemProperty -LiteralPath '{path}' -Name AutoChkTimeOut -ErrorAction Stop }} }}";
        return RunElevatedPowerShellAsync(script);
    }

    public async Task<bool> GetStickyKeysEnabledAsync()
    {
        const string script = @"
$path = 'HKCU:\Control Panel\Accessibility\StickyKeys'
$flags = $null
if (Test-Path -LiteralPath $path -ErrorAction Stop) {
    $key = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($key.GetValueNames() -contains 'Flags') { $flags = $key.GetValue('Flags') }
}
if ($null -eq $flags) { 'False' }
elseif ($flags -is [string]) {
    $parsedFlags = 0
    if (-not [int]::TryParse($flags, [ref]$parsedFlags) -or $parsedFlags -lt 0 -or $parsedFlags -gt 65535) {
        throw 'Некорректное значение Flags для залипания клавиш.'
    }
    ($parsedFlags -band 1) -eq 1
} else { throw 'Некорректный тип Flags для залипания клавиш.' }
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "залипание клавиш");
    }

    public Task SetStickyKeysEnabledAsync(bool enabled)
    {
        var flags = enabled ? "511" : "506";
        var script = $"New-Item -Path 'HKCU:\\Control Panel\\Accessibility\\StickyKeys' -Force | Out-Null; New-ItemProperty -Path 'HKCU:\\Control Panel\\Accessibility\\StickyKeys' -Name Flags -PropertyType String -Value '{flags}' -Force | Out-Null";
        return RunPowerShellAsync(script);
    }

    public async Task<bool> GetHibernationEnabledAsync()
    {
        const string script = @"
$path = 'HKLM:\SYSTEM\CurrentControlSet\Control\Power'
$value = $null
if (Test-Path -LiteralPath $path -ErrorAction Stop) {
    $key = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($key.GetValueNames() -contains 'HibernateEnabled') { $value = $key.GetValue('HibernateEnabled') }
}
if ($null -eq $value) { 'False' }
elseif ($value -is [int] -and $value -in @(0, 1)) { $value -eq 1 }
else { throw 'Windows вернула некорректное значение HibernateEnabled.' }
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "гибернация");
    }

    public Task SetHibernationEnabledAsync(bool enabled) =>
        RunElevatedPowerShellAsync(enabled ? "powercfg.exe /hibernate on" : "powercfg.exe /hibernate off");

    public async Task RestartExplorerAsync()
    {
        var currentSession = Process.GetCurrentProcess().SessionId;

        static bool HasExplorerInSession(int sessionId)
        {
            var found = false;
            foreach (var process in Process.GetProcessesByName("explorer"))
            {
                try
                {
                    if (!process.HasExited && process.SessionId == sessionId)
                        found = true;
                }
                catch
                {
                }
                finally
                {
                    process.Dispose();
                }
            }
            return found;
        }

        var processes = Process.GetProcessesByName("explorer");
        foreach (var process in processes)
        {
            var shouldStop = false;
            try
            {
                shouldStop = !process.HasExited && process.SessionId == currentSession;
            }
            catch
            {
                shouldStop = false;
            }
            try
            {
                if (!shouldStop)
                    continue;
                process.Kill();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException("Не удалось корректно завершить Проводник. Перезапуск отменён: " + exception.Message, exception);
            }
            finally
            {
                process.Dispose();
            }
        }

        await Task.Delay(1500);
        if (!HasExplorerInSession(currentSession))
        {
            var explorerPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            if (!File.Exists(explorerPath))
                throw new FileNotFoundException("Не найден файл explorer.exe.", explorerPath);
            Process.Start(new ProcessStartInfo(explorerPath) { UseShellExecute = true });
        }

        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (HasExplorerInSession(currentSession))
                return;
            await Task.Delay(500);
        }
        throw new InvalidOperationException("Проводник не запустился после перезапуска. Запустите explorer.exe вручную.");
    }

    public Task RunSfcAsync() => RunElevatedPowerShellAsync("sfc.exe /scannow");

    public Task RunDismRestoreHealthAsync() => RunElevatedPowerShellAsync(
        "dism.exe /Online /Cleanup-Image /RestoreHealth");

    public async Task CleanupUserTempAsync()
    {
        const string script = @"
$tempPath = [System.IO.Path]::GetTempPath()
if (-not (Test-Path -LiteralPath $tempPath -PathType Container -ErrorAction Stop)) {
    throw 'Папка TEMP недоступна.'
}

$failures = [System.Collections.Generic.List[string]]::new()
$items = Get-ChildItem -LiteralPath $tempPath -Force -ErrorAction Stop
foreach ($item in $items) {
    try {
        Remove-Item -LiteralPath $item.FullName -Recurse -Force -ErrorAction Stop
    }
    catch {
        $failures.Add(('{0}: {1}' -f $item.Name, $_.Exception.Message))
    }
}

if ($failures.Count -gt 0) {
    $details = ($failures | Select-Object -First 5) -join '; '
    throw ('Не удалось удалить {0} объект(ов) TEMP. {1}' -f $failures.Count, $details)
}
";
        await RunPowerShellAsync(script);
    }


    private static string PipCacheDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "pip", "Cache");

    private static string ThumbnailCacheDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Windows", "Explorer");

    private static bool DirectoryExistsStrict(string directory)
    {
        try
        {
            var attributes = File.GetAttributes(directory);
            if ((attributes & FileAttributes.Directory) == 0)
                throw new IOException("Ожидался каталог: " + directory);
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static Task<long> GetDirectorySizeAsync(string directory, string searchPattern = "*") => Task.Run(() =>
    {
        if (!DirectoryExistsStrict(directory))
            return 0L;

        long total = 0;
        foreach (var file in Directory.EnumerateFiles(directory, searchPattern, SearchOption.AllDirectories))
            total = checked(total + new FileInfo(file).Length);
        return total;
    });

    public Task<long> GetPipCacheSizeAsync() => GetDirectorySizeAsync(PipCacheDirectory);

    public Task<long> GetThumbnailCacheSizeAsync() => GetDirectorySizeAsync(ThumbnailCacheDirectory, "thumbcache*.db");

    private static Task CleanDirectoryContentsAsync(string directory, string searchPattern = "*") => Task.Run(() =>
    {
        if (!DirectoryExistsStrict(directory))
            return;

        var failures = new List<string>();
        var files = Directory.EnumerateFiles(directory, searchPattern, SearchOption.AllDirectories).ToArray();
        foreach (var file in files)
        {
            try { File.Delete(file); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failures.Add(Path.GetFileName(file) + ": " + exception.Message);
            }
        }

        if (searchPattern == "*")
        {
            var subdirectories = Directory.EnumerateDirectories(directory, "*", SearchOption.AllDirectories)
                .OrderByDescending(path => path.Length).ToArray();
            foreach (var subdirectory in subdirectories)
            {
                try { Directory.Delete(subdirectory, false); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    failures.Add(Path.GetFileName(subdirectory) + ": " + exception.Message);
                }
            }
        }

        if (failures.Count > 0)
            throw new IOException("Не удалось удалить часть файлов кэша: " + string.Join("; ", failures.Take(5)));
    });

    public Task CleanPipCacheAsync() => CleanDirectoryContentsAsync(PipCacheDirectory);

    public Task CleanThumbnailCacheAsync() => CleanDirectoryContentsAsync(ThumbnailCacheDirectory, "thumbcache*.db");

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? rootPath, uint flags);

    public Task EmptyRecycleBinAsync() => Task.Run(() =>
    {
        const uint noConfirmation = 0x00000001;
        const uint noProgressUi = 0x00000002;
        const uint noSound = 0x00000004;
        var result = SHEmptyRecycleBin(IntPtr.Zero, null, noConfirmation | noProgressUi | noSound);
        if (result < 0)
            Marshal.ThrowExceptionForHR(result);
    });

    public async Task<string> CreateBatteryReportAsync()
    {
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (string.IsNullOrWhiteSpace(documents))
            throw new DirectoryNotFoundException("Не удалось определить папку «Документы».");

        var reportDirectory = Path.Combine(documents, "Assistant Reports");
        Directory.CreateDirectory(reportDirectory);
        var reportPath = Path.Combine(reportDirectory, "battery-report-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".html");
        var startInfo = new ProcessStartInfo
        {
            FileName = "powercfg.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("/batteryreport");
        startInfo.ArgumentList.Add("/output");
        startInfo.ArgumentList.Add(reportPath);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Не удалось запустить powercfg.exe.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        if (process.ExitCode != 0 || !File.Exists(reportPath) || new FileInfo(reportPath).Length == 0)
            throw new InvalidOperationException("powercfg не сформировал отчёт. " + (stderr + " " + stdout).Trim());
        return reportPath;
    }

    public Task<long> GetUserTempSizeAsync() => Task.Run(() =>
    {
        var tempPath = Path.GetTempPath();
        if (!Directory.Exists(tempPath))
            throw new DirectoryNotFoundException("Папка TEMP не найдена или недоступна.");

        long totalBytes = 0;
        var pending = new Stack<string>();
        pending.Push(tempPath);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            foreach (var file in Directory.EnumerateFiles(directory))
                totalBytes = checked(totalBytes + new FileInfo(file).Length);

            foreach (var child in Directory.EnumerateDirectories(directory))
                pending.Push(child);
        }

        return totalBytes;
    });


    private static async Task<string> RunPowerCfgAsync(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo { FileName = "powercfg.exe", UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Не удалось запустить powercfg.exe.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await outputTask;
        var error = await errorTask;
        if (process.ExitCode != 0) throw new InvalidOperationException(string.Join(" ", new[] { error, output }.Where(value => !string.IsNullOrWhiteSpace(value))).Trim());
        return output.Trim();
    }

    private static Guid ParsePowerCfgGuid(string output, string description)
    {
        var match = Regex.Match(output, @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
        return match.Success && Guid.TryParse(match.Value, out var value) ? value : throw new InvalidOperationException("Не удалось определить GUID: " + description + ".");
    }

    private static Guid? FindUltimatePerformanceGuid(string output)
    {
        foreach (var line in output.Split(new[] { "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.Contains("Ultimate Performance", StringComparison.OrdinalIgnoreCase) && !line.Contains("Максимальная производительность", StringComparison.OrdinalIgnoreCase)) continue;
            var match = Regex.Match(line, @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
            if (match.Success && Guid.TryParse(match.Value, out var value)) return value;
        }
        return null;
    }

    public async Task<UltimatePerformancePlanState> ReadUltimatePerformancePlanStateAsync()
    {
        var active = ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "активная схема");
        var target = FindUltimatePerformanceGuid(await RunPowerCfgAsync("/list"));
        return new UltimatePerformancePlanState(target.HasValue && active == target.Value, File.Exists(UltimatePerformanceBackupPath));
    }

    public async Task EnableUltimatePerformancePlanAsync()
    {
        if (File.Exists(UltimatePerformanceBackupPath)) throw new InvalidOperationException("Сначала восстановите предыдущую схему питания.");
        var previous = ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "активная схема");
        var target = FindUltimatePerformanceGuid(await RunPowerCfgAsync("/list"));
        if (!target.HasValue) target = ParsePowerCfgGuid(await RunPowerCfgAsync("/duplicatescheme", "e9a42b02-d5df-448d-aa00-03f14749eb61"), "созданная схема");
        if (target.Value == previous) return;
        Directory.CreateDirectory(Path.GetDirectoryName(UltimatePerformanceBackupPath)!);
        await File.WriteAllTextAsync(UltimatePerformanceBackupPath, previous.ToString("D"));
        try
        {
            await RunPowerCfgAsync("/setactive", target.Value.ToString("D"));
            if (ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "активная схема") != target.Value)
                throw new InvalidOperationException("Windows не подтвердила включение схемы максимальной производительности.");
        }
        catch (Exception applyException)
        {
            try
            {
                await RunPowerCfgAsync("/setactive", previous.ToString("D"));
                if (ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "восстановленная схема") != previous)
                    throw new InvalidOperationException("Исходная схема не восстановлена.");
                File.Delete(UltimatePerformanceBackupPath);
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException("Не удалось включить схему и подтвердить возврат предыдущей. Резервная копия сохранена.", applyException, rollbackException);
            }
            throw;
        }
    }

    public async Task RestorePreviousPowerPlanAsync()
    {
        if (!File.Exists(UltimatePerformanceBackupPath)) throw new InvalidOperationException("Резервная копия предыдущей схемы не найдена.");
        var value = (await File.ReadAllTextAsync(UltimatePerformanceBackupPath)).Trim();
        if (!Guid.TryParse(value, out var previous)) throw new InvalidOperationException("Резервная копия схемы повреждена.");
        await RunPowerCfgAsync("/setactive", previous.ToString("D"));
        if (ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "восстановленная схема") != previous)
            throw new InvalidOperationException("Windows не подтвердила восстановление предыдущей схемы.");
        File.Delete(UltimatePerformanceBackupPath);
    }

    public async Task<AdvancedBootOptionsState> ReadAdvancedBootOptionsStateAsync()
    {
        const string script = @"
$output = & bcdedit.exe /enum '{globalsettings}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($output -join ' ')) }
$match = [regex]::Match(($output -join [Environment]::NewLine), '(?im)^\s*advancedoptions\s+(Yes|No|true|false)\s*$')
if (-not $match.Success) { 'Absent' } else { $match.Groups[1].Value }
";
        var value = (await RunPowerShellAsync(script)).Trim();
        bool? enabled = value.Equals("Yes", StringComparison.OrdinalIgnoreCase) || value.Equals("true", StringComparison.OrdinalIgnoreCase) ? true :
            value.Equals("No", StringComparison.OrdinalIgnoreCase) || value.Equals("false", StringComparison.OrdinalIgnoreCase) ? false :
            value.Equals("Absent", StringComparison.OrdinalIgnoreCase) ? null :
            throw new InvalidOperationException("Не удалось распознать advancedoptions.");
        return new AdvancedBootOptionsState(enabled, File.Exists(AdvancedBootOptionsBackupPath));
    }

    private async Task ApplyAdvancedBootValueAsync(string value)
    {
        if (value is not ("Absent" or "Yes" or "No" or "true" or "false")) throw new InvalidOperationException("Недопустимое значение advancedoptions.");
        var script = value == "Absent"
            ? @"
$output = & bcdedit.exe /enum '{globalsettings}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($output -join ' ')) }
$match = [regex]::Match(($output -join [Environment]::NewLine), '(?im)^\s*advancedoptions\s+(Yes|No|true|false)\s*$')
if ($match.Success) {
    & bcdedit.exe /deletevalue '{globalsettings}' advancedoptions 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось удалить advancedoptions.' }
}
"
            : "$value = '" + value + @"'
& bcdedit.exe /set '{globalsettings}' advancedoptions $value 2>&1 | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'BCDEdit не смог изменить advancedoptions.' }
";
        await RunElevatedPowerShellAsync(script);
        var actual = await ReadAdvancedBootOptionsStateAsync();
        var expected = value == "Absent" ? (bool?)null : value == "Yes" || value == "true";
        if (actual.Enabled != expected) throw new InvalidOperationException("Windows не подтвердила advancedoptions.");
    }

    public async Task SetAdvancedBootOptionsAsync(bool enabled)
    {
        var previous = await ReadAdvancedBootOptionsStateAsync();
        var hadBackup = File.Exists(AdvancedBootOptionsBackupPath);
        if (!hadBackup)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(AdvancedBootOptionsBackupPath)!);
            await File.WriteAllTextAsync(AdvancedBootOptionsBackupPath, previous.Enabled switch { true => "Yes", false => "No", null => "Absent" });
        }
        try { await ApplyAdvancedBootValueAsync(enabled ? "Yes" : "No"); }
        catch (OperationCanceledException)
        {
            if (!hadBackup && File.Exists(AdvancedBootOptionsBackupPath))
                File.Delete(AdvancedBootOptionsBackupPath);
            throw;
        }
        catch (Exception applyException)
        {
            try
            {
                var rollbackValue = previous.Enabled switch { true => "Yes", false => "No", null => "Absent" };
                await ApplyAdvancedBootValueAsync(rollbackValue);
                if (!hadBackup && File.Exists(AdvancedBootOptionsBackupPath))
                    File.Delete(AdvancedBootOptionsBackupPath);
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException("Не удалось изменить advancedoptions и подтвердить возврат состояния до операции. Резервная копия сохранена.", applyException, rollbackException);
            }
            throw;
        }
    }

    public async Task RestoreAdvancedBootOptionsAsync()
    {
        if (!File.Exists(AdvancedBootOptionsBackupPath)) throw new InvalidOperationException("Резервная копия advancedoptions не найдена.");
        var saved = (await File.ReadAllTextAsync(AdvancedBootOptionsBackupPath)).Trim();
        await ApplyAdvancedBootValueAsync(saved);
        File.Delete(AdvancedBootOptionsBackupPath);
    }

    public async Task<WindowsPerformanceSnapshot> ReadPerformanceSnapshotAsync()
    {
        const string script = @"
function Read-Index($subgroup, $setting) {
  $query = & powercfg.exe /query SCHEME_CURRENT $subgroup $setting 2>&1
  if ($LASTEXITCODE -ne 0) { throw ('powercfg /query failed: ' + ($query -join ' ')) }
  $text = $query -join ' '
  $indexes = [regex]::Matches($text, '0x([0-9a-fA-F]+)')
  if ($indexes.Count -lt 2) {
    throw ('Could not parse AC/DC indexes from powercfg output: ' + $text)
  }
  $ac = $indexes[$indexes.Count - 2].Groups[1].Value
  $dc = $indexes[$indexes.Count - 1].Groups[1].Value
  return @([Convert]::ToInt64($ac, 16), [Convert]::ToInt64($dc, 16))
}
$processor = Read-Index '54533251-82be-4824-96c1-47b60b740d00' 'bc5038f7-23e0-4960-96da-33abaf5935ec'
$sleep = Read-Index '238c9fa8-0aad-41ed-83f4-97be242c8f20' '29f6c1db-86da-48c5-9fdb-f2b67b1f44da'
$display = Read-Index '7516b95f-f776-4464-8c53-06167f40cc99' '3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e'
'{0}|{1}|{2}|{3}|{4}|{5}' -f $processor[0],$processor[1],$sleep[0],$sleep[1],$display[0],$display[1]
";
        var output = (await RunPowerShellAsync(script)).Trim();
        var values = output.Split('|');
        if (values.Length != 6 || values.Any(value => !int.TryParse(value, out _)))
            throw new InvalidOperationException("Не удалось прочитать все параметры активной схемы электропитания.");

        var numbers = values.Select(value => int.Parse(value, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        if (numbers[0] is < 1 or > 100 || numbers[1] is < 1 or > 100 ||
            numbers.Skip(2).Any(value => value < 0))
            throw new InvalidOperationException("Windows вернула некорректные значения схемы электропитания.");

        return new WindowsPerformanceSnapshot(numbers[0], numbers[1], numbers[2], numbers[3],
            numbers[4], numbers[5], File.Exists(PowerTimerBackupPath));
    }

    public async Task SetProcessorLimitAsync(int percent)
    {
        if (percent is < 10 or > 100)
            throw new ArgumentOutOfRangeException(nameof(percent), "Процент должен быть от 10 до 100.");

        var before = await ReadPerformanceSnapshotAsync();
        try
        {
            await SetProcessorLimitValuesAsync(percent, percent);
            var actual = await ReadPerformanceSnapshotAsync();
            if (actual.ProcessorAcPercent != percent || actual.ProcessorDcPercent != percent)
                throw new InvalidOperationException("Windows не подтвердила новое ограничение процессора для обоих режимов питания.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception applyException)
        {
            try
            {
                await SetProcessorLimitValuesAsync(before.ProcessorAcPercent, before.ProcessorDcPercent);
                var restored = await ReadPerformanceSnapshotAsync();
                if (restored.ProcessorAcPercent != before.ProcessorAcPercent ||
                    restored.ProcessorDcPercent != before.ProcessorDcPercent)
                    throw new InvalidOperationException("Windows не подтвердила восстановление исходных ограничений процессора.");
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Не удалось применить ограничение процессора, а автоматическое восстановление исходных значений не подтверждено.",
                    applyException, rollbackException);
            }

            throw;
        }
    }

    private static Task SetProcessorLimitValuesAsync(int acPercent, int dcPercent)
    {
        if (acPercent is < 1 or > 100 || dcPercent is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(acPercent), "Исходные значения процессора вне допустимого диапазона.");

        const string subgroup = "54533251-82be-4824-96c1-47b60b740d00";
        const string setting = "bc5038f7-23e0-4960-96da-33abaf5935ec";
        var ac = acPercent.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var dc = dcPercent.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return RunElevatedPowerShellAsync(
            $"powercfg.exe /setacvalueindex SCHEME_CURRENT {subgroup} {setting} {ac}; " +
            $"if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось задать ограничение процессора для сети.' }}; " +
            $"powercfg.exe /setdcvalueindex SCHEME_CURRENT {subgroup} {setting} {dc}; " +
            $"if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось задать ограничение процессора для батареи.' }}; " +
            "powercfg.exe /setactive SCHEME_CURRENT; if ($LASTEXITCODE -ne 0) { throw 'Не удалось активировать схему электропитания.' }");
    }

    public async Task DisablePowerTimersAsync()
    {
        var current = await ReadPerformanceSnapshotAsync();
        if (current.AllPowerTimersDisabled)
            return;

        var directory = Path.GetDirectoryName(PowerTimerBackupPath)!;
        Directory.CreateDirectory(directory);
        var backup = new[]
        {
            current.SleepAcSeconds, current.SleepDcSeconds,
            current.DisplayAcSeconds, current.DisplayDcSeconds
        };
        var tempPath = PowerTimerBackupPath + ".tmp";
        await File.WriteAllTextAsync(tempPath, JsonSerializer.Serialize(backup));
        File.Move(tempPath, PowerTimerBackupPath, true);

        try
        {
            await SetPowerTimersAsync(0, 0, 0, 0);
            var applied = await ReadPerformanceSnapshotAsync();
            if (!applied.AllPowerTimersDisabled)
                throw new InvalidOperationException("Windows не подтвердила отключение всех таймеров сна и дисплея.");
        }
        catch (OperationCanceledException)
        {
            try { File.Delete(PowerTimerBackupPath); } catch (IOException) { }
            throw;
        }
        catch (Exception applyException)
        {
            try
            {
                await SetPowerTimersAsync(
                    current.SleepAcSeconds, current.SleepDcSeconds,
                    current.DisplayAcSeconds, current.DisplayDcSeconds);
                var restored = await ReadPerformanceSnapshotAsync();
                if (restored.SleepAcSeconds != current.SleepAcSeconds ||
                    restored.SleepDcSeconds != current.SleepDcSeconds ||
                    restored.DisplayAcSeconds != current.DisplayAcSeconds ||
                    restored.DisplayDcSeconds != current.DisplayDcSeconds)
                    throw new InvalidOperationException("Windows не подтвердила возврат исходных таймеров.");
                File.Delete(PowerTimerBackupPath);
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Не удалось отключить таймеры, а автоматический откат не подтверждён. Файл резервной копии сохранён: " +
                    PowerTimerBackupPath, applyException, rollbackException);
            }

            throw;
        }
    }

    public async Task RestorePowerTimersAsync()
    {
        if (!File.Exists(PowerTimerBackupPath))
            throw new InvalidOperationException("Assistant не сохранял исходные таймеры. Чтобы не подменять ваши настройки значениями по умолчанию, автоматическое восстановление отменено.");

        var backup = JsonSerializer.Deserialize<int[]>(await File.ReadAllTextAsync(PowerTimerBackupPath));
        if (backup is not { Length: 4 } || backup.Any(value => value < 0))
            throw new InvalidOperationException("Файл сохранённых таймеров повреждён. Исходные значения не применены.");

        var before = await ReadPerformanceSnapshotAsync();
        try
        {
            await SetPowerTimersAsync(backup[0], backup[1], backup[2], backup[3]);
            var actual = await ReadPerformanceSnapshotAsync();
            if (actual.SleepAcSeconds != backup[0] || actual.SleepDcSeconds != backup[1] ||
                actual.DisplayAcSeconds != backup[2] || actual.DisplayDcSeconds != backup[3])
                throw new InvalidOperationException("Windows не подтвердила восстановление всех сохранённых таймеров.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception applyException)
        {
            try
            {
                await SetPowerTimersAsync(
                    before.SleepAcSeconds, before.SleepDcSeconds,
                    before.DisplayAcSeconds, before.DisplayDcSeconds);
                var restored = await ReadPerformanceSnapshotAsync();
                if (restored.SleepAcSeconds != before.SleepAcSeconds ||
                    restored.SleepDcSeconds != before.SleepDcSeconds ||
                    restored.DisplayAcSeconds != before.DisplayAcSeconds ||
                    restored.DisplayDcSeconds != before.DisplayDcSeconds)
                    throw new InvalidOperationException("Windows не подтвердила возврат параметров, существовавших до восстановления.");
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Не удалось восстановить сохранённые таймеры, а возврат предыдущего состояния также не подтверждён. Резервная копия сохранена: " +
                    PowerTimerBackupPath, applyException, rollbackException);
            }

            throw;
        }

        File.Delete(PowerTimerBackupPath);
    }

    private static Task SetPowerTimersAsync(int sleepAc, int sleepDc, int displayAc, int displayDc)
    {
        const string sleepGroup = "238c9fa8-0aad-41ed-83f4-97be242c8f20";
        const string sleepSetting = "29f6c1db-86da-48c5-9fdb-f2b67b1f44da";
        const string displayGroup = "7516b95f-f776-4464-8c53-06167f40cc99";
        const string displaySetting = "3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e";
        return RunElevatedPowerShellAsync(
            $"powercfg.exe /setacvalueindex SCHEME_CURRENT {sleepGroup} {sleepSetting} {sleepAc}; if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось изменить таймер сна для сети.' }}; " +
            $"powercfg.exe /setdcvalueindex SCHEME_CURRENT {sleepGroup} {sleepSetting} {sleepDc}; if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось изменить таймер сна для батареи.' }}; " +
            $"powercfg.exe /setacvalueindex SCHEME_CURRENT {displayGroup} {displaySetting} {displayAc}; if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось изменить таймер дисплея для сети.' }}; " +
            $"powercfg.exe /setdcvalueindex SCHEME_CURRENT {displayGroup} {displaySetting} {displayDc}; if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось изменить таймер дисплея для батареи.' }}; " +
            "powercfg.exe /setactive SCHEME_CURRENT; if ($LASTEXITCODE -ne 0) { throw 'Не удалось активировать схему электропитания.' }");
    }
    public Task InstallLocalGroupPolicyEditorAsync() => RunElevatedPowerShellAsync(@"
$gpedit = Join-Path $env:SystemRoot 'System32\gpedit.msc'
if (Test-Path -LiteralPath $gpedit -ErrorAction Stop) { return }
$packageRoot = Join-Path $env:SystemRoot 'servicing\Packages'
$extensions = @(Get-ChildItem -LiteralPath $packageRoot -Filter 'Microsoft-Windows-GroupPolicy-ClientExtensions-Package~3*.mum' -File -ErrorAction Stop)
$tools = @(Get-ChildItem -LiteralPath $packageRoot -Filter 'Microsoft-Windows-GroupPolicy-ClientTools-Package~3*.mum' -File -ErrorAction Stop)
$packages = @($extensions + $tools)
if ($packages.Count -eq 0) { throw 'В локальном хранилище Windows не найдены пакеты редактора групповой политики.' }
$restartRequired = $false
$installedPackages = @()
foreach ($item in $packages) {
    & dism.exe /Online /Add-Package ('/PackagePath:' + $item.FullName) /NoRestart
    $code = $LASTEXITCODE
    if ($code -eq 0) {
        $installedPackages += $item.Name
    } elseif ($code -eq 3010) {
        $installedPackages += $item.Name
        $restartRequired = $true
    } else {
        $partial = if ($installedPackages.Count -gt 0) {
            ' Уже установлены пакеты: ' + ($installedPackages -join ', ') + '. Система находится в частично изменённом состоянии; проверьте компоненты после перезагрузки.'
        } else { '' }
        throw ('DISM не смог установить пакет ' + $item.Name + '. Код: ' + $code + '.' + $partial)
    }
}
if (-not (Test-Path -LiteralPath $gpedit -ErrorAction Stop) -and -not $restartRequired) { throw 'DISM завершился, но gpedit.msc не появился.' }
if ($restartRequired) { exit 3010 }
");

    public Task<bool> GetDirectPlayEnabledAsync()
    {
        using var searcher = new ManagementObjectSearcher(
            "SELECT InstallState FROM Win32_OptionalFeature WHERE Name='DirectPlay'");
        using var features = searcher.Get();
        foreach (ManagementObject feature in features)
        {
            using (feature)
                return Task.FromResult(Convert.ToInt32(feature["InstallState"] ?? 0) == 1);
        }

        return Task.FromResult(false);
    }

    public Task InstallDirectPlayAsync() => RunElevatedPowerShellAsync(@"
$result = Enable-WindowsOptionalFeature -Online -FeatureName DirectPlay -All -NoRestart -ErrorAction Stop
$state = [string](Get-WindowsOptionalFeature -Online -FeatureName DirectPlay -ErrorAction Stop).State
if ($state -eq 'EnablePending') { exit 3010 }
if ($state -ne 'Enabled') { throw ('DirectPlay не включён. Состояние: ' + $state) }
");

    public Task InstallNetFx3Async() => RunElevatedPowerShellAsync(@"
$result = Enable-WindowsOptionalFeature -Online -FeatureName NetFx3 -All -NoRestart -ErrorAction Stop
$state = [string](Get-WindowsOptionalFeature -Online -FeatureName NetFx3 -ErrorAction Stop).State
if ($state -eq 'EnablePending') { exit 3010 }
if ($state -ne 'Enabled') { throw ('.NET Framework 3.5 не включён. Состояние: ' + $state) }
");

    public Task EnablePhotoViewerAsync() => RunElevatedPowerShellAsync(@"
$applicationKey = 'HKLM:\SOFTWARE\Classes\Applications\photoviewer.dll\shell\open'
$commandKey = Join-Path $applicationKey 'command'
New-Item -Path $applicationKey -Force -ErrorAction Stop | Out-Null
New-ItemProperty -LiteralPath $applicationKey -Name 'MuiVerb' -Value '@photoviewer.dll,-3043' -PropertyType String -Force -ErrorAction Stop | Out-Null
New-Item -Path $commandKey -Force -ErrorAction Stop | Out-Null
$command = '%SystemRoot%\System32\rundll32.exe ""%ProgramFiles%\Windows Photo Viewer\PhotoViewer.dll"", ImageView_Fullscreen %1'
$commandRegistryKey = Get-Item -LiteralPath $commandKey -ErrorAction Stop
$commandRegistryKey.SetValue('', $command, [Microsoft.Win32.RegistryValueKind]::ExpandString)
$actualCommand = $commandRegistryKey.GetValue('', $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
$actualKind = $commandRegistryKey.GetValueKind('')
if ($actualCommand -ne $command -or $actualKind -ne [Microsoft.Win32.RegistryValueKind]::ExpandString) {
  throw 'Не удалось зарегистрировать команду запуска Windows Photo Viewer.'
}

$base = 'HKLM:\SOFTWARE\Microsoft\Windows Photo Viewer\Capabilities\FileAssociations'
New-Item -Path $base -Force -ErrorAction Stop | Out-Null
$extensions = @('.jpg','.jpeg','.png','.bmp','.gif','.tif','.tiff')
foreach ($extension in $extensions) {
  New-ItemProperty -LiteralPath $base -Name $extension -Value 'PhotoViewer.FileAssoc.Tiff' -PropertyType String -Force -ErrorAction Stop | Out-Null
}
$missing = @()
$associationKey = Get-Item -LiteralPath $base -ErrorAction Stop
foreach ($extension in $extensions) {
  if ($associationKey.GetValueNames() -notcontains $extension) {
    $missing += $extension
    continue
  }
  $actual = $associationKey.GetValue($extension)
  if ($actual -ne 'PhotoViewer.FileAssoc.Tiff') { $missing += $extension }
}
if ($missing.Count -gt 0) { throw ('Не удалось зарегистрировать расширения: ' + ($missing -join ', ')) }
");

    public Task EnablePowerShellScriptsAsync() => RunPowerShellAsync(@"
Set-ExecutionPolicy -Scope CurrentUser -ExecutionPolicy RemoteSigned -Force
$userPolicy = Get-ExecutionPolicy -Scope CurrentUser
$effectivePolicy = Get-ExecutionPolicy
if ($userPolicy -ne 'RemoteSigned') {
    throw ('Не удалось установить ExecutionPolicy для текущего пользователя. Текущее значение: ' + $userPolicy)
}
if ($effectivePolicy -notin @('RemoteSigned', 'Unrestricted', 'Bypass')) {
    throw ('Политика PowerShell более высокого приоритета блокирует запуск неподписанных сценариев. Эффективная политика: ' + $effectivePolicy)
}
");

    public async Task DisableXboxDvrAsync()
    {
        static (bool Exists, object? Value, RegistryValueKind Kind) ReadUserValue(string subKeyPath, string valueName)
        {
            using var key = Registry.CurrentUser.OpenSubKey(subKeyPath, writable: false);
            if (key is null || !key.GetValueNames().Contains(valueName, StringComparer.OrdinalIgnoreCase))
                return (false, null, RegistryValueKind.DWord);
            return (true, key.GetValue(valueName), key.GetValueKind(valueName));
        }

        static void RestoreUserValue(string subKeyPath, string valueName, (bool Exists, object? Value, RegistryValueKind Kind) previous)
        {
            using var key = Registry.CurrentUser.CreateSubKey(subKeyPath, writable: true)
                ?? throw new InvalidOperationException("Не удалось открыть пользовательский раздел реестра для отката.");
            if (previous.Exists)
                key.SetValue(valueName, previous.Value!, previous.Kind);
            else
                key.DeleteValue(valueName, throwOnMissingValue: false);
        }

        const string gameConfigPath = @"System\GameConfigStore";
        const string gameDvrPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR";
        var previousGameDvrEnabled = ReadUserValue(gameConfigPath, "GameDVR_Enabled");
        var previousAppCaptureEnabled = ReadUserValue(gameDvrPath, "AppCaptureEnabled");

        try
        {
            // Apply per-user settings in the interactive user's hive before requesting elevation.
            await RunPowerShellAsync(@"
$gameConfig = 'HKCU:\System\GameConfigStore'
$gameDvr = 'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR'
New-Item -Path $gameConfig -Force -ErrorAction Stop | Out-Null
New-Item -Path $gameDvr -Force -ErrorAction Stop | Out-Null
New-ItemProperty -LiteralPath $gameConfig -Name 'GameDVR_Enabled' -Value 0 -PropertyType DWord -Force -ErrorAction Stop | Out-Null
New-ItemProperty -LiteralPath $gameDvr -Name 'AppCaptureEnabled' -Value 0 -PropertyType DWord -Force -ErrorAction Stop | Out-Null
$a = (Get-ItemProperty -LiteralPath $gameConfig -Name 'GameDVR_Enabled' -ErrorAction Stop).GameDVR_Enabled
$b = (Get-ItemProperty -LiteralPath $gameDvr -Name 'AppCaptureEnabled' -ErrorAction Stop).AppCaptureEnabled
if ($a -ne 0 -or $b -ne 0) { throw 'Windows не подтвердила отключение Game DVR для текущего пользователя.' }
");

            await RunElevatedPowerShellAsync(@"
$gameDvrPolicy = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\GameDVR'
$keyExisted = Test-Path -LiteralPath $gameDvrPolicy -ErrorAction Stop
$previousKey = if ($keyExisted) { Get-Item -LiteralPath $gameDvrPolicy -ErrorAction Stop } else { $null }
$hadValue = $keyExisted -and $previousKey.GetValueNames() -contains 'AllowGameDVR'
$previousValue = if ($hadValue) { $previousKey.GetValue('AllowGameDVR') } else { $null }
$previousKind = if ($hadValue) { $previousKey.GetValueKind('AllowGameDVR') } else { [Microsoft.Win32.RegistryValueKind]::DWord }
try {
    New-Item -Path $gameDvrPolicy -Force -ErrorAction Stop | Out-Null
    New-ItemProperty -LiteralPath $gameDvrPolicy -Name 'AllowGameDVR' -Value 0 -PropertyType DWord -Force -ErrorAction Stop | Out-Null
    $actual = (Get-ItemProperty -LiteralPath $gameDvrPolicy -Name 'AllowGameDVR' -ErrorAction Stop).AllowGameDVR
    if ($actual -ne 0) { throw 'Windows не подтвердила отключение Game DVR в системной политике.' }
}
catch {
    $applyError = $_.Exception.Message
    try {
        if ($hadValue) {
            $restoreKey = Get-Item -LiteralPath $gameDvrPolicy -ErrorAction Stop
            $restoreKey.SetValue('AllowGameDVR', $previousValue, $previousKind)
        } else {
            Remove-ItemProperty -LiteralPath $gameDvrPolicy -Name 'AllowGameDVR' -ErrorAction SilentlyContinue
        }
        $verifyKey = Get-Item -LiteralPath $gameDvrPolicy -ErrorAction Stop
        $valueStillExists = $verifyKey.GetValueNames() -contains 'AllowGameDVR'
        if ($hadValue) {
            if (-not $valueStillExists -or $verifyKey.GetValue('AllowGameDVR') -ne $previousValue -or $verifyKey.GetValueKind('AllowGameDVR') -ne $previousKind) {
                throw 'Исходное значение системной политики Game DVR не восстановлено.'
            }
        } elseif ($valueStillExists) {
            throw 'Временная системная политика Game DVR осталась после отката.'
        }
    }
    catch {
        throw ('Не удалось применить системную политику Game DVR: ' + $applyError + '. Не удалось вернуть исходное значение: ' + $_.Exception.Message)
    }
    throw $applyError
}
");
        }
        catch (Exception applyException)
        {
            try
            {
                RestoreUserValue(gameConfigPath, "GameDVR_Enabled", previousGameDvrEnabled);
                RestoreUserValue(gameDvrPath, "AppCaptureEnabled", previousAppCaptureEnabled);
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Отключение Game DVR завершилось ошибкой; пользовательские параметры не удалось полностью вернуть. Проверьте GameDVR_Enabled и AppCaptureEnabled в HKCU.",
                    applyException,
                    rollbackException);
            }

            throw;
        }
    }

    private static string HyperVForceDisableBackupPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "WindowsSettings", "hyperv-force-disable-backup.json");

    public bool HasHyperVForceDisableBackup() => File.Exists(HyperVForceDisableBackupPath);

    public async Task ForceDisableHyperVAsync()
    {
        if (File.Exists(HyperVForceDisableBackupPath))
            throw new InvalidOperationException("Исходное значение BCD уже сохранено. Сначала восстановите его.");

        var backupPath = HyperVForceDisableBackupPath.Replace("'", "''");
        var script = "$backupPath = '" + backupPath + @"'
if (Test-Path -LiteralPath $backupPath) { throw 'Резервная копия BCD уже существует.' }
$bcdBeforeOutput = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD до изменения: ' + ($bcdBeforeOutput -join ' ')) }
$bcdBeforeText = $bcdBeforeOutput -join [Environment]::NewLine
$bcdBeforeMatch = [regex]::Match($bcdBeforeText, '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
$bcdHadExplicitValue = $bcdBeforeMatch.Success
$bcdPreviousValue = if ($bcdHadExplicitValue) { $bcdBeforeMatch.Groups[1].Value } else { $null }
$document = [pscustomobject]@{
    BcdHadExplicitValue = $bcdHadExplicitValue
    BcdPreviousValue = $bcdPreviousValue
}
New-Item -ItemType Directory -Path (Split-Path -Parent $backupPath) -Force -ErrorAction Stop | Out-Null
ConvertTo-Json -InputObject $document -Depth 3 | Set-Content -LiteralPath $backupPath -Encoding UTF8 -ErrorAction Stop
try {
    & bcdedit.exe /set '{current}' hypervisorlaunchtype Off
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось установить hypervisorlaunchtype Off в BCD.' }

    $verifyOutput = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD после изменения: ' + ($verifyOutput -join ' ')) }
    $verifyMatch = [regex]::Match(($verifyOutput -join [Environment]::NewLine), '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
    if (-not $verifyMatch.Success -or $verifyMatch.Groups[1].Value -ne 'Off') {
        throw 'Windows не подтвердила hypervisorlaunchtype Off.'
    }
}
catch {
    $applyError = $_.Exception.Message
    try {
        if ($bcdHadExplicitValue) {
            & bcdedit.exe /set '{current}' hypervisorlaunchtype ([string]$bcdPreviousValue)
            if ($LASTEXITCODE -ne 0) { throw 'Не удалось вернуть прежнее значение hypervisorlaunchtype.' }
        }
        else {
            & bcdedit.exe /deletevalue '{current}' hypervisorlaunchtype 2>$null
            if ($LASTEXITCODE -notin @(0, 1)) { throw 'Не удалось удалить временный hypervisorlaunchtype.' }
        }

        $rollbackOutput = & bcdedit.exe /enum '{current}' 2>&1
        if ($LASTEXITCODE -ne 0) { throw 'Не удалось проверить восстановленный BCD.' }
        $rollbackMatch = [regex]::Match(($rollbackOutput -join [Environment]::NewLine), '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
        if ($bcdHadExplicitValue) {
            if (-not $rollbackMatch.Success -or $rollbackMatch.Groups[1].Value -ne [string]$bcdPreviousValue) {
                throw 'Исходное значение hypervisorlaunchtype не подтверждено.'
            }
        }
        elseif ($rollbackMatch.Success) {
            throw 'Временный hypervisorlaunchtype остался в BCD.'
        }
        Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
    }
    catch {
        throw ('Отключение запуска гипервизора не выполнено: ' + $applyError +
            '. Ошибка восстановления BCD: ' + $_.Exception.Message + '. Резервная копия сохранена.')
    }
    throw ('Отключение запуска гипервизора отменено; исходный BCD восстановлен. Причина: ' + $applyError)
}
";
        await RunElevatedPowerShellAsync(script);
        if (!File.Exists(HyperVForceDisableBackupPath))
            throw new InvalidOperationException("Резервная копия BCD не найдена после изменения.");
    }

    public async Task RestoreHyperVStartupAsync()
    {
        if (!File.Exists(HyperVForceDisableBackupPath))
        {
            await RunElevatedPowerShellAsync(@"
$output = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD перед восстановлением: ' + ($output -join ' ')) }
if ($output | Where-Object { $_ -match '^\s*hypervisorlaunchtype\s+' }) {
    & bcdedit.exe /deletevalue '{current}' hypervisorlaunchtype
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось восстановить стандартное значение hypervisorlaunchtype.' }
}
$verify = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD после восстановления: ' + ($verify -join ' ')) }
if ($verify | Where-Object { $_ -match '^\s*hypervisorlaunchtype\s+' }) {
    throw 'Параметр hypervisorlaunchtype всё ещё присутствует в BCD.'
}
");
            return;
        }

        var backupPath = HyperVForceDisableBackupPath.Replace("'", "''");
        var script = "$backupPath = '" + backupPath + @"'
$document = Get-Content -LiteralPath $backupPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop

# Backward compatibility: older Assistant versions also changed the optional feature.
if ($document.PSObject.Properties.Name -contains 'FeatureState') {
    $currentFeature = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
    if ($currentFeature -in @('EnablePending', 'DisablePending')) {
        throw 'Сначала перезагрузите Windows, чтобы завершить прежнее изменение компонента Hyper-V.'
    }
    switch ([string]$document.FeatureState) {
        'Enabled' {
            if ($currentFeature -ne 'Enabled') {
                Enable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -All -NoRestart -ErrorAction Stop | Out-Null
            }
        }
        'Disabled' {
            if ($currentFeature -eq 'DisabledWithPayloadRemoved') {
                throw 'Hyper-V payload был удалён после создания резервной копии; для точного восстановления нужен исходный источник компонентов Windows.'
            }
            if ($currentFeature -ne 'Disabled') {
                Disable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -NoRestart -ErrorAction Stop | Out-Null
            }
        }
        'DisabledWithPayloadRemoved' {
            if ($currentFeature -ne 'DisabledWithPayloadRemoved') {
                Disable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -Remove -NoRestart -ErrorAction Stop | Out-Null
            }
        }
        default { throw ('Неизвестное сохранённое состояние Hyper-V: ' + $document.FeatureState) }
    }
    $featureAfter = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
    if ($featureAfter -in @('EnablePending', 'DisablePending')) { exit 3010 }
    if ($featureAfter -ne [string]$document.FeatureState) {
        throw ('Не восстановлено прежнее состояние компонента Hyper-V: ' + $featureAfter)
    }
}

$bcdOutput = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD перед восстановлением: ' + ($bcdOutput -join ' ')) }
$bcdText = $bcdOutput -join [Environment]::NewLine
$bcdMatch = [regex]::Match($bcdText, '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
if ($document.BcdHadExplicitValue) {
    & bcdedit.exe /set '{current}' hypervisorlaunchtype ([string]$document.BcdPreviousValue)
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось восстановить прежнее значение hypervisorlaunchtype.' }
}
elseif ($bcdMatch.Success) {
    & bcdedit.exe /deletevalue '{current}' hypervisorlaunchtype
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось удалить hypervisorlaunchtype.' }
}
$verifyOutput = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD после восстановления: ' + ($verifyOutput -join ' ')) }
$verifyMatch = [regex]::Match(($verifyOutput -join [Environment]::NewLine), '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
if ($document.BcdHadExplicitValue) {
    if (-not $verifyMatch.Success -or $verifyMatch.Groups[1].Value -ne [string]$document.BcdPreviousValue) {
        throw 'Исходное значение hypervisorlaunchtype не подтверждено.'
    }
}
elseif ($verifyMatch.Success) {
    throw 'Параметр hypervisorlaunchtype остался в BCD после восстановления.'
}
Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
";
        await RunElevatedPowerShellAsync(script);
        if (File.Exists(HyperVForceDisableBackupPath))
            throw new InvalidOperationException("Резервная копия BCD не удалена после восстановления.");
    }

    public Task CleanupWinSxsAsync() => RunElevatedPowerShellAsync(
        "dism.exe /Online /Cleanup-Image /StartComponentCleanup");

    public Task CleanupWinSxsResetBaseAsync() => RunElevatedPowerShellAsync(
        "dism.exe /Online /Cleanup-Image /StartComponentCleanup /ResetBase");

    private static string PagingFileBackupPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "paging-file-backup.json");

    public bool HasPagingFileBackup => File.Exists(PagingFileBackupPath);

    public async Task<string> ReadPagingFileStateAsync()
    {
        var output = await RunPowerShellAsync(@"
$computer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
$settings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
if ($computer.AutomaticManagedPagefile) { 'AUTOMATIC' }
elseif ($settings.Count -eq 0) { 'DISABLED' }
else { 'CUSTOM' }
");
        return output.Trim();
    }

    public Task DisablePagingFileAsync()
    {
        var backupPath = PagingFileBackupPath.Replace("'", "''");
        var script = @"
$backupPath = '" + backupPath + @"'
$directory = Split-Path -Parent $backupPath
New-Item -ItemType Directory -Path $directory -Force -ErrorAction Stop | Out-Null
if (Test-Path -LiteralPath $backupPath -ErrorAction Stop) {
    throw 'Резервная копия уже существует. Сначала восстановите исходную конфигурацию.'
}
$computer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
$settings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
$backup = [pscustomobject]@{
    AutomaticManagedPagefile = [bool]$computer.AutomaticManagedPagefile
    Settings = @($settings | ForEach-Object {
        [pscustomobject]@{ Name = [string]$_.Name; InitialSize = [uint32]$_.InitialSize; MaximumSize = [uint32]$_.MaximumSize }
    })
}
$backup | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $backupPath -Encoding UTF8 -ErrorAction Stop
try {
    Set-CimInstance -InputObject $computer -Property @{ AutomaticManagedPagefile = $false } -ErrorAction Stop | Out-Null
    $currentSettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
    foreach ($setting in $currentSettings) { Remove-CimInstance -InputObject $setting -ErrorAction Stop }
    $verifyComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
    $verifySettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
    if ($verifyComputer.AutomaticManagedPagefile -or $verifySettings.Count -ne 0) {
        throw 'Windows не подтвердила отключение файла подкачки.'
    }
}
catch {
    $applyError = $_.Exception.Message
    try {
        $restoreComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
        $existing = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
        foreach ($item in $existing) { Remove-CimInstance -InputObject $item -ErrorAction Stop }
        if ([bool]$backup.AutomaticManagedPagefile) {
            Set-CimInstance -InputObject $restoreComputer -Property @{ AutomaticManagedPagefile = $true } -ErrorAction Stop | Out-Null
        }
        else {
            Set-CimInstance -InputObject $restoreComputer -Property @{ AutomaticManagedPagefile = $false } -ErrorAction Stop | Out-Null
            foreach ($item in @($backup.Settings)) {
                New-CimInstance -ClassName Win32_PageFileSetting -Namespace root/cimv2 -Property @{
                    Name = [string]$item.Name; InitialSize = [uint32]$item.InitialSize; MaximumSize = [uint32]$item.MaximumSize
                } -ErrorAction Stop | Out-Null
            }
        }
        $restoredComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
        $restoredSettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
        if ([bool]$restoredComputer.AutomaticManagedPagefile -ne [bool]$backup.AutomaticManagedPagefile -or $restoredSettings.Count -ne @($backup.Settings).Count) {
            throw 'Проверка отката не совпала с резервной копией.'
        }
        Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
    }
    catch {
        throw ($applyError + ' Автоматический откат не завершился: ' + $_.Exception.Message + '. Резервная копия сохранена: ' + $backupPath)
    }
    throw ('Отключение отменено; исходная конфигурация восстановлена. Причина: ' + $applyError)
}
exit 3010
";
        return RunElevatedPowerShellAsync(script);
    }

    public Task RestorePagingFileAsync()
    {
        var backupPath = PagingFileBackupPath.Replace("'", "''");
        var script = @"
$backupPath = '" + backupPath + @"'
if (-not (Test-Path -LiteralPath $backupPath -ErrorAction Stop)) {
    throw 'Резервная копия файла подкачки не найдена. Нечего восстанавливать.'
}
$backup = Get-Content -LiteralPath $backupPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
$computer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
$currentSettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
$currentSnapshot = [pscustomobject]@{
    AutomaticManagedPagefile = [bool]$computer.AutomaticManagedPagefile
    Settings = @($currentSettings | ForEach-Object {
        [pscustomobject]@{ Name = [string]$_.Name; InitialSize = [uint32]$_.InitialSize; MaximumSize = [uint32]$_.MaximumSize }
    })
}
try {
    foreach ($item in $currentSettings) { Remove-CimInstance -InputObject $item -ErrorAction Stop }
    if ([bool]$backup.AutomaticManagedPagefile) {
        Set-CimInstance -InputObject $computer -Property @{ AutomaticManagedPagefile = $true } -ErrorAction Stop | Out-Null
    }
    else {
        Set-CimInstance -InputObject $computer -Property @{ AutomaticManagedPagefile = $false } -ErrorAction Stop | Out-Null
        foreach ($item in @($backup.Settings)) {
            New-CimInstance -ClassName Win32_PageFileSetting -Namespace root/cimv2 -Property @{
                Name = [string]$item.Name; InitialSize = [uint32]$item.InitialSize; MaximumSize = [uint32]$item.MaximumSize
            } -ErrorAction Stop | Out-Null
        }
    }
    $verifyComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
    $verifySettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
    if ([bool]$verifyComputer.AutomaticManagedPagefile -ne [bool]$backup.AutomaticManagedPagefile) {
        throw 'Windows не подтвердила исходный режим управления файлом подкачки.'
    }
    if ($verifySettings.Count -ne @($backup.Settings).Count) {
        throw 'Количество восстановленных файлов подкачки не совпадает с резервной копией.'
    }
    foreach ($expected in @($backup.Settings)) {
        $actual = @($verifySettings | Where-Object { $_.Name -eq $expected.Name })
        if ($actual.Count -ne 1 -or $actual[0].InitialSize -ne $expected.InitialSize -or $actual[0].MaximumSize -ne $expected.MaximumSize) {
            throw ('Не удалось подтвердить восстановление файла подкачки: ' + $expected.Name)
        }
    }
    Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
}
catch {
    $restoreError = $_.Exception.Message
    try {
        $rollbackComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
        $rollbackSettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
        foreach ($item in $rollbackSettings) { Remove-CimInstance -InputObject $item -ErrorAction Stop }
        if ([bool]$currentSnapshot.AutomaticManagedPagefile) {
            Set-CimInstance -InputObject $rollbackComputer -Property @{ AutomaticManagedPagefile = $true } -ErrorAction Stop | Out-Null
        }
        else {
            Set-CimInstance -InputObject $rollbackComputer -Property @{ AutomaticManagedPagefile = $false } -ErrorAction Stop | Out-Null
            foreach ($item in @($currentSnapshot.Settings)) {
                New-CimInstance -ClassName Win32_PageFileSetting -Namespace root/cimv2 -Property @{
                    Name = [string]$item.Name; InitialSize = [uint32]$item.InitialSize; MaximumSize = [uint32]$item.MaximumSize
                } -ErrorAction Stop | Out-Null
            }
        }
        $rollbackVerify = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
        $rollbackVerifySettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
        if ([bool]$rollbackVerify.AutomaticManagedPagefile -ne [bool]$currentSnapshot.AutomaticManagedPagefile -or $rollbackVerifySettings.Count -ne @($currentSnapshot.Settings).Count) {
            throw 'Проверка отката не совпала с исходным состоянием.'
        }
    }
    catch {
        throw ($restoreError + ' Откат не завершился: ' + $_.Exception.Message + '. Резервная копия сохранена: ' + $backupPath)
    }
    throw ('Восстановление отменено; предыдущее состояние сохранено. Причина: ' + $restoreError)
}
exit 3010
";
        return RunElevatedPowerShellAsync(script);
    }

    public async Task<bool> ReadBootLogEnabledAsync()
    {
        var output = await RunElevatedPowerShellWithOutputAsync(@"
$result = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($result -join ' ')) }
$result
");
        var match = Regex.Match(output, @"(?im)^\s*bootlog\s+(Yes|No)\s*$");
        if (!match.Success)
            throw new InvalidOperationException("BCDEdit не вернул явное значение bootlog. Состояние нельзя достоверно определить.");
        return string.Equals(match.Groups[1].Value, "Yes", StringComparison.OrdinalIgnoreCase);
    }

    public Task SetBootLogEnabledAsync(bool enabled)
    {
        var desired = enabled ? "Yes" : "No";
        var script = "$desired = '" + desired + "';" + Environment.NewLine + @"
$current = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($current -join ' ')) }
$currentText = $current -join [Environment]::NewLine
$match = [regex]::Match($currentText, '(?im)^\s*bootlog\s+(\S+)')
$hadValue = $match.Success
$previous = if ($hadValue) { $match.Groups[1].Value } else { $null }
try {
    & bcdedit.exe /set '{current}' bootlog $desired
    if ($LASTEXITCODE -ne 0) { throw 'BCDEdit не применил bootlog.' }
    $verify = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось повторно прочитать BCD.' }
    $verifyMatch = [regex]::Match(($verify -join [Environment]::NewLine), '(?im)^\s*bootlog\s+(\S+)')
    if (-not $verifyMatch.Success -or $verifyMatch.Groups[1].Value -ne $desired) {
        throw 'Новое значение bootlog не подтверждено.'
    }
}
catch {
    $applyError = $_.Exception.Message
    if ($hadValue) {
        & bcdedit.exe /set '{current}' bootlog $previous
        if ($LASTEXITCODE -ne 0) { throw ($applyError + ' Откат прежнего bootlog завершился ошибкой.') }
    }
    else {
        & bcdedit.exe /deletevalue '{current}' bootlog
        if ($LASTEXITCODE -notin @(0, 1)) { throw ($applyError + ' Не удалось удалить bootlog при откате.') }
    }
    $restored = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw ($applyError + ' Не удалось проверить откат BCD.') }
    $restoredMatch = [regex]::Match(($restored -join [Environment]::NewLine), '(?im)^\s*bootlog\s+(\S+)')
    if ($hadValue -and (-not $restoredMatch.Success -or $restoredMatch.Groups[1].Value -ne $previous)) {
        throw ($applyError + ' Прежнее значение bootlog не восстановлено.')
    }
    if (-not $hadValue -and $restoredMatch.Success) {
        throw ($applyError + ' Параметр bootlog остался после отката.')
    }
    throw ('Изменение отменено; исходное значение восстановлено. Причина: ' + $applyError)
}
";
        return RunElevatedPowerShellAsync(script);
    }
    private static void ValidateDomainName(string domain)
    {
        if (string.IsNullOrWhiteSpace(domain) || domain.Length > 253 ||
            !Regex.IsMatch(domain, @"^(?=.{1,253}$)(?:[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?)(?:\.(?:[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?))*$"))
            throw new ArgumentException("Введите корректное доменное имя без протокола и пути.", nameof(domain));
    }

    public Task BlockDomainAsync(string domain)
    {
        ValidateDomainName(domain);
        domain = domain.ToLowerInvariant();
        var begin = "# Assistant BEGIN " + domain;
        var end = "# Assistant END " + domain;
        var script = @"
$path = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
$lines = [System.Collections.Generic.List[string]]::new()
[IO.File]::ReadAllLines($path) | ForEach-Object { $lines.Add($_) }
$begin = '" + begin + @"'
$end = '" + end + @"'
if ($lines.Contains($begin) -or $lines.Contains($end)) { throw 'Этот домен уже имеет блокировку Assistant.' }
$lines.Add($begin)
$lines.Add('0.0.0.0 " + domain + @"')
$lines.Add(':: " + domain + @"')
$lines.Add($end)
[IO.File]::WriteAllLines($path, $lines, [Text.UTF8Encoding]::new($false))
$verify = [IO.File]::ReadAllLines($path)
if ($verify -notcontains $begin -or $verify -notcontains $end -or
    $verify -notcontains '0.0.0.0 " + domain + @"' -or $verify -notcontains ':: " + domain + @"') {
    throw 'Блокировка домена не прошла проверку hosts-файла.'
}
";
        return RunElevatedPowerShellAsync(script);
    }

    public Task UnblockDomainAsync(string domain)
    {
        ValidateDomainName(domain);
        domain = domain.ToLowerInvariant();
        var begin = "# Assistant BEGIN " + domain;
        var end = "# Assistant END " + domain;
        var script = @"
$path = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
$lines = [System.Collections.Generic.List[string]]::new()
[IO.File]::ReadAllLines($path) | ForEach-Object { $lines.Add($_) }
$start = $lines.IndexOf('" + begin + @"')
$finish = $lines.IndexOf('" + end + @"')
if ($start -lt 0 -or $finish -le $start) { throw 'Управляемая Assistant блокировка этого домена не найдена.' }
if ($lines.LastIndexOf('" + begin + @"') -ne $start -or $lines.LastIndexOf('" + end + @"') -ne $finish) {
    throw 'Найдены неоднозначные маркеры. Файл hosts не изменён.'
}
$lines.RemoveRange($start, $finish - $start + 1)
[IO.File]::WriteAllLines($path, $lines, [Text.UTF8Encoding]::new($false))
$verify = [IO.File]::ReadAllLines($path)
if ($verify -contains '" + begin + @"' -or $verify -contains '" + end + @"') {
    throw 'Удаление блокировки не прошло проверку hosts-файла.'
}
";
        return RunElevatedPowerShellAsync(script);
    }


    private const string DisallowRunPolicyPath = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";
    private const string DisallowRunSubKeyName = "DisallowRun";
    private const string AssistantDisallowRunMarker = "AssistantDisallowRunCreated";
    private const string AssistantDisallowRunPrefix = "Assistant_";

    private static readonly HashSet<string> ProtectedBlockedProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "assistant.exe", "explorer.exe", "system", "system idle process", "idle", "dwm.exe",
        "csrss.exe", "wininit.exe", "services.exe", "lsass.exe", "winlogon.exe", "smss.exe",
        "svchost.exe", "taskmgr.exe", "cmd.exe", "powershell.exe", "pwsh.exe", "regedit.exe",
        "mmc.exe", "conhost.exe", "userinit.exe", "logonui.exe", "sihost.exe",
        "startmenuexperiencehost.exe", "shellexperiencehost.exe", "runtimebroker.exe",
        "searchhost.exe", "applicationframehost.exe", "fontdrvhost.exe", "spoolsv.exe"
    };

    public Task<IReadOnlyList<string>> ReadAssistantBlockedProcessesAsync() => Task.Run<IReadOnlyList<string>>(() =>
    {
        using var parent = Registry.CurrentUser.OpenSubKey(DisallowRunPolicyPath, writable: false);
        using var rules = parent?.OpenSubKey(DisallowRunSubKeyName, writable: false);
        if (rules is null)
            return Array.Empty<string>();

        var result = new List<string>();
        foreach (var valueName in rules.GetValueNames().Where(name => name.StartsWith(AssistantDisallowRunPrefix, StringComparison.OrdinalIgnoreCase)))
        {
            if (rules.GetValueKind(valueName) != RegistryValueKind.String ||
                rules.GetValue(valueName) is not string processName ||
                !Regex.IsMatch(processName, @"^[A-Za-z0-9][A-Za-z0-9._-]{0,126}\.exe$", RegexOptions.IgnoreCase))
                throw new InvalidOperationException("Одна из записей блокировки Assistant имеет неизвестный формат.");
            result.Add(processName.ToLowerInvariant());
        }

        return result.OrderBy(name => name, StringComparer.Ordinal).ToArray();
    });

    public async Task SetAssistantBlockedProcessesAsync(string input)
    {
        var requested = Regex.Split(input ?? string.Empty, @"[,;\s]+")
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim().ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();

        foreach (var processName in requested)
        {
            if (!Regex.IsMatch(processName, @"^[a-z0-9][a-z0-9._-]{0,126}\.exe$", RegexOptions.IgnoreCase))
                throw new ArgumentException("Указывайте только имена файлов вида application.exe без пути.", nameof(input));
            if (ProtectedBlockedProcessNames.Contains(processName))
                throw new ArgumentException("Запрещено блокировать системный процесс или компонент Assistant: " + processName, nameof(input));
        }

        await Task.Run(() =>
        {
            using var parent = Registry.CurrentUser.CreateSubKey(DisallowRunPolicyPath, writable: true)
                ?? throw new InvalidOperationException("Не удалось открыть пользовательскую политику Проводника.");
            var policyValue = parent.GetValue(DisallowRunSubKeyName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            var markerValue = parent.GetValue(AssistantDisallowRunMarker, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            var createdPolicy = markerValue is int marker && marker == 1;

            if (requested.Length > 0)
            {
                if (policyValue is null)
                {
                    parent.SetValue(DisallowRunSubKeyName, 1, RegistryValueKind.DWord);
                    parent.SetValue(AssistantDisallowRunMarker, 1, RegistryValueKind.DWord);
                    createdPolicy = true;
                }
                else if (parent.GetValueKind(DisallowRunSubKeyName) != RegistryValueKind.DWord ||
                         policyValue is not int enabled || enabled != 1)
                {
                    throw new InvalidOperationException("В Windows уже задана другая политика DisallowRun. Assistant не будет перезаписывать её.");
                }
            }

            using var rules = parent.CreateSubKey(DisallowRunSubKeyName, writable: true);
            if (rules is null)
                throw new InvalidOperationException("Не удалось открыть список DisallowRun.");

            var previous = rules.GetValueNames()
                .Where(name => name.StartsWith(AssistantDisallowRunPrefix, StringComparison.OrdinalIgnoreCase))
                .ToDictionary(name => name, name => Convert.ToString(rules.GetValue(name)) ?? string.Empty, StringComparer.OrdinalIgnoreCase);

            try
            {
                foreach (var name in previous.Keys)
                    rules.DeleteValue(name, throwOnMissingValue: false);

                for (var index = 0; index < requested.Length; index++)
                    rules.SetValue(AssistantDisallowRunPrefix + (index + 1).ToString("D3"), requested[index], RegistryValueKind.String);
            }
            catch
            {
                foreach (var name in rules.GetValueNames()
                    .Where(name => name.StartsWith(AssistantDisallowRunPrefix, StringComparison.OrdinalIgnoreCase)).ToArray())
                    rules.DeleteValue(name, throwOnMissingValue: false);
                foreach (var entry in previous)
                    rules.SetValue(entry.Key, entry.Value, RegistryValueKind.String);
                throw;
            }

            if (requested.Length == 0)
            {
                var remaining = rules.GetValueNames().Length;
                if (remaining == 0 && createdPolicy)
                {
                    parent.DeleteValue(DisallowRunSubKeyName, throwOnMissingValue: false);
                    parent.DeleteValue(AssistantDisallowRunMarker, throwOnMissingValue: false);
                }
            }
        });

        var actual = await ReadAssistantBlockedProcessesAsync();
        if (!actual.OrderBy(value => value, StringComparer.Ordinal).SequenceEqual(requested, StringComparer.Ordinal))
            throw new InvalidOperationException("Список блокировки не совпадает с фактическими записями реестра.");
    }

    public Task<IReadOnlyList<TaskManagerProcessSnapshot>> ReadTaskManagerProcessesAsync()
    {
        return Task.Run<IReadOnlyList<TaskManagerProcessSnapshot>>(() =>
        {
            var result = new List<TaskManagerProcessSnapshot>();

            foreach (var process in Process.GetProcesses())
            {
                try
                {
                    var processId = process.Id;
                    var name = process.ProcessName;
                    long memoryBytes = 0;
                    TimeSpan? cpuTime = null;
                    bool? isResponding = null;
                    var sessionId = -1;

                    try { memoryBytes = process.WorkingSet64; }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }

                    try { cpuTime = process.TotalProcessorTime; }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }

                    try { sessionId = process.SessionId; }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }

                    try
                    {
                        isResponding = process.MainWindowHandle == IntPtr.Zero || process.Responding;
                    }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }

                    var canTerminate = processId > 4 &&
                        processId != Environment.ProcessId &&
                        !TaskManagerProtectedProcessNames.Contains(name);

                    result.Add(new TaskManagerProcessSnapshot(
                        processId, name, memoryBytes, cpuTime, canTerminate, isResponding,
                        sessionId == 0 || TaskManagerHiddenByDefaultProcessNames.Contains(name)));
                }
                catch (InvalidOperationException)
                {
                    // A process can exit while the snapshot is being collected.
                }
                catch (Win32Exception)
                {
                    // Some protected processes intentionally deny inspection.
                }
                finally
                {
                    process.Dispose();
                }
            }

            return result
                .OrderByDescending(process => process.MemoryBytes)
                .ThenBy(process => process.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        });
    }

    public async Task TerminateTaskManagerProcessAsync(int processId, string expectedProcessName)
    {
        if (processId <= 4 || processId == Environment.ProcessId)
            throw new InvalidOperationException("Завершение системного процесса или самого Assistant запрещено.");
        if (string.IsNullOrWhiteSpace(expectedProcessName))
            throw new ArgumentException("Не задано ожидаемое имя процесса.", nameof(expectedProcessName));

        using var process = Process.GetProcessById(processId);
        if (process.HasExited)
            return;

        var currentProcessName = process.ProcessName;
        if (!string.Equals(currentProcessName, expectedProcessName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Процесс с выбранным PID уже изменился. Обновите список и повторите действие.");

        if (TaskManagerProtectedProcessNames.Contains(currentProcessName))
            throw new InvalidOperationException("Этот системный или оболочечный процесс защищён от завершения.");

        process.Kill(entireProcessTree: false);
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));

        if (!process.HasExited)
            throw new InvalidOperationException("Windows не подтвердила завершение процесса.");
    }

    public Task RemoveUwpAppAsync(string packageName)
    {
        if (!Regex.IsMatch(packageName, "^[A-Za-z0-9._-]+$"))
            throw new ArgumentException("Некорректное имя UWP-пакета.", nameof(packageName));

        var script = $@"
$packages = @(Get-AppxPackage -Name '{packageName}' -ErrorAction Stop |
    Where-Object {{ $_.Name -eq '{packageName}' }})
if ($packages.Count -eq 0) {{
    throw 'Установленный пакет не найден для текущего пользователя.'
}}
foreach ($package in $packages) {{
    Remove-AppxPackage -Package $package.PackageFullName -ErrorAction Stop
}}
$remaining = @(Get-AppxPackage -Name '{packageName}' -ErrorAction Stop |
    Where-Object {{ $_.Name -eq '{packageName}' }})
if ($remaining.Count -gt 0) {{
    throw ('Пакет не удалён для текущего пользователя. Осталось экземпляров: ' + $remaining.Count)
}}";
        // Run in the interactive user's context: an elevated UAC credential prompt can switch HKCU
        // and the AppX package registration to a different administrator account.
        return RunPowerShellAsync(script);
    }

    public Task<bool> IsOneDriveClientInstalledAsync() => Task.Run(() =>
    {
        var localRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "OneDrive");
        var paths = new[]
        {
            Path.Combine(localRoot, "OneDrive.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft OneDrive", "OneDrive.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft OneDrive", "OneDrive.exe")
        };
        if (paths.Any(File.Exists))
            return true;
        try
        {
            return Directory.Exists(localRoot) &&
                Directory.EnumerateFiles(localRoot, "OneDrive.exe", SearchOption.AllDirectories).Any();
        }
        catch
        {
            return false;
        }
    });

    public async Task UninstallOneDriveAsync()
    {
        await RunElevatedPowerShellAsync(@"
$setupCandidates = @(
    (Join-Path $env:SystemRoot 'SysWOW64\OneDriveSetup.exe'),
    (Join-Path $env:SystemRoot 'System32\OneDriveSetup.exe'),
    (Join-Path $env:LocalAppData 'Microsoft\OneDrive\Update\OneDriveSetup.exe')
)
$setup = $setupCandidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $setup) {
    throw 'Не найден OneDriveSetup.exe. Клиент OneDrive не удалён.'
}
Stop-Process -Name OneDrive -Force -ErrorAction SilentlyContinue
$process = Start-Process -FilePath $setup -ArgumentList '/uninstall' -Wait -PassThru -ErrorAction Stop
if ($process.ExitCode -ne 0) {
    throw ('Удаление OneDrive завершилось с кодом ' + $process.ExitCode)
}
Start-Sleep -Seconds 2
if (Get-Process -Name OneDrive -ErrorAction SilentlyContinue) {
    throw 'Процесс OneDrive всё ещё работает после удаления.'
}
");
        if (await IsOneDriveClientInstalledAsync())
            throw new InvalidOperationException("OneDriveSetup завершился, но исполняемый файл OneDrive.exe остался. Папка синхронизации не удалялась.");
    }


    public Task ScheduleShutdownAsync(int seconds, bool restart)
    {
        if (seconds < 60 || seconds > 7 * 24 * 60 * 60)
            throw new ArgumentOutOfRangeException(nameof(seconds), "Таймер должен быть в диапазоне от 1 минуты до 7 дней.");

        return RunShutdownCommandAsync(false, restart ? "/r" : "/s", "/t", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "/c", "Запланированное действие Assistant");
    }

    public Task CancelScheduledShutdownAsync() => RunShutdownCommandAsync(true, "/a");

    private static async Task RunShutdownCommandAsync(bool ignoreNoPendingShutdown, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "shutdown.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Не удалось запустить системную команду shutdown.exe.");

        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await outputTask;
        var error = await errorTask;

        if (process.ExitCode == 1116 && ignoreNoPendingShutdown)
            return;

        if (process.ExitCode != 0)
        {
            var details = string.Join(" ", new[] { error, output }.Where(value => !string.IsNullOrWhiteSpace(value))).Trim();
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(details)
                ? $"Команда Windows завершилась с кодом {process.ExitCode}."
                : details);
        }
    }

    private static async Task<string> RunPowerShellAsync(string script)
    {
        script = "$ErrorActionPreference = 'Stop'; " + script;
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Не удалось запустить PowerShell.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await outputTask;
        var error = await errorTask;

        if (process.ExitCode != 0)
        {
            var cleanError = error;
            var clixmlError = Regex.Match(
                cleanError,
                @"<S S=""Error"">(?<message>.*?)</S>",
                RegexOptions.IgnoreCase | RegexOptions.Singleline);

            if (clixmlError.Success)
            {
                cleanError = System.Net.WebUtility.HtmlDecode(clixmlError.Groups["message"].Value);
            }
            else
            {
                var clixmlStart = cleanError.IndexOf("#< CLIXML", StringComparison.OrdinalIgnoreCase);
                if (clixmlStart >= 0)
                    cleanError = cleanError[..clixmlStart];

                cleanError = cleanError.Trim();
            }

            var firstLine = cleanError.Split(new[] { "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(line => !string.IsNullOrWhiteSpace(line));
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(firstLine)
                ? "Команда PowerShell не выполнена. Проверьте права администратора и доступность компонента Windows."
                : firstLine.Trim());
        }

        return output;
    }

    private static async Task RunElevatedPowerShellAsync(string script)
    {
        script = "$ErrorActionPreference = 'Stop'; " + script +
            "; if ($LASTEXITCODE -ne $null -and $LASTEXITCODE -ne 0) { exit $LASTEXITCODE }";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden
        };

        try
        {
            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Не удалось запустить процесс с правами администратора.");
            await process.WaitForExitAsync();
            if (process.ExitCode is 3010 or 1641)
                throw new WindowsRestartRequiredException(process.ExitCode);
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Операция завершилась с кодом {process.ExitCode}.");
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            throw new OperationCanceledException("Запрос прав администратора был отменён.");
        }
    }
    private static async Task<string> RunElevatedPowerShellWithOutputAsync(string script)
    {
        var outputPath = Path.Combine(Path.GetTempPath(), $"assistant-bcd-{Guid.NewGuid():N}.txt");
        var escapedOutputPath = outputPath.Replace("'", "''");
        script = "$ErrorActionPreference = 'Stop'; $captured = & { " + script +
            " }; $captured | Out-File -LiteralPath '" + escapedOutputPath + "' -Encoding Unicode -Force";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden
        };

        try
        {
            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Не удалось запустить процесс с правами администратора.");
            await process.WaitForExitAsync();
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Операция завершилась с кодом {process.ExitCode}.");
            if (!File.Exists(outputPath))
                throw new InvalidOperationException("Не удалось получить подтверждение от BCDEdit.");

            return await File.ReadAllTextAsync(outputPath, Encoding.Unicode);
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            throw new OperationCanceledException("Запрос прав администратора был отменён.");
        }
        finally
        {
            try
            {
                if (File.Exists(outputPath))
                    File.Delete(outputPath);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public Task UninstallMicrosoftEdgeAsync()
    {
        var script = @"
$programFilesX86 = [Environment]::GetEnvironmentVariable('ProgramFiles(x86)')
$roots = @()
if ($programFilesX86) { $roots += Join-Path $programFilesX86 'Microsoft\Edge\Application' }
if ($env:ProgramFiles) { $roots += Join-Path $env:ProgramFiles 'Microsoft\Edge\Application' }
if ($env:LOCALAPPDATA) { $roots += Join-Path $env:LOCALAPPDATA 'Microsoft\Edge\Application' }
$roots = @($roots | Where-Object { Test-Path -LiteralPath $_ -ErrorAction Stop } | Select-Object -Unique)
$installations = @()
foreach ($root in $roots) {
    $versions = @(Get-ChildItem -LiteralPath $root -Directory -ErrorAction Stop |
        Sort-Object { try { [version]$_.Name } catch { [version]'0.0' } } -Descending)
    foreach ($version in $versions) {
        $setup = Join-Path $version.FullName 'Installer\setup.exe'
        if (Test-Path -LiteralPath $setup -ErrorAction Stop) {
            $systemLevel = $root -like (Join-Path $env:ProgramFiles '*') -or
                ($programFilesX86 -and $root -like (Join-Path $programFilesX86 '*'))
            $installations += [pscustomobject]@{ Root = $root; Setup = $setup; SystemLevel = [bool]$systemLevel }
            break
        }
    }
}
if ($installations.Count -eq 0) { throw 'Не найден штатный установщик Microsoft Edge. Удаление невозможно.' }
foreach ($install in $installations) {
    $arguments = @('--uninstall', '--msedge', '--force-uninstall', '--verbose-logging')
    if ($install.SystemLevel) { $arguments += '--system-level' } else { $arguments += '--user-level' }
    $process = Start-Process -FilePath $install.Setup -ArgumentList $arguments -Wait -PassThru -WindowStyle Hidden
    if ($process.ExitCode -ne 0) { throw ('Деинсталлятор Edge завершился с кодом ' + $process.ExitCode) }
}
Start-Sleep -Seconds 2
$remaining = @()
foreach ($root in $roots) {
    $versionDirectories = @(Get-ChildItem -LiteralPath $root -Directory -ErrorAction Stop)
    foreach ($versionDirectory in $versionDirectories) {
        $browser = Join-Path $versionDirectory.FullName 'msedge.exe'
        if (Test-Path -LiteralPath $browser -ErrorAction Stop) { $remaining += $browser }
    }
}
if ($remaining.Count -gt 0) { throw ('Браузер Edge всё ещё присутствует: ' + ($remaining -join '; ') + '. Возможно, удаление запрещено версией Windows или политикой организации.') }
";
        return RunElevatedPowerShellAsync(script);
    }

    public Task SetLegacyBootMenuAsync(bool enabled)
    {
        var desired = enabled ? "Legacy" : "Standard";
        var script = "$desired = '" + desired + "';\n" + @"
$current = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($current -join ' ')) }
$currentText = $current -join [Environment]::NewLine
$match = [regex]::Match($currentText, '(?im)^\s*bootmenupolicy\s+(\S+)')
$hadValue = $match.Success
$previous = if ($hadValue) { $match.Groups[1].Value } else { $null }
try {
    & bcdedit.exe /set '{current}' bootmenupolicy $desired
    if ($LASTEXITCODE -ne 0) { throw 'BCDEdit не применил bootmenupolicy.' }
    $verify = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD: ' + ($verify -join ' ')) }
    $verifyText = $verify -join [Environment]::NewLine
    if ($verifyText -notmatch ('(?im)^\s*bootmenupolicy\s+' + [regex]::Escape($desired) + '\s*$')) {
        throw 'Новое значение bootmenupolicy не подтверждено.'
    }
}
catch {
    $applyError = $_.Exception.Message
    if ($hadValue) {
        & bcdedit.exe /set '{current}' bootmenupolicy $previous
        if ($LASTEXITCODE -ne 0) { throw ($applyError + ' Откат прежнего bootmenupolicy также завершился ошибкой.') }
    } else {
        & bcdedit.exe /deletevalue '{current}' bootmenupolicy
        if ($LASTEXITCODE -notin @(0, 1)) { throw ($applyError + ' Не удалось удалить параметр при откате.') }
    }
    $restored = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw ($applyError + ' Не удалось проверить откат BCD.') }
    $restoredText = $restored -join [Environment]::NewLine
    $restoredMatch = [regex]::Match($restoredText, '(?im)^\s*bootmenupolicy\s+(\S+)')
    if ($hadValue -and (-not $restoredMatch.Success -or $restoredMatch.Groups[1].Value -ne $previous)) {
        throw ($applyError + ' Прежнее значение BCD не восстановлено.')
    }
    if (-not $hadValue -and $restoredMatch.Success) {
        throw ($applyError + ' Параметр BCD остался после отката.')
    }
    throw ('Операция отменена; прежнее состояние BCD восстановлено. Причина: ' + $applyError)
}
";
        return RunElevatedPowerShellAsync(script);
    }


}) } | Select-Object -First 1
                    if ($line) {
                        $result = & bcdedit.exe /deletevalue $target.Id $element 2>&1
                        if ($LASTEXITCODE -ne 0) { throw ($result -join ' ') }
                    }
                }
            }
            catch {
                $rollbackErrors += ($target.Id + ' ' + $element + ': ' + $_.Exception.Message)
            }
        }
    }

    foreach ($target in $targets) {
        $output = & bcdedit.exe /enum $target.Id 2>&1
        if ($LASTEXITCODE -ne 0) {
            $rollbackErrors += ('Не удалось проверить откат BCD ' + $target.Id)
            continue
        }
        foreach ($element in $target.Elements) {
            $key = $target.Id + '|' + $element
            $line = $output | Where-Object { $_ -match ('^\s*' + [regex]::Escape($element) + '\s+(.+?)\s*
    {
        const string script = """
$globalOutput = & bcdedit.exe /enum {globalsettings} 2>&1
if ($LASTEXITCODE -ne 0) { throw ($globalOutput -join [Environment]::NewLine) }
$currentOutput = & bcdedit.exe /enum {current} 2>&1
if ($LASTEXITCODE -ne 0) { throw ($currentOutput -join [Environment]::NewLine) }
$elements = @('custom:16000069', 'nobootuxprogress', 'quietboot')
$enabled = $false
foreach ($line in @($globalOutput) + @($currentOutput)) {
    $parts = @($line.Trim() -split ' +')
    if ($parts.Count -ge 2 -and $parts[0] -in $elements) {
        if ($parts[-1] -notin @('No', 'Off', '0', 'False')) { $enabled = $true }
    }
}
if ($enabled) { 'True' } else { 'False' }
""";
        return ParseBooleanOutput(await RunElevatedPowerShellWithOutputAsync(script), "параметр загрузки Windows");
    }

    public async Task<bool> SetBootAnimationDisabledAsync(bool disabled)
    {
        var script = BuildBootBcdTransactionScript(disabled,
            ("{globalsettings}", "custom:16000069",
                new[] { "custom:16000069", "nobootuxprogress", "quietboot" }),
            ("{current}", "quietboot", new[] { "quietboot" }));
        var actual = await RunElevatedPowerShellWithOutputAsync(script);
        return ParseBooleanOutput(actual, "проверка параметра загрузки Windows");
    }

    public async Task<bool> GetVerboseStatusEnabledAsync()
    {
        const string script = @"
$path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System'
$value = $null
if (Test-Path -LiteralPath $path -ErrorAction Stop) {
    $key = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($key.GetValueNames() -contains 'VerboseStatus') { $value = $key.GetValue('VerboseStatus') }
}
if ($null -eq $value) { 'False' }
elseif ($value -is [int] -and $value -in @(0, 1)) { $value -eq 1 }
else { throw 'Некорректное значение VerboseStatus.' }
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "подробные системные сообщения");
    }

    public Task SetVerboseStatusEnabledAsync(bool enabled)
    {
        const string path = @"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
        var script = enabled
            ? $"New-Item -Path '{path}' -Force | Out-Null; New-ItemProperty -Path '{path}' -Name VerboseStatus -PropertyType DWord -Value 1 -Force | Out-Null"
            : $"if (Test-Path -LiteralPath '{path}' -ErrorAction Stop) {{ $key = Get-Item -LiteralPath '{path}' -ErrorAction Stop; if ($key.GetValueNames() -contains 'VerboseStatus') {{ Remove-ItemProperty -LiteralPath '{path}' -Name VerboseStatus -ErrorAction Stop }} }}";
        return RunElevatedPowerShellAsync(script);
    }

    private static void NotifyPersonalizationChanged()
    {
        SendMessageTimeout(new IntPtr(0xFFFF), 0x001A, UIntPtr.Zero, "ImmersiveColorSet", 0x0002, 5000, out _);
    }

    public Task<bool> GetTelemetryRestrictedAsync()
    {
        var requirements = new (string Path, string Name, int Value)[]
        {
            (@"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "AllowTelemetry", 0),
            (@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "AllowTelemetry", 0),
            (@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "MaxTelemetryAllowed", 0),
            (@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "DoNotShowFeedbackNotifications", 1),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "AITEnable", 0),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "AllowTelemetry", 0),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisableEngine", 1),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisableInventory", 1),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisablePCA", 1),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisableUAR", 1)
        };

        foreach (var requirement in requirements)
        {
            using var key = Registry.LocalMachine.OpenSubKey(requirement.Path, writable: false);
            var raw = key?.GetValue(requirement.Name);
            if (raw is null)
                return Task.FromResult(false);
            if (raw is not int value)
                throw new InvalidOperationException("Windows вернула некорректное значение политики " + requirement.Name + ".");
            if (value != requirement.Value)
                return Task.FromResult(false);
        }

        return Task.FromResult(true);
    }

    public async Task SetTelemetryRestrictedAsync(bool restricted)
    {
        var script = "$restricted = " + (restricted ? "$true" : "$false") + @"
$items = @(
    @{ Path = 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Policies\DataCollection'; Name = 'AllowTelemetry'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection'; Name = 'AllowTelemetry'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection'; Name = 'MaxTelemetryAllowed'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection'; Name = 'DoNotShowFeedbackNotifications'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'AITEnable'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'AllowTelemetry'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisableEngine'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisableInventory'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisablePCA'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisableUAR'; Value = 1 }
)
foreach ($item in $items) {
    New-Item -Path $item.Path -Force -ErrorAction Stop | Out-Null
    $value = if ($restricted) { $item.Value } else { 1 - $item.Value }
    New-ItemProperty -Path $item.Path -Name $item.Name -PropertyType DWord -Value $value -Force -ErrorAction Stop | Out-Null
}
";
        await RunElevatedPowerShellAsync(script);
        if (await GetTelemetryRestrictedAsync() != restricted)
            throw new InvalidOperationException("Windows не подтвердила изменение полного набора политик телеметрии.");
    }

    public Task<bool> GetBingSearchDisabledAsync()
    {
        using var key = Registry.CurrentUser.OpenSubKey(
            @"Software\Policies\Microsoft\Windows\Explorer",
            writable: false);
        var value = key?.GetValue("DisableSearchBoxSuggestions");
        if (value is null)
            return Task.FromResult(false);
        if (value is not int number || number is not (0 or 1))
            throw new InvalidOperationException("В реестре сохранено некорректное значение Bing Search.");

        return Task.FromResult(number == 1);
    }

    public Task<bool> GetTaskViewAndWidgetsHiddenAsync()
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
        using var key = Registry.CurrentUser.OpenSubKey(path, writable: false);
        var taskView = key?.GetValue("ShowTaskViewButton", 1) ?? 1;
        var widgets = key?.GetValue("TaskbarDa", 1) ?? 1;
        var chat = key?.GetValue("TaskbarMn", 1) ?? 1;

        if (taskView is not int taskViewValue || taskViewValue is not (0 or 1) ||
            widgets is not int widgetsValue || widgetsValue is not (0 or 1) ||
            chat is not int chatValue || chatValue is not (0 or 1))
            throw new InvalidOperationException("Windows вернула некорректное состояние кнопок панели задач.");

        return Task.FromResult(taskViewValue == 0 && widgetsValue == 0 && chatValue == 0);
    }

    public Task SetTaskViewAndWidgetsHiddenAsync(bool hidden)
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
        using var key = Registry.CurrentUser.CreateSubKey(path, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть настройки панели задач.");
        var value = hidden ? 0 : 1;
        key.SetValue("ShowTaskViewButton", value, RegistryValueKind.DWord);
        key.SetValue("TaskbarDa", value, RegistryValueKind.DWord);
        key.SetValue("TaskbarMn", value, RegistryValueKind.DWord);
        return Task.CompletedTask;
    }

    public Task<bool> GetSearchAdsDisabledAsync()
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\SearchSettings";
        using var key = Registry.CurrentUser.OpenSubKey(path, writable: false);
        var value = key?.GetValue("IsDynamicSearchBoxEnabled", 1) ?? 1;
        if (value is not int number || number is not (0 or 1))
            throw new InvalidOperationException("Windows вернула некорректное состояние рекламы в поиске.");
        return Task.FromResult(number == 0);
    }

    public Task SetSearchAdsDisabledAsync(bool disabled)
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\SearchSettings";
        using var key = Registry.CurrentUser.CreateSubKey(path, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть настройки поиска Windows.");
        key.SetValue("IsDynamicSearchBoxEnabled", disabled ? 0 : 1, RegistryValueKind.DWord);
        return Task.CompletedTask;
    }

    public Task<bool> GetClipboardHistoryEnabledAsync()
    {
        const string path = @"Software\Microsoft\Clipboard";
        using var key = Registry.CurrentUser.OpenSubKey(path, writable: false);
        var value = key?.GetValue("EnableClipboardHistory", 0) ?? 0;
        if (value is not int number || number is not (0 or 1))
            throw new InvalidOperationException("Windows вернула некорректное состояние истории буфера обмена.");
        return Task.FromResult(number == 1);
    }

    public Task SetClipboardHistoryEnabledAsync(bool enabled)
    {
        const string path = @"Software\Microsoft\Clipboard";
        using var key = Registry.CurrentUser.CreateSubKey(path, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть настройки буфера обмена.");
        key.SetValue("EnableClipboardHistory", enabled ? 1 : 0, RegistryValueKind.DWord);
        return Task.CompletedTask;
    }

    public Task SetBingSearchDisabledAsync(bool disabled)
    {
        const string keyPath = @"HKCU\Software\Policies\Microsoft\Windows\Explorer";
        var script = disabled
            ? $"& reg.exe add '{keyPath}' /v DisableSearchBoxSuggestions /t REG_DWORD /d 1 /f; if ($LASTEXITCODE -ne 0) {{ exit $LASTEXITCODE }}"
            : $"& reg.exe query '{keyPath}' /v DisableSearchBoxSuggestions *> $null; if ($LASTEXITCODE -eq 0) {{ & reg.exe delete '{keyPath}' /v DisableSearchBoxSuggestions /f; if ($LASTEXITCODE -ne 0) {{ exit $LASTEXITCODE }} }}";
        return RunPowerShellAsync(script);
    }

    public async Task<bool> GetChkdskTimeoutIs60Async()
    {
        const string script = @"
$path = 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager'
$value = $null
if (Test-Path -LiteralPath $path -ErrorAction Stop) {
    $key = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($key.GetValueNames() -contains 'AutoChkTimeOut') { $value = $key.GetValue('AutoChkTimeOut') }
}
if ($null -eq $value) { 'False' }
elseif ($value -is [int] -and $value -ge 0 -and $value -le 600) { $value -eq 60 }
else { throw 'Некорректное значение AutoChkTimeOut.' }
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "таймаут CHKDSK");
    }

    public Task SetChkdskTimeoutIs60Async(bool enabled)
    {
        const string path = "HKLM:\\SYSTEM\\CurrentControlSet\\Control\\Session Manager";
        var script = enabled
            ? $"New-Item -Path '{path}' -Force | Out-Null; New-ItemProperty -Path '{path}' -Name AutoChkTimeOut -PropertyType DWord -Value 60 -Force | Out-Null"
            : $"if (Test-Path -LiteralPath '{path}' -ErrorAction Stop) {{ $key = Get-Item -LiteralPath '{path}' -ErrorAction Stop; if ($key.GetValueNames() -contains 'AutoChkTimeOut') {{ Remove-ItemProperty -LiteralPath '{path}' -Name AutoChkTimeOut -ErrorAction Stop }} }}";
        return RunElevatedPowerShellAsync(script);
    }

    public async Task<bool> GetStickyKeysEnabledAsync()
    {
        const string script = @"
$path = 'HKCU:\Control Panel\Accessibility\StickyKeys'
$flags = $null
if (Test-Path -LiteralPath $path -ErrorAction Stop) {
    $key = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($key.GetValueNames() -contains 'Flags') { $flags = $key.GetValue('Flags') }
}
if ($null -eq $flags) { 'False' }
elseif ($flags -is [string]) {
    $parsedFlags = 0
    if (-not [int]::TryParse($flags, [ref]$parsedFlags) -or $parsedFlags -lt 0 -or $parsedFlags -gt 65535) {
        throw 'Некорректное значение Flags для залипания клавиш.'
    }
    ($parsedFlags -band 1) -eq 1
} else { throw 'Некорректный тип Flags для залипания клавиш.' }
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "залипание клавиш");
    }

    public Task SetStickyKeysEnabledAsync(bool enabled)
    {
        var flags = enabled ? "511" : "506";
        var script = $"New-Item -Path 'HKCU:\\Control Panel\\Accessibility\\StickyKeys' -Force | Out-Null; New-ItemProperty -Path 'HKCU:\\Control Panel\\Accessibility\\StickyKeys' -Name Flags -PropertyType String -Value '{flags}' -Force | Out-Null";
        return RunPowerShellAsync(script);
    }

    public async Task<bool> GetHibernationEnabledAsync()
    {
        const string script = @"
$path = 'HKLM:\SYSTEM\CurrentControlSet\Control\Power'
$value = $null
if (Test-Path -LiteralPath $path -ErrorAction Stop) {
    $key = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($key.GetValueNames() -contains 'HibernateEnabled') { $value = $key.GetValue('HibernateEnabled') }
}
if ($null -eq $value) { 'False' }
elseif ($value -is [int] -and $value -in @(0, 1)) { $value -eq 1 }
else { throw 'Windows вернула некорректное значение HibernateEnabled.' }
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "гибернация");
    }

    public Task SetHibernationEnabledAsync(bool enabled) =>
        RunElevatedPowerShellAsync(enabled ? "powercfg.exe /hibernate on" : "powercfg.exe /hibernate off");

    public async Task RestartExplorerAsync()
    {
        var currentSession = Process.GetCurrentProcess().SessionId;

        static bool HasExplorerInSession(int sessionId)
        {
            var found = false;
            foreach (var process in Process.GetProcessesByName("explorer"))
            {
                try
                {
                    if (!process.HasExited && process.SessionId == sessionId)
                        found = true;
                }
                catch
                {
                }
                finally
                {
                    process.Dispose();
                }
            }
            return found;
        }

        var processes = Process.GetProcessesByName("explorer");
        foreach (var process in processes)
        {
            var shouldStop = false;
            try
            {
                shouldStop = !process.HasExited && process.SessionId == currentSession;
            }
            catch
            {
                shouldStop = false;
            }
            try
            {
                if (!shouldStop)
                    continue;
                process.Kill();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException("Не удалось корректно завершить Проводник. Перезапуск отменён: " + exception.Message, exception);
            }
            finally
            {
                process.Dispose();
            }
        }

        await Task.Delay(1500);
        if (!HasExplorerInSession(currentSession))
        {
            var explorerPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            if (!File.Exists(explorerPath))
                throw new FileNotFoundException("Не найден файл explorer.exe.", explorerPath);
            Process.Start(new ProcessStartInfo(explorerPath) { UseShellExecute = true });
        }

        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (HasExplorerInSession(currentSession))
                return;
            await Task.Delay(500);
        }
        throw new InvalidOperationException("Проводник не запустился после перезапуска. Запустите explorer.exe вручную.");
    }

    public Task RunSfcAsync() => RunElevatedPowerShellAsync("sfc.exe /scannow");

    public Task RunDismRestoreHealthAsync() => RunElevatedPowerShellAsync(
        "dism.exe /Online /Cleanup-Image /RestoreHealth");

    public async Task CleanupUserTempAsync()
    {
        const string script = @"
$tempPath = [System.IO.Path]::GetTempPath()
if (-not (Test-Path -LiteralPath $tempPath -PathType Container -ErrorAction Stop)) {
    throw 'Папка TEMP недоступна.'
}

$failures = [System.Collections.Generic.List[string]]::new()
$items = Get-ChildItem -LiteralPath $tempPath -Force -ErrorAction Stop
foreach ($item in $items) {
    try {
        Remove-Item -LiteralPath $item.FullName -Recurse -Force -ErrorAction Stop
    }
    catch {
        $failures.Add(('{0}: {1}' -f $item.Name, $_.Exception.Message))
    }
}

if ($failures.Count -gt 0) {
    $details = ($failures | Select-Object -First 5) -join '; '
    throw ('Не удалось удалить {0} объект(ов) TEMP. {1}' -f $failures.Count, $details)
}
";
        await RunPowerShellAsync(script);
    }


    private static string PipCacheDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "pip", "Cache");

    private static string ThumbnailCacheDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Windows", "Explorer");

    private static bool DirectoryExistsStrict(string directory)
    {
        try
        {
            var attributes = File.GetAttributes(directory);
            if ((attributes & FileAttributes.Directory) == 0)
                throw new IOException("Ожидался каталог: " + directory);
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static Task<long> GetDirectorySizeAsync(string directory, string searchPattern = "*") => Task.Run(() =>
    {
        if (!DirectoryExistsStrict(directory))
            return 0L;

        long total = 0;
        foreach (var file in Directory.EnumerateFiles(directory, searchPattern, SearchOption.AllDirectories))
            total = checked(total + new FileInfo(file).Length);
        return total;
    });

    public Task<long> GetPipCacheSizeAsync() => GetDirectorySizeAsync(PipCacheDirectory);

    public Task<long> GetThumbnailCacheSizeAsync() => GetDirectorySizeAsync(ThumbnailCacheDirectory, "thumbcache*.db");

    private static Task CleanDirectoryContentsAsync(string directory, string searchPattern = "*") => Task.Run(() =>
    {
        if (!DirectoryExistsStrict(directory))
            return;

        var failures = new List<string>();
        var files = Directory.EnumerateFiles(directory, searchPattern, SearchOption.AllDirectories).ToArray();
        foreach (var file in files)
        {
            try { File.Delete(file); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failures.Add(Path.GetFileName(file) + ": " + exception.Message);
            }
        }

        if (searchPattern == "*")
        {
            var subdirectories = Directory.EnumerateDirectories(directory, "*", SearchOption.AllDirectories)
                .OrderByDescending(path => path.Length).ToArray();
            foreach (var subdirectory in subdirectories)
            {
                try { Directory.Delete(subdirectory, false); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    failures.Add(Path.GetFileName(subdirectory) + ": " + exception.Message);
                }
            }
        }

        if (failures.Count > 0)
            throw new IOException("Не удалось удалить часть файлов кэша: " + string.Join("; ", failures.Take(5)));
    });

    public Task CleanPipCacheAsync() => CleanDirectoryContentsAsync(PipCacheDirectory);

    public Task CleanThumbnailCacheAsync() => CleanDirectoryContentsAsync(ThumbnailCacheDirectory, "thumbcache*.db");

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? rootPath, uint flags);

    public Task EmptyRecycleBinAsync() => Task.Run(() =>
    {
        const uint noConfirmation = 0x00000001;
        const uint noProgressUi = 0x00000002;
        const uint noSound = 0x00000004;
        var result = SHEmptyRecycleBin(IntPtr.Zero, null, noConfirmation | noProgressUi | noSound);
        if (result < 0)
            Marshal.ThrowExceptionForHR(result);
    });

    public async Task<string> CreateBatteryReportAsync()
    {
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (string.IsNullOrWhiteSpace(documents))
            throw new DirectoryNotFoundException("Не удалось определить папку «Документы».");

        var reportDirectory = Path.Combine(documents, "Assistant Reports");
        Directory.CreateDirectory(reportDirectory);
        var reportPath = Path.Combine(reportDirectory, "battery-report-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".html");
        var startInfo = new ProcessStartInfo
        {
            FileName = "powercfg.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("/batteryreport");
        startInfo.ArgumentList.Add("/output");
        startInfo.ArgumentList.Add(reportPath);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Не удалось запустить powercfg.exe.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        if (process.ExitCode != 0 || !File.Exists(reportPath) || new FileInfo(reportPath).Length == 0)
            throw new InvalidOperationException("powercfg не сформировал отчёт. " + (stderr + " " + stdout).Trim());
        return reportPath;
    }

    public Task<long> GetUserTempSizeAsync() => Task.Run(() =>
    {
        var tempPath = Path.GetTempPath();
        if (!Directory.Exists(tempPath))
            throw new DirectoryNotFoundException("Папка TEMP не найдена или недоступна.");

        long totalBytes = 0;
        var pending = new Stack<string>();
        pending.Push(tempPath);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            foreach (var file in Directory.EnumerateFiles(directory))
                totalBytes = checked(totalBytes + new FileInfo(file).Length);

            foreach (var child in Directory.EnumerateDirectories(directory))
                pending.Push(child);
        }

        return totalBytes;
    });


    private static async Task<string> RunPowerCfgAsync(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo { FileName = "powercfg.exe", UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Не удалось запустить powercfg.exe.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await outputTask;
        var error = await errorTask;
        if (process.ExitCode != 0) throw new InvalidOperationException(string.Join(" ", new[] { error, output }.Where(value => !string.IsNullOrWhiteSpace(value))).Trim());
        return output.Trim();
    }

    private static Guid ParsePowerCfgGuid(string output, string description)
    {
        var match = Regex.Match(output, @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
        return match.Success && Guid.TryParse(match.Value, out var value) ? value : throw new InvalidOperationException("Не удалось определить GUID: " + description + ".");
    }

    private static Guid? FindUltimatePerformanceGuid(string output)
    {
        foreach (var line in output.Split(new[] { "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.Contains("Ultimate Performance", StringComparison.OrdinalIgnoreCase) && !line.Contains("Максимальная производительность", StringComparison.OrdinalIgnoreCase)) continue;
            var match = Regex.Match(line, @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
            if (match.Success && Guid.TryParse(match.Value, out var value)) return value;
        }
        return null;
    }

    public async Task<UltimatePerformancePlanState> ReadUltimatePerformancePlanStateAsync()
    {
        var active = ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "активная схема");
        var target = FindUltimatePerformanceGuid(await RunPowerCfgAsync("/list"));
        return new UltimatePerformancePlanState(target.HasValue && active == target.Value, File.Exists(UltimatePerformanceBackupPath));
    }

    public async Task EnableUltimatePerformancePlanAsync()
    {
        if (File.Exists(UltimatePerformanceBackupPath)) throw new InvalidOperationException("Сначала восстановите предыдущую схему питания.");
        var previous = ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "активная схема");
        var target = FindUltimatePerformanceGuid(await RunPowerCfgAsync("/list"));
        if (!target.HasValue) target = ParsePowerCfgGuid(await RunPowerCfgAsync("/duplicatescheme", "e9a42b02-d5df-448d-aa00-03f14749eb61"), "созданная схема");
        if (target.Value == previous) return;
        Directory.CreateDirectory(Path.GetDirectoryName(UltimatePerformanceBackupPath)!);
        await File.WriteAllTextAsync(UltimatePerformanceBackupPath, previous.ToString("D"));
        try
        {
            await RunPowerCfgAsync("/setactive", target.Value.ToString("D"));
            if (ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "активная схема") != target.Value)
                throw new InvalidOperationException("Windows не подтвердила включение схемы максимальной производительности.");
        }
        catch (Exception applyException)
        {
            try
            {
                await RunPowerCfgAsync("/setactive", previous.ToString("D"));
                if (ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "восстановленная схема") != previous)
                    throw new InvalidOperationException("Исходная схема не восстановлена.");
                File.Delete(UltimatePerformanceBackupPath);
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException("Не удалось включить схему и подтвердить возврат предыдущей. Резервная копия сохранена.", applyException, rollbackException);
            }
            throw;
        }
    }

    public async Task RestorePreviousPowerPlanAsync()
    {
        if (!File.Exists(UltimatePerformanceBackupPath)) throw new InvalidOperationException("Резервная копия предыдущей схемы не найдена.");
        var value = (await File.ReadAllTextAsync(UltimatePerformanceBackupPath)).Trim();
        if (!Guid.TryParse(value, out var previous)) throw new InvalidOperationException("Резервная копия схемы повреждена.");
        await RunPowerCfgAsync("/setactive", previous.ToString("D"));
        if (ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "восстановленная схема") != previous)
            throw new InvalidOperationException("Windows не подтвердила восстановление предыдущей схемы.");
        File.Delete(UltimatePerformanceBackupPath);
    }

    public async Task<AdvancedBootOptionsState> ReadAdvancedBootOptionsStateAsync()
    {
        const string script = @"
$output = & bcdedit.exe /enum '{globalsettings}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($output -join ' ')) }
$match = [regex]::Match(($output -join [Environment]::NewLine), '(?im)^\s*advancedoptions\s+(Yes|No|true|false)\s*$')
if (-not $match.Success) { 'Absent' } else { $match.Groups[1].Value }
";
        var value = (await RunPowerShellAsync(script)).Trim();
        bool? enabled = value.Equals("Yes", StringComparison.OrdinalIgnoreCase) || value.Equals("true", StringComparison.OrdinalIgnoreCase) ? true :
            value.Equals("No", StringComparison.OrdinalIgnoreCase) || value.Equals("false", StringComparison.OrdinalIgnoreCase) ? false :
            value.Equals("Absent", StringComparison.OrdinalIgnoreCase) ? null :
            throw new InvalidOperationException("Не удалось распознать advancedoptions.");
        return new AdvancedBootOptionsState(enabled, File.Exists(AdvancedBootOptionsBackupPath));
    }

    private async Task ApplyAdvancedBootValueAsync(string value)
    {
        if (value is not ("Absent" or "Yes" or "No" or "true" or "false")) throw new InvalidOperationException("Недопустимое значение advancedoptions.");
        var script = value == "Absent"
            ? @"
$output = & bcdedit.exe /enum '{globalsettings}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($output -join ' ')) }
$match = [regex]::Match(($output -join [Environment]::NewLine), '(?im)^\s*advancedoptions\s+(Yes|No|true|false)\s*$')
if ($match.Success) {
    & bcdedit.exe /deletevalue '{globalsettings}' advancedoptions 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось удалить advancedoptions.' }
}
"
            : "$value = '" + value + @"'
& bcdedit.exe /set '{globalsettings}' advancedoptions $value 2>&1 | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'BCDEdit не смог изменить advancedoptions.' }
";
        await RunElevatedPowerShellAsync(script);
        var actual = await ReadAdvancedBootOptionsStateAsync();
        var expected = value == "Absent" ? (bool?)null : value == "Yes" || value == "true";
        if (actual.Enabled != expected) throw new InvalidOperationException("Windows не подтвердила advancedoptions.");
    }

    public async Task SetAdvancedBootOptionsAsync(bool enabled)
    {
        var previous = await ReadAdvancedBootOptionsStateAsync();
        var hadBackup = File.Exists(AdvancedBootOptionsBackupPath);
        if (!hadBackup)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(AdvancedBootOptionsBackupPath)!);
            await File.WriteAllTextAsync(AdvancedBootOptionsBackupPath, previous.Enabled switch { true => "Yes", false => "No", null => "Absent" });
        }
        try { await ApplyAdvancedBootValueAsync(enabled ? "Yes" : "No"); }
        catch (OperationCanceledException)
        {
            if (!hadBackup && File.Exists(AdvancedBootOptionsBackupPath))
                File.Delete(AdvancedBootOptionsBackupPath);
            throw;
        }
        catch (Exception applyException)
        {
            try
            {
                var rollbackValue = previous.Enabled switch { true => "Yes", false => "No", null => "Absent" };
                await ApplyAdvancedBootValueAsync(rollbackValue);
                if (!hadBackup && File.Exists(AdvancedBootOptionsBackupPath))
                    File.Delete(AdvancedBootOptionsBackupPath);
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException("Не удалось изменить advancedoptions и подтвердить возврат состояния до операции. Резервная копия сохранена.", applyException, rollbackException);
            }
            throw;
        }
    }

    public async Task RestoreAdvancedBootOptionsAsync()
    {
        if (!File.Exists(AdvancedBootOptionsBackupPath)) throw new InvalidOperationException("Резервная копия advancedoptions не найдена.");
        var saved = (await File.ReadAllTextAsync(AdvancedBootOptionsBackupPath)).Trim();
        await ApplyAdvancedBootValueAsync(saved);
        File.Delete(AdvancedBootOptionsBackupPath);
    }

    public async Task<WindowsPerformanceSnapshot> ReadPerformanceSnapshotAsync()
    {
        const string script = @"
function Read-Index($subgroup, $setting) {
  $query = & powercfg.exe /query SCHEME_CURRENT $subgroup $setting 2>&1
  if ($LASTEXITCODE -ne 0) { throw ('powercfg /query failed: ' + ($query -join ' ')) }
  $text = $query -join ' '
  $indexes = [regex]::Matches($text, '0x([0-9a-fA-F]+)')
  if ($indexes.Count -lt 2) {
    throw ('Could not parse AC/DC indexes from powercfg output: ' + $text)
  }
  $ac = $indexes[$indexes.Count - 2].Groups[1].Value
  $dc = $indexes[$indexes.Count - 1].Groups[1].Value
  return @([Convert]::ToInt64($ac, 16), [Convert]::ToInt64($dc, 16))
}
$processor = Read-Index '54533251-82be-4824-96c1-47b60b740d00' 'bc5038f7-23e0-4960-96da-33abaf5935ec'
$sleep = Read-Index '238c9fa8-0aad-41ed-83f4-97be242c8f20' '29f6c1db-86da-48c5-9fdb-f2b67b1f44da'
$display = Read-Index '7516b95f-f776-4464-8c53-06167f40cc99' '3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e'
'{0}|{1}|{2}|{3}|{4}|{5}' -f $processor[0],$processor[1],$sleep[0],$sleep[1],$display[0],$display[1]
";
        var output = (await RunPowerShellAsync(script)).Trim();
        var values = output.Split('|');
        if (values.Length != 6 || values.Any(value => !int.TryParse(value, out _)))
            throw new InvalidOperationException("Не удалось прочитать все параметры активной схемы электропитания.");

        var numbers = values.Select(value => int.Parse(value, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        if (numbers[0] is < 1 or > 100 || numbers[1] is < 1 or > 100 ||
            numbers.Skip(2).Any(value => value < 0))
            throw new InvalidOperationException("Windows вернула некорректные значения схемы электропитания.");

        return new WindowsPerformanceSnapshot(numbers[0], numbers[1], numbers[2], numbers[3],
            numbers[4], numbers[5], File.Exists(PowerTimerBackupPath));
    }

    public async Task SetProcessorLimitAsync(int percent)
    {
        if (percent is < 10 or > 100)
            throw new ArgumentOutOfRangeException(nameof(percent), "Процент должен быть от 10 до 100.");

        var before = await ReadPerformanceSnapshotAsync();
        try
        {
            await SetProcessorLimitValuesAsync(percent, percent);
            var actual = await ReadPerformanceSnapshotAsync();
            if (actual.ProcessorAcPercent != percent || actual.ProcessorDcPercent != percent)
                throw new InvalidOperationException("Windows не подтвердила новое ограничение процессора для обоих режимов питания.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception applyException)
        {
            try
            {
                await SetProcessorLimitValuesAsync(before.ProcessorAcPercent, before.ProcessorDcPercent);
                var restored = await ReadPerformanceSnapshotAsync();
                if (restored.ProcessorAcPercent != before.ProcessorAcPercent ||
                    restored.ProcessorDcPercent != before.ProcessorDcPercent)
                    throw new InvalidOperationException("Windows не подтвердила восстановление исходных ограничений процессора.");
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Не удалось применить ограничение процессора, а автоматическое восстановление исходных значений не подтверждено.",
                    applyException, rollbackException);
            }

            throw;
        }
    }

    private static Task SetProcessorLimitValuesAsync(int acPercent, int dcPercent)
    {
        if (acPercent is < 1 or > 100 || dcPercent is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(acPercent), "Исходные значения процессора вне допустимого диапазона.");

        const string subgroup = "54533251-82be-4824-96c1-47b60b740d00";
        const string setting = "bc5038f7-23e0-4960-96da-33abaf5935ec";
        var ac = acPercent.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var dc = dcPercent.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return RunElevatedPowerShellAsync(
            $"powercfg.exe /setacvalueindex SCHEME_CURRENT {subgroup} {setting} {ac}; " +
            $"if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось задать ограничение процессора для сети.' }}; " +
            $"powercfg.exe /setdcvalueindex SCHEME_CURRENT {subgroup} {setting} {dc}; " +
            $"if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось задать ограничение процессора для батареи.' }}; " +
            "powercfg.exe /setactive SCHEME_CURRENT; if ($LASTEXITCODE -ne 0) { throw 'Не удалось активировать схему электропитания.' }");
    }

    public async Task DisablePowerTimersAsync()
    {
        var current = await ReadPerformanceSnapshotAsync();
        if (current.AllPowerTimersDisabled)
            return;

        var directory = Path.GetDirectoryName(PowerTimerBackupPath)!;
        Directory.CreateDirectory(directory);
        var backup = new[]
        {
            current.SleepAcSeconds, current.SleepDcSeconds,
            current.DisplayAcSeconds, current.DisplayDcSeconds
        };
        var tempPath = PowerTimerBackupPath + ".tmp";
        await File.WriteAllTextAsync(tempPath, JsonSerializer.Serialize(backup));
        File.Move(tempPath, PowerTimerBackupPath, true);

        try
        {
            await SetPowerTimersAsync(0, 0, 0, 0);
            var applied = await ReadPerformanceSnapshotAsync();
            if (!applied.AllPowerTimersDisabled)
                throw new InvalidOperationException("Windows не подтвердила отключение всех таймеров сна и дисплея.");
        }
        catch (OperationCanceledException)
        {
            try { File.Delete(PowerTimerBackupPath); } catch (IOException) { }
            throw;
        }
        catch (Exception applyException)
        {
            try
            {
                await SetPowerTimersAsync(
                    current.SleepAcSeconds, current.SleepDcSeconds,
                    current.DisplayAcSeconds, current.DisplayDcSeconds);
                var restored = await ReadPerformanceSnapshotAsync();
                if (restored.SleepAcSeconds != current.SleepAcSeconds ||
                    restored.SleepDcSeconds != current.SleepDcSeconds ||
                    restored.DisplayAcSeconds != current.DisplayAcSeconds ||
                    restored.DisplayDcSeconds != current.DisplayDcSeconds)
                    throw new InvalidOperationException("Windows не подтвердила возврат исходных таймеров.");
                File.Delete(PowerTimerBackupPath);
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Не удалось отключить таймеры, а автоматический откат не подтверждён. Файл резервной копии сохранён: " +
                    PowerTimerBackupPath, applyException, rollbackException);
            }

            throw;
        }
    }

    public async Task RestorePowerTimersAsync()
    {
        if (!File.Exists(PowerTimerBackupPath))
            throw new InvalidOperationException("Assistant не сохранял исходные таймеры. Чтобы не подменять ваши настройки значениями по умолчанию, автоматическое восстановление отменено.");

        var backup = JsonSerializer.Deserialize<int[]>(await File.ReadAllTextAsync(PowerTimerBackupPath));
        if (backup is not { Length: 4 } || backup.Any(value => value < 0))
            throw new InvalidOperationException("Файл сохранённых таймеров повреждён. Исходные значения не применены.");

        var before = await ReadPerformanceSnapshotAsync();
        try
        {
            await SetPowerTimersAsync(backup[0], backup[1], backup[2], backup[3]);
            var actual = await ReadPerformanceSnapshotAsync();
            if (actual.SleepAcSeconds != backup[0] || actual.SleepDcSeconds != backup[1] ||
                actual.DisplayAcSeconds != backup[2] || actual.DisplayDcSeconds != backup[3])
                throw new InvalidOperationException("Windows не подтвердила восстановление всех сохранённых таймеров.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception applyException)
        {
            try
            {
                await SetPowerTimersAsync(
                    before.SleepAcSeconds, before.SleepDcSeconds,
                    before.DisplayAcSeconds, before.DisplayDcSeconds);
                var restored = await ReadPerformanceSnapshotAsync();
                if (restored.SleepAcSeconds != before.SleepAcSeconds ||
                    restored.SleepDcSeconds != before.SleepDcSeconds ||
                    restored.DisplayAcSeconds != before.DisplayAcSeconds ||
                    restored.DisplayDcSeconds != before.DisplayDcSeconds)
                    throw new InvalidOperationException("Windows не подтвердила возврат параметров, существовавших до восстановления.");
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Не удалось восстановить сохранённые таймеры, а возврат предыдущего состояния также не подтверждён. Резервная копия сохранена: " +
                    PowerTimerBackupPath, applyException, rollbackException);
            }

            throw;
        }

        File.Delete(PowerTimerBackupPath);
    }

    private static Task SetPowerTimersAsync(int sleepAc, int sleepDc, int displayAc, int displayDc)
    {
        const string sleepGroup = "238c9fa8-0aad-41ed-83f4-97be242c8f20";
        const string sleepSetting = "29f6c1db-86da-48c5-9fdb-f2b67b1f44da";
        const string displayGroup = "7516b95f-f776-4464-8c53-06167f40cc99";
        const string displaySetting = "3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e";
        return RunElevatedPowerShellAsync(
            $"powercfg.exe /setacvalueindex SCHEME_CURRENT {sleepGroup} {sleepSetting} {sleepAc}; if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось изменить таймер сна для сети.' }}; " +
            $"powercfg.exe /setdcvalueindex SCHEME_CURRENT {sleepGroup} {sleepSetting} {sleepDc}; if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось изменить таймер сна для батареи.' }}; " +
            $"powercfg.exe /setacvalueindex SCHEME_CURRENT {displayGroup} {displaySetting} {displayAc}; if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось изменить таймер дисплея для сети.' }}; " +
            $"powercfg.exe /setdcvalueindex SCHEME_CURRENT {displayGroup} {displaySetting} {displayDc}; if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось изменить таймер дисплея для батареи.' }}; " +
            "powercfg.exe /setactive SCHEME_CURRENT; if ($LASTEXITCODE -ne 0) { throw 'Не удалось активировать схему электропитания.' }");
    }
    public Task InstallLocalGroupPolicyEditorAsync() => RunElevatedPowerShellAsync(@"
$gpedit = Join-Path $env:SystemRoot 'System32\gpedit.msc'
if (Test-Path -LiteralPath $gpedit -ErrorAction Stop) { return }
$packageRoot = Join-Path $env:SystemRoot 'servicing\Packages'
$extensions = @(Get-ChildItem -LiteralPath $packageRoot -Filter 'Microsoft-Windows-GroupPolicy-ClientExtensions-Package~3*.mum' -File -ErrorAction Stop)
$tools = @(Get-ChildItem -LiteralPath $packageRoot -Filter 'Microsoft-Windows-GroupPolicy-ClientTools-Package~3*.mum' -File -ErrorAction Stop)
$packages = @($extensions + $tools)
if ($packages.Count -eq 0) { throw 'В локальном хранилище Windows не найдены пакеты редактора групповой политики.' }
$restartRequired = $false
$installedPackages = @()
foreach ($item in $packages) {
    & dism.exe /Online /Add-Package ('/PackagePath:' + $item.FullName) /NoRestart
    $code = $LASTEXITCODE
    if ($code -eq 0) {
        $installedPackages += $item.Name
    } elseif ($code -eq 3010) {
        $installedPackages += $item.Name
        $restartRequired = $true
    } else {
        $partial = if ($installedPackages.Count -gt 0) {
            ' Уже установлены пакеты: ' + ($installedPackages -join ', ') + '. Система находится в частично изменённом состоянии; проверьте компоненты после перезагрузки.'
        } else { '' }
        throw ('DISM не смог установить пакет ' + $item.Name + '. Код: ' + $code + '.' + $partial)
    }
}
if (-not (Test-Path -LiteralPath $gpedit -ErrorAction Stop) -and -not $restartRequired) { throw 'DISM завершился, но gpedit.msc не появился.' }
if ($restartRequired) { exit 3010 }
");

    public Task<bool> GetDirectPlayEnabledAsync()
    {
        using var searcher = new ManagementObjectSearcher(
            "SELECT InstallState FROM Win32_OptionalFeature WHERE Name='DirectPlay'");
        using var features = searcher.Get();
        foreach (ManagementObject feature in features)
        {
            using (feature)
                return Task.FromResult(Convert.ToInt32(feature["InstallState"] ?? 0) == 1);
        }

        return Task.FromResult(false);
    }

    public Task InstallDirectPlayAsync() => RunElevatedPowerShellAsync(@"
$result = Enable-WindowsOptionalFeature -Online -FeatureName DirectPlay -All -NoRestart -ErrorAction Stop
$state = [string](Get-WindowsOptionalFeature -Online -FeatureName DirectPlay -ErrorAction Stop).State
if ($state -eq 'EnablePending') { exit 3010 }
if ($state -ne 'Enabled') { throw ('DirectPlay не включён. Состояние: ' + $state) }
");

    public Task InstallNetFx3Async() => RunElevatedPowerShellAsync(@"
$result = Enable-WindowsOptionalFeature -Online -FeatureName NetFx3 -All -NoRestart -ErrorAction Stop
$state = [string](Get-WindowsOptionalFeature -Online -FeatureName NetFx3 -ErrorAction Stop).State
if ($state -eq 'EnablePending') { exit 3010 }
if ($state -ne 'Enabled') { throw ('.NET Framework 3.5 не включён. Состояние: ' + $state) }
");

    public Task EnablePhotoViewerAsync() => RunElevatedPowerShellAsync(@"
$applicationKey = 'HKLM:\SOFTWARE\Classes\Applications\photoviewer.dll\shell\open'
$commandKey = Join-Path $applicationKey 'command'
New-Item -Path $applicationKey -Force -ErrorAction Stop | Out-Null
New-ItemProperty -LiteralPath $applicationKey -Name 'MuiVerb' -Value '@photoviewer.dll,-3043' -PropertyType String -Force -ErrorAction Stop | Out-Null
New-Item -Path $commandKey -Force -ErrorAction Stop | Out-Null
$command = '%SystemRoot%\System32\rundll32.exe ""%ProgramFiles%\Windows Photo Viewer\PhotoViewer.dll"", ImageView_Fullscreen %1'
$commandRegistryKey = Get-Item -LiteralPath $commandKey -ErrorAction Stop
$commandRegistryKey.SetValue('', $command, [Microsoft.Win32.RegistryValueKind]::ExpandString)
$actualCommand = $commandRegistryKey.GetValue('', $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
$actualKind = $commandRegistryKey.GetValueKind('')
if ($actualCommand -ne $command -or $actualKind -ne [Microsoft.Win32.RegistryValueKind]::ExpandString) {
  throw 'Не удалось зарегистрировать команду запуска Windows Photo Viewer.'
}

$base = 'HKLM:\SOFTWARE\Microsoft\Windows Photo Viewer\Capabilities\FileAssociations'
New-Item -Path $base -Force -ErrorAction Stop | Out-Null
$extensions = @('.jpg','.jpeg','.png','.bmp','.gif','.tif','.tiff')
foreach ($extension in $extensions) {
  New-ItemProperty -LiteralPath $base -Name $extension -Value 'PhotoViewer.FileAssoc.Tiff' -PropertyType String -Force -ErrorAction Stop | Out-Null
}
$missing = @()
$associationKey = Get-Item -LiteralPath $base -ErrorAction Stop
foreach ($extension in $extensions) {
  if ($associationKey.GetValueNames() -notcontains $extension) {
    $missing += $extension
    continue
  }
  $actual = $associationKey.GetValue($extension)
  if ($actual -ne 'PhotoViewer.FileAssoc.Tiff') { $missing += $extension }
}
if ($missing.Count -gt 0) { throw ('Не удалось зарегистрировать расширения: ' + ($missing -join ', ')) }
");

    public Task EnablePowerShellScriptsAsync() => RunPowerShellAsync(@"
Set-ExecutionPolicy -Scope CurrentUser -ExecutionPolicy RemoteSigned -Force
$userPolicy = Get-ExecutionPolicy -Scope CurrentUser
$effectivePolicy = Get-ExecutionPolicy
if ($userPolicy -ne 'RemoteSigned') {
    throw ('Не удалось установить ExecutionPolicy для текущего пользователя. Текущее значение: ' + $userPolicy)
}
if ($effectivePolicy -notin @('RemoteSigned', 'Unrestricted', 'Bypass')) {
    throw ('Политика PowerShell более высокого приоритета блокирует запуск неподписанных сценариев. Эффективная политика: ' + $effectivePolicy)
}
");

    public async Task DisableXboxDvrAsync()
    {
        static (bool Exists, object? Value, RegistryValueKind Kind) ReadUserValue(string subKeyPath, string valueName)
        {
            using var key = Registry.CurrentUser.OpenSubKey(subKeyPath, writable: false);
            if (key is null || !key.GetValueNames().Contains(valueName, StringComparer.OrdinalIgnoreCase))
                return (false, null, RegistryValueKind.DWord);
            return (true, key.GetValue(valueName), key.GetValueKind(valueName));
        }

        static void RestoreUserValue(string subKeyPath, string valueName, (bool Exists, object? Value, RegistryValueKind Kind) previous)
        {
            using var key = Registry.CurrentUser.CreateSubKey(subKeyPath, writable: true)
                ?? throw new InvalidOperationException("Не удалось открыть пользовательский раздел реестра для отката.");
            if (previous.Exists)
                key.SetValue(valueName, previous.Value!, previous.Kind);
            else
                key.DeleteValue(valueName, throwOnMissingValue: false);
        }

        const string gameConfigPath = @"System\GameConfigStore";
        const string gameDvrPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR";
        var previousGameDvrEnabled = ReadUserValue(gameConfigPath, "GameDVR_Enabled");
        var previousAppCaptureEnabled = ReadUserValue(gameDvrPath, "AppCaptureEnabled");

        try
        {
            // Apply per-user settings in the interactive user's hive before requesting elevation.
            await RunPowerShellAsync(@"
$gameConfig = 'HKCU:\System\GameConfigStore'
$gameDvr = 'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR'
New-Item -Path $gameConfig -Force -ErrorAction Stop | Out-Null
New-Item -Path $gameDvr -Force -ErrorAction Stop | Out-Null
New-ItemProperty -LiteralPath $gameConfig -Name 'GameDVR_Enabled' -Value 0 -PropertyType DWord -Force -ErrorAction Stop | Out-Null
New-ItemProperty -LiteralPath $gameDvr -Name 'AppCaptureEnabled' -Value 0 -PropertyType DWord -Force -ErrorAction Stop | Out-Null
$a = (Get-ItemProperty -LiteralPath $gameConfig -Name 'GameDVR_Enabled' -ErrorAction Stop).GameDVR_Enabled
$b = (Get-ItemProperty -LiteralPath $gameDvr -Name 'AppCaptureEnabled' -ErrorAction Stop).AppCaptureEnabled
if ($a -ne 0 -or $b -ne 0) { throw 'Windows не подтвердила отключение Game DVR для текущего пользователя.' }
");

            await RunElevatedPowerShellAsync(@"
$gameDvrPolicy = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\GameDVR'
$keyExisted = Test-Path -LiteralPath $gameDvrPolicy -ErrorAction Stop
$previousKey = if ($keyExisted) { Get-Item -LiteralPath $gameDvrPolicy -ErrorAction Stop } else { $null }
$hadValue = $keyExisted -and $previousKey.GetValueNames() -contains 'AllowGameDVR'
$previousValue = if ($hadValue) { $previousKey.GetValue('AllowGameDVR') } else { $null }
$previousKind = if ($hadValue) { $previousKey.GetValueKind('AllowGameDVR') } else { [Microsoft.Win32.RegistryValueKind]::DWord }
try {
    New-Item -Path $gameDvrPolicy -Force -ErrorAction Stop | Out-Null
    New-ItemProperty -LiteralPath $gameDvrPolicy -Name 'AllowGameDVR' -Value 0 -PropertyType DWord -Force -ErrorAction Stop | Out-Null
    $actual = (Get-ItemProperty -LiteralPath $gameDvrPolicy -Name 'AllowGameDVR' -ErrorAction Stop).AllowGameDVR
    if ($actual -ne 0) { throw 'Windows не подтвердила отключение Game DVR в системной политике.' }
}
catch {
    $applyError = $_.Exception.Message
    try {
        if ($hadValue) {
            $restoreKey = Get-Item -LiteralPath $gameDvrPolicy -ErrorAction Stop
            $restoreKey.SetValue('AllowGameDVR', $previousValue, $previousKind)
        } else {
            Remove-ItemProperty -LiteralPath $gameDvrPolicy -Name 'AllowGameDVR' -ErrorAction SilentlyContinue
        }
        $verifyKey = Get-Item -LiteralPath $gameDvrPolicy -ErrorAction Stop
        $valueStillExists = $verifyKey.GetValueNames() -contains 'AllowGameDVR'
        if ($hadValue) {
            if (-not $valueStillExists -or $verifyKey.GetValue('AllowGameDVR') -ne $previousValue -or $verifyKey.GetValueKind('AllowGameDVR') -ne $previousKind) {
                throw 'Исходное значение системной политики Game DVR не восстановлено.'
            }
        } elseif ($valueStillExists) {
            throw 'Временная системная политика Game DVR осталась после отката.'
        }
    }
    catch {
        throw ('Не удалось применить системную политику Game DVR: ' + $applyError + '. Не удалось вернуть исходное значение: ' + $_.Exception.Message)
    }
    throw $applyError
}
");
        }
        catch (Exception applyException)
        {
            try
            {
                RestoreUserValue(gameConfigPath, "GameDVR_Enabled", previousGameDvrEnabled);
                RestoreUserValue(gameDvrPath, "AppCaptureEnabled", previousAppCaptureEnabled);
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Отключение Game DVR завершилось ошибкой; пользовательские параметры не удалось полностью вернуть. Проверьте GameDVR_Enabled и AppCaptureEnabled в HKCU.",
                    applyException,
                    rollbackException);
            }

            throw;
        }
    }

    private static string HyperVForceDisableBackupPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "WindowsSettings", "hyperv-force-disable-backup.json");

    public bool HasHyperVForceDisableBackup() => File.Exists(HyperVForceDisableBackupPath);

    public async Task ForceDisableHyperVAsync()
    {
        if (File.Exists(HyperVForceDisableBackupPath))
            throw new InvalidOperationException("Исходное значение BCD уже сохранено. Сначала восстановите его.");

        var backupPath = HyperVForceDisableBackupPath.Replace("'", "''");
        var script = "$backupPath = '" + backupPath + @"'
if (Test-Path -LiteralPath $backupPath) { throw 'Резервная копия BCD уже существует.' }
$bcdBeforeOutput = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD до изменения: ' + ($bcdBeforeOutput -join ' ')) }
$bcdBeforeText = $bcdBeforeOutput -join [Environment]::NewLine
$bcdBeforeMatch = [regex]::Match($bcdBeforeText, '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
$bcdHadExplicitValue = $bcdBeforeMatch.Success
$bcdPreviousValue = if ($bcdHadExplicitValue) { $bcdBeforeMatch.Groups[1].Value } else { $null }
$document = [pscustomobject]@{
    BcdHadExplicitValue = $bcdHadExplicitValue
    BcdPreviousValue = $bcdPreviousValue
}
New-Item -ItemType Directory -Path (Split-Path -Parent $backupPath) -Force -ErrorAction Stop | Out-Null
ConvertTo-Json -InputObject $document -Depth 3 | Set-Content -LiteralPath $backupPath -Encoding UTF8 -ErrorAction Stop
try {
    & bcdedit.exe /set '{current}' hypervisorlaunchtype Off
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось установить hypervisorlaunchtype Off в BCD.' }

    $verifyOutput = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD после изменения: ' + ($verifyOutput -join ' ')) }
    $verifyMatch = [regex]::Match(($verifyOutput -join [Environment]::NewLine), '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
    if (-not $verifyMatch.Success -or $verifyMatch.Groups[1].Value -ne 'Off') {
        throw 'Windows не подтвердила hypervisorlaunchtype Off.'
    }
}
catch {
    $applyError = $_.Exception.Message
    try {
        if ($bcdHadExplicitValue) {
            & bcdedit.exe /set '{current}' hypervisorlaunchtype ([string]$bcdPreviousValue)
            if ($LASTEXITCODE -ne 0) { throw 'Не удалось вернуть прежнее значение hypervisorlaunchtype.' }
        }
        else {
            & bcdedit.exe /deletevalue '{current}' hypervisorlaunchtype 2>$null
            if ($LASTEXITCODE -notin @(0, 1)) { throw 'Не удалось удалить временный hypervisorlaunchtype.' }
        }

        $rollbackOutput = & bcdedit.exe /enum '{current}' 2>&1
        if ($LASTEXITCODE -ne 0) { throw 'Не удалось проверить восстановленный BCD.' }
        $rollbackMatch = [regex]::Match(($rollbackOutput -join [Environment]::NewLine), '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
        if ($bcdHadExplicitValue) {
            if (-not $rollbackMatch.Success -or $rollbackMatch.Groups[1].Value -ne [string]$bcdPreviousValue) {
                throw 'Исходное значение hypervisorlaunchtype не подтверждено.'
            }
        }
        elseif ($rollbackMatch.Success) {
            throw 'Временный hypervisorlaunchtype остался в BCD.'
        }
        Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
    }
    catch {
        throw ('Отключение запуска гипервизора не выполнено: ' + $applyError +
            '. Ошибка восстановления BCD: ' + $_.Exception.Message + '. Резервная копия сохранена.')
    }
    throw ('Отключение запуска гипервизора отменено; исходный BCD восстановлен. Причина: ' + $applyError)
}
";
        await RunElevatedPowerShellAsync(script);
        if (!File.Exists(HyperVForceDisableBackupPath))
            throw new InvalidOperationException("Резервная копия BCD не найдена после изменения.");
    }

    public async Task RestoreHyperVStartupAsync()
    {
        if (!File.Exists(HyperVForceDisableBackupPath))
        {
            await RunElevatedPowerShellAsync(@"
$output = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD перед восстановлением: ' + ($output -join ' ')) }
if ($output | Where-Object { $_ -match '^\s*hypervisorlaunchtype\s+' }) {
    & bcdedit.exe /deletevalue '{current}' hypervisorlaunchtype
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось восстановить стандартное значение hypervisorlaunchtype.' }
}
$verify = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD после восстановления: ' + ($verify -join ' ')) }
if ($verify | Where-Object { $_ -match '^\s*hypervisorlaunchtype\s+' }) {
    throw 'Параметр hypervisorlaunchtype всё ещё присутствует в BCD.'
}
");
            return;
        }

        var backupPath = HyperVForceDisableBackupPath.Replace("'", "''");
        var script = "$backupPath = '" + backupPath + @"'
$document = Get-Content -LiteralPath $backupPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop

# Backward compatibility: older Assistant versions also changed the optional feature.
if ($document.PSObject.Properties.Name -contains 'FeatureState') {
    $currentFeature = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
    if ($currentFeature -in @('EnablePending', 'DisablePending')) {
        throw 'Сначала перезагрузите Windows, чтобы завершить прежнее изменение компонента Hyper-V.'
    }
    switch ([string]$document.FeatureState) {
        'Enabled' {
            if ($currentFeature -ne 'Enabled') {
                Enable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -All -NoRestart -ErrorAction Stop | Out-Null
            }
        }
        'Disabled' {
            if ($currentFeature -eq 'DisabledWithPayloadRemoved') {
                throw 'Hyper-V payload был удалён после создания резервной копии; для точного восстановления нужен исходный источник компонентов Windows.'
            }
            if ($currentFeature -ne 'Disabled') {
                Disable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -NoRestart -ErrorAction Stop | Out-Null
            }
        }
        'DisabledWithPayloadRemoved' {
            if ($currentFeature -ne 'DisabledWithPayloadRemoved') {
                Disable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -Remove -NoRestart -ErrorAction Stop | Out-Null
            }
        }
        default { throw ('Неизвестное сохранённое состояние Hyper-V: ' + $document.FeatureState) }
    }
    $featureAfter = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
    if ($featureAfter -in @('EnablePending', 'DisablePending')) { exit 3010 }
    if ($featureAfter -ne [string]$document.FeatureState) {
        throw ('Не восстановлено прежнее состояние компонента Hyper-V: ' + $featureAfter)
    }
}

$bcdOutput = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD перед восстановлением: ' + ($bcdOutput -join ' ')) }
$bcdText = $bcdOutput -join [Environment]::NewLine
$bcdMatch = [regex]::Match($bcdText, '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
if ($document.BcdHadExplicitValue) {
    & bcdedit.exe /set '{current}' hypervisorlaunchtype ([string]$document.BcdPreviousValue)
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось восстановить прежнее значение hypervisorlaunchtype.' }
}
elseif ($bcdMatch.Success) {
    & bcdedit.exe /deletevalue '{current}' hypervisorlaunchtype
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось удалить hypervisorlaunchtype.' }
}
$verifyOutput = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD после восстановления: ' + ($verifyOutput -join ' ')) }
$verifyMatch = [regex]::Match(($verifyOutput -join [Environment]::NewLine), '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
if ($document.BcdHadExplicitValue) {
    if (-not $verifyMatch.Success -or $verifyMatch.Groups[1].Value -ne [string]$document.BcdPreviousValue) {
        throw 'Исходное значение hypervisorlaunchtype не подтверждено.'
    }
}
elseif ($verifyMatch.Success) {
    throw 'Параметр hypervisorlaunchtype остался в BCD после восстановления.'
}
Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
";
        await RunElevatedPowerShellAsync(script);
        if (File.Exists(HyperVForceDisableBackupPath))
            throw new InvalidOperationException("Резервная копия BCD не удалена после восстановления.");
    }

    public Task CleanupWinSxsAsync() => RunElevatedPowerShellAsync(
        "dism.exe /Online /Cleanup-Image /StartComponentCleanup");

    public Task CleanupWinSxsResetBaseAsync() => RunElevatedPowerShellAsync(
        "dism.exe /Online /Cleanup-Image /StartComponentCleanup /ResetBase");

    private static string PagingFileBackupPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "paging-file-backup.json");

    public bool HasPagingFileBackup => File.Exists(PagingFileBackupPath);

    public async Task<string> ReadPagingFileStateAsync()
    {
        var output = await RunPowerShellAsync(@"
$computer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
$settings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
if ($computer.AutomaticManagedPagefile) { 'AUTOMATIC' }
elseif ($settings.Count -eq 0) { 'DISABLED' }
else { 'CUSTOM' }
");
        return output.Trim();
    }

    public Task DisablePagingFileAsync()
    {
        var backupPath = PagingFileBackupPath.Replace("'", "''");
        var script = @"
$backupPath = '" + backupPath + @"'
$directory = Split-Path -Parent $backupPath
New-Item -ItemType Directory -Path $directory -Force -ErrorAction Stop | Out-Null
if (Test-Path -LiteralPath $backupPath -ErrorAction Stop) {
    throw 'Резервная копия уже существует. Сначала восстановите исходную конфигурацию.'
}
$computer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
$settings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
$backup = [pscustomobject]@{
    AutomaticManagedPagefile = [bool]$computer.AutomaticManagedPagefile
    Settings = @($settings | ForEach-Object {
        [pscustomobject]@{ Name = [string]$_.Name; InitialSize = [uint32]$_.InitialSize; MaximumSize = [uint32]$_.MaximumSize }
    })
}
$backup | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $backupPath -Encoding UTF8 -ErrorAction Stop
try {
    Set-CimInstance -InputObject $computer -Property @{ AutomaticManagedPagefile = $false } -ErrorAction Stop | Out-Null
    $currentSettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
    foreach ($setting in $currentSettings) { Remove-CimInstance -InputObject $setting -ErrorAction Stop }
    $verifyComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
    $verifySettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
    if ($verifyComputer.AutomaticManagedPagefile -or $verifySettings.Count -ne 0) {
        throw 'Windows не подтвердила отключение файла подкачки.'
    }
}
catch {
    $applyError = $_.Exception.Message
    try {
        $restoreComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
        $existing = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
        foreach ($item in $existing) { Remove-CimInstance -InputObject $item -ErrorAction Stop }
        if ([bool]$backup.AutomaticManagedPagefile) {
            Set-CimInstance -InputObject $restoreComputer -Property @{ AutomaticManagedPagefile = $true } -ErrorAction Stop | Out-Null
        }
        else {
            Set-CimInstance -InputObject $restoreComputer -Property @{ AutomaticManagedPagefile = $false } -ErrorAction Stop | Out-Null
            foreach ($item in @($backup.Settings)) {
                New-CimInstance -ClassName Win32_PageFileSetting -Namespace root/cimv2 -Property @{
                    Name = [string]$item.Name; InitialSize = [uint32]$item.InitialSize; MaximumSize = [uint32]$item.MaximumSize
                } -ErrorAction Stop | Out-Null
            }
        }
        $restoredComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
        $restoredSettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
        if ([bool]$restoredComputer.AutomaticManagedPagefile -ne [bool]$backup.AutomaticManagedPagefile -or $restoredSettings.Count -ne @($backup.Settings).Count) {
            throw 'Проверка отката не совпала с резервной копией.'
        }
        Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
    }
    catch {
        throw ($applyError + ' Автоматический откат не завершился: ' + $_.Exception.Message + '. Резервная копия сохранена: ' + $backupPath)
    }
    throw ('Отключение отменено; исходная конфигурация восстановлена. Причина: ' + $applyError)
}
exit 3010
";
        return RunElevatedPowerShellAsync(script);
    }

    public Task RestorePagingFileAsync()
    {
        var backupPath = PagingFileBackupPath.Replace("'", "''");
        var script = @"
$backupPath = '" + backupPath + @"'
if (-not (Test-Path -LiteralPath $backupPath -ErrorAction Stop)) {
    throw 'Резервная копия файла подкачки не найдена. Нечего восстанавливать.'
}
$backup = Get-Content -LiteralPath $backupPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
$computer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
$currentSettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
$currentSnapshot = [pscustomobject]@{
    AutomaticManagedPagefile = [bool]$computer.AutomaticManagedPagefile
    Settings = @($currentSettings | ForEach-Object {
        [pscustomobject]@{ Name = [string]$_.Name; InitialSize = [uint32]$_.InitialSize; MaximumSize = [uint32]$_.MaximumSize }
    })
}
try {
    foreach ($item in $currentSettings) { Remove-CimInstance -InputObject $item -ErrorAction Stop }
    if ([bool]$backup.AutomaticManagedPagefile) {
        Set-CimInstance -InputObject $computer -Property @{ AutomaticManagedPagefile = $true } -ErrorAction Stop | Out-Null
    }
    else {
        Set-CimInstance -InputObject $computer -Property @{ AutomaticManagedPagefile = $false } -ErrorAction Stop | Out-Null
        foreach ($item in @($backup.Settings)) {
            New-CimInstance -ClassName Win32_PageFileSetting -Namespace root/cimv2 -Property @{
                Name = [string]$item.Name; InitialSize = [uint32]$item.InitialSize; MaximumSize = [uint32]$item.MaximumSize
            } -ErrorAction Stop | Out-Null
        }
    }
    $verifyComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
    $verifySettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
    if ([bool]$verifyComputer.AutomaticManagedPagefile -ne [bool]$backup.AutomaticManagedPagefile) {
        throw 'Windows не подтвердила исходный режим управления файлом подкачки.'
    }
    if ($verifySettings.Count -ne @($backup.Settings).Count) {
        throw 'Количество восстановленных файлов подкачки не совпадает с резервной копией.'
    }
    foreach ($expected in @($backup.Settings)) {
        $actual = @($verifySettings | Where-Object { $_.Name -eq $expected.Name })
        if ($actual.Count -ne 1 -or $actual[0].InitialSize -ne $expected.InitialSize -or $actual[0].MaximumSize -ne $expected.MaximumSize) {
            throw ('Не удалось подтвердить восстановление файла подкачки: ' + $expected.Name)
        }
    }
    Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
}
catch {
    $restoreError = $_.Exception.Message
    try {
        $rollbackComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
        $rollbackSettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
        foreach ($item in $rollbackSettings) { Remove-CimInstance -InputObject $item -ErrorAction Stop }
        if ([bool]$currentSnapshot.AutomaticManagedPagefile) {
            Set-CimInstance -InputObject $rollbackComputer -Property @{ AutomaticManagedPagefile = $true } -ErrorAction Stop | Out-Null
        }
        else {
            Set-CimInstance -InputObject $rollbackComputer -Property @{ AutomaticManagedPagefile = $false } -ErrorAction Stop | Out-Null
            foreach ($item in @($currentSnapshot.Settings)) {
                New-CimInstance -ClassName Win32_PageFileSetting -Namespace root/cimv2 -Property @{
                    Name = [string]$item.Name; InitialSize = [uint32]$item.InitialSize; MaximumSize = [uint32]$item.MaximumSize
                } -ErrorAction Stop | Out-Null
            }
        }
        $rollbackVerify = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
        $rollbackVerifySettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
        if ([bool]$rollbackVerify.AutomaticManagedPagefile -ne [bool]$currentSnapshot.AutomaticManagedPagefile -or $rollbackVerifySettings.Count -ne @($currentSnapshot.Settings).Count) {
            throw 'Проверка отката не совпала с исходным состоянием.'
        }
    }
    catch {
        throw ($restoreError + ' Откат не завершился: ' + $_.Exception.Message + '. Резервная копия сохранена: ' + $backupPath)
    }
    throw ('Восстановление отменено; предыдущее состояние сохранено. Причина: ' + $restoreError)
}
exit 3010
";
        return RunElevatedPowerShellAsync(script);
    }

    public async Task<bool> ReadBootLogEnabledAsync()
    {
        var output = await RunElevatedPowerShellWithOutputAsync(@"
$result = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($result -join ' ')) }
$result
");
        var match = Regex.Match(output, @"(?im)^\s*bootlog\s+(Yes|No)\s*$");
        if (!match.Success)
            throw new InvalidOperationException("BCDEdit не вернул явное значение bootlog. Состояние нельзя достоверно определить.");
        return string.Equals(match.Groups[1].Value, "Yes", StringComparison.OrdinalIgnoreCase);
    }

    public Task SetBootLogEnabledAsync(bool enabled)
    {
        var desired = enabled ? "Yes" : "No";
        var script = "$desired = '" + desired + "';" + Environment.NewLine + @"
$current = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($current -join ' ')) }
$currentText = $current -join [Environment]::NewLine
$match = [regex]::Match($currentText, '(?im)^\s*bootlog\s+(\S+)')
$hadValue = $match.Success
$previous = if ($hadValue) { $match.Groups[1].Value } else { $null }
try {
    & bcdedit.exe /set '{current}' bootlog $desired
    if ($LASTEXITCODE -ne 0) { throw 'BCDEdit не применил bootlog.' }
    $verify = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось повторно прочитать BCD.' }
    $verifyMatch = [regex]::Match(($verify -join [Environment]::NewLine), '(?im)^\s*bootlog\s+(\S+)')
    if (-not $verifyMatch.Success -or $verifyMatch.Groups[1].Value -ne $desired) {
        throw 'Новое значение bootlog не подтверждено.'
    }
}
catch {
    $applyError = $_.Exception.Message
    if ($hadValue) {
        & bcdedit.exe /set '{current}' bootlog $previous
        if ($LASTEXITCODE -ne 0) { throw ($applyError + ' Откат прежнего bootlog завершился ошибкой.') }
    }
    else {
        & bcdedit.exe /deletevalue '{current}' bootlog
        if ($LASTEXITCODE -notin @(0, 1)) { throw ($applyError + ' Не удалось удалить bootlog при откате.') }
    }
    $restored = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw ($applyError + ' Не удалось проверить откат BCD.') }
    $restoredMatch = [regex]::Match(($restored -join [Environment]::NewLine), '(?im)^\s*bootlog\s+(\S+)')
    if ($hadValue -and (-not $restoredMatch.Success -or $restoredMatch.Groups[1].Value -ne $previous)) {
        throw ($applyError + ' Прежнее значение bootlog не восстановлено.')
    }
    if (-not $hadValue -and $restoredMatch.Success) {
        throw ($applyError + ' Параметр bootlog остался после отката.')
    }
    throw ('Изменение отменено; исходное значение восстановлено. Причина: ' + $applyError)
}
";
        return RunElevatedPowerShellAsync(script);
    }
    private static void ValidateDomainName(string domain)
    {
        if (string.IsNullOrWhiteSpace(domain) || domain.Length > 253 ||
            !Regex.IsMatch(domain, @"^(?=.{1,253}$)(?:[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?)(?:\.(?:[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?))*$"))
            throw new ArgumentException("Введите корректное доменное имя без протокола и пути.", nameof(domain));
    }

    public Task BlockDomainAsync(string domain)
    {
        ValidateDomainName(domain);
        domain = domain.ToLowerInvariant();
        var begin = "# Assistant BEGIN " + domain;
        var end = "# Assistant END " + domain;
        var script = @"
$path = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
$lines = [System.Collections.Generic.List[string]]::new()
[IO.File]::ReadAllLines($path) | ForEach-Object { $lines.Add($_) }
$begin = '" + begin + @"'
$end = '" + end + @"'
if ($lines.Contains($begin) -or $lines.Contains($end)) { throw 'Этот домен уже имеет блокировку Assistant.' }
$lines.Add($begin)
$lines.Add('0.0.0.0 " + domain + @"')
$lines.Add(':: " + domain + @"')
$lines.Add($end)
[IO.File]::WriteAllLines($path, $lines, [Text.UTF8Encoding]::new($false))
$verify = [IO.File]::ReadAllLines($path)
if ($verify -notcontains $begin -or $verify -notcontains $end -or
    $verify -notcontains '0.0.0.0 " + domain + @"' -or $verify -notcontains ':: " + domain + @"') {
    throw 'Блокировка домена не прошла проверку hosts-файла.'
}
";
        return RunElevatedPowerShellAsync(script);
    }

    public Task UnblockDomainAsync(string domain)
    {
        ValidateDomainName(domain);
        domain = domain.ToLowerInvariant();
        var begin = "# Assistant BEGIN " + domain;
        var end = "# Assistant END " + domain;
        var script = @"
$path = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
$lines = [System.Collections.Generic.List[string]]::new()
[IO.File]::ReadAllLines($path) | ForEach-Object { $lines.Add($_) }
$start = $lines.IndexOf('" + begin + @"')
$finish = $lines.IndexOf('" + end + @"')
if ($start -lt 0 -or $finish -le $start) { throw 'Управляемая Assistant блокировка этого домена не найдена.' }
if ($lines.LastIndexOf('" + begin + @"') -ne $start -or $lines.LastIndexOf('" + end + @"') -ne $finish) {
    throw 'Найдены неоднозначные маркеры. Файл hosts не изменён.'
}
$lines.RemoveRange($start, $finish - $start + 1)
[IO.File]::WriteAllLines($path, $lines, [Text.UTF8Encoding]::new($false))
$verify = [IO.File]::ReadAllLines($path)
if ($verify -contains '" + begin + @"' -or $verify -contains '" + end + @"') {
    throw 'Удаление блокировки не прошло проверку hosts-файла.'
}
";
        return RunElevatedPowerShellAsync(script);
    }


    private const string DisallowRunPolicyPath = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";
    private const string DisallowRunSubKeyName = "DisallowRun";
    private const string AssistantDisallowRunMarker = "AssistantDisallowRunCreated";
    private const string AssistantDisallowRunPrefix = "Assistant_";

    private static readonly HashSet<string> ProtectedBlockedProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "assistant.exe", "explorer.exe", "system", "system idle process", "idle", "dwm.exe",
        "csrss.exe", "wininit.exe", "services.exe", "lsass.exe", "winlogon.exe", "smss.exe",
        "svchost.exe", "taskmgr.exe", "cmd.exe", "powershell.exe", "pwsh.exe", "regedit.exe",
        "mmc.exe", "conhost.exe", "userinit.exe", "logonui.exe", "sihost.exe",
        "startmenuexperiencehost.exe", "shellexperiencehost.exe", "runtimebroker.exe",
        "searchhost.exe", "applicationframehost.exe", "fontdrvhost.exe", "spoolsv.exe"
    };

    public Task<IReadOnlyList<string>> ReadAssistantBlockedProcessesAsync() => Task.Run<IReadOnlyList<string>>(() =>
    {
        using var parent = Registry.CurrentUser.OpenSubKey(DisallowRunPolicyPath, writable: false);
        using var rules = parent?.OpenSubKey(DisallowRunSubKeyName, writable: false);
        if (rules is null)
            return Array.Empty<string>();

        var result = new List<string>();
        foreach (var valueName in rules.GetValueNames().Where(name => name.StartsWith(AssistantDisallowRunPrefix, StringComparison.OrdinalIgnoreCase)))
        {
            if (rules.GetValueKind(valueName) != RegistryValueKind.String ||
                rules.GetValue(valueName) is not string processName ||
                !Regex.IsMatch(processName, @"^[A-Za-z0-9][A-Za-z0-9._-]{0,126}\.exe$", RegexOptions.IgnoreCase))
                throw new InvalidOperationException("Одна из записей блокировки Assistant имеет неизвестный формат.");
            result.Add(processName.ToLowerInvariant());
        }

        return result.OrderBy(name => name, StringComparer.Ordinal).ToArray();
    });

    public async Task SetAssistantBlockedProcessesAsync(string input)
    {
        var requested = Regex.Split(input ?? string.Empty, @"[,;\s]+")
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim().ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();

        foreach (var processName in requested)
        {
            if (!Regex.IsMatch(processName, @"^[a-z0-9][a-z0-9._-]{0,126}\.exe$", RegexOptions.IgnoreCase))
                throw new ArgumentException("Указывайте только имена файлов вида application.exe без пути.", nameof(input));
            if (ProtectedBlockedProcessNames.Contains(processName))
                throw new ArgumentException("Запрещено блокировать системный процесс или компонент Assistant: " + processName, nameof(input));
        }

        await Task.Run(() =>
        {
            using var parent = Registry.CurrentUser.CreateSubKey(DisallowRunPolicyPath, writable: true)
                ?? throw new InvalidOperationException("Не удалось открыть пользовательскую политику Проводника.");
            var policyValue = parent.GetValue(DisallowRunSubKeyName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            var markerValue = parent.GetValue(AssistantDisallowRunMarker, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            var createdPolicy = markerValue is int marker && marker == 1;

            if (requested.Length > 0)
            {
                if (policyValue is null)
                {
                    parent.SetValue(DisallowRunSubKeyName, 1, RegistryValueKind.DWord);
                    parent.SetValue(AssistantDisallowRunMarker, 1, RegistryValueKind.DWord);
                    createdPolicy = true;
                }
                else if (parent.GetValueKind(DisallowRunSubKeyName) != RegistryValueKind.DWord ||
                         policyValue is not int enabled || enabled != 1)
                {
                    throw new InvalidOperationException("В Windows уже задана другая политика DisallowRun. Assistant не будет перезаписывать её.");
                }
            }

            using var rules = parent.CreateSubKey(DisallowRunSubKeyName, writable: true);
            if (rules is null)
                throw new InvalidOperationException("Не удалось открыть список DisallowRun.");

            var previous = rules.GetValueNames()
                .Where(name => name.StartsWith(AssistantDisallowRunPrefix, StringComparison.OrdinalIgnoreCase))
                .ToDictionary(name => name, name => Convert.ToString(rules.GetValue(name)) ?? string.Empty, StringComparer.OrdinalIgnoreCase);

            try
            {
                foreach (var name in previous.Keys)
                    rules.DeleteValue(name, throwOnMissingValue: false);

                for (var index = 0; index < requested.Length; index++)
                    rules.SetValue(AssistantDisallowRunPrefix + (index + 1).ToString("D3"), requested[index], RegistryValueKind.String);
            }
            catch
            {
                foreach (var name in rules.GetValueNames()
                    .Where(name => name.StartsWith(AssistantDisallowRunPrefix, StringComparison.OrdinalIgnoreCase)).ToArray())
                    rules.DeleteValue(name, throwOnMissingValue: false);
                foreach (var entry in previous)
                    rules.SetValue(entry.Key, entry.Value, RegistryValueKind.String);
                throw;
            }

            if (requested.Length == 0)
            {
                var remaining = rules.GetValueNames().Length;
                if (remaining == 0 && createdPolicy)
                {
                    parent.DeleteValue(DisallowRunSubKeyName, throwOnMissingValue: false);
                    parent.DeleteValue(AssistantDisallowRunMarker, throwOnMissingValue: false);
                }
            }
        });

        var actual = await ReadAssistantBlockedProcessesAsync();
        if (!actual.OrderBy(value => value, StringComparer.Ordinal).SequenceEqual(requested, StringComparer.Ordinal))
            throw new InvalidOperationException("Список блокировки не совпадает с фактическими записями реестра.");
    }

    public Task<IReadOnlyList<TaskManagerProcessSnapshot>> ReadTaskManagerProcessesAsync()
    {
        return Task.Run<IReadOnlyList<TaskManagerProcessSnapshot>>(() =>
        {
            var result = new List<TaskManagerProcessSnapshot>();

            foreach (var process in Process.GetProcesses())
            {
                try
                {
                    var processId = process.Id;
                    var name = process.ProcessName;
                    long memoryBytes = 0;
                    TimeSpan? cpuTime = null;
                    bool? isResponding = null;
                    var sessionId = -1;

                    try { memoryBytes = process.WorkingSet64; }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }

                    try { cpuTime = process.TotalProcessorTime; }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }

                    try { sessionId = process.SessionId; }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }

                    try
                    {
                        isResponding = process.MainWindowHandle == IntPtr.Zero || process.Responding;
                    }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }

                    var canTerminate = processId > 4 &&
                        processId != Environment.ProcessId &&
                        !TaskManagerProtectedProcessNames.Contains(name);

                    result.Add(new TaskManagerProcessSnapshot(
                        processId, name, memoryBytes, cpuTime, canTerminate, isResponding,
                        sessionId == 0 || TaskManagerHiddenByDefaultProcessNames.Contains(name)));
                }
                catch (InvalidOperationException)
                {
                    // A process can exit while the snapshot is being collected.
                }
                catch (Win32Exception)
                {
                    // Some protected processes intentionally deny inspection.
                }
                finally
                {
                    process.Dispose();
                }
            }

            return result
                .OrderByDescending(process => process.MemoryBytes)
                .ThenBy(process => process.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        });
    }

    public async Task TerminateTaskManagerProcessAsync(int processId, string expectedProcessName)
    {
        if (processId <= 4 || processId == Environment.ProcessId)
            throw new InvalidOperationException("Завершение системного процесса или самого Assistant запрещено.");
        if (string.IsNullOrWhiteSpace(expectedProcessName))
            throw new ArgumentException("Не задано ожидаемое имя процесса.", nameof(expectedProcessName));

        using var process = Process.GetProcessById(processId);
        if (process.HasExited)
            return;

        var currentProcessName = process.ProcessName;
        if (!string.Equals(currentProcessName, expectedProcessName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Процесс с выбранным PID уже изменился. Обновите список и повторите действие.");

        if (TaskManagerProtectedProcessNames.Contains(currentProcessName))
            throw new InvalidOperationException("Этот системный или оболочечный процесс защищён от завершения.");

        process.Kill(entireProcessTree: false);
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));

        if (!process.HasExited)
            throw new InvalidOperationException("Windows не подтвердила завершение процесса.");
    }

    public Task RemoveUwpAppAsync(string packageName)
    {
        if (!Regex.IsMatch(packageName, "^[A-Za-z0-9._-]+$"))
            throw new ArgumentException("Некорректное имя UWP-пакета.", nameof(packageName));

        var script = $@"
$packages = @(Get-AppxPackage -Name '{packageName}' -ErrorAction Stop |
    Where-Object {{ $_.Name -eq '{packageName}' }})
if ($packages.Count -eq 0) {{
    throw 'Установленный пакет не найден для текущего пользователя.'
}}
foreach ($package in $packages) {{
    Remove-AppxPackage -Package $package.PackageFullName -ErrorAction Stop
}}
$remaining = @(Get-AppxPackage -Name '{packageName}' -ErrorAction Stop |
    Where-Object {{ $_.Name -eq '{packageName}' }})
if ($remaining.Count -gt 0) {{
    throw ('Пакет не удалён для текущего пользователя. Осталось экземпляров: ' + $remaining.Count)
}}";
        // Run in the interactive user's context: an elevated UAC credential prompt can switch HKCU
        // and the AppX package registration to a different administrator account.
        return RunPowerShellAsync(script);
    }

    public Task<bool> IsOneDriveClientInstalledAsync() => Task.Run(() =>
    {
        var localRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "OneDrive");
        var paths = new[]
        {
            Path.Combine(localRoot, "OneDrive.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft OneDrive", "OneDrive.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft OneDrive", "OneDrive.exe")
        };
        if (paths.Any(File.Exists))
            return true;
        try
        {
            return Directory.Exists(localRoot) &&
                Directory.EnumerateFiles(localRoot, "OneDrive.exe", SearchOption.AllDirectories).Any();
        }
        catch
        {
            return false;
        }
    });

    public async Task UninstallOneDriveAsync()
    {
        await RunElevatedPowerShellAsync(@"
$setupCandidates = @(
    (Join-Path $env:SystemRoot 'SysWOW64\OneDriveSetup.exe'),
    (Join-Path $env:SystemRoot 'System32\OneDriveSetup.exe'),
    (Join-Path $env:LocalAppData 'Microsoft\OneDrive\Update\OneDriveSetup.exe')
)
$setup = $setupCandidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $setup) {
    throw 'Не найден OneDriveSetup.exe. Клиент OneDrive не удалён.'
}
Stop-Process -Name OneDrive -Force -ErrorAction SilentlyContinue
$process = Start-Process -FilePath $setup -ArgumentList '/uninstall' -Wait -PassThru -ErrorAction Stop
if ($process.ExitCode -ne 0) {
    throw ('Удаление OneDrive завершилось с кодом ' + $process.ExitCode)
}
Start-Sleep -Seconds 2
if (Get-Process -Name OneDrive -ErrorAction SilentlyContinue) {
    throw 'Процесс OneDrive всё ещё работает после удаления.'
}
");
        if (await IsOneDriveClientInstalledAsync())
            throw new InvalidOperationException("OneDriveSetup завершился, но исполняемый файл OneDrive.exe остался. Папка синхронизации не удалялась.");
    }


    public Task ScheduleShutdownAsync(int seconds, bool restart)
    {
        if (seconds < 60 || seconds > 7 * 24 * 60 * 60)
            throw new ArgumentOutOfRangeException(nameof(seconds), "Таймер должен быть в диапазоне от 1 минуты до 7 дней.");

        return RunShutdownCommandAsync(false, restart ? "/r" : "/s", "/t", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "/c", "Запланированное действие Assistant");
    }

    public Task CancelScheduledShutdownAsync() => RunShutdownCommandAsync(true, "/a");

    private static async Task RunShutdownCommandAsync(bool ignoreNoPendingShutdown, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "shutdown.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Не удалось запустить системную команду shutdown.exe.");

        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await outputTask;
        var error = await errorTask;

        if (process.ExitCode == 1116 && ignoreNoPendingShutdown)
            return;

        if (process.ExitCode != 0)
        {
            var details = string.Join(" ", new[] { error, output }.Where(value => !string.IsNullOrWhiteSpace(value))).Trim();
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(details)
                ? $"Команда Windows завершилась с кодом {process.ExitCode}."
                : details);
        }
    }

    private static async Task<string> RunPowerShellAsync(string script)
    {
        script = "$ErrorActionPreference = 'Stop'; " + script;
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Не удалось запустить PowerShell.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await outputTask;
        var error = await errorTask;

        if (process.ExitCode != 0)
        {
            var cleanError = error;
            var clixmlError = Regex.Match(
                cleanError,
                @"<S S=""Error"">(?<message>.*?)</S>",
                RegexOptions.IgnoreCase | RegexOptions.Singleline);

            if (clixmlError.Success)
            {
                cleanError = System.Net.WebUtility.HtmlDecode(clixmlError.Groups["message"].Value);
            }
            else
            {
                var clixmlStart = cleanError.IndexOf("#< CLIXML", StringComparison.OrdinalIgnoreCase);
                if (clixmlStart >= 0)
                    cleanError = cleanError[..clixmlStart];

                cleanError = cleanError.Trim();
            }

            var firstLine = cleanError.Split(new[] { "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(line => !string.IsNullOrWhiteSpace(line));
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(firstLine)
                ? "Команда PowerShell не выполнена. Проверьте права администратора и доступность компонента Windows."
                : firstLine.Trim());
        }

        return output;
    }

    private static async Task RunElevatedPowerShellAsync(string script)
    {
        script = "$ErrorActionPreference = 'Stop'; " + script +
            "; if ($LASTEXITCODE -ne $null -and $LASTEXITCODE -ne 0) { exit $LASTEXITCODE }";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden
        };

        try
        {
            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Не удалось запустить процесс с правами администратора.");
            await process.WaitForExitAsync();
            if (process.ExitCode is 3010 or 1641)
                throw new WindowsRestartRequiredException(process.ExitCode);
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Операция завершилась с кодом {process.ExitCode}.");
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            throw new OperationCanceledException("Запрос прав администратора был отменён.");
        }
    }
    private static async Task<string> RunElevatedPowerShellWithOutputAsync(string script)
    {
        var outputPath = Path.Combine(Path.GetTempPath(), $"assistant-bcd-{Guid.NewGuid():N}.txt");
        var escapedOutputPath = outputPath.Replace("'", "''");
        script = "$ErrorActionPreference = 'Stop'; $captured = & { " + script +
            " }; $captured | Out-File -LiteralPath '" + escapedOutputPath + "' -Encoding Unicode -Force";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden
        };

        try
        {
            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Не удалось запустить процесс с правами администратора.");
            await process.WaitForExitAsync();
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Операция завершилась с кодом {process.ExitCode}.");
            if (!File.Exists(outputPath))
                throw new InvalidOperationException("Не удалось получить подтверждение от BCDEdit.");

            return await File.ReadAllTextAsync(outputPath, Encoding.Unicode);
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            throw new OperationCanceledException("Запрос прав администратора был отменён.");
        }
        finally
        {
            try
            {
                if (File.Exists(outputPath))
                    File.Delete(outputPath);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public Task UninstallMicrosoftEdgeAsync()
    {
        var script = @"
$programFilesX86 = [Environment]::GetEnvironmentVariable('ProgramFiles(x86)')
$roots = @()
if ($programFilesX86) { $roots += Join-Path $programFilesX86 'Microsoft\Edge\Application' }
if ($env:ProgramFiles) { $roots += Join-Path $env:ProgramFiles 'Microsoft\Edge\Application' }
if ($env:LOCALAPPDATA) { $roots += Join-Path $env:LOCALAPPDATA 'Microsoft\Edge\Application' }
$roots = @($roots | Where-Object { Test-Path -LiteralPath $_ -ErrorAction Stop } | Select-Object -Unique)
$installations = @()
foreach ($root in $roots) {
    $versions = @(Get-ChildItem -LiteralPath $root -Directory -ErrorAction Stop |
        Sort-Object { try { [version]$_.Name } catch { [version]'0.0' } } -Descending)
    foreach ($version in $versions) {
        $setup = Join-Path $version.FullName 'Installer\setup.exe'
        if (Test-Path -LiteralPath $setup -ErrorAction Stop) {
            $systemLevel = $root -like (Join-Path $env:ProgramFiles '*') -or
                ($programFilesX86 -and $root -like (Join-Path $programFilesX86 '*'))
            $installations += [pscustomobject]@{ Root = $root; Setup = $setup; SystemLevel = [bool]$systemLevel }
            break
        }
    }
}
if ($installations.Count -eq 0) { throw 'Не найден штатный установщик Microsoft Edge. Удаление невозможно.' }
foreach ($install in $installations) {
    $arguments = @('--uninstall', '--msedge', '--force-uninstall', '--verbose-logging')
    if ($install.SystemLevel) { $arguments += '--system-level' } else { $arguments += '--user-level' }
    $process = Start-Process -FilePath $install.Setup -ArgumentList $arguments -Wait -PassThru -WindowStyle Hidden
    if ($process.ExitCode -ne 0) { throw ('Деинсталлятор Edge завершился с кодом ' + $process.ExitCode) }
}
Start-Sleep -Seconds 2
$remaining = @()
foreach ($root in $roots) {
    $versionDirectories = @(Get-ChildItem -LiteralPath $root -Directory -ErrorAction Stop)
    foreach ($versionDirectory in $versionDirectories) {
        $browser = Join-Path $versionDirectory.FullName 'msedge.exe'
        if (Test-Path -LiteralPath $browser -ErrorAction Stop) { $remaining += $browser }
    }
}
if ($remaining.Count -gt 0) { throw ('Браузер Edge всё ещё присутствует: ' + ($remaining -join '; ') + '. Возможно, удаление запрещено версией Windows или политикой организации.') }
";
        return RunElevatedPowerShellAsync(script);
    }

    public Task SetLegacyBootMenuAsync(bool enabled)
    {
        var desired = enabled ? "Legacy" : "Standard";
        var script = "$desired = '" + desired + "';\n" + @"
$current = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($current -join ' ')) }
$currentText = $current -join [Environment]::NewLine
$match = [regex]::Match($currentText, '(?im)^\s*bootmenupolicy\s+(\S+)')
$hadValue = $match.Success
$previous = if ($hadValue) { $match.Groups[1].Value } else { $null }
try {
    & bcdedit.exe /set '{current}' bootmenupolicy $desired
    if ($LASTEXITCODE -ne 0) { throw 'BCDEdit не применил bootmenupolicy.' }
    $verify = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD: ' + ($verify -join ' ')) }
    $verifyText = $verify -join [Environment]::NewLine
    if ($verifyText -notmatch ('(?im)^\s*bootmenupolicy\s+' + [regex]::Escape($desired) + '\s*$')) {
        throw 'Новое значение bootmenupolicy не подтверждено.'
    }
}
catch {
    $applyError = $_.Exception.Message
    if ($hadValue) {
        & bcdedit.exe /set '{current}' bootmenupolicy $previous
        if ($LASTEXITCODE -ne 0) { throw ($applyError + ' Откат прежнего bootmenupolicy также завершился ошибкой.') }
    } else {
        & bcdedit.exe /deletevalue '{current}' bootmenupolicy
        if ($LASTEXITCODE -notin @(0, 1)) { throw ($applyError + ' Не удалось удалить параметр при откате.') }
    }
    $restored = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw ($applyError + ' Не удалось проверить откат BCD.') }
    $restoredText = $restored -join [Environment]::NewLine
    $restoredMatch = [regex]::Match($restoredText, '(?im)^\s*bootmenupolicy\s+(\S+)')
    if ($hadValue -and (-not $restoredMatch.Success -or $restoredMatch.Groups[1].Value -ne $previous)) {
        throw ($applyError + ' Прежнее значение BCD не восстановлено.')
    }
    if (-not $hadValue -and $restoredMatch.Success) {
        throw ($applyError + ' Параметр BCD остался после отката.')
    }
    throw ('Операция отменена; прежнее состояние BCD восстановлено. Причина: ' + $applyError)
}
";
        return RunElevatedPowerShellAsync(script);
    }


}) } | Select-Object -First 1
            $restoredValue = $null
            if ($line -and $line -match ('^\s*' + [regex]::Escape($element) + '\s+(.+?)\s*
    {
        const string script = """
$globalOutput = & bcdedit.exe /enum {globalsettings} 2>&1
if ($LASTEXITCODE -ne 0) { throw ($globalOutput -join [Environment]::NewLine) }
$currentOutput = & bcdedit.exe /enum {current} 2>&1
if ($LASTEXITCODE -ne 0) { throw ($currentOutput -join [Environment]::NewLine) }
$elements = @('custom:16000069', 'nobootuxprogress', 'quietboot')
$enabled = $false
foreach ($line in @($globalOutput) + @($currentOutput)) {
    $parts = @($line.Trim() -split ' +')
    if ($parts.Count -ge 2 -and $parts[0] -in $elements) {
        if ($parts[-1] -notin @('No', 'Off', '0', 'False')) { $enabled = $true }
    }
}
if ($enabled) { 'True' } else { 'False' }
""";
        return ParseBooleanOutput(await RunElevatedPowerShellWithOutputAsync(script), "параметр загрузки Windows");
    }

    public async Task<bool> SetBootAnimationDisabledAsync(bool disabled)
    {
        var script = BuildBootBcdTransactionScript(disabled,
            ("{globalsettings}", "custom:16000069",
                new[] { "custom:16000069", "nobootuxprogress", "quietboot" }),
            ("{current}", "quietboot", new[] { "quietboot" }));
        var actual = await RunElevatedPowerShellWithOutputAsync(script);
        return ParseBooleanOutput(actual, "проверка параметра загрузки Windows");
    }

    public async Task<bool> GetVerboseStatusEnabledAsync()
    {
        const string script = @"
$path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System'
$value = $null
if (Test-Path -LiteralPath $path -ErrorAction Stop) {
    $key = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($key.GetValueNames() -contains 'VerboseStatus') { $value = $key.GetValue('VerboseStatus') }
}
if ($null -eq $value) { 'False' }
elseif ($value -is [int] -and $value -in @(0, 1)) { $value -eq 1 }
else { throw 'Некорректное значение VerboseStatus.' }
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "подробные системные сообщения");
    }

    public Task SetVerboseStatusEnabledAsync(bool enabled)
    {
        const string path = @"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
        var script = enabled
            ? $"New-Item -Path '{path}' -Force | Out-Null; New-ItemProperty -Path '{path}' -Name VerboseStatus -PropertyType DWord -Value 1 -Force | Out-Null"
            : $"if (Test-Path -LiteralPath '{path}' -ErrorAction Stop) {{ $key = Get-Item -LiteralPath '{path}' -ErrorAction Stop; if ($key.GetValueNames() -contains 'VerboseStatus') {{ Remove-ItemProperty -LiteralPath '{path}' -Name VerboseStatus -ErrorAction Stop }} }}";
        return RunElevatedPowerShellAsync(script);
    }

    private static void NotifyPersonalizationChanged()
    {
        SendMessageTimeout(new IntPtr(0xFFFF), 0x001A, UIntPtr.Zero, "ImmersiveColorSet", 0x0002, 5000, out _);
    }

    public Task<bool> GetTelemetryRestrictedAsync()
    {
        var requirements = new (string Path, string Name, int Value)[]
        {
            (@"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "AllowTelemetry", 0),
            (@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "AllowTelemetry", 0),
            (@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "MaxTelemetryAllowed", 0),
            (@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "DoNotShowFeedbackNotifications", 1),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "AITEnable", 0),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "AllowTelemetry", 0),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisableEngine", 1),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisableInventory", 1),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisablePCA", 1),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisableUAR", 1)
        };

        foreach (var requirement in requirements)
        {
            using var key = Registry.LocalMachine.OpenSubKey(requirement.Path, writable: false);
            var raw = key?.GetValue(requirement.Name);
            if (raw is null)
                return Task.FromResult(false);
            if (raw is not int value)
                throw new InvalidOperationException("Windows вернула некорректное значение политики " + requirement.Name + ".");
            if (value != requirement.Value)
                return Task.FromResult(false);
        }

        return Task.FromResult(true);
    }

    public async Task SetTelemetryRestrictedAsync(bool restricted)
    {
        var script = "$restricted = " + (restricted ? "$true" : "$false") + @"
$items = @(
    @{ Path = 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Policies\DataCollection'; Name = 'AllowTelemetry'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection'; Name = 'AllowTelemetry'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection'; Name = 'MaxTelemetryAllowed'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection'; Name = 'DoNotShowFeedbackNotifications'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'AITEnable'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'AllowTelemetry'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisableEngine'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisableInventory'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisablePCA'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisableUAR'; Value = 1 }
)
foreach ($item in $items) {
    New-Item -Path $item.Path -Force -ErrorAction Stop | Out-Null
    $value = if ($restricted) { $item.Value } else { 1 - $item.Value }
    New-ItemProperty -Path $item.Path -Name $item.Name -PropertyType DWord -Value $value -Force -ErrorAction Stop | Out-Null
}
";
        await RunElevatedPowerShellAsync(script);
        if (await GetTelemetryRestrictedAsync() != restricted)
            throw new InvalidOperationException("Windows не подтвердила изменение полного набора политик телеметрии.");
    }

    public Task<bool> GetBingSearchDisabledAsync()
    {
        using var key = Registry.CurrentUser.OpenSubKey(
            @"Software\Policies\Microsoft\Windows\Explorer",
            writable: false);
        var value = key?.GetValue("DisableSearchBoxSuggestions");
        if (value is null)
            return Task.FromResult(false);
        if (value is not int number || number is not (0 or 1))
            throw new InvalidOperationException("В реестре сохранено некорректное значение Bing Search.");

        return Task.FromResult(number == 1);
    }

    public Task<bool> GetTaskViewAndWidgetsHiddenAsync()
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
        using var key = Registry.CurrentUser.OpenSubKey(path, writable: false);
        var taskView = key?.GetValue("ShowTaskViewButton", 1) ?? 1;
        var widgets = key?.GetValue("TaskbarDa", 1) ?? 1;
        var chat = key?.GetValue("TaskbarMn", 1) ?? 1;

        if (taskView is not int taskViewValue || taskViewValue is not (0 or 1) ||
            widgets is not int widgetsValue || widgetsValue is not (0 or 1) ||
            chat is not int chatValue || chatValue is not (0 or 1))
            throw new InvalidOperationException("Windows вернула некорректное состояние кнопок панели задач.");

        return Task.FromResult(taskViewValue == 0 && widgetsValue == 0 && chatValue == 0);
    }

    public Task SetTaskViewAndWidgetsHiddenAsync(bool hidden)
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
        using var key = Registry.CurrentUser.CreateSubKey(path, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть настройки панели задач.");
        var value = hidden ? 0 : 1;
        key.SetValue("ShowTaskViewButton", value, RegistryValueKind.DWord);
        key.SetValue("TaskbarDa", value, RegistryValueKind.DWord);
        key.SetValue("TaskbarMn", value, RegistryValueKind.DWord);
        return Task.CompletedTask;
    }

    public Task<bool> GetSearchAdsDisabledAsync()
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\SearchSettings";
        using var key = Registry.CurrentUser.OpenSubKey(path, writable: false);
        var value = key?.GetValue("IsDynamicSearchBoxEnabled", 1) ?? 1;
        if (value is not int number || number is not (0 or 1))
            throw new InvalidOperationException("Windows вернула некорректное состояние рекламы в поиске.");
        return Task.FromResult(number == 0);
    }

    public Task SetSearchAdsDisabledAsync(bool disabled)
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\SearchSettings";
        using var key = Registry.CurrentUser.CreateSubKey(path, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть настройки поиска Windows.");
        key.SetValue("IsDynamicSearchBoxEnabled", disabled ? 0 : 1, RegistryValueKind.DWord);
        return Task.CompletedTask;
    }

    public Task<bool> GetClipboardHistoryEnabledAsync()
    {
        const string path = @"Software\Microsoft\Clipboard";
        using var key = Registry.CurrentUser.OpenSubKey(path, writable: false);
        var value = key?.GetValue("EnableClipboardHistory", 0) ?? 0;
        if (value is not int number || number is not (0 or 1))
            throw new InvalidOperationException("Windows вернула некорректное состояние истории буфера обмена.");
        return Task.FromResult(number == 1);
    }

    public Task SetClipboardHistoryEnabledAsync(bool enabled)
    {
        const string path = @"Software\Microsoft\Clipboard";
        using var key = Registry.CurrentUser.CreateSubKey(path, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть настройки буфера обмена.");
        key.SetValue("EnableClipboardHistory", enabled ? 1 : 0, RegistryValueKind.DWord);
        return Task.CompletedTask;
    }

    public Task SetBingSearchDisabledAsync(bool disabled)
    {
        const string keyPath = @"HKCU\Software\Policies\Microsoft\Windows\Explorer";
        var script = disabled
            ? $"& reg.exe add '{keyPath}' /v DisableSearchBoxSuggestions /t REG_DWORD /d 1 /f; if ($LASTEXITCODE -ne 0) {{ exit $LASTEXITCODE }}"
            : $"& reg.exe query '{keyPath}' /v DisableSearchBoxSuggestions *> $null; if ($LASTEXITCODE -eq 0) {{ & reg.exe delete '{keyPath}' /v DisableSearchBoxSuggestions /f; if ($LASTEXITCODE -ne 0) {{ exit $LASTEXITCODE }} }}";
        return RunPowerShellAsync(script);
    }

    public async Task<bool> GetChkdskTimeoutIs60Async()
    {
        const string script = @"
$path = 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager'
$value = $null
if (Test-Path -LiteralPath $path -ErrorAction Stop) {
    $key = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($key.GetValueNames() -contains 'AutoChkTimeOut') { $value = $key.GetValue('AutoChkTimeOut') }
}
if ($null -eq $value) { 'False' }
elseif ($value -is [int] -and $value -ge 0 -and $value -le 600) { $value -eq 60 }
else { throw 'Некорректное значение AutoChkTimeOut.' }
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "таймаут CHKDSK");
    }

    public Task SetChkdskTimeoutIs60Async(bool enabled)
    {
        const string path = "HKLM:\\SYSTEM\\CurrentControlSet\\Control\\Session Manager";
        var script = enabled
            ? $"New-Item -Path '{path}' -Force | Out-Null; New-ItemProperty -Path '{path}' -Name AutoChkTimeOut -PropertyType DWord -Value 60 -Force | Out-Null"
            : $"if (Test-Path -LiteralPath '{path}' -ErrorAction Stop) {{ $key = Get-Item -LiteralPath '{path}' -ErrorAction Stop; if ($key.GetValueNames() -contains 'AutoChkTimeOut') {{ Remove-ItemProperty -LiteralPath '{path}' -Name AutoChkTimeOut -ErrorAction Stop }} }}";
        return RunElevatedPowerShellAsync(script);
    }

    public async Task<bool> GetStickyKeysEnabledAsync()
    {
        const string script = @"
$path = 'HKCU:\Control Panel\Accessibility\StickyKeys'
$flags = $null
if (Test-Path -LiteralPath $path -ErrorAction Stop) {
    $key = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($key.GetValueNames() -contains 'Flags') { $flags = $key.GetValue('Flags') }
}
if ($null -eq $flags) { 'False' }
elseif ($flags -is [string]) {
    $parsedFlags = 0
    if (-not [int]::TryParse($flags, [ref]$parsedFlags) -or $parsedFlags -lt 0 -or $parsedFlags -gt 65535) {
        throw 'Некорректное значение Flags для залипания клавиш.'
    }
    ($parsedFlags -band 1) -eq 1
} else { throw 'Некорректный тип Flags для залипания клавиш.' }
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "залипание клавиш");
    }

    public Task SetStickyKeysEnabledAsync(bool enabled)
    {
        var flags = enabled ? "511" : "506";
        var script = $"New-Item -Path 'HKCU:\\Control Panel\\Accessibility\\StickyKeys' -Force | Out-Null; New-ItemProperty -Path 'HKCU:\\Control Panel\\Accessibility\\StickyKeys' -Name Flags -PropertyType String -Value '{flags}' -Force | Out-Null";
        return RunPowerShellAsync(script);
    }

    public async Task<bool> GetHibernationEnabledAsync()
    {
        const string script = @"
$path = 'HKLM:\SYSTEM\CurrentControlSet\Control\Power'
$value = $null
if (Test-Path -LiteralPath $path -ErrorAction Stop) {
    $key = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($key.GetValueNames() -contains 'HibernateEnabled') { $value = $key.GetValue('HibernateEnabled') }
}
if ($null -eq $value) { 'False' }
elseif ($value -is [int] -and $value -in @(0, 1)) { $value -eq 1 }
else { throw 'Windows вернула некорректное значение HibernateEnabled.' }
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "гибернация");
    }

    public Task SetHibernationEnabledAsync(bool enabled) =>
        RunElevatedPowerShellAsync(enabled ? "powercfg.exe /hibernate on" : "powercfg.exe /hibernate off");

    public async Task RestartExplorerAsync()
    {
        var currentSession = Process.GetCurrentProcess().SessionId;

        static bool HasExplorerInSession(int sessionId)
        {
            var found = false;
            foreach (var process in Process.GetProcessesByName("explorer"))
            {
                try
                {
                    if (!process.HasExited && process.SessionId == sessionId)
                        found = true;
                }
                catch
                {
                }
                finally
                {
                    process.Dispose();
                }
            }
            return found;
        }

        var processes = Process.GetProcessesByName("explorer");
        foreach (var process in processes)
        {
            var shouldStop = false;
            try
            {
                shouldStop = !process.HasExited && process.SessionId == currentSession;
            }
            catch
            {
                shouldStop = false;
            }
            try
            {
                if (!shouldStop)
                    continue;
                process.Kill();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException("Не удалось корректно завершить Проводник. Перезапуск отменён: " + exception.Message, exception);
            }
            finally
            {
                process.Dispose();
            }
        }

        await Task.Delay(1500);
        if (!HasExplorerInSession(currentSession))
        {
            var explorerPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            if (!File.Exists(explorerPath))
                throw new FileNotFoundException("Не найден файл explorer.exe.", explorerPath);
            Process.Start(new ProcessStartInfo(explorerPath) { UseShellExecute = true });
        }

        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (HasExplorerInSession(currentSession))
                return;
            await Task.Delay(500);
        }
        throw new InvalidOperationException("Проводник не запустился после перезапуска. Запустите explorer.exe вручную.");
    }

    public Task RunSfcAsync() => RunElevatedPowerShellAsync("sfc.exe /scannow");

    public Task RunDismRestoreHealthAsync() => RunElevatedPowerShellAsync(
        "dism.exe /Online /Cleanup-Image /RestoreHealth");

    public async Task CleanupUserTempAsync()
    {
        const string script = @"
$tempPath = [System.IO.Path]::GetTempPath()
if (-not (Test-Path -LiteralPath $tempPath -PathType Container -ErrorAction Stop)) {
    throw 'Папка TEMP недоступна.'
}

$failures = [System.Collections.Generic.List[string]]::new()
$items = Get-ChildItem -LiteralPath $tempPath -Force -ErrorAction Stop
foreach ($item in $items) {
    try {
        Remove-Item -LiteralPath $item.FullName -Recurse -Force -ErrorAction Stop
    }
    catch {
        $failures.Add(('{0}: {1}' -f $item.Name, $_.Exception.Message))
    }
}

if ($failures.Count -gt 0) {
    $details = ($failures | Select-Object -First 5) -join '; '
    throw ('Не удалось удалить {0} объект(ов) TEMP. {1}' -f $failures.Count, $details)
}
";
        await RunPowerShellAsync(script);
    }


    private static string PipCacheDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "pip", "Cache");

    private static string ThumbnailCacheDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Windows", "Explorer");

    private static bool DirectoryExistsStrict(string directory)
    {
        try
        {
            var attributes = File.GetAttributes(directory);
            if ((attributes & FileAttributes.Directory) == 0)
                throw new IOException("Ожидался каталог: " + directory);
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static Task<long> GetDirectorySizeAsync(string directory, string searchPattern = "*") => Task.Run(() =>
    {
        if (!DirectoryExistsStrict(directory))
            return 0L;

        long total = 0;
        foreach (var file in Directory.EnumerateFiles(directory, searchPattern, SearchOption.AllDirectories))
            total = checked(total + new FileInfo(file).Length);
        return total;
    });

    public Task<long> GetPipCacheSizeAsync() => GetDirectorySizeAsync(PipCacheDirectory);

    public Task<long> GetThumbnailCacheSizeAsync() => GetDirectorySizeAsync(ThumbnailCacheDirectory, "thumbcache*.db");

    private static Task CleanDirectoryContentsAsync(string directory, string searchPattern = "*") => Task.Run(() =>
    {
        if (!DirectoryExistsStrict(directory))
            return;

        var failures = new List<string>();
        var files = Directory.EnumerateFiles(directory, searchPattern, SearchOption.AllDirectories).ToArray();
        foreach (var file in files)
        {
            try { File.Delete(file); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failures.Add(Path.GetFileName(file) + ": " + exception.Message);
            }
        }

        if (searchPattern == "*")
        {
            var subdirectories = Directory.EnumerateDirectories(directory, "*", SearchOption.AllDirectories)
                .OrderByDescending(path => path.Length).ToArray();
            foreach (var subdirectory in subdirectories)
            {
                try { Directory.Delete(subdirectory, false); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    failures.Add(Path.GetFileName(subdirectory) + ": " + exception.Message);
                }
            }
        }

        if (failures.Count > 0)
            throw new IOException("Не удалось удалить часть файлов кэша: " + string.Join("; ", failures.Take(5)));
    });

    public Task CleanPipCacheAsync() => CleanDirectoryContentsAsync(PipCacheDirectory);

    public Task CleanThumbnailCacheAsync() => CleanDirectoryContentsAsync(ThumbnailCacheDirectory, "thumbcache*.db");

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? rootPath, uint flags);

    public Task EmptyRecycleBinAsync() => Task.Run(() =>
    {
        const uint noConfirmation = 0x00000001;
        const uint noProgressUi = 0x00000002;
        const uint noSound = 0x00000004;
        var result = SHEmptyRecycleBin(IntPtr.Zero, null, noConfirmation | noProgressUi | noSound);
        if (result < 0)
            Marshal.ThrowExceptionForHR(result);
    });

    public async Task<string> CreateBatteryReportAsync()
    {
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (string.IsNullOrWhiteSpace(documents))
            throw new DirectoryNotFoundException("Не удалось определить папку «Документы».");

        var reportDirectory = Path.Combine(documents, "Assistant Reports");
        Directory.CreateDirectory(reportDirectory);
        var reportPath = Path.Combine(reportDirectory, "battery-report-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".html");
        var startInfo = new ProcessStartInfo
        {
            FileName = "powercfg.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("/batteryreport");
        startInfo.ArgumentList.Add("/output");
        startInfo.ArgumentList.Add(reportPath);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Не удалось запустить powercfg.exe.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        if (process.ExitCode != 0 || !File.Exists(reportPath) || new FileInfo(reportPath).Length == 0)
            throw new InvalidOperationException("powercfg не сформировал отчёт. " + (stderr + " " + stdout).Trim());
        return reportPath;
    }

    public Task<long> GetUserTempSizeAsync() => Task.Run(() =>
    {
        var tempPath = Path.GetTempPath();
        if (!Directory.Exists(tempPath))
            throw new DirectoryNotFoundException("Папка TEMP не найдена или недоступна.");

        long totalBytes = 0;
        var pending = new Stack<string>();
        pending.Push(tempPath);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            foreach (var file in Directory.EnumerateFiles(directory))
                totalBytes = checked(totalBytes + new FileInfo(file).Length);

            foreach (var child in Directory.EnumerateDirectories(directory))
                pending.Push(child);
        }

        return totalBytes;
    });


    private static async Task<string> RunPowerCfgAsync(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo { FileName = "powercfg.exe", UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Не удалось запустить powercfg.exe.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await outputTask;
        var error = await errorTask;
        if (process.ExitCode != 0) throw new InvalidOperationException(string.Join(" ", new[] { error, output }.Where(value => !string.IsNullOrWhiteSpace(value))).Trim());
        return output.Trim();
    }

    private static Guid ParsePowerCfgGuid(string output, string description)
    {
        var match = Regex.Match(output, @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
        return match.Success && Guid.TryParse(match.Value, out var value) ? value : throw new InvalidOperationException("Не удалось определить GUID: " + description + ".");
    }

    private static Guid? FindUltimatePerformanceGuid(string output)
    {
        foreach (var line in output.Split(new[] { "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.Contains("Ultimate Performance", StringComparison.OrdinalIgnoreCase) && !line.Contains("Максимальная производительность", StringComparison.OrdinalIgnoreCase)) continue;
            var match = Regex.Match(line, @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
            if (match.Success && Guid.TryParse(match.Value, out var value)) return value;
        }
        return null;
    }

    public async Task<UltimatePerformancePlanState> ReadUltimatePerformancePlanStateAsync()
    {
        var active = ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "активная схема");
        var target = FindUltimatePerformanceGuid(await RunPowerCfgAsync("/list"));
        return new UltimatePerformancePlanState(target.HasValue && active == target.Value, File.Exists(UltimatePerformanceBackupPath));
    }

    public async Task EnableUltimatePerformancePlanAsync()
    {
        if (File.Exists(UltimatePerformanceBackupPath)) throw new InvalidOperationException("Сначала восстановите предыдущую схему питания.");
        var previous = ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "активная схема");
        var target = FindUltimatePerformanceGuid(await RunPowerCfgAsync("/list"));
        if (!target.HasValue) target = ParsePowerCfgGuid(await RunPowerCfgAsync("/duplicatescheme", "e9a42b02-d5df-448d-aa00-03f14749eb61"), "созданная схема");
        if (target.Value == previous) return;
        Directory.CreateDirectory(Path.GetDirectoryName(UltimatePerformanceBackupPath)!);
        await File.WriteAllTextAsync(UltimatePerformanceBackupPath, previous.ToString("D"));
        try
        {
            await RunPowerCfgAsync("/setactive", target.Value.ToString("D"));
            if (ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "активная схема") != target.Value)
                throw new InvalidOperationException("Windows не подтвердила включение схемы максимальной производительности.");
        }
        catch (Exception applyException)
        {
            try
            {
                await RunPowerCfgAsync("/setactive", previous.ToString("D"));
                if (ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "восстановленная схема") != previous)
                    throw new InvalidOperationException("Исходная схема не восстановлена.");
                File.Delete(UltimatePerformanceBackupPath);
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException("Не удалось включить схему и подтвердить возврат предыдущей. Резервная копия сохранена.", applyException, rollbackException);
            }
            throw;
        }
    }

    public async Task RestorePreviousPowerPlanAsync()
    {
        if (!File.Exists(UltimatePerformanceBackupPath)) throw new InvalidOperationException("Резервная копия предыдущей схемы не найдена.");
        var value = (await File.ReadAllTextAsync(UltimatePerformanceBackupPath)).Trim();
        if (!Guid.TryParse(value, out var previous)) throw new InvalidOperationException("Резервная копия схемы повреждена.");
        await RunPowerCfgAsync("/setactive", previous.ToString("D"));
        if (ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "восстановленная схема") != previous)
            throw new InvalidOperationException("Windows не подтвердила восстановление предыдущей схемы.");
        File.Delete(UltimatePerformanceBackupPath);
    }

    public async Task<AdvancedBootOptionsState> ReadAdvancedBootOptionsStateAsync()
    {
        const string script = @"
$output = & bcdedit.exe /enum '{globalsettings}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($output -join ' ')) }
$match = [regex]::Match(($output -join [Environment]::NewLine), '(?im)^\s*advancedoptions\s+(Yes|No|true|false)\s*$')
if (-not $match.Success) { 'Absent' } else { $match.Groups[1].Value }
";
        var value = (await RunPowerShellAsync(script)).Trim();
        bool? enabled = value.Equals("Yes", StringComparison.OrdinalIgnoreCase) || value.Equals("true", StringComparison.OrdinalIgnoreCase) ? true :
            value.Equals("No", StringComparison.OrdinalIgnoreCase) || value.Equals("false", StringComparison.OrdinalIgnoreCase) ? false :
            value.Equals("Absent", StringComparison.OrdinalIgnoreCase) ? null :
            throw new InvalidOperationException("Не удалось распознать advancedoptions.");
        return new AdvancedBootOptionsState(enabled, File.Exists(AdvancedBootOptionsBackupPath));
    }

    private async Task ApplyAdvancedBootValueAsync(string value)
    {
        if (value is not ("Absent" or "Yes" or "No" or "true" or "false")) throw new InvalidOperationException("Недопустимое значение advancedoptions.");
        var script = value == "Absent"
            ? @"
$output = & bcdedit.exe /enum '{globalsettings}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($output -join ' ')) }
$match = [regex]::Match(($output -join [Environment]::NewLine), '(?im)^\s*advancedoptions\s+(Yes|No|true|false)\s*$')
if ($match.Success) {
    & bcdedit.exe /deletevalue '{globalsettings}' advancedoptions 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось удалить advancedoptions.' }
}
"
            : "$value = '" + value + @"'
& bcdedit.exe /set '{globalsettings}' advancedoptions $value 2>&1 | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'BCDEdit не смог изменить advancedoptions.' }
";
        await RunElevatedPowerShellAsync(script);
        var actual = await ReadAdvancedBootOptionsStateAsync();
        var expected = value == "Absent" ? (bool?)null : value == "Yes" || value == "true";
        if (actual.Enabled != expected) throw new InvalidOperationException("Windows не подтвердила advancedoptions.");
    }

    public async Task SetAdvancedBootOptionsAsync(bool enabled)
    {
        var previous = await ReadAdvancedBootOptionsStateAsync();
        var hadBackup = File.Exists(AdvancedBootOptionsBackupPath);
        if (!hadBackup)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(AdvancedBootOptionsBackupPath)!);
            await File.WriteAllTextAsync(AdvancedBootOptionsBackupPath, previous.Enabled switch { true => "Yes", false => "No", null => "Absent" });
        }
        try { await ApplyAdvancedBootValueAsync(enabled ? "Yes" : "No"); }
        catch (OperationCanceledException)
        {
            if (!hadBackup && File.Exists(AdvancedBootOptionsBackupPath))
                File.Delete(AdvancedBootOptionsBackupPath);
            throw;
        }
        catch (Exception applyException)
        {
            try
            {
                var rollbackValue = previous.Enabled switch { true => "Yes", false => "No", null => "Absent" };
                await ApplyAdvancedBootValueAsync(rollbackValue);
                if (!hadBackup && File.Exists(AdvancedBootOptionsBackupPath))
                    File.Delete(AdvancedBootOptionsBackupPath);
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException("Не удалось изменить advancedoptions и подтвердить возврат состояния до операции. Резервная копия сохранена.", applyException, rollbackException);
            }
            throw;
        }
    }

    public async Task RestoreAdvancedBootOptionsAsync()
    {
        if (!File.Exists(AdvancedBootOptionsBackupPath)) throw new InvalidOperationException("Резервная копия advancedoptions не найдена.");
        var saved = (await File.ReadAllTextAsync(AdvancedBootOptionsBackupPath)).Trim();
        await ApplyAdvancedBootValueAsync(saved);
        File.Delete(AdvancedBootOptionsBackupPath);
    }

    public async Task<WindowsPerformanceSnapshot> ReadPerformanceSnapshotAsync()
    {
        const string script = @"
function Read-Index($subgroup, $setting) {
  $query = & powercfg.exe /query SCHEME_CURRENT $subgroup $setting 2>&1
  if ($LASTEXITCODE -ne 0) { throw ('powercfg /query failed: ' + ($query -join ' ')) }
  $text = $query -join ' '
  $indexes = [regex]::Matches($text, '0x([0-9a-fA-F]+)')
  if ($indexes.Count -lt 2) {
    throw ('Could not parse AC/DC indexes from powercfg output: ' + $text)
  }
  $ac = $indexes[$indexes.Count - 2].Groups[1].Value
  $dc = $indexes[$indexes.Count - 1].Groups[1].Value
  return @([Convert]::ToInt64($ac, 16), [Convert]::ToInt64($dc, 16))
}
$processor = Read-Index '54533251-82be-4824-96c1-47b60b740d00' 'bc5038f7-23e0-4960-96da-33abaf5935ec'
$sleep = Read-Index '238c9fa8-0aad-41ed-83f4-97be242c8f20' '29f6c1db-86da-48c5-9fdb-f2b67b1f44da'
$display = Read-Index '7516b95f-f776-4464-8c53-06167f40cc99' '3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e'
'{0}|{1}|{2}|{3}|{4}|{5}' -f $processor[0],$processor[1],$sleep[0],$sleep[1],$display[0],$display[1]
";
        var output = (await RunPowerShellAsync(script)).Trim();
        var values = output.Split('|');
        if (values.Length != 6 || values.Any(value => !int.TryParse(value, out _)))
            throw new InvalidOperationException("Не удалось прочитать все параметры активной схемы электропитания.");

        var numbers = values.Select(value => int.Parse(value, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        if (numbers[0] is < 1 or > 100 || numbers[1] is < 1 or > 100 ||
            numbers.Skip(2).Any(value => value < 0))
            throw new InvalidOperationException("Windows вернула некорректные значения схемы электропитания.");

        return new WindowsPerformanceSnapshot(numbers[0], numbers[1], numbers[2], numbers[3],
            numbers[4], numbers[5], File.Exists(PowerTimerBackupPath));
    }

    public async Task SetProcessorLimitAsync(int percent)
    {
        if (percent is < 10 or > 100)
            throw new ArgumentOutOfRangeException(nameof(percent), "Процент должен быть от 10 до 100.");

        var before = await ReadPerformanceSnapshotAsync();
        try
        {
            await SetProcessorLimitValuesAsync(percent, percent);
            var actual = await ReadPerformanceSnapshotAsync();
            if (actual.ProcessorAcPercent != percent || actual.ProcessorDcPercent != percent)
                throw new InvalidOperationException("Windows не подтвердила новое ограничение процессора для обоих режимов питания.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception applyException)
        {
            try
            {
                await SetProcessorLimitValuesAsync(before.ProcessorAcPercent, before.ProcessorDcPercent);
                var restored = await ReadPerformanceSnapshotAsync();
                if (restored.ProcessorAcPercent != before.ProcessorAcPercent ||
                    restored.ProcessorDcPercent != before.ProcessorDcPercent)
                    throw new InvalidOperationException("Windows не подтвердила восстановление исходных ограничений процессора.");
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Не удалось применить ограничение процессора, а автоматическое восстановление исходных значений не подтверждено.",
                    applyException, rollbackException);
            }

            throw;
        }
    }

    private static Task SetProcessorLimitValuesAsync(int acPercent, int dcPercent)
    {
        if (acPercent is < 1 or > 100 || dcPercent is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(acPercent), "Исходные значения процессора вне допустимого диапазона.");

        const string subgroup = "54533251-82be-4824-96c1-47b60b740d00";
        const string setting = "bc5038f7-23e0-4960-96da-33abaf5935ec";
        var ac = acPercent.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var dc = dcPercent.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return RunElevatedPowerShellAsync(
            $"powercfg.exe /setacvalueindex SCHEME_CURRENT {subgroup} {setting} {ac}; " +
            $"if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось задать ограничение процессора для сети.' }}; " +
            $"powercfg.exe /setdcvalueindex SCHEME_CURRENT {subgroup} {setting} {dc}; " +
            $"if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось задать ограничение процессора для батареи.' }}; " +
            "powercfg.exe /setactive SCHEME_CURRENT; if ($LASTEXITCODE -ne 0) { throw 'Не удалось активировать схему электропитания.' }");
    }

    public async Task DisablePowerTimersAsync()
    {
        var current = await ReadPerformanceSnapshotAsync();
        if (current.AllPowerTimersDisabled)
            return;

        var directory = Path.GetDirectoryName(PowerTimerBackupPath)!;
        Directory.CreateDirectory(directory);
        var backup = new[]
        {
            current.SleepAcSeconds, current.SleepDcSeconds,
            current.DisplayAcSeconds, current.DisplayDcSeconds
        };
        var tempPath = PowerTimerBackupPath + ".tmp";
        await File.WriteAllTextAsync(tempPath, JsonSerializer.Serialize(backup));
        File.Move(tempPath, PowerTimerBackupPath, true);

        try
        {
            await SetPowerTimersAsync(0, 0, 0, 0);
            var applied = await ReadPerformanceSnapshotAsync();
            if (!applied.AllPowerTimersDisabled)
                throw new InvalidOperationException("Windows не подтвердила отключение всех таймеров сна и дисплея.");
        }
        catch (OperationCanceledException)
        {
            try { File.Delete(PowerTimerBackupPath); } catch (IOException) { }
            throw;
        }
        catch (Exception applyException)
        {
            try
            {
                await SetPowerTimersAsync(
                    current.SleepAcSeconds, current.SleepDcSeconds,
                    current.DisplayAcSeconds, current.DisplayDcSeconds);
                var restored = await ReadPerformanceSnapshotAsync();
                if (restored.SleepAcSeconds != current.SleepAcSeconds ||
                    restored.SleepDcSeconds != current.SleepDcSeconds ||
                    restored.DisplayAcSeconds != current.DisplayAcSeconds ||
                    restored.DisplayDcSeconds != current.DisplayDcSeconds)
                    throw new InvalidOperationException("Windows не подтвердила возврат исходных таймеров.");
                File.Delete(PowerTimerBackupPath);
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Не удалось отключить таймеры, а автоматический откат не подтверждён. Файл резервной копии сохранён: " +
                    PowerTimerBackupPath, applyException, rollbackException);
            }

            throw;
        }
    }

    public async Task RestorePowerTimersAsync()
    {
        if (!File.Exists(PowerTimerBackupPath))
            throw new InvalidOperationException("Assistant не сохранял исходные таймеры. Чтобы не подменять ваши настройки значениями по умолчанию, автоматическое восстановление отменено.");

        var backup = JsonSerializer.Deserialize<int[]>(await File.ReadAllTextAsync(PowerTimerBackupPath));
        if (backup is not { Length: 4 } || backup.Any(value => value < 0))
            throw new InvalidOperationException("Файл сохранённых таймеров повреждён. Исходные значения не применены.");

        var before = await ReadPerformanceSnapshotAsync();
        try
        {
            await SetPowerTimersAsync(backup[0], backup[1], backup[2], backup[3]);
            var actual = await ReadPerformanceSnapshotAsync();
            if (actual.SleepAcSeconds != backup[0] || actual.SleepDcSeconds != backup[1] ||
                actual.DisplayAcSeconds != backup[2] || actual.DisplayDcSeconds != backup[3])
                throw new InvalidOperationException("Windows не подтвердила восстановление всех сохранённых таймеров.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception applyException)
        {
            try
            {
                await SetPowerTimersAsync(
                    before.SleepAcSeconds, before.SleepDcSeconds,
                    before.DisplayAcSeconds, before.DisplayDcSeconds);
                var restored = await ReadPerformanceSnapshotAsync();
                if (restored.SleepAcSeconds != before.SleepAcSeconds ||
                    restored.SleepDcSeconds != before.SleepDcSeconds ||
                    restored.DisplayAcSeconds != before.DisplayAcSeconds ||
                    restored.DisplayDcSeconds != before.DisplayDcSeconds)
                    throw new InvalidOperationException("Windows не подтвердила возврат параметров, существовавших до восстановления.");
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Не удалось восстановить сохранённые таймеры, а возврат предыдущего состояния также не подтверждён. Резервная копия сохранена: " +
                    PowerTimerBackupPath, applyException, rollbackException);
            }

            throw;
        }

        File.Delete(PowerTimerBackupPath);
    }

    private static Task SetPowerTimersAsync(int sleepAc, int sleepDc, int displayAc, int displayDc)
    {
        const string sleepGroup = "238c9fa8-0aad-41ed-83f4-97be242c8f20";
        const string sleepSetting = "29f6c1db-86da-48c5-9fdb-f2b67b1f44da";
        const string displayGroup = "7516b95f-f776-4464-8c53-06167f40cc99";
        const string displaySetting = "3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e";
        return RunElevatedPowerShellAsync(
            $"powercfg.exe /setacvalueindex SCHEME_CURRENT {sleepGroup} {sleepSetting} {sleepAc}; if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось изменить таймер сна для сети.' }}; " +
            $"powercfg.exe /setdcvalueindex SCHEME_CURRENT {sleepGroup} {sleepSetting} {sleepDc}; if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось изменить таймер сна для батареи.' }}; " +
            $"powercfg.exe /setacvalueindex SCHEME_CURRENT {displayGroup} {displaySetting} {displayAc}; if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось изменить таймер дисплея для сети.' }}; " +
            $"powercfg.exe /setdcvalueindex SCHEME_CURRENT {displayGroup} {displaySetting} {displayDc}; if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось изменить таймер дисплея для батареи.' }}; " +
            "powercfg.exe /setactive SCHEME_CURRENT; if ($LASTEXITCODE -ne 0) { throw 'Не удалось активировать схему электропитания.' }");
    }
    public Task InstallLocalGroupPolicyEditorAsync() => RunElevatedPowerShellAsync(@"
$gpedit = Join-Path $env:SystemRoot 'System32\gpedit.msc'
if (Test-Path -LiteralPath $gpedit -ErrorAction Stop) { return }
$packageRoot = Join-Path $env:SystemRoot 'servicing\Packages'
$extensions = @(Get-ChildItem -LiteralPath $packageRoot -Filter 'Microsoft-Windows-GroupPolicy-ClientExtensions-Package~3*.mum' -File -ErrorAction Stop)
$tools = @(Get-ChildItem -LiteralPath $packageRoot -Filter 'Microsoft-Windows-GroupPolicy-ClientTools-Package~3*.mum' -File -ErrorAction Stop)
$packages = @($extensions + $tools)
if ($packages.Count -eq 0) { throw 'В локальном хранилище Windows не найдены пакеты редактора групповой политики.' }
$restartRequired = $false
$installedPackages = @()
foreach ($item in $packages) {
    & dism.exe /Online /Add-Package ('/PackagePath:' + $item.FullName) /NoRestart
    $code = $LASTEXITCODE
    if ($code -eq 0) {
        $installedPackages += $item.Name
    } elseif ($code -eq 3010) {
        $installedPackages += $item.Name
        $restartRequired = $true
    } else {
        $partial = if ($installedPackages.Count -gt 0) {
            ' Уже установлены пакеты: ' + ($installedPackages -join ', ') + '. Система находится в частично изменённом состоянии; проверьте компоненты после перезагрузки.'
        } else { '' }
        throw ('DISM не смог установить пакет ' + $item.Name + '. Код: ' + $code + '.' + $partial)
    }
}
if (-not (Test-Path -LiteralPath $gpedit -ErrorAction Stop) -and -not $restartRequired) { throw 'DISM завершился, но gpedit.msc не появился.' }
if ($restartRequired) { exit 3010 }
");

    public Task<bool> GetDirectPlayEnabledAsync()
    {
        using var searcher = new ManagementObjectSearcher(
            "SELECT InstallState FROM Win32_OptionalFeature WHERE Name='DirectPlay'");
        using var features = searcher.Get();
        foreach (ManagementObject feature in features)
        {
            using (feature)
                return Task.FromResult(Convert.ToInt32(feature["InstallState"] ?? 0) == 1);
        }

        return Task.FromResult(false);
    }

    public Task InstallDirectPlayAsync() => RunElevatedPowerShellAsync(@"
$result = Enable-WindowsOptionalFeature -Online -FeatureName DirectPlay -All -NoRestart -ErrorAction Stop
$state = [string](Get-WindowsOptionalFeature -Online -FeatureName DirectPlay -ErrorAction Stop).State
if ($state -eq 'EnablePending') { exit 3010 }
if ($state -ne 'Enabled') { throw ('DirectPlay не включён. Состояние: ' + $state) }
");

    public Task InstallNetFx3Async() => RunElevatedPowerShellAsync(@"
$result = Enable-WindowsOptionalFeature -Online -FeatureName NetFx3 -All -NoRestart -ErrorAction Stop
$state = [string](Get-WindowsOptionalFeature -Online -FeatureName NetFx3 -ErrorAction Stop).State
if ($state -eq 'EnablePending') { exit 3010 }
if ($state -ne 'Enabled') { throw ('.NET Framework 3.5 не включён. Состояние: ' + $state) }
");

    public Task EnablePhotoViewerAsync() => RunElevatedPowerShellAsync(@"
$applicationKey = 'HKLM:\SOFTWARE\Classes\Applications\photoviewer.dll\shell\open'
$commandKey = Join-Path $applicationKey 'command'
New-Item -Path $applicationKey -Force -ErrorAction Stop | Out-Null
New-ItemProperty -LiteralPath $applicationKey -Name 'MuiVerb' -Value '@photoviewer.dll,-3043' -PropertyType String -Force -ErrorAction Stop | Out-Null
New-Item -Path $commandKey -Force -ErrorAction Stop | Out-Null
$command = '%SystemRoot%\System32\rundll32.exe ""%ProgramFiles%\Windows Photo Viewer\PhotoViewer.dll"", ImageView_Fullscreen %1'
$commandRegistryKey = Get-Item -LiteralPath $commandKey -ErrorAction Stop
$commandRegistryKey.SetValue('', $command, [Microsoft.Win32.RegistryValueKind]::ExpandString)
$actualCommand = $commandRegistryKey.GetValue('', $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
$actualKind = $commandRegistryKey.GetValueKind('')
if ($actualCommand -ne $command -or $actualKind -ne [Microsoft.Win32.RegistryValueKind]::ExpandString) {
  throw 'Не удалось зарегистрировать команду запуска Windows Photo Viewer.'
}

$base = 'HKLM:\SOFTWARE\Microsoft\Windows Photo Viewer\Capabilities\FileAssociations'
New-Item -Path $base -Force -ErrorAction Stop | Out-Null
$extensions = @('.jpg','.jpeg','.png','.bmp','.gif','.tif','.tiff')
foreach ($extension in $extensions) {
  New-ItemProperty -LiteralPath $base -Name $extension -Value 'PhotoViewer.FileAssoc.Tiff' -PropertyType String -Force -ErrorAction Stop | Out-Null
}
$missing = @()
$associationKey = Get-Item -LiteralPath $base -ErrorAction Stop
foreach ($extension in $extensions) {
  if ($associationKey.GetValueNames() -notcontains $extension) {
    $missing += $extension
    continue
  }
  $actual = $associationKey.GetValue($extension)
  if ($actual -ne 'PhotoViewer.FileAssoc.Tiff') { $missing += $extension }
}
if ($missing.Count -gt 0) { throw ('Не удалось зарегистрировать расширения: ' + ($missing -join ', ')) }
");

    public Task EnablePowerShellScriptsAsync() => RunPowerShellAsync(@"
Set-ExecutionPolicy -Scope CurrentUser -ExecutionPolicy RemoteSigned -Force
$userPolicy = Get-ExecutionPolicy -Scope CurrentUser
$effectivePolicy = Get-ExecutionPolicy
if ($userPolicy -ne 'RemoteSigned') {
    throw ('Не удалось установить ExecutionPolicy для текущего пользователя. Текущее значение: ' + $userPolicy)
}
if ($effectivePolicy -notin @('RemoteSigned', 'Unrestricted', 'Bypass')) {
    throw ('Политика PowerShell более высокого приоритета блокирует запуск неподписанных сценариев. Эффективная политика: ' + $effectivePolicy)
}
");

    public async Task DisableXboxDvrAsync()
    {
        static (bool Exists, object? Value, RegistryValueKind Kind) ReadUserValue(string subKeyPath, string valueName)
        {
            using var key = Registry.CurrentUser.OpenSubKey(subKeyPath, writable: false);
            if (key is null || !key.GetValueNames().Contains(valueName, StringComparer.OrdinalIgnoreCase))
                return (false, null, RegistryValueKind.DWord);
            return (true, key.GetValue(valueName), key.GetValueKind(valueName));
        }

        static void RestoreUserValue(string subKeyPath, string valueName, (bool Exists, object? Value, RegistryValueKind Kind) previous)
        {
            using var key = Registry.CurrentUser.CreateSubKey(subKeyPath, writable: true)
                ?? throw new InvalidOperationException("Не удалось открыть пользовательский раздел реестра для отката.");
            if (previous.Exists)
                key.SetValue(valueName, previous.Value!, previous.Kind);
            else
                key.DeleteValue(valueName, throwOnMissingValue: false);
        }

        const string gameConfigPath = @"System\GameConfigStore";
        const string gameDvrPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR";
        var previousGameDvrEnabled = ReadUserValue(gameConfigPath, "GameDVR_Enabled");
        var previousAppCaptureEnabled = ReadUserValue(gameDvrPath, "AppCaptureEnabled");

        try
        {
            // Apply per-user settings in the interactive user's hive before requesting elevation.
            await RunPowerShellAsync(@"
$gameConfig = 'HKCU:\System\GameConfigStore'
$gameDvr = 'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR'
New-Item -Path $gameConfig -Force -ErrorAction Stop | Out-Null
New-Item -Path $gameDvr -Force -ErrorAction Stop | Out-Null
New-ItemProperty -LiteralPath $gameConfig -Name 'GameDVR_Enabled' -Value 0 -PropertyType DWord -Force -ErrorAction Stop | Out-Null
New-ItemProperty -LiteralPath $gameDvr -Name 'AppCaptureEnabled' -Value 0 -PropertyType DWord -Force -ErrorAction Stop | Out-Null
$a = (Get-ItemProperty -LiteralPath $gameConfig -Name 'GameDVR_Enabled' -ErrorAction Stop).GameDVR_Enabled
$b = (Get-ItemProperty -LiteralPath $gameDvr -Name 'AppCaptureEnabled' -ErrorAction Stop).AppCaptureEnabled
if ($a -ne 0 -or $b -ne 0) { throw 'Windows не подтвердила отключение Game DVR для текущего пользователя.' }
");

            await RunElevatedPowerShellAsync(@"
$gameDvrPolicy = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\GameDVR'
$keyExisted = Test-Path -LiteralPath $gameDvrPolicy -ErrorAction Stop
$previousKey = if ($keyExisted) { Get-Item -LiteralPath $gameDvrPolicy -ErrorAction Stop } else { $null }
$hadValue = $keyExisted -and $previousKey.GetValueNames() -contains 'AllowGameDVR'
$previousValue = if ($hadValue) { $previousKey.GetValue('AllowGameDVR') } else { $null }
$previousKind = if ($hadValue) { $previousKey.GetValueKind('AllowGameDVR') } else { [Microsoft.Win32.RegistryValueKind]::DWord }
try {
    New-Item -Path $gameDvrPolicy -Force -ErrorAction Stop | Out-Null
    New-ItemProperty -LiteralPath $gameDvrPolicy -Name 'AllowGameDVR' -Value 0 -PropertyType DWord -Force -ErrorAction Stop | Out-Null
    $actual = (Get-ItemProperty -LiteralPath $gameDvrPolicy -Name 'AllowGameDVR' -ErrorAction Stop).AllowGameDVR
    if ($actual -ne 0) { throw 'Windows не подтвердила отключение Game DVR в системной политике.' }
}
catch {
    $applyError = $_.Exception.Message
    try {
        if ($hadValue) {
            $restoreKey = Get-Item -LiteralPath $gameDvrPolicy -ErrorAction Stop
            $restoreKey.SetValue('AllowGameDVR', $previousValue, $previousKind)
        } else {
            Remove-ItemProperty -LiteralPath $gameDvrPolicy -Name 'AllowGameDVR' -ErrorAction SilentlyContinue
        }
        $verifyKey = Get-Item -LiteralPath $gameDvrPolicy -ErrorAction Stop
        $valueStillExists = $verifyKey.GetValueNames() -contains 'AllowGameDVR'
        if ($hadValue) {
            if (-not $valueStillExists -or $verifyKey.GetValue('AllowGameDVR') -ne $previousValue -or $verifyKey.GetValueKind('AllowGameDVR') -ne $previousKind) {
                throw 'Исходное значение системной политики Game DVR не восстановлено.'
            }
        } elseif ($valueStillExists) {
            throw 'Временная системная политика Game DVR осталась после отката.'
        }
    }
    catch {
        throw ('Не удалось применить системную политику Game DVR: ' + $applyError + '. Не удалось вернуть исходное значение: ' + $_.Exception.Message)
    }
    throw $applyError
}
");
        }
        catch (Exception applyException)
        {
            try
            {
                RestoreUserValue(gameConfigPath, "GameDVR_Enabled", previousGameDvrEnabled);
                RestoreUserValue(gameDvrPath, "AppCaptureEnabled", previousAppCaptureEnabled);
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Отключение Game DVR завершилось ошибкой; пользовательские параметры не удалось полностью вернуть. Проверьте GameDVR_Enabled и AppCaptureEnabled в HKCU.",
                    applyException,
                    rollbackException);
            }

            throw;
        }
    }

    private static string HyperVForceDisableBackupPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "WindowsSettings", "hyperv-force-disable-backup.json");

    public bool HasHyperVForceDisableBackup() => File.Exists(HyperVForceDisableBackupPath);

    public async Task ForceDisableHyperVAsync()
    {
        if (File.Exists(HyperVForceDisableBackupPath))
            throw new InvalidOperationException("Исходное значение BCD уже сохранено. Сначала восстановите его.");

        var backupPath = HyperVForceDisableBackupPath.Replace("'", "''");
        var script = "$backupPath = '" + backupPath + @"'
if (Test-Path -LiteralPath $backupPath) { throw 'Резервная копия BCD уже существует.' }
$bcdBeforeOutput = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD до изменения: ' + ($bcdBeforeOutput -join ' ')) }
$bcdBeforeText = $bcdBeforeOutput -join [Environment]::NewLine
$bcdBeforeMatch = [regex]::Match($bcdBeforeText, '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
$bcdHadExplicitValue = $bcdBeforeMatch.Success
$bcdPreviousValue = if ($bcdHadExplicitValue) { $bcdBeforeMatch.Groups[1].Value } else { $null }
$document = [pscustomobject]@{
    BcdHadExplicitValue = $bcdHadExplicitValue
    BcdPreviousValue = $bcdPreviousValue
}
New-Item -ItemType Directory -Path (Split-Path -Parent $backupPath) -Force -ErrorAction Stop | Out-Null
ConvertTo-Json -InputObject $document -Depth 3 | Set-Content -LiteralPath $backupPath -Encoding UTF8 -ErrorAction Stop
try {
    & bcdedit.exe /set '{current}' hypervisorlaunchtype Off
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось установить hypervisorlaunchtype Off в BCD.' }

    $verifyOutput = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD после изменения: ' + ($verifyOutput -join ' ')) }
    $verifyMatch = [regex]::Match(($verifyOutput -join [Environment]::NewLine), '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
    if (-not $verifyMatch.Success -or $verifyMatch.Groups[1].Value -ne 'Off') {
        throw 'Windows не подтвердила hypervisorlaunchtype Off.'
    }
}
catch {
    $applyError = $_.Exception.Message
    try {
        if ($bcdHadExplicitValue) {
            & bcdedit.exe /set '{current}' hypervisorlaunchtype ([string]$bcdPreviousValue)
            if ($LASTEXITCODE -ne 0) { throw 'Не удалось вернуть прежнее значение hypervisorlaunchtype.' }
        }
        else {
            & bcdedit.exe /deletevalue '{current}' hypervisorlaunchtype 2>$null
            if ($LASTEXITCODE -notin @(0, 1)) { throw 'Не удалось удалить временный hypervisorlaunchtype.' }
        }

        $rollbackOutput = & bcdedit.exe /enum '{current}' 2>&1
        if ($LASTEXITCODE -ne 0) { throw 'Не удалось проверить восстановленный BCD.' }
        $rollbackMatch = [regex]::Match(($rollbackOutput -join [Environment]::NewLine), '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
        if ($bcdHadExplicitValue) {
            if (-not $rollbackMatch.Success -or $rollbackMatch.Groups[1].Value -ne [string]$bcdPreviousValue) {
                throw 'Исходное значение hypervisorlaunchtype не подтверждено.'
            }
        }
        elseif ($rollbackMatch.Success) {
            throw 'Временный hypervisorlaunchtype остался в BCD.'
        }
        Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
    }
    catch {
        throw ('Отключение запуска гипервизора не выполнено: ' + $applyError +
            '. Ошибка восстановления BCD: ' + $_.Exception.Message + '. Резервная копия сохранена.')
    }
    throw ('Отключение запуска гипервизора отменено; исходный BCD восстановлен. Причина: ' + $applyError)
}
";
        await RunElevatedPowerShellAsync(script);
        if (!File.Exists(HyperVForceDisableBackupPath))
            throw new InvalidOperationException("Резервная копия BCD не найдена после изменения.");
    }

    public async Task RestoreHyperVStartupAsync()
    {
        if (!File.Exists(HyperVForceDisableBackupPath))
        {
            await RunElevatedPowerShellAsync(@"
$output = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD перед восстановлением: ' + ($output -join ' ')) }
if ($output | Where-Object { $_ -match '^\s*hypervisorlaunchtype\s+' }) {
    & bcdedit.exe /deletevalue '{current}' hypervisorlaunchtype
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось восстановить стандартное значение hypervisorlaunchtype.' }
}
$verify = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD после восстановления: ' + ($verify -join ' ')) }
if ($verify | Where-Object { $_ -match '^\s*hypervisorlaunchtype\s+' }) {
    throw 'Параметр hypervisorlaunchtype всё ещё присутствует в BCD.'
}
");
            return;
        }

        var backupPath = HyperVForceDisableBackupPath.Replace("'", "''");
        var script = "$backupPath = '" + backupPath + @"'
$document = Get-Content -LiteralPath $backupPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop

# Backward compatibility: older Assistant versions also changed the optional feature.
if ($document.PSObject.Properties.Name -contains 'FeatureState') {
    $currentFeature = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
    if ($currentFeature -in @('EnablePending', 'DisablePending')) {
        throw 'Сначала перезагрузите Windows, чтобы завершить прежнее изменение компонента Hyper-V.'
    }
    switch ([string]$document.FeatureState) {
        'Enabled' {
            if ($currentFeature -ne 'Enabled') {
                Enable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -All -NoRestart -ErrorAction Stop | Out-Null
            }
        }
        'Disabled' {
            if ($currentFeature -eq 'DisabledWithPayloadRemoved') {
                throw 'Hyper-V payload был удалён после создания резервной копии; для точного восстановления нужен исходный источник компонентов Windows.'
            }
            if ($currentFeature -ne 'Disabled') {
                Disable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -NoRestart -ErrorAction Stop | Out-Null
            }
        }
        'DisabledWithPayloadRemoved' {
            if ($currentFeature -ne 'DisabledWithPayloadRemoved') {
                Disable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -Remove -NoRestart -ErrorAction Stop | Out-Null
            }
        }
        default { throw ('Неизвестное сохранённое состояние Hyper-V: ' + $document.FeatureState) }
    }
    $featureAfter = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
    if ($featureAfter -in @('EnablePending', 'DisablePending')) { exit 3010 }
    if ($featureAfter -ne [string]$document.FeatureState) {
        throw ('Не восстановлено прежнее состояние компонента Hyper-V: ' + $featureAfter)
    }
}

$bcdOutput = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD перед восстановлением: ' + ($bcdOutput -join ' ')) }
$bcdText = $bcdOutput -join [Environment]::NewLine
$bcdMatch = [regex]::Match($bcdText, '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
if ($document.BcdHadExplicitValue) {
    & bcdedit.exe /set '{current}' hypervisorlaunchtype ([string]$document.BcdPreviousValue)
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось восстановить прежнее значение hypervisorlaunchtype.' }
}
elseif ($bcdMatch.Success) {
    & bcdedit.exe /deletevalue '{current}' hypervisorlaunchtype
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось удалить hypervisorlaunchtype.' }
}
$verifyOutput = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD после восстановления: ' + ($verifyOutput -join ' ')) }
$verifyMatch = [regex]::Match(($verifyOutput -join [Environment]::NewLine), '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
if ($document.BcdHadExplicitValue) {
    if (-not $verifyMatch.Success -or $verifyMatch.Groups[1].Value -ne [string]$document.BcdPreviousValue) {
        throw 'Исходное значение hypervisorlaunchtype не подтверждено.'
    }
}
elseif ($verifyMatch.Success) {
    throw 'Параметр hypervisorlaunchtype остался в BCD после восстановления.'
}
Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
";
        await RunElevatedPowerShellAsync(script);
        if (File.Exists(HyperVForceDisableBackupPath))
            throw new InvalidOperationException("Резервная копия BCD не удалена после восстановления.");
    }

    public Task CleanupWinSxsAsync() => RunElevatedPowerShellAsync(
        "dism.exe /Online /Cleanup-Image /StartComponentCleanup");

    public Task CleanupWinSxsResetBaseAsync() => RunElevatedPowerShellAsync(
        "dism.exe /Online /Cleanup-Image /StartComponentCleanup /ResetBase");

    private static string PagingFileBackupPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "paging-file-backup.json");

    public bool HasPagingFileBackup => File.Exists(PagingFileBackupPath);

    public async Task<string> ReadPagingFileStateAsync()
    {
        var output = await RunPowerShellAsync(@"
$computer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
$settings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
if ($computer.AutomaticManagedPagefile) { 'AUTOMATIC' }
elseif ($settings.Count -eq 0) { 'DISABLED' }
else { 'CUSTOM' }
");
        return output.Trim();
    }

    public Task DisablePagingFileAsync()
    {
        var backupPath = PagingFileBackupPath.Replace("'", "''");
        var script = @"
$backupPath = '" + backupPath + @"'
$directory = Split-Path -Parent $backupPath
New-Item -ItemType Directory -Path $directory -Force -ErrorAction Stop | Out-Null
if (Test-Path -LiteralPath $backupPath -ErrorAction Stop) {
    throw 'Резервная копия уже существует. Сначала восстановите исходную конфигурацию.'
}
$computer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
$settings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
$backup = [pscustomobject]@{
    AutomaticManagedPagefile = [bool]$computer.AutomaticManagedPagefile
    Settings = @($settings | ForEach-Object {
        [pscustomobject]@{ Name = [string]$_.Name; InitialSize = [uint32]$_.InitialSize; MaximumSize = [uint32]$_.MaximumSize }
    })
}
$backup | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $backupPath -Encoding UTF8 -ErrorAction Stop
try {
    Set-CimInstance -InputObject $computer -Property @{ AutomaticManagedPagefile = $false } -ErrorAction Stop | Out-Null
    $currentSettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
    foreach ($setting in $currentSettings) { Remove-CimInstance -InputObject $setting -ErrorAction Stop }
    $verifyComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
    $verifySettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
    if ($verifyComputer.AutomaticManagedPagefile -or $verifySettings.Count -ne 0) {
        throw 'Windows не подтвердила отключение файла подкачки.'
    }
}
catch {
    $applyError = $_.Exception.Message
    try {
        $restoreComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
        $existing = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
        foreach ($item in $existing) { Remove-CimInstance -InputObject $item -ErrorAction Stop }
        if ([bool]$backup.AutomaticManagedPagefile) {
            Set-CimInstance -InputObject $restoreComputer -Property @{ AutomaticManagedPagefile = $true } -ErrorAction Stop | Out-Null
        }
        else {
            Set-CimInstance -InputObject $restoreComputer -Property @{ AutomaticManagedPagefile = $false } -ErrorAction Stop | Out-Null
            foreach ($item in @($backup.Settings)) {
                New-CimInstance -ClassName Win32_PageFileSetting -Namespace root/cimv2 -Property @{
                    Name = [string]$item.Name; InitialSize = [uint32]$item.InitialSize; MaximumSize = [uint32]$item.MaximumSize
                } -ErrorAction Stop | Out-Null
            }
        }
        $restoredComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
        $restoredSettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
        if ([bool]$restoredComputer.AutomaticManagedPagefile -ne [bool]$backup.AutomaticManagedPagefile -or $restoredSettings.Count -ne @($backup.Settings).Count) {
            throw 'Проверка отката не совпала с резервной копией.'
        }
        Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
    }
    catch {
        throw ($applyError + ' Автоматический откат не завершился: ' + $_.Exception.Message + '. Резервная копия сохранена: ' + $backupPath)
    }
    throw ('Отключение отменено; исходная конфигурация восстановлена. Причина: ' + $applyError)
}
exit 3010
";
        return RunElevatedPowerShellAsync(script);
    }

    public Task RestorePagingFileAsync()
    {
        var backupPath = PagingFileBackupPath.Replace("'", "''");
        var script = @"
$backupPath = '" + backupPath + @"'
if (-not (Test-Path -LiteralPath $backupPath -ErrorAction Stop)) {
    throw 'Резервная копия файла подкачки не найдена. Нечего восстанавливать.'
}
$backup = Get-Content -LiteralPath $backupPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
$computer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
$currentSettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
$currentSnapshot = [pscustomobject]@{
    AutomaticManagedPagefile = [bool]$computer.AutomaticManagedPagefile
    Settings = @($currentSettings | ForEach-Object {
        [pscustomobject]@{ Name = [string]$_.Name; InitialSize = [uint32]$_.InitialSize; MaximumSize = [uint32]$_.MaximumSize }
    })
}
try {
    foreach ($item in $currentSettings) { Remove-CimInstance -InputObject $item -ErrorAction Stop }
    if ([bool]$backup.AutomaticManagedPagefile) {
        Set-CimInstance -InputObject $computer -Property @{ AutomaticManagedPagefile = $true } -ErrorAction Stop | Out-Null
    }
    else {
        Set-CimInstance -InputObject $computer -Property @{ AutomaticManagedPagefile = $false } -ErrorAction Stop | Out-Null
        foreach ($item in @($backup.Settings)) {
            New-CimInstance -ClassName Win32_PageFileSetting -Namespace root/cimv2 -Property @{
                Name = [string]$item.Name; InitialSize = [uint32]$item.InitialSize; MaximumSize = [uint32]$item.MaximumSize
            } -ErrorAction Stop | Out-Null
        }
    }
    $verifyComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
    $verifySettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
    if ([bool]$verifyComputer.AutomaticManagedPagefile -ne [bool]$backup.AutomaticManagedPagefile) {
        throw 'Windows не подтвердила исходный режим управления файлом подкачки.'
    }
    if ($verifySettings.Count -ne @($backup.Settings).Count) {
        throw 'Количество восстановленных файлов подкачки не совпадает с резервной копией.'
    }
    foreach ($expected in @($backup.Settings)) {
        $actual = @($verifySettings | Where-Object { $_.Name -eq $expected.Name })
        if ($actual.Count -ne 1 -or $actual[0].InitialSize -ne $expected.InitialSize -or $actual[0].MaximumSize -ne $expected.MaximumSize) {
            throw ('Не удалось подтвердить восстановление файла подкачки: ' + $expected.Name)
        }
    }
    Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
}
catch {
    $restoreError = $_.Exception.Message
    try {
        $rollbackComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
        $rollbackSettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
        foreach ($item in $rollbackSettings) { Remove-CimInstance -InputObject $item -ErrorAction Stop }
        if ([bool]$currentSnapshot.AutomaticManagedPagefile) {
            Set-CimInstance -InputObject $rollbackComputer -Property @{ AutomaticManagedPagefile = $true } -ErrorAction Stop | Out-Null
        }
        else {
            Set-CimInstance -InputObject $rollbackComputer -Property @{ AutomaticManagedPagefile = $false } -ErrorAction Stop | Out-Null
            foreach ($item in @($currentSnapshot.Settings)) {
                New-CimInstance -ClassName Win32_PageFileSetting -Namespace root/cimv2 -Property @{
                    Name = [string]$item.Name; InitialSize = [uint32]$item.InitialSize; MaximumSize = [uint32]$item.MaximumSize
                } -ErrorAction Stop | Out-Null
            }
        }
        $rollbackVerify = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
        $rollbackVerifySettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
        if ([bool]$rollbackVerify.AutomaticManagedPagefile -ne [bool]$currentSnapshot.AutomaticManagedPagefile -or $rollbackVerifySettings.Count -ne @($currentSnapshot.Settings).Count) {
            throw 'Проверка отката не совпала с исходным состоянием.'
        }
    }
    catch {
        throw ($restoreError + ' Откат не завершился: ' + $_.Exception.Message + '. Резервная копия сохранена: ' + $backupPath)
    }
    throw ('Восстановление отменено; предыдущее состояние сохранено. Причина: ' + $restoreError)
}
exit 3010
";
        return RunElevatedPowerShellAsync(script);
    }

    public async Task<bool> ReadBootLogEnabledAsync()
    {
        var output = await RunElevatedPowerShellWithOutputAsync(@"
$result = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($result -join ' ')) }
$result
");
        var match = Regex.Match(output, @"(?im)^\s*bootlog\s+(Yes|No)\s*$");
        if (!match.Success)
            throw new InvalidOperationException("BCDEdit не вернул явное значение bootlog. Состояние нельзя достоверно определить.");
        return string.Equals(match.Groups[1].Value, "Yes", StringComparison.OrdinalIgnoreCase);
    }

    public Task SetBootLogEnabledAsync(bool enabled)
    {
        var desired = enabled ? "Yes" : "No";
        var script = "$desired = '" + desired + "';" + Environment.NewLine + @"
$current = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($current -join ' ')) }
$currentText = $current -join [Environment]::NewLine
$match = [regex]::Match($currentText, '(?im)^\s*bootlog\s+(\S+)')
$hadValue = $match.Success
$previous = if ($hadValue) { $match.Groups[1].Value } else { $null }
try {
    & bcdedit.exe /set '{current}' bootlog $desired
    if ($LASTEXITCODE -ne 0) { throw 'BCDEdit не применил bootlog.' }
    $verify = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось повторно прочитать BCD.' }
    $verifyMatch = [regex]::Match(($verify -join [Environment]::NewLine), '(?im)^\s*bootlog\s+(\S+)')
    if (-not $verifyMatch.Success -or $verifyMatch.Groups[1].Value -ne $desired) {
        throw 'Новое значение bootlog не подтверждено.'
    }
}
catch {
    $applyError = $_.Exception.Message
    if ($hadValue) {
        & bcdedit.exe /set '{current}' bootlog $previous
        if ($LASTEXITCODE -ne 0) { throw ($applyError + ' Откат прежнего bootlog завершился ошибкой.') }
    }
    else {
        & bcdedit.exe /deletevalue '{current}' bootlog
        if ($LASTEXITCODE -notin @(0, 1)) { throw ($applyError + ' Не удалось удалить bootlog при откате.') }
    }
    $restored = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw ($applyError + ' Не удалось проверить откат BCD.') }
    $restoredMatch = [regex]::Match(($restored -join [Environment]::NewLine), '(?im)^\s*bootlog\s+(\S+)')
    if ($hadValue -and (-not $restoredMatch.Success -or $restoredMatch.Groups[1].Value -ne $previous)) {
        throw ($applyError + ' Прежнее значение bootlog не восстановлено.')
    }
    if (-not $hadValue -and $restoredMatch.Success) {
        throw ($applyError + ' Параметр bootlog остался после отката.')
    }
    throw ('Изменение отменено; исходное значение восстановлено. Причина: ' + $applyError)
}
";
        return RunElevatedPowerShellAsync(script);
    }
    private static void ValidateDomainName(string domain)
    {
        if (string.IsNullOrWhiteSpace(domain) || domain.Length > 253 ||
            !Regex.IsMatch(domain, @"^(?=.{1,253}$)(?:[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?)(?:\.(?:[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?))*$"))
            throw new ArgumentException("Введите корректное доменное имя без протокола и пути.", nameof(domain));
    }

    public Task BlockDomainAsync(string domain)
    {
        ValidateDomainName(domain);
        domain = domain.ToLowerInvariant();
        var begin = "# Assistant BEGIN " + domain;
        var end = "# Assistant END " + domain;
        var script = @"
$path = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
$lines = [System.Collections.Generic.List[string]]::new()
[IO.File]::ReadAllLines($path) | ForEach-Object { $lines.Add($_) }
$begin = '" + begin + @"'
$end = '" + end + @"'
if ($lines.Contains($begin) -or $lines.Contains($end)) { throw 'Этот домен уже имеет блокировку Assistant.' }
$lines.Add($begin)
$lines.Add('0.0.0.0 " + domain + @"')
$lines.Add(':: " + domain + @"')
$lines.Add($end)
[IO.File]::WriteAllLines($path, $lines, [Text.UTF8Encoding]::new($false))
$verify = [IO.File]::ReadAllLines($path)
if ($verify -notcontains $begin -or $verify -notcontains $end -or
    $verify -notcontains '0.0.0.0 " + domain + @"' -or $verify -notcontains ':: " + domain + @"') {
    throw 'Блокировка домена не прошла проверку hosts-файла.'
}
";
        return RunElevatedPowerShellAsync(script);
    }

    public Task UnblockDomainAsync(string domain)
    {
        ValidateDomainName(domain);
        domain = domain.ToLowerInvariant();
        var begin = "# Assistant BEGIN " + domain;
        var end = "# Assistant END " + domain;
        var script = @"
$path = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
$lines = [System.Collections.Generic.List[string]]::new()
[IO.File]::ReadAllLines($path) | ForEach-Object { $lines.Add($_) }
$start = $lines.IndexOf('" + begin + @"')
$finish = $lines.IndexOf('" + end + @"')
if ($start -lt 0 -or $finish -le $start) { throw 'Управляемая Assistant блокировка этого домена не найдена.' }
if ($lines.LastIndexOf('" + begin + @"') -ne $start -or $lines.LastIndexOf('" + end + @"') -ne $finish) {
    throw 'Найдены неоднозначные маркеры. Файл hosts не изменён.'
}
$lines.RemoveRange($start, $finish - $start + 1)
[IO.File]::WriteAllLines($path, $lines, [Text.UTF8Encoding]::new($false))
$verify = [IO.File]::ReadAllLines($path)
if ($verify -contains '" + begin + @"' -or $verify -contains '" + end + @"') {
    throw 'Удаление блокировки не прошло проверку hosts-файла.'
}
";
        return RunElevatedPowerShellAsync(script);
    }


    private const string DisallowRunPolicyPath = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";
    private const string DisallowRunSubKeyName = "DisallowRun";
    private const string AssistantDisallowRunMarker = "AssistantDisallowRunCreated";
    private const string AssistantDisallowRunPrefix = "Assistant_";

    private static readonly HashSet<string> ProtectedBlockedProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "assistant.exe", "explorer.exe", "system", "system idle process", "idle", "dwm.exe",
        "csrss.exe", "wininit.exe", "services.exe", "lsass.exe", "winlogon.exe", "smss.exe",
        "svchost.exe", "taskmgr.exe", "cmd.exe", "powershell.exe", "pwsh.exe", "regedit.exe",
        "mmc.exe", "conhost.exe", "userinit.exe", "logonui.exe", "sihost.exe",
        "startmenuexperiencehost.exe", "shellexperiencehost.exe", "runtimebroker.exe",
        "searchhost.exe", "applicationframehost.exe", "fontdrvhost.exe", "spoolsv.exe"
    };

    public Task<IReadOnlyList<string>> ReadAssistantBlockedProcessesAsync() => Task.Run<IReadOnlyList<string>>(() =>
    {
        using var parent = Registry.CurrentUser.OpenSubKey(DisallowRunPolicyPath, writable: false);
        using var rules = parent?.OpenSubKey(DisallowRunSubKeyName, writable: false);
        if (rules is null)
            return Array.Empty<string>();

        var result = new List<string>();
        foreach (var valueName in rules.GetValueNames().Where(name => name.StartsWith(AssistantDisallowRunPrefix, StringComparison.OrdinalIgnoreCase)))
        {
            if (rules.GetValueKind(valueName) != RegistryValueKind.String ||
                rules.GetValue(valueName) is not string processName ||
                !Regex.IsMatch(processName, @"^[A-Za-z0-9][A-Za-z0-9._-]{0,126}\.exe$", RegexOptions.IgnoreCase))
                throw new InvalidOperationException("Одна из записей блокировки Assistant имеет неизвестный формат.");
            result.Add(processName.ToLowerInvariant());
        }

        return result.OrderBy(name => name, StringComparer.Ordinal).ToArray();
    });

    public async Task SetAssistantBlockedProcessesAsync(string input)
    {
        var requested = Regex.Split(input ?? string.Empty, @"[,;\s]+")
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim().ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();

        foreach (var processName in requested)
        {
            if (!Regex.IsMatch(processName, @"^[a-z0-9][a-z0-9._-]{0,126}\.exe$", RegexOptions.IgnoreCase))
                throw new ArgumentException("Указывайте только имена файлов вида application.exe без пути.", nameof(input));
            if (ProtectedBlockedProcessNames.Contains(processName))
                throw new ArgumentException("Запрещено блокировать системный процесс или компонент Assistant: " + processName, nameof(input));
        }

        await Task.Run(() =>
        {
            using var parent = Registry.CurrentUser.CreateSubKey(DisallowRunPolicyPath, writable: true)
                ?? throw new InvalidOperationException("Не удалось открыть пользовательскую политику Проводника.");
            var policyValue = parent.GetValue(DisallowRunSubKeyName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            var markerValue = parent.GetValue(AssistantDisallowRunMarker, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            var createdPolicy = markerValue is int marker && marker == 1;

            if (requested.Length > 0)
            {
                if (policyValue is null)
                {
                    parent.SetValue(DisallowRunSubKeyName, 1, RegistryValueKind.DWord);
                    parent.SetValue(AssistantDisallowRunMarker, 1, RegistryValueKind.DWord);
                    createdPolicy = true;
                }
                else if (parent.GetValueKind(DisallowRunSubKeyName) != RegistryValueKind.DWord ||
                         policyValue is not int enabled || enabled != 1)
                {
                    throw new InvalidOperationException("В Windows уже задана другая политика DisallowRun. Assistant не будет перезаписывать её.");
                }
            }

            using var rules = parent.CreateSubKey(DisallowRunSubKeyName, writable: true);
            if (rules is null)
                throw new InvalidOperationException("Не удалось открыть список DisallowRun.");

            var previous = rules.GetValueNames()
                .Where(name => name.StartsWith(AssistantDisallowRunPrefix, StringComparison.OrdinalIgnoreCase))
                .ToDictionary(name => name, name => Convert.ToString(rules.GetValue(name)) ?? string.Empty, StringComparer.OrdinalIgnoreCase);

            try
            {
                foreach (var name in previous.Keys)
                    rules.DeleteValue(name, throwOnMissingValue: false);

                for (var index = 0; index < requested.Length; index++)
                    rules.SetValue(AssistantDisallowRunPrefix + (index + 1).ToString("D3"), requested[index], RegistryValueKind.String);
            }
            catch
            {
                foreach (var name in rules.GetValueNames()
                    .Where(name => name.StartsWith(AssistantDisallowRunPrefix, StringComparison.OrdinalIgnoreCase)).ToArray())
                    rules.DeleteValue(name, throwOnMissingValue: false);
                foreach (var entry in previous)
                    rules.SetValue(entry.Key, entry.Value, RegistryValueKind.String);
                throw;
            }

            if (requested.Length == 0)
            {
                var remaining = rules.GetValueNames().Length;
                if (remaining == 0 && createdPolicy)
                {
                    parent.DeleteValue(DisallowRunSubKeyName, throwOnMissingValue: false);
                    parent.DeleteValue(AssistantDisallowRunMarker, throwOnMissingValue: false);
                }
            }
        });

        var actual = await ReadAssistantBlockedProcessesAsync();
        if (!actual.OrderBy(value => value, StringComparer.Ordinal).SequenceEqual(requested, StringComparer.Ordinal))
            throw new InvalidOperationException("Список блокировки не совпадает с фактическими записями реестра.");
    }

    public Task<IReadOnlyList<TaskManagerProcessSnapshot>> ReadTaskManagerProcessesAsync()
    {
        return Task.Run<IReadOnlyList<TaskManagerProcessSnapshot>>(() =>
        {
            var result = new List<TaskManagerProcessSnapshot>();

            foreach (var process in Process.GetProcesses())
            {
                try
                {
                    var processId = process.Id;
                    var name = process.ProcessName;
                    long memoryBytes = 0;
                    TimeSpan? cpuTime = null;
                    bool? isResponding = null;
                    var sessionId = -1;

                    try { memoryBytes = process.WorkingSet64; }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }

                    try { cpuTime = process.TotalProcessorTime; }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }

                    try { sessionId = process.SessionId; }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }

                    try
                    {
                        isResponding = process.MainWindowHandle == IntPtr.Zero || process.Responding;
                    }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }

                    var canTerminate = processId > 4 &&
                        processId != Environment.ProcessId &&
                        !TaskManagerProtectedProcessNames.Contains(name);

                    result.Add(new TaskManagerProcessSnapshot(
                        processId, name, memoryBytes, cpuTime, canTerminate, isResponding,
                        sessionId == 0 || TaskManagerHiddenByDefaultProcessNames.Contains(name)));
                }
                catch (InvalidOperationException)
                {
                    // A process can exit while the snapshot is being collected.
                }
                catch (Win32Exception)
                {
                    // Some protected processes intentionally deny inspection.
                }
                finally
                {
                    process.Dispose();
                }
            }

            return result
                .OrderByDescending(process => process.MemoryBytes)
                .ThenBy(process => process.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        });
    }

    public async Task TerminateTaskManagerProcessAsync(int processId, string expectedProcessName)
    {
        if (processId <= 4 || processId == Environment.ProcessId)
            throw new InvalidOperationException("Завершение системного процесса или самого Assistant запрещено.");
        if (string.IsNullOrWhiteSpace(expectedProcessName))
            throw new ArgumentException("Не задано ожидаемое имя процесса.", nameof(expectedProcessName));

        using var process = Process.GetProcessById(processId);
        if (process.HasExited)
            return;

        var currentProcessName = process.ProcessName;
        if (!string.Equals(currentProcessName, expectedProcessName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Процесс с выбранным PID уже изменился. Обновите список и повторите действие.");

        if (TaskManagerProtectedProcessNames.Contains(currentProcessName))
            throw new InvalidOperationException("Этот системный или оболочечный процесс защищён от завершения.");

        process.Kill(entireProcessTree: false);
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));

        if (!process.HasExited)
            throw new InvalidOperationException("Windows не подтвердила завершение процесса.");
    }

    public Task RemoveUwpAppAsync(string packageName)
    {
        if (!Regex.IsMatch(packageName, "^[A-Za-z0-9._-]+$"))
            throw new ArgumentException("Некорректное имя UWP-пакета.", nameof(packageName));

        var script = $@"
$packages = @(Get-AppxPackage -Name '{packageName}' -ErrorAction Stop |
    Where-Object {{ $_.Name -eq '{packageName}' }})
if ($packages.Count -eq 0) {{
    throw 'Установленный пакет не найден для текущего пользователя.'
}}
foreach ($package in $packages) {{
    Remove-AppxPackage -Package $package.PackageFullName -ErrorAction Stop
}}
$remaining = @(Get-AppxPackage -Name '{packageName}' -ErrorAction Stop |
    Where-Object {{ $_.Name -eq '{packageName}' }})
if ($remaining.Count -gt 0) {{
    throw ('Пакет не удалён для текущего пользователя. Осталось экземпляров: ' + $remaining.Count)
}}";
        // Run in the interactive user's context: an elevated UAC credential prompt can switch HKCU
        // and the AppX package registration to a different administrator account.
        return RunPowerShellAsync(script);
    }

    public Task<bool> IsOneDriveClientInstalledAsync() => Task.Run(() =>
    {
        var localRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "OneDrive");
        var paths = new[]
        {
            Path.Combine(localRoot, "OneDrive.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft OneDrive", "OneDrive.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft OneDrive", "OneDrive.exe")
        };
        if (paths.Any(File.Exists))
            return true;
        try
        {
            return Directory.Exists(localRoot) &&
                Directory.EnumerateFiles(localRoot, "OneDrive.exe", SearchOption.AllDirectories).Any();
        }
        catch
        {
            return false;
        }
    });

    public async Task UninstallOneDriveAsync()
    {
        await RunElevatedPowerShellAsync(@"
$setupCandidates = @(
    (Join-Path $env:SystemRoot 'SysWOW64\OneDriveSetup.exe'),
    (Join-Path $env:SystemRoot 'System32\OneDriveSetup.exe'),
    (Join-Path $env:LocalAppData 'Microsoft\OneDrive\Update\OneDriveSetup.exe')
)
$setup = $setupCandidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $setup) {
    throw 'Не найден OneDriveSetup.exe. Клиент OneDrive не удалён.'
}
Stop-Process -Name OneDrive -Force -ErrorAction SilentlyContinue
$process = Start-Process -FilePath $setup -ArgumentList '/uninstall' -Wait -PassThru -ErrorAction Stop
if ($process.ExitCode -ne 0) {
    throw ('Удаление OneDrive завершилось с кодом ' + $process.ExitCode)
}
Start-Sleep -Seconds 2
if (Get-Process -Name OneDrive -ErrorAction SilentlyContinue) {
    throw 'Процесс OneDrive всё ещё работает после удаления.'
}
");
        if (await IsOneDriveClientInstalledAsync())
            throw new InvalidOperationException("OneDriveSetup завершился, но исполняемый файл OneDrive.exe остался. Папка синхронизации не удалялась.");
    }


    public Task ScheduleShutdownAsync(int seconds, bool restart)
    {
        if (seconds < 60 || seconds > 7 * 24 * 60 * 60)
            throw new ArgumentOutOfRangeException(nameof(seconds), "Таймер должен быть в диапазоне от 1 минуты до 7 дней.");

        return RunShutdownCommandAsync(false, restart ? "/r" : "/s", "/t", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "/c", "Запланированное действие Assistant");
    }

    public Task CancelScheduledShutdownAsync() => RunShutdownCommandAsync(true, "/a");

    private static async Task RunShutdownCommandAsync(bool ignoreNoPendingShutdown, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "shutdown.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Не удалось запустить системную команду shutdown.exe.");

        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await outputTask;
        var error = await errorTask;

        if (process.ExitCode == 1116 && ignoreNoPendingShutdown)
            return;

        if (process.ExitCode != 0)
        {
            var details = string.Join(" ", new[] { error, output }.Where(value => !string.IsNullOrWhiteSpace(value))).Trim();
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(details)
                ? $"Команда Windows завершилась с кодом {process.ExitCode}."
                : details);
        }
    }

    private static async Task<string> RunPowerShellAsync(string script)
    {
        script = "$ErrorActionPreference = 'Stop'; " + script;
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Не удалось запустить PowerShell.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await outputTask;
        var error = await errorTask;

        if (process.ExitCode != 0)
        {
            var cleanError = error;
            var clixmlError = Regex.Match(
                cleanError,
                @"<S S=""Error"">(?<message>.*?)</S>",
                RegexOptions.IgnoreCase | RegexOptions.Singleline);

            if (clixmlError.Success)
            {
                cleanError = System.Net.WebUtility.HtmlDecode(clixmlError.Groups["message"].Value);
            }
            else
            {
                var clixmlStart = cleanError.IndexOf("#< CLIXML", StringComparison.OrdinalIgnoreCase);
                if (clixmlStart >= 0)
                    cleanError = cleanError[..clixmlStart];

                cleanError = cleanError.Trim();
            }

            var firstLine = cleanError.Split(new[] { "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(line => !string.IsNullOrWhiteSpace(line));
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(firstLine)
                ? "Команда PowerShell не выполнена. Проверьте права администратора и доступность компонента Windows."
                : firstLine.Trim());
        }

        return output;
    }

    private static async Task RunElevatedPowerShellAsync(string script)
    {
        script = "$ErrorActionPreference = 'Stop'; " + script +
            "; if ($LASTEXITCODE -ne $null -and $LASTEXITCODE -ne 0) { exit $LASTEXITCODE }";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden
        };

        try
        {
            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Не удалось запустить процесс с правами администратора.");
            await process.WaitForExitAsync();
            if (process.ExitCode is 3010 or 1641)
                throw new WindowsRestartRequiredException(process.ExitCode);
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Операция завершилась с кодом {process.ExitCode}.");
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            throw new OperationCanceledException("Запрос прав администратора был отменён.");
        }
    }
    private static async Task<string> RunElevatedPowerShellWithOutputAsync(string script)
    {
        var outputPath = Path.Combine(Path.GetTempPath(), $"assistant-bcd-{Guid.NewGuid():N}.txt");
        var escapedOutputPath = outputPath.Replace("'", "''");
        script = "$ErrorActionPreference = 'Stop'; $captured = & { " + script +
            " }; $captured | Out-File -LiteralPath '" + escapedOutputPath + "' -Encoding Unicode -Force";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden
        };

        try
        {
            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Не удалось запустить процесс с правами администратора.");
            await process.WaitForExitAsync();
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Операция завершилась с кодом {process.ExitCode}.");
            if (!File.Exists(outputPath))
                throw new InvalidOperationException("Не удалось получить подтверждение от BCDEdit.");

            return await File.ReadAllTextAsync(outputPath, Encoding.Unicode);
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            throw new OperationCanceledException("Запрос прав администратора был отменён.");
        }
        finally
        {
            try
            {
                if (File.Exists(outputPath))
                    File.Delete(outputPath);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public Task UninstallMicrosoftEdgeAsync()
    {
        var script = @"
$programFilesX86 = [Environment]::GetEnvironmentVariable('ProgramFiles(x86)')
$roots = @()
if ($programFilesX86) { $roots += Join-Path $programFilesX86 'Microsoft\Edge\Application' }
if ($env:ProgramFiles) { $roots += Join-Path $env:ProgramFiles 'Microsoft\Edge\Application' }
if ($env:LOCALAPPDATA) { $roots += Join-Path $env:LOCALAPPDATA 'Microsoft\Edge\Application' }
$roots = @($roots | Where-Object { Test-Path -LiteralPath $_ -ErrorAction Stop } | Select-Object -Unique)
$installations = @()
foreach ($root in $roots) {
    $versions = @(Get-ChildItem -LiteralPath $root -Directory -ErrorAction Stop |
        Sort-Object { try { [version]$_.Name } catch { [version]'0.0' } } -Descending)
    foreach ($version in $versions) {
        $setup = Join-Path $version.FullName 'Installer\setup.exe'
        if (Test-Path -LiteralPath $setup -ErrorAction Stop) {
            $systemLevel = $root -like (Join-Path $env:ProgramFiles '*') -or
                ($programFilesX86 -and $root -like (Join-Path $programFilesX86 '*'))
            $installations += [pscustomobject]@{ Root = $root; Setup = $setup; SystemLevel = [bool]$systemLevel }
            break
        }
    }
}
if ($installations.Count -eq 0) { throw 'Не найден штатный установщик Microsoft Edge. Удаление невозможно.' }
foreach ($install in $installations) {
    $arguments = @('--uninstall', '--msedge', '--force-uninstall', '--verbose-logging')
    if ($install.SystemLevel) { $arguments += '--system-level' } else { $arguments += '--user-level' }
    $process = Start-Process -FilePath $install.Setup -ArgumentList $arguments -Wait -PassThru -WindowStyle Hidden
    if ($process.ExitCode -ne 0) { throw ('Деинсталлятор Edge завершился с кодом ' + $process.ExitCode) }
}
Start-Sleep -Seconds 2
$remaining = @()
foreach ($root in $roots) {
    $versionDirectories = @(Get-ChildItem -LiteralPath $root -Directory -ErrorAction Stop)
    foreach ($versionDirectory in $versionDirectories) {
        $browser = Join-Path $versionDirectory.FullName 'msedge.exe'
        if (Test-Path -LiteralPath $browser -ErrorAction Stop) { $remaining += $browser }
    }
}
if ($remaining.Count -gt 0) { throw ('Браузер Edge всё ещё присутствует: ' + ($remaining -join '; ') + '. Возможно, удаление запрещено версией Windows или политикой организации.') }
";
        return RunElevatedPowerShellAsync(script);
    }

    public Task SetLegacyBootMenuAsync(bool enabled)
    {
        var desired = enabled ? "Legacy" : "Standard";
        var script = "$desired = '" + desired + "';\n" + @"
$current = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($current -join ' ')) }
$currentText = $current -join [Environment]::NewLine
$match = [regex]::Match($currentText, '(?im)^\s*bootmenupolicy\s+(\S+)')
$hadValue = $match.Success
$previous = if ($hadValue) { $match.Groups[1].Value } else { $null }
try {
    & bcdedit.exe /set '{current}' bootmenupolicy $desired
    if ($LASTEXITCODE -ne 0) { throw 'BCDEdit не применил bootmenupolicy.' }
    $verify = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD: ' + ($verify -join ' ')) }
    $verifyText = $verify -join [Environment]::NewLine
    if ($verifyText -notmatch ('(?im)^\s*bootmenupolicy\s+' + [regex]::Escape($desired) + '\s*$')) {
        throw 'Новое значение bootmenupolicy не подтверждено.'
    }
}
catch {
    $applyError = $_.Exception.Message
    if ($hadValue) {
        & bcdedit.exe /set '{current}' bootmenupolicy $previous
        if ($LASTEXITCODE -ne 0) { throw ($applyError + ' Откат прежнего bootmenupolicy также завершился ошибкой.') }
    } else {
        & bcdedit.exe /deletevalue '{current}' bootmenupolicy
        if ($LASTEXITCODE -notin @(0, 1)) { throw ($applyError + ' Не удалось удалить параметр при откате.') }
    }
    $restored = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw ($applyError + ' Не удалось проверить откат BCD.') }
    $restoredText = $restored -join [Environment]::NewLine
    $restoredMatch = [regex]::Match($restoredText, '(?im)^\s*bootmenupolicy\s+(\S+)')
    if ($hadValue -and (-not $restoredMatch.Success -or $restoredMatch.Groups[1].Value -ne $previous)) {
        throw ($applyError + ' Прежнее значение BCD не восстановлено.')
    }
    if (-not $hadValue -and $restoredMatch.Success) {
        throw ($applyError + ' Параметр BCD остался после отката.')
    }
    throw ('Операция отменена; прежнее состояние BCD восстановлено. Причина: ' + $applyError)
}
";
        return RunElevatedPowerShellAsync(script);
    }


})) {
                $restoredValue = $matches[1].Trim()
            }
            if ($before.ContainsKey($key)) {
                if ($restoredValue -cne [string]$before[$key]) {
                    $rollbackErrors += ('Не подтверждено восстановление ' + $target.Id + ' ' + $element)
                }
            }
            elseif ($null -ne $restoredValue) {
                $rollbackErrors += ('Не подтверждено удаление созданного параметра ' + $target.Id + ' ' + $element)
            }
        }
    }

    if ($rollbackErrors.Count -gt 0) {
        throw ('Операция BCD завершилась ошибкой: ' + $applyError.Exception.Message +
            '. Откат не подтверждён: ' + ($rollbackErrors -join '; '))
    }
    throw $applyError
}
if ($actual) { 'True' } else { 'False' }
".Replace("__TARGETS__", targetDefinitions, StringComparison.Ordinal)
 .Replace("__DISABLED__", disabled ? "$true" : "$false", StringComparison.Ordinal);
    }

    public async Task<bool> GetBootAnimationDisabledAsync()
    {
        const string script = """
$globalOutput = & bcdedit.exe /enum {globalsettings} 2>&1
if ($LASTEXITCODE -ne 0) { throw ($globalOutput -join [Environment]::NewLine) }
$currentOutput = & bcdedit.exe /enum {current} 2>&1
if ($LASTEXITCODE -ne 0) { throw ($currentOutput -join [Environment]::NewLine) }
$elements = @('custom:16000069', 'nobootuxprogress', 'quietboot')
$enabled = $false
foreach ($line in @($globalOutput) + @($currentOutput)) {
    $parts = @($line.Trim() -split ' +')
    if ($parts.Count -ge 2 -and $parts[0] -in $elements) {
        if ($parts[-1] -notin @('No', 'Off', '0', 'False')) { $enabled = $true }
    }
}
if ($enabled) { 'True' } else { 'False' }
""";
        return ParseBooleanOutput(await RunElevatedPowerShellWithOutputAsync(script), "параметр загрузки Windows");
    }

    public async Task<bool> SetBootAnimationDisabledAsync(bool disabled)
    {
        var script = BuildBootBcdTransactionScript(disabled,
            ("{globalsettings}", "custom:16000069",
                new[] { "custom:16000069", "nobootuxprogress", "quietboot" }),
            ("{current}", "quietboot", new[] { "quietboot" }));
        var actual = await RunElevatedPowerShellWithOutputAsync(script);
        return ParseBooleanOutput(actual, "проверка параметра загрузки Windows");
    }

    public async Task<bool> GetVerboseStatusEnabledAsync()
    {
        const string script = @"
$path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System'
$value = $null
if (Test-Path -LiteralPath $path -ErrorAction Stop) {
    $key = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($key.GetValueNames() -contains 'VerboseStatus') { $value = $key.GetValue('VerboseStatus') }
}
if ($null -eq $value) { 'False' }
elseif ($value -is [int] -and $value -in @(0, 1)) { $value -eq 1 }
else { throw 'Некорректное значение VerboseStatus.' }
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "подробные системные сообщения");
    }

    public Task SetVerboseStatusEnabledAsync(bool enabled)
    {
        const string path = @"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
        var script = enabled
            ? $"New-Item -Path '{path}' -Force | Out-Null; New-ItemProperty -Path '{path}' -Name VerboseStatus -PropertyType DWord -Value 1 -Force | Out-Null"
            : $"if (Test-Path -LiteralPath '{path}' -ErrorAction Stop) {{ $key = Get-Item -LiteralPath '{path}' -ErrorAction Stop; if ($key.GetValueNames() -contains 'VerboseStatus') {{ Remove-ItemProperty -LiteralPath '{path}' -Name VerboseStatus -ErrorAction Stop }} }}";
        return RunElevatedPowerShellAsync(script);
    }

    private static void NotifyPersonalizationChanged()
    {
        SendMessageTimeout(new IntPtr(0xFFFF), 0x001A, UIntPtr.Zero, "ImmersiveColorSet", 0x0002, 5000, out _);
    }

    public Task<bool> GetTelemetryRestrictedAsync()
    {
        var requirements = new (string Path, string Name, int Value)[]
        {
            (@"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "AllowTelemetry", 0),
            (@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "AllowTelemetry", 0),
            (@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "MaxTelemetryAllowed", 0),
            (@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "DoNotShowFeedbackNotifications", 1),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "AITEnable", 0),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "AllowTelemetry", 0),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisableEngine", 1),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisableInventory", 1),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisablePCA", 1),
            (@"SOFTWARE\Policies\Microsoft\Windows\AppCompat", "DisableUAR", 1)
        };

        foreach (var requirement in requirements)
        {
            using var key = Registry.LocalMachine.OpenSubKey(requirement.Path, writable: false);
            var raw = key?.GetValue(requirement.Name);
            if (raw is null)
                return Task.FromResult(false);
            if (raw is not int value)
                throw new InvalidOperationException("Windows вернула некорректное значение политики " + requirement.Name + ".");
            if (value != requirement.Value)
                return Task.FromResult(false);
        }

        return Task.FromResult(true);
    }

    public async Task SetTelemetryRestrictedAsync(bool restricted)
    {
        var script = "$restricted = " + (restricted ? "$true" : "$false") + @"
$items = @(
    @{ Path = 'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Policies\DataCollection'; Name = 'AllowTelemetry'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection'; Name = 'AllowTelemetry'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection'; Name = 'MaxTelemetryAllowed'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection'; Name = 'DoNotShowFeedbackNotifications'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'AITEnable'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'AllowTelemetry'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisableEngine'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisableInventory'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisablePCA'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisableUAR'; Value = 1 }
)
foreach ($item in $items) {
    New-Item -Path $item.Path -Force -ErrorAction Stop | Out-Null
    $value = if ($restricted) { $item.Value } else { 1 - $item.Value }
    New-ItemProperty -Path $item.Path -Name $item.Name -PropertyType DWord -Value $value -Force -ErrorAction Stop | Out-Null
}
";
        await RunElevatedPowerShellAsync(script);
        if (await GetTelemetryRestrictedAsync() != restricted)
            throw new InvalidOperationException("Windows не подтвердила изменение полного набора политик телеметрии.");
    }

    public Task<bool> GetBingSearchDisabledAsync()
    {
        using var key = Registry.CurrentUser.OpenSubKey(
            @"Software\Policies\Microsoft\Windows\Explorer",
            writable: false);
        var value = key?.GetValue("DisableSearchBoxSuggestions");
        if (value is null)
            return Task.FromResult(false);
        if (value is not int number || number is not (0 or 1))
            throw new InvalidOperationException("В реестре сохранено некорректное значение Bing Search.");

        return Task.FromResult(number == 1);
    }

    public Task<bool> GetTaskViewAndWidgetsHiddenAsync()
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
        using var key = Registry.CurrentUser.OpenSubKey(path, writable: false);
        var taskView = key?.GetValue("ShowTaskViewButton", 1) ?? 1;
        var widgets = key?.GetValue("TaskbarDa", 1) ?? 1;
        var chat = key?.GetValue("TaskbarMn", 1) ?? 1;

        if (taskView is not int taskViewValue || taskViewValue is not (0 or 1) ||
            widgets is not int widgetsValue || widgetsValue is not (0 or 1) ||
            chat is not int chatValue || chatValue is not (0 or 1))
            throw new InvalidOperationException("Windows вернула некорректное состояние кнопок панели задач.");

        return Task.FromResult(taskViewValue == 0 && widgetsValue == 0 && chatValue == 0);
    }

    public Task SetTaskViewAndWidgetsHiddenAsync(bool hidden)
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
        using var key = Registry.CurrentUser.CreateSubKey(path, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть настройки панели задач.");
        var value = hidden ? 0 : 1;
        key.SetValue("ShowTaskViewButton", value, RegistryValueKind.DWord);
        key.SetValue("TaskbarDa", value, RegistryValueKind.DWord);
        key.SetValue("TaskbarMn", value, RegistryValueKind.DWord);
        return Task.CompletedTask;
    }

    public Task<bool> GetSearchAdsDisabledAsync()
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\SearchSettings";
        using var key = Registry.CurrentUser.OpenSubKey(path, writable: false);
        var value = key?.GetValue("IsDynamicSearchBoxEnabled", 1) ?? 1;
        if (value is not int number || number is not (0 or 1))
            throw new InvalidOperationException("Windows вернула некорректное состояние рекламы в поиске.");
        return Task.FromResult(number == 0);
    }

    public Task SetSearchAdsDisabledAsync(bool disabled)
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\SearchSettings";
        using var key = Registry.CurrentUser.CreateSubKey(path, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть настройки поиска Windows.");
        key.SetValue("IsDynamicSearchBoxEnabled", disabled ? 0 : 1, RegistryValueKind.DWord);
        return Task.CompletedTask;
    }

    public Task<bool> GetClipboardHistoryEnabledAsync()
    {
        const string path = @"Software\Microsoft\Clipboard";
        using var key = Registry.CurrentUser.OpenSubKey(path, writable: false);
        var value = key?.GetValue("EnableClipboardHistory", 0) ?? 0;
        if (value is not int number || number is not (0 or 1))
            throw new InvalidOperationException("Windows вернула некорректное состояние истории буфера обмена.");
        return Task.FromResult(number == 1);
    }

    public Task SetClipboardHistoryEnabledAsync(bool enabled)
    {
        const string path = @"Software\Microsoft\Clipboard";
        using var key = Registry.CurrentUser.CreateSubKey(path, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть настройки буфера обмена.");
        key.SetValue("EnableClipboardHistory", enabled ? 1 : 0, RegistryValueKind.DWord);
        return Task.CompletedTask;
    }

    public Task SetBingSearchDisabledAsync(bool disabled)
    {
        const string keyPath = @"HKCU\Software\Policies\Microsoft\Windows\Explorer";
        var script = disabled
            ? $"& reg.exe add '{keyPath}' /v DisableSearchBoxSuggestions /t REG_DWORD /d 1 /f; if ($LASTEXITCODE -ne 0) {{ exit $LASTEXITCODE }}"
            : $"& reg.exe query '{keyPath}' /v DisableSearchBoxSuggestions *> $null; if ($LASTEXITCODE -eq 0) {{ & reg.exe delete '{keyPath}' /v DisableSearchBoxSuggestions /f; if ($LASTEXITCODE -ne 0) {{ exit $LASTEXITCODE }} }}";
        return RunPowerShellAsync(script);
    }

    public async Task<bool> GetChkdskTimeoutIs60Async()
    {
        const string script = @"
$path = 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager'
$value = $null
if (Test-Path -LiteralPath $path -ErrorAction Stop) {
    $key = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($key.GetValueNames() -contains 'AutoChkTimeOut') { $value = $key.GetValue('AutoChkTimeOut') }
}
if ($null -eq $value) { 'False' }
elseif ($value -is [int] -and $value -ge 0 -and $value -le 600) { $value -eq 60 }
else { throw 'Некорректное значение AutoChkTimeOut.' }
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "таймаут CHKDSK");
    }

    public Task SetChkdskTimeoutIs60Async(bool enabled)
    {
        const string path = "HKLM:\\SYSTEM\\CurrentControlSet\\Control\\Session Manager";
        var script = enabled
            ? $"New-Item -Path '{path}' -Force | Out-Null; New-ItemProperty -Path '{path}' -Name AutoChkTimeOut -PropertyType DWord -Value 60 -Force | Out-Null"
            : $"if (Test-Path -LiteralPath '{path}' -ErrorAction Stop) {{ $key = Get-Item -LiteralPath '{path}' -ErrorAction Stop; if ($key.GetValueNames() -contains 'AutoChkTimeOut') {{ Remove-ItemProperty -LiteralPath '{path}' -Name AutoChkTimeOut -ErrorAction Stop }} }}";
        return RunElevatedPowerShellAsync(script);
    }

    public async Task<bool> GetStickyKeysEnabledAsync()
    {
        const string script = @"
$path = 'HKCU:\Control Panel\Accessibility\StickyKeys'
$flags = $null
if (Test-Path -LiteralPath $path -ErrorAction Stop) {
    $key = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($key.GetValueNames() -contains 'Flags') { $flags = $key.GetValue('Flags') }
}
if ($null -eq $flags) { 'False' }
elseif ($flags -is [string]) {
    $parsedFlags = 0
    if (-not [int]::TryParse($flags, [ref]$parsedFlags) -or $parsedFlags -lt 0 -or $parsedFlags -gt 65535) {
        throw 'Некорректное значение Flags для залипания клавиш.'
    }
    ($parsedFlags -band 1) -eq 1
} else { throw 'Некорректный тип Flags для залипания клавиш.' }
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "залипание клавиш");
    }

    public Task SetStickyKeysEnabledAsync(bool enabled)
    {
        var flags = enabled ? "511" : "506";
        var script = $"New-Item -Path 'HKCU:\\Control Panel\\Accessibility\\StickyKeys' -Force | Out-Null; New-ItemProperty -Path 'HKCU:\\Control Panel\\Accessibility\\StickyKeys' -Name Flags -PropertyType String -Value '{flags}' -Force | Out-Null";
        return RunPowerShellAsync(script);
    }

    public async Task<bool> GetHibernationEnabledAsync()
    {
        const string script = @"
$path = 'HKLM:\SYSTEM\CurrentControlSet\Control\Power'
$value = $null
if (Test-Path -LiteralPath $path -ErrorAction Stop) {
    $key = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($key.GetValueNames() -contains 'HibernateEnabled') { $value = $key.GetValue('HibernateEnabled') }
}
if ($null -eq $value) { 'False' }
elseif ($value -is [int] -and $value -in @(0, 1)) { $value -eq 1 }
else { throw 'Windows вернула некорректное значение HibernateEnabled.' }
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "гибернация");
    }

    public Task SetHibernationEnabledAsync(bool enabled) =>
        RunElevatedPowerShellAsync(enabled ? "powercfg.exe /hibernate on" : "powercfg.exe /hibernate off");

    public async Task RestartExplorerAsync()
    {
        var currentSession = Process.GetCurrentProcess().SessionId;

        static bool HasExplorerInSession(int sessionId)
        {
            var found = false;
            foreach (var process in Process.GetProcessesByName("explorer"))
            {
                try
                {
                    if (!process.HasExited && process.SessionId == sessionId)
                        found = true;
                }
                catch
                {
                }
                finally
                {
                    process.Dispose();
                }
            }
            return found;
        }

        var processes = Process.GetProcessesByName("explorer");
        foreach (var process in processes)
        {
            var shouldStop = false;
            try
            {
                shouldStop = !process.HasExited && process.SessionId == currentSession;
            }
            catch
            {
                shouldStop = false;
            }
            try
            {
                if (!shouldStop)
                    continue;
                process.Kill();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException("Не удалось корректно завершить Проводник. Перезапуск отменён: " + exception.Message, exception);
            }
            finally
            {
                process.Dispose();
            }
        }

        await Task.Delay(1500);
        if (!HasExplorerInSession(currentSession))
        {
            var explorerPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            if (!File.Exists(explorerPath))
                throw new FileNotFoundException("Не найден файл explorer.exe.", explorerPath);
            Process.Start(new ProcessStartInfo(explorerPath) { UseShellExecute = true });
        }

        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (HasExplorerInSession(currentSession))
                return;
            await Task.Delay(500);
        }
        throw new InvalidOperationException("Проводник не запустился после перезапуска. Запустите explorer.exe вручную.");
    }

    public Task RunSfcAsync() => RunElevatedPowerShellAsync("sfc.exe /scannow");

    public Task RunDismRestoreHealthAsync() => RunElevatedPowerShellAsync(
        "dism.exe /Online /Cleanup-Image /RestoreHealth");

    public async Task CleanupUserTempAsync()
    {
        const string script = @"
$tempPath = [System.IO.Path]::GetTempPath()
if (-not (Test-Path -LiteralPath $tempPath -PathType Container -ErrorAction Stop)) {
    throw 'Папка TEMP недоступна.'
}

$failures = [System.Collections.Generic.List[string]]::new()
$items = Get-ChildItem -LiteralPath $tempPath -Force -ErrorAction Stop
foreach ($item in $items) {
    try {
        Remove-Item -LiteralPath $item.FullName -Recurse -Force -ErrorAction Stop
    }
    catch {
        $failures.Add(('{0}: {1}' -f $item.Name, $_.Exception.Message))
    }
}

if ($failures.Count -gt 0) {
    $details = ($failures | Select-Object -First 5) -join '; '
    throw ('Не удалось удалить {0} объект(ов) TEMP. {1}' -f $failures.Count, $details)
}
";
        await RunPowerShellAsync(script);
    }


    private static string PipCacheDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "pip", "Cache");

    private static string ThumbnailCacheDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Windows", "Explorer");

    private static bool DirectoryExistsStrict(string directory)
    {
        try
        {
            var attributes = File.GetAttributes(directory);
            if ((attributes & FileAttributes.Directory) == 0)
                throw new IOException("Ожидался каталог: " + directory);
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    private static Task<long> GetDirectorySizeAsync(string directory, string searchPattern = "*") => Task.Run(() =>
    {
        if (!DirectoryExistsStrict(directory))
            return 0L;

        long total = 0;
        foreach (var file in Directory.EnumerateFiles(directory, searchPattern, SearchOption.AllDirectories))
            total = checked(total + new FileInfo(file).Length);
        return total;
    });

    public Task<long> GetPipCacheSizeAsync() => GetDirectorySizeAsync(PipCacheDirectory);

    public Task<long> GetThumbnailCacheSizeAsync() => GetDirectorySizeAsync(ThumbnailCacheDirectory, "thumbcache*.db");

    private static Task CleanDirectoryContentsAsync(string directory, string searchPattern = "*") => Task.Run(() =>
    {
        if (!DirectoryExistsStrict(directory))
            return;

        var failures = new List<string>();
        var files = Directory.EnumerateFiles(directory, searchPattern, SearchOption.AllDirectories).ToArray();
        foreach (var file in files)
        {
            try { File.Delete(file); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failures.Add(Path.GetFileName(file) + ": " + exception.Message);
            }
        }

        if (searchPattern == "*")
        {
            var subdirectories = Directory.EnumerateDirectories(directory, "*", SearchOption.AllDirectories)
                .OrderByDescending(path => path.Length).ToArray();
            foreach (var subdirectory in subdirectories)
            {
                try { Directory.Delete(subdirectory, false); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    failures.Add(Path.GetFileName(subdirectory) + ": " + exception.Message);
                }
            }
        }

        if (failures.Count > 0)
            throw new IOException("Не удалось удалить часть файлов кэша: " + string.Join("; ", failures.Take(5)));
    });

    public Task CleanPipCacheAsync() => CleanDirectoryContentsAsync(PipCacheDirectory);

    public Task CleanThumbnailCacheAsync() => CleanDirectoryContentsAsync(ThumbnailCacheDirectory, "thumbcache*.db");

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? rootPath, uint flags);

    public Task EmptyRecycleBinAsync() => Task.Run(() =>
    {
        const uint noConfirmation = 0x00000001;
        const uint noProgressUi = 0x00000002;
        const uint noSound = 0x00000004;
        var result = SHEmptyRecycleBin(IntPtr.Zero, null, noConfirmation | noProgressUi | noSound);
        if (result < 0)
            Marshal.ThrowExceptionForHR(result);
    });

    public async Task<string> CreateBatteryReportAsync()
    {
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (string.IsNullOrWhiteSpace(documents))
            throw new DirectoryNotFoundException("Не удалось определить папку «Документы».");

        var reportDirectory = Path.Combine(documents, "Assistant Reports");
        Directory.CreateDirectory(reportDirectory);
        var reportPath = Path.Combine(reportDirectory, "battery-report-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".html");
        var startInfo = new ProcessStartInfo
        {
            FileName = "powercfg.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("/batteryreport");
        startInfo.ArgumentList.Add("/output");
        startInfo.ArgumentList.Add(reportPath);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Не удалось запустить powercfg.exe.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        if (process.ExitCode != 0 || !File.Exists(reportPath) || new FileInfo(reportPath).Length == 0)
            throw new InvalidOperationException("powercfg не сформировал отчёт. " + (stderr + " " + stdout).Trim());
        return reportPath;
    }

    public Task<long> GetUserTempSizeAsync() => Task.Run(() =>
    {
        var tempPath = Path.GetTempPath();
        if (!Directory.Exists(tempPath))
            throw new DirectoryNotFoundException("Папка TEMP не найдена или недоступна.");

        long totalBytes = 0;
        var pending = new Stack<string>();
        pending.Push(tempPath);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            foreach (var file in Directory.EnumerateFiles(directory))
                totalBytes = checked(totalBytes + new FileInfo(file).Length);

            foreach (var child in Directory.EnumerateDirectories(directory))
                pending.Push(child);
        }

        return totalBytes;
    });


    private static async Task<string> RunPowerCfgAsync(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo { FileName = "powercfg.exe", UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Не удалось запустить powercfg.exe.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await outputTask;
        var error = await errorTask;
        if (process.ExitCode != 0) throw new InvalidOperationException(string.Join(" ", new[] { error, output }.Where(value => !string.IsNullOrWhiteSpace(value))).Trim());
        return output.Trim();
    }

    private static Guid ParsePowerCfgGuid(string output, string description)
    {
        var match = Regex.Match(output, @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
        return match.Success && Guid.TryParse(match.Value, out var value) ? value : throw new InvalidOperationException("Не удалось определить GUID: " + description + ".");
    }

    private static Guid? FindUltimatePerformanceGuid(string output)
    {
        foreach (var line in output.Split(new[] { "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.Contains("Ultimate Performance", StringComparison.OrdinalIgnoreCase) && !line.Contains("Максимальная производительность", StringComparison.OrdinalIgnoreCase)) continue;
            var match = Regex.Match(line, @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
            if (match.Success && Guid.TryParse(match.Value, out var value)) return value;
        }
        return null;
    }

    public async Task<UltimatePerformancePlanState> ReadUltimatePerformancePlanStateAsync()
    {
        var active = ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "активная схема");
        var target = FindUltimatePerformanceGuid(await RunPowerCfgAsync("/list"));
        return new UltimatePerformancePlanState(target.HasValue && active == target.Value, File.Exists(UltimatePerformanceBackupPath));
    }

    public async Task EnableUltimatePerformancePlanAsync()
    {
        if (File.Exists(UltimatePerformanceBackupPath)) throw new InvalidOperationException("Сначала восстановите предыдущую схему питания.");
        var previous = ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "активная схема");
        var target = FindUltimatePerformanceGuid(await RunPowerCfgAsync("/list"));
        if (!target.HasValue) target = ParsePowerCfgGuid(await RunPowerCfgAsync("/duplicatescheme", "e9a42b02-d5df-448d-aa00-03f14749eb61"), "созданная схема");
        if (target.Value == previous) return;
        Directory.CreateDirectory(Path.GetDirectoryName(UltimatePerformanceBackupPath)!);
        await File.WriteAllTextAsync(UltimatePerformanceBackupPath, previous.ToString("D"));
        try
        {
            await RunPowerCfgAsync("/setactive", target.Value.ToString("D"));
            if (ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "активная схема") != target.Value)
                throw new InvalidOperationException("Windows не подтвердила включение схемы максимальной производительности.");
        }
        catch (Exception applyException)
        {
            try
            {
                await RunPowerCfgAsync("/setactive", previous.ToString("D"));
                if (ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "восстановленная схема") != previous)
                    throw new InvalidOperationException("Исходная схема не восстановлена.");
                File.Delete(UltimatePerformanceBackupPath);
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException("Не удалось включить схему и подтвердить возврат предыдущей. Резервная копия сохранена.", applyException, rollbackException);
            }
            throw;
        }
    }

    public async Task RestorePreviousPowerPlanAsync()
    {
        if (!File.Exists(UltimatePerformanceBackupPath)) throw new InvalidOperationException("Резервная копия предыдущей схемы не найдена.");
        var value = (await File.ReadAllTextAsync(UltimatePerformanceBackupPath)).Trim();
        if (!Guid.TryParse(value, out var previous)) throw new InvalidOperationException("Резервная копия схемы повреждена.");
        await RunPowerCfgAsync("/setactive", previous.ToString("D"));
        if (ParsePowerCfgGuid(await RunPowerCfgAsync("/getactivescheme"), "восстановленная схема") != previous)
            throw new InvalidOperationException("Windows не подтвердила восстановление предыдущей схемы.");
        File.Delete(UltimatePerformanceBackupPath);
    }

    public async Task<AdvancedBootOptionsState> ReadAdvancedBootOptionsStateAsync()
    {
        const string script = @"
$output = & bcdedit.exe /enum '{globalsettings}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($output -join ' ')) }
$match = [regex]::Match(($output -join [Environment]::NewLine), '(?im)^\s*advancedoptions\s+(Yes|No|true|false)\s*$')
if (-not $match.Success) { 'Absent' } else { $match.Groups[1].Value }
";
        var value = (await RunPowerShellAsync(script)).Trim();
        bool? enabled = value.Equals("Yes", StringComparison.OrdinalIgnoreCase) || value.Equals("true", StringComparison.OrdinalIgnoreCase) ? true :
            value.Equals("No", StringComparison.OrdinalIgnoreCase) || value.Equals("false", StringComparison.OrdinalIgnoreCase) ? false :
            value.Equals("Absent", StringComparison.OrdinalIgnoreCase) ? null :
            throw new InvalidOperationException("Не удалось распознать advancedoptions.");
        return new AdvancedBootOptionsState(enabled, File.Exists(AdvancedBootOptionsBackupPath));
    }

    private async Task ApplyAdvancedBootValueAsync(string value)
    {
        if (value is not ("Absent" or "Yes" or "No" or "true" or "false")) throw new InvalidOperationException("Недопустимое значение advancedoptions.");
        var script = value == "Absent"
            ? @"
$output = & bcdedit.exe /enum '{globalsettings}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($output -join ' ')) }
$match = [regex]::Match(($output -join [Environment]::NewLine), '(?im)^\s*advancedoptions\s+(Yes|No|true|false)\s*$')
if ($match.Success) {
    & bcdedit.exe /deletevalue '{globalsettings}' advancedoptions 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось удалить advancedoptions.' }
}
"
            : "$value = '" + value + @"'
& bcdedit.exe /set '{globalsettings}' advancedoptions $value 2>&1 | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'BCDEdit не смог изменить advancedoptions.' }
";
        await RunElevatedPowerShellAsync(script);
        var actual = await ReadAdvancedBootOptionsStateAsync();
        var expected = value == "Absent" ? (bool?)null : value == "Yes" || value == "true";
        if (actual.Enabled != expected) throw new InvalidOperationException("Windows не подтвердила advancedoptions.");
    }

    public async Task SetAdvancedBootOptionsAsync(bool enabled)
    {
        var previous = await ReadAdvancedBootOptionsStateAsync();
        var hadBackup = File.Exists(AdvancedBootOptionsBackupPath);
        if (!hadBackup)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(AdvancedBootOptionsBackupPath)!);
            await File.WriteAllTextAsync(AdvancedBootOptionsBackupPath, previous.Enabled switch { true => "Yes", false => "No", null => "Absent" });
        }
        try { await ApplyAdvancedBootValueAsync(enabled ? "Yes" : "No"); }
        catch (OperationCanceledException)
        {
            if (!hadBackup && File.Exists(AdvancedBootOptionsBackupPath))
                File.Delete(AdvancedBootOptionsBackupPath);
            throw;
        }
        catch (Exception applyException)
        {
            try
            {
                var rollbackValue = previous.Enabled switch { true => "Yes", false => "No", null => "Absent" };
                await ApplyAdvancedBootValueAsync(rollbackValue);
                if (!hadBackup && File.Exists(AdvancedBootOptionsBackupPath))
                    File.Delete(AdvancedBootOptionsBackupPath);
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException("Не удалось изменить advancedoptions и подтвердить возврат состояния до операции. Резервная копия сохранена.", applyException, rollbackException);
            }
            throw;
        }
    }

    public async Task RestoreAdvancedBootOptionsAsync()
    {
        if (!File.Exists(AdvancedBootOptionsBackupPath)) throw new InvalidOperationException("Резервная копия advancedoptions не найдена.");
        var saved = (await File.ReadAllTextAsync(AdvancedBootOptionsBackupPath)).Trim();
        await ApplyAdvancedBootValueAsync(saved);
        File.Delete(AdvancedBootOptionsBackupPath);
    }

    public async Task<WindowsPerformanceSnapshot> ReadPerformanceSnapshotAsync()
    {
        const string script = @"
function Read-Index($subgroup, $setting) {
  $query = & powercfg.exe /query SCHEME_CURRENT $subgroup $setting 2>&1
  if ($LASTEXITCODE -ne 0) { throw ('powercfg /query failed: ' + ($query -join ' ')) }
  $text = $query -join ' '
  $indexes = [regex]::Matches($text, '0x([0-9a-fA-F]+)')
  if ($indexes.Count -lt 2) {
    throw ('Could not parse AC/DC indexes from powercfg output: ' + $text)
  }
  $ac = $indexes[$indexes.Count - 2].Groups[1].Value
  $dc = $indexes[$indexes.Count - 1].Groups[1].Value
  return @([Convert]::ToInt64($ac, 16), [Convert]::ToInt64($dc, 16))
}
$processor = Read-Index '54533251-82be-4824-96c1-47b60b740d00' 'bc5038f7-23e0-4960-96da-33abaf5935ec'
$sleep = Read-Index '238c9fa8-0aad-41ed-83f4-97be242c8f20' '29f6c1db-86da-48c5-9fdb-f2b67b1f44da'
$display = Read-Index '7516b95f-f776-4464-8c53-06167f40cc99' '3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e'
'{0}|{1}|{2}|{3}|{4}|{5}' -f $processor[0],$processor[1],$sleep[0],$sleep[1],$display[0],$display[1]
";
        var output = (await RunPowerShellAsync(script)).Trim();
        var values = output.Split('|');
        if (values.Length != 6 || values.Any(value => !int.TryParse(value, out _)))
            throw new InvalidOperationException("Не удалось прочитать все параметры активной схемы электропитания.");

        var numbers = values.Select(value => int.Parse(value, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        if (numbers[0] is < 1 or > 100 || numbers[1] is < 1 or > 100 ||
            numbers.Skip(2).Any(value => value < 0))
            throw new InvalidOperationException("Windows вернула некорректные значения схемы электропитания.");

        return new WindowsPerformanceSnapshot(numbers[0], numbers[1], numbers[2], numbers[3],
            numbers[4], numbers[5], File.Exists(PowerTimerBackupPath));
    }

    public async Task SetProcessorLimitAsync(int percent)
    {
        if (percent is < 10 or > 100)
            throw new ArgumentOutOfRangeException(nameof(percent), "Процент должен быть от 10 до 100.");

        var before = await ReadPerformanceSnapshotAsync();
        try
        {
            await SetProcessorLimitValuesAsync(percent, percent);
            var actual = await ReadPerformanceSnapshotAsync();
            if (actual.ProcessorAcPercent != percent || actual.ProcessorDcPercent != percent)
                throw new InvalidOperationException("Windows не подтвердила новое ограничение процессора для обоих режимов питания.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception applyException)
        {
            try
            {
                await SetProcessorLimitValuesAsync(before.ProcessorAcPercent, before.ProcessorDcPercent);
                var restored = await ReadPerformanceSnapshotAsync();
                if (restored.ProcessorAcPercent != before.ProcessorAcPercent ||
                    restored.ProcessorDcPercent != before.ProcessorDcPercent)
                    throw new InvalidOperationException("Windows не подтвердила восстановление исходных ограничений процессора.");
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Не удалось применить ограничение процессора, а автоматическое восстановление исходных значений не подтверждено.",
                    applyException, rollbackException);
            }

            throw;
        }
    }

    private static Task SetProcessorLimitValuesAsync(int acPercent, int dcPercent)
    {
        if (acPercent is < 1 or > 100 || dcPercent is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(acPercent), "Исходные значения процессора вне допустимого диапазона.");

        const string subgroup = "54533251-82be-4824-96c1-47b60b740d00";
        const string setting = "bc5038f7-23e0-4960-96da-33abaf5935ec";
        var ac = acPercent.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var dc = dcPercent.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return RunElevatedPowerShellAsync(
            $"powercfg.exe /setacvalueindex SCHEME_CURRENT {subgroup} {setting} {ac}; " +
            $"if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось задать ограничение процессора для сети.' }}; " +
            $"powercfg.exe /setdcvalueindex SCHEME_CURRENT {subgroup} {setting} {dc}; " +
            $"if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось задать ограничение процессора для батареи.' }}; " +
            "powercfg.exe /setactive SCHEME_CURRENT; if ($LASTEXITCODE -ne 0) { throw 'Не удалось активировать схему электропитания.' }");
    }

    public async Task DisablePowerTimersAsync()
    {
        var current = await ReadPerformanceSnapshotAsync();
        if (current.AllPowerTimersDisabled)
            return;

        var directory = Path.GetDirectoryName(PowerTimerBackupPath)!;
        Directory.CreateDirectory(directory);
        var backup = new[]
        {
            current.SleepAcSeconds, current.SleepDcSeconds,
            current.DisplayAcSeconds, current.DisplayDcSeconds
        };
        var tempPath = PowerTimerBackupPath + ".tmp";
        await File.WriteAllTextAsync(tempPath, JsonSerializer.Serialize(backup));
        File.Move(tempPath, PowerTimerBackupPath, true);

        try
        {
            await SetPowerTimersAsync(0, 0, 0, 0);
            var applied = await ReadPerformanceSnapshotAsync();
            if (!applied.AllPowerTimersDisabled)
                throw new InvalidOperationException("Windows не подтвердила отключение всех таймеров сна и дисплея.");
        }
        catch (OperationCanceledException)
        {
            try { File.Delete(PowerTimerBackupPath); } catch (IOException) { }
            throw;
        }
        catch (Exception applyException)
        {
            try
            {
                await SetPowerTimersAsync(
                    current.SleepAcSeconds, current.SleepDcSeconds,
                    current.DisplayAcSeconds, current.DisplayDcSeconds);
                var restored = await ReadPerformanceSnapshotAsync();
                if (restored.SleepAcSeconds != current.SleepAcSeconds ||
                    restored.SleepDcSeconds != current.SleepDcSeconds ||
                    restored.DisplayAcSeconds != current.DisplayAcSeconds ||
                    restored.DisplayDcSeconds != current.DisplayDcSeconds)
                    throw new InvalidOperationException("Windows не подтвердила возврат исходных таймеров.");
                File.Delete(PowerTimerBackupPath);
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Не удалось отключить таймеры, а автоматический откат не подтверждён. Файл резервной копии сохранён: " +
                    PowerTimerBackupPath, applyException, rollbackException);
            }

            throw;
        }
    }

    public async Task RestorePowerTimersAsync()
    {
        if (!File.Exists(PowerTimerBackupPath))
            throw new InvalidOperationException("Assistant не сохранял исходные таймеры. Чтобы не подменять ваши настройки значениями по умолчанию, автоматическое восстановление отменено.");

        var backup = JsonSerializer.Deserialize<int[]>(await File.ReadAllTextAsync(PowerTimerBackupPath));
        if (backup is not { Length: 4 } || backup.Any(value => value < 0))
            throw new InvalidOperationException("Файл сохранённых таймеров повреждён. Исходные значения не применены.");

        var before = await ReadPerformanceSnapshotAsync();
        try
        {
            await SetPowerTimersAsync(backup[0], backup[1], backup[2], backup[3]);
            var actual = await ReadPerformanceSnapshotAsync();
            if (actual.SleepAcSeconds != backup[0] || actual.SleepDcSeconds != backup[1] ||
                actual.DisplayAcSeconds != backup[2] || actual.DisplayDcSeconds != backup[3])
                throw new InvalidOperationException("Windows не подтвердила восстановление всех сохранённых таймеров.");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception applyException)
        {
            try
            {
                await SetPowerTimersAsync(
                    before.SleepAcSeconds, before.SleepDcSeconds,
                    before.DisplayAcSeconds, before.DisplayDcSeconds);
                var restored = await ReadPerformanceSnapshotAsync();
                if (restored.SleepAcSeconds != before.SleepAcSeconds ||
                    restored.SleepDcSeconds != before.SleepDcSeconds ||
                    restored.DisplayAcSeconds != before.DisplayAcSeconds ||
                    restored.DisplayDcSeconds != before.DisplayDcSeconds)
                    throw new InvalidOperationException("Windows не подтвердила возврат параметров, существовавших до восстановления.");
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Не удалось восстановить сохранённые таймеры, а возврат предыдущего состояния также не подтверждён. Резервная копия сохранена: " +
                    PowerTimerBackupPath, applyException, rollbackException);
            }

            throw;
        }

        File.Delete(PowerTimerBackupPath);
    }

    private static Task SetPowerTimersAsync(int sleepAc, int sleepDc, int displayAc, int displayDc)
    {
        const string sleepGroup = "238c9fa8-0aad-41ed-83f4-97be242c8f20";
        const string sleepSetting = "29f6c1db-86da-48c5-9fdb-f2b67b1f44da";
        const string displayGroup = "7516b95f-f776-4464-8c53-06167f40cc99";
        const string displaySetting = "3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e";
        return RunElevatedPowerShellAsync(
            $"powercfg.exe /setacvalueindex SCHEME_CURRENT {sleepGroup} {sleepSetting} {sleepAc}; if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось изменить таймер сна для сети.' }}; " +
            $"powercfg.exe /setdcvalueindex SCHEME_CURRENT {sleepGroup} {sleepSetting} {sleepDc}; if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось изменить таймер сна для батареи.' }}; " +
            $"powercfg.exe /setacvalueindex SCHEME_CURRENT {displayGroup} {displaySetting} {displayAc}; if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось изменить таймер дисплея для сети.' }}; " +
            $"powercfg.exe /setdcvalueindex SCHEME_CURRENT {displayGroup} {displaySetting} {displayDc}; if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось изменить таймер дисплея для батареи.' }}; " +
            "powercfg.exe /setactive SCHEME_CURRENT; if ($LASTEXITCODE -ne 0) { throw 'Не удалось активировать схему электропитания.' }");
    }
    public Task InstallLocalGroupPolicyEditorAsync() => RunElevatedPowerShellAsync(@"
$gpedit = Join-Path $env:SystemRoot 'System32\gpedit.msc'
if (Test-Path -LiteralPath $gpedit -ErrorAction Stop) { return }
$packageRoot = Join-Path $env:SystemRoot 'servicing\Packages'
$extensions = @(Get-ChildItem -LiteralPath $packageRoot -Filter 'Microsoft-Windows-GroupPolicy-ClientExtensions-Package~3*.mum' -File -ErrorAction Stop)
$tools = @(Get-ChildItem -LiteralPath $packageRoot -Filter 'Microsoft-Windows-GroupPolicy-ClientTools-Package~3*.mum' -File -ErrorAction Stop)
$packages = @($extensions + $tools)
if ($packages.Count -eq 0) { throw 'В локальном хранилище Windows не найдены пакеты редактора групповой политики.' }
$restartRequired = $false
$installedPackages = @()
foreach ($item in $packages) {
    & dism.exe /Online /Add-Package ('/PackagePath:' + $item.FullName) /NoRestart
    $code = $LASTEXITCODE
    if ($code -eq 0) {
        $installedPackages += $item.Name
    } elseif ($code -eq 3010) {
        $installedPackages += $item.Name
        $restartRequired = $true
    } else {
        $partial = if ($installedPackages.Count -gt 0) {
            ' Уже установлены пакеты: ' + ($installedPackages -join ', ') + '. Система находится в частично изменённом состоянии; проверьте компоненты после перезагрузки.'
        } else { '' }
        throw ('DISM не смог установить пакет ' + $item.Name + '. Код: ' + $code + '.' + $partial)
    }
}
if (-not (Test-Path -LiteralPath $gpedit -ErrorAction Stop) -and -not $restartRequired) { throw 'DISM завершился, но gpedit.msc не появился.' }
if ($restartRequired) { exit 3010 }
");

    public Task<bool> GetDirectPlayEnabledAsync()
    {
        using var searcher = new ManagementObjectSearcher(
            "SELECT InstallState FROM Win32_OptionalFeature WHERE Name='DirectPlay'");
        using var features = searcher.Get();
        foreach (ManagementObject feature in features)
        {
            using (feature)
                return Task.FromResult(Convert.ToInt32(feature["InstallState"] ?? 0) == 1);
        }

        return Task.FromResult(false);
    }

    public Task InstallDirectPlayAsync() => RunElevatedPowerShellAsync(@"
$result = Enable-WindowsOptionalFeature -Online -FeatureName DirectPlay -All -NoRestart -ErrorAction Stop
$state = [string](Get-WindowsOptionalFeature -Online -FeatureName DirectPlay -ErrorAction Stop).State
if ($state -eq 'EnablePending') { exit 3010 }
if ($state -ne 'Enabled') { throw ('DirectPlay не включён. Состояние: ' + $state) }
");

    public Task InstallNetFx3Async() => RunElevatedPowerShellAsync(@"
$result = Enable-WindowsOptionalFeature -Online -FeatureName NetFx3 -All -NoRestart -ErrorAction Stop
$state = [string](Get-WindowsOptionalFeature -Online -FeatureName NetFx3 -ErrorAction Stop).State
if ($state -eq 'EnablePending') { exit 3010 }
if ($state -ne 'Enabled') { throw ('.NET Framework 3.5 не включён. Состояние: ' + $state) }
");

    public Task EnablePhotoViewerAsync() => RunElevatedPowerShellAsync(@"
$applicationKey = 'HKLM:\SOFTWARE\Classes\Applications\photoviewer.dll\shell\open'
$commandKey = Join-Path $applicationKey 'command'
New-Item -Path $applicationKey -Force -ErrorAction Stop | Out-Null
New-ItemProperty -LiteralPath $applicationKey -Name 'MuiVerb' -Value '@photoviewer.dll,-3043' -PropertyType String -Force -ErrorAction Stop | Out-Null
New-Item -Path $commandKey -Force -ErrorAction Stop | Out-Null
$command = '%SystemRoot%\System32\rundll32.exe ""%ProgramFiles%\Windows Photo Viewer\PhotoViewer.dll"", ImageView_Fullscreen %1'
$commandRegistryKey = Get-Item -LiteralPath $commandKey -ErrorAction Stop
$commandRegistryKey.SetValue('', $command, [Microsoft.Win32.RegistryValueKind]::ExpandString)
$actualCommand = $commandRegistryKey.GetValue('', $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
$actualKind = $commandRegistryKey.GetValueKind('')
if ($actualCommand -ne $command -or $actualKind -ne [Microsoft.Win32.RegistryValueKind]::ExpandString) {
  throw 'Не удалось зарегистрировать команду запуска Windows Photo Viewer.'
}

$base = 'HKLM:\SOFTWARE\Microsoft\Windows Photo Viewer\Capabilities\FileAssociations'
New-Item -Path $base -Force -ErrorAction Stop | Out-Null
$extensions = @('.jpg','.jpeg','.png','.bmp','.gif','.tif','.tiff')
foreach ($extension in $extensions) {
  New-ItemProperty -LiteralPath $base -Name $extension -Value 'PhotoViewer.FileAssoc.Tiff' -PropertyType String -Force -ErrorAction Stop | Out-Null
}
$missing = @()
$associationKey = Get-Item -LiteralPath $base -ErrorAction Stop
foreach ($extension in $extensions) {
  if ($associationKey.GetValueNames() -notcontains $extension) {
    $missing += $extension
    continue
  }
  $actual = $associationKey.GetValue($extension)
  if ($actual -ne 'PhotoViewer.FileAssoc.Tiff') { $missing += $extension }
}
if ($missing.Count -gt 0) { throw ('Не удалось зарегистрировать расширения: ' + ($missing -join ', ')) }
");

    public Task EnablePowerShellScriptsAsync() => RunPowerShellAsync(@"
Set-ExecutionPolicy -Scope CurrentUser -ExecutionPolicy RemoteSigned -Force
$userPolicy = Get-ExecutionPolicy -Scope CurrentUser
$effectivePolicy = Get-ExecutionPolicy
if ($userPolicy -ne 'RemoteSigned') {
    throw ('Не удалось установить ExecutionPolicy для текущего пользователя. Текущее значение: ' + $userPolicy)
}
if ($effectivePolicy -notin @('RemoteSigned', 'Unrestricted', 'Bypass')) {
    throw ('Политика PowerShell более высокого приоритета блокирует запуск неподписанных сценариев. Эффективная политика: ' + $effectivePolicy)
}
");

    public async Task DisableXboxDvrAsync()
    {
        static (bool Exists, object? Value, RegistryValueKind Kind) ReadUserValue(string subKeyPath, string valueName)
        {
            using var key = Registry.CurrentUser.OpenSubKey(subKeyPath, writable: false);
            if (key is null || !key.GetValueNames().Contains(valueName, StringComparer.OrdinalIgnoreCase))
                return (false, null, RegistryValueKind.DWord);
            return (true, key.GetValue(valueName), key.GetValueKind(valueName));
        }

        static void RestoreUserValue(string subKeyPath, string valueName, (bool Exists, object? Value, RegistryValueKind Kind) previous)
        {
            using var key = Registry.CurrentUser.CreateSubKey(subKeyPath, writable: true)
                ?? throw new InvalidOperationException("Не удалось открыть пользовательский раздел реестра для отката.");
            if (previous.Exists)
                key.SetValue(valueName, previous.Value!, previous.Kind);
            else
                key.DeleteValue(valueName, throwOnMissingValue: false);
        }

        const string gameConfigPath = @"System\GameConfigStore";
        const string gameDvrPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR";
        var previousGameDvrEnabled = ReadUserValue(gameConfigPath, "GameDVR_Enabled");
        var previousAppCaptureEnabled = ReadUserValue(gameDvrPath, "AppCaptureEnabled");

        try
        {
            // Apply per-user settings in the interactive user's hive before requesting elevation.
            await RunPowerShellAsync(@"
$gameConfig = 'HKCU:\System\GameConfigStore'
$gameDvr = 'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR'
New-Item -Path $gameConfig -Force -ErrorAction Stop | Out-Null
New-Item -Path $gameDvr -Force -ErrorAction Stop | Out-Null
New-ItemProperty -LiteralPath $gameConfig -Name 'GameDVR_Enabled' -Value 0 -PropertyType DWord -Force -ErrorAction Stop | Out-Null
New-ItemProperty -LiteralPath $gameDvr -Name 'AppCaptureEnabled' -Value 0 -PropertyType DWord -Force -ErrorAction Stop | Out-Null
$a = (Get-ItemProperty -LiteralPath $gameConfig -Name 'GameDVR_Enabled' -ErrorAction Stop).GameDVR_Enabled
$b = (Get-ItemProperty -LiteralPath $gameDvr -Name 'AppCaptureEnabled' -ErrorAction Stop).AppCaptureEnabled
if ($a -ne 0 -or $b -ne 0) { throw 'Windows не подтвердила отключение Game DVR для текущего пользователя.' }
");

            await RunElevatedPowerShellAsync(@"
$gameDvrPolicy = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\GameDVR'
$keyExisted = Test-Path -LiteralPath $gameDvrPolicy -ErrorAction Stop
$previousKey = if ($keyExisted) { Get-Item -LiteralPath $gameDvrPolicy -ErrorAction Stop } else { $null }
$hadValue = $keyExisted -and $previousKey.GetValueNames() -contains 'AllowGameDVR'
$previousValue = if ($hadValue) { $previousKey.GetValue('AllowGameDVR') } else { $null }
$previousKind = if ($hadValue) { $previousKey.GetValueKind('AllowGameDVR') } else { [Microsoft.Win32.RegistryValueKind]::DWord }
try {
    New-Item -Path $gameDvrPolicy -Force -ErrorAction Stop | Out-Null
    New-ItemProperty -LiteralPath $gameDvrPolicy -Name 'AllowGameDVR' -Value 0 -PropertyType DWord -Force -ErrorAction Stop | Out-Null
    $actual = (Get-ItemProperty -LiteralPath $gameDvrPolicy -Name 'AllowGameDVR' -ErrorAction Stop).AllowGameDVR
    if ($actual -ne 0) { throw 'Windows не подтвердила отключение Game DVR в системной политике.' }
}
catch {
    $applyError = $_.Exception.Message
    try {
        if ($hadValue) {
            $restoreKey = Get-Item -LiteralPath $gameDvrPolicy -ErrorAction Stop
            $restoreKey.SetValue('AllowGameDVR', $previousValue, $previousKind)
        } else {
            Remove-ItemProperty -LiteralPath $gameDvrPolicy -Name 'AllowGameDVR' -ErrorAction SilentlyContinue
        }
        $verifyKey = Get-Item -LiteralPath $gameDvrPolicy -ErrorAction Stop
        $valueStillExists = $verifyKey.GetValueNames() -contains 'AllowGameDVR'
        if ($hadValue) {
            if (-not $valueStillExists -or $verifyKey.GetValue('AllowGameDVR') -ne $previousValue -or $verifyKey.GetValueKind('AllowGameDVR') -ne $previousKind) {
                throw 'Исходное значение системной политики Game DVR не восстановлено.'
            }
        } elseif ($valueStillExists) {
            throw 'Временная системная политика Game DVR осталась после отката.'
        }
    }
    catch {
        throw ('Не удалось применить системную политику Game DVR: ' + $applyError + '. Не удалось вернуть исходное значение: ' + $_.Exception.Message)
    }
    throw $applyError
}
");
        }
        catch (Exception applyException)
        {
            try
            {
                RestoreUserValue(gameConfigPath, "GameDVR_Enabled", previousGameDvrEnabled);
                RestoreUserValue(gameDvrPath, "AppCaptureEnabled", previousAppCaptureEnabled);
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Отключение Game DVR завершилось ошибкой; пользовательские параметры не удалось полностью вернуть. Проверьте GameDVR_Enabled и AppCaptureEnabled в HKCU.",
                    applyException,
                    rollbackException);
            }

            throw;
        }
    }

    private static string HyperVForceDisableBackupPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "WindowsSettings", "hyperv-force-disable-backup.json");

    public bool HasHyperVForceDisableBackup() => File.Exists(HyperVForceDisableBackupPath);

    public async Task ForceDisableHyperVAsync()
    {
        if (File.Exists(HyperVForceDisableBackupPath))
            throw new InvalidOperationException("Исходное значение BCD уже сохранено. Сначала восстановите его.");

        var backupPath = HyperVForceDisableBackupPath.Replace("'", "''");
        var script = "$backupPath = '" + backupPath + @"'
if (Test-Path -LiteralPath $backupPath) { throw 'Резервная копия BCD уже существует.' }
$bcdBeforeOutput = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD до изменения: ' + ($bcdBeforeOutput -join ' ')) }
$bcdBeforeText = $bcdBeforeOutput -join [Environment]::NewLine
$bcdBeforeMatch = [regex]::Match($bcdBeforeText, '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
$bcdHadExplicitValue = $bcdBeforeMatch.Success
$bcdPreviousValue = if ($bcdHadExplicitValue) { $bcdBeforeMatch.Groups[1].Value } else { $null }
$document = [pscustomobject]@{
    BcdHadExplicitValue = $bcdHadExplicitValue
    BcdPreviousValue = $bcdPreviousValue
}
New-Item -ItemType Directory -Path (Split-Path -Parent $backupPath) -Force -ErrorAction Stop | Out-Null
ConvertTo-Json -InputObject $document -Depth 3 | Set-Content -LiteralPath $backupPath -Encoding UTF8 -ErrorAction Stop
try {
    & bcdedit.exe /set '{current}' hypervisorlaunchtype Off
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось установить hypervisorlaunchtype Off в BCD.' }

    $verifyOutput = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD после изменения: ' + ($verifyOutput -join ' ')) }
    $verifyMatch = [regex]::Match(($verifyOutput -join [Environment]::NewLine), '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
    if (-not $verifyMatch.Success -or $verifyMatch.Groups[1].Value -ne 'Off') {
        throw 'Windows не подтвердила hypervisorlaunchtype Off.'
    }
}
catch {
    $applyError = $_.Exception.Message
    try {
        if ($bcdHadExplicitValue) {
            & bcdedit.exe /set '{current}' hypervisorlaunchtype ([string]$bcdPreviousValue)
            if ($LASTEXITCODE -ne 0) { throw 'Не удалось вернуть прежнее значение hypervisorlaunchtype.' }
        }
        else {
            & bcdedit.exe /deletevalue '{current}' hypervisorlaunchtype 2>$null
            if ($LASTEXITCODE -notin @(0, 1)) { throw 'Не удалось удалить временный hypervisorlaunchtype.' }
        }

        $rollbackOutput = & bcdedit.exe /enum '{current}' 2>&1
        if ($LASTEXITCODE -ne 0) { throw 'Не удалось проверить восстановленный BCD.' }
        $rollbackMatch = [regex]::Match(($rollbackOutput -join [Environment]::NewLine), '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
        if ($bcdHadExplicitValue) {
            if (-not $rollbackMatch.Success -or $rollbackMatch.Groups[1].Value -ne [string]$bcdPreviousValue) {
                throw 'Исходное значение hypervisorlaunchtype не подтверждено.'
            }
        }
        elseif ($rollbackMatch.Success) {
            throw 'Временный hypervisorlaunchtype остался в BCD.'
        }
        Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
    }
    catch {
        throw ('Отключение запуска гипервизора не выполнено: ' + $applyError +
            '. Ошибка восстановления BCD: ' + $_.Exception.Message + '. Резервная копия сохранена.')
    }
    throw ('Отключение запуска гипервизора отменено; исходный BCD восстановлен. Причина: ' + $applyError)
}
";
        await RunElevatedPowerShellAsync(script);
        if (!File.Exists(HyperVForceDisableBackupPath))
            throw new InvalidOperationException("Резервная копия BCD не найдена после изменения.");
    }

    public async Task RestoreHyperVStartupAsync()
    {
        if (!File.Exists(HyperVForceDisableBackupPath))
        {
            await RunElevatedPowerShellAsync(@"
$output = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD перед восстановлением: ' + ($output -join ' ')) }
if ($output | Where-Object { $_ -match '^\s*hypervisorlaunchtype\s+' }) {
    & bcdedit.exe /deletevalue '{current}' hypervisorlaunchtype
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось восстановить стандартное значение hypervisorlaunchtype.' }
}
$verify = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD после восстановления: ' + ($verify -join ' ')) }
if ($verify | Where-Object { $_ -match '^\s*hypervisorlaunchtype\s+' }) {
    throw 'Параметр hypervisorlaunchtype всё ещё присутствует в BCD.'
}
");
            return;
        }

        var backupPath = HyperVForceDisableBackupPath.Replace("'", "''");
        var script = "$backupPath = '" + backupPath + @"'
$document = Get-Content -LiteralPath $backupPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop

# Backward compatibility: older Assistant versions also changed the optional feature.
if ($document.PSObject.Properties.Name -contains 'FeatureState') {
    $currentFeature = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
    if ($currentFeature -in @('EnablePending', 'DisablePending')) {
        throw 'Сначала перезагрузите Windows, чтобы завершить прежнее изменение компонента Hyper-V.'
    }
    switch ([string]$document.FeatureState) {
        'Enabled' {
            if ($currentFeature -ne 'Enabled') {
                Enable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -All -NoRestart -ErrorAction Stop | Out-Null
            }
        }
        'Disabled' {
            if ($currentFeature -eq 'DisabledWithPayloadRemoved') {
                throw 'Hyper-V payload был удалён после создания резервной копии; для точного восстановления нужен исходный источник компонентов Windows.'
            }
            if ($currentFeature -ne 'Disabled') {
                Disable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -NoRestart -ErrorAction Stop | Out-Null
            }
        }
        'DisabledWithPayloadRemoved' {
            if ($currentFeature -ne 'DisabledWithPayloadRemoved') {
                Disable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -Remove -NoRestart -ErrorAction Stop | Out-Null
            }
        }
        default { throw ('Неизвестное сохранённое состояние Hyper-V: ' + $document.FeatureState) }
    }
    $featureAfter = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
    if ($featureAfter -in @('EnablePending', 'DisablePending')) { exit 3010 }
    if ($featureAfter -ne [string]$document.FeatureState) {
        throw ('Не восстановлено прежнее состояние компонента Hyper-V: ' + $featureAfter)
    }
}

$bcdOutput = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD перед восстановлением: ' + ($bcdOutput -join ' ')) }
$bcdText = $bcdOutput -join [Environment]::NewLine
$bcdMatch = [regex]::Match($bcdText, '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
if ($document.BcdHadExplicitValue) {
    & bcdedit.exe /set '{current}' hypervisorlaunchtype ([string]$document.BcdPreviousValue)
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось восстановить прежнее значение hypervisorlaunchtype.' }
}
elseif ($bcdMatch.Success) {
    & bcdedit.exe /deletevalue '{current}' hypervisorlaunchtype
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось удалить hypervisorlaunchtype.' }
}
$verifyOutput = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD после восстановления: ' + ($verifyOutput -join ' ')) }
$verifyMatch = [regex]::Match(($verifyOutput -join [Environment]::NewLine), '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
if ($document.BcdHadExplicitValue) {
    if (-not $verifyMatch.Success -or $verifyMatch.Groups[1].Value -ne [string]$document.BcdPreviousValue) {
        throw 'Исходное значение hypervisorlaunchtype не подтверждено.'
    }
}
elseif ($verifyMatch.Success) {
    throw 'Параметр hypervisorlaunchtype остался в BCD после восстановления.'
}
Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
";
        await RunElevatedPowerShellAsync(script);
        if (File.Exists(HyperVForceDisableBackupPath))
            throw new InvalidOperationException("Резервная копия BCD не удалена после восстановления.");
    }

    public Task CleanupWinSxsAsync() => RunElevatedPowerShellAsync(
        "dism.exe /Online /Cleanup-Image /StartComponentCleanup");

    public Task CleanupWinSxsResetBaseAsync() => RunElevatedPowerShellAsync(
        "dism.exe /Online /Cleanup-Image /StartComponentCleanup /ResetBase");

    private static string PagingFileBackupPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "paging-file-backup.json");

    public bool HasPagingFileBackup => File.Exists(PagingFileBackupPath);

    public async Task<string> ReadPagingFileStateAsync()
    {
        var output = await RunPowerShellAsync(@"
$computer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
$settings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
if ($computer.AutomaticManagedPagefile) { 'AUTOMATIC' }
elseif ($settings.Count -eq 0) { 'DISABLED' }
else { 'CUSTOM' }
");
        return output.Trim();
    }

    public Task DisablePagingFileAsync()
    {
        var backupPath = PagingFileBackupPath.Replace("'", "''");
        var script = @"
$backupPath = '" + backupPath + @"'
$directory = Split-Path -Parent $backupPath
New-Item -ItemType Directory -Path $directory -Force -ErrorAction Stop | Out-Null
if (Test-Path -LiteralPath $backupPath -ErrorAction Stop) {
    throw 'Резервная копия уже существует. Сначала восстановите исходную конфигурацию.'
}
$computer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
$settings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
$backup = [pscustomobject]@{
    AutomaticManagedPagefile = [bool]$computer.AutomaticManagedPagefile
    Settings = @($settings | ForEach-Object {
        [pscustomobject]@{ Name = [string]$_.Name; InitialSize = [uint32]$_.InitialSize; MaximumSize = [uint32]$_.MaximumSize }
    })
}
$backup | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $backupPath -Encoding UTF8 -ErrorAction Stop
try {
    Set-CimInstance -InputObject $computer -Property @{ AutomaticManagedPagefile = $false } -ErrorAction Stop | Out-Null
    $currentSettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
    foreach ($setting in $currentSettings) { Remove-CimInstance -InputObject $setting -ErrorAction Stop }
    $verifyComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
    $verifySettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
    if ($verifyComputer.AutomaticManagedPagefile -or $verifySettings.Count -ne 0) {
        throw 'Windows не подтвердила отключение файла подкачки.'
    }
}
catch {
    $applyError = $_.Exception.Message
    try {
        $restoreComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
        $existing = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
        foreach ($item in $existing) { Remove-CimInstance -InputObject $item -ErrorAction Stop }
        if ([bool]$backup.AutomaticManagedPagefile) {
            Set-CimInstance -InputObject $restoreComputer -Property @{ AutomaticManagedPagefile = $true } -ErrorAction Stop | Out-Null
        }
        else {
            Set-CimInstance -InputObject $restoreComputer -Property @{ AutomaticManagedPagefile = $false } -ErrorAction Stop | Out-Null
            foreach ($item in @($backup.Settings)) {
                New-CimInstance -ClassName Win32_PageFileSetting -Namespace root/cimv2 -Property @{
                    Name = [string]$item.Name; InitialSize = [uint32]$item.InitialSize; MaximumSize = [uint32]$item.MaximumSize
                } -ErrorAction Stop | Out-Null
            }
        }
        $restoredComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
        $restoredSettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
        if ([bool]$restoredComputer.AutomaticManagedPagefile -ne [bool]$backup.AutomaticManagedPagefile -or $restoredSettings.Count -ne @($backup.Settings).Count) {
            throw 'Проверка отката не совпала с резервной копией.'
        }
        Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
    }
    catch {
        throw ($applyError + ' Автоматический откат не завершился: ' + $_.Exception.Message + '. Резервная копия сохранена: ' + $backupPath)
    }
    throw ('Отключение отменено; исходная конфигурация восстановлена. Причина: ' + $applyError)
}
exit 3010
";
        return RunElevatedPowerShellAsync(script);
    }

    public Task RestorePagingFileAsync()
    {
        var backupPath = PagingFileBackupPath.Replace("'", "''");
        var script = @"
$backupPath = '" + backupPath + @"'
if (-not (Test-Path -LiteralPath $backupPath -ErrorAction Stop)) {
    throw 'Резервная копия файла подкачки не найдена. Нечего восстанавливать.'
}
$backup = Get-Content -LiteralPath $backupPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
$computer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
$currentSettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
$currentSnapshot = [pscustomobject]@{
    AutomaticManagedPagefile = [bool]$computer.AutomaticManagedPagefile
    Settings = @($currentSettings | ForEach-Object {
        [pscustomobject]@{ Name = [string]$_.Name; InitialSize = [uint32]$_.InitialSize; MaximumSize = [uint32]$_.MaximumSize }
    })
}
try {
    foreach ($item in $currentSettings) { Remove-CimInstance -InputObject $item -ErrorAction Stop }
    if ([bool]$backup.AutomaticManagedPagefile) {
        Set-CimInstance -InputObject $computer -Property @{ AutomaticManagedPagefile = $true } -ErrorAction Stop | Out-Null
    }
    else {
        Set-CimInstance -InputObject $computer -Property @{ AutomaticManagedPagefile = $false } -ErrorAction Stop | Out-Null
        foreach ($item in @($backup.Settings)) {
            New-CimInstance -ClassName Win32_PageFileSetting -Namespace root/cimv2 -Property @{
                Name = [string]$item.Name; InitialSize = [uint32]$item.InitialSize; MaximumSize = [uint32]$item.MaximumSize
            } -ErrorAction Stop | Out-Null
        }
    }
    $verifyComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
    $verifySettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
    if ([bool]$verifyComputer.AutomaticManagedPagefile -ne [bool]$backup.AutomaticManagedPagefile) {
        throw 'Windows не подтвердила исходный режим управления файлом подкачки.'
    }
    if ($verifySettings.Count -ne @($backup.Settings).Count) {
        throw 'Количество восстановленных файлов подкачки не совпадает с резервной копией.'
    }
    foreach ($expected in @($backup.Settings)) {
        $actual = @($verifySettings | Where-Object { $_.Name -eq $expected.Name })
        if ($actual.Count -ne 1 -or $actual[0].InitialSize -ne $expected.InitialSize -or $actual[0].MaximumSize -ne $expected.MaximumSize) {
            throw ('Не удалось подтвердить восстановление файла подкачки: ' + $expected.Name)
        }
    }
    Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
}
catch {
    $restoreError = $_.Exception.Message
    try {
        $rollbackComputer = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
        $rollbackSettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
        foreach ($item in $rollbackSettings) { Remove-CimInstance -InputObject $item -ErrorAction Stop }
        if ([bool]$currentSnapshot.AutomaticManagedPagefile) {
            Set-CimInstance -InputObject $rollbackComputer -Property @{ AutomaticManagedPagefile = $true } -ErrorAction Stop | Out-Null
        }
        else {
            Set-CimInstance -InputObject $rollbackComputer -Property @{ AutomaticManagedPagefile = $false } -ErrorAction Stop | Out-Null
            foreach ($item in @($currentSnapshot.Settings)) {
                New-CimInstance -ClassName Win32_PageFileSetting -Namespace root/cimv2 -Property @{
                    Name = [string]$item.Name; InitialSize = [uint32]$item.InitialSize; MaximumSize = [uint32]$item.MaximumSize
                } -ErrorAction Stop | Out-Null
            }
        }
        $rollbackVerify = Get-CimInstance -ClassName Win32_ComputerSystem -ErrorAction Stop
        $rollbackVerifySettings = @(Get-CimInstance -ClassName Win32_PageFileSetting -ErrorAction Stop)
        if ([bool]$rollbackVerify.AutomaticManagedPagefile -ne [bool]$currentSnapshot.AutomaticManagedPagefile -or $rollbackVerifySettings.Count -ne @($currentSnapshot.Settings).Count) {
            throw 'Проверка отката не совпала с исходным состоянием.'
        }
    }
    catch {
        throw ($restoreError + ' Откат не завершился: ' + $_.Exception.Message + '. Резервная копия сохранена: ' + $backupPath)
    }
    throw ('Восстановление отменено; предыдущее состояние сохранено. Причина: ' + $restoreError)
}
exit 3010
";
        return RunElevatedPowerShellAsync(script);
    }

    public async Task<bool> ReadBootLogEnabledAsync()
    {
        var output = await RunElevatedPowerShellWithOutputAsync(@"
$result = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($result -join ' ')) }
$result
");
        var match = Regex.Match(output, @"(?im)^\s*bootlog\s+(Yes|No)\s*$");
        if (!match.Success)
            throw new InvalidOperationException("BCDEdit не вернул явное значение bootlog. Состояние нельзя достоверно определить.");
        return string.Equals(match.Groups[1].Value, "Yes", StringComparison.OrdinalIgnoreCase);
    }

    public Task SetBootLogEnabledAsync(bool enabled)
    {
        var desired = enabled ? "Yes" : "No";
        var script = "$desired = '" + desired + "';" + Environment.NewLine + @"
$current = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($current -join ' ')) }
$currentText = $current -join [Environment]::NewLine
$match = [regex]::Match($currentText, '(?im)^\s*bootlog\s+(\S+)')
$hadValue = $match.Success
$previous = if ($hadValue) { $match.Groups[1].Value } else { $null }
try {
    & bcdedit.exe /set '{current}' bootlog $desired
    if ($LASTEXITCODE -ne 0) { throw 'BCDEdit не применил bootlog.' }
    $verify = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось повторно прочитать BCD.' }
    $verifyMatch = [regex]::Match(($verify -join [Environment]::NewLine), '(?im)^\s*bootlog\s+(\S+)')
    if (-not $verifyMatch.Success -or $verifyMatch.Groups[1].Value -ne $desired) {
        throw 'Новое значение bootlog не подтверждено.'
    }
}
catch {
    $applyError = $_.Exception.Message
    if ($hadValue) {
        & bcdedit.exe /set '{current}' bootlog $previous
        if ($LASTEXITCODE -ne 0) { throw ($applyError + ' Откат прежнего bootlog завершился ошибкой.') }
    }
    else {
        & bcdedit.exe /deletevalue '{current}' bootlog
        if ($LASTEXITCODE -notin @(0, 1)) { throw ($applyError + ' Не удалось удалить bootlog при откате.') }
    }
    $restored = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw ($applyError + ' Не удалось проверить откат BCD.') }
    $restoredMatch = [regex]::Match(($restored -join [Environment]::NewLine), '(?im)^\s*bootlog\s+(\S+)')
    if ($hadValue -and (-not $restoredMatch.Success -or $restoredMatch.Groups[1].Value -ne $previous)) {
        throw ($applyError + ' Прежнее значение bootlog не восстановлено.')
    }
    if (-not $hadValue -and $restoredMatch.Success) {
        throw ($applyError + ' Параметр bootlog остался после отката.')
    }
    throw ('Изменение отменено; исходное значение восстановлено. Причина: ' + $applyError)
}
";
        return RunElevatedPowerShellAsync(script);
    }
    private static void ValidateDomainName(string domain)
    {
        if (string.IsNullOrWhiteSpace(domain) || domain.Length > 253 ||
            !Regex.IsMatch(domain, @"^(?=.{1,253}$)(?:[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?)(?:\.(?:[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?))*$"))
            throw new ArgumentException("Введите корректное доменное имя без протокола и пути.", nameof(domain));
    }

    public Task BlockDomainAsync(string domain)
    {
        ValidateDomainName(domain);
        domain = domain.ToLowerInvariant();
        var begin = "# Assistant BEGIN " + domain;
        var end = "# Assistant END " + domain;
        var script = @"
$path = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
$lines = [System.Collections.Generic.List[string]]::new()
[IO.File]::ReadAllLines($path) | ForEach-Object { $lines.Add($_) }
$begin = '" + begin + @"'
$end = '" + end + @"'
if ($lines.Contains($begin) -or $lines.Contains($end)) { throw 'Этот домен уже имеет блокировку Assistant.' }
$lines.Add($begin)
$lines.Add('0.0.0.0 " + domain + @"')
$lines.Add(':: " + domain + @"')
$lines.Add($end)
[IO.File]::WriteAllLines($path, $lines, [Text.UTF8Encoding]::new($false))
$verify = [IO.File]::ReadAllLines($path)
if ($verify -notcontains $begin -or $verify -notcontains $end -or
    $verify -notcontains '0.0.0.0 " + domain + @"' -or $verify -notcontains ':: " + domain + @"') {
    throw 'Блокировка домена не прошла проверку hosts-файла.'
}
";
        return RunElevatedPowerShellAsync(script);
    }

    public Task UnblockDomainAsync(string domain)
    {
        ValidateDomainName(domain);
        domain = domain.ToLowerInvariant();
        var begin = "# Assistant BEGIN " + domain;
        var end = "# Assistant END " + domain;
        var script = @"
$path = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
$lines = [System.Collections.Generic.List[string]]::new()
[IO.File]::ReadAllLines($path) | ForEach-Object { $lines.Add($_) }
$start = $lines.IndexOf('" + begin + @"')
$finish = $lines.IndexOf('" + end + @"')
if ($start -lt 0 -or $finish -le $start) { throw 'Управляемая Assistant блокировка этого домена не найдена.' }
if ($lines.LastIndexOf('" + begin + @"') -ne $start -or $lines.LastIndexOf('" + end + @"') -ne $finish) {
    throw 'Найдены неоднозначные маркеры. Файл hosts не изменён.'
}
$lines.RemoveRange($start, $finish - $start + 1)
[IO.File]::WriteAllLines($path, $lines, [Text.UTF8Encoding]::new($false))
$verify = [IO.File]::ReadAllLines($path)
if ($verify -contains '" + begin + @"' -or $verify -contains '" + end + @"') {
    throw 'Удаление блокировки не прошло проверку hosts-файла.'
}
";
        return RunElevatedPowerShellAsync(script);
    }


    private const string DisallowRunPolicyPath = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";
    private const string DisallowRunSubKeyName = "DisallowRun";
    private const string AssistantDisallowRunMarker = "AssistantDisallowRunCreated";
    private const string AssistantDisallowRunPrefix = "Assistant_";

    private static readonly HashSet<string> ProtectedBlockedProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "assistant.exe", "explorer.exe", "system", "system idle process", "idle", "dwm.exe",
        "csrss.exe", "wininit.exe", "services.exe", "lsass.exe", "winlogon.exe", "smss.exe",
        "svchost.exe", "taskmgr.exe", "cmd.exe", "powershell.exe", "pwsh.exe", "regedit.exe",
        "mmc.exe", "conhost.exe", "userinit.exe", "logonui.exe", "sihost.exe",
        "startmenuexperiencehost.exe", "shellexperiencehost.exe", "runtimebroker.exe",
        "searchhost.exe", "applicationframehost.exe", "fontdrvhost.exe", "spoolsv.exe"
    };

    public Task<IReadOnlyList<string>> ReadAssistantBlockedProcessesAsync() => Task.Run<IReadOnlyList<string>>(() =>
    {
        using var parent = Registry.CurrentUser.OpenSubKey(DisallowRunPolicyPath, writable: false);
        using var rules = parent?.OpenSubKey(DisallowRunSubKeyName, writable: false);
        if (rules is null)
            return Array.Empty<string>();

        var result = new List<string>();
        foreach (var valueName in rules.GetValueNames().Where(name => name.StartsWith(AssistantDisallowRunPrefix, StringComparison.OrdinalIgnoreCase)))
        {
            if (rules.GetValueKind(valueName) != RegistryValueKind.String ||
                rules.GetValue(valueName) is not string processName ||
                !Regex.IsMatch(processName, @"^[A-Za-z0-9][A-Za-z0-9._-]{0,126}\.exe$", RegexOptions.IgnoreCase))
                throw new InvalidOperationException("Одна из записей блокировки Assistant имеет неизвестный формат.");
            result.Add(processName.ToLowerInvariant());
        }

        return result.OrderBy(name => name, StringComparer.Ordinal).ToArray();
    });

    public async Task SetAssistantBlockedProcessesAsync(string input)
    {
        var requested = Regex.Split(input ?? string.Empty, @"[,;\s]+")
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim().ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(value => value, StringComparer.Ordinal)
            .ToArray();

        foreach (var processName in requested)
        {
            if (!Regex.IsMatch(processName, @"^[a-z0-9][a-z0-9._-]{0,126}\.exe$", RegexOptions.IgnoreCase))
                throw new ArgumentException("Указывайте только имена файлов вида application.exe без пути.", nameof(input));
            if (ProtectedBlockedProcessNames.Contains(processName))
                throw new ArgumentException("Запрещено блокировать системный процесс или компонент Assistant: " + processName, nameof(input));
        }

        await Task.Run(() =>
        {
            using var parent = Registry.CurrentUser.CreateSubKey(DisallowRunPolicyPath, writable: true)
                ?? throw new InvalidOperationException("Не удалось открыть пользовательскую политику Проводника.");
            var policyValue = parent.GetValue(DisallowRunSubKeyName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            var markerValue = parent.GetValue(AssistantDisallowRunMarker, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            var createdPolicy = markerValue is int marker && marker == 1;

            if (requested.Length > 0)
            {
                if (policyValue is null)
                {
                    parent.SetValue(DisallowRunSubKeyName, 1, RegistryValueKind.DWord);
                    parent.SetValue(AssistantDisallowRunMarker, 1, RegistryValueKind.DWord);
                    createdPolicy = true;
                }
                else if (parent.GetValueKind(DisallowRunSubKeyName) != RegistryValueKind.DWord ||
                         policyValue is not int enabled || enabled != 1)
                {
                    throw new InvalidOperationException("В Windows уже задана другая политика DisallowRun. Assistant не будет перезаписывать её.");
                }
            }

            using var rules = parent.CreateSubKey(DisallowRunSubKeyName, writable: true);
            if (rules is null)
                throw new InvalidOperationException("Не удалось открыть список DisallowRun.");

            var previous = rules.GetValueNames()
                .Where(name => name.StartsWith(AssistantDisallowRunPrefix, StringComparison.OrdinalIgnoreCase))
                .ToDictionary(name => name, name => Convert.ToString(rules.GetValue(name)) ?? string.Empty, StringComparer.OrdinalIgnoreCase);

            try
            {
                foreach (var name in previous.Keys)
                    rules.DeleteValue(name, throwOnMissingValue: false);

                for (var index = 0; index < requested.Length; index++)
                    rules.SetValue(AssistantDisallowRunPrefix + (index + 1).ToString("D3"), requested[index], RegistryValueKind.String);
            }
            catch
            {
                foreach (var name in rules.GetValueNames()
                    .Where(name => name.StartsWith(AssistantDisallowRunPrefix, StringComparison.OrdinalIgnoreCase)).ToArray())
                    rules.DeleteValue(name, throwOnMissingValue: false);
                foreach (var entry in previous)
                    rules.SetValue(entry.Key, entry.Value, RegistryValueKind.String);
                throw;
            }

            if (requested.Length == 0)
            {
                var remaining = rules.GetValueNames().Length;
                if (remaining == 0 && createdPolicy)
                {
                    parent.DeleteValue(DisallowRunSubKeyName, throwOnMissingValue: false);
                    parent.DeleteValue(AssistantDisallowRunMarker, throwOnMissingValue: false);
                }
            }
        });

        var actual = await ReadAssistantBlockedProcessesAsync();
        if (!actual.OrderBy(value => value, StringComparer.Ordinal).SequenceEqual(requested, StringComparer.Ordinal))
            throw new InvalidOperationException("Список блокировки не совпадает с фактическими записями реестра.");
    }

    public Task<IReadOnlyList<TaskManagerProcessSnapshot>> ReadTaskManagerProcessesAsync()
    {
        return Task.Run<IReadOnlyList<TaskManagerProcessSnapshot>>(() =>
        {
            var result = new List<TaskManagerProcessSnapshot>();

            foreach (var process in Process.GetProcesses())
            {
                try
                {
                    var processId = process.Id;
                    var name = process.ProcessName;
                    long memoryBytes = 0;
                    TimeSpan? cpuTime = null;
                    bool? isResponding = null;
                    var sessionId = -1;

                    try { memoryBytes = process.WorkingSet64; }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }

                    try { cpuTime = process.TotalProcessorTime; }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }

                    try { sessionId = process.SessionId; }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }

                    try
                    {
                        isResponding = process.MainWindowHandle == IntPtr.Zero || process.Responding;
                    }
                    catch (Win32Exception) { }
                    catch (InvalidOperationException) { }

                    var canTerminate = processId > 4 &&
                        processId != Environment.ProcessId &&
                        !TaskManagerProtectedProcessNames.Contains(name);

                    result.Add(new TaskManagerProcessSnapshot(
                        processId, name, memoryBytes, cpuTime, canTerminate, isResponding,
                        sessionId == 0 || TaskManagerHiddenByDefaultProcessNames.Contains(name)));
                }
                catch (InvalidOperationException)
                {
                    // A process can exit while the snapshot is being collected.
                }
                catch (Win32Exception)
                {
                    // Some protected processes intentionally deny inspection.
                }
                finally
                {
                    process.Dispose();
                }
            }

            return result
                .OrderByDescending(process => process.MemoryBytes)
                .ThenBy(process => process.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        });
    }

    public async Task TerminateTaskManagerProcessAsync(int processId, string expectedProcessName)
    {
        if (processId <= 4 || processId == Environment.ProcessId)
            throw new InvalidOperationException("Завершение системного процесса или самого Assistant запрещено.");
        if (string.IsNullOrWhiteSpace(expectedProcessName))
            throw new ArgumentException("Не задано ожидаемое имя процесса.", nameof(expectedProcessName));

        using var process = Process.GetProcessById(processId);
        if (process.HasExited)
            return;

        var currentProcessName = process.ProcessName;
        if (!string.Equals(currentProcessName, expectedProcessName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Процесс с выбранным PID уже изменился. Обновите список и повторите действие.");

        if (TaskManagerProtectedProcessNames.Contains(currentProcessName))
            throw new InvalidOperationException("Этот системный или оболочечный процесс защищён от завершения.");

        process.Kill(entireProcessTree: false);
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));

        if (!process.HasExited)
            throw new InvalidOperationException("Windows не подтвердила завершение процесса.");
    }

    public Task RemoveUwpAppAsync(string packageName)
    {
        if (!Regex.IsMatch(packageName, "^[A-Za-z0-9._-]+$"))
            throw new ArgumentException("Некорректное имя UWP-пакета.", nameof(packageName));

        var script = $@"
$packages = @(Get-AppxPackage -Name '{packageName}' -ErrorAction Stop |
    Where-Object {{ $_.Name -eq '{packageName}' }})
if ($packages.Count -eq 0) {{
    throw 'Установленный пакет не найден для текущего пользователя.'
}}
foreach ($package in $packages) {{
    Remove-AppxPackage -Package $package.PackageFullName -ErrorAction Stop
}}
$remaining = @(Get-AppxPackage -Name '{packageName}' -ErrorAction Stop |
    Where-Object {{ $_.Name -eq '{packageName}' }})
if ($remaining.Count -gt 0) {{
    throw ('Пакет не удалён для текущего пользователя. Осталось экземпляров: ' + $remaining.Count)
}}";
        // Run in the interactive user's context: an elevated UAC credential prompt can switch HKCU
        // and the AppX package registration to a different administrator account.
        return RunPowerShellAsync(script);
    }

    public Task<bool> IsOneDriveClientInstalledAsync() => Task.Run(() =>
    {
        var localRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "OneDrive");
        var paths = new[]
        {
            Path.Combine(localRoot, "OneDrive.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft OneDrive", "OneDrive.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft OneDrive", "OneDrive.exe")
        };
        if (paths.Any(File.Exists))
            return true;
        try
        {
            return Directory.Exists(localRoot) &&
                Directory.EnumerateFiles(localRoot, "OneDrive.exe", SearchOption.AllDirectories).Any();
        }
        catch
        {
            return false;
        }
    });

    public async Task UninstallOneDriveAsync()
    {
        await RunElevatedPowerShellAsync(@"
$setupCandidates = @(
    (Join-Path $env:SystemRoot 'SysWOW64\OneDriveSetup.exe'),
    (Join-Path $env:SystemRoot 'System32\OneDriveSetup.exe'),
    (Join-Path $env:LocalAppData 'Microsoft\OneDrive\Update\OneDriveSetup.exe')
)
$setup = $setupCandidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (-not $setup) {
    throw 'Не найден OneDriveSetup.exe. Клиент OneDrive не удалён.'
}
Stop-Process -Name OneDrive -Force -ErrorAction SilentlyContinue
$process = Start-Process -FilePath $setup -ArgumentList '/uninstall' -Wait -PassThru -ErrorAction Stop
if ($process.ExitCode -ne 0) {
    throw ('Удаление OneDrive завершилось с кодом ' + $process.ExitCode)
}
Start-Sleep -Seconds 2
if (Get-Process -Name OneDrive -ErrorAction SilentlyContinue) {
    throw 'Процесс OneDrive всё ещё работает после удаления.'
}
");
        if (await IsOneDriveClientInstalledAsync())
            throw new InvalidOperationException("OneDriveSetup завершился, но исполняемый файл OneDrive.exe остался. Папка синхронизации не удалялась.");
    }


    public Task ScheduleShutdownAsync(int seconds, bool restart)
    {
        if (seconds < 60 || seconds > 7 * 24 * 60 * 60)
            throw new ArgumentOutOfRangeException(nameof(seconds), "Таймер должен быть в диапазоне от 1 минуты до 7 дней.");

        return RunShutdownCommandAsync(false, restart ? "/r" : "/s", "/t", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "/c", "Запланированное действие Assistant");
    }

    public Task CancelScheduledShutdownAsync() => RunShutdownCommandAsync(true, "/a");

    private static async Task RunShutdownCommandAsync(bool ignoreNoPendingShutdown, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "shutdown.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Не удалось запустить системную команду shutdown.exe.");

        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await outputTask;
        var error = await errorTask;

        if (process.ExitCode == 1116 && ignoreNoPendingShutdown)
            return;

        if (process.ExitCode != 0)
        {
            var details = string.Join(" ", new[] { error, output }.Where(value => !string.IsNullOrWhiteSpace(value))).Trim();
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(details)
                ? $"Команда Windows завершилась с кодом {process.ExitCode}."
                : details);
        }
    }

    private static async Task<string> RunPowerShellAsync(string script)
    {
        script = "$ErrorActionPreference = 'Stop'; " + script;
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Не удалось запустить PowerShell.");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await outputTask;
        var error = await errorTask;

        if (process.ExitCode != 0)
        {
            var cleanError = error;
            var clixmlError = Regex.Match(
                cleanError,
                @"<S S=""Error"">(?<message>.*?)</S>",
                RegexOptions.IgnoreCase | RegexOptions.Singleline);

            if (clixmlError.Success)
            {
                cleanError = System.Net.WebUtility.HtmlDecode(clixmlError.Groups["message"].Value);
            }
            else
            {
                var clixmlStart = cleanError.IndexOf("#< CLIXML", StringComparison.OrdinalIgnoreCase);
                if (clixmlStart >= 0)
                    cleanError = cleanError[..clixmlStart];

                cleanError = cleanError.Trim();
            }

            var firstLine = cleanError.Split(new[] { "\r", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(line => !string.IsNullOrWhiteSpace(line));
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(firstLine)
                ? "Команда PowerShell не выполнена. Проверьте права администратора и доступность компонента Windows."
                : firstLine.Trim());
        }

        return output;
    }

    private static async Task RunElevatedPowerShellAsync(string script)
    {
        script = "$ErrorActionPreference = 'Stop'; " + script +
            "; if ($LASTEXITCODE -ne $null -and $LASTEXITCODE -ne 0) { exit $LASTEXITCODE }";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden
        };

        try
        {
            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Не удалось запустить процесс с правами администратора.");
            await process.WaitForExitAsync();
            if (process.ExitCode is 3010 or 1641)
                throw new WindowsRestartRequiredException(process.ExitCode);
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Операция завершилась с кодом {process.ExitCode}.");
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            throw new OperationCanceledException("Запрос прав администратора был отменён.");
        }
    }
    private static async Task<string> RunElevatedPowerShellWithOutputAsync(string script)
    {
        var outputPath = Path.Combine(Path.GetTempPath(), $"assistant-bcd-{Guid.NewGuid():N}.txt");
        var escapedOutputPath = outputPath.Replace("'", "''");
        script = "$ErrorActionPreference = 'Stop'; $captured = & { " + script +
            " }; $captured | Out-File -LiteralPath '" + escapedOutputPath + "' -Encoding Unicode -Force";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -EncodedCommand {encoded}",
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden
        };

        try
        {
            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Не удалось запустить процесс с правами администратора.");
            await process.WaitForExitAsync();
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Операция завершилась с кодом {process.ExitCode}.");
            if (!File.Exists(outputPath))
                throw new InvalidOperationException("Не удалось получить подтверждение от BCDEdit.");

            return await File.ReadAllTextAsync(outputPath, Encoding.Unicode);
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            throw new OperationCanceledException("Запрос прав администратора был отменён.");
        }
        finally
        {
            try
            {
                if (File.Exists(outputPath))
                    File.Delete(outputPath);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public Task UninstallMicrosoftEdgeAsync()
    {
        var script = @"
$programFilesX86 = [Environment]::GetEnvironmentVariable('ProgramFiles(x86)')
$roots = @()
if ($programFilesX86) { $roots += Join-Path $programFilesX86 'Microsoft\Edge\Application' }
if ($env:ProgramFiles) { $roots += Join-Path $env:ProgramFiles 'Microsoft\Edge\Application' }
if ($env:LOCALAPPDATA) { $roots += Join-Path $env:LOCALAPPDATA 'Microsoft\Edge\Application' }
$roots = @($roots | Where-Object { Test-Path -LiteralPath $_ -ErrorAction Stop } | Select-Object -Unique)
$installations = @()
foreach ($root in $roots) {
    $versions = @(Get-ChildItem -LiteralPath $root -Directory -ErrorAction Stop |
        Sort-Object { try { [version]$_.Name } catch { [version]'0.0' } } -Descending)
    foreach ($version in $versions) {
        $setup = Join-Path $version.FullName 'Installer\setup.exe'
        if (Test-Path -LiteralPath $setup -ErrorAction Stop) {
            $systemLevel = $root -like (Join-Path $env:ProgramFiles '*') -or
                ($programFilesX86 -and $root -like (Join-Path $programFilesX86 '*'))
            $installations += [pscustomobject]@{ Root = $root; Setup = $setup; SystemLevel = [bool]$systemLevel }
            break
        }
    }
}
if ($installations.Count -eq 0) { throw 'Не найден штатный установщик Microsoft Edge. Удаление невозможно.' }
foreach ($install in $installations) {
    $arguments = @('--uninstall', '--msedge', '--force-uninstall', '--verbose-logging')
    if ($install.SystemLevel) { $arguments += '--system-level' } else { $arguments += '--user-level' }
    $process = Start-Process -FilePath $install.Setup -ArgumentList $arguments -Wait -PassThru -WindowStyle Hidden
    if ($process.ExitCode -ne 0) { throw ('Деинсталлятор Edge завершился с кодом ' + $process.ExitCode) }
}
Start-Sleep -Seconds 2
$remaining = @()
foreach ($root in $roots) {
    $versionDirectories = @(Get-ChildItem -LiteralPath $root -Directory -ErrorAction Stop)
    foreach ($versionDirectory in $versionDirectories) {
        $browser = Join-Path $versionDirectory.FullName 'msedge.exe'
        if (Test-Path -LiteralPath $browser -ErrorAction Stop) { $remaining += $browser }
    }
}
if ($remaining.Count -gt 0) { throw ('Браузер Edge всё ещё присутствует: ' + ($remaining -join '; ') + '. Возможно, удаление запрещено версией Windows или политикой организации.') }
";
        return RunElevatedPowerShellAsync(script);
    }

    public Task SetLegacyBootMenuAsync(bool enabled)
    {
        var desired = enabled ? "Legacy" : "Standard";
        var script = "$desired = '" + desired + "';\n" + @"
$current = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($current -join ' ')) }
$currentText = $current -join [Environment]::NewLine
$match = [regex]::Match($currentText, '(?im)^\s*bootmenupolicy\s+(\S+)')
$hadValue = $match.Success
$previous = if ($hadValue) { $match.Groups[1].Value } else { $null }
try {
    & bcdedit.exe /set '{current}' bootmenupolicy $desired
    if ($LASTEXITCODE -ne 0) { throw 'BCDEdit не применил bootmenupolicy.' }
    $verify = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD: ' + ($verify -join ' ')) }
    $verifyText = $verify -join [Environment]::NewLine
    if ($verifyText -notmatch ('(?im)^\s*bootmenupolicy\s+' + [regex]::Escape($desired) + '\s*$')) {
        throw 'Новое значение bootmenupolicy не подтверждено.'
    }
}
catch {
    $applyError = $_.Exception.Message
    if ($hadValue) {
        & bcdedit.exe /set '{current}' bootmenupolicy $previous
        if ($LASTEXITCODE -ne 0) { throw ($applyError + ' Откат прежнего bootmenupolicy также завершился ошибкой.') }
    } else {
        & bcdedit.exe /deletevalue '{current}' bootmenupolicy
        if ($LASTEXITCODE -notin @(0, 1)) { throw ($applyError + ' Не удалось удалить параметр при откате.') }
    }
    $restored = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0) { throw ($applyError + ' Не удалось проверить откат BCD.') }
    $restoredText = $restored -join [Environment]::NewLine
    $restoredMatch = [regex]::Match($restoredText, '(?im)^\s*bootmenupolicy\s+(\S+)')
    if ($hadValue -and (-not $restoredMatch.Success -or $restoredMatch.Groups[1].Value -ne $previous)) {
        throw ($applyError + ' Прежнее значение BCD не восстановлено.')
    }
    if (-not $hadValue -and $restoredMatch.Success) {
        throw ($applyError + ' Параметр BCD остался после отката.')
    }
    throw ('Операция отменена; прежнее состояние BCD восстановлено. Причина: ' + $applyError)
}
";
        return RunElevatedPowerShellAsync(script);
    }


}