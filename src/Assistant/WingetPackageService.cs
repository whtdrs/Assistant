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
    bool IsOperaIcon = false,
    bool HasVectorIcon = false,
    string IconGeometry = "",
    string IconColor = "#FFFFFF");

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
        new("7-Zip", "Архиватор для 7z, ZIP, RAR и других форматов.", "7zip.7zip", "Программы", "pack://application:,,,/Assets/ProgramIcons/7zip.ico", 40),
        new("ShareX", "Скриншоты, захват областей и запись экрана.", "ShareX.ShareX", "Программы", "pack://application:,,,/Assets/ProgramIcons/sharex.ico", 40),
        new("Everything", "Мгновенный поиск файлов и папок в Windows.", "voidtools.Everything", "Программы", "pack://application:,,,/Assets/ProgramIcons/everything.ico", 40),
        new("VLC media player", "Универсальный проигрыватель видео и аудио.", "VideoLAN.VLC", "Программы", "pack://application:,,,/Assets/ProgramIcons/vlc.ico", 40),
        new("OBS Studio", "Запись экрана, захват видео и прямые трансляции.", "OBSProject.OBSStudio", "Программы", "pack://application:,,,/Assets/ProgramIcons/obs-studio.png", 40),
        new("Discord", "Голосовое общение, чаты и сообщества.", "Discord.Discord", "Программы", "", 40, false, false, true, "M20.317 4.3698a19.7913 19.7913 0 00-4.8851-1.5152.0741.0741 0 00-.0785.0371c-.211.3753-.4447.8648-.6083 1.2495-1.8447-.2762-3.68-.2762-5.4868 0-.1636-.3933-.4058-.8742-.6177-1.2495a.077.077 0 00-.0785-.037 19.7363 19.7363 0 00-4.8852 1.515.0699.0699 0 00-.0321.0277C.5334 9.0458-.319 13.5799.0992 18.0578a.0824.0824 0 00.0312.0561c2.0528 1.5076 4.0413 2.4228 5.9929 3.0294a.0777.0777 0 00.0842-.0276c.4616-.6304.8731-1.2952 1.226-1.9942a.076.076 0 00-.0416-.1057c-.6528-.2476-1.2743-.5495-1.8722-.8923a.077.077 0 01-.0076-.1277c.1258-.0943.2517-.1923.3718-.2914a.0743.0743 0 01.0776-.0105c3.9278 1.7933 8.18 1.7933 12.0614 0a.0739.0739 0 01.0785.0095c.1202.099.246.1981.3728.2924a.077.077 0 01-.0066.1276 12.2986 12.2986 0 01-1.873.8914.0766.0766 0 00-.0407.1067c.3604.698.7719 1.3628 1.225 1.9932a.076.076 0 00.0842.0286c1.961-.6067 3.9495-1.5219 6.0023-3.0294a.077.077 0 00.0313-.0552c.5004-5.177-.8382-9.6739-3.5485-13.6604a.061.061 0 00-.0312-.0286zM8.02 15.3312c-1.1825 0-2.1569-1.0857-2.1569-2.419 0-1.3332.9555-2.4189 2.157-2.4189 1.2108 0 2.1757 1.0952 2.1568 2.419 0 1.3332-.9555 2.4189-2.1569 2.4189zm7.9748 0c-1.1825 0-2.1569-1.0857-2.1569-2.419 0-1.3332.9554-2.4189 2.1569-2.4189 1.2108 0 2.1757 1.0952 2.1568 2.419 0 1.3332-.946 2.4189-2.1568 2.4189", "#5865F2"),
        new("Spotify", "Музыка, подкасты и плейлисты.", "Spotify.Spotify", "Программы", "", 40, false, false, true, "M12 0C5.4 0 0 5.4 0 12s5.4 12 12 12 12-5.4 12-12S18.66 0 12 0zm5.521 17.34c-.24.359-.66.48-1.021.24-2.82-1.74-6.36-2.101-10.561-1.141-.418.122-.779-.179-.899-.539-.12-.421.18-.78.54-.9 4.56-1.021 8.52-.6 11.64 1.32.42.18.479.659.301 1.02zm1.44-3.3c-.301.42-.841.6-1.262.3-3.239-1.98-8.159-2.58-11.939-1.38-.479.12-1.02-.12-1.14-.6-.12-.48.12-1.021.6-1.141C9.6 9.9 15 10.561 18.72 12.84c.361.181.54.78.241 1.2zm.12-3.36C15.24 8.4 8.82 8.16 5.16 9.301c-.6.179-1.2-.181-1.38-.721-.18-.601.18-1.2.72-1.381 4.26-1.26 11.28-1.02 15.721 1.621.539.3.719 1.02.419 1.56-.299.421-1.02.599-1.559.3", "#1DB954"),
        new("Telegram", "Мессенджер для переписки, групп и каналов.", "Telegram.TelegramDesktop", "Программы", "pack://application:,,,/Assets/ProgramIcons/telegram.png", 40),
        new("Steam", "Игровая платформа и библиотека игр.", "Valve.Steam", "Программы", "", 40, false, false, true, "M11.979 0C5.678 0 .511 4.86 .022 11.037l6.432 2.658c.545-.371 1.203-.59 1.912-.59.063 0 .125.004.188.006l2.861-4.142V8.91c0-2.495 2.028-4.524 4.524-4.524 2.494 0 4.524 2.031 4.524 4.527s-2.03 4.525-4.524 4.525h-.105l-4.076 2.911c0 .052.004.105.004.159 0 1.875-1.515 3.396-3.39 3.396-1.635 0-3.016-1.173-3.331-2.727L.436 15.27C1.862 20.307 6.486 24 11.979 24c6.627 0 11.999-5.373 11.999-12S18.605 0 11.979 0zM7.54 18.21l-1.473-.61c.262.543.714.999 1.314 1.25 1.297.539 2.793-.076 3.332-1.375.263-.63.264-1.319.005-1.949s-.75-1.121-1.377-1.383c-.624-.26-1.29-.249-1.878-.03l1.523.63c.956.4 1.409 1.5 1.009 2.455-.397.957-1.497 1.41-2.454 1.012H7.54zm11.415-9.303c0-1.662-1.353-3.015-3.015-3.015-1.665 0-3.015 1.353-3.015 3.015 0 1.665 1.35 3.015 3.015 3.015 1.663 0 3.015-1.35 3.015-3.015zm-5.273-.005c0-1.252 1.013-2.266 2.265-2.266 1.249 0 2.266 1.014 2.266 2.266 0 1.251-1.017 2.265-2.266 2.265-1.253 0-2.265-1.014-2.265-2.266", "#DDE3EA"),
        new("GitHub Desktop", "Графический клиент Git и GitHub.", "GitHub.GitHubDesktop", "Программы", "pack://application:,,,/Assets/ProgramIcons/github-desktop.ico", 36),
        new("Visual Studio Code", "Редактор кода с поддержкой расширений и отладки.", "Microsoft.VisualStudioCode", "Программы", "", 40, false, false, true, "F0 M90.767 127.126a7.968 7.968 0 0 0 6.35-.244l26.353-12.681a8 8 0 0 0 4.53-7.209V21.009a8 8 0 0 0-4.53-7.21L97.117 1.12a7.97 7.97 0 0 0-9.093 1.548l-50.45 46.026L15.6 32.013a5.328 5.328 0 0 0-6.807.302l-7.048 6.411a5.335 5.335 0 0 0-.006 7.888L20.796 64 1.74 81.387a5.336 5.336 0 0 0 .006 7.887l7.048 6.411a5.327 5.327 0 0 0 6.807.303l21.974-16.68 50.45 46.025a7.96 7.96 0 0 0 2.743 1.793Zm5.252-92.183L57.74 64l38.28 29.058V34.943Z", "#007ACC"),
        new("DirectX End-User Runtime", "Дополнительные библиотеки DirectX для запуска старых игр и приложений.", "Microsoft.DirectX", "Библиотеки", "", 40, false, false, true, "F0 M5 8 L10 4 L22 16 L34 4 L39 8 L27 21 L39 34 L34 38 L22 26 L10 38 L5 34 L17 21 Z", "#38BDF8"),
        new("Visual C++ 2015–2022 (x64)", "Среды выполнения Visual C++ для 64-разрядных приложений.", "Microsoft.VCRedist.2015+.x64", "Библиотеки", "", 40, false, false, true, "F0 M4 8 L10 4 L22 20 L10 36 L4 32 L16 20 Z M25 13 L31 13 L31 7 L36 7 L36 13 L42 13 L42 18 L36 18 L36 24 L31 24 L31 18 L25 18 Z", "#A78BFA"),
        new("Visual C++ 2015–2022 (x86)", "Среды выполнения Visual C++ для 32-разрядных приложений, в том числе на Windows x64.", "Microsoft.VCRedist.2015+.x86", "Библиотеки", "", 40, false, false, true, "F0 M4 8 L10 4 L22 20 L10 36 L4 32 L16 20 Z M25 13 L31 13 L31 7 L36 7 L36 13 L42 13 L42 18 L36 18 L36 24 L31 24 L31 18 L25 18 Z", "#A78BFA"),
        new("Visual C++ 2013 (x64)", "Библиотеки Visual C++ 2013 для совместимости со старыми приложениями и играми (x64).", "Microsoft.VCRedist.2013.x64", "Библиотеки", "", 40, false, false, true, "F0 M4 8 L10 4 L22 20 L10 36 L4 32 L16 20 Z M25 13 L31 13 L31 7 L36 7 L36 13 L42 13 L42 18 L36 18 L36 24 L31 24 L31 18 L25 18 Z", "#A78BFA"),
        new("Visual C++ 2013 (x86)", "Библиотеки Visual C++ 2013 для совместимости со старыми приложениями и играми (x86).", "Microsoft.VCRedist.2013.x86", "Библиотеки", "", 40, false, false, true, "F0 M4 8 L10 4 L22 20 L10 36 L4 32 L16 20 Z M25 13 L31 13 L31 7 L36 7 L36 13 L42 13 L42 18 L36 18 L36 24 L31 24 L31 18 L25 18 Z", "#A78BFA"),
        new("Visual C++ 2012 (x64)", "Библиотеки Visual C++ 2012 для совместимости со старыми приложениями и играми (x64).", "Microsoft.VCRedist.2012.x64", "Библиотеки", "", 40, false, false, true, "F0 M4 8 L10 4 L22 20 L10 36 L4 32 L16 20 Z M25 13 L31 13 L31 7 L36 7 L36 13 L42 13 L42 18 L36 18 L36 24 L31 24 L31 18 L25 18 Z", "#A78BFA"),
        new("Visual C++ 2012 (x86)", "Библиотеки Visual C++ 2012 для совместимости со старыми приложениями и играми (x86).", "Microsoft.VCRedist.2012.x86", "Библиотеки", "", 40, false, false, true, "F0 M4 8 L10 4 L22 20 L10 36 L4 32 L16 20 Z M25 13 L31 13 L31 7 L36 7 L36 13 L42 13 L42 18 L36 18 L36 24 L31 24 L31 18 L25 18 Z", "#A78BFA"),
        new("Visual C++ 2010 (x64)", "Библиотеки Visual C++ 2010 для совместимости со старыми приложениями и играми (x64).", "Microsoft.VCRedist.2010.x64", "Библиотеки", "", 40, false, false, true, "F0 M4 8 L10 4 L22 20 L10 36 L4 32 L16 20 Z M25 13 L31 13 L31 7 L36 7 L36 13 L42 13 L42 18 L36 18 L36 24 L31 24 L31 18 L25 18 Z", "#A78BFA"),
        new("Visual C++ 2010 (x86)", "Библиотеки Visual C++ 2010 для совместимости со старыми приложениями и играми (x86).", "Microsoft.VCRedist.2010.x86", "Библиотеки", "", 40, false, false, true, "F0 M4 8 L10 4 L22 20 L10 36 L4 32 L16 20 Z M25 13 L31 13 L31 7 L36 7 L36 13 L42 13 L42 18 L36 18 L36 24 L31 24 L31 18 L25 18 Z", "#A78BFA"),
        new("Visual C++ 2008 (x64)", "Библиотеки Visual C++ 2008 для совместимости со старыми приложениями и играми (x64).", "Microsoft.VCRedist.2008.x64", "Библиотеки", "", 40, false, false, true, "F0 M4 8 L10 4 L22 20 L10 36 L4 32 L16 20 Z M25 13 L31 13 L31 7 L36 7 L36 13 L42 13 L42 18 L36 18 L36 24 L31 24 L31 18 L25 18 Z", "#A78BFA"),
        new("Visual C++ 2008 (x86)", "Библиотеки Visual C++ 2008 для совместимости со старыми приложениями и играми (x86).", "Microsoft.VCRedist.2008.x86", "Библиотеки", "", 40, false, false, true, "F0 M4 8 L10 4 L22 20 L10 36 L4 32 L16 20 Z M25 13 L31 13 L31 7 L36 7 L36 13 L42 13 L42 18 L36 18 L36 24 L31 24 L31 18 L25 18 Z", "#A78BFA"),
        new(".NET Desktop Runtime 10", "Среда выполнения Windows-приложений на .NET 10.", "Microsoft.DotNet.DesktopRuntime.10", "Библиотеки", "", 40, false, false, true, "F0 M4 12 L12 12 L12 18 L4 18 Z M17 6 L23 6 L23 24 L17 24 Z M28 6 L34 6 L34 24 L28 24 Z M17 29 L23 29 L23 35 L17 35 Z M28 29 L34 29 L34 35 L28 35 Z", "#7C3AED"),
        new(".NET Desktop Runtime 8", "Среда выполнения для приложений, которым требуется .NET 8.", "Microsoft.DotNet.DesktopRuntime.8", "Библиотеки", "", 40, false, false, true, "F0 M4 12 L12 12 L12 18 L4 18 Z M17 6 L23 6 L23 24 L17 24 Z M28 6 L34 6 L34 24 L28 24 Z M17 29 L23 29 L23 35 L17 35 Z M28 29 L34 29 L34 35 L28 35 Z", "#7C3AED"),
        new("OpenAL", "Библиотека пространственного 3D-звука, используемая некоторыми играми.", "CreativeTechnology.OpenAL", "Библиотеки", "", 40, false, false, true, "F0 M4 15 L12 15 L23 6 L23 34 L12 25 L4 25 Z M29 13 Q38 20 29 27 L32 31 Q45 20 32 9 Z", "#22C55E"),
        new("NVIDIA PhysX", "Физический движок и runtime-компоненты для игр, использующих PhysX.", "Nvidia.PhysX", "Библиотеки", "", 40, false, false, true, "F0 M10 8 L30 8 L30 12 L34 12 L34 28 L30 28 L30 32 L10 32 L10 28 L6 28 L6 12 L10 12 Z M14 14 L26 14 L26 26 L14 26 Z", "#76B900"),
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
