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
        return value;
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
