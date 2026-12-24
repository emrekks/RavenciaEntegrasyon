using MarketplaceHub.Api.Marketplace;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Files;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Connection deletes keep issued invoices (A4), resets hand the files of removed rows to the purge sweep (A12), and the
// webhook gate needs the route token before a body is read (A8).
[Collection("postgres-integration")]
public sealed class PostgreSqlDataMaintenanceSecurityTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    // A live e-invoice provider with an issued invoice is kept; a STAGE one's invoices are tests and go with it.
    [PostgreSqlFact]
    public Task ProviderDelete_KeepsALiveProvidersIssuedInvoices() => ProviderDeleteAsync("PRODUCTION", deleted: false);

    [PostgreSqlFact]
    public Task ProviderDelete_TakesATestEnvironmentsInvoicesWithIt() => ProviderDeleteAsync("STAGE", deleted: true);

    private async Task ProviderDeleteAsync(string environment, bool deleted)
    {
        var seed = NewSeed($"dm-{environment[..3].ToLowerInvariant()}");
        seed.Provider.Environment = environment;
        try
        {
            await SeedAsync(seed, db =>
            {
                var invoice = NewInvoice(seed, InvoiceStatus.Completed, issued: true);
                db.Invoices.Add(invoice);
                // 25 Oct 2026: the live STAGE invoices had a delivery state to the marketplace, which a delete must take too.
                db.MarketplaceDeliveryStates.Add(new MarketplaceDeliveryState
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = seed.Tenant.Id,
                    InvoiceId = invoice.Id,
                    ConnectionId = seed.Marketplace.Id,
                    PackageId = seed.Package.Id,
                    AttemptNumber = 1,
                    ExternalIdempotencyKey = $"delivery-{environment}-{Guid.NewGuid():N}",
                    RequestHash = "hash",
                    DeliveryType = "LINK",
                    Status = "DELIVERED",
                    CreatedAt = fixture.Now,
                    UpdatedAt = fixture.Now
                });
            });

            await using var db = fixture.CreateContext();
            var result = await NewService(db)
                .DeleteConnectionAsync(seed.Tenant.Id, Guid.CreateVersion7(), seed.Provider.Id, seed.Provider.Version, new DeleteConnectionCommand(seed.Provider.DisplayName), "corr", CancellationToken.None);

            Assert.Equal(deleted, result.Succeeded);
            if (!deleted) Assert.Equal("ISSUED_INVOICES_KEPT", result.Error!.Code);
            await using var verification = fixture.CreateContext();
            Assert.Equal(deleted ? 0 : 1, await verification.Invoices.CountAsync(x => x.TenantId == seed.Tenant.Id));
            Assert.Equal(1, await verification.Orders.CountAsync(x => x.TenantId == seed.Tenant.Id));
            Assert.Equal(deleted ? "DELETED" : "ACTIVE", (await verification.PlatformConnections.SingleAsync(x => x.Id == seed.Provider.Id)).Status);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // P-6 (29 Oct 2026): the dashboard rebuild after the commit hit the worker's write of the same snapshot row and the
    // finished reset answered 500. The rebuild is retried once, then left to the worker the reset's outbox event wakes.
    [PostgreSqlFact]
    public Task FullReset_SucceedsWhenTheDashboardRebuildConflictsOnce() => ConnectionResetWithFailingDashboardAsync(failures: 1);

    [PostgreSqlFact]
    public Task FullReset_SucceedsWhenTheDashboardRebuildKeepsFailing() => ConnectionResetWithFailingDashboardAsync(failures: int.MaxValue);

    private async Task ConnectionResetWithFailingDashboardAsync(int failures)
    {
        var seed = NewSeed($"dm-dash{Math.Min(failures, 9)}");
        try
        {
            await SeedAsync(seed, _ => { });

            var dashboard = new FailingDashboard(failures);
            await using var db = fixture.CreateContext();
            var result = await NewService(db, dashboard)
                .RunFullResetAsync(seed.Tenant.Id, seed.Marketplace.Id, null, CancellationToken.None);

            Assert.True(result.Result.Succeeded, result.Result.ErrorSummary);
            Assert.Equal(2, dashboard.Calls);
            await using var verification = fixture.CreateContext();
            Assert.False(await verification.Orders.AnyAsync(x => x.TenantId == seed.Tenant.Id));
            Assert.True(await verification.IntegrationOutboxEvents.AnyAsync(x => x.TenantId == seed.Tenant.Id && x.OperationType == "reset" && x.AggregateId == seed.Marketplace.Id));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // An order with an uploaded invoice document, its delivery to the marketplace and the invoice references the
    // marketplace reported: their restricting keys failed the whole reset with a 500 (P-6 reading, 29 Oct 2026).
    [PostgreSqlFact]
    public async Task FullReset_RemovesTheUploadedInvoiceDocumentsAndInvoiceReferencesOfTheOrder()
    {
        var seed = NewSeed("dm-manual");
        var pdf = NewFileAsset(seed.Tenant.Id, $"{seed.Tenant.Id:N}/manual.pdf");
        var document = new ManualOrderInvoiceDocument { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, OrderId = seed.Order.Id, PackageId = seed.Package.Id, ConnectionId = seed.Marketplace.Id, InvoiceNumber = "MAN2026000000001", IssuedAt = fixture.Now.AddDays(-1), IdempotencyKey = $"manual:{Guid.NewGuid():N}", DocumentType = "PDF", DocumentUrl = "https://example.invalid/manual.pdf", FileAssetId = pdf.Id, Status = "ACTIVE", CreatedAt = fixture.Now, UpdatedAt = fixture.Now };
        try
        {
            await SeedAsync(seed, db =>
            {
                db.FileAssets.Add(pdf);
                db.ManualOrderInvoiceDocuments.Add(document);
                db.ManualOrderInvoiceDeliveryStates.Add(new ManualOrderInvoiceDeliveryState { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, DocumentId = document.Id, ConnectionId = seed.Marketplace.Id, PackageId = seed.Package.Id, IdempotencyKey = $"manual-delivery:{Guid.NewGuid():N}", RequestHash = "hash", Status = "DELIVERED", AttemptCount = 1, CreatedAt = fixture.Now, UpdatedAt = fixture.Now });
                db.MarketplaceInvoiceReferenceHistories.Add(new MarketplaceInvoiceReferenceHistory { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, OrderId = seed.Order.Id, PackageId = seed.Package.Id, ConnectionId = seed.Marketplace.Id, InvoiceNumber = "MAN2026000000001", ChangeReason = "MARKETPLACE_REPORTED", ChangedAt = fixture.Now });
            });

            await using var db = fixture.CreateContext();
            var result = await NewService(db)
                .RunFullResetAsync(seed.Tenant.Id, seed.Marketplace.Id, null, CancellationToken.None);

            Assert.True(result.Result.Succeeded, result.Result.ErrorSummary);
            await using var verification = fixture.CreateContext();
            Assert.False(await verification.Orders.AnyAsync(x => x.TenantId == seed.Tenant.Id));
            Assert.False(await verification.ManualOrderInvoiceDocuments.AnyAsync(x => x.TenantId == seed.Tenant.Id));
            Assert.False(await verification.ManualOrderInvoiceDeliveryStates.AnyAsync(x => x.TenantId == seed.Tenant.Id));
            Assert.False(await verification.MarketplaceInvoiceReferenceHistories.AnyAsync(x => x.TenantId == seed.Tenant.Id));
            Assert.Equal(OperationalDataMaintenanceService.PurgePendingStatus, (await verification.FileAssets.SingleAsync(x => x.Id == pdf.Id)).Status);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // Whether an issued invoice is a test is the environment of the provider that issued it (P-6 reading, 29 Oct 2026):
    // a live store's orders invoiced through E-Faturam's STAGE go with the store; a STAGE store's orders invoiced
    // through the live provider are fiscal records and keep the store.
    [PostgreSqlFact]
    public Task MarketplaceDelete_TakesTheInvoicesATestProviderIssued() => MarketplaceDeleteAsync(marketplaceEnvironment: "PRODUCTION", providerEnvironment: "STAGE", deleted: true);

    [PostgreSqlFact]
    public Task MarketplaceDelete_KeepsATestStoresInvoicesTheLiveProviderIssued() => MarketplaceDeleteAsync(marketplaceEnvironment: "STAGE", providerEnvironment: "PRODUCTION", deleted: false);

    private async Task MarketplaceDeleteAsync(string marketplaceEnvironment, string providerEnvironment, bool deleted)
    {
        var seed = NewSeed($"dm-mk{marketplaceEnvironment[..2].ToLowerInvariant()}");
        seed.Marketplace.Environment = marketplaceEnvironment;
        seed.Provider.Environment = providerEnvironment;
        try
        {
            await SeedAsync(seed, db => db.Invoices.Add(NewInvoice(seed, InvoiceStatus.Completed, issued: true)));

            await using var db = fixture.CreateContext();
            var result = await NewService(db)
                .DeleteConnectionAsync(seed.Tenant.Id, Guid.CreateVersion7(), seed.Marketplace.Id, seed.Marketplace.Version, new DeleteConnectionCommand(seed.Marketplace.DisplayName), "corr", CancellationToken.None);

            Assert.Equal(deleted, result.Succeeded);
            if (!deleted) Assert.Equal("ISSUED_INVOICES_KEPT", result.Error!.Code);
            await using var verification = fixture.CreateContext();
            Assert.Equal(deleted ? 0 : 1, await verification.Invoices.CountAsync(x => x.TenantId == seed.Tenant.Id));
            Assert.Equal(deleted ? 0 : 1, await verification.Orders.CountAsync(x => x.TenantId == seed.Tenant.Id));
            Assert.Equal(deleted ? "DELETED" : "ACTIVE", (await verification.PlatformConnections.SingleAsync(x => x.Id == seed.Marketplace.Id)).Status);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task FullReset_MarksTheFilesOfRemovedRowsForPurge_AndTheSweepDeletesThem()
    {
        var seed = NewSeed("dm-file");
        var label = NewFileAsset(seed.Tenant.Id, $"{seed.Tenant.Id:N}/label.pdf");
        var kept = NewFileAsset(seed.Tenant.Id, $"{seed.Tenant.Id:N}/kept.pdf");
        try
        {
            await SeedAsync(seed, db =>
            {
                db.Invoices.Add(NewInvoice(seed, InvoiceStatus.Draft, issued: false));
                db.FileAssets.AddRange(label, kept);
                db.ShipmentDocuments.Add(new ShipmentDocument { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ConnectionId = seed.Marketplace.Id, PackageId = seed.Package.Id, FileAssetId = label.Id, DocumentKind = "LABEL", Format = "PDF", Source = "TEST", Checksum = new string('B', 64), CreatedAt = fixture.Now });
            });

            await using (var db = fixture.CreateContext())
            {
                var result = await NewService(db)
                    .RunFullResetAsync(seed.Tenant.Id, seed.Marketplace.Id, null, CancellationToken.None);
                Assert.True(result.Result.Succeeded, result.Result.ErrorSummary);
            }

            await using (var verification = fixture.CreateContext())
            {
                Assert.Equal(OperationalDataMaintenanceService.PurgePendingStatus, (await verification.FileAssets.SingleAsync(x => x.Id == label.Id)).Status);
                Assert.Equal("ACTIVE", (await verification.FileAssets.SingleAsync(x => x.Id == kept.Id)).Status);
            }

            var storage = new RecordingStorage();
            await using (var db = fixture.CreateContext())
                Assert.True((await PurgedFileRetention.SweepAsync(db, storage, NullLogger.Instance, DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None)).Purged >= 1);

            Assert.Contains((seed.Tenant.Id, label.RelativePath), storage.Deleted);
            Assert.DoesNotContain((seed.Tenant.Id, kept.RelativePath), storage.Deleted);
            await using var after = fixture.CreateContext();
            // The row goes with the file (owner, 12 Nov 2026): nothing points at it any more.
            Assert.False(await after.FileAssets.AnyAsync(x => x.Id == label.Id));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // P-2 (29 Oct 2026, first seen on the order reset since removed; the full reset deletes orders the same way): a reset used to leave the stock of the removed lines behind, and
    // the next sync imported the same open order under new line ids and took its units from stock a second time.
    // The re-imported lines now take over the removed lines' stock movements and reservation.
    [PostgreSqlFact]
    public async Task FullReset_ThenResync_DoesNotTakeAnOpenOrdersStockTwice()
    {
        var seed = NewSeed("dm-stock");
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, Title = "Stok ürünü", Description = "Sıfırlama testi", Status = ProductStatus.Active, CreatedAt = fixture.Now, UpdatedAt = fixture.Now };
        var inStock = NewStockVariant(seed, product, "RESET-A", "8690000000301");
        var shortStock = NewStockVariant(seed, product, "RESET-B", "8690000000318");
        var inStockItem = new InventoryItem { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, VariantId = inStock.Id, LocationCode = "MAIN", OnHand = 10m, Available = 10m };
        var shortStockItem = new InventoryItem { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, VariantId = shortStock.Id, LocationCode = "MAIN", OnHand = 2m, Available = 2m };
        var processorConfiguration = new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build();
        var project = typeof(MarketplaceJobProcessor).GetMethod("ProjectOrderReservations", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        try
        {
            await SeedAsync(seed, db =>
            {
                db.Products.Add(product);
                db.ProductVariants.AddRange(inStock, shortStock);
                db.InventoryItems.AddRange(inStockItem, shortStockItem);
            });

            // The open order arrives: 3 units from 10 on hand, and 3 units from 2 on hand with 1 left as the line's
            // shortfall (no reservation is held, owner decision of 30 Oct 2026).
            var (firstOrder, firstLines) = NewOpenOrder(seed, inStock, shortStock);
            await using (var db = fixture.CreateContext())
            {
                db.Orders.Add(firstOrder);
                db.OrderLines.AddRange(firstLines);
                var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, processorConfiguration, fixture.TimeProvider);
                await (Task)project.Invoke(processor, [seed.Tenant.Id, seed.Marketplace.Id, firstLines.Select(line => (line, fixture.Now)).ToList(), CancellationToken.None])!;
                await db.SaveChangesAsync();
            }
            await AssertStockAsync(inStockItem.Id, onHand: 7m, reserved: 0m);
            await AssertStockAsync(shortStockItem.Id, onHand: 0m, reserved: 0m);

            await using (var db = fixture.CreateContext())
            {
                var result = await NewService(db)
                    .RunFullResetAsync(seed.Tenant.Id, seed.Marketplace.Id, null, CancellationToken.None);
                Assert.True(result.Result.Succeeded, result.Result.ErrorSummary);
            }
            await using (var verification = fixture.CreateContext())
            {
                Assert.False(await verification.Orders.AnyAsync(x => x.TenantId == seed.Tenant.Id));
                // The reset changes no stock: the units the order took stay taken until its lines come back.
                var carryKey = OrderInventoryStockPolicy.ResetCarryKey(seed.Marketplace.Id, firstOrder.ExternalOrderId, "line-b");
                Assert.Equal(carryKey, (await verification.StockLedgerEntries.AsNoTracking().SingleAsync(x => x.InventoryItemId == shortStockItem.Id && x.MovementType == OrderInventoryStockPolicy.ShortfallMovementType)).SourceId);
            }
            await AssertStockAsync(inStockItem.Id, onHand: 7m, reserved: 0m);
            await AssertStockAsync(shortStockItem.Id, onHand: 0m, reserved: 0m);

            // The next sync imports the same order under new ids.
            var (secondOrder, secondLines) = NewOpenOrder(seed, inStock, shortStock);
            await using (var db = fixture.CreateContext())
            {
                db.Orders.Add(secondOrder);
                db.OrderLines.AddRange(secondLines);
                var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, processorConfiguration, fixture.TimeProvider);
                await (Task)project.Invoke(processor, [seed.Tenant.Id, seed.Marketplace.Id, secondLines.Select(line => (line, fixture.Now.AddMinutes(5))).ToList(), CancellationToken.None])!;
                await db.SaveChangesAsync();
            }

            await AssertStockAsync(inStockItem.Id, onHand: 7m, reserved: 0m);
            await AssertStockAsync(shortStockItem.Id, onHand: 0m, reserved: 0m);
            await using var after = fixture.CreateContext();
            Assert.False(await after.StockReservations.AsNoTracking().AnyAsync(x => x.InventoryItemId == shortStockItem.Id));
            var shortfall = await after.StockLedgerEntries.AsNoTracking().SingleAsync(x => x.InventoryItemId == shortStockItem.Id && x.MovementType == OrderInventoryStockPolicy.ShortfallMovementType);
            Assert.Equal(1m, shortfall.QuantityDelta);
            Assert.Equal(secondLines[1].Id.ToString("D"), shortfall.SourceId);
            var itemIds = new[] { inStockItem.Id, shortStockItem.Id };
            Assert.False(await after.StockLedgerEntries.AnyAsync(x => itemIds.Contains(x.InventoryItemId) && x.SourceId.StartsWith(OrderInventoryStockPolicy.ResetCarryPrefix)));
            Assert.Equal(2, await after.StockLedgerEntries.CountAsync(x => itemIds.Contains(x.InventoryItemId) && x.MovementType == "ORDER_STOCK_BASELINE"));
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.OperationalIssues.Where(row => row.TenantId == seed.Tenant.Id).ExecuteDeleteAsync();
            await cleanup.StockReservations.Where(row => row.TenantId == seed.Tenant.Id).ExecuteDeleteAsync();
            await cleanup.StockLedgerEntries.Where(row => row.TenantId == seed.Tenant.Id).ExecuteDeleteAsync();
            await cleanup.InventoryItems.Where(row => row.TenantId == seed.Tenant.Id).ExecuteDeleteAsync();
            await cleanup.OrderLines.Where(row => row.TenantId == seed.Tenant.Id).ExecuteDeleteAsync();
            await cleanup.ProductVariants.Where(row => row.TenantId == seed.Tenant.Id).ExecuteDeleteAsync();
            await cleanup.Products.Where(row => row.TenantId == seed.Tenant.Id).ExecuteDeleteAsync();
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // Scan 25 Nov 2026 A-5: Ayarlar › Veri › Siparişler without Stok ve Fiyatlar removed the order lines and left their stock
    // movements under the removed ids, so the order read again took its units a second time. The panel reset now carries
    // them as the connection full reset does (OrderLineStockCarry).
    [PostgreSqlFact]
    public async Task PanelOrdersReset_ThenResync_DoesNotTakeAnOpenOrdersStockTwice()
    {
        var seed = NewSeed("dm-pstock");
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, Title = "Stok ürünü", Description = "Panel sıfırlama testi", Status = ProductStatus.Active, CreatedAt = fixture.Now, UpdatedAt = fixture.Now };
        var inStock = NewStockVariant(seed, product, "PRESET-A", "8690000000325");
        var shortStock = NewStockVariant(seed, product, "PRESET-B", "8690000000332");
        var inStockItem = new InventoryItem { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, VariantId = inStock.Id, LocationCode = "MAIN", OnHand = 10m, Available = 10m };
        var shortStockItem = new InventoryItem { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, VariantId = shortStock.Id, LocationCode = "MAIN", OnHand = 2m, Available = 2m };
        var processorConfiguration = new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build();
        var project = typeof(MarketplaceJobProcessor).GetMethod("ProjectOrderReservations", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        try
        {
            await SeedAsync(seed, db =>
            {
                db.Products.Add(product);
                db.ProductVariants.AddRange(inStock, shortStock);
                db.InventoryItems.AddRange(inStockItem, shortStockItem);
            });

            var (firstOrder, firstLines) = NewOpenOrder(seed, inStock, shortStock);
            await using (var db = fixture.CreateContext())
            {
                db.Orders.Add(firstOrder);
                db.OrderLines.AddRange(firstLines);
                var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, processorConfiguration, fixture.TimeProvider);
                await (Task)project.Invoke(processor, [seed.Tenant.Id, seed.Marketplace.Id, firstLines.Select(line => (line, fixture.Now)).ToList(), CancellationToken.None])!;
                await db.SaveChangesAsync();
            }
            await AssertStockAsync(inStockItem.Id, onHand: 7m, reserved: 0m);
            await AssertStockAsync(shortStockItem.Id, onHand: 0m, reserved: 0m);

            // Siparişler only (it brings Faturalar with it); Stok ve Fiyatlar stays.
            await using (var db = fixture.CreateContext())
            {
                var payload = System.Text.Json.JsonSerializer.Serialize(new { KeepSessionId = (Guid?)null, ActorUserId = Guid.CreateVersion7(), Categories = new[] { "ORDERS" } });
                var result = await new PanelFactoryResetService(db, fixture.TimeProvider, new NoDashboard(), NullLogger<PanelFactoryResetService>.Instance)
                    .RunAsync(seed.Tenant.Id, Guid.CreateVersion7(), payload, CancellationToken.None);
                Assert.True(result.Succeeded, result.ErrorSummary);
            }
            await using (var verification = fixture.CreateContext())
            {
                Assert.False(await verification.Orders.AnyAsync(x => x.TenantId == seed.Tenant.Id));
                Assert.False(await verification.OrderLines.AnyAsync(x => x.TenantId == seed.Tenant.Id));
                // The reset changes no stock: the units the order took stay taken under the lines' carry keys.
                var carryKey = OrderInventoryStockPolicy.ResetCarryKey(seed.Marketplace.Id, firstOrder.ExternalOrderId, "line-b");
                Assert.Equal(carryKey, (await verification.StockLedgerEntries.AsNoTracking().SingleAsync(x => x.InventoryItemId == shortStockItem.Id && x.MovementType == OrderInventoryStockPolicy.ShortfallMovementType)).SourceId);
            }
            await AssertStockAsync(inStockItem.Id, onHand: 7m, reserved: 0m);
            await AssertStockAsync(shortStockItem.Id, onHand: 0m, reserved: 0m);

            // The order is read again under new ids.
            var (secondOrder, secondLines) = NewOpenOrder(seed, inStock, shortStock);
            await using (var db = fixture.CreateContext())
            {
                db.Orders.Add(secondOrder);
                db.OrderLines.AddRange(secondLines);
                var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, processorConfiguration, fixture.TimeProvider);
                await (Task)project.Invoke(processor, [seed.Tenant.Id, seed.Marketplace.Id, secondLines.Select(line => (line, fixture.Now.AddMinutes(5))).ToList(), CancellationToken.None])!;
                await db.SaveChangesAsync();
            }

            await AssertStockAsync(inStockItem.Id, onHand: 7m, reserved: 0m);
            await AssertStockAsync(shortStockItem.Id, onHand: 0m, reserved: 0m);
            await using var after = fixture.CreateContext();
            var itemIds = new[] { inStockItem.Id, shortStockItem.Id };
            Assert.False(await after.StockLedgerEntries.AnyAsync(x => itemIds.Contains(x.InventoryItemId) && x.SourceId.StartsWith(OrderInventoryStockPolicy.ResetCarryPrefix)));
            Assert.Equal(2, await after.StockLedgerEntries.CountAsync(x => itemIds.Contains(x.InventoryItemId) && x.MovementType == "ORDER_STOCK_BASELINE"));
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.OperationalIssues.Where(row => row.TenantId == seed.Tenant.Id).ExecuteDeleteAsync();
            await cleanup.StockReservations.Where(row => row.TenantId == seed.Tenant.Id).ExecuteDeleteAsync();
            await cleanup.StockLedgerEntries.Where(row => row.TenantId == seed.Tenant.Id).ExecuteDeleteAsync();
            await cleanup.InventoryItems.Where(row => row.TenantId == seed.Tenant.Id).ExecuteDeleteAsync();
            await cleanup.OrderLines.Where(row => row.TenantId == seed.Tenant.Id).ExecuteDeleteAsync();
            await cleanup.ProductVariants.Where(row => row.TenantId == seed.Tenant.Id).ExecuteDeleteAsync();
            await cleanup.Products.Where(row => row.TenantId == seed.Tenant.Id).ExecuteDeleteAsync();
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    private async Task AssertStockAsync(Guid inventoryItemId, decimal onHand, decimal reserved)
    {
        await using var db = fixture.CreateContext();
        var item = await db.InventoryItems.AsNoTracking().SingleAsync(x => x.Id == inventoryItemId);
        Assert.Equal(onHand, item.OnHand);
        Assert.Equal(reserved, item.Reserved);
    }

    private ProductVariant NewStockVariant(Seed seed, Product product, string sku, string barcode) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = seed.Tenant.Id,
        ProductId = product.Id,
        Sku = sku,
        SkuNormalized = sku,
        Barcode = barcode,
        BarcodeNormalized = barcode,
        ModelCode = "RESET",
        OptionSignature = sku,
        CreatedAt = fixture.Now,
        UpdatedAt = fixture.Now
    };

    // One open (not shipped) order of 3 + 3 units; every call gives new row ids, the marketplace ids stay the same.
    private (Order Order, List<OrderLine> Lines) NewOpenOrder(Seed seed, ProductVariant first, ProductVariant second)
    {
        var order = new Order
        {
            Id = Guid.CreateVersion7(),
            TenantId = seed.Tenant.Id,
            ConnectionId = seed.Marketplace.Id,
            ExternalOrderId = "dm-stock-open",
            OrderNumber = "dm-stock-open",
            Currency = "TRY",
            GrossAmount = 600m,
            NetAmount = 600m,
            OrderedAt = fixture.Now.AddHours(-1),
            LastRemoteModifiedAt = fixture.Now.AddHours(-1),
            CustomerSnapshotJson = "{}",
            ShipmentAddressSnapshotJson = "{}",
            InvoiceAddressSnapshotJson = "{}",
            DerivedStatus = "CREATED",
            CreatedAt = fixture.Now,
            UpdatedAt = fixture.Now,
            Version = 1
        }.Derived();
        OrderLine Line(ProductVariant variant, string externalLineId) => new() { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, OrderId = order.Id, VariantId = variant.Id, ExternalLineId = externalLineId, Sku = variant.Sku, TitleSnapshot = variant.Sku, OrderedQuantity = 3m, UnitPrice = 100m, VatRate = 20m, RawStatus = "Created" };
        return (order, [Line(first, "line-a"), Line(second, "line-b")]);
    }

    [PostgreSqlFact]
    public async Task WebhookGate_NeedsTheRouteTokenOfAnActiveSubscription()
    {
        var seed = NewSeed("dm-hook");
        try
        {
            await SeedAsync(seed, db => db.WebhookSubscriptions.Add(new WebhookSubscription
            {
                Id = Guid.CreateVersion7(),
                TenantId = seed.Tenant.Id,
                ConnectionId = seed.Marketplace.Id,
                RouteTokenHash = fixture.TokenHasher.Hash("route-token-1"),
                AuthenticationType = "API_KEY",
                ProtectedVerifierSecret = "test-secret",
                Status = "ACTIVE",
                Version = 1
            }));

            await using var db = fixture.CreateContext();
            using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 100 });
            var gate = new WebhookRouteGate(new WebhookRouteLookup(db), cache, fixture.TokenHasher);

            Assert.True(await gate.IsKnownAsync(seed.Marketplace.PublicId, "route-token-1", CancellationToken.None));
            Assert.False(await gate.IsKnownAsync(seed.Marketplace.PublicId, "guessed-token", CancellationToken.None));
            Assert.False(await gate.IsKnownAsync(Guid.CreateVersion7(), "route-token-1", CancellationToken.None));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // Bağlantıyı Sil turns the marketplace's order notification off as Webhook'u Kapat does (section 9.1.7); a failure
    // there leaves the deletion done and says what the seller still has to remove.
    [PostgreSqlTheory]
    [InlineData("remote-1", true, null)]
    [InlineData("remote-1", false, "Trendyol bildirim kaydı silinemedi")]
    [InlineData("MANUAL", true, "Hepsiburada’dan")]
    // An opening whose answer never came: nothing to remove by id, so the owner is told to look at the marketplace.
    [InlineData(null, true, "Trendyol tarafında panelin webhook kaydı duruyorsa silin")]
    public async Task ConnectionDelete_ClosesTheMarketplaceWebhook(string? externalId, bool remoteSucceeds, string? notice)
    {
        var seed = NewSeed($"dm-wh{(remoteSucceeds ? "o" : "f")}{(externalId ?? "u")[..1].ToLowerInvariant()}");
        try
        {
            await SeedAsync(seed, db => db.AddRange(new WebhookSubscription
            {
                Id = Guid.CreateVersion7(),
                TenantId = seed.Tenant.Id,
                ConnectionId = seed.Marketplace.Id,
                RouteTokenHash = fixture.TokenHasher.Hash($"route-{Guid.NewGuid():N}"),
                AuthenticationType = "BASIC_AUTHENTICATION",
                ProtectedVerifierSecret = "test-secret",
                ExternalSubscriptionId = externalId,
                Status = "ACTIVE",
                Version = 1
            }, new OperationalIssue
            {
                Id = Guid.CreateVersion7(),
                TenantId = seed.Tenant.Id,
                DedupeKey = InstantNotificationService.WritesOffPendingKey(seed.Marketplace.Id),
                Code = "EXTERNAL_WRITES_DISABLED",
                Summary = "not",
                Status = IssueStatus.Open,
                FirstSeenAt = fixture.Now,
                LastSeenAt = fixture.Now,
                OccurrenceCount = 1
            }));
            var notifications = new RecordingNotifications(remoteSucceeds);

            await using var db = fixture.CreateContext();
            var result = await new OperationalDataMaintenanceService(db, fixture.TimeProvider, new NoDashboard(), NullLogger<OperationalDataMaintenanceService>.Instance, notifications)
                .DeleteConnectionAsync(seed.Tenant.Id, Guid.CreateVersion7(), seed.Marketplace.Id, seed.Marketplace.Version, new DeleteConnectionCommand(seed.Marketplace.DisplayName), "corr", CancellationToken.None);

            Assert.True(result.Succeeded);
            Assert.Equal(externalId is null or "MANUAL" ? 0 : 1, notifications.Disabled);
            if (notice is null) Assert.Null(result.Value!.WebhookNotice);
            else Assert.Contains(notice, result.Value!.WebhookNotice);
            // Whatever the marketplace answered, no webhook note stays open for a connection that is gone.
            Assert.Equal(IssueStatus.Resolved, (await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == seed.Tenant.Id)).Status);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // B-7 (scan 25 Nov 2026): Bağlantıyı Sil holds the connection's sync locks like the full reset. A job a worker holds now
    // makes it answer that the delete waits for it, with nothing removed.
    [PostgreSqlFact]
    public async Task ConnectionDelete_WaitsForAJobAWorkerHolds()
    {
        var seed = NewSeed("dm-dlease");
        var leased = DeleteTestJob(seed, JobStatus.Leased, fixture.Now.AddMinutes(5));
        try
        {
            await SeedAsync(seed, db => db.IntegrationJobs.Add(leased));

            await using var db = fixture.CreateContext();
            var result = await NewService(db)
                .DeleteConnectionAsync(seed.Tenant.Id, Guid.CreateVersion7(), seed.Marketplace.Id, seed.Marketplace.Version, new DeleteConnectionCommand(seed.Marketplace.DisplayName), "corr", CancellationToken.None);

            Assert.False(result.Succeeded);
            Assert.Equal((OperationalDataMaintenanceService.ConnectionDeleteDeferredCode, 409), (result.Error!.Code, result.Error.Status));
            Assert.Contains("bitince yeniden deneyin", result.Error.Message);
            await using var verification = fixture.CreateContext();
            Assert.Equal("ACTIVE", (await verification.PlatformConnections.SingleAsync(x => x.Id == seed.Marketplace.Id)).Status);
            Assert.Equal(1, await verification.Orders.CountAsync(x => x.TenantId == seed.Tenant.Id));
            Assert.Equal(JobStatus.Leased, (await verification.IntegrationJobs.SingleAsync(x => x.Id == leased.Id)).Status);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // A sync running on the connection holds one of its locks: the delete waits for it, then goes once the lock is free.
    // A job whose lease ran out long ago does not hold the delete up and stays for the hourly sweep; the others go.
    [PostgreSqlFact]
    public async Task ConnectionDelete_WaitsForARunningSync_ThenKeepsOnlyTheLeasedJob()
    {
        var seed = NewSeed("dm-dlock");
        var stale = DeleteTestJob(seed, JobStatus.Leased, fixture.Now.AddHours(-1));
        var waiting = DeleteTestJob(seed, JobStatus.Pending, null);
        try
        {
            await SeedAsync(seed, db => db.IntegrationJobs.AddRange(stale, waiting));

            await using (var syncDb = fixture.CreateContext())
            {
                var running = await MarketplaceSyncExecutionLock.AcquireGroupAsync(syncDb, seed.Marketplace.Id, MarketplaceSyncExecutionLock.OrdersGroup, TimeSpan.Zero, fixture.TimeProvider, CancellationToken.None);
                Assert.NotNull(running);
                await using (running)
                {
                    await using var db = fixture.CreateContext();
                    var busy = await NewService(db)
                        .DeleteConnectionAsync(seed.Tenant.Id, Guid.CreateVersion7(), seed.Marketplace.Id, seed.Marketplace.Version, new DeleteConnectionCommand(seed.Marketplace.DisplayName), "corr", CancellationToken.None);
                    Assert.Equal(OperationalDataMaintenanceService.ConnectionDeleteDeferredCode, busy.Error?.Code);
                }
            }
            await using (var verification = fixture.CreateContext())
                Assert.Equal("ACTIVE", (await verification.PlatformConnections.SingleAsync(x => x.Id == seed.Marketplace.Id)).Status);

            await using (var db = fixture.CreateContext())
            {
                var result = await NewService(db)
                    .DeleteConnectionAsync(seed.Tenant.Id, Guid.CreateVersion7(), seed.Marketplace.Id, seed.Marketplace.Version, new DeleteConnectionCommand(seed.Marketplace.DisplayName), "corr", CancellationToken.None);
                Assert.True(result.Succeeded, result.Error?.Message);
            }
            await using var after = fixture.CreateContext();
            Assert.Equal("DELETED", (await after.PlatformConnections.SingleAsync(x => x.Id == seed.Marketplace.Id)).Status);
            Assert.Equal([stale.Id], await after.IntegrationJobs.Where(x => x.TenantId == seed.Tenant.Id).Select(x => x.Id).ToListAsync());
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    private IntegrationJob DeleteTestJob(Seed seed, JobStatus status, DateTimeOffset? leaseExpiresAt)
    {
        var job = ConnectionReferencePlan.NewJob(seed.Tenant.Id, seed.Marketplace.Id, MarketplaceJobTypes.OrderSync, $"dm-delete:{Guid.NewGuid():N}", "{}", "corr", JobPriorityPolicy.Default, "schedule", fixture.Now);
        job.Status = status;
        job.LeaseExpiresAt = leaseExpiresAt;
        return job;
    }

    private sealed class RecordingNotifications(bool succeeds) : IInstantNotificationService
    {
        public int Disabled { get; private set; }
        // Bağlantıyı Sil removes the webhook through its own named path (it runs with the external write switches off too),
        // never through the user's Webhook'u Kapat.
        public Task<ServiceResult<InstantNotificationView>> DisableAsync(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ServiceResult<InstantNotificationView>> RemoveForDeletedConnectionAsync(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken)
        {
            Disabled++;
            return Task.FromResult(succeeds
                ? ServiceResult<InstantNotificationView>.Ok(null!)
                : ServiceResult<InstantNotificationView>.Fail("WEBHOOK_REMOVAL_FAILED", "Trendyol bildirim kaydı silinemedi: zaman aşımı", 502));
        }
        public Task<ServiceResult<InstantNotificationView>> StatusAsync(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ServiceResult<InstantNotificationView>> EnableAsync(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken, string? clientSecret = null) => throw new NotSupportedException();
        public Task<ServiceResult<InstantNotificationView>> RestorePreviousAsync(Guid tenantId, Guid connectionId, DateTimeOffset? expectedPreparedAt, string correlationId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ServiceResult<InstantNotificationView>> AdoptFromInactiveAsync(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> ReactivatePassiveAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<string?> PauseForInactiveConnectionAsync(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<string?> ResumeAfterActivationAsync(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> RetryConnectionWebhooksAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed record Seed(Tenant Tenant, PlatformConnection Marketplace, PlatformConnection Provider, Order Order, ShipmentPackage Package, LegalEntityProfile Profile, InvoicePolicy Policy);

    private Seed NewSeed(string code)
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}"[..20], DisplayName = code, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };
        var marketplace = NewConnection(tenant.Id, "TRENDYOL", $"seller-{code}");
        var provider = NewConnection(tenant.Id, "TRENDYOL_EFATURAM", $"efaturam-{code}");
        var order = new Order
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = marketplace.Id,
            ExternalOrderId = $"{code}-order",
            OrderNumber = $"{code}-order",
            Currency = "TRY",
            GrossAmount = 120m,
            NetAmount = 120m,
            OrderedAt = fixture.Now.AddDays(-3),
            LastRemoteModifiedAt = fixture.Now.AddDays(-3),
            CustomerSnapshotJson = "{}",
            ShipmentAddressSnapshotJson = "{}",
            InvoiceAddressSnapshotJson = "{}",
            DerivedStatus = "DELIVERED",
            CreatedAt = fixture.Now,
            UpdatedAt = fixture.Now,
            Version = 1
        }.Derived();
        var package = new ShipmentPackage
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = marketplace.Id,
            OrderId = order.Id,
            ExternalPackageId = $"{code}-package",
            GrossAmount = 120m,
            NetAmount = 120m,
            CargoProviderExternalId = "YKMP",
            Status = ShipmentPackageStatus.Delivered,
            RawStatus = "Delivered",
            StatusOccurredAt = fixture.Now.AddDays(-1),
            MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.NotInvoiced,
            CreatedAt = fixture.Now,
            UpdatedAt = fixture.Now,
            Version = 1
        };
        var profile = new LegalEntityProfile { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "dm-profile", ProtectedTaxId = "protected", MaskedTaxId = "E-Faturam", AddressSnapshotJson = "{}", ContactSnapshotJson = "{}", Status = "ACTIVE", CreatedAt = fixture.Now, UpdatedAt = fixture.Now };
        var policy = new InvoicePolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProviderConnectionId = provider.Id, TriggerState = "MANUAL_CONFIRMED", PackageScope = "SHIPMENT_PACKAGE", DueRule = "IMMEDIATE", RoundingRule = "LINE_HALF_AWAY_FROM_ZERO", AdjustmentRule = "REJECT_OVER_ONE_KURUS", CreatedAt = fixture.Now, UpdatedAt = fixture.Now };
        return new(tenant, marketplace, provider, order, package, profile, policy);
    }

    private static PlatformConnection NewConnection(Guid tenantId, string platformCode, string storeId) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        PublicId = Guid.CreateVersion7(),
        PlatformCode = platformCode,
        Environment = "PRODUCTION",
        DisplayName = $"{platformCode} bakım testi",
        ExternalStoreId = storeId,
        Status = "ACTIVE",
        ApiVersion = platformCode == "TRENDYOL_EFATURAM" ? "1.0.0" : "V1"
    };

    private Invoice NewInvoice(Seed seed, InvoiceStatus status, bool issued) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = seed.Tenant.Id,
        OrderId = seed.Order.Id,
        OrderFiscalGuarded = true,
        ProviderConnectionId = seed.Provider.Id,
        LegalEntityProfileId = seed.Profile.Id,
        InvoicePolicyId = seed.Policy.Id,
        InvoiceType = "EARSIVFATURA",
        SequencePurpose = "SALE",
        Status = status,
        Currency = "TRY",
        TaxExclusiveTotal = 100m,
        TaxTotal = 20m,
        PayableTotal = 120m,
        Note = "test",
        IdempotencyKey = $"dm-invoice:{Guid.NewGuid():N}",
        InvoiceNumber = issued ? "GIB2026000000001" : null,
        IssuedAt = issued ? fixture.Now.AddDays(-1) : null,
        CreatedAt = fixture.Now.AddDays(-1),
        UpdatedAt = fixture.Now.AddDays(-1)
    };

    private FileAsset NewFileAsset(Guid tenantId, string path) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        Classification = "SHIPMENT_DOCUMENT",
        RelativePath = path,
        MimeType = "application/pdf",
        SizeBytes = 10,
        Sha256 = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
        Status = "ACTIVE",
        CreatedAt = fixture.Now
    };

    private async Task SeedAsync(Seed seed, Action<AppDbContext> extra)
    {
        await using var db = fixture.CreateContext();
        db.Tenants.Add(seed.Tenant);
        db.PlatformConnections.AddRange(seed.Marketplace, seed.Provider);
        db.Orders.Add(seed.Order);
        db.ShipmentPackages.Add(seed.Package);
        db.LegalEntityProfiles.Add(seed.Profile);
        db.InvoicePolicies.Add(seed.Policy);
        extra(db);
        await db.SaveChangesAsync();
    }

    private async Task DeleteTenantAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.IntegrationOutboxEvents.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.JobAttempts.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.AuditLogs.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.DashboardSnapshots.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.WebhookSubscriptions.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ShipmentDocuments.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.MarketplaceInvoiceReferenceHistories.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ManualOrderInvoiceDeliveryStates.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ManualOrderInvoiceDocuments.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.InvoiceDocuments.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.InvoiceLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.MarketplaceDeliveryStates.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Invoices.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.FileAssets.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.InvoicePolicies.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.LegalEntityProfiles.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ShipmentPackages.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Orders.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        // The invoice problem notices its invoices raised (InvoiceProblemNotices) hold the tenant row.
        await db.PanelNotifications.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(row => row.Id == tenantId).ExecuteDeleteAsync();
    }

    private OperationalDataMaintenanceService NewService(AppDbContext db, IDashboardReadService? dashboard = null) =>
        new(db, fixture.TimeProvider, dashboard ?? new NoDashboard(), NullLogger<OperationalDataMaintenanceService>.Instance);

    private sealed class NoDashboard : IDashboardReadService
    {
        public Task<DashboardBootstrapView> BootstrapAsync(Guid tenantId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ServiceResult<DashboardPerformanceView>> PerformanceAsync(Guid tenantId, DateOnly? from, DateOnly? to, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ServiceResult<DashboardCancellationsView>> CancellationsAsync(Guid tenantId, DateOnly? day, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task RebuildTenantAsync(Guid tenantId, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    // The worker's refresher saved the same snapshot row first: the rebuild's save finds a changed version.
    private sealed class FailingDashboard(int failures) : IDashboardReadService
    {
        public int Calls { get; private set; }
        public Task<DashboardBootstrapView> BootstrapAsync(Guid tenantId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ServiceResult<DashboardPerformanceView>> PerformanceAsync(Guid tenantId, DateOnly? from, DateOnly? to, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ServiceResult<DashboardCancellationsView>> CancellationsAsync(Guid tenantId, DateOnly? day, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task RebuildTenantAsync(Guid tenantId, CancellationToken cancellationToken) =>
            ++Calls <= failures ? throw new DbUpdateConcurrencyException("The snapshot row changed.") : Task.CompletedTask;
    }

    private sealed class RecordingStorage : IPrivateFileStorage
    {
        public List<(Guid TenantId, string Path)> Deleted { get; } = [];
        public Task<string> SaveAsync(Guid tenantId, string relativeName, string mimeType, Stream content, long maximumBytes, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<Stream> OpenReadAsync(Guid tenantId, string storedPath, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> DeleteAsync(Guid tenantId, string storedPath, CancellationToken cancellationToken)
        {
            Deleted.Add((tenantId, storedPath));
            return Task.FromResult(true);
        }
    }
}
