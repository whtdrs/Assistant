using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace Assistant;

internal static class DotNetFramework35Installer
{
    private const string Windows11StandaloneInstallerUrl =
        "https://go.microsoft.com/fwlink/?LinkID=2337635";

    private const int RebootRequired = 3010;
    private const int RestartInitiated = 1641;

    public static async Task<int> InstallAsync()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException(".NET Framework 3.5 можно установить только в Windows.");

        if (IsInstalled())
            return 0;

        var build = GetWindowsBuildNumber();
        if (build >= 28000)
            return await InstallStandaloneAsync().ConfigureAwait(false);

        return await EnableWindowsFeatureAsync().ConfigureAwait(false);
    }

    private static bool IsInstalled()
    {
        using var baseKey = RegistryKey.OpenBaseKey(
            RegistryHive.LocalMachine,
            Environment.Is64BitOperatingSystem ? RegistryView.Registry64 : RegistryView.Registry32);
        using var key = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\NET Framework Setup\NDP\v3.5");
        return Convert.ToInt32(key?.GetValue("Install", 0) ?? 0) == 1;
    }

    private static int GetWindowsBuildNumber()
    {
        using var key = Registry.LocalMachine.OpenSubKey(
            @"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
        var value = key?.GetValue("CurrentBuildNumber")?.ToString();
        if (!int.TryParse(value, out var build))
            throw new InvalidOperationException("Не удалось определить сборку Windows. Установка остановлена.");
        return build;
    }

    private static async Task<int> EnableWindowsFeatureAsync()
    {
        const string script =
            "try { $p = Start-Process -FilePath ($env:SystemRoot + '\\System32\\dism.exe') " +
            "-ArgumentList '/Online /Enable-Feature /FeatureName:NetFx3 /All /NoRestart' " +
            "-Verb RunAs -Wait -PassThru } catch { " +
            "if ($_.Exception.NativeErrorCode -eq 1223) { exit 1223 }; throw }; exit $p.ExitCode";

        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-WindowStyle");
        startInfo.ArgumentList.Add("Hidden");
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add(script);

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
            throw new InvalidOperationException("Не удалось запустить средство установки .NET Framework 3.5.");

        await process.WaitForExitAsync().ConfigureAwait(false);
        EnsureSuccessfulExit(process.ExitCode, "DISM");
        return process.ExitCode;
    }

    private static async Task<int> InstallStandaloneAsync()
    {
        var tempDirectory = Path.Combine(Path.GetTempPath(), "Assistant", "DotNetFramework35");
        Directory.CreateDirectory(tempDirectory);
        var installerPath = Path.Combine(tempDirectory, "ndp35-windows11-26h1.exe");

        try
        {
            using (var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) })
            using (var response = await client.GetAsync(
                Windows11StandaloneInstallerUrl,
                HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();

                var finalUri = response.RequestMessage?.RequestUri;
                if (finalUri is null ||
                    finalUri.Scheme != Uri.UriSchemeHttps ||
                    !(finalUri.Host.Equals("microsoft.com", StringComparison.OrdinalIgnoreCase) ||
                      finalUri.Host.EndsWith(".microsoft.com", StringComparison.OrdinalIgnoreCase)))
                {
                    throw new InvalidOperationException(
                        "Microsoft перенаправила установщик на неожиданный адрес. Загрузка отменена.");
                }

                if (response.Content.Headers.ContentLength is long length &&
                    (length < 1_000_000 || length > 200_000_000))
                {
                    throw new InvalidOperationException("Размер установщика .NET Framework 3.5 выглядит некорректным.");
                }

                await using var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                await using var output = new FileStream(
                    installerPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                await input.CopyToAsync(output).ConfigureAwait(false);
            }

            var fileInfo = new FileInfo(installerPath);
            if (!fileInfo.Exists || fileInfo.Length < 1_000_000 || fileInfo.Length > 200_000_000)
                throw new InvalidOperationException("Загруженный установщик .NET Framework 3.5 повреждён или имеет неверный размер.");

            await VerifyMicrosoftSignatureAsync(installerPath).ConfigureAwait(false);

            var startInfo = new ProcessStartInfo
            {
                FileName = installerPath,
                Arguments = "/quiet /norestart",
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden
            };

            using var process = new Process { StartInfo = startInfo };
            if (!process.Start())
                throw new InvalidOperationException("Не удалось запустить установщик .NET Framework 3.5.");

            await process.WaitForExitAsync().ConfigureAwait(false);
            EnsureSuccessfulExit(process.ExitCode, ".NET Framework 3.5");
            return process.ExitCode;
        }
        finally
        {
            try
            {
                if (File.Exists(installerPath))
                    File.Delete(installerPath);
            }
            catch
            {
                // A temporary installer may remain if Windows or antivirus keeps it locked.
            }
        }
    }

    private static async Task VerifyMicrosoftSignatureAsync(string installerPath)
    {
        var escapedPath = installerPath.Replace("'", "''", StringComparison.Ordinal);
        var script =
            "$signature = Get-AuthenticodeSignature -LiteralPath '" + escapedPath + "'; " +
            "if ($signature.Status -ne 'Valid' -or " +
            "$signature.SignerCertificate.Subject -notlike '*O=Microsoft Corporation*') { exit 1 }";

        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-WindowStyle");
        startInfo.ArgumentList.Add("Hidden");
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add(script);

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
            throw new InvalidOperationException("Не удалось проверить цифровую подпись установщика.");

        await process.WaitForExitAsync().ConfigureAwait(false);
        if (process.ExitCode != 0)
            throw new InvalidOperationException(
                "Цифровая подпись установщика недействительна или издатель не является Microsoft. Запуск отменён.");
    }

    private static void EnsureSuccessfulExit(int exitCode, string installerName)
    {
        if (exitCode is 0 or RebootRequired or RestartInitiated)
            return;

        if (exitCode == 1223)
            throw new InvalidOperationException("Запрос UAC был отменён. Для установки требуется разрешить повышение прав.");

        throw new InvalidOperationException(
            $"{installerName} завершился с кодом 0x{exitCode:X8} ({exitCode}).");
    }
}
