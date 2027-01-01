using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// KATALOG-4: the status a product save asks for is read in any case and an unknown one is refused, never taken as a draft.
// KATALOG-11: a status-only save that opens a model leaves a colour card missing a required field closed.
// KATALOG-5: a save that loses the version race is answered 412, not a 500.
// KATALOG-9: a new card's attribute values are checked without a query per row.
[Collection("postgres-integration")]
public sealed class CatalogServiceStatusPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private sealed record Seed(Tenant Tenant, Guid BrandId, Guid CategoryId);

    private static async Task<Seed> SeedAsync(AppDbContext db)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"status-{Guid.NewGuid():N}", DisplayName = "status", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var seed = new Seed(tenant, Guid.CreateVersion7(), Guid.CreateVersion7());
        db.Tenants.Add(tenant);
        db.Categories.Add(new Category { Id = seed.CategoryId, TenantId = tenant.Id, Name = "Bluz", NormalizedName = "BLUZ", Path = "Bluz", IsLeaf = true, IsActive = true, CreatedAt = now, UpdatedAt = now, Version = 1 });
        db.Brands.Add(new Brand { Id = seed.BrandId, TenantId = tenant.Id, Name = "Ravencia", NormalizedName = "RAVENCIA", IsActive = true, CreatedAt = now, UpdatedAt = now, Version = 1 });
        await db.SaveChangesAsync();
        return seed;
    }

    private static Product AddCard(AppDbContext db, Seed seed, string modelCode, string colour, ProductStatus status, bool withBarcode = true)
    {
        var now = DateTimeOffset.UtcNow;
        var card = new Product { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, Title = $"Kadın {colour} Bluz", Description = "Açıklama", CategoryId = seed.CategoryId, BrandId = seed.BrandId, VatRate = 10m, VatInclusion = "INCLUDED", DeliveryDays = 1, DefaultListPrice = 900m, DefaultSalePrice = 600m, Status = status, CreatedAt = now, UpdatedAt = now, Version = 1 };
        db.Products.Add(card);
        var index = 0;
        foreach (var size in new[] { "S", "M" })
        {
            var sku = $"{modelCode}-{colour}-{size}-{Guid.NewGuid():N}"[..36];
            var barcode = withBarcode ? $"869{Random.Shared.NextInt64(1_000_000_000L, 9_999_999_999L)}" : null;
            db.ProductVariants.Add(new ProductVariant { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ProductId = card.Id, Sku = sku, SkuNormalized = sku.ToUpperInvariant(), Barcode = barcode, BarcodeNormalized = barcode, ModelCode = modelCode, OptionSignature = $"Renk: {colour} | Beden: {size}", Desi = 1m, DefaultListPrice = 900m, DefaultSalePrice = 600m, Status = status, SortOrder = index++, CreatedAt = now, UpdatedAt = now, Version = 1 });
        }
        return card;
    }

    private CatalogService Service(AppDbContext db) =>
        CatalogServiceGraph.Create(db, new CursorCodec(new EphemeralDataProtectionProvider(), TimeProvider.System), new ConfigurationBuilder().Build(), fixture.TimeProvider, new MemoryCache(new MemoryCacheOptions()));

    private static UpdateProductCommand StatusOnly(ProductView shown, string status) => new(shown.Title, shown.Description, shown.BrandId, shown.CategoryId, Status: status);

    // Scan 1 Jan 2027: a card whose own link is to a hidden store, sold on an open one through its variants' links alone, left the product list.
    [PostgreSqlFact]
    public async Task ACardOfAHiddenStore_StaysInTheList_WhileAnOpenStoreSellsItsVariant()
    {
        await using var db = fixture.CreateContext();
        var seed = await SeedAsync(db);
        PlatformConnection Store(string platform, string status) => new() { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platform, Environment = "PRODUCTION", DisplayName = platform, ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = status, ApiVersion = "V1", SettingsJson = "{}" };
        var (hidden, open) = (Store("N11", "HIDDEN"), Store("SHOPIFY", "ACTIVE"));
        db.PlatformConnections.AddRange(hidden, open);
        var (sold, unsold) = (AddCard(db, seed, "HD100", "Siyah", ProductStatus.Active), AddCard(db, seed, "HD200", "Siyah", ProductStatus.Active));
        await db.SaveChangesAsync();
        foreach (var (card, store) in new[] { (sold, open), (unsold, hidden) })
        {
            db.MarketplaceProductLinks.Add(new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ConnectionId = hidden.Id, ProductId = card.Id, ExternalId = $"card-{card.Id:N}", ExternalCode = "HD", Version = 1 });
            var variantId = await db.ProductVariants.Where(x => x.ProductId == card.Id).Select(x => x.Id).FirstAsync();
            db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ConnectionId = store.Id, VariantId = variantId, ExternalId = $"variant-{card.Id:N}" });
        }
        await db.SaveChangesAsync();

        Assert.Equal([sold.Id], await CatalogQueries.VisibleProducts(db, seed.Tenant.Id).Select(x => x.Id).ToListAsync());
    }

    [PostgreSqlFact]
    public async Task AStatus_IsReadInAnyCase_AndAnUnknownOneIsRefused()
    {
        await using var db = fixture.CreateContext();
        var seed = await SeedAsync(db);
        var card = AddCard(db, seed, "ST100", "Siyah", ProductStatus.Active);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var service = Service(db);
        var shown = (await service.GetProductAsync(seed.Tenant.Id, card.Id, CancellationToken.None)).Value!;

        var unknown = await service.UpdateProductAsync(seed.Tenant.Id, card.Id, shown.Version, StatusOnly(shown, "PASSIVE"), CancellationToken.None);
        Assert.Equal(("VALIDATION_FAILED", 422), (unknown.Error!.Code, unknown.Error.Status));
        Assert.True(unknown.Error.FieldErrors!.ContainsKey("status"));

        var draft = await service.UpdateProductAsync(seed.Tenant.Id, card.Id, shown.Version, StatusOnly(shown, "draft"), CancellationToken.None);
        Assert.Equal((ProductDraftPolicy.DraftNotAllowedCode, 409), (draft.Error!.Code, draft.Error.Status));

        var lower = await service.UpdateProductAsync(seed.Tenant.Id, card.Id, shown.Version, StatusOnly(shown, "active"), CancellationToken.None);
        Assert.True(lower.Succeeded, lower.Error?.Message);
        db.ChangeTracker.Clear();
        Assert.Equal(ProductStatus.Active, (await db.Products.AsNoTracking().SingleAsync(x => x.Id == card.Id)).Status);
        Assert.All(await db.ProductVariants.AsNoTracking().Where(x => x.ProductId == card.Id).ToListAsync(), variant => Assert.Equal(ProductStatus.Active, variant.Status));

        var created = await service.CreateProductAsync(seed.Tenant.Id, new CreateProductCommand("Kadın Siyah Bluz", "Açıklama", seed.BrandId, seed.CategoryId, [new CreateVariantCommand($"YK-{Guid.NewGuid():N}"[..20], null, "YK1")], Status: "Passive"), CancellationToken.None);
        Assert.Equal(("VALIDATION_FAILED", 422), (created.Error!.Code, created.Error.Status));
    }

    // KATALOG-5: a card another save changed between this save's checks and its write is the editor's "changed
    // meanwhile" (412), not a 500; nothing of the save is written.
    [PostgreSqlFact]
    public async Task ASaveLosingTheVersionRace_IsAPreconditionFailure_NotAnError()
    {
        await using var db = fixture.CreateContext();
        var seed = await SeedAsync(db);
        var card = AddCard(db, seed, "ST300", "Siyah", ProductStatus.Active);
        await db.SaveChangesAsync();
        var service = Service(db);
        var shown = (await service.GetProductAsync(seed.Tenant.Id, card.Id, CancellationToken.None)).Value!;
        // The card stays tracked as this context read it; another save moves it on underneath.
        await using (var other = fixture.CreateContext())
        {
            await other.Products.Where(x => x.Id == card.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Version, x => x.Version + 1));
            await other.ProductModels.Where(x => other.Products.Any(p => p.Id == card.Id && p.FamilyId == x.Id)).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Description, "Başka kayıt"));
        }

        var result = await service.UpdateProductAsync(seed.Tenant.Id, card.Id, shown.Version, new UpdateProductCommand(shown.Title, "Benim açıklamam", shown.BrandId, shown.CategoryId), CancellationToken.None);
        Assert.Equal(("CONCURRENCY_CONFLICT", 412), (result.Error!.Code, result.Error.Status));
        db.ChangeTracker.Clear();
        Assert.Equal("Başka kayıt", (await EffectiveCatalog.Products(db).SingleAsync(x => x.Id == card.Id)).Description);
    }

    // KATALOG-9: the attribute values of a new card's rows are checked with the same few queries however many rows it
    // has (no query per row and value); an unknown value is still refused.
    [PostgreSqlFact]
    public async Task ANewCardsAttributeValues_AreCheckedWithoutAQueryPerRow()
    {
        await using var setup = fixture.CreateContext();
        var seed = await SeedAsync(setup);
        var fabric = new AttributeDefinition { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, Code = $"FABRIC-{Guid.NewGuid():N}", Name = "Kumaş", DataType = AttributeDataType.SingleSelect, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow, Version = 1 };
        var cotton = new AttributeValue { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, AttributeId = fabric.Id, Value = "Pamuk", NormalizedValue = "PAMUK" };
        setup.AttributeDefinitions.Add(fabric);
        setup.AttributeValues.Add(cotton);
        await setup.SaveChangesAsync();

        async Task<(int Queries, ServiceResult<ProductView> Result)> CreateAsync(int rows, Guid valueId)
        {
            var counter = new AttributeValueQueries();
            await using var db = TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")).AddInterceptors(counter).Options);
            var code = $"KV{Guid.NewGuid():N}"[..12];
            var result = await Service(db).CreateProductAsync(seed.Tenant.Id, new CreateProductCommand("Kadın Siyah Bluz", "Açıklama", seed.BrandId, seed.CategoryId,
                [.. Enumerable.Range(0, rows).Select(index => new CreateVariantCommand($"{code}-{index}", null, code, Attributes: [new ProductAttributeCommand(fabric.Id, valueId, null, null, null, 0)]))], Status: "DRAFT"), CancellationToken.None);
            return (counter.Count, result);
        }

        var two = await CreateAsync(2, cotton.Id);
        var six = await CreateAsync(6, cotton.Id);
        Assert.True(two.Result.Succeeded, two.Result.Error?.Message);
        Assert.True(six.Result.Succeeded, six.Result.Error?.Message);
        Assert.Equal(two.Queries, six.Queries);
        var unknown = await CreateAsync(2, Guid.CreateVersion7());
        Assert.Equal("ATTRIBUTE_VALUE_INVALID", unknown.Result.Error?.Code);
    }

    private sealed class AttributeValueQueries : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("catalog.attribute_values", StringComparison.Ordinal) || command.CommandText.Contains("catalog.attribute_definitions", StringComparison.Ordinal)) Count++;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    [PostgreSqlFact]
    public async Task AStatusOnlySave_OpeningAModel_LeavesAnIncompleteColourClosed()
    {
        await using var db = fixture.CreateContext();
        var seed = await SeedAsync(db);
        var siyah = AddCard(db, seed, "ST200", "Siyah", ProductStatus.Archived);
        var mavi = AddCard(db, seed, "ST200", "Mavi", ProductStatus.Archived, withBarcode: false);
        var gri = AddCard(db, seed, "ST200", "Gri", ProductStatus.Archived);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var service = Service(db);
        var shown = (await service.GetProductAsync(seed.Tenant.Id, siyah.Id, CancellationToken.None)).Value!;

        var opened = await service.UpdateProductAsync(seed.Tenant.Id, siyah.Id, shown.Version, StatusOnly(shown, "ACTIVE"), CancellationToken.None);
        Assert.True(opened.Succeeded, opened.Error?.Message);
        db.ChangeTracker.Clear();
        var statuses = await db.Products.AsNoTracking().Where(x => x.TenantId == seed.Tenant.Id).ToDictionaryAsync(x => x.Id, x => x.Status);
        Assert.Equal((ProductStatus.Active, ProductStatus.Archived, ProductStatus.Active), (statuses[siyah.Id], statuses[mavi.Id], statuses[gri.Id]));
        Assert.All(await db.ProductVariants.AsNoTracking().Where(x => x.ProductId == mavi.Id).ToListAsync(), variant => Assert.Equal(ProductStatus.Archived, variant.Status));
    }
}
