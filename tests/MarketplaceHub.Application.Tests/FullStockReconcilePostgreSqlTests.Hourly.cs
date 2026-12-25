using System.Text.Json;
using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Hourly checking (plan of 5 Dec 2026, phase S1): a sub-daily schedule's hourly cycles (read, compare, decide, send the
// differences only, no proof read; the next cycle's read judges the sends), "Saatlik Gölge" (sends nothing), the breakers,
// the race between the read and the send, and the deep slot / DAILY schedules unchanged. Start is 12:00 Istanbul; an
// HOURLY schedule at hour 0 makes 12:00 an hourly cycle and 00:00 the deep run. All codes and quantities are made up.
public sealed partial class FullStockReconcilePostgreSqlTests
{
    // mode: the deep run's; cycleMode: the hourly cycles' (a sub-daily schedule without one takes mode, for brevity).
    private async Task AddScheduleAsync(Seed seed, string frequency, string mode, int hour = 0, int minute = 0, string? cycleMode = null)
    {
        await using var db = fixture.CreateContext();
        var cycles = FullStockReconcilePolicy.SubDaily(frequency) ? cycleMode ?? FullStockReconcileModes.ParseCycle(mode) : null;
        db.FullStockReconcileSchedules.Add(new FullStockReconcileSchedule { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, ConnectionId = seed.Run.Connection.Id, Frequency = frequency, Hour = hour, Minute = minute, DayOfWeek = 1, Mode = mode, CycleMode = cycles, UpdatedAt = Start });
        await db.SaveChangesAsync();
    }

