using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Nightly "read, compare, send the differences, prove" (plan of 2 Dec 2026, phases A2 and A3): the phases of a SHADOW or DIFF
// run. The marketplace read (a Pazaryeri Karşılaştırması) is written into the comparison as its job would leave it; the
// sends go through the scripted marketplace. All codes and quantities are made up.
public sealed partial class FullStockReconcilePostgreSqlTests
{
    // A read of one variant: the panel's stock and the marketplace's (null: not in the answer); prices 500 / list 600 on the
    // panel, the marketplace's sale price as given.
    // SaleNote: the sale price read as unknown with that note, both values kept (n11's discounted price, MarketplaceComparisonCells.MarkDiscountShown).
    private sealed record ReadLine(string Key, decimal PanelStock, decimal? MarketStock, decimal? MarketSale = 500m, decimal PanelSale = 500m, string? StockNote = null, string? SaleNote = null, decimal? MarketList = null);

    private static readonly JsonSerializerOptions CellJson = new(JsonSerializerDefaults.Web);

    private async Task<Guid> StartModeAsync(Seed seed, string mode)
    {
        await using var db = fixture.CreateContext();
        var started = await Service(db).StartAsync(seed.Run.Tenant.Id, null, new([seed.Run.Connection.Id], mode), $"k-{Guid.NewGuid():N}", "test", CancellationToken.None);
        Assert.True(started.Succeeded, started.Error?.Message);
        return Assert.Single(started.Value!.Runs).Id;
    }

    // The comparison the run opened, closed as its job would close it. sameAside: its "same" results kept beside the rows, as
    // an hourly check's read keeps them (MarketplaceComparisonSameLedger), never as rows.
    private async Task CompleteComparisonAsync(Seed seed, Guid comparisonId, IEnumerable<ReadLine> lines, string status = MarketplaceComparisonStatuses.Completed, string? error = null, bool sameAside = false)
    {
        await using var db = fixture.CreateContext();
        var comparison = await db.MarketplaceComparisonRuns.SingleAsync(x => x.Id == comparisonId);
        var count = 0;
        var kept = new List<MarketplaceHub.Infrastructure.Persistence.MarketplaceComparisonSameLedger.Entry>();
        foreach (var line in lines)
        {
            count++;
            string Outcome(decimal panel, decimal? market) => market is null ? MarketplaceComparisonOutcomes.Unreadable : panel == market ? MarketplaceComparisonOutcomes.Same : MarketplaceComparisonOutcomes.Different;
            string? Text(decimal? value) => value?.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var cells = new List<MarketplaceComparisonCell>
            {
                new(MarketplaceComparisonFields.Stock, Outcome(line.PanelStock, line.MarketStock), Text(line.PanelStock), Text(line.MarketStock), line.MarketStock is null ? line.StockNote ?? MarketplaceComparisonNotes.NoStockInAnswer : null),
                new(MarketplaceComparisonFields.SalePrice, line.SaleNote is null ? Outcome(line.PanelSale, line.MarketSale) : MarketplaceComparisonOutcomes.Unreadable, Text(line.PanelSale), Text(line.MarketSale),
                    line.SaleNote ?? (line.MarketSale is null ? MarketplaceComparisonNotes.NoMarketplaceValue : null))
            };
            if (line.MarketList is { } list) cells.Add(new(MarketplaceComparisonFields.ListPrice, Outcome(600m, list), Text(600m), Text(list), null));
            var differing = cells.Where(cell => cell.Outcome == MarketplaceComparisonOutcomes.Different).Select(cell => cell.Field).ToList();
            if (sameAside && MarketplaceHub.Infrastructure.Persistence.MarketplaceComparisonCells.RowOutcome(cells) == MarketplaceComparisonOutcomes.Same)
            {
                kept.Add(new(seed.Variants[line.Key], 3, line.Key, Text(line.MarketStock), cells));
                continue;
            }
            db.MarketplaceComparisonRows.Add(new MarketplaceComparisonRow
            {
                Id = Guid.CreateVersion7(),
                TenantId = seed.Run.Tenant.Id,
                RunId = comparisonId,
                Outcome = MarketplaceHub.Infrastructure.Persistence.MarketplaceComparisonCells.RowOutcome(cells),
                Field = MarketplaceComparisonFields.Stock,
                VariantId = seed.Variants[line.Key],
                Sku = line.Key,
                Cells = JsonSerializer.Serialize(cells, CellJson),
                DifferingFields = differing.Count == 0 ? null : $",{string.Join(',', differing)},"
            });
        }
        MarketplaceHub.Infrastructure.Persistence.MarketplaceComparisonSameLedger.AddRead(db, seed.Run.Tenant.Id, comparisonId, kept, Start);
        comparison.Status = status;
        comparison.Error = error;
        comparison.ListingsRead = count;
        comparison.StartedAt = Start;
        comparison.CompletedAt = Start.AddMinutes(2);
        comparison.Version++;
        await db.SaveChangesAsync();
    }

    private async Task<List<FullStockReconcileLine>> LinesAsync(Guid runId)
    {
        await using var db = fixture.CreateContext();
        return await db.FullStockReconcileLines.AsNoTracking().Where(x => x.RunId == runId).ToListAsync();
    }

