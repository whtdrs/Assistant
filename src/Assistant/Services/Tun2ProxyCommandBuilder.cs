using System.Net;
using System.Net.Sockets;

namespace Assistant.Services;

/// <summary>
/// Creates a strictly validated tun2proxy command line for the elevated VPN broker.
/// The proxy endpoint is always a loopback SOCKS listener owned by the selected VPN core.
/// </summary>
public static class Tun2ProxyCommandBuilder
{
    public const string TunnelInterfaceName = "AssistantVPN";

    public static IReadOnlyList<string> BuildArguments(
        int socksPort,
        IEnumerable<IPAddress> bypassAddresses,
        IPAddress dnsAddress,
        bool enableIpv6 = true)
    {
        if (socksPort is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(socksPort));

        ArgumentNullException.ThrowIfNull(bypassAddresses);
        ArgumentNullException.ThrowIfNull(dnsAddress);

        if (!IsUsableUnicastAddress(dnsAddress))
            throw new ArgumentException("DNS resolver must be a usable unicast IP address.", nameof(dnsAddress));

        var bypass = bypassAddresses.Distinct().ToArray();
        if (bypass.Length is < 1 or > 16 || bypass.Any(address => !IsUsableUnicastAddress(address)))
            throw new ArgumentException(
                "One to sixteen valid unicast VPN server endpoint addresses are required for route bypass.",
                nameof(bypassAddresses));

        var arguments = new List<string>
        {
            "--tun", TunnelInterfaceName,
            "--proxy", $"socks5://127.0.0.1:{socksPort}",
            "--dns", "over-tcp",
            "--dns-addr", dnsAddress.ToString(),
            "--exit-on-fatal-error",
            "--verbosity", "warn"
        };

        if (enableIpv6)
            arguments.Add("--ipv6-enabled");

        foreach (var address in bypass)
        {
            arguments.Add("--bypass");
            arguments.Add(address.ToString());
        }

        return arguments.AsReadOnly();
    }

    private static bool IsUsableUnicastAddress(IPAddress address)
    {
        if (IPAddress.IsLoopback(address) ||
            address.Equals(IPAddress.Any) ||
            address.Equals(IPAddress.IPv6Any) ||
            address.IsIPv4MappedToIPv6)
            return false;

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return !address.IsIPv6LinkLocal &&
                   !address.IsIPv6SiteLocal &&
                   !address.IsIPv6Multicast &&
                   address.ScopeId == 0;

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            return bytes[0] is not 0 and < 224 &&
                   !(bytes[0] == 169 && bytes[1] == 254);
        }

        return false;
    }
}
