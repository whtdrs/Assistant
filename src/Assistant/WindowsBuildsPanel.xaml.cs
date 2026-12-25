using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace Assistant;

public partial class WindowsBuildsPanel : UserControl
{
    private readonly WindowsBuildCatalogService _catalogService = new();
    private readonly ObservableCollection<WindowsBuildInfo> _allBuilds = [];
    private CancellationTokenSource? _refreshCancellation;
    private WindowsBuildGroup _selectedGroup = WindowsBuildGroup.Current;
    private bool _isLoaded;

    public WindowsBuildsPanel()
    {
        InitializeComponent();
        BuildsItemsControl.ItemsSource = _allBuilds;
        Loaded += (_, _) =>
        {
            if (!_isLoaded)
                _ = RefreshAsync();
        };
        Unloaded += (_, _) =>
        {
            _refreshCancellation?.Cancel();
        };
    }

    public async Task RefreshAsync()
    {
        _refreshCancellation?.Cancel();
        _refreshCancellation?.Dispose();
        _refreshCancellation = new CancellationTokenSource();
        var token = _refreshCancellation.Token;

        LoadingText.Visibility = Visibility.Visible;
        EmptyText.Visibility = Visibility.Collapsed;
        CatalogStatusText.Text = "Проверяю сайт автора и обновляю список…";

        try
        {
            var builds = await _catalogService.LoadAsync(token);
            if (token.IsCancellationRequested)
                return;

            _allBuilds.Clear();
            foreach (var build in builds.OrderBy(x => x.Group).ThenBy(x => x.SortOrder))
                _allBuilds.Add(build);

            CurrentCountText.Text = _allBuilds.Count(x => x.Group == WindowsBuildGroup.Current).ToString();
            PlannedCountText.Text = _allBuilds.Count(x => x.Group == WindowsBuildGroup.Planned).ToString();
            ArchiveCountText.Text = _allBuilds.Count(x => x.Group == WindowsBuildGroup.Archive).ToString();

            var cached = _catalogService.LastLoadWasCached;
            CatalogStatusText.Text = cached
                ? "Сайт временно недоступен. Показана последняя сохранённая версия каталога."
                : "Каталог синхронизирован с adderly.top.";
            CatalogUpdatedText.Text = _catalogService.LastUpdatedAt is DateTime updated
                ? $"Обновлено: {updated.ToLocalTime():dd.MM.yyyy HH:mm}"
                : string.Empty;
            _isLoaded = true;
            ApplyCategory(_selectedGroup);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            CatalogStatusText.Text = $"Не удалось загрузить каталог: {ex.Message}";
            _allBuilds.Clear();
            EmptyText.Visibility = Visibility.Visible;
        }
        finally
        {
            if (!token.IsCancellationRequested)
                LoadingText.Visibility = Visibility.Collapsed;
        }
    }

    private void ApplyCategory(WindowsBuildGroup group)
    {
        _selectedGroup = group;
        var selected = _allBuilds.Where(x => x.Group == group).ToList();
        BuildsItemsControl.ItemsSource = selected;
        EmptyText.Visibility = selected.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        DownloadsSection.Visibility = Visibility.Collapsed;
        DownloadsItemsControl.ItemsSource = null;

        SectionTitleText.Text = group switch
        {
            WindowsBuildGroup.Current => "Актуальные сборки",
            WindowsBuildGroup.Planned => "В планах на 2027 год",
            _ => "Архив старых сборок"
        };
        SectionSubtitleText.Text = group switch
        {
            WindowsBuildGroup.Current => "Основные сборки на Pro редакции",
            WindowsBuildGroup.Planned => "Релизы, которые автор планирует выпустить в 2027 году",
            _ => "Предыдущие версии и облегчённые редакции"
        };

        SetCategoryButton(CurrentCategoryButton, group == WindowsBuildGroup.Current);
        SetCategoryButton(PlannedCategoryButton, group == WindowsBuildGroup.Planned);
        SetCategoryButton(ArchiveCategoryButton, group == WindowsBuildGroup.Archive);
    }

    private static void SetCategoryButton(Button button, bool selected)
    {
        button.Background = selected
            ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(40, 22, 59))
            : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(11, 8, 16));
        button.Foreground = selected
            ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(240, 229, 255))
            : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(169, 155, 180));
        button.BorderBrush = selected
            ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(101, 65, 138))
            : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(48, 36, 59));
    }

    private void CurrentCategory_Click(object sender, RoutedEventArgs e) => ApplyCategory(WindowsBuildGroup.Current);
    private void PlannedCategory_Click(object sender, RoutedEventArgs e) => ApplyCategory(WindowsBuildGroup.Planned);
    private void ArchiveCategory_Click(object sender, RoutedEventArgs e) => ApplyCategory(WindowsBuildGroup.Archive);
    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    private void OpenSource_Click(object sender, RoutedEventArgs e) =>
        OpenExternal("https://adderly.top/builds");

    private void Details_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: WindowsBuildInfo build } && !string.IsNullOrWhiteSpace(build.DetailsUrl))
            OpenExternal(build.DetailsUrl);
    }

    private void PrimaryDownload_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: WindowsBuildInfo build } || build.Downloads.Count == 0)
            return;

        if (build.Downloads.Count == 1)
        {
            OpenExternal(build.Downloads[0].Url);
            return;
        }

        DownloadsItemsControl.ItemsSource = build.Downloads;
        DownloadsSection.Visibility = Visibility.Visible;
        CatalogStatusText.Text = $"Выберите источник загрузки для «{build.Title}».";
        DownloadsSection.BringIntoView();
    }

    private void Download_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: WindowsBuildDownload download })
            OpenExternal(download.Url);
    }

    private static void OpenExternal(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return;
        if (uri.Scheme is not ("https" or "http" or "magnet"))
            return;

        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }
}
