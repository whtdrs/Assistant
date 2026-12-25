using System.IO;
using System.Text.Json;

namespace Assistant.Services;

/// <summary>
/// Stores non-secret VPN preferences. Credentials and subscription links remain in the DPAPI-protected store.
/// </summary>
public sealed record VpnSettings(
    string DnsProfile = "cloudflare",
    bool AutoReconnect = false,
    bool AutoConnect = false,
    Guid? LastServerSubscriptionId = null,
    string? LastServerFingerprint = null,
    bool KillSwitchEnabled = false,
    bool AutoUpdateSubscriptions = true,
    int SubscriptionUpdateIntervalHours = 12,
    string EngineMode = "automatic",
    string CustomDnsAddresses = "",
    string TunnelBackend = "native");

public static class VpnSettingsStore
{
    private static readonly string SettingsPath = Path.Combine(
        AppDataPaths.VpnData("settings.json"));

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    private static readonly string LegacySettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "Vpn", "settings.json");

    public static VpnSettings Load()
    {
        AppDataPaths.MigrateLegacyFile(LegacySettingsPath, SettingsPath);
        return Load(SettingsPath);
    }

    internal static VpnSettings Load(string settingsPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(settingsPath);
        try
        {
            if (!File.Exists(settingsPath) || new FileInfo(settingsPath).Length > 16 * 1024)
                return new VpnSettings();

            var json = File.ReadAllText(settingsPath);
            var settings = JsonSerializer.Deserialize<VpnSettings>(json, Options) ?? new VpnSettings();
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                var propertyNames = document.RootElement.EnumerateObject()
                    .Select(property => property.Name)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (!propertyNames.Contains("autoUpdateSubscriptions"))
                    settings = settings with { AutoUpdateSubscriptions = true };
                if (!propertyNames.Contains("subscriptionUpdateIntervalHours"))
                    settings = settings with { SubscriptionUpdateIntervalHours = 12 };
                if (!propertyNames.Contains("engineMode"))
                    settings = settings with { EngineMode = "automatic" };
                if (!propertyNames.Contains("tunnelBackend"))
                    settings = settings with { TunnelBackend = "native" };
            }

            return IsValid(settings) ? settings : new VpnSettings();
        }
        catch
        {
            return new VpnSettings();
        }
    }

    public static void Save(VpnSettings settings) => Save(SettingsPath, settings);

    internal static void Save(string settingsPath, VpnSettings settings)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(settingsPath);
        ArgumentNullException.ThrowIfNull(settings);
        if (!IsValid(settings))
            throw new ArgumentException("Invalid VPN settings.", nameof(settings));

        var fullPath = Path.GetFullPath(settingsPath);
        var directory = Path.GetDirectoryName(fullPath)!;
        Directory.CreateDirectory(directory);
        // Separate temp names let multiple app instances update preferences without
        // truncating or deleting each other's in-progress writes.
        var temporaryPath = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(settings, Options));
            File.Move(temporaryPath, fullPath, true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private static bool IsValid(VpnSettings settings) =>
        IsSupportedDnsProfile(settings.DnsProfile) &&
        (settings.DnsProfile != "custom" || IsValidCustomDns(settings.CustomDnsAddresses)) &&
        IsSupportedEngineMode(settings.EngineMode) &&
        IsSupportedTunnelBackend(settings.TunnelBackend) &&
        settings.SubscriptionUpdateIntervalHours is 1 or 3 or 6 or 12 or 24 &&
        (settings.LastServerSubscriptionId is null) == (settings.LastServerFingerprint is null) &&
        (settings.LastServerFingerprint is not { } fingerprint ||
         (fingerprint.Length == 64 && fingerprint.All(Uri.IsHexDigit)));

    private static bool IsSupportedDnsProfile(string? profile) =>
        profile is "system" or "cloudflare" or "google" or "quad9" or "custom";

    private static bool IsValidCustomDns(string? addresses)
    {
        try
        {
            return VpnDnsResolver.ParseCustomDnsAddresses(addresses).Length > 0;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static bool IsSupportedEngineMode(string? mode) =>
        mode is "automatic" or "xray" or "sing-box";

    private static bool IsSupportedTunnelBackend(string? backend) =>
        backend is "native" or "tun2proxy";

}
