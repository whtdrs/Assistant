using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Assistant.Services;

/// <summary>
/// Resolves DNS profiles consistently for both VPN engines. The Windows profile uses
/// globally routable resolvers discovered on active, gateway-connected interfaces;
/// local router resolvers are excluded because they may not be reachable through a remote exit.
/// </summary>
internal static class VpnDnsResolver
{
    internal static string[] ResolveDnsAddresses(
        string profile,
        IReadOnlyList<IPAddress>? systemDnsAddresses = null,
        string? customDnsAddresses = null) => profile switch
    {
        "system" => ResolveSystemDnsAddresses(systemDnsAddresses ?? GetWindowsSystemDnsAddresses()),
        "cloudflare" => new[] { "1.1.1.1", "1.0.0.1" },
        "google" => new[] { "8.8.8.8", "8.8.4.4" },
        "quad9" => new[] { "9.9.9.9", "149.112.112.112" },
        "custom" => ParseCustomDnsAddresses(customDnsAddresses),
        _ => throw new InvalidOperationException("Неизвестный DNS-профиль VPN.")
    };

    internal static string[] ParseCustomDnsAddresses(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException("Укажите хотя бы один IP-адрес DNS-сервера.");

        var tokens = value.Split(new[] { ',', ';', '\r', '\n', '\t', ' ' },
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length is < 1 or > 4)
            throw new InvalidOperationException("Можно указать от 1 до 4 DNS-адресов.");

        var addresses = new List<string>(tokens.Length);
        foreach (var token in tokens)
        {
            if (!IPAddress.TryParse(token, out var address) ||
                address.Equals(IPAddress.Any) ||
                address.Equals(IPAddress.IPv6Any) ||
                IPAddress.IsLoopback(address) ||
                address.IsIPv6Multicast ||
                (address.AddressFamily == AddressFamily.InterNetworkV6 &&
                 (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal)) ||
                (address.AddressFamily == AddressFamily.InterNetwork &&
                 (address.GetAddressBytes()[0] is 0 or 127 or >= 224 ||
                  (address.GetAddressBytes()[0] == 169 && address.GetAddressBytes()[1] == 254))) ||
                (address.AddressFamily != AddressFamily.InterNetwork &&
                 address.AddressFamily != AddressFamily.InterNetworkV6))
                throw new InvalidOperationException(
                    $"Некорректный или недопустимый DNS IP-адрес: {token}");

            var normalized = address.ToString();
            if (!addresses.Contains(normalized, StringComparer.OrdinalIgnoreCase))
                addresses.Add(normalized);
        }

        return addresses.ToArray();
    }

    internal static string[] ResolveSystemDnsAddresses(IEnumerable<IPAddress> addresses)
    {
        ArgumentNullException.ThrowIfNull(addresses);

        var resolved = addresses
            .Where(IsUsableSystemDnsAddress)
            .Select(address => new IPAddress(address.GetAddressBytes()))
            .Distinct()
            .Take(8)
            .Select(address => address.ToString())
            .ToArray();

        if (resolved.Length == 0)
            throw new InvalidOperationException(
                "Windows не сообщил подходящие публичные DNS-серверы. Выберите Cloudflare, Google или Quad9.");

        return resolved;
    }

    private static bool IsUsableSystemDnsAddress(IPAddress address)
    {
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var bytes = address.GetAddressBytes();
            var first = bytes[0];
            var second = bytes[1];

            return first is not (0 or 10 or 127) &&
                   !(first == 100 && second is >= 64 and <= 127) &&
                   !(first == 169 && second == 254) &&
                   !(first == 172 && second is >= 16 and <= 31) &&
                   !(first == 192 && second == 0) &&
                   !(first == 192 && second == 2) &&
                   !(first == 192 && second == 88 && bytes[2] == 99) &&
                   !(first == 192 && second == 168) &&
                   !(first == 198 && second is 18 or 19) &&
                   !(first == 198 && second == 51 && bytes[2] == 100) &&
                   !(first == 203 && second == 0 && bytes[2] == 113) &&
                   first < 224;
        }

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
            return false;

        var ipv6 = address.GetAddressBytes();
        var isGlobalUnicast = (ipv6[0] & 0xE0) == 0x20;
        var isIetfSpecialPurpose = ipv6[0] == 0x20 && ipv6[1] == 0x01 && ipv6[2] <= 0x01;
        var isDocumentation = ipv6[0] == 0x20 && ipv6[1] == 0x01 &&
                              ipv6[2] == 0x0D && ipv6[3] == 0xB8;
        var isSixToFour = ipv6[0] == 0x20 && ipv6[1] == 0x02;
        var isSixbone = ipv6[0] == 0x3F && ipv6[1] == 0xFE;
        var isDocumentationV2 = ipv6[0] == 0x3F && ipv6[1] == 0xFF &&
                                (ipv6[2] & 0xF0) == 0x00;

        // A 2000::/3 address is not necessarily a globally reachable unicast endpoint:
        // exclude IETF protocol assignments, documentation, deprecated transition ranges,
        // and the 3fff::/20 documentation allocation.
        return isGlobalUnicast && !isIetfSpecialPurpose && !isDocumentation &&
               !isSixToFour && !isSixbone && !isDocumentationV2;
    }

    private static IReadOnlyList<IPAddress> GetWindowsSystemDnsAddresses()
    {
        var addresses = new List<IPAddress>();
        try
        {
            foreach (var network in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (network.OperationalStatus != OperationalStatus.Up ||
                    network.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    network.Name.Contains("AssistantVPN", StringComparison.OrdinalIgnoreCase) ||
                    network.Description.Contains("Assistant VPN", StringComparison.OrdinalIgnoreCase))
                    continue;

                try
                {
                    var properties = network.GetIPProperties();
                    var hasGateway = properties.GatewayAddresses.Any(gateway =>
                        gateway.Address.AddressFamily switch
                        {
                            AddressFamily.InterNetwork => !gateway.Address.Equals(IPAddress.Any),
                            AddressFamily.InterNetworkV6 => !gateway.Address.Equals(IPAddress.IPv6Any),
                            _ => false
                        });

                    if (hasGateway)
                        addresses.AddRange(properties.DnsAddresses);
                }
                catch (NetworkInformationException)
                {
                    // Ignore a transiently unavailable adapter and inspect the others.
                }
            }
        }
        catch (NetworkInformationException exception)
        {
            throw new InvalidOperationException(
                "Не удалось получить системные DNS-настройки Windows.", exception);
        }

        return addresses;
    }
}
