using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// The safety net for splitting OrderIngestionService.UpsertOrderCore (9 Dec 2026): invented orders of every marketplace
// are stored step by step, as a page (UpsertOrders, the batch path) or one by one (UpsertOrder, the single-order path that
// saves itself), with a few rows changed by hand between steps to reach the branches a read alone does not (a package in
// manual review, unpacked by the panel, picked a moment ago). Every step pins what the run counted, re-read and noted for
// the bell, and how often the context saved; the end pins every row of the tenant (JobGolden.TablesAsync). The goldens
// were written by the code before the split and must not change, except shopify.golden.json step 5, which pinned a defect
// (the manual Shopify status row was moved, the append-only history refused the save of the page) and now shows the page stored.
[Collection("postgres-integration")]
public sealed class UpsertOrderCoreCharacterizationPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Now = JobGolden.Start;

    public static TheoryData<string> Scenarios => new(ScenarioNames);

    private static readonly string[] ScenarioNames =
    [
        "trendyol-lifecycle", "trendyol-terminal-conflict", "trendyol-split", "trendyol-placeholder", "trendyol-partial-cancel",
        "trendyol-microexport", "trendyol-claim-built", "trendyol-refusals", "trendyol-review-repairs", "trendyol-unreadable-lines",
        "trendyol-late-match", "hepsiburada-observations", "hepsiburada-lines", "hepsiburada-claims", "shopify", "n11-split",
        "pazarama-same-event", "pttavm-status-time-unknown"
    ];

    [PostgreSqlTheory]
    [MemberData(nameof(Scenarios))]
    public async Task AScenarioStoresTheSameRows(string scenario)
    {
        using var culture = JobGolden.InvariantCulture();
        var (platform, steps) = Scenario(scenario);
        var clock = new FrozenClock(Now);
        var (tenantId, connectionId, known) = await SeedAsync(platform);
        var runs = new List<object>();
        foreach (var (step, index) in steps.Select((step, index) => (step, index)))
        {
            var saves = new SaveCounter();
            await using var db = Context(clock, saves);
            if (step.Tweak is not null)
            {
                await step.Tweak(db, tenantId);
                continue;
            }
            var run = new JobRunContext { NewOrderNotices = true };
            var service = new OrderIngestionService(db, new IssueRecorder(db), new SyncCursorStore(db), clock, null, run);
            bool? accepted = null;
            // A step that throws (a save the context refuses) is part of what is pinned, not a test failure.
            string? error = null;
            try
            {
                if (step.Single is { } single) accepted = await service.UpsertOrder(tenantId, connectionId, single, CancellationToken.None);
                else await service.UpsertOrders(tenantId, connectionId, step.Page!, CancellationToken.None);
            }
            catch (InvalidOperationException exception)
            {
                error = $"{exception.GetType().Name}: {exception.Message}";
            }
            var externalIds = await db.Orders.AsNoTracking().Where(x => x.TenantId == tenantId).Select(x => new { x.Id, x.ExternalOrderId }).ToDictionaryAsync(x => x.Id, x => x.ExternalOrderId);
            List<string> Named(Dictionary<Guid, HashSet<Guid>> byConnection) =>
                [.. byConnection.Values.SelectMany(ids => ids).Select(id => externalIds.GetValueOrDefault(id, "?")).Order(StringComparer.Ordinal)];
            runs.Add(new
            {
                Step = index + 1,
                Mode = step.Single is not null ? "single" : "page",
                Accepted = accepted,
                Error = error,
                Saves = saves.Count,
                run.InsertedCount,
                run.UpdatedCount,
                run.SkippedCount,
                Reread = run.RereadOrderIds.Order(StringComparer.Ordinal).ToList(),
                NewOrders = Named(run.NewOrderIdsByConnection),
                Cancelled = Named(run.CancelledOrderIdsByConnection),
                PartlyCancelled = Named(run.PartlyCancelledOrderIdsByConnection),
                Pending = run.PendingOrderNotices.Select(notice => $"{notice.Kind}:{externalIds.GetValueOrDefault(notice.OrderId, "?")}").Order(StringComparer.Ordinal).ToList()
            });
        }
        await using var check = Context(clock, new SaveCounter());
        // Orders, lines and packages are named by their marketplace ids, so rows that differ only in which line or package
        // they point to are ordered the same way on every run.
        var orderNames = await check.Orders.AsNoTracking().Where(x => x.TenantId == tenantId).ToDictionaryAsync(x => x.Id, x => x.ExternalOrderId);
        foreach (var (id, externalId) in orderNames) known[id] = $"order:{externalId}";
        foreach (var line in await check.OrderLines.AsNoTracking().Where(x => x.TenantId == tenantId).ToListAsync())
            known[line.Id] = $"line:{orderNames[line.OrderId]}/{line.ExternalLineId}";
        foreach (var package in await check.ShipmentPackages.AsNoTracking().Where(x => x.TenantId == tenantId).ToListAsync())
            known[package.Id] = $"package:{orderNames[package.OrderId]}/{package.ExternalPackageId}";
        JobGolden.Matches($"OrderUpserts/{scenario}.golden.json", new { Runs = runs, Tables = await JobGolden.TablesAsync(check, tenantId, known) }, known);
    }

    // A Shopify status set by hand holds while the marketplace status stays the one it was set against. The marketplace
    // touching the order meanwhile used to move the manual row's time, which the append-only history refuses: the save of
    // the whole page failed. Now the page is stored, the order keeps the panel's status, and the manual row stays as it
    // was while a new row repeats it at the marketplace's time (once per marketplace change).
    [PostgreSqlFact]
    public async Task AManualShopifyStatusIsKeptByANewRowWhenTheMarketplaceTouchesTheOrder()
    {
        var clock = new FrozenClock(Now);
        var (tenantId, connectionId, _) = await SeedAsync("SHOPIFY");
        RemoteOrderLine[] lines = [Line("S1", "SKU-A", 1m, price: 150m), Line("S2", "SKU-B", 1m, price: 50m)];
        async Task Read(RemoteOrder[] page)
        {
            await using var db = Context(clock, new SaveCounter());
            await new OrderIngestionService(db, new IssueRecorder(db), new SyncCursorStore(db), clock, null, new JobRunContext { NewOrderNotices = true })
                .UpsertOrders(tenantId, connectionId, page, CancellationToken.None);
        }
        async Task<List<OrderStatusHistory>> History()
        {
            await using var db = Context(clock, new SaveCounter());
            return await db.OrderStatusHistory.AsNoTracking().Where(x => x.TenantId == tenantId).OrderBy(x => x.RecordedAt).ThenBy(x => x.Id).ToListAsync();
        }
        async Task<string> StatusOf(string externalOrderId)
        {
            await using var db = Context(clock, new SaveCounter());
            return await db.Orders.AsNoTracking().Where(x => x.TenantId == tenantId && x.ExternalOrderId == externalOrderId).Select(x => x.DerivedStatus).SingleAsync();
        }
        RemoteOrder Touched(DateTimeOffset at, string packageStatus = "UNFULFILLED") =>
            Order("SH1", at, lines, Pkg("SP1", packageStatus, at, Alloc("S1", 1m), Alloc("S2", 1m)));

        await Read([Touched(H(-10))]);
        var manual = new OrderStatusHistory { Id = Guid.CreateVersion7(), TenantId = tenantId, OrderId = default, CanonicalStatus = "DELIVERED", RawStatus = ShopifyManualStatusPolicy.RawStatusPrefix + "DELIVERED", SourceEventId = ShopifyManualStatusPolicy.SourceEventId("NEW", "manual-1"), OccurredAt = H(-8.5), RecordedAt = H(-8.5) };
        await using (var db = Context(clock, new SaveCounter()))
        {
            manual.OrderId = (await db.Orders.SingleAsync(x => x.TenantId == tenantId && x.ExternalOrderId == "SH1")).Id;
            db.OrderStatusHistory.Add(manual);
            await db.SaveChangesAsync();
        }
        var before = await History();

        // The marketplace changed the order later without changing its status; another order is on the same page.
        await Read([Touched(H(-8)), Order("SH2", H(-8), [Line("S3", "SKU-C", 1m)], Pkg("SP2", "UNFULFILLED", H(-8), Alloc("S3", 1m)))]);

        Assert.Equal("DELIVERED", await StatusOf("SH1"));
        Assert.Equal("NEW", await StatusOf("SH2"));
        var after = await History();
        // Nothing the history held was changed or removed.
        foreach (var row in before)
        {
            var kept = Assert.Single(after, x => x.Id == row.Id);
            Assert.Equal((row.CanonicalStatus, row.RawStatus, row.SourceEventId, row.OccurredAt, row.RecordedAt), (kept.CanonicalStatus, kept.RawStatus, kept.SourceEventId, kept.OccurredAt, kept.RecordedAt));
        }
        var added = after.Where(x => before.All(old => old.Id != x.Id) && x.RawStatus.StartsWith(ShopifyManualStatusPolicy.RawStatusPrefix, StringComparison.Ordinal)).ToList();
        var repeat = Assert.Single(added);
        Assert.Equal(("DELIVERED", manual.OrderId, H(-8)), (repeat.CanonicalStatus, repeat.OrderId, repeat.OccurredAt));
        Assert.Equal("NEW", ShopifyManualStatusPolicy.RemoteStatusAt(repeat.SourceEventId));
        Assert.DoesNotContain(ShopifyManualStatusPolicy.KeySuffix("manual-1"), repeat.SourceEventId, StringComparison.Ordinal);

        // The same read again adds nothing; a later touch adds one more row.
        await Read([Touched(H(-8))]);
        Assert.Equal(after.Count, (await History()).Count);
        await Read([Touched(H(-7))]);
        Assert.Equal(after.Count + 1, (await History()).Count);
        Assert.Equal("DELIVERED", await StatusOf("SH1"));

        // The marketplace's own status change ends it: the order follows the marketplace again, and no manual row is added.
        var manualRows = (await History()).Count(x => x.RawStatus.StartsWith(ShopifyManualStatusPolicy.RawStatusPrefix, StringComparison.Ordinal));
        await Read([Touched(H(-6), "PROCESSING")]);
        Assert.Equal("PROCESSING", await StatusOf("SH1"));
        Assert.Equal(manualRows, (await History()).Count(x => x.RawStatus.StartsWith(ShopifyManualStatusPolicy.RawStatusPrefix, StringComparison.Ordinal)));
    }

    private AppDbContext Context(TimeProvider clock, SaveCounter saves) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")).AddInterceptors(saves).Options, clock);

    private sealed class SaveCounter : SaveChangesInterceptor
    {
        public int Count { get; private set; }

        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
        {
            Count++;
            return result;
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Count++;
            return ValueTask.FromResult(result);
        }
    }

    private sealed record Step(IReadOnlyList<RemoteOrder>? Page = null, RemoteOrder? Single = null, Func<AppDbContext, Guid, Task>? Tweak = null);

    private static Step Page(params RemoteOrder[] orders) => new(Page: orders);
    private static Step One(RemoteOrder order) => new(Single: order);
    private static Step Tweak(Func<AppDbContext, Guid, Task> tweak) => new(Tweak: tweak);

    private static DateTimeOffset H(double hours) => Now.AddHours(hours);

    private static RemoteOrderLine Line(string id, string sku, decimal quantity, decimal price = 100m, string status = "Created", decimal cancelled = 0m, string snapshot = "{}", decimal? vat = 20m) =>
        new(id, sku, $"BC-{sku}", $"Ürün {sku}", quantity, price, vat, status, snapshot, cancelled);

    private static RemotePackageAllocation Alloc(string line, decimal active, decimal cancelled = 0m, decimal shipped = 0m, decimal delivered = 0m, decimal returned = 0m) =>
        new(line, active, cancelled, shipped, delivered, returned);

    private static RemotePackage Pkg(string id, string status, DateTimeOffset at, params RemotePackageAllocation[] allocations) =>
        new(id, null, status, at, null, null, allocations, allocations.Sum(x => x.AllocatedQuantity) * 100m, 0m, allocations.Sum(x => x.AllocatedQuantity) * 100m);

    private static RemoteOrder Order(string id, DateTimeOffset modified, RemoteOrderLine[] lines, params RemotePackage[] packages)
    {
        var gross = lines.Sum(line => line.Quantity * line.UnitPrice);
        return new RemoteOrder(id, $"NO-{id}", H(-48), modified, "TRY", gross, 0m, gross, "{\"customer\":\"Deneme\"}", "{\"city\":\"İstanbul\"}", "{\"city\":\"İstanbul\"}", lines, packages, "{}", ShipmentDueAt: H(24));
    }

    private static Func<AppDbContext, Guid, Task> SetPackage(string externalPackageId, ShipmentPackageStatus status, string? rawStatus = null) => async (db, tenantId) =>
    {
        var package = await db.ShipmentPackages.SingleAsync(x => x.TenantId == tenantId && x.ExternalPackageId == externalPackageId);
        package.Status = status;
        if (rawStatus is not null) package.RawStatus = rawStatus;
        await db.SaveChangesAsync();
    };

    private static (string Platform, IReadOnlyList<Step> Steps) Scenario(string name)
    {
        RemoteOrderLine[] twoLines = [Line("L1", "SKU-A", 2m), Line("L2", "SKU-B", 1m)];
        switch (name)
        {
            case "trendyol-lifecycle":
                {
                    RemoteOrder At(DateTimeOffset modified, RemotePackage package) => Order("TY1", modified, twoLines, package);
                    var created = Pkg("P1", "Created", H(-10), Alloc("L1", 2m), Alloc("L2", 1m));
                    var shipped = Pkg("P1", "Shipped", H(-8), Alloc("L1", 2m, shipped: 2m), Alloc("L2", 1m, shipped: 1m)) with { CargoProviderExternalId = "YK", CargoTrackingNumber = "TRK-1", CargoBarcode = " BAR-1 " };
                    return ("TRENDYOL",
                    [
                        Page(At(H(-10), created)),
                        Page(At(H(-10), created)),
                        Page(At(H(-9), Pkg("P1", "Picking", H(-9), Alloc("L1", 2m), Alloc("L2", 1m)))),
                        Page(At(H(-8), shipped)),
                        Page(At(H(-8), shipped with { CargoTrackingNumber = "TRK-2" })),
                        Page(At(H(-7), Pkg("P1", "Delivered", H(-7), Alloc("L1", 2m, shipped: 2m, delivered: 2m), Alloc("L2", 1m, shipped: 1m, delivered: 1m)))),
                        Page(At(H(-9.5), Pkg("P1", "Picking", H(-9.5), Alloc("L1", 2m), Alloc("L2", 1m)) with { CargoProviderExternalId = "MNG" })),
                        Page(At(H(-6), created with { OccurredAt = H(-6), CargoTrackingNumber = "TRK-3" })),
                        Page(At(H(-5.5), created with { OccurredAt = H(-6), CargoTrackingNumber = "TRK-4" })),
                        One(At(H(-5), Pkg("P1", "Returned", H(-5), Alloc("L1", 2m, shipped: 2m, delivered: 2m, returned: 1m), Alloc("L2", 1m, shipped: 1m, delivered: 1m)))),
                        One(At(H(-5), Pkg("P1", "Returned", H(-5), Alloc("L1", 2m, shipped: 2m, delivered: 2m, returned: 1m), Alloc("L2", 1m, shipped: 1m, delivered: 1m))))
                    ]);
                }
            case "trendyol-terminal-conflict":
                return ("TRENDYOL",
                [
                    Page(Order("TY2", H(-10), twoLines, Pkg("P2", "Created", H(-10), Alloc("L1", 2m), Alloc("L2", 1m)))),
                    Page(Order("TY2", H(-8), twoLines, Pkg("P2", "Delivered", H(-8), Alloc("L1", 2m, shipped: 2m, delivered: 2m), Alloc("L2", 1m, shipped: 1m, delivered: 1m)))),
                    One(Order("TY2", H(-6), [Line("L1", "SKU-A", 2m, cancelled: 2m), Line("L2", "SKU-B", 1m, cancelled: 1m)], Pkg("P2", "Cancelled", H(-6), Alloc("L1", 0m, 2m), Alloc("L2", 0m, 1m)))),
                    One(Order("TY2", H(-4), [Line("L1", "SKU-A", 2m, cancelled: 2m), Line("L2", "SKU-B", 1m, cancelled: 1m)], Pkg("P2", "Cancelled", H(-4), Alloc("L1", 0m, 2m), Alloc("L2", 0m, 1m))))
                ]);
            case "trendyol-split":
                {
                    RemoteOrderLine[] lines = [Line("L1", "SKU-A", 1m), Line("L2", "SKU-B", 1m)];
                    var parent = Pkg("P10", "UnPacked", H(-9), Alloc("L1", 1m), Alloc("L2", 1m));
                    var first = Pkg("P11", "Created", H(-9), Alloc("L1", 1m)) with { OriginExternalPackageId = "P10" };
                    var second = Pkg("P12", "Created", H(-9), Alloc("L2", 1m)) with { OriginExternalPackageId = "P10" };
                    return ("TRENDYOL",
                    [
                        Page(Order("TY3", H(-10), lines, Pkg("P10", "Created", H(-10), Alloc("L1", 1m), Alloc("L2", 1m)))),
                        Page(Order("TY3", H(-9), lines, parent, first, second)),
                        Page(Order("TY3", H(-8.5), lines, parent with { OccurredAt = H(-8.5) })),
                        One(Order("TY3", H(-8.5), lines, parent with { OccurredAt = H(-8.5) })),
                        Page(Order("TY3", H(-8), lines, first with { RawStatus = "Shipped", OccurredAt = H(-8), Allocations = [Alloc("L1", 1m, shipped: 1m)] })),
                        One(Order("TY3", H(-7), [Line("L1", "SKU-A", 1m), Line("L2", "SKU-B", 1m, cancelled: 1m)], second with { RawStatus = "Cancelled", OccurredAt = H(-7), Allocations = [Alloc("L2", 0m, 1m)] }))
                    ]);
                }
            case "trendyol-placeholder":
                return ("TRENDYOL",
                [
                    Page(Order("TY4", H(-10), [Line("L1", "SKU-A", 1m)], Pkg("0", "Awaiting", H(-10), Alloc("L1", 1m)))),
                    Page(Order("TY4", H(-9), [Line("L1", "SKU-A", 1m)], Pkg("P20", "Created", H(-9), Alloc("L1", 1m)))),
                    Page(Order("TY4", H(-8), [Line("L1", "SKU-A", 1m)], Pkg("0", "Awaiting", H(-8), Alloc("L1", 1m)), Pkg("P20", "Picking", H(-8), Alloc("L1", 1m))))
                ]);
            case "trendyol-partial-cancel":
                return ("TRENDYOL",
                [
                    Page(Order("TY5", H(-10), twoLines, Pkg("P30", "Created", H(-10), Alloc("L1", 2m), Alloc("L2", 1m)))),
                    Page(Order("TY5", H(-9), [Line("L1", "SKU-A", 2m, cancelled: 1m), Line("L2", "SKU-B", 1m)], Pkg("P30", "Created", H(-9), Alloc("L1", 1m, 1m), Alloc("L2", 1m)))),
                    Page(Order("TY5", H(-8), [Line("L1", "SKU-A", 2m, cancelled: 2m), Line("L2", "SKU-B", 1m, cancelled: 1m)], Pkg("P30", "Cancelled", H(-8), Alloc("L1", 0m, 2m), Alloc("L2", 0m, 1m))))
                ]);
            case "trendyol-microexport":
                return ("TRENDYOL",
                [
                    Page(Order("TY6", H(-10), [Line("L1", "SKU-A", 1m)], Pkg("P40", "Created", H(-10), Alloc("L1", 1m))) with { StoreFrontCode = "SA", Currency = "SAR" }),
                    Page(Order("TY6", H(-9), [Line("L1", "SKU-A", 1m)], Pkg("P40", "Picking", H(-9), Alloc("L1", 1m))) with { StoreFrontCode = "AZ", Currency = "SAR" }),
                    Page(Order("TY7", H(-9), [Line("L1", "SKU-C", 1m)], Pkg("P41", "Created", H(-9), Alloc("L1", 1m))) with { StoreFrontCode = "  " })
                ]);
            case "trendyol-claim-built":
                {
                    var claimSnapshot = "{\"_ravenciaReadModelSource\":\"RETURN_CLAIM\",\"claimId\":\"C-1\"}";
                    return ("TRENDYOL",
                    [
                        Page(Order("TY8", H(-2), [Line("L1", "SKU-A", 1m)], Pkg("P50", "Undelivered", H(-2), Alloc("L1", 1m, shipped: 1m))) with { CustomerSnapshotJson = claimSnapshot }),
                        Page(Order("TY8", H(-20), [Line("L1", "SKU-A", 1m), Line("L2", "SKU-B", 1m)], Pkg("P50", "Returned", H(-20), Alloc("L1", 1m, shipped: 1m, returned: 1m), Alloc("L2", 1m, shipped: 1m)))),
                        Page(Order("TY8", H(-30), [Line("L1", "SKU-A", 1m), Line("L2", "SKU-B", 1m)], Pkg("P50", "Shipped", H(-30), Alloc("L1", 1m, shipped: 1m), Alloc("L2", 1m, shipped: 1m)) with { CargoTrackingNumber = "TRK-OLD", CargoBarcode = "BAR-OLD" }))
                    ]);
                }
            case "trendyol-refusals":
                return ("TRENDYOL",
                [
                    Page(Order("TY10", H(-10), [Line("L1", "SKU-A", 1m)])),
                    One(Order("TY10", H(-10), [Line("L1", "SKU-A", 1m)])),
                    Page(Order("TY11", H(-10), [Line("L1", "SKU-A", 1m), Line("L1", "SKU-B", 1m)], Pkg("P61", "Created", H(-10), Alloc("L1", 1m)))),
                    One(Order("TY11", H(-10), [Line("L1", "SKU-A", -1m)], Pkg("P61", "Created", H(-10), Alloc("L1", 1m)))),
                    Page(Order("TY12", H(-10), twoLines, Pkg("P62", "Created", H(-10), Alloc("L1", 2m)))),
                    One(Order("TY12", H(-10), twoLines, Pkg("P62", "Created", H(-10), Alloc("L1", 2m)))),
                    Page(Order("TY13", H(-10), twoLines, Pkg("P63", "Created", H(-10), Alloc("L1", 3m), Alloc("L2", 1m)))),
                    One(Order("TY13", H(-10), twoLines, Pkg("P63", "Created", H(-10), Alloc("L1", 3m), Alloc("L2", 1m)))),
                    Page(Order("TY14", H(-10), twoLines, Pkg("P64", "Created", H(-10), Alloc("L1", 2m), Alloc("L2", 1m)))),
                    Page(Order("TY14", H(-9), twoLines, Pkg("P64", "Picking", H(-9), Alloc("L1", 2m), Alloc("L2", 1m), Alloc("LX", 1m)))),
                    Page(Order("TY14", H(-8), twoLines, Pkg("P64", "Picking", H(-8), Alloc("L1", 2m), Alloc("L2", 1m)), Pkg("P65", "Created", H(-8), Alloc("L1", 2m))))
                ]);
            case "trendyol-review-repairs":
                {
                    var created = Pkg("P70", "Created", H(-10), Alloc("L1", 2m), Alloc("L2", 1m));
                    return ("TRENDYOL",
                    [
                        Page(Order("TY20", H(-10), twoLines, created)),
                        Tweak(SetPackage("P70", ShipmentPackageStatus.ManualReview)),
                        Page(Order("TY20", H(-9.9), [Line("L1", "SKU-A", 2m, cancelled: 1m), Line("L2", "SKU-B", 1m)], created with { Allocations = [Alloc("L1", 1m, 1m), Alloc("L2", 1m)] })),
                        Tweak(SetPackage("P70", ShipmentPackageStatus.ReadyToShip, "ReadyToShip")),
                        One(Order("TY20", H(-9.8), twoLines, created)),
                        Tweak(SetPackage("P70", ShipmentPackageStatus.OnHold, "Awaiting")),
                        Page(Order("TY20", H(-9), twoLines, Pkg("P70", "Awaiting", H(-9), Alloc("L1", 2m), Alloc("L2", 1m)))),
                        Tweak(async (db, tenantId) =>
                        {
                            var package = await db.ShipmentPackages.SingleAsync(x => x.TenantId == tenantId && x.ExternalPackageId == "P70");
                            package.Status = ShipmentPackageStatus.Processing;
                            package.RawStatus = "Picking";
                            db.OrderStatusHistory.Add(new OrderStatusHistory { Id = Guid.CreateVersion7(), TenantId = tenantId, OrderId = package.OrderId, PackageId = package.Id, CanonicalStatus = "PROCESSING", RawStatus = PackageIngestionSafety.InstantPickingRawStatus, SourceEventId = "panel-picking:P70", OccurredAt = Now.AddMinutes(-5), RecordedAt = Now.AddMinutes(-5) });
                            await db.SaveChangesAsync();
                        }),
                        Page(Order("TY20", H(-4), twoLines, Pkg("P70", "Created", H(-4), Alloc("L1", 2m), Alloc("L2", 1m)) with { CargoTrackingNumber = "TRK-ECHO" })),
                        One(Order("TY20", H(-3.5), twoLines, Pkg("P70", "Created", H(-3.5), Alloc("L1", 2m), Alloc("L2", 1m)))),
                        Tweak(SetPackage("P70", ShipmentPackageStatus.Cancelled, ShipmentPackageSupersession.LocallyUnpackedRawStatus)),
                        Page(Order("TY20", H(-3), twoLines, Pkg("P70", "Shipped", H(-3), Alloc("L1", 2m, shipped: 2m), Alloc("L2", 1m, shipped: 1m)), Pkg("P71", "Created", H(-3), Alloc("L1", 2m), Alloc("L2", 1m))))
                    ]);
                }
            case "trendyol-unreadable-lines":
                return ("TRENDYOL",
                [
                    Page(Order("TY30", H(-10), [Line("L1", "SKU-A", 1m)], Pkg("P80", "Created", H(-10), Alloc("L1", 1m)) with { UnreadableLineCount = 1 })),
                    Page(Order("TY30", H(-9), [Line("L1", "SKU-A", 1m)], Pkg("P80", "Created", H(-10), Alloc("L1", 1m)) with { UnreadableLineCount = 2 })),
                    Page(Order("TY30", H(-8), [Line("L1", "SKU-A", 1m), Line("L2", "SKU-B", 1m)], Pkg("P80", "Created", H(-10), Alloc("L1", 1m), Alloc("L2", 1m)) with { UnreadableLineCount = 0 })),
                    Page(Order("TY31", H(-10), [], Pkg("P81", "Created", H(-10)) with { UnreadableLineCount = 1 }))
                ]);
            case "trendyol-late-match":
                return ("TRENDYOL",
                [
                    Page(Order("TY40", H(-10), [Line("L1", "SKU-LATE", 1m), Line("L2", "SKU-A", 1m)], Pkg("P90", "Created", H(-10), Alloc("L1", 1m), Alloc("L2", 1m)))),
                    Tweak(async (db, tenantId) =>
                    {
                        AddVariant(db, tenantId, "SKU-LATE");
                        await db.SaveChangesAsync();
                    }),
                    Page(Order("TY40", H(-9), [Line("L1", "SKU-LATE", 1m), Line("L2", "SKU-A", 1m)], Pkg("P90", "Picking", H(-9), Alloc("L1", 1m), Alloc("L2", 1m)))),
                    Page(Order("TY41", H(-9), [Line("L1", "SKU-LATE", 1m)], Pkg("P91", "Created", H(-9), Alloc("L1", 1m)))),
                    One(Order("TY42", H(-9), [Line("L1", "SKU-LATE", 1m)], Pkg("P92", "Created", H(-9), Alloc("L1", 1m)))),
                    Page(Order("TY43", H(-9), [Line("K1", "SKU-B", 1m, snapshot: "{\"lineKey\":\"k1\"}")], Pkg("P93", "Created", H(-9), Alloc("K1", 1m)))),
                    Page(Order("TY43", H(-8), [Line("K1b", "SKU-B", 1m, snapshot: "{\"lineKey\":\"k1\"}")], Pkg("P93", "Picking", H(-8), Alloc("K1b", 1m))))
                ]);
            case "hepsiburada-observations":
                {
                    RemoteOrderLine[] lines = [Line("H1", "SKU-A", 2m, status: "Open"), Line("H2", "SKU-B", 1m, status: "Open")];
                    var observation = new RemotePackage("HP1", null, "InTransit", H(-8), "HBX", "TRK-HB", [], IsStatusObservation: true);
                    return ("HEPSIBURADA",
                    [
                        Page(Order("HB1", H(-10), lines, Pkg("HP1", "Packaged", H(-10), Alloc("H1", 2m), Alloc("H2", 1m)))),
                        One(Order("HB1", H(-8), [], observation)),
                        One(Order("HB1", H(-7), [], observation with { RawStatus = "Delivered", OccurredAt = H(-7) })),
                        Page(Order("HB1", H(-6.5), [], observation with { RawStatus = "Delivered", OccurredAt = H(-6.5) })),
                        One(Order("HB2", H(-6), [], new RemotePackage("HP2", null, "Packaged", H(-6), null, null, [], IsStatusObservation: true))),
                        Page(Order("HB2", H(-5.5), [Line("H3", "SKU-C", 1m, status: "Open")], Pkg("HP2", "Open", H(-12), Alloc("H3", 1m)))),
                        One(Order("HB2", H(-5), [], new RemotePackage("HP2", null, "Packaged", H(-5), null, null, [], IsStatusObservation: true))),
                        One(Order("HB2", H(-4), [], new RemotePackage("HP2", null, "Created", H(-4), null, null, [], IsStatusObservation: true))),
                        Page(Order("HB1", H(-20), [.. lines, Line("H9", "SKU-C", 1m, status: "Open")], Pkg("HP1", "Packaged", H(-20), Alloc("H1", 2m), Alloc("H2", 1m), Alloc("H9", 1m))))
                    ]);
                }
            case "hepsiburada-lines":
                {
                    var markedSnapshot = "{\"customer\":\"Deneme\",\"_ravenciaReadModelSource\":\"RETURN_CLAIM\"}";
                    return ("HEPSIBURADA",
                    [
                        Page(Order("HB10", H(-10), [Line("H10", "SKU-A", 2m, status: "Open", cancelled: 1m), Line("H11", "SKU-B", 1m, status: "Open")], Pkg("HP10", "Open", H(-10), Alloc("H10", 1m), Alloc("H11", 1m))) with { DiscountAmount = 30m, CustomerSnapshotJson = markedSnapshot }),
                        Page(Order("HB10", H(-12), [Line("H10", "SKU-A", 2m, status: "Open", cancelled: 2m), Line("H11", "SKU-B", 1m, status: "Open"), Line("H12", "SKU-C", 1m, status: "Open")], Pkg("HP10", "Open", H(-12), Alloc("H10", 0m, 2m), Alloc("H11", 1m), Alloc("H12", 1m)))),
                        Page(Order("HB10", H(-9), [Line("H10", "SKU-A", 2m, status: "Open", cancelled: 1m, snapshot: "{\"image\":\"a.jpg\"}"), Line("H11", "SKU-B", 1m, status: "Open", vat: null)], Pkg("HP10", "Packaged", H(-9), Alloc("H10", 1m, 1m), Alloc("H11", 1m))) with { DiscountAmount = 0m }),
                        Page(Order("HB11", H(-10), [Line("H20", "SKU-A", 1m, status: "Open")], Pkg("HP11", "Open", H(-10), Alloc("H20", 1m)) with { UnreadableLineCount = 1 }) with { GrossAmount = 250m, NetAmount = 250m }),
                        Page(Order("HB12", H(-10), [Line("H30", "SKU-A", 3m, status: "Open", cancelled: 1m)]) with { LifecycleStatus = "Open" }),
                        Page(Order("HB12", H(-9), [Line("H30", "SKU-A", 3m, status: "Cancelled", cancelled: 3m)]) with { LifecycleStatus = "Cancelled" })
                    ]);
                }
            case "hepsiburada-claims":
                return ("HEPSIBURADA",
                [
                    Page(Order("HB20", H(-10), [Line("H40", "SKU-A", 1m, status: "ClaimCreated")])),
                    Page(Order("HB21", H(-10), [Line("H41", "SKU-A", 1m, status: "Open")], Pkg("HP21", "Undelivered", H(-10), Alloc("H41", 1m, shipped: 1m))) with { LifecycleStatus = "Delivered" }),
                    Page(Order("HB22", H(-10), [Line("H42", "SKU-B", 1m, status: "Open")], Pkg("HP22", "Unpacked", H(-10), Alloc("H42", 1m)), Pkg("HP23", "Open", H(-10), Alloc("H42", 1m)) with { OriginExternalPackageId = "HP22" })),
                    Page(Order("HB23", H(-10), [Line("H43", "SKU-C", 1m, status: "Open")]) with { LifecycleStatus = "Mystery" })
                ]);
            case "shopify":
                {
                    RemoteOrderLine[] lines = [Line("S1", "SKU-A", 1m, price: 150m), Line("S2", "SKU-B", 1m, price: 50m)];
                    return ("SHOPIFY",
                    [
                        Page(Order("SH1", H(-10), lines, Pkg("SP1", "UNFULFILLED", H(-10), Alloc("S1", 1m), Alloc("S2", 1m)))),
                        Tweak(async (db, tenantId) =>
                        {
                            var order = await db.Orders.SingleAsync(x => x.TenantId == tenantId && x.ExternalOrderId == "SH1");
                            order.CustomerSnapshotJson = "{\"customer\":\"Deneme\",\"shopifyCsvImport\":{\"source\":\"SHOPIFY_CSV\",\"grossTotal\":210,\"netTotal\":190,\"discountAmount\":20,\"currency\":\"TRY\"}}"; order.Derived();
                            order.ShipmentAddressSnapshotJson = "{\"city\":\"İstanbul\",\"district\":\"Kadıköy\"}"; order.Derived();
                            foreach (var line in await db.OrderLines.Where(x => x.TenantId == tenantId && x.OrderId == order.Id).ToListAsync())
                                line.SourceSnapshotJson = "{\"shopifyCsvImport\":{\"source\":\"SHOPIFY_CSV\",\"title\":\"CSV Başlık\",\"sku\":\"CSV-SKU\",\"unitPrice\":75}}";
                            var package = await db.ShipmentPackages.SingleAsync(x => x.TenantId == tenantId && x.ExternalPackageId == "SP1");
                            package.Status = ShipmentPackageStatus.ManualReview;
                            await db.SaveChangesAsync();
                        }),
                        Page(Order("SH1", H(-9), [Line("S1", "SHOPIFY-LINE", 1m, price: 0m) with { Title = "Shopify ürünü" }, Line("S2", "SKU-B", 1m, price: 50m)], Pkg("SP1", "UNFULFILLED", H(-10), Alloc("S1", 1m), Alloc("S2", 1m))) with { GrossAmount = 0m, NetAmount = 0m }),
                        Tweak(async (db, tenantId) =>
                        {
                            var order = await db.Orders.SingleAsync(x => x.TenantId == tenantId && x.ExternalOrderId == "SH1");
                            db.OrderStatusHistory.Add(new OrderStatusHistory { Id = Guid.CreateVersion7(), TenantId = tenantId, OrderId = order.Id, CanonicalStatus = "DELIVERED", RawStatus = ShopifyManualStatusPolicy.RawStatusPrefix + "DELIVERED", SourceEventId = ShopifyManualStatusPolicy.SourceEventId("NEW", "manual-1"), OccurredAt = H(-8.5), RecordedAt = H(-8.5) });
                            await db.SaveChangesAsync();
                        }),
                        Page(Order("SH1", H(-8), lines, Pkg("SP1", "UNFULFILLED", H(-8), Alloc("S1", 1m), Alloc("S2", 1m)))),
                        One(Order("SH1", H(-7), lines, Pkg("SP1", "PROCESSING", H(-7), Alloc("S1", 1m), Alloc("S2", 1m)))),
                        One(Order("SH2", H(-7), [Line("S3", "SKU-C", 1m)], Pkg("SP2", "FULFILLMENT_FAILED", H(-7), Alloc("S3", 1m))))
                    ]);
                }
            case "n11-split":
                return ("N11",
                [
                    Page(Order("N1", H(-10), twoLines, Pkg("NP1", "Created", H(-10), Alloc("L1", 2m), Alloc("L2", 1m)))),
                    Page(Order("N1", H(-9), twoLines, Pkg("NP1", "UnPacked", H(-9), Alloc("L1", 2m), Alloc("L2", 1m)))),
                    Page(Order("N1", H(-8), twoLines, Pkg("NP2", "Created", H(-8), Alloc("L1", 2m)), Pkg("NP3", "Picking", H(-8), Alloc("L2", 1m)))),
                    Page(Order("N2", H(-10), [Line("L1", "SKU-C", 1m)])),
                    Page(Order("N3", H(-10), [], Pkg("NP4", "Created", H(-10)) with { UnreadableLineCount = 1 }))
                ]);
            case "pazarama-same-event":
                return ("PAZARAMA",
                [
                    Page(Order("PZ1", H(-10), twoLines, Pkg("ZP1", "Created", H(-10), Alloc("L1", 2m), Alloc("L2", 1m)))),
                    Page(Order("PZ1", H(-9), [Line("L1", "SKU-A", 2m), Line("L2", "SKU-B", 1m, cancelled: 1m)], Pkg("ZP1", "Created", H(-10), Alloc("L1", 2m), Alloc("L2", 0m, 1m)))),
                    Page(Order("PZ1", H(-8), twoLines, Pkg("ZP1", "CancelRequested", H(-8), Alloc("L1", 2m), Alloc("L2", 0m, 1m)))),
                    One(Order("PZ1", H(-7), twoLines, Pkg("ZP1", "Delivered", H(-7), Alloc("L1", 2m, shipped: 2m, delivered: 2m), Alloc("L2", 0m, 1m))))
                ]);
            case "pttavm-status-time-unknown":
                {
                    RemotePackage Ptt(string status, params RemotePackageAllocation[] allocations) => Pkg("TP1", status, H(-10), allocations) with { StatusTimeUnknown = true, CreatedBy = "seller" };
                    return ("PTTAVM",
                    [
                        Page(Order("PT1", H(-10), twoLines, Ptt("Created", Alloc("L1", 2m), Alloc("L2", 1m)))),
                        Page(Order("PT1", H(-9), twoLines, Ptt("Created", Alloc("L1", 2m), Alloc("L2", 0m, 1m)))),
                        Page(Order("PT1", H(-8), twoLines, Ptt("Shipped", Alloc("L1", 2m, shipped: 2m), Alloc("L2", 0m, 1m)) with { CargoProviderExternalId = "PTT", CargoTrackingNumber = "PTT-1" })),
                        One(Order("PT1", H(-7), twoLines, Ptt("Shipped", Alloc("L1", 2m, shipped: 2m), Alloc("L2", 0m, 1m)) with { CargoBarcode = "PB-1" }))
                    ]);
                }
            default:
                throw new ArgumentOutOfRangeException(nameof(name), name, null);
        }
    }

    private async Task<(Guid TenantId, Guid ConnectionId, Dictionary<Guid, string> Known)> SeedAsync(string platform)
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"upsert-{Guid.NewGuid():N}"[..30], DisplayName = "upsert-core", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = Now, UpdatedAt = Now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platform, Environment = "PRODUCTION", DisplayName = platform, ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}" };
        var known = new Dictionary<Guid, string> { [tenant.Id] = "tenant", [connection.Id] = "connection", [connection.PublicId] = "connection-public" };
        await using var db = fixture.CreateContext(new FrozenClock(Now));
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        foreach (var sku in new[] { "SKU-A", "SKU-B", "SKU-C" })
            foreach (var (id, name) in AddVariant(db, tenant.Id, sku)) known[id] = name;
        // The store's order read has completed once, so the bell's notices are raised (NewOrderNoticePolicy).
        db.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = NewOrderNoticePolicy.CaughtUpCursor, LastAttemptAt = Now.AddDays(-1), LastSliceAt = Now.AddDays(-1), LastSuccessAt = Now.AddDays(-1) });
        await db.SaveChangesAsync();
        return (tenant.Id, connection.Id, known);
    }

    private static IEnumerable<(Guid Id, string Name)> AddVariant(AppDbContext db, Guid tenantId, string sku)
    {
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenantId, Title = sku, Description = "", Status = ProductStatus.Active, CreatedAt = Now, UpdatedAt = Now };
        var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenantId, ProductId = product.Id, Sku = sku, SkuNormalized = CatalogKeyNormalizer.Key(sku), Barcode = $"BC-{sku}", BarcodeNormalized = CatalogKeyNormalizer.Key($"BC-{sku}"), OptionSignature = sku, CreatedAt = Now, UpdatedAt = Now };
        var inventory = new InventoryItem { Id = Guid.CreateVersion7(), TenantId = tenantId, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 10m, Available = 10m };
        db.Products.Add(product);
        db.ProductVariants.Add(variant);
        db.InventoryItems.Add(inventory);
        return [(product.Id, $"product:{sku}"), (variant.Id, $"variant:{sku}"), (inventory.Id, $"inventory:{sku}")];
    }
}
