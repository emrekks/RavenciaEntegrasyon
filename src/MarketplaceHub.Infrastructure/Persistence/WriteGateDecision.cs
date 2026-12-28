using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// The write gates WritePermission decides, one switch each (plan item 6, phase F2; owner approval 13 Dec 2026):
// MarketplaceSync:WriteGates:<Family>:UseWritePermission. The first five were measured on live by the shadow (10-13 Dec 2026:
// 33,485 worker comparisons, 0 differences) and bound on 14 Dec 2026; the price, panel send and panel SUBMIT families followed on
// 19 Dec 2026 (ARC-012 phase F3, owner go of 19 Dec: 0 differences on live 15-18 Dec, and WriteGateBindingTests proves over the whole
// input space that their own gates and WritePermission decide alike). The last four were bound the same day (ARC-012 phase F4: the
// shadow's journal of 16-19 Dec 2026 showed 0 differences, publication SUBMIT 11, full-reconcile slots 366 (18 deep runs, 348
// hourly cycles), invoice link 0 (5 since 10 Dec), order actions 0 (no such job ran); WriteGateBindingTests proves each over its
// whole input space), and the shadow was deleted. Every family is bound by default; setting a switch false leaves that family to
// its own gates (an env line and re-created containers).
internal enum WriteGateFamily
{
    // StockProjectionOutbox.EnqueueAsync / EnqueueSupersededAsync: ChangeEnqueue.
    ChangeEnqueue,
    // PriceStockService.StockProjectionGateAsync: AutomaticDispatch.
    AutomaticDispatch,
    // PriceStockService.CheckSubmitGates of an automatic job: AutomaticSubmit.
    AutomaticSubmit,
    // ScheduledJobProducer.EnqueueDueAsync, the stock catch-up (STOCK_RECONCILE_SHORT): CatchUpSchedule.
    CatchUpSchedule,
    // FullStockReconcileRuns.StartScheduleAsync, the slot's write gate (SkipReason): FullReconcileStart.
    FullReconcileStart,
    // StockProjectionOutbox.EnqueuePriceChangesAsync, the outbox of an offer price edit: PriceChangeEnqueue (the ChangeEnqueue stage).
    PriceChangeEnqueue,
    // InventoryService.EnqueueProductPriceInventorySyncAsync, the product's "Platformlarda Güncelle" (PTT AVM's own path too): PanelSend.
    PanelSend,
    // PriceStockService.CheckSubmitGates of a manual job: PanelSubmit.
    PanelSubmit,
    // ProductJobService.CreateProductCore, the product create SUBMIT: PublicationSubmit.
    Publication,
    // InvoiceFollowUpJobs.QueueMarketplaceDeliveryAfterDocument, the invoice link queue (InvoiceQueueAsync): InvoiceQueue.
    InvoiceLink,
    // ActionJobService, the shipment and return action jobs: ShipmentJob, ReturnJob.
    OrderAction,
    // FullStockReconcileRuns.StartScheduleAsync, a slot that would send (ReconcileSlotAsync): NightlyScheduleSlot, HourlyScheduleSlot.
    FullReconcileSlot
}

// The configuration the write gates read their switches from (MarketplaceSync:WriteGates:<Family>:UseWritePermission) on the paths
// that get no configuration of their own (the outbox, StockProjectionOutbox): the container's singleton, made from the configuration
// AddMarketplaceInfrastructure is given (the host's, the one every other gate path gets injected), read through the path's own
// context (Of). A context made with `new` (the migrator, the lease writes, the design-time factory, a test) has no container and
// gets null: every family's code default (bound). Nothing process-wide, so one host or test never changes another's switches.
internal sealed class WriteGateSwitches(IConfiguration configuration)
{
    public IConfiguration Configuration { get; } = configuration;

    internal static IConfiguration? Of(DbContext db) =>
        (db.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider?.GetService(typeof(WriteGateSwitches)) as WriteGateSwitches)?.Configuration;
}

// What a bound gate decided (own check AND WritePermission), and WritePermission's reasons when it alone refused.
internal sealed record WriteGateVerdict(bool Allowed, IReadOnlyList<WritePermissionReason> Reasons);

// Plan item 6, phase F2: a bound gate lets a write through only when BOTH its own composed check and WritePermission.EvaluateStage
// do (allowed = own && permission: no write refused today is allowed after), over the rows the gate reads, read on the path's
// own context (inside its transaction, if any: the same rows its own gates read, so no other row is locked or seen). Every
// difference is recorded (WriteGateLog.RecordBound, an Error line). A refusal by the own check goes out as today; one by
// WritePermission alone is mapped onto the path's own codes. An evaluation that throws leaves the own decision alone for that call;
// a read that throws fails the path exactly as its own read of the same rows would.
internal static class WriteGateDecision
{
    public const string KeyPrefix = "MarketplaceSync:WriteGates:";

