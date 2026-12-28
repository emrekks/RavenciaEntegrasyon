using System.Globalization;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// ARC-020 (owner's rule of 2 Dec 2026: an old error drops once a later run of the same resource succeeded). A price/stock send
// that ended blocked or dead stayed "Hata" in İşlem Takibi for good although later sends of the panel's values went through
// (live 13 Dec 2026: Hepsiburada sends of 1-2 Dec beside 518 later successes); PublicationJobSupersession and
// ProductWriteSupersession only close product jobs. It is closed the same way: CANCELLED with SUPERSEDED_BY_LATER_SEND and a
// plain summary; its attempts keep the old error, and its problem record closes AUTO in the issue sync (OpenJobFailures no
// longer lists it). Nothing is sent and no offer, mark, stock or price changes.
// "Covers", strictly: the job's payload names its lines (offer and barcode, with the fields each carried); for EVERY line and
// every field it carried (stock unless QuantityOmitted, price unless PriceOmitted), a send-log row of another
// PRICE_INVENTORY_SYNC job of the same tenant and connection that SUCCEEDED, for the same offer and barcode, carrying that
// field, APPLIED or SUPERSEDED (taken by the marketplace, as IND-007 judges an unclear request), written after the job had
// ended. UNCHANGED does not count (a repeat refusal proves no write). A job whose lines cannot be read is left.
// A job awaiting review (MANUAL_REVIEW; the owner's rule of 2 Dec applied to reviews on 19 Dec 2026) closes the same way once
// later sends confirmed every line and field the review left open: a line and field the job's own send-log already confirmed
// (APPLIED or SUPERSEDED: the accepted part of a partial batch) needs nothing later; every other one (refused, failed,
// unclear) needs a later confirmed row as above. A review only partly covered stays, and so does one whose own rows confirm
// everything (nothing later proves anything). Its refused values do not hold it: a later confirmed send of the same offer and
// code means that listing holds a value the panel sent after the refusal, and a line is built again only when its mark says
// its values are not there (at most one more request of the refused values, refused again under a new job). Invoices are
// another job type and never pass here.
// Never touched:
// - a job the marketplace refused for these very values (PriceInventoryOutboxPolicy.RefusedValues): its failed status keeps
//   the automatic send from sending the refused values again, which a cancelled job would not;
// - a job ended less than PriceInventoryOutboxPolicy.AutomaticResendAfter ago: until then its failed status holds the values'
//   key back from the automatic send, which a cancelled job would not (after it, both give the key up the same way);
// - a block of the owner's settings or one a newer job replaced (no problem, OpenJobFailures);
// - a job whose ExternalEffect record is open or closed UNRESOLVED (the request may or may not have been applied), and one
//   that ended with an unclear outcome unless its record was closed SUPERSEDED (PriceInventoryEffectSupersession's proof);
// - a full-stock-reconcile batch while its run may still read the batch's status (it is the current batch of a run still
//   running or paused, or its connection has such a run). A run that has ended (completed, incomplete, cancelled) reads no
//   batch again, so a batch it still names closes like any other send (a stop before the round read it leaves the name).
// Closed by the sale closure (owner, 20 Dec 2026; SaleClosedPriceStock): a failed or reviewed job whose every line and field its
// own send-log did not confirm is on a variant whose link now reads a closure under which the marketplace refuses every price and
// stock write (Trendyol's blacklist: "Satışa kapatılan ürünlerin fiyat stoğu güncellenemez.") is no problem any more: no send
// carries those listings, so nothing can answer the refusal and nothing would send its values again. It closes CANCELLED with
// SaleClosedPriceStock.Code and a summary naming the codes, refused values or not; the per-line records of those codes (the
// refusal's own row, a refused-price mark TrendyolPriceRefusal kept for them) close with it. A line confirmed by a later send is
// not enough here (that is the rule above); a link not read as closed keeps the job as it was. The other gates above (the hour
// after the end, the effect record, a full-stock run that may still read the batch) hold as for any other closure.
// Idempotent: a closed job is not BLOCKED, DEAD or MANUAL_REVIEW any more. Every query carries the tenant.
public static class PriceInventoryJobSupersession
{
    public const string Code = "SUPERSEDED_BY_LATER_SEND";

