using System.Globalization;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Npgsql;
using NpgsqlTypes;

namespace MarketplaceHub.Infrastructure.Persistence;

// The offer write model's measurement (integration.offer_write_shadow_diffs), the only part of the model that is still a shadow:
// the rows that hold the model's send decision against the legacy rule (LEGACY_SENT_SHADOW_IDLE, LEGACY_SETTLED_SHADOW_DUE,
// IDLE_ON_LEGACY, MODEL_DECISION), the job results it could not fold plainly (SHADOW_INFLIGHT_OVERLAP, OUT_OF_ORDER_RESULT,
// UNKNOWN_AFTER_SETTLE), the in-transaction write against LastSent* (MIRROR_DIVERGED), the seed against the legacy record
// (SEED_MISMATCH) and the deep read's verdicts (AMBIGUOUS_VS_OBSERVED), and their insert. It decides nothing; the model's
// writer (OfferWriteModel.cs, OfferWriteModel.InTransaction.cs) calls it. Measurement of F4's first week (owner, 20 Dec 2026):
// it leaves once that week and three nights are read (ShadowCodeRegistryArchitectureTests, offer-write-shadow).
internal sealed partial class OfferWriteModel
{
    // The pipeline's decision of one build against the model's, lane by lane.
    private static IEnumerable<OfferWriteShadowDiff> CompareDecision(OfferWriteObservations.Batch batch, OfferWriteObservations.Item item, OfferWriteState row, OfferLane stock, OfferLane price, bool stockDue, bool priceDue, DateTimeOffset now)
    {
        var line = item.Outcome == OfferWriteObservations.LegacyOutcome.Line;
        var legacyStock = line && item.StockCarried;
        var legacyPrice = line && item.PriceCarried;
        var legacyHow = item.Outcome switch
        {
            OfferWriteObservations.LegacyOutcome.Settled => "SETTLED",
            OfferWriteObservations.LegacyOutcome.Line => "LINE_WITHOUT_FIELD",
            _ => "NO_LINE"
        };
        if (legacyStock && !stockDue)
            yield return Diff(batch, item, OfferWriteShadowDiffKinds.LegacySentShadowIdle, "STOCK", IdleReason(stock, item.Code), stock, row, now);
        if (!legacyStock && stockDue && !item.StockHeld)
            yield return Diff(batch, item, OfferWriteShadowDiffKinds.LegacySettledShadowDue, "STOCK", legacyHow, stock, row, now);
        // A price riding along a stock line the pipeline sent is the owner's 18 Nov rule; the stock row speaks for that line.
        if (legacyPrice && !priceDue && !legacyStock)
            yield return Diff(batch, item, OfferWriteShadowDiffKinds.LegacySentShadowIdle, "PRICE", IdleReason(price, item.Code), price, row, now);
        if (!legacyPrice && priceDue && item.PriceHoldReason is null)
            yield return Diff(batch, item, OfferWriteShadowDiffKinds.LegacySettledShadowDue, "PRICE", legacyHow, price, row, now);
        // Both agree not to send, but only because LEGACY (the pipeline's LastSent*) is trusted: counted apart for F1.
        if (!legacyStock && !stockDue && IdleOnLegacy(stock, item.Code))
            yield return Diff(batch, item, OfferWriteShadowDiffKinds.IdleOnLegacy, "STOCK", "LEGACY_EQUALS_DESIRED", stock, row, now);
        if (!legacyPrice && !priceDue && IdleOnLegacy(price, item.Code))
            yield return Diff(batch, item, OfferWriteShadowDiffKinds.IdleOnLegacy, "PRICE", "LEGACY_EQUALS_DESIRED", price, row, now);
    }

    // A lane that could send and is quiet only because its LEGACY value equals the desired one.
    private static bool IdleOnLegacy(OfferLane lane, string code) =>
        lane.InFlight is null && lane.Confirmed.State == OfferConfirmedStates.Legacy && OfferWriteStateMachine.MaySend(lane)
        && lane.Confirmed.Value == lane.Desired && string.Equals(lane.Confirmed.Code, code, StringComparison.Ordinal);

    // Why the model holds a lane the pipeline sent not due: the marketplace already confirmed the value (a new version of the
    // same value, which the model does not send by design), the value is already on its way, or another reason.
    private static string IdleReason(OfferLane lane, string code) =>
        lane.InFlight is { } inFlight && (inFlight.Value == lane.Desired || inFlight.Version == lane.DesiredVersion) ? "IN_FLIGHT_CARRIES_VALUE"
        : OfferConfirmedStates.Trusted(lane.Confirmed.State) && lane.Confirmed.Value == lane.Desired && string.Equals(lane.Confirmed.Code, code, StringComparison.Ordinal) ? "VALUE_ALREADY_CONFIRMED"
        : lane.SuppressedThrough is { } through && lane.DesiredVersion <= through ? "BASELINE"
        : lane.Mode != OfferLaneModes.Send ? $"MODE_{lane.Mode}"
        : lane.Desired is null ? "NO_DESIRED_VALUE"
        : lane.RefusedHash is not null ? "REFUSED"
        : "OTHER";

