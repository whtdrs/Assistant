using System.Text;
using Assistant.Services;
using Xunit;

namespace Assistant.Tests;

public sealed class VpnDeepLinkUnwrapperTests
{
    [Fact]
    public void UnwrapsHappAddLinkWithPercentEncoding()
    {
        const string expected = "happ://crypt5/example-payload";
        var input = "happ://add/" + Uri.EscapeDataString(expected);
        Assert.Equal(expected, VpnDeepLinkUnwrapper.Unwrap(input));
    }

    [Fact]
    public void UnwrapsV2RayTunImportLinkWithBase64Payload()
    {
        const string expected = "https://sub.example.test/profile";
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(expected));
        Assert.Equal(expected, VpnDeepLinkUnwrapper.Unwrap("v2raytun://import/" + encoded));
    }

    [Fact]
    public void ExtractsHappLinkEmbeddedInHttpsUrl()
    {
        const string expected = "happ://crypt5/example-payload";
        var wrapper = "https://redirect.example.test/open?target=" +
            Uri.EscapeDataString(expected);
        Assert.Equal(expected, VpnDeepLinkUnwrapper.Unwrap(wrapper));
    }

    [Fact]
    public void ExtractsV2RayTunLinkEmbeddedInHttpsUrl()
    {
        const string expected = "v2raytun://crypt/example-payload";
        var wrapper = "https://redirect.example.test/open?target=" +
            Uri.EscapeDataString(expected);
        Assert.Equal(expected, VpnDeepLinkUnwrapper.Unwrap(wrapper));
    }

    [Fact]
    public void LeavesOrdinaryHttpsSubscriptionUrlsUnchanged()
    {
        const string url = "https://sub.example.test/profile?token=synthetic";
        Assert.Equal(url, VpnDeepLinkUnwrapper.Unwrap(url));
    }
}
