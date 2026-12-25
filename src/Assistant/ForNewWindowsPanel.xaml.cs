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
        BrowsersCategoryButton.Background = category == "Браузеры" ? (System.Windows.Media.Brush)new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(36, 19, 51)) : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(8, 6, 11));
        ProgramsCategoryButton.Background = category == "Программы" ? (System.Windows.Media.Brush)new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(36, 19, 51)) : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(8, 6, 11));
        LibrariesCategoryButton.Background = category == "Библиотеки" ? (System.Windows.Media.Brush)new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(36, 19, 51)) : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(8, 6, 11));
        SoftwareCategoryButton.Background = category == "Софты" ? (System.Windows.Media.Brush)new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(36, 19, 51)) : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(8, 6, 11));
        BrowsersCategoryButton.Foreground = category == "Браузеры" ? System.Windows.Media.Brushes.White : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(191, 180, 201));
        ProgramsCategoryButton.Foreground = category == "Программы" ? System.Windows.Media.Brushes.White : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(191, 180, 201));
        LibrariesCategoryButton.Foreground = category == "Библиотеки" ? System.Windows.Media.Brushes.White : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(191, 180, 201));
        SoftwareCategoryButton.Foreground = category == "Софты" ? System.Windows.Media.Brushes.White : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(191, 180, 201));
        RefreshPackages();
    }

    private void RefreshPackages()
    {
        CategoryTitleText.Text = _selectedCategory;
        CategoryDescriptionText.Text = _selectedCategory switch
        {
            "Браузеры" => "Браузеры для разных задач и предпочтений.",
            "Программы" => "Повседневные приложения для общения, работы и развлечений.",
            "Библиотеки" => "Среды выполнения и системные компоненты, необходимые приложениям.",
            _ => "Утилиты, инструменты и программы для настройки Windows и ПК."
        };

        PackagesItemsControl.ItemsSource = WingetPackageService.Packages
            .Where(package => package.Category == _selectedCategory)
            .ToList();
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
            await _packageService.InstallAsync(package);
            button.Content = "Готово";
            InstallStatusText.Text = $"{package.Name}: WinGet завершил установку успешно.";
        }
        catch (System.ComponentModel.Win32Exception)
        {
            button.Content = originalContent;
            InstallStatusText.Text = "WinGet не найден. Установите «Установщик приложений» (App Installer) из Microsoft Store и повторите попытку.";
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
