using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Tenant plan 5.2 (JobRunContext.StopsAtGateway): a loop that asks its orders one by one stops after three gateway pages in a row, reports no
// unread order as read and goes on from it next time. While the limits are only counted every order is asked as before.
public sealed partial class PostgreSqlTenantIsolationTests
{
    [PostgreSqlTheory]
    [InlineData(true, 8, "after:gateway-scan-04")]
    [InlineData(false, 25, "after:gateway-scan-24")]
    public async Task AnOpenOrderScanTheGatewayTurnsAwayStopsAndGoesOnFromTheFirstRefusedOrder(bool enforced, int asked, string position)
    {
        var (tenant, connection, _, jobId) = await SeedOpenOrderTallyAsync("gateway-scan", "SHOPIFY", 27);
        var port = new TallyOrderPort(id => id.CompareTo("gateway-scan-05") < 0 ? Remote("NOT_FOUND", AdapterErrorClass.NotFound) : GatewayPage());
        try
        {
            Assert.Equal(JobCompletionKind.Succeeded, (await RunLimitedAsync(enforced, tenant.Id, connection.Id, MarketplaceJobTypes.ShopifyOrderStatusSync, "{}", port, jobId)).Kind);
            Assert.Equal((asked, position), (port.Calls, await LifecycleOpaqueCursorAsync(tenant.Id)));
            AssertNoteWithoutCount(await JobLabelAsync(jobId));
        }
        finally { await DeleteOpenOrderTallyAsync(tenant.Id); }
    }

    // A gateway that lets some calls pass is asked on, as is a page of another status; nothing answered at all is the connection's failure, as before.
    [PostgreSqlTheory]
    [InlineData(3, 403, 25, JobCompletionKind.Succeeded)]
    [InlineData(100, 403, 3, JobCompletionKind.Retry)]
    [InlineData(10, 500, 25, JobCompletionKind.Succeeded)]
    public async Task OnlyRefusalsInARowStopAnOpenOrderScan(int answerEvery, int status, int asked, JobCompletionKind kind)
    {
        var (tenant, connection, _, jobId) = await SeedOpenOrderTallyAsync("gateway-mixed", "SHOPIFY", 27);
        var port = new TallyOrderPort(id => int.Parse(id[^2..], System.Globalization.CultureInfo.InvariantCulture) % answerEvery == answerEvery - 1 ? Remote("NOT_FOUND", AdapterErrorClass.NotFound) : GatewayPage(status));
        try
        {
            var result = await RunLimitedAsync(true, tenant.Id, connection.Id, MarketplaceJobTypes.ShopifyOrderStatusSync, "{}", port, jobId);
            Assert.Equal((kind, asked), (result.Kind, port.Calls));
            Assert.Equal(kind == JobCompletionKind.Retry ? null : "after:gateway-mixed-24", await LifecycleOpaqueCursorAsync(tenant.Id));
        }
        finally { await DeleteOpenOrderTallyAsync(tenant.Id); }
    }

