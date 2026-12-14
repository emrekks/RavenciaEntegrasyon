using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Plan item 6, phase F2 (14 Dec 2026): the five bound gate families take their decision from WritePermission.EvaluateStage over the
// rows WriteGateDecision reads. Proved here over the whole input space those gates distinguish (every platform x status x
// environment x server flag x connection switch, readable or not x PRICE_WRITE x STOCK_WRITE row missing/off/on x the catch-up row
// missing/off/on, user-saved or not x a retired stock row on or not): for every state in each gate's domain, the gate's own check
// (as each path composes it, from the same helpers it calls) and WritePermission's decision are equal, so no write the gates refuse
// today is allowed and none they allow is refused. Also: the stages read no row and no snapshot field WriteGateDecision leaves out.
public sealed class WriteGateBindingTests
{
    private static readonly string[] Statuses = [ConnectionStatus.Active, ConnectionStatus.Verified, "DISABLED"];
    private static readonly string[] Environments = ["PRODUCTION", "STAGE", "SANDBOX"];
    private static readonly bool?[] Rows = [null, false, true];
    private static readonly DateTimeOffset At = new(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);

    internal sealed record State(string Platform, string Status, string Environment, bool Global, string Switch, bool? Price, bool? Stock, bool? CatchUp, bool CatchUpUserDefined, bool RetiredOn)
    {
        public Guid TenantId { get; } = Guid.CreateVersion7();
        public Guid ConnectionId { get; } = Guid.CreateVersion7();

        public PlatformConnection Connection() => new()
        {
            Id = ConnectionId,
            TenantId = TenantId,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = Platform,
            Environment = Environment,
            DisplayName = Platform,
            ExternalStoreId = GateState.StoreId,
            Status = Status,
            ApiVersion = Platform == "TRENDYOL" ? "V2" : "V1",
            SettingsJson = Switch switch
            {
                "on" => """{"ExternalWritesEnabled":true,"UserAgentIdentity":"store-wp - Ravencia"}""",
                "off" => """{"ExternalWritesEnabled":false,"UserAgentIdentity":"store-wp - Ravencia"}""",
                _ => "{not json"
            }
        };

        // Every row of the connection: the gate rows of the state, plus rows of other flows (which no bound stage may read).
        public List<ConnectionSyncPolicy> Policies()
        {
            var rows = new List<ConnectionSyncPolicy>();
            void Add(string type, bool? enabled, bool userDefined = true)
            {
                if (enabled is { } on)
                    rows.Add(new() { Id = Guid.CreateVersion7(), TenantId = TenantId, ConnectionId = ConnectionId, ResourceType = type, Enabled = on, UserDefined = userDefined, IntervalSeconds = 900, Version = 1 });
            }
            Add(MarketplaceExternalWritePolicies.Price, Price);
            Add(MarketplaceExternalWritePolicies.Stock, Stock);
            Add("STOCK_RECONCILE_SHORT", CatchUp, CatchUpUserDefined);
            Add("STOCK_RECONCILE_MEDIUM", RetiredOn ? true : null);
            Add("ORDERS", true);
            Add(MarketplaceExternalWritePolicies.Manual, true);
            Add(MarketplaceExternalWritePolicies.Shipment, false);
            return rows;
        }

        public bool Runs => Status is ConnectionStatus.Active or ConnectionStatus.Verified;
    }

    internal static IEnumerable<State> AllStates()
    {
        foreach (var platform in GateState.Platforms)
            foreach (var status in Statuses)
                foreach (var environment in Environments)
                    foreach (var global in new[] { false, true })
                        foreach (var writeSwitch in new[] { "on", "off", "unreadable" })
                            foreach (var price in Rows)
                                foreach (var stock in Rows)
                                    foreach (var catchUp in Rows)
                                        foreach (var userDefined in new[] { false, true })
                                            foreach (var retired in new[] { false, true })
                                                yield return new(platform, status, environment, global, writeSwitch, price, stock, catchUp, userDefined, retired);
    }

