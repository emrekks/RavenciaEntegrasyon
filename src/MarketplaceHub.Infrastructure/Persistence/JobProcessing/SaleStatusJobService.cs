using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// A sale-status job (SaleStatusContracts; PRODUCT_ARCHIVE told apart by SaleStatusBarcodes): opens or closes the owner's products
// on one marketplace, one call per unit, then reads the marketplace's list back.
// - Resumable: each unit's answer is saved beside its effect record before the next one is asked. A unit with an answer is never
//   asked again; one whose call left no answer (a timeout, a worker that stopped) is unclear and is not asked again either.
// - Slices of a minute (Continue): the job gives its lock and its place back between them, so a store's other product work and
//   every sale's stock (a better priority, another lock) go in between. It takes its tokens from the marketplace's write quota.
// - Stock and price (R2): where the marketplace takes them for a closed product (PTT AVM, Shopify) they never stop, and what a
//   product still owes (an offer an import made INACTIVE, a change on its way) goes before its opening: it is never opened with an
//   old stock. Where they were paused (Pazarama, n11: not known to take them while closed) an opening clears the stock mark and
//   sends them at once; where the debt goes first (Trendyol's archive, Hepsiburada: SaleStatusPlatform.StockBeforeOpening) they
//   are paused too, and an opening sends what is owed first, then opens.
// - Where a price and stock send opens a listing by itself (Hepsiburada: SaleStatusPlatform.StockSendOpens), a refused opening's
//   offers wait for the list (Recheck) and a closing the list still shows on sale keeps them paused for the owner to look.
// - A call that answers code by code and stopped before some (SaleStatusAnswers.NotSentCode) hands those to a unit of their own.
// - The shown state is never written here: only the list read afterwards changes it. The request is kept on the variant links.
internal sealed class SaleStatusJobService(
    AppDbContext db,
    IssueRecorder issues,
    IProductPort products,
    TimeProvider timeProvider,
    ExternalEffectGuard effectGuard,
    JobWriteSwitches switches,
    ListingVerificationService listings,
    OrderIngestionService orderIngestion,
    JobRunContext run)
{
    internal static readonly TimeSpan SliceTime = TimeSpan.FromSeconds(60);
    // How long after the last call, and after each read that disagreed, the list is read (again).
    internal static readonly IReadOnlyList<TimeSpan> ReadWaits = [TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10)];
    // How long an opening waits for its product's price and stock send (250 models that all owe theirs take about two hours in PTT
    // AVM's write quota); the job looks again this often meanwhile.
    internal static readonly TimeSpan StockWait = TimeSpan.FromHours(4);
    private static readonly TimeSpan StockLook = TimeSpan.FromSeconds(20);
    // A batch the marketplace took and works on (Trendyol): its result is read this often, and given up as unclear after this long.
    private static readonly TimeSpan PollLook = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan PendingWait = TimeSpan.FromMinutes(15);
    // Two unclear answers in a row: the marketplace is not answering, so the rest is not sent into the dark.
    internal const int UnclearInARow = 2;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private sealed class State(Guid tenantId, Guid connectionId, IntegrationJob job, SaleStatusPlatform platform, SaleStatusJobPayload payload, string correlationId)
    {
        public Guid TenantId => tenantId;
        public Guid ConnectionId => connectionId;
        public IntegrationJob Job => job;
        public SaleStatusPlatform Platform => platform;
        public string CorrelationId => correlationId;
        public string Name { get; } = MarketplaceDisplayNames.Of(platform.Code, platform.Code);
        public SaleStatusJobPayload Payload { get; private set; } = payload;
        // A job queued before 16 Dec 2026: one Pazarama call for its barcodes, under the job's own effect key.
        public List<SaleStatusUnit> Units { get; } = [.. payload.Units ?? [new("", payload.SaleStatusBarcodes[0], payload.SaleStatusBarcodes, payload.SaleStatusBarcodes[0], [])]];
        public bool Close => Payload.Close;
        public string Verb => Close ? "satışa kapatma" : "satışa açma";

        // The job row carries the units as they are now; the caller saves.
        public void Store(SaleStatusJobPayload? next = null)
        {
            Payload = (next ?? Payload) with { Units = [.. Units] };
            job.PayloadJson = JsonSerializer.Serialize(Payload);
            job.PayloadHash = TextValues.Sha256Hex(job.PayloadJson);
        }

        // A unit the owner started again (Attempt) goes under a key of its own.
        public string EffectKey(SaleStatusUnit unit) => (unit.Key.Length == 0 ? job.EffectIdempotencyKey : $"{job.EffectIdempotencyKey}:{unit.Key}") + (unit.Attempt > 0 ? $":r{unit.Attempt}" : "");
        public string Code(string suffix) => $"{platform.Code}_SALE_STATUS_{suffix}";
    }

    internal static bool Applies(string payloadJson) => payloadJson.Contains("\"SaleStatusBarcodes\"", StringComparison.Ordinal);

    internal async Task<JobExecutionResult> RunAsync(Guid tenantId, Guid connectionId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        SaleStatusJobPayload? payload;
        try { payload = JsonSerializer.Deserialize<SaleStatusJobPayload>(payloadJson, JsonOptions); }
        catch (JsonException) { payload = null; }
        var platform = SaleStatusPlatforms.Of(await orderIngestion.ConnectionPlatformCode(tenantId, connectionId, cancellationToken));
        if (platform is null) return JobExecutionResult.Blocked("SALE_STATUS_UNSUPPORTED", "Bu mağazada ürünler panelden satışa açılıp kapatılamıyor; istek gönderilmedi.");
        if (payload is null || payload.JobId == Guid.Empty || payload.SaleStatusBarcodes is not { Count: > 0 } || payload.Units is { Count: 0 })
            return JobExecutionResult.Blocked($"{platform.Code}_SALE_STATUS_PAYLOAD_INVALID", "Satışa açma/kapatma isteği eksik hazırlandı; pazaryerine gönderilmedi. İsteği yeniden başlatın.");
        var job = await db.IntegrationJobs.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == payload.JobId && x.ConnectionId == connectionId && x.JobType == MarketplaceJobTypes.ProductArchive, cancellationToken);
        if (job is null) return JobExecutionResult.Blocked($"{platform.Code}_SALE_STATUS_STATE_MISSING", "Satışa açma/kapatma işlemi panelde bulunamadı; pazaryerine gönderilmedi.");
        var state = new State(tenantId, connectionId, job, platform, payload, correlationId);
        if (payload.WrittenAt is not null && !state.Units.Any(unit => ToRead(state, unit))) Reopen(state);
        if (state.Payload.WrittenAt is null && await WriteAsync(state, cancellationToken) is { } stopped) return stopped;
        return await ReadBackAsync(state, cancellationToken);
    }

    // An ended job the owner started again ("Manuel Yeniden Dene"): the products the marketplace refused, or that were never
    // sent, are asked again (nothing of them was applied); an accepted or unclear one is only read once more.
    // Each goes under a key of its own: a refusal that came inside an accepted answer (Hepsiburada's listing by listing, a Trendyol
    // batch) left its effect record, which would stop the new send as unclear.
    private void Reopen(State state)
    {
        for (var index = 0; index < state.Units.Count; index++)
            if (state.Units[index].Result is SaleStatusUnitResults.Refused or SaleStatusUnitResults.NotSent)
                state.Units[index] = state.Units[index] with
                {
                    Attempt = state.Units[index].Attempt + 1,
                    Result = null,
                    Message = null,
                    AnsweredAt = null,
                    Refused = [],
                    Applied = false,
                    StockJobId = null,
                    StockSince = null,
                    Recheck = null
                };
        var again = state.Units.Any(unit => unit.Result is null);
        state.Store(state.Payload with { WrittenAt = again ? null : state.Payload.WrittenAt, ReadRound = state.Payload.ReadRound + 1, ReopenedAt = timeProvider.GetUtcNow() });
    }

    // ---- the calls ----

    // Null once every unit has its answer (or was given up); otherwise the slice's end or the reason the job stops. The write switch
    // holds only new sends: a batch already at the marketplace is still followed and applied, and the list read after it.
    private async Task<JobExecutionResult?> WriteAsync(State state, CancellationToken cancellationToken)
    {
        var off = await WritesOffAsync(state, cancellationToken);
        var held = 0;
        var newer = await NewerRequestsAsync(state, cancellationToken);
        var older = await OlderPendingAsync(state, cancellationToken);
        var behind = 0;
        var started = timeProvider.GetUtcNow();
        var asked = 0;
        for (var index = 0; index < state.Units.Count; index++)
        {
            if (state.Units[index].Result == SaleStatusUnitResults.Pending)
            {
                if (asked > 0 && timeProvider.GetUtcNow() - started >= SliceTime) return JobExecutionResult.Continue($"{state.Name} {state.Verb} sürüyor: {index}/{state.Units.Count} ürün işlendi.");
                if (await PollAsync(state, index, cancellationToken) is { } stop) return stop;
                asked++;
            }
            // A code an earlier request of the owner still has on its way (a Trendyol batch not answered yet) waits for that answer:
            // two requests for one listing are never at the marketplace at once.
            else if (state.Units[index].Result is null && state.Units[index].Codes.Any(older.Contains)) behind++;
            else if (state.Units[index].Result is null && off is not null) held++;
            else if (state.Units[index].Result is null)
            {
                if (NotAnswering(state))
                {
                    for (var rest = 0; rest < state.Units.Count; rest++)
                        if (state.Units[rest].Result is null)
                            state.Units[rest] = (await UndoOffersAsync(state, state.Units[rest], null, cancellationToken)) with { Result = SaleStatusUnitResults.NotSent, Applied = true };
                    break;
                }
                if (await StockFirstAsync(state, index, newer, cancellationToken)) continue;
                if (asked > 0 && timeProvider.GetUtcNow() - started >= SliceTime) return JobExecutionResult.Continue($"{state.Name} {state.Verb} sürüyor: {index}/{state.Units.Count} ürün işlendi.");
                if (await AskAsync(state, index, newer, cancellationToken) is { } stop) return Holding(state, stop);
                asked++;
            }
            // A batch the marketplace still works on has no answer to apply yet.
            if (state.Units[index] is { Applied: false, Result: not (null or SaleStatusUnitResults.Pending) }) await ApplyAsync(state, index, newer, cancellationToken);
        }
        if (state.Units.Count(unit => unit.Result == SaleStatusUnitResults.Pending) is > 0 and var working)
            return JobExecutionResult.Continue($"{state.Name} {state.Verb} sürüyor: {working} isteğin sonucu {state.Name} tarafında hazırlanıyor.", PollLook);
        if (held > 0 && off is not null) return off;
        if (behind > 0)
            return JobExecutionResult.Continue($"{state.Name} {state.Verb} sürüyor: {behind} ürün için önceki isteğin sonucu bekleniyor, sonra gönderilecek.", PollLook);
        if (state.Units.Count(unit => unit.Result is null) is > 0 and var waiting)
            return JobExecutionResult.Continue($"{state.Name} {state.Verb} sürüyor: önce {waiting} ürünün fiyat ve stoğu gönderiliyor.", StockLook);
        state.Store(state.Payload with { WrittenAt = timeProvider.GetUtcNow() });
        await db.SaveChangesAsync(cancellationToken);
        return state.Units.Any(Asked) ? JobExecutionResult.Continue($"{state.Name} {state.Verb} istekleri gönderildi; ürün listesi kontrol ediliyor.", ReadWaits[0]) : null;
    }


    // A stop of a new send (a refused sign-in, a closed switch) never strands a batch already at the marketplace: while one waits
    // for its answer the job keeps following it and stops only after; a quota or retry wait stays as it is.
    private static JobExecutionResult Holding(State state, JobExecutionResult stop) =>
        stop.Kind != JobCompletionKind.Retry && state.Units.Any(unit => unit.Result == SaleStatusUnitResults.Pending)
            ? JobExecutionResult.Continue(stop.ErrorSummary ?? $"{state.Name} {state.Verb} durdu; gönderilen isteğin sonucu bekleniyor.", PollLook)
            : stop;

    private static bool Asked(SaleStatusUnit unit) => unit.Accepted.Count + unit.Uncertain.Count > 0;

    // By the time of the answers: a product that waits for its stock is asked after later ones.
    private static bool NotAnswering(State state)
    {
        var last = state.Units.Select((unit, index) => (unit, index)).Where(item => item.unit.AnsweredAt is not null)
            .OrderByDescending(item => item.unit.AnsweredAt).ThenByDescending(item => item.index).Take(UnclearInARow).ToList();
        return last.Count == UnclearInARow
            && last.All(item => item.unit.Result == SaleStatusUnitResults.Uncertain && (state.Payload.ReopenedAt is not { } reopened || item.unit.AnsweredAt >= reopened));
    }

    // R2 where the marketplace takes price and stock while closed, and where the paused debt goes before the opening
    // (SaleStatusPlatform.StockBeforeOpening: Trendyol's archived barcode, a Hepsiburada listing): what the product still owes goes
    // first. True: the opening waits for that send, or was given up because it did not get through (the product stays closed and
    // the owner is told).
    private async Task<bool> StockFirstAsync(State state, int index, HashSet<string> newer, CancellationToken cancellationToken)
    {
        var unit = state.Units[index];
        if (state.Close || !state.Platform.SendsStockFirst || unit.Codes.All(newer.Contains)) return false;
        var now = timeProvider.GetUtcNow();
        // Started again by the owner after it stopped while waiting (a switch that was off, a passive store): the send of then and
        // how long it waited are no answer of this run.
        if (state.Job.RetriedAt is { } restarted && unit.StockSince < restarted) unit = unit with { StockJobId = null, StockSince = null };
        if (unit.StockJobId is { } id)
        {
            var sent = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == state.TenantId && x.Id == id)
                .Select(x => new { x.Status, x.LastErrorCode, x.LastErrorSummary }).SingleOrDefaultAsync(cancellationToken);
            if (sent?.Status != JobStatus.Succeeded)
            {
                if (unit.StockSince is { } since && now - since > StockWait) return await GiveUpAsync("gönderim dört saatte bitmedi");
                if (sent?.Status is JobStatus.Pending or JobStatus.Leased or JobStatus.RetryScheduled) return true;
                // Newer values took its place: those are what the opening waits for now.
                if (sent?.LastErrorCode != "PRICE_INVENTORY_SUPERSEDED") return await GiveUpAsync(sent?.LastErrorSummary);
            }
            // PTT AVM took what it carried; a sale since it was built (PRICE_INVENTORY_LINES_SUPERSEDED) is still owed and goes first too.
        }
        var links = OwnLinks(state, unit, await LinksAsync(state, unit, [.. unit.Codes], cancellationToken), newer);
        // What this brings back is remembered: an opening that does not happen pauses it again (UndoOffersAsync).
        unit = unit with { OffersMoved = [.. (unit.OffersMoved ?? []).Union(await ApplyOffersAsync(state, unit, links, cancellationToken))] };
        state.Units[index] = unit;
        state.Store();
        await db.SaveChangesAsync(cancellationToken);
        if (links.Count == 0) return false;
        var (jobId, refusal) = await QueueDueStockAsync(state, unit, links.Select(x => x.Card).Min(), cancellationToken);
        if (refusal is not null) return await GiveUpAsync(refusal);
        if (jobId is not { } queued) return false;
        state.Units[index] = unit with { StockJobId = queued, StockSince = unit.StockSince ?? now };
        state.Store();
        await db.SaveChangesAsync(cancellationToken);
        return await db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == state.TenantId && x.Id == queued && x.Status != JobStatus.Succeeded, cancellationToken);

        async Task<bool> GiveUpAsync(string? reason)
        {
            state.Units[index] = await UndoOffersAsync(state, unit, null, cancellationToken) with
            {
                Result = SaleStatusUnitResults.NotSent,
                Applied = true,
                Message = string.IsNullOrWhiteSpace(reason) ? "fiyat ve stok gönderimi tamamlanmadı" : reason.Trim()
            };
            state.Store();
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
    }

    private async Task<JobExecutionResult?> WritesOffAsync(State state, CancellationToken cancellationToken)
    {
        var left = state.Units.Count(unit => unit.Result is null);
        if (!await switches.ExternalWriteMasterAllowedAsync(state.TenantId, state.ConnectionId, cancellationToken))
            return JobExecutionResult.Blocked("EXTERNAL_WRITES_DISABLED", $"Dış yazma anahtarı kapalı; {state.Name} isteği gönderilmedi ({left} ürün).");
        return PttAvmManualWritePolicy.Applies(state.Platform.Code) && !await switches.PttAvmManualWritesAllowedAsync(state.TenantId, state.ConnectionId, cancellationToken)
            ? JobExecutionResult.Blocked(PttAvmManualWritePolicy.DisabledCode, PttAvmManualWritePolicy.DisabledMessage)
            : null;
    }

    // The codes a later request of the owner names too, whatever became of it: his last click decides, so this job leaves them.
    private async Task<HashSet<string>> NewerRequestsAsync(State state, CancellationToken cancellationToken)
    {
        var (created, id) = (state.Job.CreatedAt, state.Job.Id);
        var jobs = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == state.TenantId && x.ConnectionId == state.ConnectionId && x.JobType == MarketplaceJobTypes.ProductArchive && x.CreatedAt > created && x.Id != id
                && x.Status != JobStatus.Cancelled)
            .Select(x => x.PayloadJson).ToListAsync(cancellationToken);
        return jobs.Select(SaleStatusScope.Read).OfType<SaleStatusJobPayload>()
            .SelectMany(payload => payload.Units?.SelectMany(unit => unit.Codes) ?? payload.SaleStatusBarcodes).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    // The codes an earlier request of the owner sent and whose answer the marketplace has not given yet (PENDING): this one sends them
    // only once that answer is in. A stopped job's unanswered batch holds them only for PendingWait (SaleStatusScope.StillPending).
    private async Task<HashSet<string>> OlderPendingAsync(State state, CancellationToken cancellationToken)
    {
        var (created, id, now) = (state.Job.CreatedAt, state.Job.Id, timeProvider.GetUtcNow());
        var jobs = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == state.TenantId && x.ConnectionId == state.ConnectionId && x.JobType == MarketplaceJobTypes.ProductArchive && x.CreatedAt < created && x.Id != id
                && x.Status != JobStatus.Cancelled && x.Status != JobStatus.Dead && x.PayloadJson.Contains(SaleStatusUnitResults.Pending))
            .Select(x => new { x.PayloadJson, Open = x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled })
            .ToListAsync(cancellationToken);
        return jobs.SelectMany(job => (SaleStatusScope.Read(job.PayloadJson)?.Units ?? []).Where(unit => SaleStatusScope.StillPending(unit, job.Open, now)).SelectMany(unit => unit.Sent ?? unit.Codes))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    // One unit's call and its answer, saved together with the effect record. Not null: the job stops here and runs again later.
    private async Task<JobExecutionResult?> AskAsync(State state, int index, HashSet<string> newer, CancellationToken cancellationToken)
    {
        var unit = state.Units[index];
        var codes = unit.Codes.Where(code => !newer.Contains(code)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (codes.Count == 0) return await SaveAnswerAsync(state, index, unit with { Result = SaleStatusUnitResults.Superseded, Applied = true }, cancellationToken);
        var effectKey = state.EffectKey(unit);
        // Any record stops the send: the call was made and its answer never got here.
        if (await effectGuard.ExistsAsync(state.TenantId, MarketplaceJobTypes.ProductArchive, effectKey, cancellationToken))
            return await SaveAnswerAsync(state, index, Unclear(unit, codes, "EXTERNAL_EFFECT_AMBIGUOUS", "Önceki isteğin sonucu kesinleşmedi; yeniden gönderilmedi."), cancellationToken);
        // A closing where price and stock pause while closed pauses them before the call: no send goes out while it may be closing.
        if (state.Close && state.Platform.PausesPriceStock && unit.OffersMoved is null)
        {
            var paused = await MoveOffersAsync(state, OwnLinks(state, unit, await LinksAsync(state, unit, codes, cancellationToken), newer).Select(item => item.Link.VariantId), active: false,
                cancellationToken);
            state.Units[index] = unit = unit with { OffersMoved = paused };
            state.Store();
            await db.SaveChangesAsync(cancellationToken);
        }
        var effect = effectGuard.New(state.TenantId, MarketplaceJobTypes.ProductArchive, effectKey);
        var send = await effectGuard.SendAsync(effect, () =>
        {
            run.TrackRequest();
            return products.ArchiveAsync(Context(state, effectKey), SaleStatusPlatforms.Request(state.Platform, codes, state.Close), cancellationToken);
        }, cancellationToken);
        if (send.Accepted) return await SaveAnswerAsync(state, index, await AcceptedAsync(state, unit, codes, effectKey, send.Value.ExternalOperationId, cancellationToken), cancellationToken, effect);
        run.TrackResultFailure(send.Error);
        if (send.Outcome == ExternalEffectSendOutcome.Uncertain)
            return await SaveAnswerAsync(state, index, Unclear(unit, codes, send.Error.Code, send.Error.SafeMessage), cancellationToken);
        // Known not to be applied: the record goes. A quota answer or the panel's own open circuit is asked again later, and a
        // refused sign-in or a closed write switch stops the job; only a refusal of this product is the product's answer.
        effectGuard.Release(effect);
        if (send.Outcome == ExternalEffectSendOutcome.Refused && !StopsTheJob(send.Error))
            return await SaveAnswerAsync(state, index, unit with
            {
                Result = SaleStatusUnitResults.Refused,
                Message = Clip(send.Error.SafeMessage),
                Refused = [.. codes.Select(code => new SaleStatusCodeResult(code, send.Error.Code, Clip(send.Error.SafeMessage)))]
            }, cancellationToken);
        // Not sent: what was paused or brought back for it goes back as it was until the request is sent again.
        state.Units[index] = (await UndoOffersAsync(state, unit, null, cancellationToken)) with { OffersMoved = null };
        state.Store();
        await db.SaveChangesAsync(cancellationToken);
        var stopped = JobExecutionResult.FromAdapterError(send.Error);
        // PTT AVM's five-minute wait for a repeated request holds this request only, not the connection's other jobs.
        return send.Error.Code == PttAvmProductPayloadRules.RepeatRequestWaitCode ? stopped with { BackOffConnection = false } : stopped;
    }

    private static bool StopsTheJob(AdapterError error) =>
        error.Class == AdapterErrorClass.Authentication || error.Code.EndsWith("EXTERNAL_WRITES_DISABLED", StringComparison.Ordinal);

    private async Task<JobExecutionResult?> SaveAnswerAsync(State state, int index, SaleStatusUnit unit, CancellationToken cancellationToken, ExternalEffectRecord? accepted = null)
    {
        state.Units[index] = unit with { AnsweredAt = timeProvider.GetUtcNow() };
        state.Store();
        if (accepted is null) await db.SaveChangesAsync(cancellationToken);
        else await effectGuard.SaveAcceptedAsync([accepted], cancellationToken);
        return null;
    }

    private static SaleStatusUnit Unclear(SaleStatusUnit unit, IReadOnlyList<string> codes, string code, string? message) =>
        unit with { Result = SaleStatusUnitResults.Uncertain, Message = message, Uncertain = [.. codes.Select(item => new SaleStatusCodeResult(item, code, message))] };

    // What the accepted call says of each code. A marketplace that works on the request first (Trendyol's batch: IN_PROGRESS)
    // leaves the unit PENDING, read again by PollAsync. B-4: a failed line the marketplace did not refuse (a timeout, a 5xx or a
    // quota wait on its barcode, or an answer that does not name it) is unclear, never a refusal. A call answered at once carries its
    // answer in its id (SaleStatusAnswers: Hepsiburada, Shopify) and the marketplace is not asked again.
    private async Task<SaleStatusUnit> AcceptedAsync(State state, SaleStatusUnit unit, IReadOnlyList<string> codes, string effectKey, string operationId, CancellationToken cancellationToken)
    {
        if (SaleStatusAnswers.Read(operationId) is { } answered) return Answered(state, unit, codes, answered);
        run.TrackRequest();
        var outcome = await products.GetOperationAsync(Context(state, $"{effectKey}:result"), operationId, cancellationToken);
        if (!outcome.IsSuccess)
        {
            run.TrackResultFailure(outcome.Error);
            // The answer is read again by its id until PendingWait has passed (PollAsync), then it is unclear.
            return Pending(unit, codes, operationId);
        }
        return InProgress(outcome.Value!) ? Pending(unit, codes, operationId) : Answered(state, unit, codes, outcome.Value!);
    }

    private static SaleStatusUnit Pending(SaleStatusUnit unit, IReadOnlyList<string> codes, string operationId) =>
        unit with { Result = SaleStatusUnitResults.Pending, OperationId = operationId, Sent = [.. codes] };

    private static bool InProgress(RemoteOperationStatus status) => string.Equals(status.Status, "IN_PROGRESS", StringComparison.OrdinalIgnoreCase);

    // A request the marketplace took and works on: its result once it is there. A quota answer waits; any other failed read waits
    // too, until PendingWait has passed since the request went: then the result is unclear and it is never sent again by itself.
    private async Task<JobExecutionResult?> PollAsync(State state, int index, CancellationToken cancellationToken)
    {
        var unit = state.Units[index];
        var codes = unit.Sent ?? unit.Codes;
        run.TrackRequest();
        var outcome = await products.GetOperationAsync(Context(state, $"{state.EffectKey(unit)}:result"), unit.OperationId ?? "", cancellationToken);
        if (!outcome.IsSuccess) run.TrackResultFailure(outcome.Error);
        if (outcome.Error is { Class: AdapterErrorClass.RateLimit } limited) return JobExecutionResult.FromAdapterError(limited);
        if (outcome.IsSuccess && !InProgress(outcome.Value!)) return await SaveAnswerAsync(state, index, Answered(state, unit, codes, outcome.Value!), cancellationToken);
        if (unit.AnsweredAt is { } sent && timeProvider.GetUtcNow() - sent < PendingWait) return null;
        return await SaveAnswerAsync(state, index, Unclear(unit, codes, state.Code("RESULT_UNKNOWN"), $"İstek kabul edildi ama {state.Name} sonucunu {PendingWait.TotalMinutes:0} dakikada bildirmedi."), cancellationToken);
    }

    private static SaleStatusUnit Answered(State state, SaleStatusUnit unit, IReadOnlyList<string> codes, RemoteOperationStatus outcome)
    {
        var lines = outcome.Lines.GroupBy(line => line.ExternalKey.Trim(), StringComparer.OrdinalIgnoreCase).ToDictionary(group => group.Key, group => group.Last(), StringComparer.OrdinalIgnoreCase);
        List<string> accepted = [], notSent = [];
        List<SaleStatusCodeResult> refused = [], unclear = [];
        foreach (var code in codes)
        {
            if (!lines.TryGetValue(code, out var line)) unclear.Add(new(code, state.Code("UNCONFIRMED"), null));
            else if (line.Succeeded) accepted.Add(code);
            // The call stopped before this code (SaleStatusAnswers.NotSentCode): nothing of it was done; SplitNotSent asks it again.
            else if (line.ErrorCode == SaleStatusAnswers.NotSentCode) notSent.Add(code);
            // Trendyol names no error code, only its reasons in words: those are the message, the code is the panel's own.
            else if (line.Reasons is { Count: > 0 } reasons) (line.Retryable ? unclear : refused).Add(new(code, null, Clip(string.Join("; ", reasons))));
            else (line.Retryable ? unclear : refused).Add(new(code, line.ErrorCode, Clip(line.Status)));
        }
        var result = accepted.Count + refused.Count + unclear.Count == 0 && notSent.Count > 0 ? SaleStatusUnitResults.NotSent
            : refused.Count == 0 && unclear.Count == 0 ? SaleStatusUnitResults.Accepted
            : accepted.Count == 0 && unclear.Count == 0 ? SaleStatusUnitResults.Refused
            : accepted.Count == 0 && refused.Count == 0 ? SaleStatusUnitResults.Uncertain : SaleStatusUnitResults.Partial;
        return unit with
        {
            Result = result,
            Message = refused.Concat(unclear).Select(item => item.Message).FirstOrDefault(text => !string.IsNullOrWhiteSpace(text)),
            Accepted = accepted,
            Refused = refused,
            Uncertain = unclear,
            Unsent = notSent.Count > 0 && result != SaleStatusUnitResults.NotSent ? notSent : null
        };
    }

    // ---- the panel's own records after an answer ----

    // A later request of the owner (newer) owns its codes: this answer writes neither the request mark nor the offers of those links.
    private async Task ApplyAsync(State state, int index, HashSet<string> newer, CancellationToken cancellationToken)
    {
        await SplitUnsentAsync(state, index, cancellationToken);
        var unit = state.Units[index];
        var now = timeProvider.GetUtcNow();
        var touched = unit.Accepted.Concat(unit.Uncertain.Select(item => item.Code)).ToList();
        var links = OwnLinks(state, unit, await LinksAsync(state, unit, touched, cancellationToken), newer);
        foreach (var (link, _) in links)
        {
            // An unclear call counts as asked: it may have closed the product, and nothing may open it behind the owner's back.
            (link.PanelSaleRequest, link.PanelSaleRequestedAt) = (PanelSaleRequests.Of(state.Close), unit.AnsweredAt ?? now);
            link.BumpVersion();
        }
        await ApplyOffersAsync(state, unit, links, cancellationToken);
        // What the marketplace refused goes back as it was: a refused closing gets its sends back, a refused opening is paused again.
        // Where the stock that went before the opening opens the listing by itself (Hepsiburada), a refused opening may be on sale all
        // the same: its offers wait for the list (Recheck) and are paused again only when it reads the listing closed.
        if (unit.Refused.Count > 0 && !state.Close && state.Platform.StockSendOpens)
            unit = unit with { Recheck = [.. (unit.Recheck ?? []).Union(unit.Refused.Select(item => item.Code), StringComparer.OrdinalIgnoreCase)] };
        else if (unit.Refused.Count > 0) unit = await UndoOffersAsync(state, unit, [.. unit.Refused.Select(item => item.Code)], cancellationToken);
        await RecordIssuesAsync(state, unit, now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        string? note = null;
        if (!state.Close && touched.Count > 0)
        {
            var cards = links.Select(x => x.Card).Distinct().Order();
            foreach (var card in state.Platform.WholeFamily ? cards.Take(1) : cards) note = (await QueueDueStockAsync(state, unit, card, cancellationToken)).Refusal ?? note;
        }
        state.Units[index] = unit with { Applied = true, StockNote = note };
        state.Store();
        await db.SaveChangesAsync(cancellationToken);
    }

    // The codes an answered call never sent (Unsent: it stopped before them) leave this unit for one of their own at the end of the
    // list, asked in turn under its own effect record (in this run, after a quota wait, or when the owner starts the job again).
    // What this request paused or brought back for them goes with them, so their own answer puts it back.
    private async Task SplitUnsentAsync(State state, int index, CancellationToken cancellationToken)
    {
        var unit = state.Units[index];
        if (unit.Unsent is not { Count: > 0 } unsent) return;
        var codes = unit.Codes.Where(code => unsent.Contains(code, StringComparer.OrdinalIgnoreCase)).ToList();
        if (codes.Count == 0)
        {
            state.Units[index] = unit with { Unsent = null };
            return;
        }
        List<Guid> moved = unit.OffersMoved is { Count: > 0 } offers
            ? [.. (await LinksAsync(state, unit, codes, cancellationToken)).Select(item => item.Link.VariantId).Where(offers.Contains).Distinct()]
            : [];
        var number = state.Units.Count(other => other.Key.StartsWith($"{unit.Key}-n", StringComparison.Ordinal)) + 1;
        state.Units[index] = unit with
        {
            Codes = [.. unit.Codes.Except(codes, StringComparer.OrdinalIgnoreCase)],
            Unsent = null,
            OffersMoved = unit.OffersMoved is null ? null : [.. unit.OffersMoved.Except(moved)]
        };
        state.Units.Add(new SaleStatusUnit($"{unit.Key}-n{number}", unit.Label, codes, codes[0], unit.ProductIds) { OffersMoved = unit.OffersMoved is null ? null : moved });
        state.Store();
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task RecordIssuesAsync(State state, SaleStatusUnit unit, DateTimeOffset now, CancellationToken cancellationToken)
    {
        foreach (var code in unit.Accepted) await issues.ResolveAsync(state.TenantId, IssueKey(state, code), now, cancellationToken);
        foreach (var item in unit.Refused)
            await issues.RecordAsync(state.TenantId, IssueKey(state, item.Code), SafeCode(item.ErrorCode) ?? state.Code("REJECTED"),
                $"{state.Name} {state.Verb} işlemini reddetti: {Shown(state, unit, item.Code)}{Reason(item.Message)}", now, cancellationToken);
        foreach (var item in unit.Uncertain)
            await issues.RecordAsync(state.TenantId, IssueKey(state, item.Code), SafeCode(item.ErrorCode) ?? state.Code("UNCERTAIN"),
                $"{state.Name} {state.Verb} sonucu belirsiz: {Shown(state, unit, item.Code)}{Reason(item.Message)}. {state.Name} panelinden kontrol edin; yeniden gönderilmedi.", now, cancellationToken);
    }

    private static string IssueKey(State state, string code) => $"{state.Platform.Code.ToLowerInvariant()}-sale-status:{state.ConnectionId:N}:{code}";
    private static string Shown(State state, SaleStatusUnit unit, string code) => state.Platform.WholeFamily ? unit.Label : code;
    private static string Reason(string? message) => string.IsNullOrWhiteSpace(message) ? "" : $" ({message.Trim().TrimEnd('.')})";
    private static string? SafeCode(string? code) => string.IsNullOrWhiteSpace(code) ? null : code.Trim()[..Math.Min(code.Trim().Length, 128)];

    // A marketplace's own words in a message, at most MessageLength characters (Trendyol lists every failure reason of a barcode).
    internal const int MessageLength = 300;
    private static string? Clip(string? text) =>
        string.IsNullOrWhiteSpace(text) ? text : text.Trim().Length <= MessageLength ? text.Trim() : $"{text.Trim()[..(MessageLength - 1)]}…";

    // The variant links under the answered codes: every colour card of a PTT AVM product, else the barcodes themselves (in the link's
    // own id, or beside it where the link keeps the marketplace's variant id: SaleStatusPlatform.LinkCode). B-10.5: the link may hold
    // the barcode in another letter case than the answer (K28), compared upper-cased and trimmed on both sides.
    private async Task<List<(MarketplaceVariantLink Link, Guid Card)>> LinksAsync(State state, SaleStatusUnit unit, List<string> codes, CancellationToken cancellationToken)
    {
        if (codes.Count == 0) return [];
        var upper = codes.Select(code => code.Trim().ToUpperInvariant()).Distinct(StringComparer.Ordinal).ToArray();
        var (wholeFamily, byBarcode, cards) = (state.Platform.WholeFamily, state.Platform.LinkCode == SaleStatusLinkCode.ExternalBarcode, unit.ProductIds.ToArray());
        // The unit's own cards only (a job queued before 16 Dec 2026 names none), and only links that name a listing the marketplace holds.
        var anyCard = cards.Length == 0;
        var rows = await (from link in db.MarketplaceVariantLinks
                          join variant in db.ProductVariants on new { link.TenantId, Id = link.VariantId } equals new { variant.TenantId, variant.Id }
                          where link.TenantId == state.TenantId && link.ConnectionId == state.ConnectionId && (anyCard || cards.Contains(variant.ProductId))
                              && (link.HealthStatus == null || link.HealthStatus != MarketplaceVariantLinkHealth.NotFound && link.HealthStatus != MarketplaceVariantLinkHealth.Rejected
                                  && link.HealthStatus != MarketplaceVariantLinkHealth.Unlinked)
                              && (wholeFamily ||
                                  (byBarcode ? link.ExternalBarcode != null && upper.Contains(link.ExternalBarcode.Trim().ToUpper()) : upper.Contains(link.ExternalId.Trim().ToUpper())))
                          select new { Link = link, Card = variant.ProductId }).ToListAsync(cancellationToken);
        return [.. rows.Select(x => (x.Link, x.Card))];
    }

    // What a unit's answer names the link by, upper-cased as the answers are compared.
    private static string? AnsweredCode(State state, MarketplaceVariantLink link) =>
        SaleStatusPlatforms.CodeOf(state.Platform, link.ExternalId, link.ExternalBarcode)?.ToUpperInvariant();

    // Price and stock stop for a closing on a marketplace not known to take them while closed (paused before the call: AskAsync), and
    // an opening (an unclear one too: it may be selling already) brings paused offers back with their stock due. Returns the moved.
    private async Task<List<Guid>> ApplyOffersAsync(State state, SaleStatusUnit unit, List<(MarketplaceVariantLink Link, Guid Card)> links, CancellationToken cancellationToken)
    {
        if (state.Close && !state.Platform.PausesPriceStock) return [];
        var accepted = unit.Accepted.Select(code => code.Trim().ToUpperInvariant()).ToHashSet(StringComparer.Ordinal);
        return await MoveOffersAsync(state, links.Where(x => !state.Close || AnsweredCode(state, x.Link) is { } code && accepted.Contains(code)).Select(x => x.Link.VariantId), !state.Close,
            cancellationToken);
    }

    // The variants' offers turned ACTIVE (their stock due again) or INACTIVE where they are not so yet; the variants it moved.
    private async Task<List<Guid>> MoveOffersAsync(State state, IEnumerable<Guid> variantIds, bool active, CancellationToken cancellationToken)
    {
        var ids = variantIds.Distinct().ToArray();
        if (ids.Length == 0) return [];
        var from = active ? "INACTIVE" : "ACTIVE";
        var offers = await db.ChannelOffers.Where(x => x.TenantId == state.TenantId && x.ConnectionId == state.ConnectionId && ids.Contains(x.VariantId) && x.Status == from)
            .ToListAsync(cancellationToken);
        foreach (var offer in offers)
        {
            offer.Status = active ? "ACTIVE" : "INACTIVE";
            if (active) offer.LastStockProjectionVersion = null;
            offer.BumpVersion();
        }
        return [.. offers.Select(offer => offer.VariantId)];
    }

    // Where price and stock pause while closed, what this request moved goes back as it was for the codes the marketplace did not take
    // (all of them when codes is null): a refused or unsent opening is paused again, a refused closing or one the list still shows on
    // sale gets its sends back. An unclear closing stays paused: nothing may sell from a stock the panel stopped sending.
    private async Task<SaleStatusUnit> UndoOffersAsync(State state, SaleStatusUnit unit, IReadOnlyCollection<string>? codes, CancellationToken cancellationToken)
    {
        if (!state.Platform.PausesPriceStock || unit.OffersMoved is not { Count: > 0 } moved) return unit;
        var back = codes is null ? [.. moved]
            : (await LinksAsync(state, unit, [.. codes], cancellationToken)).Select(item => item.Link.VariantId).Where(moved.Contains).ToList();
        await MoveOffersAsync(state, back, active: state.Close, cancellationToken);
        return unit with { OffersMoved = [.. moved.Except(back)] };
    }

    // A later request of the owner (newer) owns its codes: this one moves neither the request mark nor the offers of those links.
    private static List<(MarketplaceVariantLink Link, Guid Card)> OwnLinks(State state, SaleStatusUnit unit, List<(MarketplaceVariantLink Link, Guid Card)> links, HashSet<string> newer) =>
        [.. links.Where(item => state.Platform.WholeFamily ? !unit.Codes.All(newer.Contains) : AnsweredCode(state, item.Link) is not { } code || !newer.Contains(code))];

    // R2: whatever price and stock the card's offers still owe goes now, as a send of the owner's own (he pressed the button),
    // not with the next automatic round. Nothing due queues nothing. Returns the job that carries it, or why none could be queued.
    private async Task<(Guid? JobId, string? Refusal)> QueueDueStockAsync(State state, SaleStatusUnit unit, Guid card, CancellationToken cancellationToken)
    {
        var build = await new PriceInventoryComposer(db).BuildAsync(state.TenantId, state.ConnectionId, new() { ProductId = card }, cancellationToken);
        if (!build.Succeeded && build.Error!.Code != "NO_EXTERNAL_CHANGES") return (null, build.Error.Message);
        if (!build.Succeeded)
            return (null, state.Platform.WholeFamily && await StillOwesAsync(state, unit, cancellationToken)
                ? $"değişen fiyat ve stok {state.Name} eşleştirmesi eksik olduğu için gönderilemiyor; Platformdan Ürün Çek ile eşleştirin" : null);
        var draft = build.Value!;
        var dedup = PriceInventoryOutboxPolicy.DedupKey(state.ConnectionId, draft.Lines);
        var id = Guid.CreateVersion7();
        var now = timeProvider.GetUtcNow();
        var payload = JsonSerializer.Serialize(new PriceInventoryJobPayload(id, state.ConnectionId, "SUBMIT", draft.PayloadHash, draft.PayloadJson, draft.Lines, null, null, null, card,
            Manual: true, Trigger: PriceStockSendTriggers.PanelSend));
        var queued = await Jobs.JobEnqueuer.EnqueueAsync(db, new IntegrationJobRequest(state.TenantId, state.ConnectionId, MarketplaceJobTypes.PriceInventorySync, payload, dedup, state.CorrelationId, now)
        {
            Id = id,
            EffectIdempotencyKey = $"{dedup}:{state.Job.Id:N}",
            Priority = JobPriorityPolicy.ForUser(MarketplaceJobTypes.PriceInventorySync),
            TriggerType = "user",
            MaxAttempts = 10,
            CreatedAt = now
        }, JobDedupPolicy.ReuseHeldElseRetire, cancellationToken);
        return (queued.JobId, null);
    }

    // "No change" is also what the build says of a product it cannot name (its PTT AVM barcode is not on the panel yet, so a product
    // with variants waits for the next product pull: PriceInventoryComposer.PttAvmProduct). Whether the unit's own cards still owe.
    private async Task<bool> StillOwesAsync(State state, SaleStatusUnit unit, CancellationToken cancellationToken)
    {
        var cards = unit.ProductIds.ToArray();
        var rows = await (from offer in db.ChannelOffers.AsNoTracking()
                          join variant in db.ProductVariants.AsNoTracking() on new { offer.TenantId, Id = offer.VariantId } equals new { variant.TenantId, variant.Id }
                          join link in db.MarketplaceVariantLinks.AsNoTracking() on new { offer.TenantId, offer.ConnectionId, offer.VariantId } equals new { link.TenantId, link.ConnectionId, link.VariantId }
                          join inventory in db.InventoryItems.AsNoTracking() on new { offer.TenantId, offer.VariantId } equals new { inventory.TenantId, inventory.VariantId }
                          where offer.TenantId == state.TenantId && offer.ConnectionId == state.ConnectionId && offer.Status == "ACTIVE" && inventory.LocationCode == "MAIN" && cards.Contains(variant.ProductId)
                          select new { Offer = offer, link.HealthStatus, inventory.ProjectionVersion }).ToListAsync(cancellationToken);
        return rows.Any(row => !MarketplaceVariantLinkHealth.SkipsPush(row.HealthStatus, variantScoped: false)
            && (row.Offer.LastStockProjectionVersion != row.ProjectionVersion || row.Offer.LastPriceHash != PriceInventoryComposer.CurrentPriceHash(state.Platform.Code, row.Offer)));
    }

    // ---- what the marketplace lists afterwards ----

    // Asked and not settled by an earlier read, or holding codes whose refused opening waits for the list (Recheck), and not read in
    // this round yet.
    private static bool ToRead(State state, SaleStatusUnit unit) =>
        unit.ReadCount <= state.Payload.ReadRound && (Asked(unit) && !Settled(unit) || unit.Recheck is { Count: > 0 });

    private static bool Settled(SaleStatusUnit unit) => unit.ReadBack is PanelSaleRequests.Confirmed or PanelSaleRequests.Unreported;

    private async Task<JobExecutionResult> ReadBackAsync(State state, CancellationToken cancellationToken)
    {
        var started = timeProvider.GetUtcNow();
        var reads = 0;
        for (var index = 0; index < state.Units.Count; index++)
        {
            if (!ToRead(state, state.Units[index])) continue;
            if (reads > 0 && timeProvider.GetUtcNow() - started >= SliceTime) return JobExecutionResult.Continue($"{state.Name} ürün listesi kontrol ediliyor: {index}/{state.Units.Count} ürün.");
            var (stop, answer, made, seen) = await ReadUnitAsync(state, index, started, reads, cancellationToken);
            reads = made;
            // A full quota or the slice's end: what was read so far stays on the unit and the next run reads on from there.
            if (stop is not null)
            {
                state.Store();
                await db.SaveChangesAsync(cancellationToken);
                return stop;
            }
            var unit = state.Units[index];
            var settled = Settled(unit);
            var outcome = settled ? unit.ReadBack : OutcomeOf(answer, state.Close);
            if (!settled && outcome == PanelSaleRequests.Confirmed) await SettleUnclearAsync(state, unit, cancellationToken);
            if (unit.Recheck is { Count: > 0 } && seen is not null) unit = await RecheckAsync(state, unit, seen, cancellationToken);
            state.Units[index] = unit with { ReadBack = outcome, ReadCount = state.Payload.ReadRound + 1 };
            // A marketplace whose list does not carry the sale state answers the same for every product: it is asked once.
            if (outcome == PanelSaleRequests.Unreported && !state.Platform.ReportsSaleState)
                for (var rest = index + 1; rest < state.Units.Count; rest++)
                    if (Asked(state.Units[rest])) state.Units[rest] = state.Units[rest] with { ReadBack = PanelSaleRequests.Unreported };
            state.Store();
            await db.SaveChangesAsync(cancellationToken);
        }
        var open = state.Units.Count(unit => Asked(unit) && unit.ReadBack is null or PanelSaleRequests.Different || unit.Recheck is { Count: > 0 });
        var next = state.Payload.ReadRound + 1;
        if (open == 0 || next >= ReadWaits.Count)
        {
            // A request the list still shows undone did not happen: a closing's paused price and stock flow again, an opening's are paused
            // again. Where a price and stock send opens the listing by itself (Hepsiburada), a closing the list still shows on sale keeps
            // them paused: sending would open it; the owner is told to look. Unknown stays as it is.
            for (var index = 0; index < state.Units.Count; index++)
                if (state.Units[index].ReadBack == PanelSaleRequests.Different && !(state.Close && state.Platform.StockSendOpens))
                    state.Units[index] = await UndoOffersAsync(state, state.Units[index], null, cancellationToken);
            state.Store();
            await db.SaveChangesAsync(cancellationToken);
            return Finish(state);
        }
        state.Store(state.Payload with { ReadRound = next });
        await db.SaveChangesAsync(cancellationToken);
        return JobExecutionResult.Continue($"{state.Name} {open} ürünün yeni durumunu henüz göstermiyor; yeniden bakılacak.", ReadWaits[next]);
    }

    // A refused opening's codes as the list reads them now (SaleStatusPlatform.StockSendOpens): closed, their brought-back offers are
    // paused again; on sale (the stock that went first opened them), the offers stay and the owner is told; unknown, nothing moves and
    // the next round reads them again.
    private async Task<SaleStatusUnit> RecheckAsync(State state, SaleStatusUnit unit, IReadOnlyDictionary<string, string?> seen, CancellationToken cancellationToken)
    {
        var recheck = unit.Recheck ?? [];
        List<string> closed = [.. recheck.Where(code => seen.TryGetValue(code, out var listed) && listed == ListingSaleState.OffSale)];
        List<string> open = [.. recheck.Where(code => seen.TryGetValue(code, out var listed) && listed == ListingSaleState.OnSale)];
        if (closed.Count > 0) unit = await UndoOffersAsync(state, unit, closed, cancellationToken);
        List<string> rest = [.. recheck.Except(closed, StringComparer.OrdinalIgnoreCase).Except(open, StringComparer.OrdinalIgnoreCase)];
        List<string> shownOpen = [.. (unit.OpenAfterRefusal ?? []).Union(open, StringComparer.OrdinalIgnoreCase)];
        return unit with { Recheck = rest.Count > 0 ? rest : null, OpenAfterRefusal = shownOpen.Count > 0 ? shownOpen : null };
    }

    // Null: the list did not name the product (or could not be read), which says nothing.
    private static string? OutcomeOf(ListingVerificationService.SaleStateAnswer? answer, bool close) =>
        answer is not { Listed: true } ? null
        : answer.State is null ? PanelSaleRequests.Unreported
        : answer.State == PanelSaleRequests.Of(close) ? PanelSaleRequests.Confirmed : PanelSaleRequests.Different;

    // The list shows what was asked: the call whose answer was unclear took effect, so its record and its issue close.
    private async Task SettleUnclearAsync(State state, SaleStatusUnit unit, CancellationToken cancellationToken)
    {
        if (unit.Uncertain.Count == 0 || !SpeaksForAll(state, unit)) return;
        var now = timeProvider.GetUtcNow();
        if (await effectGuard.FindAsync(state.TenantId, MarketplaceJobTypes.ProductArchive, state.EffectKey(unit), cancellationToken) is { CompletedAt: null } effect)
            (effect.CompletedAt, effect.Outcome) = (now, ExternalEffectReconcilePolicy.AppliedOutcome);
        foreach (var item in unit.Uncertain) await issues.ResolveAsync(state.TenantId, IssueKey(state, item.Code), now, cancellationToken);
    }

    // A whole-family product is read as one; a marketplace that lists each barcode's own state (Trendyol) has every asked barcode
    // read; one read of a Pazarama card names one of its barcodes, so it proves nothing about the others.
    private static bool SpeaksForAll(State state, SaleStatusUnit unit) => state.Platform.WholeFamily || state.Platform.ReportsSaleState || unit.Codes.Count == 1;

    // What the list says of the unit: its product (PTT AVM) or its first code (Pazarama, whose list says nothing of the state), else
    // every barcode that was asked, SaleStatusPlatform.ReadBatch a read (Trendyol 50), within the slice, with the codes of a refused
    // opening that wait for the list (Recheck; the answer is about the asked ones only, Seen hands back what each code showed). A
    // barcode read stays on the unit (Seen) while its round goes on, so a slice that ends or a full quota costs only what was not read
    // yet; a read that fails or a barcode the list does not name leaves this round's answer open (null), which says nothing, and the
    // next round reads all again.
    private async Task<(JobExecutionResult? Stop, ListingVerificationService.SaleStateAnswer? Answer, int Reads, IReadOnlyDictionary<string, string?>? Seen)> ReadUnitAsync(State state,
        int index, DateTimeOffset started, int reads, CancellationToken cancellationToken)
    {
        var unit = state.Units[index];
        var context = Context(state, $"{state.EffectKey(unit)}:read");
        if (state.Platform.WholeFamily || !state.Platform.ReportsSaleState)
        {
            var read = await listings.ReadSaleStateAsync(state.TenantId, state.ConnectionId, state.Platform, unit.Key, unit.ReadCode, context, cancellationToken);
            return read.Error is { Class: AdapterErrorClass.RateLimit } limited ? (JobExecutionResult.FromAdapterError(limited), null, reads + 1, null) : (null, read.Value, reads + 1, null);
        }
        List<string> asked = Settled(unit) ? [] : [.. unit.Accepted.Concat(unit.Uncertain.Select(item => item.Code)).Distinct(StringComparer.OrdinalIgnoreCase)];
        var reading = asked.Union(unit.Recheck ?? [], StringComparer.OrdinalIgnoreCase).ToList();
        var seen = new Dictionary<string, string?>(unit.Seen ?? new Dictionary<string, string?>(), StringComparer.OrdinalIgnoreCase);
        JobExecutionResult? stop = null;
        foreach (var chunk in reading.Where(code => !seen.ContainsKey(code)).Chunk(Math.Max(1, state.Platform.ReadBatch)))
        {
            if (reads > 0 && timeProvider.GetUtcNow() - started >= SliceTime)
            {
                stop = JobExecutionResult.Continue($"{state.Name} ürün listesi kontrol ediliyor: {index}/{state.Units.Count} ürün.");
                break;
            }
            reads++;
            var read = await listings.ReadSaleStatesAsync(state.TenantId, state.ConnectionId, state.Platform, chunk, context, cancellationToken);
            if (read.Error is { Class: AdapterErrorClass.RateLimit } limited) { stop = JobExecutionResult.FromAdapterError(limited); break; }
            // Any other failure leaves the rest unread: this round has no answer and the next one reads every barcode again.
            if (!read.IsSuccess) break;
            foreach (var (code, value) in read.Value!) seen[code] = value;
        }
        var whole = reading.All(seen.ContainsKey);
        // Kept only for the rest of this round (a slice that ended, a full quota): a later round reads every barcode afresh, so a state
        // read before a change on the marketplace is never mixed with one read after it.
        state.Units[index] = unit with { Seen = stop is not null && !whole && seen.Count > 0 ? seen : null };
        if (stop is not null || !whole) return (stop, null, reads, null);
        var states = asked.Select(code => seen[code]).Distinct().ToList();
        return (null, new(asked.Count > 0, states.Count == 1 ? states[0] : null), reads, seen);
    }

    // ---- what the owner is told ----

    private static JobExecutionResult Finish(State state)
    {
        var units = state.Units;
        var refused = units.Where(unit => unit.Refused.Count > 0).ToList();
        var unclear = units.Where(unit => unit.Uncertain.Count > 0 && !(unit.ReadBack == PanelSaleRequests.Confirmed && SpeaksForAll(state, unit))).ToList();
        var different = units.Where(unit => unit.ReadBack == PanelSaleRequests.Different && !unclear.Contains(unit)).ToList();
        var notSent = units.Count(unit => unit.Result == SaleStatusUnitResults.NotSent && unit.Message is null);
        var unfed = units.Where(unit => unit.Result == SaleStatusUnitResults.NotSent && unit.Message is not null).ToList();
        var stock = units.Where(unit => unit.StockNote is not null).ToList();
        var shownOpen = units.Where(unit => unit.OpenAfterRefusal is { Count: > 0 }).ToList();
        var unread = units.Where(unit => unit.Recheck is { Count: > 0 }).ToList();
        var parts = new List<string>();
        if (different.Count > 0)
            parts.Add($"{state.Name} isteği kabul etti ama {different.Count} ürünü hâlâ {(state.Close ? "satışta" : "satışa kapalı")} gösteriyor: {Labels(different)}."
                + (state.Close && state.Platform.StockSendOpens ? $" Fiyat ve stok gönderimi duraklatılmış kaldı, çünkü gönderim listingi kendiliğinden açardı; {state.Name} panelinden kontrol edin." : ""));
        if (unclear.Count > 0) parts.Add($"{unclear.Count} ürünün {state.Verb} sonucu belirsiz, yeniden gönderilmedi: {Labels(unclear)}. {state.Name} panelinden kontrol edin.");
        if (notSent > 0) parts.Add($"{state.Name} arka arkaya cevap vermediği için kalan {notSent} ürün gönderilmedi.");
        if (refused.Count > 0) parts.Add($"{state.Name} {refused.Count} ürün için {state.Verb} isteğini reddetti: {Labels(refused)}{Reason(refused[0].Message)}.");
        if (shownOpen.Count > 0)
            parts.Add($"{state.Name} açmayı reddettiği {shownOpen.Count} ürünü yine de satışta gösteriyor (önce giden fiyat ve stok açmış olabilir); fiyat ve stok gönderimi sürüyor: {Labels(shownOpen)}.");
        if (unread.Count > 0)
            parts.Add($"Açılması reddedilen {unread.Count} ürünün listedeki durumu okunamadı; fiyat ve stok gönderimi sürüyor, {state.Name} panelinden kontrol edin: {Labels(unread)}.");
        if (unfed.Count > 0) parts.Add($"{unfed.Count} ürün açılmadı, çünkü önce gitmesi gereken fiyat ve stoğu gönderilemedi: {Labels(unfed)}{Reason(unfed[0].Message)}.");
        if (stock.Count > 0) parts.Add($"{stock.Count} ürün için istek kabul edildi ama fiyat ve stoğu gönderilemedi: {Labels(stock)}{Reason(stock[0].StockNote)}.");
        var text = string.Join(" ", parts);
        if (unclear.Count > 0 || notSent > 0) return JobExecutionResult.ManualReview(state.Code("RESULT_UNKNOWN"), text);
        if (different.Count > 0) return JobExecutionResult.ManualReview(state.Code("NOT_APPLIED"), text);
        if (refused.Count > 0) return JobExecutionResult.Blocked(state.Code(units.Any(unit => unit.Accepted.Count > 0) ? "PARTIAL_FAILURE" : "REJECTED"), text);
        if (stock.Count + unfed.Count > 0) return JobExecutionResult.ManualReview(state.Code("STOCK_NOT_SENT"), text);
        return Quiet(state);
    }

    // Nothing went wrong: what is left to say is why the panel cannot vouch for the result itself.
    private static JobExecutionResult Quiet(State state)
    {
        var asked = state.Units.Where(Asked).ToList();
        if (asked.Count == 0) return JobExecutionResult.SuccessWithNote("SALE_STATUS_SUPERSEDED", "Aynı ürünler için daha yeni bir istek var; bu istek gönderilmedi.");
        if (asked.Any(unit => unit.ReadBack == PanelSaleRequests.Unreported))
            return JobExecutionResult.SuccessWithNote(state.Code("UNCONFIRMED"), $"{state.Name} isteği kabul etti. {state.Name} ürün listesinde satış durumunu bildirmediği için panel sonucu doğrulayamadı.");
        return asked.Any(unit => unit.ReadBack is null)
            ? JobExecutionResult.SuccessWithNote(state.Code("UNCONFIRMED"), $"{state.Name} isteği kabul etti ama ürünün yeni durumu okunamadı; gece kontrolünden sonra görünecek.")
            : JobExecutionResult.Success();
    }

    private static string Labels(IReadOnlyCollection<SaleStatusUnit> units)
    {
        var labels = units.Select(unit => unit.Label).Distinct(StringComparer.Ordinal).ToList();
        return string.Join(", ", labels.Take(5)) + (labels.Count > 5 ? $" ve {labels.Count - 5} ürün daha" : "");
    }

    private AdapterContext Context(State state, string idempotency) => new(state.TenantId, state.ConnectionId, state.CorrelationId, idempotency, timeProvider.GetUtcNow().AddMinutes(2));
}
