using AngleSharp.Html.Parser;
using Microsoft.Win32;
using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Assistant;

public sealed class WindowsBuildDetailsWindow : Window
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(30) };
    private readonly WindowsBuildInfo _build;
    private readonly StackPanel _content = new();
    private readonly TextBlock _status = new();
    private readonly ProgressBar _progress = new() { Height = 5, Minimum = 0, Maximum = 100, Visibility = Visibility.Collapsed };

    public WindowsBuildDetailsWindow(WindowsBuildInfo build)
    {
        _build = build;
        Title = build.Title;
        Width = 980;
        Height = 760;
        MinWidth = 720;
        MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Brush("#08060B");
        Foreground = Brush("#F5EFFA");

        var root = new DockPanel { LastChildFill = true, Margin = new Thickness(24) };
        var footer = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(0, 14, 0, 0) };
        footer.Children.Add(_progress);
        _status.Foreground = Brush("#BDA9CD");
        _status.FontSize = 11;
        _status.Margin = new Thickness(0, 8, 0, 0);
        footer.Children.Add(_status);
        DockPanel.SetDock(footer, Dock.Bottom);
        root.Children.Add(footer);

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        scroll.Content = _content;
        root.Children.Add(scroll);
        Content = root;

        _content.Children.Add(new TextBlock
        {
            Text = build.Title, FontSize = 26, FontWeight = FontWeights.Bold,
            Foreground = Brush("#F5EFFA"), TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10)
        });
        var meta = new TextBlock
        {
            Text = $"{build.WindowsVersion}   ·   Сборка {build.BuildNumber}   ·   {build.Edition}",
            FontSize = 11, Foreground = Brush("#C4A5E8"), Margin = new Thickness(0, 0, 0, 18)
        };
        _content.Children.Add(meta);
        if (!string.IsNullOrWhiteSpace(build.Description))
            AddParagraph(build.Description);
        Loaded += async (_, _) => await LoadDetailsAsync();
    }

    private async Task LoadDetailsAsync()
    {
        if (!Uri.TryCreate(_build.DetailsUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            AddParagraph("Подробная страница для этой сборки пока не опубликована.");
            AddDownloads();
            return;
        }

        try
        {
            using var response = await Http.GetAsync(uri);
            response.EnsureSuccessStatusCode();
            var html = await response.Content.ReadAsStringAsync();
            var document = new HtmlParser().ParseDocument(html);

            var images = document.QuerySelectorAll("img")
                .Select(x => new
                {
                    Source = x.GetAttribute("data-src") ?? x.GetAttribute("data-lazy-src") ?? x.GetAttribute("src"),
                    Alt = x.GetAttribute("alt") ?? ""
                })
                .Where(x => !string.IsNullOrWhiteSpace(x.Source) && !x.Source.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                .Select(x => (x.Source!, x.Alt))
                .Distinct()
                .Take(12)
                .ToList();

            var paragraphs = document.QuerySelectorAll("main p, article p, .content p, p")
                .Select(x => Regex.Replace(x.TextContent ?? "", @"\s+", " ").Trim())
                .Where(x => x.Length > 35 && !x.Contains("©", StringComparison.OrdinalIgnoreCase))
                .Distinct()
                .Take(18)
                .ToList();

            var headings = document.QuerySelectorAll("main h2, main h3, article h2, article h3, h2, h3")
                .Select(x => Regex.Replace(x.TextContent ?? "", @"\s+", " ").Trim())
                .Where(x => x.Length > 2)
                .Distinct()
                .Take(14)
                .ToList();

            foreach (var heading in headings)
                AddHeading(heading);
            foreach (var paragraph in paragraphs)
                AddParagraph(paragraph);

            foreach (var image in images)
            {
                if (!Uri.TryCreate(uri, image.Item1, out var imageUri) || imageUri.Scheme != Uri.UriSchemeHttps)
                    continue;
                var imageControl = new Image
                {
                    Source = new BitmapImage(imageUri),
                    Stretch = Stretch.Uniform,
                    MaxHeight = 360,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Margin = new Thickness(0, 6, 0, 12)
                };
                _content.Children.Add(new Border
                {
                    Background = Brush("#100B17"), BorderBrush = Brush("#30243B"),
                    BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12),
                    Padding = new Thickness(8), Margin = new Thickness(0, 4, 0, 8),
                    Child = imageControl
                });
            }
        }
        catch (Exception ex)
        {
            _status.Text = $"Не удалось загрузить описание с сайта: {ex.Message}";
        }

        AddDownloads();
    }

    private void AddDownloads()
    {
        if (_build.Downloads.Count == 0)
        {
            AddParagraph("Ссылки загрузки для этой версии пока не опубликованы.");
            return;
        }

        AddHeading("Загрузка сборки");
        foreach (var download in _build.Downloads)
        {
            var button = new Button
            {
                Content = download.Label,
                Tag = download,
                Height = 38,
                Padding = new Thickness(16, 0, 16, 0),
                Margin = new Thickness(0, 0, 8, 8),
                Background = Brush("#7136D9"),
                Foreground = Brushes.White,
                BorderThickness = new Thickness(0),
                Cursor = System.Windows.Input.Cursors.Hand
            };
            button.Click += async (_, _) => await DownloadAsync(download);
            _content.Children.Add(button);
        }
    }

    private async Task DownloadAsync(WindowsBuildDownload download)
    {
        if (download.Url.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
        {
            _status.Text = "Magnet-ссылку нельзя скачать по HTTP. Для неё требуется торрент-клиент.";
            return;
        }

        var source = ResolveDirectDownload(download.Url);
        if (source is null)
        {
            _status.Text = "Этот хостинг не предоставляет прямую HTTP-ссылку для загрузки внутри приложения.";
            return;
        }

        var dialog = new SaveFileDialog
        {
            FileName = GuessFileName(source),
            Filter = "Файлы образов и архивов|*.iso;*.zip;*.7z;*.rar;*.torrent|Все файлы|*.*",
            AddExtension = false
        };
        if (dialog.ShowDialog(this) != true)
            return;

        _progress.Value = 0;
        _progress.Visibility = Visibility.Visible;
        _status.Text = "Подключение к источнику…";
        try
        {
            using var response = await Http.GetAsync(source, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength;
            await using var input = await response.Content.ReadAsStreamAsync();
            await using var output = new FileStream(dialog.FileName, FileMode.Create, FileAccess.Write, FileShare.None, 131072, true);
            var buffer = new byte[131072];
            long received = 0;
            int read;
            var lastUpdate = Environment.TickCount64;
            while ((read = await input.ReadAsync(buffer)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read));
                received += read;
                if (Environment.TickCount64 - lastUpdate > 150)
                {
                    _progress.Value = total is > 0 ? Math.Min(100, received * 100d / total.Value) : 0;
                    _status.Text = total is > 0
                        ? $"Загружено {FormatBytes(received)} из {FormatBytes(total.Value)}"
                        : $"Загружено {FormatBytes(received)}";
                    lastUpdate = Environment.TickCount64;
                }
            }
            _progress.Value = 100;
            _status.Text = $"Загрузка завершена: {dialog.FileName}";
        }
        catch (Exception ex)
        {
            _status.Text = $"Ошибка загрузки: {ex.Message}";
        }
    }

    private static string? ResolveDirectDownload(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return null;

        if (uri.Host.Contains("pixeldrain", StringComparison.OrdinalIgnoreCase))
        {
            var match = Regex.Match(uri.AbsolutePath, @"/(?:u|file)/([A-Za-z0-9]+)");
            if (match.Success)
                return $"https://pixeldrain.com/api/file/{match.Groups[1].Value}?download";
        }

        if (uri.Host.Contains("drive.google.com", StringComparison.OrdinalIgnoreCase))
        {
            var id = Regex.Match(uri.AbsoluteUri, @"(?:/d/|[?&]id=)([A-Za-z0-9_-]+)");
            if (id.Success)
                return $"https://drive.usercontent.google.com/download?id={id.Groups[1].Value}&export=download&confirm=t";
        }

        var extension = Path.GetExtension(uri.AbsolutePath);
        return new[] { ".iso", ".zip", ".7z", ".rar", ".torrent", ".exe" }
            .Contains(extension, StringComparer.OrdinalIgnoreCase) ? uri.AbsoluteUri : null;
    }

    private static string GuessFileName(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var name = Path.GetFileName(uri.AbsolutePath);
            if (!string.IsNullOrWhiteSpace(name) && name.Contains('.'))
                return Uri.UnescapeDataString(name);
        }
        return "MakuOS-download.iso";
    }

    private void AddHeading(string text) => _content.Children.Add(new TextBlock
    {
        Text = text, FontSize = 17, FontWeight = FontWeights.SemiBold,
        Foreground = Brush("#E9D5FF"), Margin = new Thickness(0, 18, 0, 7)
    });

    private void AddParagraph(string text) => _content.Children.Add(new TextBlock
    {
        Text = text, FontSize = 12, Foreground = Brush("#C5B6D1"),
        TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10)
    });

    private static SolidColorBrush Brush(string color) => new((Color)ColorConverter.ConvertFromString(color));
    private static string FormatBytes(long bytes) => bytes >= 1024L * 1024 * 1024
        ? $"{bytes / 1024d / 1024 / 1024:0.00} ГБ"
        : $"{bytes / 1024d / 1024:0.0} МБ";
}
