using System.Text;
using Assistant.Services;
using Xunit;

namespace Assistant.Tests;

public sealed class VpnSubscriptionLoaderLimitsTests
{
    private readonly VpnSubscriptionLoader _loader = new();

    [Fact]
    public async Task RejectsInputLargerThanThreeMegabytesBeforeParsing()
    {
        var oversized = new string('x', 3 * 1024 * 1024 + 1);
        var subscription = new VpnSubscription(
            Guid.NewGuid(), "oversized", oversized, "text", DateTimeOffset.UtcNow);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _loader.LoadAsync(subscription));

        Assert.Contains("3 МБ", exception.Message);
    }

    [Fact]
    public async Task RejectsBase64PayloadWhoseDecodedContentExceedsTwoMegabytes()
    {
        var decoded = new string('x', 2 * 1024 * 1024 + 1);
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(decoded));
        Assert.True(Encoding.UTF8.GetByteCount(encoded) < 3 * 1024 * 1024);

        var subscription = new VpnSubscription(
            Guid.NewGuid(), "oversized-base64", encoded, "base64", DateTimeOffset.UtcNow);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _loader.LoadAsync(subscription));

        Assert.Contains("2 МБ", exception.Message);
    }

    [Fact]
    public async Task RejectsMoreThanSixtyFourInlineShareLinks()
    {
        const string uuid = "d4c3b2a1-1111-2222-3333-0123456789ab";
        var links = Enumerable.Range(0, 65)
            .Select(index =>
                $"vless://{uuid}@node{index}.example:443?encryption=none&security=tls&sni=node{index}.example#Node{index}");
        var subscription = new VpnSubscription(
            Guid.NewGuid(), "too-many", string.Join(Environment.NewLine, links),
            "links", DateTimeOffset.UtcNow);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _loader.LoadAsync(subscription));

        Assert.Contains("64 серверов", exception.Message);
    }

    [Fact]
    public async Task AcceptsExactlySixtyFourInlineShareLinks()
    {
        const string uuid = "d4c3b2a1-1111-2222-3333-0123456789ab";
        var links = Enumerable.Range(0, 64)
            .Select(index =>
                $"vless://{uuid}@node{index}.example:443?encryption=none&security=tls&sni=node{index}.example#Node{index}");
        var subscription = new VpnSubscription(
            Guid.NewGuid(), "sixty-four", string.Join(Environment.NewLine, links),
            "links", DateTimeOffset.UtcNow);

        var servers = await _loader.LoadAsync(subscription);

        Assert.Equal(64, servers.Count);
    }
    [Fact]
    public async Task RejectsMalformedSupportedLinkInsteadOfSilentlyDroppingIt()
    {
        const string uuid = "d4c3b2a1-1111-2222-3333-0123456789ab";
        var content = string.Join(Environment.NewLine,
            $"vless://{uuid}@valid.example:443?encryption=none&security=tls&sni=valid.example&type=tcp",
            $"vless://{uuid}@invalid.example:not-a-port?encryption=none&security=tls");

        var subscription = new VpnSubscription(
            Guid.NewGuid(), "mixed-validity", content, "links", DateTimeOffset.UtcNow);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _loader.LoadAsync(subscription));

        Assert.Contains("некорректную ссылку", exception.Message);
    }


    [Fact]
    public async Task RejectsBase64SubscriptionWithInvalidUtf8()
    {
        var encoded = Convert.ToBase64String(
            new byte[] { 0x76, 0x6c, 0x65, 0x73, 0x73, 0x3a, 0x2f, 0x2f, 0xff });
        var subscription = new VpnSubscription(
            Guid.NewGuid(), "invalid-base64-utf8", encoded, "base64", DateTimeOffset.UtcNow);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _loader.LoadAsync(subscription));

        Assert.Contains("не найдено поддерживаемых серверов", exception.Message);
    }

}
