using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// "Günlük Stok ve Fiyat Özeti" (owner, 24 Dec 2026): one notice each morning of what the hourly cycles sent and closed yesterday, by
// store; none for a day without a figure (ReconcileDigestNotices, ReconcileDigestPolicy). Made-up runs and lines.
public sealed partial class FullStockReconcilePostgreSqlTests
{
    // 09:00 Istanbul on 5 January 2030; the day told is the 4th.
    private static readonly DateTimeOffset DigestMorning = new(2030, 1, 5, 9, 0, 0, TimeSpan.FromHours(3));

    private static DateTimeOffset OnTheFourth(int hour, int minute = 0) => new DateTimeOffset(2030, 1, 4, hour, minute, 0, TimeSpan.FromHours(3)).ToUniversalTime();

    private async Task DigestRunAsync(Seed seed, Guid connectionId, DateTimeOffset at, DateTimeOffset judgedAt, (string Key, string? Outcome, string? SendResult)[] lines, string? cycle = FullStockReconcileCycles.Hourly)
    {
        await using var db = fixture.CreateContext();
        var run = new FullStockReconcileRun
        {
            Id = Guid.CreateVersion7(),
            TenantId = seed.Run.Tenant.Id,
            ConnectionId = connectionId,
            Status = FullStockReconcilePolicy.Completed,
            Trigger = FullStockReconcilePolicy.ScheduledTrigger,
            Mode = FullStockReconcileModes.Diff,
            Cycle = cycle,
            RequestKey = $"digest-{Guid.NewGuid():N}",
            PlannedJson = "[]",
            ListingsRead = 3,
            CreatedAt = at,
            UpdatedAt = at,
            CompletedAt = at
        };
        db.FullStockReconcileRuns.Add(run);
        db.FullStockReconcileLines.AddRange(lines.Select(line => new FullStockReconcileLine
        {
            Id = Guid.CreateVersion7(),
            TenantId = seed.Run.Tenant.Id,
            RunId = run.Id,
            ConnectionId = connectionId,
            VariantId = seed.Variants[line.Key],
            ReadOutcome = NightlyReadKinds.Different,
            PanelStockAtRead = 5,
            MarketStockAtRead = 7,
            Outcome = line.Outcome,
            SendResult = line.SendResult,
            CreatedAt = at,
            UpdatedAt = judgedAt
        }));
        await db.SaveChangesAsync();
    }

