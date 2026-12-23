using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The VAT a catalog import gives an offer: the model's, whatever the marketplace or the offer says; without one the marketplace's,
// else the offer's as it was, else unknown (null), never 0.
public sealed class CatalogImportVatTests
{
    [Fact]
    public void The_models_vat_wins_over_the_marketplaces_and_the_offers()
    {
        Assert.Equal(10m, CatalogImportService.CatalogOfferVatRate(model: 10m, remote: null, offer: 20m));
        Assert.Equal(10m, CatalogImportService.CatalogOfferVatRate(model: 10m, remote: 0m, offer: 0m));
    }

    [Fact]
    public void Without_a_model_vat_the_reported_one_is_taken_else_the_offers_stays()
    {
        Assert.Equal(10m, CatalogImportService.CatalogOfferVatRate(model: null, remote: 10m, offer: 20m));
        // A rate that cannot be one is unknown, not 0.
        Assert.Equal(20m, CatalogImportService.CatalogOfferVatRate(model: null, remote: -1m, offer: 20m));
        Assert.Null(CatalogImportService.CatalogOfferVatRate(model: null, remote: -1m, offer: null));
        Assert.Equal(20m, CatalogImportService.CatalogOfferVatRate(model: null, remote: null, offer: 20m));
    }

    [Fact]
    public void A_vat_nobody_gives_stays_unknown_never_zero()
    {
        Assert.Null(CatalogImportService.CatalogOfferVatRate(model: null, remote: null, offer: null));
    }
}

// ISLEYICI-2, the raw import / mapping path (SeedChannelOfferAsync): a new offer takes the model's VAT, else the
// marketplace's, else none (unknown) with the one OFFER_VAT_UNKNOWN issue of the connection.
[Collection("postgres-integration")]
public sealed class CatalogImportVatPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task A_new_imported_offer_takes_the_models_then_the_remote_vat_and_reports_only_an_unknown_one()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"vat-seed-{Guid.NewGuid():N}", DisplayName = "vat", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connectionId = Guid.CreateVersion7();
        var withVat = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "Bluz", Description = "Penye", VatRate = 10m, Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        var withoutVat = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "Etek", Description = "Penye", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        ProductVariant Variant(Product product, string code) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = code, SkuNormalized = code, Barcode = code, BarcodeNormalized = code, OptionSignature = code, CreatedAt = now, UpdatedAt = now };
        var carded = Variant(withVat, $"VS-{Guid.NewGuid():N}"[..16]);
        var bare = Variant(withoutVat, $"VB-{Guid.NewGuid():N}"[..16]);
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.Products.AddRange(withVat, withoutVat);
            seed.ProductVariants.AddRange(carded, bare);
            await seed.SaveChangesAsync();
        }
        try
        {
            await using var db = fixture.CreateContext();
            var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!,
                new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), fixture.TimeProvider);

            Assert.Equal(20m, await processor.NewImportedOfferVatRateAsync(tenant.Id, connectionId, bare.Id, 20m, CancellationToken.None));
            Assert.Equal(10m, await processor.NewImportedOfferVatRateAsync(tenant.Id, connectionId, carded.Id, 0m, CancellationToken.None));
            Assert.Equal(10m, await processor.NewImportedOfferVatRateAsync(tenant.Id, connectionId, carded.Id, null, CancellationToken.None));
            Assert.Empty(db.OperationalIssues.Local);
            Assert.Null(await processor.NewImportedOfferVatRateAsync(tenant.Id, connectionId, bare.Id, null, CancellationToken.None));
            Assert.Null(await processor.NewImportedOfferVatRateAsync(tenant.Id, connectionId, bare.Id, null, CancellationToken.None));
            var issue = Assert.Single(db.OperationalIssues.Local);
            Assert.Equal("OFFER_VAT_UNKNOWN", issue.Code);
            Assert.DoesNotContain("%0", issue.Summary, StringComparison.Ordinal);
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.OperationalIssues.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.IntegrationOutboxEvents.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.ProductVariants.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.Products.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.Tenants.Where(x => x.Id == tenant.Id).ExecuteDeleteAsync();
        }
    }

    // A panel price that reaches an offer kept without VAT whose rate is unknown: what the marketplace holds cannot be told, so
    // nothing is kept as known (before: 0).
    [PostgreSqlFact]
    public async Task A_repriced_offer_of_unknown_vat_keeps_no_known_price()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"vat-reprice-{Guid.NewGuid():N}", DisplayName = "vat", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var store = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "N11", Environment = "PRODUCTION", DisplayName = "N11", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}" };
        var card = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "Etek", Description = "Penye", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        var code = $"VR-{Guid.NewGuid():N}"[..16];
        var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = card.Id, Sku = code, SkuNormalized = code, OptionSignature = code, CreatedAt = now, UpdatedAt = now };
        var offer = new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = store.Id, VariantId = variant.Id, ListPrice = 100m, SalePrice = 100m, Currency = "TRY", VatRate = null, VatInclusion = "EXCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE", FollowsPanelPrice = true };
        await using (var seed = fixture.CreateContext())
        {
            seed.AddRange(tenant, store, card, variant, offer);
            await seed.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        var repriced = await PanelPriceOffers.RepriceFollowersAsync(db, tenant.Id, new Dictionary<Guid, PanelPriceOffers.PanelPriceChange> { [variant.Id] = new(120m, null, 120m, null, true) }, new HashSet<Guid>(), "test", "SYSTEM:TEST", now, CancellationToken.None, keepSendMarks: true);

        var moved = Assert.Single(repriced);
        Assert.Equal((120m, (decimal?)null, (decimal?)null), (moved.SalePrice, moved.LastSentSalePrice, moved.LastSentListPrice));
    }
}