    // The connection reads its orders; its last order read began and finished at the given time (K2's "order sync fresh",
    // and the automatic send's order gate at SUBMIT).
    private async Task OrdersReadAsync(Seed seed, DateTimeOffset at)
    {
        await using var db = fixture.CreateContext();
        if (!await db.ConnectionSyncPolicies.AnyAsync(x => x.TenantId == seed.Run.Tenant.Id && x.ConnectionId == seed.Run.Connection.Id && x.ResourceType == "ORDERS"))
            db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, ConnectionId = seed.Run.Connection.Id, ResourceType = "ORDERS", IntervalSeconds = 180, Enabled = true, UserDefined = true });
        var cursor = await db.SyncCursors.SingleOrDefaultAsync(x => x.TenantId == seed.Run.Tenant.Id && x.ConnectionId == seed.Run.Connection.Id && x.ResourceType == OrderFreshnessGatePolicy.OrderReadCursor);
        if (cursor is null)
        {
            cursor = new SyncCursor { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, ConnectionId = seed.Run.Connection.Id, ResourceType = OrderFreshnessGatePolicy.OrderReadCursor };
            db.SyncCursors.Add(cursor);
        }
        cursor.LastAttemptAt = at.ToUniversalTime();
        cursor.LastSuccessAt = at.AddSeconds(1).ToUniversalTime();
        await db.SaveChangesAsync();
    }

    private async Task AddOrderAsync(Seed seed, string key, DateTimeOffset orderedAt)
    {
        await using var db = fixture.CreateContext();
        var orderId = Guid.CreateVersion7();
        var number = $"HR-{Guid.NewGuid():N}"[..20];
        db.Orders.Add(new Order { Id = orderId, TenantId = seed.Run.Tenant.Id, ConnectionId = seed.Run.Connection.Id, ExternalOrderId = number, OrderNumber = number, Currency = "TRY", GrossAmount = 500m, NetAmount = 500m, OrderedAt = orderedAt.ToUniversalTime(), LastRemoteModifiedAt = orderedAt.ToUniversalTime(), CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "CREATED", CreatedAt = orderedAt.ToUniversalTime(), UpdatedAt = orderedAt.ToUniversalTime(), Version = 1 }.Derived());
        db.OrderLines.Add(new OrderLine { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, OrderId = orderId, VariantId = seed.Variants[key], ExternalLineId = "line-1", Sku = key, TitleSnapshot = "Kazak", OrderedQuantity = 1m, UnitPrice = 500m, VatRate = 10m, RawStatus = "Created", Version = 1 });
        await db.SaveChangesAsync();
    }

    private static IConfiguration HourlySweepConfiguration(Dictionary<string, string?>? extra = null)
    {
        var settings = new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" };
        foreach (var (key, value) in extra ?? []) settings[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
    }

    // The scheduler's pass at the seed's clock; the run it started (null: none).
    private async Task<FullStockReconcileRun?> CycleAsync(Seed seed, Dictionary<string, string?>? settings = null)
    {
        var at = seed.Run.Clock.GetUtcNow();
        await using (var db = fixture.CreateContext())
            await FullStockReconcileRuns.SweepAsync(db, HourlySweepConfiguration(settings), at, CancellationToken.None);
        await using var check = fixture.CreateContext();
        return await check.FullStockReconcileRuns.AsNoTracking().Where(x => x.TenantId == seed.Run.Tenant.Id && x.CreatedAt >= at.ToUniversalTime().AddSeconds(-1)).OrderByDescending(x => x.CreatedAt).FirstOrDefaultAsync();
    }

    // The cycle's read: opened by its first round, completed with these lines, begun at the given time.
    private async Task<DateTimeOffset> ReadCycleAsync(Seed seed, GoldenMarketplace port, Guid runId, IEnumerable<ReadLine> lines, string status = MarketplaceComparisonStatuses.Completed, bool sameAside = false)
    {
        Assert.Equal("FULL_STOCK_NIGHTLY_READ_STARTED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "read"))!.ErrorCode);
        var comparisonId = (await RunRowAsync(runId)).ReadComparisonRunId!.Value;
        await CompleteComparisonAsync(seed, comparisonId, lines, status, sameAside: sameAside);
        var startedAt = seed.Run.Clock.GetUtcNow().AddSeconds(-20);
        await using var db = fixture.CreateContext();
        await db.MarketplaceComparisonRuns.Where(x => x.Id == comparisonId).ExecuteUpdateAsync(set => set.SetProperty(x => x.StartedAt, startedAt.ToUniversalTime()).SetProperty(x => x.CompletedAt, startedAt.AddSeconds(15).ToUniversalTime()));
        return startedAt;
    }

    // Rounds and batches until the run is no longer running (each step a minute later), at most a few.
    private async Task DrainAsync(Seed seed, GoldenMarketplace port, Guid runId)
    {
        for (var step = 0; step < 12 && (await RunRowAsync(runId)).Status == FullStockReconcilePolicy.Running; step++)
        {
            seed.Run.Clock.Advance(TimeSpan.FromMinutes(1));
            await OrdersReadAsync(seed, seed.Run.Clock.GetUtcNow());
            if (await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, $"batch-{step}") is null)
                await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, $"round-{step}");
        }
    }

    private async Task<List<IntegrationJob>> BatchJobsAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        return await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync).OrderBy(x => x.CreatedAt).ToListAsync();
    }

    private static HashSet<Guid> PayloadVariants(IntegrationJob job) =>
        JsonSerializer.Deserialize<PriceInventoryJobPayload>(job.PayloadJson)!.Lines.Select(line => line.VariantId).ToHashSet();

    // An hourly DIFF cycle: a stock the marketplace shows above the panel's goes at once; one below waits (first sighting);
    // no proof read follows the send. The next cycle's read judges the send (closed) and, the same difference seen again with
    // the order read caught up, raises the waiting one.
    [PostgreSqlFact]
    public async Task HourlyDiff_SendsTheDifferencesItMay_WithoutAProofRead_AndTheNextCycleJudgesAndConfirms()
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        var port = new Scripted().Port("TRENDYOL");
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Diff);
        var first = await CycleAsync(seed);
        Assert.NotNull(first);
        Assert.Equal((FullStockReconcileCycles.Hourly, FullStockReconcileModes.Diff, FullStockReconcilePhases.Read, FullStockReconcilePolicy.ScheduledTrigger), (first!.Cycle, first.Mode, first.Phase, first.Trigger));

        var read = await ReadCycleAsync(seed, port, first.Id, [new("A-S", 0, 0), new("A-M", 5, 7), new("B-S", 3, 1)]);
        await OrdersReadAsync(seed, read.AddSeconds(30));
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "plan"))!.ErrorCode);
        var planned = await RunRowAsync(first.Id);
        Assert.Equal((FullStockReconcilePhases.Send, 3, 1, 2, 2, 1), (planned.Phase, planned.ListingsRead, planned.SameCount, planned.DiffCount, planned.DiffStockCount, planned.WouldSendCount));
        var lines = (await LinesAsync(first.Id)).ToDictionary(x => x.VariantId);
        Assert.Equal(2, lines.Count);
        Assert.Null(lines[seed.Variants["A-M"]].Outcome);
        Assert.Equal(HourlyDecisions.WaitConfirmation, lines[seed.Variants["B-S"]].Outcome);
        Assert.Equal([seed.Variants["A-M"]], PayloadVariants(Assert.Single(await BatchJobsAsync(seed))));

        await DrainAsync(seed, port, first.Id);
        var done = await RunRowAsync(first.Id);
        Assert.Equal((FullStockReconcilePolicy.Completed, FullStockReconcilePhases.Done, 1), (done.Status, done.Phase, done.SentCount));
        Assert.Null(done.VerifyComparisonRunId);
        Assert.Null(done.VerifyDueAt);
        Assert.Null(done.Breaker);
        await using (var db = fixture.CreateContext())
            Assert.Equal(1, await db.MarketplaceComparisonRuns.CountAsync(x => x.ReconcileRunId == first.Id));

        // The next hour: A-M reads the sent 5 (closed by this read), B-S still reads 1 against 3 with the order read caught up.
        seed.Run.Clock.Advance(TimeSpan.FromHours(1));
        var second = await CycleAsync(seed);
        Assert.Equal(FullStockReconcileCycles.Hourly, second!.Cycle);
        var read2 = await ReadCycleAsync(seed, port, second.Id, [new("A-S", 0, 0), new("A-M", 5, 5), new("B-S", 3, 1)]);
        await OrdersReadAsync(seed, read2.AddSeconds(30));
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "plan-2"))!.ErrorCode);
        var judged = Assert.Single(await LinesAsync(first.Id), x => x.VariantId == seed.Variants["A-M"]);
        Assert.Equal((NightlyReconcileOutcomes.Closed, PriceStockSendResults.Applied, 5m), (judged.Outcome, judged.SendResult, judged.VerifyStock));
        var raised = Assert.Single(await LinesAsync(second.Id));
        Assert.Equal((seed.Variants["B-S"], (string?)null), (raised.VariantId, raised.Outcome));
        Assert.Equal([seed.Variants["B-S"]], PayloadVariants((await BatchJobsAsync(seed)).Last()));
    }

    // "Saatlik Gölge": the cycle reads, compares and decides, sends nothing and records what it would have sent and what K2
    // would hold; the panel shows the cycle's counts in one line. Hourly cycles are never the nightly summary or its gate.
    [PostgreSqlFact]
    public async Task HourlyShadow_SendsNothing_AndRecordsWhatItWouldSend()
    {
        var seed = await SeedAsync();
        var port = new Scripted().Port("TRENDYOL");
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Shadow);
        var cycle = await CycleAsync(seed);
        await ReadCycleAsync(seed, port, cycle!.Id, [new("A-S", 0, 0), new("A-M", 5, 7), new("B-S", 3, 1)]);
        Assert.Equal("FULL_STOCK_RECONCILE_COMPLETED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "plan"))!.ErrorCode);
        Assert.Empty(await BatchJobsAsync(seed));
        var done = await RunRowAsync(cycle.Id);
        Assert.Equal((FullStockReconcilePolicy.Completed, FullStockReconcilePhases.Done, 0, 1, 2), (done.Status, done.Phase, done.SentCount, done.WouldSendCount, done.DiffCount));
        Assert.Equal("[]", done.PlannedJson);
        var lines = (await LinesAsync(cycle.Id)).ToDictionary(x => x.VariantId, x => x.Outcome);
        Assert.Equal(HourlyDecisions.WouldSend, lines[seed.Variants["A-M"]]);
        Assert.Equal(HourlyDecisions.WaitConfirmation, lines[seed.Variants["B-S"]]);
        await using var db = fixture.CreateContext();
        var view = Assert.Single((await Service(db).OverviewAsync(seed.Run.Tenant.Id, seed.Run.Connection.Id, CancellationToken.None)).Value!);
        var figures = view.Run!.Nightly!;
        Assert.Equal((FullStockReconcileCycles.Hourly, 1, 1, 0), (figures.Cycle, figures.WouldSend, figures.WaitingConfirmation, figures.UnreadableHeld));
        Assert.Equal("3 okundu, 1 aynı, 2 fark (2 stok / 0 fiyat), gönderilirdi 1 (gölge, gönderilmedi), 1 doğrulama bekliyor", figures.Line);
        Assert.Null(view.LastNightly);
        Assert.Equal(0, view.Gate!.Nights);
    }

    // The race (K2): the marketplace shows less stock than the panel for both A-M and B-S in two cycles in a row with the
    // order read caught up, so the second cycle raises both; batch by batch, an order of B-S lands after the read and before
    // B-S's batch: B-S is not sent, its line waits again, and the run does not end "Eksik Bitti".
    [PostgreSqlFact]
    public async Task HourlyDiff_AnOrderBetweenTheReadAndTheSend_KeepsThatRaiseBack()
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        var port = new Scripted().Port("TRENDYOL");
        var oneByOne = new Dictionary<string, string?> { ["MarketplaceSync:FullStockReconcile:BatchSize:TRENDYOL"] = "1" };
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Diff);
        ReadLine[] below = [new("A-S", 0, 0), new("A-M", 5, 4), new("B-S", 3, 1)];
        var first = await CycleAsync(seed, oneByOne);
        var read = await ReadCycleAsync(seed, port, first!.Id, below);
        await OrdersReadAsync(seed, read.AddSeconds(30));
        Assert.Equal("FULL_STOCK_RECONCILE_COMPLETED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "first"))!.ErrorCode);
        Assert.Equal(2, FullStockReconcileNightly.Tally((await RunRowAsync(first.Id)).OutcomeJson)[HourlyDecisions.WaitConfirmation]);
        Assert.Empty(await BatchJobsAsync(seed));

        seed.Run.Clock.Advance(TimeSpan.FromHours(1));
        var second = await CycleAsync(seed, oneByOne);
        var read2 = await ReadCycleAsync(seed, port, second!.Id, below);
        await OrdersReadAsync(seed, read2.AddSeconds(30));
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "plan"))!.ErrorCode);
        Assert.Equal([seed.Variants["A-M"]], PayloadVariants(Assert.Single(await BatchJobsAsync(seed))));
        await AddOrderAsync(seed, "B-S", seed.Run.Clock.GetUtcNow());
        await DrainAsync(seed, port, second.Id);

        Assert.Equal([seed.Variants["A-M"]], PayloadVariants(Assert.Single(await BatchJobsAsync(seed))));
        var done = await RunRowAsync(second.Id);
        Assert.Equal((FullStockReconcilePolicy.Completed, 0), (done.Status, done.MissingCount));
        var held = Assert.Single(await LinesAsync(second.Id), x => x.VariantId == seed.Variants["B-S"]);
        Assert.Equal(HourlyDecisions.WaitConfirmation, held.Outcome);
        Assert.Contains("sipariş", held.OutcomeNote, StringComparison.Ordinal);
    }

    // The same race when the order lands before the cycle decides: it waits at once and nothing goes.
    [PostgreSqlFact]
    public async Task HourlyDiff_AnOrderAfterTheReadBeforeTheDecision_SendsNothingForIt()
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        var port = new Scripted().Port("TRENDYOL");
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Diff);
        ReadLine[] below = [new("A-S", 0, 0), new("A-M", 5, 5), new("B-S", 3, 1)];
        var first = await CycleAsync(seed);
        var read = await ReadCycleAsync(seed, port, first!.Id, below);
        await OrdersReadAsync(seed, read.AddSeconds(30));
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "first");
        seed.Run.Clock.Advance(TimeSpan.FromHours(1));
        var second = await CycleAsync(seed);
        var read2 = await ReadCycleAsync(seed, port, second!.Id, below);
        await AddOrderAsync(seed, "B-S", read2.AddSeconds(10));
        await OrdersReadAsync(seed, read2.AddSeconds(30));
        Assert.Equal("FULL_STOCK_RECONCILE_COMPLETED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "plan"))!.ErrorCode);
        Assert.Empty(await BatchJobsAsync(seed));
        Assert.Equal(HourlyDecisions.WaitConfirmation, Assert.Single(await LinesAsync(second.Id)).Outcome);
    }

    // ---- K2, parked raises (live on 6 Dec 2026: Trendyol QU5101010101, panel 2, marketplace 1, waited hour after hour) ----

    private static readonly ReadLine[] FirstSighting = [new("A-S", 0, 0), new("A-M", 5, 5), new("B-S", 3, 1)];
    // A-M: the marketplace shows more than the panel (lowered at once); B-S: less, the same as the hour before.
    private static readonly ReadLine[] AboveAndBelow = [new("A-S", 0, 0), new("A-M", 5, 7), new("B-S", 3, 1)];

    // Two hourly cycles of a DIFF schedule; the first sees B-S below the panel for the first time, the second reads `second`
    // with the connection's last order read begun before that read (alive, not caught up). Returns the second run after its
    // plan round. The batch's own order guard does not wait here (its maximum wait is 0), so only K2's parking is tested.
    private async Task<(Seed Seed, GoldenMarketplace Port, FullStockReconcileRun Second)> ParkedCycleAsync(ReadLine[] second)
    {
        var seed = await SeedAsync();
        seed.Run.Settings["MarketplaceSync:StockPush:OrderFreshnessMaxWaitSeconds"] = "0";
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        var port = new Scripted().Port("TRENDYOL");
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Diff);
        var first = await CycleAsync(seed);
        var read = await ReadCycleAsync(seed, port, first!.Id, FirstSighting);
        await OrdersReadAsync(seed, read.AddSeconds(30));
        Assert.Equal("FULL_STOCK_RECONCILE_COMPLETED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "first"))!.ErrorCode);
        var firstLine = Assert.Single(await LinesAsync(first.Id));
        Assert.Equal(HourlyDecisions.WaitConfirmation, firstLine.Outcome);
        Assert.Contains("ilk kez", firstLine.OutcomeNote, StringComparison.Ordinal);

        seed.Run.Clock.Advance(TimeSpan.FromHours(1));
        var cycle = await CycleAsync(seed);
        var read2 = await ReadCycleAsync(seed, port, cycle!.Id, second);
        await OrdersReadAsync(seed, read2.AddMinutes(-4));
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "plan");
        return (seed, port, cycle);
    }

    // Rounds and batches until the run ends, each step a minute later; with ordersRead an order read finishes at each step.
    private async Task StepToEndAsync(Seed seed, GoldenMarketplace port, Guid runId, bool ordersRead)
    {
        for (var step = 0; step < 20 && (await RunRowAsync(runId)).Status == FullStockReconcilePolicy.Running; step++)
        {
            seed.Run.Clock.Advance(TimeSpan.FromMinutes(1));
            if (ordersRead) await OrdersReadAsync(seed, seed.Run.Clock.GetUtcNow());
            if (await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, $"batch-{step}") is null)
                await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, $"round-{step}");
        }
    }

    private async Task<FullStockReconcileLine> LineAsync(Guid runId, Seed seed, string key) =>
        Assert.Single(await LinesAsync(runId), x => x.VariantId == seed.Variants[key]);

    // The reviewer's case: A-M (marketplace above the panel) goes in the first pass at once, as before; B-S (below, seen the
    // hour before, order read not caught up) is parked, and the round only probes while it waits. Once an order read that
    // began after the read has finished, B-S is judged again and goes as the run's second batch. Without any order read,
    // the wait ends at read end + 10 minutes and B-S is never sent; its line says why.
    [PostgreSqlFact]
    public async Task HourlyDiff_AboveGoesAtOnce_ParkedRaiseGoesAfterTheOrderSync_NeverWithoutIt()
    {
        foreach (var orderReadComes in new[] { true, false })
        {
            var (seed, port, second) = await ParkedCycleAsync(AboveAndBelow);
            Assert.Equal(FullStockReconcilePhases.Send, (await RunRowAsync(second.Id)).Phase);
            Assert.Equal([seed.Variants["A-M"]], PayloadVariants(Assert.Single(await BatchJobsAsync(seed))));
            Assert.Null((await LineAsync(second.Id, seed, "A-M")).Outcome);
            var parked = await LineAsync(second.Id, seed, "B-S");
            Assert.Equal(HourlyDecisions.WaitOrderSync, parked.Outcome);
            Assert.Equal(HourlyReconcilePolicy.ParkedNote, parked.OutcomeNote);
            Assert.Equal(1, FullStockReconcileNightly.Tally((await RunRowAsync(second.Id)).OutcomeJson)[HourlyDecisions.WaitConfirmation]);

            // A-M's batch goes; the round after it only probes the order sync (the same job, re-armed).
            await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "batch-am");
            Assert.True((await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "probe"))!.Continues);
            Assert.Equal(HourlyDecisions.WaitOrderSync, (await LineAsync(second.Id, seed, "B-S")).Outcome);
            Assert.Single(await BatchJobsAsync(seed));

            if (orderReadComes)
            {
                seed.Run.Clock.Advance(TimeSpan.FromMinutes(1));
                await OrdersReadAsync(seed, seed.Run.Clock.GetUtcNow());
                Assert.Equal("FULL_STOCK_HOURLY_RAISES_PLANNED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "judge"))!.ErrorCode);
                Assert.Null((await LineAsync(second.Id, seed, "B-S")).Outcome);
                await StepToEndAsync(seed, port, second.Id, ordersRead: true);
                var batches = await BatchJobsAsync(seed);
                Assert.Equal(2, batches.Count);
                Assert.Equal([seed.Variants["B-S"]], PayloadVariants(batches.Last()));
                var done = await RunRowAsync(second.Id);
                Assert.Equal((FullStockReconcilePolicy.Completed, 2, 2), (done.Status, done.SentCount, done.PlannedCount));
                Assert.Equal(0, FullStockReconcileNightly.Tally(done.OutcomeJson)[HourlyDecisions.WaitConfirmation]);
            }
            else
            {
                await StepToEndAsync(seed, port, second.Id, ordersRead: false);
                var done = await RunRowAsync(second.Id);
                Assert.Equal((FullStockReconcilePolicy.Completed, 1), (done.Status, done.SentCount));
                Assert.Equal([seed.Variants["A-M"]], PayloadVariants(Assert.Single(await BatchJobsAsync(seed))));
                var held = await LineAsync(second.Id, seed, "B-S");
                Assert.Equal(HourlyDecisions.WaitConfirmation, held.Outcome);
                Assert.Contains("sipariş okuması tamamlanmadı", held.OutcomeNote, StringComparison.Ordinal);
                Assert.Equal(1, FullStockReconcileNightly.Tally(done.OutcomeJson)[HourlyDecisions.WaitConfirmation]);
            }
        }
    }

    // An order of B-S lands while its raise is parked: the order read that ends the wait brings it, and the judgement holds
    // the raise (K2's activity); A-M had gone in the first pass.
    [PostgreSqlFact]
    public async Task HourlyDiff_AnOrderArrivesWhileTheRaiseIsParked_StillWaits_TheOtherWentAlready()
    {
        var (seed, port, second) = await ParkedCycleAsync(AboveAndBelow);
        await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "batch-am");
        Assert.True((await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "probe"))!.Continues);
        seed.Run.Clock.Advance(TimeSpan.FromMinutes(1));
        await AddOrderAsync(seed, "B-S", seed.Run.Clock.GetUtcNow());
        await OrdersReadAsync(seed, seed.Run.Clock.GetUtcNow());
        Assert.Equal("FULL_STOCK_RECONCILE_COMPLETED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "judge"))!.ErrorCode);
        Assert.Equal([seed.Variants["A-M"]], PayloadVariants(Assert.Single(await BatchJobsAsync(seed))));
        var held = await LineAsync(second.Id, seed, "B-S");
        Assert.Equal(HourlyDecisions.WaitConfirmation, held.Outcome);
        Assert.Contains("sipariş, iptal ya da iade", held.OutcomeNote, StringComparison.Ordinal);
    }

    // The panel changes while B-S is parked: its line keeps the versions of its read (written in the first pass), so the
    // next cycle's read sees the panel moved and closes the sent value as "panel moved", never "not reflected".
    [PostgreSqlFact]
    public async Task HourlyDiff_PanelChangesWhileParked_TheLineKeepsItsReadVersions_AndTheProofSaysPanelMoved()
    {
        var (seed, port, second) = await ParkedCycleAsync([new("A-S", 0, 0), new("A-M", 5, 5), new("B-S", 3, 1)]);
        Assert.True((await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "probe"))!.Continues);
        Assert.Equal(4, (await LineAsync(second.Id, seed, "B-S")).ProjectionVersionAtRead);
        await using (var db = fixture.CreateContext())
            await db.InventoryItems.Where(x => x.TenantId == seed.Run.Tenant.Id && x.VariantId == seed.Variants["B-S"]).ExecuteUpdateAsync(set => set.SetProperty(x => x.OnHand, 4m).SetProperty(x => x.Available, 4m).SetProperty(x => x.ProjectionVersion, 5));
        seed.Run.Clock.Advance(TimeSpan.FromMinutes(1));
        await OrdersReadAsync(seed, seed.Run.Clock.GetUtcNow());
        Assert.Equal("FULL_STOCK_HOURLY_RAISES_PLANNED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "judge"))!.ErrorCode);
        await StepToEndAsync(seed, port, second.Id, ordersRead: true);
        var sent = await LineAsync(second.Id, seed, "B-S");
        Assert.Equal((4L, 3m, (string?)null), (sent.ProjectionVersionAtRead!.Value, sent.PanelStockAtRead!.Value, sent.Outcome));

        // The panel moves on again before the next cycle; the marketplace shows the 4 that was sent.
        await using (var db = fixture.CreateContext())
            await db.InventoryItems.Where(x => x.TenantId == seed.Run.Tenant.Id && x.VariantId == seed.Variants["B-S"]).ExecuteUpdateAsync(set => set.SetProperty(x => x.OnHand, 6m).SetProperty(x => x.Available, 6m).SetProperty(x => x.ProjectionVersion, 6));
        seed.Run.Clock.Advance(TimeSpan.FromHours(1));
        var third = await CycleAsync(seed);
        var read3 = await ReadCycleAsync(seed, port, third!.Id, [new("A-S", 0, 0), new("A-M", 5, 5), new("B-S", 6, 4)]);
        await OrdersReadAsync(seed, read3.AddSeconds(30));
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "third");
        Assert.Equal(NightlyReconcileOutcomes.ClosedPanelMoved, (await LineAsync(second.Id, seed, "B-S")).Outcome);
    }

    // K7: a failed read, a read past its deadline, far fewer listings than the last read, or differences above the cap: the
    // cycle sends nothing, never falls back to a full send, and ends saying why (the cap "awaiting approval").
    [PostgreSqlFact]
    public async Task HourlyBreakers_SendNothing_NeverFallBack_AndSayWhy()
    {
        var port = new Scripted().Port("TRENDYOL");

        var failed = await SeedAsync();
        await AddScheduleAsync(failed, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Diff);
        var failedRun = await CycleAsync(failed);
        await ReadCycleAsync(failed, port, failedRun!.Id, [], MarketplaceComparisonStatuses.Failed);
        Assert.Equal("FULL_STOCK_RECONCILE_COMPLETED", (await RunNextAsync(failed, port, MarketplaceJobTypes.StockReconciliation, "failed"))!.ErrorCode);
        var failedRow = await RunRowAsync(failedRun.Id);
        Assert.Equal((HourlyBreakers.ReadFailed, (string?)null, "[]", 0), (failedRow.Breaker, failedRow.FallbackReason, failedRow.PlannedJson, failedRow.SentCount));
        Assert.Empty(await BatchJobsAsync(failed));

        var slow = await SeedAsync();
        await AddScheduleAsync(slow, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Diff);
        var slowRun = await CycleAsync(slow);
        Assert.Equal("FULL_STOCK_NIGHTLY_READ_STARTED", (await RunNextAsync(slow, port, MarketplaceJobTypes.StockReconciliation, "read"))!.ErrorCode);
        slow.Run.Clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal("FULL_STOCK_RECONCILE_COMPLETED", (await RunNextAsync(slow, port, MarketplaceJobTypes.StockReconciliation, "late"))!.ErrorCode);
        var slowRow = await RunRowAsync(slowRun!.Id);
        Assert.Equal((HourlyBreakers.ReadDeadline, (string?)null), (slowRow.Breaker, slowRow.FallbackReason));
        Assert.Contains("10 dakikada", slowRow.PauseReason, StringComparison.Ordinal);
        Assert.Empty(await BatchJobsAsync(slow));

        var shrunk = await SeedAsync();
        await AddScheduleAsync(shrunk, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Diff);
        var full = await CycleAsync(shrunk);
        await ReadCycleAsync(shrunk, port, full!.Id, [new("A-S", 0, 0), new("A-M", 5, 5), new("B-S", 3, 3)]);
        await RunNextAsync(shrunk, port, MarketplaceJobTypes.StockReconciliation, "full");
        shrunk.Run.Clock.Advance(TimeSpan.FromHours(1));
        var partial = await CycleAsync(shrunk);
        await ReadCycleAsync(shrunk, port, partial!.Id, [new("A-M", 5, 9), new("B-S", 3, 3)]);
        await RunNextAsync(shrunk, port, MarketplaceJobTypes.StockReconciliation, "partial");
        var partialRow = await RunRowAsync(partial.Id);
        Assert.Equal((HourlyBreakers.ListingsDrop, 2), (partialRow.Breaker, partialRow.ListingsRead));
        Assert.Empty(await LinesAsync(partial.Id));
        Assert.Empty(await BatchJobsAsync(shrunk));

        var many = await SeedAsync();
        many.Run.Settings["MarketplaceSync:FullStockReconcile:Hourly:MaxDiffOffers"] = "1";
        many.Run.Settings["MarketplaceSync:FullStockReconcile:Hourly:MaxDiffShare"] = "1";
        many.Run.Settings["MarketplaceSync:FullStockReconcile:Hourly:MinDiffCap"] = "0";
        await AddScheduleAsync(many, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Diff);
        var capped = await CycleAsync(many);
        await ReadCycleAsync(many, port, capped!.Id, [new("A-S", 0, 0), new("A-M", 5, 7), new("B-S", 3, 6)]);
        Assert.Equal("FULL_STOCK_RECONCILE_COMPLETED", (await RunNextAsync(many, port, MarketplaceJobTypes.StockReconciliation, "capped"))!.ErrorCode);
        var cappedRow = await RunRowAsync(capped.Id);
        Assert.Equal((HourlyBreakers.DiffCap, 2, 2, 0), (cappedRow.Breaker, cappedRow.DiffCount, cappedRow.WouldSendCount, cappedRow.SentCount));
        Assert.All(await LinesAsync(capped.Id), line => Assert.Equal(HourlyDecisions.BreakerHeld, line.Outcome));
        Assert.Empty(await BatchJobsAsync(many));
        await using var db = fixture.CreateContext();
        var view = Assert.Single((await Service(db).OverviewAsync(many.Run.Tenant.Id, many.Run.Connection.Id, CancellationToken.None)).Value!);
        Assert.True(view.Run!.Nightly!.AwaitingApproval);
        Assert.StartsWith("Fark sayısı tavanın üstünde", view.Run.Nightly.BreakerLabel, StringComparison.Ordinal);
        // A stopped cycle is not a successful one.
        Assert.Null(view.LastCompletedAt);
    }

    // A DAILY schedule in FULL, SHADOW and DIFF starts exactly the run it started before (no cycle kind, the same phase and
    // plan), and the deep slot of a sub-daily schedule (its own hour) is such a daily run: read, send, then the proof wait.
    [PostgreSqlFact]
    public async Task DailySchedules_AndTheDeepSlot_RunAsBefore()
    {
        foreach (var mode in FullStockReconcileModes.All)
        {
            var seed = await SeedAsync();
            await AddScheduleAsync(seed, FullStockReconcilePolicy.Daily, mode, hour: 11);
            var run = await CycleAsync(seed);
            Assert.NotNull(run);
            Assert.Null(run!.Cycle);
            Assert.Equal(mode, run.Mode);
            if (mode == FullStockReconcileModes.Full) Assert.Equal(((string?)null, 3), (run.Phase, run.PlannedCount));
            else Assert.Equal((FullStockReconcilePhases.Read, "[]"), (run.Phase, run.PlannedJson));
        }

        var deep = await SeedAsync();
        await PriceKnownAsync(deep, "A-S", "A-M", "B-S");
        var port = new Scripted().Port("TRENDYOL");
        // Trendyol's live shape for S2: the night DIFF, the hourly cycles SHADOW. The deep slot (12:00 here) runs DIFF as the
        // night does today: only the differences go, then a proof read; never a full send.
        ReadLine[] read = [new("A-S", 0, 0), new("A-M", 5, 7), new("B-S", 3, 1)];
        await AddScheduleAsync(deep, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Diff, hour: 12, cycleMode: FullStockReconcileModes.Shadow);
        var deepRun = await CycleAsync(deep);
        Assert.Equal(((string?)null, FullStockReconcileModes.Diff), (deepRun!.Cycle, deepRun.Mode));
        await ReadCycleAsync(deep, port, deepRun.Id, read);
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(deep, port, MarketplaceJobTypes.StockReconciliation, "plan"))!.ErrorCode);
        // The nightly rules: both differences go (no K2 wait), A-S (the same) does not, and a proof read follows.
        Assert.Equal(new HashSet<Guid> { deep.Variants["A-M"], deep.Variants["B-S"] }, PayloadVariants(Assert.Single(await BatchJobsAsync(deep))));
        Assert.Equal(2, (await RunRowAsync(deepRun.Id)).PlannedCount);
        await RunNextAsync(deep, port, MarketplaceJobTypes.PriceInventorySync, "batch");
        Assert.Equal("FULL_STOCK_NIGHTLY_SENT", (await RunNextAsync(deep, port, MarketplaceJobTypes.StockReconciliation, "sent"))!.ErrorCode);
        Assert.Equal(FullStockReconcilePhases.VerifyWait, (await RunRowAsync(deepRun.Id)).Phase);

        // The same schedule's hourly slot (12:00 with the deep run at 00:00): the cycle takes CycleMode SHADOW and sends nothing.
        var hourly = await SeedAsync();
        await PriceKnownAsync(hourly, "A-S", "A-M", "B-S");
        await AddScheduleAsync(hourly, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Diff, cycleMode: FullStockReconcileModes.Shadow);
        var cycle = await CycleAsync(hourly);
        Assert.Equal((FullStockReconcileCycles.Hourly, FullStockReconcileModes.Shadow), (cycle!.Cycle, cycle.Mode));
        await ReadCycleAsync(hourly, port, cycle.Id, read);
        Assert.Equal("FULL_STOCK_RECONCILE_COMPLETED", (await RunNextAsync(hourly, port, MarketplaceJobTypes.StockReconciliation, "cycle"))!.ErrorCode);
        Assert.Empty(await BatchJobsAsync(hourly));
        Assert.Equal(1, (await RunRowAsync(cycle.Id)).WouldSendCount);
    }

    // L48-01: a schedule being closed keeps its frequency and hourly method; saving it closed again changes neither, switching it on drops them.
    [PostgreSqlFact]
    public async Task AClosedSchedule_KeepsWhatItWasClosedWith_UntilItIsOnAgain()
    {
        var seed = await SeedAsync();
        async Task<FullStockReconcileScheduleView> SaveAsync(string frequency, int hour, string? cycleMode = null)
        {
            await using var db = fixture.CreateContext();
            var saved = await Service(db).SetScheduleAsync(seed.Run.Tenant.Id, null, seed.Run.Connection.Id, new(frequency, hour, 1, 5, FullStockReconcileModes.Diff, cycleMode), CancellationToken.None);
            Assert.True(saved.Succeeded, saved.Error?.Message);
            var read = Assert.Single((await Service(db).OverviewAsync(seed.Run.Tenant.Id, seed.Run.Connection.Id, CancellationToken.None)).Value!).Schedule;
            Assert.Equal((saved.Value!.ClosedFrequency, saved.Value.ClosedCycleMode), (read.ClosedFrequency, read.ClosedCycleMode));
            return saved.Value;
        }

        Assert.Null((await SaveAsync(FullStockReconcilePolicy.Every2Hours, 1, FullStockReconcileModes.Diff)).ClosedFrequency);
        foreach (var hour in new[] { 1, 3 })
        {
            var closed = await SaveAsync(FullStockReconcilePolicy.Off, hour);
            Assert.Equal((FullStockReconcilePolicy.Off, (string?)null, FullStockReconcilePolicy.Every2Hours, FullStockReconcileModes.Diff), (closed.Frequency, closed.CycleMode, closed.ClosedFrequency, closed.ClosedCycleMode));
        }
        var daily = await SaveAsync(FullStockReconcilePolicy.Daily, 1);
        Assert.Equal(((string?)null, (string?)null), (daily.ClosedFrequency, daily.ClosedCycleMode));
        var closedDaily = await SaveAsync(FullStockReconcilePolicy.Off, 1);
        Assert.Equal((FullStockReconcilePolicy.Daily, (string?)null), (closedDaily.ClosedFrequency, closedDaily.ClosedCycleMode));
    }

    // PTT AVM cannot be read: the server refuses a sub-daily schedule there (and FULL hourly anywhere) in plain Turkish; a row
    // stored by hand still runs its deep slot and starts no hourly cycle, saying why.
    [PostgreSqlFact]
    public async Task SubDaily_RefusedOnPttAvm_AndWithFull_ServerSide()
    {
        var ptt = await SeedAsync("PTTAVM");
        await using (var db = fixture.CreateContext())
        {
            var refused = await Service(db, platform: "PTTAVM").SetScheduleAsync(ptt.Run.Tenant.Id, null, ptt.Run.Connection.Id, new(FullStockReconcilePolicy.Hourly, 0, 1, 0, FullStockReconcileModes.Shadow), CancellationToken.None);
            Assert.False(refused.Succeeded);
            Assert.Equal((422, FullStockReconcilePolicy.SubDailyPttAvmRefused), (refused.Error!.Status, refused.Error.Message));
            Assert.True((await Service(db, platform: "PTTAVM").SetScheduleAsync(ptt.Run.Tenant.Id, null, ptt.Run.Connection.Id, new(FullStockReconcilePolicy.Daily, 2, 1, 10, FullStockReconcileModes.Shadow), CancellationToken.None)).Succeeded);
        }
        var trendyol = await SeedAsync();
        await using (var db = fixture.CreateContext())
        {
            // The hourly cycles never run FULL; the deep run may (its Mode is kept as it is).
            var full = await Service(db).SetScheduleAsync(trendyol.Run.Tenant.Id, null, trendyol.Run.Connection.Id, new(FullStockReconcilePolicy.Hourly, 0, 1, 5, null, FullStockReconcileModes.Full), CancellationToken.None);
            Assert.Equal((422, FullStockReconcilePolicy.SubDailyFullRefused), (full.Error!.Status, full.Error.Message));
            var unknown = await Service(db).SetScheduleAsync(trendyol.Run.Tenant.Id, null, trendyol.Run.Connection.Id, new("EVERY_3_HOURS", 0, 1, 5, FullStockReconcileModes.Diff), CancellationToken.None);
            Assert.Equal(FullStockReconcilePolicy.FrequencyRefused, unknown.Error!.Message);
            // First set sub-daily without a cycle method: SHADOW (never DIFF by default); the deep run's FULL stays.
            var first = await Service(db).SetScheduleAsync(trendyol.Run.Tenant.Id, null, trendyol.Run.Connection.Id, new(FullStockReconcilePolicy.Hourly, 0, 1, 5), CancellationToken.None);
            Assert.True(first.Succeeded, first.Error?.Message);
            Assert.Equal((FullStockReconcileModes.Full, FullStockReconcileModes.Shadow), (first.Value!.Mode, first.Value.CycleMode));
        }
        await using (var db = fixture.CreateContext())
        {
            var saved = await Service(db).SetScheduleAsync(trendyol.Run.Tenant.Id, null, trendyol.Run.Connection.Id, new(FullStockReconcilePolicy.Every2Hours, 0, 1, 5, FullStockReconcileModes.Diff, FullStockReconcileModes.Diff), CancellationToken.None);
            Assert.True(saved.Succeeded, saved.Error?.Message);
            Assert.Equal((FullStockReconcilePolicy.Every2Hours, FullStockReconcileModes.Diff, FullStockReconcileModes.Diff), (saved.Value!.Frequency, saved.Value.Mode, saved.Value.CycleMode));
        }
        await using (var db = fixture.CreateContext())
        {
            // Back to DAILY: no cycle method; both changes are audited like the method change.
            var daily = await Service(db).SetScheduleAsync(trendyol.Run.Tenant.Id, null, trendyol.Run.Connection.Id, new(FullStockReconcilePolicy.Daily, 1, 1, 10), CancellationToken.None);
            Assert.Equal((FullStockReconcileModes.Diff, (string?)null), (daily.Value!.Mode, daily.Value.CycleMode));
            var audits = await db.AuditLogs.AsNoTracking().Where(x => x.TenantId == trendyol.Run.Tenant.Id && x.TargetId == trendyol.Run.Connection.Id.ToString("D")).Select(x => x.Reason).ToListAsync();
            Assert.Contains(audits, reason => reason!.Contains("Saatlik Tur Yöntemi: yok → Gölge (yalnız ölç).", StringComparison.Ordinal));
            Assert.Contains(audits, reason => reason!.Contains("Saatlik Tur Yöntemi: Gölge (yalnız ölç) → Yalnız Farkı Gönder.", StringComparison.Ordinal));
            Assert.Contains(audits, reason => reason!.Contains("Saatlik Tur Yöntemi: Yalnız Farkı Gönder → yok.", StringComparison.Ordinal));
        }

        var stored = await SeedAsync("PTTAVM");
        await AddScheduleAsync(stored, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Shadow);
        Assert.Null(await CycleAsync(stored));
        await using (var db = fixture.CreateContext())
            Assert.Equal(FullStockReconcilePolicy.SubDailyPttAvmRefused, (await db.FullStockReconcileSchedules.AsNoTracking().SingleAsync(x => x.TenantId == stored.Run.Tenant.Id)).LastSkipReason);
    }
}
