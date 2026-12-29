using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// One address, every workspace's requests (tenant plan 5.2): when a marketplace blocks it, each store finding that out for itself would send
// it dozens of refused requests every quarter hour. A store that is refused waits as always (connection_backoffs, JobLeaseService); this
// makes the others wait with it once the refusal is known to be everybody's:
// - a gateway page alone proves nothing (one account's own 403 page looks the same): it counts when a store of another workspace was refused
//   the same kind of work by the same marketplace and still waits for it. No request is sent to find that out: until then only the refused
//   store waits, and the next one's own read tells. A wait taken over from others is never evidence, and a store that waits for a refusal of
//   its own is left alone, so its evidence ends with its own quarter hour and a block nobody meets any more holds nobody.
//   Two accounts refused for reasons of their own look the same, but then the marketplace goes on answering the others: while it does
//   (AnsweredAsync), only the refused stores wait;
// - a quota counted per IP is everybody's at once.
// The installation's own stores never wait for what the others met at the gateway, so no workspace can stop them. The others wait
// OthersLater longer than the store whose refusal told, so that one asks again before them. Rows of connection_backoffs are all it writes,
// so the queue and its wake-ups know the wait. While the limits are only counted (Tenants:Quotas) it writes nothing and the log says what
// would have waited; with one workspace there is nobody to hold.
public static class PlatformBlocks
{
    private sealed record StoreRow(Guid Id);
    private sealed record EvidenceRow(string PlatformCode, string Environment, DateTimeOffset Until);