    // The gates' own checks, composed as each path composes them today (the same helpers, over the same stored rows).
    private static bool Writes(State state, PlatformConnection connection) => state.Global && ConnectionSettings.ExternalWritesEnabled(connection.SettingsJson);
    private static bool? Row(List<ConnectionSyncPolicy> rows, string type) => rows.FirstOrDefault(x => x.ResourceType == type)?.Enabled;
    private static bool Strict(List<ConnectionSyncPolicy> rows, string type) => rows.Any(x => x.ResourceType == type && x.Enabled);
    private static bool Open(PlatformConnection connection, List<ConnectionSyncPolicy> rows) =>
        AutomaticPriceStockWriteGate.IsOpen(StockProjectionOutbox.StoredExternalWritesEnabled(connection.SettingsJson), Row(rows, MarketplaceExternalWritePolicies.Price), Row(rows, MarketplaceExternalWritePolicies.Stock));

    // (in the gate's domain, its own decision); the domain is where the path asks the gate at all.
    private static (bool InDomain, bool Own) Legacy(WriteGateStage stage, State state, PlatformConnection connection, List<ConnectionSyncPolicy> rows) => stage switch
    {
        // StockProjectionOutbox: only connections ACTIVE or VERIFIED are judged; AutomaticPriceStockWrites.OpenConnectionIdsAsync.
        WriteGateStage.ChangeEnqueue => (state.Runs, Open(connection, rows)),
        // PriceStockService.StockProjectionGateAsync: the job processor runs it only on an ACTIVE or VERIFIED connection.
        WriteGateStage.AutomaticDispatch => (state.Runs, Writes(state, connection)
            && StockProjectionOutboxPolicy.Decide(Strict(rows, MarketplaceExternalWritePolicies.Stock), Strict(rows, MarketplaceExternalWritePolicies.Price)) == StockProjectionDispatchDecision.Dispatch),
        // CheckSubmitGates of an automatic job (after the processor's CONNECTION_INACTIVE): the switches, then both policies strict.
        WriteGateStage.AutomaticSubmit => (state.Runs, Writes(state, connection) && PriceInventoryOutboxPolicy.RequiredWritePolicies(false, state.Platform).All(type => Strict(rows, type))),
        // ScheduledJobProducer: the catch-up row of an ACTIVE or VERIFIED marketplace connection whose flow is on; openPriceStockConnections.
        WriteGateStage.CatchUpSchedule => (state.Runs && rows.SingleOrDefault(x => x.ResourceType == ScheduledJobProducer.StockRetryPolicy) is { } retry
                && ScheduledJobProducer.StockRetryEnabled(retry.Enabled, retry.UserDefined, rows.Any(x => x.Enabled && ScheduledJobProducer.IsRetiredStockPolicy(x.ResourceType))),
            Writes(state, connection) && Open(connection, rows)),
        // FullStockReconcileRuns.StartScheduleAsync: a connection of a supported platform; SkipReason.
        WriteGateStage.FullReconcileStart => (FullStockReconcileRuns.Platforms.Contains(state.Platform),
            FullStockReconcileRuns.SkipReason(connection, Open(connection, rows), state.Global) is null),
        _ => throw new ArgumentOutOfRangeException(nameof(stage))
    };

    private static readonly WriteGateStage[] Bound =
        [WriteGateStage.ChangeEnqueue, WriteGateStage.AutomaticDispatch, WriteGateStage.AutomaticSubmit, WriteGateStage.CatchUpSchedule, WriteGateStage.FullReconcileStart];

    private static bool Decided(WriteGateStage stage, State state, PlatformConnection connection, List<ConnectionSyncPolicy> rows) =>
        WritePermission.EvaluateStage(WriteGateDecision.Snapshot(connection, state.Global, rows.Where(x => WriteGateDecision.PolicyTypes(stage).Contains(x.ResourceType))), stage).Passes;

    [Fact]
    public void EveryBoundGate_DecidesExactlyAsItsOwnGates_OverTheWholeInputSpace()
    {
        var differences = new List<string>();
        var counts = Bound.ToDictionary(stage => stage, _ => (InDomain: 0, Allowed: 0, Refused: 0));
        foreach (var state in AllStates())
        {
            var connection = state.Connection();
            var rows = state.Policies();
            foreach (var stage in Bound)
            {
                var (inDomain, own) = Legacy(stage, state, connection, rows);
                if (!inDomain) continue;
                var decided = Decided(stage, state, connection, rows);
                var count = counts[stage];
                counts[stage] = (count.InDomain + 1, count.Allowed + (own ? 1 : 0), count.Refused + (own ? 0 : 1));
                if (decided != own && differences.Count < 20) differences.Add($"{stage} {state}: own {own}, WritePermission {decided}");
            }
        }
        Assert.True(differences.Count == 0, string.Join(Environment.NewLine, differences));
        // The matrix is not vacuous: every gate both allows and refuses somewhere in its domain.
        Assert.All(counts, pair => Assert.True(pair.Value.Allowed > 0 && pair.Value.Refused > 0, $"{pair.Key}: {pair.Value}"));
    }