    // The order check: the run ends as a retry that costs no try and holds no other work, its window is not reported covered, and the next run
    // asks the first refused order first. Ten orders in one batch, or in two of eight and two (the second wraps round to the window's start).
    [PostgreSqlTheory]
    [InlineData(true, 10)]
    [InlineData(true, 8)]
    [InlineData(false, 10)]
    public async Task AnOrderCheckTheGatewayTurnsAwayIsNotCoveredAndGoesOnFromTheFirstRefusedOrder(bool enforced, int batchSize)
    {
        var (tenant, connection, _, jobId) = await SeedOpenOrderTallyAsync("gateway-check", "N11", 10);
        var payload = $$"""{"tier":"SHORT","lookbackDays":7,"batchSize":{{batchSize}}}""";
        TallyOrderPort port = null!;
        port = new TallyOrderPort(_ => port.Calls <= batchSize - 1 ? Remote("NOT_FOUND", AdapterErrorClass.NotFound) : GatewayPage());
        try
        {
            var result = await RunLimitedAsync(enforced, tenant.Id, connection.Id, MarketplaceJobTypes.OrderReconciliation, payload, port, jobId);
            await using var check = fixture.CreateContext();
            var covered = await check.SyncCursors.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.ResourceType == "ORDER_RECONCILE_SHORT").Select(x => x.CoveredThrough).SingleOrDefaultAsync();
            if (!enforced)
            {
                Assert.Equal(JobCompletionKind.Succeeded, result.Kind);
                Assert.NotNull(covered);
                return;
            }
            Assert.Equal((JobCompletionKind.Retry, "SHOPIFY_GATEWAY_BLOCKED", TimeSpan.FromMinutes(15), true, false), (result.Kind, result.ErrorCode, result.RetryAfter, result.RefundAttempt, result.BackOffConnection));
            Assert.Null(covered);
            var refused = port.Requested[batchSize - 1];
            var again = new TallyOrderPort(_ => Remote("NOT_FOUND", AdapterErrorClass.NotFound));
            Assert.Equal(JobCompletionKind.Succeeded, (await RunLimitedAsync(true, tenant.Id, connection.Id, MarketplaceJobTypes.OrderReconciliation, payload, again, jobId)).Kind);
            Assert.Equal(refused, again.Requested[0]);
            // Every order the first run was not answered for is read, and only then is the window covered.
            Assert.Empty(port.Requested.Skip(batchSize - 1).Except(again.Requested));
            Assert.Equal(10, port.Requested.Take(batchSize - 1).Concat(again.Requested).Distinct().Count());
            Assert.NotNull(await check.SyncCursors.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.ResourceType == "ORDER_RECONCILE_SHORT").Select(x => x.CoveredThrough).SingleAsync());
        }
        finally { await DeleteOpenOrderTallyAsync(tenant.Id); }
    }

    // The invoice check: the orders left keep their place in the rotation, and its line says why it ended.
    [PostgreSqlTheory]
    [InlineData(true, 5)]
    [InlineData(false, 10)]
    public async Task AnInvoiceCheckTheGatewayTurnsAwayLeavesTheRestForTheNextRun(bool enforced, int asked)
    {
        var (tenant, connection, _, jobId) = await SeedOpenOrderTallyAsync("gateway-invoice", "SHOPIFY", 10);
        TallyOrderPort port = null!;
        port = new TallyOrderPort(_ => port.Calls <= 2 ? Remote("NOT_FOUND", AdapterErrorClass.NotFound) : GatewayPage());
        try
        {
            await RunLimitedAsync(enforced, tenant.Id, connection.Id, MarketplaceJobTypes.ShopifyOrderInvoiceReconciliation, """{"batchSize":10}""", port, jobId);
            Assert.Equal(asked, port.Calls);
            Assert.Equal(enforced, (await JobLabelAsync(jobId)).Contains("5 / 10 sipariş kontrol edildi; pazaryeri istekleri geri çevirdiği için", StringComparison.Ordinal));
            var again = new TallyOrderPort(_ => Remote("NOT_FOUND", AdapterErrorClass.NotFound));
            await RunLimitedAsync(enforced, tenant.Id, connection.Id, MarketplaceJobTypes.ShopifyOrderInvoiceReconciliation, """{"batchSize":10}""", again, jobId);
            Assert.Equal(enforced, !port.Requested.Contains(again.Requested[0]));
        }
        finally { await DeleteOpenOrderTallyAsync(tenant.Id); }
    }

    private static AdapterError GatewayPage(int status = 403) => new(AdapterErrorClass.RateLimit, "SHOPIFY_GATEWAY_BLOCKED", "Pazaryeri isteği kabul etmedi.", status, TimeSpan.FromMinutes(15), null);

    private async Task<JobExecutionResult> RunLimitedAsync(bool enforced, Guid tenantId, Guid connectionId, string jobType, string payload, IOrderPort orders, Guid jobId)
    {
        await using (var seed = fixture.CreateContext())
            await seed.IntegrationJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.JobType, jobType));
        await using var db = TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(PostgreSqlTenantIsolationFixture.ConnectionString()).Options, fixture.TimeProvider,
            new TenantQueryScope(TestDb.TenantFilterOn, checks: new TenantIsolationChecks(enforceWrites: true, enforceScope: true), quotas: new TenantQuotas(enforced, fixture.TimeProvider)));
        db.ServeTenant(tenantId);
        var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, orders, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);
        return await processor.ProcessAsync(tenantId, connectionId, jobType, payload, "gateway-stop", CancellationToken.None, jobId);
    }
}
