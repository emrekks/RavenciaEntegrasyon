using System.Globalization;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The bell's "Pasif Dönem Okuması Tamamlandı" notice (ReactivationCatchUpPolicy): written once per activation, when the
// last of the activation's reads (activation-bootstrap:{connection}:{version}:…) ends successfully. Reads stored facts only
// (the activation's jobs, the connection's DisabledAt, the order cursor, the jobs a passive connection stopped) and writes
// the notification center's row alone: never a job, an order or anything sent to a marketplace. A stopped write job is
// only named, never queued again.
internal static class ReactivationCatchUpNotice
{
    private const string Savepoint = "reactivation_catch_up_notice";
    private static readonly JobStatus[] OpenStatuses = [JobStatus.Pending, JobStatus.Leased, JobStatus.RetryScheduled];

    // Returns whether the notice was written.
    internal static async Task<bool> RecordAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid jobId, CancellationToken cancellationToken)
    {
        var key = await db.IntegrationJobs.AsNoTracking().Where(x => x.Id == jobId && x.TenantId == tenantId).Select(x => x.JobDedupKey).SingleOrDefaultAsync(cancellationToken);
        if (ActivationOf(key, connectionId) is not { } activation) return false;
        var jobs = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.JobDedupKey.StartsWith(activation.Prefix))
            .Select(x => new { x.Id, x.Status, x.CreatedAt })
            .ToListAsync(cancellationToken);
        // This job is still leased while it reports; any other read of the activation still to run waits for the last one.
        if (jobs.Count == 0 || jobs.Any(x => x.Id != jobId && OpenStatuses.Contains(x.Status))) return false;
        var clientKey = ReactivationCatchUpPolicy.ClientKey(connectionId, activation.Version);
        if (await db.PanelNotifications.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ClientKey == clientKey, cancellationToken)) return false;
        var activatedAt = jobs.Min(x => x.CreatedAt);
        var connection = await db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Id == connectionId)
            .Select(x => new { x.PlatformCode, x.DisplayName, x.DisabledAt })
            .SingleOrDefaultAsync(cancellationToken);
        if (connection?.DisabledAt is not { } disabledAt || disabledAt >= activatedAt) return false;
        // The pause starts at the last order read that completed before it, else when the connection was set passive.
        var lastOrderRead = await db.SyncCursors.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == NewOrderNoticePolicy.CaughtUpCursor)
            .Select(x => x.LastSuccessAt)
            .FirstOrDefaultAsync(cancellationToken);
        var pauseStart = lastOrderRead is { } last && last < disabledAt ? last : disabledAt;
        var coverage = ReactivationCatchUpPolicy.Coverage(connection.PlatformCode, pauseStart, activatedAt);
        var stopped = await StoppedWritesAsync(db, tenantId, connectionId, disabledAt, activatedAt, cancellationToken);
        var platformCode = connection.PlatformCode.ToUpperInvariant();
        var message = ReactivationCatchUpPolicy.Message(AttentionNoticePolicy.PlatformName(platformCode), pauseStart, coverage, stopped);
        var count = stopped.Sum(x => x.Count);
        var href = ReactivationCatchUpPolicy.Href(connectionId, platformCode, count);
        var actionLabel = count > 0 ? ReactivationCatchUpPolicy.ActionLabel : ReactivationCatchUpPolicy.ConnectionActionLabel;
        var severity = ReactivationCatchUpPolicy.Severity(coverage, stopped);
        var storeName = NewOrderNotice.Clip(connection.DisplayName, 160);
        var now = (await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT now() AS \"Value\"").ToListAsync(cancellationToken))[0].ToUniversalTime();
        var transaction = db.Database.CurrentTransaction;
        if (transaction is not null) await transaction.CreateSavepointAsync(Savepoint, cancellationToken);
        try
        {
            var written = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO ops.panel_notifications ("Id", "TenantId", "UserId", "ClientKey", "Severity", "Category", "Title", "Message",
                    "Href", "ActionLabel", "PlatformCode", "StoreName", "Count", "Payload", "CreatedAt", "UpdatedAt", "ReadAt", "DismissedAt")
                VALUES ({Guid.CreateVersion7()}, {tenantId}, NULL, {clientKey}, {severity}, {"CONNECTION"}, {ReactivationCatchUpPolicy.Title}, {message},
                    {href}, {actionLabel}, {platformCode}, {storeName}, {Math.Max(1, count)}, NULL, {now}, {now}, NULL, NULL)
                ON CONFLICT ("TenantId", "ClientKey") DO NOTHING
                """, cancellationToken);
            if (transaction is not null) await transaction.ReleaseSavepointAsync(Savepoint, cancellationToken);
            return written > 0;
        }
        catch when (transaction is not null)
        {
            await transaction.RollbackToSavepointAsync(Savepoint, CancellationToken.None);
            throw;
        }
    }

    internal sealed record Activation(string Prefix, long Version);

    // "activation-bootstrap:{connection:N}:{version}:{read}" → the activation's prefix and version.
    internal static Activation? ActivationOf(string? dedupKey, Guid connectionId)
    {
        var head = $"{MarketplaceJobTypes.ActivationBootstrapPrefix}{connectionId:N}:";
        if (dedupKey is null || !dedupKey.StartsWith(head, StringComparison.Ordinal)) return null;
        var rest = dedupKey[head.Length..];
        var colon = rest.IndexOf(':');
        if (colon <= 0 || !long.TryParse(rest[..colon], NumberStyles.None, CultureInfo.InvariantCulture, out var version)) return null;
        return new($"{head}{rest[..colon]}:", version);
    }

    // The write jobs of the connection stopped with "Bağlantı pasif" between it was set passive and made active again.
    internal static async Task<IReadOnlyList<StoppedWriteGroup>> StoppedWritesAsync(AppDbContext db, Guid tenantId, Guid connectionId, DateTimeOffset disabledAt, DateTimeOffset activatedAt, CancellationToken cancellationToken)
    {
        var types = JobTypeRegistry.WritingJobTypes.ToArray();
        var stopped = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && types.Contains(x.JobType)
                && x.Status == JobStatus.Blocked && x.LastErrorCode == ReactivationCatchUpPolicy.InactiveCode
                && x.CompletedAt >= disabledAt && x.CompletedAt <= activatedAt)
            .GroupBy(x => x.JobType)
            .Select(group => new { JobType = group.Key, Count = group.Count() })
            .ToListAsync(cancellationToken);
        return stopped
            .GroupBy(x => JobFailureAlertPolicy.JobName(x.JobType), StringComparer.Ordinal)
            .Select(group => new StoppedWriteGroup(group.Key, group.Sum(x => x.Count)))
            .OrderByDescending(x => x.Count).ThenBy(x => x.JobName, StringComparer.Ordinal)
            .ToList();
    }
}