    // Outside a gate's domain the path never asks it; where WritePermission is asked anyway (a status changed between the
    // processor's check and the SUBMIT, an outbox connection that stopped running) it refuses: fail closed.
    [Fact]
    public void OutsideTheirDomain_TheStagesRefuseAPassiveConnection()
    {
        foreach (var state in AllStates().Where(x => !x.Runs))
        {
            var connection = state.Connection();
            var rows = state.Policies();
            foreach (var stage in new[] { WriteGateStage.ChangeEnqueue, WriteGateStage.AutomaticSubmit, WriteGateStage.CatchUpSchedule, WriteGateStage.FullReconcileStart })
                Assert.False(Decided(stage, state, connection, rows), $"{stage} {state}");
        }
    }

    // The bound stages read nothing WriteGateDecision leaves out: the same answer from the full stored state (every row, the
    // capabilities, the credential, the schedule, an open run, Hepsiburada's mode, the invoice flag, a last error) as from the light one.
    [Fact]
    public void TheBoundStages_ReadNoFieldTheLightSnapshotLeavesOut()
    {
        var full = 0;
        foreach (var state in AllStates().Where((_, index) => index % 7 == 0))
        {
            var connection = state.Connection();
            var rows = state.Policies();
            var gateState = new GateState(state.Platform, Status: state.Status, Environment: state.Environment);
            var heavy = new WriteGateSnapshot(connection, state.Global, InvoiceDeliveryWrites: true, HepsiburadaAuthenticationMode: "BASIC", rows,
                [.. gateState.CapabilityRows(state.TenantId, state.ConnectionId)], gateState.ScheduleRow(state.TenantId, state.ConnectionId),
                OrderCursorExists: true, OrderFreshnessMaxWaitSeconds: 600, HasActiveCredential: true,
                OpenRun: (gateState with { OpenRun = "PAUSED" }).RunRow(state.TenantId, state.ConnectionId, At));
            foreach (var stage in Bound)
            {
                Assert.Equal(WritePermission.EvaluateStage(heavy, stage).Passes, Decided(stage, state, connection, rows));
                full++;
            }
        }
        Assert.True(full > 10_000, $"only {full} comparisons");
    }

    // The outbox decides over what its own check read (AutomaticPriceStockWrites.OpenConnectionRowsAsync: the settings and the two
    // rows of a connection it found ACTIVE or VERIFIED, handed on as ACTIVE with nothing else filled in). ChangeEnqueue answers the
    // same for that connection as for the full stored one, whatever its platform, environment or running status.
    [Fact]
    public void ChangeEnqueue_AnswersTheSame_FromWhatTheOutboxRead()
    {
        foreach (var state in AllStates().Where(x => x.Runs))
        {
            var connection = state.Connection();
            var rows = state.Policies();
            var read = new PlatformConnection
            {
                Id = connection.Id,
                TenantId = connection.TenantId,
                SettingsJson = connection.SettingsJson,
                Status = ConnectionStatus.Active,
                PlatformCode = "",
                Environment = "",
                DisplayName = "",
                ExternalStoreId = "",
                ApiVersion = ""
            };
            var readRows = rows.Where(x => x.ResourceType is MarketplaceExternalWritePolicies.Price or MarketplaceExternalWritePolicies.Stock)
                .Select(x => new ConnectionSyncPolicy { TenantId = x.TenantId, ConnectionId = x.ConnectionId, ResourceType = x.ResourceType, Enabled = x.Enabled });
            Assert.Equal(Decided(WriteGateStage.ChangeEnqueue, state, connection, rows),
                WritePermission.EvaluateStage(WriteGateDecision.Snapshot(read, !state.Global, readRows), WriteGateStage.ChangeEnqueue).Passes);
        }
    }

