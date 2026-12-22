using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner rule (2 Dec 2026): a problem drops when its cause is over; its age proves nothing (ReadableIssueCauses). Before,
// every record not seen for 30 days was closed as STALE, also while its invoice or its stock still waited (19 Dec 2026).
public sealed partial class PostgreSqlInvoicingDeepAuditTests
{
    [PostgreSqlFact]
    public async Task AnInvoiceStillAwaitingItsAdjustment_KeepsItsProblemOpen_HoweverOldItIs()
    {
        var seed = NewSeed("cause-invoice", InvoiceStatus.Completed);
        seed.Order.DerivedStatus = "CANCELLED";
        await SeedAsync(seed);
        try
        {
            await using (var db = fixture.CreateContext())
            {
                Assert.Equal(1, await InvoiceAdjustmentTracking.FlagAdjustmentsAsync(db, seed.Tenant.Id, fixture.Now, CancellationToken.None));
                await db.SaveChangesAsync();
            }
            var key = InvoiceAdjustmentTracking.AdjustmentIssueKey(seed.Invoice.Id);
            await AgeAndMarkSeenAsync(seed.Tenant.Id);

            await RetentionPassAsync();

            var waiting = await CauseIssueAsync(seed.Tenant.Id, key);
            Assert.Equal((IssueStatus.Open, (string?)null), (waiting.Status, waiting.ResolutionKind));
            Assert.True(waiting.LastSeenAt > DateTimeOffset.UtcNow.AddDays(-1));
            Assert.NotNull(waiting.AcknowledgedAt);

            // The invoice was cancelled: the cause is over, and the record says it closed for that, not for its age.
            await using (var db = fixture.CreateContext())
                await db.Invoices.Where(x => x.Id == seed.Invoice.Id).ExecuteUpdateAsync(x => x.SetProperty(i => i.Status, InvoiceStatus.Cancelled).SetProperty(i => i.OrderFiscalGuarded, false));
            await AgeAndMarkSeenAsync(seed.Tenant.Id);
            await RetentionPassAsync();
            var over = await CauseIssueAsync(seed.Tenant.Id, key);
            Assert.Equal((IssueStatus.Resolved, OperationalIssueKinds.ResolvedAuto), (over.Status, over.ResolutionKind));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // A record age closed before this rule: the scan does not open it again, as an invoice already in AdjustmentRequired is
    // not one of its candidates. The owner is shown the list instead (no migration reopens them).
    [PostgreSqlFact]
    public async Task AnAdjustmentProblemClosedByAgeEarlier_IsNotReopenedByTheInvoiceScan()
    {
        var seed = NewSeed("cause-closed", InvoiceStatus.Completed);
        seed.Order.DerivedStatus = "CANCELLED";
        await SeedAsync(seed);
        try
        {
            await using (var db = fixture.CreateContext())
            {
                await InvoiceAdjustmentTracking.FlagAdjustmentsAsync(db, seed.Tenant.Id, fixture.Now, CancellationToken.None);
                await db.SaveChangesAsync();
                await db.OperationalIssues.Where(x => x.TenantId == seed.Tenant.Id).ExecuteUpdateAsync(x => x.SetProperty(i => i.Status, IssueStatus.Resolved).SetProperty(i => i.ResolutionKind, OperationalIssueKinds.ResolvedStale));
            }
            await using (var db = fixture.CreateContext())
            {
                Assert.Equal(0, await InvoiceAdjustmentTracking.FlagAdjustmentsAsync(db, seed.Tenant.Id, fixture.Now, CancellationToken.None));
                await db.SaveChangesAsync();
            }
            Assert.Equal(IssueStatus.Resolved, (await CauseIssueAsync(seed.Tenant.Id, InvoiceAdjustmentTracking.AdjustmentIssueKey(seed.Invoice.Id))).Status);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task AStockShortfallARefusedLineAndABrokenLink_StayOpenUntilTheirCauseIsOver()
    {
        var seed = NewSeed("cause-stock", InvoiceStatus.Completed);
        var (tenantId, connectionId, now) = (seed.Tenant.Id, seed.Marketplace.Id, DateTimeOffset.UtcNow);
        var line = NewOrderLine(seed, "S", 60m);
        var sku = $"RC-{Guid.NewGuid():N}"[..14];
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenantId, Title = "Ürün", Description = "Neden testi", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenantId, ProductId = product.Id, Sku = sku, SkuNormalized = sku.ToUpperInvariant(), OptionSignature = sku, CreatedAt = now, UpdatedAt = now };
        var item = new InventoryItem { Id = Guid.CreateVersion7(), TenantId = tenantId, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 0m, Available = 0m };
        var effect = new ExternalEffectRecord { Id = Guid.CreateVersion7(), TenantId = tenantId, EffectType = "TEST", IdempotencyKey = $"cause:{Guid.NewGuid():N}", CreatedAt = now, CompletedAt = now, Outcome = ExternalEffectReconcilePolicy.UnresolvedOutcome, ConnectionId = connectionId };
        var stockKey = StockShortfallNotices.DedupeKey(line.Id);
        var (lineKey, linkKey, effectKey, pastKey) = ($"price-inventory:{connectionId}:{sku}:ListingNotFound", $"variant-link-rejected:{connectionId}", $"external-effect:{effect.Id}", $"external-effect:{Guid.CreateVersion7()}");
        await SeedAsync(seed, db =>
        {
            db.OrderLines.Add(line); db.Products.Add(product); db.ProductVariants.Add(variant); db.InventoryItems.Add(item); db.ExternalEffectRecords.Add(effect);
            db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, VariantId = variant.Id, ExternalId = sku, HealthStatus = MarketplaceVariantLinkHealth.Rejected, Version = 1 });
            db.StockLedgerEntries.Add(new StockLedgerEntry
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                InventoryItemId = item.Id,
                MovementType = OrderInventoryStockPolicy.ShortfallMovementType,
                QuantityDelta = 1m,
                SourceType = "ORDER_LINE",
                SourceId = line.Id.ToString("D"),
                SourceEventId = $"shortfall:{line.Id:N}",
                IdempotencyKey = $"order-stock-shortfall:{item.Id:N}:{line.Id:N}",
                OccurredAt = now,
                RecordedAt = now,
                CorrelationId = "cause-stock"
            });
            foreach (var (key, code) in new[] { (stockKey, StockShortfallNotices.IssueCode), (lineKey, "ListingNotFound"), (linkKey, "VARIANT_LINK_REJECTED"), (effectKey, "EXTERNAL_EFFECT_UNRESOLVED"), (pastKey, "EXTERNAL_EFFECT_UNRESOLVED") })
                db.OperationalIssues.Add(new OperationalIssue { Id = Guid.CreateVersion7(), TenantId = tenantId, DedupeKey = key, Code = code, Summary = "Neden testi.", Status = IssueStatus.Open, FirstSeenAt = now, LastSeenAt = now, OccurrenceCount = 1 });
        });
        try
        {
            await AgeAndMarkSeenAsync(tenantId);
            await RetentionPassAsync();
            foreach (var key in new[] { stockKey, lineKey, linkKey, effectKey })
                Assert.Equal((key, IssueStatus.Open), (key, (await CauseIssueAsync(tenantId, key)).Status));
            // A past write whose record is no longer kept: no row can say more, so age closes it, as before.
            var past = await CauseIssueAsync(tenantId, pastKey);
            Assert.Equal((IssueStatus.Resolved, OperationalIssueKinds.ResolvedStale), (past.Status, past.ResolutionKind));
            // Nothing said the refused line's cause was seen again: its last sighting stays what it was.
            Assert.True((await CauseIssueAsync(tenantId, lineKey)).LastSeenAt < now.AddDays(-30));

            await using (var db = fixture.CreateContext())
            {
                await db.StockLedgerEntries.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
                await db.MarketplaceVariantLinks.Where(x => x.TenantId == tenantId).ExecuteUpdateAsync(x => x.SetProperty(l => l.HealthStatus, (string?)null));
                await db.ExternalEffectRecords.Where(x => x.TenantId == tenantId).ExecuteUpdateAsync(x => x.SetProperty(e => e.Outcome, ExternalEffectReconcilePolicy.AppliedOutcome));
                db.PriceStockSendLogs.Add(new PriceStockSendLog { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, PlatformCode = "TRENDYOL", JobId = Guid.CreateVersion7(), VariantId = variant.Id, OfferId = Guid.CreateVersion7(), Barcode = sku, Currency = "TRY", Trigger = "TEST", Result = PriceStockSendResults.Applied, CreatedAt = now, CompletedAt = now });
                await db.SaveChangesAsync();
            }
            await AgeAndMarkSeenAsync(tenantId);
            await RetentionPassAsync();
            foreach (var key in new[] { stockKey, lineKey, linkKey, effectKey })
            {
                var over = await CauseIssueAsync(tenantId, key);
                Assert.Equal((key, IssueStatus.Resolved), (key, over.Status));
                Assert.NotEqual(OperationalIssueKinds.ResolvedStale, over.ResolutionKind);
            }
        }
        finally
        {
            await using (var db = fixture.CreateContext())
            {
                await db.PriceStockSendLogs.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
                await db.ExternalEffectRecords.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
                await db.StockLedgerEntries.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
                await db.MarketplaceVariantLinks.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
                await db.InventoryItems.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
                await db.ProductVariants.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
                await db.Products.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
            }
            await DeleteTenantAsync(tenantId);
        }
    }

    // The worker's daily pass, in its order.
    private async Task RetentionPassAsync()
    {
        await using var db = fixture.CreateContext();
        var retention = new OperationalIssueRetentionService(db, TimeProvider.System);
        await retention.ReviewCausesAsync(TimeSpan.FromDays(30), CancellationToken.None);
        await retention.ResolveStaleAsync(TimeSpan.FromDays(30), CancellationToken.None);
        await retention.ResolveOrphanedAsync(500, 5, CancellationToken.None);
    }

    private async Task AgeAndMarkSeenAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        var old = DateTimeOffset.UtcNow.AddDays(-31);
        await db.OperationalIssues.Where(x => x.TenantId == tenantId).ExecuteUpdateAsync(x => x.SetProperty(i => i.LastSeenAt, old).SetProperty(i => i.AcknowledgedAt, old));
    }

    private async Task<OperationalIssue> CauseIssueAsync(Guid tenantId, string key)
    {
        await using var db = fixture.CreateContext();
        return await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenantId && x.DedupeKey == key);
    }
}
