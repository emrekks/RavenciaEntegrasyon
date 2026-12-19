using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// The stored state every write gate of one connection reads: the server's two write flags and Hepsiburada's authentication
// mode (the API and the worker get the same values, compose.production.yaml), the connection, its sync policies, its
// capability records, its full-reconcile schedule, whether its hot order cursor exists, and the order-freshness bound.
internal sealed record WriteGateSnapshot(
    PlatformConnection Connection,
    bool GlobalExternalWrites,
    bool InvoiceDeliveryWrites,
    string? HepsiburadaAuthenticationMode,
    IReadOnlyList<ConnectionSyncPolicy> Policies,
    IReadOnlyList<PlatformCapability> Capabilities,
    FullStockReconcileSchedule? Schedule,
    bool OrderCursorExists,
    int OrderFreshnessMaxWaitSeconds,
    bool HasActiveCredential,
    FullStockReconcileRun? OpenRun = null)
{
    public static async Task<WriteGateSnapshot?> LoadAsync(AppDbContext db, IConfiguration configuration, Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId, cancellationToken);
        if (connection is null) return null;
        var policies = await db.ConnectionSyncPolicies.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId).OrderBy(x => x.Id).ToListAsync(cancellationToken);
        var capabilities = await db.PlatformCapabilities.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId).OrderBy(x => x.Id).ToListAsync(cancellationToken);
        var schedule = await db.FullStockReconcileSchedules.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId).OrderBy(x => x.Id).FirstOrDefaultAsync(cancellationToken);
        var cursor = await db.SyncCursors.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == OrderFreshnessGatePolicy.OrderReadCursor, cancellationToken);
        // Every adapter loads the connection's newest credential that is not revoked; without one nothing is sent.
        var credential = await db.PlatformCredentials.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.RevokedAt == null, cancellationToken);
        // The run FullStockReconcileRuns.StartScheduleAsync finds open (running or paused): while it stays, no slot starts.
        var openRun = await db.FullStockReconcileRuns.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && (x.Status == FullStockReconcilePolicy.Running || x.Status == FullStockReconcilePolicy.Paused))
            .OrderByDescending(x => x.CreatedAt).FirstOrDefaultAsync(cancellationToken);
        return new(connection,
            ExternalWriteGate.GlobalWritesEnabled(configuration),
            configuration.GetValue<bool>("FeatureFlags:InvoiceMarketplaceDeliveryWrites"),
            configuration["Hepsiburada:AuthenticationMode"],
            policies, capabilities, schedule, cursor,
            // PriceStockService.OrderFreshnessWaitAsync's bound.
            Math.Clamp(configuration.GetValue("MarketplaceSync:StockPush:OrderFreshnessMaxWaitSeconds", (int)OrderFreshnessGatePolicy.DefaultMaxWait.TotalSeconds), 0, 3_600),
            credential, openRun);
    }
}

internal sealed record WritePermissionResult(WritePermissionState State, IReadOnlyList<WritePermissionReason> Reasons, IReadOnlyList<WritePermissionReason> SendTimeChecks, int DelaySeconds)
{
    // Whether the stored gates let the write through (Open or CheckedAtSend).
    public bool Allowed => State != WritePermissionState.Closed;
}

// ARC-012 / O8: whether an external write may go for a connection, with every gate that holds it, in the order the send
// meets them. A pure function of a WriteGateSnapshot. Since plan item 6 phase F2 (14 Dec 2026; F3 and F4 19 Dec) every send path's
// gate family also needs EvaluateStage (WriteGateDecision, one switch per family; own gate AND stage): the automatic price/stock gates,
// the price edit outbox, the panel send and its SUBMIT, the product create SUBMIT, the invoice link queue, the shipment and return
// action jobs and the full-reconcile slots. Each stage below is decided by the very
// functions those paths call (ExternalWriteGate, IntegrationRuntimePolicy, AutomaticPriceStockWriteGate,
// StockProjectionOutboxPolicy, PriceInventoryOutboxPolicy, PanelPriceStockSendPolicy, PttAvmManualWritePolicy,
// FullStockReconcileRuns.SkipReason, InvoiceMarketplaceAutoDeliveryPolicy, CapabilityEvidencePolicy) or by the same
// expression over the same stored rows where the path reads them from the database itself. The named reasons only explain
// a stage that the composed check already closed; a closed stage no reason explains is named by its fallback (the tests
// require that never to happen). WritePermissionCharacterizationTests and WritePermissionPostgreSqlTests prove that every
// path and this function agree on a matrix of states.
internal static class WritePermission
{
    public static WritePermissionResult Evaluate(WriteGateSnapshot snapshot, WriteResource resource, WriteTrigger trigger)
    {
        var gates = new Gates(snapshot);
        var chain = new Chain();
        switch (resource, trigger)
        {
            case (WriteResource.Price or WriteResource.Stock, WriteTrigger.ChangeDispatch or WriteTrigger.FollowUp):
                gates.ChangeEnqueue(chain);
                gates.AutomaticDispatch(chain);
                gates.AutomaticSubmit(chain);
                gates.PriceStockAdapter(chain, IntegrationOperation.Automatic);
                gates.OrderFreshness(chain);
                return chain.Result(gates.AutomaticWriteDelay());
            case (WriteResource.Price or WriteResource.Stock, WriteTrigger.CatchUpScan):
                gates.CatchUpSchedule(chain);
                gates.AutomaticDispatch(chain);
                gates.AutomaticSubmit(chain);
                gates.PriceStockAdapter(chain, IntegrationOperation.Automatic);
                chain.CheckAtSend(Reasons.PushInFlight);
                gates.OrderFreshness(chain);
                return chain.Result(gates.AutomaticWriteDelay());
            case (WriteResource.Price or WriteResource.Stock, WriteTrigger.HourlyReconcile or WriteTrigger.NightlyReconcile):
                gates.FullReconcileSchedule(chain, hourly: trigger == WriteTrigger.HourlyReconcile);
                gates.AutomaticSubmit(chain);
                gates.PriceStockAdapter(chain, IntegrationOperation.Automatic);
                chain.CheckAtSend(Reasons.RunInProgress);
                if (trigger == WriteTrigger.HourlyReconcile) chain.CheckAtSend(Reasons.ReadQuotaFull);
                gates.OrderFreshness(chain);
                return chain.Result(0);
            case (WriteResource.Price or WriteResource.Stock, WriteTrigger.ManualPanelSend):
                gates.PanelSendService(chain);
                var hepsiburadaStageManual = gates.PanelSendSubmit(chain);
                gates.PriceStockAdapter(chain, hepsiburadaStageManual ? IntegrationOperation.Manual : IntegrationOperation.Automatic);
                return chain.Result(0);
            case (WriteResource.Publication, WriteTrigger.Publication):
                gates.PublicationService(chain);
                gates.PublicationSubmit(chain);
                gates.PublicationAdapter(chain);
                return chain.Result(0);
            case (WriteResource.InvoiceLink, WriteTrigger.InvoiceLinkDelivery):
                gates.InvoiceQueue(chain);
                gates.InvoiceJob(chain);
                gates.InvoiceAdapter(chain);
                return chain.Result(0);
            case (WriteResource.Shipment or WriteResource.Return, WriteTrigger.OrderAction):
                var shipment = resource == WriteResource.Shipment;
                gates.OrderActionService(chain, shipment);
                gates.OrderActionJob(chain, shipment);
                gates.OrderActionAdapter(chain, shipment);
                return chain.Result(0);
            default:
                throw new ArgumentException($"{resource} is not written by {trigger}.", nameof(trigger));
        }
    }

