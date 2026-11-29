using System.Globalization;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The bell's catch-up notice of a re-activated connection (ReactivationCatchUpPolicy): exactly one per activation, written
// once every read of the activation (activation-bootstrap:… and activation-reads:… of the connection and version) has
// ended and the question catch-up and the finance read are over, or a day after the activation with what is still running
// named as such. It reads stored facts only (the activation's jobs and how they ended, the pause snapshot taken at
// activation, the question and finance cursors, the jobs a passive connection stopped) and writes the notification
// center's row alone: never a job, an order or anything sent to a marketplace. A stopped write job is only named.
// Race-safe: the row's key is unique (ON CONFLICT DO NOTHING), and besides the end of a successful activation read the
// scheduler's pass sweeps every activation of the last week (SweepAsync), so two reads ending at once, or a last read that
// failed, still get their note.
internal static class ReactivationCatchUpNotice
{
    private const string Savepoint = "reactivation_catch_up_notice";
    private static readonly JobStatus[] OpenStatuses = [JobStatus.Pending, JobStatus.Leased, JobStatus.RetryScheduled];

    // After a job of an activation: the note when it is due.
    internal static async Task<bool> RecordForJobAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid jobId, CancellationToken cancellationToken)
    {
        var key = await db.IntegrationJobs.AsNoTracking().Where(x => x.Id == jobId && x.TenantId == tenantId).Select(x => x.JobDedupKey).SingleOrDefaultAsync(cancellationToken);
        // The job itself is still leased while it reports its success: it counts as succeeded.
        return VersionOf(key, connectionId) is { } version && await RecordAsync(db, tenantId, connectionId, version, null, cancellationToken, finishingJobId: jobId);
    }

    // The scheduler's pass: every activation of the last week without its note. Returns how many notes it wrote.
    internal static async Task<int> SweepAsync(AppDbContext db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var since = now - PanelNotificationPolicy.Retention;
        var activations = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.ConnectionId != null && x.CreatedAt >= since && x.JobDedupKey.StartsWith(MarketplaceJobTypes.ActivationBootstrapPrefix) && x.JobDedupKey.EndsWith(":orders"))
            .Select(x => new { x.TenantId, ConnectionId = x.ConnectionId!.Value, x.JobDedupKey })
            .ToListAsync(cancellationToken);
        var written = 0;
        foreach (var activation in activations)
        {
            if (VersionOf(activation.JobDedupKey, activation.ConnectionId) is not { } version) continue;
            var key = ReactivationCatchUpPolicy.ClientKey(activation.ConnectionId, version);
            if (await db.PanelNotifications.AsNoTracking().AnyAsync(x => x.TenantId == activation.TenantId && x.ClientKey == key, cancellationToken)) continue;
            if (await RecordAsync(db, activation.TenantId, activation.ConnectionId, version, now, cancellationToken)) written++;
        }
        return written;
    }

    // Writes the activation's note when it is due; returns whether it was written now. clock: the scheduler's time, or
    // null for the database's (a job run reads no clock of its own here).
    internal static async Task<bool> RecordAsync(AppDbContext db, Guid tenantId, Guid connectionId, long version, DateTimeOffset? clock, CancellationToken cancellationToken, Guid? finishingJobId = null)
    {
        var clientKey = ReactivationCatchUpPolicy.ClientKey(connectionId, version);
        if (await db.PanelNotifications.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ClientKey == clientKey, cancellationToken)) return false;
        var bootstrap = $"{MarketplaceJobTypes.ActivationBootstrapPrefix}{connectionId:N}:{version.ToString(CultureInfo.InvariantCulture)}:";
        var reads = $"{ReactivationCatchUpPolicy.ReadsPrefix}{connectionId:N}:{version.ToString(CultureInfo.InvariantCulture)}:";
        var jobs = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && (x.JobDedupKey.StartsWith(bootstrap) || x.JobDedupKey.StartsWith(reads)))
            .Select(x => new { x.Id, x.JobDedupKey, x.Status, x.CreatedAt })
            .ToListAsync(cancellationToken);
        jobs = jobs.Select(x => x.Id == finishingJobId ? x with { Status = JobStatus.Succeeded } : x).ToList();
        if (jobs.Count == 0 || jobs.Any(x => OpenStatuses.Contains(x.Status))) return false;
        var activatedAt = jobs.Min(x => x.CreatedAt);
        var connection = await db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Id == connectionId)
            .Select(x => new { x.PlatformCode, x.DisplayName, x.DisabledAt })
            .SingleOrDefaultAsync(cancellationToken);
        if (connection is null) return false;
        var pause = ReactivationCatchUpPolicy.ReadPause(await db.SyncCursors.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == ReactivationCatchUpPolicy.PauseResource)
            .Select(x => x.OpaqueCursor)
            .FirstOrDefaultAsync(cancellationToken));
        if (pause is not null && pause.Version != version) pause = null;
        // Only a connection that was passive before this activation gets a note.
        if ((pause?.DisabledAt ?? connection.DisabledAt) is not { } disabledAt || disabledAt >= activatedAt) return false;

        JobStatus? StatusOf(string key) => jobs.FirstOrDefault(x => x.JobDedupKey == key)?.Status;
        var parts = new List<CatchUpPart>();
        DateTimeOffset PauseStart(DateTimeOffset? lastSuccess) => lastSuccess is { } last && last < disabledAt ? last : disabledAt;
        DateTimeOffset? Reach(CatchUpDataKind kind) => ReactivationCatchUpPolicy.OldestReadable(connection.PlatformCode, kind, activatedAt);
        foreach (var (kind, suffix, lastSuccess) in new[] { (CatchUpDataKind.Orders, "orders", pause?.Orders), (CatchUpDataKind.Returns, "returns", pause?.Returns) })
            if (StatusOf(bootstrap + suffix) is { } status)
                parts.Add(new(kind, status == JobStatus.Succeeded ? CatchUpReadState.Read : CatchUpReadState.Failed, PauseStart(lastSuccess), Reach(kind)));
        if (StatusOf(reads + "questions") is { } questionJob)
        {
            // Read only once the catch-up is over (its cursor closed) and a question read completed after the activation.
            var catchUpOpen = await db.SyncCursors.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId
                && x.ResourceType == MarketplaceQuestionService.CatchUpResource && x.LastModifiedWatermark != null, cancellationToken);
            var questionsReadAt = await db.MarketplaceQuestionSyncStates.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId).Select(x => x.LastSuccessAt).FirstOrDefaultAsync(cancellationToken);
            var state = !catchUpOpen && questionsReadAt >= activatedAt ? CatchUpReadState.Read
                : questionJob != JobStatus.Succeeded ? CatchUpReadState.Failed : CatchUpReadState.Running;
            parts.Add(new(CatchUpDataKind.Questions, state, PauseStart(pause?.Questions), Reach(CatchUpDataKind.Questions)));
        }
        if (StatusOf(reads + "finance") is { } financeJob)
        {
            // Read only once a finance read completed after the activation (a slice of a long one does not count).
            var financeReadAt = await db.SyncCursors.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == "FINANCE").Select(x => x.LastSuccessAt).FirstOrDefaultAsync(cancellationToken);
            var state = financeReadAt >= activatedAt ? CatchUpReadState.Read
                : financeJob != JobStatus.Succeeded ? CatchUpReadState.Failed : CatchUpReadState.Running;
            parts.Add(new(CatchUpDataKind.Payouts, state, PauseStart(pause?.Payouts), Reach(CatchUpDataKind.Payouts)));
        }
        if (parts.Count == 0) return false;

        var now = clock ?? (await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT now() AS \"Value\"").ToListAsync(cancellationToken))[0].ToUniversalTime();
        // A part still running holds the note back for a day at most; after that the note says what is still running.
        if (parts.Any(part => part.State == CatchUpReadState.Running) && now < activatedAt + ReactivationCatchUpPolicy.Deadline) return false;

        var stopped = await StoppedWritesAsync(db, tenantId, connectionId, disabledAt, activatedAt, cancellationToken);
        var platformCode = connection.PlatformCode.ToUpperInvariant();
        var message = ReactivationCatchUpPolicy.Message(AttentionNoticePolicy.PlatformName(platformCode), parts, stopped);
        var count = stopped.Sum(x => x.Count);
        var href = ReactivationCatchUpPolicy.Href(connectionId, platformCode, count);
        var actionLabel = count > 0 ? ReactivationCatchUpPolicy.ActionLabel : ReactivationCatchUpPolicy.ConnectionActionLabel;
        var severity = ReactivationCatchUpPolicy.Severity(parts, stopped);
        var title = ReactivationCatchUpPolicy.Title(parts);
        var storeName = NewOrderNotice.Clip(connection.DisplayName, 160);
        var transaction = db.Database.CurrentTransaction;
        if (transaction is not null) await transaction.CreateSavepointAsync(Savepoint, cancellationToken);
        try
        {
            var written = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO ops.panel_notifications ("Id", "TenantId", "UserId", "ClientKey", "Severity", "Category", "Title", "Message",
                    "Href", "ActionLabel", "PlatformCode", "StoreName", "Count", "Payload", "CreatedAt", "UpdatedAt", "ReadAt", "DismissedAt")
                VALUES ({Guid.CreateVersion7()}, {tenantId}, NULL, {clientKey}, {severity}, {"CONNECTION"}, {title}, {message},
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

    // "activation-bootstrap:{connection:N}:{version}:{read}" or "activation-reads:{connection:N}:{version}:{read}" → version.
    internal static long? VersionOf(string? dedupKey, Guid connectionId)
    {
        if (dedupKey is null) return null;
        foreach (var prefix in new[] { MarketplaceJobTypes.ActivationBootstrapPrefix, ReactivationCatchUpPolicy.ReadsPrefix })
        {
            var head = $"{prefix}{connectionId:N}:";
            if (!dedupKey.StartsWith(head, StringComparison.Ordinal)) continue;
            var rest = dedupKey[head.Length..];
            var colon = rest.IndexOf(':');
            return colon > 0 && long.TryParse(rest[..colon], NumberStyles.None, CultureInfo.InvariantCulture, out var version) ? version : null;
        }
        return null;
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
