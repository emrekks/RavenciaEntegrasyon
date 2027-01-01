using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The one writer of Tenant.Status after a tenant exists, called by PlatformTenantService; PlatformTenantOwnerService opens one.
// The caller runs it in a scope of the tenant it closes (CreateTenantScope), never in the scope of whoever asked for it.
public sealed class TenantLifecycleService(AppDbContext db, TimeProvider timeProvider)
{
    public const string ClosedAction = "TENANT_CLOSED";
    public const string ReopenedAction = "TENANT_REOPENED";
    public const string OpenedAction = "TENANT_OPENED";
    public const string OwnerSetAction = "TENANT_OWNER_SET";
    public const string OwnerPasswordResetAction = "TENANT_OWNER_PASSWORD_RESET";
    public const string OwnerMfaResetAction = "TENANT_OWNER_MFA_RESET";
    public const string OwnerUnlockedAction = "TENANT_OWNER_UNLOCKED";
    // "Firmaya Bildir": the reason is the title of what its bell was told (PlatformTenantNotices).
    public const string NotifiedAction = "TENANT_NOTIFIED";
    public const string RenamedAction = "TENANT_RENAMED";
    public const string PackageSetAction = "TENANT_PACKAGE_SET";
    public const string DeletionRequestedAction = "TENANT_DELETION_REQUESTED";
    public const string DeletionCancelledAction = "TENANT_DELETION_CANCELLED";
    public const string WebhooksLeftAction = "TENANT_WEBHOOKS_LEFT";
    public const string DeletedAction = "TENANT_DELETED";
    public const string ExportedAction = "TENANT_EXPORTED";
    public const string SupportEnteredAction = "TENANT_SUPPORT_ENTERED";
    public const string SupportLeftAction = "TENANT_SUPPORT_LEFT";
    public const string SupportSettingChangedAction = "TENANT_SUPPORT_SETTING_CHANGED";
    // Of the installation, not of one workspace: recorded in its own workspace (PlatformContact).
    public const string ContactChangedAction = "PLATFORM_CONTACT_CHANGED";
    // What the platform administrator did to a workspace, as its history shows it.
    public static readonly string[] PlatformActions = [OpenedAction, OwnerSetAction, OwnerPasswordResetAction, OwnerMfaResetAction, OwnerUnlockedAction, NotifiedAction, ClosedAction, ReopenedAction, RenamedAction, PackageSetAction,
        DeletionRequestedAction, DeletionCancelledAction, WebhooksLeftAction, DeletedAction, ExportedAction, SupportEnteredAction, SupportLeftAction, SupportSettingChangedAction, ContactChangedAction];

