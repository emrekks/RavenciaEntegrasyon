using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using static MarketplaceHub.Infrastructure.Persistence.MarketplaceConnectionService;

namespace MarketplaceHub.Infrastructure.Persistence;

// The connection's sync policy screen and its switches (split out of MarketplaceConnectionService, 19 Dec 2026): the policy
// rows with their cadence and coverage, one policy change, and the external write group switched together. Statements,
// checks and saves are those the service ran; MarketplaceConnectionService answers the interface through it.
internal sealed class ConnectionSyncPolicies(AppDbContext db, TimeProvider timeProvider, IConfiguration configuration)
{
    // Kargo Bilgisi Takibi: Trendyol's own flow (ScheduledJobProducer.PolicyCatalog), saved like the others there (B13-2).
    private const string CargoInfo = "ORDER_CARGO_INFO";

    private static readonly HashSet<string> ResourceTypes = new(StringComparer.Ordinal) { "ORDERS", "ORDER_RECOVERY", "ORDER_LIFECYCLE",
        "ORDER_RECONCILE_SHORT", "ORDER_RECONCILE_MEDIUM", "ORDER_RECONCILE_DAILY", "ORDER_INVOICE_RECONCILIATION", "RETURNS", "RETURN_LIFECYCLE",
        "RETURN_RECONCILE_SHORT", "RETURN_RECONCILE_MEDIUM", "RETURN_RECONCILE_DAILY", "STOCK_RECONCILE_SHORT", "STOCK_RECONCILE_MEDIUM",
        "STOCK_RECONCILE_DAILY", "REFERENCE_DATA", "QUESTIONS", "FINANCE", CargoInfo, MarketplaceExternalWritePolicies.Price,
        MarketplaceExternalWritePolicies.Stock, MarketplaceExternalWritePolicies.Shipment, MarketplaceExternalWritePolicies.Return,
        MarketplaceExternalWritePolicies.Manual, ListingVerificationPolicy.ResourceType };

