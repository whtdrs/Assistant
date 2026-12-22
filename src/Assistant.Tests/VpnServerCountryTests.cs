using Assistant.Services;
using System.Globalization;
using Xunit;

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
