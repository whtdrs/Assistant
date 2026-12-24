using System.Net;
using System.Net.Sockets;
using System.Text;
using Assistant.Services;
using Xunit;

namespace Assistant.Tests;

public sealed class VpnServerLatencyProbeTests
{
    [Fact]
    public async Task MeasuresTcpLatencyForVlessEndpoint()
    {
        await AssertEndpointCanBeMeasuredAsync(port =>
            new VpnServer("Local VLESS", $"vless://11111111-1111-1111-1111-111111111111@127.0.0.1:{port}?encryption=none", "vless", Guid.NewGuid().ToString("D")));
    }

    [Fact]
    public async Task MeasuresTcpLatencyForVmessEndpoint()
    {
        await AssertEndpointCanBeMeasuredAsync(port =>
        {
            var json = $$"""{"v":"2","ps":"Local VMess","add":"127.0.0.1","port":"{{port}}","id":"11111111-1111-1111-1111-111111111111","aid":"0","scy":"auto","net":"tcp","type":"none","tls":""}""";
            return new VpnServer("Local VMess", "vmess://" + Convert.ToBase64String(Encoding.UTF8.GetBytes(json)), "vmess", Guid.NewGuid().ToString("D"));
        });
    }

    [Fact]
    public async Task MeasuresTcpLatencyForModernShadowsocksEndpoint()
    {
        await AssertEndpointCanBeMeasuredAsync(port =>
            new VpnServer("Local Shadowsocks", $"ss://YWVzLTI1Ni1nY206cGFzcw==@127.0.0.1:{port}#local", "ss", Guid.NewGuid().ToString("D")));
    }

    [Fact]
    public async Task ReturnsNullForUnsupportedOrMalformedEndpoint()
    {
        var server = new VpnServer("Broken", "not-a-server", "unknown", Guid.NewGuid().ToString("D"));
        Assert.Null(await VpnServerLatencyProbe.MeasureAsync(server));
    }

    private static async Task AssertEndpointCanBeMeasuredAsync(Func<int, VpnServer> createServer)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var acceptTask = listener.AcceptTcpClientAsync();

        var latency = await VpnServerLatencyProbe.MeasureAsync(createServer(port));
        using var accepted = await acceptTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.NotNull(latency);
        Assert.True(latency > 0);
    }
}
