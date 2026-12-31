using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// What a store's other jobs wait for while its first reads are open (FirstReads).
public sealed class FirstReadsTests
{
    [Theory]
    [InlineData(MarketplaceJobTypes.HepsiburadaOrderSync, PlatformCodes.Hepsiburada, "orders")]
    [InlineData(MarketplaceJobTypes.StockReconciliation, PlatformCodes.N11, "orders")]
    [InlineData(MarketplaceJobTypes.HepsiburadaProductSync, PlatformCodes.Hepsiburada, "orders")]
    [InlineData(MarketplaceJobTypes.ProductSync, PlatformCodes.N11, "orders")]
    [InlineData(MarketplaceJobTypes.ProductSync, PlatformCodes.Trendyol, "orders", "categories", "brands", "categories:attributes:7")]
    [InlineData(MarketplaceJobTypes.ProductSync, PlatformCodes.Pazarama, "orders", "categories", "brands", "categories:attributes:7")]
    [InlineData(MarketplaceJobTypes.ShopifyProductSync, PlatformCodes.Shopify, "orders")]
    [InlineData(MarketplaceJobTypes.ReturnSync, PlatformCodes.N11, "orders", "returns")]
    [InlineData(MarketplaceJobTypes.HepsiburadaReturnSync, PlatformCodes.Hepsiburada, "orders", "returns")]
    public void AJobWaitsOnlyForTheFirstReadsItNeeds(string jobType, string platform, params string[] held)
    {
        var holds = FirstReads.HeldBy(jobType, platform).Compile();
        Assert.Equal(held, new[] { "orders", "returns", "categories", "brands", "categories:attributes:7" }.Where(suffix => holds(Job(suffix)))
            .OrderBy(suffix => Array.IndexOf(held, suffix)));
    }

    // Both would write the same list: an import waits while it is being read, and reads a missing one itself while it is only queued.
    [Fact]
    public void AnImportWaitsForACategoryListBeingRead()
    {
        var running = Job("categories");
        running.Status = JobStatus.Leased;
        Assert.True(FirstReads.HeldBy(MarketplaceJobTypes.HepsiburadaProductSync, PlatformCodes.Hepsiburada).Compile()(running));
        Assert.False(FirstReads.HeldBy(MarketplaceJobTypes.ShopifyProductSync, PlatformCodes.Shopify).Compile()(running));
        Assert.False(FirstReads.HeldBy(MarketplaceJobTypes.HepsiburadaOrderSync, PlatformCodes.Hepsiburada).Compile()(running));
    }

    [Fact]
    public void ThePoliciesWaitAsTheirJobsDo()
    {
        Assert.True(FirstReads.Holds(Key("orders"), "ORDERS"));
        Assert.True(FirstReads.Holds(Key("orders"), "RETURNS"));
        Assert.True(FirstReads.Holds(Key("returns"), "RETURNS"));
        Assert.False(FirstReads.Holds(Key("returns"), "ORDERS"));
        Assert.False(FirstReads.Holds(Key("categories"), "ORDERS"));
    }

    // Beside the installation's own workspace only the lists stay the first import's work; its own store's reads are as they were.
    [Fact]
    public void AnotherWorkspacesOrdersAndReturnsLeaveTheFirstImportsLane()
    {
        foreach (var platform in OrderReadStallPolicy.MarketplacePlatforms)
            foreach (var item in MarketplaceConnectionService.CreateInitialDataSyncPlan(platform, Guid.NewGuid(), includeHepsiburadaCatalog: true))
            {
                var expected = item.KeySuffix switch { "orders" => DispatcherLanes.OrderReads, "returns" => DispatcherLanes.Returns, _ => DispatcherLanes.InitialSync };
                Assert.Equal(expected, DispatcherLanes.LaneFor(item.JobType, FirstReads.PriorityOf(item.JobType, otherWorkspace: true)));
                Assert.Equal(DispatcherLanes.InitialSync, DispatcherLanes.LaneFor(item.JobType, FirstReads.PriorityOf(item.JobType, otherWorkspace: false)));
            }
    }