    // Whether one stage of Evaluate's chains lets the write through for the snapshot, and the reasons that hold it when it does
    // not (WriteGateDecision: a path that decides one stage is bound to that stage, not to the whole chain). A pure function like
    // Evaluate; Evaluate's own results do not use it.
    internal static (bool Passes, IReadOnlyList<WritePermissionReason> Reasons) EvaluateStage(WriteGateSnapshot snapshot, WriteGateStage stage)
    {
        var gates = new Gates(snapshot);
        var chain = new Chain();
        switch (stage)
        {
            case WriteGateStage.ChangeEnqueue: gates.ChangeEnqueue(chain); break;
            case WriteGateStage.AutomaticDispatch: gates.AutomaticDispatch(chain); break;
            case WriteGateStage.AutomaticSubmit: gates.AutomaticSubmit(chain); break;
            case WriteGateStage.CatchUpSchedule: gates.CatchUpSchedule(chain); break;
            case WriteGateStage.NightlyScheduleSlot: gates.FullReconcileSchedule(chain, hourly: false); break;
            case WriteGateStage.HourlyScheduleSlot: gates.FullReconcileSchedule(chain, hourly: true); break;
            case WriteGateStage.PanelSendService: gates.PanelSendService(chain); break;
            case WriteGateStage.PanelSendSubmit: gates.PanelSendSubmit(chain); break;
            case WriteGateStage.PublicationService: gates.PublicationService(chain); break;
            case WriteGateStage.PublicationSubmit: gates.PublicationSubmit(chain); break;
            case WriteGateStage.InvoiceQueue: gates.InvoiceQueue(chain); break;
            case WriteGateStage.ShipmentService: gates.OrderActionService(chain, shipment: true); break;
            case WriteGateStage.ShipmentJob: gates.OrderActionJob(chain, shipment: true); break;
            case WriteGateStage.ReturnService: gates.OrderActionService(chain, shipment: false); break;
            case WriteGateStage.ReturnJob: gates.OrderActionJob(chain, shipment: false); break;
            case WriteGateStage.FullReconcileStart: gates.FullReconcileStart(chain); break;
            default: throw new ArgumentOutOfRangeException(nameof(stage), stage, null);
        }
        var result = chain.Result(0);
        return (result.State != WritePermissionState.Closed, result.Reasons);
    }

    // The (resource, trigger) pairs Evaluate answers.
    public static readonly IReadOnlyList<(WriteResource Resource, WriteTrigger Trigger)> Pairs =
    [
        .. new[] { WriteResource.Price, WriteResource.Stock }.SelectMany(resource => new[]
        {
            WriteTrigger.ChangeDispatch, WriteTrigger.FollowUp, WriteTrigger.CatchUpScan, WriteTrigger.HourlyReconcile, WriteTrigger.NightlyReconcile, WriteTrigger.ManualPanelSend
        }.Select(trigger => (resource, trigger))),
        (WriteResource.Publication, WriteTrigger.Publication),
        (WriteResource.InvoiceLink, WriteTrigger.InvoiceLinkDelivery),
        (WriteResource.Shipment, WriteTrigger.OrderAction),
        (WriteResource.Return, WriteTrigger.OrderAction)
    ];

    // A send meets its gates stage by stage; a stage the composed check closes names the gates that close it.
    internal sealed class Chain
    {
        private readonly List<WritePermissionReason> reasons = [];
        private readonly List<WritePermissionReason> checks = [];

        public void Stage(bool passes, WritePermissionReason fallback, params (bool Holds, WritePermissionReason Reason)[] explanations)
        {
            if (passes) return;
            var named = explanations.Where(x => x.Holds).Select(x => x.Reason).ToList();
            foreach (var reason in named.Count > 0 ? named : [fallback])
                if (!reasons.Any(x => x.Code == reason.Code)) reasons.Add(reason);
        }

        public void CheckAtSend(WritePermissionReason reason)
        {
            if (!checks.Any(x => x.Code == reason.Code)) checks.Add(reason);
        }

        public WritePermissionResult Result(int delaySeconds) =>
            reasons.Count > 0 ? new(WritePermissionState.Closed, reasons, checks, delaySeconds)
            : new(checks.Count > 0 ? WritePermissionState.CheckedAtSend : WritePermissionState.Open, [], checks, delaySeconds);
    }

    private sealed class Gates(WriteGateSnapshot snapshot)
    {
        private readonly PlatformConnection connection = snapshot.Connection;
        private string Platform => connection.PlatformCode;
        private bool Global => snapshot.GlobalExternalWrites;
        private bool Switch => ConnectionSettings.ExternalWritesEnabled(connection.SettingsJson);
        // JobWriteSwitches.WritesEnabled (and every service's WritesEnabled): the server's flag and the connection's switch.
        private bool Writes => Global && Switch;
        // The SQL filters every job and queue applies (Status == "ACTIVE" || Status == "VERIFIED").
        private bool Runs => connection.Status is ConnectionStatus.Active or ConnectionStatus.Verified;
        private bool HepsiburadaBasic => string.Equals(snapshot.HepsiburadaAuthenticationMode, "BASIC", StringComparison.OrdinalIgnoreCase);

