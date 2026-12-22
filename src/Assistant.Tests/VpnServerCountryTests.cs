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
    public void CountryCodeInServerNameProducesRegionalFlag(string name, string expected) =>
        Assert.Equal(expected, VpnServerCountry.GetFlag(name));

    [Theory]
    [InlineData("key-3927129 Основа", "key-3927129 Основа")]
    [InlineData("Amsterdam · Primary", "Amsterdam · Primary")]
    [InlineData("New York #1", "New York #1")]
    [InlineData("server-one", "server-one")]
    public void DisplayNameWithoutCountryCodeRemainsUnchanged(string name, string expected) =>
        Assert.Equal(expected, VpnServerCountry.GetDisplayName(name));

    [Theory]
    [InlineData("key-3927129JP Основа", "🇯🇵")]
    [InlineData("server-AE", "🇦🇪")]
    [InlineData("server-ZW", "🇿🇼")]
    public void SupportsCountryCodesBeyondThePreviouslyLimitedList(string name, string expected) =>
        Assert.Equal(expected, VpnServerCountry.GetFlag(name));

    [Theory]
    [InlineData("")]
    [InlineData("key-3927129XX Основа")]
    [InlineData("server-one")]
    public void MissingOrUnknownCountryDoesNotInventFlag(string name) =>
        Assert.Equal(string.Empty, VpnServerCountry.GetFlag(name));
}
