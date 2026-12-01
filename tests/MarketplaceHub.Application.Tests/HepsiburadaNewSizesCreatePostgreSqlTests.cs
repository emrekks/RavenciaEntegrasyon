using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Live 1 Dec 2026: Yayınla of a Hepsiburada card already on sale sent only its new sizes (one per colour). Two of the
// colours ended in manual review on a status line with an empty productStatus but importStatus FAILED, and every
// colour's approval check cancelled itself as superseded at once, because the sizes the file did not carry hold an
// earlier payload's hash. Synthetic data only.
[Collection("postgres-integration")]
public sealed class HepsiburadaNewSizesCreatePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task ANewSizeAccepted_IsFollowedByItsApprovalCheck_WhileTheSizesOnSaleAreLeftOut()
    {
        var seed = await SeedCardAsync("hb-new-ok");
        var port = new Port { Operation = new("trk-ok", "COMPLETED", [new(seed.NewSku, true, null, null, false, "WAITING")]) };

        var created = await RunAsync(seed, port, MarketplaceJobTypes.ProductCreate, seed.JobId);

        Assert.NotEqual(JobCompletionKind.ManualReview, created.Kind);
        await using var db = fixture.CreateContext();
        var approval = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile);
        var approvalPayload = JsonSerializer.Deserialize<ProductApprovalReconciliationJobPayload>(approval.PayloadJson)!;
        Assert.Equal([seed.KeptVariantId], approvalPayload.NotSentVariantIds);

        var checkedOnce = await RunAsync(seed, port, MarketplaceJobTypes.ProductApprovalReconcile, approval.Id);
        Assert.NotEqual("PRODUCT_APPROVAL_SUPERSEDED", checkedOnce.ErrorCode);
        // The size on sale keeps its own state.
        var kept = await db.MarketplaceListingStates.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.VariantId == seed.KeptVariantId);
        Assert.Equal(("UNKNOWN", "H-OLD"), (kept.ActualStatus, kept.PayloadHash));
    }

    // Review of 1 Dec 2026: a line still PROCESSING (Retryable) reaching the approval check is not an answer: it waits,
    // never refused (a refusal would invite a second create) and never linked; a FAILED line there is refused with its reason.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheApprovalCheck_WaitsOnALineStillProcessing_AndRefusesAFailedOne(bool processing)
    {
        var seed = await SeedCardAsync($"hb-check-{processing}");
        var port = new Port { Operation = new("trk", "COMPLETED", [new(seed.NewSku, true, null, null, false, "WAITING")]) };
        await RunAsync(seed, port, MarketplaceJobTypes.ProductCreate, seed.JobId);
        Guid approvalId;
        await using (var db = fixture.CreateContext())
            approvalId = (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile)).Id;
        port.Operation = processing
            ? new("trk", "COMPLETED", [new(seed.NewSku, false, null, null, true, "PROCESSING")])
            : new("trk", "COMPLETED", [new(seed.NewSku, false, null, "Barkod başka bir üründe kayıtlı", false, "IMPORT_FAILED", ["Barkod başka bir üründe kayıtlı"])]);

        var checkedOnce = await RunAsync(seed, port, MarketplaceJobTypes.ProductApprovalReconcile, approvalId);

        await using var after = fixture.CreateContext();
        var listing = await after.ChannelListingVariants.AsNoTracking().SingleAsync(x => x.ProfileId == seed.ProfileId && x.VariantId == seed.NewVariantId);
        Assert.False(await after.MarketplaceVariantLinks.AnyAsync(x => x.TenantId == seed.TenantId && x.VariantId == seed.NewVariantId));
        if (processing)
        {
            Assert.Equal(JobCompletionKind.Retry, checkedOnce.Kind);
            Assert.Equal("HEPSIBURADA_PRODUCT_APPROVAL_PENDING", checkedOnce.ErrorCode);
            Assert.Equal("APPROVAL_PENDING", listing.ActualStatus);
            Assert.Null(listing.RejectionCode);
        }
        else
        {
            Assert.Equal("REJECTED", listing.ActualStatus);
            Assert.False(string.IsNullOrWhiteSpace(listing.RejectionCode));
        }
    }

    [PostgreSqlFact]
    public async Task ANewSizeWhoseImportFailed_IsRefusedWithHepsiburadasReason_NotTheWholeJobInReview()
    {
        var seed = await SeedCardAsync("hb-new-failed");
        var port = new Port { Operation = new("trk-failed", "COMPLETED", [new(seed.NewSku, false, null, "Barkod başka bir üründe kayıtlı", false, "IMPORT_FAILED", ["Barkod başka bir üründe kayıtlı"])]) };

        var created = await RunAsync(seed, port, MarketplaceJobTypes.ProductCreate, seed.JobId);

        Assert.NotEqual(JobCompletionKind.ManualReview, created.Kind);
        await using var db = fixture.CreateContext();
        var listing = await db.ChannelListingVariants.AsNoTracking().SingleAsync(x => x.ProfileId == seed.ProfileId && x.VariantId == seed.NewVariantId);
        Assert.Equal("CREATE_REJECTED", listing.ActualStatus);
        Assert.False(string.IsNullOrWhiteSpace(listing.RejectionCode));
        Assert.Equal("UNKNOWN", (await db.ChannelListingVariants.AsNoTracking().SingleAsync(x => x.ProfileId == seed.ProfileId && x.VariantId == seed.KeptVariantId)).ActualStatus);
    }

    private async Task<JobExecutionResult> RunAsync(Seed seed, Port port, string jobType, Guid jobId)
    {
        await using var db = fixture.CreateContext();
        var payload = await db.IntegrationJobs.AsNoTracking().Where(x => x.Id == jobId).Select(x => x.PayloadJson).SingleAsync();
        var processor = new MarketplaceJobProcessor(db, null!, null!, port, null!, null!, null!, null!, null!, null!, null!,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build(), fixture.TimeProvider);
        return await processor.ProcessAsync(seed.TenantId, seed.ConnectionId, jobType, payload, "hb-new", CancellationToken.None, jobId);
    }

    private sealed record Seed(Guid TenantId, Guid ConnectionId, Guid ProfileId, Guid ProductId, Guid JobId, Guid KeptVariantId, Guid NewVariantId, string NewSku);

    // A Hepsiburada colour card: one size on sale (linked, imported state UNKNOWN with an earlier hash) and one new size
    // the create job sent (POLL phase, its state holding the job's hash).
    private async Task<Seed> SeedCardAsync(string code)
    {
        var now = fixture.TimeProvider.GetUtcNow();
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}", DisplayName = code, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "HEPSIBURADA", Environment = "PRODUCTION", DisplayName = code, ExternalStoreId = $"m-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{\"ExternalWritesEnabled\":true}", Version = 1 };
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "Kazak", Description = "Triko", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        var profile = new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ProductId = product.Id, Enabled = true, DesiredStatus = "LIVE", ActualStatus = "IMPORT_SUBMITTED" };
        ProductVariant Variant(string sku) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = sku, SkuNormalized = sku, Barcode = sku, BarcodeNormalized = sku, ModelCode = code, OptionSignature = sku, CreatedAt = now, UpdatedAt = now };
        var kept = Variant($"{code}-KEPT");
        var added = Variant($"{code}-NEW");
        var jobId = Guid.CreateVersion7();
        var payload = JsonSerializer.Serialize(new ProductPublicationJobPayload(jobId, product.Id, profile.Id, "POLL", "H-NEW", "[]", "trk-1", now.AddMinutes(-2)));
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.Products.Add(product);
        db.ChannelListingProfiles.Add(profile);
        db.ProductVariants.AddRange(kept, added);
        db.ChannelListingVariants.Add(new ChannelListingVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProfileId = profile.Id, VariantId = kept.Id, ExternalSku = kept.Sku, ExternalBarcode = kept.Sku, DesiredStatus = "LIVE", ActualStatus = "UNKNOWN" });
        db.ChannelListingVariants.Add(new ChannelListingVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProfileId = profile.Id, VariantId = added.Id, ExternalSku = added.Sku, ExternalBarcode = added.Sku, DesiredStatus = "LIVE", ActualStatus = "IMPORT_SUBMITTED" });
        db.MarketplaceListingStates.Add(new MarketplaceListingState { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = kept.Id, DesiredStatus = "LIVE", ActualStatus = "UNKNOWN", PayloadHash = "H-OLD" });
        db.MarketplaceListingStates.Add(new MarketplaceListingState { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = added.Id, DesiredStatus = "LIVE", ActualStatus = "IMPORT_SUBMITTED", PayloadHash = "H-NEW" });
        db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = kept.Id, ExternalId = "HB-KEPT-1", ExternalSku = kept.Sku, ExternalBarcode = kept.Sku, Version = 1 });
        db.IntegrationJobs.Add(new IntegrationJob { Id = jobId, TenantId = tenant.Id, ConnectionId = connection.Id, JobType = MarketplaceJobTypes.ProductCreate, PayloadJson = payload, PayloadVersion = 1, PayloadHash = "h", JobDedupKey = $"product-create:{connection.Id:N}:{product.Id:N}:H-NEW", EffectIdempotencyKey = $"hb-new:{jobId:N}", Status = JobStatus.Pending, AvailableAt = now, CorrelationId = "hb-new", CreatedAt = now, Version = 1 });
        await db.SaveChangesAsync();
        return new(tenant.Id, connection.Id, profile.Id, product.Id, jobId, kept.Id, added.Id, added.Sku);
    }

    private sealed class Port : IProductPort
    {
        public RemoteOperationStatus? Operation { get; set; }

        public Task<AdapterResult<RemoteOperationStatus>> GetOperationAsync(AdapterContext context, string externalOperationId, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<RemoteOperationStatus>.Success(Operation! with { ExternalOperationId = externalOperationId }));
        public Task<AdapterResult<RemoteOperationRef>> CreateAsync(AdapterContext context, ProductPublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedVariantsAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> ArchiveAsync(AdapterContext context, string payloadJson, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<AdapterPageResult<RemoteCatalogProduct>>> ListCatalogAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<AdapterPageResult<RemoteProduct>>> ListAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateUnapprovedAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedContentAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedDeliveryAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemotePublicationStatus>> GetPublicationStatusAsync(AdapterContext context, string barcode, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