        private ConnectionSyncPolicy? Policy(string resourceType) => snapshot.Policies.FirstOrDefault(x => x.ResourceType == resourceType);
        // AutomaticPriceStockWrites.OpenConnectionIdsAsync: the first row of the policy, missing = off.
        private bool? Row(string resourceType) => Policy(resourceType)?.Enabled;
        // JobWriteSwitches.StrictWritePolicyEnabledAsync: a row switched on.
        private bool Strict(string resourceType) => snapshot.Policies.Any(x => x.ResourceType == resourceType && x.Enabled);
        // JobWriteSwitches.ExternalWritePolicyEnabledAsync: missing = allowed.
        private bool Lenient(string resourceType) => Policy(resourceType) is not { Enabled: false };
        private bool Open => AutomaticPriceStockWriteGate.IsOpen(Switch, Row(MarketplaceExternalWritePolicies.Price), Row(MarketplaceExternalWritePolicies.Stock));
        private bool ManualWriteOn => PttAvmManualWritePolicy.Decide(masterWritesEnabled: true, Row(MarketplaceExternalWritePolicies.Manual)) == PttAvmManualWriteDecision.Allowed;

        // CapabilityEvidencePolicy.IsVerifiedWriteCapability over the connection's one record of the code (two records: the
        // readers' SingleOrDefault would throw, which sends nothing either).
        private bool Verified(string code)
        {
            var rows = snapshot.Capabilities.Where(x => x.Code == code).ToList();
            return rows.Count == 1 && CapabilityEvidencePolicy.IsVerifiedWriteCapability(rows[0], connection, code);
        }

        private string[] Unverified(params string[] codes) => codes.Where(code => !Verified(code)).ToArray();

        // What every adapter loads before any gate: a stored credential and, on Trendyol, the settings its own reader takes
        // (TrendyolAuthenticationHandler.LoadAsync: API V2 and a header-safe User-Agent identity). Without them nothing is sent.
        private bool TrendyolSettingsReady
        {
            get
            {
                if (connection.ApiVersion != "V2" || string.IsNullOrWhiteSpace(connection.SettingsJson)) return false;
                try
                {
                    using var document = System.Text.Json.JsonDocument.Parse(connection.SettingsJson);
                    return document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                        && document.RootElement.TryGetProperty("UserAgentIdentity", out var identity) && identity.ValueKind == System.Text.Json.JsonValueKind.String
                        && Adapters.Trendyol.TrendyolUserAgentPolicy.IsHeaderSafe(identity.GetString());
                }
                catch (System.Text.Json.JsonException) { return false; }
            }
        }

        private bool Configured => snapshot.HasActiveCredential && (Platform != PlatformCodes.Trendyol || TrendyolSettingsReady);

        private (bool, WritePermissionReason)[] Configuration() =>
            [(!snapshot.HasActiveCredential, Reasons.CredentialMissing), (Platform == PlatformCodes.Trendyol && !TrendyolSettingsReady, Reasons.TrendyolSettings)];

        private AdapterContext Context(IntegrationOperation operation, bool automaticInvoice = false) =>
            new(connection.TenantId, connection.Id, "write-permission", "write-permission", DateTimeOffset.UnixEpoch, Operation: operation, IsAutomaticInvoiceMarketplaceDelivery: automaticInvoice);

        // The explanations of a connection that must be live and switched on (ExternalWriteGate.AllowsProductionWrite, the
        // automatic branch of IntegrationRuntimePolicy.AllowsExternalWrite).
        private (bool, WritePermissionReason)[] LiveExplanations() =>
        [
            (!Runs, Reasons.Passive(connection.Status)),
            (Runs && connection.Status != ConnectionStatus.Active, Reasons.NotActivated),
            (!IntegrationRuntimePolicy.IsProduction(connection), Reasons.NotProduction(connection.Environment)),
            (!Global, Reasons.GlobalOff),
            (!Switch, Reasons.SwitchOff)
        ];

        // IntegrationRuntimePolicy.AllowsManualWrite: an operational STAGE connection or a live one, both with the two
        // switches on (owner decision, 10 Dec 2026: no environment skips them).
        private (bool, WritePermissionReason)[] ManualExplanations() =>
            IntegrationRuntimePolicy.IsStage(connection)
                ? [(!Runs, Reasons.Passive(connection.Status)), (Runs && !string.IsNullOrWhiteSpace(connection.LastErrorCode), Reasons.StageNotReady),
                    (!Global, Reasons.GlobalOff), (!Switch, Reasons.SwitchOff)]
                : !IntegrationRuntimePolicy.IsProduction(connection) ? [(true, Reasons.UnsupportedEnvironment(connection.Environment))]
                : LiveExplanations();

        // --- Price and stock -----------------------------------------------------------------------------------------

        // StockProjectionOutbox.EnqueueAsync / EnqueuePriceChangesAsync / EnqueueSupersededAsync: an ACTIVE or VERIFIED
        // connection whose automatic price/stock writes are open (decision A).
        public void ChangeEnqueue(Chain chain) => chain.Stage(Runs && Open, Reasons.Fallback("ENQUEUE"),
            (!Runs, Reasons.Passive(connection.Status)), (!Switch, Reasons.SwitchOff),
            (Row(MarketplaceExternalWritePolicies.Price) != true, Reasons.PriceOff), (Row(MarketplaceExternalWritePolicies.Stock) != true, Reasons.StockOff));

        // PriceStockService.StockProjectionGateAsync, read by the dispatch and the catch-up pass: the writes on, then
        // StockProjectionOutboxPolicy.Decide (stock off: skipped; price off: held). Only Dispatch sends.
        public void AutomaticDispatch(Chain chain) => chain.Stage(
            Writes && StockProjectionOutboxPolicy.Decide(Strict(MarketplaceExternalWritePolicies.Stock), Strict(MarketplaceExternalWritePolicies.Price)) == StockProjectionDispatchDecision.Dispatch,
            Reasons.Fallback("DISPATCH"),
            (!Global, Reasons.GlobalOff), (!Switch, Reasons.SwitchOff),
            (!Strict(MarketplaceExternalWritePolicies.Price), Reasons.PriceOff), (!Strict(MarketplaceExternalWritePolicies.Stock), Reasons.StockOff));

        // PriceStockService.SyncPriceInventoryOnce, SUBMIT of an automatic job (the processor's status filter first): the
        // writes on and both policies switched on (PriceInventoryOutboxPolicy.RequiredWritePolicies, strict).
        public void AutomaticSubmit(Chain chain)
        {
            var required = PriceInventoryOutboxPolicy.RequiredWritePolicies(manual: false, Platform);
            chain.Stage(Runs && Writes && required.All(Strict), Reasons.Fallback("SUBMIT"),
                (!Runs, Reasons.Passive(connection.Status)), (!Global, Reasons.GlobalOff), (!Switch, Reasons.SwitchOff),
                (!Strict(MarketplaceExternalWritePolicies.Price), Reasons.PriceOff), (!Strict(MarketplaceExternalWritePolicies.Stock), Reasons.StockOff));
        }

