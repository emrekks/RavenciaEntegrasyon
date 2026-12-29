using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// The reopening of a tenant after TenantLifecycleService.ReopenAsync, one step at a time and from what is stored, so it goes on after a
// restart (SchedulerLeaderLoops.RunTenantReopeningAsync, the scheduler leader's):
//   1. a connection whose test passed gets its earlier status back and reads its orders and returns as after Aktifleştir; one whose test did
//      not pass stays passive (ReopenStates.Failed) and is not waited for;
//   2. once the first order read of every store that is back has succeeded, the full stock check is queued and the send hold ends.
// A read that fails for good keeps the hold: it never ends by time. Out of it leads a new read (Verileri Çek) or Pasife Al of that store.
public sealed class TenantReopeningService(AppDbContext db, IFullStockReconcileService stockChecks, TimeProvider timeProvider, IConfiguration configuration, ILogger<TenantReopeningService> logger)
{
    internal const string TestKeyPrefix = "tenant-reopen-test:";
    // How long the order reads may take before the owner is told that the sends still wait.
    internal static readonly TimeSpan SlowAfter = TimeSpan.FromHours(24);
    private static readonly JobStatus[] Open = [JobStatus.Pending, JobStatus.Leased, JobStatus.RetryScheduled];

    // The tenants a pass has something to do for; none on a usual day.
    public static Task<List<Guid>> HeldTenantsAsync(AppDbContext db, CancellationToken cancellationToken) =>
        TenantGate.OpenTenants(db).Where(tenant => tenant.SendHeldSince != null).Select(tenant => tenant.Id).ToListAsync(cancellationToken);

