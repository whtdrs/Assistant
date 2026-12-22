using Assistant.Services;
using System.Globalization;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Xunit;
using Flags.Icons;

namespace Assistant.Tests;

public sealed class VpnServerCountryTests
{
    [Theory]
    [InlineData("key-3927129DE Основа", "🇩🇪")]
    [InlineData("Amsterdam NL · Primary", "🇳🇱")]
    [InlineData("US New York #1", "🇺🇸")]
    [InlineData("Germany premium", "🇩🇪")]
    public void CountryCodeInServerNameProducesRegionalFlag(string name, string expected)
    {
        Assert.Equal(expected, VpnServerCountry.GetFlag(name));
    }

    [Theory]
    [InlineData("key-3927129DE Основа", "key-3927129 Основа")]
    [InlineData("Amsterdam NL · Primary", "Amsterdam · Primary")]
    [InlineData("US New York #1", "New York #1")]
    [InlineData("server-one", "server-one")]
    public void CountryCodeIsRemovedFromDisplayName(string name, string expected)
    {
        Assert.Equal(expected, VpnServerCountry.GetDisplayName(name));
    }

    [Theory]
    [InlineData("key-3927129JP Основа", "🇯🇵")]
    [InlineData("server-AE", "🇦🇪")]
    [InlineData("server-ZW", "🇿🇼")]
    public void SupportsCountryFlagsBeyondThePreviouslyLimitedList(string name, string expected)
    {
        Assert.Equal(expected, VpnServerCountry.GetFlag(name));
    }

    [Theory]
    [InlineData("")]
    [InlineData("key-3927129XX Основа")]
    [InlineData("server-one")]
    public void MissingOrUnknownCountryDoesNotInventFlag(string name)
    {
        Assert.Equal(string.Empty, VpnServerCountry.GetFlag(name));
    }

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

    [Fact]
    public void WpfServerItemBindingsResolveCountryFlagAndCleanDisplayName()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var server = new VpnServer(
                    "key-3927129DE Основа",
                    "vless://example.com:443",
                    "VLESS",
                    Guid.NewGuid().ToString("D"));

                var flagText = new TextBlock
                {
                    FontFamily = new System.Windows.Media.FontFamily("Segoe UI Emoji"),
                    FontSize = 18,
                    DataContext = server
                };
                flagText.SetBinding(TextBlock.TextProperty, new Binding(nameof(VpnServer.CountryFlag)));

