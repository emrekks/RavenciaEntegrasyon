using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The Returns page's "Aksiyon Bekleyen" card lists the platforms behind its number on hover: the summary's per-platform
// split is taken in the same loops as the tab count, so the platforms add up to the card, the tab badge and the rows the
// tab lists.
[Collection("postgres-integration")]
public sealed class ReturnActionRequiredPlatformsPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task The_platforms_add_up_to_the_tab_count_and_to_the_rows_the_tab_lists()
    {
        var tenantId = await SeedAsync();
        try
        {
            await using var db = fixture.CreateContext();
            var service = new MarketplaceSalesService(db, new CursorCodec(new EphemeralDataProtectionProvider(), TimeProvider.System), new ConfigurationBuilder().Build(), null!, null!, null!, null!, TimeProvider.System);

            var summary = await service.ReturnSummaryAsync(tenantId, new ReturnListQuery(), CancellationToken.None);
            var rows = await service.ReturnsAsync(tenantId, 50, null, new ReturnListQuery(Status: "ACTION_REQUIRED"), false, CancellationToken.None);
            var split = summary.ActionRequiredPlatforms!;

            Assert.Equal(5, summary.TabCounts["ACTION_REQUIRED"]);
            Assert.Equal(summary.TabCounts["ACTION_REQUIRED"], split.Values.Sum());
            Assert.Equal(rows.Items.Count, split.Values.Sum());
            Assert.Equal(new Dictionary<string, int> { ["TRENDYOL"] = 2, ["HEPSIBURADA"] = 1, ["N11"] = 2 }, split.ToDictionary(pair => pair.Key, pair => pair.Value));
            // A platform with none is not listed.
            Assert.DoesNotContain("PAZARAMA", split.Keys);
            Assert.Equal(split.Values.Sum(), rows.Items.Count(row => split.ContainsKey(row.PlatformCode)));

            // Under a platform filter the split and the tab count still agree.
            var n11 = await service.ReturnSummaryAsync(tenantId, new ReturnListQuery(Platforms: ["N11"]), CancellationToken.None);
            Assert.Equal(2, n11.TabCounts["ACTION_REQUIRED"]);
            Assert.Equal(new Dictionary<string, int> { ["N11"] = 2 }, n11.ActionRequiredPlatforms!.ToDictionary(pair => pair.Key, pair => pair.Value));
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    [PostgreSqlFact]
    public async Task A_tenant_without_waiting_returns_has_an_empty_split()
    {
        var tenantId = await SeedAsync(waiting: false);
        try
        {
            await using var db = fixture.CreateContext();
            var service = new MarketplaceSalesService(db, new CursorCodec(new EphemeralDataProtectionProvider(), TimeProvider.System), new ConfigurationBuilder().Build(), null!, null!, null!, null!, TimeProvider.System);
            var summary = await service.ReturnSummaryAsync(tenantId, new ReturnListQuery(), CancellationToken.None);
            Assert.Equal(0, summary.TabCounts["ACTION_REQUIRED"]);
            Assert.Empty(summary.ActionRequiredPlatforms!);
        }
        finally
        {
            await CleanupAsync(tenantId);
        }
    }

    // Trendyol 2, Hepsiburada 1 and n11 2 waiting claims (one n11 claim also has an accepted line, so it splits into an
    // accepted card and a waiting one), beside a requested and an approved claim that are not waiting.
    private async Task<Guid> SeedAsync(bool waiting = true)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"return-split-{Guid.NewGuid():N}", DisplayName = "return-split", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        var number = 0;
        foreach (var (code, name, status, raw, split) in new[]
        {
            ("TRENDYOL", "Trendyol", ReturnClaimStatus.ActionRequired, "WaitingInAction", false),
            ("TRENDYOL", "Trendyol", ReturnClaimStatus.ActionRequired, "WaitingInAction", false),
            ("HEPSIBURADA", "Hepsiburada", ReturnClaimStatus.ActionRequired, "WaitingInAction", false),
            ("N11", "n11", ReturnClaimStatus.ActionRequired, "WaitingInAction", false),
            ("N11", "n11", ReturnClaimStatus.ActionRequired, "WaitingInAction", true),
            ("HEPSIBURADA", "Hepsiburada", ReturnClaimStatus.Approved, "Accepted", false),
            ("PAZARAMA", "Pazarama", ReturnClaimStatus.Requested, "Requested", false)
        })
        {
            if (!waiting && status == ReturnClaimStatus.ActionRequired) continue;
            number++;
            var connection = db.PlatformConnections.Local.FirstOrDefault(x => x.TenantId == tenant.Id && x.PlatformCode == code)
                ?? new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = code, Environment = "PRODUCTION", DisplayName = name, ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1" };
            if (!db.PlatformConnections.Local.Contains(connection)) db.PlatformConnections.Add(connection);
            var order = new Order { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalOrderId = $"SPLIT-{number}", OrderNumber = $"SPLIT-{number}", Currency = "TRY", GrossAmount = 100m, NetAmount = 100m, OrderedAt = now, LastRemoteModifiedAt = now, CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "DELIVERED", CreatedAt = now, UpdatedAt = now, Version = 1 }.Derived();
            var orderLines = Enumerable.Range(0, 2).Select(j => new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = order.Id, ExternalLineId = $"SPLIT-{number}-{j}", Sku = $"SPLIT-{number}-{j}", TitleSnapshot = "Ürün", OrderedQuantity = 1, DeliveredQuantity = 1, ShippedQuantity = 1, UnitPrice = 50m, VatRate = 20m, RawStatus = "Delivered" }).ToList();
            var claim = new ReturnClaim { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, OrderId = order.Id, ExternalClaimId = $"split-claim-{number}", Status = status, RawStatus = raw, LastRemoteModifiedAt = now, CreatedAt = now, UpdatedAt = now, Version = 1 };
            db.Orders.Add(order);
            db.OrderLines.AddRange(orderLines);
            db.ReturnClaims.Add(claim);
            db.ReturnLines.Add(new ReturnLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ClaimId = claim.Id, OrderLineId = orderLines[0].Id, ExternalLineId = $"split-{number}-0", Quantity = 1m, RawStatus = split ? "Accepted" : raw });
            if (split) db.ReturnLines.Add(new ReturnLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ClaimId = claim.Id, OrderLineId = orderLines[1].Id, ExternalLineId = $"split-{number}-1", Quantity = 1m, RawStatus = "WaitingInAction" });
        }
        await db.SaveChangesAsync();
        return tenant.Id;
    }

    private async Task CleanupAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.ReturnDecisions.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnClaims.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OrderLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Orders.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(row => row.Id == tenantId).ExecuteDeleteAsync();
    }
}
