using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The bell's "Sipariş İptal Edildi" notifications (CancelledOrderNoticePolicy), written once at the end of a job run from
// the orders the run cancelled whole or in part (OrderIngestionService.NoteCancelledOrderAsync). Each order is checked
// again as stored when the run ends (still cancelled, still partly cancelled, recent enough). It writes the notification
// center's row alone, through NewOrderNotice.UpsertAsync (savepoint inside a transaction); it reads invoices only to
// mention one that needs the owner and never changes an invoice. Nothing is read when the run cancelled nothing. Whether
// the cancelled units went back to panel stock comes from the stock ledger rows the run stored (RestoredUnitsAsync), and
// which products they were from the same rows (StockReturnsAsync). It only reads what the stock path wrote.
internal static class CancelledOrderNotice
{
    internal static async Task<int> RecordAsync(AppDbContext db, Guid tenantId, JobRunContext run, CancellationToken cancellationToken)
    {
        if (!run.NewOrderNotices) return 0;
        var connections = run.CancelledOrderIdsByConnection.Where(entry => entry.Value.Count > 0).Select(entry => entry.Key)
            .Concat(run.PartlyCancelledOrderIdsByConnection.Where(entry => entry.Value.Count > 0).Select(entry => entry.Key))
            .Distinct().ToList();
        if (connections.Count == 0) return 0;
        // The database's time, as NewOrderNotice: the job's own clock reads stay as they were.
        var now = (await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT now() AS \"Value\"").ToListAsync(cancellationToken))[0].ToUniversalTime();
        var written = 0;
        foreach (var connectionId in connections)
        {
            var wholeIds = run.CancelledOrderIdsByConnection.GetValueOrDefault(connectionId) ?? [];
            var partIds = run.PartlyCancelledOrderIdsByConnection.GetValueOrDefault(connectionId) ?? [];
            var ids = wholeIds.Concat(partIds).Distinct().ToArray();
            var stored = await db.Orders.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && ids.Contains(x.Id))
                .Select(x => new { x.Id, x.OrderNumber, x.OrderedAt, x.DerivedStatus })
                .ToListAsync(cancellationToken);
            var recent = stored.Where(x => CancelledOrderNoticePolicy.IsRecent(x.OrderedAt, now)).ToList();
            var cancelled = recent.Where(x => CancelledOrderNoticePolicy.IsCancelled(x.DerivedStatus)).OrderByDescending(x => x.OrderedAt).ThenBy(x => x.OrderNumber, StringComparer.Ordinal).ToList();
            var partialCandidates = recent.Where(x => partIds.Contains(x.Id) && !CancelledOrderNoticePolicy.IsCancelled(x.DerivedStatus)).Select(x => x.Id).ToArray();
            // Kısmi İptal as the İptal card reads it: still a line with a cancelled quantity above zero.
            var partialIds = partialCandidates.Length == 0 ? [] : (await db.OrderLines.AsNoTracking()
                .Where(x => x.TenantId == tenantId && partialCandidates.Contains(x.OrderId) && x.CancelledQuantity > 0)
                .Select(x => x.OrderId).Distinct().ToListAsync(cancellationToken)).ToHashSet();
            var partial = recent.Where(x => partialIds.Contains(x.Id)).OrderByDescending(x => x.OrderedAt).ThenBy(x => x.OrderNumber, StringComparer.Ordinal).ToList();
            if (cancelled.Count + partial.Count == 0) continue;
            var connection = await db.PlatformConnections.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.Id == connectionId)
                .Select(x => new { x.PlatformCode, x.DisplayName })
                .SingleOrDefaultAsync(cancellationToken);
            if (connection is null) continue;
            var invoiced = cancelled.Count == 0 ? 0 : await IssuedSaleInvoiceOrdersAsync(db, tenantId, [.. cancelled.Select(x => x.Id)], cancellationToken);
            var single = cancelled.Count + partial.Count == 1 ? cancelled.Concat(partial).Single() : null;
            var restored = await RestoredUnitsAsync(db, tenantId, run, [.. cancelled.Concat(partial).Select(x => x.Id)], cancellationToken);
            var returns = await StockReturnsAsync(db, tenantId, run, [.. cancelled.Concat(partial).Select(x => (x.Id, x.OrderNumber, CancelledOrderNoticePolicy.IsCancelled(x.DerivedStatus)))], cancellationToken);
            var platformCode = connection.PlatformCode.ToUpperInvariant();
            var message = CancelledOrderNoticePolicy.Message(AttentionNoticePolicy.PlatformName(platformCode), cancelled.Count, partial.Count, restored, invoiced);
            var (outcomeValue, outcomeTone) = CancelledOrderNoticePolicy.Outcome(restored, invoiced);
            var outcome = new NoticeOutcome(outcomeValue, outcomeTone);
            var href = CancelledOrderNoticePolicy.Href(cancelled.Count, single?.OrderNumber);
            var actionLabel = single is null ? CancelledOrderNoticePolicy.ActionLabel : CancelledOrderNoticePolicy.SingleActionLabel;
            var key = CancelledOrderNoticePolicy.ClientKey(connectionId, run.NewOrderNoticeRunId);
            var storeName = NewOrderNotice.Clip(connection.DisplayName, 160);
            var items = cancelled.Select(order => new NewOrderNotice.NoticeSubject("order", order.Id.ToString("D"), order.OrderNumber, $"/orders?search={Uri.EscapeDataString(order.OrderNumber)}"))
                .Concat(partial.Select(order => new NewOrderNotice.NoticeSubject("order", order.Id.ToString("D"), order.OrderNumber + CancelledOrderNoticePolicy.PartialLabelSuffix, $"/orders?search={Uri.EscapeDataString(order.OrderNumber)}")))
                .Take(NewOrderNotice.MaximumItems).ToList();
            var card = new NewOrderNotice.NoticeCard(key, message, "warning", now, false, CancelledOrderNoticePolicy.Title, "Sipariş okuma", href, actionLabel,
                platformCode, connectionId.ToString("D"), storeName, single is null ? null : items[0], single is null ? items : null, key, true, "Otomatik");
            string? payload = Payload(card, outcome, returns);
            // Too long with the product list: the card without it (the sentence still says how many units went back).
            if (payload.Length > PanelNotificationPolicy.MaximumPayloadLength) payload = Payload(card, outcome, null);
            if (payload.Length > PanelNotificationPolicy.MaximumPayloadLength) payload = null;
            await NewOrderNotice.UpsertAsync(db, tenantId, key, PanelNotificationSeverities.Warning, CancelledOrderNoticePolicy.Title, message, href, actionLabel, platformCode, storeName, payload, now, cancellationToken);
            written++;
        }
        return written;
    }

    private const string RestoredReadSavepoint = "cancelled_order_notice_stock";

    // The units this run put back into panel stock for the notice's orders: the stored ledger rows of the run's own
    // planned returns (JobRunContext.RestoredStockMovementKeys: positive ORDER_RECEIVED of an order line), limited to these
    // orders' lines. 0 when none was stored (an unmatched line, a line without stock, a shipped unit, a shortfall unit:
    // nothing comes back for those). Null when the read fails: the notice then says nothing about stock and is still
    // written. Inside a transaction the read runs under its own savepoint, so a failed read cannot abort the
    // notification's write (PostgreSQL refuses every statement of an aborted transaction).
    internal static async Task<decimal?> RestoredUnitsAsync(AppDbContext db, Guid tenantId, JobRunContext run, Guid[] orderIds, CancellationToken cancellationToken)
    {
        if (run.RestoredStockMovementKeys.Count == 0 || orderIds.Length == 0) return 0m;
        var transaction = db.Database.CurrentTransaction;
        try
        {
            if (transaction is not null) await transaction.CreateSavepointAsync(RestoredReadSavepoint, cancellationToken);
            var lineIds = (await db.OrderLines.AsNoTracking()
                .Where(x => x.TenantId == tenantId && orderIds.Contains(x.OrderId))
                .Select(x => x.Id).ToListAsync(cancellationToken)).Select(id => id.ToString("D")).ToArray();
            var keys = run.RestoredStockMovementKeys.ToArray();
            var restored = lineIds.Length == 0 ? 0m : await db.StockLedgerEntries.AsNoTracking()
                .Where(x => x.TenantId == tenantId && keys.Contains(x.IdempotencyKey) && x.MovementType == "ORDER_RECEIVED"
                    && x.SourceType == OrderInventoryStockPolicy.OrderLineSourceType && x.QuantityDelta > 0 && lineIds.Contains(x.SourceId))
                .SumAsync(x => x.QuantityDelta, cancellationToken);
            if (transaction is not null) await transaction.ReleaseSavepointAsync(RestoredReadSavepoint, cancellationToken);
            return restored;
        }
        catch (Exception exception) when ((DatabaseFaults.IsStoreFault(exception) || exception is OperationCanceledException) && !cancellationToken.IsCancellationRequested)
        {
            if (transaction is not null)
            {
                try { await transaction.RollbackToSavepointAsync(RestoredReadSavepoint, CancellationToken.None); }
                catch (Exception rollback) when (DatabaseFaults.IsStoreFault(rollback)) { /* the savepoint was never made: nothing to undo */ }
            }
            return null;
        }
    }

    internal const int MaximumReturnLines = 40;
    private const string ReturnsReadSavepoint = "cancelled_order_notice_returns";

    // The card as NewOrderNotice writes it, with the cancellation's own outcome ("Sonuç") and, when it could be read, the
    // cancelled products and what each gave back to stock ("Stoğa Dönen"). Old notifications carry neither; the bell then
    // shows no list.
    private static string Payload(NewOrderNotice.NoticeCard card, NoticeOutcome outcome, IReadOnlyList<StockReturnOrder>? returns)
    {
        var node = JsonSerializer.SerializeToNode(card, NewOrderNotice.PayloadJson)!.AsObject();
        node["outcome"] = JsonSerializer.SerializeToNode(outcome, NewOrderNotice.PayloadJson);
        if (returns is { Count: > 0 }) node["stockReturns"] = JsonSerializer.SerializeToNode(returns, NewOrderNotice.PayloadJson);
        return node.ToJsonString(NewOrderNotice.PayloadJson);
    }

    // The cancelled lines of the notice's orders, grouped by order, with the units this run put back into panel stock (the
    // same ledger rows RestoredUnitsAsync counts) and, for a line that gave back fewer, why as far as the stored rows tell
    // (CancelledOrderNoticePolicy.StockReturnShortNote). Product identity only (model code, name, colour/size, barcode): no
    // customer data. A whole cancellation lists every line of the order (one that the marketplace sent without a cancelled
    // quantity with its ordered quantity: stock follows the cancelled quantity, so it gave nothing back); a partial one only
    // the lines with a cancelled quantity. Null when the read fails: the notice is written without the list.
    internal static async Task<IReadOnlyList<StockReturnOrder>?> StockReturnsAsync(AppDbContext db, Guid tenantId, JobRunContext run, (Guid Id, string OrderNumber, bool Whole)[] orders, CancellationToken cancellationToken)
    {
        if (orders.Length == 0) return [];
        var transaction = db.Database.CurrentTransaction;
        try
        {
            if (transaction is not null) await transaction.CreateSavepointAsync(ReturnsReadSavepoint, cancellationToken);
            var orderIds = orders.Select(x => x.Id).ToArray();
            var lines = await db.OrderLines.AsNoTracking()
                .Where(x => x.TenantId == tenantId && orderIds.Contains(x.OrderId))
                .Select(x => new { x.Id, x.OrderId, x.ExternalLineId, x.VariantId, x.Sku, x.Barcode, x.TitleSnapshot, x.OrderedQuantity, x.CancelledQuantity, x.ShippedQuantity, x.DeliveredQuantity })
                .ToListAsync(cancellationToken);
            var whole = orders.Where(x => x.Whole).Select(x => x.Id).ToHashSet();
            lines = [.. lines.Where(x => x.CancelledQuantity > 0m || whole.Contains(x.OrderId))];
            var variantIds = lines.Where(x => x.VariantId is not null).Select(x => x.VariantId!.Value).Distinct().ToArray();
            var variants = variantIds.Length == 0 ? [] : await (from variant in db.ProductVariants.AsNoTracking()
                                                                join product in EffectiveCatalog.Products(db) on variant.ProductId equals product.Id
                                                                where variant.TenantId == tenantId && product.TenantId == tenantId && variantIds.Contains(variant.Id)
                                                                select new { variant.Id, variant.ModelCode, variant.OptionSignature, variant.Barcode, product.Title })
                .ToListAsync(cancellationToken);
            var variantById = variants.ToDictionary(x => x.Id);
            var stocked = variantIds.Length == 0 ? [] : (await db.InventoryItems.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.LocationCode == "MAIN" && variantIds.Contains(x.VariantId))
                .Select(x => x.VariantId).ToListAsync(cancellationToken)).ToHashSet();
            var sourceIds = lines.Select(x => x.Id.ToString("D")).ToArray();
            var ledger = sourceIds.Length == 0 ? [] : await db.StockLedgerEntries.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.SourceType == OrderInventoryStockPolicy.OrderLineSourceType && sourceIds.Contains(x.SourceId)
                    && (x.MovementType == "ORDER_RECEIVED" || x.MovementType == OrderInventoryStockPolicy.ShortfallMovementType))
                .Select(x => new { x.SourceId, x.MovementType, x.QuantityDelta, x.IdempotencyKey })
                .ToListAsync(cancellationToken);
            var ledgerBySource = ledger.ToLookup(x => x.SourceId, StringComparer.Ordinal);
            if (transaction is not null) await transaction.ReleaseSavepointAsync(ReturnsReadSavepoint, cancellationToken);

            var linesByOrder = lines.ToLookup(x => x.OrderId);
            var result = new List<StockReturnOrder>();
            var budget = MaximumReturnLines;
            foreach (var order in orders)
            {
                if (budget <= 0) break;
                var rows = new List<StockReturnLine>();
                // An order's lines in the one line order of every screen (OrderLineOrdering), as its detail lists them.
                foreach (var line in linesByOrder[order.Id].InLineOrder(x => x.ExternalLineId, x => x.Id))
                {
                    if (budget <= 0) break;
                    var rowsOfLine = ledgerBySource[line.Id.ToString("D")].ToList();
                    var received = rowsOfLine.Where(x => x.MovementType == "ORDER_RECEIVED").ToList();
                    var now = received.Where(x => x.QuantityDelta > 0m && run.RestoredStockMovementKeys.Contains(x.IdempotencyKey)).Sum(x => x.QuantityDelta);
                    var earlier = received.Where(x => x.QuantityDelta > 0m && !run.RestoredStockMovementKeys.Contains(x.IdempotencyKey)).Sum(x => x.QuantityDelta);
                    var cancelledUnits = line.CancelledQuantity > 0m ? line.CancelledQuantity : line.OrderedQuantity;
                    // The units this cancellation is about: those not already given back by an earlier run.
                    var pending = Math.Max(0m, cancelledUnits - earlier);
                    var returnedEarlier = pending == 0m && now == 0m;
                    var quantity = returnedEarlier ? cancelledUnits : Math.Max(pending, now);
                    var matched = line.VariantId is not null;
                    var variant = matched ? variantById.GetValueOrDefault(line.VariantId!.Value) : null;
                    var note = now >= quantity ? null : CancelledOrderNoticePolicy.StockReturnShortNote(
                        matched, matched && stocked.Contains(line.VariantId!.Value), returnedEarlier, Math.Max(line.ShippedQuantity, line.DeliveredQuantity),
                        rowsOfLine.Any(x => x.MovementType == OrderInventoryStockPolicy.ShortfallMovementType && x.QuantityDelta > 0m),
                        received.Any(x => x.QuantityDelta < 0m));
                    rows.Add(new StockReturnLine(quantity, now,
                        NewOrderNotice.Clip(variant?.ModelCode, 60),
                        NewOrderNotice.Clip(variant?.Title, 120) ?? NewOrderNotice.Clip(line.TitleSnapshot, 120) ?? NewOrderNotice.Clip(line.Sku, 60) ?? "Ürün",
                        NewOrderNotice.Clip(variant is null ? null : PriceStockMonitorService.VariantLabel(variant.OptionSignature), 80),
                        NewOrderNotice.Clip(variant?.Barcode ?? line.Barcode ?? line.Sku, 60),
                        note));
                    budget--;
                }
                if (rows.Count > 0) result.Add(new StockReturnOrder(order.OrderNumber, rows));
            }
            return result;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            if (transaction is not null)
            {
                try { await transaction.RollbackToSavepointAsync(ReturnsReadSavepoint, CancellationToken.None); }
                catch (Exception rollback) when (DatabaseFaults.IsStoreFault(rollback)) { /* the savepoint was never made: nothing to undo */ }
            }
            return null;
        }
    }

    internal sealed record NoticeOutcome(string Value, string? Tone);

    // One cancelled line: the units it is about, the units this run gave back to panel stock, the product as the panel
    // names a variant (model code, name, colour/size, barcode) and, when fewer came back, why (null: not known).
    internal sealed record StockReturnLine(decimal Quantity, decimal Returned, string? ModelCode, string Name, string? Variant, string? Barcode, string? Note);

    internal sealed record StockReturnOrder(string OrderNumber, IReadOnlyList<StockReturnLine> Lines);

    // Orders with an issued sale invoice: the invoices InvoiceAdjustmentTracking.FlagAdjustmentsAsync moves to
    // AdjustmentRequired (INVOICE_ADJUSTMENT_REQUIRED) once their order is cancelled, and those it already moved.
    private static async Task<int> IssuedSaleInvoiceOrdersAsync(AppDbContext db, Guid tenantId, Guid[] orderIds, CancellationToken cancellationToken) =>
        await db.Invoices.AsNoTracking()
            .Where(invoice => invoice.TenantId == tenantId && orderIds.Contains(invoice.OrderId)
                && invoice.SequencePurpose == "SALE" && invoice.OriginalInvoiceId == null && invoice.ExternalReference != null
                && (invoice.Status == InvoiceStatus.Accepted || invoice.Status == InvoiceStatus.MarketplacePending
                    || invoice.Status == InvoiceStatus.MarketplaceFailed || invoice.Status == InvoiceStatus.Completed
                    || invoice.Status == InvoiceStatus.ManualReview || invoice.Status == InvoiceStatus.AdjustmentRequired))
            .Select(invoice => invoice.OrderId).Distinct().CountAsync(cancellationToken);
}
