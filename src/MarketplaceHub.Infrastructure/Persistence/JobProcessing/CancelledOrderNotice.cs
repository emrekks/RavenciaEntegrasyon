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
// the cancelled units went back to panel stock comes from the stock ledger rows the run stored (RestoredUnitsAsync).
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
            var platformCode = connection.PlatformCode.ToUpperInvariant();
            var message = CancelledOrderNoticePolicy.Message(AttentionNoticePolicy.PlatformName(platformCode), cancelled.Count, partial.Count, restored, invoiced);
            var href = CancelledOrderNoticePolicy.Href(cancelled.Count, single?.OrderNumber);
            var actionLabel = single is null ? CancelledOrderNoticePolicy.ActionLabel : CancelledOrderNoticePolicy.SingleActionLabel;
            var key = CancelledOrderNoticePolicy.ClientKey(connectionId, run.NewOrderNoticeRunId);
            var storeName = NewOrderNotice.Clip(connection.DisplayName, 160);
            var items = cancelled.Select(order => new NewOrderNotice.NoticeSubject("order", order.Id.ToString("D"), order.OrderNumber, $"/orders?search={Uri.EscapeDataString(order.OrderNumber)}"))
                .Concat(partial.Select(order => new NewOrderNotice.NoticeSubject("order", order.Id.ToString("D"), $"{order.OrderNumber} (Kısmi İptal)", $"/orders?search={Uri.EscapeDataString(order.OrderNumber)}")))
                .Take(NewOrderNotice.MaximumItems).ToList();
            string? payload = JsonSerializer.Serialize(new NewOrderNotice.NoticeCard(key, message, "warning", now, false, CancelledOrderNoticePolicy.Title, "Sipariş okuma", href, actionLabel,
                platformCode, connectionId.ToString("D"), storeName, single is null ? null : items[0], single is null ? items : null, key, true, "Otomatik"), NewOrderNotice.PayloadJson);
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
                    && x.SourceType == "ORDER_LINE" && x.QuantityDelta > 0 && lineIds.Contains(x.SourceId))
                .SumAsync(x => x.QuantityDelta, cancellationToken);
            if (transaction is not null) await transaction.ReleaseSavepointAsync(RestoredReadSavepoint, cancellationToken);
            return restored;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            if (transaction is not null)
            {
                try { await transaction.RollbackToSavepointAsync(RestoredReadSavepoint, CancellationToken.None); }
                catch (Exception) { /* the savepoint was never made: nothing to undo */ }
            }
            return null;
        }
    }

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
