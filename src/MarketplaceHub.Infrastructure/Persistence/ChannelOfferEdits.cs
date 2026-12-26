using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// The rules of a channel offer edit at the version the screen loaded, for its two writers: the single request
// (PATCH /channel-offers/{id}, InventoryService.UpdateOfferAsync) and the bulk write (POST /variants/bulk-writes,
// VariantBulkWriteService). The caller loads the offer, saves, and queues the send Apply hands back
// (StockProjectionOutbox.EnqueueOfferChangesAsync) in the same unit of work.
internal static class ChannelOfferEdits
{
    internal const string SalePriceRequired = "Satış fiyatı sıfırdan büyük olmalıdır.";

    // What one offer edit at a loaded version changes: Save, whether anything is to be saved; Queued, the
    // offer's send as the outbox takes it (StockProjectionOutbox.EnqueueOfferChangesAsync), taken at the versions this edit gave.
    internal readonly record struct Applied(bool Save, OfferQueuedChange? Queued);

    // The refusals of an offer edit, in their order: the version first, then the values. The single request
    // (PATCH /channel-offers/{id}) and the bulk write (POST /variants/bulk-writes) answer with these.
    internal static ServiceResult<ChannelOfferView>? Refusal(ChannelOffer offer, long expectedVersion, UpdateChannelOfferCommand command)
    {
        if (offer.Version != expectedVersion) return ServiceResult<ChannelOfferView>.Fail("CONCURRENCY_CONFLICT", "Kayıt siz düzenlerken başka bir işlemle güncellendi. Sayfayı yenileyip tekrar deneyin.", 412);
        if (command.SalePrice <= 0) return CatalogResults.Invalid<ChannelOfferView>("salePrice", SalePriceRequired);
        if (command.ListPrice < 0 || command.SalePrice < 0 || command.ListPrice < command.SalePrice) return CatalogResults.Invalid<ChannelOfferView>("salePrice", "Fiyatlar negatif olamaz ve listPrice salePrice değerinden küçük olamaz.");
        var currency = command.Currency.Trim().ToUpperInvariant();
        try { _ = Money.Create(command.SalePrice, currency); } catch (ArgumentException) { return CatalogResults.Invalid<ChannelOfferView>("currency", "Currency üç büyük harften oluşmalıdır."); }
        if (command.SafetyStock < 0 || command.VatRate < 0) return CatalogResults.Invalid<ChannelOfferView>("safetyStock", "Safety stock ve VAT negatif olamaz.");
        if (string.IsNullOrWhiteSpace(command.Reason) || string.IsNullOrWhiteSpace(command.VatInclusion)
            || string.IsNullOrWhiteSpace(command.RoundingMode)
            || string.IsNullOrWhiteSpace(command.Status)) return CatalogResults.Invalid<ChannelOfferView>("reason",
            "Fiyat değişikliği nedeni ve teklif politikası alanları zorunludur.");
        return ValidatePricing(command.VatInclusion, command.RoundingMode, command.VatRate);
    }

