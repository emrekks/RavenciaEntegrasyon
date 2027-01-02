using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Pazarama;
using MarketplaceHub.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// Every edited variant made a request of its own, while the marketplaces take hundreds of lines in one: a bulk price change of 1,620
// variants opened about 9,000 sends and filled the queue for an hour (2 Jan 2027). For a marketplace whose gathering is on (Enabled; off
// by default) the price edit or stock increase whose turn it is takes the ones of the same kind waiting behind it into its request. Only the number of requests changes: which lines go and with which
// values is the build's answer, as for a single send. A sale and any other stock decrease are never gathered; they keep their own place.
internal sealed class PriceSendGathering(
    AppDbContext db,
    IConfiguration configuration,
    TimeProvider timeProvider,
    JobWriteSwitches writeSwitches,
    Func<PriceInventoryComposer> composer,
    Func<PriceInventoryJobPayload, Task<ServiceResult<PriceInventoryDraft>>> rebuild)
{
    // Pazarama's own switch, the first one; the marketplaces gathering otherwise: platform codes with commas between.
    public const string PazaramaSetting = "MarketplaceSync:StockPush:GatherPazaramaPriceSends";
    public const string PlatformsSetting = "MarketplaceSync:StockPush:GatherPriceSendsOf";
    public const string GatheredCode = "PRICE_SEND_GATHERED";
    public const string GatheredSummary = "Toplu gönderime katıldı; fiyatı ve stoğu aynı mağazanın bekleyen değişiklikleriyle tek istekte gidiyor.";
    public const string LeftToOwnSendCode = "PRICE_SEND_LEFT_TO_OWN_SEND";
    internal const int MaximumJobs = 500;
    // In a dispatch's payload: the gathered send its values went into.
    public const string SendIdProperty = "gatheredJobId";
    internal const string LeftToOwnSendNote = "Toplu istekte gitmedi; fiyatı ve stoğu sonraki gönderimde yeniden gidecek.";

    public static bool Enabled(IConfiguration configuration, string platformCode)
    {
        var codes = (configuration[PlatformsSetting] ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (string.Equals(configuration[PazaramaSetting]?.Trim(), "true", StringComparison.OrdinalIgnoreCase)) codes.Add(PlatformCodes.Pazarama);
        return codes.Contains(platformCode);
    }

    // The dispatch whose turn it is.
    public sealed record Turn(Guid TenantId, Guid ConnectionId, Guid VariantId, Guid? JobId, string? SourceEventId, string Trigger, string CorrelationId, StockDispatchOrigin? Origin);

    private sealed record Waiting(IntegrationJob Job, Guid VariantId);

    private static string KeyPrefix(Guid connectionId) => $"price-inventory:{connectionId:N}:gathered:";

    // The dispatch's outcome when its values went into a gathered send (or already wait in one); null: it goes alone, as without the setting.
    public async Task<JobExecutionResult?> DispatchAsync(Turn turn, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId) = (turn.TenantId, turn.ConnectionId);
        if (turn.JobId is not { } jobId || turn.Origin is not { Tier: StockSendTier.PriceOrIncrease, FollowUp: null }) return null;
        var platformCode = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId).Select(x => x.PlatformCode).SingleOrDefaultAsync(cancellationToken);
        if (PlatformProfile.TryOfIgnoreCase(platformCode) is not { PriceSendGatherLimit: > 1 and var limit } || !Enabled(configuration, platformCode!)) return null;
        var changedAt = await StockDispatchOrigin.Job(db, tenantId, jobId).Select(x => x.CreatedAt).SingleAsync(cancellationToken);
        // One transaction holds the waiting rows from their read to their close; what a build settled stays settled when nothing is gathered.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var result = await GatherAsync(turn, changedAt, limit, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private async Task<JobExecutionResult?> GatherAsync(Turn turn, DateTimeOffset changedAt, int limit, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId) = (turn.TenantId, turn.ConnectionId);
        var waiting = await WaitingAsync(tenantId, connectionId, turn.Trigger, changedAt, null, limit, cancellationToken);
        var underWay = await LinesUnderWayAsync(tenantId, connectionId, cancellationToken);
        if (waiting.Count == 0 && !underWay.Any(x => x.Line.VariantId == turn.VariantId)) return null;

        var variantIds = waiting.Select(x => x.VariantId).Append(turn.VariantId).Distinct().ToArray();
        var build = await BuildAsync(tenantId, connectionId, variantIds, cancellationToken);
        if (!build.Succeeded) return null;
        // Values a job or a gathered send already stands for are not sent a second time: a single send's own rules decide those.
        var keys = build.Value!.Lines.ToLookup(line => line.VariantId, line => PriceInventoryOutboxPolicy.DedupKey(connectionId, [line]));
        if (!keys.Contains(turn.VariantId)) return null;
        var gathered = underWay.ToLookup(x => PriceInventoryOutboxPolicy.DedupKey(connectionId, [x.Line]), x => x.SendId, StringComparer.Ordinal);
        if (keys[turn.VariantId].All(gathered.Contains)) return await JoinedAsync(turn, gathered[keys[turn.VariantId].First()].Last(), cancellationToken);
        var allKeys = keys.SelectMany(group => group).ToArray();
        var taken = (await db.IntegrationJobs.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.JobType == MarketplaceJobTypes.PriceInventorySync && allKeys.Contains(x.JobDedupKey))
                .Select(x => x.JobDedupKey).ToListAsync(cancellationToken))
            .Concat(gathered.Select(x => x.Key)).ToHashSet(StringComparer.Ordinal);
        // Two lines of one marketplace code would make the marketplace (or the answer's reading) refuse the whole request: each goes by itself.
        var twice = PriceInventorySendPolicy.VariantsSharingACode(build.Value.Lines);
        var free = keys.Where(group => !group.Any(taken.Contains) && !twice.Contains(group.Key)).Select(group => group.Key).ToArray();
        if (free.Length < 2 || !free.Contains(turn.VariantId)) return null;
        if (free.Length < keys.Count) build = await BuildAsync(tenantId, connectionId, free, cancellationToken);
        if (!build.Succeeded) return null;

        var draft = build.Value!;
        var carried = draft.Lines.Select(line => line.VariantId).Distinct().ToArray();
        if (!carried.Contains(turn.VariantId)) return null;
        var now = timeProvider.GetUtcNow();
        await PriceInventoryOfferIssues.ResolveAsync(db, tenantId, connectionId, carried, now, cancellationToken);
        var id = Guid.CreateVersion7();
        var payload = new PriceInventoryJobPayload(id, connectionId, "SUBMIT", draft.PayloadHash, draft.PayloadJson, draft.Lines, null, null, Automatic: true, Trigger: turn.Trigger,
            ModelChoices: draft.ModelChoices, GatheredVariantIds: carried, GatheredChangedAt: changedAt);
        var delay = await writeSwitches.ExternalWriteDelaySecondsAsync(tenantId, connectionId, MarketplaceExternalWritePolicies.Stock, cancellationToken);
        JobEnqueuer.Add(db, new IntegrationJobRequest(tenantId, connectionId, MarketplaceJobTypes.PriceInventorySync, JsonSerializer.Serialize(payload), $"{KeyPrefix(connectionId)}{id:N}", turn.CorrelationId, now.AddSeconds(delay))
        {
            Id = id,
            Priority = JobPriorityPolicy.ForStockSend(StockSendTier.PriceOrIncrease),
            MaxAttempts = 10,
            CreatedAt = now
        });
        Close(tenantId, waiting, carried, id, now);
        await db.SaveChangesAsync(cancellationToken);
        return await JoinedAsync(turn, id, cancellationToken);
    }

    // A gathered send some of whose values changed before it went: it is not dropped. The unchanged lines go as queued. A changed one goes
    // with its present values when the change waits as a price edit or increase that may go now (its dispatch joins the send); any other
    // (a sale's, a decrease's, one whose order read is still awaited) is left to its own send. Null: nothing of it is left to send.
    public async Task<(PriceInventoryJobPayload Payload, PriceInventoryDraft Draft)?> RefreshAsync(IntegrationJob job, PriceInventoryJobPayload queued, PriceInventoryDraft current, CancellationToken cancellationToken)
    {
        if (queued.GatheredVariantIds is not { Count: > 0 } variantIds) return null;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var refreshed = await RefreshGatheredAsync(job, queued, variantIds, current, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return refreshed;
    }

    private async Task<(PriceInventoryJobPayload Payload, PriceInventoryDraft Draft)?> RefreshGatheredAsync(IntegrationJob job, PriceInventoryJobPayload queued, IReadOnlyList<Guid> variantIds,
        PriceInventoryDraft current, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId) = (job.TenantId, queued.ConnectionId);
        var now = current.Lines.ToLookup(line => line.VariantId);
        var then = queued.Lines.ToLookup(line => line.VariantId);
        var moved = variantIds.Where(variantId => !then[variantId].SequenceEqual(now[variantId])).ToArray();
        var waiting = moved.Length == 0 ? [] : await WaitingAsync(tenantId, connectionId, queued.Trigger ?? "", queued.GatheredChangedAt ?? DateTimeOffset.MinValue, moved, MaximumJobs, cancellationToken);
        var joining = waiting.Select(x => x.VariantId).Distinct().ToArray();
        var fresh = joining.Length == 0 ? null : (await BuildAsync(tenantId, connectionId, joining, cancellationToken)).Value;
        var joined = (fresh?.Lines ?? []).Select(line => line.VariantId).ToHashSet();
        var kept = variantIds.Where(variantId => !moved.Contains(variantId) || joined.Contains(variantId)).ToArray();
        if (kept.Length == 0) return null;
        // The model's choices of the unchanged offers stand as they were queued; the changed ones take those of the build just made.
        var movedOffers = moved.SelectMany(variantId => then[variantId].Concat(now[variantId])).Select(line => line.OfferId).ToHashSet();
        var payload = queued with
        {
            GatheredVariantIds = kept,
            ModelChoices = [.. (queued.ModelChoices ?? []).Where(choice => !movedOffers.Contains(choice.OfferId)), .. fresh?.ModelChoices ?? []]
        };
        var build = await rebuild(payload);
        if (!build.Succeeded) return null;
        var draft = build.Value!;
        payload = payload with { PayloadHash = draft.PayloadHash, PayloadJson = draft.PayloadJson, Lines = draft.Lines };
        job.PayloadJson = JsonSerializer.Serialize(payload);
        job.PayloadHash = TextValues.Sha256Hex(job.PayloadJson);
        Close(tenantId, waiting, [.. draft.Lines.Select(line => line.VariantId)], job.Id, timeProvider.GetUtcNow());
        await db.SaveChangesAsync(cancellationToken);
        return (payload, draft);
    }

    // Lines of a gathered send that did not go although the marketplace did not refuse them (Pazarama's split ended before them, their part
    // met a passing error, or the request was refused whole, which names no line): each goes by itself. Queued like a late answer's correction (StockProjectionOutbox.EnqueueSupersededAsync), in
    // the caller's save: never gathered again, under the connection's switches and the order read wait, with what the marks say is due.
    // Answers how many were queued: 0 when the store's automatic sends were closed meanwhile, so nothing says they go.
    public async Task<int> LeaveToOwnSendsAsync(Guid tenantId, Guid connectionId, Guid jobId, IReadOnlyCollection<Guid> variantIds, CancellationToken cancellationToken) =>
        variantIds.Count == 0 ? 0 : await StockProjectionOutbox.EnqueueSupersededAsync(db, tenantId, connectionId, jobId, variantIds, timeProvider.GetUtcNow(), cancellationToken);

    // A gathered send refused whole over its lines: no line is refused or marked sent, each goes by itself; the caller saves. Null: the
    // refusal stands as it is, also when no send of their own could be queued.
    public async Task<JobExecutionResult?> LeaveWholeAsync(Guid tenantId, Guid jobId, PriceInventoryJobPayload payload, AdapterError? refusal, CancellationToken cancellationToken)
    {
        if (!RefusedOverItsLines(payload, refusal)) return null;
        var queued = await LeaveToOwnSendsAsync(tenantId, payload.ConnectionId, jobId, payload.GatheredVariantIds!, cancellationToken);
        return queued == 0 ? null : JobExecutionResult.SuccessWithNote(LeftToOwnSendCode, $"Pazaryeri toplu isteği bütünüyle geri çevirdi; {queued} varyant tek tek gönderilecek.");
    }

    // The same when the refusal came as the batch's answer: its logged lines are settled and saved here.
    public async Task<JobExecutionResult?> LeaveRejectedAsync(Guid tenantId, Guid jobId, PriceInventoryJobPayload payload, CancellationToken cancellationToken)
    {
        if (await LeaveWholeAsync(tenantId, jobId, payload, null, cancellationToken) is not { } left) return null;
        await PriceStockSendLogRecorder.SettleAllAsync(db, tenantId, jobId, payload.ExternalOperationId!, PriceStockSendResults.Failed, PriceStockService.NotSentRowCode, LeftToOwnSendNote, timeProvider.GetUtcNow(), cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return left;
    }

    // A line of a gathered send that got no answer of its own goes by itself instead of waiting, with a problem record, for the next send.
    // notReached: the marketplace never got it. Otherwise (a failed upload that leaves it out) it may hold the new value all the same, so
    // the old one is no longer taken as confirmed.
    public static bool LeftToItsOwnSend(PriceInventoryJobPayload payload, PendingSendLog sendLog, PriceInventoryPushLine line, List<Guid> left, bool notReached)
    {
        if (payload.GatheredVariantIds is null) return false;
        left.Add(line.VariantId);
        if (notReached) SettleLeft(sendLog, line);
        else sendLog.Settle(line, PriceStockSendResults.Failed, "PRICE_INVENTORY_UPLOAD_FAILED", "Toplu yükleme başarısız döndü ve bu satırın sonucunu vermedi; fiyatı ve stoğu sonraki gönderimde yeniden gidecek.");
        return true;
    }

    public static void SettleLeft(PendingSendLog sendLog, PriceInventoryPushLine line) => sendLog.Settle(line, PriceStockSendResults.Failed, PriceStockService.NotSentRowCode, LeftToOwnSendNote);

    // Whether a refusal of the whole request speaks of a gathered send's lines: one of them may be bad, and alone it gets its own refusal
    // while the others go. A refused sign-in, a closed write switch (some adapters name it a Validation error) and the like would meet
    // every line the same way and stand as they are.
    public static bool RefusedOverItsLines(PriceInventoryJobPayload payload, AdapterError? refusal) =>
        payload is { GatheredVariantIds: not null, Lines.Count: > 1 } && (refusal is null || refusal.Class == AdapterErrorClass.Validation && !refusal.Code.EndsWith("EXTERNAL_WRITES_DISABLED", StringComparison.Ordinal));

    // A send cut off part-way or failed as a whole: what went, what goes by itself, what was refused and what waits for the next send.
    public static JobExecutionResult? LeftNote(int taken, int left, int refused, int waiting, string? operationId)
    {
        if (left == 0) return null;
        var summary = $"Toplu gönderim tamamlanmadı: {taken} satır gitti, {left} satır tek tek gönderilecek"
            + (refused > 0 ? $", {refused} satır uygulanmadı" : "") + (waiting > 0 ? $", {waiting} satır sonraki gönderimde yeniden gidecek" : "") + ".";
        return refused == 0 ? JobExecutionResult.SuccessWithNote(LeftToOwnSendCode, summary) : JobExecutionResult.ManualReview("PRICE_INVENTORY_PARTIAL_FAILURE", summary, operationId);
    }

    // How a send whose refused lines were told apart ended, with its counts: the trace of the split on the job.
    public static JobExecutionResult IsolatedResult(int taken, int refused, int left, string? operationId)
    {
        var summary = $"Pazarama toplu istek bölündü: {taken} satır gitti, {refused} satır reddedildi, {left} satır tek tek gönderilecek.";
        return refused == 0 ? JobExecutionResult.SuccessWithNote(LeftToOwnSendCode, summary)
            : taken == 0 ? JobExecutionResult.Blocked("PRICE_INVENTORY_REJECTED", summary, operationId)
            : JobExecutionResult.ManualReview("PRICE_INVENTORY_PARTIAL_FAILURE", summary, operationId);
    }

    // Whether the request itself was split (a part names its position in the list).
    public static bool WasSplit(string? operationId) => PazaramaBatchMapper.ParseOperation(operationId ?? "").Any(part => part.Offset is not null);

    private Task<ServiceResult<PriceInventoryDraft>> BuildAsync(Guid tenantId, Guid connectionId, IReadOnlyCollection<Guid> variantIds, CancellationToken cancellationToken) =>
        composer().BuildAsync(tenantId, connectionId, new() { VariantIds = variantIds, Automatic = true }, cancellationToken);

    // The running dispatch ends here; its worker writes the result, this the send it joined.
    private async Task<JobExecutionResult> JoinedAsync(Turn turn, Guid sendId, CancellationToken cancellationToken)
    {
        var (json, hash) = WithSend(await StockDispatchOrigin.Job(db, turn.TenantId, turn.JobId!.Value).Select(x => x.PayloadJson).SingleAsync(cancellationToken), sendId);
        await db.IntegrationJobs.Where(x => x.TenantId == turn.TenantId && x.Id == turn.JobId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.PayloadJson, json).SetProperty(x => x.PayloadHash, hash), cancellationToken);
        return JobExecutionResult.SuccessWithNote(GatheredCode, GatheredSummary);
    }

    // The waiting dispatches of the store's price edits and increases of one kind (trigger), oldest first, locked until the transaction ends:
    // a worker leasing at that moment skips them, and one it already holds is skipped here. variantIds: only those variants'.
    // Left out: a late answer's correction, a variant whose decrease is still on its way (its stock goes at the decrease's place), and a
    // change whose order read is still awaited (decision C). Every change up to changedAt has passed that wait with the running job.
    private async Task<IReadOnlyList<Waiting>> WaitingAsync(Guid tenantId, Guid connectionId, string trigger, DateTimeOffset changedAt, IReadOnlyCollection<Guid>? variantIds, int limit, CancellationToken cancellationToken)
    {
        var priority = JobPriorityPolicy.ForStockSend(StockSendTier.PriceOrIncrease);
        var only = variantIds?.Select(StockProjectionOutbox.CorrelationId).ToArray();
        var jobs = await db.IntegrationJobs.FromSqlInterpolated($"""
            SELECT * FROM integration.jobs
            WHERE "TenantId" = {tenantId} AND "ConnectionId" = {connectionId} AND "JobType" = {MarketplaceJobTypes.StockProjectionDispatch}
                AND "Status" IN ('PENDING', 'RETRY_SCHEDULED') AND "Priority" = {priority} AND ({only}::text[] IS NULL OR "CorrelationId" = ANY ({only}::text[]))
            ORDER BY "CreatedAt", "Id" LIMIT {limit - 1} FOR UPDATE SKIP LOCKED
            """).ToListAsync(cancellationToken);
        var waiting = jobs.Select(job => Read(job, trigger)).OfType<Waiting>().ToList();
        if (waiting.Count == 0) return [];
        var correlations = waiting.Select(x => x.Job.CorrelationId).Distinct().ToArray();
        var decreasing = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && correlations.Contains(x.CorrelationId) && x.Priority >= JobPriorityPolicy.Realtime && x.Priority < priority
                && (x.JobType == MarketplaceJobTypes.StockProjectionDispatch || x.JobType == MarketplaceJobTypes.PriceInventorySync)
                && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled))
            .Select(x => x.CorrelationId).Distinct().ToListAsync(cancellationToken);
        waiting.RemoveAll(x => decreasing.Contains(x.Job.CorrelationId));
        if (waiting.Count == 0) return [];
        var newest = waiting.Max(x => x.Job.CreatedAt);
        if (newest > changedAt && await OrderFreshnessWait.WaitsAsync(db, configuration, timeProvider, tenantId, connectionId, newest, cancellationToken))
            waiting.RemoveAll(x => x.Job.CreatedAt > changedAt);
        return waiting;
    }

    private static Waiting? Read(IntegrationJob job, string trigger)
    {
        try
        {
            using var payload = JsonDocument.Parse(job.PayloadJson);
            if (payload.RootElement.ValueKind != JsonValueKind.Object) return null;
            var source = payload.RootElement.TryGetProperty("sourceEventId", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (source?.StartsWith(StockProjectionOutboxPolicy.SupersededSourcePrefix, StringComparison.Ordinal) == true || PriceStockSendTriggers.FromSourceEvent(source) != trigger) return null;
            return payload.RootElement.TryGetProperty("variantId", out var id) && id.ValueKind == JsonValueKind.String && id.TryGetGuid(out var variantId) ? new(job, variantId) : null;
        }
        // A malformed dispatch is left to its own run, which names it.
        catch (JsonException) { return null; }
    }

    // The lines of the store's gathered sends that have not ended yet, the oldest send's first.
    private async Task<IReadOnlyList<(Guid SendId, PriceInventoryPushLine Line)>> LinesUnderWayAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        var prefix = KeyPrefix(connectionId);
        var payloads = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.JobType == MarketplaceJobTypes.PriceInventorySync && x.JobDedupKey.StartsWith(prefix)
                && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled))
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).Select(x => new { x.Id, x.PayloadJson }).ToListAsync(cancellationToken);
        return [.. payloads.SelectMany(send => PriceInventoryJobSupersession.LinesOf(send.PayloadJson).Select(line => (send.Id, line)))];
    }

    // İşlem Takibi: the gathered send a dispatch joined, while it still carries the dispatch's variant. Null: a later change took the variant
    // out of it, it is deleted, or the dispatch ended before the id was written down.
    public static async Task<IntegrationJob?> JoinedSendAsync(AppDbContext db, Guid tenantId, Guid? sendId, Guid variantId, CancellationToken cancellationToken)
    {
        var send = sendId is null ? null : await db.IntegrationJobs.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == sendId && x.JobType == MarketplaceJobTypes.PriceInventorySync, cancellationToken);
        return send is not null && JsonSerializer.Deserialize<PriceInventoryJobPayload>(send.PayloadJson)?.GatheredVariantIds?.Contains(variantId) == true ? send : null;
    }

    // The id goes into the dispatch's own payload, beside the variant and the change it names; its own next run reads only those two.
    private static (string Json, string Hash) WithSend(string payloadJson, Guid sendId)
    {
        var payload = System.Text.Json.Nodes.JsonNode.Parse(payloadJson)!.AsObject();
        // Without dashes: the job search finds a job by its dashed id in any payload, and a link to the send must not list its dispatches.
        payload[SendIdProperty] = sendId.ToString("N");
        var json = payload.ToJsonString();
        return (json, TextValues.Sha256Hex(json));
    }

    // The gathered dispatches end with the send that took their values, in its save. A variant the build left out keeps its own dispatch.
    private void Close(Guid tenantId, IReadOnlyList<Waiting> waiting, IReadOnlyCollection<Guid> carried, Guid sendId, DateTimeOffset now)
    {
        var closed = waiting.Where(x => carried.Contains(x.VariantId)).ToList();
        foreach (var dispatch in closed)
        {
            (dispatch.Job.PayloadJson, dispatch.Job.PayloadHash) = WithSend(dispatch.Job.PayloadJson, sendId);
            JobStateMachine.Cancel(db, dispatch.Job, now, GatheredCode, GatheredSummary, JobEvent.None);
        }
        JobStateMachine.PublishBulk(db, tenantId, now, JobStatus.Cancelled, closed.Count);
    }
}