    private async Task<PriceInventoryJobPayload> PendingBatchAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        var batch = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync && x.Status == JobStatus.Pending).SingleAsync();
        return JsonSerializer.Deserialize<PriceInventoryJobPayload>(batch.PayloadJson)!;
    }

    private async Task PriceKnownAsync(Seed seed, params string[] keys)
    {
        await using var db = fixture.CreateContext();
        foreach (var key in keys)
        {
            var barcode = await db.ProductVariants.Where(x => x.Id == seed.Variants[key]).Select(x => x.Barcode).SingleAsync();
            await db.ChannelOffers.Where(x => x.TenantId == seed.Run.Tenant.Id && x.VariantId == seed.Variants[key])
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastSentCode, barcode).SetProperty(x => x.LastSentSalePrice, 500m).SetProperty(x => x.LastSentListPrice, 600m));
        }
    }

    private static readonly ReadLine[] ReadWithAmDifferent = [new("A-S", 0, 0), new("A-M", 5, 7), new("B-S", 3, 3)];
    private static readonly ReadLine[] ProofAllClosed = [new("A-S", 0, 0), new("A-M", 5, 5), new("B-S", 3, 3)];

    // A2: SHADOW reads first, counts what DIFF would send and writes its lines, sends the full plan exactly as a FULL run does
    // (the same request byte for byte), proves after the delay and reports the proof (A-M closed; nothing outside the set).
    [PostgreSqlFact]
    public async Task Shadow_ReadsFirst_SendsTheFullPlanByteForByte_ThenProves()
    {
        var shadow = await SeedAsync();
        var full = await SeedAsync();
        var script = new Scripted();
        var port = script.Port("TRENDYOL");
        var runId = await StartModeAsync(shadow, FullStockReconcileModes.Shadow);
        var started = await RunRowAsync(runId);
        Assert.Equal((FullStockReconcileModes.Shadow, FullStockReconcilePhases.Read, "[]"), (started.Mode, started.Phase, started.PlannedJson));

        Assert.Equal("FULL_STOCK_NIGHTLY_READ_STARTED", (await RunNextAsync(shadow, port, MarketplaceJobTypes.StockReconciliation, "read"))!.ErrorCode);
        var reading = await RunRowAsync(runId);
        await using (var db = fixture.CreateContext())
        {
            var comparison = await db.MarketplaceComparisonRuns.AsNoTracking().SingleAsync(x => x.Id == reading.ReadComparisonRunId);
            Assert.Equal((MarketplaceComparisonPurposes.NightlyRead, runId, "STOCK,SALE_PRICE,LIST_PRICE"), (comparison.Purpose, comparison.ReconcileRunId, comparison.Fields));
            Assert.True(await db.IntegrationJobs.AnyAsync(x => x.Id == comparison.JobId && x.JobType == MarketplaceJobTypes.MarketplaceComparison));
        }
        // Still reading: the round waits.
        Assert.Equal("FULL_STOCK_NIGHTLY_READING", (await RunNextAsync(shadow, port, MarketplaceJobTypes.StockReconciliation, "reading"))!.ErrorCode);
        await CompleteComparisonAsync(shadow, reading.ReadComparisonRunId!.Value, ReadWithAmDifferent);
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(shadow, port, MarketplaceJobTypes.StockReconciliation, "plan"))!.ErrorCode);
        var planned = await RunRowAsync(runId);
        Assert.Equal((FullStockReconcilePhases.Send, 3, 3, 2, 1, 1, 0, 1), (planned.Phase, planned.PlannedCount, planned.ListingsRead, planned.SameCount, planned.DiffCount, planned.DiffStockCount, planned.DiffPriceCount, planned.WouldSendCount));
        var line = Assert.Single(await LinesAsync(runId));
        Assert.Equal((shadow.Variants["A-M"], NightlyReadKinds.Different, ",STOCK,", 5m, 7m), (line.VariantId, line.ReadOutcome, line.DiffFields, line.PanelStockAtRead, line.MarketStockAtRead));

        // The same data started FULL: the batch is the same request.
        await StartModeAsync(full, FullStockReconcileModes.Full);
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(full, port, MarketplaceJobTypes.StockReconciliation, "full"))!.ErrorCode);
        var shadowBatch = await PendingBatchAsync(shadow);
        var fullBatch = await PendingBatchAsync(full);
        Assert.Equal(fullBatch.PayloadJson, shadowBatch.PayloadJson);
        Assert.Equal(fullBatch.PayloadHash, shadowBatch.PayloadHash);
        Assert.Equal((fullBatch.HoldPrice, fullBatch.ResendPrice, fullBatch.GuardPrices, fullBatch.ResendFulfilledPrice, fullBatch.ResendRideAlong, fullBatch.Trigger), (shadowBatch.HoldPrice, shadowBatch.ResendPrice, shadowBatch.GuardPrices, shadowBatch.ResendFulfilledPrice, shadowBatch.ResendRideAlong, shadowBatch.Trigger));
        Assert.Equal(fullBatch.Lines.Select(x => (x.Barcode, x.Quantity, x.SalePrice, x.ListPrice, x.PriceOmitted, x.QuantityOmitted)), shadowBatch.Lines.Select(x => (x.Barcode, x.Quantity, x.SalePrice, x.ListPrice, x.PriceOmitted, x.QuantityOmitted)));
        Assert.Equal(3, shadowBatch.ResendVariantIds!.Count);

        Assert.Equal(JobCompletionKind.Succeeded, (await RunNextAsync(shadow, port, MarketplaceJobTypes.PriceInventorySync, "batch"))!.Kind);
        Assert.Equal("FULL_STOCK_NIGHTLY_SENT", (await RunNextAsync(shadow, port, MarketplaceJobTypes.StockReconciliation, "sent"))!.ErrorCode);
        var waiting = await RunRowAsync(runId);
        Assert.Equal((FullStockReconcilePolicy.Running, FullStockReconcilePhases.VerifyWait), (waiting.Status, waiting.Phase));
        Assert.NotNull(waiting.VerifyDueAt);
        // Before its time the proof waits.
        Assert.Equal("FULL_STOCK_NIGHTLY_VERIFY_WAITING", (await RunNextAsync(shadow, port, MarketplaceJobTypes.StockReconciliation, "early"))!.ErrorCode);
        shadow.Run.Clock.Advance(TimeSpan.FromMinutes(16));
        Assert.Equal("FULL_STOCK_NIGHTLY_VERIFY_STARTED", (await RunNextAsync(shadow, port, MarketplaceJobTypes.StockReconciliation, "verify"))!.ErrorCode);
        var proving = await RunRowAsync(runId);
        Assert.Equal((FullStockReconcilePhases.Verify, 1), (proving.Phase, proving.VerifyAttempts));
        await using (var db = fixture.CreateContext())
            Assert.Equal(MarketplaceComparisonPurposes.NightlyVerify, (await db.MarketplaceComparisonRuns.AsNoTracking().SingleAsync(x => x.Id == proving.VerifyComparisonRunId)).Purpose);
        await CompleteComparisonAsync(shadow, proving.VerifyComparisonRunId!.Value, ProofAllClosed);
        Assert.Equal("FULL_STOCK_RECONCILE_COMPLETED", (await RunNextAsync(shadow, port, MarketplaceJobTypes.StockReconciliation, "proved"))!.ErrorCode);
        var done = await RunRowAsync(runId);
        Assert.Equal((FullStockReconcilePolicy.Completed, FullStockReconcilePhases.Done, 3, 1, 0, 0, 0), (done.Status, done.Phase, done.SentCount, done.ClosedCount, done.OpenDiffCount, done.HeldPriceDiffCount, done.NotProvenCount));
        Assert.Equal(0, FullStockReconcileNightly.Tally(done.OutcomeJson)[NightlyReconcileOutcomes.MissedByDiffKey]);
        line = Assert.Single(await LinesAsync(runId));
        Assert.Equal((NightlyReconcileOutcomes.Closed, PriceStockSendResults.Applied, 5m, 5m, 1), (line.Outcome, line.SendResult, line.SentQuantity, line.VerifyStock, line.VerifyAttempt));
        // The overview shows the run's nightly figures and the gate (one night: not ready).
        await using (var db = fixture.CreateContext())
        {
            var view = Assert.Single((await Service(db).OverviewAsync(shadow.Run.Tenant.Id, shadow.Run.Connection.Id, CancellationToken.None)).Value!);
            Assert.Equal((FullStockReconcileModes.Shadow, 1, 0), (view.Run!.Mode, view.Run.Nightly!.Closed, view.Run.Nightly.MissedByDiff));
            Assert.False(view.Gate!.Ready);
            // A run started by hand is not a night of the schedule: the gate counts none (phase A4).
            Assert.Equal(0, view.Gate.Nights);
        }
    }

    // A3's figure on rows the comparison really writes: A-M's stock could not be read in a way the send can change (several
    // stock locations), so DIFF would leave it out; the full send went and the proof reads the panel's 5: one line DIFF
    // would have missed. A-S, read the same, cannot count; B-S was different (in the set) and closed.
    [PostgreSqlFact]
    public async Task Shadow_CountsWhatTheFullSendChangedOutsideTheDifferenceSet()
    {
        var seed = await SeedAsync();
        var port = new Scripted().Port("TRENDYOL");
        var runId = await StartModeAsync(seed, FullStockReconcileModes.Shadow);
        await using (var scheduled = fixture.CreateContext())
            await scheduled.FullStockReconcileRuns.Where(x => x.Id == runId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Trigger, FullStockReconcilePolicy.ScheduledTrigger));
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "read");
        await CompleteComparisonAsync(seed, (await RunRowAsync(runId)).ReadComparisonRunId!.Value, [new("A-S", 0, 0), new("A-M", 5, null, StockNote: MarketplaceComparisonNotes.MultiLocation), new("B-S", 3, 4)]);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "plan");
        var planned = await RunRowAsync(runId);
        Assert.Equal((1, 1, 1), (planned.DiffCount, planned.UnreadableNotSendableCount, planned.WouldSendCount));
        await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "batch");
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "sent");
        seed.Run.Clock.Advance(TimeSpan.FromMinutes(16));
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "verify");
        await CompleteComparisonAsync(seed, (await RunRowAsync(runId)).VerifyComparisonRunId!.Value, ProofAllClosed);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "proved");
        var done = await RunRowAsync(runId);
        var tally = FullStockReconcileNightly.Tally(done.OutcomeJson);
        Assert.Equal((1, 1), (tally[NightlyReconcileOutcomes.MissedByDiffKey], tally[NightlyReconcileOutcomes.OutsideDiffKey]));
        Assert.Equal(1, done.ClosedCount);
        await using var db = fixture.CreateContext();
        var view = Assert.Single((await Service(db).OverviewAsync(seed.Run.Tenant.Id, seed.Run.Connection.Id, CancellationToken.None)).Value!);
        Assert.Equal((1, 1), (view.Run!.Nightly!.MissedByDiff, view.Run.Nightly.OutsideDiff));
        Assert.Contains(view.Gate!.Reasons, reason => reason.Contains("göndermeyeceği 1 satırı", StringComparison.Ordinal));
    }

    // "Pazaryerinde Yok" for the first time: FULL sends its stock, so DIFF sends it too; it counts with the unknowns.
    [PostgreSqlFact]
    public async Task Diff_SendsAnOfferTheReadDidNotList()
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        var port = new Scripted().Port("TRENDYOL");
        var runId = await StartModeAsync(seed, FullStockReconcileModes.Diff);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "read");
        var readId = (await RunRowAsync(runId)).ReadComparisonRunId!.Value;
        await CompleteComparisonAsync(seed, readId, [new("A-S", 0, 0), new("A-M", 5, 5)]);
        await using (var db = fixture.CreateContext())
        {
            db.MarketplaceComparisonRows.Add(new MarketplaceComparisonRow { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, RunId = readId, Outcome = MarketplaceComparisonOutcomes.Missing, VariantId = seed.Variants["B-S"], Note = MarketplaceComparisonNotes.NotListed });
            await db.SaveChangesAsync();
        }
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "plan"))!.ErrorCode);
        Assert.Equal(seed.Variants["B-S"], Assert.Single((await PendingBatchAsync(seed)).Lines).VariantId);
        var run = await RunRowAsync(runId);
        Assert.Equal((1, 0), (run.UnreadableSentCount, run.DiffCount));
        Assert.Equal(NightlyReadKinds.MissingFirst, Assert.Single(await LinesAsync(runId)).ReadOutcome);
    }

    // Follow-up of the week's reviews (8 Dec 2026): two turns of one deep run in READ whose read failed (the first turn's lease
    // ran out; its retry loaded the run before the first one's fallback was saved). The first falls back to the full plan; the
    // late turn finds the run claimed, as the plan's own claim does, and touches nothing: no second plan, no issue or notice of
    // its own, no batch. Before, it wrote what it wrote outside the save and then failed on the run's concurrency token.
    [PostgreSqlFact]
    public async Task ReadThatCannotBeUsed_ALateSecondTurnOfTheSameRead_FallsBackNothing()
    {
        var seed = await SeedAsync();
        var port = new Scripted().Port("TRENDYOL");
        var runId = await StartModeAsync(seed, FullStockReconcileModes.Diff);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "read");
        var readId = (await RunRowAsync(runId)).ReadComparisonRunId!.Value;
        await CompleteComparisonAsync(seed, readId, [], MarketplaceComparisonStatuses.Failed, "Pazaryeri okuması reddedildi: yetki");
        // The late turn loads the run while it still reads.
        await using var late = fixture.CreateContext();
        var stale = await late.FullStockReconcileRuns.SingleAsync(x => x.Id == runId);
        var connection = await late.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == seed.Run.Connection.Id);
        Assert.Equal(FullStockReconcilePhases.Read, stale.Phase);
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "fallback"))!.ErrorCode);
        async Task<(long Version, string? Phase, int Cursor, string? Planned, string? Reason, int Jobs, int Issues, int Notices)> StateAsync()
        {
            var row = await RunRowAsync(runId);
            await using var db = fixture.CreateContext();
            var tenant = seed.Run.Tenant.Id;
            return (row.Version, row.Phase, row.Cursor, row.PlannedJson, row.FallbackReason,
                await db.IntegrationJobs.CountAsync(x => x.TenantId == tenant), await db.OperationalIssues.CountAsync(x => x.TenantId == tenant), await db.PanelNotifications.CountAsync(x => x.TenantId == tenant));
        }
        var before = await StateAsync();
        Assert.Equal(FullStockReconcilePhases.Send, before.Phase);
        Assert.NotNull(before.Reason);

        var result = await FullStockReconcileNightly.RoundAsync(late, SweepConfiguration(), stale, connection, seed.Run.Clock.GetUtcNow(), "late", null, CancellationToken.None);
        Assert.Equal(FullStockReconcileNightly.PlanTakenCode, result!.ErrorCode);
        Assert.Equal(before, await StateAsync());
    }

    // A2: a read that failed, matched too little, or is still running at its deadline makes the run send in full (as FULL),
    // with the reason, and it completes without a proof.
    [PostgreSqlTheory]
    [InlineData("FAILED")]
    [InlineData("LOW_MATCH")]
    [InlineData("DEADLINE")]
    public async Task ReadThatCannotBeUsed_FallsBackToTheFullPlan(string how)
    {
        var seed = await SeedAsync();
        var port = new Scripted().Port("TRENDYOL");
        var runId = await StartModeAsync(seed, FullStockReconcileModes.Diff);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "read");
        var readId = (await RunRowAsync(runId)).ReadComparisonRunId!.Value;
        if (how == "FAILED") await CompleteComparisonAsync(seed, readId, [], MarketplaceComparisonStatuses.Failed, "Pazaryeri okuması reddedildi: yetki");
        else if (how == "LOW_MATCH") await CompleteComparisonAsync(seed, readId, ReadWithAmDifferent, error: MarketplaceComparisonPolicy.LowMatchWarning(1, 100));
        else seed.Run.Clock.Advance(TimeSpan.FromMinutes(61));
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "fallback"))!.ErrorCode);
        var run = await RunRowAsync(runId);
        Assert.NotNull(run.FallbackReason);
        Assert.Equal((FullStockReconcilePhases.Send, 3), (run.Phase, run.PlannedCount));
        var batch = await PendingBatchAsync(seed);
        Assert.Equal(3, batch.Lines.Count);
        // A DIFF run that fell back keeps the nightly price rule (first-ever prices held, prices checked at send time).
        Assert.True(batch.GuardPrices);
        Assert.False(batch.ResendFulfilledPrice);
        if (how == "DEADLINE")
            await using (var db = fixture.CreateContext())
                Assert.True((await db.MarketplaceComparisonRuns.AsNoTracking().SingleAsync(x => x.Id == readId)).Status is MarketplaceComparisonStatuses.Cancelled || (await db.MarketplaceComparisonRuns.AsNoTracking().SingleAsync(x => x.Id == readId)).CancelRequested);
        await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "batch");
        Assert.Equal("FULL_STOCK_RECONCILE_COMPLETED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "end"))!.ErrorCode);
        run = await RunRowAsync(runId);
        Assert.Equal((FullStockReconcilePolicy.Completed, FullStockReconcilePhases.Done, (Guid?)null), (run.Status, run.Phase, run.VerifyComparisonRunId));
        Assert.Empty(await LinesAsync(runId));
    }

    // A3: DIFF sends only the difference set's units (A-M), by the normal plan and composer, with the nightly price rules;
    // the proof closes it.
    [PostgreSqlFact]
    public async Task Diff_SendsOnlyTheDifferenceSet_AndProvesIt()
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        var script = new Scripted();
        var port = script.Port("TRENDYOL");
        var runId = await StartModeAsync(seed, FullStockReconcileModes.Diff);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "read");
        await CompleteComparisonAsync(seed, (await RunRowAsync(runId)).ReadComparisonRunId!.Value, ReadWithAmDifferent);
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "plan"))!.ErrorCode);
        var batch = await PendingBatchAsync(seed);
        Assert.Equal(seed.Variants["A-M"], Assert.Single(batch.Lines).VariantId);
        Assert.Equal([seed.Variants["A-M"]], batch.ResendVariantIds);
        // A DIFF run started by hand keeps the nightly price rule (the owner never saw its plan): checked at send time.
        Assert.True(batch.GuardPrices);
        var run = await RunRowAsync(runId);
        Assert.Equal((1, 1, 1), (run.PlannedCount, run.UnitCount, run.WouldSendCount));
        await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "batch");
        Assert.Equal("FULL_STOCK_NIGHTLY_SENT", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "sent"))!.ErrorCode);
        seed.Run.Clock.Advance(TimeSpan.FromMinutes(16));
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "verify");
        await CompleteComparisonAsync(seed, (await RunRowAsync(runId)).VerifyComparisonRunId!.Value, ProofAllClosed);
        Assert.Equal("FULL_STOCK_RECONCILE_COMPLETED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "proved"))!.ErrorCode);
        run = await RunRowAsync(runId);
        Assert.Equal((FullStockReconcilePolicy.Completed, 1, 1), (run.Status, run.SentCount, run.ClosedCount));
        Assert.Single(script.Pushes);
        await using var check = fixture.CreateContext();
        Assert.Equal([seed.Variants["A-M"]], await check.PriceStockSendLogs.AsNoTracking().Where(x => x.TenantId == seed.Run.Tenant.Id).Select(x => x.VariantId).ToListAsync());
    }

    // §1.1: a DIFF read that finds nothing to send sends nothing; the read is the proof.
    [PostgreSqlFact]
    public async Task Diff_WithNothingDifferent_SendsNothing_AndCompletes()
    {
        var seed = await SeedAsync();
        var port = new Scripted().Port("TRENDYOL");
        var runId = await StartModeAsync(seed, FullStockReconcileModes.Diff);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "read");
        await CompleteComparisonAsync(seed, (await RunRowAsync(runId)).ReadComparisonRunId!.Value, ProofAllClosed);
        Assert.Equal("FULL_STOCK_RECONCILE_COMPLETED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "plan"))!.ErrorCode);
        var run = await RunRowAsync(runId);
        Assert.Equal((FullStockReconcilePolicy.Completed, FullStockReconcilePhases.Done, 0, 3, 0), (run.Status, run.Phase, run.PlannedCount, run.SameCount, run.WouldSendCount));
        await using var check = fixture.CreateContext();
        Assert.False(await check.IntegrationJobs.AnyAsync(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync));
    }

    // A line not reflected at the first proof waits for a second one 30 minutes later; still off then, it is "not reflected".
    [PostgreSqlFact]
    public async Task Proof_ASecondReadForWhatIsNotYetReflected_ThenNotReflected()
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        var port = new Scripted().Port("TRENDYOL");
        var runId = await StartModeAsync(seed, FullStockReconcileModes.Diff);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "read");
        await CompleteComparisonAsync(seed, (await RunRowAsync(runId)).ReadComparisonRunId!.Value, ReadWithAmDifferent);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "plan");
        await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "batch");
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "sent");
        seed.Run.Clock.Advance(TimeSpan.FromMinutes(16));
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "verify-1");
        await CompleteComparisonAsync(seed, (await RunRowAsync(runId)).VerifyComparisonRunId!.Value, ReadWithAmDifferent);
        Assert.Equal("FULL_STOCK_NIGHTLY_VERIFY_AGAIN", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "proved-1"))!.ErrorCode);
        Assert.Equal(FullStockReconcilePhases.VerifyWait, (await RunRowAsync(runId)).Phase);
        seed.Run.Clock.Advance(TimeSpan.FromMinutes(31));
        Assert.Equal("FULL_STOCK_NIGHTLY_VERIFY_STARTED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "verify-2"))!.ErrorCode);
        var second = await RunRowAsync(runId);
        Assert.Equal(2, second.VerifyAttempts);
        await CompleteComparisonAsync(seed, second.VerifyComparisonRunId!.Value, ReadWithAmDifferent);
        Assert.Equal("FULL_STOCK_RECONCILE_COMPLETED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "proved-2"))!.ErrorCode);
        var line = Assert.Single(await LinesAsync(runId));
        Assert.Equal((NightlyReconcileOutcomes.NotReflected, 2, 7m), (line.Outcome, line.VerifyAttempt, line.VerifyStock));
        Assert.Equal(1, (await RunRowAsync(runId)).OpenDiffCount);
    }

    // Plan §1.2: Durdur in READ stops the read and Devam Et reads again; Durdur while waiting for the proof only pauses and
    // Devam Et goes back to it; Çalışmayı Bitir in the proof closes the unproven lines and completes the run.
    [PostgreSqlFact]
    public async Task StopResumeAndEnd_InEveryNightlyPhase()
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        var port = new Scripted().Port("TRENDYOL");
        var runId = await StartModeAsync(seed, FullStockReconcileModes.Diff);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "read");
        var firstRead = (await RunRowAsync(runId)).ReadComparisonRunId!.Value;
        await using (var db = fixture.CreateContext())
        {
            Assert.Equal(FullStockReconcilePolicy.Paused, (await Service(db).StopAsync(seed.Run.Tenant.Id, null, runId, "test", CancellationToken.None)).Value!.Status);
            Assert.Equal(MarketplaceComparisonStatuses.Cancelled, (await db.MarketplaceComparisonRuns.AsNoTracking().SingleAsync(x => x.Id == firstRead)).Status);
        }
        Assert.Null(await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "paused"));
        await using (var db = fixture.CreateContext())
            Assert.Equal(FullStockReconcilePolicy.Running, (await Service(db).ResumeAsync(seed.Run.Tenant.Id, null, runId, "test", CancellationToken.None)).Value!.Status);
        Assert.Null((await RunRowAsync(runId)).ReadComparisonRunId);
        Assert.Equal("FULL_STOCK_NIGHTLY_READ_STARTED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "read-again"))!.ErrorCode);
        var secondRead = (await RunRowAsync(runId)).ReadComparisonRunId!.Value;
        Assert.NotEqual(firstRead, secondRead);
        await CompleteComparisonAsync(seed, secondRead, ReadWithAmDifferent);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "plan");
        await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "batch");
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "sent");
        Assert.Equal(FullStockReconcilePhases.VerifyWait, (await RunRowAsync(runId)).Phase);
        await using (var db = fixture.CreateContext())
            Assert.Equal(FullStockReconcilePolicy.Paused, (await Service(db).StopAsync(seed.Run.Tenant.Id, null, runId, "test", CancellationToken.None)).Value!.Status);
        await using (var db = fixture.CreateContext())
            await Service(db).ResumeAsync(seed.Run.Tenant.Id, null, runId, "test", CancellationToken.None);
        seed.Run.Clock.Advance(TimeSpan.FromMinutes(16));
        Assert.Equal("FULL_STOCK_NIGHTLY_VERIFY_STARTED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "verify"))!.ErrorCode);
        var verifyId = (await RunRowAsync(runId)).VerifyComparisonRunId!.Value;
        await using (var db = fixture.CreateContext())
        {
            var ended = await Service(db).EndAsync(seed.Run.Tenant.Id, null, runId, "test", CancellationToken.None);
            Assert.Equal(FullStockReconcilePolicy.Completed, ended.Value!.Status);
            Assert.Equal(MarketplaceComparisonStatuses.Cancelled, (await db.MarketplaceComparisonRuns.AsNoTracking().SingleAsync(x => x.Id == verifyId)).Status);
        }
        var line = Assert.Single(await LinesAsync(runId));
        Assert.Equal(NightlyReconcileOutcomes.NotProvenEnded, line.Outcome);
        var run = await RunRowAsync(runId);
        Assert.Equal((FullStockReconcilePhases.Done, 1), (run.Phase, run.NotProvenCount));
        Assert.Equal(0, await OpenRoundsAsync(runId));
    }

    // Plan §1.2: the watchdog rebuilds a nightly phase from the run's stored fields: a run waiting for its proof without a
    // round gets one, which waits for VerifyDueAt; the watchdog never brings that wait forward.
    [PostgreSqlFact]
    public async Task Watchdog_RebuildsAWaitingProof_WithoutBringingItForward()
    {
        var seed = await SeedAsync();
        var port = new Scripted().Port("TRENDYOL");
        var runId = await StartModeAsync(seed, FullStockReconcileModes.Shadow);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "read");
        await CompleteComparisonAsync(seed, (await RunRowAsync(runId)).ReadComparisonRunId!.Value, ReadWithAmDifferent);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "plan");
        await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "batch");
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "sent");
        var due = (await RunRowAsync(runId)).VerifyDueAt!.Value;
        // The worker stopped: the waiting round is gone.
        await using (var db = fixture.CreateContext())
            await db.IntegrationJobs.Where(x => x.JobDedupKey.StartsWith(FullStockReconcilePolicy.RoundPrefix(runId)) && x.Status == JobStatus.Pending).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Cancelled));
        Assert.Equal(0, await OpenRoundsAsync(runId));
        await SweepAsync(Start.AddMinutes(2));
        Assert.Equal(1, await OpenRoundsAsync(runId));
        Assert.Equal("FULL_STOCK_NIGHTLY_VERIFY_WAITING", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "rebuilt"))!.ErrorCode);
        await SweepAsync(Start.AddMinutes(3));
        await using (var check = fixture.CreateContext())
        {
            var waiting = await check.IntegrationJobs.AsNoTracking().SingleAsync(x => x.JobDedupKey.StartsWith(FullStockReconcilePolicy.RoundPrefix(runId)) && x.Status == JobStatus.Pending);
            Assert.Equal(due.ToUniversalTime(), waiting.AvailableAt.ToUniversalTime());
        }
    }

    // The schedule's Mode starts a nightly run in READ (no plan yet); FULL schedules stay as they were.
    [PostgreSqlFact]
    public async Task ScheduleMode_StartsAShadowRunInRead()
    {
        var seed = await SeedAsync();
        await using (var db = fixture.CreateContext())
        {
            db.FullStockReconcileSchedules.Add(new FullStockReconcileSchedule { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, ConnectionId = seed.Run.Connection.Id, Frequency = FullStockReconcilePolicy.Daily, Hour = 11, DayOfWeek = 1, Mode = FullStockReconcileModes.Shadow, UpdatedAt = Start });
            await db.SaveChangesAsync();
        }
        await SweepAsync();
        var run = await RunRowAsync((await LatestRunIdAsync(seed)));
        Assert.Equal((FullStockReconcilePolicy.ScheduledTrigger, FullStockReconcileModes.Shadow, FullStockReconcilePhases.Read, 0), (run.Trigger, run.Mode, run.Phase, run.PlannedCount));
        Assert.Equal(1, await OpenRoundsAsync(run.Id));
        // The schedule's mode is set by the owner's save (audited); a save without a mode keeps it.
        await using (var db = fixture.CreateContext())
        {
            var saved = await Service(db).SetScheduleAsync(seed.Run.Tenant.Id, null, seed.Run.Connection.Id, new(FullStockReconcilePolicy.Daily, 11, 1, 0, FullStockReconcileModes.Diff), CancellationToken.None);
            Assert.Equal(FullStockReconcileModes.Diff, saved.Value!.Mode);
            Assert.Equal(FullStockReconcileModes.Diff, (await Service(db).SetScheduleAsync(seed.Run.Tenant.Id, null, seed.Run.Connection.Id, new(FullStockReconcilePolicy.Daily, 11, 1), CancellationToken.None)).Value!.Mode);
            Assert.Contains(await db.AuditLogs.AsNoTracking().Where(x => x.TenantId == seed.Run.Tenant.Id).Select(x => x.Reason).ToListAsync(), reason => reason!.Contains("Yöntem: Gölge (yalnız ölç) → Yalnız Farkı Gönder", StringComparison.Ordinal));
            Assert.Equal("VALIDATION_FAILED", (await Service(db).SetScheduleAsync(seed.Run.Tenant.Id, null, seed.Run.Connection.Id, new(FullStockReconcilePolicy.Daily, 11, 1, 0, "HALF"), CancellationToken.None)).Error!.Code);
        }
    }

    private async Task<Guid> LatestRunIdAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        return await db.FullStockReconcileRuns.AsNoTracking().Where(x => x.TenantId == seed.Run.Tenant.Id).OrderByDescending(x => x.CreatedAt).Select(x => x.Id).FirstAsync();
    }

    // K-1 (owner, 2 Dec 2026): a listing whose stock Hepsiburada keeps gets its price alone from a DIFF batch, never its
    // stock; a plain resend (FULL) still leaves it out.
    [PostgreSqlFact]
    public async Task HepsiburadaFulfilled_DiffBatchSendsThePriceOnly_FullLeavesItOut()
    {
        var seed = await SeedAsync("HEPSIBURADA");
        await using var db = fixture.CreateContext();
        await db.MarketplaceVariantLinks.Where(x => x.TenantId == seed.Run.Tenant.Id && x.VariantId == seed.Variants["A-M"]).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.FulfilledByMarketplace, true));
        var ids = seed.Variants.Values.ToArray();
        var plain = await new PriceInventoryComposer(db).BuildAsync(seed.Run.Tenant.Id, seed.Run.Connection.Id, new() { Automatic = true, ResendVariantIds = ids, ResendRideAlong = true, ResendPrice = true }, CancellationToken.None);
        Assert.DoesNotContain(plain.Value!.Lines, line => line.VariantId == seed.Variants["A-M"]);
        var diff = await new PriceInventoryComposer(db).BuildAsync(seed.Run.Tenant.Id, seed.Run.Connection.Id,
            new() { Automatic = true, ResendVariantIds = ids, ResendRideAlong = true, ResendPrice = true, ResendFulfilledPrice = true }, CancellationToken.None);
        var fulfilled = Assert.Single(diff.Value!.Lines, line => line.VariantId == seed.Variants["A-M"]);
        Assert.True(fulfilled.QuantityOmitted);
        Assert.False(fulfilled.PriceOmitted);
        Assert.DoesNotContain("availableStock", JsonDocument.Parse(diff.Value.PayloadJson).RootElement.GetProperty("items").EnumerateArray().Single(item => item.GetProperty("merchantSku").GetString() == fulfilled.MerchantSku).ToString(), StringComparison.Ordinal);
        // The other lines are the same as the plain resend's.
        Assert.Equal(plain.Value.Lines.Select(x => (x.VariantId, x.Quantity, x.SalePrice)), diff.Value.Lines.Where(x => x.VariantId != seed.Variants["A-M"]).Select(x => (x.VariantId, x.Quantity, x.SalePrice)));
        // A held price leaves nothing to send for such a listing.
        var held = await new PriceInventoryComposer(db).BuildAsync(seed.Run.Tenant.Id, seed.Run.Connection.Id, new() { Automatic = true, ResendVariantIds = ids, ResendRideAlong = true, ResendPrice = true, PriceHeldVariantIds = [seed.Variants["A-M"]], ResendFulfilledPrice = true }, CancellationToken.None);
        Assert.DoesNotContain(held.Value!.Lines, line => line.VariantId == seed.Variants["A-M"]);
    }

    // PTT AVM reads no stock or price per colour and size combination: DIFF is refused there (schedule and manual start), a
    // DIFF stored before the rule runs as SHADOW, and every PTT AVM run sends whole products with their price.
    [PostgreSqlFact]
    public async Task PttAvm_RefusesDiff_AndAStoredDiffRunsAsShadowWithTheFullPlan()
    {
        var seed = await SeedAsync("PTTAVM");
        // Two products with confirmed prices, so the nightly price rule holds neither of them.
        await SplitPttProductsAsync(seed);
        await ConfirmPricesAsync(seed, seed.Run.Connection.Id, new() { ["A-S"] = 500m, ["A-M"] = 500m, ["B-S"] = 500m });
        await using (var db = fixture.CreateContext())
        {
            var refused = await Service(db).SetScheduleAsync(seed.Run.Tenant.Id, null, seed.Run.Connection.Id, new(FullStockReconcilePolicy.Daily, 11, 1, 0, FullStockReconcileModes.Diff), CancellationToken.None);
            Assert.Equal(("VALIDATION_FAILED", FullStockReconcileModes.PttAvmDiffRefused), (refused.Error!.Code, refused.Error.Message));
            Assert.Equal(FullStockReconcileModes.Shadow, (await Service(db).SetScheduleAsync(seed.Run.Tenant.Id, null, seed.Run.Connection.Id, new(FullStockReconcilePolicy.Off, 11, 1, 0, FullStockReconcileModes.Shadow), CancellationToken.None)).Value!.Mode);
            var start = await Service(db).StartAsync(seed.Run.Tenant.Id, null, new([seed.Run.Connection.Id], FullStockReconcileModes.Diff), $"k-{Guid.NewGuid():N}", "test", CancellationToken.None);
            Assert.Equal("VALIDATION_FAILED", start.Error!.Code);
            Assert.False(await db.FullStockReconcileRuns.AnyAsync(x => x.TenantId == seed.Run.Tenant.Id));
            // A DIFF row written before the rule.
            await db.FullStockReconcileSchedules.Where(x => x.TenantId == seed.Run.Tenant.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Mode, FullStockReconcileModes.Diff).SetProperty(x => x.Frequency, FullStockReconcilePolicy.Daily).SetProperty(x => x.LastStartedAt, (DateTimeOffset?)null));
        }
        await SweepAsync();
        var runId = await LatestRunIdAsync(seed);
        Assert.Equal(FullStockReconcileModes.Shadow, (await RunRowAsync(runId)).Mode);
        var script = new Scripted();
        var port = script.Port("PTTAVM");
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "read");
        await CompleteComparisonAsync(seed, (await RunRowAsync(runId)).ReadComparisonRunId!.Value, ReadWithAmDifferent);
        Assert.Equal("FULL_STOCK_BATCH_QUEUED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "plan"))!.ErrorCode);
        // The full plan (every product whole) is what goes, whatever the read found different (A-M alone).
        var planned = await RunRowAsync(runId);
        Assert.Equal((3, FullStockReconcileModes.Shadow), (planned.PlannedCount, planned.Mode));
        Assert.Equal(JobCompletionKind.Succeeded, (await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "batch"))!.Kind);
        // One request with both products at their panel price: every variant of A, and B whose read was the same.
        var pushed = PttAvmPriceInventoryRules.Items(Assert.Single(script.Pushes))!.OrderBy(item => item.Barcode, StringComparer.Ordinal).ToList();
        Assert.Equal(new[] { Model, "FSR002" }.Order(StringComparer.Ordinal), pushed.Select(item => item.Barcode));
        Assert.All(pushed, item => Assert.Equal(500m, item.PriceWithVat));
        Assert.Equal([0, 5], pushed.Single(item => item.Barcode == Model).Variants!.Select(variant => variant.Quantity).Order());
        Assert.Equal([3], pushed.Single(item => item.Barcode == "FSR002").Variants!.Select(variant => variant.Quantity));
    }

    // A read whose id never reached the run (a cut, or a Durdur racing the round) is taken by the next round, never opened twice.
    [PostgreSqlFact]
    public async Task ARead_WhoseIdWasLost_IsTakenNotOpenedTwice()
    {
        var seed = await SeedAsync();
        var port = new Scripted().Port("TRENDYOL");
        var runId = await StartModeAsync(seed, FullStockReconcileModes.Diff);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "read");
        var first = (await RunRowAsync(runId)).ReadComparisonRunId!.Value;
        await using (var db = fixture.CreateContext())
            await db.FullStockReconcileRuns.Where(x => x.Id == runId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ReadComparisonRunId, (Guid?)null));
        Assert.Equal("FULL_STOCK_NIGHTLY_READ_STARTED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "again"))!.ErrorCode);
        Assert.Equal(first, (await RunRowAsync(runId)).ReadComparisonRunId);
        await using var check = fixture.CreateContext();
        Assert.Equal(1, await check.MarketplaceComparisonRuns.CountAsync(x => x.ReconcileRunId == runId));
    }

    // A DIFF run's Eksikleri Gönder keeps the prices its guard held, as a scheduled run's does.
    [PostgreSqlFact]
    public async Task Diff_SendMissing_KeepsTheHeldPrices()
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        var script = new Scripted { RefuseAll = true };
        var port = script.Port("TRENDYOL");
        var runId = await StartModeAsync(seed, FullStockReconcileModes.Diff);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "read");
        await CompleteComparisonAsync(seed, (await RunRowAsync(runId)).ReadComparisonRunId!.Value, [new("A-S", 0, 0), new("A-M", 5, 7, MarketSale: 200m), new("B-S", 3, 3)]);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "plan");
        await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "batch");
        Assert.Equal("FULL_STOCK_NIGHTLY_SENT", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "sent"))!.ErrorCode);
        await using var db = fixture.CreateContext();
        Assert.Equal(FullStockReconcilePolicy.Incomplete, (await Service(db).EndAsync(seed.Run.Tenant.Id, null, runId, "test", CancellationToken.None)).Value!.Status);
        var preview = (await Service(db).MissingPreviewAsync(seed.Run.Tenant.Id, runId, CancellationToken.None)).Value!;
        Assert.True(preview.ScheduledOrigin);
        Assert.Equal(1, preview.HeldPrices);
        var recovery = await Service(db).SendMissingAsync(seed.Run.Tenant.Id, null, runId, new(), "test", CancellationToken.None);
        Assert.Equal((FullStockReconcilePolicy.ScheduledTrigger, 1, 1), (recovery.Value!.Trigger, recovery.Value.Planned, recovery.Value.PriceHeld));
    }
}