    // In one transaction: the status every gate reads (TenantGate), the stores and the invoice provider passive with their earlier status kept
    // (StatusBeforeTenantClose; one that is passive already is not touched and stays passive at the reopening), and the tenant's sessions
    // ended (their phones go with the next push pass, PushDeviceStore.RemoveOfEndedSessionsAsync). No call to a marketplace: the webhooks stay
    // registered and their deliveries are answered, not processed, as for any passive store. Jobs are not touched: queued ones wait, a running one loses its lease at its next heartbeat.
    // False: there is no such tenant, or it is closed already.
    public async Task<bool> CloseAsync(Guid tenantId, Guid? actorUserId, string reason, string correlationId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var closed = await db.Tenants.Where(tenant => tenant.Id == tenantId && tenant.Status == RecordStatus.Active)
            .ExecuteUpdateAsync(set => set.SetProperty(tenant => tenant.Status, RecordStatus.Disabled).SetProperty(tenant => tenant.ClosedAt, now)
                .SetProperty(tenant => tenant.SendHeldSince, (DateTimeOffset?)null)
                // A closing never carries a deletion that was asked for earlier.
                .SetProperty(tenant => tenant.DeletionRequestedAt, (DateTimeOffset?)null).SetProperty(tenant => tenant.DeletionStartedAt, (DateTimeOffset?)null).SetProperty(tenant => tenant.DeletedAt, (DateTimeOffset?)null)
                .SetProperty(tenant => tenant.UpdatedAt, now).SetProperty(tenant => tenant.Version, tenant => tenant.Version + 1), cancellationToken);
        if (closed == 0) return false;
        var stores = await TenantReopening.LockedConnectionsAsync(db, tenantId, cancellationToken);
        // Closed again before its reopening was over: a store still under test keeps the status it had before the first closing.
        foreach (var store in stores.Where(store => store.ReopenState is not null))
        {
            store.ReopenState = null;
            store.BumpVersion();
        }
        foreach (var store in stores.Where(store => store.Status is ConnectionStatus.Active or ConnectionStatus.Verified))
        {
            store.StatusBeforeTenantClose = store.Status;
            store.Status = ConnectionStatus.Disabled;
            store.DisabledAt = now;
            store.BumpVersion();
        }
        await db.UserSessions.Where(session => session.TenantId == tenantId && session.State != SessionState.Revoked)
            .ExecuteUpdateAsync(set => set.SetProperty(session => session.State, SessionState.Revoked).SetProperty(session => session.RevokedAt, now), cancellationToken);
        Audit(tenantId, actorUserId, ClosedAction, reason, correlationId, now);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    // In one transaction, while nothing of the tenant can be leased yet: what waited to be sent is stopped (TenantReopening.StopQueuedAsync),
    // the send hold is set, and every connection the closing made passive gets its connection test. The connections stay passive until
    // TenantReopeningService has read the test's outcome; one that was passive before the closing is not touched.
    // A write or a reset that was running at the closing is waited for (StillRunning): it may yet come back to the queue, and what is stopped
    // here is only what waits in it. Nothing of a closed tenant is leased, so it is over within its lease.
    public async Task<TenantReopenResult> ReopenAsync(Guid tenantId, Guid? actorUserId, string reason, string correlationId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var tenant = await TenantReopening.Locked(db, tenantId).SingleOrDefaultAsync(cancellationToken);
        if (tenant is not { Status: RecordStatus.Disabled }) return TenantReopenResult.NotClosed;
        if (tenant.DeletionRequestedAt is not null) return TenantReopenResult.BeingDeleted;
        string[] sending = [.. JobTypeRegistry.WritingJobTypes, .. JobTypeRegistry.DestructiveJobTypes];
        if (await db.IntegrationJobs.AnyAsync(job => job.TenantId == tenantId && job.Status == JobStatus.Leased && sending.Contains(job.JobType), cancellationToken)) return TenantReopenResult.StillRunning;
        var stores = await TenantReopening.LockedConnectionsAsync(db, tenantId, cancellationToken);
        await TenantReopening.StopQueuedAsync(db, tenantId, now, cancellationToken);
        foreach (var store in stores)
        {
            // Active all the same: somebody activated it while the tenant was closed. It has read nothing since, so it goes the way of the others.
            if (store.Status is ConnectionStatus.Active or ConnectionStatus.Verified)
                (store.StatusBeforeTenantClose, store.Status, store.DisabledAt) = (store.Status, ConnectionStatus.Disabled, tenant.ClosedAt ?? now);
            // Hidden or deleted while the tenant was closed: it does not come back by itself.
            else if (store.Status != ConnectionStatus.Disabled) store.StatusBeforeTenantClose = null;
            // Also one that stays passive: an activation of it that read it before the reopening fails on the version instead of missing the hold.
            store.BumpVersion();
            if (store.StatusBeforeTenantClose is null) continue;
            store.ReopenState = ReopenStates.Testing;
            TenantReopeningService.QueueTest(db, store, now);
        }
        (tenant.Status, tenant.SendHeldSince, tenant.UpdatedAt) = (RecordStatus.Active, now, now);
        tenant.BumpVersion();
        Audit(tenantId, actorUserId, ReopenedAction, reason, correlationId, now);
        await db.SaveChangesAsync(cancellationToken);
        await JobStateMachine.RestartWaitsAsync(db.IntegrationJobs.Where(job => job.TenantId == tenantId), now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return TenantReopenResult.Reopened;
    }

    private void Audit(Guid tenantId, Guid? actorUserId, string action, string reason, string correlationId, DateTimeOffset now) => Audit(db, tenantId, actorUserId, action, reason, correlationId, now);

    internal static void Audit(AppDbContext db, Guid tenantId, Guid? actorUserId, string action, string reason, string correlationId, DateTimeOffset now) => db.AuditLogs.Add(new AuditLog
    {
        TenantId = tenantId,
        ActorUserId = actorUserId,
        Action = action,
        TargetType = nameof(Tenant),
        TargetId = tenantId.ToString("D"),
        Reason = reason,
        CorrelationId = correlationId,
        CreatedAt = now
    });
}

public enum TenantReopenResult
{
    Reopened,
    // There is no such tenant, or it is not closed.
    NotClosed,
    // A write of it that was running at the closing is not over yet; nothing was changed.
    StillRunning,
    // It is to be deleted for good, or was.
    BeingDeleted
}
