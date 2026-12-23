using MarketplaceHub.Application;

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
        if (string.IsNullOrWhiteSpace(command.Reason) || string.IsNullOrWhiteSpace(command.SourceEventId)) return CatalogResults.Invalid<InventoryItemView>("reason", "Reason ve sourceEventId zorunludur.");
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

    // The answer to a manual stock key another movement holds (ReplayAsync).
    internal static ServiceResult<InventoryItemView> KeyReused() =>
        ServiceResult<InventoryItemView>.Fail("IDEMPOTENCY_KEY_REUSED", "Bu istek anahtarı başka bir stok hareketinde kullanılmış; stok değiştirilmedi. Sayfayı yenileyip tekrar deneyin.", 409);
}
