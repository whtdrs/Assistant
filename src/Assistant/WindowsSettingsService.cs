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

public sealed record DirectorySizeSnapshot(long Bytes, int SkippedEntries);

public sealed record UwpAppEntry(
    string Name,
    string PackageFullName,
    bool IsInstalled = true,
    string? FriendlyName = null)
{
    public string DisplayName => IsInstalled && !string.IsNullOrWhiteSpace(FriendlyName)
        ? FriendlyName
        : IsInstalled ? Name : Name + " — уже удалено";

    public string IconLabel
    {
        get
        {
            var words = DisplayName.Split(new[] { ' ', '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length >= 2)
                return string.Concat(words.Take(2).Select(word => char.ToUpperInvariant(word[0])));
            return DisplayName.Length >= 2
                ? DisplayName[..2].ToUpperInvariant()
                : DisplayName.ToUpperInvariant();
        }
    }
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

public sealed record WindowsInfoSnapshot(
    string ProductName,
    string Edition,
    string DisplayVersion,
    string Build,
    string Architecture,
    string InstallDate);


public sealed class WindowsSettingsService
{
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

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        IntPtr processHandle, int processInformationClass, ref int processInformation,
        int processInformationLength, out int returnLength);

    private const int ProcessBreakOnTermination = 29;

    private static bool IsCriticalSystemProcess(Process process)
    {
        if (process.Id <= 4)
            return true;

        try
        {
            // Query the exact handle that Process.Kill will later use. Reopening by PID
            // here could inspect a different process if the original exits and the PID is reused.
            var isCritical = 0;
            var status = NtQueryInformationProcess(
                process.Handle, ProcessBreakOnTermination, ref isCritical, sizeof(int), out _);
            // Fail closed: if Windows cannot confirm that this process is non-critical,
            // do not offer or perform termination.
            return status < 0 || isCritical != 0;
        }
        catch
        {
            return true;
        }
    }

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
    private static readonly string TargetReleaseVersionBackupPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "WindowsSettings", "target-release-version-backup.json");
    private static readonly string EdgeUpdateDisableBackupPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "WindowsSettings", "edge-update-disable-backup.json");
    private static readonly string HideNonRemovableFoldersBackupDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "WindowsSettings", "non-removable-folders-backup");
    private static readonly string VbsConfigurationBackupPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "WindowsSettings", "vbs-configuration-backup.json");

    private static void EnsureVbsBackupDoesNotConflict(string operation)
    {
        if (FileExistsStrict(VbsConfigurationBackupPath))
            throw new InvalidOperationException(
                $"Нельзя {operation}, пока существует резервная копия VBS. Сначала восстановите исходную конфигурацию VBS.");
    }

    private static void EnsureBackupRestoreOrder(
        string currentBackupPath,
        string otherBackupPath,
        string currentName,
        string otherName)
    {
        if (!FileExistsStrict(currentBackupPath) || !FileExistsStrict(otherBackupPath))
            return;

        var currentTime = File.GetLastWriteTimeUtc(currentBackupPath);
        var otherTime = File.GetLastWriteTimeUtc(otherBackupPath);
        if (otherTime >= currentTime)
        {
            throw new InvalidOperationException(
                $"Сначала восстановите резервную копию «{otherName}», созданную позже или одновременно. " +
                $"После этого можно восстановить «{currentName}». Это необходимо, чтобы не перезаписать исходное значение BCD.");
        }
    }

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


    private const string ExplorerPolicyPath = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";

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

        using var key = Registry.CurrentUser.CreateSubKey(ExplorerPolicyPath, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть пользовательскую политику Проводника.");
        var previousExists = key.GetValueNames().Contains("NoDrives", StringComparer.OrdinalIgnoreCase);
        var previousValue = previousExists
            ? key.GetValue("NoDrives", null, RegistryValueOptions.DoNotExpandEnvironmentNames)
            : null;
        var previousKind = previousExists ? key.GetValueKind("NoDrives") : RegistryValueKind.DWord;

        var expected = new StringBuilder();
        for (var index = 0; index < 26; index++)
            if ((mask & (1 << index)) != 0)
                expected.Append((char)('A' + index));

        try
        {
            if (mask == 0)
                key.DeleteValue("NoDrives", throwOnMissingValue: false);
            else
                key.SetValue("NoDrives", mask, RegistryValueKind.DWord);

            var actual = await ReadHiddenDriveLettersAsync();
            if (!string.Equals(actual, expected.ToString(), StringComparison.Ordinal))
                throw new InvalidOperationException("Windows не подтвердила применение политики NoDrives.");
        }
        catch (Exception applyException)
        {
            try
            {
                if (previousExists)
                    key.SetValue("NoDrives", previousValue!, previousKind);
                else
                    key.DeleteValue("NoDrives", throwOnMissingValue: false);

                var restoredExists = key.GetValueNames().Contains("NoDrives", StringComparer.OrdinalIgnoreCase);
                if (restoredExists != previousExists ||
                    (previousExists &&
                        (key.GetValueKind("NoDrives") != previousKind ||
                         !Equals(key.GetValue("NoDrives", null, RegistryValueOptions.DoNotExpandEnvironmentNames), previousValue))))
                    throw new InvalidOperationException("Исходное значение NoDrives не восстановлено.");
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Не удалось изменить видимость дисков и подтвердить восстановление исходной политики NoDrives.",
                    applyException, rollbackException);
            }

            throw;
        }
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
        if (FileExistsStrict(Path.Combine(DuplicateDriveFixBackupDirectory, "state.json")))
            return false;

        return DuplicateDriveNamespaceKeys.Any(path =>
        {
            using var key = Registry.LocalMachine.OpenSubKey(path, writable: false);
            return key is not null;
        });
    });

    public Task<bool> HasDuplicateDriveFixBackupAsync() =>
        Task.Run(() => FileExistsStrict(Path.Combine(DuplicateDriveFixBackupDirectory, "state.json")));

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
$operationError = $null
try {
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
}
catch {
    $operationError = $_.Exception.Message
    $rollbackErrors = @()
    foreach ($entry in $state) {
        try {
            if ($entry.Existed) {
                $backupFile = Join-Path $backupDirectory $entry.File
                if (-not (Test-Path -LiteralPath $backupFile -PathType Leaf -ErrorAction Stop)) {
                    throw ('Не найдена резервная копия: ' + $backupFile)
                }
                & reg.exe import $backupFile | Out-Null
                if ($LASTEXITCODE -ne 0) {
                    throw ('reg.exe import завершился с кодом ' + $LASTEXITCODE + ': ' + $entry.Path)
                }
            }
            $restoredExists = Test-Path -LiteralPath $entry.Path -ErrorAction Stop
            if ($restoredExists -ne [bool]$entry.Existed) {
                throw ('Не подтверждено восстановление исходного состояния: ' + $entry.Path)
            }
        }
        catch {
            $rollbackErrors += $_.Exception.Message
        }
    }
    if ($rollbackErrors.Count -gt 0) {
        throw ('Не удалось применить исправление дублирующих дисков: ' + $operationError +
            '. Откат не подтверждён: ' + ($rollbackErrors -join '; ') +
            '. Резервная копия сохранена: ' + $backupDirectory)
    }
    Remove-Item -LiteralPath $backupDirectory -Recurse -Force -ErrorAction Stop
    throw ('Исправление отменено; исходные записи реестра восстановлены. Причина: ' + $operationError)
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
$expectedPaths = @(
    'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\Desktop\NameSpace\DelegateFolders\{F5FB2C77-0E2F-4A16-A381-3E560C68BC83}',
    'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Explorer\Desktop\NameSpace\DelegateFolders\{F5FB2C77-0E2F-4A16-A381-3E560C68BC83}'
)
if ($state.Count -ne $expectedPaths.Count) {
    throw 'Резервная копия содержит неожиданное количество записей.'
}
$seenPaths = @{}
foreach ($entry in $state) {
    $entryPath = [string]$entry.Path
    if ($entryPath -cnotin $expectedPaths) {
        throw ('Резервная копия содержит неизвестный путь реестра: ' + $entryPath)
    }
    if ($seenPaths.ContainsKey($entryPath)) {
        throw ('Резервная копия содержит повторный путь реестра: ' + $entryPath)
    }
    if ($entry.Existed -isnot [bool]) {
        throw ('Резервная копия содержит некорректный признак существования: ' + $entryPath)
    }
    $expectedFile = if ($entryPath -ceq $expectedPaths[0]) { 'native.reg' } else { 'wow6432.reg' }
    if ([string]$entry.File -cne $expectedFile) {
        throw ('Резервная копия содержит недопустимое имя файла для: ' + $entryPath)
    }
    $seenPaths[$entryPath] = $true
}
foreach ($expectedPath in $expectedPaths) {
    if (-not $seenPaths.ContainsKey($expectedPath)) {
        throw ('В резервной копии отсутствует обязательная запись: ' + $expectedPath)
    }
}
foreach ($entry in $state) {
    $entryPath = [string]$entry.Path
    if ($entry.Existed) {
        $backupFile = Join-Path $backupDirectory ([string]$entry.File)
        if (-not (Test-Path -LiteralPath $backupFile -PathType Leaf -ErrorAction Stop)) {
            throw ('Файл резервной копии отсутствует: ' + $backupFile)
        }
        $backupItem = Get-Item -LiteralPath $backupFile -Force -ErrorAction Stop
        if (($backupItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw ('Файл резервной копии является точкой повторной обработки: ' + $backupFile)
        }
        $backupText = Get-Content -LiteralPath $backupFile -Raw -ErrorAction Stop
        $allowedRoot = $entryPath -replace '^HKLM:\\', 'HKEY_LOCAL_MACHINE\'
        $sections = [regex]::Matches($backupText, '(?m)^\[([^\r\n]+)\]
        if ($LASTEXITCODE -ne 0) { throw ('Не удалось восстановить запись реестра: ' + $entryPath) }
    }
    elseif (Test-Path -LiteralPath $entryPath -ErrorAction Stop) {
        Remove-Item -LiteralPath $entryPath -Recurse -Force -ErrorAction Stop
    }
}
foreach ($entry in $state) {
    $entryPath = [string]$entry.Path
    $exists = Test-Path -LiteralPath $entryPath -ErrorAction Stop
    if ([bool]$entry.Existed -ne $exists) {
        throw ('Windows не подтвердила восстановление исходного состояния: ' + $entryPath)
    }
}
Remove-Item -LiteralPath $backupDirectory -Recurse -Force -ErrorAction Stop
");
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
        var uacConsent = ReadRegistryValue(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "ConsentPromptBehaviorAdmin", "5");
        var uacStatus = uac switch
        {
            "0" => "Отключён",
            "1" when uacConsent == "0" => "Включён, запросы администратора отключены",
            "1" when uacConsent == "5" => "Включён, стандартный уровень запросов",
            "1" => "Включён, нестандартный уровень запросов (" + uacConsent + ")",
            _ => "Состояние не определено"
        };
        entries.Add(new PcInfoEntry("Контроль учётных записей (UAC)", uacStatus));
        var smartScreen = ReadRegistryValue(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer", "SmartScreenEnabled", "Не задано");
        var smartScreenStatus = smartScreen switch
        {
            "Off" => "Выключен",
            "Warn" or "Block" or "RequireAdmin" or "On" => "Включён (" + smartScreen + ")",
            "Не задано" => "Значение не задано",
            _ => "Неизвестное состояние (" + smartScreen + ")"
        };
        entries.Add(new PcInfoEntry("SmartScreen (параметр Проводника)", smartScreenStatus));
        var managedDeviceGuardPath = @"SOFTWARE\Policies\Microsoft\Windows\DeviceGuard";
        var vbsPolicy = ReadRegistryValue(managedDeviceGuardPath, "EnableVirtualizationBasedSecurity", "Не задано");
        var vbs = vbsPolicy != "Не задано"
            ? vbsPolicy
            : ReadRegistryValue(@"SYSTEM\CurrentControlSet\Control\DeviceGuard", "EnableVirtualizationBasedSecurity", "Не задано");
        entries.Add(new PcInfoEntry("VBS", vbs == "1" ? "Включена в конфигурации" : vbs == "0" ? "Отключена в конфигурации" : "Состояние не определено"));
        var memoryIntegrityPolicy = ReadRegistryValue(managedDeviceGuardPath, "HypervisorEnforcedCodeIntegrity", "Не задано");
        var memoryIntegrity = memoryIntegrityPolicy != "Не задано"
            ? (memoryIntegrityPolicy == "0" ? "0" : memoryIntegrityPolicy is "1" or "2" ? "1" : memoryIntegrityPolicy)
            : ReadRegistryValue(@"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity", "Enabled", "Не задано");
        entries.Add(new PcInfoEntry("Целостность памяти", memoryIntegrity == "1" ? "Включена в конфигурации" : memoryIntegrity == "0" ? "Отключена в конфигурации" : "Состояние не определено"));
        var credentialGuardPolicy = ReadRegistryValue(managedDeviceGuardPath, "LsaCfgFlags", "Не задано");
        var credentialGuard = credentialGuardPolicy != "Не задано"
            ? credentialGuardPolicy
            : ReadRegistryValue(@"SYSTEM\CurrentControlSet\Control\Lsa", "LsaCfgFlags", "Не задано");
        entries.Add(new PcInfoEntry("Credential Guard", credentialGuard switch
        {
            "0" => "Отключён",
            "1" => "Включён с UEFI lock",
            "2" => "Включён без UEFI lock",
            _ => "Не задано (значение: " + credentialGuard + ")"
        }));
        var dmaProtection = "Не удалось определить";
        try
        {
            using var searcher = new ManagementObjectSearcher(
                @"root\Microsoft\Windows\DeviceGuard",
                "SELECT AvailableSecurityProperties FROM Win32_DeviceGuard");
            using var results = searcher.Get();
            var deviceGuard = results.Cast<ManagementObject>().FirstOrDefault();
            if (deviceGuard is not null)
            {
                var available = deviceGuard["AvailableSecurityProperties"] as ushort[] ?? Array.Empty<ushort>();
                dmaProtection = available.Contains((ushort)3)
                    ? "Поддерживается платформой; не управляется переключателем VBS"
                    : "Поддержка платформой не подтверждена";
            }
        }
        catch
        {
            dmaProtection = "Не удалось прочитать Win32_DeviceGuard";
        }
        entries.Add(new PcInfoEntry("Kernel DMA Protection", dmaProtection));
        var smartAppControlState = ReadRegistryValue(@"SYSTEM\CurrentControlSet\Control\CI\Policy", "VerifiedAndReputablePolicyState", "Не задано");
        entries.Add(new PcInfoEntry("Smart App Control", smartAppControlState switch
        {
            "1" => "Включён — принудительное применение",
            "2" => "Оценочный режим",
            "0" => "Отключён",
            _ => "Неизвестное состояние (значение: " + smartAppControlState + ")"
        }));

        try
        {
            using var hypervisorSearcher = new ManagementObjectSearcher("SELECT HypervisorPresent FROM Win32_ComputerSystem");
            using var hypervisorResults = hypervisorSearcher.Get();
            var foundHypervisorState = false;
            foreach (ManagementObject hypervisor in hypervisorResults)
            {
                using (hypervisor)
                {
                    foundHypervisorState = true;
                    entries.Add(new PcInfoEntry("Гипервизор",
                        Convert.ToBoolean(hypervisor["HypervisorPresent"] ?? false) ? "Обнаружен" : "Не обнаружен"));
                    break;
                }
            }
            if (!foundHypervisorState)
                entries.Add(new PcInfoEntry("Гипервизор", "Windows не вернула состояние"));
        }
        catch (Exception exception)
        {
            entries.Add(new PcInfoEntry("Гипервизор", "Недоступно: " + exception.Message));
        }
        var signedBoot = ReadRegistryValue(@"SYSTEM\CurrentControlSet\Control\DeviceGuard", "RequireMicrosoftSignedBootChain", "Не задано");
        entries.Add(new PcInfoEntry("Microsoft signed boot chain", signedBoot == "1" ? "Требуется" : signedBoot == "0" ? "Не требуется" : "Состояние не определено"));
        var platformFeatures = ReadRegistryValue(@"SYSTEM\CurrentControlSet\Control\DeviceGuard", "RequirePlatformSecurityFeatures", "Не задано");
        entries.Add(new PcInfoEntry("VBS — требования к платформе", platformFeatures));

        try
        {
            using var searcher = new ManagementObjectSearcher(
                @"root\Microsoft\Windows\DeviceGuard",
                "SELECT CodeIntegrityPolicyEnforcementStatus, UsermodeCodeIntegrityPolicyEnforcementStatus, VirtualizationBasedSecurityStatus FROM Win32_DeviceGuard");
            using var results = searcher.Get();
            var found = false;
            foreach (ManagementObject item in results)
            {
                using (item)
                {
                    found = true;
                    static string EnforcementState(object? raw) => raw is null
                        ? "Не удалось определить"
                        : Convert.ToInt32(raw) switch
                        {
                            0 => "Отключено",
                            1 => "Режим аудита",
                            2 => "Принудительное применение",
                            _ => "Неизвестное состояние"
                        };
                    entries.Add(new PcInfoEntry("WDAC — политики режима ядра", EnforcementState(item["CodeIntegrityPolicyEnforcementStatus"])));
                    entries.Add(new PcInfoEntry("WDAC — политики пользовательского режима", EnforcementState(item["UsermodeCodeIntegrityPolicyEnforcementStatus"])));
                    var vbsRuntime = item["VirtualizationBasedSecurityStatus"] is null
                        ? "Не удалось определить"
                        : Convert.ToInt32(item["VirtualizationBasedSecurityStatus"]) switch
                        {
                            0 => "Не работает",
                            1 => "Настроена, но не запущена",
                            2 => "Работает",
                            _ => "Неизвестное состояние"
                        };
                    entries.Add(new PcInfoEntry("VBS — фактическое состояние", vbsRuntime));
                }
            }
            if (!found)
                entries.Add(new PcInfoEntry("WDAC / VBS", "Windows не предоставила сведения через Win32_DeviceGuard."));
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

    private static SystemDiskTypeInfo ClassifyDiskType(int busType, int mediaType, string name, string deviceId)
    {
        static string WithMedia(string bus, string medium) =>
            string.IsNullOrWhiteSpace(medium) || bus.Contains(medium, StringComparison.OrdinalIgnoreCase)
                ? bus
                : bus + " " + medium;

        var medium = mediaType switch
        {
            3 => "HDD",
            4 => "SSD",
            5 => "SCM",
            _ => string.Empty
        };
        var label = busType switch
        {
            1 => WithMedia("SCSI", medium),
            2 => WithMedia("ATAPI", medium),
            3 => WithMedia("ATA", medium),
            4 => WithMedia("IEEE 1394", medium),
            5 => WithMedia("SSA", medium),
            6 => WithMedia("Fibre Channel", medium),
            7 => WithMedia("USB", medium),
            8 => WithMedia("RAID", medium),
            9 => WithMedia("iSCSI", medium),
            10 => WithMedia("SAS", medium),
            11 => WithMedia("SATA", medium),
            12 => WithMedia("SD", medium),
            13 => WithMedia("MMC", medium),
            14 => WithMedia("Virtual", medium),
            15 => WithMedia("File-Backed Virtual", medium),
            16 => WithMedia("Storage Spaces", medium),
            17 => WithMedia("NVMe", medium),
            18 => "SCM",
            19 => WithMedia("UFS", medium),
            _ => medium
        };

        if (string.IsNullOrWhiteSpace(label))
        {
            // Win32_DiskDrive.MediaType describes fixed/removable media, not HDD versus SSD.
            // Use model/transport identifiers only as hints when MSFT_PhysicalDisk is unavailable.
            var fallback = (name + " " + deviceId).ToLowerInvariant();
            if (new[] { "raid", "adaptec", "aacraid", "megaraid", "smart array", "perc", "lsi", "broadcom", "areca", "3ware" }.Any(part => fallback.Contains(part, StringComparison.Ordinal)))
                label = "RAID";
            else if (fallback.Contains("nvme", StringComparison.Ordinal))
                label = "NVMe SSD";
            else if (fallback.Contains("sas", StringComparison.Ordinal))
                label = "SAS";
            else if (fallback.Contains("scsi", StringComparison.Ordinal))
                label = "SCSI";
            else if (fallback.Contains("atapi", StringComparison.Ordinal))
                label = "ATAPI";
            else if (fallback.Contains("ide", StringComparison.Ordinal) || fallback.Contains(" ata", StringComparison.Ordinal))
                label = "ATA";
            else if (fallback.Contains("fibre channel", StringComparison.Ordinal))
                label = "Fibre Channel";
            else if (fallback.Contains("iscsi", StringComparison.Ordinal))
                label = "iSCSI";
            else if (fallback.Contains("sd card", StringComparison.Ordinal) || fallback.Contains("sdcard", StringComparison.Ordinal))
                label = "SD";
            else if (fallback.Contains("mmc", StringComparison.Ordinal))
                label = "MMC";
            else if (fallback.Contains("ufs", StringComparison.Ordinal))
                label = "UFS";
            else if (fallback.Contains("scm", StringComparison.Ordinal))
                label = "SCM";
            else if (fallback.Contains("storage spaces", StringComparison.Ordinal) || fallback.Contains("storage space", StringComparison.Ordinal))
                label = "Storage Spaces";
            else if (fallback.Contains("usb", StringComparison.Ordinal))
                label = "USB";
            else if (fallback.Contains("ssd", StringComparison.Ordinal) || fallback.Contains("solid", StringComparison.Ordinal))
                label = "SSD";
            else if (fallback.Contains("hdd", StringComparison.Ordinal) || fallback.Contains("hard disk", StringComparison.Ordinal))
                label = "HDD";
        }

        var bonus = busType == 17 ? 2d :
            mediaType == 4 ? 1d :
            label.Equals("NVMe SSD", StringComparison.OrdinalIgnoreCase) ? 2d :
            label.Contains("SSD", StringComparison.OrdinalIgnoreCase) ? 1d : 0d;
        return new SystemDiskTypeInfo(bonus, string.IsNullOrWhiteSpace(label) ? "Тип не определён" : label);
    }

    private static SystemDiskTypeInfo DetectDiskType(string index, string model, string deviceId)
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
                        var result = ClassifyDiskType(busType, mediaType, model, deviceId);
                        if (result.DisplayName != "Тип не определён")
                            return result;
                    }
                }
            }
            catch
            {
            }
        }

        return ClassifyDiskType(0, 0, model, deviceId);
    }

    public Task<SystemDiskTypeInfo> ReadSystemDiskTypeInfoAsync() => Task.Run(() =>
    {
        try
        {
            var systemDrive = Path.GetPathRoot(Environment.SystemDirectory)?.TrimEnd('\\');
            if (string.IsNullOrWhiteSpace(systemDrive))
                return new SystemDiskTypeInfo(0, "Тип не определён");

            var detectedDisks = new Dictionary<string, SystemDiskTypeInfo>(StringComparer.OrdinalIgnoreCase);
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
                            var index = Convert.ToString(drive["Index"]) ?? string.Empty;
                            var deviceId = Convert.ToString(drive["DeviceID"]) ?? string.Empty;
                            var key = string.IsNullOrWhiteSpace(deviceId) ? "index:" + index : deviceId;
                            if (string.IsNullOrWhiteSpace(key) || detectedDisks.ContainsKey(key))
                                continue;

                            detectedDisks[key] = DetectDiskType(
                                index,
                                Convert.ToString(drive["Model"]) ?? string.Empty,
                                deviceId);
                        }
                    }
                }
            }

            if (detectedDisks.Count == 1)
                return detectedDisks.Values.First();
            if (detectedDisks.Count > 1)
                return new SystemDiskTypeInfo(0, "Несколько физических дисков");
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
        Query("Модули ОЗУ", "SELECT DeviceLocator, BankLabel, Manufacturer, PartNumber, Capacity, Speed, ConfiguredClockSpeed, SMBIOSMemoryType, MemoryType, FormFactor, DataWidth, TotalWidth, ConfiguredVoltage FROM Win32_PhysicalMemory", item =>
        {
            var type = V(item, "SMBIOSMemoryType") switch { "18" => "DDR", "19" => "DDR2", "20" => "DDR2 FB-DIMM", "24" => "DDR3", "25" => "FBD2", "26" => "DDR4", "27" => "LPDDR", "28" => "LPDDR2", "29" => "LPDDR3", "30" => "LPDDR4", "31" => "Энергонезависимая память", "32" => "HBM", "33" => "HBM2", "34" => "DDR5", "35" => "LPDDR5", "36" => "HBM3", "37" => "MRDIMM", "38" => "LPDDR6", _ => V(item, "MemoryType") switch { "3" => "Синхронная DRAM", "4" => "Cache DRAM", "5" => "EDO", "6" => "EDRAM", "7" => "VRAM", "8" => "SRAM", "9" => "RAM", "10" => "ROM", "11" => "Flash", "12" => "EEPROM", "13" => "FEPROM", "14" => "EPROM", "15" => "CDRAM", "16" => "3DRAM", "17" => "SDRAM", "18" => "SGRAM", "19" => "RDRAM", "20" => "DDR", "21" => "DDR2", "22" => "DDR2 FB-DIMM", "24" => "DDR3", "25" => "FBD2", "26" => "DDR4", _ => "тип н/д" } };
            var size = ulong.TryParse(V(item, "Capacity"), out var value) ? Bytes(value) : "объём н/д";
            var hasModuleSpeed = uint.TryParse(V(item, "Speed"), out var speedValue) && speedValue > 0;
            var hasConfiguredSpeed = uint.TryParse(V(item, "ConfiguredClockSpeed"), out var configuredSpeedValue) && configuredSpeedValue > 0;
            var speed = hasModuleSpeed
                ? "Скорость модуля: " + speedValue.ToString(System.Globalization.CultureInfo.InvariantCulture) + " МГц"
                : null;
            var configuredSpeed = hasConfiguredSpeed
                ? "Настроено: " + configuredSpeedValue.ToString(System.Globalization.CultureInfo.InvariantCulture) + " МГц"
                : null;

            // Some firmware does not expose a recognized SMBIOS/WMI memory type.
            // Use the effective module speed as a conservative fallback, as the original
            // MakuTweaker did, while preferring the configured clock when it is available.
            if (type == "тип н/д")
            {
                var fallbackSpeed = hasConfiguredSpeed ? configuredSpeedValue : hasModuleSpeed ? speedValue : 0;
                type = fallbackSpeed >= 4800 ? "DDR5"
                    : fallbackSpeed >= 2133 ? "DDR4"
                    : fallbackSpeed >= 800 ? "DDR3"
                    : fallbackSpeed >= 400 ? "DDR2"
                    : fallbackSpeed > 0 ? "DDR"
                    : type;
            }
            var formFactor = V(item, "FormFactor") switch { "7" => "SIMM", "8" => "DIMM", "11" => "RIMM", "12" => "SO-DIMM", "13" => "SRIMM", "21" => "BGA", "22" => "FPBGA", "23" => "LGA", _ => string.Empty };
            var dataWidth = V(item, "DataWidth");
            var totalWidth = V(item, "TotalWidth");
            var voltage = V(item, "ConfiguredVoltage");
            return string.Join(Environment.NewLine, new[]
            {
                string.Join(" · ", new[] { V(item, "DeviceLocator"), V(item, "BankLabel"), V(item, "Manufacturer").Trim(), V(item, "PartNumber").Trim() }.Where(z => !string.IsNullOrWhiteSpace(z))),
                "Ёмкость: " + size,
                string.Join(" · ", new[] { speed, configuredSpeed, type, formFactor }.Where(z => !string.IsNullOrWhiteSpace(z))),
                dataWidth.Length > 0 || totalWidth.Length > 0 ? "Ширина данных: " + (dataWidth.Length > 0 ? dataWidth : "н/д") + " / " + (totalWidth.Length > 0 ? totalWidth : "н/д") + " бит" : null,
                voltage.Length > 0 && voltage != "0" ? "Напряжение: " + (int.TryParse(voltage, out var mv) ? (mv / 1000d).ToString("0.###") + " В" : voltage) : null
            }.Where(z => !string.IsNullOrWhiteSpace(z)));
        }, separateItems: true);
        static ulong? ReadDriverReportedVram(string adapterName, string pnpDeviceId)
        {
            if (string.IsNullOrWhiteSpace(adapterName) && string.IsNullOrWhiteSpace(pnpDeviceId))
                return null;

            try
            {
                const string adaptersPath = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
                using var adapters = Registry.LocalMachine.OpenSubKey(adaptersPath, writable: false);
                if (adapters is null)
                    return null;

                var deviceIdMatches = new List<ulong>();
                var descriptionMatches = new List<ulong>();
                foreach (var subKeyName in adapters.GetSubKeyNames())
                {
                    if (subKeyName.Length != 4 || !subKeyName.All(char.IsAsciiHexDigit))
                        continue;

                    using var adapter = adapters.OpenSubKey(subKeyName, writable: false);
                    if (adapter is null)
                        continue;

                    var raw = adapter.GetValue("HardwareInformation.qwMemorySize");
                    if (raw is null)
                        continue;

                    var bytes = raw switch
                    {
                        ulong unsignedValue => unsignedValue,
                        long signedValue when signedValue > 0 => (ulong)signedValue,
                        byte[] binaryValue when binaryValue.Length >= sizeof(ulong) => BitConverter.ToUInt64(binaryValue, 0),
                        string text when ulong.TryParse(text, System.Globalization.NumberStyles.Integer,
                            System.Globalization.CultureInfo.InvariantCulture, out var parsedValue) => parsedValue,
                        _ => 0UL
                    };
                    if (bytes == 0)
                        continue;

                    var matchingDeviceId = Convert.ToString(adapter.GetValue("MatchingDeviceId")) ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(pnpDeviceId) &&
                        !string.IsNullOrWhiteSpace(matchingDeviceId) &&
                        pnpDeviceId.StartsWith(matchingDeviceId, StringComparison.OrdinalIgnoreCase))
                    {
                        deviceIdMatches.Add(bytes);
                        continue;
                    }

                    var description = Convert.ToString(adapter.GetValue("DriverDesc")) ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(adapterName) &&
                        string.Equals(description, adapterName, StringComparison.OrdinalIgnoreCase))
                    {
                        descriptionMatches.Add(bytes);
                    }
                }

                // Prefer the PnP hardware identifier. Fall back to an exact driver-name match
                // only when the registry match is unique; never use fuzzy names for VRAM attribution.
                if (deviceIdMatches.Count == 1)
                    return deviceIdMatches[0];
                if (deviceIdMatches.Count > 1)
                    return null;
                return descriptionMatches.Count == 1 ? descriptionMatches[0] : null;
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
            var driverBytes = ReadDriverReportedVram(name, V(item, "PNPDeviceID"));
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
        Query("PCI-устройства", "SELECT Name, Manufacturer, PNPDeviceID, PNPClass, ClassGuid, Service, Status, ConfigManagerErrorCode FROM Win32_PnPEntity WHERE PNPDeviceID LIKE 'PCI%'", item =>
        {
            var name = V(item, "Name");
            var deviceId = V(item, "PNPDeviceID");
            var errorCode = V(item, "ConfigManagerErrorCode");
            var deviceState = errorCode switch
            {
                "0" => "Устройство работает правильно",
                "1" => "Устройство настроено неправильно",
                "2" => "Windows не может загрузить драйвер устройства",
                "3" => "Драйвер может быть повреждён или системе не хватает ресурсов",
                "4" => "Устройство работает неправильно: возможна ошибка драйвера или реестра",
                "5" => "Драйверу требуется ресурс, которым Windows не может управлять",
                "6" => "Конфигурация загрузки устройства конфликтует с другими устройствами",
                "7" => "Невозможно выполнить фильтрацию устройства",
                "8" => "Отсутствует загрузчик драйвера устройства",
                "9" => "Прошивка устройства некорректно сообщает используемые ресурсы",
                "10" => "Устройство не запускается",
                "11" => "Сбой устройства",
                "12" => "Недостаточно свободных ресурсов",
                "13" => "Windows не может проверить ресурсы устройства",
                "14" => "Для корректной работы требуется перезагрузка",
                "15" => "Возможна проблема повторного обнаружения устройства",
                "16" => "Windows не может определить все ресурсы устройства",
                "17" => "Устройство запрашивает неизвестный тип ресурса",
                "18" => "Требуется переустановка драйверов",
                "19" => "Сбой загрузчика VxD",
                "20" => "Возможно повреждение реестра",
                "21" => "Системный сбой; Windows удаляет устройство",
                "22" => "Устройство отключено",
                "23" => "Системный сбой устройства",
                "24" => "Устройство отсутствует, работает неправильно или не имеет всех драйверов",
                "25" => "Windows выполняет настройку устройства",
                "26" => "Windows выполняет настройку устройства",
                "27" => "Недопустимая конфигурация ресурсов устройства",
                "28" => "Драйверы устройства не установлены",
                "29" => "Устройство отключено: прошивка не предоставила необходимые ресурсы",
                "30" => "Устройство использует IRQ, занятый другим устройством",
                "31" => "Windows не может загрузить необходимые драйверы",
                "32" => "Служба драйвера отключена",
                "33" => "Windows не может определить необходимые ресурсы",
                "34" => "Windows не может определить настройки устройства",
                "35" => "В прошивке отсутствует необходимая таблица конфигурации",
                "36" => "Не удалось назначить устройству IRQ",
                "37" => "Драйвер не смог инициализировать устройство",
                "38" => "Предыдущий экземпляр драйвера ещё находится в памяти",
                "39" => "Windows не может загрузить драйвер: возможно повреждение реестра",
                "40" => "В реестре отсутствуют необходимые сведения о службе драйвера",
                "41" => "Windows не может загрузить драйвер устройства",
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
                string.IsNullOrWhiteSpace(V(item, "ClassGuid")) ? null : "GUID класса: " + V(item, "ClassGuid"),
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
            var diskType = DetectDiskType(V(item, "Index"), V(item, "Model"), V(item, "DeviceID"));
            var mediaType = V(item, "MediaType");
            var serial = V(item, "SerialNumber").Trim();
            if (serial.Length == 0 || serial.All(ch => ch == '0')) serial = string.Empty;
            return string.Join(Environment.NewLine, new[]
            {
                V(item, "Model"),
                "Ёмкость: " + size + " · Тип: " + diskType.DisplayName,
                string.IsNullOrWhiteSpace(V(item, "InterfaceType")) ? null : "Интерфейс: " + V(item, "InterfaceType"),
                string.IsNullOrWhiteSpace(mediaType) ? null : "Категория WMI: " + mediaType,
                string.IsNullOrWhiteSpace(V(item, "FirmwareRevision")) ? null : "Прошивка: " + V(item, "FirmwareRevision"),
                string.IsNullOrWhiteSpace(V(item, "Partitions")) ? null : "Разделов: " + V(item, "Partitions"),
                string.IsNullOrWhiteSpace(V(item, "Status")) ? null : "Состояние: " + V(item, "Status"),
                serial.Length > 0 ? "Серийный номер: " + serial : null
            }.Where(z => !string.IsNullOrWhiteSpace(z)));
        }, separateItems: true);
        Query("Здоровье физических накопителей", "SELECT DeviceId, FriendlyName, HealthStatus, OperationalStatus, MediaType, BusType FROM MSFT_PhysicalDisk", item =>
        {
            var health = Convert.ToInt32(item["HealthStatus"] ?? 5) switch
            {
                0 => "Исправен",
                1 => "Предупреждение",
                2 => "Неисправен",
                5 => "Неизвестно",
                _ => "Неизвестное состояние (код " + Convert.ToString(item["HealthStatus"], System.Globalization.CultureInfo.InvariantCulture) + ")"
            };
            var operational = item["OperationalStatus"] as ushort[] ?? Array.Empty<ushort>();
            var operationalText = operational.Length == 0
                ? "Не указано"
                : string.Join(", ", operational.Select(status => status switch
                {
                    2 => "Работает",
                    3 => "Деградация",
                    4 => "Перегружен",
                    5 => "Предупреждение о сбое",
                    6 => "Ошибка",
                    7 => "Неисправимая ошибка",
                    8 => "Запуск",
                    9 => "Остановка",
                    10 => "Остановлен",
                    11 => "На обслуживании",
                    12 => "Нет контакта",
                    13 => "Связь потеряна",
                    14 => "Прервано",
                    15 => "Ожидание",
                    16 => "Ошибка связанного устройства",
                    17 => "Завершено",
                    18 => "Режим питания",
                    19 => "Перемещение",
                    _ => "Код " + status.ToString(System.Globalization.CultureInfo.InvariantCulture)
                }));
            // MSFT_PhysicalDisk.MediaType: 0 = Unspecified, 3 = HDD, 4 = SSD, 5 = SCM.
            var media = Convert.ToInt32(item["MediaType"] ?? 0) switch
            {
                3 => "HDD",
                4 => "SSD",
                5 => "SCM",
                _ => "Не определён"
            };
            var bus = Convert.ToInt32(item["BusType"] ?? 0) switch
            {
                1 => "SCSI",
                2 => "ATAPI",
                3 => "ATA",
                4 => "IEEE 1394",
                5 => "SSA",
                6 => "Fibre Channel",
                7 => "USB",
                8 => "RAID",
                9 => "iSCSI",
                10 => "SAS",
                11 => "SATA",
                12 => "SD",
                13 => "MMC",
                14 => "Virtual",
                15 => "File-Backed Virtual",
                16 => "Storage Spaces",
                17 => "NVMe",
                18 => "SCM",
                19 => "UFS",
                _ => "Не определена"
            };
            return string.Join(Environment.NewLine, new[]
            {
                Convert.ToString(item["FriendlyName"]) ?? "Физический накопитель",
                "Здоровье: " + health,
                "Рабочее состояние: " + operationalText,
                "Тип носителя: " + media,
                "Шина: " + bus
            });
        }, @"root\Microsoft\Windows\Storage", separateItems: true);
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
                            // Match complete PnP instance segments. Substring matching can
                            // associate a monitor with another device that has a shared prefix.
                            var matchingNames = monitorNames
                                .Where(pair =>
                                {
                                    var instanceParts = pair.Key.Split(new[] { '\\', '#' }, StringSplitOptions.RemoveEmptyEntries);
                                    return instanceParts.Any(part => string.Equals(part, idParts[1], StringComparison.OrdinalIgnoreCase)) &&
                                        instanceParts.Any(part => string.Equals(part, idParts[2], StringComparison.OrdinalIgnoreCase));
                                })
                                .Select(pair => pair.Value)
                                .Distinct(StringComparer.OrdinalIgnoreCase)
                                .ToArray();

                            // If EDID data is ambiguous, keep the native display name instead
                            // of displaying a potentially incorrect monitor model.
                            if (matchingNames.Length == 1)
                                monitorName = matchingNames[0];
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

        if (DirectoryExistsStrict(HideNonRemovableFoldersBackupDirectory))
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
            if (!DirectoryExistsStrict(HideNonRemovableFoldersBackupDirectory))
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
                if (DirectoryExistsStrict(HideNonRemovableFoldersBackupDirectory))
                {
                    var manifestPath = Path.Combine(HideNonRemovableFoldersBackupDirectory, "manifest.json");
                    if (FileExistsStrict(manifestPath))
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
        if (!DirectoryExistsStrict(HideNonRemovableFoldersBackupDirectory))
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
        if (DirectoryExistsStrict(HideNonRemovableFoldersBackupDirectory))
            throw new InvalidOperationException("Резервная копия не удалена после восстановления.");
    }

    public ExplorerTweakState ReadExplorerTweakState()
    {
        const string advancedPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
        const string explorerPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer";
        const string policiesPath = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";
        const string galleryPath = @"Software\Classes\CLSID\{e88865ea-0e1c-4e20-9aa6-edcd0212c87c}";
        const string desktopIconsPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\HideDesktopIcons\NewStartPanel";
        const string namingTemplatesPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\NamingTemplates";

        using var key = Registry.CurrentUser.OpenSubKey(advancedPath);
        using var explorerKey = Registry.CurrentUser.OpenSubKey(explorerPath);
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
        var hideFrequent = Convert.ToInt32(explorerKey?.GetValue("ShowFrequent", 1) ?? 1) == 0;
        var hideRecent = Convert.ToInt32(policiesKey?.GetValue("NoRecentDocsHistory", 0) ?? 0) == 1;
        var checkBoxes = Convert.ToInt32(key?.GetValue("AutoCheckSelect", 0) ?? 0) == 1;
        var confirmDelete = Convert.ToInt32(policiesKey?.GetValue("ConfirmFileDelete", 0) ?? 0) == 1;

        return new ExplorerTweakState(hidden, hideExtensions, launchTo, hideGallery, showThisPc,
            removeShortcutSuffix, hideFrequent, hideRecent, checkBoxes, confirmDelete,
            DirectoryExistsStrict(HideNonRemovableFoldersBackupDirectory));
    }

    public void SetExplorerTweak(string setting, bool enabled)
    {
        const string advancedPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
        const string explorerPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer";
        const string policiesPath = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";
        const string galleryPath = @"Software\Classes\CLSID\{e88865ea-0e1c-4e20-9aa6-edcd0212c87c}";
        const string desktopIconsPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\HideDesktopIcons\NewStartPanel";
        const string namingTemplatesPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\NamingTemplates";
        const string thisPcClsid = "{20D04FE0-3AEA-1069-A2D8-08002B30309D}";

        var (keyPath, valueName, desiredValue, desiredKind, deleteValue) = setting switch
        {
            "Hidden" => (advancedPath, "Hidden", (object)(enabled ? 1 : 2), RegistryValueKind.DWord, false),
            "HideFileExt" => (advancedPath, "HideFileExt", (object)(enabled ? 0 : 1), RegistryValueKind.DWord, false),
            "LaunchTo" => (advancedPath, "LaunchTo", (object)(enabled ? 1 : 2), RegistryValueKind.DWord, false),
            "ShowFrequent" => (explorerPath, "ShowFrequent", (object)(enabled ? 0 : 1), RegistryValueKind.DWord, false),
            "AutoCheckSelect" => (advancedPath, "AutoCheckSelect", (object)(enabled ? 1 : 0), RegistryValueKind.DWord, false),
            "HideGallery" => (galleryPath, "System.IsPinnedToNameSpaceTree", (object)(enabled ? 0 : 1), RegistryValueKind.DWord, false),
            "ShowThisPcDesktopIcon" => (desktopIconsPath, thisPcClsid, (object)(enabled ? 0 : 1), RegistryValueKind.DWord, false),
            "RemoveShortcutSuffix" => (namingTemplatesPath, "ShortcutNameTemplate", (object)"%s.lnk", RegistryValueKind.String, !enabled),
            "ShowRecent" => (policiesPath, "NoRecentDocsHistory", (object)(enabled ? 1 : 0), RegistryValueKind.DWord, false),
            "ConfirmFileDelete" => (policiesPath, "ConfirmFileDelete", (object)(enabled ? 1 : 0), RegistryValueKind.DWord, false),
            _ => throw new ArgumentOutOfRangeException(nameof(setting), "Неизвестная настройка Проводника.")
        };

        using var existingKey = Registry.CurrentUser.OpenSubKey(keyPath, writable: false);
        var keyExisted = existingKey is not null;
        using var key = Registry.CurrentUser.CreateSubKey(keyPath, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть пользовательские настройки Проводника.");

        var previousExists = key.GetValueNames().Contains(valueName, StringComparer.OrdinalIgnoreCase);
        var previousValue = previousExists
            ? key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames)
            : null;
        var previousKind = previousExists ? key.GetValueKind(valueName) : RegistryValueKind.String;

        try
        {
            if (deleteValue)
                key.DeleteValue(valueName, throwOnMissingValue: false);
            else
                key.SetValue(valueName, desiredValue, desiredKind);

            var actualExists = key.GetValueNames().Contains(valueName, StringComparer.OrdinalIgnoreCase);
            var verified = deleteValue
                ? !actualExists
                : actualExists &&
                    key.GetValueKind(valueName) == desiredKind &&
                    Equals(key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames), desiredValue);
            if (!verified)
                throw new InvalidOperationException("Windows не подтвердила изменение параметра Проводника: " + valueName + ".");
        }
        catch (Exception applyException)
        {
            try
            {
                if (previousExists)
                    key.SetValue(valueName, previousValue!, previousKind);
                else
                    key.DeleteValue(valueName, throwOnMissingValue: false);

                var rollbackExists = key.GetValueNames().Contains(valueName, StringComparer.OrdinalIgnoreCase);
                if (rollbackExists != previousExists ||
                    (previousExists &&
                        (key.GetValueKind(valueName) != previousKind ||
                         !Equals(key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames), previousValue))))
                    throw new InvalidOperationException("Windows не подтвердила восстановление исходного параметра " + valueName + ".");
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Не удалось изменить настройку Проводника и подтвердить восстановление исходного значения.",
                    applyException, rollbackException);
            }

            if (!keyExisted && key.GetValueNames().Length == 0 && key.GetSubKeyNames().Length == 0)
            {
                key.Dispose();
                Registry.CurrentUser.DeleteSubKey(keyPath, throwOnMissingSubKey: false);
            }

            throw;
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
            throw 'Windows вернула некорректную локальную конфигурацию EnableVirtualizationBasedSecurity.'
        }
    }
}
$managedVbsPath = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\DeviceGuard'
$managedVbsPolicy = $null
if (Test-Path -LiteralPath $managedVbsPath -ErrorAction Stop) {
    $managedVbsKey = Get-Item -LiteralPath $managedVbsPath -ErrorAction Stop
    if ($managedVbsKey.GetValueNames() -contains 'EnableVirtualizationBasedSecurity') {
        $managedVbsPolicy = $managedVbsKey.GetValue('EnableVirtualizationBasedSecurity')
        if ($managedVbsPolicy -isnot [int] -or $managedVbsPolicy -notin @(0, 1)) {
            throw 'Windows вернула некорректную политику EnableVirtualizationBasedSecurity.'
        }
    }
}
$vbs = if ($null -ne $managedVbsPolicy) { $managedVbsPolicy -eq 1 } elseif ($null -ne $vbsPolicy) { $vbsPolicy -eq 1 } else { $vbsStatus -gt 0 }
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
} elseif ($policy.GetValueKind('ExcludeWUDriversInQualityUpdate') -eq [Microsoft.Win32.RegistryValueKind]::DWord -and
    $driver -is [int] -and $driver -in @(0, 1)) {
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
$productVersion = $null
$hasTargetFlag = $false
$hasTargetInfo = $false
$hasProductVersion = $false
if ($null -ne $policy) {
    $names = $policy.GetValueNames()
    $hasTargetFlag = $names -contains 'TargetReleaseVersion'
    $hasTargetInfo = $names -contains 'TargetReleaseVersionInfo'
    $hasProductVersion = $names -contains 'ProductVersion'
    if ($hasTargetFlag) { $targetFlag = $policy.GetValue('TargetReleaseVersion') }
    if ($hasTargetInfo) { $targetInfo = $policy.GetValue('TargetReleaseVersionInfo') }
    if ($hasProductVersion) { $productVersion = $policy.GetValue('ProductVersion') }
}
if (-not $hasTargetFlag -and -not $hasTargetInfo -and -not $hasProductVersion) {
    $target = ''
} elseif ($targetFlag -is [int] -and
    $policy.GetValueKind('TargetReleaseVersion') -eq [Microsoft.Win32.RegistryValueKind]::DWord -and
    $targetFlag -eq 0 -and -not $hasTargetInfo -and -not $hasProductVersion) {
    $target = ''
} elseif ($targetFlag -is [int] -and
    $policy.GetValueKind('TargetReleaseVersion') -eq [Microsoft.Win32.RegistryValueKind]::DWord -and
    $targetFlag -eq 1 -and $hasTargetInfo -and $hasProductVersion -and
    $policy.GetValueKind('TargetReleaseVersionInfo') -eq [Microsoft.Win32.RegistryValueKind]::String -and
    $policy.GetValueKind('ProductVersion') -eq [Microsoft.Win32.RegistryValueKind]::String -and
    $targetInfo -is [string] -and -not [string]::IsNullOrWhiteSpace($targetInfo) -and
    $productVersion -is [string]) {
    $os = Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion' -Name CurrentBuildNumber -ErrorAction Stop
    $build = 0
    if (-not [int]::TryParse([string]$os.CurrentBuildNumber, [ref]$build)) {
        throw 'Не удалось определить версию Windows для проверки политики целевого выпуска.'
    }
    $expectedProductVersion = if ($build -ge 22000) { 'Windows 11' } else { 'Windows 10' }
    if ($productVersion -ne $expectedProductVersion) {
        throw ('Политика целевого выпуска некорректна: ProductVersion=' + $productVersion +
            ', ожидалось ' + $expectedProductVersion + '.')
    }
    $target = $targetInfo
} else {
    throw 'Windows вернула неполную или некорректную политику целевого выпуска Windows.'
}
$auPath = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU'
$noAutoUpdate = 0
if (Test-Path -LiteralPath $auPath) {
    $au = Get-Item -LiteralPath $auPath -ErrorAction Stop
    if ($au.GetValueNames() -contains 'NoAutoUpdate') {
        $noAutoUpdate = $au.GetValue('NoAutoUpdate')
        if ($au.GetValueKind('NoAutoUpdate') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
            $noAutoUpdate -isnot [int] -or $noAutoUpdate -notin @(0, 1)) {
            throw 'Windows вернула некорректный тип или значение политики NoAutoUpdate.'
        }
    }
}
$disableAccess = 0
if ($null -ne $policy -and $policy.GetValueNames() -contains 'DisableWindowsUpdateAccess') {
    $disableAccess = $policy.GetValue('DisableWindowsUpdateAccess')
    if ($policy.GetValueKind('DisableWindowsUpdateAccess') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
        $disableAccess -isnot [int] -or $disableAccess -notin @(0, 1)) {
        throw 'Windows вернула некорректный тип или значение политики DisableWindowsUpdateAccess.'
    }
}
$policyDisabled = ($noAutoUpdate -eq 1) -or ($disableAccess -eq 1)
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

        updateDisabled = updateDisabled || policyDisabled;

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

    private static readonly string[] WindowsUpdatePauseBackupValueNames =
    [
        "PauseUpdatesStartTime",
        "PauseUpdatesExpiryTime",
        "PauseFeatureUpdatesStartTime",
        "PauseFeatureUpdatesEndTime",
        "PauseQualityUpdatesStartTime",
        "PauseQualityUpdatesEndTime",
        "ActiveHoursStart",
        "ActiveHoursEnd"
    ];

    public Task<WindowsUpdatePauseState> ReadWindowsUpdatePauseStateAsync()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings", writable: false);
        DateTimeOffset? pauseUntil = null;
        if (key is not null)
        {
            var validPausePolicy = true;
            var pauseDates = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in WindowsUpdatePauseValueNames)
            {
                if (!key.GetValueNames().Contains(name, StringComparer.OrdinalIgnoreCase) ||
                    key.GetValueKind(name) != RegistryValueKind.String ||
                    key.GetValue(name) is not string raw ||
                    !DateTimeOffset.TryParse(
                        raw,
                        System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                        out var parsed))
                {
                    validPausePolicy = false;
                    break;
                }

                pauseDates[name] = parsed;
            }

            if (validPausePolicy)
            {
                validPausePolicy =
                    pauseDates["PauseUpdatesExpiryTime"] > pauseDates["PauseUpdatesStartTime"] &&
                    pauseDates["PauseFeatureUpdatesEndTime"] > pauseDates["PauseFeatureUpdatesStartTime"] &&
                    pauseDates["PauseQualityUpdatesEndTime"] > pauseDates["PauseQualityUpdatesStartTime"];
            }

            if (validPausePolicy)
                pauseUntil = pauseDates["PauseUpdatesExpiryTime"];
        }

        return Task.FromResult(new WindowsUpdatePauseState(pauseUntil, FileExistsStrict(WindowsUpdatePauseBackupPath)));
    }

    public async Task PauseWindowsUpdateAsync()
    {
        if (FileExistsStrict(WindowsUpdatePauseBackupPath))
            throw new InvalidOperationException("Сначала восстановите предыдущие параметры приостановки Windows Update.");

        var previous = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        using (var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings", writable: false))
        {
            previous["$AssistantOriginalKeyExists"] = (key is not null).ToString();
            foreach (var name in WindowsUpdatePauseBackupValueNames)
            {
                var value = key?.GetValue(name);
                if (value is not null)
                {
                    var valueKind = key!.GetValueKind(name);
                    var validTypeAndValue = name is "ActiveHoursStart" or "ActiveHoursEnd"
                        ? valueKind == RegistryValueKind.DWord && value is int activeHour && activeHour is >= 0 and <= 23
                        : valueKind == RegistryValueKind.String && value is string;
                    if (!validTypeAndValue)
                    {
                        throw new InvalidOperationException(
                            "Исходное значение " + name + " имеет неизвестный тип или формат. Приостановка обновлений отменена без изменения настроек.");
                    }
                }
                previous[name] = Convert.ToString(value);
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(WindowsUpdatePauseBackupPath)!);
        var backupTempPath = WindowsUpdatePauseBackupPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(backupTempPath, JsonSerializer.Serialize(previous));
            File.Move(backupTempPath, WindowsUpdatePauseBackupPath);
        }
        finally
        {
            if (File.Exists(backupTempPath))
                File.Delete(backupTempPath);
        }

        // Preserve the original MakuTweaker pause semantics: the pause expires on 2077-01-01.
        const string start = "2015-01-01T00:00:00Z";
        const string end = "2077-01-01T00:00:00Z";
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
New-ItemProperty -Path $path -Name ActiveHoursStart -PropertyType DWord -Value 9 -Force -ErrorAction Stop | Out-Null
New-ItemProperty -Path $path -Name ActiveHoursEnd -PropertyType DWord -Value 2 -Force -ErrorAction Stop | Out-Null
";
        try
        {
            await RunElevatedPowerShellAsync(script);
            var state = await ReadWindowsUpdatePauseStateAsync();
            if (!state.PauseUntil.HasValue ||
                state.PauseUntil.Value != DateTimeOffset.Parse(end, System.Globalization.CultureInfo.InvariantCulture))
                throw new InvalidOperationException("Windows не подтвердила срок приостановки обновлений до 01.01.2077.");
            using var verifyKey = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings", writable: false);
            foreach (var name in WindowsUpdatePauseBackupValueNames)
            {
                var expected = name switch
                {
                    "ActiveHoursStart" => "9",
                    "ActiveHoursEnd" => "2",
                    _ => name.EndsWith("StartTime", StringComparison.OrdinalIgnoreCase) ? start : end
                };
                var actual = Convert.ToString(verifyKey?.GetValue(name));
                if (!string.Equals(actual, expected, StringComparison.Ordinal))
                    throw new InvalidOperationException("Windows не подтвердила параметр " + name + ".");
                if ((name is "ActiveHoursStart" or "ActiveHoursEnd") &&
                    verifyKey?.GetValueKind(name) != RegistryValueKind.DWord)
                    throw new InvalidOperationException("Windows не подтвердила тип DWORD параметра " + name + ".");
            }
        }
        catch (OperationCanceledException cancellationException)
        {
            try
            {
                if (FileExistsStrict(WindowsUpdatePauseBackupPath))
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
        if (!FileExistsStrict(WindowsUpdatePauseBackupPath))
            throw new InvalidOperationException("Резервная копия параметров Windows Update не найдена.");
        var backupJson = await File.ReadAllTextAsync(WindowsUpdatePauseBackupPath);
        var backup = JsonSerializer.Deserialize<Dictionary<string, string?>>(backupJson)
            ?? throw new InvalidOperationException("Резервная копия параметров Windows Update повреждена.");

        var hasOriginalKeyMetadata = backup.TryGetValue("$AssistantOriginalKeyExists", out var originalKeyExistsText);
        var backupNames = hasOriginalKeyMetadata
            ? WindowsUpdatePauseBackupValueNames
            : backup.Count == WindowsUpdatePauseValueNames.Length
                ? WindowsUpdatePauseValueNames
                : WindowsUpdatePauseBackupValueNames;
        var expectedBackupCount = backupNames.Length + (hasOriginalKeyMetadata ? 1 : 0);
        if (backup.Count != expectedBackupCount || backupNames.Any(name => !backup.ContainsKey(name)) ||
            (hasOriginalKeyMetadata && !bool.TryParse(originalKeyExistsText, out _)))
        {
            throw new InvalidOperationException(
                "Резервная копия Windows Update имеет неполную или неизвестную структуру. Исходные параметры не изменены; файл резервной копии сохранён.");
        }

        var backupPath = WindowsUpdatePauseBackupPath.Replace("'", "''");
        var names = string.Join(", ", backupNames.Select(name => "'" + name + "'"));
        var script = "$backupPath = '" + backupPath + @"'
$path = 'HKLM:\SOFTWARE\Microsoft\WindowsUpdate\UX\Settings'
$backup = Get-Content -LiteralPath $backupPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
$originalKeyExistsProperty = $backup.PSObject.Properties['$AssistantOriginalKeyExists']
$originalKeyExists = $null -eq $originalKeyExistsProperty -or [bool]::Parse([string]$originalKeyExistsProperty.Value)
$hasValuesToRestore = $false
foreach ($name in @(" + names + @")) {
    $entry = $backup.PSObject.Properties[$name]
    if ($null -ne $entry -and $null -ne $entry.Value) { $hasValuesToRestore = $true; break }
}
if ($hasValuesToRestore -or $originalKeyExists) { New-Item -Path $path -Force -ErrorAction Stop | Out-Null }
$dwordNames = @('ActiveHoursStart', 'ActiveHoursEnd')
foreach ($name in @(" + names + @")) {
    $entry = $backup.PSObject.Properties[$name]
    if ($null -eq $entry -or $null -eq $entry.Value) {
        if (Test-Path -LiteralPath $path -ErrorAction Stop) {
            $current = Get-ItemProperty -LiteralPath $path -ErrorAction Stop
            if ($current.PSObject.Properties.Name -contains $name) {
                Remove-ItemProperty -LiteralPath $path -Name $name -ErrorAction Stop
            }
        }
    } elseif ($name -in $dwordNames) {
        New-ItemProperty -Path $path -Name $name -PropertyType DWord -Value ([int]$entry.Value) -Force -ErrorAction Stop | Out-Null
    } else {
        New-ItemProperty -Path $path -Name $name -PropertyType String -Value ([string]$entry.Value) -Force -ErrorAction Stop | Out-Null
    }
}
if (-not $originalKeyExists -and (Test-Path -LiteralPath $path -ErrorAction Stop)) {
    $remaining = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($remaining.ValueCount -eq 0 -and $remaining.SubKeyCount -eq 0) {
        Remove-Item -LiteralPath $path -Force -ErrorAction Stop
    }
}
";
        await RunElevatedPowerShellAsync(script);

        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings", writable: false);
        if (hasOriginalKeyMetadata &&
            (bool.Parse(originalKeyExistsText!) != (key is not null)))
            throw new InvalidOperationException("Windows не подтвердила исходное состояние раздела Windows Update. Резервная копия сохранена.");
        foreach (var name in backupNames)
        {
            backup.TryGetValue(name, out var expected);
            var actual = Convert.ToString(key?.GetValue(name));
            if (!string.Equals(actual, expected, StringComparison.Ordinal))
                throw new InvalidOperationException("Windows не подтвердила восстановление параметра " + name + ". Резервная копия сохранена.");
            if (expected is not null)
            {
                var expectedKind = name is "ActiveHoursStart" or "ActiveHoursEnd"
                    ? RegistryValueKind.DWord
                    : RegistryValueKind.String;
                if (key?.GetValueKind(name) != expectedKind)
                    throw new InvalidOperationException("Windows не подтвердила исходный тип параметра " + name + ". Резервная копия сохранена.");
            }
        }
        File.Delete(WindowsUpdatePauseBackupPath);
    }


    public bool HasWindowsUpdateDisableBackup() => FileExistsStrict(WindowsUpdateDisableBackupPath);

    public async Task SetWindowsUpdateDisabledAsync(bool disabled)
    {
        if (!disabled)
        {
            if (FileExistsStrict(WindowsUpdateDisableBackupPath))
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

        if (FileExistsStrict(WindowsUpdateDisableBackupPath))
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
    $key = if (Test-Path -LiteralPath $item.Path -ErrorAction Stop) {
        Get-Item -LiteralPath $item.Path -ErrorAction Stop
    } else {
        $null
    }
    $exists = $null -ne $key -and $key.GetValueNames() -contains $item.Name
    $value = 0
    $kind = 'DWord'
    if ($exists) {
        $kind = $key.GetValueKind($item.Name).ToString()
        $value = $key.GetValue($item.Name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
    }
    $saved += [pscustomobject]@{
        Path = $item.Path
        Name = $item.Name
        Exists = $exists
        Kind = $kind
        Value = $value
    }
}
$service = Get-CimInstance Win32_Service -Filter ""Name='wuauserv'"" -ErrorAction Stop
if ($service.State -notin @('Running', 'Stopped')) { throw ('Служба Windows Update сейчас меняет состояние: ' + $service.State + '. Повторите позже.') }
if ($service.StartMode -notin @('Auto', 'Manual', 'Disabled')) { throw ('Неподдерживаемый исходный режим запуска wuauserv: ' + $service.StartMode) }
$serviceNames = @('wuauserv', 'UsoSvc', 'WaaSMedicSvc', 'DoSvc', 'BITS')
$services = @()
foreach ($name in $serviceNames) {
    $current = Get-CimInstance Win32_Service -Filter (""Name='"" + $name + ""'"") -ErrorAction Stop
    if ($null -eq $current) { continue }
    if ($current.State -notin @('Running', 'Stopped')) {
        throw ('Служба ' + $name + ' сейчас меняет состояние: ' + $current.State + '. Операция отменена до внесения изменений.')
    }
    if ($current.StartMode -notin @('Auto', 'Manual', 'Disabled')) {
        throw ('Неподдерживаемый исходный режим запуска службы ' + $name + ': ' + $current.StartMode + '.')
    }
    $serviceKey = ""HKLM:\SYSTEM\CurrentControlSet\Services\"" + $name
    $startValue = $null
    $delayedValue = $null
    $startExists = $false
    $delayedExists = $false
    if (Test-Path -LiteralPath $serviceKey -ErrorAction Stop) {
        $serviceRegistry = Get-Item -LiteralPath $serviceKey -ErrorAction Stop
        $serviceValueNames = $serviceRegistry.GetValueNames()
        $startExists = $serviceValueNames -contains 'Start'
        $delayedExists = $serviceValueNames -contains 'DelayedAutoStart'
        if ($startExists) {
            if ($serviceRegistry.GetValueKind('Start') -ne [Microsoft.Win32.RegistryValueKind]::DWord) {
                throw ('Невозможно безопасно сохранить Start службы ' + $name + ': ожидается DWORD.')
            }
            $startValue = $serviceRegistry.GetValue('Start')
            if ($startValue -isnot [int] -or $startValue -notin @(0, 1, 2, 3, 4)) {
                throw ('Невозможно безопасно сохранить неизвестное значение Start службы ' + $name + '.')
            }
        }
        if ($delayedExists) {
            if ($serviceRegistry.GetValueKind('DelayedAutoStart') -ne [Microsoft.Win32.RegistryValueKind]::DWord) {
                throw ('Невозможно безопасно сохранить DelayedAutoStart службы ' + $name + ': ожидается DWORD.')
            }
            $delayedValue = $serviceRegistry.GetValue('DelayedAutoStart')
            if ($delayedValue -isnot [int] -or $delayedValue -notin @(0, 1)) {
                throw ('Невозможно безопасно сохранить неизвестное значение DelayedAutoStart службы ' + $name + '.')
            }
        }
        if ($startExists) {
            $expectedStartValue = switch ([string]$current.StartMode) {
                'Auto' { 2 }
                'Manual' { 3 }
                'Disabled' { 4 }
                default { throw ('Неподдерживаемый режим запуска службы ' + $name + '.') }
            }
            if ($startValue -ne $expectedStartValue) {
                throw ('Состояние службы ' + $name + ' противоречиво: CIM StartMode=' +
                    $current.StartMode + ', реестровый Start=' + $startValue + '.')
            }
        }
        if ($delayedExists -and $delayedValue -eq 1 -and $current.StartMode -ne 'Auto') {
            throw ('Служба ' + $name + ' имеет DelayedAutoStart=1 при режиме запуска ' + $current.StartMode + '.')
        }
    }
    $services += [pscustomobject]@{
        Name = $name
        StartMode = [string]$current.StartMode
        State = [string]$current.State
        StartExists = $startExists
        StartValue = $startValue
        DelayedAutoStartExists = $delayedExists
        DelayedAutoStart = $delayedValue
    }
}
$taskPaths = @(
    '\Microsoft\Windows\WindowsUpdate\',
    '\Microsoft\Windows\UpdateOrchestrator\',
    '\Microsoft\Windows\WaaSMedic\'
)
$taskMap = @{}
$allScheduledTasks = @(Get-ScheduledTask -ErrorAction Stop)
foreach ($task in @($allScheduledTasks | Where-Object { $_.TaskPath -in $taskPaths })) {
    $key = [string]$task.TaskPath + [string]$task.TaskName
    $taskMap[$key] = [pscustomobject]@{
        TaskPath = [string]$task.TaskPath
        TaskName = [string]$task.TaskName
        Enabled = ([string]$task.State -ne 'Disabled')
    }
}
$extraTasks = @(
    @{ Path = '\Microsoft\Windows\Filler\'; Name = 'SIH' },
    @{ Path = '\Microsoft\Windows\Setup\'; Name = 'EOSNotify' },
    @{ Path = '\Microsoft\Windows\Setup\'; Name = 'UpdateNotificationMgr' }
)
foreach ($entry in $extraTasks) {
    $task = $allScheduledTasks | Where-Object {
        $_.TaskPath -eq $entry.Path -and $_.TaskName -eq $entry.Name
    } | Select-Object -First 1
    if ($null -ne $task) {
        $key = [string]$task.TaskPath + [string]$task.TaskName
        $taskMap[$key] = [pscustomobject]@{
            TaskPath = [string]$task.TaskPath
            TaskName = [string]$task.TaskName
            Enabled = ([string]$task.State -ne 'Disabled')
        }
    }
}
$hostsPath = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
$hostsMarker = '# BEGIN ASSISTANT WINDOWS UPDATE BLOCK'
$hostsFileExisted = Test-Path -LiteralPath $hostsPath -ErrorAction Stop
$hostsHadContent = $false
$hostsHadTrailingNewline = $true
if ($hostsFileExisted) {
    $originalHostsBytes = [IO.File]::ReadAllBytes($hostsPath)
    $hostsHadContent = $originalHostsBytes.Length -gt 0
    $hostsText = [IO.File]::ReadAllText($hostsPath)
    if ($hostsHadContent) {
        $hostsHadTrailingNewline = $hostsText.EndsWith(""`n"")
    }
    if ($hostsText.Contains($hostsMarker)) { throw 'В hosts уже найден блок Assistant. Сначала восстановите предыдущую операцию.' }
}
$document = [pscustomobject]@{
    Registry = $saved
    RegistryKeys = @(
        [pscustomobject]@{ Path = 'HKLM:\SOFTWARE\Policies'; Exists = (Test-Path -LiteralPath 'HKLM:\SOFTWARE\Policies' -ErrorAction Stop) },
        [pscustomobject]@{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft'; Exists = (Test-Path -LiteralPath 'HKLM:\SOFTWARE\Policies\Microsoft' -ErrorAction Stop) },
        [pscustomobject]@{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows'; Exists = (Test-Path -LiteralPath 'HKLM:\SOFTWARE\Policies\Microsoft\Windows' -ErrorAction Stop) },
        [pscustomobject]@{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate'; Exists = (Test-Path -LiteralPath 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate' -ErrorAction Stop) },
        [pscustomobject]@{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU'; Exists = (Test-Path -LiteralPath 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU' -ErrorAction Stop) }
    )
    ServiceStartMode = [string]$service.StartMode
    ServiceState = [string]$service.State
    Services = @($services)
    Tasks = @($taskMap.Values)
    HostsBlockManaged = $true
    HostsFileExisted = $hostsFileExisted
    HostsHadContent = $hostsHadContent
    HostsHadTrailingNewline = $hostsHadTrailingNewline
}
New-Item -ItemType Directory -Path (Split-Path -Parent $backupPath) -Force -ErrorAction Stop | Out-Null
$temporaryBackupPath = $backupPath + '.tmp'
try {
    ConvertTo-Json -InputObject $document -Depth 6 -ErrorAction Stop |
        Set-Content -LiteralPath $temporaryBackupPath -Encoding UTF8 -ErrorAction Stop
    Move-Item -LiteralPath $temporaryBackupPath -Destination $backupPath -ErrorAction Stop
} catch {
    Remove-Item -LiteralPath $temporaryBackupPath -Force -ErrorAction SilentlyContinue
    throw
}

$wuPath = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate'
$auPath = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU'
New-Item -Path $wuPath -Force -ErrorAction Stop | Out-Null
New-Item -Path $auPath -Force -ErrorAction Stop | Out-Null
New-ItemProperty -Path $wuPath -Name 'DoNotConnectToWindowsUpdateInternetLocations' -PropertyType DWord -Value 1 -Force -ErrorAction Stop | Out-Null
New-ItemProperty -Path $wuPath -Name 'DisableWindowsUpdateAccess' -PropertyType DWord -Value 1 -Force -ErrorAction Stop | Out-Null
New-ItemProperty -Path $wuPath -Name 'DisableDualScan' -PropertyType DWord -Value 1 -Force -ErrorAction Stop | Out-Null
New-ItemProperty -Path $auPath -Name 'NoAutoUpdate' -PropertyType DWord -Value 1 -Force -ErrorAction Stop | Out-Null
foreach ($entry in $document.Services) {
    $current = Get-CimInstance Win32_Service -Filter (""Name='"" + $entry.Name + ""'"") -ErrorAction Stop
    if ($null -eq $current) { throw ('Служба ' + $entry.Name + ' исчезла во время отключения.') }
    if ($current.State -ne 'Stopped') { Stop-Service -Name $entry.Name -ErrorAction Stop }
    Set-Service -Name $entry.Name -StartupType Disabled -ErrorAction Stop
}
foreach ($entry in $document.Tasks) {
    if ($entry.Enabled) {
        Disable-ScheduledTask -TaskName $entry.TaskName -TaskPath $entry.TaskPath -ErrorAction Stop | Out-Null
    }
}
$hostsPath = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
$hostsBlock = @(
    '# BEGIN ASSISTANT WINDOWS UPDATE BLOCK',
    '127.0.0.1 index.wp.microsoft.com',
    '127.0.0.1 update.microsoft.com',
    '127.0.0.1 slscr.update.microsoft.com',
    '127.0.0.1 fe2.update.microsoft.com',
    '# END ASSISTANT WINDOWS UPDATE BLOCK',
    ''
) -join [Environment]::NewLine
$existingHosts = [IO.File]::ReadAllText($hostsPath)
$hostsEncoding = [Text.Encoding]::ASCII
$hostsPrefix = [IO.File]::ReadAllBytes($hostsPath)
if ($hostsPrefix.Length -ge 4 -and $hostsPrefix[0] -eq 0 -and $hostsPrefix[1] -eq 0 -and $hostsPrefix[2] -eq 254 -and $hostsPrefix[3] -eq 255) {
    $hostsEncoding = [Text.Encoding]::BigEndianUnicode
    $hostsEncoding = [Text.Encoding]::GetEncoding(12001)
} elseif ($hostsPrefix.Length -ge 4 -and $hostsPrefix[0] -eq 255 -and $hostsPrefix[1] -eq 254 -and $hostsPrefix[2] -eq 0 -and $hostsPrefix[3] -eq 0) {
    $hostsEncoding = [Text.Encoding]::UTF32
} elseif ($hostsPrefix.Length -ge 2 -and $hostsPrefix[0] -eq 254 -and $hostsPrefix[1] -eq 255) {
    $hostsEncoding = [Text.Encoding]::BigEndianUnicode
} elseif ($hostsPrefix.Length -ge 2 -and $hostsPrefix[0] -eq 255 -and $hostsPrefix[1] -eq 254) {
    $hostsEncoding = [Text.Encoding]::Unicode
}
if ($existingHosts.Length -gt 0 -and -not $existingHosts.EndsWith(""`n"")) {
    [IO.File]::AppendAllText($hostsPath, [Environment]::NewLine, $hostsEncoding)
}
[IO.File]::AppendAllText($hostsPath, $hostsBlock, $hostsEncoding)
foreach ($entry in $document.Services) {
    $current = Get-CimInstance Win32_Service -Filter (""Name='"" + $entry.Name + ""'"") -ErrorAction Stop
    if ($current.State -ne 'Stopped' -or $current.StartMode -ne 'Disabled') {
        throw ('Windows не подтвердила отключение службы ' + $entry.Name + '.')
    }
}
foreach ($entry in $document.Tasks) {
    $currentTask = Get-ScheduledTask -TaskName $entry.TaskName -TaskPath $entry.TaskPath -ErrorAction Stop
    if ([string]$currentTask.State -ne 'Disabled') {
        throw ('Windows не подтвердила отключение задачи ' + $entry.TaskPath + $entry.TaskName + '.')
    }
}
$hostsText = [IO.File]::ReadAllText($hostsPath)
if (-not $hostsText.Contains('# BEGIN ASSISTANT WINDOWS UPDATE BLOCK') -or -not $hostsText.Contains('# END ASSISTANT WINDOWS UPDATE BLOCK')) {
    throw 'Windows не подтвердила добавление блока блокировки обновлений в hosts.'
}
foreach ($item in $items) {
    $policyKey = Get-Item -LiteralPath $item.Path -ErrorAction Stop
    if ($policyKey.GetValueKind($item.Name) -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
        [int]$policyKey.GetValue($item.Name) -ne 1) {
        throw ('Windows не подтвердила DWORD-политику ' + $item.Name)
    }
}
";
        try
        {
            await RunElevatedPowerShellAsync(script);
            if (!FileExistsStrict(WindowsUpdateDisableBackupPath))
                throw new InvalidOperationException("Резервная копия Windows Update не найдена после применения настроек.");
            var snapshot = await ReadWindowsUpdateSnapshotAsync();
            if (!snapshot.UpdateDisabled || snapshot.UpdateServiceRunning || snapshot.UpdateServiceStartMode != "Disabled")
                throw new InvalidOperationException("Windows не подтвердила отключение службы Windows Update.");
        }
        catch (OperationCanceledException cancellationException)
        {
            try
            {
                if (FileExistsStrict(WindowsUpdateDisableBackupPath))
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
                if (FileExistsStrict(WindowsUpdateDisableBackupPath))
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
        if (!FileExistsStrict(WindowsUpdateDisableBackupPath))
            throw new InvalidOperationException("Резервная копия Windows Update не найдена.");
        var backupPath = WindowsUpdateDisableBackupPath.Replace("'", "''");
        var script = "$backupPath = '" + backupPath + @"'
$document = Get-Content -LiteralPath $backupPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
foreach ($item in $document.Registry) {
    if ($item.Exists) {
        New-Item -Path $item.Path -Force -ErrorAction Stop | Out-Null
        $kind = if ($null -ne $item.PSObject.Properties['Kind']) { [Enum]::Parse([Microsoft.Win32.RegistryValueKind], [string]$item.Kind) } else { [Microsoft.Win32.RegistryValueKind]::DWord }
        New-ItemProperty -Path $item.Path -Name $item.Name -PropertyType $kind -Value $item.Value -Force -ErrorAction Stop | Out-Null
    } else {
        if (Test-Path -LiteralPath $item.Path -ErrorAction Stop) {
            $key = Get-Item -LiteralPath $item.Path -ErrorAction Stop
            if ($key.GetValueNames() -contains $item.Name) {
                Remove-ItemProperty -LiteralPath $item.Path -Name $item.Name -ErrorAction Stop
            }
        }
    }
}
$savedServices = @()
if ($null -ne $document.Services) {
    $savedServices = @($document.Services)
} else {
    $savedServices = @([pscustomobject]@{
        Name = 'wuauserv'
        StartMode = [string]$document.ServiceStartMode
        State = [string]$document.ServiceState
        StartValue = $null
        DelayedAutoStart = $null
    })
}
foreach ($entry in $savedServices) {
    $current = Get-CimInstance Win32_Service -Filter (""Name='"" + $entry.Name + ""'"") -ErrorAction Stop
    if ($null -eq $current) { throw ('Служба ' + $entry.Name + ' не найдена при восстановлении.') }
    if ([string]$current.StartMode -ne [string]$entry.StartMode) {
        $startupType = switch ([string]$entry.StartMode) {
            'Auto' { 'Automatic' }
            'Manual' { 'Manual' }
            'Disabled' { 'Disabled' }
            default { throw ('Неизвестный исходный режим запуска службы ' + $entry.Name + ': ' + $entry.StartMode) }
        }
        Set-Service -Name $entry.Name -StartupType $startupType -ErrorAction Stop
    }
    $serviceKey = 'HKLM:\SYSTEM\CurrentControlSet\Services\' + $entry.Name
    $serviceRegistry = Get-Item -LiteralPath $serviceKey -ErrorAction Stop
    $serviceValueNames = $serviceRegistry.GetValueNames()
    $hasStartSnapshot = $null -ne $entry.PSObject.Properties['StartExists'] -or $null -ne $entry.StartValue
    $hasDelayedSnapshot = $null -ne $entry.PSObject.Properties['DelayedAutoStartExists'] -or $null -ne $entry.DelayedAutoStart
    if ($hasStartSnapshot) {
        $startExists = if ($null -ne $entry.PSObject.Properties['StartExists']) { [bool]$entry.StartExists } else { $true }
        if ($startExists) {
            if (-not ($serviceValueNames -contains 'Start') -or
                $serviceRegistry.GetValueKind('Start') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
                $serviceRegistry.GetValue('Start') -isnot [int] -or
                $serviceRegistry.GetValue('Start') -ne [int]$entry.StartValue) {
                New-ItemProperty -LiteralPath $serviceKey -Name Start -PropertyType DWord -Value ([int]$entry.StartValue) -Force -ErrorAction Stop | Out-Null
                $serviceRegistry = Get-Item -LiteralPath $serviceKey -ErrorAction Stop
                if ($serviceRegistry.GetValueKind('Start') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
                    $serviceRegistry.GetValue('Start') -isnot [int] -or
                    $serviceRegistry.GetValue('Start') -ne [int]$entry.StartValue) {
                    throw ('Не удалось восстановить тип и значение Start службы ' + $entry.Name + '.')
                }
            }
        } elseif ($serviceValueNames -contains 'Start') {
            Remove-ItemProperty -LiteralPath $serviceKey -Name Start -ErrorAction Stop
        }
    }
    if ($hasDelayedSnapshot) {
        $delayedExists = if ($null -ne $entry.PSObject.Properties['DelayedAutoStartExists']) { [bool]$entry.DelayedAutoStartExists } else { $true }
        if ($delayedExists) {
            if (-not ($serviceValueNames -contains 'DelayedAutoStart') -or
                $serviceRegistry.GetValueKind('DelayedAutoStart') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
                $serviceRegistry.GetValue('DelayedAutoStart') -isnot [int] -or
                $serviceRegistry.GetValue('DelayedAutoStart') -ne [int]$entry.DelayedAutoStart) {
                New-ItemProperty -LiteralPath $serviceKey -Name DelayedAutoStart -PropertyType DWord -Value ([int]$entry.DelayedAutoStart) -Force -ErrorAction Stop | Out-Null
                $serviceRegistry = Get-Item -LiteralPath $serviceKey -ErrorAction Stop
                if ($serviceRegistry.GetValueKind('DelayedAutoStart') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
                    $serviceRegistry.GetValue('DelayedAutoStart') -isnot [int] -or
                    $serviceRegistry.GetValue('DelayedAutoStart') -ne [int]$entry.DelayedAutoStart) {
                    throw ('Не удалось восстановить тип и значение DelayedAutoStart службы ' + $entry.Name + '.')
                }
            }
        } elseif ($serviceValueNames -contains 'DelayedAutoStart') {
            Remove-ItemProperty -LiteralPath $serviceKey -Name DelayedAutoStart -ErrorAction Stop
        }
    }
}
foreach ($entry in $savedServices) {
    $current = Get-CimInstance Win32_Service -Filter (""Name='"" + $entry.Name + ""'"") -ErrorAction Stop
    if ($entry.State -eq 'Running' -and $current.State -ne 'Running') {
        Start-Service -Name $entry.Name -ErrorAction Stop
    } elseif ($entry.State -eq 'Stopped' -and $current.State -ne 'Stopped') {
        Stop-Service -Name $entry.Name -ErrorAction Stop
    }
}
$deadline = (Get-Date).AddSeconds(45)
do {
    $allServicesRestored = $true
    foreach ($entry in $savedServices) {
        $current = Get-CimInstance Win32_Service -Filter (""Name='"" + $entry.Name + ""'"") -ErrorAction Stop
        if ([string]$current.State -ne [string]$entry.State -or [string]$current.StartMode -ne [string]$entry.StartMode) {
            $allServicesRestored = $false
            break
        }
        $serviceKey = 'HKLM:\SYSTEM\CurrentControlSet\Services\' + $entry.Name
        $serviceRegistry = Get-Item -LiteralPath $serviceKey -ErrorAction Stop
        $startPresent = $serviceRegistry.GetValueNames() -contains 'Start'
        $delayedPresent = $serviceRegistry.GetValueNames() -contains 'DelayedAutoStart'
        $actualStart = if ($startPresent) { $serviceRegistry.GetValue('Start') } else { $null }
        $actualDelayed = if ($delayedPresent) { $serviceRegistry.GetValue('DelayedAutoStart') } else { $null }
        $hasStartSnapshot = $null -ne $entry.PSObject.Properties['StartExists'] -or $null -ne $entry.StartValue
        $hasDelayedSnapshot = $null -ne $entry.PSObject.Properties['DelayedAutoStartExists'] -or $null -ne $entry.DelayedAutoStart
        if ($hasStartSnapshot) {
            $startExists = if ($null -ne $entry.PSObject.Properties['StartExists']) { [bool]$entry.StartExists } else { $true }
            if ($startExists -ne $startPresent -or ($startExists -and (
                $serviceRegistry.GetValueKind('Start') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
                $actualStart -isnot [int] -or $actualStart -ne [int]$entry.StartValue))) {
                throw ('Не восстановлены тип, наличие или значение Start службы ' + $entry.Name + '.')
            }
        }
        if ($hasDelayedSnapshot) {
            $delayedExists = if ($null -ne $entry.PSObject.Properties['DelayedAutoStartExists']) { [bool]$entry.DelayedAutoStartExists } else { $true }
            if ($delayedExists -ne $delayedPresent -or ($delayedExists -and (
                $serviceRegistry.GetValueKind('DelayedAutoStart') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
                $actualDelayed -isnot [int] -or $actualDelayed -ne [int]$entry.DelayedAutoStart))) {
                throw ('Не восстановлены тип, наличие или значение DelayedAutoStart службы ' + $entry.Name + '.')
            }
        }
    }
    if ($allServicesRestored) { break }
    Start-Sleep -Milliseconds 500
} while ((Get-Date) -lt $deadline)
if (-not $allServicesRestored) { throw 'Windows не подтвердила восстановление исходных состояний служб обновления.' }

if ($null -ne $document.Tasks) {
    foreach ($entry in @($document.Tasks)) {
        $currentTask = Get-ScheduledTask -TaskName $entry.TaskName -TaskPath $entry.TaskPath -ErrorAction Stop
        if ($entry.Enabled -and [string]$currentTask.State -eq 'Disabled') {
            Enable-ScheduledTask -TaskName $entry.TaskName -TaskPath $entry.TaskPath -ErrorAction Stop | Out-Null
        } elseif (-not $entry.Enabled -and [string]$currentTask.State -ne 'Disabled') {
            Disable-ScheduledTask -TaskName $entry.TaskName -TaskPath $entry.TaskPath -ErrorAction Stop | Out-Null
        }
    }
    foreach ($entry in @($document.Tasks)) {
        $currentTask = Get-ScheduledTask -TaskName $entry.TaskName -TaskPath $entry.TaskPath -ErrorAction Stop
        $isEnabled = [string]$currentTask.State -ne 'Disabled'
        if ($isEnabled -ne [bool]$entry.Enabled) {
            throw ('Windows не подтвердила восстановление задачи ' + $entry.TaskPath + $entry.TaskName + '.')
        }
    }
}
$hostsPath = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
$hostsFileExistsNow = Test-Path -LiteralPath $hostsPath -ErrorAction Stop
if ($null -ne $document.PSObject.Properties['HostsFileExisted'] -and
    [bool]$document.HostsFileExisted -and -not $hostsFileExistsNow) {
    throw 'Файл hosts отсутствует, хотя существовал до отключения Windows Update. Исходное содержимое нельзя восстановить автоматически; резервная копия сохранена.'
}
if ($hostsFileExistsNow) {
    $hostsBytes = [IO.File]::ReadAllBytes($hostsPath)
    $markerEncoding = [Text.Encoding]::ASCII
    if ($hostsBytes.Length -ge 4 -and $hostsBytes[0] -eq 0 -and $hostsBytes[1] -eq 0 -and $hostsBytes[2] -eq 254 -and $hostsBytes[3] -eq 255) {
        $markerEncoding = [Text.Encoding]::GetEncoding(12001)
    } elseif ($hostsBytes.Length -ge 4 -and $hostsBytes[0] -eq 255 -and $hostsBytes[1] -eq 254 -and $hostsBytes[2] -eq 0 -and $hostsBytes[3] -eq 0) {
        $markerEncoding = [Text.Encoding]::UTF32
    } elseif ($hostsBytes.Length -ge 2 -and $hostsBytes[0] -eq 254 -and $hostsBytes[1] -eq 255) {
        $markerEncoding = [Text.Encoding]::BigEndianUnicode
    } elseif ($hostsBytes.Length -ge 2 -and $hostsBytes[0] -eq 255 -and $hostsBytes[1] -eq 254) {
        $markerEncoding = [Text.Encoding]::Unicode
    }
    $startMarker = $markerEncoding.GetBytes('# BEGIN ASSISTANT WINDOWS UPDATE BLOCK')
    $endMarker = $markerEncoding.GetBytes('# END ASSISTANT WINDOWS UPDATE BLOCK')
    function Find-BytePattern {
        param([byte[]]$Bytes, [byte[]]$Pattern, [int]$Offset)
        for ($i = $Offset; $i -le $Bytes.Length - $Pattern.Length; $i++) {
            $matches = $true
            for ($j = 0; $j -lt $Pattern.Length; $j++) {
                if ($Bytes[$i + $j] -ne $Pattern[$j]) { $matches = $false; break }
            }
            if ($matches) { return $i }
        }
        return -1
    }
    $newlineBytes = $markerEncoding.GetBytes([Environment]::NewLine)
    $startIndex = Find-BytePattern -Bytes $hostsBytes -Pattern $startMarker -Offset 0
    if ($startIndex -ge 0) {
        $endIndex = Find-BytePattern -Bytes $hostsBytes -Pattern $endMarker -Offset ($startIndex + $startMarker.Length)
        if ($endIndex -lt 0) { throw 'Блок Assistant в hosts повреждён: отсутствует завершающий маркер.' }
        $removeEnd = $endIndex + $endMarker.Length
        $removeStart = $startIndex
        $hasHostsFormattingSnapshot = $null -ne $document.PSObject.Properties['HostsHadContent'] -and
            $null -ne $document.PSObject.Properties['HostsHadTrailingNewline']
        if ($hasHostsFormattingSnapshot -and [bool]$document.HostsHadContent -and -not [bool]$document.HostsHadTrailingNewline -and
            $removeStart -ge $newlineBytes.Length) {
            $previousNewline = $removeStart - $newlineBytes.Length
            if ((Find-BytePattern -Bytes $hostsBytes -Pattern $newlineBytes -Offset $previousNewline) -eq $previousNewline) {
                $removeStart -= $newlineBytes.Length
            }
        }
        if ($removeEnd + $newlineBytes.Length -le $hostsBytes.Length -and
            (Find-BytePattern -Bytes $hostsBytes -Pattern $newlineBytes -Offset $removeEnd) -eq $removeEnd) {
            $removeEnd += $newlineBytes.Length
        }
        $suffixLength = $hostsBytes.Length - $removeEnd
        $cleanBytes = New-Object byte[] ($hostsBytes.Length - ($removeEnd - $removeStart))
        [Array]::Copy($hostsBytes, 0, $cleanBytes, 0, $removeStart)
        [Array]::Copy($hostsBytes, $removeEnd, $cleanBytes, $removeStart, $suffixLength)
        [IO.File]::WriteAllBytes($hostsPath, $cleanBytes)
    }
    $verifyBytes = [IO.File]::ReadAllBytes($hostsPath)
    if ((Find-BytePattern -Bytes $verifyBytes -Pattern $startMarker -Offset 0) -ge 0) {
        throw 'Не удалось удалить собственный блок Assistant из hosts.'
    }
}
foreach ($item in $document.Registry) {
    $key = if (Test-Path -LiteralPath $item.Path -ErrorAction Stop) {
        Get-ItemProperty -LiteralPath $item.Path -ErrorAction Stop
    } else {
        $null
    }
    $property = if ($null -eq $key) { $null } else { $key.PSObject.Properties[$item.Name] }
    if ($item.Exists) {
        $expectedKind = if ($null -ne $item.PSObject.Properties['Kind']) { [string]$item.Kind } else { 'DWord' }
        $actualKey = Get-Item -LiteralPath $item.Path -ErrorAction Stop
        if ($null -eq $property -or $actualKey.GetValueKind($item.Name).ToString() -ne $expectedKind -or
            $actualKey.GetValue($item.Name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames) -ne $item.Value) {
            throw ('Не восстановлена политика ' + $item.Name)
        }
    }
    if (-not $item.Exists -and $null -ne $property) { throw ('Политика ' + $item.Name + ' должна отсутствовать после восстановления.') }
}
if ($null -ne $document.RegistryKeys) {
    foreach ($entry in @($document.RegistryKeys | Where-Object { -not $_.Exists } | Sort-Object { $_.Path.Length } -Descending)) {
        if (Test-Path -LiteralPath $entry.Path -ErrorAction Stop) {
            $key = Get-Item -LiteralPath $entry.Path -ErrorAction Stop
            if ($key.ValueCount -eq 0 -and $key.SubKeyCount -eq 0) {
                Remove-Item -LiteralPath $entry.Path -Force -ErrorAction Stop
            }
        }
    }
    foreach ($entry in @($document.RegistryKeys)) {
        $existsNow = Test-Path -LiteralPath $entry.Path -ErrorAction Stop
        if ([bool]$entry.Exists -ne $existsNow) {
            throw ('Не восстановлено исходное наличие раздела реестра ' + $entry.Path)
        }
    }
}
Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
";
        await RunElevatedPowerShellAsync(script);
        if (FileExistsStrict(WindowsUpdateDisableBackupPath))
            throw new InvalidOperationException("Резервная копия Windows Update не удалена после восстановления.");
    }



    public async Task<DirectorySizeSnapshot> GetWindowsUpdateCacheSizeAsync()
    {
        const string script = @"
$paths = @(
    (Join-Path $env:windir 'SoftwareDistribution\Download'),
    (Join-Path $env:windir 'ServiceProfiles\NetworkService\AppData\Local\Microsoft\Windows\DeliveryOptimization\Cache')
)
[long]$total = 0
[int]$skipped = 0
foreach ($root in $paths) {
    try {
        $rootAttributes = [System.IO.File]::GetAttributes($root)
        if (($rootAttributes -band [System.IO.FileAttributes]::Directory) -eq 0) { continue }
        if (($rootAttributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
            $skipped++
            continue
        }
    } catch [System.IO.FileNotFoundException] { continue }
      catch [System.IO.DirectoryNotFoundException] { continue }
      catch [System.UnauthorizedAccessException] { $skipped++; continue }
      catch [System.IO.IOException] { $skipped++; continue }

    $pending = New-Object 'System.Collections.Generic.Stack[string]'
    $pending.Push($root)
    while ($pending.Count -gt 0) {
        $directory = $pending.Pop()
        try {
            foreach ($file in [System.IO.Directory]::EnumerateFiles($directory)) {
                try {
                    $attributes = [System.IO.File]::GetAttributes($file)
                    if (($attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) { $skipped++; continue }
                    $length = ([System.IO.FileInfo]::new($file)).Length
                    $total = [long]($total + $length)
                }
                catch [System.IO.FileNotFoundException] { }
                catch [System.IO.DirectoryNotFoundException] { }
                catch [System.UnauthorizedAccessException] { $skipped++ }
                catch [System.IO.IOException] { $skipped++ }
            }
        }
        catch [System.IO.DirectoryNotFoundException] { }
        catch [System.UnauthorizedAccessException] { $skipped++ }
        catch [System.IO.IOException] { $skipped++ }

        try {
            foreach ($child in [System.IO.Directory]::EnumerateDirectories($directory)) {
                try {
                    $attributes = [System.IO.File]::GetAttributes($child)
                    if (($attributes -band [System.IO.FileAttributes]::ReparsePoint) -eq 0) {
                        $pending.Push($child)
                    } else {
                        $skipped++
                    }
                }
                catch [System.IO.FileNotFoundException] { }
                catch [System.IO.DirectoryNotFoundException] { }
                catch [System.UnauthorizedAccessException] { $skipped++ }
                catch [System.IO.IOException] { $skipped++ }
            }
        }
        catch [System.IO.DirectoryNotFoundException] { }
        catch [System.UnauthorizedAccessException] { $skipped++ }
        catch [System.IO.IOException] { $skipped++ }
    }
}
Write-Output ($total.ToString([Globalization.CultureInfo]::InvariantCulture) + '|' +
    $skipped.ToString([Globalization.CultureInfo]::InvariantCulture))
";
        var output = (await RunElevatedPowerShellWithOutputAsync(script)).Trim();
        var values = output.Split('|');
        if (values.Length != 2 ||
            !long.TryParse(values[0], System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var totalBytes) || totalBytes < 0 ||
            !int.TryParse(values[1], System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var skippedEntries) || skippedEntries < 0)
            throw new InvalidOperationException("Windows вернула некорректный размер кэша обновлений.");
        return new DirectorySizeSnapshot(totalBytes, skippedEntries);
    }

    public Task ClearWindowsUpdateCacheAsync() => RunElevatedPowerShellAsync(@"
$serviceStates = @()
$operationError = $null
$restoreErrors = @()
try {
    foreach ($name in @('wuauserv', 'DoSvc')) {
        $service = Get-CimInstance Win32_Service -Filter (""Name='"" + $name + ""'"") -ErrorAction Stop
        if ($null -eq $service) {
            if ($name -eq 'wuauserv') { throw 'Служба Windows Update не найдена.' }
            continue
        }
        if ($service.State -notin @('Running', 'Stopped')) {
            throw ('Очистка кэша отменена: служба ' + $name + ' находится в переходном или неподдерживаемом состоянии: ' + $service.State)
        }
        if ($service.State -eq 'Running' -and $service.StartMode -eq 'Disabled') {
            throw ('Очистка кэша отменена: служба ' + $name + ' работает при отключённом типе запуска. Assistant не сможет гарантировать восстановление её работы после остановки.')
        }
        $serviceStates += [pscustomobject]@{
            Name = $name
            WasRunning = ($service.State -eq 'Running')
            StartMode = [string]$service.StartMode
        }
    }

    foreach ($state in $serviceStates) {
        if (-not $state.WasRunning) { continue }
        Stop-Service -Name $state.Name -Force -ErrorAction Stop
        $deadline = (Get-Date).AddSeconds(30)
        do {
            $current = Get-CimInstance Win32_Service -Filter (""Name='"" + $state.Name + ""'"") -ErrorAction Stop
            if ($current.State -eq 'Stopped') { break }
            if ($current.State -notin @('Stop Pending', 'Running')) {
                throw ('Неожиданное состояние службы ' + $state.Name + ' при остановке: ' + $current.State)
            }
            Start-Sleep -Milliseconds 500
        } while ((Get-Date) -lt $deadline)
        if ($current.State -ne 'Stopped') {
            throw ('Не удалось остановить службу ' + $state.Name + '. Состояние: ' + $current.State)
        }
    }

    function Remove-CacheEntry {
        param([Parameter(Mandatory = $true)][string]$Path)
        $entry = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
        if (($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            Remove-Item -LiteralPath $Path -Force -ErrorAction Stop
            return
        }
        if ($entry.PSIsContainer) {
            foreach ($child in @(Get-ChildItem -LiteralPath $Path -Force -ErrorAction Stop)) {
                Remove-CacheEntry -Path $child.FullName
            }
        }
        Remove-Item -LiteralPath $Path -Force -ErrorAction Stop
    }
    $cachePaths = @(
        (Join-Path $env:windir 'SoftwareDistribution\Download'),
        (Join-Path $env:windir 'ServiceProfiles\NetworkService\AppData\Local\Microsoft\Windows\DeliveryOptimization\Cache')
    )
    foreach ($cachePath in $cachePaths) {
        $cacheRoot = $null
        try {
            $cacheRoot = Get-Item -LiteralPath $cachePath -Force -ErrorAction Stop
        }
        catch [System.Management.Automation.ItemNotFoundException] {
            continue
        }
        catch [System.IO.FileNotFoundException] {
            continue
        }
        catch [System.IO.DirectoryNotFoundException] {
            continue
        }

        if (-not $cacheRoot.PSIsContainer) {
            throw ('Очистка отменена: путь кэша не является каталогом: ' + $cachePath)
        }
        if (($cacheRoot.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw ('Очистка отменена: каталог кэша является точкой повторной обработки: ' + $cachePath)
        }
        foreach ($child in @(Get-ChildItem -LiteralPath $cachePath -Force -ErrorAction Stop)) {
            Remove-CacheEntry -Path $child.FullName
        }
        $remaining = @(Get-ChildItem -LiteralPath $cachePath -Force -ErrorAction Stop)
        if ($remaining.Count -gt 0) {
            throw ('После очистки в кэше ' + $cachePath + ' осталось объектов: ' + $remaining.Count)
        }
    }
}
catch {
    $operationError = $_
}
finally {
    foreach ($state in $serviceStates) {
        if (-not $state.WasRunning) { continue }
        try {
            $current = Get-CimInstance Win32_Service -Filter (""Name='"" + $state.Name + ""'"") -ErrorAction Stop
            if ($current.StartMode -eq 'Disabled') {
                throw ('Служба ' + $state.Name + ' переведена в Disabled извне; Assistant не будет принудительно менять этот режим.')
            }
            if ($current.State -ne 'Running') {
                Start-Service -Name $state.Name -ErrorAction Stop
            }
            $deadline = (Get-Date).AddSeconds(30)
            do {
                $restored = Get-CimInstance Win32_Service -Filter (""Name='"" + $state.Name + ""'"") -ErrorAction Stop
                if ($restored.State -eq 'Running') { break }
                if ($restored.State -notin @('Start Pending', 'Stopped')) {
                    throw ('Неожиданное состояние службы ' + $state.Name + ' при восстановлении: ' + $restored.State)
                }
                Start-Sleep -Milliseconds 500
            } while ((Get-Date) -lt $deadline)
            if ($restored.State -ne 'Running') {
                throw ('Не удалось восстановить работу службы ' + $state.Name + '. Состояние: ' + $restored.State)
            }
        }
        catch {
            $restoreErrors += ($state.Name + ': ' + $_.Exception.Message)
        }
    }
}
if ($null -ne $operationError -and $restoreErrors.Count -gt 0) {
    throw ('Очистка кэша не выполнена: ' + $operationError.Exception.Message +
        '. Кроме того, не удалось восстановить службы: ' + ($restoreErrors -join '; '))
}
if ($restoreErrors.Count -gt 0) {
    throw ('Не удалось восстановить службы после очистки кэша: ' + ($restoreErrors -join '; '))
}
if ($null -ne $operationError) {
    throw ('Очистка кэша не выполнена: ' + $operationError.Exception.Message)
}
");

    public Task SetDriverUpdatesDisabledAsync(bool disabled) => RunElevatedPowerShellAsync(@"
$path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate'
$name = 'ExcludeWUDriversInQualityUpdate'
$keyExisted = Test-Path -LiteralPath $path -ErrorAction Stop
$key = if ($keyExisted) { Get-Item -LiteralPath $path -ErrorAction Stop } else { $null }
$hadValue = $null -ne $key -and $key.GetValueNames() -contains $name
$previousValue = if ($hadValue) { $key.GetValue($name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames) } else { $null }
$previousKind = if ($hadValue) { $key.GetValueKind($name) } else { [Microsoft.Win32.RegistryValueKind]::DWord }
try {
    New-Item -Path $path -Force -ErrorAction Stop | Out-Null
    $requestedValue = if (" + (disabled ? "$true" : "$false") + @") { 1 } else { 0 }
    New-ItemProperty -LiteralPath $path -Name $name -PropertyType DWord -Value $requestedValue -Force -ErrorAction Stop | Out-Null
    $verify = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($verify.GetValueKind($name) -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
        $verify.GetValue($name) -isnot [int] -or $verify.GetValue($name) -ne $requestedValue) {
        throw 'Windows не подтвердила политику обновления драйверов.'
    }
}
catch {
    $applyError = $_.Exception.Message
    try {
        $restoreKey = if (Test-Path -LiteralPath $path -ErrorAction Stop) { Get-Item -LiteralPath $path -ErrorAction Stop } else { $null }
        if ($hadValue) {
            if ($null -eq $restoreKey) { New-Item -Path $path -Force -ErrorAction Stop | Out-Null; $restoreKey = Get-Item -LiteralPath $path -ErrorAction Stop }
            $restoreKey.SetValue($name, $previousValue, $previousKind)
        } elseif ($null -ne $restoreKey -and $restoreKey.GetValueNames() -contains $name) {
            $restoreKey.DeleteValue($name, $false)
        }
        $verifyRestore = if (Test-Path -LiteralPath $path -ErrorAction Stop) { Get-Item -LiteralPath $path -ErrorAction Stop } else { $null }
        $existsAfter = $null -ne $verifyRestore -and $verifyRestore.GetValueNames() -contains $name
        if ($existsAfter -ne [bool]$hadValue) { throw 'Исходное наличие политики обновления драйверов не восстановлено.' }
        if ($hadValue -and ($verifyRestore.GetValueKind($name) -ne $previousKind -or
            $verifyRestore.GetValue($name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames) -ne $previousValue)) {
            throw 'Исходное значение политики обновления драйверов не восстановлено.'
        }
        if (-not $keyExisted -and $null -ne $verifyRestore -and $verifyRestore.ValueCount -eq 0 -and $verifyRestore.SubKeyCount -eq 0) {
            Remove-Item -LiteralPath $path -Force -ErrorAction Stop
        }
    }
    catch {
        throw ($applyError + ' Откат политики обновления драйверов не подтверждён: ' + $_.Exception.Message)
    }
    throw ('Политика обновления драйверов не изменена; исходное значение восстановлено. Причина: ' + $applyError)
}");

    public Task SetReservedStorageDisabledAsync(bool disabled) => RunElevatedPowerShellAsync(@"
$requestedState = '" + (disabled ? "Disabled" : "Enabled") + @"'
$before = Get-WindowsReservedStorageState -ErrorAction Stop
if ($null -eq $before -or [string]$before.ReservedStorageState -notin @('Enabled', 'Disabled')) {
    throw 'Не удалось надёжно определить исходное состояние Reserved Storage.'
}
$previousState = [string]$before.ReservedStorageState
try {
    Set-WindowsReservedStorageState -State $requestedState -Online -ErrorAction Stop | Out-Null
    $actualState = [string](Get-WindowsReservedStorageState -ErrorAction Stop).ReservedStorageState
    if ($actualState -ne $requestedState) {
        throw ('Windows не подтвердила состояние Reserved Storage. Запрошено: ' + $requestedState + '; фактически: ' + $actualState)
    }
}
catch {
    $applyError = $_.Exception.Message
    try {
        $current = Get-WindowsReservedStorageState -ErrorAction Stop
        if ([string]$current.ReservedStorageState -ne $previousState) {
            Set-WindowsReservedStorageState -State $previousState -Online -ErrorAction Stop | Out-Null
        }
        $verifyRestore = [string](Get-WindowsReservedStorageState -ErrorAction Stop).ReservedStorageState
        if ($verifyRestore -ne $previousState) {
            throw ('Исходное состояние Reserved Storage не восстановлено: ' + $verifyRestore)
        }
    }
    catch {
        throw ($applyError + ' Откат Reserved Storage не подтверждён: ' + $_.Exception.Message)
    }
    throw ('Reserved Storage не изменено; исходное состояние восстановлено. Причина: ' + $applyError)
}
");

    public Task SetTargetReleaseVersionAsync(string version)
    {
        string[] supportedVersions =
        [
            "1607", "1709", "1809", "1909", "2004",
            "20H2", "21H2", "22H2", "23H2", "24H2", "25H2", "26H2"
        ];
        if (!supportedVersions.Contains(version, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("Выберите поддерживаемую версию Windows.", nameof(version));

        var backupPath = TargetReleaseVersionBackupPath.Replace("'", "''");
        var script = "$requestedVersion = '" + version + @"'
$backupPath = '" + backupPath + @"'
$path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate'
$osPath = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
$os = Get-ItemProperty -LiteralPath $osPath -Name CurrentBuildNumber -ErrorAction Stop
$build = 0
if (-not [int]::TryParse([string]$os.CurrentBuildNumber, [ref]$build)) {
    throw 'Не удалось определить номер сборки Windows для выбора ProductVersion.'
}
$productVersion = if ($build -ge 22000) { 'Windows 11' } else { 'Windows 10' }
$keyExisted = Test-Path -LiteralPath $path -ErrorAction Stop
$key = if ($keyExisted) { Get-Item -LiteralPath $path -ErrorAction Stop } else { $null }
$names = @('ProductVersion', 'TargetReleaseVersion', 'TargetReleaseVersionInfo')
$saved = foreach ($name in $names) {
    $exists = $null -ne $key -and $key.GetValueNames() -contains $name
    $kind = if ($exists) { $key.GetValueKind($name).ToString() } else { $null }
    if ($exists -and $kind -notin @('String', 'ExpandString', 'DWord', 'QWord')) {
        throw ('Исходный тип параметра ' + $name + ' не поддерживается безопасным резервированием: ' + $kind)
    }
    [pscustomobject]@{
        Name = $name
        Exists = $exists
        Kind = $kind
        Value = if ($exists) { $key.GetValue($name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames) } else { $null }
    }
}

$backupCreated = $false
if (Test-Path -LiteralPath $backupPath -ErrorAction Stop) {
    $existingBackup = Get-Content -LiteralPath $backupPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
    $existingNames = @($existingBackup.Values | ForEach-Object { [string]$_.Name } | Sort-Object)
    if ($existingBackup.KeyExisted -isnot [bool] -or
        @($existingBackup.Values).Count -ne 3 -or
        ($existingNames -join '|') -ne 'ProductVersion|TargetReleaseVersion|TargetReleaseVersionInfo') {
        throw 'Резервная копия целевого выпуска повреждена или имеет неизвестную структуру. Изменение заблокировано.'
    }
    foreach ($item in @($existingBackup.Values)) {
        if ($item.Exists -isnot [bool] -or
            ($item.Exists -and [string]$item.Kind -notin @('String', 'ExpandString', 'DWord', 'QWord'))) {
            throw ('Резервная копия параметра ' + $item.Name + ' имеет неизвестный формат. Изменение заблокировано.')
        }
    }
    if (-not $existingBackup.KeyExisted -and @($existingBackup.Values | Where-Object { $_.Exists }).Count -gt 0) {
        throw 'Резервная копия целевого выпуска противоречива: значения указаны для отсутствовавшего раздела.'
    }
} else {
    $backupDirectory = Split-Path -Parent $backupPath
    New-Item -ItemType Directory -Path $backupDirectory -Force -ErrorAction Stop | Out-Null
    $backupDocument = [pscustomobject]@{ KeyExisted = [bool]$keyExisted; Values = @($saved) }
    $temporaryBackupPath = $backupPath + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
    try {
        $backupJson = $backupDocument | ConvertTo-Json -Depth 8 -ErrorAction Stop
        [IO.File]::WriteAllText($temporaryBackupPath, $backupJson, [Text.UTF8Encoding]::new($false))
        Move-Item -LiteralPath $temporaryBackupPath -Destination $backupPath -ErrorAction Stop
        $backupCreated = $true
    }
    finally {
        if (Test-Path -LiteralPath $temporaryBackupPath) {
            Remove-Item -LiteralPath $temporaryBackupPath -Force -ErrorAction SilentlyContinue
        }
    }
}

try {
    New-Item -Path $path -Force -ErrorAction Stop | Out-Null
    New-ItemProperty -LiteralPath $path -Name ProductVersion -PropertyType String -Value $productVersion -Force -ErrorAction Stop | Out-Null
    New-ItemProperty -LiteralPath $path -Name TargetReleaseVersion -PropertyType DWord -Value 1 -Force -ErrorAction Stop | Out-Null
    New-ItemProperty -LiteralPath $path -Name TargetReleaseVersionInfo -PropertyType String -Value $requestedVersion -Force -ErrorAction Stop | Out-Null
    $verify = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($verify.GetValueKind('ProductVersion') -ne [Microsoft.Win32.RegistryValueKind]::String -or
        $verify.GetValue('ProductVersion') -isnot [string] -or
        $verify.GetValue('ProductVersion') -ne $productVersion -or
        $verify.GetValueKind('TargetReleaseVersion') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
        $verify.GetValue('TargetReleaseVersion') -isnot [int] -or
        $verify.GetValue('TargetReleaseVersion') -ne 1 -or
        $verify.GetValueKind('TargetReleaseVersionInfo') -ne [Microsoft.Win32.RegistryValueKind]::String -or
        $verify.GetValue('TargetReleaseVersionInfo') -isnot [string] -or
        $verify.GetValue('TargetReleaseVersionInfo') -ne $requestedVersion) {
        throw 'Windows не подтвердила типы и значения политики целевого выпуска.'
    }
}
catch {
    $applyError = $_.Exception.Message
    try {
        $restore = if (Test-Path -LiteralPath $path -ErrorAction Stop) { Get-Item -LiteralPath $path -ErrorAction Stop } else { $null }
        if ($null -eq $restore -and $keyExisted) {
            New-Item -Path $path -Force -ErrorAction Stop | Out-Null
            $restore = Get-Item -LiteralPath $path -ErrorAction Stop
        }
        foreach ($item in $saved) {
            if ($item.Exists) {
                $kind = [Enum]::Parse([Microsoft.Win32.RegistryValueKind], [string]$item.Kind)
                $typedValue = switch ([string]$item.Kind) {
                    'DWord' { [int]$item.Value }
                    'QWord' { [long]$item.Value }
                    default { [string]$item.Value }
                }
                $restore.SetValue($item.Name, $typedValue, $kind)
            } elseif ($null -ne $restore -and $restore.GetValueNames() -contains $item.Name) {
                $restore.DeleteValue($item.Name, $false)
            }
        }
        $verifyRestore = if (Test-Path -LiteralPath $path -ErrorAction Stop) { Get-Item -LiteralPath $path -ErrorAction Stop } else { $null }
        foreach ($item in $saved) {
            $existsNow = $null -ne $verifyRestore -and $verifyRestore.GetValueNames() -contains $item.Name
            if ($existsNow -ne [bool]$item.Exists) { throw ('Не удалось откатить значение ' + $item.Name) }
            if ($item.Exists -and ($verifyRestore.GetValueKind($item.Name).ToString() -ne $item.Kind -or
                $verifyRestore.GetValue($item.Name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames) -ne $item.Value)) {
                throw ('Откат значения ' + $item.Name + ' не подтверждён.')
            }
        }
        if (-not $keyExisted -and $null -ne $verifyRestore -and $verifyRestore.ValueCount -eq 0 -and $verifyRestore.SubKeyCount -eq 0) {
            Remove-Item -LiteralPath $path -Force -ErrorAction Stop
        }
        if ($backupCreated) {
            Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
        }
    }
    catch {
        throw ($applyError + ' Откат политики целевого выпуска не завершился: ' + $_.Exception.Message + '. Резервная копия сохранена: ' + $backupPath)
    }
    throw ('Политика целевого выпуска не применена; исходные значения восстановлены. Причина: ' + $applyError)
}";
        return RunElevatedPowerShellAsync(script);
    }

    public Task ClearTargetReleaseVersionAsync()
    {
        var backupPath = TargetReleaseVersionBackupPath.Replace("'", "''");
        var script = "$backupPath = '" + backupPath + @"'
$path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate'
$names = @('ProductVersion', 'TargetReleaseVersion', 'TargetReleaseVersionInfo')
$keyExisted = Test-Path -LiteralPath $path -ErrorAction Stop
$key = if ($keyExisted) { Get-Item -LiteralPath $path -ErrorAction Stop } else { $null }
$current = foreach ($name in $names) {
    $exists = $null -ne $key -and $key.GetValueNames() -contains $name
    $kind = if ($exists) { $key.GetValueKind($name).ToString() } else { $null }
    if ($exists -and $kind -notin @('String', 'ExpandString', 'DWord', 'QWord')) {
        throw ('Текущий тип параметра ' + $name + ' не поддерживается безопасным откатом: ' + $kind)
    }
    [pscustomobject]@{
        Name = $name
        Exists = $exists
        Kind = $kind
        Value = if ($exists) { $key.GetValue($name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames) } else { $null }
    }
}
$hasBackup = Test-Path -LiteralPath $backupPath -ErrorAction Stop
$originalKeyExisted = $false
$originalValues = @()
if ($hasBackup) {
    $backup = Get-Content -LiteralPath $backupPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
    $backupNames = @($backup.Values | ForEach-Object { [string]$_.Name } | Sort-Object)
    if ($backup.KeyExisted -isnot [bool] -or @($backup.Values).Count -ne 3 -or
        ($backupNames -join '|') -ne 'ProductVersion|TargetReleaseVersion|TargetReleaseVersionInfo') {
        throw 'Резервная копия целевого выпуска повреждена или имеет неизвестную структуру. Реестр не изменён.'
    }
    foreach ($item in @($backup.Values)) {
        if ($item.Exists -isnot [bool] -or
            ($item.Exists -and [string]$item.Kind -notin @('String', 'ExpandString', 'DWord', 'QWord'))) {
            throw ('Резервная копия параметра ' + $item.Name + ' имеет неизвестный формат. Реестр не изменён.')
        }
    }
    if (-not $backup.KeyExisted -and @($backup.Values | Where-Object { $_.Exists }).Count -gt 0) {
        throw 'Резервная копия целевого выпуска противоречива: значения указаны для отсутствовавшего раздела.'
    }
    $originalKeyExisted = [bool]$backup.KeyExisted
    $originalValues = @($backup.Values)
}

function Restore-TargetReleaseSnapshot {
    param([bool]$KeyExisted, [object[]]$Values)
    $restoreKey = if (Test-Path -LiteralPath $path -ErrorAction Stop) {
        Get-Item -LiteralPath $path -ErrorAction Stop
    } else { $null }
    if ($KeyExisted -and $null -eq $restoreKey) {
        New-Item -Path $path -Force -ErrorAction Stop | Out-Null
        $restoreKey = Get-Item -LiteralPath $path -ErrorAction Stop
    }
    foreach ($item in $Values) {
        if ($item.Exists) {
            if ([string]$item.Kind -notin @('String', 'ExpandString', 'DWord', 'QWord')) {
                throw ('Неподдерживаемый тип резервной копии параметра ' + $item.Name + ': ' + $item.Kind)
            }
            $kind = [Enum]::Parse([Microsoft.Win32.RegistryValueKind], [string]$item.Kind)
            $typedValue = switch ([string]$item.Kind) {
                'DWord' { [int]$item.Value }
                'QWord' { [long]$item.Value }
                default { [string]$item.Value }
            }
            $restoreKey.SetValue([string]$item.Name, $typedValue, $kind)
        } elseif ($null -ne $restoreKey -and $restoreKey.GetValueNames() -contains [string]$item.Name) {
            $restoreKey.DeleteValue([string]$item.Name, $false)
        }
    }
    if (-not $KeyExisted -and $null -ne $restoreKey -and $restoreKey.ValueCount -eq 0 -and $restoreKey.SubKeyCount -eq 0) {
        Remove-Item -LiteralPath $path -Force -ErrorAction Stop
        $restoreKey = $null
    }
    $verifyKey = if (Test-Path -LiteralPath $path -ErrorAction Stop) {
        Get-Item -LiteralPath $path -ErrorAction Stop
    } else { $null }
    if ($KeyExisted -and $null -eq $verifyKey) {
        throw 'Исходный раздел политики целевого выпуска не восстановлен.'
    }
    foreach ($item in $Values) {
        $existsNow = $null -ne $verifyKey -and $verifyKey.GetValueNames() -contains [string]$item.Name
        if ($existsNow -ne [bool]$item.Exists) {
            throw ('Исходное наличие параметра ' + $item.Name + ' не восстановлено.')
        }
        if ($item.Exists -and ($verifyKey.GetValueKind([string]$item.Name).ToString() -ne [string]$item.Kind -or
            $verifyKey.GetValue([string]$item.Name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames) -ne $item.Value)) {
            throw ('Исходное значение параметра ' + $item.Name + ' не восстановлено.')
        }
    }
}

try {
    if ($hasBackup) {
        Restore-TargetReleaseSnapshot -KeyExisted $originalKeyExisted -Values $originalValues
    } elseif ($null -ne $key) {
        foreach ($name in $names) {
            if ($key.GetValueNames() -contains $name) {
                Remove-ItemProperty -LiteralPath $path -Name $name -ErrorAction Stop
            }
        }
        $verify = Get-Item -LiteralPath $path -ErrorAction Stop
        $remaining = @($verify.GetValueNames() | Where-Object { $_ -in $names })
        if ($remaining.Count -gt 0) {
            throw ('Не удалось снять политику целевого выпуска: ' + ($remaining -join ', '))
        }
    }
    if ($hasBackup) {
        Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
    }
}
catch {
    $applyError = $_.Exception.Message
    try {
        Restore-TargetReleaseSnapshot -KeyExisted ([bool]$keyExisted) -Values @($current)
    }
    catch {
        throw ($applyError + ' Откат политики целевого выпуска не подтверждён: ' + $_.Exception.Message + '. Резервная копия сохранена: ' + $backupPath)
    }
    throw ('Политика целевого выпуска не снята; текущее состояние восстановлено. Причина: ' + $applyError)
}
";
        return RunElevatedPowerShellAsync(script);
    }

    public async Task<IReadOnlyList<UwpAppEntry>> GetUwpAppsAsync()
    {
        const string script = @"
$startApps = @(Get-StartApps -ErrorAction SilentlyContinue)
$packages = @(Get-AppxPackage -ErrorAction Stop | Sort-Object Name -Unique)
$packages | ForEach-Object {
    $package = $_
    $displayName = [string]$package.Name
    $familyName = [string]$package.PackageFamilyName
    if (-not [string]::IsNullOrWhiteSpace($familyName)) {
        foreach ($startApp in $startApps) {
            $appId = [string]$startApp.AppID
            if ($appId.StartsWith($familyName + '!', [System.StringComparison]::OrdinalIgnoreCase) -and
                -not [string]::IsNullOrWhiteSpace([string]$startApp.Name)) {
                $displayName = [string]$startApp.Name
                break
            }
        }
    }
    [pscustomobject]@{
        Name = [string]$package.Name
        PackageFullName = [string]$package.PackageFullName
        DisplayName = $displayName
    }
} | ConvertTo-Json -Compress
";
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
            var displayName = item.TryGetProperty("DisplayName", out var displayNameElement)
                ? displayNameElement.GetString()
                : null;
            if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(fullName))
                entries.Add(new UwpAppEntry(name, fullName, FriendlyName: displayName));
        }

        return entries.OrderBy(item => item.DisplayName, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public Task<bool> IsHyperVFeatureAvailableAsync()
    {
        using var searcher = new ManagementObjectSearcher(
            "SELECT Name FROM Win32_OptionalFeature WHERE Name='Microsoft-Hyper-V-All'");
        using var features = searcher.Get();
        foreach (ManagementObject feature in features)
        {
            using (feature)
                return Task.FromResult(true);
        }

        return Task.FromResult(false);
    }

    public async Task SetHyperVAsync(bool enabled)
    {
        if (!await IsHyperVFeatureAvailableAsync())
            throw new NotSupportedException("Компонент Hyper-V недоступен в этой редакции Windows.");

        var guardScript = enabled ? string.Empty : @"
$deviceGuard = Get-CimInstance -Namespace 'root\Microsoft\Windows\DeviceGuard' -ClassName Win32_DeviceGuard -ErrorAction Stop
if ($null -eq $deviceGuard) { throw 'Не удалось определить состояние VBS перед отключением компонента Hyper-V.' }
$localGuardPath = 'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard'
$policyGuardPath = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\DeviceGuard'
$localGuard = if (Test-Path -LiteralPath $localGuardPath -ErrorAction Stop) { Get-Item -LiteralPath $localGuardPath -ErrorAction Stop } else { $null }
$policyGuard = if (Test-Path -LiteralPath $policyGuardPath -ErrorAction Stop) { Get-Item -LiteralPath $policyGuardPath -ErrorAction Stop } else { $null }
$vbsConfigured = ($null -ne $localGuard -and $localGuard.GetValueNames() -contains 'EnableVirtualizationBasedSecurity' -and $localGuard.GetValue('EnableVirtualizationBasedSecurity') -eq 1) -or
    ($null -ne $policyGuard -and $policyGuard.GetValueNames() -contains 'EnableVirtualizationBasedSecurity' -and $policyGuard.GetValue('EnableVirtualizationBasedSecurity') -eq 1)
$lsaPath = 'HKLM:\SYSTEM\CurrentControlSet\Control\Lsa'
$lsaKey = if (Test-Path -LiteralPath $lsaPath -ErrorAction Stop) { Get-Item -LiteralPath $lsaPath -ErrorAction Stop } else { $null }
$lsaValue = if ($null -ne $lsaKey -and $lsaKey.GetValueNames() -contains 'LsaCfgFlags') { $lsaKey.GetValue('LsaCfgFlags') } else { 0 }
$credentialGuardConfigured = $lsaValue -in @(1, 2) -or ($null -ne $policyGuard -and $policyGuard.GetValueNames() -contains 'LsaCfgFlags' -and $policyGuard.GetValue('LsaCfgFlags') -in @(1, 2))
$hvciPath = 'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity'
$hvciKey = if (Test-Path -LiteralPath $hvciPath -ErrorAction Stop) { Get-Item -LiteralPath $hvciPath -ErrorAction Stop } else { $null }
$hvciConfigured = $null -ne $hvciKey -and $hvciKey.GetValueNames() -contains 'Enabled' -and $hvciKey.GetValue('Enabled') -in @(1, 2)
$hvciPolicyConfigured = $null -ne $policyGuard -and $policyGuard.GetValueNames() -contains 'HypervisorEnforcedCodeIntegrity' -and $policyGuard.GetValue('HypervisorEnforcedCodeIntegrity') -in @(1, 2)
if ($vbsConfigured -or $hvciConfigured -or $hvciPolicyConfigured -or [int]$deviceGuard.VirtualizationBasedSecurityStatus -gt 0 -or $credentialGuardConfigured) {
    throw 'Нельзя отключить компонент Hyper-V, пока VBS, целостность памяти или Credential Guard настроены/активны. Сначала отключите защиту штатным способом и восстановите её резервную копию.'
}
";
        await RunElevatedPowerShellAsync(guardScript + @"
$featureName = 'Microsoft-Hyper-V-All'
if (" + (enabled ? "$true" : "$false") + @") {
    $result = Enable-WindowsOptionalFeature -Online -FeatureName $featureName -All -NoRestart -ErrorAction Stop
    $state = [string](Get-WindowsOptionalFeature -Online -FeatureName $featureName -ErrorAction Stop).State
    if ($result.RestartNeeded -eq $true -or $state -eq 'EnablePending') { exit 3010 }
    if ($state -ne 'Enabled') { throw ('Hyper-V не включён. Состояние: ' + $state) }
} else {
    $result = Disable-WindowsOptionalFeature -Online -FeatureName $featureName -NoRestart -ErrorAction Stop
    $state = [string](Get-WindowsOptionalFeature -Online -FeatureName $featureName -ErrorAction Stop).State
    if ($result.RestartNeeded -eq $true -or $state -eq 'DisablePending') { exit 3010 }
    if ($state -notin @('Disabled', 'DisabledWithPayloadRemoved')) { throw ('Hyper-V не отключён. Состояние: ' + $state) }
}
");
    }


    public bool HasVbsConfigurationBackup() => FileExistsStrict(VbsConfigurationBackupPath);

    public async Task SetVbsAsync(bool enabled)
    {
        if (FileExistsStrict(HyperVForceDisableBackupPath))
            throw new InvalidOperationException(
                "Нельзя менять VBS, пока существует резервная копия принудительного изменения BCD. Сначала восстановите исходное состояние запуска гипервизора.");

        if (FileExistsStrict(VbsConfigurationBackupPath))
            throw new InvalidOperationException("Для VBS уже сохранена исходная конфигурация. Сначала восстановите её отдельной кнопкой; повторное изменение поверх резервной копии запрещено.");

        var backupPath = VbsConfigurationBackupPath.Replace("'", "''");
        var credentialGuardPreflight = enabled ? string.Empty : @"
$lsaPath = 'HKLM:\SYSTEM\CurrentControlSet\Control\Lsa'
$lsaKey = if (Test-Path -LiteralPath $lsaPath -ErrorAction Stop) { Get-Item -LiteralPath $lsaPath -ErrorAction Stop } else { $null }
$lsaValue = if ($null -ne $lsaKey -and $lsaKey.GetValueNames() -contains 'LsaCfgFlags') { $lsaKey.GetValue('LsaCfgFlags') } else { $null }
$deviceGuard = Get-CimInstance -Namespace 'root\Microsoft\Windows\DeviceGuard' -ClassName Win32_DeviceGuard -ErrorAction Stop
if ($null -eq $deviceGuard) { throw 'Не удалось определить состояние Credential Guard через Win32_DeviceGuard. Отключение VBS отменено.' }
$credentialGuardRunning = @($deviceGuard.SecurityServicesRunning) -contains 1
if ($lsaValue -eq 1 -or ($credentialGuardRunning -and ($lsaValue -isnot [int] -or $lsaValue -ne 2))) {
    throw 'Credential Guard защищён UEFI Lock либо его режим нельзя безопасно определить. Assistant не будет имитировать отключение: сначала проверьте и снимите UEFI Lock штатным способом Microsoft, затем повторите операцию.'
}
";
        var backupScript = "$backupPath = '" + backupPath + @"'
$managedPath = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\DeviceGuard'
$managedNames = @('EnableVirtualizationBasedSecurity', 'RequirePlatformSecurityFeatures', 'RequireMicrosoftSignedBootChain', 'LsaCfgFlags', 'HypervisorEnforcedCodeIntegrity', 'HVCIMATRequired', 'ConfigureSystemGuardLaunch', 'ConfigureKernelShadowStacks')
if (Test-Path -LiteralPath $managedPath -ErrorAction Stop) {
    $managedKey = Get-Item -LiteralPath $managedPath -ErrorAction Stop
    $managedSettings = @($managedNames | Where-Object { $managedKey.GetValueNames() -contains $_ })
    if ($managedSettings.Count -gt 0) {
        throw ('Настройки VBS управляются политикой Windows (' + ($managedSettings -join ', ') + '). Измените эту политику средствами Windows; Assistant не будет обходить её.')
    }
}
if (-not (Test-Path -LiteralPath $backupPath)) {
    $items = @(
        @{ Path = 'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard'; Name = 'EnableVirtualizationBasedSecurity' },
        @{ Path = 'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard'; Name = 'RequirePlatformSecurityFeatures' },
        @{ Path = 'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard'; Name = 'RequireMicrosoftSignedBootChain' },
        @{ Path = 'HKLM:\SYSTEM\CurrentControlSet\Control\Lsa'; Name = 'LsaCfgFlags' },
        @{ Path = 'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity'; Name = 'Enabled' }
    )
    $saved = @()
    foreach ($item in $items) {
        $pathExists = Test-Path -LiteralPath $item.Path -ErrorAction Stop
        $key = if ($pathExists) { Get-Item -LiteralPath $item.Path -ErrorAction Stop } else { $null }
        $exists = $null -ne $key -and $key.GetValueNames() -contains $item.Name
        $value = 0
        if ($exists) {
            if ($key.GetValueKind($item.Name) -ne [Microsoft.Win32.RegistryValueKind]::DWord) {
                throw ('Невозможно безопасно сохранить параметр VBS ' + $item.Name + ': ожидается DWORD.')
            }
            $rawValue = $key.GetValue($item.Name)
            if ($rawValue -isnot [int]) {
                throw ('Некорректный тип значения VBS ' + $item.Name + '.')
            }
            $validValues = switch ($item.Name) {
                'EnableVirtualizationBasedSecurity' { @(0, 1) }
                'RequirePlatformSecurityFeatures' { @(0, 1, 3) }
                'RequireMicrosoftSignedBootChain' { @(0, 1) }
                'LsaCfgFlags' { @(0, 1, 2) }
                'Enabled' { @(0, 1) }
                default { @() }
            }
            if ($rawValue -notin $validValues) {
                throw ('Невозможно безопасно сохранить неизвестное значение VBS ' + $item.Name + ': ' + $rawValue)
            }
            $value = $rawValue
        }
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
    $document = Get-Content -LiteralPath $backupPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
    $expectedRegistry = @(
        'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard|EnableVirtualizationBasedSecurity',
        'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard|RequirePlatformSecurityFeatures',
        'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard|RequireMicrosoftSignedBootChain',
        'HKLM:\SYSTEM\CurrentControlSet\Control\Lsa|LsaCfgFlags',
        'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity|Enabled'
    )
    if ($null -eq $document.Registry -or @($document.Registry).Count -ne $expectedRegistry.Count -or $document.BcdExists -isnot [bool]) {
        throw 'Существующая резервная копия VBS повреждена или несовместима. Изменение не выполнено.'
    }
    $seenRegistry = @()
    foreach ($item in $document.Registry) {
        $identity = [string]$item.Path + '|' + [string]$item.Name
        if ($identity -notin $expectedRegistry -or $identity -in $seenRegistry -or $item.Exists -isnot [bool]) {
            throw 'Существующая резервная копия VBS содержит неизвестные или повторяющиеся параметры. Изменение не выполнено.'
        }
        $seenRegistry += $identity
        if ($item.Exists) {
            if ($item.Value -isnot [int] -and $item.Value -isnot [long]) { throw ('Некорректное значение в резервной копии VBS: ' + $item.Name) }
            $allowed = switch ($item.Name) {
                'EnableVirtualizationBasedSecurity' { @(0, 1) }
                'RequirePlatformSecurityFeatures' { @(0, 1, 3) }
                'RequireMicrosoftSignedBootChain' { @(0, 1) }
                'LsaCfgFlags' { @(0, 1, 2) }
                'Enabled' { @(0, 1) }
            }
            if ($item.Value -notin $allowed) { throw ('Недопустимое сохранённое значение VBS: ' + $item.Name) }
        }
    }
    if ($document.BcdExists -and [string]$document.BcdValue -notin @('Auto', 'Off')) {
        throw 'Существующая резервная копия VBS содержит неизвестное значение BCD. Изменение не выполнено.'
    }
}
";
        var enableValue = enabled ? 1 : 0;
        var platformScript = enabled
            ? "$platformValue = 1\n$deviceGuard = Get-CimInstance -Namespace 'root\\Microsoft\\Windows\\DeviceGuard' -ClassName Win32_DeviceGuard -ErrorAction Stop\nif (@($deviceGuard.AvailableSecurityProperties) -contains 3) { $platformValue = 3 }\n"
            : "$platformValue = 0\n";
        var signedBootValue = enabled ? 1 : 0;
        var lsaOperation = enabled
            ? string.Empty
            : "    @{ Path = 'HKLM:\\SYSTEM\\CurrentControlSet\\Control\\Lsa'; Name = 'LsaCfgFlags'; Value = 0 },\n";
        var hvciValue = enabled ? 1 : 0;
        var hypervisor = enabled ? "auto" : "off";
        var applyScript = platformScript + "$values = @(\n" +
            "    @{ Path = 'HKLM:\\SYSTEM\\CurrentControlSet\\Control\\DeviceGuard'; Name = 'EnableVirtualizationBasedSecurity'; Value = " + enableValue + " },\n" +
            "    @{ Path = 'HKLM:\\SYSTEM\\CurrentControlSet\\Control\\DeviceGuard'; Name = 'RequirePlatformSecurityFeatures'; Value = $platformValue },\n" +
            "    @{ Path = 'HKLM:\\SYSTEM\\CurrentControlSet\\Control\\DeviceGuard'; Name = 'RequireMicrosoftSignedBootChain'; Value = " + signedBootValue + " },\n" +

            lsaOperation +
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
            await RunElevatedPowerShellAsync(credentialGuardPreflight + backupScript + Environment.NewLine + applyScript);
        }
        catch (OperationCanceledException cancellationException)
        {
            try
            {
                if (FileExistsStrict(VbsConfigurationBackupPath))
                    await RestoreVbsConfigurationAsync();
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Операция VBS была отменена, но восстановление исходной конфигурации не подтверждено. Резервная копия сохранена.",
                    cancellationException, rollbackException);
            }
            throw;
        }
        catch (Exception applyException)
        {
            try
            {
                if (FileExistsStrict(VbsConfigurationBackupPath))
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
        EnsureBackupRestoreOrder(
            VbsConfigurationBackupPath,
            HyperVForceDisableBackupPath,
            "VBS",
            "принудительного изменения BCD");

        if (!FileExistsStrict(VbsConfigurationBackupPath))
            throw new InvalidOperationException("Резервная копия конфигурации VBS не найдена.");
        var backupPath = VbsConfigurationBackupPath.Replace("'", "''");
        var script = "$backupPath = '" + backupPath + @"'
$document = Get-Content -LiteralPath $backupPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
$expectedRegistry = @(
    'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard|EnableVirtualizationBasedSecurity',
    'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard|RequirePlatformSecurityFeatures',
    'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard|RequireMicrosoftSignedBootChain',
    'HKLM:\SYSTEM\CurrentControlSet\Control\Lsa|LsaCfgFlags',
    'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity|Enabled'
)
if ($null -eq $document.Registry -or @($document.Registry).Count -ne $expectedRegistry.Count -or $document.BcdExists -isnot [bool]) {
    throw 'Резервная копия VBS имеет неверную структуру. Она сохранена без изменений.'
}
$seenRegistry = @()
foreach ($item in $document.Registry) {
    $identity = [string]$item.Path + '|' + [string]$item.Name
    if ($identity -notin $expectedRegistry -or $identity -in $seenRegistry -or $item.Exists -isnot [bool]) {
        throw 'Резервная копия VBS содержит неизвестные или повторяющиеся параметры. Она сохранена без изменений.'
    }
    $seenRegistry += $identity
    if ($item.Exists) {
        if ($item.Value -isnot [int] -and $item.Value -isnot [long]) { throw ('Некорректное значение в резервной копии VBS: ' + $item.Name) }
        $allowed = switch ($item.Name) {
            'EnableVirtualizationBasedSecurity' { @(0, 1) }
            'RequirePlatformSecurityFeatures' { @(0, 1, 3) }
            'RequireMicrosoftSignedBootChain' { @(0, 1) }
            'LsaCfgFlags' { @(0, 1, 2) }
            'Enabled' { @(0, 1, 2) }
        }
        if ($item.Value -notin $allowed) { throw ('Недопустимое сохранённое значение VBS: ' + $item.Name) }
    }
}
if ($document.BcdExists -and [string]$document.BcdValue -notin @('Auto', 'Off')) {
    throw 'Резервная копия VBS содержит неизвестное значение hypervisorlaunchtype. Она сохранена без изменений.'
}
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
    $pathExists = Test-Path -LiteralPath $item.Path -ErrorAction Stop
    $key = if ($pathExists) { Get-Item -LiteralPath $item.Path -ErrorAction Stop } else { $null }
    $exists = $null -ne $key -and $key.GetValueNames() -contains $item.Name
    if ($item.Exists -and (-not $exists -or $key.GetValueKind($item.Name) -ne [Microsoft.Win32.RegistryValueKind]::DWord -or [int]$key.GetValue($item.Name) -ne [int]$item.Value)) {
        throw ('Windows не подтвердила восстановление ' + $item.Name)
    }
    if (-not $item.Exists -and $exists) { throw ('Параметр ' + $item.Name + ' должен отсутствовать после восстановления.') }
}
Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
";
        await RunElevatedPowerShellAsync(script);
        if (FileExistsStrict(VbsConfigurationBackupPath))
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
$managedPath = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\DeviceGuard'
$managedValue = $null
if (Test-Path -LiteralPath $managedPath -ErrorAction Stop) {
    $managedKey = Get-Item -LiteralPath $managedPath -ErrorAction Stop
    if ($managedKey.GetValueNames() -contains 'HypervisorEnforcedCodeIntegrity') {
        $managedValue = $managedKey.GetValue('HypervisorEnforcedCodeIntegrity')
        if ($managedValue -isnot [int] -or $managedValue -notin @(0, 1, 2)) {
            throw 'Windows вернула некорректную политику HypervisorEnforcedCodeIntegrity.'
        }
    }
}
if ($null -ne $managedValue) {
    $configured = $managedValue -gt 0
} elseif ($null -ne $registryValue) {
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
        EnsureVbsBackupDoesNotConflict("изменить целостность памяти");

        const string path = "HKLM:\\SYSTEM\\CurrentControlSet\\Control\\DeviceGuard\\Scenarios\\HypervisorEnforcedCodeIntegrity";
        var value = enabled ? 1 : 0;
        var script = $@"
$managedPath = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\DeviceGuard'
if (Test-Path -LiteralPath $managedPath -ErrorAction Stop) {{
    $managedKey = Get-Item -LiteralPath $managedPath -ErrorAction Stop
    if ($managedKey.GetValueNames() -contains 'HypervisorEnforcedCodeIntegrity') {{
        throw 'Целостность памяти управляется политикой Windows. Измените эту политику средствами Windows; Assistant не будет обходить её.'
    }}
}}
$path = '{path}'
$name = 'Enabled'
$pathExists = Test-Path -LiteralPath $path -ErrorAction Stop
$key = if ($pathExists) {{ Get-Item -LiteralPath $path -ErrorAction Stop }} else {{ $null }}
$exists = $null -ne $key -and $key.GetValueNames() -contains $name
$previous = if ($exists) {{ $key.GetValue($name) }} else {{ $null }}
$previousKind = if ($exists) {{ $key.GetValueKind($name) }} else {{ $null }}
if ($exists -and ($previousKind -ne [Microsoft.Win32.RegistryValueKind]::DWord -or $previous -isnot [int])) {{
    throw 'Невозможно безопасно изменить целостность памяти: исходное значение Enabled имеет неожиданный тип.'
}}
try {{
    New-Item -Path $path -Force -ErrorAction Stop | Out-Null
    New-ItemProperty -Path $path -Name $name -PropertyType DWord -Value {value} -Force -ErrorAction Stop | Out-Null
    $actualKey = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($actualKey.GetValueKind($name) -ne [Microsoft.Win32.RegistryValueKind]::DWord -or $actualKey.GetValue($name) -ne {value}) {{
        throw 'Windows не подтвердила настройку целостности памяти.'
    }}
}}
catch {{
    $applyError = $_
    try {{
        if ($exists) {{
            New-Item -Path $path -Force -ErrorAction Stop | Out-Null
            New-ItemProperty -Path $path -Name $name -PropertyType DWord -Value ([int]$previous) -Force -ErrorAction Stop | Out-Null
        }} elseif (Test-Path -LiteralPath $path -ErrorAction Stop) {{
            $rollbackKey = Get-Item -LiteralPath $path -ErrorAction Stop
            if ($rollbackKey.GetValueNames() -contains $name) {{
                Remove-ItemProperty -LiteralPath $path -Name $name -ErrorAction Stop
            }}
        }}
        $rollbackPathExists = Test-Path -LiteralPath $path -ErrorAction Stop
        $rollbackKey = if ($rollbackPathExists) {{ Get-Item -LiteralPath $path -ErrorAction Stop }} else {{ $null }}
        $rollbackExists = $null -ne $rollbackKey -and $rollbackKey.GetValueNames() -contains $name
        if ($rollbackExists -ne $exists -or ($exists -and (
            $rollbackKey.GetValueKind($name) -ne $previousKind -or $rollbackKey.GetValue($name) -ne $previous
        ))) {{
            throw 'Windows не подтвердила восстановление исходного параметра целостности памяти.'
        }}
    }}
    catch {{
        throw ('Не удалось изменить целостность памяти: ' + $applyError.Exception.Message +
            '. Откат не подтверждён: ' + $_.Exception.Message)
    }}
    throw $applyError
}}
";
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
        var script = $@"
$path = '{path}'
$name = 'PreventDeviceEncryption'
$pathExists = Test-Path -LiteralPath $path -ErrorAction Stop
$key = if ($pathExists) {{ Get-Item -LiteralPath $path -ErrorAction Stop }} else {{ $null }}
$exists = $null -ne $key -and $key.GetValueNames() -contains $name
$previous = if ($exists) {{ $key.GetValue($name) }} else {{ $null }}
$previousKind = if ($exists) {{ $key.GetValueKind($name) }} else {{ $null }}
if ($exists -and ($previousKind -ne [Microsoft.Win32.RegistryValueKind]::DWord -or $previous -isnot [int] -or $previous -notin @(0, 1))) {{
    throw 'Невозможно безопасно изменить политику автошифрования: исходное значение имеет неожиданный тип или значение.'
}}
try {{
    if ({(prevented ? "$true" : "$false")}) {{
        New-Item -Path $path -Force -ErrorAction Stop | Out-Null
        New-ItemProperty -Path $path -Name $name -PropertyType DWord -Value 1 -Force -ErrorAction Stop | Out-Null
    }} elseif ($exists) {{
        Remove-ItemProperty -LiteralPath $path -Name $name -ErrorAction Stop
    }}

    $verifyPathExists = Test-Path -LiteralPath $path -ErrorAction Stop
    $verifyKey = if ($verifyPathExists) {{ Get-Item -LiteralPath $path -ErrorAction Stop }} else {{ $null }}
    $verifyExists = $null -ne $verifyKey -and $verifyKey.GetValueNames() -contains $name
    if ({(prevented ? "$true" : "$false")}) {{
        if (-not $verifyExists -or $verifyKey.GetValueKind($name) -ne [Microsoft.Win32.RegistryValueKind]::DWord -or $verifyKey.GetValue($name) -ne 1) {{
            throw 'Windows не подтвердила запрет автоматического шифрования.'
        }}
    }} elseif ($verifyExists) {{
        throw 'Windows не подтвердила снятие политики автоматического шифрования.'
    }}
}}
catch {{
    $applyError = $_
    try {{
        if ($exists) {{
            New-Item -Path $path -Force -ErrorAction Stop | Out-Null
            New-ItemProperty -Path $path -Name $name -PropertyType $previousKind -Value $previous -Force -ErrorAction Stop | Out-Null
        }} elseif (Test-Path -LiteralPath $path -ErrorAction Stop) {{
            $rollbackKey = Get-Item -LiteralPath $path -ErrorAction Stop
            if ($rollbackKey.GetValueNames() -contains $name) {{
                Remove-ItemProperty -LiteralPath $path -Name $name -ErrorAction Stop
            }}
        }}
        $rollbackPathExists = Test-Path -LiteralPath $path -ErrorAction Stop
        $rollbackKey = if ($rollbackPathExists) {{ Get-Item -LiteralPath $path -ErrorAction Stop }} else {{ $null }}
        $rollbackExists = $null -ne $rollbackKey -and $rollbackKey.GetValueNames() -contains $name
        if ($rollbackExists -ne $exists -or ($exists -and (
            $rollbackKey.GetValueKind($name) -ne $previousKind -or $rollbackKey.GetValue($name) -ne $previous
        ))) {{
            throw 'Windows не подтвердила восстановление исходной политики автошифрования.'
        }}
    }}
    catch {{
        throw ('Не удалось изменить политику автошифрования: ' + $applyError.Exception.Message +
            '. Откат не подтверждён: ' + $_.Exception.Message)
    }}
    throw $applyError
}}
";
        return RunElevatedPowerShellAsync(script);
    }

    public async Task<bool> GetUacEnabledAsync()
    {
        const string script = @"
$path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System'
$key = if (Test-Path -LiteralPath $path -ErrorAction Stop) { Get-Item -LiteralPath $path -ErrorAction Stop } else { $null }
if ($null -eq $key -or $key.GetValueNames() -notcontains 'EnableLUA') {
    'True'
} else {
    $value = $key.GetValue('EnableLUA')
    if ($key.GetValueKind('EnableLUA') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or $value -isnot [int] -or $value -notin @(0, 1)) {
        throw 'Windows вернула некорректное значение EnableLUA.'
    }
    $value -eq 1
}
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "состояние UAC");
    }

    public Task SetUacEnabledAsync(bool enabled)
    {
        var userSid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value
            ?? throw new InvalidOperationException("Не удалось определить SID текущего пользователя для параметров UAC.");
        var userAttachmentsPath = "Registry::HKEY_USERS\\" + userSid + @"\Software\Microsoft\Windows\CurrentVersion\Policies\Attachments";
        var userAssociationsPath = "Registry::HKEY_USERS\\" + userSid + @"\Software\Microsoft\Windows\CurrentVersion\Policies\Associations";
        var script = "$enabled = " + (enabled ? "$true" : "$false") +
            "\n$userAttachmentsPath = '" + userAttachmentsPath + "'; $userAssociationsPath = '" + userAssociationsPath + "';\n" + @"
$uacValue = if ($enabled) { 1 } else { 0 }
$items = @(
    @{ Path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System'; Name = 'EnableLUA'; Kind = 'DWord'; Value = $uacValue }
)
if (-not $enabled) {
    $items += @(
        @{ Path = $userAttachmentsPath; Name = 'SaveZoneInformation'; Kind = 'DWord'; Value = 1 },
        @{ Path = $userAssociationsPath; Name = 'LowRiskFileTypes'; Kind = 'String'; Value = '.exe;.msi;.bat;' }
    )
}
$before = @{}
foreach ($item in $items) {
    $key = if (Test-Path -LiteralPath $item.Path -ErrorAction Stop) {
        Get-Item -LiteralPath $item.Path -ErrorAction Stop
    } else { $null }
    $exists = $null -ne $key -and $key.GetValueNames() -contains $item.Name
    $before[$item.Path + '|' + $item.Name] = @{
        Exists = $exists
        Value = if ($exists) { $key.GetValue($item.Name) }
        Kind = if ($exists) { [string]$key.GetValueKind($item.Name) }
    }
}
try {
    foreach ($item in $items) {
        New-Item -Path $item.Path -Force -ErrorAction Stop | Out-Null
        $key = Get-Item -LiteralPath $item.Path -ErrorAction Stop
        $kind = [Enum]::Parse([Microsoft.Win32.RegistryValueKind], $item.Kind)
        $key.SetValue($item.Name, $item.Value, $kind)
    }
    foreach ($item in $items) {
        $key = Get-Item -LiteralPath $item.Path -ErrorAction Stop
        if ([string]$key.GetValueKind($item.Name) -ne $item.Kind -or
            $key.GetValue($item.Name) -ne $item.Value) {
            throw ('Windows не подтвердила параметр UAC ' + $item.Name)
        }
    }
}
catch {
    $applyError = $_
    $rollbackErrors = @()
    foreach ($item in $items) {
        $saved = $before[$item.Path + '|' + $item.Name]
        try {
            if ($saved.Exists) {
                $key = Get-Item -LiteralPath $item.Path -ErrorAction Stop
                $kind = [Enum]::Parse([Microsoft.Win32.RegistryValueKind], [string]$saved.Kind)
                $key.SetValue($item.Name, $saved.Value, $kind)
            } elseif (Test-Path -LiteralPath $item.Path -ErrorAction Stop) {
                $key = Get-Item -LiteralPath $item.Path -ErrorAction Stop
                if ($key.GetValueNames() -contains $item.Name) {
                    Remove-ItemProperty -LiteralPath $item.Path -Name $item.Name -ErrorAction Stop
                }
            }
        } catch { $rollbackErrors += ($item.Name + ': ' + $_.Exception.Message) }
    }
    foreach ($item in $items) {
        $key = if (Test-Path -LiteralPath $item.Path -ErrorAction Stop) {
            Get-Item -LiteralPath $item.Path -ErrorAction Stop
        } else { $null }
        $exists = $null -ne $key -and $key.GetValueNames() -contains $item.Name
        $saved = $before[$item.Path + '|' + $item.Name]
        if ($exists -ne $saved.Exists) {
            $rollbackErrors += ('Не подтверждено восстановление наличия ' + $item.Name)
        } elseif ($exists -and ($key.GetValue($item.Name) -ne $saved.Value -or
            [string]$key.GetValueKind($item.Name) -ne [string]$saved.Kind)) {
            $rollbackErrors += ('Не подтверждено восстановление ' + $item.Name)
        }
    }
    if ($rollbackErrors.Count -gt 0) {
        throw ('Изменение UAC завершилось ошибкой: ' + $applyError.Exception.Message +
            '. Откат не подтверждён: ' + ($rollbackErrors -join '; '))
    }
    throw $applyError
}
";
        return RunElevatedPowerShellAsync(script);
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
$legacyPath = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System'
$legacyKey = if (Test-Path -LiteralPath $legacyPath -ErrorAction Stop) {
    Get-Item -LiteralPath $legacyPath -ErrorAction Stop
} else { $null }
$legacy = if ($null -ne $legacyKey -and $legacyKey.GetValueNames() -contains 'EnableSmartScreen') {
    $legacyKey.GetValue('EnableSmartScreen')
} else { $null }
if ($null -ne $legacy -and ($legacy -isnot [int] -or $legacy -notin @(0, 1))) {
    throw 'Windows вернула некорректное значение устаревшей политики SmartScreen.'
}
if ($null -ne $policy) {
    if ($policy -isnot [int] -or $policy -notin @(0, 1)) {
        throw 'Windows вернула некорректное значение политики SmartScreen.'
    }
    if ($null -ne $legacy -and $legacy -ne $policy) {
        throw 'Современная и устаревшая политики SmartScreen противоречат друг другу.'
    }
    $explorerPath = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer'
    $explorerKey = if (Test-Path -LiteralPath $explorerPath -ErrorAction Stop) {
        Get-Item -LiteralPath $explorerPath -ErrorAction Stop
    } else { $null }
    $explorer = if ($null -ne $explorerKey -and $explorerKey.GetValueNames() -contains 'SmartScreenEnabled') {
        [string]$explorerKey.GetValue('SmartScreenEnabled')
    } else { $null }
    if (-not [string]::IsNullOrWhiteSpace($explorer)) {
        $explorerEnabled = $explorer -in @('Warn', 'Block', 'RequireAdmin', 'On')
        $explorerDisabled = $explorer -eq 'Off'
        if (-not $explorerEnabled -and -not $explorerDisabled) {
            throw ('Windows вернула неизвестное состояние SmartScreen: ' + $explorer)
        }
        if (($policy -eq 1) -ne $explorerEnabled) {
            throw 'Политика SmartScreen и значение Explorer SmartScreenEnabled противоречат друг другу.'
        }
    }
    $shellLevel = if ($null -ne $policyKey -and $policyKey.GetValueNames() -contains 'ShellSmartScreenLevel') {
        [string]$policyKey.GetValue('ShellSmartScreenLevel')
    } else { $null }
    if (-not [string]::IsNullOrWhiteSpace($shellLevel)) {
        $shellEnabled = $shellLevel -in @('Warn', 'Block', 'RequireAdmin', 'On')
        $shellDisabled = $shellLevel -eq 'Off'
        if (-not $shellEnabled -and -not $shellDisabled) {
            throw ('Windows вернула неизвестный уровень SmartScreen: ' + $shellLevel)
        }
        if (($policy -eq 1) -ne $shellEnabled) {
            throw 'Параметры EnableSmartScreen и ShellSmartScreenLevel противоречат друг другу.'
        }
    }
    $policy -eq 1
    return
}
$explorerPath = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer'
$explorerKey = if (Test-Path -LiteralPath $explorerPath -ErrorAction Stop) {
    Get-Item -LiteralPath $explorerPath -ErrorAction Stop
} else { $null }
$explorer = if ($null -ne $explorerKey -and $explorerKey.GetValueNames() -contains 'SmartScreenEnabled') {
    [string]$explorerKey.GetValue('SmartScreenEnabled')
} else { $null }
$explorerState = if ([string]::IsNullOrWhiteSpace($explorer)) { $null }
elseif ($explorer -in @('Warn', 'Block', 'RequireAdmin', 'On')) { $true }
elseif ($explorer -eq 'Off') { $false }
else { throw ('Windows вернула неизвестное состояние SmartScreen: ' + $explorer) }
$shellLevel = if ($null -ne $policyKey -and $policyKey.GetValueNames() -contains 'ShellSmartScreenLevel') {
    [string]$policyKey.GetValue('ShellSmartScreenLevel')
} else { $null }
$shellState = if ([string]::IsNullOrWhiteSpace($shellLevel)) { $null }
elseif ($shellLevel -in @('Warn', 'Block', 'RequireAdmin', 'On')) { $true }
elseif ($shellLevel -eq 'Off') { $false }
else { throw ('Windows вернула неизвестный уровень политики SmartScreen: ' + $shellLevel) }
$legacyState = if ($null -ne $legacy) { $legacy -eq 1 } else { $null }
$states = @($legacyState, $explorerState, $shellState) | Where-Object { $null -ne $_ } | Select-Object -Unique
if (@($states).Count -gt 1) {
    throw 'Политика SmartScreen, ShellSmartScreenLevel и состояние Explorer противоречат друг другу.'
}
$resolvedState = if ($null -ne $shellState) { $shellState }
elseif ($null -ne $legacyState) { $legacyState }
elseif ($null -ne $explorerState) { $explorerState }
else { $true }
$attachmentPath = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Policies\Attachments'
$attachmentKey = if (Test-Path -LiteralPath $attachmentPath -ErrorAction Stop) {
    Get-Item -LiteralPath $attachmentPath -ErrorAction Stop
} else { $null }
if ($null -ne $attachmentKey -and $attachmentKey.GetValueNames() -contains 'SaveZoneInformation') {
    $attachmentValue = $attachmentKey.GetValue('SaveZoneInformation')
    if ($attachmentKey.GetValueKind('SaveZoneInformation') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
        $attachmentValue -isnot [int] -or $attachmentValue -notin @(0, 1)) {
        throw 'Windows вернула некорректное значение SaveZoneInformation.'
    }
    $expectedAttachmentValue = if ($resolvedState) { 0 } else { 1 }
    if ($attachmentValue -ne $expectedAttachmentValue) {
        throw 'Состояние SaveZoneInformation не соответствует настройке SmartScreen.'
    }
}
$resolvedState
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "параметр Windows");
    }

    public Task SetSmartScreenEnabledAsync(bool enabled)
    {
        var userSid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value
            ?? throw new InvalidOperationException("Не удалось определить SID текущего пользователя для параметра SmartScreen.");
        var userAttachmentsPath = "Registry::HKEY_USERS\\" + userSid + @"\Software\Microsoft\Windows\CurrentVersion\Policies\Attachments";
        var script = "$enabled = " + (enabled ? "$true" : "$false") +
            "\n$userAttachmentsPath = '" + userAttachmentsPath + "';\n" + @"
$items = @(
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\System'; Name = 'EnableSmartScreen'; Kind = 'DWord'; On = 1; Off = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\System'; Name = 'ShellSmartScreenLevel'; Kind = 'String'; On = 'Warn'; Off = 'Off' },
    @{ Path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System'; Name = 'EnableSmartScreen'; Kind = 'DWord'; On = 1; Off = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer'; Name = 'SmartScreenEnabled'; Kind = 'String'; On = 'Warn'; Off = 'Off' },
    @{ Path = $userAttachmentsPath; Name = 'SaveZoneInformation'; Kind = 'DWord'; On = 0; Off = 1 }
)
$before = @{}
foreach ($item in $items) {
    $pathExists = Test-Path -LiteralPath $item.Path -ErrorAction Stop
    $key = if ($pathExists) { Get-Item -LiteralPath $item.Path -ErrorAction Stop } else { $null }
    $exists = $null -ne $key -and $key.GetValueNames() -contains $item.Name
    $before[$item.Path + '|' + $item.Name] = @{
        Exists = $exists
        Value = if ($exists) { $key.GetValue($item.Name) } else { $null }
        Kind = if ($exists) { [string]$key.GetValueKind($item.Name) } else { $null }
    }
}
try {
    foreach ($item in $items) {
        New-Item -Path $item.Path -Force -ErrorAction Stop | Out-Null
        $key = Get-Item -LiteralPath $item.Path -ErrorAction Stop
        $kind = [Enum]::Parse([Microsoft.Win32.RegistryValueKind], $item.Kind)
        $value = if ($enabled) { $item.On } else { $item.Off }
        $key.SetValue($item.Name, $value, $kind)
    }

    foreach ($item in $items) {
        $key = Get-Item -LiteralPath $item.Path -ErrorAction Stop
        $expected = if ($enabled) { $item.On } else { $item.Off }
        if ($key.GetValue($item.Name) -ne $expected) {
            throw ('Windows не подтвердила параметр SmartScreen ' + $item.Name)
        }
        if ([string]$key.GetValueKind($item.Name) -ne $item.Kind) {
            throw ('Windows сохранила неверный тип параметра SmartScreen ' + $item.Name)
        }
    }
}
catch {
    $applyError = $_
    $rollbackErrors = @()
    foreach ($item in $items) {
        $saved = $before[$item.Path + '|' + $item.Name]
        try {
            if ($saved.Exists) {
                $key = Get-Item -LiteralPath $item.Path -ErrorAction Stop
                $kind = [Enum]::Parse([Microsoft.Win32.RegistryValueKind], [string]$saved.Kind)
                $key.SetValue($item.Name, $saved.Value, $kind)
            }
            elseif (Test-Path -LiteralPath $item.Path -ErrorAction Stop) {
                $key = Get-Item -LiteralPath $item.Path -ErrorAction Stop
                if ($key.GetValueNames() -contains $item.Name) {
                    Remove-ItemProperty -LiteralPath $item.Path -Name $item.Name -ErrorAction Stop
                }
            }
        }
        catch { $rollbackErrors += ($item.Name + ': ' + $_.Exception.Message) }
    }

    foreach ($item in $items) {
        $pathExists = Test-Path -LiteralPath $item.Path -ErrorAction Stop
        $key = if ($pathExists) { Get-Item -LiteralPath $item.Path -ErrorAction Stop } else { $null }
        $exists = $null -ne $key -and $key.GetValueNames() -contains $item.Name
        $saved = $before[$item.Path + '|' + $item.Name]
        if ($exists -ne $saved.Exists) {
            $rollbackErrors += ('Не подтверждено восстановление наличия ' + $item.Name)
        }
        elseif ($exists -and ($key.GetValue($item.Name) -ne $saved.Value -or
            [string]$key.GetValueKind($item.Name) -ne [string]$saved.Kind)) {
            $rollbackErrors += ('Не подтверждено восстановление ' + $item.Name)
        }
    }

    if ($rollbackErrors.Count -gt 0) {
        throw ('Изменение SmartScreen завершилось ошибкой: ' + $applyError.Exception.Message +
            '. Откат не подтверждён: ' + ($rollbackErrors -join '; '))
    }
    throw $applyError
}
";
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
        const string valueName = "RenameNameTemplate";
        if (template is not null)
        {
            if (string.IsNullOrWhiteSpace(template))
                throw new ArgumentException("Шаблон имени не может быть пустым.", nameof(template));

            if (template.IndexOfAny(['\\', '/', '?', ':', '*', '"', '>', '<', '|']) >= 0)
                throw new ArgumentException("Шаблон содержит символы, запрещённые в именах файлов и папок.", nameof(template));
        }

        using var key = Registry.CurrentUser.CreateSubKey(subKeyPath, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть раздел шаблонов именования Проводника.");
        var existed = key.GetValueNames().Contains(valueName, StringComparer.OrdinalIgnoreCase);
        var previousValue = existed
            ? key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames)
            : null;
        var previousKind = existed ? key.GetValueKind(valueName) : RegistryValueKind.String;

        try
        {
            if (template is null)
                key.DeleteValue(valueName, throwOnMissingValue: false);
            else
                key.SetValue(valueName, template, RegistryValueKind.String);

            var actualExists = key.GetValueNames().Contains(valueName, StringComparer.OrdinalIgnoreCase);
            var actual = actualExists ? key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string : null;
            if (actualExists != (template is not null) ||
                (template is not null && !string.Equals(actual, template, StringComparison.Ordinal)))
                throw new InvalidOperationException("Windows не подтвердила новый шаблон имени объектов.");

            return Task.CompletedTask;
        }
        catch (Exception applyException)
        {
            try
            {
                if (existed)
                    key.SetValue(valueName, previousValue!, previousKind);
                else
                    key.DeleteValue(valueName, throwOnMissingValue: false);

                var restoredExists = key.GetValueNames().Contains(valueName, StringComparer.OrdinalIgnoreCase);
                if (restoredExists != existed ||
                    (existed && (key.GetValueKind(valueName) != previousKind ||
                        !Equals(key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames), previousValue))))
                    throw new InvalidOperationException("Не подтверждено восстановление исходного шаблона имени.");
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException("Не удалось изменить шаблон имени и подтвердить восстановление исходного значения.",
                    applyException, rollbackException);
            }

            throw;
        }
    }

    private static void SetRegistryValuesTransactionally(
        RegistryKey key,
        IReadOnlyDictionary<string, (object Value, RegistryValueKind Kind)> desiredValues)
    {
        var previous = desiredValues.Keys.ToDictionary(
            name => name,
            name =>
            {
                var exists = key.GetValueNames().Contains(name, StringComparer.OrdinalIgnoreCase);
                return (Exists: exists,
                    Value: exists ? key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) : null,
                    Kind: exists ? key.GetValueKind(name) : RegistryValueKind.String);
            },
            StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var item in desiredValues)
                key.SetValue(item.Key, item.Value.Value, item.Value.Kind);

            foreach (var item in desiredValues)
            {
                if (!key.GetValueNames().Contains(item.Key, StringComparer.OrdinalIgnoreCase) ||
                    key.GetValueKind(item.Key) != item.Value.Kind ||
                    !Equals(key.GetValue(item.Key, null, RegistryValueOptions.DoNotExpandEnvironmentNames), item.Value.Value))
                    throw new InvalidOperationException("Windows не подтвердила запись параметра " + item.Key + ".");
            }
        }
        catch (Exception applyException)
        {
            try
            {
                foreach (var item in previous)
                {
                    if (item.Value.Exists)
                        key.SetValue(item.Key, item.Value.Value!, item.Value.Kind);
                    else
                        key.DeleteValue(item.Key, throwOnMissingValue: false);
                }

                foreach (var item in previous)
                {
                    var exists = key.GetValueNames().Contains(item.Key, StringComparer.OrdinalIgnoreCase);
                    if (exists != item.Value.Exists ||
                        (exists && (key.GetValueKind(item.Key) != item.Value.Kind ||
                            !Equals(key.GetValue(item.Key, null, RegistryValueOptions.DoNotExpandEnvironmentNames), item.Value.Value))))
                        throw new InvalidOperationException("Не подтверждено восстановление параметра " + item.Key + ".");
                }
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Не удалось применить настройки Windows и подтвердить восстановление исходных параметров реестра.",
                    applyException, rollbackException);
            }

            throw;
        }
    }

    public async Task<bool> GetClassicContextMenuEnabledAsync()
    {
        if (!await IsWindows11OrLaterAsync())
            throw new NotSupportedException("Классическое контекстное меню этой настройкой поддерживается только в Windows 11.");

        const string keyPath = @"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}\InprocServer32";
        using var key = Registry.CurrentUser.OpenSubKey(keyPath, writable: false);
        if (key is null || !key.GetValueNames().Contains(string.Empty))
            return false;

        if (key.GetValueKind(string.Empty) != RegistryValueKind.String ||
            key.GetValue(string.Empty) is not string value)
            throw new InvalidOperationException("В реестре сохранено некорректное состояние классического контекстного меню.");

        return value.Length == 0;
    }

    public async Task SetClassicContextMenuEnabledAsync(bool enabled)
    {
        if (!await IsWindows11OrLaterAsync())
            throw new NotSupportedException("Классическое контекстное меню этой настройкой поддерживается только в Windows 11.");

        const string clsidPath = @"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}";
        const string inprocPath = clsidPath + @"\InprocServer32";
        bool clsidKeyExisted;
        bool keyExisted;
        bool hadDefaultValue;
        object? previousValue;
        RegistryValueKind previousKind;
        using (var parent = Registry.CurrentUser.OpenSubKey(clsidPath, writable: false))
            clsidKeyExisted = parent is not null;
        using (var existingKey = Registry.CurrentUser.OpenSubKey(inprocPath, writable: false))
        {
            keyExisted = existingKey is not null;
            hadDefaultValue = existingKey?.GetValueNames().Contains(string.Empty) == true;
            previousValue = hadDefaultValue
                ? existingKey!.GetValue(string.Empty, null, RegistryValueOptions.DoNotExpandEnvironmentNames)
                : null;
            previousKind = hadDefaultValue
                ? existingKey!.GetValueKind(string.Empty)
                : RegistryValueKind.String;
        }

        var markerAlreadyPresent = hadDefaultValue &&
            previousKind == RegistryValueKind.String &&
            string.Equals(previousValue as string, string.Empty, StringComparison.Ordinal);

        // Never overwrite an unrelated default value. It may belong to another
        // shell extension, and this toggle has no persistent backup for that value.
        if (enabled && hadDefaultValue && !markerAlreadyPresent)
            throw new InvalidOperationException(
                "В разделе контекстного меню уже существует другое значение по умолчанию. Оно не было изменено.");

        try
        {
            if (enabled && !markerAlreadyPresent)
            {
                using var key = Registry.CurrentUser.CreateSubKey(inprocPath, writable: true)
                    ?? throw new InvalidOperationException("Не удалось создать параметр классического контекстного меню.");
                key.SetValue(string.Empty, string.Empty, RegistryValueKind.String);
            }
            else if (!enabled && markerAlreadyPresent)
            {
                using var key = Registry.CurrentUser.OpenSubKey(inprocPath, writable: true)
                    ?? throw new InvalidOperationException("Не удалось открыть параметр классического контекстного меню для отключения.");
                key.DeleteValue(string.Empty, throwOnMissingValue: false);

                // Do not delete the now-empty registry keys: they may have existed
                // before this toggle was enabled, and their provenance is not persisted.
            }

            var actualState = await GetClassicContextMenuEnabledAsync();
            if (actualState != enabled)
                throw new InvalidOperationException("Windows не подтвердила изменение классического контекстного меню.");
        }
        catch (Exception applyException)
        {
            try
            {
                if (hadDefaultValue)
                {
                    using var restoreKey = Registry.CurrentUser.CreateSubKey(inprocPath, writable: true)
                        ?? throw new InvalidOperationException("Не удалось восстановить исходный раздел контекстного меню.");
                    restoreKey.SetValue(string.Empty, previousValue!, previousKind);
                }
                else if (keyExisted)
                {
                    using var restoreKey = Registry.CurrentUser.OpenSubKey(inprocPath, writable: true);
                    restoreKey?.DeleteValue(string.Empty, throwOnMissingValue: false);
                }
                else
                {
                    bool removeInprocKey;
                    using (var key = Registry.CurrentUser.OpenSubKey(inprocPath, writable: false))
                        removeInprocKey = key is not null && key.ValueCount == 0 && key.SubKeyCount == 0;
                    if (removeInprocKey)
                        Registry.CurrentUser.DeleteSubKey(inprocPath, throwOnMissingSubKey: false);

                    if (!clsidKeyExisted)
                    {
                        bool removeClsidKey;
                        using (var parent = Registry.CurrentUser.OpenSubKey(clsidPath, writable: false))
                            removeClsidKey = parent is not null && parent.ValueCount == 0 && parent.SubKeyCount == 0;
                        if (removeClsidKey)
                            Registry.CurrentUser.DeleteSubKey(clsidPath, throwOnMissingSubKey: false);
                    }
                }

                using var restoredKey = Registry.CurrentUser.OpenSubKey(inprocPath, writable: false);
                var keyExistsAfterRollback = restoredKey is not null;
                var valueExistsAfterRollback = restoredKey?.GetValueNames().Contains(string.Empty) == true;
                if (keyExistsAfterRollback != keyExisted || valueExistsAfterRollback != hadDefaultValue)
                    throw new InvalidOperationException("Не совпадает исходное наличие раздела или параметра контекстного меню.");
                if (hadDefaultValue &&
                    (restoredKey!.GetValueKind(string.Empty) != previousKind ||
                     !Equals(restoredKey.GetValue(string.Empty, null, RegistryValueOptions.DoNotExpandEnvironmentNames), previousValue)))
                    throw new InvalidOperationException("Исходное значение контекстного меню не восстановлено.");

                using var restoredParent = Registry.CurrentUser.OpenSubKey(clsidPath, writable: false);
                if ((restoredParent is not null) != clsidKeyExisted)
                    throw new InvalidOperationException("Не совпадает исходное наличие родительского раздела контекстного меню.");

                var restoredState = await GetClassicContextMenuEnabledAsync();
                if (restoredState != markerAlreadyPresent)
                    throw new InvalidOperationException("Исходное состояние контекстного меню не подтверждено.");
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Не удалось изменить классическое контекстное меню и подтвердить восстановление исходного состояния.",
                    applyException, rollbackException);
            }

            throw;
        }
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
        var expected = removeDelay ? "50" : "400";
        SetRegistryValuesTransactionally(key, new Dictionary<string, (object Value, RegistryValueKind Kind)>
        {
            ["MenuShowDelay"] = (expected, RegistryValueKind.String)
        });
        if (!string.Equals(key.GetValue("MenuShowDelay") as string, expected, StringComparison.Ordinal))
            throw new InvalidOperationException("Windows не подтвердила задержку контекстного меню.");
        return Task.CompletedTask;
    }

    public Task<bool> IsWindows11OrLaterAsync()
    {
        using var key = Registry.LocalMachine.OpenSubKey(
            @"SOFTWARE\Microsoft\Windows NT\CurrentVersion", writable: false);
        var buildText = key?.GetValue("CurrentBuildNumber")?.ToString();
        return Task.FromResult(int.TryParse(buildText, out var build) && build >= 22000);
    }

    public Task<bool> IsTaskbarEndTaskSupportedAsync()
    {
        using var key = Registry.LocalMachine.OpenSubKey(
            @"SOFTWARE\Microsoft\Windows NT\CurrentVersion", writable: false);
        var buildText = key?.GetValue("CurrentBuildNumber")?.ToString();
        var ubrValue = key?.GetValue("UBR");
        var supported = int.TryParse(buildText, out var build) && ubrValue is int ubr &&
            (build > 22631 || (build == 22631 && ubr >= 2715));

        // The taskbar End task option shipped in Windows 11 23H2 cumulative updates.
        return Task.FromResult(supported);
    }

    public async Task<bool> GetTaskbarEndTaskEnabledAsync()
    {
        if (!await IsTaskbarEndTaskSupportedAsync())
            throw new NotSupportedException("Команда «Завершить задачу» не поддерживается этой сборкой Windows.");

        using var key = Registry.CurrentUser.OpenSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced\TaskbarDeveloperSettings",
            writable: false);
        var value = key?.GetValue("TaskbarEndTask");
        if (value is null)
            return false;
        if (value is not int number || number is not (0 or 1))
            throw new InvalidOperationException("В реестре сохранено некорректное состояние команды «Завершить задачу».");

        return number == 1;
    }

    public async Task SetTaskbarEndTaskEnabledAsync(bool enabled)
    {
        if (!await IsTaskbarEndTaskSupportedAsync())
            throw new NotSupportedException("Команда «Завершить задачу» не поддерживается этой сборкой Windows.");

        const string subKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced\TaskbarDeveloperSettings";
        using var key = Registry.CurrentUser.CreateSubKey(subKeyPath, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть настройки панели задач Windows.");
        var expected = enabled ? 1 : 0;
        SetRegistryValuesTransactionally(key, new Dictionary<string, (object Value, RegistryValueKind Kind)>
        {
            ["TaskbarEndTask"] = (expected, RegistryValueKind.DWord)
        });
        if (key.GetValue("TaskbarEndTask") is not int actual || actual != expected)
            throw new InvalidOperationException("Windows не подтвердила состояние команды «Завершить задачу».");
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
        var value = disabled ? 1 : 0;
        var script = $@"
$keyExisted = Test-Path -LiteralPath '{keyPath}' -ErrorAction Stop
$key = if ($keyExisted) {{ Get-Item -LiteralPath '{keyPath}' -ErrorAction Stop }} else {{ $null }}
$hadValue = $null -ne $key -and $key.GetValueNames() -contains '{valueName}'
$previousValue = if ($hadValue) {{ $key.GetValue('{valueName}') }} else {{ $null }}
$previousKind = if ($hadValue) {{ $key.GetValueKind('{valueName}') }} else {{ [Microsoft.Win32.RegistryValueKind]::DWord }}
try {{
    New-Item -Path '{keyPath}' -Force -ErrorAction Stop | Out-Null
    New-ItemProperty -LiteralPath '{keyPath}' -Name '{valueName}' -PropertyType DWord -Value {value} -Force -ErrorAction Stop | Out-Null
    $verify = Get-Item -LiteralPath '{keyPath}' -ErrorAction Stop
    if ($verify.GetValue('{valueName}') -ne {value} -or $verify.GetValueKind('{valueName}') -ne [Microsoft.Win32.RegistryValueKind]::DWord) {{
        throw 'Windows не подтвердила состояние размытия экрана входа.'
    }}
}}
catch {{
    $applyError = $_.Exception.Message
    try {{
        $restore = Get-Item -LiteralPath '{keyPath}' -ErrorAction Stop
        if ($hadValue) {{
            $restore.SetValue('{valueName}', $previousValue, $previousKind)
        }} else {{
            $restore.DeleteValue('{valueName}', $false)
        }}
        $restored = Get-Item -LiteralPath '{keyPath}' -ErrorAction Stop
        $stillExists = $restored.GetValueNames() -contains '{valueName}'
        if ($hadValue) {{
            if (-not $stillExists -or $restored.GetValue('{valueName}') -ne $previousValue -or $restored.GetValueKind('{valueName}') -ne $previousKind) {{
                throw 'Исходное значение размытия экрана входа не восстановлено.'
            }}
        }} elseif ($stillExists) {{
            throw 'Временное значение размытия экрана входа осталось после отката.'
        }}
        if (-not $keyExisted -and $restored.ValueCount -eq 0 -and $restored.SubKeyCount -eq 0) {{
            $restored.Close()
            Remove-Item -LiteralPath '{keyPath}' -Force -ErrorAction Stop
            if (Test-Path -LiteralPath '{keyPath}' -ErrorAction Stop) {{
                throw 'Пустой раздел политики размытия не удалён после отката.'
            }}
        }}
    }}
    catch {{
        throw ('Не удалось применить параметр размытия: ' + $applyError + '. Не удалось подтвердить откат: ' + $_.Exception.Message)
    }}
    throw $applyError
}}
";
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
        var expected = enabled ? 1 : 0;
        SetRegistryValuesTransactionally(key, new Dictionary<string, (object Value, RegistryValueKind Kind)>
        {
            ["EnableTransparency"] = (expected, RegistryValueKind.DWord)
        });
        if (key.GetValue("EnableTransparency") is not int actual || actual != expected)
            throw new InvalidOperationException("Windows не подтвердила состояние прозрачности.");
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

    public async Task SetDarkThemeEnabledAsync(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть параметры темы Windows.");
        var value = enabled ? 0 : 1;
        SetRegistryValuesTransactionally(key, new Dictionary<string, (object Value, RegistryValueKind Kind)>
        {
            ["AppsUseLightTheme"] = (value, RegistryValueKind.DWord),
            ["SystemUsesLightTheme"] = (value, RegistryValueKind.DWord)
        });
        if (await GetDarkThemeEnabledAsync() != enabled)
            throw new InvalidOperationException("Windows не подтвердила единое состояние тёмной темы.");
        NotifyPersonalizationChanged();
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

    public async Task SetCompactWindowTitleBarsAsync(bool compact)
    {
        using var key = Registry.CurrentUser.CreateSubKey(@"Control Panel\Desktop\WindowMetrics", writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть параметры размеров окон.");
        var value = compact ? "-270" : "-330";
        SetRegistryValuesTransactionally(key, new Dictionary<string, (object Value, RegistryValueKind Kind)>
        {
            ["CaptionHeight"] = (value, RegistryValueKind.String),
            ["CaptionWidth"] = (value, RegistryValueKind.String)
        });
        if (await ReadCompactWindowTitleBarsAsync() != compact)
            throw new InvalidOperationException("Windows не подтвердила размер заголовков окон.");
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
        var expected = enabled ? 1 : 0;
        SetRegistryValuesTransactionally(key, new Dictionary<string, (object Value, RegistryValueKind Kind)>
        {
            ["TaskbarSize"] = (expected, RegistryValueKind.DWord)
        });
        if (key.GetValue("TaskbarSize") is not int actual || actual != expected)
            throw new InvalidOperationException("Windows не подтвердила размер панели задач.");
    }

    public async Task<bool> GetBootLogoDisabledAsync()
    {
        const string script = """
$output = & bcdedit.exe /enum {globalsettings} 2>&1
if ($LASTEXITCODE -ne 0) { throw ($output -join [Environment]::NewLine) }
$elements = @('custom:16000067', 'bootlogo', 'nobootlogo')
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
                new[] { "custom:16000067" }));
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
function Get-BcdElementValue($lines, $element) {
    foreach ($entry in $lines) {
        $parts = $entry.Trim() -split '\s+', 2
        if ($parts.Length -eq 2 -and $parts[0] -ieq $element) { return $parts[1].Trim() }
    }
    return $null
}
$targets = @(
__TARGETS__
)
$before = @{}
foreach ($target in $targets) {
    $output = & bcdedit.exe /enum $target.Id 2>&1
    if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD ' + $target.Id + ': ' + ($output -join ' ')) }
    foreach ($element in $target.Elements) {
        $key = $target.Id + '|' + $element
        $value = Get-BcdElementValue $output $element
        $before[$key] = @{ Present = ($null -ne $value); Value = $value }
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
                if ($before[$key].Present) {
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
            $value = Get-BcdElementValue $output $element
            if ($null -ne $value -and $value -notin @('No', 'Off', '0', 'False')) { $actual = $true }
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
            $saved = $before[$key]
            try {
                if ($saved.Present) {
                    $result = & bcdedit.exe /set $target.Id $element ([string]$saved.Value) 2>&1
                    if ($LASTEXITCODE -ne 0) { throw ($result -join ' ') }
                }
                else {
                    $currentValue = Get-BcdElementValue $output $element
                    if ($null -ne $currentValue) {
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
            $saved = $before[$key]
            $restoredValue = Get-BcdElementValue $output $element
            if ($saved.Present) {
                if ($restoredValue -cne [string]$saved.Value) {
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
$elements = @('custom:16000069', 'nobootuxprogress')
$enabled = $false
foreach ($line in $globalOutput) {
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
                new[] { "custom:16000069" }));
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
        var value = enabled ? 1 : 0;
        var script = $@"
New-Item -Path '{path}' -Force -ErrorAction Stop | Out-Null
New-ItemProperty -Path '{path}' -Name VerboseStatus -PropertyType DWord -Value {value} -Force -ErrorAction Stop | Out-Null
$actual = (Get-ItemProperty -LiteralPath '{path}' -Name VerboseStatus -ErrorAction Stop).VerboseStatus
if ($actual -ne {value}) {{ throw 'Windows не подтвердила состояние подробных системных сообщений.' }}
";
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
            (@"SOFTWARE\Policies\Microsoft\Windows NT\CurrentVersion\Software Protection Platform", "NoGenTicket", 1),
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
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows NT\CurrentVersion\Software Protection Platform'; Name = 'NoGenTicket'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'AITEnable'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'AllowTelemetry'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisableEngine'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisableInventory'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisablePCA'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisableUAR'; Value = 1 }
)
$before = @{}
foreach ($item in $items) {
    $pathExists = Test-Path -LiteralPath $item.Path -ErrorAction Stop
    $key = if ($pathExists) { Get-Item -LiteralPath $item.Path -ErrorAction Stop } else { $null }
    $hasValue = $null -ne $key -and $key.GetValueNames() -contains $item.Name
    $keyName = $item.Path + '|' + $item.Name
    $before[$keyName] = @{
        Exists = $hasValue
        Value = if ($hasValue) { $key.GetValue($item.Name) } else { $null }
        Kind = if ($hasValue) { [string]$key.GetValueKind($item.Name) } else { $null }
    }
}
try {
    foreach ($item in $items) {
        New-Item -Path $item.Path -Force -ErrorAction Stop | Out-Null
        $value = if ($restricted) { $item.Value } else { 1 - $item.Value }
        New-ItemProperty -Path $item.Path -Name $item.Name -PropertyType DWord -Value $value -Force -ErrorAction Stop | Out-Null
    }

    foreach ($item in $items) {
        $key = Get-Item -LiteralPath $item.Path -ErrorAction Stop
        $value = if ($restricted) { $item.Value } else { 1 - $item.Value }
        if ($key.GetValueKind($item.Name) -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
            $key.GetValue($item.Name) -ne $value) {
            throw ('Windows не подтвердила DWORD-параметр телеметрии ' + $item.Name)
        }
    }
}
catch {
    $applyError = $_
    $rollbackErrors = @()
    foreach ($item in $items) {
        $keyName = $item.Path + '|' + $item.Name
        $saved = $before[$keyName]
        try {
            if ($saved.Exists) {
                New-Item -Path $item.Path -Force -ErrorAction Stop | Out-Null
                $key = Get-Item -LiteralPath $item.Path -ErrorAction Stop
                $kind = [Enum]::Parse([Microsoft.Win32.RegistryValueKind], [string]$saved.Kind)
                $key.SetValue($item.Name, $saved.Value, $kind)
            }
            elseif (Test-Path -LiteralPath $item.Path -ErrorAction Stop) {
                $key = Get-Item -LiteralPath $item.Path -ErrorAction Stop
                if ($key.GetValueNames() -contains $item.Name) {
                    Remove-ItemProperty -LiteralPath $item.Path -Name $item.Name -ErrorAction Stop
                }
            }
        }
        catch { $rollbackErrors += ($item.Name + ': ' + $_.Exception.Message) }
    }

    foreach ($item in $items) {
        $pathExists = Test-Path -LiteralPath $item.Path -ErrorAction Stop
        $key = if ($pathExists) { Get-Item -LiteralPath $item.Path -ErrorAction Stop } else { $null }
        $exists = $null -ne $key -and $key.GetValueNames() -contains $item.Name
        $saved = $before[$item.Path + '|' + $item.Name]
        if ($exists -ne $saved.Exists) {
            $rollbackErrors += ('Не подтверждено восстановление наличия ' + $item.Name)
        }
        elseif ($exists -and ($key.GetValue($item.Name) -ne $saved.Value -or
            [string]$key.GetValueKind($item.Name) -ne [string]$saved.Kind)) {
            $rollbackErrors += ('Не подтверждено восстановление значения или типа ' + $item.Name)
        }
    }

    if ($rollbackErrors.Count -gt 0) {
        throw ('Изменение телеметрии завершилось ошибкой: ' + $applyError.Exception.Message +
            '. Откат не подтверждён: ' + ($rollbackErrors -join '; '))
    }
    throw $applyError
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

        if (taskViewValue != widgetsValue || taskViewValue != chatValue)
            throw new InvalidOperationException("Кнопки представления задач, виджетов и чата настроены по-разному; единое состояние определить нельзя.");

        return Task.FromResult(taskViewValue == 0);
    }

    public async Task SetTaskViewAndWidgetsHiddenAsync(bool hidden)
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
        using var key = Registry.CurrentUser.CreateSubKey(path, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть настройки панели задач.");
        var value = hidden ? 0 : 1;
        SetRegistryValuesTransactionally(key, new Dictionary<string, (object Value, RegistryValueKind Kind)>
        {
            ["ShowTaskViewButton"] = (value, RegistryValueKind.DWord),
            ["TaskbarDa"] = (value, RegistryValueKind.DWord),
            ["TaskbarMn"] = (value, RegistryValueKind.DWord)
        });
        if (await GetTaskViewAndWidgetsHiddenAsync() != hidden)
            throw new InvalidOperationException("Windows не подтвердила единое состояние кнопок панели задач.");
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

    public async Task SetSearchAdsDisabledAsync(bool disabled)
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\SearchSettings";
        using var key = Registry.CurrentUser.CreateSubKey(path, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть настройки поиска Windows.");
        var expected = disabled ? 0 : 1;
        SetRegistryValuesTransactionally(key, new Dictionary<string, (object Value, RegistryValueKind Kind)>
        {
            ["IsDynamicSearchBoxEnabled"] = (expected, RegistryValueKind.DWord)
        });
        if (await GetSearchAdsDisabledAsync() != disabled)
            throw new InvalidOperationException("Windows не подтвердила состояние рекламы в поиске.");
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

    public async Task SetClipboardHistoryEnabledAsync(bool enabled)
    {
        const string path = @"Software\Microsoft\Clipboard";
        using var key = Registry.CurrentUser.CreateSubKey(path, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть настройки буфера обмена.");
        var expected = enabled ? 1 : 0;
        SetRegistryValuesTransactionally(key, new Dictionary<string, (object Value, RegistryValueKind Kind)>
        {
            ["EnableClipboardHistory"] = (expected, RegistryValueKind.DWord)
        });
        if (await GetClipboardHistoryEnabledAsync() != enabled)
            throw new InvalidOperationException("Windows не подтвердила состояние истории буфера обмена.");
    }

    public Task SetBingSearchDisabledAsync(bool disabled)
    {
        const string keyPath = @"HKCU:\Software\Policies\Microsoft\Windows\Explorer";
        var value = disabled ? 1 : 0;
        var script = $@"
$path = '{keyPath}'
$name = 'DisableSearchBoxSuggestions'
$pathExists = Test-Path -LiteralPath $path -ErrorAction Stop
$key = if ($pathExists) {{ Get-Item -LiteralPath $path -ErrorAction Stop }} else {{ $null }}
$exists = $null -ne $key -and $key.GetValueNames() -contains $name
$previous = if ($exists) {{ $key.GetValue($name) }} else {{ $null }}
$previousKind = if ($exists) {{ $key.GetValueKind($name) }} else {{ $null }}
if ($exists -and ($previousKind -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
    $previous -isnot [int] -or $previous -notin @(0, 1))) {{
    throw 'Невозможно безопасно изменить Bing Search: исходный параметр имеет неожиданный тип или значение.'
}}
try {{
    New-Item -Path $path -Force -ErrorAction Stop | Out-Null
    New-ItemProperty -Path $path -Name $name -PropertyType DWord -Value {value} -Force -ErrorAction Stop | Out-Null
    $actualKey = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($actualKey.GetValueKind($name) -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
        $actualKey.GetValue($name) -ne {value}) {{
        throw 'Windows не подтвердила состояние Bing Search.'
    }}
}}
catch {{
    $applyError = $_
    try {{
        if ($exists) {{
            New-Item -Path $path -Force -ErrorAction Stop | Out-Null
            New-ItemProperty -Path $path -Name $name -PropertyType $previousKind -Value $previous -Force -ErrorAction Stop | Out-Null
        }} elseif (Test-Path -LiteralPath $path -ErrorAction Stop) {{
            $rollbackKey = Get-Item -LiteralPath $path -ErrorAction Stop
            if ($rollbackKey.GetValueNames() -contains $name) {{
                Remove-ItemProperty -LiteralPath $path -Name $name -ErrorAction Stop
            }}
        }}
        $rollbackPathExists = Test-Path -LiteralPath $path -ErrorAction Stop
        $rollbackKey = if ($rollbackPathExists) {{ Get-Item -LiteralPath $path -ErrorAction Stop }} else {{ $null }}
        $rollbackExists = $null -ne $rollbackKey -and $rollbackKey.GetValueNames() -contains $name
        if ($rollbackExists -ne $exists -or ($exists -and (
            $rollbackKey.GetValueKind($name) -ne $previousKind -or $rollbackKey.GetValue($name) -ne $previous
        ))) {{
            throw 'Windows не подтвердила восстановление исходного параметра Bing Search.'
        }}
    }}
    catch {{
        throw ('Не удалось изменить Bing Search: ' + $applyError.Exception.Message +
            '. Откат не подтверждён: ' + $_.Exception.Message)
    }}
    throw $applyError
}}
";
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
        const string name = "AutoChkTimeOut";
        var value = enabled ? 60 : 8;
        var script = $@"
$path = '{path}'
$name = '{name}'
$pathExists = Test-Path -LiteralPath $path -ErrorAction Stop
$key = if ($pathExists) {{ Get-Item -LiteralPath $path -ErrorAction Stop }} else {{ $null }}
$exists = $null -ne $key -and $key.GetValueNames() -contains $name
$previous = if ($exists) {{ $key.GetValue($name) }} else {{ $null }}
$previousKind = if ($exists) {{ $key.GetValueKind($name) }} else {{ $null }}
if ($exists -and ($previousKind -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
    $previous -isnot [int] -or $previous -lt 0 -or $previous -gt 600)) {{
    throw 'Невозможно безопасно изменить AutoChkTimeOut: исходное значение имеет неожиданный тип или значение.'
}}
try {{
    New-Item -Path $path -Force -ErrorAction Stop | Out-Null
    New-ItemProperty -Path $path -Name $name -PropertyType DWord -Value {value} -Force -ErrorAction Stop | Out-Null
    $actualKey = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($actualKey.GetValueKind($name) -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
        $actualKey.GetValue($name) -ne {value}) {{
        throw 'Windows не подтвердила таймаут CHKDSK.'
    }}
}}
catch {{
    $applyError = $_
    try {{
        if ($exists) {{
            New-Item -Path $path -Force -ErrorAction Stop | Out-Null
            New-ItemProperty -Path $path -Name $name -PropertyType $previousKind -Value $previous -Force -ErrorAction Stop | Out-Null
        }} elseif (Test-Path -LiteralPath $path -ErrorAction Stop) {{
            $rollbackKey = Get-Item -LiteralPath $path -ErrorAction Stop
            if ($rollbackKey.GetValueNames() -contains $name) {{
                Remove-ItemProperty -LiteralPath $path -Name $name -ErrorAction Stop
            }}
        }}
        $rollbackPathExists = Test-Path -LiteralPath $path -ErrorAction Stop
        $rollbackKey = if ($rollbackPathExists) {{ Get-Item -LiteralPath $path -ErrorAction Stop }} else {{ $null }}
        $rollbackExists = $null -ne $rollbackKey -and $rollbackKey.GetValueNames() -contains $name
        if ($rollbackExists -ne $exists -or ($exists -and (
            $rollbackKey.GetValueKind($name) -ne $previousKind -or $rollbackKey.GetValue($name) -ne $previous
        ))) {{
            throw 'Windows не подтвердила восстановление исходного AutoChkTimeOut.'
        }}
    }}
    catch {{
        throw ('Не удалось изменить таймаут CHKDSK: ' + $applyError.Exception.Message +
            '. Откат не подтверждён: ' + $_.Exception.Message)
    }}
    throw $applyError
}}
";
        return RunElevatedPowerShellAsync(script);
    }

    public Task<bool> GetStickyKeysEnabledAsync()
    {
        var settings = new (string Path, string Enabled, string Disabled)[]
        {
            (@"Control Panel\Accessibility\StickyKeys", "510", "506"),
            (@"Control Panel\Accessibility\Keyboard Response", "126", "122"),
            (@"Control Panel\Accessibility\ToggleKeys", "62", "58")
        };

        var allEnabled = true;
        var allDisabled = true;
        foreach (var setting in settings)
        {
            using var key = Registry.CurrentUser.OpenSubKey(setting.Path, writable: false);
            var raw = key?.GetValue("Flags") as string;
            var value = string.IsNullOrWhiteSpace(raw) ? setting.Enabled : raw.Trim();
            if (value == setting.Enabled)
                allDisabled = false;
            else if (value == setting.Disabled)
                allEnabled = false;
            else
                throw new InvalidOperationException("Неизвестная конфигурация специальных возможностей клавиатуры в " + setting.Path + ".");

        }

        if (allEnabled) return Task.FromResult(true);
        if (allDisabled) return Task.FromResult(false);
        throw new InvalidOperationException("Параметры StickyKeys, ToggleKeys и Keyboard Response настроены неодинаково.");
    }

    public Task SetStickyKeysEnabledAsync(bool enabled)
    {
        var settings = new (string Path, string Value)[]
        {
            (@"Control Panel\Accessibility\StickyKeys", enabled ? "510" : "506"),
            (@"Control Panel\Accessibility\Keyboard Response", enabled ? "126" : "122"),
            (@"Control Panel\Accessibility\ToggleKeys", enabled ? "62" : "58")
        };

        var previous = new Dictionary<string, (bool Exists, object? Value, RegistryValueKind Kind)>(StringComparer.OrdinalIgnoreCase);
        foreach (var setting in settings)
        {
            using var key = Registry.CurrentUser.OpenSubKey(setting.Path, writable: false);
            var exists = key is not null && key.GetValueNames().Contains("Flags", StringComparer.OrdinalIgnoreCase);
            previous[setting.Path] = (exists,
                exists ? key!.GetValue("Flags", null, RegistryValueOptions.DoNotExpandEnvironmentNames) : null,
                exists ? key!.GetValueKind("Flags") : RegistryValueKind.String);
        }

        try
        {
            foreach (var setting in settings)
            {
                using var key = Registry.CurrentUser.CreateSubKey(setting.Path, writable: true)
                    ?? throw new InvalidOperationException("Не удалось открыть настройки специальных возможностей: " + setting.Path);
                key.SetValue("Flags", setting.Value, RegistryValueKind.String);
                if (!string.Equals(key.GetValue("Flags") as string, setting.Value, StringComparison.Ordinal))
                    throw new InvalidOperationException("Windows не подтвердила изменение Flags в " + setting.Path + ".");
            }
        }
        catch (Exception applyException)
        {
            try
            {
                foreach (var setting in settings)
                {
                    var saved = previous[setting.Path];
                    using var key = Registry.CurrentUser.CreateSubKey(setting.Path, writable: true)
                        ?? throw new InvalidOperationException("Не удалось восстановить " + setting.Path);
                    if (saved.Exists)
                        key.SetValue("Flags", saved.Value!, saved.Kind);
                    else
                        key.DeleteValue("Flags", throwOnMissingValue: false);
                }

                foreach (var setting in settings)
                {
                    var saved = previous[setting.Path];
                    using var key = Registry.CurrentUser.OpenSubKey(setting.Path, writable: false);
                    var exists = key is not null && key.GetValueNames().Contains("Flags", StringComparer.OrdinalIgnoreCase);
                    if (exists != saved.Exists ||
                        (exists && (key!.GetValueKind("Flags") != saved.Kind ||
                            !Equals(key.GetValue("Flags", null, RegistryValueOptions.DoNotExpandEnvironmentNames), saved.Value))))
                        throw new InvalidOperationException("Не подтверждено восстановление " + setting.Path + ".");
                }
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Не удалось изменить параметры специальных возможностей клавиатуры и подтвердить откат.",
                    applyException, rollbackException);
            }
            throw;
        }

        return Task.CompletedTask;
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

    public async Task SetHibernationEnabledAsync(bool enabled)
    {
        var previous = await GetHibernationEnabledAsync();
        if (previous == enabled)
            return;

        try
        {
            await RunElevatedPowerShellAsync(enabled
                ? "powercfg.exe /hibernate on"
                : "powercfg.exe /hibernate off");

            if (await GetHibernationEnabledAsync() != enabled)
                throw new InvalidOperationException("Windows не подтвердила изменение состояния гибернации.");
        }
        catch (Exception applyException)
        {
            try
            {
                await RunElevatedPowerShellAsync(previous
                    ? "powercfg.exe /hibernate on"
                    : "powercfg.exe /hibernate off");

                if (await GetHibernationEnabledAsync() != previous)
                    throw new InvalidOperationException("Windows не подтвердила восстановление исходного состояния гибернации.");
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Не удалось изменить состояние гибернации и подтвердить восстановление исходного состояния.",
                    applyException, rollbackException);
            }

            throw;
        }
    }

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

    private static void CleanTempDirectorySafely(string root)
    {
        root = Path.GetFullPath(root);
        if (!DirectoryExistsStrict(root))
            return;
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Каталог TEMP является точкой повторной обработки; очистка заблокирована: " + root);

        var pending = new Stack<string>();
        var directories = new List<string>();
        var failures = new List<string>();
        pending.Push(root);

        while (pending.Count > 0)
        {
            var current = pending.Pop();
            try
            {
                foreach (var file in Directory.EnumerateFiles(current, "*", SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        var attributes = File.GetAttributes(file);
                        if ((attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            failures.Add(Path.GetFileName(file) + ": точка повторной обработки пропущена");
                            continue;
                        }
                        if ((attributes & FileAttributes.ReadOnly) != 0)
                            File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
                        File.Delete(file);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        failures.Add(Path.GetFileName(file) + ": " + exception.Message);
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failures.Add(current + ": " + exception.Message);
            }

            try
            {
                foreach (var child in Directory.EnumerateDirectories(current, "*", SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0)
                        {
                            failures.Add(Path.GetFileName(child) + ": точка повторной обработки пропущена");
                            continue;
                        }
                        directories.Add(child);
                        pending.Push(child);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        failures.Add(Path.GetFileName(child) + ": " + exception.Message);
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failures.Add(current + ": " + exception.Message);
            }
        }

        foreach (var directory in directories.OrderByDescending(path => path.Length))
        {
            try { Directory.Delete(directory, recursive: false); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failures.Add(Path.GetFileName(directory) + ": " + exception.Message);
            }
        }

        if (failures.Count > 0)
            throw new IOException("Не удалось очистить часть каталога TEMP: " + string.Join("; ", failures.Take(5)));
    }

    public async Task CleanupUserTempAsync()
    {
        Exception? userTempError = null;
        try
        {
            await Task.Run(() => CleanTempDirectorySafely(Path.GetTempPath()));
        }
        catch (Exception exception)
        {
            userTempError = exception;
        }

        // Windows\Temp is shared by the operating system and normally requires elevation.
        Exception? windowsTempError = null;
        try
        {
            await RunElevatedPowerShellAsync(@"
$root = Join-Path $env:SystemRoot 'Temp'
$rootItem = $null
try { $rootItem = Get-Item -LiteralPath $root -Force -ErrorAction Stop }
catch [System.Management.Automation.ItemNotFoundException] { }
catch [System.IO.FileNotFoundException] { }
catch [System.IO.DirectoryNotFoundException] { }
if ($null -eq $rootItem) { return }
if (-not $rootItem.PSIsContainer) { throw 'Путь Windows Temp не является каталогом.' }
if (($rootItem.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
    throw 'Каталог Windows Temp является точкой повторной обработки; очистка заблокирована.'
}
$pending = [System.Collections.Generic.Stack[string]]::new()
$directories = [System.Collections.Generic.List[string]]::new()
$failures = [System.Collections.Generic.List[string]]::new()
$pending.Push($root)
while ($pending.Count -gt 0) {
    $current = $pending.Pop()
    try { $items = @(Get-ChildItem -LiteralPath $current -Force -ErrorAction Stop) }
    catch { $failures.Add(($current + ': ' + $_.Exception.Message)); continue }
    foreach ($item in $items) {
        if (($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
            $failures.Add(($item.FullName + ': точка повторной обработки пропущена'))
            continue
        }
        if ($item.PSIsContainer) {
            $directories.Add($item.FullName)
            $pending.Push($item.FullName)
        } else {
            try { Remove-Item -LiteralPath $item.FullName -Force -ErrorAction Stop }
            catch { $failures.Add(($item.FullName + ': ' + $_.Exception.Message)) }
        }
    }
}
foreach ($directory in @($directories | Sort-Object { $_.Length } -Descending)) {
    try { [System.IO.Directory]::Delete($directory, $false) }
    catch { $failures.Add(($directory + ': ' + $_.Exception.Message)) }
}
if ($failures.Count -gt 0) {
    $details = ($failures | Select-Object -First 5) -join '; '
    throw ('Не удалось очистить часть Windows Temp. Ошибок: ' + $failures.Count + '. ' + $details)
}
");
        }
        catch (Exception exception)
        {
            windowsTempError = exception;
        }

        if (userTempError is not null && windowsTempError is not null)
        {
            throw new InvalidOperationException(
                "Очистка TEMP завершилась с ошибками в пользовательском каталоге и Windows Temp. " +
                "Пользовательский TEMP: " + userTempError.Message + " Windows Temp: " + windowsTempError.Message,
                new AggregateException(userTempError, windowsTempError));
        }
        if (userTempError is not null)
            throw new InvalidOperationException("Не удалось полностью очистить пользовательский TEMP: " + userTempError.Message, userTempError);
        if (windowsTempError is not null)
            throw new InvalidOperationException("Не удалось полностью очистить Windows Temp: " + windowsTempError.Message, windowsTempError);
    }


    private static string PipCacheDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "pip", "Cache");

    private static string ThumbnailCacheDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Windows", "Explorer");

    private static bool FileExistsStrict(string file)
    {
        try
        {
            var attributes = File.GetAttributes(file);
            if ((attributes & FileAttributes.Directory) != 0)
                throw new IOException("Ожидался файл: " + file);
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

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

    private static Task<DirectorySizeSnapshot> GetDirectorySizeAsync(string directory, string searchPattern = "*") => Task.Run(() =>
    {
        FileAttributes rootAttributes;
        try
        {
            rootAttributes = File.GetAttributes(directory);
        }
        catch (FileNotFoundException) { return new DirectorySizeSnapshot(0, 0); }
        catch (DirectoryNotFoundException) { return new DirectorySizeSnapshot(0, 0); }
        catch (UnauthorizedAccessException) { return new DirectorySizeSnapshot(0, 1); }
        catch (IOException) { return new DirectorySizeSnapshot(0, 1); }

        if ((rootAttributes & FileAttributes.Directory) == 0)
            throw new IOException("Ожидался каталог для подсчёта размера: " + directory);
        if ((rootAttributes & FileAttributes.ReparsePoint) != 0)
            return new DirectorySizeSnapshot(0, 1);

        long total = 0;
        var skippedEntries = 0;
        var pending = new Stack<string>();
        pending.Push(directory);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            try
            {
                foreach (var file in Directory.EnumerateFiles(current, searchPattern, SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                        {
                            skippedEntries++;
                            continue;
                        }
                        total = checked(total + new FileInfo(file).Length);
                    }
                    catch (FileNotFoundException) { }
                    catch (DirectoryNotFoundException) { }
                    catch (UnauthorizedAccessException) { skippedEntries++; }
                    catch (IOException) { skippedEntries++; }
                }
            }
            catch (DirectoryNotFoundException) { }
            catch (UnauthorizedAccessException) { skippedEntries++; }
            catch (IOException) { skippedEntries++; }

            try
            {
                foreach (var child in Directory.EnumerateDirectories(current, "*", SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0)
                            pending.Push(child);
                        else
                            skippedEntries++;
                    }
                    catch (FileNotFoundException) { }
                    catch (DirectoryNotFoundException) { }
                    catch (UnauthorizedAccessException) { skippedEntries++; }
                    catch (IOException) { skippedEntries++; }
                }
            }
            catch (DirectoryNotFoundException) { }
            catch (UnauthorizedAccessException) { skippedEntries++; }
            catch (IOException) { skippedEntries++; }
        }

        return new DirectorySizeSnapshot(total, skippedEntries);
    });

    public Task<DirectorySizeSnapshot> GetPipCacheSizeAsync() => GetDirectorySizeAsync(PipCacheDirectory);

    public Task<DirectorySizeSnapshot> GetThumbnailCacheSizeAsync() => GetDirectorySizeAsync(ThumbnailCacheDirectory);

    private static Task CleanDirectoryContentsAsync(string directory, string searchPattern = "*") => Task.Run(() =>
    {
        if (!DirectoryExistsStrict(directory))
            return;
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Каталог кэша является точкой повторной обработки; очистка заблокирована.");

        var failures = new List<string>();
        var files = new List<string>();
        var directories = new List<string>();
        var pending = new Stack<string>();
        pending.Push(directory);

        while (pending.Count > 0)
        {
            var current = pending.Pop();
            try
            {
                foreach (var file in Directory.EnumerateFiles(current, searchPattern, SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0)
                            files.Add(file);
                        else
                            failures.Add(Path.GetFileName(file) + ": точка повторной обработки пропущена");
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        failures.Add(Path.GetFileName(file) + ": " + exception.Message);
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failures.Add(current + ": " + exception.Message);
            }

            try
            {
                foreach (var child in Directory.EnumerateDirectories(current, "*", SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0)
                            continue;
                        directories.Add(child);
                        pending.Push(child);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        failures.Add(Path.GetFileName(child) + ": " + exception.Message);
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failures.Add(current + ": " + exception.Message);
            }
        }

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
            foreach (var subdirectory in directories.OrderByDescending(path => path.Length))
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

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHQUERYRBINFO
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBin(string? rootPath, ref SHQUERYRBINFO info);

    public Task<long> GetRecycleBinSizeAsync() => Task.Run(() =>
    {
        var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
        var result = SHQueryRecycleBin(null, ref info);
        if (result < 0)
            Marshal.ThrowExceptionForHR(result);
        if (info.i64Size < 0)
            throw new InvalidOperationException("Windows вернула отрицательный размер корзины.");
        return info.i64Size;
    });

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

    public Task<DirectorySizeSnapshot> GetUserTempSizeAsync() =>
        GetDirectorySizeAsync(Path.GetFullPath(Path.GetTempPath()));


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
        return new UltimatePerformancePlanState(target.HasValue && active == target.Value, FileExistsStrict(UltimatePerformanceBackupPath));
    }

    public async Task EnableUltimatePerformancePlanAsync()
    {
        if (FileExistsStrict(UltimatePerformanceBackupPath)) throw new InvalidOperationException("Сначала восстановите предыдущую схему питания.");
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
        if (!FileExistsStrict(UltimatePerformanceBackupPath)) throw new InvalidOperationException("Резервная копия предыдущей схемы не найдена.");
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
        var value = (await RunElevatedPowerShellWithOutputAsync(script)).Trim();
        bool? enabled = value.Equals("Yes", StringComparison.OrdinalIgnoreCase) || value.Equals("true", StringComparison.OrdinalIgnoreCase) ? true :
            value.Equals("No", StringComparison.OrdinalIgnoreCase) || value.Equals("false", StringComparison.OrdinalIgnoreCase) ? false :
            value.Equals("Absent", StringComparison.OrdinalIgnoreCase) ? null :
            throw new InvalidOperationException("Не удалось распознать advancedoptions.");
        return new AdvancedBootOptionsState(enabled, FileExistsStrict(AdvancedBootOptionsBackupPath));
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
        var hadBackup = FileExistsStrict(AdvancedBootOptionsBackupPath);
        if (hadBackup)
        {
            var existingBackup = (await File.ReadAllTextAsync(AdvancedBootOptionsBackupPath)).Trim();
            if (existingBackup is not ("Absent" or "Yes" or "No" or "true" or "false"))
                throw new InvalidDataException("Резервная копия advancedoptions повреждена. Сначала проверьте её вручную; новая операция заблокирована.");
        }
        else
        {
            var directory = Path.GetDirectoryName(AdvancedBootOptionsBackupPath)!;
            Directory.CreateDirectory(directory);
            var temporaryPath = AdvancedBootOptionsBackupPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var originalValue = previous.Enabled switch { true => "Yes", false => "No", null => "Absent" };
                await File.WriteAllTextAsync(temporaryPath, originalValue);
                File.Move(temporaryPath, AdvancedBootOptionsBackupPath);
            }
            finally
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
        }

        try
        {
            await ApplyAdvancedBootValueAsync(enabled ? "Yes" : "No");
        }
        catch (Exception applyException)
        {
            try
            {
                var rollbackValue = previous.Enabled switch { true => "Yes", false => "No", null => "Absent" };
                await ApplyAdvancedBootValueAsync(rollbackValue);
                if (!hadBackup && FileExistsStrict(AdvancedBootOptionsBackupPath))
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
        if (!FileExistsStrict(AdvancedBootOptionsBackupPath)) throw new InvalidOperationException("Резервная копия advancedoptions не найдена.");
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
        if (numbers[0] is < 0 or > 100 || numbers[1] is < 0 or > 100 ||
            numbers.Skip(2).Any(value => value < 0))
            throw new InvalidOperationException("Windows вернула некорректные значения схемы электропитания.");

        return new WindowsPerformanceSnapshot(numbers[0], numbers[1], numbers[2], numbers[3],
            numbers[4], numbers[5], FileExistsStrict(PowerTimerBackupPath));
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
        if (acPercent is < 0 or > 100 || dcPercent is < 0 or > 100)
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
        if (!FileExistsStrict(PowerTimerBackupPath))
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
$ErrorActionPreference = 'Stop'
$gpedit = Join-Path $env:SystemRoot 'System32\gpedit.msc'
if (Test-Path -LiteralPath $gpedit -ErrorAction Stop) { return }
$packageRoot = Join-Path $env:SystemRoot 'servicing\Packages'
$extensions = @(Get-ChildItem -LiteralPath $packageRoot -Filter 'Microsoft-Windows-GroupPolicy-ClientExtensions-Package~3*.mum' -File -ErrorAction Stop)
$tools = @(Get-ChildItem -LiteralPath $packageRoot -Filter 'Microsoft-Windows-GroupPolicy-ClientTools-Package~3*.mum' -File -ErrorAction Stop)
$packages = @($extensions + $tools)
if ($packages.Count -eq 0) { throw 'В локальном хранилище Windows не найдены пакеты редактора групповой политики.' }

$before = @(Get-WindowsPackage -Online -ErrorAction Stop | Where-Object {
    ($_.PackageName -like 'Microsoft-Windows-GroupPolicy-ClientExtensions-Package~3*' -or
     $_.PackageName -like 'Microsoft-Windows-GroupPolicy-ClientTools-Package~3*') -and
    $_.PackageState -in @('Installed','InstallPending')
} | Select-Object -ExpandProperty PackageName)
$restartRequired = $false
$installedThisRun = @()
try {
    foreach ($item in $packages) {
        # DISM can reject an already-installed package as not applicable; do not reinstall it.
        if ($before -contains $item.BaseName) { continue }
        & dism.exe /Online /Add-Package ('/PackagePath:' + $item.FullName) /NoRestart
        $code = $LASTEXITCODE
        if ($code -eq 0) {
            $installedThisRun += $item.BaseName
        } elseif ($code -eq 3010) {
            $installedThisRun += $item.BaseName
            $restartRequired = $true
        } else {
            throw ('DISM не смог установить пакет ' + $item.Name + '. Код: ' + $code)
        }
    }
    $after = @(Get-WindowsPackage -Online -ErrorAction Stop | Where-Object {
        ($_.PackageName -like 'Microsoft-Windows-GroupPolicy-ClientExtensions-Package~3*' -or
         $_.PackageName -like 'Microsoft-Windows-GroupPolicy-ClientTools-Package~3*') -and
        $_.PackageState -in @('Installed','InstallPending')
    })
    $newPackages = @($after | Where-Object { $before -notcontains $_.PackageName })
    if ($newPackages.Count -eq 0 -and -not (Test-Path -LiteralPath $gpedit -ErrorAction Stop)) {
        throw 'DISM не установил пакеты редактора групповой политики.'
    }
    if ($restartRequired -or @($newPackages | Where-Object PackageState -eq 'InstallPending').Count -gt 0) { exit 3010 }
    if (-not (Test-Path -LiteralPath $gpedit -ErrorAction Stop)) { throw 'После установки gpedit.msc не появился.' }
}
catch {
    $installError = $_.Exception.Message
    $rollbackFailures = @()
    try {
        $current = @(Get-WindowsPackage -Online -ErrorAction Stop | Where-Object {
            ($_.PackageName -like 'Microsoft-Windows-GroupPolicy-ClientExtensions-Package~3*' -or
             $_.PackageName -like 'Microsoft-Windows-GroupPolicy-ClientTools-Package~3*') -and
            $_.PackageState -in @('Installed','InstallPending')
        })
        foreach ($package in $current) {
            if ($before -contains $package.PackageName) { continue }
            & dism.exe /Online /Remove-Package ('/PackageName:' + $package.PackageName) /NoRestart
            $removeCode = $LASTEXITCODE
            if ($removeCode -notin @(0,3010)) {
                $rollbackFailures += ($package.PackageName + ' (код ' + $removeCode + ')')
            }
        }
        $remaining = @(Get-WindowsPackage -Online -ErrorAction Stop | Where-Object {
            ($_.PackageName -like 'Microsoft-Windows-GroupPolicy-ClientExtensions-Package~3*' -or
             $_.PackageName -like 'Microsoft-Windows-GroupPolicy-ClientTools-Package~3*') -and
            $_.PackageState -in @('Installed','InstallPending') -and
            $before -notcontains $_.PackageName
        })
        foreach ($package in $remaining) {
            if ($rollbackFailures -notcontains $package.PackageName) { $rollbackFailures += $package.PackageName }
        }
    }
    catch {
        $rollbackFailures += ('Проверка отката: ' + $_.Exception.Message)
    }
    if ($rollbackFailures.Count -gt 0) {
        throw ($installError + ' Автоматический откат не завершён; требуется ручная проверка пакетов: ' + ($rollbackFailures -join '; '))
    }
    throw ('Установка Group Policy Editor отменена; новые пакеты удалены, исходные пакеты сохранены. Причина: ' + $installError)
}
");

    public Task<bool> GetNetFx3EnabledAsync()
    {
        using var searcher = new ManagementObjectSearcher(
            "SELECT InstallState FROM Win32_OptionalFeature WHERE Name='NetFx3'");
        using var features = searcher.Get();
        foreach (ManagementObject feature in features)
        {
            using (feature)
                return Task.FromResult(Convert.ToInt32(feature["InstallState"] ?? 0) == 1);
        }

        return Task.FromResult(false);
    }

    public Task<bool> IsGroupPolicyEditorInstalledAsync()
    {
        var path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "System32", "gpedit.msc");
        return Task.FromResult(File.Exists(path));
    }

    public Task<string> GetPowerShellMachineExecutionPolicyAsync()
    {
        using var key = Registry.LocalMachine.OpenSubKey(
            @"SOFTWARE\Microsoft\PowerShell\1\ShellIds\Microsoft.PowerShell", writable: false);
        var policy = key?.GetValue("ExecutionPolicy")?.ToString();
        return Task.FromResult(string.IsNullOrWhiteSpace(policy) ? "Не задана" : policy);
    }

    public Task<bool> GetXboxDvrDisabledAsync()
    {
        static bool IsDwordZero(RegistryKey? key, string name) =>
            key?.GetValue(name) is int value && value == 0 &&
            key.GetValueKind(name) == RegistryValueKind.DWord;

        using var gameConfig = Registry.CurrentUser.OpenSubKey(@"System\GameConfigStore", writable: false);
        using var gameDvr = Registry.CurrentUser.OpenSubKey(
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR", writable: false);
        using var policy = Registry.LocalMachine.OpenSubKey(
            @"SOFTWARE\Policies\Microsoft\Windows\GameDVR", writable: false);
        return Task.FromResult(
            IsDwordZero(gameConfig, "GameDVR_Enabled") &&
            IsDwordZero(gameDvr, "AppCaptureEnabled") &&
            IsDwordZero(policy, "AllowGameDVR"));
    }

    public Task<bool> IsPhotoViewerRegisteredAsync()
    {
        const string expectedCommand = @"%SystemRoot%\System32\rundll32.exe ""%ProgramFiles%\Windows Photo Viewer\PhotoViewer.dll"", ImageView_Fullscreen %1";
        using var applicationKey = Registry.LocalMachine.OpenSubKey(
            @"SOFTWARE\Classes\Applications\photoviewer.dll\shell\open", writable: false);
        if (applicationKey is null ||
            !applicationKey.GetValueNames().Contains("MuiVerb", StringComparer.OrdinalIgnoreCase) ||
            applicationKey.GetValueKind("MuiVerb") != RegistryValueKind.String ||
            !string.Equals(applicationKey.GetValue("MuiVerb") as string, "@photoviewer.dll,-3043", StringComparison.Ordinal))
        {
            return Task.FromResult(false);
        }

        using var commandKey = Registry.LocalMachine.OpenSubKey(
            @"SOFTWARE\Classes\Applications\photoviewer.dll\shell\open\command", writable: false);
        if (commandKey is null ||
            !commandKey.GetValueNames().Contains(string.Empty) ||
            commandKey.GetValueKind(string.Empty) != RegistryValueKind.ExpandString ||
            !string.Equals(
                commandKey.GetValue(string.Empty, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string,
                expectedCommand,
                StringComparison.Ordinal))
        {
            return Task.FromResult(false);
        }

        using var associations = Registry.LocalMachine.OpenSubKey(
            @"SOFTWARE\Microsoft\Windows Photo Viewer\Capabilities\FileAssociations", writable: false);
        if (associations is null)
            return Task.FromResult(false);

        var extensions = new[] { ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".tif", ".tiff" };
        var registered = extensions.All(extension =>
            associations.GetValueNames().Contains(extension, StringComparer.OrdinalIgnoreCase) &&
            associations.GetValueKind(extension) == RegistryValueKind.String &&
            string.Equals(associations.GetValue(extension) as string, "PhotoViewer.FileAssoc.Tiff", StringComparison.Ordinal));
        return Task.FromResult(registered);
    }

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
if ($result.RestartNeeded -eq $true -or $state -eq 'EnablePending') { exit 3010 }
if ($state -ne 'Enabled') { throw ('DirectPlay не включён. Состояние: ' + $state) }
");

    public Task InstallNetFx3Async() => RunElevatedPowerShellAsync(@"
$result = Enable-WindowsOptionalFeature -Online -FeatureName NetFx3 -All -NoRestart -ErrorAction Stop
$state = [string](Get-WindowsOptionalFeature -Online -FeatureName NetFx3 -ErrorAction Stop).State
if ($result.RestartNeeded -eq $true -or $state -eq 'EnablePending') { exit 3010 }
if ($state -ne 'Enabled') { throw ('.NET Framework 3.5 не включён. Состояние: ' + $state) }
");

    public Task EnablePhotoViewerAsync() => RunElevatedPowerShellAsync(@"
$ErrorActionPreference = 'Stop'
$targets = @(
    @{ Path = 'HKLM:\SOFTWARE\Classes\Applications\photoviewer.dll\shell\open'; Name = 'MuiVerb' },
    @{ Path = 'HKLM:\SOFTWARE\Classes\Applications\photoviewer.dll\shell\open\command'; Name = '' }
)
$base = 'HKLM:\SOFTWARE\Microsoft\Windows Photo Viewer\Capabilities\FileAssociations'
$extensions = @('.jpg','.jpeg','.png','.bmp','.gif','.tif','.tiff')
foreach ($extension in $extensions) { $targets += @{ Path = $base; Name = $extension } }

function Get-KeySnapshot([string]$path) {
    $key = Get-Item -LiteralPath $path -ErrorAction SilentlyContinue
    if ($null -eq $key) { return @{ Path = $path; Exists = $false } }
    return @{ Path = $path; Exists = $true }
}
function Get-ValueSnapshot([string]$path, [string]$name) {
    $key = Get-Item -LiteralPath $path -ErrorAction SilentlyContinue
    if ($null -eq $key -or $key.GetValueNames() -notcontains $name) {
        return @{ Path = $path; Name = $name; Exists = $false; Value = $null; Kind = $null }
    }
    return @{
        Path = $path; Name = $name; Exists = $true
        Value = $key.GetValue($name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
        Kind = [string]$key.GetValueKind($name)
    }
}
$keyPaths = @()
foreach ($targetPath in @($targets.Path | Select-Object -Unique)) {
    $segments = $targetPath.Substring(6).Split([char]'\')
    $currentPath = 'HKLM:'
    foreach ($segment in $segments) {
        $currentPath += '\' + $segment
        $keyPaths += $currentPath
    }
}
$keyPaths = @($keyPaths | Select-Object -Unique)
$keySnapshots = @($keyPaths | ForEach-Object { Get-KeySnapshot $_ })
$valueSnapshots = @($targets | ForEach-Object { Get-ValueSnapshot $_.Path $_.Name })
try {
    $applicationKey = 'HKLM:\SOFTWARE\Classes\Applications\photoviewer.dll\shell\open'
    $commandKey = Join-Path $applicationKey 'command'
    New-Item -Path $applicationKey -Force -ErrorAction Stop | Out-Null
    New-ItemProperty -LiteralPath $applicationKey -Name 'MuiVerb' -Value '@photoviewer.dll,-3043' -PropertyType String -Force -ErrorAction Stop | Out-Null
    New-Item -Path $commandKey -Force -ErrorAction Stop | Out-Null
    $command = '%SystemRoot%\System32\rundll32.exe ""%ProgramFiles%\Windows Photo Viewer\PhotoViewer.dll"", ImageView_Fullscreen %1'
    $commandRegistryKey = Get-Item -LiteralPath $commandKey -ErrorAction Stop
    $commandRegistryKey.SetValue('', $command, [Microsoft.Win32.RegistryValueKind]::ExpandString)
    $actualCommand = $commandRegistryKey.GetValue('', $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
    if ($actualCommand -ne $command -or $commandRegistryKey.GetValueKind('') -ne [Microsoft.Win32.RegistryValueKind]::ExpandString) {
        throw 'Не удалось зарегистрировать команду запуска Windows Photo Viewer.'
    }

    New-Item -Path $base -Force -ErrorAction Stop | Out-Null
    foreach ($extension in $extensions) {
        New-ItemProperty -LiteralPath $base -Name $extension -Value 'PhotoViewer.FileAssoc.Tiff' -PropertyType String -Force -ErrorAction Stop | Out-Null
    }
    $associationKey = Get-Item -LiteralPath $base -ErrorAction Stop
    foreach ($extension in $extensions) {
        if ($associationKey.GetValue($extension) -ne 'PhotoViewer.FileAssoc.Tiff' -or
            $associationKey.GetValueKind($extension) -ne [Microsoft.Win32.RegistryValueKind]::String) {
            throw ('Не удалось подтвердить регистрацию расширения ' + $extension)
        }
    }
}
catch {
    $applyError = $_.Exception.Message
    try {
        foreach ($snapshot in $valueSnapshots) {
            $key = Get-Item -LiteralPath $snapshot.Path -ErrorAction SilentlyContinue
            if ($snapshot.Exists) {
                New-Item -Path $snapshot.Path -Force -ErrorAction Stop | Out-Null
                $key = Get-Item -LiteralPath $snapshot.Path -ErrorAction Stop
                $key.SetValue($snapshot.Name, $snapshot.Value, [Microsoft.Win32.RegistryValueKind]::Parse([Microsoft.Win32.RegistryValueKind], $snapshot.Kind))
            } elseif ($null -ne $key -and $key.GetValueNames() -contains $snapshot.Name) {
                $key.DeleteValue($snapshot.Name, $false)
            }
        }
        foreach ($snapshot in @($keySnapshots | Sort-Object { $_.Path.Length } -Descending)) {
            if (-not $snapshot.Exists) {
                $key = Get-Item -LiteralPath $snapshot.Path -ErrorAction SilentlyContinue
                if ($null -ne $key -and $key.SubKeyCount -eq 0 -and $key.ValueCount -eq 0) {
                    Remove-Item -LiteralPath $snapshot.Path -Force -ErrorAction Stop
                }
            }
        }
        foreach ($snapshot in $valueSnapshots) {
            $key = Get-Item -LiteralPath $snapshot.Path -ErrorAction SilentlyContinue
            $exists = $null -ne $key -and $key.GetValueNames() -contains $snapshot.Name
            if ($exists -ne [bool]$snapshot.Exists) { throw ('Не восстановлено наличие параметра ' + $snapshot.Path + '\' + $snapshot.Name) }
            if ($snapshot.Exists) {
                if ($key.GetValueKind($snapshot.Name) -ne [Microsoft.Win32.RegistryValueKind]::Parse([Microsoft.Win32.RegistryValueKind], $snapshot.Kind) -or
                    $key.GetValue($snapshot.Name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames) -ne $snapshot.Value) {
                    throw ('Не восстановлено исходное значение ' + $snapshot.Path + '\' + $snapshot.Name)
                }
            }
        }
    }
    catch {
        throw ($applyError + ' Откат Windows Photo Viewer не подтверждён: ' + $_.Exception.Message)
    }
    throw ('Регистрация Windows Photo Viewer отменена; исходные параметры восстановлены. Причина: ' + $applyError)
}
");

    public Task EnablePowerShellScriptsAsync() => RunElevatedPowerShellAsync(@"
$path = 'HKLM:\SOFTWARE\Microsoft\PowerShell\1\ShellIds\Microsoft.PowerShell'
$keyExisted = Test-Path -LiteralPath $path -ErrorAction Stop
$key = if ($keyExisted) { Get-Item -LiteralPath $path -ErrorAction Stop } else { $null }
$exists = $null -ne $key -and $key.GetValueNames() -contains 'ExecutionPolicy'
$previousValue = $null
$previousKind = $null
if ($exists) {
    $previousValue = $key.GetValue('ExecutionPolicy', $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
    $previousKind = $key.GetValueKind('ExecutionPolicy')
}
try {
    Set-ExecutionPolicy -Scope LocalMachine -ExecutionPolicy RemoteSigned -Force -ErrorAction Stop
    $machinePolicy = Get-ExecutionPolicy -Scope LocalMachine
    $effectivePolicy = Get-ExecutionPolicy
    if ($machinePolicy -ne 'RemoteSigned') {
        throw ('Не удалось установить машинную ExecutionPolicy. Текущее значение: ' + $machinePolicy)
    }
    if ($effectivePolicy -notin @('RemoteSigned', 'Unrestricted', 'Bypass')) {
        throw ('Политика MachinePolicy/UserPolicy более высокого приоритета блокирует запуск сценариев. Эффективная политика: ' + $effectivePolicy)
    }
}
catch {
    $applyError = $_.Exception.Message
    try {
        $restoreKey = if (Test-Path -LiteralPath $path -ErrorAction Stop) { Get-Item -LiteralPath $path -ErrorAction Stop } else { $null }
        if ($exists) {
            New-Item -Path $path -Force -ErrorAction Stop | Out-Null
            $restoreKey = Get-Item -LiteralPath $path -ErrorAction Stop
            $restoreKey.SetValue('ExecutionPolicy', $previousValue, $previousKind)
        } elseif ($null -ne $restoreKey -and $restoreKey.GetValueNames() -contains 'ExecutionPolicy') {
            Remove-ItemProperty -LiteralPath $path -Name 'ExecutionPolicy' -ErrorAction Stop
        }
        $verifyKey = if (Test-Path -LiteralPath $path -ErrorAction Stop) { Get-Item -LiteralPath $path -ErrorAction Stop } else { $null }
        $verifyExists = $null -ne $verifyKey -and $verifyKey.GetValueNames() -contains 'ExecutionPolicy'
        if ($verifyExists -ne [bool]$exists) { throw 'Не совпадает наличие исходного ExecutionPolicy.' }
        if ($exists -and ($verifyKey.GetValueKind('ExecutionPolicy') -ne $previousKind -or
            $verifyKey.GetValue('ExecutionPolicy', $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames) -ne $previousValue)) {
            throw 'Исходный ExecutionPolicy не восстановлен точно.'
        }
        if (-not $keyExisted -and $null -ne $verifyKey -and $verifyKey.ValueCount -eq 0 -and $verifyKey.SubKeyCount -eq 0) {
            Remove-Item -LiteralPath $path -Force -ErrorAction Stop
        }
    }
    catch {
        throw ($applyError + ' Откат машинной ExecutionPolicy не подтверждён: ' + $_.Exception.Message)
    }
    throw ('ExecutionPolicy не изменена: исходное состояние восстановлено. Причина: ' + $applyError)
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

            var existsAfter = key.GetValueNames().Contains(valueName, StringComparer.OrdinalIgnoreCase);
            if (existsAfter != previous.Exists ||
                (previous.Exists && (key.GetValue(valueName) is not object restoredValue ||
                    !Equals(restoredValue, previous.Value) || key.GetValueKind(valueName) != previous.Kind)))
            {
                throw new InvalidOperationException("Windows не подтвердила восстановление " + valueName + ".");
            }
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
$gameConfigKey = Get-Item -LiteralPath $gameConfig -ErrorAction Stop
$gameDvrKey = Get-Item -LiteralPath $gameDvr -ErrorAction Stop
$a = $gameConfigKey.GetValue('GameDVR_Enabled')
$b = $gameDvrKey.GetValue('AppCaptureEnabled')
if ($gameConfigKey.GetValueKind('GameDVR_Enabled') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
    $gameDvrKey.GetValueKind('AppCaptureEnabled') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
    $a -ne 0 -or $b -ne 0) {
    throw 'Windows не подтвердила отключение Game DVR для текущего пользователя.'
}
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

    public bool HasHyperVForceDisableBackup() => FileExistsStrict(HyperVForceDisableBackupPath);

    public async Task ForceDisableHyperVAsync()
    {
        EnsureVbsBackupDoesNotConflict("изменить hypervisorlaunchtype через отдельную операцию Hyper-V");

        if (FileExistsStrict(HyperVForceDisableBackupPath))
            throw new InvalidOperationException("Исходное значение BCD уже сохранено. Сначала восстановите его.");

        var backupPath = HyperVForceDisableBackupPath.Replace("'", "''");
        var script = "$backupPath = '" + backupPath + @"'
if (Test-Path -LiteralPath $backupPath) { throw 'Резервная копия BCD уже существует.' }
$deviceGuard = Get-CimInstance -Namespace 'root\Microsoft\Windows\DeviceGuard' -ClassName Win32_DeviceGuard -ErrorAction Stop
if ($null -eq $deviceGuard) { throw 'Не удалось определить состояние VBS перед изменением BCD.' }
$localGuardPath = 'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard'
$policyGuardPath = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\DeviceGuard'
$localGuard = if (Test-Path -LiteralPath $localGuardPath -ErrorAction Stop) { Get-Item -LiteralPath $localGuardPath -ErrorAction Stop } else { $null }
$policyGuard = if (Test-Path -LiteralPath $policyGuardPath -ErrorAction Stop) { Get-Item -LiteralPath $policyGuardPath -ErrorAction Stop } else { $null }
$vbsConfigured = ($null -ne $localGuard -and $localGuard.GetValueNames() -contains 'EnableVirtualizationBasedSecurity' -and $localGuard.GetValue('EnableVirtualizationBasedSecurity') -eq 1) -or
    ($null -ne $policyGuard -and $policyGuard.GetValueNames() -contains 'EnableVirtualizationBasedSecurity' -and $policyGuard.GetValue('EnableVirtualizationBasedSecurity') -eq 1)
$lsaPath = 'HKLM:\SYSTEM\CurrentControlSet\Control\Lsa'
$lsaKey = if (Test-Path -LiteralPath $lsaPath -ErrorAction Stop) { Get-Item -LiteralPath $lsaPath -ErrorAction Stop } else { $null }
$lsaValue = if ($null -ne $lsaKey -and $lsaKey.GetValueNames() -contains 'LsaCfgFlags') { $lsaKey.GetValue('LsaCfgFlags') } else { 0 }
$credentialGuardConfigured = $lsaValue -in @(1, 2) -or ($null -ne $policyGuard -and $policyGuard.GetValueNames() -contains 'LsaCfgFlags' -and $policyGuard.GetValue('LsaCfgFlags') -in @(1, 2))
$hvciPath = 'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity'
$hvciKey = if (Test-Path -LiteralPath $hvciPath -ErrorAction Stop) { Get-Item -LiteralPath $hvciPath -ErrorAction Stop } else { $null }
$hvciConfigured = $null -ne $hvciKey -and $hvciKey.GetValueNames() -contains 'Enabled' -and $hvciKey.GetValue('Enabled') -in @(1, 2)
$hvciPolicyConfigured = $null -ne $policyGuard -and $policyGuard.GetValueNames() -contains 'HypervisorEnforcedCodeIntegrity' -and $policyGuard.GetValue('HypervisorEnforcedCodeIntegrity') -in @(1, 2)
if ($vbsConfigured -or $hvciConfigured -or $hvciPolicyConfigured -or [int]$deviceGuard.VirtualizationBasedSecurityStatus -gt 0 -or $credentialGuardConfigured) {
    throw 'Нельзя принудительно отключить запуск гипервизора, пока VBS, целостность памяти или Credential Guard настроены/активны. Сначала используйте штатное управление защитой и восстановите её резервную копию.'
}
$bcdBeforeOutput = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD до изменения: ' + ($bcdBeforeOutput -join ' ')) }
$bcdBeforeText = $bcdBeforeOutput -join [Environment]::NewLine
$bcdBeforeMatch = [regex]::Match($bcdBeforeText, '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
$bcdHadExplicitValue = $bcdBeforeMatch.Success
$bcdPreviousValue = if ($bcdHadExplicitValue) { $bcdBeforeMatch.Groups[1].Value } else { $null }
if ($bcdHadExplicitValue -and $bcdPreviousValue -notin @('Auto', 'Off')) {
    throw ('Невозможно безопасно сохранить неизвестное значение hypervisorlaunchtype: ' + $bcdPreviousValue)
}
$document = [pscustomobject]@{
    BcdHadExplicitValue = $bcdHadExplicitValue
    BcdPreviousValue = $bcdPreviousValue
}
New-Item -ItemType Directory -Path (Split-Path -Parent $backupPath) -Force -ErrorAction Stop | Out-Null
$backupJson = ConvertTo-Json -InputObject $document -Depth 3 -ErrorAction Stop
$tempBackupPath = $backupPath + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
try {
    [IO.File]::WriteAllText($tempBackupPath, $backupJson, [Text.UTF8Encoding]::new($false))
    Move-Item -LiteralPath $tempBackupPath -Destination $backupPath -ErrorAction Stop
}
finally {
    if (Test-Path -LiteralPath $tempBackupPath) {
        Remove-Item -LiteralPath $tempBackupPath -Force -ErrorAction SilentlyContinue
    }
}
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
        if (!FileExistsStrict(HyperVForceDisableBackupPath))
            throw new InvalidOperationException("Резервная копия BCD не найдена после изменения.");
    }

    public async Task RestoreHyperVStartupAsync()
    {
        EnsureBackupRestoreOrder(
            HyperVForceDisableBackupPath,
            VbsConfigurationBackupPath,
            "принудительного изменения BCD",
            "VBS");

        if (!FileExistsStrict(HyperVForceDisableBackupPath))
        {
            EnsureVbsBackupDoesNotConflict("сбросить hypervisorlaunchtype");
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
$backupProperties = @($document.PSObject.Properties.Name | Sort-Object)
if ($backupProperties.Count -ne 2 -or $backupProperties[0] -ne 'BcdHadExplicitValue' -or $backupProperties[1] -ne 'BcdPreviousValue' -or
    $document.BcdHadExplicitValue -isnot [bool] -or
    ($document.BcdHadExplicitValue -and $document.BcdPreviousValue -isnot [string]) -or
    (-not $document.BcdHadExplicitValue -and $null -ne $document.BcdPreviousValue)) {
    throw 'Резервная копия Hyper-V/BCD имеет неверную структуру. Она сохранена без изменений.'
}
if ($document.BcdHadExplicitValue -and [string]$document.BcdPreviousValue -notin @('Auto', 'Off')) {
    throw 'Резервная копия Hyper-V/BCD содержит неизвестное значение hypervisorlaunchtype. Она сохранена без изменений.'
}
if ($document.PSObject.Properties.Name -contains 'FeatureState' -and [string]$document.FeatureState -notin @('Enabled', 'Disabled', 'DisabledWithPayloadRemoved')) {
    throw 'Резервная копия Hyper-V содержит неизвестное состояние компонента. Она сохранена без изменений.'
}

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
        if (FileExistsStrict(HyperVForceDisableBackupPath))
            throw new InvalidOperationException("Резервная копия BCD не удалена после восстановления.");
    }

    public Task CleanupWinSxsResetBaseAsync() => RunElevatedPowerShellAsync(
        "dism.exe /Online /Cleanup-Image /StartComponentCleanup /ResetBase");

    private static string PagingFileBackupPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "paging-file-backup.json");

    public bool HasPagingFileBackup => FileExistsStrict(PagingFileBackupPath);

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
$backupJson = $backup | ConvertTo-Json -Depth 5 -ErrorAction Stop
$tempBackupPath = $backupPath + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
try {
    [IO.File]::WriteAllText($tempBackupPath, $backupJson, [Text.UTF8Encoding]::new($false))
    Move-Item -LiteralPath $tempBackupPath -Destination $backupPath -ErrorAction Stop
}
finally {
    if (Test-Path -LiteralPath $tempBackupPath) {
        Remove-Item -LiteralPath $tempBackupPath -Force -ErrorAction SilentlyContinue
    }
}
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
        foreach ($expected in @($backup.Settings)) {
            $actual = @($restoredSettings | Where-Object { $_.Name -eq $expected.Name })
            if ($actual.Count -ne 1 -or $actual[0].InitialSize -ne $expected.InitialSize -or $actual[0].MaximumSize -ne $expected.MaximumSize) {
                throw ('Проверка отката не подтвердила исходный файл подкачки: ' + $expected.Name)
            }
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
$backupProperties = @($backup.PSObject.Properties.Name | Sort-Object)
if ($backupProperties.Count -ne 2 -or $backupProperties[0] -ne 'AutomaticManagedPagefile' -or $backupProperties[1] -ne 'Settings' -or
    $backup.AutomaticManagedPagefile -isnot [bool] -or $null -eq $backup.Settings) {
    throw 'Резервная копия файла подкачки имеет недопустимую структуру. Системные настройки не изменены.'
}
$validatedSettings = @()
$seenPageFiles = @{}
foreach ($item in @($backup.Settings)) {
    $itemProperties = @($item.PSObject.Properties.Name | Sort-Object)
    if ($itemProperties.Count -ne 3 -or $itemProperties[0] -ne 'InitialSize' -or $itemProperties[1] -ne 'MaximumSize' -or $itemProperties[2] -ne 'Name' -or
        [string]::IsNullOrWhiteSpace([string]$item.Name) -or
        [string]$item.InitialSize -notmatch '^[0-9]+$' -or [string]$item.MaximumSize -notmatch '^[0-9]+$') {
        throw 'Резервная копия содержит некорректную запись файла подкачки. Системные настройки не изменены.'
    }
    $initialSize = [uint64]$item.InitialSize
    $maximumSize = [uint64]$item.MaximumSize
    if ($initialSize -gt [uint32]::MaxValue -or $maximumSize -gt [uint32]::MaxValue -or $maximumSize -lt $initialSize) {
        throw 'Размеры файла подкачки в резервной копии выходят за допустимые пределы.'
    }
    $pageFileName = [string]$item.Name
    if ($seenPageFiles.ContainsKey($pageFileName)) {
        throw 'Резервная копия содержит повторяющиеся пути файлов подкачки.'
    }
    $seenPageFiles[$pageFileName] = $true
    $validatedSettings += [pscustomobject]@{
        Name = $pageFileName
        InitialSize = [uint32]$initialSize
        MaximumSize = [uint32]$maximumSize
    }
}
$backup.Settings = @($validatedSettings)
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
        foreach ($expected in @($currentSnapshot.Settings)) {
            $actual = @($rollbackVerifySettings | Where-Object { $_.Name -eq $expected.Name })
            if ($actual.Count -ne 1 -or $actual[0].InitialSize -ne $expected.InitialSize -or $actual[0].MaximumSize -ne $expected.MaximumSize) {
                throw ('Проверка отката не подтвердила исходный файл подкачки: ' + $expected.Name)
            }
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
if ($hadValue -and $previous -notin @('Yes', 'No')) { throw ('Неизвестное исходное значение bootlog: ' + $previous) }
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
$originalBytes = [IO.File]::ReadAllBytes($path)
$originalHash = [BitConverter]::ToString(([Security.Cryptography.SHA256]::Create()).ComputeHash($originalBytes)).Replace('-', '')
$lines = [System.Collections.Generic.List[string]]::new()
[IO.File]::ReadAllLines($path) | ForEach-Object { $lines.Add($_) }
$begin = '" + begin + @"'
$end = '" + end + @"'
if ($lines.Contains($begin) -or $lines.Contains($end)) { throw 'Этот домен уже имеет блокировку Assistant.' }
$lines.Add($begin)
$lines.Add('0.0.0.0 " + domain + @"')
$lines.Add('::1 " + domain + @"')
$lines.Add($end)
$tempPath = Join-Path ([IO.Path]::GetDirectoryName($path)) ([IO.Path]::GetRandomFileName())
try {
    [IO.File]::WriteAllLines($tempPath, $lines, [Text.UTF8Encoding]::new($false))
    $currentHash = [BitConverter]::ToString(([Security.Cryptography.SHA256]::Create()).ComputeHash([IO.File]::ReadAllBytes($path))).Replace('-', '')
    if ($currentHash -cne $originalHash) { throw 'Файл hosts изменился параллельно. Изменения отменены.' }
    [IO.File]::Replace($tempPath, $path, $null)
}
finally {
    if ([IO.File]::Exists($tempPath)) { [IO.File]::Delete($tempPath) }
}
$verify = [IO.File]::ReadAllLines($path)
if ($verify -notcontains $begin -or $verify -notcontains $end -or
    $verify -notcontains '0.0.0.0 " + domain + @"' -or $verify -notcontains '::1 " + domain + @"') {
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
$originalBytes = [IO.File]::ReadAllBytes($path)
$originalHash = [BitConverter]::ToString(([Security.Cryptography.SHA256]::Create()).ComputeHash($originalBytes)).Replace('-', '')
$lines = [System.Collections.Generic.List[string]]::new()
[IO.File]::ReadAllLines($path) | ForEach-Object { $lines.Add($_) }
$start = $lines.IndexOf('" + begin + @"')
$finish = $lines.IndexOf('" + end + @"')
if ($start -lt 0 -or $finish -le $start) { throw 'Управляемая Assistant блокировка этого домена не найдена.' }
if ($lines.LastIndexOf('" + begin + @"') -ne $start -or $lines.LastIndexOf('" + end + @"') -ne $finish) {
    throw 'Найдены неоднозначные маркеры. Файл hosts не изменён.'
}
$lines.RemoveRange($start, $finish - $start + 1)
$tempPath = Join-Path ([IO.Path]::GetDirectoryName($path)) ([IO.Path]::GetRandomFileName())
try {
    [IO.File]::WriteAllLines($tempPath, $lines, [Text.UTF8Encoding]::new($false))
    $currentHash = [BitConverter]::ToString(([Security.Cryptography.SHA256]::Create()).ComputeHash([IO.File]::ReadAllBytes($path))).Replace('-', '')
    if ($currentHash -cne $originalHash) { throw 'Файл hosts изменился параллельно. Изменения отменены.' }
    [IO.File]::Replace($tempPath, $path, $null)
}
finally {
    if ([IO.File]::Exists($tempPath)) { [IO.File]::Delete($tempPath) }
}
$verify = [IO.File]::ReadAllLines($path)
if ($verify -contains '" + begin + @"' -or $verify -contains '" + end + @"') {
    throw 'Удаление блокировки не прошло проверку hosts-файла.'
}
";
        return RunElevatedPowerShellAsync(script);
    }


    private static IReadOnlyList<string> ParseDomainList(string domainsText)
    {
        if (string.IsNullOrWhiteSpace(domainsText))
            throw new ArgumentException("Введите хотя бы один домен.", nameof(domainsText));

        var domains = domainsText
            .Split(new[] { '\r', '\n', ',' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(value => value.Trim())
            .Where(value => value.Length > 0)
            .Select(value =>
            {
                var normalized = Regex.Replace(value, @"^https?://", string.Empty, RegexOptions.IgnoreCase);
                return normalized.Split('/')[0].Trim().TrimEnd('.');
            })
            .Select(value => value.ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (domains.Length == 0)
            throw new ArgumentException("Введите хотя бы один домен.", nameof(domainsText));
        foreach (var domain in domains)
            ValidateDomainName(domain);
        return domains;
    }

    private static string ToPowerShellStringArray(IEnumerable<string> values) =>
        "@(" + string.Join(", ", values.Select(value => "'" + value.Replace("'", "''") + "'")) + ")";

    public Task BlockDomainsAsync(string domainsText)
    {
        var domains = ParseDomainList(domainsText);
        var script = "$domains = " + ToPowerShellStringArray(domains) + Environment.NewLine + @"
$path = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
if (-not [IO.File]::Exists($path)) { throw 'Файл hosts не найден.' }
$originalBytes = [IO.File]::ReadAllBytes($path)
function Get-BytesHash([byte[]]$bytes) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-', '') }
    finally { $sha.Dispose() }
}
$originalHash = Get-BytesHash $originalBytes
$lines = [System.Collections.Generic.List[string]]::new()
[IO.File]::ReadAllLines($path) | ForEach-Object { $lines.Add($_) }
$added = 0
foreach ($domain in $domains) {
    $begin = '# Assistant BEGIN ' + $domain
    $end = '# Assistant END ' + $domain
    $startCount = @($lines | Where-Object { $_ -ceq $begin }).Count
    $endCount = @($lines | Where-Object { $_ -ceq $end }).Count
    if ($startCount -eq 1 -and $endCount -eq 1) {
        $start = $lines.IndexOf($begin)
        $finish = $lines.IndexOf($end)
        if ($finish -le $start) { throw ('Повреждены маркеры блокировки домена ' + $domain + '.') }
        if (($finish - $start) -ne 3 -or
            $lines[$start + 1] -cne ('0.0.0.0 ' + $domain) -or
            $lines[$start + 2] -cne ('::1 ' + $domain)) {
            throw ('Содержимое блока домена ' + $domain + ' изменено вручную. Файл hosts не изменён.')
        }
        continue
    }
    if ($startCount -ne 0 -or $endCount -ne 0) {
        throw ('Найдены неоднозначные маркеры домена ' + $domain + '. Файл hosts не изменён.')
    }
    $lines.Add($begin)
    $lines.Add('0.0.0.0 ' + $domain)
    $lines.Add('::1 ' + $domain)
    $lines.Add($end)
    $added++
}
if ($added -gt 0) {
    $tempPath = Join-Path ([IO.Path]::GetDirectoryName($path)) ([IO.Path]::GetRandomFileName())
    try {
        [IO.File]::WriteAllLines($tempPath, $lines, [Text.UTF8Encoding]::new($false))
        if ((Get-BytesHash ([IO.File]::ReadAllBytes($path))) -cne $originalHash) {
            throw 'Файл hosts изменился параллельно. Изменения отменены.'
        }
        [IO.File]::Replace($tempPath, $path, $null)
    }
    finally {
        if ([IO.File]::Exists($tempPath)) { [IO.File]::Delete($tempPath) }
    }
}
foreach ($domain in $domains) {
    $begin = '# Assistant BEGIN ' + $domain
    $end = '# Assistant END ' + $domain
    $verify = [IO.File]::ReadAllLines($path)
    if (@($verify | Where-Object { $_ -ceq $begin }).Count -ne 1 -or
        @($verify | Where-Object { $_ -ceq $end }).Count -ne 1 -or
        $verify -notcontains ('0.0.0.0 ' + $domain) -or $verify -notcontains ('::1 ' + $domain)) {
        throw ('Блокировка домена ' + $domain + ' не прошла проверку hosts-файла.')
    }
}
";

        return RunElevatedPowerShellAsync(script);
    }

    public Task UnblockDomainsAsync(string domainsText)
    {
        var domains = ParseDomainList(domainsText);
        var script = "$domains = " + ToPowerShellStringArray(domains) + Environment.NewLine + @"
$path = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
if (-not [IO.File]::Exists($path)) { throw 'Файл hosts не найден.' }
$originalBytes = [IO.File]::ReadAllBytes($path)
function Get-BytesHash([byte[]]$bytes) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-', '') }
    finally { $sha.Dispose() }
}
$originalHash = Get-BytesHash $originalBytes
$lines = [System.Collections.Generic.List[string]]::new()
[IO.File]::ReadAllLines($path) | ForEach-Object { $lines.Add($_) }
$removed = 0
foreach ($domain in $domains) {
    $begin = '# Assistant BEGIN ' + $domain
    $end = '# Assistant END ' + $domain
    $start = $lines.IndexOf($begin)
    $finish = $lines.IndexOf($end)
    if ($start -lt 0 -and $finish -lt 0) { continue }
    if ($start -lt 0 -or $finish -le $start -or
        $lines.LastIndexOf($begin) -ne $start -or $lines.LastIndexOf($end) -ne $finish) {
        throw ('Найдены повреждённые или неоднозначные маркеры домена ' + $domain + '. Файл hosts не изменён.')
    }
    if (($finish - $start) -ne 3 -or
        $lines[$start + 1] -cne ('0.0.0.0 ' + $domain) -or
        $lines[$start + 2] -cne ('::1 ' + $domain)) {
        throw ('Содержимое блока домена ' + $domain + ' изменено вручную. Файл hosts не изменён.')
    }
    $lines.RemoveRange($start, $finish - $start + 1)
    $removed++
}
if ($removed -eq 0) { throw 'В hosts не найдены управляемые Assistant блокировки из указанного списка.' }
$tempPath = Join-Path ([IO.Path]::GetDirectoryName($path)) ([IO.Path]::GetRandomFileName())
try {
    [IO.File]::WriteAllLines($tempPath, $lines, [Text.UTF8Encoding]::new($false))
    if ((Get-BytesHash ([IO.File]::ReadAllBytes($path))) -cne $originalHash) {
        throw 'Файл hosts изменился параллельно. Изменения отменены.'
    }
    [IO.File]::Replace($tempPath, $path, $null)
}
finally {
    if ([IO.File]::Exists($tempPath)) { [IO.File]::Delete($tempPath) }
}
$verify = [IO.File]::ReadAllLines($path)
foreach ($domain in $domains) {
    if ($verify -contains ('# Assistant BEGIN ' + $domain) -or
        $verify -contains ('# Assistant END ' + $domain)) {
        throw ('Удаление блокировки домена ' + $domain + ' не прошло проверку.')
    }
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
        "searchhost.exe", "applicationframehost.exe", "fontdrvhost.exe", "spoolsv.exe",
        "dllhost.exe", "ctfmon.exe", "searchindexer.exe", "msbuild.exe",
        "crossdeviceservice.exe", "bioenrollmenthost.exe", "searchapp.exe", "wpfsurface.exe",
        "phoneexperiencehost.exe", "textinputhost.exe", "lockapp.exe", "shellhost.exe",
        "systemsettings.exe", "crossdeviceresume.exe", "searchui.exe", "gamebar.exe",
        "xboxgamebarwidgets.exe", "xboxpcappft.exe", "icloudservices.exe", "widgets.exe",
        "xboxgamebarspotify.exe", "backgroundtaskhost.exe", "perfwatson2.exe", "onedrive.exe",
        "onedrive.sync.service.exe", "igcctray.exe", "igcc.exe", "microsoft.cmdpal.ui.exe",
        "wwahost.exe", "onedrive.setup.exe", "rtkuwp.exe", "msedge.exe", "msedgewebview2.exe",
        "nvcontainer.exe", "snippingtool.exe", "softlandingtask.exe", "unsecapp.exe",
        "gameinputredistservice.exe", "accuserps.exe", "useroobebroker.exe", "smartscreen.exe",
        "nvsphelper64.exe", "acerhardwareservice.exe", "rtkauduservice64.exe",
        "acersyshardwareservice.exe", "openrgb.exe", "widgetservice.exe",
        "applemobiledeviceprocess.exe", "aqauserps.exe", "windowspackagemanagerserver.exe",
        "dataexchangehost.exe", "inputpersonalization.exe", "bootcamp.exe", "settingsynchost.exe",
        "igfxtray.exe", "igfxhk.exe", "securityhealthsystray.exe", "filecoauth.exe",
        "storedesktopextension.exe", "vm3dservice.exe", "rundll32.exe", "searchprotocolhost.exe",
        "backgroundtransferhost.exe", "systemsettingsadminflows.exe", "rstrui.exe", "control.exe",
        "taskhostw.exe", "wmiprvse.exe", "audiodg.exe", "wudfhost.exe", "werfault.exe",
        "msmpeng.exe", "nissrv.exe", "securityhealthservice.exe", "radeonsoftware.exe",
        "amdrsserv.exe", "cncmd.exe", "wavessyssvc64.exe", "maxxaudio.exe", "xgamehelper.exe",
        "comppkgsrv.exe", "onedrivestandaloneupdater.exe", "gamebarftserver.exe",
        "appactions.exe", "systemsettingsbroker.exe", "vscodium.exe"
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

                    // Session 0 hosts Windows services. Keep those processes protected even
                    // when their executable name is not in the explicit critical-process list.
                    var canTerminate = processId > 4 &&
                        processId != Environment.ProcessId &&
                        sessionId > 0 &&
                        !TaskManagerProtectedProcessNames.Contains(name) &&
                        !IsCriticalSystemProcess(process);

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

        int sessionId;
        try
        {
            sessionId = process.SessionId;
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
        {
            throw new InvalidOperationException("Не удалось подтвердить сеанс выбранного процесса. Завершение заблокировано.", exception);
        }

        if (sessionId <= 0)
            throw new InvalidOperationException("Процессы сеанса 0 (службы Windows) защищены от завершения.");

        if (TaskManagerProtectedProcessNames.Contains(currentProcessName) || IsCriticalSystemProcess(process))
            throw new InvalidOperationException("Этот системный или критический процесс защищён от завершения.");

        process.Kill(entireProcessTree: false);
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));

        if (!process.HasExited)
            throw new InvalidOperationException("Windows не подтвердила завершение процесса.");
    }

    public Task RemoveUwpAppAsync(string packageName) => RemoveUwpAppsAsync(new[] { packageName });

    public Task RemoveUwpAppsAsync(IEnumerable<string> packageNames)
    {
        ArgumentNullException.ThrowIfNull(packageNames);
        var names = packageNames
            .Select(name => name?.Trim() ?? string.Empty)
            .Where(name => name.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (names.Length == 0)
            throw new ArgumentException("Выберите хотя бы один установленный UWP-пакет.", nameof(packageNames));
        foreach (var name in names)
        {
            if (!Regex.IsMatch(name, "^[A-Za-z0-9._-]+$"))
                throw new ArgumentException("Некорректное имя UWP-пакета: " + name, nameof(packageNames));
        }

        var script = "$names = " + ToPowerShellStringArray(names) + Environment.NewLine + @"
$removed = [System.Collections.Generic.List[string]]::new()
$failures = [System.Collections.Generic.List[string]]::new()
foreach ($name in $names) {
    try {
        $packages = @(Get-AppxPackage -Name $name -ErrorAction Stop |
            Where-Object { $_.Name -eq $name })
        if ($packages.Count -eq 0) {
            throw 'Пакет не найден для текущего пользователя.'
        }
        foreach ($package in $packages) {
            Remove-AppxPackage -Package $package.PackageFullName -ErrorAction Stop
        }
        $remaining = @(Get-AppxPackage -Name $name -ErrorAction Stop |
            Where-Object { $_.Name -eq $name })
        if ($remaining.Count -gt 0) {
            throw ('После удаления осталось экземпляров: ' + $remaining.Count)
        }
        $removed.Add($name)
    }
    catch {
        $failures.Add($name + ': ' + $_.Exception.Message)
    }
}
if ($failures.Count -gt 0) {
    $details = ($failures | Select-Object -First 8) -join '; '
    throw ('Удалено ' + $removed.Count + ' из ' + $names.Count + ' пакетов. Ошибки: ' + $details)
}";
        // Run in the interactive user's context. Do not elevate: an elevated prompt can switch
        // HKCU and AppX registration to another administrator account.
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
        catch (Exception exception)
        {
            throw new InvalidOperationException("Не удалось полностью проверить расположение клиента OneDrive.", exception);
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
        script = "$ErrorActionPreference = 'Stop'; try { $captured = & { " + script +
            " }; $captured | Out-File -LiteralPath '" + escapedOutputPath + "' -Encoding Unicode -Force } " +
            "catch { $failure = ($_ | Out-String).Trim(); [System.IO.File]::WriteAllText('" + escapedOutputPath +
            "', $failure, [System.Text.Encoding]::Unicode); exit 1 }";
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
            var capturedOutput = File.Exists(outputPath)
                ? await File.ReadAllTextAsync(outputPath, Encoding.Unicode)
                : string.Empty;
            if (process.ExitCode != 0)
            {
                var details = string.IsNullOrWhiteSpace(capturedOutput)
                    ? "Повышенный PowerShell не вернул описание ошибки."
                    : capturedOutput.Trim();
                throw new InvalidOperationException($"Операция завершилась с кодом {process.ExitCode}: {details}");
            }
            if (!File.Exists(outputPath))
                throw new InvalidOperationException("Повышенный PowerShell завершился без выходных данных.");

            return capturedOutput;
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

    public bool HasEdgeUpdateDisableBackup() => FileExistsStrict(EdgeUpdateDisableBackupPath);

    public async Task DisableEdgeUpdatesAsync()
    {
        if (FileExistsStrict(EdgeUpdateDisableBackupPath))
            throw new InvalidOperationException("Исходные параметры обновлений Edge уже сохранены. Сначала восстановите их.");

        var backupPath = EdgeUpdateDisableBackupPath.Replace("'", "''");
        var script = "$backupPath = '" + backupPath + @"'
if (Test-Path -LiteralPath $backupPath) { throw 'Резервная копия обновлений Edge уже существует.' }
$serviceNames = @('edgeupdate', 'edgeupdatem')
$services = @()
foreach ($name in $serviceNames) {
    $service = Get-CimInstance Win32_Service -Filter (""Name='"" + $name + ""'"") -ErrorAction Stop
    if ($null -eq $service) { continue }
    if ($service.State -notin @('Running', 'Stopped')) {
        throw ('Служба обновлений Edge ' + $name + ' меняет состояние: ' + $service.State + '.')
    }
    if ($service.StartMode -notin @('Auto', 'Manual', 'Disabled')) {
        throw ('Неподдерживаемый режим запуска службы Edge ' + $name + ': ' + $service.StartMode + '.')
    }
    $serviceKey = 'HKLM:\SYSTEM\CurrentControlSet\Services\' + $name
    $registry = Get-Item -LiteralPath $serviceKey -ErrorAction Stop
    $serviceValueNames = $registry.GetValueNames()
    $startExists = $serviceValueNames -contains 'Start'
    $delayedExists = $serviceValueNames -contains 'DelayedAutoStart'
    $startValue = $null
    $delayed = $null
    if ($startExists) {
        if ($registry.GetValueKind('Start') -ne [Microsoft.Win32.RegistryValueKind]::DWord) {
            throw ('Невозможно безопасно сохранить Start службы Edge ' + $name + ': ожидается DWORD.')
        }
        $startValue = $registry.GetValue('Start')
        if ($startValue -isnot [int] -or $startValue -notin @(0, 1, 2, 3, 4)) {
            throw ('Неизвестное значение Start службы Edge ' + $name + '.')
        }
    }
    if ($delayedExists) {
        if ($registry.GetValueKind('DelayedAutoStart') -ne [Microsoft.Win32.RegistryValueKind]::DWord) {
            throw ('Невозможно безопасно сохранить DelayedAutoStart службы Edge ' + $name + ': ожидается DWORD.')
        }
        $delayed = $registry.GetValue('DelayedAutoStart')
        if ($delayed -isnot [int] -or $delayed -notin @(0, 1)) {
            throw ('Неизвестное значение DelayedAutoStart службы Edge ' + $name + '.')
        }
    }
    if ($startExists) {
        $expectedStartValue = switch ([string]$service.StartMode) {
            'Auto' { 2 }
            'Manual' { 3 }
            'Disabled' { 4 }
            default { throw ('Неподдерживаемый режим запуска службы Edge ' + $name + '.') }
        }
        if ($startValue -ne $expectedStartValue) {
            throw ('Состояние службы Edge ' + $name + ' противоречиво: CIM StartMode=' +
                $service.StartMode + ', реестровый Start=' + $startValue + '.')
        }
    }
    if ($delayedExists -and $delayed -eq 1 -and $service.StartMode -ne 'Auto') {
        throw ('Служба Edge ' + $name + ' имеет DelayedAutoStart=1 при режиме запуска ' + $service.StartMode + '.')
    }
    $services += [pscustomobject]@{
        Name = $name
        StartMode = [string]$service.StartMode
        State = [string]$service.State
        StartExists = $startExists
        StartValue = $startValue
        DelayedAutoStartExists = $delayedExists
        DelayedAutoStart = $delayed
    }
}
$tasks = @()
$allScheduledTasks = @(Get-ScheduledTask -ErrorAction Stop)
foreach ($name in @('MicrosoftEdgeUpdateTaskMachineCore', 'MicrosoftEdgeUpdateTaskMachineUA')) {
    $task = $allScheduledTasks | Where-Object {
        $_.TaskPath -eq '\' -and $_.TaskName -eq $name
    } | Select-Object -First 1
    if ($null -ne $task) {
        $tasks += [pscustomobject]@{
            TaskPath = [string]$task.TaskPath
            TaskName = [string]$task.TaskName
            Enabled = ([string]$task.State -ne 'Disabled')
        }
    }
}
$targets = @(
    @{ Path = 'HKLM:\SOFTWARE\Microsoft\EdgeUpdate'; Name = 'DoNotUpdateToEdgeWithChromium' },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\EdgeUpdate'; Name = 'InstallDefault' },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\EdgeUpdate'; Name = 'UpdateDefault' }
)
$registry = @()
foreach ($target in $targets) {
    $key = if (Test-Path -LiteralPath $target.Path -ErrorAction Stop) {
        Get-Item -LiteralPath $target.Path -ErrorAction Stop
    } else {
        $null
    }
    $exists = $null -ne $key -and $key.GetValueNames() -contains $target.Name
    $value = 0
    $kind = 'DWord'
    if ($exists) {
        $kind = [string]$key.GetValueKind($target.Name)
        if ($kind -ne 'DWord') {
            throw ('Невозможно безопасно сохранить политику обновлений Edge ' + $target.Name + ': ожидается DWORD, обнаружен ' + $kind + '.')
        }
        $value = $key.GetValue($target.Name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
        if ($value -isnot [int]) {
            throw ('Невозможно безопасно сохранить значение политики обновлений Edge ' + $target.Name + '.')
        }
    }
    $registry += [pscustomobject]@{
        Path = $target.Path
        Name = $target.Name
        Exists = $exists
        Value = $value
        Kind = $kind
    }
}
$document = [pscustomobject]@{
    Services = @($services)
    Tasks = @($tasks)
    Registry = @($registry)
    RegistryKeys = @(
        [pscustomobject]@{ Path = 'HKLM:\SOFTWARE\Policies'; Exists = (Test-Path -LiteralPath 'HKLM:\SOFTWARE\Policies' -ErrorAction Stop) },
        [pscustomobject]@{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft'; Exists = (Test-Path -LiteralPath 'HKLM:\SOFTWARE\Policies\Microsoft' -ErrorAction Stop) },
        [pscustomobject]@{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\EdgeUpdate'; Exists = (Test-Path -LiteralPath 'HKLM:\SOFTWARE\Policies\Microsoft\EdgeUpdate' -ErrorAction Stop) },
        [pscustomobject]@{ Path = 'HKLM:\SOFTWARE\Microsoft\EdgeUpdate'; Exists = (Test-Path -LiteralPath 'HKLM:\SOFTWARE\Microsoft\EdgeUpdate' -ErrorAction Stop) }
    )
}
New-Item -ItemType Directory -Path (Split-Path -Parent $backupPath) -Force -ErrorAction Stop | Out-Null
$temporaryBackupPath = $backupPath + '.tmp'
try {
    ConvertTo-Json -InputObject $document -Depth 6 -ErrorAction Stop |
        Set-Content -LiteralPath $temporaryBackupPath -Encoding UTF8 -ErrorAction Stop
    Move-Item -LiteralPath $temporaryBackupPath -Destination $backupPath -ErrorAction Stop
} catch {
    Remove-Item -LiteralPath $temporaryBackupPath -Force -ErrorAction SilentlyContinue
    throw
}
foreach ($target in $targets) {
    New-Item -Path $target.Path -Force -ErrorAction Stop | Out-Null
}
New-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\EdgeUpdate' -Name 'DoNotUpdateToEdgeWithChromium' -PropertyType DWord -Value 1 -Force -ErrorAction Stop | Out-Null
New-ItemProperty -Path 'HKLM:\SOFTWARE\Policies\Microsoft\EdgeUpdate' -Name 'InstallDefault' -PropertyType DWord -Value 0 -Force -ErrorAction Stop | Out-Null
New-ItemProperty -Path 'HKLM:\SOFTWARE\Policies\Microsoft\EdgeUpdate' -Name 'UpdateDefault' -PropertyType DWord -Value 0 -Force -ErrorAction Stop | Out-Null
foreach ($entry in $document.Services) {
    $service = Get-CimInstance Win32_Service -Filter (""Name='"" + $entry.Name + ""'"") -ErrorAction Stop
    if ($service.State -ne 'Stopped') { Stop-Service -Name $entry.Name -ErrorAction Stop }
    Set-Service -Name $entry.Name -StartupType Disabled -ErrorAction Stop
}
foreach ($entry in $document.Tasks) {
    if ($entry.Enabled) {
        Disable-ScheduledTask -TaskName $entry.TaskName -TaskPath $entry.TaskPath -ErrorAction Stop | Out-Null
    }
}
foreach ($entry in $document.Services) {
    $service = Get-CimInstance Win32_Service -Filter (""Name='"" + $entry.Name + ""'"") -ErrorAction Stop
    if ($service.State -ne 'Stopped' -or $service.StartMode -ne 'Disabled') {
        throw ('Windows не подтвердила отключение службы ' + $entry.Name + '.')
    }
}
foreach ($entry in $document.Tasks) {
    $task = Get-ScheduledTask -TaskName $entry.TaskName -TaskPath $entry.TaskPath -ErrorAction Stop
    if ([string]$task.State -ne 'Disabled') { throw ('Windows не подтвердила отключение задачи ' + $entry.TaskName + '.') }
}
$edge = Get-Item -LiteralPath 'HKLM:\SOFTWARE\Microsoft\EdgeUpdate' -ErrorAction Stop
$policy = Get-Item -LiteralPath 'HKLM:\SOFTWARE\Policies\Microsoft\EdgeUpdate' -ErrorAction Stop
if ($edge.GetValueKind('DoNotUpdateToEdgeWithChromium') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
    $edge.GetValue('DoNotUpdateToEdgeWithChromium') -isnot [int] -or
    $edge.GetValue('DoNotUpdateToEdgeWithChromium') -ne 1 -or
    $policy.GetValueKind('InstallDefault') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
    $policy.GetValue('InstallDefault') -isnot [int] -or
    $policy.GetValue('InstallDefault') -ne 0 -or
    $policy.GetValueKind('UpdateDefault') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
    $policy.GetValue('UpdateDefault') -isnot [int] -or
    $policy.GetValue('UpdateDefault') -ne 0) {
    throw 'Windows не подтвердила типы и значения политик отключения обновлений Edge.'
}
";
        try
        {
            await RunElevatedPowerShellAsync(script);
            if (!FileExistsStrict(EdgeUpdateDisableBackupPath))
                throw new InvalidOperationException("Резервная копия обновлений Edge не найдена после применения.");
        }
        catch (Exception applyException)
        {
            try
            {
                if (FileExistsStrict(EdgeUpdateDisableBackupPath))
                    await RestoreEdgeUpdatesAsync();
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException("Не удалось отключить обновления Edge и подтвердить восстановление исходных параметров. Резервная копия сохранена.", applyException, rollbackException);
            }
            throw;
        }
    }

    public async Task RestoreEdgeUpdatesAsync()
    {
        if (!FileExistsStrict(EdgeUpdateDisableBackupPath))
            throw new InvalidOperationException("Резервная копия обновлений Edge не найдена.");
        var backupPath = EdgeUpdateDisableBackupPath.Replace("'", "''");
        var script = "$backupPath = '" + backupPath + @"'
$document = Get-Content -LiteralPath $backupPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
foreach ($entry in $document.Registry) {
    if ($entry.Exists) {
        New-Item -Path $entry.Path -Force -ErrorAction Stop | Out-Null
        New-ItemProperty -Path $entry.Path -Name $entry.Name -PropertyType $entry.Kind -Value $entry.Value -Force -ErrorAction Stop | Out-Null
    } elseif (Test-Path -LiteralPath $entry.Path -ErrorAction Stop) {
        Remove-ItemProperty -LiteralPath $entry.Path -Name $entry.Name -ErrorAction SilentlyContinue
    }
}
foreach ($entry in $document.Services) {
    $service = Get-CimInstance Win32_Service -Filter (""Name='"" + $entry.Name + ""'"") -ErrorAction Stop
    if ($null -eq $service) { throw ('Служба Edge ' + $entry.Name + ' не найдена при восстановлении.') }
    if ([string]$service.StartMode -ne [string]$entry.StartMode) {
        $startupType = switch ([string]$entry.StartMode) {
            'Auto' { 'Automatic' }
            'Manual' { 'Manual' }
            'Disabled' { 'Disabled' }
            default { throw ('Неизвестный режим запуска службы Edge ' + $entry.Name) }
        }
        Set-Service -Name $entry.Name -StartupType $startupType -ErrorAction Stop
    }
    $serviceKey = 'HKLM:\SYSTEM\CurrentControlSet\Services\' + $entry.Name
    $currentRegistry = Get-Item -LiteralPath $serviceKey -ErrorAction Stop
    $serviceValueNames = $currentRegistry.GetValueNames()
    $startExists = if ($null -ne $entry.PSObject.Properties['StartExists']) { [bool]$entry.StartExists } else { $null -ne $entry.StartValue }
    $delayedExists = if ($null -ne $entry.PSObject.Properties['DelayedAutoStartExists']) { [bool]$entry.DelayedAutoStartExists } else { $null -ne $entry.DelayedAutoStart }
    if ($startExists) {
        if (-not ($serviceValueNames -contains 'Start') -or
            $currentRegistry.GetValueKind('Start') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
            $currentRegistry.GetValue('Start') -isnot [int] -or
            $currentRegistry.GetValue('Start') -ne [int]$entry.StartValue) {
            New-ItemProperty -LiteralPath $serviceKey -Name Start -PropertyType DWord -Value ([int]$entry.StartValue) -Force -ErrorAction Stop | Out-Null
            $currentRegistry = Get-Item -LiteralPath $serviceKey -ErrorAction Stop
            if ($currentRegistry.GetValueKind('Start') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
                $currentRegistry.GetValue('Start') -isnot [int] -or
                $currentRegistry.GetValue('Start') -ne [int]$entry.StartValue) {
                throw ('Не удалось восстановить тип и значение Start службы Edge ' + $entry.Name + '.')
            }
        }
    } elseif ($serviceValueNames -contains 'Start') {
        Remove-ItemProperty -LiteralPath $serviceKey -Name Start -ErrorAction Stop
    }
    if ($delayedExists) {
        if (-not ($serviceValueNames -contains 'DelayedAutoStart') -or
            $currentRegistry.GetValueKind('DelayedAutoStart') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
            $currentRegistry.GetValue('DelayedAutoStart') -isnot [int] -or
            $currentRegistry.GetValue('DelayedAutoStart') -ne [int]$entry.DelayedAutoStart) {
            New-ItemProperty -LiteralPath $serviceKey -Name DelayedAutoStart -PropertyType DWord -Value ([int]$entry.DelayedAutoStart) -Force -ErrorAction Stop | Out-Null
            $currentRegistry = Get-Item -LiteralPath $serviceKey -ErrorAction Stop
            if ($currentRegistry.GetValueKind('DelayedAutoStart') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
                $currentRegistry.GetValue('DelayedAutoStart') -isnot [int] -or
                $currentRegistry.GetValue('DelayedAutoStart') -ne [int]$entry.DelayedAutoStart) {
                throw ('Не удалось восстановить тип и значение DelayedAutoStart службы Edge ' + $entry.Name + '.')
            }
        }
    } elseif ($serviceValueNames -contains 'DelayedAutoStart') {
        Remove-ItemProperty -LiteralPath $serviceKey -Name DelayedAutoStart -ErrorAction Stop
    }
}
foreach ($entry in $document.Services) {
    $service = Get-CimInstance Win32_Service -Filter (""Name='"" + $entry.Name + ""'"") -ErrorAction Stop
    if ($entry.State -eq 'Running' -and $service.State -ne 'Running') {
        Start-Service -Name $entry.Name -ErrorAction Stop
    } elseif ($entry.State -eq 'Stopped' -and $service.State -ne 'Stopped') {
        Stop-Service -Name $entry.Name -ErrorAction Stop
    }
}
foreach ($entry in $document.Tasks) {
    $task = Get-ScheduledTask -TaskName $entry.TaskName -TaskPath $entry.TaskPath -ErrorAction Stop
    if ($entry.Enabled -and [string]$task.State -eq 'Disabled') {
        Enable-ScheduledTask -TaskName $entry.TaskName -TaskPath $entry.TaskPath -ErrorAction Stop | Out-Null
    } elseif (-not $entry.Enabled -and [string]$task.State -ne 'Disabled') {
        Disable-ScheduledTask -TaskName $entry.TaskName -TaskPath $entry.TaskPath -ErrorAction Stop | Out-Null
    }
}
$deadline = (Get-Date).AddSeconds(45)
do {
    $allServicesRestored = $true
    foreach ($entry in $document.Services) {
        $service = Get-CimInstance Win32_Service -Filter (""Name='"" + $entry.Name + ""'"") -ErrorAction Stop
        if ([string]$service.State -ne [string]$entry.State -or [string]$service.StartMode -ne [string]$entry.StartMode) {
            $allServicesRestored = $false
            break
        }
    }
    if ($allServicesRestored) { break }
    Start-Sleep -Milliseconds 500
} while ((Get-Date) -lt $deadline)
if (-not $allServicesRestored) { throw 'Windows не подтвердила восстановление исходного состояния служб Edge.' }

foreach ($entry in $document.Services) {
    $serviceKey = 'HKLM:\SYSTEM\CurrentControlSet\Services\' + $entry.Name
    $serviceRegistry = Get-Item -LiteralPath $serviceKey -ErrorAction Stop
    $startPresent = $serviceRegistry.GetValueNames() -contains 'Start'
    $delayedPresent = $serviceRegistry.GetValueNames() -contains 'DelayedAutoStart'
    $actualStart = if ($startPresent) { $serviceRegistry.GetValue('Start') } else { $null }
    $actualDelayed = if ($delayedPresent) { $serviceRegistry.GetValue('DelayedAutoStart') } else { $null }
    $startExists = if ($null -ne $entry.PSObject.Properties['StartExists']) { [bool]$entry.StartExists } else { $null -ne $entry.StartValue }
    $delayedExists = if ($null -ne $entry.PSObject.Properties['DelayedAutoStartExists']) { [bool]$entry.DelayedAutoStartExists } else { $null -ne $entry.DelayedAutoStart }
    if ($startExists -ne $startPresent -or ($startExists -and (
        $serviceRegistry.GetValueKind('Start') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
        $actualStart -isnot [int] -or $actualStart -ne [int]$entry.StartValue))) {
        throw ('Не восстановлены тип, наличие или значение Start службы Edge ' + $entry.Name + '.')
    }
    if ($delayedExists -ne $delayedPresent -or ($delayedExists -and (
        $serviceRegistry.GetValueKind('DelayedAutoStart') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
        $actualDelayed -isnot [int] -or $actualDelayed -ne [int]$entry.DelayedAutoStart))) {
        throw ('Не восстановлены тип, наличие или значение DelayedAutoStart службы Edge ' + $entry.Name + '.')
    }
}
foreach ($entry in $document.Tasks) {
    $task = Get-ScheduledTask -TaskName $entry.TaskName -TaskPath $entry.TaskPath -ErrorAction Stop
    if (([string]$task.State -ne 'Disabled') -ne [bool]$entry.Enabled) {
        throw ('Windows не подтвердила восстановление задачи Edge ' + $entry.TaskName + '.')
    }
}
foreach ($entry in $document.Registry) {
    $key = if (Test-Path -LiteralPath $entry.Path -ErrorAction Stop) {
        Get-Item -LiteralPath $entry.Path -ErrorAction Stop
    } else {
        $null
    }
    $property = if ($null -eq $key) { $null } else { $key.PSObject.Properties[$entry.Name] }
    if ($entry.Exists) {
        if ($null -eq $property -or
            $key.GetValueKind($entry.Name).ToString() -ne [string]$entry.Kind -or
            $key.GetValue($entry.Name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames) -ne $entry.Value) {
            throw ('Не восстановлены тип или значение политики обновлений Edge ' + $entry.Name + '.')
        }
    }
    if (-not $entry.Exists -and $null -ne $property) {
        throw ('Политика Edge должна отсутствовать после восстановления: ' + $entry.Name)
    }
}
if ($null -ne $document.RegistryKeys) {
    foreach ($entry in @($document.RegistryKeys | Where-Object { -not $_.Exists } | Sort-Object { $_.Path.Length } -Descending)) {
        if (Test-Path -LiteralPath $entry.Path -ErrorAction Stop) {
            $key = Get-Item -LiteralPath $entry.Path -ErrorAction Stop
            if ($key.ValueCount -eq 0 -and $key.SubKeyCount -eq 0) {
                Remove-Item -LiteralPath $entry.Path -Force -ErrorAction Stop
            }
        }
    }
    foreach ($entry in @($document.RegistryKeys)) {
        $existsNow = Test-Path -LiteralPath $entry.Path -ErrorAction Stop
        if ([bool]$entry.Exists -ne $existsNow) {
            throw ('Не восстановлено исходное наличие раздела реестра Edge ' + $entry.Path)
        }
    }
}
Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
";
        await RunElevatedPowerShellAsync(script);
        if (FileExistsStrict(EdgeUpdateDisableBackupPath))
            throw new InvalidOperationException("Резервная копия обновлений Edge не удалена после восстановления.");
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

    public async Task<string> ReadLegacyBootMenuStateAsync()
    {
        const string script = @"
$current = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($current -join ' ')) }
$text = $current -join [Environment]::NewLine
$match = [regex]::Match($text, '(?im)^\s*bootmenupolicy\s+(\S+)\s*$')
if (-not $match.Success) { 'NotSet' } else { $match.Groups[1].Value }
";
        var value = (await RunElevatedPowerShellWithOutputAsync(script)).Trim();
        if (value.Equals("NotSet", StringComparison.OrdinalIgnoreCase))
            return "NotSet";
        if (value.Equals("Legacy", StringComparison.OrdinalIgnoreCase))
            return "Legacy";
        if (value.Equals("Standard", StringComparison.OrdinalIgnoreCase))
            return "Standard";
        throw new InvalidOperationException("Не удалось распознать bootmenupolicy в BCD: " + value);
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


})
        if ($sections.Count -eq 0) {
            throw ('Файл резервной копии не содержит разделов реестра: ' + $backupFile)
        }
        foreach ($sectionMatch in $sections) {
            $sectionPath = $sectionMatch.Groups[1].Value
            if ($sectionPath.StartsWith('-') -or
                ($sectionPath -ine $allowedRoot -and
                    -not $sectionPath.StartsWith($allowedRoot + '\\', [StringComparison]::OrdinalIgnoreCase)) -or
                $sectionPath -match '(^|\\)\.{1,2}(\\|$)') {
                throw ('Файл резервной копии содержит раздел вне разрешённого дерева: ' + $sectionPath)
            }
        }
        & reg.exe import $backupFile | Out-Null
        if ($LASTEXITCODE -ne 0) { throw ('Не удалось восстановить запись реестра: ' + $entryPath) }
    }
    elseif (Test-Path -LiteralPath $entryPath -ErrorAction Stop) {
        Remove-Item -LiteralPath $entryPath -Recurse -Force -ErrorAction Stop
    }
}
foreach ($entry in $state) {
    $entryPath = [string]$entry.Path
    $exists = Test-Path -LiteralPath $entryPath -ErrorAction Stop
    if ([bool]$entry.Existed -ne $exists) {
        throw ('Windows не подтвердила восстановление исходного состояния: ' + $entryPath)
    }
}
Remove-Item -LiteralPath $backupDirectory -Recurse -Force -ErrorAction Stop
");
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
        var uacConsent = ReadRegistryValue(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System", "ConsentPromptBehaviorAdmin", "5");
        var uacStatus = uac switch
        {
            "0" => "Отключён",
            "1" when uacConsent == "0" => "Включён, запросы администратора отключены",
            "1" when uacConsent == "5" => "Включён, стандартный уровень запросов",
            "1" => "Включён, нестандартный уровень запросов (" + uacConsent + ")",
            _ => "Состояние не определено"
        };
        entries.Add(new PcInfoEntry("Контроль учётных записей (UAC)", uacStatus));
        var smartScreen = ReadRegistryValue(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer", "SmartScreenEnabled", "Не задано");
        var smartScreenStatus = smartScreen switch
        {
            "Off" => "Выключен",
            "Warn" or "Block" or "RequireAdmin" or "On" => "Включён (" + smartScreen + ")",
            "Не задано" => "Значение не задано",
            _ => "Неизвестное состояние (" + smartScreen + ")"
        };
        entries.Add(new PcInfoEntry("SmartScreen (параметр Проводника)", smartScreenStatus));
        var managedDeviceGuardPath = @"SOFTWARE\Policies\Microsoft\Windows\DeviceGuard";
        var vbsPolicy = ReadRegistryValue(managedDeviceGuardPath, "EnableVirtualizationBasedSecurity", "Не задано");
        var vbs = vbsPolicy != "Не задано"
            ? vbsPolicy
            : ReadRegistryValue(@"SYSTEM\CurrentControlSet\Control\DeviceGuard", "EnableVirtualizationBasedSecurity", "Не задано");
        entries.Add(new PcInfoEntry("VBS", vbs == "1" ? "Включена в конфигурации" : vbs == "0" ? "Отключена в конфигурации" : "Состояние не определено"));
        var memoryIntegrityPolicy = ReadRegistryValue(managedDeviceGuardPath, "HypervisorEnforcedCodeIntegrity", "Не задано");
        var memoryIntegrity = memoryIntegrityPolicy != "Не задано"
            ? (memoryIntegrityPolicy == "0" ? "0" : memoryIntegrityPolicy is "1" or "2" ? "1" : memoryIntegrityPolicy)
            : ReadRegistryValue(@"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity", "Enabled", "Не задано");
        entries.Add(new PcInfoEntry("Целостность памяти", memoryIntegrity == "1" ? "Включена в конфигурации" : memoryIntegrity == "0" ? "Отключена в конфигурации" : "Состояние не определено"));
        var credentialGuardPolicy = ReadRegistryValue(managedDeviceGuardPath, "LsaCfgFlags", "Не задано");
        var credentialGuard = credentialGuardPolicy != "Не задано"
            ? credentialGuardPolicy
            : ReadRegistryValue(@"SYSTEM\CurrentControlSet\Control\Lsa", "LsaCfgFlags", "Не задано");
        entries.Add(new PcInfoEntry("Credential Guard", credentialGuard switch
        {
            "0" => "Отключён",
            "1" => "Включён с UEFI lock",
            "2" => "Включён без UEFI lock",
            _ => "Не задано (значение: " + credentialGuard + ")"
        }));
        var dmaProtection = "Не удалось определить";
        try
        {
            using var searcher = new ManagementObjectSearcher(
                @"root\Microsoft\Windows\DeviceGuard",
                "SELECT AvailableSecurityProperties FROM Win32_DeviceGuard");
            using var results = searcher.Get();
            var deviceGuard = results.Cast<ManagementObject>().FirstOrDefault();
            if (deviceGuard is not null)
            {
                var available = deviceGuard["AvailableSecurityProperties"] as ushort[] ?? Array.Empty<ushort>();
                dmaProtection = available.Contains((ushort)3)
                    ? "Поддерживается платформой; не управляется переключателем VBS"
                    : "Поддержка платформой не подтверждена";
            }
        }
        catch
        {
            dmaProtection = "Не удалось прочитать Win32_DeviceGuard";
        }
        entries.Add(new PcInfoEntry("Kernel DMA Protection", dmaProtection));
        var smartAppControlState = ReadRegistryValue(@"SYSTEM\CurrentControlSet\Control\CI\Policy", "VerifiedAndReputablePolicyState", "Не задано");
        entries.Add(new PcInfoEntry("Smart App Control", smartAppControlState switch
        {
            "1" => "Включён — принудительное применение",
            "2" => "Оценочный режим",
            "0" => "Отключён",
            _ => "Неизвестное состояние (значение: " + smartAppControlState + ")"
        }));

        try
        {
            using var hypervisorSearcher = new ManagementObjectSearcher("SELECT HypervisorPresent FROM Win32_ComputerSystem");
            using var hypervisorResults = hypervisorSearcher.Get();
            var foundHypervisorState = false;
            foreach (ManagementObject hypervisor in hypervisorResults)
            {
                using (hypervisor)
                {
                    foundHypervisorState = true;
                    entries.Add(new PcInfoEntry("Гипервизор",
                        Convert.ToBoolean(hypervisor["HypervisorPresent"] ?? false) ? "Обнаружен" : "Не обнаружен"));
                    break;
                }
            }
            if (!foundHypervisorState)
                entries.Add(new PcInfoEntry("Гипервизор", "Windows не вернула состояние"));
        }
        catch (Exception exception)
        {
            entries.Add(new PcInfoEntry("Гипервизор", "Недоступно: " + exception.Message));
        }
        var signedBoot = ReadRegistryValue(@"SYSTEM\CurrentControlSet\Control\DeviceGuard", "RequireMicrosoftSignedBootChain", "Не задано");
        entries.Add(new PcInfoEntry("Microsoft signed boot chain", signedBoot == "1" ? "Требуется" : signedBoot == "0" ? "Не требуется" : "Состояние не определено"));
        var platformFeatures = ReadRegistryValue(@"SYSTEM\CurrentControlSet\Control\DeviceGuard", "RequirePlatformSecurityFeatures", "Не задано");
        entries.Add(new PcInfoEntry("VBS — требования к платформе", platformFeatures));

        try
        {
            using var searcher = new ManagementObjectSearcher(
                @"root\Microsoft\Windows\DeviceGuard",
                "SELECT CodeIntegrityPolicyEnforcementStatus, UsermodeCodeIntegrityPolicyEnforcementStatus, VirtualizationBasedSecurityStatus FROM Win32_DeviceGuard");
            using var results = searcher.Get();
            var found = false;
            foreach (ManagementObject item in results)
            {
                using (item)
                {
                    found = true;
                    static string EnforcementState(object? raw) => raw is null
                        ? "Не удалось определить"
                        : Convert.ToInt32(raw) switch
                        {
                            0 => "Отключено",
                            1 => "Режим аудита",
                            2 => "Принудительное применение",
                            _ => "Неизвестное состояние"
                        };
                    entries.Add(new PcInfoEntry("WDAC — политики режима ядра", EnforcementState(item["CodeIntegrityPolicyEnforcementStatus"])));
                    entries.Add(new PcInfoEntry("WDAC — политики пользовательского режима", EnforcementState(item["UsermodeCodeIntegrityPolicyEnforcementStatus"])));
                    var vbsRuntime = item["VirtualizationBasedSecurityStatus"] is null
                        ? "Не удалось определить"
                        : Convert.ToInt32(item["VirtualizationBasedSecurityStatus"]) switch
                        {
                            0 => "Не работает",
                            1 => "Настроена, но не запущена",
                            2 => "Работает",
                            _ => "Неизвестное состояние"
                        };
                    entries.Add(new PcInfoEntry("VBS — фактическое состояние", vbsRuntime));
                }
            }
            if (!found)
                entries.Add(new PcInfoEntry("WDAC / VBS", "Windows не предоставила сведения через Win32_DeviceGuard."));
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

    private static SystemDiskTypeInfo ClassifyDiskType(int busType, int mediaType, string name, string deviceId)
    {
        static string WithMedia(string bus, string medium) =>
            string.IsNullOrWhiteSpace(medium) || bus.Contains(medium, StringComparison.OrdinalIgnoreCase)
                ? bus
                : bus + " " + medium;

        var medium = mediaType switch
        {
            3 => "HDD",
            4 => "SSD",
            5 => "SCM",
            _ => string.Empty
        };
        var label = busType switch
        {
            1 => WithMedia("SCSI", medium),
            2 => WithMedia("ATAPI", medium),
            3 => WithMedia("ATA", medium),
            4 => WithMedia("IEEE 1394", medium),
            5 => WithMedia("SSA", medium),
            6 => WithMedia("Fibre Channel", medium),
            7 => WithMedia("USB", medium),
            8 => WithMedia("RAID", medium),
            9 => WithMedia("iSCSI", medium),
            10 => WithMedia("SAS", medium),
            11 => WithMedia("SATA", medium),
            12 => WithMedia("SD", medium),
            13 => WithMedia("MMC", medium),
            14 => WithMedia("Virtual", medium),
            15 => WithMedia("File-Backed Virtual", medium),
            16 => WithMedia("Storage Spaces", medium),
            17 => WithMedia("NVMe", medium),
            18 => "SCM",
            19 => WithMedia("UFS", medium),
            _ => medium
        };

        if (string.IsNullOrWhiteSpace(label))
        {
            // Win32_DiskDrive.MediaType describes fixed/removable media, not HDD versus SSD.
            // Use model/transport identifiers only as hints when MSFT_PhysicalDisk is unavailable.
            var fallback = (name + " " + deviceId).ToLowerInvariant();
            if (new[] { "raid", "adaptec", "aacraid", "megaraid", "smart array", "perc", "lsi", "broadcom", "areca", "3ware" }.Any(part => fallback.Contains(part, StringComparison.Ordinal)))
                label = "RAID";
            else if (fallback.Contains("nvme", StringComparison.Ordinal))
                label = "NVMe SSD";
            else if (fallback.Contains("sas", StringComparison.Ordinal))
                label = "SAS";
            else if (fallback.Contains("scsi", StringComparison.Ordinal))
                label = "SCSI";
            else if (fallback.Contains("atapi", StringComparison.Ordinal))
                label = "ATAPI";
            else if (fallback.Contains("ide", StringComparison.Ordinal) || fallback.Contains(" ata", StringComparison.Ordinal))
                label = "ATA";
            else if (fallback.Contains("fibre channel", StringComparison.Ordinal))
                label = "Fibre Channel";
            else if (fallback.Contains("iscsi", StringComparison.Ordinal))
                label = "iSCSI";
            else if (fallback.Contains("sd card", StringComparison.Ordinal) || fallback.Contains("sdcard", StringComparison.Ordinal))
                label = "SD";
            else if (fallback.Contains("mmc", StringComparison.Ordinal))
                label = "MMC";
            else if (fallback.Contains("ufs", StringComparison.Ordinal))
                label = "UFS";
            else if (fallback.Contains("scm", StringComparison.Ordinal))
                label = "SCM";
            else if (fallback.Contains("storage spaces", StringComparison.Ordinal) || fallback.Contains("storage space", StringComparison.Ordinal))
                label = "Storage Spaces";
            else if (fallback.Contains("usb", StringComparison.Ordinal))
                label = "USB";
            else if (fallback.Contains("ssd", StringComparison.Ordinal) || fallback.Contains("solid", StringComparison.Ordinal))
                label = "SSD";
            else if (fallback.Contains("hdd", StringComparison.Ordinal) || fallback.Contains("hard disk", StringComparison.Ordinal))
                label = "HDD";
        }

        var bonus = busType == 17 ? 2d :
            mediaType == 4 ? 1d :
            label.Equals("NVMe SSD", StringComparison.OrdinalIgnoreCase) ? 2d :
            label.Contains("SSD", StringComparison.OrdinalIgnoreCase) ? 1d : 0d;
        return new SystemDiskTypeInfo(bonus, string.IsNullOrWhiteSpace(label) ? "Тип не определён" : label);
    }

    private static SystemDiskTypeInfo DetectDiskType(string index, string model, string deviceId)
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
                        var result = ClassifyDiskType(busType, mediaType, model, deviceId);
                        if (result.DisplayName != "Тип не определён")
                            return result;
                    }
                }
            }
            catch
            {
            }
        }

        return ClassifyDiskType(0, 0, model, deviceId);
    }

    public Task<SystemDiskTypeInfo> ReadSystemDiskTypeInfoAsync() => Task.Run(() =>
    {
        try
        {
            var systemDrive = Path.GetPathRoot(Environment.SystemDirectory)?.TrimEnd('\\');
            if (string.IsNullOrWhiteSpace(systemDrive))
                return new SystemDiskTypeInfo(0, "Тип не определён");

            var detectedDisks = new Dictionary<string, SystemDiskTypeInfo>(StringComparer.OrdinalIgnoreCase);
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
                            var index = Convert.ToString(drive["Index"]) ?? string.Empty;
                            var deviceId = Convert.ToString(drive["DeviceID"]) ?? string.Empty;
                            var key = string.IsNullOrWhiteSpace(deviceId) ? "index:" + index : deviceId;
                            if (string.IsNullOrWhiteSpace(key) || detectedDisks.ContainsKey(key))
                                continue;

                            detectedDisks[key] = DetectDiskType(
                                index,
                                Convert.ToString(drive["Model"]) ?? string.Empty,
                                deviceId);
                        }
                    }
                }
            }

            if (detectedDisks.Count == 1)
                return detectedDisks.Values.First();
            if (detectedDisks.Count > 1)
                return new SystemDiskTypeInfo(0, "Несколько физических дисков");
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
        Query("Модули ОЗУ", "SELECT DeviceLocator, BankLabel, Manufacturer, PartNumber, Capacity, Speed, ConfiguredClockSpeed, SMBIOSMemoryType, MemoryType, FormFactor, DataWidth, TotalWidth, ConfiguredVoltage FROM Win32_PhysicalMemory", item =>
        {
            var type = V(item, "SMBIOSMemoryType") switch { "18" => "DDR", "19" => "DDR2", "20" => "DDR2 FB-DIMM", "24" => "DDR3", "25" => "FBD2", "26" => "DDR4", "27" => "LPDDR", "28" => "LPDDR2", "29" => "LPDDR3", "30" => "LPDDR4", "31" => "Энергонезависимая память", "32" => "HBM", "33" => "HBM2", "34" => "DDR5", "35" => "LPDDR5", "36" => "HBM3", "37" => "MRDIMM", "38" => "LPDDR6", _ => V(item, "MemoryType") switch { "3" => "Синхронная DRAM", "4" => "Cache DRAM", "5" => "EDO", "6" => "EDRAM", "7" => "VRAM", "8" => "SRAM", "9" => "RAM", "10" => "ROM", "11" => "Flash", "12" => "EEPROM", "13" => "FEPROM", "14" => "EPROM", "15" => "CDRAM", "16" => "3DRAM", "17" => "SDRAM", "18" => "SGRAM", "19" => "RDRAM", "20" => "DDR", "21" => "DDR2", "22" => "DDR2 FB-DIMM", "24" => "DDR3", "25" => "FBD2", "26" => "DDR4", _ => "тип н/д" } };
            var size = ulong.TryParse(V(item, "Capacity"), out var value) ? Bytes(value) : "объём н/д";
            var hasModuleSpeed = uint.TryParse(V(item, "Speed"), out var speedValue) && speedValue > 0;
            var hasConfiguredSpeed = uint.TryParse(V(item, "ConfiguredClockSpeed"), out var configuredSpeedValue) && configuredSpeedValue > 0;
            var speed = hasModuleSpeed
                ? "Скорость модуля: " + speedValue.ToString(System.Globalization.CultureInfo.InvariantCulture) + " МГц"
                : null;
            var configuredSpeed = hasConfiguredSpeed
                ? "Настроено: " + configuredSpeedValue.ToString(System.Globalization.CultureInfo.InvariantCulture) + " МГц"
                : null;

            // Some firmware does not expose a recognized SMBIOS/WMI memory type.
            // Use the effective module speed as a conservative fallback, as the original
            // MakuTweaker did, while preferring the configured clock when it is available.
            if (type == "тип н/д")
            {
                var fallbackSpeed = hasConfiguredSpeed ? configuredSpeedValue : hasModuleSpeed ? speedValue : 0;
                type = fallbackSpeed >= 4800 ? "DDR5"
                    : fallbackSpeed >= 2133 ? "DDR4"
                    : fallbackSpeed >= 800 ? "DDR3"
                    : fallbackSpeed >= 400 ? "DDR2"
                    : fallbackSpeed > 0 ? "DDR"
                    : type;
            }
            var formFactor = V(item, "FormFactor") switch { "7" => "SIMM", "8" => "DIMM", "11" => "RIMM", "12" => "SO-DIMM", "13" => "SRIMM", "21" => "BGA", "22" => "FPBGA", "23" => "LGA", _ => string.Empty };
            var dataWidth = V(item, "DataWidth");
            var totalWidth = V(item, "TotalWidth");
            var voltage = V(item, "ConfiguredVoltage");
            return string.Join(Environment.NewLine, new[]
            {
                string.Join(" · ", new[] { V(item, "DeviceLocator"), V(item, "BankLabel"), V(item, "Manufacturer").Trim(), V(item, "PartNumber").Trim() }.Where(z => !string.IsNullOrWhiteSpace(z))),
                "Ёмкость: " + size,
                string.Join(" · ", new[] { speed, configuredSpeed, type, formFactor }.Where(z => !string.IsNullOrWhiteSpace(z))),
                dataWidth.Length > 0 || totalWidth.Length > 0 ? "Ширина данных: " + (dataWidth.Length > 0 ? dataWidth : "н/д") + " / " + (totalWidth.Length > 0 ? totalWidth : "н/д") + " бит" : null,
                voltage.Length > 0 && voltage != "0" ? "Напряжение: " + (int.TryParse(voltage, out var mv) ? (mv / 1000d).ToString("0.###") + " В" : voltage) : null
            }.Where(z => !string.IsNullOrWhiteSpace(z)));
        }, separateItems: true);
        static ulong? ReadDriverReportedVram(string adapterName, string pnpDeviceId)
        {
            if (string.IsNullOrWhiteSpace(adapterName) && string.IsNullOrWhiteSpace(pnpDeviceId))
                return null;

            try
            {
                const string adaptersPath = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
                using var adapters = Registry.LocalMachine.OpenSubKey(adaptersPath, writable: false);
                if (adapters is null)
                    return null;

                var deviceIdMatches = new List<ulong>();
                var descriptionMatches = new List<ulong>();
                foreach (var subKeyName in adapters.GetSubKeyNames())
                {
                    if (subKeyName.Length != 4 || !subKeyName.All(char.IsAsciiHexDigit))
                        continue;

                    using var adapter = adapters.OpenSubKey(subKeyName, writable: false);
                    if (adapter is null)
                        continue;

                    var raw = adapter.GetValue("HardwareInformation.qwMemorySize");
                    if (raw is null)
                        continue;

                    var bytes = raw switch
                    {
                        ulong unsignedValue => unsignedValue,
                        long signedValue when signedValue > 0 => (ulong)signedValue,
                        byte[] binaryValue when binaryValue.Length >= sizeof(ulong) => BitConverter.ToUInt64(binaryValue, 0),
                        string text when ulong.TryParse(text, System.Globalization.NumberStyles.Integer,
                            System.Globalization.CultureInfo.InvariantCulture, out var parsedValue) => parsedValue,
                        _ => 0UL
                    };
                    if (bytes == 0)
                        continue;

                    var matchingDeviceId = Convert.ToString(adapter.GetValue("MatchingDeviceId")) ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(pnpDeviceId) &&
                        !string.IsNullOrWhiteSpace(matchingDeviceId) &&
                        pnpDeviceId.StartsWith(matchingDeviceId, StringComparison.OrdinalIgnoreCase))
                    {
                        deviceIdMatches.Add(bytes);
                        continue;
                    }

                    var description = Convert.ToString(adapter.GetValue("DriverDesc")) ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(adapterName) &&
                        string.Equals(description, adapterName, StringComparison.OrdinalIgnoreCase))
                    {
                        descriptionMatches.Add(bytes);
                    }
                }

                // Prefer the PnP hardware identifier. Fall back to an exact driver-name match
                // only when the registry match is unique; never use fuzzy names for VRAM attribution.
                if (deviceIdMatches.Count == 1)
                    return deviceIdMatches[0];
                if (deviceIdMatches.Count > 1)
                    return null;
                return descriptionMatches.Count == 1 ? descriptionMatches[0] : null;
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
            var driverBytes = ReadDriverReportedVram(name, V(item, "PNPDeviceID"));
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
        Query("PCI-устройства", "SELECT Name, Manufacturer, PNPDeviceID, PNPClass, ClassGuid, Service, Status, ConfigManagerErrorCode FROM Win32_PnPEntity WHERE PNPDeviceID LIKE 'PCI%'", item =>
        {
            var name = V(item, "Name");
            var deviceId = V(item, "PNPDeviceID");
            var errorCode = V(item, "ConfigManagerErrorCode");
            var deviceState = errorCode switch
            {
                "0" => "Устройство работает правильно",
                "1" => "Устройство настроено неправильно",
                "2" => "Windows не может загрузить драйвер устройства",
                "3" => "Драйвер может быть повреждён или системе не хватает ресурсов",
                "4" => "Устройство работает неправильно: возможна ошибка драйвера или реестра",
                "5" => "Драйверу требуется ресурс, которым Windows не может управлять",
                "6" => "Конфигурация загрузки устройства конфликтует с другими устройствами",
                "7" => "Невозможно выполнить фильтрацию устройства",
                "8" => "Отсутствует загрузчик драйвера устройства",
                "9" => "Прошивка устройства некорректно сообщает используемые ресурсы",
                "10" => "Устройство не запускается",
                "11" => "Сбой устройства",
                "12" => "Недостаточно свободных ресурсов",
                "13" => "Windows не может проверить ресурсы устройства",
                "14" => "Для корректной работы требуется перезагрузка",
                "15" => "Возможна проблема повторного обнаружения устройства",
                "16" => "Windows не может определить все ресурсы устройства",
                "17" => "Устройство запрашивает неизвестный тип ресурса",
                "18" => "Требуется переустановка драйверов",
                "19" => "Сбой загрузчика VxD",
                "20" => "Возможно повреждение реестра",
                "21" => "Системный сбой; Windows удаляет устройство",
                "22" => "Устройство отключено",
                "23" => "Системный сбой устройства",
                "24" => "Устройство отсутствует, работает неправильно или не имеет всех драйверов",
                "25" => "Windows выполняет настройку устройства",
                "26" => "Windows выполняет настройку устройства",
                "27" => "Недопустимая конфигурация ресурсов устройства",
                "28" => "Драйверы устройства не установлены",
                "29" => "Устройство отключено: прошивка не предоставила необходимые ресурсы",
                "30" => "Устройство использует IRQ, занятый другим устройством",
                "31" => "Windows не может загрузить необходимые драйверы",
                "32" => "Служба драйвера отключена",
                "33" => "Windows не может определить необходимые ресурсы",
                "34" => "Windows не может определить настройки устройства",
                "35" => "В прошивке отсутствует необходимая таблица конфигурации",
                "36" => "Не удалось назначить устройству IRQ",
                "37" => "Драйвер не смог инициализировать устройство",
                "38" => "Предыдущий экземпляр драйвера ещё находится в памяти",
                "39" => "Windows не может загрузить драйвер: возможно повреждение реестра",
                "40" => "В реестре отсутствуют необходимые сведения о службе драйвера",
                "41" => "Windows не может загрузить драйвер устройства",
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
                string.IsNullOrWhiteSpace(V(item, "ClassGuid")) ? null : "GUID класса: " + V(item, "ClassGuid"),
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
            var diskType = DetectDiskType(V(item, "Index"), V(item, "Model"), V(item, "DeviceID"));
            var mediaType = V(item, "MediaType");
            var serial = V(item, "SerialNumber").Trim();
            if (serial.Length == 0 || serial.All(ch => ch == '0')) serial = string.Empty;
            return string.Join(Environment.NewLine, new[]
            {
                V(item, "Model"),
                "Ёмкость: " + size + " · Тип: " + diskType.DisplayName,
                string.IsNullOrWhiteSpace(V(item, "InterfaceType")) ? null : "Интерфейс: " + V(item, "InterfaceType"),
                string.IsNullOrWhiteSpace(mediaType) ? null : "Категория WMI: " + mediaType,
                string.IsNullOrWhiteSpace(V(item, "FirmwareRevision")) ? null : "Прошивка: " + V(item, "FirmwareRevision"),
                string.IsNullOrWhiteSpace(V(item, "Partitions")) ? null : "Разделов: " + V(item, "Partitions"),
                string.IsNullOrWhiteSpace(V(item, "Status")) ? null : "Состояние: " + V(item, "Status"),
                serial.Length > 0 ? "Серийный номер: " + serial : null
            }.Where(z => !string.IsNullOrWhiteSpace(z)));
        }, separateItems: true);
        Query("Здоровье физических накопителей", "SELECT DeviceId, FriendlyName, HealthStatus, OperationalStatus, MediaType, BusType FROM MSFT_PhysicalDisk", item =>
        {
            var health = Convert.ToInt32(item["HealthStatus"] ?? 5) switch
            {
                0 => "Исправен",
                1 => "Предупреждение",
                2 => "Неисправен",
                5 => "Неизвестно",
                _ => "Неизвестное состояние (код " + Convert.ToString(item["HealthStatus"], System.Globalization.CultureInfo.InvariantCulture) + ")"
            };
            var operational = item["OperationalStatus"] as ushort[] ?? Array.Empty<ushort>();
            var operationalText = operational.Length == 0
                ? "Не указано"
                : string.Join(", ", operational.Select(status => status switch
                {
                    2 => "Работает",
                    3 => "Деградация",
                    4 => "Перегружен",
                    5 => "Предупреждение о сбое",
                    6 => "Ошибка",
                    7 => "Неисправимая ошибка",
                    8 => "Запуск",
                    9 => "Остановка",
                    10 => "Остановлен",
                    11 => "На обслуживании",
                    12 => "Нет контакта",
                    13 => "Связь потеряна",
                    14 => "Прервано",
                    15 => "Ожидание",
                    16 => "Ошибка связанного устройства",
                    17 => "Завершено",
                    18 => "Режим питания",
                    19 => "Перемещение",
                    _ => "Код " + status.ToString(System.Globalization.CultureInfo.InvariantCulture)
                }));
            // MSFT_PhysicalDisk.MediaType: 0 = Unspecified, 3 = HDD, 4 = SSD, 5 = SCM.
            var media = Convert.ToInt32(item["MediaType"] ?? 0) switch
            {
                3 => "HDD",
                4 => "SSD",
                5 => "SCM",
                _ => "Не определён"
            };
            var bus = Convert.ToInt32(item["BusType"] ?? 0) switch
            {
                1 => "SCSI",
                2 => "ATAPI",
                3 => "ATA",
                4 => "IEEE 1394",
                5 => "SSA",
                6 => "Fibre Channel",
                7 => "USB",
                8 => "RAID",
                9 => "iSCSI",
                10 => "SAS",
                11 => "SATA",
                12 => "SD",
                13 => "MMC",
                14 => "Virtual",
                15 => "File-Backed Virtual",
                16 => "Storage Spaces",
                17 => "NVMe",
                18 => "SCM",
                19 => "UFS",
                _ => "Не определена"
            };
            return string.Join(Environment.NewLine, new[]
            {
                Convert.ToString(item["FriendlyName"]) ?? "Физический накопитель",
                "Здоровье: " + health,
                "Рабочее состояние: " + operationalText,
                "Тип носителя: " + media,
                "Шина: " + bus
            });
        }, @"root\Microsoft\Windows\Storage", separateItems: true);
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
                            // Match complete PnP instance segments. Substring matching can
                            // associate a monitor with another device that has a shared prefix.
                            var matchingNames = monitorNames
                                .Where(pair =>
                                {
                                    var instanceParts = pair.Key.Split(new[] { '\\', '#' }, StringSplitOptions.RemoveEmptyEntries);
                                    return instanceParts.Any(part => string.Equals(part, idParts[1], StringComparison.OrdinalIgnoreCase)) &&
                                        instanceParts.Any(part => string.Equals(part, idParts[2], StringComparison.OrdinalIgnoreCase));
                                })
                                .Select(pair => pair.Value)
                                .Distinct(StringComparer.OrdinalIgnoreCase)
                                .ToArray();

                            // If EDID data is ambiguous, keep the native display name instead
                            // of displaying a potentially incorrect monitor model.
                            if (matchingNames.Length == 1)
                                monitorName = matchingNames[0];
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

        if (DirectoryExistsStrict(HideNonRemovableFoldersBackupDirectory))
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
            if (!DirectoryExistsStrict(HideNonRemovableFoldersBackupDirectory))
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
                if (DirectoryExistsStrict(HideNonRemovableFoldersBackupDirectory))
                {
                    var manifestPath = Path.Combine(HideNonRemovableFoldersBackupDirectory, "manifest.json");
                    if (FileExistsStrict(manifestPath))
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
        if (!DirectoryExistsStrict(HideNonRemovableFoldersBackupDirectory))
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
        if (DirectoryExistsStrict(HideNonRemovableFoldersBackupDirectory))
            throw new InvalidOperationException("Резервная копия не удалена после восстановления.");
    }

    public ExplorerTweakState ReadExplorerTweakState()
    {
        const string advancedPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
        const string explorerPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer";
        const string policiesPath = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";
        const string galleryPath = @"Software\Classes\CLSID\{e88865ea-0e1c-4e20-9aa6-edcd0212c87c}";
        const string desktopIconsPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\HideDesktopIcons\NewStartPanel";
        const string namingTemplatesPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\NamingTemplates";

        using var key = Registry.CurrentUser.OpenSubKey(advancedPath);
        using var explorerKey = Registry.CurrentUser.OpenSubKey(explorerPath);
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
        var hideFrequent = Convert.ToInt32(explorerKey?.GetValue("ShowFrequent", 1) ?? 1) == 0;
        var hideRecent = Convert.ToInt32(policiesKey?.GetValue("NoRecentDocsHistory", 0) ?? 0) == 1;
        var checkBoxes = Convert.ToInt32(key?.GetValue("AutoCheckSelect", 0) ?? 0) == 1;
        var confirmDelete = Convert.ToInt32(policiesKey?.GetValue("ConfirmFileDelete", 0) ?? 0) == 1;

        return new ExplorerTweakState(hidden, hideExtensions, launchTo, hideGallery, showThisPc,
            removeShortcutSuffix, hideFrequent, hideRecent, checkBoxes, confirmDelete,
            DirectoryExistsStrict(HideNonRemovableFoldersBackupDirectory));
    }

    public void SetExplorerTweak(string setting, bool enabled)
    {
        const string advancedPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
        const string explorerPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer";
        const string policiesPath = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";
        const string galleryPath = @"Software\Classes\CLSID\{e88865ea-0e1c-4e20-9aa6-edcd0212c87c}";
        const string desktopIconsPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\HideDesktopIcons\NewStartPanel";
        const string namingTemplatesPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\NamingTemplates";
        const string thisPcClsid = "{20D04FE0-3AEA-1069-A2D8-08002B30309D}";

        var (keyPath, valueName, desiredValue, desiredKind, deleteValue) = setting switch
        {
            "Hidden" => (advancedPath, "Hidden", (object)(enabled ? 1 : 2), RegistryValueKind.DWord, false),
            "HideFileExt" => (advancedPath, "HideFileExt", (object)(enabled ? 0 : 1), RegistryValueKind.DWord, false),
            "LaunchTo" => (advancedPath, "LaunchTo", (object)(enabled ? 1 : 2), RegistryValueKind.DWord, false),
            "ShowFrequent" => (explorerPath, "ShowFrequent", (object)(enabled ? 0 : 1), RegistryValueKind.DWord, false),
            "AutoCheckSelect" => (advancedPath, "AutoCheckSelect", (object)(enabled ? 1 : 0), RegistryValueKind.DWord, false),
            "HideGallery" => (galleryPath, "System.IsPinnedToNameSpaceTree", (object)(enabled ? 0 : 1), RegistryValueKind.DWord, false),
            "ShowThisPcDesktopIcon" => (desktopIconsPath, thisPcClsid, (object)(enabled ? 0 : 1), RegistryValueKind.DWord, false),
            "RemoveShortcutSuffix" => (namingTemplatesPath, "ShortcutNameTemplate", (object)"%s.lnk", RegistryValueKind.String, !enabled),
            "ShowRecent" => (policiesPath, "NoRecentDocsHistory", (object)(enabled ? 1 : 0), RegistryValueKind.DWord, false),
            "ConfirmFileDelete" => (policiesPath, "ConfirmFileDelete", (object)(enabled ? 1 : 0), RegistryValueKind.DWord, false),
            _ => throw new ArgumentOutOfRangeException(nameof(setting), "Неизвестная настройка Проводника.")
        };

        using var existingKey = Registry.CurrentUser.OpenSubKey(keyPath, writable: false);
        var keyExisted = existingKey is not null;
        using var key = Registry.CurrentUser.CreateSubKey(keyPath, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть пользовательские настройки Проводника.");

        var previousExists = key.GetValueNames().Contains(valueName, StringComparer.OrdinalIgnoreCase);
        var previousValue = previousExists
            ? key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames)
            : null;
        var previousKind = previousExists ? key.GetValueKind(valueName) : RegistryValueKind.String;

        try
        {
            if (deleteValue)
                key.DeleteValue(valueName, throwOnMissingValue: false);
            else
                key.SetValue(valueName, desiredValue, desiredKind);

            var actualExists = key.GetValueNames().Contains(valueName, StringComparer.OrdinalIgnoreCase);
            var verified = deleteValue
                ? !actualExists
                : actualExists &&
                    key.GetValueKind(valueName) == desiredKind &&
                    Equals(key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames), desiredValue);
            if (!verified)
                throw new InvalidOperationException("Windows не подтвердила изменение параметра Проводника: " + valueName + ".");
        }
        catch (Exception applyException)
        {
            try
            {
                if (previousExists)
                    key.SetValue(valueName, previousValue!, previousKind);
                else
                    key.DeleteValue(valueName, throwOnMissingValue: false);

                var rollbackExists = key.GetValueNames().Contains(valueName, StringComparer.OrdinalIgnoreCase);
                if (rollbackExists != previousExists ||
                    (previousExists &&
                        (key.GetValueKind(valueName) != previousKind ||
                         !Equals(key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames), previousValue))))
                    throw new InvalidOperationException("Windows не подтвердила восстановление исходного параметра " + valueName + ".");
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Не удалось изменить настройку Проводника и подтвердить восстановление исходного значения.",
                    applyException, rollbackException);
            }

            if (!keyExisted && key.GetValueNames().Length == 0 && key.GetSubKeyNames().Length == 0)
            {
                key.Dispose();
                Registry.CurrentUser.DeleteSubKey(keyPath, throwOnMissingSubKey: false);
            }

            throw;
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
            throw 'Windows вернула некорректную локальную конфигурацию EnableVirtualizationBasedSecurity.'
        }
    }
}
$managedVbsPath = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\DeviceGuard'
$managedVbsPolicy = $null
if (Test-Path -LiteralPath $managedVbsPath -ErrorAction Stop) {
    $managedVbsKey = Get-Item -LiteralPath $managedVbsPath -ErrorAction Stop
    if ($managedVbsKey.GetValueNames() -contains 'EnableVirtualizationBasedSecurity') {
        $managedVbsPolicy = $managedVbsKey.GetValue('EnableVirtualizationBasedSecurity')
        if ($managedVbsPolicy -isnot [int] -or $managedVbsPolicy -notin @(0, 1)) {
            throw 'Windows вернула некорректную политику EnableVirtualizationBasedSecurity.'
        }
    }
}
$vbs = if ($null -ne $managedVbsPolicy) { $managedVbsPolicy -eq 1 } elseif ($null -ne $vbsPolicy) { $vbsPolicy -eq 1 } else { $vbsStatus -gt 0 }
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
} elseif ($policy.GetValueKind('ExcludeWUDriversInQualityUpdate') -eq [Microsoft.Win32.RegistryValueKind]::DWord -and
    $driver -is [int] -and $driver -in @(0, 1)) {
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
$productVersion = $null
$hasTargetFlag = $false
$hasTargetInfo = $false
$hasProductVersion = $false
if ($null -ne $policy) {
    $names = $policy.GetValueNames()
    $hasTargetFlag = $names -contains 'TargetReleaseVersion'
    $hasTargetInfo = $names -contains 'TargetReleaseVersionInfo'
    $hasProductVersion = $names -contains 'ProductVersion'
    if ($hasTargetFlag) { $targetFlag = $policy.GetValue('TargetReleaseVersion') }
    if ($hasTargetInfo) { $targetInfo = $policy.GetValue('TargetReleaseVersionInfo') }
    if ($hasProductVersion) { $productVersion = $policy.GetValue('ProductVersion') }
}
if (-not $hasTargetFlag -and -not $hasTargetInfo -and -not $hasProductVersion) {
    $target = ''
} elseif ($targetFlag -is [int] -and
    $policy.GetValueKind('TargetReleaseVersion') -eq [Microsoft.Win32.RegistryValueKind]::DWord -and
    $targetFlag -eq 0 -and -not $hasTargetInfo -and -not $hasProductVersion) {
    $target = ''
} elseif ($targetFlag -is [int] -and
    $policy.GetValueKind('TargetReleaseVersion') -eq [Microsoft.Win32.RegistryValueKind]::DWord -and
    $targetFlag -eq 1 -and $hasTargetInfo -and $hasProductVersion -and
    $policy.GetValueKind('TargetReleaseVersionInfo') -eq [Microsoft.Win32.RegistryValueKind]::String -and
    $policy.GetValueKind('ProductVersion') -eq [Microsoft.Win32.RegistryValueKind]::String -and
    $targetInfo -is [string] -and -not [string]::IsNullOrWhiteSpace($targetInfo) -and
    $productVersion -is [string]) {
    $os = Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion' -Name CurrentBuildNumber -ErrorAction Stop
    $build = 0
    if (-not [int]::TryParse([string]$os.CurrentBuildNumber, [ref]$build)) {
        throw 'Не удалось определить версию Windows для проверки политики целевого выпуска.'
    }
    $expectedProductVersion = if ($build -ge 22000) { 'Windows 11' } else { 'Windows 10' }
    if ($productVersion -ne $expectedProductVersion) {
        throw ('Политика целевого выпуска некорректна: ProductVersion=' + $productVersion +
            ', ожидалось ' + $expectedProductVersion + '.')
    }
    $target = $targetInfo
} else {
    throw 'Windows вернула неполную или некорректную политику целевого выпуска Windows.'
}
$auPath = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU'
$noAutoUpdate = 0
if (Test-Path -LiteralPath $auPath) {
    $au = Get-Item -LiteralPath $auPath -ErrorAction Stop
    if ($au.GetValueNames() -contains 'NoAutoUpdate') {
        $noAutoUpdate = $au.GetValue('NoAutoUpdate')
        if ($au.GetValueKind('NoAutoUpdate') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
            $noAutoUpdate -isnot [int] -or $noAutoUpdate -notin @(0, 1)) {
            throw 'Windows вернула некорректный тип или значение политики NoAutoUpdate.'
        }
    }
}
$disableAccess = 0
if ($null -ne $policy -and $policy.GetValueNames() -contains 'DisableWindowsUpdateAccess') {
    $disableAccess = $policy.GetValue('DisableWindowsUpdateAccess')
    if ($policy.GetValueKind('DisableWindowsUpdateAccess') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
        $disableAccess -isnot [int] -or $disableAccess -notin @(0, 1)) {
        throw 'Windows вернула некорректный тип или значение политики DisableWindowsUpdateAccess.'
    }
}
$policyDisabled = ($noAutoUpdate -eq 1) -or ($disableAccess -eq 1)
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

        updateDisabled = updateDisabled || policyDisabled;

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

    private static readonly string[] WindowsUpdatePauseBackupValueNames =
    [
        "PauseUpdatesStartTime",
        "PauseUpdatesExpiryTime",
        "PauseFeatureUpdatesStartTime",
        "PauseFeatureUpdatesEndTime",
        "PauseQualityUpdatesStartTime",
        "PauseQualityUpdatesEndTime",
        "ActiveHoursStart",
        "ActiveHoursEnd"
    ];

    public Task<WindowsUpdatePauseState> ReadWindowsUpdatePauseStateAsync()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings", writable: false);
        DateTimeOffset? pauseUntil = null;
        if (key is not null)
        {
            var validPausePolicy = true;
            var pauseDates = new Dictionary<string, DateTimeOffset>(StringComparer.OrdinalIgnoreCase);
            foreach (var name in WindowsUpdatePauseValueNames)
            {
                if (!key.GetValueNames().Contains(name, StringComparer.OrdinalIgnoreCase) ||
                    key.GetValueKind(name) != RegistryValueKind.String ||
                    key.GetValue(name) is not string raw ||
                    !DateTimeOffset.TryParse(
                        raw,
                        System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                        out var parsed))
                {
                    validPausePolicy = false;
                    break;
                }

                pauseDates[name] = parsed;
            }

            if (validPausePolicy)
            {
                validPausePolicy =
                    pauseDates["PauseUpdatesExpiryTime"] > pauseDates["PauseUpdatesStartTime"] &&
                    pauseDates["PauseFeatureUpdatesEndTime"] > pauseDates["PauseFeatureUpdatesStartTime"] &&
                    pauseDates["PauseQualityUpdatesEndTime"] > pauseDates["PauseQualityUpdatesStartTime"];
            }

            if (validPausePolicy)
                pauseUntil = pauseDates["PauseUpdatesExpiryTime"];
        }

        return Task.FromResult(new WindowsUpdatePauseState(pauseUntil, FileExistsStrict(WindowsUpdatePauseBackupPath)));
    }

    public async Task PauseWindowsUpdateAsync()
    {
        if (FileExistsStrict(WindowsUpdatePauseBackupPath))
            throw new InvalidOperationException("Сначала восстановите предыдущие параметры приостановки Windows Update.");

        var previous = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        using (var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings", writable: false))
        {
            previous["$AssistantOriginalKeyExists"] = (key is not null).ToString();
            foreach (var name in WindowsUpdatePauseBackupValueNames)
            {
                var value = key?.GetValue(name);
                if (value is not null)
                {
                    var valueKind = key!.GetValueKind(name);
                    var validTypeAndValue = name is "ActiveHoursStart" or "ActiveHoursEnd"
                        ? valueKind == RegistryValueKind.DWord && value is int activeHour && activeHour is >= 0 and <= 23
                        : valueKind == RegistryValueKind.String && value is string;
                    if (!validTypeAndValue)
                    {
                        throw new InvalidOperationException(
                            "Исходное значение " + name + " имеет неизвестный тип или формат. Приостановка обновлений отменена без изменения настроек.");
                    }
                }
                previous[name] = Convert.ToString(value);
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(WindowsUpdatePauseBackupPath)!);
        var backupTempPath = WindowsUpdatePauseBackupPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(backupTempPath, JsonSerializer.Serialize(previous));
            File.Move(backupTempPath, WindowsUpdatePauseBackupPath);
        }
        finally
        {
            if (File.Exists(backupTempPath))
                File.Delete(backupTempPath);
        }

        // Preserve the original MakuTweaker pause semantics: the pause expires on 2077-01-01.
        const string start = "2015-01-01T00:00:00Z";
        const string end = "2077-01-01T00:00:00Z";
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
New-ItemProperty -Path $path -Name ActiveHoursStart -PropertyType DWord -Value 9 -Force -ErrorAction Stop | Out-Null
New-ItemProperty -Path $path -Name ActiveHoursEnd -PropertyType DWord -Value 2 -Force -ErrorAction Stop | Out-Null
";
        try
        {
            await RunElevatedPowerShellAsync(script);
            var state = await ReadWindowsUpdatePauseStateAsync();
            if (!state.PauseUntil.HasValue ||
                state.PauseUntil.Value != DateTimeOffset.Parse(end, System.Globalization.CultureInfo.InvariantCulture))
                throw new InvalidOperationException("Windows не подтвердила срок приостановки обновлений до 01.01.2077.");
            using var verifyKey = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings", writable: false);
            foreach (var name in WindowsUpdatePauseBackupValueNames)
            {
                var expected = name switch
                {
                    "ActiveHoursStart" => "9",
                    "ActiveHoursEnd" => "2",
                    _ => name.EndsWith("StartTime", StringComparison.OrdinalIgnoreCase) ? start : end
                };
                var actual = Convert.ToString(verifyKey?.GetValue(name));
                if (!string.Equals(actual, expected, StringComparison.Ordinal))
                    throw new InvalidOperationException("Windows не подтвердила параметр " + name + ".");
                if ((name is "ActiveHoursStart" or "ActiveHoursEnd") &&
                    verifyKey?.GetValueKind(name) != RegistryValueKind.DWord)
                    throw new InvalidOperationException("Windows не подтвердила тип DWORD параметра " + name + ".");
            }
        }
        catch (OperationCanceledException cancellationException)
        {
            try
            {
                if (FileExistsStrict(WindowsUpdatePauseBackupPath))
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
        if (!FileExistsStrict(WindowsUpdatePauseBackupPath))
            throw new InvalidOperationException("Резервная копия параметров Windows Update не найдена.");
        var backupJson = await File.ReadAllTextAsync(WindowsUpdatePauseBackupPath);
        var backup = JsonSerializer.Deserialize<Dictionary<string, string?>>(backupJson)
            ?? throw new InvalidOperationException("Резервная копия параметров Windows Update повреждена.");

        var hasOriginalKeyMetadata = backup.TryGetValue("$AssistantOriginalKeyExists", out var originalKeyExistsText);
        var backupNames = hasOriginalKeyMetadata
            ? WindowsUpdatePauseBackupValueNames
            : backup.Count == WindowsUpdatePauseValueNames.Length
                ? WindowsUpdatePauseValueNames
                : WindowsUpdatePauseBackupValueNames;
        var expectedBackupCount = backupNames.Length + (hasOriginalKeyMetadata ? 1 : 0);
        if (backup.Count != expectedBackupCount || backupNames.Any(name => !backup.ContainsKey(name)) ||
            (hasOriginalKeyMetadata && !bool.TryParse(originalKeyExistsText, out _)))
        {
            throw new InvalidOperationException(
                "Резервная копия Windows Update имеет неполную или неизвестную структуру. Исходные параметры не изменены; файл резервной копии сохранён.");
        }

        var backupPath = WindowsUpdatePauseBackupPath.Replace("'", "''");
        var names = string.Join(", ", backupNames.Select(name => "'" + name + "'"));
        var script = "$backupPath = '" + backupPath + @"'
$path = 'HKLM:\SOFTWARE\Microsoft\WindowsUpdate\UX\Settings'
$backup = Get-Content -LiteralPath $backupPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
$originalKeyExistsProperty = $backup.PSObject.Properties['$AssistantOriginalKeyExists']
$originalKeyExists = $null -eq $originalKeyExistsProperty -or [bool]::Parse([string]$originalKeyExistsProperty.Value)
$hasValuesToRestore = $false
foreach ($name in @(" + names + @")) {
    $entry = $backup.PSObject.Properties[$name]
    if ($null -ne $entry -and $null -ne $entry.Value) { $hasValuesToRestore = $true; break }
}
if ($hasValuesToRestore -or $originalKeyExists) { New-Item -Path $path -Force -ErrorAction Stop | Out-Null }
$dwordNames = @('ActiveHoursStart', 'ActiveHoursEnd')
foreach ($name in @(" + names + @")) {
    $entry = $backup.PSObject.Properties[$name]
    if ($null -eq $entry -or $null -eq $entry.Value) {
        if (Test-Path -LiteralPath $path -ErrorAction Stop) {
            $current = Get-ItemProperty -LiteralPath $path -ErrorAction Stop
            if ($current.PSObject.Properties.Name -contains $name) {
                Remove-ItemProperty -LiteralPath $path -Name $name -ErrorAction Stop
            }
        }
    } elseif ($name -in $dwordNames) {
        New-ItemProperty -Path $path -Name $name -PropertyType DWord -Value ([int]$entry.Value) -Force -ErrorAction Stop | Out-Null
    } else {
        New-ItemProperty -Path $path -Name $name -PropertyType String -Value ([string]$entry.Value) -Force -ErrorAction Stop | Out-Null
    }
}
if (-not $originalKeyExists -and (Test-Path -LiteralPath $path -ErrorAction Stop)) {
    $remaining = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($remaining.ValueCount -eq 0 -and $remaining.SubKeyCount -eq 0) {
        Remove-Item -LiteralPath $path -Force -ErrorAction Stop
    }
}
";
        await RunElevatedPowerShellAsync(script);

        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings", writable: false);
        if (hasOriginalKeyMetadata &&
            (bool.Parse(originalKeyExistsText!) != (key is not null)))
            throw new InvalidOperationException("Windows не подтвердила исходное состояние раздела Windows Update. Резервная копия сохранена.");
        foreach (var name in backupNames)
        {
            backup.TryGetValue(name, out var expected);
            var actual = Convert.ToString(key?.GetValue(name));
            if (!string.Equals(actual, expected, StringComparison.Ordinal))
                throw new InvalidOperationException("Windows не подтвердила восстановление параметра " + name + ". Резервная копия сохранена.");
            if (expected is not null)
            {
                var expectedKind = name is "ActiveHoursStart" or "ActiveHoursEnd"
                    ? RegistryValueKind.DWord
                    : RegistryValueKind.String;
                if (key?.GetValueKind(name) != expectedKind)
                    throw new InvalidOperationException("Windows не подтвердила исходный тип параметра " + name + ". Резервная копия сохранена.");
            }
        }
        File.Delete(WindowsUpdatePauseBackupPath);
    }


    public bool HasWindowsUpdateDisableBackup() => FileExistsStrict(WindowsUpdateDisableBackupPath);

    public async Task SetWindowsUpdateDisabledAsync(bool disabled)
    {
        if (!disabled)
        {
            if (FileExistsStrict(WindowsUpdateDisableBackupPath))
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

        if (FileExistsStrict(WindowsUpdateDisableBackupPath))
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
    $key = if (Test-Path -LiteralPath $item.Path -ErrorAction Stop) {
        Get-Item -LiteralPath $item.Path -ErrorAction Stop
    } else {
        $null
    }
    $exists = $null -ne $key -and $key.GetValueNames() -contains $item.Name
    $value = 0
    $kind = 'DWord'
    if ($exists) {
        $kind = $key.GetValueKind($item.Name).ToString()
        $value = $key.GetValue($item.Name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
    }
    $saved += [pscustomobject]@{
        Path = $item.Path
        Name = $item.Name
        Exists = $exists
        Kind = $kind
        Value = $value
    }
}
$service = Get-CimInstance Win32_Service -Filter ""Name='wuauserv'"" -ErrorAction Stop
if ($service.State -notin @('Running', 'Stopped')) { throw ('Служба Windows Update сейчас меняет состояние: ' + $service.State + '. Повторите позже.') }
if ($service.StartMode -notin @('Auto', 'Manual', 'Disabled')) { throw ('Неподдерживаемый исходный режим запуска wuauserv: ' + $service.StartMode) }
$serviceNames = @('wuauserv', 'UsoSvc', 'WaaSMedicSvc', 'DoSvc', 'BITS')
$services = @()
foreach ($name in $serviceNames) {
    $current = Get-CimInstance Win32_Service -Filter (""Name='"" + $name + ""'"") -ErrorAction Stop
    if ($null -eq $current) { continue }
    if ($current.State -notin @('Running', 'Stopped')) {
        throw ('Служба ' + $name + ' сейчас меняет состояние: ' + $current.State + '. Операция отменена до внесения изменений.')
    }
    if ($current.StartMode -notin @('Auto', 'Manual', 'Disabled')) {
        throw ('Неподдерживаемый исходный режим запуска службы ' + $name + ': ' + $current.StartMode + '.')
    }
    $serviceKey = ""HKLM:\SYSTEM\CurrentControlSet\Services\"" + $name
    $startValue = $null
    $delayedValue = $null
    $startExists = $false
    $delayedExists = $false
    if (Test-Path -LiteralPath $serviceKey -ErrorAction Stop) {
        $serviceRegistry = Get-Item -LiteralPath $serviceKey -ErrorAction Stop
        $serviceValueNames = $serviceRegistry.GetValueNames()
        $startExists = $serviceValueNames -contains 'Start'
        $delayedExists = $serviceValueNames -contains 'DelayedAutoStart'
        if ($startExists) {
            if ($serviceRegistry.GetValueKind('Start') -ne [Microsoft.Win32.RegistryValueKind]::DWord) {
                throw ('Невозможно безопасно сохранить Start службы ' + $name + ': ожидается DWORD.')
            }
            $startValue = $serviceRegistry.GetValue('Start')
            if ($startValue -isnot [int] -or $startValue -notin @(0, 1, 2, 3, 4)) {
                throw ('Невозможно безопасно сохранить неизвестное значение Start службы ' + $name + '.')
            }
        }
        if ($delayedExists) {
            if ($serviceRegistry.GetValueKind('DelayedAutoStart') -ne [Microsoft.Win32.RegistryValueKind]::DWord) {
                throw ('Невозможно безопасно сохранить DelayedAutoStart службы ' + $name + ': ожидается DWORD.')
            }
            $delayedValue = $serviceRegistry.GetValue('DelayedAutoStart')
            if ($delayedValue -isnot [int] -or $delayedValue -notin @(0, 1)) {
                throw ('Невозможно безопасно сохранить неизвестное значение DelayedAutoStart службы ' + $name + '.')
            }
        }
        if ($startExists) {
            $expectedStartValue = switch ([string]$current.StartMode) {
                'Auto' { 2 }
                'Manual' { 3 }
                'Disabled' { 4 }
                default { throw ('Неподдерживаемый режим запуска службы ' + $name + '.') }
            }
            if ($startValue -ne $expectedStartValue) {
                throw ('Состояние службы ' + $name + ' противоречиво: CIM StartMode=' +
                    $current.StartMode + ', реестровый Start=' + $startValue + '.')
            }
        }
        if ($delayedExists -and $delayedValue -eq 1 -and $current.StartMode -ne 'Auto') {
            throw ('Служба ' + $name + ' имеет DelayedAutoStart=1 при режиме запуска ' + $current.StartMode + '.')
        }
    }
    $services += [pscustomobject]@{
        Name = $name
        StartMode = [string]$current.StartMode
        State = [string]$current.State
        StartExists = $startExists
        StartValue = $startValue
        DelayedAutoStartExists = $delayedExists
        DelayedAutoStart = $delayedValue
    }
}
$taskPaths = @(
    '\Microsoft\Windows\WindowsUpdate\',
    '\Microsoft\Windows\UpdateOrchestrator\',
    '\Microsoft\Windows\WaaSMedic\'
)
$taskMap = @{}
$allScheduledTasks = @(Get-ScheduledTask -ErrorAction Stop)
foreach ($task in @($allScheduledTasks | Where-Object { $_.TaskPath -in $taskPaths })) {
    $key = [string]$task.TaskPath + [string]$task.TaskName
    $taskMap[$key] = [pscustomobject]@{
        TaskPath = [string]$task.TaskPath
        TaskName = [string]$task.TaskName
        Enabled = ([string]$task.State -ne 'Disabled')
    }
}
$extraTasks = @(
    @{ Path = '\Microsoft\Windows\Filler\'; Name = 'SIH' },
    @{ Path = '\Microsoft\Windows\Setup\'; Name = 'EOSNotify' },
    @{ Path = '\Microsoft\Windows\Setup\'; Name = 'UpdateNotificationMgr' }
)
foreach ($entry in $extraTasks) {
    $task = $allScheduledTasks | Where-Object {
        $_.TaskPath -eq $entry.Path -and $_.TaskName -eq $entry.Name
    } | Select-Object -First 1
    if ($null -ne $task) {
        $key = [string]$task.TaskPath + [string]$task.TaskName
        $taskMap[$key] = [pscustomobject]@{
            TaskPath = [string]$task.TaskPath
            TaskName = [string]$task.TaskName
            Enabled = ([string]$task.State -ne 'Disabled')
        }
    }
}
$hostsPath = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
$hostsMarker = '# BEGIN ASSISTANT WINDOWS UPDATE BLOCK'
$hostsFileExisted = Test-Path -LiteralPath $hostsPath -ErrorAction Stop
$hostsHadContent = $false
$hostsHadTrailingNewline = $true
if ($hostsFileExisted) {
    $originalHostsBytes = [IO.File]::ReadAllBytes($hostsPath)
    $hostsHadContent = $originalHostsBytes.Length -gt 0
    $hostsText = [IO.File]::ReadAllText($hostsPath)
    if ($hostsHadContent) {
        $hostsHadTrailingNewline = $hostsText.EndsWith(""`n"")
    }
    if ($hostsText.Contains($hostsMarker)) { throw 'В hosts уже найден блок Assistant. Сначала восстановите предыдущую операцию.' }
}
$document = [pscustomobject]@{
    Registry = $saved
    RegistryKeys = @(
        [pscustomobject]@{ Path = 'HKLM:\SOFTWARE\Policies'; Exists = (Test-Path -LiteralPath 'HKLM:\SOFTWARE\Policies' -ErrorAction Stop) },
        [pscustomobject]@{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft'; Exists = (Test-Path -LiteralPath 'HKLM:\SOFTWARE\Policies\Microsoft' -ErrorAction Stop) },
        [pscustomobject]@{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows'; Exists = (Test-Path -LiteralPath 'HKLM:\SOFTWARE\Policies\Microsoft\Windows' -ErrorAction Stop) },
        [pscustomobject]@{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate'; Exists = (Test-Path -LiteralPath 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate' -ErrorAction Stop) },
        [pscustomobject]@{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU'; Exists = (Test-Path -LiteralPath 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU' -ErrorAction Stop) }
    )
    ServiceStartMode = [string]$service.StartMode
    ServiceState = [string]$service.State
    Services = @($services)
    Tasks = @($taskMap.Values)
    HostsBlockManaged = $true
    HostsFileExisted = $hostsFileExisted
    HostsHadContent = $hostsHadContent
    HostsHadTrailingNewline = $hostsHadTrailingNewline
}
New-Item -ItemType Directory -Path (Split-Path -Parent $backupPath) -Force -ErrorAction Stop | Out-Null
$temporaryBackupPath = $backupPath + '.tmp'
try {
    ConvertTo-Json -InputObject $document -Depth 6 -ErrorAction Stop |
        Set-Content -LiteralPath $temporaryBackupPath -Encoding UTF8 -ErrorAction Stop
    Move-Item -LiteralPath $temporaryBackupPath -Destination $backupPath -ErrorAction Stop
} catch {
    Remove-Item -LiteralPath $temporaryBackupPath -Force -ErrorAction SilentlyContinue
    throw
}

$wuPath = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate'
$auPath = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU'
New-Item -Path $wuPath -Force -ErrorAction Stop | Out-Null
New-Item -Path $auPath -Force -ErrorAction Stop | Out-Null
New-ItemProperty -Path $wuPath -Name 'DoNotConnectToWindowsUpdateInternetLocations' -PropertyType DWord -Value 1 -Force -ErrorAction Stop | Out-Null
New-ItemProperty -Path $wuPath -Name 'DisableWindowsUpdateAccess' -PropertyType DWord -Value 1 -Force -ErrorAction Stop | Out-Null
New-ItemProperty -Path $wuPath -Name 'DisableDualScan' -PropertyType DWord -Value 1 -Force -ErrorAction Stop | Out-Null
New-ItemProperty -Path $auPath -Name 'NoAutoUpdate' -PropertyType DWord -Value 1 -Force -ErrorAction Stop | Out-Null
foreach ($entry in $document.Services) {
    $current = Get-CimInstance Win32_Service -Filter (""Name='"" + $entry.Name + ""'"") -ErrorAction Stop
    if ($null -eq $current) { throw ('Служба ' + $entry.Name + ' исчезла во время отключения.') }
    if ($current.State -ne 'Stopped') { Stop-Service -Name $entry.Name -ErrorAction Stop }
    Set-Service -Name $entry.Name -StartupType Disabled -ErrorAction Stop
}
foreach ($entry in $document.Tasks) {
    if ($entry.Enabled) {
        Disable-ScheduledTask -TaskName $entry.TaskName -TaskPath $entry.TaskPath -ErrorAction Stop | Out-Null
    }
}
$hostsPath = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
$hostsBlock = @(
    '# BEGIN ASSISTANT WINDOWS UPDATE BLOCK',
    '127.0.0.1 index.wp.microsoft.com',
    '127.0.0.1 update.microsoft.com',
    '127.0.0.1 slscr.update.microsoft.com',
    '127.0.0.1 fe2.update.microsoft.com',
    '# END ASSISTANT WINDOWS UPDATE BLOCK',
    ''
) -join [Environment]::NewLine
$existingHosts = [IO.File]::ReadAllText($hostsPath)
$hostsEncoding = [Text.Encoding]::ASCII
$hostsPrefix = [IO.File]::ReadAllBytes($hostsPath)
if ($hostsPrefix.Length -ge 4 -and $hostsPrefix[0] -eq 0 -and $hostsPrefix[1] -eq 0 -and $hostsPrefix[2] -eq 254 -and $hostsPrefix[3] -eq 255) {
    $hostsEncoding = [Text.Encoding]::BigEndianUnicode
    $hostsEncoding = [Text.Encoding]::GetEncoding(12001)
} elseif ($hostsPrefix.Length -ge 4 -and $hostsPrefix[0] -eq 255 -and $hostsPrefix[1] -eq 254 -and $hostsPrefix[2] -eq 0 -and $hostsPrefix[3] -eq 0) {
    $hostsEncoding = [Text.Encoding]::UTF32
} elseif ($hostsPrefix.Length -ge 2 -and $hostsPrefix[0] -eq 254 -and $hostsPrefix[1] -eq 255) {
    $hostsEncoding = [Text.Encoding]::BigEndianUnicode
} elseif ($hostsPrefix.Length -ge 2 -and $hostsPrefix[0] -eq 255 -and $hostsPrefix[1] -eq 254) {
    $hostsEncoding = [Text.Encoding]::Unicode
}
if ($existingHosts.Length -gt 0 -and -not $existingHosts.EndsWith(""`n"")) {
    [IO.File]::AppendAllText($hostsPath, [Environment]::NewLine, $hostsEncoding)
}
[IO.File]::AppendAllText($hostsPath, $hostsBlock, $hostsEncoding)
foreach ($entry in $document.Services) {
    $current = Get-CimInstance Win32_Service -Filter (""Name='"" + $entry.Name + ""'"") -ErrorAction Stop
    if ($current.State -ne 'Stopped' -or $current.StartMode -ne 'Disabled') {
        throw ('Windows не подтвердила отключение службы ' + $entry.Name + '.')
    }
}
foreach ($entry in $document.Tasks) {
    $currentTask = Get-ScheduledTask -TaskName $entry.TaskName -TaskPath $entry.TaskPath -ErrorAction Stop
    if ([string]$currentTask.State -ne 'Disabled') {
        throw ('Windows не подтвердила отключение задачи ' + $entry.TaskPath + $entry.TaskName + '.')
    }
}
$hostsText = [IO.File]::ReadAllText($hostsPath)
if (-not $hostsText.Contains('# BEGIN ASSISTANT WINDOWS UPDATE BLOCK') -or -not $hostsText.Contains('# END ASSISTANT WINDOWS UPDATE BLOCK')) {
    throw 'Windows не подтвердила добавление блока блокировки обновлений в hosts.'
}
foreach ($item in $items) {
    $policyKey = Get-Item -LiteralPath $item.Path -ErrorAction Stop
    if ($policyKey.GetValueKind($item.Name) -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
        [int]$policyKey.GetValue($item.Name) -ne 1) {
        throw ('Windows не подтвердила DWORD-политику ' + $item.Name)
    }
}
";
        try
        {
            await RunElevatedPowerShellAsync(script);
            if (!FileExistsStrict(WindowsUpdateDisableBackupPath))
                throw new InvalidOperationException("Резервная копия Windows Update не найдена после применения настроек.");
            var snapshot = await ReadWindowsUpdateSnapshotAsync();
            if (!snapshot.UpdateDisabled || snapshot.UpdateServiceRunning || snapshot.UpdateServiceStartMode != "Disabled")
                throw new InvalidOperationException("Windows не подтвердила отключение службы Windows Update.");
        }
        catch (OperationCanceledException cancellationException)
        {
            try
            {
                if (FileExistsStrict(WindowsUpdateDisableBackupPath))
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
                if (FileExistsStrict(WindowsUpdateDisableBackupPath))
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
        if (!FileExistsStrict(WindowsUpdateDisableBackupPath))
            throw new InvalidOperationException("Резервная копия Windows Update не найдена.");
        var backupPath = WindowsUpdateDisableBackupPath.Replace("'", "''");
        var script = "$backupPath = '" + backupPath + @"'
$document = Get-Content -LiteralPath $backupPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
foreach ($item in $document.Registry) {
    if ($item.Exists) {
        New-Item -Path $item.Path -Force -ErrorAction Stop | Out-Null
        $kind = if ($null -ne $item.PSObject.Properties['Kind']) { [Enum]::Parse([Microsoft.Win32.RegistryValueKind], [string]$item.Kind) } else { [Microsoft.Win32.RegistryValueKind]::DWord }
        New-ItemProperty -Path $item.Path -Name $item.Name -PropertyType $kind -Value $item.Value -Force -ErrorAction Stop | Out-Null
    } else {
        if (Test-Path -LiteralPath $item.Path -ErrorAction Stop) {
            $key = Get-Item -LiteralPath $item.Path -ErrorAction Stop
            if ($key.GetValueNames() -contains $item.Name) {
                Remove-ItemProperty -LiteralPath $item.Path -Name $item.Name -ErrorAction Stop
            }
        }
    }
}
$savedServices = @()
if ($null -ne $document.Services) {
    $savedServices = @($document.Services)
} else {
    $savedServices = @([pscustomobject]@{
        Name = 'wuauserv'
        StartMode = [string]$document.ServiceStartMode
        State = [string]$document.ServiceState
        StartValue = $null
        DelayedAutoStart = $null
    })
}
foreach ($entry in $savedServices) {
    $current = Get-CimInstance Win32_Service -Filter (""Name='"" + $entry.Name + ""'"") -ErrorAction Stop
    if ($null -eq $current) { throw ('Служба ' + $entry.Name + ' не найдена при восстановлении.') }
    if ([string]$current.StartMode -ne [string]$entry.StartMode) {
        $startupType = switch ([string]$entry.StartMode) {
            'Auto' { 'Automatic' }
            'Manual' { 'Manual' }
            'Disabled' { 'Disabled' }
            default { throw ('Неизвестный исходный режим запуска службы ' + $entry.Name + ': ' + $entry.StartMode) }
        }
        Set-Service -Name $entry.Name -StartupType $startupType -ErrorAction Stop
    }
    $serviceKey = 'HKLM:\SYSTEM\CurrentControlSet\Services\' + $entry.Name
    $serviceRegistry = Get-Item -LiteralPath $serviceKey -ErrorAction Stop
    $serviceValueNames = $serviceRegistry.GetValueNames()
    $hasStartSnapshot = $null -ne $entry.PSObject.Properties['StartExists'] -or $null -ne $entry.StartValue
    $hasDelayedSnapshot = $null -ne $entry.PSObject.Properties['DelayedAutoStartExists'] -or $null -ne $entry.DelayedAutoStart
    if ($hasStartSnapshot) {
        $startExists = if ($null -ne $entry.PSObject.Properties['StartExists']) { [bool]$entry.StartExists } else { $true }
        if ($startExists) {
            if (-not ($serviceValueNames -contains 'Start') -or
                $serviceRegistry.GetValueKind('Start') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
                $serviceRegistry.GetValue('Start') -isnot [int] -or
                $serviceRegistry.GetValue('Start') -ne [int]$entry.StartValue) {
                New-ItemProperty -LiteralPath $serviceKey -Name Start -PropertyType DWord -Value ([int]$entry.StartValue) -Force -ErrorAction Stop | Out-Null
                $serviceRegistry = Get-Item -LiteralPath $serviceKey -ErrorAction Stop
                if ($serviceRegistry.GetValueKind('Start') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
                    $serviceRegistry.GetValue('Start') -isnot [int] -or
                    $serviceRegistry.GetValue('Start') -ne [int]$entry.StartValue) {
                    throw ('Не удалось восстановить тип и значение Start службы ' + $entry.Name + '.')
                }
            }
        } elseif ($serviceValueNames -contains 'Start') {
            Remove-ItemProperty -LiteralPath $serviceKey -Name Start -ErrorAction Stop
        }
    }
    if ($hasDelayedSnapshot) {
        $delayedExists = if ($null -ne $entry.PSObject.Properties['DelayedAutoStartExists']) { [bool]$entry.DelayedAutoStartExists } else { $true }
        if ($delayedExists) {
            if (-not ($serviceValueNames -contains 'DelayedAutoStart') -or
                $serviceRegistry.GetValueKind('DelayedAutoStart') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
                $serviceRegistry.GetValue('DelayedAutoStart') -isnot [int] -or
                $serviceRegistry.GetValue('DelayedAutoStart') -ne [int]$entry.DelayedAutoStart) {
                New-ItemProperty -LiteralPath $serviceKey -Name DelayedAutoStart -PropertyType DWord -Value ([int]$entry.DelayedAutoStart) -Force -ErrorAction Stop | Out-Null
                $serviceRegistry = Get-Item -LiteralPath $serviceKey -ErrorAction Stop
                if ($serviceRegistry.GetValueKind('DelayedAutoStart') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
                    $serviceRegistry.GetValue('DelayedAutoStart') -isnot [int] -or
                    $serviceRegistry.GetValue('DelayedAutoStart') -ne [int]$entry.DelayedAutoStart) {
                    throw ('Не удалось восстановить тип и значение DelayedAutoStart службы ' + $entry.Name + '.')
                }
            }
        } elseif ($serviceValueNames -contains 'DelayedAutoStart') {
            Remove-ItemProperty -LiteralPath $serviceKey -Name DelayedAutoStart -ErrorAction Stop
        }
    }
}
foreach ($entry in $savedServices) {
    $current = Get-CimInstance Win32_Service -Filter (""Name='"" + $entry.Name + ""'"") -ErrorAction Stop
    if ($entry.State -eq 'Running' -and $current.State -ne 'Running') {
        Start-Service -Name $entry.Name -ErrorAction Stop
    } elseif ($entry.State -eq 'Stopped' -and $current.State -ne 'Stopped') {
        Stop-Service -Name $entry.Name -ErrorAction Stop
    }
}
$deadline = (Get-Date).AddSeconds(45)
do {
    $allServicesRestored = $true
    foreach ($entry in $savedServices) {
        $current = Get-CimInstance Win32_Service -Filter (""Name='"" + $entry.Name + ""'"") -ErrorAction Stop
        if ([string]$current.State -ne [string]$entry.State -or [string]$current.StartMode -ne [string]$entry.StartMode) {
            $allServicesRestored = $false
            break
        }
        $serviceKey = 'HKLM:\SYSTEM\CurrentControlSet\Services\' + $entry.Name
        $serviceRegistry = Get-Item -LiteralPath $serviceKey -ErrorAction Stop
        $startPresent = $serviceRegistry.GetValueNames() -contains 'Start'
        $delayedPresent = $serviceRegistry.GetValueNames() -contains 'DelayedAutoStart'
        $actualStart = if ($startPresent) { $serviceRegistry.GetValue('Start') } else { $null }
        $actualDelayed = if ($delayedPresent) { $serviceRegistry.GetValue('DelayedAutoStart') } else { $null }
        $hasStartSnapshot = $null -ne $entry.PSObject.Properties['StartExists'] -or $null -ne $entry.StartValue
        $hasDelayedSnapshot = $null -ne $entry.PSObject.Properties['DelayedAutoStartExists'] -or $null -ne $entry.DelayedAutoStart
        if ($hasStartSnapshot) {
            $startExists = if ($null -ne $entry.PSObject.Properties['StartExists']) { [bool]$entry.StartExists } else { $true }
            if ($startExists -ne $startPresent -or ($startExists -and (
                $serviceRegistry.GetValueKind('Start') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
                $actualStart -isnot [int] -or $actualStart -ne [int]$entry.StartValue))) {
                throw ('Не восстановлены тип, наличие или значение Start службы ' + $entry.Name + '.')
            }
        }
        if ($hasDelayedSnapshot) {
            $delayedExists = if ($null -ne $entry.PSObject.Properties['DelayedAutoStartExists']) { [bool]$entry.DelayedAutoStartExists } else { $true }
            if ($delayedExists -ne $delayedPresent -or ($delayedExists -and (
                $serviceRegistry.GetValueKind('DelayedAutoStart') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
                $actualDelayed -isnot [int] -or $actualDelayed -ne [int]$entry.DelayedAutoStart))) {
                throw ('Не восстановлены тип, наличие или значение DelayedAutoStart службы ' + $entry.Name + '.')
            }
        }
    }
    if ($allServicesRestored) { break }
    Start-Sleep -Milliseconds 500
} while ((Get-Date) -lt $deadline)
if (-not $allServicesRestored) { throw 'Windows не подтвердила восстановление исходных состояний служб обновления.' }

if ($null -ne $document.Tasks) {
    foreach ($entry in @($document.Tasks)) {
        $currentTask = Get-ScheduledTask -TaskName $entry.TaskName -TaskPath $entry.TaskPath -ErrorAction Stop
        if ($entry.Enabled -and [string]$currentTask.State -eq 'Disabled') {
            Enable-ScheduledTask -TaskName $entry.TaskName -TaskPath $entry.TaskPath -ErrorAction Stop | Out-Null
        } elseif (-not $entry.Enabled -and [string]$currentTask.State -ne 'Disabled') {
            Disable-ScheduledTask -TaskName $entry.TaskName -TaskPath $entry.TaskPath -ErrorAction Stop | Out-Null
        }
    }
    foreach ($entry in @($document.Tasks)) {
        $currentTask = Get-ScheduledTask -TaskName $entry.TaskName -TaskPath $entry.TaskPath -ErrorAction Stop
        $isEnabled = [string]$currentTask.State -ne 'Disabled'
        if ($isEnabled -ne [bool]$entry.Enabled) {
            throw ('Windows не подтвердила восстановление задачи ' + $entry.TaskPath + $entry.TaskName + '.')
        }
    }
}
$hostsPath = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
$hostsFileExistsNow = Test-Path -LiteralPath $hostsPath -ErrorAction Stop
if ($null -ne $document.PSObject.Properties['HostsFileExisted'] -and
    [bool]$document.HostsFileExisted -and -not $hostsFileExistsNow) {
    throw 'Файл hosts отсутствует, хотя существовал до отключения Windows Update. Исходное содержимое нельзя восстановить автоматически; резервная копия сохранена.'
}
if ($hostsFileExistsNow) {
    $hostsBytes = [IO.File]::ReadAllBytes($hostsPath)
    $markerEncoding = [Text.Encoding]::ASCII
    if ($hostsBytes.Length -ge 4 -and $hostsBytes[0] -eq 0 -and $hostsBytes[1] -eq 0 -and $hostsBytes[2] -eq 254 -and $hostsBytes[3] -eq 255) {
        $markerEncoding = [Text.Encoding]::GetEncoding(12001)
    } elseif ($hostsBytes.Length -ge 4 -and $hostsBytes[0] -eq 255 -and $hostsBytes[1] -eq 254 -and $hostsBytes[2] -eq 0 -and $hostsBytes[3] -eq 0) {
        $markerEncoding = [Text.Encoding]::UTF32
    } elseif ($hostsBytes.Length -ge 2 -and $hostsBytes[0] -eq 254 -and $hostsBytes[1] -eq 255) {
        $markerEncoding = [Text.Encoding]::BigEndianUnicode
    } elseif ($hostsBytes.Length -ge 2 -and $hostsBytes[0] -eq 255 -and $hostsBytes[1] -eq 254) {
        $markerEncoding = [Text.Encoding]::Unicode
    }
    $startMarker = $markerEncoding.GetBytes('# BEGIN ASSISTANT WINDOWS UPDATE BLOCK')
    $endMarker = $markerEncoding.GetBytes('# END ASSISTANT WINDOWS UPDATE BLOCK')
    function Find-BytePattern {
        param([byte[]]$Bytes, [byte[]]$Pattern, [int]$Offset)
        for ($i = $Offset; $i -le $Bytes.Length - $Pattern.Length; $i++) {
            $matches = $true
            for ($j = 0; $j -lt $Pattern.Length; $j++) {
                if ($Bytes[$i + $j] -ne $Pattern[$j]) { $matches = $false; break }
            }
            if ($matches) { return $i }
        }
        return -1
    }
    $newlineBytes = $markerEncoding.GetBytes([Environment]::NewLine)
    $startIndex = Find-BytePattern -Bytes $hostsBytes -Pattern $startMarker -Offset 0
    if ($startIndex -ge 0) {
        $endIndex = Find-BytePattern -Bytes $hostsBytes -Pattern $endMarker -Offset ($startIndex + $startMarker.Length)
        if ($endIndex -lt 0) { throw 'Блок Assistant в hosts повреждён: отсутствует завершающий маркер.' }
        $removeEnd = $endIndex + $endMarker.Length
        $removeStart = $startIndex
        $hasHostsFormattingSnapshot = $null -ne $document.PSObject.Properties['HostsHadContent'] -and
            $null -ne $document.PSObject.Properties['HostsHadTrailingNewline']
        if ($hasHostsFormattingSnapshot -and [bool]$document.HostsHadContent -and -not [bool]$document.HostsHadTrailingNewline -and
            $removeStart -ge $newlineBytes.Length) {
            $previousNewline = $removeStart - $newlineBytes.Length
            if ((Find-BytePattern -Bytes $hostsBytes -Pattern $newlineBytes -Offset $previousNewline) -eq $previousNewline) {
                $removeStart -= $newlineBytes.Length
            }
        }
        if ($removeEnd + $newlineBytes.Length -le $hostsBytes.Length -and
            (Find-BytePattern -Bytes $hostsBytes -Pattern $newlineBytes -Offset $removeEnd) -eq $removeEnd) {
            $removeEnd += $newlineBytes.Length
        }
        $suffixLength = $hostsBytes.Length - $removeEnd
        $cleanBytes = New-Object byte[] ($hostsBytes.Length - ($removeEnd - $removeStart))
        [Array]::Copy($hostsBytes, 0, $cleanBytes, 0, $removeStart)
        [Array]::Copy($hostsBytes, $removeEnd, $cleanBytes, $removeStart, $suffixLength)
        [IO.File]::WriteAllBytes($hostsPath, $cleanBytes)
    }
    $verifyBytes = [IO.File]::ReadAllBytes($hostsPath)
    if ((Find-BytePattern -Bytes $verifyBytes -Pattern $startMarker -Offset 0) -ge 0) {
        throw 'Не удалось удалить собственный блок Assistant из hosts.'
    }
}
foreach ($item in $document.Registry) {
    $key = if (Test-Path -LiteralPath $item.Path -ErrorAction Stop) {
        Get-ItemProperty -LiteralPath $item.Path -ErrorAction Stop
    } else {
        $null
    }
    $property = if ($null -eq $key) { $null } else { $key.PSObject.Properties[$item.Name] }
    if ($item.Exists) {
        $expectedKind = if ($null -ne $item.PSObject.Properties['Kind']) { [string]$item.Kind } else { 'DWord' }
        $actualKey = Get-Item -LiteralPath $item.Path -ErrorAction Stop
        if ($null -eq $property -or $actualKey.GetValueKind($item.Name).ToString() -ne $expectedKind -or
            $actualKey.GetValue($item.Name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames) -ne $item.Value) {
            throw ('Не восстановлена политика ' + $item.Name)
        }
    }
    if (-not $item.Exists -and $null -ne $property) { throw ('Политика ' + $item.Name + ' должна отсутствовать после восстановления.') }
}
if ($null -ne $document.RegistryKeys) {
    foreach ($entry in @($document.RegistryKeys | Where-Object { -not $_.Exists } | Sort-Object { $_.Path.Length } -Descending)) {
        if (Test-Path -LiteralPath $entry.Path -ErrorAction Stop) {
            $key = Get-Item -LiteralPath $entry.Path -ErrorAction Stop
            if ($key.ValueCount -eq 0 -and $key.SubKeyCount -eq 0) {
                Remove-Item -LiteralPath $entry.Path -Force -ErrorAction Stop
            }
        }
    }
    foreach ($entry in @($document.RegistryKeys)) {
        $existsNow = Test-Path -LiteralPath $entry.Path -ErrorAction Stop
        if ([bool]$entry.Exists -ne $existsNow) {
            throw ('Не восстановлено исходное наличие раздела реестра ' + $entry.Path)
        }
    }
}
Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
";
        await RunElevatedPowerShellAsync(script);
        if (FileExistsStrict(WindowsUpdateDisableBackupPath))
            throw new InvalidOperationException("Резервная копия Windows Update не удалена после восстановления.");
    }



    public async Task<DirectorySizeSnapshot> GetWindowsUpdateCacheSizeAsync()
    {
        const string script = @"
$paths = @(
    (Join-Path $env:windir 'SoftwareDistribution\Download'),
    (Join-Path $env:windir 'ServiceProfiles\NetworkService\AppData\Local\Microsoft\Windows\DeliveryOptimization\Cache')
)
[long]$total = 0
[int]$skipped = 0
foreach ($root in $paths) {
    try {
        $rootAttributes = [System.IO.File]::GetAttributes($root)
        if (($rootAttributes -band [System.IO.FileAttributes]::Directory) -eq 0) { continue }
        if (($rootAttributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
            $skipped++
            continue
        }
    } catch [System.IO.FileNotFoundException] { continue }
      catch [System.IO.DirectoryNotFoundException] { continue }
      catch [System.UnauthorizedAccessException] { $skipped++; continue }
      catch [System.IO.IOException] { $skipped++; continue }

    $pending = New-Object 'System.Collections.Generic.Stack[string]'
    $pending.Push($root)
    while ($pending.Count -gt 0) {
        $directory = $pending.Pop()
        try {
            foreach ($file in [System.IO.Directory]::EnumerateFiles($directory)) {
                try {
                    $attributes = [System.IO.File]::GetAttributes($file)
                    if (($attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) { $skipped++; continue }
                    $length = ([System.IO.FileInfo]::new($file)).Length
                    $total = [long]($total + $length)
                }
                catch [System.IO.FileNotFoundException] { }
                catch [System.IO.DirectoryNotFoundException] { }
                catch [System.UnauthorizedAccessException] { $skipped++ }
                catch [System.IO.IOException] { $skipped++ }
            }
        }
        catch [System.IO.DirectoryNotFoundException] { }
        catch [System.UnauthorizedAccessException] { $skipped++ }
        catch [System.IO.IOException] { $skipped++ }

        try {
            foreach ($child in [System.IO.Directory]::EnumerateDirectories($directory)) {
                try {
                    $attributes = [System.IO.File]::GetAttributes($child)
                    if (($attributes -band [System.IO.FileAttributes]::ReparsePoint) -eq 0) {
                        $pending.Push($child)
                    } else {
                        $skipped++
                    }
                }
                catch [System.IO.FileNotFoundException] { }
                catch [System.IO.DirectoryNotFoundException] { }
                catch [System.UnauthorizedAccessException] { $skipped++ }
                catch [System.IO.IOException] { $skipped++ }
            }
        }
        catch [System.IO.DirectoryNotFoundException] { }
        catch [System.UnauthorizedAccessException] { $skipped++ }
        catch [System.IO.IOException] { $skipped++ }
    }
}
Write-Output ($total.ToString([Globalization.CultureInfo]::InvariantCulture) + '|' +
    $skipped.ToString([Globalization.CultureInfo]::InvariantCulture))
";
        var output = (await RunElevatedPowerShellWithOutputAsync(script)).Trim();
        var values = output.Split('|');
        if (values.Length != 2 ||
            !long.TryParse(values[0], System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var totalBytes) || totalBytes < 0 ||
            !int.TryParse(values[1], System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var skippedEntries) || skippedEntries < 0)
            throw new InvalidOperationException("Windows вернула некорректный размер кэша обновлений.");
        return new DirectorySizeSnapshot(totalBytes, skippedEntries);
    }

    public Task ClearWindowsUpdateCacheAsync() => RunElevatedPowerShellAsync(@"
$serviceStates = @()
$operationError = $null
$restoreErrors = @()
try {
    foreach ($name in @('wuauserv', 'DoSvc')) {
        $service = Get-CimInstance Win32_Service -Filter (""Name='"" + $name + ""'"") -ErrorAction Stop
        if ($null -eq $service) {
            if ($name -eq 'wuauserv') { throw 'Служба Windows Update не найдена.' }
            continue
        }
        if ($service.State -notin @('Running', 'Stopped')) {
            throw ('Очистка кэша отменена: служба ' + $name + ' находится в переходном или неподдерживаемом состоянии: ' + $service.State)
        }
        if ($service.State -eq 'Running' -and $service.StartMode -eq 'Disabled') {
            throw ('Очистка кэша отменена: служба ' + $name + ' работает при отключённом типе запуска. Assistant не сможет гарантировать восстановление её работы после остановки.')
        }
        $serviceStates += [pscustomobject]@{
            Name = $name
            WasRunning = ($service.State -eq 'Running')
            StartMode = [string]$service.StartMode
        }
    }

    foreach ($state in $serviceStates) {
        if (-not $state.WasRunning) { continue }
        Stop-Service -Name $state.Name -Force -ErrorAction Stop
        $deadline = (Get-Date).AddSeconds(30)
        do {
            $current = Get-CimInstance Win32_Service -Filter (""Name='"" + $state.Name + ""'"") -ErrorAction Stop
            if ($current.State -eq 'Stopped') { break }
            if ($current.State -notin @('Stop Pending', 'Running')) {
                throw ('Неожиданное состояние службы ' + $state.Name + ' при остановке: ' + $current.State)
            }
            Start-Sleep -Milliseconds 500
        } while ((Get-Date) -lt $deadline)
        if ($current.State -ne 'Stopped') {
            throw ('Не удалось остановить службу ' + $state.Name + '. Состояние: ' + $current.State)
        }
    }

    function Remove-CacheEntry {
        param([Parameter(Mandatory = $true)][string]$Path)
        $entry = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
        if (($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            Remove-Item -LiteralPath $Path -Force -ErrorAction Stop
            return
        }
        if ($entry.PSIsContainer) {
            foreach ($child in @(Get-ChildItem -LiteralPath $Path -Force -ErrorAction Stop)) {
                Remove-CacheEntry -Path $child.FullName
            }
        }
        Remove-Item -LiteralPath $Path -Force -ErrorAction Stop
    }
    $cachePaths = @(
        (Join-Path $env:windir 'SoftwareDistribution\Download'),
        (Join-Path $env:windir 'ServiceProfiles\NetworkService\AppData\Local\Microsoft\Windows\DeliveryOptimization\Cache')
    )
    foreach ($cachePath in $cachePaths) {
        $cacheRoot = $null
        try {
            $cacheRoot = Get-Item -LiteralPath $cachePath -Force -ErrorAction Stop
        }
        catch [System.Management.Automation.ItemNotFoundException] {
            continue
        }
        catch [System.IO.FileNotFoundException] {
            continue
        }
        catch [System.IO.DirectoryNotFoundException] {
            continue
        }

        if (-not $cacheRoot.PSIsContainer) {
            throw ('Очистка отменена: путь кэша не является каталогом: ' + $cachePath)
        }
        if (($cacheRoot.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
            throw ('Очистка отменена: каталог кэша является точкой повторной обработки: ' + $cachePath)
        }
        foreach ($child in @(Get-ChildItem -LiteralPath $cachePath -Force -ErrorAction Stop)) {
            Remove-CacheEntry -Path $child.FullName
        }
        $remaining = @(Get-ChildItem -LiteralPath $cachePath -Force -ErrorAction Stop)
        if ($remaining.Count -gt 0) {
            throw ('После очистки в кэше ' + $cachePath + ' осталось объектов: ' + $remaining.Count)
        }
    }
}
catch {
    $operationError = $_
}
finally {
    foreach ($state in $serviceStates) {
        if (-not $state.WasRunning) { continue }
        try {
            $current = Get-CimInstance Win32_Service -Filter (""Name='"" + $state.Name + ""'"") -ErrorAction Stop
            if ($current.StartMode -eq 'Disabled') {
                throw ('Служба ' + $state.Name + ' переведена в Disabled извне; Assistant не будет принудительно менять этот режим.')
            }
            if ($current.State -ne 'Running') {
                Start-Service -Name $state.Name -ErrorAction Stop
            }
            $deadline = (Get-Date).AddSeconds(30)
            do {
                $restored = Get-CimInstance Win32_Service -Filter (""Name='"" + $state.Name + ""'"") -ErrorAction Stop
                if ($restored.State -eq 'Running') { break }
                if ($restored.State -notin @('Start Pending', 'Stopped')) {
                    throw ('Неожиданное состояние службы ' + $state.Name + ' при восстановлении: ' + $restored.State)
                }
                Start-Sleep -Milliseconds 500
            } while ((Get-Date) -lt $deadline)
            if ($restored.State -ne 'Running') {
                throw ('Не удалось восстановить работу службы ' + $state.Name + '. Состояние: ' + $restored.State)
            }
        }
        catch {
            $restoreErrors += ($state.Name + ': ' + $_.Exception.Message)
        }
    }
}
if ($null -ne $operationError -and $restoreErrors.Count -gt 0) {
    throw ('Очистка кэша не выполнена: ' + $operationError.Exception.Message +
        '. Кроме того, не удалось восстановить службы: ' + ($restoreErrors -join '; '))
}
if ($restoreErrors.Count -gt 0) {
    throw ('Не удалось восстановить службы после очистки кэша: ' + ($restoreErrors -join '; '))
}
if ($null -ne $operationError) {
    throw ('Очистка кэша не выполнена: ' + $operationError.Exception.Message)
}
");

    public Task SetDriverUpdatesDisabledAsync(bool disabled) => RunElevatedPowerShellAsync(@"
$path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate'
$name = 'ExcludeWUDriversInQualityUpdate'
$keyExisted = Test-Path -LiteralPath $path -ErrorAction Stop
$key = if ($keyExisted) { Get-Item -LiteralPath $path -ErrorAction Stop } else { $null }
$hadValue = $null -ne $key -and $key.GetValueNames() -contains $name
$previousValue = if ($hadValue) { $key.GetValue($name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames) } else { $null }
$previousKind = if ($hadValue) { $key.GetValueKind($name) } else { [Microsoft.Win32.RegistryValueKind]::DWord }
try {
    New-Item -Path $path -Force -ErrorAction Stop | Out-Null
    $requestedValue = if (" + (disabled ? "$true" : "$false") + @") { 1 } else { 0 }
    New-ItemProperty -LiteralPath $path -Name $name -PropertyType DWord -Value $requestedValue -Force -ErrorAction Stop | Out-Null
    $verify = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($verify.GetValueKind($name) -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
        $verify.GetValue($name) -isnot [int] -or $verify.GetValue($name) -ne $requestedValue) {
        throw 'Windows не подтвердила политику обновления драйверов.'
    }
}
catch {
    $applyError = $_.Exception.Message
    try {
        $restoreKey = if (Test-Path -LiteralPath $path -ErrorAction Stop) { Get-Item -LiteralPath $path -ErrorAction Stop } else { $null }
        if ($hadValue) {
            if ($null -eq $restoreKey) { New-Item -Path $path -Force -ErrorAction Stop | Out-Null; $restoreKey = Get-Item -LiteralPath $path -ErrorAction Stop }
            $restoreKey.SetValue($name, $previousValue, $previousKind)
        } elseif ($null -ne $restoreKey -and $restoreKey.GetValueNames() -contains $name) {
            $restoreKey.DeleteValue($name, $false)
        }
        $verifyRestore = if (Test-Path -LiteralPath $path -ErrorAction Stop) { Get-Item -LiteralPath $path -ErrorAction Stop } else { $null }
        $existsAfter = $null -ne $verifyRestore -and $verifyRestore.GetValueNames() -contains $name
        if ($existsAfter -ne [bool]$hadValue) { throw 'Исходное наличие политики обновления драйверов не восстановлено.' }
        if ($hadValue -and ($verifyRestore.GetValueKind($name) -ne $previousKind -or
            $verifyRestore.GetValue($name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames) -ne $previousValue)) {
            throw 'Исходное значение политики обновления драйверов не восстановлено.'
        }
        if (-not $keyExisted -and $null -ne $verifyRestore -and $verifyRestore.ValueCount -eq 0 -and $verifyRestore.SubKeyCount -eq 0) {
            Remove-Item -LiteralPath $path -Force -ErrorAction Stop
        }
    }
    catch {
        throw ($applyError + ' Откат политики обновления драйверов не подтверждён: ' + $_.Exception.Message)
    }
    throw ('Политика обновления драйверов не изменена; исходное значение восстановлено. Причина: ' + $applyError)
}");

    public Task SetReservedStorageDisabledAsync(bool disabled) => RunElevatedPowerShellAsync(@"
$requestedState = '" + (disabled ? "Disabled" : "Enabled") + @"'
$before = Get-WindowsReservedStorageState -ErrorAction Stop
if ($null -eq $before -or [string]$before.ReservedStorageState -notin @('Enabled', 'Disabled')) {
    throw 'Не удалось надёжно определить исходное состояние Reserved Storage.'
}
$previousState = [string]$before.ReservedStorageState
try {
    Set-WindowsReservedStorageState -State $requestedState -Online -ErrorAction Stop | Out-Null
    $actualState = [string](Get-WindowsReservedStorageState -ErrorAction Stop).ReservedStorageState
    if ($actualState -ne $requestedState) {
        throw ('Windows не подтвердила состояние Reserved Storage. Запрошено: ' + $requestedState + '; фактически: ' + $actualState)
    }
}
catch {
    $applyError = $_.Exception.Message
    try {
        $current = Get-WindowsReservedStorageState -ErrorAction Stop
        if ([string]$current.ReservedStorageState -ne $previousState) {
            Set-WindowsReservedStorageState -State $previousState -Online -ErrorAction Stop | Out-Null
        }
        $verifyRestore = [string](Get-WindowsReservedStorageState -ErrorAction Stop).ReservedStorageState
        if ($verifyRestore -ne $previousState) {
            throw ('Исходное состояние Reserved Storage не восстановлено: ' + $verifyRestore)
        }
    }
    catch {
        throw ($applyError + ' Откат Reserved Storage не подтверждён: ' + $_.Exception.Message)
    }
    throw ('Reserved Storage не изменено; исходное состояние восстановлено. Причина: ' + $applyError)
}
");

    public Task SetTargetReleaseVersionAsync(string version)
    {
        string[] supportedVersions =
        [
            "1607", "1709", "1809", "1909", "2004",
            "20H2", "21H2", "22H2", "23H2", "24H2", "25H2", "26H2"
        ];
        if (!supportedVersions.Contains(version, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("Выберите поддерживаемую версию Windows.", nameof(version));

        var backupPath = TargetReleaseVersionBackupPath.Replace("'", "''");
        var script = "$requestedVersion = '" + version + @"'
$backupPath = '" + backupPath + @"'
$path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate'
$osPath = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
$os = Get-ItemProperty -LiteralPath $osPath -Name CurrentBuildNumber -ErrorAction Stop
$build = 0
if (-not [int]::TryParse([string]$os.CurrentBuildNumber, [ref]$build)) {
    throw 'Не удалось определить номер сборки Windows для выбора ProductVersion.'
}
$productVersion = if ($build -ge 22000) { 'Windows 11' } else { 'Windows 10' }
$keyExisted = Test-Path -LiteralPath $path -ErrorAction Stop
$key = if ($keyExisted) { Get-Item -LiteralPath $path -ErrorAction Stop } else { $null }
$names = @('ProductVersion', 'TargetReleaseVersion', 'TargetReleaseVersionInfo')
$saved = foreach ($name in $names) {
    $exists = $null -ne $key -and $key.GetValueNames() -contains $name
    $kind = if ($exists) { $key.GetValueKind($name).ToString() } else { $null }
    if ($exists -and $kind -notin @('String', 'ExpandString', 'DWord', 'QWord')) {
        throw ('Исходный тип параметра ' + $name + ' не поддерживается безопасным резервированием: ' + $kind)
    }
    [pscustomobject]@{
        Name = $name
        Exists = $exists
        Kind = $kind
        Value = if ($exists) { $key.GetValue($name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames) } else { $null }
    }
}

$backupCreated = $false
if (Test-Path -LiteralPath $backupPath -ErrorAction Stop) {
    $existingBackup = Get-Content -LiteralPath $backupPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
    $existingNames = @($existingBackup.Values | ForEach-Object { [string]$_.Name } | Sort-Object)
    if ($existingBackup.KeyExisted -isnot [bool] -or
        @($existingBackup.Values).Count -ne 3 -or
        ($existingNames -join '|') -ne 'ProductVersion|TargetReleaseVersion|TargetReleaseVersionInfo') {
        throw 'Резервная копия целевого выпуска повреждена или имеет неизвестную структуру. Изменение заблокировано.'
    }
    foreach ($item in @($existingBackup.Values)) {
        if ($item.Exists -isnot [bool] -or
            ($item.Exists -and [string]$item.Kind -notin @('String', 'ExpandString', 'DWord', 'QWord'))) {
            throw ('Резервная копия параметра ' + $item.Name + ' имеет неизвестный формат. Изменение заблокировано.')
        }
    }
    if (-not $existingBackup.KeyExisted -and @($existingBackup.Values | Where-Object { $_.Exists }).Count -gt 0) {
        throw 'Резервная копия целевого выпуска противоречива: значения указаны для отсутствовавшего раздела.'
    }
} else {
    $backupDirectory = Split-Path -Parent $backupPath
    New-Item -ItemType Directory -Path $backupDirectory -Force -ErrorAction Stop | Out-Null
    $backupDocument = [pscustomobject]@{ KeyExisted = [bool]$keyExisted; Values = @($saved) }
    $temporaryBackupPath = $backupPath + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
    try {
        $backupJson = $backupDocument | ConvertTo-Json -Depth 8 -ErrorAction Stop
        [IO.File]::WriteAllText($temporaryBackupPath, $backupJson, [Text.UTF8Encoding]::new($false))
        Move-Item -LiteralPath $temporaryBackupPath -Destination $backupPath -ErrorAction Stop
        $backupCreated = $true
    }
    finally {
        if (Test-Path -LiteralPath $temporaryBackupPath) {
            Remove-Item -LiteralPath $temporaryBackupPath -Force -ErrorAction SilentlyContinue
        }
    }
}

try {
    New-Item -Path $path -Force -ErrorAction Stop | Out-Null
    New-ItemProperty -LiteralPath $path -Name ProductVersion -PropertyType String -Value $productVersion -Force -ErrorAction Stop | Out-Null
    New-ItemProperty -LiteralPath $path -Name TargetReleaseVersion -PropertyType DWord -Value 1 -Force -ErrorAction Stop | Out-Null
    New-ItemProperty -LiteralPath $path -Name TargetReleaseVersionInfo -PropertyType String -Value $requestedVersion -Force -ErrorAction Stop | Out-Null
    $verify = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($verify.GetValueKind('ProductVersion') -ne [Microsoft.Win32.RegistryValueKind]::String -or
        $verify.GetValue('ProductVersion') -isnot [string] -or
        $verify.GetValue('ProductVersion') -ne $productVersion -or
        $verify.GetValueKind('TargetReleaseVersion') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
        $verify.GetValue('TargetReleaseVersion') -isnot [int] -or
        $verify.GetValue('TargetReleaseVersion') -ne 1 -or
        $verify.GetValueKind('TargetReleaseVersionInfo') -ne [Microsoft.Win32.RegistryValueKind]::String -or
        $verify.GetValue('TargetReleaseVersionInfo') -isnot [string] -or
        $verify.GetValue('TargetReleaseVersionInfo') -ne $requestedVersion) {
        throw 'Windows не подтвердила типы и значения политики целевого выпуска.'
    }
}
catch {
    $applyError = $_.Exception.Message
    try {
        $restore = if (Test-Path -LiteralPath $path -ErrorAction Stop) { Get-Item -LiteralPath $path -ErrorAction Stop } else { $null }
        if ($null -eq $restore -and $keyExisted) {
            New-Item -Path $path -Force -ErrorAction Stop | Out-Null
            $restore = Get-Item -LiteralPath $path -ErrorAction Stop
        }
        foreach ($item in $saved) {
            if ($item.Exists) {
                $kind = [Enum]::Parse([Microsoft.Win32.RegistryValueKind], [string]$item.Kind)
                $typedValue = switch ([string]$item.Kind) {
                    'DWord' { [int]$item.Value }
                    'QWord' { [long]$item.Value }
                    default { [string]$item.Value }
                }
                $restore.SetValue($item.Name, $typedValue, $kind)
            } elseif ($null -ne $restore -and $restore.GetValueNames() -contains $item.Name) {
                $restore.DeleteValue($item.Name, $false)
            }
        }
        $verifyRestore = if (Test-Path -LiteralPath $path -ErrorAction Stop) { Get-Item -LiteralPath $path -ErrorAction Stop } else { $null }
        foreach ($item in $saved) {
            $existsNow = $null -ne $verifyRestore -and $verifyRestore.GetValueNames() -contains $item.Name
            if ($existsNow -ne [bool]$item.Exists) { throw ('Не удалось откатить значение ' + $item.Name) }
            if ($item.Exists -and ($verifyRestore.GetValueKind($item.Name).ToString() -ne $item.Kind -or
                $verifyRestore.GetValue($item.Name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames) -ne $item.Value)) {
                throw ('Откат значения ' + $item.Name + ' не подтверждён.')
            }
        }
        if (-not $keyExisted -and $null -ne $verifyRestore -and $verifyRestore.ValueCount -eq 0 -and $verifyRestore.SubKeyCount -eq 0) {
            Remove-Item -LiteralPath $path -Force -ErrorAction Stop
        }
        if ($backupCreated) {
            Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
        }
    }
    catch {
        throw ($applyError + ' Откат политики целевого выпуска не завершился: ' + $_.Exception.Message + '. Резервная копия сохранена: ' + $backupPath)
    }
    throw ('Политика целевого выпуска не применена; исходные значения восстановлены. Причина: ' + $applyError)
}";
        return RunElevatedPowerShellAsync(script);
    }

    public Task ClearTargetReleaseVersionAsync()
    {
        var backupPath = TargetReleaseVersionBackupPath.Replace("'", "''");
        var script = "$backupPath = '" + backupPath + @"'
$path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate'
$names = @('ProductVersion', 'TargetReleaseVersion', 'TargetReleaseVersionInfo')
$keyExisted = Test-Path -LiteralPath $path -ErrorAction Stop
$key = if ($keyExisted) { Get-Item -LiteralPath $path -ErrorAction Stop } else { $null }
$current = foreach ($name in $names) {
    $exists = $null -ne $key -and $key.GetValueNames() -contains $name
    $kind = if ($exists) { $key.GetValueKind($name).ToString() } else { $null }
    if ($exists -and $kind -notin @('String', 'ExpandString', 'DWord', 'QWord')) {
        throw ('Текущий тип параметра ' + $name + ' не поддерживается безопасным откатом: ' + $kind)
    }
    [pscustomobject]@{
        Name = $name
        Exists = $exists
        Kind = $kind
        Value = if ($exists) { $key.GetValue($name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames) } else { $null }
    }
}
$hasBackup = Test-Path -LiteralPath $backupPath -ErrorAction Stop
$originalKeyExisted = $false
$originalValues = @()
if ($hasBackup) {
    $backup = Get-Content -LiteralPath $backupPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
    $backupNames = @($backup.Values | ForEach-Object { [string]$_.Name } | Sort-Object)
    if ($backup.KeyExisted -isnot [bool] -or @($backup.Values).Count -ne 3 -or
        ($backupNames -join '|') -ne 'ProductVersion|TargetReleaseVersion|TargetReleaseVersionInfo') {
        throw 'Резервная копия целевого выпуска повреждена или имеет неизвестную структуру. Реестр не изменён.'
    }
    foreach ($item in @($backup.Values)) {
        if ($item.Exists -isnot [bool] -or
            ($item.Exists -and [string]$item.Kind -notin @('String', 'ExpandString', 'DWord', 'QWord'))) {
            throw ('Резервная копия параметра ' + $item.Name + ' имеет неизвестный формат. Реестр не изменён.')
        }
    }
    if (-not $backup.KeyExisted -and @($backup.Values | Where-Object { $_.Exists }).Count -gt 0) {
        throw 'Резервная копия целевого выпуска противоречива: значения указаны для отсутствовавшего раздела.'
    }
    $originalKeyExisted = [bool]$backup.KeyExisted
    $originalValues = @($backup.Values)
}

function Restore-TargetReleaseSnapshot {
    param([bool]$KeyExisted, [object[]]$Values)
    $restoreKey = if (Test-Path -LiteralPath $path -ErrorAction Stop) {
        Get-Item -LiteralPath $path -ErrorAction Stop
    } else { $null }
    if ($KeyExisted -and $null -eq $restoreKey) {
        New-Item -Path $path -Force -ErrorAction Stop | Out-Null
        $restoreKey = Get-Item -LiteralPath $path -ErrorAction Stop
    }
    foreach ($item in $Values) {
        if ($item.Exists) {
            if ([string]$item.Kind -notin @('String', 'ExpandString', 'DWord', 'QWord')) {
                throw ('Неподдерживаемый тип резервной копии параметра ' + $item.Name + ': ' + $item.Kind)
            }
            $kind = [Enum]::Parse([Microsoft.Win32.RegistryValueKind], [string]$item.Kind)
            $typedValue = switch ([string]$item.Kind) {
                'DWord' { [int]$item.Value }
                'QWord' { [long]$item.Value }
                default { [string]$item.Value }
            }
            $restoreKey.SetValue([string]$item.Name, $typedValue, $kind)
        } elseif ($null -ne $restoreKey -and $restoreKey.GetValueNames() -contains [string]$item.Name) {
            $restoreKey.DeleteValue([string]$item.Name, $false)
        }
    }
    if (-not $KeyExisted -and $null -ne $restoreKey -and $restoreKey.ValueCount -eq 0 -and $restoreKey.SubKeyCount -eq 0) {
        Remove-Item -LiteralPath $path -Force -ErrorAction Stop
        $restoreKey = $null
    }
    $verifyKey = if (Test-Path -LiteralPath $path -ErrorAction Stop) {
        Get-Item -LiteralPath $path -ErrorAction Stop
    } else { $null }
    if ($KeyExisted -and $null -eq $verifyKey) {
        throw 'Исходный раздел политики целевого выпуска не восстановлен.'
    }
    foreach ($item in $Values) {
        $existsNow = $null -ne $verifyKey -and $verifyKey.GetValueNames() -contains [string]$item.Name
        if ($existsNow -ne [bool]$item.Exists) {
            throw ('Исходное наличие параметра ' + $item.Name + ' не восстановлено.')
        }
        if ($item.Exists -and ($verifyKey.GetValueKind([string]$item.Name).ToString() -ne [string]$item.Kind -or
            $verifyKey.GetValue([string]$item.Name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames) -ne $item.Value)) {
            throw ('Исходное значение параметра ' + $item.Name + ' не восстановлено.')
        }
    }
}

try {
    if ($hasBackup) {
        Restore-TargetReleaseSnapshot -KeyExisted $originalKeyExisted -Values $originalValues
    } elseif ($null -ne $key) {
        foreach ($name in $names) {
            if ($key.GetValueNames() -contains $name) {
                Remove-ItemProperty -LiteralPath $path -Name $name -ErrorAction Stop
            }
        }
        $verify = Get-Item -LiteralPath $path -ErrorAction Stop
        $remaining = @($verify.GetValueNames() | Where-Object { $_ -in $names })
        if ($remaining.Count -gt 0) {
            throw ('Не удалось снять политику целевого выпуска: ' + ($remaining -join ', '))
        }
    }
    if ($hasBackup) {
        Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
    }
}
catch {
    $applyError = $_.Exception.Message
    try {
        Restore-TargetReleaseSnapshot -KeyExisted ([bool]$keyExisted) -Values @($current)
    }
    catch {
        throw ($applyError + ' Откат политики целевого выпуска не подтверждён: ' + $_.Exception.Message + '. Резервная копия сохранена: ' + $backupPath)
    }
    throw ('Политика целевого выпуска не снята; текущее состояние восстановлено. Причина: ' + $applyError)
}
";
        return RunElevatedPowerShellAsync(script);
    }

    public async Task<IReadOnlyList<UwpAppEntry>> GetUwpAppsAsync()
    {
        const string script = @"
$startApps = @(Get-StartApps -ErrorAction SilentlyContinue)
$packages = @(Get-AppxPackage -ErrorAction Stop | Sort-Object Name -Unique)
$packages | ForEach-Object {
    $package = $_
    $displayName = [string]$package.Name
    $familyName = [string]$package.PackageFamilyName
    if (-not [string]::IsNullOrWhiteSpace($familyName)) {
        foreach ($startApp in $startApps) {
            $appId = [string]$startApp.AppID
            if ($appId.StartsWith($familyName + '!', [System.StringComparison]::OrdinalIgnoreCase) -and
                -not [string]::IsNullOrWhiteSpace([string]$startApp.Name)) {
                $displayName = [string]$startApp.Name
                break
            }
        }
    }
    [pscustomobject]@{
        Name = [string]$package.Name
        PackageFullName = [string]$package.PackageFullName
        DisplayName = $displayName
    }
} | ConvertTo-Json -Compress
";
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
            var displayName = item.TryGetProperty("DisplayName", out var displayNameElement)
                ? displayNameElement.GetString()
                : null;
            if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(fullName))
                entries.Add(new UwpAppEntry(name, fullName, FriendlyName: displayName));
        }

        return entries.OrderBy(item => item.DisplayName, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public Task<bool> IsHyperVFeatureAvailableAsync()
    {
        using var searcher = new ManagementObjectSearcher(
            "SELECT Name FROM Win32_OptionalFeature WHERE Name='Microsoft-Hyper-V-All'");
        using var features = searcher.Get();
        foreach (ManagementObject feature in features)
        {
            using (feature)
                return Task.FromResult(true);
        }

        return Task.FromResult(false);
    }

    public async Task SetHyperVAsync(bool enabled)
    {
        if (!await IsHyperVFeatureAvailableAsync())
            throw new NotSupportedException("Компонент Hyper-V недоступен в этой редакции Windows.");

        var guardScript = enabled ? string.Empty : @"
$deviceGuard = Get-CimInstance -Namespace 'root\Microsoft\Windows\DeviceGuard' -ClassName Win32_DeviceGuard -ErrorAction Stop
if ($null -eq $deviceGuard) { throw 'Не удалось определить состояние VBS перед отключением компонента Hyper-V.' }
$localGuardPath = 'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard'
$policyGuardPath = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\DeviceGuard'
$localGuard = if (Test-Path -LiteralPath $localGuardPath -ErrorAction Stop) { Get-Item -LiteralPath $localGuardPath -ErrorAction Stop } else { $null }
$policyGuard = if (Test-Path -LiteralPath $policyGuardPath -ErrorAction Stop) { Get-Item -LiteralPath $policyGuardPath -ErrorAction Stop } else { $null }
$vbsConfigured = ($null -ne $localGuard -and $localGuard.GetValueNames() -contains 'EnableVirtualizationBasedSecurity' -and $localGuard.GetValue('EnableVirtualizationBasedSecurity') -eq 1) -or
    ($null -ne $policyGuard -and $policyGuard.GetValueNames() -contains 'EnableVirtualizationBasedSecurity' -and $policyGuard.GetValue('EnableVirtualizationBasedSecurity') -eq 1)
$lsaPath = 'HKLM:\SYSTEM\CurrentControlSet\Control\Lsa'
$lsaKey = if (Test-Path -LiteralPath $lsaPath -ErrorAction Stop) { Get-Item -LiteralPath $lsaPath -ErrorAction Stop } else { $null }
$lsaValue = if ($null -ne $lsaKey -and $lsaKey.GetValueNames() -contains 'LsaCfgFlags') { $lsaKey.GetValue('LsaCfgFlags') } else { 0 }
$credentialGuardConfigured = $lsaValue -in @(1, 2) -or ($null -ne $policyGuard -and $policyGuard.GetValueNames() -contains 'LsaCfgFlags' -and $policyGuard.GetValue('LsaCfgFlags') -in @(1, 2))
$hvciPath = 'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity'
$hvciKey = if (Test-Path -LiteralPath $hvciPath -ErrorAction Stop) { Get-Item -LiteralPath $hvciPath -ErrorAction Stop } else { $null }
$hvciConfigured = $null -ne $hvciKey -and $hvciKey.GetValueNames() -contains 'Enabled' -and $hvciKey.GetValue('Enabled') -in @(1, 2)
$hvciPolicyConfigured = $null -ne $policyGuard -and $policyGuard.GetValueNames() -contains 'HypervisorEnforcedCodeIntegrity' -and $policyGuard.GetValue('HypervisorEnforcedCodeIntegrity') -in @(1, 2)
if ($vbsConfigured -or $hvciConfigured -or $hvciPolicyConfigured -or [int]$deviceGuard.VirtualizationBasedSecurityStatus -gt 0 -or $credentialGuardConfigured) {
    throw 'Нельзя отключить компонент Hyper-V, пока VBS, целостность памяти или Credential Guard настроены/активны. Сначала отключите защиту штатным способом и восстановите её резервную копию.'
}
";
        await RunElevatedPowerShellAsync(guardScript + @"
$featureName = 'Microsoft-Hyper-V-All'
if (" + (enabled ? "$true" : "$false") + @") {
    $result = Enable-WindowsOptionalFeature -Online -FeatureName $featureName -All -NoRestart -ErrorAction Stop
    $state = [string](Get-WindowsOptionalFeature -Online -FeatureName $featureName -ErrorAction Stop).State
    if ($result.RestartNeeded -eq $true -or $state -eq 'EnablePending') { exit 3010 }
    if ($state -ne 'Enabled') { throw ('Hyper-V не включён. Состояние: ' + $state) }
} else {
    $result = Disable-WindowsOptionalFeature -Online -FeatureName $featureName -NoRestart -ErrorAction Stop
    $state = [string](Get-WindowsOptionalFeature -Online -FeatureName $featureName -ErrorAction Stop).State
    if ($result.RestartNeeded -eq $true -or $state -eq 'DisablePending') { exit 3010 }
    if ($state -notin @('Disabled', 'DisabledWithPayloadRemoved')) { throw ('Hyper-V не отключён. Состояние: ' + $state) }
}
");
    }


    public bool HasVbsConfigurationBackup() => FileExistsStrict(VbsConfigurationBackupPath);

    public async Task SetVbsAsync(bool enabled)
    {
        if (FileExistsStrict(HyperVForceDisableBackupPath))
            throw new InvalidOperationException(
                "Нельзя менять VBS, пока существует резервная копия принудительного изменения BCD. Сначала восстановите исходное состояние запуска гипервизора.");

        if (FileExistsStrict(VbsConfigurationBackupPath))
            throw new InvalidOperationException("Для VBS уже сохранена исходная конфигурация. Сначала восстановите её отдельной кнопкой; повторное изменение поверх резервной копии запрещено.");

        var backupPath = VbsConfigurationBackupPath.Replace("'", "''");
        var credentialGuardPreflight = enabled ? string.Empty : @"
$lsaPath = 'HKLM:\SYSTEM\CurrentControlSet\Control\Lsa'
$lsaKey = if (Test-Path -LiteralPath $lsaPath -ErrorAction Stop) { Get-Item -LiteralPath $lsaPath -ErrorAction Stop } else { $null }
$lsaValue = if ($null -ne $lsaKey -and $lsaKey.GetValueNames() -contains 'LsaCfgFlags') { $lsaKey.GetValue('LsaCfgFlags') } else { $null }
$deviceGuard = Get-CimInstance -Namespace 'root\Microsoft\Windows\DeviceGuard' -ClassName Win32_DeviceGuard -ErrorAction Stop
if ($null -eq $deviceGuard) { throw 'Не удалось определить состояние Credential Guard через Win32_DeviceGuard. Отключение VBS отменено.' }
$credentialGuardRunning = @($deviceGuard.SecurityServicesRunning) -contains 1
if ($lsaValue -eq 1 -or ($credentialGuardRunning -and ($lsaValue -isnot [int] -or $lsaValue -ne 2))) {
    throw 'Credential Guard защищён UEFI Lock либо его режим нельзя безопасно определить. Assistant не будет имитировать отключение: сначала проверьте и снимите UEFI Lock штатным способом Microsoft, затем повторите операцию.'
}
";
        var backupScript = "$backupPath = '" + backupPath + @"'
$managedPath = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\DeviceGuard'
$managedNames = @('EnableVirtualizationBasedSecurity', 'RequirePlatformSecurityFeatures', 'RequireMicrosoftSignedBootChain', 'LsaCfgFlags', 'HypervisorEnforcedCodeIntegrity', 'HVCIMATRequired', 'ConfigureSystemGuardLaunch', 'ConfigureKernelShadowStacks')
if (Test-Path -LiteralPath $managedPath -ErrorAction Stop) {
    $managedKey = Get-Item -LiteralPath $managedPath -ErrorAction Stop
    $managedSettings = @($managedNames | Where-Object { $managedKey.GetValueNames() -contains $_ })
    if ($managedSettings.Count -gt 0) {
        throw ('Настройки VBS управляются политикой Windows (' + ($managedSettings -join ', ') + '). Измените эту политику средствами Windows; Assistant не будет обходить её.')
    }
}
if (-not (Test-Path -LiteralPath $backupPath)) {
    $items = @(
        @{ Path = 'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard'; Name = 'EnableVirtualizationBasedSecurity' },
        @{ Path = 'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard'; Name = 'RequirePlatformSecurityFeatures' },
        @{ Path = 'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard'; Name = 'RequireMicrosoftSignedBootChain' },
        @{ Path = 'HKLM:\SYSTEM\CurrentControlSet\Control\Lsa'; Name = 'LsaCfgFlags' },
        @{ Path = 'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity'; Name = 'Enabled' }
    )
    $saved = @()
    foreach ($item in $items) {
        $pathExists = Test-Path -LiteralPath $item.Path -ErrorAction Stop
        $key = if ($pathExists) { Get-Item -LiteralPath $item.Path -ErrorAction Stop } else { $null }
        $exists = $null -ne $key -and $key.GetValueNames() -contains $item.Name
        $value = 0
        if ($exists) {
            if ($key.GetValueKind($item.Name) -ne [Microsoft.Win32.RegistryValueKind]::DWord) {
                throw ('Невозможно безопасно сохранить параметр VBS ' + $item.Name + ': ожидается DWORD.')
            }
            $rawValue = $key.GetValue($item.Name)
            if ($rawValue -isnot [int]) {
                throw ('Некорректный тип значения VBS ' + $item.Name + '.')
            }
            $validValues = switch ($item.Name) {
                'EnableVirtualizationBasedSecurity' { @(0, 1) }
                'RequirePlatformSecurityFeatures' { @(0, 1, 3) }
                'RequireMicrosoftSignedBootChain' { @(0, 1) }
                'LsaCfgFlags' { @(0, 1, 2) }
                'Enabled' { @(0, 1) }
                default { @() }
            }
            if ($rawValue -notin $validValues) {
                throw ('Невозможно безопасно сохранить неизвестное значение VBS ' + $item.Name + ': ' + $rawValue)
            }
            $value = $rawValue
        }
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
    $document = Get-Content -LiteralPath $backupPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
    $expectedRegistry = @(
        'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard|EnableVirtualizationBasedSecurity',
        'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard|RequirePlatformSecurityFeatures',
        'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard|RequireMicrosoftSignedBootChain',
        'HKLM:\SYSTEM\CurrentControlSet\Control\Lsa|LsaCfgFlags',
        'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity|Enabled'
    )
    if ($null -eq $document.Registry -or @($document.Registry).Count -ne $expectedRegistry.Count -or $document.BcdExists -isnot [bool]) {
        throw 'Существующая резервная копия VBS повреждена или несовместима. Изменение не выполнено.'
    }
    $seenRegistry = @()
    foreach ($item in $document.Registry) {
        $identity = [string]$item.Path + '|' + [string]$item.Name
        if ($identity -notin $expectedRegistry -or $identity -in $seenRegistry -or $item.Exists -isnot [bool]) {
            throw 'Существующая резервная копия VBS содержит неизвестные или повторяющиеся параметры. Изменение не выполнено.'
        }
        $seenRegistry += $identity
        if ($item.Exists) {
            if ($item.Value -isnot [int] -and $item.Value -isnot [long]) { throw ('Некорректное значение в резервной копии VBS: ' + $item.Name) }
            $allowed = switch ($item.Name) {
                'EnableVirtualizationBasedSecurity' { @(0, 1) }
                'RequirePlatformSecurityFeatures' { @(0, 1, 3) }
                'RequireMicrosoftSignedBootChain' { @(0, 1) }
                'LsaCfgFlags' { @(0, 1, 2) }
                'Enabled' { @(0, 1) }
            }
            if ($item.Value -notin $allowed) { throw ('Недопустимое сохранённое значение VBS: ' + $item.Name) }
        }
    }
    if ($document.BcdExists -and [string]$document.BcdValue -notin @('Auto', 'Off')) {
        throw 'Существующая резервная копия VBS содержит неизвестное значение BCD. Изменение не выполнено.'
    }
}
";
        var enableValue = enabled ? 1 : 0;
        var platformScript = enabled
            ? "$platformValue = 1\n$deviceGuard = Get-CimInstance -Namespace 'root\\Microsoft\\Windows\\DeviceGuard' -ClassName Win32_DeviceGuard -ErrorAction Stop\nif (@($deviceGuard.AvailableSecurityProperties) -contains 3) { $platformValue = 3 }\n"
            : "$platformValue = 0\n";
        var signedBootValue = enabled ? 1 : 0;
        var lsaOperation = enabled
            ? string.Empty
            : "    @{ Path = 'HKLM:\\SYSTEM\\CurrentControlSet\\Control\\Lsa'; Name = 'LsaCfgFlags'; Value = 0 },\n";
        var hvciValue = enabled ? 1 : 0;
        var hypervisor = enabled ? "auto" : "off";
        var applyScript = platformScript + "$values = @(\n" +
            "    @{ Path = 'HKLM:\\SYSTEM\\CurrentControlSet\\Control\\DeviceGuard'; Name = 'EnableVirtualizationBasedSecurity'; Value = " + enableValue + " },\n" +
            "    @{ Path = 'HKLM:\\SYSTEM\\CurrentControlSet\\Control\\DeviceGuard'; Name = 'RequirePlatformSecurityFeatures'; Value = $platformValue },\n" +
            "    @{ Path = 'HKLM:\\SYSTEM\\CurrentControlSet\\Control\\DeviceGuard'; Name = 'RequireMicrosoftSignedBootChain'; Value = " + signedBootValue + " },\n" +

            lsaOperation +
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
            await RunElevatedPowerShellAsync(credentialGuardPreflight + backupScript + Environment.NewLine + applyScript);
        }
        catch (OperationCanceledException cancellationException)
        {
            try
            {
                if (FileExistsStrict(VbsConfigurationBackupPath))
                    await RestoreVbsConfigurationAsync();
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Операция VBS была отменена, но восстановление исходной конфигурации не подтверждено. Резервная копия сохранена.",
                    cancellationException, rollbackException);
            }
            throw;
        }
        catch (Exception applyException)
        {
            try
            {
                if (FileExistsStrict(VbsConfigurationBackupPath))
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
        EnsureBackupRestoreOrder(
            VbsConfigurationBackupPath,
            HyperVForceDisableBackupPath,
            "VBS",
            "принудительного изменения BCD");

        if (!FileExistsStrict(VbsConfigurationBackupPath))
            throw new InvalidOperationException("Резервная копия конфигурации VBS не найдена.");
        var backupPath = VbsConfigurationBackupPath.Replace("'", "''");
        var script = "$backupPath = '" + backupPath + @"'
$document = Get-Content -LiteralPath $backupPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
$expectedRegistry = @(
    'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard|EnableVirtualizationBasedSecurity',
    'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard|RequirePlatformSecurityFeatures',
    'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard|RequireMicrosoftSignedBootChain',
    'HKLM:\SYSTEM\CurrentControlSet\Control\Lsa|LsaCfgFlags',
    'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity|Enabled'
)
if ($null -eq $document.Registry -or @($document.Registry).Count -ne $expectedRegistry.Count -or $document.BcdExists -isnot [bool]) {
    throw 'Резервная копия VBS имеет неверную структуру. Она сохранена без изменений.'
}
$seenRegistry = @()
foreach ($item in $document.Registry) {
    $identity = [string]$item.Path + '|' + [string]$item.Name
    if ($identity -notin $expectedRegistry -or $identity -in $seenRegistry -or $item.Exists -isnot [bool]) {
        throw 'Резервная копия VBS содержит неизвестные или повторяющиеся параметры. Она сохранена без изменений.'
    }
    $seenRegistry += $identity
    if ($item.Exists) {
        if ($item.Value -isnot [int] -and $item.Value -isnot [long]) { throw ('Некорректное значение в резервной копии VBS: ' + $item.Name) }
        $allowed = switch ($item.Name) {
            'EnableVirtualizationBasedSecurity' { @(0, 1) }
            'RequirePlatformSecurityFeatures' { @(0, 1, 3) }
            'RequireMicrosoftSignedBootChain' { @(0, 1) }
            'LsaCfgFlags' { @(0, 1, 2) }
            'Enabled' { @(0, 1, 2) }
        }
        if ($item.Value -notin $allowed) { throw ('Недопустимое сохранённое значение VBS: ' + $item.Name) }
    }
}
if ($document.BcdExists -and [string]$document.BcdValue -notin @('Auto', 'Off')) {
    throw 'Резервная копия VBS содержит неизвестное значение hypervisorlaunchtype. Она сохранена без изменений.'
}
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
    $pathExists = Test-Path -LiteralPath $item.Path -ErrorAction Stop
    $key = if ($pathExists) { Get-Item -LiteralPath $item.Path -ErrorAction Stop } else { $null }
    $exists = $null -ne $key -and $key.GetValueNames() -contains $item.Name
    if ($item.Exists -and (-not $exists -or $key.GetValueKind($item.Name) -ne [Microsoft.Win32.RegistryValueKind]::DWord -or [int]$key.GetValue($item.Name) -ne [int]$item.Value)) {
        throw ('Windows не подтвердила восстановление ' + $item.Name)
    }
    if (-not $item.Exists -and $exists) { throw ('Параметр ' + $item.Name + ' должен отсутствовать после восстановления.') }
}
Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
";
        await RunElevatedPowerShellAsync(script);
        if (FileExistsStrict(VbsConfigurationBackupPath))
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
$managedPath = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\DeviceGuard'
$managedValue = $null
if (Test-Path -LiteralPath $managedPath -ErrorAction Stop) {
    $managedKey = Get-Item -LiteralPath $managedPath -ErrorAction Stop
    if ($managedKey.GetValueNames() -contains 'HypervisorEnforcedCodeIntegrity') {
        $managedValue = $managedKey.GetValue('HypervisorEnforcedCodeIntegrity')
        if ($managedValue -isnot [int] -or $managedValue -notin @(0, 1, 2)) {
            throw 'Windows вернула некорректную политику HypervisorEnforcedCodeIntegrity.'
        }
    }
}
if ($null -ne $managedValue) {
    $configured = $managedValue -gt 0
} elseif ($null -ne $registryValue) {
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
        EnsureVbsBackupDoesNotConflict("изменить целостность памяти");

        const string path = "HKLM:\\SYSTEM\\CurrentControlSet\\Control\\DeviceGuard\\Scenarios\\HypervisorEnforcedCodeIntegrity";
        var value = enabled ? 1 : 0;
        var script = $@"
$managedPath = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\DeviceGuard'
if (Test-Path -LiteralPath $managedPath -ErrorAction Stop) {{
    $managedKey = Get-Item -LiteralPath $managedPath -ErrorAction Stop
    if ($managedKey.GetValueNames() -contains 'HypervisorEnforcedCodeIntegrity') {{
        throw 'Целостность памяти управляется политикой Windows. Измените эту политику средствами Windows; Assistant не будет обходить её.'
    }}
}}
$path = '{path}'
$name = 'Enabled'
$pathExists = Test-Path -LiteralPath $path -ErrorAction Stop
$key = if ($pathExists) {{ Get-Item -LiteralPath $path -ErrorAction Stop }} else {{ $null }}
$exists = $null -ne $key -and $key.GetValueNames() -contains $name
$previous = if ($exists) {{ $key.GetValue($name) }} else {{ $null }}
$previousKind = if ($exists) {{ $key.GetValueKind($name) }} else {{ $null }}
if ($exists -and ($previousKind -ne [Microsoft.Win32.RegistryValueKind]::DWord -or $previous -isnot [int])) {{
    throw 'Невозможно безопасно изменить целостность памяти: исходное значение Enabled имеет неожиданный тип.'
}}
try {{
    New-Item -Path $path -Force -ErrorAction Stop | Out-Null
    New-ItemProperty -Path $path -Name $name -PropertyType DWord -Value {value} -Force -ErrorAction Stop | Out-Null
    $actualKey = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($actualKey.GetValueKind($name) -ne [Microsoft.Win32.RegistryValueKind]::DWord -or $actualKey.GetValue($name) -ne {value}) {{
        throw 'Windows не подтвердила настройку целостности памяти.'
    }}
}}
catch {{
    $applyError = $_
    try {{
        if ($exists) {{
            New-Item -Path $path -Force -ErrorAction Stop | Out-Null
            New-ItemProperty -Path $path -Name $name -PropertyType DWord -Value ([int]$previous) -Force -ErrorAction Stop | Out-Null
        }} elseif (Test-Path -LiteralPath $path -ErrorAction Stop) {{
            $rollbackKey = Get-Item -LiteralPath $path -ErrorAction Stop
            if ($rollbackKey.GetValueNames() -contains $name) {{
                Remove-ItemProperty -LiteralPath $path -Name $name -ErrorAction Stop
            }}
        }}
        $rollbackPathExists = Test-Path -LiteralPath $path -ErrorAction Stop
        $rollbackKey = if ($rollbackPathExists) {{ Get-Item -LiteralPath $path -ErrorAction Stop }} else {{ $null }}
        $rollbackExists = $null -ne $rollbackKey -and $rollbackKey.GetValueNames() -contains $name
        if ($rollbackExists -ne $exists -or ($exists -and (
            $rollbackKey.GetValueKind($name) -ne $previousKind -or $rollbackKey.GetValue($name) -ne $previous
        ))) {{
            throw 'Windows не подтвердила восстановление исходного параметра целостности памяти.'
        }}
    }}
    catch {{
        throw ('Не удалось изменить целостность памяти: ' + $applyError.Exception.Message +
            '. Откат не подтверждён: ' + $_.Exception.Message)
    }}
    throw $applyError
}}
";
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
        var script = $@"
$path = '{path}'
$name = 'PreventDeviceEncryption'
$pathExists = Test-Path -LiteralPath $path -ErrorAction Stop
$key = if ($pathExists) {{ Get-Item -LiteralPath $path -ErrorAction Stop }} else {{ $null }}
$exists = $null -ne $key -and $key.GetValueNames() -contains $name
$previous = if ($exists) {{ $key.GetValue($name) }} else {{ $null }}
$previousKind = if ($exists) {{ $key.GetValueKind($name) }} else {{ $null }}
if ($exists -and ($previousKind -ne [Microsoft.Win32.RegistryValueKind]::DWord -or $previous -isnot [int] -or $previous -notin @(0, 1))) {{
    throw 'Невозможно безопасно изменить политику автошифрования: исходное значение имеет неожиданный тип или значение.'
}}
try {{
    if ({(prevented ? "$true" : "$false")}) {{
        New-Item -Path $path -Force -ErrorAction Stop | Out-Null
        New-ItemProperty -Path $path -Name $name -PropertyType DWord -Value 1 -Force -ErrorAction Stop | Out-Null
    }} elseif ($exists) {{
        Remove-ItemProperty -LiteralPath $path -Name $name -ErrorAction Stop
    }}

    $verifyPathExists = Test-Path -LiteralPath $path -ErrorAction Stop
    $verifyKey = if ($verifyPathExists) {{ Get-Item -LiteralPath $path -ErrorAction Stop }} else {{ $null }}
    $verifyExists = $null -ne $verifyKey -and $verifyKey.GetValueNames() -contains $name
    if ({(prevented ? "$true" : "$false")}) {{
        if (-not $verifyExists -or $verifyKey.GetValueKind($name) -ne [Microsoft.Win32.RegistryValueKind]::DWord -or $verifyKey.GetValue($name) -ne 1) {{
            throw 'Windows не подтвердила запрет автоматического шифрования.'
        }}
    }} elseif ($verifyExists) {{
        throw 'Windows не подтвердила снятие политики автоматического шифрования.'
    }}
}}
catch {{
    $applyError = $_
    try {{
        if ($exists) {{
            New-Item -Path $path -Force -ErrorAction Stop | Out-Null
            New-ItemProperty -Path $path -Name $name -PropertyType $previousKind -Value $previous -Force -ErrorAction Stop | Out-Null
        }} elseif (Test-Path -LiteralPath $path -ErrorAction Stop) {{
            $rollbackKey = Get-Item -LiteralPath $path -ErrorAction Stop
            if ($rollbackKey.GetValueNames() -contains $name) {{
                Remove-ItemProperty -LiteralPath $path -Name $name -ErrorAction Stop
            }}
        }}
        $rollbackPathExists = Test-Path -LiteralPath $path -ErrorAction Stop
        $rollbackKey = if ($rollbackPathExists) {{ Get-Item -LiteralPath $path -ErrorAction Stop }} else {{ $null }}
        $rollbackExists = $null -ne $rollbackKey -and $rollbackKey.GetValueNames() -contains $name
        if ($rollbackExists -ne $exists -or ($exists -and (
            $rollbackKey.GetValueKind($name) -ne $previousKind -or $rollbackKey.GetValue($name) -ne $previous
        ))) {{
            throw 'Windows не подтвердила восстановление исходной политики автошифрования.'
        }}
    }}
    catch {{
        throw ('Не удалось изменить политику автошифрования: ' + $applyError.Exception.Message +
            '. Откат не подтверждён: ' + $_.Exception.Message)
    }}
    throw $applyError
}}
";
        return RunElevatedPowerShellAsync(script);
    }

    public async Task<bool> GetUacEnabledAsync()
    {
        const string script = @"
$path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System'
$key = if (Test-Path -LiteralPath $path -ErrorAction Stop) { Get-Item -LiteralPath $path -ErrorAction Stop } else { $null }
if ($null -eq $key -or $key.GetValueNames() -notcontains 'EnableLUA') {
    'True'
} else {
    $value = $key.GetValue('EnableLUA')
    if ($key.GetValueKind('EnableLUA') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or $value -isnot [int] -or $value -notin @(0, 1)) {
        throw 'Windows вернула некорректное значение EnableLUA.'
    }
    $value -eq 1
}
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "состояние UAC");
    }

    public Task SetUacEnabledAsync(bool enabled)
    {
        var userSid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value
            ?? throw new InvalidOperationException("Не удалось определить SID текущего пользователя для параметров UAC.");
        var userAttachmentsPath = "Registry::HKEY_USERS\\" + userSid + @"\Software\Microsoft\Windows\CurrentVersion\Policies\Attachments";
        var userAssociationsPath = "Registry::HKEY_USERS\\" + userSid + @"\Software\Microsoft\Windows\CurrentVersion\Policies\Associations";
        var script = "$enabled = " + (enabled ? "$true" : "$false") +
            "\n$userAttachmentsPath = '" + userAttachmentsPath + "'; $userAssociationsPath = '" + userAssociationsPath + "';\n" + @"
$uacValue = if ($enabled) { 1 } else { 0 }
$items = @(
    @{ Path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System'; Name = 'EnableLUA'; Kind = 'DWord'; Value = $uacValue }
)
if (-not $enabled) {
    $items += @(
        @{ Path = $userAttachmentsPath; Name = 'SaveZoneInformation'; Kind = 'DWord'; Value = 1 },
        @{ Path = $userAssociationsPath; Name = 'LowRiskFileTypes'; Kind = 'String'; Value = '.exe;.msi;.bat;' }
    )
}
$before = @{}
foreach ($item in $items) {
    $key = if (Test-Path -LiteralPath $item.Path -ErrorAction Stop) {
        Get-Item -LiteralPath $item.Path -ErrorAction Stop
    } else { $null }
    $exists = $null -ne $key -and $key.GetValueNames() -contains $item.Name
    $before[$item.Path + '|' + $item.Name] = @{
        Exists = $exists
        Value = if ($exists) { $key.GetValue($item.Name) }
        Kind = if ($exists) { [string]$key.GetValueKind($item.Name) }
    }
}
try {
    foreach ($item in $items) {
        New-Item -Path $item.Path -Force -ErrorAction Stop | Out-Null
        $key = Get-Item -LiteralPath $item.Path -ErrorAction Stop
        $kind = [Enum]::Parse([Microsoft.Win32.RegistryValueKind], $item.Kind)
        $key.SetValue($item.Name, $item.Value, $kind)
    }
    foreach ($item in $items) {
        $key = Get-Item -LiteralPath $item.Path -ErrorAction Stop
        if ([string]$key.GetValueKind($item.Name) -ne $item.Kind -or
            $key.GetValue($item.Name) -ne $item.Value) {
            throw ('Windows не подтвердила параметр UAC ' + $item.Name)
        }
    }
}
catch {
    $applyError = $_
    $rollbackErrors = @()
    foreach ($item in $items) {
        $saved = $before[$item.Path + '|' + $item.Name]
        try {
            if ($saved.Exists) {
                $key = Get-Item -LiteralPath $item.Path -ErrorAction Stop
                $kind = [Enum]::Parse([Microsoft.Win32.RegistryValueKind], [string]$saved.Kind)
                $key.SetValue($item.Name, $saved.Value, $kind)
            } elseif (Test-Path -LiteralPath $item.Path -ErrorAction Stop) {
                $key = Get-Item -LiteralPath $item.Path -ErrorAction Stop
                if ($key.GetValueNames() -contains $item.Name) {
                    Remove-ItemProperty -LiteralPath $item.Path -Name $item.Name -ErrorAction Stop
                }
            }
        } catch { $rollbackErrors += ($item.Name + ': ' + $_.Exception.Message) }
    }
    foreach ($item in $items) {
        $key = if (Test-Path -LiteralPath $item.Path -ErrorAction Stop) {
            Get-Item -LiteralPath $item.Path -ErrorAction Stop
        } else { $null }
        $exists = $null -ne $key -and $key.GetValueNames() -contains $item.Name
        $saved = $before[$item.Path + '|' + $item.Name]
        if ($exists -ne $saved.Exists) {
            $rollbackErrors += ('Не подтверждено восстановление наличия ' + $item.Name)
        } elseif ($exists -and ($key.GetValue($item.Name) -ne $saved.Value -or
            [string]$key.GetValueKind($item.Name) -ne [string]$saved.Kind)) {
            $rollbackErrors += ('Не подтверждено восстановление ' + $item.Name)
        }
    }
    if ($rollbackErrors.Count -gt 0) {
        throw ('Изменение UAC завершилось ошибкой: ' + $applyError.Exception.Message +
            '. Откат не подтверждён: ' + ($rollbackErrors -join '; '))
    }
    throw $applyError
}
";
        return RunElevatedPowerShellAsync(script);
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
$legacyPath = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System'
$legacyKey = if (Test-Path -LiteralPath $legacyPath -ErrorAction Stop) {
    Get-Item -LiteralPath $legacyPath -ErrorAction Stop
} else { $null }
$legacy = if ($null -ne $legacyKey -and $legacyKey.GetValueNames() -contains 'EnableSmartScreen') {
    $legacyKey.GetValue('EnableSmartScreen')
} else { $null }
if ($null -ne $legacy -and ($legacy -isnot [int] -or $legacy -notin @(0, 1))) {
    throw 'Windows вернула некорректное значение устаревшей политики SmartScreen.'
}
if ($null -ne $policy) {
    if ($policy -isnot [int] -or $policy -notin @(0, 1)) {
        throw 'Windows вернула некорректное значение политики SmartScreen.'
    }
    if ($null -ne $legacy -and $legacy -ne $policy) {
        throw 'Современная и устаревшая политики SmartScreen противоречат друг другу.'
    }
    $explorerPath = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer'
    $explorerKey = if (Test-Path -LiteralPath $explorerPath -ErrorAction Stop) {
        Get-Item -LiteralPath $explorerPath -ErrorAction Stop
    } else { $null }
    $explorer = if ($null -ne $explorerKey -and $explorerKey.GetValueNames() -contains 'SmartScreenEnabled') {
        [string]$explorerKey.GetValue('SmartScreenEnabled')
    } else { $null }
    if (-not [string]::IsNullOrWhiteSpace($explorer)) {
        $explorerEnabled = $explorer -in @('Warn', 'Block', 'RequireAdmin', 'On')
        $explorerDisabled = $explorer -eq 'Off'
        if (-not $explorerEnabled -and -not $explorerDisabled) {
            throw ('Windows вернула неизвестное состояние SmartScreen: ' + $explorer)
        }
        if (($policy -eq 1) -ne $explorerEnabled) {
            throw 'Политика SmartScreen и значение Explorer SmartScreenEnabled противоречат друг другу.'
        }
    }
    $shellLevel = if ($null -ne $policyKey -and $policyKey.GetValueNames() -contains 'ShellSmartScreenLevel') {
        [string]$policyKey.GetValue('ShellSmartScreenLevel')
    } else { $null }
    if (-not [string]::IsNullOrWhiteSpace($shellLevel)) {
        $shellEnabled = $shellLevel -in @('Warn', 'Block', 'RequireAdmin', 'On')
        $shellDisabled = $shellLevel -eq 'Off'
        if (-not $shellEnabled -and -not $shellDisabled) {
            throw ('Windows вернула неизвестный уровень SmartScreen: ' + $shellLevel)
        }
        if (($policy -eq 1) -ne $shellEnabled) {
            throw 'Параметры EnableSmartScreen и ShellSmartScreenLevel противоречат друг другу.'
        }
    }
    $policy -eq 1
    return
}
$explorerPath = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer'
$explorerKey = if (Test-Path -LiteralPath $explorerPath -ErrorAction Stop) {
    Get-Item -LiteralPath $explorerPath -ErrorAction Stop
} else { $null }
$explorer = if ($null -ne $explorerKey -and $explorerKey.GetValueNames() -contains 'SmartScreenEnabled') {
    [string]$explorerKey.GetValue('SmartScreenEnabled')
} else { $null }
$explorerState = if ([string]::IsNullOrWhiteSpace($explorer)) { $null }
elseif ($explorer -in @('Warn', 'Block', 'RequireAdmin', 'On')) { $true }
elseif ($explorer -eq 'Off') { $false }
else { throw ('Windows вернула неизвестное состояние SmartScreen: ' + $explorer) }
$shellLevel = if ($null -ne $policyKey -and $policyKey.GetValueNames() -contains 'ShellSmartScreenLevel') {
    [string]$policyKey.GetValue('ShellSmartScreenLevel')
} else { $null }
$shellState = if ([string]::IsNullOrWhiteSpace($shellLevel)) { $null }
elseif ($shellLevel -in @('Warn', 'Block', 'RequireAdmin', 'On')) { $true }
elseif ($shellLevel -eq 'Off') { $false }
else { throw ('Windows вернула неизвестный уровень политики SmartScreen: ' + $shellLevel) }
$legacyState = if ($null -ne $legacy) { $legacy -eq 1 } else { $null }
$states = @($legacyState, $explorerState, $shellState) | Where-Object { $null -ne $_ } | Select-Object -Unique
if (@($states).Count -gt 1) {
    throw 'Политика SmartScreen, ShellSmartScreenLevel и состояние Explorer противоречат друг другу.'
}
$resolvedState = if ($null -ne $shellState) { $shellState }
elseif ($null -ne $legacyState) { $legacyState }
elseif ($null -ne $explorerState) { $explorerState }
else { $true }
$attachmentPath = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Policies\Attachments'
$attachmentKey = if (Test-Path -LiteralPath $attachmentPath -ErrorAction Stop) {
    Get-Item -LiteralPath $attachmentPath -ErrorAction Stop
} else { $null }
if ($null -ne $attachmentKey -and $attachmentKey.GetValueNames() -contains 'SaveZoneInformation') {
    $attachmentValue = $attachmentKey.GetValue('SaveZoneInformation')
    if ($attachmentKey.GetValueKind('SaveZoneInformation') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
        $attachmentValue -isnot [int] -or $attachmentValue -notin @(0, 1)) {
        throw 'Windows вернула некорректное значение SaveZoneInformation.'
    }
    $expectedAttachmentValue = if ($resolvedState) { 0 } else { 1 }
    if ($attachmentValue -ne $expectedAttachmentValue) {
        throw 'Состояние SaveZoneInformation не соответствует настройке SmartScreen.'
    }
}
$resolvedState
";
        return ParseBooleanOutput(await RunPowerShellAsync(script), "параметр Windows");
    }

    public Task SetSmartScreenEnabledAsync(bool enabled)
    {
        var userSid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value
            ?? throw new InvalidOperationException("Не удалось определить SID текущего пользователя для параметра SmartScreen.");
        var userAttachmentsPath = "Registry::HKEY_USERS\\" + userSid + @"\Software\Microsoft\Windows\CurrentVersion\Policies\Attachments";
        var script = "$enabled = " + (enabled ? "$true" : "$false") +
            "\n$userAttachmentsPath = '" + userAttachmentsPath + "';\n" + @"
$items = @(
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\System'; Name = 'EnableSmartScreen'; Kind = 'DWord'; On = 1; Off = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\System'; Name = 'ShellSmartScreenLevel'; Kind = 'String'; On = 'Warn'; Off = 'Off' },
    @{ Path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System'; Name = 'EnableSmartScreen'; Kind = 'DWord'; On = 1; Off = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer'; Name = 'SmartScreenEnabled'; Kind = 'String'; On = 'Warn'; Off = 'Off' },
    @{ Path = $userAttachmentsPath; Name = 'SaveZoneInformation'; Kind = 'DWord'; On = 0; Off = 1 }
)
$before = @{}
foreach ($item in $items) {
    $pathExists = Test-Path -LiteralPath $item.Path -ErrorAction Stop
    $key = if ($pathExists) { Get-Item -LiteralPath $item.Path -ErrorAction Stop } else { $null }
    $exists = $null -ne $key -and $key.GetValueNames() -contains $item.Name
    $before[$item.Path + '|' + $item.Name] = @{
        Exists = $exists
        Value = if ($exists) { $key.GetValue($item.Name) } else { $null }
        Kind = if ($exists) { [string]$key.GetValueKind($item.Name) } else { $null }
    }
}
try {
    foreach ($item in $items) {
        New-Item -Path $item.Path -Force -ErrorAction Stop | Out-Null
        $key = Get-Item -LiteralPath $item.Path -ErrorAction Stop
        $kind = [Enum]::Parse([Microsoft.Win32.RegistryValueKind], $item.Kind)
        $value = if ($enabled) { $item.On } else { $item.Off }
        $key.SetValue($item.Name, $value, $kind)
    }

    foreach ($item in $items) {
        $key = Get-Item -LiteralPath $item.Path -ErrorAction Stop
        $expected = if ($enabled) { $item.On } else { $item.Off }
        if ($key.GetValue($item.Name) -ne $expected) {
            throw ('Windows не подтвердила параметр SmartScreen ' + $item.Name)
        }
        if ([string]$key.GetValueKind($item.Name) -ne $item.Kind) {
            throw ('Windows сохранила неверный тип параметра SmartScreen ' + $item.Name)
        }
    }
}
catch {
    $applyError = $_
    $rollbackErrors = @()
    foreach ($item in $items) {
        $saved = $before[$item.Path + '|' + $item.Name]
        try {
            if ($saved.Exists) {
                $key = Get-Item -LiteralPath $item.Path -ErrorAction Stop
                $kind = [Enum]::Parse([Microsoft.Win32.RegistryValueKind], [string]$saved.Kind)
                $key.SetValue($item.Name, $saved.Value, $kind)
            }
            elseif (Test-Path -LiteralPath $item.Path -ErrorAction Stop) {
                $key = Get-Item -LiteralPath $item.Path -ErrorAction Stop
                if ($key.GetValueNames() -contains $item.Name) {
                    Remove-ItemProperty -LiteralPath $item.Path -Name $item.Name -ErrorAction Stop
                }
            }
        }
        catch { $rollbackErrors += ($item.Name + ': ' + $_.Exception.Message) }
    }

    foreach ($item in $items) {
        $pathExists = Test-Path -LiteralPath $item.Path -ErrorAction Stop
        $key = if ($pathExists) { Get-Item -LiteralPath $item.Path -ErrorAction Stop } else { $null }
        $exists = $null -ne $key -and $key.GetValueNames() -contains $item.Name
        $saved = $before[$item.Path + '|' + $item.Name]
        if ($exists -ne $saved.Exists) {
            $rollbackErrors += ('Не подтверждено восстановление наличия ' + $item.Name)
        }
        elseif ($exists -and ($key.GetValue($item.Name) -ne $saved.Value -or
            [string]$key.GetValueKind($item.Name) -ne [string]$saved.Kind)) {
            $rollbackErrors += ('Не подтверждено восстановление ' + $item.Name)
        }
    }

    if ($rollbackErrors.Count -gt 0) {
        throw ('Изменение SmartScreen завершилось ошибкой: ' + $applyError.Exception.Message +
            '. Откат не подтверждён: ' + ($rollbackErrors -join '; '))
    }
    throw $applyError
}
";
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
        const string valueName = "RenameNameTemplate";
        if (template is not null)
        {
            if (string.IsNullOrWhiteSpace(template))
                throw new ArgumentException("Шаблон имени не может быть пустым.", nameof(template));

            if (template.IndexOfAny(['\\', '/', '?', ':', '*', '"', '>', '<', '|']) >= 0)
                throw new ArgumentException("Шаблон содержит символы, запрещённые в именах файлов и папок.", nameof(template));
        }

        using var key = Registry.CurrentUser.CreateSubKey(subKeyPath, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть раздел шаблонов именования Проводника.");
        var existed = key.GetValueNames().Contains(valueName, StringComparer.OrdinalIgnoreCase);
        var previousValue = existed
            ? key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames)
            : null;
        var previousKind = existed ? key.GetValueKind(valueName) : RegistryValueKind.String;

        try
        {
            if (template is null)
                key.DeleteValue(valueName, throwOnMissingValue: false);
            else
                key.SetValue(valueName, template, RegistryValueKind.String);

            var actualExists = key.GetValueNames().Contains(valueName, StringComparer.OrdinalIgnoreCase);
            var actual = actualExists ? key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string : null;
            if (actualExists != (template is not null) ||
                (template is not null && !string.Equals(actual, template, StringComparison.Ordinal)))
                throw new InvalidOperationException("Windows не подтвердила новый шаблон имени объектов.");

            return Task.CompletedTask;
        }
        catch (Exception applyException)
        {
            try
            {
                if (existed)
                    key.SetValue(valueName, previousValue!, previousKind);
                else
                    key.DeleteValue(valueName, throwOnMissingValue: false);

                var restoredExists = key.GetValueNames().Contains(valueName, StringComparer.OrdinalIgnoreCase);
                if (restoredExists != existed ||
                    (existed && (key.GetValueKind(valueName) != previousKind ||
                        !Equals(key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames), previousValue))))
                    throw new InvalidOperationException("Не подтверждено восстановление исходного шаблона имени.");
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException("Не удалось изменить шаблон имени и подтвердить восстановление исходного значения.",
                    applyException, rollbackException);
            }

            throw;
        }
    }

    private static void SetRegistryValuesTransactionally(
        RegistryKey key,
        IReadOnlyDictionary<string, (object Value, RegistryValueKind Kind)> desiredValues)
    {
        var previous = desiredValues.Keys.ToDictionary(
            name => name,
            name =>
            {
                var exists = key.GetValueNames().Contains(name, StringComparer.OrdinalIgnoreCase);
                return (Exists: exists,
                    Value: exists ? key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) : null,
                    Kind: exists ? key.GetValueKind(name) : RegistryValueKind.String);
            },
            StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var item in desiredValues)
                key.SetValue(item.Key, item.Value.Value, item.Value.Kind);

            foreach (var item in desiredValues)
            {
                if (!key.GetValueNames().Contains(item.Key, StringComparer.OrdinalIgnoreCase) ||
                    key.GetValueKind(item.Key) != item.Value.Kind ||
                    !Equals(key.GetValue(item.Key, null, RegistryValueOptions.DoNotExpandEnvironmentNames), item.Value.Value))
                    throw new InvalidOperationException("Windows не подтвердила запись параметра " + item.Key + ".");
            }
        }
        catch (Exception applyException)
        {
            try
            {
                foreach (var item in previous)
                {
                    if (item.Value.Exists)
                        key.SetValue(item.Key, item.Value.Value!, item.Value.Kind);
                    else
                        key.DeleteValue(item.Key, throwOnMissingValue: false);
                }

                foreach (var item in previous)
                {
                    var exists = key.GetValueNames().Contains(item.Key, StringComparer.OrdinalIgnoreCase);
                    if (exists != item.Value.Exists ||
                        (exists && (key.GetValueKind(item.Key) != item.Value.Kind ||
                            !Equals(key.GetValue(item.Key, null, RegistryValueOptions.DoNotExpandEnvironmentNames), item.Value.Value))))
                        throw new InvalidOperationException("Не подтверждено восстановление параметра " + item.Key + ".");
                }
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Не удалось применить настройки Windows и подтвердить восстановление исходных параметров реестра.",
                    applyException, rollbackException);
            }

            throw;
        }
    }

    public async Task<bool> GetClassicContextMenuEnabledAsync()
    {
        if (!await IsWindows11OrLaterAsync())
            throw new NotSupportedException("Классическое контекстное меню этой настройкой поддерживается только в Windows 11.");

        const string keyPath = @"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}\InprocServer32";
        using var key = Registry.CurrentUser.OpenSubKey(keyPath, writable: false);
        if (key is null || !key.GetValueNames().Contains(string.Empty))
            return false;

        if (key.GetValueKind(string.Empty) != RegistryValueKind.String ||
            key.GetValue(string.Empty) is not string value)
            throw new InvalidOperationException("В реестре сохранено некорректное состояние классического контекстного меню.");

        return value.Length == 0;
    }

    public async Task SetClassicContextMenuEnabledAsync(bool enabled)
    {
        if (!await IsWindows11OrLaterAsync())
            throw new NotSupportedException("Классическое контекстное меню этой настройкой поддерживается только в Windows 11.");

        const string clsidPath = @"Software\Classes\CLSID\{86ca1aa0-34aa-4e8b-a509-50c905bae2a2}";
        const string inprocPath = clsidPath + @"\InprocServer32";
        bool clsidKeyExisted;
        bool keyExisted;
        bool hadDefaultValue;
        object? previousValue;
        RegistryValueKind previousKind;
        using (var parent = Registry.CurrentUser.OpenSubKey(clsidPath, writable: false))
            clsidKeyExisted = parent is not null;
        using (var existingKey = Registry.CurrentUser.OpenSubKey(inprocPath, writable: false))
        {
            keyExisted = existingKey is not null;
            hadDefaultValue = existingKey?.GetValueNames().Contains(string.Empty) == true;
            previousValue = hadDefaultValue
                ? existingKey!.GetValue(string.Empty, null, RegistryValueOptions.DoNotExpandEnvironmentNames)
                : null;
            previousKind = hadDefaultValue
                ? existingKey!.GetValueKind(string.Empty)
                : RegistryValueKind.String;
        }

        var markerAlreadyPresent = hadDefaultValue &&
            previousKind == RegistryValueKind.String &&
            string.Equals(previousValue as string, string.Empty, StringComparison.Ordinal);

        // Never overwrite an unrelated default value. It may belong to another
        // shell extension, and this toggle has no persistent backup for that value.
        if (enabled && hadDefaultValue && !markerAlreadyPresent)
            throw new InvalidOperationException(
                "В разделе контекстного меню уже существует другое значение по умолчанию. Оно не было изменено.");

        try
        {
            if (enabled && !markerAlreadyPresent)
            {
                using var key = Registry.CurrentUser.CreateSubKey(inprocPath, writable: true)
                    ?? throw new InvalidOperationException("Не удалось создать параметр классического контекстного меню.");
                key.SetValue(string.Empty, string.Empty, RegistryValueKind.String);
            }
            else if (!enabled && markerAlreadyPresent)
            {
                using var key = Registry.CurrentUser.OpenSubKey(inprocPath, writable: true)
                    ?? throw new InvalidOperationException("Не удалось открыть параметр классического контекстного меню для отключения.");
                key.DeleteValue(string.Empty, throwOnMissingValue: false);

                // Do not delete the now-empty registry keys: they may have existed
                // before this toggle was enabled, and their provenance is not persisted.
            }

            var actualState = await GetClassicContextMenuEnabledAsync();
            if (actualState != enabled)
                throw new InvalidOperationException("Windows не подтвердила изменение классического контекстного меню.");
        }
        catch (Exception applyException)
        {
            try
            {
                if (hadDefaultValue)
                {
                    using var restoreKey = Registry.CurrentUser.CreateSubKey(inprocPath, writable: true)
                        ?? throw new InvalidOperationException("Не удалось восстановить исходный раздел контекстного меню.");
                    restoreKey.SetValue(string.Empty, previousValue!, previousKind);
                }
                else if (keyExisted)
                {
                    using var restoreKey = Registry.CurrentUser.OpenSubKey(inprocPath, writable: true);
                    restoreKey?.DeleteValue(string.Empty, throwOnMissingValue: false);
                }
                else
                {
                    bool removeInprocKey;
                    using (var key = Registry.CurrentUser.OpenSubKey(inprocPath, writable: false))
                        removeInprocKey = key is not null && key.ValueCount == 0 && key.SubKeyCount == 0;
                    if (removeInprocKey)
                        Registry.CurrentUser.DeleteSubKey(inprocPath, throwOnMissingSubKey: false);

                    if (!clsidKeyExisted)
                    {
                        bool removeClsidKey;
                        using (var parent = Registry.CurrentUser.OpenSubKey(clsidPath, writable: false))
                            removeClsidKey = parent is not null && parent.ValueCount == 0 && parent.SubKeyCount == 0;
                        if (removeClsidKey)
                            Registry.CurrentUser.DeleteSubKey(clsidPath, throwOnMissingSubKey: false);
                    }
                }

                using var restoredKey = Registry.CurrentUser.OpenSubKey(inprocPath, writable: false);
                var keyExistsAfterRollback = restoredKey is not null;
                var valueExistsAfterRollback = restoredKey?.GetValueNames().Contains(string.Empty) == true;
                if (keyExistsAfterRollback != keyExisted || valueExistsAfterRollback != hadDefaultValue)
                    throw new InvalidOperationException("Не совпадает исходное наличие раздела или параметра контекстного меню.");
                if (hadDefaultValue &&
                    (restoredKey!.GetValueKind(string.Empty) != previousKind ||
                     !Equals(restoredKey.GetValue(string.Empty, null, RegistryValueOptions.DoNotExpandEnvironmentNames), previousValue)))
                    throw new InvalidOperationException("Исходное значение контекстного меню не восстановлено.");

                using var restoredParent = Registry.CurrentUser.OpenSubKey(clsidPath, writable: false);
                if ((restoredParent is not null) != clsidKeyExisted)
                    throw new InvalidOperationException("Не совпадает исходное наличие родительского раздела контекстного меню.");

                var restoredState = await GetClassicContextMenuEnabledAsync();
                if (restoredState != markerAlreadyPresent)
                    throw new InvalidOperationException("Исходное состояние контекстного меню не подтверждено.");
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Не удалось изменить классическое контекстное меню и подтвердить восстановление исходного состояния.",
                    applyException, rollbackException);
            }

            throw;
        }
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
        var expected = removeDelay ? "50" : "400";
        SetRegistryValuesTransactionally(key, new Dictionary<string, (object Value, RegistryValueKind Kind)>
        {
            ["MenuShowDelay"] = (expected, RegistryValueKind.String)
        });
        if (!string.Equals(key.GetValue("MenuShowDelay") as string, expected, StringComparison.Ordinal))
            throw new InvalidOperationException("Windows не подтвердила задержку контекстного меню.");
        return Task.CompletedTask;
    }

    public Task<bool> IsWindows11OrLaterAsync()
    {
        using var key = Registry.LocalMachine.OpenSubKey(
            @"SOFTWARE\Microsoft\Windows NT\CurrentVersion", writable: false);
        var buildText = key?.GetValue("CurrentBuildNumber")?.ToString();
        return Task.FromResult(int.TryParse(buildText, out var build) && build >= 22000);
    }

    public Task<bool> IsTaskbarEndTaskSupportedAsync()
    {
        using var key = Registry.LocalMachine.OpenSubKey(
            @"SOFTWARE\Microsoft\Windows NT\CurrentVersion", writable: false);
        var buildText = key?.GetValue("CurrentBuildNumber")?.ToString();
        var ubrValue = key?.GetValue("UBR");
        var supported = int.TryParse(buildText, out var build) && ubrValue is int ubr &&
            (build > 22631 || (build == 22631 && ubr >= 2715));

        // The taskbar End task option shipped in Windows 11 23H2 cumulative updates.
        return Task.FromResult(supported);
    }

    public async Task<bool> GetTaskbarEndTaskEnabledAsync()
    {
        if (!await IsTaskbarEndTaskSupportedAsync())
            throw new NotSupportedException("Команда «Завершить задачу» не поддерживается этой сборкой Windows.");

        using var key = Registry.CurrentUser.OpenSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced\TaskbarDeveloperSettings",
            writable: false);
        var value = key?.GetValue("TaskbarEndTask");
        if (value is null)
            return false;
        if (value is not int number || number is not (0 or 1))
            throw new InvalidOperationException("В реестре сохранено некорректное состояние команды «Завершить задачу».");

        return number == 1;
    }

    public async Task SetTaskbarEndTaskEnabledAsync(bool enabled)
    {
        if (!await IsTaskbarEndTaskSupportedAsync())
            throw new NotSupportedException("Команда «Завершить задачу» не поддерживается этой сборкой Windows.");

        const string subKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced\TaskbarDeveloperSettings";
        using var key = Registry.CurrentUser.CreateSubKey(subKeyPath, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть настройки панели задач Windows.");
        var expected = enabled ? 1 : 0;
        SetRegistryValuesTransactionally(key, new Dictionary<string, (object Value, RegistryValueKind Kind)>
        {
            ["TaskbarEndTask"] = (expected, RegistryValueKind.DWord)
        });
        if (key.GetValue("TaskbarEndTask") is not int actual || actual != expected)
            throw new InvalidOperationException("Windows не подтвердила состояние команды «Завершить задачу».");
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
        var value = disabled ? 1 : 0;
        var script = $@"
$keyExisted = Test-Path -LiteralPath '{keyPath}' -ErrorAction Stop
$key = if ($keyExisted) {{ Get-Item -LiteralPath '{keyPath}' -ErrorAction Stop }} else {{ $null }}
$hadValue = $null -ne $key -and $key.GetValueNames() -contains '{valueName}'
$previousValue = if ($hadValue) {{ $key.GetValue('{valueName}') }} else {{ $null }}
$previousKind = if ($hadValue) {{ $key.GetValueKind('{valueName}') }} else {{ [Microsoft.Win32.RegistryValueKind]::DWord }}
try {{
    New-Item -Path '{keyPath}' -Force -ErrorAction Stop | Out-Null
    New-ItemProperty -LiteralPath '{keyPath}' -Name '{valueName}' -PropertyType DWord -Value {value} -Force -ErrorAction Stop | Out-Null
    $verify = Get-Item -LiteralPath '{keyPath}' -ErrorAction Stop
    if ($verify.GetValue('{valueName}') -ne {value} -or $verify.GetValueKind('{valueName}') -ne [Microsoft.Win32.RegistryValueKind]::DWord) {{
        throw 'Windows не подтвердила состояние размытия экрана входа.'
    }}
}}
catch {{
    $applyError = $_.Exception.Message
    try {{
        $restore = Get-Item -LiteralPath '{keyPath}' -ErrorAction Stop
        if ($hadValue) {{
            $restore.SetValue('{valueName}', $previousValue, $previousKind)
        }} else {{
            $restore.DeleteValue('{valueName}', $false)
        }}
        $restored = Get-Item -LiteralPath '{keyPath}' -ErrorAction Stop
        $stillExists = $restored.GetValueNames() -contains '{valueName}'
        if ($hadValue) {{
            if (-not $stillExists -or $restored.GetValue('{valueName}') -ne $previousValue -or $restored.GetValueKind('{valueName}') -ne $previousKind) {{
                throw 'Исходное значение размытия экрана входа не восстановлено.'
            }}
        }} elseif ($stillExists) {{
            throw 'Временное значение размытия экрана входа осталось после отката.'
        }}
        if (-not $keyExisted -and $restored.ValueCount -eq 0 -and $restored.SubKeyCount -eq 0) {{
            $restored.Close()
            Remove-Item -LiteralPath '{keyPath}' -Force -ErrorAction Stop
            if (Test-Path -LiteralPath '{keyPath}' -ErrorAction Stop) {{
                throw 'Пустой раздел политики размытия не удалён после отката.'
            }}
        }}
    }}
    catch {{
        throw ('Не удалось применить параметр размытия: ' + $applyError + '. Не удалось подтвердить откат: ' + $_.Exception.Message)
    }}
    throw $applyError
}}
";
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
        var expected = enabled ? 1 : 0;
        SetRegistryValuesTransactionally(key, new Dictionary<string, (object Value, RegistryValueKind Kind)>
        {
            ["EnableTransparency"] = (expected, RegistryValueKind.DWord)
        });
        if (key.GetValue("EnableTransparency") is not int actual || actual != expected)
            throw new InvalidOperationException("Windows не подтвердила состояние прозрачности.");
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

    public async Task SetDarkThemeEnabledAsync(bool enabled)
    {
        using var key = Registry.CurrentUser.CreateSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть параметры темы Windows.");
        var value = enabled ? 0 : 1;
        SetRegistryValuesTransactionally(key, new Dictionary<string, (object Value, RegistryValueKind Kind)>
        {
            ["AppsUseLightTheme"] = (value, RegistryValueKind.DWord),
            ["SystemUsesLightTheme"] = (value, RegistryValueKind.DWord)
        });
        if (await GetDarkThemeEnabledAsync() != enabled)
            throw new InvalidOperationException("Windows не подтвердила единое состояние тёмной темы.");
        NotifyPersonalizationChanged();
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

    public async Task SetCompactWindowTitleBarsAsync(bool compact)
    {
        using var key = Registry.CurrentUser.CreateSubKey(@"Control Panel\Desktop\WindowMetrics", writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть параметры размеров окон.");
        var value = compact ? "-270" : "-330";
        SetRegistryValuesTransactionally(key, new Dictionary<string, (object Value, RegistryValueKind Kind)>
        {
            ["CaptionHeight"] = (value, RegistryValueKind.String),
            ["CaptionWidth"] = (value, RegistryValueKind.String)
        });
        if (await ReadCompactWindowTitleBarsAsync() != compact)
            throw new InvalidOperationException("Windows не подтвердила размер заголовков окон.");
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
        var expected = enabled ? 1 : 0;
        SetRegistryValuesTransactionally(key, new Dictionary<string, (object Value, RegistryValueKind Kind)>
        {
            ["TaskbarSize"] = (expected, RegistryValueKind.DWord)
        });
        if (key.GetValue("TaskbarSize") is not int actual || actual != expected)
            throw new InvalidOperationException("Windows не подтвердила размер панели задач.");
    }

    public async Task<bool> GetBootLogoDisabledAsync()
    {
        const string script = """
$output = & bcdedit.exe /enum {globalsettings} 2>&1
if ($LASTEXITCODE -ne 0) { throw ($output -join [Environment]::NewLine) }
$elements = @('custom:16000067', 'bootlogo', 'nobootlogo')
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
                new[] { "custom:16000067" }));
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
function Get-BcdElementValue($lines, $element) {
    foreach ($entry in $lines) {
        $parts = $entry.Trim() -split '\s+', 2
        if ($parts.Length -eq 2 -and $parts[0] -ieq $element) { return $parts[1].Trim() }
    }
    return $null
}
$targets = @(
__TARGETS__
)
$before = @{}
foreach ($target in $targets) {
    $output = & bcdedit.exe /enum $target.Id 2>&1
    if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD ' + $target.Id + ': ' + ($output -join ' ')) }
    foreach ($element in $target.Elements) {
        $key = $target.Id + '|' + $element
        $value = Get-BcdElementValue $output $element
        $before[$key] = @{ Present = ($null -ne $value); Value = $value }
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
                if ($before[$key].Present) {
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
            $value = Get-BcdElementValue $output $element
            if ($null -ne $value -and $value -notin @('No', 'Off', '0', 'False')) { $actual = $true }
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
            $saved = $before[$key]
            try {
                if ($saved.Present) {
                    $result = & bcdedit.exe /set $target.Id $element ([string]$saved.Value) 2>&1
                    if ($LASTEXITCODE -ne 0) { throw ($result -join ' ') }
                }
                else {
                    $currentValue = Get-BcdElementValue $output $element
                    if ($null -ne $currentValue) {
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
            $saved = $before[$key]
            $restoredValue = Get-BcdElementValue $output $element
            if ($saved.Present) {
                if ($restoredValue -cne [string]$saved.Value) {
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
$elements = @('custom:16000069', 'nobootuxprogress')
$enabled = $false
foreach ($line in $globalOutput) {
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
                new[] { "custom:16000069" }));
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
        var value = enabled ? 1 : 0;
        var script = $@"
New-Item -Path '{path}' -Force -ErrorAction Stop | Out-Null
New-ItemProperty -Path '{path}' -Name VerboseStatus -PropertyType DWord -Value {value} -Force -ErrorAction Stop | Out-Null
$actual = (Get-ItemProperty -LiteralPath '{path}' -Name VerboseStatus -ErrorAction Stop).VerboseStatus
if ($actual -ne {value}) {{ throw 'Windows не подтвердила состояние подробных системных сообщений.' }}
";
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
            (@"SOFTWARE\Policies\Microsoft\Windows NT\CurrentVersion\Software Protection Platform", "NoGenTicket", 1),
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
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows NT\CurrentVersion\Software Protection Platform'; Name = 'NoGenTicket'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'AITEnable'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'AllowTelemetry'; Value = 0 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisableEngine'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisableInventory'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisablePCA'; Value = 1 },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\AppCompat'; Name = 'DisableUAR'; Value = 1 }
)
$before = @{}
foreach ($item in $items) {
    $pathExists = Test-Path -LiteralPath $item.Path -ErrorAction Stop
    $key = if ($pathExists) { Get-Item -LiteralPath $item.Path -ErrorAction Stop } else { $null }
    $hasValue = $null -ne $key -and $key.GetValueNames() -contains $item.Name
    $keyName = $item.Path + '|' + $item.Name
    $before[$keyName] = @{
        Exists = $hasValue
        Value = if ($hasValue) { $key.GetValue($item.Name) } else { $null }
        Kind = if ($hasValue) { [string]$key.GetValueKind($item.Name) } else { $null }
    }
}
try {
    foreach ($item in $items) {
        New-Item -Path $item.Path -Force -ErrorAction Stop | Out-Null
        $value = if ($restricted) { $item.Value } else { 1 - $item.Value }
        New-ItemProperty -Path $item.Path -Name $item.Name -PropertyType DWord -Value $value -Force -ErrorAction Stop | Out-Null
    }

    foreach ($item in $items) {
        $key = Get-Item -LiteralPath $item.Path -ErrorAction Stop
        $value = if ($restricted) { $item.Value } else { 1 - $item.Value }
        if ($key.GetValueKind($item.Name) -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
            $key.GetValue($item.Name) -ne $value) {
            throw ('Windows не подтвердила DWORD-параметр телеметрии ' + $item.Name)
        }
    }
}
catch {
    $applyError = $_
    $rollbackErrors = @()
    foreach ($item in $items) {
        $keyName = $item.Path + '|' + $item.Name
        $saved = $before[$keyName]
        try {
            if ($saved.Exists) {
                New-Item -Path $item.Path -Force -ErrorAction Stop | Out-Null
                $key = Get-Item -LiteralPath $item.Path -ErrorAction Stop
                $kind = [Enum]::Parse([Microsoft.Win32.RegistryValueKind], [string]$saved.Kind)
                $key.SetValue($item.Name, $saved.Value, $kind)
            }
            elseif (Test-Path -LiteralPath $item.Path -ErrorAction Stop) {
                $key = Get-Item -LiteralPath $item.Path -ErrorAction Stop
                if ($key.GetValueNames() -contains $item.Name) {
                    Remove-ItemProperty -LiteralPath $item.Path -Name $item.Name -ErrorAction Stop
                }
            }
        }
        catch { $rollbackErrors += ($item.Name + ': ' + $_.Exception.Message) }
    }

    foreach ($item in $items) {
        $pathExists = Test-Path -LiteralPath $item.Path -ErrorAction Stop
        $key = if ($pathExists) { Get-Item -LiteralPath $item.Path -ErrorAction Stop } else { $null }
        $exists = $null -ne $key -and $key.GetValueNames() -contains $item.Name
        $saved = $before[$item.Path + '|' + $item.Name]
        if ($exists -ne $saved.Exists) {
            $rollbackErrors += ('Не подтверждено восстановление наличия ' + $item.Name)
        }
        elseif ($exists -and ($key.GetValue($item.Name) -ne $saved.Value -or
            [string]$key.GetValueKind($item.Name) -ne [string]$saved.Kind)) {
            $rollbackErrors += ('Не подтверждено восстановление значения или типа ' + $item.Name)
        }
    }

    if ($rollbackErrors.Count -gt 0) {
        throw ('Изменение телеметрии завершилось ошибкой: ' + $applyError.Exception.Message +
            '. Откат не подтверждён: ' + ($rollbackErrors -join '; '))
    }
    throw $applyError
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

        if (taskViewValue != widgetsValue || taskViewValue != chatValue)
            throw new InvalidOperationException("Кнопки представления задач, виджетов и чата настроены по-разному; единое состояние определить нельзя.");

        return Task.FromResult(taskViewValue == 0);
    }

    public async Task SetTaskViewAndWidgetsHiddenAsync(bool hidden)
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
        using var key = Registry.CurrentUser.CreateSubKey(path, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть настройки панели задач.");
        var value = hidden ? 0 : 1;
        SetRegistryValuesTransactionally(key, new Dictionary<string, (object Value, RegistryValueKind Kind)>
        {
            ["ShowTaskViewButton"] = (value, RegistryValueKind.DWord),
            ["TaskbarDa"] = (value, RegistryValueKind.DWord),
            ["TaskbarMn"] = (value, RegistryValueKind.DWord)
        });
        if (await GetTaskViewAndWidgetsHiddenAsync() != hidden)
            throw new InvalidOperationException("Windows не подтвердила единое состояние кнопок панели задач.");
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

    public async Task SetSearchAdsDisabledAsync(bool disabled)
    {
        const string path = @"Software\Microsoft\Windows\CurrentVersion\SearchSettings";
        using var key = Registry.CurrentUser.CreateSubKey(path, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть настройки поиска Windows.");
        var expected = disabled ? 0 : 1;
        SetRegistryValuesTransactionally(key, new Dictionary<string, (object Value, RegistryValueKind Kind)>
        {
            ["IsDynamicSearchBoxEnabled"] = (expected, RegistryValueKind.DWord)
        });
        if (await GetSearchAdsDisabledAsync() != disabled)
            throw new InvalidOperationException("Windows не подтвердила состояние рекламы в поиске.");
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

    public async Task SetClipboardHistoryEnabledAsync(bool enabled)
    {
        const string path = @"Software\Microsoft\Clipboard";
        using var key = Registry.CurrentUser.CreateSubKey(path, writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть настройки буфера обмена.");
        var expected = enabled ? 1 : 0;
        SetRegistryValuesTransactionally(key, new Dictionary<string, (object Value, RegistryValueKind Kind)>
        {
            ["EnableClipboardHistory"] = (expected, RegistryValueKind.DWord)
        });
        if (await GetClipboardHistoryEnabledAsync() != enabled)
            throw new InvalidOperationException("Windows не подтвердила состояние истории буфера обмена.");
    }

    public Task SetBingSearchDisabledAsync(bool disabled)
    {
        const string keyPath = @"HKCU:\Software\Policies\Microsoft\Windows\Explorer";
        var value = disabled ? 1 : 0;
        var script = $@"
$path = '{keyPath}'
$name = 'DisableSearchBoxSuggestions'
$pathExists = Test-Path -LiteralPath $path -ErrorAction Stop
$key = if ($pathExists) {{ Get-Item -LiteralPath $path -ErrorAction Stop }} else {{ $null }}
$exists = $null -ne $key -and $key.GetValueNames() -contains $name
$previous = if ($exists) {{ $key.GetValue($name) }} else {{ $null }}
$previousKind = if ($exists) {{ $key.GetValueKind($name) }} else {{ $null }}
if ($exists -and ($previousKind -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
    $previous -isnot [int] -or $previous -notin @(0, 1))) {{
    throw 'Невозможно безопасно изменить Bing Search: исходный параметр имеет неожиданный тип или значение.'
}}
try {{
    New-Item -Path $path -Force -ErrorAction Stop | Out-Null
    New-ItemProperty -Path $path -Name $name -PropertyType DWord -Value {value} -Force -ErrorAction Stop | Out-Null
    $actualKey = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($actualKey.GetValueKind($name) -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
        $actualKey.GetValue($name) -ne {value}) {{
        throw 'Windows не подтвердила состояние Bing Search.'
    }}
}}
catch {{
    $applyError = $_
    try {{
        if ($exists) {{
            New-Item -Path $path -Force -ErrorAction Stop | Out-Null
            New-ItemProperty -Path $path -Name $name -PropertyType $previousKind -Value $previous -Force -ErrorAction Stop | Out-Null
        }} elseif (Test-Path -LiteralPath $path -ErrorAction Stop) {{
            $rollbackKey = Get-Item -LiteralPath $path -ErrorAction Stop
            if ($rollbackKey.GetValueNames() -contains $name) {{
                Remove-ItemProperty -LiteralPath $path -Name $name -ErrorAction Stop
            }}
        }}
        $rollbackPathExists = Test-Path -LiteralPath $path -ErrorAction Stop
        $rollbackKey = if ($rollbackPathExists) {{ Get-Item -LiteralPath $path -ErrorAction Stop }} else {{ $null }}
        $rollbackExists = $null -ne $rollbackKey -and $rollbackKey.GetValueNames() -contains $name
        if ($rollbackExists -ne $exists -or ($exists -and (
            $rollbackKey.GetValueKind($name) -ne $previousKind -or $rollbackKey.GetValue($name) -ne $previous
        ))) {{
            throw 'Windows не подтвердила восстановление исходного параметра Bing Search.'
        }}
    }}
    catch {{
        throw ('Не удалось изменить Bing Search: ' + $applyError.Exception.Message +
            '. Откат не подтверждён: ' + $_.Exception.Message)
    }}
    throw $applyError
}}
";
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
        const string name = "AutoChkTimeOut";
        var value = enabled ? 60 : 8;
        var script = $@"
$path = '{path}'
$name = '{name}'
$pathExists = Test-Path -LiteralPath $path -ErrorAction Stop
$key = if ($pathExists) {{ Get-Item -LiteralPath $path -ErrorAction Stop }} else {{ $null }}
$exists = $null -ne $key -and $key.GetValueNames() -contains $name
$previous = if ($exists) {{ $key.GetValue($name) }} else {{ $null }}
$previousKind = if ($exists) {{ $key.GetValueKind($name) }} else {{ $null }}
if ($exists -and ($previousKind -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
    $previous -isnot [int] -or $previous -lt 0 -or $previous -gt 600)) {{
    throw 'Невозможно безопасно изменить AutoChkTimeOut: исходное значение имеет неожиданный тип или значение.'
}}
try {{
    New-Item -Path $path -Force -ErrorAction Stop | Out-Null
    New-ItemProperty -Path $path -Name $name -PropertyType DWord -Value {value} -Force -ErrorAction Stop | Out-Null
    $actualKey = Get-Item -LiteralPath $path -ErrorAction Stop
    if ($actualKey.GetValueKind($name) -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
        $actualKey.GetValue($name) -ne {value}) {{
        throw 'Windows не подтвердила таймаут CHKDSK.'
    }}
}}
catch {{
    $applyError = $_
    try {{
        if ($exists) {{
            New-Item -Path $path -Force -ErrorAction Stop | Out-Null
            New-ItemProperty -Path $path -Name $name -PropertyType $previousKind -Value $previous -Force -ErrorAction Stop | Out-Null
        }} elseif (Test-Path -LiteralPath $path -ErrorAction Stop) {{
            $rollbackKey = Get-Item -LiteralPath $path -ErrorAction Stop
            if ($rollbackKey.GetValueNames() -contains $name) {{
                Remove-ItemProperty -LiteralPath $path -Name $name -ErrorAction Stop
            }}
        }}
        $rollbackPathExists = Test-Path -LiteralPath $path -ErrorAction Stop
        $rollbackKey = if ($rollbackPathExists) {{ Get-Item -LiteralPath $path -ErrorAction Stop }} else {{ $null }}
        $rollbackExists = $null -ne $rollbackKey -and $rollbackKey.GetValueNames() -contains $name
        if ($rollbackExists -ne $exists -or ($exists -and (
            $rollbackKey.GetValueKind($name) -ne $previousKind -or $rollbackKey.GetValue($name) -ne $previous
        ))) {{
            throw 'Windows не подтвердила восстановление исходного AutoChkTimeOut.'
        }}
    }}
    catch {{
        throw ('Не удалось изменить таймаут CHKDSK: ' + $applyError.Exception.Message +
            '. Откат не подтверждён: ' + $_.Exception.Message)
    }}
    throw $applyError
}}
";
        return RunElevatedPowerShellAsync(script);
    }

    public Task<bool> GetStickyKeysEnabledAsync()
    {
        var settings = new (string Path, string Enabled, string Disabled)[]
        {
            (@"Control Panel\Accessibility\StickyKeys", "510", "506"),
            (@"Control Panel\Accessibility\Keyboard Response", "126", "122"),
            (@"Control Panel\Accessibility\ToggleKeys", "62", "58")
        };

        var allEnabled = true;
        var allDisabled = true;
        foreach (var setting in settings)
        {
            using var key = Registry.CurrentUser.OpenSubKey(setting.Path, writable: false);
            var raw = key?.GetValue("Flags") as string;
            var value = string.IsNullOrWhiteSpace(raw) ? setting.Enabled : raw.Trim();
            if (value == setting.Enabled)
                allDisabled = false;
            else if (value == setting.Disabled)
                allEnabled = false;
            else
                throw new InvalidOperationException("Неизвестная конфигурация специальных возможностей клавиатуры в " + setting.Path + ".");

        }

        if (allEnabled) return Task.FromResult(true);
        if (allDisabled) return Task.FromResult(false);
        throw new InvalidOperationException("Параметры StickyKeys, ToggleKeys и Keyboard Response настроены неодинаково.");
    }

    public Task SetStickyKeysEnabledAsync(bool enabled)
    {
        var settings = new (string Path, string Value)[]
        {
            (@"Control Panel\Accessibility\StickyKeys", enabled ? "510" : "506"),
            (@"Control Panel\Accessibility\Keyboard Response", enabled ? "126" : "122"),
            (@"Control Panel\Accessibility\ToggleKeys", enabled ? "62" : "58")
        };

        var previous = new Dictionary<string, (bool Exists, object? Value, RegistryValueKind Kind)>(StringComparer.OrdinalIgnoreCase);
        foreach (var setting in settings)
        {
            using var key = Registry.CurrentUser.OpenSubKey(setting.Path, writable: false);
            var exists = key is not null && key.GetValueNames().Contains("Flags", StringComparer.OrdinalIgnoreCase);
            previous[setting.Path] = (exists,
                exists ? key!.GetValue("Flags", null, RegistryValueOptions.DoNotExpandEnvironmentNames) : null,
                exists ? key!.GetValueKind("Flags") : RegistryValueKind.String);
        }

        try
        {
            foreach (var setting in settings)
            {
                using var key = Registry.CurrentUser.CreateSubKey(setting.Path, writable: true)
                    ?? throw new InvalidOperationException("Не удалось открыть настройки специальных возможностей: " + setting.Path);
                key.SetValue("Flags", setting.Value, RegistryValueKind.String);
                if (!string.Equals(key.GetValue("Flags") as string, setting.Value, StringComparison.Ordinal))
                    throw new InvalidOperationException("Windows не подтвердила изменение Flags в " + setting.Path + ".");
            }
        }
        catch (Exception applyException)
        {
            try
            {
                foreach (var setting in settings)
                {
                    var saved = previous[setting.Path];
                    using var key = Registry.CurrentUser.CreateSubKey(setting.Path, writable: true)
                        ?? throw new InvalidOperationException("Не удалось восстановить " + setting.Path);
                    if (saved.Exists)
                        key.SetValue("Flags", saved.Value!, saved.Kind);
                    else
                        key.DeleteValue("Flags", throwOnMissingValue: false);
                }

                foreach (var setting in settings)
                {
                    var saved = previous[setting.Path];
                    using var key = Registry.CurrentUser.OpenSubKey(setting.Path, writable: false);
                    var exists = key is not null && key.GetValueNames().Contains("Flags", StringComparer.OrdinalIgnoreCase);
                    if (exists != saved.Exists ||
                        (exists && (key!.GetValueKind("Flags") != saved.Kind ||
                            !Equals(key.GetValue("Flags", null, RegistryValueOptions.DoNotExpandEnvironmentNames), saved.Value))))
                        throw new InvalidOperationException("Не подтверждено восстановление " + setting.Path + ".");
                }
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Не удалось изменить параметры специальных возможностей клавиатуры и подтвердить откат.",
                    applyException, rollbackException);
            }
            throw;
        }

        return Task.CompletedTask;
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

    public async Task SetHibernationEnabledAsync(bool enabled)
    {
        var previous = await GetHibernationEnabledAsync();
        if (previous == enabled)
            return;

        try
        {
            await RunElevatedPowerShellAsync(enabled
                ? "powercfg.exe /hibernate on"
                : "powercfg.exe /hibernate off");

            if (await GetHibernationEnabledAsync() != enabled)
                throw new InvalidOperationException("Windows не подтвердила изменение состояния гибернации.");
        }
        catch (Exception applyException)
        {
            try
            {
                await RunElevatedPowerShellAsync(previous
                    ? "powercfg.exe /hibernate on"
                    : "powercfg.exe /hibernate off");

                if (await GetHibernationEnabledAsync() != previous)
                    throw new InvalidOperationException("Windows не подтвердила восстановление исходного состояния гибернации.");
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException(
                    "Не удалось изменить состояние гибернации и подтвердить восстановление исходного состояния.",
                    applyException, rollbackException);
            }

            throw;
        }
    }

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

    private static void CleanTempDirectorySafely(string root)
    {
        root = Path.GetFullPath(root);
        if (!DirectoryExistsStrict(root))
            return;
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Каталог TEMP является точкой повторной обработки; очистка заблокирована: " + root);

        var pending = new Stack<string>();
        var directories = new List<string>();
        var failures = new List<string>();
        pending.Push(root);

        while (pending.Count > 0)
        {
            var current = pending.Pop();
            try
            {
                foreach (var file in Directory.EnumerateFiles(current, "*", SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        var attributes = File.GetAttributes(file);
                        if ((attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            failures.Add(Path.GetFileName(file) + ": точка повторной обработки пропущена");
                            continue;
                        }
                        if ((attributes & FileAttributes.ReadOnly) != 0)
                            File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
                        File.Delete(file);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        failures.Add(Path.GetFileName(file) + ": " + exception.Message);
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failures.Add(current + ": " + exception.Message);
            }

            try
            {
                foreach (var child in Directory.EnumerateDirectories(current, "*", SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0)
                        {
                            failures.Add(Path.GetFileName(child) + ": точка повторной обработки пропущена");
                            continue;
                        }
                        directories.Add(child);
                        pending.Push(child);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        failures.Add(Path.GetFileName(child) + ": " + exception.Message);
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failures.Add(current + ": " + exception.Message);
            }
        }

        foreach (var directory in directories.OrderByDescending(path => path.Length))
        {
            try { Directory.Delete(directory, recursive: false); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failures.Add(Path.GetFileName(directory) + ": " + exception.Message);
            }
        }

        if (failures.Count > 0)
            throw new IOException("Не удалось очистить часть каталога TEMP: " + string.Join("; ", failures.Take(5)));
    }

    public async Task CleanupUserTempAsync()
    {
        Exception? userTempError = null;
        try
        {
            await Task.Run(() => CleanTempDirectorySafely(Path.GetTempPath()));
        }
        catch (Exception exception)
        {
            userTempError = exception;
        }

        // Windows\Temp is shared by the operating system and normally requires elevation.
        Exception? windowsTempError = null;
        try
        {
            await RunElevatedPowerShellAsync(@"
$root = Join-Path $env:SystemRoot 'Temp'
$rootItem = $null
try { $rootItem = Get-Item -LiteralPath $root -Force -ErrorAction Stop }
catch [System.Management.Automation.ItemNotFoundException] { }
catch [System.IO.FileNotFoundException] { }
catch [System.IO.DirectoryNotFoundException] { }
if ($null -eq $rootItem) { return }
if (-not $rootItem.PSIsContainer) { throw 'Путь Windows Temp не является каталогом.' }
if (($rootItem.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
    throw 'Каталог Windows Temp является точкой повторной обработки; очистка заблокирована.'
}
$pending = [System.Collections.Generic.Stack[string]]::new()
$directories = [System.Collections.Generic.List[string]]::new()
$failures = [System.Collections.Generic.List[string]]::new()
$pending.Push($root)
while ($pending.Count -gt 0) {
    $current = $pending.Pop()
    try { $items = @(Get-ChildItem -LiteralPath $current -Force -ErrorAction Stop) }
    catch { $failures.Add(($current + ': ' + $_.Exception.Message)); continue }
    foreach ($item in $items) {
        if (($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
            $failures.Add(($item.FullName + ': точка повторной обработки пропущена'))
            continue
        }
        if ($item.PSIsContainer) {
            $directories.Add($item.FullName)
            $pending.Push($item.FullName)
        } else {
            try { Remove-Item -LiteralPath $item.FullName -Force -ErrorAction Stop }
            catch { $failures.Add(($item.FullName + ': ' + $_.Exception.Message)) }
        }
    }
}
foreach ($directory in @($directories | Sort-Object { $_.Length } -Descending)) {
    try { [System.IO.Directory]::Delete($directory, $false) }
    catch { $failures.Add(($directory + ': ' + $_.Exception.Message)) }
}
if ($failures.Count -gt 0) {
    $details = ($failures | Select-Object -First 5) -join '; '
    throw ('Не удалось очистить часть Windows Temp. Ошибок: ' + $failures.Count + '. ' + $details)
}
");
        }
        catch (Exception exception)
        {
            windowsTempError = exception;
        }

        if (userTempError is not null && windowsTempError is not null)
        {
            throw new InvalidOperationException(
                "Очистка TEMP завершилась с ошибками в пользовательском каталоге и Windows Temp. " +
                "Пользовательский TEMP: " + userTempError.Message + " Windows Temp: " + windowsTempError.Message,
                new AggregateException(userTempError, windowsTempError));
        }
        if (userTempError is not null)
            throw new InvalidOperationException("Не удалось полностью очистить пользовательский TEMP: " + userTempError.Message, userTempError);
        if (windowsTempError is not null)
            throw new InvalidOperationException("Не удалось полностью очистить Windows Temp: " + windowsTempError.Message, windowsTempError);
    }


    private static string PipCacheDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "pip", "Cache");

    private static string ThumbnailCacheDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Windows", "Explorer");

    private static bool FileExistsStrict(string file)
    {
        try
        {
            var attributes = File.GetAttributes(file);
            if ((attributes & FileAttributes.Directory) != 0)
                throw new IOException("Ожидался файл: " + file);
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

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

    private static Task<DirectorySizeSnapshot> GetDirectorySizeAsync(string directory, string searchPattern = "*") => Task.Run(() =>
    {
        FileAttributes rootAttributes;
        try
        {
            rootAttributes = File.GetAttributes(directory);
        }
        catch (FileNotFoundException) { return new DirectorySizeSnapshot(0, 0); }
        catch (DirectoryNotFoundException) { return new DirectorySizeSnapshot(0, 0); }
        catch (UnauthorizedAccessException) { return new DirectorySizeSnapshot(0, 1); }
        catch (IOException) { return new DirectorySizeSnapshot(0, 1); }

        if ((rootAttributes & FileAttributes.Directory) == 0)
            throw new IOException("Ожидался каталог для подсчёта размера: " + directory);
        if ((rootAttributes & FileAttributes.ReparsePoint) != 0)
            return new DirectorySizeSnapshot(0, 1);

        long total = 0;
        var skippedEntries = 0;
        var pending = new Stack<string>();
        pending.Push(directory);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            try
            {
                foreach (var file in Directory.EnumerateFiles(current, searchPattern, SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                        {
                            skippedEntries++;
                            continue;
                        }
                        total = checked(total + new FileInfo(file).Length);
                    }
                    catch (FileNotFoundException) { }
                    catch (DirectoryNotFoundException) { }
                    catch (UnauthorizedAccessException) { skippedEntries++; }
                    catch (IOException) { skippedEntries++; }
                }
            }
            catch (DirectoryNotFoundException) { }
            catch (UnauthorizedAccessException) { skippedEntries++; }
            catch (IOException) { skippedEntries++; }

            try
            {
                foreach (var child in Directory.EnumerateDirectories(current, "*", SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0)
                            pending.Push(child);
                        else
                            skippedEntries++;
                    }
                    catch (FileNotFoundException) { }
                    catch (DirectoryNotFoundException) { }
                    catch (UnauthorizedAccessException) { skippedEntries++; }
                    catch (IOException) { skippedEntries++; }
                }
            }
            catch (DirectoryNotFoundException) { }
            catch (UnauthorizedAccessException) { skippedEntries++; }
            catch (IOException) { skippedEntries++; }
        }

        return new DirectorySizeSnapshot(total, skippedEntries);
    });

    public Task<DirectorySizeSnapshot> GetPipCacheSizeAsync() => GetDirectorySizeAsync(PipCacheDirectory);

    public Task<DirectorySizeSnapshot> GetThumbnailCacheSizeAsync() => GetDirectorySizeAsync(ThumbnailCacheDirectory);

    private static Task CleanDirectoryContentsAsync(string directory, string searchPattern = "*") => Task.Run(() =>
    {
        if (!DirectoryExistsStrict(directory))
            return;
        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Каталог кэша является точкой повторной обработки; очистка заблокирована.");

        var failures = new List<string>();
        var files = new List<string>();
        var directories = new List<string>();
        var pending = new Stack<string>();
        pending.Push(directory);

        while (pending.Count > 0)
        {
            var current = pending.Pop();
            try
            {
                foreach (var file in Directory.EnumerateFiles(current, searchPattern, SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0)
                            files.Add(file);
                        else
                            failures.Add(Path.GetFileName(file) + ": точка повторной обработки пропущена");
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        failures.Add(Path.GetFileName(file) + ": " + exception.Message);
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failures.Add(current + ": " + exception.Message);
            }

            try
            {
                foreach (var child in Directory.EnumerateDirectories(current, "*", SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0)
                            continue;
                        directories.Add(child);
                        pending.Push(child);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        failures.Add(Path.GetFileName(child) + ": " + exception.Message);
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                failures.Add(current + ": " + exception.Message);
            }
        }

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
            foreach (var subdirectory in directories.OrderByDescending(path => path.Length))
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

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHQUERYRBINFO
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBin(string? rootPath, ref SHQUERYRBINFO info);

    public Task<long> GetRecycleBinSizeAsync() => Task.Run(() =>
    {
        var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
        var result = SHQueryRecycleBin(null, ref info);
        if (result < 0)
            Marshal.ThrowExceptionForHR(result);
        if (info.i64Size < 0)
            throw new InvalidOperationException("Windows вернула отрицательный размер корзины.");
        return info.i64Size;
    });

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

    public Task<DirectorySizeSnapshot> GetUserTempSizeAsync() =>
        GetDirectorySizeAsync(Path.GetFullPath(Path.GetTempPath()));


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
        return new UltimatePerformancePlanState(target.HasValue && active == target.Value, FileExistsStrict(UltimatePerformanceBackupPath));
    }

    public async Task EnableUltimatePerformancePlanAsync()
    {
        if (FileExistsStrict(UltimatePerformanceBackupPath)) throw new InvalidOperationException("Сначала восстановите предыдущую схему питания.");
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
        if (!FileExistsStrict(UltimatePerformanceBackupPath)) throw new InvalidOperationException("Резервная копия предыдущей схемы не найдена.");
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
        var value = (await RunElevatedPowerShellWithOutputAsync(script)).Trim();
        bool? enabled = value.Equals("Yes", StringComparison.OrdinalIgnoreCase) || value.Equals("true", StringComparison.OrdinalIgnoreCase) ? true :
            value.Equals("No", StringComparison.OrdinalIgnoreCase) || value.Equals("false", StringComparison.OrdinalIgnoreCase) ? false :
            value.Equals("Absent", StringComparison.OrdinalIgnoreCase) ? null :
            throw new InvalidOperationException("Не удалось распознать advancedoptions.");
        return new AdvancedBootOptionsState(enabled, FileExistsStrict(AdvancedBootOptionsBackupPath));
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
        var hadBackup = FileExistsStrict(AdvancedBootOptionsBackupPath);
        if (hadBackup)
        {
            var existingBackup = (await File.ReadAllTextAsync(AdvancedBootOptionsBackupPath)).Trim();
            if (existingBackup is not ("Absent" or "Yes" or "No" or "true" or "false"))
                throw new InvalidDataException("Резервная копия advancedoptions повреждена. Сначала проверьте её вручную; новая операция заблокирована.");
        }
        else
        {
            var directory = Path.GetDirectoryName(AdvancedBootOptionsBackupPath)!;
            Directory.CreateDirectory(directory);
            var temporaryPath = AdvancedBootOptionsBackupPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var originalValue = previous.Enabled switch { true => "Yes", false => "No", null => "Absent" };
                await File.WriteAllTextAsync(temporaryPath, originalValue);
                File.Move(temporaryPath, AdvancedBootOptionsBackupPath);
            }
            finally
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
        }

        try
        {
            await ApplyAdvancedBootValueAsync(enabled ? "Yes" : "No");
        }
        catch (Exception applyException)
        {
            try
            {
                var rollbackValue = previous.Enabled switch { true => "Yes", false => "No", null => "Absent" };
                await ApplyAdvancedBootValueAsync(rollbackValue);
                if (!hadBackup && FileExistsStrict(AdvancedBootOptionsBackupPath))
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
        if (!FileExistsStrict(AdvancedBootOptionsBackupPath)) throw new InvalidOperationException("Резервная копия advancedoptions не найдена.");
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
        if (numbers[0] is < 0 or > 100 || numbers[1] is < 0 or > 100 ||
            numbers.Skip(2).Any(value => value < 0))
            throw new InvalidOperationException("Windows вернула некорректные значения схемы электропитания.");

        return new WindowsPerformanceSnapshot(numbers[0], numbers[1], numbers[2], numbers[3],
            numbers[4], numbers[5], FileExistsStrict(PowerTimerBackupPath));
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
        if (acPercent is < 0 or > 100 || dcPercent is < 0 or > 100)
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
        if (!FileExistsStrict(PowerTimerBackupPath))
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
$ErrorActionPreference = 'Stop'
$gpedit = Join-Path $env:SystemRoot 'System32\gpedit.msc'
if (Test-Path -LiteralPath $gpedit -ErrorAction Stop) { return }
$packageRoot = Join-Path $env:SystemRoot 'servicing\Packages'
$extensions = @(Get-ChildItem -LiteralPath $packageRoot -Filter 'Microsoft-Windows-GroupPolicy-ClientExtensions-Package~3*.mum' -File -ErrorAction Stop)
$tools = @(Get-ChildItem -LiteralPath $packageRoot -Filter 'Microsoft-Windows-GroupPolicy-ClientTools-Package~3*.mum' -File -ErrorAction Stop)
$packages = @($extensions + $tools)
if ($packages.Count -eq 0) { throw 'В локальном хранилище Windows не найдены пакеты редактора групповой политики.' }

$before = @(Get-WindowsPackage -Online -ErrorAction Stop | Where-Object {
    ($_.PackageName -like 'Microsoft-Windows-GroupPolicy-ClientExtensions-Package~3*' -or
     $_.PackageName -like 'Microsoft-Windows-GroupPolicy-ClientTools-Package~3*') -and
    $_.PackageState -in @('Installed','InstallPending')
} | Select-Object -ExpandProperty PackageName)
$restartRequired = $false
$installedThisRun = @()
try {
    foreach ($item in $packages) {
        # DISM can reject an already-installed package as not applicable; do not reinstall it.
        if ($before -contains $item.BaseName) { continue }
        & dism.exe /Online /Add-Package ('/PackagePath:' + $item.FullName) /NoRestart
        $code = $LASTEXITCODE
        if ($code -eq 0) {
            $installedThisRun += $item.BaseName
        } elseif ($code -eq 3010) {
            $installedThisRun += $item.BaseName
            $restartRequired = $true
        } else {
            throw ('DISM не смог установить пакет ' + $item.Name + '. Код: ' + $code)
        }
    }
    $after = @(Get-WindowsPackage -Online -ErrorAction Stop | Where-Object {
        ($_.PackageName -like 'Microsoft-Windows-GroupPolicy-ClientExtensions-Package~3*' -or
         $_.PackageName -like 'Microsoft-Windows-GroupPolicy-ClientTools-Package~3*') -and
        $_.PackageState -in @('Installed','InstallPending')
    })
    $newPackages = @($after | Where-Object { $before -notcontains $_.PackageName })
    if ($newPackages.Count -eq 0 -and -not (Test-Path -LiteralPath $gpedit -ErrorAction Stop)) {
        throw 'DISM не установил пакеты редактора групповой политики.'
    }
    if ($restartRequired -or @($newPackages | Where-Object PackageState -eq 'InstallPending').Count -gt 0) { exit 3010 }
    if (-not (Test-Path -LiteralPath $gpedit -ErrorAction Stop)) { throw 'После установки gpedit.msc не появился.' }
}
catch {
    $installError = $_.Exception.Message
    $rollbackFailures = @()
    try {
        $current = @(Get-WindowsPackage -Online -ErrorAction Stop | Where-Object {
            ($_.PackageName -like 'Microsoft-Windows-GroupPolicy-ClientExtensions-Package~3*' -or
             $_.PackageName -like 'Microsoft-Windows-GroupPolicy-ClientTools-Package~3*') -and
            $_.PackageState -in @('Installed','InstallPending')
        })
        foreach ($package in $current) {
            if ($before -contains $package.PackageName) { continue }
            & dism.exe /Online /Remove-Package ('/PackageName:' + $package.PackageName) /NoRestart
            $removeCode = $LASTEXITCODE
            if ($removeCode -notin @(0,3010)) {
                $rollbackFailures += ($package.PackageName + ' (код ' + $removeCode + ')')
            }
        }
        $remaining = @(Get-WindowsPackage -Online -ErrorAction Stop | Where-Object {
            ($_.PackageName -like 'Microsoft-Windows-GroupPolicy-ClientExtensions-Package~3*' -or
             $_.PackageName -like 'Microsoft-Windows-GroupPolicy-ClientTools-Package~3*') -and
            $_.PackageState -in @('Installed','InstallPending') -and
            $before -notcontains $_.PackageName
        })
        foreach ($package in $remaining) {
            if ($rollbackFailures -notcontains $package.PackageName) { $rollbackFailures += $package.PackageName }
        }
    }
    catch {
        $rollbackFailures += ('Проверка отката: ' + $_.Exception.Message)
    }
    if ($rollbackFailures.Count -gt 0) {
        throw ($installError + ' Автоматический откат не завершён; требуется ручная проверка пакетов: ' + ($rollbackFailures -join '; '))
    }
    throw ('Установка Group Policy Editor отменена; новые пакеты удалены, исходные пакеты сохранены. Причина: ' + $installError)
}
");

    public Task<bool> GetNetFx3EnabledAsync()
    {
        using var searcher = new ManagementObjectSearcher(
            "SELECT InstallState FROM Win32_OptionalFeature WHERE Name='NetFx3'");
        using var features = searcher.Get();
        foreach (ManagementObject feature in features)
        {
            using (feature)
                return Task.FromResult(Convert.ToInt32(feature["InstallState"] ?? 0) == 1);
        }

        return Task.FromResult(false);
    }

    public Task<bool> IsGroupPolicyEditorInstalledAsync()
    {
        var path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "System32", "gpedit.msc");
        return Task.FromResult(File.Exists(path));
    }

    public Task<string> GetPowerShellMachineExecutionPolicyAsync()
    {
        using var key = Registry.LocalMachine.OpenSubKey(
            @"SOFTWARE\Microsoft\PowerShell\1\ShellIds\Microsoft.PowerShell", writable: false);
        var policy = key?.GetValue("ExecutionPolicy")?.ToString();
        return Task.FromResult(string.IsNullOrWhiteSpace(policy) ? "Не задана" : policy);
    }

    public Task<bool> GetXboxDvrDisabledAsync()
    {
        static bool IsDwordZero(RegistryKey? key, string name) =>
            key?.GetValue(name) is int value && value == 0 &&
            key.GetValueKind(name) == RegistryValueKind.DWord;

        using var gameConfig = Registry.CurrentUser.OpenSubKey(@"System\GameConfigStore", writable: false);
        using var gameDvr = Registry.CurrentUser.OpenSubKey(
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR", writable: false);
        using var policy = Registry.LocalMachine.OpenSubKey(
            @"SOFTWARE\Policies\Microsoft\Windows\GameDVR", writable: false);
        return Task.FromResult(
            IsDwordZero(gameConfig, "GameDVR_Enabled") &&
            IsDwordZero(gameDvr, "AppCaptureEnabled") &&
            IsDwordZero(policy, "AllowGameDVR"));
    }

    public Task<bool> IsPhotoViewerRegisteredAsync()
    {
        const string expectedCommand = @"%SystemRoot%\System32\rundll32.exe ""%ProgramFiles%\Windows Photo Viewer\PhotoViewer.dll"", ImageView_Fullscreen %1";
        using var applicationKey = Registry.LocalMachine.OpenSubKey(
            @"SOFTWARE\Classes\Applications\photoviewer.dll\shell\open", writable: false);
        if (applicationKey is null ||
            !applicationKey.GetValueNames().Contains("MuiVerb", StringComparer.OrdinalIgnoreCase) ||
            applicationKey.GetValueKind("MuiVerb") != RegistryValueKind.String ||
            !string.Equals(applicationKey.GetValue("MuiVerb") as string, "@photoviewer.dll,-3043", StringComparison.Ordinal))
        {
            return Task.FromResult(false);
        }

        using var commandKey = Registry.LocalMachine.OpenSubKey(
            @"SOFTWARE\Classes\Applications\photoviewer.dll\shell\open\command", writable: false);
        if (commandKey is null ||
            !commandKey.GetValueNames().Contains(string.Empty) ||
            commandKey.GetValueKind(string.Empty) != RegistryValueKind.ExpandString ||
            !string.Equals(
                commandKey.GetValue(string.Empty, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string,
                expectedCommand,
                StringComparison.Ordinal))
        {
            return Task.FromResult(false);
        }

        using var associations = Registry.LocalMachine.OpenSubKey(
            @"SOFTWARE\Microsoft\Windows Photo Viewer\Capabilities\FileAssociations", writable: false);
        if (associations is null)
            return Task.FromResult(false);

        var extensions = new[] { ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".tif", ".tiff" };
        var registered = extensions.All(extension =>
            associations.GetValueNames().Contains(extension, StringComparer.OrdinalIgnoreCase) &&
            associations.GetValueKind(extension) == RegistryValueKind.String &&
            string.Equals(associations.GetValue(extension) as string, "PhotoViewer.FileAssoc.Tiff", StringComparison.Ordinal));
        return Task.FromResult(registered);
    }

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
if ($result.RestartNeeded -eq $true -or $state -eq 'EnablePending') { exit 3010 }
if ($state -ne 'Enabled') { throw ('DirectPlay не включён. Состояние: ' + $state) }
");

    public Task InstallNetFx3Async() => RunElevatedPowerShellAsync(@"
$result = Enable-WindowsOptionalFeature -Online -FeatureName NetFx3 -All -NoRestart -ErrorAction Stop
$state = [string](Get-WindowsOptionalFeature -Online -FeatureName NetFx3 -ErrorAction Stop).State
if ($result.RestartNeeded -eq $true -or $state -eq 'EnablePending') { exit 3010 }
if ($state -ne 'Enabled') { throw ('.NET Framework 3.5 не включён. Состояние: ' + $state) }
");

    public Task EnablePhotoViewerAsync() => RunElevatedPowerShellAsync(@"
$ErrorActionPreference = 'Stop'
$targets = @(
    @{ Path = 'HKLM:\SOFTWARE\Classes\Applications\photoviewer.dll\shell\open'; Name = 'MuiVerb' },
    @{ Path = 'HKLM:\SOFTWARE\Classes\Applications\photoviewer.dll\shell\open\command'; Name = '' }
)
$base = 'HKLM:\SOFTWARE\Microsoft\Windows Photo Viewer\Capabilities\FileAssociations'
$extensions = @('.jpg','.jpeg','.png','.bmp','.gif','.tif','.tiff')
foreach ($extension in $extensions) { $targets += @{ Path = $base; Name = $extension } }

function Get-KeySnapshot([string]$path) {
    $key = Get-Item -LiteralPath $path -ErrorAction SilentlyContinue
    if ($null -eq $key) { return @{ Path = $path; Exists = $false } }
    return @{ Path = $path; Exists = $true }
}
function Get-ValueSnapshot([string]$path, [string]$name) {
    $key = Get-Item -LiteralPath $path -ErrorAction SilentlyContinue
    if ($null -eq $key -or $key.GetValueNames() -notcontains $name) {
        return @{ Path = $path; Name = $name; Exists = $false; Value = $null; Kind = $null }
    }
    return @{
        Path = $path; Name = $name; Exists = $true
        Value = $key.GetValue($name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
        Kind = [string]$key.GetValueKind($name)
    }
}
$keyPaths = @()
foreach ($targetPath in @($targets.Path | Select-Object -Unique)) {
    $segments = $targetPath.Substring(6).Split([char]'\')
    $currentPath = 'HKLM:'
    foreach ($segment in $segments) {
        $currentPath += '\' + $segment
        $keyPaths += $currentPath
    }
}
$keyPaths = @($keyPaths | Select-Object -Unique)
$keySnapshots = @($keyPaths | ForEach-Object { Get-KeySnapshot $_ })
$valueSnapshots = @($targets | ForEach-Object { Get-ValueSnapshot $_.Path $_.Name })
try {
    $applicationKey = 'HKLM:\SOFTWARE\Classes\Applications\photoviewer.dll\shell\open'
    $commandKey = Join-Path $applicationKey 'command'
    New-Item -Path $applicationKey -Force -ErrorAction Stop | Out-Null
    New-ItemProperty -LiteralPath $applicationKey -Name 'MuiVerb' -Value '@photoviewer.dll,-3043' -PropertyType String -Force -ErrorAction Stop | Out-Null
    New-Item -Path $commandKey -Force -ErrorAction Stop | Out-Null
    $command = '%SystemRoot%\System32\rundll32.exe ""%ProgramFiles%\Windows Photo Viewer\PhotoViewer.dll"", ImageView_Fullscreen %1'
    $commandRegistryKey = Get-Item -LiteralPath $commandKey -ErrorAction Stop
    $commandRegistryKey.SetValue('', $command, [Microsoft.Win32.RegistryValueKind]::ExpandString)
    $actualCommand = $commandRegistryKey.GetValue('', $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
    if ($actualCommand -ne $command -or $commandRegistryKey.GetValueKind('') -ne [Microsoft.Win32.RegistryValueKind]::ExpandString) {
        throw 'Не удалось зарегистрировать команду запуска Windows Photo Viewer.'
    }

    New-Item -Path $base -Force -ErrorAction Stop | Out-Null
    foreach ($extension in $extensions) {
        New-ItemProperty -LiteralPath $base -Name $extension -Value 'PhotoViewer.FileAssoc.Tiff' -PropertyType String -Force -ErrorAction Stop | Out-Null
    }
    $associationKey = Get-Item -LiteralPath $base -ErrorAction Stop
    foreach ($extension in $extensions) {
        if ($associationKey.GetValue($extension) -ne 'PhotoViewer.FileAssoc.Tiff' -or
            $associationKey.GetValueKind($extension) -ne [Microsoft.Win32.RegistryValueKind]::String) {
            throw ('Не удалось подтвердить регистрацию расширения ' + $extension)
        }
    }
}
catch {
    $applyError = $_.Exception.Message
    try {
        foreach ($snapshot in $valueSnapshots) {
            $key = Get-Item -LiteralPath $snapshot.Path -ErrorAction SilentlyContinue
            if ($snapshot.Exists) {
                New-Item -Path $snapshot.Path -Force -ErrorAction Stop | Out-Null
                $key = Get-Item -LiteralPath $snapshot.Path -ErrorAction Stop
                $key.SetValue($snapshot.Name, $snapshot.Value, [Microsoft.Win32.RegistryValueKind]::Parse([Microsoft.Win32.RegistryValueKind], $snapshot.Kind))
            } elseif ($null -ne $key -and $key.GetValueNames() -contains $snapshot.Name) {
                $key.DeleteValue($snapshot.Name, $false)
            }
        }
        foreach ($snapshot in @($keySnapshots | Sort-Object { $_.Path.Length } -Descending)) {
            if (-not $snapshot.Exists) {
                $key = Get-Item -LiteralPath $snapshot.Path -ErrorAction SilentlyContinue
                if ($null -ne $key -and $key.SubKeyCount -eq 0 -and $key.ValueCount -eq 0) {
                    Remove-Item -LiteralPath $snapshot.Path -Force -ErrorAction Stop
                }
            }
        }
        foreach ($snapshot in $valueSnapshots) {
            $key = Get-Item -LiteralPath $snapshot.Path -ErrorAction SilentlyContinue
            $exists = $null -ne $key -and $key.GetValueNames() -contains $snapshot.Name
            if ($exists -ne [bool]$snapshot.Exists) { throw ('Не восстановлено наличие параметра ' + $snapshot.Path + '\' + $snapshot.Name) }
            if ($snapshot.Exists) {
                if ($key.GetValueKind($snapshot.Name) -ne [Microsoft.Win32.RegistryValueKind]::Parse([Microsoft.Win32.RegistryValueKind], $snapshot.Kind) -or
                    $key.GetValue($snapshot.Name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames) -ne $snapshot.Value) {
                    throw ('Не восстановлено исходное значение ' + $snapshot.Path + '\' + $snapshot.Name)
                }
            }
        }
    }
    catch {
        throw ($applyError + ' Откат Windows Photo Viewer не подтверждён: ' + $_.Exception.Message)
    }
    throw ('Регистрация Windows Photo Viewer отменена; исходные параметры восстановлены. Причина: ' + $applyError)
}
");

    public Task EnablePowerShellScriptsAsync() => RunElevatedPowerShellAsync(@"
$path = 'HKLM:\SOFTWARE\Microsoft\PowerShell\1\ShellIds\Microsoft.PowerShell'
$keyExisted = Test-Path -LiteralPath $path -ErrorAction Stop
$key = if ($keyExisted) { Get-Item -LiteralPath $path -ErrorAction Stop } else { $null }
$exists = $null -ne $key -and $key.GetValueNames() -contains 'ExecutionPolicy'
$previousValue = $null
$previousKind = $null
if ($exists) {
    $previousValue = $key.GetValue('ExecutionPolicy', $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
    $previousKind = $key.GetValueKind('ExecutionPolicy')
}
try {
    Set-ExecutionPolicy -Scope LocalMachine -ExecutionPolicy RemoteSigned -Force -ErrorAction Stop
    $machinePolicy = Get-ExecutionPolicy -Scope LocalMachine
    $effectivePolicy = Get-ExecutionPolicy
    if ($machinePolicy -ne 'RemoteSigned') {
        throw ('Не удалось установить машинную ExecutionPolicy. Текущее значение: ' + $machinePolicy)
    }
    if ($effectivePolicy -notin @('RemoteSigned', 'Unrestricted', 'Bypass')) {
        throw ('Политика MachinePolicy/UserPolicy более высокого приоритета блокирует запуск сценариев. Эффективная политика: ' + $effectivePolicy)
    }
}
catch {
    $applyError = $_.Exception.Message
    try {
        $restoreKey = if (Test-Path -LiteralPath $path -ErrorAction Stop) { Get-Item -LiteralPath $path -ErrorAction Stop } else { $null }
        if ($exists) {
            New-Item -Path $path -Force -ErrorAction Stop | Out-Null
            $restoreKey = Get-Item -LiteralPath $path -ErrorAction Stop
            $restoreKey.SetValue('ExecutionPolicy', $previousValue, $previousKind)
        } elseif ($null -ne $restoreKey -and $restoreKey.GetValueNames() -contains 'ExecutionPolicy') {
            Remove-ItemProperty -LiteralPath $path -Name 'ExecutionPolicy' -ErrorAction Stop
        }
        $verifyKey = if (Test-Path -LiteralPath $path -ErrorAction Stop) { Get-Item -LiteralPath $path -ErrorAction Stop } else { $null }
        $verifyExists = $null -ne $verifyKey -and $verifyKey.GetValueNames() -contains 'ExecutionPolicy'
        if ($verifyExists -ne [bool]$exists) { throw 'Не совпадает наличие исходного ExecutionPolicy.' }
        if ($exists -and ($verifyKey.GetValueKind('ExecutionPolicy') -ne $previousKind -or
            $verifyKey.GetValue('ExecutionPolicy', $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames) -ne $previousValue)) {
            throw 'Исходный ExecutionPolicy не восстановлен точно.'
        }
        if (-not $keyExisted -and $null -ne $verifyKey -and $verifyKey.ValueCount -eq 0 -and $verifyKey.SubKeyCount -eq 0) {
            Remove-Item -LiteralPath $path -Force -ErrorAction Stop
        }
    }
    catch {
        throw ($applyError + ' Откат машинной ExecutionPolicy не подтверждён: ' + $_.Exception.Message)
    }
    throw ('ExecutionPolicy не изменена: исходное состояние восстановлено. Причина: ' + $applyError)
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

            var existsAfter = key.GetValueNames().Contains(valueName, StringComparer.OrdinalIgnoreCase);
            if (existsAfter != previous.Exists ||
                (previous.Exists && (key.GetValue(valueName) is not object restoredValue ||
                    !Equals(restoredValue, previous.Value) || key.GetValueKind(valueName) != previous.Kind)))
            {
                throw new InvalidOperationException("Windows не подтвердила восстановление " + valueName + ".");
            }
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
$gameConfigKey = Get-Item -LiteralPath $gameConfig -ErrorAction Stop
$gameDvrKey = Get-Item -LiteralPath $gameDvr -ErrorAction Stop
$a = $gameConfigKey.GetValue('GameDVR_Enabled')
$b = $gameDvrKey.GetValue('AppCaptureEnabled')
if ($gameConfigKey.GetValueKind('GameDVR_Enabled') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
    $gameDvrKey.GetValueKind('AppCaptureEnabled') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
    $a -ne 0 -or $b -ne 0) {
    throw 'Windows не подтвердила отключение Game DVR для текущего пользователя.'
}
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

    public bool HasHyperVForceDisableBackup() => FileExistsStrict(HyperVForceDisableBackupPath);

    public async Task ForceDisableHyperVAsync()
    {
        EnsureVbsBackupDoesNotConflict("изменить hypervisorlaunchtype через отдельную операцию Hyper-V");

        if (FileExistsStrict(HyperVForceDisableBackupPath))
            throw new InvalidOperationException("Исходное значение BCD уже сохранено. Сначала восстановите его.");

        var backupPath = HyperVForceDisableBackupPath.Replace("'", "''");
        var script = "$backupPath = '" + backupPath + @"'
if (Test-Path -LiteralPath $backupPath) { throw 'Резервная копия BCD уже существует.' }
$deviceGuard = Get-CimInstance -Namespace 'root\Microsoft\Windows\DeviceGuard' -ClassName Win32_DeviceGuard -ErrorAction Stop
if ($null -eq $deviceGuard) { throw 'Не удалось определить состояние VBS перед изменением BCD.' }
$localGuardPath = 'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard'
$policyGuardPath = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\DeviceGuard'
$localGuard = if (Test-Path -LiteralPath $localGuardPath -ErrorAction Stop) { Get-Item -LiteralPath $localGuardPath -ErrorAction Stop } else { $null }
$policyGuard = if (Test-Path -LiteralPath $policyGuardPath -ErrorAction Stop) { Get-Item -LiteralPath $policyGuardPath -ErrorAction Stop } else { $null }
$vbsConfigured = ($null -ne $localGuard -and $localGuard.GetValueNames() -contains 'EnableVirtualizationBasedSecurity' -and $localGuard.GetValue('EnableVirtualizationBasedSecurity') -eq 1) -or
    ($null -ne $policyGuard -and $policyGuard.GetValueNames() -contains 'EnableVirtualizationBasedSecurity' -and $policyGuard.GetValue('EnableVirtualizationBasedSecurity') -eq 1)
$lsaPath = 'HKLM:\SYSTEM\CurrentControlSet\Control\Lsa'
$lsaKey = if (Test-Path -LiteralPath $lsaPath -ErrorAction Stop) { Get-Item -LiteralPath $lsaPath -ErrorAction Stop } else { $null }
$lsaValue = if ($null -ne $lsaKey -and $lsaKey.GetValueNames() -contains 'LsaCfgFlags') { $lsaKey.GetValue('LsaCfgFlags') } else { 0 }
$credentialGuardConfigured = $lsaValue -in @(1, 2) -or ($null -ne $policyGuard -and $policyGuard.GetValueNames() -contains 'LsaCfgFlags' -and $policyGuard.GetValue('LsaCfgFlags') -in @(1, 2))
$hvciPath = 'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity'
$hvciKey = if (Test-Path -LiteralPath $hvciPath -ErrorAction Stop) { Get-Item -LiteralPath $hvciPath -ErrorAction Stop } else { $null }
$hvciConfigured = $null -ne $hvciKey -and $hvciKey.GetValueNames() -contains 'Enabled' -and $hvciKey.GetValue('Enabled') -in @(1, 2)
$hvciPolicyConfigured = $null -ne $policyGuard -and $policyGuard.GetValueNames() -contains 'HypervisorEnforcedCodeIntegrity' -and $policyGuard.GetValue('HypervisorEnforcedCodeIntegrity') -in @(1, 2)
if ($vbsConfigured -or $hvciConfigured -or $hvciPolicyConfigured -or [int]$deviceGuard.VirtualizationBasedSecurityStatus -gt 0 -or $credentialGuardConfigured) {
    throw 'Нельзя принудительно отключить запуск гипервизора, пока VBS, целостность памяти или Credential Guard настроены/активны. Сначала используйте штатное управление защитой и восстановите её резервную копию.'
}
$bcdBeforeOutput = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD до изменения: ' + ($bcdBeforeOutput -join ' ')) }
$bcdBeforeText = $bcdBeforeOutput -join [Environment]::NewLine
$bcdBeforeMatch = [regex]::Match($bcdBeforeText, '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
$bcdHadExplicitValue = $bcdBeforeMatch.Success
$bcdPreviousValue = if ($bcdHadExplicitValue) { $bcdBeforeMatch.Groups[1].Value } else { $null }
if ($bcdHadExplicitValue -and $bcdPreviousValue -notin @('Auto', 'Off')) {
    throw ('Невозможно безопасно сохранить неизвестное значение hypervisorlaunchtype: ' + $bcdPreviousValue)
}
$document = [pscustomobject]@{
    BcdHadExplicitValue = $bcdHadExplicitValue
    BcdPreviousValue = $bcdPreviousValue
}
New-Item -ItemType Directory -Path (Split-Path -Parent $backupPath) -Force -ErrorAction Stop | Out-Null
$backupJson = ConvertTo-Json -InputObject $document -Depth 3 -ErrorAction Stop
$tempBackupPath = $backupPath + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
try {
    [IO.File]::WriteAllText($tempBackupPath, $backupJson, [Text.UTF8Encoding]::new($false))
    Move-Item -LiteralPath $tempBackupPath -Destination $backupPath -ErrorAction Stop
}
finally {
    if (Test-Path -LiteralPath $tempBackupPath) {
        Remove-Item -LiteralPath $tempBackupPath -Force -ErrorAction SilentlyContinue
    }
}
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
        if (!FileExistsStrict(HyperVForceDisableBackupPath))
            throw new InvalidOperationException("Резервная копия BCD не найдена после изменения.");
    }

    public async Task RestoreHyperVStartupAsync()
    {
        EnsureBackupRestoreOrder(
            HyperVForceDisableBackupPath,
            VbsConfigurationBackupPath,
            "принудительного изменения BCD",
            "VBS");

        if (!FileExistsStrict(HyperVForceDisableBackupPath))
        {
            EnsureVbsBackupDoesNotConflict("сбросить hypervisorlaunchtype");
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
$backupProperties = @($document.PSObject.Properties.Name | Sort-Object)
if ($backupProperties.Count -ne 2 -or $backupProperties[0] -ne 'BcdHadExplicitValue' -or $backupProperties[1] -ne 'BcdPreviousValue' -or
    $document.BcdHadExplicitValue -isnot [bool] -or
    ($document.BcdHadExplicitValue -and $document.BcdPreviousValue -isnot [string]) -or
    (-not $document.BcdHadExplicitValue -and $null -ne $document.BcdPreviousValue)) {
    throw 'Резервная копия Hyper-V/BCD имеет неверную структуру. Она сохранена без изменений.'
}
if ($document.BcdHadExplicitValue -and [string]$document.BcdPreviousValue -notin @('Auto', 'Off')) {
    throw 'Резервная копия Hyper-V/BCD содержит неизвестное значение hypervisorlaunchtype. Она сохранена без изменений.'
}
if ($document.PSObject.Properties.Name -contains 'FeatureState' -and [string]$document.FeatureState -notin @('Enabled', 'Disabled', 'DisabledWithPayloadRemoved')) {
    throw 'Резервная копия Hyper-V содержит неизвестное состояние компонента. Она сохранена без изменений.'
}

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
        if (FileExistsStrict(HyperVForceDisableBackupPath))
            throw new InvalidOperationException("Резервная копия BCD не удалена после восстановления.");
    }

    public Task CleanupWinSxsResetBaseAsync() => RunElevatedPowerShellAsync(
        "dism.exe /Online /Cleanup-Image /StartComponentCleanup /ResetBase");

    private static string PagingFileBackupPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "paging-file-backup.json");

    public bool HasPagingFileBackup => FileExistsStrict(PagingFileBackupPath);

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
$backupJson = $backup | ConvertTo-Json -Depth 5 -ErrorAction Stop
$tempBackupPath = $backupPath + '.' + [guid]::NewGuid().ToString('N') + '.tmp'
try {
    [IO.File]::WriteAllText($tempBackupPath, $backupJson, [Text.UTF8Encoding]::new($false))
    Move-Item -LiteralPath $tempBackupPath -Destination $backupPath -ErrorAction Stop
}
finally {
    if (Test-Path -LiteralPath $tempBackupPath) {
        Remove-Item -LiteralPath $tempBackupPath -Force -ErrorAction SilentlyContinue
    }
}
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
        foreach ($expected in @($backup.Settings)) {
            $actual = @($restoredSettings | Where-Object { $_.Name -eq $expected.Name })
            if ($actual.Count -ne 1 -or $actual[0].InitialSize -ne $expected.InitialSize -or $actual[0].MaximumSize -ne $expected.MaximumSize) {
                throw ('Проверка отката не подтвердила исходный файл подкачки: ' + $expected.Name)
            }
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
$backupProperties = @($backup.PSObject.Properties.Name | Sort-Object)
if ($backupProperties.Count -ne 2 -or $backupProperties[0] -ne 'AutomaticManagedPagefile' -or $backupProperties[1] -ne 'Settings' -or
    $backup.AutomaticManagedPagefile -isnot [bool] -or $null -eq $backup.Settings) {
    throw 'Резервная копия файла подкачки имеет недопустимую структуру. Системные настройки не изменены.'
}
$validatedSettings = @()
$seenPageFiles = @{}
foreach ($item in @($backup.Settings)) {
    $itemProperties = @($item.PSObject.Properties.Name | Sort-Object)
    if ($itemProperties.Count -ne 3 -or $itemProperties[0] -ne 'InitialSize' -or $itemProperties[1] -ne 'MaximumSize' -or $itemProperties[2] -ne 'Name' -or
        [string]::IsNullOrWhiteSpace([string]$item.Name) -or
        [string]$item.InitialSize -notmatch '^[0-9]+$' -or [string]$item.MaximumSize -notmatch '^[0-9]+$') {
        throw 'Резервная копия содержит некорректную запись файла подкачки. Системные настройки не изменены.'
    }
    $initialSize = [uint64]$item.InitialSize
    $maximumSize = [uint64]$item.MaximumSize
    if ($initialSize -gt [uint32]::MaxValue -or $maximumSize -gt [uint32]::MaxValue -or $maximumSize -lt $initialSize) {
        throw 'Размеры файла подкачки в резервной копии выходят за допустимые пределы.'
    }
    $pageFileName = [string]$item.Name
    if ($seenPageFiles.ContainsKey($pageFileName)) {
        throw 'Резервная копия содержит повторяющиеся пути файлов подкачки.'
    }
    $seenPageFiles[$pageFileName] = $true
    $validatedSettings += [pscustomobject]@{
        Name = $pageFileName
        InitialSize = [uint32]$initialSize
        MaximumSize = [uint32]$maximumSize
    }
}
$backup.Settings = @($validatedSettings)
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
        foreach ($expected in @($currentSnapshot.Settings)) {
            $actual = @($rollbackVerifySettings | Where-Object { $_.Name -eq $expected.Name })
            if ($actual.Count -ne 1 -or $actual[0].InitialSize -ne $expected.InitialSize -or $actual[0].MaximumSize -ne $expected.MaximumSize) {
                throw ('Проверка отката не подтвердила исходный файл подкачки: ' + $expected.Name)
            }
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
if ($hadValue -and $previous -notin @('Yes', 'No')) { throw ('Неизвестное исходное значение bootlog: ' + $previous) }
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
$originalBytes = [IO.File]::ReadAllBytes($path)
$originalHash = [BitConverter]::ToString(([Security.Cryptography.SHA256]::Create()).ComputeHash($originalBytes)).Replace('-', '')
$lines = [System.Collections.Generic.List[string]]::new()
[IO.File]::ReadAllLines($path) | ForEach-Object { $lines.Add($_) }
$begin = '" + begin + @"'
$end = '" + end + @"'
if ($lines.Contains($begin) -or $lines.Contains($end)) { throw 'Этот домен уже имеет блокировку Assistant.' }
$lines.Add($begin)
$lines.Add('0.0.0.0 " + domain + @"')
$lines.Add('::1 " + domain + @"')
$lines.Add($end)
$tempPath = Join-Path ([IO.Path]::GetDirectoryName($path)) ([IO.Path]::GetRandomFileName())
try {
    [IO.File]::WriteAllLines($tempPath, $lines, [Text.UTF8Encoding]::new($false))
    $currentHash = [BitConverter]::ToString(([Security.Cryptography.SHA256]::Create()).ComputeHash([IO.File]::ReadAllBytes($path))).Replace('-', '')
    if ($currentHash -cne $originalHash) { throw 'Файл hosts изменился параллельно. Изменения отменены.' }
    [IO.File]::Replace($tempPath, $path, $null)
}
finally {
    if ([IO.File]::Exists($tempPath)) { [IO.File]::Delete($tempPath) }
}
$verify = [IO.File]::ReadAllLines($path)
if ($verify -notcontains $begin -or $verify -notcontains $end -or
    $verify -notcontains '0.0.0.0 " + domain + @"' -or $verify -notcontains '::1 " + domain + @"') {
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
$originalBytes = [IO.File]::ReadAllBytes($path)
$originalHash = [BitConverter]::ToString(([Security.Cryptography.SHA256]::Create()).ComputeHash($originalBytes)).Replace('-', '')
$lines = [System.Collections.Generic.List[string]]::new()
[IO.File]::ReadAllLines($path) | ForEach-Object { $lines.Add($_) }
$start = $lines.IndexOf('" + begin + @"')
$finish = $lines.IndexOf('" + end + @"')
if ($start -lt 0 -or $finish -le $start) { throw 'Управляемая Assistant блокировка этого домена не найдена.' }
if ($lines.LastIndexOf('" + begin + @"') -ne $start -or $lines.LastIndexOf('" + end + @"') -ne $finish) {
    throw 'Найдены неоднозначные маркеры. Файл hosts не изменён.'
}
$lines.RemoveRange($start, $finish - $start + 1)
$tempPath = Join-Path ([IO.Path]::GetDirectoryName($path)) ([IO.Path]::GetRandomFileName())
try {
    [IO.File]::WriteAllLines($tempPath, $lines, [Text.UTF8Encoding]::new($false))
    $currentHash = [BitConverter]::ToString(([Security.Cryptography.SHA256]::Create()).ComputeHash([IO.File]::ReadAllBytes($path))).Replace('-', '')
    if ($currentHash -cne $originalHash) { throw 'Файл hosts изменился параллельно. Изменения отменены.' }
    [IO.File]::Replace($tempPath, $path, $null)
}
finally {
    if ([IO.File]::Exists($tempPath)) { [IO.File]::Delete($tempPath) }
}
$verify = [IO.File]::ReadAllLines($path)
if ($verify -contains '" + begin + @"' -or $verify -contains '" + end + @"') {
    throw 'Удаление блокировки не прошло проверку hosts-файла.'
}
";
        return RunElevatedPowerShellAsync(script);
    }


    private static IReadOnlyList<string> ParseDomainList(string domainsText)
    {
        if (string.IsNullOrWhiteSpace(domainsText))
            throw new ArgumentException("Введите хотя бы один домен.", nameof(domainsText));

        var domains = domainsText
            .Split(new[] { '\r', '\n', ',' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(value => value.Trim())
            .Where(value => value.Length > 0)
            .Select(value =>
            {
                var normalized = Regex.Replace(value, @"^https?://", string.Empty, RegexOptions.IgnoreCase);
                return normalized.Split('/')[0].Trim().TrimEnd('.');
            })
            .Select(value => value.ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (domains.Length == 0)
            throw new ArgumentException("Введите хотя бы один домен.", nameof(domainsText));
        foreach (var domain in domains)
            ValidateDomainName(domain);
        return domains;
    }

    private static string ToPowerShellStringArray(IEnumerable<string> values) =>
        "@(" + string.Join(", ", values.Select(value => "'" + value.Replace("'", "''") + "'")) + ")";

    public Task BlockDomainsAsync(string domainsText)
    {
        var domains = ParseDomainList(domainsText);
        var script = "$domains = " + ToPowerShellStringArray(domains) + Environment.NewLine + @"
$path = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
if (-not [IO.File]::Exists($path)) { throw 'Файл hosts не найден.' }
$originalBytes = [IO.File]::ReadAllBytes($path)
function Get-BytesHash([byte[]]$bytes) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-', '') }
    finally { $sha.Dispose() }
}
$originalHash = Get-BytesHash $originalBytes
$lines = [System.Collections.Generic.List[string]]::new()
[IO.File]::ReadAllLines($path) | ForEach-Object { $lines.Add($_) }
$added = 0
foreach ($domain in $domains) {
    $begin = '# Assistant BEGIN ' + $domain
    $end = '# Assistant END ' + $domain
    $startCount = @($lines | Where-Object { $_ -ceq $begin }).Count
    $endCount = @($lines | Where-Object { $_ -ceq $end }).Count
    if ($startCount -eq 1 -and $endCount -eq 1) {
        $start = $lines.IndexOf($begin)
        $finish = $lines.IndexOf($end)
        if ($finish -le $start) { throw ('Повреждены маркеры блокировки домена ' + $domain + '.') }
        if (($finish - $start) -ne 3 -or
            $lines[$start + 1] -cne ('0.0.0.0 ' + $domain) -or
            $lines[$start + 2] -cne ('::1 ' + $domain)) {
            throw ('Содержимое блока домена ' + $domain + ' изменено вручную. Файл hosts не изменён.')
        }
        continue
    }
    if ($startCount -ne 0 -or $endCount -ne 0) {
        throw ('Найдены неоднозначные маркеры домена ' + $domain + '. Файл hosts не изменён.')
    }
    $lines.Add($begin)
    $lines.Add('0.0.0.0 ' + $domain)
    $lines.Add('::1 ' + $domain)
    $lines.Add($end)
    $added++
}
if ($added -gt 0) {
    $tempPath = Join-Path ([IO.Path]::GetDirectoryName($path)) ([IO.Path]::GetRandomFileName())
    try {
        [IO.File]::WriteAllLines($tempPath, $lines, [Text.UTF8Encoding]::new($false))
        if ((Get-BytesHash ([IO.File]::ReadAllBytes($path))) -cne $originalHash) {
            throw 'Файл hosts изменился параллельно. Изменения отменены.'
        }
        [IO.File]::Replace($tempPath, $path, $null)
    }
    finally {
        if ([IO.File]::Exists($tempPath)) { [IO.File]::Delete($tempPath) }
    }
}
foreach ($domain in $domains) {
    $begin = '# Assistant BEGIN ' + $domain
    $end = '# Assistant END ' + $domain
    $verify = [IO.File]::ReadAllLines($path)
    if (@($verify | Where-Object { $_ -ceq $begin }).Count -ne 1 -or
        @($verify | Where-Object { $_ -ceq $end }).Count -ne 1 -or
        $verify -notcontains ('0.0.0.0 ' + $domain) -or $verify -notcontains ('::1 ' + $domain)) {
        throw ('Блокировка домена ' + $domain + ' не прошла проверку hosts-файла.')
    }
}
";

        return RunElevatedPowerShellAsync(script);
    }

    public Task UnblockDomainsAsync(string domainsText)
    {
        var domains = ParseDomainList(domainsText);
        var script = "$domains = " + ToPowerShellStringArray(domains) + Environment.NewLine + @"
$path = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
if (-not [IO.File]::Exists($path)) { throw 'Файл hosts не найден.' }
$originalBytes = [IO.File]::ReadAllBytes($path)
function Get-BytesHash([byte[]]$bytes) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-', '') }
    finally { $sha.Dispose() }
}
$originalHash = Get-BytesHash $originalBytes
$lines = [System.Collections.Generic.List[string]]::new()
[IO.File]::ReadAllLines($path) | ForEach-Object { $lines.Add($_) }
$removed = 0
foreach ($domain in $domains) {
    $begin = '# Assistant BEGIN ' + $domain
    $end = '# Assistant END ' + $domain
    $start = $lines.IndexOf($begin)
    $finish = $lines.IndexOf($end)
    if ($start -lt 0 -and $finish -lt 0) { continue }
    if ($start -lt 0 -or $finish -le $start -or
        $lines.LastIndexOf($begin) -ne $start -or $lines.LastIndexOf($end) -ne $finish) {
        throw ('Найдены повреждённые или неоднозначные маркеры домена ' + $domain + '. Файл hosts не изменён.')
    }
    if (($finish - $start) -ne 3 -or
        $lines[$start + 1] -cne ('0.0.0.0 ' + $domain) -or
        $lines[$start + 2] -cne ('::1 ' + $domain)) {
        throw ('Содержимое блока домена ' + $domain + ' изменено вручную. Файл hosts не изменён.')
    }
    $lines.RemoveRange($start, $finish - $start + 1)
    $removed++
}
if ($removed -eq 0) { throw 'В hosts не найдены управляемые Assistant блокировки из указанного списка.' }
$tempPath = Join-Path ([IO.Path]::GetDirectoryName($path)) ([IO.Path]::GetRandomFileName())
try {
    [IO.File]::WriteAllLines($tempPath, $lines, [Text.UTF8Encoding]::new($false))
    if ((Get-BytesHash ([IO.File]::ReadAllBytes($path))) -cne $originalHash) {
        throw 'Файл hosts изменился параллельно. Изменения отменены.'
    }
    [IO.File]::Replace($tempPath, $path, $null)
}
finally {
    if ([IO.File]::Exists($tempPath)) { [IO.File]::Delete($tempPath) }
}
$verify = [IO.File]::ReadAllLines($path)
foreach ($domain in $domains) {
    if ($verify -contains ('# Assistant BEGIN ' + $domain) -or
        $verify -contains ('# Assistant END ' + $domain)) {
        throw ('Удаление блокировки домена ' + $domain + ' не прошло проверку.')
    }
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
        "searchhost.exe", "applicationframehost.exe", "fontdrvhost.exe", "spoolsv.exe",
        "dllhost.exe", "ctfmon.exe", "searchindexer.exe", "msbuild.exe",
        "crossdeviceservice.exe", "bioenrollmenthost.exe", "searchapp.exe", "wpfsurface.exe",
        "phoneexperiencehost.exe", "textinputhost.exe", "lockapp.exe", "shellhost.exe",
        "systemsettings.exe", "crossdeviceresume.exe", "searchui.exe", "gamebar.exe",
        "xboxgamebarwidgets.exe", "xboxpcappft.exe", "icloudservices.exe", "widgets.exe",
        "xboxgamebarspotify.exe", "backgroundtaskhost.exe", "perfwatson2.exe", "onedrive.exe",
        "onedrive.sync.service.exe", "igcctray.exe", "igcc.exe", "microsoft.cmdpal.ui.exe",
        "wwahost.exe", "onedrive.setup.exe", "rtkuwp.exe", "msedge.exe", "msedgewebview2.exe",
        "nvcontainer.exe", "snippingtool.exe", "softlandingtask.exe", "unsecapp.exe",
        "gameinputredistservice.exe", "accuserps.exe", "useroobebroker.exe", "smartscreen.exe",
        "nvsphelper64.exe", "acerhardwareservice.exe", "rtkauduservice64.exe",
        "acersyshardwareservice.exe", "openrgb.exe", "widgetservice.exe",
        "applemobiledeviceprocess.exe", "aqauserps.exe", "windowspackagemanagerserver.exe",
        "dataexchangehost.exe", "inputpersonalization.exe", "bootcamp.exe", "settingsynchost.exe",
        "igfxtray.exe", "igfxhk.exe", "securityhealthsystray.exe", "filecoauth.exe",
        "storedesktopextension.exe", "vm3dservice.exe", "rundll32.exe", "searchprotocolhost.exe",
        "backgroundtransferhost.exe", "systemsettingsadminflows.exe", "rstrui.exe", "control.exe",
        "taskhostw.exe", "wmiprvse.exe", "audiodg.exe", "wudfhost.exe", "werfault.exe",
        "msmpeng.exe", "nissrv.exe", "securityhealthservice.exe", "radeonsoftware.exe",
        "amdrsserv.exe", "cncmd.exe", "wavessyssvc64.exe", "maxxaudio.exe", "xgamehelper.exe",
        "comppkgsrv.exe", "onedrivestandaloneupdater.exe", "gamebarftserver.exe",
        "appactions.exe", "systemsettingsbroker.exe", "vscodium.exe"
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

                    // Session 0 hosts Windows services. Keep those processes protected even
                    // when their executable name is not in the explicit critical-process list.
                    var canTerminate = processId > 4 &&
                        processId != Environment.ProcessId &&
                        sessionId > 0 &&
                        !TaskManagerProtectedProcessNames.Contains(name) &&
                        !IsCriticalSystemProcess(process);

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

        int sessionId;
        try
        {
            sessionId = process.SessionId;
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
        {
            throw new InvalidOperationException("Не удалось подтвердить сеанс выбранного процесса. Завершение заблокировано.", exception);
        }

        if (sessionId <= 0)
            throw new InvalidOperationException("Процессы сеанса 0 (службы Windows) защищены от завершения.");

        if (TaskManagerProtectedProcessNames.Contains(currentProcessName) || IsCriticalSystemProcess(process))
            throw new InvalidOperationException("Этот системный или критический процесс защищён от завершения.");

        process.Kill(entireProcessTree: false);
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));

        if (!process.HasExited)
            throw new InvalidOperationException("Windows не подтвердила завершение процесса.");
    }

    public Task RemoveUwpAppAsync(string packageName) => RemoveUwpAppsAsync(new[] { packageName });

    public Task RemoveUwpAppsAsync(IEnumerable<string> packageNames)
    {
        ArgumentNullException.ThrowIfNull(packageNames);
        var names = packageNames
            .Select(name => name?.Trim() ?? string.Empty)
            .Where(name => name.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (names.Length == 0)
            throw new ArgumentException("Выберите хотя бы один установленный UWP-пакет.", nameof(packageNames));
        foreach (var name in names)
        {
            if (!Regex.IsMatch(name, "^[A-Za-z0-9._-]+$"))
                throw new ArgumentException("Некорректное имя UWP-пакета: " + name, nameof(packageNames));
        }

        var script = "$names = " + ToPowerShellStringArray(names) + Environment.NewLine + @"
$removed = [System.Collections.Generic.List[string]]::new()
$failures = [System.Collections.Generic.List[string]]::new()
foreach ($name in $names) {
    try {
        $packages = @(Get-AppxPackage -Name $name -ErrorAction Stop |
            Where-Object { $_.Name -eq $name })
        if ($packages.Count -eq 0) {
            throw 'Пакет не найден для текущего пользователя.'
        }
        foreach ($package in $packages) {
            Remove-AppxPackage -Package $package.PackageFullName -ErrorAction Stop
        }
        $remaining = @(Get-AppxPackage -Name $name -ErrorAction Stop |
            Where-Object { $_.Name -eq $name })
        if ($remaining.Count -gt 0) {
            throw ('После удаления осталось экземпляров: ' + $remaining.Count)
        }
        $removed.Add($name)
    }
    catch {
        $failures.Add($name + ': ' + $_.Exception.Message)
    }
}
if ($failures.Count -gt 0) {
    $details = ($failures | Select-Object -First 8) -join '; '
    throw ('Удалено ' + $removed.Count + ' из ' + $names.Count + ' пакетов. Ошибки: ' + $details)
}";
        // Run in the interactive user's context. Do not elevate: an elevated prompt can switch
        // HKCU and AppX registration to another administrator account.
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
        catch (Exception exception)
        {
            throw new InvalidOperationException("Не удалось полностью проверить расположение клиента OneDrive.", exception);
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
        script = "$ErrorActionPreference = 'Stop'; try { $captured = & { " + script +
            " }; $captured | Out-File -LiteralPath '" + escapedOutputPath + "' -Encoding Unicode -Force } " +
            "catch { $failure = ($_ | Out-String).Trim(); [System.IO.File]::WriteAllText('" + escapedOutputPath +
            "', $failure, [System.Text.Encoding]::Unicode); exit 1 }";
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
            var capturedOutput = File.Exists(outputPath)
                ? await File.ReadAllTextAsync(outputPath, Encoding.Unicode)
                : string.Empty;
            if (process.ExitCode != 0)
            {
                var details = string.IsNullOrWhiteSpace(capturedOutput)
                    ? "Повышенный PowerShell не вернул описание ошибки."
                    : capturedOutput.Trim();
                throw new InvalidOperationException($"Операция завершилась с кодом {process.ExitCode}: {details}");
            }
            if (!File.Exists(outputPath))
                throw new InvalidOperationException("Повышенный PowerShell завершился без выходных данных.");

            return capturedOutput;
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

    public bool HasEdgeUpdateDisableBackup() => FileExistsStrict(EdgeUpdateDisableBackupPath);

    public async Task DisableEdgeUpdatesAsync()
    {
        if (FileExistsStrict(EdgeUpdateDisableBackupPath))
            throw new InvalidOperationException("Исходные параметры обновлений Edge уже сохранены. Сначала восстановите их.");

        var backupPath = EdgeUpdateDisableBackupPath.Replace("'", "''");
        var script = "$backupPath = '" + backupPath + @"'
if (Test-Path -LiteralPath $backupPath) { throw 'Резервная копия обновлений Edge уже существует.' }
$serviceNames = @('edgeupdate', 'edgeupdatem')
$services = @()
foreach ($name in $serviceNames) {
    $service = Get-CimInstance Win32_Service -Filter (""Name='"" + $name + ""'"") -ErrorAction Stop
    if ($null -eq $service) { continue }
    if ($service.State -notin @('Running', 'Stopped')) {
        throw ('Служба обновлений Edge ' + $name + ' меняет состояние: ' + $service.State + '.')
    }
    if ($service.StartMode -notin @('Auto', 'Manual', 'Disabled')) {
        throw ('Неподдерживаемый режим запуска службы Edge ' + $name + ': ' + $service.StartMode + '.')
    }
    $serviceKey = 'HKLM:\SYSTEM\CurrentControlSet\Services\' + $name
    $registry = Get-Item -LiteralPath $serviceKey -ErrorAction Stop
    $serviceValueNames = $registry.GetValueNames()
    $startExists = $serviceValueNames -contains 'Start'
    $delayedExists = $serviceValueNames -contains 'DelayedAutoStart'
    $startValue = $null
    $delayed = $null
    if ($startExists) {
        if ($registry.GetValueKind('Start') -ne [Microsoft.Win32.RegistryValueKind]::DWord) {
            throw ('Невозможно безопасно сохранить Start службы Edge ' + $name + ': ожидается DWORD.')
        }
        $startValue = $registry.GetValue('Start')
        if ($startValue -isnot [int] -or $startValue -notin @(0, 1, 2, 3, 4)) {
            throw ('Неизвестное значение Start службы Edge ' + $name + '.')
        }
    }
    if ($delayedExists) {
        if ($registry.GetValueKind('DelayedAutoStart') -ne [Microsoft.Win32.RegistryValueKind]::DWord) {
            throw ('Невозможно безопасно сохранить DelayedAutoStart службы Edge ' + $name + ': ожидается DWORD.')
        }
        $delayed = $registry.GetValue('DelayedAutoStart')
        if ($delayed -isnot [int] -or $delayed -notin @(0, 1)) {
            throw ('Неизвестное значение DelayedAutoStart службы Edge ' + $name + '.')
        }
    }
    if ($startExists) {
        $expectedStartValue = switch ([string]$service.StartMode) {
            'Auto' { 2 }
            'Manual' { 3 }
            'Disabled' { 4 }
            default { throw ('Неподдерживаемый режим запуска службы Edge ' + $name + '.') }
        }
        if ($startValue -ne $expectedStartValue) {
            throw ('Состояние службы Edge ' + $name + ' противоречиво: CIM StartMode=' +
                $service.StartMode + ', реестровый Start=' + $startValue + '.')
        }
    }
    if ($delayedExists -and $delayed -eq 1 -and $service.StartMode -ne 'Auto') {
        throw ('Служба Edge ' + $name + ' имеет DelayedAutoStart=1 при режиме запуска ' + $service.StartMode + '.')
    }
    $services += [pscustomobject]@{
        Name = $name
        StartMode = [string]$service.StartMode
        State = [string]$service.State
        StartExists = $startExists
        StartValue = $startValue
        DelayedAutoStartExists = $delayedExists
        DelayedAutoStart = $delayed
    }
}
$tasks = @()
$allScheduledTasks = @(Get-ScheduledTask -ErrorAction Stop)
foreach ($name in @('MicrosoftEdgeUpdateTaskMachineCore', 'MicrosoftEdgeUpdateTaskMachineUA')) {
    $task = $allScheduledTasks | Where-Object {
        $_.TaskPath -eq '\' -and $_.TaskName -eq $name
    } | Select-Object -First 1
    if ($null -ne $task) {
        $tasks += [pscustomobject]@{
            TaskPath = [string]$task.TaskPath
            TaskName = [string]$task.TaskName
            Enabled = ([string]$task.State -ne 'Disabled')
        }
    }
}
$targets = @(
    @{ Path = 'HKLM:\SOFTWARE\Microsoft\EdgeUpdate'; Name = 'DoNotUpdateToEdgeWithChromium' },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\EdgeUpdate'; Name = 'InstallDefault' },
    @{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\EdgeUpdate'; Name = 'UpdateDefault' }
)
$registry = @()
foreach ($target in $targets) {
    $key = if (Test-Path -LiteralPath $target.Path -ErrorAction Stop) {
        Get-Item -LiteralPath $target.Path -ErrorAction Stop
    } else {
        $null
    }
    $exists = $null -ne $key -and $key.GetValueNames() -contains $target.Name
    $value = 0
    $kind = 'DWord'
    if ($exists) {
        $kind = [string]$key.GetValueKind($target.Name)
        if ($kind -ne 'DWord') {
            throw ('Невозможно безопасно сохранить политику обновлений Edge ' + $target.Name + ': ожидается DWORD, обнаружен ' + $kind + '.')
        }
        $value = $key.GetValue($target.Name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
        if ($value -isnot [int]) {
            throw ('Невозможно безопасно сохранить значение политики обновлений Edge ' + $target.Name + '.')
        }
    }
    $registry += [pscustomobject]@{
        Path = $target.Path
        Name = $target.Name
        Exists = $exists
        Value = $value
        Kind = $kind
    }
}
$document = [pscustomobject]@{
    Services = @($services)
    Tasks = @($tasks)
    Registry = @($registry)
    RegistryKeys = @(
        [pscustomobject]@{ Path = 'HKLM:\SOFTWARE\Policies'; Exists = (Test-Path -LiteralPath 'HKLM:\SOFTWARE\Policies' -ErrorAction Stop) },
        [pscustomobject]@{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft'; Exists = (Test-Path -LiteralPath 'HKLM:\SOFTWARE\Policies\Microsoft' -ErrorAction Stop) },
        [pscustomobject]@{ Path = 'HKLM:\SOFTWARE\Policies\Microsoft\EdgeUpdate'; Exists = (Test-Path -LiteralPath 'HKLM:\SOFTWARE\Policies\Microsoft\EdgeUpdate' -ErrorAction Stop) },
        [pscustomobject]@{ Path = 'HKLM:\SOFTWARE\Microsoft\EdgeUpdate'; Exists = (Test-Path -LiteralPath 'HKLM:\SOFTWARE\Microsoft\EdgeUpdate' -ErrorAction Stop) }
    )
}
New-Item -ItemType Directory -Path (Split-Path -Parent $backupPath) -Force -ErrorAction Stop | Out-Null
$temporaryBackupPath = $backupPath + '.tmp'
try {
    ConvertTo-Json -InputObject $document -Depth 6 -ErrorAction Stop |
        Set-Content -LiteralPath $temporaryBackupPath -Encoding UTF8 -ErrorAction Stop
    Move-Item -LiteralPath $temporaryBackupPath -Destination $backupPath -ErrorAction Stop
} catch {
    Remove-Item -LiteralPath $temporaryBackupPath -Force -ErrorAction SilentlyContinue
    throw
}
foreach ($target in $targets) {
    New-Item -Path $target.Path -Force -ErrorAction Stop | Out-Null
}
New-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\EdgeUpdate' -Name 'DoNotUpdateToEdgeWithChromium' -PropertyType DWord -Value 1 -Force -ErrorAction Stop | Out-Null
New-ItemProperty -Path 'HKLM:\SOFTWARE\Policies\Microsoft\EdgeUpdate' -Name 'InstallDefault' -PropertyType DWord -Value 0 -Force -ErrorAction Stop | Out-Null
New-ItemProperty -Path 'HKLM:\SOFTWARE\Policies\Microsoft\EdgeUpdate' -Name 'UpdateDefault' -PropertyType DWord -Value 0 -Force -ErrorAction Stop | Out-Null
foreach ($entry in $document.Services) {
    $service = Get-CimInstance Win32_Service -Filter (""Name='"" + $entry.Name + ""'"") -ErrorAction Stop
    if ($service.State -ne 'Stopped') { Stop-Service -Name $entry.Name -ErrorAction Stop }
    Set-Service -Name $entry.Name -StartupType Disabled -ErrorAction Stop
}
foreach ($entry in $document.Tasks) {
    if ($entry.Enabled) {
        Disable-ScheduledTask -TaskName $entry.TaskName -TaskPath $entry.TaskPath -ErrorAction Stop | Out-Null
    }
}
foreach ($entry in $document.Services) {
    $service = Get-CimInstance Win32_Service -Filter (""Name='"" + $entry.Name + ""'"") -ErrorAction Stop
    if ($service.State -ne 'Stopped' -or $service.StartMode -ne 'Disabled') {
        throw ('Windows не подтвердила отключение службы ' + $entry.Name + '.')
    }
}
foreach ($entry in $document.Tasks) {
    $task = Get-ScheduledTask -TaskName $entry.TaskName -TaskPath $entry.TaskPath -ErrorAction Stop
    if ([string]$task.State -ne 'Disabled') { throw ('Windows не подтвердила отключение задачи ' + $entry.TaskName + '.') }
}
$edge = Get-Item -LiteralPath 'HKLM:\SOFTWARE\Microsoft\EdgeUpdate' -ErrorAction Stop
$policy = Get-Item -LiteralPath 'HKLM:\SOFTWARE\Policies\Microsoft\EdgeUpdate' -ErrorAction Stop
if ($edge.GetValueKind('DoNotUpdateToEdgeWithChromium') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
    $edge.GetValue('DoNotUpdateToEdgeWithChromium') -isnot [int] -or
    $edge.GetValue('DoNotUpdateToEdgeWithChromium') -ne 1 -or
    $policy.GetValueKind('InstallDefault') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
    $policy.GetValue('InstallDefault') -isnot [int] -or
    $policy.GetValue('InstallDefault') -ne 0 -or
    $policy.GetValueKind('UpdateDefault') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
    $policy.GetValue('UpdateDefault') -isnot [int] -or
    $policy.GetValue('UpdateDefault') -ne 0) {
    throw 'Windows не подтвердила типы и значения политик отключения обновлений Edge.'
}
";
        try
        {
            await RunElevatedPowerShellAsync(script);
            if (!FileExistsStrict(EdgeUpdateDisableBackupPath))
                throw new InvalidOperationException("Резервная копия обновлений Edge не найдена после применения.");
        }
        catch (Exception applyException)
        {
            try
            {
                if (FileExistsStrict(EdgeUpdateDisableBackupPath))
                    await RestoreEdgeUpdatesAsync();
            }
            catch (Exception rollbackException)
            {
                throw new AggregateException("Не удалось отключить обновления Edge и подтвердить восстановление исходных параметров. Резервная копия сохранена.", applyException, rollbackException);
            }
            throw;
        }
    }

    public async Task RestoreEdgeUpdatesAsync()
    {
        if (!FileExistsStrict(EdgeUpdateDisableBackupPath))
            throw new InvalidOperationException("Резервная копия обновлений Edge не найдена.");
        var backupPath = EdgeUpdateDisableBackupPath.Replace("'", "''");
        var script = "$backupPath = '" + backupPath + @"'
$document = Get-Content -LiteralPath $backupPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
foreach ($entry in $document.Registry) {
    if ($entry.Exists) {
        New-Item -Path $entry.Path -Force -ErrorAction Stop | Out-Null
        New-ItemProperty -Path $entry.Path -Name $entry.Name -PropertyType $entry.Kind -Value $entry.Value -Force -ErrorAction Stop | Out-Null
    } elseif (Test-Path -LiteralPath $entry.Path -ErrorAction Stop) {
        Remove-ItemProperty -LiteralPath $entry.Path -Name $entry.Name -ErrorAction SilentlyContinue
    }
}
foreach ($entry in $document.Services) {
    $service = Get-CimInstance Win32_Service -Filter (""Name='"" + $entry.Name + ""'"") -ErrorAction Stop
    if ($null -eq $service) { throw ('Служба Edge ' + $entry.Name + ' не найдена при восстановлении.') }
    if ([string]$service.StartMode -ne [string]$entry.StartMode) {
        $startupType = switch ([string]$entry.StartMode) {
            'Auto' { 'Automatic' }
            'Manual' { 'Manual' }
            'Disabled' { 'Disabled' }
            default { throw ('Неизвестный режим запуска службы Edge ' + $entry.Name) }
        }
        Set-Service -Name $entry.Name -StartupType $startupType -ErrorAction Stop
    }
    $serviceKey = 'HKLM:\SYSTEM\CurrentControlSet\Services\' + $entry.Name
    $currentRegistry = Get-Item -LiteralPath $serviceKey -ErrorAction Stop
    $serviceValueNames = $currentRegistry.GetValueNames()
    $startExists = if ($null -ne $entry.PSObject.Properties['StartExists']) { [bool]$entry.StartExists } else { $null -ne $entry.StartValue }
    $delayedExists = if ($null -ne $entry.PSObject.Properties['DelayedAutoStartExists']) { [bool]$entry.DelayedAutoStartExists } else { $null -ne $entry.DelayedAutoStart }
    if ($startExists) {
        if (-not ($serviceValueNames -contains 'Start') -or
            $currentRegistry.GetValueKind('Start') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
            $currentRegistry.GetValue('Start') -isnot [int] -or
            $currentRegistry.GetValue('Start') -ne [int]$entry.StartValue) {
            New-ItemProperty -LiteralPath $serviceKey -Name Start -PropertyType DWord -Value ([int]$entry.StartValue) -Force -ErrorAction Stop | Out-Null
            $currentRegistry = Get-Item -LiteralPath $serviceKey -ErrorAction Stop
            if ($currentRegistry.GetValueKind('Start') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
                $currentRegistry.GetValue('Start') -isnot [int] -or
                $currentRegistry.GetValue('Start') -ne [int]$entry.StartValue) {
                throw ('Не удалось восстановить тип и значение Start службы Edge ' + $entry.Name + '.')
            }
        }
    } elseif ($serviceValueNames -contains 'Start') {
        Remove-ItemProperty -LiteralPath $serviceKey -Name Start -ErrorAction Stop
    }
    if ($delayedExists) {
        if (-not ($serviceValueNames -contains 'DelayedAutoStart') -or
            $currentRegistry.GetValueKind('DelayedAutoStart') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
            $currentRegistry.GetValue('DelayedAutoStart') -isnot [int] -or
            $currentRegistry.GetValue('DelayedAutoStart') -ne [int]$entry.DelayedAutoStart) {
            New-ItemProperty -LiteralPath $serviceKey -Name DelayedAutoStart -PropertyType DWord -Value ([int]$entry.DelayedAutoStart) -Force -ErrorAction Stop | Out-Null
            $currentRegistry = Get-Item -LiteralPath $serviceKey -ErrorAction Stop
            if ($currentRegistry.GetValueKind('DelayedAutoStart') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
                $currentRegistry.GetValue('DelayedAutoStart') -isnot [int] -or
                $currentRegistry.GetValue('DelayedAutoStart') -ne [int]$entry.DelayedAutoStart) {
                throw ('Не удалось восстановить тип и значение DelayedAutoStart службы Edge ' + $entry.Name + '.')
            }
        }
    } elseif ($serviceValueNames -contains 'DelayedAutoStart') {
        Remove-ItemProperty -LiteralPath $serviceKey -Name DelayedAutoStart -ErrorAction Stop
    }
}
foreach ($entry in $document.Services) {
    $service = Get-CimInstance Win32_Service -Filter (""Name='"" + $entry.Name + ""'"") -ErrorAction Stop
    if ($entry.State -eq 'Running' -and $service.State -ne 'Running') {
        Start-Service -Name $entry.Name -ErrorAction Stop
    } elseif ($entry.State -eq 'Stopped' -and $service.State -ne 'Stopped') {
        Stop-Service -Name $entry.Name -ErrorAction Stop
    }
}
foreach ($entry in $document.Tasks) {
    $task = Get-ScheduledTask -TaskName $entry.TaskName -TaskPath $entry.TaskPath -ErrorAction Stop
    if ($entry.Enabled -and [string]$task.State -eq 'Disabled') {
        Enable-ScheduledTask -TaskName $entry.TaskName -TaskPath $entry.TaskPath -ErrorAction Stop | Out-Null
    } elseif (-not $entry.Enabled -and [string]$task.State -ne 'Disabled') {
        Disable-ScheduledTask -TaskName $entry.TaskName -TaskPath $entry.TaskPath -ErrorAction Stop | Out-Null
    }
}
$deadline = (Get-Date).AddSeconds(45)
do {
    $allServicesRestored = $true
    foreach ($entry in $document.Services) {
        $service = Get-CimInstance Win32_Service -Filter (""Name='"" + $entry.Name + ""'"") -ErrorAction Stop
        if ([string]$service.State -ne [string]$entry.State -or [string]$service.StartMode -ne [string]$entry.StartMode) {
            $allServicesRestored = $false
            break
        }
    }
    if ($allServicesRestored) { break }
    Start-Sleep -Milliseconds 500
} while ((Get-Date) -lt $deadline)
if (-not $allServicesRestored) { throw 'Windows не подтвердила восстановление исходного состояния служб Edge.' }

foreach ($entry in $document.Services) {
    $serviceKey = 'HKLM:\SYSTEM\CurrentControlSet\Services\' + $entry.Name
    $serviceRegistry = Get-Item -LiteralPath $serviceKey -ErrorAction Stop
    $startPresent = $serviceRegistry.GetValueNames() -contains 'Start'
    $delayedPresent = $serviceRegistry.GetValueNames() -contains 'DelayedAutoStart'
    $actualStart = if ($startPresent) { $serviceRegistry.GetValue('Start') } else { $null }
    $actualDelayed = if ($delayedPresent) { $serviceRegistry.GetValue('DelayedAutoStart') } else { $null }
    $startExists = if ($null -ne $entry.PSObject.Properties['StartExists']) { [bool]$entry.StartExists } else { $null -ne $entry.StartValue }
    $delayedExists = if ($null -ne $entry.PSObject.Properties['DelayedAutoStartExists']) { [bool]$entry.DelayedAutoStartExists } else { $null -ne $entry.DelayedAutoStart }
    if ($startExists -ne $startPresent -or ($startExists -and (
        $serviceRegistry.GetValueKind('Start') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
        $actualStart -isnot [int] -or $actualStart -ne [int]$entry.StartValue))) {
        throw ('Не восстановлены тип, наличие или значение Start службы Edge ' + $entry.Name + '.')
    }
    if ($delayedExists -ne $delayedPresent -or ($delayedExists -and (
        $serviceRegistry.GetValueKind('DelayedAutoStart') -ne [Microsoft.Win32.RegistryValueKind]::DWord -or
        $actualDelayed -isnot [int] -or $actualDelayed -ne [int]$entry.DelayedAutoStart))) {
        throw ('Не восстановлены тип, наличие или значение DelayedAutoStart службы Edge ' + $entry.Name + '.')
    }
}
foreach ($entry in $document.Tasks) {
    $task = Get-ScheduledTask -TaskName $entry.TaskName -TaskPath $entry.TaskPath -ErrorAction Stop
    if (([string]$task.State -ne 'Disabled') -ne [bool]$entry.Enabled) {
        throw ('Windows не подтвердила восстановление задачи Edge ' + $entry.TaskName + '.')
    }
}
foreach ($entry in $document.Registry) {
    $key = if (Test-Path -LiteralPath $entry.Path -ErrorAction Stop) {
        Get-Item -LiteralPath $entry.Path -ErrorAction Stop
    } else {
        $null
    }
    $property = if ($null -eq $key) { $null } else { $key.PSObject.Properties[$entry.Name] }
    if ($entry.Exists) {
        if ($null -eq $property -or
            $key.GetValueKind($entry.Name).ToString() -ne [string]$entry.Kind -or
            $key.GetValue($entry.Name, $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames) -ne $entry.Value) {
            throw ('Не восстановлены тип или значение политики обновлений Edge ' + $entry.Name + '.')
        }
    }
    if (-not $entry.Exists -and $null -ne $property) {
        throw ('Политика Edge должна отсутствовать после восстановления: ' + $entry.Name)
    }
}
if ($null -ne $document.RegistryKeys) {
    foreach ($entry in @($document.RegistryKeys | Where-Object { -not $_.Exists } | Sort-Object { $_.Path.Length } -Descending)) {
        if (Test-Path -LiteralPath $entry.Path -ErrorAction Stop) {
            $key = Get-Item -LiteralPath $entry.Path -ErrorAction Stop
            if ($key.ValueCount -eq 0 -and $key.SubKeyCount -eq 0) {
                Remove-Item -LiteralPath $entry.Path -Force -ErrorAction Stop
            }
        }
    }
    foreach ($entry in @($document.RegistryKeys)) {
        $existsNow = Test-Path -LiteralPath $entry.Path -ErrorAction Stop
        if ([bool]$entry.Exists -ne $existsNow) {
            throw ('Не восстановлено исходное наличие раздела реестра Edge ' + $entry.Path)
        }
    }
}
Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
";
        await RunElevatedPowerShellAsync(script);
        if (FileExistsStrict(EdgeUpdateDisableBackupPath))
            throw new InvalidOperationException("Резервная копия обновлений Edge не удалена после восстановления.");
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

    public async Task<string> ReadLegacyBootMenuStateAsync()
    {
        const string script = @"
$current = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($current -join ' ')) }
$text = $current -join [Environment]::NewLine
$match = [regex]::Match($text, '(?im)^\s*bootmenupolicy\s+(\S+)\s*$')
if (-not $match.Success) { 'NotSet' } else { $match.Groups[1].Value }
";
        var value = (await RunElevatedPowerShellWithOutputAsync(script)).Trim();
        if (value.Equals("NotSet", StringComparison.OrdinalIgnoreCase))
            return "NotSet";
        if (value.Equals("Legacy", StringComparison.OrdinalIgnoreCase))
            return "Legacy";
        if (value.Equals("Standard", StringComparison.OrdinalIgnoreCase))
            return "Standard";
        throw new InvalidOperationException("Не удалось распознать bootmenupolicy в BCD: " + value);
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