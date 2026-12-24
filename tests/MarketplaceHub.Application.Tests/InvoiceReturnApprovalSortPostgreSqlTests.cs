using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Faturalar › İadeler › Sıralama "En Yeni / En Eski İade Onayları" (owner, 9 Dec 2026), on a real database: a row is dated
// by its order's latest return approval (InvoiceWorkspaceReader.OrderWorkspacePoolAsync); rows without one come last in
// either direction and the pages split the one order without a duplicate or a gap.
[Collection("postgres-integration")]
public sealed class InvoiceReturnApprovalSortPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task TheReturnsTabSortsByTheLatestApprovalAndPutsUndatedRowsLast()
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"ret-approval-{Guid.NewGuid():N}", DisplayName = "İade onay sıralaması", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };
        var marketplace = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "PRODUCTION", DisplayName = "Trendyol", ExternalStoreId = "ret-approval", Status = "ACTIVE", ApiVersion = "V1" };
        var orders = Enumerable.Range(0, 22).Select(index => NewOrder(tenant.Id, marketplace.Id, index)).ToList();
        var packages = orders.Select((order, index) => NewPackage(order, index)).ToList();
        var (multi, single, unfilled, waiting) = (orders[0], orders[1], orders[2], orders[3]);
        // An exchange made has an approval date on the Returns page, but no approved or completed claim: no date here.
        var exchange = NewClaim(orders[4], ReturnClaimStatus.Rejected, fixture.Now);
        (exchange.CustomerRequest, exchange.ResolvedWith) = (ReturnCustomerRequestPolicy.Change, ReturnCustomerRequestPolicy.Change);
        // The save fills each claim's ApprovedAt (ReturnCardColumns): without an approval record, its last change.
        var unfilledClaim = NewClaim(unfilled, ReturnClaimStatus.Approved, fixture.Now.AddDays(-4));
        var claims = new[]
        {
            // Two approved claims on one order: the later approval (1 day ago) dates the row, not the earlier one.
            NewClaim(multi, ReturnClaimStatus.Approved, fixture.Now.AddDays(-3)),
            NewClaim(multi, ReturnClaimStatus.Completed, fixture.Now.AddDays(-1)),
            NewClaim(single, ReturnClaimStatus.Approved, fixture.Now.AddDays(-2)),
            unfilledClaim,
            exchange,
            // A claim still waiting has no approval: the row has no date and is never given one.
            NewClaim(waiting, ReturnClaimStatus.Requested, fixture.Now)
        };
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(marketplace);
            seed.Orders.AddRange(orders);
            seed.ShipmentPackages.AddRange(packages);
            seed.ReturnClaims.AddRange(claims);
            // Every order sits in İadeler (moved there by hand, InvoiceReturnMove).
            seed.InvoiceReturnMoves.AddRange(orders.Select(order => new InvoiceReturnMove { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = order.Id, MovedByUserId = Guid.NewGuid(), MovedAt = fixture.Now }));
            await seed.SaveChangesAsync();
            // A claim whose card columns are not filled yet is dated as the Returns page dates it then.
            await seed.ReturnClaims.Where(claim => claim.Id == unfilledClaim.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(claim => claim.TabGroup, (string?)null).SetProperty(claim => claim.CardSplit, (bool?)null).SetProperty(claim => claim.ApprovedAt, (DateTimeOffset?)null));
        }
        try
        {
            await using var db = fixture.CreateContext();
            var service = NewBillingService(db);
            Task<InvoiceWorkspacePageView> Page(string sort, int page) =>
                service.WorkspacePageAsync(tenant.Id, new InvoiceWorkspacePageQuery(PageNumber: page, PageSize: 20, Tab: InvoiceNoInvoiceDuePolicy.ReturnsTab, Sort: sort), CancellationToken.None);
            var dated = new[] { multi.Id, single.Id, unfilled.Id };
            var undated = orders.Select(order => order.Id).Except(dated).ToHashSet();

            var newestFirst = await Page("RETURN_APPROVED_DESC", 1);
            var newestSecond = await Page("RETURN_APPROVED_DESC", 2);
            Assert.Equal((22, 2, 20, 2), (newestFirst.TotalCount, newestFirst.TotalPages, newestFirst.Items.Count, newestSecond.Items.Count));
            Assert.Equal(dated, newestFirst.Items.Take(3).Select(item => item.OrderId));
            Assert.All(newestFirst.Items.Skip(3).Concat(newestSecond.Items), item => Assert.Contains(item.OrderId, undated));
            Assert.Equal(22, newestFirst.Items.Concat(newestSecond.Items).Select(item => item.PackageId).Distinct().Count());

            var oldestFirst = await Page("return_approved_asc", 1);
            var oldestSecond = await Page("RETURN_APPROVED_ASC", 2);
            Assert.Equal(dated.AsEnumerable().Reverse(), oldestFirst.Items.Take(3).Select(item => item.OrderId));
            Assert.All(oldestFirst.Items.Skip(3).Concat(oldestSecond.Items), item => Assert.Contains(item.OrderId, undated));
            Assert.Equal(22, oldestFirst.Items.Concat(oldestSecond.Items).Select(item => item.PackageId).Distinct().Count());

            // The undated rows keep one order between requests (package id), so the pages are stable.
            Assert.Equal(newestSecond.Items.Select(item => item.PackageId), (await Page("RETURN_APPROVED_DESC", 2)).Items.Select(item => item.PackageId));
            // An unknown key keeps today's behaviour: the default order, not an error.
            Assert.Equal(22, (await Page("NO_SUCH_SORT", 1)).TotalCount);
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.IntegrationOutboxEvents.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.AuditLogs.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.InvoiceReturnMoves.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.ReturnClaims.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.ShipmentPackages.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.Orders.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.PlatformConnections.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.Tenants.Where(row => row.Id == tenant.Id).ExecuteDeleteAsync();
        }
    }

    private InvoicingBillingService NewBillingService(AppDbContext db)
    {
        var dataProtection = new EphemeralDataProtectionProvider();
        return InvoicingBillingServiceGraph.Create(db, new CursorCodec(dataProtection, fixture.TimeProvider), dataProtection, null!,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build(), fixture.TimeProvider, null!);
    }

    private Order NewOrder(Guid tenantId, Guid connectionId, int index) => new Order
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        ConnectionId = connectionId,
        ExternalOrderId = $"ret-approval-{index}",
        OrderNumber = $"ret-approval-{index}",
        Currency = "TRY",
        GrossAmount = 100m,
        NetAmount = 100m,
        // The newest order is the least recently approved one, so the approval order is not the order date's.
        OrderedAt = fixture.Now.AddDays(-10 + index * 0.1),
        LastRemoteModifiedAt = fixture.Now.AddDays(-10),
        CustomerSnapshotJson = "{}",
        ShipmentAddressSnapshotJson = "{}",
        InvoiceAddressSnapshotJson = "{}",
        DerivedStatus = "DELIVERED",
        CreatedAt = fixture.Now,
        UpdatedAt = fixture.Now,
        Version = 1
    }.Derived();

    private ShipmentPackage NewPackage(Order order, int index) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = order.TenantId,
        ConnectionId = order.ConnectionId,
        OrderId = order.Id,
        ExternalPackageId = $"ret-approval-package-{index}",
        GrossAmount = 100m,
        NetAmount = 100m,
        CargoProviderExternalId = "YKMP",
        Status = ShipmentPackageStatus.Delivered,
        RawStatus = "Delivered",
        StatusOccurredAt = fixture.Now.AddDays(-5 + index * 0.1),
        MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.NotInvoiced,
        CreatedAt = fixture.Now,
        UpdatedAt = fixture.Now,
        Version = 1
    };

    private ReturnClaim NewClaim(Order order, ReturnClaimStatus status, DateTimeOffset lastChange) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = order.TenantId,
        ConnectionId = order.ConnectionId,
        OrderId = order.Id,
        ExternalClaimId = $"claim-{Guid.NewGuid():N}",
        Status = status,
        RawStatus = status.ToString(),
        LastRemoteModifiedAt = lastChange,
        CreatedAt = fixture.Now,
        UpdatedAt = fixture.Now,
        Version = 1
    };
}
