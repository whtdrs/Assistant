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
    string Category);

public sealed class WingetPackageService
{
    public static IReadOnlyList<WingetPackage> Packages { get; } =
    [
        // Browsers
        new("Google Chrome", "Быстрый браузер от Google.", "Google.Chrome", "Браузеры"),
        new("Mozilla Firefox", "Браузер с открытым исходным кодом.", "Mozilla.Firefox", "Браузеры"),
        new("Brave", "Браузер с блокировкой рекламы и трекеров.", "Brave.Brave", "Браузеры"),
        new("Microsoft Edge", "Браузер Microsoft на базе Chromium.", "Microsoft.Edge", "Браузеры"),
        new("Opera", "Браузер со встроенными дополнительными функциями.", "Opera.Opera", "Браузеры"),
        new("Opera GX", "Браузер с игровыми функциями и настройками ресурсов.", "Opera.OperaGX", "Браузеры"),
        new("Vivaldi", "Гибко настраиваемый браузер.", "Vivaldi.Vivaldi", "Браузеры"),
        new("Tor Browser", "Браузер для работы через сеть Tor.", "TorProject.TorBrowser", "Браузеры"),
        new("LibreWolf", "Firefox-сборка с упором на приватность.", "LibreWolf.LibreWolf", "Браузеры"),
        new("Floorp", "Настраиваемый браузер на базе Firefox.", "Ablaze.Floorp", "Браузеры"),
        new("Waterfox", "Браузер на базе Firefox.", "Waterfox.Waterfox", "Браузеры"),
        new("Mullvad Browser", "Браузер с усиленной защитой от отслеживания.", "MullvadVPN.MullvadBrowser", "Браузеры"),
        new("Zen Browser", "Современный браузер на базе Firefox.", "Zen-Team.Zen-Browser", "Браузеры"),
        new("Thorium", "Оптимизированная сборка Chromium для Windows x64 AVX2.", "Alex313031.Thorium.AVX2", "Браузеры"),
        new("Ungoogled Chromium", "Chromium без интеграций Google.", "eloston.ungoogled-chromium", "Браузеры"),
        new("Falkon", "Лёгкий браузер проекта KDE.", "KDE.Falkon", "Браузеры"),
        new("Pale Moon", "Независимый браузер на собственной платформе.", "MoonchildProductions.PaleMoon", "Браузеры"),

        // Programs
        new("7-Zip", "Архиватор с поддержкой популярных форматов.", "7zip.7zip", "Программы"),
        new("Google Drive", "Синхронизация файлов с Google Drive.", "Google.GoogleDrive", "Программы"),
        new("Discord", "Голосовое общение и сообщества.", "Discord.Discord", "Программы"),
        new("Telegram Desktop", "Настольный клиент Telegram.", "Telegram.TelegramDesktop", "Программы"),
        new("Steam", "Игровая платформа и библиотека игр.", "Valve.Steam", "Программы"),
        new("Spotify", "Музыкальный клиент.", "Spotify.Spotify", "Программы"),
        new("VLC", "Медиаплеер с поддержкой множества форматов.", "VideoLAN.VLC", "Программы"),
        new("OBS Studio", "Запись экрана и трансляции.", "OBSProject.OBSStudio", "Программы"),
        new("ShareX", "Скриншоты и захват экрана.", "ShareX.ShareX", "Программы"),
        new("Everything", "Быстрый поиск файлов по имени.", "voidtools.Everything", "Программы"),
        new("Notepad++", "Текстовый редактор для разработчиков.", "Notepad++.Notepad++", "Программы"),
        new("SumatraPDF", "Лёгкая программа для чтения документов.", "SumatraPDF.SumatraPDF", "Программы"),
        new("IrfanView", "Просмотр и базовая обработка изображений.", "IrfanSkiljan.IrfanView", "Программы"),
        new("Paint.NET", "Редактор растровой графики.", "dotPDN.PaintDotNet", "Программы"),

        // Libraries and runtimes
        new(".NET Desktop Runtime 10", "Среда выполнения для настольных .NET-приложений.", "Microsoft.DotNet.DesktopRuntime.10", "Библиотеки"),
        new(".NET Runtime 10", "Среда выполнения .NET 10.", "Microsoft.DotNet.Runtime.10", "Библиотеки"),
        new("Microsoft Visual C++ Redistributable (x64)", "Библиотеки Visual C++ для 64-разрядных приложений.", "Microsoft.VCRedist.2015+.x64", "Библиотеки"),
        new("Microsoft Visual C++ Redistributable (x86)", "Библиотеки Visual C++ для 32-разрядных приложений.", "Microsoft.VCRedist.2015+.x86", "Библиотеки"),
                new("Microsoft Edge WebView2 Runtime", "Среда WebView2 для приложений со встроенным веб-интерфейсом.", "Microsoft.EdgeWebView2Runtime", "Библиотеки"),
        new("Java  LTS (Temurin)", "Среда выполнения Java от Eclipse Adoptium.", "EclipseAdoptium.Temurin.21.JRE", "Библиотеки"),
        new("Node.js LTS", "Среда выполнения JavaScript.", "OpenJS.NodeJS.LTS", "Библиотеки"),
        new("Python 3", "Интерпретатор Python.", "Python.Python.3.13", "Библиотеки"),

        // Utilities and software
        new("Visual Studio Code", "Редактор кода с поддержкой расширений.", "Microsoft.VisualStudioCode", "Софты"),
        new("Git", "Система контроля версий.", "Git.Git", "Софты"),
        new("GitHub Desktop", "Графический клиент GitHub.", "GitHub.GitHubDesktop", "Софты"),
        new("PowerToys", "Набор системных утилит Microsoft.", "Microsoft.PowerToys", "Софты"),
        new("Windows Terminal", "Современный терминал Windows.", "Microsoft.WindowsTerminal", "Софты"),
        new("Everything", "Поиск файлов и папок.", "voidtools.Everything", "Софты"),
        new("Revo Uninstaller", "Управление установленными программами.", "RevoUninstaller.RevoUninstaller", "Софты"),
        new("CrystalDiskInfo", "Просмотр состояния накопителей.", "CrystalDewWorld.CrystalDiskInfo", "Софты"),
        new("HWiNFO", "Диагностика и мониторинг оборудования.", "REALiX.HWiNFO", "Софты"),
        new("Fan Control", "Управление вентиляторами ПК.", "Rem0o.FanControl", "Софты"),
        new("ShareX", "Захват экрана и обмен изображениями.", "ShareX.ShareX", "Софты"),
        new("Rufus", "Создание загрузочных USB-накопителей.", "Rufus.Rufus", "Софты")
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
