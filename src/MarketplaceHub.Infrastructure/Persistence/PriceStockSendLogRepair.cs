using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Shopify;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Settles the send log rows a price/stock poll left at "Gönderildi · Yanıt Bekleniyor" (SUBMITTED) although their job is over.
// It writes nothing but those rows and sends nothing: a row is settled only to what data the job already stored proves, and
// when nothing proves it, to UNKNOWN with a truthful message, never to APPLIED by guess. A row whose job still runs (pending,
// leased, waiting for a retry) is left alone: its own poll settles it. Idempotent: only SUBMITTED rows are read.
//
// Proof, in this order, for a row of a finished job (PRICE_INVENTORY_SYNC):
//  1. The request answer the job stored. Shopify answers a send at once and its operation id carries every line's result
//     (ShopifyHttpClient.DecodeCompletedLines), so the line named by the row's barcode is read exactly as the poll reads it
//     (taken: APPLIED; not sent or half sent: FAILED; refused: REJECTED; not named: UNKNOWN). Only for a row written by that very
//     request (the row's request key is the key of the job's operation id).
//  2. For an answer that is not stored (the other marketplaces poll theirs): the job SUCCEEDED, the row belongs to the job's
//     request, and the offer's confirmed values are exactly this send's: LastSentAt equals the job's SubmittedAt (the poll writes
//     it from there, so a later send never matches), LastSentCode is the row's barcode and every value the row carried equals the
//     offer's LastSent value: APPLIED.
//  3. A job that ended BLOCKED with PRICE_INVENTORY_REJECTED (the marketplace refused the whole request): REJECTED.
//  4. Anything else (the job's answer is not stored, it ended in manual review, died, was cancelled, was purged for a day):
//     UNKNOWN, code and message saying the result record was not completed.
internal static class PriceStockSendLogRepair
{
    public const int BatchSize = 200;
    // A finished job's own last save settles its rows; the repair waits this long after the job's end before it looks.
    public static readonly TimeSpan JobGrace = TimeSpan.FromMinutes(10);
    // A row whose job is gone (finished jobs are purged sooner than the log) is settled after this long.
    public static readonly TimeSpan GoneJobAfter = TimeSpan.FromHours(24);
    public const string UnrecordedCode = PriceStockSendResults.UnrecordedCode;
    public const string RepairedNote = "Sonuç, işin kayıtlı yanıtından sonradan tamamlandı.";
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    // Rows settled per result. Reads at most maximumBatches x BatchSize open rows older than the grace, oldest first.
    public static async Task<IReadOnlyDictionary<string, int>> RunAsync(AppDbContext db, DateTimeOffset now, int maximumBatches, CancellationToken cancellationToken)
    {
        var settled = new Dictionary<string, int>(StringComparer.Ordinal);
        var cutoff = now.ToUniversalTime() - JobGrace;
        DateTimeOffset? afterAt = null; Guid afterId = Guid.Empty;
        for (var batch = 0; batch < maximumBatches; batch++)
        {
            var query = db.PriceStockSendLogs.AcrossTenants("PriceStockSendLog@PriceStockSendLogRepair.RunAsync").Where(x => x.Result == PriceStockSendResults.Submitted && x.CreatedAt <= cutoff);
            if (afterAt is { } at) query = query.Where(x => x.CreatedAt > at || x.CreatedAt == at && x.Id.CompareTo(afterId) > 0);
            var rows = await query.OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).Take(BatchSize).ToListAsync(cancellationToken);
            if (rows.Count == 0) break;
            afterAt = rows[^1].CreatedAt; afterId = rows[^1].Id;
            // The jobs and offers are read on the rows' tenants as well as their ids (ARC-011); both are keyed by (TenantId, Id) and
            // looked up by the row's own tenant, so the answer is the same.
            var tenantIds = rows.Select(x => x.TenantId).Distinct().ToArray();
            var jobIds = rows.Select(x => x.JobId).Distinct().ToArray();
            var jobs = (await db.IntegrationJobs.AcrossTenants("IntegrationJob@PriceStockSendLogRepair.RunAsync").AsNoTracking()
                    .Where(x => tenantIds.Contains(x.TenantId) && jobIds.Contains(x.Id) && x.JobType == MarketplaceJobTypes.PriceInventorySync)
                    .Select(x => new JobFacts(x.Id, x.TenantId, x.Status, x.CompletedAt, x.CreatedAt, x.LastErrorCode, x.PayloadJson))
                    .ToListAsync(cancellationToken))
                .ToDictionary(x => (x.TenantId, x.Id));
            var offerIds = rows.Select(x => x.OfferId).Distinct().ToArray();
            var offers = (await db.ChannelOffers.AcrossTenants("ChannelOffer@PriceStockSendLogRepair.RunAsync").AsNoTracking()
                    .Where(x => tenantIds.Contains(x.TenantId) && offerIds.Contains(x.Id))
                    .Select(x => new OfferFacts(x.Id, x.TenantId, x.LastSentCode, x.LastSentQuantity, x.LastSentSalePrice, x.LastSentListPrice, x.LastSentAt))
                    .ToListAsync(cancellationToken))
                .ToDictionary(x => (x.TenantId, x.Id));
            var changed = 0;
            foreach (var row in rows)
            {
                var decision = Decide(row, jobs.GetValueOrDefault((row.TenantId, row.JobId)), offers.GetValueOrDefault((row.TenantId, row.OfferId)), now);
                if (decision is null) continue;
                PriceStockSendLogPolicy.Settle(row, decision.Result, decision.Code, decision.Message, now);
                settled[decision.Result] = settled.GetValueOrDefault(decision.Result) + 1;
                changed++;
            }
            if (changed > 0) await db.SaveChangesAsync(cancellationToken);
            db.ChangeTracker.Clear();
            if (rows.Count < BatchSize) break;
        }
        return settled;
    }

    internal sealed record JobFacts(Guid Id, Guid TenantId, JobStatus Status, DateTimeOffset? CompletedAt, DateTimeOffset CreatedAt, string? LastErrorCode, string PayloadJson);
    internal sealed record OfferFacts(Guid Id, Guid TenantId, string? Code, decimal? Quantity, decimal? SalePrice, decimal? ListPrice, DateTimeOffset? SentAt);
    internal sealed record Decision(string Result, string? Code, string? Message);

    // What the stored data proves for one open row; null leaves it open.
    internal static Decision? Decide(PriceStockSendLog row, JobFacts? job, OfferFacts? offer, DateTimeOffset now)
    {
        if (job is null) return row.CreatedAt <= now - GoneJobAfter ? Unrecorded("İş kaydı silinmiş") : null;
        if (job.Status is JobStatus.Pending or JobStatus.Leased or JobStatus.RetryScheduled) return null;
        if ((job.CompletedAt ?? job.CreatedAt) > now - JobGrace) return null;
        PriceInventoryJobPayload? payload;
        try { payload = JsonSerializer.Deserialize<PriceInventoryJobPayload>(job.PayloadJson, JsonOptions); }
        catch (JsonException) { payload = null; }
        var ownRequest = payload is not null && row.ExternalRequestId is { Length: > 0 } key
            && (key == PriceStockSendLogPolicy.RequestKey(payload.ExternalOperationId) || key == PriceStockSendLogPolicy.LegacyRequestKey(payload.ExternalOperationId));
        if (payload is null || !ownRequest) return Unrecorded($"İş {job.Status} ile bitti, bu satırın isteğinin yanıtı kayıtlı değil");

        if (ShopifyHttpClient.DecodeCompletedLines(payload.ExternalOperationId) is { } answer)
            return FromAnswer(row, answer);

        if (job.Status == JobStatus.Succeeded && offer is not null && payload.SubmittedAt is { } submitted
            && string.Equals(offer.Code, row.Barcode, StringComparison.Ordinal)
            && offer.SentAt is { } sentAt && (sentAt - submitted).Duration() <= TimeSpan.FromMilliseconds(1)
            && Same(row.NewQuantity, offer.Quantity) && Same(row.NewSalePrice, offer.SalePrice) && Same(row.NewListPrice, offer.ListPrice))
            return new(PriceStockSendResults.Applied, null, RepairedNote);

        if (job.Status == JobStatus.Blocked && string.Equals(job.LastErrorCode, "PRICE_INVENTORY_REJECTED", StringComparison.Ordinal))
            return new(PriceStockSendResults.Rejected, job.LastErrorCode, "Pazar yeri isteği tamamen reddetti; sonuç işin kayıtlı durumundan tamamlandı.");
        return Unrecorded($"İş {job.Status} ile bitti, pazar yeri yanıtı işte saklı değil");
    }

    // A value the row carried (null: left out of the request) against the offer's confirmed one.
    private static bool Same(decimal? carried, decimal? confirmed) => carried is null || carried == confirmed;

    private static Decision Unrecorded(string why) => new(PriceStockSendResults.Unknown, UnrecordedCode, $"Sonuç kaydı tamamlanamadı; {why}. Pazar yeri bu değerleri almış olabilir veya almamış olabilir.");

    // The poll's own reading of one line of a stored answer (PriceStockService.RecordPriceInventory).
    private static Decision FromAnswer(PriceStockSendLog row, IReadOnlyList<RemoteOperationLine> answer)
    {
        var line = answer.Where(x => string.Equals(x.ExternalKey?.Trim(), row.Barcode, StringComparison.OrdinalIgnoreCase)).LastOrDefault();
        if (line is null) return new(PriceStockSendResults.Unknown, "PRICE_INVENTORY_LINE_UNCONFIRMED", $"Pazar yeri fiyat-stok sonucu {row.Barcode} için satır vermedi; sonuç belirsiz, gönderilmiş sayılmadı.");
        if (line.Retryable && string.Equals(line.Status, PriceStockService.NotSentLineStatus, StringComparison.Ordinal))
            return new(PriceStockSendResults.Failed, "PRICE_INVENTORY_NOT_SENT", "Gönderim yarıda kesildi; bu satır pazaryerine gönderilmedi, aynı değerler sonraki gönderimde yeniden gidecek.");
        if (string.Equals(line.ErrorCode, PriceStockService.PriceOnlyAppliedCode, StringComparison.Ordinal))
            return new(PriceStockSendResults.Failed, PriceStockService.PriceOnlyAppliedCode, "Fiyat yazıldı, stok gönderilmedi; stok sonraki gönderimde yeniden gidecek.");
        if (string.Equals(line.ErrorCode, PriceStockService.StockOnlyAppliedCode, StringComparison.Ordinal))
            return new(PriceStockSendResults.Failed, PriceStockService.StockOnlyAppliedCode, $"Stok yazıldı, fiyat reddedildi: {line.Status}. Fiyat sonraki gönderimde yeniden denenecek.");
        if (string.Equals(line.ErrorCode, PriceStockService.StockRefusedPriceWrittenCode, StringComparison.Ordinal))
            return new(PriceStockSendResults.Rejected, PriceStockService.StockRefusedPriceWrittenCode, PriceStockService.StockRefusedPriceWrittenText(line.Status));
        if (line.Succeeded) return new(PriceStockSendResults.Applied, null, RepairedNote);
        return new(PriceStockSendResults.Rejected, ProductJobService.SafeCode(line.ErrorCode) ?? "PRICE_INVENTORY_LINE_REJECTED",
            $"Pazar yeri fiyat-stok satırını reddetti{(line.Status is { Length: > 0 } status ? " — " + status : "")}.");
    }
}
