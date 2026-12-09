using System.Globalization;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The bell's catch-up notice of a re-activated connection (ReactivationCatchUpPolicy), one row per activation.
// It starts from the pause record the activation writes (REACTIVATION_PAUSE cursor row; no record, no note: an activation
// from before this release is never announced). The row is open while its note is due: the note waits until every read of
// the activation (activation-bootstrap:… and activation-reads:…) has ended and the question catch-up and the finance read
// are over; after a day it is written as "still running" and turned into its final form (same row, unread again) when the
// rest ends, or a week after the activation with what never finished named. A final note, a connection no longer active
// (passive again, hidden, deleted) or a record that cannot be read closes the row, so a scheduler tick with nothing pending
// costs one query. Stored facts only (the jobs and how they ended, the pause record, the question and finance cursors, the
// jobs a passive connection stopped); it writes the notification center's row and the pause row alone, never a job, an
// order or anything sent to a marketplace. Race-safe: the notice key is unique, and the scheduler's sweep finds what a job's
// own report missed (two reads ending at once, a last read that failed).
internal static class ReactivationCatchUpNotice
{
    private const string Savepoint = "reactivation_catch_up_notice";
    private static readonly JobStatus[] OpenStatuses = [JobStatus.Pending, JobStatus.Leased, JobStatus.RetryScheduled];

    internal sealed record PendingActivation(Guid RowId, Guid TenantId, Guid ConnectionId, string? Record, bool RunningWritten, string Status, string PlatformCode, string? DisplayName);

    // The open pause rows (optionally of one tenant or one connection) with their connection, in one query.
    private static IQueryable<PendingActivation> Pending(AppDbContext db, Guid? tenantId = null, Guid? connectionId = null)
    {
        var rows = db.SyncCursors.AsNoTracking().Where(row => row.ResourceType == ReactivationCatchUpPolicy.PauseResource && row.LastSuccessAt == null);
        if (tenantId is { } tenant) rows = rows.Where(row => row.TenantId == tenant);
        if (connectionId is { } id) rows = rows.Where(row => row.ConnectionId == id);
        return from row in rows
               join connection in db.PlatformConnections.AsNoTracking() on new { row.TenantId, Id = row.ConnectionId } equals new { connection.TenantId, connection.Id }
               select new PendingActivation(row.Id, row.TenantId, row.ConnectionId, row.OpaqueCursor, row.LastSliceAt != null, connection.Status, connection.PlatformCode, connection.DisplayName);
    }