    // The sync cursor that keeps where each connection's sweep stopped (FailedJobSweep).
    internal const string CursorResource = "PRICE_INVENTORY_SUPERSESSION";

    private static readonly string[] ConfirmedResults = [PriceStockSendResults.Applied, PriceStockSendResults.Superseded];

    // No problem at all (OpenJobFailures): a block of the owner's settings, a job a newer one replaced.
    private static readonly string[] SkippedCodes = [.. OpenJobFailures.SettingBlockCodes, .. OpenJobFailures.ReplacedCodes];

    private static readonly TimeZoneInfo Istanbul = DashboardReadService.ResolveTimezone("Europe/Istanbul");

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    // A later confirmed send-log row: the offer and code it went to, when, and which fields it carried.
    public sealed record ConfirmedRow(Guid OfferId, string Barcode, DateTimeOffset At, bool Stock, bool Price);

    // The effect record of the failed job's request; Exists false when it has none (never sent, or released as not applied).
    public sealed record EffectState(bool Exists, DateTimeOffset? CompletedAt, string? Outcome);

    public static bool IsClosableFailure(JobStatus status, string? errorCode) =>
        status is JobStatus.Blocked or JobStatus.Dead
            && (errorCode is null || !SkippedCodes.Contains(errorCode, StringComparer.Ordinal) && !PriceInventoryOutboxPolicy.RefusedValues(errorCode))
        || status is JobStatus.ManualReview && (errorCode is null || !SkippedCodes.Contains(errorCode, StringComparer.Ordinal));

    // A failed or reviewed job the sale closure may close (refused values included): not a block of the owner's settings or a replaced one.
    public static bool IsSaleClosedCandidate(JobStatus status, string? errorCode) =>
        status is JobStatus.Blocked or JobStatus.Dead or JobStatus.ManualReview && (errorCode is null || !SkippedCodes.Contains(errorCode, StringComparer.Ordinal));

    // The lines whose listing is closed for good when they answer everything the job's own confirmed rows left open, at least one;
    // null when some line or field is neither confirmed by the job itself nor on such a variant.
    public static IReadOnlyList<PriceInventoryPushLine>? SaleClosedCovers(IReadOnlyList<PriceInventoryPushLine> lines, IReadOnlySet<Guid> saleClosedVariants, IEnumerable<ConfirmedRow>? ownRows = null)
    {
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(saleClosedVariants);
        var own = ownRows?.ToList() ?? [];
        var closed = new List<PriceInventoryPushLine>();
        foreach (var line in lines)
        {
            var open = new[] { true, false }.Where(stock => !(stock ? line.QuantityOmitted : line.PriceOmitted)
                && !own.Any(row => row.OfferId == line.OfferId && string.Equals(row.Barcode, line.Barcode, StringComparison.Ordinal) && (stock ? row.Stock : row.Price))).Any();
            if (!open) continue;
            if (!saleClosedVariants.Contains(line.VariantId)) return null;
            closed.Add(line);
        }
        return closed.Count > 0 ? closed : null;
    }

    // Plain words only: the codes and the reason, no job id or raw code.
    public static string SaleClosedSummary(string? platformCode, IEnumerable<string> codes) =>
        $"{SaleClosedPriceStock.ListNote(platformCode, [.. codes])} Panel bu ürünlere fiyat ve stok göndermiyor; pazaryerinin reddi sorun sayılmadı ve bu kayıt kapatıldı.";

