using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Whether a price/stock job that succeeded under a values key still stands for a new send of the same values
// (PriceInventoryOutboxPolicy.SucceededSendStillStands), read from the send log: when the job's request went (its first row;
// its creation when it has none) and the rows of other jobs for the new send's offers since then. Used where a values key
// is reused: the automatic send (PriceStockService.QueueAutomaticPushAsync) and the panel's sends (JobEnqueuer).
internal static class PriceInventorySucceededHolder
{
    // automaticNow: the automatic send's time (null for the owner's own send), for the one-hour wait of a part the job never sent.
    public static async Task<bool> StillStandsAsync(AppDbContext db, IntegrationJob job, IReadOnlyList<PriceInventoryPushLine> lines, CancellationToken cancellationToken, DateTimeOffset? automaticNow = null)
    {
        if (job.Status != JobStatus.Succeeded || lines.Count == 0) return true;
        if (await LeftAPriceUnsentAsync(db, job, lines, cancellationToken)) return false;
        var wentAt = await db.PriceStockSendLogs.AsNoTracking().Where(x => x.TenantId == job.TenantId && x.JobId == job.Id)
            .MinAsync(x => (DateTimeOffset?)x.CreatedAt, cancellationToken) ?? job.CreatedAt;
        var variantIds = lines.Select(line => line.VariantId).Distinct().ToArray();
        var offerIds = lines.Select(line => line.OfferId).Distinct().ToArray();
        var rows = await db.PriceStockSendLogs.AsNoTracking()
            .Where(x => x.TenantId == job.TenantId && variantIds.Contains(x.VariantId) && offerIds.Contains(x.OfferId) && x.JobId != job.Id && x.CreatedAt > wentAt)
            .Select(x => new PriceInventoryOutboxPolicy.OtherSendRow(x.OfferId, x.Barcode, x.CreatedAt, x.NewQuantity != null, x.NewSalePrice != null || x.NewListPrice != null, x.Result))
            .ToListAsync(cancellationToken);
        // The job's own lines it never got through (a send cut off part-way, PRICE_INVENTORY_LINES_NOT_SENT).
        var ownUnsent = (await db.PriceStockSendLogs.AsNoTracking()
                .Where(x => x.TenantId == job.TenantId && x.JobId == job.Id && offerIds.Contains(x.OfferId) && x.Result == PriceStockSendResults.Failed
                    && (x.ErrorCode == PriceStockService.NotSentRowCode || x.ErrorCode == PriceStockService.PriceOnlyAppliedCode))
                .Select(x => new { x.OfferId, x.Barcode, x.ErrorCode })
                .ToListAsync(cancellationToken))
            .Select(x => new PriceInventoryOutboxPolicy.OwnUnsentRow(x.OfferId, x.Barcode, QuantityUnsent: true, PriceUnsent: x.ErrorCode == PriceStockService.NotSentRowCode));
        return PriceInventoryOutboxPolicy.SucceededSendStillStands(wentAt, rows, lines, ownUnsent, job.CompletedAt, automaticNow);
    }

    // Whether the job left out a price the new lines carry and no send ever carried (PriceInventoryOutboxPolicy.LeftAPriceUnsent).
    private static async Task<bool> LeftAPriceUnsentAsync(AppDbContext db, IntegrationJob job, IReadOnlyList<PriceInventoryPushLine> lines, CancellationToken cancellationToken)
    {
        var held = LinesOf(job.PayloadJson);
        if (!PriceInventoryOutboxPolicy.LeftAPriceUnsent(held, [], lines)) return false;
        var offerIds = lines.Where(line => !line.PriceOmitted).Select(line => line.OfferId).Distinct().ToArray();
        var sent = await db.PriceStockSendLogs.AsNoTracking()
            .Where(x => x.TenantId == job.TenantId && offerIds.Contains(x.OfferId) && x.NewSalePrice != null)
            .Select(x => new PriceInventoryOutboxPolicy.SentPriceRow(x.OfferId, x.Barcode, x.NewSalePrice!.Value, x.NewListPrice))
            .Distinct().ToListAsync(cancellationToken);
        return PriceInventoryOutboxPolicy.LeftAPriceUnsent(held, sent, lines);
    }

    // The lines of a price/stock job payload (none when it cannot be read: the job then stands as before).
    public static IReadOnlyList<PriceInventoryPushLine> LinesOf(string payloadJson)
    {
        try { return JsonSerializer.Deserialize<PriceInventoryJobPayload>(payloadJson, JsonOptions)?.Lines ?? []; }
        catch (JsonException) { return []; }
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };
}
