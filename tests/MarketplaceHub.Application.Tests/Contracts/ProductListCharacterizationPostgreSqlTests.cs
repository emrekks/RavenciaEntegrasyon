using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// Class split plan, slice K7 (13 Dec 2026): the product list (Ürünler) and its summary cards pinned before they move out of
// CatalogService. PostgreSqlProductListPagingTests holds the database list equal to the in-memory reference; that cannot
// see a change made to both. This class pins the answers themselves through ICatalogService: for every status, search,
// stock, platform-state and marketplace-name filter and every sort, each page's models (title and the model picture), the
// count and the paging, read page by page with a cursor; the summary cards; a cursor that cannot be read; another tenant's
// cards never listed or counted; and the same answers while a stored model link does not follow the model-code rule.
[Collection("postgres-integration")]
public sealed partial class ProductListCharacterizationPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Cdn = "https://cdn.example.test/";
    private static readonly string[] ListingStates = ["LIVE", "REJECTED", "APPROVAL_PENDING", "MANUAL_REVIEW", "LIVE", "QUEUED"];

    private static readonly (string? Status, string? Search, string? Platform, string? Stock, string? Sort)[] Queries =
    [
        (null, null, null, null, null),
        ("ACTIVE", null, null, null, null),
        ("DRAFT", null, null, null, null),
        ("ARCHIVED", null, null, null, null),
        (null, "LS100", null, null, null),
        (null, "ekru", null, null, null),
        (null, "BRK-ÖZEL", null, null, null),
        (null, "%", null, null, null),
        (null, null, null, "OUT", null),
        (null, null, null, "LOW", null),
        (null, null, null, "GAP", null),
        (null, null, null, "OK", null),
        (null, null, "TRENDYOL:ACTIVE", null, null),
        (null, null, "TRENDYOL:PARTIAL", null, null),
        (null, null, "TRENDYOL:PASSIVE", null, null),
        (null, null, "HEPSIBURADA:NOT_FOUND", null, null),
        (null, null, "TRENDYOL:OFF_SALE", null, null),
        (null, null, "TRENDYOL:ERROR", null, null),
        (null, null, "HEPSIBURADA:APPROVAL", null, null),
        (null, null, "ALL:ERROR", null, null),
        (null, null, "N11:ACTIVE", null, null),
        (null, null, "Trendyol Liste", null, null),
        (null, null, null, null, ProductCatalogSort.PriceAscending),
        (null, null, null, null, ProductCatalogSort.PriceDescending),
        (null, null, null, null, ProductCatalogSort.StockAscending),
        (null, null, null, null, "stock-desc"),
        ("ACTIVE", "LS", "TRENDYOL:PARTIAL", "LOW", ProductCatalogSort.PriceAscending),
    ];

    private static CatalogService Catalog(AppDbContext db) =>
        CatalogServiceGraph.Create(db, new CursorCodec(new EphemeralDataProtectionProvider(), TimeProvider.System), new ConfigurationBuilder().Build(), TimeProvider.System, new MemoryCache(new MemoryCacheOptions()));

    private sealed record Seed(Guid TenantId, Dictionary<string, Guid> Cards);

    // Three models of several colours (LS100 under two brands), stock that makes colours LOW and GAP, prices that differ by
    // card and one marketplace offer below them, links (one the marketplace no longer knows, sale states) and listings in
    // every state on two marketplaces, card and variant pictures; a draft, an archived card and a codeless card with a
    // barcode.
    private async Task<Seed> SeedAsync(string prefix)
    {
        await using var db = fixture.CreateContext();
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"{prefix}-{Guid.NewGuid():N}"[..30], DisplayName = "k7 list", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        db.Tenants.Add(tenant);
        var ravencia = Guid.CreateVersion7();
        var lavian = Guid.CreateVersion7();
        db.Brands.Add(new Brand { Id = ravencia, TenantId = tenant.Id, Name = "Ravencia", NormalizedName = "RAVENCIA", IsActive = true, CreatedAt = now, UpdatedAt = now, Version = 1 });
        db.Brands.Add(new Brand { Id = lavian, TenantId = tenant.Id, Name = "Lavian", NormalizedName = "LAVIAN", IsActive = true, CreatedAt = now, UpdatedAt = now, Version = 1 });
        var connections = new[] { ("TRENDYOL", "Trendyol Liste"), ("HEPSIBURADA", "Hepsiburada Liste") }.Select(item => new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = item.Item1, Environment = "PRODUCTION", DisplayName = item.Item2, ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V2", SettingsJson = "{\"ExternalWritesEnabled\":false}", Version = 1 }).ToArray();
        db.PlatformConnections.AddRange(connections);
        var cards = new Dictionary<string, Guid>();
        var at = now.AddDays(-2);
        var step = 0;
        foreach (var (brand, code, colours) in new (Guid Brand, string Code, string[] Colours)[] { (ravencia, "LS100", ["Siyah", "Mavi", "Bej"]), (lavian, "LS100", ["Siyah", "Gri"]), (ravencia, "LS200", ["Ekru", "Haki", "Lacivert", "Vizon"]) })
            foreach (var colour in colours)
            {
                step++;
                var card = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = $"{code} {colour}", Description = "Açıklama", BrandId = brand, VatRate = 10m, VatInclusion = "INCLUDED", Status = ProductStatus.Active, DefaultSalePrice = 400m + step, CreatedAt = at.AddMinutes(step), UpdatedAt = at.AddMinutes(step), Version = 1 };
                db.Products.Add(card);
                cards[card.Title] = card.Id;
                var profiles = connections.Select((connection, index) => new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ProductId = card.Id, Enabled = true, DesiredStatus = "LIVE", ActualStatus = (step + index) % 3 == 0 ? "UPDATE_PENDING" : (step + index) % 4 == 0 ? "REJECTED" : "LIVE" }).ToArray();
                db.ChannelListingProfiles.AddRange(profiles);
                string[] sizes = ["S", "M", "L"];
                for (var index = 0; index < sizes.Length; index++)
                {
                    var sku = $"{code}-{colour}-{sizes[index]}-{Guid.NewGuid():N}"[..36];
                    var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = card.Id, Sku = sku, SkuNormalized = sku.ToUpperInvariant(), ModelCode = code, OptionSignature = $"Renk: {colour} | Beden: {sizes[index]}", Desi = 1m, DefaultListPrice = 900m, DefaultSalePrice = step % 3 == 0 ? null : 600m + step * 10 + index, Status = ProductStatus.Active, SortOrder = index, CreatedAt = card.CreatedAt, UpdatedAt = card.CreatedAt, Version = 1 };
                    db.ProductVariants.Add(variant);
                    var onHand = (step + index) % 3 == 0 ? 4m + step : 0m;
                    db.InventoryItems.Add(new InventoryItem { Id = Guid.CreateVersion7(), TenantId = tenant.Id, VariantId = variant.Id, LocationCode = "MAIN", OnHand = onHand, Available = onHand, ProjectionVersion = 1, Version = 1 });
                    if (code == "LS200" && colour == "Haki" && index == 2)
                        db.ChannelOffers.Add(new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connections[0].Id, VariantId = variant.Id, ListPrice = 150m, SalePrice = 120m, Currency = "TRY", VatRate = 10m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", SafetyStock = 0, Status = "ACTIVE", PriceVersion = 1, Version = 1 });
                    for (var c = 0; c < connections.Length; c++)
                    {
                        if ((step + index + c) % 4 != 3)
                            db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connections[c].Id, VariantId = variant.Id, ExternalId = $"x-{Guid.NewGuid():N}", ExternalBarcode = sku, ExternalSku = sku, HealthStatus = (step + index + c) % 5 == 0 ? MarketplaceVariantLinkHealth.NotFound : null, SaleState = (step + c) % 2 == 0 ? ListingSaleState.OnSale : ListingSaleState.OffSale, SaleStateReason = (step + c) % 2 == 0 ? null : (step + c) % 3 == 0 ? ListingSaleState.StockZero : null });
                        db.ChannelListingVariants.Add(new ChannelListingVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProfileId = profiles[c].Id, VariantId = variant.Id, ExternalSku = sku, ExternalBarcode = sku, DesiredStatus = "LIVE", ActualStatus = ListingStates[(step + index + c) % ListingStates.Length] });
                    }
                    if (index == 1)
                        AddPicture(db, tenant.Id, card.Id, variant.Id, $"{step}/{code}/{colour}/v.jpg", "GALLERY", 10 + step, now);
                }
                if (step % 2 == 0)
                    AddPicture(db, tenant.Id, card.Id, null, $"{step}/{code}/{colour}/front.jpg", "PRIMARY", step, now);
            }
        foreach (var (title, code, status, barcode) in new (string Title, string? Code, ProductStatus Status, string? Barcode)[] { ("LS300 Taslak", "LS300", ProductStatus.Draft, null), ("LS400 Arşiv", "LS400", ProductStatus.Archived, null), ("Kodsuz Atlet", null, ProductStatus.Active, "BRK-ÖZEL-1") })
        {
            step++;
            var card = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = title, Description = "Açıklama", BrandId = ravencia, VatRate = 10m, VatInclusion = "INCLUDED", Status = status, ArchivedAt = status == ProductStatus.Archived ? at : null, DefaultSalePrice = 300m, CreatedAt = at.AddMinutes(step), UpdatedAt = at.AddMinutes(step), Version = 1 };
            db.Products.Add(card);
            cards[title] = card.Id;
            var sku = $"{code ?? "KOD"}-{Guid.NewGuid():N}"[..30];
            var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = card.Id, Sku = sku, SkuNormalized = sku.ToUpperInvariant(), Barcode = barcode, ModelCode = code, OptionSignature = "Renk: Siyah | Beden: M", Desi = 1m, DefaultSalePrice = 350m, Status = status, SortOrder = 0, CreatedAt = card.CreatedAt, UpdatedAt = card.CreatedAt, Version = 1 };
            db.ProductVariants.Add(variant);
            if (status != ProductStatus.Draft)
                db.InventoryItems.Add(new InventoryItem { Id = Guid.CreateVersion7(), TenantId = tenant.Id, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 2m, Available = 2m, ProjectionVersion = 1, Version = 1 });
        }
        await db.SaveChangesAsync();
        await ProductModelLinks.ReconcileTenantAsync(db, tenant.Id, DateTimeOffset.UtcNow, CancellationToken.None);
        return new(tenant.Id, cards);
    }

    private static void AddPicture(AppDbContext db, Guid tenantId, Guid productId, Guid? variantId, string path, string role, int sortOrder, DateTimeOffset now)
    {
        var asset = new FileAsset { Id = Guid.CreateVersion7(), TenantId = tenantId, Classification = "PRODUCT_MEDIA_URL", RelativePath = Cdn + path, MimeType = "image/remote", Sha256 = Guid.NewGuid().ToString("N"), Status = "ACTIVE", CreatedAt = now };
        db.FileAssets.Add(asset);
        db.ProductMedia.Add(new ProductMedia { Id = Guid.CreateVersion7(), TenantId = tenantId, ProductId = productId, VariantId = variantId, FileAssetId = asset.Id, MediaRole = role, SortOrder = sortOrder, Status = "ACTIVE" });
    }

    // Every query read page by page (two models a page) through ICatalogService, one line per query.
    private async Task<string> ListsAsync(Guid tenantId)
    {
        var lines = new List<string>();
        foreach (var (status, search, platform, stock, sort) in Queries)
        {
            await using var db = fixture.CreateContext();
            ICatalogService catalog = Catalog(db);
            var pages = new List<string>();
            string? after = null;
            int? total = null;
            for (var page = 0; page < 20; page++)
            {
                var result = await catalog.ListProductsAsync(tenantId, 2, after, status, search, platform, stock, sort, CancellationToken.None);
                total ??= result.TotalCount;
                Assert.Equal(total, result.TotalCount);
                Assert.Equal(result.HasMore, result.NextCursor is not null);
                pages.Add(string.Join(", ", result.Items.Select(view => $"{view.Title} [{view.FamilyImageUrl?.Replace(Cdn, "", StringComparison.Ordinal) ?? "-"}]")));
                if (!result.HasMore) break;
                after = result.NextCursor;
            }
            lines.Add($"{status ?? "-"} | {search ?? "-"} | {platform ?? "-"} | {stock ?? "-"} | {sort ?? "-"} => {total} [{string.Join(" / ", pages)}]");
        }
        return string.Join('\n', lines);
    }

    private const string ExpectedLists = """
        - | - | - | - | - => 6 [Kodsuz Atlet [-], LS400 Arşiv [-] / LS300 Taslak [-], LS200 Vizon [6/LS200/Ekru/front.jpg], LS200 Lacivert [6/LS200/Ekru/front.jpg], LS200 Haki [6/LS200/Ekru/front.jpg], LS200 Ekru [6/LS200/Ekru/front.jpg] / LS100 Gri [4/LS100/Siyah/front.jpg], LS100 Siyah [4/LS100/Siyah/front.jpg], LS100 Bej [1/LS100/Siyah/v.jpg], LS100 Mavi [1/LS100/Siyah/v.jpg], LS100 Siyah [1/LS100/Siyah/v.jpg]]
        ACTIVE | - | - | - | - => 4 [Kodsuz Atlet [-], LS200 Vizon [6/LS200/Ekru/front.jpg], LS200 Lacivert [6/LS200/Ekru/front.jpg], LS200 Haki [6/LS200/Ekru/front.jpg], LS200 Ekru [6/LS200/Ekru/front.jpg] / LS100 Gri [4/LS100/Siyah/front.jpg], LS100 Siyah [4/LS100/Siyah/front.jpg], LS100 Bej [1/LS100/Siyah/v.jpg], LS100 Mavi [1/LS100/Siyah/v.jpg], LS100 Siyah [1/LS100/Siyah/v.jpg]]
        DRAFT | - | - | - | - => 1 [LS300 Taslak [-]]
        ARCHIVED | - | - | - | - => 1 [LS400 Arşiv [-]]
        - | LS100 | - | - | - => 2 [LS100 Gri [4/LS100/Siyah/front.jpg], LS100 Siyah [4/LS100/Siyah/front.jpg], LS100 Bej [1/LS100/Siyah/v.jpg], LS100 Mavi [1/LS100/Siyah/v.jpg], LS100 Siyah [1/LS100/Siyah/v.jpg]]
        - | ekru | - | - | - => 1 [LS200 Vizon [6/LS200/Ekru/front.jpg], LS200 Lacivert [6/LS200/Ekru/front.jpg], LS200 Haki [6/LS200/Ekru/front.jpg], LS200 Ekru [6/LS200/Ekru/front.jpg]]
        - | BRK-ÖZEL | - | - | - => 1 [Kodsuz Atlet [-]]
        - | % | - | - | - => 0 []
        - | - | - | OUT | - => 0 []
        - | - | - | LOW | - => 3 [LS200 Vizon [6/LS200/Ekru/front.jpg], LS200 Lacivert [6/LS200/Ekru/front.jpg], LS200 Haki [6/LS200/Ekru/front.jpg], LS200 Ekru [6/LS200/Ekru/front.jpg], LS100 Gri [4/LS100/Siyah/front.jpg], LS100 Siyah [4/LS100/Siyah/front.jpg] / LS100 Bej [1/LS100/Siyah/v.jpg], LS100 Mavi [1/LS100/Siyah/v.jpg], LS100 Siyah [1/LS100/Siyah/v.jpg]]
        - | - | - | GAP | - => 3 [LS200 Vizon [6/LS200/Ekru/front.jpg], LS200 Lacivert [6/LS200/Ekru/front.jpg], LS200 Haki [6/LS200/Ekru/front.jpg], LS200 Ekru [6/LS200/Ekru/front.jpg], LS100 Gri [4/LS100/Siyah/front.jpg], LS100 Siyah [4/LS100/Siyah/front.jpg] / LS100 Bej [1/LS100/Siyah/v.jpg], LS100 Mavi [1/LS100/Siyah/v.jpg], LS100 Siyah [1/LS100/Siyah/v.jpg]]
        - | - | - | OK | - => 2 [Kodsuz Atlet [-], LS400 Arşiv [-]]
        - | - | TRENDYOL:ACTIVE | - | - => 0 []
        - | - | TRENDYOL:PARTIAL | - | - => 3 [LS200 Vizon [6/LS200/Ekru/front.jpg], LS200 Lacivert [6/LS200/Ekru/front.jpg], LS200 Haki [6/LS200/Ekru/front.jpg], LS200 Ekru [6/LS200/Ekru/front.jpg], LS100 Gri [4/LS100/Siyah/front.jpg], LS100 Siyah [4/LS100/Siyah/front.jpg] / LS100 Bej [1/LS100/Siyah/v.jpg], LS100 Mavi [1/LS100/Siyah/v.jpg], LS100 Siyah [1/LS100/Siyah/v.jpg]]
        - | - | TRENDYOL:PASSIVE | - | - => 3 [Kodsuz Atlet [-], LS400 Arşiv [-] / LS300 Taslak [-]]
        - | - | HEPSIBURADA:NOT_FOUND | - | - => 0 []
        - | - | TRENDYOL:OFF_SALE | - | - => 2 [LS200 Vizon [6/LS200/Ekru/front.jpg], LS200 Lacivert [6/LS200/Ekru/front.jpg], LS200 Haki [6/LS200/Ekru/front.jpg], LS200 Ekru [6/LS200/Ekru/front.jpg], LS100 Gri [4/LS100/Siyah/front.jpg], LS100 Siyah [4/LS100/Siyah/front.jpg]]
        - | - | TRENDYOL:ERROR | - | - => 3 [LS200 Vizon [6/LS200/Ekru/front.jpg], LS200 Lacivert [6/LS200/Ekru/front.jpg], LS200 Haki [6/LS200/Ekru/front.jpg], LS200 Ekru [6/LS200/Ekru/front.jpg], LS100 Gri [4/LS100/Siyah/front.jpg], LS100 Siyah [4/LS100/Siyah/front.jpg] / LS100 Bej [1/LS100/Siyah/v.jpg], LS100 Mavi [1/LS100/Siyah/v.jpg], LS100 Siyah [1/LS100/Siyah/v.jpg]]
        - | - | HEPSIBURADA:APPROVAL | - | - => 3 [LS200 Vizon [6/LS200/Ekru/front.jpg], LS200 Lacivert [6/LS200/Ekru/front.jpg], LS200 Haki [6/LS200/Ekru/front.jpg], LS200 Ekru [6/LS200/Ekru/front.jpg], LS100 Gri [4/LS100/Siyah/front.jpg], LS100 Siyah [4/LS100/Siyah/front.jpg] / LS100 Bej [1/LS100/Siyah/v.jpg], LS100 Mavi [1/LS100/Siyah/v.jpg], LS100 Siyah [1/LS100/Siyah/v.jpg]]
        - | - | ALL:ERROR | - | - => 3 [LS200 Vizon [6/LS200/Ekru/front.jpg], LS200 Lacivert [6/LS200/Ekru/front.jpg], LS200 Haki [6/LS200/Ekru/front.jpg], LS200 Ekru [6/LS200/Ekru/front.jpg], LS100 Gri [4/LS100/Siyah/front.jpg], LS100 Siyah [4/LS100/Siyah/front.jpg] / LS100 Bej [1/LS100/Siyah/v.jpg], LS100 Mavi [1/LS100/Siyah/v.jpg], LS100 Siyah [1/LS100/Siyah/v.jpg]]
        - | - | N11:ACTIVE | - | - => 0 []
        - | - | Trendyol Liste | - | - => 3 [LS200 Vizon [6/LS200/Ekru/front.jpg], LS200 Lacivert [6/LS200/Ekru/front.jpg], LS200 Haki [6/LS200/Ekru/front.jpg], LS200 Ekru [6/LS200/Ekru/front.jpg], LS100 Gri [4/LS100/Siyah/front.jpg], LS100 Siyah [4/LS100/Siyah/front.jpg] / LS100 Bej [1/LS100/Siyah/v.jpg], LS100 Mavi [1/LS100/Siyah/v.jpg], LS100 Siyah [1/LS100/Siyah/v.jpg]]
        - | - | - | - | price-asc => 6 [LS200 Vizon [6/LS200/Ekru/front.jpg], LS200 Lacivert [6/LS200/Ekru/front.jpg], LS200 Haki [6/LS200/Ekru/front.jpg], LS200 Ekru [6/LS200/Ekru/front.jpg], Kodsuz Atlet [-] / LS400 Arşiv [-], LS300 Taslak [-] / LS100 Bej [1/LS100/Siyah/v.jpg], LS100 Mavi [1/LS100/Siyah/v.jpg], LS100 Siyah [1/LS100/Siyah/v.jpg], LS100 Gri [4/LS100/Siyah/front.jpg], LS100 Siyah [4/LS100/Siyah/front.jpg]]
        - | - | - | - | price-desc => 6 [LS100 Gri [4/LS100/Siyah/front.jpg], LS100 Siyah [4/LS100/Siyah/front.jpg], LS100 Bej [1/LS100/Siyah/v.jpg], LS100 Mavi [1/LS100/Siyah/v.jpg], LS100 Siyah [1/LS100/Siyah/v.jpg] / Kodsuz Atlet [-], LS400 Arşiv [-] / LS300 Taslak [-], LS200 Vizon [6/LS200/Ekru/front.jpg], LS200 Lacivert [6/LS200/Ekru/front.jpg], LS200 Haki [6/LS200/Ekru/front.jpg], LS200 Ekru [6/LS200/Ekru/front.jpg]]
        - | - | - | - | stock-asc => 6 [Kodsuz Atlet [-], LS400 Arşiv [-] / LS100 Gri [4/LS100/Siyah/front.jpg], LS100 Siyah [4/LS100/Siyah/front.jpg], LS100 Bej [1/LS100/Siyah/v.jpg], LS100 Mavi [1/LS100/Siyah/v.jpg], LS100 Siyah [1/LS100/Siyah/v.jpg] / LS200 Vizon [6/LS200/Ekru/front.jpg], LS200 Lacivert [6/LS200/Ekru/front.jpg], LS200 Haki [6/LS200/Ekru/front.jpg], LS200 Ekru [6/LS200/Ekru/front.jpg], LS300 Taslak [-]]
        - | - | - | - | stock-desc => 6 [LS200 Vizon [6/LS200/Ekru/front.jpg], LS200 Lacivert [6/LS200/Ekru/front.jpg], LS200 Haki [6/LS200/Ekru/front.jpg], LS200 Ekru [6/LS200/Ekru/front.jpg], LS100 Bej [1/LS100/Siyah/v.jpg], LS100 Mavi [1/LS100/Siyah/v.jpg], LS100 Siyah [1/LS100/Siyah/v.jpg] / LS100 Gri [4/LS100/Siyah/front.jpg], LS100 Siyah [4/LS100/Siyah/front.jpg], Kodsuz Atlet [-] / LS400 Arşiv [-], LS300 Taslak [-]]
        ACTIVE | LS | TRENDYOL:PARTIAL | LOW | price-asc => 3 [LS200 Vizon [6/LS200/Ekru/front.jpg], LS200 Lacivert [6/LS200/Ekru/front.jpg], LS200 Haki [6/LS200/Ekru/front.jpg], LS200 Ekru [6/LS200/Ekru/front.jpg], LS100 Bej [1/LS100/Siyah/v.jpg], LS100 Mavi [1/LS100/Siyah/v.jpg], LS100 Siyah [1/LS100/Siyah/v.jpg] / LS100 Gri [4/LS100/Siyah/front.jpg], LS100 Siyah [4/LS100/Siyah/front.jpg]]
        """;

    private const string ExpectedSummary = "12|10|0|9|Hepsiburada Liste,Trendyol Liste|85.0000";

    [PostgreSqlFact]
    public async Task TheProductList_ListsCountsAndPagesEveryFilterAndSort_AsToday()
    {
        var seed = await SeedAsync("k7a");
        var other = await SeedAsync("k7b");

        var lists = await ListsAsync(seed.TenantId);
        var dump = Environment.GetEnvironmentVariable("K7_LIST_GOLDEN_DUMP");
        if (dump is not null) await File.WriteAllTextAsync(dump, lists);

        await using (var db = fixture.CreateContext())
        {
            ICatalogService catalog = Catalog(db);
            var summary = await catalog.ProductSummaryAsync(seed.TenantId, CancellationToken.None);
            var summaryLine = $"{summary.TotalCount}|{summary.ActiveCount}|{summary.OutOfStockCount}|{summary.LowStockCount}|{string.Join(",", summary.Platforms)}|{summary.TotalUnits.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
            if (dump is not null) await File.WriteAllTextAsync(dump + ".summary", summaryLine);
            Assert.Equal(ExpectedSummary, summaryLine);
            Assert.Equal(ExpectedLists.ReplaceLineEndings("\n"), lists);
            // Another tenant with the same cards lists the same and never adds to this tenant's counts.
            Assert.Equal(lists, await ListsAsync(other.TenantId));
            // A cursor that cannot be read is refused, not read as the first page.
            await Assert.ThrowsAsync<ArgumentException>(() => catalog.ListProductsAsync(seed.TenantId, 2, "not-a-cursor", null, null, null, null, null, CancellationToken.None));
            await Assert.ThrowsAsync<ArgumentException>(() => catalog.ListProductsAsync(seed.TenantId, 2, "not-a-cursor", null, null, null, null, ProductCatalogSort.PriceAscending, CancellationToken.None));
        }

        // A stored link that does not follow the model-code rule (a link that failed after its save): the list groups by the
        // rule in the database (PostgreSqlProductListPagingTests pins that such a link turns the rule check off) and answers
        // exactly as before.
        await using (var db = fixture.CreateContext())
            await ModelLinkTestStates.PutOnOwnModelAsync(db, seed.TenantId, seed.Cards["LS100 Mavi"]);
        Assert.Equal(lists, await ListsAsync(seed.TenantId));
    }
}
