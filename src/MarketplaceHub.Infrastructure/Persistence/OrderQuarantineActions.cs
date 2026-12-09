using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Siparişler › Okunamayan Siparişler (OrderQuarantinePolicy): the list, the problem count, "Yeniden Oku" and "Görüldü".
// "Yeniden Oku" queues the store's own read of the one order by its number (the same single-order read job the
// order screen queues); it never writes to the marketplace. "Görüldü" only marks the row as seen.
public static class OrderQuarantineActions
{
    public const string RereadAction = "ORDER_QUARANTINE_REREAD";
    public const string SeenAction = "ORDER_QUARANTINE_SEEN";
    public const int ListLimit = 500;

    private sealed record Row(OrderQuarantineEntry Entry, string? StoreName, Guid? OrderId);

    // The open rows (OrderQuarantine.Open), newest sighting first; includeResolved adds the rows resolved in the last 30
    // days and the retired ones (exhausted, then seen or quiet for 30 days).
    public static async Task<OrderQuarantinePageView> ListAsync(AppDbContext db, Guid tenantId, DateTimeOffset now, bool includeResolved, CancellationToken cancellationToken)
    {
        now = now.ToUniversalTime();
        var since = now - OrderQuarantinePolicy.RetireAfter;
        var open = OrderQuarantine.Open(db, tenantId, now).Select(x => x.Id);
        var rows = await db.OrderQuarantine.AsNoTracking()
            .Where(x => x.TenantId == tenantId && (open.Contains(x.Id) || includeResolved && (x.Status != OrderQuarantinePolicy.Resolved || x.ResolvedAt >= since)))
            .Where(x => db.PlatformConnections.Any(c => c.TenantId == x.TenantId && c.Id == x.ConnectionId && c.Status != ConnectionLeftovers.DeletedStatus))
            .OrderByDescending(x => x.LastSeenAt).ThenBy(x => x.Id)
            .Take(ListLimit)
            .Select(x => new Row(x,
                db.PlatformConnections.Where(c => c.TenantId == x.TenantId && c.Id == x.ConnectionId).Select(c => c.DisplayName).FirstOrDefault(),
                db.Orders.Where(o => o.TenantId == x.TenantId && o.ConnectionId == x.ConnectionId && o.ExternalOrderId == x.ExternalOrderId).Select(o => (Guid?)o.Id).FirstOrDefault()))
            .ToListAsync(cancellationToken);
        var views = rows.Select(View).Where(view => includeResolved || view.Status != OrderQuarantinePolicy.Resolved)
            .OrderBy(view => view.Status == OrderQuarantinePolicy.Resolved ? 1 : 0).ThenByDescending(view => view.LastSeenAt)
            .ToList();
        var count = await CountAsync(db, tenantId, now, cancellationToken);
        return new(views, count.OpenCount, count.UnseenCount);
    }

    public static async Task<OrderQuarantineCountView> CountAsync(AppDbContext db, Guid tenantId, DateTimeOffset now, CancellationToken cancellationToken) =>
        new(await OrderQuarantine.Open(db, tenantId, now).CountAsync(cancellationToken), await OrderQuarantine.Unseen(db, tenantId, now).CountAsync(cancellationToken));