        // ScheduledJobProducer.EnqueueDueAsync for STOCK_RECONCILE_SHORT (the stock retry row, StockRetryEnabled), queued only
        // for an ACTIVE or VERIFIED connection with the writes on and the automatic writes open (RunNowAsync: the same).
        public void CatchUpSchedule(Chain chain)
        {
            var retry = Policy(ScheduledJobProducer.StockRetryPolicy);
            var retiredOn = snapshot.Policies.Any(x => x.Enabled && ScheduledJobProducer.IsRetiredStockPolicy(x.ResourceType));
            var flowOn = retry is not null && ScheduledJobProducer.StockRetryEnabled(retry.Enabled, retry.UserDefined, retiredOn);
            chain.Stage(Runs && ActiveIntegrationScope.IsMarketplace(Platform) && flowOn && Writes && Open, Reasons.Fallback("CATCH_UP"),
                (!Runs, Reasons.Passive(connection.Status)), (!ActiveIntegrationScope.IsMarketplace(Platform), Reasons.PlatformUnsupported),
                (!flowOn, Reasons.CatchUpOff), (!Global, Reasons.GlobalOff), (!Switch, Reasons.SwitchOff),
                (Row(MarketplaceExternalWritePolicies.Price) != true, Reasons.PriceOff), (Row(MarketplaceExternalWritePolicies.Stock) != true, Reasons.StockOff));
        }

        // FullStockReconcileRuns.SweepAsync / StartScheduleAsync: a schedule that is not OFF and has a slot of this kind, the
        // hourly cycle's method DIFF (SHADOW only measures), and FullStockReconcileRuns.SkipReason null (also the watchdog's
        // and every round's check).
        public void FullReconcileSchedule(Chain chain, bool hourly)
        {
            var schedule = snapshot.Schedule;
            var frequency = schedule?.Frequency;
            var scheduled = schedule is not null && frequency != FullStockReconcilePolicy.Off
                && (FullStockReconcilePolicy.SubDaily(frequency) || frequency is FullStockReconcilePolicy.Daily or FullStockReconcilePolicy.Weekly);
            var cycleMode = FullStockReconcileModes.ParseCycle(schedule?.CycleMode) ?? FullStockReconcileModes.DefaultCycle;
            var hourlyRefused = hourly && schedule is not null && FullStockReconcilePolicy.SubDailyRefusal(Platform, frequency!, cycleMode) is not null;
            var slotKind = !hourly || FullStockReconcilePolicy.SubDaily(frequency);
            var sends = !hourly || cycleMode == FullStockReconcileModes.Diff;
            var skip = ReconcileSkip;
            // StartScheduleAsync skips every slot while a run of the connection is open. A paused deep run stays until the owner
            // goes on or cancels it (nothing cancels it by itself): a lasting hold. A running run, or a paused hourly cycle (the
            // sweep cancels it once it is stuck, and a deep slot closes it), is only a moment's hold (RUN_IN_PROGRESS).
            var pausedDeepRun = snapshot.OpenRun is { Status: FullStockReconcilePolicy.Paused, Cycle: null };
            chain.Stage(scheduled && slotKind && !hourlyRefused && sends && skip is null && !pausedDeepRun, Reasons.Fallback(hourly ? "HOURLY_SCHEDULE" : "NIGHTLY_SCHEDULE"),
            [
                (pausedDeepRun, Reasons.PausedRun),
                (schedule is null, Reasons.ScheduleMissing),
                (schedule is not null && !scheduled, Reasons.ScheduleOff),
                (scheduled && !slotKind, Reasons.HourlyNotScheduled),
                (scheduled && slotKind && hourlyRefused, Reasons.HourlyPttAvm),
                (scheduled && slotKind && !hourlyRefused && !sends, Reasons.HourlyShadow),
                .. ReconcileGateExplanations()
            ]);
        }

        // FullStockReconcileRuns.StartScheduleAsync's own write gate (plan item 6, phase F2): SkipReason over the connection, its
        // automatic price/stock writes and the server's flag, without the slot's schedule and run conditions (those stay the
        // slot's own logic). The part of FullReconcileSchedule a slot start is bound to.
        public void FullReconcileStart(Chain chain) => chain.Stage(ReconcileSkip is null, Reasons.Fallback("FULL_RECONCILE_START"), ReconcileGateExplanations());

        private string? ReconcileSkip => FullStockReconcileRuns.Platforms.Contains(Platform) ? FullStockReconcileRuns.SkipReason(connection, Open, Global) : "Bağlantı bulunamadı.";

        private (bool, WritePermissionReason)[] ReconcileGateExplanations()
        {
            var skipActive = connection.Status == ConnectionStatus.Active || connection.Status == ConnectionStatus.Verified && Platform is PlatformCodes.N11 or PlatformCodes.Pazarama or PlatformCodes.PttAvm;
            return
            [
                (!FullStockReconcileRuns.Platforms.Contains(Platform), Reasons.PlatformUnsupported),
                (!skipActive, connection.Status == ConnectionStatus.Verified ? Reasons.NotActivated : Reasons.Passive(connection.Status)),
                (HepsiburadaStageCertificationPolicy.IsStageHepsiburada(connection), Reasons.TestStore),
                (!IntegrationRuntimePolicy.IsSupportedEnvironment(connection), Reasons.UnsupportedEnvironment(connection.Environment)),
                (!Global, Reasons.GlobalOff), (!Switch, Reasons.SwitchOff),
                (Row(MarketplaceExternalWritePolicies.Price) != true, Reasons.PriceOff), (Row(MarketplaceExternalWritePolicies.Stock) != true, Reasons.StockOff)
            ];
        }

        // InventoryService.EnqueueProductPriceInventorySyncAsync ("Platformlarda Güncelle"): PTT AVM's own path
        // (EnqueuePttAvmProductPriceInventoryAsync), Trendyol, Hepsiburada and n11 ACTIVE, Pazarama ACTIVE or VERIFIED,
        // Shopify none (its update goes as a publication); a supported environment; PanelPriceStockSendPolicy; PTT AVM's
        // MANUAL_WRITE.
        public void PanelSendService(Chain chain)
        {
            var statusOk = Platform switch
            {
                PlatformCodes.PttAvm or PlatformCodes.Pazarama => Runs,
                PlatformCodes.Trendyol or PlatformCodes.Hepsiburada or PlatformCodes.N11 => connection.Status == ConnectionStatus.Active,
                _ => false
            };
            var supported = Platform is PlatformCodes.PttAvm or PlatformCodes.Pazarama or PlatformCodes.Trendyol or PlatformCodes.Hepsiburada or PlatformCodes.N11;
            var decision = PanelPriceStockSendPolicy.Decide(Global, Switch);
            var manualOk = !PttAvmManualWritePolicy.Applies(Platform) || ManualWriteOn;
            chain.Stage(statusOk && IntegrationRuntimePolicy.IsSupportedEnvironment(connection) && decision == PanelPriceStockSendDecision.Allowed && manualOk, Reasons.Fallback("PANEL_SEND"),
                (!supported, Reasons.PanelSendUnsupported),
                (supported && !Runs, Reasons.Passive(connection.Status)),
                (supported && Runs && !statusOk, Reasons.NotActivated),
                (!IntegrationRuntimePolicy.IsSupportedEnvironment(connection), Reasons.UnsupportedEnvironment(connection.Environment)),
                (decision == PanelPriceStockSendDecision.GlobalWritesOff, Reasons.GlobalOff),
                (decision == PanelPriceStockSendDecision.ConnectionWritesOff, Reasons.SwitchOff),
                (!manualOk, Reasons.ManualWriteOff));
        }

