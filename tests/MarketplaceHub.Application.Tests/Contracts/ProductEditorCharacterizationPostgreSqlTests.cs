using MarketplaceHub.Application;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// Class split plan, slice K8 (13 Dec 2026): what the product editor does besides the save UpdateProductCharacterization
// pins, before it moves out of CatalogService. The editor load (GetProductAsync) is pinned whole, every field of the view,
// for each colour card of an invented model: the model's eight fields from the cards' majority and then from the model
// record an editor save wrote, the model's attributes with each card's own colour, the family's picture strip, ordered
// strip, galleries and size chart, the options of every colour; a card that is not there and another tenant's card. Then
// a new card's refusals of every kind and a draft, the quick price edit (UpdateVariantDefaultPricesAsync) and the listing
// profile (GetListingProfileAsync, UpsertListingProfileAsync); the end pins every row of the tenant.
[Collection("postgres-integration")]
public sealed partial class ProductEditorCharacterizationPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Now = JobGolden.Start;
    private const string Cdn = "https://cdn.example.test/editor/";

    [PostgreSqlFact]
    public async Task TheEditorLoadsCreatesAndEditsTheSameAsBefore()
    {
        using var culture = JobGolden.InvariantCulture();
        Assert.NotNull(fixture); // the fixture migrates the shared test database
        var w = await EditorWorld.CreateAsync();
        await Load(w);
        var loads = w.Runs.Count;
        await Create(w);
        await Prices(w);
        await Profiles(w);
        await w.NameAllAsync();
        await using var check = w.Context();
        // One story in three goldens, so none crosses the size ceiling: the editor loads, the writes, and the rows they left.
        JobGolden.Matches("ProductEditor/editor-load.golden.json", new { Runs = w.Runs.Take(loads) }, w.Known);
        JobGolden.Matches("ProductEditor/editor-create-prices-profiles.golden.json", new { Runs = w.Runs.Skip(loads) }, w.Known);
        JobGolden.Matches("ProductEditor/editor-rows.golden.json", new { Tables = await JobGolden.TablesAsync(check, w.TenantId, w.Known) }, w.Known);
    }

    private static async Task Load(EditorWorld w)
    {
        await w.Seed();
        foreach (var alias in new[] { "A", "B", "C" }) await w.Open($"majority:{alias}", alias);
        await w.Open("single", "S");
        await w.Open("not-found", "A", Guid.CreateVersion7());
        await w.Open("another-tenant", "A", w.OtherTenantCard);
        // An editor save from B with every model field: the model record now holds the cards' one value.
        await w.Save("save-from-B", "B", view => new UpdateProductCommand(view.Title, "Model açıklaması", view.BrandId, view.CategoryId, Attributes: [.. view.Attributes!.Select(x => new ProductAttributeCommand(x.AttributeId, x.ValueId, x.TextValue, x.NumberValue, x.BooleanValue, x.SortOrder))],
            Status: "ACTIVE", WarrantyMonths: 24, VatRate: 20m, VatInclusion: "INCLUDED", DeliveryDays: 3, FamilySharedFields: ProductFamilySharedFields.All,
            LoadedFamilyVersions: view.FamilyVersions));
        foreach (var alias in new[] { "A", "B", "C" }) await w.Open($"model-record:{alias}", alias);
        // A colour card changed past the model record (an import): the record is no longer the cards' one value.
        await w.Raw($"UPDATE catalog.product_attribute_assignments SET \"ValueId\" = {w.Cotton} WHERE \"ProductId\" = {w.IdOf("C")} AND \"AttributeId\" = {w.Fabric}");
        foreach (var alias in new[] { "A", "C" }) await w.Open($"record-stale:{alias}", alias);
    }

    private static async Task Create(EditorWorld w)
    {
        CreateVariantCommand Row(string sku, string size, string modelCode = "NEW", string? barcode = null) =>
            new(sku, barcode ?? $"BC-{sku}", modelCode, new Dictionary<string, string> { ["Renk"] = "Mavi", ["Beden"] = size }, Desi: 1m, CostPrice: 10m, DefaultListPrice: 120m, DefaultSalePrice: 100m, OnHand: 3m);
        CreateProductCommand Card(params CreateVariantCommand[] rows) => new("Yeni Gömlek Mavi", "Açıklama", w.Brand, w.Category, rows.Length == 0 ? [Row("NEW-M", "M"), Row("NEW-L", "L")] : rows,
            Status: "ACTIVE", DefaultListPrice: 120m, DefaultSalePrice: 100m, WarrantyMonths: 12, VatRate: 10m, VatInclusion: "INCLUDED", DeliveryDays: 2);
        var card = Card();
        await w.CreateStep("negative-price", card with { DefaultListPrice = -1m });
        await w.CreateStep("warranty-range", card with { WarrantyMonths = 241 });
        await w.CreateStep("delivery-days", card with { DeliveryDays = 31 });
        await w.CreateStep("status-unknown", card with { Status = "PASSIVE" });
        await w.CreateStep("vat-required", card with { VatRate = null, VatInclusion = null });
        await w.CreateStep("vat-inclusion-required", card with { VatInclusion = null });
        await w.CreateStep("vat-range", card with { VatRate = 101m });
        await w.CreateStep("web-color-missing", card with { TrendyolWebColorValueId = Guid.CreateVersion7() });
        await w.CreateStep("list-below-sale", card with { DefaultListPrice = 90m });
        await w.CreateStep("variant-negative", Card(Row("NEW-M", "M") with { DefaultSalePrice = -1m }));
        await w.CreateStep("variant-list-below-sale", Card(Row("NEW-M", "M") with { DefaultListPrice = 50m }));
        await w.CreateStep("title-empty", card with { Title = " " });
        await w.CreateStep("category-not-leaf", card with { CategoryId = w.GroupCategory });
        await w.CreateStep("no-variants", card with { Variants = [] });
        await w.CreateStep("opening-stock", Card(Row("NEW-M", "M") with { OnHand = -1m }));
        await w.CreateStep("desi-too-large", Card(Row("NEW-M", "M") with { Desi = 100_000m }));
        await w.CreateStep("required-fields", card with { WarrantyMonths = null, DeliveryDays = null, BrandId = null });
        await w.CreateStep("attribute-unknown", card with { Attributes = [new(Guid.CreateVersion7(), null, "x", null, null, 0)] });
        await w.CreateStep("variant-attribute-unknown", Card(Row("NEW-M", "M") with { Attributes = [new(Guid.CreateVersion7(), null, "x", null, null, 0)] }));
        await w.CreateStep("option-limit", Card(Row("NEW-M", "M") with { Options = new Dictionary<string, string> { ["Renk"] = "Mavi", ["Beden"] = "M", ["Boy"] = "Uzun" } }));
        await w.CreateStep("required-attribute", card with { CategoryId = w.StrictCategory });
        await w.CreateStep("mixed-model-codes", Card(Row("NEW-M", "M"), Row("NEW-L", "L", modelCode: "OTHER")));
        await w.CreateStep("model-code-held", Card(Row("NEW-M", "M", modelCode: "BLZ"), Row("NEW-L", "L", modelCode: "BLZ")));
        await w.CreateStep("sku-twice", Card(Row("NEW-M", "M"), Row("NEW-M", "L", barcode: "BC-OTHER")));
        await w.CreateStep("sku-taken", Card(Row("BLZ-SY-M", "M"), Row("NEW-L", "L")));
        await w.CreateStep("barcode-twice", Card(Row("NEW-M", "M", barcode: "BC-SAME"), Row("NEW-L", "L", barcode: "BC-SAME")));
        await w.CreateStep("barcode-taken", Card(Row("NEW-M", "M", barcode: "BC-BLZ-SY-M"), Row("NEW-L", "L")));
        await w.CreateStep("cost-negative", Card(Row("NEW-M", "M") with { CostPrice = -1m }));
        await w.CreateStep("draft-incomplete", card with { Status = "DRAFT", VatRate = null, VatInclusion = null, WarrantyMonths = null, BrandId = null, Variants = [Row("DRF-M", "M", modelCode: "DRF") with { DefaultListPrice = null, DefaultSalePrice = null, Desi = null }] });
        await w.CreateStep("created", card with { TrendyolWebColorValueId = w.WebColorValue, Attributes = [new(w.Fabric, w.Linen, null, null, null, 0)] });
    }

    private static async Task Prices(EditorWorld w)
    {
        await w.PriceStep("sale-zero", "S", 0, new(120m, 0m));
        await w.PriceStep("list-below-sale", "S", 0, new(90m, 100m));
        await w.PriceStep("too-large", "S", 0, new(100_000_001m, 100m));
        await w.PriceStep("three-decimals", "S", 0, new(120.123m, 100m));
        await w.PriceStep("not-found", "S", 0, new(120m, 100m), variantOverride: Guid.CreateVersion7());
        await w.PriceStep("stale-version", "S", 0, new(130m, 110m), staleVersion: true);
        await w.PriceStep("unchanged", "S", 0, new(120m, 100m));
        await w.PriceStep("changed", "S", 0, new(150m, 125m, "  Kampanya  "));
        await w.PriceStep("bulk-reason", "A", 1, new(140m, 115m, ProductActivityPolicy.BulkPriceReason));
    }

    private static async Task Profiles(EditorWorld w)
    {
        await w.ProfileStep("get-missing", "S", null, null);
        await w.ProfileStep("upsert-unknown-product", "S", null, new("Başlık", null, null, null, 2, true), productOverride: Guid.CreateVersion7());
        await w.ProfileStep("upsert-new-with-version", "S", 1, new("Başlık", null, null, null, 2, true));
        await w.ProfileStep("upsert-new", "S", null, new("  Başlık  ", " Açıklama ", " 123 ", "  ", 2, true));
        await w.ProfileStep("upsert-without-version", "S", null, new("Başlık 2", null, null, null, 3, false));
        await w.ProfileStep("upsert-stale-version", "S", 99, new("Başlık 2", null, null, null, 3, false));
        await w.ProfileStep("upsert-update", "S", -1, new("Başlık 2", null, "456", null, 3, false));
        await w.ProfileStep("get-saved", "S", null, null);
    }
}