    // "Yeniden Oku": the store's own read of one order by its number is queued as a job (the deduplicated single-order read
    // the order screen's "Sipariş Aktar" queues), so it runs in the worker under the store's order lock; the row waits as
    // REREAD_REQUESTED and the job's end writes its result on it (OrderQuarantine.AfterRequestedReadAsync).
    public static async Task<ServiceResult<OrderQuarantineRereadResult>> RereadAsync(AppDbContext db, IMarketplaceSalesService sales, Guid tenantId, Guid userId, Guid id, DateTimeOffset now, string correlationId, CancellationToken cancellationToken)
    {
        now = now.ToUniversalTime();
        var entry = await db.OrderQuarantine.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, cancellationToken);
        if (entry is null) return ServiceResult<OrderQuarantineRereadResult>.Fail("ORDER_QUARANTINE_NOT_FOUND", "Okunamayan sipariş kaydı bulunamadı.", 404);
        var connection = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == entry.ConnectionId)
            .Select(x => new { x.PlatformCode, x.Status }).SingleOrDefaultAsync(cancellationToken);
        if (connection is null || connection.Status == ConnectionLeftovers.DeletedStatus)
            return ServiceResult<OrderQuarantineRereadResult>.Fail("ORDER_QUARANTINE_CONNECTION_MISSING", "Siparişin mağaza bağlantısı artık yok; sipariş okunamaz.", 409);

        string outcome, message;
        Guid? jobId = null;
        if (await StoredAsync(db, entry, cancellationToken)) (outcome, message) = (OrderQuarantinePolicy.Resolved, $"{entry.ExternalOrderId} numaralı sipariş zaten panelde.");
        else
        {
            var queued = await sales.EnqueueOrderSyncAsync(tenantId, entry.ConnectionId, entry.ExternalOrderId, full: false, correlationId, cancellationToken);
            if (!queued.Succeeded) return ServiceResult<OrderQuarantineRereadResult>.Fail(queued.Error!.Code, queued.Error.Message, queued.Error.Status);
            jobId = queued.Value;
            await db.OrderQuarantine.Where(x => x.Id == entry.Id && x.Status != OrderQuarantinePolicy.Resolved)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, OrderQuarantinePolicy.RereadRequested).SetProperty(x => x.RereadRequestedAt, now), cancellationToken);
            (outcome, message) = (OrderQuarantinePolicy.Queued, $"{entry.ExternalOrderId} numaralı siparişin okuması kuyruğa alındı; sonucu bu listede görünecek.");
        }
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = tenantId,
            ActorUserId = userId,
            Action = RereadAction,
            TargetType = "OrderQuarantine",
            TargetId = id.ToString("D"),
            Reason = $"{entry.PlatformCode} · {entry.ExternalOrderId}",
            CorrelationId = correlationId,
            CreatedAt = now
        });
        await db.SaveChangesAsync(cancellationToken);
        await OrderQuarantine.ResolveStoredAsync(db, tenantId, entry.ConnectionId, cancellationToken);
        var row = await db.OrderQuarantine.AsNoTracking().Where(x => x.Id == entry.Id)
            .Select(x => new Row(x,
                db.PlatformConnections.Where(c => c.TenantId == x.TenantId && c.Id == x.ConnectionId).Select(c => c.DisplayName).FirstOrDefault(),
                db.Orders.Where(o => o.TenantId == x.TenantId && o.ConnectionId == x.ConnectionId && o.ExternalOrderId == x.ExternalOrderId).Select(o => (Guid?)o.Id).FirstOrDefault()))
            .SingleAsync(cancellationToken);
        return ServiceResult<OrderQuarantineRereadResult>.Ok(new(outcome, message, View(row), jobId));
    }

    // "Görüldü": the open rows chosen stop counting as a problem; their bell notices are read with them.
    public static async Task<ServiceResult<OrderQuarantineSeenResult>> MarkSeenAsync(AppDbContext db, Guid tenantId, Guid userId, OrderQuarantineSeenCommand command, DateTimeOffset now, string correlationId, CancellationToken cancellationToken)
    {
        var ids = (command.Ids ?? []).Where(id => id != Guid.Empty).Distinct().ToArray();
        if (ids.Length is 0 or > OrderQuarantineSeenCommand.Maximum)
            return ServiceResult<OrderQuarantineSeenResult>.Fail("ORDER_QUARANTINE_SELECTION_INVALID", $"İşaretlemek için 1 ile {OrderQuarantineSeenCommand.Maximum} arasında kayıt seçin.", 400);
        now = now.ToUniversalTime();
        var rows = await db.OrderQuarantine.Where(x => x.TenantId == tenantId && ids.Contains(x.Id) && x.Status != OrderQuarantinePolicy.Resolved && x.SeenAt == null).ToListAsync(cancellationToken);
        foreach (var row in rows)
        {
            row.SeenAt = now;
            row.SeenByUserId = userId;
            db.AuditLogs.Add(new AuditLog
            {
                TenantId = tenantId,
                ActorUserId = userId,
                Action = SeenAction,
                TargetType = "OrderQuarantine",
                TargetId = row.Id.ToString("D"),
                Reason = $"{row.PlatformCode} · {row.ExternalOrderId}",
                CorrelationId = correlationId,
                CreatedAt = now
            });
        }
        await db.SaveChangesAsync(cancellationToken);
        var keys = rows.Select(row => OrderQuarantinePolicy.NoticeKey(row.Id)).ToArray();
        if (keys.Length > 0)
            await db.PanelNotifications.Where(x => x.TenantId == tenantId && x.UserId == null && x.ReadAt == null && keys.Contains(x.ClientKey))
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.ReadAt, now), cancellationToken);
        return ServiceResult<OrderQuarantineSeenResult>.Ok(new(rows.Count));
    }

    private static Task<bool> StoredAsync(AppDbContext db, OrderQuarantineEntry entry, CancellationToken cancellationToken) =>
        db.Orders.AsNoTracking().AnyAsync(x => x.TenantId == entry.TenantId && x.ConnectionId == entry.ConnectionId && x.ExternalOrderId == entry.ExternalOrderId, cancellationToken);

    private static OrderQuarantineView View(Row row)
    {
        var entry = row.Entry;
        var status = OrderQuarantinePolicy.Effective(entry.Status, row.OrderId is not null);
        return new(entry.Id, entry.ConnectionId, entry.PlatformCode, row.StoreName, entry.ExternalOrderId, entry.ReasonCode, OrderQuarantinePolicy.Reason(entry.ReasonCode),
            status, OrderQuarantinePolicy.StatusLabel(status), entry.AttemptCount, entry.FirstSeenAt, entry.LastSeenAt, entry.LastAttemptAt, entry.SeenAt, entry.ResolvedAt, row.OrderId);
    }
}
