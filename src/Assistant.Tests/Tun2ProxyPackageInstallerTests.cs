using Assistant.Services;
using Xunit;

namespace Assistant.Tests;

public sealed class Tun2ProxyPackageInstallerTests
{
    [Fact]
    public async Task DownloadsPinnedWindowsX64Tun2ProxyAndWintunArchives()
    {
        Assert.True(OperatingSystem.IsWindows());
        Assert.Equal(System.Runtime.InteropServices.Architecture.X64,
            System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture);

        var installer = new Tun2ProxyPackageInstaller();
        var (tun2ProxyArchive, wintunArchive) =
            await installer.EnsurePackagesAvailableAsync();

        Assert.True(File.Exists(tun2ProxyArchive));
        Assert.True(File.Exists(wintunArchive));
        Assert.Equal("tun2proxy-0.8.10-windows-x64.zip", Path.GetFileName(tun2ProxyArchive));
        Assert.Equal("wintun-0.14.1.zip", Path.GetFileName(wintunArchive));
    }
}
