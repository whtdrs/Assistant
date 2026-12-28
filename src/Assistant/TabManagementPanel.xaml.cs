using Assistant.Services;
using Microsoft.Win32;
using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace Assistant;

public partial class TabManagementPanel : UserControl
{
    private readonly Func<AuthSession> _sessionProvider;
    private readonly TabManagementService _service = new();
    private readonly ObservableCollection<AppTabRecord> _tabs = [];
    private AppTabRecord? _selected;
    private string? _pendingArchivePath;
    private bool _removeArchive;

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
            var selectedId = _selected?.Id;
            var rows = await _service.ListAsync(_sessionProvider());
            _tabs.Clear();
            foreach (var row in rows) _tabs.Add(row);
            _selected = selectedId is null ? null : _tabs.FirstOrDefault(x => x.Id == selectedId);
            TabsList.SelectedItem = _selected;
            if (_selected is not null) LoadEditor(_selected);
            else ResetEditor();
            EditorStatusText.Text = $"Загружено вкладок: {_tabs.Count}.";
        }
        catch (Exception ex) { EditorStatusText.Text = ex.Message; }
    }

    private void ResetEditor()
    {
        _selected = null;
        _pendingArchivePath = null;
        _removeArchive = false;
        TitleBox.Text = "";
        SlugBox.Text = "";
        IconBox.Text = "package";
        SortOrderBox.Text = "100";
        DescriptionBox.Text = "";
        EnabledCheck.IsChecked = true;
        PublishedCheck.IsChecked = false;
        ArchiveInfoText.Text = "Архив не добавлен";
        DeleteButton.IsEnabled = false;
        SaveButton.Content = "Создать вкладку";
    }

    private void LoadEditor(AppTabRecord tab)
    {
        _selected = tab;
        _pendingArchivePath = null;
        _removeArchive = false;
        TitleBox.Text = tab.Title;
        SlugBox.Text = tab.Slug;
        IconBox.Text = tab.Icon;
        SortOrderBox.Text = tab.SortOrder.ToString();
        DescriptionBox.Text = tab.Description;
        EnabledCheck.IsChecked = tab.IsEnabled;
        PublishedCheck.IsChecked = tab.IsPublished;
        ArchiveInfoText.Text = tab.ArchiveSummary;
        DeleteButton.IsEnabled = true;
        SaveButton.Content = "Сохранить изменения";
    }

    private void TabsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TabsList.SelectedItem is AppTabRecord tab) LoadEditor(tab);
    }

    private void New_Click(object sender, RoutedEventArgs e)
    {
        TabsList.SelectedItem = null;
        ResetEditor();
        EditorStatusText.Text = "Заполните параметры новой вкладки.";
        TitleBox.Focus();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    private void ChooseArchive_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Выберите ZIP-архив",
            Filter = "ZIP-архивы (*.zip)|*.zip",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        var info = new FileInfo(dialog.FileName);
        if (info.Length > 100L * 1024 * 1024)
        {
            EditorStatusText.Text = "Архив превышает ограничение 100 МБ.";
            return;
        }
        _pendingArchivePath = dialog.FileName;
        _removeArchive = false;
        ArchiveInfoText.Text = $"{info.Name} · {FormatSize(info.Length)} · готов к загрузке";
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
        if (string.IsNullOrWhiteSpace(TitleBox.Text) || string.IsNullOrWhiteSpace(SlugBox.Text))
        {
            EditorStatusText.Text = "Укажите название и идентификатор вкладки.";
            return;
        }
        if (!int.TryParse(SortOrderBox.Text, out var sortOrder) || sortOrder < 0 || sortOrder > 10000)
        {
            EditorStatusText.Text = "Порядок должен быть числом от 0 до 10000.";
            return;
        }
        var slug = SlugBox.Text.Trim().ToLowerInvariant();
        if (slug.Length is < 2 or > 40 || !System.Text.RegularExpressions.Regex.IsMatch(slug, "^[a-z0-9][a-z0-9-]{1,39}$"))
        {
            EditorStatusText.Text = "Идентификатор: латиница, цифры и дефис; от 2 до 40 символов.";
            return;
        }

        SaveButton.IsEnabled = false;
        ChooseArchiveButton.IsEnabled = false;
        try
        {
            EditorStatusText.Text = "Сохраняем параметры вкладки…";
            var tab = _selected is null ? new AppTabRecord() : Clone(_selected);
            tab.Title = TitleBox.Text.Trim();
            tab.Slug = slug;
            tab.Icon = string.IsNullOrWhiteSpace(IconBox.Text) ? "package" : IconBox.Text.Trim();
            tab.Description = DescriptionBox.Text.Trim();
            tab.SortOrder = sortOrder;
            tab.IsEnabled = EnabledCheck.IsChecked == true;
            tab.IsPublished = PublishedCheck.IsChecked == true;
            if (_removeArchive)
            {
                tab.ArchivePath = null;
                tab.ArchiveFileName = null;
                tab.ArchiveSizeBytes = null;
            }

            var saved = await _service.SaveAsync(_sessionProvider(), tab);
            tab.Id = saved.Id;
            if (_pendingArchivePath is not null)
            {
                EditorStatusText.Text = "Загружаем ZIP-архив…";
                var path = await _service.UploadArchiveAsync(_sessionProvider(), tab.Id, _pendingArchivePath);
                var info = new FileInfo(_pendingArchivePath);
                tab.ArchivePath = path;
                tab.ArchiveFileName = info.Name;
                tab.ArchiveSizeBytes = info.Length;
                tab.ArchiveVersion++;
                saved = await _service.SaveAsync(_sessionProvider(), tab);
            }
            _selected = tab;
            _pendingArchivePath = null;
            _removeArchive = false;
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
        if (MessageBox.Show($"Удалить вкладку «{_selected.Title}» и её ZIP-архив?",
            "Удаление вкладки", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;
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
        Id = source.Id, Slug = source.Slug, Title = source.Title, Icon = source.Icon,
        Description = source.Description, IsEnabled = source.IsEnabled, IsPublished = source.IsPublished,
        SortOrder = source.SortOrder, ArchivePath = source.ArchivePath,
        ArchiveFileName = source.ArchiveFileName, ArchiveSizeBytes = source.ArchiveSizeBytes,
        ArchiveVersion = source.ArchiveVersion
    };

    private static string FormatSize(long bytes) => bytes >= 1048576
        ? $"{bytes / 1048576d:0.##} МБ" : $"{bytes / 1024d:0.##} КБ";
}
