using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The import's "mapping only" mode (CatalogImportService.MapExistingCatalogProduct) on a store the import never filled,
// recorded before the method is broken into stages (method split plan, 14 Dec 2026). Mapping only links: it never makes a
// card, never changes a card or its model, and opens a channel offer only where the variant has none (n11 and Pazarama).
// Each story maps listings onto the seeded panel cards (X with two sizes, Y, Z of model code MDZ, OWN, and two colour cards
// C1 and C2 of one model MDC) and records, as the other stories do, every row and statement after each run:
//   - n11 (stock code first, a seller code may be the other side's barcode, unmatched variants reported, offers seeded):
//     a listing on one card, one on two cards, unmatched codes, a model-code match narrowed by size and one it cannot
//     narrow, a listing without variant ids, the same run again, a linked listing whose code moved, a second listing
//     naming a linked variant;
//   - Shopify (barcode first, the model code as a stock code, nothing reported): a listing on one card, one on two
//     cards of different models (conflict), one on two colour cards of one model (linked without a product link), a
//     model code as stock code, an unmatched one, again;
//   - Pazarama (flat catalog, barcode): one card, two cards, unmatched, again.
public sealed partial class ProductImportCharacterizationPostgreSqlTests
{
    private const string MappingOnly = "{\"mappingOnly\":true}";

    [PostgreSqlFact]
    public async Task N11_mapping_story()
    {
        var story = new Story(fixture, "n11-mapping");
        var seed = await SeedAsync("N11", story);
        await OneModelCardsAsync(seed);
        List<RemoteCatalogProduct> listings =
        [
            Flat("NM-1", "Tek Kart", [V("NM1-1", "PX-M", null, "M"), V("NM1-2", "PX-L", null, "L")]),
            Flat("NM-2", "İki Kart", [V("NM2-1", "PY-M", null, "M"), V("NM2-2", "PZ-M", null, "M")]),
            Flat("NM-3", "Eşleşmeyen", [V("NM3-1", "NOPE-M", "NOPEB", "M")]),
            // The seller code is the panel barcode of OWN's only size.
            Flat("NM-4", "Çapraz Kod", [V("NM4-1", "OWNB1", null, "S")]),
            Flat("NM-5", "Model Koduyla", [V("NM5-1", "MZ-M", null, "M", modelCode: "MDZ")]),
            Flat("NM-6", "Model Kodu Bedensiz", [V("NM6-1", "MZ-XL", null, "XL", modelCode: "MDZ")]),
            Flat("NM-7", "Varyantsız", [V("", "EMPTY-M", null, "M")]),
        ];
        await story.RunAsync("01 mapping only", seed, MappingOnly, listings);
        await story.RunAsync("02 mapping only again", seed, MappingOnly, listings);
        // The listing's first variant now brings Y's stock code while its link leads to X.
        await story.RunAsync("03 a linked variant whose code moved", seed, MappingOnly, [Flat("NM-1", "Tek Kart", [V("NM1-1", "PY-M", null, "M"), V("NM1-2", "PX-L", null, "L")])]);
        // Another listing names X's medium size, which NM-1 holds.
        await story.RunAsync("04 a second listing naming a linked variant", seed, MappingOnly, [Flat("NM-8", "İkinci İlan", [V("NM8-1", "PX-M", null, "M")])]);
        await story.AssertGoldenAsync();
    }

    [PostgreSqlFact]
    public async Task Shopify_mapping_story()
    {
        var story = new Story(fixture, "shopify-mapping");
        var seed = await SeedAsync("SHOPIFY", story);
        await OneModelCardsAsync(seed);
        List<RemoteCatalogProduct> listings =
        [
            Flat("SM-1", "Tek Kart", [V("SM1-1", "SX-M", "BX1", "M"), V("SM1-2", "SX-L", "BX2", "L")]),
            Flat("SM-2", "İki Model", [V("SM2-1", "SY-M", "BY1", "M"), V("SM2-2", "SZ-M", "BZ1", "M")]),
            Flat("SM-3", "Bir Modelin Renkleri", [V("SM3-1", "SC1-M", "BC1", "M"), V("SM3-2", "SC2-M", "BC2", "M")]),
            // No barcode: the stock code is the panel model code.
            Flat("SM-4", "Model Kodu Stok Kodu", [V("SM4-1", "MDZ", null, "M")]),
            Flat("SM-5", "Eşleşmeyen", [V("SM5-1", "SU-M", "UNKNOWN1", "M")]),
        ];
        await story.RunAsync("01 mapping only", seed, MappingOnly, listings);
        await story.RunAsync("02 mapping only again", seed, MappingOnly, listings);
        await story.AssertGoldenAsync();
    }

    [PostgreSqlFact]
    public async Task Pazarama_mapping_story()
    {
        var story = new Story(fixture, "pazarama-mapping");
        var seed = await SeedAsync("PAZARAMA", story);
        List<RemoteCatalogProduct> listings =
        [
            Flat("PM-1", "Tek Kart", [V("PM1-1", "FX-M", "BX1", "M"), V("PM1-2", "FX-L", "BX2", "L")]),
            Flat("PM-2", "İki Kart", [V("PM2-1", "FY-M", "BY1", "M"), V("PM2-2", "FZ-M", "BZ1", "M")]),
            Flat("PM-3", "Eşleşmeyen", [V("PM3-1", "FU-M", "UNKNOWN1", "M")]),
        ];
        await story.RunAsync("01 mapping only", seed, MappingOnly, listings);
        await story.RunAsync("02 mapping only again", seed, MappingOnly, listings);
        await story.AssertGoldenAsync();
    }

    // Two colour cards of one model (brand Ravencia, model code MDC), as the panel keeps a model with two colours.
    private async Task OneModelCardsAsync(Seed seed)
    {
        await using var db = fixture.CreateContext(Clock);
        var brandId = await db.Brands.Where(row => row.TenantId == seed.TenantId).Select(row => row.Id).SingleAsync();
        var categoryId = await db.Categories.Where(row => row.TenantId == seed.TenantId).Select(row => row.Id).SingleAsync();
        foreach (var (code, sku, barcode) in new[] { ("C1", "PC1-M", "BC1"), ("C2", "PC2-M", "BC2") })
        {
            var card = new Product { Id = OrderedId(), TenantId = seed.TenantId, Title = $"Kart {code}", Description = "Panel açıklaması", CategoryId = categoryId, BrandId = brandId, VatRate = 10m, VatInclusion = "INCLUDED", DeliveryDays = 1, Status = ProductStatus.Active, CreatedAt = Now, UpdatedAt = Now, Version = 1 };
            db.Products.Add(card);
            db.ProductVariants.Add(new ProductVariant { Id = OrderedId(), TenantId = seed.TenantId, ProductId = card.Id, Sku = sku, SkuNormalized = sku, Barcode = barcode, BarcodeNormalized = barcode, ModelCode = "MDC", OptionSignature = "Beden: M", DefaultListPrice = 900m, DefaultSalePrice = 600m, Status = ProductStatus.Active, SortOrder = 0, CreatedAt = Now, UpdatedAt = Now, Version = 1 });
        }
        await db.SaveChangesAsync();
    }
}
