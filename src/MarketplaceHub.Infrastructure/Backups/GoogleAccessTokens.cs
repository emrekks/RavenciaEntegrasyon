using System.Collections.Concurrent;

namespace MarketplaceHub.Infrastructure.Backups;

// Google's access tokens as GoogleDriveApi hands them out. A caller keeps the token its run began with; when that one is about
// to end, a new one is taken from the same refresh token and used in its place, so a copy that takes longer than the token's
// hour goes on.
internal sealed class GoogleAccessTokens(TimeProvider timeProvider)
{
    // Longer than the slowest single request (the client's five-minute limit), so none outlives its token.
    internal static readonly TimeSpan RenewBefore = TimeSpan.FromMinutes(6);
    // No run uses a token this long after it was issued (OffsiteBackupCopier.RunTimeout).
    internal static readonly TimeSpan Forget = TimeSpan.FromHours(6);

    private readonly ConcurrentDictionary<string, Entry> entries = new(StringComparer.Ordinal);

    private sealed record Entry(GoogleOAuthClient Client, string RefreshToken, string Current, DateTimeOffset ExpiresAt, DateTimeOffset IssuedAt);

    public void Issued(string accessToken, GoogleOAuthClient client, string refreshToken, TimeSpan lifetime)
    {
        var now = timeProvider.GetUtcNow();
        foreach (var old in entries.Where(entry => now - entry.Value.IssuedAt > Forget).ToList()) entries.TryRemove(old);
        entries[accessToken] = new Entry(client, refreshToken, accessToken, now + lifetime, now);
    }

    public async Task<string> CurrentAsync(string issued, Func<GoogleOAuthClient, string, CancellationToken, Task<(string AccessToken, TimeSpan Lifetime)>> renew, CancellationToken cancellationToken)
    {
        if (!entries.TryGetValue(issued, out var entry)) return issued;
        if (timeProvider.GetUtcNow() < entry.ExpiresAt - RenewBefore) return entry.Current;
        var (renewed, lifetime) = await renew(entry.Client, entry.RefreshToken, cancellationToken);
        entries[issued] = entry with { Current = renewed, ExpiresAt = timeProvider.GetUtcNow() + lifetime };
        return renewed;
    }
}
