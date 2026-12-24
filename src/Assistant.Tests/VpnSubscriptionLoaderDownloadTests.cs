using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using Assistant.Services;
using Xunit;

namespace Assistant.Tests;

public sealed class VpnSubscriptionLoaderDownloadTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responseFactory)
        : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestCount++;
            return Task.FromResult(responseFactory(request));
        }
    }

    [Fact]
    public async Task RejectsHttpsRedirectToHttpWithoutFollowingIt()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Found)
        {
            Headers = { Location = new Uri("http://localhost/private") }
        });
        using var client = new HttpClient(handler);
        var loader = new VpnSubscriptionLoader(client);
        var subscription = new VpnSubscription(
            Guid.NewGuid(), "downgrade", "https://subscriptions.example/list",
            "url", DateTimeOffset.UtcNow);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => loader.LoadAsync(subscription));

        Assert.Contains("незащищённый", exception.Message);
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task RejectsDownloadedResponseLargerThanTwoMegabytes()
    {
        var body = Encoding.UTF8.GetBytes(new string('x', 2 * 1024 * 1024 + 1));
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(body)
        });
        using var client = new HttpClient(handler);
        var loader = new VpnSubscriptionLoader(client);
        var subscription = new VpnSubscription(
            Guid.NewGuid(), "oversized-response", "https://subscriptions.example/list",
            "url", DateTimeOffset.UtcNow);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => loader.LoadAsync(subscription));

        Assert.Contains("2 МБ", exception.Message);
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task FollowsRelativeHttpsRedirectAndParsesSubscription()
    {
        const string uuid = "d4c3b2a1-1111-2222-3333-0123456789ab";
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/start")
                return new HttpResponseMessage(HttpStatusCode.Redirect)
                {
                    Headers = { Location = new Uri("/final", UriKind.Relative) }
                };

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $"vless://{uuid}@node.example:443?encryption=none&security=tls&sni=node.example#Node",
                    Encoding.UTF8,
                    "text/plain")
            };
        });
        using var client = new HttpClient(handler);
        var loader = new VpnSubscriptionLoader(client);
        var subscription = new VpnSubscription(
            Guid.NewGuid(), "redirect", "https://subscriptions.example/start",
            "url", DateTimeOffset.UtcNow);

        var servers = await loader.LoadAsync(subscription);

        Assert.Equal("Node", Assert.Single(servers).Name);
        Assert.Equal(2, handler.RequestCount);
    }

    [Fact]
    public async Task AllowsHttpsDowngradeRedirectOnlyWithExplicitHttpOptIn()
    {
        var handler = new StubHandler(request =>
        {
            if (request.RequestUri!.Scheme == Uri.UriSchemeHttps)
                return new HttpResponseMessage(HttpStatusCode.Redirect)
                {
                    Headers = { Location = new Uri("http://subscriptions.example/final") }
                };

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "vless://d4c3b2a1-1111-2222-3333-0123456789ab@node.example:443#Node")
            };
        });
        using var client = new HttpClient(handler);
        var loader = new VpnSubscriptionLoader(client);
        var subscription = new VpnSubscription(
            Guid.NewGuid(), "http-redirect-opt-in", "https://subscriptions.example/start",
            "url", DateTimeOffset.UtcNow)
        {
            AllowInsecureConnection = true
        };

        var servers = await loader.LoadAsync(subscription);

        Assert.Equal("Node", Assert.Single(servers).Name);
        Assert.Equal(2, handler.RequestCount);
    }


    [Fact]
    public async Task RejectsHttpSubscriptionWithoutExplicitOptIn()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "vless://d4c3b2a1-1111-2222-3333-0123456789ab@node.example:443#Node")
        });
        using var client = new HttpClient(handler);
        var loader = new VpnSubscriptionLoader(client);
        var subscription = new VpnSubscription(
            Guid.NewGuid(), "http-denied", "http://subscriptions.example/list",
            "url", DateTimeOffset.UtcNow);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => loader.LoadAsync(subscription));

        Assert.Contains("HTTP", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public async Task LoadsHttpSubscriptionWhenExplicitlyAllowed()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "vless://d4c3b2a1-1111-2222-3333-0123456789ab@node.example:443#Node")
        });
        using var client = new HttpClient(handler);
        var loader = new VpnSubscriptionLoader(client);
        var subscription = new VpnSubscription(
            Guid.NewGuid(), "http-allowed", "http://subscriptions.example/list",
            "url", DateTimeOffset.UtcNow)
        {
            AllowInsecureConnection = true
        };

        var servers = await loader.LoadAsync(subscription);

        Assert.Equal("Node", Assert.Single(servers).Name);
        Assert.Equal(1, handler.RequestCount);
    }

    private sealed class UnknownLengthContent(byte[] body) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(body).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    [Fact]
    public async Task RejectsChunkedResponseLargerThanTwoMegabytes()
    {
        var body = Encoding.UTF8.GetBytes(new string('x', 2 * 1024 * 1024 + 1));
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new UnknownLengthContent(body)
        });
        using var client = new HttpClient(handler);
        var loader = new VpnSubscriptionLoader(client);
        var subscription = new VpnSubscription(
            Guid.NewGuid(), "chunked-oversized", "https://subscriptions.example/list",
            "url", DateTimeOffset.UtcNow);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => loader.LoadAsync(subscription));

        Assert.Contains("2 МБ", exception.Message);
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task RejectsMoreThanThreeRedirects()
    {
        var handler = new StubHandler(request => new HttpResponseMessage(HttpStatusCode.Redirect)
        {
            Headers = { Location = new Uri("/next", UriKind.Relative) }
        });
        using var client = new HttpClient(handler);
        var loader = new VpnSubscriptionLoader(client);
        var subscription = new VpnSubscription(
            Guid.NewGuid(), "redirect-loop", "https://subscriptions.example/start",
            "url", DateTimeOffset.UtcNow);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => loader.LoadAsync(subscription));

        Assert.Contains("перенаправлений", exception.Message);
        Assert.Equal(4, handler.RequestCount);
    }


    private sealed class CancellationAwareHandler : HttpMessageHandler
    {
        public bool CancellationObserved { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException("The request should have been cancelled.");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                CancellationObserved = true;
                throw;
            }
        }
    }

    [Fact]
    public async Task PropagatesCancellationToInFlightDownload()
    {
        var handler = new CancellationAwareHandler();
        using var client = new HttpClient(handler);
        var loader = new VpnSubscriptionLoader(client);
        using var cancellation = new CancellationTokenSource();
        var subscription = new VpnSubscription(
            Guid.NewGuid(), "cancel-download", "https://subscriptions.example/list",
            "url", DateTimeOffset.UtcNow);

        var loading = loader.LoadAsync(subscription, cancellation.Token);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loading);
        Assert.True(handler.CancellationObserved);
    }


    [Fact]
    public async Task RejectsDownloadedResponseWithInvalidUtf8()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[] { 0x76, 0x6c, 0x65, 0x73, 0x73, 0x3a, 0x2f, 0x2f, 0xff })
        });
        using var client = new HttpClient(handler);
        var loader = new VpnSubscriptionLoader(client);
        var subscription = new VpnSubscription(
            Guid.NewGuid(), "invalid-utf8", "https://subscriptions.example/list",
            "url", DateTimeOffset.UtcNow);

        await Assert.ThrowsAsync<DecoderFallbackException>(
            () => loader.LoadAsync(subscription));
        Assert.Equal(1, handler.RequestCount);
    }


    [Fact]
    public async Task PropagatesHttpFailureWithoutParsingErrorBodyAsSubscription()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            Content = new StringContent("temporary upstream failure")
        });
        using var client = new HttpClient(handler);
        var loader = new VpnSubscriptionLoader(client);
        var subscription = new VpnSubscription(
            Guid.NewGuid(), "server-error", "https://subscriptions.example/list",
            "url", DateTimeOffset.UtcNow);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(
            () => loader.LoadAsync(subscription));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, exception.StatusCode);
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task RejectsRedirectWithoutLocationHeader()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.Redirect));
        using var client = new HttpClient(handler);
        var loader = new VpnSubscriptionLoader(client);
        var subscription = new VpnSubscription(
            Guid.NewGuid(), "missing-location", "https://subscriptions.example/list",
            "url", DateTimeOffset.UtcNow);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => loader.LoadAsync(subscription));

        Assert.Contains("перенаправлений", exception.Message);
        Assert.Equal(1, handler.RequestCount);
    }

}
