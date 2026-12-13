using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A product editor opened before another change must not write its older values over the newer ones: a channel offer
// created by POST over an offer the screen did not know of (CAT-02), and a family save carrying a sibling colour
// card's row as it was loaded (CAT-03).
[Collection("postgres-integration")]
public sealed class CatalogStaleEditorWritePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>, IAsyncLifetime
{
    private static readonly System.Collections.Concurrent.ConcurrentBag<Guid> CreatedTenants = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        var tenantIds = CreatedTenants.ToArray();
        if (tenantIds.Length == 0) return;
        await using var db = fixture.CreateContext();
        await db.JobAttempts.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
    }

    // The editor loaded the offer at v1 (sale 120); meanwhile the price became 150 (v2). A POST with the stale 120 is
    // refused like a PATCH at v1, and the newer price stays. The same values posted again (a retried create) succeed.
    [PostgreSqlFact]
    public async Task OfferPost_OverAnExistingOfferWithOtherValues_IsRefused()
    {
        var tenant = NewTenant("cat-offer-post");
        var connection = NewConnection(tenant, "N11");
        var (product, variant) = NewVariant(tenant, $"C02-{Guid.NewGuid():N}"[..12]);
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant); seed.PlatformConnections.Add(connection); seed.Products.Add(product); seed.ProductVariants.Add(variant);
            await seed.SaveChangesAsync();
        }
        await using var db = fixture.CreateContext();
        var service = new InventoryService(db, new CursorCodec(new EphemeralDataProtectionProvider(), TimeProvider.System), fixture.TimeProvider, new ConfigurationBuilder().Build());
        var user = Guid.CreateVersion7();
        var loaded = await service.UpsertOfferAsync(tenant.Id, user, new(connection.Id, variant.Id, 120m, 120m, "TRY", 20m, "INCLUDED", "HALF_EVEN", 0m, "ACTIVE", "İlk fiyat"), CancellationToken.None);
        Assert.True(loaded.Succeeded, loaded.Error?.Message);
        var newer = await service.UpdateOfferAsync(tenant.Id, user, loaded.Value!.Id, loaded.Value.Version, new(150m, 150m, "TRY", 20m, "INCLUDED", "HALF_EVEN", 0m, "ACTIVE", "Hızlı fiyat"), CancellationToken.None);
        Assert.True(newer.Succeeded, newer.Error?.Message);
        Assert.Equal(2, newer.Value!.Version);

        var stalePatch = await service.UpdateOfferAsync(tenant.Id, user, loaded.Value.Id, loaded.Value.Version, new(120m, 120m, "TRY", 20m, "INCLUDED", "HALF_EVEN", 0m, "ACTIVE", "İlk ürün fiyatı"), CancellationToken.None);
        Assert.Equal(412, stalePatch.Error?.Status);

        var stalePost = await service.UpsertOfferAsync(tenant.Id, user, new(connection.Id, variant.Id, 120m, 120m, "TRY", 20m, "INCLUDED", "HALF_EVEN", 0m, "ACTIVE", "İlk ürün fiyatı", FollowsPanelPrice: true), CancellationToken.None);
        Assert.False(stalePost.Succeeded);
        Assert.Equal(409, stalePost.Error?.Status);
        Assert.Equal("CHANNEL_OFFER_EXISTS", stalePost.Error?.Code);
        db.ChangeTracker.Clear();
        var stored = await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.Id == loaded.Value.Id);
        Assert.Equal(150m, stored.SalePrice);
        Assert.Equal(2, stored.Version);

        // The offer's own values posted again: no conflict, only the "Özel Fiyat" choice is stored, at the same version.
        var samePost = await service.UpsertOfferAsync(tenant.Id, user, new(connection.Id, variant.Id, 150m, 150m, "TRY", 20m, "INCLUDED", "HALF_EVEN", 0m, "ACTIVE", "Tekrar", FollowsPanelPrice: false), CancellationToken.None);
        Assert.True(samePost.Succeeded, samePost.Error?.Message);
        db.ChangeTracker.Clear();
        stored = await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.Id == loaded.Value.Id);
        Assert.Equal((150m, 2L, (bool?)false), (stored.SalePrice, stored.Version, stored.FollowsPanelPrice));
    }

    // An editor opened the Mavi card (its family carries the Bordo card's row). Meanwhile the Bordo card was saved in
    // another editor (price 100 -> 250, barcode changed). The stale Mavi editor sends Bordo's row as it loaded it, with
    // the version it loaded: the save is refused and Bordo keeps its newer values. A row sent unchanged is no conflict.
    [PostgreSqlFact]
    public async Task FamilySave_WithASiblingRowLoadedBeforeItChanged_IsRefused()
    {
        var tenant = NewTenant("cat-family-save");
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            await seed.SaveChangesAsync();
        }
        await using var db = fixture.CreateContext();
        var service = CatalogServiceGraph.Create(db, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider, new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()));
        var modelCode = $"AC{Guid.NewGuid():N}"[..10].ToUpperInvariant();
        static Dictionary<string, string> Options(string color, string size) => new() { ["Renk"] = color, ["Beden"] = size };
        var mavi = await service.CreateProductAsync(tenant.Id, new CreateProductCommand("Bluz Mavi", "Açıklama", null, null, [new CreateVariantCommand($"{modelCode}-M-L", $"{modelCode}M1", modelCode, Options("Mavi", "L"), DefaultListPrice: 100m, DefaultSalePrice: 100m)], VatRate: 10m, VatInclusion: "INCLUDED"), CancellationToken.None);
        Assert.True(mavi.Succeeded, mavi.Error?.Message);
        var now = DateTimeOffset.UtcNow;
        // A draft like the Mavi card (created without a status): the saves below check the row versions, not the required fields.
        var bordoProduct = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "Bluz Bordo", Description = "Açıklama", Status = ProductStatus.Draft, VatRate = 10m, VatInclusion = "INCLUDED", CreatedAt = now, UpdatedAt = now };
        db.Products.Add(bordoProduct);
        db.ProductVariants.Add(new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = bordoProduct.Id, Sku = $"{modelCode}-B-L", SkuNormalized = $"{modelCode}-B-L", Barcode = $"{modelCode}B1", BarcodeNormalized = $"{modelCode}B1", ModelCode = modelCode, OptionSignature = "Renk: Bordo | Beden: L", DefaultListPrice = 100m, DefaultSalePrice = 100m, Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var maviVariant = await db.ProductVariants.AsNoTracking().SingleAsync(x => x.ProductId == mavi.Value!.Id);
        var bordoVariant = await db.ProductVariants.AsNoTracking().SingleAsync(x => x.ProductId == bordoProduct.Id);
        var maviLoadedVersion = (await db.Products.AsNoTracking().SingleAsync(x => x.Id == mavi.Value!.Id)).Version;
        var bordoLoadedVersion = (await db.Products.AsNoTracking().SingleAsync(x => x.Id == bordoProduct.Id)).Version;
        UpdateVariantCommand Row(ProductVariant variant, string? barcode, decimal price, int sort) => new(variant.Id, variant.Sku, barcode, modelCode, sort, DefaultListPrice: price, DefaultSalePrice: price, LoadedVersion: variant.Version);

        // Another editor on the Bordo card: price 250, barcode changed.
        var bordoSave = await service.UpdateProductAsync(tenant.Id, bordoProduct.Id, bordoLoadedVersion, new UpdateProductCommand("Bluz Bordo", "Açıklama", null, null,
            VariantUpdates: [Row(bordoVariant, $"{modelCode}B2", 250m, 0), Row(maviVariant, maviVariant.Barcode, 100m, 1)]), CancellationToken.None);
        Assert.True(bordoSave.Succeeded, bordoSave.Error?.Message);
        db.ChangeTracker.Clear();
        Assert.Equal(maviLoadedVersion, (await db.Products.AsNoTracking().SingleAsync(x => x.Id == mavi.Value!.Id)).Version);

        // The stale Mavi editor saves (changes only Mavi's price) with the Bordo row as it loaded it.
        var staleMaviSave = await service.UpdateProductAsync(tenant.Id, mavi.Value!.Id, maviLoadedVersion, new UpdateProductCommand("Bluz Mavi", "Açıklama", null, null,
            VariantUpdates: [Row(maviVariant, maviVariant.Barcode, 110m, 0), Row(bordoVariant, bordoVariant.Barcode, 100m, 1)]), CancellationToken.None);
        Assert.False(staleMaviSave.Succeeded);
        Assert.Equal(409, staleMaviSave.Error?.Status);
        Assert.Equal("VARIANT_CHANGED", staleMaviSave.Error?.Code);
        db.ChangeTracker.Clear();
        var bordoNow = await db.ProductVariants.AsNoTracking().SingleAsync(x => x.Id == bordoVariant.Id);
        Assert.Equal((250m, $"{modelCode}B2"), (bordoNow.DefaultSalePrice, bordoNow.Barcode));
        Assert.Equal(100m, (await db.ProductVariants.AsNoTracking().SingleAsync(x => x.Id == maviVariant.Id)).DefaultSalePrice);

        // A Mavi editor opened after that save (the Bordo save moved Mavi's row in the colour order, a new version) whose
        // Bordo row still carries the older loaded version but already the newer values: nothing to change on Bordo, so
        // Mavi's price is saved.
        var maviReloaded = await db.ProductVariants.AsNoTracking().SingleAsync(x => x.Id == maviVariant.Id);
        var current = await service.UpdateProductAsync(tenant.Id, mavi.Value!.Id, maviLoadedVersion, new UpdateProductCommand("Bluz Mavi", "Açıklama", null, null,
            VariantUpdates: [Row(maviReloaded, maviVariant.Barcode, 110m, 1), Row(bordoVariant, $"{modelCode}B2", 250m, 0)]), CancellationToken.None);
        Assert.True(current.Succeeded, current.Error?.Message);
        db.ChangeTracker.Clear();
        Assert.Equal(110m, (await db.ProductVariants.AsNoTracking().SingleAsync(x => x.Id == maviVariant.Id)).DefaultSalePrice);
    }

    // WEB-SAYFALAR-2: the editor read the family (FamilyVersions); meanwhile the Bordo card's description changed. A save
    // whose shared description would overwrite it is refused (FAMILY_CHANGED) and no card changes; a save that leaves
    // Bordo as it is goes through; and with the versions the save answers with, the next save goes through too.
    [PostgreSqlFact]
    public async Task FamilySharedFields_OverASiblingChangedSinceItWasRead_AreRefused()
    {
        var tenant = NewTenant("cat-family-versions");
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            await seed.SaveChangesAsync();
        }
        await using var db = fixture.CreateContext();
        var service = CatalogServiceGraph.Create(db, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider, new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()));
        var modelCode = $"FV{Guid.NewGuid():N}"[..10].ToUpperInvariant();
        var mavi = await service.CreateProductAsync(tenant.Id, new CreateProductCommand("Bluz Mavi", "Açıklama", null, null, [new CreateVariantCommand($"{modelCode}-M-L", $"{modelCode}M1", modelCode, new Dictionary<string, string> { ["Renk"] = "Mavi", ["Beden"] = "L" }, DefaultListPrice: 100m, DefaultSalePrice: 100m)], VatRate: 10m, VatInclusion: "INCLUDED"), CancellationToken.None);
        Assert.True(mavi.Succeeded, mavi.Error?.Message);
        var maviId = mavi.Value!.Id;
        var now = DateTimeOffset.UtcNow;
        var bordo = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "Bluz Bordo", Description = "Açıklama", Status = ProductStatus.Draft, VatRate = 10m, VatInclusion = "INCLUDED", CreatedAt = now, UpdatedAt = now };
        db.Products.Add(bordo);
        db.ProductVariants.Add(new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = bordo.Id, Sku = $"{modelCode}-B-L", SkuNormalized = $"{modelCode}-B-L", Barcode = $"{modelCode}B1", BarcodeNormalized = $"{modelCode}B1", ModelCode = modelCode, OptionSignature = "Renk: Bordo | Beden: L", DefaultListPrice = 100m, DefaultSalePrice = 100m, Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var read = (await service.GetProductAsync(tenant.Id, maviId, CancellationToken.None)).Value!;
        Assert.Equal(new[] { maviId, bordo.Id }.Order(), read.FamilyVersions!.Keys.Order());
        string[] shared = [ProductFamilySharedFields.Description];
        UpdateProductCommand Save(string description, IReadOnlyDictionary<Guid, long> versions) =>
            new("Bluz Mavi", description, null, null, FamilySharedFields: shared, LoadedFamilyVersions: versions);

        // Another save changes the Bordo card meanwhile: its description is the model's (KATALOG-14 D5), so that save wrote
        // the model and bumped the card's version.
        await db.Products.Where(x => x.Id == bordo.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Version, x => x.Version + 1));
        await db.ProductModels.Where(x => db.Products.Any(card => card.Id == bordo.Id && card.FamilyId == x.Id)).ExecuteUpdateAsync(set => set.SetProperty(x => x.Description, "Başka açıklama"));

        var stale = await service.UpdateProductAsync(tenant.Id, maviId, read.Version, Save("Benim açıklamam", read.FamilyVersions!), CancellationToken.None);
        Assert.Equal((409, ProductEditorRules.FamilyChangedCode), (stale.Error?.Status, stale.Error?.Code));
        db.ChangeTracker.Clear();
        Assert.Equal("Başka açıklama", (await EffectiveCatalog.Products(db).SingleAsync(x => x.Id == bordo.Id)).Description);
        var maviRow = await db.Products.AsNoTracking().SingleAsync(x => x.Id == maviId);
        var maviShown = await EffectiveCatalog.Products(db).SingleAsync(x => x.Id == maviId);
        Assert.Equal(("Başka açıklama", read.Version), (maviShown.Description, maviRow.Version));

        // The same stale versions, but Bordo already holds the value: nothing of it would change, the save goes through.
        var unchanged = await service.UpdateProductAsync(tenant.Id, maviId, read.Version, Save("Başka açıklama", read.FamilyVersions!), CancellationToken.None);
        Assert.True(unchanged.Succeeded, unchanged.Error?.Message);

        // The answer carries the new versions: the next save with them is not refused.
        var next = await service.UpdateProductAsync(tenant.Id, maviId, unchanged.Value!.Version, Save("Yeni açıklama", unchanged.Value.FamilyVersions!), CancellationToken.None);
        Assert.True(next.Succeeded, next.Error?.Message);
        db.ChangeTracker.Clear();
        Assert.Equal("Yeni açıklama", (await EffectiveCatalog.Products(db).SingleAsync(x => x.Id == bordo.Id)).Description);

        // A card that joined the model after the editor read it is absent from the versions: the editor never saw it, so a
        // save that would change it is refused alike; one that leaves it as it is goes through.
        var current = (await service.GetProductAsync(tenant.Id, maviId, CancellationToken.None)).Value!;
        var withoutBordo = current.FamilyVersions!.Where(x => x.Key != bordo.Id).ToDictionary(x => x.Key, x => x.Value);
        var joined = await service.UpdateProductAsync(tenant.Id, maviId, current.Version, Save("Sonraki açıklama", withoutBordo), CancellationToken.None);
        Assert.Equal((409, ProductEditorRules.FamilyChangedCode), (joined.Error?.Status, joined.Error?.Code));
        db.ChangeTracker.Clear();
        Assert.Equal("Yeni açıklama", (await EffectiveCatalog.Products(db).SingleAsync(x => x.Id == bordo.Id)).Description);
        var untouched = await service.UpdateProductAsync(tenant.Id, maviId, current.Version, Save("Yeni açıklama", withoutBordo), CancellationToken.None);
        Assert.True(untouched.Succeeded, untouched.Error?.Message);
    }

    // Review (30 Nov 2026) of KATALOG-14 D5 step C, the reviewer's interleaving: A opens Mavi (warranty 24); B's save of
    // Bordo gives the model warranty 6; A changes only the description and saves the form as the panel does (every shared
    // field, the warranty it loaded, the family versions it read). A's save is refused (FAMILY_CHANGED), not written: B's 6
    // stays. A reopens the form (now showing 6) and saves the description; the 6 still stands.
    [PostgreSqlFact]
    public async Task AnEditorSaveOverAWarrantyAnotherSaveChangedMeanwhile_IsRefused_AndTheNewerWarrantyStays()
    {
        var tenant = NewTenant("cat-family-warranty");
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            await seed.SaveChangesAsync();
        }
        await using var db = fixture.CreateContext();
        var service = CatalogServiceGraph.Create(db, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider, new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()));
        var modelCode = $"FW{Guid.NewGuid():N}"[..10].ToUpperInvariant();
        var mavi = await service.CreateProductAsync(tenant.Id, new CreateProductCommand("Bluz Mavi", "Açıklama", null, null, [new CreateVariantCommand($"{modelCode}-M-L", $"{modelCode}M1", modelCode, new Dictionary<string, string> { ["Renk"] = "Mavi", ["Beden"] = "L" }, DefaultListPrice: 100m, DefaultSalePrice: 100m)], VatRate: 10m, VatInclusion: "INCLUDED"), CancellationToken.None);
        Assert.True(mavi.Succeeded, mavi.Error?.Message);
        var maviId = mavi.Value!.Id;
        var now = DateTimeOffset.UtcNow;
        var bordo = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "Bluz Bordo", Description = "Açıklama", Status = ProductStatus.Draft, VatRate = 10m, VatInclusion = "INCLUDED", CreatedAt = now, UpdatedAt = now };
        db.Products.Add(bordo);
        db.ProductVariants.Add(new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = bordo.Id, Sku = $"{modelCode}-B-L", SkuNormalized = $"{modelCode}-B-L", Barcode = $"{modelCode}B1", BarcodeNormalized = $"{modelCode}B1", ModelCode = modelCode, OptionSignature = "Renk: Bordo | Beden: L", DefaultListPrice = 100m, DefaultSalePrice = 100m, Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await db.ProductModels.Where(x => db.Products.Any(card => card.Id == maviId && card.FamilyId == x.Id)).ExecuteUpdateAsync(set => set.SetProperty(x => x.WarrantyMonths, 24));

        // A opens Mavi.
        var read = (await service.GetProductAsync(tenant.Id, maviId, CancellationToken.None)).Value!;
        Assert.Equal(24, read.WarrantyMonths);
        UpdateProductCommand Form(string description, ProductView loaded) =>
            new("Bluz Mavi", description, null, null, WarrantyMonths: loaded.WarrantyMonths, FamilySharedFields: [.. ProductFamilySharedFields.All], LoadedFamilyVersions: loaded.FamilyVersions);

        // B saves Bordo with warranty 6 (a writer giving the model the value through Bordo, Bordo's version bumped).
        var bordoRow = await db.Products.SingleAsync(x => x.Id == bordo.Id);
        db.GiveModelWarranty(bordoRow, 6);
        bordoRow.Version++;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Assert.Equal(6, (await EffectiveCatalog.Products(db).SingleAsync(x => x.Id == maviId)).WarrantyMonths);

        // A changes only the description: refused, nothing written, B's 6 stays.
        var stale = await service.UpdateProductAsync(tenant.Id, maviId, read.Version, Form("Benim açıklamam", read), CancellationToken.None);
        Assert.Equal((409, ProductEditorRules.FamilyChangedCode), (stale.Error?.Status, stale.Error?.Code));
        db.ChangeTracker.Clear();
        var shown = await EffectiveCatalog.Products(db).SingleAsync(x => x.Id == maviId);
        Assert.Equal(("Açıklama", (int?)6), (shown.Description, shown.WarrantyMonths));

        // A reopens the form and saves the description again: the warranty it now shows (6) is kept.
        var reread = (await service.GetProductAsync(tenant.Id, maviId, CancellationToken.None)).Value!;
        var saved = await service.UpdateProductAsync(tenant.Id, maviId, reread.Version, Form("Benim açıklamam", reread), CancellationToken.None);
        Assert.True(saved.Succeeded, saved.Error?.Message);
        db.ChangeTracker.Clear();
        shown = await EffectiveCatalog.Products(db).SingleAsync(x => x.Id == bordo.Id);
        Assert.Equal(("Benim açıklamam", (int?)6), (shown.Description, shown.WarrantyMonths));
    }

    private static Tenant NewTenant(string code)
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}", DisplayName = code, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow, Version = 1 };
        CreatedTenants.Add(tenant.Id);
        return tenant;
    }

    private static PlatformConnection NewConnection(Tenant tenant, string platformCode) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant.Id,
        PublicId = Guid.CreateVersion7(),
        PlatformCode = platformCode,
        Environment = "PRODUCTION",
        DisplayName = $"{platformCode} test",
        ExternalStoreId = $"store-{Guid.NewGuid():N}",
        Status = "ACTIVE",
        ApiVersion = "V1",
        SettingsJson = "{}"
    };

    private static (Product Product, ProductVariant Variant) NewVariant(Tenant tenant, string sku)
    {
        var now = DateTimeOffset.UtcNow;
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = $"Ürün {sku}", Description = "Test", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = sku, SkuNormalized = sku.ToUpperInvariant(), Barcode = sku + "B", BarcodeNormalized = (sku + "B").ToUpperInvariant(), ModelCode = "TEST-1", OptionSignature = sku, CreatedAt = now, UpdatedAt = now };
        return (product, variant);
    }
}
