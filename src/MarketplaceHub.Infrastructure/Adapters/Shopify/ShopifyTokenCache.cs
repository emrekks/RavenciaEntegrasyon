namespace MarketplaceHub.Infrastructure.Adapters.Shopify;

// Access tokens of the Shopify connections saved with a Client ID and Client Secret. Shared by every request and job of the process (a
// singleton; the authentication handler itself is scoped) and keyed by the credential, so a rotated credential never
// reuses the old token. A token is fresh until a minute before it expires; concurrent callers of one credential wait for
// a single token request (ADAPTOR-DIGER-2); a failed request is not kept. The clock is injected (ADAPTOR-DIGER-2 step 4):
// both the expiry of a new token and the freshness check run on it.
public sealed class ShopifyTokenCache(TimeProvider timeProvider)
{
    internal static readonly TimeSpan RenewBefore = TimeSpan.FromMinutes(1);

    private readonly SingleFlightTokenCache<(Guid ConnectionId, Guid CredentialId), CachedToken> tokens =
        new(timeProvider, (cached, now) => cached.ExpiresAt - RenewBefore > now);

    // issue answers Shopify's token and the lifetime it gave (expires_in); the expiry is counted from the moment the
    // answer arrived. issuedSince: a token older than the connection's last test is asked for again. A token carries the
    // permissions the app had when it was issued, and the seller tests after granting one that was missing; every copy of the
    // API and the worker holds its own tokens, so each of them reads the moment from the connection. A moment still ahead of this
    // clock is ignored: no token could satisfy it.
    internal async Task<CachedToken?> GetAsync((Guid ConnectionId, Guid CredentialId) key, Func<CancellationToken, Task<IssuedToken?>> issue, CancellationToken cancellationToken, DateTimeOffset? issuedSince = null)
    {
        var token = await CachedAsync();
        if (token is null || issuedSince is null || token.IssuedAt >= issuedSince || issuedSince > timeProvider.GetUtcNow()) return token;
        tokens.ForgetWhere(held => held == key);
        return await CachedAsync();

        Task<CachedToken?> CachedAsync() => tokens.GetAsync(
            key,
            async cancellation => await issue(cancellation) is { } issued ? CachedToken.From(issued, timeProvider.GetUtcNow()) : null,
            (cached, _) => cached,
            cached => (CachedToken?)cached,
            cancellationToken);
    }

    // Drops the cached tokens of a connection after Shopify refused one (401).
    internal void Forget(Guid connectionId) => tokens.ForgetWhere(key => key.ConnectionId == connectionId);

    internal sealed record IssuedToken(string Token, TimeSpan Lifetime)
    {
        public override string ToString() => $"IssuedToken {{ Lifetime = {Lifetime} }}";
    }

    internal sealed record CachedToken(string Token, DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt)
    {
        public static CachedToken From(IssuedToken issued, DateTimeOffset now) => new(issued.Token, now, now + issued.Lifetime);
        public override string ToString() => $"CachedToken {{ ExpiresAt = {ExpiresAt:O} }}";
    }
}
