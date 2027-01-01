using System.Globalization;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// The panel's own price of one variant (the editor's Liste/Satış Fiyatı), as one rule for its two writers: the single
// request (PATCH /variants/{id}/default-prices, ProductEditorSaveService) and the bulk write (POST /variants/bulk-writes,
// VariantBulkWriteService). The caller loads the variant at the version it was sent, its card and whether the card has
// other variants, and saves; this checks the values, changes the rows and adds the change-log and audit rows.
// No channel offer changes and nothing is queued for a marketplace (a follower's offer is its own write).
internal static class VariantDefaultPriceWrite
{
    internal const decimal MaxDefaultPrice = 100_000_000m;

    // The values' own checks, before anything is read.
    internal static ServiceResult<VariantDefaultPricesView>? Refusal(UpdateVariantDefaultPricesCommand command)
    {
        if (command.SalePrice <= 0) return CatalogResults.Invalid<VariantDefaultPricesView>("salePrice", "Satış fiyatı sıfırdan büyük olmalıdır.");
        if (command.ListPrice < command.SalePrice) return CatalogResults.Invalid<VariantDefaultPricesView>("listPrice", "Liste fiyatı satış fiyatından küçük olamaz.");
        if (command.ListPrice > MaxDefaultPrice) return CatalogResults.Invalid<VariantDefaultPricesView>("listPrice", "Fiyat çok büyük.");
        return null;
    }

    // A price the person changed has at most two decimals; the one left as it was may have four (the net of a price a marketplace gave, kept
    // for a model without VAT).
    internal static ServiceResult<VariantDefaultPricesView>? TooFine(ProductVariant variant, UpdateVariantDefaultPricesCommand command) =>
        Fine(command.ListPrice, variant.DefaultListPrice) || Fine(command.SalePrice, variant.DefaultSalePrice)
            ? CatalogResults.Invalid<VariantDefaultPricesView>("prices", "Fiyat en fazla iki ondalık basamak içerebilir.") : null;

    private static bool Fine(decimal value, decimal? stored) => value != stored && decimal.Round(value, 2) != value;

    // The same two prices again change nothing: no version moves and nothing is recorded.
    internal static bool Unchanged(ProductVariant variant, UpdateVariantDefaultPricesCommand command) =>
        (variant.DefaultListPrice, variant.DefaultSalePrice) == (command.ListPrice, command.SalePrice);

    internal static VariantDefaultPricesView View(ProductVariant variant, Product product) =>
        new(variant.Id, variant.ProductId, variant.DefaultListPrice, variant.DefaultSalePrice, variant.Version, product.Version);

    // A card with a single variant keeps its card price equal, as the editor shows that one. The card's version moves too,
    // so an editor opened before this change cannot save the old price over it.
    internal static void Apply(AppDbContext db, Guid tenantId, Guid userId, ProductVariant variant, Product product, bool singleVariant,
        UpdateVariantDefaultPricesCommand command, string correlationId, DateTimeOffset now)
    {
        var previous = (variant.DefaultListPrice, variant.DefaultSalePrice);
        variant.DefaultListPrice = command.ListPrice; variant.DefaultSalePrice = command.SalePrice; variant.UpdatedAt = now; variant.BumpVersion();
        if (singleVariant) { product.DefaultListPrice = command.ListPrice; product.DefaultSalePrice = command.SalePrice; }
        product.UpdatedAt = now; product.BumpVersion();
        var reason = string.IsNullOrWhiteSpace(command.Reason) ? "Panel ana fiyatı" : command.Reason.Trim();
        if (reason.Length > 160) reason = reason[..160];
        var source = reason == ProductActivityPolicy.BulkPriceReason ? ProductChangeSources.BulkEdit : ProductChangeSources.PriceEdit;
        if (ProductChangeLog.DefaultPrice(tenantId, variant.ProductId, variant.Id, previous, (command.ListPrice, command.SalePrice), source, userId, correlationId, now, reason) is { } priceChange)
            db.ProductChangeEntries.Add(priceChange);
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = tenantId,
            ActorUserId = userId,
            Action = "VARIANT_DEFAULT_PRICE_CHANGED",
            TargetType = "ProductVariant",
            TargetId = variant.Id.ToString("D"),
            Reason = CatalogText.Truncate($"{reason}: {variant.Sku} liste {Money(previous.DefaultListPrice)} → {Money(command.ListPrice)}, satış {Money(previous.DefaultSalePrice)} → {Money(command.SalePrice)}", 512),
            CorrelationId = correlationId,
            CreatedAt = now
        });
    }

    private static string Money(decimal? value) => value is decimal amount ? amount.ToString("0.00", CultureInfo.InvariantCulture) : "-";
}
