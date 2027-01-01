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
public sealed partial class ProductSendVatRatePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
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

    // The owner's two ways to change a KDV beside the editor, a file and Toplu Değer Ata: the stores' rows keep the old rate (10; pinned by
    // ProductTransferApplyCharacterization and the bulk field test) and every create and update request carries the new one.
    [PostgreSqlTheory]
    [InlineData("file")]
    [InlineData("bulk")]
    public async Task AKdvChangedByAFileOrInBulk_ReachesEverySend_ThoughTheOffersKeepTheOldOne(string way)
    {
        var seeded = await ModelComposerGoldenPostgreSqlTests.SeedAsync(fixture, "same");
        var (tenantId, cardId) = (seeded.Tenant.Id, seeded.Cards[0].Id);
        async Task<List<(string Send, string[] Rates)>> SentRatesAsync() =>
            [.. (await ModelComposerGoldenPostgreSqlTests.PayloadsAsync(fixture, seeded)).Select(x => (x[..x.IndexOf(':', StringComparison.Ordinal)], SentRate().Matches(x).Select(m => m.Groups[1].Value).Distinct().ToArray())).Where(x => x.Item2.Length > 0)];
        var before = await SentRatesAsync();
        // The publication and the update of three colours on the five marketplaces that take a KDV.
        Assert.Equal(30, before.Count);
        Assert.All(before, x => Assert.Equal(["10"], x.Rates));

        await using (var db = fixture.CreateContext())
        {
            if (way == "file")
            {
                var version = await db.Products.Where(x => x.Id == cardId).Select(x => x.Version).SingleAsync();
                var applied = await new ProductTransferService(db, fixture.TimeProvider).ApplyAsync(tenantId, Guid.CreateVersion7(),
                    new ApplyProductTransferCommand([], [new ProductTransferProductChange(cardId, version, null, 20m)]), $"vat-send-{Guid.NewGuid():N}", CancellationToken.None);
                Assert.True(applied.Succeeded, applied.Error?.Message);
            }
            else
            {
                using var cache = new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());
                var set = await CatalogServiceGraph.Create(db, null!, new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), fixture.TimeProvider, cache)
                    .BulkSetFieldAsync(tenantId, new BulkProductFieldCommand([cardId], BulkProductFields.VatRate, "20", Overwrite: true), CancellationToken.None, Guid.CreateVersion7(), "vat-send");
                Assert.True(set.Succeeded, set.Error?.Message);
            }
        }

        await using var check = fixture.CreateContext();
        Assert.Equal([10m], await check.ChannelOffers.Where(x => x.TenantId == tenantId).Select(x => x.VatRate!.Value).Distinct().ToListAsync());
        var after = await SentRatesAsync();
        Assert.Equal(before.Select(x => x.Send), after.Select(x => x.Send));
        Assert.All(after, x => Assert.Equal(["20"], x.Rates));
    }

    // The rate as each marketplace names it (vatRate, tax_vat_rate, kdv) in a payload serialized twice.
    [System.Text.RegularExpressions.GeneratedRegex(@"(?:vatRate|vat_rate|kdv)\\u0022:(?:\\u0022)?(\d+)")]
    private static partial System.Text.RegularExpressions.Regex SentRate();

    // Trendyol's and Shopify's updates of other fields need no rate; every send that names the KDV stops and asks for it.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL", "publication")]
    [InlineData("HEPSIBURADA", "publication")]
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

    // An update that carries no KDV is not stopped by an empty one: PttAVM takes the picked fields alone, Hepsiburada's dispatch time
    // goes in a request of its own. The price kept without VAT, unknown without the rate, does not stop them either.
    [PostgreSqlTheory]
    [InlineData("PTTAVM", "INCLUDED")]
    [InlineData("PTTAVM", "EXCLUDED")]
    [InlineData("HEPSIBURADA", "INCLUDED")]
    public async Task AnUpdateWithoutTheRate_GoesForAModelWithoutOne(string platform, string vatInclusion)
    {
        var seeded = await SeedAsync(platform);
        var (tenantId, productId, connectionId) = (seeded.Tenant.Id, seeded.Cards[0].Id, seeded.Connections[0].Id);
        await using var db = fixture.CreateContext();
        await db.ProductModels.Where(x => x.TenantId == tenantId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.VatRate, (decimal?)null));
        await db.ChannelOffers.Where(x => x.TenantId == tenantId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.VatInclusion, vatInclusion));
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build();
        Task<ServiceResult<ProductUpdateDraft>> UpdateAsync(bool withVat) => platform == "PTTAVM"
            ? new PttAvmProductUpdateComposer(db, configuration).BuildAsync(tenantId, productId, connectionId, withVat ? [ProductUpdateFields.Description, ProductUpdateFields.VatRate] : [ProductUpdateFields.Description], CancellationToken.None)
            : new HepsiburadaProductUpdateComposer(db, configuration).BuildAsync(tenantId, productId, connectionId, CancellationToken.None, new ProductUpdateSections(false, false, Delivery: !withVat, Hepsiburada: withVat));

        var sent = await UpdateAsync(withVat: false);
        Assert.True(sent.Succeeded, sent.Error?.Message);
        Assert.DoesNotContain("vatRate", System.Text.Json.JsonSerializer.Serialize(sent.Value!.Publication), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("kdv", System.Text.Json.JsonSerializer.Serialize(sent.Value.Publication), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("VAT_RATE_REQUIRED", (await UpdateAsync(withVat: true)).Error?.Code);
    }

    // Hepsiburada's package waits for the rate and says so; the dispatch time picked beside it goes. With no dispatch time either, both
    // reasons are the answer.
    [PostgreSqlFact]
    public async Task AHepsiburadaPackageWithoutTheRate_StaysBehind_AndTheDispatchTimeGoes()
    {
        var seeded = await SeedAsync("HEPSIBURADA");
        var (tenantId, productId, connectionId) = (seeded.Tenant.Id, seeded.Cards[0].Id, seeded.Connections[0].Id);
        await using var db = fixture.CreateContext();
        var composer = new HepsiburadaProductUpdateComposer(db, new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        Task<ServiceResult<ProductUpdateDraft>> UpdateAsync(bool delivery = true) =>
            composer.BuildAsync(tenantId, productId, connectionId, CancellationToken.None, ProductUpdateFields.Sections(delivery ? ["WARRANTY", "DELIVERY"] : ["WARRANTY"]).Value);

        var whole = await UpdateAsync();
        Assert.True(whole.Succeeded, whole.Error?.Message);
        Assert.Null(whole.Value!.Held?.Message);
        Assert.Contains("kdv", System.Text.Json.JsonSerializer.Serialize(whole.Value.Publication), StringComparison.Ordinal);

        await db.ProductModels.Where(x => x.TenantId == tenantId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.VatRate, (decimal?)null));
        var held = await UpdateAsync();
        Assert.True(held.Succeeded, held.Error?.Message);
        Assert.Equal("Ürün bilgileri gönderilmedi, tek pakette gidiyor ve KDV Oranı girilmemiş olduğu için paket tamamlanmıyor. Yalnız Teslimat Süresi gidiyor. Ürünü açıp KDV Oranı seçip kaydedin.", held.Value!.Held?.Message);
        Assert.Contains("WARRANTY", held.Value.Held!.Fields);
        Assert.DoesNotContain("kdv", System.Text.Json.JsonSerializer.Serialize(held.Value.Publication), StringComparison.Ordinal);
        Assert.Equal(whole.Value.Publication.ApprovedDeliveryPayloadJson, held.Value.Publication.ApprovedDeliveryPayloadJson);
        Assert.Equal("VAT_RATE_REQUIRED", (await UpdateAsync(delivery: false)).Error?.Code);

        await db.ProductModels.Where(x => x.TenantId == tenantId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.DeliveryDays, (int?)null));
        var neither = (await UpdateAsync()).Error;
        Assert.Equal("VAT_RATE_REQUIRED", neither?.Code);
        Assert.Contains("KDV Oranı girilmemiş", neither!.Message, StringComparison.Ordinal);
        Assert.Contains(RequiredAttributeGaps.DeliveryEmptyMessage, neither.Message, StringComparison.Ordinal);
    }

    // Ürün Adı and Açıklama from the product's editor go to Hepsiburada in a narrow request that carries no rate, so a model
    // without one does not hold them; and what does stay behind carries the rate's own code for a caller that cannot show it.
    [PostgreSqlFact]
    public async Task AHepsiburadaNarrowNameAndDescription_GoForAModelWithoutTheRate()
    {
        var seeded = await SeedAsync("HEPSIBURADA");
        var (tenantId, productId, connectionId) = (seeded.Tenant.Id, seeded.Cards[0].Id, seeded.Connections[0].Id);
        await using var db = fixture.CreateContext();
        await db.ProductModels.Where(x => x.TenantId == tenantId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.VatRate, (decimal?)null));
        var composer = new HepsiburadaProductUpdateComposer(db, new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        var sections = ProductUpdateFields.Sections([ProductUpdateFields.Title, ProductUpdateFields.Description]).Value!;
        Assert.NotNull(sections.HepsiburadaNarrow);

        var narrow = await composer.BuildAsync(tenantId, productId, connectionId, CancellationToken.None, sections);
        Assert.True(narrow.Succeeded, narrow.Error?.Message);
        Assert.Null(narrow.Value!.Held);
        var sent = System.Text.Json.JsonSerializer.Serialize(narrow.Value.Publication);
        Assert.Contains("merchantSku", sent, StringComparison.Ordinal);
        Assert.DoesNotContain("kdv", sent, StringComparison.OrdinalIgnoreCase);

        var held = await composer.BuildAsync(tenantId, productId, connectionId, CancellationToken.None, ProductUpdateFields.Sections(["WARRANTY", "DELIVERY"]).Value);
        Assert.Equal("VAT_RATE_REQUIRED", held.Value!.Held!.Code);
    }

    [PostgreSqlTheory]
    [InlineData("N11", "INCLUDED")]
    [InlineData("N11", "EXCLUDED")]
    [InlineData("PAZARAMA", "EXCLUDED")]
    [InlineData("PTTAVM", "EXCLUDED")]
    public async Task APublicationWithoutTheRate_NamesTheRate(string platform, string vatInclusion)
    {
        var seeded = await SeedAsync(platform);
        await using (var db = fixture.CreateContext())
        {
            // Not on the store yet: a variant linked there would stop the publication before its price is read.
            await db.MarketplaceVariantLinks.Where(x => x.TenantId == seeded.Tenant.Id).ExecuteDeleteAsync();
            await db.ChannelListingVariants.Where(x => x.TenantId == seeded.Tenant.Id).ExecuteDeleteAsync();
            await db.ChannelOffers.Where(x => x.TenantId == seeded.Tenant.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.VatInclusion, vatInclusion));
        }
        async Task<string> PublicationAsync() => (await ModelComposerGoldenPostgreSqlTests.PayloadsAsync(fixture, seeded)).First(x => x.StartsWith($"{platform} card0 publication: ", StringComparison.Ordinal));
        var before = await PublicationAsync();
        Assert.True(before.Contains("\"Succeeded\":true", StringComparison.Ordinal), before);

        await using (var db = fixture.CreateContext())
            await db.ProductModels.Where(x => x.TenantId == seeded.Tenant.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.VatRate, (decimal?)null));

        Assert.Contains("\"VAT_RATE_REQUIRED\"", await PublicationAsync(), StringComparison.Ordinal);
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

    // One size whose price cannot be told holds the whole PttAVM product, stock included: the other size, priced with VAT, waits too.
    [PostgreSqlFact]
    public async Task APttAvmPriceOfUnknownVat_HoldsTheProductsOtherSizes_AndSaysSo()
    {
        var seeded = await SeedAsync("PTTAVM");
        var (tenantId, connectionId, cardId) = (seeded.Tenant.Id, seeded.Connections[0].Id, seeded.Cards[0].Id);
        await using var db = fixture.CreateContext();
        var variants = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && x.ProductId == cardId).OrderBy(x => x.Id).ToListAsync();
        foreach (var variant in variants)
            db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, VariantId = variant.Id, ExternalId = variant.Barcode!, Version = 1 });
        db.MarketplaceProductLinks.Add(new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ProductId = cardId, ExternalId = "1523", ExternalCode = "MZ300", Version = 1 });
        await db.SaveChangesAsync();
        await db.ProductModels.Where(x => x.TenantId == tenantId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.VatRate, (decimal?)null));
        await db.ChannelOffers.Where(x => x.ConnectionId == connectionId && x.VariantId == variants[0].Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.VatInclusion, "EXCLUDED").SetProperty(x => x.FollowsPanelPrice, false));

        var composer = new PriceInventoryComposer(db);
        var build = await composer.BuildAsync(tenantId, connectionId, new() { Automatic = true }, CancellationToken.None);

        Assert.False(build.Succeeded);
        var held = Assert.Single(composer.InvalidOffers);
        Assert.Equal(variants[0].Id, held.VariantId);
        Assert.Equal($"'{variants[0].Sku}' PttAVM'ye gönderilmedi: fiyat KDV hariç ve ürün modelinin KDV oranı girilmemiş. Ürünü açıp KDV Oranı seçip kaydedin. Stok da gönderilmedi; aynı ürünün diğer bedenleri de bekliyor.", held.Message);
    }

    private async Task<ModelComposerGoldenPostgreSqlTests.Seeded> SeedAsync(string platform)
    {
        var all = await ModelComposerGoldenPostgreSqlTests.SeedAsync(fixture, "same");
        return all with { Connections = [.. all.Connections.Where(x => x.PlatformCode == platform)] };
    }
}