        // SUBMIT of a manual job: the writes on (a STAGE Hepsiburada upload too, owner decision 10 Dec 2026); PTT AVM its
        // MANUAL_WRITE (PriceInventoryOutboxPolicy.RequiredWritePolicies, manual). Returns whether the request goes to the
        // adapter as a manual Stage operation (HepsiburadaStageCertificationPolicy.IsStagePriceInventoryUpload).
        public bool PanelSendSubmit(Chain chain)
        {
            var stageUpload = HepsiburadaStageCertificationPolicy.IsStagePriceInventoryUpload(connection, manualPayload: true);
            var required = PriceInventoryOutboxPolicy.RequiredWritePolicies(manual: true, Platform);
            var policiesOk = required.All(policy => policy == MarketplaceExternalWritePolicies.Manual ? ManualWriteOn : Lenient(policy));
            chain.Stage(Runs && Writes && policiesOk, Reasons.Fallback("PANEL_SUBMIT"),
                (!Runs, Reasons.Passive(connection.Status)), (!Global, Reasons.GlobalOff), (!Switch, Reasons.SwitchOff), (!policiesOk, Reasons.ManualWriteOff));
            return stageUpload;
        }

        // The adapters' price-and-stock gate. Every SUBMIT calls the adapter as Automatic, except a STAGE Hepsiburada upload
        // (Manual, which also needs both switches): Trendyol IntegrationRuntimePolicy.AllowsExternalWrite; n11, Pazarama, PTT AVM
        // ExternalWriteGate.AllowsProductionWrite; Hepsiburada its BASIC mode, ExternalWriteGate.AllowsRuntimeWrite and verified
        // PRICE_WRITE + INVENTORY_WRITE; Shopify both switches, AllowsExternalWrite and verified PRICE_WRITE + INVENTORY_WRITE.
        public void PriceStockAdapter(Chain chain, IntegrationOperation operation) =>
            Adapter(chain, operation, "PRICE_STOCK_ADAPTER", [MarketplaceCapabilities.PriceWrite, MarketplaceCapabilities.InventoryWrite], [MarketplaceCapabilities.PriceWrite, MarketplaceCapabilities.InventoryWrite]);

        private void Adapter(Chain chain, IntegrationOperation operation, string stage, string[] hepsiburadaEvidence, string[] shopifyCapabilities, bool automaticInvoice = false)
        {
            chain.Stage(Configured, Reasons.Fallback("CONFIGURATION"), Configuration());
            var context = Context(operation, automaticInvoice);
            var manual = operation == IntegrationOperation.Manual;
            var explanations = manual ? ManualExplanations() : LiveExplanations();
            switch (Platform)
            {
                case PlatformCodes.Trendyol:
                    chain.Stage(IntegrationRuntimePolicy.AllowsExternalWrite(connection, context, Global, Switch), Reasons.Fallback(stage), explanations);
                    break;
                case PlatformCodes.N11 or PlatformCodes.Pazarama or PlatformCodes.PttAvm:
                    chain.Stage(ExternalWriteGate.AllowsProductionWrite(connection, Global), Reasons.Fallback(stage), LiveExplanations());
                    break;
                case PlatformCodes.Hepsiburada:
                    var missing = Unverified(hepsiburadaEvidence);
                    chain.Stage(HepsiburadaBasic && ExternalWriteGate.AllowsRuntimeWrite(connection, context, Global) && missing.Length == 0, Reasons.Fallback(stage),
                        [(!HepsiburadaBasic, Reasons.HepsiburadaAuthentication), .. explanations, (missing.Length > 0, Reasons.CapabilityMissing(missing))]);
                    break;
                case PlatformCodes.Shopify:
                    var unverified = Unverified(shopifyCapabilities);
                    chain.Stage(Global && Switch && IntegrationRuntimePolicy.AllowsExternalWrite(connection, context, globalWritesEnabled: true, connectionWritesEnabled: true) && unverified.Length == 0,
                        Reasons.Fallback(stage), [.. explanations, (!Global, Reasons.GlobalOff), (!Switch, Reasons.SwitchOff), (unverified.Length > 0, Reasons.CapabilityMissing(unverified))]);
                    break;
                default:
                    chain.Stage(false, Reasons.PlatformUnsupported);
                    break;
            }
        }

        // PriceStockService.OrderFreshnessWaitAsync (decision C): with the connection's order read on and its hot cursor kept,
        // an automatic send waits (bounded) for an order read that started after the change.
        public void OrderFreshness(Chain chain)
        {
            if (Strict("ORDERS") && snapshot.OrderCursorExists && snapshot.OrderFreshnessMaxWaitSeconds > 0)
                chain.CheckAtSend(Reasons.OrderFreshness(snapshot.OrderFreshnessMaxWaitSeconds));
        }

        // PriceStockService.QueueAutomaticPushAsync: the job waits the STOCK_WRITE row's interval (JobWriteSwitches.ExternalWriteDelaySecondsAsync).
        public int AutomaticWriteDelay() => Policy(MarketplaceExternalWritePolicies.Stock) is { } stock ? Math.Clamp(stock.IntervalSeconds, 0, 86_400) : 0;

        // --- Publication --------------------------------------------------------------------------------------------

