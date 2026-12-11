using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Faturalar › İadeler: "İadeler'e Taşı" and "Geri Al" (owner, 1 Dec 2026: a returned order without an invoice stays in
// Fatura Bekliyor, "Bu siparişler manuel olarak İadeler bölümüne taşınabilmelidir"). A move is a list placement only, one
// per order, with its audit record; it never changes an order, an invoice or anything sent anywhere.
internal sealed class InvoiceReturnMoveService(AppDbContext db, TimeProvider timeProvider)
{
    public const int MaximumReturnMoveBatch = 200;
    internal const string ReturnMovedAction = "INVOICE_RETURN_MOVED";
    internal const string ReturnMoveUndoneAction = "INVOICE_RETURN_MOVE_UNDONE";

    public async Task<ServiceResult<InvoiceReturnMoveResult>> MoveToReturnsAsync(Guid tenantId, Guid userId, InvoiceReturnMoveCommand command, bool undo, string correlationId, CancellationToken cancellationToken)
    {
        var orderIds = (command.OrderIds ?? []).Distinct().ToArray();
        if (orderIds.Length is 0 or > MaximumReturnMoveBatch)
            return ServiceResult<InvoiceReturnMoveResult>.Fail("INVOICE_RETURN_MOVE_SELECTION_INVALID", $"Taşımak için 1 ile {MaximumReturnMoveBatch} arasında sipariş seçin.", 400);
        var now = timeProvider.GetUtcNow().ToUniversalTime();
        var existing = await db.InvoiceReturnMoves.Where(move => move.TenantId == tenantId && orderIds.Contains(move.OrderId)).ToDictionaryAsync(move => move.OrderId, cancellationToken);
        var changed = 0;
        if (undo)
        {
            foreach (var move in existing.Values)
            {
                db.InvoiceReturnMoves.Remove(move);
                db.AuditLogs.Add(Audit(tenantId, userId, ReturnMoveUndoneAction, move.OrderId, correlationId, now));
                changed++;
            }
        }
        else
        {
            // Only an order with returned units (the stored return evidence, InvoiceSaleReturns) can be moved.
            var returned = await InvoiceSaleReturns.ReturnedUnitsAsync(db, tenantId, orderIds, cancellationToken);
            var known = await db.Orders.AsNoTracking().Where(order => order.TenantId == tenantId && orderIds.Contains(order.Id)).Select(order => order.Id).ToListAsync(cancellationToken);
            var userName = await db.Users.AsNoTracking().Where(user => user.Id == userId).Select(user => user.DisplayName).SingleOrDefaultAsync(cancellationToken);
            foreach (var orderId in known.Where(id => returned.ContainsKey(id) && !existing.ContainsKey(id)))
            {
                db.InvoiceReturnMoves.Add(new InvoiceReturnMove { Id = Guid.CreateVersion7(), TenantId = tenantId, OrderId = orderId, MovedByUserId = userId, MovedByName = userName, MovedAt = now });
                db.AuditLogs.Add(Audit(tenantId, userId, ReturnMovedAction, orderId, correlationId, now));
                changed++;
            }
        }
        if (changed > 0)
        {
            try { await db.SaveChangesAsync(cancellationToken); }
            catch (DbUpdateException exception) when (exception.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
            {
                // The same order moved at once from another window: that move stands.
                db.ChangeTracker.Clear();
                return ServiceResult<InvoiceReturnMoveResult>.Ok(new(0, orderIds.Length));
            }
        }
        return ServiceResult<InvoiceReturnMoveResult>.Ok(new(changed, orderIds.Length - changed));
    }

    private static AuditLog Audit(Guid tenantId, Guid userId, string action, Guid orderId, string correlationId, DateTimeOffset now) => new()
    {
        TenantId = tenantId,
        ActorUserId = userId,
        Action = action,
        TargetType = "Order",
        TargetId = orderId.ToString("D"),
        Reason = action == ReturnMovedAction ? "Sahibi siparişi İadeler'e taşıdı." : "Sahibi siparişi İadeler'den geri aldı.",
        CorrelationId = correlationId,
        CreatedAt = now
    };
}
