namespace MarketplaceHub.Api.Catalog;

public static class ApiIdempotencyHeaderPolicy
{
    public static readonly string[] HeaderNames = ["Idempotency-Key", "X-Idempotency-Key"];

    public static bool TryGetKey(IHeaderDictionary headers, out string key, out bool conflictingKeys)
    {
        var standard = headers[HeaderNames[0]].ToString().Trim();
        var legacy = headers[HeaderNames[1]].ToString().Trim();
        conflictingKeys = standard.Length > 0 && legacy.Length > 0
            && !string.Equals(standard, legacy, StringComparison.Ordinal);
        key = standard.Length > 0 ? standard : legacy;
        return !conflictingKeys && key.Length > 0;
    }
}
