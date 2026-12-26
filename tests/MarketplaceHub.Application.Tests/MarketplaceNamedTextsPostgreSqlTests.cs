using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Texts the owner reads about one marketplace's job name that marketplace, never Trendyol for all of them: the period an
// order history read is split into (the job detail's "Kapsam") and the warning of an open return the marketplace no
// longer knows.
[Collection("postgres-integration")]
public sealed class MarketplaceNamedTextsPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);

    // The windows are the ones the order readers walk (OrderReadService); Shopify pages through one query.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL", "En çok 14 günlük dönemler")]
    [InlineData("N11", "En çok 14 günlük dönemler")]
    [InlineData("PAZARAMA", "En çok 28 günlük dönemler")]
    [InlineData("PTTAVM", "En çok 35 günlük dönemler")]
    [InlineData("HEPSIBURADA", "24 saatlik dönemler")]
    [InlineData("SHOPIFY", "Dönemlere bölünmeden")]
    public async Task An_order_history_read_shows_the_period_of_its_own_marketplace(string platform, string window)
    {
        var (tenantId, connectionId) = await SeedStoreAsync(platform);
        foreach (var (type, full) in new[] { (MarketplaceJobTypes.OrderRecoverySync, false), (MarketplaceJobTypes.OrderSync, true) })
        {
            var payload = JsonSerializer.Serialize(new { connectionId, externalOrderId = (string?)null, full });
            var job = IntegrationJobFactory.New(new IntegrationJobRequest(tenantId, connectionId, MarketplaceJobTypes.ForPlatform(platform, type), payload,
                $"scan-text:{Guid.NewGuid():N}", $"scan-text-{Guid.NewGuid():N}", Now)
            { CreatedAt = Now });
            await using (var write = fixture.CreateContext())
            {
                write.IntegrationJobs.Add(job);
                await write.SaveChangesAsync();
            }

            await using var read = fixture.CreateContext();
            var scan = (await new JobOperationsService(read, new FixedClock(Now)).GetAsync(tenantId, job.Id, CancellationToken.None)).Value!.Scan!;
            Assert.Equal(("FULL", window), (scan.Mode, scan.Window));
        }
    }

    // L16-7: the 15-minute send of what has not gone yet reads nothing, so its detail never calls it a scan; a round of Stok ve Fiyat
    // Kontrolü shares the job type and is told by its key.
    [PostgreSqlTheory]
    [InlineData("stock-reconciliation", "QUICK", "Bekleyen stok ve fiyat gönderimi")]
    [InlineData(FullStockReconcilePolicy.DedupPrefix, "COMPREHENSIVE", "Stok ve fiyat kontrolü turu")]
    public async Task The_two_stock_and_price_jobs_are_told_apart(string key, string mode, string label)
    {
        var (tenantId, connectionId) = await SeedStoreAsync("TRENDYOL");
        var job = IntegrationJobFactory.New(new IntegrationJobRequest(tenantId, connectionId, MarketplaceJobTypes.StockReconciliation, "{}", $"{key}{Guid.NewGuid():N}", $"stock-text-{Guid.NewGuid():N}", Now) { CreatedAt = Now });
        await using (var write = fixture.CreateContext())
        {
            write.IntegrationJobs.Add(job);
            await write.SaveChangesAsync();
        }

        await using var read = fixture.CreateContext();
        var scan = (await new JobOperationsService(read, new FixedClock(Now)).GetAsync(tenantId, job.Id, CancellationToken.None)).Value!.Scan!;
        Assert.Equal((mode, label), (scan.Mode, scan.Label));
    }

    [PostgreSqlTheory]
    [InlineData("TRENDYOL", "Trendyol")]
    [InlineData("SHOPIFY", "Shopify")]
    [InlineData("PTTAVM", "PttAVM")]
    public async Task An_open_return_the_marketplace_does_not_know_is_reported_under_that_marketplace(string platform, string name)
    {
        var (tenantId, connectionId) = await SeedStoreAsync(platform);
        var order = new Order { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ExternalOrderId = "RET-ORDER", OrderNumber = "RET-ORDER", Currency = "TRY", GrossAmount = 100m, NetAmount = 100m, OrderedAt = Now.AddDays(-9), LastRemoteModifiedAt = Now.AddDays(-3), CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "DELIVERED", CreatedAt = Now, UpdatedAt = Now, Version = 1 }.Derived();
        var claim = new ReturnClaim { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, OrderId = order.Id, ExternalClaimId = "CLAIM-1", Status = ReturnClaimStatus.Requested, RawStatus = "Created", RequestedAt = Now.AddDays(-3), LastRemoteModifiedAt = Now.AddDays(-3), CreatedAt = Now.AddDays(-3), UpdatedAt = Now.AddDays(-3), Version = 1 };
        await using (var write = fixture.CreateContext())
        {
            write.Orders.Add(order);
            write.ReturnClaims.Add(claim);
            await write.SaveChangesAsync();
        }

        await using (var db = fixture.CreateContext())
        {
            var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, null!, null!, null!, new NoSuchReturn(), null!, null!, new ConfigurationBuilder().Build(), new FixedClock(Now));
            var result = await processor.ProcessAsync(tenantId, connectionId, MarketplaceJobTypes.ReturnStatusSync, "{}", "return-text", CancellationToken.None);
            Assert.Equal(JobCompletionKind.Succeeded, result.Kind);
        }

        await using var check = fixture.CreateContext();
        var issue = await check.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.Code == "REMOTE_RETURN_NOT_FOUND");
        Assert.Equal($"{name} açık iade talebini bulamadı; paneldeki iade durumu değiştirilmedi. İadeyi pazaryerinin kendi panelinden kontrol edin.", issue.Summary);
        Assert.Equal(ReturnClaimStatus.Requested, (await check.ReturnClaims.AsNoTracking().SingleAsync(x => x.Id == claim.Id)).Status);
    }

    private async Task<(Guid TenantId, Guid ConnectionId)> SeedStoreAsync(string platform)
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"named-{Guid.NewGuid():N}"[..30], DisplayName = "named texts", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = Now, UpdatedAt = Now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platform, Environment = "PRODUCTION", DisplayName = platform, ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1" };
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        await db.SaveChangesAsync();
        return (tenant.Id, connection.Id);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    // A marketplace that answers every single-claim read with "no such return".
    private sealed class NoSuchReturn : IReturnPort
    {
        public Task<AdapterResult<RemoteReturnClaim>> GetAsync(AdapterContext context, string externalReturnId, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<RemoteReturnClaim>.Failure(new(AdapterErrorClass.NotFound, "RETURN_NOT_FOUND", "yok", 404, null, null)));
        public Task<AdapterResult<AdapterPageResult<RemoteReturnClaim>>> PollAsync(AdapterContext context, ReturnPollWindow window, AdapterPageRequest page, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<IReadOnlyList<ReturnIssueReason>>> IssueReasonsAsync(AdapterContext context, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<ReturnActionResult>> ExecuteAsync(AdapterContext context, ReturnActionCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
