using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Read edges of the review of 7 Dec 2026 (B14B-A02, A03, A04) on a real database: a read that could not finish moves no
// watermark and does not end as a success, and a claim missed by Hepsiburada's status filter waits at most an hour.
// Synthetic pages only; no marketplace is called.
[Collection("postgres-integration")]
public sealed class AdapterReadEdgePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 11, 3, 0, TimeSpan.Zero);

    // B14B-A02: the full pass is due when the last complete pass STARTED in an earlier hour. A pass from 10:59:50 to 11:00:04
    // used to make 11:03 incremental (decided by its end); it is full now. A pass that started at 11:00:10 keeps 11:03
    // incremental, so the hourly rhythm stays one full pass per clock hour.
    [PostgreSqlTheory]
    [InlineData(-190, true)]
    [InlineData(-170, false)]
    public async Task AHepsiburadaFullPassIsDecidedByWhenTheLastPassStarted(int startedSecondsBeforeNow, bool full)
    {
        var (tenantId, connectionId) = await SeedAsync("HEPSIBURADA");
        await using (var seed = fixture.CreateContext())
        {
            // The last pass started at Now + startedSecondsBeforeNow (its anchor, kept as the watermark) and its job ended at 11:00:04.
            seed.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ResourceType = "RETURNS", LastModifiedWatermark = Now.AddSeconds(startedSecondsBeforeNow), LastSuccessAt = new DateTimeOffset(2026, 12, 7, 11, 0, 4, TimeSpan.Zero), Version = 1 });
            await seed.SaveChangesAsync();
        }
        var ports = new ReconciliationTierPostgreSqlTests.FakePorts();
        try
        {
            var result = await RunAsync(tenantId, connectionId, MarketplaceJobTypes.HepsiburadaReturnSync, "{}", ports, ports, new ReconciliationTierPostgreSqlTests.FixedClock(Now));

            Assert.True(result.Succeeded);
            var first = ports.ReturnWindows[0];
            Assert.Equal(full ? HepsiburadaReturnHistoryPolicy.InitialStatusChangeStart(Now) : Now - HepsiburadaReturnHistoryPolicy.IncrementalLookback, first.StatusModifiedAfter);
            await using var check = fixture.CreateContext();
            Assert.Equal(Now, (await check.SyncCursors.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.ResourceType == "RETURNS")).LastModifiedWatermark);
        }
        finally { await DeleteAsync(tenantId); }
    }

    // 1 Jan 2027: a claim of an order older than the history that the panel does not hold is named while it may wait for the store's
    // answer; once Hepsiburada lists it as settled its record closes, and one first read as settled never opens one.
    [PostgreSqlFact]
    public async Task AnOldOrdersClaimIsNamedWhileItWaitsAndItsRecordClosesOnceSettled()
    {
        var (tenantId, connectionId) = await SeedAsync("HEPSIBURADA");
        string? resolvedWith = null;
        RemoteReturnClaim Claim(string id) => new(id, $"order-{id}", "x", null, null, null, Now.AddDays(-1), [], "{}", OrderCreatedAt: Now.AddDays(-45), ResolvedWith: resolvedWith);
        try
        {
            async Task ReadAsync(string status, params string[] ids)
            {
                var ports = new ReconciliationTierPostgreSqlTests.FakePorts { ClaimStatus = status };
                ports.Claims.AddRange(ids.Select(Claim));
                Assert.True((await RunAsync(tenantId, connectionId, MarketplaceJobTypes.HepsiburadaReturnSync, "{\"forceFull\":true}", ports, ports, new ReconciliationTierPostgreSqlTests.FixedClock(Now))).Succeeded);
            }
            async Task<List<(string Key, IssueStatus Status)>> IssuesAsync()
            {
                await using var db = fixture.CreateContext();
                return (await db.OperationalIssues.AsNoTracking().Where(x => x.TenantId == tenantId && x.Code == "HEPSIBURADA_RETURN_ORDER_OUTSIDE_HISTORY").OrderBy(x => x.DedupeKey).ToListAsync())
                    .Select(x => (x.DedupeKey[(x.DedupeKey.LastIndexOf(':') + 1)..], x.Status)).ToList();
            }

            await ReadAsync("AwaitingAction", "claim-1", "claim-2");
            Assert.Equal([("claim-1", IssueStatus.Open), ("claim-2", IssueStatus.Open)], await IssuesAsync());

            await ReadAsync("Refunded", "claim-1", "claim-3");
            Assert.Equal([("claim-1", IssueStatus.Resolved), ("claim-2", IssueStatus.Open)], await IssuesAsync());

            // Closed as an exchange: the new product is still to be sent.
            resolvedWith = ReturnCustomerRequestPolicy.Change;
            await ReadAsync("Accepted", "claim-2");
            Assert.Equal([("claim-1", IssueStatus.Resolved), ("claim-2", IssueStatus.Open)], await IssuesAsync());
        }
        finally { await DeleteAsync(tenantId); }
    }

    // B14B-A03: a PTT AVM order read stopped after its first date window throws instead of returning as if every window had
    // been read; the second window is not asked and the watermark stays where it was.
    [PostgreSqlFact]
    public async Task APttAvmOrderReadStoppedBetweenWindowsMovesNoWatermark()
    {
        var (tenantId, connectionId) = await SeedAsync("PTTAVM");
        var watermark = Now.AddDays(-80);
        await using (var seed = fixture.CreateContext())
        {
            seed.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ResourceType = "ORDERS_HOT", LastModifiedWatermark = watermark, LastSuccessAt = watermark, Version = 1 });
            await seed.SaveChangesAsync();
        }
        using var stop = new CancellationTokenSource();
        var orders = new CancellingOrderPort(stop);
        var ports = new ReconciliationTierPostgreSqlTests.FakePorts();
        try
        {
            // 80 days back are three 35-day windows.
            Assert.True(PttAvmOrderHistoryPolicy.Windows(PttAvmOrderHistoryPolicy.StartDay(false, watermark, Now), Now).Count >= 2);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(tenantId, connectionId, MarketplaceJobTypes.PttAvmOrderSync, "{}", orders, ports, new ReconciliationTierPostgreSqlTests.FixedClock(Now), stop.Token));

            Assert.Equal(1, orders.Calls);
            await using var check = fixture.CreateContext();
            var cursor = await check.SyncCursors.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.ResourceType == "ORDERS_HOT");
            Assert.Equal(watermark, cursor.LastModifiedWatermark);
            Assert.Equal(watermark, cursor.LastSuccessAt);
        }
        finally { await DeleteAsync(tenantId); }
    }

    // B14B-A04: a refused page cursor (400) starts its window again from the first page once; a second refusal in the same
    // window stops the pass with its own code, and the next pass starts that window from its first page. It used to start
    // the window again on every refusal, slice after slice, spending Trendyol's order quota on the same first page.
    [PostgreSqlFact]
    public async Task ATrendyolReconcileCursorRefusedTwiceInAWindowStopsThePass()
    {
        var (tenantId, connectionId) = await SeedAsync("TRENDYOL");
        var orders = new RefusedCursorPort(refuseOnlyOnce: false);
        var ports = new ReconciliationTierPostgreSqlTests.FakePorts();
        var clock = new ReconciliationTierPostgreSqlTests.FixedClock(Now);
        var payload = ReconciliationTierPostgreSqlTests.Payload(connectionId, "SHORT", 1);
        try
        {
            var result = await RunAsync(tenantId, connectionId, MarketplaceJobTypes.OrderReconciliation, payload, orders, ports, clock);

            Assert.Equal((JobCompletionKind.Blocked, "TRENDYOL_ORDER_RECONCILE_CURSOR_REFUSED"), (result.Kind, result.ErrorCode));
            // First page, refused cursor, first page again, refused again: stop.
            Assert.Equal(new string?[] { null, "next-page", null, "next-page" }, orders.Cursors);
            await using (var check = fixture.CreateContext())
                Assert.Null((await check.SyncCursors.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.ResourceType == "ORDER_RECONCILE_SHORT")).CoveredThrough);

            // The next pass reads the window from its first page again.
            orders.Cursors.Clear();
            clock.Advance(TimeSpan.FromMinutes(10));
            await RunAsync(tenantId, connectionId, MarketplaceJobTypes.OrderReconciliation, payload, orders, ports, clock);
            Assert.Null(orders.Cursors[0]);
        }
        finally { await DeleteAsync(tenantId); }
    }

    // An expired cursor refused once is still read again from the first page, and the pass completes.
    [PostgreSqlFact]
    public async Task ATrendyolReconcileCursorRefusedOnceIsReadAgainAndThePassCompletes()
    {
        var (tenantId, connectionId) = await SeedAsync("TRENDYOL");
        var orders = new RefusedCursorPort(refuseOnlyOnce: true);
        var ports = new ReconciliationTierPostgreSqlTests.FakePorts();
        try
        {
            var result = await RunAsync(tenantId, connectionId, MarketplaceJobTypes.OrderReconciliation, ReconciliationTierPostgreSqlTests.Payload(connectionId, "SHORT", 1), orders, ports, new ReconciliationTierPostgreSqlTests.FixedClock(Now));

            Assert.True(result.Succeeded);
            Assert.Equal(new string?[] { null, "next-page", null, "next-page" }, orders.Cursors.Take(4));
            await using var check = fixture.CreateContext();
            Assert.Equal(Now, (await check.SyncCursors.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.ResourceType == "ORDER_RECONCILE_SHORT")).CoveredThrough);
        }
        finally { await DeleteAsync(tenantId); }
    }

    private async Task<JobExecutionResult> RunAsync(Guid tenantId, Guid connectionId, string jobType, string payload, IOrderPort orders, ReconciliationTierPostgreSqlTests.FakePorts ports, TimeProvider clock, CancellationToken cancellationToken = default)
    {
        await using var db = fixture.CreateContext();
        var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, orders, ports, ports, ports, null!, null!, new ConfigurationBuilder().Build(), clock);
        return await processor.ProcessAsync(tenantId, connectionId, jobType, payload, $"read-edge-{Guid.NewGuid():N}", cancellationToken);
    }

    private async Task<(Guid TenantId, Guid ConnectionId)> SeedAsync(string platform)
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"edge-{Guid.NewGuid():N}"[..30], DisplayName = "read edges", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = Now, UpdatedAt = Now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platform, Environment = "PRODUCTION", DisplayName = platform, ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}" };
        await using var seed = fixture.CreateContext();
        seed.Tenants.Add(tenant);
        seed.PlatformConnections.Add(connection);
        await seed.SaveChangesAsync();
        return (tenant.Id, connection.Id);
    }

    private async Task DeleteAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.OperationalIssues.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.SyncCursors.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PanelNotifications.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
    }

    // Empty order windows; the first request stops the run (as a timeout or shutdown would) while it is answered.
    private sealed class CancellingOrderPort(CancellationTokenSource stop) : OrderPortBase
    {
        public int Calls { get; private set; }

        public override Task<AdapterResult<AdapterPageResult<RemoteOrder>>> PollAsync(AdapterContext context, OrderPollWindow window, AdapterPageRequest page, CancellationToken cancellationToken)
        {
            Calls++;
            stop.Cancel();
            return Task.FromResult(AdapterResult<AdapterPageResult<RemoteOrder>>.Success(new([], null, false)));
        }
    }

    // A stream window of two pages: the first page names "next-page", whose cursor is refused with a 400 (always, or only
    // the first time). A guard stops an endless loop of the old code instead of hanging the test.
    private sealed class RefusedCursorPort(bool refuseOnlyOnce) : OrderPortBase
    {
        private int refusals;
        public List<string?> Cursors { get; } = [];

        public override Task<AdapterResult<AdapterPageResult<RemoteOrder>>> PollAsync(AdapterContext context, OrderPollWindow window, AdapterPageRequest page, CancellationToken cancellationToken)
        {
            Cursors.Add(page.Cursor);
            if (Cursors.Count > 40)
                return Task.FromResult(AdapterResult<AdapterPageResult<RemoteOrder>>.Failure(new(AdapterErrorClass.TransientNetwork, "TEST_LOOP_GUARD", "test: endless loop", 503, null, null)));
            if (page.Cursor is null)
                return Task.FromResult(AdapterResult<AdapterPageResult<RemoteOrder>>.Success(new([], "next-page", true)));
            if (!refuseOnlyOnce || refusals++ == 0)
                return Task.FromResult(AdapterResult<AdapterPageResult<RemoteOrder>>.Failure(new(AdapterErrorClass.Validation, "TRENDYOL_BAD_REQUEST", "test: cursor refused", 400, null, null)));
            return Task.FromResult(AdapterResult<AdapterPageResult<RemoteOrder>>.Success(new([], null, false)));
        }
    }

    private abstract class OrderPortBase : IOrderPort
    {
        public abstract Task<AdapterResult<AdapterPageResult<RemoteOrder>>> PollAsync(AdapterContext context, OrderPollWindow window, AdapterPageRequest page, CancellationToken cancellationToken);
        public Task<AdapterResult<RemoteOrder>> GetAsync(AdapterContext context, string externalOrderId, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<RemoteOrder>.Failure(new(AdapterErrorClass.NotFound, "FAKE_NOT_FOUND", "fake: not found", 404, null, null)));
        public Task<AdapterResult<IReadOnlyList<RemoteCargoCompany>>> GetChangeableCargoCompaniesAsync(AdapterContext context, string externalPackageId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<IReadOnlyList<RemotePackageableLine>>> GetPackageableLineItemsAsync(AdapterContext context, string externalLineItemId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<PackageActionResult>> ExecutePackageActionAsync(AdapterContext context, PackageActionCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<CreateOrderPackageResult>> CreateOrderPackageAsync(AdapterContext context, CreateOrderPackageCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<bool>> CreateCommonLabelAsync(AdapterContext context, CommonLabelRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<CommonLabelDocument>> GetCommonLabelAsync(AdapterContext context, string cargoTrackingNumber, CancellationToken cancellationToken, string format = "ZPL") => throw new NotSupportedException();
        public Task<AdapterResult<StageTestOrderResult>> CreateStageTestOrderAsync(AdapterContext context, string barcode, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
