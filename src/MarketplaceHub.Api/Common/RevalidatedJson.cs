using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Net.Http.Headers;

namespace MarketplaceHub.Api.Common;

// A polled read whose answer rarely changes (the bell's list, PRF-001): the answer carries a version stamp, the hash of
// its own body, and the browser asks again with it (If-None-Match, sent by fetch on its own for a "no-cache" answer it
// holds). An unchanged list is answered 304 without a body and the browser hands the panel the answer it already holds,
// so the panel sees exactly the list a full answer would have brought. The stamp is weak (W/): Caddy may compress the
// body, and a weak stamp names the content whatever its encoding.
public static class RevalidatedJson
{
    public const string CacheControl = "private, no-cache";

    public static string EntityTag(ReadOnlySpan<byte> body) => $"W/\"{Convert.ToHexStringLower(SHA256.HashData(body)[..16])}\"";

    public static IResult Answer<T>(HttpContext http, T value, JsonSerializerOptions options)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(value, options);
        var tag = EntityTag(body);
        http.Response.Headers.CacheControl = CacheControl;
        http.Response.Headers.ETag = tag;
        if (Matches(http.Request, tag)) return Results.StatusCode(StatusCodes.Status304NotModified);
        return Results.Bytes(body, "application/json; charset=utf-8");
    }

    private static bool Matches(HttpRequest request, string tag)
    {
        var sent = request.GetTypedHeaders().IfNoneMatch;
        if (sent is null || sent.Count == 0) return false;
        var current = EntityTagHeaderValue.Parse(tag);
        return sent.Any(candidate => candidate.Equals(EntityTagHeaderValue.Any) || candidate.Compare(current, useStrongComparison: false));
    }
}
