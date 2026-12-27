using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The one writer of Tenant.Status after a tenant exists. Nothing in the panel calls it yet: closing waits for the reopening steps.
// The caller runs it in a scope of the tenant it closes (CreateTenantScope), never in the scope of whoever asked for it.
public sealed class TenantLifecycleService(AppDbContext db, TimeProvider timeProvider)
{
    public const string ClosedAction = "TENANT_CLOSED";

    // In one transaction: the status every gate reads (TenantGate), the stores and the invoice provider passive with their earlier status kept
    // (StatusBeforeTenantClose; one that is passive already is not touched and stays passive at the reopening), and the tenant's sessions
    // ended (their phones go with the next push pass, PushDeviceStore.RemoveOfEndedSessionsAsync). No call to a marketplace: the webhooks stay
    // registered and their deliveries are answered, not processed, as for any passive store. Jobs are not touched: queued ones wait, a running one loses its lease at its next heartbeat.
    // False: there is no such tenant, or it is closed already.
    public async Task<bool> CloseAsync(Guid tenantId, Guid actorUserId, string correlationId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var closed = await db.Tenants.Where(tenant => tenant.Id == tenantId && tenant.Status == RecordStatus.Active)
            .ExecuteUpdateAsync(set => set.SetProperty(tenant => tenant.Status, RecordStatus.Disabled).SetProperty(tenant => tenant.ClosedAt, now)
                .SetProperty(tenant => tenant.UpdatedAt, now).SetProperty(tenant => tenant.Version, tenant => tenant.Version + 1), cancellationToken);
        if (closed == 0) return false;
        // Locked, so a test or a passivation of the same store that runs now waits instead of failing the closing; saved below by the tracker,
        // whose hooks tell the screens.
        var stores = await db.PlatformConnections.FromSql($"SELECT * FROM integration.platform_connections WHERE \"TenantId\" = {tenantId} ORDER BY \"Id\" FOR NO KEY UPDATE")
            .ToListAsync(cancellationToken);
        foreach (var store in stores.Where(store => store.Status is ConnectionStatus.Active or ConnectionStatus.Verified))
        {
            store.StatusBeforeTenantClose = store.Status;
            store.Status = ConnectionStatus.Disabled;
            store.DisabledAt = now;
            store.BumpVersion();
        }
        await db.UserSessions.Where(session => session.TenantId == tenantId && session.State != SessionState.Revoked)
            .ExecuteUpdateAsync(set => set.SetProperty(session => session.State, SessionState.Revoked).SetProperty(session => session.RevokedAt, now), cancellationToken);
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = tenantId,
            ActorUserId = actorUserId,
            Action = ClosedAction,
            TargetType = nameof(Tenant),
            TargetId = tenantId.ToString("D"),
            Reason = "closed",
            CorrelationId = correlationId,
            CreatedAt = now
        });
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }
}
