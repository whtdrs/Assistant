using System.Security.Cryptography;
using System.Text;

namespace Assistant.Services;

/// <summary>
/// Creates a non-reversible stable reference to a server link. The actual link
/// contains credentials and remains only in the DPAPI-protected subscription store.
/// </summary>
public static class VpnServerIdentity
{
    public static string CreateFingerprint(string address)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(address)));
    }
}
