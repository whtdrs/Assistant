using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace Assistant;

public partial class ForNewWindowsPanel : UserControl
{
    private readonly WingetPackageService _packageService = new();
    private string _selectedCategory = "Браузеры";
    private bool _installationInProgress;

    public ForNewWindowsPanel()
    {
        InitializeComponent();
        RefreshPackages();
    }

    private void BrowsersCategory_Click(object sender, RoutedEventArgs e) => SelectCategory("Браузеры");
    private void ProgramsCategory_Click(object sender, RoutedEventArgs e) => SelectCategory("Программы");
    private void LibrariesCategory_Click(object sender, RoutedEventArgs e) => SelectCategory("Библиотеки");
    private void SoftwareCategory_Click(object sender, RoutedEventArgs e) => SelectCategory("Софты");

    private void SelectCategory(string category)
    {
        if (_installationInProgress)
            return;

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

        var packages = WingetPackageService.Packages
            .Where(package => package.Category == _selectedCategory)
            .ToList();

        if (_selectedCategory == "Библиотеки")
        {
            PackagesItemsControl.Visibility = Visibility.Collapsed;
            LibrarySectionsItemsControl.Visibility = Visibility.Visible;

            var sectionOrder = new[]
            {
                "Базовые компоненты",
                "Игровые библиотеки",
                "Среды выполнения Windows",
                "Совместимость и дополнительные среды"
            };

            LibrarySectionsItemsControl.ItemsSource = sectionOrder
                .Select(section => new
                {
                    Name = section,
                    Packages = packages.Where(package => package.Section == section).ToList()
                })
                .Where(section => section.Packages.Count > 0)
                .ToList();
        }
        else
        {
            LibrarySectionsItemsControl.Visibility = Visibility.Collapsed;
            PackagesItemsControl.Visibility = Visibility.Visible;
            PackagesItemsControl.ItemsSource = packages;
        }
    }

    private async void InstallPackage_Click(object sender, RoutedEventArgs e)
    {
        if (_installationInProgress || sender is not Button button ||
            button.Tag is not WingetPackage package)
            return;

        _installationInProgress = true;
        var originalContent = button.Content;
        button.IsEnabled = false;
        button.Content = "Установка…";
        InstallStatusText.Text = $"Загрузка и установка {package.Name} через WinGet…";

        try
        {
            var exitCode = await _packageService.InstallAsync(package);
            button.Content = "Готово";

            if (exitCode is 3010 or 1641)
            {
                InstallStatusText.Text = $"{package.Name}: установка завершена. Для применения изменений требуется перезагрузка Windows.";
            }
            else if (package.PackageId == "Assistant.DotNetFramework35")
            {
                InstallStatusText.Text = ".NET Framework 3.5 установлен или уже присутствует в системе.";
            }
            else
            {
                InstallStatusText.Text = $"WinGet завершил установку успешно: {package.Name}.";
            }
        }
        catch (System.ComponentModel.Win32Exception ex) when (
            package.PackageId != "Assistant.DotNetFramework35")
        {
            button.Content = originalContent;
            InstallStatusText.Text = "WinGet не найден. Установите «Установщик приложений» (App Installer) из Microsoft Store и повторите попытку.";
            button.IsEnabled = true;
        }
        catch (System.ComponentModel.Win32Exception ex) when (
            package.PackageId == "Assistant.DotNetFramework35" && ex.NativeErrorCode == 1223)
        {
            button.Content = originalContent;
            InstallStatusText.Text = "Запрос UAC отменён. Для установки .NET Framework 3.5 необходимо разрешить повышение прав.";
            button.IsEnabled = true;
        }
        catch (Exception ex)
        {
            button.Content = originalContent;
            InstallStatusText.Text = $"{package.Name}: {ex.Message}";
            button.IsEnabled = true;
        }
        finally
        {
            _installationInProgress = false;
        }
    }
}
