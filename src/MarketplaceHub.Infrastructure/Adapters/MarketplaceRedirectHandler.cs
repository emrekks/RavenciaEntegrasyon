using System.Net;

namespace MarketplaceHub.Infrastructure.Adapters;

// The innermost handler of every marketplace client and of E-Faturam's. The connection itself follows no redirect: SocketsHttpHandler drops only
// Authorization on the way to another host, so an adapter's own key header (N11's appkey and appsecret, Shopify's and E-Faturam's access token)
// would go along, and it turns a redirected POST into a GET. Here a read is followed: on the same address as it was sent, to
// another https address without any of the request's headers but Accept. A write comes back as the 3xx it got, which every
// adapter reads as a failure.
internal sealed class MarketplaceRedirectHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    internal const int MaxRedirects = 5;

    // Asked before each further request of a followed redirect, for a client whose marketplace counts every request it gets.
    internal static readonly HttpRequestOptionsKey<Func<HttpRequestMessage, CancellationToken, Task>> BeforeHopKey = new("MarketplaceHub.Redirect.BeforeHop");

    public static MarketplaceRedirectHandler Create() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    });

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        if (request.Method != HttpMethod.Get && request.Method != HttpMethod.Head) return response;
        var (from, withHeaders) = (request.RequestUri!, true);
        for (var hop = 0; hop < MaxRedirects && Target(from, response) is { } target; hop++)
        {
            // Once the read has left the marketplace's address its headers do not come back, whatever the next address says.
            withHeaders = withHeaders && SameOrigin(from, target);
            if (!withHeaders && target.Scheme != Uri.UriSchemeHttps) return response;
            var next = new HttpRequestMessage(request.Method, target) { Version = request.Version, VersionPolicy = request.VersionPolicy };
            foreach (var header in request.Headers.Where(header => withHeaders || header.Key.Equals("Accept", StringComparison.OrdinalIgnoreCase)))
                next.Headers.TryAddWithoutValidation(header.Key, header.Value);
            response.Dispose();
            if (request.Options.TryGetValue(BeforeHopKey, out var beforeHop)) await beforeHop(next, cancellationToken);
            response = await base.SendAsync(next, cancellationToken);
            from = target;
        }
        return response;
    }

    private static Uri? Target(Uri from, HttpResponseMessage response) =>
        (int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location ? new Uri(from, location) : null;

    private static bool SameOrigin(Uri left, Uri right) =>
        left.Scheme == right.Scheme && left.Port == right.Port && string.Equals(left.IdnHost, right.IdnHost, StringComparison.OrdinalIgnoreCase);
}
