using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using MarketplaceHub.Infrastructure.Adapters.Pazarama;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The price and stock write of one PRICE_INVENTORY_SYNC run (SyncPriceInventoryOnce), split on 10 Dec 2026 from one 440-line method into
// named steps over a PriceSync state. Statements, their order, saves, version bumps, clock readings, messages and codes are those of the
// one method it was; only the place of each changed (lines over 250 characters are wrapped without touching a token).
internal sealed partial class PriceStockService
{
    // One run of the job as it moves through the steps: what the job is and what each step leaves for the next.
    private sealed class PriceSync
    {
        public required Guid TenantId { get; init; }
        public required Guid ConnectionId { get; init; }
        public required string CorrelationId { get; init; }
        public required PriceInventoryJobPayload Payload { get; set; }
        public required IntegrationJob Job { get; init; }
        public required string Phase { get; init; }
        // SUBMIT
        public PlatformConnection Connection { get; set; } = null!;
        public bool HepsiburadaStageManual { get; set; }
        public IReadOnlyList<Guid>? Resend { get; set; }
        public PriceInventoryComposer JobComposer { get; set; } = null!;
        public ServiceResult<PriceInventoryDraft> Current { get; set; } = null!;
        public bool IsPttAvmSend { get; set; }
        public PriceInventoryDraft Draft { get; set; } = null!;
        public ExternalEffectRecord Effect { get; set; } = null!;
        // POLL
        public string? PlatformCode { get; set; }
        public AdapterResult<RemoteOperationStatus> Operation { get; set; } = null!;
        public bool IsHepsiburada { get; set; }
        public bool IsPttAvm { get; set; }
        public bool IsTrendyol { get; set; }
        public Dictionary<Guid, ChannelOffer> Offers { get; set; } = null!;
        public Dictionary<Guid, InventoryItem> Inventory { get; set; } = null!;
        public Dictionary<string, RemoteOperationLine> LineByBarcode { get; set; } = null!;
        public IReadOnlyDictionary<string, PttAvmProductStockResult>? PttAvmAfter { get; set; }
        public PendingSendLog SendLog { get; set; } = null!;
        public PttAvmNoChangeMeasure? NoChange { get; set; }
        public Func<PriceInventoryPushLine, bool> StockCurrent { get; set; } = null!;
        public Func<PriceInventoryPushLine, bool> PriceCurrent { get; set; } = null!;
        public Func<PriceInventoryPushLine, bool> LowersStock { get; set; } = null!;
    }