    // The switches: the five measured families are bound by default, the unmeasured ones are not; each can be set either way.
    [Fact]
    public void TheSwitches_DefaultToBoundOnlyWhereMeasured_AndEachCanBeTurned()
    {
        var measured = new[] { WriteGateFamily.ChangeEnqueue, WriteGateFamily.AutomaticDispatch, WriteGateFamily.AutomaticSubmit, WriteGateFamily.CatchUpSchedule, WriteGateFamily.FullReconcileStart };
        var empty = new ConfigurationBuilder().Build();
        foreach (var family in Enum.GetValues<WriteGateFamily>())
        {
            Assert.Equal(measured.Contains(family), WriteGateDecision.Bound(empty, family));
            Assert.Equal($"MarketplaceSync:WriteGates:{family}:UseWritePermission", WriteGateDecision.SwitchKey(family));
            foreach (var value in new[] { false, true })
            {
                var configured = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [WriteGateDecision.SwitchKey(family)] = value ? "true" : "false" }).Build();
                Assert.Equal(value, WriteGateDecision.Bound(configured, family));
            }
        }
    }

    // On live the switches arrive through compose with an empty default ("${MARKETPLACEHUB_WRITE_GATE_...:-}"): empty, blank or a
    // value that is not a boolean is "not set" (the code default), never false and never an error; " TRUE " and "False" count.
    [Theory]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("yes", null)]
    [InlineData(" TRUE ", true)]
    [InlineData("False", false)]
    public void AnEmptyOrUnreadableSwitch_IsTheCodeDefault(string value, bool? expected)
    {
        foreach (var family in Enum.GetValues<WriteGateFamily>())
        {
            var configured = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [WriteGateDecision.SwitchKey(family)] = value }).Build();
            Assert.Equal(expected ?? WriteGateDecision.DefaultBound(family), WriteGateDecision.Bound(configured, family));
        }
    }

    // A bound decision is compared with the gate's own: an equal one is only counted, a different one is reported (Own = the gate's,
    // Evaluated = WritePermission's, which decided); an evaluation that throws refuses the write.
    [Fact]
    public void ABoundDecision_IsComparedWithTheGatesOwn_AndAFailureRefuses()
    {
        var shadow = new WriteGateShadow(configuration: null, logger: null, enabled: false);
        using var _ = WriteGateShadow.Use(shadow);
        var state = new State("N11", ConnectionStatus.Active, "PRODUCTION", true, "on", true, true, true, true, false);
        var connection = state.Connection();
        var snapshot = WriteGateDecision.Snapshot(connection, true, state.Policies());
        Assert.True(WriteGateDecision.Decide("p", WriteGateStage.AutomaticDispatch, snapshot, legacy: true).Allowed);
        Assert.True(WriteGateDecision.Decide("p", WriteGateStage.AutomaticDispatch, snapshot, legacy: false).Allowed);
        Assert.Equal(2, shadow.BoundCompared);
        Assert.Equal(1, shadow.BoundMismatched);
        var mismatch = Assert.Single(shadow.Recent);
        Assert.Equal(("p [bound]", false, true), (mismatch.Path, mismatch.Own, mismatch.Evaluated));
        var broken = snapshot with { Policies = null! };
        var refused = WriteGateDecision.Decide("p", WriteGateStage.AutomaticDispatch, broken, legacy: true);
        Assert.False(refused.Allowed);
        Assert.Equal(1, shadow.BoundFailures);
    }

    // Step C (switched off): the stages of the unmeasured paths a light snapshot answers read nothing it leaves out, on every state of
    // the shared matrix one gate off at a time (the full GateState snapshot against the light one).
    [Fact]
    public void TheUnmeasuredLightStages_ReadNoFieldTheLightSnapshotLeavesOut()
    {
        var stages = new[] { WriteGateStage.PanelSendService, WriteGateStage.PanelSendSubmit, WriteGateStage.ShipmentJob, WriteGateStage.ReturnJob };
        Assert.All(stages, stage => Assert.Contains(stage, WriteGateDecision.LightStages));
        var compared = 0;
        foreach (var platform in GateState.Platforms)
            foreach (var state in MatrixStates(platform))
            {
                var full = state.Snapshot();
                foreach (var stage in stages)
                {
                    var light = WriteGateDecision.Snapshot(full.Connection, full.GlobalExternalWrites, full.Policies.Where(x => WriteGateDecision.PolicyTypes(stage).Contains(x.ResourceType)));
                    Assert.True(WritePermission.EvaluateStage(full, stage).Passes == WritePermission.EvaluateStage(light, stage).Passes, $"{stage} {state}");
                    compared++;
                }
            }
        Assert.True(compared > 300, $"only {compared}");
    }

    private static IEnumerable<GateState> MatrixStates(string platform)
    {
        var on = new GateState(platform);
        foreach (var status in Statuses)
            foreach (var environment in Environments)
                foreach (var global in new[] { false, true })
                    foreach (var writeSwitch in new[] { false, true })
                    {
                        var state = on with { Status = status, Environment = environment, Global = global, Switch = writeSwitch };
                        yield return state;
                        yield return state with { Manual = false };
                        yield return state with { Manual = null, Shipment = null, Return = null };
                        yield return state with { Shipment = false, Return = false };
                        yield return state with { LastError = "AUTH_FAILED", Capabilities = false, HepsiburadaBasic = false, Credential = false };
                    }
    }

    [Fact]
    public void AnInvoiceAndAManualSubmitRefusal_AreNamedAsTheirOwnGatesNameThem()
    {
        Assert.Equal(InvoiceMarketplaceAutoDeliveryPolicy.WritesOffCode, WriteGateDecision.InvoiceSkip([WritePermission.Reasons.InvoiceDeliveryOff]));
        Assert.Equal(InvoiceMarketplaceAutoDeliveryPolicy.ConnectionWritesOffCode, WriteGateDecision.InvoiceSkip([WritePermission.Reasons.SwitchOff]));
        Assert.Equal(InvoiceMarketplaceAutoDeliveryPolicy.ShopifyScopeMissingCode, WriteGateDecision.InvoiceSkip([WritePermission.Reasons.CapabilityMissing(["INVOICE_DELIVER"])]));
        Assert.Equal(InvoiceMarketplaceAutoDeliveryPolicy.PlatformUnsupportedCode, WriteGateDecision.InvoiceSkip([WritePermission.Reasons.PlatformUnsupported]));
        Assert.Equal(InvoiceMarketplaceAutoDeliveryPolicy.ConnectionNotLiveCode, WriteGateDecision.InvoiceSkip([WritePermission.Reasons.NotActivated]));
        Assert.Equal(PttAvmManualWritePolicy.DisabledCode, PriceStockService.SubmitRefusal([WritePermission.Reasons.ManualWriteOff]).ErrorCode);
    }

    // What an automatic SUBMIT says when WritePermission refuses where its own gates did not: the gates' own codes and texts.
    [Fact]
    public void ASubmitRefusal_IsNamedAsTheJobsOwnGatesNameIt()
    {
        static string? Code(params WritePermissionReason[] reasons) => PriceStockService.SubmitRefusal(reasons).ErrorCode;
        Assert.Equal("CONNECTION_INACTIVE", Code(WritePermission.Reasons.Passive("DISABLED")));
        Assert.Equal("EXTERNAL_WRITES_DISABLED", Code(WritePermission.Reasons.GlobalOff, WritePermission.Reasons.PriceOff));
        Assert.Equal("EXTERNAL_WRITES_DISABLED", Code(WritePermission.Reasons.SwitchOff));
        Assert.Equal("EXTERNAL_WRITE_POLICY_DISABLED", Code(WritePermission.Reasons.PriceOff, WritePermission.Reasons.StockOff));
        Assert.Equal("Fiyat dış yazma akışı kapalı; pazar yeri isteği gönderilmedi.", PriceStockService.SubmitRefusal([WritePermission.Reasons.PriceOff]).ErrorSummary);
        Assert.Equal("Stok dış yazma akışı kapalı; pazar yeri isteği gönderilmedi.", PriceStockService.SubmitRefusal([WritePermission.Reasons.StockOff]).ErrorSummary);
        Assert.Equal("EXTERNAL_WRITES_DISABLED", Code(WritePermission.Reasons.Fallback("EVALUATION_FAILED")));
    }
}
