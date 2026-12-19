using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Plan item 6, phase F2 (14 Dec 2026) and ARC-012 phase F3 (19 Dec 2026): the eight price/stock gate families take their decision from
// WritePermission.EvaluateStage over the rows WriteGateDecision reads. Proved here over the whole input space those gates distinguish
// (every platform x status x environment x server flag x connection switch, readable or not x PRICE_WRITE x STOCK_WRITE row
// missing/off/on x the catch-up row missing/off/on, user-saved or not x a retired stock row on or not x MANUAL_WRITE row
// missing/off/on): for every state in each gate's domain, the gate's own check
// (as each path composes it, from the same helpers it calls) and WritePermission's decision are equal, so no write the gates refuse
// today is allowed and none they allow is refused. Also: the stages read no row and no snapshot field WriteGateDecision leaves out.
// ARC-012 phase F4 (19 Dec 2026, WriteGateBindingTests.F4.cs): the product create SUBMIT, the invoice link queue, the order action
// jobs and the full-reconcile slots, the same proof over their own input spaces.
public sealed partial class WriteGateBindingTests
{
    private static readonly string[] Statuses = [ConnectionStatus.Active, ConnectionStatus.Verified, "DISABLED"];
    private static readonly string[] Environments = ["PRODUCTION", "STAGE", "SANDBOX"];
    private static readonly bool?[] Rows = [null, false, true];
    private static readonly DateTimeOffset At = new(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);

    internal sealed record State(string Platform, string Status, string Environment, bool Global, string Switch, bool? Price, bool? Stock, bool? CatchUp, bool CatchUpUserDefined, bool RetiredOn,
        bool? Manual = true, bool? Shipment = false, bool? Return = null)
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
            Add(MarketplaceExternalWritePolicies.Manual, Manual);
            Add(MarketplaceExternalWritePolicies.Shipment, Shipment);
            Add(MarketplaceExternalWritePolicies.Return, Return);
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

    // The panel send and its SUBMIT also read the MANUAL_WRITE row (PTT AVM): every state of the gates they read, with the row
    // missing, off and on (the automatic rows and the catch-up row, which they never read, held at one value).
    internal static IEnumerable<State> ManualStates()
    {
        foreach (var platform in GateState.Platforms)
            foreach (var status in Statuses)
                foreach (var environment in Environments)
                    foreach (var global in new[] { false, true })
                        foreach (var writeSwitch in new[] { "on", "off", "unreadable" })
                            foreach (var price in Rows)
                                foreach (var manual in Rows)
                                    yield return new(platform, status, environment, global, writeSwitch, price, price, true, true, false, manual);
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
        // InventoryService.EnqueueProductPriceInventorySyncAsync, asked for any connection: PTT AVM's own path (ACTIVE or VERIFIED,
        // a supported environment, the general switch, its MANUAL_WRITE row), Trendyol, Hepsiburada and n11 ACTIVE, Pazarama ACTIVE or
        // VERIFIED (a supported environment, the general switch); any other platform finds no connection.
        WriteGateStage.PanelSendService => (true, (state.Platform switch
        {
            "PTTAVM" or "PAZARAMA" => state.Runs,
            "TRENDYOL" or "HEPSIBURADA" or "N11" => state.Status == "ACTIVE",
            _ => false
        }) && IntegrationRuntimePolicy.IsSupportedEnvironment(connection)
            && PanelPriceStockSendPolicy.Decide(state.Global, StockProjectionOutbox.StoredExternalWritesEnabled(connection.SettingsJson)) == PanelPriceStockSendDecision.Allowed
            && (state.Platform != "PTTAVM" || PttAvmManualWritePolicy.Decide(masterWritesEnabled: true, rows.SingleOrDefault(x => x.ResourceType == MarketplaceExternalWritePolicies.Manual)?.Enabled) == PttAvmManualWriteDecision.Allowed)),
        // CheckSubmitGates of a manual job (after the processor's CONNECTION_INACTIVE): the switches, then the policies a manual send
        // needs (PTT AVM its MANUAL_WRITE row, JobWriteSwitches.PttAvmManualWritesAllowedAsync; the others none).
        WriteGateStage.PanelSendSubmit => (state.Runs, Writes(state, connection) && PriceInventoryOutboxPolicy.RequiredWritePolicies(true, state.Platform).All(type =>
            type == MarketplaceExternalWritePolicies.Manual
                ? PttAvmManualWritePolicy.Decide(masterWritesEnabled: true, rows.SingleOrDefault(x => x.ResourceType == type)?.Enabled) == PttAvmManualWriteDecision.Allowed
                : rows.SingleOrDefault(x => x.ResourceType == type) is not { Enabled: false })),
        _ => throw new ArgumentOutOfRangeException(nameof(stage))
    };

