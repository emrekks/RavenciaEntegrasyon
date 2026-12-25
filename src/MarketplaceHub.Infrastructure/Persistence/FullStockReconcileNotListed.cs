using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Owner, 25 Dec 2026 ("Göndermesin, Bildirsin"): a variant the marketplace's list does not hold gets no stock and no price from
// the night's SHADOW or DIFF run, and the owner is told once per set. Only what two trusted nights in a row did not list counts;
// a first miss is sent as before. PTT AVM takes a product whole, so there the variant is only told. Only the night: an hourly
// cycle never sent an unlisted variant, a FULL run reads no list, and the event sends keep their own rules. A read that failed,
// was cut, came incomplete, moved under the read (ListShifts) or found almost nothing never gets here: the run falls back, or the
// variant is an unknown.
internal static class FullStockReconcileNotListed
{
    // How far back the connection's trusted reads are compared with tonight's.
    private static readonly TimeSpan ReadsBack = TimeSpan.FromDays(7);

    // The night before is a read at least this much older: two runs started one after the other are one look at the list.
    private static readonly TimeSpan NightApart = TimeSpan.FromHours(12);

    // A listing the panel itself knows to be on its way, in review or refused is not in an approved list: not seeing it says
    // nothing. LIVE and UNKNOWN (an imported listing nothing is known of) are the only states without such a wait.
    private static readonly string[] SettledListings = ["LIVE", ImportedListingProfiles.UnknownState];

    // Each variant the read did not list, judged: unknown (a list that may be short, a listing in review or refused), missing for
    // the first time, or missing in two trusted nights in a row.
    internal static async Task<NightlyDiffSelection> JudgeAsync(AppDbContext db, FullStockReconcileRun run, NightlyDiffSelection selection, int listingsRead, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var missing = selection.Of(NightlyReadKinds.Missing);
        if (missing.Count == 0) return selection;
        if (await MayBeShortAsync(db, run, listingsRead, now, cancellationToken)) return selection.JudgeMissing(_ => (NightlyReadKinds.UnreadableSent, NightlySummaryText.ShortListNote));
        var waiting = (await (from listing in db.ChannelListingVariants.AsNoTracking()
                              join profile in db.ChannelListingProfiles.AsNoTracking() on new { listing.TenantId, Id = listing.ProfileId } equals new { profile.TenantId, profile.Id }
                              where listing.TenantId == run.TenantId && profile.ConnectionId == run.ConnectionId && missing.Contains(listing.VariantId) && !SettledListings.Contains(listing.ActualStatus)
                              select listing.VariantId).ToListAsync(cancellationToken)).ToHashSet();
        var before = await MissedBeforeAsync(db, run, cancellationToken);
        return selection.JudgeMissing(variant => waiting.Contains(variant) ? (NightlyReadKinds.UnreadableSent, NightlySummaryText.WaitingListingNote)
            : before.Contains(variant) ? (NightlyReadKinds.MissingConfirmed, NightlySummaryText.NotListedNote)
            : (NightlyReadKinds.MissingFirst, NightlySummaryText.FirstMissNote));
    }

    // The variants the night before did not list either, and no run between then and now listed. A night before that could not
    // tell (its read failed or was not trusted) wrote no such line, so the count starts again.
    private static async Task<HashSet<Guid>> MissedBeforeAsync(AppDbContext db, FullStockReconcileRun run, CancellationToken cancellationToken)
    {
        var night = run.CreatedAt - NightApart;
        var reads = db.FullStockReconcileRuns.AsNoTracking()
            .Where(x => x.TenantId == run.TenantId && x.ConnectionId == run.ConnectionId && x.Id != run.Id && x.Cycle == null && x.ReadComparisonRunId != null && x.CreatedAt <= run.CreatedAt);
        var previous = await reads.Where(x => x.CreatedAt <= night).OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).Select(x => (Guid?)x.Id).FirstOrDefaultAsync(cancellationToken);
        if (previous is not { } before) return [];
        var missed = (await Lines(db, run.TenantId, before, NightlyReadKinds.MissingFirst, NightlyReadKinds.MissingConfirmed).ToListAsync(cancellationToken)).ToHashSet();
        foreach (var between in await reads.Where(x => x.CreatedAt > night).Select(x => x.Id).ToListAsync(cancellationToken))
            missed.IntersectWith(await Lines(db, run.TenantId, between, NightlyReadKinds.MissingFirst, NightlyReadKinds.MissingConfirmed).ToListAsync(cancellationToken));
        return missed;
    }

    // A page answered empty ends a read early without an error: fewer listings than the largest trusted read of the last week
    // (the hourly rule, HourlyReconcilePolicy.ListingsDropped) proves no absence. The largest, not the last: a short night is no
    // measure for the next one.
    private static async Task<bool> MayBeShortAsync(AppDbContext db, FullStockReconcileRun run, int listingsRead, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var since = (now - ReadsBack).ToUniversalTime();
        var largest = await db.FullStockReconcileRuns.AsNoTracking()
            .Where(x => x.TenantId == run.TenantId && x.ConnectionId == run.ConnectionId && x.Id != run.Id && x.ListingsRead != null && x.Breaker == null && x.CreatedAt >= since)
            .MaxAsync(x => x.ListingsRead, cancellationToken);
        return HourlyReconcilePolicy.ListingsDropped(listingsRead, largest);
    }

    // One bell notice while the set stays the same: nothing when the connection's last nightly run that found such variants found
    // the same ones (its lines; a night in between that could not tell, or found all of them, changes nothing). Another set has
    // its own key; a set that comes back after another one reopens its notice.
    internal static async Task NotifyAsync(AppDbContext db, FullStockReconcileRun run, PlatformConnection connection, IReadOnlyList<Guid> absent, bool withheld, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (absent.Count == 0) return;
        var previous = await db.FullStockReconcileRuns.AsNoTracking()
            .Where(x => x.TenantId == run.TenantId && x.ConnectionId == run.ConnectionId && x.Id != run.Id && x.Cycle == null
                && db.FullStockReconcileLines.Any(line => line.TenantId == x.TenantId && line.RunId == x.Id && line.ReadOutcome == NightlyReadKinds.MissingConfirmed))
            .OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).Select(x => (Guid?)x.Id).FirstOrDefaultAsync(cancellationToken);
        if (previous is { } before && (await Lines(db, run.TenantId, before, NightlyReadKinds.MissingConfirmed).ToListAsync(cancellationToken)).ToHashSet().SetEquals(absent)) return;
        await FullStockReconcileRuns.NotifyAsync(db, run, connection, FullStockReconcilePolicy.HeldSetKey(run.ConnectionId, FullStockReconcilePolicy.NotListedKeyKind, absent),
            PanelNotificationSeverities.Warning, FullStockReconcilePolicy.NotListedTitle, FullStockReconcilePolicy.NotListedMessage(connection.DisplayName, absent.Count, withheld), now,
            cancellationToken, ServerNotices.Repeat.Reopen);
    }

    private static IQueryable<Guid> Lines(AppDbContext db, Guid tenantId, Guid runId, params string[] kinds) =>
        db.FullStockReconcileLines.AsNoTracking().Where(x => x.TenantId == tenantId && x.RunId == runId && kinds.Contains(x.ReadOutcome!)).Select(x => x.VariantId);
}
