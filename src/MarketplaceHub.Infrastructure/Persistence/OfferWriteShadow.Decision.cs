using System.Collections.Concurrent;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// Offer write model, phases F2-F3: the switch that lets a platform's automatic builds take their send decision from the model
// (OfferWriteDecision, OfferWriteModelDecider), the model read a decision needs, its counters and its measurement rows.
// - MarketplaceSync:OfferWriteModel:DecideFrom:<PLATFORM> = MODEL or LEGACY (any other value: LEGACY; empty or missing: the code's
//   default, ModelByDefault), read again every ten seconds; it counts only while the shadow and the mirror are on.
// - The read runs on its own connection with the shadow's timeouts; a failure gives no rows and the whole build decides by legacy.
internal sealed partial class OfferWriteShadow
{
    public const string DecideFromKey = "MarketplaceSync:OfferWriteModel:DecideFrom";
    public const string DecideFromModel = "MODEL";
    // F3 (owner's F2 approval of 13 Dec 2026, live on Trendyol since 14 Dec): platforms deciding from the model unless set to LEGACY.
    internal static readonly IReadOnlySet<string> ModelByDefault = new HashSet<string>(StringComparer.Ordinal)
        { PlatformCodes.Trendyol, PlatformCodes.N11, PlatformCodes.Shopify, PlatformCodes.Hepsiburada, PlatformCodes.Pazarama, PlatformCodes.PttAvm };

    private readonly ConcurrentDictionary<string, (bool On, long ReadAt)> decideFrom = new(StringComparer.Ordinal);
    private long decidedByModel, decisionFellBack, decisionNoCode, decisionReadFailures, confirmedReadFailures;