    // After a job of an activation: the note when it is due.
    internal static async Task<bool> RecordForJobAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid jobId, CancellationToken cancellationToken)
    {
        var key = await db.IntegrationJobs.AsNoTracking().Where(x => x.Id == jobId && x.TenantId == tenantId).Select(x => x.JobDedupKey).SingleOrDefaultAsync(cancellationToken);
        if (VersionOf(key, connectionId) is not { } version) return false;
        var pending = await Pending(db, tenantId, connectionId).FirstOrDefaultAsync(cancellationToken);
        if (pending is null || ReactivationCatchUpPolicy.ReadPause(pending.Record)?.Version != version) return false;
        // The job itself is still leased while it reports its success: it counts as succeeded.
        return await EvaluateAsync(db, pending, null, cancellationToken, jobId);
    }

    // The scheduler's pass: every open pause row. tenantId narrows it (tests). Returns how many notes it wrote or changed.
    internal static async Task<int> SweepAsync(AppDbContext db, DateTimeOffset now, CancellationToken cancellationToken, Guid? tenantId = null)
    {
        var written = 0;
        foreach (var pending in await Pending(db, tenantId).ToListAsync(cancellationToken))
            if (await EvaluateAsync(db, pending, now, cancellationToken)) written++;
        return written;
    }

    // clock: the scheduler's time, or null for the database's (a job run reads no clock of its own here).
    private static async Task<bool> EvaluateAsync(AppDbContext db, PendingActivation pending, DateTimeOffset? clock, CancellationToken cancellationToken, Guid? finishingJobId = null)
    {
        var (tenantId, connectionId) = (pending.TenantId, pending.ConnectionId);
        // Passive again, hidden or deleted: this activation is over without a note. A record that cannot be read gives none.
        if (pending.Status is not ("ACTIVE" or "VERIFIED") || ReactivationCatchUpPolicy.ReadPause(pending.Record) is not { } pause || pause.DisabledAt is not { } disabledAt)
            return await CloseAsync(db, pending.RowId, clock, cancellationToken) && false;
        var version = pause.Version.ToString(CultureInfo.InvariantCulture);
        var bootstrap = $"{MarketplaceJobTypes.ActivationBootstrapPrefix}{connectionId:N}:{version}:";
        var reads = $"{ReactivationCatchUpPolicy.ReadsPrefix}{connectionId:N}:{version}:";
        var jobs = (await db.IntegrationJobs.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && (x.JobDedupKey.StartsWith(bootstrap) || x.JobDedupKey.StartsWith(reads)))
                .Select(x => new { x.Id, x.JobDedupKey, x.Status, x.CreatedAt })
                .ToListAsync(cancellationToken))
            .Select(x => x.Id == finishingJobId ? x with { Status = JobStatus.Succeeded } : x).ToList();
        if (jobs.Count == 0) return await CloseAsync(db, pending.RowId, clock, cancellationToken) && false;
        var activatedAt = jobs.Min(x => x.CreatedAt);
        if (disabledAt >= activatedAt) return await CloseAsync(db, pending.RowId, clock, cancellationToken) && false;
        var anyOpen = jobs.Any(x => OpenStatuses.Contains(x.Status));
        // Reads still running within the first day: nothing more to look at this pass.
        if (anyOpen && clock is { } early && early < activatedAt + ReactivationCatchUpPolicy.Deadline) return false;

        JobStatus? StatusOf(string key) => jobs.FirstOrDefault(x => x.JobDedupKey == key)?.Status;
        static CatchUpReadState JobState(JobStatus status) =>
            OpenStatuses.Contains(status) ? CatchUpReadState.Running : status == JobStatus.Succeeded ? CatchUpReadState.Read : CatchUpReadState.Failed;
        DateTimeOffset PauseStart(DateTimeOffset? lastSuccess) => lastSuccess is { } last && last < disabledAt ? last : disabledAt;
        DateTimeOffset? Reach(CatchUpDataKind kind) => ReactivationCatchUpPolicy.OldestReadable(pending.PlatformCode, kind, activatedAt);
        var parts = new List<CatchUpPart>();
        foreach (var (kind, suffix, lastSuccess) in new[] { (CatchUpDataKind.Orders, "orders", pause.Orders), (CatchUpDataKind.Returns, "returns", pause.Returns) })
            if (StatusOf(bootstrap + suffix) is { } status)
                parts.Add(new(kind, JobState(status), PauseStart(lastSuccess), Reach(kind)));
        if (StatusOf(reads + "questions") is { } questionJob)
        {
            // Read only once the catch-up is over (its cursor closed) and a question read completed after the activation.
            var catchUpOpen = await db.SyncCursors.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId
                && x.ResourceType == MarketplaceQuestionService.CatchUpResource && x.LastModifiedWatermark != null, cancellationToken);
            var questionsReadAt = await db.MarketplaceQuestionSyncStates.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId).Select(x => x.LastSuccessAt).FirstOrDefaultAsync(cancellationToken);
            var state = !catchUpOpen && questionsReadAt >= activatedAt && !OpenStatuses.Contains(questionJob) ? CatchUpReadState.Read
                : JobState(questionJob) == CatchUpReadState.Failed ? CatchUpReadState.Failed : CatchUpReadState.Running;
            parts.Add(new(CatchUpDataKind.Questions, state, PauseStart(pause.Questions), Reach(CatchUpDataKind.Questions)));
        }
        if (StatusOf(reads + "finance") is { } financeJob)
        {
            // Read only once a finance read completed after the activation (a slice of a long one does not count).
            var financeReadAt = await db.SyncCursors.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == "FINANCE").Select(x => x.LastSuccessAt).FirstOrDefaultAsync(cancellationToken);
            var state = financeReadAt >= activatedAt && !OpenStatuses.Contains(financeJob) ? CatchUpReadState.Read
                : JobState(financeJob) == CatchUpReadState.Failed ? CatchUpReadState.Failed : CatchUpReadState.Running;
            parts.Add(new(CatchUpDataKind.Payouts, state, PauseStart(pause.Payouts), Reach(CatchUpDataKind.Payouts)));
        }
        if (parts.Count == 0) return await CloseAsync(db, pending.RowId, clock, cancellationToken) && false;

        var now = clock ?? await DatabaseNowAsync(db, cancellationToken);
        if (parts.Any(part => part.State == CatchUpReadState.Running))
        {
            if (now < activatedAt + ReactivationCatchUpPolicy.Deadline) return false;
            // A week on: what never finished is named and the note is final.
            if (now >= activatedAt + ReactivationCatchUpPolicy.FinalDeadline)
                parts = parts.Select(part => part.State == CatchUpReadState.Running ? part with { State = CatchUpReadState.Unfinished } : part).ToList();
            // The "still running" note is written once; it changes only into its final form.
            else if (pending.RunningWritten) return false;
        }
        var final = parts.All(part => part.State != CatchUpReadState.Running);
        var stopped = await StoppedWritesAsync(db, tenantId, connectionId, disabledAt, activatedAt, cancellationToken);
        await WriteAsync(db, tenantId, connectionId, pause.Version, pending, parts, stopped, final, now, cancellationToken);
        if (final) await CloseAsync(db, pending.RowId, now, cancellationToken);
        else await db.SyncCursors.Where(x => x.Id == pending.RowId).ExecuteUpdateAsync(set => set.SetProperty(x => x.LastSliceAt, now), cancellationToken);
        return true;
    }

    private static async Task<DateTimeOffset> DatabaseNowAsync(AppDbContext db, CancellationToken cancellationToken) =>
        (await db.Database.SqlQueryRaw<DateTimeOffset>("SELECT now() AS \"Value\"").ToListAsync(cancellationToken))[0].ToUniversalTime();

    // Closes the pause row (its note is final, or this activation will never get one).
    private static async Task<bool> CloseAsync(AppDbContext db, Guid rowId, DateTimeOffset? clock, CancellationToken cancellationToken)
    {
        var now = clock ?? await DatabaseNowAsync(db, cancellationToken);
        await db.SyncCursors.Where(x => x.Id == rowId).ExecuteUpdateAsync(set => set.SetProperty(x => x.LastSuccessAt, now), cancellationToken);
        return true;
    }

    // One row per activation: the "still running" note is inserted once; the final note inserts the row or turns the
    // running one into its final form, unread and back in the bell.
    private static async Task WriteAsync(AppDbContext db, Guid tenantId, Guid connectionId, long version, PendingActivation pending,
        IReadOnlyList<CatchUpPart> parts, IReadOnlyList<StoppedWriteGroup> stopped, bool final, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var clientKey = ReactivationCatchUpPolicy.ClientKey(connectionId, version);
        var platformCode = pending.PlatformCode.ToUpperInvariant();
        var message = ReactivationCatchUpPolicy.Message(AttentionNoticePolicy.PlatformName(platformCode), parts, stopped);
        var count = stopped.Sum(x => x.Count);
        var href = ReactivationCatchUpPolicy.Href(connectionId, platformCode, count);
        var actionLabel = count > 0 ? ReactivationCatchUpPolicy.ActionLabel : ReactivationCatchUpPolicy.ConnectionActionLabel;
        var severity = ReactivationCatchUpPolicy.Severity(parts, stopped);
        var title = ReactivationCatchUpPolicy.Title(parts);
        var storeName = NewOrderNotice.Clip(pending.DisplayName, 160);
        var badge = Math.Max(1, count);
        var transaction = db.Database.CurrentTransaction;
        if (transaction is not null) await transaction.CreateSavepointAsync(Savepoint, cancellationToken);
        try
        {
            if (final)
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO ops.panel_notifications AS existing ("Id", "TenantId", "UserId", "ClientKey", "Severity", "Category", "Title", "Message",
                        "Href", "ActionLabel", "PlatformCode", "StoreName", "Count", "Payload", "CreatedAt", "UpdatedAt", "ReadAt", "DismissedAt")
                    VALUES ({Guid.CreateVersion7()}, {tenantId}, NULL, {clientKey}, {severity}, {"CONNECTION"}, {title}, {message},
                        {href}, {actionLabel}, {platformCode}, {storeName}, {badge}, NULL, {now}, {now}, NULL, NULL)
                    ON CONFLICT ("TenantId", "ClientKey") DO UPDATE SET
                        "Severity" = EXCLUDED."Severity", "Title" = EXCLUDED."Title", "Message" = EXCLUDED."Message", "Href" = EXCLUDED."Href",
                        "ActionLabel" = EXCLUDED."ActionLabel", "Count" = EXCLUDED."Count", "UpdatedAt" = EXCLUDED."UpdatedAt", "ReadAt" = NULL, "DismissedAt" = NULL
                    WHERE existing."UserId" IS NULL
                    """, cancellationToken);
                // A new re-activation is new for every person too (their own marks, B14B-I04 review).
                await PanelNotificationService.ResetSharedMarksAsync(db, tenantId, clientKey, dismissed: true, cancellationToken);
            }
            else
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO ops.panel_notifications ("Id", "TenantId", "UserId", "ClientKey", "Severity", "Category", "Title", "Message",
                        "Href", "ActionLabel", "PlatformCode", "StoreName", "Count", "Payload", "CreatedAt", "UpdatedAt", "ReadAt", "DismissedAt")
                    VALUES ({Guid.CreateVersion7()}, {tenantId}, NULL, {clientKey}, {severity}, {"CONNECTION"}, {title}, {message},
                        {href}, {actionLabel}, {platformCode}, {storeName}, {badge}, NULL, {now}, {now}, NULL, NULL)
                    ON CONFLICT ("TenantId", "ClientKey") DO NOTHING
                    """, cancellationToken);
            if (transaction is not null) await transaction.ReleaseSavepointAsync(Savepoint, cancellationToken);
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
