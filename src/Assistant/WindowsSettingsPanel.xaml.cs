using System;
using System.Linq;
using System.IO;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Polyline = System.Windows.Shapes.Polyline;
using Assistant.Services;

namespace Assistant;

public sealed record TaskManagerProcessView(int ProcessId, string Name, string DisplayName, string CpuText, string MemoryText, long MemoryBytes, bool CanTerminate, bool? IsResponding, bool IsHiddenByDefault);

public partial class WindowsSettingsPanel : UserControl
{ 
    private static readonly HashSet<string> UwpBloatwarePackageNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft.MixedReality.Portal", "Microsoft.MicrosoftSolitaireCollection", "Microsoft.Messaging",
        "Microsoft.549981C3F5F10", "Microsoft.GetHelp", "Microsoft.WindowsFeedbackHub",
        "Microsoft.Windows.DevHome", "Microsoft.Microsoft3DViewer", "Microsoft.3DBuilder", "Microsoft.MSPaint",
        "Microsoft.WindowsMaps", "Microsoft.PowerAutomateDesktop", "Clipchamp.Clipchamp",
        "Microsoft.WindowsCommunicationsApps", "Microsoft.Office.OneNote", "Microsoft.BingNews",
        "Microsoft.BingWeather", "Microsoft.MicrosoftStickyNotes", "Microsoft.Getstarted",
        "Microsoft.WindowsSoundRecorder", "Microsoft.People", "Microsoft.SkypeApp",
        "Microsoft.WindowsAlarms", "Microsoft.OutlookForWindows", "MSTeams", "Microsoft.Todos",
        "Microsoft.Copilot", "Microsoft.MicrosoftOfficeHub", "MicrosoftCorporationII.QuickAssist"
    };

    private static readonly HashSet<string> UwpPopularPackageNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft.Paint", "Microsoft.YourPhone", "Microsoft.ZuneMusic", "Microsoft.ZuneVideo",
        "Microsoft.WindowsCamera"
    };

    private static readonly string[] YandexBlockDomains =
    {
        "yandex.com", "passport.yandex.ru", "avatars.yandex.net", "yandex.ru",
        "ya.ru", "yandex.net", "yastatic.net", "yandex.org", "yandex.com.ru",
        "yandex.net.ru", "yandex.by", "yandex.kz", "yandex.uz", "yandex.md",
        "yandex.fr", "yandex.az", "yandex.com.tr", "yandex.ro", "yandex.asia",
        "yandex.mobi", "direct.yandex.ru", "metrika.yandex.ru", "market.yandex.ru",
        "money.yandex.ru", "afisha.yandex.ru", "news.yandex.ru", "pogoda.yandex.ru",
        "tv.yandex.ru", "translate.yandex.ru", "browser.yandex.ru", "dzen.ru",
        "zen.yandex.ru", "kinopoisk.ru", "auto.ru", "rabota.ru", "cloud.yandex.ru",
        "storage.yandexcloud.net", "balance.yandex.ru", "api.browser.yandex.ru",
        "update.browser.yandex.net", "station.yandex", "metrica.yandex",
        "docs.yandex", "rentaxi.yandex", "translate-image.yandex", "music.yandex.ru",
        "disk.yandex.ru", "taxi.yandex.ru", "eda.yandex.ru", "maps.yandex.ru",
        "mail.yandex.ru"
    };

    private readonly WindowsSettingsService _service = new();
    private readonly ResourceMonitorService _resourceMonitor = new();
    private System.Windows.Threading.DispatcherTimer? _resourceMonitorTimer;
    private bool _resourceMonitorRefreshInProgress;
    private bool _resourceMonitorPaused;
    private bool? _pendingHideNonRemovableFoldersState;
    private bool _pendingWindowsUpdateDisableConfirmation;
    private bool _resourceSelectorsUpdating;
    private bool _resourceNetworkDetailsVisible;
    private ResourceNetworkAdapter? _lastResourceNetworkAdapter;
    private string _resourceExternalIp = string.Empty;
    private string? _resourceExternalIpError;
    private bool _resourceExternalIpRequestInProgress;
    private static readonly HttpClient ExternalIpHttpClient = new() { Timeout = TimeSpan.FromSeconds(3) };
    private string _resourceMonitorSection = "Cpu";
    private string _resourceGpuIds = string.Empty;
    private string _resourceNetworkIds = string.Empty;
    private string _resourceDiskIds = string.Empty;
    private readonly Dictionary<string, ResourceGraphState> _resourceGraphs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (long Received, long Sent, DateTimeOffset SampledAt)> _resourceNetworkSamples = new(StringComparer.Ordinal);

    private bool _operationInProgress;
    private bool _taskManagerRefreshInProgress;
    private bool _taskManagerSelectionUpdating;
    private System.Windows.Threading.DispatcherTimer? _taskManagerRefreshTimer;
    private readonly Dictionary<int, (TimeSpan CpuTime, DateTimeOffset SampledAt)> _taskManagerCpuSamples = new();
    private List<TaskManagerProcessView> _taskManagerLastProcesses = new();
    private readonly HashSet<string> _taskManagerExcludedNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _taskManagerFriendlyNameCache = new(StringComparer.OrdinalIgnoreCase);
    private int _taskManagerNameDisplayMode = 1;
    private bool _taskManagerOnlyMb;
    private double _resourceMonitorIntervalMs = 1000;
    private bool _isLoadingTaskManagerSettings;
    private bool _taskManagerPaused;
    private bool _taskManagerTopmost;
    private List<TaskManagerProcessView>? _pendingTaskManagerTerminations;
    private string TaskManagerExclusionsFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Assistant", "task-manager-exclusions.txt");
    private string TaskManagerSettingsFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Assistant", "task-manager-settings.txt");
    private System.Windows.Threading.DispatcherTimer? _shutdownCountdownTimer;
    private DateTimeOffset _shutdownDeadline;
    private bool _shutdownIsRestart;
    private bool _shutdownOperationBusy;
    private readonly Dictionary<string, FrameworkElement> _categoryPages = new(StringComparer.Ordinal)
    {
        ["Explorer"] = null!, ["Update"] = null!, ["System"] = null!, ["Personalization"] = null!,
        ["Uwp"] = null!, ["Advanced"] = null!, ["Components"] = null!,
        ["Performance"] = null!, ["Shutdown"] = null!, ["TaskManager"] = null!, ["WindowsInfo"] = null!
    };
    private readonly HashSet<string> _removedUwpPackages = new(StringComparer.OrdinalIgnoreCase);
    private string RemovedPackagesFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Assistant", "removed-uwp-packages.txt");
    private string ShutdownScheduleFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Assistant", "shutdown-schedule.txt");

    public WindowsSettingsPanel()
    {
        _isLoadingTaskManagerSettings = true;
        InitializeComponent();
        LoadTaskManagerSettings();
        InitializeResourceGraphs();
        SetResourceMonitorSection("Cpu");
        _resourceMonitorTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(_resourceMonitorIntervalMs)
        };
        _resourceMonitorTimer.Tick += async (_, _) => await RefreshResourceMonitorAsync();
        Unloaded += (_, _) => _resourceMonitorTimer?.Stop();
        _taskManagerRefreshTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _taskManagerRefreshTimer.Tick += async (_, _) => await RefreshTaskManagerProcessesAsync();
        _categoryPages["Explorer"] = ExplorerPage;
        _categoryPages["Update"] = UpdatePage;
        _categoryPages["System"] = SystemPage;
        _categoryPages["Personalization"] = PersonalizationPage;
        _categoryPages["Uwp"] = UwpPage;
        _categoryPages["Advanced"] = AdvancedPage;
        _categoryPages["Components"] = ComponentsPage;
        _categoryPages["Performance"] = PerformancePage;
        _categoryPages["Shutdown"] = ShutdownPage;
        _categoryPages["TaskManager"] = TaskManagerPage;
        _categoryPages["WindowsInfo"] = WindowsInfoPage;
        ShowCategory("System");
        Loaded += (_, _) =>
        {
            // Keep startup limited to local, inexpensive state restoration.
            // Each category loads its own Windows state when the user opens it.
            LoadRemovedUwpPackages();
            LoadTaskManagerProcessExclusions();
            RestoreShutdownScheduleState();
        };
    }

    private async Task RefreshWindowsUpdateStateAsync()
    {
        var cacheSizeTask = RefreshWindowsUpdateCacheSizeAsync();
        DisableWindowsUpdateToggle.IsEnabled = false;
        DisableDriverUpdatesToggle.IsEnabled = false;
        DisableReservedStorageToggle.IsEnabled = false;
        PauseWindowsUpdateButton.IsEnabled = false;
        RestoreWindowsUpdatePauseButton.IsEnabled = false;
        WindowsUpdatePauseStatusText.Text = "Читаем срок приостановки обновлений...";
        TargetWindowsVersionCombo.IsEnabled = false;
        ApplyTargetWindowsVersionButton.IsEnabled = false;
        ClearTargetWindowsVersionButton.IsEnabled = false;
        DisableWindowsUpdateToggle.IsChecked = null;
        DisableDriverUpdatesToggle.IsChecked = null;
        DisableReservedStorageToggle.IsChecked = null;

        try
        {
            var state = await _service.ReadWindowsUpdateSnapshotAsync();
            var pauseState = await _service.ReadWindowsUpdatePauseStateAsync();
            DisableWindowsUpdateToggle.IsChecked = state.UpdateDisabled;
            DisableDriverUpdatesToggle.IsChecked = state.DriverUpdatesDisabled;
            DisableReservedStorageToggle.IsChecked = state.ReservedStorageDisabled;
            DisableWindowsUpdateToggle.IsEnabled = !_operationInProgress && !state.UpdateServicePending;
            DisableDriverUpdatesToggle.IsEnabled = !_operationInProgress;
            DisableReservedStorageToggle.IsEnabled = !_operationInProgress;
            PauseWindowsUpdateButton.IsEnabled = !_operationInProgress && !pauseState.HasBackup;
            RestoreWindowsUpdatePauseButton.IsEnabled = !_operationInProgress && pauseState.HasBackup;
            WindowsUpdatePauseStatusText.Text = pauseState.PauseUntil is { } pauseUntil && pauseUntil > DateTimeOffset.UtcNow
                ? pauseState.HasBackup
                    ? "Обновления приостановлены до " + pauseUntil.ToLocalTime().ToString("dd.MM.yyyy HH:mm") + "; исходные параметры сохранены."
                    : "Обновления уже приостановлены до " + pauseUntil.ToLocalTime().ToString("dd.MM.yyyy HH:mm") + ". Можно обновить срок до 01.01.2077 с резервным копированием текущих значений."
                : pauseState.HasBackup
                    ? "Период приостановки завершён или не подтверждён; можно восстановить исходные параметры."
                    : "Обновления не приостановлены.";
            TargetWindowsVersionCombo.IsEnabled = !_operationInProgress;
            ApplyTargetWindowsVersionButton.IsEnabled = !_operationInProgress;
            ClearTargetWindowsVersionButton.IsEnabled = !_operationInProgress;
            var serviceStatus = state.UpdateServicePending
                ? state.UpdateServiceState switch
                {
                    "Start Pending" => "Служба Windows Update запускается; дождитесь завершения перехода.",
                    "Stop Pending" => "Служба Windows Update останавливается; дождитесь завершения перехода.",
                    "Continue Pending" => "Служба Windows Update возобновляет работу.",
                    "Pause Pending" => "Служба Windows Update приостанавливается.",
                    _ => "Служба Windows Update выполняет переход состояния."
                }
                : state.UpdateServiceState switch
                {
                    "Running" => state.UpdateDisabled
                        ? "Служба запущена, но её автоматический запуск отключён."
                        : "Служба Windows Update запущена.",
                    "Stopped" => state.UpdateDisabled
                        ? "Служба Windows Update остановлена и отключена."
                        : "Служба Windows Update остановлена.",
                    "Paused" => "Служба Windows Update приостановлена.",
                    _ => "Состояние службы Windows Update: " + state.UpdateServiceState
                };
            var targetStatus = string.IsNullOrWhiteSpace(state.TargetReleaseVersion)
                ? "Целевой выпуск не задан."
                : "Ограничение включено: Windows " + state.TargetReleaseVersion;
            UpdateVersionStatusText.Text = serviceStatus + " " + targetStatus;

            TargetWindowsVersionCombo.SelectedIndex = -1;
            if (!string.IsNullOrWhiteSpace(state.TargetReleaseVersion))
            {
                var matchedTarget = false;
                foreach (ComboBoxItem item in TargetWindowsVersionCombo.Items)
                {
                    if (string.Equals(item.Tag?.ToString(), state.TargetReleaseVersion, StringComparison.OrdinalIgnoreCase))
                    {
                        TargetWindowsVersionCombo.SelectedItem = item;
                        matchedTarget = true;
                        break;
                    }
                }

                if (!matchedTarget)
                    UpdateVersionStatusText.Text += " Установлен нестандартный целевой выпуск; он показан выше, но отсутствует в списке.";
            }
            else
            {
                TargetWindowsVersionCombo.SelectedIndex = 0;
            }

        }
        catch (Exception exception)
        {
            UpdateVersionStatusText.Text = "Не удалось достоверно прочитать параметры Windows Update: " + exception.Message;
            DisableWindowsUpdateToggle.IsChecked = null;
            DisableDriverUpdatesToggle.IsChecked = null;
            DisableReservedStorageToggle.IsChecked = null;
            PauseWindowsUpdateButton.IsEnabled = false;
            RestoreWindowsUpdatePauseButton.IsEnabled = false;
            WindowsUpdatePauseStatusText.Text = "Не удалось прочитать состояние приостановки.";
            TargetWindowsVersionCombo.SelectedIndex = -1;
            TargetWindowsVersionCombo.IsEnabled = false;
            ApplyTargetWindowsVersionButton.IsEnabled = false;
            ClearTargetWindowsVersionButton.IsEnabled = false;
        }

        await cacheSizeTask;
    }

    private async Task RefreshWindowsUpdateCacheSizeAsync()
    {
        UpdateCacheSizeText.Text = "Размер кэша: подсчёт...";
        try
        {
            var cacheSize = await _service.GetWindowsUpdateCacheSizeAsync();
            UpdateCacheSizeText.Text = "Размер кэша: " + FormatDirectorySize(cacheSize);
        }
        catch (Exception exception)
        {
            UpdateCacheSizeText.Text = "Размер кэша недоступен: " + exception.Message;
        }
    }

    private static string FormatDirectorySize(DirectorySizeSnapshot snapshot) =>
        snapshot.SkippedEntries > 0
            ? "≈" + FormatBytes(snapshot.Bytes) + " (частичный подсчёт; пропущено недоступных объектов: " +
              snapshot.SkippedEntries.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")"
            : FormatBytes(snapshot.Bytes);

    private static string FormatBytes(long bytes)
    {
        string[] units = ["Б", "КБ", "МБ", "ГБ"];
        double value = Math.Max(0, bytes);
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return value.ToString("0.##", System.Globalization.CultureInfo.GetCultureInfo("ru-RU")) + " " + units[unit];
    }

    private async void WindowsUpdateToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton toggle || !toggle.IsEnabled ||
            toggle.Tag is not string setting || _operationInProgress)
            return;

        if (setting == "UpdateDisabled")
        {
            try
            {
                var state = await _service.ReadWindowsUpdateSnapshotAsync();
                var desired = toggle.IsChecked == true;
                if (desired == state.UpdateDisabled)
                {
                    toggle.IsChecked = state.UpdateDisabled;
                    return;
                }
                if (desired)
                {
                    toggle.IsChecked = state.UpdateDisabled;
                    _pendingWindowsUpdateDisableConfirmation = true;
                    WindowsUpdateDisableConfirmationPanel.Visibility = Visibility.Visible;
                    return;
                }
            }
            catch (Exception exception)
            {
                WindowsSettingsStatusText.Text = "Не удалось проверить состояние Windows Update: " + exception.Message;
                await RefreshWindowsUpdateStateAsync();
                return;
            }
        }

        await ApplyWindowsUpdateToggleAsync(setting, toggle.IsChecked == true);
    }

    private void CancelWindowsUpdateDisable_Click(object sender, RoutedEventArgs e)
    {
        _pendingWindowsUpdateDisableConfirmation = false;
        WindowsUpdateDisableConfirmationPanel.Visibility = Visibility.Collapsed;
        _ = RefreshWindowsUpdateStateAsync();
    }

    private async void ConfirmWindowsUpdateDisable_Click(object sender, RoutedEventArgs e)
    {
        if (!_pendingWindowsUpdateDisableConfirmation || _operationInProgress)
            return;
        _pendingWindowsUpdateDisableConfirmation = false;
        WindowsUpdateDisableConfirmationPanel.Visibility = Visibility.Collapsed;
        await ApplyWindowsUpdateToggleAsync("UpdateDisabled", desired: true);
    }

    private async Task ApplyWindowsUpdateToggleAsync(string setting, bool desired)
    {
        var hadDisableBackup = setting == "UpdateDisabled" && _service.HasWindowsUpdateDisableBackup();
        var restoredOriginalRestrictions = false;
        var operationSucceeded = await RunOperationAsync(
            "Применяем настройку Windows Update...",
            async () =>
            {
                var state = await _service.ReadWindowsUpdateSnapshotAsync();
                var current = setting switch
                {
                    "UpdateDisabled" => state.UpdateDisabled,
                    "DriverUpdatesDisabled" => state.DriverUpdatesDisabled,
                    "ReservedStorageDisabled" => state.ReservedStorageDisabled,
                    _ => throw new ArgumentOutOfRangeException(nameof(setting))
                };
                if (current == desired)
                    return;

                switch (setting)
                {
                    case "UpdateDisabled":
                        await _service.SetWindowsUpdateDisabledAsync(desired);
                        break;
                    case "DriverUpdatesDisabled":
                        await _service.SetDriverUpdatesDisabledAsync(desired);
                        break;
                    case "ReservedStorageDisabled":
                        await _service.SetReservedStorageDisabledAsync(desired);
                        break;
                }

                var updated = await _service.ReadWindowsUpdateSnapshotAsync();
                var actual = setting switch
                {
                    "UpdateDisabled" => updated.UpdateDisabled,
                    "DriverUpdatesDisabled" => updated.DriverUpdatesDisabled,
                    "ReservedStorageDisabled" => updated.ReservedStorageDisabled,
                    _ => throw new ArgumentOutOfRangeException(nameof(setting))
                };
                if (setting == "UpdateDisabled" && updated.UpdateServicePending)
                    throw new InvalidOperationException("Служба Windows Update ещё меняет состояние. Дождитесь завершения перехода и повторите проверку.");
                restoredOriginalRestrictions = setting == "UpdateDisabled" && !desired &&
                    !_service.HasWindowsUpdateDisableBackup() && updated.UpdateDisabled;
                if (actual != desired && !restoredOriginalRestrictions)
                    throw new InvalidOperationException("Windows не подтвердила ожидаемое состояние параметра Windows Update.");
            },
            false);

        await RefreshWindowsUpdateStateAsync();
        if (restoredOriginalRestrictions)
            WindowsSettingsStatusText.Text = hadDisableBackup
                ? "Исходные параметры Windows Update восстановлены. Ограничения, которые существовали до изменения Assistant, сохранены."
                : "Служба wuauserv запущена, но внешние политики Windows Update продолжают ограничивать обновления. Assistant не удалял их без резервной копии.";
        else if (!operationSucceeded)
            WindowsSettingsStatusText.Text = "Настройка Windows Update не подтверждена. Интерфейс обновлён по фактическому состоянию.";
    }

    private async Task<WindowsUpdateSnapshot?> ReadWindowsUpdateStateAsync()
    {
        try { return await _service.ReadWindowsUpdateSnapshotAsync(); }
        catch (Exception exception)
        {
            UpdateVersionStatusText.Text = "Не удалось определить состояние: " + exception.Message;
            return null;
        }
    }

    private async void PauseWindowsUpdate_Click(object sender, RoutedEventArgs e)
    {
        var paused = await RunOperationAsync("Приостанавливаем обновления Windows до 01.01.2077...", _service.PauseWindowsUpdateAsync, false);
        if (paused)
        {
            var state = await _service.ReadWindowsUpdatePauseStateAsync();
            WindowsSettingsStatusText.Text = state.PauseUntil is { } until && until > DateTimeOffset.UtcNow
                ? "Windows Update приостановлена до " + until.ToLocalTime().ToString("dd.MM.yyyy HH:mm") + "."
                : "Windows не подтвердила срок приостановки обновлений.";
        }
        await RefreshWindowsUpdateStateAsync();
    }

    private async void RestoreWindowsUpdatePause_Click(object sender, RoutedEventArgs e)
    {
        var restored = await RunOperationAsync("Восстанавливаем прежние параметры Windows Update...", _service.RestoreWindowsUpdatePauseAsync, false);
        if (restored)
            WindowsSettingsStatusText.Text = "Исходные параметры приостановки Windows Update восстановлены.";
        await RefreshWindowsUpdateStateAsync();
    }

    private async void ClearUpdateCache_Click(object sender, RoutedEventArgs e)
    {
        var cleared = await RunOperationAsync("Очищаем кэш загрузок Windows Update...", _service.ClearWindowsUpdateCacheAsync, false);
        if (cleared)
            UpdateVersionStatusText.Text = "Кэш загрузок очищен. Уже установленные обновления не затрагиваются.";
        await RefreshWindowsUpdateStateAsync();
    }

    private async void ClearTargetWindowsVersion_Click(object sender, RoutedEventArgs e)
    {
        var cleared = await RunOperationAsync("Снимаем ограничение целевого выпуска Windows...", _service.ClearTargetReleaseVersionAsync, false);
        if (cleared)
        {
            var state = await ReadWindowsUpdateStateAsync();
            if (state is null)
                WindowsSettingsStatusText.Text = "Не удалось проверить состояние политики целевого выпуска после снятия ограничения.";
            else if (state.TargetReleaseVersion is null)
                UpdateVersionStatusText.Text = "Ограничение целевого выпуска снято; состояние политики проверено.";
            else
                UpdateVersionStatusText.Text = "Исходная политика целевого выпуска восстановлена: Windows " +
                    state.TargetReleaseVersion + ". Новое ограничение Assistant снято и проверено.";
        }
        await RefreshWindowsUpdateStateAsync();
    }

    private async void ApplyTargetWindowsVersion_Click(object sender, RoutedEventArgs e)
    {
        if (TargetWindowsVersionCombo.SelectedItem is not ComboBoxItem selected || selected.Tag is not string version)
            return;

        var applied = await RunOperationAsync("Устанавливаем целевой выпуск Windows " + version + "...",
            () => _service.SetTargetReleaseVersionAsync(version), false);
        if (applied)
        {
            var state = await ReadWindowsUpdateStateAsync();
            if (string.Equals(state?.TargetReleaseVersion, version, StringComparison.OrdinalIgnoreCase))
                UpdateVersionStatusText.Text = "Целевой выпуск Windows " + version + " задан и проверен. Ограничение не откатывает уже установленную версию.";
            else
                WindowsSettingsStatusText.Text = "Windows не подтвердила целевой выпуск " + version + ".";
        }
        await RefreshWindowsUpdateStateAsync();
    }

    private string BuildPcInformationReport()
    {
        var lines = new List<string>
        {
            "Assistant — отчёт о системе",
            "Дата: " + DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"),
            "Windows: " + WindowsProductValue.Text,
            "Редакция: " + WindowsEditionValue.Text,
            "Версия: " + WindowsVersionValue.Text,
            "Сборка: " + WindowsBuildValue.Text,
            "Архитектура: " + WindowsArchitectureValue.Text,
            "Дата установки: " + WindowsInstallDateValue.Text,
            string.Empty,
            "ХАРАКТЕРИСТИКИ ОБОРУДОВАНИЯ"
        };
        if (WindowsEnvironmentInfoItems.ItemsSource is IEnumerable<PcInfoEntry> environmentEntries)
        {
            lines.Add("РЕГИОН И БЕЗОПАСНОСТЬ WINDOWS");
            foreach (var entry in environmentEntries)
            {
                lines.Add(entry.Title + ":");
                lines.Add(entry.Value);
                lines.Add(string.Empty);
            }
        }
        if (PcHardwareInfoItems.ItemsSource is IEnumerable<PcInfoEntry> hardwareEntries)
        {
            foreach (var entry in hardwareEntries)
            {
                lines.Add(entry.Title + ":");
                lines.Add(entry.Value);
                lines.Add(string.Empty);
            }
        }
        return string.Join(Environment.NewLine, lines);
    }

    private void CopyPcInformation_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var report = BuildPcInformationReport();
            if (string.IsNullOrWhiteSpace(report))
                throw new InvalidOperationException("Сведения ещё не загружены.");
            Clipboard.SetText(report);
            PcHardwareInfoStatusText.Text = "Отчёт о Windows и оборудовании скопирован в буфер обмена.";
        }
        catch (Exception exception)
        {
            PcHardwareInfoStatusText.Text = "Не удалось скопировать сведения: " + exception.Message;
        }
    }

    private void SavePcInformation_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Сохранить сведения о компьютере",
                Filter = "Текстовый файл (*.txt)|*.txt",
                FileName = "Assistant-PC-info.txt",
                AddExtension = true,
                DefaultExt = ".txt"
            };
            var owner = Window.GetWindow(this);
            var accepted = owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner);
            if (accepted != true)
                return;
            File.WriteAllText(dialog.FileName, BuildPcInformationReport(), new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            PcHardwareInfoStatusText.Text = "Отчёт сохранён: " + dialog.FileName;
        }
        catch (Exception exception)
        {
            PcHardwareInfoStatusText.Text = "Не удалось сохранить отчёт: " + exception.Message;
        }
    }

    private async Task RefreshWindowsEnvironmentInfoAsync()
    {
        WindowsEnvironmentInfoStatusText.Text = "Считываем региональные параметры и состояние защиты...";
        WindowsEnvironmentInfoItems.ItemsSource = null;
        try
        {
            WindowsEnvironmentInfoItems.ItemsSource = await _service.ReadWindowsEnvironmentInfoAsync();
            WindowsEnvironmentInfoStatusText.Text = "Сведения о защите читаются из реестра и WMI. При использовании стороннего антивируса часть полей Defender может быть недоступна.";
        }
        catch (Exception exception)
        {
            WindowsEnvironmentInfoStatusText.Text = "Не удалось получить сведения о среде Windows: " + exception.Message;
        }
    }

    private async Task RefreshWindowsInfoAsync()
    {
        RefreshWindowsInfo();
        await RefreshWindowsEnvironmentInfoAsync();
        PcHardwareInfoStatusText.Text = "Считываем характеристики оборудования...";
        PcHardwareInfoItems.ItemsSource = null;
        try
        {
            PcHardwareInfoItems.ItemsSource = await _service.ReadPcHardwareInfoAsync();
            PcHardwareInfoStatusText.Text = "Данные получены через WMI и реестр драйверов. Отдельные устройства показаны раздельно; при отсутствии данных источника поля отмечены отдельно.";
        }
        catch (Exception exception)
        {
            PcHardwareInfoStatusText.Text = "Не удалось получить характеристики оборудования: " + exception.Message;
        }
    }

    private void RefreshWindowsInfo()
    {
        try
        {
            var info = _service.ReadWindowsInfo();
            WindowsProductValue.Text = info.ProductName;
            WindowsEditionValue.Text = info.Edition;
            WindowsVersionValue.Text = info.DisplayVersion;
            WindowsBuildValue.Text = info.Build;
            WindowsArchitectureValue.Text = info.Architecture;
            WindowsInstallDateValue.Text = info.InstallDate;
        }
        catch (Exception exception)
        {
            WindowsProductValue.Text = "Недоступно";
            WindowsEditionValue.Text = "Недоступно";
            WindowsVersionValue.Text = "Недоступно";
            WindowsBuildValue.Text = "Недоступно";
            WindowsArchitectureValue.Text = "Недоступно";
            WindowsInstallDateValue.Text = "Недоступно";
            WindowsSettingsStatusText.Text = "Ошибка чтения сведений о Windows: " + exception.Message;
        }
    }


    private async Task RefreshMaintenanceSizesAsync()
    {
        PipCacheSizeText.Text = "Размер кэша: рассчитывается...";
        ThumbnailCacheSizeText.Text = "Размер кэша: рассчитывается...";
        RecycleBinSizeText.Text = "Занятое место: рассчитывается...";

        // Start independent size queries together so one slow source does not block the others.
        var pipSizeTask = _service.GetPipCacheSizeAsync();
        var thumbnailSizeTask = _service.GetThumbnailCacheSizeAsync();
        var recycleBinSizeTask = _service.GetRecycleBinSizeAsync();

        async Task UpdateDirectorySizeAsync(Task<DirectorySizeSnapshot> sizeTask, Action<string> update)
        {
            try
            {
                update("Размер кэша: " + FormatDirectorySize(await sizeTask));
            }
            catch (Exception exception)
            {
                update("Размер кэша: недоступен — " + exception.Message);
            }
        }

        async Task UpdateRecycleBinSizeAsync()
        {
            try
            {
                RecycleBinSizeText.Text = "Занятое место: " + FormatBytes(await recycleBinSizeTask);
            }
            catch (Exception exception)
            {
                RecycleBinSizeText.Text = "Занятое место: недоступно — " + exception.Message;
            }
        }

        // Each result is rendered as soon as its own scan completes.
        await Task.WhenAll(
            UpdateDirectorySizeAsync(pipSizeTask, value => PipCacheSizeText.Text = value),
            UpdateDirectorySizeAsync(thumbnailSizeTask, value => ThumbnailCacheSizeText.Text = value),
            UpdateRecycleBinSizeAsync());
    }

    private async void CleanPipCache_Click(object sender, RoutedEventArgs e)
    {
        var completed = await RunOperationAsync("Очищаем кэш pip текущего пользователя...", _service.CleanPipCacheAsync, false);
        if (completed)
        {
            MaintenanceStatusText.Text = "Кэш pip очищен.";
            await RefreshMaintenanceSizesAsync();
        }
    }

    private async void CleanThumbnailCache_Click(object sender, RoutedEventArgs e)
    {
        var completed = await RunOperationAsync("Очищаем кэш миниатюр Проводника...", _service.CleanThumbnailCacheAsync, false);
        if (completed)
        {
            MaintenanceStatusText.Text = "Очистка кэша миниатюр завершена. Файлы, занятые Windows, будут перечислены в сообщении операции.";
            await RefreshMaintenanceSizesAsync();
        }
    }

    private void ShowRecycleBinConfirm_Click(object sender, RoutedEventArgs e)
    {
        RecycleBinConfirmPanel.Visibility = Visibility.Visible;
        ShowRecycleBinConfirmButton.IsEnabled = false;
    }

    private void CancelEmptyRecycleBin_Click(object sender, RoutedEventArgs e)
    {
        RecycleBinConfirmPanel.Visibility = Visibility.Collapsed;
        ShowRecycleBinConfirmButton.IsEnabled = true;
    }

    private async void ConfirmEmptyRecycleBin_Click(object sender, RoutedEventArgs e)
    {
        RecycleBinConfirmPanel.Visibility = Visibility.Collapsed;
        ShowRecycleBinConfirmButton.IsEnabled = false;
        var completed = await RunOperationAsync("Очищаем корзину Windows...", _service.EmptyRecycleBinAsync, false);
        MaintenanceStatusText.Text = completed ? "Корзина Windows очищена." : "Очистка корзины не подтверждена.";
        ShowRecycleBinConfirmButton.IsEnabled = true;
        await RefreshMaintenanceSizesAsync();
    }

    private async void CreateBatteryReport_Click(object sender, RoutedEventArgs e)
    {
        BatteryReportStatusText.Text = "Формируем отчёт...";
        var completed = await RunOperationAsync("Создаём отчёт о батарее через powercfg...", async () =>
        {
            var reportPath = await _service.CreateBatteryReportAsync();
            BatteryReportStatusText.Text = "Отчёт создан: " + reportPath;
            Process.Start(new ProcessStartInfo(reportPath) { UseShellExecute = true });
        }, false);
        if (!completed)
            BatteryReportStatusText.Text = "Не удалось создать или открыть отчёт. Подробности указаны в статусе операции.";
    }


    private async Task RefreshHiddenDrivesAsync()
    {
        HiddenDriveLettersInput.IsEnabled = false;
        DriveMaskStatusText.Text = "Читаем пользовательскую политику NoDrives...";
        try
        {
            var letters = await _service.ReadHiddenDriveLettersAsync();
            HiddenDriveLettersInput.Text = letters;
            DriveMaskStatusText.Text = string.IsNullOrEmpty(letters)
                ? "Скрытые диски не настроены."
                : "Скрыты в Проводнике: " + string.Join(", ", letters.ToCharArray()) + ". Диски остаются доступными по прямому пути.";
        }
        catch (Exception exception)
        {
            HiddenDriveLettersInput.Clear();
            DriveMaskStatusText.Text = "Не удалось прочитать состояние: " + exception.Message;
        }
        finally
        {
            HiddenDriveLettersInput.IsEnabled = !_operationInProgress;
        }
    }

    private async void ApplyHiddenDrives_Click(object sender, RoutedEventArgs e)
    {
        var letters = HiddenDriveLettersInput.Text;
        var completed = await RunOperationAsync("Применяем список скрытых дисков...", async () =>
        {
            await _service.SetHiddenDriveLettersAsync(letters);
            var actual = await _service.ReadHiddenDriveLettersAsync();
            var expected = new string(letters.Where(char.IsLetter).Select(char.ToUpperInvariant).Distinct().OrderBy(ch => ch).ToArray());
            if (!string.Equals(actual, expected, StringComparison.Ordinal))
                throw new InvalidOperationException("Windows сохранила другой набор скрытых дисков.");
        }, false);
        if (completed)
            DriveMaskStatusText.Text = "Политика проверена. Для обновления отображения может потребоваться перезапустить Проводник или выйти из системы.";
        await RefreshHiddenDrivesAsync();
    }

    private async void RestoreHiddenDrives_Click(object sender, RoutedEventArgs e)
    {
        var completed = await RunOperationAsync("Снимаем ограничение отображения дисков...", async () =>
        {
            await _service.SetHiddenDriveLettersAsync(string.Empty);
            if (!string.IsNullOrEmpty(await _service.ReadHiddenDriveLettersAsync()))
                throw new InvalidOperationException("Windows не подтвердила восстановление отображения дисков.");
        }, false);
        if (completed)
            DriveMaskStatusText.Text = "Ограничение снято. Для обновления отображения может потребоваться перезапустить Проводник или выйти из системы.";
        await RefreshHiddenDrivesAsync();
    }


    private async Task RefreshBlockedProcessesAsync()
    {
        BlockedProcessInput.IsEnabled = false;
        BlockedProcessesStatusText.Text = "Читаем собственные правила Assistant...";
        try
        {
            var processes = await _service.ReadAssistantBlockedProcessesAsync();
            BlockedProcessInput.Text = string.Join(Environment.NewLine, processes);
            BlockedProcessesStatusText.Text = processes.Count == 0
                ? "Собственные ограничения Assistant не настроены."
                : "Ограничено запусков: " + processes.Count + ". " + string.Join(", ", processes);
        }
        catch (Exception exception)
        {
            BlockedProcessInput.Clear();
            BlockedProcessesStatusText.Text = "Не удалось прочитать правила: " + exception.Message;
        }
        finally
        {
            BlockedProcessInput.IsEnabled = !_operationInProgress;
        }
    }

    private void LoadYandexBlockedProcesses_Click(object sender, RoutedEventArgs e)
    {
        BlockedProcessInput.Text = "yandex.exe, browser.exe, yandex_music.exe, YandexWorking.exe, yndxstp.exe";
        BlockedProcessesStatusText.Text = "Загружен исходный список процессов Яндекса. Нажмите «Применить список» для применения.";
    }

    private async void ApplyBlockedProcesses_Click(object sender, RoutedEventArgs e)
    {
        var input = BlockedProcessInput.Text;
        var completed = await RunOperationAsync("Применяем список блокировки запуска приложений...", async () =>
        {
            await _service.SetAssistantBlockedProcessesAsync(input);
            var actual = await _service.ReadAssistantBlockedProcessesAsync();
            var expected = System.Text.RegularExpressions.Regex.Split(input ?? string.Empty, @"[,;\s]+")
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value.Trim().ToLowerInvariant()).Distinct().OrderBy(value => value, StringComparer.Ordinal).ToArray();
            if (!actual.OrderBy(value => value, StringComparer.Ordinal).SequenceEqual(expected, StringComparer.Ordinal))
                throw new InvalidOperationException("Windows не подтвердила полный список ограничений.");
        }, false);
        if (completed)
            BlockedProcessesStatusText.Text = "Список сохранён и перечитан из реестра. Правило применяется к запуску через оболочку Windows.";
        await RefreshBlockedProcessesAsync();
    }

    private async void ClearBlockedProcesses_Click(object sender, RoutedEventArgs e)
    {
        var completed = await RunOperationAsync("Снимаем собственные ограничения запуска приложений...", async () =>
        {
            await _service.SetAssistantBlockedProcessesAsync(string.Empty);
            if ((await _service.ReadAssistantBlockedProcessesAsync()).Count != 0)
                throw new InvalidOperationException("Собственные записи Assistant остались в реестре.");
        }, false);
        if (completed)
            BlockedProcessesStatusText.Text = "Собственные ограничения Assistant сняты. Чужие правила не изменялись.";
        await RefreshBlockedProcessesAsync();
    }

    private async void RefreshWindowsInfo_Click(object sender, RoutedEventArgs e) => await RefreshWindowsInfoAsync();

    private void RefreshExplorerTweakState()
    {
        var toggles = new ToggleButton[]
        {
            ShowHiddenFilesButton, ShowFileExtensionsButton, OpenThisPcButton, HideGalleryButton,
            ShowThisPcDesktopIconButton, RemoveShortcutSuffixButton, HideFrequentFoldersButton,
            HideRecentFilesButton, UseItemCheckBoxesButton, ConfirmFileDeleteButton,
            HideNonRemovableFoldersButton
        };
        foreach (var toggle in toggles)
        {
            toggle.IsEnabled = false;
            toggle.IsChecked = null;
        }

        try
        {
            var state = _service.ReadExplorerTweakState();
            ShowHiddenFilesButton.IsChecked = state.ShowHiddenFiles;
            ShowFileExtensionsButton.IsChecked = state.ShowFileExtensions;
            OpenThisPcButton.IsChecked = state.OpenThisPc;
            HideGalleryButton.IsChecked = state.HideGallery;
            ShowThisPcDesktopIconButton.IsChecked = state.ShowThisPcDesktopIcon;
            RemoveShortcutSuffixButton.IsChecked = state.RemoveShortcutSuffix;
            HideFrequentFoldersButton.IsChecked = state.HideFrequentFolders;
            HideRecentFilesButton.IsChecked = state.HideRecentFiles;
            UseItemCheckBoxesButton.IsChecked = state.UseItemCheckBoxes;
            ConfirmFileDeleteButton.IsChecked = state.ConfirmFileDelete;
            HideNonRemovableFoldersButton.IsChecked = state.HideNonRemovableFolders;
            foreach (var toggle in toggles)
                toggle.IsEnabled = !_operationInProgress;
        }
        catch (Exception exception)
        {
            ExplorerStatusText.Text = "Не удалось прочитать параметры Проводника: " + exception.Message;
        }
    }

    private void HideNonRemovableFolders_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton button || _operationInProgress)
            return;

        try
        {
            var desired = button.IsChecked == true;
            var current = _service.ReadExplorerTweakState().HideNonRemovableFolders;
            if (desired == current)
                return;
            _pendingHideNonRemovableFoldersState = desired;
            button.IsChecked = current;
            HideNonRemovableFoldersConfirmationPanel.Visibility = Visibility.Visible;
        }
        catch (Exception exception)
        {
            ExplorerStatusText.Text = "Не удалось определить текущее состояние системных папок: " + exception.Message;
            RefreshExplorerTweakState();
        }
    }

    private void CancelHideNonRemovableFolders_Click(object sender, RoutedEventArgs e)
    {
        _pendingHideNonRemovableFoldersState = null;
        HideNonRemovableFoldersConfirmationPanel.Visibility = Visibility.Collapsed;
        RefreshExplorerTweakState();
    }

    private async void ConfirmHideNonRemovableFolders_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingHideNonRemovableFoldersState is not bool expected || _operationInProgress)
            return;
        _pendingHideNonRemovableFoldersState = null;
        HideNonRemovableFoldersConfirmationPanel.Visibility = Visibility.Collapsed;
        _operationInProgress = true;
        RefreshExplorerTweakState();
        try
        {
            await _service.SetNonRemovableFoldersHiddenAsync(expected);
            var updated = _service.ReadExplorerTweakState();
            if (updated.HideNonRemovableFolders != expected)
                throw new InvalidOperationException("Windows не подтвердила изменение видимости системных папок.");
            ExplorerStatusText.Text = expected
                ? "Встроенные папки скрыты. Резервная копия системных ключей сохранена."
                : "Исходные системные папки восстановлены из резервной копии.";
        }
        catch (Exception exception)
        {
            ExplorerStatusText.Text = "Не удалось изменить видимость системных папок: " + exception.Message;
        }
        finally
        {
            _operationInProgress = false;
            RefreshExplorerTweakState();
        }
    }

    private void ExplorerTweak_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton button || button.Tag is not string setting || _operationInProgress)
            return;

        _operationInProgress = true;
        try
        {
            var state = _service.ReadExplorerTweakState();
            var current = setting switch
            {
                "Hidden" => state.ShowHiddenFiles,
                "HideFileExt" => state.ShowFileExtensions,
                "LaunchTo" => state.OpenThisPc,
                "HideGallery" => state.HideGallery,
                "ShowThisPcDesktopIcon" => state.ShowThisPcDesktopIcon,
                "RemoveShortcutSuffix" => state.RemoveShortcutSuffix,
                "ShowFrequent" => state.HideFrequentFolders,
                "ShowRecent" => state.HideRecentFiles,
                "AutoCheckSelect" => state.UseItemCheckBoxes,
                "ConfirmFileDelete" => state.ConfirmFileDelete,
                _ => throw new ArgumentOutOfRangeException(nameof(setting))
            };

            button.IsEnabled = false;
            var expected = !current;
            _service.SetExplorerTweak(setting, expected);
            var updated = _service.ReadExplorerTweakState();
            var actual = setting switch
            {
                "Hidden" => updated.ShowHiddenFiles,
                "HideFileExt" => updated.ShowFileExtensions,
                "LaunchTo" => updated.OpenThisPc,
                "HideGallery" => updated.HideGallery,
                "ShowThisPcDesktopIcon" => updated.ShowThisPcDesktopIcon,
                "RemoveShortcutSuffix" => updated.RemoveShortcutSuffix,
                "ShowFrequent" => updated.HideFrequentFolders,
                "ShowRecent" => updated.HideRecentFiles,
                "AutoCheckSelect" => updated.UseItemCheckBoxes,
                "ConfirmFileDelete" => updated.ConfirmFileDelete,
                _ => throw new ArgumentOutOfRangeException(nameof(setting))
            };
            if (actual != expected)
                throw new InvalidOperationException("Windows не подтвердила изменение параметра. Проверьте права доступа.");
            ExplorerStatusText.Text = "Настройка применена и проверена. Для некоторых изменений может потребоваться перезапуск Проводника.";
        }
        catch (Exception exception)
        {
            ExplorerStatusText.Text = "Не удалось изменить настройку: " + exception.Message;
        }
        finally
        {
            _operationInProgress = false;
            RefreshExplorerTweakState();
        }
    }

    private void CategoryButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.Tag is string category)
            ShowCategory(category);
    }

    private void ShowCategory(string category)
    {
        if (!_categoryPages.TryGetValue(category, out var selectedPage))
            return;

        // Exactly one category page is visible at a time. Scroll only after
        // WPF has measured the newly visible page; otherwise the previous
        // page can retain the old vertical offset.
        foreach (var page in _categoryPages.Values)
            page.Visibility = Visibility.Collapsed;
        selectedPage.Visibility = Visibility.Visible;
        CategoryContentScrollViewer?.Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.Loaded,
            new Action(() => CategoryContentScrollViewer?.ScrollToTop()));

        var navigationButtons = new[]
        {
            ExplorerCategoryButton, UpdateCategoryButton, SystemCategoryButton, PersonalizationCategoryButton,
            UwpCategoryButton, AdvancedCategoryButton, ComponentsCategoryButton,
            PerformanceCategoryButton, ShutdownCategoryButton, TaskManagerCategoryButton, WindowsInfoCategoryButton
        };
        foreach (var button in navigationButtons)
        {
            var isSelected = string.Equals(button.Tag as string, category, StringComparison.Ordinal);
            button.Background = isSelected
                ? new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#241632"))
                : System.Windows.Media.Brushes.Transparent;
            button.Foreground = isSelected
                ? new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#E9D5FF"))
                : new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#BFB4C9"));
        }

        // Re-read the actual Windows values whenever a category is opened.
        // This keeps the UI synchronized with changes made outside Assistant.
        if (category == "Explorer")
        {
            RefreshExplorerTweakState();
            _ = RefreshHiddenDrivesAsync();
        }

        if (category == "Update")
            _ = RefreshWindowsUpdateStateAsync();

        if (category == "System")
        {
            _ = RefreshSnapshotAsync();
            _ = RefreshTempOccupiedSizeAsync();
            _ = RefreshAccessibilityAndPowerStateAsync();
            _ = RefreshBingAndChkdskStateAsync();
            _ = RefreshSecuritySwitchesAsync();
            _ = RefreshMaintenanceSizesAsync();
        }

        if (category == "Personalization")
        {
            _ = RefreshNewObjectNameTemplateAsync();
            _ = RefreshSelectionColorAsync();
            _ = RefreshTaskbarEndTaskAsync();
            _ = RefreshClassicContextMenuAsync();
            _ = RefreshContextMenuDelayAsync();
            _ = RefreshLockScreenBlurAsync();
            _ = RefreshTransparencyAsync();
            _ = RefreshDarkThemeAsync();
            _ = RefreshVerboseStatusAsync();
            _ = RefreshSmallTaskbarAsync();
            // BCD reads are intentionally user-initiated because they require elevation.
        }

        if (category == "Advanced")
        {
            _ = RefreshSnapshotAsync();
            _ = RefreshPagingFileStateAsync();
            _ = RefreshBlockedProcessesAsync();
            _ = RefreshLegacyBootMenuStateAsync();
            _ = RefreshEdgeUpdateStateAsync();
        }

        if (category == "Advanced")
        {
            _ = RefreshAdvancedBootOptionsStateAsync();
        }

        if (category == "Performance")
        {
            _ = RefreshPerformanceStateAsync();
            if (!_resourceMonitorPaused)
            {
                _resourceMonitorTimer?.Start();
                _ = RefreshResourceMonitorAsync();
            }
        }
        else
        {
            _resourceMonitorTimer?.Stop();
        }

        if (category == "TaskManager")
        {
            if (!_taskManagerPaused)
                _taskManagerRefreshTimer?.Start();
            _ = RefreshTaskManagerProcessesAsync();
        }
        else
        {
            _taskManagerRefreshTimer?.Stop();
        }

        if (category == "Components")
        {
            _ = RefreshWindowsComponentsAsync();
            RefreshHyperVForceState();
        }

        if (category == "WindowsInfo")
            _ = RefreshWindowsInfoAsync();


        if (category == "Uwp")
        {
            _ = RefreshUwpAppsAsync();
            _ = RefreshOneDriveStatusAsync();
        }
        if (category == "Advanced")
            RefreshHyperVForceState();
    }



    private sealed class ResourceGraphState
    {
        public required Canvas Canvas { get; init; }
        public required Polyline Line { get; init; }
        public Queue<double> Values { get; } = new();
        public double FixedMaximum { get; init; }
    }

    private void InitializeResourceGraphs()
    {
        RegisterResourceGraph("cpu-load", ResourceCpuLoadCanvas, ResourceCpuLoadLine, 100);
        RegisterResourceGraph("cpu-clock", ResourceCpuClockCanvas, ResourceCpuClockLine, 0);
        RegisterResourceGraph("cpu-temperature", ResourceCpuTemperatureCanvas, ResourceCpuTemperatureLine, 110);
        RegisterResourceGraph("cpu-power", ResourceCpuPowerCanvas, ResourceCpuPowerLine, 0);
        RegisterResourceGraph("gpu-load", ResourceGpuLoadCanvas, ResourceGpuLoadLine, 100);
        RegisterResourceGraph("gpu-memory", ResourceGpuMemoryCanvas, ResourceGpuMemoryLine, 100);
        RegisterResourceGraph("gpu-temperature", ResourceGpuTemperatureCanvas, ResourceGpuTemperatureLine, 110);
        RegisterResourceGraph("gpu-power", ResourceGpuPowerCanvas, ResourceGpuPowerLine, 0);
        RegisterResourceGraph("gpu-clock", ResourceGpuClockCanvas, ResourceGpuClockLine, 0);
        RegisterResourceGraph("gpu-encoder", ResourceGpuEncoderCanvas, ResourceGpuEncoderLine, 100);
        RegisterResourceGraph("ram", ResourceRamCanvas, ResourceRamLine, 100);
        RegisterResourceGraph("network-download", ResourceNetworkDownloadCanvas, ResourceNetworkDownloadLine, 0);
        RegisterResourceGraph("network-upload", ResourceNetworkUploadCanvas, ResourceNetworkUploadLine, 0);
        RegisterResourceGraph("disk-active", ResourceDiskActiveCanvas, ResourceDiskActiveLine, 100);
        RegisterResourceGraph("disk-read", ResourceDiskReadCanvas, ResourceDiskReadLine, 0);
        RegisterResourceGraph("disk-write", ResourceDiskWriteCanvas, ResourceDiskWriteLine, 0);
        RegisterResourceGraph("disk-temperature", ResourceDiskTemperatureCanvas, ResourceDiskTemperatureLine, 110);
    }

    private void RegisterResourceGraph(string key, Canvas canvas, Polyline line, double fixedMaximum)
    {
        var state = new ResourceGraphState { Canvas = canvas, Line = line, FixedMaximum = fixedMaximum };
        _resourceGraphs[key] = state;
        canvas.SizeChanged += (_, _) => RenderResourceGraph(state);
    }

    private void SetResourceMonitorSection(string section)
    {
        _resourceMonitorSection = section;
        ResourceCpuPanel.Visibility = section == "Cpu" ? Visibility.Visible : Visibility.Collapsed;
        ResourceGpuPanel.Visibility = section == "Gpu" ? Visibility.Visible : Visibility.Collapsed;
        ResourceRamPanel.Visibility = section == "Ram" ? Visibility.Visible : Visibility.Collapsed;
        ResourceNetworkPanel.Visibility = section == "Network" ? Visibility.Visible : Visibility.Collapsed;
        ResourceDiskPanel.Visibility = section == "Disk" ? Visibility.Visible : Visibility.Collapsed;

        foreach (var button in ResourceMonitorSectionButtons.Children.OfType<Button>())
        {
            var selected = string.Equals(button.Tag as string, section, StringComparison.Ordinal);
            button.Background = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(selected ? "#352044" : "#171020"));
            button.Foreground = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(selected ? "#E9D5FF" : "#BFB4C9"));
        }

        Dispatcher.BeginInvoke(new Action(() =>
        {
            foreach (var graph in _resourceGraphs.Values)
                RenderResourceGraph(graph);
        }), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void ResourceCpuViewCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ResourceCpuLoadCanvas is null || ResourceCpuThreadsList is null ||
            ResourceCpuThreadsUnavailableText is null || ResourceCpuViewCombo is null)
            return;

        var viewTag = (ResourceCpuViewCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
        var showCpuDetails = viewTag is "Threads" or "PhysicalCores";
        ResourceCpuLoadCanvas.Visibility = showCpuDetails ? Visibility.Collapsed : Visibility.Visible;
        ResourceCpuThreadsList.Visibility = showCpuDetails ? Visibility.Visible : Visibility.Collapsed;
        ResourceCpuThreadsUnavailableText.Visibility = showCpuDetails && ResourceCpuThreadsList.Items.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void ResourceMonitorPause_Click(object sender, RoutedEventArgs e)
    {
        _resourceMonitorPaused = !_resourceMonitorPaused;
        ResourceMonitorPauseButton.Content = _resourceMonitorPaused ? "Продолжить" : "Пауза";
        if (_resourceMonitorPaused)
        {
            _resourceMonitorTimer?.Stop();
            ResourceMonitorStatusText.Text = "Мониторинг приостановлен. Последние значения сохранены на экране.";
        }
        else if (PerformancePage.Visibility == Visibility.Visible)
        {
            _resourceMonitorTimer?.Start();
            _ = RefreshResourceMonitorAsync();
        }
    }

    private void ResourceMonitorSection_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button button && button.Tag is string section)
            SetResourceMonitorSection(section);
    }

    private async Task RefreshResourceMonitorAsync()
    {
        if (_resourceMonitorRefreshInProgress || !IsLoaded)
            return;

        _resourceMonitorRefreshInProgress = true;
        try
        {
            var snapshot = await _resourceMonitor.ReadSnapshotAsync();
            RefreshResourceSelectors(snapshot);

            var gpuId = ResourceGpuCombo.SelectedValue as string;
            var gpu = snapshot.Gpus.FirstOrDefault(item => item.Id == gpuId) ?? snapshot.Gpus.FirstOrDefault();
            var networkId = ResourceNetworkCombo.SelectedValue as string ?? "*";
            var network = snapshot.NetworkAdapters.FirstOrDefault(item => item.Id == networkId)
                ?? snapshot.NetworkAdapters.FirstOrDefault();
            var diskId = ResourceDiskCombo.SelectedValue as string ?? "_Total";
            var disk = snapshot.Disks.FirstOrDefault(item => item.Id == diskId)
                ?? snapshot.Disks.FirstOrDefault();

            ResourceCpuNameText.Text = snapshot.CpuName;
            ResourceCpuLoadValue.Text = FormatResourcePercent(snapshot.CpuLoadPercent);
            var cpuViewTag = (ResourceCpuViewCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Total";
            IReadOnlyList<ResourceCpuThreadSnapshot> cpuDetailItems = cpuViewTag switch
            {
                "PhysicalCores" => snapshot.CpuPhysicalCores,
                "Threads" => snapshot.CpuThreads,
                _ => Array.Empty<ResourceCpuThreadSnapshot>()
            };
            ResourceCpuThreadsList.ItemsSource = cpuDetailItems;
            var showCpuDetails = cpuViewTag is "PhysicalCores" or "Threads";
            ResourceCpuThreadsUnavailableText.Text = cpuViewTag == "PhysicalCores"
                ? "Датчики не предоставляют достоверную загрузку физических ядер на этом процессоре."
                : "Данные о логических потоках CPU недоступны.";
            ResourceCpuThreadsUnavailableText.Visibility = showCpuDetails && cpuDetailItems.Count == 0
                ? Visibility.Visible
                : Visibility.Collapsed;
            ResourceCpuClockValue.Text = snapshot.CpuClockMhz is double clock ? FormatResourceClock(clock) : "н/д";
            ResourceCpuTemperatureValue.Text = snapshot.CpuTemperatureC is double cpuTemp ? $"{cpuTemp:0} °C" : "н/д";
            ResourceCpuPowerValue.Text = snapshot.CpuPowerWatts is double cpuPower ? $"{cpuPower:0.0} Вт" : "н/д";
            var uptime = snapshot.SystemUptime;
            ResourceCpuSystemInfoText.Text =
                $"Процессов: {snapshot.ProcessCount?.ToString(System.Globalization.CultureInfo.CurrentCulture) ?? "н/д"} · " +
                $"Время работы: {(int)uptime.TotalDays}:{uptime.Hours:D2}:{uptime.Minutes:D2}:{uptime.Seconds:D2}";

            ResourceGpuLoadValue.Text = gpu?.LoadPercent is double gpuLoad ? FormatResourcePercent(gpuLoad) : "н/д";
            ResourceGpuMemoryValue.Text = gpu?.MemoryLoadPercent is double gpuMemory
                ? FormatResourcePercent(gpuMemory)
                : gpu?.MemoryUsedBytes is double gpuMemoryBytes && gpuMemoryBytes > 0
                    ? FormatResourceBytes((ulong)gpuMemoryBytes) + " занято"
                    : "н/д";
            ResourceGpuTemperatureValue.Text = gpu?.TemperatureC is double gpuTemp ? $"{gpuTemp:0} °C" : "н/д";
            ResourceGpuPowerValue.Text = gpu?.PowerWatts is double gpuPower ? $"{gpuPower:0.0} Вт" : "н/д";
            ResourceGpuClockValue.Text = gpu?.ClockMhz is double gpuClock ? FormatResourceClock(gpuClock) : "н/д";
            ResourceGpuEncoderValue.Text = FormatResourcePercent(gpu?.EncoderLoadPercent);
            ResourceGpuSensorStatusText.Text = gpu is null
                ? "LibreHardwareMonitor не обнаружил доступную видеокарту."
                : new[] { gpu.LoadPercent, gpu.MemoryLoadPercent, gpu.TemperatureC, gpu.PowerWatts, gpu.ClockMhz, gpu.EncoderLoadPercent, gpu.MemoryUsedBytes }.All(value => !value.HasValue)
                    ? "Видеокарта обнаружена, но драйвер не предоставляет доступные датчики."
                    : "Показаны только датчики, которые реально предоставляет оборудование.";

            var ramPercent = snapshot.RamTotalBytes is > 0 && snapshot.RamUsedBytes is ulong usedRam
                ? usedRam * 100d / snapshot.RamTotalBytes.Value
                : (double?)null;
            ResourceRamUsageValue.Text = FormatResourcePercent(ramPercent);
            ResourceRamDetailsText.Text = $"Использовано: {FormatResourceBytes(snapshot.RamUsedBytes)} / {FormatResourceBytes(snapshot.RamTotalBytes)}";
            ResourcePageFileText.Text = snapshot.PageFileTotalBytes is ulong pageTotal
                ? pageTotal == 0
                    ? "Файл подкачки: не настроен"
                    : $"Файл подкачки: {FormatResourceBytes(snapshot.PageFileUsedBytes)} / {FormatResourceBytes(pageTotal)}"
                : "Файл подкачки: н/д";

            var (downloadMbps, uploadMbps) = ReadResourceNetworkRates(snapshot.NetworkAdapters, network?.Id);
            ResourceNetworkDownloadValue.Text = FormatResourceNetworkRate(downloadMbps);
            ResourceNetworkUploadValue.Text = FormatResourceNetworkRate(uploadMbps);
            _lastResourceNetworkAdapter = network;
            UpdateResourceNetworkDetails();

            ResourceDiskActiveValue.Text = disk?.ActivePercent is double active ? FormatResourcePercent(active) : "н/д";
            ResourceDiskReadValue.Text = disk?.ReadBytesPerSecond is double read ? FormatResourceSpeed(read) : "н/д";
            ResourceDiskWriteValue.Text = disk?.WriteBytesPerSecond is double write ? FormatResourceSpeed(write) : "н/д";
            ResourceDiskTemperatureValue.Text = disk?.TemperatureC is double diskTemp ? $"{diskTemp:0} °C" : "н/д";

            AddResourceGraphSample("cpu-load", snapshot.CpuLoadPercent);
            AddResourceGraphSample("cpu-clock", snapshot.CpuClockMhz);
            AddResourceGraphSample("cpu-temperature", snapshot.CpuTemperatureC);
            AddResourceGraphSample("cpu-power", snapshot.CpuPowerWatts);
            AddResourceGraphSample("gpu-load", gpu?.LoadPercent);
            AddResourceGraphSample("gpu-memory", gpu?.MemoryLoadPercent);
            AddResourceGraphSample("gpu-temperature", gpu?.TemperatureC);
            AddResourceGraphSample("gpu-power", gpu?.PowerWatts);
            AddResourceGraphSample("gpu-clock", gpu?.ClockMhz);
            AddResourceGraphSample("gpu-encoder", gpu?.EncoderLoadPercent);
            AddResourceGraphSample("ram", ramPercent);
            AddResourceGraphSample("network-download", downloadMbps);
            AddResourceGraphSample("network-upload", uploadMbps);
            AddResourceGraphSample("disk-active", disk?.ActivePercent);
            AddResourceGraphSample("disk-read", disk?.ReadBytesPerSecond);
            AddResourceGraphSample("disk-write", disk?.WriteBytesPerSecond);
            AddResourceGraphSample("disk-temperature", disk?.TemperatureC);

            var intervalText = _resourceMonitorIntervalMs >= 1000
                ? (_resourceMonitorIntervalMs / 1000d).ToString("0.##", System.Globalization.CultureInfo.GetCultureInfo("ru-RU")) + " сек."
                : _resourceMonitorIntervalMs.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " мс";
            ResourceMonitorStatusText.Text =
                $"Обновлено: {DateTime.Now:HH:mm:ss} · история: 60 измерений · интервал: {intervalText}";
        }
        catch (Exception exception)
        {
            ResourceMonitorStatusText.Text = "Не удалось обновить показатели: " + exception.Message;
        }
        finally
        {
            _resourceMonitorRefreshInProgress = false;
        }
    }

    private void RefreshResourceSelectors(ResourceMonitorSnapshot snapshot)
    {
        _resourceSelectorsUpdating = true;
        try
        {
            var gpuIds = string.Join("|", snapshot.Gpus.Select(item => item.Id));
            if (!string.Equals(gpuIds, _resourceGpuIds, StringComparison.Ordinal))
            {
                var selected = ResourceGpuCombo.SelectedValue as string;
                _resourceGpuIds = gpuIds;
                ResourceGpuCombo.ItemsSource = snapshot.Gpus;
                ResourceGpuCombo.SelectedValue = snapshot.Gpus.Any(item => item.Id == selected)
                    ? selected
                    : snapshot.Gpus.FirstOrDefault()?.Id;
            }

            var networkIds = string.Join("|", snapshot.NetworkAdapters.Select(item => item.Id));
            if (!string.Equals(networkIds, _resourceNetworkIds, StringComparison.Ordinal))
            {
                var selected = ResourceNetworkCombo.SelectedValue as string;
                _resourceNetworkIds = networkIds;
                ResourceNetworkCombo.ItemsSource = snapshot.NetworkAdapters;
                ResourceNetworkCombo.SelectedValue = snapshot.NetworkAdapters.Any(item => item.Id == selected)
                    ? selected
                    : snapshot.NetworkAdapters.FirstOrDefault()?.Id;
            }

            var diskIds = string.Join("|", snapshot.Disks.Select(item => item.Id));
            if (!string.Equals(diskIds, _resourceDiskIds, StringComparison.Ordinal))
            {
                var selected = ResourceDiskCombo.SelectedValue as string;
                _resourceDiskIds = diskIds;
                ResourceDiskCombo.ItemsSource = snapshot.Disks;
                ResourceDiskCombo.SelectedValue = snapshot.Disks.Any(item => item.Id == selected)
                    ? selected
                    : snapshot.Disks.FirstOrDefault(item => item.Id == "_Total")?.Id
                        ?? snapshot.Disks.FirstOrDefault()?.Id;
            }
        }
        finally
        {
            _resourceSelectorsUpdating = false;
        }
    }

    private (double? DownloadMbps, double? UploadMbps) ReadResourceNetworkRates(
        IReadOnlyList<ResourceNetworkAdapter> adapters, string? selectedAdapterId)
    {
        if (adapters.Count == 0)
        {
            _resourceNetworkSamples.Clear();
            return (null, null);
        }

        var now = DateTimeOffset.UtcNow;
        var activeIds = new HashSet<string>(adapters.Select(adapter => adapter.Id), StringComparer.Ordinal);
        (double? DownloadMbps, double? UploadMbps) selectedRates = (null, null);

        // Sample every active adapter on every refresh. Otherwise switching back to an
        // adapter would calculate its rate over the entire time it was not selected.
        foreach (var adapter in adapters)
        {
            if (!_resourceNetworkSamples.TryGetValue(adapter.Id, out var previous))
            {
                _resourceNetworkSamples[adapter.Id] = (adapter.BytesReceived, adapter.BytesSent, now);
                continue;
            }

            var seconds = (now - previous.SampledAt).TotalSeconds;
            var countersReset = adapter.BytesReceived < previous.Received || adapter.BytesSent < previous.Sent;
            var receivedDelta = countersReset ? 0 : adapter.BytesReceived - previous.Received;
            var sentDelta = countersReset ? 0 : adapter.BytesSent - previous.Sent;
            var rates = seconds <= 0 || countersReset
                ? (DownloadMbps: (double?)null, UploadMbps: (double?)null)
                : (DownloadMbps: receivedDelta * 8d / seconds / 1_000_000d,
                   UploadMbps: sentDelta * 8d / seconds / 1_000_000d);

            _resourceNetworkSamples[adapter.Id] = (adapter.BytesReceived, adapter.BytesSent, now);
            if (string.Equals(adapter.Id, selectedAdapterId, StringComparison.Ordinal))
                selectedRates = rates;
        }

        foreach (var staleId in _resourceNetworkSamples.Keys.Where(id => !activeIds.Contains(id)).ToArray())
            _resourceNetworkSamples.Remove(staleId);

        return selectedRates;
    }

    private void ResourceNetworkPrivacy_Click(object sender, RoutedEventArgs e)
    {
        _resourceNetworkDetailsVisible = !_resourceNetworkDetailsVisible;
        UpdateResourceNetworkDetails();
    }

    private void UpdateResourceNetworkDetails()
    {
        ResourceNetworkPrivacyButton.Content = _resourceNetworkDetailsVisible ? "Скрыть" : "Показать";
        var adapter = _lastResourceNetworkAdapter;
        if (!_resourceNetworkDetailsVisible)
        {
            ResourceNetworkDetailsText.Text = "Сведения адаптера скрыты.";
        }
        else
        {
            var details = new List<string>();
            if (adapter is not null)
            {
                details.Add("IPv4: " + adapter.Ipv4Address);
                details.Add("MAC: " + adapter.MacAddress);
            }
            else
            {
                details.Add("Сетевые адаптеры не обнаружены.");
            }

            var externalIpText = !string.IsNullOrWhiteSpace(_resourceExternalIp)
                ? _resourceExternalIp
                : _resourceExternalIpRequestInProgress
                    ? "получение..."
                    : _resourceExternalIpError is not null
                        ? "ошибка получения"
                        : "не запрашивался";
            details.Add("Внешний IP: " + externalIpText);
            if (_resourceExternalIpError is not null && string.IsNullOrWhiteSpace(_resourceExternalIp))
                details.Add(_resourceExternalIpError);
            ResourceNetworkDetailsText.Text = string.Join(" · ", details);
        }

        var canCopyAdapter = _resourceNetworkDetailsVisible && adapter is not null;
        CopyResourceNetworkIpv4Button.IsEnabled = canCopyAdapter &&
            !string.IsNullOrWhiteSpace(adapter?.Ipv4Address) && adapter!.Ipv4Address != "н/д";
        CopyResourceNetworkMacButton.IsEnabled = canCopyAdapter &&
            !string.IsNullOrWhiteSpace(adapter?.MacAddress) && adapter!.MacAddress != "н/д";
        GetResourceExternalIpButton.IsEnabled = _resourceNetworkDetailsVisible && !_resourceExternalIpRequestInProgress;
        GetResourceExternalIpButton.Content = _resourceExternalIpRequestInProgress ? "Получаем..." : "Получить внешний IP";
        CopyResourceNetworkExternalIpButton.IsEnabled = _resourceNetworkDetailsVisible &&
            IPAddress.TryParse(_resourceExternalIp, out _);
    }

    private async void GetResourceExternalIp_Click(object sender, RoutedEventArgs e)
    {
        if (!_resourceNetworkDetailsVisible || _resourceExternalIpRequestInProgress)
            return;

        _resourceExternalIpRequestInProgress = true;
        _resourceExternalIp = string.Empty;
        _resourceExternalIpError = null;
        UpdateResourceNetworkDetails();

        var services = new[]
        {
            "https://api.ipify.org",
            "https://icanhazip.com",
            "https://ifconfig.me/ip"
        };

        try
        {
            foreach (var service in services)
            {
                try
                {
                    var response = await ExternalIpHttpClient.GetStringAsync(service);
                    if (IPAddress.TryParse(response.Trim(), out var address))
                    {
                        _resourceExternalIp = address.ToString();
                        _resourceExternalIpError = null;
                        break;
                    }

                    _resourceExternalIpError = "Сервис вернул некорректный IP-адрес.";
                }
                catch (Exception exception)
                {
                    _resourceExternalIpError = exception.Message;
                }
            }

            if (string.IsNullOrWhiteSpace(_resourceExternalIp) && _resourceExternalIpError is null)
                _resourceExternalIpError = "Не удалось получить внешний IP-адрес.";
        }
        finally
        {
            _resourceExternalIpRequestInProgress = false;
            UpdateResourceNetworkDetails();
        }
    }

    private void CopyResourceNetworkInfo_Click(object sender, RoutedEventArgs e)
    {
        if (!_resourceNetworkDetailsVisible || sender is not Button button)
            return;

        var value = button.Tag?.ToString() switch
        {
            "IPv4" => _lastResourceNetworkAdapter?.Ipv4Address ?? string.Empty,
            "MAC" => _lastResourceNetworkAdapter?.MacAddress ?? string.Empty,
            "ExternalIP" => _resourceExternalIp,
            _ => string.Empty
        };
        if (string.IsNullOrWhiteSpace(value) || value is "н/д" or "—")
            return;

        try
        {
            Clipboard.SetText(value);
            ResourceNetworkDetailsText.Text = $"{button.Tag}: {value} · скопировано";
        }
        catch (Exception exception)
        {
            ResourceNetworkDetailsText.Text = "Не удалось скопировать: " + exception.Message;
        }
    }

    private void ResourceGpuCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_resourceSelectorsUpdating) return;
        ClearResourceGraphs("gpu-load", "gpu-memory", "gpu-temperature", "gpu-power", "gpu-clock", "gpu-encoder");
        _ = RefreshResourceMonitorAsync();
    }

    private void ResourceNetworkCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_resourceSelectorsUpdating) return;
        if (ResourceNetworkCombo.SelectedValue is string id)
            _resourceNetworkSamples.Remove(id);
        ClearResourceGraphs("network-download", "network-upload");
        _ = RefreshResourceMonitorAsync();
    }

    private void ResourceDiskCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_resourceSelectorsUpdating) return;
        ClearResourceGraphs("disk-active", "disk-read", "disk-write", "disk-temperature");
        _ = RefreshResourceMonitorAsync();
    }

    private void AddResourceGraphSample(string key, double? value)
    {
        if (!_resourceGraphs.TryGetValue(key, out var graph))
            return;

        if (!value.HasValue || !double.IsFinite(value.Value))
        {
            graph.Values.Clear();
            graph.Line.Points = new System.Windows.Media.PointCollection();
            return;
        }

        graph.Values.Enqueue(Math.Max(0, value.Value));
        while (graph.Values.Count > 60)
            graph.Values.Dequeue();
        RenderResourceGraph(graph);
    }

    private void ClearResourceGraphs(params string[] keys)
    {
        foreach (var key in keys)
        {
            if (!_resourceGraphs.TryGetValue(key, out var graph))
                continue;
            graph.Values.Clear();
            graph.Line.Points = new System.Windows.Media.PointCollection();
        }
    }

    private static void RenderResourceGraph(ResourceGraphState graph)
    {
        var width = graph.Canvas.ActualWidth;
        var height = graph.Canvas.ActualHeight;
        if (width <= 1 || height <= 1 || graph.Values.Count == 0)
        {
            graph.Line.Points = new System.Windows.Media.PointCollection();
            return;
        }

        var values = graph.Values.ToArray();
        var maximum = graph.FixedMaximum > 0
            ? graph.FixedMaximum
            : Math.Max(1, values.Max() * 1.15);
        var points = new System.Windows.Media.PointCollection(values.Length);
        for (var index = 0; index < values.Length; index++)
        {
            var x = values.Length == 1 ? width : index * width / (values.Length - 1);
            var y = height - Math.Clamp(values[index] / maximum, 0, 1) * (height - 4) - 2;
            points.Add(new System.Windows.Point(x, y));
        }
        graph.Line.Points = points;
    }

    private static string FormatResourcePercent(double? value) =>
        value.HasValue && double.IsFinite(value.Value)
            ? $"{Math.Clamp(value.Value, 0, 100):0.0}%"
            : "н/д";

    private static string FormatResourceClock(double value) =>
        value >= 1000 ? $"{value / 1000d:0.00} ГГц" : $"{value:0} МГц";

    private static string FormatResourceBytes(ulong? bytes) =>
        bytes.HasValue ? FormatResourceBytes(bytes.Value) : "н/д";

    private static string FormatResourceBytes(ulong bytes)
    {
        string[] units = ["Б", "КБ", "МБ", "ГБ", "ТБ"];
        double value = bytes;
        var index = 0;
        while (value >= 1024 && index < units.Length - 1)
        {
            value /= 1024;
            index++;
        }
        return $"{value:0.##} {units[index]}";
    }

    private static string FormatResourceNetworkRate(double? megabitsPerSecond) =>
        megabitsPerSecond is not double value || !double.IsFinite(value)
            ? "н/д"
            : value >= 1000
                ? $"{value / 1000d:0.00} Гбит/с"
                : $"{value:0.0} Мбит/с";

    private static string FormatResourceSpeed(double bytesPerSecond)
    {
        var megabytes = bytesPerSecond / 1024d / 1024d;
        return megabytes >= 1 ? $"{megabytes:0.0} МБ/с" : $"{bytesPerSecond / 1024d:0.0} КБ/с";
    }

    private async Task RefreshUltimatePerformanceStateAsync()
    {
        UltimatePerformanceStatusText.Text = "Читаем активную схему электропитания...";
        UltimatePerformanceEnableButton.IsEnabled = false;
        UltimatePerformanceRestoreButton.IsEnabled = false;
        try
        {
            var state = await _service.ReadUltimatePerformancePlanStateAsync();
            UltimatePerformanceStatusText.Text = state.IsActive
                ? "Схема «Максимальная производительность» активна."
                : "Схема «Максимальная производительность» не активна.";
            UltimatePerformanceEnableButton.IsEnabled = !_operationInProgress && !state.IsActive && !state.HasPreviousPlanBackup;
            UltimatePerformanceRestoreButton.IsEnabled = !_operationInProgress && state.HasPreviousPlanBackup;
            if (state.HasPreviousPlanBackup)
                UltimatePerformanceStatusText.Text += " Сохранена предыдущая схема; её можно восстановить.";
        }
        catch (Exception exception)
        {
            UltimatePerformanceStatusText.Text = "Не удалось прочитать схему электропитания: " + exception.Message;
        }
    }

    private async void EnableUltimatePerformance_Click(object sender, RoutedEventArgs e)
    {
        if (_operationInProgress) return;
        _operationInProgress = true;
        try
        {
            await _service.EnableUltimatePerformancePlanAsync();
            UltimatePerformanceStatusText.Text = "Windows подтвердила включение схемы максимальной производительности.";
        }
        catch (Exception exception)
        {
            UltimatePerformanceStatusText.Text = "Не удалось включить схему: " + exception.Message;
        }
        finally
        {
            _operationInProgress = false;
            await RefreshUltimatePerformanceStateAsync();
        }
    }

    private async void RestorePreviousPowerPlan_Click(object sender, RoutedEventArgs e)
    {
        if (_operationInProgress) return;
        _operationInProgress = true;
        try
        {
            await _service.RestorePreviousPowerPlanAsync();
            UltimatePerformanceStatusText.Text = "Предыдущая схема электропитания восстановлена.";
        }
        catch (Exception exception)
        {
            UltimatePerformanceStatusText.Text = "Не удалось восстановить схему: " + exception.Message;
        }
        finally
        {
            _operationInProgress = false;
            await RefreshUltimatePerformanceStateAsync();
        }
    }

    private async Task RefreshLegacyBootMenuStateAsync()
    {
        LegacyBootMenuStatusText.Text = "Читаем bootmenupolicy из BCD...";
        try
        {
            var state = await _service.ReadLegacyBootMenuStateAsync();
            LegacyBootMenuStatusText.Text = state switch
            {
                "Legacy" => "Текущее значение BCD: Legacy.",
                "Standard" => "Текущее значение BCD: Standard.",
                _ => "Параметр не задан явно; используется значение Windows по умолчанию."
            };
        }
        catch (Exception exception)
        {
            LegacyBootMenuStatusText.Text = "Не удалось прочитать bootmenupolicy: " + exception.Message;
        }
    }

    private async Task RefreshAdvancedBootOptionsStateAsync()
    {
        AdvancedBootOptionsStatusText.Text = "Читаем параметр BCD...";
        AdvancedBootEnableButton.IsEnabled = false;
        AdvancedBootDisableButton.IsEnabled = false;
        AdvancedBootRestoreButton.IsEnabled = false;
        try
        {
            var state = await _service.ReadAdvancedBootOptionsStateAsync();
            AdvancedBootOptionsStatusText.Text = state.Enabled switch
            {
                true => "Расширенные параметры загрузки включены.",
                false => "Расширенные параметры загрузки выключены.",
                null => "Параметр не задан явно в BCD."
            };
            AdvancedBootEnableButton.IsEnabled = !_operationInProgress && state.Enabled != true;
            AdvancedBootDisableButton.IsEnabled = !_operationInProgress && state.Enabled != false;
            AdvancedBootRestoreButton.IsEnabled = !_operationInProgress && state.HasBackup;
            if (state.HasBackup)
                AdvancedBootOptionsStatusText.Text += " Исходное значение сохранено; после изменения может потребоваться перезагрузка.";
        }
        catch (Exception exception)
        {
            AdvancedBootOptionsStatusText.Text = "Не удалось прочитать BCD: " + exception.Message;
        }
    }

    private async Task SetAdvancedBootOptionsFromUiAsync(bool enabled)
    {
        if (_operationInProgress) return;
        _operationInProgress = true;
        try
        {
            await _service.SetAdvancedBootOptionsAsync(enabled);
            AdvancedBootOptionsStatusText.Text = enabled
                ? "Расширенные параметры загрузки включены. Для применения может потребоваться перезагрузка."
                : "Расширенные параметры загрузки выключены. Для применения может потребоваться перезагрузка.";
        }
        catch (Exception exception)
        {
            AdvancedBootOptionsStatusText.Text = "Не удалось изменить BCD: " + exception.Message;
        }
        finally
        {
            _operationInProgress = false;
            await RefreshAdvancedBootOptionsStateAsync();
        }
    }

    private async void EnableAdvancedBootOptions_Click(object sender, RoutedEventArgs e) =>
        await SetAdvancedBootOptionsFromUiAsync(true);

    private async void DisableAdvancedBootOptions_Click(object sender, RoutedEventArgs e) =>
        await SetAdvancedBootOptionsFromUiAsync(false);

    private async void RestoreAdvancedBootOptions_Click(object sender, RoutedEventArgs e)
    {
        if (_operationInProgress) return;
        _operationInProgress = true;
        try
        {
            await _service.RestoreAdvancedBootOptionsAsync();
            AdvancedBootOptionsStatusText.Text = "Исходное значение advancedoptions восстановлено.";
        }
        catch (Exception exception)
        {
            AdvancedBootOptionsStatusText.Text = "Не удалось восстановить BCD: " + exception.Message;
        }
        finally
        {
            _operationInProgress = false;
            await RefreshAdvancedBootOptionsStateAsync();
        }
    }

    private async Task RefreshPerformanceStateAsync()
    {
        ProcessorLimitSlider.IsEnabled = false;
        DisablePowerTimersToggle.IsEnabled = false;
        DisablePowerTimersToggle.IsChecked = null;
        ProcessorLimitValueText.Text = "Текущее значение: чтение...";
        ProcessorLimitStatusText.Text = "Синхронизация с активной схемой электропитания...";
        PowerTimersStatusText.Text = "Читаем таймеры питания...";

        try
        {
            var state = await _service.ReadPerformanceSnapshotAsync();
            ProcessorLimitSlider.Value = state.ProcessorAcPercent;
            ProcessorLimitValueText.Text = $"Максимум процессора: от сети — {state.ProcessorAcPercent}%, от батареи — {state.ProcessorDcPercent}%";
            ProcessorLimitStatusText.Text = state.ProcessorAcPercent == state.ProcessorDcPercent
                ? "Значение синхронизировано с Windows."
                : "Для сети и батареи заданы разные значения. Ползунок показывает значение для сети; применение установит выбранный процент для обоих режимов.";
            DisablePowerTimersToggle.IsChecked = state.AllPowerTimersDisabled;
            PowerTimersStatusText.Text = $"Сон: сеть {FormatPowerTimeout(state.SleepAcSeconds)}, батарея {FormatPowerTimeout(state.SleepDcSeconds)}. " +
                $"Дисплей: сеть {FormatPowerTimeout(state.DisplayAcSeconds)}, батарея {FormatPowerTimeout(state.DisplayDcSeconds)}.";
            if (state.AllPowerTimersDisabled && !state.HasSavedPowerTimerBackup)
                PowerTimersStatusText.Text += " Исходные значения Assistant не сохранены; восстановление автоматическим переключателем недоступно.";
            ProcessorLimitSlider.IsEnabled = !_operationInProgress;
            DisablePowerTimersToggle.IsEnabled = !_operationInProgress;
        }
        catch (Exception exception)
        {
            ProcessorLimitValueText.Text = "Текущее значение: недоступно";
            ProcessorLimitStatusText.Text = "Не удалось прочитать параметры процессора: " + exception.Message;
            PowerTimersStatusText.Text = "Не удалось прочитать таймеры питания: " + exception.Message;
            DisablePowerTimersToggle.IsChecked = null;
            DisablePowerTimersToggle.IsEnabled = false;
            ProcessorLimitSlider.IsEnabled = false;
        }

        await RefreshUltimatePerformanceStateAsync();
    }

    private static string FormatPowerTimeout(int seconds)
    {
        if (seconds == 0) return "никогда";
        if (seconds % 3600 == 0) return $"{seconds / 3600} ч.";
        if (seconds % 60 == 0) return $"{seconds / 60} мин.";
        return $"{seconds} сек.";
    }

    private async void ApplyProcessorLimit_Click(object sender, RoutedEventArgs e) =>
        await ApplyProcessorLimitAsync((int)Math.Round(ProcessorLimitSlider.Value));

    private async void SetMinimumProcessorLimit_Click(object sender, RoutedEventArgs e) =>
        await ApplyProcessorLimitAsync(10);

    private async void SetMaximumProcessorLimit_Click(object sender, RoutedEventArgs e) =>
        await ApplyProcessorLimitAsync(100);

    private async Task ApplyProcessorLimitAsync(int percent)
    {
        if (_operationInProgress || percent is < 10 or > 100)
            return;

        _operationInProgress = true;
        ProcessorLimitSlider.IsEnabled = false;
        DisablePowerTimersToggle.IsEnabled = false;
        ProcessorLimitStatusText.Text = $"Применяем {percent}% для сети и батареи...";
        string? operationStatus = null;
        try
        {
            await _service.SetProcessorLimitAsync(percent);
            var actual = await _service.ReadPerformanceSnapshotAsync();
            if (actual.ProcessorAcPercent != percent || actual.ProcessorDcPercent != percent)
                throw new InvalidOperationException("Windows не подтвердила выбранное значение для обоих режимов питания.");
            ProcessorLimitSlider.Value = percent;
            operationStatus = $"Windows подтвердила ограничение {percent}% для сети и батареи.";
        }
        catch (Exception exception)
        {
            operationStatus = "Не удалось применить ограничение: " + exception.Message;
        }
        finally
        {
            _operationInProgress = false;
            await RefreshPerformanceStateAsync();
            if (operationStatus is not null)
                ProcessorLimitStatusText.Text = operationStatus;
        }
    }

    private async void DisablePowerTimers_Click(object sender, RoutedEventArgs e)
    {
        if (_operationInProgress || DisablePowerTimersToggle.IsChecked is not bool requestedState)
            return;

        _operationInProgress = true;
        ProcessorLimitSlider.IsEnabled = false;
        DisablePowerTimersToggle.IsEnabled = false;
        string? operationStatus = null;
        try
        {
            if (requestedState)
            {
                await _service.DisablePowerTimersAsync();
                var actual = await _service.ReadPerformanceSnapshotAsync();
                if (!actual.AllPowerTimersDisabled)
                    throw new InvalidOperationException("Windows не подтвердила отключение всех четырёх таймеров.");
                operationStatus = "Таймеры сна и дисплея отключены; исходные значения сохранены.";
            }
            else
            {
                await _service.RestorePowerTimersAsync();
                var actual = await _service.ReadPerformanceSnapshotAsync();
                if (actual.AllPowerTimersDisabled)
                    throw new InvalidOperationException("Таймеры всё ещё отключены. Windows не подтвердила восстановление.");
                operationStatus = "Сохранённые таймеры питания восстановлены.";
            }
        }
        catch (Exception exception)
        {
            operationStatus = "Не удалось изменить таймеры: " + exception.Message;
        }
        finally
        {
            _operationInProgress = false;
            await RefreshPerformanceStateAsync();
            if (operationStatus is not null)
                PowerTimersStatusText.Text = operationStatus;
        }
    }

    private async Task RefreshSnapshotAsync()
    {
        HyperVToggleButton.IsEnabled = false;
        VbsToggleButton.IsEnabled = false;
        RestoreVbsConfigurationButton.IsEnabled = false;
        IndexingToggleButton.IsEnabled = false;
        HyperVStatusText.Text = "Читаем состояние Windows...";
        VbsStatusText.Text = "Читаем состояние Windows...";
        IndexingStatusText.Text = "Читаем состояние Windows...";
        TtlStatusText.Text = "Читаем системные значения TTL...";

        try
        {
            var state = await _service.ReadSnapshotAsync();
            var hyperVAvailable = await _service.IsHyperVFeatureAvailableAsync();
            HyperVStatusText.Text = !hyperVAvailable
                ? "Компонент Hyper-V недоступен в этой редакции Windows."
                : state.HyperVEnabled ? "Состояние по данным WMI: включён" : "Состояние по данным WMI: отключён";
            HyperVToggleButton.Content = !hyperVAvailable
                ? "Недоступно"
                : state.HyperVEnabled ? "Выключить" : "Включить";
            VbsStatusText.Text = state.VbsEnabled
                ? state.VbsRunning
                    ? "Конфигурация включена, VBS работает."
                    : "Конфигурация включена, но VBS сейчас не работает."
                : state.VbsRunning
                    ? "Конфигурация отключена; VBS остаётся активной до перезагрузки."
                    : "Конфигурация отключена, VBS не работает.";
            var hasVbsBackup = _service.HasVbsConfigurationBackup();
            VbsToggleButton.Content = hasVbsBackup
                ? "Недоступно"
                : state.VbsEnabled ? "Выключить" : "Включить";
            RestoreVbsConfigurationButton.IsEnabled = !_operationInProgress && hasVbsBackup;
            if (hasVbsBackup)
                VbsStatusText.Text += " Исходная конфигурация сохранена; повторное изменение заблокировано до её восстановления.";
            IndexingStatusText.Text = !state.IndexingEnabled
                ? "Служба индексирования отключена."
                : state.IndexingRunning
                    ? "Индексирование включено, служба работает."
                    : "Индексирование включено, служба сейчас остановлена.";
            IndexingToggleButton.Content = state.IndexingEnabled ? "Выключить" : "Включить";
            TtlStatusText.Text = $"IPv4 TTL: {state.Ipv4Ttl?.ToString() ?? "н/д"}   ·   IPv6 Hop Limit: {state.Ipv6HopLimit?.ToString() ?? "н/д"}";
            HyperVToggleButton.IsEnabled = !_operationInProgress && hyperVAvailable;
            VbsToggleButton.IsEnabled = !_operationInProgress && !hasVbsBackup;
            IndexingToggleButton.IsEnabled = !_operationInProgress;
        }
        catch (Exception exception)
        {
            HyperVToggleButton.Content = "Недоступно";
            VbsToggleButton.Content = "Недоступно";
            RestoreVbsConfigurationButton.IsEnabled = false;
            IndexingToggleButton.Content = "Недоступно";
            HyperVStatusText.Text = "Не удалось определить состояние";
            VbsStatusText.Text = "Не удалось определить состояние";
            IndexingStatusText.Text = "Не удалось определить состояние";
            TtlStatusText.Text = "Не удалось прочитать TTL: " + exception.Message;
            WindowsSettingsStatusText.Text = "Не удалось прочитать состояние Windows: " + exception.Message;
        }
    }

    private async Task<bool> RunOperationAsync(string progress, Func<Task> operation, bool refreshState = true)
    {
        if (_operationInProgress)
            return false;

        _operationInProgress = true;
        WindowsSettingsStatusText.Text = progress;
        var succeeded = false;
        try
        {
            await operation();
            WindowsSettingsStatusText.Text = "Команда завершилась успешно.";
            succeeded = true;
        }
        catch (OperationCanceledException exception)
        {
            WindowsSettingsStatusText.Text = exception.Message;
        }
        catch (WindowsRestartRequiredException exception)
        {
            WindowsSettingsStatusText.Text = exception.Message + $" (код {exception.ExitCode}).";
            succeeded = true;
        }
        catch (Exception exception)
        {
            WindowsSettingsStatusText.Text = "Операция не выполнена: " + exception.Message;
        }
        finally
        {
            _operationInProgress = false;
        }

        if (refreshState)
            await RefreshSnapshotAsync();

        return succeeded;
    }

    private async void ToggleHyperV_Click(object sender, RoutedEventArgs e)
    {
        if (_operationInProgress)
            return;
        if (HyperVToggleButton.Content?.ToString() == "Выключить")
        {
            HyperVConfirmationPanel.Visibility = Visibility.Visible;
            return;
        }
        await ApplyHyperVToggleAsync();
    }

    private async Task ApplyHyperVToggleAsync()
    {
        HyperVConfirmationPanel.Visibility = Visibility.Collapsed;
        await RunVerifiedSnapshotToggleAsync(
            "Изменяем состояние компонента Hyper-V...",
            snapshot => snapshot.HyperVEnabled,
            enabled => _service.SetHyperVAsync(enabled),
            "Hyper-V");
    }

    private async void ConfirmHyperVDisable_Click(object sender, RoutedEventArgs e) =>
        await ApplyHyperVToggleAsync();

    private void CancelHyperVDisable_Click(object sender, RoutedEventArgs e) =>
        HyperVConfirmationPanel.Visibility = Visibility.Collapsed;

    private async void ToggleVbs_Click(object sender, RoutedEventArgs e)
    {
        if (_operationInProgress)
            return;
        if (VbsToggleButton.Content?.ToString() == "Выключить")
        {
            VbsConfirmationPanel.Visibility = Visibility.Visible;
            return;
        }
        await ApplyVbsToggleAsync();
    }

    private async Task ApplyVbsToggleAsync()
    {
        VbsConfirmationPanel.Visibility = Visibility.Collapsed;
        await RunVerifiedSnapshotToggleAsync(
            "Изменяем VBS, связанные функции защиты и запуск гипервизора...",
            snapshot => snapshot.VbsEnabled,
            enabled => _service.SetVbsAsync(enabled),
            "VBS");
    }

    private async void ConfirmVbsDisable_Click(object sender, RoutedEventArgs e) =>
        await ApplyVbsToggleAsync();

    private void CancelVbsDisable_Click(object sender, RoutedEventArgs e) =>
        VbsConfirmationPanel.Visibility = Visibility.Collapsed;

    private async void RestoreVbsConfiguration_Click(object sender, RoutedEventArgs e)
    {
        if (_operationInProgress)
            return;
        _operationInProgress = true;
        await RefreshSnapshotAsync();
        try
        {
            await _service.RestoreVbsConfigurationAsync();
            WindowsSettingsStatusText.Text = "Исходная конфигурация VBS, связанных параметров защиты и hypervisorlaunchtype восстановлена.";
        }
        catch (Exception exception)
        {
            VbsStatusText.Text = "Не удалось восстановить исходную конфигурацию: " + exception.Message;
        }
        finally
        {
            _operationInProgress = false;
            await RefreshSnapshotAsync();
        }
    }

    private CheckBox[] PopularQuickChecks =>
    [
        QuickShowHiddenCheck, QuickShowExtensionsCheck, QuickThisPcCheck,
        QuickShortcutSuffixCheck, QuickItemChecksCheck, QuickDeleteConfirmCheck, QuickThisPcIconCheck
    ];

    private CheckBox[] RareQuickChecks =>
    [
        QuickHideGalleryCheck, QuickHideFrequentCheck, QuickHideRecentCheck, QuickDuplicateDriveCheck, QuickIndexingCheck,
        QuickDarkThemeCheck, QuickTransparencyCheck, QuickClassicMenuCheck, QuickDirectPlayCheck,
        QuickBingSearchCheck, QuickStickyKeysCheck, QuickHibernationCheck,
        QuickSmartScreenCheck, QuickMemoryIntegrityCheck,
        QuickVbsCheck, QuickHyperVCheck, QuickBitLockerAutoCheck,
        QuickTaskbarExtrasCheck, QuickSearchAdsCheck, QuickClipboardCheck,
        QuickContextDelayCheck, QuickChkdskCheck, QuickVerboseCheck, QuickEndTaskCheck,
        QuickUacCheck, QuickTelemetryCheck, QuickPauseWindowsUpdateCheck
    ];

    private async void ApplyMakuOsPreset_Click(object sender, RoutedEventArgs e)
    {
        if (_operationInProgress)
            return;

        CheckBox[] preset =
        [
            QuickThisPcCheck,
            QuickShowHiddenCheck,
            QuickShowExtensionsCheck,
            QuickThisPcIconCheck,
            QuickSearchAdsCheck,
            QuickBitLockerAutoCheck,
            QuickStickyKeysCheck,
            QuickContextDelayCheck,
            QuickTelemetryCheck,
            QuickTaskbarExtrasCheck
        ];

        foreach (var check in preset)
            check.IsChecked = check.Visibility == Visibility.Visible && check.IsEnabled;

        await ApplyQuickSettingsAsync(preset, isPopular: false);
    }

    private async void ApplyPopularSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_operationInProgress)
            return;

        foreach (var check in PopularQuickChecks.Where(item => item.Visibility == Visibility.Visible && item.IsEnabled))
            check.IsChecked = true;
        await ApplyQuickSettingsAsync(PopularQuickChecks, isPopular: true);
    }

    private async void ApplyRareSettings_Click(object sender, RoutedEventArgs e) =>
        await ApplyQuickSettingsAsync(RareQuickChecks, isPopular: false);

    private void ClearPopularSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_operationInProgress)
            return;

        foreach (var check in PopularQuickChecks)
            check.IsChecked = false;
        PopularSettingsStatusText.Text = "Выбор очищен. Состояние Windows не изменялось.";
    }

    private void ClearRareSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_operationInProgress)
            return;

        foreach (var check in RareQuickChecks)
            check.IsChecked = false;
        RareSettingsStatusText.Text = "Выбор очищен. Состояние Windows не изменялось.";
    }

    private async Task RefreshQuickSettingsAsync(bool updateStatus = true)
    {
        // Until Windows confirms a setting's state, keep its option visible but unavailable.
        // This prevents a failed read from leaving a stale checkbox selectable as if verified.
        foreach (var check in PopularQuickChecks.Concat(RareQuickChecks))
        {
            check.Visibility = Visibility.Visible;
            check.IsChecked = false;
            check.IsEnabled = false;
        }

        try
        {
            var state = _service.ReadExplorerTweakState();
            SetQuickVisibility(QuickShowHiddenCheck, state.ShowHiddenFiles);
            SetQuickVisibility(QuickShowExtensionsCheck, state.ShowFileExtensions);
            SetQuickVisibility(QuickThisPcCheck, state.OpenThisPc);
            SetQuickVisibility(QuickShortcutSuffixCheck, state.RemoveShortcutSuffix);
            SetQuickVisibility(QuickItemChecksCheck, state.UseItemCheckBoxes);
            SetQuickVisibility(QuickDeleteConfirmCheck, state.ConfirmFileDelete);
            SetQuickVisibility(QuickThisPcIconCheck, state.ShowThisPcDesktopIcon);
            SetQuickVisibility(QuickHideGalleryCheck, state.HideGallery);
            SetQuickVisibility(QuickHideFrequentCheck, state.HideFrequentFolders);
            SetQuickVisibility(QuickHideRecentCheck, state.HideRecentFiles);
            SetQuickVisibility(QuickDuplicateDriveCheck, await _service.GetDuplicateDriveFixNeededAsync());
            RestoreDuplicateDriveFixButton.IsEnabled = await _service.HasDuplicateDriveFixBackupAsync();

            var snapshot = await _service.ReadSnapshotAsync();
            SetQuickVisibility(QuickIndexingCheck, !snapshot.IndexingEnabled);
            SetQuickVisibility(QuickDarkThemeCheck, await _service.GetDarkThemeEnabledAsync());
            SetQuickVisibility(QuickTransparencyCheck, !await _service.GetTransparencyEnabledAsync());
            SetQuickVisibility(QuickBingSearchCheck, await _service.GetBingSearchDisabledAsync());
            SetQuickVisibility(QuickDirectPlayCheck, await _service.GetDirectPlayEnabledAsync());
            SetQuickVisibility(QuickStickyKeysCheck, !await _service.GetStickyKeysEnabledAsync());
            SetQuickVisibility(QuickHibernationCheck, !await _service.GetHibernationEnabledAsync());
            SetQuickVisibility(QuickUacCheck, !await _service.GetUacEnabledAsync());
            SetQuickVisibility(QuickSmartScreenCheck, !await _service.GetSmartScreenEnabledAsync());
            var memoryIntegrityState = await _service.GetMemoryIntegrityStateAsync();
            SetQuickVisibility(QuickMemoryIntegrityCheck,
                !memoryIntegrityState.Configured && !_service.HasVbsConfigurationBackup());
            var memoryIntegrityRestartPending = memoryIntegrityState.Running.HasValue &&
                memoryIntegrityState.Configured != memoryIntegrityState.Running.Value;
            var securitySnapshot = await _service.ReadSnapshotAsync();
            SetQuickVisibility(QuickVbsCheck, !securitySnapshot.VbsEnabled && !_service.HasVbsConfigurationBackup());
            var hyperVAvailable = await _service.IsHyperVFeatureAvailableAsync();
            SetQuickVisibility(QuickHyperVCheck, hyperVAvailable && !securitySnapshot.HyperVEnabled);
            SetQuickVisibility(QuickBitLockerAutoCheck, await _service.GetAutomaticDeviceEncryptionPreventedAsync());
            SetQuickVisibility(QuickTaskbarExtrasCheck, await _service.GetTaskViewAndWidgetsHiddenAsync());
            SetQuickVisibility(QuickSearchAdsCheck, await _service.GetSearchAdsDisabledAsync());
            SetQuickVisibility(QuickClipboardCheck, await _service.GetClipboardHistoryEnabledAsync());
            SetQuickVisibility(QuickContextDelayCheck, await _service.GetContextMenuDelayAsync() == 0);
            SetQuickVisibility(QuickChkdskCheck, await _service.GetChkdskTimeoutIs60Async());
            SetQuickVisibility(QuickVerboseCheck, await _service.GetVerboseStatusEnabledAsync());
            var windows11OrLater = await _service.IsWindows11OrLaterAsync();
            if (windows11OrLater)
            {
                SetQuickVisibility(QuickClassicMenuCheck, await _service.GetClassicContextMenuEnabledAsync());
            }
            else
            {
                QuickClassicMenuCheck.Visibility = Visibility.Collapsed;
                QuickClassicMenuCheck.IsChecked = false;
                QuickClassicMenuCheck.IsEnabled = false;
            }

            var taskbarEndTaskSupported = await _service.IsTaskbarEndTaskSupportedAsync();
            if (taskbarEndTaskSupported)
            {
                SetQuickVisibility(QuickEndTaskCheck, await _service.GetTaskbarEndTaskEnabledAsync());
            }
            else
            {
                QuickEndTaskCheck.Visibility = Visibility.Collapsed;
                QuickEndTaskCheck.IsChecked = false;
                QuickEndTaskCheck.IsEnabled = false;
            }
            SetQuickVisibility(QuickTelemetryCheck, await _service.GetTelemetryRestrictedAsync());
            var updatePauseState = await _service.ReadWindowsUpdatePauseStateAsync();
            var updatesAlreadyPaused = updatePauseState.PauseUntil.HasValue &&
                updatePauseState.PauseUntil.Value > DateTimeOffset.UtcNow;
            SetQuickVisibility(QuickPauseWindowsUpdateCheck, updatesAlreadyPaused || updatePauseState.HasBackup);

            if (updateStatus)
            {
                PopularSettingsStatusText.Text = PopularQuickChecks.Count(item => item.Visibility == Visibility.Visible) == 0
                    ? "Все популярные настройки уже активированы."
                    : "Отмечайте только те настройки, которые хотите включить. Уже активированные параметры скрыты.";
                RareSettingsStatusText.Text = RareQuickChecks.Count(item => item.Visibility == Visibility.Visible) == 0
                    ? "Все редко используемые функции уже применены."
                    : "Этот раздел применяется отдельно и не входит в массовую активацию популярных настроек.";

                if (memoryIntegrityRestartPending)
                    PopularSettingsStatusText.Text += " Конфигурация целостности памяти уже изменена, но фактическое состояние ещё ожидает перезагрузки Windows.";
            }
        }
        catch (Exception exception)
        {
            // Successfully read settings keep their verified visibility. Settings not reached
            // before the failure remain visible, unchecked and disabled from the initialization above.
            PopularSettingsStatusText.Text =
                "Не удалось полностью синхронизировать состояние Windows: " + exception.Message +
                " Непроверенные параметры заблокированы; обновите состояние после устранения причины.";
            RareSettingsStatusText.Text =
                "Часть состояний не подтверждена. Непроверенные параметры недоступны для применения.";
        }
    }

    private void SetQuickVisibility(CheckBox check, bool isAlreadyApplied)
    {
        check.IsChecked = false;
        check.IsEnabled = !_operationInProgress;
        check.Visibility = isAlreadyApplied ? Visibility.Collapsed : Visibility.Visible;
    }

    private async Task ApplyQuickSettingsAsync(CheckBox[] checks, bool isPopular)
    {
        if (_operationInProgress)
            return;

        var selected = checks.Where(item => item.IsChecked == true && item.Visibility == Visibility.Visible && item.IsEnabled).ToArray();
        var status = isPopular ? PopularSettingsStatusText : RareSettingsStatusText;
        if (selected.Length == 0)
        {
            status.Text = checks.All(item => item.Visibility != Visibility.Visible)
                ? "Все настройки этого раздела уже применены."
                : "Сначала отметьте хотя бы одну настройку.";
            return;
        }

        _operationInProgress = true;
        foreach (var check in checks)
            check.IsEnabled = false;

        var applied = new List<string>();
        var failed = new List<string>();
        var skipped = new List<string>();
        var restartPending = new List<string>();
        status.Text = "Применение настроек и проверка фактического состояния Windows...";
        try
        {
            foreach (var check in selected)
            {
                var setting = check.Tag?.ToString();
                try
                {
                    if (!ConfirmQuickSetting(setting))
                    {
                        skipped.Add(check.Content?.ToString() ?? setting ?? "Настройка");
                        continue;
                    }
                    if (!await ApplyQuickSettingAsync(setting))
                        throw new InvalidOperationException("Windows не подтвердила изменение параметра.");

                    check.Visibility = Visibility.Collapsed;
                    check.IsChecked = false;
                    var displayName = check.Content?.ToString() ?? setting ?? "Настройка";
                    applied.Add(displayName);
                    if (setting is "DisableUac" or "DisableMemoryIntegrity" or "DisableVbs" or "DisableHyperV" or "VerboseStatus")
                        restartPending.Add(displayName);
                }
                catch (OperationCanceledException)
                {
                    var displayName = check.Content?.ToString() ?? setting ?? "Настройка";
                    check.IsChecked = false;
                    skipped.Add(displayName + " (операция отменена)");
                }
                catch (WindowsRestartRequiredException)
                {
                    var displayName = check.Content?.ToString() ?? setting ?? "Настройка";
                    check.Visibility = Visibility.Collapsed;
                    check.IsChecked = false;
                    applied.Add(displayName);
                    restartPending.Add(displayName);
                }
                catch (Exception exception)
                {
                    check.IsChecked = false;
                    failed.Add((check.Content?.ToString() ?? setting ?? "Настройка") + ": " + exception.Message);
                }
            }

            status.Text = (applied.Count > 0
                ? "Подтверждённо применено: " + string.Join(", ", applied) + ". "
                : skipped.Count > 0 && failed.Count == 0
                    ? "Изменения не выполнялись: подтверждение отклонено. "
                    : "Ни одна настройка не была подтверждена. ") +
                (failed.Count > 0 ? "Ошибки: " + string.Join(" | ", failed) : "Все выбранные настройки проверены.") +
                (skipped.Count > 0 ? " Пропущено по отказу от подтверждения: " + string.Join(", ", skipped) + "." : string.Empty) +
                (restartPending.Count > 0 ? " Для завершения изменений перезагрузите Windows: " + string.Join(", ", restartPending) + "." : string.Empty);
            WindowsSettingsStatusText.Text = failed.Count > 0
                ? "Часть быстрых настроек не применена. Подробности указаны в соответствующем разделе."
                : skipped.Count > 0
                    ? "Часть настроек пропущена по вашему выбору; остальные проверены."
                    : restartPending.Count > 0
                        ? "Настройки проверены. Для завершения части изменений требуется перезагрузка Windows."
                        : "Быстрые настройки применены и проверены.";
        }
        finally
        {
            _operationInProgress = false;
            foreach (var check in checks)
                check.IsEnabled = check.Visibility == Visibility.Visible;
            await RefreshQuickSettingsAsync(updateStatus: false);
        }
    }

    private static bool ConfirmQuickSetting(string? setting)
    {
        var warning = setting switch
        {
            "DisableUac" => "Отключение UAC снижает защиту системы и может позволить приложениям вносить изменения без обычного подтверждения. Настройки SmartScreen и Mark-of-the-Web этим действием не изменяются. Для применения потребуется перезагрузка Windows. Продолжить?",
            "Hibernation" => "Отключение гибернации удалит файл hiberfil.sys и также отключит быстрый запуск Windows. Продолжить?",
            "StickyKeys" => "Отключение залипания клавиш может повлиять на специальные возможности клавиатуры. Продолжить?",
            "DisableSmartScreen" => "Отключение Microsoft Defender SmartScreen ослабит защиту от фишинговых сайтов, вредоносных загрузок и потенциально опасных приложений. Продолжить?",
            "DisableMemoryIntegrity" => "Отключение целостности памяти ослабит защиту ядра Windows. Для изменения потребуется перезагрузка. Продолжить?",
            "DisableVbs" => "Отключение VBS также отключает связанные параметры Credential Guard и Memory Integrity и задаёт запуск гипервизора Off. Это ослабляет защиту и может нарушить работу WSL2, Hyper-V и Windows Sandbox. Kernel DMA Protection является отдельной функцией платформы и этим переключателем не отключается. Потребуется перезагрузка. Продолжить?",
            "DisableHyperV" => "Отключение Hyper-V может повлиять на виртуальные машины, WSL2, Windows Sandbox и приложения виртуализации. Для применения потребуется перезагрузка. Продолжить?",
            "PreventBitLockerAutoEncryption" => "Эта политика запрещает автоматическое шифрование устройства в поддерживаемых сценариях. Она не расшифровывает уже зашифрованные диски и может снизить защиту данных. Продолжить?",
            "PauseWindowsUpdate" => "Приостановка Windows Update до 01.01.2077 надолго прекращает получение обновлений безопасности и исправлений Windows. Исходные параметры сохраняются и могут быть восстановлены в разделе Windows Update. Продолжить?",
            "FixDuplicateDrives" => "Будут удалены только две известные записи DelegateFolders, из-за которых диски могут отображаться дважды. Перед изменением Assistant сохранит обе исходные записи реестра; восстановление будет доступно из этого же раздела. Продолжить?",
            _ => null
        };

        return warning is null || MessageBox.Show(
            warning,
            "Безопасность Windows",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning) == MessageBoxResult.Yes;
    }

    private async Task<bool> ApplyQuickSettingAsync(string? setting)
    {
        switch (setting)
        {
            case "Indexing":
            {
                var before = await _service.ReadSnapshotAsync();
                if (before.IndexingEnabled)
                    await _service.SetIndexingAsync(false);
                return !(await _service.ReadSnapshotAsync()).IndexingEnabled;
            }
            case "DarkTheme":
                if (!await _service.GetDarkThemeEnabledAsync())
                    await _service.SetDarkThemeEnabledAsync(true);
                return await _service.GetDarkThemeEnabledAsync();
            case "Transparency":
                if (await _service.GetTransparencyEnabledAsync())
                    await _service.SetTransparencyEnabledAsync(false);
                return !await _service.GetTransparencyEnabledAsync();
            case "ClassicContextMenu":
                if (!await _service.IsWindows11OrLaterAsync())
                    return false;
                if (!await _service.GetClassicContextMenuEnabledAsync())
                    await _service.SetClassicContextMenuEnabledAsync(true);
                return await _service.GetClassicContextMenuEnabledAsync();
            case "BingSearch":
                if (!await _service.GetBingSearchDisabledAsync())
                    await _service.SetBingSearchDisabledAsync(true);
                return await _service.GetBingSearchDisabledAsync();
            case "DirectPlay":
                if (!await _service.GetDirectPlayEnabledAsync())
                    await _service.InstallDirectPlayAsync();
                return await _service.GetDirectPlayEnabledAsync();
            case "StickyKeys":
                if (await _service.GetStickyKeysEnabledAsync())
                    await _service.SetStickyKeysEnabledAsync(false);
                return !await _service.GetStickyKeysEnabledAsync();
            case "Hibernation":
                if (await _service.GetHibernationEnabledAsync())
                    await _service.SetHibernationEnabledAsync(false);
                return !await _service.GetHibernationEnabledAsync();
            case "DisableUac":
                if (await _service.GetUacEnabledAsync())
                    await _service.SetUacEnabledAsync(false);
                return !await _service.GetUacEnabledAsync();
            case "DisableSmartScreen":
                if (await _service.GetSmartScreenEnabledAsync())
                    await _service.SetSmartScreenEnabledAsync(false);
                return !await _service.GetSmartScreenEnabledAsync();
            case "DisableMemoryIntegrity":
                if ((await _service.GetMemoryIntegrityStateAsync()).Configured)
                    await _service.SetMemoryIntegrityEnabledAsync(false);
                return !(await _service.GetMemoryIntegrityStateAsync()).Configured;
            case "DisableVbs":
                if ((await _service.ReadSnapshotAsync()).VbsEnabled)
                    await _service.SetVbsAsync(false);
                return !(await _service.ReadSnapshotAsync()).VbsEnabled;
            case "DisableHyperV":
                if ((await _service.ReadSnapshotAsync()).HyperVEnabled)
                    await _service.SetHyperVAsync(false);
                return !(await _service.ReadSnapshotAsync()).HyperVEnabled;
            case "PreventBitLockerAutoEncryption":
                if (!await _service.GetAutomaticDeviceEncryptionPreventedAsync())
                    await _service.SetAutomaticDeviceEncryptionPreventedAsync(true);
                return await _service.GetAutomaticDeviceEncryptionPreventedAsync();
            case "HideTaskViewWidgets":
                if (!await _service.GetTaskViewAndWidgetsHiddenAsync())
                    await _service.SetTaskViewAndWidgetsHiddenAsync(true);
                return await _service.GetTaskViewAndWidgetsHiddenAsync();
            case "RemoveSearchAds":
                if (!await _service.GetSearchAdsDisabledAsync())
                    await _service.SetSearchAdsDisabledAsync(true);
                return await _service.GetSearchAdsDisabledAsync();
            case "ClipboardHistory":
                if (!await _service.GetClipboardHistoryEnabledAsync())
                    await _service.SetClipboardHistoryEnabledAsync(true);
                return await _service.GetClipboardHistoryEnabledAsync();
            case "ContextMenuDelay":
                if (await _service.GetContextMenuDelayAsync() != 0)
                    await _service.SetContextMenuDelayAsync(true);
                return await _service.GetContextMenuDelayAsync() == 0;
            case "ChkdskTimeout":
                if (!await _service.GetChkdskTimeoutIs60Async())
                    await _service.SetChkdskTimeoutIs60Async(true);
                return await _service.GetChkdskTimeoutIs60Async();
            case "VerboseStatus":
                if (!await _service.GetVerboseStatusEnabledAsync())
                    await _service.SetVerboseStatusEnabledAsync(true);
                return await _service.GetVerboseStatusEnabledAsync();
            case "TaskbarEndTask":
                if (!await _service.IsTaskbarEndTaskSupportedAsync())
                    return false;
                if (!await _service.GetTaskbarEndTaskEnabledAsync())
                    await _service.SetTaskbarEndTaskEnabledAsync(true);
                return await _service.GetTaskbarEndTaskEnabledAsync();
            case "Telemetry":
                if (!await _service.GetTelemetryRestrictedAsync())
                    await _service.SetTelemetryRestrictedAsync(true);
                return await _service.GetTelemetryRestrictedAsync();
            case "PauseWindowsUpdate":
            {
                var before = await _service.ReadWindowsUpdatePauseStateAsync();
                if (before.HasBackup)
                    throw new InvalidOperationException("Сначала восстановите предыдущие параметры Windows Update в соответствующем разделе.");
                if (!before.PauseUntil.HasValue || before.PauseUntil.Value <= DateTimeOffset.UtcNow)
                    await _service.PauseWindowsUpdateAsync();

                var after = await _service.ReadWindowsUpdatePauseStateAsync();
                return after.HasBackup && after.PauseUntil.HasValue &&
                    after.PauseUntil.Value >= DateTimeOffset.UtcNow.AddDays(34);
            }
            case "FixDuplicateDrives":
                await _service.ApplyDuplicateDriveFixAsync();
                return !await _service.GetDuplicateDriveFixNeededAsync();
            default:
            {
                var before = _service.ReadExplorerTweakState();
                if (!GetQuickExplorerValue(before, setting))
                    _service.SetExplorerTweak(setting!, true);
                return GetQuickExplorerValue(_service.ReadExplorerTweakState(), setting);
            }
        }
    }

    private async void RestoreDuplicateDriveFix_Click(object sender, RoutedEventArgs e)
    {
        if (_operationInProgress || !await _service.HasDuplicateDriveFixBackupAsync())
            return;

        var succeeded = await RunOperationAsync(
            "Восстанавливаем исходные записи Проводника...",
            () => _service.RestoreDuplicateDriveFixAsync(),
            refreshState: false);
        await RefreshQuickSettingsAsync();
        if (succeeded)
            RareSettingsStatusText.Text = "Исходные записи реестра восстановлены и проверены.";
    }

    private static bool GetQuickExplorerValue(ExplorerTweakState state, string? setting) =>
        setting switch
        {
            "Hidden" => state.ShowHiddenFiles,
            "HideFileExt" => state.ShowFileExtensions,
            "LaunchTo" => state.OpenThisPc,
            "RemoveShortcutSuffix" => state.RemoveShortcutSuffix,
            "AutoCheckSelect" => state.UseItemCheckBoxes,
            "ConfirmFileDelete" => state.ConfirmFileDelete,
            "ShowThisPcDesktopIcon" => state.ShowThisPcDesktopIcon,
            "HideGallery" => state.HideGallery,
            "ShowFrequent" => state.HideFrequentFolders,
            "ShowRecent" => state.HideRecentFiles,
            _ => throw new ArgumentOutOfRangeException(nameof(setting), "Неизвестная быстрая настройка.")
        };

    private async void ToggleIndexing_Click(object sender, RoutedEventArgs e) =>
        await RunVerifiedSnapshotToggleAsync(
            "Изменяем службу индексирования...",
            snapshot => snapshot.IndexingEnabled,
            enabled => _service.SetIndexingAsync(enabled),
            "служба индексирования");

    private async Task RunVerifiedSnapshotToggleAsync(
        string progress,
        Func<WindowsSettingsSnapshot, bool> readValue,
        Func<bool, Task> apply,
        string settingName)
    {
        bool? expected = null;
        var succeeded = await RunOperationAsync(
            progress,
            async () =>
            {
                // Read, apply and verify while RunOperationAsync owns the shared operation lock.
                var before = await _service.ReadSnapshotAsync();
                expected = !readValue(before);
                await apply(expected.Value);

                var after = await _service.ReadSnapshotAsync();
                if (readValue(after) != expected.Value)
                {
                    throw new InvalidOperationException(
                        $"{settingName}: Windows не подтвердила запрошенное состояние. Возможно, требуется перезагрузка или компонент недоступен.");
                }
            },
            false);

        await RefreshSnapshotAsync();
        if (succeeded && expected.HasValue)
        {
            var restartWasRequested = WindowsSettingsStatusText.Text.Contains(
                "требуется перезагрузка", StringComparison.OrdinalIgnoreCase)
                || WindowsSettingsStatusText.Text.Contains(
                    "инициировала перезагрузку", StringComparison.OrdinalIgnoreCase);
            if (restartWasRequested)
            {
                if (settingName == "Hyper-V")
                    HyperVStatusText.Text = "Изменение конфигурации записано. Для применения требуется перезагрузка Windows.";
            }
            else
            {
                WindowsSettingsStatusText.Text =
                    $"{settingName}: фактическое состояние повторно прочитано и совпадает с запрошенным ({(expected.Value ? "включено" : "отключено")}).";
            }
        }
    }

    private void OpenGroupPolicyEditor_Click(object sender, RoutedEventArgs e)
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "gpedit.msc");
        if (!File.Exists(path))
        {
            GroupPolicyStatusText.Text = "Редактор не установлен. На Windows Home можно попробовать установить локальные пакеты Windows.";
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            GroupPolicyStatusText.Text = "Редактор локальной групповой политики запущен.";
        }
        catch (Exception exception)
        {
            GroupPolicyStatusText.Text = "Не удалось открыть редактор: " + exception.Message;
        }
    }

    private void ShowGroupPolicyInstallConfirm_Click(object sender, RoutedEventArgs e) =>
        GroupPolicyInstallConfirmPanel.Visibility = Visibility.Visible;

    private void CancelGroupPolicyInstall_Click(object sender, RoutedEventArgs e) =>
        GroupPolicyInstallConfirmPanel.Visibility = Visibility.Collapsed;

    private async void ConfirmGroupPolicyInstall_Click(object sender, RoutedEventArgs e)
    {
        GroupPolicyInstallConfirmPanel.Visibility = Visibility.Collapsed;
        await RunComponentActionAsync(
            "Устанавливаем локальные пакеты редактора групповой политики через DISM...",
            _service.InstallLocalGroupPolicyEditorAsync,
            GroupPolicyStatusText,
            "Пакеты редактора установлены. При запросе Windows перезагрузите компьютер, затем откройте gpedit.msc.",
            _service.IsGroupPolicyEditorInstalledAsync);
    }

    private async void InstallDirectPlay_Click(object sender, RoutedEventArgs e)
    {
        var enabled = await _service.GetDirectPlayEnabledAsync();
        if (enabled)
            await RunComponentActionAsync("Отключаем DirectPlay...", _service.RemoveDirectPlayAsync,
                DirectPlayStatusText, "DirectPlay отключён.", async () => !await _service.GetDirectPlayEnabledAsync());
        else
            await RunComponentActionAsync("Устанавливаем DirectPlay...", _service.InstallDirectPlayAsync,
                DirectPlayStatusText, "DirectPlay включён.", _service.GetDirectPlayEnabledAsync);
    }

    private async void InstallNetFx3_Click(object sender, RoutedEventArgs e)
    {
        var enabled = await _service.GetNetFx3EnabledAsync();
        if (enabled)
            await RunComponentActionAsync("Отключаем .NET Framework 3.5...", _service.RemoveNetFx3Async,
                NetFx3StatusText, ".NET Framework 3.5 отключён.", async () => !await _service.GetNetFx3EnabledAsync());
        else
            await RunComponentActionAsync("Устанавливаем .NET Framework 3.5...", _service.InstallNetFx3Async,
                NetFx3StatusText, ".NET Framework 3.5 включён.", _service.GetNetFx3EnabledAsync);
    }

    private void CleanupComponents_Click(object sender, RoutedEventArgs e)
    {
        ComponentCleanupConfirmPanel.Visibility = Visibility.Visible;
        CleanupComponentsButton.IsEnabled = false;
    }

    private void CancelCleanupComponents_Click(object sender, RoutedEventArgs e)
    {
        ComponentCleanupConfirmPanel.Visibility = Visibility.Collapsed;
        CleanupComponentsButton.IsEnabled = !_operationInProgress;
    }

    private async void ConfirmCleanupComponents_Click(object sender, RoutedEventArgs e)
    {
        ComponentCleanupConfirmPanel.Visibility = Visibility.Collapsed;
        await RunComponentActionAsync(
            "Выполняем необратимую очистку WinSxS через DISM /ResetBase...",
            _service.CleanupWinSxsResetBaseAsync,
            ComponentCleanupStatusText,
            "DISM завершил очистку хранилища компонентов. Удаление уже установленных обновлений через откат больше недоступно.");
        CleanupComponentsButton.IsEnabled = !_operationInProgress;
    }

    private async void EnablePhotoViewer_Click(object sender, RoutedEventArgs e) =>
        await RunComponentActionAsync("Регистрируем классический просмотрщик фотографий...", _service.EnablePhotoViewerAsync, PhotoViewerStatusText, "Windows Photo Viewer зарегистрирован. Назначение приложением по умолчанию выполняется в параметрах Windows.", _service.IsPhotoViewerRegisteredAsync);

    private async void EnablePowerShellScripts_Click(object sender, RoutedEventArgs e) =>
        await RunComponentActionAsync("Настраиваем системную ExecutionPolicy...", _service.EnablePowerShellScriptsAsync, PowerShellScriptsStatusText, "ExecutionPolicy RemoteSigned установлен для LocalMachine.", async () => string.Equals(await _service.GetPowerShellMachineExecutionPolicyAsync(), "RemoteSigned", StringComparison.OrdinalIgnoreCase));

    private async void DisableXboxDvr_Click(object sender, RoutedEventArgs e) =>
        await RunComponentActionAsync("Отключаем Xbox Game DVR для текущего пользователя...", _service.DisableXboxDvrAsync, XboxDvrStatusText, "Параметры Game DVR отключены.", _service.GetXboxDvrDisabledAsync);

    private void RefreshHyperVForceState()
    {
        var hasBackup = _service.HasHyperVForceDisableBackup();
        ForceDisableHyperVButton.IsEnabled = !hasBackup && !_operationInProgress;
        RestoreHyperVButton.IsEnabled = !_operationInProgress;
        RestoreHyperVButton.Content = hasBackup ? "Восстановить исходные параметры" : "Сбросить параметр BCD";
        if (ForceHyperVStatusText.Text == "Состояние не проверено.")
            ForceHyperVStatusText.Text = hasBackup
                ? "Исходное значение BCD сохранено; доступно восстановление."
                : "Резервная копия отсутствует. Можно сбросить явный параметр BCD.";
    }

    private void ForceDisableHyperV_Click(object sender, RoutedEventArgs e)
    {
        if (_operationInProgress || _service.HasHyperVForceDisableBackup())
            return;
        ForceHyperVConfirmationPanel.Visibility = Visibility.Visible;
    }

    private void CancelForceDisableHyperV_Click(object sender, RoutedEventArgs e) =>
        ForceHyperVConfirmationPanel.Visibility = Visibility.Collapsed;

    private async void ConfirmForceDisableHyperV_Click(object sender, RoutedEventArgs e)
    {
        if (_operationInProgress || _service.HasHyperVForceDisableBackup())
            return;
        ForceHyperVConfirmationPanel.Visibility = Visibility.Collapsed;
        await RunComponentActionAsync(
            "Отключаем запуск гипервизора через BCD...",
            _service.ForceDisableHyperVAsync,
            ForceHyperVStatusText,
            "Запуск гипервизора отключён через BCD. Компонент Hyper-V не удалялся. Требуется перезагрузка.");
        RefreshHyperVForceState();
    }

    private async void RestoreHyperV_Click(object sender, RoutedEventArgs e)
    {
        if (_operationInProgress)
            return;
        var hasBackup = _service.HasHyperVForceDisableBackup();
        await RunComponentActionAsync(
            "Восстанавливаем исходное состояние Hyper-V и BCD...",
            _service.RestoreHyperVStartupAsync,
            ForceHyperVStatusText,
            hasBackup
                ? "Исходное значение hypervisorlaunchtype восстановлено."
                : "Явный параметр hypervisorlaunchtype удалён из BCD.");
        RefreshHyperVForceState();
    }

    private async Task RefreshWindowsComponentsAsync()
    {
        try
        {
            var enabled = await _service.GetDirectPlayEnabledAsync();
            DirectPlayStatusText.Text = enabled ? "DirectPlay уже включён." : "DirectPlay не включён.";
            DirectPlayActionButton.Content = enabled ? "Удалить" : "Установить";
            DirectPlayActionButton.IsEnabled = !_operationInProgress;
        }
        catch (Exception exception)
        {
            DirectPlayStatusText.Text = "Не удалось прочитать состояние: " + exception.Message;
            DirectPlayActionButton.IsEnabled = false;
        }

        try
        {
            var enabled = await _service.GetNetFx3EnabledAsync();
            NetFx3StatusText.Text = enabled ? ".NET Framework 3.5 уже включён." : ".NET Framework 3.5 не включён.";
            NetFx3ActionButton.Content = enabled ? "Удалить" : "Установить";
            NetFx3ActionButton.IsEnabled = !_operationInProgress;
        }
        catch (Exception exception)
        {
            NetFx3StatusText.Text = "Не удалось прочитать состояние: " + exception.Message;
            NetFx3ActionButton.IsEnabled = false;
        }

        try
        {
            var registered = await _service.IsPhotoViewerRegisteredAsync();
            PhotoViewerStatusText.Text = registered
                ? "Windows Photo Viewer зарегистрирован."
                : "Windows Photo Viewer не зарегистрирован полностью.";
        }
        catch (Exception exception)
        {
            PhotoViewerStatusText.Text = "Не удалось прочитать состояние: " + exception.Message;
        }

        try
        {
            var policy = await _service.GetPowerShellMachineExecutionPolicyAsync();
            PowerShellScriptsStatusText.Text = "ExecutionPolicy (LocalMachine): " + policy +
                ". Политики MachinePolicy и UserPolicy могут иметь приоритет.";
        }
        catch (Exception exception)
        {
            PowerShellScriptsStatusText.Text = "Не удалось прочитать ExecutionPolicy: " + exception.Message;
        }

        try
        {
            var disabled = await _service.GetXboxDvrDisabledAsync();
            XboxDvrStatusText.Text = disabled
                ? "Game DVR отключён в пользовательских и системной настройках."
                : "Отключение Game DVR не подтверждено для всех областей.";
        }
        catch (Exception exception)
        {
            XboxDvrStatusText.Text = "Не удалось прочитать состояние: " + exception.Message;
        }

        try
        {
            var installed = await _service.IsGroupPolicyEditorInstalledAsync();
            GroupPolicyStatusText.Text = installed
                ? "Редактор локальной групповой политики установлен."
                : "Редактор локальной групповой политики не найден.";
        }
        catch (Exception exception)
        {
            GroupPolicyStatusText.Text = "Не удалось проверить редактор: " + exception.Message;
        }
    }

    private async Task RunComponentActionAsync(
        string progress,
        Func<Task> action,
        TextBlock status,
        string success,
        Func<Task<bool>>? verify = null)
    {
        status.Text = "Выполняется...";
        var completed = await RunOperationAsync(progress, action, false);
        var operationStatus = WindowsSettingsStatusText.Text;
        var restartRequired = operationStatus.Contains("требуется перезагрузка", StringComparison.OrdinalIgnoreCase)
            || operationStatus.Contains("инициировала перезагрузку", StringComparison.OrdinalIgnoreCase);

        if (completed && !restartRequired && verify is not null)
        {
            try
            {
                if (!await verify())
                {
                    completed = false;
                    operationStatus = "Команда завершилась, но Windows не подтвердила ожидаемое состояние.";
                }
            }
            catch (Exception exception)
            {
                completed = false;
                operationStatus = "Не удалось проверить результат: " + exception.Message;
            }
        }

        await RefreshWindowsComponentsAsync();
        status.Text = completed
            ? (restartRequired ? operationStatus : success)
            : "Не подтверждено. " + operationStatus;
    }

    private void RestartExplorer_Click(object sender, RoutedEventArgs e)
    {
        if (!_operationInProgress)
            RestartExplorerConfirmationPanel.Visibility = Visibility.Visible;
    }

    private void CancelRestartExplorer_Click(object sender, RoutedEventArgs e) =>
        RestartExplorerConfirmationPanel.Visibility = Visibility.Collapsed;

    private async void ConfirmRestartExplorer_Click(object sender, RoutedEventArgs e)
    {
        if (_operationInProgress)
            return;
        RestartExplorerConfirmationPanel.Visibility = Visibility.Collapsed;
        await RunComponentActionAsync(
            "Перезапускаем Проводник Windows...",
            _service.RestartExplorerAsync,
            RestartExplorerStatusText,
            "Проводник Windows перезапущен.");
    }

    private async void RunSfc_Click(object sender, RoutedEventArgs e) =>
        await RunOperationAsync("Запускается проверка системных файлов SFC. Операция может занять продолжительное время...", _service.RunSfcAsync, false);

    private async void RunDism_Click(object sender, RoutedEventArgs e) =>
        await RunOperationAsync("Запускается восстановление образа Windows через DISM. Операция может занять продолжительное время...", _service.RunDismRestoreHealthAsync, false);

    private async Task ApplyAndVerifyToggleAsync(
        ToggleButton toggle,
        string progress,
        Func<Task> apply,
        Func<Task<bool>> readState,
        bool expectedState,
        Action updateStatus,
        Func<Task> refreshState)
    {
        if (_operationInProgress)
            return;

        _operationInProgress = true;
        toggle.IsEnabled = false;
        WindowsSettingsStatusText.Text = progress;
        try
        {
            await apply();
            var actualState = await readState();
            if (actualState != expectedState)
                throw new InvalidOperationException("Windows не подтвердила применение настройки. Проверьте права доступа и требования к перезагрузке.");

            updateStatus();
            WindowsSettingsStatusText.Text = "Настройка применена и проверена.";
        }
        catch (Exception exception)
        {
            WindowsSettingsStatusText.Text = "Настройка не применена: " + exception.Message;
        }
        finally
        {
            _operationInProgress = false;
            await refreshState();
        }
    }

    private async Task RefreshSelectionColorAsync()
    {
        try
        {
            var color = await _service.GetSelectionColorHexAsync();
            SelectionColorInput.Text = color;
            SelectionColorPreview.Background = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(color));
            SelectionColorPresetCombo.SelectedIndex = -1;
            for (var index = 0; index < SelectionColorPresetCombo.Items.Count; index++)
            {
                if (SelectionColorPresetCombo.Items[index] is ComboBoxItem item &&
                    string.Equals(item.Tag as string, color, StringComparison.OrdinalIgnoreCase))
                {
                    SelectionColorPresetCombo.SelectedIndex = index;
                    break;
                }
            }
            SelectionColorStatusText.Text = "Текущий цвет выделения загружен.";
        }
        catch (Exception exception)
        {
            SelectionColorInput.Text = string.Empty;
            SelectionColorPreview.Background = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(11, 8, 16));
            SelectionColorStatusText.Text = "Не удалось достоверно прочитать цвет: " + exception.Message;
        }
    }

    private async Task RefreshLockScreenBlurAsync()
    {
        LockScreenBlurToggle.IsEnabled = false;
        LockScreenBlurToggle.IsChecked = null;
        try
        {
            var disabled = await _service.GetLockScreenBlurDisabledAsync();
            LockScreenBlurToggle.IsChecked = disabled;
            LockScreenBlurToggle.IsEnabled = !_operationInProgress;
            LockScreenBlurStatusText.Text = disabled
                ? "Размытие отключено. Изменение действует на экране входа; может потребоваться перезагрузка."
                : "Размытие включено.";
        }
        catch (Exception exception)
        {
            LockScreenBlurToggle.IsChecked = null;
            LockScreenBlurStatusText.Text = "Не удалось достоверно прочитать состояние: " + exception.Message;
        }
    }    private async Task RefreshTransparencyAsync()
    {
        TransparencyToggle.IsEnabled = false;
        TransparencyToggle.IsChecked = null;
        try
        {
            var enabled = await _service.GetTransparencyEnabledAsync();
            TransparencyToggle.IsChecked = !enabled;
            TransparencyToggle.IsEnabled = !_operationInProgress;
            TransparencyStatusText.Text = enabled
                ? "Прозрачность включена."
                : "Прозрачность отключена.";
        }
        catch (Exception exception)
        {
            TransparencyToggle.IsChecked = null;
            TransparencyStatusText.Text = "Не удалось достоверно прочитать состояние: " + exception.Message;
        }
    }    private async Task RefreshDarkThemeAsync()
    {
        DarkThemeToggle.IsEnabled = false;
        DarkThemeToggle.IsChecked = null;
        try
        {
            var enabled = await _service.GetDarkThemeEnabledAsync();
            DarkThemeToggle.IsChecked = enabled;
            DarkThemeToggle.IsEnabled = !_operationInProgress;
            DarkThemeStatusText.Text = enabled
                ? "Тёмная тема включена."
                : "Тёмная тема отключена.";
        }
        catch (Exception exception)
        {
            DarkThemeToggle.IsChecked = null;
            DarkThemeStatusText.Text = "Не удалось достоверно прочитать состояние: " + exception.Message;
        }
    }    private async Task RefreshVerboseStatusAsync()
    {
        VerboseStatusToggle.IsEnabled = false;
        VerboseStatusToggle.IsChecked = null;
        try
        {
            var enabled = await _service.GetVerboseStatusEnabledAsync();
            VerboseStatusToggle.IsChecked = enabled;
            VerboseStatusToggle.IsEnabled = !_operationInProgress;
            VerboseStatusText.Text = enabled
                ? "Подробные системные сообщения включены."
                : "Подробные системные сообщения отключены.";
        }
        catch (Exception exception)
        {
            VerboseStatusToggle.IsChecked = null;
            VerboseStatusText.Text = "Не удалось достоверно прочитать состояние: " + exception.Message;
        }
    }    private async Task RefreshCompactWindowTitleBarsAsync()
    {
        CompactWindowTitleBarsToggle.IsEnabled = false;
        CompactWindowTitleBarsToggle.IsChecked = null;
        try
        {
            var enabled = await _service.ReadCompactWindowTitleBarsAsync();
            CompactWindowTitleBarsToggle.IsChecked = enabled;
            CompactWindowTitleBarsToggle.IsEnabled = !_operationInProgress;
            CompactWindowTitleBarsStatusText.Text = enabled switch
            {
                true => "Компактные заголовки включены.",
                false => "Используются стандартные размеры заголовков.",
                _ => "Значения отличаются от известных пресетов; состояние не определено."
            };
        }
        catch (Exception exception)
        {
            CompactWindowTitleBarsToggle.IsChecked = null;
            CompactWindowTitleBarsStatusText.Text = "Не удалось прочитать состояние: " + exception.Message;
        }
    }

    private async Task RefreshSmallTaskbarAsync()
    {
        SmallTaskbarToggle.IsEnabled = false;
        SmallTaskbarToggle.IsChecked = null;
        try
        {
            var supported = await _service.IsSmallTaskbarSupportedAsync();
            if (!supported)
            {
                SmallTaskbarStatusText.Text = "Эта настройка не поддерживается текущей сборкой Windows 11.";
                return;
            }

            var enabled = await _service.GetSmallTaskbarEnabledAsync();
            SmallTaskbarToggle.IsChecked = enabled;
            SmallTaskbarToggle.IsEnabled = !_operationInProgress;
            SmallTaskbarStatusText.Text = enabled
                ? "Маленькая панель задач включена. Если внешний вид не обновился, перезапустите Проводник."
                : "Используется стандартный размер панели задач.";
        }
        catch (Exception exception)
        {
            SmallTaskbarToggle.IsChecked = null;
            SmallTaskbarStatusText.Text = "Не удалось достоверно прочитать состояние: " + exception.Message;
        }
    }

    private async Task RefreshBootLogoAsync()
    {
        BootLogoToggle.IsEnabled = false;
        BootLogoToggle.IsChecked = null;
        try
        {
            var enabled = await _service.GetBootLogoDisabledAsync();
            BootLogoToggle.IsChecked = enabled;
            BootLogoToggle.IsEnabled = !_operationInProgress;
            BootLogoStatusText.Text = enabled
                ? "Графика загрузки отключена. Изменение вступит в силу после перезагрузки."
                : "Стандартная графика загрузки включена.";
        }
        catch (Exception exception)
        {
            BootLogoToggle.IsChecked = null;
            BootLogoToggle.IsEnabled = false;
            BootLogoStatusText.Text = "Не удалось прочитать BCD: " + exception.Message;
        }
    }

    private async Task RefreshBootAnimationAsync()
    {
        BootAnimationToggle.IsEnabled = false;
        BootAnimationToggle.IsChecked = null;
        try
        {
            var enabled = await _service.GetBootAnimationDisabledAsync();
            BootAnimationToggle.IsChecked = enabled;
            BootAnimationToggle.IsEnabled = !_operationInProgress;
            BootAnimationStatusText.Text = enabled
                ? "Вместо стандартной анимации используется статичное изображение. Нужна перезагрузка."
                : "Стандартный экран и анимация загрузки включены.";
        }
        catch (Exception exception)
        {
            BootAnimationToggle.IsChecked = null;
            BootAnimationToggle.IsEnabled = false;
            BootAnimationStatusText.Text = "Не удалось прочитать BCD: " + exception.Message;
        }
    }

    private async Task RefreshTaskbarEndTaskAsync()
    {
        TaskbarEndTaskToggle.IsEnabled = false;
        TaskbarEndTaskToggle.IsChecked = null;
        try
        {
            if (!await _service.IsTaskbarEndTaskSupportedAsync())
            {
                TaskbarEndTaskStatusText.Text = "Эта настройка доступна в Windows 11 23H2 (сборка 22631.2715 или новее).";
                return;
            }

            var enabled = await _service.GetTaskbarEndTaskEnabledAsync();
            TaskbarEndTaskToggle.IsChecked = enabled;
            TaskbarEndTaskToggle.IsEnabled = !_operationInProgress;
            TaskbarEndTaskStatusText.Text = enabled
                ? "Состояние: включено. Для обновления меню может потребоваться перезапуск Проводника."
                : "Состояние: отключено.";
        }
        catch (Exception exception)
        {
            TaskbarEndTaskToggle.IsChecked = null;
            TaskbarEndTaskStatusText.Text = "Не удалось достоверно прочитать состояние: " + exception.Message;
        }
    }

    private async Task RefreshClassicContextMenuAsync()
    {
        ClassicContextMenuToggle.IsEnabled = false;
        ClassicContextMenuToggle.IsChecked = null;
        try
        {
            if (!await _service.IsWindows11OrLaterAsync())
            {
                ClassicContextMenuStatusText.Text = "Эта настройка относится к классическому меню Windows 11 и недоступна в Windows 10.";
                return;
            }

            var enabled = await _service.GetClassicContextMenuEnabledAsync();
            ClassicContextMenuToggle.IsChecked = enabled;
            ClassicContextMenuToggle.IsEnabled = !_operationInProgress;
            ClassicContextMenuStatusText.Text = enabled
                ? "Состояние: включено. Перезапусти Проводник, чтобы применить меню."
                : "Состояние: отключено.";
        }
        catch (Exception exception)
        {
            ClassicContextMenuToggle.IsChecked = null;
            ClassicContextMenuStatusText.Text = "Не удалось достоверно прочитать состояние: " + exception.Message;
        }
    }    private async void ClassicContextMenuToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton toggle || !toggle.IsEnabled || _operationInProgress)
            return;

        var requestedState = toggle.IsChecked == true;
        await ApplyAndVerifyToggleAsync(
            toggle,
            "Изменяем классическое контекстное меню...",
            () => _service.SetClassicContextMenuEnabledAsync(requestedState),
            () => _service.GetClassicContextMenuEnabledAsync(),
            requestedState,
            () => ClassicContextMenuStatusText.Text = requestedState
                ? "Параметр сохранён и проверен. Перезапусти Проводник для применения."
                : "Классическое меню отключено и проверено. Перезапусти Проводник для применения.",
            RefreshClassicContextMenuAsync);
    }
    private async Task RefreshContextMenuDelayAsync()
    {
        ContextMenuDelayToggle.IsEnabled = false;
        ContextMenuDelayToggle.IsChecked = null;
        try
        {
            var delay = await _service.GetContextMenuDelayAsync();
            ContextMenuDelayToggle.IsChecked = delay == 50;
            ContextMenuDelayToggle.IsEnabled = !_operationInProgress;
            ContextMenuDelayStatusText.Text = delay == 50
                ? "Состояние: задержка уменьшена до 50 мс."
                : "Текущая задержка: " + delay.ToString(System.Globalization.CultureInfo.InvariantCulture) + " мс.";
        }
        catch (Exception exception)
        {
            ContextMenuDelayToggle.IsChecked = null;
            ContextMenuDelayStatusText.Text = "Не удалось достоверно прочитать задержку: " + exception.Message;
        }
    }    private async void ContextMenuDelayToggle_Click(object sender, RoutedEventArgs e)
    {
        if (!ContextMenuDelayToggle.IsEnabled || _operationInProgress)
            return;

        var requestedState = ContextMenuDelayToggle.IsChecked == true;
        await ApplyAndVerifyToggleAsync(
            ContextMenuDelayToggle,
            "Изменяем задержку контекстного меню...",
            () => _service.SetContextMenuDelayAsync(requestedState),
            async () => await _service.GetContextMenuDelayAsync() == (requestedState ? 50 : 400),
            requestedState,
            () => ContextMenuDelayStatusText.Text = requestedState
                ? "Задержка установлена в 50 мс и проверена."
                : "Стандартная задержка Windows (400 мс) восстановлена и проверена.",
            RefreshContextMenuDelayAsync);
    }
    private async void LockScreenBlurToggle_Click(object sender, RoutedEventArgs e)
    {
        var enabled = LockScreenBlurToggle.IsChecked == true;
        await ApplyAndVerifyToggleAsync(
            LockScreenBlurToggle,
            enabled ? "Отключаем размытие экрана входа..." : "Восстанавливаем размытие экрана входа...",
            () => _service.SetLockScreenBlurDisabledAsync(enabled),
            _service.GetLockScreenBlurDisabledAsync,
            enabled,
            () => LockScreenBlurStatusText.Text = enabled
                ? "Размытие отключено. Для применения может потребоваться перезагрузка."
                : "Стандартное размытие восстановлено.",
            RefreshLockScreenBlurAsync);
    }

    private async void TransparencyToggle_Click(object sender, RoutedEventArgs e)
    {
        var disabled = TransparencyToggle.IsChecked == true;
        await ApplyAndVerifyToggleAsync(
            TransparencyToggle,
            disabled ? "Отключаем эффекты прозрачности..." : "Включаем эффекты прозрачности...",
            () => _service.SetTransparencyEnabledAsync(!disabled),
            _service.GetTransparencyEnabledAsync,
            !disabled,
            () => TransparencyStatusText.Text = disabled
                ? "Прозрачность отключена."
                : "Прозрачность включена.",
            RefreshTransparencyAsync);
    }

    private async void DarkThemeToggle_Click(object sender, RoutedEventArgs e)
    {
        var enabled = DarkThemeToggle.IsChecked == true;
        await ApplyAndVerifyToggleAsync(
            DarkThemeToggle,
            enabled ? "Включаем тёмную тему..." : "Включаем светлую тему...",
            () => _service.SetDarkThemeEnabledAsync(enabled),
            _service.GetDarkThemeEnabledAsync,
            enabled,
            () => DarkThemeStatusText.Text = enabled
                ? "Тёмная тема включена."
                : "Светлая тема включена.",
            RefreshDarkThemeAsync);
    }

    private async void VerboseStatusToggle_Click(object sender, RoutedEventArgs e)
    {
        var enabled = VerboseStatusToggle.IsChecked == true;
        await ApplyAndVerifyToggleAsync(
            VerboseStatusToggle,
            enabled ? "Включаем подробные системные сообщения..." : "Отключаем подробные системные сообщения...",
            () => _service.SetVerboseStatusEnabledAsync(enabled),
            _service.GetVerboseStatusEnabledAsync,
            enabled,
            () => VerboseStatusText.Text = enabled
                ? "Подробные системные сообщения включены."
                : "Подробные системные сообщения отключены.",
            RefreshVerboseStatusAsync);
    }

    private async void CompactWindowTitleBarsToggle_Click(object sender, RoutedEventArgs e)
    {
        var enabled = CompactWindowTitleBarsToggle.IsChecked == true;
        var changed = await RunOperationAsync(
            enabled ? "Уменьшаем заголовки окон..." : "Возвращаем стандартные размеры заголовков...",
            () => _service.SetCompactWindowTitleBarsAsync(enabled),
            false);
        await RefreshCompactWindowTitleBarsAsync();
        if (changed && CompactWindowTitleBarsToggle.IsChecked == enabled)
        {
            CompactWindowTitleBarsStatusText.Text = enabled
                ? "Компактные заголовки заданы и проверены. Windows может применить изменение после выхода из системы."
                : "Стандартные размеры заголовков восстановлены и проверены.";
        }
        else if (changed)
        {
            CompactWindowTitleBarsStatusText.Text =
                "Операция завершилась, но фактическое состояние не совпало с ожидаемым. Изменение не отмечено как применённое.";
        }
    }

    private async void SmallTaskbarToggle_Click(object sender, RoutedEventArgs e)
    {
        var enabled = SmallTaskbarToggle.IsChecked == true;
        await ApplyAndVerifyToggleAsync(
            SmallTaskbarToggle,
            enabled ? "Включаем маленькую панель задач..." : "Возвращаем стандартный размер панели задач...",
            () => _service.SetSmallTaskbarEnabledAsync(enabled),
            _service.GetSmallTaskbarEnabledAsync,
            enabled,
            () => SmallTaskbarStatusText.Text = enabled
                ? "Маленькая панель задач включена. Если внешний вид не обновился, перезапустите Проводник."
                : "Стандартный размер панели задач восстановлен.",
            RefreshSmallTaskbarAsync);
    }

    private async void CheckBootLogoState_Click(object sender, RoutedEventArgs e) =>
        await RefreshBootLogoAsync();

    private async void CheckBootAnimationState_Click(object sender, RoutedEventArgs e) =>
        await RefreshBootAnimationAsync();

    private async void BootLogoToggle_Click(object sender, RoutedEventArgs e) =>
        await ApplyBootToggleAsync(
            BootLogoToggle,
            "Изменяем графику загрузчика...",
            _service.SetBootLogoDisabledAsync,
            _service.GetBootLogoDisabledAsync,
            RefreshBootLogoAsync,
            "custom:16000067",
            "Графика загрузки отключена в конфигурации. Изменение вступит в силу после перезагрузки.");

    private async void BootAnimationToggle_Click(object sender, RoutedEventArgs e) =>
        await ApplyBootToggleAsync(
            BootAnimationToggle,
            "Изменяем анимацию загрузчика...",
            _service.SetBootAnimationDisabledAsync,
            _service.GetBootAnimationDisabledAsync,
            RefreshBootAnimationAsync,
            "custom:16000069",
            "Анимация загрузки отключена в конфигурации. Изменение вступит в силу после перезагрузки.");

    private async Task ApplyBootToggleAsync(
        ToggleButton toggle,
        string progress,
        Func<bool, Task<bool>> apply,
        Func<Task<bool>> readState,
        Func<Task> refresh,
        string settingName,
        string successMessage)
    {
        if (_operationInProgress || !toggle.IsEnabled || toggle.IsChecked is not bool requested)
            return;

        _operationInProgress = true;
        toggle.IsEnabled = false;
        WindowsSettingsStatusText.Text = progress;
        try
        {
            var applied = await apply(requested);
            if (applied != requested)
                throw new InvalidOperationException($"BCD не подтвердил ожидаемое состояние {settingName}.");

            var actual = await readState();
            if (actual != requested)
                throw new InvalidOperationException($"Повторное чтение BCD не подтвердило состояние {settingName}.");

            toggle.IsChecked = actual;
            WindowsSettingsStatusText.Text = requested
                ? successMessage
                : $"Стандартное состояние параметра {settingName} восстановлено и проверено.";
        }
        catch (OperationCanceledException exception)
        {
            WindowsSettingsStatusText.Text = "Операция отменена: " + exception.Message;
        }
        catch (Exception exception)
        {
            WindowsSettingsStatusText.Text = "Настройка загрузчика не применена: " + exception.Message;
        }
        finally
        {
            await refresh();
            _operationInProgress = false;
            toggle.IsEnabled = toggle.IsChecked.HasValue;
        }

    }

    private async void TaskbarEndTaskToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton toggle || !toggle.IsEnabled || _operationInProgress)
            return;

        var requestedState = toggle.IsChecked == true;
        await ApplyAndVerifyToggleAsync(
            toggle,
            "Изменяем команду «Завершить задачу» на панели задач...",
            () => _service.SetTaskbarEndTaskEnabledAsync(requestedState),
            () => _service.GetTaskbarEndTaskEnabledAsync(),
            requestedState,
            () => TaskbarEndTaskStatusText.Text = requestedState
                ? "Параметр сохранён и проверен. Перезапусти Проводник или выйди и войди в систему, чтобы обновить меню панели задач."
                : "Параметр отключён и проверен. При необходимости перезапусти Проводник.",
            RefreshTaskbarEndTaskAsync);
    }
    private void SelectionColorPreset_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SelectionColorPresetCombo.SelectedItem is not ComboBoxItem item ||
            item.Tag is not string color ||
            !System.Text.RegularExpressions.Regex.IsMatch(color, "^#[0-9A-Fa-f]{6}$"))
            return;

        SelectionColorInput.Text = color;
        SelectionColorPreview.Background = new System.Windows.Media.SolidColorBrush(
            (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(color));
    }

    private async void ApplySelectionColor_Click(object sender, RoutedEventArgs e)
    {
        if (_operationInProgress)
            return;

        var color = SelectionColorInput.Text.Trim();
        if (!System.Text.RegularExpressions.Regex.IsMatch(color, "^#[0-9A-Fa-f]{6}$"))
        {
            SelectionColorStatusText.Text = "Укажи цвет в формате #RRGGBB, например #0078D7.";
            return;
        }

        var completed = await RunOperationAsync("Применяем цвет выделения...", async () =>
        {
            await _service.SetSelectionColorHexAsync(color);
            var actual = await _service.GetSelectionColorHexAsync();
            if (!string.Equals(actual, color, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Windows вернула другое значение цвета выделения.");
        }, false);

        await RefreshSelectionColorAsync();
        if (completed)
            SelectionColorStatusText.Text = "Цвет сохранён и проверен. Некоторые приложения могут потребовать перезапуска.";
    }

    private async void ResetSelectionColor_Click(object sender, RoutedEventArgs e)
    {
        if (_operationInProgress)
            return;

        var completed = await RunOperationAsync("Восстанавливаем стандартный цвет выделения...", async () =>
        {
            await _service.SetSelectionColorHexAsync("#3399FF");
            var actual = await _service.GetSelectionColorHexAsync();
            if (!string.Equals(actual, "#3399FF", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Windows не подтвердила стандартный цвет выделения.");
        }, false);

        await RefreshSelectionColorAsync();
        if (completed)
            SelectionColorStatusText.Text = "Установлен стандартный цвет выделения Windows.";
    }

    private async Task RefreshNewObjectNameTemplateAsync()
    {
        try
        {
            NewObjectNameTemplateInput.Text = await _service.GetNewObjectNameTemplateAsync() ?? string.Empty;
            NewObjectNameTemplateStatusText.Text = string.IsNullOrWhiteSpace(NewObjectNameTemplateInput.Text)
                ? "Используется стандартное именование Windows."
                : "Сохранённый шаблон загружен.";
        }
        catch (Exception exception)
        {
            NewObjectNameTemplateInput.Text = string.Empty;
            NewObjectNameTemplateStatusText.Text = "Не удалось достоверно прочитать шаблон: " + exception.Message;
        }
    }

    private async void ApplyNewObjectNameTemplate_Click(object sender, RoutedEventArgs e)
    {
        if (_operationInProgress)
            return;

        var template = NewObjectNameTemplateInput.Text.Trim();
        if (string.IsNullOrWhiteSpace(template))
        {
            NewObjectNameTemplateStatusText.Text = "Введи шаблон или нажми «По умолчанию».";
            return;
        }

        var completed = await RunOperationAsync("Применяем шаблон именования новых объектов...", async () =>
        {
            await _service.SetNewObjectNameTemplateAsync(template);
            var actual = await _service.GetNewObjectNameTemplateAsync();
            if (!string.Equals(actual, template, StringComparison.Ordinal))
                throw new InvalidOperationException("Windows вернула другое значение шаблона.");
        }, false);

        await RefreshNewObjectNameTemplateAsync();
        if (completed)
            NewObjectNameTemplateStatusText.Text = "Шаблон сохранён и проверен.";
    }

    private async void ResetNewObjectNameTemplate_Click(object sender, RoutedEventArgs e)
    {
        if (_operationInProgress)
            return;

        var completed = await RunOperationAsync("Восстанавливаем стандартное именование Windows...", async () =>
        {
            await _service.SetNewObjectNameTemplateAsync(null);
            var actual = await _service.GetNewObjectNameTemplateAsync();
            if (actual is not null)
                throw new InvalidOperationException("Windows не подтвердила сброс шаблона.");
        }, false);

        await RefreshNewObjectNameTemplateAsync();
        if (completed)
            NewObjectNameTemplateStatusText.Text = "Восстановлено стандартное именование Windows.";
    }

    private async Task RefreshAccessibilityAndPowerStateAsync()
    {
        StickyKeysToggle.IsEnabled = false;
        HibernationToggle.IsEnabled = false;
        StickyKeysToggle.IsChecked = null;
        HibernationToggle.IsChecked = null;

        try
        {
            var stickyEnabled = await _service.GetStickyKeysEnabledAsync();
            StickyKeysToggle.IsChecked = !stickyEnabled;
            StickyKeysStatusText.Text = stickyEnabled
                ? "Залипание клавиш включено."
                : "Залипание клавиш отключено.";
            StickyKeysToggle.IsEnabled = !_operationInProgress;
        }
        catch (Exception exception)
        {
            StickyKeysToggle.IsChecked = null;
            StickyKeysStatusText.Text = "Не удалось прочитать состояние Sticky Keys: " + exception.Message;
        }

        try
        {
            var hibernationEnabled = await _service.GetHibernationEnabledAsync();
            HibernationToggle.IsChecked = hibernationEnabled;
            HibernationStatusText.Text = hibernationEnabled
                ? "Состояние: включена"
                : "Состояние: отключена";
            HibernationToggle.IsEnabled = !_operationInProgress;
        }
        catch (Exception exception)
        {
            HibernationToggle.IsChecked = null;
            HibernationStatusText.Text = "Не удалось прочитать состояние гибернации: " + exception.Message;
        }
    }

    private async void StickyKeysToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton toggle || !toggle.IsEnabled || _operationInProgress || toggle.IsChecked is not bool disable)
            return;

        await ApplyAndVerifyToggleAsync(
            toggle, "Изменяем состояние залипания клавиш...",
            () => _service.SetStickyKeysEnabledAsync(!disable),
            () => _service.GetStickyKeysEnabledAsync(),
            !disable,
            () => StickyKeysStatusText.Text = disable
                ? "Залипание клавиш отключено."
                : "Залипание клавиш включено.",
            RefreshAccessibilityAndPowerStateAsync);
    }

    private async void HibernationToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton toggle || !toggle.IsEnabled || _operationInProgress || toggle.IsChecked is not bool enabled)
            return;

        await ApplyAndVerifyToggleAsync(
            toggle, "Применяем настройку гибернации...",
            () => _service.SetHibernationEnabledAsync(enabled),
            () => _service.GetHibernationEnabledAsync(),
            enabled,
            () => HibernationStatusText.Text = enabled ? "Состояние: включена" : "Состояние: отключена",
            RefreshAccessibilityAndPowerStateAsync);
    }

    private async Task RefreshBingAndChkdskStateAsync()
    {
        BingSearchToggle.IsEnabled = false;
        ChkdskTimeoutToggle.IsEnabled = false;
        BingSearchToggle.IsChecked = null;
        ChkdskTimeoutToggle.IsChecked = null;
        try
        {
            var bingDisabled = await _service.GetBingSearchDisabledAsync();
            var timeoutIs60 = await _service.GetChkdskTimeoutIs60Async();
            BingSearchToggle.IsChecked = bingDisabled;
            BingSearchStatusText.Text = bingDisabled ? "Веб-поиск отключён" : "Веб-поиск включён";
            ChkdskTimeoutToggle.IsChecked = timeoutIs60;
            ChkdskTimeoutStatusText.Text = timeoutIs60 ? "Таймаут: 60 секунд" : "Другое значение или не задан";
            BingSearchToggle.IsEnabled = !_operationInProgress;
            ChkdskTimeoutToggle.IsEnabled = !_operationInProgress;
        }
        catch (Exception exception)
        {
            BingSearchToggle.IsChecked = null;
            ChkdskTimeoutToggle.IsChecked = null;
            BingSearchStatusText.Text = "Не удалось достоверно прочитать состояние: " + exception.Message;
            ChkdskTimeoutStatusText.Text = "Не удалось достоверно прочитать состояние: " + exception.Message;
        }
    }

    private async void BingSearchToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton toggle || !toggle.IsEnabled || _operationInProgress || toggle.IsChecked is not bool enabled)
            return;

        await ApplyAndVerifyToggleAsync(
            toggle, "Применяем настройку онлайн-поиска Bing...",
            () => _service.SetBingSearchDisabledAsync(enabled),
            () => _service.GetBingSearchDisabledAsync(),
            enabled,
            () => BingSearchStatusText.Text = enabled ? "Веб-поиск отключён" : "Веб-поиск включён",
            RefreshBingAndChkdskStateAsync);
    }

    private async void ChkdskTimeoutToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton toggle || !toggle.IsEnabled || _operationInProgress || toggle.IsChecked is not bool enabled)
            return;

        await ApplyAndVerifyToggleAsync(
            toggle, "Применяем таймаут CHKDSK...",
            () => _service.SetChkdskTimeoutIs60Async(enabled),
            () => _service.GetChkdskTimeoutIs60Async(),
            enabled,
            () => ChkdskTimeoutStatusText.Text = enabled ? "Таймаут: 60 секунд" : "Таймаут: значение Windows по умолчанию",
            RefreshBingAndChkdskStateAsync);
    }

    private async Task RefreshSecuritySwitchesAsync()
    {
        UacToggle.IsEnabled = false;
        SmartScreenToggle.IsEnabled = false;
        MemoryIntegrityToggle.IsEnabled = false;
        BitLockerAutoToggle.IsEnabled = false;
        try
        {
            var uacEnabled = await _service.GetUacEnabledAsync();
            UacToggle.IsChecked = !uacEnabled;
            UacStatusText.Text = uacEnabled
                ? "UAC включён в конфигурации."
                : "UAC отключён в конфигурации; для применения перезагрузите Windows.";
            UacToggle.IsEnabled = !_operationInProgress;

            var smartScreenEnabled = await _service.GetSmartScreenEnabledAsync();
            SmartScreenToggle.IsChecked = !smartScreenEnabled;
            SmartScreenStatusText.Text = smartScreenEnabled
                ? "Политика SmartScreen включена в конфигурации Windows."
                : "Политика SmartScreen отключена в конфигурации Windows. Активность механизма отдельно не подтверждается.";
            SmartScreenToggle.IsEnabled = !_operationInProgress;

            var memoryIntegrity = await _service.GetMemoryIntegrityStateAsync();
            MemoryIntegrityToggle.IsChecked = !memoryIntegrity.Configured;
            var runningText = memoryIntegrity.Running switch
            {
                true => "да",
                false => "нет",
                null => "н/д"
            };
            MemoryIntegrityStatusText.Text = memoryIntegrity.Running.HasValue && memoryIntegrity.Configured != memoryIntegrity.Running.Value
                ? $"Настроено: {(memoryIntegrity.Configured ? "включено" : "отключено")} · Активно сейчас: {runningText}. Состояния различаются; проверьте необходимость перезагрузки."
                : $"Настроено: {(memoryIntegrity.Configured ? "включено" : "отключено")} · Активно сейчас: {runningText}";
            var hasVbsBackup = _service.HasVbsConfigurationBackup();
            MemoryIntegrityToggle.IsEnabled = !_operationInProgress && !hasVbsBackup;
            if (hasVbsBackup)
                MemoryIntegrityStatusText.Text += " Сначала восстановите исходную конфигурацию VBS.";

            var autoEncryptionPrevented = await _service.GetAutomaticDeviceEncryptionPreventedAsync();
            BitLockerAutoToggle.IsChecked = autoEncryptionPrevented;
            BitLockerAutoStatusText.Text = autoEncryptionPrevented
                ? "Политика запрещает автоматическое шифрование; уже зашифрованные диски не затрагиваются"
                : "Политика запрета автоматического шифрования не установлена";
            BitLockerAutoToggle.IsEnabled = !_operationInProgress;

        }
        catch (Exception exception)
        {
            UacToggle.IsChecked = null;
            SmartScreenToggle.IsChecked = null;
            MemoryIntegrityToggle.IsChecked = null;
            BitLockerAutoToggle.IsChecked = null;
            UacToggle.IsEnabled = false;
            SmartScreenToggle.IsEnabled = false;
            MemoryIntegrityToggle.IsEnabled = false;
            BitLockerAutoToggle.IsEnabled = false;
            var message = "Не удалось достоверно прочитать состояние: " + exception.Message;
            UacStatusText.Text = message;
            SmartScreenStatusText.Text = message;
            MemoryIntegrityStatusText.Text = message;
            BitLockerAutoStatusText.Text = message;
        }

        TelemetryToggle.IsEnabled = false;
        TelemetryToggle.IsChecked = null;
        try
        {
            var telemetryRestricted = await _service.GetTelemetryRestrictedAsync();
            TelemetryToggle.IsChecked = telemetryRestricted;
            TelemetryStatusText.Text = telemetryRestricted
                ? "Политики ограничения телеметрии заданы и проверены."
                : "Полный набор политик ограничения телеметрии не подтверждён.";
            TelemetryToggle.IsEnabled = !_operationInProgress;
        }
        catch (Exception exception)
        {
            TelemetryToggle.IsChecked = null;
            TelemetryToggle.IsEnabled = false;
            TelemetryStatusText.Text = "Не удалось достоверно прочитать состояние телеметрии: " + exception.Message;
        }
    }

    private async void TelemetryToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton toggle || !toggle.IsEnabled || _operationInProgress || toggle.IsChecked is not bool restricted)
            return;

        if (restricted)
        {
            await ApplyAndVerifyToggleAsync(
                toggle, "Сохраняем исходные параметры и ограничиваем системную телеметрию...",
                () => _service.SetTelemetryRestrictedAsync(true),
                () => _service.GetTelemetryRestrictedAsync(),
                true,
                () => TelemetryStatusText.Text = "Политики ограничения телеметрии заданы и проверены. Исходные значения сохранены для восстановления.",
                RefreshSecuritySwitchesAsync);
            return;
        }

        toggle.IsEnabled = false;
        var restored = await RunOperationAsync(
            "Восстанавливаем исходные политики системной телеметрии...",
            () => _service.SetTelemetryRestrictedAsync(false),
            false);
        try
        {
            var actualRestricted = await _service.GetTelemetryRestrictedAsync();
            toggle.IsChecked = actualRestricted;
            TelemetryStatusText.Text = restored
                ? actualRestricted
                    ? "Исходные значения восстановлены. До изменения они уже ограничивали телеметрию, поэтому переключатель остаётся включённым."
                    : "Исходные значения политик телеметрии восстановлены."
                : WindowsSettingsStatusText.Text;
        }
        catch (Exception exception)
        {
            toggle.IsChecked = null;
            TelemetryStatusText.Text = "Не удалось проверить состояние после восстановления: " + exception.Message;
        }
        toggle.IsEnabled = true;
        await RefreshSecuritySwitchesAsync();
    }

    private async void UacToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton toggle || !toggle.IsEnabled || _operationInProgress || toggle.IsChecked is not bool disable)
            return;

        if (disable && MessageBox.Show(
            "Отключение UAC снижает защиту системы и может позволить приложениям вносить изменения без обычного подтверждения. Настройки SmartScreen и Mark-of-the-Web этим действием не изменяются. Для применения потребуется перезагрузка Windows. Продолжить?",
            "Безопасность Windows",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            toggle.IsEnabled = false;
            toggle.IsChecked = false;
            toggle.IsEnabled = !_operationInProgress;
            return;
        }

        await ApplyAndVerifyToggleAsync(
            toggle, "Изменяем контроль учётных записей...",
            () => _service.SetUacEnabledAsync(!disable),
            () => _service.GetUacEnabledAsync(),
            !disable,
            () => UacStatusText.Text = disable ? "UAC будет отключён после перезагрузки" : "UAC будет включён после перезагрузки",
            RefreshSecuritySwitchesAsync);
    }

    private async void SmartScreenToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton toggle || !toggle.IsEnabled || _operationInProgress || toggle.IsChecked is not bool disable)
            return;

        if (disable && MessageBox.Show(
            "Отключение Microsoft Defender SmartScreen ослабит защиту от фишинговых сайтов, вредоносных загрузок и потенциально опасных приложений. Продолжить?",
            "Безопасность Windows",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            toggle.IsEnabled = false;
            toggle.IsChecked = false;
            toggle.IsEnabled = !_operationInProgress;
            return;
        }

        await ApplyAndVerifyToggleAsync(
            toggle, "Изменяем настройки SmartScreen...",
            () => _service.SetSmartScreenEnabledAsync(!disable),
            () => _service.GetSmartScreenEnabledAsync(),
            !disable,
            () => SmartScreenStatusText.Text = disable
                ? "Политика SmartScreen отключена в конфигурации Windows. Активность механизма отдельно не подтверждается."
                : "Политика SmartScreen включена в конфигурации Windows.",
            RefreshSecuritySwitchesAsync);
    }

    private async void MemoryIntegrityToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton toggle || !toggle.IsEnabled || _operationInProgress || toggle.IsChecked is not bool disable)
            return;

        if (disable && MessageBox.Show(
            "Отключение целостности памяти ослабит защиту ядра Windows. Для изменения потребуется перезагрузка. Продолжить?",
            "Безопасность Windows",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            // Prevent the Unchecked event from interpreting the rollback as a user request.
            toggle.IsEnabled = false;
            toggle.IsChecked = false;
            toggle.IsEnabled = !_operationInProgress;
            return;
        }

        _operationInProgress = true;
        toggle.IsEnabled = false;
        try
        {
            await _service.SetMemoryIntegrityEnabledAsync(!disable);
            var actualState = await _service.GetMemoryIntegrityStateAsync();
            if (actualState.Configured != !disable)
                throw new InvalidOperationException("Windows не подтвердила изменение параметра целостности памяти.");

            MemoryIntegrityStatusText.Text = disable
                ? "Настройка отключена в конфигурации; перезагрузите Windows для применения."
                : "Настройка включена в конфигурации; перезагрузите Windows для применения.";
            WindowsSettingsStatusText.Text = "Конфигурация целостности памяти проверена.";
        }
        catch (Exception exception)
        {
            WindowsSettingsStatusText.Text = "Не удалось изменить целостность памяти: " + exception.Message;
        }
        finally
        {
            _operationInProgress = false;
            await RefreshSecuritySwitchesAsync();
        }
    }

    private async void BitLockerAutoToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton toggle || !toggle.IsEnabled || _operationInProgress || toggle.IsChecked is not bool prevent)
            return;

        if (prevent && MessageBox.Show(
            "Эта политика запрещает автоматическое шифрование устройства при поддерживаемом сценарии настройки. Она не расшифровывает уже зашифрованные диски и может снизить защиту данных на устройстве. Продолжить?",
            "Шифрование устройства BitLocker",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            toggle.IsEnabled = false;
            toggle.IsChecked = false;
            toggle.IsEnabled = !_operationInProgress;
            return;
        }

        await ApplyAndVerifyToggleAsync(
            toggle, "Изменяем политику автоматического шифрования...",
            () => _service.SetAutomaticDeviceEncryptionPreventedAsync(prevent),
            () => _service.GetAutomaticDeviceEncryptionPreventedAsync(),
            prevent,
            () => BitLockerAutoStatusText.Text = prevent
                ? "Политика запрета автоматического шифрования включена; существующие данные не расшифровываются"
                : "Политика запрета автоматического шифрования снята",
            RefreshSecuritySwitchesAsync);
    }

    private async void CleanupTemp_Click(object sender, RoutedEventArgs e)
    {
        await RunOperationAsync("Очищаем временные файлы пользователя и Windows...", _service.CleanupUserTempAsync, false);
        await RefreshTempOccupiedSizeAsync();
    }

    private async Task RefreshTempOccupiedSizeAsync()
    {
        TempOccupiedSizeText.Text = "Занятое место: рассчитывается...";
        try
        {
            var bytes = await _service.GetUserTempSizeAsync();
            TempOccupiedSizeText.Text = "Занятое место: " + FormatDirectorySize(bytes);
        }
        catch (Exception exception)
        {
            TempOccupiedSizeText.Text = "Занятое место: недоступно — " + exception.Message;
        }
    }

    private async void ApplyTtl_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(TtlInput.Text, out var value) || value is < 1 or > 255)
        {
            WindowsSettingsStatusText.Text = "Укажите целое значение TTL от 1 до 255.";
            return;
        }

        var succeeded = await RunOperationAsync(
            $"Устанавливаем TTL / Hop Limit = {value}...",
            async () =>
            {
                await _service.SetTtlAsync(value);
                var actual = await _service.ReadSnapshotAsync();
                if (actual.Ipv4Ttl != value || actual.Ipv6HopLimit != value)
                    throw new InvalidOperationException("Windows не подтвердила одинаковые значения IPv4 TTL и IPv6 Hop Limit.");
            },
            false);

        await RefreshSnapshotAsync();
        if (succeeded)
            WindowsSettingsStatusText.Text = $"IPv4 TTL и IPv6 Hop Limit подтверждены: {value}.";
    }

    private async void RestoreTtl_Click(object sender, RoutedEventArgs e)
    {
        var succeeded = await RunOperationAsync(
            "Восстанавливаем системные значения TTL...",
            async () =>
            {
                await _service.RestoreDefaultTtlAsync();
                var actual = await _service.ReadSnapshotAsync();
                if (actual.Ipv4Ttl != 128 || actual.Ipv6HopLimit != 128)
                    throw new InvalidOperationException("Windows не подтвердила системные значения IPv4 TTL и IPv6 Hop Limit.");
            },
            false);

        await RefreshSnapshotAsync();
        if (succeeded)
            WindowsSettingsStatusText.Text = "Системные значения TTL / Hop Limit восстановлены и проверены.";
    }

    private async void RefreshTaskManager_Click(object sender, RoutedEventArgs e) =>
        await RefreshTaskManagerProcessesAsync();

    private async void TaskManagerPage_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.F5)
            return;

        e.Handled = true;
        await RefreshTaskManagerProcessesAsync();
    }

    private void LoadTaskManagerSettings()
    {
        _isLoadingTaskManagerSettings = true;
        try
        {
            if (File.Exists(TaskManagerSettingsFile))
            {
                foreach (var line in File.ReadAllLines(TaskManagerSettingsFile))
                {
                    var separator = line.IndexOf('=');
                    if (separator <= 0)
                        continue;

                    var key = line[..separator].Trim();
                    var value = line[(separator + 1)..].Trim();
                    switch (key)
                    {
                        case "nameDisplayMode" when int.TryParse(value, out var mode) && mode is >= 0 and <= 2:
                            _taskManagerNameDisplayMode = mode;
                            break;
                        case "onlyMb":
                            _taskManagerOnlyMb = value == "1";
                            break;
                        case "resourceIntervalMs" when double.TryParse(value, System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out var interval) && interval is >= 500 and <= 10000:
                            _resourceMonitorIntervalMs = Math.Round(interval / 100d) * 100d;
                            break;
                    }
                }
            }
        }
        catch
        {
            _taskManagerNameDisplayMode = 1;
            _taskManagerOnlyMb = false;
            _resourceMonitorIntervalMs = 1000;
        }

        TaskManagerDisplayNameCombo.SelectedIndex = _taskManagerNameDisplayMode;
        TaskManagerOnlyMbCheck.IsChecked = _taskManagerOnlyMb;
        ResourceMonitorUpdateIntervalSlider.Value = _resourceMonitorIntervalMs;
        ResourceMonitorUpdateIntervalText.Text = _resourceMonitorIntervalMs.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " мс";
        _isLoadingTaskManagerSettings = false;
    }

    private void SaveTaskManagerSettings()
    {
        try
        {
            var directory = Path.GetDirectoryName(TaskManagerSettingsFile)
                ?? throw new InvalidOperationException("Не удалось определить папку настроек диспетчера задач.");
            Directory.CreateDirectory(directory);
            File.WriteAllLines(TaskManagerSettingsFile, new[]
            {
                "nameDisplayMode=" + _taskManagerNameDisplayMode.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "onlyMb=" + (_taskManagerOnlyMb ? "1" : "0"),
                "resourceIntervalMs=" + _resourceMonitorIntervalMs.ToString("0", System.Globalization.CultureInfo.InvariantCulture)
            });
        }
        catch (Exception exception)
        {
            TaskManagerStatusText.Text = "Не удалось сохранить настройки диспетчера задач: " + exception.Message;
        }
    }

    private void TaskManagerSettings_Changed(object sender, RoutedEventArgs e)
    {
        if (_isLoadingTaskManagerSettings)
            return;

        if (TaskManagerDisplayNameCombo.SelectedIndex is >= 0 and <= 2)
            _taskManagerNameDisplayMode = TaskManagerDisplayNameCombo.SelectedIndex;
        _taskManagerOnlyMb = TaskManagerOnlyMbCheck.IsChecked == true;

        if (_taskManagerLastProcesses.Count > 0)
        {
            _taskManagerLastProcesses = _taskManagerLastProcesses
                .Select(process => process with
                {
                    DisplayName = GetTaskManagerDisplayName(process.ProcessId, process.Name),
                    MemoryText = FormatTaskManagerMemory(process.MemoryBytes)
                })
                .ToList();
            ApplyTaskManagerFilters();
        }

        SaveTaskManagerSettings();
    }

    private void ResourceMonitorUpdateInterval_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isLoadingTaskManagerSettings)
            return;

        _resourceMonitorIntervalMs = Math.Clamp(Math.Round(e.NewValue / 100d) * 100d, 500d, 10000d);
        if (_resourceMonitorTimer is not null)
            _resourceMonitorTimer.Interval = TimeSpan.FromMilliseconds(_resourceMonitorIntervalMs);

        ResourceMonitorUpdateIntervalText.Text = _resourceMonitorIntervalMs.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " мс";
        SaveTaskManagerSettings();
    }

    private string GetTaskManagerFriendlyName(int processId, string processName)
    {
        if (_taskManagerFriendlyNameCache.TryGetValue(processName, out var cached))
            return cached;

        var friendlyName = processName;
        try
        {
            using var process = Process.GetProcessById(processId);
            if (!string.Equals(process.ProcessName, processName, StringComparison.OrdinalIgnoreCase))
                return processName;

            var description = process.MainModule?.FileVersionInfo?.FileDescription;
            if (!string.IsNullOrWhiteSpace(description) &&
                !description.Equals(processName, StringComparison.OrdinalIgnoreCase))
                friendlyName = description.Trim();
        }
        catch
        {
            // Access to protected or elevated process modules may be denied; keep the system name.
        }

        _taskManagerFriendlyNameCache[processName] = friendlyName;
        return friendlyName;
    }

    private string GetTaskManagerDisplayName(int processId, string processName)
    {
        if (_taskManagerNameDisplayMode == 1)
            return processName;

        var friendlyName = GetTaskManagerFriendlyName(processId, processName);
        return _taskManagerNameDisplayMode == 2 && !friendlyName.Equals(processName, StringComparison.OrdinalIgnoreCase)
            ? friendlyName + " (" + processName + ")"
            : friendlyName;
    }

    private string FormatTaskManagerMemory(long memoryBytes)
    {
        if (memoryBytes <= 0)
            return "н/д";

        return _taskManagerOnlyMb
            ? (memoryBytes / 1048576d).ToString("F1", System.Globalization.CultureInfo.CurrentCulture) + " МБ"
            : FormatBytes(memoryBytes);
    }

    private async Task RefreshTaskManagerProcessesAsync()
    {
        if (_taskManagerRefreshInProgress)
            return;

        _taskManagerRefreshInProgress = true;
        try
        {
            var processes = await _service.ReadTaskManagerProcessesAsync();
            var sampledAt = DateTimeOffset.UtcNow;
            var views = new List<TaskManagerProcessView>(processes.Count);

            foreach (var process in processes)
            {
                var cpuText = "—";
                if (process.CpuTime is TimeSpan cpuTime)
                {
                    if (_taskManagerCpuSamples.TryGetValue(process.ProcessId, out var previous))
                    {
                        var elapsedMs = (sampledAt - previous.SampledAt).TotalMilliseconds;
                        var cpuMs = (cpuTime - previous.CpuTime).TotalMilliseconds;
                        if (elapsedMs > 0 && cpuMs >= 0)
                        {
                            var percent = Math.Clamp(cpuMs / (elapsedMs * Environment.ProcessorCount) * 100d, 0d, 100d);
                            cpuText = percent.ToString("F1", System.Globalization.CultureInfo.CurrentCulture) + "%";
                        }
                    }

                    _taskManagerCpuSamples[process.ProcessId] = (cpuTime, sampledAt);
                }
                else
                {
                    _taskManagerCpuSamples.Remove(process.ProcessId);
                }

                var memoryText = FormatTaskManagerMemory(process.MemoryBytes);
                var displayName = GetTaskManagerDisplayName(process.ProcessId, process.Name);
                views.Add(new TaskManagerProcessView(
                    process.ProcessId, process.Name, displayName, cpuText, memoryText, process.MemoryBytes, process.CanTerminate, process.IsResponding, process.IsHiddenByDefault));
            }

            var activeIds = processes.Select(process => process.ProcessId).ToHashSet();
            foreach (var staleId in _taskManagerCpuSamples.Keys.Where(id => !activeIds.Contains(id)).ToArray())
                _taskManagerCpuSamples.Remove(staleId);

            _taskManagerLastProcesses = views;
            ApplyTaskManagerFilters();
        }
        catch (Exception exception)
        {
            TaskManagerProcessesList.ItemsSource = null;
            TaskManagerEndProcessButton.IsEnabled = false;
            TaskManagerOpenLocationButton.IsEnabled = false;
            TaskManagerExcludeButton.IsEnabled = false;
            TaskManagerStatusText.Text = "Не удалось получить список процессов: " + exception.Message;
        }
        finally
        {
            _taskManagerRefreshInProgress = false;
        }
    }

    private void ApplyTaskManagerFilters()
    {
        if (TaskManagerProcessesList is null || TaskManagerSearchBox is null ||
            TaskManagerMemoryFilterCombo is null || TaskManagerGroupProcessesCheck is null ||
            TaskManagerOnlyNotRespondingCheck is null || TaskManagerShowHiddenProcessesCheck is null)
            return;

        var query = TaskManagerSearchBox.Text.Trim();
        var minimumMemory = 0L;
        if (TaskManagerMemoryFilterCombo.SelectedItem is ComboBoxItem filterItem &&
            long.TryParse(filterItem.Tag?.ToString(), System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var parsedMinimum))
            minimumMemory = parsedMinimum;

        var filtered = _taskManagerLastProcesses
            .Where(process => !_taskManagerExcludedNames.Contains(process.Name))
            .Where(process => process.MemoryBytes >= minimumMemory)
            .Where(process => TaskManagerShowHiddenProcessesCheck.IsChecked == true || !process.IsHiddenByDefault)
            .Where(process => TaskManagerOnlyNotRespondingCheck.IsChecked != true || process.IsResponding == false)
            .Where(process => string.IsNullOrWhiteSpace(query) ||
                process.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                process.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                process.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture).Contains(query, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var selectedPids = GetSelectedTaskManagerProcesses().Select(process => process.ProcessId).ToHashSet();
        var collectionView = System.Windows.Data.CollectionViewSource.GetDefaultView(filtered);
        collectionView.GroupDescriptions.Clear();
        if (TaskManagerGroupProcessesCheck.IsChecked == true)
            collectionView.GroupDescriptions.Add(new System.Windows.Data.PropertyGroupDescription(nameof(TaskManagerProcessView.Name)));

        _taskManagerSelectionUpdating = true;
        try
        {
            TaskManagerProcessesList.ItemsSource = collectionView;
            foreach (var process in filtered)
            {
                if (selectedPids.Contains(process.ProcessId))
                    TaskManagerProcessesList.SelectedItems.Add(process);
            }
        }
        finally
        {
            _taskManagerSelectionUpdating = false;
        }
        UpdateTaskManagerSelectionButtons();

        TaskManagerStatusText.Text = $"Показано: {filtered.Count} из {_taskManagerLastProcesses.Count}. Исключений: {_taskManagerExcludedNames.Count}. Обновлено: {DateTime.Now:HH:mm:ss}.";
        TaskManagerEndProcessButton.IsEnabled =
            TaskManagerProcessesList.SelectedItem is TaskManagerProcessView selected && selected.CanTerminate;
        TaskManagerOpenLocationButton.IsEnabled = TaskManagerProcessesList.SelectedItem is TaskManagerProcessView;
        TaskManagerExcludeButton.IsEnabled = TaskManagerProcessesList.SelectedItem is TaskManagerProcessView;
        TaskManagerClearExclusionsButton.IsEnabled = _taskManagerExcludedNames.Count > 0;
    }

    private void TaskManagerSearch_TextChanged(object sender, TextChangedEventArgs e) =>
        ApplyTaskManagerFilters();

    private void TaskManagerFilters_Changed(object sender, RoutedEventArgs e) =>
        ApplyTaskManagerFilters();

    private void TaskManagerTopmost_Click(object sender, RoutedEventArgs e)
    {
        var window = Window.GetWindow(this);
        if (window is null)
        {
            TaskManagerStatusText.Text = "Не удалось получить главное окно Assistant.";
            return;
        }

        _taskManagerTopmost = !_taskManagerTopmost;
        window.Topmost = _taskManagerTopmost;
        TaskManagerTopmostButton.Content = _taskManagerTopmost ? "Обычный режим" : "Поверх окон";
    }

    private void TaskManagerPause_Click(object sender, RoutedEventArgs e)
    {
        _taskManagerPaused = !_taskManagerPaused;
        if (_taskManagerPaused)
        {
            _taskManagerRefreshTimer?.Stop();
            TaskManagerPauseButton.Content = "Продолжить";
            TaskManagerStatusText.Text = "Автообновление приостановлено. Ручное обновление доступно.";
        }
        else
        {
            TaskManagerPauseButton.Content = "Пауза";
            if (TaskManagerPage.Visibility == Visibility.Visible)
                _taskManagerRefreshTimer?.Start();
            _ = RefreshTaskManagerProcessesAsync();
        }
    }

    private TaskManagerProcessView[] GetSelectedTaskManagerProcesses() =>
        TaskManagerProcessesList.SelectedItems.Cast<TaskManagerProcessView>().ToArray();

    private void TaskManagerProcessesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_taskManagerSelectionUpdating && _pendingTaskManagerTerminations is not null)
        {
            _pendingTaskManagerTerminations = null;
            TaskManagerConfirmPanel.Visibility = Visibility.Collapsed;
        }

        UpdateTaskManagerSelectionButtons();
    }

    private void UpdateTaskManagerSelectionButtons()
    {
        var selected = GetSelectedTaskManagerProcesses();
        TaskManagerEndProcessButton.IsEnabled = selected.Length > 0 && selected.All(item => item.CanTerminate) && !_operationInProgress;
        TaskManagerOpenLocationButton.IsEnabled = selected.Length == 1;
        TaskManagerExcludeButton.IsEnabled = selected.Length > 0;
    }

    private void EndTaskManagerProcess_Click(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedTaskManagerProcesses();
        if (selected.Length == 0 || selected.Any(item => !item.CanTerminate))
        {
            TaskManagerStatusText.Text = "Выберите только те процессы, которые разрешено завершить.";
            return;
        }

        _pendingTaskManagerTerminations = selected.ToList();
        TaskManagerConfirmText.Text = selected.Length == 1
            ? $"Завершить «{selected[0].Name}» (PID {selected[0].ProcessId})? Несохранённые данные могут быть потеряны."
            : $"Завершить выбранные процессы: {selected.Length}? Несохранённые данные этих приложений могут быть потеряны.";
        TaskManagerConfirmPanel.Visibility = Visibility.Visible;
    }

    private async void ConfirmEndTaskManagerProcess_Click(object sender, RoutedEventArgs e)
    {
        var selected = _pendingTaskManagerTerminations;
        _pendingTaskManagerTerminations = null;
        TaskManagerConfirmPanel.Visibility = Visibility.Collapsed;
        if (selected is null || selected.Count == 0 || selected.Any(item => !item.CanTerminate))
            return;

        var terminatedIds = new List<int>();
        var failures = new List<string>();
        var completed = await RunOperationAsync(
            $"Завершаем выбранные процессы: {selected.Count}...",
            async () =>
            {
                foreach (var item in selected)
                {
                    try
                    {
                        await _service.TerminateTaskManagerProcessAsync(item.ProcessId, item.Name);
                        terminatedIds.Add(item.ProcessId);
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        failures.Add($"{item.Name} (PID {item.ProcessId}): {exception.Message}");
                    }
                }

                if (failures.Count > 0)
                    throw new InvalidOperationException(
                        $"Завершено {terminatedIds.Count} из {selected.Count} процессов. " +
                        string.Join("; ", failures.Take(6)));
            },
            false);

        foreach (var processId in terminatedIds)
            _taskManagerCpuSamples.Remove(processId);

        var resultMessage = completed
            ? $"Завершено процессов: {terminatedIds.Count}."
            : $"Завершено {terminatedIds.Count} из {selected.Count} процессов. Подробности ошибок указаны выше.";
        await RefreshTaskManagerProcessesAsync();
        TaskManagerStatusText.Text = resultMessage;
    }

    private void CancelEndTaskManagerProcess_Click(object sender, RoutedEventArgs e)
    {
        _pendingTaskManagerTerminations = null;
        TaskManagerConfirmPanel.Visibility = Visibility.Collapsed;
    }

    private void TaskManagerOpenLocation_Click(object sender, RoutedEventArgs e)
    {
        if (GetSelectedTaskManagerProcesses() is not { Length: 1 } selectedItems)
            return;
        var selected = selectedItems[0];

        try
        {
            using var process = Process.GetProcessById(selected.ProcessId);
            var filePath = process.MainModule?.FileName;
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                throw new InvalidOperationException("Путь к исполняемому файлу недоступен для этого процесса.");

            var startInfo = new ProcessStartInfo("explorer.exe") { UseShellExecute = false, CreateNoWindow = true };
            startInfo.ArgumentList.Add("/select," + filePath);
            Process.Start(startInfo);
        }
        catch (Exception exception)
        {
            TaskManagerStatusText.Text = "Не удалось открыть расположение файла: " + exception.Message;
        }
    }

    private void TaskManagerExcludeSelected_Click(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedTaskManagerProcesses();
        if (selected.Length == 0)
            return;

        foreach (var item in selected)
            _taskManagerExcludedNames.Add(item.Name);
        SaveTaskManagerProcessExclusions();
        ApplyTaskManagerFilters();
    }

    private void TaskManagerClearExclusions_Click(object sender, RoutedEventArgs e)
    {
        _taskManagerExcludedNames.Clear();
        SaveTaskManagerProcessExclusions();
        ApplyTaskManagerFilters();
    }

    private void LoadTaskManagerProcessExclusions()
    {
        _taskManagerExcludedNames.Clear();
        try
        {
            if (!File.Exists(TaskManagerExclusionsFile))
                return;

            foreach (var line in File.ReadAllLines(TaskManagerExclusionsFile))
            {
                var name = line.Trim();
                if (name.Length is > 0 and <= 128 &&
                    !name.Contains(Path.DirectorySeparatorChar) &&
                    !name.Contains(Path.AltDirectorySeparatorChar))
                    _taskManagerExcludedNames.Add(name);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _taskManagerExcludedNames.Clear();
        }
    }

    private void SaveTaskManagerProcessExclusions()
    {
        try
        {
            var directory = Path.GetDirectoryName(TaskManagerExclusionsFile)
                ?? throw new InvalidOperationException("Не удалось определить каталог настроек Assistant.");
            Directory.CreateDirectory(directory);
            File.WriteAllLines(TaskManagerExclusionsFile, _taskManagerExcludedNames.OrderBy(name => name, StringComparer.OrdinalIgnoreCase));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            TaskManagerStatusText.Text = "Не удалось сохранить исключения: " + exception.Message;
        }
    }

    private async Task RefreshPagingFileStateAsync()
    {
        PagingFileStatusText.Text = "Читаем конфигурацию файла подкачки...";
        DisablePagingFileButton.IsEnabled = false;
        RestorePagingFileButton.IsEnabled = false;
        try
        {
            var state = await _service.ReadPagingFileStateAsync();
            var hasBackup = _service.HasPagingFileBackup;
            PagingFileStatusText.Text = state switch
            {
                "AUTOMATIC" => "Файл подкачки управляется Windows автоматически.",
                "DISABLED" => "Автоматическое управление выключено, настроенные файлы подкачки отсутствуют.",
                "CUSTOM" => "Используется пользовательская конфигурация файла подкачки.",
                _ => "Неизвестное состояние файла подкачки: " + state
            };
            if (hasBackup)
                PagingFileStatusText.Text += " Резервная копия исходной конфигурации Assistant доступна.";
            DisablePagingFileButton.IsEnabled = !_operationInProgress && !hasBackup && (state is "AUTOMATIC" or "CUSTOM");
            RestorePagingFileButton.IsEnabled = !_operationInProgress && hasBackup;
        }
        catch (Exception exception)
        {
            PagingFileStatusText.Text = "Не удалось прочитать состояние файла подкачки: " + exception.Message;
            DisablePagingFileButton.IsEnabled = false;
            RestorePagingFileButton.IsEnabled = false;
        }
    }

    private async void DisablePagingFile_Click(object sender, RoutedEventArgs e)
    {
        var confirmation = MessageBox.Show(
            "Отключение файла подкачки может привести к нехватке виртуальной памяти, аварийному завершению приложений и невозможности создать полный дамп сбоя Windows. Продолжить? Assistant сохранит текущую конфигурацию для восстановления.",
            "Assistant — отключение файла подкачки",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirmation != MessageBoxResult.Yes)
            return;

        var changed = await RunOperationAsync(
            "Сохраняем конфигурацию и отключаем файл подкачки...",
            _service.DisablePagingFileAsync,
            false);
        await RefreshPagingFileStateAsync();
        if (changed)
            PagingFileStatusText.Text += " Изменение сохранено; для применения требуется перезагрузка.";
    }

    private async void RestorePagingFile_Click(object sender, RoutedEventArgs e)
    {
        var changed = await RunOperationAsync(
            "Восстанавливаем сохранённую конфигурацию файла подкачки...",
            _service.RestorePagingFileAsync,
            false);
        await RefreshPagingFileStateAsync();
        if (changed)
            PagingFileStatusText.Text += " Исходная конфигурация восстановлена; для применения требуется перезагрузка.";
    }

    private async void CheckBootLog_Click(object sender, RoutedEventArgs e)
    {
        BootLogStatusText.Text = "Запрашиваем права для проверки BCD...";
        try
        {
            var enabled = await _service.ReadBootLogEnabledAsync();
            BootLogStatusText.Text = enabled
                ? "Журнал загрузки включён в BCD."
                : "Журнал загрузки отключён в BCD.";
        }
        catch (Exception exception)
        {
            BootLogStatusText.Text = "Не удалось проверить BCD: " + exception.Message;
        }
    }

    private async Task SetBootLogAsync(bool enabled)
    {
        var changed = await RunOperationAsync(
            enabled ? "Включаем журнал загрузки Windows..." : "Отключаем журнал загрузки Windows...",
            () => _service.SetBootLogEnabledAsync(enabled),
            false);
        BootLogStatusText.Text = changed
            ? (enabled
                ? "Журнал загрузки включён; значение проверено внутри операции BCD."
                : "Журнал загрузки отключён; значение проверено внутри операции BCD.")
            : "Состояние не изменено или не подтверждено. Проверьте сообщение операции.";
    }

    private async void EnableBootLog_Click(object sender, RoutedEventArgs e) => await SetBootLogAsync(true);
    private async void DisableBootLog_Click(object sender, RoutedEventArgs e) => await SetBootLogAsync(false);

    private Task RefreshEdgeUpdateStateAsync()
    {
        var hasBackup = _service.HasEdgeUpdateDisableBackup();
        DisableEdgeUpdatesButton.IsEnabled = !_operationInProgress && !hasBackup;
        RestoreEdgeUpdatesButton.IsEnabled = !_operationInProgress && hasBackup;
        EdgeUpdateStatusText.Text = hasBackup
            ? "Обновления Edge отключены Assistant. Исходные параметры служб, задач и реестра сохранены."
            : "Assistant не отключала обновления Edge. Внешние изменения этим переключателем не управляются.";
        return Task.CompletedTask;
    }

    private async void DisableEdgeUpdates_Click(object sender, RoutedEventArgs e)
    {
        var confirmation = MessageBox.Show(
            "Будут остановлены и отключены службы Edge Update, задачи автоматического обновления и политики автообновления. Браузер, WebView2 и пользовательские данные не удаляются. Исходные параметры сохраняются для восстановления. Продолжить?",
            "Assistant — отключение обновлений Edge",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirmation != MessageBoxResult.Yes)
            return;

        var changed = await RunOperationAsync(
            "Отключаем службы и задачи обновления Microsoft Edge...",
            _service.DisableEdgeUpdatesAsync,
            false);
        EdgeUpdateStatusText.Text = changed
            ? "Службы, задачи и политики обновления Edge отключены; исходные параметры сохранены."
            : "Отключение обновлений Edge не подтверждено. Проверьте сообщение операции.";
        await RefreshEdgeUpdateStateAsync();
    }

    private async void RestoreEdgeUpdates_Click(object sender, RoutedEventArgs e)
    {
        var restored = await RunOperationAsync(
            "Восстанавливаем исходные параметры обновлений Microsoft Edge...",
            _service.RestoreEdgeUpdatesAsync,
            false);
        EdgeUpdateStatusText.Text = restored
            ? "Исходные режимы служб, состояния задач и политики обновлений Edge восстановлены."
            : "Восстановление обновлений Edge не подтверждено. Резервная копия сохранена для повторной попытки.";
        await RefreshEdgeUpdateStateAsync();
    }

    private async void UninstallEdge_Click(object sender, RoutedEventArgs e)
    {
        var confirmation = MessageBox.Show(
            "Будет запущен штатный деинсталлятор Microsoft Edge. Windows может запретить удаление браузера в зависимости от версии и политики системы. WebView2 Runtime не удаляется. Продолжить?",
            "Assistant — удаление Microsoft Edge",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirmation != MessageBoxResult.Yes)
            return;

        var removed = await RunOperationAsync(
            "Запускаем штатное удаление Microsoft Edge...",
            _service.UninstallMicrosoftEdgeAsync,
            false);
        EdgeStatusText.Text = removed
            ? "Деинсталлятор завершился, отсутствие браузера проверено."
            : "Удаление не подтверждено. Проверьте сообщение операции и ограничения Windows.";
    }

    private void ReinstallEdge_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://www.microsoft.com/edge/download")
            {
                UseShellExecute = true
            });
            EdgeStatusText.Text = "Открыта официальная страница загрузки Microsoft Edge.";
        }
        catch (Exception exception)
        {
            EdgeStatusText.Text = "Не удалось открыть страницу загрузки: " + exception.Message;
        }
    }

    private async void EnableLegacyBootMenu_Click(object sender, RoutedEventArgs e)
    {
        var changed = await RunOperationAsync(
            "Включаем классическое меню загрузки...",
            () => _service.SetLegacyBootMenuAsync(true),
            false);
        LegacyBootMenuStatusText.Text = changed
            ? "Legacy задано в BCD. Требуется перезагрузка."
            : "Не удалось изменить BCD. Проверьте сообщение выше.";
        await RefreshLegacyBootMenuStateAsync();
    }

    private async void DisableLegacyBootMenu_Click(object sender, RoutedEventArgs e)
    {
        var changed = await RunOperationAsync(
            "Возвращаем стандартное меню загрузки...",
            () => _service.SetLegacyBootMenuAsync(false),
            false);
        LegacyBootMenuStatusText.Text = changed
            ? "Standard задано в BCD. Требуется перезагрузка."
            : "Не удалось изменить BCD. Проверьте сообщение выше.";
        await RefreshLegacyBootMenuStateAsync();
    }

    private async void BlockDomain_Click(object sender, RoutedEventArgs e)
    {
        var domains = BlockedDomainInput.Text;
        var count = domains.Split(new[] { '\r', '\n', ',' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(value => value.Trim()).Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var changed = await RunOperationAsync(
            $"Добавляем {count} домен(ов) в системный hosts-файл...",
            () => _service.BlockDomainsAsync(domains),
            false);
        DomainBlockStatusText.Text = changed
            ? $"Проверена блокировка для {count} домен(ов). Может потребоваться очистка DNS-кэша."
            : "Список заблокирован не полностью или не изменён. Проверьте сообщение выше.";
    }

    private async void UnblockDomain_Click(object sender, RoutedEventArgs e)
    {
        var domains = BlockedDomainInput.Text;
        var count = domains.Split(new[] { '\r', '\n', ',' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(value => value.Trim()).Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var changed = await RunOperationAsync(
            $"Снимаем блокировку с {count} домен(ов)...",
            () => _service.UnblockDomainsAsync(domains),
            false);
        DomainBlockStatusText.Text = changed
            ? $"Проверено снятие блокировки для {count} домен(ов). Домены без записей Assistant не изменялись."
            : "Список разблокирован не полностью или не изменён. Проверьте сообщение выше.";
    }

    private void LoadYandexDomains_Click(object sender, RoutedEventArgs e)
    {
        BlockedDomainInput.Text = string.Join(Environment.NewLine, YandexBlockDomains);
        DomainBlockStatusText.Text = $"Загружен список из {YandexBlockDomains.Length} доменов. Нажмите «Заблокировать список» для применения.";
    }

    private void SelectUwpGroup_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string group)
            return;

        var packageNames = group switch
        {
            "Bloatware" => UwpBloatwarePackageNames,
            "Popular" => UwpPopularPackageNames,
            _ => null
        };
        if (packageNames is null)
            return;

        UwpAppsList.SelectedItems.Clear();
        var matches = UwpAppsList.Items
            .OfType<UwpAppEntry>()
            .Where(app => app.IsInstalled && packageNames.Contains(app.Name))
            .ToArray();

        foreach (var app in matches)
            UwpAppsList.SelectedItems.Add(app);

        UwpStatusText.Text = matches.Length == 0
            ? "В текущей учётной записи нет установленных приложений группы «" + group + "»."
            : "Выбрано приложений группы «" + group + "»: " + matches.Length +
              ". Пакеты, отсутствующие в системе, пропущены.";
    }

    private void ClearUwpSelection_Click(object sender, RoutedEventArgs e)
    {
        UwpAppsList.SelectedItems.Clear();
        UwpStatusText.Text = "Выделение приложений снято.";
    }

    private async void RefreshUwpApps_Click(object sender, RoutedEventArgs e) =>
        await RefreshUwpAppsAsync();

    private async Task RefreshUwpAppsAsync()
    {
        UwpAppsList.ItemsSource = null;
        RemoveSelectedUwpAppButton.IsEnabled = false;
        UwpStatusText.Text = "Получаем список пакетов...";
        try
        {
            var installedApps = await _service.GetUwpAppsAsync();
            var installedNames = installedApps.Select(app => app.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _removedUwpPackages.ExceptWith(installedNames);
            SaveRemovedUwpPackages();
            var removedApps = _removedUwpPackages
                .Where(name => !installedNames.Contains(name))
                .Select(name => new UwpAppEntry(name, string.Empty, false));
            var apps = installedApps.Concat(removedApps)
                .OrderBy(app => app.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(app => app.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            UwpAppsList.ItemsSource = apps;
            UwpStatusText.Text = apps.Length == 0
                ? "Пакеты не найдены."
                : $"Найдено установленных: {installedApps.Count}. Уже удалено: {apps.Length - installedApps.Count}.";
        }
        catch (Exception exception)
        {
            UwpStatusText.Text = "Не удалось получить список: " + exception.Message;
        }
    }

    private UwpAppEntry[] GetSelectedInstalledUwpApps() =>
        UwpAppsList.SelectedItems.Cast<UwpAppEntry>().Where(item => item.IsInstalled).ToArray();

    private void RemoveSelectedUwpApp_Click(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedInstalledUwpApps();
        if (selected.Length == 0)
        {
            UwpStatusText.Text = "Выберите хотя бы одно установленное приложение. Уже удалённые элементы недоступны для повторного удаления.";
            return;
        }

        UwpRemovalConfirmText.Text =
            $"Будет удалено приложений: {selected.Length}. Удаление затронет только текущую учётную запись Windows. " +
            "Некоторые встроенные приложения могут зависеть от системных компонентов. Продолжить?";
        UwpRemovalConfirmPanel.Visibility = Visibility.Visible;
    }

    private void CancelUwpRemoval_Click(object sender, RoutedEventArgs e) =>
        UwpRemovalConfirmPanel.Visibility = Visibility.Collapsed;

    private async void ConfirmRemoveSelectedUwpApp_Click(object sender, RoutedEventArgs e)
    {
        UwpRemovalConfirmPanel.Visibility = Visibility.Collapsed;
        var selected = GetSelectedInstalledUwpApps();
        if (selected.Length == 0)
            return;

        var packageNames = selected.Select(item => item.Name).ToArray();
        var removed = await RunOperationAsync(
            $"Удаляем {packageNames.Length} пакет(ов) для текущего пользователя...",
            () => _service.RemoveUwpAppsAsync(packageNames),
            false);

        var partiallyRemoved = new List<string>();
        if (removed)
        {
            _removedUwpPackages.UnionWith(packageNames);
        }
        else
        {
            try
            {
                var installedNames = (await _service.GetUwpAppsAsync())
                    .Select(item => item.Name)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var packageName in packageNames)
                {
                    if (!installedNames.Contains(packageName))
                    {
                        _removedUwpPackages.Add(packageName);
                        partiallyRemoved.Add(packageName);
                    }
                }
                if (partiallyRemoved.Count > 0)
                    SaveRemovedUwpPackages();
            }
            catch
            {
                // Keep the original operation error visible if a follow-up read also fails.
            }
        }

        await RefreshUwpAppsAsync();
        if (partiallyRemoved.Count > 0)
            UwpStatusText.Text = $"Удалено частично: {partiallyRemoved.Count} из {packageNames.Length}. Успешно удалённые пакеты отмечены в истории.";
    }

    private async Task RefreshOneDriveStatusAsync()
    {
        OneDriveStatusText.Text = "Проверяем состояние клиента OneDrive...";
        OneDriveRemoveButton.IsEnabled = false;
        try
        {
            var installed = await _service.IsOneDriveClientInstalledAsync();
            OneDriveStatusText.Text = installed
                ? "Клиент OneDrive обнаружен. Удаление не затрагивает папку синхронизации и пользовательские файлы."
                : "Исполняемый файл клиента OneDrive не обнаружен.";
            OneDriveRemoveButton.IsEnabled = installed && !_operationInProgress;
        }
        catch (Exception exception)
        {
            OneDriveStatusText.Text = "Не удалось проверить OneDrive: " + exception.Message;
        }
    }

    private void RemoveOneDrive_Click(object sender, RoutedEventArgs e) =>
        OneDriveConfirmationPanel.Visibility = Visibility.Visible;

    private void CancelOneDriveRemoval_Click(object sender, RoutedEventArgs e) =>
        OneDriveConfirmationPanel.Visibility = Visibility.Collapsed;

    private async void ConfirmRemoveOneDrive_Click(object sender, RoutedEventArgs e)
    {
        OneDriveConfirmationPanel.Visibility = Visibility.Collapsed;
        var removed = await RunOperationAsync(
            "Удаляем клиент синхронизации OneDrive, сохраняя пользовательскую папку...",
            _service.UninstallOneDriveAsync,
            false);
        if (removed)
            OneDriveStatusText.Text = "Клиент OneDrive удалён. Папка синхронизации и пользовательские файлы не удалялись.";
        await RefreshOneDriveStatusAsync();
    }

    private void UwpAppsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UwpRemovalConfirmPanel.Visibility = Visibility.Collapsed;
        RemoveSelectedUwpAppButton.IsEnabled = GetSelectedInstalledUwpApps().Length > 0 && !_operationInProgress;
    }

    private void LoadRemovedUwpPackages()
    {
        try
        {
            if (File.Exists(RemovedPackagesFile))
                _removedUwpPackages.UnionWith(File.ReadAllLines(RemovedPackagesFile).Where(line => !string.IsNullOrWhiteSpace(line)));
        }
        catch
        {
            UwpStatusText.Text = "Не удалось загрузить историю удалённых приложений.";
        }
    }

    private void SaveRemovedUwpPackages()
    {
        try
        {
            var directory = Path.GetDirectoryName(RemovedPackagesFile)!;
            Directory.CreateDirectory(directory);
            File.WriteAllLines(RemovedPackagesFile, _removedUwpPackages.OrderBy(name => name, StringComparer.OrdinalIgnoreCase));
        }
        catch
        {
            UwpStatusText.Text = "Не удалось сохранить историю удалённых приложений.";
        }
    }

    private void ShutdownPreset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button ||
            !int.TryParse(button.Tag?.ToString(), System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var totalMinutes) ||
            totalMinutes is not (10 or 30 or 60 or 120 or 240 or 360))
            return;

        ShutdownHoursInput.Text = (totalMinutes / 60).ToString(System.Globalization.CultureInfo.InvariantCulture);
        ShutdownMinutesInput.Text = (totalMinutes % 60).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private async void ScheduleShutdown_Click(object sender, RoutedEventArgs e) =>
        await ScheduleSystemShutdownAsync(restart: false);

    private async void ScheduleRestart_Click(object sender, RoutedEventArgs e) =>
        await ScheduleSystemShutdownAsync(restart: true);

    private async Task ScheduleSystemShutdownAsync(bool restart)
    {
        if (_shutdownOperationBusy)
            return;

        if (_shutdownCountdownTimer is not null)
        {
            WindowsSettingsStatusText.Text = "Сначала отмените текущее расписание, затем создайте новое.";
            return;
        }

        if (!int.TryParse(ShutdownHoursInput.Text, out var hours) ||
            !int.TryParse(ShutdownMinutesInput.Text, out var minutes) ||
            hours < 0 || hours > 168 || minutes < 0 || minutes > 59)
        {
            WindowsSettingsStatusText.Text = "Укажите часы от 0 до 168 и минуты от 0 до 59.";
            return;
        }

        var totalSeconds = ((long)hours * 60 + minutes) * 60;
        if (totalSeconds < 60 || totalSeconds > 7L * 24 * 60 * 60)
        {
            WindowsSettingsStatusText.Text = "Таймер должен быть установлен минимум на 1 минуту и максимум на 7 дней.";
            return;
        }

        var actionName = restart ? "перезагрузку" : "выключение";
        if (MessageBox.Show(
            $"Windows выполнит {actionName} через {hours} ч. {minutes} мин. Сохраните открытые документы. Продолжить?",
            "Подтверждение системного действия",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        _shutdownOperationBusy = true;
        CancelShutdownButton.IsEnabled = false;
        try
        {
            await _service.ScheduleShutdownAsync((int)totalSeconds, restart);
            _shutdownIsRestart = restart;
            _shutdownDeadline = DateTimeOffset.Now.AddSeconds(totalSeconds);
            ShutdownActionText.Text = restart ? "Запланирована перезагрузка Windows." : "Запланировано выключение Windows.";
            var stateSaved = SaveShutdownScheduleState();
            StartShutdownCountdown();
            WindowsSettingsStatusText.Text = stateSaved
                ? "Системное расписание создано командой Windows."
                : "Windows создала расписание, но Assistant не смог сохранить его для восстановления интерфейса после повторного запуска.";
        }
        catch (Exception exception)
        {
            StopShutdownCountdown();
            ShutdownCountdownText.Text = "Не удалось создать расписание.";
            ShutdownActionText.Text = exception.Message;
            WindowsSettingsStatusText.Text = "Ошибка планирования: " + exception.Message;
        }
        finally
        {
            _shutdownOperationBusy = false;
            CancelShutdownButton.IsEnabled = _shutdownCountdownTimer is not null;
        }
    }

    private bool SaveShutdownScheduleState()
    {
        try
        {
            var directory = Path.GetDirectoryName(ShutdownScheduleFile)!;
            Directory.CreateDirectory(directory);
            File.WriteAllLines(ShutdownScheduleFile, new[]
            {
                _shutdownDeadline.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                _shutdownIsRestart.ToString(System.Globalization.CultureInfo.InvariantCulture)
            });
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private void RestoreShutdownScheduleState()
    {
        try
        {
            if (!File.Exists(ShutdownScheduleFile))
                return;

            var lines = File.ReadAllLines(ShutdownScheduleFile);
            if (lines.Length != 2 ||
                !DateTimeOffset.TryParse(lines[0], System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var deadline) ||
                !bool.TryParse(lines[1], out var restart))
            {
                ClearShutdownScheduleState();
                return;
            }

            if (deadline <= DateTimeOffset.Now)
            {
                ClearShutdownScheduleState();
                ShutdownCountdownText.Text = "Сохранённое расписание уже истекло.";
                ShutdownActionText.Text = "Windows могла уже выполнить действие или расписание было отменено.";
                return;
            }

            _shutdownDeadline = deadline;
            _shutdownIsRestart = restart;
            ShutdownActionText.Text = restart ? "Восстановлено расписание перезагрузки Windows." : "Восстановлено расписание выключения Windows.";
            StartShutdownCountdown();
            CancelShutdownButton.IsEnabled = true;
        }
        catch (IOException)
        {
            ShutdownCountdownText.Text = "Не удалось восстановить состояние таймера.";
        }
        catch (UnauthorizedAccessException)
        {
            ShutdownCountdownText.Text = "Нет доступа к сохранённому состоянию таймера.";
        }
    }

    private void ClearShutdownScheduleState()
    {
        try
        {
            if (File.Exists(ShutdownScheduleFile))
                File.Delete(ShutdownScheduleFile);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void StartShutdownCountdown()
    {
        StopShutdownCountdown();
        _shutdownCountdownTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _shutdownCountdownTimer.Tick += ShutdownCountdownTimer_Tick;
        _shutdownCountdownTimer.Start();
        UpdateShutdownCountdown();
    }

    private void ShutdownCountdownTimer_Tick(object? sender, EventArgs e) => UpdateShutdownCountdown();

    private void UpdateShutdownCountdown()
    {
        var remaining = _shutdownDeadline - DateTimeOffset.Now;
        if (remaining <= TimeSpan.Zero)
        {
            ShutdownCountdownText.Text = "Время выполнения наступило.";
            ShutdownActionText.Text = _shutdownIsRestart ? "Windows начинает перезагрузку." : "Windows начинает выключение.";
            StopShutdownCountdown();
            ClearShutdownScheduleState();
            return;
        }

        var totalHours = (int)Math.Floor(remaining.TotalHours);
        ShutdownCountdownText.Text = $"Осталось: {totalHours:D2}:{remaining.Minutes:D2}:{remaining.Seconds:D2}";
        ShutdownActionText.Text = _shutdownIsRestart ? "Ожидается перезагрузка Windows." : "Ожидается выключение Windows.";
    }

    private void StopShutdownCountdown()
    {
        if (_shutdownCountdownTimer is null)
            return;

        _shutdownCountdownTimer.Stop();
        _shutdownCountdownTimer.Tick -= ShutdownCountdownTimer_Tick;
        _shutdownCountdownTimer = null;
        CancelShutdownButton.IsEnabled = false;
    }

    private async void CancelShutdown_Click(object sender, RoutedEventArgs e)
    {
        if (_shutdownOperationBusy || _shutdownCountdownTimer is null)
            return;

        _shutdownOperationBusy = true;
        CancelShutdownButton.IsEnabled = false;
        try
        {
            await _service.CancelScheduledShutdownAsync();
            StopShutdownCountdown();
            ClearShutdownScheduleState();
            ShutdownCountdownText.Text = "Расписание отменено.";
            ShutdownActionText.Text = "Windows подтвердила отмену команды.";
            WindowsSettingsStatusText.Text = "Системное расписание выключения/перезагрузки отменено.";
        }
        catch (Exception exception)
        {
            ShutdownActionText.Text = "Не удалось отменить расписание: " + exception.Message;
            WindowsSettingsStatusText.Text = "Ошибка отмены таймера: " + exception.Message;
            CancelShutdownButton.IsEnabled = true;
        }
        finally
        {
            _shutdownOperationBusy = false;
        }
    }

}
