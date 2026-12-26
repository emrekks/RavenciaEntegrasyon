using System.Net;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Audit of 14 Nov 2026 (operations), against PostgreSQL: refused new orders are read again until imported, and a return
// line's "not linked" notice closes once the line is linked.
[Collection("postgres-integration")]
public sealed class AuditOpsFixes20261114PostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    // Live, 14 Nov 2026: PTT-0TEST0001-120926 was refused at its first import (a cancelled line made the package check
    // fail) and PttAVM's two-day reads never brought it back. After the fix an order read of this connection reads it
    // again by number from its open notice, imports it and closes the notice; a window read of an order with a
    // cancelled line imports it too.
    [PostgreSqlFact]
    public async Task ThePttAvmOrderRefusedAtItsImportIsReadAgainFromItsNoticeAndImported()
    {
        var (tenant, connection) = await SeedAsync("PTTAVM");
        const string lost = "PTT-0TEST0001-120926";
        var notice = $"package-quantity:{connection.Id}:order:{lost}:1789229541000";
        await using (var db = fixture.CreateContext())
        {
            db.OperationalIssues.Add(Issue(tenant.Id, notice, "PACKAGE_QUANTITY_INVARIANT_REJECTED"));
            await db.SaveChangesAsync();
        }
        var read = new List<string>();
        await using (var db = fixture.CreateContext())
        {
            // The job's own order is the documented partly cancelled one; the lost order answers with the same shape.
            var port = new PttOrderPort(read, id => Renumbered(SampleOrder("PTT-ATEST0001-071024"), id));
            var result = await Processor(db, port).ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.PttAvmOrderSync,
                JsonSerializer.Serialize(new { connectionId = connection.Id, externalOrderId = "PTT-ATEST0001-071024" }), "audit-1114-ptt", CancellationToken.None);
            Assert.True(result.Succeeded, result.ErrorSummary);
        }
        Assert.Equal(["PTT-ATEST0001-071024", lost], read);
        await using var verification = fixture.CreateContext();
        foreach (var number in new[] { "PTT-ATEST0001-071024", lost })
        {
            var order = await verification.Orders.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ExternalOrderId == number);
            var lines = await verification.OrderLines.AsNoTracking().Where(x => x.OrderId == order.Id).OrderBy(x => x.ExternalLineId).ToListAsync();
            Assert.Equal(2, lines.Count);
            Assert.All(lines, line => Assert.Equal(1m, line.OrderedQuantity));
        }
        Assert.Equal(IssueStatus.Resolved, (await verification.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.DedupeKey == notice)).Status);
        Assert.False(await verification.OperationalIssues.AnyAsync(x => x.TenantId == tenant.Id && x.Status != IssueStatus.Resolved && (x.Code == OperationalIssueRetentionService.OrderNotImportedCode || x.Code == "PACKAGE_QUANTITY_INVARIANT_REJECTED")));
    }

    // Scan 2 Dec 2026, SF-2: an order the PttAVM mapper refuses in a window read (no transaction date, no usable line)
    // names itself for a re-read; the window reads recorded the issue only, and a two-day read never brought it back.
    // The order read and the open-order scan both put it on the re-read list.
    [PostgreSqlFact]
    public async Task APttAvmOrderTheMapperRefusesInAWindowReadJoinsTheRereadList()
    {
        var (tenant, connection) = await SeedAsync("PTTAVM");
        const string open = "PTT-OPEN12345-211026";
        const string refusedBySync = "PTT-REFUSED01-021226";
        const string refusedByScan = "PTT-REFUSED02-021226";
        static AdapterPageResult<RemoteOrder> Page(string refused, RemoteOrder order) =>
            new([order], null, false, Issues: [new AdapterPageIssue("ORDER_PACKAGE_INVALID", refused, "Test: içeri alınmadı.", refused)]);
        var read = new List<string>();
        await using (var db = fixture.CreateContext())
        {
            var result = await Processor(db, new PttOrderPort(read, _ => SampleOrder(open), () => Page(refusedBySync, SampleOrder(open)))).ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.PttAvmOrderSync,
                JsonSerializer.Serialize(new { connectionId = connection.Id }), "scan-1202-sf2-sync", CancellationToken.None);
            Assert.True(result.Succeeded, result.ErrorSummary);
        }
        await using (var db = fixture.CreateContext())
        {
            var result = await Processor(db, new PttOrderPort(read, _ => SampleOrder(open), () => Page(refusedByScan, SampleOrder(open)))).ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.PttAvmOrderStatusSync,
                JsonSerializer.Serialize(new { connectionId = connection.Id }), "scan-1202-sf2-scan", CancellationToken.None);
            Assert.True(result.Succeeded, result.ErrorSummary);
        }
        await using var verification = fixture.CreateContext();
        var cursor = await verification.SyncCursors.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ConnectionId == connection.Id && x.ResourceType == RejectedOrderRereadPolicy.CursorResource);
        Assert.Equal([refusedBySync, refusedByScan], RejectedOrderRereadPolicy.Parse(cursor.OpaqueCursor).Select(entry => entry.OrderId).Order(StringComparer.Ordinal).ToArray());
    }

    // Review of 2 Dec 2026: a window read that fails after an earlier window refused an order still puts that order on the
    // re-read list; the run's refusals used to be lost with the failure.
    [PostgreSqlFact]
    public async Task ARefusalNotedBeforeAWindowReadFailsIsKeptForTheReread()
    {
        var (tenant, connection) = await SeedAsync("PTTAVM");
        const string refused = "PTT-REFUSED03-021226";
        var calls = 0;
        AdapterResult<AdapterPageResult<RemoteOrder>> Answer(int call) => ++calls == 1
            ? AdapterResult<AdapterPageResult<RemoteOrder>>.Success(new([], null, false, Issues: [new AdapterPageIssue("ORDER_PACKAGE_INVALID", refused, "Test: içeri alınmadı.", refused)]), null)
            : AdapterResult<AdapterPageResult<RemoteOrder>>.Failure(new AdapterError(AdapterErrorClass.Remote5xx, "PTTAVM_REMOTE_ERROR", "Test: sunucu hatası.", 503, null, null));
        await using (var db = fixture.CreateContext())
        {
            var result = await Processor(db, new PttOrderPort([], _ => throw new NotSupportedException(), windowAnswer: Answer)).ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.PttAvmOrderRecoverySync,
                JsonSerializer.Serialize(new { connectionId = connection.Id }), "review-1202-sf2-failure", CancellationToken.None);
            Assert.True(!result.Succeeded, $"{result.Kind} {result.ErrorCode} windows={calls}");
        }
        await using var verification = fixture.CreateContext();
        var cursor = await verification.SyncCursors.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenant.Id && x.ConnectionId == connection.Id && x.ResourceType == RejectedOrderRereadPolicy.CursorResource);
        Assert.NotNull(cursor);
        Assert.Equal(refused, Assert.Single(RejectedOrderRereadPolicy.Parse(cursor.OpaqueCursor)).OrderId);
    }

    // Queue phase 0: an order first stored inside a worker job's run names that job (Order.CreatedByJobId); one stored
    // outside a job (an import, the API) names none, and a later read of the same order does not change it.
    [PostgreSqlFact]
    public async Task AnOrderNamesTheWorkerJobThatFirstStoredItAndNoneOutsideAJob()
    {
        var (tenant, connection) = await SeedAsync("PTTAVM");
        const string inJob = "PTT-PHASE0001-271126";
        const string outsideJob = "PTT-PHASE0002-271126";
        var jobId = Guid.CreateVersion7();
        async Task ReadAsync(string number)
        {
            await using var db = fixture.CreateContext();
            var result = await Processor(db, new PttOrderPort([], _ => Renumbered(SampleOrder("PTT-ATEST0001-071024"), number))).ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.PttAvmOrderSync,
                JsonSerializer.Serialize(new { connectionId = connection.Id, externalOrderId = number }), "phase0-created-by", CancellationToken.None);
            Assert.True(result.Succeeded, result.ErrorSummary);
        }
        using (MarketplaceHub.Infrastructure.Jobs.JobQuotaScope.Enter(jobId)) await ReadAsync(inJob);
        await ReadAsync(outsideJob);
        // Read again in another job: the first job stays.
        using (MarketplaceHub.Infrastructure.Jobs.JobQuotaScope.Enter(Guid.CreateVersion7())) await ReadAsync(inJob);

        await using var verification = fixture.CreateContext();
        Assert.Equal(jobId, await verification.Orders.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.ExternalOrderId == inJob).Select(x => x.CreatedByJobId).SingleAsync());
        Assert.Null(await verification.Orders.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.ExternalOrderId == outsideJob).Select(x => x.CreatedByJobId).SingleAsync());
    }

    // Every marketplace, not only Trendyol: a new order the integrity check refuses joins the re-read list and leaves an
    // ORDER_NOT_IMPORTED notice that the stale pass does not close; the read that imports it closes both.
    [PostgreSqlFact]
    public async Task ARefusedNewPttAvmOrderJoinsTheRereadListAndItsNoticeStaysUntilImported()
    {
        var (tenant, connection) = await SeedAsync("PTTAVM");
        const string number = "PTT-OPEN12345-211026";
        var sample = SampleOrder(number);
        // A line no package holds: ORDER_LINE_COVERAGE_INVALID.
        var broken = sample with { Packages = [sample.Packages[0] with { Allocations = sample.Packages[0].Allocations.Take(1).ToList() }] };
        var read = new List<string>();
        await using (var db = fixture.CreateContext())
        {
            var result = await Processor(db, new PttOrderPort(read, _ => broken)).ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.PttAvmOrderSync,
                JsonSerializer.Serialize(new { connectionId = connection.Id, externalOrderId = number }), "audit-1114-refused", CancellationToken.None);
            Assert.True(result.Succeeded, result.ErrorSummary);
        }
        await using (var db = fixture.CreateContext())
        {
            Assert.False(await db.Orders.AnyAsync(x => x.TenantId == tenant.Id));
            var marker = await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.DedupeKey == OrderIngestionService.OrderNotImportedKey(connection.Id, number));
            Assert.Equal((OperationalIssueRetentionService.OrderNotImportedCode, IssueStatus.Open), (marker.Code, marker.Status));
            var cursor = await db.SyncCursors.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ConnectionId == connection.Id && x.ResourceType == RejectedOrderRereadPolicy.CursorResource);
            Assert.Equal(number, Assert.Single(RejectedOrderRereadPolicy.Parse(cursor.OpaqueCursor)).OrderId);
            // The 30-day stale pass leaves it open.
            await db.OperationalIssues.Where(x => x.Id == marker.Id).ExecuteUpdateAsync(x => x.SetProperty(i => i.LastSeenAt, fixture.Now.AddDays(-60)));
            await new OperationalIssueRetentionService(db, fixture.TimeProvider).ResolveStaleAsync(TimeSpan.FromDays(30), CancellationToken.None);
            Assert.Equal(IssueStatus.Open, (await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.Id == marker.Id)).Status);
        }
        // A later read brings the complete order: it is imported and every notice of it closes.
        await using (var db = fixture.CreateContext())
        {
            var result = await Processor(db, new PttOrderPort(read, _ => sample)).ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.PttAvmOrderSync,
                JsonSerializer.Serialize(new { connectionId = connection.Id, externalOrderId = number }), "audit-1114-imported", CancellationToken.None);
            Assert.True(result.Succeeded, result.ErrorSummary);
        }
        await using var verification = fixture.CreateContext();
        Assert.True(await verification.Orders.AnyAsync(x => x.TenantId == tenant.Id && x.ExternalOrderId == number));
        Assert.False(await verification.OperationalIssues.AnyAsync(x => x.TenantId == tenant.Id && x.Status != IssueStatus.Resolved && (x.Code == OperationalIssueRetentionService.OrderNotImportedCode || x.Code == "ORDER_LINE_COVERAGE_INVALID")));
    }

    // L26-3: an order the panel has, a read of it refused whole. The read that takes the refused package closes the record; a
    // read of its other package, an older one or another order's does not, and neither does it touch a record written before
    // the key named the package.
    [PostgreSqlFact]
    public async Task ARefusedReadOfAStoredOrderClosesWithTheReadThatTakesItsPackage()
    {
        var (tenant, connection) = await SeedAsync("TRENDYOL");
        var at = DateTimeOffset.FromUnixTimeMilliseconds(fixture.Now.ToUnixTimeMilliseconds());
        RemoteOrder Read(string number, int minute, string package, bool covered = true) => new(number, number, at.AddDays(-1), at.AddMinutes(minute), "TRY", 100, 0, 100, "{}", "{}", "{}",
            [new RemoteOrderLine($"{number}-{package}-L", "S", null, "P", 1, 100, 20, "Created")],
            [new RemotePackage(package, null, "Created", at.AddMinutes(minute), null, null, covered ? [new RemotePackageAllocation($"{number}-{package}-L", 1, 0, 0, 0, 0)] : [])], "{}");
        async Task ApplyAsync(params RemoteOrder[] orders)
        {
            foreach (var order in orders)
            {
                await using var db = fixture.CreateContext();
                await Processor(db, null!).UpsertOrders(tenant.Id, connection.Id, [order], CancellationToken.None);
                await db.SaveChangesAsync();
            }
        }
        async Task<IssueStatus[]> StatusesAsync()
        {
            await using var db = fixture.CreateContext();
            return await db.OperationalIssues.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.Code == "ORDER_LINE_COVERAGE_INVALID").OrderBy(x => x.DedupeKey.Contains(":packages=")).Select(x => x.Status).ToArrayAsync();
        }

        await ApplyAsync(Read("7001", 0, "P-1"), Read("7001", 1, "P-2"), Read("7002", 0, "P-9"));
        await using (var db = fixture.CreateContext())
        {
            db.OperationalIssues.Add(Issue(tenant.Id, $"order-coverage:{connection.Id}:7001:{at.AddMinutes(2).ToUnixTimeMilliseconds()}", "ORDER_LINE_COVERAGE_INVALID"));
            await db.SaveChangesAsync();
        }
        await ApplyAsync(Read("7001", 5, "P-2", covered: false));
        Assert.Equal([IssueStatus.Open, IssueStatus.Open], await StatusesAsync());
        await ApplyAsync(Read("7001", 6, "P-1"), Read("7001", 4, "P-2"), Read("7002", 6, "P-9"));
        Assert.Equal([IssueStatus.Open, IssueStatus.Open], await StatusesAsync());
        await ApplyAsync(Read("7001", 7, "P-2"));
        Assert.Equal([IssueStatus.Open, IssueStatus.Resolved], await StatusesAsync());
    }

    // Live, 14 Nov 2026: five RETURN_LINE_ORDER_LINE_NOT_FOUND notices stayed open although every line was linked to its
    // order line by a later read. The read that links the line closes its notice, and the retention pass closes one
    // whose claim is not read again.
    [PostgreSqlFact]
    public async Task AReturnLineNoticeClosesOnceTheLineIsLinked()
    {
        var (tenant, connection) = await SeedAsync("TRENDYOL");
        var order = new Order { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalOrderId = "ord-ret-1", OrderNumber = "ord-ret-1", Currency = "TRY", OrderedAt = fixture.Now.AddDays(-5), LastRemoteModifiedAt = fixture.Now.AddDays(-5), CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "DELIVERED", CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 }.Derived();
        await using (var db = fixture.CreateContext())
        {
            db.Orders.Add(order);
            db.OrderLines.Add(Line(tenant.Id, order.Id, "ol-1"));
            await db.SaveChangesAsync();
        }
        RemoteReturnClaim Claim(DateTimeOffset modified) => new("claim-1", "ord-ret-1", "Accepted", null, null, null, modified,
            [new RemoteReturnLine("claim-line-1", "ol-2", 1, RawStatus: "Accepted")], "{}");
        var key = ReturnIngestionService.ReturnLineUnlinkedIssueKey(connection.Id, "claim-1", "claim-line-1");

        // The claim arrives before the order line it names.
        await using (var db = fixture.CreateContext())
            await Processor(db, null!).UpsertReturn(tenant.Id, connection.Id, Claim(fixture.Now.AddMinutes(-10)), CancellationToken.None);
        await using (var db = fixture.CreateContext())
        {
            Assert.Equal(IssueStatus.Open, (await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.DedupeKey == key)).Status);
            Assert.False(await db.ReturnLines.AnyAsync(x => x.TenantId == tenant.Id));
            db.OrderLines.Add(Line(tenant.Id, order.Id, "ol-2"));
            await db.SaveChangesAsync();
        }
        // The next read links it and closes the notice.
        await using (var db = fixture.CreateContext())
            await Processor(db, null!).UpsertReturn(tenant.Id, connection.Id, Claim(fixture.Now.AddMinutes(-5)), CancellationToken.None);
        await using (var db = fixture.CreateContext())
        {
            Assert.True(await db.ReturnLines.AnyAsync(x => x.TenantId == tenant.Id && x.ExternalLineId == "claim-line-1"));
            Assert.Equal(IssueStatus.Resolved, (await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.DedupeKey == key)).Status);

            // A notice left open by the code before this one (its line already linked) is closed by the retention pass;
            // one whose line is still missing stays.
            await db.OperationalIssues.Where(x => x.TenantId == tenant.Id && x.DedupeKey == key).ExecuteUpdateAsync(x => x.SetProperty(i => i.Status, IssueStatus.Open));
            var missing = ReturnIngestionService.ReturnLineUnlinkedIssueKey(connection.Id, "claim-1", "claim-line-9");
            db.OperationalIssues.Add(Issue(tenant.Id, missing, "RETURN_LINE_ORDER_LINE_NOT_FOUND"));
            await db.SaveChangesAsync();
            Assert.True(await new OperationalIssueRetentionService(db, fixture.TimeProvider).ResolveLinkedReturnLineIssuesAsync(CancellationToken.None) >= 1);
            Assert.Equal(IssueStatus.Resolved, (await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.DedupeKey == key)).Status);
            Assert.Equal(IssueStatus.Open, (await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.DedupeKey == missing)).Status);
        }
    }

    private MarketplaceJobProcessor Processor(AppDbContext db, IOrderPort orders) =>
        new(db, null!, null!, null!, null!, orders, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);

    private static RemoteOrder Renumbered(RemoteOrder order, string number) =>
        order with { ExternalOrderId = number, OrderNumber = number, Packages = order.Packages.Select(package => package with { ExternalPackageId = $"order:{number}" }).ToList() };

    private static RemoteOrder SampleOrder(string number)
    {
        var (result, _) = PttAvmHttpClient.SoapResponse(HttpStatusCode.OK, PttAvmAdapterTests.OrderListAnswer, PttAvmHttpClient.Orders);
        return PttAvmOrderMapper.Page(result!).Items.Single(x => x.ExternalOrderId == number);
    }

    private OperationalIssue Issue(Guid tenantId, string key, string code) => new() { Id = Guid.CreateVersion7(), TenantId = tenantId, DedupeKey = key, Code = code, Summary = "Test", Status = IssueStatus.Open, FirstSeenAt = fixture.Now.AddHours(-1), LastSeenAt = fixture.Now.AddHours(-1), OccurrenceCount = 1 };

    private static OrderLine Line(Guid tenantId, Guid orderId, string externalLineId) => new() { Id = Guid.CreateVersion7(), TenantId = tenantId, OrderId = orderId, ExternalLineId = externalLineId, Sku = "SKU", TitleSnapshot = "Ürün", RawStatus = "Delivered", OrderedQuantity = 1, ShippedQuantity = 1, DeliveredQuantity = 1, UnitPrice = 100, VatRate = 10, Version = 1 };

    private async Task<(Tenant Tenant, PlatformConnection Connection)> SeedAsync(string platformCode)
    {
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"audit-1114-{Guid.NewGuid():N}", DisplayName = "audit-1114", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platformCode, Environment = "PRODUCTION", DisplayName = platformCode, ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}" };
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        await db.SaveChangesAsync();
        return (tenant, connection);
    }

    // Answers an order read by number with the order the test gives, and records which orders were asked for.
    // A window read answers with the page the test gives (none: no window read expected).
    // windowAnswer, when given, answers the window reads in their order (a failure among them).
    private sealed class PttOrderPort(List<string> read, Func<string, RemoteOrder> answer, Func<AdapterPageResult<RemoteOrder>>? windowPage = null,
        Func<int, AdapterResult<AdapterPageResult<RemoteOrder>>>? windowAnswer = null) : IOrderPort
    {
        private int windowReads;

        public Task<AdapterResult<AdapterPageResult<RemoteOrder>>> PollAsync(AdapterContext context, OrderPollWindow window, AdapterPageRequest page, CancellationToken cancellationToken) =>
            windowAnswer is not null ? Task.FromResult(windowAnswer(windowReads++))
            : windowPage is null ? throw new NotSupportedException() : Task.FromResult(AdapterResult<AdapterPageResult<RemoteOrder>>.Success(windowPage(), null));
        public Task<AdapterResult<RemoteOrder>> GetAsync(AdapterContext context, string externalOrderId, CancellationToken cancellationToken)
        {
            read.Add(externalOrderId);
            return Task.FromResult(AdapterResult<RemoteOrder>.Success(answer(externalOrderId), null));
        }
        public Task<AdapterResult<PackageActionResult>> ExecutePackageActionAsync(AdapterContext context, PackageActionCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<IReadOnlyList<RemoteCargoCompany>>> GetChangeableCargoCompaniesAsync(AdapterContext context, string externalPackageId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<IReadOnlyList<RemotePackageableLine>>> GetPackageableLineItemsAsync(AdapterContext context, string externalLineItemId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<CreateOrderPackageResult>> CreateOrderPackageAsync(AdapterContext context, CreateOrderPackageCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<bool>> CreateCommonLabelAsync(AdapterContext context, CommonLabelRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<CommonLabelDocument>> GetCommonLabelAsync(AdapterContext context, string cargoTrackingNumber, CancellationToken cancellationToken, string format = "ZPL") => throw new NotSupportedException();
        public Task<AdapterResult<StageTestOrderResult>> CreateStageTestOrderAsync(AdapterContext context, string barcode, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
