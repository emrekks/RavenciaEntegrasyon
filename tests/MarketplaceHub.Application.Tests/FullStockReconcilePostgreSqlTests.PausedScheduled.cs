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

    // Every offer read with more stock on the marketplace than on the panel (the hourly check would send each at once).
    private static ReadLine[] SixReads(decimal above = 4, decimal panelAm = 5) =>
        [new("A-S", 0, above), new("A-M", panelAm, 5 + above), new("B-S", 3, 3 + above), new("B-M", 1, 1 + above), new("B-L", 1, 1 + above), new("B-X", 1, 1 + above)];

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
        Assert.Equal("Stok ve fiyat kontrolü duraklatıldı: son partide gönderilen 6 satırın 6 tanesi reddedildi ya da sonucu belirsiz kaldı. Devam Et ile sürdürün; karar vermezseniz kendiliğinden kapanır.", opened.Summary);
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
        Assert.Equal((FullStockReconcilePolicy.Cancelled, "Son partide gönderilen 6 satırın 6 tanesi reddedildi ya da sonucu belirsiz kaldı; 120 dakika karar verilmediği için kapatıldı."), (ended.Status, ended.PauseReason));
        await using (var db = fixture.CreateContext())
            Assert.Equal("Duraklatılan stok ve fiyat kontrolü 120 dakika karar verilmediği için kapatıldı; sonraki zamanlanmış kontrol kendiliğinden başlar.",
                (await db.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id && x.ClientKey == FullStockReconcilePolicy.CancelledKey(runId))).Message);
        var waiting = await StallIssueAsync(seed);
        Assert.Equal((IssueStatus.Open, opened.Id), (waiting!.Status, waiting.Id));
        Assert.StartsWith("Stok ve fiyat kontrolü yarıda kaldı: son partide gönderilen 6 satırın", waiting.Summary, StringComparison.Ordinal);

        // The hourly check finds the same differences and sends none of the refused values again; its end closes the problem.
        var read = await ReadCycleAsync(seed, port, hourly.Id, SixReads());
        await OrdersReadAsync(seed, read.AddSeconds(30));
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "hourly");
        await DrainAsync(seed, port, hourly.Id);
        Assert.Equal(FullStockReconcilePolicy.Completed, (await RunOfAsync(seed, hourly.Id)).Status);
        Assert.Single(script.Pushes);
        Assert.Single(await BatchJobsAsync(seed));
        Assert.All(await LinesAsync(hourly.Id), line => Assert.Equal(HourlyDecisions.RefusedHeld, line.Outcome));
        var closed = await StallIssueAsync(seed);
        Assert.Equal((IssueStatus.Resolved, OperationalIssueKinds.ResolvedAuto), (closed!.Status, closed.ResolutionKind));

        // A value the owner changed since is not the refused one: only that offer goes with the next cycle.
        script.RefuseAll = false;
        await using (var db = fixture.CreateContext())
            await db.InventoryItems.Where(x => x.VariantId == seed.Variants["A-M"]).ExecuteUpdateAsync(set => set.SetProperty(x => x.OnHand, 4m).SetProperty(x => x.Available, 4m).SetProperty(x => x.ProjectionVersion, 5));
        seed.Run.Clock.Advance(TimeSpan.FromHours(1));
        var next = await CycleAsync(seed);
        read = await ReadCycleAsync(seed, port, next!.Id, SixReads(panelAm: 4));
        await OrdersReadAsync(seed, read.AddSeconds(30));
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "next");
        await DrainAsync(seed, port, next.Id);
        Assert.Equal([seed.Variants["A-M"]], PayloadVariants((await BatchJobsAsync(seed))[^1]));
        Assert.Equal(2, script.Pushes.Count);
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
        Assert.EndsWith("Devam Et ya da Çalışmayı Bitir ile karar verin.", (await StallIssueAsync(seed))!.Summary, StringComparison.Ordinal);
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
