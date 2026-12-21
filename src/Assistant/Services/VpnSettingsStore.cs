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
    string? LastServerFingerprint = null);

public static class VpnSettingsStore
{
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "Vpn", "settings.json");

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static VpnSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath))
                return new VpnSettings();

            var settings = JsonSerializer.Deserialize<VpnSettings>(
                File.ReadAllText(SettingsPath), Options) ?? new VpnSettings();

            return IsSupportedDnsProfile(settings.DnsProfile)
                ? settings
                : new VpnSettings();
        }
        catch
        {
            return new VpnSettings();
        }
    }

    public static void Save(VpnSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!IsSupportedDnsProfile(settings.DnsProfile))
            throw new ArgumentOutOfRangeException(nameof(settings), "Unsupported DNS profile.");

        if ((settings.LastServerSubscriptionId is null) !=
            (settings.LastServerFingerprint is null) ||
            (settings.LastServerFingerprint is { } fingerprint &&
             (fingerprint.Length != 64 || fingerprint.Any(character => !Uri.IsHexDigit(character)))))
            throw new ArgumentException("Invalid saved VPN server reference.", nameof(settings));

        var directory = Path.GetDirectoryName(SettingsPath)!;
        Directory.CreateDirectory(directory);
        var temporaryPath = SettingsPath + ".tmp";
        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(settings, Options));
            File.Move(temporaryPath, SettingsPath, true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private static bool IsSupportedDnsProfile(string? profile) =>
        profile is "system" or "cloudflare" or "google" or "quad9";
}
