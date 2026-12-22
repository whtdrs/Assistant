using Assistant.Services;
using System.Globalization;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Xunit;

namespace Assistant.Tests;

public sealed class VpnServerCountryTests
{
    [Theory]
    [InlineData("key-3927129DE Основа", "🇩🇪")]
    [InlineData("Amsterdam NL · Primary", "🇳🇱")]
    [InlineData("US New York #1", "🇺🇸")]
    [InlineData("Germany premium", "🇩🇪")]
    public void CountryCodeInServerNameProducesRegionalFlag(string name, string expected) =>
        Assert.Equal(expected, VpnServerCountry.GetFlag(name));

    [Theory]
    [InlineData("key-3927129DE Основа", "key-3927129 Основа")]
    [InlineData("Amsterdam NL · Primary", "Amsterdam · Primary")]
    [InlineData("US New York #1", "New York #1")]
    [InlineData("server-one", "server-one")]
    public void CountryCodeIsRemovedFromDisplayName(string name, string expected) =>
        Assert.Equal(expected, VpnServerCountry.GetDisplayName(name));

    [Theory]
    [InlineData("key-3927129JP Основа", "🇯🇵")]
    [InlineData("server-AE", "🇦🇪")]
    [InlineData("server-ZW", "🇿🇼")]
    public void SupportsCountryFlagsBeyondThePreviouslyLimitedList(string name, string expected) =>
        Assert.Equal(expected, VpnServerCountry.GetFlag(name));

    [Theory]
    [InlineData("")]
    [InlineData("key-3927129XX Основа")]
    [InlineData("server-one")]
    public void MissingOrUnknownCountryDoesNotInventFlag(string name) =>
        Assert.Equal(string.Empty, VpnServerCountry.GetFlag(name));

    [Theory]
    [InlineData("key-3927129DE Основа", "key-3927129 Основа")]
    [InlineData("Amsterdam NL · Primary", "Amsterdam · Primary")]
    [InlineData("server-one", "server-one")]
    public void WpfDisplayNameConverterFormatsTheBoundServerName(string name, string expected)
    {
        var converter = new VpnServerDisplayNameConverter();
        var actual = converter.Convert(name, typeof(string), null!, CultureInfo.InvariantCulture);
        Assert.Equal(expected, actual);
    }

    [Theory]
    [InlineData("DE")]
    [InlineData("NL")]
    [InlineData("US")]
    [InlineData("JP")]
    public void CountryCodeConverterCreatesAnActualDrawingImage(string countryCode)
    {
        RunOnSta(() =>
        {
            var converter = new VpnCountryCodeToLipisImageSourceConverter();
            var source = converter.Convert(
                countryCode,
                typeof(ImageSource),
                null!,
                CultureInfo.InvariantCulture);

            var image = Assert.IsType<DrawingImage>(source);
            Assert.False(image.Drawing.Bounds.IsEmpty);
            Assert.True(CountVisiblePixels(image) > 0,
                $"The embedded {countryCode} SVG produced no visible pixels.");
            Assert.True(image.IsFrozen, "Cached flag DrawingImages must be frozen for safe reuse.");
        });
    }

    [Theory]
    [InlineData("")]
    [InlineData("XX")]
    [InlineData("D")]
    [InlineData("DEU")]
    public void CountryCodeImageConverterRejectsUnknownOrMalformedCodes(string countryCode)
    {
        var converter = new VpnCountryCodeToLipisImageSourceConverter();
        var actual = converter.Convert(
            countryCode,
            typeof(ImageSource),
            null!,
            CultureInfo.InvariantCulture);

        Assert.Same(DependencyProperty.UnsetValue, actual);
    }