        // CatalogPublicationService.EnqueuePublicationAsync: a marketplace connection ready for manual product writes, a supported
        // environment, the writes on in production (and always on Shopify, n11, Pazarama, PTT AVM), Shopify's four verified
        // scopes, Hepsiburada's BASIC mode and its publication evidence, PTT AVM's MANUAL_WRITE.
        public void PublicationService(Chain chain)
        {
            var marketplace = MarketplaceDisplayNames.Of(Platform) is not null;
            var ready = IntegrationRuntimePolicy.IsManualProductWriteReady(connection);
            // The writes are needed on a PRODUCTION connection and on a STAGE one alike (owner decision, 10 Dec 2026).
            var switchesApply = IntegrationRuntimePolicy.IsProduction(connection) || IntegrationRuntimePolicy.IsStage(connection);
            var alwaysWrites = Platform is PlatformCodes.Shopify or PlatformCodes.N11 or PlatformCodes.Pazarama or PlatformCodes.PttAvm;
            var shopifyMissing = Platform == PlatformCodes.Shopify ? Unverified(MarketplaceCapabilities.ProductWrite, MarketplaceCapabilities.InventoryWrite, MarketplaceCapabilities.PublicationRead, MarketplaceCapabilities.PublicationWrite) : [];
            var hepsiburadaMissing = Platform == PlatformCodes.Hepsiburada ? Unverified(HepsiburadaStageCertificationPolicy.PublicationEvidenceCapabilities(connection)) : [];
            var passes = marketplace && ready && IntegrationRuntimePolicy.IsSupportedEnvironment(connection)
                && (!switchesApply || Writes) && (!alwaysWrites || Writes)
                && shopifyMissing.Length == 0
                && (Platform != PlatformCodes.Hepsiburada || HepsiburadaBasic && hepsiburadaMissing.Length == 0)
                && (Platform != PlatformCodes.PttAvm || ManualWriteOn);
            chain.Stage(passes, Reasons.Fallback("PUBLICATION_SERVICE"),
                (!marketplace, Reasons.PlatformUnsupported),
                (marketplace && !ready, ReadyExplanation()),
                (!IntegrationRuntimePolicy.IsSupportedEnvironment(connection), Reasons.UnsupportedEnvironment(connection.Environment)),
                ((switchesApply || alwaysWrites) && !Global, Reasons.GlobalOff), ((switchesApply || alwaysWrites) && !Switch, Reasons.SwitchOff),
                (shopifyMissing.Length > 0, Reasons.CapabilityMissing(shopifyMissing)),
                (Platform == PlatformCodes.Hepsiburada && !HepsiburadaBasic, Reasons.HepsiburadaAuthentication),
                (hepsiburadaMissing.Length > 0, Reasons.CapabilityMissing(hepsiburadaMissing)),
                (Platform == PlatformCodes.PttAvm && !ManualWriteOn, Reasons.ManualWriteOff));
        }

        private WritePermissionReason ReadyExplanation() =>
            !Runs ? Reasons.Passive(connection.Status)
            : IntegrationRuntimePolicy.IsStage(connection) ? Reasons.StageNotReady
            : Reasons.NotActivated;

        // ProductJobService.CreateProductCore, SUBMIT: JobWriteSwitches.ExternalWriteMasterAllowedAsync (the writes on, in every
        // environment), PTT AVM's MANUAL_WRITE, Hepsiburada's BASIC mode and publication evidence.
        public void PublicationSubmit(Chain chain)
        {
            var hepsiburadaMissing = Platform == PlatformCodes.Hepsiburada ? Unverified(HepsiburadaStageCertificationPolicy.PublicationEvidenceCapabilities(connection)) : [];
            chain.Stage(Runs && Writes && (!PttAvmManualWritePolicy.Applies(Platform) || ManualWriteOn)
                    && (Platform != PlatformCodes.Hepsiburada || HepsiburadaBasic && hepsiburadaMissing.Length == 0), Reasons.Fallback("PUBLICATION_SUBMIT"),
                (!Runs, Reasons.Passive(connection.Status)), (!Global, Reasons.GlobalOff), (!Switch, Reasons.SwitchOff),
                (PttAvmManualWritePolicy.Applies(Platform) && !ManualWriteOn, Reasons.ManualWriteOff),
                (Platform == PlatformCodes.Hepsiburada && !HepsiburadaBasic, Reasons.HepsiburadaAuthentication),
                (hepsiburadaMissing.Length > 0, Reasons.CapabilityMissing(hepsiburadaMissing)));
        }

        // The adapters' product-create gate (a Manual operation): Trendyol AllowsExternalWrite, Hepsiburada AllowsRuntimeWrite
        // and its publication evidence, Shopify PRODUCT_WRITE, INVENTORY_WRITE, PUBLICATION_READ and PUBLICATION_WRITE, the
        // others AllowsProductionWrite.
        public void PublicationAdapter(Chain chain) =>
            Adapter(chain, IntegrationOperation.Manual, "PUBLICATION_ADAPTER", HepsiburadaStageCertificationPolicy.PublicationEvidenceCapabilities(connection),
                [MarketplaceCapabilities.ProductWrite, MarketplaceCapabilities.InventoryWrite, MarketplaceCapabilities.PublicationRead, MarketplaceCapabilities.PublicationWrite]);

        // --- Invoice link -------------------------------------------------------------------------------------------

        // InvoicingJobProcessor.QueueMarketplaceDeliveryAfterDocument: InvoiceMarketplaceAutoDeliveryPolicy.SkipReason with
        // the invoice's own document link taken as ready (an item condition) and Shopify's verified INVOICE_DELIVER.
        public void InvoiceQueue(Chain chain)
        {
            var shopifyScope = Platform == PlatformCodes.Shopify && Verified(InvoicingCapabilities.InvoiceDeliver);
            var skip = InvoiceMarketplaceAutoDeliveryPolicy.SkipReason(Platform, connection.Status, connection.Environment, connection.SettingsJson, Global, snapshot.InvoiceDeliveryWrites, documentLinkReady: true, shopifyScope);
            chain.Stage(skip is null, Reasons.Fallback("INVOICE_QUEUE"),
                (skip == InvoiceMarketplaceAutoDeliveryPolicy.PlatformUnsupportedCode, Reasons.PlatformUnsupported),
                (!Global, Reasons.GlobalOff), (!snapshot.InvoiceDeliveryWrites, Reasons.InvoiceDeliveryOff),
                (!Runs, Reasons.Passive(connection.Status)), (Runs && connection.Status != ConnectionStatus.Active, Reasons.NotActivated),
                (!IntegrationRuntimePolicy.IsProduction(connection), Reasons.NotProduction(connection.Environment)),
                (!Switch, Reasons.SwitchOff),
                (Platform == PlatformCodes.Shopify && !shopifyScope, Reasons.CapabilityMissing([InvoicingCapabilities.InvoiceDeliver])));
        }

        // InvoicingJobProcessor.ProcessAsync: the delivery job runs only on an ACTIVE or VERIFIED connection.
        public void InvoiceJob(Chain chain) => chain.Stage(Runs, Reasons.Fallback("INVOICE_JOB"), (!Runs, Reasons.Passive(connection.Status)));

