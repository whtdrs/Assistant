using System.Diagnostics;
using System.Net.Sockets;
using System.Net.NetworkInformation;
using System.Text.Json;

namespace Assistant.Services;

/// <summary>
/// Measures TCP connection setup time to a VPN endpoint. This is intentionally not ICMP ping:
/// many VPN endpoints drop echo requests even while their transport port is reachable.
/// </summary>
public static class VpnServerLatencyProbe
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);

    public static async Task<int?> MeasureAsync(
        VpnServer server,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        if (!TryGetEndpoint(server, out var host, out var port))
            return null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ProbeTimeout);

        if (server.Protocol.Equals("hysteria2", StringComparison.OrdinalIgnoreCase) ||
            server.Protocol.Equals("hy2", StringComparison.OrdinalIgnoreCase) ||
            server.Protocol.Equals("tuic", StringComparison.OrdinalIgnoreCase))
        {
            using var ping = new Ping();
            try
            {
                var reply = await ping.SendPingAsync(host, (int)ProbeTimeout.TotalMilliseconds)
                    .WaitAsync(timeout.Token);
                return reply.Status == IPStatus.Success
                    ? Math.Max(1, (int)reply.RoundtripTime)
                    : null;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return null;
            }
            catch (PingException)
            {
                return null;
            }
        }

        using var client = new TcpClient();
        var stopwatch = Stopwatch.StartNew();
        try
        {
            await client.ConnectAsync(host, port, timeout.Token);
            stopwatch.Stop();
            return Math.Max(1, (int)Math.Round(stopwatch.Elapsed.TotalMilliseconds));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (SocketException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static bool TryGetEndpoint(VpnServer server, out string host, out int port)
    {
        host = string.Empty;
        port = 0;
        var address = server.Address.Trim();
        if (string.IsNullOrWhiteSpace(address))
            return false;

        if (server.Protocol.Equals("vmess", StringComparison.OrdinalIgnoreCase) ||
            address.StartsWith("vmess://", StringComparison.OrdinalIgnoreCase))
        {
            var payload = address["vmess://".Length..].Split('#', 2)[0];
            try
            {
                var normalized = payload.Replace('-', '+').Replace('_', '/');
                normalized = normalized.PadRight(
                    normalized.Length + ((4 - normalized.Length % 4) % 4), '=');
                using var document = JsonDocument.Parse(Convert.FromBase64String(normalized));
                var root = document.RootElement;
                host = root.TryGetProperty("add", out var add) ? add.GetString() ?? string.Empty : string.Empty;
                var portText = root.TryGetProperty("port", out var portElement)
                    ? portElement.ToString()
                    : string.Empty;
                return IsValidEndpoint(host, portText, out port);
            }
            catch (Exception exception) when (exception is FormatException or JsonException or InvalidOperationException)
            {
                return false;
            }
        }

        if (server.Protocol.Equals("ss", StringComparison.OrdinalIgnoreCase) ||
            address.StartsWith("ss://", StringComparison.OrdinalIgnoreCase))
        {
            var raw = address["ss://".Length..].Split('#', 2)[0];
            if (Uri.TryCreate("ss://" + raw, UriKind.Absolute, out var modern) &&
                !string.IsNullOrWhiteSpace(modern.Host) && modern.Port > 0)
            {
                host = modern.DnsSafeHost;
                port = modern.Port;
                return true;
            }

            var encoded = raw.Split('@', 2).Length == 2 ? raw : raw.TrimEnd('/');
            try
            {
                var normalized = encoded.Replace('-', '+').Replace('_', '/');
                normalized = normalized.PadRight(
                    normalized.Length + ((4 - normalized.Length % 4) % 4), '=');
                var decoded = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(normalized));
                if (Uri.TryCreate("ss://" + decoded, UriKind.Absolute, out var legacy) &&
                    !string.IsNullOrWhiteSpace(legacy.Host) && legacy.Port > 0)
                {
                    host = legacy.DnsSafeHost;
                    port = legacy.Port;
                    return true;
                }
            }
            catch (FormatException)
            {
            }
            return false;
        }

        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            string.IsNullOrWhiteSpace(uri.DnsSafeHost) || uri.Port is < 1 or > 65535)
            return false;

        host = uri.DnsSafeHost;
        port = uri.Port;
        return true;
    }

    private static bool IsValidEndpoint(string value, string portText, out int port)
    {
        port = 0;
        var host = value.Trim();
        return host.Length is > 0 and <= 253 &&
               !host.Any(char.IsWhiteSpace) &&
               int.TryParse(portText, out port) &&
               port is >= 1 and <= 65535;
    }
}
