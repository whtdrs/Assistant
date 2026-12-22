using Assistant.Services;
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
    [InlineData("")]
    [InlineData("key-3927129XX Основа")]
    [InlineData("server-one")]
    public void MissingOrUnknownCountryDoesNotInventFlag(string name)
    {
        Assert.Equal(string.Empty, VpnServerCountry.GetFlag(name));
    }

    [Fact]
    public void ServerFlagIsPresentationOnlyAndDoesNotAlterPersistedRecordShape()
    {
        var server = new VpnServer(
            "key-3927129DE Основа",
            "vless://example.com:443",
            "VLESS",
            Guid.NewGuid().ToString("D"));

        Assert.Equal("🇩🇪", server.CountryFlag);
        Assert.Equal("key-3927129DE Основа", server.Name);
    }
}
