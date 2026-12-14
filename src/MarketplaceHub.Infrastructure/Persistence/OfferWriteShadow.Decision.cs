using System.Collections.Concurrent;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// Offer write model, phase F2 (first slice): the switch that lets a platform's automatic builds take their send decision from
// the model (OfferWriteDecision, OfferWriteModelDecider), the read of the model rows a decision needs, its counters and its
// measurement rows. With the switch off (the default) nothing here runs and no model row is read by a build.
// - MarketplaceSync:OfferWriteModel:DecideFrom:<PLATFORM> = MODEL (anything else, or nothing: LEGACY), read again every ten
//   seconds. It counts only while the shadow and the mirror are on: without them the model rows are not kept current.
// - The read runs on its own connection (never the build's transaction: a failed statement would abort it), with the shadow's
//   lock and statement timeouts; a failure or a timeout gives no rows, and every offer of that build is decided by legacy.
internal sealed partial class OfferWriteShadow
{
    public const string DecideFromKey = "MarketplaceSync:OfferWriteModel:DecideFrom";
    public const string DecideFromModel = "MODEL";

    private readonly ConcurrentDictionary<string, (bool On, long ReadAt)> decideFrom = new(StringComparer.Ordinal);
    private long decidedByModel, decisionFellBack, decisionNoCode, decisionReadFailures;

    // A fixed shadow (tests): the platforms whose builds decide from the model.
    internal IReadOnlySet<string> DecideFrom { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    public long DecidedByModel => Interlocked.Read(ref decidedByModel);
    public long DecisionFellBack => Interlocked.Read(ref decisionFellBack);
    public long DecisionNoCode => Interlocked.Read(ref decisionNoCode);
    public long DecisionReadFailures => Interlocked.Read(ref decisionReadFailures);

    public bool DecidesFromModel(string? platformCode)
    {
        if (string.IsNullOrWhiteSpace(platformCode) || !MirrorEnabled) return false;
        var platform = platformCode.Trim().ToUpperInvariant();
        if (configuration is null) return DecideFrom.Contains(platform);
        var now = Environment.TickCount64;
        if (decideFrom.TryGetValue(platform, out var cached) && now - cached.ReadAt < (long)switchRefresh.TotalMilliseconds) return cached.On;
        var on = string.Equals(configuration[$"{DecideFromKey}:{platform}"]?.Trim(), DecideFromModel, StringComparison.OrdinalIgnoreCase);
        decideFrom[platform] = (on, now);
        return on;
    }

    // The model rows of the given offers as they are committed now; null when they cannot be read in time.
    internal async Task<IReadOnlyDictionary<Guid, OfferWriteState>?> ReadDecisionRowsAsync(AppDbContext db, Guid tenantId, Guid[] offerIds, CancellationToken cancellationToken)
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
            Interlocked.Increment(ref decisionReadFailures);
            logger?.LogWarning(exception, "Offer write model decision: the model rows could not be read; the build decides by legacy");
            return null;
        }
    }

    internal void Count(OfferWriteDecision.Choice choice)
    {
        if (choice.Cause == OfferWriteDecision.NoCode) Interlocked.Increment(ref decisionNoCode);
        else if (choice.FromModel) Interlocked.Increment(ref decidedByModel);
        else Interlocked.Increment(ref decisionFellBack);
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
                fellBack = !choice.FromModel
            }),
            CreatedAt = now
        };
    }
}
