using Assistant.Services;
using Xunit;

namespace Assistant.Tests;

public sealed class VpnSubscriptionLoaderInputSchemeTests
{
    [Theory]
    [InlineData("https")]
    [InlineData("happ")]
    [InlineData("v2raytun")]
    [InlineData("vless")]
    [InlineData("vmess")]
    [InlineData("trojan")]
    [InlineData("ss")]
    [InlineData("hysteria2")]
    [InlineData("hy2")]
    [InlineData("tuic")]
    public void AcceptsSupportedSubscriptionSchemes(string scheme)
    {
        Assert.True(VpnSubscriptionLoader.IsSupportedInputScheme(scheme));
        Assert.True(VpnSubscriptionLoader.IsSupportedInputScheme(scheme.ToUpperInvariant()));
    }

    [Theory]
    [InlineData("")]
    [InlineData("http")]
    [InlineData("ftp")]
    [InlineData("unknown")]
    public void RejectsUnsupportedSubscriptionSchemes(string scheme)
    {
        Assert.False(VpnSubscriptionLoader.IsSupportedInputScheme(scheme));
    }
}
