using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using static MarketplaceHub.Infrastructure.Persistence.ProductEditorRules;

namespace MarketplaceHub.Infrastructure.Persistence;

// One product save as it moves through UpdateProductAsync's steps (split from one method on 9 Dec 2026, behaviour unchanged):
// what the save is, the stored card it applies to, and what each step leaves for the next.
internal sealed class ProductSave
{
    public required Guid TenantId { get; init; }
    public required Guid Id { get; init; }
    public required long ExpectedVersion { get; init; }
    public required UpdateProductCommand Command { get; init; }
    public required Guid? ActorUserId { get; init; }
    public required bool MayDeleteLive { get; init; }
    public required string Correlation { get; init; }
    public HashSet<Guid> PriceChangedProductIds { get; } = [];
    public Product Product { get; set; } = null!;
    public decimal? EffectiveListPrice { get; set; }
    public decimal? EffectiveSalePrice { get; set; }
    public ProductStatus? RequestedStatus { get; set; }
    public bool KeepsDraft { get; set; }
    // A draft this save puts on sale (or closes): checked in full, as a new card is.
    public bool LeavesDraft { get; set; }
    public EditorModelValues ModelShared { get; set; } = null!;
    public IReadOnlyList<CreateVariantCommand> VariantsToCreate { get; set; } = null!;
    public IReadOnlyList<UpdateVariantCommand> VariantUpdates { get; set; } = null!;
    public List<Guid> FamilyVariantProductIds { get; set; } = null!;
    public List<Guid> VariantIdsToDelete { get; set; } = null!;
    public Guid[] ExplicitDeletes { get; set; } = null!;
    public Guid[] ExplicitDeleteCards { get; set; } = null!;
    public List<Guid> PlaceholderIdsToDelete { get; set; } = null!;
    public List<ProductVariant> ExistingVariants { get; set; } = null!;
    public Dictionary<Guid, decimal?> StoredDesi { get; set; } = null!;
    public HashSet<Guid> ChangedVariantIds { get; set; } = null!;
    public DateTimeOffset UpdatedAt { get; set; }
    public List<ProductAttributeAssignment> StoredVariantAttributes { get; set; } = null!;
    public List<Guid> NewVariantProductIds { get; set; } = [];
    public List<(Guid Id, string Color)> NewColorCards { get; set; } = [];
    public IReadOnlyList<ProductAttributeCommand> GlobalAssignments { get; set; } = null!;
    public ProductStatus PreviousStatus { get; set; }
    public ProductStatus ProductStatus { get; set; }
    public bool StatusChanged { get; set; }
    public HashSet<Guid> FamilyStatusProductIds { get; set; } = null!;
    public HashSet<Guid> FamilyProductIdsToProtect { get; set; } = null!;
    public HashSet<Guid> EmptiedFamilyProductIds { get; set; } = null!;
    public EditorModelValues OpenedValues { get; set; } = null!;
    public DateTimeOffset ChangedAt { get; set; }
}
