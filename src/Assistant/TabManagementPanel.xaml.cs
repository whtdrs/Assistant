using Assistant.Services;
using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace Assistant;

public partial class TabManagementPanel : UserControl
{
    private readonly Func<AuthSession> _sessionProvider;
    private readonly TabManagementService _service = new();
    private readonly ObservableCollection<AppTabRecord> _tabs = [];
    private AppTabRecord? _selected;
    private string? _pendingArchivePath;
    private string? _pendingIconPath;
    private bool _removeArchive;
    private bool _removeIcon;
    private bool _hasLoadedTabs;

    public TabManagementPanel(Func<AuthSession> sessionProvider)
    {
        InitializeComponent();
        _sessionProvider = sessionProvider;
        TabsList.ItemsSource = _tabs;
        ResetEditor();
    }

    public async Task InitializeAsync() => await RefreshAsync();

    private async Task RefreshAsync()
    {
        try
        {
            EditorStatusText.Text = "Загружаем вкладки…";
            EmptyTabsState.Visibility = Visibility.Collapsed;
            LoadErrorState.Visibility = Visibility.Collapsed;
            var id = _selected?.Id;
            var rows = await _service.ListAsync(_sessionProvider());
            _tabs.Clear();
            foreach (var row in rows) _tabs.Add(row);
            _hasLoadedTabs = true;
            EmptyTabsState.Visibility = _tabs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            _selected = id is null ? null : _tabs.FirstOrDefault(x => x.Id == id);
            TabsList.SelectedItem = _selected;
            if (_selected is not null) LoadEditor(_selected); else ResetEditor();
            EditorStatusText.Text = $"Загружено вкладок: {_tabs.Count}.";
        }
        catch (Exception ex)
        {
            _hasLoadedTabs = false;
            EmptyTabsState.Visibility = Visibility.Collapsed;
            LoadErrorText.Text = ex.Message;
            LoadErrorState.Visibility = Visibility.Visible;
            EditorStatusText.Text = "Не удалось получить список с сервера.";
        }
    }

    private void ResetEditor()
    {
        _selected = null;
        _pendingArchivePath = null;
        _pendingIconPath = null;
        _removeArchive = false;
        _removeIcon = false;
        TitleBox.Text = "";
        DescriptionBox.Text = "";
        GithubUrlBox.Text = "";
        EnabledCheck.IsChecked = true;
        PublishedCheck.IsChecked = false;
        ArchiveInfoText.Text = "Архив не добавлен";
        IconInfoText.Text = "Иконка не выбрана";
        IconPreview.Source = null;
        IconPreviewBorder.Visibility = Visibility.Collapsed;
        DeleteButton.IsEnabled = false;
        SaveButton.Content = "Создать вкладку";
        EditorTitleText.Text = "Новая вкладка";
        EmptyTabsState.Visibility = _hasLoadedTabs && _tabs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        LoadErrorState.Visibility = Visibility.Collapsed;
    }

    private void LoadEditor(AppTabRecord tab)
    {
        _selected = tab;
        _pendingArchivePath = null;
        _pendingIconPath = null;
        _removeArchive = false;
        _removeIcon = false;
        TitleBox.Text = tab.Title;
        DescriptionBox.Text = tab.Description;
        GithubUrlBox.Text = tab.GithubUrl ?? "";
        EnabledCheck.IsChecked = tab.IsEnabled;
        PublishedCheck.IsChecked = tab.IsPublished;
        ArchiveInfoText.Text = tab.ArchiveSummary;
        IconInfoText.Text = string.IsNullOrWhiteSpace(tab.IconPath) ? "Иконка не выбрана" : Path.GetFileName(tab.IconPath);
        IconPreview.Source = null;
        IconPreviewBorder.Visibility = Visibility.Collapsed;
        if (!string.IsNullOrWhiteSpace(tab.IconPath)) _ = LoadIconPreviewAsync(tab.IconPath);
        DeleteButton.IsEnabled = true;
        SaveButton.Content = "Сохранить изменения";
        EditorTitleText.Text = "Редактирование вкладки";
    }

    private async Task LoadIconPreviewAsync(string path)
    {
        try
        {
            var local = await _service.DownloadIconToTempAsync(_sessionProvider(), path);
            IconPreview.Source = new BitmapImage(new Uri(local));
            IconPreviewBorder.Visibility = Visibility.Visible;
        }
        catch { IconInfoText.Text = "Иконка прикреплена"; }
    }

