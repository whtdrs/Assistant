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

namespace Assistant;

public sealed record MemoryIntegrityState(bool Configured, bool? Running);

public sealed record WindowsSettingsSnapshot(
    bool HyperVEnabled,
    bool VbsEnabled,
    bool IndexingEnabled,
    bool IndexingRunning,
    int? Ipv4Ttl,
    int? Ipv6HopLimit);

public sealed record WindowsPerformanceSnapshot(
    int ProcessorAcPercent,
    int ProcessorDcPercent,
    int SleepAcMinutes,
    int SleepDcMinutes,
    int DisplayAcMinutes,
    int DisplayDcMinutes,
    bool HasSavedPowerTimerBackup)
{
    public bool AllPowerTimersDisabled =>
        SleepAcMinutes == 0 && SleepDcMinutes == 0 && DisplayAcMinutes == 0 && DisplayDcMinutes == 0;
}

public sealed record WindowsUpdateSnapshot(
    bool UpdateDisabled,
    bool UpdateServiceRunning,
    bool DriverUpdatesDisabled,
    bool ReservedStorageDisabled,
    long CacheSizeBytes,
    string? TargetReleaseVersion);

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


public sealed record WindowsInfoSnapshot(
    string ProductName,
    string Edition,
    string DisplayVersion,
    string Build,
    string Architecture,
    string InstallDate);