    private async Task<PanelNotification?> DigestAsync(Seed seed, DateTimeOffset now)
    {
        await using (var db = fixture.CreateContext()) await ReconcileDigestNotices.RaiseAsync(db, now, CancellationToken.None);
        await using var check = fixture.CreateContext();
        return await check.PanelNotifications.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == seed.Run.Tenant.Id && x.ClientKey.StartsWith(ReconcileDigestPolicy.KeyPrefix));
    }

    [PostgreSqlFact]
    public async Task TheMorningDigest_CountsWhatWasSentAndClosed_AndWhatIsStillOpen_ByStore()
    {
        const string applied = PriceStockSendResults.Applied;
        var seed = await SeedAsync("TRENDYOL", false, ("HEPSIBURADA", "ACTIVE", true));
        var (trendyol, hepsiburada) = (seed.Run.Connection.Id, seed.Extra["HEPSIBURADA"]);
        // Trendyol: A-M closes; A-S is not reflected at first and closes on its second send; B-S leaves the last read without a judged send.
        await DigestRunAsync(seed, trendyol, OnTheFourth(10), OnTheFourth(11), [("A-M", NightlyReconcileOutcomes.Closed, applied), ("A-S", NightlyReconcileOutcomes.NotReflected, applied), ("B-S", NightlyReconcileOutcomes.NotReflected, applied)]);
        await DigestRunAsync(seed, trendyol, OnTheFourth(11), OnTheFourth(12), [("A-S", NightlyReconcileOutcomes.ClosedPanelMoved, applied)]);
        // Closed without a send of the cycle: not one of the figures. Judged after midnight: the next day's.
        await DigestRunAsync(seed, trendyol, OnTheFourth(12), OnTheFourth(13), [("B-S", NightlyReconcileOutcomes.Closed, null)]);
        await DigestRunAsync(seed, trendyol, OnTheFourth(23, 10), OnTheFourth(23, 10).AddHours(1), [("A-M", NightlyReconcileOutcomes.Closed, applied)]);
        // Hepsiburada: A-M refused and still different in the day's last read; A-S held after three sends; a waiting raise is neither.
        await DigestRunAsync(seed, hepsiburada, OnTheFourth(20), OnTheFourth(21), [("A-M", NightlyReconcileOutcomes.Rejected, PriceStockSendResults.Rejected)]);
        await DigestRunAsync(seed, hepsiburada, OnTheFourth(21), OnTheFourth(21), [("A-M", HourlyDecisions.InFlight, null), ("A-S", HourlyDecisions.Damped, null), ("B-S", HourlyDecisions.WaitConfirmation, null)]);
        // The day's deep run has its own record.
        await DigestRunAsync(seed, hepsiburada, OnTheFourth(1, 25), OnTheFourth(2), [("B-S", NightlyReconcileOutcomes.NotReflected, applied)], cycle: null);

        Assert.Null(await DigestAsync(seed, DigestMorning.AddMinutes(-31)));
        var notice = (await DigestAsync(seed, DigestMorning))!;
        Assert.Equal(("stock-check-digest:20300104", "Günlük Stok ve Fiyat Özeti", PanelNotificationSeverities.Warning), (notice.ClientKey, notice.Title, notice.Severity));
        Assert.Equal("Dün (4 Ocak) 2 fark gönderildi ve kapandı, 2 fark kapanmadı.", notice.Message);
        using (var card = JsonDocument.Parse(notice.Payload!))
            Assert.Equal(["2 fark gönderildi ve kapandı", "2 fark kapanmadı"], card.RootElement.GetProperty("details").EnumerateArray().Select(x => x.GetProperty("value").GetString()).Order(StringComparer.Ordinal));
        Assert.Equal("Dün 2 Fark Kapandı, 2 Fark Kapanmadı", ReconcileDigestPolicy.PhoneText(notice.Payload));

        // Once a day, whatever pass comes next.
        Assert.Equal(notice.Id, (await DigestAsync(seed, DigestMorning.AddMinutes(5)))!.Id);
    }

    [PostgreSqlFact]
    public async Task ADayWithoutAFigure_TellsNothing()
    {
        var seed = await SeedAsync();
        await DigestRunAsync(seed, seed.Run.Connection.Id, OnTheFourth(10), OnTheFourth(10), [("A-M", HourlyDecisions.WaitConfirmation, null), ("B-S", HourlyDecisions.BreakerHeld, null)]);
        Assert.Null(await DigestAsync(seed, DigestMorning));
    }

    // The worker's pass comes every five minutes: a day read once is not read again that morning, the next day is.
    [PostgreSqlFact]
    public async Task TheWorkerReadsADaysFiguresOnce()
    {
        var seed = await SeedAsync();
        var memory = new ReconcileDigestNotices.Memory();
        async Task<bool> ToldAsync(DateTimeOffset now)
        {
            await using (var db = fixture.CreateContext()) await memory.RaiseAsync(db, now, CancellationToken.None);
            await using var check = fixture.CreateContext();
            return await check.PanelNotifications.AsNoTracking().AnyAsync(x => x.TenantId == seed.Run.Tenant.Id && x.ClientKey.StartsWith(ReconcileDigestPolicy.KeyPrefix));
        }

        Assert.False(await ToldAsync(DigestMorning));
        // Written afterwards only to show whether the day is read again: a day that is over gets no new line.
        await DigestRunAsync(seed, seed.Run.Connection.Id, OnTheFourth(10), OnTheFourth(11), [("A-M", NightlyReconcileOutcomes.Closed, PriceStockSendResults.Applied)]);
        Assert.False(await ToldAsync(DigestMorning.AddMinutes(5)));
        await DigestRunAsync(seed, seed.Run.Connection.Id, OnTheFourth(10).AddDays(1), OnTheFourth(11).AddDays(1), [("A-M", NightlyReconcileOutcomes.Closed, PriceStockSendResults.Applied)]);
        Assert.True(await ToldAsync(DigestMorning.AddDays(1)));
    }

    [Theory]
    [InlineData(8, 29, false)]
    [InlineData(8, 30, true)]
    [InlineData(11, 59, true)]
    [InlineData(12, 0, false)]
    public void TheDigestIsDueInTheMorning_AndTellsYesterday(int hour, int minute, bool due) =>
        Assert.Equal(due ? new DateOnly(2030, 1, 4) : null, ReconcileDigestPolicy.DayDue(new DateTimeOffset(2030, 1, 5, hour, minute, 0, TimeSpan.FromHours(3)).ToUniversalTime()));

    [Theory]
    [InlineData(null)]
    [InlineData("[]")]
    [InlineData("{bozuk")]
    [InlineData("""{"digest":{"closed":"x","open":1}}""")]
    public void ACardWithoutTheNumbers_HasNoPhoneLine(string? payload) => Assert.Null(ReconcileDigestPolicy.PhoneText(payload));

    [Fact]
    public void ThePhoneLine_NamesOnlyWhatHappened()
    {
        Assert.Equal("Dün 37 Fark Kapandı", ReconcileDigestPolicy.PhoneText("""{"digest":{"closed":37,"open":0}}"""));
        Assert.Equal("Dün (31 Aralık) 1 fark kapanmadı.", ReconcileDigestPolicy.Message(new DateOnly(2029, 12, 31), 0, 1));
    }
}
