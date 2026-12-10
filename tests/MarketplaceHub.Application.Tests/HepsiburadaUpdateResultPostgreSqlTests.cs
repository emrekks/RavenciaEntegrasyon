using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Live 1 Dec 2026: Hepsiburada's product update result names each product by hbSku (ticket-api IntegratorImportStatusItemDto).
// The update job reads it per variant through the HB code link: a refused one is UPDATE_REJECTED with Hepsiburada's
// reason, one in review is accepted and followed by the approval check, a variant the update left out keeps its state.
// Synthetic data only.
[Collection("postgres-integration")]
public sealed class HepsiburadaUpdateResultPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlTheory]
    [InlineData("POLL_UNAPPROVED", "UNAPPROVED")]
    [InlineData("POLL_CONTENT", "APPROVED")]
    public async Task TheUpdateResultIsSettledPerVariantByHbSku(string phase, string mode)
    {
        var seed = await SeedAsync($"hb-upd-{phase}", phase, mode);
        var port = new Port
        {
            Operation = new("PRODUCT_UPDATE:trk", "COMPLETED", [
                new("HBV-A", true, "HBV-A", null, false, "UPDATE_IN_REVIEW"),
                new("HBV-B", false, "HBV-B", "ATTRIBUTE: Renk listede yok", false, "UPDATE_REJECTED", ["ATTRIBUTE: Renk listede yok"])])
        };

        var result = await RunAsync(seed, port);

        // The product result is settled and the job moves on to its next phase (the dispatch time), not to manual review.
        Assert.Equal("PRODUCT_UPDATE_NEXT_PHASE", result.ErrorCode);
        await using var db = fixture.CreateContext();
        var listings = await db.ChannelListingVariants.AsNoTracking().Where(x => x.ProfileId == seed.ProfileId).ToDictionaryAsync(x => x.VariantId);
        Assert.NotEqual("UPDATE_REJECTED", listings[seed.VariantA].ActualStatus);
        Assert.Equal("UPDATE_REJECTED", listings[seed.VariantB].ActualStatus);
        Assert.False(string.IsNullOrWhiteSpace(listings[seed.VariantB].RejectionCode));
        Assert.Equal("UNKNOWN", listings[seed.VariantNotSent].ActualStatus);
    }

    [PostgreSqlFact]
    public async Task AnHbSkuNoSentVariantHolds_IsAContractError()
    {
        var seed = await SeedAsync("hb-upd-stranger", "POLL_UNAPPROVED", "UNAPPROVED");
        var port = new Port { Operation = new("PRODUCT_UPDATE:trk", "COMPLETED", [new("HBV-A", true, "HBV-A", null, false, "UPDATE_APPROVED"), new("HBV-OTHER", true, "HBV-OTHER", null, false, "UPDATE_APPROVED")]) };

        var result = await RunAsync(seed, port);

        Assert.Equal("PRODUCT_UPDATE_BATCH_CONTRACT_INVALID", result.ErrorCode);
    }

    private async Task<JobExecutionResult> RunAsync(Seed seed, Port port)
    {
        await using var db = fixture.CreateContext();
        var payload = await db.IntegrationJobs.AsNoTracking().Where(x => x.Id == seed.JobId).Select(x => x.PayloadJson).SingleAsync();
        var processor = new MarketplaceJobProcessor(db, null!, null!, port, null!, null!, null!, null!, null!, null!, null!,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true", ["Hepsiburada:AuthenticationMode"] = "BASIC" }).Build(), fixture.TimeProvider);
        return await processor.ProcessAsync(seed.TenantId, seed.ConnectionId, MarketplaceJobTypes.ProductUpdate, payload, "hb-upd", CancellationToken.None, seed.JobId);
    }

    private sealed record Seed(Guid TenantId, Guid ConnectionId, Guid ProfileId, Guid JobId, Guid VariantA, Guid VariantB, Guid VariantNotSent);

    // A Hepsiburada colour card of three sizes: A and B linked (HBV-A, HBV-B) and sent, C left out of the update.
    private async Task<Seed> SeedAsync(string code, string phase, string mode)
    {
        var now = fixture.TimeProvider.GetUtcNow();
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}", DisplayName = code, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "HEPSIBURADA", Environment = "PRODUCTION", DisplayName = code, ExternalStoreId = $"m-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{\"ExternalWritesEnabled\":true}", Version = 1 };
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "Kazak", Description = "Triko", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        var profile = new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ProductId = product.Id, Enabled = true, DesiredStatus = "LIVE", ActualStatus = "UPDATE_IN_PROGRESS" };
        ProductVariant Variant(string sku) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = sku, SkuNormalized = sku, Barcode = sku, BarcodeNormalized = sku, ModelCode = code, OptionSignature = sku, CreatedAt = now, UpdatedAt = now };
        var a = Variant($"{code}-A");
        var b = Variant($"{code}-B");
        var c = Variant($"{code}-C");
        var jobId = Guid.CreateVersion7();
        var items = """{"merchantId":"m","items":[{"hbSku":"HBV-A"},{"hbSku":"HBV-B"}]}""";
        var payload = JsonSerializer.Serialize(new ProductUpdateJobPayload(jobId, product.Id, profile.Id, phase, mode, "H-UPD",
            mode == "UNAPPROVED" ? items : "{}", mode == "APPROVED" ? items : """{"items":[]}""", """{"items":[]}""", """{"items":[]}""", "PRODUCT_UPDATE:trk", now.AddMinutes(-1), NotSentVariantIds: [c.Id]));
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
        db.IntegrationJobs.Add(new IntegrationJob { Id = jobId, TenantId = tenant.Id, ConnectionId = connection.Id, JobType = MarketplaceJobTypes.ProductUpdate, PayloadJson = payload, PayloadVersion = 1, PayloadHash = "h", JobDedupKey = $"hb-upd:{jobId:N}", EffectIdempotencyKey = $"hb-upd:{jobId:N}", Status = JobStatus.Pending, AvailableAt = now, CorrelationId = "hb-upd", CreatedAt = now, Version = 1 }.Stamped());
        await db.SaveChangesAsync();
        return new(tenant.Id, connection.Id, profile.Id, jobId, a.Id, b.Id, c.Id);
    }

    private sealed class Port : IProductPort
    {
        public RemoteOperationStatus? Operation { get; init; }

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
