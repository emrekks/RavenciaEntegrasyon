using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A seller whose stock codes at Hepsiburada name another colour or size of the model: the first read ties the listings by those codes,
// a person then writes the right codes on the variants. A later product pull leaves every listing on the variant the person chose.
[Collection("postgres-integration")]
public sealed class HepsiburadaTypedLinksPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Full = "{\"full\":true}";
    private const string Plain = "{}";
    private const string Mapping = "{\"mappingOnly\":true}";
    private const string Priced = "{\"full\":true,\"updatePrices\":true,\"updateStock\":true}";

    public static TheoryData<string, string, string> Pulls
    {
        get
        {
            var rows = new TheoryData<string, string, string>();
            foreach (var shape in (string[])["listing", "card"])
                foreach (var change in (string[])["swap", "move", "size"])
                    foreach (var payload in (string[])[Plain, Full, Priced, Mapping])
                        rows.Add(shape, change, payload);
            return rows;
        }
    }

    // shape: what one Hepsiburada product holds, a single listing or a colour's sizes.
    [PostgreSqlTheory]
    [MemberData(nameof(Pulls))]
    public async Task APull_LeavesTheListingOnTheVariantThePersonChose(string shape, string change, string payload)
    {
        // Two colours, a card each, two sizes. Hepsiburada's listings HB0..HB3 carry the stock codes of 0..3.
        var seed = await SeedAsync(shape);
        // swap: two colours take each other's listing. move: one goes to the other colour, whose own goes nowhere. size: two sizes.
        int?[] typed = change switch { "swap" => [2, 1, 0, 3], "move" => [null, 1, 0, 3], _ => [1, 0, 2, 3] };
        await TypeAsync(seed, typed);
        var before = await LinksAsync(seed);

        await PullAsync(seed, payload);
        await PullAsync(seed, payload);

        var after = await LinksAsync(seed);
        foreach (var (code, variant) in before) Assert.Equal((code, variant), (code, after.GetValueOrDefault(code, -1)));
        await using var db = fixture.CreateContext();
        Assert.Equal(["SB-0", "SB-1", "SB-2", "SB-3"], await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == seed.TenantId).OrderBy(x => x.Sku).Select(x => x.Sku).ToListAsync());
    }

    // One n11 product over two cards of a model, tied by hand or by model code: no stock code of it is in the panel. A pull opens no second card.
    [PostgreSqlTheory]
    [InlineData(PlatformCodes.N11, Plain)]
    [InlineData(PlatformCodes.N11, Full)]
    [InlineData(PlatformCodes.Pazarama, Full)]
    public async Task APullOfAListingTiedOverTwoCards_OpensNoCardAndMovesNothing(string platform, string payload)
    {
        var seed = await SeedAsync("card");
        await TypeAsync(seed, [0, 1, 2, 3]);
        await using (var db = fixture.CreateContext())
        {
            await db.MarketplaceProductLinks.Where(x => x.TenantId == seed.TenantId).ExecuteDeleteAsync();
            await db.PlatformConnections.Where(x => x.Id == seed.ConnectionId).ExecuteUpdateAsync(set => set.SetProperty(x => x.PlatformCode, platform));
        }
        var before = await LinksAsync(seed);

        await PullAsync(seed with { Shape = "model" }, payload, MarketplaceJobTypes.ProductSync, "OTHER");

        Assert.Equal(before, await LinksAsync(seed));
        await using var check = fixture.CreateContext();
        Assert.Equal((2, 4), (await check.Products.CountAsync(x => x.TenantId == seed.TenantId), await check.ProductVariants.CountAsync(x => x.TenantId == seed.TenantId)));
    }

    // A typed code is the hbSku alone, and a send needs the seller's stock code beside it. The nightly verification, and the comparison an hourly or
    // nightly check reads by, fill it from the listing, so the variant goes out with its own stock under the listing's own stock code.
    [PostgreSqlTheory]
    [InlineData(MarketplaceJobTypes.ListingVerify)]
    [InlineData(MarketplaceJobTypes.MarketplaceComparison)]
    public async Task ARead_GivesATypedCodeTheStockCodeItsSendNeeds(string jobType)
    {
        var seed = await SeedAsync("card");
        await TypeAsync(seed, [2, 1, 0, 3]);
        var other = await SeedAsync("card");
        await TypeAsync(other, [2, 1, 0, 3]);
        await OfferAsync(seed);
        // 1: the owner cut it. 3: the answer names no stock code, so the hbSku stands in.
        await using (var db = fixture.CreateContext())
            await db.MarketplaceVariantLinks.Where(x => x.TenantId == seed.TenantId && x.VariantId == seed.Variants[1]).ExecuteUpdateAsync(set => set.SetProperty(x => x.HealthStatus, MarketplaceVariantLinkHealth.Unlinked));
        Assert.Empty(await SentAsync(seed));

        await ReadAsync(seed, jobType);

        await using var check = fixture.CreateContext();
        var links = await check.MarketplaceVariantLinks.AsNoTracking().Where(x => x.TenantId == seed.TenantId).ToDictionaryAsync(x => x.ExternalId, x => x.ExternalSku);
        Assert.Equal(("SB-0", null, "SB-2", null), (links["HB0"], links["HB1"], links["HB2"], links["HB3"]));
        Assert.All(await check.MarketplaceVariantLinks.AsNoTracking().Where(x => x.TenantId == other.TenantId).ToListAsync(), link => Assert.Null(link.ExternalSku));
        // Variant 0 holds 10 and carries listing 2; variant 2 holds 12 and carries listing 0.
        Assert.Equal([("HB0", "SB-0", 12m), ("HB2", "SB-2", 10m)], await SentAsync(seed));
        if (jobType != MarketplaceJobTypes.MarketplaceComparison) return;
        // Compared as a listing the send writes to, in the very read that filled it.
        var outcomes = await check.MarketplaceComparisonRows.AsNoTracking().Where(x => x.TenantId == seed.TenantId && x.ExternalCode != null).ToDictionaryAsync(x => x.ExternalCode!, x => x.Outcome);
        Assert.Equal((MarketplaceComparisonOutcomes.Different, MarketplaceComparisonOutcomes.Skipped), (outcomes["HB0"], outcomes["HB3"]));
    }

    // One stock code with a blank in it, or carried by two lines, makes Hepsiburada's whole upload refused: such a code stays out.
    [PostgreSqlTheory]
    [InlineData("SB 0", "SB-2", null, "SB-2")]
    [InlineData("SB-2", "sb-2", null, null)]
    [InlineData("SB-1", "SB-2", null, "SB-2")]
    public async Task AStockCodeThatWouldStopTheWholeUpload_IsNotFilled(string first, string second, string? firstFilled, string? secondFilled)
    {
        var seed = await SeedAsync("card");
        await TypeAsync(seed, [2, 1, 0, 3]);
        await using var db = fixture.CreateContext();
        // Listing 1's link already holds the stock code SB-1.
        await db.MarketplaceVariantLinks.Where(x => x.TenantId == seed.TenantId && x.ExternalId == "HB1").ExecuteUpdateAsync(set => set.SetProperty(x => x.ExternalSku, "SB-1"));

        await VariantLinkBookkeeping.FillTypedLinkCodesAsync(db, seed.TenantId, seed.ConnectionId, PlatformCodes.Hepsiburada,
            [OwnCreatedListingLinksTests.Product(false, OwnCreatedListingLinksTests.Variant(first, "HB0"), OwnCreatedListingLinksTests.Variant(second, "HB2"))], CancellationToken.None);

        var links = await db.MarketplaceVariantLinks.AsNoTracking().Where(x => x.TenantId == seed.TenantId).ToDictionaryAsync(x => x.ExternalId, x => x.ExternalSku);
        Assert.Equal((firstFilled, secondFilled), (links["HB0"], links["HB2"]));
    }

    // An active offer of every variant, never sent, and a stock of its own: 10, 11, 12, 13.
    private async Task OfferAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        for (var index = 0; index < 4; index++)
        {
            db.Add(new InventoryItem { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, VariantId = seed.Variants[index], LocationCode = "MAIN", OnHand = 10 + index, Available = 10 + index });
            db.Add(new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, VariantId = seed.Variants[index], ListPrice = 150m, SalePrice = 120m, Currency = "TRY", VatRate = 20m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE" });
        }
        await db.SaveChangesAsync();
    }

    // What an automatic send would carry now: the listing, its stock code and the stock.
    private async Task<(string?, string?, decimal)[]> SentAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        var build = await new PriceInventoryComposer(db).BuildAsync(seed.TenantId, seed.ConnectionId, new() { Automatic = true }, CancellationToken.None);
        return [.. (build.Value?.Lines ?? []).Select(line => (line.HepsiburadaSku, line.MerchantSku, line.Quantity)).OrderBy(line => line.HepsiburadaSku)];
    }

    private async Task ReadAsync(Seed seed, string jobType)
    {
        await using var db = fixture.CreateContext();
        var (payload, jobId) = (Plain, (Guid?)null);
        if (jobType == MarketplaceJobTypes.MarketplaceComparison)
        {
            var started = await new MarketplaceComparisonService(db, fixture.TimeProvider).StartAsync(seed.TenantId, null, new([seed.ConnectionId], [MarketplaceComparisonFields.Stock]), $"typed-{Guid.NewGuid():N}", "test", CancellationToken.None);
            Assert.True(started.Succeeded, started.Error?.Message);
            var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.JobType == jobType);
            (payload, jobId) = (job.PayloadJson, job.Id);
        }
        var listings = Enumerable.Range(0, 4).Select(index => OwnCreatedListingLinksTests.Product(false, OwnCreatedListingLinksTests.Variant(index == 3 ? "HB3" : $"SB-{index}", $"HB{index}") with { Barcode = null, StockQuantity = 1m }) with { ExternalProductId = $"P{index}" }).ToArray();
        var processor = new MarketplaceJobProcessor(db, null!, new NoReferencePort(), new CatalogPort(listings), null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);
        var result = await processor.ProcessAsync(seed.TenantId, seed.ConnectionId, jobType, payload, $"typed-{Guid.NewGuid():N}", CancellationToken.None, jobId);
        Assert.True(result.Succeeded, result.ErrorSummary);
    }

    private sealed record Seed(Guid TenantId, Guid ConnectionId, Guid[] Variants, string Shape);

    private async Task<Seed> SeedAsync(string shape)
    {
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"typed-{Guid.NewGuid():N}", DisplayName = "typed", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = PlatformCodes.Hepsiburada,
            Environment = "PRODUCTION",
            DisplayName = "HB",
            ExternalStoreId = $"store-{Guid.NewGuid():N}",
            Status = "ACTIVE",
            SettingsJson = "{}",
            ApiVersion = "v1",
            Version = 1
        };
        await using var db = fixture.CreateContext();
        db.AddRange(tenant, connection);
        var variants = new Guid[4];
        for (var card = 0; card < 2; card++)
        {
            var colour = card == 0 ? "Siyah" : "Bej";
            var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = $"Bluz {colour}", Description = "d", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now, Version = 1 };
            db.Add(product);
            for (var size = 0; size < 2; size++)
            {
                var index = card * 2 + size;
                variants[index] = Guid.CreateVersion7();
                db.Add(new ProductVariant
                {
                    Id = variants[index],
                    TenantId = tenant.Id,
                    ProductId = product.Id,
                    Sku = $"SB-{index}",
                    SkuNormalized = $"SB-{index}",
                    Barcode = $"BC-{index}",
                    BarcodeNormalized = $"BC-{index}",
                    ModelCode = "SB",
                    OptionSignature = $"Renk={colour}|Beden={(size == 0 ? "S" : "M")}",
                    Status = ProductStatus.Active,
                    CreatedAt = now,
                    UpdatedAt = now,
                    Version = 1
                });
            }
        }
        await db.SaveChangesAsync();
        var seed = new Seed(tenant.Id, connection.Id, variants, shape);
        await PullAsync(seed, Mapping);
        Assert.NotEmpty(await LinksAsync(seed));
        return seed;
    }

    // What the product editor's marketplace codes leave: the old tie gone, the typed one not yet confirmed by a read.
    private async Task TypeAsync(Seed seed, int?[] listingOfVariant)
    {
        await using var db = fixture.CreateContext();
        await db.MarketplaceVariantLinks.Where(x => x.TenantId == seed.TenantId).ExecuteDeleteAsync();
        for (var index = 0; index < 4; index++)
            if (listingOfVariant[index] is { } listing)
                db.Add(new MarketplaceVariantLink
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = seed.TenantId,
                    ConnectionId = seed.ConnectionId,
                    VariantId = seed.Variants[index],
                    ExternalId = $"HB{listing}",
                    HealthStatus = MarketplaceVariantLinkHealth.Unverified,
                    Version = 1
                });
        await db.SaveChangesAsync();
    }

    private async Task<Dictionary<string, int>> LinksAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        return (await db.MarketplaceVariantLinks.AsNoTracking().Where(x => x.TenantId == seed.TenantId).ToListAsync()).ToDictionary(x => x.ExternalId, x => Array.IndexOf(seed.Variants, x.VariantId));
    }

    private async Task PullAsync(Seed seed, string payload, string jobType = MarketplaceJobTypes.HepsiburadaProductSync, string stockCode = "SB")
    {
        var listings = Enumerable.Range(0, 4)
            .Select(index => (Product: seed.Shape switch { "listing" => $"P{index}", "model" => "P", _ => $"P{index / 2}" }, Variant: OwnCreatedListingLinksTests.Variant($"{stockCode}-{index}", $"HB{index}") with { Barcode = null }))
            .Select(row => OwnCreatedListingLinksTests.Product(false, row.Variant) with { ExternalProductId = row.Product, ProductMainId = seed.Shape == "listing" ? null : row.Product }).ToArray();
        await using var db = fixture.CreateContext();
        var processor = new MarketplaceJobProcessor(db, null!, new NoReferencePort(), new CatalogPort(listings), null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);
        var result = await processor.ProcessAsync(seed.TenantId, seed.ConnectionId, jobType, payload, $"typed-{Guid.NewGuid():N}", CancellationToken.None);
        Assert.True(result.Succeeded, result.ErrorSummary);
    }

    private sealed class NoReferencePort : IReferenceDataPort
    {
        public Task<AdapterResult<AdapterPageResult<RemoteReferenceItem>>> ReadAsync(AdapterContext context, ReferenceResource resource, AdapterPageRequest page, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<AdapterPageResult<RemoteReferenceItem>>.Success(new([], null, false, 0)));
    }

    private sealed class CatalogPort(params RemoteCatalogProduct[] listings) : IProductPort
    {
        public Task<AdapterResult<AdapterPageResult<RemoteCatalogProduct>>> ListCatalogAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Success(new(listings, null, false, listings.Length)));
        public Task<AdapterResult<AdapterPageResult<RemoteProduct>>> ListAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> CreateAsync(AdapterContext context, ProductPublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateUnapprovedAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedContentAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedVariantsAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedDeliveryAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationStatus>> GetOperationAsync(AdapterContext context, string externalOperationId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemotePublicationStatus>> GetPublicationStatusAsync(AdapterContext context, string barcode, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> ArchiveAsync(AdapterContext context, string payloadJson, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
