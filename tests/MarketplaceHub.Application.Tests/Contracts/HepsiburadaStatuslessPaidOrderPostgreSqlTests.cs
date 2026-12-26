using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// The paid-order list carries Open and Unpacked orders. An item without any status used to be passed over in silence: the
// order is named in an issue and read by its number, and so is one with a status the panel does not know; one of another known
// status stays out as before.
[Collection("postgres-integration")]
public sealed class HepsiburadaStatuslessPaidOrderPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Start = JobGolden.Start;

    private static RemoteOrder Remote(string number, string? status) =>
        new(number, number, Start.AddHours(-3), Start.AddHours(-3), "TRY", 50m, 0m, 50m, "{\"customerFirstName\":\"Golden\"}", "{}", "{}",
            [new RemoteOrderLine($"{number}-1", "SKU-H1", null, "Ürün", 1m, 50m, 20m, status ?? "")], [], "{}")
        { LifecycleStatus = status };

    [Theory]
    [InlineData("Open", false)]
    [InlineData("Unpacked", false)]
    [InlineData("Packaged", false)]
    [InlineData("Delivered", false)]
    [InlineData("CancelledByMerchant", false)]
    [InlineData("CancelledBySomeoneNew", false)]
    [InlineData("Returned", false)]
    [InlineData("ClaimCreated", false)]
    [InlineData("OnHold", true)]
    [InlineData(null, true)]
    public void OnlyAStatusThePanelDoesNotKnowIsNamed(string? status, bool named)
    {
        var issues = HepsiburadaStatuslessOrders.HepsiburadaOrdersWithoutStatus([Remote("4000000006", status), Remote("4000000006", status)], Start);
        Assert.Equal(named ? ["4000000006"] : [], issues.Select(issue => issue.RereadOrderId));
        Assert.Empty(HepsiburadaStatuslessOrders.HepsiburadaOrdersWithoutStatus([Remote("4000000006", status)], Start.AddMonths(2)));
    }

    [PostgreSqlTheory]
    [InlineData(null, "durum bilgisi olmadan")]
    [InlineData("OnHold", "panelin tanımadığı bir durumla (OnHold)")]
    public async Task AnOrderListedWithoutAKnownStatusIsSaidAndReadByItsNumber(string? status, string said)
    {
        var run = new GoldenRun(fixture, "HEPSIBURADA");
        await run.SeedAsync();
        var port = new GoldenMarketplace();
        var read = new List<string>();
        var known = false;
        port.Answers["orders.Poll"] = _ => AdapterResult<AdapterPageResult<RemoteOrder>>.Success(new([Remote("4000000004", status), Remote("4000000005", "ClaimCreated")], null, false, 2));
        port.Answers["packages.Poll"] = _ => AdapterResult<AdapterPageResult<RemoteOrderPackage>>.Success(new([], null, false, 0));
        AdapterResult<RemoteOrder> Get(object?[] args)
        {
            read.Add((string)args[0]!);
            return known ? AdapterResult<RemoteOrder>.Success(Remote((string)args[0]!, "Open")) : AdapterResult<RemoteOrder>.Failure(GoldenMarketplace.Error(AdapterErrorClass.NotFound, "ORDER_NOT_FOUND", 404));
        }
        port.Answers["orders.Get"] = Get;
        port.Answers["orders.GetHinted"] = Get;

        for (var pass = 0; pass < 40 && read.Count == 0; pass++)
        {
            await run.RunAsync($"read-{pass}", MarketplaceJobTypes.HepsiburadaOrderSync, port, "{}", Guid.CreateVersion7());
            run.Clock.Advance(TimeSpan.FromMinutes(5));
        }

        Assert.All(read, number => Assert.Equal("4000000004", number));
        Assert.NotEmpty(read);
        await using (var db = fixture.CreateContext())
        {
            var issue = await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == run.Tenant.Id && x.Code == RefusedOrders.IssueCode);
            Assert.Contains("4000000004", issue.Summary, StringComparison.Ordinal);
            Assert.Contains(said, issue.Summary, StringComparison.Ordinal);
            Assert.False(await db.Orders.AnyAsync(x => x.TenantId == run.Tenant.Id));
        }

        // The read by number answers with the order and its status: it is stored and the issue closes.
        known = true;
        for (var pass = 0; pass < 40 && !await StoredAsync(run); pass++)
        {
            await run.RunAsync($"again-{pass}", MarketplaceJobTypes.HepsiburadaOrderSync, port, "{}", Guid.CreateVersion7());
            run.Clock.Advance(TimeSpan.FromHours(1));
        }
        await using (var db = fixture.CreateContext())
        {
            Assert.Equal("NEW", (await db.Orders.AsNoTracking().SingleAsync(x => x.TenantId == run.Tenant.Id)).DerivedStatus);
            Assert.False(await db.OrderQuarantine.AnyAsync(x => x.TenantId == run.Tenant.Id && x.Status != "RESOLVED"));
        }

        // The list goes on naming the order the panel now has the same way: no record opens and it is not read again.
        await using (var db = fixture.CreateContext())
            await db.OperationalIssues.Where(x => x.TenantId == run.Tenant.Id && x.Code == RefusedOrders.IssueCode).ExecuteDeleteAsync();
        read.Clear();
        for (var pass = 0; pass < 6; pass++)
        {
            await run.RunAsync($"stored-{pass}", MarketplaceJobTypes.HepsiburadaOrderSync, port, "{}", Guid.CreateVersion7());
            run.Clock.Advance(TimeSpan.FromMinutes(30));
        }
        await using (var db = fixture.CreateContext())
            Assert.False(await db.OperationalIssues.AnyAsync(x => x.TenantId == run.Tenant.Id && x.Code == RefusedOrders.IssueCode));
        Assert.Empty(read);
    }

    // The order's second line comes in a later read, without a status the panel knows. The order is in the panel, the line is not:
    // the order is named and read by its number. The record stays open until the line is in the panel, whichever read brings it; a read
    // by number without the line is made again only after a week.
    [PostgreSqlTheory]
    [InlineData(null, "first read")]
    [InlineData("OnHold", "first read")]
    [InlineData("OnHold", "next week's read")]
    [InlineData("OnHold", "list")]
    public async Task ALineTheStoredOrderIsShortOfIsReadByTheOrdersNumber(string? status, string broughtBy)
    {
        var run = new GoldenRun(fixture, "HEPSIBURADA");
        await run.SeedAsync();
        var port = new GoldenMarketplace();
        var read = 0;
        var first = Remote("4000000004", "Open");
        // The same product on the second line: only its line number tells it from the first.
        var second = first with { LifecycleStatus = status, Lines = [first.Lines[0] with { ExternalLineId = "4000000004-2", RawStatus = status ?? "" }] };
        var whole = first with { Lines = [first.Lines[0], second.Lines[0] with { RawStatus = "Open" }], GrossAmount = 100m, NetAmount = 100m };
        var detailHasIt = broughtBy == "first read";
        var listed = new List<RemoteOrder> { first };
        port.Answers["orders.Poll"] = _ => AdapterResult<AdapterPageResult<RemoteOrder>>.Success(new([.. listed], null, false, listed.Count));
        port.Answers["packages.Poll"] = _ => AdapterResult<AdapterPageResult<RemoteOrderPackage>>.Success(new([], null, false, 0));
        AdapterResult<RemoteOrder> Get(object?[] args)
        {
            read++;
            return AdapterResult<RemoteOrder>.Success(detailHasIt ? whole : first);
        }
        port.Answers["orders.Get"] = Get;
        port.Answers["orders.GetHinted"] = Get;
        async Task PassesAsync(string name, int count, int minutes = 10)
        {
            for (var pass = 0; pass < count; pass++)
            {
                await run.RunAsync($"{name}-{pass}", MarketplaceJobTypes.HepsiburadaOrderSync, port, "{}", Guid.CreateVersion7());
                run.Clock.Advance(TimeSpan.FromMinutes(minutes));
            }
        }
        async Task<OperationalIssue?> IssueAsync()
        {
            await using var db = fixture.CreateContext();
            return await db.OperationalIssues.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == run.Tenant.Id && x.Code == HepsiburadaStatuslessOrders.MissingLineCode);
        }

        // The first read takes the month day by day; the re-read list is read once it is through.
        await PassesAsync("first", 40);
        Assert.True(await StoredAsync(run));
        Assert.Null(await IssueAsync());

        // Only the second line is listed now: the first one was packaged meanwhile.
        listed[0] = second;
        await PassesAsync("second", 1);
        var issue = await IssueAsync();
        Assert.Equal(IssueStatus.Open, issue!.Status);
        Assert.Contains("4000000004 numaralı siparişin panelde olmayan ürününü (SKU-H1)", issue.Summary, StringComparison.Ordinal);

        await PassesAsync("read", 30);
        Assert.Equal(1, read);
        if (broughtBy != "first read")
        {
            // Read without the line: six more days of lists that name it open nothing again and read nothing, and its age does not close it.
            await PassesAsync("days", 24, minutes: 360);
            await using (var db = fixture.CreateContext())
                await new OperationalIssueRetentionService(db, run.Clock).ResolveStaleAsync(TimeSpan.Zero, CancellationToken.None);
            issue = await IssueAsync();
            Assert.Equal((IssueStatus.Open, 1, 1), (issue!.Status, issue.OpenCount, read));
            if (broughtBy == "list") listed[0] = whole;
            else detailHasIt = true;
            await PassesAsync("arrives", broughtBy == "list" ? 1 : 8, minutes: 360);
            Assert.Equal(broughtBy == "list" ? 1 : 2, read);
        }
        issue = await IssueAsync();
        Assert.Equal((IssueStatus.Resolved, 1), (issue!.Status, issue.OpenCount));
        await using (var db = fixture.CreateContext())
            Assert.Equal(2, await db.OrderLines.CountAsync(x => x.TenantId == run.Tenant.Id));
    }

    private async Task<bool> StoredAsync(GoldenRun run)
    {
        await using var db = fixture.CreateContext();
        return await db.Orders.AnyAsync(x => x.TenantId == run.Tenant.Id);
    }
}