        // The adapters' automatic delivery gate: Trendyol and Hepsiburada the general write gate and
        // IntegrationRuntimePolicy.AllowsAutomaticInvoiceMarketplaceDelivery (Hepsiburada after its BASIC mode), Shopify that
        // and its verified INVOICE_DELIVER, n11, Pazarama and PTT AVM AllowsProductionWrite.
        public void InvoiceAdapter(Chain chain)
        {
            chain.Stage(Configured, Reasons.Fallback("CONFIGURATION"), Configuration());
            var context = Context(IntegrationOperation.Automatic, automaticInvoice: true);
            var automatic = IntegrationRuntimePolicy.AllowsAutomaticInvoiceMarketplaceDelivery(connection, context, snapshot.InvoiceDeliveryWrites);
            (bool, WritePermissionReason)[] explanations = [.. LiveExplanations(), (!snapshot.InvoiceDeliveryWrites, Reasons.InvoiceDeliveryOff)];
            switch (Platform)
            {
                case PlatformCodes.Trendyol:
                    chain.Stage(IntegrationRuntimePolicy.AllowsExternalWrite(connection, context, Global, Switch) && automatic, Reasons.Fallback("INVOICE_ADAPTER"), explanations);
                    break;
                case PlatformCodes.Hepsiburada:
                    chain.Stage(HepsiburadaBasic && ExternalWriteGate.AllowsRuntimeWrite(connection, context, Global) && automatic, Reasons.Fallback("INVOICE_ADAPTER"),
                        [(!HepsiburadaBasic, Reasons.HepsiburadaAuthentication), .. explanations]);
                    break;
                case PlatformCodes.Shopify:
                    var verified = Verified(InvoicingCapabilities.InvoiceDeliver);
                    chain.Stage(automatic && Global && Switch && IntegrationRuntimePolicy.AllowsExternalWrite(connection, context, true, true) && verified, Reasons.Fallback("INVOICE_ADAPTER"),
                        [.. explanations, (!verified, Reasons.CapabilityMissing([InvoicingCapabilities.InvoiceDeliver]))]);
                    break;
                case PlatformCodes.N11 or PlatformCodes.Pazarama or PlatformCodes.PttAvm:
                    chain.Stage(ExternalWriteGate.AllowsProductionWrite(connection, Global), Reasons.Fallback("INVOICE_ADAPTER"), LiveExplanations());
                    break;
                default:
                    chain.Stage(false, Reasons.PlatformUnsupported);
                    break;
            }
        }

        // --- Shipment actions and return decisions ------------------------------------------------------------------

        // ShipmentService / ReturnDecisionService: an ACTIVE or VERIFIED STAGE or PRODUCTION connection, the writes on in both
        // (owner decision, 10 Dec 2026), Hepsiburada's RETURN_WRITE record "Supported" outside STAGE (returns), the SHIPMENT_WRITE / RETURN_WRITE row
        // switched on (SalesContext.ExternalWritePolicyAsync: a missing row is off).
        public void OrderActionService(Chain chain, bool shipment)
        {
            var stage = Runs && connection.Environment == "STAGE";
            var production = Runs && connection.Environment == "PRODUCTION";
            var policy = shipment ? MarketplaceExternalWritePolicies.Shipment : MarketplaceExternalWritePolicies.Return;
            var policyOn = Policy(policy) is { Enabled: true };
            var hepsiburadaReturn = !shipment && Platform == PlatformCodes.Hepsiburada && !stage;
            var supported = !hepsiburadaReturn || snapshot.Capabilities.Any(x => x.Code == MarketplaceCapabilities.ReturnWrite && x.SupportLevel == CapabilitySupportLevel.Supported);
            chain.Stage((stage || production) && Writes && supported && policyOn, Reasons.Fallback("ORDER_ACTION_SERVICE"),
                (!Runs, Reasons.Passive(connection.Status)),
                (Runs && !stage && !production, Reasons.UnsupportedEnvironment(connection.Environment)),
                (!Global, Reasons.GlobalOff), (!Switch, Reasons.SwitchOff),
                (!supported, Reasons.CapabilityMissing([MarketplaceCapabilities.ReturnWrite])),
                (!policyOn, shipment ? Reasons.ShipmentOff : Reasons.ReturnOff));
        }

        // ActionJobService: JobWriteSwitches.ExternalWriteAllowedAsync (the writes on, in every environment; the policy not switched off).
        public void OrderActionJob(Chain chain, bool shipment)
        {
            var policy = shipment ? MarketplaceExternalWritePolicies.Shipment : MarketplaceExternalWritePolicies.Return;
            chain.Stage(Runs && Writes && Lenient(policy), Reasons.Fallback("ORDER_ACTION_JOB"),
                (!Runs, Reasons.Passive(connection.Status)), (!Global, Reasons.GlobalOff), (!Switch, Reasons.SwitchOff),
                (!Lenient(policy), shipment ? Reasons.ShipmentOff : Reasons.ReturnOff));
        }

        // The adapters' order write gate (a Manual operation): PTT AVM takes no shipment action or return decision; Hepsiburada
        // needs its BASIC mode (and verified SHIPMENT_WRITE for a package action); Shopify its verified SHIPMENT_WRITE /
        // RETURN_WRITE.
        public void OrderActionAdapter(Chain chain, bool shipment)
        {
            if (Platform == PlatformCodes.PttAvm)
            {
                chain.Stage(false, shipment ? Reasons.PttAvmNoShipmentWrites : Reasons.PttAvmNoReturnWrites);
                return;
            }
            Adapter(chain, IntegrationOperation.Manual, "ORDER_ACTION_ADAPTER", shipment ? [MarketplaceCapabilities.ShipmentWrite] : [],
                [shipment ? MarketplaceCapabilities.ShipmentWrite : MarketplaceCapabilities.ReturnWrite]);
        }
    }