    public static string SwitchKey(WriteGateFamily family) => $"{KeyPrefix}{family}:UseWritePermission";

    // Every family is bound by default since ARC-012 F4 (19 Dec 2026); the switch stays as the way back for one family.
    public static bool DefaultBound(WriteGateFamily family) => Enum.IsDefined(family);

    // The switch as production.env sets it through compose (deploy/compose/compose.production.yaml passes every family with an
    // empty default): missing or empty = the code default; "true"/"false" (any case, trimmed) = that; any other value is a typo
    // and counts as false (the gate's own check alone decides): a typo made while switching a gate off in an emergency must not
    // leave it on. Never an exception on a send path; the host names a typo once at start (Describe).
    public static bool Bound(IConfiguration? configuration, WriteGateFamily family) => Read(configuration, family).Bound;

    private static (bool Bound, string? Unreadable) Read(IConfiguration? configuration, WriteGateFamily family)
    {
        var value = configuration?[SwitchKey(family)]?.Trim();
        if (string.IsNullOrEmpty(value)) return (DefaultBound(family), null);
        return bool.TryParse(value, out var bound) ? (bound, null) : (false, value);
    }

    // The effective value of every family (logged once at start), and the switches whose value is present but not true/false.
    internal static (string Effective, IReadOnlyList<string> Unreadable) Describe(IConfiguration? configuration)
    {
        var read = Enum.GetValues<WriteGateFamily>().Select(family => (Family: family, Value: Read(configuration, family))).ToList();
        return (string.Join(", ", read.Select(x => $"{x.Family}={(x.Value.Bound ? "own gate AND WritePermission" : "own gate")}")),
            [.. read.Where(x => x.Value.Unreadable is not null).Select(x => $"{SwitchKey(x.Family)}=\"{x.Value.Unreadable}\"")]);
    }

    internal static bool GlobalWrites(IConfiguration? configuration) => configuration is { } source && ExternalWriteGate.GlobalWritesEnabled(source);

    private static readonly string[] PriceStockTypes = [MarketplaceExternalWritePolicies.Price, MarketplaceExternalWritePolicies.Stock];
    private static readonly string[] CatchUpTypes = [.. PriceStockTypes, ScheduledJobProducer.StockRetryPolicy, "STOCK_RECONCILE_MEDIUM", "STOCK_RECONCILE_DAILY"];

    // The policy rows a bound stage reads (WritePermission.Gates), and no other: inside a serializable transaction another row
    // read (one the scheduler updates every pass) could make the path's commit fail. WriteGateBindingTests proves the stages do
    // not depend on any other row or on the snapshot fields Snapshot leaves empty.
    internal static IReadOnlyList<string> PolicyTypes(WriteGateStage stage) => stage switch
    {
        WriteGateStage.CatchUpSchedule => CatchUpTypes,
        WriteGateStage.PanelSendService or WriteGateStage.PanelSendSubmit => PanelTypes,
        WriteGateStage.ShipmentJob or WriteGateStage.ReturnJob => OrderActionTypes,
        _ => PriceStockTypes
    };

    private static readonly string[] PanelTypes = [.. PriceStockTypes, MarketplaceExternalWritePolicies.Manual];
    private static readonly string[] OrderActionTypes = [MarketplaceExternalWritePolicies.Shipment, MarketplaceExternalWritePolicies.Return];

    // The stages a light snapshot answers (WriteGateBindingTests proves each reads nothing else); the others load the full one.
    internal static readonly IReadOnlySet<WriteGateStage> LightStages = new HashSet<WriteGateStage>
    {
        WriteGateStage.ChangeEnqueue, WriteGateStage.AutomaticDispatch, WriteGateStage.AutomaticSubmit, WriteGateStage.CatchUpSchedule, WriteGateStage.FullReconcileStart,
        WriteGateStage.PanelSendService, WriteGateStage.PanelSendSubmit, WriteGateStage.ShipmentJob, WriteGateStage.ReturnJob
    };

    // The snapshot of a bound stage: the connection, the server's flag and the policy rows; nothing else is read by those stages.
    internal static WriteGateSnapshot Snapshot(PlatformConnection connection, bool globalWrites, IEnumerable<ConnectionSyncPolicy> policies) =>
        new(connection, globalWrites, InvoiceDeliveryWrites: false, HepsiburadaAuthenticationMode: null, [.. policies.OrderBy(x => x.Id)], Capabilities: [],
            Schedule: null, OrderCursorExists: false, OrderFreshnessMaxWaitSeconds: 0, HasActiveCredential: false);

