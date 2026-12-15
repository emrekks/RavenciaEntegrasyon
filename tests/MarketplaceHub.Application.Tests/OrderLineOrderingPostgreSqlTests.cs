using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The order list, the order detail, the returns list and the return detail give an order's lines in one order
// (OrderLineOrdering): marketplace line numbers by value, then text ids, then the line id. The lines are stored in the
// reverse order, one save each, and their own ids run against the rule, so neither the storage nor the id order can
// pass for it.
[Collection("postgres-integration")]
public sealed class OrderLineOrderingPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    // The rule's order; seeded back to front.
    private static readonly string[] RuleOrder = ["2", "10", "3389562511", "99999999999999999999999", "ABC", "abc"];

    [PostgreSqlFact]
    public async Task ListDetailAndReturns_GiveTheLinesInTheRuleOrder()
    {
        var seed = await SeedAsync();
        try
        {
            await using var db = fixture.CreateContext();
            var service = new MarketplaceSalesService(db, new CursorCodec(new EphemeralDataProtectionProvider(), TimeProvider.System),
                new ConfigurationBuilder().Build(), null!, null!, null!, null!, TimeProvider.System);
            var expected = RuleOrder.Select(key => seed.LineIds[key]).ToList();

            var list = await service.OrdersAsync(seed.TenantId, 50, 1, null, new OrderListQuery(), CancellationToken.None);
            var row = Assert.Single(list.Items);
            Assert.Equal(expected, row.Lines!.Select(line => line.Id));

            var detail = await service.OrderAsync(seed.TenantId, seed.OrderId, CancellationToken.None);
            Assert.Equal(expected, detail.Value!.Lines!.Select(line => line.Id));

            // The claim returns four of the lines; its return lines were stored back to front too.
            var returned = RuleOrder.Where(key => key != "10" && key != "ABC").Select(key => seed.LineIds[key]).ToList();
            var returns = await service.ReturnsAsync(seed.TenantId, 20, null, new ReturnListQuery(), false, CancellationToken.None);
            var card = Assert.Single(returns.Items);
            Assert.Equal(returned, card.Lines!.Select(line => line.Id));
            var returnDetail = await service.ReturnAsync(seed.TenantId, seed.ClaimId, CancellationToken.None);
            Assert.Equal(returned, returnDetail.Value!.Lines!.Select(line => line.OrderLineId));
        }
        finally
        {
            await CleanupAsync(seed.TenantId);
        }
    }

    private sealed record Seed(Guid TenantId, Guid OrderId, Guid ClaimId, IReadOnlyDictionary<string, Guid> LineIds);

    private async Task<Seed> SeedAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"line-order-{Guid.NewGuid():N}"[..24], DisplayName = "line-order", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "PRODUCTION", DisplayName = "Trendyol Mağaza", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1" };
        var order = new Order
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            ExternalOrderId = "LO-1",
            OrderNumber = "LO-1",
            Currency = "TRY",
            GrossAmount = 600m,
            NetAmount = 600m,
            OrderedAt = now.AddDays(-3),
            LastRemoteModifiedAt = now.AddDays(-3),
            CustomerSnapshotJson = "{}",
            ShipmentAddressSnapshotJson = "{}",
            InvoiceAddressSnapshotJson = "{}",
            DerivedStatus = "DELIVERED",
            CreatedAt = now,
            UpdatedAt = now,
            Version = 1
        }.Derived();
        var claim = new ReturnClaim
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            OrderId = order.Id,
            ExternalClaimId = $"lo-claim-{Guid.NewGuid():N}",
            Status = ReturnClaimStatus.InTransit,
            RawStatus = "InTransit",
            LastRemoteModifiedAt = now,
            CreatedAt = now,
            UpdatedAt = now,
            Version = 1
        };
        await using (var db = fixture.CreateContext())
        {
            db.Tenants.Add(tenant);
            db.PlatformConnections.Add(connection);
            db.Orders.Add(order);
            db.ReturnClaims.Add(claim);
            await db.SaveChangesAsync();
        }

        // Back to front, one save each; the ids grow in that order, so the id order is the reverse of the rule's too.
        var lineIds = new Dictionary<string, Guid>(StringComparer.Ordinal);
        var tick = 0;
        foreach (var key in Enumerable.Reverse(RuleOrder))
        {
            await using var db = fixture.CreateContext();
            var line = new OrderLine
            {
                Id = Guid.CreateVersion7(now.AddMilliseconds(++tick)),
                TenantId = tenant.Id,
                OrderId = order.Id,
                ExternalLineId = key,
                Sku = $"LO-SKU-{tick}",
                TitleSnapshot = $"Ürün {key}",
                OrderedQuantity = 1m,
                ShippedQuantity = 1m,
                DeliveredQuantity = 1m,
                UnitPrice = 100m,
                VatRate = 20m,
                RawStatus = "Delivered"
            };
            db.OrderLines.Add(line);
            await db.SaveChangesAsync();
            lineIds[key] = line.Id;
        }
        foreach (var key in Enumerable.Reverse(RuleOrder).Where(key => key != "10" && key != "ABC"))
        {
            await using var db = fixture.CreateContext();
            db.ReturnLines.Add(new ReturnLine { Id = Guid.CreateVersion7(now.AddMilliseconds(++tick)), TenantId = tenant.Id, ClaimId = claim.Id, OrderLineId = lineIds[key], ExternalLineId = $"r-{key}", Quantity = 1m, RawStatus = null });
            await db.SaveChangesAsync();
        }
        return new(tenant.Id, order.Id, claim.Id, lineIds);
    }

    private async Task CleanupAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.JobAttempts.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnDecisions.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnClaims.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ShipmentPackages.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OrderLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Orders.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(row => row.Id == tenantId).ExecuteDeleteAsync();
    }
}