    private static IntegrationJob Job(string suffix) =>
        IntegrationJobFactory.New(new IntegrationJobRequest(Guid.NewGuid(), null, MarketplaceJobTypes.OrderSync, "{}", Key(suffix), "first-reads", DateTimeOffset.UtcNow));

    internal static string Key(string suffix) => $"{MarketplaceJobTypes.ActivationBootstrapPrefix}{Guid.NewGuid():N}:3:{suffix}";
}

[Collection("postgres-integration")]
public sealed class FirstReadsPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    // The reads another workspace's store queued before it had this rule are moved while they wait; one that runs, and the installation's own, stay.
    [PostgreSqlFact]
    public async Task WaitingFirstReadsOfAnotherWorkspaceMoveAhead()
    {
        Guid host = Guid.CreateVersion7(), other = Guid.CreateVersion7();
        try
        {
            await using (var db = fixture.CreateContext())
            {
                foreach (var id in new[] { host, other })
                {
                    var tenant = ScheduledPolicyIsolationTests.NewTenant($"first-{Guid.NewGuid():N}"[..20]);
                    tenant.Id = id;
                    db.Tenants.Add(tenant);
                }
                await db.SaveChangesAsync();
                await HostMarker.SetAsync(db, host);
            }
            var rows = new List<FirstReads.Open>
            {
                await AddAsync(other, MarketplaceJobTypes.HepsiburadaOrderRecoverySync, "orders", JobStatus.RetryScheduled),
                await AddAsync(other, MarketplaceJobTypes.ReturnSync, "returns", JobStatus.Pending),
                await AddAsync(other, MarketplaceJobTypes.N11ReferenceSync, "categories", JobStatus.Pending),
                await AddAsync(other, MarketplaceJobTypes.N11OrderRecoverySync, "orders", JobStatus.Leased),
                await AddAsync(host, MarketplaceJobTypes.N11OrderRecoverySync, "orders", JobStatus.Pending)
            };
            await using (var db = fixture.CreateContext())
                Assert.Equal(5, (await FirstReads.MoveAheadAsync(db, rows, CancellationToken.None)).Count);
            await using var check = fixture.CreateContext();
            var ids = rows.Select(row => row.Id).ToArray();
            var priorities = await check.IntegrationJobs.AsNoTracking().Where(job => ids.Contains(job.Id)).ToDictionaryAsync(job => job.Id, job => job.Priority);
            Assert.Equal([0, 2, -1, -1, -1], rows.Select(row => priorities[row.Id]));
        }
        finally
        {
            await using var db = fixture.CreateContext();
            await HostMarker.ForgetAsync(db, host);
            await db.IntegrationJobs.Where(job => job.TenantId == host || job.TenantId == other).ExecuteDeleteAsync();
            await db.Tenants.Where(row => row.Id == host || row.Id == other).ExecuteDeleteAsync();
        }
    }

    private async Task<FirstReads.Open> AddAsync(Guid tenantId, string jobType, string suffix, JobStatus status)
    {
        await using var db = fixture.CreateContext();
        var (id, key) = (Guid.CreateVersion7(), FirstReadsTests.Key(suffix));
        JobEnqueuer.Add(db, new IntegrationJobRequest(tenantId, null, jobType, "{}", key, "first-reads", DateTimeOffset.UtcNow.AddHours(1)) { Id = id, Priority = JobPriorityPolicy.InitialDataSync });
        await db.SaveChangesAsync();
        await db.IntegrationJobs.Where(job => job.Id == id).ExecuteUpdateAsync(set => set.SetProperty(job => job.Status, status));
        return new(id, tenantId, Guid.NewGuid(), jobType, key, JobPriorityPolicy.InitialDataSync);
    }
}
