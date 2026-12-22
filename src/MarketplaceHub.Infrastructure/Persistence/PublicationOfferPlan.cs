using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// The marketplace price rows a card's first publication on a store starts from. The bulk publication writes them just before
// the send and the publish window's check reads them (PublicationDryRun), so both work with the same prices.
internal static class PublicationOfferPlan
{
    // The rows missing on the store, or why they cannot be made. The marketplace price follows the general price, as in the
    // editor. The VAT comes from the product card (KDV Oranı and KDV Dahil mi, saved in the editor), else from the variant's
    // offer on another marketplace, else from an offer of another variant of the card or of its model family (same brand and
    // model code), else from the connection's DefaultVatRate. Unknown stays unknown: the card is refused, never guessed.
    public static (List<ChannelOffer> Offers, ServiceError? Refusal) Missing(Guid tenantId, Guid connectionId, decimal? connectionDefaultVat, CatalogCard product,
        IReadOnlyList<ProductVariant> cardVariants, IReadOnlyList<ChannelOffer> known, Func<ProductVariant, ChannelOffer?> familyOffer)
    {
        var planned = new List<ChannelOffer>();
        foreach (var variant in cardVariants.Where(variant => !known.Any(offer => offer.VariantId == variant.Id && offer.ConnectionId == connectionId)))
        {
            var cardOffer = known.FirstOrDefault(offer => offer.VariantId == variant.Id) ?? known.FirstOrDefault(offer => cardVariants.Any(item => item.Id == offer.VariantId));
            var salePrice = variant.DefaultSalePrice ?? product.DefaultSalePrice ?? cardOffer?.SalePrice;
            var listPrice = variant.DefaultListPrice ?? product.DefaultListPrice ?? cardOffer?.ListPrice ?? salePrice;
            if (salePrice is not > 0 || listPrice is null || listPrice < salePrice)
                return (planned, new("CHANNEL_OFFER_REQUIRED", salePrice is not > 0
                    ? $"'{variant.Sku}' için genel satış fiyatı yok; ürünü editörde açıp fiyatını kaydedin."
                    : $"'{variant.Sku}' için liste fiyatı satış fiyatından düşük; ürünü editörde açıp fiyatını düzeltin.", 422));
            var vatSource = cardOffer ?? familyOffer(variant);
            if ((product.VatRate ?? vatSource?.VatRate ?? connectionDefaultVat) is not { } vatRate)
                return (planned, new("VAT_RATE_REQUIRED", "Ürün kartında KDV oranı yok; ürünü açıp KDV Oranı seçip kaydedin.", 422));
            planned.Add(new ChannelOffer
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                ConnectionId = connectionId,
                VariantId = variant.Id,
                ListPrice = listPrice.Value,
                SalePrice = salePrice.Value,
                Currency = vatSource?.Currency ?? "TRY",
                VatRate = vatRate,
                VatInclusion = (product.VatRate is not null ? product.VatInclusion : vatSource?.VatInclusion) ?? "INCLUDED",
                RoundingMode = vatSource?.RoundingMode ?? "HALF_EVEN",
                SafetyStock = vatSource?.SafetyStock ?? 0,
                Status = "ACTIVE",
                PriceVersion = 1,
                Version = 1
            });
        }
        return (planned, null);
    }

    // The KDV rate a product send carries, create and update alike: the model's (CLAUDE.md, one of its eight fields). An offer row
    // keeps the rate it was opened or imported with and a KDV change on the model never reaches it, so that rate is read only for
    // a model that holds none. Prices keep the row's own rate: it says how the stored price was entered.
    public static decimal SentVatRate(decimal? modelVatRate, ChannelOffer offer) => modelVatRate ?? offer.VatRate;

    // The editor and its publish popup write the store's rows from the form before they send: the card's KDV, and the panel's
    // price on a row that follows it (submit-offer-writes.ts). The check reads the row they leave, not the one they replace.
    public static ChannelOffer FromCard(ChannelOffer stored, CatalogCard product, ProductVariant variant)
    {
        var salePrice = stored.FollowsPanelPrice == true ? variant.DefaultSalePrice ?? product.DefaultSalePrice ?? stored.SalePrice : stored.SalePrice;
        var listPrice = stored.FollowsPanelPrice == true ? variant.DefaultListPrice ?? product.DefaultListPrice ?? stored.ListPrice : stored.ListPrice;
        return new ChannelOffer
        {
            Id = stored.Id,
            TenantId = stored.TenantId,
            ConnectionId = stored.ConnectionId,
            VariantId = stored.VariantId,
            ListPrice = listPrice,
            SalePrice = salePrice,
            Currency = stored.Currency,
            VatRate = SentVatRate(product.VatRate, stored),
            VatInclusion = product.VatRate is not null ? product.VatInclusion ?? stored.VatInclusion : stored.VatInclusion,
            RoundingMode = stored.RoundingMode,
            SafetyStock = stored.SafetyStock,
            Status = stored.Status,
            PriceVersion = stored.PriceVersion,
            FollowsPanelPrice = stored.FollowsPanelPrice,
            Version = stored.Version
        };
    }
}