    // A fixed shadow (tests): the platforms whose builds decide from the model.
    internal IReadOnlySet<string> DecideFrom { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    public long DecidedByModel => Interlocked.Read(ref decidedByModel);
    public long DecisionFellBack => Interlocked.Read(ref decisionFellBack);
    public long DecisionNoCode => Interlocked.Read(ref decisionNoCode);
    public long DecisionReadFailures => Interlocked.Read(ref decisionReadFailures);
    // F3-F4: reads of "sent" (OfferConfirmedReader, PriceStockSendLogRecorder) that failed or ran out of time: LastSent* was used.
    public long ConfirmedReadFailures => Interlocked.Read(ref confirmedReadFailures);

    public bool DecidesFromModel(string? platformCode)
    {
        if (string.IsNullOrWhiteSpace(platformCode) || !MirrorEnabled) return false;
        var platform = platformCode.Trim().ToUpperInvariant();
        if (configuration is null) return DecideFrom.Contains(platform);
        var now = Environment.TickCount64;
        if (decideFrom.TryGetValue(platform, out var cached) && now - cached.ReadAt < (long)switchRefresh.TotalMilliseconds) return cached.On;
        var value = configuration[$"{DecideFromKey}:{platform}"]?.Trim();
        var on = string.IsNullOrEmpty(value) ? ModelByDefault.Contains(platform) : string.Equals(value, DecideFromModel, StringComparison.OrdinalIgnoreCase);
        decideFrom[platform] = (on, now);
        return on;
    }

    // Slice 2: MarketplaceSync:OfferWriteModel:Accept:<PLATFORM> = the reasons of parting for which the model's answer is used
    // (a lane legacy would send is left out). Empty or missing: AcceptByDefault (F4); NONE: none (every parting falls back to legacy). Only
    // OfferWriteDecision.AcceptableReasons count (VALUE_ALREADY_CONFIRMED on the price lane only, said in a start-up line); any other
    // name is ignored and named in a warning (at start-up, by
    // WarnAboutAcceptSwitches, and whenever the value read changes). Read like DecideFrom (every ten seconds; on live an
    // environment variable, read at process start).
    public const string AcceptKey = "MarketplaceSync:OfferWriteModel:Accept";
    // F4 (owner, 20 Dec 2026: "Evet, göndermesin"): a value already on its way, or a price the marketplace already confirmed, is not sent again.
    internal const string AcceptByDefault = OfferWriteDecision.InFlightCarriesValue + "," + OfferWriteDecision.ValueAlreadyConfirmed;
    internal const string AcceptNone = "NONE";
    private readonly ConcurrentDictionary<string, (IReadOnlySet<string> Reasons, string? Value, long ReadAt)> accept = new(StringComparer.Ordinal);
    private long decisionAccepted;

    // A fixed shadow (tests): the accepted reasons per platform.
    internal IReadOnlyDictionary<string, string> Accept { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    public long DecisionAccepted => Interlocked.Read(ref decisionAccepted);

    public IReadOnlySet<string> AcceptedReasons(string? platformCode)
    {
        if (string.IsNullOrWhiteSpace(platformCode)) return EmptyReasons;
        var platform = platformCode.Trim().ToUpperInvariant();
        var now = Environment.TickCount64;
        if (accept.TryGetValue(platform, out var cached) && now - cached.ReadAt < (long)switchRefresh.TotalMilliseconds) return cached.Reasons;
        var value = configuration is null ? Accept.GetValueOrDefault(platform) : configuration[$"{AcceptKey}:{platform}"] is { } set && !string.IsNullOrWhiteSpace(set) ? set : AcceptByDefault;
        var (reasons, ignored) = string.Equals(value?.Trim(), AcceptNone, StringComparison.OrdinalIgnoreCase) ? (EmptyReasons, (IReadOnlyList<string>)[]) : OfferWriteDecision.ParseAccepted(value);
        if (ignored.Count > 0 && !string.Equals(cached.Value, value, StringComparison.Ordinal))
            logger?.LogWarning("Offer write model: {Key}:{Platform} names reasons that cannot be accepted and are ignored: {Ignored} (acceptable: {Acceptable})",
                AcceptKey, platform, string.Join(", ", ignored), string.Join(", ", OfferWriteDecision.AcceptableReasons));
        if (reasons.Contains(OfferWriteDecision.ValueAlreadyConfirmed) && !string.Equals(cached.Value, value, StringComparison.Ordinal))
            logger?.LogInformation("Offer write model: {Key}:{Platform} accepts {Reasons}; {Confirmed} applies to the price lane only (a stock lane is sent)",
                AcceptKey, platform, string.Join(", ", reasons), OfferWriteDecision.ValueAlreadyConfirmed);
        accept[platform] = (reasons, value, now);
        return reasons;
    }

    private static readonly IReadOnlySet<string> EmptyReasons = new HashSet<string>(StringComparer.Ordinal);

    // At start-up: every platform's Accept value is read once, so a reason that cannot be accepted is named in the log at once.
    internal void WarnAboutAcceptSwitches(IEnumerable<string> platformCodes)
    {
        foreach (var platform in platformCodes) AcceptedReasons(platform);
    }

    // The model rows of the given offers as they are committed now; null when they cannot be read in time. reader: who reads them
    // when it is not a build's send decision (a reader of "sent" that then uses LastSent*), named in the warning and counted in
    // ConfirmedReadFailures; null: a send decision (DecisionReadFailures).
    internal async Task<IReadOnlyDictionary<Guid, OfferWriteState>?> ReadDecisionRowsAsync(AppDbContext db, Guid tenantId, Guid[] offerIds, CancellationToken cancellationToken, string? reader = null)
    {
        if (offerIds.Length == 0) return new Dictionary<Guid, OfferWriteState>();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Timeout);
            await using var connection = Source(db)();
            if (connection.State != System.Data.ConnectionState.Open) await connection.OpenAsync(timeout.Token);
            Dictionary<Guid, OfferWriteState> rows = [];
            await InTransactionAsync(connection, async transaction => rows = await ReadStatesAsync(connection, transaction, tenantId, offerIds, timeout.Token), timeout.Token);
            return rows;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            Interlocked.Increment(ref reader is null ? ref decisionReadFailures : ref confirmedReadFailures);
            if (reader is null) logger?.LogWarning(exception, "Offer write model decision: the model rows could not be read; the build decides by legacy");
            else logger?.LogWarning(exception, "Offer write model: {Reader} could not read the model rows; LastSent* is used", reader);
            return null;
        }
    }

