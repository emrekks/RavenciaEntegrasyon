using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The order and return reconciliation tiers (short: the last day; daily: the last 90 days) on a real database: each tier
// keeps its own record beside the shared cursor. Invented order and claim numbers only.
[Collection("postgres-integration")]
public sealed class ReconciliationTierPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Start = new(2026, 11, 20, 9, 0, 0, TimeSpan.Zero);

    [PostgreSqlFact]
    public async Task EachTierKeepsItsOwnSuccessAndFailure()
    {
        var clock = new FixedClock(Start);
        var (tenantId, connectionId) = await SeedAsync("TRENDYOL");
        var ports = new FakePorts();

        var daily = await RunAsync(tenantId, connectionId, MarketplaceJobTypes.OrderReconciliation, Payload(connectionId, "DAILY", 90), ports, clock);
        Assert.True(daily.Succeeded);
        clock.Advance(TimeSpan.FromHours(1));
        ports.FailOrderPolls = true;
        var failing = await RunAsync(tenantId, connectionId, MarketplaceJobTypes.OrderReconciliation, Payload(connectionId, "SHORT", 1), ports, clock);
        Assert.False(failing.Succeeded);

        await using var check = fixture.CreateContext();
        var cursors = await check.SyncCursors.AsNoTracking().Where(x => x.TenantId == tenantId).ToDictionaryAsync(x => x.ResourceType);
        // The daily tier's own record holds its success, untouched by the short tier's failure.
        Assert.Equal(Start, cursors["ORDER_RECONCILE_DAILY"].LastSuccessAt);
        Assert.Equal(0, cursors["ORDER_RECONCILE_DAILY"].ConsecutiveFailureCount);
        Assert.Null(cursors["ORDER_RECONCILE_DAILY"].LastError);
        // The short tier's record holds its own failure and has never succeeded.
        Assert.Null(cursors["ORDER_RECONCILE_SHORT"].LastSuccessAt);
        Assert.Equal(1, cursors["ORDER_RECONCILE_SHORT"].ConsecutiveFailureCount);
        Assert.Equal("FAKE_UNAVAILABLE", cursors["ORDER_RECONCILE_SHORT"].LastError);
        // The shared cursor keeps working as before (its last job failed).
        Assert.Equal(1, cursors["ORDER_RECONCILIATION"].ConsecutiveFailureCount);
        Assert.Equal(Start, cursors["ORDER_RECONCILIATION"].LastSuccessAt);
        // The tier rows are judged by their own cursors.
        Assert.Same(cursors["ORDER_RECONCILE_DAILY"], MarketplaceConnectionService.PolicyCursor("ORDER_RECONCILE_DAILY", cursors.Values));
        Assert.Same(cursors["ORDER_RECONCILE_SHORT"], MarketplaceConnectionService.PolicyCursor("ORDER_RECONCILE_SHORT", cursors.Values));
    }

    [PostgreSqlFact]
    public async Task AReturnTierRecordsItsOwnRun()
    {
        var clock = new FixedClock(Start);
        var (tenantId, connectionId) = await SeedAsync("TRENDYOL");
        var result = await RunAsync(tenantId, connectionId, MarketplaceJobTypes.ReturnReconciliation, Payload(connectionId, "SHORT", 1), new FakePorts(), clock);
        Assert.True(result.Succeeded);
        await using var check = fixture.CreateContext();
        var resources = await check.SyncCursors.AsNoTracking().Where(x => x.TenantId == tenantId && x.LastSuccessAt != null).Select(x => x.ResourceType).ToListAsync();
        Assert.Contains("RETURN_RECONCILIATION", resources);
        Assert.Contains("RETURN_RECONCILE_SHORT", resources);
        Assert.DoesNotContain("RETURN_RECONCILE_DAILY", resources);
    }

    [PostgreSqlFact]
    public async Task AShortOrderPassAfterAStopReadsTheMissedDaysAndOnlyACompletePassMovesOn()
    {
        var clock = new FixedClock(Start);
        var (tenantId, connectionId) = await SeedAsync("TRENDYOL");
        var ports = new FakePorts();
        var payload = Payload(connectionId, "SHORT", 1, maxLookbackDays: 90);

        // First pass: no complete pass before it, so the usual last day.
        Assert.True((await RunAsync(tenantId, connectionId, MarketplaceJobTypes.OrderReconciliation, payload, ports, clock)).Succeeded);
        Assert.Equal(Start.AddDays(-1), ports.OrderWindows.Min(x => x.ModifiedAfter));
        Assert.Equal(Start, await CoveredAsync(tenantId, "ORDER_RECONCILE_SHORT"));

        // The worker was down for three days: the next pass starts where the last complete one ended.
        clock.Advance(TimeSpan.FromDays(3));
        ports.OrderWindows.Clear();
        ports.FailOrderPolls = true;
        Assert.False((await RunAsync(tenantId, connectionId, MarketplaceJobTypes.OrderReconciliation, payload, ports, clock)).Succeeded);
        Assert.Equal(Start - ReconciliationTierPolicy.Overlap, ports.OrderWindows.Min(x => x.ModifiedAfter));
        // A failed pass does not move the coverage.
        Assert.Equal(Start, await CoveredAsync(tenantId, "ORDER_RECONCILE_SHORT"));

        ports.FailOrderPolls = false;
        ports.OrderWindows.Clear();
        Assert.True((await RunAsync(tenantId, connectionId, MarketplaceJobTypes.OrderReconciliation, payload, ports, clock)).Succeeded);
        Assert.Equal(Start - ReconciliationTierPolicy.Overlap, ports.OrderWindows.Min(x => x.ModifiedAfter));
        Assert.Equal(Start.AddDays(3), await CoveredAsync(tenantId, "ORDER_RECONCILE_SHORT"));

        // Two hundred days later the short tier widens to a week at most; the rest is the daily tier's to read.
        clock.Advance(TimeSpan.FromDays(200));
        ports.OrderWindows.Clear();
        Assert.True((await RunAsync(tenantId, connectionId, MarketplaceJobTypes.OrderReconciliation, payload, ports, clock)).Succeeded);
        Assert.Equal(Start.AddDays(203 - 7), ports.OrderWindows.Min(x => x.ModifiedAfter));
        // A week fits one 14-day window per storefront: no flood of requests.
        Assert.Single(ports.OrderWindows);
    }

    [PostgreSqlFact]
    public async Task AShortReturnPassAfterAStopReadsTheMissedDays()
    {
        var clock = new FixedClock(Start);
        var (tenantId, connectionId) = await SeedAsync("TRENDYOL");
        var ports = new FakePorts();
        var payload = Payload(connectionId, "SHORT", 1, maxLookbackDays: 90);
        Assert.True((await RunAsync(tenantId, connectionId, MarketplaceJobTypes.ReturnReconciliation, payload, ports, clock)).Succeeded);
        Assert.All(ports.ReturnWindows, window => Assert.Equal(Start.AddDays(-1), window.ModifiedAfter));
        Assert.Equal(Start, await CoveredAsync(tenantId, "RETURN_RECONCILE_SHORT"));

        clock.Advance(TimeSpan.FromDays(2));
        ports.ReturnWindows.Clear();
        ports.FailReturnPolls = true;
        Assert.False((await RunAsync(tenantId, connectionId, MarketplaceJobTypes.ReturnReconciliation, payload, ports, clock)).Succeeded);
        Assert.Equal(Start, await CoveredAsync(tenantId, "RETURN_RECONCILE_SHORT"));
        ports.FailReturnPolls = false;
        ports.ReturnWindows.Clear();
        Assert.True((await RunAsync(tenantId, connectionId, MarketplaceJobTypes.ReturnReconciliation, payload, ports, clock)).Succeeded);
        // After a failure the tier reads its usual day; the missed day was not read, so it is not covered yet (L91-2).
        Assert.All(ports.ReturnWindows, window => Assert.Equal(Start.AddDays(1), window.ModifiedAfter));
        Assert.Equal(Start, await CoveredAsync(tenantId, "RETURN_RECONCILE_SHORT"));

        // That success ended the streak: the next pass reads the missed day too, and only then is it covered.
        clock.Advance(TimeSpan.FromHours(1));
        ports.ReturnWindows.Clear();
        Assert.True((await RunAsync(tenantId, connectionId, MarketplaceJobTypes.ReturnReconciliation, payload, ports, clock)).Succeeded);
        Assert.All(ports.ReturnWindows, window => Assert.Equal(Start - ReconciliationTierPolicy.Overlap, window.ModifiedAfter));
        Assert.Equal(Start.AddDays(2).AddHours(1), await CoveredAsync(tenantId, "RETURN_RECONCILE_SHORT"));
    }

    [PostgreSqlFact]
    public async Task AnOrderByOrderTierRereadsTheStoredOrdersOfTheMissedDays()
    {
        var clock = new FixedClock(Start);
        var (tenantId, connectionId) = await SeedAsync("N11");
        var ports = new FakePorts();
        var payload = Payload(connectionId, "SHORT", 1, maxLookbackDays: 90);
        Assert.True((await RunAsync(tenantId, connectionId, MarketplaceJobTypes.OrderReconciliation, payload, ports, clock)).Succeeded);
        Assert.Equal(Start, await CoveredAsync(tenantId, "ORDER_RECONCILE_SHORT"));

        // An order placed while the worker was down, two days before the next pass: outside "the last day".
        await using (var db = fixture.CreateContext())
        {
            var placed = Start.AddDays(1);
            db.Orders.Add(new Order { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ExternalOrderId = "TIER-N11-0001", OrderNumber = "TIER-N11-0001", Currency = "TRY", OrderedAt = placed, LastRemoteModifiedAt = placed, CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "NEW", CreatedAt = placed, UpdatedAt = placed, Version = 1 }.Derived());
            await db.SaveChangesAsync();
        }
        clock.Advance(TimeSpan.FromDays(3));
        Assert.True((await RunAsync(tenantId, connectionId, MarketplaceJobTypes.OrderReconciliation, payload, ports, clock)).Succeeded);
        Assert.Equal(["TIER-N11-0001"], ports.OrderReads);
        Assert.Equal(Start.AddDays(3), await CoveredAsync(tenantId, "ORDER_RECONCILE_SHORT"));
    }

    [PostgreSqlFact]
    public async Task AnOrderTheReconciliationAddsIsLoggedWithItsTierAndDelay()
    {
        var clock = new FixedClock(Start);
        var (tenantId, connectionId) = await SeedAsync("TRENDYOL");
        // An order the main read already stored: a reconciliation that reads it again only updates it, and logs nothing.
        await using (var db = fixture.CreateContext())
            await Processor(db, new FakePorts(), clock).UpsertOrders(tenantId, connectionId, [Remote("TIER-TY-0001", Start.AddHours(-5))], CancellationToken.None);
        var ports = new FakePorts();
        ports.Orders.Add(Remote("TIER-TY-0001", Start.AddHours(-5), modifiedAt: Start.AddHours(-2), status: "Picking"));
        // An order nothing else brought, placed three hours before the pass.
        ports.Orders.Add(Remote("TIER-TY-0002", Start.AddHours(-3)));
        Assert.True((await RunAsync(tenantId, connectionId, MarketplaceJobTypes.OrderReconciliation, Payload(connectionId, "SHORT", 1), ports, clock)).Succeeded);

        await using var check = fixture.CreateContext();
        var caught = await check.ReconciliationCatches.AsNoTracking().Where(x => x.TenantId == tenantId).ToListAsync();
        var row = Assert.Single(caught);
        Assert.Equal(("ORDER", "TIER-TY-0002", "ORDER_RECONCILE_SHORT", MarketplaceJobTypes.OrderReconciliation), (row.Kind, row.ExternalId, row.Source, row.JobType));
        Assert.Equal(Start.AddHours(-3), row.MarketplaceCreatedAt);
        Assert.Equal(Start, row.InsertedAt);
        Assert.Equal(3 * 3600, row.DelaySeconds);
        Assert.Equal(await check.Orders.Where(x => x.TenantId == tenantId && x.ExternalOrderId == "TIER-TY-0002").Select(x => x.Id).SingleAsync(), row.RecordId);
        // The tier's own record counts the run's added and updated records apart.
        var tier = await check.SyncCursors.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.ResourceType == "ORDER_RECONCILE_SHORT");
        Assert.True(tier.LastInsertedCount > 0);
        Assert.True(tier.LastUpdatedCount > 0);
    }

    [PostgreSqlFact]
    public async Task AClaimTheReturnReconciliationAddsIsLoggedButTheMainReadsAreNot()
    {
        var clock = new FixedClock(Start);
        var (tenantId, connectionId) = await SeedAsync("TRENDYOL");
        await using (var db = fixture.CreateContext())
            await Processor(db, new FakePorts(), clock).UpsertOrders(tenantId, connectionId, [Remote("TIER-RT-0001", Start.AddDays(-6)), Remote("TIER-RT-0002", Start.AddDays(-6))], CancellationToken.None);
        // The main return read adds a claim: nothing is logged.
        var main = new FakePorts();
        main.Claims.Add(Claim("TIER-CLM-0001", "TIER-RT-0001", Start.AddHours(-1)));
        Assert.True((await RunAsync(tenantId, connectionId, MarketplaceJobTypes.ReturnSync, JsonSerializer.Serialize(new { connectionId }), main, clock)).Succeeded);
        // The reconciliation adds the claim the main read missed (it opened without a time) and only updates the first.
        var ports = new FakePorts();
        ports.Claims.Add(Claim("TIER-CLM-0001", "TIER-RT-0001", Start.AddHours(-1)));
        ports.Claims.Add(Claim("TIER-CLM-0002", "TIER-RT-0002", null));
        Assert.True((await RunAsync(tenantId, connectionId, MarketplaceJobTypes.ReturnReconciliation, Payload(connectionId, "DAILY", 90), ports, clock)).Succeeded);

        await using var check = fixture.CreateContext();
        Assert.Equal(2, await check.ReturnClaims.CountAsync(x => x.TenantId == tenantId));
        var row = Assert.Single(await check.ReconciliationCatches.AsNoTracking().Where(x => x.TenantId == tenantId).ToListAsync());
        Assert.Equal(("RETURN", "TIER-CLM-0002", "RETURN_RECONCILE_DAILY"), (row.Kind, row.ExternalId, row.Source));
        // The marketplace gave no opening time: the delay stays unknown.
        Assert.Null(row.MarketplaceCreatedAt);
        Assert.Null(row.DelaySeconds);
    }

    private static MarketplaceJobProcessor Processor(AppDbContext db, FakePorts ports, TimeProvider clock) =>
        new(db, null!, null!, null!, null!, ports, ports, ports, ports, null!, null!, new ConfigurationBuilder().Build(), clock);

    // An invented one-line, one-package order.
    internal static RemoteOrder Remote(string number, DateTimeOffset orderedAt, DateTimeOffset? modifiedAt = null, string status = "Created")
    {
        var modified = modifiedAt ?? orderedAt;
        return new RemoteOrder(number, number, orderedAt, modified, "TRY", 100m, 0m, 100m, "{}", "{}", "{}",
            [new RemoteOrderLine($"{number}-1", "SKU-TIER", null, "Deneme Ürünü", 1m, 100m, 20m, status)],
            [new RemotePackage($"pkg-{number}", null, status, modified, null, null, [new RemotePackageAllocation($"{number}-1", 1m, 0m, 0m, 0m, 0m)], 100m, 0m, 100m)],
            "{}");
    }

    // An invented claim of one unit of the order's line.
    internal static RemoteReturnClaim Claim(string claimId, string orderNumber, DateTimeOffset? requestedAt) =>
        new(claimId, orderNumber, "Created", null, null, null, Start.AddMinutes(-30), [new RemoteReturnLine($"{claimId}-1", $"{orderNumber}-1", 1m, RawStatus: "Created")], "{}", RequestedAt: requestedAt);

    [PostgreSqlFact]
    public async Task AShortPassThatKeepsFailingReadsItsUsualDayInsteadOfAnEverWiderWindow()
    {
        var clock = new FixedClock(Start);
        var (tenantId, connectionId) = await SeedAsync("TRENDYOL");
        var ports = new FakePorts();
        var payload = Payload(connectionId, "SHORT", 1, maxLookbackDays: 90);
        Assert.True((await RunAsync(tenantId, connectionId, MarketplaceJobTypes.ReturnReconciliation, payload, ports, clock)).Succeeded);
        ports.FailReturnPolls = true;
        for (var run = 1; run <= 5; run++)
        {
            clock.Advance(TimeSpan.FromHours(36));
            ports.ReturnWindows.Clear();
            Assert.False((await RunAsync(tenantId, connectionId, MarketplaceJobTypes.ReturnReconciliation, payload, ports, clock)).Succeeded);
            var now = Start.AddHours(36 * run);
            // The first failure after a complete pass still resumes from it; from then on the streak keeps the usual day.
            Assert.Equal(run == 1 ? Start - ReconciliationTierPolicy.Overlap : now.AddDays(-1), ports.ReturnWindows.Single().ModifiedAfter);
        }
        Assert.Equal(Start, await CoveredAsync(tenantId, "RETURN_RECONCILE_SHORT"));
    }

    [PostgreSqlFact]
    public async Task AnOrderByOrderTierCoversAWindowLargerThanABatchInOneRunAndGoesPastAnOrderThatKeepsFailing()
    {
        var clock = new FixedClock(Start);
        var (tenantId, connectionId) = await SeedAsync("N11");
        await using (var db = fixture.CreateContext())
        {
            for (var i = 0; i < 60; i++)
                db.Orders.Add(StoredOrder(tenantId, connectionId, $"TIER-BATCH-{i:D4}", Start.AddDays(-30).AddHours(i)));
            await db.SaveChangesAsync();
        }
        var ports = new FakePorts();
        ports.FailingOrderIds.Add("TIER-BATCH-0007");
        // A daily tier reading 25 a batch: 60 orders take three batches, all in this run.
        Assert.True((await RunAsync(tenantId, connectionId, MarketplaceJobTypes.OrderReconciliation, Payload(connectionId, "DAILY", 90), ports, clock)).Succeeded);
        Assert.Equal(60, ports.OrderReads.Distinct().Count());
        Assert.Equal(Start, await CoveredAsync(tenantId, "ORDER_RECONCILE_DAILY"));
        await using var check = fixture.CreateContext();
        // The failing order is counted (a partial failure for the flow) and keeps its issue.
        Assert.True((await check.SyncCursors.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.ResourceType == "ORDER_RECONCILE_DAILY")).LastFailedCount > 0);
        Assert.True(await check.OperationalIssues.AnyAsync(x => x.TenantId == tenantId && x.Code == "FAKE_UNAVAILABLE" && x.ResolvedAt == null));
    }

    // The connection does not work: not one order was read, so the window is not covered and the next pass reads it.
    [PostgreSqlFact]
    public async Task AnOrderByOrderTierThatReadsNoOrderFailsAndLeavesItsWindowUncovered()
    {
        var clock = new FixedClock(Start);
        var (tenantId, connectionId) = await SeedAsync("N11");
        var ports = new FakePorts();
        var payload = Payload(connectionId, "SHORT", 1, maxLookbackDays: 90);
        Assert.True((await RunAsync(tenantId, connectionId, MarketplaceJobTypes.OrderReconciliation, payload, ports, clock)).Succeeded);
        string[] numbers = ["TIER-DOWN-0001", "TIER-DOWN-0002"];
        await using (var db = fixture.CreateContext())
        {
            for (var i = 0; i < numbers.Length; i++) db.Orders.Add(StoredOrder(tenantId, connectionId, numbers[i], Start.AddHours(i + 1)));
            await db.SaveChangesAsync();
        }
        clock.Advance(TimeSpan.FromHours(6));
        ports.FailingOrderIds.UnionWith(numbers);
        var failed = await RunAsync(tenantId, connectionId, MarketplaceJobTypes.OrderReconciliation, payload, ports, clock);
        Assert.Equal((false, "FAKE_UNAVAILABLE"), (failed.Succeeded, failed.ErrorCode));
        Assert.Equal(Start, await CoveredAsync(tenantId, "ORDER_RECONCILE_SHORT"));

        ports.FailingOrderIds.Clear();
        ports.OrderReads.Clear();
        Assert.True((await RunAsync(tenantId, connectionId, MarketplaceJobTypes.OrderReconciliation, payload, ports, clock)).Succeeded);
        Assert.Equal(numbers, ports.OrderReads);
        Assert.Equal(Start.AddHours(6), await CoveredAsync(tenantId, "ORDER_RECONCILE_SHORT"));
        // 86-2: the marketplace answered "not found" for both, so their "could not be checked" issues are over.
        await using var check = fixture.CreateContext();
        Assert.False(await check.OperationalIssues.AnyAsync(x => x.TenantId == tenantId && x.Code == "FAKE_UNAVAILABLE" && x.Status != IssueStatus.Resolved));
    }

    [PostgreSqlFact]
    public async Task AWindowThatGrowsBackRestartsTheRotationInsteadOfReportingUnreadDaysCovered()
    {
        var clock = new FixedClock(Start);
        var (tenantId, connectionId) = await SeedAsync("N11");
        var ports = new FakePorts();
        var payload = Payload(connectionId, "SHORT", 1, maxLookbackDays: 90);
        Assert.True((await RunAsync(tenantId, connectionId, MarketplaceJobTypes.OrderReconciliation, payload, ports, clock)).Succeeded);
        await using (var db = fixture.CreateContext())
        {
            // Orders of the last hour before the next pass, and three placed while the worker was down.
            for (var i = 0; i < 30; i++) db.Orders.Add(StoredOrder(tenantId, connectionId, $"TIER-NEW-{i:D4}", Start.AddDays(3).AddMinutes(-60 + i)));
            for (var i = 0; i < 3; i++) db.Orders.Add(StoredOrder(tenantId, connectionId, $"TIER-GAP-{i:D4}", Start.AddDays(1).AddHours(i)));
            await db.SaveChangesAsync();
        }
        await using (var db = fixture.CreateContext())
        {
            // A walk position near the end of a later window, with the later start its rotation began with.
            var cursor = await db.SyncCursors.SingleAsync(x => x.TenantId == tenantId && x.ResourceType == "ORDER_RECONCILE_1D");
            var last = await db.Orders.Where(x => x.TenantId == tenantId && x.ExternalOrderId == "TIER-NEW-0028").Select(x => new { x.OrderedAt, x.Id }).SingleAsync();
            cursor.OpaqueCursor = OrderReconcileCursors.OrderReconcilePosition(last.OrderedAt, last.Id, Start.AddDays(2));
            await db.SaveChangesAsync();
        }
        clock.Advance(TimeSpan.FromDays(3));
        Assert.True((await RunAsync(tenantId, connectionId, MarketplaceJobTypes.OrderReconciliation, payload, ports, clock)).Succeeded);
        // The window grew back to the last complete pass: the walk starts again at its start and reads the gap's orders.
        Assert.Contains("TIER-GAP-0000", ports.OrderReads);
        Assert.Equal(33, ports.OrderReads.Distinct().Count());
        Assert.Equal(Start.AddDays(3), await CoveredAsync(tenantId, "ORDER_RECONCILE_SHORT"));
    }

    [PostgreSqlFact]
    public async Task OldCatchRowsAreRemovedAfterTheirRetention()
    {
        var (tenantId, connectionId) = await SeedAsync("TRENDYOL");
        var now = DateTimeOffset.UtcNow;
        await using (var db = fixture.CreateContext())
        {
            db.ReconciliationCatches.Add(ReconciliationCatchPolicy.Create("ORDER", MarketplaceJobTypes.OrderReconciliation, "ORDER_RECONCILE_SHORT", null, tenantId, connectionId, "TIER-OLD-0001", Guid.NewGuid(), null, now.AddDays(-181)));
            db.ReconciliationCatches.Add(ReconciliationCatchPolicy.Create("ORDER", MarketplaceJobTypes.OrderReconciliation, "ORDER_RECONCILE_SHORT", null, tenantId, connectionId, "TIER-NEW-0001", Guid.NewGuid(), null, now.AddDays(-10)));
            await db.SaveChangesAsync();
        }
        await using (var db = fixture.CreateContext())
            Assert.True(await new JobRetentionService(db, TimeProvider.System).PurgeReconciliationCatchesAsync(ReconciliationCatchPolicy.Retention, 5, CancellationToken.None) >= 1);
        await using var check = fixture.CreateContext();
        Assert.Equal(["TIER-NEW-0001"], await check.ReconciliationCatches.Where(x => x.TenantId == tenantId).Select(x => x.ExternalId).ToListAsync());
    }

    private static Order StoredOrder(Guid tenantId, Guid connectionId, string number, DateTimeOffset placed) =>
        new Order { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ExternalOrderId = number, OrderNumber = number, Currency = "TRY", OrderedAt = placed, LastRemoteModifiedAt = placed, CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "NEW", CreatedAt = placed, UpdatedAt = placed, Version = 1 }.Derived();

    internal async Task<DateTimeOffset?> CoveredAsync(Guid tenantId, string resource)
    {
        await using var check = fixture.CreateContext();
        return await check.SyncCursors.AsNoTracking().Where(x => x.TenantId == tenantId && x.ResourceType == resource).Select(x => x.CoveredThrough).SingleAsync();
    }

    internal static string Payload(Guid connectionId, string tier, int lookbackDays, int? maxLookbackDays = null) =>
        maxLookbackDays is { } max
            ? JsonSerializer.Serialize(new { connectionId, tier, lookbackDays, maxLookbackDays = max, batchSize = 25 })
            : JsonSerializer.Serialize(new { connectionId, tier, lookbackDays, batchSize = 25 });

    internal async Task<JobExecutionResult> RunAsync(Guid tenantId, Guid connectionId, string jobType, string payload, FakePorts ports, TimeProvider clock, Guid? jobId = null)
    {
        await using var db = fixture.CreateContext();
        var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, ports, ports, ports, ports, null!, null!, new ConfigurationBuilder().Build(), clock);
        return await processor.ProcessAsync(tenantId, connectionId, jobType, payload, $"tier-test-{Guid.NewGuid():N}", CancellationToken.None, jobId);
    }

    internal async Task<(Guid TenantId, Guid ConnectionId)> SeedAsync(string platform)
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"tier-{Guid.NewGuid():N}"[..30], DisplayName = "reconcile tiers", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = Start, UpdatedAt = Start, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platform, Environment = "PRODUCTION", DisplayName = platform, ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}" };
        await using var seed = fixture.CreateContext();
        seed.Tenants.Add(tenant);
        seed.PlatformConnections.Add(connection);
        await seed.SaveChangesAsync();
        return (tenant.Id, connection.Id);
    }

    internal sealed class FixedClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;
        public void Advance(TimeSpan by) => now += by;
        public override DateTimeOffset GetUtcNow() => now;
    }

    // Order and return pages: the first page of each read answers the configured records (once), every read ends there.
    // Every window asked is recorded.
    internal sealed class FakePorts : IOrderPort, IOrderPackageReadPort, IReturnPort, IHepsiburadaInvoiceStatusPort
    {
        public bool FailOrderPolls { get; set; }
        public bool FailReturnPolls { get; set; }
        public List<RemoteOrder> Orders { get; } = [];
        public List<RemoteReturnClaim> Claims { get; } = [];
        // The status the claims are listed under (Hepsiburada lists per status); null: the first read answers them.
        public string? ClaimStatus { get; set; }
        public List<OrderPollWindow> OrderWindows { get; } = [];
        public List<ReturnPollWindow> ReturnWindows { get; } = [];
        public Dictionary<string, RemoteOrder> OrdersById { get; } = new(StringComparer.Ordinal);
        public List<string> OrderReads { get; } = [];
        public HashSet<string> FailingOrderIds { get; } = new(StringComparer.Ordinal);

        private static AdapterError Unavailable => new(AdapterErrorClass.TransientNetwork, "FAKE_UNAVAILABLE", "fake: not reachable", 503, null, null);

        public Task<AdapterResult<AdapterPageResult<RemoteOrder>>> PollAsync(AdapterContext context, OrderPollWindow window, AdapterPageRequest page, CancellationToken cancellationToken)
        {
            OrderWindows.Add(window);
            if (FailOrderPolls) return Task.FromResult(AdapterResult<AdapterPageResult<RemoteOrder>>.Failure(Unavailable));
            var items = Orders.Where(order => order.LastModifiedAt >= window.ModifiedAfter && order.LastModifiedAt <= window.ModifiedBefore).ToList();
            return Task.FromResult(AdapterResult<AdapterPageResult<RemoteOrder>>.Success(new(items, null, false)));
        }

        public Task<AdapterResult<AdapterPageResult<RemoteReturnClaim>>> PollAsync(AdapterContext context, ReturnPollWindow window, AdapterPageRequest page, CancellationToken cancellationToken)
        {
            ReturnWindows.Add(window);
            if (FailReturnPolls) return Task.FromResult(AdapterResult<AdapterPageResult<RemoteReturnClaim>>.Failure(Unavailable));
            var items = ClaimStatus is { } listedUnder ? window.Status == listedUnder ? Claims.ToList() : [] : ReturnWindows.Count == 1 ? Claims.ToList() : [];
            return Task.FromResult(AdapterResult<AdapterPageResult<RemoteReturnClaim>>.Success(new(items, null, false)));
        }

        public Task<AdapterResult<AdapterPageResult<RemoteOrderPackage>>> PollPackagesAsync(AdapterContext context, PackagePollWindow window, AdapterPageRequest page, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<AdapterPageResult<RemoteOrderPackage>>.Success(new([], null, false)));

        public Task<AdapterResult<AdapterPageResult<RemoteCancelledOrderLine>>> ListCancelledOrderLinesAsync(AdapterContext context, DateTimeOffset since, DateTimeOffset until, AdapterPageRequest page, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<AdapterPageResult<RemoteCancelledOrderLine>>.Success(new([], null, false)));

        public Task<AdapterResult<AdapterPageResult<RemoteMissingInvoicePackage>>> ListMissingInvoicePackagesAsync(AdapterContext context, AdapterPageRequest page, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<AdapterPageResult<RemoteMissingInvoicePackage>>.Success(new([], null, false)));

        private Task<AdapterResult<RemoteOrder>> Get(string externalOrderId)
        {
            OrderReads.Add(externalOrderId);
            if (FailingOrderIds.Contains(externalOrderId)) return Task.FromResult(AdapterResult<RemoteOrder>.Failure(Unavailable));
            return Task.FromResult(OrdersById.TryGetValue(externalOrderId, out var order)
            ? AdapterResult<RemoteOrder>.Success(order)
            : AdapterResult<RemoteOrder>.Failure(new(AdapterErrorClass.NotFound, "FAKE_NOT_FOUND", "fake: not found", 404, null, null)));
        }

        public Task<AdapterResult<RemoteOrder>> GetAsync(AdapterContext context, string externalOrderId, CancellationToken cancellationToken) => Get(externalOrderId);
        public Task<AdapterResult<RemoteOrder>> GetAsync(AdapterContext context, string externalOrderId, OrderLookupHint? hint, CancellationToken cancellationToken) => Get(externalOrderId);

        public Task<AdapterResult<RemoteOrderPackage>> GetShipmentPackageAsync(AdapterContext context, string externalPackageId, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<RemoteOrderPackage>.Failure(new(AdapterErrorClass.NotFound, "FAKE_NOT_FOUND", "fake: not found", 404, null, null)));
        public Task<AdapterResult<IReadOnlyList<RemoteOrder>>> GetShipmentPackagesAsync(AdapterContext context, IReadOnlyList<string> externalPackageIds, OrderLookupHint? hint, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<IReadOnlyList<RemoteOrder>>.Failure(new(AdapterErrorClass.NotFound, "FAKE_NOT_FOUND", "fake: not found", 404, null, null)));
        public Task<AdapterResult<PackageTrackingStatusSnapshot>> GetPackageTrackingInfoAsync(AdapterContext context, string packageNumber, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<PackageTrackingStatusSnapshot>.Failure(new(AdapterErrorClass.NotFound, "FAKE_NOT_FOUND", "fake: not found", 404, null, null)));
        Task<AdapterResult<RemoteReturnClaim>> IReturnPort.GetAsync(AdapterContext context, string externalReturnId, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<RemoteReturnClaim>.Failure(new(AdapterErrorClass.NotFound, "FAKE_NOT_FOUND", "fake: not found", 404, null, null)));

        public Task<AdapterResult<PackageActionResult>> ExecutePackageActionAsync(AdapterContext context, PackageActionCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<IReadOnlyList<RemoteCargoCompany>>> GetChangeableCargoCompaniesAsync(AdapterContext context, string externalPackageId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<IReadOnlyList<RemotePackageableLine>>> GetPackageableLineItemsAsync(AdapterContext context, string externalLineItemId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<CreateOrderPackageResult>> CreateOrderPackageAsync(AdapterContext context, CreateOrderPackageCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<bool>> CreateCommonLabelAsync(AdapterContext context, CommonLabelRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<CommonLabelDocument>> GetCommonLabelAsync(AdapterContext context, string cargoTrackingNumber, CancellationToken cancellationToken, string format = "ZPL") => throw new NotSupportedException();
        public Task<AdapterResult<StageTestOrderResult>> CreateStageTestOrderAsync(AdapterContext context, string barcode, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<ReturnActionResult>> ExecuteAsync(AdapterContext context, ReturnActionCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<IReadOnlyList<ReturnIssueReason>>> IssueReasonsAsync(AdapterContext context, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
