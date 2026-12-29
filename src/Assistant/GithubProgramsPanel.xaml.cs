using System;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace Assistant;

public partial class GithubProgramsPanel : UserControl
{
    private readonly WingetPackageService _packageService = new();
    private bool _installationInProgress;

    private static readonly WingetPackage FaceitPackage = new(
        "FACEIT",
        "Настольный клиент FACEIT.",
        "FACEITLTD.FACEITClient",
        "Программы",
        "");

    private static readonly WingetPackage FaceitAcPackage = new(
        "FACEIT Anti-Cheat",
        "Античит FACEIT.",
        "FACEITLTD.FACEITAC",
        "Программы",
        "");

    public GithubProgramsPanel()
    {
        InitializeComponent();
    }

    private static void OpenOfficialPage(string url)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = url,
            UseShellExecute = true
        });
    }

    private void SpicetifyRepository_Click(object sender, RoutedEventArgs e) =>
        OpenOfficialPage("https://github.com/spicetify");

    private async void FaceitDownload_Click(object sender, RoutedEventArgs e) =>
        await InstallPackageAsync(FaceitPackage, FaceitInstallButton);

    private async void FaceitAcDownload_Click(object sender, RoutedEventArgs e) =>
        await InstallPackageAsync(FaceitAcPackage, FaceitAcInstallButton);

    private async Task InstallPackageAsync(WingetPackage package, Button clickedButton)
    {
        if (_installationInProgress)
            return;

        _installationInProgress = true;
        FaceitInstallButton.IsEnabled = false;
        FaceitAcInstallButton.IsEnabled = false;
        clickedButton.Content = "Установка…";
        InstallStatusText.Text = $"Загрузка и установка {package.Name} через WinGet…";

        try
        {
            var exitCode = await _packageService.InstallAsync(package);
            InstallStatusText.Text = exitCode == 0
                ? $"{package.Name}: установка завершена."
                : $"{package.Name}: WinGet завершился с кодом {exitCode}.";
        }
        catch (System.ComponentModel.Win32Exception)
        {
            InstallStatusText.Text = "WinGet не найден. Установите или обновите «Установщик приложений» (App Installer), затем повторите попытку.";
        }
        catch (Exception ex)
        {
            InstallStatusText.Text = $"{package.Name}: не удалось выполнить установку. {ex.Message}";
        }
        finally
        {
            FaceitInstallButton.Content = "Скачать";
            FaceitAcInstallButton.Content = "Скачать";
            FaceitInstallButton.IsEnabled = true;
            FaceitAcInstallButton.IsEnabled = true;
            _installationInProgress = false;
        }
    }
}
