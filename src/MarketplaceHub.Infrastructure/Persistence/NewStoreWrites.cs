using System.Text.Json.Nodes;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// A new store's writes come on with its first opening (owner, 31 Dec 2026: "onlarda açık gelsin"): the store's own write switch, the shipment
// and return writes and, once its first reads are done, the automatic price and stock sends (FirstSendService). Invoice creation stays off, and
// a store connected before keeps what its owner set. Where the marketplace did not grant the panel its writes they stay off as before.
internal static class NewStoreWrites
{
    private static readonly string[] Writes = [MarketplaceExternalWritePolicies.Price, MarketplaceExternalWritePolicies.Stock, MarketplaceExternalWritePolicies.Shipment, MarketplaceExternalWritePolicies.Return, MarketplaceExternalWritePolicies.Manual];

    // The caller saves. The price and stock rows are written switched off: what waits for the first reads is held back by them.
    public static async Task OpenAsync(AppDbContext db, ConnectionSyncPolicies policies, IConfiguration configuration, PlatformConnection connection, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // Its owner switched them on before it was opened: they are the owner's from there.
        if (ConnectionSettings.ExternalWritesEnabled(connection.SettingsJson) || !await GrantedAsync(policies, configuration, connection, cancellationToken))
        {
            (connection.FirstSendState, connection.FirstSendAt) = (null, null);
            return;
        }
        var settings = JsonNode.Parse(connection.SettingsJson)!.AsObject();
        settings[ConnectionSettings.ExternalWritesEnabledProperty] = true;
        connection.SettingsJson = settings.ToJsonString();
        var rows = await db.ConnectionSyncPolicies.Where(row => row.TenantId == connection.TenantId && row.ConnectionId == connection.Id).ToListAsync(cancellationToken);
        var opened = new List<string>();
        foreach (var write in Writes)
        {
            if (write == MarketplaceExternalWritePolicies.Manual && connection.PlatformCode != PlatformCodes.PttAvm) continue;
            if (!ScheduledJobProducer.SupportsScheduledPolicy(connection.PlatformCode, write) || ScheduledJobProducer.DefaultPolicyValues(configuration, connection.PlatformCode, write) is not { } defaults) continue;
            var row = rows.SingleOrDefault(row => row.ResourceType == write);
            if (row is null)
                db.ConnectionSyncPolicies.Add(row = new ConnectionSyncPolicy
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = connection.TenantId,
                    ConnectionId = connection.Id,
                    ResourceType = write,
                    IntervalSeconds = defaults.IntervalSeconds,
                    OverlapSeconds = defaults.OverlapSeconds,
                    JitterSeconds = defaults.JitterSeconds,
                    Version = 1
                });
            else row.BumpVersion();
            row.Enabled = !AutomaticPriceStockWrites.IsAutomaticWritePolicy(write);
            row.EnabledAt = row.Enabled ? now : null;
            if (row.Enabled) opened.Add(write);
        }
        Audit(db, connection, $"dış yazma, {string.Join(", ", opened)} açıldı (yeni mağaza)", now);
    }

    public static void Audit(AppDbContext db, PlatformConnection connection, string change, DateTimeOffset now, Guid? actorUserId = null) =>
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = connection.TenantId,
            ActorUserId = actorUserId,
            Action = ConnectionSyncPolicies.WriteSwitchedAuditAction,
            TargetType = "PlatformConnection",
            TargetId = connection.Id.ToString("D"),
            Reason = $"{connection.PlatformCode}: {change}.",
            CorrelationId = $"new-store:{connection.Id:N}",
            CreatedAt = now
        });

    private static async Task<bool> GrantedAsync(ConnectionSyncPolicies policies, IConfiguration configuration, PlatformConnection connection, CancellationToken cancellationToken)
    {
        if (!FullStockReconcileRuns.GlobalWritesEnabled(configuration)) return false;
        string[] evidence = connection.PlatformCode switch
        {
            PlatformCodes.Shopify => [MarketplaceCapabilities.PriceWrite, MarketplaceCapabilities.InventoryWrite, MarketplaceCapabilities.ProductWrite, MarketplaceCapabilities.PublicationRead, MarketplaceCapabilities.PublicationWrite],
            PlatformCodes.Hepsiburada => [MarketplaceCapabilities.PriceWrite, MarketplaceCapabilities.InventoryWrite, MarketplaceCapabilities.ShipmentWrite, MarketplaceCapabilities.ReturnWrite],
            _ => []
        };
        return evidence.Length == 0 || await policies.HasVerifiedWriteEvidenceAsync(connection, cancellationToken, evidence);
    }
}
