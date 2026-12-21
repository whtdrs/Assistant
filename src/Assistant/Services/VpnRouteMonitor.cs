using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Net.Sockets;

namespace Assistant.Services;

/// <summary>
/// Verifies Windows route selection for representative public IPv4 and IPv6 probe addresses.
/// It does not inspect every destination or prove end-to-end connectivity or kill-switch protection.
/// </summary>
internal static class VpnRouteMonitor
{
    private static readonly IPAddress Ipv4Probe = IPAddress.Parse("1.1.1.1");
    private static readonly IPAddress Ipv6Probe = IPAddress.Parse("2606:4700:4700::1111");

    public static bool IsTrafficRoutedThrough(NetworkInterface tunnel)
    {
        ArgumentNullException.ThrowIfNull(tunnel);

        try
        {
            if (tunnel.OperationalStatus != OperationalStatus.Up)
                return false;

            var properties = tunnel.GetIPProperties();
            var ipv4 = properties.GetIPv4Properties();
            var ipv6 = properties.GetIPv6Properties();

            if (ipv4 is null || ipv6 is null)
                return false;

            return UsesInterface(Ipv4Probe, ipv4.Index) &&
                   UsesInterface(Ipv6Probe, ipv6.Index);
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
