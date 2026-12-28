using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Finds marketplace actions whose outcome is still open: those that carry their context get a
// verification job; old records written before effects carried context are closed as unresolved
// and reported, so they no longer block anything.
// A verification job that ended without closing its record (dead, blocked, cancelled, sent to review)
// no longer counts as queued: the record gets a new job under a fresh dedup suffix, at most
// MaximumVerificationJobs in all, and after that it is closed as unresolved and reported.
// A job that was only blocked because the connection was passive or its writes were off did not verify
// anything: it does not count toward the cap. It is queued again once the connection is operational, and
// while it is not, the record waits (closed only after LegacyCloseAfter, like a record without context).
// Closing a return decision's record settles the decision the same way the verification job does.
public sealed class ExternalEffectSweep(AppDbContext db, TimeProvider timeProvider)
{
    public const int MaximumVerificationJobs = 3;

    // Codes of a verification job that stopped before reading anything because of the connection's state.
    internal static readonly string[] ConnectionBlockCodes = ["CONNECTION_INACTIVE", "CONNECTION_OUT_OF_SCOPE", "EXTERNAL_WRITES_DISABLED"];

    // The dedup keys a record's verification jobs use, in order: the original key, then ":2", ":3", ...
    internal static IReadOnlyList<string> VerificationKeys(Guid effectId)
    {
        var first = ExternalEffectReconcilePolicy.JobDedupKey(effectId);
        return [first, .. Enumerable.Range(2, MaximumVerificationJobs - 1).Select(index => $"{first}:{index}")];
    }

    // What the sweep does with a verifiable open record, given the statuses of its verification jobs:
    // nothing while one is still queued or running, the next unused key while the cap allows, or close.
    internal static (bool Close, string? NextKey) Decide(Guid effectId, IReadOnlyDictionary<string, JobStatus> jobs)
    {
        var decision = Decide(effectId, jobs.ToDictionary(job => job.Key, job => new VerificationJob(job.Value, null, 0, int.MaxValue), StringComparer.Ordinal), connectionOperational: true);
        return (decision.Close, decision.NextKey);
    }

    internal sealed record VerificationJob(JobStatus Status, string? ErrorCode, int AttemptCount, int MaxAttempts);

    // Revive: the key of a job blocked only by the connection's state, to be queued again (it does not count
    // toward the cap). Wait: such a job exists but the connection is still not operational.
    internal sealed record VerificationDecision(bool Close, string? NextKey, string? ReviveKey, bool Wait);

    internal static VerificationDecision Decide(Guid effectId, IReadOnlyDictionary<string, VerificationJob> jobs, bool connectionOperational)
    {
        if (jobs.Values.Any(job => job.Status is JobStatus.Pending or JobStatus.Leased or JobStatus.RetryScheduled)) return new(false, null, null, false);
        var keys = VerificationKeys(effectId);
        var connectionBlocked = keys.FirstOrDefault(key => jobs.TryGetValue(key, out var job) && IsConnectionBlock(job));
        if (connectionBlocked is not null)
            return connectionOperational ? new(false, null, connectionBlocked, false) : new(false, null, null, true);
        var next = keys.FirstOrDefault(key => !jobs.ContainsKey(key));
        return next is null ? new(true, null, null, false) : new(false, next, null, false);
    }

    // Jobs that may still send or settle the action their effect record stands for: running, or queued with an
    // attempt left. A job writes its record under its own type and its EffectIdempotencyKey (shipment actions);
    // instant actions have no job, so their records are not matched.
    internal static IQueryable<IntegrationJob> OpenOwnerJobs(AppDbContext db) =>
        db.IntegrationJobs.AsNoTracking().Where(job => job.EffectIdempotencyKey != null
            && (job.Status == JobStatus.Leased
                || (job.Status == JobStatus.Pending || job.Status == JobStatus.RetryScheduled) && job.AttemptCount < job.MaxAttempts));

