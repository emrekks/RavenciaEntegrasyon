using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// What a store reads when it becomes active again: Aktifleştir (MarketplaceConnectionService.SetActiveAsync) and the reopening of its tenant
// (TenantReopeningService) queue the same reads. The caller has set the status and bumped the version the keys carry, and saves.
internal sealed class ActivationBootstrap(AppDbContext db, TimeProvider timeProvider, IConfiguration configuration)
{
    public async Task QueueAsync(PlatformConnection connection, CancellationToken cancellationToken)
    {
        var tenantId = connection.TenantId;
        await new ConnectionSyncPolicies(db, timeProvider, configuration).CancelScheduledSyncsAsync(tenantId, connection.Id, cancellationToken);
        await CancelSupersededAsync(connection, cancellationToken);
        var prefix = $"{MarketplaceJobTypes.ActivationBootstrapPrefix}{connection.Id:N}:{connection.Version}:";
        var correlationId = $"{MarketplaceJobTypes.ActivationBootstrapPrefix}{connection.Id:N}:{connection.Version}";
        var includeHepsiburadaCatalog = connection.PlatformCode != PlatformCodes.Hepsiburada
            || MarketplaceConnectionService.ShouldBootstrapHepsiburadaCatalogReferences(connection.Environment, configuration[$"{HepsiburadaOptions.SectionName}:ProductionCatalogBaseAddress"]);
        var other = await HostWorkspace.IsAnotherAsync(db, tenantId, cancellationToken);
        AddPlan(tenantId, connection.Id, MarketplaceConnectionService.CreateInitialDataSyncPlan(connection.PlatformCode, connection.Id, includeHepsiburadaCatalog), prefix, correlationId, other);
        // The pause's customer questions and payouts are read at once too (reads only), under a key of their own: the
        // activation-bootstrap prefix holds the incremental order reads back while any of its jobs is open, and a question
        // or finance read waiting on a quota must never delay new orders. The question read goes back to its last success
        // (MarketplaceQuestionService.CatchUpStart), the finance read too (FinanceGapPolicy, n11 RewalkAfterGap).
        var readsPrefix = $"{ReactivationCatchUpPolicy.ReadsPrefix}{connection.Id:N}:{connection.Version}:";
        foreach (var item in MarketplaceConnectionService.ActivationReads(connection.PlatformCode, connection.Environment, connection.Id))
            AddBootstrapJob(tenantId, connection.Id, item, readsPrefix, correlationId, other);
        await SnapshotPauseAsync(tenantId, connection, cancellationToken);
    }

    // Outside the installation's own workspace (HostWorkspace) a store opened again and again reads everything at most this often in an hour.
    public const int FullReadsAnHour = 3;

    // How long the store waits for its next opening; null: it may be opened now.
    public async Task<TimeSpan?> WaitAsync(PlatformConnection connection, CancellationToken cancellationToken)
    {
        if (await HostWorkspace.IsHostAsync(db, connection.TenantId, cancellationToken)) return null;
        var since = timeProvider.GetUtcNow() - ManualReadWait.Slow;
        var prefix = $"{MarketplaceJobTypes.ActivationBootstrapPrefix}{connection.Id:N}:";
        var openings = await db.IntegrationJobs.AsNoTracking()
            .Where(job => job.TenantId == connection.TenantId && job.ConnectionId == connection.Id && job.JobDedupKey.StartsWith(prefix) && job.JobDedupKey.EndsWith(":orders") && job.CreatedAt > since)
            .OrderByDescending(job => job.CreatedAt).Select(job => job.CreatedAt).Take(FullReadsAnHour).ToListAsync(cancellationToken);
        return openings.Count == FullReadsAnHour ? openings[^1] - since : null;
    }

    // Verified and opened for the first time: it has read what is new since its test, never what was there before. In the installation's own
    // workspace only a store connected from 31 Dec 2026 on (ConnectedAt): the ones before were read as they were opened then.
    public async Task<bool> IsFirstOpeningAsync(PlatformConnection connection, CancellationToken cancellationToken)
    {
        if (connection.Status != ConnectionStatus.Verified || connection.ConnectedAt is null && await HostWorkspace.IsHostAsync(db, connection.TenantId, cancellationToken)) return false;
        var byHand = ManualReadWait.InitialSyncPrefix(connection.Id);
        return !await db.SyncCursors.AsNoTracking().AnyAsync(row => row.TenantId == connection.TenantId && row.ConnectionId == connection.Id && row.ResourceType == ReactivationCatchUpPolicy.PauseResource, cancellationToken)
            && !await db.IntegrationJobs.AsNoTracking().AnyAsync(job => job.TenantId == connection.TenantId && job.ConnectionId == connection.Id && job.JobDedupKey.StartsWith(byHand), cancellationToken);
    }

