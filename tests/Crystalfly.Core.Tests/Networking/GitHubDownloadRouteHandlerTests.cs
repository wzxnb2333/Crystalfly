using Crystalfly.Core.Configuration;
using Crystalfly.Core.Networking;

namespace Crystalfly.Core.Tests.Networking;

public sealed class GitHubDownloadRouteHandlerTests
{
    [Theory]
    [InlineData("https://github.com/owner/repo/releases/download/v1/package.zip")]
    [InlineData("https://raw.githubusercontent.com/owner/repo/main/catalog.json")]
    [InlineData("https://api.github.com/repos/owner/repo/readme?ref=main")]
    [InlineData("https://api.github.com/repos/owner/repo/releases/latest")]
    [InlineData("https://codeload.github.com/owner/repo/zip/refs/heads/main")]
    [InlineData("https://gist.githubusercontent.com/owner/id/raw/ModLinks.xml")]
    [InlineData("https://owner.github.io/catalog.json")]
    [InlineData("https://avatars.githubusercontent.com/u/123?v=4")]
    public void Rewrite_mirrors_supported_GitHub_urls(string value)
    {
        var result = GitHubDownloadRouteHandler.Rewrite(new Uri(value), GitHubDownloadRoute.Mirror);

        Assert.Equal($"{GitHubDownloadRouteHandler.MirrorPrefix}{value}", result.AbsoluteUri);
    }

    [Theory]
    [InlineData("https://example.com/package.zip")]
    [InlineData("https://github.example.com/package.zip")]
    [InlineData("https://api.github.com.example.com/repos/example/test/readme")]
    [InlineData("https://fakegithubusercontent.com/package.zip")]
    [InlineData("https://user:example@github.com/owner/repo")]
    [InlineData("https://raw.githubusercontent.com/owner/repo/main/ModLinks.xml?token=test")]
    [InlineData("https://release-assets.githubusercontent.com/file?X-Amz-Signature=test")]
    [InlineData("https://gh-proxy.org/https://github.com/owner/repo")]
    public void Rewrite_keeps_unrelated_private_and_already_mirrored_urls_unchanged(string value)
    {
        var original = new Uri(value);

        Assert.Same(original, GitHubDownloadRouteHandler.Rewrite(original, GitHubDownloadRoute.Mirror));
        Assert.Same(original, GitHubDownloadRouteHandler.Rewrite(original, GitHubDownloadRoute.Direct));
    }

    [Fact]
    public async Task Handler_reads_current_route_for_each_request()
    {
        var route = GitHubDownloadRoute.Direct;
        var capture = new CaptureHandler();
        using var client = new HttpClient(new GitHubDownloadRouteHandler(() => route, capture));

        await client.GetAsync("https://github.com/owner/repo/releases/download/v1/package.zip");
        route = GitHubDownloadRoute.Mirror;
        await client.GetAsync("https://raw.githubusercontent.com/owner/repo/main/catalog.json");

        Assert.Equal("https://github.com/owner/repo/releases/download/v1/package.zip", capture.Requests[0]);
        Assert.Equal(
            "https://gh-proxy.com/https://raw.githubusercontent.com/owner/repo/main/catalog.json",
            capture.Requests[1]);
    }

    [Theory]
    [InlineData(GitHubDownloadRoute.Direct)]
    [InlineData(GitHubDownloadRoute.Auto)]
    [InlineData(GitHubDownloadRoute.Mirror)]
    public async Task Handler_with_network_policy_blocks_offline_requests_before_transport(GitHubDownloadRoute route)
    {
        var policy = new NetworkPolicy(isOffline: true);
        var capture = new CaptureHandler();
        using var client = new HttpClient(new GitHubDownloadRouteHandler(
            () => route,
            policy,
            capture));

        await Assert.ThrowsAsync<OfflineModeException>(() =>
            client.GetAsync("https://github.com/owner/repo/releases/download/v1/package.zip"));

        Assert.Empty(capture.Requests);
    }