    private static OfferWriteShadowDiff Diff(OfferWriteObservations.Batch batch, OfferWriteObservations.Item item, string kind, string laneName, string reason, OfferLane lane, OfferWriteState row, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = batch.TenantId,
        ConnectionId = batch.ConnectionId,
        OfferId = item.OfferId,
        Kind = kind,
        Fingerprint = Short($"{laneName}:{reason}:v{lane.DesiredVersion}:{lane.Confirmed.State}", 200)!,
        Detail = JsonSerializer.Serialize(new
        {
            lane = laneName,
            reason,
            platform = batch.PlatformCode,
            code = item.Code,
            desired = lane.Desired?.ToString(),
            desiredVersion = lane.DesiredVersion,
            confirmed = lane.Confirmed.Value?.ToString(),
            confirmedState = lane.Confirmed.State,
            confirmedCode = lane.Confirmed.Code,
            inFlightJobId = lane.InFlight?.JobId,
            inFlight = lane.InFlight?.Value.ToString(),
            stockMarkCurrent = item.StockMarkCurrent,
            priceMarkCurrent = item.PriceMarkCurrent,
            legacyLastSent = laneName == "STOCK" ? item.LastSentQuantity?.ToString("0.####", CultureInfo.InvariantCulture) : item.LastSentSalePrice?.ToString("0.####", CultureInfo.InvariantCulture),
            legacyLastSentCode = item.LastSentCode,
            stockSource = row.StockSourceStamp,
            priceSource = row.PriceSourceStamp
        }),
        CreatedAt = now
    };

