using Assistant.Services;
using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace Assistant;

public partial class GithubProgramsPanel : UserControl
{
    private readonly TabManagementService _service = new();
    private readonly ObservableCollection<AppTabRecord> _tabs = [];
    private AuthSession? _session;

    public GithubProgramsPanel()
    {
        InitializeComponent();
        TabsControl.ItemsSource = _tabs;
    }

    public async Task LoadAsync(AuthSession session)
    {
        _session = session;
        try
        {
            StatusText.Text = "Загружаем опубликованные вкладки…";
            var tabs = await _service.ListAsync(session);
            _tabs.Clear();
            foreach (var tab in tabs.Where(x => x.IsEnabled && x.IsPublished))
            {
                if (!string.IsNullOrWhiteSpace(tab.IconPath))
                {
                    try
                    {
                        var localIcon = await _service.DownloadIconToTempAsync(session, tab.IconPath);
                        tab.IconImage = new BitmapImage(new Uri(localIcon));
                    }
                    catch { tab.IconImage = null; }
                }
                _tabs.Add(tab);
            }
            EmptyState.Visibility = _tabs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            StatusText.Text = $"Доступно разделов: {_tabs.Count}.";
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
            EmptyState.Visibility = _tabs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (_session is not null) await LoadAsync(_session);
    }

    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null || (sender as FrameworkElement)?.DataContext is not AppTabRecord tab
            || string.IsNullOrWhiteSpace(tab.ArchivePath))
            return;

        var dialog = new SaveFileDialog
        {
            Title = "Сохранить ZIP-архив",
            FileName = string.IsNullOrWhiteSpace(tab.ArchiveFileName) ? $"{tab.Slug}.zip" : tab.ArchiveFileName,
            Filter = "ZIP-архивы (*.zip)|*.zip",
            AddExtension = true,
            DefaultExt = ".zip"
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        try
        {
            StatusText.Text = $"Скачиваем {tab.Title}…";
            await _service.DownloadArchiveAsync(_session, tab.ArchivePath, dialog.FileName);
            StatusText.Text = $"Архив сохранён: {dialog.FileName}";
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
    }
}