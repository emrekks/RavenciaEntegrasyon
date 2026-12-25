using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Pazarama;
using MarketplaceHub.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// Pazarama takes one price and stock request every 12.5 s and up to 3,000 lines in each, while every edited variant made a request of
// its own. With MarketplaceSync:StockPush:GatherPazaramaPriceSends on (off by default) the price edit or stock increase whose turn it is
// takes the ones of the same kind waiting behind it into its request. Only the number of requests changes: which lines go and with which
// values is the build's answer, as for a single send. A sale and any other stock decrease are never gathered; they keep their own place.
internal sealed class PriceSendGathering(
    AppDbContext db,
    IConfiguration configuration,
    TimeProvider timeProvider,
    JobWriteSwitches writeSwitches,
    Func<PriceInventoryComposer> composer,
    Func<PriceInventoryJobPayload, Task<ServiceResult<PriceInventoryDraft>>> rebuild)
{
    public const string Setting = "MarketplaceSync:StockPush:GatherPazaramaPriceSends";
    public const string GatheredCode = "PRICE_SEND_GATHERED";
    public const string GatheredSummary = "Toplu gönderime katıldı; fiyatı ve stoğu aynı mağazanın bekleyen değişiklikleriyle tek istekte gidiyor.";
    public const string LeftToOwnSendCode = "PRICE_SEND_LEFT_TO_OWN_SEND";
    internal const int MaximumJobs = 500;
    private const string LeftToNextPassNote = "Toplu istekte gitmedi; fiyatı ve stoğu sonraki bekleyen gönderimde yeniden gidecek.";
    private const string LeftToOwnSendNote = "Toplu istekte gitmedi; fiyatı ve stoğu kendi gönderimiyle yeniden gidecek.";

    // The dispatch whose turn it is.
    public sealed record Turn(Guid TenantId, Guid ConnectionId, Guid VariantId, Guid? JobId, string? SourceEventId, string Trigger, string CorrelationId, StockDispatchOrigin? Origin);

    private sealed record Waiting(IntegrationJob Job, Guid VariantId);

    private static string KeyPrefix(Guid connectionId) => $"price-inventory:{connectionId:N}:gathered:";

    // The dispatch's outcome when its values went into a gathered send (or already wait in one); null: it goes alone, as without the setting.
    public async Task<JobExecutionResult?> DispatchAsync(Turn turn, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId) = (turn.TenantId, turn.ConnectionId);
        if (turn.JobId is not { } jobId || turn.Origin is not { Tier: StockSendTier.PriceOrIncrease, FollowUp: null } || !string.Equals(configuration[Setting]?.Trim(), "true", StringComparison.OrdinalIgnoreCase)) return null;
        var platformCode = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId).Select(x => x.PlatformCode).SingleOrDefaultAsync(cancellationToken);
        if (PlatformProfile.TryOfIgnoreCase(platformCode)?.GathersPriceSends != true) return null;
        var changedAt = await StockDispatchOrigin.Job(db, tenantId, jobId).Select(x => x.CreatedAt).SingleAsync(cancellationToken);
        // One transaction holds the waiting rows from their read to their close; what a build settled stays settled when nothing is gathered.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var result = await GatherAsync(turn, changedAt, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private async Task<JobExecutionResult?> GatherAsync(Turn turn, DateTimeOffset changedAt, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId) = (turn.TenantId, turn.ConnectionId);
        var waiting = await WaitingAsync(tenantId, connectionId, turn.Trigger, changedAt, null, cancellationToken);
        var underWay = await LinesUnderWayAsync(tenantId, connectionId, cancellationToken);
        if (waiting.Count == 0 && !underWay.Any(line => line.VariantId == turn.VariantId)) return null;

        var variantIds = waiting.Select(x => x.VariantId).Append(turn.VariantId).Distinct().ToArray();
        var build = await BuildAsync(tenantId, connectionId, variantIds, cancellationToken);
        if (!build.Succeeded) return null;
        // Values a job or a gathered send already stands for are not sent a second time: a single send's own rules decide those.
        var keys = build.Value!.Lines.ToLookup(line => line.VariantId, line => PriceInventoryOutboxPolicy.DedupKey(connectionId, [line]));
        if (!keys.Contains(turn.VariantId)) return null;
        var gathered = underWay.Select(line => PriceInventoryOutboxPolicy.DedupKey(connectionId, [line])).ToHashSet(StringComparer.Ordinal);
        if (keys[turn.VariantId].All(gathered.Contains)) return Joined();
        var allKeys = keys.SelectMany(group => group).ToArray();
        var taken = (await db.IntegrationJobs.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.JobType == MarketplaceJobTypes.PriceInventorySync && allKeys.Contains(x.JobDedupKey))
                .Select(x => x.JobDedupKey).ToListAsync(cancellationToken))
            .Concat(gathered).ToHashSet(StringComparer.Ordinal);
        var free = keys.Where(group => !group.Any(taken.Contains)).Select(group => group.Key).ToArray();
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
            ModelChoices: draft.ModelChoices, ModelFirstPriceHolds: draft.ModelFirstPriceHolds, GatheredVariantIds: carried, GatheredChangedAt: changedAt);
        var delay = await writeSwitches.ExternalWriteDelaySecondsAsync(tenantId, connectionId, MarketplaceExternalWritePolicies.Stock, cancellationToken);
        JobEnqueuer.Add(db, new IntegrationJobRequest(tenantId, connectionId, MarketplaceJobTypes.PriceInventorySync, JsonSerializer.Serialize(payload), $"{KeyPrefix(connectionId)}{id:N}", turn.CorrelationId, now.AddSeconds(delay))
        {
            Id = id,
            Priority = JobPriorityPolicy.ForStockSend(StockSendTier.PriceOrIncrease),
            MaxAttempts = 10,
            CreatedAt = now
        });
        Close(tenantId, waiting, carried, now);
        await db.SaveChangesAsync(cancellationToken);
        return Joined();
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
        var waiting = moved.Length == 0 ? [] : await WaitingAsync(tenantId, connectionId, queued.Trigger ?? "", queued.GatheredChangedAt ?? DateTimeOffset.MinValue, moved, cancellationToken);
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
            ModelChoices = [.. (queued.ModelChoices ?? []).Where(choice => !movedOffers.Contains(choice.OfferId)), .. fresh?.ModelChoices ?? []],
            ModelFirstPriceHolds = [.. (queued.ModelFirstPriceHolds ?? []).Where(offerId => !movedOffers.Contains(offerId)), .. fresh?.ModelFirstPriceHolds ?? []]
        };
        var build = await rebuild(payload);
        if (!build.Succeeded) return null;
        var draft = build.Value!;
        payload = payload with { PayloadHash = draft.PayloadHash, PayloadJson = draft.PayloadJson, Lines = draft.Lines };
        job.PayloadJson = JsonSerializer.Serialize(payload);
        job.PayloadHash = TextValues.Sha256Hex(job.PayloadJson);
        Close(tenantId, waiting, [.. draft.Lines.Select(line => line.VariantId)], timeProvider.GetUtcNow());
        await db.SaveChangesAsync(cancellationToken);
        return (payload, draft);
    }

    // Lines of a gathered send that did not go although Pazarama did not refuse them (the split ended before them, or their part met a
    // passing error): each goes by itself. Queued like a late answer's correction (StockProjectionOutbox.EnqueueSupersededAsync), in
    // the caller's save: never gathered again, under the connection's switches and the order read wait, with what the marks say is due.
    public Task LeaveToOwnSendsAsync(Guid tenantId, Guid connectionId, Guid jobId, IReadOnlyCollection<Guid> variantIds, CancellationToken cancellationToken) =>
        StockProjectionOutbox.EnqueueSupersededAsync(db, tenantId, connectionId, jobId, variantIds, timeProvider.GetUtcNow(), cancellationToken);

    // The sends whose refused lines are told apart: a gathered one, and the 15-minute pass's batch ("Bekleyen Stok ve Fiyat Gönderimi"),
    // whatever the setting says. The pass's lines that did not go get no send of their own: their marks stay due, so a later pass takes
    // them, under its own rules (a first price stays held; the very same values again after an hour).
    // Only where a store's price sends can be gathered (Pazarama).
    public static bool Isolates(PriceInventoryJobPayload payload, string platformCode) => PlatformProfile.TryOfIgnoreCase(platformCode)?.GathersPriceSends == true
        && (payload.GatheredVariantIds is not null || payload is { Automatic: true, Trigger: PriceStockSendTriggers.Reconcile, Lines.Count: > 1 });

    public static void SettleLeft(PendingSendLog sendLog, PriceInventoryPushLine line, bool gathered) =>
        sendLog.Settle(line, PriceStockSendResults.Failed, PriceStockService.NotSentRowCode, gathered ? LeftToOwnSendNote : LeftToNextPassNote);

    // How a send whose refused lines were told apart ended, with its counts: the trace of the split on the job.
    // A pass's batch of which nothing was taken ends blocked: it keeps its key, so the same lines are not split again every pass.
    public static JobExecutionResult IsolatedResult(int taken, int refused, int left, bool anythingTaken, PriceInventoryJobPayload payload)
    {
        var (gathered, operationId) = (payload.GatheredVariantIds is not null, payload.ExternalOperationId);
        var summary = $"Pazarama toplu istek bölündü: {taken} satır gitti, {refused} satır reddedildi, {left} satır {(gathered ? "tek tek" : "sonraki bekleyen gönderimle")} yeniden gidecek.";
        return refused == 0 && (gathered || anythingTaken) ? JobExecutionResult.SuccessWithNote(LeftToOwnSendCode, summary)
            : !anythingTaken ? JobExecutionResult.Blocked("PRICE_INVENTORY_REJECTED", summary, operationId)
            : JobExecutionResult.ManualReview("PRICE_INVENTORY_PARTIAL_FAILURE", summary, operationId);
    }

    // Whether the request itself was split (a part names its position in the list).
    public static bool WasSplit(string? operationId) => PazaramaBatchMapper.ParseOperation(operationId ?? "").Any(part => part.Offset is not null);

    private Task<ServiceResult<PriceInventoryDraft>> BuildAsync(Guid tenantId, Guid connectionId, IReadOnlyCollection<Guid> variantIds, CancellationToken cancellationToken) =>
        composer().BuildAsync(tenantId, connectionId, new() { VariantIds = variantIds, Automatic = true }, cancellationToken);

    private static JobExecutionResult Joined() => JobExecutionResult.SuccessWithNote(GatheredCode, GatheredSummary);

    // The waiting dispatches of the store's price edits and increases of one kind (trigger), oldest first, locked until the transaction ends:
    // a worker leasing at that moment skips them, and one it already holds is skipped here. variantIds: only those variants'.
    // Left out: a late answer's correction, a variant whose decrease is still on its way (its stock goes at the decrease's place), and a
    // change whose order read is still awaited (decision C). Every change up to changedAt has passed that wait with the running job.
    private async Task<IReadOnlyList<Waiting>> WaitingAsync(Guid tenantId, Guid connectionId, string trigger, DateTimeOffset changedAt, IReadOnlyCollection<Guid>? variantIds, CancellationToken cancellationToken)
    {
        var priority = JobPriorityPolicy.ForStockSend(StockSendTier.PriceOrIncrease);
        var only = variantIds?.Select(StockProjectionOutbox.CorrelationId).ToArray();
        var jobs = await db.IntegrationJobs.FromSqlInterpolated($"""
            SELECT * FROM integration.jobs
            WHERE "TenantId" = {tenantId} AND "ConnectionId" = {connectionId} AND "JobType" = {MarketplaceJobTypes.StockProjectionDispatch}
                AND "Status" IN ('PENDING', 'RETRY_SCHEDULED') AND "Priority" = {priority} AND ({only}::text[] IS NULL OR "CorrelationId" = ANY ({only}::text[]))
            ORDER BY "CreatedAt", "Id" LIMIT {MaximumJobs - 1} FOR UPDATE SKIP LOCKED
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

    // The lines of the store's gathered sends that have not ended yet.
    private async Task<IReadOnlyList<PriceInventoryPushLine>> LinesUnderWayAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        var prefix = KeyPrefix(connectionId);
        var payloads = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.JobType == MarketplaceJobTypes.PriceInventorySync && x.JobDedupKey.StartsWith(prefix)
                && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled))
            .Select(x => x.PayloadJson).ToListAsync(cancellationToken);
        return [.. payloads.SelectMany(PriceInventoryJobSupersession.LinesOf)];
    }

    // The gathered dispatches end with the send that took their values, in its save. A variant the build left out keeps its own dispatch.
    private void Close(Guid tenantId, IReadOnlyList<Waiting> waiting, IReadOnlyCollection<Guid> carried, DateTimeOffset now)
    {
        var closed = waiting.Where(x => carried.Contains(x.VariantId)).ToList();
        foreach (var dispatch in closed) JobStateMachine.Cancel(db, dispatch.Job, now, GatheredCode, GatheredSummary, JobEvent.None);
        JobStateMachine.PublishBulk(db, tenantId, now, JobStatus.Cancelled, closed.Count);
    }
}
