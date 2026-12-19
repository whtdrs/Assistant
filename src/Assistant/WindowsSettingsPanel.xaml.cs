using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace Assistant;

public partial class WindowsSettingsPanel : UserControl
{
    private readonly WindowsSettingsService _service = new();
    private bool _operationInProgress;

    public WindowsSettingsPanel()
    {
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            await RefreshSnapshotAsync();
            await RefreshUwpAppsAsync();
        };
    }

    private async Task RefreshSnapshotAsync()
    {
        try
        {
            var state = await _service.ReadSnapshotAsync();
            HyperVStatusText.Text = state.HyperVEnabled ? "Состояние: включён" : "Состояние: отключён";
            VbsStatusText.Text = state.VbsEnabled ? "Состояние: включена" : "Состояние: отключена";
            IndexingStatusText.Text = state.IndexingEnabled ? "Служба работает" : "Служба остановлена";
            TtlStatusText.Text = $"IPv4 TTL: {state.Ipv4Ttl?.ToString() ?? "н/д"}   ·   IPv6 Hop Limit: {state.Ipv6HopLimit?.ToString() ?? "н/д"}";
        }
        catch (Exception exception)
        {
            WindowsSettingsStatusText.Text = "Не удалось прочитать состояние Windows: " + exception.Message;
        }
    }

    private async Task RunOperationAsync(string progress, Func<Task> operation, bool refreshState = true)
    {
        if (_operationInProgress)
            return;

        _operationInProgress = true;
        WindowsSettingsStatusText.Text = progress;
        try
        {
            await operation();
            WindowsSettingsStatusText.Text = "Команда завершилась успешно.";
            if (refreshState)
                await RefreshSnapshotAsync();
        }
        catch (OperationCanceledException exception)
        {
            WindowsSettingsStatusText.Text = exception.Message;
        }
        catch (Exception exception)
        {
            WindowsSettingsStatusText.Text = "Операция не выполнена: " + exception.Message;
        }
        finally
        {
            _operationInProgress = false;
        }
    }

    private async void DisableHyperV_Click(object sender, RoutedEventArgs e) =>
        await RunOperationAsync("Отключаем Hyper-V...", () => _service.SetHyperVAsync(false));

    private async void EnableHyperV_Click(object sender, RoutedEventArgs e) =>
        await RunOperationAsync("Включаем Hyper-V...", () => _service.SetHyperVAsync(true));

    private async void DisableVbs_Click(object sender, RoutedEventArgs e) =>
        await RunOperationAsync("Отключаем VBS...", () => _service.SetVbsAsync(false));

    private async void EnableVbs_Click(object sender, RoutedEventArgs e) =>
        await RunOperationAsync("Включаем VBS...", () => _service.SetVbsAsync(true));

    private async void DisableIndexing_Click(object sender, RoutedEventArgs e) =>
        await RunOperationAsync("Отключаем индексирование...", () => _service.SetIndexingAsync(false));

    private async void EnableIndexing_Click(object sender, RoutedEventArgs e) =>
        await RunOperationAsync("Включаем индексирование...", () => _service.SetIndexingAsync(true));

    private async void CleanupWinSxs_Click(object sender, RoutedEventArgs e) =>
        await RunOperationAsync("Выполняется очистка хранилища компонентов DISM...", _service.CleanupWinSxsAsync, false);

    private async void ApplyTtl_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(TtlInput.Text, out var value) || value is < 1 or > 255)
        {
            WindowsSettingsStatusText.Text = "Укажите целое значение TTL от 1 до 255.";
            return;
        }

        await RunOperationAsync($"Устанавливаем TTL / Hop Limit = {value}...", () => _service.SetTtlAsync(value));
    }

    private async void RestoreTtl_Click(object sender, RoutedEventArgs e) =>
        await RunOperationAsync("Восстанавливаем системные значения TTL...", _service.RestoreDefaultTtlAsync);

    private async void RefreshUwpApps_Click(object sender, RoutedEventArgs e) =>
        await RefreshUwpAppsAsync();

    private async Task RefreshUwpAppsAsync()
    {
        UwpStatusText.Text = "Получаем список пакетов...";
        try
        {
            var apps = await _service.GetUwpAppsAsync();
            UwpAppsList.ItemsSource = apps;
            UwpStatusText.Text = apps.Count == 0
                ? "Пакеты не найдены."
                : $"Найдено пакетов: {apps.Count}. Выберите приложение для удаления.";
        }
        catch (Exception exception)
        {
            UwpStatusText.Text = "Не удалось получить список: " + exception.Message;
        }
    }

    private async void RemoveSelectedUwpApp_Click(object sender, RoutedEventArgs e)
    {
        if (UwpAppsList.SelectedItem is not UwpAppEntry selected)
        {
            UwpStatusText.Text = "Сначала выберите приложение в списке.";
            return;
        }

        await RunOperationAsync(
            $"Удаляем пакет {selected.Name}...",
            () => _service.RemoveUwpAppAsync(selected.Name),
            false);

        await RefreshUwpAppsAsync();
    }
}
