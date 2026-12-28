using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace Assistant;

public partial class ForNewWindowsPanel : UserControl
{
    private readonly WingetPackageService _packageService = new();
    private readonly List<PackageEntry> _entries =
        WingetPackageService.Packages.Select(package => new PackageEntry(package)).ToList();
    private string _selectedCategory = "Браузеры";
    private bool _operationInProgress;
    private bool _initialScanStarted;

    public ForNewWindowsPanel()
    {
        InitializeComponent();
        RefreshPackages();
        Loaded += ForNewWindowsPanel_Loaded;
    }

    private async void ForNewWindowsPanel_Loaded(object sender, RoutedEventArgs e)
    {
        if (_initialScanStarted) return;
        _initialScanStarted = true;
        await RefreshInstallationStatesAsync();
    }

    private void BrowsersCategory_Click(object sender, RoutedEventArgs e) => SelectCategory("Браузеры");
    private void ProgramsCategory_Click(object sender, RoutedEventArgs e) => SelectCategory("Программы");
    private void LibrariesCategory_Click(object sender, RoutedEventArgs e) => SelectCategory("Библиотеки");
    private void SoftwareCategory_Click(object sender, RoutedEventArgs e) => SelectCategory("Софты");

    private void SelectCategory(string category)
    {
        if (_operationInProgress) return;
        _selectedCategory = category;
        var activeBackground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(40, 22, 59));
        var inactiveBackground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(11, 8, 16));
        var activeBorder = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(86, 52, 119));
        var inactiveBorder = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(48, 36, 59));
        var activeForeground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(240, 229, 255));
        var inactiveForeground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(191, 180, 201));

        foreach (var (button, isSelected) in new[]
        {
            (BrowsersCategoryButton, category == "Браузеры"),
            (ProgramsCategoryButton, category == "Программы"),
            (LibrariesCategoryButton, category == "Библиотеки"),
            (SoftwareCategoryButton, category == "Софты")
        })
        {
            button.Background = isSelected ? activeBackground : inactiveBackground;
            button.BorderBrush = isSelected ? activeBorder : inactiveBorder;
            button.Foreground = isSelected ? activeForeground : inactiveForeground;
        }
        RefreshPackages();
    }

    private void RefreshPackages()
    {
        CategoryTitleText.Text = _selectedCategory;
        CategoryDescriptionText.Text = _selectedCategory switch
        {
            "Браузеры" => "Браузеры для разных задач и предпочтений.",
            "Программы" => "Повседневные приложения для общения, работы и развлечений.",
            "Библиотеки" => "DirectX, Visual C++, .NET и игровые runtime-компоненты для совместимости приложений.",
            _ => "Утилиты, инструменты и программы для настройки Windows и ПК."
        };

        var searchQuery = PackageSearchBox?.Text?.Trim() ?? string.Empty;
        var isSearching = searchQuery.Length > 0;
        var matchingPackages = isSearching
            ? _entries.Where(entry =>
                entry.Package.Name.Contains(searchQuery, StringComparison.OrdinalIgnoreCase) ||
                entry.Package.Description.Contains(searchQuery, StringComparison.OrdinalIgnoreCase) ||
                entry.Package.PackageId.Contains(searchQuery, StringComparison.OrdinalIgnoreCase) ||
                entry.Package.Category.Contains(searchQuery, StringComparison.OrdinalIgnoreCase) ||
                entry.Package.Section.Contains(searchQuery, StringComparison.OrdinalIgnoreCase)).ToList()
            : _entries.Where(entry => entry.Package.Category == _selectedCategory).ToList();

        var installedPackages = matchingPackages
            .Where(entry => entry.IsStateKnown && entry.IsInstalled)
            .ToList();
        var availablePackages = matchingPackages
            .Where(entry => !entry.IsStateKnown || !entry.IsInstalled)
            .ToList();

        ClearPackageSearchButton.Visibility = isSearching ? Visibility.Visible : Visibility.Collapsed;
        SearchEmptyText.Visibility = isSearching && matchingPackages.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        InstalledPackagesSection.Visibility = installedPackages.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        InstalledPackagesItemsControl.ItemsSource = installedPackages;
        AvailablePackagesTitle.Visibility = availablePackages.Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (!isSearching && _selectedCategory == "Библиотеки")
        {
            PackagesItemsControl.Visibility = Visibility.Collapsed;
            SoftwareSitesSection.Visibility = Visibility.Collapsed;
            LibrarySectionsItemsControl.Visibility = Visibility.Visible;

            var sectionOrder = new[]
            {
                "Базовые компоненты",
                "Игровые библиотеки",
                "Среды выполнения Windows",
                "Совместимость и дополнительные среды"
            };
            var sections = sectionOrder
                .Select(section => new
                {
                    Name = section,
                    Packages = availablePackages
                        .Where(entry => entry.Package.Section == section)
                        .ToList()
                })
                .Where(section => section.Packages.Count > 0)
                .ToList();

            LibrarySectionsItemsControl.ItemsSource = sections;
        }
        else if (!isSearching && _selectedCategory == "Софты")
        {
            LibrarySectionsItemsControl.Visibility = Visibility.Collapsed;
            PackagesItemsControl.Visibility = Visibility.Visible;

            var installablePackages = availablePackages
                .Where(entry => !entry.Package.IsExternalLink)
                .ToList();
            var officialSites = availablePackages
                .Where(entry => entry.Package.IsExternalLink)
                .ToList();

            PackagesItemsControl.ItemsSource = installablePackages;
            AvailablePackagesTitle.Visibility = installablePackages.Count > 0
                ? Visibility.Visible
                : Visibility.Collapsed;
            SoftwareSitesItemsControl.ItemsSource = officialSites;
            SoftwareSitesSection.Visibility = officialSites.Count > 0
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
        else
        {
            LibrarySectionsItemsControl.Visibility = Visibility.Collapsed;
            SoftwareSitesSection.Visibility = Visibility.Collapsed;
            PackagesItemsControl.Visibility = Visibility.Visible;
            PackagesItemsControl.ItemsSource = availablePackages;
        }
    }

    private void PackageSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (IsLoaded)
            RefreshPackages();
    }

    private void ClearPackageSearch_Click(object sender, RoutedEventArgs e)
    {
        PackageSearchBox.Clear();
        PackageSearchBox.Focus();
    }

    private async void RefreshStatus_Click(object sender, RoutedEventArgs e) =>
        await RefreshInstallationStatesAsync();

    private async Task RefreshInstallationStatesAsync()
    {
        if (_operationInProgress) return;
        _operationInProgress = true;
        RefreshStatusButton.IsEnabled = false;
        InstallStatusText.Text = "Проверка установленных приложений и библиотек…";
        foreach (var entry in _entries)
        {
            entry.IsStateKnown = false;
            entry.IsBusy = false;
        }

        try
        {
            var installedIds = await _packageService.GetInstalledPackageIdsAsync();
            foreach (var entry in _entries)
            {
                entry.IsInstalled = !entry.Package.IsExternalLink && installedIds.Contains(entry.Package.PackageId);
                entry.IsRemovable = !entry.Package.IsExternalLink && entry.Package.PackageId != "Assistant.DotNetFramework35" &&
                    entry.Package.PackageId != "Microsoft.DirectX";
                entry.IsStateKnown = true;
            }
            RefreshPackages();
            var installableEntries = _entries.Where(entry => !entry.Package.IsExternalLink).ToList();
            var count = installableEntries.Count(entry => entry.IsInstalled);
            InstallStatusText.Text = $"Проверка завершена. Установлено из каталога: {count} из {installableEntries.Count} устанавливаемых пакетов.";
        }
        catch (System.ComponentModel.Win32Exception)
        {
            InstallStatusText.Text = "WinGet не найден. Установите или обновите «Установщик приложений» (App Installer), затем повторите проверку.";
        }
        catch (Exception ex)
        {
            InstallStatusText.Text = $"Не удалось проверить установленные пакеты: {ex.Message}";
        }
        finally
        {
            _operationInProgress = false;
            RefreshStatusButton.IsEnabled = true;
        }
    }

    private async void InstallPackage_Click(object sender, RoutedEventArgs e)
    {
        if (_operationInProgress || sender is not Button button ||
            button.Tag is not PackageEntry entry || !entry.IsStateKnown)
            return;

        if (entry.Package.IsExternalLink)
        {
            try
            {
                Process.Start(new ProcessStartInfo(entry.Package.OfficialUrl) { UseShellExecute = true });
                InstallStatusText.Text = $"{entry.Package.Name}: открыт официальный источник в браузере или Microsoft Store.";
            }
            catch (Exception ex)
            {
                InstallStatusText.Text = $"{entry.Package.Name}: не удалось открыть официальный источник: {ex.Message}";
            }
            return;
        }

        if (entry.IsInstalled && !entry.IsRemovable)
        {
            InstallStatusText.Text = $"{entry.Package.Name} — системный компонент Windows. Удаление из каталога отключено.";
            return;
        }

        var uninstall = entry.IsInstalled;
        if (uninstall)
        {
            var answer = MessageBox.Show(
                $"Удалить «{entry.Package.Name}» с этого компьютера?\n\nНекоторые приложения могут зависеть от этой библиотеки.",
                "Подтверждение удаления",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes) return;
        }

        _operationInProgress = true;
        entry.IsBusy = true;
        RefreshStatusButton.IsEnabled = false;
        InstallStatusText.Text = uninstall
            ? $"Удаление {entry.Package.Name} через WinGet…"
            : $"Загрузка и установка {entry.Package.Name} через WinGet…";

        try
        {
            if (uninstall)
                await _packageService.UninstallAsync(entry.Package);
            else
                await _packageService.InstallAsync(entry.Package);

            await RefreshStatesAfterOperationAsync();
            InstallStatusText.Text = uninstall
                ? $"{entry.Package.Name}: удаление завершено."
                : $"{entry.Package.Name}: установка завершена.";
        }
        catch (System.ComponentModel.Win32Exception)
        {
            InstallStatusText.Text = "WinGet не найден. Установите «Установщик приложений» (App Installer) из Microsoft Store.";
        }
        catch (Exception ex)
        {
            InstallStatusText.Text = $"{entry.Package.Name}: {ex.Message}";
        }
        finally
        {
            entry.IsBusy = false;
            _operationInProgress = false;
            RefreshStatusButton.IsEnabled = true;
        }
    }

    private async Task RefreshStatesAfterOperationAsync()
    {
        var installedIds = await _packageService.GetInstalledPackageIdsAsync();
        foreach (var entry in _entries)
        {
            entry.IsInstalled = !entry.Package.IsExternalLink && installedIds.Contains(entry.Package.PackageId);
            entry.IsRemovable = !entry.Package.IsExternalLink && entry.Package.PackageId != "Assistant.DotNetFramework35" &&
                    entry.Package.PackageId != "Microsoft.DirectX";
            entry.IsStateKnown = true;
        }
        RefreshPackages();
    }

    private sealed class PackageEntry : INotifyPropertyChanged
    {
        private bool _isInstalled;
        private bool _isRemovable = true;
        private bool _isStateKnown;
        private bool _isBusy;

        public PackageEntry(WingetPackage package) => Package = package;
        public WingetPackage Package { get; }
        public string Name => Package.Name;
        public string Description => Package.Description;
        public string PackageId => Package.IsExternalLink ? "Официальный источник" : Package.PackageId;
        public bool IsMicrosoftStoreLink => Uri.TryCreate(Package.OfficialUrl, UriKind.Absolute, out var sourceUri) &&
            sourceUri.Host.Equals("apps.microsoft.com", StringComparison.OrdinalIgnoreCase);
        public string Category => Package.Category;
        public string IconUrl => Package.IconUrl;
        public bool HasImageIcon => !string.IsNullOrWhiteSpace(Package.IconUrl);
        public bool IsLogitechIcon =>
            Package.PackageId.StartsWith("Logitech.", StringComparison.OrdinalIgnoreCase);
        public double IconSize => Package.IconSize;
        public bool HasWhiteIconBackground => Package.HasWhiteIconBackground;
        public bool HasVectorIcon => Package.HasVectorIcon;
        public string IconGeometry => Package.IconGeometry;
        public string IconColor => Package.IconColor;
        public string IconLabel => Package.IconLabel;
        public string IconBackgroundColor => Package.IconBackgroundColor;
        public bool HasTextIcon => Package.HasTextIcon;
        public bool IsInstalled { get => _isInstalled; set { _isInstalled = value; OnPropertyChanged(); OnPropertyChanged(nameof(ActionText)); OnPropertyChanged(nameof(StateDescription)); OnPropertyChanged(nameof(StateColor)); OnPropertyChanged(nameof(StateBackground)); OnPropertyChanged(nameof(StateBorderColor)); OnPropertyChanged(nameof(ActionButtonBackground)); } }
        public bool IsRemovable { get => _isRemovable; set { _isRemovable = value; OnPropertyChanged(); OnPropertyChanged(nameof(ActionText)); OnPropertyChanged(nameof(CanRunAction)); OnPropertyChanged(nameof(ActionButtonBackground)); OnPropertyChanged(nameof(StateDescription)); OnPropertyChanged(nameof(StateColor)); OnPropertyChanged(nameof(StateBackground)); OnPropertyChanged(nameof(StateBorderColor)); } }
        public bool IsStateKnown { get => _isStateKnown; set { _isStateKnown = value; OnPropertyChanged(); OnPropertyChanged(nameof(ActionText)); OnPropertyChanged(nameof(StateDescription)); OnPropertyChanged(nameof(StateColor)); OnPropertyChanged(nameof(StateBackground)); OnPropertyChanged(nameof(StateBorderColor)); OnPropertyChanged(nameof(ActionButtonBackground)); OnPropertyChanged(nameof(CanRunAction)); } }
        public bool IsBusy { get => _isBusy; set { _isBusy = value; OnPropertyChanged(); OnPropertyChanged(nameof(ActionText)); OnPropertyChanged(nameof(StateDescription)); OnPropertyChanged(nameof(StateColor)); OnPropertyChanged(nameof(StateBackground)); OnPropertyChanged(nameof(StateBorderColor)); OnPropertyChanged(nameof(ActionButtonBackground)); OnPropertyChanged(nameof(CanRunAction)); } }
        public string ActionText => Package.IsExternalLink ? (IsBusy ? "Открытие…" : IsMicrosoftStoreLink ? "Открыть Microsoft Store" : "Открыть сайт") : !IsArchitectureSupported ? "Только ARM64" : !IsStateKnown ? "Ожидание" : IsBusy ? "Подождите…" : IsInstalled ? (IsRemovable ? "Удалить" : "Недоступно") : "Установить";
        public string StateDescription => Package.IsExternalLink ? (IsMicrosoftStoreLink ? "MICROSOFT STORE" : "ОФИЦИАЛЬНЫЙ САЙТ") : !IsArchitectureSupported ? "ТРЕБУЕТСЯ ARM64" : !IsStateKnown ? "ПРОВЕРКА…" : IsBusy ? "ВЫПОЛНЯЕТСЯ" : IsInstalled ? "УСТАНОВЛЕНО" : "НЕ УСТАНОВЛЕНО";
        public string StateColor => Package.IsExternalLink ? "#C4A5E8" : !IsArchitectureSupported ? "#60A5FA" : !IsStateKnown ? "#8F8499" : IsBusy ? "#C4A5E8" : IsInstalled ? (IsRemovable ? "#4ADE80" : "#60A5FA") : "#A1A1AA";
        public string StateBackground => Package.IsExternalLink ? "#241832" : !IsArchitectureSupported ? "#101F33" : !IsStateKnown || IsBusy ? "#1B1423" : IsInstalled ? (IsRemovable ? "#102419" : "#101F33") : "#19191F";
        public string StateBorderColor => Package.IsExternalLink ? "#65418A" : !IsArchitectureSupported ? "#244B78" : !IsStateKnown || IsBusy ? "#3A2A4B" : IsInstalled ? (IsRemovable ? "#245B37" : "#244B78") : "#3A3A45";
        public string ActionButtonBackground => Package.IsExternalLink ? "#7C3AED" : !IsArchitectureSupported ? "#45404B" : !IsStateKnown || IsBusy ? "#6840A0" : IsInstalled ? (IsRemovable ? "#B42332" : "#45404B") : "#168447";
        public bool IsArchitectureSupported => Package.PackageId != "Microsoft.VCRedist.2015+.arm64" || RuntimeInformation.OSArchitecture == Architecture.Arm64;
        public bool CanRunAction => Package.IsExternalLink ? IsStateKnown && !IsBusy : IsArchitectureSupported && IsStateKnown && !IsBusy && (!IsInstalled || IsRemovable);
        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
