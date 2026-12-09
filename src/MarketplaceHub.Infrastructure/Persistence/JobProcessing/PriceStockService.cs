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

    private async Task<JobExecutionResult> SyncPriceInventoryOnce(Guid tenantId, Guid connectionId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        PriceInventoryJobPayload? payload;
        try { payload = JsonSerializer.Deserialize<PriceInventoryJobPayload>(payloadJson, JsonOptions); }
        catch (JsonException) { return JobExecutionResult.Blocked("PRICE_INVENTORY_PAYLOAD_INVALID", "Fiyat-stok işi payload sözleşmesini sağlamıyor."); }
        if (payload is null || payload.JobId == Guid.Empty || payload.ConnectionId != connectionId || string.IsNullOrWhiteSpace(payload.PayloadHash) || string.IsNullOrWhiteSpace(payload.PayloadJson)) return JobExecutionResult.Blocked("PRICE_INVENTORY_PAYLOAD_INVALID", "Fiyat-stok işi zorunlu alanları eksik.");
        shadowJobId = payload.JobId;
        var job = await db.IntegrationJobs.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == payload.JobId && x.ConnectionId == connectionId && x.JobType == MarketplaceJobTypes.PriceInventorySync, cancellationToken);
        if (job is null) return JobExecutionResult.Blocked("PRICE_INVENTORY_STATE_MISSING", "Fiyat-stok işi bulunamadı.");
        var phase = payload.Phase.Trim().ToUpperInvariant();
        if (phase == "SUBMIT")
        {
            if (payload.Trigger == PriceStockSendTriggers.FullReconcile && await StoppedFullStockBatchAsync(tenantId, job, cancellationToken) is { } stopped) return stopped;
            var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId, cancellationToken);
            if (connection is null) return JobExecutionResult.Blocked("CONNECTION_NOT_FOUND", "Bağlantı bulunamadı.");
            // The SIT inventory upload of a STAGE Hepsiburada connection is a manual Stage operation: it is
            // not gated by the write switches (the adapter allows it only as a manual operational Stage
            // write with PRICE_WRITE/INVENTORY_WRITE evidence) and it is built from the imported offers.
            var hepsiburadaStageManual = HepsiburadaStageCertificationPolicy.IsManualStagePriceInventory(connection, payload.Manual);
            if (!hepsiburadaStageManual && !WritesEnabled(connection.SettingsJson))
                return JobExecutionResult.Blocked("EXTERNAL_WRITES_DISABLED", "Dış yazma kapalı olduğu için fiyat-stok gönderimi çalıştırılmadı.");
            // Every platform's request carries price and stock together (Trendyol's too), so an
            // automatic send needs both policies; a manual send is guarded by the connection switch alone.
            foreach (var writePolicy in PriceInventoryOutboxPolicy.RequiredWritePolicies(payload.Manual, connection.PlatformCode))
            {
                if (writePolicy == MarketplaceExternalWritePolicies.Manual)
                {
                    if (!await PttAvmManualWritesAllowedAsync(tenantId, connectionId, cancellationToken))
                        return JobExecutionResult.Blocked(PttAvmManualWritePolicy.DisabledCode, PttAvmManualWritePolicy.DisabledMessage);
                    continue;
                }
                // An automatic send needs a policy someone switched on; a missing row is off (owner decision A).
                var policyOpen = payload.Automatic
                    ? await StrictWritePolicyEnabledAsync(tenantId, connectionId, writePolicy, cancellationToken)
                    : await ExternalWritePolicyEnabledAsync(tenantId, connectionId, writePolicy, cancellationToken);
                if (!policyOpen)
                    return JobExecutionResult.Blocked("EXTERNAL_WRITE_POLICY_DISABLED", writePolicy == MarketplaceExternalWritePolicies.Stock ? "Stok dış yazma akışı kapalı; pazar yeri isteği gönderilmedi." : "Fiyat dış yazma akışı kapalı; pazar yeri isteği gönderilmedi.");
            }
            // A stock resend the owner started (StockResendPolicy) takes the automatic send's order guard (decision C): an
            // order placed before it is taken off the panel stock before the absolute number goes out.
            var resend = payload.ResendVariantIds is { Count: > 0 } resendIds ? resendIds : null;
            if (resend is not null && await OrderFreshnessWaitAsync(tenantId, connectionId, job.Id, cancellationToken) is { } orderWait) return orderWait;
            var jobComposer = Composer(ShadowRebuild);
            var current = hepsiburadaStageManual
                ? await jobComposer.BuildHepsiburadaStageAsync(tenantId, connectionId, cancellationToken, payload.VariantId)
                : await RebuildAsync(jobComposer, tenantId, connectionId, payload, resend, cancellationToken);
            // A scheduled full reconciliation batch checks its prices again at the moment it is sent: a price edited since the
            // round that would be a first-ever price or beyond the bound is held (PTT AVM: its product stays out).
            if (payload.GuardPrices && resend is not null && current.Succeeded && current.Value!.Lines.Count > 0)
            {
                var bad = await FullStockReconcileRuns.ScheduledViolationsAsync(db, tenantId, current.Value.Lines, configuration, cancellationToken, connection.PlatformCode);
                bad.ExceptWith(payload.PriceHeldVariantIds ?? []);
                if (bad.Count > 0)
                {
                    IReadOnlyCollection<Guid> guardHeld = bad;
                    if (string.Equals(connection.PlatformCode, "PTTAVM", StringComparison.OrdinalIgnoreCase))
                    {
                        var products = current.Value.Lines.GroupBy(line => line.ExternalVariantId ?? line.Barcode).Where(group => group.Any(line => bad.Contains(line.VariantId))).SelectMany(group => group.Select(line => line.VariantId)).ToHashSet();
                        resend = resend.Where(variant => !products.Contains(variant)).ToArray();
                        guardHeld = products;
                    }
                    else payload = payload with { PriceHeldVariantIds = [.. (payload.PriceHeldVariantIds ?? []).Union(bad)] };
                    // FS-4: what the check held is named on the job, so the run counts it held once (FullStockChainAsync).
                    payload = payload with { ResendVariantIds = resend, GuardHeldVariantIds = [.. (payload.GuardHeldVariantIds ?? []).Union(guardHeld)] };
                    job.PayloadJson = JsonSerializer.Serialize(payload); job.PayloadHash = Hash(job.PayloadJson);
                    await db.SaveChangesAsync(cancellationToken);
                    jobComposer = Composer(ShadowRebuild);
                    current = resend.Count == 0
                        ? ServiceResult<PriceInventoryDraft>.Fail("NO_EXTERNAL_CHANGES", "Fiyatı onay bekleyen ürünler gönderilmedi.", 422)
                        : await RebuildAsync(jobComposer, tenantId, connectionId, payload, resend, cancellationToken);
                }
            }
            await RecordListingPendingAsync(tenantId, connectionId, jobComposer.ListingPendingSkus, payload.VariantId is null && payload.ProductId is null && resend is null, cancellationToken);
            if (!current.Succeeded)
            {
                // Everything left out waits for its Hepsiburada listing: the job says so instead of a plain success.
                if (current.Error!.Code == "NO_EXTERNAL_CHANGES" && jobComposer.ListingPendingSkus.Count > 0)
                    return JobExecutionResult.SuccessWithNote("HEPSIBURADA_LISTING_PENDING", ListingPendingNote(jobComposer.ListingPendingSkus));
                if (current.Error!.Code == "NO_EXTERNAL_CHANGES") return JobExecutionResult.Success();
                if (current.Error.Code == "INVENTORY_REQUIRED")
                {
                    await RecordIssue(tenantId, $"price-inventory-inventory-required:{connectionId:N}", current.Error.Code, current.Error.Message, cancellationToken);
                    await db.SaveChangesAsync(cancellationToken);
                }
                return JobExecutionResult.Blocked(current.Error.Code, current.Error.Message);
            }
            // Offers without a MAIN stock row are left out of the request; they stay visible as an issue.
            if (current.Value!.MissingInventorySkus.Count > 0)
                await RecordIssue(tenantId, $"price-inventory-inventory-required:{connectionId:N}", "INVENTORY_REQUIRED", PriceInventoryComposer.MissingInventoryMessage(current.Value.MissingInventorySkus), cancellationToken);
            var isPttAvmSend = string.Equals(connection.PlatformCode, "PTTAVM", StringComparison.OrdinalIgnoreCase);
            var draft = current.Value!;
            if (!string.Equals(draft.PayloadHash, payload.PayloadHash, StringComparison.Ordinal))
            {
                // Review of 2 Dec 2026: a PTT AVM request that carried products partially (or would now) and met a changed
                // partial-send state (unsafe, paused, the trial's lease, a new limit) goes whole now with the panel's stock and
                // prices, instead of waiting for the catch-up scan. Nothing to review: the path simply fell back.
                if (resend is null && isPttAvmSend && (payload.PttAvmPartial is not null || draft.PttAvmPartial is not null) && payload.PttAvmPartialAllowed is not { Count: 0 })
                {
                    payload = payload with { PttAvmPartialAllowed = [], PttAvmChecks = null };
                    // A lease an earlier attempt of this job took is given back: nothing of this request is checked now.
                    await ReleasePttAvmCheckLeaseAsync(tenantId, connectionId, job.Id, cancellationToken);
                    var whole = await RebuildAsync(Composer(ShadowRebuild), tenantId, connectionId, payload, resend, cancellationToken);
                    if (!whole.Succeeded) return whole.Error!.Code == "NO_EXTERNAL_CHANGES" ? JobExecutionResult.Success() : JobExecutionResult.Blocked(whole.Error.Code, whole.Error.Message);
                    draft = whole.Value!;
                }
                else if (resend is null) return JobExecutionResult.Blocked("PRICE_INVENTORY_SUPERSEDED", "Fiyat veya stok yeni bir sürüme geçti; eski payload uzak sisteme gönderilmedi.");
                // A resend sends the panel's stock as it is now: an order deducted while it waited changes the quantity, and
                // the request is rebuilt for the same variants instead of being dropped.
                payload = payload with { PayloadHash = draft.PayloadHash, PayloadJson = draft.PayloadJson, Lines = draft.Lines };
                job.PayloadJson = JsonSerializer.Serialize(payload); job.PayloadHash = Hash(job.PayloadJson);
            }
            // PTT AVM: the products this request carries with their changed variants alone, as built now, each read on PTT AVM
            // before the request goes (PttAvmPartialVariantPolicy); one that cannot be read, or a request that cannot take the
            // connection's check lease, goes whole.
            if (isPttAvmSend)
            {
                payload = payload with { PttAvmPartial = draft.PttAvmPartial };
                (payload, var partialOnly) = await PreparePttAvmPartialChecksAsync(tenantId, connectionId, job, payload, correlationId, cancellationToken);
                if (partialOnly is not null)
                {
                    payload = payload with { PttAvmPartialAllowed = partialOnly };
                    var rebuilt = await RebuildAsync(Composer(ShadowRebuild), tenantId, connectionId, payload, resend, cancellationToken);
                    if (!rebuilt.Succeeded)
                    {
                        await ReleasePttAvmCheckLeaseAsync(tenantId, connectionId, job.Id, cancellationToken);
                        return rebuilt.Error!.Code == "NO_EXTERNAL_CHANGES" ? JobExecutionResult.Success() : JobExecutionResult.Blocked(rebuilt.Error.Code, rebuilt.Error.Message);
                    }
                    var carried = rebuilt.Value!.PttAvmPartial ?? [];
                    var checks = (payload.PttAvmChecks ?? []).Where(check => carried.Any(product => string.Equals(product.ProductCode, check.ProductCode, StringComparison.OrdinalIgnoreCase))).ToList();
                    if (checks.Count == 0) await ReleasePttAvmCheckLeaseAsync(tenantId, connectionId, job.Id, cancellationToken);
                    payload = payload with { PayloadHash = rebuilt.Value.PayloadHash, PayloadJson = rebuilt.Value.PayloadJson, Lines = rebuilt.Value.Lines, PttAvmPartial = rebuilt.Value.PttAvmPartial, PttAvmChecks = checks.Count > 0 ? checks : null };
                }
                // Review of 3 Dec 2026: a family priced apart went whole without a read; the job names it beside the reads.
                if (draft.PttAvmMixedPrices is { Count: > 0 } mixed)
                {
                    var known = payload.PttAvmReadFallbacks ?? [];
                    var added = mixed.Where(code => !known.Any(x => x.Reason == PttAvmReadFallbackReasons.MixedPrices && string.Equals(x.ProductCode, code, StringComparison.OrdinalIgnoreCase)))
                        .Select(code => new PttAvmReadFallback(code, PttAvmReadFallbackReasons.MixedPrices, null, 0, draft.Lines.Count(line => string.Equals(line.ExternalVariantId, code, StringComparison.OrdinalIgnoreCase)), 0, PttAvmReadValueStates.Unread, PttAvmReadValueStates.Unread, null, false))
                        .ToList();
                    if (added.Count > 0) payload = payload with { PttAvmReadFallbacks = [.. known, .. added] };
                }
                job.PayloadJson = JsonSerializer.Serialize(payload); job.PayloadHash = Hash(job.PayloadJson);
                await db.SaveChangesAsync(cancellationToken);
            }
            // Price and stock are sent as absolute values (Shopify sets stock against the quantity it reads
            // first), and the payload is the current one (checked above). A send whose outcome is unknown,
            // for example cut off by a deploy, is therefore sent again instead of waiting for review.
            // Unlike every other write, any record (open, unresolved or done) is opened again and the values sent again.
            var effect = await effectGuard.FindAsync(tenantId, MarketplaceJobTypes.PriceInventorySync, job.EffectIdempotencyKey, cancellationToken);
            if (effect is null) effect = effectGuard.New(tenantId, MarketplaceJobTypes.PriceInventorySync, job.EffectIdempotencyKey);
            // A record left by an earlier job of the same values (one that gave up its key) is opened again.
            else { effect.CompletedAt = null; effect.Outcome = null; }
            var send = await effectGuard.SendAsync(effect, () =>
            {
                TrackRequest();
                return inventoryPrice.PushPriceAndInventoryAsync(Context(tenantId, connectionId, correlationId, job.EffectIdempotencyKey) with { Operation = hepsiburadaStageManual ? IntegrationOperation.Manual : IntegrationOperation.Automatic }, payload.PayloadJson, cancellationToken);
            }, cancellationToken);
            var submit = send.Result;
            if (!send.Accepted)
            {
                TrackResultFailure(submit.Error);
                // An unclear answer resends the same absolute values instead of waiting for review; the record stays open
                // until then. PTT AVM refuses the same request again within five minutes, so its resend waits past that window.
                if (send.Outcome == ExternalEffectSendOutcome.Uncertain)
                {
                    var unknown = $"Fiyat-stok çağrısının sonucu kesinleşmedi; aynı değerler yeniden gönderilecek. Pazaryeri cevabı: {submit.Error!.Code} (HTTP {submit.Error.HttpStatus?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "yok"}) {submit.Error.SafeMessage}";
                    // CV-2 (scan of 2 Dec 2026): the last attempt's unclear answer ends the job (dead), and nothing follows
                    // to log it: its lines are logged as unknown, so the send log shows what was tried.
                    if (job.AttemptCount >= job.MaxAttempts)
                    {
                        await DropUnclearSendRowsAsync(tenantId, job.Id, cancellationToken);
                        await PriceStockSendLogRecorder.AddAsync(db, tenantId, connectionId, connection.PlatformCode, job, payload, submit.Error.RemoteRequestId, timeProvider.GetUtcNow(), PriceStockSendResults.Unknown, OutcomeUnknownCode, Short(unknown, 500), cancellationToken);
                        await db.SaveChangesAsync(cancellationToken);
                    }
                    return JobExecutionResult.Retry(OutcomeUnknownCode, unknown, connection.PlatformCode == "PTTAVM" ? TimeSpan.FromMinutes(6) : TimeSpan.FromSeconds(30), submit.Error!.RemoteRequestId);
                }
                effectGuard.Release(effect);
                // A refused request is logged once the refusal is final; one to be sent again is logged by the send that follows.
                var refusal = JobExecutionResult.FromAdapterError(submit.Error!);
                if (!IsRepeatRequestRefusal(submit.Error!) && refusal.Kind != JobCompletionKind.Retry)
                {
                    await DropUnclearSendRowsAsync(tenantId, job.Id, cancellationToken);
                    await PriceStockSendLogRecorder.AddAsync(db, tenantId, connectionId, connection.PlatformCode, job, payload, submit.Error!.RemoteRequestId, timeProvider.GetUtcNow(), PriceStockSendResults.Failed, submit.Error.Code, submit.Error.SafeMessage, cancellationToken);
                }
                await db.SaveChangesAsync(cancellationToken);
                // Trendyol (15 minutes) and PTT AVM (five) refuse a request identical to one they took a moment ago. When
                // every value equals the one the marketplace last confirmed, it already holds them; otherwise the same
                // request goes again once the window has passed (the earlier one's outcome is not known here).
                if (IsRepeatRequestRefusal(submit.Error!))
                {
                    if (await SettleRepeatedPriceInventoryAsync(tenantId, connectionId, payload.Lines, cancellationToken))
                    {
                        const string heldNote = "Pazar yeri aynı isteği kısa süre önce almıştı; değerler son onaylanan değerlerle aynı olduğu için gönderilmiş sayıldı.";
                        await DropUnclearSendRowsAsync(tenantId, job.Id, cancellationToken);
                        await PriceStockSendLogRecorder.AddAsync(db, tenantId, connectionId, connection.PlatformCode, job, payload, submit.Error!.RemoteRequestId, timeProvider.GetUtcNow(), PriceStockSendResults.Unchanged, submit.Error.Code, heldNote, cancellationToken);
                        await db.SaveChangesAsync(cancellationToken);
                        return JobExecutionResult.SuccessWithNote(submit.Error!.Code, heldNote);
                    }
                    return refusal with { BackOffConnection = false };
                }
                return refusal;
            }
            var op = send.Value;
            var next = payload with { Phase = "POLL", ExternalOperationId = op.ExternalOperationId, SubmittedAt = op.SubmittedAt };
            job.PayloadJson = JsonSerializer.Serialize(next); job.PayloadHash = Hash(job.PayloadJson);
            await DropUnclearSendRowsAsync(tenantId, job.Id, cancellationToken);
            await PriceStockSendLogRecorder.AddAsync(db, tenantId, connectionId, connection.PlatformCode, job, payload, op.ExternalOperationId, timeProvider.GetUtcNow(), PriceStockSendResults.Submitted, null, null, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return JobExecutionResult.Retry("PRICE_INVENTORY_BATCH_PENDING", "Fiyat-stok batch sonucu bekleniyor.", TimeSpan.FromSeconds(15), op.ExternalOperationId);
        }
        if (phase != "POLL" || string.IsNullOrWhiteSpace(payload.ExternalOperationId) || payload.SubmittedAt is null) return JobExecutionResult.Blocked("PRICE_INVENTORY_PHASE_INVALID", "Fiyat-stok işi bilinmeyen bir fazda.");
        var platformCode = await ConnectionPlatformCode(tenantId, connectionId, cancellationToken);
        // Pazarama may answer a batch up to four hours late, so it is waited for eight; the others for four.
        var pollDeadline = PriceInventorySendPolicy.PollDeadline(platformCode);
        if (timeProvider.GetUtcNow() - payload.SubmittedAt.Value > pollDeadline) return await SettleSendLogAsync(tenantId, job.Id, payload, PriceStockSendResults.Unknown, JobExecutionResult.ManualReview("PRICE_INVENTORY_BATCH_EXPIRED", $"Fiyat-stok batch sonucu {pollDeadline.TotalHours:0} saatlik pencerede alınamadı.", payload.ExternalOperationId), cancellationToken);
        TrackRequest();
        var operation = await products.GetOperationAsync(Context(tenantId, connectionId, correlationId, $"{job.EffectIdempotencyKey}:poll"), payload.ExternalOperationId, cancellationToken);
        if (!operation.IsSuccess)
        {
            TrackResultFailure(operation.Error);
            var readFailure = JobExecutionResult.FromAdapterError(operation.Error!);
            return readFailure.Kind == JobCompletionKind.Retry ? readFailure : await SettleSendLogAsync(tenantId, job.Id, payload, PriceStockSendResults.Unknown, readFailure, cancellationToken);
        }
        TrackReceived();
        if (operation.Value!.Status.Equals("IN_PROGRESS", StringComparison.OrdinalIgnoreCase)) return JobExecutionResult.Retry("PRICE_INVENTORY_BATCH_PENDING", "Fiyat-stok batch sonucu bekleniyor.", TimeSpan.FromSeconds(20), payload.ExternalOperationId);
        if (operation.Value.Status.Equals("REJECTED", StringComparison.OrdinalIgnoreCase)) return await SettleSendLogAsync(tenantId, job.Id, payload, PriceStockSendResults.Rejected, JobExecutionResult.Blocked("PRICE_INVENTORY_REJECTED", "Pazar yeri fiyat-stok isteğini satır sonucu vermeden tamamen reddetti; fiyat ve stok değerlerini kontrol edin.", payload.ExternalOperationId), cancellationToken);
        if (!operation.Value.Status.Equals("COMPLETED", StringComparison.OrdinalIgnoreCase)) return await SettleSendLogAsync(tenantId, job.Id, payload, PriceStockSendResults.Unknown, JobExecutionResult.ManualReview("PRICE_INVENTORY_BATCH_STATUS_UNKNOWN", "Fiyat-stok batch servisi tanınmayan durum döndürdü.", payload.ExternalOperationId), cancellationToken);
        var isHepsiburada = string.Equals(platformCode, "HEPSIBURADA", StringComparison.OrdinalIgnoreCase);
        var isPttAvm = string.Equals(platformCode, "PTTAVM", StringComparison.OrdinalIgnoreCase);
        var isTrendyol = string.Equals(platformCode, "TRENDYOL", StringComparison.OrdinalIgnoreCase);
        // Hepsiburada takes the adapter's inventory-upload cap (1000; 4000 was never confirmed). PTT AVM lines are the variants
        // sent: up to 1000 products of up to 100 variants each.
        var maximumLineCount = isHepsiburada ? HepsiburadaHttpClient.MaxInventoryUploadItems : isPttAvm ? PttAvmPriceInventoryRules.MaxItemsPerRequest * PttAvmPriceInventoryRules.MaxVariantsPerProduct : string.Equals(platformCode, "PAZARAMA", StringComparison.OrdinalIgnoreCase) ? PazaramaPriceInventoryRules.MaxItemsPerRequest : 1000;
        var duplicateKeys = isHepsiburada
            ? payload.Lines.Select(x => x.MerchantSku).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).Count()
            : payload.Lines.Select(x => x.Barcode).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        if (payload.Lines.Count == 0 || payload.Lines.Count > maximumLineCount || duplicateKeys != payload.Lines.Count)
            return await SettleSendLogAsync(tenantId, job.Id, payload, PriceStockSendResults.Unknown, JobExecutionResult.ManualReview("PRICE_INVENTORY_PAYLOAD_INVALID", "Fiyat-stok job satırları eksik, yinelenen veya limit dışı."), cancellationToken);
        var offerIds = payload.Lines.Select(x => x.OfferId).ToArray();
        var offers = await db.ChannelOffers.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && offerIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, cancellationToken);
        if (offers.Count != payload.Lines.Count) return await SettleSendLogAsync(tenantId, job.Id, payload, PriceStockSendResults.Unknown, JobExecutionResult.ManualReview("PRICE_INVENTORY_STATE_INCOMPLETE", "Fiyat-stok uzlaştırmasında teklif kayıtları eksik."), cancellationToken);
        var variantIds = payload.Lines.Select(x => x.VariantId).Distinct().ToArray();
        var inventory = await db.InventoryItems.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.LocationCode == "MAIN" && variantIds.Contains(x.VariantId))
            .ToDictionaryAsync(x => x.VariantId, cancellationToken);
        if (inventory.Count != variantIds.Length) return await SettleSendLogAsync(tenantId, job.Id, payload, PriceStockSendResults.Unknown, JobExecutionResult.ManualReview("PRICE_INVENTORY_STATE_INCOMPLETE", "Fiyat-stok uzlaştırmasında MAIN stok projection kayıtları eksik."), cancellationToken);
        // Each line is judged on its own: a line whose price or stock changed while the batch was polled keeps the
        // marketplace's answer for what it sent (LastSent*), while only the marks still naming its versions move on; the
        // other lines are recorded as usual. Before, one changed line threw away the answer of the whole batch.
        bool StockCurrent(PriceInventoryPushLine line) => PriceInventorySendPolicy.StockCurrent(line, inventory[line.VariantId].ProjectionVersion, offers[line.OfferId].SafetyStock);
        bool PriceCurrent(PriceInventoryPushLine line) => PriceInventorySendPolicy.PriceCurrent(line, offers[line.OfferId].PriceVersion);
        var lineByBarcode = operation.Value.Lines.Where(x => !string.IsNullOrWhiteSpace(x.ExternalKey)).GroupBy(x => x.ExternalKey, StringComparer.OrdinalIgnoreCase).ToDictionary(x => x.Key, x => x.Last(), StringComparer.OrdinalIgnoreCase);
        if (isHepsiburada && operation.Value.Lines.Any(remoteLine => !payload.Lines.Any(localLine =>
                string.Equals(localLine.MerchantSku, remoteLine.ExternalKey, StringComparison.OrdinalIgnoreCase)
                || string.Equals(localLine.HepsiburadaSku, remoteLine.ExternalKey, StringComparison.OrdinalIgnoreCase))))
            return await SettleSendLogAsync(tenantId, job.Id, payload, PriceStockSendResults.Unknown, JobExecutionResult.ManualReview("PRICE_INVENTORY_BATCH_CONTRACT_INVALID", "Hepsiburada fiyat-stok sonucu gönderilmeyen bir merchantSku/hbSku içeriyor.", payload.ExternalOperationId), cancellationToken);
        // PTT AVM: the products sent with their changed variants alone are read again before anything is recorded, so a read
        // that fails leaves the job waiting to read again instead of judging, or writing, on no evidence.
        var (pttAvmAfter, verifyWait) = isPttAvm ? await ReadPttAvmAfterAsync(tenantId, connectionId, job, payload, correlationId, cancellationToken) : (null, null);
        if (verifyWait is not null) return verifyWait;
        // The request's log rows, settled line by line below and saved with the offers.
        var sendLog = await PriceStockSendLogRecorder.PendingAsync(db, tenantId, job.Id, payload.ExternalOperationId, timeProvider.GetUtcNow(), cancellationToken);
        if (string.Equals(platformCode, "PAZARAMA", StringComparison.OrdinalIgnoreCase))
            return await RecordPazaramaPriceInventory(tenantId, connectionId, job.Id, payload, offers, lineByBarcode, sendLog, StockCurrent, PriceCurrent, cancellationToken);
        var success = 0; var failed = 0; var superseded = 0; var uncertain = 0; var notSent = 0;
        var movedMarks = new List<MovedMark>();
        var confirmedOffers = new HashSet<Guid>();
        var unknownCodes = new Dictionary<Guid, string>();
        var confirmedCodes = new List<Guid>();
        var succeededVariants = new HashSet<Guid>();
        // The codes whose stock this answer got through: their "not sent" record (NotSentIssueKey) closes.
        var stockThrough = new List<string>();
        // The connection's open refused-price marks (TrendyolPriceRefusal), read once for the whole answer.
        var refusedPrices = isTrendyol ? await TrendyolPriceRefusal.OpenIssuesAsync(db, tenantId, connectionId, cancellationToken) : [];
        foreach (var line in payload.Lines)
        {
            var found = isHepsiburada
                ? line.MerchantSku is not null && lineByBarcode.TryGetValue(line.MerchantSku, out var remoteLineByMerchantSku)
                    ? (Found: true, Remote: remoteLineByMerchantSku)
                    : line.HepsiburadaSku is not null && lineByBarcode.TryGetValue(line.HepsiburadaSku, out var remoteLineByHbSku)
                        ? (Found: true, Remote: remoteLineByHbSku)
                        : (Found: false, Remote: (RemoteOperationLine?)null)
                : lineByBarcode.TryGetValue(isPttAvm ? line.ExternalVariantId ?? line.Barcode : line.Barcode, out var remoteLineByBarcode)
                    ? (Found: true, Remote: remoteLineByBarcode)
                    : (Found: false, Remote: (RemoteOperationLine?)null);
            // A line the answer does not name (Trendyol, n11, PTT AVM; Pazarama is judged below in its own way) is
            // neither applied nor refused: it stays uncertain (UNKNOWN), is not recorded as sent, so the same values go
            // again with the next send, and the job asks for a look. The lines the answer names are recorded as usual.
            // Only Hepsiburada lists the refused lines alone, so there a line left out was applied (its API says so).
            if (!found.Found && !isHepsiburada)
            {
                uncertain++;
                var missingCode = isPttAvm ? "PTTAVM_TRACKING_LINE_MISSING" : "PRICE_INVENTORY_LINE_UNCONFIRMED";
                var missingKey = isPttAvm ? line.ExternalVariantId ?? line.Barcode : line.Barcode;
                var missing = $"Pazar yeri fiyat-stok sonucu {missingKey} için satır vermedi; {line.Barcode} için sonuç belirsiz, gönderilmiş sayılmadı.";
                await RecordIssue(tenantId, $"price-inventory:{connectionId}:{missingKey}:{missingCode}", missingCode, missing, cancellationToken);
                sendLog.Settle(line, PriceStockSendResults.Unknown, missingCode, missing);
                continue;
            }
            // A Hepsiburada upload that failed as a whole proves nothing of the lines it leaves out: they are not recorded
            // as sent, so the same values go again with the next send. A split request judges each line by its own half
            // (a line went to the listing upload when it carried a price, to the stock upload when it did not).
            var halfUnconfirmed = operation.Value.UnconfirmedPart == (line.PriceOmitted ? RemoteOperationParts.StockOnly : RemoteOperationParts.Priced);
            if (!found.Found && (operation.Value.UnlistedLinesUnconfirmed || halfUnconfirmed))
            {
                failed++;
                var unconfirmed = $"Pazar yeri fiyat-stok yüklemesi başarısız döndü ve {line.Barcode} için satır sonucu vermedi; gönderilmiş sayılmadı.";
                await RecordIssue(tenantId, $"price-inventory:{connectionId}:{line.Barcode}:PRICE_INVENTORY_UPLOAD_FAILED", "PRICE_INVENTORY_UPLOAD_FAILED", unconfirmed, cancellationToken);
                sendLog.Settle(line, PriceStockSendResults.Failed, "PRICE_INVENTORY_UPLOAD_FAILED", unconfirmed);
                continue;
            }
            var offer = offers[line.OfferId];
            // ADAPTOR-DIGER-1: a send cut off part-way names the lines it never sent (NOT_SENT): failed, not refused, the
            // offer's marks stay, so the same values go again (the automatic send an hour later, PriceInventorySucceededHolder).
            // Review of 8 Dec 2026: a problem record per code says so, counted on every cut and closed once the stock goes, so a
            // cut that never passes (a lasting refusal) is in Sorunlar instead of hiding behind a succeeded job.
            if (found.Found && found.Remote!.Retryable && string.Equals(found.Remote.Status, NotSentLineStatus, StringComparison.Ordinal))
            {
                notSent++;
                sendLog.Settle(line, PriceStockSendResults.Failed, NotSentRowCode, "Gönderim yarıda kesildi; bu satır pazaryerine gönderilmedi, aynı değerler sonraki gönderimde yeniden gidecek.");
                await RecordNotSentIssueAsync(tenantId, connectionId, line, $"Fiyat-stok gönderimi yarıda kesildi; {line.Barcode} için fiyat ve stok gönderilmedi ({SafeCode(found.Remote.ErrorCode) ?? "neden bildirilmedi"}). Otomatik gönderim bir saat sonra yeniden dener.", cancellationToken);
                continue;
            }
            // A line whose price was written before its stock write was cut off: the price mark moves on (where it still
            // names the price the line carried), the stock mark stays, so the stock goes again with the next send.
            if (found.Found && string.Equals(found.Remote!.ErrorCode, PriceOnlyAppliedCode, StringComparison.Ordinal))
            {
                notSent++;
                if (PriceCurrent(line) && !line.PriceHeld && !line.PriceOmitted)
                {
                    offer.LastPriceHash = line.PriceHash;
                    PriceInventorySendPolicy.RecordSent(offer, line with { QuantityOmitted = true }, payload.SubmittedAt ?? timeProvider.GetUtcNow());
                    offer.BumpVersion();
                }
                sendLog.Settle(line, PriceStockSendResults.Failed, PriceOnlyAppliedCode, "Fiyat yazıldı, stok gönderilmedi; stok sonraki gönderimde yeniden gidecek.");
                await RecordNotSentIssueAsync(tenantId, connectionId, line, $"Fiyat-stok gönderimi yarıda kesildi; {line.Barcode} için fiyat yazıldı, stok gönderilmedi. Otomatik gönderim bir saat sonra yeniden dener.", cancellationToken);
                continue;
            }
            // Shopify wrote the stock and refused the price (review of 18 Nov 2026: a price never holds the stock back): the
            // stock mark moves on, the price mark stays, so the price is tried again with the next send.
            if (found.Found && string.Equals(found.Remote!.ErrorCode, StockOnlyAppliedCode, StringComparison.Ordinal))
            {
                failed++;
                if (StockCurrent(line) && !line.StockHeld && !line.QuantityOmitted)
                {
                    offer.LastStockProjectionVersion = line.ProjectionVersion;
                    PriceInventorySendPolicy.RecordSent(offer, line with { PriceOmitted = true }, payload.SubmittedAt ?? timeProvider.GetUtcNow());
                    offer.BumpVersion();
                    // The stock went through: an earlier cut's "not sent" record of the code closes (the price refusal keeps its own).
                    stockThrough.Add(line.Barcode);
                }
                sendLog.Settle(line, PriceStockSendResults.Failed, StockOnlyAppliedCode, $"Stok yazıldı, fiyat reddedildi: {found.Remote.Status}. Fiyat sonraki gönderimde yeniden denenecek.");
                continue;
            }
            // Trendyol refuses a line it took with the same values within 15 minutes; values it last confirmed are held.
            // Known limit (review of 7 Dec 2026, not changed): a line refused this way whose values are NOT the confirmed ones
            // (A→B→A within 15 minutes, a little likelier since the IND-001 follow-up sends A again at once) is recorded as
            // refused: the job ends PRICE_INVENTORY_REJECTED with a problem record and those same values are not sent again by
            // themselves (RefusedValueCodes), only with a new value, the hourly check or the owner's send. A refusal of the
            // whole request (the usual answer, TrendyolErrorMapper.RepeatRequest) instead waits out the window and goes again.
            var repeatOfConfirmed = found.Found && !found.Remote!.Succeeded && isTrendyol
                && (TrendyolStockRules.IsRepeatRequestRefusal(found.Remote.ErrorCode) || TrendyolStockRules.IsRepeatRequestRefusal(found.Remote.Status))
                && PriceInventorySendPolicy.MatchesLastSent(offer, line);
            var lineSucceeded = !found.Found || found.Remote!.Succeeded || repeatOfConfirmed;
            // Only an answered line speaks for the code: Hepsiburada lists the refused ones alone, so a line it leaves
            // out is accepted but proves nothing about the code.
            if (found.Found && found.Remote!.Succeeded) confirmedCodes.Add(line.VariantId);
            else if (found.Found && !repeatOfConfirmed && !found.Remote!.Retryable && MarketplaceVariantLinkHealth.MeansUnknownCode(found.Remote.ErrorCode, found.Remote.Status))
                unknownCodes[line.VariantId] = found.Remote.Status is { Length: > 0 } refusal && !string.Equals(refusal, "REJECTED", StringComparison.OrdinalIgnoreCase) ? refusal : found.Remote.ErrorCode ?? "Pazaryeri kodu tanımadı.";
            if (lineSucceeded)
            {
                // The marketplace holds what the line carried, whatever changed since; the marks move on only where they
                // still name the versions the line was built from, so a newer price or stock is still sent.
                var stockCurrent = StockCurrent(line);
                var priceCurrent = PriceCurrent(line);
                // A part held back by the user's pick was not sent: its mark stays, so a later send still carries it.
                if (priceCurrent && !line.PriceHeld) offer.LastPriceHash = line.PriceHash;
                if (stockCurrent && !line.StockHeld) offer.LastStockProjectionVersion = line.ProjectionVersion;
                // A stale line taken here may leave a newer mark naming a value the marketplace does not hold: Trendyol settles
                // a value equal to the confirmed one without a request (FS-1), and on every marketplace a newer send may have
                // been confirmed before this older answer came (COD-003). Its mark is set back, and the follow-up send is
                // queued below when nothing else will send the current value (IND-001).
                var moved = PriceInventorySendPolicy.RecordSentSuperseded(offer, line, stockCurrent, priceCurrent, payload.SubmittedAt ?? timeProvider.GetUtcNow());
                if (moved.Any) movedMarks.Add(new(line.OfferId, line.VariantId, moved));
                confirmedOffers.Add(line.OfferId);
                if (!line.QuantityOmitted) stockThrough.Add(line.Barcode);
                offer.BumpVersion(); success++;
                succeededVariants.Add(line.VariantId);
                // Trendyol took a price for the row: a refused price it held back before (TrendyolPriceRefusal) is no
                // longer the case, so the row goes with its price again. A stock-only line says nothing of the price.
                if (isTrendyol && !line.PriceOmitted && refusedPrices.TryGetValue(line.VariantId, out var mark) && mark.Status != IssueStatus.Resolved
                    && TrendyolPriceRefusal.AcceptanceEnds(mark, TrendyolPriceRefusal.Fingerprint(line.Barcode, line.PriceHash, line.SalePrice, line.ListPrice), priceCurrent, payload.SubmittedAt))
                {
                    mark.Status = IssueStatus.Resolved;
                    mark.ResolvedAt = timeProvider.GetUtcNow();
                }
                if (!stockCurrent || !priceCurrent)
                {
                    superseded++;
                    sendLog.Settle(line, PriceStockSendResults.Superseded, null, "Pazar yeri satırı aldı; sonuç gelene kadar fiyat veya stok yeni bir değere geçti, yeni değer ayrıca gönderilecek.");
                }
                else sendLog.Settle(line, repeatOfConfirmed ? PriceStockSendResults.Unchanged : PriceStockSendResults.Applied, repeatOfConfirmed ? SafeCode(found.Remote!.ErrorCode) : null);
            }
            else if (isTrendyol && !line.PriceOmitted && TrendyolPriceRefusal.IsPriceRefusal(found.Remote!.Reasons ?? (found.Remote.ErrorCode is { } onlyReason ? [onlyReason] : null)))
            {
                // Owner decision of 27 Nov 2026: Trendyol refused the line for its price alone (its stock was not written
                // either). The issue stays open with what was refused; the next send that happens anyway carries the row's
                // stock without that price (PriceInventoryComposer), until the price to send changes or Trendyol takes one.
                failed++;
                var reason = string.Join(" · ", found.Remote.Reasons ?? [found.Remote.ErrorCode!]);
                var fingerprint = TrendyolPriceRefusal.Fingerprint(line.Barcode, line.PriceHash, line.SalePrice, line.ListPrice);
                var summary = TrendyolPriceRefusal.Summary(line.Barcode, line.SalePrice, line.ListPrice, reason, fingerprint);
                await RecordIssue(tenantId, TrendyolPriceRefusal.Key(connectionId, line.VariantId), TrendyolPriceRefusal.Code, summary, cancellationToken);
                sendLog.Settle(line, PriceStockSendResults.Rejected, TrendyolPriceRefusal.Code, Short(summary, 500));
            }
            else
            {
                sendLog.Settle(line, PriceStockSendResults.Rejected, SafeCode(found.Remote!.ErrorCode) ?? "PRICE_INVENTORY_LINE_REJECTED", RemoteRefusalReason(found.Remote));
                failed++; await RecordIssue(tenantId, $"price-inventory:{connectionId}:{line.Barcode}:{SafeCode(found.Remote!.ErrorCode)}", SafeCode(found.Remote.ErrorCode) ?? "PRICE_INVENTORY_LINE_REJECTED", $"Pazar yeri fiyat-stok satırı reddedildi: {line.Barcode}{(found.Remote.Status is { Length: > 0 } reason && !string.Equals(reason, "FAIL", StringComparison.OrdinalIgnoreCase) ? " — " + reason : "")}.", cancellationToken);
            }
        }
        await ResolveNotSentIssuesAsync(tenantId, connectionId, stockThrough, payload.Lines, cancellationToken);
        await QueueSupersededFollowUpsAsync(tenantId, connectionId, job.Id, platformCode, movedMarks, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await SettleSupersededEffectsAsync(tenantId, connectionId, confirmedOffers, cancellationToken);
        if (unknownCodes.Count > 0 || confirmedCodes.Count > 0)
        {
            await RecordPushedVariantLinkHealth(tenantId, connectionId, unknownCodes, confirmedCodes, payload.SubmittedAt, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        // A code refused as unknown is looked up at the marketplace by itself: a well-formed answer without it breaks
        // the link at once, one with it heals the link, and anything else leaves the strikes above to decide.
        await QueueListingLookupsForRefusedCodes(tenantId, connectionId, unknownCodes.Keys.ToArray(), cancellationToken);
        // PTT AVM: a product sent with its changed variants alone is checked on PTT AVM when due (PttAvmPartialVariantPolicy).
        var partialOutcome = isPttAvm ? await SettlePttAvmPartialAsync(tenantId, connectionId, job, payload, succeededVariants, pttAvmAfter, correlationId, cancellationToken) : null;
        var result = uncertain > 0 ? UncertainLinesResult(uncertain, failed, payload.ExternalOperationId)
            : failed == 0 ? NotSentNote(notSent) ?? SupersededNote(superseded) ?? JobExecutionResult.Success()
            : success == 0 ? JobExecutionResult.Blocked("PRICE_INVENTORY_REJECTED", "Pazar yeri fiyat-stok batch içindeki tüm satırları reddetti.", payload.ExternalOperationId) : JobExecutionResult.ManualReview("PRICE_INVENTORY_PARTIAL_FAILURE", "Pazar yeri fiyat-stok batch kısmi başarısızlıkla tamamlandı.", payload.ExternalOperationId);
        return PttAvmReadFallbackNote(CombinePttAvmPartialOutcome(result, partialOutcome), payload.PttAvmReadFallbacks);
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
            var issueCode = SafeCode(code ?? notSentCode) ?? "PRICE_INVENTORY_LINE_REJECTED";
            var what = !priceOk && !stockOk ? "fiyat ve stok" : !priceOk ? "fiyat" : "stok";
            var refusal = $"Pazarama {what} güncellemesini almadı: {line.Barcode}{(remote?.Status is { Length: > 0 } reason && !string.Equals(reason, "FAIL", StringComparison.OrdinalIgnoreCase) ? " — " + reason : "")}.";
            await RecordIssue(tenantId, $"price-inventory:{connectionId}:{line.Barcode}:{issueCode}", issueCode, refusal, cancellationToken);
            sendLog.Settle(line, PriceStockSendResults.Rejected, issueCode, refusal);
        }
        await QueueSupersededFollowUpsAsync(tenantId, connectionId, jobId, "PAZARAMA", movedMarks, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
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
        if (!WritesEnabled(connection.SettingsJson)) return (null, StockProjectionDispatchDecision.Skip);
        return (null, StockProjectionOutboxPolicy.Decide(
            await StrictWritePolicyEnabledAsync(tenantId, connectionId, MarketplaceExternalWritePolicies.Stock, cancellationToken),
            await StrictWritePolicyEnabledAsync(tenantId, connectionId, MarketplaceExternalWritePolicies.Price, cancellationToken)));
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
            if (await FollowUpDecisionAsync(tenantId, dedup, draft.Lines, followUp, cancellationToken) != PriceInventoryOutboxPolicy.FollowUpSendDecision.Send)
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
            if (!failedWithoutAField && !overwritten && !PriceInventoryOutboxPolicy.AutomaticSendMayRetire(existing.Status, existing.LastErrorCode, existing.CompletedAt, now))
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
        var pttAvm = string.Equals(await ConnectionPlatformCode(tenantId, connectionId, cancellationToken), "PTTAVM", StringComparison.OrdinalIgnoreCase);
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
