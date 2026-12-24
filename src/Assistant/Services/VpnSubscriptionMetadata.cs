using System.Globalization;
using System.Net.Http.Headers;

namespace Assistant.Services;

/// <summary>Usage and expiry information explicitly supplied by a subscription provider.</summary>
public sealed record VpnSubscriptionMetadata(
    long? UploadBytes,
    long? DownloadBytes,
    long? TotalBytes,
    DateTimeOffset? ExpiresAt)
{
    public long? UsedBytes => UploadBytes is { } upload && DownloadBytes is { } download
        ? (upload > long.MaxValue - download ? long.MaxValue : upload + download)
        : null;

    public double? UsagePercent => UsedBytes is { } used && TotalBytes is > 0
        ? Math.Clamp((double)used / TotalBytes.Value * 100d, 0d, 100d)
        : null;
}

internal static class VpnSubscriptionMetadataParser
{
    public static VpnSubscriptionMetadata? Parse(
        HttpResponseHeaders responseHeaders,
        HttpContentHeaders contentHeaders)
    {
        var value = GetHeader(responseHeaders, contentHeaders, "subscription-userinfo");
        if (string.IsNullOrWhiteSpace(value))
            return null;

        long? upload = null;
        long? download = null;
        long? total = null;
        DateTimeOffset? expiresAt = null;

        foreach (var part in value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var separator = part.IndexOf('=');
            if (separator <= 0 || separator == part.Length - 1)
                continue;

            var key = part[..separator].Trim();
            var raw = part[(separator + 1)..].Trim();
            if (!long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < 0)
                continue;

            switch (key.ToLowerInvariant())
            {
                case "upload":
                    upload = number;
                    break;
                case "download":
                    download = number;
                    break;
                case "total":
                    total = number;
                    break;
                case "expire":
                    if (number > 0)
                    {
                        try { expiresAt = DateTimeOffset.FromUnixTimeSeconds(number); }
                        catch (ArgumentOutOfRangeException) { }
                    }
                    break;
            }
        }

        return upload is null && download is null && total is null && expiresAt is null
            ? null
            : new VpnSubscriptionMetadata(upload, download, total, expiresAt);
    }

    private static string? GetHeader(
        HttpResponseHeaders responseHeaders,
        HttpContentHeaders contentHeaders,
        string name)
    {
        if (responseHeaders.TryGetValues(name, out var responseValues))
            return responseValues.FirstOrDefault();
        return contentHeaders.TryGetValues(name, out var contentValues)
            ? contentValues.FirstOrDefault()
            : null;
    }
}
