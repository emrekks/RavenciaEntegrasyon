using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed class ScheduledJobProducer(AppDbContext db, TimeProvider timeProvider, IConfiguration configuration, ILogger<ScheduledJobProducer>? logger = null) : IScheduledJobProducer
{
    private readonly ILogger log = logger ?? NullLogger<ScheduledJobProducer>.Instance;

    internal const int InvoiceDueScanIntervalSeconds = 1800;

    // One due scan per tenant per half-hour bucket (the dedup key of INVOICE_DUE_SCAN).
    internal static long InvoiceDueScanBucket(DateTimeOffset now) => now.ToUnixTimeSeconds() / InvoiceDueScanIntervalSeconds;

    // The policy passes run on their own slower timer (the worker calls this every five minutes and at
    // startup); the default upgrades only when asked, which the worker does at startup and hourly.
    public async Task MaintainPoliciesAsync(bool includeDefaults, CancellationToken cancellationToken)
    {
        await DisableProductAutomationAsync(cancellationToken);
        if (includeDefaults) await EnsureDefaultPoliciesAsync(cancellationToken);
        await DisableExternalWriteAutomationAsync(cancellationToken);
        db.ChangeTracker.Clear();
        // Old failures of scheduled reads that a later run of the same read has replaced stop counting as errors. Display
        // housekeeping only: a failure here never stops the pass.
        try
        {
            await ScheduledReadSupersession.CloseAsync(db, timeProvider.GetUtcNow(), cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException) { LogMaintenanceFailure(exception); }
        // Reads asked for by hand that wait in review on refused credentials run again once a later run of the same read got through.
        try
        {
            await ScheduledReadSupersession.RetryCredentialReviewsAsync(db, timeProvider.GetUtcNow(), cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException) { LogMaintenanceFailure(exception); }
        // Old publish and approval failures of a product that a later publish or approval on the same connection has
        // replaced leave the job queue and the review counts (also the ones from before this pass existed).
        try
        {
            await PublicationJobSupersession.CloseAsync(db, timeProvider.GetUtcNow(), cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException) { LogMaintenanceFailure(exception); }
        // Old failed product writes (update, publish, archive) that a later write of the same type for the same product on
        // the same connection has replaced are closed too; price, stock and invoice jobs are never touched.
        try
        {
            await ProductWriteSupersession.CloseAsync(db, timeProvider.GetUtcNow(), cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException) { LogMaintenanceFailure(exception); }
        // Marketplace lists a connection supports but has never read (at startup and hourly; once a day per gap).
        if (includeDefaults)
        {
            await ReferenceSnapshotBackfill.QueueMissingAsync(db, timeProvider, configuration, cancellationToken);
            db.ChangeTracker.Clear();
            // Live Shopify publications without a variant link get one, so the link verification can judge them. A failure
            // here never stops the pass (nor the startup recovery's scheduling after it).
            try
            {
                await ShopifyListingLinkBackfill.EnsureAsync(db, timeProvider, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException) { LogMaintenanceFailure(exception); }
            db.ChangeTracker.Clear();
            // Orders saved before their buyer kind was kept get it, by the invoice's rule (the "Fatura Türü" filter).
            try
            {
                await OrderBuyerTypes.BackfillAsync(db, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException) { LogMaintenanceFailure(exception); }
            db.ChangeTracker.Clear();
            // Orders without a kept customer name (older ones, or snapshots written outside the tracker) get it, so the
            // Returns search decides them in the database (SIPARIS-STOK-9).
            try
            {
                await OrderCustomerSearchNames.BackfillAsync(db, cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException) { LogMaintenanceFailure(exception); }
            db.ChangeTracker.Clear();
        }
    }

    public Task<int> EnqueueDueAsync(CancellationToken cancellationToken) => EnqueueDueAsync(atStartup: false, cancellationToken);

    // atStartup: the worker's startup pass (Worker.RecoverAtStartupAsync); its background reads are spread over the next
    // minutes (StartupSpreadPolicy, Worker:StartupSpread:*).
    public async Task<int> EnqueueDueAsync(bool atStartup, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var added = 0;
        var timing = SchedulerTimingSettings.From(configuration);
        added += await PrepareQueuePassAsync(now, cancellationToken);
        var policies = await SchedulablePoliciesAsync(cancellationToken);
        var bootstrapConnections = (await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.ConnectionId != null
                && x.JobDedupKey.StartsWith(MarketplaceJobTypes.ActivationBootstrapPrefix)
                && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled))
            .Select(x => x.ConnectionId!.Value)
            .Distinct()
            .ToListAsync(cancellationToken)).ToHashSet();
        // Decision A: a stock reconcile pass is queued only for a connection whose automatic price/stock writes are open.
        var openPriceStockConnections = new HashSet<Guid>();
        foreach (var tenantGroup in policies.Where(row => IsStockReconcilePolicy(row.Policy.ResourceType) && WritesEnabled(row.Connection.SettingsJson)).GroupBy(row => row.Policy.TenantId))
            openPriceStockConnections.UnionWith(await AutomaticPriceStockWrites.OpenConnectionIdsAsync(db, tenantGroup.Key, tenantGroup.Select(row => row.Connection.Id).Distinct().ToArray(), cancellationToken));
        // Write gates, plan item 6 phase F1: the catch-up flow's decision for each connection whose flow is on, compared with
        // WritePermission's CatchUpSchedule stage (WriteGateShadow). Decides nothing.
        foreach (var catchUp in policies.Where(row => row.Policy.ResourceType == StockRetryPolicy))
            await WriteGateShadow.Current.CompareAsync(db, configuration, "ScheduledJobProducer.EnqueueDueAsync (catch-up)", catchUp.Policy.TenantId, catchUp.Connection.Id,
                openPriceStockConnections.Contains(catchUp.Connection.Id), cancellationToken, WriteGateStage.CatchUpSchedule);
        var scheduledPolicyIds = new List<Guid>();
        // KUYRUK-10 (16 Nov 2026): the pass decides in three steps, so the lookups that used to run one by one for every
        // policy (the latest question and return, open returns, whether a job key is taken) are read in a few queries:
        //   1. the checks made from the policy row alone (as the loop made them first);
        //   2. for the policies left, the batched reads; then each policy's own remaining checks, which end in the job
        //      keys it would queue (its decision does not depend on what the other policies queue);
        //   3. in policy order, the lane reservations of this pass and the taken keys decide what is queued.
        // Each policy is still scheduled on its own: one that throws is logged and skipped (ScheduledPolicyIsolation).
        var (duePolicies, failedPolicies) = await DuePoliciesAsync(policies, bootstrapConnections, openPriceStockConnections, timing, now, cancellationToken);
        var (plannedPolicies, failedPlans) = await PlannedPoliciesAsync(duePolicies, timing, now, cancellationToken);
        failedPolicies += failedPlans;
        added += await QueuePlannedAsync(plannedPolicies, scheduledPolicyIds, atStartup, timing, now, cancellationToken);
        if (failedPolicies > 0)
        {
            Telemetry.MarketplaceHubTelemetry.ScheduledPolicyFailures.Add(failedPolicies);
            log.LogWarning("Scheduler pass skipped {Failed} of {Total} sync policies that failed", failedPolicies, policies.Count);
        }
        // Tenants that have invoices (an EXISTS per tenant instead of a DISTINCT over every invoice).
        var dueTenants = await db.Tenants.AsNoTracking()
            .Where(tenant => db.Invoices.Any(invoice => invoice.TenantId == tenant.Id))
            .Select(tenant => tenant.Id)
            .ToListAsync(cancellationToken);
        // Every 30 minutes (1 Nov 2026: every 5 minutes was 288 jobs a day, more than half of the invoice tab). The
        // due list and its notices are therefore at most half an hour behind.
        var invoiceBucket = InvoiceDueScanBucket(now);
        var invoiceScans = dueTenants.Select(tenantId => (TenantId: tenantId, Dedup: $"scheduled:invoice-due:{tenantId:N}:{invoiceBucket}")).ToList();
        var takenScanKeys = await TakenDedupKeysAsync(invoiceScans.Select(scan => (scan.TenantId, InvoicingJobTypes.InvoiceDueScan, scan.Dedup)), cancellationToken);
        foreach (var (tenantId, dedup) in invoiceScans)
        {
            if (takenScanKeys.Contains((tenantId, InvoicingJobTypes.InvoiceDueScan, dedup))) continue;
            JobEnqueuer.Add(db, NewJobRequest(tenantId, null, InvoicingJobTypes.InvoiceDueScan, dedup, "{}", now, $"scheduler-{Guid.NewGuid():N}"));
            added++;
        }
        added += await QueueProductMediaArchiveAsync(now, cancellationToken);
        // A reference read with nothing left to queue for its slot is still marked as scheduled (OneAtATime above).
        if (added == 0 && scheduledPolicyIds.Count == 0) return 0;
        // Another worker may win the unique dedup race for one of the rows: only that row is left out (scan 13 Nov 2026;
        // the whole pass used to be thrown away and every other due job waited for the next pass).
        if (added > 0) added = await SaveQueuedJobsAsync(cancellationToken);
        // When each policy last queued its job is written on its own, without the policy's version check: a
        // user saving a policy meanwhile no longer throws the whole pass away, and the save does not conflict
        // with this write either.
        if (scheduledPolicyIds.Count > 0)
            await db.ConnectionSyncPolicies
                .Where(policy => scheduledPolicyIds.Contains(policy.Id))
                .ExecuteUpdateAsync(setters => setters.SetProperty(policy => policy.LastScheduledAt, now), cancellationToken);
        return added;
    }

    private async Task<int> PrepareQueuePassAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var added = 0;
        // A connection that has just become operational gets its policies at once instead of waiting
        // for the hourly defaults pass; the check is a single EXISTS query.
        if (await ConnectionsWithoutPoliciesExistAsync(cancellationToken)) await EnsureDefaultPoliciesAsync(cancellationToken);
        added += await RetestTransientDraftsAsync(now, cancellationToken);
        added += await RetestFailedOperationalConnectionsAsync(now, cancellationToken);
        // The catch-up note of a re-activated connection, once its reads have all ended (ReactivationCatchUpNotice): also
        // when two reads ended at once or the last one failed. A note is never worth failing the pass for.
        try
        {
            await ReactivationCatchUpNotice.SweepAsync(db, now, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            log.LogWarning(exception, "Re-activation catch-up notes could not be swept; the next pass tries again");
        }
        // Stok ve Fiyat Kontrolü: due schedules start their runs, ineligible runs pause, a stranded chain gets its next round. It
        // does not depend on the reconciliation policies (FullStockReconcileRuns.SweepAsync).
        try
        {
            added += await FullStockReconcileRuns.SweepAsync(db, configuration, now, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            log.LogWarning(exception, "Full stock reconciliation runs could not be swept; the next pass tries again");
            db.ChangeTracker.Clear();
        }
        // Jobs and policy timestamps of this pass are saved together below; nothing tracked by the
        // passes above may ride along.
        db.ChangeTracker.Clear();
        return added;
    }

    private async Task<List<(ConnectionSyncPolicy Policy, PlatformConnection Connection)>> SchedulablePoliciesAsync(CancellationToken cancellationToken)
    {
        // The stock retry row is read also while it is off: it runs while one of the retired stock rows is on (StockRetryEnabled).
        var loadedPolicies = await (from policy in db.ConnectionSyncPolicies.AsNoTracking()
                                    join connection in db.PlatformConnections.AsNoTracking()
                                        on new { policy.TenantId, Id = policy.ConnectionId } equals new { connection.TenantId, connection.Id }
                                    where (policy.Enabled || policy.ResourceType == StockRetryPolicy) && policy.ResourceType != "PRODUCTS" && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")
                                        && (connection.PlatformCode == PlatformCodes.Trendyol || connection.PlatformCode == PlatformCodes.Shopify
                                            || connection.PlatformCode == PlatformCodes.Hepsiburada || connection.PlatformCode == PlatformCodes.N11
                                            || connection.PlatformCode == PlatformCodes.Pazarama || connection.PlatformCode == PlatformCodes.PttAvm)
                                    select new { Policy = policy, Connection = connection }).ToListAsync(cancellationToken);
        var retiredStockOn = loadedPolicies.Where(row => row.Policy.Enabled && IsRetiredStockPolicy(row.Policy.ResourceType)).Select(row => row.Connection.Id).ToHashSet();
        // The order and return reconciliation's short and daily rows that are on, per connection (RetiredMediumReconcileRuns).
        var reconcileOn = loadedPolicies
            .Where(row => row.Policy.Enabled && (row.Policy.ResourceType.EndsWith("_RECONCILE_SHORT", StringComparison.Ordinal) || row.Policy.ResourceType.EndsWith("_RECONCILE_DAILY", StringComparison.Ordinal)))
            .Select(row => (row.Connection.Id, row.Policy.ResourceType)).ToHashSet();
        var policies = loadedPolicies
            .Where(row => !IsRetiredStockPolicy(row.Policy.ResourceType)
                && (!IsRetiredMediumReconcilePolicy(row.Policy.ResourceType) || RetiredMediumReconcileRuns(
                    reconcileOn.Contains((row.Connection.Id, row.Policy.ResourceType.Replace("_MEDIUM", "_SHORT", StringComparison.Ordinal))),
                    reconcileOn.Contains((row.Connection.Id, row.Policy.ResourceType.Replace("_MEDIUM", "_DAILY", StringComparison.Ordinal)))))
                && (row.Policy.ResourceType != StockRetryPolicy || StockRetryEnabled(row.Policy.Enabled, row.Policy.UserDefined, retiredStockOn.Contains(row.Connection.Id))))
            .Where(row => row.Connection.PlatformCode == PlatformCodes.Trendyol || row.Connection.PlatformCode == PlatformCodes.Shopify
                && (IsShopifyReadPolicy(row.Policy.ResourceType) || IsStockReconcilePolicy(row.Policy.ResourceType))
                || row.Connection.PlatformCode == PlatformCodes.Hepsiburada && SupportsHepsiburadaScheduledPolicy(row.Policy.ResourceType)
                || row.Connection.PlatformCode == PlatformCodes.N11 && SupportsN11ScheduledPolicy(row.Policy.ResourceType)
                || row.Connection.PlatformCode == PlatformCodes.Pazarama && SupportsPazaramaScheduledPolicy(row.Policy.ResourceType)
                || row.Connection.PlatformCode == PlatformCodes.PttAvm && SupportsPttAvmScheduledPolicy(row.Policy.ResourceType))
            // Keep the hot order stream ahead of lifecycle and reconciliation
            // scans. The query has no guaranteed row order, so an incidental
            // database order could otherwise enqueue a long lifecycle scan
            // first and block fresh orders behind the shared orders lane.
            .OrderBy(row => ScheduledPolicyPriority(row.Policy.ResourceType))
            .ThenBy(row => row.Connection.Id)
            .Select(row => (row.Policy, row.Connection))
            .ToList();
        return policies;
    }

    private void LogPolicyFailure(Exception exception, ConnectionSyncPolicy policy, PlatformConnection connection) =>
        log.LogError(exception, "Scheduled policy {PolicyId} ({ResourceType}) of connection {ConnectionId} failed; it is skipped this pass and the other connections are scheduled",
        policy.Id, policy.ResourceType, connection.Id);

    private async Task<(List<DuePolicy> Due, int Failed)> DuePoliciesAsync(List<(ConnectionSyncPolicy Policy, PlatformConnection Connection)> policies, HashSet<Guid> bootstrapConnections,
        HashSet<Guid> openPriceStockConnections, SchedulerTimingSettings timing, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var failedPolicies = 0;
        var duePolicies = new List<DuePolicy>();
        foreach (var row in policies)
        {
            var (checkedRow, due) = await ScheduledPolicyIsolation.TryAsync(db, () =>
            {
                if (bootstrapConnections.Contains(row.Connection.Id)) return Task.FromResult<DuePolicy?>(null);
                if (IsStockReconcilePolicy(row.Policy.ResourceType) && !openPriceStockConnections.Contains(row.Connection.Id)) return Task.FromResult<DuePolicy?>(null);
                // A test store has no real money movements to read.
                if (row.Policy.ResourceType == "FINANCE" && !string.Equals(row.Connection.Environment, "PRODUCTION", StringComparison.OrdinalIgnoreCase)) return Task.FromResult<DuePolicy?>(null);
                var definition = Definition(row.Policy.ResourceType, row.Connection.Id, row.Connection.PlatformCode);
                if (definition is null) return Task.FromResult<DuePolicy?>(null);

                var interval = Math.Clamp(row.Policy.IntervalSeconds, 30, ScheduledOrderPollingCadencePolicy.MaximumIntervalSeconds);
                var isHotOrder = definition.Value.JobType is MarketplaceJobTypes.OrderSync or MarketplaceJobTypes.ShopifyOrderSync or MarketplaceJobTypes.HepsiburadaOrderSync or MarketplaceJobTypes.N11OrderSync or MarketplaceJobTypes.PazaramaOrderSync or MarketplaceJobTypes.PttAvmOrderSync;
                var jitterSeconds = StableJitterSeconds(row.Connection.Id, row.Policy.ResourceType, row.Policy.JitterSeconds);
                // The cheap due check first: a policy queued less than its (shortest possible) interval ago is skipped
                // before any of the lookups below. Daily policies run only inside their afternoon window.
                // The nightly link verification keeps its own window and catch-up (ListingVerificationPolicy); a run queued
                // within the last hour is not looked at again.
                var isListingVerify = row.Policy.ResourceType == ListingVerificationPolicy.ResourceType;
                if (isListingVerify && row.Policy.LastScheduledAt is { } verifyQueuedAt && now - verifyQueuedAt < ListingVerificationPolicy.RetrySpacing) return Task.FromResult<DuePolicy?>(null);
                // The daily reference read of a connection has its own slot (Worker:ReferenceReads:Spread): not looked at
                // again once queued since that slot.
                DateTimeOffset? referenceSlot = row.Policy.ResourceType == "REFERENCE_DATA" && timing.ReferenceSpread
                    ? ReferenceReadSchedulePolicy.LatestSlot(now, row.Connection.Id, timing.ReferenceWindowStart, timing.ReferenceWindowLength)
                    : null;
                var shortestInterval = row.Policy.ResourceType == "RETURNS" ? Math.Max(interval, ReturnCadencePolicy.BaseSeconds) : interval;
                if (referenceSlot is { } slot)
                {
                    if (row.Policy.LastScheduledAt is { } referenceQueuedAt && referenceQueuedAt >= slot) return Task.FromResult<DuePolicy?>(null);
                }
                else if (!isListingVerify
                    && !MayBeDue(row.Policy.LastScheduledAt,
                        ScheduledOrderPollingCadencePolicy.ForEnvironment(shortestInterval, row.Connection.Environment), jitterSeconds, now,
                        isHotOrder)) return Task.FromResult<DuePolicy?>(null);
                // Questions are rare; a connection without a new question for a while is asked less often. Healthy order
                // notifications make the order polls a slower safety net. Both thin out to the policy's idle interval and
                // only while its idle rule is on (SyncCadencePolicy, set in the panel).
                var idleKind = row.Policy.IdleBackoffEnabled ? SyncCadencePolicy.IdleKind(row.Connection.PlatformCode, row.Policy.ResourceType) : null;
                return Task.FromResult<DuePolicy?>(new DuePolicy(row.Policy, row.Connection, definition.Value, interval, isHotOrder, jitterSeconds, isListingVerify, idleKind, referenceSlot));
            }, exception => LogPolicyFailure(exception, row.Policy, row.Connection));
            if (!checkedRow) failedPolicies++;
            else if (due is not null) duePolicies.Add(due);
        }
        return (duePolicies, failedPolicies);
    }

    private async Task<(List<PlannedPolicy> Planned, int Failed)> PlannedPoliciesAsync(List<DuePolicy> duePolicies, SchedulerTimingSettings timing, DateTimeOffset now, CancellationToken cancellationToken)
    {
        HashSet<Guid>? webhookHealthy = null;
        var activeJobTypesByConnection = new Dictionary<Guid, List<string>>();
        var failedPolicies = 0;
        // The batched reads: the latest question of the connections whose question read thins out while quiet, and for
        // the connections whose return read thins out, the latest return and whether one is open (the open-return scans
        // ask the same).
        var lastQuestionAt = await LatestQuestionAtAsync(duePolicies.Where(due => due.IdleKind == SyncCadencePolicy.IdleQuiet), cancellationToken);
        var returnPolicies = duePolicies.Where(due => due.IdleKind == SyncCadencePolicy.IdleReturns).ToList();
        var lastNewReturnAt = await LatestReturnAtAsync(returnPolicies, cancellationToken);
        var openReturnConnections = await OpenReturnClaimConnectionsAsync(returnPolicies.Concat(duePolicies.Where(due => due.Policy.ResourceType == "RETURN_LIFECYCLE")), cancellationToken);
        // Queue phase 1A: the connections whose marketplace is failing right now (no new background poll for them) and the
        // tenants already running a reference read (one at a time per tenant).
        HashSet<Guid> failingConnections = [];
        HashSet<(Guid ConnectionId, string LockGroup)> backedOffGroups = [];
        if (timing.HoldPollsWhileFailing) (failingConnections, backedOffGroups) = await FailingConnectionsAsync(duePolicies, now, cancellationToken);
        HashSet<Guid> referenceBusyTenants = timing.ReferenceOneAtATime && duePolicies.Any(due => due.Policy.ResourceType == "REFERENCE_DATA")
            ? await ReferenceBusyTenantsAsync(cancellationToken)
            : [];
        var plannedPolicies = new List<PlannedPolicy>();
        foreach (var due in duePolicies)
        {
            var row = due;
            var (checkedRow, planned) = await ScheduledPolicyIsolation.TryAsync(db, async () =>
            {
                var definition = row.Definition;
                var isHotOrder = row.IsHotOrder;
                var jitterSeconds = row.JitterSeconds;
                var idleKind = row.IdleKind;
                // Returns are read every ten minutes at most and thin out while none is open, none came for a day or a week,
                // or Hepsiburada's notifications bring them (ReturnCadencePolicy, through the same idle rule).
                var isReturns = idleKind == SyncCadencePolicy.IdleReturns;
                var healthy = (idleKind == SyncCadencePolicy.IdleWebhook || isReturns && ReturnCadencePolicy.NotificationsCarryClaims(row.Connection.PlatformCode))
                    && (webhookHealthy ??= await HealthyWebhookConnectionsAsync(now, cancellationToken)).Contains(row.Connection.Id);
                var hasOpenReturns = !isReturns || openReturnConnections.Contains(row.Connection.Id);
                var interval = SyncCadencePolicy.EffectiveSeconds(row.Connection.PlatformCode, row.Policy.ResourceType, row.Connection.Environment, row.Interval, idleKind is not null, row.Policy.IdleIntervalSeconds, healthy,
                    idleKind == SyncCadencePolicy.IdleQuiet ? lastQuestionAt.GetValueOrDefault(row.Connection.Id) : null, now, hasOpenReturns,
                    isReturns ? lastNewReturnAt.GetValueOrDefault(row.Connection.Id) : null);
                // Different scheduled job types can share one provider execution
                // lane (for example order sync and order reconciliation). Checking
                // the execution group keeps the queue coalesced before it reaches
                // the worker's advisory lock. The queued job types are read once per connection: jobs this pass
                // adds are not saved yet, the reservations in step 3 cover them.
                // The owner's own click (InlineJobKeys) is no queued run of the flow: it neither holds the scheduler back nor stands for it.
                if (!activeJobTypesByConnection.TryGetValue(row.Connection.Id, out var activeJobTypes))
                {
                    activeJobTypes = (await db.IntegrationJobs.AsNoTracking().ExcludingInlineRuns()
                        .Where(x => x.TenantId == row.Policy.TenantId && x.ConnectionId == row.Connection.Id
                            && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled))
                        .Select(x => new { x.JobType, x.Status })
                        .Distinct()
                        .ToListAsync(cancellationToken))
                        .Where(x => HoldsQueueLane(x.JobType, x.Status))
                        .Select(x => x.JobType)
                        .Distinct(StringComparer.Ordinal)
                        .ToList();
                    activeJobTypesByConnection[row.Connection.Id] = activeJobTypes;
                }
                var executionGroup = MarketplaceSyncExecutionLock.GroupFor(definition.JobType);
                // A connection whose marketplace is failing gets no new background poll; it stays due and is queued on the
                // first pass after the failing job's retries end (Worker:HoldPollsWhileFailing:Enabled).
                if (timing.HoldPollsWhileFailing
                    && FailingConnectionPollPolicy.Holds(JobTypeRegistry.IsOrderReadSync(definition.JobType), IsWriteFlow(definition.JobType, row.Policy.ResourceType))
                    && (failingConnections.Contains(row.Connection.Id) || backedOffGroups.Contains((row.Connection.Id, executionGroup)))) return null;
                var isReference = row.Policy.ResourceType == "REFERENCE_DATA";
                // One scheduled reference read per tenant at a time (Worker:ReferenceReads:OneAtATime).
                if (isReference && timing.ReferenceOneAtATime && referenceBusyTenants.Contains(row.Policy.TenantId)) return null;
                var active = activeJobTypes.Any(jobType => MarketplaceSyncExecutionLock.GroupFor(jobType) == executionGroup);
                var hotOrderAlreadyQueued = activeJobTypes.Contains(MarketplaceJobTypes.OrderSync, StringComparer.Ordinal)
                    || activeJobTypes.Contains(MarketplaceJobTypes.ShopifyOrderSync, StringComparer.Ordinal)
                    || activeJobTypes.Contains(MarketplaceJobTypes.HepsiburadaOrderSync, StringComparer.Ordinal)
                    || activeJobTypes.Contains(MarketplaceJobTypes.N11OrderSync, StringComparer.Ordinal)
                    || activeJobTypes.Contains(MarketplaceJobTypes.PazaramaOrderSync, StringComparer.Ordinal)
                    || activeJobTypes.Contains(MarketplaceJobTypes.PttAvmOrderSync, StringComparer.Ordinal);
                var isOrderLifecycle = definition.JobType is MarketplaceJobTypes.OrderStatusSync or MarketplaceJobTypes.ShopifyOrderStatusSync or MarketplaceJobTypes.HepsiburadaOrderStatusSync or MarketplaceJobTypes.PazaramaOrderStatusSync or MarketplaceJobTypes.PttAvmOrderStatusSync;
                var lifecycleAlreadyQueued = activeJobTypes.Contains(MarketplaceJobTypes.OrderStatusSync, StringComparer.Ordinal)
                    || activeJobTypes.Contains(MarketplaceJobTypes.ShopifyOrderStatusSync, StringComparer.Ordinal)
                    || activeJobTypes.Contains(MarketplaceJobTypes.HepsiburadaOrderStatusSync, StringComparer.Ordinal)
                    || activeJobTypes.Contains(MarketplaceJobTypes.PazaramaOrderStatusSync, StringComparer.Ordinal)
                    || activeJobTypes.Contains(MarketplaceJobTypes.PttAvmOrderStatusSync, StringComparer.Ordinal);
                var activeOrderLane = activeJobTypes.Any(jobType => MarketplaceSyncExecutionLock.GroupFor(jobType) == "orders");
                var canQueueHotOrderBehindOrderLane = isHotOrder && activeOrderLane && !hotOrderAlreadyQueued;
                var canQueueLifecycleBehindOrderLane = isOrderLifecycle && activeOrderLane && !lifecycleAlreadyQueued;
                // Whether a background order job may wait behind the order lane, before this pass's own reservations
                // (step 3 adds those).
                var orderBackgroundMayQueue = IsOrderBackgroundJob(definition.JobType) && activeOrderLane && !activeJobTypes.Any(IsOrderBackgroundJob);
                // A lane already held by a queued job of the connection: nothing more to decide here.
                if (active && !canQueueHotOrderBehindOrderLane && !canQueueLifecycleBehindOrderLane && !orderBackgroundMayQueue) return null;
                // The policy remembers when its job was last queued; only a policy that has not queued since the
                // column was added looks the time up in the job table.
                // A reference read queued one list at a time goes by the policy's own mark only: its first list is a job of the
                // same key series, which the job-table look-up would take for the whole read having been queued.
                var latest = isReference && timing.ReferenceOneAtATime ? row.Policy.LastScheduledAt : row.Policy.LastScheduledAt ?? await db.IntegrationJobs.AsNoTracking()
                    .Where(x => x.TenantId == row.Policy.TenantId && x.ConnectionId == row.Connection.Id && x.JobType == definition.JobType && x.JobDedupKey.StartsWith(definition.DedupPrefix))
                    .OrderByDescending(x => x.CreatedAt).Select(x => (DateTimeOffset?)x.CreatedAt).FirstOrDefaultAsync(cancellationToken);
                if (row.IsListingVerify)
                {
                    var completedAt = await ListingVerifyCompletedAtAsync(row.Policy.TenantId, row.Connection.Id, cancellationToken);
                    if (!ListingVerificationPolicy.IsDue(now, completedAt, latest, jitterSeconds)) return null;
                    var (queuedRuns, blocked) = await ListingVerifyCycleAttemptsAsync(row.Policy.TenantId, row.Connection.Id, ListingVerificationPolicy.CycleStart(now), cancellationToken);
                    if (!ListingVerificationPolicy.MayQueueAgain(queuedRuns, blocked)) return null;
                }
                else if (row.ReferenceSlot is { } referenceSlot ? !ReferenceReadSchedulePolicy.IsDue(latest, referenceSlot, interval, now) : !isHotOrder && !IsDue(latest, interval, jitterSeconds, now)) return null;
                // An open-return scan with no open claim to follow has nothing to do and is not queued (a local check).
                if (row.Policy.ResourceType == "RETURN_LIFECYCLE" && !openReturnConnections.Contains(row.Connection.Id)) return null;
                // Likewise an order status scan with no open package to follow (live 10 Nov 2026: Pazarama's ran 27 times an hour
                // with none open). A new order read opens one again; the scan is queued on the next pass after that.
                if (LifecycleFollowsOpenPackagesOnly(definition.JobType)
                    && !await OpenPackagesExistAsync(db, row.Policy.TenantId, row.Connection.Id, cancellationToken)) return null;
                // A hot order read of a connection without any order yet runs at once, whatever its interval.
                if (isHotOrder && !IsDue(latest, interval, jitterSeconds, now)
                    && await db.Orders.AsNoTracking().AnyAsync(x => x.TenantId == row.Policy.TenantId && x.ConnectionId == row.Connection.Id, cancellationToken)) return null;

                // A verification run that did not complete is queued again within the same day, so its key changes hourly.
                // A reference read with its own slot keys its jobs by the slot: one job per list and slot.
                var bucket = row.ReferenceSlot is { } slotOfBucket ? ReferenceReadSchedulePolicy.Bucket(slotOfBucket) : now.ToUnixTimeSeconds() / (row.IsListingVerify ? 3600 : interval);
                var jobs = new List<(string Dedup, string PayloadJson)>();
                if (isReference)
                {
                    // The daily reference read refreshes the category tree and, where the marketplace keeps a brand list,
                    // the brand list; a list fetched within the day (by hand or at activation) is not read again.
                    var resources = ScheduledReferenceResources(row.Connection.PlatformCode);
                    var fetched = await db.ReferenceSnapshots.AsNoTracking()
                        .Where(x => x.TenantId == row.Policy.TenantId && x.ConnectionId == row.Connection.Id && resources.Contains(x.ResourceType) && x.ScopeExternalId == "" && x.IsCurrent)
                        .GroupBy(x => x.ResourceType)
                        .Select(group => new { ResourceType = group.Key, FetchedAt = group.Max(x => x.FetchedAt) })
                        .ToDictionaryAsync(x => x.ResourceType, x => x.FetchedAt, cancellationToken);
                    var stale = row.ReferenceSlot is { } staleSlot
                        ? ReferenceReadSchedulePolicy.StaleResources(resources, fetched, staleSlot, interval)
                        : StaleReferenceResources(resources, fetched, interval, jitterSeconds, now);
                    foreach (var resource in stale)
                        jobs.Add(resource == "CATEGORIES"
                            ? ($"{definition.DedupPrefix}:{bucket}", definition.PayloadJson)
                            : ($"{definition.DedupPrefix}:{resource.ToLowerInvariant()}:{bucket}", JsonSerializer.Serialize(new { connectionId = row.Connection.Id, resourceType = resource, parentExternalId = (string?)null })));
                }
                else jobs.Add(($"{definition.DedupPrefix}:{bucket}", definition.PayloadJson));
                return new PlannedPolicy(row.Policy, row.Connection, definition.JobType, $"{row.Policy.TenantId:N}:{row.Connection.Id:N}:{executionGroup}",
                    active, canQueueHotOrderBehindOrderLane || canQueueLifecycleBehindOrderLane, orderBackgroundMayQueue, jobs, isReference && timing.ReferenceOneAtATime);
            }, exception => LogPolicyFailure(exception, row.Policy, row.Connection));
            if (!checkedRow) failedPolicies++;
            else if (planned is not null) plannedPolicies.Add(planned);
        }
        return (plannedPolicies, failedPolicies);
    }

    private async Task<int> QueuePlannedAsync(List<PlannedPolicy> plannedPolicies, List<Guid> scheduledPolicyIds, bool atStartup, SchedulerTimingSettings timing, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var added = 0;
        var reservedExecutionGroups = new HashSet<string>(StringComparer.Ordinal);
        var backgroundOrderReservations = new HashSet<Guid>();
        // One read for every key the planned jobs would take (any status: a key in use is the job, ReuseAnyWithKey).
        var takenKeys = await TakenDedupKeysAsync(plannedPolicies.SelectMany(planned => planned.Jobs.Select(job => (planned.Policy.TenantId, planned.JobType, job.Dedup))), cancellationToken);
        var reservedReferenceTenants = new HashSet<Guid>();
        foreach (var planned in plannedPolicies)
        {
            // The jobs added during this pass are not visible to the AsNoTracking
            // queries until SaveChangesAsync. Reserve the provider lane in memory
            // as well, otherwise multiple order policies can be queued together.
            // A lifecycle scan is the exception: one pending lifecycle job may
            // wait behind the hot order stream, otherwise a continuously busy
            // stream can starve status refreshes forever.
            var canQueueOrderBackgroundBehindOrderLane = planned.OrderBackgroundMayQueue && !backgroundOrderReservations.Contains(planned.Connection.Id);
            var mayQueueBehindOrderLane = planned.MayQueueBehindOrderLane || canQueueOrderBackgroundBehindOrderLane;
            if ((planned.Active || reservedExecutionGroups.Contains(planned.ReservationKey)) && !mayQueueBehindOrderLane) continue;
            if (planned.OneAtATime)
            {
                // Queue phase 1A, item 1: the category tree and the brand list of a connection were queued in the same second and
                // the second waited for the first in the "references" lock group (live 25 Nov 2026: 362 s). Now one list is
                // queued (the category tree first, it takes seconds), the next on the first pass after it ended, and only one
                // per tenant at a time. The policy is marked as scheduled once nothing is left to queue for this slot.
                if (reservedReferenceTenants.Contains(planned.Policy.TenantId)) continue;
                var open = planned.Jobs.Where(job => !takenKeys.Contains((planned.Policy.TenantId, planned.JobType, job.Dedup))).ToList();
                if (open.Count > 0)
                {
                    JobEnqueuer.Add(db,
                        NewJobRequest(planned.Policy.TenantId, planned.Connection.Id, planned.JobType, open[0].Dedup, open[0].PayloadJson,
                            StartAt(now, atStartup, timing, planned.Connection.Id, planned.JobType), $"scheduler-{Guid.NewGuid():N}"));
                    added++;
                    reservedReferenceTenants.Add(planned.Policy.TenantId);
                    reservedExecutionGroups.Add(planned.ReservationKey);
                }
                if (open.Count <= 1) scheduledPolicyIds.Add(planned.Policy.Id);
                continue;
            }
            var queuedCount = 0;
            foreach (var (dedup, payloadJson) in planned.Jobs)
            {
                if (takenKeys.Contains((planned.Policy.TenantId, planned.JobType, dedup))) continue;
                JobEnqueuer.Add(db, NewJobRequest(planned.Policy.TenantId, planned.Connection.Id, planned.JobType, dedup, payloadJson, StartAt(now, atStartup, timing, planned.Connection.Id, planned.JobType), $"scheduler-{Guid.NewGuid():N}"));
                queuedCount++;
            }
            if (queuedCount == 0) continue;
            reservedExecutionGroups.Add(planned.ReservationKey);
            if (canQueueOrderBackgroundBehindOrderLane) backgroundOrderReservations.Add(planned.Connection.Id);
            scheduledPolicyIds.Add(planned.Policy.Id);
            added += queuedCount;
        }
        return added;
    }

    // Whether a queued job keeps a scheduled job of its lock group out of the queue. A product approval check that only
    // waits for its next try (they poll for up to eight days) does not: otherwise the nightly link verification, which
    // shares the "products" lane, is never queued while any approval is pending. The lease still runs one job of a lane
    // per connection at a time (JobLeaseService), so the two never run together.
    internal static bool HoldsQueueLane(string jobType, JobStatus status) =>
        !(status == JobStatus.RetryScheduled && jobType == MarketplaceJobTypes.ProductApprovalReconcile);

    // The cheap part of the due check, made before any lookup: the policy's own LastScheduledAt against the
    // shortest interval it can have this pass (question and webhook cadences only stretch it). A hot order
    // read is never skipped here because a connection without orders reads at once.
    internal static bool MayBeDue(DateTimeOffset? lastScheduledAt, int minimumIntervalSeconds, int jitterSeconds, DateTimeOffset now, bool isHotOrder) =>
        isHotOrder || IsDue(lastScheduledAt, minimumIntervalSeconds, jitterSeconds, now);

    // A daily (or longer) policy runs inside its Istanbul afternoon window (DailyScheduleWindowPolicy); every
    // other policy once its interval and jitter have passed since its last job.
    internal static bool IsDue(DateTimeOffset? latest, int intervalSeconds, int jitterSeconds, DateTimeOffset now) =>
        DailyScheduleWindowPolicy.Applies(intervalSeconds)
            ? DailyScheduleWindowPolicy.IsDue(now, latest, intervalSeconds, jitterSeconds)
            : latest is not { } last || last.AddSeconds(intervalSeconds + jitterSeconds) <= now;

    // When the connection's last verification run that settles the day completed (its state cursor; a short scan does
    // not), null before the first.
    internal async Task<DateTimeOffset?> ListingVerifyCompletedAtAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        var state = await db.SyncCursors.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == ListingVerificationPolicy.StateCursorResource)
            .Select(x => x.OpaqueCursor)
            .FirstOrDefaultAsync(cancellationToken);
        return ListingVerificationState.Parse(state).DayCompletedAt;
    }

    // The verification runs queued for the connection in this cycle, and whether one of them ended blocked (a
    // connection the verification refuses, which another run would only refuse again).
    internal async Task<(int Queued, bool Blocked)> ListingVerifyCycleAttemptsAsync(Guid tenantId, Guid connectionId, DateTimeOffset cycleStart, CancellationToken cancellationToken)
    {
        var since = cycleStart.ToUniversalTime();
        var runs = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.JobType == MarketplaceJobTypes.ListingVerify && x.CreatedAt >= since)
            .Select(x => x.Status)
            .ToListAsync(cancellationToken);
        return (runs.Count, runs.Contains(JobStatus.Blocked));
    }

    internal Task<bool> ConnectionsWithoutPoliciesExistAsync(CancellationToken cancellationToken) =>
        db.PlatformConnections.AsNoTracking().AnyAsync(connection => (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")
            && (connection.PlatformCode == PlatformCodes.Trendyol || connection.PlatformCode == PlatformCodes.Shopify || connection.PlatformCode == PlatformCodes.Hepsiburada
                || connection.PlatformCode == PlatformCodes.N11 || connection.PlatformCode == PlatformCodes.Pazarama || connection.PlatformCode == PlatformCodes.PttAvm)
            && !db.ConnectionSyncPolicies.Any(policy => policy.TenantId == connection.TenantId && policy.ConnectionId == connection.Id && policy.ResourceType == "ORDERS"), cancellationToken);

    internal async Task<HashSet<Guid>> HealthyWebhookConnectionsAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var subscriptions = await db.WebhookSubscriptions.AsNoTracking()
            .Where(x => x.Status == "ACTIVE" && x.ExternalSubscriptionId != null)
            .Select(x => new { x.TenantId, x.ConnectionId, x.LastReceivedAt, x.VerifiedAt })
            .ToListAsync(cancellationToken);
        var healthy = new HashSet<Guid>();
        foreach (var subscription in subscriptions)
        {
            var health = await db.SyncCursors.AsNoTracking()
                .Where(x => x.TenantId == subscription.TenantId && x.ConnectionId == subscription.ConnectionId && x.ResourceType == WebhookPollingPolicy.HealthCursorResource)
                .Select(x => x.OpaqueCursor)
                .FirstOrDefaultAsync(cancellationToken);
            if (WebhookPollingPolicy.IsHealthy(subscription.LastReceivedAt, subscription.VerifiedAt, WebhookGaps(health), now,
                    await UnnotifiedOrderAsync(db, subscription.TenantId, subscription.ConnectionId, subscription.LastReceivedAt ?? subscription.VerifiedAt, now, cancellationToken)))
                healthy.Add(subscription.ConnectionId);
        }
        return healthy;
    }

    // The scheduler's notification health rule for one connection, so the panel judges a stretched poll by
    // the cadence it actually runs at.
    internal static async Task<bool> WebhookHealthyAsync(AppDbContext db, Guid tenantId, Guid connectionId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var subscriptions = await db.WebhookSubscriptions.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Status == "ACTIVE" && x.ExternalSubscriptionId != null)
            .Select(x => new { x.LastReceivedAt, x.VerifiedAt })
            .ToListAsync(cancellationToken);
        if (subscriptions.Count == 0) return false;
        var health = await db.SyncCursors.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == WebhookPollingPolicy.HealthCursorResource)
            .Select(x => x.OpaqueCursor)
            .FirstOrDefaultAsync(cancellationToken);
        foreach (var subscription in subscriptions)
            if (WebhookPollingPolicy.IsHealthy(subscription.LastReceivedAt, subscription.VerifiedAt, WebhookGaps(health), now,
                    await UnnotifiedOrderAsync(db, tenantId, connectionId, subscription.LastReceivedAt ?? subscription.VerifiedAt, now, cancellationToken)))
                return true;
        return false;
    }

    // Whether the panel holds an order of the connection that no notification followed (UnnotifiedOrderWindow).
    internal static Task<bool> UnnotifiedOrderAsync(AppDbContext db, Guid tenantId, Guid connectionId, DateTimeOffset? lastSign, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (lastSign is null) return Task.FromResult(false);
        var (after, before) = WebhookPollingPolicy.UnnotifiedOrderWindow(lastSign.Value, now);
        if (after >= before) return Task.FromResult(false);
        return db.Orders.AsNoTracking().AnyAsync(order => order.TenantId == tenantId && order.ConnectionId == connectionId && order.CreatedAt > after && order.CreatedAt <= before, cancellationToken);
    }

    // Whether the connection has a claim the open-return scan follows (MarketplaceJobProcessor.ReturnLifecycleCandidates).
    internal static Task<bool> OpenReturnClaimsExistAsync(AppDbContext db, Guid tenantId, Guid connectionId, string? platformCode, CancellationToken cancellationToken) =>
        ReturnReadService.ReturnLifecycleCandidates(db.ReturnClaims.AsNoTracking(), tenantId, connectionId, platformCode).AnyAsync(cancellationToken);

    // A policy that passed the checks made from its row alone (step 1 of EnqueueDueAsync).
    private sealed record DuePolicy(ConnectionSyncPolicy Policy, PlatformConnection Connection, (string JobType, string DedupPrefix, string PayloadJson) Definition,
        int Interval, bool IsHotOrder, int JitterSeconds, bool IsListingVerify, string? IdleKind, DateTimeOffset? ReferenceSlot);

    // A policy that is due, with the keys of the jobs it would queue and what its lane reservation depends on (step 3).
    // OneAtATime: a reference read whose lists are queued one after the other (Worker:ReferenceReads:OneAtATime).
    private sealed record PlannedPolicy(ConnectionSyncPolicy Policy, PlatformConnection Connection, string JobType, string ReservationKey,
        bool Active, bool MayQueueBehindOrderLane, bool OrderBackgroundMayQueue, IReadOnlyList<(string Dedup, string PayloadJson)> Jobs, bool OneAtATime);

    // When a scheduled job becomes runnable: now, except a background read queued by the worker's startup pass, which is
    // spread over the next minutes (StartupSpreadPolicy).
    internal static DateTimeOffset StartAt(DateTimeOffset now, bool atStartup, SchedulerTimingSettings timing, Guid? connectionId, string jobType) =>
        atStartup && timing.StartupSpread
            && StartupSpreadPolicy.Spreads(jobType, Priority(jobType), timing.HotPriorityCeiling, JobTypeRegistry.IsOrderReadSync(jobType), JobTypeRegistry.WritingJobTypes.Contains(jobType))
            ? now + StartupSpreadPolicy.Delay(connectionId, jobType, timing.StartupSpreadSeconds)
            : now;

    // A flow that writes to the marketplace (or the stock reconcile that prepares the writes): never held by the scheduler.
    private static bool IsWriteFlow(string jobType, string resourceType) =>
        JobTypeRegistry.WritingJobTypes.Contains(jobType) || IsStockReconcilePolicy(resourceType) || MarketplaceExternalWritePolicies.IsPolicy(resourceType);

    // The connections of the due policies with a job waiting for its next try after a marketplace-side error, and the
    // connection + lock group pairs in a quota backoff now (FailingConnectionPollPolicy).
    private async Task<(HashSet<Guid> Failing, HashSet<(Guid ConnectionId, string LockGroup)> BackedOff)> FailingConnectionsAsync(IReadOnlyCollection<DuePolicy> duePolicies, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var failing = new HashSet<Guid>();
        var backedOff = new HashSet<(Guid, string)>();
        var connectionIds = duePolicies.Select(due => due.Connection.Id).Distinct().ToArray();
        if (connectionIds.Length == 0) return (failing, backedOff);
        // Only the connection's scheduled reads count (the scheduler's "scheduled:" key and a read job type, never a write, a
        // user's request, an invoice or price/stock job): an outage holds every background poll, a quota refusal its lock group.
        var retrying = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.Status == JobStatus.RetryScheduled && x.ConnectionId != null && connectionIds.Contains(x.ConnectionId.Value)
                && x.JobDedupKey.StartsWith(ScheduledReadSupersession.ScheduledPrefix) && x.TriggerType != "user")
            .Select(x => new { ConnectionId = x.ConnectionId!.Value, x.JobType, x.JobDedupKey, x.LastErrorCode })
            .ToListAsync(cancellationToken);
        foreach (var job in retrying.Where(x => ScheduledReadSupersession.IsScheduledRead(x.JobType, x.JobDedupKey)))
        {
            if (FailingConnectionPollPolicy.IsMarketplaceOutage(job.LastErrorCode)) failing.Add(job.ConnectionId);
            else if (FailingConnectionPollPolicy.IsQuotaRefusal(job.LastErrorCode)) backedOff.Add((job.ConnectionId, MarketplaceSyncExecutionLock.GroupFor(job.JobType)));
        }
        var utcNow = now.ToUniversalTime();
        var backoffs = await db.Database.SqlQuery<BackoffRow>($"""SELECT "ConnectionId", "LockGroup" FROM integration.connection_backoffs WHERE "Until" > {utcNow}""").ToListAsync(cancellationToken);
        backedOff.UnionWith(backoffs.Select(x => (x.ConnectionId, x.LockGroup)));
        return (failing, backedOff);
    }

    private sealed record BackoffRow(Guid ConnectionId, string LockGroup);

    // The tenants with a reference read queued or running (any trigger: a mapping's read, a backfill, a scheduled one).
    private async Task<HashSet<Guid>> ReferenceBusyTenantsAsync(CancellationToken cancellationToken) =>
        (await db.IntegrationJobs.AsNoTracking()
            .Where(x => ReferenceJobTypes.Contains(x.JobType) && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled))
            .Select(x => x.TenantId)
            .Distinct()
            .ToListAsync(cancellationToken)).ToHashSet();

    private static readonly string[] ReferenceJobTypes =
        [MarketplaceJobTypes.ReferenceSync, MarketplaceJobTypes.HepsiburadaReferenceSync, MarketplaceJobTypes.N11ReferenceSync, MarketplaceJobTypes.PazaramaReferenceSync, MarketplaceJobTypes.PttAvmReferenceSync];

    // How many connections one batched read covers.
    private const int BatchedReadSize = 100;

    // The latest question of each connection: the MaxAsync the loop ran per policy, as one correlated MAX per connection
    // in one query (an aggregate needs no ordering; PostgreSQL answers each from the connection's index). A question
    // without a creation time is ignored, as Max ignored it.
    private async Task<Dictionary<Guid, DateTimeOffset>> LatestQuestionAtAsync(IEnumerable<DuePolicy> policies, CancellationToken cancellationToken)
    {
        var latest = new Dictionary<Guid, DateTimeOffset>();
        foreach (var batch in policies.Select(due => due.Connection.Id).Distinct().Chunk(BatchedReadSize))
        {
            var rows = await db.PlatformConnections.AsNoTracking().Where(connection => batch.Contains(connection.Id))
                .Select(connection => new
                {
                    connection.Id,
                    At = db.MarketplaceQuestions.Where(x => x.TenantId == connection.TenantId && x.ConnectionId == connection.Id).Max(x => (DateTimeOffset?)x.CreatedAt)
                })
                .ToListAsync(cancellationToken);
            foreach (var row in rows)
                if (row.At is { } at) latest[row.Id] = at;
        }
        return latest;
    }

    // The latest return of each connection, read the same way.
    private async Task<Dictionary<Guid, DateTimeOffset>> LatestReturnAtAsync(IEnumerable<DuePolicy> policies, CancellationToken cancellationToken)
    {
        var latest = new Dictionary<Guid, DateTimeOffset>();
        foreach (var batch in policies.Select(due => due.Connection.Id).Distinct().Chunk(BatchedReadSize))
        {
            var rows = await db.PlatformConnections.AsNoTracking().Where(connection => batch.Contains(connection.Id))
                .Select(connection => new
                {
                    connection.Id,
                    At = db.ReturnClaims.Where(x => x.TenantId == connection.TenantId && x.ConnectionId == connection.Id).Max(x => (DateTimeOffset?)x.CreatedAt)
                })
                .ToListAsync(cancellationToken);
            foreach (var row in rows)
                if (row.At is { } at) latest[row.Id] = at;
        }
        return latest;
    }

    // The connections with an open return claim, by the open-return scan's own rule (ReturnLifecycleCandidates, as
    // OpenReturnClaimsExistAsync asks it per connection), one UNION ALL branch per connection. Only whether a connection has
    // one matters: each branch yields its connection at most once (Distinct), with no row limit (a Take without an ordering
    // was what EF warned about; harmless for an existence check, but a warning on every new query shape).
    private async Task<HashSet<Guid>> OpenReturnClaimConnectionsAsync(IEnumerable<DuePolicy> policies, CancellationToken cancellationToken)
    {
        var open = new HashSet<Guid>();
        foreach (var batch in policies.Select(due => (due.Policy.TenantId, due.Connection.Id, due.Connection.PlatformCode)).Distinct().Chunk(BatchedReadSize))
        {
            IQueryable<Guid>? union = null;
            foreach (var (tenantId, connectionId, platformCode) in batch)
            {
                var one = ReturnReadService.ReturnLifecycleCandidates(db.ReturnClaims.AsNoTracking(), tenantId, connectionId, platformCode).Select(x => x.ConnectionId).Distinct();
                union = union is null ? one : union.Concat(one);
            }
            open.UnionWith(await union!.ToListAsync(cancellationToken));
        }
        return open;
    }

    internal const int ProductMediaArchiveIntervalSeconds = 600;
    internal const int ProductMediaVerifyIntervalSeconds = 6 * 3600;
    // The archive bucket in which a tenant was last found with nothing due: the due check is then not read again on every
    // scheduler pass (every few seconds) but once per bucket. A picture added meanwhile waits at most one bucket.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, long> ProductMediaArchiveIdleBucket = new();

    // The picture archive (ProductMediaArchiveService), while ProductMediaArchive:Enabled is on: per tenant at most one archive
    // job per 10 minutes and only when a picture is due (no record yet, a retry whose time came, a damaged copy): the
    // periodic sweep reads the asset table itself, so a picture is picked up however it was created (marketplace import,
    // "add by URL", catalogue import) and none is missed. A verification every 6 hours once the tenant has archived pictures.
    // Never a second one of either while one of the tenant's archive jobs is still open (the two never run side by side).
    // The tenant filter is for tests.
    internal async Task<int> QueueProductMediaArchiveAsync(DateTimeOffset now, CancellationToken cancellationToken, Guid? onlyTenant = null)
    {
        if (!Files.ProductMediaArchiveOptions.From(configuration).Enabled) return 0;
        now = now.ToUniversalTime();
        var archiveBucket = now.ToUnixTimeSeconds() / ProductMediaArchiveIntervalSeconds;
        var verifyBucket = now.ToUnixTimeSeconds() / ProductMediaVerifyIntervalSeconds;
        var tenants = await db.Tenants.AsNoTracking()
            // A tenant whose linked pictures are all gone (a reset) but that still has archive records gets its verification,
            // which removes them; the API's hourly sweep removes them too, also while the archive is switched off.
            .Where(tenant => (onlyTenant == null || tenant.Id == onlyTenant)
                && (db.FileAssets.Any(asset => asset.TenantId == tenant.Id && asset.Classification == "PRODUCT_MEDIA_URL") || db.FileAssetArchives.Any(archive => archive.TenantId == tenant.Id)))
            .Select(tenant => tenant.Id)
            .ToListAsync(cancellationToken);
        if (tenants.Count == 0) return 0;
        var candidates = tenants.SelectMany(tenantId => new[]
        {
            (TenantId: tenantId, JobType: ProductMediaJobTypes.Archive, Dedup: $"scheduled:media-archive:{tenantId:N}:{archiveBucket}"),
            (TenantId: tenantId, JobType: ProductMediaJobTypes.Verify, Dedup: $"scheduled:media-archive-verify:{tenantId:N}:{verifyBucket}")
        }).Where(candidate => candidate.JobType != ProductMediaJobTypes.Archive
            || !ProductMediaArchiveIdleBucket.TryGetValue(candidate.TenantId, out var idle) || idle != archiveBucket).ToList();
        if (candidates.Count == 0) return 0;
        var taken = await TakenDedupKeysAsync(candidates, cancellationToken);
        candidates = candidates.Where(candidate => !taken.Contains(candidate)).ToList();
        if (candidates.Count == 0) return 0;
        var candidateTenants = candidates.Select(candidate => candidate.TenantId).Distinct().ToArray();
        var busy = (await db.IntegrationJobs.AsNoTracking()
            .Where(job => candidateTenants.Contains(job.TenantId) && (job.JobType == ProductMediaJobTypes.Archive || job.JobType == ProductMediaJobTypes.Verify)
                && (job.Status == JobStatus.Pending || job.Status == JobStatus.Leased || job.Status == JobStatus.RetryScheduled))
            .Select(job => job.TenantId).Distinct().ToListAsync(cancellationToken)).ToHashSet();
        var added = 0;
        foreach (var (tenantId, jobType, dedup) in candidates)
        {
            if (busy.Contains(tenantId)) continue;
            if (jobType == ProductMediaJobTypes.Archive)
            {
                if (!await Files.ProductMediaArchiveService.DueAssets(db, tenantId, now).AnyAsync(cancellationToken))
                {
                    ProductMediaArchiveIdleBucket[tenantId] = archiveBucket;
                    continue;
                }
            }
            else if (!await db.FileAssetArchives.AnyAsync(archive => archive.TenantId == tenantId, cancellationToken)) continue;
            JobEnqueuer.Add(db, NewJobRequest(tenantId, null, jobType, dedup, "{}", now, $"scheduler-{Guid.NewGuid():N}"));
            busy.Add(tenantId);
            added++;
        }
        return added;
    }

    // The (tenant, job type, key) triples already taken by a job in any status (JobDedupPolicy.ReuseAnyWithKey), read
    // for all the candidates of a pass at once.
    private async Task<HashSet<(Guid TenantId, string JobType, string Dedup)>> TakenDedupKeysAsync(IEnumerable<(Guid TenantId, string JobType, string Dedup)> candidates, CancellationToken cancellationToken)
    {
        var taken = new HashSet<(Guid, string, string)>();
        foreach (var batch in candidates.Distinct().Chunk(500))
        {
            var tenantIds = batch.Select(x => x.TenantId).Distinct().ToArray();
            var jobTypes = batch.Select(x => x.JobType).Distinct().ToArray();
            var keys = batch.Select(x => x.Dedup).Distinct().ToArray();
            var found = await db.IntegrationJobs.AsNoTracking()
                .Where(x => tenantIds.Contains(x.TenantId) && jobTypes.Contains(x.JobType) && keys.Contains(x.JobDedupKey))
                .Select(x => new { x.TenantId, x.JobType, x.JobDedupKey })
                .ToListAsync(cancellationToken);
            taken.UnionWith(found.Select(x => (x.TenantId, x.JobType, x.JobDedupKey)));
        }
        return taken;
    }


    // The order status scans that only follow open packages (Pazarama, PTT AVM, Shopify: MarketplaceJobProcessor.SyncOpenOrders
    // reads nothing else for them). Trendyol's scan also closes "0" placeholders by order number and Hepsiburada's reads
    // unpackaged orders and its cancellation lists, so those two are always queued.
    internal static bool LifecycleFollowsOpenPackagesOnly(string jobType) =>
        jobType is MarketplaceJobTypes.PazaramaOrderStatusSync or MarketplaceJobTypes.PttAvmOrderStatusSync or MarketplaceJobTypes.ShopifyOrderStatusSync;

    internal static Task<bool> OpenPackagesExistAsync(AppDbContext db, Guid tenantId, Guid connectionId, CancellationToken cancellationToken) =>
        OrderReadService.OpenPackages(db.ShipmentPackages.AsNoTracking(), tenantId, connectionId).AnyAsync(cancellationToken);

    // Missed orders are kept as {"missed":[...]}. The earlier bare list also counted orders the poll merely read
    // before their notification arrived, so it is not trusted and reads as no misses.
    internal static IReadOnlyList<DateTimeOffset> WebhookGaps(string? opaqueCursor)
    {
        if (string.IsNullOrWhiteSpace(opaqueCursor)) return [];
        try
        {
            using var document = JsonDocument.Parse(opaqueCursor);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("missed", out var missed)
                ? missed.Deserialize<DateTimeOffset[]>() ?? []
                : [];
        }
        catch (JsonException) { return []; }
    }

    internal static string WebhookGapsCursor(IEnumerable<DateTimeOffset> missed) => JsonSerializer.Serialize(new { missed });

    private async Task DisableProductAutomationAsync(CancellationToken cancellationToken)
    {
        var productPolicies = await (from policy in db.ConnectionSyncPolicies
                                     join connection in db.PlatformConnections
                                         on new { policy.TenantId, Id = policy.ConnectionId } equals new { connection.TenantId, connection.Id }
                                     where policy.ResourceType == "PRODUCTS" && policy.Enabled
                                         && (connection.PlatformCode == PlatformCodes.Trendyol || connection.PlatformCode == PlatformCodes.Shopify)
                                     select policy)
            .ToListAsync(cancellationToken);
        foreach (var policy in productPolicies)
        {
            policy.Enabled = false;
            policy.BumpVersion();
        }

        var scheduledProductJobs = await db.IntegrationJobs
            .Where(x => (x.JobType == MarketplaceJobTypes.ProductSync || x.JobType == MarketplaceJobTypes.ShopifyProductSync)
                && (x.JobDedupKey.StartsWith("scheduled:products:")
                    || x.JobDedupKey.StartsWith(MarketplaceJobTypes.ActivationBootstrapPrefix) && x.JobDedupKey.EndsWith(":products"))
                && x.ConnectionId != null
                && db.PlatformConnections.Any(connection => connection.TenantId == x.TenantId && connection.Id == x.ConnectionId
                    && (connection.PlatformCode == PlatformCodes.Trendyol || connection.PlatformCode == PlatformCodes.Shopify))
                && (x.Status == JobStatus.Pending || x.Status == JobStatus.RetryScheduled))
            .ToListAsync(cancellationToken);
        foreach (var job in scheduledProductJobs)
            JobStateMachine.Cancel(db, job, timeProvider.GetUtcNow(), code: null, summary: null, JobEvent.Publish);

        if (productPolicies.Count > 0 || scheduledProductJobs.Count > 0)
            await db.SaveChangesAsync(cancellationToken);
    }

    private async Task DisableExternalWriteAutomationAsync(CancellationToken cancellationToken)
    {
        var connections = await db.PlatformConnections
            .Where(x => x.PlatformCode == PlatformCodes.Trendyol || x.PlatformCode == PlatformCodes.Hepsiburada || x.PlatformCode == PlatformCodes.N11
                || x.PlatformCode == PlatformCodes.Pazarama || x.PlatformCode == PlatformCodes.PttAvm || x.PlatformCode == PlatformCodes.Shopify)
            .ToListAsync(cancellationToken);
        var blockedConnectionIds = connections
            .Where(x => !WritesEnabled(x.SettingsJson))
            .Select(x => new { x.TenantId, ConnectionId = x.Id })
            .ToList();
        if (blockedConnectionIds.Count == 0) return;

        var connectionSettingsChanged = false;
        foreach (var connection in connections.Where(x => !WritesEnabled(x.SettingsJson) && StoredWritesEnabled(x.SettingsJson)))
        {
            connection.SettingsJson = DisableStoredWrites(connection.SettingsJson);
            connection.BumpVersion();
            connectionSettingsChanged = true;
        }

        var connectionIds = blockedConnectionIds.Select(x => x.ConnectionId).ToArray();
        // A STAGE (SIT) Hepsiburada connection is no exception (owner decision, 10 Dec 2026): with its write switches
        // off, its product create/update jobs and its price/stock uploads are cancelled like a PRODUCTION connection's.
        var blockedHepsiburadaIds = connections
            .Where(x => x.PlatformCode == PlatformCodes.Hepsiburada && !WritesEnabled(x.SettingsJson))
            .Select(x => x.Id)
            .ToArray();
        var policies = await db.ConnectionSyncPolicies
            .Where(x => connectionIds.Contains(x.ConnectionId) && x.Enabled)
            .ToListAsync(cancellationToken);
        // The stock reconcile schedule is left on: it is queued only while the automatic writes are open (decision A).
        var disabledPolicies = policies.Where(x => MarketplaceExternalWritePolicies.IsPolicy(x.ResourceType)).ToList();
        foreach (var policy in disabledPolicies)
        {
            policy.Enabled = false;
            policy.BumpVersion();
        }

        var jobs = await db.IntegrationJobs
            .Where(x => connectionIds.Contains(x.ConnectionId!.Value)
                && (x.JobType == MarketplaceJobTypes.StockReconciliation
                    || x.JobType == MarketplaceJobTypes.PriceInventorySync
                    || x.JobType == MarketplaceJobTypes.StockProjectionDispatch
                    || blockedHepsiburadaIds.Contains(x.ConnectionId!.Value) && (x.JobType == MarketplaceJobTypes.ProductCreate || x.JobType == MarketplaceJobTypes.ProductUpdate))
                && (x.Status == JobStatus.Pending || x.Status == JobStatus.RetryScheduled))
            .ToListAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        foreach (var job in jobs)
            JobStateMachine.Cancel(db, job, now, code: null, summary: null, JobEvent.Publish);

        if (connectionSettingsChanged || disabledPolicies.Count > 0 || jobs.Count > 0)
            await db.SaveChangesAsync(cancellationToken);
    }

    // A draft connection whose last test failed on a passing fault (gateway block, quota, marketplace fault, timeout)
    // is tested again every quarter hour, so it verifies itself once the marketplace recovers. One whose credentials
    // were refused is tested again with a doubling pause (1, 2, 4, 8, 16 hours) for a day while its credential stays
    // unchanged; see ConnectionRetestPolicy.
    internal async Task<int> RetestTransientDraftsAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var drafts = await db.PlatformConnections.AsNoTracking()
            .Where(x => x.Status == "DRAFT" && x.LastTestedAt != null && x.LastErrorCode != null
                && (x.PlatformCode == PlatformCodes.Trendyol || x.PlatformCode == PlatformCodes.Shopify || x.PlatformCode == PlatformCodes.Hepsiburada
                    || x.PlatformCode == PlatformCodes.N11 || x.PlatformCode == PlatformCodes.Pazarama || x.PlatformCode == PlatformCodes.PttAvm)
                && db.PlatformCredentials.Any(credential => credential.ConnectionId == x.Id && credential.RevokedAt == null))
            .Select(x => new
            {
                x.TenantId,
                x.Id,
                x.PlatformCode,
                x.Status,
                x.LastTestedAt,
                x.LastErrorCode,
                x.LastErrorClass,
                CredentialSavedAt = db.PlatformCredentials.Where(credential => credential.ConnectionId == x.Id && credential.RevokedAt == null).Max(credential => (DateTimeOffset?)credential.CreatedAt)
            })
            .ToListAsync(cancellationToken);
        var added = 0;
        foreach (var draft in drafts)
        {
            if (!ConnectionRetestPolicy.ShouldRetest(draft.Status, draft.LastTestedAt, draft.LastErrorCode, draft.LastErrorClass, now, draft.CredentialSavedAt)) continue;
            var jobType = MarketplaceJobTypes.ForPlatform(draft.PlatformCode, MarketplaceJobTypes.ConnectionTest);
            var dedupPrefix = $"scheduled:connection-retest:{draft.Id:N}:";
            var pending = await db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == draft.TenantId && x.ConnectionId == draft.Id
                && x.JobDedupKey.StartsWith(dedupPrefix) && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled), cancellationToken);
            if (pending) continue;
            db.IntegrationJobs.Add(NewJob(draft.TenantId, draft.Id, jobType, $"{dedupPrefix}{now.ToUnixTimeSeconds()}", "{}", now, $"scheduler-retest-{Guid.NewGuid():N}"));
            added++;
        }
        if (added > 0) await db.SaveChangesAsync(cancellationToken);
        return added;
    }

    // An ACTIVE or VERIFIED connection that carries an error code (a sync read was refused, or its last test failed)
    // is tested again on its own: a quarter hour after the error, an hour later, then every six hours, with the same
    // test the panel queues; see ConnectionAutoRecoveryPolicy. A healthy connection (no error code) is never selected,
    // and a test already waiting for the connection (the seller's or an earlier retest) is not doubled. The job is
    // leased like any other, so it waits out the connection's quota or refusal backoff.
    internal async Task<int> RetestFailedOperationalConnectionsAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var failing = await db.PlatformConnections.AsNoTracking()
            .Where(x => (x.Status == "ACTIVE" || x.Status == "VERIFIED") && x.LastErrorCode != null && x.LastErrorCode != ""
                && (x.PlatformCode == PlatformCodes.Trendyol || x.PlatformCode == PlatformCodes.Shopify || x.PlatformCode == PlatformCodes.Hepsiburada
                    || x.PlatformCode == PlatformCodes.N11 || x.PlatformCode == PlatformCodes.Pazarama || x.PlatformCode == PlatformCodes.PttAvm)
                && db.PlatformCredentials.Any(credential => credential.ConnectionId == x.Id && credential.RevokedAt == null))
            .Select(x => new { x.TenantId, x.Id, x.PlatformCode, x.Status, x.LastErrorCode, x.LastTestedAt, x.LastSuccessAt })
            .ToListAsync(cancellationToken);
        var added = 0;
        foreach (var connection in failing)
        {
            if (!ConnectionAutoRecoveryPolicy.IsEligible(connection.Status, connection.LastErrorCode)) continue;
            var jobType = MarketplaceJobTypes.ForPlatform(connection.PlatformCode, MarketplaceJobTypes.ConnectionTest);
            var testWaiting = await db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == connection.TenantId && x.ConnectionId == connection.Id
                && x.JobType == jobType && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled), cancellationToken);
            if (testWaiting) continue;
            var dedupPrefix = $"{ConnectionAutoRecoveryPolicy.DedupPrefix}{connection.Id:N}:";
            // The recovery retests queued since the last passing test set the step of the ladder.
            var retestQuery = db.IntegrationJobs.AsNoTracking()
                .Where(x => x.TenantId == connection.TenantId && x.JobType == jobType && x.JobDedupKey.StartsWith(dedupPrefix));
            if (connection.LastSuccessAt is { } lastSuccessAt) retestQuery = retestQuery.Where(x => x.CreatedAt > lastSuccessAt);
            var retestCount = await retestQuery.CountAsync(cancellationToken);
            var latestRetestAt = retestCount == 0 ? null : await retestQuery.MaxAsync(x => (DateTimeOffset?)x.CreatedAt, cancellationToken);
            var lastProbeAt = ConnectionAutoRecoveryPolicy.Latest(ConnectionAutoRecoveryPolicy.FailedTestAt(connection.LastTestedAt, connection.LastSuccessAt), latestRetestAt);
            // Only an error no test has looked at yet (a refused sync read) needs the time it was first seen.
            var errorSeenAt = lastProbeAt is null ? await FirstErrorSeenAtAsync(connection.TenantId, connection.Id, connection.LastErrorCode!, connection.LastSuccessAt, now, cancellationToken) : null;
            if (!ConnectionAutoRecoveryPolicy.ShouldRetest(connection.Status, connection.LastErrorCode, retestCount, lastProbeAt, errorSeenAt, now)) continue;
            var job = NewJob(connection.TenantId, connection.Id, jobType, $"{dedupPrefix}{now.ToUnixTimeSeconds()}",
                JsonSerializer.Serialize(new { connectionId = connection.Id, trigger = ConnectionAutoRecoveryPolicy.PayloadTrigger }), now, $"scheduler-recover-{Guid.NewGuid():N}");
            // The ladder spaces the probes; a failed probe is not retried within its own step, and its time is the scheduler's clock.
            job.MaxAttempts = 1;
            job.CreatedAt = now;
            db.IntegrationJobs.Add(job);
            added++;
        }
        if (added == 0) return 0;
        // Another worker may queue the same retest in the same second: only that row is left out.
        return await SaveQueuedJobsAsync(cancellationToken);
    }

    // The first refused attempt of the connection with its current error code since its last passing test (a month at most).
    private Task<DateTimeOffset?> FirstErrorSeenAtAsync(Guid tenantId, Guid connectionId, string errorCode, DateTimeOffset? lastSuccessAt, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var since = now.AddDays(-30);
        if (lastSuccessAt is { } success && success > since) since = success;
        return (from attempt in db.JobAttempts.AsNoTracking()
                join job in db.IntegrationJobs.AsNoTracking() on new { attempt.TenantId, attempt.JobId } equals new { job.TenantId, JobId = job.Id }
                where attempt.TenantId == tenantId && job.ConnectionId == connectionId && attempt.StartedAt > since && !attempt.Succeeded && attempt.ErrorCode == errorCode
                select (DateTimeOffset?)attempt.StartedAt)
            .MinAsync(cancellationToken);
    }

    private async Task EnsureDefaultPoliciesAsync(CancellationToken cancellationToken)
    {
        var operationalConnections = await db.PlatformConnections.AsNoTracking()
            .Where(x => (x.Status == "ACTIVE" || x.Status == "VERIFIED")
                && (x.PlatformCode == PlatformCodes.Trendyol || x.PlatformCode == PlatformCodes.Shopify || x.PlatformCode == PlatformCodes.Hepsiburada || x.PlatformCode == PlatformCodes.N11
                    || x.PlatformCode == PlatformCodes.Pazarama || x.PlatformCode == PlatformCodes.PttAvm))
            .Select(x => new { x.TenantId, ConnectionId = x.Id, x.PlatformCode })
            .ToListAsync(cancellationToken);
        if (operationalConnections.Count == 0) return;

        var connectionIds = operationalConnections.Select(x => x.ConnectionId).ToArray();
        var existing = await db.ConnectionSyncPolicies
            .Where(x => connectionIds.Contains(x.ConnectionId)
                && (x.ResourceType == "ORDERS" || x.ResourceType == "ORDER_RECOVERY" || x.ResourceType == "ORDER_LIFECYCLE"
                    || x.ResourceType == "ORDER_CARGO_INFO" || x.ResourceType == "ORDER_RECONCILE_SHORT"
                    || x.ResourceType == "ORDER_RECONCILE_MEDIUM" || x.ResourceType == "ORDER_RECONCILE_DAILY"
                    || x.ResourceType == "ORDER_INVOICE_RECONCILIATION" || x.ResourceType == "RETURNS" || x.ResourceType == "RETURN_LIFECYCLE"
                    || x.ResourceType == "RETURN_RECONCILE_SHORT" || x.ResourceType == "RETURN_RECONCILE_MEDIUM"
                    || x.ResourceType == "RETURN_RECONCILE_DAILY" || x.ResourceType == "REFERENCE_DATA" || x.ResourceType == "QUESTIONS"
                    || x.ResourceType == "FINANCE" || x.ResourceType == "STOCK_RECONCILE_SHORT" || x.ResourceType == "STOCK_RECONCILE_MEDIUM"
                    || x.ResourceType == "STOCK_RECONCILE_DAILY" || x.ResourceType == MarketplaceExternalWritePolicies.Price
                    || x.ResourceType == MarketplaceExternalWritePolicies.Stock || x.ResourceType == MarketplaceExternalWritePolicies.Shipment
                    || x.ResourceType == MarketplaceExternalWritePolicies.Return || x.ResourceType == MarketplaceExternalWritePolicies.Manual
                    || x.ResourceType == ListingVerificationPolicy.ResourceType))
            .ToListAsync(cancellationToken);
        var obsoleteProductPolicies = await (from policy in db.ConnectionSyncPolicies
                                             join connection in db.PlatformConnections
                                                 on new { policy.TenantId, Id = policy.ConnectionId } equals new { connection.TenantId, connection.Id }
                                             where connectionIds.Contains(policy.ConnectionId)
                                                 && (connection.PlatformCode == PlatformCodes.Trendyol || connection.PlatformCode == PlatformCodes.Shopify)
                                                 && policy.ResourceType == "PRODUCTS" && policy.Enabled
                                             select policy)
            .ToListAsync(cancellationToken);
        foreach (var policy in obsoleteProductPolicies)
        {
            policy.Enabled = false;
            policy.BumpVersion();
        }
        foreach (var connection in operationalConnections)
        {
            var defaultsForConnection = DefaultPolicies(configuration)
                // MANUAL_WRITE is PTT AVM's "Manuel Dış Yazmalar" switch; the others use SHIPMENT_WRITE/RETURN_WRITE.
                .Where(defaults => defaults.ResourceType != MarketplaceExternalWritePolicies.Manual || connection.PlatformCode == PlatformCodes.PttAvm)
                .Where(defaults => connection.PlatformCode switch
                {
                    PlatformCodes.Shopify => SupportsShopifyPolicy(defaults.ResourceType),
                    PlatformCodes.Hepsiburada => SupportsHepsiburadaScheduledPolicy(defaults.ResourceType),
                    PlatformCodes.N11 => SupportsN11ScheduledPolicy(defaults.ResourceType),
                    PlatformCodes.Pazarama => SupportsPazaramaScheduledPolicy(defaults.ResourceType),
                    PlatformCodes.PttAvm => SupportsPttAvmScheduledPolicy(defaults.ResourceType),
                    _ => true
                })
                .Select(defaults =>
                {
                    var cadence = ScheduledOrderPollingCadencePolicy.ForPlatform(
                        connection.PlatformCode,
                        defaults.ResourceType,
                        defaults.IntervalSeconds,
                        defaults.JitterSeconds);
                    return defaults with { IntervalSeconds = cadence.IntervalSeconds, JitterSeconds = cadence.JitterSeconds };
                });
            foreach (var defaults in defaultsForConnection)
            {
                var current = existing.SingleOrDefault(x => x.TenantId == connection.TenantId && x.ConnectionId == connection.ConnectionId && x.ResourceType == defaults.ResourceType);
                if (current is not null)
                {
                    // Upgrade only exact application defaults. A policy a user saved is never touched, even
                    // when its values equal a historical default.
                    if (ShouldUpgradeToDefault(current, connection.PlatformCode)
                        && (current.IntervalSeconds != defaults.IntervalSeconds
                            || current.OverlapSeconds != defaults.OverlapSeconds
                            || current.JitterSeconds != defaults.JitterSeconds))
                    {
                        current.IntervalSeconds = defaults.IntervalSeconds;
                        current.OverlapSeconds = defaults.OverlapSeconds;
                        current.JitterSeconds = defaults.JitterSeconds;
                        current.BumpVersion();
                    }
                    continue;
                }
                db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = connection.TenantId,
                    ConnectionId = connection.ConnectionId,
                    ResourceType = defaults.ResourceType,
                    IntervalSeconds = defaults.IntervalSeconds,
                    OverlapSeconds = defaults.OverlapSeconds,
                    JitterSeconds = defaults.JitterSeconds,
                    Enabled = DefaultPolicyEnabled(connection.PlatformCode, defaults.ResourceType),
                    EnabledAt = DefaultPolicyEnabled(connection.PlatformCode, defaults.ResourceType) ? timeProvider.GetUtcNow() : null,
                    Version = 1
                });
            }
        }
        if (db.ChangeTracker.Entries<ConnectionSyncPolicy>().Any(x => x.State is EntityState.Added or EntityState.Modified))
            await db.SaveChangesAsync(cancellationToken);
    }

    internal static IReadOnlyList<PolicyDefaults> DefaultPolicies(IConfiguration configuration) =>
    [
        new("ORDERS", configuration.GetValue("MarketplaceSync:Orders:IntervalSeconds", 180), configuration.GetValue("MarketplaceSync:Orders:SafetyWindowSeconds", 600), configuration.GetValue("MarketplaceSync:Orders:JitterSeconds", 5)),
        new("ORDER_RECOVERY", configuration.GetValue("MarketplaceSync:OrderRecovery:IntervalSeconds", 900),
            configuration.GetValue("MarketplaceSync:OrderRecovery:SafetyWindowSeconds", 600),
            configuration.GetValue("MarketplaceSync:OrderRecovery:JitterSeconds", 30)),
        new("ORDER_LIFECYCLE", configuration.GetValue("MarketplaceSync:OrderLifecycle:IntervalSeconds", 180), 0, configuration.GetValue("MarketplaceSync:OrderLifecycle:JitterSeconds", 10)),
        new("ORDER_CARGO_INFO", configuration.GetValue("MarketplaceSync:TrendyolCargoInfo:IntervalSeconds", 300), 0, configuration.GetValue("MarketplaceSync:TrendyolCargoInfo:JitterSeconds", 15)),
        new("ORDER_RECONCILE_SHORT", configuration.GetValue("MarketplaceSync:OrderReconciliation:ShortIntervalSeconds", 900), 0, configuration.GetValue("MarketplaceSync:OrderReconciliation:ShortJitterSeconds", 30)),
        // The medium order and return reconciliation rows are retired (3 Dec 2026): no default (IsRetiredMediumReconcilePolicy).
        new("ORDER_RECONCILE_DAILY", configuration.GetValue("MarketplaceSync:OrderReconciliation:DailyIntervalSeconds", 86_400), 0, configuration.GetValue("MarketplaceSync:OrderReconciliation:DailyJitterSeconds", 900)),
        new("ORDER_INVOICE_RECONCILIATION", configuration.GetValue("MarketplaceSync:OrderInvoiceReconciliation:IntervalSeconds", 900), 0, configuration.GetValue("MarketplaceSync:OrderInvoiceReconciliation:JitterSeconds", 30)),
        new("RETURNS", configuration.GetValue("MarketplaceSync:Returns:IntervalSeconds", 180), configuration.GetValue("MarketplaceSync:Returns:SafetyWindowSeconds", 900), configuration.GetValue("MarketplaceSync:Returns:JitterSeconds", 10)),
        new("RETURN_LIFECYCLE", configuration.GetValue("MarketplaceSync:ReturnLifecycle:IntervalSeconds", 180), 0, configuration.GetValue("MarketplaceSync:ReturnLifecycle:JitterSeconds", 10)),
        new("RETURN_RECONCILE_SHORT", configuration.GetValue("MarketplaceSync:ReturnReconciliation:ShortIntervalSeconds", 900), 0, configuration.GetValue("MarketplaceSync:ReturnReconciliation:ShortJitterSeconds", 30)),
        new("RETURN_RECONCILE_DAILY", configuration.GetValue("MarketplaceSync:ReturnReconciliation:DailyIntervalSeconds", 86_400), 0, configuration.GetValue("MarketplaceSync:ReturnReconciliation:DailyJitterSeconds", 900)),
        new("REFERENCE_DATA", configuration.GetValue("MarketplaceSync:ReferenceData:IntervalSeconds", 86_400), 0, configuration.GetValue("MarketplaceSync:ReferenceData:JitterSeconds", 60)),
        new("QUESTIONS", configuration.GetValue("MarketplaceSync:Questions:IntervalSeconds", 120), 0, 0),
        // Trendyol's accounting records and Pazarama's order money movements (production stores only, see EnqueueDueAsync).
        // Every six hours since 4 Nov 2026: the payout view shows what is due, a day old was too stale.
        new("FINANCE", configuration.GetValue("MarketplaceSync:TrendyolFinance:IntervalSeconds", 21_600), 0, configuration.GetValue("MarketplaceSync:TrendyolFinance:JitterSeconds", 900)),
        // "Bekleyen Stok ve Fiyat Gönderimi" (plan of 2 Dec 2026, §9): one stock retry row. The retired medium and daily rows get no
        // default any more; rows already saved stay as they are (configuration is not data) and are not scheduled.
        new(StockRetryPolicy, configuration.GetValue("MarketplaceSync:StockReconciliation:ShortIntervalSeconds", 900), 0, configuration.GetValue("MarketplaceSync:StockReconciliation:ShortJitterSeconds", 30)),
        // The nightly link verification of every connection (03:00-06:00 Istanbul, ListingVerificationPolicy).
        new(ListingVerificationPolicy.ResourceType, ListingVerificationPolicy.DefaultIntervalSeconds, 0, configuration.GetValue("MarketplaceSync:ListingVerify:JitterSeconds", ListingVerificationPolicy.DefaultJitterSeconds)),
        new(MarketplaceExternalWritePolicies.Price, 0, 0, 0),
        new(MarketplaceExternalWritePolicies.Stock, 0, 0, 0),
        new(MarketplaceExternalWritePolicies.Shipment, 0, 0, 0),
        new(MarketplaceExternalWritePolicies.Return, 0, 0, 0),
        new(MarketplaceExternalWritePolicies.Manual, 0, 0, 0)
    ];

    // The application default of one policy of a platform (after the platform's cadence), or null when the
    // resource has no default. A user resetting a policy to its default gets these values.
    public static (int IntervalSeconds, int OverlapSeconds, int JitterSeconds)? DefaultPolicyValues(IConfiguration configuration, string platformCode, string resourceType)
    {
        var defaults = DefaultPolicies(configuration).FirstOrDefault(policy => policy.ResourceType == resourceType);
        if (defaults is null) return null;
        var cadence = ScheduledOrderPollingCadencePolicy.ForPlatform(platformCode, resourceType, defaults.IntervalSeconds, defaults.JitterSeconds);
        return (cadence.IntervalSeconds, defaults.OverlapSeconds, cadence.JitterSeconds);
    }

    // A save marks a policy as the user's own only when it changes the cadence: saving the values it already
    // had (for example only switching it on or off) keeps it following the application defaults.
    public static bool MarksUserDefined(bool alreadyUserDefined, (int IntervalSeconds, int OverlapSeconds, int JitterSeconds)? current, (int IntervalSeconds, int OverlapSeconds, int JitterSeconds) saved) =>
        alreadyUserDefined || current is null || current.Value != saved;

    internal static bool ShouldUpgradeToDefault(ConnectionSyncPolicy current, string platformCode) =>
        !current.UserDefined && IsKnownDefault(current, platformCode);

    internal static bool IsKnownDefault(ConnectionSyncPolicy current, string platformCode)
    {
        // The first generic read default; write flows never had it (theirs is "immediately", 0/0/0).
        if (current.IntervalSeconds == 300 && (current.OverlapSeconds == 60 || current.OverlapSeconds == 120) && current.JitterSeconds == 15)
            return !MarketplaceExternalWritePolicies.IsPolicy(current.ResourceType);
        return current.ResourceType switch
        {
            "ORDERS" => current.IntervalSeconds == 30 && current.OverlapSeconds == 600 && current.JitterSeconds == 2
                || current.IntervalSeconds == 60 && current.OverlapSeconds == 600 && (current.JitterSeconds == 0 || current.JitterSeconds == 5)
                // Two minutes since 30 Oct 2026 (ScheduledOrderPollingCadencePolicy.UnnotifiedOrderIntervalSeconds); Shopify's jitter is 30.
                || current.IntervalSeconds == 120 && current.OverlapSeconds == 600 && (current.JitterSeconds == 0 || current.JitterSeconds == 5 || current.JitterSeconds == 30)
                || current.IntervalSeconds == 180 && current.OverlapSeconds == 600 && (current.JitterSeconds == 0 || current.JitterSeconds == 5 || current.JitterSeconds == 30)
                || current.IntervalSeconds == 480 && current.OverlapSeconds == 600 && (current.JitterSeconds == 0 || current.JitterSeconds == 30)
                || current.IntervalSeconds == 540 && current.OverlapSeconds == 600 && (current.JitterSeconds == 0 || current.JitterSeconds == 30)
                || current.IntervalSeconds == 900 && current.OverlapSeconds == 600 && (current.JitterSeconds == 0 || current.JitterSeconds == 30),
            "ORDER_RECOVERY" => (current.IntervalSeconds == 900 || current.IntervalSeconds == 2700 || current.IntervalSeconds == 3600) && current.OverlapSeconds == 600 && (current.JitterSeconds == 0 || current.JitterSeconds == 30),
            "QUESTIONS" => (current.IntervalSeconds == 60 || current.IntervalSeconds == 120) && current.OverlapSeconds == 0 && current.JitterSeconds == 0,
            "RETURNS" => current.IntervalSeconds == 60 && current.OverlapSeconds == 900 && current.JitterSeconds == 5
                || (current.IntervalSeconds == 180 || current.IntervalSeconds == 600) && current.OverlapSeconds == 900 && (current.JitterSeconds == 0 || current.JitterSeconds == 10),
            "ORDER_LIFECYCLE" => (current.IntervalSeconds == 120 || current.IntervalSeconds == 180) && current.OverlapSeconds == 0 && (current.JitterSeconds == 0 || current.JitterSeconds == 10)
                || (current.IntervalSeconds == 480 || current.IntervalSeconds == 540 || current.IntervalSeconds == 1800) && current.OverlapSeconds == 0 && (current.JitterSeconds == 0 || current.JitterSeconds == 10),
            "ORDER_CARGO_INFO" => (current.IntervalSeconds == 300 || current.IntervalSeconds == 1800) && current.OverlapSeconds == 0 && (current.JitterSeconds == 0 || current.JitterSeconds == 15),
            "RETURN_LIFECYCLE" => (current.IntervalSeconds == 180 || current.IntervalSeconds == 1800) && current.OverlapSeconds == 0 && (current.JitterSeconds == 0 || current.JitterSeconds == 10),
            "ORDER_RECONCILE_SHORT" => (current.IntervalSeconds == 900 || current.IntervalSeconds == 2700 || current.IntervalSeconds == 3600) && current.OverlapSeconds == 0 && (current.JitterSeconds == 0 || current.JitterSeconds == 30),
            "RETURN_RECONCILE_SHORT" => (current.IntervalSeconds == 900 || current.IntervalSeconds == 3600) && current.OverlapSeconds == 0 && (current.JitterSeconds == 0 || current.JitterSeconds == 30),
            "STOCK_RECONCILE_SHORT" => current.IntervalSeconds == 900 && current.OverlapSeconds == 0 && (current.JitterSeconds == 0 || current.JitterSeconds == 30),
            "ORDER_RECONCILE_MEDIUM" => (current.IntervalSeconds == 3600 || current.IntervalSeconds == 10_800 || current.IntervalSeconds == 21_600) && current.OverlapSeconds == 0 && (current.JitterSeconds == 0 || current.JitterSeconds == 120),
            "RETURN_RECONCILE_MEDIUM" => (current.IntervalSeconds == 3600 || current.IntervalSeconds == 21_600) && current.OverlapSeconds == 0 && (current.JitterSeconds == 0 || current.JitterSeconds == 120),
            "STOCK_RECONCILE_MEDIUM" => current.IntervalSeconds == 3600 && current.OverlapSeconds == 0 && (current.JitterSeconds == 0 || current.JitterSeconds == 120),
            "ORDER_RECONCILE_DAILY" => (current.IntervalSeconds == 86_400 || current.IntervalSeconds == 259_200) && current.OverlapSeconds == 0 && (current.JitterSeconds == 0 || current.JitterSeconds == 900),
            "RETURN_RECONCILE_DAILY" or "STOCK_RECONCILE_DAILY" => current.IntervalSeconds == 86_400 && current.OverlapSeconds == 0 && (current.JitterSeconds == 0 || current.JitterSeconds == 900),
            "ORDER_INVOICE_RECONCILIATION" => current.OverlapSeconds == 0 && (platformCode == PlatformCodes.Hepsiburada
                ? current.IntervalSeconds == 900 && (current.JitterSeconds == 0 || current.JitterSeconds == 30)
                    || current.IntervalSeconds == 300 && (current.JitterSeconds == 0 || current.JitterSeconds == 10)
                : (current.IntervalSeconds == 900 || platformCode == PlatformCodes.Shopify && current.IntervalSeconds == ScheduledOrderPollingCadencePolicy.ShopifyInvoiceReconciliationIntervalSeconds)
                    && (current.JitterSeconds == 0 || current.JitterSeconds == 30)),
            "REFERENCE_DATA" => current.IntervalSeconds == 86_400 && current.OverlapSeconds == 0 && (current.JitterSeconds == 0 || current.JitterSeconds == 60),
            "FINANCE" => (current.IntervalSeconds == 86_400 || current.IntervalSeconds == 21_600) && current.OverlapSeconds == 0 && (current.JitterSeconds == 0 || current.JitterSeconds == 900),
            ListingVerificationPolicy.ResourceType => current.IntervalSeconds == ListingVerificationPolicy.DefaultIntervalSeconds && current.OverlapSeconds == 0 && current.JitterSeconds == ListingVerificationPolicy.DefaultJitterSeconds,
            _ => false
        };
    }

    private static int StableJitterSeconds(Guid connectionId, string resourceType, int maximum)
    {
        if (maximum <= 0) return 0;
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes($"{connectionId:N}:{resourceType}"));
        return (int)(BitConverter.ToUInt32(digest, 0) % (uint)(maximum + 1));
    }

    private static int ScheduledPolicyPriority(string resourceType) => resourceType switch
    {
        "ORDERS" => 0,
        "ORDER_RECOVERY" => 10,
        "ORDER_LIFECYCLE" => 20,
        "ORDER_CARGO_INFO" => 34,
        "ORDER_RECONCILE_SHORT" => 30,
        "ORDER_RECONCILE_MEDIUM" => 31,
        "ORDER_RECONCILE_DAILY" => 32,
        "ORDER_INVOICE_RECONCILIATION" => 33,
        "RETURNS" => 40,
        "RETURN_LIFECYCLE" => 50,
        "RETURN_RECONCILE_SHORT" => 60,
        "RETURN_RECONCILE_MEDIUM" => 61,
        "RETURN_RECONCILE_DAILY" => 62,
        "REFERENCE_DATA" => 65,
        "STOCK_RECONCILE_SHORT" => 70,
        "STOCK_RECONCILE_MEDIUM" => 71,
        "STOCK_RECONCILE_DAILY" => 72,
        "FINANCE" => 80,
        ListingVerificationPolicy.ResourceType => 90,
        _ => 100
    };

    private static bool IsOrderBackgroundJob(string jobType) =>
        jobType is MarketplaceJobTypes.OrderRecoverySync
            or MarketplaceJobTypes.TrendyolOrderCargoInfoReconciliation
            or MarketplaceJobTypes.ShopifyOrderRecoverySync
            or MarketplaceJobTypes.HepsiburadaOrderRecoverySync or MarketplaceJobTypes.N11OrderRecoverySync or MarketplaceJobTypes.PazaramaOrderRecoverySync or MarketplaceJobTypes.PttAvmOrderRecoverySync
            or MarketplaceJobTypes.OrderReconciliation
            or MarketplaceJobTypes.ShopifyOrderReconciliation
            or MarketplaceJobTypes.OrderInvoiceReconciliation
            or MarketplaceJobTypes.ShopifyOrderInvoiceReconciliation
            or MarketplaceJobTypes.HepsiburadaOrderInvoiceReconciliation;

    // RETURNS reads the store's returns (read_returns) at the common return cadence (ReturnCadencePolicy); approving
    // or declining stays behind RETURN_WRITE. It was missing until 6 Nov 2026, so no Shopify return was ever read.
    internal static bool IsShopifyReadPolicy(string resourceType) => resourceType is
        "ORDERS"
        or "ORDER_RECOVERY"
        or "ORDER_LIFECYCLE"
        or "ORDER_RECONCILE_SHORT"
        or "ORDER_RECONCILE_MEDIUM"
        or "ORDER_RECONCILE_DAILY"
        or "ORDER_INVOICE_RECONCILIATION"
        or "RETURNS"
        or ListingVerificationPolicy.ResourceType;

    internal static bool SupportsShopifyPolicy(string resourceType) =>
        IsShopifyReadPolicy(resourceType) || IsStockReconcilePolicy(resourceType) || MarketplaceExternalWritePolicies.IsPolicy(resourceType);

    // FINANCE reads the accounting records (muhasebe, mpfinance-external) of production stores, read only.
    internal static bool SupportsHepsiburadaScheduledPolicy(string resourceType) => resourceType is "ORDERS" or "ORDER_RECOVERY" or "ORDER_LIFECYCLE"
        or "ORDER_INVOICE_RECONCILIATION" or "RETURNS" or "RETURN_LIFECYCLE" or "REFERENCE_DATA" or "QUESTIONS" or "FINANCE"
        or ListingVerificationPolicy.ResourceType
        || IsStockReconcilePolicy(resourceType)
        || MarketplaceExternalWritePolicies.IsPolicy(resourceType);

    // n11 flows join as their integration phases go live. Stock reconciliation carries
    // sales from other channels and panel edits to n11; it only writes while the
    // connection's external writes and its STOCK_WRITE policy are enabled.
    // FINANCE reads the settlements (hakediş) through the SOAP SettlementService, read only (production stores).
    // RETURNS reads claims through the SOAP ReturnService; RETURN_WRITE sends approvals only.
    internal static bool SupportsN11ScheduledPolicy(string resourceType) => resourceType is "ORDERS" or "ORDER_RECOVERY" or "REFERENCE_DATA"
            or "ORDER_RECONCILE_SHORT" or "ORDER_RECONCILE_MEDIUM" or "ORDER_RECONCILE_DAILY" or "RETURNS" or "QUESTIONS" or "FINANCE"
            or "STOCK_RECONCILE_SHORT" or "STOCK_RECONCILE_MEDIUM" or "STOCK_RECONCILE_DAILY" or ListingVerificationPolicy.ResourceType
        || resourceType is MarketplaceExternalWritePolicies.Price or MarketplaceExternalWritePolicies.Stock or MarketplaceExternalWritePolicies.Shipment or MarketplaceExternalWritePolicies.Return;

    // Pazarama runs the order reads: new orders (ORDERS), the history scan (ORDER_RECOVERY) and the
    // open-order status scan (ORDER_LIFECYCLE), because the order list has no change filter, plus the
    // category/attribute/brand references and the daily money movements of the recent orders (FINANCE, production
    // stores only). The write flows are listed so the policies exist (and stay off) for the later phases.
    internal static bool SupportsPazaramaScheduledPolicy(string resourceType) => resourceType is "ORDERS" or "ORDER_RECOVERY" or "ORDER_LIFECYCLE" or "REFERENCE_DATA" or "RETURNS" or "QUESTIONS" or "FINANCE" or ListingVerificationPolicy.ResourceType
        || IsStockReconcilePolicy(resourceType)
        || MarketplaceExternalWritePolicies.IsPolicy(resourceType);

    // PTT AVM runs the order reads: new orders (ORDERS), the history scan (ORDER_RECOVERY) and the open-order
    // status scan (ORDER_LIFECYCLE), because the order list has no change filter, plus the daily category tree
    // (REFERENCE_DATA) and the returned order lines (RETURNS, read only). The write flows are listed so the
    // policies exist (and stay off) for the later phases.
    internal static bool SupportsPttAvmScheduledPolicy(string resourceType) => resourceType is "ORDERS" or "ORDER_RECOVERY" or "ORDER_LIFECYCLE" or "REFERENCE_DATA" or "RETURNS" or ListingVerificationPolicy.ResourceType
        || IsStockReconcilePolicy(resourceType)
        || MarketplaceExternalWritePolicies.IsPermissionPolicy(resourceType);

    // The reference lists the REFERENCE_DATA policy keeps fresh. Trendyol and Pazarama products name a brand from
    // the marketplace's own list (808k and 104k brands); the other marketplaces take the brand by its name.
    internal static string[] ScheduledReferenceResources(string platformCode) =>
        ConnectionReferencePlan.SupportsBrands(platformCode) ? ["CATEGORIES", "BRANDS"] : ["CATEGORIES"];

    // The lists to read again: those never fetched and those fetched too long ago. The category tree keeps its rule
    // (fresh for the interval and jitter). A brand list counts as fresh for its own interval (a week at least,
    // ReferenceReadSchedulePolicy.BrandListInterval) less the daily window, so a read that ends a little later every time
    // cannot slide out of the window and skip a turn.
    internal static IReadOnlyList<string> StaleReferenceResources(IReadOnlyList<string> resources, IReadOnlyDictionary<string, DateTimeOffset> fetchedAt, int intervalSeconds, int jitterSeconds, DateTimeOffset now)
    {
        var interval = TimeSpan.FromSeconds(intervalSeconds);
        var brandInterval = TimeSpan.FromSeconds(ReferenceReadSchedulePolicy.ListIntervalSeconds("BRANDS", intervalSeconds));
        var brandFreshFor = DailyScheduleWindowPolicy.Applies(intervalSeconds) ? brandInterval - (DailyScheduleWindowPolicy.WindowEnd - DailyScheduleWindowPolicy.WindowStart) : brandInterval;
        return resources.Where(resource => !fetchedAt.TryGetValue(resource, out var at)
            || at <= now - (resource == "CATEGORIES" ? interval + TimeSpan.FromSeconds(jitterSeconds) : brandFreshFor)).ToArray();
    }

    // PTT AVM's manual switch starts on: before it existed, its manual sends were gated by the master switch alone.
    // The automatic price and stock writes start off on every marketplace (owner decision A): someone switches them on.
    internal static bool DefaultPolicyEnabled(string platformCode, string resourceType) =>
        resourceType == MarketplaceExternalWritePolicies.Manual
            ? platformCode == PlatformCodes.PttAvm
            : resourceType == "ORDER_CARGO_INFO"
            ? platformCode == PlatformCodes.Trendyol
            : resourceType is MarketplaceExternalWritePolicies.Price or MarketplaceExternalWritePolicies.Stock
            ? false
            : !((platformCode is PlatformCodes.Hepsiburada or PlatformCodes.Shopify or PlatformCodes.N11 or PlatformCodes.Pazarama or PlatformCodes.PttAvm) && MarketplaceExternalWritePolicies.IsPolicy(resourceType));

    // F: the stock reconcile schedule runs for every marketplace; it is queued only while the connection's automatic
    // price/stock writes are open, so a closed connection gets no reconcile job at all.
    internal static bool IsStockReconcilePolicy(string resourceType) => resourceType is "STOCK_RECONCILE_SHORT" or "STOCK_RECONCILE_MEDIUM" or "STOCK_RECONCILE_DAILY";

    // "Bekleyen Stok ve Fiyat Gönderimi" (plan of 2 Dec 2026, §9.3): the short row is the one stock retry flow. The medium and
    // daily rows ran the very same pass less often; they are retired: they queue nothing and cannot be started, but their
    // saved rows are neither removed nor changed, so a revert brings the three flows back as they were.
    internal const string StockRetryPolicy = "STOCK_RECONCILE_SHORT";

    internal static bool IsRetiredStockPolicy(string resourceType) => resourceType is "STOCK_RECONCILE_MEDIUM" or "STOCK_RECONCILE_DAILY";

    // Whether the stock retry flow runs (§9.5): the short row as it is or, for a connection that kept only a retired row on,
    // that row, so its retry is not lost (short || medium || daily). Once someone saves the retry row it is the user's own
    // (every save of this row marks it UserDefined) and only its own value counts.
    internal static bool StockRetryEnabled(bool retryEnabled, bool retryUserDefined, bool retiredRowOn) =>
        retryEnabled || !retryUserDefined && retiredRowOn;

    // The medium order and return reconciliation (3 days, every 6 hours) is retired (owner decision, 3 Dec 2026): the short
    // (1 day, hourly) and daily (90 days) rows cover its window. Its saved rows are neither removed nor changed
    // (configuration is not data) and get no default; they queue nothing, except on a connection that left only the medium
    // row on (short and daily of the same flow off), so no connection is left without a reconciliation.
    internal static bool IsRetiredMediumReconcilePolicy(string resourceType) => resourceType is "ORDER_RECONCILE_MEDIUM" or "RETURN_RECONCILE_MEDIUM";

    internal static bool RetiredMediumReconcileRuns(bool shortOn, bool dailyOn) => !shortOn && !dailyOn;

    private (string JobType, string DedupPrefix, string PayloadJson)? Definition(string resourceType, Guid connectionId, string platformCode) => resourceType switch
    {
        "ORDERS" => (MarketplaceJobTypes.ForPlatform(platformCode, MarketplaceJobTypes.OrderSync), $"scheduled:orders:{connectionId:N}", JsonSerializer.Serialize(new { connectionId, externalOrderId = (string?)null })),
        "ORDER_RECOVERY" => (MarketplaceJobTypes.ForPlatform(platformCode, MarketplaceJobTypes.OrderRecoverySync), $"scheduled:order-recovery:{connectionId:N}", JsonSerializer.Serialize(new { connectionId, externalOrderId = (string?)null })),
        "ORDER_LIFECYCLE" => (MarketplaceJobTypes.ForPlatform(platformCode, MarketplaceJobTypes.OrderStatusSync), $"scheduled:order-lifecycle:{connectionId:N}", JsonSerializer.Serialize(new { connectionId })),
        "ORDER_CARGO_INFO" => (MarketplaceJobTypes.TrendyolOrderCargoInfoReconciliation, $"scheduled:order-cargo-info:{connectionId:N}", JsonSerializer.Serialize(new { connectionId })),
        "ORDER_RECONCILE_SHORT" => (MarketplaceJobTypes.ForPlatform(platformCode, MarketplaceJobTypes.OrderReconciliation), $"scheduled:order-reconcile-short:{connectionId:N}", JsonSerializer.Serialize(new { connectionId, tier = ReconciliationTierPolicy.Short, lookbackDays = ConfigInt("MarketplaceSync:OrderReconciliation:ShortLookbackDays", 1, 1, 14), maxLookbackDays = ConfigInt("MarketplaceSync:OrderReconciliation:DailyLookbackDays", 90, 1, 90), batchSize = ConfigInt("MarketplaceSync:OrderReconciliation:ShortBatchSize", 25, 1, 100) })),
        "ORDER_RECONCILE_MEDIUM" => (MarketplaceJobTypes.ForPlatform(platformCode, MarketplaceJobTypes.OrderReconciliation), $"scheduled:order-reconcile-medium:{connectionId:N}", JsonSerializer.Serialize(new { connectionId, tier = ReconciliationTierPolicy.Medium, lookbackDays = ConfigInt("MarketplaceSync:OrderReconciliation:MediumLookbackDays", 3, 1, 30), batchSize = ConfigInt("MarketplaceSync:OrderReconciliation:MediumBatchSize", 50, 1, 100) })),
        "ORDER_RECONCILE_DAILY" => (MarketplaceJobTypes.ForPlatform(platformCode, MarketplaceJobTypes.OrderReconciliation), $"scheduled:order-reconcile-daily:{connectionId:N}", JsonSerializer.Serialize(new { connectionId, tier = ReconciliationTierPolicy.Daily, lookbackDays = ConfigInt("MarketplaceSync:OrderReconciliation:DailyLookbackDays", 90, 1, 90), batchSize = ConfigInt("MarketplaceSync:OrderReconciliation:DailyBatchSize", 50, 1, 100) })),
        "ORDER_INVOICE_RECONCILIATION" => (MarketplaceJobTypes.ForPlatform(platformCode, MarketplaceJobTypes.OrderInvoiceReconciliation), $"scheduled:order-invoice-reconciliation:{connectionId:N}", JsonSerializer.Serialize(new { connectionId, batchSize = InvoiceReconciliationBatchSize(platformCode, configuration) })),
        "RETURNS" => (MarketplaceJobTypes.ForPlatform(platformCode, MarketplaceJobTypes.ReturnSync), $"scheduled:returns:{connectionId:N}", JsonSerializer.Serialize(new { connectionId })),
        "RETURN_LIFECYCLE" => (MarketplaceJobTypes.ReturnStatusSync, $"scheduled:return-lifecycle:{connectionId:N}", JsonSerializer.Serialize(new { connectionId })),
        // Trendyol only: the return reconciliation reads Trendyol's claim buckets and storefronts (ReturnReadService.ReconcileReturns).
        "RETURN_RECONCILE_SHORT" when platformCode == PlatformCodes.Trendyol => (MarketplaceJobTypes.ReturnReconciliation, $"scheduled:return-reconcile-short:{connectionId:N}", JsonSerializer.Serialize(new { connectionId, tier = ReconciliationTierPolicy.Short, lookbackDays = ConfigInt("MarketplaceSync:ReturnReconciliation:ShortLookbackDays", 1, 1, 14), maxLookbackDays = ConfigInt("MarketplaceSync:ReturnReconciliation:DailyLookbackDays", 90, 1, 90) })),
        "RETURN_RECONCILE_MEDIUM" when platformCode == PlatformCodes.Trendyol => (MarketplaceJobTypes.ReturnReconciliation, $"scheduled:return-reconcile-medium:{connectionId:N}", JsonSerializer.Serialize(new { connectionId, tier = ReconciliationTierPolicy.Medium, lookbackDays = ConfigInt("MarketplaceSync:ReturnReconciliation:MediumLookbackDays", 3, 1, 30) })),
        "RETURN_RECONCILE_DAILY" when platformCode == PlatformCodes.Trendyol => (MarketplaceJobTypes.ReturnReconciliation, $"scheduled:return-reconcile-daily:{connectionId:N}", JsonSerializer.Serialize(new { connectionId, tier = ReconciliationTierPolicy.Daily, lookbackDays = ConfigInt("MarketplaceSync:ReturnReconciliation:DailyLookbackDays", 90, 1, 90) })),
        "STOCK_RECONCILE_SHORT" => (MarketplaceJobTypes.StockReconciliation, $"scheduled:stock-reconcile-short:{connectionId:N}", JsonSerializer.Serialize(new { connectionId, lookbackHours = ConfigInt("MarketplaceSync:StockReconciliation:ShortLookbackHours", 1, 1, 24 * 7) })),
        "REFERENCE_DATA" => (MarketplaceJobTypes.ForPlatform(platformCode, MarketplaceJobTypes.ReferenceSync), $"scheduled:reference:{connectionId:N}", JsonSerializer.Serialize(new { connectionId, resourceType = "CATEGORIES", parentExternalId = (string?)null })),
        "QUESTIONS" => (MarketplaceJobTypes.QuestionSync, $"scheduled:questions:{connectionId:N}", JsonSerializer.Serialize(new { connectionId, kind = (string?)null })),
        "FINANCE" when platformCode == PlatformCodes.Trendyol => (MarketplaceJobTypes.TrendyolFinanceSync, $"scheduled:finance:{connectionId:N}", JsonSerializer.Serialize(new { connectionId })),
        ListingVerificationPolicy.ResourceType => (MarketplaceJobTypes.ListingVerify, $"scheduled:listing-verify:{connectionId:N}", JsonSerializer.Serialize(new { connectionId })),
        "FINANCE" when platformCode == PlatformCodes.Pazarama => (MarketplaceJobTypes.PazaramaFinanceSync, $"scheduled:finance:{connectionId:N}", JsonSerializer.Serialize(new { connectionId })),
        "FINANCE" when platformCode == PlatformCodes.N11 => (MarketplaceJobTypes.N11SettlementSync, $"scheduled:finance:{connectionId:N}", JsonSerializer.Serialize(new { connectionId })),
        "FINANCE" when platformCode == PlatformCodes.Hepsiburada => (MarketplaceJobTypes.HepsiburadaFinanceSync, $"scheduled:finance:{connectionId:N}", JsonSerializer.Serialize(new { connectionId })),
        _ => null
    };

    // The flow's own job, started now and ahead of scheduled work. A run of the same flow that is
    // already running or due is returned instead of a second one. Flows that write to the
    // marketplace start only while writes are enabled for the connection.
    public async Task<ServiceResult<Guid>> RunNowAsync(Guid tenantId, Guid connectionId, string resourceType, string correlationId, CancellationToken cancellationToken)
    {
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId, cancellationToken);
        if (connection is null) return ServiceResult<Guid>.Fail("RESOURCE_NOT_FOUND", "Bağlantı bulunamadı.", 404);
        if (connection.Status is not ("ACTIVE" or "VERIFIED"))
            return ServiceResult<Guid>.Fail("CONNECTION_INACTIVE", "Bağlantı aktif olmadığı için akış başlatılamaz.", 409);
        var type = resourceType.Trim().ToUpperInvariant();
        if (Definition(type, connectionId, connection.PlatformCode) is not { } definition)
            return ServiceResult<Guid>.Fail("SYNC_FLOW_NOT_RUNNABLE", "Bu akış elle başlatılamaz.", 422);
        if (type.StartsWith("STOCK_RECONCILE", StringComparison.Ordinal) && !WritesEnabled(connection.SettingsJson))
            return ServiceResult<Guid>.Fail("EXTERNAL_WRITES_DISABLED", "Pazaryerine yazma kapalı olduğu için stok eşitlemesi başlatılamaz.", 409);
        if (IsStockReconcilePolicy(type) && !await AutomaticPriceStockWrites.IsOpenAsync(db, tenantId, connectionId, cancellationToken))
            return ServiceResult<Guid>.Fail("EXTERNAL_WRITE_POLICY_DISABLED", "Otomatik fiyat ve stok yazması kapalı olduğu için stok eşitlemesi başlatılamaz.", 409);

        var now = timeProvider.GetUtcNow();
        var manualPrefix = $"manual:{definition.DedupPrefix}";
        var waiting = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.JobType == definition.JobType
                && (x.JobDedupKey.StartsWith(definition.DedupPrefix) || x.JobDedupKey.StartsWith(manualPrefix))
                && (x.Status == JobStatus.Leased || (x.Status == JobStatus.Pending || x.Status == JobStatus.RetryScheduled) && x.AvailableAt <= now))
            .OrderBy(x => x.CreatedAt)
            .Select(x => (Guid?)x.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (waiting is { } existing) return ServiceResult<Guid>.Ok(existing);

        var job = NewJob(tenantId, connectionId, definition.JobType, $"{manualPrefix}:{Guid.CreateVersion7():N}", definition.PayloadJson, now, correlationId);
        job.TriggerType = "user";
        job.Priority = JobPriorityPolicy.For(definition.JobType, userInitiated: true);
        db.IntegrationJobs.Add(job);
        await db.SaveChangesAsync(cancellationToken);
        return ServiceResult<Guid>.Ok(job.Id);
    }

    private int ConfigInt(string key, int fallback, int minimum, int maximum) => Math.Clamp(configuration.GetValue(key, fallback), minimum, maximum);

    internal static int InvoiceReconciliationBatchSize(string platformCode, IConfiguration configuration) =>
        string.Equals(platformCode, PlatformCodes.Hepsiburada, StringComparison.OrdinalIgnoreCase)
            ? Math.Clamp(configuration.GetValue("MarketplaceSync:OrderInvoiceReconciliation:HepsiburadaBatchSize", 100), 1, 250)
            : string.Equals(platformCode, PlatformCodes.Trendyol, StringComparison.OrdinalIgnoreCase)
                ? Math.Clamp(configuration.GetValue("MarketplaceSync:OrderInvoiceReconciliation:TrendyolBatchSize", 50), 1, 100)
            : Math.Clamp(configuration.GetValue("MarketplaceSync:OrderInvoiceReconciliation:BatchSize", 20), 1, 250);

    private bool WritesEnabled(string settingsJson)
    {
        if (!configuration.GetValue<bool>("FeatureFlags:ExternalWrites")) return false;
        return StoredWritesEnabled(settingsJson);
    }

    private static bool StoredWritesEnabled(string settingsJson) => ConnectionSettings.ExternalWritesEnabled(settingsJson);

    // Only the write switch is turned off: the connection's other settings (the invoice switch, the Trendyol
    // User-Agent, n11's shipment template) stay as the seller set them. Dropping InvoiceCreationEnabled would read
    // back as "on" for every platform.
    internal static string DisableStoredWrites(string settingsJson)
    {
        try
        {
            if (System.Text.Json.Nodes.JsonNode.Parse(settingsJson) is not System.Text.Json.Nodes.JsonObject settings) return settingsJson;
            settings["ExternalWritesEnabled"] = false;
            return settings.ToJsonString();
        }
        catch (JsonException) { return settingsJson; }
    }

    // Saves the jobs this pass added. When another worker committed one of the same dedup keys first, the jobs are saved
    // one by one and only the rows that lost the race are dropped. Returns how many were saved.
    private async Task<int> SaveQueuedJobsAsync(CancellationToken cancellationToken)
    {
        var queued = db.ChangeTracker.Entries<IntegrationJob>().Where(entry => entry.State == EntityState.Added).Select(entry => entry.Entity).ToList();
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return queued.Count;
        }
        catch (DbUpdateException exception) when (IsExpectedDedupRace(exception))
        {
            db.ChangeTracker.Clear();
        }
        var saved = 0;
        foreach (var job in queued)
        {
            db.IntegrationJobs.Add(job);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                saved++;
            }
            catch (DbUpdateException exception) when (IsExpectedDedupRace(exception))
            {
                // This one was queued by another worker; the next pass observes it.
            }
            db.ChangeTracker.Clear();
        }
        return saved;
    }

    // A housekeeping step of the policy pass failed: the pass goes on, but the failure is written down instead of vanishing.
    private void LogMaintenanceFailure(Exception exception) =>
        log.LogWarning(exception, "A scheduler maintenance step failed; the policy pass goes on and tries it again next time");

    private static bool IsExpectedDedupRace(DbUpdateException exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "IX_jobs_TenantId_JobType_JobDedupKey" }) return true;
        }

        return false;
    }

    // A scheduler job: the type's background priority, the trigger left for AppDbContext to set from the type.
    private static IntegrationJobRequest NewJobRequest(Guid tenantId, Guid? connectionId, string type, string dedup, string payload, DateTimeOffset availableAt, string correlationId) =>
        new(tenantId, connectionId, type, payload, dedup, correlationId, availableAt) { Priority = Priority(type) };

    private static IntegrationJob NewJob(Guid tenantId, Guid? connectionId, string type, string dedup, string payload, DateTimeOffset availableAt, string correlationId) =>
        IntegrationJobFactory.New(NewJobRequest(tenantId, connectionId, type, dedup, payload, availableAt, correlationId));

    private static int Priority(string type) => JobPriorityPolicy.For(type, userInitiated: false);

    internal sealed record PolicyDefaults(string ResourceType, int IntervalSeconds, int OverlapSeconds, int JitterSeconds);

}
