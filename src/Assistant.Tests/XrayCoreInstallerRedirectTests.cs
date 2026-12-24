using Assistant.Services;
using Xunit;

namespace Assistant.Tests;

public sealed class XrayCoreInstallerRedirectTests
{
    [Fact]
    public void AllowsRelativeHttpsRedirect()
    {
        var current = new Uri("https://github.com/XTLS/Xray-core/releases/latest");
        var next = XrayCoreInstaller.ResolveHttpsRedirect(current, new Uri("/release-assets/xray.zip", UriKind.Relative));

        Assert.Equal("https://github.com/release-assets/xray.zip", next.AbsoluteUri);
    }

    [Fact]
    public void AllowsAbsoluteHttpsRedirect()
    {
        var current = new Uri("https://github.com/XTLS/Xray-core/releases/latest");
        var next = XrayCoreInstaller.ResolveHttpsRedirect(
            current, new Uri("https://release-assets.githubusercontent.com/xray.zip"));

        Assert.Equal("https", next.Scheme);
        Assert.Equal("release-assets.githubusercontent.com", next.Host);
    }

    [Fact]
    public void RejectsDowngradeToHttp()
    {
        var current = new Uri("https://github.com/XTLS/Xray-core/releases/latest");
        var location = new Uri("http://example.invalid/xray.zip");

        Assert.Throws<InvalidOperationException>(() =>
            XrayCoreInstaller.ResolveHttpsRedirect(current, location));
    }

    [Fact]
    public void RejectsRedirectFromHttpSource()
    {
        var current = new Uri("http://example.invalid/xray.zip");
        var location = new Uri("https://github.com/xray.zip");

        Assert.Throws<InvalidOperationException>(() =>
            XrayCoreInstaller.ResolveHttpsRedirect(current, location));
    }
}
