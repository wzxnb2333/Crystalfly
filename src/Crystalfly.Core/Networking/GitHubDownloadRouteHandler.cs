using System.Net;
using System.Net.Http.Headers;
using Crystalfly.Core.Configuration;

namespace Crystalfly.Core.Networking;

public sealed class GitHubDownloadRouteHandler : DelegatingHandler
{
    public const string MirrorPrefix = "https://gh-proxy.com/";
    public const string GhProxyOrgPrefix = "https://gh-proxy.org/";
    public const string GhProxyNetPrefix = "https://ghproxy.net/";
    public const string GhFastTopPrefix = "https://ghfast.top/";

    private static readonly GitHubDownloadRoute[] AutoRoutes =
    [
        GitHubDownloadRoute.GhProxyOrg,
        GitHubDownloadRoute.GhProxyNet,
        GitHubDownloadRoute.GhFastTop,
        GitHubDownloadRoute.Mirror,
        GitHubDownloadRoute.Direct
    ];

    private readonly Func<GitHubDownloadRoute> route;
    private readonly GitHubRoutePreference? routePreference;
    private GitHubDownloadRoute preferredAutoRoute = GitHubDownloadRoute.GhProxyOrg;

    public GitHubDownloadRouteHandler(
        Func<GitHubDownloadRoute> route,
        HttpMessageHandler innerHandler,
        GitHubRoutePreference? routePreference = null)
        : base(innerHandler)
    {
        this.route = route ?? throw new ArgumentNullException(nameof(route));
        this.routePreference = routePreference;
    }

    public GitHubDownloadRouteHandler(
        Func<GitHubDownloadRoute> route,
        INetworkPolicy networkPolicy,
        HttpMessageHandler innerHandler,
        GitHubRoutePreference? routePreference = null)
        : this(route, new NetworkPolicyHandler(networkPolicy, innerHandler), routePreference)
    {
    }

    // Limit the wait for headers only when another route is available.
    public TimeSpan? AttemptTimeout { get; init; }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var selected = route();
        if (selected == GitHubDownloadRoute.Direct || request.RequestUri is not { } original
            || !IsPublicGitHubUri(original) || !CanMirror(request))
            return await base.SendAsync(request, cancellationToken);

