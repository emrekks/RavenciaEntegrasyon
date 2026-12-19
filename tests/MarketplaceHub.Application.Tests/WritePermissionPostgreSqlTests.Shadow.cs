using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Plan item 6, phase F1: the REAL send paths run on the matrix of WritePermissionPostgreSqlTests with the shadow comparison on
// (WriteGateShadow, no sample so every decision is looked at). A path not bound yet decides by its own gates and hands the decision
// to the shadow; the shadow answers the same question with WritePermission's stage and counts. A bound path (ARC-012 F2/F3) compares
// its own check with the stage in place ("<path> [bound]", WriteGateShadow.RecordBound). These tests pin that the paths and the
// stages agree wherever they should (no mismatch), that the paths really reached a comparison (compared > 0 for the path), and that
// the differences that exist today are exactly the ones named in KnownDifferences.
public sealed partial class WritePermissionPostgreSqlTests
{
    private sealed class ListLogger : ILogger
    {
        public readonly List<(LogLevel Level, string Message)> Lines = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add((logLevel, formatter(state, exception)));
    }

    // The shadow's own context and connection, as the host's service scope gives one.
    private WriteGateContextSource OwnSource() => () => { var own = fixture.CreateContext(); return (own, own); };

    // Counts every command the context it is on runs.
    private sealed class CommandCounter : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        private int commands;
        public int Commands => Volatile.Read(ref commands);
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref commands);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
        public override Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> ReaderExecuting(System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result)
        {
            Interlocked.Increment(ref commands);
            return base.ReaderExecuting(command, eventData, result);
        }
    }

    // A read that does not come back within the shadow's budget (it waits for its cancellation).
    private sealed class SlowRead(TaskCompletionSource? started = null) : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken)
        {
            started?.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            return result;
        }
    }

    // What the matrix tallies for one test: the paths that reached the shadow and what each said.
    private sealed class Tally
    {
        public readonly Dictionary<string, long> Compared = new(StringComparer.Ordinal);
        public readonly List<string> Different = [];
        public long Failures;

        public void Add(WriteGateShadow shadow, ListLogger log, Seed seed)
        {
            foreach (var (path, counts) in shadow.Paths) Compared[path] = Compared.GetValueOrDefault(path) + counts.Compared;
            Failures += shadow.Failures + shadow.BoundFailures;
            Different.AddRange(shadow.Recent.Select(x => $"{seed.State} | {x.Path} | {x.Stages} own={(x.Own ? "open" : "closed")} evaluated={(x.Evaluated ? "open" : "closed")} [{x.Reasons}]"));
            if (shadow.Mismatched > 0) Assert.Contains(log.Lines, x => x.Level == LogLevel.Warning && x.Message.StartsWith("write-gate mismatch", StringComparison.Ordinal));
            if (shadow.BoundMismatched > 0) Assert.Contains(log.Lines, x => x.Level == LogLevel.Error && x.Message.StartsWith("write-gate mismatch", StringComparison.Ordinal));
        }
    }

    // A shadow of this row's configuration put in place for the rest of the calling test method (the paths read it from the
    // ambient scope; the scope is set here, synchronously, so it flows into every later await of the caller).
    private (WriteGateShadow Shadow, ListLogger Log) Watch(Seed seed)
    {
        var log = new ListLogger();
        var shadow = new WriteGateShadow(seed.Configuration, log, enabled: true, sample: TimeSpan.Zero, source: OwnSource());
        WriteGateShadow.Use(shadow);
        return (shadow, log);
    }

    // The differences the paths and WritePermission have today, by path and stage (everything else must agree). Empty entries are
    // the rule; each one is a real inconsistency named in the plan's report, to be settled before that gate is bound (the plan:
    // "F1'de fark çıkan aşama bağlanmaz").
    private static readonly string[] KnownDifferences = [];

    private static void NoUnexpectedDifference(Tally tally, params string[] paths)
    {
        Assert.Equal(0, tally.Failures);
        foreach (var path in paths) Assert.True(tally.Compared.GetValueOrDefault(path) > 0, $"{path} never reached the shadow: {string.Join(", ", tally.Compared)}");
        var unexpected = tally.Different.Where(line => !KnownDifferences.Any(known => line.Contains(known, StringComparison.Ordinal))).ToList();
        Assert.True(unexpected.Count == 0, string.Join(Environment.NewLine, unexpected));
    }

    [PostgreSqlTheory]
    [MemberData(nameof(PlatformData))]
    public async Task Shadow_ChangeDispatch_PathsAndStagesAgree(string platform)
    {
        var tally = new Tally();
        foreach (var state in States(platform))
        {
            var seed = await SeedAsync(state);
            var (shadow, log) = Watch(seed);
            await using (var db = fixture.CreateContext(new FrozenClock(Start)))
            {
                await StockProjectionOutbox.EnqueueAsync(db, seed.TenantId, [new StockProjectionChange(seed.VariantId, 1, "shadow-change")], Start, CancellationToken.None);
                await db.SaveChangesAsync();
            }
            await DispatchAsync(seed);
            tally.Add(shadow, log, seed);
            await RetireAsync(seed);
        }
        NoUnexpectedDifference(tally, "StockProjectionOutbox.EnqueueAsync [bound]", "PriceStockService.StockProjectionGate [bound]");
        Assert.True(tally.Compared.ContainsKey("PriceStockService.SubmitGate (automatic) [bound]"), "no automatic SUBMIT was ever reached");
    }

    [PostgreSqlTheory]
    [MemberData(nameof(PlatformData))]
    public async Task Shadow_FollowUp_PathsAndStagesAgree(string platform)
    {
        var tally = new Tally();
        foreach (var state in States(platform))
        {
            var seed = await SeedAsync(state);
            var (shadow, log) = Watch(seed);
            await using (var db = fixture.CreateContext(new FrozenClock(Start)))
            {
                await StockProjectionOutbox.EnqueueSupersededAsync(db, seed.TenantId, seed.ConnectionId, Guid.CreateVersion7(), [seed.VariantId], Start, CancellationToken.None);
                await db.SaveChangesAsync();
            }
            await DispatchAsync(seed);
            tally.Add(shadow, log, seed);
            await RetireAsync(seed);
        }
        NoUnexpectedDifference(tally, "StockProjectionOutbox.EnqueueSupersededAsync [bound]");
    }

    [PostgreSqlTheory]
    [MemberData(nameof(PlatformData))]
    public async Task Shadow_CatchUpScan_PathsAndStagesAgree(string platform)
    {
        var tally = new Tally();
        foreach (var state in States(platform, rowsAlwaysPresent: true).Append(new GateState(platform, CatchUp: false)).Select(state => state with { Schedule = null }))
        {
            var seed = await SeedAsync(state);
            var (shadow, log) = Watch(seed);
            await using (var db = fixture.CreateStrictContext())
                await new ScheduledJobProducer(db, new FrozenClock(Start), seed.Configuration).EnqueueDueAsync(CancellationToken.None);
            var scan = (await JobsAsync(seed, MarketplaceJobTypes.StockReconciliation)).SingleOrDefault(x => x.JobDedupKey.StartsWith("scheduled:stock-reconcile-short:", StringComparison.Ordinal));
            if (scan is not null)
            {
                await RunJobAsync(seed, scan, Marketplace());
                if ((await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).SingleOrDefault() is { } push) await SubmitAsync(seed, push);
            }
            tally.Add(shadow, log, seed);
            await RetireAsync(seed);
        }
        NoUnexpectedDifference(tally, "ScheduledJobProducer.EnqueueDueAsync (catch-up) [bound]");
    }

    [PostgreSqlTheory]
    [MemberData(nameof(PlatformData))]
    public async Task Shadow_NightlyAndHourlySlots_PathsAndStagesAgree(string platform)
    {
        var tally = new Tally();
        foreach (var hourly in new[] { false, true })
            foreach (var state in ScheduleStates(platform, hourly))
            {
                var seed = await SeedAsync(state, scheduleHour: hourly ? 13 : 12);
                var (shadow, log) = Watch(seed);
                await FullReconcileAsync(seed, hourly);
                tally.Add(shadow, log, seed);
                await RetireAsync(seed);
            }
        NoUnexpectedDifference(tally);
        Assert.True(tally.Compared.Keys.Any(path => path.StartsWith("FullStockReconcileRuns.StartScheduleAsync", StringComparison.Ordinal)), "the schedule slot never reached the shadow");
    }

    // An open run: a paused deep run is a lasting hold (closed on both sides); a running run or a paused hourly cycle is a moment's
    // hold the stage does not count (open on both sides).
    [PostgreSqlTheory]
    [InlineData("N11")]
    [InlineData("TRENDYOL")]
    public async Task Shadow_AnOpenRun_SlotAndStageAgree(string platform)
    {
        var tally = new Tally();
        foreach (var (openRun, hourly) in new[] { ("PAUSED", false), ("PAUSED", true), ("PAUSED_HOURLY", false), ("PAUSED_HOURLY", true), ("RUNNING", false), ("RUNNING", true), (null as string, false) })
        {
            var seed = await SeedAsync(new GateState(platform, Schedule: hourly ? "HOURLY" : "DAILY", CycleMode: "DIFF", OpenRun: openRun), scheduleHour: hourly ? 13 : 12);
            var (shadow, log) = Watch(seed);
            await FullReconcileAsync(seed, hourly);
            tally.Add(shadow, log, seed);
            await RetireAsync(seed);
        }
        NoUnexpectedDifference(tally);
    }

    [PostgreSqlTheory]
    [MemberData(nameof(PlatformData))]
    public async Task Shadow_ManualPanelSend_PathsAndStagesAgree(string platform)
    {
        var tally = new Tally();
        foreach (var state in States(platform).Append(new GateState(platform, Price: false, Stock: null)))
        {
            var seed = await SeedAsync(state);
            var (shadow, log) = Watch(seed);
            ServiceResult<Guid> queued;
            await using (var db = fixture.CreateContext(new FrozenClock(Start)))
            {
                var service = new InventoryService(db, new CursorCodec(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), TimeProvider.System), new FrozenClock(Start), seed.Configuration);
                queued = await service.EnqueueProductPriceInventorySyncAsync(seed.TenantId, seed.ProductId, seed.ConnectionId, $"wp-{Guid.NewGuid():N}", "wp", CancellationToken.None);
            }
            if (queued.Succeeded) await SubmitAsync(seed, (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).Single(x => x.Id == queued.Value));
            tally.Add(shadow, log, seed);
            await RetireAsync(seed);
        }
        NoUnexpectedDifference(tally, "InventoryService.EnqueueProductPriceInventorySyncAsync [bound]");
        // Shopify has no panel send (its update goes as a publication).
        if (platform != "SHOPIFY") Assert.True(tally.Compared.ContainsKey("PriceStockService.SubmitGate (manual) [bound]"), "no manual SUBMIT was ever reached");
    }

    // The gates the services and jobs of publications, shipment actions and return decisions use, asked as the existing matrix asks
    // them (JobWriteSwitches, SalesContext), compared stage by stage: the product-create SUBMIT, the order-action services and
    // the action jobs. The shadow call is the one each path makes.
    [PostgreSqlTheory]
    [MemberData(nameof(PlatformData))]
    public async Task Shadow_PublicationAndOrderActionGates_StagesAgreeWithTheirOwnGates(string platform)
    {
        var tally = new Tally();
        var states = States(platform).Concat([new GateState(platform, Shipment: false, Return: false), new GateState(platform, Shipment: null, Return: null), new GateState(platform, Environment: "STAGE", Global: false), new GateState(platform, Environment: "STAGE")]);
        foreach (var state in states)
        {
            var seed = await SeedAsync(state);
            var (shadow, log) = Watch(seed);
            await using (var db = fixture.CreateContext())
            {
                var switches = new JobWriteSwitches(db, seed.Configuration);
                var running = state.Status is "ACTIVE" or "VERIFIED";
                var submit = running
                    && await switches.ExternalWriteMasterAllowedAsync(seed.TenantId, seed.ConnectionId, CancellationToken.None)
                    && (!PttAvmManualWritePolicy.Applies(platform) || await switches.PttAvmManualWritesAllowedAsync(seed.TenantId, seed.ConnectionId, CancellationToken.None))
                    && (platform != "HEPSIBURADA" || string.Equals(seed.Configuration["Hepsiburada:AuthenticationMode"], "BASIC", StringComparison.OrdinalIgnoreCase)
                        && await switches.HasHepsiburadaPublicationEvidenceAsync(seed.TenantId, seed.ConnectionId, CancellationToken.None));
                var sales = new SalesContext(db, null!, seed.Configuration, null!, null!, null!, null!, new FrozenClock(Start));
                var stage = await sales.IsStageConnection(seed.TenantId, seed.ConnectionId, CancellationToken.None);
                foreach (var shipment in new[] { true, false })
                {
                    var policy = shipment ? MarketplaceExternalWritePolicies.Shipment : MarketplaceExternalWritePolicies.Return;
                    var service = (stage || await sales.IsProductionConnection(seed.TenantId, seed.ConnectionId, CancellationToken.None))
                        && await sales.WritesEnabled(seed.TenantId, seed.ConnectionId, CancellationToken.None)
                        && (shipment || platform != "HEPSIBURADA" || stage || await sales.Supported(seed.TenantId, seed.ConnectionId, MarketplaceCapabilities.ReturnWrite, CancellationToken.None))
                        && (await sales.ExternalWritePolicyAsync(seed.TenantId, seed.ConnectionId, policy, CancellationToken.None)).Enabled;
                    var job = running && await switches.ExternalWriteAllowedAsync(seed.TenantId, seed.ConnectionId, policy, CancellationToken.None);
                    await shadow.CompareAsync(db, seed.Configuration, shipment ? "ShipmentService (gates)" : "ReturnDecisionService (gates)", seed.TenantId, seed.ConnectionId, service, CancellationToken.None,
                        shipment ? WriteGateStage.ShipmentService : WriteGateStage.ReturnService);
                    await shadow.CompareAsync(db, seed.Configuration, shipment ? "ActionJobService.ShipmentAction" : "ActionJobService.ReturnAction", seed.TenantId, seed.ConnectionId, job, CancellationToken.None,
                        shipment ? WriteGateStage.ShipmentJob : WriteGateStage.ReturnJob);
                }
                await shadow.CompareAsync(db, seed.Configuration, "ProductJobService.CreateProductCore (submit)", seed.TenantId, seed.ConnectionId, submit, CancellationToken.None, WriteGateStage.PublicationSubmit);
            }
            tally.Add(shadow, log, seed);
            await RetireAsync(seed);
        }
        NoUnexpectedDifference(tally, "ShipmentService (gates)", "ReturnDecisionService (gates)", "ActionJobService.ShipmentAction", "ActionJobService.ReturnAction", "ProductJobService.CreateProductCore (submit)");
    }

    // ---- differences that exist today (found while binding the paths to stages; they are NOT paths WritePermission models) -------

    private InventoryService PanelService(AppDbContext db, Seed seed) =>
        new(db, new CursorCodec(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), TimeProvider.System), new FrozenClock(Start), seed.Configuration);

    // POST /connections/{id}/price-inventory-sync-jobs ("Platformlarda Güncelle" of a whole connection, the per-code send) is a panel
    // send that Evaluate has no line for: unlike the product send (ManualPanelSend: the general switch alone) it refuses when the
    // PRICE_WRITE or STOCK_WRITE row is off (EXTERNAL_WRITE_POLICY_DISABLED), on Trendyol and n11, and its job carries neither Manual
    // nor Automatic, so its SUBMIT asks the two policies (a missing row passes) while the SUBMIT stages of WritePermission are
    // either manual (no policy) or automatic (a row switched on). The "Yazma Durumu" line "Platformlarda Güncelle" says Open here.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL")]
    [InlineData("N11")]
    public async Task ConnectionWideSend_RefusesAPolicyOff_WherePanelSendLineSaysOpen(string platform)
    {
        var seed = await SeedAsync(new GateState(platform, Price: false));
        var line = await EvaluateAsync(seed, WriteResource.Stock, WriteTrigger.ManualPanelSend);
        Assert.True(line.Allowed, "the product send line is open");
        ServiceResult<Guid> connectionWide;
        await using (var db = fixture.CreateContext(new FrozenClock(Start)))
            connectionWide = await PanelService(db, seed).EnqueuePriceInventorySyncAsync(seed.TenantId, seed.ConnectionId, $"wp-{Guid.NewGuid():N}", "wp", CancellationToken.None);
        Assert.Equal("EXTERNAL_WRITE_POLICY_DISABLED", connectionWide.Error?.Code);
        await RetireAsync(seed);
    }

    // The Hepsiburada SIT upload (a STAGE connection, the same endpoint) meets the same write switches as every other send (owner
    // decision of 10 Dec 2026): with the writes off both the stages and the real service refuse, so path and stages agree.
    [PostgreSqlFact]
    public async Task HepsiburadaStageUpload_MeetsTheSwitches_AndStagesAgree()
    {
        var seed = await SeedAsync(new GateState("HEPSIBURADA", Environment: "STAGE", Global: false, Switch: false));
        await using var db = fixture.CreateContext(new FrozenClock(Start));
        var snapshot = (await WriteGateSnapshot.LoadAsync(db, seed.Configuration, seed.TenantId, seed.ConnectionId, CancellationToken.None))!;
        var stage = WritePermission.EvaluateStage(snapshot, WriteGateStage.PanelSendService);
        Assert.False(stage.Passes);
        Assert.Contains(stage.Reasons, x => x.Code == "GLOBAL_WRITES_OFF");
        Assert.False(WritePermission.EvaluateStage(snapshot, WriteGateStage.PanelSendSubmit).Passes, "SUBMIT of the upload meets the switches too");
        var queued = await PanelService(db, seed).EnqueuePriceInventorySyncAsync(seed.TenantId, seed.ConnectionId, $"wp-{Guid.NewGuid():N}", "wp", CancellationToken.None);
        Assert.Equal("EXTERNAL_WRITES_DISABLED", queued.Error?.Code);
        await RetireAsync(seed);
    }

    // ---- the shadow's own behaviour ------------------------------------------------------------------------------

    // Off, the shadow is told nothing and reads nothing (not even a context: a null one is never touched).
    [Fact]
    public async Task Shadow_Off_RunsNoQueryAtAll()
    {
        var off = new WriteGateShadow(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [WriteGateShadow.SwitchKey] = "false" }).Build(), null);
        Assert.False(off.Enabled);
        await off.CompareAsync(null!, null, "p", Guid.NewGuid(), Guid.NewGuid(), true, CancellationToken.None, WriteGateStage.ChangeEnqueue);
        Assert.False(new WriteGateShadow(configuration: null, logger: null).Enabled);
        await new WriteGateShadow(configuration: null, logger: null).CompareAsync(null!, null, "p", Guid.NewGuid(), Guid.NewGuid(), true, CancellationToken.None, WriteGateStage.ChangeEnqueue);
        Assert.Equal(0, off.Compared + off.Skipped + off.Throttled + off.Failures);
        Assert.True(new WriteGateShadow(new ConfigurationBuilder().Build(), null).Enabled, "on by default once the host configures it");
    }

    // A comparison that fails (here a configuration or a context source that throws) never reaches the path: the invoice link hook
    // (a path the shadow still compares) answers as its own policy did, the shadow counts the failure.
    [PostgreSqlFact]
    public async Task Shadow_AnExceptionInTheComparison_DoesNotTouchThePath()
    {
        var seed = await SeedAsync(new GateState("N11"));
        var shadow = new WriteGateShadow(seed.Configuration, new ListLogger(), enabled: true, sample: TimeSpan.Zero, source: () => throw new InvalidOperationException("shadow source"));
        using (WriteGateShadow.Use(shadow))
        {
            await using var db = fixture.CreateContext(new FrozenClock(Start));
            var connection = await db.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == seed.ConnectionId);
            Assert.Null(await WriteGateShadowHooks.InvoiceQueueAsync(db, seed.Configuration, seed.TenantId, connection, null, CancellationToken.None));
            Assert.Equal("OWN_SKIP", await WriteGateShadowHooks.InvoiceQueueAsync(db, seed.Configuration, seed.TenantId, connection, "OWN_SKIP", CancellationToken.None));
        }
        Assert.Equal(2, shadow.Failures);
        Assert.Equal(0, shadow.Compared);
        var throwing = new WriteGateShadow(new ThrowingConfiguration(), new ListLogger(), enabled: true, sample: TimeSpan.Zero, source: OwnSource());
        await throwing.CompareAsync(null, null, "p", seed.TenantId, seed.ConnectionId, true, CancellationToken.None, WriteGateStage.ShipmentJob);
        Assert.Equal(1, throwing.Failures);
        Assert.Equal(0, throwing.Compared);
        await RetireAsync(seed);
    }

    private sealed class ThrowingConfiguration : IConfiguration
    {
        public string? this[string key] { get => throw new InvalidOperationException("shadow configuration read"); set => throw new InvalidOperationException(); }
        public IEnumerable<IConfigurationSection> GetChildren() => throw new InvalidOperationException();
        public Microsoft.Extensions.Primitives.IChangeToken GetReloadToken() => throw new InvalidOperationException();
        public IConfigurationSection GetSection(string key) => throw new InvalidOperationException("shadow configuration read");
    }

    // The sample: the same decision of a path on a connection is looked at once a sample; a changed decision at once; a caller's
    // open transaction is never read inside.
    [PostgreSqlFact]
    public async Task Shadow_SamplesPerDecision_AndSkipsInsideATransaction()
    {
        var seed = await SeedAsync(new GateState("N11"));
        var shadow = new WriteGateShadow(seed.Configuration, null, enabled: true, sample: TimeSpan.FromMinutes(1), source: OwnSource());
        await using (var db = fixture.CreateContext())
        {
            for (var index = 0; index < 5; index++)
                await shadow.CompareAsync(db, seed.Configuration, "p", seed.TenantId, seed.ConnectionId, true, CancellationToken.None, WriteGateStage.AutomaticDispatch);
            Assert.Equal(1, shadow.Compared);
            Assert.Equal(4, shadow.Throttled);
            await shadow.CompareAsync(db, seed.Configuration, "p", seed.TenantId, seed.ConnectionId, false, CancellationToken.None, WriteGateStage.AutomaticDispatch);
            Assert.Equal(2, shadow.Compared);
            Assert.Equal(1, shadow.Mismatched);
            await using var transaction = await db.Database.BeginTransactionAsync();
            await shadow.CompareAsync(db, seed.Configuration, "q", seed.TenantId, seed.ConnectionId, true, CancellationToken.None, WriteGateStage.AutomaticDispatch);
            Assert.Equal(1, shadow.Skipped);
            Assert.Equal(2, shadow.Compared);
        }
        await RetireAsync(seed);
    }

    // The path's context and connection are never the shadow's: a comparison runs no command on the context it is told about,
    // and a path that runs with the shadow on runs exactly the commands it runs with it off.
    [PostgreSqlFact]
    public async Task Shadow_RunsNoCommandOnThePathsContext()
    {
        var seed = await SeedAsync(new GateState("N11"));
        var counter = new CommandCounter();
        await using (var main = fixture.CreateContextWith(counter))
        {
            var shadow = new WriteGateShadow(seed.Configuration, null, enabled: true, sample: TimeSpan.Zero, source: OwnSource());
            await shadow.CompareAsync(main, seed.Configuration, "p", seed.TenantId, seed.ConnectionId, true, CancellationToken.None, WriteGateStage.AutomaticDispatch);
            Assert.Equal(1, shadow.Compared);
            Assert.Equal(0, counter.Commands);
        }
        // The same path, the same state, the shadow off and on: the same commands on the path's context.
        var commands = new List<int>();
        foreach (var on in new[] { false, true })
        {
            var twin = await SeedAsync(new GateState("N11"));
            var twinCounter = new CommandCounter();
            var twinShadow = new WriteGateShadow(twin.Configuration, null, enabled: on, sample: TimeSpan.Zero, source: OwnSource());
            using (WriteGateShadow.Use(twinShadow))
            {
                await using var main = fixture.CreateContextWith(twinCounter);
                var connection = await main.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == twin.ConnectionId);
                await WriteGateShadowHooks.InvoiceQueueAsync(main, twin.Configuration, twin.TenantId, connection, null, CancellationToken.None);
            }
            Assert.Equal(on ? 1 : 0, twinShadow.Compared);
            commands.Add(twinCounter.Commands);
            await RetireAsync(twin);
        }
        Assert.Equal(commands[0], commands[1]);
        await RetireAsync(seed);
    }

    // A read that outlives the budget is cut and counted (TimedOut, not Failures); the path's connection and the session-level
    // advisory lock it holds (MarketplaceSyncExecutionLock) are untouched: another session still cannot take the lock.
    [PostgreSqlFact]
    public async Task Shadow_ABudgetOverrun_LeavesThePathsConnectionAndAdvisoryLockInPlace()
    {
        var seed = await SeedAsync(new GateState("N11"));
        await using var main = fixture.CreateContext();
        await using var held = await MarketplaceSyncExecutionLock.TryAcquireAsync(main, seed.ConnectionId, MarketplaceJobTypes.PriceInventorySync, CancellationToken.None);
        Assert.NotNull(held);
        var shadow = new WriteGateShadow(seed.Configuration, null, enabled: true, sample: TimeSpan.Zero, budget: TimeSpan.FromMilliseconds(300),
            source: () => { var slow = fixture.CreateContextWith(new SlowRead()); return (slow, slow); });
        await shadow.CompareAsync(main, seed.Configuration, "p", seed.TenantId, seed.ConnectionId, true, CancellationToken.None, WriteGateStage.AutomaticDispatch);
        Assert.Equal(1, shadow.TimedOut);
        Assert.Equal(0, shadow.Failures);
        Assert.Equal(0, shadow.Compared);
        Assert.Equal(System.Data.ConnectionState.Open, main.Database.GetDbConnection().State);
        await using (var other = fixture.CreateContext())
            Assert.Null(await MarketplaceSyncExecutionLock.TryAcquireAsync(other, seed.ConnectionId, MarketplaceJobTypes.PriceInventorySync, CancellationToken.None));
        Assert.Equal(1, await main.Database.SqlQueryRaw<int>("SELECT 1 AS \"Value\"").SingleAsync());
        await RetireAsync(seed);
    }

    // At the limit a comparison is skipped, never waited for.
    [PostgreSqlFact]
    public async Task Shadow_AtTheConcurrencyLimit_SkipsInsteadOfWaiting()
    {
        var seed = await SeedAsync(new GateState("N11"));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var shadow = new WriteGateShadow(seed.Configuration, null, enabled: true, sample: TimeSpan.Zero, maxReaders: 1, budget: TimeSpan.FromSeconds(2),
            source: () => { var slow = fixture.CreateContextWith(new SlowRead(started)); return (slow, slow); });
        await using var main = fixture.CreateContext();
        var first = shadow.CompareAsync(main, seed.Configuration, "p", seed.TenantId, seed.ConnectionId, true, CancellationToken.None, WriteGateStage.AutomaticDispatch);
        await started.Task;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await shadow.CompareAsync(main, seed.Configuration, "q", seed.TenantId, seed.ConnectionId, true, CancellationToken.None, WriteGateStage.AutomaticDispatch);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), "the second comparison waited");
        Assert.Equal(1, shadow.Skipped);
        await first;
        Assert.Equal(1, shadow.TimedOut);
        await RetireAsync(seed);
    }
}
