using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// One address, every workspace's requests (tenant plan 5.2): when a marketplace blocks it, each store finding that out for itself would send
// it dozens of refused requests every quarter hour. A store that is refused waits as always (connection_backoffs, JobLeaseService); this
// makes the others wait with it once the refusal is known to be everybody's:
// - a gateway page alone proves nothing (one account's own 403 page looks the same): it counts when a store of another workspace was refused
//   the same kind of work by the same marketplace and still waits for it. No request is sent to find that out: until then only the refused
//   store waits, and the next one's own read tells. A wait taken over from others is never evidence, and a store that waits for a refusal of
//   its own is left alone, so its evidence ends with its own quarter hour and a block nobody meets any more holds nobody;
// - a quota counted per IP is everybody's at once.
// The installation's own stores never wait for what the others met at the gateway, so no workspace can stop them. The others wait
// OthersLater longer than the store whose refusal told, so that one asks again before them. Rows of connection_backoffs are all it writes,
// so the queue and its wake-ups know the wait. While the limits are only counted (Tenants:Quotas) it writes nothing and the log says what
// would have waited; with one workspace there is nobody to hold.
public static class PlatformBlocks
{
    private sealed record StoreRow(Guid Id);

    // Asked when a refused job has been saved, on the side of it: a database that is slow or away costs the others this wait,
    // never the job, and neither does a caller that has stopped waiting: the job is ended.
    internal static async Task SpreadAsync(AppDbContext db, TenantQuotas? quotas, IntegrationJob job, JobExecutionResult result, DateTimeOffset now, ILogger? logger)
    {
        if (quotas is null || !result.BackOffConnection || job.ConnectionId is not { } store || !PlatformBlockPolicy.IsIpQuota(result.ErrorCode) && !PlatformBlockPolicy.IsGatewayBlock(result.ErrorCode)) return;
        await SideRead.TryAsync("A marketplace block shared by the workspaces",
            async token =>
            {
                await SpreadAsync(db, quotas, store, JobLeaseService.LockGroupOf(job), result.ErrorCode, now, now + JobLeaseService.ConnectionBackoffWait(result), logger, token);
                return true;
            }, logger, CancellationToken.None, onCallersContext: true);
    }

    // until: the refused store's own wait.
    private static async Task SpreadAsync(AppDbContext db, TenantQuotas quotas, Guid connectionId, string lockGroup, string? code, DateTimeOffset now, DateTimeOffset until, ILogger? logger, CancellationToken cancellationToken)
    {
        var everybodys = PlatformBlockPolicy.IsIpQuota(code);
        if (await quotas.HostBesideOthersAsync(db, cancellationToken) is not { } host) return;
        var stores = await db.Database.SqlQuery<StoreRow>($"""
            SELECT other."Id" FROM integration.platform_connections refused
            JOIN integration.platform_connections other ON other."PlatformCode" = refused."PlatformCode" AND other."Environment" = refused."Environment"
            WHERE refused."Id" = {connectionId} AND other."Id" <> refused."Id" AND other."Status" <> 'DELETED' AND ({everybodys} OR other."TenantId" <> {host})
              AND ({everybodys} OR EXISTS (
                  SELECT 1 FROM integration.connection_backoffs met
                  JOIN integration.platform_connections store ON store."Id" = met."ConnectionId"
                  WHERE met."LockGroup" = {lockGroup} AND met."Until" > {now} AND met."Reason" = {code} AND store."TenantId" <> refused."TenantId"
                    AND store."PlatformCode" = refused."PlatformCode" AND store."Environment" = refused."Environment"))
            ORDER BY other."Id"
            """).Select(row => row.Id).ToArrayAsync(cancellationToken);
        if (stores.Length == 0) return;
        if (!quotas.Enforces)
        {
            logger?.LogInformation("Workspace limits (counting only): {Code} is every workspace's; {Stores} more store(s) would have waited with it for {Group}", code, stores.Length, lockGroup);
            return;
        }
        var end = everybodys ? until : until + PlatformBlockPolicy.OthersLater;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO integration.connection_backoffs AS held ("ConnectionId", "LockGroup", "Until", "Reason")
            SELECT store, {lockGroup}, {end}, {PlatformBlockPolicy.SharedPrefix + code} FROM unnest({stores}::uuid[]) AS store
            ON CONFLICT ("ConnectionId", "LockGroup") DO UPDATE
            SET "Reason" = EXCLUDED."Reason", "Until" = GREATEST(held."Until", EXCLUDED."Until") WHERE held."Until" <= {now} OR starts_with(held."Reason", {PlatformBlockPolicy.SharedPrefix})
            """, cancellationToken);
        logger?.LogWarning("Marketplace block: {Code} is every workspace's; {Stores} more store(s) wait with it for {Group} until {Until:O}", code, stores.Length, lockGroup, end);
    }

    private sealed record BlockRow(string PlatformCode, bool Shared);

    // The bell of the installation's own workspace (and its phones, an ERROR of "İşlem Hataları"): a marketplace refuses its stores at the
    // gateway, or those of two workspaces. A quota is no block. Returns how many notices were written.
    public static async Task<int> TellHostAsync(AppDbContext db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (await HostWorkspace.FindAsync(db, cancellationToken) is not { } host) return 0;
        var utcNow = now.ToUniversalTime();
        var blocks = await db.Database.SqlQuery<BlockRow>($"""
            SELECT refusal."PlatformCode", bool_or(refusal."Everybodys") AS "Shared" FROM (
                SELECT store."PlatformCode", bool_or(store."TenantId" = {host}) AS "Own",
                       bool_or(starts_with(met."Reason", {PlatformBlockPolicy.SharedPrefix})) OR count(DISTINCT store."TenantId") > 1 AS "Everybodys"
                FROM integration.connection_backoffs met
                JOIN integration.platform_connections store ON store."Id" = met."ConnectionId"
                WHERE met."Until" > {utcNow} AND right(met."Reason", 16) = '_GATEWAY_BLOCKED'
                GROUP BY store."PlatformCode", store."Environment", met."LockGroup") refusal
            WHERE refusal."Own" OR refusal."Everybodys" GROUP BY refusal."PlatformCode"
            """).ToListAsync(cancellationToken);
        if (blocks.Count == 0) return 0;
        using var part = db.ServeTenant(host);
        var written = 0;
        foreach (var block in blocks)
        {
            var key = PlatformBlockPolicy.ClientKey(block.PlatformCode, block.Shared, now);
            var message = PlatformBlockPolicy.Message(MarketplaceDisplayNames.Of(block.PlatformCode, block.PlatformCode), block.Shared);
            var payload = JsonSerializer.Serialize(new
            {
                id = key,
                message,
                kind = "error",
                createdAt = now,
                read = false,
                title = PlatformBlockPolicy.Title,
                operation = "Pazaryeri Bağlantısı",
                href = PlatformBlockPolicy.Href,
                actionLabel = PlatformBlockPolicy.ActionLabel,
                groupKey = key,
                recorded = true,
                source = "Otomatik",
                platformCode = block.PlatformCode
            }, JsonSerializerOptions.Web);
            written += await ServerNotices.WriteAsync(db, new ServerNotices.Notice(host, key, PanelNotificationSeverities.Error, JobFailureAlertPolicy.Category, PlatformBlockPolicy.Title, message,
                PlatformBlockPolicy.Href, PlatformBlockPolicy.ActionLabel, block.PlatformCode, Payload: payload, At: now), ServerNotices.Repeat.Keep, cancellationToken);
        }
        return written;
    }
}
