using System;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace Assistant;

public partial class GithubProgramsPanel : UserControl
{
    private readonly WingetPackageService _packageService = new();
    private bool _operationInProgress;
    private TaskCompletionSource<bool>? _uninstallConfirmation;

    private static readonly WingetPackage FaceitPackage = new(
        "FACEIT",
        "Настольный клиент FACEIT.",
        "FACEITLTD.FACEITClient",
        "Программы",
        "");

    private static readonly WingetPackage FaceitAcPackage = new(
        "FACEIT AC",
        "Античит FACEIT.",
        "FACEITLTD.FACEITAC",
        "Программы",
        "");

    private bool _faceitInstalled;
    private bool _faceitAcInstalled;

    public GithubProgramsPanel()
    {
        InitializeComponent();
        Loaded += GithubProgramsPanel_Loaded;
    }

    private async void GithubProgramsPanel_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= GithubProgramsPanel_Loaded;
        await RefreshInstallationStatesAsync();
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
        await TogglePackageAsync(FaceitPackage, FaceitInstallButton, _faceitInstalled);

    private async void FaceitAcDownload_Click(object sender, RoutedEventArgs e) =>
        await TogglePackageAsync(FaceitAcPackage, FaceitAcInstallButton, _faceitAcInstalled);

    private async void ConfirmUninstall_Click(object sender, RoutedEventArgs e)
    {
        UninstallConfirmationOverlay.Visibility = Visibility.Collapsed;
        _uninstallConfirmation?.TrySetResult(true);
    }

    private void CancelUninstall_Click(object sender, RoutedEventArgs e)
    {
        UninstallConfirmationOverlay.Visibility = Visibility.Collapsed;
        _uninstallConfirmation?.TrySetResult(false);
    }

    private async Task<bool> ConfirmUninstallAsync(WingetPackage package)
    {
        UninstallConfirmationText.Text = $"Вы действительно хотите удалить «{package.Name}» с этого компьютера?";
        _uninstallConfirmation = new TaskCompletionSource<bool>();
        UninstallConfirmationOverlay.Visibility = Visibility.Visible;

        var confirmed = await _uninstallConfirmation.Task;
        _uninstallConfirmation = null;
        return confirmed;
    }

    private async Task RefreshInstallationStatesAsync()
    {
        SetButtonsEnabled(false);
        InstallStatusText.Text = "Проверка установленных программ через WinGet…";
        try
        {
            _faceitInstalled = await IsPackageInstalledAsync(FaceitPackage.PackageId);
            _faceitAcInstalled = await IsPackageInstalledAsync(FaceitAcPackage.PackageId);
            UpdateButtonLabels();
            InstallStatusText.Text = "Статус установки обновлён.";
        }
        catch (System.ComponentModel.Win32Exception)
        {
            InstallStatusText.Text = "WinGet не найден. Установите или обновите «Установщик приложений» (App Installer).";
        }
        catch (Exception ex)
        {
            InstallStatusText.Text = $"Не удалось проверить установку: {ex.Message}";
        }
        finally
        {
            SetButtonsEnabled(true);
        }
    }

    private static async Task<bool> IsPackageInstalledAsync(string packageId)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "winget.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        process.StartInfo.ArgumentList.Add("list");
        process.StartInfo.ArgumentList.Add("--id");
        process.StartInfo.ArgumentList.Add(packageId);
        process.StartInfo.ArgumentList.Add("--exact");
        process.StartInfo.ArgumentList.Add("--disable-interactivity");
        if (!process.Start())
            throw new InvalidOperationException("Не удалось запустить WinGet.");

        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var output = await outputTask;
        _ = await errorTask;

        return output.Contains(packageId, StringComparison.OrdinalIgnoreCase);
    }

    private async Task TogglePackageAsync(WingetPackage package, Button clickedButton, bool isInstalled)
    {
        if (_operationInProgress)
            return;

        if (isInstalled && !await ConfirmUninstallAsync(package))
            return;

        _operationInProgress = true;
        SetButtonsEnabled(false);
        clickedButton.Content = isInstalled ? "Удаление…" : "Установка…";
        InstallStatusText.Text = isInstalled
            ? $"Удаление {package.Name} через WinGet…"
            : $"Загрузка и установка {package.Name} через WinGet…";

        try
        {
            if (isInstalled)
                await _packageService.UninstallAsync(package);
            else
                await _packageService.InstallAsync(package);

            var installedNow = await IsPackageInstalledAsync(package.PackageId);
            if (package == FaceitPackage)
                _faceitInstalled = installedNow;
            else
                _faceitAcInstalled = installedNow;

            UpdateButtonLabels();
            InstallStatusText.Text = installedNow == isInstalled
                ? $"{package.Name}: WinGet завершил операцию, но состояние установки не изменилось. Проверьте результат."
                : isInstalled
                    ? $"{package.Name}: удаление подтверждено."
                    : $"{package.Name}: установка подтверждена.";
        }
        catch (System.ComponentModel.Win32Exception)
        {
            InstallStatusText.Text = "WinGet не найден. Установите или обновите «Установщик приложений» (App Installer).";
        }
        catch (Exception ex)
        {
            InstallStatusText.Text = $"{package.Name}: операция не выполнена. {ex.Message}";
            try
            {
                _faceitInstalled = await IsPackageInstalledAsync(FaceitPackage.PackageId);
                _faceitAcInstalled = await IsPackageInstalledAsync(FaceitAcPackage.PackageId);
                UpdateButtonLabels();
            }
            catch
            {
                // Keep the last known state if the package manager is temporarily unavailable.
            }
        }
        finally
        {
            _operationInProgress = false;
            SetButtonsEnabled(true);
            UpdateButtonLabels();
        }
    }

    private void UpdateButtonLabels()
    {
        FaceitInstallButton.Content = _faceitInstalled ? "Удалить" : "Скачать";
        FaceitAcInstallButton.Content = _faceitAcInstalled ? "Удалить" : "Скачать";
    }

    private void SetButtonsEnabled(bool enabled)
    {
        FaceitInstallButton.IsEnabled = enabled;
        FaceitAcInstallButton.IsEnabled = enabled;
    }
}
