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
    string IconUrl,
    double IconSize = 42,
    bool HasWhiteIconBackground = false,
    bool IsOperaIcon = false);

public sealed class WingetPackageService
{
    public static IReadOnlyList<WingetPackage> Packages { get; } =
    [
        new("Google Chrome", "Быстрый браузер от Google.", "Google.Chrome", "Браузеры", "pack://application:,,,/Assets/BrowserIcons/google-chrome.png"),
        new("Mozilla Firefox", "Браузер с открытым исходным кодом.", "Mozilla.Firefox", "Браузеры", "pack://application:,,,/Assets/BrowserIcons/firefox.png"),
        new("Brave", "Браузер с блокировкой рекламы и трекеров.", "Brave.Brave", "Браузеры", "pack://application:,,,/Assets/BrowserIcons/brave.png"),
        new("Microsoft Edge", "Браузер Microsoft на базе Chromium.", "Microsoft.Edge", "Браузеры", "pack://application:,,,/Assets/BrowserIcons/microsoft-edge.png"),
        new("Яндекс Браузер", "Браузер Яндекса с сервисами и защитой Protect.", "Yandex.Browser", "Браузеры", "pack://application:,,,/Assets/BrowserIcons/yandex.png", 42, true),
        new("Opera", "Браузер со встроенными дополнительными функциями.", "Opera.Opera", "Браузеры", "pack://application:,,,/Assets/BrowserIcons/opera-ribbon.png", 42),
        new("Opera GX", "Браузер с игровыми функциями и настройками ресурсов.", "Opera.OperaGX", "Браузеры", "pack://application:,,,/Assets/BrowserIcons/opera-gx.png"),
        new("Vivaldi", "Гибко настраиваемый браузер.", "Vivaldi.Vivaldi", "Браузеры", "pack://application:,,,/Assets/BrowserIcons/vivaldi.png"),
        new("Tor Browser", "Браузер для работы через сеть Tor.", "TorProject.TorBrowser", "Браузеры", "pack://application:,,,/Assets/BrowserIcons/tor.png"),
        new("LibreWolf", "Firefox-сборка с упором на приватность.", "LibreWolf.LibreWolf", "Браузеры", "pack://application:,,,/Assets/BrowserIcons/librewolf.png"),
        new("Floorp", "Настраиваемый браузер на базе Firefox.", "Ablaze.Floorp", "Браузеры", "pack://application:,,,/Assets/BrowserIcons/floorp.png"),
        new("Waterfox", "Браузер на базе Firefox.", "Waterfox.Waterfox", "Браузеры", "pack://application:,,,/Assets/BrowserIcons/firefox.png"),
        new("Mullvad Browser", "Браузер с усиленной защитой от отслеживания.", "MullvadVPN.MullvadBrowser", "Браузеры", "pack://application:,,,/Assets/BrowserIcons/mullvad-browser.png"),
        new("Zen Browser", "Современный браузер на базе Firefox.", "Zen-Team.Zen-Browser", "Браузеры", "pack://application:,,,/Assets/BrowserIcons/zen-coral.png"),
        new("Thorium", "Оптимизированная сборка Chromium для Windows x64.", "Alex313031.Thorium", "Браузеры", "pack://application:,,,/Assets/BrowserIcons/thorium.png"),
        new("Ungoogled Chromium", "Chromium без интеграций Google.", "eloston.ungoogled-chromium", "Браузеры", "pack://application:,,,/Assets/BrowserIcons/chromium.png"),
        new("Falkon", "Лёгкий браузер проекта KDE.", "KDE.Falkon", "Браузеры", "pack://application:,,,/Assets/BrowserIcons/falkon.png"),
        new("Pale Moon", "Независимый браузер на собственной платформе.", "MoonchildProductions.PaleMoon", "Браузеры", "pack://application:,,,/Assets/BrowserIcons/palemoon.png"),
        new("7-Zip", "Архиватор для 7z, ZIP, RAR и других форматов.", "7zip.7zip", "Программы", "pack://application:,,,/Assets/ProgramIcons/7zip.png", 36),
        new("ShareX", "Скриншоты, захват областей и запись экрана.", "ShareX.ShareX", "Программы", "pack://application:,,,/Assets/ProgramIcons/sharex.png", 36),
        new("Everything", "Мгновенный поиск файлов и папок в Windows.", "voidtools.Everything", "Программы", "pack://application:,,,/Assets/ProgramIcons/everything.png", 36),
        new("VLC media player", "Универсальный проигрыватель видео и аудио.", "VideoLAN.VLC", "Программы", "pack://application:,,,/Assets/ProgramIcons/vlc.png", 36),
        new("OBS Studio", "Запись экрана, захват видео и прямые трансляции.", "OBSProject.OBSStudio", "Программы", "pack://application:,,,/Assets/ProgramIcons/obs-studio.png", 36),
        new("Discord", "Голосовое общение, чаты и сообщества.", "Discord.Discord", "Программы", "pack://application:,,,/Assets/ProgramIcons/discord.png", 36),
        new("Spotify", "Музыка, подкасты и плейлисты.", "Spotify.Spotify", "Программы", "pack://application:,,,/Assets/ProgramIcons/spotify.png", 36),
        new("Telegram", "Мессенджер для переписки, групп и каналов.", "Telegram.TelegramDesktop", "Программы", "pack://application:,,,/Assets/ProgramIcons/telegram.png", 36),
        new("Steam", "Игровая платформа и библиотека игр.", "Valve.Steam", "Программы", "pack://application:,,,/Assets/ProgramIcons/steam.png", 36),
        new("GitHub Desktop", "Графический клиент Git и GitHub.", "GitHub.GitHubDesktop", "Программы", "pack://application:,,,/Assets/ProgramIcons/github-desktop.png", 36),
        new("Visual Studio Code", "Редактор кода с поддержкой расширений и отладки.", "Microsoft.VisualStudioCode", "Программы", "pack://application:,,,/Assets/ProgramIcons/visual-studio-code.png", 36)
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