    [Theory]
    [InlineData(GitHubDownloadRoute.Mirror)]
    [InlineData(GitHubDownloadRoute.Auto)]
    public async Task Private_and_write_requests_never_go_to_mirrors(GitHubDownloadRoute route)
    {
        const string url = "https://api.github.com/repos/owner/repo/readme";
        var capture = new CaptureHandler();
        using var client = new HttpClient(new GitHubDownloadRouteHandler(() => route, capture));
        foreach (var header in new[] { "Authorization", "Cookie", "X-Api-Key" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation(header, "test");
            using var response = await client.SendAsync(request);
        }
        using var post = await client.PostAsync(url, new StringContent("test"));
        Assert.Equal([url, url, url, url], capture.Requests);
    }

    [Theory]
    [InlineData("text/html")]
    [InlineData("application/json")]
    public async Task Auto_skips_mirror_landing_pages_and_non_raw_readmes(string contentType)
    {
        const string url = "https://api.github.com/repos/owner/repo/readme";
        var capture = new StatusSequenceHandler(
            new HttpResponseMessage { Content = new StringContent("not markdown", null, contentType) },
            new HttpResponseMessage { Content = new StringContent("# README") });
        using var client = new HttpClient(new GitHubDownloadRouteHandler(() => GitHubDownloadRoute.Auto, capture));
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github.raw+json");
        Assert.Equal("# README", await client.GetStringAsync(url));
        Assert.Equal(["https://gh-proxy.org/" + url, "https://ghproxy.net/" + url], capture.Requests);
    }

    [Fact]
    public async Task Slow_mirror_retries_direct_but_caller_cancellation_stops_the_request()
    {
        const string url = "https://api.github.com/repos/owner/repo/releases/latest";
        var handler = new SlowMirrorHandler();
        using var client = new HttpClient(new GitHubDownloadRouteHandler(() => GitHubDownloadRoute.Mirror, handler)
        {
            AttemptTimeout = TimeSpan.FromMilliseconds(50)
        });
        using var response = await client.GetAsync(url);
        Assert.Equal(["gh-proxy.com", "api.github.com"], handler.Hosts);
        handler.Hosts.Clear();
        using var cancel = new CancellationTokenSource();
        var pending = client.GetAsync(url, cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(["gh-proxy.com"], handler.Hosts);
    }

    private sealed class SlowMirrorHandler : HttpMessageHandler
    {
        public List<string> Hosts { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Hosts.Add(request.RequestUri!.Host);
            if (request.RequestUri.Host == "gh-proxy.com")
                await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage();
        }
    }

    [Theory]
    [InlineData(System.Net.HttpStatusCode.BadRequest)]
    [InlineData(System.Net.HttpStatusCode.Forbidden)]
    [InlineData(System.Net.HttpStatusCode.TooManyRequests)]
    public async Task Handler_falls_back_to_direct_url_when_mirror_rejects_request(
        System.Net.HttpStatusCode mirrorStatus)
    {
        var capture = new StatusSequenceHandler(
            new HttpResponseMessage(mirrorStatus),
            new HttpResponseMessage(System.Net.HttpStatusCode.OK));
        using var client = new HttpClient(new GitHubDownloadRouteHandler(
            () => GitHubDownloadRoute.Mirror,
            capture));

        using var response = await client.GetAsync(
            "https://github.com/owner/repo/releases/latest/download/update-manifest.v1.json");

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            [
                "https://gh-proxy.com/https://github.com/owner/repo/releases/latest/download/update-manifest.v1.json",
                "https://github.com/owner/repo/releases/latest/download/update-manifest.v1.json"
            ],
            capture.Requests);
    }

    [Theory]
    [InlineData(GitHubDownloadRoute.GhProxyOrg, "https://gh-proxy.org/")]
    [InlineData(GitHubDownloadRoute.GhProxyNet, "https://ghproxy.net/")]
    [InlineData(GitHubDownloadRoute.GhFastTop, "https://ghfast.top/")]
    public void Rewrite_uses_the_selected_mirror_prefix(GitHubDownloadRoute route, string prefix)
    {
        var result = GitHubDownloadRouteHandler.Rewrite(
            new Uri("https://github.com/owner/repo/releases/download/v1/package.zip"),
            route);

        Assert.Equal(
            $"{prefix}https://github.com/owner/repo/releases/download/v1/package.zip",
            result.AbsoluteUri);
    }

    [Fact]
    public async Task Handler_auto_route_tries_mirror_pool_until_a_successful_response()
    {
        var capture = new StatusSequenceHandler(
            new HttpResponseMessage(System.Net.HttpStatusCode.BadGateway),
            new HttpResponseMessage(System.Net.HttpStatusCode.NotFound),
            new HttpResponseMessage(System.Net.HttpStatusCode.OK));
        using var client = new HttpClient(new GitHubDownloadRouteHandler(
            () => GitHubDownloadRoute.Auto,
            capture));

        using var response = await client.GetAsync(
            "https://github.com/owner/repo/releases/download/v1/package.zip");

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            [
                "https://gh-proxy.org/https://github.com/owner/repo/releases/download/v1/package.zip",
                "https://ghproxy.net/https://github.com/owner/repo/releases/download/v1/package.zip",
                "https://ghfast.top/https://github.com/owner/repo/releases/download/v1/package.zip"
            ],
            capture.Requests);
    }

