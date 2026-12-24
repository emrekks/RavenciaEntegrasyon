using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Live RYP003T on Hepsiburada (1-22 Dec 2026): imported cards updated four times with the same payload. The first update's approval
// check held the key, the later ones got none, and 15 sizes stood at IMPORT_ACCEPTED while every nightly verification listed them.
[Collection("postgres-integration")]
public sealed class HepsiburadaImportAcceptedPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>, IAsyncLifetime
{
    private const string Hash = "H-RYP003T";
    private const string Accepted = "IMPORT_ACCEPTED";
    private static readonly System.Collections.Concurrent.ConcurrentBag<Guid> CreatedTenants = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        var tenantIds = CreatedTenants.ToArray();
        if (tenantIds.Length == 0) return;
        await using var db = fixture.CreateContext();
        await db.JobAttempts.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
    }

    // The live rows: the last update twelve days old, the only check older than it, the links last read before the send. The
    // verification lists the sizes, the policy pass writes what it saw: the sizes and the card are live, with no call and no check.
    [PostgreSqlFact]
    public async Task ACardStuckAtImportAccepted_IsLive_OnceTheVerificationListsItsSizes()
    {
        var now = DateTimeOffset.UtcNow;
        var seed = await SeedAsync("ia-live", saleStateReadAt: now.AddDays(-20));
        await AddCheckAsync(seed, JobStatus.Cancelled, now.AddDays(-21));
        await AddUpdateAsync(seed, now.AddDays(-12));

        // Not read since the send: nothing is said of the sizes, and nothing is asked twice.
        await PassAsync();
        Assert.Equal((Accepted, Accepted), await StatusesAsync(seed));

        Assert.True((await VerifyAsync(seed, new Port(seed.Codes))).Succeeded);
        await PassAsync();

        Assert.Equal(("LIVE", "LIVE"), await StatusesAsync(seed));
        await using var db = fixture.CreateContext();
        Assert.All(await db.MarketplaceListingStates.AsNoTracking().Where(x => x.TenantId == seed.TenantId).ToListAsync(), state => Assert.Equal(("LIVE", Hash), (state.ActualStatus, state.PayloadHash)));
        Assert.Equal(0, await OpenChecksAsync(seed));
        var version = (await db.ChannelListingProfiles.AsNoTracking().SingleAsync(x => x.Id == seed.ProfileId)).Version;
        await PassAsync();
        Assert.Equal(version, (await db.ChannelListingProfiles.AsNoTracking().SingleAsync(x => x.Id == seed.ProfileId)).Version);
    }

    // One size the scan does not list: suspect after the first miss, and its row keeps waiting. The single-code lookup of the same
    // night does not know it either: its link breaks, its state is unknown and the card reads partly live. Nothing is sent.
    [PostgreSqlFact]
    public async Task ASizeTheReadMisses_StaysUntouched_UntilTheLookupMissesItToo()
    {
        var now = DateTimeOffset.UtcNow;
        var seed = await SeedAsync("ia-miss", saleStateReadAt: now.AddDays(-20));
        await AddUpdateAsync(seed, now.AddDays(-12));
        var port = new Port([.. seed.Codes.Skip(1)]);

        Assert.True((await VerifyAsync(seed, port)).Succeeded);
        await PassAsync();

        Assert.Equal(MarketplaceVariantLinkHealth.Suspect, (await LinkAsync(seed, 0)).HealthStatus);
        Assert.Equal([Accepted, "LIVE", "LIVE"], await RowStatusesAsync(seed));
        Assert.Equal(Accepted, (await StatusesAsync(seed)).Card);

        IntegrationJob lookup;
        await using (var db = fixture.CreateContext()) lookup = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.JobType == MarketplaceJobTypes.ListingLookup);
        Assert.True((await RunAsync(seed, lookup, port)).Succeeded);
        await PassAsync();

        Assert.Equal(MarketplaceVariantLinkHealth.NotFound, (await LinkAsync(seed, 0)).HealthStatus);
        Assert.Equal(["UNKNOWN", "LIVE", "LIVE"], await RowStatusesAsync(seed));
        await using var read = fixture.CreateContext();
        var service = CatalogServiceGraph.Create(read, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider, new MemoryCache(new MemoryCacheOptions()));
        var view = Assert.Single((await service.GetProductAsync(seed.TenantId, seed.ProductId, CancellationToken.None)).Value!.PlatformStatuses!, x => x.Platform == "ia-miss");
        Assert.Equal(("PARTIAL_LIVE", 2, 1), (view.Status, view.MatchedVariantCount, view.MissingVariantCount));
        Assert.False(await read.IntegrationJobs.AnyAsync(x => x.TenantId == seed.TenantId && x.CreatedAt > now && (x.JobType == MarketplaceJobTypes.ProductCreate || x.JobType == MarketplaceJobTypes.ProductUpdate)));
    }

    // A send of the last days without a check: the trackingId is asked first, whatever the list shows, so a refusal is not passed
    // over. One check for the send; ended without settling the card, the listing read answers instead of another check.
    [PostgreSqlFact]
    public async Task ARecentSendWithoutACheck_IsAskedByItsTrackingIdOnce_ThenTheListingReadAnswers()
    {
        var now = DateTimeOffset.UtcNow;
        var seed = await SeedAsync("ia-recent", saleStateReadAt: now.AddHours(-1));
        await AddCheckAsync(seed, JobStatus.Cancelled, now.AddDays(-9));
        await AddUpdateAsync(seed, now.AddHours(-3));

        await PassAsync();
        await PassAsync();

        Assert.Equal((Accepted, Accepted), await StatusesAsync(seed));
        IntegrationJob check;
        await using (var db = fixture.CreateContext()) check = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile && x.Status == JobStatus.Pending);
        var payload = JsonSerializer.Deserialize<ProductApprovalReconciliationJobPayload>(check.PayloadJson)!;
        Assert.Equal((Hash, "PRODUCT_UPDATE:track"), (payload.PayloadHash, payload.ExternalOperationId));

        await using (var db = fixture.CreateContext()) await db.IntegrationJobs.Where(x => x.Id == check.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Cancelled));
        await PassAsync();
        Assert.Equal(("LIVE", "LIVE"), await StatusesAsync(seed));
        Assert.Equal(0, await OpenChecksAsync(seed));
    }

    // Seen on the list, but Hepsiburada refused the check's send meanwhile: a refused size and a size in review are not the read's to change.
    [PostgreSqlFact]
    public async Task TheListingRead_LeavesARefusedSizeAndASizeInReviewAlone()
    {
        var now = DateTimeOffset.UtcNow;
        var seed = await SeedAsync("ia-refused", saleStateReadAt: now.AddHours(-1), rows: ["UPDATE_REJECTED", Accepted, Accepted]);
        await AddUpdateAsync(seed, now.AddDays(-12));
        var review = await SeedAsync("ia-review", saleStateReadAt: now.AddHours(-1), rows: ["APPROVAL_PENDING", "LIVE", "LIVE"], status: "APPROVAL_PARTIAL_PENDING");
        await AddUpdateAsync(review, now.AddDays(-1));

        await PassAsync();

        Assert.Equal(["UPDATE_REJECTED", "LIVE", "LIVE"], await RowStatusesAsync(seed));
        Assert.Equal("PARTIAL_REJECTED", (await StatusesAsync(seed)).Card);
        Assert.Equal("APPROVAL_PENDING", (await RowStatusesAsync(review))[0]);
        Assert.Equal(1, await OpenChecksAsync(review));
    }

    // A create or update whose job died after the marketplace had the send: the card gets the read that ends it. One whose job is
    // still open, and one another card's job carries, get none; nor does a card left for a person.
    [PostgreSqlFact]
    public async Task ACardWhoseSendDied_GetsItsCheck_AndOthersDoNot()
    {
        var now = DateTimeOffset.UtcNow;
        var dead = await SeedAsync("ia-dead", now.AddDays(-20), rows: ["LIVE", "LIVE", "LIVE"], status: "UPDATE_IN_PROGRESS");
        await AddUpdateAsync(dead, now.AddDays(-1), JobStatus.Dead);
        var running = await SeedAsync("ia-running", now.AddDays(-20), rows: ["LIVE", "LIVE", "LIVE"], status: "UPDATE_IN_PROGRESS");
        await AddUpdateAsync(running, now.AddDays(-1), JobStatus.RetryScheduled);
        var carried = await SeedAsync("ia-carried", now.AddDays(-20), rows: ["LIVE", "LIVE", "LIVE"], status: "UPDATE_CONTENT_SUBMITTED");
        var person = await SeedAsync("ia-person", now.AddDays(-1), status: "MANUAL_REVIEW");
        await AddUpdateAsync(person, now.AddDays(-12));

        await PassAsync();
        await PassAsync();

        int[] checks = [await OpenChecksAsync(dead), await OpenChecksAsync(running), await OpenChecksAsync(carried), await OpenChecksAsync(person)];
        Assert.Equal<int[]>([1, 0, 0, 0], checks);
        Assert.Equal(("MANUAL_REVIEW", Accepted), await StatusesAsync(person));
    }

    // An imported Trendyol card in review with no send of the panel's: the nightly verification reads the same lists as an import
    // and ends the wait. While a check of the panel's own update is open, the read leaves the card to it.
    [PostgreSqlFact]
    public async Task AnImportedTrendyolCardInReview_IsSettledByTheNightlyRead()
    {
        var now = DateTimeOffset.UtcNow;
        string[] pending = ["APPROVAL_PENDING", "APPROVAL_PENDING", "APPROVAL_PENDING"];
        var seed = await SeedAsync("ia-ty", now.AddDays(-2), pending, "APPROVAL_PENDING", PlatformCodes.Trendyol);
        var held = await SeedAsync("ia-ty-held", now.AddDays(-2), pending, "APPROVAL_PENDING", PlatformCodes.Trendyol);
        await AddCheckAsync(held, JobStatus.Pending, now);

        Assert.True((await VerifyAsync(seed, new Port(seed.Codes))).Succeeded);
        Assert.True((await VerifyAsync(held, new Port(held.Codes))).Succeeded);

        Assert.Equal(("UNKNOWN", "UNKNOWN"), await StatusesAsync(seed));
        Assert.Equal(("APPROVAL_PENDING", "APPROVAL_PENDING"), await StatusesAsync(held));
    }

    [Theory]
    [InlineData("LIVE,LIVE", "LIVE")]
    [InlineData("LIVE,UNKNOWN", "LIVE")]
    [InlineData("UNKNOWN,UNKNOWN", "UNKNOWN")]
    [InlineData("LIVE,UPDATE_REJECTED", "PARTIAL_REJECTED")]
    [InlineData("REJECTED,CREATE_REJECTED", "REJECTED")]
    [InlineData("LIVE,MANUAL_REVIEW", "MANUAL_REVIEW")]
    [InlineData("LIVE,ARCHIVED", null)]
    public void TheCardFollowsItsSettledVariants(string rows, string? expected) => Assert.Equal(expected, ApprovalCheckQueue.SettledCardStatus(rows.Split(',')));

    // Every listing status that waits for the marketplace is one the pass looks for: a new one must be given its end here.
    [Fact]
    public void EveryWaitingStatus_IsInThePass()
    {
        string[] endedByTheirOwnJob = ["QUEUED", "UPDATE_QUEUED", "MANUAL_REVIEW", "ARCHIVE_QUEUED", "ARCHIVE_BATCH_SUBMITTED", "ARCHIVE_RECONCILING", "UNARCHIVE_QUEUED", "UNARCHIVE_BATCH_SUBMITTED", "UNARCHIVE_RECONCILING",
            "ARCHIVE_ACCEPTED", "UNARCHIVE_ACCEPTED", "ARCHIVE_PARTIAL_PENDING"];
        var pass = ApprovalCheckQueue.SentCardStatuses.Concat(ApprovalCheckQueue.WaitingRowStatuses).Concat(ProductListingHealth.WaitingStatuses).ToHashSet();
        Assert.Empty(MarketplaceVariantLinkHealth.PublicationInFlightStatuses.Except(endedByTheirOwnJob).Except(pass));
    }

    // L01-6: a card whose archive or publication stands half way (some sizes answered, others still asked for) is not on the lists a
    // scan reads, so the nightly check judges none of its links. Accepted sends (IMPORT_ACCEPTED, CREATE_ACCEPTED) stay judged: the
    // listing read is what ends them (ApprovalCheckQueue.SettleByListingReadsAsync).
    [PostgreSqlTheory]
    [InlineData("ARCHIVE_PARTIAL_PENDING", "ARCHIVED,ARCHIVE_ACCEPTED,ARCHIVE_ACCEPTED", 0)]
    [InlineData("LIVE", "LIVE,ARCHIVE_ACCEPTED,UNARCHIVE_ACCEPTED", 1)]
    [InlineData("SHOPIFY_IN_PROGRESS", "LIVE,LIVE,LIVE", 0)]
    [InlineData("LIVE", "LIVE,LIVE,CREATE_RESULT_UNKNOWN", 2)]
    [InlineData("IMPORT_ACCEPTED", "IMPORT_ACCEPTED,CREATE_ACCEPTED,LIVE", 3)]
    public async Task AHalfDoneArchiveOrPublication_IsNotJudgedByAScan(string card, string rows, int judged)
    {
        var seed = await SeedAsync("ia-half", DateTimeOffset.UtcNow.AddDays(-2), rows.Split(','), card, PlatformCodes.Trendyol);
        await using var db = fixture.CreateContext();
        Assert.Equal(judged, await new ListingVerificationRules(db).VerifiableVariantLinks(seed.TenantId, seed.ConnectionId).CountAsync());
    }

    private sealed record Seed(Guid TenantId, Guid ConnectionId, Guid ProfileId, Guid ProductId, string[] Codes);

    // An imported card of three linked sizes: hbSku links with their merchantSku, no barcode on the listing rows (as on live).
    private async Task<Seed> SeedAsync(string code, DateTimeOffset saleStateReadAt, string[]? rows = null, string status = Accepted, string platform = PlatformCodes.Hepsiburada)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}", DisplayName = code, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platform, Environment = "PRODUCTION", DisplayName = code, ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}", Version = 1 };
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "Bluz", Description = "d", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        var profile = new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ProductId = product.Id, Enabled = true, DesiredStatus = "LIVE", ActualStatus = status, Source = ChannelListingProfileSource.MarketplaceImport };
        CreatedTenants.Add(tenant.Id);
        await using var db = fixture.CreateContext();
        db.AddRange(tenant, connection, product, profile);
        var codes = Enumerable.Range(0, 3).Select(size => platform == PlatformCodes.Hepsiburada ? $"HBCV0000{code.GetHashCode() & 0xFFF:X3}{size}" : $"77{code.GetHashCode() & 0xFFFF}{size}").ToArray();
        for (var size = 0; size < 3; size++)
        {
            var sku = $"{code}-{size}";
            var rowStatus = rows?[size] ?? Accepted;
            var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = sku, SkuNormalized = sku, Barcode = sku, BarcodeNormalized = sku, ModelCode = code, OptionSignature = sku, CreatedAt = now, UpdatedAt = now };
            db.Add(variant);
            db.Add(new ChannelListingVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProfileId = profile.Id, VariantId = variant.Id, ExternalSku = sku, DesiredStatus = "LIVE", ActualStatus = rowStatus, RejectionCode = rowStatus == "UPDATE_REJECTED" ? "MEDIA" : null });
            db.Add(new MarketplaceListingState { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = variant.Id, DesiredStatus = "LIVE", ActualStatus = rowStatus, PayloadHash = platform == PlatformCodes.Hepsiburada ? Hash : null });
            db.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = variant.Id, ExternalId = codes[size], ExternalSku = sku, LastSeenAt = saleStateReadAt, SaleState = ListingSaleState.OnSale, SaleStateReadAt = saleStateReadAt, Version = 1 });
        }
        await db.SaveChangesAsync();
        return new(tenant.Id, connection.Id, profile.Id, product.Id, codes);
    }

    private async Task AddJobAsync(Seed seed, Guid id, string jobType, string dedup, string payloadJson, JobStatus status, DateTimeOffset createdAt)
    {
        await using var db = fixture.CreateContext();
        db.IntegrationJobs.Add(new IntegrationJob { Id = id, TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, JobType = jobType, PayloadJson = payloadJson, PayloadVersion = 1, PayloadHash = "h", JobDedupKey = dedup, EffectIdempotencyKey = $"ia:{id:N}", Status = status, AvailableAt = createdAt, CorrelationId = "ia", CreatedAt = createdAt, CompletedAt = status is JobStatus.Pending or JobStatus.RetryScheduled ? null : createdAt.AddMinutes(2), Version = 1 }.Stamped());
        await db.SaveChangesAsync();
    }

    private Task AddUpdateAsync(Seed seed, DateTimeOffset createdAt, JobStatus status = JobStatus.Succeeded)
    {
        var id = Guid.CreateVersion7();
        const string none = "{\"items\":[]}";
        var payload = new ProductUpdateJobPayload(id, seed.ProductId, seed.ProfileId, "SUBMIT_DELIVERY", "APPROVED", Hash, none, none, none, none, null, null) { ProductOperationId = "PRODUCT_UPDATE:track" };
        return AddJobAsync(seed, id, MarketplaceJobTypes.ProductUpdate, $"product-update:{seed.ConnectionId:N}:{seed.ProductId:N}:{Hash}", JsonSerializer.Serialize(payload), status, createdAt);
    }

    private Task AddCheckAsync(Seed seed, JobStatus status, DateTimeOffset createdAt)
    {
        var id = Guid.CreateVersion7();
        return AddJobAsync(seed, id, MarketplaceJobTypes.ProductApprovalReconcile, $"product-approval:{seed.ConnectionId:N}:{seed.ProfileId:N}:{Hash}",
            JsonSerializer.Serialize(new ProductApprovalReconciliationJobPayload(id, seed.ProductId, seed.ProfileId, Hash, createdAt, createdAt.AddDays(7), "PRODUCT_UPDATE:track")), status, createdAt);
    }

    private async Task PassAsync()
    {
        await using var db = fixture.CreateContext();
        await ApprovalCheckQueue.QueueMissingAsync(db, DateTimeOffset.UtcNow, CancellationToken.None);
    }

    private async Task<JobExecutionResult> VerifyAsync(Seed seed, Port port)
    {
        var id = Guid.CreateVersion7();
        await AddJobAsync(seed, id, MarketplaceJobTypes.ListingVerify, $"ia-verify:{id:N}", "{}", JobStatus.Leased, DateTimeOffset.UtcNow);
        await using var read = fixture.CreateContext();
        var result = await RunAsync(seed, await read.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == id), port);
        await read.IntegrationJobs.Where(x => x.Id == id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Succeeded));
        return result;
    }

    private async Task<JobExecutionResult> RunAsync(Seed seed, IntegrationJob job, Port port)
    {
        await using var db = fixture.CreateContext();
        return await new MarketplaceJobProcessor(db, null!, null!, port, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider)
            .ProcessAsync(seed.TenantId, seed.ConnectionId, job.JobType, job.PayloadJson, "ia", CancellationToken.None, job.Id);
    }

    private async Task<List<string>> RowStatusesAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        return await db.ChannelListingVariants.AsNoTracking().Where(x => x.ProfileId == seed.ProfileId).OrderBy(x => x.ExternalSku).Select(x => x.ActualStatus).ToListAsync();
    }

    // The card's status and the one its sizes share.
    private async Task<(string Card, string Rows)> StatusesAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        var card = (await db.ChannelListingProfiles.AsNoTracking().SingleAsync(x => x.Id == seed.ProfileId)).ActualStatus;
        return (card, string.Join(",", (await RowStatusesAsync(seed)).Distinct()));
    }

    private async Task<int> OpenChecksAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        return await db.IntegrationJobs.CountAsync(x => x.TenantId == seed.TenantId && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile && x.Status == JobStatus.Pending);
    }

    private async Task<MarketplaceVariantLink> LinkAsync(Seed seed, int size)
    {
        await using var db = fixture.CreateContext();
        return await db.MarketplaceVariantLinks.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.ExternalId == seed.Codes[size]);
    }

    // The merchant's listings: the codes given, on sale. A single-code question is answered from the same list.
    private sealed class Port(IReadOnlyList<string> listed) : IProductPort
    {
        public Task<AdapterResult<AdapterPageResult<RemoteCatalogProduct>>> ListCatalogAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken)
        {
            RemoteCatalogProduct[] items = [.. listed.Where(_ => filter.Barcode is null && filter.ProductMainId is null)
                .Select(code => OwnCreatedListingLinksTests.Product(false, OwnCreatedListingLinksTests.Variant($"M-{code}", code) with { SaleState = ListingSaleState.OnSale }))];
            return Task.FromResult(AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Success(new(items, null, false)));
        }

        public Task<AdapterResult<RemotePublicationStatus>> GetPublicationStatusAsync(AdapterContext context, string barcode, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedVariantsAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationStatus>> GetOperationAsync(AdapterContext context, string externalOperationId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<AdapterPageResult<RemoteProduct>>> ListAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> CreateAsync(AdapterContext context, ProductPublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateUnapprovedAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedContentAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedDeliveryAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> ArchiveAsync(AdapterContext context, string payloadJson, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
