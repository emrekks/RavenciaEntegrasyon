using System.Text.Json;
using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// 22 Dec 2026: Trendyol's scheduled deep run paused on refusals and held the hourly checks back for 26 hours, unseen. A run
// the schedule started ends by itself after the stuck time, sends nothing of the refused batch again, and is one open
// problem until a check completes; a run the owner stopped or started waits for him. Start is 12:00 Istanbul: a schedule
// at hour 12 makes it the deep run. All codes and quantities are made up.
public sealed partial class FullStockReconcilePostgreSqlTests
{
    private static readonly string[] SixKeys = ["A-S", "A-M", "B-S", "B-M", "B-L", "B-X"];

    // Six offers, all known to the marketplace, so a refused batch has the five lines the pause rule needs.
    private async Task<Seed> SixOffersAsync()
    {
        var seed = await SeedAsync();
        await using (var db = fixture.CreateContext())
        {
            var number = 0;
            foreach (var size in new[] { "M", "L", "X" })
            {
                var code = $"{Model}-B{size}";
                var barcode = $"869799900000{++number}";
                var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, ProductId = seed.CardB, Sku = code, SkuNormalized = code, Barcode = barcode, BarcodeNormalized = barcode, ModelCode = Model, OptionSignature = $"Renk=RenkB|Beden={size}", CreatedAt = Start, UpdatedAt = Start };
                seed.Variants[$"B-{size}"] = variant.Id;
                db.ProductVariants.Add(variant);
                db.InventoryItems.Add(new InventoryItem { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 1, Available = 1, ProjectionVersion = 4 });
                db.ChannelOffers.Add(new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, ConnectionId = seed.Run.Connection.Id, VariantId = variant.Id, ListPrice = 600m, SalePrice = 500m, Currency = "TRY", VatRate = 10m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE", LastStockProjectionVersion = 4 });
                db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = seed.Run.Tenant.Id, ConnectionId = seed.Run.Connection.Id, VariantId = variant.Id, ExternalId = barcode, ExternalBarcode = barcode, ExternalSku = code, Version = 1 });
            }
            await db.SaveChangesAsync();
            await AutomaticPriceStockWrites.MarkCurrentValuesSentAsync(db, seed.Run.Tenant.Id, seed.Run.Connection.Id, "TRENDYOL", CancellationToken.None);
            await db.SaveChangesAsync();
        }
        await PriceKnownAsync(seed, SixKeys);
        return seed;
    }

    private const string SaleClosed = "Satışa kapatılan ürünlerin fiyat stoğu güncellenemez.";

    // Two decreases (one to 0), a raise and three prices, all different on the marketplace.
    private static ReadLine[] SixReads(decimal saleBs = 500) =>
    [
        new("A-S", 0, 4, List: 600), new("A-M", 5, 9, List: 600), new("B-M", 1, 0, List: 600),
        new("B-S", 3, 3, MarketSale: 450, PanelSale: saleBs, List: 600), new("B-L", 1, 1, MarketSale: 450, List: 600), new("B-X", 1, 1, MarketSale: 450, List: 600)
    ];

    private static ReadLine[] SixDecreases() =>
        [new("A-S", 0, 4, List: 600), new("A-M", 5, 9, List: 600), new("B-S", 3, 7, List: 600), new("B-M", 1, 5, List: 600), new("B-L", 1, 5, List: 600), new("B-X", 1, 5, List: 600)];

    // The schedule's deep run whose one batch is refused whole: paused by itself.
    private async Task<(Seed Seed, Scripted Script, GoldenMarketplace Port, Guid RunId)> PausedDeepRunAsync(string refusal = SaleClosed, ReadLine[]? reads = null)
    {
        var seed = await SixOffersAsync();
        var script = new Scripted { RefuseAll = true, RefusalCode = refusal };
        var port = script.Port("TRENDYOL");
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Diff, hour: 12);
        var deep = await CycleAsync(seed);
        Assert.Equal(((string?)null, FullStockReconcilePolicy.ScheduledTrigger), (deep!.Cycle, deep.Trigger));
        var read = await ReadCycleAsync(seed, port, deep.Id, reads ?? SixReads());
        await OrdersReadAsync(seed, read.AddSeconds(30));
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "plan");
        await DrainAsync(seed, port, deep.Id);
        var paused = await RunOfAsync(seed, deep.Id);
        Assert.Equal((FullStockReconcilePolicy.Paused, 6), (paused.Status, paused.RejectedCount));
        return (seed, script, port, deep.Id);
    }

    // A started cycle walked to its end (or its pause) on the given read.
    private async Task WalkAsync(Seed seed, GoldenMarketplace port, Guid runId, ReadLine[] reads, string label)
    {
        var read = await ReadCycleAsync(seed, port, runId, reads);
        await OrdersReadAsync(seed, read.AddSeconds(30));
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, label);
        await DrainAsync(seed, port, runId);
    }

    private async Task<OperationalIssue?> StallIssueAsync(Seed seed)
    {
        await using (var db = fixture.CreateContext())
            await new OperationalIssueSync(db, new FrozenClock(seed.Run.Clock.GetUtcNow())).RunAsync(CancellationToken.None);
        await using var check = fixture.CreateContext();
        var key = OperationalIssueKeys.ReconcileStalled(seed.Run.Connection.Id);
        return await check.OperationalIssues.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == seed.Run.Tenant.Id && x.DedupeKey == key);
    }

    [PostgreSqlFact]
    public async Task AScheduledRunPausedOnRefusals_EndsByItself_TheHourlyChecksGoOn_AndNothingRefusedGoesAgain()
    {
        var (seed, script, port, runId) = await PausedDeepRunAsync();
        var opened = await StallIssueAsync(seed);
        Assert.Equal((IssueStatus.Open, OperationalIssueKinds.ReconcileStalled, seed.Run.Connection.Id), (opened!.Status, opened.Kind, opened.ConnectionId));
        Assert.Equal("Stok ve fiyat kontrolü duraklatıldı: son partide gönderilen 6 satırın 6 tanesi reddedildi. Nedenine bakın; Devam Et kalanları gönderir, karar vermezseniz 2 saat sonra kendiliğinden kapanır.", opened.Summary);
        // The pause rang through the run's own notice; the problem does not ring a second time.
        Assert.Equal(opened.OpenCount, opened.NotifiedOpenCount);
        await using (var db = fixture.CreateContext())
            Assert.Equal(1, await OperationalProblems.Counted(db, seed.Run.Tenant.Id).CountAsync(x => x.Kind == OperationalIssueKinds.ReconcileStalled));

        // Within the bound the slot is skipped and the run waits for the owner.
        seed.Run.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Null(await CycleAsync(seed));
        Assert.Equal(FullStockReconcilePolicy.Paused, (await RunOfAsync(seed, runId)).Status);

        // Past it the sweep ends the run with its reason and the same pass starts the hourly check.
        seed.Run.Clock.Advance(TimeSpan.FromMinutes(65));
        var hourly = await CycleAsync(seed);
        Assert.Equal(FullStockReconcileCycles.Hourly, hourly!.Cycle);
        var ended = await RunOfAsync(seed, runId);
        Assert.Equal((FullStockReconcilePolicy.Cancelled, "Son partide gönderilen 6 satırın 6 tanesi reddedildi; 2 saat karar verilmediği için kapatıldı."), (ended.Status, ended.PauseReason));
        await using (var db = fixture.CreateContext())
            Assert.Equal("Duraklatılan stok ve fiyat kontrolü 2 saat karar verilmediği için kapatıldı; sonraki zamanlanmış kontrol kendiliğinden başlar.",
                (await db.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id && x.ClientKey == FullStockReconcilePolicy.CancelledKey(runId))).Message);
        var waiting = await StallIssueAsync(seed);
        Assert.Equal((IssueStatus.Open, opened.Id), (waiting!.Status, waiting.Id));
        Assert.StartsWith("Stok ve fiyat kontrolü yarıda kaldı: son partide gönderilen 6 satırın", waiting.Summary, StringComparison.Ordinal);

        // The hourly check finds the same differences: the refused decreases go again (an oversold order is worse than a repeated
        // refusal), the refused raise and prices are held; its end closes the problem of the check.
        await WalkAsync(seed, port, hourly.Id, SixReads(), "hourly");
        Assert.Equal((FullStockReconcilePolicy.Incomplete, 2), ((await RunOfAsync(seed, hourly.Id)).Status, (await RunOfAsync(seed, hourly.Id)).MissingCount));
        Assert.Equal(2, script.Pushes.Count);
        Assert.Equal(new[] { seed.Variants["A-S"], seed.Variants["A-M"] }.ToHashSet(), PayloadVariants((await BatchJobsAsync(seed))[^1]));
        Assert.Equal(4, (await LinesAsync(hourly.Id)).Count(line => line.Outcome == HourlyDecisions.RefusedHeld));
        Assert.Contains("4 reddedilen bekliyor", FullStockReconcileNightly.View(await RunOfAsync(seed, hourly.Id)).Line, StringComparison.Ordinal);
        var closed = await StallIssueAsync(seed);
        Assert.Equal((IssueStatus.Resolved, OperationalIssueKinds.ResolvedAuto), (closed!.Status, closed.ResolutionKind));
        // The refused lines are another problem and stay open: the refused sends themselves.
        await using (var db = fixture.CreateContext())
            Assert.Equal(1, await OperationalProblems.Counted(db, seed.Run.Tenant.Id).CountAsync(x => x.Kind == OperationalIssueKinds.JobFailed && x.ConnectionId == seed.Run.Connection.Id));

        // A price the owner changed since is not the refused one: that offer goes with the next cycle, the held ones do not.
        script.RefuseAll = false;
        await using (var db = fixture.CreateContext())
            await db.ChannelOffers.Where(x => x.VariantId == seed.Variants["B-S"]).ExecuteUpdateAsync(set => set.SetProperty(x => x.SalePrice, 480m));
        seed.Run.Clock.Advance(TimeSpan.FromHours(1));
        var next = await CycleAsync(seed);
        await WalkAsync(seed, port, next!.Id, SixReads(saleBs: 480), "next");
        Assert.Equal(new[] { seed.Variants["A-S"], seed.Variants["A-M"], seed.Variants["B-S"] }.ToHashSet(), PayloadVariants((await BatchJobsAsync(seed))[^1]));
    }

    // Trendyol refused the price alone: the next hour sends the stock without it. An answer that is not a known refusal of the
    // row holds nothing either.
    [PostgreSqlTheory]
    [InlineData("Satış fiyatı geçersiz.", true)]
    [InlineData("INTERNAL_ERROR", false)]
    public async Task WhatWasNotRefusedOutright_GoesWithTheNextHourlyCheck(string refusal, bool priceRefused)
    {
        var (seed, script, port, runId) = await PausedDeepRunAsync(refusal);
        script.RefuseAll = false;
        seed.Run.Clock.Advance(TimeSpan.FromMinutes(125));
        var hourly = await CycleAsync(seed);
        Assert.Equal(FullStockReconcilePolicy.Cancelled, (await RunOfAsync(seed, runId)).Status);
        await WalkAsync(seed, port, hourly!.Id, SixReads(), "hourly");
        Assert.DoesNotContain(await LinesAsync(hourly.Id), line => line.Outcome == HourlyDecisions.RefusedHeld);
        var lines = JsonSerializer.Deserialize<PriceInventoryJobPayload>((await BatchJobsAsync(seed))[^1].PayloadJson)!.Lines;
        Assert.Contains(lines, line => line.VariantId == seed.Variants["A-S"] && line.Quantity == 0 && !line.QuantityOmitted);
        Assert.Contains(lines, line => line.VariantId == seed.Variants["A-M"] && !line.QuantityOmitted);
        Assert.All(lines, line => Assert.Equal(priceRefused, line.PriceOmitted));
        if (!priceRefused) Assert.Contains(lines, line => line.VariantId == seed.Variants["B-L"]);
    }

    // The refusals the last send already met do not pause the next run, deep or hourly; refusals for another reason do.
    [PostgreSqlTheory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ARepeatedRefusal_DoesNotPauseAgain_ANewOneDoes(bool deep, bool same)
    {
        var (seed, script, port, runId) = await PausedDeepRunAsync(reads: SixDecreases());
        await using (var db = fixture.CreateContext())
            Assert.True((await Service(db).EndAsync(seed.Run.Tenant.Id, null, runId, "test", CancellationToken.None)).Succeeded);
        seed.Run.Clock.Advance(deep ? TimeSpan.FromHours(24) : TimeSpan.FromHours(1));
        var run = await CycleAsync(seed);
        Assert.Equal(deep ? null : FullStockReconcileCycles.Hourly, run!.Cycle);
        if (!same) script.RefusalCode = "Barkod bulunamadı.";
        script.TakenAt = seed.Run.Clock.GetUtcNow();
        await WalkAsync(seed, port, run.Id, SixDecreases(), "again");
        var walked = await RunOfAsync(seed, run.Id);
        Assert.Equal(6, walked.RejectedCount);
        Assert.Equal(same ? null : "Son partide gönderilen 6 satırın 6 tanesi reddedildi.", walked.PauseReason);
        Assert.Equal(!same, walked.Status == FullStockReconcilePolicy.Paused);
    }

    // The same refused decrease goes every hour and every night: told once, one record that stays seen and counts it. A refusal
    // for another reason rings as the first did, and undoes "Görüldü".
    [PostgreSqlFact]
    public async Task ARefusalAlreadyTold_RingsOnce_AndKeepsItsOneRecord_ANewOneRings()
    {
        var seed = await SixOffersAsync();
        var script = new Scripted { RefuseAll = true, RefusalCode = SaleClosed };
        var port = script.Port("TRENDYOL");
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Diff, hour: 12);

        // The night's check: both decreases refused for the first time. The run and its send ring.
        var (first, _) = await RefusedCycleAsync(seed, port, script);
        var opened = await RefusedSendsAsync(seed);
        Assert.Equal((1, 1, 1), (first.Cycle is null ? 1 : 0, await IncompleteBellsAsync(seed), await SendBellsAsync(seed)));
        Assert.Equal(1, opened.OccurrenceCount);
        await using (var db = fixture.CreateContext())
        {
            db.IntegrationJobAcknowledgements.Add(new IntegrationJobAcknowledgement { Id = Guid.CreateVersion7(), AcknowledgedByUserId = Guid.CreateVersion7(), JobId = opened.LastJobId!.Value, TenantId = seed.Run.Tenant.Id, AcknowledgedAt = seed.Run.Clock.GetUtcNow().ToUniversalTime() });
            await db.SaveChangesAsync();
        }
        Assert.NotNull((await RefusedSendsAsync(seed)).AcknowledgedAt);

        // Two hourly checks with the same refusal: sent again, no bell, the same record seen and counting.
        for (var hour = 1; hour <= 2; hour++)
        {
            var (repeat, at) = await RefusedCycleAsync(seed, port, script, TimeSpan.FromHours(1));
            Assert.Equal((FullStockReconcileCycles.Hourly, 2), (repeat.Cycle, repeat.MissingCount));
            Assert.Equal((1, 1), (await IncompleteBellsAsync(seed), await SendBellsAsync(seed)));
            var record = await RefusedSendsAsync(seed);
            Assert.Equal((opened.Id, 1 + hour, opened.OpenCount, true), (record.Id, record.OccurrenceCount, record.OpenCount, record.AcknowledgedAt is not null));
            Assert.True(record.LastSeenAt >= at);
        }

        // Another reason is news: the run rings and the record counts as unseen (the send's own bell is one a day, as before).
        script.RefusalCode = "Satışa kapatılmış ürün.";
        await RefusedCycleAsync(seed, port, script, TimeSpan.FromHours(1));
        Assert.Equal((2, 1), (await IncompleteBellsAsync(seed), await SendBellsAsync(seed)));
        var news = await RefusedSendsAsync(seed);
        Assert.Equal((opened.Id, opened.OpenCount + 1, true), (news.Id, news.OpenCount, news.AcknowledgedAt is null));

        // The next night with that same refusal is quiet, on a new day too; a changed value is a new refusal again.
        var (night, _) = await RefusedCycleAsync(seed, port, script, Start.AddDays(1).AddMinutes(1) - seed.Run.Clock.GetUtcNow());
        Assert.Null(night.Cycle);
        Assert.Equal((2, 1), (await IncompleteBellsAsync(seed), await SendBellsAsync(seed)));
        await using (var db = fixture.CreateContext())
            await db.InventoryItems.Where(x => x.VariantId == seed.Variants["A-M"]).ExecuteUpdateAsync(set => set.SetProperty(x => x.OnHand, 4).SetProperty(x => x.Available, 4));
        await RefusedCycleAsync(seed, port, script, TimeSpan.FromHours(1), panelAm: 4);
        Assert.Equal((3, 2), (await IncompleteBellsAsync(seed), await SendBellsAsync(seed)));
    }

    // One check whose two decreases are refused, its send ended as the queue ends it, then the bell's pass.
    private async Task<(FullStockReconcileRun Run, DateTimeOffset At)> RefusedCycleAsync(Seed seed, GoldenMarketplace port, Scripted script, TimeSpan? after = null, decimal panelAm = 5)
    {
        if (after is { } wait) seed.Run.Clock.Advance(wait);
        var at = seed.Run.Clock.GetUtcNow().ToUniversalTime();
        script.TakenAt = at;
        var started = await CycleAsync(seed);
        ReadLine[] reads =
            [new("A-S", 0, 4, List: 600), new("A-M", panelAm, 9, List: 600), new("B-S", 3, 3, List: 600), new("B-M", 1, 1, List: 600), new("B-L", 1, 1, List: 600), new("B-X", 1, 1, List: 600)];
        await WalkAsync(seed, port, started!.Id, reads, "refused");
        await ProveAsync(seed, port, started.Id, reads);
        var now = seed.Run.Clock.GetUtcNow().ToUniversalTime();
        await using var db = fixture.CreateContext();
        await db.IntegrationJobs.Where(x => x.Id == db.IntegrationJobs.Where(job => job.TenantId == seed.Run.Tenant.Id && job.JobType == MarketplaceJobTypes.PriceInventorySync).OrderByDescending(job => job.CreatedAt).First().Id)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, JobStatus.ManualReview).SetProperty(x => x.LastErrorCode, "PRICE_INVENTORY_PARTIAL_FAILURE").SetProperty(x => x.CompletedAt, now));
        await JobFailureAlerts.RaiseAsync(db, now, TimeSpan.FromHours(1), CancellationToken.None);
        var run = await RunOfAsync(seed, started.Id);
        Assert.Equal((FullStockReconcilePolicy.Incomplete, 2), (run.Status, run.RejectedCount));
        return (run, at);
    }

    // The night's run proves its sends with a second read, which shows the refused lines unchanged; an hourly cycle has ended.
    private async Task ProveAsync(Seed seed, GoldenMarketplace port, Guid runId, ReadLine[] reads)
    {
        for (var step = 0; step < 12 && (await RunRowAsync(runId)).Status == FullStockReconcilePolicy.Running; step++)
        {
            seed.Run.Clock.Advance(TimeSpan.FromMinutes(20));
            await OrdersReadAsync(seed, seed.Run.Clock.GetUtcNow());
            await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, $"proof-{step}");
            if ((await RunRowAsync(runId)).VerifyComparisonRunId is { } proof) await CompleteComparisonAsync(seed, proof, reads);
        }
    }

    // The first night paused and the owner ended it; the clock stands at the given time of the next day.
    private async Task<(Seed Seed, Scripted Script, GoldenMarketplace Port)> NextNightAsync(TimeSpan after)
    {
        var (seed, script, port, runId) = await PausedDeepRunAsync();
        await using (var db = fixture.CreateContext())
            Assert.True((await Service(db).EndAsync(seed.Run.Tenant.Id, null, runId, "test", CancellationToken.None)).Succeeded);
        seed.Run.Clock.Advance(Start.AddDays(1) + after - seed.Run.Clock.GetUtcNow());
        script.TakenAt = seed.Run.Clock.GetUtcNow();
        return (seed, script, port);
    }

    private static HashSet<Guid> VariantsOf(Seed seed, params string[] keys) => keys.Select(key => seed.Variants[key]).ToHashSet();

    // The second night (its refusals a day old) does not pause and ends "Eksik Bitti"; the hourly check after it holds the
    // refused prices and the refused raise all the same, and sends only the decreases.
    [PostgreSqlFact]
    public async Task ARefusalOfANightThatDidNotPause_IsHeldByTheNextHourlyCheckToo()
    {
        var (seed, _, port) = await NextNightAsync(TimeSpan.FromMinutes(30));
        var night = await CycleAsync(seed);
        Assert.Null(night!.Cycle);
        await WalkAsync(seed, port, night.Id, SixReads(), "night-2");
        await ProveAsync(seed, port, night.Id, SixReads());
        var ended = await RunOfAsync(seed, night.Id);
        Assert.Equal((FullStockReconcilePolicy.Incomplete, 6, (string?)null), (ended.Status, ended.RejectedCount, ended.PauseReason));
        Assert.Equal(VariantsOf(seed, SixKeys), PayloadVariants((await BatchJobsAsync(seed))[^1]));

        // The next slot: five minutes past the coming full hour.
        seed.Run.Clock.Advance(TimeSpan.FromMinutes(65 - seed.Run.Clock.GetUtcNow().Minute));
        var hourly = await CycleAsync(seed);
        Assert.Equal(FullStockReconcileCycles.Hourly, hourly!.Cycle);
        await WalkAsync(seed, port, hourly.Id, SixReads(), "hourly");
        Assert.Equal(VariantsOf(seed, "A-S", "A-M"), PayloadVariants((await BatchJobsAsync(seed))[^1]));
        Assert.Equal(VariantsOf(seed, "B-M", "B-S", "B-L", "B-X"), (await LinesAsync(hourly.Id)).Where(line => line.Outcome == HourlyDecisions.RefusedHeld).Select(line => line.VariantId).ToHashSet());
    }

    // The scheduled deep run holds the refusals of the last 24 hours as the hourly check does: a raise and a listing the
    // marketplace does not list stay; the decreases, a changed price and an offer whose stock could not be read go. A run the
    // owner started sends everything.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheScheduledDeepRun_DoesNotPlanAFreshRefusalAgain_TheOwnersRunDoes(bool ownerStarted)
    {
        var (seed, _, port) = await NextNightAsync(TimeSpan.Zero);
        var night = await CycleAsync(seed);
        Assert.Null(night!.Cycle);
        await using (var db = fixture.CreateContext())
        {
            await db.ChannelOffers.Where(x => x.VariantId == seed.Variants["B-S"]).ExecuteUpdateAsync(set => set.SetProperty(x => x.SalePrice, 480m));
            if (ownerStarted) await db.FullStockReconcileRuns.Where(x => x.Id == night.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Trigger, FullStockReconcilePolicy.ManualTrigger));
        }
        ReadLine[] reads = [.. SixReads(saleBs: 480)[..^1], new("B-X", 1, null, MarketSale: 450, List: 600)];
        var read = await ReadCycleAsync(seed, port, night.Id, reads);
        await using (var db = fixture.CreateContext())
            await db.MarketplaceComparisonRows.Where(x => x.TenantId == seed.Run.Tenant.Id && x.RunId == db.FullStockReconcileRuns.Single(run => run.Id == night.Id).ReadComparisonRunId && x.VariantId == seed.Variants["B-L"])
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.Outcome, MarketplaceComparisonOutcomes.Missing).SetProperty(x => x.Cells, (string?)null));
        await OrdersReadAsync(seed, read.AddSeconds(30));
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "plan-2");

        var sent = PayloadVariants((await BatchJobsAsync(seed))[^1]);
        var held = (await LinesAsync(night.Id)).Where(line => line.Outcome == HourlyDecisions.RefusedHeld).Select(line => line.VariantId).ToHashSet();
        if (ownerStarted)
        {
            Assert.Equal(VariantsOf(seed, SixKeys), sent);
            Assert.Empty(held);
            return;
        }
        Assert.Equal(VariantsOf(seed, "A-S", "A-M", "B-S", "B-X"), sent);
        Assert.Equal(VariantsOf(seed, "B-M", "B-L"), held);
        await DrainAsync(seed, port, night.Id);
        await ProveAsync(seed, port, night.Id, reads);
        var figures = FullStockReconcileNightly.View(await RunOfAsync(seed, night.Id));
        Assert.Equal(2, figures.RefusedHeld);
        Assert.Contains("2 reddedilen bekliyor", figures.Line, StringComparison.Ordinal);
    }

    // Every difference is a fresh refusal: the night sends nothing and completes; its held lines stay counted as not closed.
    [PostgreSqlFact]
    public async Task ANightWhoseEveryDifferenceIsHeld_SendsNothing_AndStillCountsThemOpen()
    {
        var (seed, script, port) = await NextNightAsync(TimeSpan.Zero);
        var night = await CycleAsync(seed);
        ReadLine[] reads = [new("A-S", 0, 0, List: 600), new("A-M", 5, 5, List: 600), .. SixReads()[2..]];
        await WalkAsync(seed, port, night!.Id, reads, "held");
        Assert.Single(script.Pushes);
        var run = await RunOfAsync(seed, night.Id);
        Assert.Equal((FullStockReconcilePolicy.Completed, 0, 4), (run.Status, run.PlannedCount, run.OpenDiffCount));
        var figures = FullStockReconcileNightly.View(run);
        Assert.Equal((4, 4), (figures.RefusedHeld, figures.ProblemCount));
    }

    // One run that sends its known refusals again, walked to its pause or end, in batches of the given size.
    private async Task<FullStockReconcileRun> SendsAllAsync(Seed seed, Scripted script, GoldenMarketplace port, string kind, int batchSize)
    {
        var now = seed.Run.Clock.GetUtcNow();
        script.TakenAt = now;
        Guid runId;
        if (kind.StartsWith("OWNER", StringComparison.Ordinal))
        {
            await using var db = fixture.CreateContext();
            var service = new FullStockReconcileService(db, new FrozenClock(now), HourlySweepConfiguration(null));
            var started = await service.StartAsync(seed.Run.Tenant.Id, null, new([seed.Run.Connection.Id], kind == "OWNER_FULL" ? FullStockReconcileModes.Full : FullStockReconcileModes.Diff), $"k-{Guid.NewGuid():N}", "test", CancellationToken.None);
            Assert.True(started.Succeeded, started.Error?.Message);
            runId = Assert.Single(started.Value!.Runs).Id;
        }
        else runId = (await CycleAsync(seed))!.Id;
        await using (var db = fixture.CreateContext())
            await db.FullStockReconcileRuns.Where(x => x.Id == runId).ExecuteUpdateAsync(set => set.SetProperty(x => x.BatchSize, batchSize));
        if ((await RunRowAsync(runId)).Mode != FullStockReconcileModes.Full)
        {
            var read = await ReadCycleAsync(seed, port, runId, kind == "FALLBACK" ? [] : SixReads(), kind == "FALLBACK" ? MarketplaceComparisonStatuses.Failed : MarketplaceComparisonStatuses.Completed);
            await OrdersReadAsync(seed, read.AddSeconds(30));
            await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "plan");
        }
        await DrainAsync(seed, port, runId);
        var run = await RunOfAsync(seed, runId);
        Assert.Equal(kind == "FALLBACK", run.FallbackReason is not null);
        return run;
    }

    private async Task<(Seed Seed, Scripted Script, GoldenMarketplace Port)> SendsAllSeedAsync(string kind)
    {
        var seed = await SixOffersAsync();
        var script = new Scripted { RefuseAll = true, RefusalCode = SaleClosed };
        if (!kind.StartsWith("OWNER", StringComparison.Ordinal))
            await AddScheduleAsync(seed, FullStockReconcilePolicy.Daily, kind switch { "FULL" => FullStockReconcileModes.Full, "SHADOW" => FullStockReconcileModes.Shadow, _ => FullStockReconcileModes.Diff }, hour: 12);
        return (seed, script, script.Port("TRENDYOL"));
    }

    // A run that sends its known refusals again (nothing is held from its plan) stops after the refused batch every time, as
    // before the hold, and says so.
    [PostgreSqlTheory]
    [InlineData("OWNER_FULL")]
    [InlineData("OWNER_DIFF")]
    [InlineData("FULL")]
    [InlineData("SHADOW")]
    [InlineData("FALLBACK")]
    public async Task ARunThatHoldsNoRefusal_StopsAfterTheRefusedBatch_KnownOrNot(string kind)
    {
        var (seed, script, port) = await SendsAllSeedAsync(kind);
        for (var night = 1; night <= 2; night++)
        {
            var run = await SendsAllAsync(seed, script, port, kind, batchSize: 5);
            Assert.Equal((FullStockReconcilePolicy.Paused, 5, "Son partide gönderilen 5 satırın 5 tanesi reddedildi."), (run.Status, run.RejectedCount, run.PauseReason));
            Assert.Equal((night, 6), (script.Pushes.Count, run.PlannedCount));
            var batch = (await BatchJobsAsync(seed))[^1].Id;
            await using var db = fixture.CreateContext();
            var rows = await KnownRefusals.Rows(db.PriceStockSendLogs.Where(x => x.JobId == batch)).ToListAsync();
            Assert.Equal(night == 1 ? 0 : 5, (await KnownRefusals.RepeatsAsync(db, seed.Run.Tenant.Id, rows, CancellationToken.None)).Count);
            Assert.Equal(1, await db.PanelNotifications.CountAsync(x => x.TenantId == seed.Run.Tenant.Id && x.ClientKey == FullStockReconcilePolicy.PausedKey(run.Id, run.Cursor)));
            Assert.True((await Service(db).EndAsync(seed.Run.Tenant.Id, null, run.Id, "test", CancellationToken.None)).Succeeded);
            seed.Run.Clock.Advance(Start.AddDays(night) - seed.Run.Clock.GetUtcNow());
        }
    }

    // Batches too small to pause a run: a fallback night that ends with the same refusals rings each time, its send too.
    [PostgreSqlFact]
    public async Task AFallbackNightWithKnownRefusals_RingsEachTime()
    {
        var (seed, script, port) = await SendsAllSeedAsync("FALLBACK");
        for (var night = 1; night <= 2; night++)
        {
            Assert.Equal((FullStockReconcilePolicy.Incomplete, 6), await SendsAllAsync(seed, script, port, "FALLBACK", batchSize: 4) is var run ? (run.Status, run.RejectedCount) : default);
            var now = seed.Run.Clock.GetUtcNow().ToUniversalTime();
            await using var db = fixture.CreateContext();
            var batch = (await BatchJobsAsync(seed))[^1].Id;
            await db.IntegrationJobs.Where(x => x.Id == batch).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, JobStatus.ManualReview).SetProperty(x => x.LastErrorCode, "PRICE_INVENTORY_PARTIAL_FAILURE").SetProperty(x => x.CompletedAt, now));
            await JobFailureAlerts.RaiseAsync(db, now, TimeSpan.FromHours(1), CancellationToken.None);
            Assert.Equal((night, night), (await IncompleteBellsAsync(seed), await SendBellsAsync(seed)));
            seed.Run.Clock.Advance(Start.AddDays(night) - seed.Run.Clock.GetUtcNow());
        }
    }

    // A batch of thirty known refusals and six more rows: the pause share is that of the rows not refused before (none of
    // fewer than five pauses), and one new refusal among them rings.
    [PostgreSqlTheory]
    [InlineData(0, true, true, 1)]
    [InlineData(0, false, false, 0)]
    [InlineData(3, true, false, 1)]
    [InlineData(5, true, false, 1)]
    [InlineData(6, true, false, 0)]
    public async Task KnownAndNewRefusalsInOneBatch_AreJudgedByTheNewOnes(int knownOfSix, bool refuse, bool pauses, int bells)
    {
        var seed = await SixOffersAsync();
        var script = new Scripted { RefuseAll = refuse, RefusalCode = SaleClosed };
        var port = script.Port("TRENDYOL");
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Diff, hour: 12);
        var run = await CycleAsync(seed);
        var read = await ReadCycleAsync(seed, port, run!.Id, SixDecreases());
        await OrdersReadAsync(seed, read.AddSeconds(30));
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "plan");
        seed.Run.Clock.Advance(TimeSpan.FromMinutes(1));
        await OrdersReadAsync(seed, seed.Run.Clock.GetUtcNow());
        await RunNextAsync(seed, port, MarketplaceJobTypes.PriceInventorySync, "batch");
        var jobId = Assert.Single(await BatchJobsAsync(seed)).Id;
        await using (var db = fixture.CreateContext())
        {
            var six = await db.PriceStockSendLogs.AsNoTracking().Where(x => x.TenantId == seed.Run.Tenant.Id && x.JobId == jobId).OrderBy(x => x.VariantId).ToListAsync();
            Assert.Equal(6, six.Count);
            PriceStockSendLog Row(PriceStockSendLog like, Guid job, Guid variant, TimeSpan before) => new()
            {
                Id = Guid.CreateVersion7(),
                TenantId = like.TenantId,
                ConnectionId = like.ConnectionId,
                PlatformCode = like.PlatformCode,
                JobId = job,
                VariantId = variant,
                OfferId = like.OfferId,
                Barcode = like.Barcode,
                NewQuantity = like.NewQuantity,
                NewSalePrice = like.NewSalePrice,
                NewListPrice = like.NewListPrice,
                Currency = like.Currency,
                Trigger = like.Trigger,
                Result = PriceStockSendResults.Rejected,
                ErrorCode = SaleClosed,
                CreatedAt = like.CreatedAt - before
            };
            var earlier = Guid.CreateVersion7();
            foreach (var row in six.Take(knownOfSix)) db.PriceStockSendLogs.Add(Row(row, earlier, row.VariantId, TimeSpan.FromHours(20)));
            for (var index = 0; index < 30; index++)
            {
                var variant = Guid.CreateVersion7();
                db.PriceStockSendLogs.AddRange(Row(six[0], earlier, variant, TimeSpan.FromHours(20)), Row(six[0], jobId, variant, TimeSpan.Zero));
            }
            await db.SaveChangesAsync();
        }

        seed.Run.Clock.Advance(TimeSpan.FromMinutes(1));
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "answer");
        var judged = await RunOfAsync(seed, run.Id);
        Assert.Equal((pauses, refuse ? 36 : 30), (judged.Status == FullStockReconcilePolicy.Paused, judged.RejectedCount));
        if (pauses)
        {
            Assert.Equal("Son partide gönderilen 6 satırın 6 tanesi reddedildi (yinelenen 30 ret sayılmadı).", judged.PauseReason);
            await using var check = fixture.CreateContext();
            Assert.Contains("(yinelenen 30 ret sayılmadı);", (await check.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id && x.ClientKey == FullStockReconcilePolicy.PausedKey(run.Id, judged.Cursor))).Message, StringComparison.Ordinal);
        }
        await using (var db = fixture.CreateContext())
        {
            var now = seed.Run.Clock.GetUtcNow().ToUniversalTime();
            await db.IntegrationJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, JobStatus.ManualReview).SetProperty(x => x.LastErrorCode, "PRICE_INVENTORY_PARTIAL_FAILURE").SetProperty(x => x.CompletedAt, now));
            await JobFailureAlerts.RaiseAsync(db, now, TimeSpan.FromHours(1), CancellationToken.None);
        }
        Assert.Equal(bells, await SendBellsAsync(seed));
    }

    // An hourly cycle the owner resumed that pauses again, or hangs, is ended all the same: it would hold the checks back
    // until the day's deep run.
    [PostgreSqlTheory]
    [InlineData(FullStockReconcilePolicy.Paused)]
    [InlineData(FullStockReconcilePolicy.Running)]
    public async Task AnHourlyCycleTheOwnerResumed_IsEndedAsBefore(string status)
    {
        var seed = await SixOffersAsync();
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Diff);
        var cycle = await CycleAsync(seed);
        Assert.Equal(FullStockReconcileCycles.Hourly, cycle!.Cycle);
        var paused = status == FullStockReconcilePolicy.Paused;
        await using (var db = fixture.CreateContext())
            await db.FullStockReconcileRuns.Where(x => x.Id == cycle.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, status).SetProperty(x => x.PausedSeconds, 60)
                .SetProperty(x => x.PauseReason, paused ? FullStockReconcilePolicy.RefusalPauseReason(6, 6, 0, 0) : null).SetProperty(x => x.PausedAt, paused ? Start.ToUniversalTime() : (DateTimeOffset?)null));
        if (paused) Assert.EndsWith("karar vermezseniz 2 saat sonra kendiliğinden kapanır.", (await StallIssueAsync(seed))!.Summary, StringComparison.Ordinal);
        seed.Run.Clock.Advance(TimeSpan.FromMinutes(125));
        var next = await CycleAsync(seed);
        Assert.Equal(FullStockReconcileCycles.Hourly, next!.Cycle);
        Assert.NotEqual(cycle.Id, next.Id);
        Assert.Equal(FullStockReconcilePolicy.Cancelled, (await RunOfAsync(seed, cycle.Id)).Status);
    }

    private async Task<OperationalIssue> RefusedSendsAsync(Seed seed)
    {
        await using (var db = fixture.CreateContext())
            await new OperationalIssueSync(db, new FrozenClock(seed.Run.Clock.GetUtcNow())).RunAsync(CancellationToken.None);
        await using var check = fixture.CreateContext();
        return await check.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id && (x.Kind == OperationalIssueKinds.JobPartial || x.Kind == OperationalIssueKinds.JobFailed));
    }

    private Task<int> IncompleteBellsAsync(Seed seed) => BellsAsync(seed, x => x.ClientKey.EndsWith(":incomplete"));

    private Task<int> SendBellsAsync(Seed seed) => BellsAsync(seed, x => x.ClientKey.StartsWith(JobFailureAlertPolicy.KeyPrefix) && !x.ClientKey.StartsWith(FullStockReconcilePolicy.NoticeKeyPrefix));

    private async Task<int> BellsAsync(Seed seed, System.Linq.Expressions.Expression<Func<PanelNotification, bool>> which)
    {
        await using var db = fixture.CreateContext();
        return await db.PanelNotifications.AsNoTracking().Where(x => x.TenantId == seed.Run.Tenant.Id).CountAsync(which);
    }

    // Devam Et makes a deep run the owner's: paused by itself again, it waits for him however long.
    [PostgreSqlFact]
    public async Task ARunTheOwnerResumed_IsNotEnded_WhenItPausesAgain()
    {
        var (seed, _, _, runId) = await PausedDeepRunAsync();
        await using (var db = fixture.CreateContext())
            Assert.True((await Service(db).ResumeAsync(seed.Run.Tenant.Id, null, runId, "test", CancellationToken.None)).Succeeded);
        var pausedAt = seed.Run.Clock.GetUtcNow().ToUniversalTime();
        await using (var db = fixture.CreateContext())
            await db.FullStockReconcileRuns.Where(x => x.Id == runId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, FullStockReconcilePolicy.Paused)
                .SetProperty(x => x.PauseReason, FullStockReconcilePolicy.RefusalPauseReason(6, 6, 0, 0)).SetProperty(x => x.PausedAt, pausedAt));
        seed.Run.Clock.Advance(TimeSpan.FromHours(3));
        Assert.Null(await CycleAsync(seed));
        Assert.Equal(FullStockReconcilePolicy.Paused, (await RunOfAsync(seed, runId)).Status);
        Assert.EndsWith("Çalışmayı Bitir kontrolü kapatır.", (await StallIssueAsync(seed))!.Summary, StringComparison.Ordinal);
    }

    // The sweep ended the run between the owner's read and his Devam Et: he is told it changed, nothing runs.
    [PostgreSqlFact]
    public async Task ResumingARunTheSweepJustEnded_AnswersThatItChanged()
    {
        var (seed, _, _, runId) = await PausedDeepRunAsync();
        await using var owner = fixture.CreateContext();
        await owner.FullStockReconcileRuns.SingleAsync(x => x.Id == runId);
        seed.Run.Clock.Advance(TimeSpan.FromMinutes(125));
        await CycleAsync(seed);
        var answer = await Service(owner).ResumeAsync(seed.Run.Tenant.Id, null, runId, "test", CancellationToken.None);
        Assert.Equal((false, 409, "FULL_STOCK_RECONCILE_CHANGED"), (answer.Succeeded, answer.Error!.Status, answer.Error.Code));
        Assert.Equal(FullStockReconcilePolicy.Cancelled, (await RunOfAsync(seed, runId)).Status);
    }

    // Nothing starts the next check once the writes are off: the ended run's problem closes, not as solved.
    [PostgreSqlFact]
    public async Task AnEndedRunsProblem_Closes_WhenTheWritesAreSwitchedOff()
    {
        var (seed, _, _, _) = await PausedDeepRunAsync();
        seed.Run.Clock.Advance(TimeSpan.FromMinutes(125));
        await CycleAsync(seed);
        Assert.Equal(IssueStatus.Open, (await StallIssueAsync(seed))!.Status);
        await using (var db = fixture.CreateContext())
            await db.ConnectionSyncPolicies.Where(x => x.TenantId == seed.Run.Tenant.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Enabled, false));
        var closed = await StallIssueAsync(seed);
        Assert.Equal((IssueStatus.Resolved, OperationalIssueKinds.ResolvedStale), (closed!.Status, closed.ResolutionKind));
    }

    // Durdur keeps waiting for the owner, however long: the slots stay skipped. After the threshold it shows as a problem.
    [PostgreSqlFact]
    public async Task ARunTheOwnerPaused_KeepsBlocking_AndShowsOnlyAfterTheThreshold()
    {
        var seed = await SixOffersAsync();
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Diff, hour: 12);
        var deep = await CycleAsync(seed);
        await using (var db = fixture.CreateContext())
            Assert.True((await Service(db).StopAsync(seed.Run.Tenant.Id, null, deep!.Id, "test", CancellationToken.None)).Succeeded);
        seed.Run.Clock.Advance(TimeSpan.FromHours(3));
        Assert.Null(await CycleAsync(seed));
        Assert.Null(await StallIssueAsync(seed));
        seed.Run.Clock.Advance(TimeSpan.FromHours(2));
        Assert.Null(await CycleAsync(seed));
        var run = await RunOfAsync(seed, deep.Id);
        Assert.Equal((FullStockReconcilePolicy.Paused, FullStockReconcilePolicy.StoppedReason), (run.Status, run.PauseReason));
        var issue = await StallIssueAsync(seed);
        Assert.Equal((IssueStatus.Open, "Stok ve fiyat kontrolü 5 saattir tamamlanmadı; duraklatılmış kontrolü Devam Et ya da Çalışmayı Bitir ile sonuçlandırın."), (issue!.Status, issue.Summary));
        // Nothing rang for it before: the bell does.
        Assert.True(issue.NotifiedOpenCount < issue.OpenCount);
    }

    // A run the owner started that paused by itself waits for him too, and is a problem at once.
    [PostgreSqlFact]
    public async Task ARunTheOwnerStarted_PausedByItself_IsNotEnded_ButIsAProblem()
    {
        var (seed, _, _, runId) = await PausedDeepRunAsync();
        await using (var db = fixture.CreateContext())
            await db.FullStockReconcileRuns.Where(x => x.Id == runId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Trigger, FullStockReconcilePolicy.ManualTrigger));
        seed.Run.Clock.Advance(TimeSpan.FromHours(3));
        Assert.Null(await CycleAsync(seed));
        Assert.Equal(FullStockReconcilePolicy.Paused, (await RunOfAsync(seed, runId)).Status);
        Assert.EndsWith("Devam Et kalanları gönderir, Çalışmayı Bitir kontrolü kapatır.", (await StallIssueAsync(seed))!.Summary, StringComparison.Ordinal);
        // The owner ends it: the problem stays until a check completes, and the next slot starts one.
        await using (var db = fixture.CreateContext())
            Assert.True((await Service(db).EndAsync(seed.Run.Tenant.Id, null, runId, "test", CancellationToken.None)).Succeeded);
        Assert.Equal(IssueStatus.Open, (await StallIssueAsync(seed))!.Status);
        seed.Run.Clock.Advance(TimeSpan.FromHours(1));
        Assert.NotNull(await CycleAsync(seed));
    }

    // INCOMPLETE is an ended run: it blocks no slot and is no stalled check.
    [PostgreSqlFact]
    public async Task AnIncompleteOldRun_BlocksNoCheck()
    {
        var (seed, _, _, runId) = await PausedDeepRunAsync();
        var ended = seed.Run.Clock.GetUtcNow().ToUniversalTime();
        await using (var db = fixture.CreateContext())
            await db.FullStockReconcileRuns.Where(x => x.Id == runId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, FullStockReconcilePolicy.Incomplete)
                .SetProperty(x => x.PausedAt, (DateTimeOffset?)null).SetProperty(x => x.PauseReason, (string?)null).SetProperty(x => x.CompletedAt, ended));
        seed.Run.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(FullStockReconcileCycles.Hourly, (await CycleAsync(seed))!.Cycle);
        Assert.Equal(FullStockReconcilePolicy.Incomplete, (await RunOfAsync(seed, runId)).Status);
        Assert.Null(await StallIssueAsync(seed));
    }

    // "İlerleme yok" without any run: a schedule that is on and completed nothing opens the problem; a connection whose slots
    // say it is not eligible (its writes are off) does not, and closes an open one without calling it solved.
    [PostgreSqlFact]
    public async Task AScheduleThatCompletesNothing_IsAProblem_UnlessItsSlotsSayItIsNotEligible()
    {
        var seed = await SixOffersAsync();
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Diff);
        seed.Run.Clock.Advance(TimeSpan.FromHours(4) - TimeSpan.FromMinutes(1));
        Assert.Null(await StallIssueAsync(seed));
        seed.Run.Clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal("Stok ve fiyat kontrolü 4 saattir tamamlanmadı; nedeni için bağlantının Veri Eşitleme satırına bakın.", (await StallIssueAsync(seed))!.Summary);
        var at = seed.Run.Clock.GetUtcNow().ToUniversalTime();
        await using (var db = fixture.CreateContext())
            await db.FullStockReconcileSchedules.Where(x => x.TenantId == seed.Run.Tenant.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.LastSkippedAt, at).SetProperty(x => x.LastSkipReason, "Otomatik fiyat-stok yazması kapalı."));
        var closed = await StallIssueAsync(seed);
        Assert.Equal((IssueStatus.Resolved, OperationalIssueKinds.ResolvedStale), (closed!.Status, closed.ResolutionKind));
    }
}
