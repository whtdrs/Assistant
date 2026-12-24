using System.Text;
using Assistant.Services;
using Xunit;

namespace Assistant.Tests;

public sealed class VpnSubscriptionStorePersistenceTests
{
    [Fact]
    public void SaveEncryptsSecretsAndLoadRestoresSubscriptionForCurrentWindowsUser()
    {
        var path = CreateStorePath();
        try
        {
            const string secretLink =
                "vless://d4c3b2a1-1111-2222-3333-0123456789ab@example.com:443?security=tls&pbk=private-test-key";
            var expected = new VpnSubscription(
                Guid.NewGuid(),
                "Primary",
                secretLink,
                "VLESS",
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow,
                new[]
                {
                    new VpnServer("Example", secretLink, "VLESS", "subscription-id") { LatencyMs = 42, LatencyHistoryMs = new[] { 38, 42, -1 } }
                })
            {
                IsPinned = false,
                SortOrder = 7,
                IsExpanded = true,
                TrafficUploadBytes = 1200,
                TrafficDownloadBytes = 3400,
                TrafficTotalBytes = 10000,
                ExpiresAt = DateTimeOffset.FromUnixTimeSeconds(1_900_000_000),
                HideServerSettings = true,
                AllowInsecureConnection = true,
                RoutingEnabled = true,
                IgnoreImportedRouting = true,
                RoutingRuleProfileId = "ru-apps-direct",
                RoutingProcessNames = "telegram.exe;vk.exe",
                ImportedRoutingRules = new[]
                {
                    VpnRoutingRule.Create(
                        VpnRoutingMatchType.DomainSuffix,
                        "Ads.Example.",
                        VpnRoutingAction.Block)
                }
            };

            var store = new VpnSubscriptionStore(path);
            store.Save(new[] { expected });

            var encryptedBytes = File.ReadAllBytes(path);
            var onDiskText = Encoding.UTF8.GetString(encryptedBytes);

            Assert.DoesNotContain(secretLink, onDiskText, StringComparison.Ordinal);
            Assert.DoesNotContain("private-test-key", onDiskText, StringComparison.Ordinal);
            Assert.NotEqual((byte)'[', encryptedBytes[0]);

            var restored = Assert.Single(store.Load());
            Assert.Equal(expected.Id, restored.Id);
            Assert.Equal(expected.Name, restored.Name);
            Assert.Equal(expected.Address, restored.Address);
            Assert.Equal(expected.Format, restored.Format);
            Assert.Equal(expected.AddedAt, restored.AddedAt);
            Assert.Equal(expected.LastUpdatedAt, restored.LastUpdatedAt);
            Assert.Equal(expected.IsPinned, restored.IsPinned);
            Assert.Equal(expected.SortOrder, restored.SortOrder);
            Assert.Equal(expected.IsExpanded, restored.IsExpanded);
            Assert.Equal(expected.TrafficUploadBytes, restored.TrafficUploadBytes);
            Assert.Equal(expected.TrafficDownloadBytes, restored.TrafficDownloadBytes);
            Assert.Equal(expected.TrafficTotalBytes, restored.TrafficTotalBytes);
            Assert.Equal(expected.ExpiresAt, restored.ExpiresAt);
            Assert.Equal(expected.HideServerSettings, restored.HideServerSettings);
            Assert.Equal(expected.AllowInsecureConnection, restored.AllowInsecureConnection);
            Assert.Equal(expected.RoutingEnabled, restored.RoutingEnabled);
            Assert.Equal(expected.IgnoreImportedRouting, restored.IgnoreImportedRouting);
            Assert.Equal(expected.RoutingRuleProfileId, restored.RoutingRuleProfileId);
            Assert.Equal(expected.RoutingProcessNames, restored.RoutingProcessNames);
            var restoredRule = Assert.Single(restored.ImportedRoutingRules);
            Assert.Equal(VpnRoutingMatchType.DomainSuffix, restoredRule.MatchType);
            Assert.Equal("ads.example", restoredRule.Value);
            Assert.Equal(VpnRoutingAction.Block, restoredRule.Action);
            var restoredServer = Assert.Single(restored.Servers!);
            Assert.Equal("Example", restoredServer.Name);
            Assert.Equal(secretLink, restoredServer.Address);
            Assert.Equal("VLESS", restoredServer.Protocol);
            Assert.Equal(42, restoredServer.LatencyMs);
            Assert.Equal(new[] { 38, 42, -1 }, restoredServer.LatencyHistoryMs);
        }
        finally
        {
            DeleteStoreDirectory(path);
        }
    }

    [Fact]
    public void CorruptedEncryptedStoreIsRejectedWithoutOverwritingOriginalBytes()
    {
        var path = CreateStorePath();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var corruptBytes = new byte[] { 0x41, 0x53, 0x53, 0x54, 0x00, 0xFF, 0x12 };
            File.WriteAllBytes(path, corruptBytes);

            var exception = Assert.Throws<InvalidOperationException>(
                () => new VpnSubscriptionStore(path).Load());

            Assert.Contains("Не удалось расшифровать", exception.Message, StringComparison.Ordinal);
            Assert.Equal(corruptBytes, File.ReadAllBytes(path));
        }
        finally
        {
            DeleteStoreDirectory(path);
        }
    }

    [Fact]
    public void FailedOversizedSaveDoesNotReplaceExistingEncryptedStore()
    {
        var path = CreateStorePath();
        try
        {
            var store = new VpnSubscriptionStore(path);
            var original = new VpnSubscription(
                Guid.NewGuid(), "Existing", "vless://existing@example.com:443",
                "VLESS", DateTimeOffset.UtcNow);
            store.Save(new[] { original });
            var originalBytes = File.ReadAllBytes(path);

            var tooMany = Enumerable.Range(0, 129)
                .Select(index => new VpnSubscription(
                    Guid.NewGuid(), $"Subscription {index}", "vless://example.com:443",
                    "VLESS", DateTimeOffset.UtcNow))
                .ToArray();

            Assert.Throws<InvalidOperationException>(() => store.Save(tooMany));
            Assert.Equal(originalBytes, File.ReadAllBytes(path));
            Assert.Equal(original.Id, Assert.Single(store.Load()).Id);
        }
        finally
        {
            DeleteStoreDirectory(path);
        }
    }

    private static string CreateStorePath() =>
        Path.Combine(Path.GetTempPath(), "Assistant-VpnStoreTests",
            Guid.NewGuid().ToString("N"), "subscriptions.dat");

    private static void DeleteStoreDirectory(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (directory is not null && Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
    }
}