    private async Task<JobExecutionResult> SyncPriceInventoryOnce(Guid tenantId, Guid connectionId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        PriceInventoryJobPayload? payload;
        try { payload = JsonSerializer.Deserialize<PriceInventoryJobPayload>(payloadJson, JsonOptions); }
        catch (JsonException) { return JobExecutionResult.Blocked("PRICE_INVENTORY_PAYLOAD_INVALID", "Fiyat-stok işi payload sözleşmesini sağlamıyor."); }
        if (payload is null || payload.JobId == Guid.Empty || payload.ConnectionId != connectionId || string.IsNullOrWhiteSpace(payload.PayloadHash) || string.IsNullOrWhiteSpace(payload.PayloadJson)) return
            JobExecutionResult.Blocked("PRICE_INVENTORY_PAYLOAD_INVALID", "Fiyat-stok işi zorunlu alanları eksik.");
        shadowJobId = payload.JobId;
        var job = await db.IntegrationJobs.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == payload.JobId && x.ConnectionId == connectionId && x.JobType == MarketplaceJobTypes.PriceInventorySync, cancellationToken);
        if (job is null) return JobExecutionResult.Blocked("PRICE_INVENTORY_STATE_MISSING", "Fiyat-stok işi bulunamadı.");
        var phase = payload.Phase.Trim().ToUpperInvariant();
        var sync = new PriceSync { TenantId = tenantId, ConnectionId = connectionId, CorrelationId = correlationId, Payload = payload, Job = job, Phase = phase };
        if (phase == "SUBMIT") return await SubmitPriceInventory(sync, cancellationToken);
        return await PollPriceInventory(sync, cancellationToken);
    }

    // SUBMIT, in order: the gates (the connection, the write switches and policies), the request built now (an owner's resend waits for the order read; a
    // scheduled batch checks its prices again), what that build says, whether it still is the queued request, PTT AVM's partial products, then the send and its answer.
    private async Task<JobExecutionResult> SubmitPriceInventory(PriceSync sync, CancellationToken cancellationToken)
    {
        if (await CheckSubmitGates(sync, cancellationToken) is { } blocked) return blocked;
        if (await BuildSubmitRequest(sync, cancellationToken) is { } waiting) return waiting;
        if (await ReadBuiltRequest(sync, cancellationToken) is { } unsent) return unsent;
        if (await CheckRequestIsCurrent(sync, cancellationToken) is { } stale) return stale;
        if (await PreparePttAvmRequest(sync, cancellationToken) is { } pttAvm) return pttAvm;
        var send = await SendRequest(sync, cancellationToken);
        if (await SettleRefusedSend(sync, send, cancellationToken) is { } refused) return refused;
        return await RecordSubmittedRequest(sync, send, cancellationToken);
    }

    // The job's own gates: a withdrawn full-reconciliation batch, the connection, the write switch and the write policies.
    private async Task<JobExecutionResult?> CheckSubmitGates(PriceSync sync, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId) = (sync.TenantId, sync.ConnectionId);
        var (payload, job) = (sync.Payload, sync.Job);
        if (payload.Trigger == PriceStockSendTriggers.FullReconcile && await StoppedFullStockBatchAsync(tenantId, job, cancellationToken) is { } stopped) return stopped;
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId, cancellationToken);
        if (connection is null) return JobExecutionResult.Blocked("CONNECTION_NOT_FOUND", "Bağlantı bulunamadı.");
        // The SIT inventory upload of a STAGE Hepsiburada connection is built from the imported offers and goes to the
        // adapter as a manual operation, but it meets the same write switches as every other send (owner decision, 10 Dec 2026).
        var hepsiburadaStageManual = HepsiburadaStageCertificationPolicy.IsStagePriceInventoryUpload(connection, payload.Manual);
        var refusal = await OwnSubmitRefusal(sync, connection, cancellationToken);
        // Write gates, plan item 6 phase F2: an automatic job's SUBMIT must also pass WritePermission's AutomaticSubmit stage
        // (MarketplaceSync:WriteGates:AutomaticSubmit:UseWritePermission), a manual one its PanelSendSubmit stage
        // (MarketplaceSync:WriteGates:PanelSubmit:UseWritePermission, bound since 19 Dec 2026); the gates above are compared with
        // it, and a refusal keeps their code and text. A job that is neither (the connection-wide send of
        // POST /connections/{id}/price-inventory-sync-jobs) has no stage in WritePermission and keeps its own gates alone.
        if (payload.Manual || payload.Automatic)
        {
            var verdict = payload.Manual
                ? await WriteGateDecision.DecideByIdAsync(db, configuration, WriteGateFamily.PanelSubmit, "PriceStockService.SubmitGate (manual)", WriteGateStage.PanelSendSubmit,
                    tenantId, connectionId, refusal is null, cancellationToken)
                : await WriteGateDecision.DecideAsync(db, configuration, WriteGateFamily.AutomaticSubmit, "PriceStockService.SubmitGate (automatic)", WriteGateStage.AutomaticSubmit,
                    connection, refusal is null, cancellationToken);
            refusal = verdict.Allowed ? null : refusal ?? SubmitRefusal(verdict.Reasons);
        }
        if (refusal is not null) return refusal;
        sync.Connection = connection;
        sync.HepsiburadaStageManual = hepsiburadaStageManual;
        return null;
    }

    // The job's own write gates, in the order they meet a SUBMIT: the write switches, then the policies its kind needs.
    private async Task<JobExecutionResult?> OwnSubmitRefusal(PriceSync sync, PlatformConnection connection, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId, payload) = (sync.TenantId, sync.ConnectionId, sync.Payload);
        if (!WritesEnabled(connection.SettingsJson)) return JobExecutionResult.Blocked("EXTERNAL_WRITES_DISABLED", WritesDisabledMessage);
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
            if (!policyOpen) return PolicyDisabled(writePolicy);
        }
        return null;
    }

    private const string WritesDisabledMessage = "Dış yazma kapalı olduğu için fiyat-stok gönderimi çalıştırılmadı.";

    private static JobExecutionResult PolicyDisabled(string writePolicy) =>
        JobExecutionResult.Blocked("EXTERNAL_WRITE_POLICY_DISABLED", writePolicy == MarketplaceExternalWritePolicies.Stock ? "Stok dış yazma akışı kapalı; pazar yeri isteği gönderilmedi." :
            "Fiyat dış yazma akışı kapalı; pazar yeri isteği gönderilmedi.");

    // WritePermission's refusal of an automatic SUBMIT the job's own gates let through (a difference the comparison logs), named as
    // the gates name theirs and in their order: a passive connection as the processor names it, then the switches, then the policies.
    internal static JobExecutionResult SubmitRefusal(IReadOnlyList<WritePermissionReason> reasons)
    {
        bool Has(WritePermissionReason reason) => reasons.Any(x => x.Code == reason.Code);
        if (reasons.Any(x => x.Code == WritePermission.Reasons.Passive("").Code)) return JobExecutionResult.Blocked("CONNECTION_INACTIVE", "Bağlantı pasif olduğu için işlem çalıştırılmadı.");
        if (Has(WritePermission.Reasons.ManualWriteOff) && !Has(WritePermission.Reasons.GlobalOff) && !Has(WritePermission.Reasons.SwitchOff))
            return JobExecutionResult.Blocked(PttAvmManualWritePolicy.DisabledCode, PttAvmManualWritePolicy.DisabledMessage);
        if (Has(WritePermission.Reasons.PriceOff) && !Has(WritePermission.Reasons.GlobalOff) && !Has(WritePermission.Reasons.SwitchOff)) return PolicyDisabled(MarketplaceExternalWritePolicies.Price);
        if (Has(WritePermission.Reasons.StockOff) && !Has(WritePermission.Reasons.GlobalOff) && !Has(WritePermission.Reasons.SwitchOff)) return PolicyDisabled(MarketplaceExternalWritePolicies.Stock);
        return JobExecutionResult.Blocked("EXTERNAL_WRITES_DISABLED", WritesDisabledMessage);
    }

    // The request as it is built now: an owner's resend waits for the order read, then the composer builds it; a scheduled batch checks its prices again at the send.
    private async Task<JobExecutionResult?> BuildSubmitRequest(PriceSync sync, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId) = (sync.TenantId, sync.ConnectionId);
        var (payload, job, connection, hepsiburadaStageManual) = (sync.Payload, sync.Job, sync.Connection, sync.HepsiburadaStageManual);
        // A stock resend the owner started (StockResendPolicy) takes the automatic send's order guard (decision C): an
        // order placed before it is taken off the panel stock before the absolute number goes out.
        var resend = payload.ResendVariantIds is { Count: > 0 } resendIds ? resendIds : null;
        if (resend is not null && await OrderFreshnessWaitAsync(tenantId, connectionId, job.Id, cancellationToken) is { } orderWait) return orderWait;
        var jobComposer = Composer(ShadowRebuild);
        var current = hepsiburadaStageManual
            ? await jobComposer.BuildHepsiburadaStageAsync(tenantId, connectionId, cancellationToken, payload.VariantId)
            : await RebuildAsync(jobComposer, tenantId, connectionId, payload, resend, cancellationToken);
        // A scheduled full reconciliation batch checks its prices again at the moment it is sent: a price edited since the
        // round that goes beyond the bound is held (PTT AVM: its product stays out).
        if (payload.GuardPrices && resend is not null && current.Succeeded && current.Value!.Lines.Count > 0)
        {
            var bad = await FullStockReconcileRuns.ScheduledViolationsAsync(db, tenantId, current.Value.Lines, configuration, cancellationToken, connection.PlatformCode);
            bad.ExceptWith(payload.PriceHeldVariantIds ?? []);
            if (bad.Count > 0)
            {
                IReadOnlyCollection<Guid> guardHeld = bad;
                if (string.Equals(connection.PlatformCode, PlatformCodes.PttAvm, StringComparison.OrdinalIgnoreCase))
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
        sync.Payload = payload;
        sync.Resend = resend;
        sync.JobComposer = jobComposer;
        sync.Current = current;
        return null;
    }

    // What the build says: nothing to send (waiting for Hepsiburada's listing, or plainly nothing), or a refusal; offers without stock are named.
    private async Task<JobExecutionResult?> ReadBuiltRequest(PriceSync sync, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId) = (sync.TenantId, sync.ConnectionId);
        var (payload, resend, jobComposer, current) = (sync.Payload, sync.Resend, sync.JobComposer, sync.Current);
        await RecordListingPendingAsync(tenantId, connectionId, jobComposer.ListingPendingSkus, payload.VariantId is null && payload.ProductId is null && resend is null, cancellationToken);
        if (!current.Succeeded)
        {
            // Everything left out waits for its Hepsiburada listing, or is closed for good on the marketplace (SaleClosedPriceStock:
            // Trendyol's blacklist): the job says so instead of a plain success.
            if (current.Error!.Code == "NO_EXTERNAL_CHANGES") return jobComposer.NothingBuiltResult(sync.Connection.PlatformCode);
            if (current.Error.Code == "INVENTORY_REQUIRED")
            {
                await RecordIssue(tenantId, $"price-inventory-inventory-required:{connectionId:N}", current.Error.Code, current.Error.Message, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
            }
            return JobExecutionResult.Blocked(current.Error.Code, current.Error.Message);
        }
        return null;
    }

    // Whether the built request still is the queued one: a changed one is not sent (a PTT AVM partial request goes whole, a resend is rebuilt).
    private async Task<JobExecutionResult?> CheckRequestIsCurrent(PriceSync sync, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId) = (sync.TenantId, sync.ConnectionId);
        var (payload, job, connection, resend, current) = (sync.Payload, sync.Job, sync.Connection, sync.Resend, sync.Current);
        // Offers without a MAIN stock row are left out of the request; they stay visible as an issue.
        if (current.Value!.MissingInventorySkus.Count > 0)
            await RecordIssue(tenantId, $"price-inventory-inventory-required:{connectionId:N}", "INVENTORY_REQUIRED", PriceInventoryComposer.MissingInventoryMessage(current.Value.MissingInventorySkus), cancellationToken);
        var isPttAvmSend = string.Equals(connection.PlatformCode, PlatformCodes.PttAvm, StringComparison.OrdinalIgnoreCase);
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
            else if (await Gathering(tenantId, cancellationToken).RefreshAsync(job, payload, draft, cancellationToken) is { } refreshed) (payload, draft) = refreshed;
            else if (resend is null)
            {
                // A decrease that was not sent hands its place to the change that replaced it, which carries its stock too.
                await StockDecreaseFirst.RaiseReplacementsAsync(db, job, payload.Lines.Concat(draft.Lines), cancellationToken);
                return JobExecutionResult.Blocked("PRICE_INVENTORY_SUPERSEDED", "Fiyat veya stok yeni bir sürüme geçti; eski payload uzak sisteme gönderilmedi.");
            }
            // A resend sends the panel's stock as it is now: an order deducted while it waited changes the quantity, and
            // the request is rebuilt for the same variants instead of being dropped.
            payload = payload with { PayloadHash = draft.PayloadHash, PayloadJson = draft.PayloadJson, Lines = draft.Lines };
            job.PayloadJson = JsonSerializer.Serialize(payload); job.PayloadHash = Hash(job.PayloadJson);
        }
        sync.IsPttAvmSend = isPttAvmSend;
        sync.Draft = draft;
        sync.Payload = payload;
        return null;
    }

    // PTT AVM: the partial products are checked before the request goes (a request that cannot be checked goes whole).
    private async Task<JobExecutionResult?> PreparePttAvmRequest(PriceSync sync, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId, correlationId) = (sync.TenantId, sync.ConnectionId, sync.CorrelationId);
        var (payload, job, resend, draft, isPttAvmSend) = (sync.Payload, sync.Job, sync.Resend, sync.Draft, sync.IsPttAvmSend);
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
                    .Select(code => new PttAvmReadFallback(code, PttAvmReadFallbackReasons.MixedPrices, null, 0, draft.Lines.Count(line => string.Equals(line.ExternalVariantId, code, StringComparison.OrdinalIgnoreCase)), 0,
                        PttAvmReadValueStates.Unread, PttAvmReadValueStates.Unread, null, false))
                    .ToList();
                if (added.Count > 0) payload = payload with { PttAvmReadFallbacks = [.. known, .. added] };
            }
            job.PayloadJson = JsonSerializer.Serialize(payload); job.PayloadHash = Hash(job.PayloadJson);
            await db.SaveChangesAsync(cancellationToken);
        }
        sync.Payload = payload;
        return null;
    }

    // The record of the write is opened (or opened again) and the request goes through the guard.
    private async Task<ExternalEffectSend<RemoteOperationRef>> SendRequest(PriceSync sync, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId, correlationId) = (sync.TenantId, sync.ConnectionId, sync.CorrelationId);
        var (payload, job, hepsiburadaStageManual) = (sync.Payload, sync.Job, sync.HepsiburadaStageManual);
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
            return inventoryPrice.PushPriceAndInventoryAsync(Context(tenantId, connectionId, correlationId, job.EffectIdempotencyKey) with
            {
                Operation = hepsiburadaStageManual ? IntegrationOperation.Manual : IntegrationOperation.Automatic,
                IsolatesRefusedLines = payload.GatheredVariantIds is not null
            },
                payload.PayloadJson, cancellationToken);
        }, cancellationToken);
        sync.Effect = effect;
        return send;
    }

    // A request that was not accepted: an unclear answer is sent again, a refusal is logged, a repeat of confirmed values is taken as sent. Null: it was accepted.
    private async Task<JobExecutionResult?> SettleRefusedSend(PriceSync sync, ExternalEffectSend<RemoteOperationRef> send, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId) = (sync.TenantId, sync.ConnectionId);
        var (payload, job, connection, effect) = (sync.Payload, sync.Job, sync.Connection, sync.Effect);
        var submit = send.Result;
        if (!send.Accepted)
        {
            TrackResultFailure(submit.Error);
            // An unclear answer resends the same absolute values instead of waiting for review; the record stays open
            // until then. PTT AVM refuses the same request again within five minutes, so its resend waits past that window.
            if (send.Outcome == ExternalEffectSendOutcome.Uncertain)
            {
                var unknown =
                    $"Fiyat-stok çağrısının sonucu kesinleşmedi; aynı değerler yeniden gönderilecek. Pazaryeri cevabı: {submit.Error!.Code} (HTTP {submit.Error.HttpStatus?.ToString(System.Globalization.CultureInfo.InvariantCulture) ??
                    "yok"}) {submit.Error.SafeMessage}";
                // CV-2 (scan of 2 Dec 2026): the last attempt's unclear answer ends the job (dead), and nothing follows
                // to log it: its lines are logged as unknown, so the send log shows what was tried.
                if (job.AttemptCount >= job.MaxAttempts)
                {
                    await DropUnclearSendRowsAsync(tenantId, job.Id, cancellationToken);
                    await PriceStockSendLogRecorder.AddAsync(db, tenantId, connectionId, connection.PlatformCode, job, payload, submit.Error.RemoteRequestId, timeProvider.GetUtcNow(), PriceStockSendResults.Unknown, OutcomeUnknownCode,
                        Short(unknown, 500), cancellationToken);
                    await db.SaveChangesAsync(cancellationToken);
                }
                return JobExecutionResult.Retry(OutcomeUnknownCode, unknown, UnclearAnswerRetryDelay(connection.PlatformCode), submit.Error!.RemoteRequestId);
            }
            effectGuard.Release(effect);
            // A refused request is logged once the refusal is final; one to be sent again is logged by the send that follows.
            var refusal = JobExecutionResult.FromAdapterError(submit.Error!);
            if (!IsRepeatRequestRefusal(submit.Error!) && refusal.Kind != JobCompletionKind.Retry)
            {
                var left = PriceSendGathering.RefusedOverItsLines(payload, submit.Error);
                await DropUnclearSendRowsAsync(tenantId, job.Id, cancellationToken);
                await PriceStockSendLogRecorder.AddAsync(db, tenantId, connectionId, connection.PlatformCode, job, payload, submit.Error!.RemoteRequestId, timeProvider.GetUtcNow(), PriceStockSendResults.Failed,
                    left ? NotSentRowCode : submit.Error.Code, left ? PriceSendGathering.LeftToOwnSendNote : submit.Error.SafeMessage, cancellationToken);
                if (left) return await LeaveGatheredToOwnSendsAsync(tenantId, connectionId, job.Id, payload, cancellationToken);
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
                    await PriceStockSendLogRecorder.AddAsync(db, tenantId, connectionId, connection.PlatformCode, job, payload, submit.Error!.RemoteRequestId, timeProvider.GetUtcNow(), PriceStockSendResults.Unchanged, submit.Error.Code, heldNote,
                        cancellationToken);
                    await db.SaveChangesAsync(cancellationToken);
                    return JobExecutionResult.SuccessWithNote(submit.Error!.Code, heldNote);
                }
                return refusal with { BackOffConnection = false };
            }
            return refusal;
        }
        return null;
    }

    // The accepted request: the job moves on to its POLL phase and its lines are logged as submitted.
    private async Task<JobExecutionResult> RecordSubmittedRequest(PriceSync sync, ExternalEffectSend<RemoteOperationRef> send, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId) = (sync.TenantId, sync.ConnectionId);
        var (payload, job, connection) = (sync.Payload, sync.Job, sync.Connection);
        var op = send.Value;
        var next = payload with { Phase = "POLL", ExternalOperationId = op.ExternalOperationId, SubmittedAt = op.SubmittedAt };
        job.PayloadJson = JsonSerializer.Serialize(next); job.PayloadHash = Hash(job.PayloadJson);
        await DropUnclearSendRowsAsync(tenantId, job.Id, cancellationToken);
        await PriceStockSendLogRecorder.AddAsync(db, tenantId, connectionId, connection.PlatformCode, job, payload, op.ExternalOperationId, timeProvider.GetUtcNow(), PriceStockSendResults.Submitted, null, null, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return JobExecutionResult.Retry("PRICE_INVENTORY_BATCH_PENDING", "Fiyat-stok gönderiminin sonucu bekleniyor.", TimeSpan.FromSeconds(15), op.ExternalOperationId);
    }

    // POLL, in order: the marketplace's answer, the offers and stock the batch named, what the line judgement needs, then each line and the answer's close.
    private async Task<JobExecutionResult> PollPriceInventory(PriceSync sync, CancellationToken cancellationToken)
    {
        if (await ReadPolledOperation(sync, cancellationToken) is { } waiting) return waiting;
        if (await LoadPolledOffers(sync, cancellationToken) is { } incomplete) return incomplete;
        if (await PrepareSettlement(sync, cancellationToken) is { } settled) return settled;
        return await JudgePolledLines(sync, cancellationToken);
    }

    // The batch's answer: still on its way, expired, refused, unknown or read.
    private async Task<JobExecutionResult?> ReadPolledOperation(PriceSync sync, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId, correlationId) = (sync.TenantId, sync.ConnectionId, sync.CorrelationId);
        var (payload, job, phase) = (sync.Payload, sync.Job, sync.Phase);
        if (phase != "POLL" || string.IsNullOrWhiteSpace(payload.ExternalOperationId) || payload.SubmittedAt is null) return JobExecutionResult.Blocked("PRICE_INVENTORY_PHASE_INVALID", "Fiyat-stok işi bilinmeyen bir fazda.");
        var platformCode = await ConnectionPlatformCode(tenantId, connectionId, cancellationToken);
        // Pazarama may answer a batch up to four hours late, so it is waited for eight; the others for four.
        var pollDeadline = PriceInventorySendPolicy.PollDeadline(platformCode);
        if (await TenantReopening.WaitIsOverAsync(db, tenantId, payload.SubmittedAt.Value, pollDeadline, timeProvider.GetUtcNow(), cancellationToken)) return await SettleSendLogAsync(
            tenantId, job.Id, payload, PriceStockSendResults.Unknown, JobExecutionResult.ManualReview("PRICE_INVENTORY_BATCH_EXPIRED",
                $"Fiyat-stok gönderiminin sonucu {pollDeadline.TotalHours:0} saatlik pencerede alınamadı.", payload.ExternalOperationId), cancellationToken);
        TrackRequest();
        var operation = await products.GetOperationAsync(Context(tenantId, connectionId, correlationId, $"{job.EffectIdempotencyKey}:poll"), payload.ExternalOperationId, cancellationToken);
        if (!operation.IsSuccess)
        {
            TrackResultFailure(operation.Error);
            var readFailure = JobExecutionResult.FromAdapterError(operation.Error!);
            return readFailure.Kind == JobCompletionKind.Retry ? readFailure : await SettleSendLogAsync(tenantId, job.Id, payload, PriceStockSendResults.Unknown, readFailure, cancellationToken);
        }
        TrackReceived();
        if (operation.Value!.Status.Equals("IN_PROGRESS", StringComparison.OrdinalIgnoreCase)) return JobExecutionResult.Retry("PRICE_INVENTORY_BATCH_PENDING", "Fiyat-stok gönderiminin sonucu bekleniyor.", TimeSpan.FromSeconds(20),
            payload.ExternalOperationId);
        if (operation.Value.Status.Equals("REJECTED", StringComparison.OrdinalIgnoreCase) && PriceSendGathering.RefusedOverItsLines(payload, null))
        {
            await PriceStockSendLogRecorder.SettleAllAsync(db, tenantId, job.Id, payload.ExternalOperationId, PriceStockSendResults.Failed, NotSentRowCode, PriceSendGathering.LeftToOwnSendNote, timeProvider.GetUtcNow(), cancellationToken);
            return await LeaveGatheredToOwnSendsAsync(tenantId, connectionId, job.Id, payload, cancellationToken);
        }
        if (operation.Value.Status.Equals("REJECTED", StringComparison.OrdinalIgnoreCase)) return await SettleSendLogAsync(tenantId, job.Id, payload, PriceStockSendResults.Rejected, JobExecutionResult.Blocked("PRICE_INVENTORY_REJECTED",
            "Pazar yeri fiyat-stok isteğini satır sonucu vermeden tamamen reddetti; fiyat ve stok değerlerini kontrol edin.", payload.ExternalOperationId), cancellationToken);
        if (!operation.Value.Status.Equals("COMPLETED", StringComparison.OrdinalIgnoreCase)) return await SettleSendLogAsync(tenantId, job.Id, payload, PriceStockSendResults.Unknown,
            JobExecutionResult.ManualReview("PRICE_INVENTORY_BATCH_STATUS_UNKNOWN", "Fiyat-stok servisi tanınmayan durum döndürdü.", payload.ExternalOperationId), cancellationToken);
        sync.PlatformCode = platformCode;
        sync.Operation = operation;
        return null;
    }

    // The offers and the stock rows the polled lines name, and the limits the batch has to keep.
    private async Task<JobExecutionResult?> LoadPolledOffers(PriceSync sync, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId) = (sync.TenantId, sync.ConnectionId);
        var (payload, job, platformCode) = (sync.Payload, sync.Job, sync.PlatformCode);
        var isHepsiburada = string.Equals(platformCode, PlatformCodes.Hepsiburada, StringComparison.OrdinalIgnoreCase);
        var isPttAvm = string.Equals(platformCode, PlatformCodes.PttAvm, StringComparison.OrdinalIgnoreCase);
        var isTrendyol = string.Equals(platformCode, PlatformCodes.Trendyol, StringComparison.OrdinalIgnoreCase);
        // Hepsiburada takes the adapter's own inventory-upload cap (1000; Hepsiburada documents 4000). PTT AVM lines are the variants
        // sent: up to 1000 products of up to 100 variants each.
        var maximumLineCount = isHepsiburada ? HepsiburadaHttpClient.MaxInventoryUploadItems : isPttAvm ? PttAvmPriceInventoryRules.MaxItemsPerRequest * PttAvmPriceInventoryRules.MaxVariantsPerProduct : string.Equals(platformCode,
            PlatformCodes.Pazarama,
            StringComparison.OrdinalIgnoreCase) ? PazaramaPriceInventoryRules.MaxItemsPerRequest : 1000;
        var duplicateKeys = isHepsiburada
            ? payload.Lines.Select(x => x.MerchantSku).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).Count()
            : payload.Lines.Select(x => x.Barcode).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        if (payload.Lines.Count == 0 || payload.Lines.Count > maximumLineCount || duplicateKeys != payload.Lines.Count)
            return await SettleSendLogAsync(tenantId, job.Id, payload, PriceStockSendResults.Unknown, JobExecutionResult.ManualReview("PRICE_INVENTORY_PAYLOAD_INVALID", "Fiyat-stok job satırları eksik, yinelenen veya limit dışı."),
                cancellationToken);
        var offerIds = payload.Lines.Select(x => x.OfferId).ToArray();
        var offers = await db.ChannelOffers.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && offerIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, cancellationToken);
        if (offers.Count != payload.Lines.Count) return await SettleSendLogAsync(tenantId, job.Id, payload, PriceStockSendResults.Unknown, JobExecutionResult.ManualReview("PRICE_INVENTORY_STATE_INCOMPLETE",
            "Fiyat-stok uzlaştırmasında teklif kayıtları eksik."), cancellationToken);
        var variantIds = payload.Lines.Select(x => x.VariantId).Distinct().ToArray();
        var inventory = await db.InventoryItems.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.LocationCode == "MAIN" && variantIds.Contains(x.VariantId))
            .ToDictionaryAsync(x => x.VariantId, cancellationToken);
        if (inventory.Count != variantIds.Length) return await SettleSendLogAsync(tenantId, job.Id, payload, PriceStockSendResults.Unknown, JobExecutionResult.ManualReview("PRICE_INVENTORY_STATE_INCOMPLETE",
            "Fiyat-stok uzlaştırmasında MAIN stok projection kayıtları eksik."), cancellationToken);
        (sync.IsHepsiburada, sync.IsPttAvm, sync.IsTrendyol) = (isHepsiburada, isPttAvm, isTrendyol);
        sync.Offers = offers;
        sync.Inventory = inventory;
        return null;
    }

    // What the judgement of the lines needs: the answer's lines by key, Hepsiburada's contract check, PTT AVM's read after the send, the send log's rows; Pazarama has its own record.
    private async Task<JobExecutionResult?> PrepareSettlement(PriceSync sync, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId, correlationId) = (sync.TenantId, sync.ConnectionId, sync.CorrelationId);
        var (payload, job, platformCode, operation) = (sync.Payload, sync.Job, sync.PlatformCode, sync.Operation);
        ArgumentNullException.ThrowIfNull(operation.Value);
        ArgumentNullException.ThrowIfNull(payload.ExternalOperationId);
        var (isHepsiburada, isPttAvm) = (sync.IsHepsiburada, sync.IsPttAvm);
        var (offers, inventory) = (sync.Offers, sync.Inventory);
        // Each line is judged on its own: a line whose price or stock changed while the batch was polled keeps the
        // marketplace's answer for what it sent (LastSent*), while only the marks still naming its versions move on; the
        // other lines are recorded as usual. Before, one changed line threw away the answer of the whole batch.
        bool StockCurrent(PriceInventoryPushLine line) => PriceInventorySendPolicy.StockCurrent(line, inventory[line.VariantId].ProjectionVersion, offers[line.OfferId].SafetyStock);
        bool PriceCurrent(PriceInventoryPushLine line) => PriceInventorySendPolicy.PriceCurrent(line, offers[line.OfferId].PriceVersion);
        bool LowersStock(PriceInventoryPushLine line) => PanelStockExpectation.Quantity(platformCode ?? "", inventory[line.VariantId].Available, offers[line.OfferId].SafetyStock) < line.Quantity;
        (sync.StockCurrent, sync.PriceCurrent, sync.LowersStock) = (StockCurrent, PriceCurrent, LowersStock);
        var lineByBarcode = operation.Value.Lines.Where(x => !string.IsNullOrWhiteSpace(x.ExternalKey)).GroupBy(x => x.ExternalKey, StringComparer.OrdinalIgnoreCase).ToDictionary(x => x.Key, x => x.Last(), StringComparer.OrdinalIgnoreCase);
        if (isHepsiburada && operation.Value.Lines.Any(remoteLine => !payload.Lines.Any(localLine =>
                string.Equals(localLine.MerchantSku, remoteLine.ExternalKey, StringComparison.OrdinalIgnoreCase)
                || string.Equals(localLine.HepsiburadaSku, remoteLine.ExternalKey, StringComparison.OrdinalIgnoreCase))))
            return await SettleSendLogAsync(tenantId, job.Id, payload, PriceStockSendResults.Unknown, JobExecutionResult.ManualReview("PRICE_INVENTORY_BATCH_CONTRACT_INVALID",
                "Hepsiburada fiyat-stok sonucu gönderilmeyen bir merchantSku/hbSku içeriyor.", payload.ExternalOperationId), cancellationToken);
        // PTT AVM: the products sent with their changed variants alone are read again before anything is recorded, so a read
        // that fails leaves the job waiting to read again instead of judging, or writing, on no evidence.
        var (pttAvmAfter, verifyWait) = isPttAvm ? await ReadPttAvmAfterAsync(tenantId, connectionId, job, payload, correlationId, cancellationToken) : (null, null);
        if (verifyWait is not null) return verifyWait;
        // The request's log rows, settled line by line below and saved with the offers.
        var sendLog = await PriceStockSendLogRecorder.PendingAsync(db, tenantId, job.Id, payload.ExternalOperationId, timeProvider.GetUtcNow(), cancellationToken);
        if (string.Equals(platformCode, PlatformCodes.Pazarama, StringComparison.OrdinalIgnoreCase))
            return await RecordPazaramaPriceInventory(tenantId, connectionId, job.Id, payload, offers, lineByBarcode, sendLog, StockCurrent, PriceCurrent, LowersStock, cancellationToken);
        sync.LineByBarcode = lineByBarcode;
        sync.PttAvmAfter = pttAvmAfter;
        sync.SendLog = sendLog;
        return null;
    }

    // Each line of the batch is judged on its own and recorded; the answer is then closed (SettlePolledAnswer).
    private async Task<JobExecutionResult> JudgePolledLines(PriceSync sync, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId) = (sync.TenantId, sync.ConnectionId);
        var (payload, operation) = (sync.Payload, sync.Operation);
        ArgumentNullException.ThrowIfNull(operation.Value);
        var (isHepsiburada, isPttAvm, isTrendyol) = (sync.IsHepsiburada, sync.IsPttAvm, sync.IsTrendyol);
        var (offers, lineByBarcode, sendLog) = (sync.Offers, sync.LineByBarcode, sync.SendLog);
        var (StockCurrent, PriceCurrent) = (sync.StockCurrent, sync.PriceCurrent);
        var success = 0; var failed = 0; var superseded = 0; var uncertain = 0; var notSent = 0; var stockOnly = 0; var priceWritten = 0;
        var movedMarks = new List<MovedMark>();
        var confirmedOffers = new HashSet<Guid>();
        var unknownCodes = new Dictionary<Guid, string>();
        var confirmedCodes = new List<Guid>();
        var succeededVariants = new HashSet<Guid>();
        // Of a gathered send cut off part-way or failed as a whole, the variants without an answer of their own: each goes by itself (PriceSendGathering).
        var left = new List<Guid>();
        // The codes whose stock this answer got through: their "not sent" record (NotSentIssueKey) closes.
        var stockThrough = new List<string>();
        // The connection's open refused-price marks (TrendyolPriceRefusal), read once for the whole answer.
        var refusedPrices = isTrendyol ? await TrendyolPriceRefusal.OpenIssuesAsync(db, tenantId, connectionId, cancellationToken) : [];
        // Counted before the loop below records the sent values as the confirmed ones.
        sync.NoChange = isPttAvm ? PttAvmNoChangeMeasure.TryOf(payload.Lines, offers, lineByBarcode, logger) : null;
        var unproven = isPttAvm ? await PttAvmUnprovenAnswers.NotesAsync(db, tenantId, connectionId, sync.Job.Id, payload.Lines, offers, lineByBarcode, cancellationToken) : null;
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
                if (LeftToItsOwnSend(line)) continue;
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
                if (LeftToItsOwnSend(line)) continue;
                notSent++;
                sendLog.Settle(line, PriceStockSendResults.Failed, NotSentRowCode, "Gönderim yarıda kesildi; bu satır pazaryerine gönderilmedi, aynı değerler sonraki gönderimde yeniden gidecek.");
                await RecordNotSentIssueAsync(tenantId, connectionId, line,
                    $"Fiyat-stok gönderimi yarıda kesildi; {line.Barcode} için fiyat ve stok gönderilmedi ({SafeCode(found.Remote.ErrorCode) ?? "neden bildirilmedi"}). Otomatik gönderim bir saat sonra yeniden dener.", cancellationToken);
                continue;
            }
            // A line whose price was written before its stock write was cut off: the price mark moves on (where it still
            // names the price the line carried), the stock mark stays, so the stock goes again with the next send.
            if (found.Found && string.Equals(found.Remote!.ErrorCode, PriceOnlyAppliedCode, StringComparison.Ordinal))
            {
                notSent++;
                RecordPriceAlone(line, offer);
                sendLog.Settle(line, PriceStockSendResults.Failed, PriceOnlyAppliedCode, "Fiyat yazıldı, stok gönderilmedi; stok sonraki gönderimde yeniden gidecek.");
                await RecordNotSentIssueAsync(tenantId, connectionId, line, $"Fiyat-stok gönderimi yarıda kesildi; {line.Barcode} için {PriceStockLineIssues.PriceWrittenText}. Otomatik gönderim bir saat sonra yeniden dener.", cancellationToken);
                continue;
            }
            // Shopify wrote the stock and refused the price (review of 18 Nov 2026: a price never holds the stock back): the
            // stock mark moves on, the price mark stays, so the price is tried again with the next send.
            if (found.Found && string.Equals(found.Remote!.ErrorCode, StockOnlyAppliedCode, StringComparison.Ordinal))
            {
                failed++; stockOnly++;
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
                if (moved.Any) movedMarks.Add(new(line.OfferId, line.VariantId, moved, moved.Quantity && sync.LowersStock(line)));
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
                    sendLog.Settle(line, PriceStockSendResults.Superseded, unproven is null ? null : PttAvmUnprovenAnswers.SupersededCode(found.Remote),
                        "Pazar yeri satırı aldı; sonuç gelene kadar fiyat veya stok yeni bir değere geçti, yeni değer ayrıca gönderilecek.");
                }
                else if (unproven?.GetValueOrDefault(line.OfferId) is { } note) sendLog.Settle(line, PriceStockSendResults.Applied, PriceStockSendResults.UnprovenNoChange, Short(note, 500));
                else sendLog.Settle(line, repeatOfConfirmed ? PriceStockSendResults.Unchanged : PriceStockSendResults.Applied, repeatOfConfirmed ? SafeCode(found.Remote!.ErrorCode) : null);
            }
            else if (isTrendyol && !line.PriceOmitted && TrendyolPriceRefusal.IsPriceRefusal(found.Remote!.Reasons ?? (found.Remote.ErrorCode is { } onlyReason ? [onlyReason] : null)))
            {
                // Owner decision of 27 Nov 2026: Trendyol refused the line for its price alone (its stock was not written
                // either). The issue stays open with what was refused; the next send that happens anyway carries the row's
                // stock without that price (PriceInventoryComposer), until the price to send changes or Trendyol takes one.
                failed++;
                var reason = string.Join("; ", found.Remote.Reasons ?? [found.Remote.ErrorCode!]);
                var fingerprint = TrendyolPriceRefusal.Fingerprint(line.Barcode, line.PriceHash, line.SalePrice, line.ListPrice);
                var summary = TrendyolPriceRefusal.Summary(line.Barcode, line.SalePrice, line.ListPrice, reason, fingerprint);
                await RecordIssue(tenantId, TrendyolPriceRefusal.Key(connectionId, line.VariantId), TrendyolPriceRefusal.Code, summary, cancellationToken);
                sendLog.Settle(line, PriceStockSendResults.Rejected, TrendyolPriceRefusal.Code, Short(summary, 500));
            }
            else if (string.Equals(found.Remote!.ErrorCode, StockRefusedPriceWrittenCode, StringComparison.Ordinal))
            {
                // Refused like any other line, except that Shopify holds its price now: the price is recorded as sent, the stock is not.
                failed++; priceWritten++;
                RecordPriceAlone(line, offer);
                sendLog.Settle(line, PriceStockSendResults.Rejected, StockRefusedPriceWrittenCode, Short(StockRefusedPriceWrittenText(found.Remote.Status), 500));
                await RecordIssue(tenantId, $"price-inventory:{connectionId}:{line.Barcode}:SHOPIFY_INVENTORY_REJECTED", "SHOPIFY_INVENTORY_REJECTED",
                    $"{line.Barcode}: {StockRefusedPriceWrittenText(found.Remote.Status)}", cancellationToken);
            }
            else
            {
                sendLog.Settle(line, PriceStockSendResults.Rejected, SafeCode(found.Remote!.ErrorCode) ?? "PRICE_INVENTORY_LINE_REJECTED", RemoteRefusalReason(found.Remote));
                failed++; await RecordIssue(tenantId, $"price-inventory:{connectionId}:{line.Barcode}:{SafeCode(found.Remote!.ErrorCode)}", SafeCode(found.Remote.ErrorCode) ?? "PRICE_INVENTORY_LINE_REJECTED",
                    $"Pazar yeri fiyat-stok satırı reddedildi: {line.Barcode}{(found.Remote.Status is { Length: > 0 } reason && !string.Equals(reason, "FAIL", StringComparison.OrdinalIgnoreCase) ? " — " + reason : "")}.", cancellationToken);
            }
        }
        await Gathering(tenantId, cancellationToken).LeaveToOwnSendsAsync(tenantId, connectionId, sync.Job.Id, left, cancellationToken);
        return await SettlePolledAnswer(sync, success, failed, superseded, uncertain, notSent, left.Count, stockOnly, priceWritten, movedMarks, confirmedOffers, unknownCodes, confirmedCodes, succeededVariants, stockThrough, cancellationToken);

        // A line of a gathered send that got no answer of its own goes by itself instead of waiting, with a problem record, for the next send.
        bool LeftToItsOwnSend(PriceInventoryPushLine line)
        {
            if (payload.GatheredVariantIds is null) return false;
            left.Add(line.VariantId);
            PriceSendGathering.SettleLeft(sendLog, line);
            return true;
        }

        // The line's price is the marketplace's while its stock is not: the price mark moves on where it still names the price the line carried.
        void RecordPriceAlone(PriceInventoryPushLine line, ChannelOffer offer)
        {
            if (!PriceCurrent(line) || line.PriceHeld || line.PriceOmitted) return;
            offer.LastPriceHash = line.PriceHash;
            PriceInventorySendPolicy.RecordSent(offer, line with { QuantityOmitted = true }, payload.SubmittedAt ?? timeProvider.GetUtcNow());
            offer.BumpVersion();
        }
    }

    // The answer is closed: the "not sent" records, the follow-up sends of values that moved, the offers' save, the link health, the listing lookups, PTT AVM's partial check and the job's result.
    private async Task<JobExecutionResult> SettlePolledAnswer(PriceSync sync, int success, int failed, int superseded, int uncertain, int notSent, int left, int stockOnly, int priceWritten, List<MovedMark> movedMarks, HashSet<Guid> confirmedOffers,
        Dictionary<Guid, string> unknownCodes, List<Guid> confirmedCodes, HashSet<Guid> succeededVariants, List<string> stockThrough, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId, correlationId) = (sync.TenantId, sync.ConnectionId, sync.CorrelationId);
        var (payload, job, platformCode) = (sync.Payload, sync.Job, sync.PlatformCode);
        var (isPttAvm, pttAvmAfter) = (sync.IsPttAvm, sync.PttAvmAfter);
        await PriceStockLineIssues.CloseNotSentAsync(db, timeProvider, tenantId, connectionId, stockThrough, payload.Lines, cancellationToken);
        await PriceStockLineIssues.CloseRefusalsAsync(db, timeProvider, tenantId, connectionId, payload.Lines.Where(line => succeededVariants.Contains(line.VariantId)), payload.SubmittedAt, cancellationToken);
        await QueueSupersededFollowUpsAsync(tenantId, connectionId, job.Id, platformCode, movedMarks, cancellationToken);
        await SaveResultsAsync(tenantId, connectionId, job.Id, null, cancellationToken);
        sync.NoChange?.Log(logger, connectionId, job.Id);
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
            : failed == 0 ? NotSentNote(notSent) ?? PriceSendGathering.LeftNote(success, left) ?? SupersededNote(superseded) ?? JobExecutionResult.Success()
            : success == 0 && priceWritten == 0 ? RefusedBatchResult(failed, stockOnly, payload.ExternalOperationId)
            : JobExecutionResult.ManualReview("PRICE_INVENTORY_PARTIAL_FAILURE", "Pazaryeri fiyat-stok gönderiminin bir kısmı uygulanmadı.", payload.ExternalOperationId);
        return PttAvmReadFallbackNote(CombinePttAvmPartialOutcome(result, partialOutcome), payload.PttAvmReadFallbacks);
    }
}