    // sameValue (an overlap only): whether the two sends carry one value (option E, plan of 11 Dec 2026).
    private static OfferWriteShadowDiff JobDiff(Guid tenantId, Guid connectionId, SendRow send, Guid jobId, string kind, string laneName, string reason, OfferLane lane, DateTimeOffset now, bool? sameValue = null)
    {
        var detail = JsonSerializer.SerializeToNode(new
        {
            lane = laneName,
            reason,
            result = send.Result,
            errorCode = send.ErrorCode,
            code = send.Barcode,
            sentQuantity = send.NewQuantity,
            sentSale = send.NewSalePrice,
            desired = lane.Desired?.ToString(),
            desiredVersion = lane.DesiredVersion,
            confirmed = lane.Confirmed.Value?.ToString(),
            confirmedState = lane.Confirmed.State,
            confirmedVersion = lane.Confirmed.Version,
            inFlightJobId = lane.InFlight?.JobId,
            inFlightVersion = lane.InFlight?.Version
        })!.AsObject();
        if (sameValue is { } same) detail["sameValue"] = same;
        return new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = connectionId,
            OfferId = send.OfferId,
            JobId = jobId,
            Kind = kind,
            Fingerprint = Short($"{laneName}:{jobId:N}:{send.Result}", 200)!,
            Detail = detail.ToJsonString(),
            CreatedAt = now
        };
    }

    // F1's measurement: a lane this fold applied a value to must hold what LastSent* holds now (the pipeline saved them in the
    // same transaction): the value and the address it is for. A stale result (an older send after a newer one) is left out: the
    // model keeps the newer value on purpose and OUT_OF_ORDER_RESULT counts it.
    private static IEnumerable<OfferWriteShadowDiff> MirrorDiffs(Guid tenantId, Guid connectionId, Guid jobId, Guid offerId, OfferWriteState row, LegacyValues legacy, (int Stock, int Price) lanes, DateTimeOffset now)
    {
        if (lanes.Stock == AppliedFresh && !(row.StockConfirmed == legacy.Quantity && string.Equals(row.StockConfirmedCode, legacy.Code, StringComparison.Ordinal)))
            yield return MirrorDiff("STOCK", row.StockConfirmed, row.StockConfirmedCode, legacy.Quantity, legacy.Code);
        if (lanes.Price == AppliedFresh && !(row.PriceConfirmedSale == legacy.Sale && row.PriceConfirmedList == (legacy.List ?? legacy.Sale) && string.Equals(row.PriceConfirmedCode, legacy.Code, StringComparison.Ordinal)))
            yield return MirrorDiff("PRICE", row.PriceConfirmedSale, row.PriceConfirmedCode, legacy.Sale, legacy.Code);

        OfferWriteShadowDiff MirrorDiff(string lane, decimal? model, string? modelCode, decimal? legacyValue, string? legacyCode) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = connectionId,
            OfferId = offerId,
            JobId = jobId,
            Kind = OfferWriteShadowDiffKinds.MirrorDiverged,
            Fingerprint = $"{lane}:{jobId:N}",
            Detail = JsonSerializer.Serialize(new
            {
                lane,
                platform = row.PlatformCode,
                model = model?.ToString("0.####", CultureInfo.InvariantCulture),
                modelCode,
                legacy = legacyValue?.ToString("0.####", CultureInfo.InvariantCulture),
                legacyCode,
                modelState = lane == "STOCK" ? row.StockConfirmedState : row.PriceConfirmedState
            }),
            CreatedAt = now
        };
    }

    private static OfferWriteShadowDiff SeedDiff(OfferWriteState row, string laneName, string legacy, OfferLane lane, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = row.TenantId,
        ConnectionId = row.ConnectionId,
        OfferId = row.OfferId,
        Kind = OfferWriteShadowDiffKinds.SeedMismatch,
        Fingerprint = $"{laneName}:seed",
        Detail = JsonSerializer.Serialize(new { lane = laneName, platform = row.PlatformCode, code = row.Code, legacyLastSent = legacy, desired = lane.Desired?.ToString(), desiredVersion = lane.DesiredVersion }),
        CreatedAt = now
    };

    private static async Task InsertDiffsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyList<OfferWriteShadowDiff> diffs, CancellationToken token)
    {
        if (diffs.Count == 0) return;
        await using var batch = new NpgsqlBatch(connection, transaction);
        foreach (var diff in diffs)
        {
            var command = new NpgsqlBatchCommand("""
                INSERT INTO integration.offer_write_shadow_diffs ("Id", "TenantId", "ConnectionId", "OfferId", "JobId", "Kind", "Fingerprint", "Detail", "CreatedAt")
                VALUES (@id, @t, @c, @o, @j, @k, @f, @d, @at)
                ON CONFLICT ("TenantId", "OfferId", "Kind", "Fingerprint") DO NOTHING
                """);
            command.Parameters.Add(new NpgsqlParameter("id", NpgsqlDbType.Uuid) { Value = diff.Id });
            command.Parameters.Add(new NpgsqlParameter("t", NpgsqlDbType.Uuid) { Value = diff.TenantId });
            command.Parameters.Add(new NpgsqlParameter("c", NpgsqlDbType.Uuid) { Value = diff.ConnectionId });
            command.Parameters.Add(new NpgsqlParameter("o", NpgsqlDbType.Uuid) { Value = diff.OfferId });
            command.Parameters.Add(new NpgsqlParameter("j", NpgsqlDbType.Uuid) { Value = (object?)diff.JobId ?? DBNull.Value });
            command.Parameters.Add(new NpgsqlParameter("k", NpgsqlDbType.Text) { Value = diff.Kind });
            command.Parameters.Add(new NpgsqlParameter("f", NpgsqlDbType.Text) { Value = diff.Fingerprint });
            command.Parameters.Add(new NpgsqlParameter("d", NpgsqlDbType.Jsonb) { Value = (object?)diff.Detail ?? DBNull.Value });
            command.Parameters.Add(new NpgsqlParameter("at", NpgsqlDbType.TimestampTz) { Value = diff.CreatedAt.ToUniversalTime() });
            batch.BatchCommands.Add(command);
        }
        await batch.ExecuteNonQueryAsync(token);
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

    private static OfferWriteShadowDiff ReadDiff(OfferWriteState row, string laneName, string verdict, OfferLane lane, OfferLaneValue seen, Guid runId,
        DateTimeOffset readStartedAt, DateTimeOffset? lastSendAt, DateTimeOffset now) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = row.TenantId,
            ConnectionId = row.ConnectionId,
            OfferId = row.OfferId,
            JobId = null,
            Kind = OfferWriteShadowDiffKinds.AmbiguousVsObserved,
            Fingerprint = $"{laneName}:run:{runId}",
            Detail = JsonSerializer.Serialize(new
            {
                lane = laneName,
                verdict,
                confirmed = lane.Confirmed.Value?.ToString(),
                confirmedAt = lane.Confirmed.At,
                observed = seen.ToString(),
                code = row.Code,
                platform = row.PlatformCode,
                runId,
                readStartedAt,
                lastSendAt = lastSendAt == DateTimeOffset.MaxValue ? null : lastSendAt
            }),
            CreatedAt = now
        };
}