    // The gates' codes and the owner's sentences (Turkish, as the panel shows them).
    internal static class Reasons
    {
        public static readonly WritePermissionReason GlobalOff = new("GLOBAL_WRITES_OFF", "Sunucudaki genel dış yazma anahtarı (FeatureFlags:ExternalWrites) kapalı.");
        public static readonly WritePermissionReason SwitchOff = new("CONNECTION_WRITES_OFF", "Bağlantının Dış Yazma Ana Anahtarı kapalı.");
        public static readonly WritePermissionReason NotActivated = new("CONNECTION_NOT_ACTIVATED", "Bağlantı doğrulandı ama etkinleştirilmedi (VERIFIED); bu yazma yalnız etkin (ACTIVE) bağlantıda gider.");
        public static readonly WritePermissionReason StageNotReady = new("STAGE_CONNECTION_NOT_READY", "Test bağlantısı hazır değil: son bağlantı testi hatalı ya da bağlantı etkin değil.");
        public static readonly WritePermissionReason PriceOff = new("PRICE_WRITE_POLICY_OFF", "Otomatik Fiyat Yazma (PRICE_WRITE) kapalı; fiyat ve stok aynı istekte gittiği için ikisi de gönderilmez.");
        public static readonly WritePermissionReason StockOff = new("STOCK_WRITE_POLICY_OFF", "Otomatik Stok Yazma (STOCK_WRITE) kapalı; fiyat ve stok aynı istekte gittiği için ikisi de gönderilmez.");
        public static readonly WritePermissionReason CatchUpOff = new("CATCH_UP_FLOW_OFF", "Bekleyen Stok ve Fiyat Gönderimi akışı kapalı.");
        public static readonly WritePermissionReason ScheduleMissing = new("FULL_RECONCILE_NOT_SCHEDULED", "Stok ve fiyat kontrolü bu bağlantı için zamanlanmamış.");
        public static readonly WritePermissionReason ScheduleOff = new("FULL_RECONCILE_SCHEDULE_OFF", "Stok ve fiyat kontrolünün zamanlaması kapalı.");
        public static readonly WritePermissionReason HourlyNotScheduled = new("HOURLY_CYCLE_NOT_SCHEDULED", "Zamanlama saatlik tur içermiyor (Günde Bir ya da Haftada Bir).");
        public static readonly WritePermissionReason HourlyShadow = new("HOURLY_CYCLE_SHADOW", "Saatlik tur Gölge yönteminde: yalnız ölçer, pazaryerine göndermez.");
        public static readonly WritePermissionReason HourlyPttAvm = new("HOURLY_CYCLE_PTTAVM", FullStockReconcilePolicy.SubDailyPttAvmRefused);
        public static readonly WritePermissionReason TestStore = new("HEPSIBURADA_TEST_STORE", "Hepsiburada test mağazası bağlantısında stok ve fiyat kontrolü çalışmaz.");
        public static readonly WritePermissionReason PanelSendUnsupported = new("PANEL_SEND_UNSUPPORTED", "Bu pazaryerinde ürüne özel fiyat-stok gönderimi yok; Shopify'da ürün güncellemesiyle gider.");
        public static readonly WritePermissionReason ManualWriteOff = new(PttAvmManualWritePolicy.DisabledCode, PttAvmManualWritePolicy.DisabledMessage);
        public static readonly WritePermissionReason HepsiburadaAuthentication = new("HEPSIBURADA_AUTHENTICATION_UNVERIFIED", "Sunucuda Hepsiburada giriş biçimi (Hepsiburada:AuthenticationMode) BASIC değil.");
        public static readonly WritePermissionReason InvoiceDeliveryOff = new("INVOICE_DELIVERY_WRITES_OFF", "Sunucuda pazaryerine fatura iletme anahtarı (FeatureFlags:InvoiceMarketplaceDeliveryWrites) kapalı.");
        public static readonly WritePermissionReason ShipmentOff = new("SHIPMENT_WRITE_POLICY_OFF", "Kargo Yazma (SHIPMENT_WRITE) kapalı.");
        public static readonly WritePermissionReason ReturnOff = new("RETURN_WRITE_POLICY_OFF", "İade Yazma (RETURN_WRITE) kapalı.");
        public static readonly WritePermissionReason PttAvmNoShipmentWrites = new("PTTAVM_SHIPMENT_WRITES_UNSUPPORTED", "PttAVM'de paket işlemi panelden gönderilmez; PttAVM satıcı panelinden yapılır.");
        public static readonly WritePermissionReason PttAvmNoReturnWrites = new("PTTAVM_RETURN_WRITES_UNSUPPORTED", "PttAVM iade kararları PttAVM satıcı panelinden verilir; panelden gönderilmez.");
        public static readonly WritePermissionReason CredentialMissing = new("CREDENTIAL_MISSING", "Bağlantının kayıtlı API bilgisi yok; Mağaza ve Kimlik bölümünden kaydedin.");
        public static readonly WritePermissionReason TrendyolSettings = new("TRENDYOL_SETTINGS_INVALID", "Trendyol bağlantı ayarları eksik: API sürümü V2 ve geçerli bir User-Agent kimliği gerekir.");
        public static readonly WritePermissionReason PlatformUnsupported = new("PLATFORM_UNSUPPORTED", "Bu bağlantıda bu yazma yok.");
        public static readonly WritePermissionReason PushInFlight = new("PUSH_IN_FLIGHT", "Bağlantının önceki otomatik gönderimi sürüyorsa tarama bir sonraki tura kalır.");
        public static readonly WritePermissionReason RunInProgress = new("RUN_IN_PROGRESS", "Bağlantının başka bir kontrol turu sürüyorsa bu tur atlanır.");
        public static readonly WritePermissionReason PausedRun = new("FULL_RECONCILE_RUN_PAUSED", "Durdurulmuş Kontrol Var: duraklatılmış stok ve fiyat kontrolü Devam Et ya da İptal ile kapanmadan yeni tur başlamaz.");
        public static readonly WritePermissionReason ReadQuotaFull = new("READ_QUOTA_FULL", "Pazaryeri okuma kotası o an doluysa saatlik tur başlamaz.");

        public static WritePermissionReason Passive(string status) => new("CONNECTION_PASSIVE", $"Bağlantı pasif (durum: {status}); pasif bağlantıda iş çalışmaz.");
        public static WritePermissionReason NotProduction(string environment) => new("ENVIRONMENT_NOT_PRODUCTION", $"Bağlantı canlı ortamda değil (ortam: {environment}); bu yazma yalnız canlı (PRODUCTION) bağlantıda gider.");
        public static WritePermissionReason UnsupportedEnvironment(string environment) => new("ENVIRONMENT_UNSUPPORTED", $"Bağlantı ortamı desteklenmiyor (ortam: {environment}).");
        public static WritePermissionReason CapabilityMissing(IEnumerable<string> codes) => new("CAPABILITY_NOT_VERIFIED", $"Pazaryeri yazma izni bu mağaza ve ortam için doğrulanmadı: {string.Join(", ", codes)}.");
        public static WritePermissionReason OrderFreshness(int maxWaitSeconds) =>
            new("ORDER_READ_FRESHNESS",
                $"Değişiklikten sonra başlayan sipariş okuması bitene kadar (en çok {Math.Max(1, (maxWaitSeconds + 59) / 60)} dk) beklenir; araya düşen sipariş önce stoktan düşülür.");
        public static WritePermissionReason Fallback(string stage) => new($"GATE_CLOSED_{stage}", "Gönderim yolundaki bir kapı yazmayı kapalı tutuyor.");
    }
}
