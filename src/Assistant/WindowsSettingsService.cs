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
    bool ConfirmFileDelete);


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
        const int bufferSize = 1024 * 1024;
        const int totalMegabytes = 128;
        var normalizedRoot = Path.GetFullPath(driveRoot);
        var drive = DriveInfo.GetDrives().FirstOrDefault(candidate =>
            candidate.IsReady && candidate.DriveType == DriveType.Fixed &&
            string.Equals(Path.GetFullPath(candidate.Name), normalizedRoot, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("Выберите доступный локальный фиксированный диск.");
        var root = drive.RootDirectory.FullName;
        var path = Path.Combine(root, "Assistant-disk-benchmark-" + Guid.NewGuid().ToString("N") + ".tmp");
        var requiredBytes = (long)totalMegabytes * bufferSize;
        if (drive.AvailableFreeSpace < requiredBytes * 2)
            throw new InvalidOperationException("На выбранном диске недостаточно свободного места для безопасного теста (требуется не менее 256 МБ).");

        var buffer = new byte[bufferSize];
        double writeSpeed = 0;
        double readSpeed = 0;
        try
        {
            var writeTimer = Stopwatch.StartNew();
            await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                for (var i = 0; i < totalMegabytes; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    RandomNumberGenerator.Fill(buffer);
                    await output.WriteAsync(buffer.AsMemory(), cancellationToken);
                }
                await output.FlushAsync(cancellationToken);
                output.Flush(flushToDisk: true);
            }
            writeTimer.Stop();
            writeSpeed = totalMegabytes / Math.Max(writeTimer.Elapsed.TotalSeconds, 0.001);

            var readTimer = Stopwatch.StartNew();
            await using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                while (await input.ReadAsync(buffer.AsMemory(), cancellationToken) > 0)
                    cancellationToken.ThrowIfCancellationRequested();
            }
            readTimer.Stop();
            readSpeed = totalMegabytes / Math.Max(readTimer.Elapsed.TotalSeconds, 0.001);

            return new DiskBenchmarkResult(drive.Name, writeSpeed, readSpeed, requiredBytes);
        }
        finally
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception exception)
            {
                throw new IOException("Тест завершился, но временный файл не удалось удалить: " + path, exception);
            }
        }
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

        return entries;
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
        void Query(string title, string query, Func<ManagementBaseObject, string> format, string? scope = null)
        {
            try
            {
                var values = new List<string>();
                using var searcher = scope is null ? new ManagementObjectSearcher(query) : new ManagementObjectSearcher(scope, query);
                using var results = searcher.Get();
                foreach (ManagementObject item in results)
                {
                    using (item)
                    {
                        var value = format(item);
                        if (!string.IsNullOrWhiteSpace(value)) values.Add(value);
                    }
                }
                entries.Add(new PcInfoEntry(title, values.Count == 0 ? "Не обнаружено" : string.Join(Environment.NewLine, values)));
            }
            catch (Exception ex) { entries.Add(new PcInfoEntry(title, "Недоступно: " + ex.Message)); }
        }
        Query("Модель компьютера", "SELECT Manufacturer, Model FROM Win32_ComputerSystem",
            item => string.Join(" · ", new[] { V(item, "Manufacturer"), V(item, "Model") }.Where(value => !string.IsNullOrWhiteSpace(value))));
        Query("Процессор", "SELECT Name FROM Win32_Processor", item => V(item, "Name"));
        Query("Ядра и потоки", "SELECT NumberOfCores, NumberOfLogicalProcessors FROM Win32_Processor",
            item => $"{V(item, "NumberOfCores")} ядер / {V(item, "NumberOfLogicalProcessors")} логических потоков");
        Query("Частота и кэш CPU", "SELECT MaxClockSpeed, L3CacheSize FROM Win32_Processor", item =>
        {
            var mhz = ulong.TryParse(V(item, "MaxClockSpeed"), out var speed) ? speed : 0;
            var kb = ulong.TryParse(V(item, "L3CacheSize"), out var cache) ? cache : 0;
            return (mhz > 0 ? (mhz / 1000d).ToString("0.##") + " ГГц" : "частота н/д") + " · " +
                   (kb > 0 ? (kb / 1024d).ToString("0.##") + " МБ L3" : "кэш L3 н/д");
        });
        Query("Объём ОЗУ", "SELECT TotalPhysicalMemory FROM Win32_ComputerSystem",
            item => ulong.TryParse(V(item, "TotalPhysicalMemory"), out var value) ? Bytes(value) : "Недоступно");
        Query("Модули ОЗУ", "SELECT Manufacturer, PartNumber, Capacity, Speed, SMBIOSMemoryType FROM Win32_PhysicalMemory", item =>
        {
            var type = V(item, "SMBIOSMemoryType") switch { "20" => "DDR", "21" => "DDR2", "24" => "DDR3", "26" => "DDR4", "34" => "DDR5", _ => "тип н/д" };
            var size = ulong.TryParse(V(item, "Capacity"), out var value) ? Bytes(value) : "объём н/д";
            var speed = V(item, "Speed");
            return string.Join(" · ", new[] { V(item, "Manufacturer").Trim(), V(item, "PartNumber").Trim(), size, speed.Length > 0 ? speed + " МГц" : null, type }.Where(z => !string.IsNullOrWhiteSpace(z)));
        });
        Query("Видеокарты", "SELECT Name, DriverVersion, DriverDate, AdapterRAM FROM Win32_VideoController", item =>
        {
            var ram = ulong.TryParse(V(item, "AdapterRAM"), out var value) && value > 0 ? "WMI VRAM: " + Bytes(value) : "VRAM не предоставлена WMI";
            var driver = V(item, "DriverVersion");
            var driverDate = V(item, "DriverDate");
            if (driverDate.Length >= 8) { try { driverDate = ManagementDateTimeConverter.ToDateTime(driverDate).ToString("dd.MM.yyyy"); } catch { } }
            return string.Join(" · ", new[] { V(item, "Name"), driver.Length > 0 ? "драйвер " + driver : null, driverDate.Length > 0 ? "дата " + driverDate : null, ram }.Where(z => !string.IsNullOrWhiteSpace(z)));
        });
        Query("Материнская плата", "SELECT Manufacturer, Product FROM Win32_BaseBoard",
            item => string.Join(" · ", new[] { V(item, "Manufacturer"), V(item, "Product") }.Where(z => !string.IsNullOrWhiteSpace(z))));
        Query("BIOS", "SELECT SMBIOSBIOSVersion, ReleaseDate FROM Win32_BIOS", item =>
        {
            var date = V(item, "ReleaseDate");
            if (date.Length >= 8) { try { date = ManagementDateTimeConverter.ToDateTime(date).ToString("dd.MM.yyyy"); } catch { } }
            return string.Join(" · ", new[] { V(item, "SMBIOSBIOSVersion"), date }.Where(z => !string.IsNullOrWhiteSpace(z)));
        });
        Query("Накопители", "SELECT Model, Size, MediaType FROM Win32_DiskDrive", item =>
        {
            var size = ulong.TryParse(V(item, "Size"), out var value) ? Bytes(value) : "объём н/д";
            return string.Join(" · ", new[] { V(item, "Model"), size, V(item, "MediaType") }.Where(z => !string.IsNullOrWhiteSpace(z)));
        });
        Query("Разрешение и частота", "SELECT CurrentHorizontalResolution, CurrentVerticalResolution, CurrentRefreshRate FROM Win32_VideoController", item =>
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
        Query("Мониторы", "SELECT UserFriendlyName, InstanceName FROM WmiMonitorID", item =>
        {
            var chars = item["UserFriendlyName"] as ushort[];
            var name = chars is null ? string.Empty : new string(chars.Where(ch => ch != 0).Select(ch => (char)ch).ToArray()).Trim();
            return string.IsNullOrWhiteSpace(name) ? V(item, "InstanceName") : name;
        }, @"root\wmi");
        return entries;
    });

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
            removeShortcutSuffix, hideFrequent, hideRecent, checkBoxes, confirmDelete);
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
$servicePending = $serviceState -in @('Start Pending', 'Stop Pending', 'Continue Pending', 'Pause Pending')
'{0}|{1}|{2}|{3}|{4}|{5}|{6}|{7}' -f ($startMode -eq 'Disabled'),($serviceState -eq 'Running'),$servicePending,$serviceState,$startMode,$driversDisabled,$reservedState,$target
";
        var output = await RunPowerShellAsync(script);
        var values = output.Trim().Split('|');
        if (values.Length != 8)
            throw new InvalidOperationException("Не удалось прочитать параметры Windows Update.");

        if (!bool.TryParse(values[0].Trim(), out var updateDisabled) ||
            !bool.TryParse(values[1].Trim(), out var updateServiceRunning) ||
            !bool.TryParse(values[2].Trim(), out var updateServicePending) ||
            string.IsNullOrWhiteSpace(values[3]) ||
            string.IsNullOrWhiteSpace(values[4]) ||
            !bool.TryParse(values[5].Trim(), out var driversDisabled) ||
            !bool.TryParse(values[6].Trim(), out var reservedDisabled))
        {
            throw new InvalidOperationException("Windows вернула некорректное состояние параметров Windows Update.");
        }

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

    public Task PauseWindowsUpdateAsync() => RunElevatedPowerShellAsync(@"
$initial = Get-CimInstance Win32_Service -Filter ""Name='wuauserv'"" -ErrorAction Stop
if ($initial.State -ne 'Stopped') { Stop-Service -Name wuauserv -Force -ErrorAction Stop }
$deadline = (Get-Date).AddSeconds(30)
do {
    $service = Get-CimInstance Win32_Service -Filter ""Name='wuauserv'"" -ErrorAction Stop
    if ($service.State -eq 'Stopped') { break }
    if ($service.State -notin @('Stop Pending', 'Running')) {
        throw ('Служба Windows Update перешла в неожиданное состояние: ' + $service.State)
    }
    Start-Sleep -Milliseconds 500
} while ((Get-Date) -lt $deadline)
if ($service.State -ne 'Stopped') {
    throw ('Истекло время ожидания остановки Windows Update. Текущее состояние: ' + $service.State)
}
");

    public Task SetWindowsUpdateDisabledAsync(bool disabled) => RunElevatedPowerShellAsync(disabled
        ? @"
$initial = Get-CimInstance Win32_Service -Filter ""Name='wuauserv'"" -ErrorAction Stop
if ($initial.State -ne 'Stopped') { Stop-Service -Name wuauserv -Force -ErrorAction Stop }
Set-Service -Name wuauserv -StartupType Disabled -ErrorAction Stop
$deadline = (Get-Date).AddSeconds(30)
do {
    $service = Get-CimInstance Win32_Service -Filter ""Name='wuauserv'"" -ErrorAction Stop
    if ($service.State -eq 'Stopped' -and $service.StartMode -eq 'Disabled') { break }
    if ($service.State -notin @('Stop Pending', 'Stopped')) {
        throw ('Не удалось остановить Windows Update. Состояние: ' + $service.State)
    }
    Start-Sleep -Milliseconds 500
} while ((Get-Date) -lt $deadline)
if ($service.State -ne 'Stopped' -or $service.StartMode -ne 'Disabled') {
    throw ('Windows Update не перешла в требуемое состояние. State=' + $service.State + '; StartMode=' + $service.StartMode)
}
"
        : @"
Set-Service -Name wuauserv -StartupType Manual -ErrorAction Stop
$initial = Get-CimInstance Win32_Service -Filter ""Name='wuauserv'"" -ErrorAction Stop
if ($initial.State -ne 'Running') { Start-Service -Name wuauserv -ErrorAction Stop }
$deadline = (Get-Date).AddSeconds(30)
do {
    $service = Get-CimInstance Win32_Service -Filter ""Name='wuauserv'"" -ErrorAction Stop
    if ($service.State -eq 'Running' -and $service.StartMode -eq 'Manual') { break }
    if ($service.State -notin @('Start Pending', 'Running')) {
        throw ('Не удалось запустить Windows Update. Состояние: ' + $service.State)
    }
    Start-Sleep -Milliseconds 500
} while ((Get-Date) -lt $deadline)
if ($service.State -ne 'Running' -or $service.StartMode -ne 'Manual') {
    throw ('Windows Update не перешла в требуемое состояние. State=' + $service.State + '; StartMode=' + $service.StartMode)
}
");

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

    public Task SetVbsAsync(bool enabled) => RunElevatedPowerShellAsync(
        @"$path = 'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard'; " +
        "New-Item -Path $path -Force | Out-Null; " +
        $"New-ItemProperty -Path $path -Name EnableVirtualizationBasedSecurity -PropertyType DWord -Value {(enabled ? 1 : 0)} -Force | Out-Null");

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
        var raw = key?.GetValue("Hilight") as string;
        if (string.IsNullOrWhiteSpace(raw))
            return Task.FromResult("#0078D7");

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
        key.SetValue("Hilight", $"{red} {green} {blue}", RegistryValueKind.String);

        SendMessageTimeout(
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
        key.SetValue("MenuShowDelay", removeDelay ? "0" : "400", RegistryValueKind.String);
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
$match = $output | Where-Object { $_ -match '^\s*bootuxdisabled\s+(Yes|On)\s*$' }
if ($match) { 'True' } else { 'False' }
""";
        return ParseBooleanOutput(await RunElevatedPowerShellWithOutputAsync(script), "параметр загрузки Windows");
    }

    public async Task<bool> SetBootLogoDisabledAsync(bool disabled)
    {
        var script = disabled
            ? """
& bcdedit.exe /set {globalsettings} bootuxdisabled on | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'BCDEdit не смог изменить bootuxdisabled.' }
"""
            : """
$output = & bcdedit.exe /enum {globalsettings} 2>&1
if ($LASTEXITCODE -ne 0) { throw ($output -join [Environment]::NewLine) }
if ($output | Where-Object { $_ -match '^\s*bootuxdisabled\s+' }) {
    & bcdedit.exe /deletevalue {globalsettings} bootuxdisabled | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось восстановить параметр bootuxdisabled.' }
}
""";
        const string verify = """
$output = & bcdedit.exe /enum {globalsettings} 2>&1
if ($LASTEXITCODE -ne 0) { throw ($output -join [Environment]::NewLine) }
$match = $output | Where-Object { $_ -match '^\s*bootuxdisabled\s+(Yes|On)\s*$' }
if ($match) { 'True' } else { 'False' }
""";
        var actual = await RunElevatedPowerShellWithOutputAsync(script + Environment.NewLine + verify);
        return ParseBooleanOutput(actual, "проверка параметра загрузки Windows");
    }

    public async Task<bool> GetBootAnimationDisabledAsync()
    {
        const string script = """
$output = & bcdedit.exe /enum {current} 2>&1
if ($LASTEXITCODE -ne 0) { throw ($output -join [Environment]::NewLine) }
$match = $output | Where-Object { $_ -match '^\s*quietboot\s+(Yes|On)\s*$' }
if ($match) { 'True' } else { 'False' }
""";
        return ParseBooleanOutput(await RunElevatedPowerShellWithOutputAsync(script), "параметр загрузки Windows");
    }

    public async Task<bool> SetBootAnimationDisabledAsync(bool disabled)
    {
        var script = disabled
            ? """
& bcdedit.exe /set {current} quietboot on | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'BCDEdit не смог изменить quietboot.' }
"""
            : """
$output = & bcdedit.exe /enum {current} 2>&1
if ($LASTEXITCODE -ne 0) { throw ($output -join [Environment]::NewLine) }
if ($output | Where-Object { $_ -match '^\s*quietboot\s+' }) {
    & bcdedit.exe /deletevalue {current} quietboot | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось восстановить параметр quietboot.' }
}
""";
        const string verify = """
$output = & bcdedit.exe /enum {current} 2>&1
if ($LASTEXITCODE -ne 0) { throw ($output -join [Environment]::NewLine) }
$match = $output | Where-Object { $_ -match '^\s*quietboot\s+(Yes|On)\s*$' }
if ($match) { 'True' } else { 'False' }
""";
        var actual = await RunElevatedPowerShellWithOutputAsync(script + Environment.NewLine + verify);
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
        return RunElevatedPowerShellAsync(script);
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


    public async Task<UltimatePerformancePlanState> ReadUltimatePerformancePlanStateAsync()
    {
        const string script = @"
$active = & powercfg.exe /getactivescheme 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать активную схему: ' + ($active -join ' ')) }
$activeText = $active -join ' '
$activeMatch = [regex]::Match($activeText, '[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}')
if (-not $activeMatch.Success) { throw ('Не удалось определить GUID активной схемы: ' + $activeText) }
$list = & powercfg.exe /list 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось перечислить схемы: ' + ($list -join ' ')) }
$ultimateGuid = $null
foreach ($line in $list) {
    if ($line -match '([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})') {
        $candidateGuid = $Matches[1]
        if ($line -match 'Ultimate Performance|Максимальная производительность') {
            $ultimateGuid = $candidateGuid
            break
        }
    }
}
if ($ultimateGuid -and $activeMatch.Value -eq $ultimateGuid) { 'True' } else { 'False' }
";
        var output = (await RunElevatedPowerShellWithOutputAsync(script)).Trim();
        if (!bool.TryParse(output, out var isActive))
            throw new InvalidOperationException("Не удалось определить состояние схемы Ultimate Performance.");
        return new UltimatePerformancePlanState(isActive, File.Exists(UltimatePerformanceBackupPath));
    }

    public Task EnableUltimatePerformancePlanAsync()
    {
        var backupPath = UltimatePerformanceBackupPath.Replace("'", "''");
        var script = @"
$template = 'e9a42b02-d5df-448d-aa00-03f14749eb61'
$backupPath = '" + backupPath + @"'
if (Test-Path -LiteralPath $backupPath -ErrorAction Stop) { throw 'Уже существует резервная копия предыдущей схемы. Сначала восстановите её.' }
$active = & powercfg.exe /getactivescheme 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать активную схему: ' + ($active -join ' ')) }
$activeText = $active -join ' '
$activeMatch = [regex]::Match($activeText, '[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}')
if (-not $activeMatch.Success) { throw 'GUID текущей схемы питания не найден.' }
$previous = $activeMatch.Value
$list = & powercfg.exe /list 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось перечислить схемы: ' + ($list -join ' ')) }
$target = $null
foreach ($line in $list) {
    if ($line -match '([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})') {
        $candidateGuid = $Matches[1]
        if ($line -match 'Ultimate Performance|Максимальная производительность') {
            $target = $candidateGuid
            break
        }
    }
}
if (-not $target) {
    $duplicate = & powercfg.exe /duplicatescheme $template 2>&1
    if ($LASTEXITCODE -ne 0) { throw ('Не удалось создать схему максимальной производительности: ' + ($duplicate -join ' ')) }
    $duplicateText = $duplicate -join ' '
    $duplicateMatch = [regex]::Match($duplicateText, '[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}')
    if (-not $duplicateMatch.Success) { throw ('Не удалось определить GUID созданной схемы: ' + $duplicateText) }
    $target = $duplicateMatch.Value
}
if ($target -eq $previous) { throw 'Схема максимальной производительности уже активна.' }
New-Item -ItemType Directory -Path (Split-Path -Parent $backupPath) -Force -ErrorAction Stop | Out-Null
Set-Content -LiteralPath $backupPath -Value $previous -Encoding ASCII -ErrorAction Stop
& powercfg.exe /setactive $target 2>&1 | Out-Null
if ($LASTEXITCODE -ne 0) {
    Remove-Item -LiteralPath $backupPath -Force -ErrorAction SilentlyContinue
    throw 'Не удалось активировать схему максимальной производительности.'
}
$verify = (& powercfg.exe /getactivescheme 2>&1) -join ' '
if ($LASTEXITCODE -ne 0 -or $verify -notmatch [regex]::Escape($target)) {
    & powercfg.exe /setactive $previous 2>&1 | Out-Null
    $restored = (& powercfg.exe /getactivescheme 2>&1) -join ' '
    if ($LASTEXITCODE -ne 0 -or $restored -notmatch [regex]::Escape($previous)) {
        throw 'Схема не подтверждена; автоматический возврат предыдущей схемы также не подтверждён. Резервная копия сохранена.'
    }
    Remove-Item -LiteralPath $backupPath -Force -ErrorAction SilentlyContinue
    throw 'Windows не подтвердила активацию. Предыдущая схема восстановлена.'
}
";
        return RunElevatedPowerShellAsync(script);
    }

    public Task RestorePreviousPowerPlanAsync()
    {
        var backupPath = UltimatePerformanceBackupPath.Replace("'", "''");
        var script = @"
$backupPath = '" + backupPath + @"'
if (-not (Test-Path -LiteralPath $backupPath -ErrorAction Stop)) { throw 'Резервная копия предыдущей схемы не найдена. Assistant не будет выбирать Balanced вместо ваших настроек.' }
$previous = (Get-Content -LiteralPath $backupPath -Raw -ErrorAction Stop).Trim()
if ($previous -notmatch '^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}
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
foreach ($item in $packages) {
    & dism.exe /Online /Add-Package ('/PackagePath:' + $item.FullName) /NoRestart
    $code = $LASTEXITCODE
    if ($code -eq 3010) { $restartRequired = $true }
    elseif ($code -ne 0) { throw ('DISM не смог установить пакет ' + $item.Name + '. Код: ' + $code) }
}
if (-not (Test-Path -LiteralPath $gpedit -ErrorAction Stop) -and -not $restartRequired) { throw 'DISM завершился, но gpedit.msc не появился.' }
if ($restartRequired) { exit 3010 }
");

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
$base = 'HKLM:\SOFTWARE\Microsoft\Windows Photo Viewer\Capabilities\FileAssociations'
New-Item -Path $base -Force | Out-Null
$extensions = @('.jpg','.jpeg','.png','.bmp','.gif','.tif','.tiff')
foreach ($extension in $extensions) {
  New-ItemProperty -Path $base -Name $extension -Value 'PhotoViewer.FileAssoc.Tiff' -PropertyType String -Force | Out-Null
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
$actual = Get-ExecutionPolicy -Scope CurrentUser
if ($actual -ne 'RemoteSigned') { throw ('ExecutionPolicy не подтверждён. Текущее значение: ' + $actual) }
");

    public Task DisableXboxDvrAsync() => RunPowerShellAsync(@"
$gameConfig = 'HKCU:\System\GameConfigStore'
$gameDvr = 'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR'
New-Item -Path $gameConfig -Force | Out-Null
New-Item -Path $gameDvr -Force | Out-Null
New-ItemProperty -Path $gameConfig -Name 'GameDVR_Enabled' -Value 0 -PropertyType DWord -Force | Out-Null
New-ItemProperty -Path $gameDvr -Name 'AppCaptureEnabled' -Value 0 -PropertyType DWord -Force | Out-Null
$a = (Get-ItemProperty -Path $gameConfig -Name 'GameDVR_Enabled').GameDVR_Enabled
$b = (Get-ItemProperty -Path $gameDvr -Name 'AppCaptureEnabled').AppCaptureEnabled
if ($a -ne 0 -or $b -ne 0) { throw 'Windows не подтвердила отключение Game DVR.' }
");

    public Task ForceDisableHyperVAsync() => RunElevatedPowerShellAsync(@"
$featureBefore = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
if ($featureBefore -notin @('Enabled', 'Disabled', 'DisabledWithPayloadRemoved')) {
    throw ('Нельзя безопасно изменить Hyper-V во время переходного состояния: ' + $featureBefore)
}
$bcdBeforeOutput = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD до изменения: ' + ($bcdBeforeOutput -join ' ')) }
$bcdBeforeText = $bcdBeforeOutput -join [Environment]::NewLine
$bcdBeforeMatch = [regex]::Match($bcdBeforeText, '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
$bcdHadExplicitValue = $bcdBeforeMatch.Success
$bcdPreviousValue = if ($bcdHadExplicitValue) { $bcdBeforeMatch.Groups[1].Value } else { $null }
try {
    Disable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -NoRestart -ErrorAction Stop | Out-Null
    $feature = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
    if ($feature -notin @('Disabled', 'DisabledWithPayloadRemoved', 'DisablePending')) {
        throw ('Не подтверждено отключение Hyper-V. Состояние компонента: ' + $feature)
    }

    & bcdedit.exe /set '{current}' hypervisorlaunchtype Off
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось установить hypervisorlaunchtype Off в BCD.' }
    $bcd = (& bcdedit.exe /enum '{current}' 2>&1 | Out-String)
    if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD после изменения: ' + $bcd) }
    if ($bcd -notmatch '(?im)^\s*hypervisorlaunchtype\s+Off\s*$') {
        throw ('Не подтверждено отключение запуска гипервизора в BCD: ' + $bcd)
    }
    if ($feature -eq 'DisablePending') { exit 3010 }
}
catch {
    $applyError = $_.Exception.Message
    $rollbackErrors = [System.Collections.Generic.List[string]]::new()
    try {
        $currentFeature = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
        if ($featureBefore -eq 'Enabled' -and $currentFeature -ne 'Enabled') {
            Enable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -All -NoRestart -ErrorAction Stop | Out-Null
        } elseif ($featureBefore -in @('Disabled', 'DisabledWithPayloadRemoved') -and $currentFeature -notin @('Disabled', 'DisabledWithPayloadRemoved')) {
            Disable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -NoRestart -ErrorAction Stop | Out-Null
        }
        $featureRestored = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
        $featureMatches = if ($featureBefore -eq 'Enabled') { $featureRestored -eq 'Enabled' } else { $featureRestored -in @('Disabled', 'DisabledWithPayloadRemoved') }
        if (-not $featureMatches) { throw ('Исходное состояние Hyper-V не восстановлено: ' + $featureRestored) }
    } catch { $rollbackErrors.Add('Hyper-V: ' + $_.Exception.Message) }

    try {
        if ($bcdHadExplicitValue) {
            & bcdedit.exe /set '{current}' hypervisorlaunchtype $bcdPreviousValue
            if ($LASTEXITCODE -ne 0) { throw 'Не удалось вернуть прежнее значение hypervisorlaunchtype.' }
        } else {
            & bcdedit.exe /deletevalue '{current}' hypervisorlaunchtype 2>$null
            if ($LASTEXITCODE -notin @(0, 1)) { throw 'Не удалось удалить временно добавленный hypervisorlaunchtype.' }
        }
        $bcdRestoredOutput = & bcdedit.exe /enum '{current}' 2>&1
        if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить восстановленный BCD: ' + ($bcdRestoredOutput -join ' ')) }
        $bcdRestoredText = $bcdRestoredOutput -join [Environment]::NewLine
        $bcdRestoredMatch = [regex]::Match($bcdRestoredText, '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
        if ($bcdHadExplicitValue) {
            if (-not $bcdRestoredMatch.Success -or $bcdRestoredMatch.Groups[1].Value -ne $bcdPreviousValue) {
                throw 'Прежнее значение hypervisorlaunchtype не подтверждено.'
            }
        } elseif ($bcdRestoredMatch.Success) {
            throw 'Временный параметр hypervisorlaunchtype остался в BCD.'
        }
    } catch { $rollbackErrors.Add('BCD: ' + $_.Exception.Message) }

    if ($rollbackErrors.Count -gt 0) {
        throw ('Отключение Hyper-V не выполнено: ' + $applyError +
            '. Ошибки отката: ' + ($rollbackErrors -join '; '))
    }
    throw ('Отключение Hyper-V не выполнено; исходные настройки восстановлены. Причина: ' + $applyError)
}
");
    public Task RestoreHyperVStartupAsync() => RunElevatedPowerShellAsync(@"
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

    public Task CleanupWinSxsAsync() => RunElevatedPowerShellAsync(
        "dism.exe /Online /Cleanup-Image /StartComponentCleanup");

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
            return false;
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
$packages | Remove-AppxPackage -ErrorAction Stop
$remaining = @(Get-AppxPackage -Name '{packageName}' -ErrorAction Stop |
    Where-Object {{ $_.Name -eq '{packageName}' }})
if ($remaining.Count -gt 0) {{
    throw ('Пакет не удалён. Осталось экземпляров: ' + $remaining.Count)
}}";
        return RunElevatedPowerShellAsync(script);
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


    public async Task<AdvancedBootOptionsState> ReadAdvancedBootOptionsStateAsync()
    {
        const string script = @"
$output = & bcdedit.exe /enum '{globalsettings}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD: ' + ($output -join ' ')) }
$match = [regex]::Match(($output -join [Environment]::NewLine), '(?im)^\s*advancedoptions\s+(Yes|No|true|false)\s*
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


}) { throw 'Резервная копия содержит некорректный GUID. Она сохранена без изменений.' }
& powercfg.exe /setactive $previous 2>&1 | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Не удалось активировать предыдущую схему. Резервная копия сохранена.' }
$actual = (& powercfg.exe /getactivescheme 2>&1) -join ' '
if ($LASTEXITCODE -ne 0 -or $actual -notmatch [regex]::Escape($previous)) { throw 'Windows не подтвердила восстановление предыдущей схемы. Резервная копия сохранена.' }
Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
";
        return RunElevatedPowerShellAsync(script);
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
foreach ($item in $packages) {
    & dism.exe /Online /Add-Package ('/PackagePath:' + $item.FullName) /NoRestart
    $code = $LASTEXITCODE
    if ($code -eq 3010) { $restartRequired = $true }
    elseif ($code -ne 0) { throw ('DISM не смог установить пакет ' + $item.Name + '. Код: ' + $code) }
}
if (-not (Test-Path -LiteralPath $gpedit -ErrorAction Stop) -and -not $restartRequired) { throw 'DISM завершился, но gpedit.msc не появился.' }
if ($restartRequired) { exit 3010 }
");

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
$base = 'HKLM:\SOFTWARE\Microsoft\Windows Photo Viewer\Capabilities\FileAssociations'
New-Item -Path $base -Force | Out-Null
$extensions = @('.jpg','.jpeg','.png','.bmp','.gif','.tif','.tiff')
foreach ($extension in $extensions) {
  New-ItemProperty -Path $base -Name $extension -Value 'PhotoViewer.FileAssoc.Tiff' -PropertyType String -Force | Out-Null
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
$actual = Get-ExecutionPolicy -Scope CurrentUser
if ($actual -ne 'RemoteSigned') { throw ('ExecutionPolicy не подтверждён. Текущее значение: ' + $actual) }
");

    public Task DisableXboxDvrAsync() => RunPowerShellAsync(@"
$gameConfig = 'HKCU:\System\GameConfigStore'
$gameDvr = 'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR'
New-Item -Path $gameConfig -Force | Out-Null
New-Item -Path $gameDvr -Force | Out-Null
New-ItemProperty -Path $gameConfig -Name 'GameDVR_Enabled' -Value 0 -PropertyType DWord -Force | Out-Null
New-ItemProperty -Path $gameDvr -Name 'AppCaptureEnabled' -Value 0 -PropertyType DWord -Force | Out-Null
$a = (Get-ItemProperty -Path $gameConfig -Name 'GameDVR_Enabled').GameDVR_Enabled
$b = (Get-ItemProperty -Path $gameDvr -Name 'AppCaptureEnabled').AppCaptureEnabled
if ($a -ne 0 -or $b -ne 0) { throw 'Windows не подтвердила отключение Game DVR.' }
");

    public Task ForceDisableHyperVAsync() => RunElevatedPowerShellAsync(@"
$featureBefore = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
if ($featureBefore -notin @('Enabled', 'Disabled', 'DisabledWithPayloadRemoved')) {
    throw ('Нельзя безопасно изменить Hyper-V во время переходного состояния: ' + $featureBefore)
}
$bcdBeforeOutput = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD до изменения: ' + ($bcdBeforeOutput -join ' ')) }
$bcdBeforeText = $bcdBeforeOutput -join [Environment]::NewLine
$bcdBeforeMatch = [regex]::Match($bcdBeforeText, '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
$bcdHadExplicitValue = $bcdBeforeMatch.Success
$bcdPreviousValue = if ($bcdHadExplicitValue) { $bcdBeforeMatch.Groups[1].Value } else { $null }
try {
    Disable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -NoRestart -ErrorAction Stop | Out-Null
    $feature = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
    if ($feature -notin @('Disabled', 'DisabledWithPayloadRemoved', 'DisablePending')) {
        throw ('Не подтверждено отключение Hyper-V. Состояние компонента: ' + $feature)
    }

    & bcdedit.exe /set '{current}' hypervisorlaunchtype Off
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось установить hypervisorlaunchtype Off в BCD.' }
    $bcd = (& bcdedit.exe /enum '{current}' 2>&1 | Out-String)
    if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD после изменения: ' + $bcd) }
    if ($bcd -notmatch '(?im)^\s*hypervisorlaunchtype\s+Off\s*$') {
        throw ('Не подтверждено отключение запуска гипервизора в BCD: ' + $bcd)
    }
    if ($feature -eq 'DisablePending') { exit 3010 }
}
catch {
    $applyError = $_.Exception.Message
    $rollbackErrors = [System.Collections.Generic.List[string]]::new()
    try {
        $currentFeature = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
        if ($featureBefore -eq 'Enabled' -and $currentFeature -ne 'Enabled') {
            Enable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -All -NoRestart -ErrorAction Stop | Out-Null
        } elseif ($featureBefore -in @('Disabled', 'DisabledWithPayloadRemoved') -and $currentFeature -notin @('Disabled', 'DisabledWithPayloadRemoved')) {
            Disable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -NoRestart -ErrorAction Stop | Out-Null
        }
        $featureRestored = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
        $featureMatches = if ($featureBefore -eq 'Enabled') { $featureRestored -eq 'Enabled' } else { $featureRestored -in @('Disabled', 'DisabledWithPayloadRemoved') }
        if (-not $featureMatches) { throw ('Исходное состояние Hyper-V не восстановлено: ' + $featureRestored) }
    } catch { $rollbackErrors.Add('Hyper-V: ' + $_.Exception.Message) }

    try {
        if ($bcdHadExplicitValue) {
            & bcdedit.exe /set '{current}' hypervisorlaunchtype $bcdPreviousValue
            if ($LASTEXITCODE -ne 0) { throw 'Не удалось вернуть прежнее значение hypervisorlaunchtype.' }
        } else {
            & bcdedit.exe /deletevalue '{current}' hypervisorlaunchtype 2>$null
            if ($LASTEXITCODE -notin @(0, 1)) { throw 'Не удалось удалить временно добавленный hypervisorlaunchtype.' }
        }
        $bcdRestoredOutput = & bcdedit.exe /enum '{current}' 2>&1
        if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить восстановленный BCD: ' + ($bcdRestoredOutput -join ' ')) }
        $bcdRestoredText = $bcdRestoredOutput -join [Environment]::NewLine
        $bcdRestoredMatch = [regex]::Match($bcdRestoredText, '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
        if ($bcdHadExplicitValue) {
            if (-not $bcdRestoredMatch.Success -or $bcdRestoredMatch.Groups[1].Value -ne $bcdPreviousValue) {
                throw 'Прежнее значение hypervisorlaunchtype не подтверждено.'
            }
        } elseif ($bcdRestoredMatch.Success) {
            throw 'Временный параметр hypervisorlaunchtype остался в BCD.'
        }
    } catch { $rollbackErrors.Add('BCD: ' + $_.Exception.Message) }

    if ($rollbackErrors.Count -gt 0) {
        throw ('Отключение Hyper-V не выполнено: ' + $applyError +
            '. Ошибки отката: ' + ($rollbackErrors -join '; '))
    }
    throw ('Отключение Hyper-V не выполнено; исходные настройки восстановлены. Причина: ' + $applyError)
}
");
    public Task RestoreHyperVStartupAsync() => RunElevatedPowerShellAsync(@"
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

    public Task CleanupWinSxsAsync() => RunElevatedPowerShellAsync(
        "dism.exe /Online /Cleanup-Image /StartComponentCleanup");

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
            return false;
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
$packages | Remove-AppxPackage -ErrorAction Stop
$remaining = @(Get-AppxPackage -Name '{packageName}' -ErrorAction Stop |
    Where-Object {{ $_.Name -eq '{packageName}' }})
if ($remaining.Count -gt 0) {{
    throw ('Пакет не удалён. Осталось экземпляров: ' + $remaining.Count)
}}";
        return RunElevatedPowerShellAsync(script);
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


})
if (-not $match.Success) { 'Absent' } else { $match.Groups[1].Value }
";
        var value = (await RunElevatedPowerShellWithOutputAsync(script)).Trim();
        bool? enabled = value.Equals("Yes", StringComparison.OrdinalIgnoreCase) || value.Equals("true", StringComparison.OrdinalIgnoreCase)
            ? true
            : value.Equals("No", StringComparison.OrdinalIgnoreCase) || value.Equals("false", StringComparison.OrdinalIgnoreCase)
                ? false
                : value.Equals("Absent", StringComparison.OrdinalIgnoreCase) ? null
                : throw new InvalidOperationException("Не удалось распознать состояние advancedoptions в BCD.");
        return new AdvancedBootOptionsState(enabled, File.Exists(AdvancedBootOptionsBackupPath));
    }

    public Task SetAdvancedBootOptionsAsync(bool enabled)
    {
        var backupPath = AdvancedBootOptionsBackupPath.Replace("'", "''");
        var value = enabled ? "Yes" : "No";
        var script = @"
$backupPath = '" + backupPath + @"'
$output = & bcdedit.exe /enum '{globalsettings}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать исходное состояние BCD: ' + ($output -join ' ')) }
$match = [regex]::Match(($output -join [Environment]::NewLine), '(?im)^\s*advancedoptions\s+(Yes|No|true|false)\s*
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


}) { throw 'Резервная копия содержит некорректный GUID. Она сохранена без изменений.' }
& powercfg.exe /setactive $previous 2>&1 | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Не удалось активировать предыдущую схему. Резервная копия сохранена.' }
$actual = (& powercfg.exe /getactivescheme 2>&1) -join ' '
if ($LASTEXITCODE -ne 0 -or $actual -notmatch [regex]::Escape($previous)) { throw 'Windows не подтвердила восстановление предыдущей схемы. Резервная копия сохранена.' }
Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
";
        return RunElevatedPowerShellAsync(script);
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
foreach ($item in $packages) {
    & dism.exe /Online /Add-Package ('/PackagePath:' + $item.FullName) /NoRestart
    $code = $LASTEXITCODE
    if ($code -eq 3010) { $restartRequired = $true }
    elseif ($code -ne 0) { throw ('DISM не смог установить пакет ' + $item.Name + '. Код: ' + $code) }
}
if (-not (Test-Path -LiteralPath $gpedit -ErrorAction Stop) -and -not $restartRequired) { throw 'DISM завершился, но gpedit.msc не появился.' }
if ($restartRequired) { exit 3010 }
");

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
$base = 'HKLM:\SOFTWARE\Microsoft\Windows Photo Viewer\Capabilities\FileAssociations'
New-Item -Path $base -Force | Out-Null
$extensions = @('.jpg','.jpeg','.png','.bmp','.gif','.tif','.tiff')
foreach ($extension in $extensions) {
  New-ItemProperty -Path $base -Name $extension -Value 'PhotoViewer.FileAssoc.Tiff' -PropertyType String -Force | Out-Null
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
$actual = Get-ExecutionPolicy -Scope CurrentUser
if ($actual -ne 'RemoteSigned') { throw ('ExecutionPolicy не подтверждён. Текущее значение: ' + $actual) }
");

    public Task DisableXboxDvrAsync() => RunPowerShellAsync(@"
$gameConfig = 'HKCU:\System\GameConfigStore'
$gameDvr = 'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR'
New-Item -Path $gameConfig -Force | Out-Null
New-Item -Path $gameDvr -Force | Out-Null
New-ItemProperty -Path $gameConfig -Name 'GameDVR_Enabled' -Value 0 -PropertyType DWord -Force | Out-Null
New-ItemProperty -Path $gameDvr -Name 'AppCaptureEnabled' -Value 0 -PropertyType DWord -Force | Out-Null
$a = (Get-ItemProperty -Path $gameConfig -Name 'GameDVR_Enabled').GameDVR_Enabled
$b = (Get-ItemProperty -Path $gameDvr -Name 'AppCaptureEnabled').AppCaptureEnabled
if ($a -ne 0 -or $b -ne 0) { throw 'Windows не подтвердила отключение Game DVR.' }
");

    public Task ForceDisableHyperVAsync() => RunElevatedPowerShellAsync(@"
$featureBefore = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
if ($featureBefore -notin @('Enabled', 'Disabled', 'DisabledWithPayloadRemoved')) {
    throw ('Нельзя безопасно изменить Hyper-V во время переходного состояния: ' + $featureBefore)
}
$bcdBeforeOutput = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD до изменения: ' + ($bcdBeforeOutput -join ' ')) }
$bcdBeforeText = $bcdBeforeOutput -join [Environment]::NewLine
$bcdBeforeMatch = [regex]::Match($bcdBeforeText, '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
$bcdHadExplicitValue = $bcdBeforeMatch.Success
$bcdPreviousValue = if ($bcdHadExplicitValue) { $bcdBeforeMatch.Groups[1].Value } else { $null }
try {
    Disable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -NoRestart -ErrorAction Stop | Out-Null
    $feature = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
    if ($feature -notin @('Disabled', 'DisabledWithPayloadRemoved', 'DisablePending')) {
        throw ('Не подтверждено отключение Hyper-V. Состояние компонента: ' + $feature)
    }

    & bcdedit.exe /set '{current}' hypervisorlaunchtype Off
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось установить hypervisorlaunchtype Off в BCD.' }
    $bcd = (& bcdedit.exe /enum '{current}' 2>&1 | Out-String)
    if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD после изменения: ' + $bcd) }
    if ($bcd -notmatch '(?im)^\s*hypervisorlaunchtype\s+Off\s*$') {
        throw ('Не подтверждено отключение запуска гипервизора в BCD: ' + $bcd)
    }
    if ($feature -eq 'DisablePending') { exit 3010 }
}
catch {
    $applyError = $_.Exception.Message
    $rollbackErrors = [System.Collections.Generic.List[string]]::new()
    try {
        $currentFeature = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
        if ($featureBefore -eq 'Enabled' -and $currentFeature -ne 'Enabled') {
            Enable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -All -NoRestart -ErrorAction Stop | Out-Null
        } elseif ($featureBefore -in @('Disabled', 'DisabledWithPayloadRemoved') -and $currentFeature -notin @('Disabled', 'DisabledWithPayloadRemoved')) {
            Disable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -NoRestart -ErrorAction Stop | Out-Null
        }
        $featureRestored = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
        $featureMatches = if ($featureBefore -eq 'Enabled') { $featureRestored -eq 'Enabled' } else { $featureRestored -in @('Disabled', 'DisabledWithPayloadRemoved') }
        if (-not $featureMatches) { throw ('Исходное состояние Hyper-V не восстановлено: ' + $featureRestored) }
    } catch { $rollbackErrors.Add('Hyper-V: ' + $_.Exception.Message) }

    try {
        if ($bcdHadExplicitValue) {
            & bcdedit.exe /set '{current}' hypervisorlaunchtype $bcdPreviousValue
            if ($LASTEXITCODE -ne 0) { throw 'Не удалось вернуть прежнее значение hypervisorlaunchtype.' }
        } else {
            & bcdedit.exe /deletevalue '{current}' hypervisorlaunchtype 2>$null
            if ($LASTEXITCODE -notin @(0, 1)) { throw 'Не удалось удалить временно добавленный hypervisorlaunchtype.' }
        }
        $bcdRestoredOutput = & bcdedit.exe /enum '{current}' 2>&1
        if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить восстановленный BCD: ' + ($bcdRestoredOutput -join ' ')) }
        $bcdRestoredText = $bcdRestoredOutput -join [Environment]::NewLine
        $bcdRestoredMatch = [regex]::Match($bcdRestoredText, '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
        if ($bcdHadExplicitValue) {
            if (-not $bcdRestoredMatch.Success -or $bcdRestoredMatch.Groups[1].Value -ne $bcdPreviousValue) {
                throw 'Прежнее значение hypervisorlaunchtype не подтверждено.'
            }
        } elseif ($bcdRestoredMatch.Success) {
            throw 'Временный параметр hypervisorlaunchtype остался в BCD.'
        }
    } catch { $rollbackErrors.Add('BCD: ' + $_.Exception.Message) }

    if ($rollbackErrors.Count -gt 0) {
        throw ('Отключение Hyper-V не выполнено: ' + $applyError +
            '. Ошибки отката: ' + ($rollbackErrors -join '; '))
    }
    throw ('Отключение Hyper-V не выполнено; исходные настройки восстановлены. Причина: ' + $applyError)
}
");
    public Task RestoreHyperVStartupAsync() => RunElevatedPowerShellAsync(@"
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

    public Task CleanupWinSxsAsync() => RunElevatedPowerShellAsync(
        "dism.exe /Online /Cleanup-Image /StartComponentCleanup");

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
            return false;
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
$packages | Remove-AppxPackage -ErrorAction Stop
$remaining = @(Get-AppxPackage -Name '{packageName}' -ErrorAction Stop |
    Where-Object {{ $_.Name -eq '{packageName}' }})
if ($remaining.Count -gt 0) {{
    throw ('Пакет не удалён. Осталось экземпляров: ' + $remaining.Count)
}}";
        return RunElevatedPowerShellAsync(script);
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


})
if (-not (Test-Path -LiteralPath $backupPath -ErrorAction Stop)) {
    $previous = if ($match.Success) { $match.Groups[1].Value } else { 'Absent' }
    New-Item -ItemType Directory -Path (Split-Path -Parent $backupPath) -Force -ErrorAction Stop | Out-Null
    Set-Content -LiteralPath $backupPath -Value $previous -Encoding ASCII -ErrorAction Stop
}
& bcdedit.exe /set '{globalsettings}' advancedoptions " + value + @" 2>&1 | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'BCDEdit не смог изменить advancedoptions. Резервная копия исходного значения сохранена.' }
$verify = & bcdedit.exe /enum '{globalsettings}' 2>&1
if ($LASTEXITCODE -ne 0) { throw 'Не удалось проверить изменённое состояние BCD. Резервная копия сохранена.' }
$actual = [regex]::Match(($verify -join [Environment]::NewLine), '(?im)^\s*advancedoptions\s+(Yes|No|true|false)\s*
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


}) { throw 'Резервная копия содержит некорректный GUID. Она сохранена без изменений.' }
& powercfg.exe /setactive $previous 2>&1 | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Не удалось активировать предыдущую схему. Резервная копия сохранена.' }
$actual = (& powercfg.exe /getactivescheme 2>&1) -join ' '
if ($LASTEXITCODE -ne 0 -or $actual -notmatch [regex]::Escape($previous)) { throw 'Windows не подтвердила восстановление предыдущей схемы. Резервная копия сохранена.' }
Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
";
        return RunElevatedPowerShellAsync(script);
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
foreach ($item in $packages) {
    & dism.exe /Online /Add-Package ('/PackagePath:' + $item.FullName) /NoRestart
    $code = $LASTEXITCODE
    if ($code -eq 3010) { $restartRequired = $true }
    elseif ($code -ne 0) { throw ('DISM не смог установить пакет ' + $item.Name + '. Код: ' + $code) }
}
if (-not (Test-Path -LiteralPath $gpedit -ErrorAction Stop) -and -not $restartRequired) { throw 'DISM завершился, но gpedit.msc не появился.' }
if ($restartRequired) { exit 3010 }
");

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
$base = 'HKLM:\SOFTWARE\Microsoft\Windows Photo Viewer\Capabilities\FileAssociations'
New-Item -Path $base -Force | Out-Null
$extensions = @('.jpg','.jpeg','.png','.bmp','.gif','.tif','.tiff')
foreach ($extension in $extensions) {
  New-ItemProperty -Path $base -Name $extension -Value 'PhotoViewer.FileAssoc.Tiff' -PropertyType String -Force | Out-Null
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
$actual = Get-ExecutionPolicy -Scope CurrentUser
if ($actual -ne 'RemoteSigned') { throw ('ExecutionPolicy не подтверждён. Текущее значение: ' + $actual) }
");

    public Task DisableXboxDvrAsync() => RunPowerShellAsync(@"
$gameConfig = 'HKCU:\System\GameConfigStore'
$gameDvr = 'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR'
New-Item -Path $gameConfig -Force | Out-Null
New-Item -Path $gameDvr -Force | Out-Null
New-ItemProperty -Path $gameConfig -Name 'GameDVR_Enabled' -Value 0 -PropertyType DWord -Force | Out-Null
New-ItemProperty -Path $gameDvr -Name 'AppCaptureEnabled' -Value 0 -PropertyType DWord -Force | Out-Null
$a = (Get-ItemProperty -Path $gameConfig -Name 'GameDVR_Enabled').GameDVR_Enabled
$b = (Get-ItemProperty -Path $gameDvr -Name 'AppCaptureEnabled').AppCaptureEnabled
if ($a -ne 0 -or $b -ne 0) { throw 'Windows не подтвердила отключение Game DVR.' }
");

    public Task ForceDisableHyperVAsync() => RunElevatedPowerShellAsync(@"
$featureBefore = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
if ($featureBefore -notin @('Enabled', 'Disabled', 'DisabledWithPayloadRemoved')) {
    throw ('Нельзя безопасно изменить Hyper-V во время переходного состояния: ' + $featureBefore)
}
$bcdBeforeOutput = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD до изменения: ' + ($bcdBeforeOutput -join ' ')) }
$bcdBeforeText = $bcdBeforeOutput -join [Environment]::NewLine
$bcdBeforeMatch = [regex]::Match($bcdBeforeText, '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
$bcdHadExplicitValue = $bcdBeforeMatch.Success
$bcdPreviousValue = if ($bcdHadExplicitValue) { $bcdBeforeMatch.Groups[1].Value } else { $null }
try {
    Disable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -NoRestart -ErrorAction Stop | Out-Null
    $feature = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
    if ($feature -notin @('Disabled', 'DisabledWithPayloadRemoved', 'DisablePending')) {
        throw ('Не подтверждено отключение Hyper-V. Состояние компонента: ' + $feature)
    }

    & bcdedit.exe /set '{current}' hypervisorlaunchtype Off
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось установить hypervisorlaunchtype Off в BCD.' }
    $bcd = (& bcdedit.exe /enum '{current}' 2>&1 | Out-String)
    if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD после изменения: ' + $bcd) }
    if ($bcd -notmatch '(?im)^\s*hypervisorlaunchtype\s+Off\s*$') {
        throw ('Не подтверждено отключение запуска гипервизора в BCD: ' + $bcd)
    }
    if ($feature -eq 'DisablePending') { exit 3010 }
}
catch {
    $applyError = $_.Exception.Message
    $rollbackErrors = [System.Collections.Generic.List[string]]::new()
    try {
        $currentFeature = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
        if ($featureBefore -eq 'Enabled' -and $currentFeature -ne 'Enabled') {
            Enable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -All -NoRestart -ErrorAction Stop | Out-Null
        } elseif ($featureBefore -in @('Disabled', 'DisabledWithPayloadRemoved') -and $currentFeature -notin @('Disabled', 'DisabledWithPayloadRemoved')) {
            Disable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -NoRestart -ErrorAction Stop | Out-Null
        }
        $featureRestored = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
        $featureMatches = if ($featureBefore -eq 'Enabled') { $featureRestored -eq 'Enabled' } else { $featureRestored -in @('Disabled', 'DisabledWithPayloadRemoved') }
        if (-not $featureMatches) { throw ('Исходное состояние Hyper-V не восстановлено: ' + $featureRestored) }
    } catch { $rollbackErrors.Add('Hyper-V: ' + $_.Exception.Message) }

    try {
        if ($bcdHadExplicitValue) {
            & bcdedit.exe /set '{current}' hypervisorlaunchtype $bcdPreviousValue
            if ($LASTEXITCODE -ne 0) { throw 'Не удалось вернуть прежнее значение hypervisorlaunchtype.' }
        } else {
            & bcdedit.exe /deletevalue '{current}' hypervisorlaunchtype 2>$null
            if ($LASTEXITCODE -notin @(0, 1)) { throw 'Не удалось удалить временно добавленный hypervisorlaunchtype.' }
        }
        $bcdRestoredOutput = & bcdedit.exe /enum '{current}' 2>&1
        if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить восстановленный BCD: ' + ($bcdRestoredOutput -join ' ')) }
        $bcdRestoredText = $bcdRestoredOutput -join [Environment]::NewLine
        $bcdRestoredMatch = [regex]::Match($bcdRestoredText, '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
        if ($bcdHadExplicitValue) {
            if (-not $bcdRestoredMatch.Success -or $bcdRestoredMatch.Groups[1].Value -ne $bcdPreviousValue) {
                throw 'Прежнее значение hypervisorlaunchtype не подтверждено.'
            }
        } elseif ($bcdRestoredMatch.Success) {
            throw 'Временный параметр hypervisorlaunchtype остался в BCD.'
        }
    } catch { $rollbackErrors.Add('BCD: ' + $_.Exception.Message) }

    if ($rollbackErrors.Count -gt 0) {
        throw ('Отключение Hyper-V не выполнено: ' + $applyError +
            '. Ошибки отката: ' + ($rollbackErrors -join '; '))
    }
    throw ('Отключение Hyper-V не выполнено; исходные настройки восстановлены. Причина: ' + $applyError)
}
");
    public Task RestoreHyperVStartupAsync() => RunElevatedPowerShellAsync(@"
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

    public Task CleanupWinSxsAsync() => RunElevatedPowerShellAsync(
        "dism.exe /Online /Cleanup-Image /StartComponentCleanup");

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
            return false;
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
$packages | Remove-AppxPackage -ErrorAction Stop
$remaining = @(Get-AppxPackage -Name '{packageName}' -ErrorAction Stop |
    Where-Object {{ $_.Name -eq '{packageName}' }})
if ($remaining.Count -gt 0) {{
    throw ('Пакет не удалён. Осталось экземпляров: ' + $remaining.Count)
}}";
        return RunElevatedPowerShellAsync(script);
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


})
if (-not $actual.Success -or $actual.Groups[1].Value -notin @('" + value + @"', '" + (enabled ? "true" : "false") + @"')) {
    $backup = (Get-Content -LiteralPath $backupPath -Raw -ErrorAction Stop).Trim()
    if ($backup -eq 'Absent') { & bcdedit.exe /deletevalue '{globalsettings}' advancedoptions 2>&1 | Out-Null }
    else { & bcdedit.exe /set '{globalsettings}' advancedoptions $backup 2>&1 | Out-Null }
    throw 'Windows не подтвердила новое значение advancedoptions. Выполнена попытка возврата исходного значения; резервная копия сохранена.'
}
";
        return RunElevatedPowerShellAsync(script);
    }

    public Task RestoreAdvancedBootOptionsAsync()
    {
        var backupPath = AdvancedBootOptionsBackupPath.Replace("'", "''");
        var script = @"
$backupPath = '" + backupPath + @"'
if (-not (Test-Path -LiteralPath $backupPath -ErrorAction Stop)) { throw 'Резервная копия advancedoptions не найдена.' }
$previous = (Get-Content -LiteralPath $backupPath -Raw -ErrorAction Stop).Trim()
if ($previous -notin @('Absent', 'Yes', 'No', 'true', 'false')) { throw 'Резервная копия содержит неизвестное значение. Она сохранена.' }
if ($previous -eq 'Absent') {
    & bcdedit.exe /deletevalue '{globalsettings}' advancedoptions 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось удалить ранее отсутствовавший параметр. Резервная копия сохранена.' }
} else {
    & bcdedit.exe /set '{globalsettings}' advancedoptions $previous 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось восстановить исходное значение advancedoptions. Резервная копия сохранена.' }
}
$verify = & bcdedit.exe /enum '{globalsettings}' 2>&1
if ($LASTEXITCODE -ne 0) { throw 'Не удалось проверить восстановление BCD. Резервная копия сохранена.' }
$match = [regex]::Match(($verify -join [Environment]::NewLine), '(?im)^\s*advancedoptions\s+(Yes|No|true|false)\s*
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


}) { throw 'Резервная копия содержит некорректный GUID. Она сохранена без изменений.' }
& powercfg.exe /setactive $previous 2>&1 | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Не удалось активировать предыдущую схему. Резервная копия сохранена.' }
$actual = (& powercfg.exe /getactivescheme 2>&1) -join ' '
if ($LASTEXITCODE -ne 0 -or $actual -notmatch [regex]::Escape($previous)) { throw 'Windows не подтвердила восстановление предыдущей схемы. Резервная копия сохранена.' }
Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
";
        return RunElevatedPowerShellAsync(script);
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
foreach ($item in $packages) {
    & dism.exe /Online /Add-Package ('/PackagePath:' + $item.FullName) /NoRestart
    $code = $LASTEXITCODE
    if ($code -eq 3010) { $restartRequired = $true }
    elseif ($code -ne 0) { throw ('DISM не смог установить пакет ' + $item.Name + '. Код: ' + $code) }
}
if (-not (Test-Path -LiteralPath $gpedit -ErrorAction Stop) -and -not $restartRequired) { throw 'DISM завершился, но gpedit.msc не появился.' }
if ($restartRequired) { exit 3010 }
");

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
$base = 'HKLM:\SOFTWARE\Microsoft\Windows Photo Viewer\Capabilities\FileAssociations'
New-Item -Path $base -Force | Out-Null
$extensions = @('.jpg','.jpeg','.png','.bmp','.gif','.tif','.tiff')
foreach ($extension in $extensions) {
  New-ItemProperty -Path $base -Name $extension -Value 'PhotoViewer.FileAssoc.Tiff' -PropertyType String -Force | Out-Null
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
$actual = Get-ExecutionPolicy -Scope CurrentUser
if ($actual -ne 'RemoteSigned') { throw ('ExecutionPolicy не подтверждён. Текущее значение: ' + $actual) }
");

    public Task DisableXboxDvrAsync() => RunPowerShellAsync(@"
$gameConfig = 'HKCU:\System\GameConfigStore'
$gameDvr = 'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR'
New-Item -Path $gameConfig -Force | Out-Null
New-Item -Path $gameDvr -Force | Out-Null
New-ItemProperty -Path $gameConfig -Name 'GameDVR_Enabled' -Value 0 -PropertyType DWord -Force | Out-Null
New-ItemProperty -Path $gameDvr -Name 'AppCaptureEnabled' -Value 0 -PropertyType DWord -Force | Out-Null
$a = (Get-ItemProperty -Path $gameConfig -Name 'GameDVR_Enabled').GameDVR_Enabled
$b = (Get-ItemProperty -Path $gameDvr -Name 'AppCaptureEnabled').AppCaptureEnabled
if ($a -ne 0 -or $b -ne 0) { throw 'Windows не подтвердила отключение Game DVR.' }
");

    public Task ForceDisableHyperVAsync() => RunElevatedPowerShellAsync(@"
$featureBefore = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
if ($featureBefore -notin @('Enabled', 'Disabled', 'DisabledWithPayloadRemoved')) {
    throw ('Нельзя безопасно изменить Hyper-V во время переходного состояния: ' + $featureBefore)
}
$bcdBeforeOutput = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD до изменения: ' + ($bcdBeforeOutput -join ' ')) }
$bcdBeforeText = $bcdBeforeOutput -join [Environment]::NewLine
$bcdBeforeMatch = [regex]::Match($bcdBeforeText, '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
$bcdHadExplicitValue = $bcdBeforeMatch.Success
$bcdPreviousValue = if ($bcdHadExplicitValue) { $bcdBeforeMatch.Groups[1].Value } else { $null }
try {
    Disable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -NoRestart -ErrorAction Stop | Out-Null
    $feature = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
    if ($feature -notin @('Disabled', 'DisabledWithPayloadRemoved', 'DisablePending')) {
        throw ('Не подтверждено отключение Hyper-V. Состояние компонента: ' + $feature)
    }

    & bcdedit.exe /set '{current}' hypervisorlaunchtype Off
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось установить hypervisorlaunchtype Off в BCD.' }
    $bcd = (& bcdedit.exe /enum '{current}' 2>&1 | Out-String)
    if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD после изменения: ' + $bcd) }
    if ($bcd -notmatch '(?im)^\s*hypervisorlaunchtype\s+Off\s*$') {
        throw ('Не подтверждено отключение запуска гипервизора в BCD: ' + $bcd)
    }
    if ($feature -eq 'DisablePending') { exit 3010 }
}
catch {
    $applyError = $_.Exception.Message
    $rollbackErrors = [System.Collections.Generic.List[string]]::new()
    try {
        $currentFeature = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
        if ($featureBefore -eq 'Enabled' -and $currentFeature -ne 'Enabled') {
            Enable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -All -NoRestart -ErrorAction Stop | Out-Null
        } elseif ($featureBefore -in @('Disabled', 'DisabledWithPayloadRemoved') -and $currentFeature -notin @('Disabled', 'DisabledWithPayloadRemoved')) {
            Disable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -NoRestart -ErrorAction Stop | Out-Null
        }
        $featureRestored = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
        $featureMatches = if ($featureBefore -eq 'Enabled') { $featureRestored -eq 'Enabled' } else { $featureRestored -in @('Disabled', 'DisabledWithPayloadRemoved') }
        if (-not $featureMatches) { throw ('Исходное состояние Hyper-V не восстановлено: ' + $featureRestored) }
    } catch { $rollbackErrors.Add('Hyper-V: ' + $_.Exception.Message) }

    try {
        if ($bcdHadExplicitValue) {
            & bcdedit.exe /set '{current}' hypervisorlaunchtype $bcdPreviousValue
            if ($LASTEXITCODE -ne 0) { throw 'Не удалось вернуть прежнее значение hypervisorlaunchtype.' }
        } else {
            & bcdedit.exe /deletevalue '{current}' hypervisorlaunchtype 2>$null
            if ($LASTEXITCODE -notin @(0, 1)) { throw 'Не удалось удалить временно добавленный hypervisorlaunchtype.' }
        }
        $bcdRestoredOutput = & bcdedit.exe /enum '{current}' 2>&1
        if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить восстановленный BCD: ' + ($bcdRestoredOutput -join ' ')) }
        $bcdRestoredText = $bcdRestoredOutput -join [Environment]::NewLine
        $bcdRestoredMatch = [regex]::Match($bcdRestoredText, '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
        if ($bcdHadExplicitValue) {
            if (-not $bcdRestoredMatch.Success -or $bcdRestoredMatch.Groups[1].Value -ne $bcdPreviousValue) {
                throw 'Прежнее значение hypervisorlaunchtype не подтверждено.'
            }
        } elseif ($bcdRestoredMatch.Success) {
            throw 'Временный параметр hypervisorlaunchtype остался в BCD.'
        }
    } catch { $rollbackErrors.Add('BCD: ' + $_.Exception.Message) }

    if ($rollbackErrors.Count -gt 0) {
        throw ('Отключение Hyper-V не выполнено: ' + $applyError +
            '. Ошибки отката: ' + ($rollbackErrors -join '; '))
    }
    throw ('Отключение Hyper-V не выполнено; исходные настройки восстановлены. Причина: ' + $applyError)
}
");
    public Task RestoreHyperVStartupAsync() => RunElevatedPowerShellAsync(@"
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

    public Task CleanupWinSxsAsync() => RunElevatedPowerShellAsync(
        "dism.exe /Online /Cleanup-Image /StartComponentCleanup");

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
            return false;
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
$packages | Remove-AppxPackage -ErrorAction Stop
$remaining = @(Get-AppxPackage -Name '{packageName}' -ErrorAction Stop |
    Where-Object {{ $_.Name -eq '{packageName}' }})
if ($remaining.Count -gt 0) {{
    throw ('Пакет не удалён. Осталось экземпляров: ' + $remaining.Count)
}}";
        return RunElevatedPowerShellAsync(script);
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


})
if ($previous -eq 'Absent' -and $match.Success) { throw 'Параметр должен отсутствовать, но Windows вернула значение. Резервная копия сохранена.' }
if ($previous -ne 'Absent' -and (-not $match.Success -or $match.Groups[1].Value -ne $previous)) { throw 'Windows не подтвердила восстановление исходного значения. Резервная копия сохранена.' }
Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
";
        return RunElevatedPowerShellAsync(script);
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


}) { throw 'Резервная копия содержит некорректный GUID. Она сохранена без изменений.' }
& powercfg.exe /setactive $previous 2>&1 | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Не удалось активировать предыдущую схему. Резервная копия сохранена.' }
$actual = (& powercfg.exe /getactivescheme 2>&1) -join ' '
if ($LASTEXITCODE -ne 0 -or $actual -notmatch [regex]::Escape($previous)) { throw 'Windows не подтвердила восстановление предыдущей схемы. Резервная копия сохранена.' }
Remove-Item -LiteralPath $backupPath -Force -ErrorAction Stop
";
        return RunElevatedPowerShellAsync(script);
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
foreach ($item in $packages) {
    & dism.exe /Online /Add-Package ('/PackagePath:' + $item.FullName) /NoRestart
    $code = $LASTEXITCODE
    if ($code -eq 3010) { $restartRequired = $true }
    elseif ($code -ne 0) { throw ('DISM не смог установить пакет ' + $item.Name + '. Код: ' + $code) }
}
if (-not (Test-Path -LiteralPath $gpedit -ErrorAction Stop) -and -not $restartRequired) { throw 'DISM завершился, но gpedit.msc не появился.' }
if ($restartRequired) { exit 3010 }
");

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
$base = 'HKLM:\SOFTWARE\Microsoft\Windows Photo Viewer\Capabilities\FileAssociations'
New-Item -Path $base -Force | Out-Null
$extensions = @('.jpg','.jpeg','.png','.bmp','.gif','.tif','.tiff')
foreach ($extension in $extensions) {
  New-ItemProperty -Path $base -Name $extension -Value 'PhotoViewer.FileAssoc.Tiff' -PropertyType String -Force | Out-Null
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
$actual = Get-ExecutionPolicy -Scope CurrentUser
if ($actual -ne 'RemoteSigned') { throw ('ExecutionPolicy не подтверждён. Текущее значение: ' + $actual) }
");

    public Task DisableXboxDvrAsync() => RunPowerShellAsync(@"
$gameConfig = 'HKCU:\System\GameConfigStore'
$gameDvr = 'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR'
New-Item -Path $gameConfig -Force | Out-Null
New-Item -Path $gameDvr -Force | Out-Null
New-ItemProperty -Path $gameConfig -Name 'GameDVR_Enabled' -Value 0 -PropertyType DWord -Force | Out-Null
New-ItemProperty -Path $gameDvr -Name 'AppCaptureEnabled' -Value 0 -PropertyType DWord -Force | Out-Null
$a = (Get-ItemProperty -Path $gameConfig -Name 'GameDVR_Enabled').GameDVR_Enabled
$b = (Get-ItemProperty -Path $gameDvr -Name 'AppCaptureEnabled').AppCaptureEnabled
if ($a -ne 0 -or $b -ne 0) { throw 'Windows не подтвердила отключение Game DVR.' }
");

    public Task ForceDisableHyperVAsync() => RunElevatedPowerShellAsync(@"
$featureBefore = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
if ($featureBefore -notin @('Enabled', 'Disabled', 'DisabledWithPayloadRemoved')) {
    throw ('Нельзя безопасно изменить Hyper-V во время переходного состояния: ' + $featureBefore)
}
$bcdBeforeOutput = & bcdedit.exe /enum '{current}' 2>&1
if ($LASTEXITCODE -ne 0) { throw ('Не удалось прочитать BCD до изменения: ' + ($bcdBeforeOutput -join ' ')) }
$bcdBeforeText = $bcdBeforeOutput -join [Environment]::NewLine
$bcdBeforeMatch = [regex]::Match($bcdBeforeText, '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
$bcdHadExplicitValue = $bcdBeforeMatch.Success
$bcdPreviousValue = if ($bcdHadExplicitValue) { $bcdBeforeMatch.Groups[1].Value } else { $null }
try {
    Disable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -NoRestart -ErrorAction Stop | Out-Null
    $feature = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
    if ($feature -notin @('Disabled', 'DisabledWithPayloadRemoved', 'DisablePending')) {
        throw ('Не подтверждено отключение Hyper-V. Состояние компонента: ' + $feature)
    }

    & bcdedit.exe /set '{current}' hypervisorlaunchtype Off
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось установить hypervisorlaunchtype Off в BCD.' }
    $bcd = (& bcdedit.exe /enum '{current}' 2>&1 | Out-String)
    if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить BCD после изменения: ' + $bcd) }
    if ($bcd -notmatch '(?im)^\s*hypervisorlaunchtype\s+Off\s*$') {
        throw ('Не подтверждено отключение запуска гипервизора в BCD: ' + $bcd)
    }
    if ($feature -eq 'DisablePending') { exit 3010 }
}
catch {
    $applyError = $_.Exception.Message
    $rollbackErrors = [System.Collections.Generic.List[string]]::new()
    try {
        $currentFeature = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
        if ($featureBefore -eq 'Enabled' -and $currentFeature -ne 'Enabled') {
            Enable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -All -NoRestart -ErrorAction Stop | Out-Null
        } elseif ($featureBefore -in @('Disabled', 'DisabledWithPayloadRemoved') -and $currentFeature -notin @('Disabled', 'DisabledWithPayloadRemoved')) {
            Disable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -NoRestart -ErrorAction Stop | Out-Null
        }
        $featureRestored = [string](Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop).State
        $featureMatches = if ($featureBefore -eq 'Enabled') { $featureRestored -eq 'Enabled' } else { $featureRestored -in @('Disabled', 'DisabledWithPayloadRemoved') }
        if (-not $featureMatches) { throw ('Исходное состояние Hyper-V не восстановлено: ' + $featureRestored) }
    } catch { $rollbackErrors.Add('Hyper-V: ' + $_.Exception.Message) }

    try {
        if ($bcdHadExplicitValue) {
            & bcdedit.exe /set '{current}' hypervisorlaunchtype $bcdPreviousValue
            if ($LASTEXITCODE -ne 0) { throw 'Не удалось вернуть прежнее значение hypervisorlaunchtype.' }
        } else {
            & bcdedit.exe /deletevalue '{current}' hypervisorlaunchtype 2>$null
            if ($LASTEXITCODE -notin @(0, 1)) { throw 'Не удалось удалить временно добавленный hypervisorlaunchtype.' }
        }
        $bcdRestoredOutput = & bcdedit.exe /enum '{current}' 2>&1
        if ($LASTEXITCODE -ne 0) { throw ('Не удалось проверить восстановленный BCD: ' + ($bcdRestoredOutput -join ' ')) }
        $bcdRestoredText = $bcdRestoredOutput -join [Environment]::NewLine
        $bcdRestoredMatch = [regex]::Match($bcdRestoredText, '(?im)^\s*hypervisorlaunchtype\s+(\S+)')
        if ($bcdHadExplicitValue) {
            if (-not $bcdRestoredMatch.Success -or $bcdRestoredMatch.Groups[1].Value -ne $bcdPreviousValue) {
                throw 'Прежнее значение hypervisorlaunchtype не подтверждено.'
            }
        } elseif ($bcdRestoredMatch.Success) {
            throw 'Временный параметр hypervisorlaunchtype остался в BCD.'
        }
    } catch { $rollbackErrors.Add('BCD: ' + $_.Exception.Message) }

    if ($rollbackErrors.Count -gt 0) {
        throw ('Отключение Hyper-V не выполнено: ' + $applyError +
            '. Ошибки отката: ' + ($rollbackErrors -join '; '))
    }
    throw ('Отключение Hyper-V не выполнено; исходные настройки восстановлены. Причина: ' + $applyError)
}
");
    public Task RestoreHyperVStartupAsync() => RunElevatedPowerShellAsync(@"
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

    public Task CleanupWinSxsAsync() => RunElevatedPowerShellAsync(
        "dism.exe /Online /Cleanup-Image /StartComponentCleanup");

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
            return false;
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
$packages | Remove-AppxPackage -ErrorAction Stop
$remaining = @(Get-AppxPackage -Name '{packageName}' -ErrorAction Stop |
    Where-Object {{ $_.Name -eq '{packageName}' }})
if ($remaining.Count -gt 0) {{
    throw ('Пакет не удалён. Осталось экземпляров: ' + $remaining.Count)
}}";
        return RunElevatedPowerShellAsync(script);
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