    // Whether the request's outcome is settled enough to close the job: no record, or one closed as anything but UNRESOLVED;
    // an unclear request only with its record closed SUPERSEDED (every line confirmed by a later send, IND-007).
    public static bool EffectSettled(string? errorCode, EffectState effect)
    {
        ArgumentNullException.ThrowIfNull(effect);
        var unclear = string.Equals(errorCode, PriceStockService.OutcomeUnknownCode, StringComparison.Ordinal);
        if (!effect.Exists) return !unclear;
        if (effect.CompletedAt is null || string.Equals(effect.Outcome, ExternalEffectReconcilePolicy.UnresolvedOutcome, StringComparison.Ordinal)) return false;
        return !unclear || string.Equals(effect.Outcome, ExternalEffectReconcilePolicy.SupersededOutcome, StringComparison.Ordinal);
    }

    // When the later sends covered every line and field of the failed job (the latest of the earliest covering rows), or null
    // when a line or field is not covered, or the job names no line. Rows must have been written after endedAt.
    // ownRows (a review only): the job's own confirmed rows; a line and field they confirm needs no later row. When they
    // confirm everything there is no later cover to name, and the result is null.
    public static DateTimeOffset? CoveredAt(IReadOnlyList<PriceInventoryPushLine> lines, IEnumerable<ConfirmedRow> rows, DateTimeOffset endedAt, IEnumerable<ConfirmedRow>? ownRows = null)
    {
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(rows);
        if (lines.Count == 0) return null;
        var later = rows.Where(row => row.At > endedAt).ToList();
        var own = ownRows?.ToList() ?? [];
        DateTimeOffset? coveredAt = null;
        foreach (var line in lines)
        {
            foreach (var stock in new[] { true, false })
            {
                if (stock ? line.QuantityOmitted : line.PriceOmitted) continue;
                if (own.Any(row => row.OfferId == line.OfferId && string.Equals(row.Barcode, line.Barcode, StringComparison.Ordinal) && (stock ? row.Stock : row.Price))) continue;
                var first = later.Where(row => row.OfferId == line.OfferId && string.Equals(row.Barcode, line.Barcode, StringComparison.Ordinal) && (stock ? row.Stock : row.Price))
                    .Select(row => (DateTimeOffset?)row.At).Min();
                if (first is null) return null;
                if (coveredAt is null || first > coveredAt) coveredAt = first;
            }
        }
        return coveredAt;
    }

    public static IReadOnlyList<PriceInventoryPushLine> LinesOf(string payloadJson)
    {
        try { return JsonSerializer.Deserialize<PriceInventoryJobPayload>(payloadJson, JsonOptions)?.Lines ?? []; }
        catch (JsonException) { return []; }
    }

    // Plain words only (owner, 7 Nov 2026): no job id, no raw code; the earlier error stays in the job's attempts.
    // review: the job awaited review (a partly refused batch); its accepted lines were already on the marketplace.
    public static string Summary(DateTimeOffset coveredAt, bool review = false)
    {
        var local = TimeZoneInfo.ConvertTime(coveredAt, Istanbul);
        var when = local.ToString("d MMMM yyyy HH:mm", CultureInfo.GetCultureInfo("tr-TR"));
        return review
            ? $"Bu gönderimde kabul edilmeyen ürünlerin bu mağazadaki sonraki fiyat ve stok gönderimi ({when}) başarılı oldu; inceleme bekleyen bu eski kayıt kapatıldı."
            : $"Aynı ürünlerin bu mağazadaki sonraki fiyat ve stok gönderimi ({when}) başarılı oldu; bu eski hata kaydı kapatıldı.";
    }

