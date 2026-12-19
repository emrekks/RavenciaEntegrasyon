namespace MarketplaceHub.Domain;

// Ürün etiketleri (owner, 15 Dec 2026: "Ürünlere listeden etiket atayalım"): the owner's own names for groups of products
// ("Penye Bluz"), used to pick the products of a bulk action. A tag belongs to its tenant; its name is unique there by its
// own key (ProductTagNamePolicy.Key, owner 16 Dec 2026): two names are one tag only when they differ by letter case (the
// Turkish pairs İ/i and I/ı), by white space or by Unicode normalisation form; an accent or a punctuation mark makes another
// tag ("Şal" / "Sal", "40+" / "40"). Shown as first typed. A tag is never sent to a marketplace and is not one of a model's
// fields. Only the owner creates, renames, merges, deletes, gives or removes a tag. A card that moves to another model carries no tag
// (owner, 16 Dec 2026): it shows the tags of the model it joined, the model it left keeps its own. An import, a product save
// and the nightly and startup model link runs write nothing to the two tag tables. The one writer besides the owner's own tag
// actions is the Marka Listesi reset, which merges the branded models of a code into one and gives that model the tags of all
// of them (PanelFactoryResetInventory), because the reset itself deletes the models that held them.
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
// colour card of it, one added later or moved onto it too. It goes with its model (a model without cards is deleted) and with
// its tag.
public sealed class ProductModelTag
{
    public Guid TenantId { get; set; }
    public Guid ModelId { get; set; }
    public Guid TagId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