    private void TabsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TabsList.SelectedItem is AppTabRecord tab) LoadEditor(tab);
    }

    private void New_Click(object sender, RoutedEventArgs e)
    {
        TabsList.SelectedItem = null;
        ResetEditor();
        EditorStatusText.Text = "Заполните название и описание новой вкладки. По умолчанию она скрыта от пользователей.";
        TitleBox.Focus();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    private void ChooseIcon_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Выберите файл иконки",
            Filter = "Изображения (*.png;*.jpg;*.jpeg;*.webp)|*.png;*.jpg;*.jpeg;*.webp",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        var info = new FileInfo(dialog.FileName);
        if (info.Length > 2L * 1024 * 1024)
        {
            EditorStatusText.Text = "Иконка превышает ограничение 2 МБ.";
            return;
        }
        _pendingIconPath = dialog.FileName;
        _removeIcon = false;
        IconInfoText.Text = info.Name;
        IconPreview.Source = new BitmapImage(new Uri(dialog.FileName));
        IconPreviewBorder.Visibility = Visibility.Visible;
        EditorStatusText.Text = "Иконка будет загружена при сохранении.";
    }

    private void RemoveIcon_Click(object sender, RoutedEventArgs e)
    {
        _pendingIconPath = null;
        _removeIcon = true;
        IconPreview.Source = null;
        IconPreviewBorder.Visibility = Visibility.Collapsed;
        IconInfoText.Text = "Иконка будет удалена при сохранении.";
    }

    private void ChooseArchive_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Выберите ZIP-архив", Filter = "ZIP-архивы (*.zip)|*.zip" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        var info = new FileInfo(dialog.FileName);
        if (info.Length > 50L * 1024 * 1024)
        {
            EditorStatusText.Text = "Архив превышает ограничение 50 МБ.";
            return;
        }
        _pendingArchivePath = dialog.FileName;
        _removeArchive = false;
        ArchiveInfoText.Text = $"{info.Name} · {info.Length / 1048576d:0.##} МБ · готов к загрузке";
        EditorStatusText.Text = "Архив будет загружен при сохранении.";
    }

    private void RemoveArchive_Click(object sender, RoutedEventArgs e)
    {
        _pendingArchivePath = null;
        _removeArchive = true;
        ArchiveInfoText.Text = "Архив будет удалён при сохранении.";
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(TitleBox.Text))
        {
            EditorStatusText.Text = "Укажите название вкладки.";
            return;
        }
        SaveButton.IsEnabled = false;
        ChooseArchiveButton.IsEnabled = false;
        try
        {
            var tab = _selected is null ? new AppTabRecord() : Clone(_selected);
            tab.Title = TitleBox.Text.Trim();
            tab.Slug = _selected?.Slug ?? "tab-" + Guid.NewGuid().ToString("N")[..12];
            tab.Description = DescriptionBox.Text.Trim();
            var githubUrl = GithubUrlBox.Text.Trim();
            if (!string.IsNullOrWhiteSpace(githubUrl) &&
                (!Uri.TryCreate(githubUrl, UriKind.Absolute, out var githubUri) ||
                 githubUri.Scheme != Uri.UriSchemeHttps ||
                 !string.Equals(githubUri.Host, "github.com", StringComparison.OrdinalIgnoreCase) ||
                 githubUri.Segments.Length < 3))
            {
                EditorStatusText.Text = "Укажите корректную ссылку вида https://github.com/owner/repository или оставьте поле пустым.";
                return;
            }
            tab.GithubUrl = string.IsNullOrWhiteSpace(githubUrl) ? null : githubUrl.TrimEnd('/');
            tab.IsEnabled = EnabledCheck.IsChecked == true;
            tab.IsPublished = PublishedCheck.IsChecked == true;
            if (_removeArchive)
            {
                tab.ArchivePath = null;
                tab.ArchiveFileName = null;
                tab.ArchiveSizeBytes = null;
            }
            if (_removeIcon) tab.IconPath = null;

            EditorStatusText.Text = "Сохраняем вкладку…";
            var saved = await _service.SaveAsync(_sessionProvider(), tab);
            tab.Id = saved.Id;

            if (_pendingArchivePath is not null)
            {
                EditorStatusText.Text = "Загружаем ZIP-архив…";
                tab.ArchivePath = await _service.UploadArchiveAsync(_sessionProvider(), tab.Id, _pendingArchivePath);
                var info = new FileInfo(_pendingArchivePath);
                tab.ArchiveFileName = info.Name;
                tab.ArchiveSizeBytes = info.Length;
                tab.ArchiveVersion++;
                saved = await _service.SaveAsync(_sessionProvider(), tab);
            }
            if (_pendingIconPath is not null)
            {
                EditorStatusText.Text = "Загружаем иконку…";
                tab.IconPath = await _service.UploadIconAsync(_sessionProvider(), tab.Id, _pendingIconPath);
                saved = await _service.SaveAsync(_sessionProvider(), tab);
            }
            _selected = tab;
            _pendingArchivePath = null;
            _pendingIconPath = null;
            _removeArchive = false;
            _removeIcon = false;
            await RefreshAsync();
            EditorStatusText.Text = "Изменения сохранены.";
        }
        catch (Exception ex) { EditorStatusText.Text = ex.Message; }
        finally
        {
            SaveButton.IsEnabled = true;
            ChooseArchiveButton.IsEnabled = true;
        }
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null) return;
        if (MessageBox.Show($"Удалить вкладку «{_selected.Title}» и её файлы?",
            "Удаление вкладки", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        DeleteButton.IsEnabled = false;
        try
        {
            await _service.DeleteAsync(_sessionProvider(), _selected.Id);
            await RefreshAsync();
            EditorStatusText.Text = "Вкладка удалена.";
        }
        catch (Exception ex) { EditorStatusText.Text = ex.Message; }
        finally { DeleteButton.IsEnabled = _selected is not null; }
    }

    private static AppTabRecord Clone(AppTabRecord source) => new()
    {
        Id = source.Id, Slug = source.Slug, Title = source.Title, Icon = source.Icon, GithubUrl = source.GithubUrl,
        IconPath = source.IconPath, Description = source.Description, IsEnabled = source.IsEnabled,
        IsPublished = source.IsPublished, SortOrder = source.SortOrder, ArchivePath = source.ArchivePath,
        ArchiveFileName = source.ArchiveFileName, ArchiveSizeBytes = source.ArchiveSizeBytes,
        ArchiveVersion = source.ArchiveVersion
    };
}