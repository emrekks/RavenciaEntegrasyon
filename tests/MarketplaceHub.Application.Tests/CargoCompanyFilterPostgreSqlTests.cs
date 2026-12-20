using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The Kargo filters of Siparişler and İadeler list each cargo company once with its orders (or claims) added up, and a
// company picked lists every name its rows were stored under (owner, 20 Dec 2026: "birden çok ptt, aras vs var, teke
// indirelim"). The stored names stay as the marketplaces wrote them.
[Collection("postgres-integration")]
public sealed class CargoCompanyFilterPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task Each_company_is_one_order_choice_whose_count_its_filter_lists_whatever_name_the_packages_hold()
    {
        var tenantId = await SeedAsync();
        try
        {
            await using var db = fixture.CreateContext();
            var service = NewService(db);
            var all = new OrderListQuery();

            var facets = await service.OrderFacetsAsync(tenantId, all, CancellationToken.None);
            // The two-package order ("ptt" and "PTT Posta") is one PTT order; "***" and "" are no company.
            Assert.Equal(new Dictionary<string, int>
            {
                ["Aras Kargo"] = 2,
                ["BoxNow"] = 1,
                ["DHL eCommerce"] = 1,
                [CargoCompanies.Other] = 1,
                ["HepsiJET"] = 1,
                ["PTT Kargo"] = 5,
                ["Trendyol Express"] = 1
            }, facets.Cargos.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToDictionary());
            foreach (var (cargo, count) in facets.Cargos)
                Assert.True(count == (await service.OrdersAsync(tenantId, 50, 1, null, all with { Cargo = cargo }, CancellationToken.None)).TotalCount, cargo);

            async Task<string[]> Numbers(string cargo) =>
                [.. (await service.OrdersAsync(tenantId, 50, 1, null, all with { Cargo = cargo }, CancellationToken.None)).Items.Select(item => item.OrderNumber).Order(StringComparer.Ordinal)];
            string[] ptt = ["cc-ptt", "cc-ptt-kargo", "cc-ptt-mp", "cc-ptt-posta", "cc-ptt-two"];
            Assert.Equal(ptt, await Numbers("PTT Kargo"));
            // An older link that names a stored spelling lists the whole company too.
            Assert.Equal(ptt, await Numbers("PTT Kargo Marketplace"));
            Assert.Equal(["cc-aras", "cc-aras-mp"], await Numbers("Aras Kargo"));
            Assert.Equal(["cc-other"], await Numbers(CargoCompanies.Other));

            // The tab counters and the card's cargo rows count the same orders as the list.
            var summary = await service.OrderSummaryAsync(tenantId, all with { Cargo = "PTT Kargo" }, CancellationToken.None);
            Assert.Equal(5, summary.All);
            Assert.Equal(5, summary.New);
            var cards = await service.OrderSummaryAsync(tenantId, all, CancellationToken.None, ["NEW"]);
            Assert.Equal(5, cards.NewByCargo!.Single(row => row.Cargo == "PTT Kargo").Orders);
            Assert.Equal(2, cards.NewByCargo!.Single(row => row.Cargo == "Aras Kargo").Orders);
            Assert.Equal(2, cards.NewByCargo!.Single(row => row.Cargo == "").Orders);

            // The other columns' counts under a company pick are its orders' too.
            var picked = await service.OrderFacetsAsync(tenantId, all with { Cargo = "Aras Kargo" }, CancellationToken.None);
            Assert.Equal(2, picked.Platforms.Values.Sum());

            // Nothing was rewritten: every package keeps the name it was stored under.
            Assert.Equal(StoredOrderNames.Order(StringComparer.Ordinal),
                (await db.ShipmentPackages.AsNoTracking().Where(package => package.TenantId == tenantId).Select(package => package.CargoProviderExternalId ?? "").Distinct().ToListAsync()).Order(StringComparer.Ordinal));
        }
        finally { await CleanupAsync(tenantId); }
    }

    [PostgreSqlFact]
    public async Task Each_company_is_one_return_choice_whose_count_its_filter_lists()
    {
        var tenantId = await SeedAsync();
        try
        {
            await using var db = fixture.CreateContext();
            var service = NewService(db);
            var summary = await service.ReturnSummaryAsync(tenantId, new ReturnListQuery(), CancellationToken.None);
            Assert.Equal(["Aras Kargo", "PTT Kargo", "Kolay Gelsin"], summary.CargoProviders);
            Assert.Equal(new Dictionary<string, int> { ["Aras Kargo"] = 2, ["Kolay Gelsin"] = 1, ["PTT Kargo"] = 2 }, summary.CargoCounts!.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToDictionary());
            foreach (var (cargo, count) in summary.CargoCounts!)
            {
                Assert.True(count == (await service.ReturnSummaryAsync(tenantId, new ReturnListQuery(Cargo: cargo), CancellationToken.None)).TabCounts["ALL"], cargo);
                Assert.True(count == (await service.ReturnsAsync(tenantId, 50, null, new ReturnListQuery(Cargo: cargo), false, CancellationToken.None)).Items.Count, cargo);
            }
            Assert.Equal(2, (await service.ReturnsAsync(tenantId, 50, null, new ReturnListQuery(Cargo: "Aras Kargo Marketplace"), false, CancellationToken.None)).Items.Count);
        }
        finally { await CleanupAsync(tenantId); }
    }

    private static readonly string[] StoredOrderNames =
        ["Aras Kargo", "Aras Kargo Marketplace", "BoxNow", "DHL eCommerce", "hepsiJET", "Other", "ptt", "PTT Kargo", "PTT Kargo Marketplace", "PTT Posta", "Trendyol Express Marketplace", "***", ""];

    private MarketplaceSalesService NewService(AppDbContext db) =>
        new(db, new CursorCodec(new EphemeralDataProtectionProvider(), fixture.TimeProvider), new ConfigurationBuilder().Build(), null!, null!, null!, null!, fixture.TimeProvider);

    // One new order per live provider name, one with two packages ("ptt", "PTT Posta") and returns under five names.
    private async Task<Guid> SeedAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"cc-{Guid.NewGuid():N}"[..20], DisplayName = "cc", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "STAGE", DisplayName = "cc", ExternalStoreId = $"s-{Guid.NewGuid():N}"[..12], Status = "ACTIVE", ApiVersion = "V1" };
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        var minute = 0;
        Order AddOrder(string number, params string[] cargos)
        {
            minute++;
            var order = new Order { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ExternalOrderId = number, OrderNumber = number, Currency = "TRY", GrossAmount = 10m, NetAmount = 10m, OrderedAt = now.AddMinutes(-minute), LastRemoteModifiedAt = now, CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "NEW", CreatedAt = now, UpdatedAt = now, Version = 1 }.Derived();
            db.Orders.Add(order);
            db.OrderLines.Add(new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = order.Id, ExternalLineId = "1", Sku = $"SKU-{number}", TitleSnapshot = "Elbise", OrderedQuantity = cargos.Length, UnitPrice = 10m, VatRate = 20m, RawStatus = "Created" });
            var index = 0;
            foreach (var cargo in cargos)
                db.ShipmentPackages.Add(new ShipmentPackage { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, OrderId = order.Id, ExternalPackageId = $"{number}-{index++}", CargoProviderExternalId = cargo, Status = ShipmentPackageStatus.New, RawStatus = "Created", StatusOccurredAt = now.AddMinutes(-minute), MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Unknown, CreatedAt = now, UpdatedAt = now, Version = 1 });
            return order;
        }
        var aras = AddOrder("cc-aras", "Aras Kargo");
        var arasMarketplace = AddOrder("cc-aras-mp", "Aras Kargo Marketplace");
        AddOrder("cc-boxnow", "BoxNow");
        AddOrder("cc-dhl", "DHL eCommerce");
        AddOrder("cc-hepsijet", "hepsiJET");
        AddOrder("cc-other", "Other");
        AddOrder("cc-ptt", "ptt");
        AddOrder("cc-ptt-kargo", "PTT Kargo");
        var pttMarketplace = AddOrder("cc-ptt-mp", "PTT Kargo Marketplace");
        AddOrder("cc-ptt-posta", "PTT Posta");
        AddOrder("cc-ptt-two", "ptt", "PTT Posta");
        var express = AddOrder("cc-tex", "Trendyol Express Marketplace");
        AddOrder("cc-masked", "***");
        AddOrder("cc-blank", "");

        var tick = 0;
        void AddClaim(Order order, string? cargo) => db.ReturnClaims.Add(new ReturnClaim
        {
            Id = Guid.CreateVersion7(now.AddMilliseconds(++tick)),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            OrderId = order.Id,
            ExternalClaimId = $"cc-claim-{tick}",
            Status = ReturnClaimStatus.InTransit,
            RawStatus = "InTransit",
            CargoProviderName = cargo,
            ReasonText = "Beğenmedim",
            LastRemoteModifiedAt = now,
            CreatedAt = now,
            UpdatedAt = now,
            Version = 1
        });
        AddClaim(aras, "Aras Kargo");
        AddClaim(pttMarketplace, "PTT Kargo Marketplace");
        AddClaim(arasMarketplace, " Aras Kargo Marketplace ");
        AddClaim(express, "Kolay Gelsin İade");
        AddClaim(pttMarketplace, "ptt");
        AddClaim(express, "");
        await db.SaveChangesAsync();
        return tenant.Id;
    }

    private async Task CleanupAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.ReturnLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnClaims.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OrderStatusHistory.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PackageLineAllocations.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OrderLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ShipmentPackages.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Orders.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(row => row.Id == tenantId).ExecuteDeleteAsync();
    }
}
