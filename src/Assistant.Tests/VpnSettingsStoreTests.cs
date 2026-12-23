using Assistant.Services;
using Xunit;

namespace Assistant.Tests;

public sealed class VpnSettingsStoreTests
{
    [Fact]
    public void SavesAndRestoresNonSecretPreferencesAndServerFingerprint()
    {
        var path = CreateSettingsPath();
        try
        {
            const string privateServerLink = "vless://private-credential@example.com:443";
            var settings = new VpnSettings(
                "quad9", AutoReconnect: true, AutoConnect: true,
                LastServerSubscriptionId: Guid.NewGuid(),
                LastServerFingerprint: VpnServerIdentity.CreateFingerprint(privateServerLink),
                KillSwitchEnabled: true);

            VpnSettingsStore.Save(path, settings);

            var serialized = File.ReadAllText(path);
            Assert.DoesNotContain(privateServerLink, serialized, StringComparison.Ordinal);
            Assert.DoesNotContain("private-credential", serialized, StringComparison.Ordinal);
            Assert.Contains(settings.LastServerFingerprint!, serialized, StringComparison.Ordinal);
            Assert.Equal(settings, VpnSettingsStore.Load(path));
        }
        finally
        {
            DeleteSettingsDirectory(path);
        }
    }

    [Fact]
    public void KillSwitchPreferenceDefaultsToDisabledForExistingSettings()
    {
        var path = CreateSettingsPath();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, """{"dnsProfile":"cloudflare","autoReconnect":true}""");