    // An answer this recent speaks against a block too: the second refusal can follow the first within seconds.
    internal static readonly TimeSpan RecentAnswer = TimeSpan.FromMinutes(1);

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
        if (!everybodys)
        {
            var met = await db.Database.SqlQuery<EvidenceRow>($"""
                SELECT store."PlatformCode", store."Environment", met."Until" FROM integration.platform_connections refused
                JOIN integration.platform_connections store ON store."PlatformCode" = refused."PlatformCode" AND store."Environment" = refused."Environment" AND store."TenantId" <> refused."TenantId"
                JOIN integration.connection_backoffs met ON met."ConnectionId" = store."Id"
                WHERE refused."Id" = {connectionId} AND met."LockGroup" = {lockGroup} AND met."Until" > {now} AND met."Reason" = {code}
                ORDER BY met."Until" DESC LIMIT 1
                """).ToArrayAsync(cancellationToken);
            if (met is not [var evidence] || await AnsweredAsync(db, evidence.PlatformCode, evidence.Environment, lockGroup, evidence.Until, now, cancellationToken)) return;
        }
        var stores = await db.Database.SqlQuery<StoreRow>($"""
            SELECT other."Id" FROM integration.platform_connections refused
            JOIN integration.platform_connections other ON other."PlatformCode" = refused."PlatformCode" AND other."Environment" = refused."Environment"
            WHERE refused."Id" = {connectionId} AND other."Id" <> refused."Id" AND other."Status" <> 'DELETED' AND ({everybodys} OR other."TenantId" <> {host})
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

    // Whether the marketplace has given any store something for this kind of work since the refusal that holds its store until `until`, or
    // within the last RecentAnswer. Order, return and invoice checks count what they receive, and one that received nothing is no answer (a
    // webhook's job asks nothing); the other groups' sends count nothing, so there a job that succeeded is the answer. The two stock jobs
    // that only queue a send ask the marketplace nothing. A wrong answer here only leaves each store to meet the block by itself.
    private static async Task<bool> AnsweredAsync(AppDbContext db, string platformCode, string environment, string lockGroup, DateTimeOffset until, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var met = until - MarketplaceErrorRules.GatewayBlockWait;
        var since = (met < now - RecentAnswer ? met : now - RecentAnswer).ToUniversalTime();
        var counted = lockGroup is MarketplaceSyncExecutionLock.OrdersGroup or MarketplaceSyncExecutionLock.OrderInvoicesGroup or "returns";
        // The submissions carry their group on the job, not by their type.
        var jobTypes = lockGroup == MarketplaceSyncExecutionLock.InvoiceSubmitGroup ? [InvoicingJobTypes.InvoiceSubmit] : JobLeaseService.LockGroupJobTypes.Where(type => MarketplaceSyncExecutionLock.GroupFor(type) == lockGroup
            && type is not (MarketplaceJobTypes.StockProjectionDispatch or MarketplaceJobTypes.StockReconciliation)).ToArray();
        return await db.Database.SqlQuery<bool>($"""
            SELECT EXISTS (
                SELECT 1 FROM integration.platform_connections store
                JOIN integration.jobs run ON run."TenantId" = store."TenantId" AND run."ConnectionId" = store."Id"
                WHERE store."PlatformCode" = {platformCode} AND store."Environment" = {environment} AND run."JobType" = ANY({jobTypes})
                  AND run."Status" = 'SUCCEEDED' AND run."CompletedAt" > {since} AND (run."ProgressReceived" > 0 OR NOT {counted})) AS "Value"
            """).SingleAsync(cancellationToken);
    }

    private sealed record BlockRow(string PlatformCode, string Environment, string LockGroup, bool Own, bool Held, DateTimeOffset? Until);

    // The bell of the installation's own workspace (and its phones, an ERROR of "İşlem Hataları"): a marketplace refuses its stores at the
    // gateway, or those of two workspaces. A quota is no block. Returns how many notices were written.
    public static async Task<int> TellHostAsync(AppDbContext db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (await HostWorkspace.FindAsync(db, cancellationToken) is not { } host) return 0;
        var utcNow = now.ToUniversalTime();
        // Until: of the refusals the stores met themselves the newest of the second workspace, the evidence SpreadAsync weighs.
        var refusals = await db.Database.SqlQuery<BlockRow>($"""
            SELECT refusal."PlatformCode", refusal."Environment", refusal."LockGroup", bool_or(refusal."TenantId" = {host}) AS "Own", bool_or(refusal."Held") AS "Held",
                   (array_agg(refusal."Until" ORDER BY refusal."Until" DESC NULLS LAST))[2] AS "Until"
            FROM (
                SELECT store."PlatformCode", store."Environment", met."LockGroup", store."TenantId", bool_or(starts_with(met."Reason", {PlatformBlockPolicy.SharedPrefix})) AS "Held",
                       max(met."Until") FILTER (WHERE NOT starts_with(met."Reason", {PlatformBlockPolicy.SharedPrefix})) AS "Until"
                FROM integration.connection_backoffs met
                JOIN integration.platform_connections store ON store."Id" = met."ConnectionId"
                WHERE met."Until" > {utcNow} AND right(met."Reason", 16) = '_GATEWAY_BLOCKED'
                GROUP BY store."PlatformCode", store."Environment", met."LockGroup", store."TenantId") refusal
            GROUP BY refusal."PlatformCode", refusal."Environment", refusal."LockGroup"
            """).ToListAsync(cancellationToken);
        var blocks = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var refusal in refusals)
        {
            var shared = refusal.Held || refusal.Until is { } second && !await AnsweredAsync(db, refusal.PlatformCode, refusal.Environment, refusal.LockGroup, second, now, cancellationToken);
            if (shared || refusal.Own) blocks[refusal.PlatformCode] = shared || blocks.GetValueOrDefault(refusal.PlatformCode);
        }
        if (blocks.Count == 0) return 0;
        using var part = db.ServeTenant(host);
        var written = 0;
        foreach (var (platformCode, shared) in blocks)
        {
            var key = PlatformBlockPolicy.ClientKey(platformCode, shared, now);
            var message = PlatformBlockPolicy.Message(MarketplaceDisplayNames.Of(platformCode, platformCode), shared);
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
                platformCode
            }, JsonSerializerOptions.Web);
            written += await ServerNotices.WriteAsync(db, new ServerNotices.Notice(host, key, PanelNotificationSeverities.Error, JobFailureAlertPolicy.Category, PlatformBlockPolicy.Title, message,
                PlatformBlockPolicy.Href, PlatformBlockPolicy.ActionLabel, platformCode, Payload: payload, At: now), ServerNotices.Repeat.Keep, cancellationToken);
        }
        return written;
    }
}
