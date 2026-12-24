using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Assistant.Services;

/// <summary>
/// Downloads a pinned official sing-box release. The archive is never trusted
/// until its SHA-256 matches the value pinned in this source file.
/// </summary>
public sealed class SingBoxCoreInstaller
{
    private const string Version = "1.14.10";
    private const int MaximumArchiveBytes = 50 * 1024 * 1024;

    private static readonly string RootPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "Vpn", "SingBox");

    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    })
    {
        Timeout = TimeSpan.FromMinutes(2)
    };

    private static readonly IReadOnlyDictionary<Architecture, (string Url, string Sha256, string Folder)> Packages =
        new Dictionary<Architecture, (string, string, string)>
        {
            [Architecture.X64] = (
                "https://github.com/SagerNet/sing-box/releases/download/v1.14.10/sing-box-1.14.10-windows-amd64.zip",
                "d7511909646e200c4e37ca518755d9c111d890eb41db7314e88c92c5f8005a77",
                "sing-box-1.14.10-windows-amd64"),
            [Architecture.Arm64] = (
                "https://github.com/SagerNet/sing-box/releases/download/v1.14.10/sing-box-1.14.10-windows-arm64.zip",
                "d222b986517aaf285e3ded7caa957dadf6f2a5b589ccad853b02fcf33025e2b4",
                "sing-box-1.14.10-windows-arm64")
        };

    public string GetArchivePath()
    {
        var package = GetPackage();
        return Path.Combine(RootPath, "Packages", Path.GetFileName(new Uri(package.Url).AbsolutePath));
    }

    public string GetExpectedSha256() => GetPackage().Sha256;

    public string GetExecutableFolderName() => GetPackage().Folder;

    public async Task EnsurePackageAvailableAsync(CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("sing-box TUN доступен в Assistant только на Windows.");

        var package = GetPackage();
        var archivePath = GetArchivePath();
        Directory.CreateDirectory(Path.GetDirectoryName(archivePath)!);

        if (File.Exists(archivePath))
        {
            var info = new FileInfo(archivePath);
            if (info.Length is > 0 and <= MaximumArchiveBytes)
            {
                var cached = await File.ReadAllBytesAsync(archivePath, cancellationToken);
                if (HasExpectedHash(cached, package.Sha256))
                {
                    CryptographicOperations.ZeroMemory(cached);
                    return;
                }

                CryptographicOperations.ZeroMemory(cached);
            }

            File.Delete(archivePath);
        }

        var bytes = await DownloadVerifiedArchiveAsync(package.Url, package.Sha256, cancellationToken);
        var temporaryPath = archivePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporaryPath, bytes, cancellationToken);
            File.Move(temporaryPath, archivePath, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private static (string Url, string Sha256, string Folder) GetPackage()
    {
        if (!Packages.TryGetValue(RuntimeInformation.ProcessArchitecture, out var package))
            throw new PlatformNotSupportedException("Для этой архитектуры Windows нет закреплённого пакета sing-box.");

        return package;
    }

    private static async Task<byte[]> DownloadVerifiedArchiveAsync(
        string url, string expectedHash, CancellationToken cancellationToken)
    {
        var current = new Uri(url);
        for (var redirect = 0; redirect <= 3; redirect++)
        {
            if (current.Scheme != Uri.UriSchemeHttps)
                throw new InvalidOperationException("Загрузка sing-box по незащищённому HTTP запрещена.");

            using var response = await Http.GetAsync(
                current, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

            if ((int)response.StatusCode is >= 300 and < 400)
            {
                if (redirect == 3 || response.Headers.Location is not { } location)
                    throw new InvalidOperationException("Слишком много перенаправлений при загрузке sing-box.");

                current = location.IsAbsoluteUri ? location : new Uri(current, location);
                continue;
            }

            response.EnsureSuccessStatusCode();
            if (response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps)
                throw new InvalidOperationException("Загрузка sing-box завершилась на небезопасном адресе.");

            if (response.Content.Headers.ContentLength is > MaximumArchiveBytes)
                throw new InvalidOperationException("Архив sing-box превышает допустимый размер.");

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var output = new MemoryStream();
            var buffer = new byte[32 * 1024];
            while (true)
            {
                var read = await stream.ReadAsync(buffer, cancellationToken);
                if (read == 0)
                    break;
                if (output.Length + read > MaximumArchiveBytes)
                    throw new InvalidOperationException("Архив sing-box превышает допустимый размер.");
                output.Write(buffer, 0, read);
            }

            var bytes = output.ToArray();
            if (!HasExpectedHash(bytes, expectedHash))
            {
                CryptographicOperations.ZeroMemory(bytes);
                throw new CryptographicException("Контрольная сумма sing-box не совпала. Установка отменена.");
            }

            return bytes;
        }

        throw new InvalidOperationException("Не удалось загрузить sing-box.");
    }

    private static bool HasExpectedHash(byte[] bytes, string expectedHash)
    {
        var actual = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(actual),
            Encoding.ASCII.GetBytes(expectedHash));
    }
}
