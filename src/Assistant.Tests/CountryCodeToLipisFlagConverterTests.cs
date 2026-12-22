using Assistant;
using Flags.Icons;
using System.Windows;
using Xunit;

namespace Assistant.Tests;

public sealed class CountryCodeToLipisFlagConverterTests
{
    private readonly CountryCodeToLipisFlagConverter _converter = new();

    [Theory]
    [InlineData("DE", LipisFlag.DE)]
    [InlineData("nl", LipisFlag.NL)]
    [InlineData("US", LipisFlag.US)]
    public void ConvertsIsoCountryCodeToTypedFlag(string code, LipisFlag expected)
    {
        var result = _converter.Convert(code, typeof(LipisFlag), null!, System.Globalization.CultureInfo.InvariantCulture);

        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("")]
    [InlineData("XX")]
    [InlineData(null)]
    public void UnknownCountryCodeDoesNotProduceFlag(string? code)
    {
        var result = _converter.Convert(code!, typeof(LipisFlag), null!, System.Globalization.CultureInfo.InvariantCulture);

        Assert.Same(DependencyProperty.UnsetValue, result);
    }
}
