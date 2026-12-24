using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Assistant.Services;

public sealed class VpnSubscriptionLoader
{
    private const int MaximumResponseBytes = 2 * 1024 * 1024;
    private const int MaximumContentBytes = 2 * 1024 * 1024;
    private const int MaximumInputBytes = 3 * 1024 * 1024;
    private const int MaximumServers = 64;
    private const int MaximumRedirects = 3;
    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    })
    {
        Timeout = TimeSpan.FromSeconds(20)
    };

    private readonly HttpClient _http;

    public VpnSubscriptionLoader(HttpClient? httpClient = null)
    {
        _http = httpClient ?? Http;
    }

    private static readonly HashSet<string> SupportedSchemes =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "vless", "vmess", "trojan", "ss", "hysteria2", "hy2", "tuic"
        };

    public static bool IsSupportedInputScheme(string scheme)
    {
        if (string.IsNullOrWhiteSpace(scheme))
            return false;

        return scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ||
               scheme.Equals("happ", StringComparison.OrdinalIgnoreCase) ||
               scheme.Equals("v2raytun", StringComparison.OrdinalIgnoreCase) ||
               SupportedSchemes.Contains(scheme);
    }

    public static void ValidateInputSize(string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (Encoding.UTF8.GetByteCount(content) > MaximumInputBytes)
            throw new InvalidOperationException("Ввод VPN-подписки превышает допустимый размер 3 МБ.");
    }

    public async Task<IReadOnlyList<VpnServer>> LoadAsync(
        VpnSubscription subscription,
        CancellationToken cancellationToken = default) =>
        (await LoadWithRoutingAsync(subscription, cancellationToken)).Servers;

    public async Task<VpnSubscriptionLoadResult> LoadWithRoutingAsync(
        VpnSubscription subscription,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        ValidateInputSize(subscription.Address);

        if (subscription.Address.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !subscription.AllowInsecureConnection)
            throw new InvalidOperationException(
                "HTTP-источник не защищён. Включите «Разрешить небезопасное подключение» только если доверяете этому источнику.");

        var address = VpnDeepLinkUnwrapper.Unwrap(subscription.Address);

        if (address.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !subscription.AllowInsecureConnection)
            throw new InvalidOperationException(
                "Расшифрованная подписка использует HTTP. Разрешите небезопасное подключение в параметрах подписки, если доверяете источнику.");

        string text;
        VpnSubscriptionMetadata? metadata = null;
        if (Uri.TryCreate(address, UriKind.Absolute, out var source) &&
            (source.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
             (subscription.AllowInsecureConnection &&
              source.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))))
        {
            var downloaded = await DownloadAsync(source, cancellationToken, subscription.AllowInsecureConnection);
            text = downloaded.Content;
            metadata = downloaded.Metadata;
        }
        else if (address.StartsWith("happ://crypt", StringComparison.OrdinalIgnoreCase))
        {
            var decrypted = HappLinkDecryptor.DecryptLink(address);
            if (Uri.TryCreate(decrypted, UriKind.Absolute, out var decryptedUri) &&
                decryptedUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                var downloaded = await DownloadAsync(decryptedUri, cancellationToken, subscription.AllowInsecureConnection);
                text = downloaded.Content;
                metadata = downloaded.Metadata;
            }
            else if (Uri.TryCreate(decrypted, UriKind.Absolute, out decryptedUri) &&
                     decryptedUri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            {
                if (!subscription.AllowInsecureConnection)
                    throw new InvalidOperationException("Расшифрованная VPN-подписка использует незащищённый HTTP.");
                var downloaded = await DownloadAsync(decryptedUri, cancellationToken, allowInsecureConnection: true);
                text = downloaded.Content;
                metadata = downloaded.Metadata;
            }
            else text = decrypted;
        }
        else if (address.StartsWith("v2raytun://crypt/", StringComparison.OrdinalIgnoreCase))
        {
            var decrypted = V2RayTunLinkDecryptor.DecryptLink(address);
            if (Uri.TryCreate(decrypted, UriKind.Absolute, out var decryptedUri) &&
                decryptedUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                var downloaded = await DownloadAsync(decryptedUri, cancellationToken, subscription.AllowInsecureConnection);
                text = downloaded.Content;
                metadata = downloaded.Metadata;
            }
            else if (Uri.TryCreate(decrypted, UriKind.Absolute, out decryptedUri) &&
                     decryptedUri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Расшифрованная VPN-подписка использует незащищённый HTTP.");
            else text = decrypted;
        }
        else if (address.StartsWith("happ://", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Эта ссылка Happ не поддерживается. Поддерживаются crypt, crypt2, crypt3, crypt4 и crypt5.");
        else if (address.StartsWith("v2raytun://", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Эта ссылка v2rayTun не поддерживается. Поддерживаются crypt, import и add.");
        else if (Uri.TryCreate(address, UriKind.Absolute, out source) && SupportedSchemes.Contains(source.Scheme))
            text = address;
        else
            text = address;

        return ParseContentWithRouting(text, subscription.Id.ToString("D")) with { Metadata = metadata };
    }

    private async Task<DownloadedSubscriptionContent> DownloadAsync(
        Uri source,
        CancellationToken cancellationToken,
        bool allowInsecureConnection)
    {
        var current = source;
        for (var redirect = 0; redirect <= MaximumRedirects; redirect++)
        {
            if (!current.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
                !(allowInsecureConnection &&
                  current.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException(
                    "Перенаправление на незащищённый адрес заблокировано. Разрешите HTTP в параметрах подписки только для доверенного источника.");

            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            request.Headers.UserAgent.ParseAdd("Assistant-VPN/1.0");
            using var response = await _http.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

            if ((int)response.StatusCode is >= 300 and < 400)
            {
                if (redirect == MaximumRedirects ||
                    response.Headers.Location is not { } location)
                    throw new InvalidOperationException("Слишком много перенаправлений при загрузке подписки.");

                current = location.IsAbsoluteUri ? location : new Uri(current, location);
                continue;
            }

            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > MaximumResponseBytes)
                throw new InvalidOperationException("Файл подписки превышает допустимый размер 2 МБ.");

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var output = new MemoryStream();
            var buffer = new byte[8192];
            try
            {
                while (true)
                {
                    var read = await stream.ReadAsync(buffer, cancellationToken);
                    if (read == 0) break;
                    if (output.Length + read > MaximumResponseBytes)
                        throw new InvalidOperationException("Файл подписки превышает допустимый размер 2 МБ.");
                    output.Write(buffer, 0, read);
                }

                var responseBytes = output.ToArray();
                try
                {
                    var responseText = new UTF8Encoding(false, true).GetString(responseBytes).Trim();
                    var encryptTag = response.Headers.TryGetValues("Encrypt-Tag", out var responseTagValues)
                        ? responseTagValues.FirstOrDefault()
                        : response.Content.Headers.TryGetValues("Encrypt-Tag", out var contentTagValues)
                            ? contentTagValues.FirstOrDefault()
                            : null;
                    var content = HappResponseDecryptor.TryDecrypt(current, responseText, encryptTag, out var decrypted)
                        ? decrypted.Trim()
                        : responseText;
                    return new DownloadedSubscriptionContent(content,
                        VpnSubscriptionMetadataParser.Parse(response.Headers, response.Content.Headers));
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(responseBytes);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(buffer);
                if (output.TryGetBuffer(out var segment))
                    CryptographicOperations.ZeroMemory(segment.AsSpan());
            }
        }

        throw new InvalidOperationException("Не удалось загрузить подписку.");
    }

    private static VpnSubscriptionLoadResult ParseContentWithRouting(string content, string sourceId)
    {
        var candidate = content.Trim().Trim('\uFEFF');
        if (candidate.Length == 0)
            throw new InvalidOperationException("Подписка пуста.");

        var inputBytes = Encoding.UTF8.GetByteCount(candidate);
        if (inputBytes > MaximumInputBytes)
            throw new InvalidOperationException("Ввод VPN-подписки превышает допустимый размер 3 МБ.");

        // Large inputs are accepted only as Base64 wrappers around a bounded payload.
        // Raw link lists and structured configs use the same 2 MB content limit.
        if (inputBytes > MaximumContentBytes)
        {
            var oversizedDecoded = TryDecodeBase64(candidate);
            if (oversizedDecoded is null)
                throw new InvalidOperationException("Содержимое VPN-подписки превышает допустимый размер 2 МБ.");
            return ParseDecodedContentWithRouting(oversizedDecoded, sourceId);
        }

        return ParseDecodedContentWithRouting(candidate, sourceId, allowBase64: true);
    }

    private static VpnSubscriptionLoadResult ParseDecodedContentWithRouting(
        string content,
        string sourceId,
        bool allowBase64 = false)
    {
        var candidate = content.Trim().Trim('\uFEFF');
        if (candidate.Length == 0)
            throw new InvalidOperationException("Подписка пуста.");

        if (Encoding.UTF8.GetByteCount(candidate) > MaximumContentBytes)
            throw new InvalidOperationException("Содержимое VPN-подписки превышает допустимый размер 2 МБ.");

        if (candidate.StartsWith("{", StringComparison.Ordinal))
        {
            var servers = SingBoxJsonImporter.Parse(candidate, sourceId, allowRouting: true);
            using var routingDocument = JsonDocument.Parse(candidate);
            var routingRules = routingDocument.RootElement.TryGetProperty("route", out _)
                ? SingBoxRoutingImporter.Parse(candidate)
                : Array.Empty<VpnRoutingRule>();
            return new VpnSubscriptionLoadResult(servers, routingRules);
        }
        if (LooksLikeClashYaml(candidate))
            return new VpnSubscriptionLoadResult(
                ClashYamlImporter.Parse(candidate, sourceId, allowRouting: true),
                ClashYamlImporter.ParseRoutingRules(candidate));

        var lines = candidate.Split(new[] { '\r', '\n' },
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var parsed = ParseLines(lines, sourceId);
        if (parsed.Count > 0)
            return new VpnSubscriptionLoadResult(parsed, Array.Empty<VpnRoutingRule>());

        if (allowBase64)
        {
            var decoded = TryDecodeBase64(candidate);
            if (decoded is not null)
                return ParseDecodedContentWithRouting(decoded, sourceId);
        }

        throw new InvalidOperationException(
            "В подписке не найдено поддерживаемых серверов или конфигураций (VLESS, VMess, Trojan, Shadowsocks, Hysteria2, TUIC, sing-box JSON, Clash YAML).");
    }

    private static bool LooksLikeClashYaml(string content) =>
        content.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Any(line => !char.IsWhiteSpace(line[0]) &&
                         line.StartsWith("proxies:", StringComparison.Ordinal));

    private static List<VpnServer> ParseLines(IEnumerable<string> lines, string sourceId)
    {
        var result = new List<VpnServer>();
        foreach (var line in lines)
        {
            var value = line.Trim();
            var separator = value.IndexOf("://", StringComparison.Ordinal);
            if (separator <= 0)
                continue;

            var scheme = value[..separator];
            if (!SupportedSchemes.Contains(scheme))
                continue;

            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
                throw new InvalidOperationException(
                    $"Подписка содержит некорректную ссылку протокола {scheme}.");

            var name = Uri.UnescapeDataString(uri.Fragment.TrimStart('#'));
            if (scheme.Equals("vmess", StringComparison.OrdinalIgnoreCase))
            {
                var vmess = ParseVmessName(value);
                if (!string.IsNullOrWhiteSpace(vmess))
                    name = vmess;
            }

            if (string.IsNullOrWhiteSpace(name))
                name = GetServerLabel(uri, scheme);

            if (result.Count >= MaximumServers)
                throw new InvalidOperationException("Подписка содержит более 64 серверов.");

            result.Add(new VpnServer(name, value, scheme.ToUpperInvariant(), sourceId));
        }

        return result;
    }

    private static string? ParseVmessName(string link)
    {
        try
        {
            var payload = link["vmess://".Length..];
            var jsonText = TryDecodeBase64(payload);
            if (jsonText is null) return null;
            using var document = JsonDocument.Parse(jsonText);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                   root.TryGetProperty("ps", out var ps) &&
                   ps.ValueKind == JsonValueKind.String
                ? ps.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string GetServerLabel(Uri uri, string scheme)
    {
        if (scheme.Equals("ss", StringComparison.OrdinalIgnoreCase))
            return "Shadowsocks сервер";
        if (scheme.Equals("vmess", StringComparison.OrdinalIgnoreCase))
            return "VMess сервер";
        if (!string.IsNullOrWhiteSpace(uri.Host))
            return $"{scheme.ToUpperInvariant()} · {uri.Host}";
        return $"{scheme.ToUpperInvariant()} сервер";
    }

    private static string? TryDecodeBase64(string value)
    {
        var normalized = value.Trim().Replace('-', '+').Replace('_', '/');
        normalized = normalized.TrimEnd('=');
        normalized = normalized.PadRight(
            normalized.Length + ((4 - normalized.Length % 4) % 4), '=');

        try
        {
            return new UTF8Encoding(false, true).GetString(
                Convert.FromBase64String(normalized));
        }
        catch (FormatException)
        {
            return null;
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }
    private sealed record DownloadedSubscriptionContent(string Content, VpnSubscriptionMetadata? Metadata);
}
