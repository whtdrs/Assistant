using System.Net;
using System.Net.Sockets;

namespace Assistant.Vpn.KillSwitch;

/// <summary>
/// A narrowly scoped remote endpoint exception for the VPN engine.
/// Hostnames must be resolved by a trusted caller before creating this value.
/// </summary>
public sealed record VpnBootstrapEndpoint
{
    private VpnBootstrapEndpoint(IPAddress address, VpnTransportProtocol protocol, ushort port)
    {
        Address = address;
        Protocol = protocol;
        Port = port;
    }

    public IPAddress Address { get; }
    public VpnTransportProtocol Protocol { get; }
    public ushort Port { get; }

    public static bool TryCreate(
        string? address,
        VpnTransportProtocol protocol,
        int port,
        out VpnBootstrapEndpoint? endpoint)
    {
        endpoint = null;

        if (port is < 1 or > ushort.MaxValue ||
            protocol is not (VpnTransportProtocol.Tcp or VpnTransportProtocol.Udp or VpnTransportProtocol.TcpAndUdp) ||
            string.IsNullOrWhiteSpace(address) ||
            !IPAddress.TryParse(address.Trim(), out var parsed))
            return false;

        if (parsed.AddressFamily == AddressFamily.InterNetworkV6 &&
            parsed.IsIPv4MappedToIPv6)
            parsed = parsed.MapToIPv4();

        if (parsed.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = parsed.GetAddressBytes();
            if (parsed.Equals(IPAddress.Any) ||
                IPAddress.IsLoopback(parsed) ||
                bytes[0] == 0 ||
                bytes[0] is >= 224 and <= 255 ||
                (bytes[0] == 169 && bytes[1] == 254))
                return false;
        }
        else if (parsed.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var bytes = parsed.GetAddressBytes();
            var isIpv4Compatible = bytes.Take(12).All(value => value == 0);

            if (parsed.Equals(IPAddress.IPv6Any) ||
                IPAddress.IsLoopback(parsed) ||
                parsed.IsIPv6Multicast ||
                parsed.IsIPv6LinkLocal ||
                (bytes[0] == 0xFE && (bytes[1] & 0xC0) == 0xC0) ||
                isIpv4Compatible ||
                parsed.ScopeId != 0)
                return false;
        }
        else
        {
            return false;
        }

        endpoint = new VpnBootstrapEndpoint(parsed, protocol, checked((ushort)port));
        return true;
    }
}

public enum VpnTransportProtocol
{
    Tcp = 6,
    Udp = 17,
    TcpAndUdp = 0
}
