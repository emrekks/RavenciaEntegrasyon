using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Platformdan Ürün Çek while other product work of the store is open: the import is queued as a job of its own (the lane lock
// runs them in turn) instead of being answered with the other job's number and never running. Only a second import is refused.
// The full return read of the İadeler screen follows the same rule beside the scheduled one.
[Collection("postgres-integration")]
public sealed class ProductImportQueuePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlTheory]
    [InlineData(MarketplaceJobTypes.ProductUpdate, JobStatus.Pending)]
    [InlineData(MarketplaceJobTypes.ProductApprovalReconcile, JobStatus.RetryScheduled)]
    [InlineData(MarketplaceJobTypes.ListingVerify, JobStatus.Leased)]
    [InlineData(MarketplaceJobTypes.MarketplaceComparison, JobStatus.Leased)]
    public async Task An_import_waits_behind_other_product_work_as_its_own_job(string openType, JobStatus status)
    {
        var (tenantId, connectionId) = await SeedAsync();
        var open = await AddJobAsync(tenantId, connectionId, openType, status);

        var first = await ImportAsync(tenantId, connectionId, newOnly: true);

        Assert.True(first.Succeeded, first.Error?.Message);
        Assert.NotEqual(open, first.Value);
        await using (var db = fixture.CreateContext())
        {
            var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.Id == first.Value);
            Assert.Equal((MarketplaceJobTypes.ProductSync, JobStatus.Pending, "user"), (job.JobType, job.Status, job.TriggerType));
            Assert.Contains("\"newOnly\":true", job.PayloadJson);
        }

        // The very same import again is the one already queued; a different one is refused, not swallowed.
        Assert.Equal(first.Value, (await ImportAsync(tenantId, connectionId, newOnly: true)).Value);
        var second = await ImportAsync(tenantId, connectionId, newOnly: false);
        Assert.Equal((409, "PRODUCT_SYNC_ALREADY_RUNNING"), (second.Error!.Status, second.Error.Code));
    }

    // The match a new store starts by itself is nobody's request: the owner's own import is queued behind it, not refused.
    [PostgreSqlTheory]
    [InlineData(JobStatus.Pending)]
    [InlineData(JobStatus.Leased)]
    public async Task An_import_waits_behind_the_match_a_new_store_started_by_itself(JobStatus status)
    {
        var (tenantId, connectionId) = await SeedAsync();
        var match = await AddJobAsync(tenantId, connectionId, MarketplaceJobTypes.ProductSync, status, FirstSendPolicy.MatchKey);

        var asked = await ImportAsync(tenantId, connectionId, newOnly: false);

        Assert.True(asked.Succeeded, asked.Error?.Message);
        Assert.NotEqual(match, asked.Value);
        Assert.Equal((409, "PRODUCT_SYNC_ALREADY_RUNNING"), ((await ImportAsync(tenantId, connectionId, newOnly: true)).Error is { } second ? (second.Status, second.Code) : default));
    }

    [PostgreSqlTheory]
    [InlineData("TRENDYOL", MarketplaceJobTypes.ReturnSync, JobStatus.Pending)]
    [InlineData("TRENDYOL", MarketplaceJobTypes.ReturnStatusSync, JobStatus.Leased)]
    [InlineData("HEPSIBURADA", MarketplaceJobTypes.HepsiburadaReturnSync, JobStatus.RetryScheduled)]
    public async Task A_full_return_read_waits_behind_the_scheduled_one_as_its_own_job(string platform, string openType, JobStatus status)
    {
        var (tenantId, connectionId) = await SeedAsync(platform);
        var open = await AddJobAsync(tenantId, connectionId, openType, status);
        async Task<Guid> SyncAsync()
        {
            await using var db = fixture.CreateContext();
            var queued = await Service(db).EnqueueReturnSyncAsync(tenantId, connectionId, "corr-returns", CancellationToken.None);
            Assert.True(queued.Succeeded, queued.Error?.Message);
            return queued.Value;
        }

        var first = await SyncAsync();

        Assert.NotEqual(open, first);
        // Pressed again: the one already queued, not a third job.
        Assert.Equal(first, await SyncAsync());
        await using var check = fixture.CreateContext();
        var job = await check.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.Id == first);
        Assert.Equal((MarketplaceJobTypes.ForPlatform(platform, MarketplaceJobTypes.ReturnSync), JobStatus.Pending), (job.JobType, job.Status));
        Assert.Contains("\"forceFull\":true", job.PayloadJson);
        Assert.Equal(2, await check.IntegrationJobs.CountAsync(x => x.TenantId == tenantId));
    }

    [PostgreSqlFact]
    public async Task A_structure_import_waits_its_turn_and_a_cancelled_one_does_not_block_the_next()
    {
        var (tenantId, connectionId) = await SeedAsync();
        var open = await AddJobAsync(tenantId, connectionId, MarketplaceJobTypes.ProductUpdate, JobStatus.Leased);

        var run = (await StructureAsync(tenantId, connectionId)).Value!;
        Assert.NotEqual(open, run.JobId);
        Assert.Equal("CATALOG_STRUCTURE_ALREADY_RUNNING", (await StructureAsync(tenantId, connectionId)).Error!.Code);

        await using (var db = fixture.CreateContext())
        {
            Assert.Equal(MarketplaceJobTypes.CatalogStructureImport, (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.Id == run.JobId)).JobType);
            await db.IntegrationJobs.Where(x => x.TenantId == tenantId && x.Id == run.JobId).ExecuteUpdateAsync(x => x.SetProperty(job => job.Status, JobStatus.Cancelled));
        }

        var next = await StructureAsync(tenantId, connectionId);
        Assert.True(next.Succeeded, next.Error?.Message);
        await using (var db = fixture.CreateContext())
            Assert.Equal("FAILED", (await db.CatalogStructureRuns.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.Id == run.Id)).Status);
    }

    private async Task<ServiceResult<Guid>> ImportAsync(Guid tenantId, Guid connectionId, bool newOnly)
    {
        await using var db = fixture.CreateContext();
        return await Service(db).EnqueueProductSyncAsync(tenantId, connectionId, full: !newOnly, newOnly, existingOnly: false, mappingOnly: false, optionsOnly: false,
            includeArchived: false, includeDrafts: false, includePendingApproval: false, updateExistingProducts: false, updatePrices: false, updateStock: false,
            productLookup: null, "corr-import", CancellationToken.None);
    }

    private async Task<ServiceResult<CatalogStructureRunView>> StructureAsync(Guid tenantId, Guid connectionId)
    {
        await using var db = fixture.CreateContext();
        return await Service(db).EnqueueCatalogStructureAsync(tenantId, connectionId, "PREVIEW", "corr-structure", CancellationToken.None);
    }

    private MarketplaceSalesService Service(AppDbContext db) => new(db, new CursorCodec(new EphemeralDataProtectionProvider(), fixture.TimeProvider),
        new ConfigurationBuilder().Build(), null!, null!, null!, null!, fixture.TimeProvider);

    private async Task<Guid> AddJobAsync(Guid tenantId, Guid connectionId, string type, JobStatus status, string key = "open:")
    {
        var job = IntegrationJobFactory.New(new IntegrationJobRequest(tenantId, connectionId, type, "{}", $"{key}{Guid.NewGuid():N}", "corr-open", fixture.Now));
        job.Status = status;
        await using var db = fixture.CreateContext();
        db.IntegrationJobs.Add(job);
        await db.SaveChangesAsync();
        return job.Id;
    }

    private async Task<(Guid TenantId, Guid ConnectionId)> SeedAsync(string platform = "TRENDYOL")
    {
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"piq-{Guid.NewGuid():N}", DisplayName = "piq", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platform, Environment = "PRODUCTION", DisplayName = "Trendyol", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}" };
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        await db.SaveChangesAsync();
        return (tenant.Id, connection.Id);
    }
}
