using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-012 phase F4 (19 Dec 2026): the last four gate families are bound like the first eight (own gate AND WritePermission's stage).
// The shadow's journal of 16-19 Dec 2026 showed 0 differences for them (publication SUBMIT 11 comparisons, full-reconcile slots 366,
// invoice link 0 in those days and 5 since 10 Dec, order actions 0: no shipment or return action job ran); so, as for the panel send
// in F3, the equality is proved here over each family's whole input space: for every state in the gate's domain, the gate's own
// check (composed as its path composes it, from the same helpers it calls) and WritePermission's stage over the snapshot the binding
// reads are equal. The publication SUBMIT and the invoice link queue read the full stored state (WriteGateSnapshot.LoadAsync), the
// order action jobs the light one, a slot the light one with the schedule and the open run the slot itself read.
public sealed partial class WriteGateBindingTests
{
    private static readonly DateTimeOffset Seen = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);

    // One state of an F4 gate: the shared State (platform, status, environment, server flag, switch, rows) and what these gates read
    // besides: Hepsiburada's mode, the capability records ("none", "verified" or "stale": recorded but never verified), the invoice
    // delivery flag, and for a slot the schedule's frequency and cycle mode, an open run and whether the slot is an hourly cycle.
    internal sealed record F4State(State Base, bool HepsiburadaBasic = true, string Evidence = "verified", bool InvoiceWrites = true,
        string Frequency = FullStockReconcilePolicy.Daily, string? CycleMode = null, string? OpenRun = null, bool Hourly = false)
    {
        public List<PlatformCapability> Capabilities()
        {
            if (Evidence == "none") return [];
            var rows = new GateState(Base.Platform, Environment: Base.Environment).CapabilityRows(Base.TenantId, Base.ConnectionId).ToList();
            if (Evidence == "stale") rows.ForEach(row => row.VerifiedAt = null);
            return rows;
        }

        public FullStockReconcileSchedule Schedule() => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = Base.TenantId,
            ConnectionId = Base.ConnectionId,
            Frequency = Frequency,
            Hour = 3,
            Minute = 0,
            DayOfWeek = 1,
            Mode = "FULL",
            CycleMode = FullStockReconcilePolicy.SubDaily(Frequency) ? CycleMode : null,
            UpdatedAt = Seen
        };

        public FullStockReconcileRun? Run() => new GateState(Base.Platform, OpenRun: OpenRun).RunRow(Base.TenantId, Base.ConnectionId, Seen);

        // What WriteGateSnapshot.LoadAsync reads for this state (the publication SUBMIT and the invoice link queue decide over it).
        public WriteGateSnapshot Full(PlatformConnection connection, List<ConnectionSyncPolicy> rows) =>
            new(connection, Base.Global, InvoiceWrites, HepsiburadaBasic ? "BASIC" : null, rows, Capabilities(), Schedule(), OrderCursorExists: false,
                OrderFreshnessMaxWaitSeconds: 600, HasActiveCredential: true, OpenRun: Run());
    }

    private static readonly string[] EvidenceKinds = ["none", "verified", "stale"];
    private static readonly string[] Switches = ["on", "off", "unreadable"];

    private static IEnumerable<State> Connections()
    {
        foreach (var platform in GateState.Platforms)
            foreach (var status in Statuses)
                foreach (var environment in Environments)
                    foreach (var global in new[] { false, true })
                        foreach (var writeSwitch in Switches)
                            yield return new(platform, status, environment, global, writeSwitch, true, true, true, true, false);
    }

    // Every state each F4 stage distinguishes, with the stage it is decided by.
    internal static IEnumerable<(WriteGateStage Stage, F4State State)> F4Cases()
    {
        foreach (var connection in Connections())
        {
            // The product create SUBMIT: PTT AVM's MANUAL_WRITE row, Hepsiburada's mode and its publication evidence.
            foreach (var manual in Rows)
                foreach (var basic in new[] { false, true })
                    foreach (var evidence in EvidenceKinds)
                        yield return (WriteGateStage.PublicationSubmit, new(connection with { Manual = manual }, HepsiburadaBasic: basic, Evidence: evidence));
            // The invoice link queue: the delivery flag and Shopify's INVOICE_DELIVER record.
            foreach (var invoiceWrites in new[] { false, true })
                foreach (var evidence in EvidenceKinds)
                    yield return (WriteGateStage.InvoiceQueue, new(connection, Evidence: evidence, InvoiceWrites: invoiceWrites));
            // The action jobs: the SHIPMENT_WRITE and RETURN_WRITE rows missing, off or on.
            foreach (var shipment in Rows)
                foreach (var returns in Rows)
                {
                    var order = new F4State(connection with { Shipment = shipment, Return = returns });
                    yield return (WriteGateStage.ShipmentJob, order);
                    yield return (WriteGateStage.ReturnJob, order);
                }
        }
        // The slots: the gate's rows (the switch on or off, the automatic writes open or not), the frequency, the cycle mode, an open
        // run, a deep run or an hourly cycle.
        foreach (var platform in GateState.Platforms)
            foreach (var status in Statuses)
                foreach (var environment in Environments)
                    foreach (var global in new[] { false, true })
                        foreach (var writeSwitch in new[] { "on", "off" })
                            foreach (var (price, stock) in new (bool?, bool?)[] { (true, true), (false, true), (null, true), (true, false) })
                                foreach (var frequency in new[] { FullStockReconcilePolicy.Daily, FullStockReconcilePolicy.Weekly, FullStockReconcilePolicy.Hourly, FullStockReconcilePolicy.Every4Hours })
                                    foreach (var cycleMode in new[] { null, FullStockReconcileModes.Shadow, FullStockReconcileModes.Diff })
                                        foreach (var openRun in new[] { null, "PAUSED", "PAUSED_HOURLY", "RUNNING" })
                                            foreach (var hourly in new[] { false, true })
                                                yield return (hourly ? WriteGateStage.HourlyScheduleSlot : WriteGateStage.NightlyScheduleSlot,
                                                    new(new State(platform, status, environment, global, writeSwitch, price, stock, true, true, false), Frequency: frequency, CycleMode: cycleMode,
                                                        OpenRun: openRun, Hourly: hourly));
    }

    // The open run the slot finds (StartScheduleAsync): read only when its write gate is open; an hourly cycle the deep run finds on a
    // sub-daily schedule is closed first (the seeded runs have sent nothing, so none is waited for).
    private static FullStockReconcileRun? SlotRun(F4State state, bool gateOpen) =>
        !gateOpen || state.Run() is not { } run ? null
        : run.Cycle == FullStockReconcileCycles.Hourly && !state.Hourly && FullStockReconcilePolicy.SubDaily(state.Frequency) ? null
        : run;

    private static bool SlotGateOpen(F4State state, PlatformConnection connection, List<ConnectionSyncPolicy> rows) =>
        FullStockReconcileRuns.Platforms.Contains(state.Base.Platform) && FullStockReconcileRuns.SkipReason(connection, Open(connection, rows), state.Base.Global) is null;

    // (in the gate's domain, its own decision), composed as each path composes it today.
    private static (bool InDomain, bool Own) LegacyF4(WriteGateStage stage, F4State state, PlatformConnection connection, List<ConnectionSyncPolicy> rows)
    {
        var platform = state.Base.Platform;
        var capabilities = state.Capabilities();
        bool Verified(string code) => capabilities.Where(x => x.Code == code).ToList() is [var one] && CapabilityEvidencePolicy.IsVerifiedWriteCapability(one, connection, code);
        switch (stage)
        {
            // ProductJobService.SubmitProductCreate after the processor's CONNECTION_INACTIVE: JobWriteSwitches.ExternalWriteMasterAllowedAsync,
            // PttAvmManualWritesAllowedAsync (PTT AVM), Hepsiburada:AuthenticationMode BASIC and HasHepsiburadaPublicationEvidenceAsync.
            case WriteGateStage.PublicationSubmit:
                var required = HepsiburadaStageCertificationPolicy.PublicationEvidenceCapabilities(connection);
                return (state.Base.Runs, Writes(state.Base, connection)
                    && (!PttAvmManualWritePolicy.Applies(platform)
                        || PttAvmManualWritePolicy.Decide(masterWritesEnabled: true, rows.SingleOrDefault(x => x.ResourceType == MarketplaceExternalWritePolicies.Manual)?.Enabled) == PttAvmManualWriteDecision.Allowed)
                    && (platform != PlatformCodes.Hepsiburada || state.HepsiburadaBasic && required.Length > 0
                        && required.All(code => CapabilityEvidencePolicy.IsVerifiedWriteCapability(capabilities.SingleOrDefault(x => x.Code == code), connection, code))));
            // InvoiceFollowUpJobs.QueueMarketplaceDeliveryAfterDocument, asked for any connection the invoice's package names, with the
            // document link ready (a missing one is the policy's own answer, never decided): SkipReason and ShopifyWriteScopeVerifiedAsync.
            case WriteGateStage.InvoiceQueue:
                return (true, InvoiceMarketplaceAutoDeliveryPolicy.SkipReason(platform, connection.Status, connection.Environment, connection.SettingsJson, state.Base.Global, state.InvoiceWrites,
                    documentLinkReady: true, platform == PlatformCodes.Shopify && Verified(InvoicingCapabilities.InvoiceDeliver)) is null);
            // ActionJobService after the processor's CONNECTION_INACTIVE: JobWriteSwitches.ExternalWriteAllowedAsync (the switches, the
            // policy row not switched off).
            case WriteGateStage.ShipmentJob or WriteGateStage.ReturnJob:
                var policy = stage == WriteGateStage.ShipmentJob ? MarketplaceExternalWritePolicies.Shipment : MarketplaceExternalWritePolicies.Return;
                return (state.Base.Runs, Writes(state.Base, connection) && rows.SingleOrDefault(x => x.ResourceType == policy) is not { Enabled: false });
            // FullStockReconcileRuns.StartScheduleAsync for a due slot (an hourly cycle only on a sub-daily schedule): its write gate
            // open (ReconcileStartAsync), no paused deep run, and a cycle only in DIFF where the frequency allows one.
            case WriteGateStage.NightlyScheduleSlot or WriteGateStage.HourlyScheduleSlot:
                var gateOpen = SlotGateOpen(state, connection, rows);
                var pausedDeepRun = SlotRun(state, gateOpen) is { Status: FullStockReconcilePolicy.Paused, Cycle: null };
                var storedCycleMode = FullStockReconcilePolicy.SubDaily(state.Frequency) ? state.CycleMode : null;
                var mode = FullStockReconcileModes.ParseCycle(storedCycleMode) ?? FullStockReconcileModes.DefaultCycle;
                var sends = !state.Hourly || mode == FullStockReconcileModes.Diff && FullStockReconcilePolicy.SubDailyRefusal(platform, state.Frequency, mode) is null;
                return (!state.Hourly || FullStockReconcilePolicy.SubDaily(state.Frequency), gateOpen && !pausedDeepRun && sends);
            default:
                throw new ArgumentOutOfRangeException(nameof(stage));
        }
    }

    // The snapshot each binding decides over: the full stored state (DecideByIdAsync), the light one (an action job), or the light one
    // with what the slot read (ReconcileSlotAsync).
    private static WriteGateSnapshot SnapshotF4(WriteGateStage stage, F4State state, PlatformConnection connection, List<ConnectionSyncPolicy> rows)
    {
        if (stage is WriteGateStage.PublicationSubmit or WriteGateStage.InvoiceQueue) return state.Full(connection, rows);
        var light = WriteGateDecision.Snapshot(connection, state.Base.Global, rows.Where(x => WriteGateDecision.PolicyTypes(stage).Contains(x.ResourceType)));
        return stage is WriteGateStage.ShipmentJob or WriteGateStage.ReturnJob ? light
            : light with { Schedule = state.Schedule(), OpenRun = SlotRun(state, SlotGateOpen(state, connection, rows)) };
    }

    [Fact]
    public void TheF4Gates_DecideExactlyAsTheirOwnGates_OverTheWholeInputSpace()
    {
        var differences = new List<string>();
        var counts = new Dictionary<WriteGateStage, (int InDomain, int Allowed, int Refused)>();
        foreach (var (stage, state) in F4Cases())
        {
            var connection = state.Base.Connection();
            var rows = state.Base.Policies();
            var (inDomain, own) = LegacyF4(stage, state, connection, rows);
            if (!inDomain) continue;
            var decided = WritePermission.EvaluateStage(SnapshotF4(stage, state, connection, rows), stage).Passes;
            var count = counts.GetValueOrDefault(stage);
            counts[stage] = (count.InDomain + 1, count.Allowed + (own ? 1 : 0), count.Refused + (own ? 0 : 1));
            if (decided != own && differences.Count < 20) differences.Add($"{stage} {state}: own {own}, WritePermission {decided}");
        }
        Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences));
        Assert.Equal(6, counts.Count);
        // The matrix is not vacuous: every gate both allows and refuses somewhere in its domain.
        Assert.All(counts, pair => Assert.True(pair.Value.Allowed > 0 && pair.Value.Refused > 0, $"{pair.Key}: {pair.Value}"));
    }

    // The order action stages read nothing the light snapshot leaves out: the same answer from the full stored state.
    [Fact]
    public void TheOrderActionStages_AnswerTheSame_FromTheLightAndTheFullSnapshot()
    {
        var compared = 0;
        foreach (var (stage, state) in F4Cases().Where(x => x.Stage is WriteGateStage.ShipmentJob or WriteGateStage.ReturnJob))
        {
            var connection = state.Base.Connection();
            var rows = state.Base.Policies();
            Assert.Equal(WritePermission.EvaluateStage(state.Full(connection, rows), stage).Passes, WritePermission.EvaluateStage(SnapshotF4(stage, state, connection, rows), stage).Passes);
            compared++;
        }
        Assert.True(compared > 5_000, $"only {compared}");
    }

    // ARC-012 phase F4: the decision table of the four families, family x state x expected decision, written out. Extra names what
    // the row changes from a live connection with everything on: manual=, shipment=, return= (on, off, missing), nobasic (Hepsiburada's
    // mode), evidence= (none, verified, stale), invoice=off (the delivery flag), freq=, cycle=, run= (PAUSED, PAUSED_HOURLY, RUNNING)
    // and hourly (the slot is an hourly cycle). Each row pins what the family's own gate decides today and that the bound decision
    // (own AND WritePermission) is the same.
    [Theory]
    // Publication (the product create SUBMIT): a running connection, both switches; PTT AVM its MANUAL_WRITE row; Hepsiburada BASIC
    // and its verified evidence (Shopify's scopes are the service's and the adapter's gate, not the SUBMIT's).
    [InlineData("Publication", "N11", "ACTIVE", "PRODUCTION", true, "on", "", true)]
    [InlineData("Publication", "N11", "VERIFIED", "STAGE", true, "on", "", true)]
    [InlineData("Publication", "TRENDYOL", "ACTIVE", "PRODUCTION", false, "on", "", false)]
    [InlineData("Publication", "PAZARAMA", "ACTIVE", "PRODUCTION", true, "unreadable", "", false)]
    [InlineData("Publication", "PTTAVM", "ACTIVE", "PRODUCTION", true, "on", "manual=off", false)]
    [InlineData("Publication", "PTTAVM", "ACTIVE", "PRODUCTION", true, "on", "manual=missing", false)]
    [InlineData("Publication", "HEPSIBURADA", "ACTIVE", "PRODUCTION", true, "on", "", true)]
    [InlineData("Publication", "HEPSIBURADA", "ACTIVE", "PRODUCTION", true, "on", "nobasic", false)]
    [InlineData("Publication", "HEPSIBURADA", "ACTIVE", "PRODUCTION", true, "on", "evidence=stale", false)]
    [InlineData("Publication", "SHOPIFY", "ACTIVE", "PRODUCTION", true, "on", "evidence=none", true)]
    // InvoiceLink (the invoice link queue): a delivery platform, both server flags, an ACTIVE PRODUCTION connection with its switch
    // on; Shopify its verified INVOICE_DELIVER.
    [InlineData("InvoiceLink", "TRENDYOL", "ACTIVE", "PRODUCTION", true, "on", "", true)]
    [InlineData("InvoiceLink", "N11", "VERIFIED", "PRODUCTION", true, "on", "", false)]
    [InlineData("InvoiceLink", "N11", "ACTIVE", "STAGE", true, "on", "", false)]
    [InlineData("InvoiceLink", "HEPSIBURADA", "ACTIVE", "PRODUCTION", true, "on", "invoice=off", false)]
    [InlineData("InvoiceLink", "PAZARAMA", "ACTIVE", "PRODUCTION", true, "off", "", false)]
    [InlineData("InvoiceLink", "PTTAVM", "ACTIVE", "PRODUCTION", false, "on", "", false)]
    [InlineData("InvoiceLink", "SHOPIFY", "ACTIVE", "PRODUCTION", true, "on", "", true)]
    [InlineData("InvoiceLink", "SHOPIFY", "ACTIVE", "PRODUCTION", true, "on", "evidence=stale", false)]
    // OrderAction (the shipment and return action jobs, both stages): a running connection in any environment, both switches, the
    // SHIPMENT_WRITE / RETURN_WRITE row not switched off (a missing row passes).
    [InlineData("OrderAction", "TRENDYOL", "ACTIVE", "PRODUCTION", true, "on", "shipment=on,return=on", true)]
    [InlineData("OrderAction", "N11", "VERIFIED", "STAGE", true, "on", "shipment=missing,return=missing", true)]
    [InlineData("OrderAction", "HEPSIBURADA", "ACTIVE", "PRODUCTION", true, "on", "shipment=off,return=off", false)]
    [InlineData("OrderAction", "PAZARAMA", "ACTIVE", "PRODUCTION", false, "on", "shipment=on,return=on", false)]
    [InlineData("OrderAction", "SHOPIFY", "ACTIVE", "SANDBOX", true, "unreadable", "shipment=on,return=on", false)]
    // FullReconcileSlot: the slot's write gate (SkipReason), no paused deep run (a running run is a moment's hold), an hourly cycle
    // only in DIFF and never on PTT AVM.
    [InlineData("FullReconcileSlot", "N11", "ACTIVE", "PRODUCTION", true, "on", "freq=DAILY", true)]
    [InlineData("FullReconcileSlot", "N11", "ACTIVE", "PRODUCTION", false, "on", "freq=DAILY", false)]
    [InlineData("FullReconcileSlot", "N11", "ACTIVE", "PRODUCTION", true, "on", "freq=WEEKLY,run=PAUSED", false)]
    [InlineData("FullReconcileSlot", "N11", "ACTIVE", "PRODUCTION", true, "on", "freq=HOURLY,cycle=DIFF,run=RUNNING", true)]
    [InlineData("FullReconcileSlot", "PAZARAMA", "ACTIVE", "PRODUCTION", true, "on", "freq=HOURLY,cycle=DIFF,run=PAUSED_HOURLY", true)]
    [InlineData("FullReconcileSlot", "TRENDYOL", "ACTIVE", "PRODUCTION", true, "on", "freq=HOURLY,cycle=DIFF,hourly", true)]
    [InlineData("FullReconcileSlot", "TRENDYOL", "ACTIVE", "PRODUCTION", true, "on", "freq=EVERY_4_HOURS,cycle=SHADOW,hourly", false)]
    [InlineData("FullReconcileSlot", "PTTAVM", "ACTIVE", "PRODUCTION", true, "on", "freq=HOURLY,cycle=DIFF,hourly", false)]
    [InlineData("FullReconcileSlot", "HEPSIBURADA", "ACTIVE", "STAGE", true, "on", "freq=DAILY", false)]
    public void TheDecisionTable_F4FamilyByState_IsTheOwnGatesDecision(string family, string platform, string status, string environment, bool global, string writeSwitch,
        string extra, bool expected)
    {
        var decisions = new WriteGateLog(logger: null);
        using var _ = WriteGateLog.Use(decisions);
        var bound = Enum.Parse<WriteGateFamily>(family);
        Assert.True(WriteGateDecision.Bound(new ConfigurationBuilder().Build(), bound), $"{family} is not bound by default");
        var state = Parse(new State(platform, status, environment, global, writeSwitch, true, true, true, true, false), extra);
        var stages = bound switch
        {
            WriteGateFamily.Publication => new[] { WriteGateStage.PublicationSubmit },
            WriteGateFamily.InvoiceLink => new[] { WriteGateStage.InvoiceQueue },
            WriteGateFamily.OrderAction => new[] { WriteGateStage.ShipmentJob, WriteGateStage.ReturnJob },
            WriteGateFamily.FullReconcileSlot => new[] { state.Hourly ? WriteGateStage.HourlyScheduleSlot : WriteGateStage.NightlyScheduleSlot },
            _ => throw new ArgumentOutOfRangeException(nameof(family), family, "not an F4 family")
        };
        var connection = state.Base.Connection();
        var rows = state.Base.Policies();
        foreach (var stage in stages)
        {
            var (inDomain, own) = LegacyF4(stage, state, connection, rows);
            Assert.True(inDomain, $"{family} {state} is not asked by its path");
            Assert.Equal(expected, own);
            Assert.Equal(expected, WriteGateDecision.Decide(family, stage, SnapshotF4(stage, state, connection, rows), own).Allowed);
        }
        Assert.Equal(stages.Length, decisions.Compared);
        Assert.Equal(0, decisions.Mismatched);
    }

    private static F4State Parse(State connection, string extra)
    {
        var state = new F4State(connection);
        static bool? RowValue(string value) => value switch { "on" => true, "off" => false, "missing" => null, _ => throw new ArgumentException(value) };
        foreach (var token in extra.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var (name, value) = token.Split('=') is [var key, var text] ? (key, text) : (token, "");
            state = name switch
            {
                "manual" => state with { Base = state.Base with { Manual = RowValue(value) } },
                "shipment" => state with { Base = state.Base with { Shipment = RowValue(value) } },
                "return" => state with { Base = state.Base with { Return = RowValue(value) } },
                "nobasic" => state with { HepsiburadaBasic = false },
                "evidence" => state with { Evidence = value },
                "invoice" => state with { InvoiceWrites = value != "off" },
                "freq" => state with { Frequency = value },
                "cycle" => state with { CycleMode = value },
                "run" => state with { OpenRun = value },
                "hourly" => state with { Hourly = true },
                _ => throw new ArgumentException($"unknown extra {token}")
            };
        }
        return state;
    }
}