    public async Task<ServiceResult<IReadOnlyList<SyncPolicyView>>> SyncPoliciesAsync(Guid tenantId, Guid id, CancellationToken cancellationToken)
    {
        var marketplaceCodes = PlatformProfile.MarketplaceCodes;
        var connection = await db.PlatformConnections.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id && x.Status != "DELETED" && marketplaceCodes.Contains(x.PlatformCode), cancellationToken);
        if (connection is null) return NotFound<IReadOnlyList<SyncPolicyView>>();
        var externalWritesEnabled = WritesEnabled(connection.SettingsJson);
        var policies = await db.ConnectionSyncPolicies.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == id && x.ResourceType != "PRODUCTS" && x.ResourceType != "PRODUCT_WRITE"
                && x.ResourceType != "PRICE_STOCK_WRITE")
            .OrderBy(x => x.ResourceType).ToListAsync(cancellationToken);
        var cursors = await db.SyncCursors.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == id).ToListAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        // The jobs still on their way: a blocked one has stopped and is listed with the problems, so it neither counts nor dates the queue.
        var openJobStatuses = new[] { JobStatus.Pending, JobStatus.Leased, JobStatus.RetryScheduled };
        var connectionBacklog = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == id && openJobStatuses.Contains(x.Status))
            .GroupBy(job => new { job.TenantId, job.ConnectionId })
            .Select(group => new
            {
                Count = group.Count(),
                OldestCreatedAt = group.Min(job => job.CreatedAt)
            })
            .SingleOrDefaultAsync(cancellationToken);
        var manualReviewCount = await db.IntegrationJobs.AsNoTracking()
            .CountAsync(x => x.TenantId == tenantId && x.ConnectionId == id && x.Status == JobStatus.ManualReview, cancellationToken);
        var deadJobCutoff = now.AddHours(-24);
        var deadJobCount24h = await db.IntegrationJobs.AsNoTracking()
            .CountAsync(x => x.TenantId == tenantId && x.ConnectionId == id && x.Status == JobStatus.Dead && x.CompletedAt >= deadJobCutoff, cancellationToken);
        var delayedAfter = TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("MarketplaceSync:Health:DelayedAfterSeconds", 120), 30, 86_400));
        var degradedAfter = TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("MarketplaceSync:Health:DegradedAfterSeconds", 300), (int)delayedAfter.TotalSeconds + 1, 172_800));
        var offlineAfter = TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("MarketplaceSync:Health:OfflineAfterSeconds", 900), (int)degradedAfter.TotalSeconds + 1, 604_800));
        var cursorStalledAfter = TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("MarketplaceSync:Health:CursorStalledAfterSeconds", 900), 60, 604_800));
        var recoveryGapWarning = TimeSpan.FromDays(Math.Clamp(configuration.GetValue("MarketplaceSync:Health:RecoveryGapWarningDays", 70), 1, 90));
        var recoveryGapCritical = TimeSpan.FromDays(Math.Clamp(configuration.GetValue("MarketplaceSync:Health:RecoveryGapCriticalDays", 80), (int)recoveryGapWarning.TotalDays + 1, 120));
        // With healthy notifications the scheduler polls orders less often; health is judged by that cadence.
        var webhookHealthy = await ScheduledJobProducer.WebhookHealthyAsync(db, tenantId, id, now, cancellationToken);
        var inputs = await CadenceInputsAsync(tenantId, id, connection.PlatformCode, connection.SettingsJson, policies.Select(x => x.ResourceType).ToArray(), webhookHealthy, cancellationToken);
        // Pazarama's, PTT AVM's and Shopify's open-order status scan is queued only while a package is open
        // (ScheduledJobProducer.LifecycleFollowsOpenPackagesOnly): with none open it waits, it is not late (live 2 Dec 2026:
        // Pazarama's showed "Güncelleme gecikti" for 13 days after its last package was delivered).
        var lifecycleWaitsForPackages = ScheduledJobProducer.LifecycleFollowsOpenPackagesOnly(MarketplaceJobTypes.ForPlatform(connection.PlatformCode, MarketplaceJobTypes.OrderStatusSync))
            && policies.Any(x => x.ResourceType == "ORDER_LIFECYCLE" && x.Enabled)
            && !await ScheduledJobProducer.OpenPackagesExistAsync(db, tenantId, id, cancellationToken);
        var retiredStockOn = policies.Any(x => x.Enabled && ScheduledJobProducer.IsRetiredStockPolicy(x.ResourceType));
        // The stock retry is not queued while a stock or price job of the connection is open (ScheduledJobProducer: one job of a lane at a
        // time), so it waits behind a send the marketplace has not answered yet. Live 31 Dec 2026: such a send took 5 minutes, the retry
        // began 6 minutes after its turn and the card said "1 akış gecikti" (gaps over 18 minutes: 17 in 14 days, 25 minutes at most).
        var openJobTypes = policies.Any(x => x.ResourceType == ScheduledJobProducer.StockRetryPolicy)
            ? await db.IntegrationJobs.AsNoTracking().ExcludingInlineRuns()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == id && openJobStatuses.Contains(x.Status))
                .Select(x => x.JobType).Distinct().ToListAsync(cancellationToken)
            : [];
        var stockLaneBusy = openJobTypes.Any(x => MarketplaceSyncExecutionLock.GroupFor(x) == MarketplaceSyncExecutionLock.GroupFor(MarketplaceJobTypes.StockReconciliation));
        var referenceResources = ScheduledJobProducer.ScheduledReferenceResources(connection.PlatformCode);
        var coverageInputs = new CoverageInputs(
            connection.PlatformCode == PlatformCodes.Trendyol && policies.Any(x => x.ResourceType == "FINANCE")
                ? await db.MarketplaceFinanceSyncStates.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == id, cancellationToken)
                : null,
            policies.Any(x => x.ResourceType == "REFERENCE_DATA")
                ? await db.ReferenceSnapshots.AsNoTracking()
                    .Where(x => x.TenantId == tenantId && x.ConnectionId == id && referenceResources.Contains(x.ResourceType) && x.ScopeExternalId == "" && x.IsCurrent)
                    .GroupBy(x => x.ResourceType)
                    .Select(group => new { ResourceType = group.Key, FetchedAt = group.Max(x => x.FetchedAt) })
                    .ToDictionaryAsync(x => x.ResourceType, x => x.FetchedAt, cancellationToken)
                : new Dictionary<string, DateTimeOffset>());
        var rows = policies.Select(x =>
        {
            var cursor = PolicyCursor(x.ResourceType, cursors);
            // The interval the scheduler keeps this pass, worked out as ScheduledJobProducer does.
            var cadence = CadenceView(x, connection.PlatformCode, connection.Environment, inputs, now);
            // Health keeps judging by the interval without the test-environment floor, as it did before.
            var intervalSeconds = cadence is null ? x.IntervalSeconds
                : SyncCadencePolicy.EffectiveSeconds(connection.PlatformCode, x.ResourceType, null, x.IntervalSeconds, x.IdleBackoffEnabled,
                    x.IdleIntervalSeconds, inputs.WebhookHealthy, inputs.LastQuestionAt, now, inputs.HasOpenReturns, inputs.LastNewReturnAt);
            // Health allows for the longest interval a question or return read can stretch to, not this pass's step.
            if (x.IdleBackoffEnabled && x.ResourceType is "QUESTIONS" or "RETURNS")
                intervalSeconds = Math.Max(intervalSeconds, SyncCadencePolicy.IdleSeconds(connection.PlatformCode, x.ResourceType, intervalSeconds, x.IdleIntervalSeconds));
            var expectedCadence = TimeSpan.FromSeconds(Math.Max(0, intervalSeconds) + Math.Max(0, x.JitterSeconds));
            var health = MarketplaceSyncHealthPolicy.Classify(
                cursor?.LastSuccessAt,
                now,
                delayedAfter,
                degradedAfter,
                offlineAfter,
                cursor?.ConsecutiveFailureCount ?? 0,
                cursor?.LastFailedCount ?? 0,
                expectedCadence,
                Coverage(x.ResourceType, connection.PlatformCode, cursor, cursors, coverageInputs, expectedCadence, Math.Max(0, intervalSeconds))).ToString().ToUpperInvariant();
            // A write policy is a permission switch, not a scheduled read: it has no cursor to judge.
            if (MarketplaceExternalWritePolicies.IsPermissionPolicy(x.ResourceType)) health = "PERMISSION";
            else if (inputs.StockReconcileHeld && ScheduledJobProducer.IsStockReconcilePolicy(x.ResourceType)) health = "PAUSED_WRITES_OFF";
            // Waiting for its turn, not late. Only the age is excused, up to the OFFLINE limit: a failed run and a lane that never frees still show.
            else if (stockLaneBusy && x.ResourceType == ScheduledJobProducer.StockRetryPolicy && cursor is { ConsecutiveFailureCount: 0, LastFailedCount: 0 }
                && health is "DELAYED" or "DEGRADED") health = "HEALTHY";
            // The open-return scan is not queued while no claim is open (ScheduledJobProducer): held, not late.
            else if (x.ResourceType == "RETURN_LIFECYCLE" && x.Enabled && !inputs.HasOpenReturns && (cursor?.ConsecutiveFailureCount ?? 0) == 0) health = "PAUSED_NO_OPEN_RETURNS";
            else if (x.ResourceType == "ORDER_LIFECYCLE" && lifecycleWaitsForPackages && (cursor?.ConsecutiveFailureCount ?? 0) == 0) health = "PAUSED_NO_OPEN_PACKAGES";
            var cursorProgress = MarketplaceCursorProgressPolicy.Classify(
                cursor?.LastSuccessAt,
                cursor?.LastCursorAdvancedAt,
                cursor?.CursorStagnantSince,
                cursor?.LastReceivedCount ?? 0,
                now,
                expectedCadence,
                cursorStalledAfter).ToString().ToUpperInvariant();
            var gap = MarketplaceSyncHealthPolicy.RecoveryGap(cursor?.LastModifiedWatermark, now, recoveryGapWarning, recoveryGapCritical);
            var requiresExternalWrites = MarketplaceSyncPolicyRules.RequiresExternalWrites(x.ResourceType);
            // The stock retry row shows what the scheduler runs: on while a retired row stands in for it (StockRetryEnabled).
            var enabled = x.ResourceType == ScheduledJobProducer.StockRetryPolicy ? ScheduledJobProducer.StockRetryEnabled(x.Enabled, x.UserDefined, retiredStockOn) : x.Enabled;
            var effectiveEnabled = enabled && (!requiresExternalWrites || externalWritesEnabled);
            return new SyncPolicyView(x.Id, x.ResourceType, x.IntervalSeconds, x.OverlapSeconds, x.JitterSeconds, effectiveEnabled, x.Version,
                cursor?.LastSuccessAt, cursor?.LastModifiedWatermark, health, cursor?.LastAttemptAt, cursor?.ConsecutiveFailureCount ?? 0,
                cursor?.LastRequestCount ?? 0, cursor?.LastReceivedCount ?? 0, cursor?.LastChangedCount ?? 0, cursor?.LastInsertedCount ?? 0,
                cursor?.LastUpdatedCount ?? 0, cursor?.LastSkippedCount ?? 0, cursor?.LastFailedCount ?? 0, cursor?.LastRetryCount ?? 0,
                cursor?.LastRateLimitCount ?? 0, gap.Status, gap.Days, requiresExternalWrites, cursor?.LastDurationMs, connectionBacklog?.Count ?? 0,
                connectionBacklog?.OldestCreatedAt, manualReviewCount, deadJobCount24h, cursor?.LastCursorAdvancedAt, cursor?.CursorStagnantSince,
                cursorProgress, cadence);
        }).ToList();
        return ServiceResult<IReadOnlyList<SyncPolicyView>>.Ok(rows);
    }

    public async Task<ServiceResult<SyncPolicyView>> UpsertSyncPolicyAsync(Guid tenantId, Guid id, string resourceType, long? expectedVersion,
        UpdateSyncPolicyCommand command, CancellationToken cancellationToken, bool elevated = true, Guid? actorUserId = null)
    {
        var staged = await StageSyncPolicyAsync(tenantId, id, resourceType, expectedVersion, command, cancellationToken, elevated, actorUserId);
        if (staged.Error is { } error) return new(null, error);
        var (policy, connection, switchedOn, _) = staged.Value!;
        AuditSwitch(staged.Value!, actorUserId);
        // B: an automatic price or stock write switched on never sends what changed while it was off; every offer of
        // the connection counts as sent at its current values, committed with the switch.
        await AutomaticPriceStockWrites.SaveWithBaselineAsync(db, tenantId, id, connection.PlatformCode, switchedOn && AutomaticPriceStockWrites.IsAutomaticWritePolicy(policy.ResourceType), cancellationToken, actorUserId, timeProvider.GetUtcNow());
        return ServiceResult<SyncPolicyView>.Ok(await StagedViewAsync(staged.Value!, cancellationToken));
    }

    // The automatic price/stock pair (or any other set of write switches of one connection) switched together: every
    // If-Match is checked and every policy saved in one transaction, so either all change or none does (18 Nov: two
    // parallel PUTs each took the baseline over the same offers and one failed, leaving the pair half open).
    public async Task<ServiceResult<IReadOnlyList<SyncPolicyView>>> UpdateExternalWriteGroupAsync(Guid tenantId, Guid id, UpdateExternalWriteGroupCommand command, CancellationToken cancellationToken, bool elevated = true, Guid? actorUserId = null)
    {
        var items = command.Policies ?? [];
        var resourceTypes = items.Select(x => x.ResourceType?.Trim().ToUpperInvariant() ?? string.Empty).ToArray();
        if (items.Count == 0 || items.Count > 4 || resourceTypes.Distinct(StringComparer.Ordinal).Count() != resourceTypes.Length || !resourceTypes.All(MarketplaceExternalWritePolicies.IsPermissionPolicy))
            return Invalid<IReadOnlyList<SyncPolicyView>>("policies", "Grup yalnız bu bağlantının dış yazma akışlarını, her birini bir kez içermelidir.");
        if (!elevated)
            return ServiceResult<IReadOnlyList<SyncPolicyView>>.Fail("PERMISSION_DENIED", "Dış yazma akışlarını yalnız sahip veya yönetici değiştirebilir.", 403);
        var staged = new List<StagedSyncPolicy>(items.Count);
        foreach (var (item, resourceType) in items.Zip(resourceTypes))
        {
            // A switch keeps the cadence it has; a group change only turns the flows on or off.
            var current = await db.ConnectionSyncPolicies.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == id && x.ResourceType == resourceType)
                .Select(x => new { x.IntervalSeconds, x.OverlapSeconds, x.JitterSeconds }).SingleOrDefaultAsync(cancellationToken);
            if (current is null) { db.ChangeTracker.Clear(); return NotFound<IReadOnlyList<SyncPolicyView>>(); }
            var change = new UpdateSyncPolicyCommand(current.IntervalSeconds, current.OverlapSeconds, current.JitterSeconds, command.Enabled);
            var result = await StageSyncPolicyAsync(tenantId, id, resourceType, item.Version, change, cancellationToken, elevated, actorUserId);
            if (result.Error is { } error) { db.ChangeTracker.Clear(); return new(null, error); }
            staged.Add(result.Value!);
        }
        var connection = staged[0].Connection;
        foreach (var switched in staged) AuditSwitch(switched, actorUserId);
        await AutomaticPriceStockWrites.SaveWithBaselineAsync(db, tenantId, id, connection.PlatformCode,
            staged.Any(x => x.SwitchedOn && AutomaticPriceStockWrites.IsAutomaticWritePolicy(x.Policy.ResourceType)), cancellationToken, actorUserId,
            timeProvider.GetUtcNow());
        var views = new List<SyncPolicyView>(staged.Count);
        foreach (var value in staged) views.Add(await StagedViewAsync(value, cancellationToken));
        return ServiceResult<IReadOnlyList<SyncPolicyView>>.Ok(views);
    }

    private sealed record StagedSyncPolicy(ConnectionSyncPolicy Policy, PlatformConnection Connection, bool SwitchedOn, string? IdleKind)
    {
        // Turned on or off by this save (not a save that leaves the switch as it was).
        public bool Switched { get; init; }
    }

    public const string WriteSwitchedAuditAction = "EXTERNAL_WRITE_POLICY_SWITCHED";

    // L12-01: who turned a write permission (price, stock, shipment, return, PTT AVM manual) on or off, and when; saved with it.
    private void AuditSwitch(StagedSyncPolicy staged, Guid? actorUserId)
    {
        var (policy, connection, _, _) = staged;
        if (!staged.Switched || !MarketplaceExternalWritePolicies.IsPermissionPolicy(policy.ResourceType)) return;
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = policy.TenantId,
            ActorUserId = actorUserId,
            Action = WriteSwitchedAuditAction,
            TargetType = "PlatformConnection",
            TargetId = connection.Id.ToString("D"),
            Reason = $"{connection.PlatformCode}: {policy.ResourceType} {(policy.Enabled ? "açıldı" : "kapatıldı")}.",
            CorrelationId = $"write-policy:{connection.Id:N}",
            CreatedAt = timeProvider.GetUtcNow()
        });
    }

    private async Task<SyncPolicyView> StagedViewAsync(StagedSyncPolicy staged, CancellationToken cancellationToken)
    {
        var (policy, connection, _, idleKind) = staged;
        var now = timeProvider.GetUtcNow();
        var webhookHealthy = idleKind is SyncCadencePolicy.IdleWebhook or SyncCadencePolicy.IdleReturns && await ScheduledJobProducer.WebhookHealthyAsync(db, policy.TenantId, policy.ConnectionId, now, cancellationToken);
        var inputs = await CadenceInputsAsync(policy.TenantId, policy.ConnectionId, connection.PlatformCode, connection.SettingsJson, [policy.ResourceType], webhookHealthy, cancellationToken);
        return Map(policy) with { Cadence = CadenceView(policy, connection.PlatformCode, connection.Environment, inputs, now) };
    }

    // Checks one policy change and applies it to the tracked entity without saving.
    private async Task<ServiceResult<StagedSyncPolicy>> StageSyncPolicyAsync(Guid tenantId, Guid id, string resourceType, long? expectedVersion, UpdateSyncPolicyCommand command, CancellationToken cancellationToken, bool elevated, Guid? actorUserId)
    {
        var normalized = resourceType.Trim().ToUpperInvariant();
        // A write switch (price, stock, shipment, return, PTT AVM manual) is a permission like the master external-write
        // switch, so it is the owner's or an administrator's to change (YENİ-03), in either direction.
        if (!elevated && MarketplaceExternalWritePolicies.IsPermissionPolicy(normalized))
            return ServiceResult<StagedSyncPolicy>.Fail("PERMISSION_DENIED", "Dış yazma akışlarını yalnız sahip veya yönetici değiştirebilir.", 403);
        if (normalized == "PRODUCTS") return ServiceResult<StagedSyncPolicy>
            .Fail("PRODUCT_SYNC_MANUAL_ONLY", "Ürün çekimi yalnızca panelden manuel başlatılabilir.", 422);
        if (!ResourceTypes.Contains(normalized)) return Invalid<StagedSyncPolicy>("resourceType",
            "Bu bağlantı için desteklenen sync resource türü değil.");
        var minimumInterval = MarketplaceExternalWritePolicies.IsPermissionPolicy(normalized) ? 0 : 30;
        var maximumInterval = MarketplaceExternalWritePolicies.IsPermissionPolicy(normalized) ? 86_400 : ScheduledOrderPollingCadencePolicy.MaximumIntervalSeconds;
        if (!command.ResetToDefault
            && (command.IntervalSeconds < minimumInterval || command.IntervalSeconds > maximumInterval
                || command.OverlapSeconds is < 0 or > 1_209_599
                || command.JitterSeconds is < 0 or > 3_600)) return Invalid<StagedSyncPolicy>("interval",
            MarketplaceExternalWritePolicies.IsPermissionPolicy(normalized) ? "Dış yazma sıklığı anında veya 30 saniye-24 saat arasında olmalıdır."
            : "Sync aralığı 30 saniye-72 saat, overlap 0-14 gün ve jitter 0-1 saat arasında olmalıdır.");
        var connection = await db.PlatformConnections.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id && x.Status != "DELETED"
                && (x.PlatformCode == PlatformCodes.Trendyol || x.PlatformCode == PlatformCodes.Shopify || x.PlatformCode == PlatformCodes.Hepsiburada || x.PlatformCode == PlatformCodes.N11
                    || x.PlatformCode == PlatformCodes.Pazarama || x.PlatformCode == PlatformCodes.PttAvm),
                cancellationToken);
        if (connection is null) return NotFound<StagedSyncPolicy>();
        if (!ActiveIntegrationScope.Contains(connection.PlatformCode)) return Deferred<StagedSyncPolicy>();
        if (normalized == MarketplaceExternalWritePolicies.Manual && connection.PlatformCode != PlatformCodes.PttAvm) return Invalid<StagedSyncPolicy>("resourceType", "Bu bağlantı için desteklenen sync resource türü değil.");
        // Only a flow the scheduler opened for the connection (Trendyol's) is saved, never a new row on another marketplace.
        if (normalized == CargoInfo && expectedVersion is null) return Invalid<StagedSyncPolicy>("resourceType", "Bu bağlantı için desteklenen sync resource türü değil.");
        if (command.Enabled && MarketplaceSyncPolicyRules.RequiresExternalWrites(normalized) && !WritesEnabled(connection.SettingsJson))
            return ServiceResult<StagedSyncPolicy>.Fail("EXTERNAL_WRITES_DISABLED", "Dış yazma kapalıyken bu otomatik akış açılamaz.", 422);
        // A new store's price and stock switches are on already, but rest until its first reads are done (FirstSendStates): switching one off calls
        // the first send off, switching one on by hand would send half-read stock. Switched on again (below) it waits for the reads as before.
        if (AutomaticPriceStockWrites.IsAutomaticWritePolicy(normalized) && FirstSendStates.Waits(connection.FirstSendState))
        {
            if (command.Enabled) return ServiceResult<StagedSyncPolicy>.Fail(FirstSendPolicy.WaitsCode, FirstSendPolicy.WaitsMessage, 409);
            await SwitchFirstSendAsync(connection, FirstSendStates.Off, actorUserId, cancellationToken);
        }
        if (command.Enabled && connection.PlatformCode == PlatformCodes.Hepsiburada)
        {
            var requiredCapability = normalized switch
            {
                MarketplaceExternalWritePolicies.Price => MarketplaceCapabilities.PriceWrite,
                MarketplaceExternalWritePolicies.Stock => MarketplaceCapabilities.InventoryWrite,
                MarketplaceExternalWritePolicies.Shipment => MarketplaceCapabilities.ShipmentWrite,
                MarketplaceExternalWritePolicies.Return => MarketplaceCapabilities.ReturnWrite,
                _ => null
            };
            if (requiredCapability is not null && !await HasVerifiedWriteEvidenceAsync(connection, cancellationToken, requiredCapability))
                return ServiceResult<StagedSyncPolicy>.Fail("EXTERNAL_WRITE_EVIDENCE_REQUIRED", "Bu pazaryerine yazma açılamadı: bu mağaza için yazmanın pazaryerinin test ortamında doğrulanmış olması gerekir.", 422);
        }
        if (command.Enabled && AutomaticPriceStockWrites.IsAutomaticWritePolicy(normalized) && connection.FirstSendState == FirstSendStates.Off)
        {
            await SwitchFirstSendAsync(connection, FirstSendStates.Orders, actorUserId, cancellationToken);
            command = command with { Enabled = false };
        }
        var defaults = ScheduledJobProducer.DefaultPolicyValues(configuration, connection.PlatformCode, normalized);
        var policy = await db.ConnectionSyncPolicies.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == id && x.ResourceType == normalized, cancellationToken);
        var isNew = policy is null;
        // The cadence a user saves is kept as it is and must lie within the marketplace's bounds (SyncCadencePolicy).
        // A save that keeps the interval it had (switching the flow on or off) is not checked again.
        var bounds = SyncCadencePolicy.For(connection.PlatformCode, normalized);
        if (!command.ResetToDefault && bounds is not null && (isNew || policy!.IntervalSeconds != command.IntervalSeconds)
            && (command.IntervalSeconds < bounds.MinimumSeconds || command.IntervalSeconds > bounds.MaximumSeconds))
            return Invalid<StagedSyncPolicy>("intervalSeconds", $"Bu akışın sıklığı {CadenceText(bounds.MinimumSeconds)} ile {CadenceText(bounds.MaximumSeconds)} arasında olmalıdır. {bounds.Basis}");
        // How often a marketplace is read is the installation's to give, not the workspace's to take (plan 5.4): outside its own workspace a save
        // only switches the flow on or off; a flow it has no row for yet starts at the installation's own values.
        var paced = policy is null ? command.ResetToDefault || defaults != (command.IntervalSeconds, command.OverlapSeconds, command.JitterSeconds) || command.IdleBackoffEnabled == false || command.IdleIntervalSeconds is > 0
            : ChangesCadence(command, policy);
        if (paced && !await HostWorkspace.IsHostAsync(db, tenantId, cancellationToken))
            return ServiceResult<StagedSyncPolicy>.Fail(CadenceLockedCode, CadenceLockedMessage, 403);
        var idleKind = SyncCadencePolicy.IdleKind(connection.PlatformCode, normalized);
        if (!command.ResetToDefault && command.IdleIntervalSeconds is > 0 and var idle)
        {
            if (idleKind is null || bounds is null) return Invalid<StagedSyncPolicy>("idleIntervalSeconds", "Bu akışta seyrekleşme yok.");
            if (idle < command.IntervalSeconds || idle > bounds.MaximumSeconds)
                return Invalid<StagedSyncPolicy>("idleIntervalSeconds", $"Seyrek sıklık, akışın sıklığı ({CadenceText(command.IntervalSeconds)}) ile {CadenceText(bounds.MaximumSeconds)} arasında olmalıdır.");
        }
        if (policy is null)
        {
            if (expectedVersion is not null) return NotFound<StagedSyncPolicy>();
            policy = new ConnectionSyncPolicy
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                ConnectionId = id,
                ResourceType = normalized,
                Version = 1
            };
            db.ConnectionSyncPolicies.Add(policy);
        }
        else
        {
            if (expectedVersion is null) return ServiceResult<StagedSyncPolicy>
            .Fail("PRECONDITION_REQUIRED", "Senkronizasyon ayarının sürümü gönderilmedi; sayfayı yenileyip yeniden deneyin.", 428);
            if (policy.Version != expectedVersion) return Precondition<StagedSyncPolicy>(policy.Version); policy.BumpVersion();
        }
        // Only a save that changes the cadence makes the policy the user's own (the scheduler then never upgrades it
        // to a newer default); a reset puts the default back and lets later defaults reach it again.
        var saved = command.ResetToDefault && defaults is { } reset ? reset : (command.IntervalSeconds, command.OverlapSeconds, command.JitterSeconds);
        var current = isNew ? defaults : (policy.IntervalSeconds, policy.OverlapSeconds, policy.JitterSeconds);
        policy.UserDefined = !command.ResetToDefault && ScheduledJobProducer.MarksUserDefined(!isNew && policy.UserDefined, current, saved);
        // The stock retry row, once saved (also a switch or a reset), is the user's own: the retired rows no longer stand in
        // for it (ScheduledJobProducer.StockRetryEnabled).
        if (normalized == ScheduledJobProducer.StockRetryPolicy) policy.UserDefined = true;
        if (command.ResetToDefault) { policy.IdleBackoffEnabled = true; policy.IdleIntervalSeconds = null; }
        else
        {
            if (command.IdleBackoffEnabled is { } idleEnabled) policy.IdleBackoffEnabled = idleEnabled;
            if (command.IdleIntervalSeconds is { } idleSeconds) policy.IdleIntervalSeconds = idleSeconds > 0 ? idleSeconds : null;
        }
        var switchedOn = command.Enabled && (isNew || !policy.Enabled);
        var switched = switchedOn || !command.Enabled && !isNew && policy.Enabled;
        policy.IntervalSeconds = saved.Item1; policy.OverlapSeconds = saved.Item2; policy.JitterSeconds = saved.Item3; policy.Enabled = command.Enabled;
        // The moment the flow was switched on (OrderReadStallPolicy counts a stalled read from it, review B1, 7 Dec 2026).
        if (switchedOn) policy.EnabledAt = timeProvider.GetUtcNow();
        return ServiceResult<StagedSyncPolicy>.Ok(new(policy, connection, switchedOn, idleKind) { Switched = switched });
    }

    // The price and the stock switch share the one first send: the second of a pair finds it done, and a wait the scheduler moved on meanwhile
    // is still the wait its owner calls off. The caller saves.
    private async Task SwitchFirstSendAsync(PlatformConnection read, string state, Guid? actorUserId, CancellationToken cancellationToken)
    {
        var connection = await db.PlatformConnections.SingleAsync(x => x.TenantId == read.TenantId && x.Id == read.Id, cancellationToken);
        if (state == FirstSendStates.Off ? !FirstSendStates.Waits(connection.FirstSendState) : connection.FirstSendState != FirstSendStates.Off) return;
        (connection.FirstSendState, connection.FirstSendAt) = (state, null);
        connection.BumpVersion();
        NewStoreWrites.Audit(db, connection, state == FirstSendStates.Off ? "otomatik fiyat ve stok gönderimi ilk gönderimden önce kapatıldı" : "otomatik fiyat ve stok gönderimi açıldı (ilk okuma bitince başlar)",
            timeProvider.GetUtcNow(), actorUserId);
    }

    // With the store's own write switch: a send that is starting at this moment has its two rows on, at a shop that keeps its rows (Shopify) too.
    internal async Task CallFirstSendOffAsync(PlatformConnection connection, CancellationToken cancellationToken)
    {
        if (connection.FirstSendState == FirstSendStates.Starting)
            foreach (var row in await db.ConnectionSyncPolicies.Where(x => x.TenantId == connection.TenantId && x.ConnectionId == connection.Id
                && (x.ResourceType == MarketplaceExternalWritePolicies.Price || x.ResourceType == MarketplaceExternalWritePolicies.Stock)).ToListAsync(cancellationToken))
            {
                row.Enabled = false;
                row.BumpVersion();
            }
        (connection.FirstSendState, connection.FirstSendAt) = (FirstSendStates.Off, null);
    }

    public const string CadenceLockedCode = "SYNC_CADENCE_LOCKED";
    public const string CadenceLockedMessage = "Okuma ve gönderme sıklığını yazılımın yöneticisi belirler; buradan akışı yalnız açıp kapatabilirsiniz.";

    // Anything but the switch: the interval, the overlap, the spread, the idle rule or a return to the defaults.
    private static bool ChangesCadence(UpdateSyncPolicyCommand command, ConnectionSyncPolicy policy) =>
        command.ResetToDefault || command.IntervalSeconds != policy.IntervalSeconds || command.OverlapSeconds != policy.OverlapSeconds || command.JitterSeconds != policy.JitterSeconds
        || command.IdleBackoffEnabled is { } idle && idle != policy.IdleBackoffEnabled
        || command.IdleIntervalSeconds is { } seconds && (seconds > 0 ? seconds : (int?)null) != policy.IdleIntervalSeconds;

    // What the scheduler looks at besides the policy: notification health, the last question, open returns and the
    // last new return; each is read only when one of the given policies needs it.
    private sealed record CadenceInputs(bool WebhookHealthy, DateTimeOffset? LastQuestionAt, bool HasOpenReturns, DateTimeOffset? LastNewReturnAt, bool StockReconcileHeld);

    private async Task<CadenceInputs> CadenceInputsAsync(Guid tenantId, Guid connectionId, string platformCode, string settingsJson, IReadOnlyCollection<string> resourceTypes, bool webhookHealthy, CancellationToken cancellationToken)
    {
        // The scheduler queues a stock reconciliation only while the automatic price/stock writes are open
        // (ScheduledJobProducer.EnqueueDueAsync, decision A); otherwise the flow is held, not late.
        var stockReconcileHeld = resourceTypes.Any(ScheduledJobProducer.IsStockReconcilePolicy)
            && !(WritesEnabled(settingsJson) && await AutomaticPriceStockWrites.IsOpenAsync(db, tenantId, connectionId, cancellationToken));
        var lastQuestionAt = resourceTypes.Contains("QUESTIONS")
            ? await db.MarketplaceQuestions.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId).MaxAsync(x => (DateTimeOffset?)x.CreatedAt, cancellationToken)
            : null;
        var returns = resourceTypes.Contains("RETURNS") || resourceTypes.Contains("RETURN_LIFECYCLE");
        var hasOpenReturns = !returns || await ScheduledJobProducer.OpenReturnClaimsExistAsync(db, tenantId, connectionId, platformCode, cancellationToken);
        var lastNewReturnAt = resourceTypes.Contains("RETURNS")
            ? await db.ReturnClaims.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId).MaxAsync(x => (DateTimeOffset?)x.CreatedAt, cancellationToken)
            : null;
        return new CadenceInputs(webhookHealthy, lastQuestionAt, hasOpenReturns, lastNewReturnAt, stockReconcileHeld);
    }

    // The cadence of one policy as the scheduler keeps it (ScheduledJobProducer.EnqueueDueAsync), its bounds and idle rule.
    private SyncCadenceView? CadenceView(ConnectionSyncPolicy policy, string platformCode, string? environment, CadenceInputs inputs, DateTimeOffset now)
    {
        if (SyncCadencePolicy.For(platformCode, policy.ResourceType) is not { } bounds) return null;
        var baseSeconds = Math.Clamp(policy.IntervalSeconds, 30, ScheduledOrderPollingCadencePolicy.MaximumIntervalSeconds);
        var idleKind = SyncCadencePolicy.IdleKind(platformCode, policy.ResourceType);
        var effective = SyncCadencePolicy.EffectiveSeconds(platformCode, policy.ResourceType, environment, baseSeconds, policy.IdleBackoffEnabled,
            policy.IdleIntervalSeconds, inputs.WebhookHealthy, inputs.LastQuestionAt, now, inputs.HasOpenReturns, inputs.LastNewReturnAt);
        var withoutIdle = SyncCadencePolicy.EffectiveSeconds(platformCode, policy.ResourceType, environment, baseSeconds, false, null, false, null, now);
        var withoutStage = SyncCadencePolicy.EffectiveSeconds(platformCode, policy.ResourceType, null, baseSeconds, false, null, false, null, now);
        // A scan the scheduler does not queue at all right now says why instead of an interval.
        var heldReason = policy.ResourceType == "RETURN_LIFECYCLE" && !inputs.HasOpenReturns ? "Açık iade yok"
            : inputs.StockReconcileHeld && ScheduledJobProducer.IsStockReconcilePolicy(policy.ResourceType) ? "Otomatik fiyat/stok yazma kapalı"
            : null;
        return new SyncCadenceView(
            effective,
            ScheduledJobProducer.DefaultPolicyValues(configuration, platformCode, policy.ResourceType)?.IntervalSeconds ?? policy.IntervalSeconds,
            bounds.MinimumSeconds,
            bounds.MaximumSeconds,
            bounds.Basis,
            idleKind,
            policy.IdleBackoffEnabled,
            idleKind is null ? null : SyncCadencePolicy.IdleSeconds(platformCode, policy.ResourceType, baseSeconds, policy.IdleIntervalSeconds),
            SyncCadencePolicy.DefaultIdleSeconds(platformCode, policy.ResourceType),
            effective > withoutIdle,
            withoutIdle > withoutStage,
            heldReason);
    }

    private static string CadenceText(int seconds) =>
        seconds % 86_400 == 0 ? $"{seconds / 86_400} gün"
        : seconds % 3600 == 0 ? $"{seconds / 3600} saat"
        : seconds % 60 == 0 ? $"{seconds / 60} dakika"
        : $"{seconds} saniye";

    internal async Task<bool> HasVerifiedWriteEvidenceAsync(PlatformConnection connection, CancellationToken cancellationToken, params string[] capabilityCodes)
    {
        var capabilities = await db.PlatformCapabilities.AsNoTracking()
            .Where(x => x.TenantId == connection.TenantId && x.ConnectionId == connection.Id && capabilityCodes.Contains(x.Code))
            .ToListAsync(cancellationToken);
        return capabilityCodes.All(code => CapabilityEvidencePolicy.IsVerifiedWriteCapability(capabilities.SingleOrDefault(x => x.Code == code), connection, code));
    }

    private bool WritesEnabled(string settingsJson)
    {
        if (!configuration.GetValue<bool>("FeatureFlags:ExternalWrites")) return false;
        return MarketplaceHub.Application.ConnectionSettings.ExternalWritesEnabled(settingsJson);
    }

    internal async Task DisableExternalWriteAutomationAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        var platformCode = await db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Id == connectionId)
            .Select(x => x.PlatformCode)
            .SingleOrDefaultAsync(cancellationToken);
        var policies = await db.ConnectionSyncPolicies
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Enabled)
            .ToListAsync(cancellationToken);
        // The stock reconcile schedule stays as it is: the scheduler queues it only while the automatic writes are open.
        foreach (var policy in policies.Where(x => MarketplaceExternalWritePolicies.IsPolicy(x.ResourceType)))
        {
            policy.Enabled = false;
            policy.BumpVersion();
        }

        var jobs = (await db.IntegrationJobs
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId
                && (x.JobType == MarketplaceJobTypes.StockReconciliation
                    || x.JobType == MarketplaceJobTypes.PriceInventorySync
                    || x.JobType == MarketplaceJobTypes.StockProjectionDispatch
                    || platformCode == PlatformCodes.Hepsiburada && (x.JobType == MarketplaceJobTypes.ProductCreate || x.JobType == MarketplaceJobTypes.ProductUpdate))
                && (x.Status == JobStatus.Pending || x.Status == JobStatus.RetryScheduled))
            .ToListAsync(cancellationToken)).Where(job => !SentPriceStockJobs.AwaitsAnswer(job)).ToList();
        var now = timeProvider.GetUtcNow();
        foreach (var job in jobs)
            Jobs.JobStateMachine.Cancel(db, job, now, code: null, summary: null, Jobs.JobEvent.None);
        // K2: one "jobs" event for the jobs closed together (a connection may hold many), not one per job.
        Jobs.JobStateMachine.PublishBulk(db, tenantId, now, JobStatus.Cancelled, jobs.Count);
    }

    internal async Task CancelScheduledSyncsAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        var jobs = await db.IntegrationJobs.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId
            && x.JobDedupKey.StartsWith("scheduled:")
            && (x.Status == JobStatus.Pending || x.Status == JobStatus.RetryScheduled)).ToListAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        foreach (var job in jobs)
            Jobs.JobStateMachine.Cancel(db, job, now, code: null, summary: null, Jobs.JobEvent.None);
        Jobs.JobStateMachine.PublishBulk(db, tenantId, now, JobStatus.Cancelled, jobs.Count);
    }
}
