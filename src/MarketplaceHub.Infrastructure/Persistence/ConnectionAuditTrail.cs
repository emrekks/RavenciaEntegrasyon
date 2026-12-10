using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// A connection or a webhook subscription outlives the session that made it (G2): the audit log keeps who set it up. The line
// is written on the request's context and saved at once (with whatever else that context holds).
public sealed class ConnectionAuditTrail(AppDbContext db, TimeProvider timeProvider)
{
    public async Task RecordAsync(Guid tenantId, Guid userId, string action, Guid connectionId, string reason, string correlationId, CancellationToken cancellationToken)
    {
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = tenantId,
            ActorUserId = userId,
            Action = action,
            TargetType = "PlatformConnection",
            TargetId = connectionId.ToString("D"),
            Reason = reason,
            CorrelationId = correlationId,
            CreatedAt = timeProvider.GetUtcNow()
        });
        await db.SaveChangesAsync(cancellationToken);
    }
}
