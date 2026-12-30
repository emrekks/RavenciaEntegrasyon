using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MarketplaceHub.Infrastructure.Adapters.Hepsiburada;

// What every process has to know of the one address the Hepsiburada catalog requests leave from (tenant plan 5.2): whether the installation's
// own workspace asked lately, and whether Hepsiburada refused the address lately. Both are told by a mark in the limiter's own per-minute
// counts (a bucket nobody waits for) and read back at most every ten seconds in a process. Off (Hepsiburada:CatalogSharing): nothing is marked,
// nothing is read, and every share stays what it was.
public class HepsiburadaAddress(IServiceScopeFactory scopes, IOptions<HepsiburadaOptions> options, TimeProvider timeProvider, ILogger<HepsiburadaAddress>? logger = null)
{
    internal const string OwnAskedKey = $"hepsiburada:host:{HepsiburadaRateLimitHandler.CatalogBucket}";
    internal const string RefusedKey = $"hepsiburada:refused:{HepsiburadaRateLimitHandler.CatalogBucket}";
    // The share is lent only after the installation's own workspace was quiet this long, and taken back within KeptFor of its next request.
    internal static readonly TimeSpan QuietAfter = TimeSpan.FromMinutes(3);
    // A refusal holds everybody's jobs of that kind for a while already (PlatformBlocks); this long after it the address asks at half its pace.
    internal static readonly TimeSpan SlowFor = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan KeptFor = TimeSpan.FromSeconds(10);
    // Until the first reading succeeds nothing is lent.
    private volatile Known known = new(new(OwnAsks: true, Slowed: false), null);

    public readonly record struct State(bool OwnAsks, bool Slowed);

    private sealed record Known(State State, long? ReadAt);

    public bool Shares { get; } = HepsiburadaOptions.SharesCatalog(options.Value.CatalogSharing);

    // A reading that fails or takes long stops no request: what was known last goes on.
    internal async ValueTask<State> StateAsync(CancellationToken cancellationToken)
    {
        if (!Shares) return new(OwnAsks: true, Slowed: false);
        var now = known;
        if (now.ReadAt is { } at && timeProvider.GetElapsedTime(at) < KeptFor) return now.State;
        var readAt = timeProvider.GetTimestamp();
        var (read, state) = await SideRead.TryAsync("The state of the Hepsiburada address", ReadAsync, logger, cancellationToken);
        known = new(read ? state : now.State, readAt);
        return known.State;
    }

    internal virtual async Task<State> ReadAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var marks = await db.Database.SqlQuery<string>($"""
            SELECT DISTINCT "Key" AS "Value" FROM integration.rate_limit_usage
            WHERE "Key" = {OwnAskedKey} AND "Minute" >= clock_timestamp() - {QuietAfter} OR "Key" = {RefusedKey} AND "Minute" >= clock_timestamp() - {SlowFor}
            """).ToListAsync(cancellationToken);
        return new(marks.Contains(OwnAskedKey), marks.Contains(RefusedKey));
    }
}
