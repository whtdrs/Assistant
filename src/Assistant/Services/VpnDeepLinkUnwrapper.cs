using System.Security.Cryptography;
using System.Text;

namespace Assistant.Services;

internal static class VpnDeepLinkUnwrapper
{
    internal static string Unwrap(string address)
    {
        var value = address.Trim();
        if (value.StartsWith("happ://add/", StringComparison.OrdinalIgnoreCase))
            return UnwrapPayload(value["happ://add/".Length..]);
        if (value.StartsWith("v2raytun://import/", StringComparison.OrdinalIgnoreCase))
            return UnwrapPayload(value["v2raytun://import/".Length..]);
        if (value.StartsWith("v2raytun://add/", StringComparison.OrdinalIgnoreCase))
            return UnwrapPayload(value["v2raytun://add/".Length..]);

        if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            var embedded = ExtractEmbeddedLink(value, "happ://")
                ?? ExtractEmbeddedLink(value, "v2raytun://");
            return embedded is null ? value : Unwrap(embedded);
        }
        return value;
    }

    private static string? ExtractEmbeddedLink(string raw, string scheme, int depth = 0)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed.StartsWith(scheme, StringComparison.OrdinalIgnoreCase) ||
            (!trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
             !trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
            return null;

        var name = scheme[..^3];
        var start = IndexOfScheme(trimmed, name);
        if (start < 0)
        {
            if (depth < 2 && trimmed.IndexOf(name + "%", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                var decodedWrapper = TryUrlDecode(trimmed);
                if (decodedWrapper is not null && !decodedWrapper.Equals(trimmed, StringComparison.Ordinal))
                    return ExtractEmbeddedLink(decodedWrapper, scheme, depth + 1);
            }
            return null;
        }

        var end = start;
        while (end < trimmed.Length && !IsLinkDelimiter(trimmed[end]))
            end++;
        var candidate = trimmed[start..end];
        var decoded = TryUrlDecode(candidate) ?? candidate;
        decoded = decoded.Trim();
        return decoded.StartsWith(scheme, StringComparison.OrdinalIgnoreCase) &&
               decoded.Length > scheme.Length
            ? decoded
            : null;
    }

    private static int IndexOfScheme(string text, string scheme)
    {
        var position = 0;
        while (position < text.Length)
        {
            var index = text.IndexOf(scheme, position, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
                return -1;

            var rest = index + scheme.Length;
            if (rest + 3 <= text.Length &&
                text.AsSpan(rest, 3).SequenceEqual("://"))
                return index;
            if (rest + 3 <= text.Length &&
                text[rest] == '%' && text[rest + 1] == '3' &&
                char.ToLowerInvariant(text[rest + 2]) == 'a')
                return index;

            position = index + 1;
        }
        return -1;
    }

    private static bool IsLinkDelimiter(char value) =>
        value < 0x20 || value > 0x7e || " &#\"'`<>\\|^{}[]".Contains(value);

    private static string? TryUrlDecode(string value)
    {
        try { return Uri.UnescapeDataString(value); }
        catch (UriFormatException) { return null; }
    }

    private static string UnwrapPayload(string payload)
    {
        var value = payload.Trim();
        if (value.Contains('%'))
        {
            try
            {
                var decoded = Uri.UnescapeDataString(value).Trim();
                if (decoded.Length > 0) value = decoded;
            }
            catch (UriFormatException) { }
        }
        if (LooksLikeSchemeLink(value)) return value;
        var base64 = TryDecodePrintableBase64(value);
        return base64 is not null && LooksLikeSchemeLink(base64) ? base64 : value;
    }

    private static string? TryDecodePrintableBase64(string value)
    {
        if (value.Length < 8 || value.Length > 3 * 1024 * 1024) return null;
        var normalized = value.Trim().Replace('-', '+').Replace('_', '/').TrimEnd('=');
        if (normalized.Length % 4 == 1) return null;
        normalized = normalized.PadRight(normalized.Length + ((4 - normalized.Length % 4) % 4), '=');
        try
        {
            var bytes = Convert.FromBase64String(normalized);
            try
            {
                if (bytes.Length == 0 || bytes.Any(b => !((b >= 0x20 && b <= 0x7e) || b is 0x09 or 0x0a or 0x0d)))
                    return null;
                return new UTF8Encoding(false, true).GetString(bytes).Trim();
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (FormatException) { return null; }
        catch (DecoderFallbackException) { return null; }
    }

    private static bool LooksLikeSchemeLink(string text)
    {
        var separator = text.IndexOf("://", StringComparison.Ordinal);
        if (separator <= 0 || separator + 3 >= text.Length || !char.IsAsciiLetter(text[0])) return false;
        for (var index = 1; index < separator; index++)
        {
            var value = text[index];
            if (!char.IsAsciiLetterOrDigit(value) && value is not '+' and not '.' and not '-') return false;
        }
        return true;
    }
}
