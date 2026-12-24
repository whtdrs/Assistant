using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Assistant.Services;

/// <summary>
/// Verifies Windows route selection for representative public IPv4 and IPv6 probe addresses.
/// IPv6 is checked when an active non-loopback interface has a usable globally reachable IPv6 address.
/// This does not inspect every destination or prove end-to-end connectivity or kill-switch protection.
/// </summary>
internal static class VpnRouteMonitor
{
    private static readonly IPAddress Ipv4Probe = IPAddress.Parse("1.1.1.1");
    private static readonly IPAddress Ipv6Probe = IPAddress.Parse("2606:4700:4700::1111");
    private static readonly IReadOnlyList<IPAddress> Ipv4TunnelAddresses =
        Array.AsReadOnly(new[] { IPAddress.Parse("172.19.0.1") });
    private static readonly IReadOnlyList<IPAddress> DualStackTunnelAddresses =
        Array.AsReadOnly(new[]
        {
            IPAddress.Parse("172.19.0.1"),
            IPAddress.Parse("fdfe:dcba:9876::1")
        });

    public static bool IsTrafficRoutedThrough(NetworkInterface tunnel)
    {
        ArgumentNullException.ThrowIfNull(tunnel);

        try
        {
            if (tunnel.OperationalStatus != OperationalStatus.Up ||
                !tunnel.Supports(NetworkInterfaceComponent.IPv4))
            {
                return false;
            }

            var properties = tunnel.GetIPProperties();
            var ipv4 = properties.GetIPv4Properties();
            if (ipv4 is null || !UsesInterface(Ipv4Probe, ipv4.Index))
                return false;

            // Do not mistake a host with IPv6 disabled on every active adapter for a route leak.
            // If IPv6 is available anywhere, the VPN adapter must support it and win the route.
            if (!IsIpv6AvailableOnActiveInterfaces())
                return true;

            if (!tunnel.Supports(NetworkInterfaceComponent.IPv6))
                return false;

            var ipv6 = properties.GetIPv6Properties();
            return ipv6 is not null && UsesInterface(Ipv6Probe, ipv6.Index);
        }
        catch (NetworkInformationException)
        {
            return false;
        }
        catch (PlatformNotSupportedException)
        {
            return false;
        }
        catch (DllNotFoundException)
        {
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    internal static bool IsIpv6AvailableOnActiveInterfaces()
    {
        return NetworkInterface.GetAllNetworkInterfaces().Any(network =>
            network.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
            network.OperationalStatus == OperationalStatus.Up &&
            network.Supports(NetworkInterfaceComponent.IPv6) &&
            network.GetIPProperties().UnicastAddresses.Any(address =>
                IsUsableGlobalUnicastIpv6(
                    address.Address, address.DuplicateAddressDetectionState)));
    }

    internal static bool IsIpv6RequiredForTunnel()
    {
        try
        {
            return IsIpv6AvailableOnActiveInterfaces();
        }
        catch
        {
            // If IPv6 availability cannot be determined, require its verification.
            return true;
        }
    }

    internal static IReadOnlyList<IPAddress> GetRequiredTunnelAddresses(bool requireIpv6) =>
        requireIpv6 ? DualStackTunnelAddresses : Ipv4TunnelAddresses;


    internal static bool IsUsableGlobalUnicastIpv6(
        IPAddress address,
        DuplicateAddressDetectionState duplicateAddressDetectionState)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (duplicateAddressDetectionState is not
            (DuplicateAddressDetectionState.Preferred or DuplicateAddressDetectionState.Deprecated))
        {
            return false;
        }

        return IsGlobalUnicastIpv6(address);
    }

    internal static bool IsGlobalUnicastIpv6(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.AddressFamily != AddressFamily.InterNetworkV6 ||
            address.IsIPv6LinkLocal ||
            address.IsIPv6Multicast ||
            IPAddress.IsLoopback(address))
        {
            return false;
        }

        var bytes = address.GetAddressBytes();
        var isGlobalUnicast = (bytes[0] & 0xE0) == 0x20;
        var isIetfSpecialPurpose = bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] <= 0x01;
        var isDocumentation = bytes[0] == 0x20 && bytes[1] == 0x01 &&
                              bytes[2] == 0x0D && bytes[3] == 0xB8;
        var isSixToFour = bytes[0] == 0x20 && bytes[1] == 0x02;
        var isSixbone = bytes[0] == 0x3F && bytes[1] == 0xFE;
        var isDocumentationV2 = bytes[0] == 0x3F && bytes[1] == 0xFF &&
                                (bytes[2] & 0xF0) == 0x00;

        // A 2000::/3 address is not necessarily globally reachable:
        // exclude protocol assignments, documentation and deprecated transition ranges.
        return isGlobalUnicast && !isIetfSpecialPurpose && !isDocumentation &&
               !isSixToFour && !isSixbone && !isDocumentationV2;
    }

    private static bool UsesInterface(IPAddress destination, int expectedInterfaceIndex)
    {
        var result = TryGetBestInterfaceIndex(destination, out var selectedInterfaceIndex);
        return result == 0 && selectedInterfaceIndex == (uint)expectedInterfaceIndex;
    }

    internal static uint TryGetBestInterfaceIndex(IPAddress destination, out uint interfaceIndex)
    {
        ArgumentNullException.ThrowIfNull(destination);
        var address = CreateSockaddr(destination);
        var addressPointer = Marshal.AllocHGlobal(address.Length);
        try
        {
            Marshal.Copy(address, 0, addressPointer, address.Length);
            return GetBestInterfaceEx(addressPointer, out interfaceIndex);
        }
        finally
        {
            Marshal.FreeHGlobal(addressPointer);
        }
    }

    internal static byte[] CreateSockaddr(IPAddress address)
    {
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = new byte[16];
            BitConverter.GetBytes((ushort)2).CopyTo(bytes, 0); // AF_INET
            address.GetAddressBytes().CopyTo(bytes, 4);
            return bytes;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var bytes = new byte[28];
            BitConverter.GetBytes((ushort)23).CopyTo(bytes, 0); // AF_INET6
            address.GetAddressBytes().CopyTo(bytes, 8);
            return bytes;
        }

        throw new ArgumentException("Only IPv4 and IPv6 destinations are supported.", nameof(address));
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetBestInterfaceEx(IntPtr pDestAddr, out uint pdwBestIfIndex);
}
