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
// Isolated as the mirror is (a savepoint, the short lock and statement timeouts, the time budget): a failure leaves the rows as
// they were, so the price stays held, and the approval's own save stands.
internal sealed partial class OfferWriteModel
{
    // Quantity: null when a later stock send already recorded its own.
    internal sealed record CreatedSend(Guid OfferId, string Code, decimal Sale, decimal List, decimal? Quantity);

    internal async Task<int> RecordCreatedAsync(AppDbContext db, Guid tenantId, Guid jobId, IReadOnlyList<CreatedSend> sends, DateTimeOffset sentAt, CancellationToken cancellationToken)
    {
        if (!MirrorEnabled || sends.Count == 0) return 0;
        if (db.Database.CurrentTransaction?.GetDbTransaction() is not NpgsqlTransaction transaction || db.Database.GetDbConnection() is not NpgsqlConnection connection)
        {
            Interlocked.Increment(ref mirrorSkipped);
            return 0;
        }
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(MirrorBudget);
        var written = 0;
        (string Lock, string Statement) before;
        await transaction.SaveAsync(Savepoint, cancellationToken);
        try
        {
            before = await SetLocalTimeoutsAsync(connection, transaction, budget.Token);
            var left = sends;
            // A row another writer moved meanwhile is folded once more on what it holds now.
            for (var attempt = 0; attempt < 2 && left.Count > 0; attempt++)
            {
                var rows = await ReadStatesAsync(connection, transaction, tenantId, [.. left.Select(send => send.OfferId)], budget.Token);
                var writes = left.Where(send => rows.ContainsKey(send.OfferId))
                    .Select(send => (Original: rows[send.OfferId], Row: Created(rows[send.OfferId], send, jobId, sentAt)))
                    .Where(pair => !SameState(pair.Original, pair.Row)).Select(pair => (pair.Row, pair.Original.Version)).ToList();
                var moved = await UpsertAsync(connection, transaction, writes, DateTimeOffset.UtcNow, budget.Token);
                written += writes.Count - moved.Count;
                left = [.. left.Where(send => moved.Contains(send.OfferId))];
            }
            await transaction.ReleaseAsync(Savepoint, cancellationToken);
        }
        catch (DbException exception) { return await GiveUpAsync(exception); }
        catch (InvalidOperationException exception) { return await GiveUpAsync(exception); }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested) { return await GiveUpAsync(exception); }
        await RestoreTimeoutsAsync(connection, transaction, before, cancellationToken);
        return written;

        // Rolling back the savepoint also puts the timeouts back; a rollback that fails is the caller's failure (its transaction is gone).
        async Task<int> GiveUpAsync(Exception exception)
        {
            Interlocked.Increment(ref mirrorFailures);
            logger?.LogWarning(exception, "Offer write model: the prices of an accepted product create could not be confirmed on the model rows; they stay held as first prices");
            await transaction.RollbackAsync(Savepoint, CancellationToken.None);
            return 0;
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
