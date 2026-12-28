using Assistant.Services;
using Microsoft.Win32;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Assistant;

public sealed class PublishedAppTabPanel : UserControl
{
    private readonly Func<AuthSession> _sessionProvider;
    private readonly AppTabRecord _tab;
    private readonly TextBlock _status = new()
    {
        Foreground = new SolidColorBrush(Color.FromRgb(157, 145, 168)),
        FontSize = 11,
        Margin = new Thickness(2, 14, 2, 0),
        TextWrapping = TextWrapping.Wrap
    };
    private readonly Button _downloadButton = new()
    {
        Content = "Скачать ZIP",
        Padding = new Thickness(18, 10, 18, 10),
        Background = new SolidColorBrush(Color.FromRgb(56, 35, 74)),
        Foreground = new SolidColorBrush(Color.FromRgb(245, 239, 250)),
        BorderBrush = new SolidColorBrush(Color.FromRgb(155, 101, 198)),
        BorderThickness = new Thickness(1),
        FontWeight = FontWeights.SemiBold,
        Cursor = System.Windows.Input.Cursors.Hand,
        MinWidth = 142
    };

    public PublishedAppTabPanel(Func<AuthSession> sessionProvider, AppTabRecord tab)
    {
        _sessionProvider = sessionProvider;
        _tab = tab;

        var content = new StackPanel();
        var header = new StackPanel { Orientation = Orientation.Horizontal };
        var iconFrame = new Border
        {
            Width = 54, Height = 54, CornerRadius = new CornerRadius(14),
            Background = new SolidColorBrush(Color.FromRgb(38, 25, 54)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(65, 45, 82)),
            BorderThickness = new Thickness(1),
            Child = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(tab.IconGlyph) ? "▣" : tab.IconGlyph,
                Foreground = new SolidColorBrush(Color.FromRgb(216, 180, 254)),
                FontSize = 22,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        if (!string.IsNullOrWhiteSpace(tab.IconPath))
        {
            _ = LoadIconAsync(tab.IconPath, iconFrame);
        }
        header.Children.Add(iconFrame);
        var heading = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(15, 0, 0, 0) };
        heading.Children.Add(new TextBlock
        {
            Text = tab.Title, Foreground = new SolidColorBrush(Color.FromRgb(248, 244, 250)),
            FontSize = 22, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap
        });
        heading.Children.Add(new TextBlock
        {
            Text = tab.ArchiveSummary, Foreground = new SolidColorBrush(Color.FromRgb(157, 145, 168)),
            FontSize = 11, Margin = new Thickness(0, 5, 0, 0)
        });
        header.Children.Add(heading);
        content.Children.Add(header);

        content.Children.Add(new TextBlock
        {
            Text = tab.Description,
            Foreground = new SolidColorBrush(Color.FromRgb(190, 178, 201)),
            FontSize = 13, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 22, 0, 22), MaxWidth = 820
        });

        var actions = new WrapPanel();
        _downloadButton.IsEnabled = tab.HasArchive;
        _downloadButton.Click += Download_Click;
        actions.Children.Add(_downloadButton);
        if (!string.IsNullOrWhiteSpace(tab.GithubUrl) &&
            Uri.TryCreate(tab.GithubUrl, UriKind.Absolute, out var githubUri) &&
            githubUri.Scheme == Uri.UriSchemeHttps &&
            string.Equals(githubUri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
        {
            var githubButton = new Button
            {
                Content = "Открыть на GitHub",
                Padding = new Thickness(18, 10, 18, 10),
                Margin = new Thickness(10, 0, 0, 0),
                Background = new SolidColorBrush(Color.FromRgb(18, 14, 24)),
                Foreground = new SolidColorBrush(Color.FromRgb(226, 211, 240)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(68, 51, 84)),
                BorderThickness = new Thickness(1),
                FontWeight = FontWeights.SemiBold,
                Cursor = System.Windows.Input.Cursors.Hand
            };
            githubButton.Click += (_, _) =>
            {
                try { Process.Start(new ProcessStartInfo(githubUri.AbsoluteUri) { UseShellExecute = true }); }
                catch { _status.Text = "Не удалось открыть ссылку GitHub."; }
            };
            actions.Children.Add(githubButton);
        }
        content.Children.Add(actions);
        content.Children.Add(_status);

        Content = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(16, 13, 22)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(48, 36, 61)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(18),
            Padding = new Thickness(26),
            MaxWidth = 900,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Child = content
        };
    }

    private async Task LoadIconAsync(string path, Border frame)
    {
        try
        {
            var local = await new TabManagementService().DownloadIconToTempAsync(_sessionProvider(), path);
            var image = new Image { Source = new BitmapImage(new Uri(local)), Stretch = Stretch.Uniform, Margin = new Thickness(6) };
            await Dispatcher.InvokeAsync(() => frame.Child = image);
        }
        catch { }
    }

    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        if (!_tab.HasArchive) return;
        var dialog = new SaveFileDialog
        {
            Title = "Сохранить ZIP-архив",
            FileName = string.IsNullOrWhiteSpace(_tab.ArchiveFileName) ? _tab.Slug + ".zip" : _tab.ArchiveFileName,
            Filter = "ZIP-архивы (*.zip)|*.zip",
            AddExtension = true,
            DefaultExt = ".zip"
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        _downloadButton.IsEnabled = false;
        _status.Text = "Скачиваем архив…";
        try
        {
            await new TabManagementService().DownloadArchiveAsync(_sessionProvider(), _tab.ArchivePath!, dialog.FileName);
            _status.Text = "Архив сохранён.";
        }
        catch (Exception ex) { _status.Text = ex.Message; }
        finally { _downloadButton.IsEnabled = true; }
    }
}
