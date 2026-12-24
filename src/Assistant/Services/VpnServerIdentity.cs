using System.Security.Cryptography;
using System.Text;

namespace Assistant.Services;

/// <summary>
/// Creates a stable reference to a server link without persisting the credential-bearing link
/// in the ordinary settings file.
/// </summary>
public static class VpnServerIdentity
{
    public static string CreateFingerprint(string address)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(address)));
    }

    public static VpnServer? FindServer(
        IEnumerable<VpnSubscription> subscriptions,
        Guid subscriptionId,
        string fingerprint)
    {
        ArgumentNullException.ThrowIfNull(subscriptions);
        if (subscriptionId == Guid.Empty || !IsValidFingerprint(fingerprint))
            return null;

        var subscriptionKey = subscriptionId.ToString("D");
        var subscription = subscriptions.FirstOrDefault(item => item.Id == subscriptionId);
        return subscription?.Servers?.FirstOrDefault(server =>
            string.Equals(server.SourceSubscriptionId, subscriptionKey,
                StringComparison.OrdinalIgnoreCase) &&
            string.Equals(CreateFingerprint(server.Address), fingerprint,
                StringComparison.Ordinal));
    }

    private static bool IsValidFingerprint(string? fingerprint) =>
        fingerprint is { Length: 64 } &&
        fingerprint.All(Uri.IsHexDigit);
}