    [Fact]
    public async Task Handler_auto_route_starts_with_the_fastest_probed_route()
    {
        var preference = new GitHubRoutePreference();
        preference.UpdateFromLatency(
        [
            new(GitHubDownloadRoute.Direct, GitHubRouteLatencyStatus.Success, TimeSpan.FromMilliseconds(90)),
            new(GitHubDownloadRoute.GhProxyNet, GitHubRouteLatencyStatus.Success, TimeSpan.FromMilliseconds(20)),
            new(GitHubDownloadRoute.GhProxyOrg, GitHubRouteLatencyStatus.Timeout, null)
        ]);
        var capture = new CaptureHandler();
        using var client = new HttpClient(new GitHubDownloadRouteHandler(
            () => GitHubDownloadRoute.Auto,
            capture,
            preference));

        await client.GetAsync("https://github.com/owner/repo/releases/download/v1/package.zip");

        Assert.Equal(
            "https://ghproxy.net/https://github.com/owner/repo/releases/download/v1/package.zip",
            Assert.Single(capture.Requests));
    }

    [Fact]
    public async Task Handler_falls_back_to_direct_url_when_mirror_tunnel_fails()
    {
        var capture = new ThrowThenResponseHandler(
            new HttpRequestException("proxy tunnel request failed"),
            new HttpResponseMessage(System.Net.HttpStatusCode.OK));
        using var client = new HttpClient(new GitHubDownloadRouteHandler(
            () => GitHubDownloadRoute.Mirror,
            capture));

        using var response = await client.GetAsync(
            "https://github.com/owner/repo/releases/latest/download/update-manifest.v1.json");

        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            [
                "https://gh-proxy.com/https://github.com/owner/repo/releases/latest/download/update-manifest.v1.json",
                "https://github.com/owner/repo/releases/latest/download/update-manifest.v1.json"
            ],
            capture.Requests);
    }

    private sealed class CaptureHandler : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
        }
    }

    private sealed class StatusSequenceHandler(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> responses = new(responses);

        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(responses.Dequeue());
        }
    }

    private sealed class ThrowThenResponseHandler(
        HttpRequestException firstException,
        HttpResponseMessage response) : HttpMessageHandler
    {
        private int requestCount;

        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.AbsoluteUri);
            if (Interlocked.Increment(ref requestCount) == 1)
            {
                throw firstException;
            }

            return Task.FromResult(response);
        }
    }
}