    [Theory]
    [InlineData("key-3927129DE Основа", "DE", "key-3927129 Основа")]
    [InlineData("Amsterdam NL · Primary", "NL", "Amsterdam · Primary")]
    [InlineData("US New York #1", "US", "New York #1")]
    [InlineData("key-3927129JP Основа", "JP", "key-3927129 Основа")]
    public void SharedVpnServerDataTemplateBindsAndRendersCountryFlag(
        string serverName,
        string expectedCountryCode,
        string expectedDisplayName)
    {
        RunOnSta(() =>
        {
            var resources = (ResourceDictionary)Application.LoadComponent(
                new Uri("/Assistant;component/VpnServerItemTemplate.xaml", UriKind.Relative));
            var template = Assert.IsType<DataTemplate>(resources["VpnServerItemTemplate"]);
            var server = CreateServer(serverName);
            var host = new ContentControl
            {
                Width = 280,
                Height = 58,
                Content = server,
                ContentTemplate = template
            };

            host.Measure(new Size(280, 58));
            host.Arrange(new Rect(0, 0, 280, 58));
            host.UpdateLayout();
            Dispatcher.CurrentDispatcher.Invoke(
                DispatcherPriority.DataBind,
                new Action(() => { }));
            host.UpdateLayout();

            var flag = FindVisualChild<Image>(host);
            Assert.NotNull(flag);
            Assert.Equal(expectedCountryCode, flag!.ToolTip);
            var image = Assert.IsType<DrawingImage>(flag.Source);
            Assert.True(CountVisiblePixels(image) > 0,
                $"The server template's {expectedCountryCode} image is blank.");

            var name = FindVisualChild<TextBlock>(host);
            Assert.NotNull(name);
            Assert.Equal(expectedDisplayName, name!.Text);
        });
    }

    [Fact]
    public void ActualVpnPanelServerListUsesRenderedRectangularFlagImage()
    {
        RunOnSta(() =>
        {
            VpnPanel? panel = null;
            try
            {
                panel = new VpnPanel();
                var servers = Assert.IsType<ListBox>(panel.FindName("ServersList"));
                servers.ItemsSource = new[] { CreateServer("key-3927129DE Основа") };

                panel.Measure(new Size(900, 700));
                panel.Arrange(new Rect(0, 0, 900, 700));
                panel.UpdateLayout();
                Dispatcher.CurrentDispatcher.Invoke(
                    DispatcherPriority.DataBind,
                    new Action(() => { }));
                servers.UpdateLayout();

                var container = Assert.IsType<ListBoxItem>(
                    servers.ItemContainerGenerator.ContainerFromIndex(0));
                var flag = FindVisualChild<Image>(container);
                Assert.NotNull(flag);
                Assert.Equal("DE", flag!.ToolTip);

                var image = Assert.IsType<DrawingImage>(flag.Source);
                Assert.True(CountVisiblePixels(image) > 0,
                    "The actual VPN server ListBox contains a blank flag image.");

                var name = FindVisualChild<TextBlock>(container);
                Assert.NotNull(name);
                Assert.Equal("key-3927129 Основа", name!.Text);
            }
            finally
            {
                panel?.ShutdownAsync().GetAwaiter().GetResult();
            }
        });
    }

    [Theory]
    [InlineData("key-3927129DE Основа", "DE")]
    [InlineData("Amsterdam NL · Primary", "NL")]
    [InlineData("US New York #1", "US")]
    [InlineData("key-3927129JP Основа", "JP")]
    public void ServerCountryCodeIsAvailableForTheImageBinding(string serverName, string expectedCountryCode)
    {
        var server = CreateServer(serverName);
        Assert.Equal(expectedCountryCode, server.CountryCode);
    }

    [Fact]
    public void ServerFlagIsPresentationOnlyAndDoesNotAlterPersistedRecordShape()
    {
        var server = CreateServer("key-3927129DE Основа");

        Assert.Equal("DE", server.CountryCode);
        Assert.Equal("🇩🇪", server.CountryFlag);
        Assert.Equal("key-3927129DE Основа", server.Name);
        Assert.Equal("key-3927129 Основа", server.DisplayName);
    }

    private static VpnServer CreateServer(string name) =>
        new(name, "vless://example.com:443", "VLESS", Guid.NewGuid().ToString("D"));

    private static int CountVisiblePixels(ImageSource source)
    {
        var image = new Image
        {
            Source = source,
            Width = 34,
            Height = 26,
            Stretch = Stretch.Uniform
        };

        image.Measure(new Size(34, 26));
        image.Arrange(new Rect(0, 0, 34, 26));
        image.UpdateLayout();

        var bitmap = new RenderTargetBitmap(34, 26, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(image);

        var pixels = new byte[34 * 26 * 4];
        bitmap.CopyPixels(pixels, 34 * 4, 0);

        var visiblePixels = 0;
        for (var index = 3; index < pixels.Length; index += 4)
        {
            if (pixels[index] > 0)
                visiblePixels++;
        }

        return visiblePixels;
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match)
                return match;

            var descendant = FindVisualChild<T>(child);
            if (descendant is not null)
                return descendant;
        }

        return null;
    }

    private static void RunOnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
            throw new Xunit.Sdk.XunitException($"WPF flag rendering failed: {failure}");
    }
}