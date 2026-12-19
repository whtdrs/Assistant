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

public sealed record MemoryIntegrityState(bool Configured, bool Running);

public sealed record WindowsSettingsSnapshot(
    bool HyperVEnabled,
    bool VbsEnabled,
    bool IndexingEnabled,
    int? Ipv4Ttl,
    int? Ipv6HopLimit);

public sealed record WindowsUpdateSnapshot(
    bool UpdateDisabled,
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
$hyperVFeature = Get-CimInstance -ClassName Win32_OptionalFeature -Filter ""Name='Microsoft-Hyper-V-All'"" -ErrorAction SilentlyContinue
$hyperV = ($null -ne $hyperVFeature -and $hyperVFeature.InstallState -eq 1)
$deviceGuard = Get-CimInstance -Namespace 'root\Microsoft\Windows\DeviceGuard' -ClassName Win32_DeviceGuard -ErrorAction SilentlyContinue
$vbs = ($null -ne $deviceGuard -and $deviceGuard.VirtualizationBasedSecurityStatus -gt 0)
$indexing = ((Get-Service -Name WSearch -ErrorAction SilentlyContinue).Status -eq 'Running')
$ttl = (Get-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters' -Name DefaultTTL -ErrorAction SilentlyContinue).DefaultTTL
$hop = (Get-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters' -Name DefaultHopLimit -ErrorAction SilentlyContinue).DefaultHopLimit
$ttlText = if ($null -eq $ttl) { '128' } else { [string]$ttl }
$hopText = if ($null -eq $hop) { '128' } else { [string]$hop }
'{0}|{1}|{2}|{3}|{4}' -f $hyperV,$vbs,$indexing,$ttlText,$hopText
";
        var output = await RunPowerShellAsync(script);
        var values = output.Trim().Split('|');
        if (values.Length != 5)
            throw new InvalidOperationException("Не удалось прочитать состояние компонентов Windows.");

        return new WindowsSettingsSnapshot(
            bool.TryParse(values[0], out var hyperV) && hyperV,
            bool.TryParse(values[1], out var vbs) && vbs,
            bool.TryParse(values[2], out var indexing) && indexing,
            int.TryParse(values[3], out var ttl) ? ttl : null,
            int.TryParse(values[4], out var hop) ? hop : null);
    }

    public async Task<WindowsUpdateSnapshot> ReadWindowsUpdateSnapshotAsync()
    {
        const string script = @"
$wu = Get-CimInstance Win32_Service -Filter ""Name='wuauserv'"" -ErrorAction Stop
$driver = (Get-ItemProperty -Path 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate' -Name ExcludeWUDriversInQualityUpdate -ErrorAction SilentlyContinue).ExcludeWUDriversInQualityUpdate
$reservedState = try { (Get-WindowsReservedStorageState -ErrorAction Stop).State -eq 'Disabled' } catch { $false }
$target = (Get-ItemProperty -Path 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate' -Name TargetReleaseVersionInfo -ErrorAction SilentlyContinue).TargetReleaseVersionInfo
'{0}|{1}|{2}|{3}' -f ($wu.StartMode -eq 'Disabled'),($driver -eq 1),$reservedState,[string]$target
";
        var output = await RunPowerShellAsync(script);
        var values = output.Trim().Split('|');
        if (values.Length != 4)
            throw new InvalidOperationException("Не удалось прочитать параметры Windows Update.");

        return new WindowsUpdateSnapshot(
            bool.TryParse(values[0], out var updateDisabled) && updateDisabled,
            bool.TryParse(values[1], out var driversDisabled) && driversDisabled,
            bool.TryParse(values[2], out var reservedDisabled) && reservedDisabled,
            0,
            string.IsNullOrWhiteSpace(values[3]) ? null : values[3].Trim());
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
$configured = $false
$running = $false
try {
  $deviceGuard = Get-CimInstance -Namespace 'root\Microsoft\Windows\DeviceGuard' -ClassName Win32_DeviceGuard -ErrorAction Stop
  $configured = @($deviceGuard.SecurityServicesConfigured) -contains 2
  $running = @($deviceGuard.SecurityServicesRunning) -contains 2
} catch {
  $path = 'HKLM:\SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity'
  $value = (Get-ItemProperty -Path $path -Name Enabled -ErrorAction SilentlyContinue).Enabled
  $configured = ($value -eq 1)
}
[pscustomobject]@{ Configured = $configured; Running = $running } | ConvertTo-Json -Compress
";
        var json = (await RunPowerShellAsync(script)).Trim();
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        return new MemoryIntegrityState(
            root.TryGetProperty("Configured", out var configured) && configured.GetBoolean(),
            root.TryGetProperty("Running", out var running) && running.GetBoolean());
    }

    public Task SetMemoryIntegrityEnabledAsync(bool enabled)
    {
        const string path = "HKLM:\\SYSTEM\\CurrentControlSet\\Control\\DeviceGuard\\Scenarios\\HypervisorEnforcedCodeIntegrity";
        var value = enabled ? 1 : 0;
        var script = $"New-Item -Path '{path}' -Force | Out-Null; Set-ItemProperty -Path '{path}' -Name Enabled -Type DWord -Value {value}";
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
            ? $"New-Item -Path '{path}' -Force | Out-Null; Set-ItemProperty -Path '{path}' -Name PreventDeviceEncryption -Type DWord -Value 1"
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
        const string path = "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System";
        return RunElevatedPowerShellAsync($"Set-ItemProperty -Path '{path}' -Name EnableLUA -Type DWord -Value {value}");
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
            ? $"New-Item -Path '{policyPath}' -Force | Out-Null; Set-ItemProperty -Path '{policyPath}' -Name EnableSmartScreen -Type DWord -Value 1; Set-ItemProperty -Path '{policyPath}' -Name ShellSmartScreenLevel -Value 'Warn'; Set-ItemProperty -Path '{explorerPath}' -Name SmartScreenEnabled -Value 'Warn'"
            : $"New-Item -Path '{policyPath}' -Force | Out-Null; Set-ItemProperty -Path '{policyPath}' -Name EnableSmartScreen -Type DWord -Value 0; Set-ItemProperty -Path '{policyPath}' -Name ShellSmartScreenLevel -Value 'Off'; Set-ItemProperty -Path '{explorerPath}' -Name SmartScreenEnabled -Value 'Off'";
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
            @"SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion", writable: false);
        var buildText = key?.GetValue("CurrentBuildNumber")?.ToString();
        var ubrValue = key?.GetValue("UBR");
        if (!int.TryParse(buildText, out var build) || ubrValue is not int ubr || build < 26100)
            return false;

        return Task.FromResult(build > 26200 || (build >= 26100 && ubr >= 9278));
    }

    public Task<bool> GetSmallTaskbarEnabledAsync()
    {
        using var key = Registry.CurrentUser.OpenSubKey(
            @"Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\Advanced", writable: false);
        return Task.FromResult(key?.GetValue("TaskbarSize") is int value && value == 1);
    }

    public async Task SetSmallTaskbarEnabledAsync(bool enabled)
    {
        if (!await IsSmallTaskbarSupportedAsync())
            throw new NotSupportedException("Текущая сборка Windows не поддерживает новую настройку размера панели задач.");

        using var key = Registry.CurrentUser.CreateSubKey(
            @"Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\Advanced", writable: true)
            ?? throw new InvalidOperationException("Не удалось открыть настройки панели задач.");
        key.SetValue("TaskbarSize", enabled ? 1 : 0, RegistryValueKind.DWord);
    }

    public async Task<bool> GetBootLogoDisabledAsync()
    {
        const string script = @"
$output = & bcdedit.exe /enum {globalsettings} 2>&1
if ($LASTEXITCODE -ne 0) { throw ($output -join [Environment]::NewLine) }
$text = $output -join [Environment]::NewLine
[regex]::IsMatch($text, '(?im)^\s*bootuxdisabled\s+(Yes|On)\s*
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
            ? $"New-Item -Path '{path}' -Force | Out-Null; Set-ItemProperty -Path '{path}' -Name AutoChkTimeOut -Type DWord -Value 60"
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
        var script = $"New-Item -Path 'HKCU:\\Control Panel\\Accessibility\\StickyKeys' -Force | Out-Null; Set-ItemProperty -Path 'HKCU:\\Control Panel\\Accessibility\\StickyKeys' -Name Flags -Value '{flags}'";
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
}
)
";
        return bool.TryParse((await RunPowerShellAsync(script)).Trim(), out var disabled) && disabled;
    }

    public Task SetBootLogoDisabledAsync(bool disabled)
    {
        const string setScript = "& bcdedit.exe /set {globalsettings} bootuxdisabled on; if ($LASTEXITCODE -ne 0) { throw 'BCDEdit не смог изменить bootuxdisabled.' }";
        const string restoreScript = "$output = & bcdedit.exe /enum {globalsettings} 2>&1; if ($LASTEXITCODE -ne 0) { throw ($output -join [Environment]::NewLine) }; if ([regex]::IsMatch(($output -join [Environment]::NewLine), '(?im)^\s*bootuxdisabled\s+')) { & bcdedit.exe /deletevalue {globalsettings} bootuxdisabled; if ($LASTEXITCODE -ne 0) { throw 'Не удалось восстановить параметр bootuxdisabled.' } }";
        return RunElevatedPowerShellAsync(disabled ? setScript : restoreScript);
    }

    public async Task<bool> GetBootAnimationDisabledAsync()
    {
        const string script = @"
$output = & bcdedit.exe /enum {current} 2>&1
if ($LASTEXITCODE -ne 0) { throw ($output -join [Environment]::NewLine) }
$text = $output -join [Environment]::NewLine
[regex]::IsMatch($text, '(?im)^\s*quietboot\s+(Yes|On)\s*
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
            ? $"New-Item -Path '{path}' -Force | Out-Null; Set-ItemProperty -Path '{path}' -Name AutoChkTimeOut -Type DWord -Value 60"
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
        var script = $"New-Item -Path 'HKCU:\\Control Panel\\Accessibility\\StickyKeys' -Force | Out-Null; Set-ItemProperty -Path 'HKCU:\\Control Panel\\Accessibility\\StickyKeys' -Name Flags -Value '{flags}'";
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
}
)
";
        return bool.TryParse((await RunPowerShellAsync(script)).Trim(), out var disabled) && disabled;
    }

    public Task SetBootAnimationDisabledAsync(bool disabled)
    {
        const string setScript = "& bcdedit.exe /set {current} quietboot on; if ($LASTEXITCODE -ne 0) { throw 'BCDEdit не смог изменить quietboot.' }";
        const string restoreScript = "$output = & bcdedit.exe /enum {current} 2>&1; if ($LASTEXITCODE -ne 0) { throw ($output -join [Environment]::NewLine) }; if ([regex]::IsMatch(($output -join [Environment]::NewLine), '(?im)^\s*quietboot\s+')) { & bcdedit.exe /deletevalue {current} quietboot; if ($LASTEXITCODE -ne 0) { throw 'Не удалось восстановить параметр quietboot.' } }";
        return RunElevatedPowerShellAsync(disabled ? setScript : restoreScript);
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
            ? $"New-Item -Path '{path}' -Force | Out-Null; Set-ItemProperty -Path '{path}' -Name AutoChkTimeOut -Type DWord -Value 60"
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
        var script = $"New-Item -Path 'HKCU:\\Control Panel\\Accessibility\\StickyKeys' -Force | Out-Null; Set-ItemProperty -Path 'HKCU:\\Control Panel\\Accessibility\\StickyKeys' -Name Flags -Value '{flags}'";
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
}