public sealed class WindowsSettingsService
{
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
        var showThisPc = Convert.ToInt32(desktopIconsKey?.GetValue(thisPcClsid, 1) ?? 1) == 0;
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
$deviceGuard = Get-CimInstance -Namespace 'root\Microsoft\Windows\DeviceGuard' -ClassName Win32_DeviceGuard -ErrorAction SilentlyContinue
$vbsPolicy = (Get-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard' -Name EnableVirtualizationBasedSecurity -ErrorAction SilentlyContinue).EnableVirtualizationBasedSecurity
$vbs = ($vbsPolicy -eq 1) -or ($null -ne $deviceGuard -and $deviceGuard.VirtualizationBasedSecurityStatus -gt 0)
$indexingService = Get-CimInstance Win32_Service -Filter ""Name='WSearch'"" -ErrorAction Stop
$indexing = ($indexingService.StartMode -ne 'Disabled')
$indexingRunning = ($indexingService.State -eq 'Running')
$ttl = (Get-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters' -Name DefaultTTL -ErrorAction SilentlyContinue).DefaultTTL
$hop = (Get-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters' -Name DefaultHopLimit -ErrorAction SilentlyContinue).DefaultHopLimit
$ttlText = if ($null -eq $ttl) { '128' } else { [string]$ttl }
$hopText = if ($null -eq $hop) { '128' } else { [string]$hop }
'{0}|{1}|{2}|{3}|{4}|{5}' -f $hyperV,$vbs,$indexing,$indexingRunning,$ttlText,$hopText
";
        var output = await RunPowerShellAsync(script);
        var values = output.Trim().Split('|');
        if (values.Length != 6)
            throw new InvalidOperationException("Не удалось прочитать состояние компонентов Windows.");

        return new WindowsSettingsSnapshot(
            bool.TryParse(values[0], out var hyperV) && hyperV,
            bool.TryParse(values[1], out var vbs) && vbs,
            bool.TryParse(values[2], out var indexing) && indexing,
            bool.TryParse(values[3], out var indexingRunning) && indexingRunning,
            int.TryParse(values[4], out var ttl) ? ttl : null,
            int.TryParse(values[5], out var hop) ? hop : null);
    }

    public async Task<WindowsUpdateSnapshot> ReadWindowsUpdateSnapshotAsync()
    {
        const string script = @"
$wu = Get-CimInstance Win32_Service -Filter ""Name='wuauserv'"" -ErrorAction Stop
$driver = (Get-ItemProperty -Path 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate' -Name ExcludeWUDriversInQualityUpdate -ErrorAction SilentlyContinue).ExcludeWUDriversInQualityUpdate
$reserved = Get-WindowsReservedStorageState -ErrorAction Stop
if ($null -eq $reserved -or $null -eq $reserved.ReservedStorageState) { throw 'Windows не вернула состояние Reserved Storage.' }
$reservedState = [string]$reserved.ReservedStorageState -eq 'Disabled'
$policy = Get-ItemProperty -Path 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate' -ErrorAction SilentlyContinue
$target = if ($null -ne $policy -and $policy.TargetReleaseVersion -eq 1 -and -not [string]::IsNullOrWhiteSpace([string]$policy.TargetReleaseVersionInfo)) { [string]$policy.TargetReleaseVersionInfo } else { '' }
'{0}|{1}|{2}|{3}|{4}' -f ($wu.StartMode -eq 'Disabled'),($wu.State -eq 'Running'),($driver -eq 1),$reservedState,$target
";
        var output = await RunPowerShellAsync(script);
        var values = output.Trim().Split('|');
        if (values.Length != 5)
            throw new InvalidOperationException("Не удалось прочитать параметры Windows Update.");

        return new WindowsUpdateSnapshot(
            bool.TryParse(values[0], out var updateDisabled) && updateDisabled,
            bool.TryParse(values[1], out var updateServiceRunning) && updateServiceRunning,
            bool.TryParse(values[2], out var driversDisabled) && driversDisabled,
            bool.TryParse(values[3], out var reservedDisabled) && reservedDisabled,
            0,
            string.IsNullOrWhiteSpace(values[4]) ? null : values[4].Trim());
    }

    public Task PauseWindowsUpdateAsync() => RunElevatedPowerShellAsync(
        "Stop-Service -Name wuauserv -Force -ErrorAction Stop");

    public Task SetWindowsUpdateDisabledAsync(bool disabled) => RunElevatedPowerShellAsync(disabled
        ? "Stop-Service -Name wuauserv -Force -ErrorAction SilentlyContinue; Set-Service -Name wuauserv -StartupType Disabled"
        : "Set-Service -Name wuauserv -StartupType Manual; Start-Service -Name wuauserv");

    public Task<long> GetWindowsUpdateCacheSizeAsync() => GetWindowsUpdateCacheSizeCoreAsync();

    private static Task<long> GetWindowsUpdateCacheSizeCoreAsync() => Task.Run(() =>
    {
        var downloadPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "SoftwareDistribution", "Download");
        if (!Directory.Exists(downloadPath))
            return 0L;

        long totalBytes = 0;
        var pending = new Stack<string>();
        pending.Push(downloadPath);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            try
            {
                foreach (var file in Directory.EnumerateFiles(directory))
                {
                    try { totalBytes += new FileInfo(file).Length; }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }

                foreach (var child in Directory.EnumerateDirectories(directory))
                    pending.Push(child);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        return totalBytes;
    });

    public Task ClearWindowsUpdateCacheAsync() => RunElevatedPowerShellAsync(@"
$service = Get-Service -Name wuauserv -ErrorAction Stop
$wasRunning = $service.Status -eq 'Running'
try {
    if ($wasRunning) { Stop-Service -Name wuauserv -Force -ErrorAction Stop }
    $downloadPath = Join-Path $env:windir 'SoftwareDistribution\Download'
    if (Test-Path $downloadPath) {
        Get-ChildItem -LiteralPath $downloadPath -Force -ErrorAction Stop | Remove-Item -Recurse -Force -ErrorAction Stop
    }
}
finally {
    if ($wasRunning) { Start-Service -Name wuauserv -ErrorAction SilentlyContinue }
}");

    public Task SetDriverUpdatesDisabledAsync(bool disabled) => RunElevatedPowerShellAsync(@"
$path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate'
New-Item -Path $path -Force | Out-Null
if (" + (disabled ? "$true" : "$false") + @") {
    New-ItemProperty -Path $path -Name ExcludeWUDriversInQualityUpdate -PropertyType DWord -Value 1 -Force | Out-Null
} else {
    Remove-ItemProperty -Path $path -Name ExcludeWUDriversInQualityUpdate -ErrorAction SilentlyContinue
}");

    public Task SetReservedStorageDisabledAsync(bool disabled) => RunElevatedPowerShellAsync(
        "dism.exe /Online /Set-ReservedStorageState /State:" + (disabled ? "Disabled" : "Enabled"));

    public Task SetTargetReleaseVersionAsync(string version)
    {
        if (!Regex.IsMatch(version, @"^\d{2}H[12]$"))
            throw new ArgumentException("Выберите поддерживаемую версию Windows.", nameof(version));

        var script = @"
$path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate'
New-Item -Path $path -Force | Out-Null
New-ItemProperty -Path $path -Name ProductVersion -PropertyType String -Value 'Windows 11' -Force | Out-Null
New-ItemProperty -Path $path -Name TargetReleaseVersion -PropertyType DWord -Value 1 -Force | Out-Null
New-ItemProperty -Path $path -Name TargetReleaseVersionInfo -PropertyType String -Value '" + version + @"' -Force | Out-Null";
        return RunElevatedPowerShellAsync(script);
    }

    public Task ClearTargetReleaseVersionAsync() => RunElevatedPowerShellAsync(@"
$path = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate'
Remove-ItemProperty -Path $path -Name ProductVersion -ErrorAction SilentlyContinue
Remove-ItemProperty -Path $path -Name TargetReleaseVersion -ErrorAction SilentlyContinue
Remove-ItemProperty -Path $path -Name TargetReleaseVersionInfo -ErrorAction SilentlyContinue");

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

    public Task SetHyperVAsync(bool enabled) => RunElevatedPowerShellAsync(enabled
        ? "dism.exe /Online /Enable-Feature /FeatureName:Microsoft-Hyper-V-All /All /NoRestart"
        : "dism.exe /Online /Disable-Feature /FeatureName:Microsoft-Hyper-V-All /NoRestart");

    public Task SetVbsAsync(bool enabled) => RunElevatedPowerShellAsync(
        @"$path = 'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard'; " +
        "New-Item -Path $path -Force | Out-Null; " +
        $"New-ItemProperty -Path $path -Name EnableVirtualizationBasedSecurity -PropertyType DWord -Value {(enabled ? 1 : 0)} -Force | Out-Null");

    public Task SetIndexingAsync(bool enabled) => RunElevatedPowerShellAsync(enabled
        ? "Set-Service -Name WSearch -StartupType Automatic; Start-Service -Name WSearch"
        : "Stop-Service -Name WSearch -Force -ErrorAction SilentlyContinue; Set-Service -Name WSearch -StartupType Disabled");

    public Task SetTtlAsync(int value)
    {
        if (value is < 1 or > 255)
            throw new ArgumentOutOfRangeException(nameof(value), "TTL должен быть в диапазоне от 1 до 255.");

        var script =
            "$v = " + value + "; " +
            @"$p4 = 'HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters'; " +
            @"$p6 = 'HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters'; " +
            "New-Item -Path $p4 -Force | Out-Null; New-Item -Path $p6 -Force | Out-Null; " +
            "New-ItemProperty -Path $p4 -Name DefaultTTL -PropertyType DWord -Value $v -Force | Out-Null; " +
            "New-ItemProperty -Path $p6 -Name DefaultHopLimit -PropertyType DWord -Value $v -Force | Out-Null";
        return RunElevatedPowerShellAsync(script);
    }

    public Task RestoreDefaultTtlAsync() => RunElevatedPowerShellAsync(
        @"Remove-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters' -Name DefaultTTL -ErrorAction SilentlyContinue; " +
        @"Remove-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters' -Name DefaultHopLimit -ErrorAction SilentlyContinue");

    public async Task<MemoryIntegrityState> GetMemoryIntegrityStateAsync()
    {
        const string script = @"
$path = 'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity'
$registryValue = (Get-ItemProperty -Path $path -Name Enabled -ErrorAction SilentlyContinue).Enabled
$deviceGuard = Get-CimInstance -Namespace 'root\Microsoft\Windows\DeviceGuard' -ClassName Win32_DeviceGuard -ErrorAction SilentlyContinue
if ($null -ne $registryValue) {
  $configured = ($registryValue -eq 1)
} else {
  $configured = ($null -ne $deviceGuard -and @($deviceGuard.SecurityServicesConfigured) -contains 2)
}
$running = if ($null -eq $deviceGuard) { $null } else { @($deviceGuard.SecurityServicesRunning) -contains 2 }
[pscustomobject]@{ Configured = $configured; Running = $running } | ConvertTo-Json -Compress
";
        var json = (await RunPowerShellAsync(script)).Trim();
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var runningState = root.TryGetProperty("Running", out var running)
            && running.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? running.GetBoolean()
                : (bool?)null;
        return new MemoryIntegrityState(
            root.TryGetProperty("Configured", out var configured) && configured.GetBoolean(),
            runningState);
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
$value = (Get-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Control\BitLocker' -Name PreventDeviceEncryption -ErrorAction SilentlyContinue).PreventDeviceEncryption
$value -eq 1
";
        return bool.TryParse((await RunPowerShellAsync(script)).Trim(), out var prevented) && prevented;
    }

    public Task SetAutomaticDeviceEncryptionPreventedAsync(bool prevented)
    {
        const string path = "HKLM:\\SYSTEM\\CurrentControlSet\\Control\\BitLocker";
        var script = prevented
            ? $"New-Item -Path '{path}' -Force | Out-Null; New-ItemProperty -Path '{path}' -Name PreventDeviceEncryption -PropertyType DWord -Value 1 -Force | Out-Null"
            : $"if (Test-Path '{path}') {{ Remove-ItemProperty -Path '{path}' -Name PreventDeviceEncryption -ErrorAction SilentlyContinue }}";
        return RunElevatedPowerShellAsync(script);
    }

    public async Task<bool> GetUacEnabledAsync()
    {
        const string script = @"
$value = (Get-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System' -Name EnableLUA -ErrorAction SilentlyContinue).EnableLUA
if ($null -eq $value) { 'True' } else { $value -eq 1 }
";
        return bool.TryParse((await RunPowerShellAsync(script)).Trim(), out var enabled) && enabled;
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
$policy = (Get-ItemProperty -Path 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\System' -Name EnableSmartScreen -ErrorAction SilentlyContinue).EnableSmartScreen
if ($null -ne $policy) { $policy -eq 1; return }
$explorer = (Get-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer' -Name SmartScreenEnabled -ErrorAction SilentlyContinue).SmartScreenEnabled
$explorer -ne 'Off'
";
        return bool.TryParse((await RunPowerShellAsync(script)).Trim(), out var enabled) && enabled;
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
        if (key is null)
            return Task.FromResult(false);

        return Task.FromResult(
            string.Equals(key.GetValue(string.Empty) as string, string.Empty, StringComparison.Ordinal));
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
        return Task.FromResult(value is int number && number == 1);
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
        return Task.FromResult(value is int number && number == 1);
    }

    public Task SetLockScreenBlurDisabledAsync(bool disabled)
    {
        const string keyPath = @"HKLM:\SOFTWARE\Policies\Microsoft\Windows\System";
        const string valueName = "DisableAcrylicBackgroundOnLogon";
        var script = disabled
            ? $"New-Item -Path '{keyPath}' -Force | Out-Null; New-ItemProperty -Path '{keyPath}' -Name '{valueName}' -PropertyType DWord -Value 1 -Force | Out-Null"
            : $"if (Test-Path '{keyPath}') {{ Remove-ItemProperty -Path '{keyPath}' -Name '{valueName}' -ErrorAction SilentlyContinue }}";
        return RunElevatedPowerShellAsync(script);
    }

    public Task<bool> GetTransparencyEnabledAsync()
    {
        using var key = Registry.CurrentUser.OpenSubKey(
            @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", writable: false);
        var value = key?.GetValue("EnableTransparency", 1);
        return Task.FromResult(value is int number && number != 0);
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
        var apps = key?.GetValue("AppsUseLightTheme", 1);
        var system = key?.GetValue("SystemUsesLightTheme", 1);
        return Task.FromResult(apps is int appValue && appValue == 0 &&
                               system is int systemValue && systemValue == 0);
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
        return Task.FromResult(key?.GetValue("TaskbarSize") is int value && value == 1);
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
        return bool.TryParse((await RunElevatedPowerShellWithOutputAsync(script)).Trim(), out var disabled) && disabled;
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
        return bool.TryParse(actual.Trim(), out var result) && result;
    }

    public async Task<bool> GetBootAnimationDisabledAsync()
    {
        const string script = """
$output = & bcdedit.exe /enum {current} 2>&1
if ($LASTEXITCODE -ne 0) { throw ($output -join [Environment]::NewLine) }
$match = $output | Where-Object { $_ -match '^\s*quietboot\s+(Yes|On)\s*$' }
if ($match) { 'True' } else { 'False' }
""";
        return bool.TryParse((await RunElevatedPowerShellWithOutputAsync(script)).Trim(), out var disabled) && disabled;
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
        return bool.TryParse(actual.Trim(), out var result) && result;
    }

    public async Task<bool> GetVerboseStatusEnabledAsync()
    {
        const string script = @"
$value = (Get-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System' -Name VerboseStatus -ErrorAction SilentlyContinue).VerboseStatus
$value -eq 1
";
        return bool.TryParse((await RunPowerShellAsync(script)).Trim(), out var enabled) && enabled;
    }

    public Task SetVerboseStatusEnabledAsync(bool enabled)
    {
        const string path = @"HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
        var script = enabled
            ? $"New-Item -Path '{path}' -Force | Out-Null; New-ItemProperty -Path '{path}' -Name VerboseStatus -PropertyType DWord -Value 1 -Force | Out-Null"
            : $"if (Test-Path '{path}') {{ Remove-ItemProperty -Path '{path}' -Name VerboseStatus -ErrorAction SilentlyContinue }}";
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
        return Task.FromResult(value is int number && number == 1);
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
$value = (Get-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager' -Name AutoChkTimeOut -ErrorAction SilentlyContinue).AutoChkTimeOut
$value -eq 60
";
        return bool.TryParse((await RunPowerShellAsync(script)).Trim(), out var is60) && is60;
    }

    public Task SetChkdskTimeoutIs60Async(bool enabled)
    {
        const string path = "HKLM:\\SYSTEM\\CurrentControlSet\\Control\\Session Manager";
        var script = enabled
            ? $"New-Item -Path '{path}' -Force | Out-Null; New-ItemProperty -Path '{path}' -Name AutoChkTimeOut -PropertyType DWord -Value 60 -Force | Out-Null"
            : $"if (Test-Path '{path}') {{ Remove-ItemProperty -Path '{path}' -Name AutoChkTimeOut -ErrorAction SilentlyContinue }}";
        return RunElevatedPowerShellAsync(script);
    }

    public async Task<bool> GetStickyKeysEnabledAsync()
    {
        const string script = @"
$flags = (Get-ItemProperty -Path 'HKCU:\Control Panel\Accessibility\StickyKeys' -Name Flags -ErrorAction SilentlyContinue).Flags
if ($null -eq $flags) { 'False' } else { ([int]$flags -band 1) -eq 1 }
";
        return bool.TryParse((await RunPowerShellAsync(script)).Trim(), out var enabled) && enabled;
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
$value = (Get-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Control\Power' -Name HibernateEnabled -ErrorAction SilentlyContinue).HibernateEnabled
$value -eq 1
";
        return bool.TryParse((await RunPowerShellAsync(script)).Trim(), out var enabled) && enabled;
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
if (Test-Path -LiteralPath $tempPath) {
    Get-ChildItem -LiteralPath $tempPath -Force -ErrorAction SilentlyContinue |
        Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
}
";
        await RunPowerShellAsync(script);
    }

    public Task<long> GetUserTempSizeAsync() => Task.Run(() =>
    {
        var tempPath = Path.GetTempPath();
        if (!Directory.Exists(tempPath))
            return 0L;

        long totalBytes = 0;
        var pending = new Stack<string>();
        pending.Push(tempPath);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            try
            {
                foreach (var file in Directory.EnumerateFiles(directory))
                {
                    try { totalBytes += new FileInfo(file).Length; }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }

                foreach (var child in Directory.EnumerateDirectories(directory))
                    pending.Push(child);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        return totalBytes;
    });

    public Task InstallDirectPlayAsync() => RunElevatedPowerShellAsync("""
$feature = Get-WindowsOptionalFeature -Online -FeatureName DirectPlay -ErrorAction Stop
if ($feature.State -ne 'Enabled') {
    Enable-WindowsOptionalFeature -Online -FeatureName DirectPlay -All -NoRestart -ErrorAction Stop | Out-Null
}
$actual = Get-WindowsOptionalFeature -Online -FeatureName DirectPlay -ErrorAction Stop
if ($actual.State -notin @('Enabled', 'EnablePending')) { throw "DirectPlay не включён. Текущее состояние: $($actual.State)" }
""");

    public Task InstallNetFx3Async() => RunElevatedPowerShellAsync("""
$feature = Get-WindowsOptionalFeature -Online -FeatureName NetFx3 -ErrorAction Stop
if ($feature.State -ne 'Enabled') {
    Enable-WindowsOptionalFeature -Online -FeatureName NetFx3 -All -NoRestart -ErrorAction Stop | Out-Null
}
$actual = Get-WindowsOptionalFeature -Online -FeatureName NetFx3 -ErrorAction Stop
if ($actual.State -notin @('Enabled', 'EnablePending')) { throw ".NET Framework 3.5 не включён. Текущее состояние: $($actual.State)" }
""");

    public Task EnablePhotoViewerAsync() => RunElevatedPowerShellAsync("""
$base = 'HKLM:\SOFTWARE\Microsoft\Windows Photo Viewer\Capabilities\FileAssociations'
New-Item -Path $base -Force | Out-Null
foreach ($extension in @('.jpg','.jpeg','.png','.bmp','.dib','.tif','.tiff','.wdp')) {
    New-ItemProperty -Path $base -Name $extension -PropertyType String -Value 'PhotoViewer.FileAssoc.Tiff' -Force | Out-Null
}
$app = 'HKLM:\SOFTWARE\Classes\Applications\photoviewer.dll\shell\open\command'
New-Item -Path $app -Force | Out-Null
Set-Item -Path $app -Value '"%ProgramFiles%\Windows Photo Viewer\PhotoViewer.dll", ImageView_Fullscreen %1'
$actual = Get-ItemProperty -Path $base -Name '.jpg' -ErrorAction Stop
$command = (Get-Item -Path $app).GetValue('')
if ($actual.'.jpg' -ne 'PhotoViewer.FileAssoc.Tiff' -or [string]::IsNullOrWhiteSpace($command)) { throw 'Не удалось зарегистрировать Windows Photo Viewer.' }
""");

    public Task EnablePowerShellScriptsAsync() => RunPowerShellAsync("""
Set-ExecutionPolicy -ExecutionPolicy RemoteSigned -Scope CurrentUser -Force -ErrorAction Stop
$actual = Get-ExecutionPolicy -Scope CurrentUser
if ($actual -ne 'RemoteSigned') { throw "ExecutionPolicy не подтверждён. Текущее значение: $actual" }
""");

    public Task DisableXboxDvrAsync() => RunPowerShellAsync("""
$gameDvr = 'HKCU:\System\GameConfigStore'
$capture = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\GameDVR'
New-Item -Path $gameDvr -Force | Out-Null
New-Item -Path $capture -Force | Out-Null
New-ItemProperty -Path $gameDvr -Name GameDVR_Enabled -PropertyType DWord -Value 0 -Force | Out-Null
New-ItemProperty -Path $capture -Name AppCaptureEnabled -PropertyType DWord -Value 0 -Force | Out-Null
$a = (Get-ItemProperty -Path $gameDvr -Name GameDVR_Enabled -ErrorAction Stop).GameDVR_Enabled
$b = (Get-ItemProperty -Path $capture -Name AppCaptureEnabled -ErrorAction Stop).AppCaptureEnabled
if ($a -ne 0 -or $b -ne 0) { throw 'Windows не подтвердила отключение Game DVR.' }
""");

    public Task ForceDisableHyperVAsync() => RunElevatedPowerShellAsync("""
& bcdedit.exe /set hypervisorlaunchtype off
if ($LASTEXITCODE -ne 0) { throw 'Не удалось изменить hypervisorlaunchtype в BCD.' }
$feature = Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop
if ($feature.State -eq 'Enabled') {
    Disable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -NoRestart -ErrorAction Stop | Out-Null
}
$actual = Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All -ErrorAction Stop
if ($actual.State -notin @('Disabled', 'DisablePending')) { throw "Hyper-V не отключён. Текущее состояние: $($actual.State)" }
$bcd = & bcdedit.exe /enum '{current}'
if ($LASTEXITCODE -ne 0 -or -not ($bcd | Where-Object { $_ -match '^\s*hypervisorlaunchtype\s+Off\s*
        "dism.exe /Online /Cleanup-Image /StartComponentCleanup");

    public Task RemoveUwpAppAsync(string packageName)
    {
        if (!Regex.IsMatch(packageName, "^[A-Za-z0-9._-]+$"))
            throw new ArgumentException("Некорректное имя UWP-пакета.", nameof(packageName));

        var script =
            $"Get-AppxPackage -Name '{packageName}' | Remove-AppxPackage -ErrorAction Stop";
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

}
 })) {
    throw 'Windows не подтвердила hypervisorlaunchtype Off.'
}
""");

    public Task RestoreHyperVStartupAsync() => RunElevatedPowerShellAsync("""
& bcdedit.exe /deletevalue '{current}' hypervisorlaunchtype
if ($LASTEXITCODE -ne 0) {
    $details = & bcdedit.exe /enum '{current}' 2>&1
    if ($LASTEXITCODE -ne 0 -or ($details | Where-Object { $_ -match '^\s*hypervisorlaunchtype\s+' })) {
        throw 'Не удалось восстановить стандартный запуск гипервизора.'
    }
}
$actual = & bcdedit.exe /enum '{current}'
if ($LASTEXITCODE -ne 0 -or ($actual | Where-Object { $_ -match '^\s*hypervisorlaunchtype\s+Off\s*
        "dism.exe /Online /Cleanup-Image /StartComponentCleanup");

    public Task RemoveUwpAppAsync(string packageName)
    {
        if (!Regex.IsMatch(packageName, "^[A-Za-z0-9._-]+$"))
            throw new ArgumentException("Некорректное имя UWP-пакета.", nameof(packageName));

        var script =
            $"Get-AppxPackage -Name '{packageName}' | Remove-AppxPackage -ErrorAction Stop";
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

}
 })) {
    throw 'BCD всё ещё содержит запрет запуска гипервизора.'
}
""");

    private static readonly string PowerTimerBackupPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "power-timer-backup.json");

    public async Task<WindowsPerformanceSnapshot> ReadPerformanceSnapshotAsync()
    {
        const string script = @"
$active = (Get-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes' -Name ActivePowerScheme -ErrorAction Stop).ActivePowerScheme
$root = 'HKLM:\SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes\' + $active
function Read-Index($subgroup, $setting, $name) {
  $path = Join-Path (Join-Path $root $subgroup) $setting
  $value = (Get-ItemProperty -Path $path -Name $name -ErrorAction Stop).$name
  return [int]$value
}
$processorAc = Read-Index '54533251-82be-4824-96c1-47b60b740d00' 'bc5038f7-23e0-4960-96da-33abaf5935ec' 'ACSettingIndex'
$processorDc = Read-Index '54533251-82be-4824-96c1-47b60b740d00' 'bc5038f7-23e0-4960-96da-33abaf5935ec' 'DCSettingIndex'
$sleepAc = Read-Index '238c9fa8-0aad-41ed-83f4-97be242c8f20' '29f6c1db-86da-48c5-9fdb-f2b67b1f44da' 'ACSettingIndex'
$sleepDc = Read-Index '238c9fa8-0aad-41ed-83f4-97be242c8f20' '29f6c1db-86da-48c5-9fdb-f2b67b1f44da' 'DCSettingIndex'
$displayAc = Read-Index '7516b95f-f776-4464-8c53-06167f40cc99' '3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e' 'ACSettingIndex'
$displayDc = Read-Index '7516b95f-f776-4464-8c53-06167f40cc99' '3c0bc021-c8a8-4e07-a973-6b14cbcb2b7e' 'DCSettingIndex'
'{0}|{1}|{2}|{3}|{4}|{5}' -f $processorAc,$processorDc,$sleepAc,$sleepDc,$displayAc,$displayDc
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

    public Task SetProcessorLimitAsync(int percent)
    {
        if (percent is < 10 or > 100)
            throw new ArgumentOutOfRangeException(nameof(percent), "Процент должен быть от 10 до 100.");

        const string subgroup = "54533251-82be-4824-96c1-47b60b740d00";
        const string setting = "bc5038f7-23e0-4960-96da-33abaf5935ec";
        var value = percent.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return RunElevatedPowerShellAsync(
            $"powercfg.exe /setacvalueindex SCHEME_CURRENT {subgroup} {setting} {value}; " +
            $"if ($LASTEXITCODE -ne 0) {{ throw 'Не удалось задать ограничение процессора для сети.' }}; " +
            $"powercfg.exe /setdcvalueindex SCHEME_CURRENT {subgroup} {setting} {value}; " +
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
            current.SleepAcMinutes, current.SleepDcMinutes,
            current.DisplayAcMinutes, current.DisplayDcMinutes
        };
        var tempPath = PowerTimerBackupPath + ".tmp";
        await File.WriteAllTextAsync(tempPath, JsonSerializer.Serialize(backup));
        File.Move(tempPath, PowerTimerBackupPath, true);

        try
        {
            await SetPowerTimersAsync(0, 0, 0, 0);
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
                    current.SleepAcMinutes, current.SleepDcMinutes,
                    current.DisplayAcMinutes, current.DisplayDcMinutes);
                var restored = await ReadPerformanceSnapshotAsync();
                if (restored.SleepAcMinutes != current.SleepAcMinutes ||
                    restored.SleepDcMinutes != current.SleepDcMinutes ||
                    restored.DisplayAcMinutes != current.DisplayAcMinutes ||
                    restored.DisplayDcMinutes != current.DisplayDcMinutes)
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

        await SetPowerTimersAsync(backup[0], backup[1], backup[2], backup[3]);
        var actual = await ReadPerformanceSnapshotAsync();
        if (actual.SleepAcMinutes != backup[0] || actual.SleepDcMinutes != backup[1] ||
            actual.DisplayAcMinutes != backup[2] || actual.DisplayDcMinutes != backup[3])
            throw new InvalidOperationException("Windows не подтвердила восстановление всех сохранённых таймеров.");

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

    public Task CleanupWinSxsAsync() => RunElevatedPowerShellAsync(
        "dism.exe /Online /Cleanup-Image /StartComponentCleanup");

    public Task RemoveUwpAppAsync(string packageName)
    {
        if (!Regex.IsMatch(packageName, "^[A-Za-z0-9._-]+$"))
            throw new ArgumentException("Некорректное имя UWP-пакета.", nameof(packageName));

        var script =
            $"Get-AppxPackage -Name '{packageName}' | Remove-AppxPackage -ErrorAction Stop";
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

}