    // The stage each bound family decides with (PriceChangeEnqueue: the outbox's ChangeEnqueue over the same rows).
    internal static WriteGateStage StageOf(WriteGateFamily family) => family switch
    {
        WriteGateFamily.ChangeEnqueue or WriteGateFamily.PriceChangeEnqueue => WriteGateStage.ChangeEnqueue,
        WriteGateFamily.AutomaticDispatch => WriteGateStage.AutomaticDispatch,
        WriteGateFamily.AutomaticSubmit => WriteGateStage.AutomaticSubmit,
        WriteGateFamily.CatchUpSchedule => WriteGateStage.CatchUpSchedule,
        WriteGateFamily.FullReconcileStart => WriteGateStage.FullReconcileStart,
        WriteGateFamily.PanelSend => WriteGateStage.PanelSendService,
        WriteGateFamily.PanelSubmit => WriteGateStage.PanelSendSubmit,
        _ => throw new ArgumentOutOfRangeException(nameof(family), family, "not bound")
    };

    private static readonly WriteGateFamily[] BoundFamilies =
    [
        WriteGateFamily.ChangeEnqueue, WriteGateFamily.AutomaticDispatch, WriteGateFamily.AutomaticSubmit, WriteGateFamily.CatchUpSchedule, WriteGateFamily.FullReconcileStart,
        WriteGateFamily.PriceChangeEnqueue, WriteGateFamily.PanelSend, WriteGateFamily.PanelSubmit
    ];

    private static readonly WriteGateStage[] Bound = [.. BoundFamilies.Select(StageOf).Distinct()];

    private static bool Decided(WriteGateStage stage, State state, PlatformConnection connection, List<ConnectionSyncPolicy> rows) =>
        WritePermission.EvaluateStage(WriteGateDecision.Snapshot(connection, state.Global, rows.Where(x => WriteGateDecision.PolicyTypes(stage).Contains(x.ResourceType))), stage).Passes;

