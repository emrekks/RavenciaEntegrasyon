using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Persistence;

internal sealed record PublicationVariantDraft(Guid VariantId, string Sku, string Barcode);
internal sealed record ProductPublicationDraft(Guid ProfileId, string ExternalCategoryId, string ExternalBrandId, string PayloadHash, string PayloadJson, IReadOnlyList<PublicationVariantDraft> Variants)
{
    // salesDataOptional builds only: the first variant whose price offer or stock row cannot be sent (none, inactive, a zero
    // price, a VAT rate Trendyol does not take). Its item carries no price, VAT or quantity; the update composer refuses
    // with this error only when the update sends one of them.
    public ServiceError? SalesDataIssue { get; init; }
    // An adding send (onlyUnsentVariants on a card already there): the variants left out, each with its reason.
    public IReadOnlyList<PublicationSkippedVariant> SkippedVariants { get; init; } = [];
    // The send adds barcodes to a card already on the marketplace (some of its variants are there).
    public bool AddsToListing { get; init; }
    // Optional fields' values left out (no current Trendyol value), as refusals: an update sending the attribute list stops. Not stored.
    [System.Text.Json.Serialization.JsonIgnore] public IReadOnlyList<PublicationLeftOutValue> LeftOutValues { get; init; } = [];
}
