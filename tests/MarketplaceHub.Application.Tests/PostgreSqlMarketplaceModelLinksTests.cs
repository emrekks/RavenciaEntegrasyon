using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Model Kaydı Faz 2 (Shopify): a model's Shopify product is recorded from the variant links an import or match run saved,
// only when the product's variants are one model's and that model is not split over several Shopify products; card and
// variant links never change; cards without a model (KENE01) record nothing. The migration's backfill starts from the
// card-level product links, and the model fields the editor never saved are recomputed by the editor's rule.
[Collection("postgres-integration")]
public sealed class PostgreSqlMarketplaceModelLinksTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private sealed record Seed(Tenant Tenant, PlatformConnection Shopify, Guid Ravencia, Guid Lavian);

    private static Seed AddSeed(AppDbContext db)
    {
        var now = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"model-links-{Guid.NewGuid():N}", DisplayName = "model links", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var shopify = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "SHOPIFY", Environment = "PRODUCTION", DisplayName = "Shopify", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}", Version = 1 };
        var seed = new Seed(tenant, shopify, Guid.CreateVersion7(), Guid.CreateVersion7());
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(shopify);
        db.Brands.Add(new Brand { Id = seed.Ravencia, TenantId = tenant.Id, Name = "Ravencia", NormalizedName = "RAVENCIA", IsActive = true, CreatedAt = now, UpdatedAt = now, Version = 1 });
        db.Brands.Add(new Brand { Id = seed.Lavian, TenantId = tenant.Id, Name = "Lavian", NormalizedName = "LAVIAN", IsActive = true, CreatedAt = now, UpdatedAt = now, Version = 1 });
        return seed;
    }

    // A colour card with two sizes, each size linked to the Shopify variant "<prefix>-<size>".
    private static Product AddCard(AppDbContext db, Seed seed, Guid brandId, string modelCode, string colour, string title, int minute, string? shopifyVariantPrefix)
    {
        var now = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var card = new Product { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, Title = title, Description = "Model açıklaması", BrandId = brandId, VatRate = 10m, VatInclusion = "INCLUDED", DeliveryDays = 1, Status = ProductStatus.Active, CreatedAt = now.AddMinutes(minute), UpdatedAt = now, Version = 1 };
        db.Products.Add(card);
        var index = 0;
        foreach (var size in new[] { "M", "L" })
        {
            var sku = $"{modelCode}-{colour}-{size}-{Guid.NewGuid():N}"[..40];
            var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ProductId = card.Id, Sku = sku, SkuNormalized = sku.ToUpperInvariant(), ModelCode = modelCode, OptionSignature = $"Renk: {colour} | Beden: {size}", Desi = 1m, Status = ProductStatus.Active, SortOrder = index++, CreatedAt = now, UpdatedAt = now, Version = 1 };
            db.ProductVariants.Add(variant);
            if (shopifyVariantPrefix is not null)
                db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ConnectionId = seed.Shopify.Id, VariantId = variant.Id, ExternalId = $"{shopifyVariantPrefix}-{colour}-{size}", Version = 1 });
        }
        return card;
    }

    private static IReadOnlyCollection<string> Variants(string prefix, params string[] colours) => [.. colours.SelectMany(colour => new[] { $"{prefix}-{colour}-M", $"{prefix}-{colour}-L" })];

    private static Task<List<MarketplaceModelLink>> ModelLinksAsync(AppDbContext db, Seed seed) =>
        db.MarketplaceModelLinks.AsNoTracking().Where(x => x.TenantId == seed.Tenant.Id).ToListAsync();

    [PostgreSqlFact]
    public async Task AShopifyProductOfOneModel_IsRecordedAsTheModelsListing_OnlyWhenUnambiguous()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var seed = AddSeed(db);
        // MZ035YNC: two colour cards, one Shopify product.
        var siyah = AddCard(db, seed, seed.Ravencia, "MZ035YNC", "Siyah", "Kadın Siyah Bluz", 0, "gid-1");
        var mavi = AddCard(db, seed, seed.Ravencia, "MZ035YNC", "Mavi", "Kadın Mavi Bluz", 1, "gid-1");
        // KENE01: one code under two brands (from before KATALOG-14 phase D5b), the code's model and a card on a model of its
        // own; one Shopify product spans both: no model link.
        AddCard(db, seed, seed.Lavian, "KENE01", "Mavi", "Kadın Mavi Etek", 2, "gid-2");
        var keneRavencia = AddCard(db, seed, seed.Ravencia, "KENE01-ESKI", "Siyah", "Kadın Siyah Etek", 3, "gid-2");
        // MZ040: listed as one Shopify product per colour.
        AddCard(db, seed, seed.Ravencia, "MZ040", "Gri", "Kadın Gri Etek", 4, "gid-3");
        AddCard(db, seed, seed.Ravencia, "MZ040", "Bej", "Kadın Bej Etek", 5, "gid-4");
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE catalog.product_variants SET "ModelCode" = 'KENE01' WHERE "ProductId" = {keneRavencia.Id}""");
        await ProductModelLinks.ReconcileTenantAsync(db, seed.Tenant.Id, DateTimeOffset.UtcNow, CancellationToken.None);
        var variantLinksBefore = await db.MarketplaceVariantLinks.AsNoTracking().Where(x => x.TenantId == seed.Tenant.Id).OrderBy(x => x.Id).Select(x => new { x.Id, x.VariantId, x.ExternalId, x.Version }).ToListAsync();

        var now = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        await MarketplaceModelLinks.RecordAsync(db, seed.Tenant.Id, seed.Shopify.Id,
            [("7001", Variants("gid-1", "Siyah", "Mavi")), ("7002", Variants("gid-2", "Mavi", "Siyah")), ("7003", Variants("gid-3", "Gri")), ("7004", Variants("gid-4", "Bej"))],
            now, CancellationToken.None);
        var model = (await db.Products.AsNoTracking().SingleAsync(x => x.Id == siyah.Id)).FamilyId;
        Assert.Equal(model, (await db.Products.AsNoTracking().SingleAsync(x => x.Id == mavi.Id)).FamilyId);
        var link = Assert.Single(await ModelLinksAsync(db, seed));
        Assert.Equal((model, "7001", (DateTimeOffset?)now), ((Guid?)link.ModelId, link.ExternalId, link.LastSeenAt));

        // A later run that reads another product for the same model does not move the link; the same product refreshes it.
        await MarketplaceModelLinks.RecordAsync(db, seed.Tenant.Id, seed.Shopify.Id, [("7999", Variants("gid-1", "Siyah"))], now.AddHours(1), CancellationToken.None);
        await MarketplaceModelLinks.RecordAsync(db, seed.Tenant.Id, seed.Shopify.Id, [("7001", Variants("gid-1", "Siyah", "Mavi"))], now.AddHours(2), CancellationToken.None);
        link = Assert.Single(await ModelLinksAsync(db, seed));
        Assert.Equal(("7001", (DateTimeOffset?)now.AddHours(2)), (link.ExternalId, link.LastSeenAt));
        // The variant links and the absence of a card-level product link are as they were.
        Assert.Equal(variantLinksBefore, await db.MarketplaceVariantLinks.AsNoTracking().Where(x => x.TenantId == seed.Tenant.Id).OrderBy(x => x.Id).Select(x => new { x.Id, x.VariantId, x.ExternalId, x.Version }).ToListAsync());
        Assert.False(await db.MarketplaceProductLinks.AsNoTracking().AnyAsync(x => x.TenantId == seed.Tenant.Id));
        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task TheBackfill_StartsFromASingleColourProductLink_AndRunsTwiceAlike()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var seed = AddSeed(db);
        // One-colour model with its Shopify product link.
        var single = AddCard(db, seed, seed.Ravencia, "MZ060", "Siyah", "Kadın Siyah Elbise", 0, "gid-6");
        // A model with a product link on one card while another card holds Shopify variants of another product.
        var linked = AddCard(db, seed, seed.Ravencia, "MZ061", "Siyah", "Kadın Siyah Ceket", 1, "gid-7");
        AddCard(db, seed, seed.Ravencia, "MZ061", "Mavi", "Kadın Mavi Ceket", 2, "gid-8");
        // KENE01 card with a product link (a code under two brands from before KATALOG-14 phase D5b: no save puts a card of
        // another brand under a code): the code's model, the other brand's card on a model of its own.
        var kene = AddCard(db, seed, seed.Lavian, "KENE01", "Mavi", "Kadın Mavi Etek", 3, "gid-9");
        var other = AddCard(db, seed, seed.Ravencia, "KENE01-ESKI", "Siyah", "Kadın Siyah Etek", 4, null);
        foreach (var (card, external) in new[] { (single, "8001"), (linked, "8002"), (kene, "8003") })
            db.MarketplaceProductLinks.Add(new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ConnectionId = seed.Shopify.Id, ProductId = card.Id, ExternalId = external, SyncStatus = "SYNCED", Version = 1 });
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE catalog.product_variants SET "ModelCode" = 'KENE01' WHERE "ProductId" = {other.Id}""");
        await ProductModelLinks.ReconcileTenantAsync(db, seed.Tenant.Id, DateTimeOffset.UtcNow, CancellationToken.None);

        await db.Database.ExecuteSqlRawAsync(MarketplaceModelLinks_Backfill);
        await db.Database.ExecuteSqlRawAsync(MarketplaceModelLinks_Backfill);
        // The KENE01 card's model is a one-card model the backfill links like any other.
        var modelLinks = (await ModelLinksAsync(db, seed)).OrderBy(x => x.ExternalId, StringComparer.Ordinal).ToList();
        Assert.Equal(2, modelLinks.Count);
        Assert.Equal((await db.Products.AsNoTracking().Where(x => x.Id == single.Id).Select(x => x.FamilyId).SingleAsync(), "8001"), ((Guid?)modelLinks[0].ModelId, modelLinks[0].ExternalId));
        Assert.Equal((await db.Products.AsNoTracking().Where(x => x.Id == kene.Id).Select(x => x.FamilyId).SingleAsync(), "8003"), ((Guid?)modelLinks[1].ModelId, modelLinks[1].ExternalId));
        Assert.Equal(3, await db.MarketplaceProductLinks.AsNoTracking().CountAsync(x => x.TenantId == seed.Tenant.Id));
        await transaction.RollbackAsync();
    }

    private static string MarketplaceModelLinks_Backfill => Infrastructure.Persistence.Migrations.MarketplaceModelLinks.BackfillSql;

    // KATALOG-14 phase D5b: the model is the source of its fields, so the startup pass no longer recomputes a model's
    // fields from its cards (saved by the editor or not).
    [PostgreSqlFact]
    public async Task TheModelsFields_AreNeverRecomputedFromTheirCards()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var seed = AddSeed(db);
        AddCard(db, seed, seed.Ravencia, "MZ070", "Gri", "Kadın Gri Bluz", 0, null);
        AddCard(db, seed, seed.Ravencia, "MZ070", "Lacivert", "Kadın Lacivert Bluz", 1, null);
        AddCard(db, seed, seed.Ravencia, "MZ071", "Siyah", "Kadın Siyah Etek", 2, null);
        await db.SaveChangesAsync();
        // What the backfill's SQL may leave (a whole-title majority) and an editor-saved model.
        await db.ProductModels.Where(x => x.TenantId == seed.Tenant.Id && x.ModelCodeKey == "MZ070").ExecuteUpdateAsync(s => s.SetProperty(x => x.Title, "Eski").SetProperty(x => x.TitleColor, (string?)null));
        var saved = DateTimeOffset.UtcNow;
        await db.ProductModels.Where(x => x.TenantId == seed.Tenant.Id && x.ModelCodeKey == "MZ071").ExecuteUpdateAsync(s => s.SetProperty(x => x.Title, "Editörün adı").SetProperty(x => x.FieldsSavedAt, saved));

        var version = (await db.ProductModels.AsNoTracking().SingleAsync(x => x.TenantId == seed.Tenant.Id && x.ModelCodeKey == "MZ070")).Version;
        Assert.Equal(0, await ProductModelSavedValues.RecomputeUnsavedFieldsAsync(db, CancellationToken.None));
        var models = await db.ProductModels.AsNoTracking().Where(x => x.TenantId == seed.Tenant.Id).ToDictionaryAsync(x => x.ModelCodeKey);
        Assert.Equal(("Eski", null, version), (models["MZ070"].Title, models["MZ070"].TitleColor, models["MZ070"].Version));
        Assert.Equal("Editörün adı", models["MZ071"].Title);
        await transaction.RollbackAsync();
    }

    private static PlatformConnection AddConnection(AppDbContext db, Seed seed, string platform)
    {
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platform, Environment = "PRODUCTION", DisplayName = platform, ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}", Version = 1 };
        db.PlatformConnections.Add(connection);
        return connection;
    }

    // The card's variant links on the Shopify connection moved to another connection (the seed links Shopify only).
    private static async Task MoveVariantLinksAsync(AppDbContext db, Seed seed, Product card, PlatformConnection connection) =>
        await db.MarketplaceVariantLinks.Where(x => x.TenantId == seed.Tenant.Id && x.ConnectionId == seed.Shopify.Id && db.ProductVariants.Any(v => v.Id == x.VariantId && v.ProductId == card.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.ConnectionId, connection.Id));

    [PostgreSqlFact]
    public async Task APttAvmModelProduct_IsRecordedWithItsCode_TheReaderVerifiesIt_AndAnOrphanGoes()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var seed = AddSeed(db);
        var ptt = AddConnection(db, seed, "PTTAVM");
        // MZ080: two colour cards, one PTT AVM product (UrunId 1523, barcode MZ080) whose card link sits on the first.
        var siyah = AddCard(db, seed, seed.Ravencia, "MZ080", "Siyah", "Kadın Siyah Bluz", 0, "ptt");
        var mavi = AddCard(db, seed, seed.Ravencia, "MZ080", "Mavi", "Kadın Mavi Bluz", 1, "ptt");
        await db.SaveChangesAsync();
        await MoveVariantLinksAsync(db, seed, siyah, ptt);
        await MoveVariantLinksAsync(db, seed, mavi, ptt);
        var snapshot = new RemoteCatalogProduct("1523", "MZ080", "Kadın Bluz", "", null, null, null, null, [],
            [.. Variants("ptt", "Siyah", "Mavi").Select(id => new RemoteCatalogVariant(id, id, id, "MZ080", new Dictionary<string, string>(), false, null, null, null, null, "TRY", "{}"))], "{}");
        var listings = MarketplaceModelLinks.ModelListings("PTTAVM", [snapshot]);
        Assert.Equal(("1523", "MZ080", 4), (listings.Single().ExternalId, listings.Single().ExternalCode, listings.Single().ExternalVariantIds.Count));
        var now = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        await MarketplaceModelLinks.RecordAsync(db, seed.Tenant.Id, ptt.Id, listings, now, CancellationToken.None);
        var model = (await db.Products.AsNoTracking().SingleAsync(x => x.Id == siyah.Id)).FamilyId;
        var link = Assert.Single(await ModelLinksAsync(db, seed));
        Assert.Equal((model, "1523", "MZ080"), ((Guid?)link.ModelId, link.ExternalId, link.ExternalCode));

        // The reader takes it while a card of the model holds a variant link there; a card link to another product voids it.
        Assert.Equal("MZ080", (await MarketplaceModelLinks.ForCardAsync(db, seed.Tenant.Id, ptt.Id, model, CancellationToken.None))?.ExternalCode);
        db.MarketplaceProductLinks.Add(new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ConnectionId = ptt.Id, ProductId = mavi.Id, ExternalId = "9999", SyncStatus = "SYNCED", Version = 1 });
        await db.SaveChangesAsync();
        Assert.Null(await MarketplaceModelLinks.ForCardAsync(db, seed.Tenant.Id, ptt.Id, model, CancellationToken.None));
        Assert.NotNull(await MarketplaceModelLinks.ForCardAsync(db, seed.Tenant.Id, ptt.Id, model, CancellationToken.None, cardLinksAreModelLevel: false));
        await db.MarketplaceProductLinks.Where(x => x.TenantId == seed.Tenant.Id).ExecuteDeleteAsync();

        // Every variant link gone: the reconcile removes the link, which nothing holds any more.
        await db.MarketplaceVariantLinks.Where(x => x.TenantId == seed.Tenant.Id).ExecuteDeleteAsync();
        Assert.Null(await MarketplaceModelLinks.ForCardAsync(db, seed.Tenant.Id, ptt.Id, model, CancellationToken.None));
        await ProductModelLinks.ReconcileTenantAsync(db, seed.Tenant.Id, now, CancellationToken.None);
        Assert.Empty(await ModelLinksAsync(db, seed));
        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task TheOtherMarketplacesBackfill_TakesOneModelLevelLinkPerModel_AndRunsTwiceAlike()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var seed = AddSeed(db);
        var ptt = AddConnection(db, seed, "PTTAVM");
        var n11 = AddConnection(db, seed, "N11");
        var pazarama = AddConnection(db, seed, "PAZARAMA");
        var trendyol = AddConnection(db, seed, "TRENDYOL");
        // MZ090: two colours, the PTT AVM product link on one card; N11 main: link; Pazarama group link; Trendyol contents.
        var siyah = AddCard(db, seed, seed.Ravencia, "MZ090", "Siyah", "Kadın Siyah Bluz", 0, null);
        var mavi = AddCard(db, seed, seed.Ravencia, "MZ090", "Mavi", "Kadın Mavi Bluz", 1, null);
        // MZ091: one N11 product per SKU ("n11:"): no model id. MZ092: two PTT AVM products, one per colour.
        var single = AddCard(db, seed, seed.Ravencia, "MZ091", "Gri", "Kadın Gri Etek", 2, null);
        var gri = AddCard(db, seed, seed.Ravencia, "MZ092", "Gri", "Kadın Gri Ceket", 3, null);
        var bej = AddCard(db, seed, seed.Ravencia, "MZ092", "Bej", "Kadın Bej Ceket", 4, null);
        // MZ093: two colours, the PTT AVM link on one card while the other card holds PTT AVM variant links: left to the import.
        var lacivert = AddCard(db, seed, seed.Ravencia, "MZ093", "Lacivert", "Kadın Lacivert Bluz", 7, "p93");
        var yesil = AddCard(db, seed, seed.Ravencia, "MZ093", "Yesil", "Kadın Yeşil Bluz", 8, "p93");
        // KENE01: a one-card model (KATALOG-14 phase D5b: a code is one model, the other brand's card holds another code).
        var kene = AddCard(db, seed, seed.Lavian, "KENE01", "Mavi", "Kadın Mavi Etek", 5, null);
        AddCard(db, seed, seed.Ravencia, "KENE02", "Siyah", "Kadın Siyah Etek", 6, null);
        void Link(PlatformConnection connection, Product card, string external, string? code = null) =>
            db.MarketplaceProductLinks.Add(new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ConnectionId = connection.Id, ProductId = card.Id, ExternalId = external, ExternalCode = code, SyncStatus = "SYNCED", Version = 1 });
        Link(ptt, siyah, "1523", "MZ090");
        Link(n11, mavi, "main:MZ090");
        Link(pazarama, siyah, "group:g-90");
        Link(trendyol, siyah, "c-1");
        Link(trendyol, mavi, "c-2");
        Link(n11, single, "n11:42");
        Link(ptt, gri, "1600", "MZ092G");
        Link(ptt, bej, "1601", "MZ092B");
        Link(ptt, lacivert, "1800", "MZ093");
        Link(ptt, kene, "1700", "KENE01");
        await db.SaveChangesAsync();
        await MoveVariantLinksAsync(db, seed, lacivert, ptt);
        await MoveVariantLinksAsync(db, seed, yesil, ptt);

        var backfill = Infrastructure.Persistence.Migrations.ModelLinksAllMarketplaces.BackfillSql;
        await db.Database.ExecuteSqlRawAsync(backfill);
        await db.Database.ExecuteSqlRawAsync(backfill);
        var model = (await db.Products.AsNoTracking().SingleAsync(x => x.Id == siyah.Id)).FamilyId;
        var links = (await ModelLinksAsync(db, seed)).Select(x => ((Guid?)x.ModelId, x.ConnectionId, x.ExternalId, x.ExternalCode)).OrderBy(x => x.ExternalId, StringComparer.Ordinal).ToList();
        // The KENE01 card's model takes its PTT AVM product like any one-card model.
        var keneModel = (await db.Products.AsNoTracking().SingleAsync(x => x.Id == kene.Id)).FamilyId;
        Assert.Equal([(model, ptt.Id, "1523", (string?)"MZ090"), (keneModel, ptt.Id, "1700", "KENE01"), (model, pazarama.Id, "group:g-90", "g-90"), (model, n11.Id, "main:MZ090", null)], links);
        Assert.Equal(10, await db.MarketplaceProductLinks.AsNoTracking().CountAsync(x => x.TenantId == seed.Tenant.Id));
        await transaction.RollbackAsync();
    }
    [PostgreSqlFact]
    public async Task APicture_BelongsToItsCardsModel_AndStaysWithItWhenTheModelIsRecoded()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var seed = AddSeed(db);
        var siyah = AddCard(db, seed, seed.Ravencia, "MZ100", "Siyah", "Kadın Siyah Bluz", 0, null);
        AddCard(db, seed, seed.Ravencia, "MZ100", "Mavi", "Kadın Mavi Bluz", 1, null);
        AddCard(db, seed, seed.Ravencia, "MZ101", "Gri", "Kadın Gri Bluz", 2, null);
        var asset = new FileAsset { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, Classification = "PRODUCT_MEDIA_URL", RelativePath = "https://cdn.example.com/mz100.jpg", MimeType = "image/remote", Sha256 = Guid.NewGuid().ToString("N"), Status = "ACTIVE", CreatedAt = DateTimeOffset.UtcNow };
        db.FileAssets.Add(asset);
        // The card and its picture in one save, as an import adds them.
        db.ProductMedia.Add(new ProductMedia { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ProductId = siyah.Id, FileAssetId = asset.Id, MediaRole = "PRIMARY", SortOrder = 0, Status = "ACTIVE" });
        await db.SaveChangesAsync();
        var mz100 = await db.ProductModels.AsNoTracking().SingleAsync(x => x.TenantId == seed.Tenant.Id && x.ModelCodeKey == "MZ100");
        Assert.Equal(mz100.Id, (await db.ProductMedia.AsNoTracking().SingleAsync(x => x.ProductId == siyah.Id)).FamilyId);

        // KATALOG-14 phase D5b: a code changed on one colour is the model's new code; the model keeps its id and the picture
        // stays with it. A code another model holds (MZ101) is refused.
        db.ChangeTracker.Clear();
        foreach (var variant in await db.ProductVariants.Where(x => x.ProductId == siyah.Id).ToListAsync()) variant.ModelCode = "MZ101";
        await transaction.CreateSavepointAsync("taken");
        await Assert.ThrowsAsync<ModelRuleException>(() => db.SaveChangesAsync());
        await transaction.RollbackToSavepointAsync("taken");
        db.ChangeTracker.Clear();
        foreach (var variant in await db.ProductVariants.Where(x => x.ProductId == siyah.Id).ToListAsync()) variant.ModelCode = "MZ102";
        await db.SaveChangesAsync();
        var mz101 = await db.ProductModels.AsNoTracking().SingleAsync(x => x.TenantId == seed.Tenant.Id && x.ModelCodeKey == "MZ102");
        Assert.Equal(mz100.Id, mz101.Id);
        Assert.Equal(mz101.Id, (await db.ProductMedia.AsNoTracking().SingleAsync(x => x.ProductId == siyah.Id)).FamilyId);

        // The backfill gives the same value.
        await db.ProductMedia.Where(x => x.ProductId == siyah.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.FamilyId, (Guid?)null));
        await db.Database.ExecuteSqlRawAsync(Infrastructure.Persistence.Migrations.ProductMediaFamily.BackfillSql);
        Assert.Equal(mz101.Id, (await db.ProductMedia.AsNoTracking().SingleAsync(x => x.ProductId == siyah.Id)).FamilyId);
        await transaction.RollbackAsync();
    }
    [PostgreSqlFact]
    public async Task TheModelsAttributes_AreTheCardsMajoritySet_LessColour_ThenTheEditorsWrite()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var seed = AddSeed(db);
        var now = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var gri = AddCard(db, seed, seed.Ravencia, "MZ110", "Gri", "Kadın Gri Bluz", 0, null);
        var siyah = AddCard(db, seed, seed.Ravencia, "MZ110", "Siyah", "Kadın Siyah Bluz", 1, null);
        var mavi = AddCard(db, seed, seed.Ravencia, "MZ110", "Mavi", "Kadın Mavi Bluz", 2, null);
        var renk = new AttributeDefinition { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, Code = $"renk-{Guid.NewGuid():N}", Name = "Renk", DataType = AttributeDataType.SingleSelect, CreatedAt = now, UpdatedAt = now };
        var kumas = new AttributeDefinition { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, Code = $"kumas-{Guid.NewGuid():N}", Name = "Kumaş", DataType = AttributeDataType.SingleSelect, CreatedAt = now, UpdatedAt = now };
        db.AttributeDefinitions.AddRange(renk, kumas);
        AttributeValue Value(AttributeDefinition attribute, string text) { var value = new AttributeValue { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, AttributeId = attribute.Id, Value = text, NormalizedValue = text.ToLowerInvariant() }; db.AttributeValues.Add(value); return value; }
        var pamuk = Value(kumas, "Pamuk");
        var keten = Value(kumas, "Keten");
        void Assign(Product card, AttributeDefinition attribute, AttributeValue value) =>
            db.ProductAttributeAssignments.Add(new ProductAttributeAssignment { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ProductId = card.Id, AttributeId = attribute.Id, ValueId = value.Id, Version = 1 });
        Assign(gri, kumas, keten);
        Assign(siyah, kumas, pamuk);
        Assign(mavi, kumas, pamuk);
        Assign(gri, renk, Value(renk, "Gri"));
        Assign(siyah, renk, Value(renk, "Siyah"));
        await db.SaveChangesAsync();
        var model = await db.ProductModels.AsNoTracking().SingleAsync(x => x.TenantId == seed.Tenant.Id && x.ModelCodeKey == "MZ110");

        // Two of three cards hold Pamuk: the model's set, without Renk, written by the save itself (KATALOG-14 phase B
        // write-through); the deploy-time recompute agrees and writes nothing.
        await ProductModelSavedValues.RecomputeUnsavedAttributesAsync(db, CancellationToken.None);
        var rows = await db.ProductModelAttributes.AsNoTracking().Where(x => x.ModelId == model.Id).ToListAsync();
        Assert.Equal((kumas.Id, (Guid?)pamuk.Id), (Assert.Single(rows).AttributeId, rows[0].ValueId));
        await ProductModelSavedValues.RecomputeUnsavedAttributesAsync(db, CancellationToken.None);
        Assert.Equal(rows[0].Id, (await db.ProductModelAttributes.AsNoTracking().SingleAsync(x => x.ModelId == model.Id)).Id);

        // The editor writes the Gri card's set: the model takes it and is no longer recomputed.
        await ProductModelSavedValues.WriteAttributesAsync(db, seed.Tenant.Id, gri.Id, now, CancellationToken.None);
        Assert.Equal((Guid?)keten.Id, (await db.ProductModelAttributes.AsNoTracking().SingleAsync(x => x.ModelId == model.Id)).ValueId);
        Assert.Equal(now, (await db.ProductModels.AsNoTracking().SingleAsync(x => x.Id == model.Id)).AttributesSavedAt);
        await ProductModelSavedValues.RecomputeUnsavedAttributesAsync(db, CancellationToken.None);
        Assert.Equal((Guid?)keten.Id, (await db.ProductModelAttributes.AsNoTracking().SingleAsync(x => x.ModelId == model.Id)).ValueId);
        await transaction.RollbackAsync();
    }

    // Until PostgreSQL itself says a session waits for the holder's open transaction; a second connection watches it.
    private async Task WaitsBehindAsync(AppDbContext holder, Task waiting)
    {
        var pid = await holder.Database.SqlQuery<int>($"""SELECT pg_backend_pid() AS "Value" """).SingleAsync();
        await using var watcher = fixture.CreateContext();
        for (var until = DateTime.UtcNow.AddSeconds(30); ; await Task.Delay(20))
        {
            Assert.False(waiting.IsCompleted, "It ended without waiting for the open save.");
            if (await watcher.Database.SqlQuery<bool>($"""SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE {pid} = ANY(pg_blocking_pids(pid))) AS "Value" """).SingleAsync()) return;
            Assert.True(DateTime.UtcNow < until, "Nothing waits for the open save.");
        }
    }

    // VERITABANI-DAGITIM-12: the deploy-time recompute read the unsaved model while an editor save of it was still open;
    // it waits for the save and leaves the model as the editor saved it (before, it replaced the saved set with the
    // cards' majority).
    [PostgreSqlFact]
    public async Task TheRecompute_LeavesAModelTheEditorSavedWhileItRan()
    {
        Seed seed;
        Product gri;
        Guid modelId, keten;
        var now = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        await using (var setup = fixture.CreateContext())
        {
            seed = AddSeed(setup);
            gri = AddCard(setup, seed, seed.Ravencia, "MZ112", "Gri", "Kadın Gri Bluz", 0, null);
            var siyah = AddCard(setup, seed, seed.Ravencia, "MZ112", "Siyah", "Kadın Siyah Bluz", 1, null);
            var mavi = AddCard(setup, seed, seed.Ravencia, "MZ112", "Mavi", "Kadın Mavi Bluz", 2, null);
            var kumas = new AttributeDefinition { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, Code = $"kumas-{Guid.NewGuid():N}", Name = "Kumaş", DataType = AttributeDataType.SingleSelect, CreatedAt = now, UpdatedAt = now };
            setup.AttributeDefinitions.Add(kumas);
            var pamukValue = new AttributeValue { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, AttributeId = kumas.Id, Value = "Pamuk", NormalizedValue = "pamuk" };
            var ketenValue = new AttributeValue { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, AttributeId = kumas.Id, Value = "Keten", NormalizedValue = "keten" };
            setup.AttributeValues.AddRange(pamukValue, ketenValue);
            keten = ketenValue.Id;
            foreach (var (card, value) in new[] { (gri, ketenValue), (siyah, pamukValue), (mavi, pamukValue) })
                setup.ProductAttributeAssignments.Add(new ProductAttributeAssignment { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ProductId = card.Id, AttributeId = kumas.Id, ValueId = value.Id, Version = 1 });
            await setup.SaveChangesAsync();
            modelId = await setup.ProductModels.AsNoTracking().Where(x => x.TenantId == seed.Tenant.Id && x.ModelCodeKey == "MZ112").Select(x => x.Id).SingleAsync();
        }

        try
        {
            // The editor saves the Gri card's set (Keten) and has not committed yet.
            await using var editor = fixture.CreateContext();
            await using (var save = await editor.Database.BeginTransactionAsync())
            {
                await ProductModelSavedValues.WriteAttributesAsync(editor, seed.Tenant.Id, gri.Id, now, CancellationToken.None);

                // The recompute starts meanwhile: the model still reads as unsaved, so it is on its list and waits.
                await using var deploy = fixture.CreateContext();
                var recompute = ProductModelSavedValues.RecomputeUnsavedAttributesAsync(deploy, CancellationToken.None);
                await WaitsBehindAsync(editor, recompute);
                await save.CommitAsync();
                await recompute;
            }

            await using var verification = fixture.CreateContext();
            var rows = await verification.ProductModelAttributes.AsNoTracking().Where(x => x.ModelId == modelId).ToListAsync();
            Assert.Equal((Guid?)keten, Assert.Single(rows).ValueId);
            Assert.Equal(now, (await verification.ProductModels.AsNoTracking().SingleAsync(x => x.Id == modelId)).AttributesSavedAt);
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            var tenantId = seed.Tenant.Id;
            await cleanup.ProductModelAttributes.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
            await cleanup.ProductAttributeAssignments.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
            await cleanup.ProductVariants.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
            await cleanup.Products.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
            await cleanup.ProductModels.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
            await cleanup.AttributeValues.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
            await cleanup.AttributeDefinitions.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
            await cleanup.Brands.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
            await cleanup.IntegrationOutboxEvents.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
            await cleanup.PlatformConnections.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
            await cleanup.Tenants.Where(x => x.Id == tenantId).ExecuteDeleteAsync();
        }
    }
}
