using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Assistant.Services;

/// <summary>
/// Downloads pinned tun2proxy and official Wintun archives. The elevated broker
/// independently verifies both archives before extracting executable files.
/// </summary>
public sealed class Tun2ProxyPackageInstaller
{
    private const int MaximumArchiveBytes = 32 * 1024 * 1024;
    private const string Tun2ProxyVersion = "0.8.10";
    private const string WintunVersion = "0.14.1";
    private const string Tun2ProxySha256 = "552e2057f1d7af6970fce0ffe83009ae691eae2bea80e6fca48bb45d07a6386e";
    private const string WintunSha256 = "07c256185d6ee3652e09fa55c0b673e2624b565e02c4b9091c79ca7d2f24ef51";

    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    }) { Timeout = TimeSpan.FromMinutes(2) };

    private static readonly string RootPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "Vpn", "Tun2Proxy", "Packages");

    public async Task<(string Tun2ProxyArchivePath, string WintunArchivePath)> EnsurePackagesAvailableAsync(
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("tun2proxy is supported only on Windows.");
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException(
                "The tun2proxy backend is currently packaged for Windows x64 only.");

        Directory.CreateDirectory(RootPath);
        var tunArchive = Path.Combine(RootPath, $"tun2proxy-{Tun2ProxyVersion}-windows-x64.zip");
        var wintunArchive = Path.Combine(RootPath, $"wintun-{WintunVersion}.zip");

        await EnsureArchiveAsync(
            "https://github.com/tun2proxy/tun2proxy/releases/download/v0.8.10/tun2proxy-x86_64-pc-windows-msvc.zip",
            Tun2ProxySha256, tunArchive, cancellationToken);
        await EnsureArchiveAsync(
            "https://www.wintun.net/builds/wintun-0.14.1.zip",
            WintunSha256, wintunArchive, cancellationToken);

        ValidateArchiveEntries(tunArchive, "tun2proxy-bin.exe");
        ValidateArchiveEntries(wintunArchive, "wintun/bin/amd64/wintun.dll");
        return (tunArchive, wintunArchive);
    }

    private static void ValidateArchiveEntries(string path, string expectedEntry)
    {
        using var archive = ZipFile.OpenRead(path);
        var matches = archive.Entries.Where(entry =>
            entry.FullName.Replace('\\', '/').Equals(expectedEntry, StringComparison.OrdinalIgnoreCase) ||
            entry.FullName.Replace('\\', '/').EndsWith("/" + expectedEntry, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (matches.Length != 1 || matches[0].Length is <= 0 or > MaximumArchiveBytes)
            throw new InvalidDataException($"Required package file '{expectedEntry}' is missing or ambiguous.");
    }

    private static async Task EnsureArchiveAsync(
        string url, string expectedHash, string path, CancellationToken cancellationToken)
    {
        if (File.Exists(path))
        {
            var info = new FileInfo(path);
            if (info.Length is > 0 and <= MaximumArchiveBytes)
            {
                var cached = await File.ReadAllBytesAsync(path, cancellationToken);
                var valid = HasExpectedHash(cached, expectedHash);
                CryptographicOperations.ZeroMemory(cached);
                if (valid)
                    return;
            }
            File.Delete(path);
        }

        var current = new Uri(url);
        byte[]? bytes = null;
        for (var redirect = 0; redirect <= 3; redirect++)
        {
            if (current.Scheme != Uri.UriSchemeHttps)
                throw new InvalidOperationException("Package download over HTTP is forbidden.");

            using var response = await Http.GetAsync(
                current, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if ((int)response.StatusCode is >= 300 and < 400)
            {
                if (redirect == 3 || response.Headers.Location is not { } location)
                    throw new InvalidOperationException("Too many package download redirects.");
                current = location.IsAbsoluteUri ? location : new Uri(current, location);
                continue;
            }

            response.EnsureSuccessStatusCode();
            if (response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps ||
                response.Content.Headers.ContentLength is > MaximumArchiveBytes)
                throw new InvalidOperationException("Package download destination or size is invalid.");

            await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var output = new MemoryStream();
            var buffer = new byte[32 * 1024];
            while (true)
            {
                var read = await input.ReadAsync(buffer, cancellationToken);
                if (read == 0) break;
                if (output.Length + read > MaximumArchiveBytes)
                    throw new InvalidOperationException("VPN package exceeds the allowed size.");
                output.Write(buffer, 0, read);
            }
            bytes = output.ToArray();
            break;
        }

        if (bytes is null)
            throw new InvalidOperationException("VPN package download did not complete.");

        try
        {
            if (!HasExpectedHash(bytes, expectedHash))
                throw new CryptographicException("VPN package SHA-256 verification failed.");

            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(temporary, bytes, cancellationToken);
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static bool HasExpectedHash(byte[] bytes, string expectedHash)
    {
        var actual = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(actual), Encoding.ASCII.GetBytes(expectedHash));
    }
}
