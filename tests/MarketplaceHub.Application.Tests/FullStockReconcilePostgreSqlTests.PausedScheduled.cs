using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// 22 Dec 2026: Trendyol's scheduled deep run paused on refusals and held the hourly checks back for 26 hours, unseen. A run
// the schedule started ends by itself after the stuck time, sending nothing, and is one open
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

    private const string SelfPaused = "Son partide gönderilen 6 satırın 6 tanesi reddedildi ya da sonucu belirsiz kaldı.";

    // Two decreases (one to 0), a raise and three prices, all different on the marketplace.
    private static ReadLine[] SixReads() =>
    [
        new("A-S", 0, 4), new("A-M", 5, 9), new("B-M", 1, 0),
        new("B-S", 3, 3, MarketSale: 450), new("B-L", 1, 1, MarketSale: 450), new("B-X", 1, 1, MarketSale: 450)
    ];

    // The schedule's deep run whose one batch is refused whole: paused by itself.
    private async Task<(Seed Seed, Scripted Script, GoldenMarketplace Port, Guid RunId)> PausedDeepRunAsync()
    {
        var seed = await SixOffersAsync();
        var script = new Scripted { RefuseAll = true };
        var port = script.Port("TRENDYOL");
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Diff, hour: 12);
        var deep = await CycleAsync(seed);
        Assert.Equal(((string?)null, FullStockReconcilePolicy.ScheduledTrigger), (deep!.Cycle, deep.Trigger));
        var read = await ReadCycleAsync(seed, port, deep.Id, SixReads());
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
    public async Task AScheduledRunPausedOnRefusals_EndsByItself_AndTheHourlyChecksGoOn()
    {
        var (seed, script, port, runId) = await PausedDeepRunAsync();
        var opened = await StallIssueAsync(seed);
        Assert.Equal((IssueStatus.Open, OperationalIssueKinds.ReconcileStalled, seed.Run.Connection.Id), (opened!.Status, opened.Kind, opened.ConnectionId));
        Assert.Equal("Stok ve fiyat kontrolü duraklatıldı: son partide gönderilen 6 satırın 6 tanesi reddedildi ya da sonucu belirsiz kaldı. Nedenine bakın; Devam Et kalanları gönderir, karar vermezseniz 2 saat sonra kendiliğinden kapanır.", opened.Summary);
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
        Assert.Equal((FullStockReconcilePolicy.Cancelled, "Son partide gönderilen 6 satırın 6 tanesi reddedildi ya da sonucu belirsiz kaldı; 2 saat karar verilmediği için kapatıldı."), (ended.Status, ended.PauseReason));
        await using (var db = fixture.CreateContext())
            Assert.Equal("Duraklatılan stok ve fiyat kontrolü 2 saat karar verilmediği için kapatıldı; sonraki zamanlanmış kontrol kendiliğinden başlar.",
                (await db.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id && x.ClientKey == FullStockReconcilePolicy.CancelledKey(runId))).Message);
        var waiting = await StallIssueAsync(seed);
        Assert.Equal((IssueStatus.Open, opened.Id), (waiting!.Status, waiting.Id));
        Assert.StartsWith("Stok ve fiyat kontrolü yarıda kaldı: son partide gönderilen 6 satırın", waiting.Summary, StringComparison.Ordinal);

        // The hourly check completes and closes the problem of the check.
        script.RefuseAll = false;
        await WalkAsync(seed, port, hourly.Id, SixReads(), "hourly");
        Assert.Equal(FullStockReconcilePolicy.Completed, (await RunOfAsync(seed, hourly.Id)).Status);
        var closed = await StallIssueAsync(seed);
        Assert.Equal((IssueStatus.Resolved, OperationalIssueKinds.ResolvedAuto), (closed!.Status, closed.ResolutionKind));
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
                .SetProperty(x => x.PauseReason, paused ? SelfPaused : null).SetProperty(x => x.PausedAt, paused ? Start.ToUniversalTime() : (DateTimeOffset?)null));
        if (paused) Assert.EndsWith("karar vermezseniz 2 saat sonra kendiliğinden kapanır.", (await StallIssueAsync(seed))!.Summary, StringComparison.Ordinal);
        seed.Run.Clock.Advance(TimeSpan.FromMinutes(125));
        var next = await CycleAsync(seed);
        Assert.Equal(FullStockReconcileCycles.Hourly, next!.Cycle);
        Assert.NotEqual(cycle.Id, next.Id);
        Assert.Equal(FullStockReconcilePolicy.Cancelled, (await RunOfAsync(seed, cycle.Id)).Status);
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
                .SetProperty(x => x.PauseReason, SelfPaused).SetProperty(x => x.PausedAt, pausedAt));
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

    // A new store's first send (MANUAL, asked for by nobody) that pauses by itself ends like the schedule's, and the daily check goes on
    // (owner, 1 Jan 2027): it held every later check back until somebody closed it.
    [PostgreSqlFact]
    public async Task ANewStoresFirstSend_PausedByItself_EndsToo()
    {
        var (seed, _, _, runId) = await PausedDeepRunAsync();
        await using (var db = fixture.CreateContext())
            await db.FullStockReconcileRuns.Where(x => x.Id == runId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Trigger, FullStockReconcilePolicy.ManualTrigger));
        seed.Run.Clock.Advance(TimeSpan.FromHours(1));
        Assert.Null(await CycleAsync(seed));
        seed.Run.Clock.Advance(TimeSpan.FromMinutes(65));
        Assert.Equal(FullStockReconcileCycles.Hourly, (await CycleAsync(seed))!.Cycle);
        Assert.Equal(FullStockReconcilePolicy.Cancelled, (await RunOfAsync(seed, runId)).Status);
    }

    // A run the owner started that paused by itself waits for him too, and is a problem at once.
    [PostgreSqlFact]
    public async Task ARunTheOwnerStarted_PausedByItself_IsNotEnded_ButIsAProblem()
    {
        var (seed, _, _, runId) = await PausedDeepRunAsync();
        await using (var db = fixture.CreateContext())
            await db.FullStockReconcileRuns.Where(x => x.Id == runId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Trigger, FullStockReconcilePolicy.ManualTrigger).SetProperty(x => x.RequestedByUserId, Guid.CreateVersion7()));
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
