using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

internal sealed record TrendyolMediaRow(Guid? VariantId, int SortOrder, Guid Id, string Classification, string RelativePath);

// What the Trendyol stages of ProductPublicationComposer share. Each stage reads what the stages before it set; Variants, SalesDataIssue, Skipped,
// Items and DraftVariants change as the stages run.
internal sealed class TrendyolDraftState(Guid tenantId, Guid productId, Guid connectionId, CatalogCard product, ChannelListingProfile profile, bool onlyUnsentVariants, bool contentSplitAllowed, bool desiRequired, bool salesDataOptional)
{
    public Guid TenantId { get; } = tenantId;
    public Guid ProductId { get; } = productId;
    public Guid ConnectionId { get; } = connectionId;
    public CatalogCard Product { get; } = product;
    public ChannelListingProfile Profile { get; } = profile;
    public bool OnlyUnsentVariants { get; } = onlyUnsentVariants;
    public bool ContentSplitAllowed { get; } = contentSplitAllowed;
    public bool DesiRequired { get; } = desiRequired;
    public bool SalesDataOptional { get; } = salesDataOptional;
    public PublicationDryRun? Run { get; init; }
    public RequiredAttributeGaps? Gaps { get; init; }
    public CategoryMapping CategoryMapping { get; set; } = null!;
    public BrandMapping BrandMapping { get; set; } = null!;
    public long ExternalCategoryId { get; set; }
    public long ExternalBrandId { get; set; }
    public List<ReferenceItem> RemoteAttributes { get; set; } = [];
    public Dictionary<Guid, IReadOnlyList<AttributeMapping>> MappingByLocalId { get; set; } = [];
    public HashSet<string> RequiredExternalIds { get; set; } = [];
    public Dictionary<string, Dictionary<string, object?>> AttributeDefaults { get; set; } = [];
    public IReadOnlyList<ProductFieldSources.FieldDefault> FieldDefaults { get; set; } = [];
    public List<ProductAttributeAssignment> Assignments { get; set; } = [];
    // The assignments of an optional field whose value has no current Trendyol value, with the refusal that names it: left out of every item.
    public Dictionary<Guid, PublicationLeftOutValue> LeftOutAssignments { get; } = [];
    // A colour Trendyol's own Web Color goes for (TrendyolOwnWebColors), read once a variant asks; and the colours the list goes without one for.
    public IReadOnlyList<TrendyolOwnWebColor>? OwnWebColors { get; set; }
    public List<PublicationLeftOutValue> LeftOutWebColors { get; } = [];
    public List<AttributeDefinition> MappedLocalAttributes { get; set; } = [];
    public List<AttributeValue> MappedLocalValues { get; set; } = [];
    public List<CatalogVariant> CardVariants { get; set; } = [];
    public string ProductMainId { get; set; } = "";
    public List<CatalogVariant> Variants { get; set; } = [];
    public IReadOnlySet<Guid> Present { get; set; } = new HashSet<Guid>();
    public bool AddsToListing { get; set; }
    public List<PublicationSkippedVariant> Skipped { get; } = [];
    public List<VariantOptionRow> OptionRows { get; set; } = [];
    public Dictionary<Guid, ChannelOffer> Offers { get; set; } = [];
    public Dictionary<Guid, InventoryItem> Inventories { get; set; } = [];
    public ServiceError? SalesDataIssue { get; set; }
    public Guid? SizeChartAssetId { get; set; }
    public PublicationColours Colours { get; set; } = null!;
    public List<TrendyolMediaRow> Media { get; set; } = [];
    public TrendyolMediaRow? ChartRow { get; set; }
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public int? DeliveryDays { get; set; }
    public List<Dictionary<string, object?>> Items { get; set; } = [];
    public List<PublicationVariantDraft> DraftVariants { get; set; } = [];

    // Yayınla adding to a card already there sorts the variants (owner, 11.11.2026: "ayrımları yapabilsin"): one that
    // cannot go (its barcode, stock code, price, stock, desi, pictures or attributes) is left out with its reason and
    // the others go; only when none can go does the send stop, with the first reason. A first send stays whole.
    public bool Keep(CatalogVariant variant, string? code, string? message)
    {
        if (code is null) return true;
        LeaveOut(variant, [new(code, message!, 422)]);
        return false;
    }

    // The one way a variant is left out: the send names the first reason, a check lists them all (PublicationDryRun.LeftOut).
    public void LeaveOut(CatalogVariant variant, IReadOnlyList<ServiceError> reasons)
    {
        Skipped.Add(new(variant.Sku.Trim(), reasons[0].Code, reasons[0].Message));
        Run?.LeaveOut(variant.Id, variant.Sku.Trim(), reasons);
    }
}
