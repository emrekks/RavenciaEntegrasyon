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
    internal sealed record Sent(Guid JobId, Guid ConnectionId, Guid VariantId, DateTimeOffset CreatedAt, string Trigger, RefusedSendPolicy.Row Row);

    // A line these end with asks nothing of the owner: taken, or replaced by a newer send.
    private static readonly string[] Settled = [.. OpenJobFailures.TakenResults, PriceStockSendResults.Superseded];

    internal static IQueryable<Sent> Rows(IQueryable<PriceStockSendLog> logs) => logs.AsNoTracking()
        .Select(x => new Sent(x.JobId, x.ConnectionId, x.VariantId, x.CreatedAt, x.Trigger, new(x.Result, x.ErrorCode, x.ErrorMessage, x.Barcode, x.NewQuantity, x.NewSalePrice, x.NewListPrice)));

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

    // The differences a deep run its schedule started does not plan again (RefusedSendPolicy.RefusedBefore, as the hourly
    // check): without this it would send every known refusal every night. Only a listing whose stock the read saw, and one the
    // marketplace does not list, are held: where the stock is unknown the send might lower it, so it goes. The values
    // compared are those the plan would send now. A run the owner started sends everything.
    internal static async Task<HashSet<Guid>> HeldFromPlanAsync(AppDbContext db, FullStockReconcileRun run, NightlyDiffSelection selection, IReadOnlyList<NightlyReadRow> rows,
        FullStockReconcileRuns.Plan full, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!FullStockReconcileRuns.StartedBySchedule(run.Trigger, run.RequestedByUserId, run.RequestKey)) return [];
        var planned = full.Lines.ToDictionary(line => line.VariantId);
        var marketStock = rows.Where(row => row.Outcome != MarketplaceComparisonOutcomes.SecondListing).GroupBy(row => row.VariantId)
            .ToDictionary(group => group.Key, group => group.First().Cells.FirstOrDefault(cell => cell.Field == MarketplaceComparisonFields.Stock)?.Marketplace);
        var choices = selection.Choices.Where(choice => planned.ContainsKey(choice.VariantId)
            && (choice.Kind == NightlyReadKinds.Missing || choice.Kind == NightlyReadKinds.Different && marketStock.GetValueOrDefault(choice.VariantId) is not null)).ToList();
        if (choices.Count == 0) return [];
        var ids = choices.Select(choice => choice.VariantId).ToArray();
        var since = (now - RefusedSendPolicy.HoldFor).ToUniversalTime();
        var last = (await Rows(db.PriceStockSendLogs.Where(x => x.TenantId == run.TenantId && x.ConnectionId == run.ConnectionId && ids.Contains(x.VariantId) && x.CreatedAt >= since))
            .ToListAsync(cancellationToken)).GroupBy(x => x.VariantId).ToDictionary(group => group.Key, group => group.MaxBy(x => x.CreatedAt)!);
        return choices.Where(choice => last.TryGetValue(choice.VariantId, out var sent) && planned[choice.VariantId] is var line
                && RefusedSendPolicy.RefusedBefore(sent.Trigger, sent.Row, choice.StockDiff, choice.PriceDiff, line.Quantity, line.SalePrice, line.ListPrice)
                && !HourlyReconcilePolicy.LowersStock(line.Quantity, marketStock.GetValueOrDefault(choice.VariantId)))
            .Select(choice => choice.VariantId).ToHashSet();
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
