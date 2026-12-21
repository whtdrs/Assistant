using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Assistant.Services;

/// <summary>
/// Performs real TCP reachability checks through the VPN adapter by explicitly selecting
/// that adapter as the socket's outgoing interface. This is stronger than checking routes alone.
/// </summary>
internal static class VpnConnectivityProbe
{
    private static readonly IPAddress[] Ipv4Targets =
    {
        IPAddress.Parse("1.1.1.1"),
        IPAddress.Parse("8.8.8.8")
    };

    private static readonly IPAddress[] Ipv6Targets =
    {
        IPAddress.Parse("2606:4700:4700::1111"),
        IPAddress.Parse("2001:4860:4860::8888")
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

            var properties = tunnel.GetIPProperties();
            var ipv4 = properties.GetIPv4Properties();
            if (ipv4 is null ||
                !await HasReachableTargetAsync(
                    AddressFamily.InterNetwork, ipv4.Index, Ipv4Targets, cancellationToken))
            {
                return false;
            }

            if (!VpnRouteMonitor.IsIpv6AvailableOnActiveInterfaces())
                return true;

            var ipv6 = properties.GetIPv6Properties();
            return ipv6 is not null &&
                   await HasReachableTargetAsync(
                       AddressFamily.InterNetworkV6, ipv6.Index, Ipv6Targets, cancellationToken);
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
        AddressFamily addressFamily,
        int interfaceIndex,
        IReadOnlyList<IPAddress> targets,
        CancellationToken cancellationToken)
    {
        foreach (var target in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var socket = new Socket(addressFamily, SocketType.Stream, ProtocolType.Tcp);
            var optionValue = GetOutgoingInterfaceOptionValue(addressFamily, interfaceIndex);
            var optionLevel = addressFamily == AddressFamily.InterNetwork
                ? SocketOptionLevel.IP
                : SocketOptionLevel.IPv6;

            // Winsock defines IP_UNICAST_IF and IPV6_UNICAST_IF as option number 31.
            // .NET does not expose a named SocketOptionName member for this Windows option.
            socket.SetSocketOption(optionLevel, (SocketOptionName)31, optionValue);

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
