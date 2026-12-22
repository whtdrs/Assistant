using System.Text;
using Assistant.Services;
using Xunit;

namespace Assistant.Tests;

public sealed class VpnSubscriptionLoaderVmessTests
{
    private static string ToBase64Url(string value) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(value))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    [Fact]
    public async Task NonStringVmessDisplayNameDoesNotAbortSubscriptionImport()
    {
        const string payload = """{"ps":123,"add":"node.example","port":"443","id":"d4c3b2a1-1111-2222-3333-0123456789ab"}""";
        var encoded = ToBase64Url(payload);
        var subscription = new VpnSubscription(
            Guid.NewGuid(),
            "Malformed display name",
            "vmess://" + encoded,
            "links",
            DateTimeOffset.UtcNow);

        var servers = await new VpnSubscriptionLoader().LoadAsync(subscription);

        var server = Assert.Single(servers);
        Assert.Equal("VMess сервер", server.Name);
        Assert.Equal("VMESS", server.Protocol);
    }

    [Fact]
    public async Task NonObjectVmessPayloadDoesNotAbortSubscriptionImport()
    {
        var encoded = ToBase64Url("123");
        var subscription = new VpnSubscription(
            Guid.NewGuid(),
            "Non-object payload",
            "vmess://" + encoded,
            "links",
            DateTimeOffset.UtcNow);

        var servers = await new VpnSubscriptionLoader().LoadAsync(subscription);

        Assert.Equal("VMess сервер", Assert.Single(servers).Name);
    }

    [Fact]
    public async Task StringVmessDisplayNameIsPreserved()
    {
        const string payload = """{"ps":"Frankfurt","add":"node.example","port":"443","id":"d4c3b2a1-1111-2222-3333-0123456789ab"}""";
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));
        var subscription = new VpnSubscription(
            Guid.NewGuid(),
            "Valid display name",
            "vmess://" + encoded,
            "links",
            DateTimeOffset.UtcNow);

        var servers = await new VpnSubscriptionLoader().LoadAsync(subscription);

        Assert.Equal("Frankfurt", Assert.Single(servers).Name);
    }
}