    // F4b: the given offers' sends since the given moment, newest first (the send log: when, and the stock and sale price each carried),
    // for the retry bound of a lane in doubt (OfferWriteModelDecider.DoubtResendsSpent); on the shadow's own connection and timeout; null
    // when it cannot be read in time (counted as a failed model read, logged).
    internal async Task<IReadOnlyDictionary<Guid, List<OfferSendTrace>>?> ReadSendTracesAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid[] offerIds, DateTimeOffset since, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Timeout);
            if (BeforeAcceptGuards is { } hook) await hook(timeout.Token);
            await using var connection = Source(db)();
            if (connection.State != System.Data.ConnectionState.Open) await connection.OpenAsync(timeout.Token);
            await using var log = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).Options);
            var from = since.ToUniversalTime();
            var sent = await log.PriceStockSendLogs.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && offerIds.Contains(x.OfferId) && x.CreatedAt >= from)
                .OrderByDescending(x => x.CreatedAt)
                .Select(x => new { x.OfferId, x.JobId, x.CreatedAt, x.NewQuantity, x.NewSalePrice, x.Trigger }).ToListAsync(timeout.Token);
            // F4c: which lanes each send carried only for their doubt, from its job's recorded choices (a job removed since: none).
            var jobIds = sent.Select(x => x.JobId).Distinct().ToArray();
            var payloads = await log.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenantId && jobIds.Contains(x.Id)).Select(x => new { x.Id, x.PayloadJson }).ToListAsync(timeout.Token);
            var doubt = payloads.SelectMany(job => ModelChoicesOf(job.PayloadJson).Select(choice => (Key: (job.Id, choice.OfferId), Choice: choice)))
                .GroupBy(x => x.Key).ToDictionary(group => group.Key, group => group.First().Choice);
            OfferSendTrace Trace(Guid jobId, Guid offerId, DateTimeOffset at, decimal? quantity, decimal? sale, string trigger) =>
                doubt.GetValueOrDefault((jobId, offerId)) is { } choice ? new(at, quantity, sale, trigger, choice.DoubtStock, choice.DoubtPrice) : new(at, quantity, sale, trigger);
            return sent.GroupBy(x => x.OfferId).ToDictionary(group => group.Key, group => group.Select(x => Trace(x.JobId, x.OfferId, x.CreatedAt, x.NewQuantity, x.NewSalePrice, x.Trigger)).ToList());
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            Interlocked.Increment(ref decisionReadFailures);
            logger?.LogWarning(exception, "Offer write model decision: the retry bound of the lanes in doubt could not be read; this build sends none for its doubt alone");
            return null;
        }
    }

    private static IEnumerable<OfferModelChoice> ModelChoicesOf(string payloadJson)
    {
        try { return JsonSerializer.Deserialize<PriceInventoryJobPayload>(payloadJson)?.ModelChoices ?? []; }
        catch (JsonException) { return []; }
    }

    // A test's hook: runs first in ReadAcceptGuardsAsync and ReadSendTracesAsync (a read that fails or hangs).
    internal Func<CancellationToken, Task>? BeforeAcceptGuards { get; init; }

    // What an accepted reason needs besides the model rows: the variants whose price Trendyol refused (open marks) and which of the
    // given in-flight jobs are still queued, running or retrying. On the shadow's own connection and timeout, never the build's
    // context or transaction; null when it cannot be read in time (counted as a failed model read, logged): the caller then
    // accepts nothing in that build.
    internal async Task<(IReadOnlySet<Guid> Refused, IReadOnlySet<Guid> Active)?> ReadAcceptGuardsAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid[] inFlightJobs, CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Timeout);
            if (BeforeAcceptGuards is { } hook) await hook(timeout.Token);
            await using var connection = Source(db)();
            if (connection.State != System.Data.ConnectionState.Open) await connection.OpenAsync(timeout.Token);
            HashSet<Guid> active = [];
            await InTransactionAsync(connection, async transaction => active = await ActiveJobsAsync(connection, transaction, inFlightJobs, timeout.Token), timeout.Token);
            await using var guards = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).Options);
            var refused = (await TrendyolPriceRefusal.OpenMarksAsync(guards, tenantId, connectionId, timeout.Token)).Keys.ToHashSet();
            return (refused, active);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            Interlocked.Increment(ref decisionReadFailures);
            logger?.LogWarning(exception, "Offer write model decision: the accepted reasons' guards could not be read; this build accepts no reason");
            return null;
        }
    }

    internal void Count(OfferWriteDecision.Choice choice)
    {
        if (choice.Cause == OfferWriteDecision.NoCode) Interlocked.Increment(ref decisionNoCode);
        else if (choice.FromModel && choice.Cause?.StartsWith(OfferWriteDecision.AcceptedPrefix, StringComparison.Ordinal) == true) Interlocked.Increment(ref decisionAccepted);
        else Interlocked.Increment(ref choice.FromModel ? ref decidedByModel : ref decisionFellBack);
    }

    // One measurement row per offer, cause and desired versions where the model's answer was not used (MODEL_DECISION).
    private static IEnumerable<OfferWriteShadowDiff> DecisionDiffs(OfferWriteObservations.Batch batch, OfferWriteObservations.Item item, OfferWriteState row, DateTimeOffset now)
    {
        if (item.ModelChoice is not { } choice || choice.FromModel && choice.Cause is null) yield break;
        yield return new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = batch.TenantId,
            ConnectionId = batch.ConnectionId,
            OfferId = item.OfferId,
            Kind = OfferWriteShadowDiffKinds.ModelDecision,
            Fingerprint = Short($"{choice.Cause}:s{row.StockDesiredVersion}:p{row.PriceDesiredVersion}", 200)!,
            Detail = JsonSerializer.Serialize(new
            {
                cause = choice.Cause,
                platform = batch.PlatformCode,
                code = item.Code,
                usedStock = choice.Fields.Stock,
                usedPrice = choice.Fields.Price,
                modelStock = choice.Model?.Stock,
                modelPrice = choice.Model?.Price,
                fellBack = !choice.FromModel,
                skippedStock = choice.Skipped.Stock,
                skippedPrice = choice.Skipped.Price
            }),
            CreatedAt = now
        };
    }
}