            var loaded = VpnSettingsStore.Load(path);
            Assert.False(loaded.KillSwitchEnabled);
            Assert.True(loaded.AutoUpdateSubscriptions);
            Assert.Equal(12, loaded.SubscriptionUpdateIntervalHours);
        }
        finally
        {
            DeleteSettingsDirectory(path);
        }
    }

    [Fact]
    public void ExistingSettingsWithoutTunnelBackendDefaultToNative()
    {
        var path = CreateSettingsPath();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, """{"dnsProfile":"cloudflare","engineMode":"automatic"}""");

            Assert.Equal("native", VpnSettingsStore.Load(path).TunnelBackend);
        }
        finally
        {
            DeleteSettingsDirectory(path);
        }
    }

    [Theory]
    [InlineData("native")]
    [InlineData("tun2proxy")]
    public void SavesSupportedTunnelBackends(string backend)
    {
        var path = CreateSettingsPath();
        try
        {
            var settings = new VpnSettings(TunnelBackend: backend);
            VpnSettingsStore.Save(path, settings);

            Assert.Equal(backend, VpnSettingsStore.Load(path).TunnelBackend);
        }
        finally
        {
            DeleteSettingsDirectory(path);
        }
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("")]
    public void RejectsUnsupportedTunnelBackends(string backend)
    {
        var path = CreateSettingsPath();
        try
        {
            Assert.Throws<ArgumentException>(() =>
                VpnSettingsStore.Save(path, new VpnSettings(TunnelBackend: backend)));
            Assert.False(File.Exists(path));
        }
        finally
        {
            DeleteSettingsDirectory(path);
        }
    }

    [Fact]
    public void ExistingSettingsWithoutEngineModeDefaultToAutomatic()
    {
        var path = CreateSettingsPath();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, """{"dnsProfile":"cloudflare","autoReconnect":true}""");

            Assert.Equal("automatic", VpnSettingsStore.Load(path).EngineMode);
        }
        finally
        {
            DeleteSettingsDirectory(path);
        }
    }

    [Theory]
    [InlineData("automatic")]
    [InlineData("xray")]
    [InlineData("sing-box")]
    public void SavesSupportedEngineModes(string mode)
    {
        var path = CreateSettingsPath();
        try
        {
            var settings = new VpnSettings(EngineMode: mode);
            VpnSettingsStore.Save(path, settings);

            Assert.Equal(mode, VpnSettingsStore.Load(path).EngineMode);
        }
        finally
        {
            DeleteSettingsDirectory(path);
        }
    }

    [Theory]
    [InlineData("happ")]
    [InlineData("unknown")]
    [InlineData("")]
    public void RejectsUnsupportedEngineModes(string mode)
    {
        var path = CreateSettingsPath();
        try
        {
            Assert.Throws<ArgumentException>(() =>
                VpnSettingsStore.Save(path, new VpnSettings(EngineMode: mode)));
            Assert.False(File.Exists(path));
        }
        finally
        {
            DeleteSettingsDirectory(path);
        }
    }

    [Fact]
    public void CustomDnsPreferenceIsPersistedAndValidated()
    {
        var path = CreateSettingsPath();
        try
        {
            var settings = new VpnSettings(
                DnsProfile: "custom",
                CustomDnsAddresses: "192.168.1.1, fd00::53");
            VpnSettingsStore.Save(path, settings);

            Assert.Equal(settings, VpnSettingsStore.Load(path));
            Assert.Throws<ArgumentException>(() =>
                VpnSettingsStore.Save(path, new VpnSettings(
                    DnsProfile: "custom",
                    CustomDnsAddresses: "127.0.0.1")));
        }
        finally
        {
            DeleteSettingsDirectory(path);
        }
    }

    [Fact]
    public void InvalidDnsProfileFallsBackToSafeDefaults()
    {
        var path = CreateSettingsPath();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, """{"dnsProfile":"unknown","autoReconnect":true}""");

            Assert.Equal(new VpnSettings(), VpnSettingsStore.Load(path));
        }
        finally
        {
            DeleteSettingsDirectory(path);
        }
    }

    [Theory]
    [InlineData("""{"dnsProfile":"cloudflare","lastServerSubscriptionId":"11111111-1111-1111-1111-111111111111"}""")]
    [InlineData("""{"dnsProfile":"cloudflare","lastServerFingerprint":"not-a-sha256"}""")]
    public void InvalidSavedServerReferenceFallsBackToSafeDefaults(string json)
    {
        var path = CreateSettingsPath();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, json);

            Assert.Equal(new VpnSettings(), VpnSettingsStore.Load(path));
        }
        finally
        {
            DeleteSettingsDirectory(path);
        }
    }

    [Fact]
    public void SaveRejectsMismatchedOrMalformedServerReference()
    {
        var path = CreateSettingsPath();
        try
        {
            var partial = new VpnSettings(
                "cloudflare", LastServerSubscriptionId: Guid.NewGuid());
            Assert.Throws<ArgumentException>(() => VpnSettingsStore.Save(path, partial));

            var malformed = new VpnSettings(
                "cloudflare", LastServerSubscriptionId: Guid.NewGuid(),
                LastServerFingerprint: "1234");
            Assert.Throws<ArgumentException>(() => VpnSettingsStore.Save(path, malformed));
            Assert.False(File.Exists(path));
        }
        finally
        {
            DeleteSettingsDirectory(path);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(6)]
    [InlineData(12)]
    [InlineData(24)]
    public void SavesSupportedSubscriptionUpdateIntervals(int hours)
    {
        var path = CreateSettingsPath();
        try
        {
            var settings = new VpnSettings(
                AutoUpdateSubscriptions: true,
                SubscriptionUpdateIntervalHours: hours);

            VpnSettingsStore.Save(path, settings);

            Assert.Equal(settings, VpnSettingsStore.Load(path));
        }
        finally
        {
            DeleteSettingsDirectory(path);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(48)]
    public void RejectsUnsupportedSubscriptionUpdateIntervals(int hours)
    {
        var path = CreateSettingsPath();
        try
        {
            var settings = new VpnSettings(SubscriptionUpdateIntervalHours: hours);
            Assert.Throws<ArgumentException>(() => VpnSettingsStore.Save(path, settings));
            Assert.False(File.Exists(path));
        }
        finally
        {
            DeleteSettingsDirectory(path);
        }
    }

    [Fact]
    public void CorruptSettingsAreIgnoredWithoutChangingTheFile()
    {
        var path = CreateSettingsPath();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            const string corrupt = "{not-json";
            File.WriteAllText(path, corrupt);

            Assert.Equal(new VpnSettings(), VpnSettingsStore.Load(path));
            Assert.Equal(corrupt, File.ReadAllText(path));
        }
        finally
        {
            DeleteSettingsDirectory(path);
        }
    }

    private static string CreateSettingsPath() =>
        Path.Combine(Path.GetTempPath(), "Assistant-VpnSettingsTests",
            Guid.NewGuid().ToString("N"), "settings.json");

    private static void DeleteSettingsDirectory(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (directory is not null && Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
    }

}