    [Fact]
    public void EveryBoundGate_DecidesExactlyAsItsOwnGates_OverTheWholeInputSpace()
    {
        var differences = new List<string>();
        var counts = Bound.ToDictionary(stage => stage, _ => (InDomain: 0, Allowed: 0, Refused: 0));
        foreach (var state in AllStates().Concat(ManualStates()))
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
            foreach (var stage in new[] { WriteGateStage.ChangeEnqueue, WriteGateStage.AutomaticSubmit, WriteGateStage.CatchUpSchedule, WriteGateStage.FullReconcileStart,
                WriteGateStage.PanelSendService, WriteGateStage.PanelSendSubmit, WriteGateStage.PublicationSubmit, WriteGateStage.InvoiceQueue, WriteGateStage.ShipmentJob, WriteGateStage.ReturnJob })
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

    // The switches: since ARC-012 F4 every family is bound by default (all twelve were measured or proved); each can be set either way.
    [Fact]
    public void TheSwitches_DefaultToBound_AndEachCanBeTurned()
    {
        var empty = new ConfigurationBuilder().Build();
        Assert.Equal(12, Enum.GetValues<WriteGateFamily>().Length);
        foreach (var family in Enum.GetValues<WriteGateFamily>())
        {
            Assert.True(WriteGateDecision.Bound(empty, family), $"{family} is not bound by default");
            Assert.Equal($"MarketplaceSync:WriteGates:{family}:UseWritePermission", WriteGateDecision.SwitchKey(family));
            foreach (var value in new[] { false, true })
            {
                var configured = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [WriteGateDecision.SwitchKey(family)] = value ? "true" : "false" }).Build();
                Assert.Equal(value, WriteGateDecision.Bound(configured, family));
            }
        }
    }

    // On live the switches arrive through compose with an empty default ("${MARKETPLACEHUB_WRITE_GATE_...:-}"): empty or blank is
    // "not set" (the code default); a value that is present but not a boolean is a typo and counts as off (the gate's own check
    // alone), never an error, so a typo made while switching a gate off cannot leave it on; " TRUE " and "False" count.
    [Theory]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("yes", false)]
    [InlineData("ture", false)]
    [InlineData(" TRUE ", true)]
    [InlineData("False", false)]
    public void AnEmptySwitch_IsTheCodeDefault_AndATypoIsOff(string value, bool? expected)
    {
        foreach (var family in Enum.GetValues<WriteGateFamily>())
        {
            var configured = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [WriteGateDecision.SwitchKey(family)] = value }).Build();
            Assert.Equal(expected ?? WriteGateDecision.DefaultBound(family), WriteGateDecision.Bound(configured, family));
        }
    }

    // The start-up line: every family's effective value, and each typo named by its variable.
    [Fact]
    public void Describe_NamesEveryFamily_AndEachTypo()
    {
        var configured = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [WriteGateDecision.SwitchKey(WriteGateFamily.AutomaticDispatch)] = "flase",
            [WriteGateDecision.SwitchKey(WriteGateFamily.PanelSend)] = "true",
            [WriteGateDecision.SwitchKey(WriteGateFamily.ChangeEnqueue)] = ""
        }).Build();
        var (effective, unreadable) = WriteGateDecision.Describe(configured);
        foreach (var family in Enum.GetValues<WriteGateFamily>()) Assert.Contains($"{family}=", effective, StringComparison.Ordinal);
        Assert.Contains("AutomaticDispatch=own gate,", effective, StringComparison.Ordinal);
        Assert.Contains("PanelSend=own gate AND WritePermission", effective, StringComparison.Ordinal);
        Assert.Contains("ChangeEnqueue=own gate AND WritePermission", effective, StringComparison.Ordinal);
        Assert.Equal("MarketplaceSync:WriteGates:AutomaticDispatch:UseWritePermission=\"flase\"", Assert.Single(unreadable));
    }

    // The bind is a narrowing one: allowed = own check AND WritePermission. Over the whole input space, every stage a bound family
    // uses, and both own decisions (the matching one and a deliberately divergent one), Decide never allows what the own check
    // refuses, and allows exactly when both do. Every difference is recorded.
    [Fact]
    public void NoBoundGate_EverAllowsWhatItsOwnCheckRefuses()
    {
        var log = new WriteGateLog(logger: null);
        using var _ = WriteGateLog.Use(log);
        long decisions = 0, divergent = 0;
        foreach (var state in AllStates().Where((_, index) => index % 3 == 0))
        {
            var connection = state.Connection();
            var rows = state.Policies();
            foreach (var stage in WriteGateDecision.LightStages)
            {
                var snapshot = WriteGateDecision.Snapshot(connection, state.Global, rows.Where(x => WriteGateDecision.PolicyTypes(stage).Contains(x.ResourceType)));
                var permission = WritePermission.EvaluateStage(snapshot, stage).Passes;
                foreach (var own in new[] { false, true })
                {
                    var verdict = WriteGateDecision.Decide("p", stage, snapshot, own);
                    Assert.Equal(own && permission, verdict.Allowed);
                    if (!own) Assert.False(verdict.Allowed, $"{stage} {state}: allowed what the own check refused");
                    decisions++;
                    if (own != permission) divergent++;
                }
            }
        }
        Assert.Equal(decisions, log.Compared);
        Assert.Equal(divergent, log.Mismatched);
        Assert.True(divergent > 1_000, $"the matrix diverged only {divergent} times");
    }

    // The same through the set paths the outbox and the scheduler use, with each switch value: the result is always within the own
    // check's set (any subset of the judged connections, the matching one included).
    [Fact]
    public void TheSetPaths_NeverAddAConnectionItsOwnCheckLeftOut()
    {
        var states = AllStates().Where(x => x.Runs).Where((_, index) => index % 50 == 0).ToList();
        var tenantId = Guid.CreateVersion7();
        var connections = states.Select(x => x.Connection()).ToList();
        foreach (var connection in connections) connection.TenantId = tenantId;
        var policies = states.SelectMany(x => x.Policies()).ToList();
        foreach (var row in policies) row.TenantId = tenantId;
        var ids = connections.Select(x => x.Id).ToList();
        var random = new Random(7);
        foreach (var value in new[] { "", "true", "false", "nope" })
        {
            var configured = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [WriteGateDecision.SwitchKey(WriteGateFamily.ChangeEnqueue)] = value }).Build();
            for (var round = 0; round < 20; round++)
            {
                var own = ids.Where(_ => random.Next(2) == 0).ToHashSet();
                var decided = WriteGateDecision.DecideLoaded(configured, WriteGateFamily.ChangeEnqueue, "p", WriteGateStage.ChangeEnqueue, tenantId, ids, own, connections, policies, globalWrites: false);
                Assert.True(decided.IsSubsetOf(own), $"switch '{value}': {decided.Except(own).Count()} connection(s) the own check left out");
            }
        }
    }

    private sealed class LevelLogger : Microsoft.Extensions.Logging.ILogger
    {
        public readonly List<(Microsoft.Extensions.Logging.LogLevel Level, string Message)> Lines = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add((logLevel, formatter(state, exception)));
    }

    // A bound gate's difference is an Error line in both directions ("legacy closed, WritePermission open" too, harmless with the
    // AND-bind but a real signal), so /prod-logs errors shows it.
    [Fact]
    public void ABoundDifference_IsAnErrorLine_InBothDirections()
    {
        var log = new LevelLogger();
        var decisions = new WriteGateLog(log);
        using var _ = WriteGateLog.Use(decisions);
        var open = new State("N11", ConnectionStatus.Active, "PRODUCTION", true, "on", true, true, true, true, false);
        var closed = open with { Price = false };
        WriteGateDecision.Decide("a", WriteGateStage.AutomaticDispatch, WriteGateDecision.Snapshot(open.Connection(), true, open.Policies()), legacy: false);
        WriteGateDecision.Decide("b", WriteGateStage.AutomaticDispatch, WriteGateDecision.Snapshot(closed.Connection(), true, closed.Policies()), legacy: true);
        var lines = log.Lines.Where(x => x.Message.StartsWith("write-gate mismatch", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, lines.Count);
        Assert.All(lines, line => Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Error, line.Level));
        Assert.Contains(lines, line => line.Message.Contains("a [bound]", StringComparison.Ordinal) && line.Message.Contains("closed open", StringComparison.Ordinal));
    }

    // An evaluation that throws is an Error and the own decision stands alone for that call: never an allow the own check refused,
    // never a silent refusal of a change the own check let through.
    [Fact]
    public void AnEvaluationThatThrows_LeavesTheOwnDecision()
    {
        var decisions = new WriteGateLog(logger: null);
        using var _ = WriteGateLog.Use(decisions);
        var state = new State("N11", ConnectionStatus.Active, "PRODUCTION", true, "on", true, true, true, true, false);
        var broken = WriteGateDecision.Snapshot(state.Connection(), true, state.Policies()) with { Policies = null! };
        Assert.True(WriteGateDecision.Decide("p", WriteGateStage.AutomaticDispatch, broken, legacy: true).Allowed);
        Assert.False(WriteGateDecision.Decide("p", WriteGateStage.AutomaticDispatch, broken, legacy: false).Allowed);
        Assert.Equal(2, decisions.Failures);
        Assert.Equal(0, decisions.Compared);
    }


    // The panel send and order action stages a light snapshot answers read nothing it leaves out, on every state of the shared matrix
    // one gate off at a time (the full GateState snapshot against the light one).
    [Fact]
    public void ThePanelAndOrderActionLightStages_ReadNoFieldTheLightSnapshotLeavesOut()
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

    // ARC-012 phase F3: the decision table, family x state x expected decision, written out. Each row pins what the family's own gate
    // decides today (Legacy, the same helpers the path calls) and that the bound decision (own AND WritePermission) is the same: no
    // write allowed on live is refused and none refused is allowed. The catch-up row is on and user-saved in every row.
    [Theory]
    // ChangeEnqueue: the automatic price and stock rows and the connection switch (the server flag is the dispatch's, not the outbox's).
    [InlineData("ChangeEnqueue", "N11", "ACTIVE", "PRODUCTION", true, "on", true, true, true, true)]
    [InlineData("ChangeEnqueue", "N11", "ACTIVE", "PRODUCTION", true, "on", null, true, true, false)]
    [InlineData("ChangeEnqueue", "N11", "VERIFIED", "STAGE", false, "on", true, true, true, true)]
    [InlineData("ChangeEnqueue", "TRENDYOL", "ACTIVE", "PRODUCTION", true, "off", true, true, true, false)]
    // AutomaticDispatch: both switches, then stock on and price on (price off holds, stock off skips).
    [InlineData("AutomaticDispatch", "TRENDYOL", "ACTIVE", "PRODUCTION", true, "on", true, true, true, true)]
    [InlineData("AutomaticDispatch", "TRENDYOL", "ACTIVE", "PRODUCTION", false, "on", true, true, true, false)]
    [InlineData("AutomaticDispatch", "TRENDYOL", "ACTIVE", "PRODUCTION", true, "on", false, true, true, false)]
    // AutomaticSubmit: both switches and both rows switched on (a missing row is off).
    [InlineData("AutomaticSubmit", "HEPSIBURADA", "ACTIVE", "PRODUCTION", true, "on", true, true, true, true)]
    [InlineData("AutomaticSubmit", "HEPSIBURADA", "ACTIVE", "PRODUCTION", true, "on", null, true, true, false)]
    [InlineData("AutomaticSubmit", "PTTAVM", "VERIFIED", "PRODUCTION", true, "unreadable", true, true, true, false)]
    // CatchUpSchedule: the catch-up flow on, both switches, the automatic writes open.
    [InlineData("CatchUpSchedule", "N11", "ACTIVE", "PRODUCTION", true, "on", true, true, true, true)]
    [InlineData("CatchUpSchedule", "N11", "ACTIVE", "PRODUCTION", true, "unreadable", true, true, true, false)]
    // FullReconcileStart: SkipReason (a live, supported connection with the writes open; a Hepsiburada test store never).
    [InlineData("FullReconcileStart", "N11", "ACTIVE", "PRODUCTION", true, "on", true, true, true, true)]
    [InlineData("FullReconcileStart", "HEPSIBURADA", "ACTIVE", "STAGE", true, "on", true, true, true, false)]
    // PriceChangeEnqueue: the outbox of an offer price edit, the same rows and stage as ChangeEnqueue.
    [InlineData("PriceChangeEnqueue", "PAZARAMA", "VERIFIED", "PRODUCTION", true, "on", true, true, true, true)]
    [InlineData("PriceChangeEnqueue", "PAZARAMA", "ACTIVE", "PRODUCTION", true, "on", true, false, true, false)]
    [InlineData("PriceChangeEnqueue", "N11", "ACTIVE", "PRODUCTION", false, "on", true, true, true, true)]
    // PanelSend: the platform's status rule, a supported environment, both switches; PTT AVM its MANUAL_WRITE row; the automatic rows never.
    [InlineData("PanelSend", "TRENDYOL", "ACTIVE", "PRODUCTION", true, "on", false, false, true, true)]
    [InlineData("PanelSend", "TRENDYOL", "VERIFIED", "PRODUCTION", true, "on", true, true, true, false)]
    [InlineData("PanelSend", "PAZARAMA", "VERIFIED", "PRODUCTION", true, "on", true, true, true, true)]
    [InlineData("PanelSend", "PTTAVM", "VERIFIED", "PRODUCTION", true, "on", true, true, true, true)]
    [InlineData("PanelSend", "PTTAVM", "ACTIVE", "PRODUCTION", true, "on", true, true, false, false)]
    [InlineData("PanelSend", "PTTAVM", "ACTIVE", "PRODUCTION", true, "on", true, true, null, false)]
    [InlineData("PanelSend", "SHOPIFY", "ACTIVE", "PRODUCTION", true, "on", true, true, true, false)]
    [InlineData("PanelSend", "N11", "ACTIVE", "SANDBOX", true, "on", true, true, true, false)]
    [InlineData("PanelSend", "N11", "ACTIVE", "STAGE", true, "on", true, true, true, true)]
    [InlineData("PanelSend", "N11", "ACTIVE", "PRODUCTION", false, "on", true, true, true, false)]
    [InlineData("PanelSend", "HEPSIBURADA", "ACTIVE", "PRODUCTION", true, "off", true, true, true, false)]
    // PanelSubmit: both switches; PTT AVM its MANUAL_WRITE row; the automatic rows never.
    [InlineData("PanelSubmit", "N11", "ACTIVE", "PRODUCTION", true, "on", false, false, true, true)]
    [InlineData("PanelSubmit", "N11", "ACTIVE", "PRODUCTION", true, "off", true, true, true, false)]
    [InlineData("PanelSubmit", "PTTAVM", "ACTIVE", "PRODUCTION", true, "on", true, true, false, false)]
    [InlineData("PanelSubmit", "HEPSIBURADA", "VERIFIED", "STAGE", true, "on", true, true, true, true)]
    [InlineData("PanelSubmit", "TRENDYOL", "ACTIVE", "PRODUCTION", false, "on", true, true, true, false)]
    public void TheDecisionTable_FamilyByState_IsTheOwnGatesDecision(string family, string platform, string status, string environment, bool global, string writeSwitch,
        bool? price, bool? stock, bool? manual, bool expected)
    {
        var decisions = new WriteGateLog(logger: null);
        using var _ = WriteGateLog.Use(decisions);
        var bound = Enum.Parse<WriteGateFamily>(family);
        Assert.True(WriteGateDecision.Bound(new ConfigurationBuilder().Build(), bound), $"{family} is not bound by default");
        var stage = StageOf(bound);
        var state = new State(platform, status, environment, global, writeSwitch, price, stock, CatchUp: true, CatchUpUserDefined: true, RetiredOn: false, Manual: manual);
        var connection = state.Connection();
        var rows = state.Policies();
        var (inDomain, own) = Legacy(stage, state, connection, rows);
        Assert.True(inDomain, $"{family} {state} is not asked by its path");
        Assert.Equal(expected, own);
        var snapshot = WriteGateDecision.Snapshot(connection, global, rows.Where(x => WriteGateDecision.PolicyTypes(stage).Contains(x.ResourceType)));
        Assert.Equal(expected, WriteGateDecision.Decide(family, stage, snapshot, own).Allowed);
        Assert.Equal(0, decisions.Mismatched);
    }
}