                var nameText = new TextBlock { DataContext = server };
                nameText.SetBinding(TextBlock.TextProperty, new Binding(nameof(VpnServer.Name))
                {
                    Converter = new VpnServerDisplayNameConverter()
                });

                Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.DataBind, new Action(() => { }));

                Assert.Equal("🇩🇪", flagText.Text);
                Assert.Equal("key-3927129 Основа", nameText.Text);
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
            throw new Xunit.Sdk.XunitException($"WPF VPN item binding failed: {failure}");
    }

    [Theory]
    [InlineData("DE")]
    [InlineData("NL")]
    [InlineData("US")]
    [InlineData("JP")]
    public void CountryCodeConverterReturnsARealRectangularFlagAsset(string countryCode)
    {
        var converter = new VpnCountryCodeToLipisFlagConverter();

        var actual = converter.Convert(countryCode, typeof(LipisFlag), null!, CultureInfo.InvariantCulture);

        Assert.IsType<LipisFlag>(actual);
        Assert.Equal(countryCode, actual.ToString());
    }

    [Theory]
    [InlineData("DE")]
    [InlineData("NL")]
    [InlineData("US")]
    [InlineData("JP")]
    public void LipisFlagIconRendersVisiblePixels(string countryCode)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var converter = new VpnCountryCodeToLipisFlagConverter();
                var flagValue = converter.Convert(
                    countryCode,
                    typeof(LipisFlag),
                    null!,
                    CultureInfo.InvariantCulture);

                Assert.IsType<LipisFlag>(flagValue);

                var icon = new Flags.Icons.WPF.FlagIcon
                {
                    Lipis = (LipisFlag)flagValue,
                    Width = 34,
                    Height = 26,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Stretch
                };

                var host = new Grid
                {
                    Width = 34,
                    Height = 26,
                    Background = Brushes.Transparent
                };
                host.Children.Add(icon);

                host.Measure(new Size(34, 26));
                host.Arrange(new Rect(0, 0, 34, 26));
                host.UpdateLayout();
                Dispatcher.CurrentDispatcher.Invoke(
                    DispatcherPriority.Render,
                    new Action(() => { }));

                var bitmap = new RenderTargetBitmap(
                    34,
                    26,
                    96,
                    96,
                    PixelFormats.Pbgra32);
                bitmap.Render(host);

                var pixels = new byte[34 * 26 * 4];
                bitmap.CopyPixels(pixels, 34 * 4, 0);

                var visiblePixels = 0;
                for (var index = 3; index < pixels.Length; index += 4)
                {
                    if (pixels[index] > 0)
                        visiblePixels++;
                }

                Assert.True(
                    visiblePixels > 0,
                    $"The {countryCode} Lipis FlagIcon rendered no visible pixels.");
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
            throw new Xunit.Sdk.XunitException(
                $"WPF {countryCode} flag rendering failed: {failure}");
    }

    [Theory]
    [InlineData("key-3927129DE Основа", "DE")]
    [InlineData("Amsterdam NL · Primary", "NL")]
    [InlineData("US New York #1", "US")]
    [InlineData("key-3927129JP Основа", "JP")]
    public void ServerCountryCodeBindingRendersLipisFlag(string serverName, string expectedCountryCode)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var server = new VpnServer(
                    serverName,
                    "vless://example.com:443",
                    "VLESS",
                    Guid.NewGuid().ToString("D"));

                Assert.Equal(expectedCountryCode, server.CountryCode);

                var icon = new Flags.Icons.WPF.FlagIcon
                {
                    Width = 34,
                    Height = 26,
                    DataContext = server,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Stretch
                };
                icon.SetBinding(
                    Flags.Icons.WPF.FlagIcon.LipisProperty,
                    new Binding(nameof(VpnServer.CountryCode))
                    {
                        Converter = new VpnCountryCodeToLipisFlagConverter()
                    });

                var host = new Grid
                {
                    Width = 34,
                    Height = 26,
                    Background = Brushes.Transparent
                };
                host.Children.Add(icon);

                Dispatcher.CurrentDispatcher.Invoke(
                    DispatcherPriority.DataBind,
                    new Action(() => { }));
                host.Measure(new Size(34, 26));
                host.Arrange(new Rect(0, 0, 34, 26));
                host.UpdateLayout();
                Dispatcher.CurrentDispatcher.Invoke(
                    DispatcherPriority.Render,
                    new Action(() => { }));

                Assert.Equal(
                    Enum.Parse<LipisFlag>(expectedCountryCode),
                    icon.Lipis);

                var bitmap = new RenderTargetBitmap(
                    34,
                    26,
                    96,
                    96,
                    PixelFormats.Pbgra32);
                bitmap.Render(host);

                var pixels = new byte[34 * 26 * 4];
                bitmap.CopyPixels(pixels, 34 * 4, 0);
                var visiblePixels = 0;
                for (var index = 3; index < pixels.Length; index += 4)
                {
                    if (pixels[index] > 0)
                        visiblePixels++;
                }

                Assert.True(
                    visiblePixels > 0,
                    $"The bound {expectedCountryCode} flag rendered no visible pixels.");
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
            throw new Xunit.Sdk.XunitException(
                $"VPN server-to-FlagIcon binding failed: {failure}");
    }

    [Theory]
    [InlineData("")]
    [InlineData("XX")]
    [InlineData("D")]
    public void CountryCodeConverterRejectsUnknownOrMalformedCodes(string countryCode)
    {
        var converter = new VpnCountryCodeToLipisFlagConverter();

        var actual = converter.Convert(countryCode, typeof(LipisFlag), null!, CultureInfo.InvariantCulture);

        Assert.Same(DependencyProperty.UnsetValue, actual);
    }

    [Fact]
    public void ServerFlagIsPresentationOnlyAndDoesNotAlterPersistedRecordShape()
    {
        var server = new VpnServer(
            "key-3927129DE Основа",
            "vless://example.com:443",
            "VLESS",
            Guid.NewGuid().ToString("D"));

        Assert.Equal("DE", server.CountryCode);
        Assert.Equal("🇩🇪", server.CountryFlag);
        Assert.Equal("key-3927129DE Основа", server.Name);
        Assert.Equal("key-3927129 Основа", server.DisplayName);
    }
}
