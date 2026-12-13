using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The late re-read of a refused Hepsiburada product update (13 Dec 2026, SLR007: Hepsiburada answered MEDIA REJECTED at
// the +2 min poll for an update it nevertheless applied; which reading holds is not known). A refused update queues a
// read-only check of the same trackingId at about +15 min and +1 h; only positive evidence changes the variant, nothing
// is ever sent again. Each scenario runs the update to its refusal, then the check as the queue would, and keeps the
// fake marketplace's call log. Synthetic data only.
[Collection("postgres-integration")]
public sealed class HepsiburadaUpdateLateReadPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly IConfiguration Settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["FeatureFlags:ExternalWrites"] = "true",
        ["Hepsiburada:AuthenticationMode"] = "BASIC"
    }).Build();

    private static RemoteOperationLine Refused(string hbSku, string productStatus = "COMPLETED") =>
        new(hbSku, false, hbSku, "MEDIA: 3. görsel için verilen linkte geçerli bir görsel yer almalıdır", false, "UPDATE_REJECTED",
            ["MEDIA: 3. görsel için verilen linkte geçerli bir görsel yer almalıdır"], ["NAME"], $"productStatus={productStatus}; MEDIA=REJECTED, NAME=APPROVED");

    private static RemoteOperationStatus Answer(params RemoteOperationLine[] lines) => new("PRODUCT_UPDATE:trk", "COMPLETED", lines);
    private static readonly RemoteOperationStatus RefusedAgain = Answer(Refused("HBV-A"), Refused("HBV-B"));
    private static readonly RemoteOperationStatus Approved = Answer(
        new("HBV-A", true, "HBV-A", null, false, "UPDATE_APPROVED", ApprovedFields: ["MEDIA", "NAME"]),
        new("HBV-B", true, "HBV-B", null, false, "UPDATE_APPROVED", ApprovedFields: ["MEDIA", "NAME"]));
    private static readonly RemoteOperationStatus Empty = new("PRODUCT_UPDATE:trk", "IN_PROGRESS", []);

    [PostgreSqlTheory]
    [InlineData("COMPLETED")]
    [InlineData("UNCOMPLETED")]
    public async Task ARefusalIsReportedAsHepsiburadasAndItsCodesAreRecorded(string productStatus)
    {
        var seed = await SeedAsync($"hb-late-codes-{productStatus}");
        var port = new Port(Answer(Refused("HBV-A", productStatus), Refused("HBV-B", productStatus)));

        var refusal = await RefuseAsync(seed, port);

        Assert.Equal("PRODUCT_UPDATE_REJECTED", refusal.ErrorCode);
        Assert.StartsWith("Hepsiburada ret bildirdi (tüm varyantlar); sonuç +15 dk ve +1 sa'te yeniden okunacak.", refusal.ErrorSummary);
        Assert.Contains("MEDIA: 3. görsel", refusal.ErrorSummary);
        // The job keeps the trackingId it was answered under.
        Assert.Equal("PRODUCT_UPDATE:trk", refusal.RemoteRequestId);
        await using var db = fixture.CreateContext();
        var reasons = await db.JobVariantResults.AsNoTracking().Where(x => x.JobId == seed.UpdateJobId).Select(x => x.Reason).ToListAsync();
        Assert.Equal(2, reasons.Count);
        Assert.All(reasons, reason => Assert.Contains($"Hepsiburada yanıtı: productStatus={productStatus}; MEDIA=REJECTED, NAME=APPROVED", reason));
        var check = await LateReadJobAsync(seed);
        Assert.InRange(check.AvailableAt, seed.Now + TimeSpan.FromMinutes(15), seed.Now + TimeSpan.FromMinutes(16));
    }

    [PostgreSqlFact]
    public async Task ALateReadThatApprovesSettlesTheVariantsAsAFirstAcceptanceWould()
    {
        var seed = await SeedAsync("hb-late-approved");
        var port = new Port(RefusedAgain);
        await RefuseAsync(seed, port);
        port.Answers.Enqueue(Approved);

        var result = await RunLateReadAsync(seed, port);

        Assert.Equal(ProductJobService.LateReadLaterApprovedCode, result.ErrorCode);
        Assert.Contains("Hepsiburada sonradan onayladı", result.ErrorSummary);
        await using var db = fixture.CreateContext();
        var listings = await db.ChannelListingVariants.AsNoTracking().Where(x => x.ProfileId == seed.ProfileId && x.VariantId != seed.VariantNotSent).ToListAsync();
        Assert.All(listings, listing => Assert.Equal(("IMPORT_ACCEPTED", (string?)null), (listing.ActualStatus, listing.RejectionCode)));
        // A variant on sale stays on sale; the variant left out of the update is untouched.
        Assert.All(await db.MarketplaceListingStates.AsNoTracking().Where(x => x.ConnectionId == seed.ConnectionId && x.VariantId != seed.VariantNotSent).ToListAsync(),
            state => Assert.Equal(("LIVE", (string?)null), (state.ActualStatus, state.LastRejectionCode)));
        Assert.Equal("UNKNOWN", (await db.ChannelListingVariants.AsNoTracking().SingleAsync(x => x.VariantId == seed.VariantNotSent)).ActualStatus);
        Assert.Equal("IMPORT_ACCEPTED", (await db.ChannelListingProfiles.AsNoTracking().SingleAsync(x => x.Id == seed.ProfileId)).ActualStatus);
        // The refused update is closed with the later-success marker, its history kept.
        var update = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == seed.UpdateJobId);
        Assert.Equal((JobStatus.Cancelled, PublicationJobSupersession.Code), (update.Status, update.LastErrorCode));
        Assert.Contains("Hepsiburada sonradan onayladı", update.LastErrorSummary);
        // The approval check a first acceptance queues follows, under the update's own trackingId.
        var approval = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.JobDedupKey.StartsWith("product-approval:"));
        Assert.Contains("PRODUCT_UPDATE:trk", approval.PayloadJson);
        Assert.Equal(["products.GetOperation"], port.Calls);
    }

    [PostgreSqlFact]
    public async Task LateReadsThatStillRefuseChangeNothingAndNeverExceedTwo()
    {
        var seed = await SeedAsync("hb-late-refused");
        var port = new Port(RefusedAgain);
        await RefuseAsync(seed, port);
        port.Answers.Enqueue(RefusedAgain);
        port.Answers.Enqueue(RefusedAgain);
        port.Answers.Enqueue(Approved);

        var first = await RunLateReadAsync(seed, port);
        Assert.Equal(ProductJobService.LateReadPendingCode, first.ErrorCode);
        Assert.True(JobWaitingPolicy.IsWaiting(first));
        // The second read is due an hour after the refusal (the test clock does not wait the first quarter).
        Assert.InRange(first.RetryAfter!.Value, TimeSpan.FromMinutes(59), TimeSpan.FromHours(1));
        var second = await RunLateReadAsync(seed, port);
        // The queue would not run it again; even when it does, no third read is made.
        var third = await RunLateReadAsync(seed, port);

        Assert.Equal(ProductJobService.LateReadUnchangedCode, second.ErrorCode);
        Assert.Equal(ProductJobService.LateReadUnchangedCode, third.ErrorCode);
        Assert.Equal(["products.GetOperation", "products.GetOperation"], port.Calls);
        await using var db = fixture.CreateContext();
        Assert.All(await db.ChannelListingVariants.AsNoTracking().Where(x => x.ProfileId == seed.ProfileId && x.VariantId != seed.VariantNotSent).ToListAsync(),
            listing => Assert.Equal("UPDATE_REJECTED", listing.ActualStatus));
        var update = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == seed.UpdateJobId);
        Assert.Equal((JobStatus.Blocked, "PRODUCT_UPDATE_REJECTED"), (update.Status, update.LastErrorCode));
        Assert.StartsWith("Hepsiburada ret bildirdi (tüm varyantlar); yeniden okumalarda değişmedi.", update.LastErrorSummary);
        Assert.False(await db.IntegrationJobs.AnyAsync(x => x.TenantId == seed.TenantId && x.JobDedupKey.StartsWith("product-approval:")));
    }

    [PostgreSqlTheory]
    [InlineData("empty")]
    [InlineData("failed")]
    [InlineData("in-review")]
    public async Task AnEmptyOrUnknownLateAnswerChangesNothing(string kind)
    {
        var seed = await SeedAsync($"hb-late-{kind}");
        var port = new Port(RefusedAgain);
        await RefuseAsync(seed, port);
        for (var read = 0; read < 2; read++)
        {
            if (kind == "failed") port.Failures.Enqueue(new AdapterError(AdapterErrorClass.ContractViolation, "HEPSIBURADA_PRODUCT_STATUS_CONTRACT_INVALID", "yanıt okunamadı", 502, null, null));
            else port.Answers.Enqueue(kind == "empty" ? Empty : Answer(new("HBV-A", true, "HBV-A", null, false, "UPDATE_IN_REVIEW"), new("HBV-B", true, "HBV-B", null, false, "UPDATE_IN_REVIEW")));
        }

        await RunLateReadAsync(seed, port);
        var last = await RunLateReadAsync(seed, port);

        Assert.Equal(kind == "in-review" ? ProductJobService.LateReadUnchangedCode : ProductJobService.LateReadUnreadCode, last.ErrorCode);
        Assert.Equal(2, port.Calls.Count);
        await using var db = fixture.CreateContext();
        Assert.All(await db.ChannelListingVariants.AsNoTracking().Where(x => x.ProfileId == seed.ProfileId && x.VariantId != seed.VariantNotSent).ToListAsync(),
            listing => Assert.Equal("UPDATE_REJECTED", listing.ActualStatus));
        Assert.Equal(JobStatus.Blocked, (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == seed.UpdateJobId)).Status);
    }

    // A connection turned off: the processor's own gate stops the check before it runs (CONNECTION_INACTIVE, a setting
    // block), so no read is made and nothing changes.
    [PostgreSqlFact]
    public async Task AConnectionTurnedOffIsNotRead()
    {
        var seed = await SeedAsync("hb-late-off");
        var port = new Port(RefusedAgain);
        await RefuseAsync(seed, port);
        await using (var db = fixture.CreateContext())
            await db.PlatformConnections.Where(x => x.Id == seed.ConnectionId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, ConnectionStatus.Disabled));
        port.Answers.Enqueue(Approved);

        var first = await RunLateReadAsync(seed, port);
        var second = await RunLateReadAsync(seed, port);

        Assert.Equal((JobCompletionKind.Blocked, "CONNECTION_INACTIVE"), (first.Kind, first.ErrorCode));
        Assert.Equal("CONNECTION_INACTIVE", second.ErrorCode);
        Assert.Empty(port.Calls);
        await using var check = fixture.CreateContext();
        Assert.Equal(0, JsonSerializer.Deserialize<ProductApprovalReconciliationJobPayload>((await LateReadJobAsync(seed)).PayloadJson)!.LateRead!.ReadsDone);
        Assert.All(await check.ChannelListingVariants.AsNoTracking().Where(x => x.ProfileId == seed.ProfileId && x.VariantId != seed.VariantNotSent).ToListAsync(),
            listing => Assert.Equal("UPDATE_REJECTED", listing.ActualStatus));
        Assert.Equal(JobStatus.Blocked, (await check.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == seed.UpdateJobId)).Status);
    }

    // Reactivated after the read window: the check ends without a read and says the result could not be read.
    [PostgreSqlFact]
    public async Task ACheckRunAfterItsWindowEndsWithoutARead()
    {
        var seed = await SeedAsync("hb-late-window");
        var port = new Port(RefusedAgain);
        await RefuseAsync(seed, port);
        await using (var db = fixture.CreateContext())
        {
            var check = await db.IntegrationJobs.SingleAsync(x => x.TenantId == seed.TenantId && x.JobDedupKey.StartsWith(ProductJobService.LateReadDedupPrefix));
            var payload = JsonSerializer.Deserialize<ProductApprovalReconciliationJobPayload>(check.PayloadJson)!;
            check.PayloadJson = JsonSerializer.Serialize(payload with { StartedAt = payload.StartedAt.AddHours(-4), DeadlineAt = payload.DeadlineAt.AddHours(-4) });
            await db.SaveChangesAsync();
        }
        port.Answers.Enqueue(Approved);

        var result = await RunLateReadAsync(seed, port);

        Assert.Equal(ProductJobService.LateReadUnreadCode, result.ErrorCode);
        Assert.Empty(port.Calls);
        await using var after = fixture.CreateContext();
        Assert.Contains("yeniden okunamadı", (await after.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == seed.UpdateJobId)).LastErrorSummary);
    }

    [PostgreSqlFact]
    public async Task AVariantSentAgainSinceIsNotReadFor()
    {
        var seed = await SeedAsync("hb-late-resent");
        var port = new Port(RefusedAgain);
        await RefuseAsync(seed, port);
        await using (var db = fixture.CreateContext())
            await db.MarketplaceListingStates.Where(x => x.ConnectionId == seed.ConnectionId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.PayloadHash, "H-NEWER"));
        port.Answers.Enqueue(Approved);

        var result = await RunLateReadAsync(seed, port);

        Assert.Equal(ProductJobService.LateReadStoppedCode, result.ErrorCode);
        Assert.Empty(port.Calls);
    }

    // The update run to its refusal by the job processor, then marked blocked with its result as the queue would.
    private async Task<JobExecutionResult> RefuseAsync(Seed seed, Port port)
    {
        JobExecutionResult result = JobExecutionResult.Success();
        for (var run = 0; run < 6; run++)
        {
            await using var db = fixture.CreateContext();
            var payload = await db.IntegrationJobs.AsNoTracking().Where(x => x.Id == seed.UpdateJobId).Select(x => x.PayloadJson).SingleAsync();
            result = await Processor(db, port).ProcessAsync(seed.TenantId, seed.ConnectionId, MarketplaceJobTypes.ProductUpdate, payload, "hb-late", CancellationToken.None, seed.UpdateJobId);
            if (result.Kind != JobCompletionKind.Retry) break;
        }
        Assert.Equal(JobCompletionKind.Blocked, result.Kind);
        await using (var db = fixture.CreateContext())
            await db.IntegrationJobs.Where(x => x.Id == seed.UpdateJobId).ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Status, JobStatus.Blocked).SetProperty(x => x.LastErrorCode, result.ErrorCode).SetProperty(x => x.LastErrorSummary, result.ErrorSummary));
        port.Calls.Clear();
        return result;
    }

    private async Task<IntegrationJob> LateReadJobAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        return await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile
            && x.JobDedupKey == $"{ProductJobService.LateReadDedupPrefix}:{seed.ConnectionId:N}:{seed.UpdateJobId:N}");
    }

    private async Task<JobExecutionResult> RunLateReadAsync(Seed seed, Port port)
    {
        var check = await LateReadJobAsync(seed);
        await using var db = fixture.CreateContext();
        return await Processor(db, port).ProcessAsync(seed.TenantId, seed.ConnectionId, check.JobType, check.PayloadJson, "hb-late-read", CancellationToken.None, check.Id);
    }

    private MarketplaceJobProcessor Processor(AppDbContext db, Port port) =>
        new(db, null!, null!, port, null!, null!, null!, null!, null!, null!, null!, Settings, fixture.TimeProvider);

    private sealed record Seed(Guid TenantId, Guid ConnectionId, Guid ProfileId, Guid UpdateJobId, Guid VariantA, Guid VariantB, Guid VariantNotSent, DateTimeOffset Now);

    // A Hepsiburada colour card on sale: sizes A and B (HBV-A, HBV-B) sent in a content update whose answer is due; C left out.
    private async Task<Seed> SeedAsync(string code)
    {
        var now = fixture.TimeProvider.GetUtcNow();
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}", DisplayName = code, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "HEPSIBURADA", Environment = "PRODUCTION", DisplayName = code, ExternalStoreId = $"m-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{\"ExternalWritesEnabled\":true}", Version = 1 };
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "Elbise", Description = "Örme", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        var profile = new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ProductId = product.Id, Enabled = true, DesiredStatus = "LIVE", ActualStatus = "UPDATE_IN_PROGRESS" };
        ProductVariant Variant(string sku) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = sku, SkuNormalized = sku, Barcode = sku, BarcodeNormalized = sku, ModelCode = code, OptionSignature = sku, CreatedAt = now, UpdatedAt = now };
        var a = Variant($"{code}-A");
        var b = Variant($"{code}-B");
        var c = Variant($"{code}-C");
        var jobId = Guid.CreateVersion7();
        const string items = """{"merchantId":"m","items":[{"hbSku":"HBV-A","image1":"https://cdn.example.com/1.jpg"},{"hbSku":"HBV-B","image1":"https://cdn.example.com/1.jpg"}]}""";
        var payload = JsonSerializer.Serialize(new ProductUpdateJobPayload(jobId, product.Id, profile.Id, "POLL_CONTENT", "APPROVED", "H-UPD",
            "{}", items, """{"items":[]}""", """{"items":[]}""", "PRODUCT_UPDATE:trk", now.AddMinutes(-2), NotSentVariantIds: [c.Id]));
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.Products.Add(product);
        db.ChannelListingProfiles.Add(profile);
        db.ProductVariants.AddRange(a, b, c);
        foreach (var (variant, hash, status) in new[] { (a, "H-UPD", "LIVE"), (b, "H-UPD", "LIVE"), (c, "H-OLD", "UNKNOWN") })
        {
            db.ChannelListingVariants.Add(new ChannelListingVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProfileId = profile.Id, VariantId = variant.Id, ExternalSku = variant.Sku, ExternalBarcode = variant.Sku, DesiredStatus = "LIVE", ActualStatus = status });
            db.MarketplaceListingStates.Add(new MarketplaceListingState { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = variant.Id, DesiredStatus = "LIVE", ActualStatus = status, PayloadHash = hash });
        }
        db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = a.Id, ExternalId = "HBV-A", ExternalSku = a.Sku, ExternalBarcode = a.Sku, Version = 1 });
        db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = b.Id, ExternalId = "HBV-B", ExternalSku = b.Sku, ExternalBarcode = b.Sku, Version = 1 });
        // The write evidence a connection test leaves, which the update's later phases ask for before they go.
        foreach (var capability in new[] { MarketplaceCapabilities.PriceWrite, MarketplaceCapabilities.InventoryWrite })
            db.PlatformCapabilities.Add(new PlatformCapability { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, Code = capability, SupportLevel = CapabilitySupportLevel.Supported, ApiVersion = connection.ApiVersion, Environment = connection.Environment, StoreScope = connection.ExternalStoreId, SourceUrl = $"https://{CapabilityEvidencePolicy.OfficialDocumentationHost("HEPSIBURADA")}/docs", SourceVersion = "V1", VerifiedAt = now.AddDays(-1), Version = 1 });
        db.IntegrationJobs.Add(new IntegrationJob { Id = jobId, TenantId = tenant.Id, ConnectionId = connection.Id, JobType = MarketplaceJobTypes.ProductUpdate, PayloadJson = payload, PayloadVersion = 1, PayloadHash = "h", JobDedupKey = $"hb-late:{jobId:N}", EffectIdempotencyKey = $"hb-late:{jobId:N}", Status = JobStatus.Pending, AvailableAt = now, CorrelationId = "hb-late", CreatedAt = now, Version = 1 }.Stamped());
        await db.SaveChangesAsync();
        return new(tenant.Id, connection.Id, profile.Id, jobId, a.Id, b.Id, c.Id, now);
    }

    // Answers the trackingId reads in turn (the first is the update's own +2 min poll) and logs every call; any send fails
    // the test.
    private sealed class Port : IProductPort
    {
        public Port(RemoteOperationStatus first) => Answers.Enqueue(first);
        public Queue<RemoteOperationStatus> Answers { get; } = new();
        public Queue<AdapterError> Failures { get; } = new();
        public List<string> Calls { get; } = [];

        public Task<AdapterResult<RemoteOperationStatus>> GetOperationAsync(AdapterContext context, string externalOperationId, CancellationToken cancellationToken)
        {
            Calls.Add("products.GetOperation");
            Assert.Equal("PRODUCT_UPDATE:trk", externalOperationId);
            if (Failures.TryDequeue(out var error)) return Task.FromResult(AdapterResult<RemoteOperationStatus>.Failure(error));
            return Task.FromResult(AdapterResult<RemoteOperationStatus>.Success(Answers.Dequeue()));
        }

        private Task<T> Send<T>(string name) { Calls.Add(name); throw new InvalidOperationException($"{name}: a late read never sends."); }
        public Task<AdapterResult<RemoteOperationRef>> CreateAsync(AdapterContext context, ProductPublication publication, CancellationToken cancellationToken) => Send<AdapterResult<RemoteOperationRef>>("products.Create");
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedVariantsAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => Send<AdapterResult<RemoteOperationRef>>("products.UpdateApprovedVariants");
        public Task<AdapterResult<RemoteOperationRef>> ArchiveAsync(AdapterContext context, string payloadJson, CancellationToken cancellationToken) => Send<AdapterResult<RemoteOperationRef>>("products.Archive");
        public Task<AdapterResult<AdapterPageResult<RemoteCatalogProduct>>> ListCatalogAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<AdapterPageResult<RemoteProduct>>> ListAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateUnapprovedAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => Send<AdapterResult<RemoteOperationRef>>("products.UpdateUnapproved");
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedContentAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => Send<AdapterResult<RemoteOperationRef>>("products.UpdateApprovedContent");
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedDeliveryAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => Send<AdapterResult<RemoteOperationRef>>("products.UpdateApprovedDelivery");
        public Task<AdapterResult<RemotePublicationStatus>> GetPublicationStatusAsync(AdapterContext context, string barcode, CancellationToken cancellationToken) => Send<AdapterResult<RemotePublicationStatus>>("products.GetPublicationStatus");
    }
}
