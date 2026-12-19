using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Trendyol.Mapping;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// From Trendyol's approved list to the card's listing profile (CardAttributeReads, owner decision 19 Dec 2026): a page read goes
// through the adapter's mapper and the recorder, and what the profiles hold is pinned in a golden. Then: an unchanged list moves
// only the read time (no new JSON, no Version), an older read never puts a newer one back, a product with a linked variant the
// page did not show keeps its last read, and a card still waiting for approval records nothing.
[Collection("postgres-integration")]
public sealed class CardAttributeReadsPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset FirstRead = new(2026, 12, 19, 1, 30, 0, TimeSpan.Zero);

    [PostgreSqlFact]
    public async Task ApprovedListRecordsEachCardsFields()
    {
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"cattr-{Guid.NewGuid():N}"[..30], DisplayName = "card-attributes", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "PRODUCTION", DisplayName = "Trendyol", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}", Version = 1 };
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        var products = new Dictionary<string, Product>();
        var profiles = new Dictionary<string, Guid>();
        var variantOrder = 0;
        ProductVariant Variant(Product product, string barcode, string? health = null)
        {
            var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = $"SKU-{barcode}", SkuNormalized = $"SKU-{barcode}", Barcode = barcode, BarcodeNormalized = barcode, ModelCode = product.Title, OptionSignature = $"-{++variantOrder}", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now, Version = 1 };
            db.ProductVariants.Add(variant);
            db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = variant.Id, ExternalId = barcode, ExternalBarcode = barcode, ExternalSku = variant.Sku, HealthStatus = health, Version = 1 });
            return variant;
        }
        void Card(string name, params string[] barcodes)
        {
            var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = name, Description = "", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now, Version = 1 };
            db.Products.Add(product);
            products[name] = product;
            var profile = new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ProductId = product.Id, Enabled = true, DesiredStatus = "ACTIVE", ActualStatus = "UNKNOWN", Source = ChannelListingProfileSource.MarketplaceImport, Version = 1 };
            db.ChannelListingProfiles.Add(profile);
            profiles[name] = profile.Id;
            foreach (var barcode in barcodes) Variant(product, barcode);
        }
        Card("CARD-ATTR-1", "0000000090011", "0000000090012");
        Card("CARD-ATTR-2", "0000000090021");
        Card("CARD-ATTR-3", "0000000090031");
        // A size Trendyol no longer lists (its link NOT_FOUND) does not keep the card from being read.
        Variant(products["CARD-ATTR-1"], "0000000090013", "NOT_FOUND");
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var page = TrendyolJsonMapper.CatalogProducts(ContractFixture.Read("Trendyol/products-approved-card-attributes.json")).Items;
        async Task<Dictionary<string, (string? Json, DateTimeOffset? ReadAt, long Version)>> Stored() =>
            (await db.ChannelListingProfiles.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToListAsync())
                .ToDictionary(x => profiles.Single(pair => pair.Value == x.Id).Key, x => (x.RemoteAttributesJson, x.RemoteAttributesReadAt, x.Version));

        var written = await CardAttributeReads.RecordAsync(db, tenant.Id, connection.Id, connection.PlatformCode, page, FirstRead, CancellationToken.None);
        var first = await Stored();
        // One line per card (field:value, "text" for a free-text value), so the golden stays small.
        ContractFixture.MatchesGolden("Trendyol/products-approved-card-attributes.golden.json", first.OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(x => $"{x.Key} v{x.Value.Version} read {x.Value.ReadAt?.ToString("O", System.Globalization.CultureInfo.InvariantCulture) ?? "never"}: "
                + (CardAttributeReads.Parse(x.Value.Json) is { } fields ? string.Join(" ", fields.Select(field => $"{field.Id}:{field.ValueId ?? "text"}")) : "unread"))
            .Prepend($"written {written}").ToList());

        // The next night reads the same list: only the read time moves.
        var secondRead = FirstRead.AddDays(1);
        await CardAttributeReads.RecordAsync(db, tenant.Id, connection.Id, connection.PlatformCode, page, secondRead, CancellationToken.None);
        var second = await Stored();
        Assert.Equal(first["CARD-ATTR-1"].Json, second["CARD-ATTR-1"].Json);
        Assert.Equal(secondRead, second["CARD-ATTR-1"].ReadAt);
        Assert.Equal(1, second["CARD-ATTR-1"].Version);
        Assert.Null(second["CARD-ATTR-3"].ReadAt);

        // An older read (a slow import finishing after the night's run) never puts the newer one back.
        var changed = page.Select(card => card with { RawJson = card.RawJson.Replace("\"attributeValueId\": 2873", "\"attributeValueId\": 2874", StringComparison.Ordinal) }).ToList();
        await CardAttributeReads.RecordAsync(db, tenant.Id, connection.Id, connection.PlatformCode, changed, FirstRead.AddHours(1), CancellationToken.None);
        Assert.Equal(second["CARD-ATTR-1"], (await Stored())["CARD-ATTR-1"]);

        // A second size linked on Trendyol that this page does not show: the card keeps its last read.
        Variant(products["CARD-ATTR-2"], "0000000090022");
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var thirdRead = secondRead.AddDays(1);
        await CardAttributeReads.RecordAsync(db, tenant.Id, connection.Id, connection.PlatformCode, changed, thirdRead, CancellationToken.None);
        var third = await Stored();
        Assert.Equal(second["CARD-ATTR-2"], third["CARD-ATTR-2"]);
        Assert.Equal(thirdRead, third["CARD-ATTR-1"].ReadAt);
        Assert.Contains(CardAttributeReads.Parse(third["CARD-ATTR-1"].Json)!, field => field is { Id: "296", ValueId: "2874" });

        // A card still waiting for approval holds nothing live: nothing is recorded.
        var pending = page.Select(card => card with { IsPendingApproval = true }).ToList();
        Assert.Equal(0, await CardAttributeReads.RecordAsync(db, tenant.Id, connection.Id, connection.PlatformCode, pending, thirdRead.AddDays(1), CancellationToken.None));
        // Another marketplace records nothing either.
        Assert.Equal(0, await CardAttributeReads.RecordAsync(db, tenant.Id, connection.Id, "HEPSIBURADA", page, thirdRead.AddDays(1), CancellationToken.None));
        await transaction.RollbackAsync();
    }
}
