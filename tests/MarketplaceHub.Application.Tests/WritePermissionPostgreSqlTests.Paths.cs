using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Plan item 6 (ARC-012): the REAL send paths run on the matrix of WritePermissionPostgreSqlTests. Every write gate decides by its own
// check AND WritePermission's stage (WriteGateDecision, F2-F4) and records each decision in place ("<path> [bound]",
// WriteGateLog.RecordBound). These tests pin that the paths and the stages agree wherever they should (no mismatch), that the paths
// really reached a decision (compared > 0 for the path), and that the differences that exist today are exactly the ones named in
// KnownDifferences. (Until 19 Dec 2026 the paths not bound yet were compared by a shadow; F4 bound the last ones and deleted it.)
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

    // What the matrix tallies for one test: the paths that reached a decision and what each said.
    private sealed class Tally
    {
        public readonly Dictionary<string, long> Compared = new(StringComparer.Ordinal);
        public readonly List<string> Different = [];
        public long Failures;

        public void Add(WriteGateLog decisions, ListLogger log, Seed seed)
        {
            foreach (var (path, counts) in decisions.Paths) Compared[path] = Compared.GetValueOrDefault(path) + counts.Compared;
            Failures += decisions.Failures;
            Different.AddRange(decisions.Recent.Select(x => $"{seed.State} | {x.Path} | {x.Stages} own={(x.Own ? "open" : "closed")} evaluated={(x.Evaluated ? "open" : "closed")} [{x.Reasons}]"));
            if (decisions.Mismatched > 0) Assert.Contains(log.Lines, x => x.Level == LogLevel.Error && x.Message.StartsWith("write-gate mismatch", StringComparison.Ordinal));
        }

        // A gate no path is bound to (the services' stages the Yazma Durumu card reads), compared here with its own decision.
        public void Agree(Seed seed, string label, WriteGateStage stage, bool own, WriteGateSnapshot snapshot)
        {
            var (passes, reasons) = WritePermission.EvaluateStage(snapshot, stage);
            Compared[label] = Compared.GetValueOrDefault(label) + 1;
            if (passes != own)
                Different.Add($"{seed.State} | {label} | {stage} own={(own ? "open" : "closed")} evaluated={(passes ? "open" : "closed")} [{string.Join(",", reasons.Select(x => x.Code))}]");
        }
    }

    // A log of this row's decisions in the container every later context of the calling test method carries (the paths read it
    // through their context, WriteGateLog.Of, as a host's contexts read the host's; the fixture's flow scope is set here, synchronously,
    // so it flows into every later await of the caller).
    private static (WriteGateLog Decisions, ListLogger Log) Watch()
    {
        var log = new ListLogger();
        var decisions = new WriteGateLog(log);
        PostgreSqlTenantIsolationFixture.UseServices(new ServiceCollection().AddSingleton(decisions).BuildServiceProvider());
        return (decisions, log);
    }

    // The differences the paths and WritePermission have today, by path and stage (everything else must agree). Empty entries are
    // the rule; each one is a real inconsistency named in the plan's report, to be settled before that gate is bound (the plan:
    // "F1'de fark çıkan aşama bağlanmaz").
    private static readonly string[] KnownDifferences = [];

    private static void NoUnexpectedDifference(Tally tally, params string[] paths)
    {
        Assert.Equal(0, tally.Failures);
        foreach (var path in paths) Assert.True(tally.Compared.GetValueOrDefault(path) > 0, $"{path} never reached a decision: {string.Join(", ", tally.Compared)}");
        var unexpected = tally.Different.Where(line => !KnownDifferences.Any(known => line.Contains(known, StringComparison.Ordinal))).ToList();
        Assert.True(unexpected.Count == 0, string.Join(Environment.NewLine, unexpected));
    }

    [PostgreSqlTheory]
    [MemberData(nameof(PlatformData))]
    public async Task Paths_ChangeDispatch_PathsAndStagesAgree(string platform)
    {
        var tally = new Tally();
        foreach (var state in States(platform))
        {
            var seed = await SeedAsync(state);
            var (decisions, log) = Watch();
            await using (var db = fixture.CreateContext(new FrozenClock(Start)))
            {
                await StockProjectionOutbox.EnqueueAsync(db, seed.TenantId, [new StockProjectionChange(seed.VariantId, 1, "bound-change")], Start, CancellationToken.None);
                await db.SaveChangesAsync();
            }
            await DispatchAsync(seed);
            tally.Add(decisions, log, seed);
            await RetireAsync(seed);
        }
        NoUnexpectedDifference(tally, "StockProjectionOutbox.EnqueueAsync [bound]", "PriceStockService.StockProjectionGate [bound]");
        Assert.True(tally.Compared.ContainsKey("PriceStockService.SubmitGate (automatic) [bound]"), "no automatic SUBMIT was ever reached");
    }

    [PostgreSqlTheory]
    [MemberData(nameof(PlatformData))]
    public async Task Paths_FollowUp_PathsAndStagesAgree(string platform)
    {
        var tally = new Tally();
        foreach (var state in States(platform))
        {
            var seed = await SeedAsync(state);
            var (decisions, log) = Watch();
            await using (var db = fixture.CreateContext(new FrozenClock(Start)))
            {
                await StockProjectionOutbox.EnqueueSupersededAsync(db, seed.TenantId, seed.ConnectionId, Guid.CreateVersion7(), [seed.VariantId], Start, CancellationToken.None);
                await db.SaveChangesAsync();
            }
            await DispatchAsync(seed);
            tally.Add(decisions, log, seed);
            await RetireAsync(seed);
        }
        NoUnexpectedDifference(tally, "StockProjectionOutbox.EnqueueSupersededAsync [bound]");
    }

    [PostgreSqlTheory]
    [MemberData(nameof(PlatformData))]
    public async Task Paths_CatchUpScan_PathsAndStagesAgree(string platform)
    {
        var tally = new Tally();
        foreach (var state in States(platform, rowsAlwaysPresent: true).Append(new GateState(platform, CatchUp: false)).Select(state => state with { Schedule = null }))
        {
            var seed = await SeedAsync(state);
            var (decisions, log) = Watch();
            await using (var db = fixture.CreateStrictContext())
                await new ScheduledJobProducer(db, new FrozenClock(Start), seed.Configuration).EnqueueDueAsync(CancellationToken.None);
            var scan = (await JobsAsync(seed, MarketplaceJobTypes.StockReconciliation)).SingleOrDefault(x => x.JobDedupKey.StartsWith("scheduled:stock-reconcile-short:", StringComparison.Ordinal));
            if (scan is not null)
            {
                await RunJobAsync(seed, scan, Marketplace());
                if ((await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).SingleOrDefault() is { } push) await SubmitAsync(seed, push);
            }
            tally.Add(decisions, log, seed);
            await RetireAsync(seed);
        }
        NoUnexpectedDifference(tally, "ScheduledJobProducer.EnqueueDueAsync (catch-up) [bound]");
    }

    [PostgreSqlTheory]
    [MemberData(nameof(PlatformData))]
    public async Task Paths_NightlyAndHourlySlots_PathsAndStagesAgree(string platform)
    {
        var tally = new Tally();
        foreach (var hourly in new[] { false, true })
            foreach (var state in ScheduleStates(platform, hourly))
            {
                var seed = await SeedAsync(state, scheduleHour: hourly ? 13 : 12);
                var (decisions, log) = Watch();
                await FullReconcileAsync(seed, hourly);
                tally.Add(decisions, log, seed);
                await RetireAsync(seed);
            }
        NoUnexpectedDifference(tally, "FullStockReconcileRuns.StartScheduleAsync (deep run) [bound]", "FullStockReconcileRuns.StartScheduleAsync (hourly cycle) [bound]");
    }

    // An open run: a paused deep run is a lasting hold (closed on both sides); a running run or a paused hourly cycle is a moment's
    // hold the stage does not count (open on both sides). Every slot reaches exactly one decision of its own kind.
    [PostgreSqlTheory]
    [InlineData("N11")]
    [InlineData("TRENDYOL")]
    public async Task Paths_AnOpenRun_SlotAndStageAgree(string platform)
    {
        var tally = new Tally();
        foreach (var (openRun, hourly) in new[] { ("PAUSED", false), ("PAUSED", true), ("PAUSED_HOURLY", false), ("PAUSED_HOURLY", true), ("RUNNING", false), ("RUNNING", true), (null as string, false) })
        {
            var seed = await SeedAsync(new GateState(platform, Schedule: hourly ? "HOURLY" : "DAILY", CycleMode: "DIFF", OpenRun: openRun), scheduleHour: hourly ? 13 : 12);
            var (decisions, log) = Watch();
            await FullReconcileAsync(seed, hourly);
            var slot = $"FullStockReconcileRuns.StartScheduleAsync ({(hourly ? "hourly cycle" : "deep run")}) [bound]";
            Assert.True(decisions.Paths.GetValueOrDefault(slot).Compared == 1, $"{seed.State}: {slot} was decided {decisions.Paths.GetValueOrDefault(slot).Compared} times: {string.Join(", ", decisions.Paths.Keys)}");
            tally.Add(decisions, log, seed);
            await RetireAsync(seed);
        }
        NoUnexpectedDifference(tally);
    }

    [PostgreSqlTheory]
    [MemberData(nameof(PlatformData))]
    public async Task Paths_ManualPanelSend_PathsAndStagesAgree(string platform)
    {
        var tally = new Tally();
        foreach (var state in States(platform).Append(new GateState(platform, Price: false, Stock: null)))
        {
            var seed = await SeedAsync(state);
            var (decisions, log) = Watch();
            ServiceResult<Guid> queued;
            await using (var db = fixture.CreateContext(new FrozenClock(Start)))
            {
                var service = new InventoryService(db, new CursorCodec(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), TimeProvider.System), new FrozenClock(Start), seed.Configuration);
                queued = await service.EnqueueProductPriceInventorySyncAsync(seed.TenantId, seed.ProductId, seed.ConnectionId, $"wp-{Guid.NewGuid():N}", "wp", CancellationToken.None);
            }
            if (queued.Succeeded) await SubmitAsync(seed, (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).Single(x => x.Id == queued.Value));
            tally.Add(decisions, log, seed);
            await RetireAsync(seed);
        }
        NoUnexpectedDifference(tally, "InventoryService.EnqueueProductPriceInventorySyncAsync [bound]");
        // Shopify has no panel send (its update goes as a publication).
        if (platform != "SHOPIFY") Assert.True(tally.Compared.ContainsKey("PriceStockService.SubmitGate (manual) [bound]"), "no manual SUBMIT was ever reached");
    }

    // The gates the services and jobs of publications, shipment actions and return decisions use, asked as the existing matrix asks
    // them (JobWriteSwitches, SalesContext), compared stage by stage: the product-create SUBMIT, the order-action services and
    // the action jobs. The jobs' and the SUBMIT's decisions are the ones their paths take (WriteGateDecision, bound by default); the
    // services' stages are no path's gate and are compared with the stored state directly.
    [PostgreSqlTheory]
    [MemberData(nameof(PlatformData))]
    public async Task Paths_PublicationAndOrderActionGates_StagesAgreeWithTheirOwnGates(string platform)
    {
        var tally = new Tally();
        var states = States(platform).Concat([new GateState(platform, Shipment: false, Return: false), new GateState(platform, Shipment: null, Return: null), new GateState(platform, Environment: "STAGE", Global: false), new GateState(platform, Environment: "STAGE")]);
        foreach (var state in states)
        {
            var seed = await SeedAsync(state);
            var (decisions, log) = Watch();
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
                    var snapshot = (await WriteGateSnapshot.LoadAsync(db, seed.Configuration, seed.TenantId, seed.ConnectionId, CancellationToken.None))!;
                    tally.Agree(seed, shipment ? "ShipmentService (gates)" : "ReturnDecisionService (gates)", shipment ? WriteGateStage.ShipmentService : WriteGateStage.ReturnService, service, snapshot);
                    var decided = await WriteGateDecision.DecideByIdAsync(db, seed.Configuration, WriteGateFamily.OrderAction, shipment ? "ActionJobService.ShipmentAction" : "ActionJobService.ReturnAction",
                        shipment ? WriteGateStage.ShipmentJob : WriteGateStage.ReturnJob, seed.TenantId, seed.ConnectionId, job, CancellationToken.None);
                    Assert.Equal(job, decided.Allowed);
                }
                var published = await WriteGateDecision.DecideByIdAsync(db, seed.Configuration, WriteGateFamily.Publication, "ProductJobService.CreateProductCore (submit)", WriteGateStage.PublicationSubmit,
                    seed.TenantId, seed.ConnectionId, submit, CancellationToken.None);
                Assert.Equal(submit, published.Allowed);
            }
            tally.Add(decisions, log, seed);
            await RetireAsync(seed);
        }
        NoUnexpectedDifference(tally, "ShipmentService (gates)", "ReturnDecisionService (gates)", "ActionJobService.ShipmentAction [bound]", "ActionJobService.ReturnAction [bound]",
            "ProductJobService.CreateProductCore (submit) [bound]");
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

    // ---- the invoice link queue (ARC-012 F4) --------------------------------------------------------------------

    // The queue keeps the delivery policy's own skip; with the policy open, WritePermission's InvoiceQueue stage decides too, and a
    // refusal by it alone is named as the policy names its skips. A missing document link stays the policy's alone (nothing is
    // decided), and with the family's switch off the policy decides alone.
    [PostgreSqlFact]
    public async Task InvoiceQueue_KeepsTheOwnSkip_AndNamesARefusalByWritePermissionAsThePolicyDoes()
    {
        var open = await SeedAsync(new GateState("N11"));
        var closed = await SeedAsync(new GateState("N11", Global: false));
        var (decisions, log) = Watch();
        await using (var db = fixture.CreateContext())
        {
            var openConnection = await db.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == open.ConnectionId);
            var closedConnection = await db.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == closed.ConnectionId);
            Assert.Null(await WriteGateDecision.InvoiceQueueAsync(db, open.Configuration, open.TenantId, openConnection, null, CancellationToken.None));
            Assert.Equal("OWN_SKIP", await WriteGateDecision.InvoiceQueueAsync(db, closed.Configuration, closed.TenantId, closedConnection, "OWN_SKIP", CancellationToken.None));
            Assert.Equal(InvoiceMarketplaceAutoDeliveryPolicy.LinkMissingCode,
                await WriteGateDecision.InvoiceQueueAsync(db, open.Configuration, open.TenantId, openConnection, InvoiceMarketplaceAutoDeliveryPolicy.LinkMissingCode, CancellationToken.None));
            // A policy that let it through where the server's flag is off (a difference, an Error line): WritePermission holds it back.
            Assert.Equal(InvoiceMarketplaceAutoDeliveryPolicy.WritesOffCode, await WriteGateDecision.InvoiceQueueAsync(db, closed.Configuration, closed.TenantId, closedConnection, null, CancellationToken.None));
            closed.Run.Settings[WriteGateDecision.SwitchKey(WriteGateFamily.InvoiceLink)] = "false";
            Assert.Null(await WriteGateDecision.InvoiceQueueAsync(db, closed.Configuration, closed.TenantId, closedConnection, null, CancellationToken.None));
        }
        Assert.Equal(3, decisions.Compared);
        var mismatch = Assert.Single(decisions.Recent);
        Assert.Equal(("InvoicingJobProcessor.QueueMarketplaceDeliveryAfterDocument [bound]", true, false), (mismatch.Path, mismatch.Own, mismatch.Evaluated));
        Assert.Contains(log.Lines, x => x.Level == LogLevel.Error && x.Message.StartsWith("write-gate mismatch", StringComparison.Ordinal));
        await RetireAsync(open);
        await RetireAsync(closed);
    }
}
