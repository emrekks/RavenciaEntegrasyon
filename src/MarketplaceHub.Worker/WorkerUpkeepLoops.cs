using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Push;
using Microsoft.EntityFrameworkCore;
using static MarketplaceHub.Worker.WorkerPeriodic;

namespace MarketplaceHub.Worker;

// The scheduler leader's upkeep loops (retention, issue upkeep, model and card repairs, webhook upkeep, the effect sweep and the
// job failure alerts), moved out of Worker unchanged. A singleton in DI (WorkerRegistration), like the Worker that holds it,
// over the root scope factory, logger and configuration; Worker lists its loops in SchedulerLoops under the same names.
internal sealed class WorkerUpkeepLoops(IServiceScopeFactory scopeFactory, ILogger<Worker> logger, IConfiguration configuration)
{
    private readonly ReconcileDigestNotices.Memory digests = new();

    // The hourly job retention pass's steps, in the order they run (MaintenanceSteps; each its own try). The send log repair
    // is tolerated: as before 6 Dec 2026 its failure is logged under its name and does not fail the pass (it is a repair of
    // display rows, settled again next hour); every other step's failure fails the pass after the last step.
    internal static readonly IReadOnlyList<string> JobRetentionSteps =
    [
        "jobs", "webhook-inbox", "quota-usage", "effect-records", "send-log", "send-log-repair",
        "reconciliation-catches", "return-quarantine", "panel-notifications", "push-devices", "realtime-outbox", "comparisons", "reference-lists",
        "audit-logs", "ai-usage-logs", "channel-price-history", "product-change-entries", "order-status-history"
    ];

    internal static readonly IReadOnlySet<string> TolerantJobRetentionSteps = new HashSet<string>(StringComparer.Ordinal) { "send-log-repair" };

