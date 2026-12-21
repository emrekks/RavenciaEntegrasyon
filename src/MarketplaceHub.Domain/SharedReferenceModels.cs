namespace MarketplaceHub.Domain;

// ARC-010 / PRF-005, phase 1 (14 Dec 2026): a marketplace's own reference lists (brands, the category tree, a category's
// fields and a field's values) kept once per marketplace instead of once per connection. A list is the marketplace's
// public catalogue, the same for every seller, so these rows carry no tenant and no connection: they are global data
// (TenantEntityInventory "global"). What belongs to a connection stays in its own tables (the user's mappings, which
// snapshot a mapping was verified on, the connection's sync state). Since D6 (20 Dec 2026) a read writes the list here only
// (SharedReferenceWriter) and the readers take it from here (ReferenceEntries.cs); D7 removed the connections' old copies.
// Key: PlatformCode + Environment (STAGE and PRODUCTION lists differ) + Region ("" = the list read without a storefront,
// which is every list today) + ResourceType + ScopeExternalId (the category of a field list, "category/field" of a value list).
public sealed class SharedReferenceList
{
    public Guid Id { get; set; }
    public required string PlatformCode { get; set; }
    public required string Environment { get; set; }
    public string Region { get; set; } = "";
    public required string ResourceType { get; set; }
    public string ScopeExternalId { get; set; } = "";
    // The per-connection snapshot's ContentHash of the list last copied here.
    public required string ContentHash { get; set; }
    public int ItemCount { get; set; }
    public required string SourceVersion { get; set; }
    // When the copied snapshot was fetched from the marketplace, and when this list last changed.
    public DateTimeOffset FetchedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

// One entry of a shared list, keyed by the list and the marketplace's own id; the columns are ReferenceItem's content.
public sealed class SharedReferenceItem
{
    public Guid ListId { get; set; }
    public required string ExternalId { get; set; }
    public string? ParentExternalId { get; set; }
    public required string Name { get; set; }
    public required string NormalizedName { get; set; }
    public required string Path { get; set; }
    public int Depth { get; set; }
    public bool IsLeaf { get; set; }
    public bool IsActive { get; set; }
    public bool? IsRequired { get; set; }
    public bool? AllowsCustomValue { get; set; }
    public bool? AllowsMultipleValues { get; set; }
    public required string PayloadHash { get; set; }
    public int? SortOrder { get; set; }
}
