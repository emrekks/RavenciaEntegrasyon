namespace MarketplaceHub.Domain;

// Ürün etiketleri (owner, 15 Dec 2026: "Ürünlere listeden etiket atayalım"): the owner's own names for groups of products
// ("Penye Bluz"), used to pick the products of a bulk action. A tag belongs to its tenant; its name is unique there by its
// key (CatalogKeyNormalizer.Key: case, Turkish İ/ı/I/i and accents folded), shown as first typed. A tag is never sent to a
// marketplace, never written by an import and is not one of a model's fields.
public sealed class ProductTag
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public required string Name { get; set; }
    public required string NameKey { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

// A tag on a model (catalog.product_models): a row of the products list is one model, so a tag given on a row holds for every
// colour card of it, one added later too. It goes with its model (a model without cards is deleted) and with its tag.
public sealed class ProductModelTag
{
    public Guid TenantId { get; set; }
    public Guid ModelId { get; set; }
    public Guid TagId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
