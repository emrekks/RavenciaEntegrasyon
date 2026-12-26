using System.Data.Common;
using System.Text.RegularExpressions;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// The safety net for splitting CatalogService.UpdateProductAsync (9 Dec 2026), the product editor's save. Invented model
// families (colour cards with sizes) are saved step by step through the service as the editor sends them: field edits,
// refused saves of every kind, variant edits, new rows and new colour cards, deletes, the OPERATIONS role's limits, status
// moves over the family, shared model fields and the races a save can lose. Every step pins the result (or the refusal's
// status, code, message and field errors), what each SaveChanges held and whether it ran in a transaction; the end pins
// every row of the tenant (JobGolden.TablesAsync). The goldens were written by the code before the split and must not
// change.
[Collection("postgres-integration")]
public sealed class UpdateProductCharacterizationPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Now = JobGolden.Start;

    public static TheoryData<string> Scenarios => new(ScenarioNames);

    private static readonly string[] ScenarioNames =
    [
        "card-fields", "card-refusals", "attributes", "variant-refusals", "variant-edits", "variant-create", "variant-delete",
        "operations-role", "family-status", "family-model-fields", "save-races"
    ];

    [PostgreSqlTheory]
    [MemberData(nameof(Scenarios))]
    public async Task AScenarioSavesTheSameRows(string scenario)
    {
        using var culture = JobGolden.InvariantCulture();
        var world = await World.CreateAsync(fixture);
        await Run(scenario, world);
        await world.NameAllAsync();
        await using var check = world.Context();
        JobGolden.Matches($"ProductUpdates/{scenario}.golden.json", new { Runs = world.Runs, Tables = await JobGolden.TablesAsync(check, world.TenantId, world.Known) }, world.Known);
    }

    // Owner, 24 Dec 2026: a card already out of draft whose model has no KDV saves what does not need it, and gets no rate for it.
    [PostgreSqlFact]
    public async Task ACardOutOfDraftSavesWithoutAVat()
    {
        using var culture = JobGolden.InvariantCulture();
        var world = await World.CreateAsync(fixture);
        await world.CreateCard("A", "Bluz Siyah", "Siyah", "BLZ-SY");
        await world.Raw($"""UPDATE catalog.product_models SET "VatRate" = NULL, "VatInclusion" = NULL WHERE "TenantId" = {world.TenantId}""");
        await world.Update("rename", "A", v => Card(v, title: "Bluz Siyah Yeni", status: "ACTIVE"));
        await using var check = world.Context();
        var card = await EffectiveCatalog.Products(check).SingleAsync(x => x.Id == world.IdOf("A"));
        Assert.Equal(("Bluz Siyah Yeni", ProductStatus.Active, (decimal?)null, (string?)null), (card.Title, card.Status, card.VatRate, card.VatInclusion));
    }

    private static Task Run(string scenario, World w) => scenario switch
    {
        "card-fields" => CardFields(w),
        "card-refusals" => CardRefusals(w),
        "attributes" => Attributes(w),
        "variant-refusals" => VariantRefusals(w),
        "variant-edits" => VariantEdits(w),
        "variant-create" => VariantCreate(w),
        "variant-delete" => VariantDelete(w),
        "operations-role" => OperationsRole(w),
        "family-status" => FamilyStatus(w),
        "family-model-fields" => FamilyModelFields(w),
        "save-races" => SaveRaces(w),
        _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null)
    };

    // One colour card, saved with what the editor shows of it, the way the editor sends it: the card's own fields and no rows.
    private static UpdateProductCommand Card(ProductView view, string? title = null, string? description = null, Guid? brand = null, Guid? category = null, string? status = null) =>
        new(title ?? view.Title, description ?? view.Description, brand ?? view.BrandId, category ?? view.CategoryId, Status: status);

    // The same card with every row of it as the editor sends them (one UpdateVariantCommand per variant).
    private static UpdateVariantCommand Row(ProductVariantView variant, string? sku = null, string? barcode = null, string? modelCode = null, int? sort = null, IReadOnlyDictionary<string, string>? options = null,
        decimal? cost = null, decimal? loadedCost = null, decimal? desi = null, decimal? loadedDesi = null, decimal? list = null, decimal? sale = null, long? loadedVersion = null, IReadOnlyList<ProductAttributeCommand>? attributes = null) =>
        new(variant.Id, sku ?? variant.Sku, barcode ?? variant.Barcode, modelCode ?? variant.ModelCode, sort ?? 0, options, attributes, cost, list, sale, loadedCost, desi, loadedDesi, loadedVersion);

    private static List<UpdateVariantCommand> Rows(ProductView view) => [.. view.Variants.OrderBy(variant => variant.Sku, StringComparer.Ordinal).Select((variant, index) => Row(variant, sort: index))];

    private static CreateVariantCommand NewRow(string sku, string colour, string size, string modelCode = "BLZ", decimal? onHand = null, decimal? list = 120m, decimal? sale = 100m, decimal? desi = 1m, decimal? cost = 50m) =>
        new(sku, $"BC-{sku}", modelCode, new Dictionary<string, string> { ["Renk"] = colour, ["Beden"] = size }, Desi: desi, CostPrice: cost, DefaultListPrice: list, DefaultSalePrice: sale, OnHand: onHand);

    private static Dictionary<string, string> Opt(string colour, string size) => new() { ["Renk"] = colour, ["Beden"] = size };

    // ---- scenarios ----

    private static async Task CardFields(World w)
    {
        await w.CreateCard("A", "Bluz Siyah", "Siyah", "BLZ-SY");
        await w.Update("rename-and-describe", "A", v => new(v.Title + " Yeni", "Yeni açıklama", v.BrandId, v.CategoryId, Status: "ACTIVE", DefaultListPrice: 150m, DefaultSalePrice: 130m, WarrantyMonths: 24, VatRate: 20m, VatInclusion: "EXCLUDED", DeliveryDays: 3));
        await w.Update("left-out-keeps", "A", v => Card(v));
        await w.Update("clear-warranty-refused-on-sale", "A", v => Card(v) with { ClearWarrantyMonths = true });
        await w.Update("brand-moves", "A", v => Card(v, brand: w.OtherBrand));
        await w.Update("web-color-set", "A", v => Card(v) with { TrendyolWebColorValueId = w.WebColorValue });
        await w.Update("web-color-auto", "A", v => Card(v) with { TrendyolWebColorValueId = Guid.Empty });
        await w.Update("archive", "A", v => Card(v, status: "ARCHIVED"));
        await w.Update("reopen-lowercase", "A", v => Card(v, status: "active"));
        await w.Update("active-to-draft", "A", v => Card(v, status: "DRAFT"));
        await w.Update("same-again", "A", v => Card(v));
        await w.CreateCard("D", "Taslak Bluz", "Siyah", "TSL-SY", status: "DRAFT", modelCode: "TSL", vat: false, warranty: null, deliveryDays: null);
        await w.Update("draft-stays-draft", "D", v => Card(v, title: "Taslak Bluz 2", status: "DRAFT") with { ClearWarrantyMonths = true });
        await w.Update("draft-to-active", "D", v => Card(v, status: "ACTIVE") with { VatRate = 10m, VatInclusion = "INCLUDED", WarrantyMonths = 6, DeliveryDays = 2, DefaultListPrice = 120m, DefaultSalePrice = 100m });
    }

    private static async Task CardRefusals(World w)
    {
        await w.CreateCard("A", "Bluz Siyah", "Siyah", "BLZ-SY");
        await w.CreateCard("D", "Taslak Bluz", "Siyah", "TSL-SY", status: "DRAFT", modelCode: "TSL", vat: false, warranty: null, deliveryDays: null);
        await w.Update("not-found", "A", v => Card(v), idOverride: Guid.CreateVersion7());
        await w.Update("stale-version", "A", v => Card(v), version: v => v.Version - 1);
        await w.Update("negative-list", "A", v => Card(v) with { DefaultListPrice = -1m });
        await w.Update("negative-sale", "A", v => Card(v) with { DefaultSalePrice = -1m });
        await w.Update("warranty-range", "A", v => Card(v) with { WarrantyMonths = 241 });
        await w.Update("warranty-clear-conflict", "A", v => Card(v) with { WarrantyMonths = 3, ClearWarrantyMonths = true });
        await w.Update("delivery-days", "A", v => Card(v) with { DeliveryDays = 31 });
        await w.Update("status-unknown", "A", v => Card(v, status: "PASSIVE"));
        await w.Update("active-to-draft", "A", v => Card(v, status: "DRAFT"));
        await w.Update("vat-required", "D", v => Card(v, status: "ACTIVE"));
        await w.Update("vat-inclusion-required", "D", v => Card(v, status: "ACTIVE") with { VatRate = 10m });
        await w.Update("vat-range", "A", v => Card(v) with { VatRate = 101m, VatInclusion = "INCLUDED" });
        await w.Update("vat-inclusion-word", "A", v => Card(v) with { VatRate = 10m, VatInclusion = "MAYBE" });
        await w.Update("web-color-missing", "A", v => Card(v) with { TrendyolWebColorValueId = Guid.CreateVersion7() });
        await w.Update("list-below-sale", "A", v => Card(v) with { DefaultListPrice = 90m, DefaultSalePrice = 100m });
        await w.Update("title-empty", "A", v => Card(v, title: " "));
        await w.Update("title-too-long", "A", v => Card(v, title: new string('x', 321)));
        await w.Update("category-not-leaf", "A", v => Card(v, category: w.GroupCategory));
        await w.Update("brand-inactive", "A", v => Card(v, brand: w.InactiveBrand));
        await w.Update("required-brand-missing", "A", v => new(v.Title, v.Description, null, v.CategoryId));
        await w.Update("draft-prices-list-below-sale", "D", v => Card(v, status: "DRAFT") with { DefaultListPrice = 10m, DefaultSalePrice = 20m });
        await w.Update("draft-needs-no-vat", "D", v => Card(v, status: "DRAFT") with { DefaultListPrice = 20m, DefaultSalePrice = 10m });
    }

    private static async Task Attributes(World w)
    {
        await w.CreateCard("A", "Elbise Siyah", "Siyah", "ELB-SY", category: w.StrictCategory, attributes: true);
        ProductAttributeCommand Fabric(Guid value) => new(w.Fabric, value, null, null, null, 0);
        await w.Update("replace-attributes", "A", v => Card(v) with { Attributes = [Fabric(w.Linen)] });
        // Owner, 23 Dec 2026: a card already out of draft saves without a required attribute (below: a new size of it too); a draft going on sale does not.
        await w.Update("required-missing", "A", v => Card(v) with { Attributes = [] });
        await w.Update("unknown-attribute", "A", v => Card(v) with { Attributes = [new(Guid.CreateVersion7(), null, "x", null, null, 0)] });
        await w.Update("value-of-another-attribute", "A", v => Card(v) with { Attributes = [Fabric(w.WebColorValue)] });
        await w.Update("typed-value-twice", "A", v => Card(v) with { Attributes = [new(w.Fabric, w.Linen, "x", null, null, 0)] });
        await w.Update("single-select-twice", "A", v => Card(v) with { Attributes = [Fabric(w.Linen), Fabric(w.Cotton)] });
        await w.Update("variant-attributes", "A", v => Card(v) with { VariantUpdates = [.. Rows(v).Select((row, index) => row with { Attributes = index == 0 ? [Fabric(w.Cotton)] : [], Options = Opt("Siyah", index == 0 ? "M" : "L") })] });
        await w.Update("variant-attribute-same", "A", v => Card(v) with { VariantUpdates = [.. Rows(v).Select((row, index) => row with { Attributes = index == 0 ? [Fabric(w.Cotton)] : [] })] });
        await w.Update("variant-attribute-invalid", "A", v => Card(v) with { VariantUpdates = [.. Rows(v).Select(row => row with { Attributes = [new(Guid.CreateVersion7(), null, "x", null, null, 0)], Options = Opt("Siyah", "M") })] });
        await w.Update("option-group-limit", "A", v => Card(v) with { VariantUpdates = [.. Rows(v).Select(row => row with { Options = new Dictionary<string, string> { ["Renk"] = "Siyah", ["Beden"] = "M", ["Kumaş"] = "Pamuk" } })] });
        await w.Update("option-outside-mapping", "A", v => Card(v) with { VariantUpdates = [.. Rows(v).Select(row => row with { Options = new Dictionary<string, string> { ["Boy"] = "Uzun" } })] });
        await w.CreateCard("D", "Elbise Taslak", "Gri", "ELB-GR", category: w.StrictCategory, attributes: false, status: "DRAFT", modelCode: "ELB2");
        await w.Update("draft-keeps-missing-attributes", "D", v => Card(v, status: "DRAFT") with { Attributes = [] });
        await w.Update("draft-sent-values-checked", "D", v => Card(v, status: "DRAFT") with { Attributes = [new(w.Fabric, Guid.CreateVersion7(), null, null, null, 0)] });
        await w.Update("draft-to-active-attributes-missing", "D", v => Card(v, status: "ACTIVE") with { Attributes = [] });
        await w.Update("new-size-of-a-card-without-it", "A", v => Card(v) with
        {
            Attributes = [],
            VariantsToCreate = [NewRow("ELB-SY-XL", "Siyah", "XL", modelCode: v.Variants[0].ModelCode!) with { Attributes = [new(w.Renk, null, "Siyah", null, null, 0), new(w.Beden, null, "XL", null, null, 1)] }]
        });
    }

    private static ProductVariantView By(ProductView view, string sku) => view.Variants.Single(x => x.Sku == sku);

    private static async Task VariantRefusals(World w)
    {
        await w.CreateCard("A", "Bluz Siyah", "Siyah", "BLZ-SY");
        await w.AddColour("B", "A", "Bluz Bordo", "Bordo", "BLZ-BR");
        await w.CreateCard("O", "Başka Ürün", "Mavi", "OTH-MV", modelCode: "OTH");
        await w.Update("update-negative-cost", "A", v => Card(v) with { VariantUpdates = [.. Rows(v).Select(row => row with { CostPrice = -1m })] });
        await w.Update("create-negative-cost", "A", v => Card(v) with { VariantsToCreate = [NewRow("BLZ-SY-XL", "Siyah", "XL", cost: -1m)] });
        await w.Update("opening-stock-invalid", "A", v => Card(v) with { VariantsToCreate = [NewRow("BLZ-SY-XL", "Siyah", "XL", onHand: -2m)] });
        await w.Update("desi-zero", "A", v => Card(v) with { VariantUpdates = [.. Rows(v).Select(row => row with { Desi = 0m })] });
        await w.Update("desi-too-large-update", "A", v => Card(v) with { VariantUpdates = [.. Rows(v).Select(row => row with { Desi = 10000m })] });
        await w.Update("desi-too-large-create", "A", v => Card(v) with { VariantsToCreate = [NewRow("BLZ-SY-XL", "Siyah", "XL", desi: 10000m)] });
        await w.Update("variant-price-negative-update", "A", v => Card(v) with { VariantUpdates = [.. Rows(v).Select(row => row with { DefaultSalePrice = -5m })] });
        await w.Update("variant-price-negative-create", "A", v => Card(v) with { VariantsToCreate = [NewRow("BLZ-SY-XL", "Siyah", "XL", sale: -5m)] });
        await w.Update("variant-list-below-sale-create", "A", v => Card(v) with { VariantsToCreate = [NewRow("BLZ-SY-XL", "Siyah", "XL", list: 90m, sale: 100m)] });
        await w.Update("variant-list-below-sale-update", "A", v => Card(v) with { VariantUpdates = [.. Rows(v).Select(row => row with { DefaultListPrice = 80m, DefaultSalePrice = 100m })] });
        await w.Update("variant-list-below-sale-from-stored", "A", v => Card(v) with { VariantUpdates = [.. Rows(v).Select(row => row with { DefaultSalePrice = 500m })] });
        await w.Update("variant-id-foreign", "A", v => Card(v) with { VariantUpdates = [.. Rows(v), Row(w.VariantBySku("O", "OTH-MV-M"), desi: 1m, list: 120m, sale: 100m)] });
        await w.Update("variant-id-twice", "A", v => Card(v) with { VariantUpdates = [.. Rows(v), Row(v.Variants[0])] });
        await w.Update("mixed-model-codes", "A", v => Card(v) with { VariantUpdates = [Row(By(v, "BLZ-SY-M"), modelCode: "BLZX"), Row(By(v, "BLZ-SY-L"))] });
        await w.Update("duplicate-sku-in-save", "A", v => Card(v) with { VariantUpdates = [Row(By(v, "BLZ-SY-M"), sku: "BLZ-SY-L"), Row(By(v, "BLZ-SY-L"))] });
        await w.Update("duplicate-barcode-in-save", "A", v => Card(v) with { VariantUpdates = [Row(By(v, "BLZ-SY-M"), barcode: By(v, "BLZ-SY-L").Barcode), Row(By(v, "BLZ-SY-L"))] });
        await w.Update("sku-blank", "A", v => Card(v) with { VariantUpdates = [Row(By(v, "BLZ-SY-M"), sku: " "), Row(By(v, "BLZ-SY-L"))] });
        await w.Update("sku-held-by-a-sibling-colour", "A", v => Card(v) with { VariantUpdates = [Row(By(v, "BLZ-SY-M"), sku: "BLZ-BR-M"), Row(By(v, "BLZ-SY-L"))] });
        await w.Update("sku-held-outside-the-family", "A", v => Card(v) with { VariantUpdates = [Row(By(v, "BLZ-SY-M"), sku: "OTH-MV-M"), Row(By(v, "BLZ-SY-L"))] });
        await w.Update("barcode-held-outside-the-family", "A", v => Card(v) with { VariantUpdates = [Row(By(v, "BLZ-SY-M"), barcode: w.VariantBySku("O", "OTH-MV-M").Barcode), Row(By(v, "BLZ-SY-L"))] });
        await w.Update("model-code-held-by-another-product", "A", v => Card(v) with { VariantUpdates = w.FamilyRows(v, row => row with { ModelCode = "OTH" }) });
        await w.Update("cost-changed-meanwhile", "A", v => Card(v) with { VariantUpdates = [Row(By(v, "BLZ-SY-M"), cost: 70m, loadedCost: 40m), Row(By(v, "BLZ-SY-L"))] });
        await w.Update("desi-changed-meanwhile", "A", v => Card(v) with { VariantUpdates = [Row(By(v, "BLZ-SY-M"), desi: 3m, loadedDesi: 2m), Row(By(v, "BLZ-SY-L"))] });
        await w.Raw($"""UPDATE catalog.product_variants SET "Version" = "Version" + 1, "DefaultSalePrice" = 99 WHERE "Id" = {w.VariantBySku("A", "BLZ-SY-M").Id}""");
        await w.Update("variant-changed-meanwhile", "A", v => Card(v) with { VariantUpdates = [Row(v.Variants.Single(x => x.DefaultSalePrice == 99m), sale: 95m, loadedVersion: v.Variants.Single(x => x.DefaultSalePrice == 99m).Version - 1), .. v.Variants.Where(x => x.DefaultSalePrice != 99m).Select(x => Row(x))] });
        await w.Update("variant-moved-but-row-unchanged", "A", v => Card(v) with { VariantUpdates = [.. v.Variants.Select(x => Row(x, loadedVersion: x.Version - 1))] });
        await w.Update("too-many-rows", "A", v => Card(v) with { VariantsToCreate = [.. Enumerable.Range(0, 1000).Select(index => NewRow($"BLZ-SY-N{index}", "Siyah", $"N{index}"))] });
        await w.Update("duplicate-options-in-new-rows", "A", v => Card(v) with { VariantsToCreate = [NewRow("BLZ-SY-XL", "Siyah", "XL"), NewRow("BLZ-SY-XL2", "Siyah", "XL")] });
        await w.Update("new-row-repeats-kept-options", "A", v => Card(v) with { VariantsToCreate = [NewRow("BLZ-SY-M2", "Siyah", "M")] });
        await w.Update("new-sku-blank", "A", v => Card(v) with { VariantsToCreate = [NewRow(" ", "Siyah", "XL")] });
        await w.Update("new-sku-duplicate", "A", v => Card(v) with { VariantsToCreate = [NewRow("BLZ-SY-XL", "Siyah", "XL"), NewRow("BLZ-SY-XL", "Siyah", "XXL")] });
        await w.Update("new-sku-held-by-a-sibling-colour", "A", v => Card(v) with { VariantsToCreate = [NewRow("BLZ-BR-M", "Siyah", "XL")] });
        await w.Update("new-sku-held-outside-the-family", "A", v => Card(v) with { VariantsToCreate = [NewRow("OTH-MV-M", "Siyah", "XL")] });
        await w.Update("new-barcode-held-outside-the-family", "A", v => Card(v) with { VariantsToCreate = [NewRow("BLZ-SY-XL", "Siyah", "XL") with { Barcode = w.VariantBySku("O", "OTH-MV-M").Barcode }] });
        await w.Update("new-barcode-duplicate", "A", v => Card(v) with { VariantsToCreate = [NewRow("BLZ-SY-XL", "Siyah", "XL") with { Barcode = "SAME" }, NewRow("BLZ-SY-XXL", "Siyah", "XXL") with { Barcode = "SAME" }] });
        await w.Update("new-row-other-model-code", "A", v => Card(v) with { VariantsToCreate = [NewRow("BLZ-SY-XL", "Siyah", "XL", modelCode: "ZZ")] });
        await w.Update("required-field-empty-row", "A", v => Card(v) with { VariantsToCreate = [NewRow("BLZ-SY-XL", "Siyah", "XL", desi: null)] });
        await w.Update("new-colour-model-code-differs", "A", v => Card(v) with { VariantsToCreate = [NewRow("BLZ-GR-M", "Gri", "M", modelCode: "ZZ")] });
        await w.Update("new-row-attribute-invalid", "A", v => Card(v) with { VariantsToCreate = [NewRow("BLZ-SY-XL", "Siyah", "XL") with { Attributes = [new(Guid.CreateVersion7(), null, "x", null, null, 0)] }] });
        await w.Update("new-row-option-groups-over-limit", "A", v => Card(v) with { VariantsToCreate = [NewRow("BLZ-SY-XL", "Siyah", "XL") with { Options = new Dictionary<string, string> { ["Renk"] = "Siyah", ["Beden"] = "XL", ["Kumaş"] = "Pamuk" } }] });
        await w.Raw($"""UPDATE catalog.product_variants SET "CostPrice" = NULL WHERE "Id" = {w.VariantBySku("A", "BLZ-SY-M").Id}""");
        await w.Raw($"""UPDATE catalog.product_models SET "Desi" = NULL WHERE "TenantId" = {w.TenantId}""");
        await w.Update("cost-emptied-meanwhile", "A", v => Card(v) with { VariantUpdates = [Row(By(v, "BLZ-SY-M"), cost: 70m, loadedCost: 40m), Row(By(v, "BLZ-SY-L"))] });
        await w.Update("desi-emptied-meanwhile", "A", v => Card(v) with { VariantUpdates = [Row(By(v, "BLZ-SY-M"), desi: 3m, loadedDesi: 2m), Row(By(v, "BLZ-SY-L"))] });
    }

    private static async Task VariantEdits(World w)
    {
        await w.CreateCard("A", "Bluz Siyah", "Siyah", "BLZ-SY");
        await w.Update("rows-unchanged", "A", v => Card(v) with { VariantUpdates = Rows(v) });
        await w.Update("rows-reordered", "A", v => Card(v) with { VariantUpdates = [Row(By(v, "BLZ-SY-M"), sort: 1), Row(By(v, "BLZ-SY-L"), sort: 0)] });
        await w.Update("rename-sku", "A", v => Card(v) with { VariantUpdates = [Row(By(v, "BLZ-SY-M"), sku: " BLZ-SY-M1 ", sort: 1), Row(By(v, "BLZ-SY-L"), sort: 0)] });
        await w.Update("barcode-change", "A", v => Card(v) with { VariantUpdates = [Row(By(v, "BLZ-SY-M1"), barcode: "NEW-BARCODE-1", sort: 1), Row(By(v, "BLZ-SY-L"), sort: 0)] });
        await w.Update("barcode-blank-refused", "A", v => Card(v) with { VariantUpdates = [Row(By(v, "BLZ-SY-M1"), sort: 1), Row(By(v, "BLZ-SY-L"), barcode: " ", sort: 0)] });
        await w.Update("cost-desi-prices", "A", v => Card(v) with { VariantUpdates = [Row(By(v, "BLZ-SY-M1"), cost: 60m, loadedCost: 50m, desi: 2m, loadedDesi: 1m, list: 200m, sale: 150m, sort: 1), Row(By(v, "BLZ-SY-L"), sort: 0)] });
        await w.Update("cost-zero-clears", "A", v => Card(v) with { VariantUpdates = [Row(By(v, "BLZ-SY-M1"), cost: 0m, loadedCost: 60m, sort: 1), Row(By(v, "BLZ-SY-L"), sort: 0)] });
        await w.Update("options-change", "A", v => Card(v) with { VariantUpdates = [Row(By(v, "BLZ-SY-M1"), options: Opt("Siyah", "XS"), sort: 1), Row(By(v, "BLZ-SY-L"), options: Opt("Siyah", "L"), sort: 0)] });
        await w.Update("model-code-change-whole-family", "A", v => Card(v) with { VariantUpdates = [.. v.Variants.Select(variant => Row(variant, modelCode: "BLZ9", sort: variant.Sku == "BLZ-SY-M1" ? 1 : 0))] });
        await w.Tweak(async db =>
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE catalog.product_variants SET "SkuNormalized" = replace("SkuNormalized", '-', '_'), "BarcodeNormalized" = lower("BarcodeNormalized") WHERE "TenantId" = {w.TenantId}""");
            await db.Database.ExecuteSqlInterpolatedAsync($"""DELETE FROM catalog.variant_option_values WHERE "TenantId" = {w.TenantId}""");
        });
        await w.Update("legacy-keys-and-missing-option-rows", "A", v => Card(v) with { VariantUpdates = [Row(By(v, "BLZ-SY-M1"), options: Opt("Siyah", "XS"), sort: 1), Row(By(v, "BLZ-SY-L"), options: Opt("Siyah", "L"), sort: 0)] });
        await w.Update("rows-unchanged-again", "A", v => Card(v) with { VariantUpdates = [.. v.Variants.Select(variant => Row(variant, sort: variant.Sku == "BLZ-SY-M1" ? 1 : 0, options: variant.Options))] });
        await w.CreateCard("N", "Taslak Etek", "Mavi", "TSK-MV", status: "DRAFT", modelCode: "TSK", onHand: null);
        await w.Raw($"""UPDATE catalog.product_variants SET "Barcode" = NULL, "BarcodeNormalized" = NULL WHERE "TenantId" = {w.TenantId} AND "Sku" = 'TSK-MV-M'""");
        await w.Update("draft-row-takes-a-barcode", "N", v => Card(v, status: "DRAFT") with { VariantUpdates = [Row(By(v, "TSK-MV-M"), barcode: "TSK-BARCODE"), Row(By(v, "TSK-MV-L"))] });
    }

    private static async Task VariantCreate(World w)
    {
        await w.CreateCard("A", "Bluz Siyah", "Siyah", "BLZ-SY");
        await w.AddColour("B", "A", "Bluz Bordo", "Bordo", "BLZ-BR");
        await w.Update("new-size-with-stock", "A", v => Card(v) with { VariantsToCreate = [NewRow("BLZ-SY-XL", "Siyah", "XL", onHand: 7m)] });
        await w.Update("new-sizes-zero-stock", "A", v => Card(v) with { VariantsToCreate = [NewRow("BLZ-SY-XS", "Siyah", "XS", onHand: 0m), NewRow("BLZ-SY-S", "Siyah", "S") with { Weight = 1m, Width = 2m, Height = 3m, Length = 4m, SortOrder = 4 }] });
        await w.Update("new-colour-new-card", "A", v => Card(v) with { VariantsToCreate = [NewRow("BLZ-GR-M", "Gri", "M", onHand: 3m), NewRow("BLZ-GR-L", "Gri", "L", onHand: 2m)] });
        await w.Update("rows-and-new-sizes-together", "A", v => Card(v) with { VariantUpdates = Rows(v), VariantsToCreate = [NewRow("BLZ-SY-XXL", "Siyah", "XXL", onHand: 1m)] });
        await w.Update("new-rows-go-to-their-colour-cards", "A", v => Card(v) with { VariantsToCreate = [NewRow("BLZ-BR-S", "Bordo", "S", onHand: 4m), NewRow("BLZ-SY-3XL", "Siyah", "3XL"), NewRow("BLZ-KR-M", "Kırmızı", "M"), NewRow("BLZ-KR-L", "kırmızı", "L")] });
        await w.Update("new-colour-with-card-attributes", "A", v => Card(v) with { Attributes = [new(w.Fabric, w.Cotton, null, null, null, 0)], VariantsToCreate = [NewRow("BLZ-YS-M", "Yeşil", "M") with { Attributes = [] }] });
        await w.Raw($"""UPDATE catalog.product_variants SET "ModelCode" = NULL WHERE "TenantId" = {w.TenantId} AND "ProductId" = {w.IdOf("A")}""");
        await w.Update("new-colour-takes-the-family-code-of-a-sibling", "A", v => Card(v) with { VariantsToCreate = [NewRow("BLZ-MV-M", "Mavi", "M")] });
        await w.Update("new-row-without-options", "A", v => Card(v) with { VariantsToCreate = [NewRow("BLZ-SY-PLAIN", "Siyah", "S") with { Options = null }] });
        await w.CreateCard("E", "Elbise Mavi", "Mavi", "ELB-MV", category: w.StrictCategory, attributes: true, modelCode: "ELB");
        await w.AddColour("F", "E", "Elbise Gri", "Gri", "ELB-GR", modelCode: "ELB");
        await w.Update("required-option-attribute-missing", "E", v => Card(v) with { VariantsToCreate = [NewRow("ELB-MV-XL", "Mavi", "XL", modelCode: "ELB")] });
        await w.Update("required-option-attributes-given", "E", v => Card(v) with { VariantsToCreate = [NewRow("ELB-MV-XL", "Mavi", "XL", modelCode: "ELB") with { Attributes = [new(w.Renk, null, "Mavi", null, null, 0), new(w.Beden, null, "XL", null, null, 1)] }] });
        await w.CreateCard("T", "Elbise Taslak", "Kırmızı", "ELB-KR", category: w.StrictCategory, attributes: false, status: "DRAFT", modelCode: "ELB3");
        await w.AddColour("U", "T", "Elbise Taslak Gri", "Gri", "ELB-TG", status: "DRAFT", modelCode: "ELB3");
        await w.Update("new-rows-of-a-draft-card-need-the-required-attributes", "T", v => Card(v, status: "DRAFT") with { Attributes = [new(w.Fabric, w.Cotton, null, null, null, 0)], VariantsToCreate = [NewRow("ELB-KR-XL", "Kırmızı", "XL", modelCode: "ELB3", list: null, sale: null, desi: null) with { Attributes = [new(w.Renk, null, "Kırmızı", null, null, 0), new(w.Beden, null, "XL", null, null, 1)] }] });
        await w.Update("new-rows-of-a-draft-card-without-category", "T", v => new(v.Title, v.Description, v.BrandId, null, Status: "DRAFT", VariantsToCreate: [NewRow("ELB-KR-XXL", "Kırmızı", "XXL", modelCode: "ELB3", list: null, sale: null, desi: null)]));
    }

    private static async Task VariantDelete(World w)
    {
        await w.CreateCard("A", "Bluz Siyah", "Siyah", "BLZ-SY", sizes: ["S", "M", "L", "XL"]);
        await w.AddColour("B", "A", "Bluz Bordo", "Bordo", "BLZ-BR");
        await w.AddColour("C", "A", "Bluz Gri", "Gri", "BLZ-GR", sizes: ["M"]);
        await w.Update("delete-not-in-family", "A", v => Card(v) with { VariantIdsToDelete = [Guid.CreateVersion7()] });
        await w.Update("delete-and-update", "A", v => Card(v) with { VariantUpdates = [Row(v.Variants[0])], VariantIdsToDelete = [v.Variants[0].Id] });
        await w.Update("delete-every-row", "A", v => Card(v) with { VariantIdsToDelete = [.. w.FamilyVariantIds(v)] });
        await w.Tie("A", 0);
        await w.Update("delete-tied-variant", "A", v => Card(v) with { VariantIdsToDelete = [By(v, "BLZ-SY-S").Id], VariantUpdates = [Row(By(v, "BLZ-SY-M")), Row(By(v, "BLZ-SY-L")), Row(By(v, "BLZ-SY-XL"))] });
        await w.TieHistory("A", "BLZ-SY-M", "ORDER_LINE");
        await w.Update("delete-with-order-stock-history", "A", v => Card(v) with { VariantIdsToDelete = [By(v, "BLZ-SY-M").Id], VariantUpdates = [Row(By(v, "BLZ-SY-L"))] });
        await w.TieDisposition("A", "BLZ-SY-L");
        await w.Update("delete-with-return-disposition", "A", v => Card(v) with { VariantIdsToDelete = [By(v, "BLZ-SY-L").Id], VariantUpdates = [Row(By(v, "BLZ-SY-M"))] });
        await w.TieHistory("A", "BLZ-SY-XL", "MANUAL");
        await w.Update("delete-with-manual-stock-history", "A", v => Card(v) with { VariantIdsToDelete = [By(v, "BLZ-SY-XL").Id], VariantUpdates = [Row(By(v, "BLZ-SY-M")), Row(By(v, "BLZ-SY-L"))] });
        await w.Update("delete-one-row-of-a-sibling-colour", "A", v => Card(v) with { VariantIdsToDelete = [w.VariantBySku("B", "BLZ-BR-M").Id] });
        await w.Update("delete-every-row-of-a-sibling-colour-archives-it", "A", v => Card(v) with { VariantIdsToDelete = [w.VariantBySku("C", "BLZ-GR-M").Id] });
        await w.CreatePlaceholder("A");
        await w.Update("placeholder-removed", "A", v => Card(v) with { PlaceholderVariantIdsToDelete = [w.PlaceholderId] });
    }

    private static async Task OperationsRole(World w)
    {
        await w.CreateCard("A", "Bluz Siyah", "Siyah", "BLZ-SY");
        await w.CreateCard("D", "Taslak Bluz", "Gri", "TSL-GR", status: "DRAFT", sizes: ["M", "L"], modelCode: "TSL", onHand: null);
        await w.CreateCard("I", "Içe Aktarılmış", "Mavi", "IMP-MV", status: "DRAFT", sizes: ["M", "L"], modelCode: "IMP", onHand: null);
        await w.CreateCard("J", "Taslak Iki", "Kırmızı", "TS2-KR", status: "DRAFT", sizes: ["M", "L"], modelCode: "TS2", onHand: null);
        await w.Update("operations-deletes-live-variant", "A", v => Card(v) with { VariantIdsToDelete = [v.Variants[0].Id], VariantUpdates = [Row(v.Variants[1])] }, mayDeleteLive: false);
        await w.Update("operations-edits-live-card", "A", v => Card(v, description: "Operasyon açıklaması") with { VariantUpdates = Rows(v) }, mayDeleteLive: false);
        await w.Update("operations-deletes-plain-draft-variant", "D", v => Card(v, status: "DRAFT") with { VariantIdsToDelete = [v.Variants[0].Id], VariantUpdates = [Row(v.Variants[1])] }, mayDeleteLive: false);
        await w.TieLink("I", 0);
        await w.Update("operations-deletes-linked-draft-variant", "I", v => Card(v, status: "DRAFT") with { VariantIdsToDelete = [v.Variants[0].Id], VariantUpdates = [Row(v.Variants[1])] }, mayDeleteLive: false);
        var versionOfJ = (await w.ViewAsync("J")).Version;
        await w.Update("card-put-on-sale-under-the-lock", "J", v => Card(v, status: "DRAFT") with { VariantIdsToDelete = [v.Variants[0].Id], VariantUpdates = [Row(v.Variants[1])] }, mayDeleteLive: false,
            version: _ => versionOfJ, before: async _ => await w.Raw($"""UPDATE catalog.products SET "Status" = 'Draft', "Version" = {versionOfJ} WHERE "Id" = {w.IdOf("J")}"""),
            underLock: async () => await w.Raw($"""UPDATE catalog.products SET "Status" = 'ACTIVE', "Version" = "Version" + 1 WHERE "Id" = {w.IdOf("J")}"""));
        await w.Update("owner-deletes-live-variant", "A", v => Card(v) with { VariantIdsToDelete = [v.Variants[0].Id], VariantUpdates = [Row(v.Variants[1])] });
    }

    private static async Task FamilyStatus(World w)
    {
        await w.CreateCard("A", "Bluz Siyah", "Siyah", "BLZ-SY");
        await w.AddColour("B", "A", "Bluz Bordo", "Bordo", "BLZ-BR");
        await w.AddColour("C", "A", "Bluz Gri", "Gri", "BLZ-GR", status: "ARCHIVED");
        await w.AddColour("X", "A", "Bluz Mavi", "Mavi", "BLZ-MV", status: "ARCHIVED");
        await w.Raw($"""UPDATE catalog.product_variants SET "Barcode" = NULL, "BarcodeNormalized" = NULL WHERE "TenantId" = {w.TenantId} AND "ProductId" = {w.IdOf("X")}""");
        await w.Update("archive-moves-same-status-siblings", "A", v => Card(v, status: "ARCHIVED"));
        await w.Update("activate-with-an-incomplete-row-is-refused", "A", v => Card(v, status: "ACTIVE") with { VariantUpdates = Rows(v) });
        await w.Update("activate-with-complete-rows-moves-every-sibling", "A", v => Card(v, status: "ACTIVE") with { VariantUpdates = [.. Rows(v).Where(row => row.Barcode is not null)] });
        await w.Update("archive-again", "A", v => Card(v, status: "ARCHIVED"));
        await w.Update("activate-without-rows-skips-incomplete-sibling", "A", v => Card(v, status: "ACTIVE"));
        await w.Update("delete-all-rows-of-a-sibling-archives-it", "A", v => Card(v) with { VariantIdsToDelete = [w.VariantBySku("B", "BLZ-BR-M").Id, w.VariantBySku("B", "BLZ-BR-L").Id], VariantUpdates = [.. Rows(v).Where(row => row.Barcode is not null && !row.Sku.StartsWith("BLZ-BR-", StringComparison.Ordinal))] });
        await w.Update("new-colour-row-on-a-sibling-card", "A", v => Card(v) with { VariantsToCreate = [NewRow("BLZ-GR-S", "Gri", "S")] });
    }

    private static async Task FamilyModelFields(World w)
    {
        await w.CreateCard("A", "Bluz Siyah", "Siyah", "BLZ-SY");
        await w.AddColour("B", "A", "Bluz Bordo", "Bordo", "BLZ-BR");
        await w.AddColour("C", "A", "Bluz Gri", "Gri", "BLZ-GR", status: "DRAFT");
        await w.Update("model-fields-reach-every-colour", "A", v => Card(v, title: "Bluz Siyah Model", description: "Ortak açıklama") with { VatRate = 20m, VatInclusion = "EXCLUDED", WarrantyMonths = 36, DeliveryDays = 4, FamilySharedFields = [.. ProductFamilySharedFields.All] });
        await w.Update("only-description-shared", "B", v => Card(v, description: "Yalnız açıklama") with { FamilySharedFields = [ProductFamilySharedFields.Description, "unknown-field"] });
        await w.Update("brand-and-title-shared", "A", v => Card(v, title: "Bluz Siyah Marka", brand: w.OtherBrand) with { FamilySharedFields = [ProductFamilySharedFields.Brand, ProductFamilySharedFields.Title] });
        await w.Update("attributes-shared", "A", v => Card(v) with { Attributes = [new(w.Fabric, w.Cotton, null, null, null, 0)], FamilySharedFields = [ProductFamilySharedFields.Attributes] });
        await w.Update("empty-warranty-reaches-only-the-draft-colour", "C", v => Card(v, status: "DRAFT") with { ClearWarrantyMonths = true, FamilySharedFields = [ProductFamilySharedFields.Warranty] });
        await w.Update("versions-as-read-let-the-save-through", "A", v => Card(v, description: "Sürümler tutuyor") with { FamilySharedFields = [ProductFamilySharedFields.Description], LoadedFamilyVersions = v.FamilyVersions });
        await w.Raw($"""UPDATE catalog.products SET "Version" = "Version" + 1 WHERE "Id" = {w.IdOf("B")}""");
        await w.Update("colour-changed-meanwhile", "A", v => Card(v, description: "Ben değiştirdim") with { FamilySharedFields = [ProductFamilySharedFields.Description], LoadedFamilyVersions = v.FamilyVersions!.ToDictionary(x => x.Key, x => x.Key == w.IdOf("B") ? x.Value - 1 : x.Value) });
        await w.Update("colour-changed-but-already-holds-the-value", "A", v => Card(v) with { FamilySharedFields = [ProductFamilySharedFields.Description], LoadedFamilyVersions = v.FamilyVersions!.ToDictionary(x => x.Key, x => x.Key == w.IdOf("B") ? x.Value - 1 : x.Value) });
        await w.Update("colour-joined-after-the-editor-read", "A", v => Card(v, description: "Yeni açıklama") with { FamilySharedFields = [ProductFamilySharedFields.Description], LoadedFamilyVersions = v.FamilyVersions!.Where(x => x.Key != w.IdOf("C")).ToDictionary(x => x.Key, x => x.Value) });
    }

    private static async Task SaveRaces(World w)
    {
        await w.CreateCard("A", "Bluz Siyah", "Siyah", "BLZ-SY");
        await w.AddColour("B", "A", "Bluz Bordo", "Bordo", "BLZ-BR");
        await w.Update("version-moved-before-the-save", "A", v => Card(v, description: "Eski"), before: async _ => await w.Raw($"""UPDATE catalog.products SET "Version" = "Version" + 1 WHERE "Id" = {w.IdOf("A")}"""), version: v => v.Version);
        await w.Update("version-moved-during-the-save", "A", v => Card(v, description: "Yeni"), duringSave: async () => await w.Raw($"""UPDATE catalog.products SET "Version" = "Version" + 1 WHERE "Id" = {w.IdOf("A")}"""));
        await w.Update("code-taken-during-the-save", "A", v => Card(v) with { VariantUpdates = [Row(By(v, "BLZ-SY-M"), sku: "BLZ-SY-TAKEN"), Row(By(v, "BLZ-SY-L"))] },
            duringSave: async () => await w.Raw($"""UPDATE catalog.product_variants SET "Sku" = 'BLZ-SY-TAKEN', "SkuNormalized" = 'BLZ-SY-TAKEN' WHERE "Id" = {w.VariantBySku("B", "BLZ-BR-M").Id}"""));
        await w.Update("serialization-failure-during-the-save", "A", v => Card(v, description: "Serileştirme"), failDuringSave: new DbUpdateException("golden", new PostgresException("golden", "ERROR", "ERROR", PostgresErrorCodes.SerializationFailure)));
        await w.Update("lock-timeout-during-the-save", "A", v => Card(v, description: "Kilit"), failDuringSave: new DbUpdateException("golden", new PostgresException("golden", "ERROR", "ERROR", PostgresErrorCodes.LockNotAvailable)));
        await w.Update("unique-violation-during-the-save", "A", v => Card(v, description: "Tekil"), failDuringSave: new DbUpdateException("golden", new PostgresException("golden", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation)));
        await w.Update("attribute-unique-during-the-save", "A", v => Card(v, description: "Öznitelik"), failDuringSave: new DbUpdateException("golden", new PostgresException("golden", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation, tableName: "product_attribute_assignments")));
        await w.Update("model-rule-during-the-save", "A", v => Card(v, description: "Model kuralı"), failDuringSave: new ModelRuleException("MODEL_RULE_GOLDEN", "Model kuralı bozuldu."));
        await w.Update("other-failure-is-not-swallowed", "A", v => Card(v, description: "Başka"), failDuringSave: new InvalidOperationException("golden: unexpected"), expectThrow: true);
        await w.Update("delete-then-serialization-failure", "A", v => Card(v) with { VariantIdsToDelete = [By(v, "BLZ-SY-M").Id], VariantUpdates = [Row(By(v, "BLZ-SY-L"))] }, failDuringSave: new DbUpdateException("golden", new PostgresException("golden", "ERROR", "ERROR", PostgresErrorCodes.SerializationFailure)));
    }

    // ---- the world: one tenant, its reference data and the saves ----

    private sealed class World
    {
        private readonly FrozenClock clock = new(Now);
        private readonly Dictionary<string, Guid> aliases = new(StringComparer.Ordinal);
        public Guid TenantId, Brand, OtherBrand, InactiveBrand, Category, GroupCategory, StrictCategory, Fabric, Cotton, Linen, WebColorValue, Renk, Beden, ActorId = Guid.Parse("00000000-0000-7000-8000-0000000000aa"), PlaceholderId;
        public Dictionary<Guid, string> Known { get; } = [];
        public List<object> Runs { get; } = [];
        private int stepNo;
        private readonly Dictionary<string, ProductView> views = [];

        private World() { }

        public AppDbContext Context(params IInterceptor[] interceptors) =>
            TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")).AddInterceptors(interceptors).Options, clock);

        public CatalogService Service(AppDbContext db) => CatalogServiceGraph.Create(db, null!, new ConfigurationBuilder().Build(), clock, new MemoryCache(new MemoryCacheOptions()));

        public Guid IdOf(string alias) => aliases[alias];

        public static async Task<World> CreateAsync(PostgreSqlTenantIsolationFixture fixture)
        {
            var w = new World();
            var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"updprod-{Guid.NewGuid():N}"[..30], DisplayName = "update-product", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = Now, UpdatedAt = Now, Version = 1 };
            w.TenantId = tenant.Id;
            Brand brand(string name, bool active = true) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Name = name, NormalizedName = name.ToUpperInvariant(), IsActive = active, CreatedAt = Now, UpdatedAt = Now };
            Category category(string name, bool leaf = true) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Name = name, NormalizedName = name.ToUpperInvariant(), Path = name, IsLeaf = leaf, CreatedAt = Now, UpdatedAt = Now };
            var (b1, b2, b3) = (brand("Ravencia"), brand("Diğer Marka"), brand("Pasif Marka", false));
            var (c1, c2, c3) = (category("Bluz"), category("Giyim", false), category("Elbise"));
            var fabric = new AttributeDefinition { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Code = "kumas", Name = "Kumaş", DataType = AttributeDataType.SingleSelect, CreatedAt = Now, UpdatedAt = Now };
            var webColor = new AttributeDefinition { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Code = "webcolor", Name = "Web Color", DataType = AttributeDataType.SingleSelect, CreatedAt = Now, UpdatedAt = Now };
            AttributeValue value(AttributeDefinition owner, string name, int order) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, AttributeId = owner.Id, Value = name, NormalizedValue = name.ToUpperInvariant(), SortOrder = order };
            var (cotton, linen, black) = (value(fabric, "Pamuk", 0), value(fabric, "Keten", 1), value(webColor, "Siyah", 0));
            var requirement = new CategoryAttributeRequirement { Id = Guid.CreateVersion7(), TenantId = tenant.Id, CategoryId = c3.Id, AttributeId = fabric.Id, IsRequired = true, IsPanelScoped = true, Role = "ATTRIBUTE" };
            var optionRequirements = new[] { "Renk", "Beden" }.Select(name => new AttributeDefinition { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Code = name.ToLowerInvariant(), Name = name, DataType = AttributeDataType.Text, CreatedAt = Now, UpdatedAt = Now }).ToList();
            await using var db = w.Context();
            db.Tenants.Add(tenant);
            db.Brands.AddRange(b1, b2, b3);
            db.Categories.AddRange(c1, c2, c3);
            db.AttributeDefinitions.AddRange([fabric, webColor, .. optionRequirements]);
            db.AttributeValues.AddRange(cotton, linen, black);
            db.CategoryAttributeRequirements.Add(requirement);
            // The strict category maps its options (Renk, Beden): a save naming another option title is refused there.
            db.CategoryAttributeRequirements.AddRange(optionRequirements.Select((option, index) => new CategoryAttributeRequirement { Id = Guid.CreateVersion7(), TenantId = tenant.Id, CategoryId = c3.Id, AttributeId = option.Id, IsRequired = true, IsPanelScoped = false, Role = "OPTION", DisplayOrder = index }));
            await db.SaveChangesAsync();
            (w.Brand, w.OtherBrand, w.InactiveBrand, w.Category, w.GroupCategory, w.StrictCategory, w.Fabric, w.Cotton, w.Linen, w.WebColorValue) = (b1.Id, b2.Id, b3.Id, c1.Id, c2.Id, c3.Id, fabric.Id, cotton.Id, linen.Id, black.Id);
            w.Known[tenant.Id] = "tenant"; w.Known[w.ActorId] = "actor";
            foreach (var (id, name) in new[] { (b1.Id, "brand:Ravencia"), (b2.Id, "brand:Diger"), (b3.Id, "brand:Pasif"), (c1.Id, "category:Bluz"), (c2.Id, "category:Giyim"), (c3.Id, "category:Elbise"), (fabric.Id, "attribute:Kumas"), (webColor.Id, "attribute:WebColor"), (cotton.Id, "value:Pamuk"), (linen.Id, "value:Keten"), (black.Id, "value:Siyah"), (requirement.Id, "requirement:Kumas") })
                w.Known[id] = name;
            foreach (var option in optionRequirements) w.Known[option.Id] = $"attribute:{option.Name}";
            (w.Renk, w.Beden) = (optionRequirements[0].Id, optionRequirements[1].Id);
            return w;
        }

        public async Task CreateCard(string alias, string title, string colour, string skuPrefix, string status = "ACTIVE", string[]? sizes = null, string modelCode = "BLZ", Guid? category = null, bool attributes = false, bool vat = true, int? warranty = 12, int? deliveryDays = 2, decimal? onHand = 5m)
        {
            await using var db = Context();
            var rows = (sizes ?? ["M", "L"]).Select((size, index) => new CreateVariantCommand($"{skuPrefix}-{size}", $"BC-{skuPrefix}-{size}", modelCode, Opt(colour, size), Attributes: category == StrictCategory && status != "DRAFT" ? [new(Renk, null, colour, null, null, 0), new(Beden, null, size, null, null, 1)] : null, Desi: 1m, SortOrder: index, CostPrice: 50m, DefaultListPrice: status == "DRAFT" ? null : 120m, DefaultSalePrice: status == "DRAFT" ? null : 100m, OnHand: onHand)).ToList();
            var command = new CreateProductCommand(title, "Açıklama", Brand, category ?? Category, rows, attributes ? [new(Fabric, Cotton, null, null, null, 0)] : null, Status: status,
                DefaultListPrice: status == "DRAFT" ? null : 120m, DefaultSalePrice: status == "DRAFT" ? null : 100m, WarrantyMonths: warranty, VatRate: vat ? 10m : null, VatInclusion: vat ? "INCLUDED" : null, DeliveryDays: deliveryDays);
            var created = await Service(db).CreateProductAsync(TenantId, command, CancellationToken.None, ActorId, $"seed-{alias}");
            Assert.True(created.Succeeded, $"{alias}: {created.Error?.Message}");
            aliases[alias] = created.Value!.Id;
            Known[created.Value.Id] = $"card:{alias}";
            views[alias] = created.Value;
            await NameAllAsync();
        }

        // The editor's empty "Tek Ürün" row of a card (placed beside the card's real rows, before the editor generated them).
        public async Task CreatePlaceholder(string alias)
        {
            await using var db = Context();
            var card = await db.Products.SingleAsync(x => x.Id == IdOf(alias));
            var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = TenantId, ProductId = card.Id, Sku = "PLACEHOLDER", SkuNormalized = "PLACEHOLDER", OptionSignature = "-", SortOrder = 9, Status = ProductStatus.Active, CreatedAt = Now, UpdatedAt = Now, Version = 1 };
            db.ProductVariants.Add(variant);
            await db.SaveChangesAsync();
            PlaceholderId = variant.Id;
        }

        // A new colour of a family as a marketplace import leaves it: another card of the same brand and model code, its rows
        // carrying the model code (its save gives the card the model of the family).
        public async Task AddColour(string alias, string familyAlias, string title, string colour, string skuPrefix, string status = "ACTIVE", string[]? sizes = null, string modelCode = "BLZ", decimal? onHand = 5m)
        {
            var opened = await ViewAsync(familyAlias);
            await using var db = Context();
            var productStatus = Enum.Parse<ProductStatus>(status, true);
            var card = new Product { Id = Guid.CreateVersion7(), TenantId = TenantId, Title = title, Description = "Açıklama", BrandId = opened.BrandId, CategoryId = opened.CategoryId, Status = productStatus, DefaultListPrice = 120m, DefaultSalePrice = 100m, WarrantyMonths = 12, DeliveryDays = 2, VatRate = 10m, VatInclusion = "INCLUDED", CreatedAt = Now.AddMinutes(aliases.Count), UpdatedAt = Now, Version = 1 };
            var rows = (sizes ?? ["M", "L"]).Select((size, index) => new ProductVariant { Id = Guid.CreateVersion7(), TenantId = TenantId, ProductId = card.Id, SortOrder = index, Sku = $"{skuPrefix}-{size}", SkuNormalized = CatalogKeyNormalizer.Key($"{skuPrefix}-{size}"), Barcode = $"BC-{skuPrefix}-{size}", BarcodeNormalized = CatalogKeyNormalizer.Key($"BC-{skuPrefix}-{size}"), ModelCode = modelCode, OptionSignature = $"Renk: {colour} | Beden: {size}", Desi = 1m, CostPrice = 50m, DefaultListPrice = 120m, DefaultSalePrice = 100m, Status = productStatus, CreatedAt = Now, UpdatedAt = Now, Version = 1 }).ToList();
            db.Products.Add(card);
            db.ProductVariants.AddRange(rows);
            db.InventoryItems.AddRange(rows.Select(row => new InventoryItem { Id = Guid.CreateVersion7(), TenantId = TenantId, VariantId = row.Id, LocationCode = "MAIN", OnHand = onHand ?? 0m, Available = onHand ?? 0m }));
            await db.SaveChangesAsync();
            aliases[alias] = card.Id;
            Known[card.Id] = $"card:{alias}";
            await ViewAsync(alias);
            await NameAllAsync();
        }

        // A row of the family as the card of the alias was last read (its view lists every row of the model).
        public ProductVariantView VariantBySku(string alias, string sku) => views[alias].Variants.Single(x => x.Sku == sku);

        public async Task<ProductView> ViewAsync(string alias, Guid? idOverride = null)
        {
            await using var db = Context();
            var read = await Service(db).GetProductAsync(TenantId, idOverride ?? IdOf(alias), CancellationToken.None);
            if (!read.Succeeded) return new(idOverride!.Value, "?", "", null, null, "ACTIVE", Now, 1, []);
            return views[alias] = read.Value!;
        }

        public Task Raw(FormattableString sql) => Tweak(db => db.Database.ExecuteSqlAsync(sql));

        public async Task Tweak(Func<AppDbContext, Task> change)
        {
            await using var db = Context();
            await change(db);
            await NameAllAsync();
        }

        // Rows tied to a variant of a card: a marketplace link, an offer, a media row (they go with the variant).
        public async Task Tie(string alias, int index)
        {
            var variant = (await ViewAsync(alias)).Variants[index];
            await using var db = Context();
            var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = TenantId, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "PRODUCTION", DisplayName = "TRENDYOL", ExternalStoreId = "store-golden", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}" };
            db.PlatformConnections.Add(connection);
            db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = TenantId, ConnectionId = connection.Id, VariantId = variant.Id, ExternalId = "EXT-1" });
            db.ChannelOffers.Add(new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = TenantId, ConnectionId = connection.Id, VariantId = variant.Id, ListPrice = 120m, SalePrice = 100m, Currency = "TRY", VatRate = 10m, VatInclusion = "INCLUDED", RoundingMode = "NONE", Status = "ACTIVE" });
            await db.SaveChangesAsync();
            Known[connection.Id] = "connection";
        }

        public async Task TieLink(string alias, int index)
        {
            var variant = (await ViewAsync(alias)).Variants[index];
            await using var db = Context();
            var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = TenantId, PublicId = Guid.CreateVersion7(), PlatformCode = "N11", Environment = "PRODUCTION", DisplayName = "N11", ExternalStoreId = "store-link", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}" };
            db.PlatformConnections.Add(connection);
            db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = TenantId, ConnectionId = connection.Id, VariantId = variant.Id, ExternalId = "EXT-LINK" });
            await db.SaveChangesAsync();
            Known[connection.Id] = "connection-link";
        }

        // A stock movement of a source type on the variant's inventory row (an order or return movement is history).
        public async Task TieHistory(string alias, string sku, string sourceType)
        {
            var variant = (await ViewAsync(alias)).Variants.Single(x => x.Sku == sku);
            await using var db = Context();
            var item = await db.InventoryItems.SingleAsync(x => x.TenantId == TenantId && x.VariantId == variant.Id);
            db.StockLedgerEntries.Add(new StockLedgerEntry { Id = Guid.CreateVersion7(), TenantId = TenantId, InventoryItemId = item.Id, MovementType = "ADJUST", QuantityDelta = -1m, SourceType = sourceType, SourceId = $"src-{sourceType}", SourceEventId = $"evt-{sourceType}-{sku}", IdempotencyKey = $"golden-{sourceType}-{sku}", OccurredAt = Now, RecordedAt = Now, CorrelationId = "golden" });
            await db.SaveChangesAsync();
        }

        // An order line of the variant, and the return of it with a stock disposition on the variant's inventory row (the
        // disposition keeps the variant from being deleted; the line only loses its link to the variant).
        public async Task TieDisposition(string alias, string sku)
        {
            var variant = (await ViewAsync(alias)).Variants.Single(x => x.Sku == sku);
            await using var db = Context();
            var item = await db.InventoryItems.SingleAsync(x => x.TenantId == TenantId && x.VariantId == variant.Id);
            var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = TenantId, PublicId = Guid.CreateVersion7(), PlatformCode = "HEPSIBURADA", Environment = "PRODUCTION", DisplayName = "HEPSIBURADA", ExternalStoreId = "store-return", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}" };
            var order = new Order { Id = Guid.CreateVersion7(), TenantId = TenantId, ConnectionId = connection.Id, ExternalOrderId = "golden-order", OrderNumber = "golden-order", Currency = "TRY", GrossAmount = 100m, NetAmount = 100m, OrderedAt = Now, LastRemoteModifiedAt = Now, CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "DELIVERED", CreatedAt = Now, UpdatedAt = Now, Version = 1 }.Derived();
            var line = new OrderLine { Id = Guid.CreateVersion7(), TenantId = TenantId, OrderId = order.Id, VariantId = variant.Id, ExternalLineId = "golden-line", Sku = sku, TitleSnapshot = "Golden", OrderedQuantity = 1m, UnitPrice = 100m, VatRate = 10m, RawStatus = "Delivered" };
            var claim = new ReturnClaim { Id = Guid.CreateVersion7(), TenantId = TenantId, ConnectionId = connection.Id, OrderId = order.Id, ExternalClaimId = "golden-claim", Status = ReturnClaimStatus.ActionRequired, RawStatus = "WaitingInAction", LastRemoteModifiedAt = Now, CreatedAt = Now, UpdatedAt = Now };
            var returnLine = new ReturnLine { Id = Guid.CreateVersion7(), TenantId = TenantId, ClaimId = claim.Id, OrderLineId = line.Id, ExternalLineId = "golden-return-line", Quantity = 1m };
            db.PlatformConnections.Add(connection);
            db.Orders.Add(order);
            db.OrderLines.Add(line);
            db.ReturnClaims.Add(claim);
            db.ReturnLines.Add(returnLine);
            await db.SaveChangesAsync();
            db.ReturnStockDispositions.Add(new ReturnStockDisposition { Id = Guid.CreateVersion7(), TenantId = TenantId, ClaimId = claim.Id, ReturnLineId = returnLine.Id, InventoryItemId = item.Id, Disposition = Enum.GetValues<ReturnStockDispositionKind>()[0], Quantity = 1m, IdempotencyKey = $"golden-disposition-{sku}", Reason = "golden", ActorUserId = ActorId, CreatedAt = Now });
            await db.SaveChangesAsync();
            Known[connection.Id] = "connection-return";
        }

        // Every row of the opened card and of the named colour cards, as the editor sends them (the first alias's rows are changed).
        public List<UpdateVariantCommand> FamilyRows(ProductView opened, Func<UpdateVariantCommand, UpdateVariantCommand> change, params string[] aliasesToAdd) =>
            [.. opened.Variants.Concat(aliasesToAdd.SelectMany(alias => views[alias].Variants)).OrderBy(variant => variant.Sku, StringComparer.Ordinal).Select((variant, index) => change(Row(variant, sort: index)))];

        public IEnumerable<Guid> FamilyVariantIds(ProductView opened) => opened.Variants.Select(x => x.Id);

        // One save through the service the way the API calls it: the opened card read fresh, the command built from it.
        public async Task Update(string step, string alias, Func<ProductView, UpdateProductCommand> build, bool mayDeleteLive = true, Guid? idOverride = null, Func<ProductView, long>? version = null,
            Func<ProductView, Task>? before = null, Func<Task>? duringSave = null, Func<Task>? underLock = null, Exception? failDuringSave = null, bool expectThrow = false)
        {
            var number = ++stepNo;
            // A save that deletes rows runs in a serializable transaction, which another test's serializable transaction can
            // fail (the predicate locks are page-wide, not tenant-wide): the save then says that nothing was saved, so the same
            // save is made again. A conflict a step injects itself (duringSave, failDuringSave) is the step's own answer.
            for (var attempt = 1; ; attempt++)
            {
                foreach (var known in aliases.Keys.ToList()) await ViewAsync(known);
                var view = await ViewAsync(alias, idOverride);
                if (before is not null) await before(view);
                var trace = new SaveTrace(duringSave, failDuringSave);
                var locks = new LockHook(underLock);
                await using var db = Context(trace, locks);
                var id = idOverride ?? IdOf(alias);
                var command = build(view);
                ServiceResult<ProductView>? result = null;
                string? thrown = null;
                try
                {
                    result = await Service(db).UpdateProductAsync(TenantId, id, version?.Invoke(view) ?? view.Version, command, CancellationToken.None, ActorId, $"corr-{number}", mayDeleteLive);
                }
                catch (Exception exception) when (IsSerializationFailure(exception) && failDuringSave is null && attempt < 10)
                {
                    // The same, raised by a read of the transaction instead of its save (the service lets that one through).
                    await Task.Delay(200 * attempt);
                    continue;
                }
                catch (Exception exception) when (expectThrow)
                {
                    thrown = $"{exception.GetType().Name}: {exception.Message}";
                }
                if (result?.Error?.Code == "SAVE_CONFLICT_RETRY" && failDuringSave is null && duringSave is null && attempt < 10)
                {
                    await Task.Delay(200 * attempt);
                    continue;
                }
                Assert.True(expectThrow == (thrown is not null), $"{step}: thrown={thrown}");
                await NameAllAsync();
                Runs.Add(new
                {
                    Step = $"{number}. {step}",
                    Succeeded = result?.Succeeded,
                    Thrown = thrown,
                    Error = result?.Error is { } error ? new { error.Status, error.Code, error.Message, FieldErrors = error.FieldErrors?.OrderBy(x => x.Key, StringComparer.Ordinal).ToDictionary(x => x.Key, x => StableFieldErrors(x.Value)) } : null,
                    Result = result?.Value is { } saved ? Summary(saved) : null,
                    Saves = trace.Saves
                });
                return;
            }
        }

        private static bool IsSerializationFailure(Exception exception)
        {
            for (var current = exception; current is not null; current = current.InnerException)
                if (current is PostgresException { SqlState: PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected }) return true;
            return false;
        }

        // A duplicate-code error names the rows that hold the code ("variant:{id},new:0"), in the order the family's rows were read:
        // a query without an ORDER BY, so the order is the heap's and differs between machines and runs. The rows are named, then
        // listed in name order, and so are the errors themselves.
        private string[] StableFieldErrors(string[] messages) =>
            [.. messages.Select(message =>
            {
                var cut = message.LastIndexOf('\t');
                if (cut < 0 || !message.Contains("SAME_SAVE", StringComparison.Ordinal)) return message;
                var rows = message[(cut + 1)..].Split(',').Select(row => Regex.Replace(row, "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", match => NameOf(Guid.Parse(match.Value))));
                return message[..(cut + 1)] + string.Join(',', rows.Order(StringComparer.Ordinal));
            }).Order(StringComparer.Ordinal)];

        // The rows are listed by name, not in the order the read returned them (ties in the sort order come back in id order,
        // and the ids differ on every run).
        private string NameOf(Guid id) => Known.GetValueOrDefault(id, "?");

        private object Summary(ProductView view) => new
        {
            view.Id,
            view.Title,
            view.Description,
            view.Status,
            view.Version,
            view.BrandId,
            view.CategoryId,
            view.VatRate,
            view.VatInclusion,
            view.WarrantyMonths,
            view.DeliveryDays,
            view.DefaultListPrice,
            view.DefaultSalePrice,
            view.TrendyolWebColorValueId,
            FamilyProductIds = view.FamilyProductIds?.OrderBy(NameOf, StringComparer.Ordinal).ToList(),
            FamilyVersions = view.FamilyVersions?.OrderBy(x => NameOf(x.Key), StringComparer.Ordinal).Select(x => new { Card = x.Key, Version = x.Value }).ToList(),
            Attributes = view.Attributes?.OrderBy(x => NameOf(x.AttributeId), StringComparer.Ordinal).ThenBy(x => x.TextValue, StringComparer.Ordinal).Select(x => new { x.AttributeId, x.ValueId, x.TextValue }).ToList(),
            Variants = view.Variants.OrderBy(x => x.Sku, StringComparer.Ordinal).Select(x => new { x.Id, x.Sku, x.Barcode, x.ModelCode, x.OptionSignature, x.Status, x.Version, x.Desi, x.CostPrice, x.OnHand, x.DefaultListPrice, x.DefaultSalePrice, Attributes = x.Attributes?.OrderBy(a => NameOf(a.AttributeId), StringComparer.Ordinal).Select(a => new { a.AttributeId, a.ValueId }).ToList() }).ToList()
        };

        // Names the ids a later read will find: cards by their title, variants by their stock code, stock rows by their variant.
        public async Task NameAllAsync()
        {
            await using var db = Context();
            foreach (var card in await EffectiveCatalog.Products(db).AsNoTracking().Where(x => x.TenantId == TenantId).ToListAsync())
                Known.TryAdd(card.Id, $"card:{card.Title}");
            foreach (var variant in await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == TenantId).ToListAsync())
                Known.TryAdd(variant.Id, $"variant:{variant.Sku}");
            foreach (var item in await db.InventoryItems.AsNoTracking().Where(x => x.TenantId == TenantId).ToListAsync())
                if (Known.TryGetValue(item.VariantId, out var name)) Known.TryAdd(item.Id, $"inventory:{name}");
            foreach (var model in await db.ProductModels.AsNoTracking().Where(x => x.TenantId == TenantId).ToListAsync())
                if (!model.ModelCodeKey.StartsWith('#')) Known.TryAdd(model.Id, $"model:{model.ModelCodeKey}");
            // A card without a model code is the only card of a model of its own, keyed by the card id.
            foreach (var card in await db.Products.AsNoTracking().Where(x => x.TenantId == TenantId).OrderBy(x => x.Title).ToListAsync())
                if (card.FamilyId is { } familyId) Known.TryAdd(familyId, $"model-of:{NameOf(card.Id)}");
            // Option groups and their values by card and label, so rows that differ only by these ids stay in one order.
            var options = await db.ProductOptions.AsNoTracking().Where(x => x.TenantId == TenantId).ToListAsync();
            foreach (var option in options)
                Known.TryAdd(option.Id, $"option:{NameOf(option.ProductId)}/{option.NormalizedKey}");
            var optionValues = await db.ProductOptionValues.AsNoTracking().Where(x => x.TenantId == TenantId).ToListAsync();
            foreach (var value in optionValues)
                Known.TryAdd(value.Id, $"option-value:{NameOf(value.OptionId)}/{value.NormalizedKey}");
            foreach (var link in await db.VariantOptionValues.AsNoTracking().Where(x => x.TenantId == TenantId).ToListAsync())
                Known.TryAdd(link.Id, $"variant-option:{NameOf(link.VariantId)}/{NameOf(link.OptionId)}");
            foreach (var assignment in await db.ProductAttributeAssignments.AsNoTracking().Where(x => x.TenantId == TenantId).ToListAsync())
                Known.TryAdd(assignment.Id, $"assignment:{NameOf(assignment.ProductId)}/{(assignment.VariantId is { } variantId ? NameOf(variantId) : "card")}/{NameOf(assignment.AttributeId)}/{(assignment.ValueId is { } valueId ? NameOf(valueId) : assignment.TextValue)}");
        }
    }

    // What each SaveChanges held, and whether it ran inside a transaction; on request a conflict injected at the first save.
    private sealed class SaveTrace(Func<Task>? duringSave, Exception? failDuringSave) : SaveChangesInterceptor
    {
        public List<string> Saves { get; } = [];

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var db = eventData.Context!;
            var states = db.ChangeTracker.Entries().Where(x => x.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
                .GroupBy(x => $"{x.State} {x.Metadata.ClrType.Name}").OrderBy(group => group.Key, StringComparer.Ordinal).Select(group => $"{group.Key} x{group.Count()}");
            Saves.Add($"{(db.Database.CurrentTransaction is null ? "no-transaction" : "transaction")}: {string.Join(", ", states)}");
            if (Saves.Count == 1 && duringSave is not null) await duringSave();
            if (Saves.Count == 1 && failDuringSave is not null) throw failDuringSave;
            return result;
        }
    }

    // Runs a change just before the delete's card lock is taken (the statement that locks the cards FOR UPDATE).
    private sealed class LockHook(Func<Task>? underLock) : DbCommandInterceptor
    {
        private bool done;

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!done && underLock is not null && command.CommandText.Contains("FOR UPDATE", StringComparison.Ordinal))
            {
                done = true;
                await underLock();
            }
            return result;
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!done && underLock is not null && command.CommandText.Contains("FOR UPDATE", StringComparison.Ordinal))
            {
                done = true;
                await underLock();
            }
            return result;
        }
    }
}
