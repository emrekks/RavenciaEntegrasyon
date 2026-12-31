using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// The stores other firms had connected before a store opened by itself (no ConnectedAt) get what a new one gets, without their owner (owner,
// 31 Dec 2026): Trendyol's webhook where the writes are on and there never was one, and the writes with the first send's steps where nobody
// ever touched a write switch. What an owner switched, either way, stays. The installation's own workspace is never among them, and without
// its marker nobody's store is. The scheduler leader runs it hourly (SchedulerLeaderLoops.RunConnectedStoreCatchUpAsync).
public sealed class ConnectedStoreCatchUp(AppDbContext db, IConfiguration configuration, TimeProvider timeProvider, ILogger<ConnectedStoreCatchUp> logger)
{
    public static async Task<IReadOnlyList<(Guid TenantId, Guid ConnectionId)>> DueAsync(AppDbContext db, CancellationToken cancellationToken)
    {
        if (await HostWorkspace.FindAsync(db, cancellationToken) is not { } host) return [];
        return [.. (await db.PlatformConnections.AcrossTenants("PlatformConnection@ConnectedStoreCatchUp.DueAsync").AsNoTracking().OfOpenTenants(db)
            .Where(x => x.TenantId != host && x.Status == ConnectionStatus.Active && x.Environment == "PRODUCTION" && x.ConnectedAt == null && x.FirstSendState == null && x.ReopenState == null)
            .Select(x => new { x.TenantId, x.Id }).ToListAsync(cancellationToken)).Select(x => (x.TenantId, x.Id))];
    }

    // Runs in a scope of the tenant (CreateTenantScope).
    public async Task AdvanceAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        if (await HostWorkspace.FindAsync(db, cancellationToken) is not { } host || host == tenantId) return;
        db.ChangeTracker.Clear();
        var now = timeProvider.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Under the connection's lock: a switch its owner turns at the same moment wins.
        var connection = (await db.PlatformConnections.FromSql($"SELECT * FROM integration.platform_connections WHERE \"TenantId\" = {tenantId} AND \"Id\" = {connectionId} FOR NO KEY UPDATE").ToListAsync(cancellationToken)).SingleOrDefault();
        if (connection is not { Status: ConnectionStatus.Active, Environment: "PRODUCTION", ConnectedAt: null, FirstSendState: null, ReopenState: null } || !ActiveIntegrationScope.IsMarketplace(connection.PlatformCode)) return;
        // One whose orders were never read by an opening has nothing its first send could follow: it stays as it is until they are.
        if (!ConnectionSettings.ExternalWritesEnabled(connection.SettingsJson) && await NeverSwitchedAsync(connection, cancellationToken)
            && await ActivationBootstrap.OrdersReadAsync(db, tenantId, connectionId, cancellationToken))
        {
            connection.FirstSendState = FirstSendStates.Orders;
            await NewStoreWrites.OpenAsync(db, new ConnectionSyncPolicies(db, timeProvider, configuration), configuration, connection, now, cancellationToken);
            // Not granted yet: asked again with the next pass, not remembered as its owner's no.
            if (connection.FirstSendState == FirstSendStates.Off) connection.FirstSendState = null;
            logger.LogInformation("Connection {ConnectionId} had its writes never switched: first send {State}", connectionId, connection.FirstSendState);
        }
        await NewStoreWebhook.AskAsync(db, connection, now, cancellationToken);
        if (!db.ChangeTracker.HasChanges()) return;
        if (db.Entry(connection).State == EntityState.Modified) connection.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    // No write switch of it was turned on or off, the store's own or a flow's, and its firm never stopped all automatic writes at once: each such
    // change left its line in the audit log.
    private async Task<bool> NeverSwitchedAsync(PlatformConnection connection, CancellationToken cancellationToken)
    {
        var target = connection.Id.ToString("D");
        return !await db.AuditLogs.AnyAsync(entry => entry.TenantId == connection.TenantId && (entry.Action == PriceStockMonitorService.StoppedAuditAction || entry.TargetId == target
                && (entry.Action == ConnectionSyncPolicies.WriteSwitchedAuditAction || entry.Action == ConnectionAuditTrail.SettingsChanged && entry.Reason!.Contains(ConnectionAuditTrail.ExternalWrites))), cancellationToken)
            && !await db.ConnectionSyncPolicies.AnyAsync(row => row.TenantId == connection.TenantId && row.ConnectionId == connection.Id && row.Enabled
                && (row.ResourceType == MarketplaceExternalWritePolicies.Price || row.ResourceType == MarketplaceExternalWritePolicies.Stock), cancellationToken);
    }
}