    // The edit itself, after Refusal let it through. Nothing is saved or queued here: the caller does both.
    internal static Applied Apply(AppDbContext db, Guid tenantId, Guid userId, ChannelOffer offer, UpdateChannelOfferCommand command, DateTimeOffset now)
    {
        var listPrice = decimal.Round(command.ListPrice, 4, MidpointRounding.ToEven);
        var salePrice = decimal.Round(command.SalePrice, 4, MidpointRounding.ToEven);
        var currency = command.Currency.Trim().ToUpperInvariant();
        var vatRate = Rate(command.VatRate) ?? offer.VatRate;
        var vatInclusion = command.VatInclusion.Trim().ToUpperInvariant();
        var roundingMode = command.RoundingMode.Trim().ToUpperInvariant();
        var safetyStock = decimal.Round(command.SafetyStock, 4, MidpointRounding.ToEven);
        var status = command.Status.Trim();
        var change = ChannelOfferChangePolicy.Classify(offer, listPrice, salePrice, currency, vatRate, vatInclusion, roundingMode, safetyStock, status);
        // The "Özel Fiyat" choice is no part of what is sent: storing it alone (the same prices with a new choice) keeps
        // the offer's version, so a price edit loaded before it is not refused, and queues nothing.
        if (!change.Any)
        {
            if (command.FollowsPanelPrice is not { } choice || offer.FollowsPanelPrice == choice) return new(false, null);
            Choose(offer, choice);
            return new(true, null);
        }
        if (command.FollowsPanelPrice is { } followsPanelPrice) Choose(offer, followsPanelPrice);
        offer.ListPrice = listPrice;
        offer.SalePrice = salePrice;
        offer.Currency = currency;
        offer.VatRate = vatRate;
        offer.VatInclusion = vatInclusion;
        offer.RoundingMode = roundingMode;
        offer.SafetyStock = safetyStock;
        offer.Status = status;
        offer.BumpVersion();
        // Only a change of the values the outbound price is made of is a new price version: a save that leaves them as they
        // were (a safety stock or status edit, a save without changes) sends no price to any marketplace.
        if (change.Price)
        {
            offer.PriceVersion++;
            db.ChannelPriceHistory.Add(new ChannelPriceHistory
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                OfferId = offer.Id,
                PriceVersion = offer.PriceVersion,
                ListPrice = offer.ListPrice,
                SalePrice = offer.SalePrice,
                Currency = offer.Currency,
                Reason = command.Reason.Trim(),
                ActorSource = $"USER:{userId:D}",
                EffectiveAt = now
            });
        }
        // The quantity sent is the available stock less the safety stock (1 kept of 3 sends 2), so a new safety stock is a
        // stock change of this offer: its stock mark is cleared and the next send carries the new quantity on every platform.
        if (change.SafetyStock) offer.LastStockProjectionVersion = null;
        return new(true, change.Price || change.SafetyStock || change.Status ? OfferQueuedChange.Of(offer, change.Price) : null);
    }

    // Whether the product file names the price the offer already holds: the own price left waiting (waits) where there is one.
    internal static bool HoldsPrice(ChannelOffer offer, ProductTransferPriceChange price, bool waits) =>
        ((waits ? offer.OwnSalePrice : null) ?? offer.SalePrice) == price.SalePrice && ((waits ? offer.OwnListPrice : null) ?? offer.ListPrice) == price.ListPrice;

    // Özel Fiyat turned on takes the price written with it, so the own price the product file left waiting is used up.
    private static void Choose(ChannelOffer offer, bool followsPanelPrice)
    {
        offer.FollowsPanelPrice = followsPanelPrice;
        if (!followsPanelPrice) (offer.OwnSalePrice, offer.OwnListPrice) = (null, null);
    }

    internal static decimal? Rate(decimal? given) => given is { } rate ? decimal.Round(rate, 4, MidpointRounding.ToEven) : null;

    // An offer kept without VAT is grossed up with the model's rate when it is sent, so the VAT mode and
    // the rounding mode must be ones the outbound price rule knows.
    internal static ServiceResult<ChannelOfferView>? ValidatePricing(string vatInclusion, string roundingMode, decimal? vatRate)
    {
        if (!ChannelOfferPricePolicy.IsKnownVatInclusion(vatInclusion)) return CatalogResults.Invalid<ChannelOfferView>("vatInclusion", "KDV durumu INCLUDED veya EXCLUDED olmalıdır.");
        if (!ChannelOfferPricePolicy.IsKnownRoundingMode(roundingMode)) return CatalogResults.Invalid<ChannelOfferView>("roundingMode", "Yuvarlama modu HALF_EVEN, HALF_UP, UP, DOWN, CEILING veya FLOOR olmalıdır.");
        if (ChannelOfferPricePolicy.IsVatExcluded(vatInclusion) && vatRate > 100) return CatalogResults.Invalid<ChannelOfferView>("vatRate", "KDV hariç fiyat için KDV oranı 0-100 arasında olmalıdır.");
        return null;
    }
}
