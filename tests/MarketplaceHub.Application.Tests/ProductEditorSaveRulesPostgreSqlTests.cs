using System.Data.Common;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// What a product editor save leaves on the card and its variants, and how it names what it refuses: the colour and size
// rows of a changed variant, the missing category attributes, a draft's new sizes, the closing time of a card opened again,
// codes longer than their column and a variant an order took while it was being deleted.
[Collection("postgres-integration")]
public sealed class ProductEditorSaveRulesPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private sealed record Seed(Guid TenantId, Guid BrandId, Guid CategoryId, string Code);

    private static Dictionary<string, string> Options(string size, string color = "Siyah") => new() { ["Renk"] = color, ["Beden"] = size };

    private static CatalogService Service(AppDbContext db, TimeProvider clock) =>
        CatalogServiceGraph.Create(db, null!, new ConfigurationBuilder().Build(), clock, new MemoryCache(new MemoryCacheOptions()));

    private static CreateVariantCommand NewRow(Seed seed, string size) =>
        new($"{seed.Code}-{size}", $"{seed.Code}B{size}", seed.Code, Options(size), Desi: 1m, DefaultListPrice: 120m, DefaultSalePrice: 100m);

    private static UpdateVariantCommand Row(ProductVariantView row, string? barcode = null, string? size = null) =>
        new(row.Id, row.Sku, barcode ?? row.Barcode, row.ModelCode, 0, size is null ? row.Options : Options(size), DefaultListPrice: row.DefaultListPrice, DefaultSalePrice: row.DefaultSalePrice);

    private static UpdateProductCommand Save(Seed seed, string status = "ACTIVE") => new("Bluz Siyah", "Açıklama", seed.BrandId, seed.CategoryId, Status: status, DefaultListPrice: 120m, DefaultSalePrice: 100m,
        WarrantyMonths: 0, VatRate: 10m, VatInclusion: "INCLUDED", DeliveryDays: 2);

    private async Task<Seed> SeedAsync()
    {
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"editor-rules-{Guid.NewGuid():N}"[..30], DisplayName = "editor-rules", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var brand = new Brand { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Name = "Ravencia", NormalizedName = "RAVENCIA", IsActive = true, CreatedAt = now, UpdatedAt = now };
        var category = new Category { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Name = "Bluz", NormalizedName = "BLUZ", Path = "Bluz", IsLeaf = true, CreatedAt = now, UpdatedAt = now };
        await using var db = fixture.CreateContext();
        db.AddRange(tenant, brand, category);
        await db.SaveChangesAsync();
        return new(tenant.Id, brand.Id, category.Id, $"ED{Guid.NewGuid():N}"[..10].ToUpperInvariant());
    }

    private async Task<ProductView> CreateAsync(Seed seed, string status, params string[] sizes)
    {
        await using var db = fixture.CreateContext();
        var created = await Service(db, fixture.TimeProvider).CreateProductAsync(seed.TenantId, new CreateProductCommand("Bluz Siyah", "Açıklama", seed.BrandId, seed.CategoryId, [.. sizes.Select(size => NewRow(seed, size))],
            Status: status, DefaultListPrice: 120m, DefaultSalePrice: 100m, WarrantyMonths: 0, VatRate: 10m, VatInclusion: "INCLUDED", DeliveryDays: 2), CancellationToken.None);
        Assert.True(created.Succeeded, created.Error?.Message);
        return created.Value!;
    }

    private async Task<ServiceResult<ProductView>> UpdateAsync(Seed seed, ProductView card, UpdateProductCommand command, IInterceptor? interceptor = null)
    {
        await using var db = interceptor is null ? fixture.CreateContext() : fixture.CreateContextWith(interceptor);
        return await Service(db, fixture.TimeProvider).UpdateProductAsync(seed.TenantId, card.Id, card.Version, command, CancellationToken.None);
    }

    // The colour and size a variant's option rows name, "Beden=M|Renk=Siyah".
    private async Task<Dictionary<string, string>> OptionRowsAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        var rows = await (from link in db.VariantOptionValues.AsNoTracking()
                          join variant in db.ProductVariants.AsNoTracking() on link.VariantId equals variant.Id
                          join option in db.ProductOptions.AsNoTracking() on link.OptionId equals option.Id
                          join value in db.ProductOptionValues.AsNoTracking() on link.OptionValueId equals value.Id
                          where link.TenantId == seed.TenantId
                          select new { variant.Sku, Text = option.Label + "=" + value.Label }).ToListAsync();
        return rows.GroupBy(x => x.Sku).ToDictionary(group => group.Key, group => string.Join('|', group.Select(x => x.Text).Order(StringComparer.Ordinal)));
    }

    private Task RequireAttributesAsync(Seed seed, params string[] names) => RequireAsync(seed, "ATTRIBUTE", names);

    private async Task RequireAsync(Seed seed, string role, params string[] names)
    {
        var now = fixture.Now;
        await using var db = fixture.CreateContext();
        foreach (var (name, index) in names.Select((name, index) => (name, index)))
        {
            var attribute = new AttributeDefinition { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, Code = $"{role}-{index}", Name = name, DataType = AttributeDataType.Text, CreatedAt = now, UpdatedAt = now };
            db.AttributeDefinitions.Add(attribute);
            db.CategoryAttributeRequirements.Add(new CategoryAttributeRequirement { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, CategoryId = seed.CategoryId, AttributeId = attribute.Id, IsRequired = true, IsPanelScoped = true, Role = role, DisplayOrder = index });
        }
        await db.SaveChangesAsync();
    }

    // 65-1: a variant whose barcode changes keeps its colour and size rows, and a changed size is written on them.
    [PostgreSqlFact]
    public async Task AChangedVariant_KeepsItsColourAndSizeRows()
    {
        var seed = await SeedAsync();
        var card = await CreateAsync(seed, "ACTIVE", "M", "L");
        ProductVariantView By(ProductView view, string size) => view.Variants.Single(x => x.Sku == $"{seed.Code}-{size}");

        var barcode = await UpdateAsync(seed, card, Save(seed) with { VariantUpdates = [Row(By(card, "M"), barcode: $"{seed.Code}NEW"), Row(By(card, "L"))] });
        Assert.True(barcode.Succeeded, barcode.Error?.Message);
        var both = new Dictionary<string, string> { [$"{seed.Code}-M"] = "Beden=M|Renk=Siyah", [$"{seed.Code}-L"] = "Beden=L|Renk=Siyah" };
        Assert.Equivalent(both, await OptionRowsAsync(seed), strict: true);

        var size = await UpdateAsync(seed, barcode.Value!, Save(seed) with { VariantUpdates = [Row(By(barcode.Value!, "M"), size: "XS"), Row(By(barcode.Value!, "L"))] });
        Assert.True(size.Succeeded, size.Error?.Message);
        both[$"{seed.Code}-M"] = "Beden=XS|Renk=Siyah";
        Assert.Equivalent(both, await OptionRowsAsync(seed), strict: true);

        // An option the row no longer has goes.
        var one = await UpdateAsync(seed, size.Value!, Save(seed) with { VariantUpdates = [Row(By(size.Value!, "M")) with { Options = new Dictionary<string, string> { ["Renk"] = "Siyah" } }, Row(By(size.Value!, "L"))] });
        Assert.True(one.Succeeded, one.Error?.Message);
        both[$"{seed.Code}-M"] = "Renk=Siyah";
        Assert.Equivalent(both, await OptionRowsAsync(seed), strict: true);
    }

    // VD5-1: a draft put on sale without its category's required attributes is refused by their names, for the card and for a new size alike.
    [PostgreSqlFact]
    public async Task MissingRequiredAttributes_AreNamed()
    {
        var seed = await SeedAsync();
        await RequireAttributesAsync(seed, "Menşei", "Kumaş Tipi", "Desen");
        var card = await CreateAsync(seed, "DRAFT", "M");
        await using var db = fixture.CreateContext();
        var pattern = await db.AttributeDefinitions.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.Name == "Desen");
        ProductAttributeCommand[] given = [new(pattern.Id, null, "Düz", null, null, 0)];

        var refused = await UpdateAsync(seed, card, Save(seed) with { Attributes = given });
        Assert.Equal((422, "REQUIRED_ATTRIBUTE_MISSING", "Kategori için zorunlu özellikler eksik: Menşei, Kumaş Tipi."), (refused.Error?.Status, refused.Error?.Code, refused.Error?.Message));
        Assert.Equal(["Zorunlu kategori özelliklerini girin: Menşei, Kumaş Tipi."], refused.Error!.FieldErrors!["attributes"]);

        var row = await UpdateAsync(seed, card, Save(seed) with { VariantsToCreate = [NewRow(seed, "L") with { Attributes = given }] });
        Assert.Equal("1. varyant için kategori zorunlu özellikleri eksik: Menşei, Kumaş Tipi.", row.Error?.Message);
    }

    // L20-01: a draft without the category's required attributes takes a new size and stays a draft; on sale it does not.
    [PostgreSqlFact]
    public async Task ADraftWithoutItsRequiredAttributes_TakesANewSize()
    {
        var seed = await SeedAsync();
        await RequireAttributesAsync(seed, "Menşei");
        var card = await CreateAsync(seed, "DRAFT", "M");

        var opened = await UpdateAsync(seed, card, Save(seed) with { VariantsToCreate = [NewRow(seed, "L")] });
        Assert.Equal("REQUIRED_ATTRIBUTE_MISSING", opened.Error?.Code);

        var kept = await UpdateAsync(seed, card, Save(seed, "DRAFT") with { VariantsToCreate = [NewRow(seed, "L")] });
        Assert.True(kept.Succeeded, kept.Error?.Message);
        Assert.Equal(("DRAFT", 2), (kept.Value!.Status, kept.Value.Variants.Count));
    }

    // L20-01: a new row added from an open draft goes to the card of its own colour; on a colour already on sale it may lack
    // the category's other attributes as the draft does, never its required options.
    [PostgreSqlFact]
    public async Task ARowAddedFromADraftToAColourOnSale_NeedsItsRequiredOptions()
    {
        var seed = await SeedAsync();
        var draft = await CreateAsync(seed, "DRAFT", "M");
        await using var db = fixture.CreateContext();
        var now = fixture.Now;
        var (code, barcode) = ($"{seed.Code}-MAVI-M", $"{seed.Code}BMAVIM");
        var blue = new Product { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, Title = "Bluz Mavi", Description = "Açıklama", CategoryId = seed.CategoryId, BrandId = seed.BrandId, VatRate = 10m, VatInclusion = "INCLUDED", DeliveryDays = 2, Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now, Version = 1 };
        db.Products.Add(blue);
        db.ProductVariants.Add(new ProductVariant { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ProductId = blue.Id, Sku = code, SkuNormalized = code, Barcode = barcode, BarcodeNormalized = barcode, ModelCode = seed.Code, OptionSignature = "Renk: Mavi | Beden: M", Desi = 1m, DefaultListPrice = 120m, DefaultSalePrice = 100m, Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now, Version = 1 });
        await db.SaveChangesAsync();
        await RequireAsync(seed, "ATTRIBUTE", "Menşei");
        await RequireAsync(seed, "OPTION", "Renk", "Beden");
        draft = (await Service(db, fixture.TimeProvider).GetProductAsync(seed.TenantId, draft.Id, CancellationToken.None)).Value!;
        var newRow = NewRow(seed, "L") with { Options = Options("L", "Mavi") };

        var refused = await UpdateAsync(seed, draft, Save(seed, "DRAFT") with { VariantsToCreate = [newRow] });
        Assert.Equal("1. varyant için kategori zorunlu özellikleri eksik: Renk, Beden.", refused.Error?.Message);

        var options = await db.AttributeDefinitions.AsNoTracking().Where(x => x.TenantId == seed.TenantId && x.Code.StartsWith("OPTION")).ToListAsync();
        ProductAttributeCommand[] given = [.. options.Select(x => new ProductAttributeCommand(x.Id, null, x.Name == "Renk" ? "Mavi" : "L", null, null, 0))];
        var saved = await UpdateAsync(seed, draft, Save(seed, "DRAFT") with { VariantsToCreate = [newRow with { Attributes = given }] });
        Assert.True(saved.Succeeded, saved.Error?.Message);
        var row = await db.ProductVariants.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.Sku == seed.Code + "-L");
        Assert.Equal((blue.Id, ProductStatus.Active), (row.ProductId, row.Status));
    }

    // L20-02: a card closed in bulk and put on sale again in the editor holds no closing time (Eksik Teklifleri Aç skips a
    // card that holds one); a card the editor closes gets it, and keeps it on a later save.
    [PostgreSqlFact]
    public async Task ACardOpenedAgainInTheEditor_HoldsNoClosingTime()
    {
        var seed = await SeedAsync();
        var card = await CreateAsync(seed, "ACTIVE", "M");
        async Task<DateTimeOffset?> ClosedAtAsync()
        {
            await using var read = fixture.CreateContext();
            return (await read.Products.AsNoTracking().SingleAsync(x => x.Id == card.Id)).ArchivedAt;
        }
        async Task<ProductView> ViewAsync()
        {
            await using var read = fixture.CreateContext();
            return (await Service(read, fixture.TimeProvider).GetProductAsync(seed.TenantId, card.Id, CancellationToken.None)).Value!;
        }
        await using (var bulk = fixture.CreateContext())
            Assert.Equal(1, (await Service(bulk, fixture.TimeProvider).BulkSetStatusAsync(seed.TenantId, new BulkProductStatusCommand([card.Id], "ARCHIVED"), CancellationToken.None)).Value!.UpdatedCount);
        Assert.NotNull(await ClosedAtAsync());

        var opened = await UpdateAsync(seed, await ViewAsync(), Save(seed));
        Assert.True(opened.Succeeded, opened.Error?.Message);
        Assert.Null(await ClosedAtAsync());

        var closed = await UpdateAsync(seed, opened.Value!, Save(seed, "ARCHIVED"));
        Assert.True(closed.Succeeded, closed.Error?.Message);
        var closedAt = await ClosedAtAsync();
        Assert.NotNull(closedAt);
        Assert.True((await UpdateAsync(seed, closed.Value!, Save(seed, "ARCHIVED") with { Description = "Yeni açıklama" })).Succeeded);
        Assert.Equal(closedAt, await ClosedAtAsync());
    }

    // L20-06: a stock code or barcode longer than its column is refused by its field's name; 160 characters are saved.
    [PostgreSqlFact]
    public async Task ACodeLongerThanItsColumn_IsRefusedByName()
    {
        var seed = await SeedAsync();
        var card = await CreateAsync(seed, "ACTIVE", "M");
        var row = Row(card.Variants[0]);
        string Long(int length) => seed.Code.PadRight(length, 'X');

        var sku = await UpdateAsync(seed, card, Save(seed) with { VariantUpdates = [row with { Sku = Long(161) }] });
        Assert.Equal(422, sku.Error?.Status);
        Assert.StartsWith("Stok kodu en fazla 160 karakter olabilir; bu kod 161 karakter: ", sku.Error!.Message, StringComparison.Ordinal);
        var barcode = await UpdateAsync(seed, card, Save(seed) with { VariantsToCreate = [NewRow(seed, "L") with { Barcode = Long(200) }] });
        Assert.StartsWith("Barkod en fazla 160 karakter olabilir; bu kod 200 karakter: ", barcode.Error?.Message, StringComparison.Ordinal);
        await using (var db = fixture.CreateContext())
        {
            var created = await Service(db, fixture.TimeProvider).CreateProductAsync(seed.TenantId, new CreateProductCommand("Etek", "", seed.BrandId, seed.CategoryId, [NewRow(seed, "S") with { Sku = Long(161), ModelCode = "ETK" }], Status: "DRAFT"), CancellationToken.None);
            Assert.StartsWith("Stok kodu en fazla 160 karakter", created.Error?.Message, StringComparison.Ordinal);
        }

        var longest = await UpdateAsync(seed, card, Save(seed) with { VariantUpdates = [row with { Sku = Long(160), Barcode = Long(160) }] });
        Assert.True(longest.Succeeded, longest.Error?.Message);
    }

    // L20-07: an order that takes a variant between the delete's check and its transaction keeps the variant and its link.
    [PostgreSqlFact]
    public async Task AVariantAnOrderTookMeanwhile_IsNotDeleted()
    {
        var seed = await SeedAsync();
        var card = await CreateAsync(seed, "ACTIVE", "M", "L");
        var deleted = card.Variants.Single(x => x.Sku == $"{seed.Code}-M");
        var order = new WhenTheTransactionStarts(async () =>
        {
            await using var db = fixture.CreateContext();
            var item = await db.InventoryItems.SingleAsync(x => x.TenantId == seed.TenantId && x.VariantId == deleted.Id);
            db.StockReservations.Add(new StockReservation { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, InventoryItemId = item.Id, SourceType = "ORDER_LINE", SourceId = Guid.NewGuid().ToString("N"), Quantity = 1m });
            await db.SaveChangesAsync();
        });

        var refused = await UpdateAsync(seed, card, Save(seed) with { VariantIdsToDelete = [deleted.Id] }, order);

        Assert.True(order.Ran);
        Assert.Equal((409, "VARIANT_DELETE_BLOCKED"), (refused.Error?.Status, refused.Error?.Code));
        await using var check = fixture.CreateContext();
        Assert.True(await check.ProductVariants.AnyAsync(x => x.Id == deleted.Id));
        Assert.Equal(card.Version, (await check.Products.AsNoTracking().SingleAsync(x => x.Id == card.Id)).Version);
    }

    private sealed class WhenTheTransactionStarts(Func<Task> meanwhile) : DbTransactionInterceptor
    {
        public bool Ran { get; private set; }

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result, CancellationToken cancellationToken = default)
        {
            if (!Ran) { Ran = true; await meanwhile(); }
            return result;
        }
    }
}
