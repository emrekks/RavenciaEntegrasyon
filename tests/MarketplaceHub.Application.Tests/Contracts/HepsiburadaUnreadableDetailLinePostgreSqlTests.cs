using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// A Hepsiburada order detail that lists a product line the panel cannot read (RemoteOrder.UnreadableLines). The detail names
// no packages and a package met in a status list judges no lines, so the order was stored short of the line without a word
// and could be invoiced for the rest. The line is counted on the package it names, or said on the order when it has none.
[Collection("postgres-integration")]
public sealed class HepsiburadaUnreadableDetailLinePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string OrderNumber = "4000000002";
    private static readonly DateTimeOffset Start = JobGolden.Start;

    private static RemoteOrder Remote(string[] lines, RemoteUnreadableLine[] unreadable, params RemotePackage[] packages) =>
        new(OrderNumber, OrderNumber, Start.AddDays(-2), Start.AddHours(-2), "TRY", 50m * lines.Length, 0m, 50m * lines.Length, "{\"customerFirstName\":\"Golden\"}", "{}", "{}",
            [.. lines.Select(id => new RemoteOrderLine(id, $"SKU-{id}", null, "Ürün", 1m, 50m, 20m, "Packaged"))], packages, "{}")
        { LifecycleStatus = "Packaged", UnreadableLines = unreadable };

    private static RemotePackage Shipped(string number) =>
        new(number, null, "Shipped", Start.AddHours(-1), "HepsiJet", $"TRK-{number}", [], CreatedBy: "HEPSIBURADA_STATUS_FEED", IsStatusObservation: true);

    private async Task StoreAsync(GoldenRun run, RemoteOrder order)
    {
        await using var db = fixture.CreateContext(new FrozenClock(Start));
        await run.Processor(db, new GoldenMarketplace()).UpsertOrders(run.Tenant.Id, run.Connection.Id, [order], CancellationToken.None);
    }

    [PostgreSqlFact]
    public async Task ALineTheDetailCouldNotReadIsCountedOnItsPackageUntilAReadBringsIt()
    {
        var run = new GoldenRun(fixture, "HEPSIBURADA");
        await run.SeedAsync();

        await StoreAsync(run, Remote(["H1"], [new("H2", "PKG-B"), new("H3", null)], Shipped("PKG-A"), Shipped("PKG-B")));

        await using (var db = fixture.CreateContext())
        {
            var counts = await db.ShipmentPackages.Where(x => x.TenantId == run.Tenant.Id).OrderBy(x => x.ExternalPackageId).Select(x => new { x.ExternalPackageId, x.UnreadableLineCount }).ToListAsync();
            // H2 on the package it names, H3 (no package named) on the order's first package.
            Assert.Equal([("PKG-A", 1), ("PKG-B", 1)], counts.Select(x => (x.ExternalPackageId, x.UnreadableLineCount)));
            var orderId = await db.Orders.Where(x => x.TenantId == run.Tenant.Id).Select(x => x.Id).SingleAsync();
            Assert.True(await InvoicePreIssueCheck.HasUnreadableLinesAsync(db, run.Tenant.Id, orderId, CancellationToken.None));
            Assert.Equal(2, await db.OperationalIssues.CountAsync(x => x.TenantId == run.Tenant.Id && x.Code == UnreadableOrderLines.IssueCode && x.Status != IssueStatus.Resolved));
        }

        // The order read again by its number, every line readable and no package listed.
        await StoreAsync(run, Remote(["H1", "H2", "H3"], []));

        await using (var db = fixture.CreateContext())
        {
            Assert.All(await db.ShipmentPackages.Where(x => x.TenantId == run.Tenant.Id).ToListAsync(), package => Assert.Equal(0, package.UnreadableLineCount));
            Assert.Equal(3, await db.OrderLines.CountAsync(x => x.TenantId == run.Tenant.Id));
            Assert.False(await db.OperationalIssues.AnyAsync(x => x.TenantId == run.Tenant.Id && x.Status != IssueStatus.Resolved));
        }
        // A later read that cannot read a line the panel already holds changes nothing: the line is not missing.
        await StoreAsync(run, Remote(["H1", "H3"], [new("H2", "PKG-B")]));
        await using (var db = fixture.CreateContext())
            Assert.All(await db.ShipmentPackages.Where(x => x.TenantId == run.Tenant.Id).ToListAsync(), package => Assert.Equal(0, package.UnreadableLineCount));
    }

    // A read older than the order does not clear the count by itself; one that brings the missing line does, whatever its time
    // (an order detail may carry no change time of its own, so the re-read is often the older one).
    [PostgreSqlFact]
    public async Task AnOlderReadClearsTheCountOnlyWhenItBringsTheMissingLine()
    {
        var run = new GoldenRun(fixture, "HEPSIBURADA");
        await run.SeedAsync();
        async Task<int> CountAsync()
        {
            await using var db = fixture.CreateContext();
            return await db.ShipmentPackages.Where(x => x.TenantId == run.Tenant.Id).Select(x => x.UnreadableLineCount).SingleAsync();
        }
        await StoreAsync(run, Remote(["H1"], [new("H2", "PKG-A")], Shipped("PKG-A")));
        Assert.Equal(1, await CountAsync());

        await StoreAsync(run, Remote(["H1"], []) with { LastModifiedAt = Start.AddHours(-5) });
        Assert.Equal(1, await CountAsync());

        await StoreAsync(run, Remote(["H1", "H2"], []) with { LastModifiedAt = Start.AddHours(-5) });
        Assert.Equal(0, await CountAsync());
    }

    // The missing line was cancelled meanwhile and brings no line: a cancellation is final, so the read that says it closes the
    // count although it is dated before the package's last move. A line still missing beside it stays counted.
    [PostgreSqlFact]
    public async Task AnOlderReadThatSaysTheMissingLineWasCancelledClearsItsCount()
    {
        var run = new GoldenRun(fixture, "HEPSIBURADA");
        await run.SeedAsync();
        async Task<(int Count, int OpenIssues)> StateAsync()
        {
            await using var db = fixture.CreateContext();
            return (await db.ShipmentPackages.Where(x => x.TenantId == run.Tenant.Id).Select(x => x.UnreadableLineCount).SingleAsync(),
                await db.OperationalIssues.CountAsync(x => x.TenantId == run.Tenant.Id && x.Code == UnreadableOrderLines.IssueCode && x.Status != IssueStatus.Resolved));
        }
        RemoteOrder Older(params RemoteUnreadableLine[] unreadable) => Remote(["H1"], unreadable) with { LastModifiedAt = Start.AddHours(-5) };
        await StoreAsync(run, Remote(["H1"], [new("H2", "PKG-A"), new("H3", "PKG-A")], Shipped("PKG-A")));
        Assert.Equal((2, 1), await StateAsync());

        await StoreAsync(run, Older(new("H2", null, Cancelled: true), new("H3", "PKG-A")));
        Assert.Equal((1, 1), await StateAsync());

        await StoreAsync(run, Older(new("H2", null, Cancelled: true), new("H3", null, Cancelled: true)));
        Assert.Equal((0, 0), await StateAsync());
    }

    // An older read settles only the lines it names: a cancelled line that was never missing, or one of two missing lines, does
    // not clear the count of a line the read says nothing about.
    [PostgreSqlTheory]
    [InlineData("H9")]
    [InlineData("H2")]
    public async Task AnOlderReadLowersTheCountByNoMoreThanTheLinesItSettles(string cancelled)
    {
        var run = new GoldenRun(fixture, "HEPSIBURADA");
        await run.SeedAsync();
        async Task<(int Count, int OpenIssues, bool Blocked)> StateAsync()
        {
            await using var db = fixture.CreateContext();
            var package = await db.ShipmentPackages.SingleAsync(x => x.TenantId == run.Tenant.Id);
            return (package.UnreadableLineCount,
                await db.OperationalIssues.CountAsync(x => x.TenantId == run.Tenant.Id && x.Code == UnreadableOrderLines.IssueCode && x.Status != IssueStatus.Resolved),
                await InvoicePreIssueCheck.HasUnreadableLinesAsync(db, run.Tenant.Id, package.OrderId, CancellationToken.None));
        }
        await StoreAsync(run, Remote(["H1"], [new("H2", "PKG-A"), new("H3", "PKG-A")], Shipped("PKG-A")));

        await StoreAsync(run, Remote(["H1"], [new(cancelled, null, Cancelled: true)]) with { LastModifiedAt = Start.AddHours(-5) });
        Assert.Equal((1, 1, true), await StateAsync());

        // The line the order already holds is not a missing one, cancelled or not.
        await StoreAsync(run, Remote(["H1"], [new("H1", null, Cancelled: true)]) with { LastModifiedAt = Start.AddHours(-5) });
        Assert.Equal((1, 1, true), await StateAsync());

        await StoreAsync(run, Remote(["H1", "H3"], []) with { LastModifiedAt = Start.AddHours(-5) });
        Assert.Equal((0, 0, false), await StateAsync());
    }

    // The same without a package, where the order's issue holds the count.
    [PostgreSqlFact]
    public async Task AnOlderReadClosesTheOrderIssueOnlyWhenEveryMissingLineIsSettled()
    {
        var run = new GoldenRun(fixture, "HEPSIBURADA");
        await run.SeedAsync();
        async Task<(IssueStatus Status, bool SaysTwo, bool SaysOne)> IssueAsync()
        {
            await using var db = fixture.CreateContext();
            var issue = await db.OperationalIssues.SingleAsync(x => x.TenantId == run.Tenant.Id && x.DedupeKey == UnreadableOrderLines.OrderIssueKey(run.Connection.Id, OrderNumber));
            return (issue.Status, issue.Summary.Contains(": 2 ürün", StringComparison.Ordinal), issue.Summary.Contains(": 1 ürün", StringComparison.Ordinal));
        }
        await StoreAsync(run, Remote(["H1"], [new("H2", null), new("H3", null)]));
        Assert.Equal((IssueStatus.Open, true, false), await IssueAsync());

        await StoreAsync(run, Remote(["H1"], []) with { LastModifiedAt = Start.AddHours(-5) });
        Assert.Equal((IssueStatus.Open, true, false), await IssueAsync());

        await StoreAsync(run, Remote(["H1"], [new("H2", null, Cancelled: true)]) with { LastModifiedAt = Start.AddHours(-5) });
        Assert.Equal((IssueStatus.Open, false, true), await IssueAsync());

        await StoreAsync(run, Remote(["H1", "H3"], []) with { LastModifiedAt = Start.AddHours(-5) });
        Assert.Equal(IssueStatus.Resolved, (await IssueAsync()).Status);
    }

    // The total Hepsiburada states stays while a line is missing: the known lines alone would understate it.
    [PostgreSqlFact]
    public async Task AnOrderWithoutAPackageKeepsItsStatedAmountWhileALineIsMissing()
    {
        var run = new GoldenRun(fixture, "HEPSIBURADA");
        await run.SeedAsync();

        await StoreAsync(run, Remote(["H1"], [new("H2", null)]) with { GrossAmount = 130m, NetAmount = 130m });

        await using var db = fixture.CreateContext();
        Assert.Equal((130m, 130m), await db.Orders.Where(x => x.TenantId == run.Tenant.Id).Select(x => new ValueTuple<decimal, decimal>(x.GrossAmount, x.NetAmount)).SingleAsync());
    }

    [PostgreSqlFact]
    public async Task AnOrderWithoutAPackageSaysItsMissingLineInAnIssue()
    {
        var run = new GoldenRun(fixture, "HEPSIBURADA");
        await run.SeedAsync();
        var key = UnreadableOrderLines.OrderIssueKey(run.Connection.Id, OrderNumber);

        await StoreAsync(run, Remote(["H1"], [new("H2", null)]));
        await using (var db = fixture.CreateContext())
        {
            var issue = await db.OperationalIssues.SingleAsync(x => x.TenantId == run.Tenant.Id && x.DedupeKey == key);
            Assert.Equal((UnreadableOrderLines.IssueCode, IssueStatus.Open), (issue.Code, issue.Status));
            Assert.Contains(OrderNumber, issue.Summary, StringComparison.Ordinal);
        }

        await StoreAsync(run, Remote(["H1", "H2"], []));
        await using (var db = fixture.CreateContext())
            Assert.Equal(IssueStatus.Resolved, (await db.OperationalIssues.SingleAsync(x => x.TenantId == run.Tenant.Id && x.DedupeKey == key)).Status);
    }
}