    // Z5 (review of 17 Dec 2026): a return of a bulk decision is sent by its job through the instant decision, so its record
    // carries the instant type and the attempt's key ("return-bulk:{item}:a{n}", ReturnBulkActionPolicy), not the job's. While
    // that job runs (it may wait up to ten minutes for Trendyol's quota before the request leaves) the record is its own: a
    // read before the request leaves would take the decision for not applied. Only while it runs (LEASED): a job waiting for
    // the outcome to be checked must not hold the check back.
    internal static IQueryable<IntegrationJob> RunningBulkReturnJobs(AppDbContext db) =>
        db.IntegrationJobs.AsNoTracking().Where(job => job.JobType == MarketplaceJobTypes.ReturnBulkAction && job.Status == JobStatus.Leased);

    internal static async Task<bool> OwnerJobOpenAsync(AppDbContext db, ExternalEffectRecord effect, CancellationToken cancellationToken) =>
        await OpenOwnerJobs(db).AnyAsync(job => job.TenantId == effect.TenantId && job.JobType == effect.EffectType && job.EffectIdempotencyKey == effect.IdempotencyKey, cancellationToken)
        || await RunningBulkReturnJobs(db).AnyAsync(job => job.TenantId == effect.TenantId && effect.IdempotencyKey.StartsWith(job.JobDedupKey + ":"), cancellationToken);

    private static bool IsConnectionBlock(VerificationJob job) =>
        job.Status == JobStatus.Blocked && job.ErrorCode is { } code && ConnectionBlockCodes.Contains(code) && job.AttemptCount < job.MaxAttempts;

