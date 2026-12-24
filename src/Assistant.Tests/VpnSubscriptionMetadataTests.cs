using System.Net;
using System.Net.Http;
using Assistant.Services;
using Xunit;

namespace Assistant.Tests;

public sealed class VpnSubscriptionMetadataTests
{
    [Fact]
    public async Task LoaderReadsTrafficAndExpiryFromSubscriptionUserInfoHeader()
    {
        const long upload = 123456;
        const long download = 654321;
        const long total = 10_000_000;
        var expiry = DateTimeOffset.UtcNow.AddDays(30).ToUnixTimeSeconds();
        var handler = new StaticResponseHandler(() =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("vless://00000000-0000-0000-0000-000000000001@example.com:443#Example")
            };
            response.Headers.TryAddWithoutValidation(
                "subscription-userinfo",
                $"upload={upload}; download={download}; total={total}; expire={expiry}");
            return response;
        });
        using var client = new HttpClient(handler);
        var subscription = new VpnSubscription(
            Guid.NewGuid(), "Test", "https://subscriptions.example/feed", "VLESS",
            DateTimeOffset.UtcNow);

        var result = await new VpnSubscriptionLoader(client).LoadWithRoutingAsync(subscription);

        Assert.Equal(upload, result.Metadata?.UploadBytes);
        Assert.Equal(download, result.Metadata?.DownloadBytes);
        Assert.Equal(total, result.Metadata?.TotalBytes);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(expiry), result.Metadata?.ExpiresAt);
        Assert.Equal(upload + download, result.Metadata?.UsedBytes);
    }

    [Fact]
    public async Task LoaderIgnoresMalformedUsageHeaderValues()
    {
        var handler = new StaticResponseHandler(() =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("vless://00000000-0000-0000-0000-000000000001@example.com:443#Example")
            };
            response.Headers.TryAddWithoutValidation(
                "subscription-userinfo",
                "upload=-1; download=not-a-number; total=not-a-number; expire=999999999999999999999999");
            return response;
        });
        using var client = new HttpClient(handler);
        var subscription = new VpnSubscription(
            Guid.NewGuid(), "Test", "https://subscriptions.example/feed", "VLESS",
            DateTimeOffset.UtcNow);

        var result = await new VpnSubscriptionLoader(client).LoadWithRoutingAsync(subscription);

        Assert.Null(result.Metadata);
    }

    private sealed class StaticResponseHandler(Func<HttpResponseMessage> responseFactory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(responseFactory());
    }
}