    // Closes the superseded failures; returns how many. A pass reads a bounded number of failures, each connection's from
    // where its last pass stopped (FailedJobSweep).
    internal static async Task<int> CloseAsync(AppDbContext db, DateTimeOffset now, CancellationToken cancellationToken, Guid? tenantId = null)
    {
        var byTenant = new Dictionary<Guid, int>();
        var skipped = SkippedCodes;
        var closed = await FailedJobSweep.PagesAsync(db, CursorResource,
            x => (x.Status == JobStatus.Blocked || x.Status == JobStatus.Dead || x.Status == JobStatus.ManualReview) && x.JobType == MarketplaceJobTypes.PriceInventorySync
                && (x.LastErrorCode == null || !skipped.Contains(x.LastErrorCode)),
            now, page => CloseSupersededAsync(db, page, byTenant, now, cancellationToken), cancellationToken, tenantId);
        // K2: one "jobs" event per tenant for the whole sweep, not one per closed job.
        await Jobs.JobStateMachine.PublishBulkAsync(db, byTenant, now, JobStatus.Cancelled, cancellationToken);
        return closed;
    }

    private static async Task<int> CloseSupersededAsync(AppDbContext db, IReadOnlyList<FailedJobSweep.FailedJob> page, Dictionary<Guid, int> byTenant, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var closed = 0;
        var settledBefore = (now - PriceInventoryOutboxPolicy.AutomaticResendAfter).ToUniversalTime();
        foreach (var group in page.GroupBy(x => (x.TenantId, x.ConnectionId)))
        {
            using var part = db.ServeTenant(group.Key.TenantId);
            var (tenantId, connectionId) = group.Key;
            var ids = group.Select(x => x.Id).ToArray();
            var jobs = await db.IntegrationJobs.AsNoTracking()
                .Where(x => x.TenantId == tenantId && ids.Contains(x.Id) && x.CompletedAt != null && x.CompletedAt <= settledBefore)
                .Select(x => new { x.Id, x.Status, x.LastErrorCode, CompletedAt = x.CompletedAt!.Value, x.JobDedupKey, x.EffectIdempotencyKey, x.PayloadJson })
                .ToListAsync(cancellationToken);
            if (jobs.Count == 0) continue;
            var reconcileBusy = await ReconcileBusyAsync(db, tenantId, connectionId, cancellationToken);
            var currentBatches = (await db.FullStockReconcileRuns.AsNoTracking()
                    .Where(x => x.TenantId == tenantId && x.CurrentJobId != null && ids.Contains(x.CurrentJobId.Value)
                        && (x.Status == FullStockReconcilePolicy.Running || x.Status == FullStockReconcilePolicy.Paused))
                    .Select(x => x.CurrentJobId!.Value).ToListAsync(cancellationToken))
                .ToHashSet();
            var keys = jobs.Where(x => x.EffectIdempotencyKey != null).Select(x => x.EffectIdempotencyKey!).Distinct(StringComparer.Ordinal).ToArray();
            var effects = (await db.ExternalEffectRecords.AsNoTracking()
                    .Where(x => x.TenantId == tenantId && x.EffectType == MarketplaceJobTypes.PriceInventorySync && keys.Contains(x.IdempotencyKey))
                    .Select(x => new { x.IdempotencyKey, x.CompletedAt, x.Outcome }).ToListAsync(cancellationToken))
                .GroupBy(x => x.IdempotencyKey, StringComparer.Ordinal)
                .ToDictionary(x => x.Key, x => x.First(), StringComparer.Ordinal);
            // The sale closure (SaleClosedPriceStock) is read only on a marketplace that has one, once per connection when a job needs it.
            var platformCode = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId).Select(x => x.PlatformCode).SingleOrDefaultAsync(cancellationToken);
            var closureReasons = PlatformProfile.TryOfIgnoreCase(platformCode)?.SaleReasonsRefusingPriceStock ?? [];
            HashSet<Guid>? saleClosed = null;
            foreach (var job in jobs)
            {
                var ordinary = IsClosableFailure(job.Status, job.LastErrorCode);
                var byClosure = closureReasons.Count > 0 && IsSaleClosedCandidate(job.Status, job.LastErrorCode);
                if (!ordinary && !byClosure || currentBatches.Contains(job.Id)) continue;
                if (reconcileBusy && job.JobDedupKey.StartsWith(FullStockReconcilePolicy.DedupPrefix, StringComparison.Ordinal)) continue;
                var effect = job.EffectIdempotencyKey is { } key && effects.TryGetValue(key, out var found)
                    ? new EffectState(true, found.CompletedAt, found.Outcome)
                    : new EffectState(false, null, null);
                if (!EffectSettled(job.LastErrorCode, effect)) continue;
                var lines = LinesOf(job.PayloadJson);
                if (lines.Count == 0) continue;
                var review = job.Status == JobStatus.ManualReview;
                var ownRows = review || byClosure ? await OwnConfirmedRowsAsync(db, tenantId, job.Id, cancellationToken) : null;
                var coveredAt = ordinary
                    ? CoveredAt(lines, await ConfirmedRowsAsync(db, tenantId, connectionId, job.Id, lines, job.CompletedAt, cancellationToken), job.CompletedAt, review ? ownRows : null)
                    : null;
                if (coveredAt is null)
                {
                    if (!byClosure) continue;
                    saleClosed ??= await SaleClosedVariantsAsync(db, tenantId, connectionId, closureReasons, cancellationToken);
                    if (SaleClosedCovers(lines, saleClosed, ownRows) is not { } closedLines) continue;
                    // The refusal's per-line records close first: a cancelled job is not read again, so they must not be left behind.
                    await CloseSaleClosedLineRecordsAsync(db, tenantId, connectionId, platformCode, closedLines, now, cancellationToken);
                    var shut = await Jobs.JobStateMachine.CancelWhereAsync(
                        db.IntegrationJobs.Where(x => x.Id == job.Id && x.TenantId == tenantId && x.Status == job.Status),
                        now, SaleClosedPriceStock.Code, SaleClosedSummary(platformCode, closedLines.Select(line => line.Barcode)), keepEarlierCompletedAt: true, cancellationToken);
                    closed += shut;
                    byTenant[tenantId] = byTenant.GetValueOrDefault(tenantId) + shut;
                    continue;
                }
                // A race the pass may meet: the automatic send (PriceStockService › QueueAutomaticPushAsync) can hold this job,
                // read to take its key, while it is closed here. That send's save then fails once (the new job's key is still
                // this job's: DATABASE_DUPLICATE_KEY), nothing of it is kept, and the worker retries the send, whose next run
                // takes the key from the cancelled job and queues the same values. Nothing is lost
                // (StockPushPipelinePostgreSqlTests › StockSend_RacingTheSupersessionPass_ConflictsOnceAndSendsTheSameValuesOnItsRetry).
                var one = await Jobs.JobStateMachine.CancelWhereAsync(
                    db.IntegrationJobs.Where(x => x.Id == job.Id && x.TenantId == tenantId && x.Status == job.Status),
                    now, Code, Summary(coveredAt.Value, review), keepEarlierCompletedAt: true, cancellationToken);
                closed += one;
                byTenant[tenantId] = byTenant.GetValueOrDefault(tenantId) + one;
            }
        }
        return closed;
    }

    // The confirmed rows of other succeeded price/stock jobs of the connection for the job's offers, logged after it ended.
    private static async Task<List<ConfirmedRow>> ConfirmedRowsAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid jobId, IReadOnlyList<PriceInventoryPushLine> lines,
        DateTimeOffset endedAt, CancellationToken cancellationToken)
    {
        var offerIds = lines.Select(line => line.OfferId).Distinct().ToArray();
        var after = endedAt.ToUniversalTime();
        var confirmed = ConfirmedResults;
        return await (from row in db.PriceStockSendLogs.AsNoTracking()
                      join later in db.IntegrationJobs.AsNoTracking() on new { row.TenantId, Id = row.JobId } equals new { later.TenantId, later.Id }
                      where row.TenantId == tenantId && row.ConnectionId == connectionId && offerIds.Contains(row.OfferId) && row.JobId != jobId
                          && row.CreatedAt > after && confirmed.Contains(row.Result)
                          && later.ConnectionId == connectionId && later.JobType == MarketplaceJobTypes.PriceInventorySync && later.Status == JobStatus.Succeeded
                      select new ConfirmedRow(row.OfferId, row.Barcode, row.CreatedAt, row.NewQuantity != null, row.NewSalePrice != null))
            .ToListAsync(cancellationToken);
    }

    // The job's own confirmed rows (a review's accepted lines).
    private static async Task<List<ConfirmedRow>> OwnConfirmedRowsAsync(AppDbContext db, Guid tenantId, Guid jobId, CancellationToken cancellationToken)
    {
        var confirmed = ConfirmedResults;
        return await db.PriceStockSendLogs.AsNoTracking()
            .Where(row => row.TenantId == tenantId && row.JobId == jobId && confirmed.Contains(row.Result))
            .Select(row => new ConfirmedRow(row.OfferId, row.Barcode, row.CreatedAt, row.NewQuantity != null, row.NewSalePrice != null))
            .ToListAsync(cancellationToken);
    }

    // The variants whose link on the connection reads a closure under which the marketplace refuses every price and stock write.
    private static async Task<HashSet<Guid>> SaleClosedVariantsAsync(AppDbContext db, Guid tenantId, Guid connectionId, IReadOnlyList<string> reasons, CancellationToken cancellationToken)
    {
        var closedFor = reasons.ToArray();
        return (await db.MarketplaceVariantLinks.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.SaleState == ListingSaleState.OffSale && x.SaleStateReason != null && closedFor.Contains(x.SaleStateReason))
                .Select(x => x.VariantId).ToListAsync(cancellationToken))
            .ToHashSet();
    }

    // The per-line records of the closed lines: the refusal's own row ("price-inventory:{connection}:{code}:{reason}") and a refused-price
    // mark (TrendyolPriceRefusal) of the variant. No send carries those listings any more, so the records say nothing; a mark left open
    // would keep the price out once the listing comes back. Saved before the job is closed.
    private static async Task CloseSaleClosedLineRecordsAsync(AppDbContext db, Guid tenantId, Guid connectionId, string? platformCode, IReadOnlyList<PriceInventoryPushLine> lines,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var marks = lines.Select(line => TrendyolPriceRefusal.Key(connectionId, line.VariantId)).Distinct(StringComparer.Ordinal).ToArray();
        var issues = await db.OperationalIssues.Where(x => x.TenantId == tenantId && x.Status != IssueStatus.Resolved && x.Code == TrendyolPriceRefusal.Code && marks.Contains(x.DedupeKey))
            .ToListAsync(cancellationToken);
        foreach (var prefix in lines.Select(line => $"price-inventory:{connectionId}:{line.Barcode}:").Distinct(StringComparer.Ordinal))
            issues.AddRange(await db.OperationalIssues.Where(x => x.TenantId == tenantId && x.Status != IssueStatus.Resolved && x.Kind == null && x.DedupeKey.StartsWith(prefix))
                .ToListAsync(cancellationToken));
        if (issues.Count == 0) return;
        var reason = $" {SaleClosedPriceStock.Note(platformCode).TrimEnd('.')}; kayıt kapatıldı.";
        foreach (var issue in issues.DistinctBy(x => x.Id))
        {
            IssueRecorder.Close(issue, now);
            issue.Summary += reason;
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    // A run of the connection still running or paused may read a batch's status when it goes on (PriceStockService.FullStockReconcile).
    private static Task<bool> ReconcileBusyAsync(AppDbContext db, Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        db.FullStockReconcileRuns.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId
            && (x.Status == FullStockReconcilePolicy.Running || x.Status == FullStockReconcilePolicy.Paused), cancellationToken);
}
