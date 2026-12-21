using System.Globalization;
using System.Text.Json;
using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The price an accepted product create carried counts as sent (CreatedOfferPrices; owner question of 22 Dec 2026): without it
// the retry pass held the price of every variant the panel had just published as a first-ever one.
public sealed partial class FullStockReconcilePostgreSqlTests
{
    private const string CreateHash = "create-hash";
    private static DateTimeOffset CreateSent => Start.AddHours(-2);

    // Card A (sizes S and M, 500/600) published by the panel: its create job (answers per size: status and reason), its listing rows
    // live, its links made by the approval, its stock due. Card B is left out of the store.
    private async Task PublishCardAAsync(Seed seed, string platform, string status = JobVariantResultPolicy.Sent, string? reason = null, decimal payloadSale = 500m, decimal payloadList = 600m)
    {
        var tenantId = seed.Run.Tenant.Id;
        var connectionId = seed.Run.Connection.Id;
        await using var db = fixture.CreateContext();
        var b = seed.Variants["B-S"];
        await db.ChannelOffers.Where(x => x.TenantId == tenantId && x.VariantId == b).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, "PASSIVE"));
        await db.ChannelOffers.Where(x => x.TenantId == tenantId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastPriceHash, (string?)null).SetProperty(x => x.LastStockProjectionVersion, (long?)null)
            .SetProperty(x => x.LastSentCode, (string?)null).SetProperty(x => x.LastSentQuantity, (decimal?)null).SetProperty(x => x.LastSentSalePrice, (decimal?)null).SetProperty(x => x.LastSentListPrice, (decimal?)null).SetProperty(x => x.LastSentAt, (DateTimeOffset?)null));
        var variants = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && x.ProductId == seed.CardA).OrderBy(x => x.Barcode).ToListAsync();
        var profile = new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ProductId = seed.CardA, Enabled = true, DesiredStatus = "LIVE", ActualStatus = "LIVE" };
        db.ChannelListingProfiles.Add(profile);
        var jobId = Guid.CreateVersion7();
        var payload = new ProductPublicationJobPayload(jobId, seed.CardA, profile.Id, "POLL", CreateHash, CreatePayload(platform, variants, payloadSale, payloadList), "create-op", CreateSent);
        db.IntegrationJobs.Add(new IntegrationJob { Id = jobId, TenantId = tenantId, ConnectionId = connectionId, JobType = MarketplaceJobTypes.ProductCreate, ResourceType = "PRODUCT", OperationType = "CREATE", TriggerType = "MANUAL", PayloadJson = JsonSerializer.Serialize(payload), PayloadVersion = 1, PayloadHash = CreateHash, JobDedupKey = $"product-create:{connectionId:N}:{seed.CardA:N}:{CreateHash}", EffectIdempotencyKey = $"create:{jobId:N}", Status = JobStatus.Succeeded, CorrelationId = "create", CreatedAt = CreateSent.AddMinutes(-1), Version = 1 });
        foreach (var variant in variants)
        {
            db.ChannelListingVariants.Add(new ChannelListingVariant { Id = Guid.CreateVersion7(), TenantId = tenantId, ProfileId = profile.Id, VariantId = variant.Id, ExternalSku = variant.Sku, ExternalBarcode = variant.Barcode, DesiredStatus = "LIVE", ActualStatus = "LIVE" });
            db.MarketplaceListingStates.Add(new MarketplaceListingState { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, VariantId = variant.Id, DesiredStatus = "LIVE", ActualStatus = "LIVE", PayloadHash = CreateHash });
            db.JobVariantResults.Add(new JobVariantResult { Id = Guid.CreateVersion7(), TenantId = tenantId, JobId = jobId, VariantId = variant.Id, Barcode = variant.Barcode!, Status = status, Reason = reason, RecordedAt = CreateSent });
            var offer = await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.VariantId == variant.Id);
            db.ChannelPriceHistory.Add(new ChannelPriceHistory { Id = Guid.CreateVersion7(), TenantId = tenantId, OfferId = offer.Id, PriceVersion = offer.PriceVersion, ListPrice = 600m, SalePrice = 500m, Currency = "TRY", Reason = "TEST", ActorSource = "TEST", EffectiveAt = CreateSent.AddDays(-1) });
        }
        await db.SaveChangesAsync();
    }

    private static string CreatePayload(string platform, IReadOnlyList<ProductVariant> variants, decimal sale, decimal list) => platform switch
    {
        "TRENDYOL" => JsonSerializer.Serialize(new { items = variants.Select(x => new { barcode = x.Barcode, listPrice = list, salePrice = sale, quantity = 3 }) }),
        "HEPSIBURADA" => JsonSerializer.Serialize(variants.Select(x => new { attributes = new { merchantSku = x.Sku, price = sale.ToString("0.00", CultureInfo.GetCultureInfo("tr-TR")), stock = "3" } })),
        "N11" => JsonSerializer.Serialize(new { payload = new { integrator = "i", skus = variants.Select(x => new { stockCode = x.Sku, salePrice = sale, listPrice = list, quantity = 3 }) } }),
        "PAZARAMA" => JsonSerializer.Serialize(new { products = variants.Select(x => new { code = x.Barcode, listPrice = list, salePrice = sale, stockCount = 3 }) }),
        "PTTAVM" => JsonSerializer.Serialize(new { barcode = "PARENT", name = "Kazak", longDescription = "d", categoryId = "1", productCode = "p", priceWithVat = sale, vatRate = 10, quantity = 6, desi = 1, images = new[] { "https://cdn.test/a.jpg" }, variants = variants.Select((x, index) => new { barcode = x.Barcode, color = "Renk", size = $"{index}", quantity = 3 }) }),
        "SHOPIFY" => JsonSerializer.Serialize(new { variants = variants.Select(x => new { sku = x.Sku, price = sale.ToString("0.00", CultureInfo.InvariantCulture), compareAtPrice = list.ToString("0.00", CultureInfo.InvariantCulture), inventoryQuantity = 3 }) }),
        _ => throw new ArgumentOutOfRangeException(nameof(platform), platform, null)
    };

    private async Task<int> RecordAsync(Seed seed, string? readJson = null, string hash = CreateHash)
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var recorded = await CreatedOfferPrices.RecordAsync(db, seed.Run.Tenant.Id, seed.Run.Connection.Id, seed.CardA, hash,
            [new(seed.Variants["A-S"], readJson), new(seed.Variants["A-M"], readJson)], CancellationToken.None);
        await transaction.CommitAsync();
        return recorded;
    }

    private async Task<ChannelOffer> OfferAsync(Seed seed, string key)
    {
        await using var db = fixture.CreateContext();
        return await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id && x.VariantId == seed.Variants[key]);
    }

    private async Task<PriceInventoryDraft> RetryDraftAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        var build = await new PriceInventoryComposer(db).BuildAsync(seed.Run.Tenant.Id, seed.Run.Connection.Id, new() { Automatic = true, HoldFirstPrices = true }, CancellationToken.None);
        Assert.True(build.Succeeded, build.Error?.Message);
        return build.Value!;
    }

    private static string MissingReason(string platform) => ProductBatchResultPolicy.MissingReason(MarketplaceDisplayNames.Of(platform, platform));
    private const string SameRead = """{"salePrice":500,"listPrice":{"value":600}}""";

    // Every marketplace: the values the accepted create carried are the offer's last sent ones, the price mark is the current one
    // and the stock mark is left due. The retry pass then sends the stock and holds no price. Both with and without the model.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL")]
    [InlineData("HEPSIBURADA")]
    [InlineData("N11")]
    [InlineData("PAZARAMA")]
    [InlineData("PTTAVM")]
    [InlineData("SHOPIFY")]
    public async Task AnAcceptedCreate_RecordsItsPriceAsSent_AndTheRetryPassHoldsNothing(string platform)
    {
        var seed = await SeedAsync(platform);
        await PublishCardAAsync(seed, platform);
        if (platform != "PTTAVM") Assert.All((await RetryDraftAsync(seed)).Lines, line => Assert.True(line.PriceHeld));

        Assert.Equal(2, await RecordAsync(seed));
        // PTT AVM's stock per size is not known from the payload (MergeVariants).
        foreach (var key in new[] { "A-S", "A-M" })
        {
            var offer = await OfferAsync(seed, key);
            Assert.Equal((500m, platform == "PTTAVM" ? 500m : 600m, platform == "PTTAVM" ? null : 3m), (offer.LastSentSalePrice, offer.LastSentListPrice, offer.LastSentQuantity));
            Assert.NotNull(offer.LastSentCode);
            Assert.Equal(CreateSent, offer.LastSentAt);
            Assert.Equal(PriceInventoryComposer.CurrentPriceHash(platform, offer), offer.LastPriceHash);
            Assert.Null(offer.LastStockProjectionVersion);
        }
        var lines = (await RetryDraftAsync(seed)).Lines;
        Assert.Equal(2, lines.Count);
        Assert.All(lines, line => Assert.False(line.PriceHeld || line.QuantityOmitted));
        // The code recorded is the one the sends go by, so the next send compares with it.
        foreach (var line in lines) Assert.Equal((await OfferAsync(seed, line.VariantId == seed.Variants["A-S"] ? "A-S" : "A-M")).LastSentCode, line.Barcode);
        // Pazarama refuses a price equal to its own: only the stock goes.
        if (platform == "PAZARAMA") Assert.All(lines, line => Assert.True(line.PriceOmitted));

        // Recorded once: a second read of the same approval changes nothing.
        Assert.Equal(0, await RecordAsync(seed));
    }

    // The offer's model row, seeded before the approval with nothing confirmed: the first-price rule reads it too.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL")]
    [InlineData("PAZARAMA")]
    public async Task AnAcceptedCreate_ConfirmsTheModelRowToo(string platform)
    {
        var model = new OfferWriteModel(true, null, TimeSpan.FromSeconds(10)) { Mirror = true, DecideFrom = new HashSet<string>(StringComparer.Ordinal) { platform } };
        using var _ = PostgreSqlTenantIsolationFixture.UseService(model);
        var seed = await SeedAsync(platform);
        await PublishCardAAsync(seed, platform);
        await using (var db = fixture.CreateContext())
        {
            foreach (var key in new[] { "A-S", "A-M" })
            {
                var offer = await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id && x.VariantId == seed.Variants[key]);
                db.OfferWriteStates.Add(new OfferWriteState { OfferId = offer.Id, TenantId = offer.TenantId, ConnectionId = offer.ConnectionId, VariantId = offer.VariantId, PlatformCode = platform, StockMode = "SEND", StockConfirmedState = OfferConfirmedStates.None, PriceDesiredSale = 500m, PriceDesiredList = 600m, PriceKnown = true, PriceDesiredVersion = 1, PriceHoldReason = OfferHoldReasons.FirstPrice, PriceConfirmedState = OfferConfirmedStates.None, NeedsSend = true, CreatedAt = Start, UpdatedAt = Start });
            }
            await db.SaveChangesAsync();
        }
        Assert.All((await RetryDraftAsync(seed)).Lines, line => Assert.True(line.PriceHeld));

        Assert.Equal(2, await RecordAsync(seed));
        await using (var db = fixture.CreateContext())
        {
            var rows = await db.OfferWriteStates.AsNoTracking().Where(x => x.TenantId == seed.Run.Tenant.Id).ToListAsync();
            Assert.Equal(2, rows.Count);
            Assert.All(rows, row =>
            {
                Assert.Equal((500m, 600m, OfferConfirmedStates.Confirmed, null), (row.PriceConfirmedSale, row.PriceConfirmedList, row.PriceConfirmedState, row.PriceHoldReason));
                Assert.Equal((3m, OfferConfirmedStates.Confirmed), (row.StockConfirmed, row.StockConfirmedState));
                Assert.Equal(row.Code, row.PriceConfirmedCode);
            });
        }
        Assert.Equal(0, model.MirrorFailures);
        Assert.All((await RetryDraftAsync(seed)).Lines, line => Assert.False(line.PriceHeld));
    }

    // Pazarama's finished batch names no accepted code: the approval read's own price is the proof, and only when it is the same.
    [PostgreSqlTheory]
    [InlineData(SameRead, 2)]
    [InlineData("""{"salePrice":500}""", 2)]
    [InlineData("""{"salePrice":480,"listPrice":600}""", 0)]
    [InlineData("""{"salePrice":500,"listPrice":650}""", 0)]
    [InlineData("{}", 0)]
    [InlineData(null, 0)]
    public async Task APazaramaCreateItsBatchDidNotName_IsRecordedOnlyWhenTheReadShowsItsPrice(string? read, int expected)
    {
        var seed = await SeedAsync("PAZARAMA");
        await PublishCardAAsync(seed, "PAZARAMA", JobVariantResultPolicy.Pending, MissingReason("PAZARAMA"));
        Assert.Equal(expected, await RecordAsync(seed, read));
        Assert.Equal(expected == 0, (await OfferAsync(seed, "A-M")).LastSentSalePrice is null);
        Assert.All((await RetryDraftAsync(seed)).Lines, line => Assert.Equal(expected == 0, line.PriceHeld));
    }

    // Refused, unknown, already in the store, or not a create of this publication: nothing is recorded and the price stays held.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL", JobVariantResultPolicy.Rejected, "Geçersiz fiyat", CreateHash)]
    [InlineData("TRENDYOL", JobVariantResultPolicy.Pending, "Aynı barkodlu bir ürününüz bulunduğundan yeni ürün oluşturulamaz.", CreateHash)]
    [InlineData("TRENDYOL", JobVariantResultPolicy.Pending, null, CreateHash)]
    [InlineData("PAZARAMA", JobVariantResultPolicy.Rejected, "Geçersiz fiyat", CreateHash)]
    [InlineData("PAZARAMA", JobVariantResultPolicy.Pending, "Bu ürün mevcut", CreateHash)]
    [InlineData("TRENDYOL", JobVariantResultPolicy.Sent, null, "an-update's-hash")]
    public async Task ACreateThatWasNotAccepted_RecordsNothing(string platform, string status, string? reason, string hash)
    {
        var seed = await SeedAsync(platform);
        await PublishCardAAsync(seed, platform, status, reason);
        Assert.Equal(0, await RecordAsync(seed, SameRead, hash));
        var offer = await OfferAsync(seed, "A-M");
        Assert.Null(offer.LastSentSalePrice);
        Assert.Null(offer.LastPriceHash);
        Assert.All((await RetryDraftAsync(seed)).Lines, line => Assert.True(line.PriceHeld));
    }

    // A price the panel changed after the create was never sent: it stays held, so the record lets nothing new go by itself.
    [PostgreSqlFact]
    public async Task APriceChangedSinceTheCreate_IsNotRecorded_AndStaysHeld()
    {
        var seed = await SeedAsync("TRENDYOL");
        await PublishCardAAsync(seed, "TRENDYOL", payloadSale: 450m);
        Assert.Equal(0, await RecordAsync(seed));
        Assert.All((await RetryDraftAsync(seed)).Lines, line => Assert.True(line.PriceHeld));
    }

    // A newer send is never overwritten: a price already confirmed stays, and a price sent since the create, even without an
    // answer yet, leaves the offer alone. A stock-only send in between keeps its own stock and time.
    [PostgreSqlFact]
    public async Task ANewerSend_IsNotOverwritten()
    {
        var seed = await SeedAsync("TRENDYOL");
        await PublishCardAAsync(seed, "TRENDYOL");
        await ConfirmPricesAsync(seed, seed.Run.Connection.Id, new() { ["A-M"] = 555m });
        var small = await OfferAsync(seed, "A-S");
        await using (var db = fixture.CreateContext())
        {
            db.PriceStockSendLogs.Add(new PriceStockSendLog { Id = Guid.CreateVersion7(), TenantId = small.TenantId, ConnectionId = small.ConnectionId, PlatformCode = "TRENDYOL", JobId = Guid.CreateVersion7(), VariantId = small.VariantId, OfferId = small.Id, Barcode = "b", NewQuantity = 1m, NewSalePrice = 500m, NewListPrice = 600m, Currency = "TRY", Trigger = PriceStockSendTriggers.Reconcile, Result = "UNKNOWN", CreatedAt = CreateSent.AddMinutes(5) });
            await db.SaveChangesAsync();
        }
        Assert.Equal(0, await RecordAsync(seed));
        Assert.Equal(555m, (await OfferAsync(seed, "A-M")).LastSentSalePrice);
        Assert.Null((await OfferAsync(seed, "A-S")).LastSentSalePrice);

        var stockOnly = await SeedAsync("TRENDYOL");
        await PublishCardAAsync(stockOnly, "TRENDYOL");
        var sent = CreateSent.AddMinutes(30);
        await using (var db = fixture.CreateContext())
        {
            var barcode = await db.ProductVariants.Where(x => x.Id == stockOnly.Variants["A-M"]).Select(x => x.Barcode).SingleAsync();
            await db.ChannelOffers.Where(x => x.TenantId == stockOnly.Run.Tenant.Id && x.VariantId == stockOnly.Variants["A-M"])
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastSentCode, barcode).SetProperty(x => x.LastSentQuantity, 5m).SetProperty(x => x.LastSentAt, sent).SetProperty(x => x.LastStockProjectionVersion, 4L));
        }
        Assert.Equal(2, await RecordAsync(stockOnly));
        var medium = await OfferAsync(stockOnly, "A-M");
        Assert.Equal((500m, 5m, sent, 4L), (medium.LastSentSalePrice, medium.LastSentQuantity, medium.LastSentAt, medium.LastStockProjectionVersion));
    }

    // Shopify answers a create live at once: the create job itself records the accepted size's price, not the refused one's.
    [PostgreSqlFact]
    public async Task AShopifyCreate_RecordsTheAcceptedSizeOnly_WhenItsJobSettles()
    {
        var seed = await SeedAsync("SHOPIFY");
        await PublishCardAAsync(seed, "SHOPIFY");
        var tenantId = seed.Run.Tenant.Id;
        IntegrationJob job;
        string accepted, refused;
        await using (var db = fixture.CreateContext())
        {
            job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.JobType == MarketplaceJobTypes.ProductCreate);
            await db.JobVariantResults.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
            await db.ChannelListingVariants.Where(x => x.TenantId == tenantId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ActualStatus, "CREATE_SUBMITTED"));
            await db.MarketplaceListingStates.Where(x => x.TenantId == tenantId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ActualStatus, "CREATE_SUBMITTED"));
            accepted = await db.ProductVariants.Where(x => x.Id == seed.Variants["A-M"]).Select(x => x.Sku).SingleAsync();
            refused = await db.ProductVariants.Where(x => x.Id == seed.Variants["A-S"]).Select(x => x.Sku).SingleAsync();
        }
        var link = await LinkIdAsync(seed, "A-M");
        var port = new GoldenMarketplace();
        port.Answers["products.GetOperation"] = _ => AdapterResult<RemoteOperationStatus>.Success(new("create-op", "COMPLETED", [new(accepted, true, link, null, false), new(refused, false, null, "REMOTE_LINE_REFUSED", false)]));
        await seed.Run.RunAsync("shopify-create", MarketplaceJobTypes.ProductCreate, port, job.PayloadJson, job.Id);

        var medium = await OfferAsync(seed, "A-M");
        Assert.Equal((500m, 600m, 3m), (medium.LastSentSalePrice, medium.LastSentListPrice, medium.LastSentQuantity));
        var small = await OfferAsync(seed, "A-S");
        Assert.Null(small.LastSentSalePrice);
        Assert.Null(small.LastPriceHash);
    }

    private async Task<string> LinkIdAsync(Seed seed, string key)
    {
        await using var db = fixture.CreateContext();
        return await db.MarketplaceVariantLinks.Where(x => x.TenantId == seed.Run.Tenant.Id && x.VariantId == seed.Variants[key]).Select(x => x.ExternalId).SingleAsync();
    }

    // PTT AVM and Shopify write a model family in one request; another card's job that follows the same send but would have
    // carried another price leaves it unknown which one went.
    [PostgreSqlFact]
    public async Task ASharedFamilySendWithTwoPrices_RecordsNothing()
    {
        var seed = await SeedAsync("SHOPIFY");
        await PublishCardAAsync(seed, "SHOPIFY");
        await using (var db = fixture.CreateContext())
        {
            var variants = await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == seed.Run.Tenant.Id && x.ProductId == seed.CardA).ToListAsync();
            var id = Guid.CreateVersion7();
            var payload = new ProductPublicationJobPayload(id, seed.CardB, Guid.CreateVersion7(), "POLL", "other", CreatePayload("SHOPIFY", variants, 470m, 600m), "create-op", CreateSent);
            db.IntegrationJobs.Add(new IntegrationJob { Id = id, TenantId = seed.Run.Tenant.Id, ConnectionId = seed.Run.Connection.Id, JobType = MarketplaceJobTypes.ProductCreate, ResourceType = "PRODUCT", OperationType = "CREATE", TriggerType = "MANUAL", PayloadJson = JsonSerializer.Serialize(payload), PayloadVersion = 1, PayloadHash = "other", JobDedupKey = $"product-create:{seed.Run.Connection.Id:N}:{seed.CardB:N}:other", EffectIdempotencyKey = $"create:{id:N}", Status = JobStatus.Succeeded, CorrelationId = "create", CreatedAt = CreateSent, Version = 1 });
            await db.SaveChangesAsync();
        }
        Assert.Equal(0, await RecordAsync(seed));
    }
}
