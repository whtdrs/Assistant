using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Assistant.Services;

public sealed record XrayCorePackage(
    string ArchivePath,
    string Sha256,
    string Version,
    string Architecture);


public sealed class XrayCoreInstaller
{
    private const string Version = "26.11.9";
    private const int MaximumArchiveBytes = 50 * 1024 * 1024;
    private const int MaximumRedirects = 3;
    private static readonly string RootPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "Vpn", "Engine");

    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    })
    {
        Timeout = TimeSpan.FromMinutes(2)
    };

    private static readonly IReadOnlyDictionary<Architecture, (string Url, string Sha256)> Packages =
        new Dictionary<Architecture, (string Url, string Sha256)>
        {
            [Architecture.X64] = (
                "https://github.com/XTLS/Xray-core/releases/download/v26.11.9/Xray-windows-64.zip",
                "1262522266337b824f07beb8e1375786b437683b3890105469088f8e17e0a69d"),
            [Architecture.X86] = (
                "https://github.com/XTLS/Xray-core/releases/download/v26.11.9/Xray-windows-32.zip",
                "a5b6d456688612b678d2d528626d192972c96e645ae4e1e7fbb2566421f60bce"),
            [Architecture.Arm64] = (
                "https://github.com/XTLS/Xray-core/releases/download/v26.11.9/Xray-windows-arm64-v8a.zip",
                "9fdd48ff890e54ffdc37f92df9037c940fe4d4f914755b70cc644b97e9678a83")
        };

    public XrayCorePackage GetPackageDescriptor()
    {
        if (!Packages.TryGetValue(RuntimeInformation.ProcessArchitecture, out var package))
            throw new PlatformNotSupportedException("Эта архитектура Windows пока не поддерживается VPN-движком.");

        var archiveName = Path.GetFileName(new Uri(package.Url).AbsolutePath);
        var archivePath = Path.Combine(RootPath, "Packages", archiveName);
        return new XrayCorePackage(
            archivePath,
            package.Sha256,
            Version,
            RuntimeInformation.ProcessArchitecture.ToString());
    }

    public async Task EnsurePackageAvailableAsync(CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Xray TUN доступен в Assistant только на Windows.");

        if (!Packages.TryGetValue(RuntimeInformation.ProcessArchitecture, out var package))
            throw new PlatformNotSupportedException("Эта архитектура Windows пока не поддерживается VPN-движком.");

        var archivePath = GetPackageDescriptor().ArchivePath;
        var archiveBytes = await EnsureArchiveCachedAsync(
            package.Url, package.Sha256, archivePath, cancellationToken);

        CryptographicOperations.ZeroMemory(archiveBytes);
    }

    private static async Task<byte[]> EnsureArchiveCachedAsync(
        string url,
        string expectedHash,
        string archivePath,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(archivePath)!);

        if (File.Exists(archivePath))
        {
            var cachedInfo = new FileInfo(archivePath);
            if (cachedInfo.Length is > 0 and <= MaximumArchiveBytes)
            {
                var cached = await File.ReadAllBytesAsync(archivePath, cancellationToken);
                if (HasExpectedHash(cached, expectedHash))
                    return cached;

                CryptographicOperations.ZeroMemory(cached);
            }

            File.Delete(archivePath);
        }

        var downloaded = await DownloadVerifiedArchiveAsync(url, expectedHash, cancellationToken);
        var temporaryPath = archivePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporaryPath, downloaded, cancellationToken);
            File.Move(temporaryPath, archivePath, overwrite: true);
            return downloaded;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(downloaded);
            throw;
        }
        finally
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private static async Task<byte[]> DownloadVerifiedArchiveAsync(
        string url,
        string expectedHash,
        CancellationToken cancellationToken)
    {
        var current = new Uri(url);
        for (var redirect = 0; redirect <= MaximumRedirects; redirect++)
        {
            if (!current.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Загрузка Xray по незащищённому HTTP запрещена.");

            using var response = await Http.GetAsync(
                current, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

            if ((int)response.StatusCode is >= 300 and < 400)
            {
                if (redirect == MaximumRedirects || response.Headers.Location is not { } location)
                    throw new InvalidOperationException("Слишком много перенаправлений при загрузке Xray.");

                current = ResolveHttpsRedirect(current, location);
                continue;
            }

            response.EnsureSuccessStatusCode();
            if (response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps)
                throw new InvalidOperationException("Загрузка Xray завершилась на небезопасном адресе.");

            if (response.Content.Headers.ContentLength is > MaximumArchiveBytes)
                throw new InvalidOperationException("Архив Xray превышает допустимый размер.");

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var output = new MemoryStream();
            var buffer = new byte[32 * 1024];

            while (true)
            {
                var read = await stream.ReadAsync(buffer, cancellationToken);
                if (read == 0)
                    break;

                if (output.Length + read > MaximumArchiveBytes)
                    throw new InvalidOperationException("Архив Xray превышает допустимый размер.");

                output.Write(buffer, 0, read);
            }

            var bytes = output.ToArray();
            if (!HasExpectedHash(bytes, expectedHash))
            {
                CryptographicOperations.ZeroMemory(bytes);
                throw new CryptographicException("Контрольная сумма архива Xray не совпала. Установка отменена.");
            }

            return bytes;
        }

        throw new InvalidOperationException("Не удалось загрузить Xray.");
    }

    internal static Uri ResolveHttpsRedirect(Uri current, Uri location)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(location);

        if (!current.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Перенаправление с незащищённого адреса заблокировано.");

        var next = location.IsAbsoluteUri ? location : new Uri(current, location);
        if (!next.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Перенаправление на незащищённый адрес заблокировано.");

        return next;
    }

    private static bool HasExpectedHash(byte[] bytes, string expectedHash)
    {
        var actualHash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(actualHash),
            Encoding.ASCII.GetBytes(expectedHash));
    }
}
