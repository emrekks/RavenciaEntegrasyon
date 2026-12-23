using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// The KDV rate every marketplace request carries is the product model's (OfferModelVat): an offer keeps the rate it was opened or
// imported with, and a KDV given to the model (editor, Toplu Değer Ata, Excel) never reaches it. A model without a rate stops
// what needs one and asks for it; the stock goes on.
[Collection("postgres-integration")]
public sealed class ProductSendVatRatePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlTheory]
    [InlineData("TRENDYOL")]
    [InlineData("HEPSIBURADA")]
    [InlineData("N11")]
    [InlineData("PAZARAMA")]
    [InlineData("PTTAVM")]
    [InlineData("SHOPIFY")]
    public async Task ProductSends_CarryTheModelsVatRate_WhateverTheOfferHolds(string platform)
    {
        var seeded = await SeedAsync(platform);
        var before = await ModelComposerGoldenPostgreSqlTests.PayloadsAsync(fixture, seeded);
        Assert.Contains(before, x => x.Contains("\"Succeeded\":true", StringComparison.Ordinal));

        // Another rate, and none (an import that could not tell it).
        foreach (var held in new decimal?[] { 0m, null })
        {
            await using (var db = fixture.CreateContext())
                await db.ChannelOffers.Where(x => x.TenantId == seeded.Tenant.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.VatRate, held));
            Assert.Equal(before, await ModelComposerGoldenPostgreSqlTests.PayloadsAsync(fixture, seeded));
        }
    }

    // Trendyol's and Shopify's updates of other fields need no rate; every send that names the KDV stops and asks for it.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL", "publication")]
    [InlineData("HEPSIBURADA", "publication")]
    [InlineData("HEPSIBURADA", "update")]
    [InlineData("N11", "update")]
    [InlineData("PAZARAMA", "publication")]
    [InlineData("PAZARAMA", "update")]
    [InlineData("PTTAVM", "publication")]
    [InlineData("PTTAVM", "update")]
    public async Task ASendThatNeedsTheRate_StopsAndAsksForIt_WhenTheModelHasNone(string platform, string send)
    {
        var seeded = await SeedAsync(platform);
        async Task<string> FirstAsync() => (await ModelComposerGoldenPostgreSqlTests.PayloadsAsync(fixture, seeded)).First(x => x.StartsWith($"{platform} card0 {send}: ", StringComparison.Ordinal));
        var before = await FirstAsync();
        Assert.True(before.Contains("\"Succeeded\":true", StringComparison.Ordinal), before);

        // The offers still hold 10: it is not sent instead.
        await using (var db = fixture.CreateContext())
            await db.ProductModels.Where(x => x.TenantId == seeded.Tenant.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.VatRate, (decimal?)null));

        var refused = await FirstAsync();
        Assert.Contains("\"Succeeded\":false", refused, StringComparison.Ordinal);
        Assert.Contains("VAT_RATE_REQUIRED", refused, StringComparison.Ordinal);
    }

    // PttAVM's price-stock request carries the KDV beside the price: the model's. A model without one leaves it out (PttAVM keeps
    // the rate it holds) and the stock still goes; a KDV change on the model alone sends nothing.
    [PostgreSqlFact]
    public async Task ThePttAvmPriceStockRequest_CarriesTheModelsRate_AndAModelChangeAloneSendsNothing()
    {
        var seeded = await SeedAsync("PTTAVM");
        var connection = Assert.Single(seeded.Connections);
        var card = seeded.Cards[0];
        await using var db = fixture.CreateContext();
        foreach (var variant in await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == seeded.Tenant.Id && x.ProductId == card.Id).ToListAsync())
            db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = seeded.Tenant.Id, ConnectionId = connection.Id, VariantId = variant.Id, ExternalId = variant.Barcode!, Version = 1 });
        db.MarketplaceProductLinks.Add(new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = seeded.Tenant.Id, ConnectionId = connection.Id, ProductId = card.Id, ExternalId = "1523", ExternalCode = "MZ300", Version = 1 });
        await db.SaveChangesAsync();
        var offers = db.ChannelOffers.Where(x => x.TenantId == seeded.Tenant.Id);
        await offers.ExecuteUpdateAsync(setters => setters.SetProperty(x => x.VatRate, 0m));
        async Task<ServiceResult<PriceInventoryDraft>> BuildAsync() => await new PriceInventoryComposer(db).BuildAsync(seeded.Tenant.Id, connection.Id, new() { Automatic = true }, CancellationToken.None);
        async Task ModelRateAsync(decimal? rate) => await db.ProductModels.Where(x => x.TenantId == seeded.Tenant.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.VatRate, rate));

        var build = await BuildAsync();
        Assert.True(build.Succeeded, build.Error?.Message);
        Assert.Equal(10m, Assert.Single(PttAvmPriceInventoryRules.Items(build.Value!.PayloadJson)!).VatRate);

        await ModelRateAsync(null);
        await offers.ExecuteUpdateAsync(setters => setters.SetProperty(x => x.VatRate, (decimal?)null));
        var unknown = await BuildAsync();
        Assert.True(unknown.Succeeded, unknown.Error?.Message);
        var item = Assert.Single(PttAvmPriceInventoryRules.Items(unknown.Value!.PayloadJson)!);
        Assert.Null(item.VatRate);
        Assert.Equal([5, 5], item.Variants!.Select(x => x.Quantity));

        await offers.ExecuteUpdateAsync(setters => setters.SetProperty(x => x.VatRate, 0m));
        foreach (var line in build.Value.Lines)
            await offers.Where(x => x.Id == line.OfferId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastPriceHash, line.PriceHash).SetProperty(x => x.LastStockProjectionVersion, line.ProjectionVersion));
        await ModelRateAsync(20m);
        Assert.Equal("NO_EXTERNAL_CHANGES", (await BuildAsync()).Error?.Code);
    }

    private async Task<ModelComposerGoldenPostgreSqlTests.Seeded> SeedAsync(string platform)
    {
        var all = await ModelComposerGoldenPostgreSqlTests.SeedAsync(fixture, "same");
        return all with { Connections = [.. all.Connections.Where(x => x.PlatformCode == platform)] };
    }
}
