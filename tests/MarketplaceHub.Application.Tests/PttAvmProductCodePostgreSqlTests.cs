using System.Text.Json;
using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Scan of 22 Dec 2026 (24-1): a PTT AVM product with variants opened from the panel got its product link without the product
// code, and every later stock and price change ended as a success without a request or a word (live: 5 products, 137 variants).
[Collection("postgres-integration")]
public sealed class PttAvmProductCodePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Model = "MZ972";
    private const string RemoteId = "2018487232";
    private const string Hash = "9CC9E3A9F76F9798AAC80A95BD8CD49E67342A31F9FE5E686D857CF2EBBE9436";

    private sealed record Seeded(Guid TenantId, Guid ConnectionId, Guid ProductId, Guid ProfileId, Guid First, Guid Second)
    {
        public string IssueKey => PriceInventoryOfferIssues.Key(ConnectionId, First);
    }

    [PostgreSqlFact]
    public async Task TheApproval_KeepsTheCodeTheCreateRequestNamed_AndALaterStockChangeIsSent()
    {
        var seeded = await SeedAsync("PTTAVM", linked: false);
        var approvalId = Guid.CreateVersion7();
        var payload = JsonSerializer.Serialize(new ProductApprovalReconciliationJobPayload(approvalId, seeded.ProductId, seeded.ProfileId, Hash, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1)));
        await using (var db = fixture.CreateContext())
        {
            db.IntegrationJobs.Add(Job(seeded, approvalId, MarketplaceJobTypes.ProductApprovalReconcile, payload, JobStatus.Leased));
            await db.SaveChangesAsync();
        }

        var approved = await RunAsync(seeded, MarketplaceJobTypes.ProductApprovalReconcile, payload, approvalId);

        Assert.True(approved.Succeeded, approved.ErrorSummary);
        await using (var db = fixture.CreateContext())
        {
            var link = await db.MarketplaceProductLinks.AsNoTracking().SingleAsync(x => x.ConnectionId == seeded.ConnectionId);
            Assert.Equal((RemoteId, Model), (link.ExternalId, link.ExternalCode));
        }

        await ReconcileAsync(seeded);

        await AssertWholeFamilyQueuedAsync(seeded);
    }

    [PostgreSqlFact]
    public async Task AProductWithoutItsCode_IsNeverASilentSuccess_AndTheScanThatFillsTheCodeSendsIt()
    {
        var seeded = await SeedAsync("PTTAVM", linked: true);

        await ReconcileAsync(seeded);
        await ReconcileAsync(seeded);
        // A stock edit of the second size reports the same product, not a second problem.
        await using (var db = fixture.CreateContext())
        {
            var build = await new PriceInventoryComposer(db).BuildAsync(seeded.TenantId, seeded.ConnectionId, new() { VariantId = seeded.Second, Automatic = true }, CancellationToken.None);
            Assert.Equal((false, PriceStockOfferIssueCodes.PttAvmProductCodeMissing), (build.Succeeded, build.Error?.Code));
        }

        await using (var db = fixture.CreateContext())
        {
            var issue = await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == seeded.TenantId && x.Status != IssueStatus.Resolved);
            Assert.Equal((seeded.IssueKey, PriceStockOfferIssueCodes.PttAvmProductCodeMissing, OperationalIssueKinds.OfferUnsendable), (issue.DedupeKey, issue.Code, issue.Kind));
            Assert.Equal(StockResendPolicy.PttAvmProductCodeMissingMessage, issue.Summary);
            Assert.False(await db.IntegrationJobs.AnyAsync(x => x.TenantId == seeded.TenantId && x.JobType == MarketplaceJobTypes.PriceInventorySync));
            // Still to be sent: nothing marks the change as gone.
            Assert.All(await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == seeded.TenantId).ToListAsync(), offer => Assert.Null(offer.LastStockProjectionVersion));
        }

        Assert.True((await VerifyAsync(seeded, Model)).Succeeded);
        await ReconcileAsync(seeded);

        await AssertWholeFamilyQueuedAsync(seeded);
        await using var after = fixture.CreateContext();
        Assert.Equal(Model, await after.MarketplaceProductLinks.Where(x => x.ConnectionId == seeded.ConnectionId).Select(x => x.ExternalCode).SingleAsync());
        Assert.Equal(IssueStatus.Resolved, (await after.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == seeded.TenantId && x.DedupeKey == seeded.IssueKey)).Status);
    }

    // The scan writes no code it cannot prove: PTT AVM lists the product under another barcode, or no create request of the
    // card succeeded; and it never replaces a code the link holds.
    [PostgreSqlTheory]
    [InlineData("OTHER-CODE", JobStatus.Succeeded, null, null)]
    [InlineData(Model, JobStatus.Dead, null, null)]
    [InlineData(Model, JobStatus.Succeeded, "KEPT", "KEPT")]
    [InlineData(Model, JobStatus.Succeeded, null, Model)]
    public async Task TheScan_FillsOnlyAProvenCode(string listedCode, JobStatus createStatus, string? held, string? expected)
    {
        var seeded = await SeedAsync("PTTAVM", linked: true, createStatus, held);

        Assert.True((await VerifyAsync(seeded, listedCode)).Succeeded);
        await using (var db = fixture.CreateContext())
        {
            var link = await db.MarketplaceProductLinks.AsNoTracking().SingleAsync(x => x.ConnectionId == seeded.ConnectionId);
            Assert.Equal(expected, link.ExternalCode);
            var version = link.Version;
            Assert.Equal(0, await PttAvmCreatedProductCodes.FillAsync(db, seeded.TenantId, seeded.ConnectionId, [Listed(listedCode)], CancellationToken.None));
            Assert.Equal(version, await db.MarketplaceProductLinks.AsNoTracking().Where(x => x.Id == link.Id).Select(x => x.Version).SingleAsync());
        }
    }

    // The same rule on the other builds: a linked variant whose marketplace code cannot be addressed says so.
    [PostgreSqlTheory]
    [InlineData("N11", "n11:55501", PriceStockOfferIssueCodes.N11StockCodeMissing)]
    [InlineData("HEPSIBURADA", "MERCHANT-1", PriceStockOfferIssueCodes.HepsiburadaListingLinkRequired)]
    public async Task ALinkWithoutAnAddressableCode_IsReportedWhileAChangeWaits(string platform, string linkCode, string code)
    {
        var seeded = await SeedAsync(platform, linked: true, linkCode: linkCode);
        await using var db = fixture.CreateContext();

        var waiting = new PriceInventoryComposer(db);
        Assert.Equal(code, (await waiting.BuildAsync(seeded.TenantId, seeded.ConnectionId, new() { Automatic = true }, CancellationToken.None)).Error?.Code);
        Assert.Equal(2, waiting.InvalidOffers.Count(x => x.Code == code && x.HoldsIssue));

        foreach (var offer in await db.ChannelOffers.Where(x => x.TenantId == seeded.TenantId).ToListAsync())
        {
            offer.LastStockProjectionVersion = 1;
            offer.LastPriceHash = platform == "N11" ? PriceInventoryComposer.N11PriceHash(offer) : PriceInventoryComposer.StandardPriceHash(offer);
        }
        await db.SaveChangesAsync();
        var settled = new PriceInventoryComposer(db);
        await settled.BuildAsync(seeded.TenantId, seeded.ConnectionId, new() { Automatic = true }, CancellationToken.None);
        Assert.Empty(settled.InvalidOffers);
    }

    // The price and stock request carries the model's VAT rate, not the one the offer was opened with (scan of 22 Dec 2026, L19-1).
    [PostgreSqlFact]
    public async Task ThePriceStockRequest_CarriesTheModelsVatRate()
    {
        var seeded = await SeedAsync("PTTAVM", linked: true, heldCode: Model);
        await using var db = fixture.CreateContext();
        await db.ChannelOffers.Where(x => x.TenantId == seeded.TenantId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.VatRate, 0m));

        var build = await new PriceInventoryComposer(db).BuildAsync(seeded.TenantId, seeded.ConnectionId, new() { Automatic = true }, CancellationToken.None);

        Assert.Equal(10m, Assert.Single(PttAvmPriceInventoryRules.Items(build.Value!.PayloadJson)!).VatRate);
    }

    private async Task AssertWholeFamilyQueuedAsync(Seeded seeded)
    {
        await using var db = fixture.CreateContext();
        var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seeded.TenantId && x.JobType == MarketplaceJobTypes.PriceInventorySync);
        var payload = JsonSerializer.Deserialize<PriceInventoryJobPayload>(job.PayloadJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var item = Assert.Single(PttAvmPriceInventoryRules.Items(payload.PayloadJson)!);
        Assert.Equal((Model, (decimal?)120m), (item.Barcode, item.PriceWithVat));
        Assert.Equal([0, 2], item.Variants!.Select(x => x.Quantity).Order());
    }

    private async Task ReconcileAsync(Seeded seeded)
    {
        var result = await RunAsync(seeded, MarketplaceJobTypes.StockReconciliation, "{}", null);
        Assert.True(result.Succeeded, result.ErrorSummary);
    }

    private Task<JobExecutionResult> VerifyAsync(Seeded seeded, string listedCode) =>
        RunAsync(seeded, MarketplaceJobTypes.ListingVerify, JsonSerializer.Serialize(new { connectionId = seeded.ConnectionId }), Guid.CreateVersion7(), Listed(listedCode));

    private async Task<JobExecutionResult> RunAsync(Seeded seeded, string jobType, string payload, Guid? jobId, params RemoteCatalogProduct[] catalog)
    {
        await using var db = fixture.CreateContext();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build();
        var golden = new GoldenMarketplace();
        var processor = new MarketplaceJobProcessor(db, golden, golden, new Shop(catalog), golden, golden, golden, golden, golden, null!, golden, configuration, TimeProvider.System);
        return await processor.ProcessAsync(seeded.TenantId, seeded.ConnectionId, jobType, payload, "ptt-code", CancellationToken.None, jobId);
    }

    private static RemoteCatalogProduct Listed(string code) =>
        new(RemoteId, code, "Bluz", "Bluz", null, null, null, null, [], [], "{}");

    private static IntegrationJob Job(Seeded seeded, Guid id, string type, string payload, JobStatus status) => new IntegrationJob
    {
        Id = id,
        TenantId = seeded.TenantId,
        ConnectionId = seeded.ConnectionId,
        JobType = type,
        PayloadJson = payload,
        PayloadVersion = 1,
        PayloadHash = "h",
        JobDedupKey = $"ptt-code:{id:N}",
        EffectIdempotencyKey = $"ptt-code:{id:N}",
        Status = status,
        AvailableAt = DateTimeOffset.UtcNow,
        CorrelationId = "ptt-code",
        CreatedAt = DateTimeOffset.UtcNow,
        Version = 1
    }.Stamped();

    // One card of two sizes (stock 0 and 2) opened from the panel: its create request, its listing rows and offers never sent.
    private async Task<Seeded> SeedAsync(string platform, bool linked, JobStatus createStatus = JobStatus.Succeeded, string? heldCode = null, string? linkCode = null)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"ptt-code-{Guid.NewGuid():N}"[..40], DisplayName = "ptt-code", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platform, Environment = "PRODUCTION", DisplayName = platform, ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{\"ExternalWritesEnabled\":true}", Version = 1 };
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "Bluz", Description = "Bluz", VatRate = 10m, VatInclusion = "INCLUDED", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        var profile = new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ProductId = product.Id, Enabled = true, DesiredStatus = "LIVE", ActualStatus = "APPROVAL_PENDING", Version = 1 };
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        foreach (var policy in new[] { MarketplaceExternalWritePolicies.Stock, MarketplaceExternalWritePolicies.Price })
            db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = policy, IntervalSeconds = 0, Enabled = true, UserDefined = true, Version = 1 });
        db.Products.Add(product);
        if (platform == "PTTAVM") db.ChannelListingProfiles.Add(profile);
        // Past the two observing runs, so a scan heals.
        db.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = ListingVerificationPolicy.StateCursorResource, OpaqueCursor = new ListingVerificationState(CompletedRuns: 5).ToJson(), Version = 1 });
        var ids = new List<Guid>();
        var sent = new List<PttAvmProductPayloadRules.VariantDraft>();
        foreach (var (size, stock) in new[] { ("L", 0m), ("XL", 2m) })
        {
            var sku = $"{Model}-{size}";
            var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = sku, SkuNormalized = sku, Barcode = sku, BarcodeNormalized = sku, ModelCode = Model, OptionSignature = $"Renk: Bordo | Beden: {size}", SortOrder = ids.Count, Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now, Version = 1 };
            ids.Add(variant.Id);
            sent.Add(new(sku, "Bordo", size, 1));
            db.ProductVariants.Add(variant);
            db.InventoryItems.Add(new InventoryItem { Id = Guid.CreateVersion7(), TenantId = tenant.Id, VariantId = variant.Id, LocationCode = "MAIN", OnHand = stock, Available = stock, ProjectionVersion = 1, Version = 1 });
            db.ChannelOffers.Add(new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = variant.Id, ListPrice = 120m, SalePrice = 120m, Currency = "TRY", VatRate = 10m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE", Version = 1 });
            if (platform == "PTTAVM")
            {
                db.ChannelListingVariants.Add(new ChannelListingVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProfileId = profile.Id, VariantId = variant.Id, ExternalSku = sku, ExternalBarcode = sku, DesiredStatus = "LIVE", ActualStatus = linked ? "LIVE" : "APPROVAL_PENDING" });
                db.MarketplaceListingStates.Add(new MarketplaceListingState { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = variant.Id, DesiredStatus = "LIVE", ActualStatus = linked ? "LIVE" : "APPROVAL_PENDING", PayloadHash = Hash, Version = 1 });
            }
            if (linked)
                db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = variant.Id, ExternalId = linkCode is null ? sku : $"{linkCode}{ids.Count}", ExternalSku = linkCode is null ? null : sku, Version = 1 });
        }
        if (linked)
            db.MarketplaceProductLinks.Add(new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ProductId = product.Id, ExternalId = RemoteId, ExternalCode = heldCode, Version = 1 });
        var seeded = new Seeded(tenant.Id, connection.Id, product.Id, profile.Id, ids[0], ids[1]);
        if (platform == "PTTAVM")
        {
            var request = PttAvmProductPayloadRules.Payload(new PttAvmProductPayloadRules.ProductDraft(Model, "Bluz", "Bluz", "1632", Model, 120m, 10m, 2, 1m, ["https://cdn.example.com/a.jpg"], sent));
            var createId = Guid.CreateVersion7();
            db.IntegrationJobs.Add(Job(seeded, createId, MarketplaceJobTypes.ProductCreate, JsonSerializer.Serialize(new ProductPublicationJobPayload(createId, product.Id, profile.Id, "POLL", Hash, request, "t:trk", now)), createStatus));
        }
        await db.SaveChangesAsync();
        return seeded;
    }

    // PTT AVM: a family read answers every asked variant on sale under the product's id; the product list answers catalog.
    private sealed class Shop(IReadOnlyList<RemoteCatalogProduct> catalog) : IProductPort, IProductFamilyStatusPort
    {
        public Task<AdapterResult<IReadOnlyList<RemotePublicationStatus>>> GetFamilyPublicationStatusAsync(AdapterContext context, string parentBarcode, IReadOnlyList<FamilyVariantQuery> variants, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<IReadOnlyList<RemotePublicationStatus>>.Success([.. variants.Select(x => new RemotePublicationStatus(x.Barcode, "APPROVED", RemoteId, x.Barcode, null, "{}"))]));

        public Task<AdapterResult<AdapterPageResult<RemoteCatalogProduct>>> ListCatalogAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Success(new(catalog, null, false, catalog.Count)));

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
