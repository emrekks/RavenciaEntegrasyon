using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Persistence.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ReturnUnitsOrdersBeforeOpeningTook on PostgreSQL: in a workspace opened on 30 Dec 2026 or later a card gets back what orders placed
// before its opening took, once; an order placed after it, a card counted since and an older workspace stay as they are. What the
// repair leaves is what the order projection expects: another read of the same lines moves nothing.
[Collection("postgres-integration")]
public sealed class ReturnUnitsOrdersBeforeOpeningTookPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset FirstTenantOpened = new(2026, 12, 30, 13, 18, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset CardOpened = new(2026, 12, 30, 13, 33, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Before = new(2026, 11, 5, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset After = CardOpened.AddMinutes(3);

    [PostgreSqlFact]
    public async Task Gives_back_once_what_orders_before_the_opening_took_and_nothing_else()
    {
        await using var seed = fixture.CreateContext();
        var firm = new Firm(seed, FirstTenantOpened);
        var twoOld = firm.Card("TWO-OLD", opening: 5m, onHand: 3m);
        twoOld.Took(Before, 1m); twoOld.Took(Before, 1m);
        var oldAndNew = firm.Card("OLD-AND-NEW", opening: 5m, onHand: 3m);
        oldAndNew.Took(Before, 1m); oldAndNew.Took(After, 1m);
        var givenBack = firm.Card("CANCELLED-SINCE", opening: 5m, onHand: 5m);
        givenBack.Took(Before, 0m);
        var shortOld = firm.Card("SHORT-OLD", opening: 1m, onHand: 0m);
        shortOld.Took(Before, 1m);
        var shortLine = shortOld.Short(Before);
        // The old order emptied the card, two sales since found nothing: the unit that comes back is the first one's.
        var soldOut = firm.Card("SOLD-OUT", opening: 1m, onHand: 0m);
        soldOut.Took(Before, 1m);
        var laterSale = soldOut.Short(After.AddMinutes(1));
        var firstSale = soldOut.Short(After);
        var emptyOld = firm.Card("EMPTY-OLD", opening: 0m, onHand: 0m);
        var emptyLine = emptyOld.Short(Before);
        var emptyNew = firm.Card("EMPTY-NEW", opening: 0m, onHand: 0m);
        var emptyNewLine = emptyNew.Short(After);
        var counted = firm.Card("COUNTED", opening: 5m, onHand: 7m);
        counted.Took(Before, 1m); counted.Counted("MANUAL_ADJUSTMENT", 3m);
        var reread = firm.Card("READ-AGAIN", opening: 5m, onHand: 5m);
        reread.Took(Before, 1m); reread.Counted("MARKETPLACE_STOCK_IMPORT", 1m);
        var older = new Firm(seed, FirstTenantOpened.AddMonths(-4));
        var olderCard = older.Card("OLDER", opening: 5m, onHand: 4m);
        olderCard.Took(Before, 1m);
        var olderShort = older.Card("OLDER-SHORT", opening: 0m, onHand: 0m).Short(Before);
        // The day before, in Istanbul: not a workspace of the release that read its orders this way.
        var dayBefore = new Firm(seed, new DateTimeOffset(2026, 12, 29, 20, 59, 59, TimeSpan.Zero));
        var dayBeforeCard = dayBefore.Card("DAY-BEFORE", opening: 5m, onHand: 4m);
        dayBeforeCard.Took(Before, 1m);
        await seed.SaveChangesAsync();
        Guid[] tenants = [firm.TenantId, older.TenantId, dayBefore.TenantId];
        // What writing the cards themselves announced; the repair and the reads after it add none.
        var events = await seed.IntegrationOutboxEvents.CountAsync(x => tenants.Contains(x.TenantId));
        try
        {
            await using (var db = fixture.CreateContext())
            {
                await using var transaction = await db.Database.BeginTransactionAsync();
                await RunAsync(db);
                await transaction.CommitAsync();
            }
            await Check();
            // Again, and after another read of every line: nothing moves.
            await using (var db = fixture.CreateContext()) await RunAsync(db);
            foreach (var owner in new[] { firm, older, dayBefore })
            {
                await using var db = fixture.CreateContext();
                var stored = await db.OrderLines.Where(x => x.TenantId == owner.TenantId).ToListAsync();
                await new OrderIngestionService(db, new IssueRecorder(db), new SyncCursorStore(db), fixture.TimeProvider, null, new JobRunContext())
                    .ProjectOrderReservations(owner.TenantId, owner.ConnectionId, stored.Select(line => (line, After.AddHours(1))), CancellationToken.None);
                await db.SaveChangesAsync();
            }
            await Check();

            // The first sale is cancelled: the unit it was given comes back to the card.
            await CancelAsync(firstSale, soldOut, 1m);
            // An old order cancelled now gives its unit back, the one it could not take from stock too.
            await CancelAsync(shortLine, shortOld, 2m);
        }
        finally
        {
            foreach (var tenantId in tenants) await DeleteAsync(tenantId);
        }

        async Task CancelAsync(Guid lineId, Card card, decimal expected)
        {
            await using var db = fixture.CreateContext();
            var line = await db.OrderLines.SingleAsync(x => x.Id == lineId);
            line.CancelledQuantity = 1m;
            await new OrderIngestionService(db, new IssueRecorder(db), new SyncCursorStore(db), fixture.TimeProvider, null, new JobRunContext())
                .ProjectOrderReservations(firm.TenantId, firm.ConnectionId, [(line, After.AddHours(2))], CancellationToken.None);
            await db.SaveChangesAsync();
            Assert.Equal(expected, (await db.InventoryItems.AsNoTracking().SingleAsync(x => x.Id == card.ItemId)).OnHand);
        }

        async Task Check()
        {
            await using var db = fixture.CreateContext();
            var items = await db.InventoryItems.AsNoTracking().Where(x => tenants.Contains(x.TenantId)).ToDictionaryAsync(x => x.Id);
            (decimal, decimal, long) Of(Card card) => (items[card.ItemId].OnHand, items[card.ItemId].Available, items[card.ItemId].Version);
            Assert.Equal((5m, 5m, 2L), Of(twoOld));
            Assert.Equal((4m, 4m, 2L), Of(oldAndNew));
            Assert.Equal((1m, 1m, 2L), Of(shortOld));
            Assert.Equal((0m, 0m, 2L), Of(soldOut));
            Assert.All(new[] { (givenBack, 5m), (emptyOld, 0m), (emptyNew, 0m), (counted, 7m), (reread, 5m), (olderCard, 4m), (dayBeforeCard, 4m) }, x => Assert.Equal((x.Item2, x.Item2, 1L), Of(x.Item1)));

            var repaired = await db.AuditLogs.AsNoTracking().Where(x => tenants.Contains(x.TenantId!.Value) && x.Action == "OPENING_STOCK_REPAIRED").ToListAsync();
            Assert.Equal(new[] { twoOld, oldAndNew, shortOld, soldOut }.Select(x => x.VariantId.ToString()).Order(), repaired.Select(x => x.TargetId).Order());
            Assert.Contains("(2 adet)", repaired.Single(x => x.TargetId == twoOld.VariantId.ToString()).Reason, StringComparison.Ordinal);

            var markers = await db.StockLedgerEntries.AsNoTracking().Where(x => tenants.Contains(x.TenantId) && x.MovementType == MarketplaceStockImportPolicy.EmptyOpeningMovementType).Select(x => x.InventoryItemId).ToListAsync();
            Assert.Equal(new[] { emptyOld.ItemId, emptyNew.ItemId }.Order(), markers.Order());

            var open = await db.OperationalIssues.AsNoTracking().Where(x => tenants.Contains(x.TenantId!.Value) && x.Status != IssueStatus.Resolved).Select(x => x.DedupeKey).ToListAsync();
            Assert.Equal(new[] { StockShortfallNotices.DedupeKey(emptyNewLine), StockShortfallNotices.DedupeKey(olderShort), StockShortfallNotices.DedupeKey(laterSale) }.Order(), open.Order());
            Assert.Equal(3, await db.OperationalIssues.CountAsync(x => tenants.Contains(x.TenantId!.Value) && x.Status == IssueStatus.Resolved && x.ResolvedAt != null && x.ResolutionKind == OperationalIssueKinds.ResolvedAuto));
            foreach (var settled in new[] { shortLine, emptyLine, firstSale })
                Assert.Equal(0m, await db.StockLedgerEntries.Where(x => x.SourceId == settled.ToString() && x.MovementType == OrderInventoryStockPolicy.ShortfallMovementType).SumAsync(x => x.QuantityDelta));
            Assert.Equal(events, await db.IntegrationOutboxEvents.CountAsync(x => tenants.Contains(x.TenantId)));
        }
    }

    // A count that is being saved while the repair runs: the repair waits for it, sees it and leaves the card alone.
    [PostgreSqlFact]
    public async Task A_count_saved_while_the_repair_waits_is_kept()
    {
        await using var seed = fixture.CreateContext();
        var firm = new Firm(seed, FirstTenantOpened);
        var card = firm.Card("COUNTED-MEANWHILE", opening: 5m, onHand: 4m);
        card.Took(Before, 1m);
        await seed.SaveChangesAsync();
        try
        {
            await using var counting = fixture.CreateContext();
            await using var count = await counting.Database.BeginTransactionAsync();
            var item = await counting.InventoryItems.SingleAsync(x => x.Id == card.ItemId);
            item.OnHand = item.Available = 10m;
            counting.StockLedgerEntries.Add(new StockLedgerEntry { Id = Guid.CreateVersion7(), TenantId = firm.TenantId, InventoryItemId = card.ItemId, MovementType = "MANUAL_ADJUSTMENT", QuantityDelta = 6m, SourceType = "TEST", SourceId = "count", SourceEventId = "count", IdempotencyKey = $"count-{card.ItemId:N}", OccurredAt = After, RecordedAt = After, CorrelationId = "test" });
            await counting.SaveChangesAsync();

            await using var db = fixture.CreateContext();
            await using var transaction = await db.Database.BeginTransactionAsync();
            var processId = await db.Database.SqlQueryRaw<int>("SELECT pg_backend_pid() AS \"Value\"").SingleAsync();
            var repair = RunAsync(db);
            await using (var watch = fixture.CreateContext())
            {
                var until = DateTime.UtcNow.AddSeconds(20);
                while (!await watch.Database.SqlQueryRaw<bool>("SELECT coalesce(bool_or(wait_event_type = 'Lock'), false) AS \"Value\" FROM pg_stat_activity WHERE pid = {0}", processId).SingleAsync())
                {
                    Assert.False(repair.IsCompleted || DateTime.UtcNow > until, "The repair did not wait for the card.");
                    await Task.Delay(50);
                }
            }
            await count.CommitAsync();
            await repair;
            await transaction.CommitAsync();
            Assert.Equal(10m, (await seed.InventoryItems.AsNoTracking().SingleAsync(x => x.Id == card.ItemId)).OnHand);
        }
        finally { await DeleteAsync(firm.TenantId); }
    }

    [Fact]
    public void The_way_back_changes_nothing() => Assert.Empty(new ReturnUnitsOrdersBeforeOpeningTook().DownOperations);

    private static async Task RunAsync(AppDbContext db)
    {
        foreach (var operation in new ReturnUnitsOrdersBeforeOpeningTook().UpOperations) await db.Database.ExecuteSqlRawAsync(Assert.IsType<SqlOperation>(operation).Sql);
    }

    private async Task DeleteAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.AuditLogs.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OperationalIssues.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.StockLedgerEntries.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OrderLines.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Orders.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.InventoryItems.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ProductVariants.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Products.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(x => x.Id == tenantId).ExecuteDeleteAsync();
    }

    private sealed class Firm
    {
        private readonly AppDbContext db;
        public Guid TenantId { get; } = Guid.CreateVersion7();
        public Guid ConnectionId { get; } = Guid.CreateVersion7();

        public Firm(AppDbContext db, DateTimeOffset createdAt)
        {
            this.db = db;
            db.Tenants.Add(new Tenant { Id = TenantId, Code = $"opening-{TenantId:N}", DisplayName = "Opening", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = createdAt, UpdatedAt = createdAt, Version = 1 });
            db.PlatformConnections.Add(new PlatformConnection { Id = ConnectionId, TenantId = TenantId, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "PRODUCTION", DisplayName = "Trendyol", ExternalStoreId = $"store-{ConnectionId:N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}" });
        }

        public Card Card(string sku, decimal opening, decimal onHand)
        {
            var product = new Product { Id = Guid.CreateVersion7(), TenantId = TenantId, Title = sku, Status = ProductStatus.Active, CreatedAt = CardOpened, UpdatedAt = CardOpened };
            var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = TenantId, ProductId = product.Id, Sku = sku, SkuNormalized = sku, OptionSignature = "Beden: L", CreatedAt = CardOpened, UpdatedAt = CardOpened };
            var item = new InventoryItem { Id = Guid.CreateVersion7(), TenantId = TenantId, VariantId = variant.Id, LocationCode = "MAIN", OnHand = onHand, Available = onHand, ObservedRemoteQuantity = opening, ObservedRemoteAt = CardOpened, ReconciledAt = CardOpened };
            db.Products.Add(product); db.ProductVariants.Add(variant); db.InventoryItems.Add(item);
            var card = new Card(db, this, variant.Id, item.Id);
            if (opening > 0) card.Row("IMPORT_OPENING", opening, MarketplaceStockImportPolicy.SourceType, ConnectionId.ToString("D"), CardOpened);
            return card;
        }
    }

    private sealed class Card(AppDbContext db, Firm firm, Guid variantId, Guid itemId)
    {
        public Guid VariantId => variantId;
        public Guid ItemId => itemId;

        public void Row(string type, decimal delta, string sourceType, string sourceId, DateTimeOffset at)
        {
            var key = $"{type}-{Guid.NewGuid():N}";
            db.StockLedgerEntries.Add(new StockLedgerEntry { Id = Guid.CreateVersion7(), TenantId = firm.TenantId, InventoryItemId = itemId, MovementType = type, QuantityDelta = delta, SourceType = sourceType, SourceId = sourceId, SourceEventId = key, IdempotencyKey = key, OccurredAt = at, RecordedAt = at, CorrelationId = "test" });
        }

        // A delivered order's line that took a unit as the release before did: no baseline, the unit from stock. 0: taken and given back.
        public Guid Took(DateTimeOffset orderedAt, decimal held)
        {
            var line = Line(orderedAt, cancelled: 1m - held);
            Row("ORDER_RECEIVED", -1m, "ORDER_LINE", line.ToString("D"), CardOpened.AddMinutes(1));
            if (held == 0m) Row("ORDER_RECEIVED", 1m, "ORDER_LINE", line.ToString("D"), CardOpened.AddMinutes(2));
            return line;
        }

        public Guid Short(DateTimeOffset orderedAt)
        {
            var line = Line(orderedAt, cancelled: 0m);
            Row(OrderInventoryStockPolicy.ShortfallMovementType, 1m, "ORDER_LINE", line.ToString("D"), CardOpened.AddMinutes(1));
            db.OperationalIssues.Add(new OperationalIssue { Id = Guid.CreateVersion7(), TenantId = firm.TenantId, DedupeKey = StockShortfallNotices.DedupeKey(line), Code = StockShortfallNotices.IssueCode, Summary = "Stok yok", Status = IssueStatus.Open, FirstSeenAt = CardOpened, LastSeenAt = CardOpened, OccurrenceCount = 1 });
            return line;
        }

        public void Counted(string type, decimal delta) => Row(type, delta, "TEST", "count", CardOpened.AddMinutes(5));

        private Guid Line(DateTimeOffset orderedAt, decimal cancelled)
        {
            var number = Guid.NewGuid().ToString("N");
            var order = new Order
            {
                Id = Guid.CreateVersion7(),
                TenantId = firm.TenantId,
                ConnectionId = firm.ConnectionId,
                ExternalOrderId = $"ext-{number}",
                OrderNumber = number,
                Currency = "TRY",
                OrderedAt = orderedAt,
                LastRemoteModifiedAt = orderedAt,
                CustomerSnapshotJson = "{}",
                ShipmentAddressSnapshotJson = "{}",
                InvoiceAddressSnapshotJson = "{}",
                DerivedStatus = "DELIVERED",
                CreatedAt = orderedAt,
                UpdatedAt = orderedAt
            }.Derived();
            var line = new OrderLine
            {
                Id = Guid.CreateVersion7(),
                TenantId = firm.TenantId,
                OrderId = order.Id,
                ExternalLineId = $"line-{number}",
                VariantId = variantId,
                Sku = "S",
                Barcode = "S",
                TitleSnapshot = "Ürün",
                SourceSnapshotJson = "{}",
                OrderedQuantity = 1m,
                CancelledQuantity = cancelled,
                UnitPrice = 100m,
                VatRate = 10m,
                RawStatus = "DELIVERED"
            };
            db.Orders.Add(order); db.OrderLines.Add(line);
            Row("ORDER_STOCK_BASELINE", 0m, "ORDER_LINE", line.Id.ToString("D"), CardOpened.AddMinutes(1));
            return line.Id;
        }
    }
}
