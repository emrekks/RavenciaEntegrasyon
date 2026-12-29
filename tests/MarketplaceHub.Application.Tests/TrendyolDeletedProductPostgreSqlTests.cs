using System.Net;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Live MZ048 on Trendyol (19-22 Dec 2026): approved, updated twice with the same payload, then archived and removed on Trendyol.
// The second update left the card at "Onay Bekliyor" with no approval check, and the panel never noticed the removal.
[Collection("postgres-integration")]
public sealed class TrendyolDeletedProductPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>, IAsyncLifetime
{
    private const string Hash = "H-SAME";
    private static readonly System.Collections.Concurrent.ConcurrentBag<Guid> CreatedTenants = [];

    public Task InitializeAsync() => Task.CompletedTask;

    // The approval jobs these tests queue are removed, so the lease tests of a later class never take one.
    public async Task DisposeAsync()
    {
        var tenantIds = CreatedTenants.ToArray();
        if (tenantIds.Length == 0) return;
        await using var db = fixture.CreateContext();
        await db.JobAttempts.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
    }

    // The 19 Dec sequence: update, approved, the same update again. The repeat gets a check of its own and ends live again.
    [PostgreSqlFact]
    public async Task ARepeatedUpdateWithTheSamePayload_IsFollowedByItsOwnApprovalCheck()
    {
        var seed = await SeedAsync("td-repeat", "LIVE");
        var port = new Port(_ => "APPROVED");

        Assert.True((await UpdateAsync(seed, port)).Succeeded);
        var first = await OpenCheckAsync(seed);
        Assert.True((await CheckAsync(seed, first, port)).Succeeded);
        Assert.Equal("LIVE", await ProfileStatusAsync(seed));

        Assert.True((await UpdateAsync(seed, port)).Succeeded);
        Assert.Equal("APPROVAL_PENDING", await ProfileStatusAsync(seed));
        var second = await OpenCheckAsync(seed);

        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(first.JobDedupKey, second.JobDedupKey);
        await using (var db = fixture.CreateContext())
            Assert.Equal($"{first.JobDedupKey}:retired:{first.Id:N}", (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == first.Id)).JobDedupKey);
        Assert.True((await CheckAsync(seed, second, port)).Succeeded);
        Assert.Equal("LIVE", await ProfileStatusAsync(seed));
    }

    // The rows as they stand on live: the last send is newer than the last check and nothing is open. The scheduler's pass queues
    // the check once; it stays out of the way of an open check, of an imported card and of a check made since the send.
    [PostgreSqlFact]
    public async Task ACardLeftWaitingWithoutACheck_GetsOneFromThePolicyPass_Once()
    {
        var now = DateTimeOffset.UtcNow;
        var stuck = await SeedAsync("td-stuck", "APPROVAL_PENDING");
        await AddJobAsync(stuck, MarketplaceJobTypes.ProductApprovalReconcile, $"product-approval:{stuck.ConnectionId:N}:{stuck.ProfileId:N}:{Hash}", "{}", JobStatus.Succeeded, now.AddDays(-2).AddMinutes(-20));
        await AddUpdateAsync(stuck, JobStatus.Succeeded, now.AddDays(-2));
        var imported = await SeedAsync("td-imported", "APPROVAL_PENDING", source: ChannelListingProfileSource.MarketplaceImport);
        var justChecked = await SeedAsync("td-checked", "APPROVAL_PENDING");
        await AddUpdateAsync(justChecked, JobStatus.Succeeded, now.AddHours(-3));
        await AddJobAsync(justChecked, MarketplaceJobTypes.ProductApprovalReconcile, $"product-approval:{justChecked.ConnectionId:N}:{justChecked.ProfileId:N}:{Hash}", "{}", JobStatus.Cancelled, now.AddHours(-2));
        var sending = await SeedAsync("td-sending", "APPROVAL_PENDING");
        await AddUpdateAsync(sending, JobStatus.RetryScheduled, now.AddDays(-2));

        for (var pass = 0; pass < 2; pass++)
        {
            await using var db = fixture.CreateContext();
            await new ScheduledJobProducer(db, fixture.TimeProvider, new ConfigurationBuilder().Build()).MaintainPoliciesAsync(includeDefaults: false, CancellationToken.None);
        }

        var check = await OpenCheckAsync(stuck);
        var payload = JsonSerializer.Deserialize<ProductApprovalReconciliationJobPayload>(check.PayloadJson)!;
        Assert.Equal((check.Id, stuck.ProductId, stuck.ProfileId, Hash), (payload.JobId, payload.ProductId, payload.ProfileId, payload.PayloadHash));
        await using var read = fixture.CreateContext();
        foreach (var other in new[] { imported, justChecked, sending })
            Assert.False(await read.IntegrationJobs.AnyAsync(x => x.TenantId == other.TenantId && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile && x.Status == JobStatus.Pending));
    }

    // Trendyol names no barcode of an approved card: asked twice, then "Bulunamadı". The links stay (nothing is reset to
    // unpublished), and price and stock are held from the first answer on.
    [PostgreSqlFact]
    public async Task APendingCardTrendyolNoLongerHas_IsAskedTwice_AndReadsNotFound()
    {
        var seed = await SeedAsync("td-gone", "APPROVAL_PENDING");
        await AddUpdateAsync(seed, JobStatus.Succeeded, DateTimeOffset.UtcNow.AddDays(-2));
        await using (var db = fixture.CreateContext()) await ApprovalCheckQueue.QueueMissingAsync(db, DateTimeOffset.UtcNow, CancellationToken.None);
        var check = await OpenCheckAsync(seed);
        var port = new Port(_ => "NOT_FOUND");

        var first = await CheckAsync(seed, check, port);

        Assert.Equal((JobCompletionKind.Retry, JobWaitingPolicy.NotFoundRecheckCode), (first.Kind, first.ErrorCode));
        Assert.True(JobWaitingPolicy.IsWaiting(first));
        Assert.Equal(ApprovedListingAnswers.RecheckDelay, JobLeaseService.EffectiveRetryDelay(check, first));
        Assert.Equal("APPROVAL_PENDING", await ProfileStatusAsync(seed));
        Assert.All(await LinksAsync(seed), link =>
        {
            Assert.Null(link.HealthStatus);
            Assert.Equal(ListingSendHold.NotFound, ListingSendHold.Reason(PlatformCodes.Trendyol, link));
        });

        // Asked again too soon (the card's refresh): the first answer still waits for its confirmation.
        Assert.Equal(JobWaitingPolicy.NotFoundRecheckCode, (await CheckAsync(seed, check, port)).ErrorCode);

        await RewindLookupsAsync(seed);
        var second = await CheckAsync(seed, check, port);

        Assert.True(second.Succeeded, second.ErrorCode);
        Assert.Equal("PRODUCT_NOT_FOUND_ON_MARKETPLACE", second.ErrorCode);
        var links = await LinksAsync(seed);
        Assert.Equal(3, links.Count);
        Assert.All(links, link =>
        {
            Assert.Equal(MarketplaceVariantLinkHealth.NotFound, link.HealthStatus);
            Assert.True(MarketplaceVariantLinkHealth.SkipsPush(link.HealthStatus, variantScoped: true));
        });
        await using (var db = fixture.CreateContext())
        {
            Assert.All(await db.JobVariantResults.AsNoTracking().Where(x => x.JobId == check.Id).ToListAsync(), row => Assert.Equal((JobVariantResultPolicy.NotFound, ApprovedListingAnswers.MissingReason), (row.Status, row.Reason)));
            // The sale state is kept: a read that sees the listing again lets its price and stock go again.
            Assert.All(await db.MarketplaceListingStates.AsNoTracking().Where(x => x.TenantId == seed.TenantId).ToListAsync(), state => Assert.Equal("LIVE", state.ActualStatus));
            Assert.Equal("Trendyol: 1 ürün (3 varyant) pazaryerinde bulunamadı.", (await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.Code == "LISTING_NOT_FOUND")).Summary);
        }
        // What the products list's mark is made of.
        var view = await PlatformStatusAsync(seed);
        Assert.Equal(("NOT_FOUND", 0, 3), (view.Status, view.MatchedVariantCount, view.MissingVariantCount));
        // Settled: the policy pass leaves the card alone.
        await SetStatusAsync(check.Id, JobStatus.Succeeded);
        await using (var db = fixture.CreateContext()) await ApprovalCheckQueue.QueueMissingAsync(db, DateTimeOffset.UtcNow.AddDays(3), CancellationToken.None);
        await using (var db = fixture.CreateContext()) Assert.False(await db.IntegrationJobs.AnyAsync(x => x.TenantId == seed.TenantId && x.Status == JobStatus.Pending));
    }

    // 27-1: the send's result expired unread; Trendyol lists the product late. The first "not found" does not call it unpublished
    // (it would be sent a second time); after a day it does.
    [PostgreSqlTheory]
    [InlineData(1, ProductBatchResultPolicy.ResultUnknownStatus)]
    [InlineData(25, "UNKNOWN")]
    public async Task ACardWhoseSendResultIsUnknown_KeepsItInItsFirstDay(int hours, string expected)
    {
        var seed = await SeedAsync("td-unknown", ProductBatchResultPolicy.ResultUnknownStatus);
        await using (var db = fixture.CreateContext()) await db.MarketplaceVariantLinks.Where(x => x.TenantId == seed.TenantId).ExecuteDeleteAsync();
        var jobId = Guid.CreateVersion7();
        var started = fixture.TimeProvider.GetUtcNow().AddHours(-hours);
        var check = await AddJobAsync(seed, MarketplaceJobTypes.ProductApprovalReconcile, $"product-approval:{seed.ConnectionId:N}:{seed.ProfileId:N}:{Hash}",
            JsonSerializer.Serialize(new ProductApprovalReconciliationJobPayload(jobId, seed.ProductId, seed.ProfileId, Hash, started, started.AddDays(7))), JobStatus.Pending, started, jobId);

        var result = await CheckAsync(seed, check, new Port(_ => "NOT_FOUND"));

        Assert.Equal(hours < 24, result.Kind == JobCompletionKind.Retry);
        await using (var db = fixture.CreateContext())
            Assert.All(await db.ChannelListingVariants.AsNoTracking().Where(x => x.TenantId == seed.TenantId).ToListAsync(), listing => Assert.Equal(expected, listing.ActualStatus));
        // The next look finds the card as the first one left it, so it is not reset then either.
        if (hours < 24) Assert.Equal(JobCompletionKind.Retry, (await CheckAsync(seed, check, new Port(_ => "NOT_FOUND"))).Kind);
    }

    [PostgreSqlFact]
    public async Task ACardOfWhichTrendyolLostOneVariant_StaysLive_WithThatVariantMissing()
    {
        var seed = await SeedAsync("td-part", "APPROVAL_PENDING");
        var check = await QueueCheckAsync(seed);
        var port = new Port(barcode => barcode.EndsWith("-0", StringComparison.Ordinal) ? "NOT_FOUND" : "APPROVED");

        Assert.Equal(JobWaitingPolicy.NotFoundRecheckCode, (await CheckAsync(seed, check, port)).ErrorCode);
        await RewindLookupsAsync(seed);
        Assert.True((await CheckAsync(seed, check, port)).Succeeded);

        Assert.Equal("LIVE", await ProfileStatusAsync(seed));
        var view = await PlatformStatusAsync(seed);
        Assert.Equal(("PARTIAL_LIVE", 2, 1), (view.Status, view.MatchedVariantCount, view.MissingVariantCount));
    }

    // One "not found" between two answers that name the product (it moves between Trendyol's lists) breaks nothing.
    [PostgreSqlFact]
    public async Task AProductNamedAgainAfterOneMiss_GoesLive_AndItsSendsGoAgain()
    {
        var seed = await SeedAsync("td-blink", "APPROVAL_PENDING");
        var check = await QueueCheckAsync(seed);
        Assert.Equal(JobWaitingPolicy.NotFoundRecheckCode, (await CheckAsync(seed, check, new Port(_ => "NOT_FOUND"))).ErrorCode);

        Assert.True((await CheckAsync(seed, check, new Port(_ => "APPROVED"))).Succeeded);

        Assert.Equal("LIVE", await ProfileStatusAsync(seed));
        Assert.All(await LinksAsync(seed), link => Assert.Null(ListingSendHold.Reason(PlatformCodes.Trendyol, link)));
    }

    [PostgreSqlFact]
    public async Task AnArchivedCard_StaysAListing_ReadAsClosedToSale()
    {
        var seed = await SeedAsync("td-archived", "APPROVAL_PENDING");
        var check = await QueueCheckAsync(seed);

        Assert.True((await CheckAsync(seed, check, new Port(_ => "ARCHIVED"))).Succeeded);

        Assert.Equal("LIVE", await ProfileStatusAsync(seed));
        Assert.All(await LinksAsync(seed), link =>
        {
            Assert.Equal((null, ListingSaleState.OffSale, ListingSaleState.Archived), (link.HealthStatus, link.SaleState, link.SaleStateReason));
            Assert.Equal(ListingSaleState.Archived, ListingSendHold.Reason(PlatformCodes.Trendyol, link));
        });
    }

    // The adapter says NOT_FOUND only after the approved, the unapproved and the archived lists, each asked by the barcode.
    [PostgreSqlFact]
    public async Task TheStatusRead_AsksTheArchivedListBeforeItSaysNotFound()
    {
        var seed = await SeedAsync("td-http", "APPROVAL_PENDING");
        var dataProtection = new EphemeralDataProtectionProvider();
        await using var db = fixture.CreateContext();
        await db.PlatformConnections.Where(x => x.Id == seed.ConnectionId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SettingsJson, "{\"UserAgentIdentity\":\"ravencia-contract-test\"}"));
        db.PlatformCredentials.Add(new PlatformCredential
        {
            Id = Guid.CreateVersion7(),
            TenantId = seed.TenantId,
            ConnectionId = seed.ConnectionId,
            CredentialType = "TRENDYOL_API_KEY",
            ProtectedPayload = MarketplaceHub.Infrastructure.Security.BoundSecret.ProtectForConnection(dataProtection.CreateProtector("MarketplaceHub.PlatformCredential.v1"), seed.TenantId, seed.ConnectionId,
                JsonSerializer.Serialize(new { ApiKey = "test-key", ApiSecret = "test-secret" })),
            MaskedHint = "test",
            CreatedAt = DateTimeOffset.UtcNow,
            Version = 1
        });
        await db.SaveChangesAsync();
        const string archived = """{"content":[{"contentId":91,"variants":[{"variantId":910,"barcode":"td-http-0","archived":true,"onSale":false}]}]}""";
        var http = new ListsHandler(uri => uri.Query.Contains("status=archived", StringComparison.Ordinal) && uri.Query.Contains("td-http-0", StringComparison.Ordinal) ? archived : """{"content":[]}""");
        var client = new TrendyolHttpClient(http, new TrendyolAuthenticationHandler(db, dataProtection, Options.Create(new TrendyolOptions()), NullLogger<TrendyolAuthenticationHandler>.Instance),
            new ConfigurationBuilder().Build(), Options.Create(new TrendyolOptions()), TimeProvider.System, NullLogger<TrendyolHttpClient>.Instance);
        var context = new AdapterContext(seed.TenantId, seed.ConnectionId, "td-http", "td-http", DateTimeOffset.UtcNow.AddMinutes(1));

        var found = await client.GetPublicationStatusAsync(context, "td-http-0", CancellationToken.None);
        var missing = await client.GetPublicationStatusAsync(context, "td-http-1", CancellationToken.None);

        Assert.True(found.IsSuccess, $"{found.Error?.Code}: {found.Error?.SafeMessage}");
        Assert.Equal(("ARCHIVED", "910"), (found.Value!.Status, found.Value.ExternalVariantId));
        Assert.Equal("NOT_FOUND", missing.Value!.Status);
        Assert.Equal(["approved", "unapproved", "approved"], http.Asked.TakeLast(3).Select(uri => uri.Segments[^1]).ToArray());
        await db.PlatformCredentials.Where(x => x.TenantId == seed.TenantId).ExecuteDeleteAsync();
    }

    private sealed record Seed(Guid TenantId, Guid ConnectionId, Guid ProfileId, Guid ProductId, string ConnectionName);

    // A Trendyol card of three variants approved before (numeric variant ids, seen there, no barcode of their own on the links, as
    // the approval check makes them), its listing states LIVE and its profile as asked.
    private async Task<Seed> SeedAsync(string code, string status, string? source = null)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}", DisplayName = code, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "PRODUCTION", DisplayName = code, ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V2", SettingsJson = "{\"ExternalWritesEnabled\":true}", Version = 1 };
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "Bluz", Description = "Likralı", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        var profile = new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ProductId = product.Id, Enabled = true, DesiredStatus = "LIVE", ActualStatus = status, Source = source };
        CreatedTenants.Add(tenant.Id);
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.Products.Add(product);
        db.ChannelListingProfiles.Add(profile);
        for (var size = 0; size < 3; size++)
        {
            var barcode = $"{code}-{size}";
            var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = barcode, SkuNormalized = barcode, Barcode = barcode, BarcodeNormalized = barcode, ModelCode = code, OptionSignature = barcode, CreatedAt = now, UpdatedAt = now };
            db.ProductVariants.Add(variant);
            db.ChannelListingVariants.Add(new ChannelListingVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProfileId = profile.Id, VariantId = variant.Id, ExternalSku = barcode, ExternalBarcode = barcode, DesiredStatus = "LIVE", ActualStatus = status });
            db.MarketplaceListingStates.Add(new MarketplaceListingState { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = variant.Id, DesiredStatus = "LIVE", ActualStatus = "LIVE", PayloadHash = Hash });
            db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = variant.Id, ExternalId = $"91{size}", LastSeenAt = now.AddDays(-2), Version = 1 });
        }
        await db.SaveChangesAsync();
        return new(tenant.Id, connection.Id, profile.Id, product.Id, connection.DisplayName);
    }

    private async Task<IntegrationJob> AddJobAsync(Seed seed, string jobType, string dedup, string payloadJson, JobStatus status, DateTimeOffset createdAt, Guid? id = null)
    {
        await using var db = fixture.CreateContext();
        var jobId = id ?? Guid.CreateVersion7();
        var job = new IntegrationJob { Id = jobId, TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, JobType = jobType, PayloadJson = payloadJson, PayloadVersion = 1, PayloadHash = "h", JobDedupKey = dedup, EffectIdempotencyKey = $"td:{jobId:N}", Status = status, AvailableAt = createdAt, CorrelationId = "td", CreatedAt = createdAt, Version = 1 }.Stamped();
        db.IntegrationJobs.Add(job);
        await db.SaveChangesAsync();
        return job;
    }

    // An approved-product update in its last step, with nothing left to send (the batch before it was answered).
    private Task<IntegrationJob> AddUpdateAsync(Seed seed, JobStatus status, DateTimeOffset createdAt)
    {
        var jobId = Guid.CreateVersion7();
        const string none = "{\"items\":[]}";
        var payload = new ProductUpdateJobPayload(jobId, seed.ProductId, seed.ProfileId, "SUBMIT_DELIVERY", "APPROVED", Hash, none, none, none, none, null, null);
        return AddJobAsync(seed, MarketplaceJobTypes.ProductUpdate, $"product-update:{seed.ConnectionId:N}:{seed.ProductId:N}:{Hash}{(status == JobStatus.Pending ? $":{jobId:N}" : "")}", JsonSerializer.Serialize(payload), status, createdAt, jobId);
    }

    private async Task<JobExecutionResult> UpdateAsync(Seed seed, Port port) => await RunAsync(seed, await AddUpdateAsync(seed, JobStatus.Pending, DateTimeOffset.UtcNow), port);

    private async Task<IntegrationJob> QueueCheckAsync(Seed seed)
    {
        await AddUpdateAsync(seed, JobStatus.Succeeded, DateTimeOffset.UtcNow.AddMinutes(-5));
        await using (var db = fixture.CreateContext()) await ApprovalCheckQueue.QueueMissingAsync(db, DateTimeOffset.UtcNow, CancellationToken.None);
        return await OpenCheckAsync(seed);
    }

    private async Task<IntegrationJob> OpenCheckAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        return await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile && x.Status == JobStatus.Pending);
    }

    private async Task<JobExecutionResult> CheckAsync(Seed seed, IntegrationJob check, Port port) => await RunAsync(seed, check, port);

    // One run of the job; a succeeded run closes it, as the lease service would.
    private async Task<JobExecutionResult> RunAsync(Seed seed, IntegrationJob job, Port port)
    {
        JobExecutionResult result;
        await using (var db = fixture.CreateContext())
            result = await new MarketplaceJobProcessor(db, null!, null!, port, null!, null!, null!, null!, null!, null!, null!,
                    new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build(), fixture.TimeProvider)
                .ProcessAsync(seed.TenantId, seed.ConnectionId, job.JobType, job.PayloadJson, "td", CancellationToken.None, job.Id);
        if (result.Succeeded) await SetStatusAsync(job.Id, JobStatus.Succeeded);
        return result;
    }

    private async Task SetStatusAsync(Guid jobId, JobStatus status)
    {
        await using var db = fixture.CreateContext();
        await db.IntegrationJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, status));
    }

    // The first "not found" answer happened a quarter of an hour ago.
    private async Task RewindLookupsAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        await db.MarketplaceVariantLinks.Where(x => x.TenantId == seed.TenantId && x.LastLookupAt != null).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastLookupAt, DateTimeOffset.UtcNow.AddMinutes(-15)));
    }

    private async Task<List<MarketplaceVariantLink>> LinksAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        return await db.MarketplaceVariantLinks.AsNoTracking().Where(x => x.TenantId == seed.TenantId).ToListAsync();
    }

    private async Task<string> ProfileStatusAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        return (await db.ChannelListingProfiles.AsNoTracking().SingleAsync(x => x.Id == seed.ProfileId)).ActualStatus;
    }

    private async Task<ProductPlatformStatusView> PlatformStatusAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        var service = CatalogServiceGraph.Create(db, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider, new MemoryCache(new MemoryCacheOptions()));
        var view = (await service.GetProductAsync(seed.TenantId, seed.ProductId, CancellationToken.None)).Value!;
        return Assert.Single(view.PlatformStatuses!, x => x.Platform == seed.ConnectionName);
    }

    private sealed class ListsHandler(Func<Uri, string> answer) : HttpMessageHandler, IHttpClientFactory
    {
        public List<Uri> Asked { get; } = [];
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer(request.RequestUri!), Encoding.UTF8, "application/json") });
        }
    }

    // Trendyol's status per barcode; approved and archived ones carry the variant id the links hold.
    private sealed class Port(Func<string, string> statusOf) : IProductPort
    {
        public Task<AdapterResult<RemotePublicationStatus>> GetPublicationStatusAsync(AdapterContext context, string barcode, CancellationToken cancellationToken)
        {
            var status = statusOf(barcode);
            return Task.FromResult(AdapterResult<RemotePublicationStatus>.Success(status is "APPROVED" or "ARCHIVED"
                ? new RemotePublicationStatus(barcode, status, $"77{context.ConnectionId.GetHashCode() & 0xFFFF}", $"91{barcode[^1]}", null, "{}")
                : new RemotePublicationStatus(barcode, status, null, null, null, "{}")));
        }

        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedVariantsAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationStatus>> GetOperationAsync(AdapterContext context, string externalOperationId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<AdapterPageResult<RemoteCatalogProduct>>> ListCatalogAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<AdapterPageResult<RemoteProduct>>> ListAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> CreateAsync(AdapterContext context, ProductPublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateUnapprovedAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedContentAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedDeliveryAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> ArchiveAsync(AdapterContext context, string payloadJson, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