    public async Task<int> SweepAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        // The problem records of earlier actions whose reason is gone close here, before anything new is judged.
        // The checks that waited for review over them close with them.
        var changed = await ExternalEffectIssues.CloseSettledAsync(db, now, cancellationToken);
        changed += await ExternalEffectReviewClosure.CloseAsync(db, now, cancellationToken);
        var verifyBefore = now - ExternalEffectReconcilePolicy.MinimumAgeForNotApplied;
        // Only records with work left are taken: one whose verification job is still queued or running, or
        // an old record not yet due to be closed, is skipped, so a backlog of those cannot keep newer
        // records from being verified. A record whose own job (a queued shipment action waiting for its
        // quota) is still queued or running is not verified either: that job writes its outcome itself, and a
        // read made before its request went out would take the action for not applied and drop the record.
        var ownerJobs = OpenOwnerJobs(db).AcrossTenants("IntegrationJob@ExternalEffectSweep.SweepAsync");
        var bulkJobs = RunningBulkReturnJobs(db).AcrossTenants("IntegrationJob@ExternalEffectSweep.SweepAsync");
        var candidates = await db.ExternalEffectRecords.AcrossTenants("ExternalEffectRecord@ExternalEffectSweep.SweepAsync").AsNoTracking().OfOpenTenants(db)
            .Where(x => x.CompletedAt == null && (x.SentAt ?? x.CreatedAt) <= verifyBefore
                && !ownerJobs.Any(job => job.TenantId == x.TenantId && job.JobType == x.EffectType && job.EffectIdempotencyKey == x.IdempotencyKey)
                && !bulkJobs.Any(job => job.TenantId == x.TenantId && x.IdempotencyKey.StartsWith(job.JobDedupKey + ":")))
            .Select(x => new { x.Id, x.TenantId, x.CreatedAt, x.ConnectionId, Verifiable = x.ConnectionId != null && x.Action != null })
            .ToListAsync(cancellationToken);
        var verificationKeys = candidates.Where(x => x.Verifiable).SelectMany(x => VerificationKeys(x.Id)).ToArray();
        var jobs = (await db.IntegrationJobs.AcrossTenants("IntegrationJob@ExternalEffectSweep.SweepAsync").AsNoTracking()
                .Where(x => x.JobType == MarketplaceJobTypes.ExternalEffectReconcile && verificationKeys.Contains(x.JobDedupKey))
                .Select(x => new { x.TenantId, x.JobDedupKey, x.Status, x.LastErrorCode, x.AttemptCount, x.MaxAttempts })
                .ToListAsync(cancellationToken))
            .ToLookup(x => x.TenantId);
        var connectionIds = candidates.Where(x => x.ConnectionId is not null).Select(x => x.ConnectionId!.Value).Distinct().ToArray();
        var operational = (await db.PlatformConnections.AcrossTenants("PlatformConnection@ExternalEffectSweep.SweepAsync").AsNoTracking()
                .Where(x => connectionIds.Contains(x.Id) && (x.Status == "ACTIVE" || x.Status == "VERIFIED"))
                .Select(x => x.Id)
                .ToListAsync(cancellationToken))
            .ToHashSet();
        var decisions = new Dictionary<Guid, VerificationDecision>();
        foreach (var candidate in candidates.Where(x => x.Verifiable))
        {
            var keys = VerificationKeys(candidate.Id);
            var statuses = jobs[candidate.TenantId].Where(job => keys.Contains(job.JobDedupKey))
                .ToDictionary(job => job.JobDedupKey, job => new VerificationJob(job.Status, job.LastErrorCode, job.AttemptCount, job.MaxAttempts), StringComparer.Ordinal);
            decisions[candidate.Id] = Decide(candidate.Id, statuses, operational.Contains(candidate.ConnectionId!.Value));
        }
        bool LegacyDue(DateTimeOffset createdAt) => now - createdAt >= ExternalEffectReconcilePolicy.LegacyCloseAfter;
        var dueIds = candidates
            .Where(x => x.Verifiable
                ? decisions[x.Id] is { Close: true } or { NextKey: not null } or { ReviveKey: not null } || decisions[x.Id].Wait && LegacyDue(x.CreatedAt)
                : LegacyDue(x.CreatedAt))
            .OrderBy(x => x.CreatedAt)
            .Take(100)
            .Select(x => x.Id)
            .ToArray();
        if (dueIds.Length == 0) return changed;
        var open = await db.ExternalEffectRecords.AcrossTenants("ExternalEffectRecord@ExternalEffectSweep.SweepAsync").Where(x => dueIds.Contains(x.Id)).OrderBy(x => x.CreatedAt).ToListAsync(cancellationToken);
        var unresolved = new List<ExternalEffectRecord>();
        foreach (var effect in open)
        {
            using var part = db.ServeTenant(effect.TenantId);
            if (effect.ConnectionId is not null && effect.Action is not null)
            {
                var decision = decisions[effect.Id];
                if (decision.NextKey is { } key)
                {
                    var job = ExternalEffectReconcilePolicy.NewJob(effect, now, now);
                    job.JobDedupKey = key;
                    job.EffectIdempotencyKey = key;
                    db.IntegrationJobs.Add(job);
                    changed++;
                }
                else if (decision.ReviveKey is { } reviveKey)
                {
                    if (await ReviveAsync(effect, reviveKey, now, cancellationToken)) changed++;
                }
                else if (decision.Close)
                {
                    if (await CloseUnresolvedAsync(effect, now,
                            $"{effect.EffectType} işleminin sonucu {MaximumVerificationJobs} doğrulama denemesinde kesinleşmedi ve kapatıldı; pazaryeri panelinden kontrol edin.",
                            cancellationToken)) unresolved.Add(effect);
                    changed++;
                }
                else if (decision.Wait)
                {
                    if (await CloseUnresolvedAsync(effect, now,
                            $"{effect.EffectType} işleminin sonucu bağlantı uzun süre pasif kaldığı için doğrulanamadı ve kapatıldı; pazaryeri panelinden kontrol edin.",
                            cancellationToken)) unresolved.Add(effect);
                    changed++;
                }
            }
            else if (now - effect.CreatedAt >= ExternalEffectReconcilePolicy.LegacyCloseAfter)
            {
                if (await CloseUnresolvedAsync(effect, now,
                        $"{effect.EffectType} işleminin sonucu kesinleşmeden kaldı ve kapatıldı; pazaryeri panelinden kontrol edin.",
                        cancellationToken)) unresolved.Add(effect);
                changed++;
            }
        }
        if (changed > 0) await db.SaveChangesAsync(cancellationToken);
        // No check is left to say it: the bell tells each action closed without an outcome.
        foreach (var effect in unresolved)
        {
            using var part = db.ServeTenant(effect.TenantId);
            await ExternalEffectUnresolvedNotice.RaiseAsync(db, effect, now, cancellationToken);
        }
        return changed;
    }

    // The verification job blocked by the connection runs again under its own key, keeping its attempts.
    private async Task<bool> ReviveAsync(ExternalEffectRecord effect, string key, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var job = await db.IntegrationJobs.SingleOrDefaultAsync(x => x.TenantId == effect.TenantId && x.JobType == MarketplaceJobTypes.ExternalEffectReconcile && x.JobDedupKey == key, cancellationToken);
        if (job is null || job.Status != JobStatus.Blocked || job.AttemptCount >= job.MaxAttempts) return false;
        job.LockGroup ??= ExternalEffectReconcilePolicy.LockGroup(effect.Action);
        Jobs.JobStateMachine.Requeue(db, job, now, Jobs.JobEvent.Publish);
        return true;
    }

    // True when the record closed without an outcome, false when its decision was confirmed meanwhile.
    private async Task<bool> CloseUnresolvedAsync(ExternalEffectRecord effect, DateTimeOffset now, string summary, CancellationToken cancellationToken)
    {
        // A return action's decision must not stay "in progress" forever: it fails with the code the next claim
        // read can still upgrade to success, as when the verification job closes the record.
        if (effect.Action?.StartsWith("RETURN_", StringComparison.Ordinal) == true)
        {
            var decision = await db.ReturnDecisions
                .Where(x => x.TenantId == effect.TenantId && x.IdempotencyKey == effect.IdempotencyKey)
                .OrderByDescending(x => x.CreatedAt)
                .FirstOrDefaultAsync(cancellationToken);
            // A decision a claim read confirmed meanwhile stays confirmed: its request was applied and nothing is reported.
            if (decision?.Status == "SUCCEEDED")
            {
                effect.CompletedAt = now;
                effect.Outcome = ExternalEffectReconcilePolicy.AppliedOutcome;
                return false;
            }
            if (decision is not null && !ExternalEffectJudgement.IsSettled(decision))
            { decision.Status = "FAILED"; decision.ErrorCode = ReturnPendingStockPolicy.UnresolvedCode; decision.CompletedAt = now; }
        }
        effect.CompletedAt = now;
        effect.Outcome = ExternalEffectReconcilePolicy.UnresolvedOutcome;
        var dedupeKey = ExternalEffectIssues.Key(effect);
        var issue = await db.OperationalIssues.SingleOrDefaultAsync(x => x.TenantId == effect.TenantId && x.DedupeKey == dedupeKey, cancellationToken);
        if (issue is null)
        {
            db.OperationalIssues.Add(new OperationalIssue
            {
                Id = Guid.CreateVersion7(),
                TenantId = effect.TenantId,
                DedupeKey = dedupeKey,
                Code = "EXTERNAL_EFFECT_UNRESOLVED",
                Summary = summary,
                Status = IssueStatus.Open,
                FirstSeenAt = now,
                LastSeenAt = now,
                OccurrenceCount = 1,
                Subject = ExternalEffectIssues.Subject(effect)
            });
            return true;
        }
        issue.Code = "EXTERNAL_EFFECT_UNRESOLVED";
        issue.Summary = summary;
        issue.Status = IssueStatus.Open;
        issue.LastSeenAt = now;
        issue.OccurrenceCount++;
        return true;
    }
}
