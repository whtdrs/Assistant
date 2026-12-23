using System.Net;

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

        if (dnsAddress.Equals(IPAddress.Any) ||
            dnsAddress.Equals(IPAddress.IPv6Any) ||
            IPAddress.IsLoopback(dnsAddress) ||
            (dnsAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 &&
             (dnsAddress.IsIPv6SiteLocal || dnsAddress.ScopeId != 0)) ||
            (dnsAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
             (dnsAddress.GetAddressBytes()[0] == 0 ||
              (dnsAddress.GetAddressBytes()[0] == 169 && dnsAddress.GetAddressBytes()[1] == 254))))
            throw new ArgumentException("DNS resolver must be a non-loopback unicast IP address.", nameof(dnsAddress));

        var bypass = bypassAddresses
            .Distinct()
            .ToArray();

        if (bypass.Length is < 1 or > 16 ||
            bypass.Any(address =>
                address.Equals(IPAddress.Any) ||
                address.Equals(IPAddress.IPv6Any) ||
                IPAddress.IsLoopback(address) ||
                address.IsIPv6LinkLocal ||
                address.IsIPv6SiteLocal ||
                address.IsIPv6Multicast ||
                address.IsIPv4MappedToIPv6 ||
                (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && address.ScopeId != 0) ||
                (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork &&
                 (address.GetAddressBytes()[0] is 0 or >= 224 ||
                  (address.GetAddressBytes()[0] == 169 && address.GetAddressBytes()[1] == 254)))))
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
}
