using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The order the editor's rows were dragged into is stored and read back (L41-3, L100-T; owner, 24 Dec 2026).
[Collection("postgres-integration")]
public sealed class SavedVariantOrderPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly string[] Sizes = ["2XL", "L", "XL"];

    [PostgreSqlFact]
    public async Task TheEditorsRowOrder_IsReadBack_FromItsCreateAndEverySave()
    {
        var tenantId = await TenantAsync();
        await using var db = fixture.CreateContext();
        var service = CatalogServiceGraph.Create(db, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider, new MemoryCache(new MemoryCacheOptions()));
        var code = $"SO{Guid.NewGuid():N}"[..10].ToUpperInvariant();

        // A new product keeps the order of its rows.
        var created = await service.CreateProductAsync(tenantId, new CreateProductCommand("Bluz", "Açıklama", null, null,
            [.. Sizes.Select((size, index) => new CreateVariantCommand($"{code}-{size}", $"{code}{index}", code, new Dictionary<string, string> { ["Renk"] = "Mavi", ["Beden"] = size }, DefaultListPrice: 100m, DefaultSalePrice: 100m))], Status: "DRAFT", VatRate: 10m, VatInclusion: "INCLUDED"), CancellationToken.None);
        Assert.True(created.Succeeded, created.Error?.Message);
        Assert.Equal(Sizes, Shown(created.Value!));

        // XL dragged to the top and saved.
        var product = created.Value!;
        string[] dragged = ["XL", "2XL", "L"];
        var saved = await SaveAsync(service, tenantId, product, dragged);
        Assert.Equal(dragged, Shown(saved));

        // Opened and saved again with nothing changed: the same order, and no variant gets a new version.
        var again = await SaveAsync(service, tenantId, saved, Shown(saved)!);
        Assert.Equal(dragged, Shown(again));
        Assert.Equal(saved.Variants.ToDictionary(x => x.Id, x => x.Version), again.Variants.ToDictionary(x => x.Id, x => x.Version));

        // A variant added since (an import, a product file) has no place in it.
        db.ChangeTracker.Clear();
        db.ProductVariants.Add(NewVariant(tenantId, product.Id, code, "3XL", 0, DateTimeOffset.UtcNow.AddMinutes(5)));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var read = (await service.GetProductAsync(tenantId, product.Id, CancellationToken.None)).Value!;
        Assert.Equal(4, read.Variants.Count);
        Assert.Equal(dragged, Shown(read));
    }

    // A card the editor never saved (an import opened it) has no saved order, whatever its rows' numbers are.
    [PostgreSqlFact]
    public async Task ACardTheEditorNeverSaved_HasNone()
    {
        var tenantId = await TenantAsync();
        await using var db = fixture.CreateContext();
        var now = DateTimeOffset.UtcNow;
        var card = new Product { Id = Guid.CreateVersion7(), TenantId = tenantId, Title = "Bluz", Description = "Açıklama", Status = ProductStatus.Draft, CreatedAt = now, UpdatedAt = now, Version = 1 };
        var code = $"SN{Guid.NewGuid():N}"[..10].ToUpperInvariant();
        db.Products.Add(card);
        db.ProductVariants.AddRange(Sizes.Select((size, index) => NewVariant(tenantId, card.Id, code, size, index, now)));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var service = CatalogServiceGraph.Create(db, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider, new MemoryCache(new MemoryCacheOptions()));
        Assert.Null((await service.GetProductAsync(tenantId, card.Id, CancellationToken.None)).Value!.SavedVariantOrder);
    }

    [Fact]
    public void TwoRowsWithOneNumber_SayNoOrder()
    {
        var savedAt = new DateTimeOffset(2026, 12, 26, 9, 0, 0, TimeSpan.Zero);
        var (first, second) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        Assert.Equal([second, first], ProductEditorReadService.SavedVariantOrder([(first, 1, savedAt), (second, 0, savedAt)], savedAt));
        Assert.Null(ProductEditorReadService.SavedVariantOrder([(first, 0, savedAt), (second, 0, savedAt)], savedAt));
        Assert.Null(ProductEditorReadService.SavedVariantOrder([(first, 1, savedAt), (second, 0, savedAt)], null));
    }

    private static string[]? Shown(ProductView view) =>
        view.SavedVariantOrder?.Select(id => view.Variants.Single(variant => variant.Id == id).Sku.Split('-')[^1]).ToArray();

    private static async Task<ProductView> SaveAsync(CatalogService service, Guid tenantId, ProductView loaded, string[] sizes)
    {
        var updates = loaded.Variants.Select(variant => new UpdateVariantCommand(variant.Id, variant.Sku, variant.Barcode, variant.ModelCode, Array.IndexOf(sizes, variant.Sku.Split('-')[^1]),
            DefaultListPrice: 100m, DefaultSalePrice: 100m, LoadedVersion: variant.Version)).ToList();
        var saved = await service.UpdateProductAsync(tenantId, loaded.Id, loaded.Version,
            new UpdateProductCommand(loaded.Title, loaded.Description, null, null, VatRate: 10m, VatInclusion: "INCLUDED", VariantUpdates: updates, FamilySharedFields: [ProductFamilySharedFields.Description]), CancellationToken.None);
        Assert.True(saved.Succeeded, saved.Error?.Message);
        return saved.Value!;
    }

    private static ProductVariant NewVariant(Guid tenantId, Guid productId, string code, string size, int sortOrder, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        ProductId = productId,
        SortOrder = sortOrder,
        Sku = $"{code}-{size}",
        SkuNormalized = $"{code}-{size}",
        ModelCode = code,
        OptionSignature = $"Renk: Mavi | Beden: {size}",
        Status = ProductStatus.Draft,
        CreatedAt = now,
        UpdatedAt = now,
        Version = 1
    };

    private async Task<Guid> TenantAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"variant-order-{Guid.NewGuid():N}", DisplayName = "variant-order", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync();
        return tenant.Id;
    }
}
