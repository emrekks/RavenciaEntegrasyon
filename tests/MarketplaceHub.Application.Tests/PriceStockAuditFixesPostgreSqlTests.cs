using System.Text.Json;
using System.Text.Json.Nodes;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Persistence.Migrations;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The price/stock audit of 30 Oct 2026, against PostgreSQL.
[Collection("postgres-integration")]
public sealed class PriceStockAuditFixesPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>, IAsyncLifetime
{
    private static readonly System.Collections.Concurrent.ConcurrentBag<Guid> CreatedTenants = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        var tenantIds = CreatedTenants.ToArray();
        if (tenantIds.Length == 0) return;
        await using var db = fixture.CreateContext();
        await db.JobAttempts.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
    }

    // Items 1, 5 and 7: an offer saved without a price change sends nothing; a safety stock change sends the new
    // quantity alone (no price), as a stock change of the offer.
    [PostgreSqlFact]
    public async Task OfferSave_SendsOnlyWhatChanged()
    {
        var tenant = NewTenant("offer-save");
        var n11 = NewConnection(tenant, "N11");
        var (product, variant) = NewVariant(tenant, "OS-1");
        var inventory = NewInventory(tenant, variant, 3m);
        var offer = NewOffer(tenant, n11, variant);
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(n11);
            seed.Products.Add(product);
            seed.ProductVariants.Add(variant);
            seed.InventoryItems.Add(inventory);
            seed.ChannelOffers.Add(offer);
            seed.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = n11.Id, VariantId = variant.Id, ExternalId = "OS-1" });
            await seed.SaveChangesAsync();
            // The offer's current values were sent.
            offer.LastPriceHash = PriceInventoryComposer.N11PriceHash(offer);
            offer.LastStockProjectionVersion = inventory.ProjectionVersion;
            offer.Version++;
            await seed.SaveChangesAsync();
        }

        await using (var db = fixture.CreateContext())
        {
            var service = new InventoryService(db, new CursorCodec(new EphemeralDataProtectionProvider(), TimeProvider.System), fixture.TimeProvider, new ConfigurationBuilder().Build());
            var unchanged = await service.UpdateOfferAsync(tenant.Id, Guid.CreateVersion7(), offer.Id, offer.Version, new(150m, 120m, "TRY", 20m, "INCLUDED", "HALF_EVEN", 0m, "ACTIVE", "Kaydet"), CancellationToken.None);
            Assert.True(unchanged.Succeeded, unchanged.Error?.Message);
            Assert.Equal(1, unchanged.Value!.PriceVersion);
            Assert.Equal("NO_EXTERNAL_CHANGES", (await new PriceInventoryComposer(db).BuildAsync(tenant.Id, n11.Id, new(), CancellationToken.None)).Error?.Code);

            var safety = await service.UpdateOfferAsync(tenant.Id, Guid.CreateVersion7(), offer.Id, unchanged.Value.Version, new(150m, 120m, "TRY", 20m, "INCLUDED", "HALF_EVEN", 1m, "ACTIVE", "Güvenlik stoğu"), CancellationToken.None);
            Assert.True(safety.Succeeded, safety.Error?.Message);
            Assert.Equal(1, safety.Value!.PriceVersion);
            Assert.False(await db.ChannelPriceHistory.AnyAsync(x => x.OfferId == offer.Id && x.PriceVersion > 1));
        }

        await using (var db = fixture.CreateContext())
        {
            // "güvenlik stoğu 1 ise total stok 3 ise pazaryerlerine 2 adet gidecektir"
            var draft = await new PriceInventoryComposer(db).BuildAsync(tenant.Id, n11.Id, new(), CancellationToken.None);
            Assert.True(draft.Succeeded, draft.Error?.Message);
            var line = Assert.Single(draft.Value!.Lines);
            Assert.Equal(2m, line.Quantity);
            // Owner rule of 18 Nov 2026: the price in force goes with every stock send.
            Assert.False(line.PriceOmitted);
            Assert.Equal(1m, line.SafetyStock);
            var sku = JsonNode.Parse(draft.Value.PayloadJson)!["payload"]!["skus"]![0]!.AsObject();
            Assert.Equal(2, sku["quantity"]!.GetValue<int>());
            Assert.True(sku.ContainsKey("salePrice"));
        }
    }

    // Item 2: the emergency stop switches the automatic policies off and cancels the automatic sends not yet submitted;
    // a send started from the panel and a batch already submitted (being polled) carry on.
    [PostgreSqlFact]
    public async Task EmergencyStop_LeavesManualSendsAndSubmittedBatches()
    {
        var tenant = NewTenant("stop-scope");
        var n11 = NewConnection(tenant, "N11");
        var automaticSubmit = PushJob(tenant, n11, "SUBMIT", automatic: true, JobStatus.Pending);
        var automaticPoll = PushJob(tenant, n11, "POLL", automatic: true, JobStatus.RetryScheduled);
        var panelSend = PushJob(tenant, n11, "SUBMIT", automatic: false, JobStatus.Pending);
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(n11);
            seed.ConnectionSyncPolicies.AddRange(new[] { MarketplaceExternalWritePolicies.Price, MarketplaceExternalWritePolicies.Stock }
                .Select(resourceType => new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = n11.Id, ResourceType = resourceType, IntervalSeconds = 0, Enabled = true, Version = 1 }));
            seed.IntegrationJobs.AddRange(automaticSubmit, automaticPoll, panelSend);
            await seed.SaveChangesAsync();
        }

        await using (var db = fixture.CreateContext())
        {
            var stop = await new PriceStockMonitorService(db, new ConfigurationBuilder().Build(), fixture.TimeProvider).StopAllAutomaticWritesAsync(tenant.Id, Guid.CreateVersion7(), "stop", CancellationToken.None);
            Assert.Equal((1, 2, 1), (stop.ConnectionsStopped, stop.PoliciesDisabled, stop.JobsCancelled));
        }

        await using var check = fixture.CreateContext();
        var statuses = await check.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToDictionaryAsync(x => x.Id, x => x.Status);
        Assert.Equal(JobStatus.Cancelled, statuses[automaticSubmit.Id]);
        Assert.Equal(JobStatus.RetryScheduled, statuses[automaticPoll.Id]);
        Assert.Equal(JobStatus.Pending, statuses[panelSend.Id]);
    }

    // Items 3 and 6: the data repair takes the missed line's unit from stock once (a second run changes nothing), keeps
    // what stock could not give as the line's shortfall, and releases a settled order's reservation without touching
    // on-hand. The order projection afterwards finds every line settled.
    [PostgreSqlFact]
    public async Task Repair_DeductsTheMissedLinesOnceAndReleasesSettledReservations()
    {
        var tenant = NewTenant("order-stock-repair");
        var trendyol = NewConnection(tenant, "TRENDYOL");
        var (product, missed) = NewVariant(tenant, "REP-1");
        var empty = NewVariant(tenant, "REP-2", product.Id).Variant;
        var reserved = NewVariant(tenant, "REP-3", product.Id).Variant;
        var missedItem = NewInventory(tenant, missed, 3m);
        var emptyItem = NewInventory(tenant, empty, 0m);
        var reservedItem = NewInventory(tenant, reserved, 0m);
        reservedItem.Reserved = 1m;
        var order = NewOrder(tenant, trendyol, "DELIVERED");
        var missedLine = NewLine(tenant, order, missed, shipped: true);
        var emptyLine = NewLine(tenant, order, empty, shipped: true);
        var reservedLine = NewLine(tenant, order, reserved, shipped: true);
        var reservation = new StockReservation { Id = Guid.CreateVersion7(), TenantId = tenant.Id, InventoryItemId = reservedItem.Id, SourceType = "ORDER_LINE", SourceId = reservedLine.Id.ToString("D"), Quantity = 1m, Status = ReservationStatus.Active, ExpiresAt = fixture.Now.AddDays(14), Version = 1 };
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(trendyol);
            seed.Products.Add(product);
            seed.ProductVariants.AddRange(missed, empty, reserved);
            seed.InventoryItems.AddRange(missedItem, emptyItem, reservedItem);
            seed.Orders.Add(order);
            seed.OrderLines.AddRange(missedLine, emptyLine, reservedLine);
            // What the old projection wrote for a line first read shipped: its unit as the baseline, nothing taken.
            seed.StockLedgerEntries.AddRange(Baseline(tenant, missedItem, missedLine, 1m), Baseline(tenant, emptyItem, emptyLine, 1m), Baseline(tenant, reservedItem, reservedLine, 0m));
            seed.StockReservations.Add(reservation);
            seed.OperationalIssues.Add(new OperationalIssue { Id = Guid.CreateVersion7(), TenantId = tenant.Id, DedupeKey = $"stock-order-consumption:{reservedLine.Id:N}", Code = "STOCK_ORDER_CONSUMPTION_BLOCKED", Summary = "x", Status = IssueStatus.Open, FirstSeenAt = fixture.Now, LastSeenAt = fixture.Now, OccurrenceCount = 1 });
            await seed.SaveChangesAsync();
        }

        var lines = new[] { (missedLine.Id.ToString("D"), missedItem.Id.ToString("D")), (emptyLine.Id.ToString("D"), emptyItem.Id.ToString("D")) };
        for (var run = 0; run < 2; run++)
        {
            await using var db = fixture.CreateContext();
            await db.Database.ExecuteSqlRawAsync(RepairOrderStockAndReleaseReservations.RepairMissedLinesSql(lines));
            await db.Database.ExecuteSqlRawAsync(RepairOrderStockAndReleaseReservations.ReleaseReservationsSql(tenant.Id));
        }

        async Task AssertItems()
        {
            await using var check = fixture.CreateContext();
            var items = await check.InventoryItems.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToDictionaryAsync(x => x.Id);
            Assert.Equal((2m, 0m, 2m, 2L), (items[missedItem.Id].OnHand, items[missedItem.Id].Reserved, items[missedItem.Id].Available, items[missedItem.Id].ProjectionVersion));
            Assert.Equal((0m, 0m, 0m, 1L), (items[emptyItem.Id].OnHand, items[emptyItem.Id].Reserved, items[emptyItem.Id].Available, items[emptyItem.Id].ProjectionVersion));
            Assert.Equal((0m, 0m, 0m, 2L), (items[reservedItem.Id].OnHand, items[reservedItem.Id].Reserved, items[reservedItem.Id].Available, items[reservedItem.Id].ProjectionVersion));
        }
        await AssertItems();
        await using (var check = fixture.CreateContext())
        {
            Assert.Equal(ReservationStatus.Released, (await check.StockReservations.AsNoTracking().SingleAsync(x => x.Id == reservation.Id)).Status);
            Assert.Equal(IssueStatus.Resolved, (await check.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id)).Status);
            var ledger = await check.StockLedgerEntries.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToListAsync();
            Assert.Equal(-1m, ledger.Where(x => x.InventoryItemId == missedItem.Id && x.MovementType == "ORDER_RECEIVED").Sum(x => x.QuantityDelta));
            Assert.Equal(1m, ledger.Where(x => x.InventoryItemId == emptyItem.Id && x.MovementType == OrderInventoryStockPolicy.ShortfallMovementType).Sum(x => x.QuantityDelta));
            Assert.Equal(1m, ledger.Where(x => x.InventoryItemId == reservedItem.Id && x.MovementType == OrderInventoryStockPolicy.ShortfallMovementType).Sum(x => x.QuantityDelta));
        }

        // The projection reading the order again moves nothing.
        await using (var db = fixture.CreateContext())
        {
            var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);
            var project = typeof(MarketplaceJobProcessor).GetMethod("ProjectOrderReservations", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            await (Task)project.Invoke(processor, [tenant.Id, trendyol.Id, new List<(OrderLine, DateTimeOffset)> { (missedLine, fixture.Now), (emptyLine, fixture.Now), (reservedLine, fixture.Now) }, CancellationToken.None])!;
            await db.SaveChangesAsync();
        }
        await AssertItems();
    }

    // QA-005 (audit 6 Dec 2026): a shortfall notice stays open while its line still carries the units stock could not give
    // (the owner's rule of 30 Oct: only a count or a cancellation closes it). A line whose shortfall marker went with its
    // deleted product, the stock taken over by a new baseline after the import (live 17 Nov 2026), closes in the daily pass;
    // nothing else changes, no stock moves.
    [PostgreSqlFact]
    public async Task ShortfallNotice_StaysWhileTheLineIsShort_AndClosesWhenItsShortfallMarkerIsGone()
    {
        var tenant = NewTenant("shortfall-orphans");
        var trendyol = NewConnection(tenant, "TRENDYOL");
        var (product, shortVariant) = NewVariant(tenant, "SF-1");
        var adopted = NewVariant(tenant, "SF-2", product.Id).Variant;
        var shortItem = NewInventory(tenant, shortVariant, 0m);
        var adoptedItem = NewInventory(tenant, adopted, 4m);
        var order = NewOrder(tenant, trendyol, "DELIVERED");
        var shortLine = NewLine(tenant, order, shortVariant, shipped: true);
        var adoptedLine = NewLine(tenant, order, adopted, shipped: true);
        OperationalIssue Notice(OrderLine line) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, DedupeKey = StockShortfallNotices.DedupeKey(line.Id), Code = StockShortfallNotices.IssueCode, Summary = "x", Status = IssueStatus.Open, FirstSeenAt = fixture.Now.AddDays(-20), LastSeenAt = fixture.Now.AddDays(-20), OccurrenceCount = 1 };
        var shortfall = Baseline(tenant, shortItem, shortLine, 1m);
        shortfall.MovementType = OrderInventoryStockPolicy.ShortfallMovementType;
        shortfall.IdempotencyKey = $"order-stock-shortfall:{shortItem.Id:N}:{shortLine.Id:N}";
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(trendyol);
            seed.Products.Add(product);
            seed.ProductVariants.AddRange(shortVariant, adopted);
            seed.InventoryItems.AddRange(shortItem, adoptedItem);
            seed.Orders.Add(order);
            seed.OrderLines.AddRange(shortLine, adoptedLine);
            seed.StockLedgerEntries.AddRange(Baseline(tenant, shortItem, shortLine, 0m), shortfall, Baseline(tenant, adoptedItem, adoptedLine, 1m));
            seed.OperationalIssues.AddRange(Notice(shortLine), Notice(adoptedLine));
            await seed.SaveChangesAsync();
        }

        await using (var db = fixture.CreateContext())
        {
            var resolved = await OrphanedOperationalIssues.ResolveAsync(db, tenant.Id, DateTimeOffset.UtcNow, 500, 5, OrphanedOperationalIssues.MaintenanceActor, CancellationToken.None);
            Assert.Equal(1, resolved[(StockShortfallNotices.IssueCode, OrphanedOperationalIssues.ConditionCleared)]);
            Assert.Single(resolved);
        }
        await using var check = fixture.CreateContext();
        var notices = await check.OperationalIssues.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToDictionaryAsync(x => x.DedupeKey);
        Assert.Equal(IssueStatus.Open, notices[StockShortfallNotices.DedupeKey(shortLine.Id)].Status);
        Assert.Equal(IssueStatus.Resolved, notices[StockShortfallNotices.DedupeKey(adoptedLine.Id)].Status);
        // No stock moved.
        var onHand = await check.InventoryItems.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToDictionaryAsync(x => x.Id, x => x.OnHand);
        Assert.Equal((0m, 4m), (onHand[shortItem.Id], onHand[adoptedItem.Id]));
    }

    // L52-3 (owner, 25 Dec 2026): an order the panel's stock could not give is one counted problem and one bell entry per MODEL, in
    // the owner's sentence; a stock set on any size of the model closes it. A line whose model has no code stays under Diğer.
    [PostgreSqlFact]
    public async Task AModelWhoseStockCouldNotGiveItsOrders_IsOneProblemAndRingsOnce_UntilItsStockIsSet()
    {
        var tenant = NewTenant("shortfall-model");
        var trendyol = NewConnection(tenant, "TRENDYOL");
        var brand = new Brand { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Name = "Ravencia", NormalizedName = "RAVENCIA", IsActive = true, CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };
        var (black, blackM) = NewVariant(tenant, "MZ035-1");
        var blackL = NewVariant(tenant, "MZ035-2", black.Id).Variant;
        var (red, redM) = NewVariant(tenant, "MZ035-3");
        var (codeless, codelessM) = NewVariant(tenant, "NOCODE");
        (black.BrandId, red.BrandId) = (brand.Id, brand.Id);
        blackM.ModelCode = blackL.ModelCode = redM.ModelCode = "mz035YNC";
        ProductVariant[] variants = [blackM, blackL, redM, codelessM];
        var items = variants.Select(variant => NewInventory(tenant, variant, 0m)).ToArray();
        var order = NewOrder(tenant, trendyol, "NEW");
        var lines = variants.Select(variant => NewLine(tenant, order, variant, shipped: false)).ToArray();
        OperationalIssue Notice(OrderLine line, DateTimeOffset at) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, DedupeKey = StockShortfallNotices.DedupeKey(line.Id), Code = StockShortfallNotices.IssueCode, Summary = "Sipariş stoğu kısmen düşürüldü.", Status = IssueStatus.Open, FirstSeenAt = at, LastSeenAt = at, OccurrenceCount = 1 };
        StockLedgerEntry Short(int index)
        {
            var row = Baseline(tenant, items[index], lines[index], 1m);
            (row.MovementType, row.IdempotencyKey) = (OrderInventoryStockPolicy.ShortfallMovementType, $"order-stock-shortfall:{items[index].Id:N}:{lines[index].Id:N}");
            return row;
        }
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(trendyol);
            seed.Brands.Add(brand);
            seed.Products.AddRange(black, red, codeless);
            seed.ProductVariants.AddRange(variants);
            seed.InventoryItems.AddRange(items);
            seed.Orders.Add(order);
            seed.OrderLines.AddRange(lines);
            seed.StockLedgerEntries.AddRange(Enumerable.Range(0, 4).Select(Short));
            seed.OperationalIssues.AddRange(Notice(lines[0], fixture.Now.AddDays(-2)), Notice(lines[1], fixture.Now.AddDays(-1)), Notice(lines[3], fixture.Now));
            await seed.SaveChangesAsync();
        }
        async Task<int> SyncAndRingAsync()
        {
            await using (var db = fixture.CreateContext()) await new OperationalIssueSync(db, TimeProvider.System).RunAsync(CancellationToken.None);
            await using (var db = fixture.CreateContext()) await OperationalIssueAlerts.RaiseAsync(db, DateTimeOffset.UtcNow, CancellationToken.None);
            await using var read = fixture.CreateContext();
            return await read.PanelNotifications.CountAsync(x => x.TenantId == tenant.Id);
        }
        async Task<OperationalProblemsView> ListAsync(string? kind = null)
        {
            await using var db = fixture.CreateContext();
            return await new OperationalProblemService(db).ListAsync(tenant.Id, new OperationalProblemQuery("open", null, kind, null, 1, 50), CancellationToken.None);
        }

        Assert.Equal(1, await SyncAndRingAsync());
        Assert.Equal(1, await SyncAndRingAsync());
        var listed = await ListAsync();
        var problem = Assert.Single(listed.Items);
        Assert.Equal(1, listed.Counts.Open);
        Assert.Equal((OperationalIssueKinds.StockShortfall, "mz035YNC", 2, "Stok olmadığı için stoktan düşülemedi. Bu modelin stoklarını kontrol et.", (string?)null, false), (problem.Kind, problem.Subject, problem.OccurrenceCount, problem.Headline, problem.NextStep, problem.CanResolve));
        await using (var db = fixture.CreateContext())
        {
            var bell = await db.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
            Assert.Equal(("Stoktan Düşülemedi", "mz035YNC: stok olmadığı için stoktan düşülemedi. Bu modelin stoklarını kontrol et."), (bell.Title, bell.Message));
        }
        // The model's own notices are not listed beside it; the line of a model without a code is, as before.
        Assert.Equal("Sipariş stoğu kısmen düşürüldü.", Assert.Single((await ListAsync(OperationalProblems.OtherKind)).Items).Headline);

        // Seen, it leaves the count; it stays seen until another order of the model finds no stock.
        await using (var db = fixture.CreateContext())
            Assert.True((await new OperationalIssueService(db, TimeProvider.System).AcknowledgeAsync(tenant.Id, problem.Id, false, Guid.CreateVersion7(), "test", CancellationToken.None)).Succeeded);
        await SyncAndRingAsync();
        Assert.Equal((0, 1), ((await ListAsync()).Counts.Open, (await ListAsync()).Counts.Seen));
        await using (var db = fixture.CreateContext())
        {
            db.OperationalIssues.Add(Notice(lines[2], DateTimeOffset.UtcNow.AddMinutes(1)));
            await db.SaveChangesAsync();
        }
        await SyncAndRingAsync();
        Assert.Equal(3, Assert.Single((await ListAsync()).Items).OccurrenceCount);

        // The owner sets one size's stock: the whole model counts as checked, at once and after the next pass.
        await using (var db = fixture.CreateContext())
        {
            var service = new InventoryService(db, new CursorCodec(new EphemeralDataProtectionProvider(), TimeProvider.System), fixture.TimeProvider, new ConfigurationBuilder().Build());
            var set = await service.SetOnHandAsync(tenant.Id, Guid.CreateVersion7(), blackM.Id, new StockSetCommand(7m, 0m, "Sayım", "shortfall-model"), $"shortfall-model-{Guid.NewGuid():N}", "shortfall", CancellationToken.None);
            Assert.True(set.Succeeded, set.Error?.Message);
        }
        for (var pass = 0; pass < 2; pass++)
        {
            Assert.Empty((await ListAsync()).Items);
            await using (var db = fixture.CreateContext())
                Assert.Equal([StockShortfallNotices.DedupeKey(lines[3].Id)], await db.OperationalIssues.Where(x => x.TenantId == tenant.Id && x.Status != IssueStatus.Resolved).Select(x => x.DedupeKey).ToListAsync());
            await SyncAndRingAsync();
        }
    }

    private static StockLedgerEntry Baseline(Tenant tenant, InventoryItem item, OrderLine line, decimal quantity) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant.Id,
        InventoryItemId = item.Id,
        MovementType = "ORDER_STOCK_BASELINE",
        QuantityDelta = quantity,
        SourceType = "ORDER_LINE",
        SourceId = line.Id.ToString("D"),
        SourceEventId = $"baseline:{line.Id:D}",
        IdempotencyKey = $"order-stock-baseline:{item.Id:N}:{line.Id:D}",
        OccurredAt = DateTimeOffset.UtcNow,
        RecordedAt = DateTimeOffset.UtcNow,
        CorrelationId = $"order:{line.OrderId:N}"
    };

    private Order NewOrder(Tenant tenant, PlatformConnection connection, string status) => new Order
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant.Id,
        ConnectionId = connection.Id,
        ExternalOrderId = $"ord-{Guid.NewGuid():N}",
        OrderNumber = $"ord-{Guid.NewGuid():N}"[..20],
        Currency = "TRY",
        GrossAmount = 300m,
        NetAmount = 300m,
        OrderedAt = fixture.Now.AddHours(-2),
        LastRemoteModifiedAt = fixture.Now.AddHours(-1),
        CustomerSnapshotJson = "{}",
        ShipmentAddressSnapshotJson = "{}",
        InvoiceAddressSnapshotJson = "{}",
        DerivedStatus = status,
        CreatedAt = fixture.Now,
        UpdatedAt = fixture.Now,
        Version = 1
    }.Derived();

    private static OrderLine NewLine(Tenant tenant, Order order, ProductVariant variant, bool shipped) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant.Id,
        OrderId = order.Id,
        VariantId = variant.Id,
        ExternalLineId = $"line-{variant.Sku}",
        Sku = variant.Sku,
        TitleSnapshot = variant.Sku,
        OrderedQuantity = 1m,
        ShippedQuantity = shipped ? 1m : 0m,
        DeliveredQuantity = shipped ? 1m : 0m,
        UnitPrice = 100m,
        VatRate = 20m,
        RawStatus = shipped ? "Delivered" : "Created"
    };

    private static IntegrationJob PushJob(Tenant tenant, PlatformConnection connection, string phase, bool automatic, JobStatus status)
    {
        var id = Guid.CreateVersion7();
        var payload = JsonSerializer.Serialize(new PriceInventoryJobPayload(id, connection.Id, phase, "h", "{}", [], phase == "POLL" ? "op-1" : null, phase == "POLL" ? DateTimeOffset.UtcNow : null, Automatic: automatic));
        return new IntegrationJob
        {
            Id = id,
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            JobType = MarketplaceJobTypes.PriceInventorySync,
            PayloadJson = payload,
            PayloadVersion = 1,
            PayloadHash = "h",
            JobDedupKey = $"test-push:{id:N}",
            EffectIdempotencyKey = $"test-push:{id:N}",
            TriggerType = automatic ? "system" : "user",
            Status = status,
            AvailableAt = DateTimeOffset.UtcNow,
            CorrelationId = "test",
            CreatedAt = DateTimeOffset.UtcNow,
            Version = 1
        }.Stamped();
    }

    private static Tenant NewTenant(string code)
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}", DisplayName = code, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow, Version = 1 };
        CreatedTenants.Add(tenant.Id);
        return tenant;
    }

    private static PlatformConnection NewConnection(Tenant tenant, string platformCode) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant.Id,
        PublicId = Guid.CreateVersion7(),
        PlatformCode = platformCode,
        Environment = "PRODUCTION",
        DisplayName = $"{platformCode} denetim testi",
        ExternalStoreId = $"store-{Guid.NewGuid():N}",
        Status = "ACTIVE",
        ApiVersion = "V1",
        SettingsJson = "{\"ExternalWritesEnabled\":true}",
        Version = 1
    };

    private static (Product Product, ProductVariant Variant) NewVariant(Tenant tenant, string sku, Guid? productId = null)
    {
        var now = DateTimeOffset.UtcNow;
        var product = new Product { Id = productId ?? Guid.CreateVersion7(), TenantId = tenant.Id, Title = $"Ürün {sku}", Description = "Denetim testi", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        var barcode = $"869{Guid.NewGuid().ToString("N")[..10]}";
        var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = sku, SkuNormalized = sku.ToUpperInvariant(), Barcode = barcode, BarcodeNormalized = barcode.ToUpperInvariant(), OptionSignature = sku, CreatedAt = now, UpdatedAt = now };
        return (product, variant);
    }

    private static InventoryItem NewInventory(Tenant tenant, ProductVariant variant, decimal onHand) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant.Id,
        VariantId = variant.Id,
        LocationCode = "MAIN",
        OnHand = onHand,
        Available = onHand,
        ProjectionVersion = 1,
        Version = 1
    };

    private static ChannelOffer NewOffer(Tenant tenant, PlatformConnection connection, ProductVariant variant) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant.Id,
        ConnectionId = connection.Id,
        VariantId = variant.Id,
        ListPrice = 150m,
        SalePrice = 120m,
        Currency = "TRY",
        VatRate = 20m,
        VatInclusion = "INCLUDED",
        RoundingMode = "HALF_EVEN",
        Status = "ACTIVE",
        PriceVersion = 1,
        Version = 1
    };
}
