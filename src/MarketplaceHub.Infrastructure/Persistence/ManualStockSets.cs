using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MarketplaceHub.Infrastructure.Persistence;

// The answers of a stock count set by hand (PUT /inventory/{variantId}/on-hand, InventoryService.SetOnHandAsync) that the
// bulk write (POST /variants/bulk-writes, VariantBulkWriteService) gives too, word for word.
internal static class ManualStockSets
{
    // The values' own checks of a stock count set by hand, before anything is read: the single request and the bulk write
    // (POST /variants/bulk-writes) answer with these.
    internal static ServiceResult<InventoryItemView>? Refusal(StockSetCommand command)
    {
        if (command.OnHand < 0) return CatalogResults.Invalid<InventoryItemView>("onHand", "Stok negatif olamaz.");
        if (command.OnHand > 1_000_000_000m) return CatalogResults.Invalid<InventoryItemView>("onHand", "Stok miktarı çok büyük.");
        // Stock is a count of pieces: a fraction (a "1.250" read as 1.25, a typo) is refused, never rounded or stored.
        if (command.OnHand != decimal.Truncate(command.OnHand)) return CatalogResults.Invalid<InventoryItemView>("onHand", "Stok tam sayı olmalıdır; kesirli bir stok girilemez.");
        if (string.IsNullOrWhiteSpace(command.Reason) || string.IsNullOrWhiteSpace(command.SourceEventId)) return CatalogResults.Invalid<InventoryItemView>("reason", "Neden ve işlem kimliği zorunludur.");
        return null;
    }

    // A count typed that the stock already holds needs no write, whatever was read before. An amount (Relative) is answered so
    // only while the stock is the one it was counted from: the same number reached by an order is not the amount applied.
    internal static bool AlreadyThere(StockSetCommand command, decimal onHand) =>
        onHand == decimal.Round(command.OnHand, 4, MidpointRounding.ToEven)
            && (!command.Relative || onHand == decimal.Round(command.ExpectedOnHand, 4, MidpointRounding.ToEven));

    // The refusal of a stock count whose on-hand moved since the screen read it (W2/W3/W18), as SetOnHandOnceAsync answers it.
    internal static ServiceResult<InventoryItemView> Changed(decimal onHand) =>
        ServiceResult<InventoryItemView>.Fail("STOCK_CHANGED", $"Stok başka bir işlemle değişti; güncel stok {onHand.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture)}. Sayfayı yenileyip tekrar deneyin.", 409);

    // A manual stock write under its key: the key's own movement answers a repeat, and of two requests that send one key at the
    // same moment the ledger lets one in; the other wrote nothing and is answered from the movement that won.
    internal static async Task<ServiceResult<InventoryItemView>> WriteUnderKeyAsync(AppDbContext db, Func<Task<ServiceResult<InventoryItemView>?>> replay,
        Func<CancellationToken, Task<ServiceResult<InventoryItemView>>> attempt, CancellationToken cancellationToken)
    {
        if (await replay() is { } earlier) return earlier;
        // The database may tell the loser of the key as a collision too, each time it tries: the movement that won answers that one as well.
        var collided = false;
        try
        {
            var written = await SerializableWriteRetry.RunAsync(db, attempt, () => { collided = true; return Collided(); }, cancellationToken);
            if (!collided) return written;
        }
        catch (DbUpdateException exception) when (IsKeyTaken(exception))
        {
            db.ChangeTracker.Clear();
        }
        return await replay() ?? Collided();
    }

    // K6: a stock write that kept colliding with the worker's order and reservation writes wrote nothing.
    private static ServiceResult<InventoryItemView> Collided() =>
        ServiceResult<InventoryItemView>.Fail("STOCK_CHANGED", "Stok aynı anda başka bir işlemle (ör. yeni sipariş) değiştiği için kaydedilemedi. Sayfayı yenileyip tekrar deneyin.", 409);

    // Whether the movement a key holds is this very request: the same stock item and user, the same change with the same reason and
    // source event (the ledger keeps no target count; the change is the target less the count the screen saw, which the write checks).
    // Anything else under the key is another request: it is refused, never answered as done (B23).
    internal static bool SameRequest(StockLedgerEntry held, Guid? inventoryItemId, Guid userId, decimal change, string reason, string sourceEventId) =>
        held.MovementType == InventoryService.ManualMovementType && held.InventoryItemId == inventoryItemId && held.ActorUserId == userId
        && held.QuantityDelta == decimal.Round(change, 4, MidpointRounding.ToEven) && held.SourceId == reason.Trim() && held.SourceEventId == sourceEventId.Trim();

    // The movement a set writes: both counts are rounded first, as the write and its check do.
    internal static decimal ChangeOf(StockSetCommand command) => decimal.Round(command.OnHand, 4, MidpointRounding.ToEven) - decimal.Round(command.ExpectedOnHand, 4, MidpointRounding.ToEven);

    // The ledger's one-key-one-movement index refused the save: a request at the same moment took the key first.
    internal static bool IsKeyTaken(DbUpdateException exception) =>
        exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "IX_stock_ledger_entries_TenantId_IdempotencyKey" };

    // The answer to a manual stock key another movement or another request holds (ReplayAsync).
    internal static ServiceResult<InventoryItemView> KeyReused() =>
        ServiceResult<InventoryItemView>.Fail("IDEMPOTENCY_KEY_REUSED", "Bu istek anahtarı başka bir stok hareketinde kullanılmış; stok değiştirilmedi. Sayfayı yenileyip tekrar deneyin.", 409);
}
