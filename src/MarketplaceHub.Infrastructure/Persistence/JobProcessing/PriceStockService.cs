using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using MarketplaceHub.Infrastructure.Adapters.Pazarama;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// ISLEYICI-9 stage 5 step 3c (16 Nov 2026): the price and stock writes (PRICE_INVENTORY_SYNC with its poll), the automatic
// stock dispatch (STOCK_PROJECTION_DISPATCH) and the stock catch-up (STOCK_RECONCILIATION), moved out of the job processor
// as they were, with the link health a price/stock answer records. Every send opens, sends and closes its ExternalEffect
// record through the processor's ExternalEffectGuard and checks the same write switches (JobWriteSwitches). Automatic
// price and stock writes are off on every live connection by the owner's choice; nothing here changes a switch or its
// default. It works for one run of one job (run) on the job's AppDbContext.
internal sealed partial class PriceStockService(
    AppDbContext db,
    IssueRecorder issues,
    IProductPort products,
    IInventoryPricePort inventoryPrice,
    IConfiguration configuration,
    TimeProvider timeProvider,
    ExternalEffectGuard effectGuard,
    JobWriteSwitches writeSwitches,
    OrderIngestionService orderIngestion,
    ListingVerificationService listingVerification,
    JobRunContext run,
    ILogger? logger = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    // What the moved code used from the processor: the same classes and helpers the processor calls.
    private Task RecordIssue(Guid tenantId, string key, string code, string summary, CancellationToken cancellationToken) =>
        issues.RecordAsync(tenantId, key, code, summary, timeProvider.GetUtcNow(), cancellationToken);

    private Task ResolveIssue(Guid tenantId, string key, CancellationToken cancellationToken) =>
        issues.ResolveAsync(tenantId, key, timeProvider.GetUtcNow(), cancellationToken);

    // An offer the automatic send leaves out (PriceInventoryOfferIssues). One the owner marked "Sorun Yok" on the values the
    // send refuses now stays resolved and is only seen again, so the retention keeps the mark (OfferIssueNoProblem).
    private Task RecordOfferIssue(Guid tenantId, Guid connectionId, Guid variantId, string code, string summary, CancellationToken cancellationToken) =>
        PriceInventoryOfferIssues.RecordAsync(db, issues, tenantId, connectionId, variantId, code, summary, timeProvider.GetUtcNow(), cancellationToken);

    private AdapterContext Context(Guid tenantId, Guid connectionId, string correlationId, string idempotency) => new(tenantId, connectionId, correlationId, idempotency, timeProvider.GetUtcNow().AddMinutes(2));

    private void TrackRequest() => run.TrackRequest();

    private void TrackReceived() => run.TrackReceived();

    private void TrackResultFailure(AdapterError? error) => run.TrackResultFailure(error);

    private static string Hash(string value) => TextValues.Sha256Hex(value);

    private static string Short(string? value, int maximum) => CatalogAttributeService.Short(value, maximum);

    private static string? SafeCode(string? value) => ProductJobService.SafeCode(value);

    private static string MarketplacePlatformName(string? platformCode) => VariantLinkBookkeeping.MarketplacePlatformName(platformCode);

    private Task<string?> ConnectionPlatformCode(Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        orderIngestion.ConnectionPlatformCode(tenantId, connectionId, cancellationToken);

    private Task QueueListingLookupsForRefusedCodes(Guid tenantId, Guid connectionId, IReadOnlyCollection<Guid> variantIds, CancellationToken cancellationToken) =>
        listingVerification.QueueListingLookupsForRefusedCodes(tenantId, connectionId, variantIds, cancellationToken);

    private bool WritesEnabled(string settingsJson) => writeSwitches.WritesEnabled(settingsJson);

    private Task<bool> PttAvmManualWritesAllowedAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        writeSwitches.PttAvmManualWritesAllowedAsync(tenantId, connectionId, cancellationToken);

    private Task<bool> ExternalWritePolicyEnabledAsync(Guid tenantId, Guid connectionId, string resourceType, CancellationToken cancellationToken) =>
        writeSwitches.ExternalWritePolicyEnabledAsync(tenantId, connectionId, resourceType, cancellationToken);

    private Task<bool> StrictWritePolicyEnabledAsync(Guid tenantId, Guid connectionId, string resourceType, CancellationToken cancellationToken) =>
        writeSwitches.StrictWritePolicyEnabledAsync(tenantId, connectionId, resourceType, cancellationToken);

    private Task<int> ExternalWriteDelaySecondsAsync(Guid tenantId, Guid connectionId, string resourceType, CancellationToken cancellationToken) =>
        writeSwitches.ExternalWriteDelaySecondsAsync(tenantId, connectionId, resourceType, cancellationToken);

    // Offer write model, phase F0: the shadow (OfferWriteShadow) is handed what this run's builds computed and decided and
    // the send log rows its job wrote, after the run's own saves. Off (MarketplaceSync:OfferWriteModel:Shadow=false), nothing
    // is observed and no query runs.
    private readonly OfferWriteShadow shadow = OfferWriteShadow.Current;
    private OfferWriteObservations? shadowObservations;
    private OfferWriteObservations? ShadowObservations => shadow.Enabled ? shadowObservations ??= new() : null;
    private OfferWriteObservations? ShadowRebuild => ShadowObservations?.ForRebuild();
    private Guid shadowJobId;

    // Write gates, plan item 6 phase F1: the decision this service just made, compared with WritePermission's stage(s)
    // (WriteGateShadow). It decides nothing and never fails the run.
    private Task ShadowGate(string path, Guid tenantId, Guid connectionId, bool allowed, CancellationToken cancellationToken, params WriteGateStage[] stages) =>
        WriteGateShadow.Current.CompareAsync(db, configuration, path, tenantId, connectionId, allowed, cancellationToken, stages);

    // After the run: never fails it and never holds it up longer than the shadow's own short timeout. It reads no clock of the
    // job (the shadow's own stamps are its own), so the job's times stay as they were.
    private async Task RecordShadowAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        if (!shadow.Enabled) return;
        await shadow.RecordDesiredAsync(db, shadowObservations, cancellationToken);
        shadowObservations = null;
        if (shadowJobId != Guid.Empty) await shadow.RecordJobAsync(db, tenantId, connectionId, shadowJobId, cancellationToken);
        shadowJobId = Guid.Empty;
    }

    // Every build of this service reads the job's clock (COD-007: PTT AVM's partial-send window), so the build at queueing and
    // the rebuild at SUBMIT judge the same moment the same way.
    private PriceInventoryComposer Composer(OfferWriteObservations? observations) => new(db, observations, timeProvider);

    // COD-004: the request a SUBMIT sends is rebuilt from the job's payload in one place, with every option the payload
    // carries, so the four SUBMIT paths (the check, the guard's re-check, PTT AVM's whole fallback and its partial build)
    // cannot drift apart. resend: the variants to resend as the payload or the guard left them.
    private Task<ServiceResult<PriceInventoryDraft>> RebuildAsync(PriceInventoryComposer composer, Guid tenantId, Guid connectionId, PriceInventoryJobPayload payload, IReadOnlyCollection<Guid>? resend, CancellationToken cancellationToken) =>
        composer.BuildAsync(tenantId, connectionId, new() { VariantId = payload.VariantId, ProductId = payload.ProductId, Automatic = payload.Automatic, HoldPrice = payload.HoldPrice, HoldStock = payload.HoldStock, ResendVariantIds = resend, ResendRideAlong = payload.ResendRideAlong, ResendPrice = payload.ResendPrice, PriceHeldVariantIds = payload.PriceHeldVariantIds, PttAvmPartialAllowed = payload.PttAvmPartialAllowed, HoldFirstPrices = payload.HoldFirstPrices, ResendFulfilledPrice = payload.ResendFulfilledPrice }, cancellationToken);

    internal async Task<JobExecutionResult> SyncPriceInventory(Guid tenantId, Guid connectionId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        JobExecutionResult result;
        try { result = await SyncPriceInventoryOnce(tenantId, connectionId, payloadJson, correlationId, cancellationToken); }
        finally { await RecordShadowAsync(tenantId, connectionId, cancellationToken); }
        // A full reconciliation batch that ended brings its run's next round forward.
        if (result.Kind != JobCompletionKind.Retry) await NudgeFullStockRoundAsync(tenantId, payloadJson, cancellationToken);
        return result;
    }

    // 3 Dec 2026: a product the read before the send sent whole is named on a job that has nothing else to say (the job's
    // payload keeps it either way).
    internal static JobExecutionResult PttAvmReadFallbackNote(JobExecutionResult result, IReadOnlyList<PttAvmReadFallback>? fallbacks) =>
        fallbacks is { Count: > 0 } && result.Succeeded && result.ErrorCode is null
            ? JobExecutionResult.SuccessWithNote(PttAvmReadFallbackReasons.NoteCode, PttAvmPartialVariantPolicy.FallbackNote(fallbacks))
            : result;

    // A partial send found unsafe is the job's outcome (İşlem Takibi and the bell name it) when the lines alone ended well; when
    // the lines ask for a look of their own (PRICE_INVENTORY_LINES_UNCONFIRMED, a partial failure) that stays the job's code
    // and the unsafe finding is added to its text: neither replaces the other (owner rule: a review item never disappears by
    // itself; the unsafe finding also keeps its own issue and bell notice). An unproven check adds its note to a plain success.
    internal static JobExecutionResult CombinePttAvmPartialOutcome(JobExecutionResult result, JobExecutionResult? partialOutcome)
    {
        if (partialOutcome is null) return result;
        if (result.Succeeded && result.ErrorCode is null) return partialOutcome;
        if (partialOutcome.Kind != JobCompletionKind.ManualReview) return result;
        return result.Succeeded
            ? partialOutcome with { ErrorSummary = $"{partialOutcome.ErrorSummary} {result.ErrorSummary}" }
            : result with { ErrorSummary = $"{result.ErrorSummary} {partialOutcome.ErrorSummary}" };
    }

    // ADAPTOR-DIGER-1: the line answers of a send cut off part-way (ShopifyHttpClient.InterruptedPriceInventory).
    internal const string NotSentLineStatus = "NOT_SENT";
    // The send-log code of such a line: the job's success does not stand for it (PriceInventorySucceededHolder).
    internal const string NotSentRowCode = "PRICE_INVENTORY_NOT_SENT";
    internal static string NotSentIssueKey(Guid connectionId, string barcode) => $"price-inventory:{connectionId}:{barcode}:{NotSentRowCode}";

    // A cut line's "not sent" record names its offer (Subject), so a record left under a code the offer no longer goes to
    // (its barcode changed) closes with the offer's next send under the new code.
    private async Task RecordNotSentIssueAsync(Guid tenantId, Guid connectionId, PriceInventoryPushLine line, string summary, CancellationToken cancellationToken)
    {
        var key = NotSentIssueKey(connectionId, line.Barcode);
        await RecordIssue(tenantId, key, NotSentRowCode, summary, cancellationToken);
        db.OperationalIssues.Local.First(x => x.TenantId == tenantId && x.DedupeKey == key).Subject ??= line.OfferId.ToString("D");
    }

    // One read for the whole answer: the open "not sent" records close for the codes whose stock went through, and for the
    // offers this answer carried under another code than the record's (review of 8 Dec 2026: a changed barcode).
    private async Task ResolveNotSentIssuesAsync(Guid tenantId, Guid connectionId, IReadOnlyCollection<string> barcodes, IReadOnlyList<PriceInventoryPushLine> lines, CancellationToken cancellationToken)
    {
        if (lines.Count == 0 && barcodes.Count == 0) return;
        var keys = barcodes.Distinct(StringComparer.Ordinal).Select(barcode => NotSentIssueKey(connectionId, barcode)).ToArray();
        var carried = lines.GroupBy(line => line.OfferId.ToString("D"), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Select(line => NotSentIssueKey(connectionId, line.Barcode)).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);
        var offers = carried.Keys.ToArray();
        var open = (await db.OperationalIssues.Where(x => x.TenantId == tenantId && x.Code == NotSentRowCode && x.Status != IssueStatus.Resolved
                    && (keys.Contains(x.DedupeKey) || x.Subject != null && offers.Contains(x.Subject)))
                .ToListAsync(cancellationToken))
            .Where(issue => keys.Contains(issue.DedupeKey) || issue.Subject is { } offer && carried.TryGetValue(offer, out var sentKeys) && !sentKeys.Contains(issue.DedupeKey))
            .ToList();
        if (open.Count == 0) return;
        // The clock is read only when a record closes (a golden run's clock moves on every read).
        var now = timeProvider.GetUtcNow();
        foreach (var issue in open)
        {
            issue.Status = IssueStatus.Resolved;
            issue.ResolvedAt = now;
        }
    }
    internal const string OutcomeUnknownCode = "PRICE_INVENTORY_OUTCOME_UNKNOWN";

    // The rows an unclear last attempt left (CV-2) are replaced by the send that writes the job's rows next (the same answer
    // again, or a send after the attempt was given back), in the same save: never two rows of one send for a line.
    private async Task DropUnclearSendRowsAsync(Guid tenantId, Guid jobId, CancellationToken cancellationToken)
    {
        foreach (var row in await db.PriceStockSendLogs.Where(x => x.TenantId == tenantId && x.JobId == jobId && x.Result == PriceStockSendResults.Unknown && x.ErrorCode == OutcomeUnknownCode).ToListAsync(cancellationToken))
            db.PriceStockSendLogs.Remove(row);
    }
    internal const string PriceOnlyAppliedCode = "SHOPIFY_PRICE_ONLY_APPLIED";
    internal const string StockOnlyAppliedCode = "SHOPIFY_STOCK_ONLY_APPLIED";

    // A send cut off part-way: done for what it sent, with a note naming what goes again with the next send.
    // The wait before an unclear answer's values are sent again: PTT AVM refuses the same request within five minutes.
    internal static TimeSpan UnclearAnswerRetryDelay(string platformCode) =>
        string.Equals(platformCode, PlatformCodes.PttAvm, StringComparison.OrdinalIgnoreCase) ? TimeSpan.FromMinutes(6) : TimeSpan.FromSeconds(30);

    // A batch none of whose lines was taken whole stops (Blocked). When every refused line is one Shopify wrote the stock of and refused the
    // price of (SHOPIFY_STOCK_ONLY_APPLIED; one line, or all of them), "every line refused" would be wrong: it has its own code and text. It
    // stays Blocked and counts as refused values (PriceInventoryOutboxPolicy.RefusedValues), so its lifecycle and the automatic send rule are
    // the ones of PRICE_INVENTORY_REJECTED. Any other refusal beside them keeps the old code.
    internal const string StockWrittenPriceRefusedCode = "PRICE_INVENTORY_PRICE_REFUSED_STOCK_WRITTEN";

    internal static JobExecutionResult RefusedBatchResult(int refused, int stockOnlyApplied, string? operationId) =>
        stockOnlyApplied > 0 && refused == stockOnlyApplied
            ? JobExecutionResult.Blocked(StockWrittenPriceRefusedCode, "Pazar yeri stoğu yazdı, fiyatı reddetti.", operationId)
            : JobExecutionResult.Blocked("PRICE_INVENTORY_REJECTED", "Pazar yeri fiyat-stok batch içindeki tüm satırları reddetti.", operationId);

    private static JobExecutionResult? NotSentNote(int notSent) => notSent == 0 ? null
        : JobExecutionResult.SuccessWithNote("PRICE_INVENTORY_LINES_NOT_SENT", $"Gönderim yarıda kesildi; {notSent} satırın fiyatı veya stoğu gönderilmedi ve sonraki gönderimde yeniden gidecek.");

    // A batch the marketplace took whole, some of whose lines changed while it was polled: done, with a note.
    private static JobExecutionResult? SupersededNote(int superseded) => superseded == 0 ? null
        : JobExecutionResult.SuccessWithNote("PRICE_INVENTORY_LINES_SUPERSEDED", $"Pazar yeri tüm satırları aldı; {superseded} satırın fiyatı veya stoğu sonuç gelene kadar değişti, yeni değerleri ayrıca gönderilecek.");

    // Pazarama takes price and stock in separate requests, so each is recorded on its own: a barcode whose
    // stock was accepted keeps that even when its price was refused, and the next send carries only what
    // is still due (Pazarama refuses a value it already holds).
    private async Task<JobExecutionResult> RecordPazaramaPriceInventory(Guid tenantId, Guid connectionId, Guid jobId, PriceInventoryJobPayload payload, IReadOnlyDictionary<Guid, ChannelOffer> offers, IReadOnlyDictionary<string, RemoteOperationLine> lineByBarcode, PendingSendLog sendLog, Func<PriceInventoryPushLine, bool> stockCurrent, Func<PriceInventoryPushLine, bool> priceCurrent, CancellationToken cancellationToken)
    {
        // A value Pazarama refused because it already holds it is recorded as sent. A list split after such a refusal
        // carries one part per piece, so each barcode is judged by the part that carried it.
        var outcomeOf = MarketplaceHub.Infrastructure.Adapters.Pazarama.PazaramaBatchMapper.LineOutcomes(payload.ExternalOperationId!, payload.PayloadJson);
        var success = 0; var failed = 0; var superseded = 0; var uncertain = 0;
        var movedMarks = new List<MovedMark>();
        var confirmedOffers = new HashSet<Guid>();
        var unknownCodes = new Dictionary<Guid, string>();
        var confirmedCodes = new List<Guid>();
        // The lines whose one result row says refused although Pazarama took one of the two requests (the model's mirror).
        var verdicts = new Dictionary<Guid, OfferLaneVerdict>();
        foreach (var line in payload.Lines)
        {
            lineByBarcode.TryGetValue(line.Barcode, out var remote);
            var (priceOk, stockOk, notSentCode, missingResult) = outcomeOf(line.Barcode, remote);
            // A barcode a sent request's result does not name: uncertain, not recorded as sent (as on the other
            // marketplaces), while the barcodes it names are recorded.
            if (missingResult)
            {
                uncertain++;
                var missing = $"Pazarama fiyat-stok sonucu {line.Barcode} için satır vermedi; sonuç belirsiz, gönderilmiş sayılmadı.";
                await RecordIssue(tenantId, $"price-inventory:{connectionId}:{line.Barcode}:PRICE_INVENTORY_LINE_UNCONFIRMED", "PRICE_INVENTORY_LINE_UNCONFIRMED", missing, cancellationToken);
                sendLog.Settle(line, PriceStockSendResults.Unknown, "PRICE_INVENTORY_LINE_UNCONFIRMED", missing);
                continue;
            }
            var code = remote?.ErrorCode;
            var offer = offers[line.OfferId];
            // Per line, as on the other marketplaces: what Pazarama took is its confirmed value, and a mark moves on only
            // while it still names the version the line was built from.
            var priceStill = priceCurrent(line);
            var stockStill = stockCurrent(line);
            // A price held back (a stock resend) was not sent: its mark stays.
            if (priceOk && priceStill && !line.PriceHeld) offer.LastPriceHash = line.PriceHash;
            if (stockOk && stockStill) offer.LastStockProjectionVersion = line.ProjectionVersion;
            if (priceOk || stockOk) offer.BumpVersion();
            var taken = line with { PriceOmitted = line.PriceOmitted || !priceOk, QuantityOmitted = line.QuantityOmitted || !stockOk };
            // COD-003: an older answer that came after a newer one sets the moved mark back, as on the other marketplaces.
            if (!taken.PriceOmitted || !taken.QuantityOmitted)
            {
                var moved = PriceInventorySendPolicy.RecordSentSuperseded(offer, taken, stockStill, priceStill, payload.SubmittedAt ?? timeProvider.GetUtcNow());
                if (moved.Any) movedMarks.Add(new(line.OfferId, line.VariantId, moved));
                confirmedOffers.Add(line.OfferId);
            }
            // Only Pazarama's own answer for the barcode speaks for the code, as on the other marketplaces. Its error code
            // only names the request that refused (PAZARAMA_PRICE_REJECTED, …), so Pazarama's message alone is judged.
            if (priceOk && stockOk && remote is { Succeeded: true }) confirmedCodes.Add(line.VariantId);
            else if (remote is { Succeeded: false, Retryable: false, Status: { Length: > 0 } } && MarketplaceVariantLinkHealth.MeansUnknownCode(null, remote.Status))
                unknownCodes[line.VariantId] = remote.Status!;
            if (priceOk && stockOk && (!priceStill || !stockStill))
            {
                success++; superseded++;
                sendLog.Settle(line, PriceStockSendResults.Superseded, null, "Pazar yeri satırı aldı; sonuç gelene kadar fiyat veya stok yeni bir değere geçti, yeni değer ayrıca gönderilecek.");
                continue;
            }
            if (priceOk && stockOk)
            {
                success++;
                // Pazarama took the price but holds it for its own approval: the send log says so instead of a bare "applied".
                var awaitsApproval = string.Equals(remote?.Status, PazaramaBatchMapper.PendingApprovalStatus, StringComparison.Ordinal);
                sendLog.Settle(line, PriceStockSendResults.Applied, null, awaitsApproval ? "Pazarama fiyatı onaya gönderdi; onaylanana kadar mağazada önceki fiyat görünür." : null);
                continue;
            }
            failed++;
            if (priceOk != stockOk) verdicts[line.OfferId] = new(StockTaken: stockOk, PriceTaken: priceOk);
            var issueCode = SafeCode(code ?? notSentCode) ?? "PRICE_INVENTORY_LINE_REJECTED";
            var what = !priceOk && !stockOk ? "fiyat ve stok" : !priceOk ? "fiyat" : "stok";
            var refusal = $"Pazarama {what} güncellemesini almadı: {line.Barcode}{(remote?.Status is { Length: > 0 } reason && !string.Equals(reason, "FAIL", StringComparison.OrdinalIgnoreCase) ? " — " + reason : "")}.";
            await RecordIssue(tenantId, $"price-inventory:{connectionId}:{line.Barcode}:{issueCode}", issueCode, refusal, cancellationToken);
            sendLog.Settle(line, PriceStockSendResults.Rejected, issueCode, refusal);
        }
        await QueueSupersededFollowUpsAsync(tenantId, connectionId, jobId, PlatformCodes.Pazarama, movedMarks, cancellationToken);
        await SaveResultsAsync(tenantId, connectionId, jobId, verdicts, cancellationToken);
        await SettleSupersededEffectsAsync(tenantId, connectionId, confirmedOffers, cancellationToken);
        if (unknownCodes.Count > 0 || confirmedCodes.Count > 0)
        {
            await RecordPushedVariantLinkHealth(tenantId, connectionId, unknownCodes, confirmedCodes, payload.SubmittedAt, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        await QueueListingLookupsForRefusedCodes(tenantId, connectionId, unknownCodes.Keys.ToArray(), cancellationToken);
        if (uncertain > 0) return UncertainLinesResult(uncertain, failed, payload.ExternalOperationId);
        if (failed == 0) return SupersededNote(superseded) ?? JobExecutionResult.Success();
        return success == 0 ? JobExecutionResult.Blocked("PRICE_INVENTORY_REJECTED", "Pazar yeri fiyat-stok batch içindeki tüm satırları reddetti.", payload.ExternalOperationId) : JobExecutionResult.ManualReview("PRICE_INVENTORY_PARTIAL_FAILURE", "Pazar yeri fiyat-stok batch kısmi başarısızlıkla tamamlandı.", payload.ExternalOperationId);
    }

    // Lines the answer did not name are uncertain: the job asks for a look, saying how many, beside any refusals.
    internal static JobExecutionResult UncertainLinesResult(int uncertain, int refused, string? operationId) =>
        JobExecutionResult.ManualReview("PRICE_INVENTORY_LINES_UNCONFIRMED",
            $"Pazar yeri fiyat-stok sonucu {uncertain} satırı adlandırmadı; bu satırların sonucu belirsiz ve gönderilmiş sayılmadı{(refused > 0 ? $", {refused} satır reddedildi" : "")}.", operationId);

    // The adapter's own code and message stay in the summary, so the cause of an uncertain create can be read.
    internal static string AmbiguousCreateSummary(AdapterError error) =>
        $"Create çağrısının uzak tarafta uygulanıp uygulanmadığı kesinleştirilemedi. Pazaryeri yanıtı: {error.Code}: {error.SafeMessage}";
    private static bool IsRepeatRequestRefusal(AdapterError error) =>
        error.Code is TrendyolStockRules.RepeatRequestWaitCode or PttAvmProductPayloadRules.RepeatRequestWaitCode;

    // A poll that ends the same way for every line of its request writes that outcome to the request's send log rows.
    private async Task<JobExecutionResult> SettleSendLogAsync(Guid tenantId, Guid jobId, PriceInventoryJobPayload payload, string outcome, JobExecutionResult result, CancellationToken cancellationToken)
    {
        await PriceStockSendLogRecorder.SettleAllAsync(db, tenantId, jobId, payload.ExternalOperationId, outcome, result.ErrorCode, result.ErrorSummary, timeProvider.GetUtcNow(), cancellationToken);
        return result;
    }

    // The marketplace's own words for a refused line; a bare FAIL/REJECTED says nothing more than the result.
    private static string? RemoteRefusalReason(RemoteOperationLine remote) =>
        remote.Status is { Length: > 0 } reason && !string.Equals(reason, "FAIL", StringComparison.OrdinalIgnoreCase) && !string.Equals(reason, "REJECTED", StringComparison.OrdinalIgnoreCase) ? reason : null;

    // A price/stock request refused as a repeat: when every line still carries the current versions and the values the
    // marketplace last confirmed for its code, the marks move on and nothing is sent. Otherwise nothing changes.
    private async Task<bool> SettleRepeatedPriceInventoryAsync(Guid tenantId, Guid connectionId, IReadOnlyList<PriceInventoryPushLine> lines, CancellationToken cancellationToken)
    {
        if (lines.Count == 0) return false;
        var offerIds = lines.Select(x => x.OfferId).Distinct().ToArray();
        var offers = await db.ChannelOffers.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && offerIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, cancellationToken);
        var variantIds = lines.Select(x => x.VariantId).Distinct().ToArray();
        var projections = await db.InventoryItems.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.LocationCode == "MAIN" && variantIds.Contains(x.VariantId))
            .ToDictionaryAsync(x => x.VariantId, x => x.ProjectionVersion, cancellationToken);
        foreach (var line in lines)
            if (!offers.TryGetValue(line.OfferId, out var offer) || !projections.TryGetValue(line.VariantId, out var projection)
                || !PriceInventorySendPolicy.StockCurrent(line, projection, offer.SafetyStock) || !PriceInventorySendPolicy.PriceCurrent(line, offer.PriceVersion)
                || !PriceInventorySendPolicy.MatchesLastSent(offer, line))
                return false;
        foreach (var line in lines)
        {
            var offer = offers[line.OfferId];
            if (!line.PriceHeld) offer.LastPriceHash = line.PriceHash;
            if (!line.StockHeld) offer.LastStockProjectionVersion = line.ProjectionVersion;
            offer.BumpVersion();
        }
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    internal async Task<JobExecutionResult> DispatchStockProjection(Guid tenantId, Guid connectionId, string payloadJson, string correlationId, Guid? jobId, CancellationToken cancellationToken)
    {
        Guid variantId; string trigger; string? sourceEventId;
        try
        {
            using var payload = JsonDocument.Parse(payloadJson);
            variantId = payload.RootElement.GetProperty("variantId").GetGuid();
            // The change that queued the dispatch names why the send goes (the send log's trigger).
            sourceEventId = payload.RootElement.TryGetProperty("sourceEventId", out var source) && source.ValueKind == JsonValueKind.String ? source.GetString() : null;
            trigger = PriceStockSendTriggers.FromSourceEvent(sourceEventId);
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or FormatException) { return JobExecutionResult.Blocked("STOCK_PROJECTION_PAYLOAD_INVALID", "Stok projection işi geçersiz payload içeriyor."); }
        var (blocked, decision) = await StockProjectionGateAsync(tenantId, connectionId, cancellationToken);
        if (blocked is not null) return blocked;
        if (decision == StockProjectionDispatchDecision.Skip) return JobExecutionResult.SuccessWithNote("AUTOMATIC_WRITES_OFF", "Otomatik fiyat-stok yazması kapalı; pazaryerine gönderilmedi.");
        if (!await db.ChannelOffers.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.VariantId == variantId && x.Status == "ACTIVE", cancellationToken)) return JobExecutionResult.Success();
        if (decision == StockProjectionDispatchDecision.Dispatch && await OrderFreshnessWaitAsync(tenantId, connectionId, jobId, cancellationToken) is { } wait) return wait;
        var followUp = await FollowUpOfAsync(sourceEventId, jobId, cancellationToken);
        try { return await DispatchStockProjectionVariant(tenantId, connectionId, variantId, decision, correlationId, trigger, cancellationToken, followUp); }
        finally { await RecordShadowAsync(tenantId, connectionId, cancellationToken); }
    }

    // The jobs of the follow-up's values (their own key, and the other follow-ups of the same values), with when each request
    // went and whether it carries every field the follow-up carries (PriceInventoryOutboxPolicy.DecideFollowUp).
    private async Task<PriceInventoryOutboxPolicy.FollowUpSendDecision> FollowUpDecisionAsync(Guid tenantId, string dedup, IReadOnlyList<PriceInventoryPushLine> lines, FollowUp followUp, CancellationToken cancellationToken)
    {
        var prefix = dedup + PriceInventoryOutboxPolicy.SupersededMarker;
        var jobs = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.JobType == MarketplaceJobTypes.PriceInventorySync && (x.JobDedupKey == dedup || x.JobDedupKey.StartsWith(prefix)))
            .Select(x => new { x.Id, x.Status, x.LastErrorCode, x.CompletedAt, x.PayloadJson, x.JobDedupKey })
            .ToListAsync(cancellationToken);
        if (jobs.Count == 0) return PriceInventoryOutboxPolicy.FollowUpSendDecision.Send;
        var ids = jobs.Select(x => x.Id).ToArray();
        var submitted = await db.PriceStockSendLogs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && ids.Contains(x.JobId))
            .GroupBy(x => x.JobId).Select(group => new { JobId = group.Key, At = group.Min(x => x.CreatedAt) })
            .ToDictionaryAsync(x => x.JobId, x => x.At, cancellationToken);
        var priceRefused = await PriceRefusedOffersAsync(tenantId, ids, cancellationToken);
        var holders = jobs.Select(x => new PriceInventoryOutboxPolicy.FollowUpHolder(x.Status, x.LastErrorCode, x.CompletedAt,
            submitted.TryGetValue(x.Id, out var at) ? at : null, CarriesEveryField(x.PayloadJson, priceRefused.GetValueOrDefault(x.Id, []), lines), x.JobDedupKey.StartsWith(prefix, StringComparison.Ordinal)));
        return PriceInventoryOutboxPolicy.DecideFollowUp(holders, followUp.StaleAnswerAt, timeProvider.GetUtcNow());
    }

    // Whether a job's lines carry every field the given lines carry (PriceInventoryOutboxPolicy.CarriesEveryField).
    private static bool CarriesEveryField(string payloadJson, IReadOnlyCollection<Guid> priceRefusedOffers, IReadOnlyList<PriceInventoryPushLine> lines)
    {
        IReadOnlyList<PriceInventoryPushLine> held;
        try { held = JsonSerializer.Deserialize<PriceInventoryJobPayload>(payloadJson, JsonOptions)?.Lines ?? []; }
        catch (JsonException) { return false; }
        return PriceInventoryOutboxPolicy.CarriesEveryField(held, priceRefusedOffers, lines);
    }

    // The follow-ups of the values' key ({dedup}:superseded:{job}), each with whether it carries every field of the given lines.
    private async Task<IReadOnlyList<PriceInventoryOutboxPolicy.FollowUpHolder>> FollowUpsOfTheValuesAsync(Guid tenantId, string dedup, IReadOnlyList<PriceInventoryPushLine> lines, CancellationToken cancellationToken)
    {
        var prefix = dedup + PriceInventoryOutboxPolicy.SupersededMarker;
        var jobs = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.JobType == MarketplaceJobTypes.PriceInventorySync && x.JobDedupKey.StartsWith(prefix))
            .Select(x => new { x.Id, x.Status, x.LastErrorCode, x.CompletedAt, x.PayloadJson })
            .ToListAsync(cancellationToken);
        if (jobs.Count == 0) return [];
        var priceRefused = await PriceRefusedOffersAsync(tenantId, jobs.Select(x => x.Id).ToArray(), cancellationToken);
        return jobs.Select(x => new PriceInventoryOutboxPolicy.FollowUpHolder(x.Status, x.LastErrorCode, x.CompletedAt, null,
            CarriesEveryField(x.PayloadJson, priceRefused.GetValueOrDefault(x.Id, []), lines), IsFollowUp: true)).ToList();
    }

    // The offers of the given jobs' lines Trendyol refused for their price alone, by job: the poll's send-log row of such a line
    // is REJECTED with TrendyolPriceRefusal.Code (written on Trendyol only, for a line that carried a price).
    private async Task<Dictionary<Guid, HashSet<Guid>>> PriceRefusedOffersAsync(Guid tenantId, Guid[] jobIds, CancellationToken cancellationToken)
    {
        var rows = await db.PriceStockSendLogs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && jobIds.Contains(x.JobId) && x.Result == PriceStockSendResults.Rejected && x.ErrorCode == TrendyolPriceRefusal.Code)
            .Select(x => new { x.JobId, x.OfferId })
            .ToListAsync(cancellationToken);
        return rows.GroupBy(x => x.JobId).ToDictionary(group => group.Key, group => group.Select(x => x.OfferId).ToHashSet());
    }

    // IND-001: a dispatch a poll queued for its stale answer (source "superseded:{polled job}"): the polled job and the
    // moment of that answer (the dispatch was queued in the poll's own save, so its creation time is that moment).
    private sealed record FollowUp(Guid PolledJobId, DateTimeOffset StaleAnswerAt);

    private async Task<FollowUp?> FollowUpOfAsync(string? sourceEventId, Guid? jobId, CancellationToken cancellationToken)
    {
        if (jobId is not { } id || sourceEventId is null || !sourceEventId.StartsWith(StockProjectionOutboxPolicy.SupersededSourcePrefix, StringComparison.Ordinal)
            || !Guid.TryParseExact(sourceEventId[StockProjectionOutboxPolicy.SupersededSourcePrefix.Length..], "N", out var polledJobId)) return null;
        var queuedAt = await db.IntegrationJobs.AsNoTracking().Where(x => x.Id == id).Select(x => (DateTimeOffset?)x.CreatedAt).SingleOrDefaultAsync(cancellationToken);
        return queuedAt is { } at ? new(polledJobId, at) : null;
    }

    // Owner decision C: an automatic send waits (bounded) for an order read of the connection that started after the
    // change was queued, so an order placed before the change is taken off the panel before the absolute number goes out.
    // The job's own creation time is the change's time: the outbox queues it in the same save as the change.
    private async Task<JobExecutionResult?> OrderFreshnessWaitAsync(Guid tenantId, Guid connectionId, Guid? jobId, CancellationToken cancellationToken)
    {
        if (jobId is not { } id) return null;
        var changedAt = await db.IntegrationJobs.AsNoTracking().Where(x => x.Id == id).Select(x => (DateTimeOffset?)x.CreatedAt).SingleOrDefaultAsync(cancellationToken);
        var readsOrders = await db.ConnectionSyncPolicies.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == "ORDERS" && x.Enabled, cancellationToken);
        var cursor = await db.SyncCursors.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == OrderFreshnessGatePolicy.OrderReadCursor)
            .Select(x => new { x.LastAttemptAt, x.LastSuccessAt })
            .SingleOrDefaultAsync(cancellationToken);
        var maxWait = TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("MarketplaceSync:StockPush:OrderFreshnessMaxWaitSeconds", (int)OrderFreshnessGatePolicy.DefaultMaxWait.TotalSeconds), 0, 3_600));
        var now = timeProvider.GetUtcNow();
        var decision = OrderFreshnessGatePolicy.Decide(readsOrders && cursor is not null, changedAt, cursor?.LastAttemptAt, cursor?.LastSuccessAt, now, maxWait);
        // Webhook first: healthy order notifications cover the change once they have had time to arrive and every one
        // received has been ingested, without waiting for the (stretched) scheduled read.
        if (decision == OrderFreshnessDecision.Wait && OrderFreshnessGatePolicy.NotificationGraceElapsed(changedAt, now)
            && await ScheduledJobProducer.WebhookHealthyAsync(db, tenantId, connectionId, now, cancellationToken))
        {
            var notificationsPending = await db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId
                && (x.JobType == MarketplaceJobTypes.WebhookIngest || x.JobType == MarketplaceJobTypes.ShopifyWebhookIngest || x.JobType == MarketplaceJobTypes.HepsiburadaWebhookIngest)
                && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled), cancellationToken);
            decision = OrderFreshnessGatePolicy.Decide(readsOrders && cursor is not null, changedAt, cursor?.LastAttemptAt, cursor?.LastSuccessAt, now, maxWait, webhookHealthy: true, notificationsPending);
        }
        return decision == OrderFreshnessDecision.Wait
            ? JobExecutionResult.Deferred(OrderFreshnessGatePolicy.WaitCode, OrderFreshnessGatePolicy.WaitMessage, OrderFreshnessGatePolicy.RecheckDelay)
            : null;
    }

    // Whether an automatic stock write may go out on the connection at all; read once per reconcile pass
    // instead of once per candidate. A write policy without a row is off (owner decision A).
    private async Task<(JobExecutionResult? Blocked, StockProjectionDispatchDecision Decision)> StockProjectionGateAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId, cancellationToken);
        if (connection is null) return (JobExecutionResult.Blocked("CONNECTION_NOT_FOUND", "Bağlantı bulunamadı."), StockProjectionDispatchDecision.Skip);
        // Stock projection is an automatic write path. Stage manual writes remain
        // available, but an automatic projection must never enqueue a remote write
        // while the explicit external-write switch is off.
        var decision = !WritesEnabled(connection.SettingsJson) ? StockProjectionDispatchDecision.Skip : StockProjectionOutboxPolicy.Decide(
            await StrictWritePolicyEnabledAsync(tenantId, connectionId, MarketplaceExternalWritePolicies.Stock, cancellationToken),
            await StrictWritePolicyEnabledAsync(tenantId, connectionId, MarketplaceExternalWritePolicies.Price, cancellationToken));
        await ShadowGate("PriceStockService.StockProjectionGate", tenantId, connectionId, decision == StockProjectionDispatchDecision.Dispatch, cancellationToken, WriteGateStage.AutomaticDispatch);
        // Write gates, plan item 6 phase F2: WritePermission's AutomaticDispatch stage must also pass for the change to be dispatched
        // (MarketplaceSync:WriteGates:AutomaticDispatch:UseWritePermission); what is not dispatched stays as the gates above said it
        // (skipped, or held for the price policy with its issue).
        var verdict = await WriteGateDecision.DecideAsync(db, configuration, WriteGateFamily.AutomaticDispatch, "PriceStockService.StockProjectionGate", WriteGateStage.AutomaticDispatch,
            connection, decision == StockProjectionDispatchDecision.Dispatch, cancellationToken);
        return (null, verdict.Allowed ? StockProjectionDispatchDecision.Dispatch : decision == StockProjectionDispatchDecision.Dispatch ? StockProjectionDispatchDecision.Skip : decision);
    }

    private async Task<JobExecutionResult> DispatchStockProjectionVariant(Guid tenantId, Guid connectionId, Guid variantId, StockProjectionDispatchDecision decision, string correlationId, string trigger, CancellationToken cancellationToken, FollowUp? followUp = null)
    {
        if (decision == StockProjectionDispatchDecision.HoldForPricePolicy)
        {
            // The request would carry the price too; sending it with the price policy off could
            // overwrite a price the seller manages on the marketplace. The stock waits, visibly.
            await RecordIssue(tenantId, $"stock-projection-price-policy:{connectionId:N}", "STOCK_WRITE_HELD_PRICE_POLICY_DISABLED", "Stok değişikliği pazaryerine gönderilmedi: fiyat-stok isteği fiyatı da taşıdığı için fiyat dış yazma akışı da açık olmalı. Fiyat akışı açıldığında stok kontrol taramasıyla gönderilir.", cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return JobExecutionResult.Success();
        }
        var composer = Composer(ShadowObservations);
        var build = await composer.BuildAsync(tenantId, connectionId, new() { VariantId = variantId, Automatic = true }, cancellationToken);
        if (!build.Succeeded)
        {
            var code = build.Error!.Code;
            if (code == "INVENTORY_REQUIRED")
            {
                await RecordIssue(tenantId, $"price-inventory-inventory-required:{connectionId:N}", code, build.Error.Message, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
            }
            // An offer the user has to fix stays visible as an issue instead of a blocked job (G: no silent freeze).
            if (PriceInventoryOfferIssues.IsOfferProblem(code))
            {
                foreach (var invalid in composer.InvalidOffers)
                    await RecordOfferIssue(tenantId, connectionId, invalid.VariantId, invalid.Code, invalid.Message, cancellationToken);
                if (composer.InvalidOffers.Count == 0) await RecordOfferIssue(tenantId, connectionId, variantId, code, build.Error.Message, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
                return JobExecutionResult.Success();
            }
            if (!StockProjectionOutboxPolicy.IsSettledBuildFailure(code)) return JobExecutionResult.Blocked(code, build.Error.Message);
            // Already sent or not live on this connection: nothing to send now.
            return JobExecutionResult.Success();
        }
        return await QueueAutomaticPushAsync(tenantId, connectionId, build.Value!, variantId, correlationId, trigger, cancellationToken, followUp: followUp);
    }

    // One automatic PRICE_INVENTORY_SYNC job for a built draft (one variant's change or a reconcile batch). Offers the
    // build left out are reported; the offers it carries are fine again, so their offer issues close.
    // resendVariantIds: a PTT AVM family sent whole again after a send of its changed variants alone was not proven
    // (PttAvmPartialVariantPolicy); the job is rebuilt as a resend of those variants with the product's other cards.
    // followUp: the send of a poll's follow-up dispatch (IND-001). Every job of the same values decides first
    // (PriceInventoryOutboxPolicy.DecideFollowUp): one carrying every field that went after the stale answer or has not gone
    // yet absorbs it; one that ended refused (or failed within the hour) withholds it; otherwise it goes under its own key.
    private async Task<JobExecutionResult> QueueAutomaticPushAsync(Guid tenantId, Guid connectionId, PriceInventoryDraft draft, Guid? variantId, string correlationId, string trigger, CancellationToken cancellationToken, IReadOnlyList<Guid>? resendVariantIds = null, IReadOnlyList<string>? pttAvmPartialAllowed = null, bool holdFirstPrices = false, FollowUp? followUp = null)
    {
        foreach (var invalid in draft.InvalidOffers)
            await RecordOfferIssue(tenantId, connectionId, invalid.VariantId, invalid.Code, invalid.Message, cancellationToken);
        await ResolveOfferIssuesAsync(tenantId, connectionId, draft.Lines.Select(line => line.VariantId).Distinct().ToArray(), cancellationToken);
        var dedup = PriceInventoryOutboxPolicy.DedupKey(connectionId, draft.Lines);
        if (followUp is not null)
        {
            var followUpSends = await FollowUpDecisionAsync(tenantId, dedup, draft.Lines, followUp, cancellationToken) == PriceInventoryOutboxPolicy.FollowUpSendDecision.Send;
            // F2 slice 2: the model's counterpart of DecideFollowUp, measured only (OfferWriteShadow.Repeats.cs).
            await shadow.CompareRepeatRuleAsync(db, tenantId, connectionId, "FOLLOW_UP", draft.Lines, followUpSends, cancellationToken);
            if (!followUpSends)
            {
                await db.SaveChangesAsync(cancellationToken);
                return JobExecutionResult.Success();
            }
            dedup = PriceInventoryOutboxPolicy.SupersededSendDedupKey(dedup, followUp.PolledJobId);
        }
        var now = timeProvider.GetUtcNow();
        // A failed job of the same values gives up its key in the same save as the new job (Q-1/K-1).
        var existing = await db.IntegrationJobs.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.JobType == MarketplaceJobTypes.PriceInventorySync && x.JobDedupKey == dedup, cancellationToken);
        if (existing is not null)
        {
            // A failed job that left out a field this send carries (a refused price-only job beside a stock-only send of the same
            // values: the key does not name the omitted fields) said nothing of that field: it gives up its key (review of 7 Dec
            // 2026; before, the stock waited for a new value). So did a line Trendyol refused for its price alone, beside this
            // send's line of the same values without that price (YAZMA-B): its stock was not written either. A job still queued
            // or done keeps the key as before. Outside a follow-up's own send (DecideFollowUp judged those), the key is not given
            // up while a follow-up of the same values stands for them (FollowUpStandsForTheValues): queued, running, done or refused.
            var failedWithoutAField = !PriceInventoryOutboxPolicy.HoldsDedupKey(existing.Status)
                && !CarriesEveryField(existing.PayloadJson, (await PriceRefusedOffersAsync(tenantId, [existing.Id], cancellationToken)).GetValueOrDefault(existing.Id, []), draft.Lines)
                && (followUp is not null || !PriceInventoryOutboxPolicy.FollowUpStandsForTheValues(await FollowUpsOfTheValuesAsync(tenantId, dedup, draft.Lines, cancellationToken)));
            // A job that succeeded with these values gives its key up once another job sent the offer since
            // (PriceInventoryOutboxPolicy.SucceededSendStillStands: a safety stock round trip builds the same key again).
            var overwritten = existing.Status == JobStatus.Succeeded && !await PriceInventorySucceededHolder.StillStandsAsync(db, existing, draft.Lines, cancellationToken, now);
            var keepsKey = !failedWithoutAField && !overwritten && !PriceInventoryOutboxPolicy.AutomaticSendMayRetire(existing.Status, existing.LastErrorCode, existing.CompletedAt, now);
            // F2 slice 2: the model's counterpart of HoldsDedupKey, AutomaticSendMayRetire, FollowUpStandsForTheValues, measured only.
            await shadow.CompareRepeatRuleAsync(db, tenantId, connectionId, "EXISTING_KEY", draft.Lines, !keepsKey, cancellationToken);
            if (keepsKey)
            {
                await db.SaveChangesAsync(cancellationToken);
                return JobExecutionResult.Success();
            }
            existing.JobDedupKey = PriceInventoryOutboxPolicy.RetiredDedupKey(dedup, existing.Id); existing.BumpVersion();
        }
        var id = Guid.CreateVersion7();
        var jobPayload = JsonSerializer.Serialize(new PriceInventoryJobPayload(id, connectionId, "SUBMIT", draft.PayloadHash, draft.PayloadJson, draft.Lines, null, null, variantId, Automatic: true, Trigger: trigger,
            ResendVariantIds: resendVariantIds, ResendRideAlong: resendVariantIds is not null, PttAvmPartial: draft.PttAvmPartial, PttAvmPartialAllowed: pttAvmPartialAllowed, HoldFirstPrices: holdFirstPrices));
        var writeDelay = await ExternalWriteDelaySecondsAsync(tenantId, connectionId, MarketplaceExternalWritePolicies.Stock, cancellationToken);
        Jobs.JobEnqueuer.Add(db, new IntegrationJobRequest(tenantId, connectionId, MarketplaceJobTypes.PriceInventorySync, jobPayload, dedup, correlationId, now.AddSeconds(writeDelay)) { Id = id, Priority = JobPriorityPolicy.For(MarketplaceJobTypes.PriceInventorySync, userInitiated: true), MaxAttempts = 10, CreatedAt = now });
        await db.SaveChangesAsync(cancellationToken);
        return JobExecutionResult.Success();
    }

    private async Task ResolveOfferIssuesAsync(Guid tenantId, Guid connectionId, IReadOnlyCollection<Guid> variantIds, CancellationToken cancellationToken)
    {
        if (variantIds.Count == 0) return;
        var keys = variantIds.Select(variantId => PriceInventoryOfferIssues.Key(connectionId, variantId)).ToArray();
        var now = timeProvider.GetUtcNow();
        foreach (var issue in await db.OperationalIssues.Where(x => x.TenantId == tenantId && keys.Contains(x.DedupeKey) && x.Status != IssueStatus.Resolved).ToListAsync(cancellationToken))
        {
            issue.Status = IssueStatus.Resolved;
            issue.ResolvedAt = now;
        }
    }

    // F: the catch-up for every platform. One pass builds one batch of the offers whose price or stock was not sent
    // (the platform's own batch limit: Trendyol 1,000, N11 and Pazarama their request caps, Hepsiburada its upload
    // limit, PTT AVM 1,000 products) and queues one push, so the platform's request rate is one request per pass.
    // A pass waits while an automatic push of the connection is still on its way, and (decision C) until an order read
    // started after the pass was queued has finished. Offers it cannot send are reported, not a reason to stop.
    internal async Task<JobExecutionResult> ReconcileStock(Guid tenantId, Guid connectionId, string correlationId, Guid? jobId, CancellationToken cancellationToken)
    {
        try { return await ReconcileStockOnce(tenantId, connectionId, correlationId, jobId, cancellationToken); }
        finally { await RecordShadowAsync(tenantId, connectionId, cancellationToken); }
    }

    private async Task<JobExecutionResult> ReconcileStockOnce(Guid tenantId, Guid connectionId, string correlationId, Guid? jobId, CancellationToken cancellationToken)
    {
        // A round of a full stock run (its own chain, FullStockReconcilePolicy) does only the run's work, never the incremental one.
        if (await FullStockRunOfJobAsync(tenantId, jobId, cancellationToken) is { } fullRunId)
            return await FullStockChainAsync(tenantId, connectionId, fullRunId, jobId, correlationId, cancellationToken);
        var (blocked, decision) = await StockProjectionGateAsync(tenantId, connectionId, cancellationToken);
        if (blocked is not null || decision == StockProjectionDispatchDecision.Skip)
            return JobExecutionResult.SuccessWithNote("AUTOMATIC_WRITES_OFF", "Otomatik fiyat-stok yazması kapalı; bekleyen gönderim yapılmadı.");
        if (decision == StockProjectionDispatchDecision.HoldForPricePolicy)
        {
            // Nothing goes out while the price policy is off: one held candidate is enough to show the issue.
            var held = await db.ChannelOffers.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Status == "ACTIVE")
                .OrderBy(x => x.VariantId).Select(x => (Guid?)x.VariantId).FirstOrDefaultAsync(cancellationToken);
            if (held is { } heldVariant) await DispatchStockProjectionVariant(tenantId, connectionId, heldVariant, decision, correlationId, PriceStockSendTriggers.Reconcile, cancellationToken);
            return JobExecutionResult.Success();
        }
        if (await AutomaticPushInFlightAsync(tenantId, connectionId, cancellationToken))
            return JobExecutionResult.SuccessWithNote("PRICE_INVENTORY_PUSH_IN_FLIGHT", "Bağlantının önceki fiyat-stok gönderimi sürüyor; bekleyen gönderim bir sonraki turda devam edecek.");
        if (await OrderFreshnessWaitAsync(tenantId, connectionId, jobId, cancellationToken) is { } wait) return wait;

        var composer = Composer(ShadowObservations);
        // "Bekleyen Stok ve Fiyat Gönderimi" never sends a first-ever price by itself (plan of 2 Dec 2026, §9.4): such a price is
        // held (its stock goes alone) and goes with the owner or the next panel event, never from this pass. PTT AVM holds none
        // (owner, 3 Dec 2026: it takes no stock without its price; stock safety first). The catch-up pass sends PTT AVM
        // products whole (no partial variant sends). The job carries the rule, so its SUBMIT rebuilds the same request.
        var build = await composer.BuildAsync(tenantId, connectionId, new() { Automatic = true, PttAvmPartialAllowed = [], HoldFirstPrices = true }, cancellationToken);
        await RecordListingPendingAsync(tenantId, connectionId, composer.ListingPendingSkus, wholeConnection: true, cancellationToken);
        await NotifyFirstPricesHeldAsync(tenantId, connectionId, composer.FirstPricesHeld, cancellationToken);
        if (!build.Succeeded)
        {
            var code = build.Error!.Code;
            if (code == "INVENTORY_REQUIRED")
                await RecordIssue(tenantId, $"price-inventory-inventory-required:{connectionId:N}", code, build.Error.Message, cancellationToken);
            // Every offer the pass could send is one the user has to fix: each is reported by itself.
            foreach (var invalid in composer.InvalidOffers)
                await RecordOfferIssue(tenantId, connectionId, invalid.VariantId, invalid.Code, invalid.Message, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            if (StockProjectionOutboxPolicy.IsSettledBuildFailure(code) || code == "INVENTORY_REQUIRED" || PriceInventoryOfferIssues.IsOfferProblem(code)) return JobExecutionResult.Success();
            return JobExecutionResult.Blocked(code, build.Error.Message);
        }
        if (build.Value!.MissingInventorySkus.Count > 0)
            await RecordIssue(tenantId, $"price-inventory-inventory-required:{connectionId:N}", "INVENTORY_REQUIRED", PriceInventoryComposer.MissingInventoryMessage(build.Value.MissingInventorySkus), cancellationToken);
        // ReconciledAt is an observation watermark, not an enqueue timestamp. It is updated only when a remote catalog
        // read observes stock; a disabled, blocked, or merely queued write remains visible as stale until then.
        // Review of 2 Dec 2026: the catch-up scan is a resend of what did not go; on PTT AVM it never carries a product
        // partially (its job says so, so the build at SUBMIT is the same whole one).
        var pttAvm = string.Equals(await ConnectionPlatformCode(tenantId, connectionId, cancellationToken), PlatformCodes.PttAvm, StringComparison.OrdinalIgnoreCase);
        return await QueueAutomaticPushAsync(tenantId, connectionId, build.Value, null, correlationId, PriceStockSendTriggers.Reconcile, cancellationToken, pttAvmPartialAllowed: pttAvm ? [] : null, holdFirstPrices: true);
    }

    // The prices the retry pass held are not silent: one bell notice per connection and unchanged held set, on the nightly
    // run's channel and key family (FullStockReconcilePolicy.HeldSetKey), so the same set is never announced twice.
    private async Task NotifyFirstPricesHeldAsync(Guid tenantId, Guid connectionId, IReadOnlyCollection<Guid> held, CancellationToken cancellationToken)
    {
        if (held.Count == 0) return;
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId, cancellationToken);
        if (connection is null) return;
        await FullStockReconcileRuns.NotifyAsync(db, tenantId, connectionId, connection, FullStockReconcilePolicy.HeldSetKey(connectionId, FullStockReconcilePolicy.FirstPriceKeyKind, held),
            PanelNotificationSeverities.Warning, FullStockReconcilePolicy.FirstPriceTitle, FullStockReconcilePolicy.RetryFirstPriceMessage(held.Count), timeProvider.GetUtcNow(), cancellationToken);
    }

    // Variants a send left out because Hepsiburada has not shown their listing yet: one open issue per connection names
    // them ("onay bekliyor"), resolved once a send leaves none out.
    internal static string ListingPendingNote(IReadOnlyList<string> skus) =>
        $"Hepsiburada: {skus.Count:N0} varyant onay bekliyor (ürün eşleşti, satış listesinde henüz yok); fiyat ve stok gönderilmedi: {string.Join(", ", skus.Distinct(StringComparer.Ordinal).Take(20))}.";

    private async Task RecordListingPendingAsync(Guid tenantId, Guid connectionId, IReadOnlyList<string> skus, bool wholeConnection, CancellationToken cancellationToken)
    {
        var key = $"hepsiburada-listing-pending:{connectionId:N}";
        if (skus.Count > 0) await RecordIssue(tenantId, key, "HEPSIBURADA_LISTING_PENDING", ListingPendingNote(skus), cancellationToken);
        else if (wholeConnection && await db.OperationalIssues.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.DedupeKey == key && x.Status == IssueStatus.Open, cancellationToken))
            await ResolveIssue(tenantId, key, cancellationToken);
    }

    // An automatic price/stock push of the connection that is queued, running or retrying.
    private Task<bool> AutomaticPushInFlightAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId
            && x.JobType == MarketplaceJobTypes.PriceInventorySync && x.TriggerType != "user"
            && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled), cancellationToken);

    // A price/stock answer for one line: a code the marketplace does not know breaks the link, and an explicit
    // acceptance heals one a refusal broke. A code saved by hand after the push was sent is left alone.
    private async Task RecordPushedVariantLinkHealth(Guid tenantId, Guid connectionId, IReadOnlyDictionary<Guid, string> rejected, IReadOnlyCollection<Guid> accepted, DateTimeOffset? sentAt, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var since = sentAt ?? now;
        var broken = 0;
        foreach (var (variantId, reason) in rejected)
        {
            var safeReason = Short(reason, 200);
            var target = db.MarketplaceVariantLinks
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.VariantId == variantId && (x.HealthChangedAt == null || x.HealthChangedAt < since));
            // A second refusal for an unknown code breaks the link; the first only makes it suspect (still linked).
            broken += await target.Where(x => x.HealthStatus == MarketplaceVariantLinkHealth.Suspect)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.HealthStatus, MarketplaceVariantLinkHealth.Rejected)
                    .SetProperty(x => x.HealthReason, safeReason)
                    .SetProperty(x => x.HealthChangedAt, now), cancellationToken);
            await target.Where(x => x.HealthStatus == null || x.HealthStatus == MarketplaceVariantLinkHealth.Unverified)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.HealthStatus, MarketplaceVariantLinkHealth.Suspect)
                    .SetProperty(x => x.HealthReason, safeReason)
                    .SetProperty(x => x.HealthChangedAt, now), cancellationToken);
        }
        if (accepted.Count > 0)
            await db.MarketplaceVariantLinks
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && accepted.Contains(x.VariantId)
                    && (x.HealthStatus == MarketplaceVariantLinkHealth.Rejected || x.HealthStatus == MarketplaceVariantLinkHealth.Suspect))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.HealthStatus, (string?)null)
                    .SetProperty(x => x.HealthReason, (string?)null)
                    .SetProperty(x => x.HealthChangedAt, now), cancellationToken);
        if (broken > 0)
        {
            var platformCode = await ConnectionPlatformCode(tenantId, connectionId, cancellationToken);
            await RecordIssue(tenantId, $"variant-link-rejected:{connectionId}", "VARIANT_LINK_REJECTED",
                $"{MarketplacePlatformName(platformCode)}: {broken:N0} varyantın kodu fiyat-stok gönderiminde art arda iki kez pazaryerinde bulunamadı; bu varyantlara toplu fiyat ve stok gönderilmez. Kodu ürünün Varyant Eşleştirme penceresinden düzeltin.", cancellationToken);
        }
    }
}
