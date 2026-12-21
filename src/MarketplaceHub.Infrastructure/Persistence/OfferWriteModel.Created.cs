using System.Data.Common;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace MarketplaceHub.Infrastructure.Persistence;

// The values an accepted product create carried, confirmed on the offers' model rows (CreatedOfferPrices), in the approval's own
// transaction beside LastSent*: a row the seeder made before the approval holds no price, and the first-price rule reads the row
// (PriceInventoryComposer.FirstPriceHeld). An offer without a row gets none here: its first fold starts it from LastSent*.
// The caller holds the savepoint both records share: false means the model could not take them (a store fault, the mirror's time
// budget, a row other writers kept moving) and the caller rolls both back, so the price stays held and the approval's save stands.
internal sealed partial class OfferWriteModel
{
    // Quantity: null when a later stock send already recorded its own.
    internal sealed record CreatedSend(Guid OfferId, string Code, decimal Sale, decimal List, decimal? Quantity);

    internal async Task<bool> RecordCreatedAsync(AppDbContext db, Guid tenantId, Guid jobId, IReadOnlyList<CreatedSend> sends, DateTimeOffset sentAt, CancellationToken cancellationToken)
    {
        if (!MirrorEnabled || sends.Count == 0) return true;
        if (db.Database.CurrentTransaction?.GetDbTransaction() is not NpgsqlTransaction transaction || db.Database.GetDbConnection() is not NpgsqlConnection connection)
        {
            Interlocked.Increment(ref mirrorSkipped);
            return false;
        }
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(MirrorBudget);
        try
        {
            var before = await SetLocalTimeoutsAsync(connection, transaction, budget.Token);
            if (MirrorStep is { } step) await step(connection, transaction, budget.Token);
            var left = sends;
            // A row another writer moved meanwhile is folded once more on what it holds now.
            for (var attempt = 0; attempt < 2 && left.Count > 0; attempt++)
            {
                var rows = await ReadStatesAsync(connection, transaction, tenantId, [.. left.Select(send => send.OfferId)], budget.Token);
                var writes = left.Where(send => rows.ContainsKey(send.OfferId))
                    .Select(send => (Original: rows[send.OfferId], Row: Created(rows[send.OfferId], send, jobId, sentAt)))
                    .Where(pair => !SameState(pair.Original, pair.Row)).Select(pair => (pair.Row, pair.Original.Version)).ToList();
                var moved = await UpsertAsync(connection, transaction, writes, DateTimeOffset.UtcNow, budget.Token);
                left = [.. left.Where(send => moved.Contains(send.OfferId))];
            }
            await RestoreTimeoutsAsync(connection, transaction, before, budget.Token);
            return left.Count == 0;
        }
        catch (DbException exception) { return GiveUp(exception); }
        catch (InvalidOperationException exception) { return GiveUp(exception); }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested) { return GiveUp(exception); }

        bool GiveUp(Exception exception)
        {
            Interlocked.Increment(ref mirrorFailures);
            logger?.LogWarning(exception, "Offer write model: the prices of an accepted product create could not be confirmed on the model rows; nothing of them is recorded and they stay held as first prices");
            return false;
        }
    }

    // Only a lane nothing was ever confirmed, sent or held back on: any other state is newer than the create.
    internal static OfferWriteState Created(OfferWriteState original, CreatedSend send, Guid jobId, DateTimeOffset sentAt)
    {
        var row = Copy(original);
        if (row.Code is not null && !string.Equals(row.Code, send.Code, StringComparison.Ordinal)) return row;
        var stock = StockLane(row);
        var price = PriceLane(row);
        if (!Untouched(price)) return row;
        price = Applied(price, OfferLaneValue.Price(send.Sale, send.List));
        if (price.HoldReason == OfferHoldReasons.FirstPrice) price = price with { HoldReason = null };
        if (send.Quantity is { } quantity && Untouched(stock)) stock = Applied(stock, OfferLaneValue.Stock(quantity));
        row.Code ??= send.Code;
        Apply(row, stock, price, OfferWriteStateMachine.NeedsSend(stock, row.Code) || OfferWriteStateMachine.NeedsSend(price, row.Code));
        return row;

        static bool Untouched(OfferLane lane) => lane.InFlight is null && !lane.OverlapPending && lane.SuppressedThrough is null && lane.Confirmed.State == OfferConfirmedStates.None && lane.Confirmed.Value is null;
        OfferLane Applied(OfferLane lane, OfferLaneValue value) => OfferWriteStateMachine.Applied(lane, jobId, value == lane.Desired ? lane.DesiredVersion : 0, value, send.Code, sentAt);
    }
}
