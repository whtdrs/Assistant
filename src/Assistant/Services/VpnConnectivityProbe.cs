using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Assistant.Services;

/// <summary>
/// Performs a real IPv4 TCP reachability check through the VPN adapter by explicitly selecting
/// that adapter as the socket's outgoing interface. IPv6 route selection is checked separately
/// by VpnRouteMonitor; requiring IPv6 egress here would reject valid IPv4-only VPN servers.
/// </summary>
internal static class VpnConnectivityProbe
{
    private static readonly IPAddress[] Ipv4Targets =
    {
        IPAddress.Parse("1.1.1.1"),
        IPAddress.Parse("8.8.8.8")
    };

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(2);

    internal static async Task<bool> IsTunnelReachableAsync(
        NetworkInterface tunnel,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tunnel);
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            if (tunnel.OperationalStatus != OperationalStatus.Up)
                return false;

            var ipv4 = tunnel.GetIPProperties().GetIPv4Properties();
            return ipv4 is not null &&
                   await HasReachableTargetAsync(
                       ipv4.Index, Ipv4Targets, cancellationToken);
        }
        catch (NetworkInformationException)
        {
            return false;
        }
        catch (SocketException)
        {
            return false;
        }
        catch (PlatformNotSupportedException)
        {
            return false;
        }
    }

    private static async Task<bool> HasReachableTargetAsync(
        int interfaceIndex,
        IReadOnlyList<IPAddress> targets,
        CancellationToken cancellationToken)
    {
        foreach (var target in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            var optionValue = GetOutgoingInterfaceOptionValue(
                AddressFamily.InterNetwork, interfaceIndex);

            // Winsock defines IP_UNICAST_IF as option number 31.
            // .NET does not expose a named SocketOptionName member for this Windows option.
            socket.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)31, optionValue);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ConnectTimeout);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(target, 443), timeout.Token);
                if (socket.Connected)
                    return true;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // Try the next independent endpoint.
            }
            catch (SocketException)
            {
                // A failed endpoint must not prevent trying the alternate probe address.
            }
        }

        return false;
    }

    internal static int GetOutgoingInterfaceOptionValue(
        AddressFamily addressFamily,
        int interfaceIndex)
    {
        if (interfaceIndex <= 0)
            throw new ArgumentOutOfRangeException(nameof(interfaceIndex));

        return addressFamily switch
        {
            // Windows IP_UNICAST_IF expects the interface index in network byte order.
            AddressFamily.InterNetwork => IPAddress.HostToNetworkOrder(interfaceIndex),
            // Windows IPV6_UNICAST_IF expects the interface index in host byte order.
            AddressFamily.InterNetworkV6 => interfaceIndex,
            _ => throw new ArgumentOutOfRangeException(nameof(addressFamily))
        };
    }
}
