using System.Text.Json;
using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// 28-4: a notice a read opened about one record closes when a later read brings that record right, instead of staying open
// until the 30-day stale pass.
public sealed partial class PostgreSqlTenantIsolationTests
{
    [PostgreSqlFact]
    public async Task N11Return_ClosesItsUnmatchedLineNoticeOnceTheLineIsFound()
    {
        var (tenant, connection, _) = await SeedReadGuardConnectionAsync("n11-line-notice", "N11", "RETURNS");
        try
        {
            var order = await AddReturnReadOrderAsync(tenant.Id, connection.Id, "N11-1", """{"productId":"P-OTHER"}""");
            var claim = new RemoteReturnClaim("N11-CLAIM", "N11-1", "WaitingInAction", null, null, null, fixture.Now, [new RemoteReturnLine("N11-CLAIM", "", 1m, RawStatus: "WaitingInAction", ProductCode: "P-1")], "{}");
            var port = new QuarantineReturnPort([claim], []);

            Assert.True((await RunReadGuardJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ReturnSync, returns: port)).Succeeded);
            Assert.Equal(IssueStatus.Open, await ReturnReadIssueStatusAsync(tenant.Id, "N11_RETURN_LINE_UNMATCHED"));

            await using (var db = fixture.CreateContext())
                await db.OrderLines.Where(x => x.OrderId == order).ExecuteUpdateAsync(set => set.SetProperty(x => x.SourceSnapshotJson, """{"productId":"P-1"}"""));
            Assert.True((await RunReadGuardJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ReturnSync, """{"forceFull":true}""", returns: port)).Succeeded);
            Assert.Equal(IssueStatus.Resolved, await ReturnReadIssueStatusAsync(tenant.Id, "N11_RETURN_LINE_UNMATCHED"));
        }
        finally { await DeleteReturnReadTenantAsync(tenant.Id); }
    }

    [PostgreSqlFact]
    public async Task OrderPage_ClosesOnlyTheWebhookNoticesOfThePackagesItReadsWithoutTheSameComplaint()
    {
        var (tenant, connection, _) = await SeedReadGuardConnectionAsync("webhook-notice", "TRENDYOL", "ORDERS_HOT");
        try
        {
            await using (var db = fixture.CreateContext())
            {
                var recorder = new IssueRecorder(db);
                foreach (var key in new[] { "PKG-1:ORDER_PACKAGE_INVALID", "PKG-1:line-1:STILL", "PKG-10:ORDER_PACKAGE_INVALID" })
                    await recorder.RecordAsync(tenant.Id, $"order-webhook-contract:{connection.Id}:{key}", "ORDER_PACKAGE_INVALID", key, fixture.Now, CancellationToken.None);
                await db.SaveChangesAsync();
            }
            await using (var db = fixture.CreateContext())
            {
                var package = new RemotePackage("PKG-1", null, "Created", fixture.Now, null, null, []);
                var order = new RemoteOrder("TY-1", "TY-1", fixture.Now, fixture.Now, "TRY", 0m, 0m, 0m, "{}", "{}", "{}", [], [package], "{}");
                var ingestion = new OrderIngestionService(db, new IssueRecorder(db), new SyncCursorStore(db), fixture.TimeProvider, null, new JobRunContext());
                await ingestion.ResolveWebhookContractIssuesAsync(tenant.Id, connection.Id, new([order], null, false, Issues: [new AdapterPageIssue("STILL", "PKG-1:line-1", "hâlâ okunamıyor")]), CancellationToken.None);
                await db.SaveChangesAsync();
            }
            await using var check = fixture.CreateContext();
            var open = await check.OperationalIssues.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.Status == IssueStatus.Open).Select(x => x.Summary).OrderBy(x => x).ToListAsync();
            Assert.Equal(["PKG-10:ORDER_PACKAGE_INVALID", "PKG-1:line-1:STILL"], open.Order(StringComparer.Ordinal));
        }
        finally { await DeleteReturnReadTenantAsync(tenant.Id); }
    }

    // The whole way: a webhook brings the package its earlier notice could not read.
    [PostgreSqlFact]
    public async Task TrendyolWebhook_ClosesThePackagesEarlierNotice()
    {
        var (tenant, connection, _) = await SeedReadGuardConnectionAsync("webhook-notice-job", "TRENDYOL", "ORDERS_HOT");
        var raw = ContractFixture.Read("Trendyol/shipmentPackages-docs-sample.json");
        var packageId = MarketplaceHub.Infrastructure.Adapters.Trendyol.Mapping.TrendyolJsonMapper.Orders(raw).Items[0].Packages[0].ExternalPackageId;
        try
        {
            await using (var db = fixture.CreateContext())
            {
                await new IssueRecorder(db).RecordAsync(tenant.Id, $"order-webhook-contract:{connection.Id}:{packageId}:ORDER_PACKAGE_INVALID", "ORDER_PACKAGE_INVALID", "okunamadı", fixture.Now, CancellationToken.None);
                await db.SaveChangesAsync();
            }
            var payload = JsonSerializer.Serialize(new { rawJson = raw, externalMessageId = "ty-notice-1", resourceType = "ORDER" });
            var result = await RunReadGuardJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ForPlatform("TRENDYOL", MarketplaceJobTypes.WebhookIngest), payload);
            Assert.True(result.Succeeded, result.ErrorSummary);
            Assert.Equal(IssueStatus.Resolved, await ReturnReadIssueStatusAsync(tenant.Id, "ORDER_PACKAGE_INVALID"));
        }
        finally { await DeleteReturnReadTenantAsync(tenant.Id); }
    }

    private async Task<IssueStatus> ReturnReadIssueStatusAsync(Guid tenantId, string code)
    {
        await using var db = fixture.CreateContext();
        return (await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.Code == code)).Status;
    }

    private async Task<Guid> AddReturnReadOrderAsync(Guid tenantId, Guid connectionId, string number, string lineSnapshot)
    {
        var order = new Order
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = connectionId,
            ExternalOrderId = number,
            OrderNumber = number,
            Currency = "TRY",
            OrderedAt = fixture.Now.AddDays(-5),
            LastRemoteModifiedAt = fixture.Now.AddDays(-5),
            CustomerSnapshotJson = "{}",
            ShipmentAddressSnapshotJson = "{}",
            InvoiceAddressSnapshotJson = "{}",
            DerivedStatus = "DELIVERED",
            CreatedAt = fixture.Now,
            UpdatedAt = fixture.Now,
            Version = 1
        }.Derived();
        await using var db = fixture.CreateContext();
        db.Orders.Add(order);
        db.OrderLines.Add(new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenantId, OrderId = order.Id, ExternalLineId = $"{number}-L", Sku = $"{number}-SKU", TitleSnapshot = "Ürün", OrderedQuantity = 1, ShippedQuantity = 1, DeliveredQuantity = 1, UnitPrice = 50m, RawStatus = "Delivered", SourceSnapshotJson = lineSnapshot });
        await db.SaveChangesAsync();
        return order.Id;
    }

    private async Task DeleteReturnReadTenantAsync(Guid tenantId)
    {
        await using (var db = fixture.CreateContext())
        {
            await db.IntegrationJobs.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
            await db.ReturnLines.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
            await db.ReturnClaims.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
            await db.PackageLineAllocations.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
            await db.OrderStatusHistory.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
            await db.ShipmentPackages.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
            await db.OrderLines.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
            await db.Orders.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        }
        await DeleteReadGuardTenantAsync(tenantId);
    }
}
