using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Owner, 25 Dec 2026 ("Göndermesin, Bildirsin"): a variant the marketplace's complete list does not hold gets no stock and no price
// from the night's SHADOW or DIFF run, and the owner is told once per set. Only the night: an hourly cycle never sent an unlisted
// variant, a FULL run reads no list, and the event sends keep their own rules. A read that failed, was cut, moved under the read
// (ListShifts) or found almost nothing never gets here: the run falls back, or the variant is an unknown.
internal static class FullStockReconcileNotListed
{
    // How far back the connection's trusted reads are compared with tonight's.
    private static readonly TimeSpan ReadsBack = TimeSpan.FromDays(7);

    // A page answered empty ends a read early without an error: fewer listings than the largest trusted read of the last week
    // (the hourly rule, HourlyReconcilePolicy.ListingsDropped) proves no absence. The largest, not the last: a short night is no
    // measure for the next one.
    internal static async Task<bool> MayBeShortAsync(AppDbContext db, FullStockReconcileRun run, int listingsRead, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var since = (now - ReadsBack).ToUniversalTime();
        var largest = await db.FullStockReconcileRuns.AsNoTracking()
            .Where(x => x.TenantId == run.TenantId && x.ConnectionId == run.ConnectionId && x.Id != run.Id && x.ListingsRead != null && x.Breaker == null && x.CreatedAt >= since)
            .MaxAsync(x => x.ListingsRead, cancellationToken);
        return HourlyReconcilePolicy.ListingsDropped(listingsRead, largest);
    }

    // The run's unlisted variants for its PTT AVM batches: a PTT AVM product goes whole, so its request has to leave them out by
    // name. Null where a batch carries exactly the variants planned.
    internal static async Task<IReadOnlyList<Guid>?> OfRunAsync(AppDbContext db, FullStockReconcileRun run, string platformCode, CancellationToken cancellationToken)
    {
        if (run.Mode == FullStockReconcileModes.Full || !FullStockReconcileRuns.IsPttAvm(platformCode)) return null;
        var variants = await Lines(db, run.TenantId, run.Id).OrderBy(id => id).ToListAsync(cancellationToken);
        return variants.Count == 0 ? null : variants;
    }

    // One bell notice while the set stays the same: nothing when the connection's last nightly run that withheld variants withheld
    // the same ones (its lines; a night in between that could not tell, or found all of them, changes nothing). Another set has
    // its own key; a set that comes back after another one reopens its notice.
    internal static async Task NotifyAsync(AppDbContext db, FullStockReconcileRun run, PlatformConnection connection, IReadOnlyList<Guid> notListed, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (notListed.Count == 0) return;
        var previous = await db.FullStockReconcileRuns.AsNoTracking()
            .Where(x => x.TenantId == run.TenantId && x.ConnectionId == run.ConnectionId && x.Id != run.Id && x.Cycle == null
                && db.FullStockReconcileLines.Any(line => line.TenantId == x.TenantId && line.RunId == x.Id && line.Outcome == NightlyReconcileOutcomes.NotSentNotListed))
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).Select(x => (Guid?)x.Id).FirstOrDefaultAsync(cancellationToken);
        if (previous is { } before && (await Lines(db, run.TenantId, before).ToListAsync(cancellationToken)).ToHashSet().SetEquals(notListed)) return;
        await FullStockReconcileRuns.NotifyAsync(db, run, connection, FullStockReconcilePolicy.HeldSetKey(run.ConnectionId, FullStockReconcilePolicy.NotListedKeyKind, notListed),
            PanelNotificationSeverities.Warning, FullStockReconcilePolicy.NotListedTitle, FullStockReconcilePolicy.NotListedMessage(connection.DisplayName, notListed.Count), now, cancellationToken, ServerNotices.Repeat.Reopen);
    }

    private static IQueryable<Guid> Lines(AppDbContext db, Guid tenantId, Guid runId) =>
        db.FullStockReconcileLines.AsNoTracking().Where(x => x.TenantId == tenantId && x.RunId == runId && x.Outcome == NightlyReconcileOutcomes.NotSentNotListed).Select(x => x.VariantId);
}
