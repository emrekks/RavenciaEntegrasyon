using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Refusals the owner was already told about (22 Dec 2026): a stock decrease is sent again every hour, refused or not, and the
// nightly run sends its refused lines again. A send refused as its variant's last send was (RefusedSendPolicy.Repeats: the
// same code, values and reason) is no news: it pauses no run, rings no bell and undoes no "Görüldü"; the problem record of the
// refused sends stays open and counts it. Read from the send log, so nothing is stored for it.
internal static class KnownRefusals
{
    internal sealed record Sent(Guid JobId, Guid ConnectionId, Guid VariantId, DateTimeOffset CreatedAt, RefusedSendPolicy.Row Row);

    // A line these end with asks nothing of the owner: taken, or replaced by a newer send.
    private static readonly string[] Settled = [.. OpenJobFailures.TakenResults, PriceStockSendResults.Superseded];

    internal static IQueryable<Sent> Rows(IQueryable<PriceStockSendLog> logs) => logs.AsNoTracking()
        .Select(x => new Sent(x.JobId, x.ConnectionId, x.VariantId, x.CreatedAt, new(x.Result, x.ErrorCode, x.ErrorMessage, x.Barcode, x.NewQuantity, x.NewSalePrice, x.NewListPrice)));

    // The rows that repeat their variant's last send of another job before them (any send of the connection: one taken or
    // unclear in between makes the refusal new again).
    internal static async Task<List<Sent>> RepeatsAsync(AppDbContext db, Guid tenantId, IReadOnlyCollection<Sent> rows, CancellationToken cancellationToken)
    {
        var refused = rows.Where(x => RefusedSendPolicy.IsExplicit(x.Row.Result, x.Row.ErrorCode, x.Row.ErrorMessage)).ToList();
        if (refused.Count == 0) return [];
        var (variants, connections) = (refused.Select(x => x.VariantId).Distinct().ToArray(), refused.Select(x => x.ConnectionId).Distinct().ToArray());
        var (from, until) = ((refused.Min(x => x.CreatedAt) - RefusedSendPolicy.RepeatLookback).ToUniversalTime(), refused.Max(x => x.CreatedAt).ToUniversalTime());
        var history = (await Rows(db.PriceStockSendLogs.Where(x => x.TenantId == tenantId && connections.Contains(x.ConnectionId) && variants.Contains(x.VariantId) && x.CreatedAt >= from && x.CreatedAt <= until))
            .ToListAsync(cancellationToken)).ToLookup(x => (x.ConnectionId, x.VariantId));
        return refused.Where(row => RefusedSendPolicy.Repeats(row.Row, history[(row.ConnectionId, row.VariantId)]
            .Where(x => x.JobId != row.JobId && x.CreatedAt <= row.CreatedAt && x.CreatedAt >= row.CreatedAt - RefusedSendPolicy.RepeatLookback).MaxBy(x => x.CreatedAt)?.Row)).ToList();
    }

    // Whether every one of these variants was left out by known refusals alone: a variant without a row, or with one row that
    // says anything else, is news. The first send of a run that sends a line twice is judged too.
    internal static async Task<bool> OnlyRepeatsAsync(AppDbContext db, FullStockReconcileRun run, IReadOnlySet<Guid> variants, CancellationToken cancellationToken)
    {
        var since = run.CreatedAt.ToUniversalTime();
        var ids = variants.ToArray();
        var rows = await Rows(db.PriceStockSendLogs.Where(x => x.TenantId == run.TenantId && x.ConnectionId == run.ConnectionId && x.Trigger == PriceStockSendTriggers.FullReconcile
            && x.CreatedAt >= since && ids.Contains(x.VariantId))).ToListAsync(cancellationToken);
        return variants.IsSubsetOf(rows.Select(x => x.VariantId)) && (await RepeatsAsync(db, run.TenantId, rows, cancellationToken)).Count == rows.Count;
    }

    // The refused price/stock jobs among these whose every open line is a known refusal.
    internal static async Task<HashSet<Guid>> JobsAsync(AppDbContext db, Guid tenantId, IReadOnlyCollection<(Guid Id, string JobType, string? Code)> jobs, CancellationToken cancellationToken)
    {
        var ids = jobs.Where(x => x.JobType == MarketplaceJobTypes.PriceInventorySync && PriceInventoryOutboxPolicy.RefusedValues(x.Code)).Select(x => x.Id).ToArray();
        if (ids.Length == 0) return [];
        var rows = await Rows(db.PriceStockSendLogs.Where(x => x.TenantId == tenantId && ids.Contains(x.JobId) && !Settled.Contains(x.Result))).ToListAsync(cancellationToken);
        var repeats = (await RepeatsAsync(db, tenantId, rows, cancellationToken)).CountBy(x => x.JobId).ToDictionary();
        return rows.CountBy(x => x.JobId).Where(x => repeats.GetValueOrDefault(x.Key) == x.Value).Select(x => x.Key).ToHashSet();
    }
}