        var automatic = selected == GitHubDownloadRoute.Auto;
        request.Options.TryGetValue(PackageDownload.RequestKey, out var package);
        var headerTimeout = AttemptTimeout;
        if (automatic && package is not null)
            headerTimeout ??= TimeSpan.FromSeconds(5);
        GitHubDownloadRoute[] candidates = automatic
            ? GetAutoRoutes().ToArray() : [selected, GitHubDownloadRoute.Direct];
        for (var i = 0; i < candidates.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidate = candidates[i];
            var canRetry = i + 1 < candidates.Length;
            using var attempt = canRetry && headerTimeout.HasValue
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken) : null;
            if (headerTimeout is { } timeout) attempt?.CancelAfter(timeout);
            using var outgoing = CloneWithUri(request, Rewrite(original, candidate));
            try
            {
                var response = await base.SendAsync(outgoing, attempt?.Token ?? cancellationToken);
                if ((candidate != GitHubDownloadRoute.Direct && IsMirrorErrorPage(request, response))
                    || (canRetry && ShouldRetry(response.StatusCode)))
                {
                    response.Dispose();
                    continue;
                }
                if (automatic && response.IsSuccessStatusCode)
                {
                    preferredAutoRoute = candidate;
                    routePreference?.SetPreferred(candidate);
                    if (canRetry && package is not null && response.StatusCode == HttpStatusCode.OK
                        && response.Content.Headers.ContentEncoding.Count == 0)
                    {
                        // Each download owns its remaining routes, even if a latency probe
                        // changes the global preference while the file is in flight.
                        var remaining = new Queue<GitHubDownloadRoute>(candidates.Skip(i + 1));
                        package.Resume = (offset, size, token) =>
                            ResumeAsync(request, remaining, offset, size, token);
                    }
                }
                return response;
            }
            catch (HttpRequestException ex) when (canRetry && ex is not OfflineModeException) { }
            catch (OperationCanceledException ex) when (attempt?.IsCancellationRequested == true
                && !cancellationToken.IsCancellationRequested && ex is not OfflineTransitionException) { }
        }
        throw new HttpRequestException("All GitHub download routes failed.");
    }

    private async Task<HttpResponseMessage?> ResumeAsync(HttpRequestMessage request,
        Queue<GitHubDownloadRoute> remaining, long offset, long size, CancellationToken token)
    {
        while (route() == GitHubDownloadRoute.Auto && remaining.TryDequeue(out var candidate))
        {
            token.ThrowIfCancellationRequested();
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            attempt.CancelAfter(TimeSpan.FromSeconds(3));
            using var outgoing = CloneWithUri(request, Rewrite(request.RequestUri!, candidate));
            if (offset > 0)
                outgoing.Headers.Range = new RangeHeaderValue(offset, null);
            try
            {
                var response = await base.SendAsync(outgoing, attempt.Token).ConfigureAwait(false);
                var headers = response.Content.Headers;
                var range = headers.ContentRange;
                var matches = offset == 0
                    ? response.StatusCode == HttpStatusCode.OK
                    : response.StatusCode == HttpStatusCode.PartialContent
                        && range?.Unit == "bytes" && range.From == offset
                        && range.To == size - 1 && range.Length == size;
                if (matches && headers.ContentEncoding.Count == 0 && !IsMirrorErrorPage(request, response)
                    && (headers.ContentLength is null || headers.ContentLength == size - offset))
                {
                    preferredAutoRoute = candidate;
                    routePreference?.SetPreferred(candidate);
                    return response;
                }
                response.Dispose();
            }
            catch (HttpRequestException ex) when (ex is not OfflineModeException) { }
            catch (OperationCanceledException ex) when (attempt.IsCancellationRequested
                && !token.IsCancellationRequested && ex is not OfflineTransitionException) { }
        }
        return null;
    }

    public static Uri Rewrite(Uri uri, GitHubDownloadRoute route)
    {
        ArgumentNullException.ThrowIfNull(uri);
        var prefix = GetMirrorPrefix(route);
        return prefix is not null && IsPublicGitHubUri(uri)
            ? new Uri(prefix + uri.AbsoluteUri, UriKind.Absolute) : uri;
    }

    private static bool IsPublicGitHubUri(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort
            || uri.UserInfo.Length != 0) return false;
        var host = uri.IdnHost;
        if (host is not ("github.com" or "www.github.com" or "api.github.com" or "codeload.github.com"
            or "gist.github.com" or "raw.github.com")
            && !host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase)
            && !host.EndsWith(".github.io", StringComparison.OrdinalIgnoreCase)) return false;

        // Custom sources and release assets can contain tokens or signed query strings.
        return uri.Query.Length == 0 || uri.Query[1..].Split('&').All(part =>
            part.Split('=', 2)[0] is "ref" or "raw" or "download" or "page" or "per_page"
                or "v" or "size" or "s" or "sha" or "path" or "recursive" or "plain");
    }

    private static readonly HashSet<string> PublicHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Accept", "Accept-Encoding", "Accept-Language", "User-Agent", "If-None-Match",
        "If-Modified-Since", "If-Range", "Range", "Cache-Control", "Pragma", "X-GitHub-Api-Version"
    };

    private static bool CanMirror(HttpRequestMessage request) =>
        (request.Method == HttpMethod.Get || request.Method == HttpMethod.Head)
        && request.Content is null && request.Headers.All(header => PublicHeaders.Contains(header.Key));

    private static bool IsMirrorErrorPage(HttpRequestMessage request, HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode) return false;
        var type = response.Content.Headers.ContentType?.MediaType;
        // Some mirrors serve an HTML landing page or ignore the README's raw Accept header.
        return string.Equals(type, "text/html", StringComparison.OrdinalIgnoreCase)
            || (string.Equals(type, "application/json", StringComparison.OrdinalIgnoreCase)
                && request.Headers.Accept.Any(value => value.MediaType == "application/vnd.github.raw+json"));
    }

    private IEnumerable<GitHubDownloadRoute> GetAutoRoutes()
    {
        GitHubDownloadRoute preferred = routePreference?.PreferredRoute ?? preferredAutoRoute;
        yield return preferred;
        foreach (GitHubDownloadRoute candidate in AutoRoutes)
        {
            if (candidate != preferred)
            {
                yield return candidate;
            }
        }
    }

    private static HttpRequestMessage CloneWithUri(HttpRequestMessage request, Uri uri)
    {
        var clone = new HttpRequestMessage(request.Method, uri)
        {
            Version = request.Version,
            VersionPolicy = request.VersionPolicy
        };
        foreach (KeyValuePair<string, IEnumerable<string>> header in request.Headers)
        {
            clone.Headers.TryAddWithoutValidation(header.Key, header.Value);
        }

        return clone;
    }

    private static string? GetMirrorPrefix(GitHubDownloadRoute route) => route switch
    {
        GitHubDownloadRoute.Mirror => MirrorPrefix,
        GitHubDownloadRoute.GhProxyOrg => GhProxyOrgPrefix,
        GitHubDownloadRoute.GhProxyNet => GhProxyNetPrefix,
        GitHubDownloadRoute.GhFastTop => GhFastTopPrefix,
        _ => null
    };

    private static bool ShouldRetry(System.Net.HttpStatusCode statusCode) =>
        statusCode is
            System.Net.HttpStatusCode.BadRequest or
            System.Net.HttpStatusCode.Unauthorized or
            System.Net.HttpStatusCode.Forbidden or
            System.Net.HttpStatusCode.NotFound or
            System.Net.HttpStatusCode.RequestTimeout or
            System.Net.HttpStatusCode.TooManyRequests or
            System.Net.HttpStatusCode.InternalServerError or
            System.Net.HttpStatusCode.BadGateway or
            System.Net.HttpStatusCode.ServiceUnavailable or
            System.Net.HttpStatusCode.GatewayTimeout;
}
