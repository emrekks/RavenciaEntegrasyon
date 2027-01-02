using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// VLW-1 (owner, 24 Dec 2026): an hourly cycle stopped at its difference cap still sends nothing, and says so at its first stop: one
// RECONCILE_CAPPED problem per connection and one error notice (the bell and, by its severity, the phone). A stop that goes on
// rings no second time; the first cycle under the cap closes the problem. Made-up codes and values.
public sealed partial class FullStockReconcilePostgreSqlTests
{
    private static readonly ReadLine[] TwoAboveTheCap = [new("A-S", 0, 0), new("A-M", 5, 7), new("B-S", 3, 6)];

    // The worker's pass: the problem records follow the runs, then the bell.
    private async Task<(OperationalIssue? Issue, List<PanelNotification> Notices)> IssuePassAsync(Seed seed)
    {
        var now = seed.Run.Clock.GetUtcNow();
        await using (var db = fixture.CreateContext())
            await new OperationalIssueSync(db, new FrozenClock(now)).RunAsync(CancellationToken.None);
        await using (var db = fixture.CreateContext())
            await OperationalIssueAlerts.RaiseAsync(db, now, CancellationToken.None);
        await using var check = fixture.CreateContext();
        var key = OperationalIssueKeys.ReconcileCapped(seed.Run.Connection.Id);
        var issue = await check.OperationalIssues.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == seed.Run.Tenant.Id && x.DedupeKey == key);
        // This problem's own entries (the hours that pass open others, a stalled order read among them).
        var prefix = OperationalIssueAlerts.KeyPrefix + issue?.Id.ToString("N");
        return (issue, await check.PanelNotifications.AsNoTracking().Where(x => x.TenantId == seed.Run.Tenant.Id && x.ClientKey.StartsWith(prefix)).ToListAsync());
    }

    [PostgreSqlFact]
    public async Task ACycleStoppedAtTheCap_RingsOnce_AndTheFirstCycleUnderItClosesTheProblem()
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        seed.Run.Settings["MarketplaceSync:FullStockReconcile:Hourly:MaxDiffOffers"] = "1";
        seed.Run.Settings["MarketplaceSync:FullStockReconcile:Hourly:MaxDiffShare"] = "1";
        seed.Run.Settings["MarketplaceSync:FullStockReconcile:Hourly:MinDiffCap"] = "0";
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Diff);

        Assert.Equal(HourlyBreakers.DiffCap, (await HourAsync(seed, TwoAboveTheCap)).Breaker);
        Assert.Empty(await BatchJobsAsync(seed));
        var (opened, rung) = await IssuePassAsync(seed);
        Assert.Equal((IssueStatus.Open, OperationalIssueKinds.ReconcileCapped, seed.Run.Connection.Id, 2, 1), (opened!.Status, opened.Kind, opened.ConnectionId, opened.OccurrenceCount, opened.OpenCount));
        Assert.Equal("Saatlik kontrol fark sınırını aştığı için hiçbir şey göndermedi: 2 teklifte stok farkı bulundu; tavan 1. Sonraki tur yeniden ölçer. "
            + "Fark gerçekse Veri Eşitleme › Stok ve Fiyat Kontrolü › Şimdi Çalıştır ile Yalnız Farkı Gönder'i başlatın.", opened.Summary);
        var notice = Assert.Single(rung);
        Assert.Equal((opened.Summary, "Saatlik Kontrol Fark Sınırında Durdu"), (notice.Message, notice.Title));
        Assert.True(PushKinds.Qualifies(PushKinds.Of(notice.ClientKey)!, notice.Severity, notice.ClientKey));
        await using (var db = fixture.CreateContext())
            Assert.Equal(1, await OperationalProblems.Counted(db, seed.Run.Tenant.Id).CountAsync(x => x.Kind == OperationalIssueKinds.ReconcileCapped));

        // The next cycle stops too, a failed read says nothing: the same record, no second bell.
        Assert.Equal(HourlyBreakers.DiffCap, (await HourAsync(seed, TwoAboveTheCap)).Breaker);
        Assert.Single((await IssuePassAsync(seed)).Notices);
        Assert.Equal(HourlyBreakers.ReadFailed, (await HourAsync(seed, [], MarketplaceComparisonStatuses.Failed)).Breaker);
        var (still, again) = await IssuePassAsync(seed);
        Assert.Equal((opened.Id, IssueStatus.Open, 1), (still!.Id, still.Status, still.OpenCount));
        Assert.Single(again);

        Assert.Null((await HourAsync(seed, EverythingRead)).Breaker);
        var closed = (await IssuePassAsync(seed)).Issue!;
        Assert.Equal((IssueStatus.Resolved, OperationalIssueKinds.ResolvedAuto), (closed.Status, closed.ResolutionKind));
    }

    // The hourly check switched to Gölge (or off) sends nothing by itself: its open problem closes as no longer judged, and an old stop
    // opens none when the check is switched on again.
    [PostgreSqlFact]
    public async Task AConnectionWithoutASendingHourlyCheck_HasNoCapProblem()
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        foreach (var (key, value) in new[] { ("MaxDiffOffers", "1"), ("MaxDiffShare", "1"), ("MinDiffCap", "0") }) seed.Run.Settings[$"MarketplaceSync:FullStockReconcile:Hourly:{key}"] = value;
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Diff);
        await HourAsync(seed, TwoAboveTheCap);
        Assert.Equal(IssueStatus.Open, (await IssuePassAsync(seed)).Issue!.Status);

        async Task CycleModeAsync(string mode)
        {
            await using var db = fixture.CreateContext();
            await db.FullStockReconcileSchedules.Where(x => x.TenantId == seed.Run.Tenant.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.CycleMode, mode));
        }
        await CycleModeAsync(FullStockReconcileModes.Shadow);
        var off = (await IssuePassAsync(seed)).Issue!;
        Assert.Equal((IssueStatus.Resolved, OperationalIssueKinds.ResolvedStale), (off.Status, off.ResolutionKind));
        await CycleModeAsync(FullStockReconcileModes.Diff);
        seed.Run.Clock.Advance(TimeSpan.FromHours(5));
        Assert.Equal((IssueStatus.Resolved, 1), ((await IssuePassAsync(seed)).Issue!.Status, off.OpenCount));
    }
}
