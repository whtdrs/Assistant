using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading.Tasks;

namespace Assistant;

public sealed record WingetPackage(
    string Name,
    string Description,
    string PackageId,
    string Category,
    string IconUrl);

public sealed class WingetPackageService
{
    private static string Icon(string name) =>
        $"https://cdn.jsdelivr.net/gh/homarr-labs/dashboard-icons@main/png/{name}.png";

    private static string Favicon(string domain) =>
        $"https://www.google.com/s2/favicons?domain={domain}&sz=128";

    public static IReadOnlyList<WingetPackage> Packages { get; } =
    [
        new("Google Chrome", "Быстрый браузер от Google.", "Google.Chrome", "Браузеры", Icon("google-chrome")),
        new("Mozilla Firefox", "Браузер с открытым исходным кодом.", "Mozilla.Firefox", "Браузеры", Icon("firefox")),
        new("Brave", "Браузер с блокировкой рекламы и трекеров.", "Brave.Brave", "Браузеры", Icon("brave")),
        new("Microsoft Edge", "Браузер Microsoft на базе Chromium.", "Microsoft.Edge", "Браузеры", Icon("microsoft-edge")),
        new("Яндекс Браузер", "Браузер Яндекса с сервисами и защитой Protect.", "Yandex.Browser", "Браузеры", "https://images.weserv.nl/?url=raw.githubusercontent.com%2Fhomarr-labs%2Fdashboard-icons%2Fmain%2Fsvg%2Fyandex.svg&w=128&h=128&fit=contain&output=png&bg=transparent"),
        new("Opera", "Браузер со встроенными дополнительными функциями.", "Opera.Opera", "Браузеры", "https://images.weserv.nl/?url=raw.githubusercontent.com%2Fhomarr-labs%2Fdashboard-icons%2Fmain%2Fsvg%2Fopera.svg&w=128&h=128&fit=contain&output=png&bg=transparent"),
        new("Opera GX", "Браузер с игровыми функциями и настройками ресурсов.", "Opera.OperaGX", "Браузеры", "https://images.weserv.nl/?url=cdn.simpleicons.org%2Foperagx%2FF A1E4E&w=128&h=128&fit=contain&output=png&bg=transparent".Replace("%2FF A1E4E", "%2FFA1E4E")),
        new("Vivaldi", "Гибко настраиваемый браузер.", "Vivaldi.Vivaldi", "Браузеры", Icon("vivaldi")),
        new("Tor Browser", "Браузер для работы через сеть Tor.", "TorProject.TorBrowser", "Браузеры", Favicon("www.torproject.org")),
        new("LibreWolf", "Firefox-сборка с упором на приватность.", "LibreWolf.LibreWolf", "Браузеры", Icon("librewolf")),
        new("Floorp", "Настраиваемый браузер на базе Firefox.", "Ablaze.Floorp", "Браузеры", Icon("floorp")),
        new("Waterfox", "Браузер на базе Firefox.", "Waterfox.Waterfox", "Браузеры", Favicon("www.waterfox.com")),
        new("Mullvad Browser", "Браузер с усиленной защитой от отслеживания.", "MullvadVPN.MullvadBrowser", "Браузеры", Icon("mullvad-browser")),
        new("Zen Browser", "Современный браузер на базе Firefox.", "Zen-Team.Zen-Browser", "Браузеры", Favicon("zen-browser.app")),
        new("Thorium", "Оптимизированная сборка Chromium для Windows x64.", "Alex313031.Thorium", "Браузеры", "https://raw.githubusercontent.com/Alex313031/thorium/main/infra/APPIMAGE/files/product_logo_512.png"),
        new("Ungoogled Chromium", "Chromium без интеграций Google.", "eloston.ungoogled-chromium", "Браузеры", "https://thumb.wikimedia.org/wikipedia/commons/thumb/e/eb/Ungoogled-chromium_logo.svg/500px-Ungoogled-chromium_logo.svg.png"),
        new("Falkon", "Лёгкий браузер проекта KDE.", "KDE.Falkon", "Браузеры", Icon("falkon-breeze")),
        new("Pale Moon", "Независимый браузер на собственной платформе.", "MoonchildProductions.PaleMoon", "Браузеры", Icon("palemoon"))
    ];

    public async Task<int> InstallAsync(WingetPackage package)
    {
        ArgumentNullException.ThrowIfNull(package);
        if (string.IsNullOrWhiteSpace(package.PackageId) ||
            package.PackageId.Contains(' ') ||
            package.PackageId.StartsWith('-'))
            throw new ArgumentException("Некорректный идентификатор пакета WinGet.", nameof(package));

        var startInfo = new ProcessStartInfo
        {
            FileName = "winget.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        startInfo.ArgumentList.Add("install");
        startInfo.ArgumentList.Add("--id");
        startInfo.ArgumentList.Add(package.PackageId);
        startInfo.ArgumentList.Add("--exact");
        startInfo.ArgumentList.Add("--silent");
        startInfo.ArgumentList.Add("--accept-package-agreements");
        startInfo.ArgumentList.Add("--accept-source-agreements");
        startInfo.ArgumentList.Add("--disable-interactivity");

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
            throw new InvalidOperationException("Не удалось запустить WinGet.");

        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().ConfigureAwait(false);

        var output = await outputTask.ConfigureAwait(false);
        var error = await errorTask.ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            var details = string.IsNullOrWhiteSpace(error) ? output : error;
            if (string.IsNullOrWhiteSpace(details))
                details = $"WinGet завершился с кодом {process.ExitCode}.";
            throw new InvalidOperationException(details.Trim());
        }

        return process.ExitCode;
    }
}