    // Runs in a scope of the tenant (CreateTenantScope). True: the hold ended.
    public async Task<bool> AdvanceAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        if (await StepAsync(tenantId, cancellationToken) is not { } heldSince) return false;
        // Queued before the hold ends and leased only after it, so no send of the ended hold can overtake it. Should the release fail, the next
        // pass gets the same runs back by the key.
        var notChecked = await StartStockChecksAsync(tenantId, heldSince, cancellationToken);
        return await ReleaseAsync(tenantId, heldSince, notChecked, cancellationToken);
    }

    // The hold's start once nothing is waited for any more; null while something is.
    private async Task<DateTimeOffset?> StepAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var tenant = await TenantReopening.Locked(db, tenantId).AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (tenant is not { Status: not RecordStatus.Disabled, SendHeldSince: { } heldSince }) return null;
        var connections = await TenantReopening.LockedConnectionsAsync(db, tenantId, cancellationToken);
        var opened = new List<Guid>();
        foreach (var connection in connections)
        {
            if (connection.ReopenState == ReopenStates.Testing) { if (await JudgeTestAsync(connection, heldSince, now, cancellationToken)) opened.Add(connection.Id); }
            else if (connection.ReopenState == ReopenStates.Reading && await IsReadAsync(connection, cancellationToken))
            {
                connection.ReopenState = null;
                connection.BumpVersion();
            }
        }
        var waiting = connections.Where(connection => connection.ReopenState is ReopenStates.Testing or ReopenStates.Reading).ToList();
        if (waiting.Count > 0 && now - heldSince >= SlowAfter)
        {
            logger.LogWarning("Reopened tenant {TenantId}: the sends are held since {HeldSince}; {Count} connection(s) not read yet", tenantId, heldSince, waiting.Count);
            await NoticeAsync(tenantId, $"{ReactivationCatchUpPolicy.KeyPrefix}tenant-reopen-slow:{heldSince.UtcTicks}", PanelNotificationSeverities.Warning, "Siparişler okunamadı, gönderim bekliyor",
                $"{Names(waiting)} siparişleri çalışma alanı açılalı bir gündür okunamadı. Okunana kadar hiçbir mağazaya stok, fiyat ve ürün gönderilmez. Verileri Çek ile yeniden okutun ya da o mağazayı Pasife Alın.", now, cancellationToken);
        }
        await db.SaveChangesAsync(cancellationToken);
        // The store's waiting answers were not asked for while it was passive.
        if (opened.Count > 0) await JobStateMachine.RestartWaitsAsync(db.IntegrationJobs.Where(job => job.TenantId == tenantId && job.ConnectionId != null && opened.Contains(job.ConnectionId.Value)), now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return waiting.Count == 0 ? heldSince : null;
    }

    // True: the connection got its earlier status back.
    private async Task<bool> JudgeTestAsync(PlatformConnection connection, DateTimeOffset heldSince, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // Hidden or deleted meanwhile: it is not waited for.
        if (connection.Status != ConnectionStatus.Disabled || connection.StatusBeforeTenantClose is not { } before)
        {
            (connection.ReopenState, connection.StatusBeforeTenantClose) = (null, null);
            connection.BumpVersion();
            return false;
        }
        var key = $"{TestKeyPrefix}{connection.Id:N}:";
        var test = await db.IntegrationJobs.AsNoTracking().Where(job => job.TenantId == connection.TenantId && job.ConnectionId == connection.Id && job.JobDedupKey.StartsWith(key) && job.CreatedAt >= heldSince)
            .OrderByDescending(job => job.CreatedAt).Select(job => (JobStatus?)job.Status).FirstOrDefaultAsync(cancellationToken);
        if (test is null) QueueTest(db, connection, now);
        if (test is null || Open.Contains(test.Value)) return false;
        connection.BumpVersion();
        if (test != JobStatus.Succeeded || await StoreClaims.RefusesOpeningAsync(db, configuration, connection, cancellationToken))
        {
            connection.ReopenState = ReopenStates.Failed;
            return false;
        }
        (connection.Status, connection.StatusBeforeTenantClose) = (before, null);
        if (ActiveIntegrationScope.IsMarketplace(connection.PlatformCode))
        {
            connection.ReopenState = ReopenStates.Reading;
            await new ActivationBootstrap(db, timeProvider, configuration).QueueAsync(connection, cancellationToken);
            return true;
        }
        // The invoice provider reads nothing, so it gets no catch-up note (ReactivationCatchUpNotice): what its closing stopped is told here.
        connection.ReopenState = null;
        var stopped = connection.DisabledAt is { } disabledAt ? await ReactivationCatchUpNotice.StoppedWritesAsync(db, connection.TenantId, connection.Id, disabledAt, now, cancellationToken) : [];
        if (stopped.Count == 0) return true;
        var (count, list) = (stopped.Sum(group => group.Count), string.Join(", ", stopped.Select(group => $"{group.JobName}: {group.Count}")));
        await NoticeAsync(connection.TenantId, $"{ReactivationCatchUpPolicy.KeyPrefix}tenant-reopen-stopped:{connection.Id:N}:{heldSince.UtcTicks}", PanelNotificationSeverities.Warning, $"{connection.DisplayName} yeniden açıldı",
            $"Çalışma alanı kapalıyken bekleyen {count} iş ({list}) kendiliğinden gönderilmedi. İşlem Takibi'nde Durduruldu durumundaki bu işlerden istediklerini Tekrar Gönder ile gönderin.",
            now, cancellationToken, ReactivationCatchUpPolicy.Href(connection.Id, connection.PlatformCode, count), ReactivationCatchUpPolicy.ActionLabel);
        return true;
    }

    // The first order read of the store as it is active now has succeeded: the activation's own, or a later Verileri Çek. One folded into
    // another read (CoalescedCode) read nothing.
    private async Task<bool> IsReadAsync(PlatformConnection connection, CancellationToken cancellationToken)
    {
        // Taken out of use meanwhile: it is not waited for. A draft (its credentials were replaced) comes back with its next test and still is.
        if (connection.Status is ConnectionStatus.Disabled or ConnectionStatus.Hidden or ConnectionStatus.Deleted) return true;
        var (activation, byHand) = ($"{MarketplaceJobTypes.ActivationBootstrapPrefix}{connection.Id:N}:", $"manual-initial-sync:{connection.Id:N}:");
        var reads = await db.IntegrationJobs.AsNoTracking()
            .Where(job => job.TenantId == connection.TenantId && job.ConnectionId == connection.Id && (job.JobDedupKey.StartsWith(activation) || job.JobDedupKey.StartsWith(byHand)) && job.JobDedupKey.EndsWith(":orders"))
            .Select(job => new { job.JobDedupKey, job.CreatedAt, job.Status, job.LastErrorCode }).ToListAsync(cancellationToken);
        var latestActivation = reads.Where(read => read.JobDedupKey.StartsWith(activation, StringComparison.Ordinal)).Select(read => (DateTimeOffset?)read.CreatedAt).Max();
        return latestActivation is { } since && reads.Any(read => read.CreatedAt >= since && read.Status == JobStatus.Succeeded && read.LastErrorCode != MarketplaceSyncExecutionLock.CoalescedCode);
    }

    // The full stock check of every store that is active: what was sold and changed while the tenant was closed reaches the marketplaces with it.
    // The answer names the stores whose automatic sending is off: no check runs for them, their stock is the owner's to send.
    private async Task<IReadOnlyList<string>> StartStockChecksAsync(Guid tenantId, DateTimeOffset heldSince, CancellationToken cancellationToken)
    {
        var marketplaces = PlatformProfile.MarketplaceCodes;
        var stores = await db.PlatformConnections.AsNoTracking()
            .Where(connection => connection.TenantId == tenantId && (connection.Status == ConnectionStatus.Active || connection.Status == ConnectionStatus.Verified) && marketplaces.Contains(connection.PlatformCode))
            .OrderBy(connection => connection.Id).ToListAsync(cancellationToken);
        var (sends, notSent) = (new List<PlatformConnection>(), new List<string>());
        foreach (var store in stores)
        {
            var open = await AutomaticPriceStockWrites.IsOpenAsync(db, tenantId, store.Id, cancellationToken);
            if (FullStockReconcileRuns.SkipReason(store, open, FullStockReconcileRuns.GlobalWritesEnabled(configuration)) is null) sends.Add(store);
            else if (await FullStockReconcileRuns.AnyCandidateAsync(db, tenantId, store.Id, cancellationToken)) notSent.Add(store.DisplayName);
        }
        if (sends.Count == 0) return notSent;
        // The versions: when a store activated meanwhile kept the hold, the next start is another one that takes it in.
        var key = $"tenant-reopen:{heldSince.UtcTicks}:{string.Join(',', sends.Select(store => store.Version))}";
        var result = await stockChecks.StartAsync(tenantId, null, new FullStockReconcileRequest([.. sends.Select(store => store.Id)]), key, $"tenant-reopen:{heldSince.UtcTicks}", cancellationToken);
        // Nothing to send, or a check that runs already.
        if (!result.Succeeded) logger.LogInformation("Reopened tenant {TenantId}: no full stock check was started ({Code})", tenantId, result.Error!.Code);
        return notSent;
    }

    // Under the lock again: a store activated or a tenant closed since the step keeps, or renews, the hold.
    private async Task<bool> ReleaseAsync(Guid tenantId, DateTimeOffset heldSince, IReadOnlyList<string> notChecked, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        db.ChangeTracker.Clear();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var tenant = await TenantReopening.Locked(db, tenantId).SingleOrDefaultAsync(cancellationToken);
        if (tenant is not { Status: not RecordStatus.Disabled } || tenant.SendHeldSince != heldSince
            || await db.PlatformConnections.AnyAsync(connection => connection.TenantId == tenantId && (connection.ReopenState == ReopenStates.Testing || connection.ReopenState == ReopenStates.Reading), cancellationToken)) return false;
        (tenant.SendHeldSince, tenant.SendReleasedAt, tenant.UpdatedAt) = (null, now, now);
        tenant.BumpVersion();
        if (notChecked.Count > 0)
            await NoticeAsync(tenantId, $"{ReactivationCatchUpPolicy.KeyPrefix}tenant-reopen-stock:{heldSince.UtcTicks}", PanelNotificationSeverities.Info, "Stok kendiliğinden gönderilmedi",
                $"Siparişler okundu ve gönderim açıldı. {string.Join(", ", notChecked)} için otomatik fiyat-stok gönderimi kapalı; bu mağazaların stoğunu elle gönderin.", now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await JobStateMachine.RestartWaitsAsync(db.IntegrationJobs.Where(job => job.TenantId == tenantId && TenantReopening.HeldJobTypes.Contains(job.JobType)), now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        logger.LogInformation("Reopened tenant {TenantId}: every open store's orders are read, the send hold since {HeldSince} ended", tenantId, heldSince);
        return true;
    }

    internal static void QueueTest(AppDbContext db, PlatformConnection connection, DateTimeOffset now)
    {
        var jobType = ActiveIntegrationScope.ConnectionTestJob(connection.PlatformCode);
        var key = $"{TestKeyPrefix}{connection.Id:N}:{now.UtcTicks}";
        JobEnqueuer.Add(db, new IntegrationJobRequest(connection.TenantId, connection.Id, jobType, JsonSerializer.Serialize(new { connectionId = connection.Id }), key, key, now)
        {
            Priority = JobPriorityPolicy.For(jobType, userInitiated: true),
            CreatedAt = now
        });
    }

    private Task NoticeAsync(Guid tenantId, string key, string severity, string title, string message, DateTimeOffset now, CancellationToken cancellationToken, string? href = "/integrations", string? action = null) =>
        ServerNotices.WriteAsync(db, new ServerNotices.Notice(tenantId, key, severity, "CONNECTION", title, message, href, action ?? ReactivationCatchUpPolicy.ConnectionActionLabel, At: now), ServerNotices.Repeat.Keep, cancellationToken);

    private static string Names(IEnumerable<PlatformConnection> connections) => string.Join(", ", connections.Select(connection => connection.DisplayName));
}