    // Hourly purge of old finished jobs and processed webhook inbox rows so the queue tables stop growing forever.
    internal Task RunJobRetentionAsync(CancellationToken stoppingToken)
    {
        var succeededRetention = TimeSpan.FromDays(Math.Clamp(configuration.GetValue("Worker:JobRetention:SucceededDays", 14), 1, 365));
        var failedRetention = TimeSpan.FromDays(Math.Clamp(configuration.GetValue("Worker:JobRetention:FailedDays", 30), 1, 365));
        var inboxRetention = TimeSpan.FromDays(Math.Clamp(configuration.GetValue("Worker:JobRetention:InboxDays", 30), 1, 365));
        var inboxReceivedRetention = TimeSpan.FromDays(Math.Clamp(configuration.GetValue("Worker:JobRetention:InboxReceivedDays", 90), 30, 365));
        var guardRetention = TimeSpan.FromDays(Math.Clamp(configuration.GetValue("Worker:JobRetention:GuardDays", 90), 30, 3650));
        var effectRecordRetention = TimeSpan.FromDays(Math.Clamp(configuration.GetValue("Worker:JobRetention:EffectRecordDays", 90), 30, 3650));
        // History tables: each table's default period (HistoryRetentionPolicy.DefaultDays) unless the owner sets one; "0" keeps
        // a table forever (docs/SAKLAMA-SURELERI.md). Read as text: a value that is not a whole number of days keeps the
        // table and is logged, it never stops the worker.
        TimeSpan? History(HistoryRetentionPolicy.Table table)
        {
            var setting = HistoryRetentionPolicy.SettingName(table);
            var period = HistoryRetentionPolicy.Period(table, configuration[setting], out var invalid);
            if (invalid) logger.LogError("History retention: {Setting} is not a whole number of days ({Value}); {Table} is kept forever", setting, configuration[setting], table.Name);
            else if (period is not null) logger.LogInformation("History retention: {Table} keeps {Days} days", table.Name, period.Value.TotalDays);
            else logger.LogInformation("History retention: {Table} is kept forever", table.Name);
            return period;
        }
        var auditRetention = History(HistoryRetentionPolicy.AuditLogs);
        var aiUsageRetention = History(HistoryRetentionPolicy.AiUsageLogs);
        var priceHistoryRetention = History(HistoryRetentionPolicy.ChannelPriceHistory);
        var productChangeRetention = History(HistoryRetentionPolicy.ProductChangeEntries);
        var orderStatusRetention = History(HistoryRetentionPolicy.OrderStatusHistory);
        return RunPeriodicAsync(TimeSpan.FromMinutes(10), TimeSpan.FromHours(1), async token =>
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var retention = scope.ServiceProvider.GetRequiredService<JobRetentionService>();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            // ARC-008: every cleanup is its own step; a failing one is logged and the rest of the pass still runs.
            Func<Task> Purge(Func<Task<int>> purge, string message) => async () =>
            {
                var removed = await purge();
                if (removed > 0) logger.LogInformation(message, removed);
            };
            Func<Task> PurgeHistory(HistoryRetentionPolicy.Table table, TimeSpan? period, Func<TimeSpan, Task<int>> purge) => async () =>
            {
                if (period is null) return;
                var removed = await purge(period.Value);
                if (removed > 0) logger.LogInformation("History retention removed {Count} rows of {Table} older than {Days} days", removed, table.Name, period.Value.TotalDays);
            };
            var actions = new Dictionary<string, Func<Task>>(StringComparer.Ordinal)
            {
                ["jobs"] = Purge(() => retention.PurgeAsync(succeededRetention, failedRetention, guardRetention, maximumBatches: 25, token), "Job retention removed {Count} finished jobs"),
                ["webhook-inbox"] = Purge(() => retention.PurgeInboxAsync(inboxRetention, inboxReceivedRetention, maximumBatches: 25, token), "Job retention removed {Count} webhook inbox rows"),
                ["quota-usage"] = Purge(() => retention.PurgeRateLimitUsageAsync(maximumBatches: 25, token), "Job retention removed {Count} old quota usage rows"),
                ["effect-records"] = Purge(() => retention.PurgeCompletedEffectRecordsAsync(effectRecordRetention, maximumBatches: 25, token), "Job retention removed {Count} settled marketplace action records"),
                ["send-log"] = Purge(() => retention.PurgePriceStockSendLogAsync(PriceStockSendLogPolicy.Retention, maximumBatches: 25, token), "Job retention removed {Count} old price/stock send log rows"),
                ["send-log-repair"] = async () =>
                {
                    var unsettled = await retention.SettleUnfinishedPriceStockSendLogsAsync(maximumBatches: 10, token);
                    if (unsettled.Count > 0) logger.LogWarning("Send log repair settled {Count} price/stock send log row(s) of finished jobs a poll left open: {Results}", unsettled.Values.Sum(), string.Join(", ", unsettled.Select(x => $"{x.Key}={x.Value}")));
                },
                ["reconciliation-catches"] = Purge(() => retention.PurgeReconciliationCatchesAsync(ReconciliationCatchPolicy.Retention, maximumBatches: 25, token), "Job retention removed {Count} reconciliation catch rows older than 180 days"),
                ["return-quarantine"] = Purge(() => retention.PurgeResolvedReturnQuarantineAsync(ReturnQuarantinePolicy.ResolvedRetention, maximumBatches: 25, token), "Job retention removed {Count} return quarantine rows resolved over 90 days ago"),
                ["panel-notifications"] = Purge(() => retention.PurgePanelNotificationsAsync(PanelNotificationPolicy.Retention, maximumBatches: 25, token), "Job retention removed {Count} notification center rows older than a week"),
                ["push-devices"] = Purge(() => retention.PurgePushDevicesAsync(token), "Job retention removed {Count} phone(s) not seen for 180 days"),
                // ARC-017: the realtime outbox's published rows (3 days) go here, in the worker, instead of in the API process.
                ["realtime-outbox"] = Purge(() => retention.PurgePublishedOutboxEventsAsync(maximumBatches: 25, token), "Job retention removed {Count} published realtime outbox events older than 3 days"),
                // Pazaryeri Karşılaştırması history: also when no run ended lately (the 30-day rule).
                ["comparisons"] = async () =>
                {
                    var comparisons = await MarketplaceComparisonRetention.ApplyAsync(db, MarketplaceComparisonRetention.Read(configuration), TimeProvider.System.GetUtcNow(), null, null, token, MarketplaceComparisonRetention.ReadNightly(configuration));
                    if (comparisons.Removed + comparisons.RowsPurged > 0) logger.LogInformation("Comparison retention removed {Runs} old comparison run(s) and the detail rows of {Purged}", comparisons.Removed, comparisons.RowsPurged);
                },
                ["reference-lists"] = Purge(() => retention.PurgeStaleReferenceSnapshotsAsync(maximumBatches: 50, token), "Job retention removed {Count} rows of old marketplace reference lists"),
                ["audit-logs"] = PurgeHistory(HistoryRetentionPolicy.AuditLogs, auditRetention, period => retention.PurgeAuditLogsAsync(period, maximumBatches: 25, token)),
                ["ai-usage-logs"] = PurgeHistory(HistoryRetentionPolicy.AiUsageLogs, aiUsageRetention, period => retention.PurgeAiUsageLogsAsync(period, maximumBatches: 25, token)),
                ["channel-price-history"] = PurgeHistory(HistoryRetentionPolicy.ChannelPriceHistory, priceHistoryRetention, period => retention.PurgeChannelPriceHistoryAsync(period, maximumBatches: 25, token)),
                ["product-change-entries"] = PurgeHistory(HistoryRetentionPolicy.ProductChangeEntries, productChangeRetention, period => retention.PurgeProductChangeEntriesAsync(period, maximumBatches: 25, token)),
                ["order-status-history"] = PurgeHistory(HistoryRetentionPolicy.OrderStatusHistory, orderStatusRetention, period => retention.PurgeOrderStatusHistoryAsync(period, maximumBatches: 25, token)),
            };
            await MaintenanceSteps.RunEachAsync(logger, "Job retention",
                [.. JobRetentionSteps.Select(step => new MaintenanceStep(step, actions[step], Tolerated: TolerantJobRetentionSteps.Contains(step)))],
                // Nothing a failed step left tracked rides along with the next step's save.
                () => db.ChangeTracker.Clear(), token);
        }, exception => logger.LogError(exception, "Job retention pass failed"), stoppingToken, "job-retention");
    }

    // An open operational issue not seen for a month is closed daily, so the operations page shows what is
    // happening now; a recurrence reopens the same record. A resolved issue is deleted a month after it was
    // resolved and last seen (many issue keys carry event ids or timestamps, so they would otherwise pile up
    // forever); an issue resolved in this pass is not deleted in the same pass.
    internal Task RunIssueRetentionAsync(CancellationToken stoppingToken)
    {
        var staleAfter = TimeSpan.FromDays(Math.Clamp(configuration.GetValue("Worker:IssueRetention:StaleDays", 30), 7, 365));
        var resolvedRetention = TimeSpan.FromDays(Math.Clamp(configuration.GetValue("Worker:IssueRetention:ResolvedDays", 30), 7, 365));
        var resolveOrphaned = configuration.GetValue("Worker:IssueRetention:ResolveOrphaned", true);
        var orphanBatchSize = Math.Clamp(configuration.GetValue("Worker:IssueRetention:OrphanBatchSize", 500), 1, 2_000);
        var orphanMaxBatches = Math.Clamp(configuration.GetValue("Worker:IssueRetention:OrphanMaxBatches", 10), 1, 100);
        return RunPeriodicAsync(TimeSpan.FromMinutes(15), TimeSpan.FromHours(24), async token =>
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var issues = scope.ServiceProvider.GetRequiredService<OperationalIssueRetentionService>();
            var resolved = await issues.ResolveStaleAsync(staleAfter, token);
            if (resolved > 0) logger.LogInformation("Issue retention resolved {Count} operational issue(s) not seen for {Days} days", resolved, staleAfter.TotalDays);
            await issues.RefreshOpenDifferencesAsync(configuration.GetValue<bool>("FeatureFlags:ExternalWrites"), token);
            // Trendyol quantity refusals of packages superseded by their split children, or no longer listed.
            var superseded = await issues.ResolveSupersededPackageQuantityIssuesAsync(TimeSpan.FromDays(3), token);
            if (superseded > 0) logger.LogInformation("Issue retention resolved {Count} package quantity refusal(s) of superseded or removed Trendyol packages", superseded);
            // Return lines reported as unlinked whose line has since been linked to its order line.
            var linked = await issues.ResolveLinkedReturnLineIssuesAsync(token);
            if (linked > 0) logger.LogInformation("Issue retention resolved {Count} return line notice(s) whose line is linked now", linked);
            // Y5: issues whose subject is gone (a deleted variant or connection) or whose writer's own guard no longer holds
            // (OrphanedOperationalIssues: one rule per code, a code without a rule is never touched). Resolved, never
            // deleted; Worker:IssueRetention:ResolveOrphaned=false turns it off. Batches of OrphanBatchSize (500), at most
            // OrphanMaxBatches (10) per rule a pass; logged per code and reason. Its failure does not stop the deletion below.
            if (resolveOrphaned)
            {
                try
                {
                    var orphaned = await issues.ResolveOrphanedAsync(orphanBatchSize, orphanMaxBatches, token);
                    foreach (var ((code, reason), count) in orphaned.OrderBy(x => x.Key.Code, StringComparer.Ordinal).ThenBy(x => x.Key.Reason, StringComparer.Ordinal))
                        logger.LogInformation("Issue retention resolved {Count} {Code} issue(s): {Reason}", count, code, reason);
                    logger.LogInformation("Issue retention orphan pass resolved {Count} issue(s) in all", orphaned.Values.Sum());
                }
                catch (Exception exception) when (DatabaseFaults.IsStoreFault(exception))
                {
                    logger.LogError(exception, "Issue retention could not run the orphaned issue pass; it tries again in the next pass");
                }
            }
            var deleted = await issues.DeleteResolvedAsync(resolvedRetention, token);
            if (deleted > 0) logger.LogInformation("Issue retention deleted {Count} resolved operational issue(s) not seen for {Days} days", deleted, resolvedRetention.TotalDays);
        }, exception => logger.LogError(exception, "Issue retention pass failed"), stoppingToken, "issue-retention");
    }

    // Sorun yaşam döngüsü (plan 2 Dec 2026, stage 3): every five minutes the state-derived problem records (failed jobs,
    // missing listings, failing syncs) follow the live state: opened, reopened, their "Görüldü" kept in step with the
    // jobs' marks, closed when the condition cleared (OperationalIssueSync). Panel records only. Worker:IssueSync:Enabled
    // false stops it (read at worker start).
    internal Task RunIssueSyncAsync(CancellationToken stoppingToken) =>
        RunPeriodicAsync(TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5), async token =>
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var sync = scope.ServiceProvider.GetRequiredService<OperationalIssueSync>();
            var result = await sync.RunAsync(token);
            if (result.Opened + result.Reopened + result.Resolved > 0)
                logger.LogInformation("Issue sync: {Opened} opened, {Reopened} reopened, {Resolved} resolved", result.Opened, result.Reopened, result.Resolved);
            // Stage 5: the bell for the problems no job alert covers (failing reads, lost listings, unsendable offers): once
            // per problem and open (OperationalIssueAlerts). Failed jobs keep ringing through the job alerts.
            var raised = await OperationalIssueAlerts.RaiseAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), DateTimeOffset.UtcNow, token);
            if (raised > 0) logger.LogInformation("Issue alerts: {Raised} bell notification(s) raised", raised);
            var blocked = await PlatformBlocks.TellHostAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), DateTimeOffset.UtcNow, token);
            if (blocked > 0) logger.LogWarning("Marketplace block: {Count} bell notice(s) written", blocked);
            // The morning report of what the hourly stock check closed yesterday, once a day (ReconcileDigestNotices). In a scope of
            // its own: a failure takes nothing from the steps above and is tried again in the next pass.
            await using var digestScope = scopeFactory.CreateAsyncScope();
            var told = await digests.RaiseAsync(digestScope.ServiceProvider.GetRequiredService<AppDbContext>(), DateTimeOffset.UtcNow, token);
            if (told > 0) logger.LogInformation("Stock check digest: {Count} bell notice(s) written", told);
            // The other workspaces and the room for new ones; it opens its own scopes. Last: nothing above waits for it.
            var platform = await scope.ServiceProvider.GetRequiredService<TenantHealthReader>().TellHostAsync(token);
            if (platform > 0) logger.LogInformation("Workspaces: {Count} bell notice(s) written for the installation", platform);
        }, exception => logger.LogError(exception, "Issue sync pass failed"), stoppingToken, "issue-sync");

    // KATALOG-6: half an hour after start and then daily, every card is linked to its model again (a link that failed after
    // a save no longer waits for the next save of that model) and every model takes its cards' shared values
    // (ProductModelScan). It writes no card and sends nothing to a marketplace.
    internal Task RunProductModelScanAsync(CancellationToken stoppingToken) =>
        RunPeriodicAsync(TimeSpan.FromMinutes(30), TimeSpan.FromHours(24), async token =>
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MarketplaceHub.Infrastructure.Persistence.AppDbContext>();
            var result = await MarketplaceHub.Infrastructure.Persistence.ProductModelScan.RunAsync(db, DateTimeOffset.UtcNow, token);
            logger.LogInformation("Product model scan: {Tenants} tenant(s), coded unlinked cards {UnlinkedBefore} -> {UnlinkedAfter}, {Written} model(s) written, {Spread} model(s) whose colours hold different category attributes (not warned)",
                result.Tenants, result.UnlinkedCodedBefore, result.UnlinkedCodedAfter, result.ModelsWritten, result.ModelsAttributesSpread);
        }, exception => logger.LogError(exception, "Product model scan failed"), stoppingToken, "product-model-scan");

    // SIPARIS-STOK-9: a few minutes after start (after a deploy, the claims the previous code wrote while it migrated) and
    // then every six hours, return claims whose Returns page card columns are missing or differ from the rule are written
    // again (ReturnCardColumns.RepairAsync), so a write that bypassed the save hook heals. Until then the page computes
    // that tenant's cards as before. It writes nothing else and sends nothing to a marketplace.
    internal Task RunReturnCardColumnsRepairAsync(CancellationToken stoppingToken) =>
        RunPeriodicAsync(TimeSpan.FromMinutes(3), TimeSpan.FromHours(6), async token =>
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MarketplaceHub.Infrastructure.Persistence.AppDbContext>();
            var (claims, written, lost) = await MarketplaceHub.Infrastructure.Persistence.ReturnCardColumns.RepairAsync(db, token);
            logger.LogInformation("Return card columns repair: {Claims} claim(s) read, {Written} written, {Lost} changed meanwhile and left to their own save", claims, written, lost);
            // A tenant still off the columns has its Returns page computed the slow way until the next pass.
            foreach (var tenantId in await MarketplaceHub.Infrastructure.Persistence.ReturnCardColumns.StaleTenantsAsync(db, token))
                logger.LogWarning("Return card columns are still missing or stale for tenant {TenantId} after the repair pass; its Returns page reads every claim until they are right", tenantId);
        }, exception => logger.LogError(exception, "Return card columns repair failed"), stoppingToken, "return-card-columns");

    // Garanti Süresi (15 Nov 2026): two minutes after start and then daily, the cards on sale or closed whose warranty is
    // empty are counted and warned about (ProductWarranty.CountEmptyAsync), since one means some writer empties the
    // warranty of a card that is not a draft. Nothing is written (KATALOG-14 D5 step B2b retired the one-time repair).
    internal Task RunProductWarrantyRepairAsync(CancellationToken stoppingToken) =>
        RunPeriodicAsync(TimeSpan.FromMinutes(2), TimeSpan.FromHours(24), async token =>
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MarketplaceHub.Infrastructure.Persistence.AppDbContext>();
            var empty = await MarketplaceHub.Infrastructure.Persistence.ProductWarranty.CountEmptyAsync(db, token);
            if (empty > 0)
                logger.LogWarning("Product warranty check: {Count} card(s) on sale or closed have an empty Garanti Süresi; they are left as they are (a marketplace send of them stops with WARRANTY_REQUIRED)", empty);
        }, exception => logger.LogError(exception, "Product warranty check failed"), stoppingToken, "product-warranty");

    // Trendyol passivates a webhook whose deliveries keep failing (for example while the server is
    // off at night). Shortly after start and then hourly, registered webhooks found passive are
    // reactivated; the startup recovery's incremental reads cover what was missed meanwhile.
    internal Task RunWebhookUpkeepAsync(CancellationToken stoppingToken) =>
        RunPeriodicAsync(TimeSpan.FromMinutes(1), TimeSpan.FromHours(1), async token =>
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var notifications = scope.ServiceProvider.GetRequiredService<IInstantNotificationService>();
            var reactivated = await notifications.ReactivatePassiveAsync(token);
            if (reactivated > 0) logger.LogInformation("Reactivated {Count} passive marketplace webhook(s)", reactivated);
            var retried = await notifications.RetryConnectionWebhooksAsync(token);
            if (retried > 0) logger.LogInformation("Closed or reopened {Count} webhook(s) of passive or reactivated connections", retried);
        }, exception => logger.LogError(exception, "Webhook upkeep pass failed"), stoppingToken, "webhook-upkeep");

    // Every two minutes, marketplace actions whose outcome is still open get a verification job.
    internal Task RunExternalEffectSweepAsync(CancellationToken stoppingToken) =>
        RunPeriodicAsync(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), async token =>
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var changed = await scope.ServiceProvider.GetRequiredService<ExternalEffectSweep>().SweepAsync(token);
            if (changed > 0) logger.LogInformation("External effect sweep queued or closed {Count} open marketplace action(s)", changed);
            // The background runs' items whose job ended without closing them, and their runs (BackgroundRunSweep): a scope and
            // a failure of their own (logged under their own name), so a fault there never fails the effect sweep.
            try
            {
                await using var runScope = scopeFactory.CreateAsyncScope();
                var settled = await BackgroundRunSweep.SweepAsync(runScope.ServiceProvider.GetRequiredService<AppDbContext>(), TimeProvider.System, token);
                if (settled > 0) logger.LogInformation("Background run sweep closed or ended {Count} item(s) or run(s)", settled);
            }
            catch (Exception exception) when (DatabaseFaults.IsStoreFault(exception))
            {
                logger.LogError(exception, "Background run sweep failed");
            }
            // The result of a person's marketplace send no browser told (RunningSendNotices): the same, a scope and a failure of
            // its own.
            try
            {
                await using var sendScope = scopeFactory.CreateAsyncScope();
                var told = await RunningSendNotices.RaiseAsync(sendScope.ServiceProvider.GetRequiredService<AppDbContext>(), DateTimeOffset.UtcNow, token);
                if (told > 0) logger.LogInformation("Send end notices: {Count} bell notice(s) written", told);
            }
            catch (Exception exception) when (DatabaseFaults.IsStoreFault(exception))
            {
                logger.LogError(exception, "Send end notices failed");
            }
        }, exception => logger.LogError(exception, "External effect sweep failed"), stoppingToken, "external-effect-sweep");

    // Queue phase 1A, item 4: every minute the jobs that stopped (DEAD, MANUAL_REVIEW, BLOCKED for a day) raise one bell
    // notification per connection, job type, error code and day (and per invoice for a submission or status read; JobFailureAlerts), at most 30 a tenant and day (10 more of invoices) plus one
    // summary. Worker:JobFailureAlerts:Enabled (appsettings.json, true) false stops it, read at worker start, so turning it
    // off is a release (docs/RUNBOOK-GERI-ALMA.md); Worker:JobFailureAlerts:LookbackMinutes (360, 10..1440) is how far back a
    // pass looks, so a worker that was down catches up.
    internal Task RunJobFailureAlertsAsync(CancellationToken stoppingToken)
    {
        var lookback = TimeSpan.FromMinutes(Math.Clamp(configuration.GetValue("Worker:JobFailureAlerts:LookbackMinutes", 360), 10, 1440));
        return RunPeriodicAsync(TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), async token =>
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var raised = await JobFailureAlerts.RaiseAsync(db, DateTimeOffset.UtcNow, lookback, token);
            if (raised > 0) logger.LogInformation("Job failure alerts: {Raised} bell notification(s) raised", raised);
        }, exception => logger.LogError(exception, "Job failure alert pass failed"), stoppingToken, "job-failure-alerts");
    }

    // Phone notifications: every 15 seconds the server's new notices of the pushed kinds go to the phones of the people who see
    // them in the bell, once each (PushSender). Without an installed APNs key it does nothing. Worker:Push:Enabled false stops
    // it (read at worker start).
    internal Task RunPushNotificationsAsync(CancellationToken stoppingToken) =>
        RunPeriodicAsync(TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15), async token =>
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var result = await scope.ServiceProvider.GetRequiredService<PushSender>().RunPassAsync(token);
            if (result.Queued + result.Sent + result.Dropped > 0)
                logger.LogInformation("Push notifications: {Claimed} new notice(s), {Queued} push(es) made, {Sent} sent, {Dropped} given up", result.Claimed, result.Queued, result.Sent, result.Dropped);
        }, exception => logger.LogError(exception, "Push notification pass failed"), stoppingToken, "push-notifications");
}
