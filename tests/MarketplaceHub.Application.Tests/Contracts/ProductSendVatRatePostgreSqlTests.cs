using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// Scan of 22 Dec 2026 (L19-1): the KDV rate is the model's (one of its eight fields); an offer keeps the rate it was opened or
// imported with and a KDV given to the model never reaches it (live: 24 offers at 0 under a 10 % model). Every product create and
// update must build the same request whatever the offer holds.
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
        var all = await ModelComposerGoldenPostgreSqlTests.SeedAsync(fixture, "same");
        var seeded = all with { Connections = [.. all.Connections.Where(x => x.PlatformCode == platform)] };
        var before = await ModelComposerGoldenPostgreSqlTests.PayloadsAsync(fixture, seeded);
        Assert.Contains(before, x => x.Contains("\"Succeeded\":true", StringComparison.Ordinal));

        await using (var db = fixture.CreateContext())
            await db.ChannelOffers.Where(x => x.TenantId == seeded.Tenant.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.VatRate, 0m));

        Assert.Equal(before, await ModelComposerGoldenPostgreSqlTests.PayloadsAsync(fixture, seeded));
    }
}