    // The first order read of the store as it is active now has succeeded: the activation's own, or a later Verileri Çek. One folded into
    // another read (CoalescedCode) read nothing. Without an activation's read (Tam Sıfırlama deletes the store's jobs) any Verileri Çek counts:
    // it came after the reset, and nothing else would ever let the first send go on.
    public static async Task<bool> OrdersReadAsync(AppDbContext db, Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        var (activation, byHand) = ($"{MarketplaceJobTypes.ActivationBootstrapPrefix}{connectionId:N}:", ManualReadWait.InitialSyncPrefix(connectionId));
        var reads = await db.IntegrationJobs.AsNoTracking()
            .Where(job => job.TenantId == tenantId && job.ConnectionId == connectionId && (job.JobDedupKey.StartsWith(activation) || job.JobDedupKey.StartsWith(byHand)) && job.JobDedupKey.EndsWith(":orders"))
            .Select(job => new { job.JobDedupKey, job.CreatedAt, job.Status, job.LastErrorCode }).ToListAsync(cancellationToken);
        var latestActivation = reads.Where(read => read.JobDedupKey.StartsWith(activation, StringComparison.Ordinal)).Select(read => read.CreatedAt).DefaultIfEmpty(DateTimeOffset.MinValue).Max();
        return reads.Any(read => read.CreatedAt >= latestActivation && read.Status == JobStatus.Succeeded && read.LastErrorCode != MarketplaceSyncExecutionLock.CoalescedCode);
    }

    // The reads of an earlier opening that still wait: this opening queues every one of them again.
    private async Task CancelSupersededAsync(PlatformConnection connection, CancellationToken cancellationToken)
    {
        var (bootstrap, reads) = ($"{MarketplaceJobTypes.ActivationBootstrapPrefix}{connection.Id:N}:", $"{ReactivationCatchUpPolicy.ReadsPrefix}{connection.Id:N}:");
        var waiting = await db.IntegrationJobs.Where(job => job.TenantId == connection.TenantId && job.ConnectionId == connection.Id
            && (job.JobDedupKey.StartsWith(bootstrap) || job.JobDedupKey.StartsWith(reads))
            && (job.Status == JobStatus.Pending || job.Status == JobStatus.RetryScheduled)).ToListAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        foreach (var job in waiting) Jobs.JobStateMachine.Cancel(db, job, now, code: null, summary: null, Jobs.JobEvent.None);
        Jobs.JobStateMachine.PublishBulk(db, connection.TenantId, now, JobStatus.Cancelled, waiting.Count);
    }

    // What the catch-up note compares with (ReactivationCatchUpNotice): each data kind's last successful read before this
    // activation, kept on a cursor row of its own because the reads move those cursors right after.
    private async Task SnapshotPauseAsync(Guid tenantId, PlatformConnection connection, CancellationToken cancellationToken)
    {
        var cursors = await db.SyncCursors.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connection.Id && (x.ResourceType == "ORDERS_HOT" || x.ResourceType == "RETURNS" || x.ResourceType == "FINANCE"))
            .Select(x => new { x.ResourceType, x.LastSuccessAt })
            .ToListAsync(cancellationToken);
        var questions = await db.MarketplaceQuestionSyncStates.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connection.Id)
            .Select(x => x.LastSuccessAt)
            .FirstOrDefaultAsync(cancellationToken);
        DateTimeOffset? Of(string resource) => cursors.FirstOrDefault(x => x.ResourceType == resource)?.LastSuccessAt;
        var snapshot = new ReactivationPause(connection.Version, connection.DisabledAt, Of("ORDERS_HOT"), Of("RETURNS"), questions, Of("FINANCE"));
        var row = await db.SyncCursors.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connection.Id && x.ResourceType == ReactivationCatchUpPolicy.PauseResource, cancellationToken);
        if (row is null)
        {
            row = new SyncCursor { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connection.Id, ResourceType = ReactivationCatchUpPolicy.PauseResource, Version = 1 };
            db.SyncCursors.Add(row);
        }
        SyncCursorWrites.SetCursor(row, ReactivationCatchUpPolicy.Serialize(snapshot));
        row.LastAttemptAt = timeProvider.GetUtcNow();
        // Open (LastSuccessAt null) until the note is final or the activation is abandoned; LastSliceAt marks a written
        // "still running" note. A new activation replaces an earlier one that never got its note. Opened by the platform administrator from
        // inside the firm's panel the row is closed from the start: the firm is not told of what he does there (owner, 31 Dec 2026).
        SyncCursorWrites.MarkSuccess(row, SupportView.IsSetting ? row.LastAttemptAt : null);
        row.LastSliceAt = null;
        row.BumpVersion();
    }

    // The first reads of a store (MarketplaceConnectionService.CreateInitialDataSyncPlan). Keep these jobs in the hot lane: incremental
    // priority-0 work is continuously produced, so priority 1 can starve. They are read-only imports; the hot priority lets older snapshots
    // drain before newer incremental work. Beside the installation's own workspace: FirstReads.PriorityOf.
    public void AddPlan(Guid tenantId, Guid connectionId, IReadOnlyList<MarketplaceConnectionService.InitialDataSyncJobPlanItem> plan, string prefix, string correlationId, bool otherWorkspace)
    {
        foreach (var item in plan) AddBootstrapJob(tenantId, connectionId, item, prefix, correlationId, otherWorkspace);
    }

    private void AddBootstrapJob(Guid tenantId, Guid connectionId, MarketplaceConnectionService.InitialDataSyncJobPlanItem item, string prefix, string correlationId, bool otherWorkspace)
    {
        var job = IntegrationJobFactory.New(new IntegrationJobRequest(tenantId, connectionId, item.JobType, item.PayloadJson, $"{prefix}{item.KeySuffix}", correlationId, timeProvider.GetUtcNow()));
        job.Priority = FirstReads.PriorityOf(item.JobType, otherWorkspace);
        db.IntegrationJobs.Add(job);
    }
}
