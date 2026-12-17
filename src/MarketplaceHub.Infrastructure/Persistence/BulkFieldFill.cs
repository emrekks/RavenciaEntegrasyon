using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// What "the field already holds a value" means for Toplu Değer Ata's fill-empty rule (BulkProductFields.HasEmptyState), judged
// on the cards as every reader sees them (EffectiveCatalog): a missing value is null (KDV Oranı, garanti and teslimat süresi
// are 0-able, so 0 is a value), a blank brand or category, a description without text, a desi that is not above 0 (the
// required-field rule's own, ProductRequiredFields). Shared by the write (CatalogBulkEditService) and the overwrite preview
// (ProductBulkFieldPreviewService) so the number shown before a save is the one the save acts on. Desi is read per variant,
// which the callers do themselves (HoldsDesi); every other field is the model's and the same on each colour card.
internal static class BulkFieldFill
{
    public static bool Holds(CatalogCard card, string field) => field switch
    {
        BulkProductFields.VatRate => card.VatRate is not null,
        BulkProductFields.VatInclusion => !string.IsNullOrWhiteSpace(card.VatInclusion),
        BulkProductFields.WarrantyMonths => card.WarrantyMonths is not null,
        BulkProductFields.DeliveryDays => card.DeliveryDays is not null,
        BulkProductFields.Brand => card.BrandId is { } brand && brand != Guid.Empty,
        BulkProductFields.Category => card.CategoryId is { } category && category != Guid.Empty,
        BulkProductFields.Description => BulkProductFields.HasText(card.Description),
        _ => false
    };

    // The card already holds exactly this value.
    public static bool Same(CatalogCard card, BulkProductFields.Value value) => value.Field switch
    {
        BulkProductFields.VatRate => card.VatRate == value.Number,
        BulkProductFields.VatInclusion => card.VatInclusion == value.Text,
        BulkProductFields.WarrantyMonths => card.WarrantyMonths == value.Integer,
        BulkProductFields.DeliveryDays => card.DeliveryDays == value.Integer,
        BulkProductFields.Brand => card.BrandId == value.Id,
        BulkProductFields.Category => card.CategoryId == value.Id,
        BulkProductFields.Description => card.Description == value.Text,
        _ => false
    };

    public static bool HoldsDesi(decimal? desi) => desi is > 0;

    // A model (any of its colour cards) holds a value other than the given one: a run that does not overwrite leaves it, one
    // that does writes over it. Without a given value (the preview before one is typed) every held value counts.
    public static bool HoldsOther(IEnumerable<CatalogCard> cards, string field, BulkProductFields.Value? value) =>
        cards.Any(card => Holds(card, field) && (value is null || !Same(card, value)));

    // The same for a desi: any variant of the model holds a desi other than the given one.
    public static bool HoldsOtherDesi(IEnumerable<decimal?> desis, BulkProductFields.Value? value) =>
        desis.Any(desi => HoldsDesi(desi) && (value is null || desi != value.Number));
}