    internal static async Task<ILookup<Guid, ConnectionSyncPolicy>> PoliciesAsync(AppDbContext db, Guid tenantId, IEnumerable<Guid> connectionIds, WriteGateStage stage, CancellationToken cancellationToken)
    {
        var ids = connectionIds.Distinct().ToArray();
        var types = PolicyTypes(stage).ToArray();
        var rows = ids.Length == 0 ? [] : await db.ConnectionSyncPolicies.AsNoTracking()
            .Where(x => x.TenantId == tenantId && ids.Contains(x.ConnectionId) && types.Contains(x.ResourceType))
            .OrderBy(x => x.Id).ToListAsync(cancellationToken);
        return rows.ToLookup(x => x.ConnectionId);
    }

    // A bound gate: the write goes only when BOTH the gate's own check (legacy) and WritePermission let it through
    // (allowed = legacy && permission), so no write refused today is ever allowed; a refusal by the gate's own check goes out as
    // today (the caller keeps its code and text), one by WritePermission alone with its reasons. Every difference is recorded, in
    // both directions (an Error line). An evaluation that throws is logged as an Error and the gate's own decision stands alone for
    // that call (today's behaviour; a stock change is never dropped because of it). log: the deciding context's (WriteGateLog.Of).
    internal static WriteGateVerdict Decide(WriteGateLog log, string path, WriteGateStage stage, WriteGateSnapshot snapshot, bool legacy)
    {
        bool passes;
        IReadOnlyList<WritePermissionReason> reasons;
        try { (passes, reasons) = WritePermission.EvaluateStage(snapshot, stage); }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            log.ReportBoundFailure(path, exception);
            return new(legacy, []);
        }
        log.RecordBound(path, stage, legacy, passes, snapshot.Connection, reasons);
        return legacy && passes ? new(true, []) : new(false, passes ? [] : reasons);
    }

    // One connection: off, the gate's own decision stands; on, WritePermission's over the connection the path loaded.
    internal static async Task<WriteGateVerdict> DecideAsync(AppDbContext db, IConfiguration? configuration, WriteGateFamily family, string path, WriteGateStage stage,
        PlatformConnection connection, bool legacy, CancellationToken cancellationToken, bool? globalWrites = null)
    {
        if (!Bound(configuration, family)) return new(legacy, []);
        var policies = await PoliciesAsync(db, connection.TenantId, [connection.Id], stage, cancellationToken);
        return Decide(WriteGateLog.Of(db), path, stage, Snapshot(connection, globalWrites ?? GlobalWrites(configuration), policies[connection.Id]), legacy);
    }

    // A connection the path knows by id (switched off, nothing is read). A light stage reads the connection and its rows; the others
    // the full stored state (WriteGateSnapshot.LoadAsync, the Yazma Durumu reads). A connection that is gone is refused.
    internal static async Task<WriteGateVerdict> DecideByIdAsync(AppDbContext db, IConfiguration? configuration, WriteGateFamily family, string path, WriteGateStage stage,
        Guid tenantId, Guid connectionId, bool legacy, CancellationToken cancellationToken)
    {
        if (!Bound(configuration, family)) return new(legacy, []);
        WriteGateSnapshot? snapshot;
        if (LightStages.Contains(stage))
        {
            var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId, cancellationToken);
            snapshot = connection is null ? null : Snapshot(connection, GlobalWrites(configuration), (await PoliciesAsync(db, tenantId, [connectionId], stage, cancellationToken))[connectionId]);
        }
        else snapshot = await WriteGateSnapshot.LoadAsync(db, configuration ?? Empty, tenantId, connectionId, cancellationToken);
        return snapshot is null ? new(false, [WritePermission.Reasons.Fallback("CONNECTION_NOT_FOUND")]) : Decide(WriteGateLog.Of(db), path, stage, snapshot, legacy);
    }

    private static readonly IConfiguration Empty = new ConfigurationBuilder().Build();

    // The label the invoice link queue was measured and is counted under (its old home, kept: it is data).
    private const string InvoicePath = "InvoicingJobProcessor.QueueMarketplaceDeliveryAfterDocument";

    // InvoiceFollowUpJobs.QueueMarketplaceDeliveryAfterDocument: skip is InvoiceMarketplaceAutoDeliveryPolicy.SkipReason (null: the
    // invoice is queued for delivery). Bound to the InvoiceQueue stage, which takes the document link as ready: a missing link is an
    // item condition that also hides every other reason, so that answer stays the policy's alone. A refusal by the policy keeps its
    // own code; one by WritePermission alone is named as the policy names its skips. It can only hold a delivery back, never queue
    // one the policy did not (no invoice is sent by this: the delivery job is the owner-approved invoice's own follow-up).
    internal static async Task<string?> InvoiceQueueAsync(AppDbContext db, IConfiguration configuration, Guid tenantId, PlatformConnection? connection, string? skip, CancellationToken cancellationToken)
    {
        if (connection is null || skip == InvoiceMarketplaceAutoDeliveryPolicy.LinkMissingCode) return skip;
        var verdict = await DecideByIdAsync(db, configuration, WriteGateFamily.InvoiceLink, InvoicePath, WriteGateStage.InvoiceQueue, tenantId, connection.Id, skip is null, cancellationToken);
        return verdict.Allowed ? null : skip ?? InvoiceSkip(verdict.Reasons);
    }

    // FullStockReconcileRuns.StartScheduleAsync: the slot's schedule stage (NightlyScheduleSlot for the deep run, HourlyScheduleSlot for
    // an hourly cycle) over what the slot itself read: the connection, its schedule, the open run it found, the server's flag and the
    // connection's PRICE_WRITE/STOCK_WRITE rows (no other row). own: the slot's own answer (its write gate open, no paused deep run, a
    // slot that sends). Every slot with a connection is decided and counted; the answer is a skip reason (WritePermission's first, as
    // the flow row shows it) only where the slot's own answer was open and WritePermission alone refused; null otherwise, or switched off.
    internal static async Task<string?> ReconcileSlotAsync(AppDbContext db, IConfiguration configuration, FullStockReconcileSchedule schedule, PlatformConnection? connection,
        FullStockReconcileRun? openRun, bool hourly, bool global, bool own, CancellationToken cancellationToken)
    {
        if (connection is null || !Bound(configuration, WriteGateFamily.FullReconcileSlot)) return null;
        var stage = hourly ? WriteGateStage.HourlyScheduleSlot : WriteGateStage.NightlyScheduleSlot;
        var policies = await PoliciesAsync(db, connection.TenantId, [connection.Id], stage, cancellationToken);
        var snapshot = Snapshot(connection, global, policies[connection.Id]) with { Schedule = schedule, OpenRun = openRun };
        var verdict = Decide(WriteGateLog.Of(db), $"FullStockReconcileRuns.StartScheduleAsync ({(hourly ? "hourly cycle" : "deep run")})", stage, snapshot, own);
        return verdict.Allowed || !own ? null : verdict.Reasons.FirstOrDefault()?.Message ?? "Otomatik fiyat-stok yazması kapalı.";
    }

    // WritePermission's refusal of an invoice link the delivery policy let through (a difference the comparison logs), as the policy
    // names its own skips (InvoiceMarketplaceAutoDeliveryPolicy).
    internal static string InvoiceSkip(IReadOnlyList<WritePermissionReason> reasons)
    {
        bool Has(string code) => reasons.Any(x => x.Code == code);
        return Has(WritePermission.Reasons.PlatformUnsupported.Code) ? InvoiceMarketplaceAutoDeliveryPolicy.PlatformUnsupportedCode
            : Has(WritePermission.Reasons.GlobalOff.Code) || Has(WritePermission.Reasons.InvoiceDeliveryOff.Code) ? InvoiceMarketplaceAutoDeliveryPolicy.WritesOffCode
            : Has(WritePermission.Reasons.SwitchOff.Code) ? InvoiceMarketplaceAutoDeliveryPolicy.ConnectionWritesOffCode
            : Has(WritePermission.Reasons.CapabilityMissing([]).Code) ? InvoiceMarketplaceAutoDeliveryPolicy.ShopifyScopeMissingCode
            : InvoiceMarketplaceAutoDeliveryPolicy.ConnectionNotLiveCode;
    }

    // Several connections judged by one gate (legacyOpen: those its own check let through): the ones that may be written. Off, the
    // gate's own set stands. connections: the judged connections as the path loaded them, or null to read them by id.
    internal static async Task<HashSet<Guid>> DecideManyAsync(AppDbContext db, IConfiguration? configuration, WriteGateFamily family, string path, WriteGateStage stage,
        Guid tenantId, IEnumerable<Guid> judged, IReadOnlySet<Guid> legacyOpen, CancellationToken cancellationToken, IReadOnlyCollection<PlatformConnection>? connections = null)
    {
        if (!Bound(configuration, family)) return [.. legacyOpen];
        var ids = judged.Distinct().ToArray();
        if (ids.Length == 0) return [];
        var loaded = connections ?? await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && ids.Contains(x.Id)).ToListAsync(cancellationToken);
        var policies = await PoliciesAsync(db, tenantId, ids, stage, cancellationToken);
        return DecideLoaded(WriteGateLog.Of(db), configuration, family, path, stage, tenantId, ids, legacyOpen, loaded, policies.SelectMany(x => x).ToList(), GlobalWrites(configuration));
    }

    // The same over rows the gate's own check already read (the outbox: AutomaticPriceStockWrites.OpenConnectionRowsAsync, which
    // reads the connections and their PRICE_WRITE/STOCK_WRITE rows): no read of its own. globalWrites: the server flag as the caller
    // has it; the outbox passes false and reads no flag (ChangeEnqueue does not depend on it, WriteGateBindingTests; its own check never read it).
    internal static HashSet<Guid> DecideLoaded(WriteGateLog log, IConfiguration? configuration, WriteGateFamily family, string path, WriteGateStage stage, Guid tenantId,
        IEnumerable<Guid> judged, IReadOnlySet<Guid> legacyOpen, IReadOnlyCollection<PlatformConnection> connections, IReadOnlyCollection<ConnectionSyncPolicy> policies, bool globalWrites)
    {
        if (!Bound(configuration, family)) return [.. legacyOpen];
        var byId = connections.Where(x => x.TenantId == tenantId).DistinctBy(x => x.Id).ToDictionary(x => x.Id);
        var types = PolicyTypes(stage);
        var rows = policies.Where(x => x.TenantId == tenantId && types.Contains(x.ResourceType)).ToLookup(x => x.ConnectionId);
        var open = new HashSet<Guid>();
        foreach (var id in judged.Distinct())
            // A connection that is gone cannot be written (its own gate found none either).
            if (byId.TryGetValue(id, out var connection) && Decide(log, path, stage, Snapshot(connection, globalWrites, rows[id]), legacyOpen.Contains(id)).Allowed) open.Add(id);
        return open;
    }

    // ScheduledJobProducer.EnqueueDueAsync: bound, WritePermission's CatchUpSchedule stage must also pass for each connection whose
    // catch-up flow is on; the set's other members (connections the scheduler never asks about the catch-up) stay as the gates said.
    internal static async Task<HashSet<Guid>> CatchUpAsync(AppDbContext db, IConfiguration configuration, IReadOnlyCollection<PlatformConnection> catchUps, HashSet<Guid> open, CancellationToken cancellationToken)
    {
        const string path = "ScheduledJobProducer.EnqueueDueAsync (catch-up)";
        if (!Bound(configuration, WriteGateFamily.CatchUpSchedule)) return open;
        var decided = new HashSet<Guid>(open);
        foreach (var tenant in catchUps.GroupBy(x => x.TenantId))
        {
            using var part = db.ServeTenant(tenant.Key);
            var judged = tenant.Select(x => x.Id).ToList();
            decided.ExceptWith(judged);
            decided.UnionWith(await DecideManyAsync(db, configuration, WriteGateFamily.CatchUpSchedule, path, WriteGateStage.CatchUpSchedule, tenant.Key, judged, open, cancellationToken, [.. tenant]));
        }
        return decided;
    }

    // FullStockReconcileRuns.StartScheduleAsync: the slot's write gate, as the reason the slot shows when it closes (SkipReason).
    // Bound, WritePermission's FullReconcileStart stage must also pass; a refusal keeps the gate's own reason or, where the gate let it
    // through, the reason SkipReason gives with the automatic writes closed (the one input the two read from different code).
    internal static async Task<string?> ReconcileStartAsync(AppDbContext db, IConfiguration configuration, PlatformConnection connection, bool automaticWritesOpen, bool global, CancellationToken cancellationToken)
    {
        var own = FullStockReconcileRuns.SkipReason(connection, automaticWritesOpen, global);
        var verdict = await DecideAsync(db, configuration, WriteGateFamily.FullReconcileStart, "FullStockReconcileRuns.StartScheduleAsync (gate)", WriteGateStage.FullReconcileStart,
            connection, own is null, cancellationToken, global);
        return verdict.Allowed ? null : own ?? FullStockReconcileRuns.SkipReason(connection, automaticWritesOpen: false, global) ?? "Otomatik fiyat-stok yazması kapalı.";
    }
}
