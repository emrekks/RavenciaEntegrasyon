using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Toplu Değer Ata fills empty values only (owner, 17 Dec 2026): a field that already holds a value is left unless the request
// carries Overwrite, whichever client sent it; the overwrite preview counts the models the run would write over.
public sealed partial class PostgreSqlTenantIsolationTests
{
    private sealed record FillWorld(Tenant Tenant, Brand Brand, Brand OtherBrand, Category Category, Product[] Filled, Product[] Empty, string FilledCode, string EmptyCode);

    // Two models of two colour cards each (two sizes a colour): "Filled" holds every model field, "Empty" holds none.
    private async Task<FillWorld> SeedFillWorldAsync(AppDbContext db, string code, bool mixedDesi = false)
    {
        var tenant = NewTenant(code);
        var brand = new Brand { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Name = "Ravencia", NormalizedName = "RAVENCIA", IsActive = true, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };
        var otherBrand = new Brand { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Name = "Lavian", NormalizedName = "LAVIAN", IsActive = true, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };
        var category = new Category { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Name = "Bluz", NormalizedName = "BLUZ", Path = "Bluz", IsLeaf = true, IsActive = true, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };
        var filledCode = $"FIL{Guid.NewGuid():N}"[..10];
        var emptyCode = $"EMP{Guid.NewGuid():N}"[..10];
        var products = new List<Product>();
        var variants = new List<ProductVariant>();
        Product Card(string title, string modelCode, bool filled, decimal? desi)
        {
            var card = new Product
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                Title = title,
                Status = ProductStatus.Active,
                CreatedAt = fixture.Now,
                UpdatedAt = fixture.Now,
                Version = 1,
                Description = filled ? "<p>Eski açıklama</p>" : "<p>&nbsp;</p>",
                BrandId = filled ? brand.Id : null,
                CategoryId = filled ? category.Id : null,
                VatRate = filled ? 0m : null,
                VatInclusion = filled ? "EXCLUDED" : null,
                WarrantyMonths = filled ? 0 : null,
                DeliveryDays = filled ? 3 : null
            };
            products.Add(card);
            for (var index = 0; index < 2; index++)
            {
                var sku = $"{modelCode}-{title}-{index}-{Guid.NewGuid():N}";
                variants.Add(new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = card.Id, SortOrder = index, Sku = sku, SkuNormalized = sku.ToUpperInvariant(), ModelCode = modelCode, OptionSignature = $"Renk={title}|Beden={index}", Desi = mixedDesi && title == "Beyaz" && index == 0 ? 3m : desi, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 });
            }
            return card;
        }
        var filled = new[] { Card("Siyah", filledCode, true, 2m), Card("Kirmizi", filledCode, true, 2m) };
        var empty = new[] { Card("Beyaz", emptyCode, false, 0m), Card("Mavi", emptyCode, false, null) };
        db.Tenants.Add(tenant);
        db.Brands.AddRange(brand, otherBrand);
        db.Categories.Add(category);
        db.Products.AddRange(products);
        db.ProductVariants.AddRange(variants);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return new(tenant, brand, otherBrand, category, filled, empty, filledCode, emptyCode);
    }

    private static string FillValue(FillWorld world, string field) => field switch
    {
        BulkProductFields.VatRate => "20",
        BulkProductFields.VatInclusion => "INCLUDED",
        BulkProductFields.Desi => "5",
        BulkProductFields.WarrantyMonths => "24",
        BulkProductFields.DeliveryDays => "7",
        BulkProductFields.Brand => world.OtherBrand.Id.ToString("D"),
        BulkProductFields.Category => world.Category.Id.ToString("D"),
        BulkProductFields.Description => "<p>Yeni açıklama</p>",
        _ => throw new InvalidOperationException(field)
    };

    [PostgreSqlTheory]
    [InlineData(BulkProductFields.VatRate)]
    [InlineData(BulkProductFields.VatInclusion)]
    [InlineData(BulkProductFields.WarrantyMonths)]
    [InlineData(BulkProductFields.DeliveryDays)]
    [InlineData(BulkProductFields.Brand)]
    [InlineData(BulkProductFields.Description)]
    [InlineData(BulkProductFields.Desi)]
    public async Task BulkField_WithoutOverwriteFillsTheEmptyModelAndLeavesTheFilledOne(string field)
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var world = await SeedFillWorldAsync(db, $"bulk-fill-{field}");
        var service = CatalogServiceGraph.Create(db, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider, new MemoryCache(new MemoryCacheOptions()));
        var filledBefore = new[] { await BulkFieldStateAsync(db, world.Filled[0].Id), await BulkFieldStateAsync(db, world.Filled[1].Id) };

        // A request without the flag is the fill-empty run (the default is false).
        var command = new BulkProductFieldCommand([world.Filled[0].Id, world.Empty[0].Id], field, FillValue(world, field));
        Assert.False(command.Overwrite);
        var result = await service.BulkSetFieldAsync(world.Tenant.Id, command, CancellationToken.None, Guid.CreateVersion7(), "bulk-fill-empty");
        Assert.True(result.Succeeded, result.Error?.Message);
        Assert.Empty(result.Value!.Failures);
        Assert.Equal(2, result.Value.UpdatedCount);
        Assert.Equal(1, result.Value.LeftFilledModels);
        Assert.Equal(0, result.Value.OverwrittenModels);
        // The held cards are neither written nor called "already this value".
        Assert.Equal(0, result.Value.UnchangedCount);
        db.ChangeTracker.Clear();

        Assert.Equal(filledBefore[0], await BulkFieldStateAsync(db, world.Filled[0].Id));
        Assert.Equal(filledBefore[1], await BulkFieldStateAsync(db, world.Filled[1].Id));
        foreach (var card in world.Empty)
        {
            var state = await BulkFieldStateAsync(db, card.Id);
            switch (field)
            {
                case BulkProductFields.VatRate: Assert.Equal(20m, state.VatRate); break;
                case BulkProductFields.VatInclusion: Assert.Equal("INCLUDED", state.VatInclusion); break;
                case BulkProductFields.WarrantyMonths: Assert.Equal(24, state.WarrantyMonths); break;
                case BulkProductFields.DeliveryDays: Assert.Equal(7, state.DeliveryDays); break;
                case BulkProductFields.Brand: Assert.Equal(world.OtherBrand.Id, state.BrandId); break;
                case BulkProductFields.Description: Assert.Equal("<p>Yeni açıklama</p>", state.Description); break;
                case BulkProductFields.Desi: Assert.Equal("5|5", state.Desis); break;
            }
        }
        // Only the model that changed is logged.
        Assert.Equal(2, await db.AuditLogs.AsNoTracking().CountAsync(x => x.TenantId == world.Tenant.Id && x.Action == "PRODUCT_BULK_FIELD_SET"));
        Assert.DoesNotContain(await db.AuditLogs.AsNoTracking().Where(x => x.TenantId == world.Tenant.Id).Select(x => x.Reason).ToListAsync(), reason => reason!.Contains("üzerine yazıldı"));
    }

    [PostgreSqlTheory]
    [InlineData(BulkProductFields.VatRate)]
    [InlineData(BulkProductFields.WarrantyMonths)]
    [InlineData(BulkProductFields.DeliveryDays)]
    [InlineData(BulkProductFields.Description)]
    [InlineData(BulkProductFields.Desi)]
    public async Task BulkField_WithOverwriteWritesOverTheHeldValueAndSaysSo(string field)
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var world = await SeedFillWorldAsync(db, $"bulk-overwrite-{field}");
        var service = CatalogServiceGraph.Create(db, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider, new MemoryCache(new MemoryCacheOptions()));

        var result = await service.BulkSetFieldAsync(world.Tenant.Id, new BulkProductFieldCommand([world.Filled[0].Id, world.Empty[0].Id], field, FillValue(world, field), Overwrite: true), CancellationToken.None, Guid.CreateVersion7(), "bulk-overwrite");
        Assert.True(result.Succeeded, result.Error?.Message);
        Assert.Equal(4, result.Value!.UpdatedCount);
        Assert.Equal(0, result.Value.LeftFilledModels);
        Assert.Equal(1, result.Value.OverwrittenModels);
        db.ChangeTracker.Clear();
        foreach (var card in world.Filled.Concat(world.Empty))
        {
            var state = await BulkFieldStateAsync(db, card.Id);
            switch (field)
            {
                case BulkProductFields.VatRate: Assert.Equal(20m, state.VatRate); break;
                case BulkProductFields.WarrantyMonths: Assert.Equal(24, state.WarrantyMonths); break;
                case BulkProductFields.DeliveryDays: Assert.Equal(7, state.DeliveryDays); break;
                case BulkProductFields.Description: Assert.Equal("<p>Yeni açıklama</p>", state.Description); break;
                case BulkProductFields.Desi: Assert.Equal("5|5", state.Desis); break;
            }
        }
        // The log names the cards whose held value was written over.
        var reasons = await db.AuditLogs.AsNoTracking().Where(x => x.TenantId == world.Tenant.Id && x.Action == "PRODUCT_BULK_FIELD_SET").Select(x => x.Reason).ToListAsync();
        Assert.Equal(4, reasons.Count);
        Assert.Equal(2, reasons.Count(reason => reason!.StartsWith("Toplu Değer Ata (üzerine yazıldı): ", StringComparison.Ordinal)));
        Assert.Equal(2, reasons.Count(reason => reason!.StartsWith("Toplu Değer Ata: ", StringComparison.Ordinal)));
    }

    // Satış Durumu and Güvenlik Stoğu always hold a value, so they are set whatever the flag says.
    [PostgreSqlFact]
    public async Task BulkField_StatusAndSafetyStockAreSetWithoutTheFlag()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var world = await SeedFillWorldAsync(db, "bulk-fill-status");
        var service = CatalogServiceGraph.Create(db, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider, new MemoryCache(new MemoryCacheOptions()));
        Assert.False(BulkProductFields.HasEmptyState(BulkProductFields.Status));
        Assert.False(BulkProductFields.HasEmptyState(BulkProductFields.SafetyStock));
        var result = await service.BulkSetFieldAsync(world.Tenant.Id, new BulkProductFieldCommand([world.Filled[0].Id], BulkProductFields.Status, "ARCHIVED"), CancellationToken.None);
        Assert.True(result.Succeeded, result.Error?.Message);
        Assert.Equal(2, result.Value!.UpdatedCount);
        Assert.Equal(0, result.Value.LeftFilledModels);
        db.ChangeTracker.Clear();
        Assert.Equal(ProductStatus.Archived, (await BulkFieldStateAsync(db, world.Filled[1].Id)).Status);

        // The safety stock sits on the marketplace offers: one that holds a value already is set as well, without the flag.
        var connection = NewQuestionConnection(world.Tenant);
        db.PlatformConnections.Add(connection);
        var variants = await db.ProductVariants.AsNoTracking().Where(x => x.ProductId == world.Filled[0].Id).OrderBy(x => x.SortOrder).Select(x => x.Id).ToListAsync();
        foreach (var (variantId, index) in variants.Select((id, index) => (id, index)))
            db.ChannelOffers.Add(new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = world.Tenant.Id, ConnectionId = connection.Id, VariantId = variantId, SalePrice = 100m, ListPrice = 100m, Currency = "TRY", VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE", SafetyStock = index * 3, Version = 1 });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var safety = await service.BulkSetFieldAsync(world.Tenant.Id, new BulkProductFieldCommand([world.Filled[0].Id], BulkProductFields.SafetyStock, "5"), CancellationToken.None);
        Assert.True(safety.Succeeded, safety.Error?.Message);
        Assert.Equal(0, safety.Value!.LeftFilledModels);
        Assert.Equal([5, 5], await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == world.Tenant.Id).Select(x => x.SafetyStock).ToListAsync());
    }

    // The same value is no overwrite: a model already holding it is "already this value", not left and not overwritten.
    [PostgreSqlFact]
    public async Task BulkField_AModelAlreadyHoldingTheValueIsNeitherLeftNorOverwritten()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var world = await SeedFillWorldAsync(db, "bulk-fill-same");
        var service = CatalogServiceGraph.Create(db, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider, new MemoryCache(new MemoryCacheOptions()));
        foreach (var overwrite in new[] { false, true })
        {
            var result = await service.BulkSetFieldAsync(world.Tenant.Id, new BulkProductFieldCommand([world.Filled[0].Id], BulkProductFields.DeliveryDays, "3", overwrite), CancellationToken.None);
            Assert.True(result.Succeeded, result.Error?.Message);
            Assert.Equal(0, result.Value!.UpdatedCount);
            Assert.Equal(2, result.Value.UnchangedCount);
            Assert.Equal(0, result.Value.LeftFilledModels);
            Assert.Equal(0, result.Value.OverwrittenModels);
            db.ChangeTracker.Clear();
        }
    }

    [PostgreSqlFact]
    public async Task BulkFieldPreview_CountsTheModelsARunWouldWriteOver()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var world = await SeedFillWorldAsync(db, "bulk-preview");
        var preview = new ProductBulkFieldPreviewService(db);
        var both = new[] { world.Filled[0].Id, world.Filled[1].Id, world.Empty[0].Id };

        async Task<BulkProductFieldPreview> Count(string field, string? value, IReadOnlyList<Guid>? ids = null)
        {
            var answer = await preview.PreviewAsync(world.Tenant.Id, new BulkProductFieldPreviewCommand(ids ?? both, field, value), CancellationToken.None);
            Assert.True(answer.Succeeded, answer.Error?.Message);
            return answer.Value!;
        }

        // Two colours of one model count once.
        Assert.Equal(new(2, 1, 1), await Count(BulkProductFields.WarrantyMonths, "24"));
        Assert.Equal(new(2, 1, 1), await Count(BulkProductFields.VatRate, "20"));
        Assert.Equal(new(2, 1, 1), await Count(BulkProductFields.Desi, "5"));
        Assert.Equal(new(2, 1, 1), await Count(BulkProductFields.Brand, world.OtherBrand.Id.ToString("D")));
        Assert.Equal(new(2, 1, 1), await Count(BulkProductFields.Description, "<p>Yeni</p>"));
        // Without a value (still being typed) or with an unreadable one, every held value counts.
        Assert.Equal(new(2, 1, 1), await Count(BulkProductFields.WarrantyMonths, null));
        Assert.Equal(new(2, 1, 1), await Count(BulkProductFields.WarrantyMonths, "abc"));
        // A model already holding the value is not overwritten by it.
        Assert.Equal(new(2, 1, 0), await Count(BulkProductFields.DeliveryDays, "3"));
        Assert.Equal(new(2, 1, 0), await Count(BulkProductFields.WarrantyMonths, "0"));
        Assert.Equal(new(1, 1, 0), await Count(BulkProductFields.WarrantyMonths, "24", [world.Empty[1].Id]));
        // A field with no empty state has nothing to overwrite.
        Assert.Equal(new(2, 0, 0), await Count(BulkProductFields.Status, "ARCHIVED"));
        Assert.Equal(new(2, 0, 0), await Count(BulkProductFields.SafetyStock, "2"));

        // Read only: nothing was written.
        Assert.False(await db.AuditLogs.AsNoTracking().AnyAsync(x => x.TenantId == world.Tenant.Id));
        db.ChangeTracker.Clear();
        Assert.Equal(0, (await BulkFieldStateAsync(db, world.Filled[0].Id)).WarrantyMonths);

        Assert.Equal("VALIDATION_FAILED", (await preview.PreviewAsync(world.Tenant.Id, new(both, "title", "x"), CancellationToken.None)).Error?.Code);
        Assert.Equal("BULK_PRODUCT_LIMIT", (await preview.PreviewAsync(world.Tenant.Id, new([], "desi", "1"), CancellationToken.None)).Error?.Code);
        Assert.Equal("BULK_PRODUCT_NOT_FOUND", (await preview.PreviewAsync(Guid.CreateVersion7(), new(both, "desi", "1"), CancellationToken.None)).Error?.Code);
    }

    // The desi is the model's one value: a model with a variant that holds another desi is left whole by a fill-only run (writing
    // its empty variant would move the model's desi and mirror it over the held one); an overwrite sets it everywhere.
    [PostgreSqlFact]
    public async Task BulkField_AModelWithAHeldDesiIsDecidedWhole()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var world = await SeedFillWorldAsync(db, "bulk-fill-desi-mixed", mixedDesi: true);
        var service = CatalogServiceGraph.Create(db, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider, new MemoryCache(new MemoryCacheOptions()));
        async Task<List<decimal?>> Desis() => await EffectiveCatalog.Variants(db).Where(x => x.ProductId == world.Empty[0].Id).OrderBy(x => x.SortOrder).Select(x => x.Desi).ToListAsync();
        var before = await Desis();
        Assert.Contains(3m, before);

        var preview = await new ProductBulkFieldPreviewService(db).PreviewAsync(world.Tenant.Id, new BulkProductFieldPreviewCommand([world.Empty[0].Id], BulkProductFields.Desi, "5"), CancellationToken.None);
        Assert.Equal(new(1, 0, 1), preview.Value);

        var fillOnly = await service.BulkSetFieldAsync(world.Tenant.Id, new BulkProductFieldCommand([world.Empty[0].Id], BulkProductFields.Desi, "5"), CancellationToken.None);
        Assert.True(fillOnly.Succeeded, fillOnly.Error?.Message);
        Assert.Equal(0, fillOnly.Value!.UpdatedCount);
        Assert.Equal(1, fillOnly.Value.LeftFilledModels);
        Assert.Equal(0, fillOnly.Value.OverwrittenModels);
        db.ChangeTracker.Clear();
        Assert.Equal(before, await Desis());

        var overwrite = await service.BulkSetFieldAsync(world.Tenant.Id, new BulkProductFieldCommand([world.Empty[0].Id], BulkProductFields.Desi, "5", Overwrite: true), CancellationToken.None);
        Assert.True(overwrite.Succeeded, overwrite.Error?.Message);
        Assert.Equal(1, overwrite.Value!.OverwrittenModels);
        Assert.Equal(0, overwrite.Value.LeftFilledModels);
        db.ChangeTracker.Clear();
        Assert.Equal(new decimal?[] { 5m, 5m }, await Desis());
    }

    // The log row's overwrite mark leads the text: a long value (a deep category path) is cut at 512 characters, never the mark.
    [PostgreSqlFact]
    public async Task BulkField_TheOverwriteMarkOfTheLogRowSurvivesALongValue()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var world = await SeedFillWorldAsync(db, "bulk-overwrite-long");
        var path = string.Join(" > ", Enumerable.Range(0, 60).Select(index => $"Kategori{index}"));
        Assert.True(path.Length > 512);
        var deep = new Category { Id = Guid.CreateVersion7(), TenantId = world.Tenant.Id, Name = "Derin", NormalizedName = "DERIN", Path = path, IsLeaf = true, IsActive = true, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };
        db.Categories.Add(deep);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var service = CatalogServiceGraph.Create(db, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider, new MemoryCache(new MemoryCacheOptions()));

        var result = await service.BulkSetFieldAsync(world.Tenant.Id, new BulkProductFieldCommand([world.Filled[0].Id], BulkProductFields.Category, deep.Id.ToString("D"), Overwrite: true), CancellationToken.None);
        Assert.True(result.Succeeded, result.Error?.Message);
        Assert.Equal(1, result.Value!.OverwrittenModels);
        var reasons = await db.AuditLogs.AsNoTracking().Where(x => x.TenantId == world.Tenant.Id && x.Action == "PRODUCT_BULK_FIELD_SET").Select(x => x.Reason).ToListAsync();
        Assert.NotEmpty(reasons);
        Assert.All(reasons, reason =>
        {
            Assert.Equal(512, reason!.Length);
            Assert.StartsWith("Toplu Değer Ata (üzerine yazıldı): Kategori = Kategori0", reason, StringComparison.Ordinal);
        });
    }
}
