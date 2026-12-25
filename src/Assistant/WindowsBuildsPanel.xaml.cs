using AngleSharp.Html.Parser;
using Microsoft.Win32;
using Microsoft.Web.WebView2.Core;
using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Collections.ObjectModel;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Animation;

namespace Assistant;

public sealed class PlannedBuildImageConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 2 || values[0] is not string imageUrl ||
            !Uri.TryCreate(imageUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps)
            return DependencyProperty.UnsetValue;

        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.UriSource = uri;
        bitmap.CacheOption = BitmapCacheOption.OnDemand;
        bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        bitmap.EndInit();

        if (values[1] is WindowsBuildGroup.Planned)
            return new FormatConvertedBitmap(bitmap, PixelFormats.Gray8, null, 0);

        return bitmap;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public partial class WindowsBuildsPanel : UserControl
{
    private const double HoverImageScale = 1.04;
    private const double HoverCardLift = 3.0;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(30) };
    private static readonly HttpClient CoverHttp = CreateCoverHttpClient();
    private static readonly ConcurrentDictionary<string, Lazy<Task<BitmapSource?>>> CoverLoads = new(StringComparer.Ordinal);
    private static readonly SemaphoreSlim CoverLoadLimiter = new(4, 4);
    private static readonly string CoverCacheDirectory = AppDataPaths.Cache("WindowsBuildCovers");
    private readonly WindowsBuildCatalogService _catalogService = new();
    private readonly ObservableCollection<WindowsBuildInfo> _allBuilds = [];
    private readonly UIElement _catalogView;
    private readonly StackPanel _detailView = new() { Margin = new Thickness(0, 0, 0, 20) };
    private CancellationTokenSource? _refreshCancellation;
    private CancellationTokenSource? _downloadCancellation;
    private WindowsBuildGroup _selectedGroup = WindowsBuildGroup.Current;
    private WindowsBuildInfo? _selectedBuild;
    private ProgressBar? _downloadProgress;
    private TextBlock? _downloadStatus;
    private static readonly SemaphoreSlim GalleryLoadLimiter = new(4, 4);
    private List<Uri> _galleryImageUris = [];
    private List<Task<BitmapImage?>> _galleryImageTasks = [];
    private int _galleryImageIndex;
    private UIElement? _imageViewerReturnContent;
    private bool _youtubeRequestFiltersRegistered;
    private string? _activeVideoId;

    public WindowsBuildsPanel()
    {
        InitializeComponent();
        _catalogView = MainScrollViewer.Content as UIElement
            ?? throw new InvalidOperationException("Catalog view was not initialized.");
        CurrentBuildsItemsControl.ItemsSource = Array.Empty<WindowsBuildInfo>();
        PlannedBuildsItemsControl.ItemsSource = Array.Empty<WindowsBuildInfo>();
        ArchiveBuildsItemsControl.ItemsSource = Array.Empty<WindowsBuildInfo>();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Escape && _imageViewerReturnContent is not null)
            {
                CloseImageViewer();
                e.Handled = true;
            }
        };
        Unloaded += (_, _) =>
        {
            _refreshCancellation?.Cancel();
            _downloadCancellation?.Cancel();
        };
    }

    private async void PlayReinstallVideo_Click(object sender, RoutedEventArgs e) =>
        await ShowVideoAsync("Как переустановить Windows без флешки?", "nBvSLOUS03Y");

    private async void PlayInstallVideo_Click(object sender, RoutedEventArgs e) =>
        await ShowVideoAsync("Как установить Windows правильно?", "ckCrrp2WuMc");

    private void AnimateVideoPanel(bool expand)
    {
        var panel = VideoPlayerPanel;
        var duration = AssistantMotion.TransitionDuration;

        // Cancel any in-flight transition before starting the next one.
        panel.BeginAnimation(FrameworkElement.MaxHeightProperty, null);
        panel.BeginAnimation(UIElement.OpacityProperty, null);

        if (expand)
        {
            // WebView2 uses a native child window; keep it hidden during the WPF
            // transition and reveal it only after the panel has finished expanding.
            VideoPlayer.Visibility = Visibility.Hidden;
            panel.Visibility = Visibility.Visible;
            panel.MaxHeight = double.PositiveInfinity;
            panel.Opacity = 0;
            panel.UpdateLayout();

            var targetHeight = Math.Max(panel.DesiredSize.Height, panel.ActualHeight);
            if (targetHeight <= 0)
                targetHeight = 430;

            panel.MaxHeight = 0;
            panel.Opacity = 0;

            var expandHeight = new DoubleAnimation(0, targetHeight, duration)
            {
                EasingFunction = AssistantMotion.CreateEaseOut(),
                FillBehavior = FillBehavior.HoldEnd
            };
            expandHeight.Completed += (_, _) =>
            {
                panel.BeginAnimation(FrameworkElement.MaxHeightProperty, null);
                panel.MaxHeight = double.PositiveInfinity;
                VideoPlayer.Visibility = Visibility.Visible;
            };
            panel.BeginAnimation(FrameworkElement.MaxHeightProperty, expandHeight);

            var fadeIn = new DoubleAnimation(0, 1, duration)
            {
                EasingFunction = AssistantMotion.CreateEaseOut(),
                FillBehavior = FillBehavior.HoldEnd
            };
            fadeIn.Completed += (_, _) =>
            {
                panel.BeginAnimation(UIElement.OpacityProperty, null);
                panel.Opacity = 1;
            };
            panel.BeginAnimation(UIElement.OpacityProperty, fadeIn);
            return;
        }

        var currentHeight = Math.Max(panel.ActualHeight, panel.DesiredSize.Height);
        if (currentHeight <= 0)
        {
            panel.Visibility = Visibility.Collapsed;
            panel.MaxHeight = double.PositiveInfinity;
            panel.Opacity = 0;
            return;
        }

        // Hide the native WebView2 window immediately: WPF clipping/opacity
        // animations cannot reliably clip its HWND airspace.
        VideoPlayer.Visibility = Visibility.Hidden;
        panel.MaxHeight = currentHeight;
        var collapse = new DoubleAnimation(currentHeight, 0, duration)
        {
            EasingFunction = AssistantMotion.CreateEaseInOut(),
            FillBehavior = FillBehavior.HoldEnd
        };
        collapse.Completed += (_, _) =>
        {
            panel.BeginAnimation(FrameworkElement.MaxHeightProperty, null);
            panel.BeginAnimation(UIElement.OpacityProperty, null);
            panel.MaxHeight = double.PositiveInfinity;
            panel.Opacity = 0;
            panel.Visibility = Visibility.Collapsed;
        };
        panel.BeginAnimation(FrameworkElement.MaxHeightProperty, collapse);

        var fadeOut = new DoubleAnimation(panel.Opacity, 0, duration)
        {
            EasingFunction = AssistantMotion.CreateEaseIn(),
            FillBehavior = FillBehavior.HoldEnd
        };
        panel.BeginAnimation(UIElement.OpacityProperty, fadeOut);
    }

    private async Task ShowVideoAsync(string title, string videoId)
    {
        if (VideoPlayerPanel.Visibility == Visibility.Visible &&
            string.Equals(_activeVideoId, videoId, StringComparison.Ordinal))
        {
            try { VideoPlayer.CoreWebView2?.Stop(); } catch { }
            AnimateVideoPanel(false);
            _activeVideoId = null;
            ReinstallVideoButton.Content = "Как переустановить Windows без флешки?  ▾";
            InstallVideoButton.Content = "Как установить Windows правильно?  ▾";
            return;
        }

        AnimateVideoPanel(true);
        _activeVideoId = videoId;
        ReinstallVideoButton.Content = title == "Как переустановить Windows без флешки?"
            ? "Как переустановить Windows без флешки?  ▴"
            : "Как переустановить Windows без флешки?  ▾";
        InstallVideoButton.Content = title == "Как установить Windows правильно?"
            ? "Как установить Windows правильно?  ▴"
            : "Как установить Windows правильно?  ▾";
        VideoPlayerStatus.Text = "Подключаю видеоплеер…";

        try
        {
            await VideoPlayer.EnsureCoreWebView2Async();
            var core = VideoPlayer.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;

            // YouTube checks the Referer on player and media subrequests too,
            // not only on the first navigation. Apply it consistently to all
            // YouTube-owned requests made by the embedded player.
            if (!_youtubeRequestFiltersRegistered)
            {
                core.AddWebResourceRequestedFilter("*youtube.com/*", CoreWebView2WebResourceContext.All);
                core.AddWebResourceRequestedFilter("*youtube-nocookie.com/*", CoreWebView2WebResourceContext.All);
                core.AddWebResourceRequestedFilter("*googlevideo.com/*", CoreWebView2WebResourceContext.All);
                core.AddWebResourceRequestedFilter("*ytimg.com/*", CoreWebView2WebResourceContext.All);
                core.AddWebResourceRequestedFilter("*youtubei.googleapis.com/*", CoreWebView2WebResourceContext.All);
                core.WebResourceRequested += (_, args) =>
                {
                    try
                    {
                        var requestUri = new Uri(args.Request.Uri);
                        var host = requestUri.Host;
                        if (host.Equals("youtube.com", StringComparison.OrdinalIgnoreCase) ||
                            host.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase) ||
                            host.Equals("youtube-nocookie.com", StringComparison.OrdinalIgnoreCase) ||
                            host.EndsWith(".youtube-nocookie.com", StringComparison.OrdinalIgnoreCase) ||
                            host.Equals("googlevideo.com", StringComparison.OrdinalIgnoreCase) ||
                            host.EndsWith(".googlevideo.com", StringComparison.OrdinalIgnoreCase) ||
                            host.Equals("ytimg.com", StringComparison.OrdinalIgnoreCase) ||
                            host.EndsWith(".ytimg.com", StringComparison.OrdinalIgnoreCase) ||
                            host.Equals("youtubei.googleapis.com", StringComparison.OrdinalIgnoreCase))
                        {
                            args.Request.Headers.SetHeader("Referer", "https://github.com/");
                        }
                    }
                    catch (Exception)
                    {
                        // Ignore malformed or unsupported subresource requests.
                    }
                };
                _youtubeRequestFiltersRegistered = true;
            }

            var playerUri = new Uri($"https://www.youtube.com/embed/{videoId}?autoplay=0&rel=0&origin=https%3A%2F%2Fgithub.com");
            core.Navigate(playerUri.AbsoluteUri);
            VideoPlayerStatus.Text = "Видео загружается внутри Assistant.";
        }
        catch (Exception ex)
        {
            VideoPlayerStatus.Text = $"Не удалось запустить встроенное видео. Проверьте наличие Microsoft Edge WebView2 Runtime. {ex.Message}";
        }
    }

    private void CloseVideo_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            VideoPlayer.CoreWebView2?.Stop();
        }
        catch
        {
            // The WebView2 runtime may not have finished initializing.
        }

        VideoPlayerPanel.Visibility = Visibility.Collapsed;
        VideoPlayerStatus.Text = string.Empty;
    }

    private static HttpClient CreateCoverHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(14) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Assistant-WindowsBuildCovers/1.0");
        return client;
    }

    private async void BuildCover_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not Image image || image.Tag is not string imageUrl ||
            !Uri.TryCreate(imageUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return;

        image.Source = null;
        image.Opacity = 0;
        try
        {
            var lazyLoad = CoverLoads.GetOrAdd(imageUrl,
                key => new Lazy<Task<BitmapSource?>>(() => LoadCoverAsync(key)));
            var source = await lazyLoad.Value;
            if (source is null)
            {
                CoverLoads.TryRemove(imageUrl, out _);
                return;
            }

            // A card can be rebound while its image is loading. Never apply an old result
            // to a different build card.
            if (!string.Equals(image.Tag as string, imageUrl, StringComparison.Ordinal))
                return;

            if (image.DataContext is WindowsBuildInfo { Group: WindowsBuildGroup.Planned })
            {
                var grayscale = new FormatConvertedBitmap(source, PixelFormats.Gray8, null, 0);
                if (grayscale.CanFreeze) grayscale.Freeze();
                image.Source = grayscale;
            }
            else
            {
                image.Source = source;
            }

            image.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(
                0, 1, AssistantMotion.TransitionDuration)
            {
                EasingFunction = AssistantMotion.CreateEaseOut()
            });
        }
        catch
        {
            CoverLoads.TryRemove(imageUrl, out _);
            // Keep the card's styled placeholder visible. A later tab visit can retry.
        }
    }

    private static async Task<BitmapSource?> LoadCoverAsync(string imageUrl)
    {
        Directory.CreateDirectory(CoverCacheDirectory);
        var cacheName = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(imageUrl))) + ".img";
        var cachePath = Path.Combine(CoverCacheDirectory, cacheName);

        if (File.Exists(cachePath))
        {
            try
            {
                var cached = await File.ReadAllBytesAsync(cachePath);
                var cachedBitmap = DecodeCover(cached);
                if (cachedBitmap is not null)
                    return cachedBitmap;
                File.Delete(cachePath);
            }
            catch
            {
                try { File.Delete(cachePath); } catch { }
            }
        }

        await CoverLoadLimiter.WaitAsync();
        try
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    using var response = await CoverHttp.GetAsync(imageUrl, HttpCompletionOption.ResponseHeadersRead);
                    response.EnsureSuccessStatusCode();
                    var bytes = await response.Content.ReadAsByteArrayAsync();
                    if (bytes.Length is < 128 or > 20 * 1024 * 1024)
                        throw new InvalidDataException("Некорректный размер обложки.");

                    var bitmap = DecodeCover(bytes);
                    if (bitmap is null)
                        throw new InvalidDataException("Не удалось декодировать обложку.");

                    var temporaryPath = cachePath + ".tmp";
                    await File.WriteAllBytesAsync(temporaryPath, bytes);
                    File.Move(temporaryPath, cachePath, true);
                    return bitmap;
                }
                catch when (attempt < 2)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(350 * (attempt + 1)));
                }
            }

            return null;
        }
        finally
        {
            CoverLoadLimiter.Release();
        }
    }

    private static BitmapSource? DecodeCover(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        if (bitmap.CanFreeze) bitmap.Freeze();
        return bitmap;
    }

    private void BuildCover_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is not Image image || image.ActualWidth <= 0 || image.ActualHeight <= 0)
            return;

        image.Clip = new RectangleGeometry(
            new Rect(0, 0, image.ActualWidth, image.ActualHeight),
            10,
            10);
    }

    private static void AnimateGalleryScreenshot(Border frame, Image image, bool isHovered)
    {
        var easing = new System.Windows.Media.Animation.CubicEase
        {
            EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut
        };
        var duration = AssistantMotion.StandardDuration;

        if (image.RenderTransform is not ScaleTransform scale || scale.IsFrozen)
        {
            scale = image.RenderTransform is ScaleTransform frozenScale
                ? frozenScale.Clone()
                : new ScaleTransform(1, 1);
            image.RenderTransform = scale;
        }

        image.RenderTransformOrigin = new System.Windows.Point(0.5, 0.5);
        scale.BeginAnimation(
            ScaleTransform.ScaleXProperty,
            new System.Windows.Media.Animation.DoubleAnimation(
                isHovered ? HoverImageScale : 1.0, duration) { EasingFunction = easing });
        scale.BeginAnimation(
            ScaleTransform.ScaleYProperty,
            new System.Windows.Media.Animation.DoubleAnimation(
                isHovered ? HoverImageScale : 1.0, duration) { EasingFunction = easing });

        if (frame.BorderBrush is not SolidColorBrush borderBrush)
        {
            borderBrush = Brush("#49305F");
            frame.BorderBrush = borderBrush;
        }
        else if (borderBrush.IsFrozen)
        {
            borderBrush = borderBrush.Clone();
            frame.BorderBrush = borderBrush;
        }

        borderBrush.BeginAnimation(
            SolidColorBrush.ColorProperty,
            new System.Windows.Media.Animation.ColorAnimation(
                isHovered ? Color.FromRgb(0xA6, 0x5C, 0xF0) : Color.FromRgb(0x49, 0x30, 0x5F),
                duration) { EasingFunction = easing });
    }

    private void BuildCard_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        AnimateBuildCard(sender as Border, isHovered: true);
    }

    private void BuildCard_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        AnimateBuildCard(sender as Border, isHovered: false);
    }

    private static void AnimateBuildCard(Border? card, bool isHovered)
    {
        if (card is null)
            return;

        var duration = AssistantMotion.StandardDuration;
        var easing = new System.Windows.Media.Animation.CubicEase
        {
            EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut
        };

        if (card.RenderTransform is not TranslateTransform translate || translate.IsFrozen)
        {
            translate = card.RenderTransform is TranslateTransform frozen
                ? frozen.Clone()
                : new TranslateTransform();
            card.RenderTransform = translate;
        }

        translate.BeginAnimation(
            TranslateTransform.YProperty,
            new System.Windows.Media.Animation.DoubleAnimation(
                isHovered ? -HoverCardLift : 0, duration) { EasingFunction = easing });

        if (card.BorderBrush is not SolidColorBrush borderBrush)
        {
            borderBrush = Brush("#30203D");
            card.BorderBrush = borderBrush;
        }
        else if (borderBrush.IsFrozen)
        {
            borderBrush = borderBrush.Clone();
            card.BorderBrush = borderBrush;
        }

        borderBrush.BeginAnimation(
            SolidColorBrush.ColorProperty,
            new System.Windows.Media.Animation.ColorAnimation(
                isHovered ? Color.FromRgb(0x9B, 0x5C, 0xD8) : Color.FromRgb(0x30, 0x20, 0x3D),
                duration) { EasingFunction = easing });

        if (card.Background is not SolidColorBrush backgroundBrush)
        {
            backgroundBrush = Brush("#1A0B26");
            card.Background = backgroundBrush;
        }
        else if (backgroundBrush.IsFrozen)
        {
            backgroundBrush = backgroundBrush.Clone();
            card.Background = backgroundBrush;
        }

        backgroundBrush.BeginAnimation(
            SolidColorBrush.ColorProperty,
            new System.Windows.Media.Animation.ColorAnimation(
                isHovered ? Color.FromRgb(0x22, 0x10, 0x32) : Color.FromRgb(0x1A, 0x0B, 0x26),
                duration) { EasingFunction = easing });

        var image = FindDescendant<Image>(card);
        if (image is null)
            return;

        if (image.RenderTransform is not ScaleTransform scale || scale.IsFrozen)
        {
            scale = image.RenderTransform is ScaleTransform frozenScale
                ? frozenScale.Clone()
                : new ScaleTransform(1, 1);
            image.RenderTransform = scale;
        }

        image.RenderTransformOrigin = new System.Windows.Point(0.5, 0.5);
        scale.BeginAnimation(
            ScaleTransform.ScaleXProperty,
            new System.Windows.Media.Animation.DoubleAnimation(
                isHovered ? HoverImageScale : 1, duration) { EasingFunction = easing });
        scale.BeginAnimation(
            ScaleTransform.ScaleYProperty,
            new System.Windows.Media.Animation.DoubleAnimation(
                isHovered ? HoverImageScale : 1, duration) { EasingFunction = easing });
    }

    private static T? FindDescendant<T>(DependencyObject parent) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
                return match;

            var nested = FindDescendant<T>(child);
            if (nested is not null)
                return nested;
        }

        return null;
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        await RefreshAsync();
    }

    public async Task RefreshAsync()
    {
        if (_selectedBuild is not null)
            return;

        _refreshCancellation?.Cancel();
        _refreshCancellation?.Dispose();
        _refreshCancellation = new CancellationTokenSource();
        var token = _refreshCancellation.Token;

        // Show the last saved catalogue immediately instead of making the user wait
        // for the website before seeing anything.
        if (_allBuilds.Count == 0)
        {
            try
            {
                var cached = await _catalogService.LoadCachedAsync(token);
                if (token.IsCancellationRequested) return;
                if (cached.Count > 0)
                {
                    ApplyBuilds(cached);
                    CatalogStatusText.Text = "Показан сохранённый каталог. Проверяю обновления…";
                    CatalogUpdatedText.Text = _catalogService.LastUpdatedAt is DateTime cachedAt
                        ? $"Обновлено: {cachedAt.ToLocalTime():dd.MM.yyyy HH:mm}"
                        : string.Empty;
                }
            }
            catch (OperationCanceledException) { return; }
        }

        LoadingText.Visibility = _allBuilds.Count == 0 ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
        EmptyText.Visibility = System.Windows.Visibility.Collapsed;
        CatalogStatusText.Text = _allBuilds.Count > 0
            ? "Проверяю обновления каталога…"
            : "Подключаюсь к каталогу сборок…";

        try
        {
            var builds = await _catalogService.LoadAsync(token);
            if (token.IsCancellationRequested) return;
            ApplyBuilds(builds);

            CatalogStatusText.Text = _catalogService.LastLoadWasCached
                ? _catalogService.LastLoadUsedFallback
                    ? "Сайт временно недоступен. Показан резервный каталог."
                    : "Сайт временно недоступен. Показана последняя сохранённая версия."
                : "Каталог синхронизирован с adderly.top.";
            CatalogUpdatedText.Text = _catalogService.LastUpdatedAt is DateTime updated
                ? $"Обновлено: {updated.ToLocalTime():dd.MM.yyyy HH:mm}"
                : string.Empty;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            CatalogStatusText.Text = $"Не удалось загрузить каталог: {ex.Message}";
            if (_allBuilds.Count == 0)
                EmptyText.Visibility = System.Windows.Visibility.Visible;
        }
        finally
        {
            if (!token.IsCancellationRequested)
                LoadingText.Visibility = System.Windows.Visibility.Collapsed;
        }
    }

    private void ApplyBuilds(IReadOnlyList<WindowsBuildInfo> builds)
    {
        _allBuilds.Clear();
        foreach (var build in builds.OrderBy(x => x.Group).ThenBy(x => x.SortOrder))
            _allBuilds.Add(build);

        CurrentBuildsItemsControl.ItemsSource = _allBuilds.Where(x => x.Group == WindowsBuildGroup.Current).ToList();
        PlannedBuildsItemsControl.ItemsSource = _allBuilds.Where(x => x.Group == WindowsBuildGroup.Planned).ToList();
        ArchiveBuildsItemsControl.ItemsSource = _allBuilds.Where(x => x.Group == WindowsBuildGroup.Archive).ToList();
        EmptyText.Visibility = _allBuilds.Count == 0 ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
        ApplyCategory(_selectedGroup);
    }

    private void ApplyCategory(WindowsBuildGroup group)
    {
        _selectedGroup = group;
        // The catalogue is displayed as three website-style sections on one page.
        CurrentBuildsItemsControl.ItemsSource = _allBuilds.Where(x => x.Group == WindowsBuildGroup.Current).ToList();
        PlannedBuildsItemsControl.ItemsSource = _allBuilds.Where(x => x.Group == WindowsBuildGroup.Planned).ToList();
        ArchiveBuildsItemsControl.ItemsSource = _allBuilds.Where(x => x.Group == WindowsBuildGroup.Archive).ToList();
    }

    private async void BuildCard_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: WindowsBuildInfo build })
        {
            e.Handled = true;
            await ShowDetailsAsync(build);
        }
    }

    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: WindowsBuildDownload download })
            await DownloadInsideAppAsync(download);
    }

    private async void Details_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: WindowsBuildInfo build })
            await ShowDetailsAsync(build);
    }

    private async void DetailsText_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: WindowsBuildInfo build })
            await ShowDetailsAsync(build);
    }

    private async void PrimaryDownload_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: WindowsBuildInfo build })
            await ShowDetailsAsync(build, focusDownloads: true);
    }

    private async Task TransitionContentAsync(UIElement nextContent)
    {
        if (MainScrollViewer.Content is UIElement current && !ReferenceEquals(current, nextContent))
        {
            var currentTransform = current.RenderTransform as TranslateTransform;
            if (currentTransform is null)
            {
                currentTransform = new TranslateTransform();
                current.RenderTransform = currentTransform;
            }

            var fadeOut = new System.Windows.Media.Animation.DoubleAnimation(
                1, 0, AssistantMotion.StandardDuration)
            {
                EasingFunction = new System.Windows.Media.Animation.CubicEase
                {
                    EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut
                }
            };
            var slideOut = new System.Windows.Media.Animation.DoubleAnimation(
                0, -8, AssistantMotion.StandardDuration)
            {
                EasingFunction = new System.Windows.Media.Animation.CubicEase
                {
                    EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut
                }
            };

            var completed = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            fadeOut.Completed += (_, _) => completed.TrySetResult(true);
            current.BeginAnimation(OpacityProperty, fadeOut);
            currentTransform.BeginAnimation(TranslateTransform.YProperty, slideOut);
            await completed.Task;
        }

        MainScrollViewer.Content = nextContent;
        nextContent.Opacity = 0;
        var transform = nextContent.RenderTransform as TranslateTransform;
        if (transform is null)
        {
            transform = new TranslateTransform();
            nextContent.RenderTransform = transform;
        }
        transform.Y = 10;
        MainScrollViewer.UpdateLayout();

        var fadeIn = new System.Windows.Media.Animation.DoubleAnimation(
            0, 1, AssistantMotion.StandardDuration)
        {
            EasingFunction = new System.Windows.Media.Animation.CubicEase
            {
                EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut
            }
        };
        var slideIn = new System.Windows.Media.Animation.DoubleAnimation(
            10, 0, AssistantMotion.StandardDuration)
        {
            EasingFunction = new System.Windows.Media.Animation.CubicEase
            {
                EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut
            }
        };
        nextContent.BeginAnimation(OpacityProperty, fadeIn);
        transform.BeginAnimation(TranslateTransform.YProperty, slideIn);
    }

    private async Task ShowDetailsAsync(WindowsBuildInfo build, bool focusDownloads = false)
    {
        _selectedBuild = build;
        _detailView.Children.Clear();
        await TransitionContentAsync(_detailView);
        MainScrollViewer.ScrollToTop();

        var back = MakeButton("Все сборки", secondary: true);
        back.Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
            VerticalAlignment = System.Windows.VerticalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Text = "‹",
                    FontSize = 30,
                    FontWeight = FontWeights.Normal,
                    Foreground = Brush("#D8B4FE"),
                    Margin = new Thickness(0, -4, 10, 0),
                    VerticalAlignment = System.Windows.VerticalAlignment.Center
                },
                new TextBlock
                {
                    Text = "Все сборки",
                    FontSize = 14,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = Brush("#F5EFFA"),
                    VerticalAlignment = System.Windows.VerticalAlignment.Center
                }
            }
        };
        back.Height = 44;
        back.MinWidth = 0;
        back.Padding = new Thickness(0);
        back.HorizontalContentAlignment = System.Windows.HorizontalAlignment.Left;
        back.VerticalContentAlignment = System.Windows.VerticalAlignment.Center;
        back.Background = Brushes.Transparent;
        back.BorderBrush = Brushes.Transparent;
        back.BorderThickness = new Thickness(0);
        back.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
        back.Margin = new Thickness(0, 0, 0, 22);
        back.Click += async (_, _) =>
        {
            _downloadCancellation?.Cancel();
            _selectedBuild = null;
            await TransitionContentAsync(_catalogView);
            MainScrollViewer.ScrollToTop();
        };
        _detailView.Children.Add(back);

        _detailView.Children.Add(new TextBlock
        {
            Text = build.Title, FontSize = 27, FontWeight = FontWeights.Bold,
            Foreground = Brush("#F5EFFA"), TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        });
        _detailView.Children.Add(new TextBlock
        {
            Text = $"{build.WindowsVersion}   ·   Сборка {build.BuildNumber}   ·   {build.Edition}",
            FontSize = 11, Foreground = Brush("#C4A5E8"), Margin = new Thickness(0, 0, 0, 18)
        });

        var galleryTitle = MakeHeading("Галерея сборки");
        _detailView.Children.Add(galleryTitle);
        _galleryImageUris = [];
        _galleryImageIndex = 0;
        var galleryItems = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 0, 12)
        };
        var gallery = new ScrollViewer
        {
            Content = galleryItems,
            HorizontalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Disabled,
            PanningMode = System.Windows.Controls.PanningMode.HorizontalOnly,
            MaxHeight = 450,
            Focusable = false
        };
        gallery.PreviewMouseWheel += (_, e) =>
        {
            if (Math.Abs(e.Delta) > 0)
            {
                gallery.ScrollToHorizontalOffset(gallery.HorizontalOffset - e.Delta);
                e.Handled = true;
            }
        };

        _detailView.Children.Add(gallery);
        var loading = MakeParagraph("Загружаю описание и оригинальные скриншоты рабочего стола…");
        _detailView.Children.Add(loading);

        var changesPanel = new StackPanel();
        _detailView.Children.Add(changesPanel);
        var downloadHeading = MakeHeading("Загрузка");
        _detailView.Children.Add(downloadHeading);
        var downloadButtons = new StackPanel();
        _detailView.Children.Add(downloadButtons);
        _downloadProgress = new ProgressBar
        {
            Height = 5, Minimum = 0, Maximum = 100, Visibility = System.Windows.Visibility.Collapsed,
            Margin = new Thickness(0, 12, 0, 5)
        };
        _detailView.Children.Add(_downloadProgress);
        _downloadStatus = MakeParagraph("");
        _detailView.Children.Add(_downloadStatus);

        if (string.IsNullOrWhiteSpace(build.DetailsUrl) ||
            !Uri.TryCreate(build.DetailsUrl, UriKind.Absolute, out var pageUri) ||
            pageUri.Scheme != Uri.UriSchemeHttps)
        {
            loading.Text = "Подробная страница ещё не опубликована.";
            downloadHeading.Visibility = System.Windows.Visibility.Collapsed;
            return;
        }

        try
        {
            var html = await Http.GetStringAsync(pageUri);
            var document = new HtmlParser().ParseDocument(html);

            // The author marks actual desktop screenshots with this exact alt text.
            var screenshots = document.QuerySelectorAll("img[alt*='Рабочий стол MakuOS']")
                .Select(img => img.GetAttribute("data-src") ?? img.GetAttribute("data-lazy-src") ?? img.GetAttribute("src"))
                .Where(src => !string.IsNullOrWhiteSpace(src))
                .Select(src => Uri.TryCreate(pageUri, src, out var imageUri) &&
                               imageUri.Scheme == Uri.UriSchemeHttps &&
                               imageUri.Host.Equals("adderly.top", StringComparison.OrdinalIgnoreCase)
                    ? imageUri : null)
                .Where(uri => uri is not null)
                .DistinctBy(uri => uri!.AbsoluteUri)
                .ToList();

            _galleryImageUris = screenshots.Select(uri => uri!).ToList();
            _galleryImageTasks = _galleryImageUris
                .Select(uri => LoadGalleryBitmapSafelyAsync(uri))
                .ToList();

            for (var imageIndex = 0; imageIndex < _galleryImageUris.Count; imageIndex++)
            {
                var capturedIndex = imageIndex;
                var image = new Image
                {
                    Stretch = Stretch.Uniform,
                    Width = 520,
                    Height = 292,
                    Cursor = System.Windows.Input.Cursors.Hand
                };
                _ = SetGalleryThumbnailAsync(image, capturedIndex);
                var frame = new Border
                {
                    Background = Brush("#100B17"), BorderBrush = Brush("#49305F"),
                    BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(13),
                    Padding = new Thickness(7), Margin = new Thickness(0, 0, 12, 12),
                    Child = image,
                    Cursor = System.Windows.Input.Cursors.Hand,
                    ClipToBounds = true,
                    ToolTip = "Открыть изображение"
                };
                frame.MouseEnter += (_, _) => AnimateGalleryScreenshot(frame, image, isHovered: true);
                frame.MouseLeave += (_, _) => AnimateGalleryScreenshot(frame, image, isHovered: false);
                frame.MouseLeftButtonUp += (_, e) =>
                {
                    e.Handled = true;
                    ShowImageViewer(capturedIndex);
                };
                galleryItems.Children.Add(frame);
            }

            if (galleryItems.Children.Count == 0)
                galleryItems.Children.Add(MakeParagraph("Автор пока не добавил скриншоты рабочего стола для этой сборки."));

            loading.Visibility = System.Windows.Visibility.Collapsed;
            var intro = document.QuerySelectorAll("p")
                .Select(x => Clean(x.TextContent))
                .FirstOrDefault(x => x.Length > 25 && x.Length < 350 &&
                    !x.Contains("©", StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(intro))
                changesPanel.Children.Add(MakeParagraph(intro));

            foreach (var heading in document.QuerySelectorAll("h2,h3"))
            {
                var title = Clean(heading.TextContent);
                if (title.Length == 0 || title.Contains("Скачать", StringComparison.OrdinalIgnoreCase))
                    continue;
                changesPanel.Children.Add(MakeHeading(title));
                var next = heading.NextElementSibling;
                var count = 0;
                while (next is not null && !new[] { "H1", "H2", "H3" }.Contains(next.TagName, StringComparer.OrdinalIgnoreCase) && count++ < 35)
                {
                    if (next.TagName.Equals("UL", StringComparison.OrdinalIgnoreCase) ||
                        next.TagName.Equals("OL", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (var li in next.QuerySelectorAll("li"))
                            changesPanel.Children.Add(MakeBullet(Clean(li.TextContent)));
                    }
                    else if (next.TagName.Equals("P", StringComparison.OrdinalIgnoreCase))
                    {
                        var text = Clean(next.TextContent);
                        if (text.Length > 0) changesPanel.Children.Add(MakeParagraph(text));
                    }
                    next = next.NextElementSibling;
                }
            }

            var pageDownloads = ExtractDownloadLinks(document, pageUri);

            var sources = (pageDownloads.Count > 0 ? pageDownloads : build.Downloads)
                .Where(x => IsSupportedDownloadHost(x.Url))
                // The same provider URL can legitimately be reused by separate editions
                // (for example, Defender enabled/disabled). Deduplicate only within a
                // single website section, never across different download headings.
                .GroupBy(x => $"{Clean(x.SectionTitle)}\u001f{x.Url}", StringComparer.OrdinalIgnoreCase)
                .Select(group => group.First())
                .ToList();
            if (sources.Count == 0)
            {
                downloadHeading.Text = "Загрузка пока недоступна";
                downloadButtons.Children.Add(MakeParagraph("Автор ещё не опубликовал ссылку для этой версии."));
            }
            else
            {
                BuildDownloadButtons(downloadButtons, sources, build.Title);
            }
        }
        catch (Exception ex)
        {
            loading.Text = $"Не удалось загрузить подробности: {ex.Message}";
            if (build.Downloads.Count == 0)
            {
                downloadHeading.Text = "Ссылки загрузки недоступны";
            }
            else
            {
                BuildDownloadButtons(
                    downloadButtons,
                    build.Downloads.Where(x => IsSupportedDownloadHost(x.Url))
                        .GroupBy(x => $"{Clean(x.SectionTitle)}\u001f{x.Url}", StringComparer.OrdinalIgnoreCase)
                        .Select(group => group.First()).ToList(),
                    build.Title);
            }
        }

        if (focusDownloads)
            downloadHeading.BringIntoView();
    }

    private static async Task<BitmapImage?> LoadGalleryBitmapSafelyAsync(Uri uri)
    {
        await GalleryLoadLimiter.WaitAsync();
        try { return await LoadGalleryBitmapAsync(uri); }
        catch { return null; }
        finally { GalleryLoadLimiter.Release(); }
    }

    private async Task SetGalleryThumbnailAsync(Image image, int index)
    {
        if (index < 0 || index >= _galleryImageTasks.Count) return;
        try
        {
            var bitmap = await _galleryImageTasks[index];
            image.Source = bitmap;
        }
        catch { }
    }

    private async Task UpdateViewerImageAsync(int index, Image image, TextBlock counter)
    {
        try
        {
            var bitmap = await _galleryImageTasks[index];
            if (index != _galleryImageIndex) return;
            image.Source = bitmap;
            counter.Text = bitmap is null
                ? $"Не удалось загрузить изображение  ·  {index + 1} / {_galleryImageUris.Count}"
                : $"{index + 1} / {_galleryImageUris.Count}";
        }
        catch
        {
            if (index == _galleryImageIndex)
                counter.Text = $"Не удалось загрузить изображение  ·  {index + 1} / {_galleryImageUris.Count}";
        }
    }

    private static async Task<BitmapImage> LoadGalleryBitmapAsync(Uri uri)
    {
        var bytes = await Http.GetByteArrayAsync(uri);
        using var stream = new MemoryStream(bytes);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private void ShowImageViewer(int index)
    {
        if (_galleryImageUris.Count == 0 || index < 0 || index >= _galleryImageUris.Count)
            return;

        _galleryImageIndex = index;
        _imageViewerReturnContent = MainScrollViewer.Content as UIElement;
        var root = new Grid { Background = Brush("#F5000000") };
        var image = new Image { Stretch = Stretch.Uniform, Margin = new Thickness(72, 58, 72, 64) };
        var counter = new TextBlock
        {
            Foreground = Brush("#E9D5FF"), FontSize = 12, FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center, VerticalAlignment = System.Windows.VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 24)
        };
        void UpdateImage()
        {
            var requestedIndex = _galleryImageIndex;
            if (_galleryImageTasks[requestedIndex].IsCompletedSuccessfully)
            {
                var cachedImage = _galleryImageTasks[requestedIndex].Result;
                image.Source = cachedImage;
                counter.Text = cachedImage is null
                    ? $"Изображение недоступно  ·  {requestedIndex + 1} / {_galleryImageUris.Count}"
                    : $"{requestedIndex + 1} / {_galleryImageUris.Count}";
                return;
            }

            image.Source = null;
            counter.Text = $"Подготавливаем изображение…  {requestedIndex + 1} / {_galleryImageUris.Count}";
            _ = UpdateViewerImageAsync(requestedIndex, image, counter);
        }

        Button MakeViewerGlyph(string content, System.Windows.HorizontalAlignment alignment, Action click, bool top = false)
        {
            var button = new Button
            {
                Content = content,
                Width = top ? 42 : 64,
                Height = top ? 42 : 84,
                Padding = new Thickness(0),
                Background = Brushes.Transparent,
                Foreground = Brush("#D8B4FE"),
                BorderBrush = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                FontSize = top ? 25 : 48,
                FontWeight = FontWeights.Light,
                HorizontalAlignment = alignment,
                VerticalAlignment = top ? System.Windows.VerticalAlignment.Top : System.Windows.VerticalAlignment.Center,
                Margin = top
                    ? new Thickness(18, 18, 0, 0)
                    : alignment == System.Windows.HorizontalAlignment.Left
                        ? new Thickness(12, 0, 0, 0)
                        : new Thickness(0, 0, 12, 0),
                Cursor = System.Windows.Input.Cursors.Hand,
                Focusable = false
            };
            var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
            presenter.SetValue(ContentPresenter.HorizontalAlignmentProperty, System.Windows.HorizontalAlignment.Center);
            presenter.SetValue(ContentPresenter.VerticalAlignmentProperty, System.Windows.VerticalAlignment.Center);
            button.Template = new ControlTemplate(typeof(Button)) { VisualTree = presenter };
            button.Click += (_, _) => click();
            return button;
        }

        var close = MakeViewerGlyph("×", System.Windows.HorizontalAlignment.Left, CloseImageViewer, top: true);
        close.Background = Brush("#171020");
        close.BorderBrush = Brush("#49305F");
        close.BorderThickness = new Thickness(1);
        close.ToolTip = "Закрыть просмотр";
        var closeBorder = new FrameworkElementFactory(typeof(Border));
        closeBorder.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        closeBorder.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        closeBorder.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
        closeBorder.SetValue(Border.CornerRadiusProperty, new CornerRadius(10));
        var closeContent = new FrameworkElementFactory(typeof(ContentPresenter));
        closeContent.SetValue(ContentPresenter.HorizontalAlignmentProperty, System.Windows.HorizontalAlignment.Center);
        closeContent.SetValue(ContentPresenter.VerticalAlignmentProperty, System.Windows.VerticalAlignment.Center);
        closeBorder.AppendChild(closeContent);
        close.Template = new ControlTemplate(typeof(Button)) { VisualTree = closeBorder };
        root.Children.Add(image);
        root.Children.Add(counter);
        root.Children.Add(MakeViewerGlyph("‹", System.Windows.HorizontalAlignment.Left, () =>
        {
            _galleryImageIndex = (_galleryImageIndex - 1 + _galleryImageUris.Count) % _galleryImageUris.Count;
            UpdateImage();
        }));
        root.Children.Add(MakeViewerGlyph("›", System.Windows.HorizontalAlignment.Right, () =>
        {
            _galleryImageIndex = (_galleryImageIndex + 1) % _galleryImageUris.Count;
            UpdateImage();
        }));
        root.Children.Add(close);
        root.KeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Escape) CloseImageViewer();
            else if (e.Key == System.Windows.Input.Key.Left)
            {
                _galleryImageIndex = (_galleryImageIndex - 1 + _galleryImageUris.Count) % _galleryImageUris.Count;
                UpdateImage();
            }
            else if (e.Key == System.Windows.Input.Key.Right)
            {
                _galleryImageIndex = (_galleryImageIndex + 1) % _galleryImageUris.Count;
                UpdateImage();
            }
        };
        root.Focusable = true;
        MainScrollViewer.Content = root;
        root.Focus();
        UpdateImage();
    }

    private void CloseImageViewer()
    {
        if (_imageViewerReturnContent is not null)
        {
            MainScrollViewer.Content = _imageViewerReturnContent;
            _imageViewerReturnContent = null;
        }
    }

    private async Task DownloadInsideAppAsync(WindowsBuildDownload source)
    {
        if (!IsSupportedDownloadHost(source.Url))
        {
            if (_downloadStatus is not null)
                _downloadStatus.Text = "Ссылка не является безопасным HTTPS-адресом загрузки.";
            return;
        }

        if (!ShowPreDownloadDialog())
            return;

        var isMega = IsMegaHost(source.Url);
        var directUrl = isMega ? null : await ResolveDirectDownloadAsync(source.Url);
        if (!isMega && directUrl is null)
        {
            if (_downloadStatus is not null)
                _downloadStatus.Text = "Не удалось получить прямую ссылку от хостинга. Проверьте, не изменилась ли ссылка на сайте.";
            return;
        }

        var dialog = new SaveFileDialog
        {
            FileName = isMega ? "MakuOS-download.iso" : GuessFileName(directUrl!),
            Filter = "Образы и архивы|*.iso;*.zip;*.7z;*.rar;*.torrent|Все файлы|*.*",
            AddExtension = false
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;

        _downloadCancellation?.Cancel();
        _downloadCancellation?.Dispose();
        _downloadCancellation = new CancellationTokenSource();
        var token = _downloadCancellation.Token;
        if (_downloadProgress is not null)
        {
            _downloadProgress.Value = 0;
            _downloadProgress.IsIndeterminate = isMega;
            _downloadProgress.Visibility = System.Windows.Visibility.Visible;
        }
        if (_downloadStatus is not null)
            _downloadStatus.Text = isMega ? "Подключение к MEGA…" : "Подключение к источнику…";

        try
        {
            if (isMega)
            {
                await Task.Run(() => DownloadMegaFile(source.Url, dialog.FileName), token);
                if (_downloadProgress is not null)
                {
                    _downloadProgress.IsIndeterminate = false;
                    _downloadProgress.Value = 100;
                }
            }
            else
            {
                using var response = await Http.GetAsync(directUrl!, HttpCompletionOption.ResponseHeadersRead, token);
                response.EnsureSuccessStatusCode();
                var mediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
                if (mediaType.Contains("html", StringComparison.OrdinalIgnoreCase) ||
                    mediaType.Contains("json", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Хостинг вернул веб-страницу вместо файла. Ссылка могла устареть или требовать подтверждения.");

                var total = response.Content.Headers.ContentLength;
                await using var input = await response.Content.ReadAsStreamAsync(token);
                await using var output = new FileStream(dialog.FileName, FileMode.Create, FileAccess.Write, FileShare.None, 131072, true);
                var buffer = new byte[131072];
                long received = 0;
                int read;
                while ((read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), token)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), token);
                    received += read;
                    if (_downloadProgress is not null && total is > 0)
                        _downloadProgress.Value = Math.Min(100, received * 100d / total.Value);
                    if (_downloadStatus is not null)
                        _downloadStatus.Text = total is > 0
                            ? $"Загружено {FormatBytes(received)} из {FormatBytes(total.Value)}"
                            : $"Загружено {FormatBytes(received)}";
                }
            }

            if (_downloadProgress is not null)
            {
                _downloadProgress.IsIndeterminate = false;
                _downloadProgress.Value = 100;
            }
            if (_downloadStatus is not null)
                _downloadStatus.Text = $"Готово. Файл сохранён: {dialog.FileName}";
        }
        catch (OperationCanceledException)
        {
            if (_downloadProgress is not null) _downloadProgress.IsIndeterminate = false;
            if (_downloadStatus is not null) _downloadStatus.Text = "Загрузка отменена.";
        }
        catch (Exception ex)
        {
            if (_downloadProgress is not null) _downloadProgress.IsIndeterminate = false;
            if (_downloadStatus is not null) _downloadStatus.Text = $"Ошибка загрузки: {ex.Message}";
        }
    }

    private static void DownloadMegaFile(string url, string destinationPath)
    {
        var client = new CG.Web.MegaApiClient.MegaApiClient();
        try
        {
            client.LoginAnonymous();
            var link = new Uri(url);
            var node = client.GetNodeFromLink(link);
            client.DownloadFile(link, destinationPath);
            if (node.Type != CG.Web.MegaApiClient.NodeType.File || !File.Exists(destinationPath))
                throw new InvalidDataException("MEGA не вернула ожидаемый файл.");
        }
        finally
        {
            try { client.Logout(); } catch { }
        }
    }

    private bool ShowPreDownloadDialog()
    {
        var dialog = new Window
        {
            Title = "Перед загрузкой MakuOS",
            Width = 560,
            SizeToContent = SizeToContent.Height,
            MinHeight = 0,
            MaxHeight = 720,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this),
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false
        };

        var surface = new Border
        {
            Background = Brush("#09070D"),
            BorderBrush = Brush("#392447"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(28, 25, 28, 24),
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = Colors.Black, BlurRadius = 34, ShadowDepth = 0, Opacity = 0.62
            }
        };

        var layout = new StackPanel();
        var eyebrow = new TextBlock
        {
            Text = "ASSISTANT  /  WINDOWS BUILDS",
            Foreground = Brush("#A78BFA"),
            FontSize = 10,
            FontWeight = FontWeights.Bold,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 10)
        };
        layout.Children.Add(eyebrow);

        layout.Children.Add(new TextBlock
        {
            Text = "Перед загрузкой MakuOS",
            Foreground = Brush("#F8F5FC"),
            FontSize = 24,
            FontWeight = FontWeights.Bold,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 12)
        });

        layout.Children.Add(new TextBlock
        {
            Text = "Убедитесь, что вы знаете, как переустанавливать Windows, и заранее подготовили драйверы для доступа к интернету. Марк Аддерли снял 2 видео ролика, которые помогут вам установить Windows.",
            Foreground = Brush("#B8ACBF"),
            FontSize = 13,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 21,
            Margin = new Thickness(8, 0, 8, 20)
        });

        Button CreateVideoButton(string title, string subtitle, string url)
        {
            var titleBlock = new TextBlock
            {
                Text = title,
                Foreground = Brush("#F4ECFA"),
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = System.Windows.VerticalAlignment.Center
            };
            var subtitleBlock = new TextBlock
            {
                Text = subtitle,
                Foreground = Brush("#9889A5"),
                FontSize = 11,
                Margin = new Thickness(0, 4, 0, 0)
            };
            var textStack = new StackPanel { VerticalAlignment = System.Windows.VerticalAlignment.Center };
            textStack.Children.Add(titleBlock);
            textStack.Children.Add(subtitleBlock);

            var play = new Border
            {
                Width = 36,
                Height = 36,
                CornerRadius = new CornerRadius(11),
                Background = Brush("#2A1740"),
                BorderBrush = Brush("#56347A"),
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 13, 0),
                Child = new TextBlock
                {
                    Text = "▶",
                    Foreground = Brush("#C4A5FF"),
                    FontSize = 13,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    VerticalAlignment = System.Windows.VerticalAlignment.Center
                }
            };
            var content = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = System.Windows.VerticalAlignment.Center };
            content.Children.Add(play);
            content.Children.Add(textStack);

            var button = MakeButton("", secondary: true);
            button.Content = content;
            button.Height = 66;
            button.HorizontalContentAlignment = System.Windows.HorizontalAlignment.Left;
            button.Padding = new Thickness(15, 0, 15, 0);
            button.Margin = new Thickness(0, 0, 0, 9);
            button.Click += (_, _) =>
            {
                try
                {
                    Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    MessageBox.Show(dialog, $"Не удалось открыть видео: {ex.Message}", "Assistant",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            };
            return button;
        }

        layout.Children.Add(CreateVideoButton(
            "Как переустановить Windows без флешки?",
            "Пошаговая инструкция · YouTube",
            "https://www.youtube.com/watch?v=nBvSLOUS03Y"));
        layout.Children.Add(CreateVideoButton(
            "Как установить Windows правильно?",
            "Подготовка и установка · YouTube",
            "https://www.youtube.com/watch?v=ckCrrp2WuMc"));

        var acknowledgement = new CheckBox
        {
            Content = new TextBlock
            {
                Text = "Я ознакомился с видео, знаю, как переустанавливать Windows, подготовил драйверы и готов к загрузке образа.",
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brush("#E9E0F0"),
                FontSize = 12,
                FontWeight = FontWeights.Medium,
                LineHeight = 19
            },
            VerticalContentAlignment = System.Windows.VerticalAlignment.Center,
            Margin = new Thickness(0),
            Padding = new Thickness(4)
        };
        var acknowledgementFrame = new Border
        {
            Background = Brush("#110C18"),
            BorderBrush = Brush("#30213D"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(0, 10, 0, 18),
            Child = acknowledgement
        };
        layout.Children.Add(acknowledgementFrame);

        var actions = new Grid();
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var continueButton = MakeButton("Продолжить", secondary: false);
        continueButton.Height = 46;
        continueButton.Margin = new Thickness(0, 0, 6, 0);
        continueButton.IsEnabled = false;
        continueButton.Opacity = 0.42;
        continueButton.Click += (_, _) => dialog.DialogResult = true;
        acknowledgement.Checked += (_, _) =>
        {
            continueButton.IsEnabled = true;
            continueButton.Opacity = 1;
        };
        acknowledgement.Unchecked += (_, _) =>
        {
            continueButton.IsEnabled = false;
            continueButton.Opacity = 0.42;
        };
        Grid.SetColumn(continueButton, 0);
        actions.Children.Add(continueButton);

        var cancelButton = MakeButton("Отмена", secondary: true);
        cancelButton.Height = 46;
        cancelButton.Margin = new Thickness(6, 0, 0, 0);
        cancelButton.Click += (_, _) => dialog.DialogResult = false;
        Grid.SetColumn(cancelButton, 1);
        actions.Children.Add(cancelButton);
        layout.Children.Add(actions);

        surface.Child = layout;
        dialog.Content = surface;
        return dialog.ShowDialog() == true;
    }

    private static List<WindowsBuildDownload> ExtractDownloadLinks(AngleSharp.Dom.IDocument document, Uri pageUri)
    {
        var result = new List<WindowsBuildDownload>();
        var candidates = new List<(string Url, string LabelText, string SectionHeading)>();
        var activeHeading = string.Empty;

        // Walk the document in source order so each download link stays associated
        // with its own section (for example, Defender enabled / disabled).
        foreach (var element in document.QuerySelectorAll(
            "h1,h2,h3,a[href],a[data-href],a[data-url],button[data-href],button[data-url]," +
            "[data-download-url],[data-link],[data-download],[data-file],[formaction],[onclick]"))
        {
            if (element.TagName is "H1" or "H2" or "H3")
            {
                var headingText = Clean(element.TextContent);
                // Keep the most recent download heading while traversing the DOM.
                // Unrelated headings (changes, settings, removed apps, etc.) must not
                // overwrite the heading that owns the next provider links.
                if (headingText.StartsWith("Скачать", StringComparison.OrdinalIgnoreCase))
                    activeHeading = headingText;
                continue;
            }

            var labelText = Clean($"{element.TextContent} {element.GetAttribute("aria-label")} {element.GetAttribute("title")} {element.QuerySelector("img")?.GetAttribute("alt")}");
            foreach (var attribute in new[] {
                "href", "data-href", "data-url", "data-download-url",
                "data-link", "data-download", "data-file", "formaction", "onclick"
            })
            {
                var value = element.GetAttribute(attribute);
                if (string.IsNullOrWhiteSpace(value)) continue;

                var decoded = value.Replace("\\/", "/", StringComparison.Ordinal)
                    .Replace("\\u0026", "&", StringComparison.OrdinalIgnoreCase)
                    .Replace("&amp;", "&", StringComparison.OrdinalIgnoreCase);
                var matches = Regex.Matches(decoded, @"https?://[^\s""'<>)]+", RegexOptions.IgnoreCase);

                if (matches.Count > 0)
                {
                    foreach (Match match in matches)
                        candidates.Add((match.Value.TrimEnd('.', ',', ';'), labelText, activeHeading));
                }
                else if (attribute != "onclick" && Uri.TryCreate(pageUri, decoded, out var resolved))
                {
                    candidates.Add((resolved.AbsoluteUri, labelText, activeHeading));
                }
            }
        }

        foreach (var candidate in candidates)
        {
            if (!Uri.TryCreate(pageUri, candidate.Url, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                continue;

            var label = GetDownloadLabel(uri, candidate.LabelText, candidate.SectionHeading);
            if (label is not null)
                result.Add(new WindowsBuildDownload { Label = label, Url = uri.AbsoluteUri, SectionTitle = GetDownloadSectionTitle(candidate.SectionHeading, pageUri) });
        }

        return result
            // A host URL may intentionally be reused by different editions/languages.
            // Keep one entry per provider URL inside each exact website section.
            .GroupBy(x => $"{x.SectionTitle}\u001f{x.Url}", StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
    }

    private static string GetDownloadSectionTitle(string heading, Uri pageUri)
    {
        heading = Clean(heading);
        if (heading.StartsWith("Скачать", StringComparison.OrdinalIgnoreCase))
            return heading;

        // Some older detail pages omit a separate heading above their download links.
        var pageTitle = Path.GetFileName(pageUri.AbsolutePath)
            .Replace('_', ' ')
            .Trim();
        return $"Скачать {pageTitle}";
    }

    private static string? GetDownloadLabel(Uri uri, string anchorText, string sectionHeading)
    {
        var host = uri.Host.ToLowerInvariant();
        if (host == "t.me" || host.EndsWith(".t.me", StringComparison.OrdinalIgnoreCase) ||
            host.Contains("telegram.me", StringComparison.OrdinalIgnoreCase) ||
            host.Contains("telegram.org", StringComparison.OrdinalIgnoreCase))
            return null;

        string? provider = null;
        if (host.Contains("pixeldrain")) provider = "PixelDrain";
        else if (host.Contains("mediafire")) provider = "MediaFire";
        else if (host.Contains("mega.nz") || host.Contains("mega.co.nz")) provider = "MEGA";
        else if (host is "drive.google.com" or "docs.google.com" ||
                 host.EndsWith(".googleusercontent.com", StringComparison.OrdinalIgnoreCase))
            provider = "Google Drive";
        else if (Regex.IsMatch(anchorText, @"(^|\s)скачать(\s|$)|(^|\s)download(\s|$)", RegexOptions.IgnoreCase))
            provider = host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;

        if (provider is null)
            return null;

        return "Скачать с " + provider;
    }

    private static bool IsMegaHost(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps &&
        (uri.Host.Contains("mega.nz", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.Contains("mega.co.nz", StringComparison.OrdinalIgnoreCase));

    private static bool IsSupportedDownloadHost(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps &&
        !uri.Host.Equals("adderly.top", StringComparison.OrdinalIgnoreCase) &&
        !uri.Host.EndsWith(".adderly.top", StringComparison.OrdinalIgnoreCase) &&
        uri.Host != "t.me" &&
        !uri.Host.EndsWith(".t.me", StringComparison.OrdinalIgnoreCase) &&
        !uri.Host.Contains("telegram", StringComparison.OrdinalIgnoreCase) &&
        !uri.Host.Contains("youtube", StringComparison.OrdinalIgnoreCase);

    private static async Task<string?> ResolveDirectDownloadAsync(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return null;

        if (uri.Host.Contains("pixeldrain", StringComparison.OrdinalIgnoreCase))
        {
            var match = Regex.Match(uri.AbsolutePath, @"/(?:u|file)/([A-Za-z0-9]+)");
            return match.Success ? $"https://pixeldrain.com/api/file/{match.Groups[1].Value}?download" : null;
        }

        if (uri.Host.Equals("drive.google.com", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.Equals("docs.google.com", StringComparison.OrdinalIgnoreCase))
        {
            var id = Regex.Match(uri.AbsoluteUri, @"(?:/d/|[?&]id=)([A-Za-z0-9_-]{10,})");
            return id.Success ? $"https://drive.usercontent.google.com/download?id={id.Groups[1].Value}&export=download&confirm=t" : null;
        }

        if (uri.Host.Contains("mediafire", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var html = await Http.GetStringAsync(uri);
                var document = new HtmlParser().ParseDocument(html);
                var href = document.QuerySelector("#downloadButton[href]")?.GetAttribute("href")
                    ?? document.QuerySelector("a[aria-label*='Download'][href]")?.GetAttribute("href")
                    ?? document.QuerySelector("a.input[href]")?.GetAttribute("href");
                if (Uri.TryCreate(uri, href, out var direct) &&
                    direct.Scheme == Uri.UriSchemeHttps &&
                    (direct.Host.Contains("mediafire", StringComparison.OrdinalIgnoreCase) ||
                     direct.Host.Contains("mediafireusercontent", StringComparison.OrdinalIgnoreCase)))
                    return direct.AbsoluteUri;
            }
            catch { }
            return null;
        }

        // Generic provider support: follow redirects and accept only a real file response.
        // This lets newly published HTTPS file hosts work without hard-coding their domains.
        try
        {
            using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead);
            var mediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
            if (!response.IsSuccessStatusCode)
                return null;

            if (!mediaType.Contains("html", StringComparison.OrdinalIgnoreCase) &&
                !mediaType.Contains("json", StringComparison.OrdinalIgnoreCase))
                return response.RequestMessage?.RequestUri?.AbsoluteUri ?? uri.AbsoluteUri;

            // Common pattern for browser-based file hosts: the landing page exposes a
            // final HTTPS download anchor after redirects/cookies have been established.
            var html = await response.Content.ReadAsStringAsync();
            var document = new HtmlParser().ParseDocument(html);
            var candidates = document.QuerySelectorAll(
                    "a[download][href], a#downloadButton[href], a.btn-download[href], " +
                    "a[aria-label*='download' i][href], a[href*='download' i]")
                .Select(anchor => anchor.GetAttribute("href"))
                .Where(href => !string.IsNullOrWhiteSpace(href))
                .Select(href => Uri.TryCreate(response.RequestMessage?.RequestUri ?? uri, href, out var candidate)
                    ? candidate : null)
                .Where(candidate => candidate is not null &&
                    candidate.Scheme == Uri.UriSchemeHttps &&
                    !candidate.Host.Equals("adderly.top", StringComparison.OrdinalIgnoreCase))
                .DistinctBy(candidate => candidate!.AbsoluteUri)
                .ToList();

            foreach (var candidate in candidates)
            {
                using var probe = await Http.GetAsync(candidate!, HttpCompletionOption.ResponseHeadersRead);
                var candidateType = probe.Content.Headers.ContentType?.MediaType ?? string.Empty;
                if (probe.IsSuccessStatusCode &&
                    !candidateType.Contains("html", StringComparison.OrdinalIgnoreCase) &&
                    !candidateType.Contains("json", StringComparison.OrdinalIgnoreCase))
                    return probe.RequestMessage?.RequestUri?.AbsoluteUri ?? candidate!.AbsoluteUri;
            }
        }
        catch { }

        return null;
    }

    private static string GuessFileName(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var name = Path.GetFileName(uri.AbsolutePath);
            if (!string.IsNullOrWhiteSpace(name) && name.Contains('.')) return Uri.UnescapeDataString(name);
        }
        return "MakuOS-download.iso";
    }

    private void BuildDownloadButtons(
        Panel container,
        IReadOnlyList<WindowsBuildDownload> sources,
        string buildTitle)
    {
        // Preserve the exact order and wording of headings from Adderly's page.
        // This automatically supports new language/Defender variants without app updates.
        var groups = sources
            .GroupBy(source => string.IsNullOrWhiteSpace(source.SectionTitle)
                ? $"Скачать {buildTitle}"
                : source.SectionTitle.Trim(),
                StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var group in groups)
        {
            container.Children.Add(new TextBlock
            {
                Text = group.Key,
                FontSize = 21,
                FontWeight = FontWeights.Bold,
                Foreground = Brush("#F8F3FC"),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 13, 0, 11)
            });

            var row = new WrapPanel
            {
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 10)
            };

            // Keep every distinct URL published in this section. Do not collapse by
            // provider: an author may publish multiple mirrors from the same host.
            var ordered = group
                .OrderBy(source => GetProviderOrder(source.Url))
                .ThenBy(source => GetProviderName(source.Url), StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var source in ordered)
            {
                var provider = GetProviderName(source.Url);
                var button = CreateProviderDownloadButton(provider);
                button.Margin = new Thickness(7, 0, 7, 7);
                button.Click += async (_, _) => await DownloadInsideAppAsync(source);
                row.Children.Add(button);
            }

            container.Children.Add(row);
        }
    }

    private static int GetProviderOrder(string url)
    {
        var provider = GetProviderName(url);
        return provider switch
        {
            "MediaFire" => 0,
            "PixelDrain" => 1,
            "MEGA" => 2,
            "Google Drive" => 3,
            _ => 4
        };
    }

    private static string GetProviderName(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return "Файл";
        var host = uri.Host.ToLowerInvariant();
        if (host.Contains("mediafire")) return "MediaFire";
        if (host.Contains("pixeldrain")) return "PixelDrain";
        if (host.Contains("mega.nz") || host.Contains("mega.co.nz")) return "MEGA";
        if (host is "drive.google.com" or "docs.google.com" ||
            host.EndsWith(".googleusercontent.com", StringComparison.OrdinalIgnoreCase))
            return "Google Drive";
        return host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;
    }

    private static UIElement CreateProviderIcon(string provider)
    {
        if (provider.Equals("MediaFire", StringComparison.OrdinalIgnoreCase))
        {
            var icon = new Grid { Width = 24, Height = 24 };
            icon.Children.Add(new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M 4,17 C 1,17 1,12 5,11 C 6,5 14,4 17,9 C 21,9 22,15 18,17 Z"),
                Fill = Brush("#27B9E8"),
                Stretch = Stretch.Fill,
                Margin = new Thickness(1, 2, 1, 2)
            });
            icon.Children.Add(new TextBlock
            {
                Text = "↗",
                Foreground = Brush("#10202B"),
                FontSize = 10,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = System.Windows.VerticalAlignment.Center,
                Margin = new Thickness(2, 3, 0, 0)
            });
            return icon;
        }

        if (provider.Equals("PixelDrain", StringComparison.OrdinalIgnoreCase))
        {
            var icon = new Grid { Width = 23, Height = 23 };
            icon.Children.Add(new System.Windows.Shapes.Ellipse
            {
                Margin = new Thickness(2),
                Stroke = Brush("#EAE8F0"),
                StrokeThickness = 1.7
            });
            icon.Children.Add(new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M 11.5,4 L 11.5,19 M 4,11.5 L 19,11.5 M 6.2,6.2 L 16.8,16.8 M 16.8,6.2 L 6.2,16.8"),
                Stroke = Brush("#EAE8F0"),
                StrokeThickness = 1.35,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            });
            return icon;
        }

        if (provider.Equals("MEGA", StringComparison.OrdinalIgnoreCase))
        {
            return new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(11),
                Background = Brush("#E53935"),
                Child = new TextBlock
                {
                    Text = "M",
                    Foreground = Brushes.White,
                    FontSize = 14,
                    FontWeight = FontWeights.Bold,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    VerticalAlignment = System.Windows.VerticalAlignment.Center,
                    TextAlignment = TextAlignment.Center
                }
            };
        }

        if (provider.Equals("Google Drive", StringComparison.OrdinalIgnoreCase))
        {
            var icon = new Grid { Width = 23, Height = 23 };
            icon.Children.Add(new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M 8,2 L 13,2 L 22,18 L 17,18 Z"),
                Fill = Brush("#34A853")
            });
            icon.Children.Add(new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M 8,2 L 13,2 L 5,18 L 0,18 Z"),
                Fill = Brush("#4285F4")
            });
            icon.Children.Add(new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M 5,14 L 19,14 L 22,19 L 2,19 Z"),
                Fill = Brush("#FBBC04")
            });
            return icon;
        }

        return new TextBlock
        {
            Text = "↗",
            Foreground = Brush("#D8B4FE"),
            FontSize = 18,
            VerticalAlignment = System.Windows.VerticalAlignment.Center,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center
        };
    }

    private static Button CreateProviderDownloadButton(string provider)
    {
        var isPrimary = provider.Equals("MediaFire", StringComparison.OrdinalIgnoreCase);
        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = System.Windows.VerticalAlignment.Center
        };
        content.Children.Add(CreateProviderIcon(provider));
        content.Children.Add(new Border { Width = 10 });
        content.Children.Add(new TextBlock
        {
            Text = $"Скачать с {provider}",
            Foreground = Brush("#F8F3FC"),
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = System.Windows.VerticalAlignment.Center
        });

        var button = new Button
        {
            Content = content,
            Width = 236,
            Height = 52,
            Padding = new Thickness(14, 0, 14, 0),
            Background = isPrimary
                ? new LinearGradientBrush(
                    (Color)ColorConverter.ConvertFromString("#7432E8"),
                    (Color)ColorConverter.ConvertFromString("#A84AF0"),
                    new System.Windows.Point(0, 0),
                    new System.Windows.Point(1, 1))
                : Brush("#100A18"),
            Foreground = Brushes.White,
            BorderBrush = isPrimary ? Brush("#A75CF3") : Brush("#21152F"),
            BorderThickness = new Thickness(1),
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Cursor = System.Windows.Input.Cursors.Hand,
            Focusable = false,
            HorizontalContentAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalContentAlignment = System.Windows.VerticalAlignment.Center,
            SnapsToDevicePixels = true,
            Effect = isPrimary
                ? new System.Windows.Media.Effects.DropShadowEffect
                {
                    Color = (Color)ColorConverter.ConvertFromString("#9B4DFF"),
                    BlurRadius = 20,
                    ShadowDepth = 0,
                    Opacity = 0.48
                }
                : null
        };

        var surface = new FrameworkElementFactory(typeof(Border));
        surface.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        surface.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        surface.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
        surface.SetValue(Border.CornerRadiusProperty, new CornerRadius(11));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(ContentPresenter.HorizontalAlignmentProperty, System.Windows.HorizontalAlignment.Center);
        presenter.SetValue(ContentPresenter.VerticalAlignmentProperty, System.Windows.VerticalAlignment.Center);
        surface.AppendChild(presenter);

        var template = new ControlTemplate(typeof(Button)) { VisualTree = surface };
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Control.BackgroundProperty, Brush(isPrimary ? "#A34BF0" : "#1C1228")));
        hover.Setters.Add(new Setter(Control.BorderBrushProperty, Brush("#8D55C5")));
        template.Triggers.Add(hover);
        var pressed = new Trigger { Property = Button.IsPressedProperty, Value = true };
        pressed.Setters.Add(new Setter(Control.OpacityProperty, 0.78));
        template.Triggers.Add(pressed);
        button.Template = template;
        return button;
    }

    private static Button MakeButton(string label, bool secondary = true)
    {
        var background = secondary ? "#171020" : "#7136D9";
        var button = new Button
        {
            Content = label,
            Height = 40,
            Padding = new Thickness(17, 0, 17, 0),
            Background = Brush(background),
            Foreground = Brush("#F5EFFA"),
            BorderBrush = Brush(secondary ? "#49305F" : "#8754D6"),
            BorderThickness = new Thickness(1),
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Cursor = System.Windows.Input.Cursors.Hand,
            Focusable = false,
            HorizontalContentAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalContentAlignment = System.Windows.VerticalAlignment.Center,
            SnapsToDevicePixels = true
        };

        var borderFactory = new FrameworkElementFactory(typeof(Border));
        borderFactory.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        borderFactory.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        borderFactory.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
        borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(9));
        var contentFactory = new FrameworkElementFactory(typeof(ContentPresenter));
        contentFactory.SetValue(ContentPresenter.ContentProperty, new TemplateBindingExtension(ContentControl.ContentProperty));
        contentFactory.SetValue(ContentPresenter.ContentTemplateProperty, new TemplateBindingExtension(ContentControl.ContentTemplateProperty));
        contentFactory.SetValue(FrameworkElement.HorizontalAlignmentProperty, System.Windows.HorizontalAlignment.Center);
        contentFactory.SetValue(FrameworkElement.VerticalAlignmentProperty, System.Windows.VerticalAlignment.Center);
        borderFactory.AppendChild(contentFactory);

        var template = new ControlTemplate(typeof(Button)) { VisualTree = borderFactory };
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Control.BackgroundProperty, Brush(secondary ? "#302044" : "#8750E8")));
        hover.Setters.Add(new Setter(Control.BorderBrushProperty, Brush("#A879F2")));
        template.Triggers.Add(hover);
        var pressed = new Trigger { Property = Button.IsPressedProperty, Value = true };
        pressed.Setters.Add(new Setter(Control.BackgroundProperty, Brush("#4A2674")));
        template.Triggers.Add(pressed);
        button.Template = template;
        return button;
    }

    private static TextBlock MakeHeading(string text) => new()
    {
        Text = text, FontSize = 17, FontWeight = FontWeights.SemiBold,
        Foreground = Brush("#E9D5FF"), Margin = new Thickness(0, 17, 0, 8)
    };

    private static TextBlock MakeParagraph(string text) => new()
    {
        Text = text, FontSize = 12, Foreground = Brush("#C5B6D1"),
        TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 11)
    };

    private static TextBlock MakeBullet(string text) => new()
    {
        Text = "•  " + text, FontSize = 12, Foreground = Brush("#C5B6D1"),
        TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 0, 0, 7)
    };

    private static SolidColorBrush Brush(string color) => new((Color)ColorConverter.ConvertFromString(color));
    private static string Clean(string value) => Regex.Replace(value ?? "", @"\s+", " ").Trim();
    private static string FormatBytes(long bytes) => bytes >= 1024L * 1024 * 1024
        ? $"{bytes / 1024d / 1024 / 1024:0.00} ГБ" : $"{bytes / 1024d / 1024:0.0} МБ";
}
