using System.IO;
using System.IO.Compression;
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
    private static readonly string RootPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Assistant", "Vpn", "Engine");

    private static readonly HttpClient Http = new()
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

    public async Task<string> EnsureInstalledAsync(CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Xray TUN доступен в Assistant только на Windows.");

        if (!Packages.TryGetValue(RuntimeInformation.ProcessArchitecture, out var package))
            throw new PlatformNotSupportedException("Эта архитектура Windows пока не поддерживается VPN-движком.");

        var installPath = Path.Combine(RootPath, Version, RuntimeInformation.ProcessArchitecture.ToString());
        var archivePath = GetPackageDescriptor().ArchivePath;
        var archiveBytes = await EnsureArchiveCachedAsync(
            package.Url, package.Sha256, archivePath, cancellationToken);

        if (IsValidInstall(installPath, package.Sha256))
        {
            CryptographicOperations.ZeroMemory(archiveBytes);
            return Path.Combine(installPath, "xray.exe");
        }

        Directory.CreateDirectory(RootPath);
        var stagingPath = Path.Combine(RootPath, ".install-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stagingPath);

        try
        {
            ExtractRequiredFiles(archiveBytes, stagingPath);

            var executable = Path.Combine(stagingPath, "xray.exe");
            var wintun = Path.Combine(stagingPath, "wintun.dll");
            if (!File.Exists(executable) || !File.Exists(wintun))
                throw new InvalidOperationException(
                    "В проверенном архиве Xray отсутствует xray.exe или wintun.dll. Установка отменена.");

            await File.WriteAllTextAsync(
                Path.Combine(stagingPath, ".assistant-xray-install"),
                $"{Version}\n{package.Sha256}\n",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                cancellationToken);

            var parent = Path.GetDirectoryName(installPath)!;
            Directory.CreateDirectory(parent);
            var backupPath = installPath + ".old-" + Guid.NewGuid().ToString("N");

            if (Directory.Exists(installPath))
                Directory.Move(installPath, backupPath);

            try
            {
                Directory.Move(stagingPath, installPath);
                if (Directory.Exists(backupPath))
                    Directory.Delete(backupPath, recursive: true);
            }
            catch
            {
                if (Directory.Exists(installPath))
                    Directory.Delete(installPath, recursive: true);
                if (Directory.Exists(backupPath))
                    Directory.Move(backupPath, installPath);
                throw;
            }

            return Path.Combine(installPath, "xray.exe");
        }
        finally
        {
            if (Directory.Exists(stagingPath))
                Directory.Delete(stagingPath, recursive: true);
        }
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
            var cached = await File.ReadAllBytesAsync(archivePath, cancellationToken);
            if (HasExpectedHash(cached, expectedHash))
                return cached;

            CryptographicOperations.ZeroMemory(cached);
            File.Delete(archivePath);
        }

        var downloaded = await DownloadVerifiedArchiveAsync(url, expectedHash, cancellationToken);
        var temporaryPath = archivePath + ".tmp";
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

    private static string GetPackageArchivePath(string url)
    {
        var archiveName = Path.GetFileName(new Uri(url).AbsolutePath);
        return Path.Combine(RootPath, "Packages", archiveName);
    }

    private static bool IsValidInstall(string installPath, string expectedHash)
    {
        var marker = Path.Combine(installPath, ".assistant-xray-install");
        var executable = Path.Combine(installPath, "xray.exe");
        var wintun = Path.Combine(installPath, "wintun.dll");

        if (!File.Exists(marker) || !File.Exists(executable) || !File.Exists(wintun))
            return false;

        try
        {
            var lines = File.ReadAllLines(marker);
            return lines.Length >= 2 &&
                   lines[0] == Version &&
                   lines[1].Equals(expectedHash, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static async Task<byte[]> DownloadVerifiedArchiveAsync(
        string url,
        string expectedHash,
        CancellationToken cancellationToken)
    {
        using var response = await Http.GetAsync(
            url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();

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

    private static bool HasExpectedHash(byte[] bytes, string expectedHash)
    {
        var actualHash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(actualHash),
            Encoding.ASCII.GetBytes(expectedHash));
    }

    private static void ExtractRequiredFiles(byte[] archiveBytes, string destination)
    {
        try
        {
            var allowedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "xray.exe", "wintun.dll", "geoip.dat", "geosite.dat"
            };

            using var archiveStream = new MemoryStream(archiveBytes, writable: false);
            using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Read);

            foreach (var entry in archive.Entries)
            {
                var normalizedName = entry.FullName.Replace('\\', '/');
                var fileName = normalizedName[(normalizedName.LastIndexOf('/') + 1)..];

                if (string.IsNullOrWhiteSpace(fileName) ||
                    (!allowedFiles.Contains(fileName) &&
                     !fileName.StartsWith("LICENSE", StringComparison.OrdinalIgnoreCase) &&
                     !fileName.StartsWith("COPYING", StringComparison.OrdinalIgnoreCase)))
                    continue;

                if (entry.Length > MaximumArchiveBytes)
                    throw new InvalidOperationException("Файл внутри архива Xray превышает допустимый размер.");

                var targetPath = Path.GetFullPath(Path.Combine(destination, fileName));
                var destinationRoot = Path.GetFullPath(destination) + Path.DirectorySeparatorChar;
                if (!targetPath.StartsWith(destinationRoot, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Обнаружен недопустимый путь внутри архива Xray.");

                using var input = entry.Open();
                using var output = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                input.CopyTo(output);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(archiveBytes);
        }
    }
}
