using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A connection set passive for a while and then active again (owner questions, 29 Nov 2026). Invented order numbers and
// codes only.
[Collection("postgres-integration")]
public sealed class PassiveReactivationPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>, IAsyncLifetime
{
    // "Panel stock was 10, four were sold on the marketplace while the connection was passive: does it drop to 6 after
    // activation?" The activation's full order read stores the gap's orders through the same ingestion as any read
    // (OrderIngestionService.ProjectOrderReservations): a line read for the first time takes its units whatever its status
    // (OrderInventoryStockPolicy.InitialBaselineQuantity), a line cancelled in full takes none, a return gives nothing back
    // by itself (only the owner's "Stoğa Ekle", RETURN_PASS). Reading the same orders again moves nothing a second time.
    // With automatic price/stock writes off nothing is queued for the other marketplaces.
    [PostgreSqlFact]
    public async Task TheActivationReadTakesTheGapsOrdersFromPanelStockOnce()
    {
        var (tenant, connection) = await SeedAsync("PAZARAMA");
        var items = new Dictionary<string, Guid>();
        foreach (var sku in new[] { "PSV-OPEN", "PSV-DELIVERED", "PSV-CANCELLED", "PSV-RETURNED" })
            items[sku] = await AddStockedVariantAsync(tenant.Id, sku, 10m);
        await CaughtUpStoreAsync(tenant.Id, connection.Id);
        await SetStatusAsync(connection.Id, "DISABLED");
        await SetStatusAsync(connection.Id, "ACTIVE");

        var now = fixture.Now;
        var gap = new List<RemoteOrder>();
        for (var n = 1; n <= 4; n++)
        {
            gap.Add(Remote($"PSV-O-{n}", "PSV-OPEN", now.AddDays(-20), "Created", (1m, 0m, 0m, 0m, 0m)));
            gap.Add(Remote($"PSV-D-{n}", "PSV-DELIVERED", now.AddDays(-20), "Delivered", (1m, 0m, 1m, 1m, 0m)));
            gap.Add(Remote($"PSV-C-{n}", "PSV-CANCELLED", now.AddDays(-20), "Cancelled", (0m, 1m, 0m, 0m, 0m), cancelled: 1m));
            gap.Add(Remote($"PSV-R-{n}", "PSV-RETURNED", now.AddDays(-20), "Returned", (1m, 0m, 1m, 1m, 1m)));
        }
        var full = JsonSerializer.Serialize(new { connectionId = connection.Id, externalOrderId = (string?)null, full = true });
        await RunAsync(tenant.Id, connection.Id, bootstrap: true, full, gap);

        Assert.Equal(new decimal[] { 6m, 6m, 10m, 6m }, await OnHandAsync(items["PSV-OPEN"], items["PSV-DELIVERED"], items["PSV-CANCELLED"], items["PSV-RETURNED"]));

        // The next regular read sees the same orders again: nothing moves a second time.
        await RunAsync(tenant.Id, connection.Id, bootstrap: false, "{}", gap.Select(order => order with { LastModifiedAt = order.LastModifiedAt.AddMinutes(1) }).ToList());
        Assert.Equal(new decimal[] { 6m, 6m, 10m, 6m }, await OnHandAsync(items["PSV-OPEN"], items["PSV-DELIVERED"], items["PSV-CANCELLED"], items["PSV-RETURNED"]));

        await using var check = fixture.CreateContext();
        Assert.False(await check.IntegrationJobs.AnyAsync(x => x.TenantId == tenant.Id && x.JobType == MarketplaceJobTypes.StockProjectionDispatch));
        Assert.Equal(12, await check.StockLedgerEntries.CountAsync(x => x.TenantId == tenant.Id && x.MovementType == "ORDER_RECEIVED"));
    }

    // Gap 3: after passive → active the order cursor still has its old LastSuccessAt, so a read that stored the pause's
    // orders after a failed (or still running) activation read announced them all, new ones and cancellations alike.
    // Re-activation now counts as catching up until the activation's full order read succeeded or an order read completed
    // after it; the cursor itself is not touched.
    [PostgreSqlFact]
    public async Task AReadAfterAFailedActivationReadAnnouncesNothingUntilTheStoreCaughtUp()
    {
        var (tenant, connection) = await SeedAsync("PAZARAMA");
        await CaughtUpStoreAsync(tenant.Id, connection.Id);
        var now = DateTimeOffset.UtcNow;
        // An order the owner already had as work before the pause.
        await RunAsync(tenant.Id, connection.Id, bootstrap: true, "{}", [Remote("PSV-K-1", "PSV-NOTICE", now.AddDays(-10), "Created", (1m, 0m, 0m, 0m, 0m))]);
        await SetStatusAsync(connection.Id, "DISABLED");
        await SetStatusAsync(connection.Id, "ACTIVE");
        // The activation's full order read ended without success (its retries used up).
        await AddJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.PazaramaOrderRecoverySync, $"{MarketplaceJobTypes.ActivationBootstrapPrefix}{connection.Id:N}:3:orders", JobStatus.Dead, DateTimeOffset.UtcNow);

        // The next regular read brings the pause's orders: two new ones of today and the old one cancelled meanwhile.
        await RunAsync(tenant.Id, connection.Id, bootstrap: false, "{}", [
            Remote("PSV-N-1", "PSV-NOTICE", now.AddHours(-3), "Created", (1m, 0m, 0m, 0m, 0m)),
            Remote("PSV-N-2", "PSV-NOTICE", now.AddHours(-2), "Created", (1m, 0m, 0m, 0m, 0m)),
            Remote("PSV-K-1", "PSV-NOTICE", now.AddDays(-10), "Cancelled", (0m, 1m, 0m, 0m, 0m), cancelled: 1m, modifiedAt: now.AddHours(-1))]);
        await using (var db = fixture.CreateContext())
        {
            Assert.Equal(4, await db.Orders.CountAsync(x => x.TenantId == tenant.Id));
            Assert.False(await db.PanelNotifications.AnyAsync(x => x.TenantId == tenant.Id));
            // The cursor's data position is as it was.
            var cursor = await db.SyncCursors.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ResourceType == NewOrderNoticePolicy.CaughtUpCursor);
            Assert.True(cursor.LastSuccessAt < now.AddDays(-20));
        }

        // An order read completes after the activation: the store has caught up and a really new order is announced.
        await using (var db = fixture.CreateContext())
            await db.SyncCursors.Where(x => x.TenantId == tenant.Id && x.ResourceType == NewOrderNoticePolicy.CaughtUpCursor)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.LastSuccessAt, DateTimeOffset.UtcNow));
        await RunAsync(tenant.Id, connection.Id, bootstrap: false, "{}", [Remote("PSV-N-3", "PSV-NOTICE", now.AddMinutes(-5), "Created", (1m, 0m, 0m, 0m, 0m))]);
        await using var check = fixture.CreateContext();
        Assert.Equal("Pazarama'dan 1 yeni sipariş geldi.", (await check.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id)).Message);
    }

    // A successful activation read is the catch-up's end: the next read announces again.
    [PostgreSqlFact]
    public async Task ASuccessfulActivationReadEndsTheCatchUp()
    {
        var (tenant, connection) = await SeedAsync("PAZARAMA");
        await CaughtUpStoreAsync(tenant.Id, connection.Id);
        var jobId = await AddJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.PazaramaOrderRecoverySync, $"{MarketplaceJobTypes.ActivationBootstrapPrefix}{connection.Id:N}:3:orders", JobStatus.Leased, DateTimeOffset.UtcNow);
        var now = DateTimeOffset.UtcNow;
        await RunAsync(tenant.Id, connection.Id, bootstrap: false, "{}", [Remote("PSV-S-1", "PSV-NOTICE", now.AddMinutes(-9), "Created", (1m, 0m, 0m, 0m, 0m))]);
        await using (var db = fixture.CreateContext())
        {
            Assert.False(await db.PanelNotifications.AnyAsync(x => x.TenantId == tenant.Id));
            await db.IntegrationJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, JobStatus.Succeeded));
        }
        await RunAsync(tenant.Id, connection.Id, bootstrap: false, "{}", [Remote("PSV-S-2", "PSV-NOTICE", now.AddMinutes(-2), "Created", (1m, 0m, 0m, 0m, 0m))]);
        await using var check = fixture.CreateContext();
        Assert.Equal("Pazarama'dan 1 yeni sipariş geldi.", (await check.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id)).Message);
    }

    // Gaps 4 and 5, (a): the note waits for every read of the activation (the order and return reads, the question read
    // with its catch-up, the finance read), then says per data kind, against each kind's own last read before the pause,
    // what was read and what no read reaches, and lists the write jobs stopped while passive. Nothing is queued again; a
    // second call writes nothing.
    [PostgreSqlFact]
    public async Task TheNoteWaitsForEveryReadAndSaysPerKindWhatWasRead()
    {
        var (tenant, connection) = await SeedAsync("TRENDYOL");
        var activatedAt = DateTimeOffset.UtcNow.AddMinutes(-30);
        var disabledAt = activatedAt.AddDays(-150);
        await SeedPauseAsync(tenant.Id, connection.Id, 4, disabledAt, orders: disabledAt.AddHours(-2), returns: disabledAt.AddDays(-5), questions: disabledAt.AddDays(-1), payouts: disabledAt.AddDays(-3));
        await SeedReadsAfterAsync(tenant.Id, connection.Id, questionsAt: DateTimeOffset.UtcNow, catchUpOpen: false, financeAt: DateTimeOffset.UtcNow);
        var boot = $"{MarketplaceJobTypes.ActivationBootstrapPrefix}{connection.Id:N}:4:";
        var reads = $"{ReactivationCatchUpPolicy.ReadsPrefix}{connection.Id:N}:4:";
        await AddJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.OrderRecoverySync, boot + "orders", JobStatus.Succeeded, activatedAt);
        var returns = await AddJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ReturnSync, boot + "returns", JobStatus.Leased, activatedAt);
        await AddJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.QuestionSync, reads + "questions", JobStatus.Succeeded, activatedAt);
        var finance = await AddJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.TrendyolFinanceSync, reads + "finance", JobStatus.Pending, activatedAt);
        // Stopped while passive: two shipment actions (named); a read and a write stopped for another reason are not.
        await AddJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ShipmentAction, $"psv-ship-1-{Guid.NewGuid():N}", JobStatus.Blocked, disabledAt.AddDays(1), "CONNECTION_INACTIVE", disabledAt.AddDays(2));
        await AddJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ShipmentAction, $"psv-ship-2-{Guid.NewGuid():N}", JobStatus.Blocked, disabledAt.AddDays(3), "CONNECTION_INACTIVE", disabledAt.AddDays(4));
        await AddJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.QuestionSync, $"psv-read-{Guid.NewGuid():N}", JobStatus.Blocked, disabledAt.AddDays(1), "CONNECTION_INACTIVE", disabledAt.AddDays(2));
        await AddJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ShipmentAction, $"psv-ship-3-{Guid.NewGuid():N}", JobStatus.Blocked, disabledAt.AddDays(1), "EXTERNAL_WRITE_POLICY_DISABLED", disabledAt.AddDays(2));

        // The return read reports while the finance read still waits: no note yet.
        await RecordNoteAsync(tenant.Id, connection.Id, returns);
        Assert.Equal(0, await NoteCountAsync(tenant.Id));
        await SetJobStatusAsync(finance, JobStatus.Succeeded);
        await RecordNoteAsync(tenant.Id, connection.Id, returns);
        await RecordNoteAsync(tenant.Id, connection.Id, returns);

        await using var check = fixture.CreateContext();
        var note = await check.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
        var reach = Day(activatedAt.AddMonths(-3));
        Assert.Equal((ReactivationCatchUpPolicy.ClientKey(connection.Id, 4), "WARNING", "CONNECTION", ReactivationCatchUpPolicy.DoneTitle, (Guid?)null), (note.ClientKey, note.Severity, note.Category, note.Title, note.UserId));
        Assert.StartsWith($"Trendyol bağlantısı {Day(disabledAt.AddDays(-5))} tarihinden beri pasifti; etkinleştirmeden sonraki okumalar: "
            + $"siparişler {reach} sonrası okundu, {Day(disabledAt.AddHours(-2))}–{reach} arası okunamadı", note.Message);
        Assert.Contains($"iadeler {reach} sonrası okundu, {Day(disabledAt.AddDays(-5))}–{reach} arası okunamadı", note.Message);
        Assert.Contains($"müşteri soruları {reach} sonrası okundu, {Day(disabledAt.AddDays(-1))}–{reach} arası okunamadı", note.Message);
        Assert.Contains("; hakedişler okundu. Pasifken durdurulan 2 yazma işi (Paket Durumu Gönderimi: 2) kendiliğinden yeniden gönderilmez;", note.Message);
        Assert.Equal(("/jobs?yon=yazma&statu=BLOCKED&aralik=tum&ara=CONNECTION_INACTIVE&platform=trendyol", ReactivationCatchUpPolicy.ActionLabel, 2), (note.Href, note.ActionLabel, note.Count));
        Assert.Equal(8, await check.IntegrationJobs.CountAsync(x => x.TenantId == tenant.Id));
        Assert.Contains(await new PanelNotificationService(check, fixture.TimeProvider).NewOrdersAsync(tenant.Id, Guid.CreateVersion7(), CancellationToken.None), x => x.ClientKey == note.ClientKey);
    }

    // (b) and finding 5: the order and return reads ended without success and no job reports a success at the end; the
    // scheduler's sweep still writes the note, once, naming what failed (the reviewer's probe: no "okundu" for them).
    [PostgreSqlFact]
    public async Task FailedReadsAreNamedAndTheSweepWritesTheNoteOnce()
    {
        var (tenant, connection) = await SeedAsync("PAZARAMA");
        var activatedAt = DateTimeOffset.UtcNow.AddMinutes(-20);
        var disabledAt = activatedAt.AddDays(-10);
        await SeedPauseAsync(tenant.Id, connection.Id, 2, disabledAt, disabledAt, disabledAt, disabledAt, null);
        await SeedReadsAfterAsync(tenant.Id, connection.Id, questionsAt: DateTimeOffset.UtcNow, catchUpOpen: false, financeAt: null);
        var boot = $"{MarketplaceJobTypes.ActivationBootstrapPrefix}{connection.Id:N}:2:";
        await AddJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.PazaramaOrderRecoverySync, boot + "orders", JobStatus.Dead, activatedAt);
        await AddJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ReturnSync, boot + "returns", JobStatus.Dead, activatedAt);
        await AddJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.QuestionSync, $"{ReactivationCatchUpPolicy.ReadsPrefix}{connection.Id:N}:2:questions", JobStatus.Succeeded, activatedAt);
        await AddJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ShipmentAction, $"psv-ship-{Guid.NewGuid():N}", JobStatus.Blocked, disabledAt.AddDays(1), "CONNECTION_INACTIVE", disabledAt.AddDays(2));

        await SweepAsync(DateTimeOffset.UtcNow);
        await SweepAsync(DateTimeOffset.UtcNow);

        await using var check = fixture.CreateContext();
        var note = await check.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
        Assert.Equal((ReactivationCatchUpPolicy.FailedTitle, "WARNING"), (note.Title, note.Severity));
        Assert.StartsWith($"Pazarama bağlantısı {Day(disabledAt)} tarihinden beri pasifti; etkinleştirmeden sonraki okumalar: siparişler okunamadı (İşlem Takibi'nden yeniden başlatın); iadeler okunamadı (İşlem Takibi'nden yeniden başlatın); müşteri soruları okundu. Pasifken durdurulan 1 yazma işi (Paket Durumu Gönderimi: 1) kendiliğinden yeniden gönderilmez;", note.Message);
        Assert.DoesNotContain("siparişler okundu", note.Message);
    }

    // (c) and findings 2 and 3: the question catch-up is still open and no finance read completed after the activation,
    // although both activation jobs ended successfully. The note waits; a day after the activation it says what is still
    // running instead of "okundu".
    [PostgreSqlFact]
    public async Task RunningPartsHoldTheNoteForADayThenItSaysWhatIsStillRunning()
    {
        var (tenant, connection) = await SeedAsync("N11");
        var activatedAt = fixture.Now.AddHours(-2);
        var disabledAt = activatedAt.AddDays(-100);
        await SeedPauseAsync(tenant.Id, connection.Id, 6, disabledAt, disabledAt, disabledAt, disabledAt, disabledAt);
        await SeedReadsAfterAsync(tenant.Id, connection.Id, questionsAt: activatedAt.AddMinutes(5), catchUpOpen: true, financeAt: disabledAt.AddDays(-1));
        var boot = $"{MarketplaceJobTypes.ActivationBootstrapPrefix}{connection.Id:N}:6:";
        var reads = $"{ReactivationCatchUpPolicy.ReadsPrefix}{connection.Id:N}:6:";
        await AddJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.N11OrderRecoverySync, boot + "orders", JobStatus.Succeeded, activatedAt);
        await AddJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ReturnSync, boot + "returns", JobStatus.Succeeded, activatedAt);
        await AddJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.QuestionSync, reads + "questions", JobStatus.Succeeded, activatedAt);
        await AddJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.N11SettlementSync, reads + "finance", JobStatus.Succeeded, activatedAt);

        await SweepAsync(activatedAt.AddHours(1));
        Assert.Equal(0, await NoteCountAsync(tenant.Id));
        await SweepAsync(activatedAt.AddHours(25));

        await using (var check = fixture.CreateContext())
        {
            var note = await check.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
            Assert.Equal((ReactivationCatchUpPolicy.RunningTitle, "WARNING"), (note.Title, note.Severity));
            Assert.EndsWith("müşteri soruları hâlâ okunuyor; hakedişler sıradaki finans okumasında tamamlanacak.", note.Message);
            Assert.Contains($"siparişler {Day(activatedAt.AddMonths(-3))} sonrası okundu", note.Message);
            // The owner reads it; a later pass changes nothing while the rest still runs.
            await check.PanelNotifications.Where(x => x.Id == note.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.ReadAt, DateTimeOffset.UtcNow));
        }
        await SweepAsync(activatedAt.AddHours(26));

        // The question catch-up closes and a finance read completes: the same row turns final, unread again.
        await using (var db = fixture.CreateContext())
        {
            await db.SyncCursors.Where(x => x.TenantId == tenant.Id && x.ResourceType == MarketplaceQuestionService.CatchUpResource).ExecuteUpdateAsync(set => set.SetProperty(x => x.LastModifiedWatermark, (DateTimeOffset?)null));
            await db.SyncCursors.Where(x => x.TenantId == tenant.Id && x.ResourceType == "FINANCE").ExecuteUpdateAsync(set => set.SetProperty(x => x.LastSuccessAt, activatedAt.AddHours(27)));
        }
        await SweepAsync(activatedAt.AddHours(28));
        await SweepAsync(activatedAt.AddHours(29));
        await using var final = fixture.CreateContext();
        var row = await final.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
        Assert.Equal((ReactivationCatchUpPolicy.DoneTitle, "WARNING", (DateTimeOffset?)null), (row.Title, row.Severity, row.ReadAt));
        Assert.Contains($"müşteri soruları {Day(activatedAt.AddMonths(-3))} sonrası okundu", row.Message);
        Assert.EndsWith("; hakedişler okundu.", row.Message);
        Assert.DoesNotContain("hâlâ okunuyor", row.Message);
        Assert.NotNull((await final.SyncCursors.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ResourceType == ReactivationCatchUpPolicy.PauseResource)).LastSuccessAt);
    }

    // Finding 3 bound: still not finished a week after the activation, the note says so and is final.
    [PostgreSqlFact]
    public async Task AReadNeverFinishingIsNamedFinalAfterAWeek()
    {
        var (tenant, connection) = await SeedAsync("PAZARAMA");
        var activatedAt = fixture.Now.AddHours(-1);
        var disabledAt = activatedAt.AddDays(-20);
        await SeedPauseAsync(tenant.Id, connection.Id, 8, disabledAt, disabledAt, disabledAt, disabledAt, disabledAt);
        await SeedReadsAfterAsync(tenant.Id, connection.Id, questionsAt: activatedAt.AddMinutes(1), catchUpOpen: false, financeAt: null);
        var boot = $"{MarketplaceJobTypes.ActivationBootstrapPrefix}{connection.Id:N}:8:";
        await AddJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.PazaramaOrderRecoverySync, boot + "orders", JobStatus.Succeeded, activatedAt);
        await AddJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ReturnSync, boot + "returns", JobStatus.RetryScheduled, activatedAt);

        await SweepAsync(activatedAt.AddDays(8));
        await using var check = fixture.CreateContext();
        var note = await check.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
        Assert.Equal((ReactivationCatchUpPolicy.FailedTitle, "WARNING"), (note.Title, note.Severity));
        Assert.EndsWith("siparişler okundu; iadeler 7 gün içinde tamamlanmadı (İşlem Takibi'nden kontrol edin).", note.Message);
        Assert.NotNull((await check.SyncCursors.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ResourceType == ReactivationCatchUpPolicy.PauseResource)).LastSuccessAt);
    }

    // Re-review finding 1: an activation without a pause record (made before this release) is never announced; an
    // activation abandoned (the connection passive again) closes its record without a note.
    [PostgreSqlFact]
    public async Task NoPauseRecordOrAnAbandonedActivationGivesNoNote()
    {
        var (old, oldConnection) = await SeedAsync("TRENDYOL");
        var activatedAt = DateTimeOffset.UtcNow.AddDays(-3);
        await using (var db = fixture.CreateContext())
            await db.PlatformConnections.Where(x => x.Id == oldConnection.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.DisabledAt, activatedAt.AddDays(-30)));
        var boot = $"{MarketplaceJobTypes.ActivationBootstrapPrefix}{oldConnection.Id:N}:5:";
        await AddJobAsync(old.Id, oldConnection.Id, MarketplaceJobTypes.OrderRecoverySync, boot + "orders", JobStatus.Succeeded, activatedAt);
        var returns = await AddJobAsync(old.Id, oldConnection.Id, MarketplaceJobTypes.ReturnSync, boot + "returns", JobStatus.Leased, activatedAt);
        await RecordNoteAsync(old.Id, oldConnection.Id, returns);
        await SetJobStatusAsync(returns, JobStatus.Succeeded);
        await SweepAsync(DateTimeOffset.UtcNow);
        Assert.Equal(0, await NoteCountAsync(old.Id));

        var (abandoned, abandonedConnection) = await SeedAsync("PTTAVM");
        var disabledAt = DateTimeOffset.UtcNow.AddDays(-9);
        await SeedPauseAsync(abandoned.Id, abandonedConnection.Id, 2, disabledAt, disabledAt, disabledAt, null, null);
        await AddJobAsync(abandoned.Id, abandonedConnection.Id, MarketplaceJobTypes.PttAvmOrderRecoverySync, $"{MarketplaceJobTypes.ActivationBootstrapPrefix}{abandonedConnection.Id:N}:2:orders", JobStatus.Succeeded, DateTimeOffset.UtcNow.AddHours(-1));
        await SetStatusAsync(abandonedConnection.Id, "DISABLED");
        await SweepAsync(DateTimeOffset.UtcNow);
        Assert.Equal(0, await NoteCountAsync(abandoned.Id));
        await using var check = fixture.CreateContext();
        Assert.NotNull((await check.SyncCursors.AsNoTracking().SingleAsync(x => x.TenantId == abandoned.Id && x.ResourceType == ReactivationCatchUpPolicy.PauseResource)).LastSuccessAt);
    }

    // Re-review finding 2: the sweep starts from the open pause records. Nothing pending: one query; an announced
    // activation (its record closed): one query; one still running within its first day: two.
    [PostgreSqlFact]
    public async Task TheSweepCostsOneQueryWhenNothingIsPending()
    {
        var (tenant, connection) = await SeedAsync("PTTAVM");
        Assert.Equal(1, await CountedSweepAsync(tenant.Id));

        var disabledAt = DateTimeOffset.UtcNow.AddDays(-5);
        await SeedPauseAsync(tenant.Id, connection.Id, 3, disabledAt, disabledAt, disabledAt, null, null);
        var boot = $"{MarketplaceJobTypes.ActivationBootstrapPrefix}{connection.Id:N}:3:";
        var orders = await AddJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.PttAvmOrderRecoverySync, boot + "orders", JobStatus.Leased, DateTimeOffset.UtcNow.AddMinutes(-5));
        Assert.Equal(2, await CountedSweepAsync(tenant.Id));

        await SetJobStatusAsync(orders, JobStatus.Succeeded);
        await SweepAsync(DateTimeOffset.UtcNow);
        Assert.Equal(1, await NoteCountAsync(tenant.Id));
        Assert.Equal(1, await CountedSweepAsync(tenant.Id));
    }

    private async Task<int> CountedSweepAsync(Guid tenantId)
    {
        var counter = new CommandCounter();
        await using var db = TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")).AddInterceptors(counter).Options);
        await ReactivationCatchUpNotice.SweepAsync(db, DateTimeOffset.UtcNow, CancellationToken.None, tenantId);
        return counter.Count;
    }

    private sealed class CommandCounter : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public int Count;

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Count);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Count);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    // Finding 5: the last two reads end at the same moment; each sees the other still leased and writes nothing. The
    // scheduler's sweep writes the note once.
    [PostgreSqlFact]
    public async Task TwoReadsEndingAtOnceStillLeaveExactlyOneNote()
    {
        var (tenant, connection) = await SeedAsync("PTTAVM");
        var activatedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        var disabledAt = activatedAt.AddDays(-5);
        await SeedPauseAsync(tenant.Id, connection.Id, 3, disabledAt, disabledAt, disabledAt, null, null);
        var boot = $"{MarketplaceJobTypes.ActivationBootstrapPrefix}{connection.Id:N}:3:";
        var orders = await AddJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.PttAvmOrderRecoverySync, boot + "orders", JobStatus.Leased, activatedAt);
        var returns = await AddJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ReturnSync, boot + "returns", JobStatus.Leased, activatedAt);
        await RecordNoteAsync(tenant.Id, connection.Id, orders);
        await RecordNoteAsync(tenant.Id, connection.Id, returns);
        await SetJobStatusAsync(orders, JobStatus.Succeeded);
        await SetJobStatusAsync(returns, JobStatus.Succeeded);
        Assert.Equal(0, await NoteCountAsync(tenant.Id));

        await SweepAsync(DateTimeOffset.UtcNow);
        await SweepAsync(DateTimeOffset.UtcNow);
        await using var check = fixture.CreateContext();
        var note = await check.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
        Assert.Equal(($"PttAVM bağlantısı {Day(disabledAt)} tarihinden beri pasifti; etkinleştirmeden sonraki okumalar: siparişler okundu; iadeler okundu.", ReactivationCatchUpPolicy.DoneTitle, "INFO"), (note.Message, note.Title, note.Severity));
    }

    // Finding 4: an open question or finance read of an activation never holds back the incremental order reads; an open
    // job under the activation-bootstrap prefix (the full order read) still does.
    [PostgreSqlFact]
    public async Task AnOpenActivationQuestionReadNeverDefersNewOrders()
    {
        var (tenant, connection) = await SeedAsync("PTTAVM");
        await AddJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.QuestionSync, $"{ReactivationCatchUpPolicy.ReadsPrefix}{connection.Id:N}:3:questions", JobStatus.RetryScheduled, DateTimeOffset.UtcNow);
        // Nor do the lists and the returns of its first import (FirstReads).
        await AddJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.PttAvmReferenceSync, $"{MarketplaceJobTypes.ActivationBootstrapPrefix}{connection.Id:N}:3:categories", JobStatus.Pending, DateTimeOffset.UtcNow);
        await AddJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ReturnSync, $"{MarketplaceJobTypes.ActivationBootstrapPrefix}{connection.Id:N}:3:returns", JobStatus.Pending, DateTimeOffset.UtcNow);
        var order = Remote("PTT-PSV0001-291126", "PSV-NOTICE", DateTimeOffset.UtcNow.AddMinutes(-4), "Created", (1m, 0m, 0m, 0m, 0m));
        var payload = JsonSerializer.Serialize(new { connectionId = connection.Id, externalOrderId = order.ExternalOrderId });
        await using (var db = fixture.CreateContext())
        {
            var result = await new MarketplaceJobProcessor(db, null!, null!, null!, null!, new SingleOrderPort(order), null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider)
                .ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.PttAvmOrderSync, payload, "psv-order", CancellationToken.None);
            Assert.True(result.Succeeded, result.ErrorSummary);
        }
        await AddJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.PttAvmOrderRecoverySync, $"{MarketplaceJobTypes.ActivationBootstrapPrefix}{connection.Id:N}:3:orders", JobStatus.RetryScheduled, DateTimeOffset.UtcNow);
        await using (var db = fixture.CreateContext())
        {
            var result = await new MarketplaceJobProcessor(db, null!, null!, null!, null!, new SingleOrderPort(order), null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider)
                .ProcessAsync(tenant.Id, connection.Id, MarketplaceJobTypes.PttAvmOrderSync, payload, "psv-order-2", CancellationToken.None);
            Assert.Equal("INITIAL_SYNC_PENDING", result.ErrorCode);
        }
    }

    private async Task SeedPauseAsync(Guid tenantId, Guid connectionId, long version, DateTimeOffset disabledAt, DateTimeOffset? orders, DateTimeOffset? returns, DateTimeOffset? questions, DateTimeOffset? payouts)
    {
        await using var db = fixture.CreateContext();
        await db.PlatformConnections.Where(x => x.Id == connectionId).ExecuteUpdateAsync(set => set.SetProperty(x => x.DisabledAt, disabledAt));
        db.SyncCursors.Add(new SyncCursor
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = connectionId,
            ResourceType = ReactivationCatchUpPolicy.PauseResource,
            Version = 1,
            OpaqueCursor = ReactivationCatchUpPolicy.Serialize(new ReactivationPause(version, disabledAt, orders, returns, questions, payouts))
        });
        await db.SaveChangesAsync();
    }

    // The question and finance reads after the activation as their own cursors keep them.
    private async Task SeedReadsAfterAsync(Guid tenantId, Guid connectionId, DateTimeOffset? questionsAt, bool catchUpOpen, DateTimeOffset? financeAt)
    {
        await using var db = fixture.CreateContext();
        db.MarketplaceQuestionSyncStates.Add(new MarketplaceQuestionSyncState { TenantId = tenantId, ConnectionId = connectionId, HistoryImported = true, ProgressStatus = "IDLE", LastSuccessAt = questionsAt });
        if (catchUpOpen) db.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ResourceType = MarketplaceQuestionService.CatchUpResource, LastModifiedWatermark = fixture.Now.AddDays(-90), OpaqueCursor = "1", Version = 1 });
        if (financeAt is not null) db.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ResourceType = "FINANCE", LastSuccessAt = financeAt, Version = 1 });
        await db.SaveChangesAsync();
    }

    private async Task SweepAsync(DateTimeOffset now)
    {
        await using var db = fixture.CreateContext();
        await ReactivationCatchUpNotice.SweepAsync(db, now, CancellationToken.None);
    }

    private async Task SetJobStatusAsync(Guid jobId, JobStatus status)
    {
        await using var db = fixture.CreateContext();
        await db.IntegrationJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, status));
    }

    private async Task<int> NoteCountAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        return await db.PanelNotifications.CountAsync(x => x.TenantId == tenantId);
    }

    private sealed class SingleOrderPort(RemoteOrder order) : IOrderPort
    {
        public Task<AdapterResult<AdapterPageResult<RemoteOrder>>> PollAsync(AdapterContext context, OrderPollWindow window, AdapterPageRequest page, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOrder>> GetAsync(AdapterContext context, string externalOrderId, CancellationToken cancellationToken) => Task.FromResult(AdapterResult<RemoteOrder>.Success(order, null));
        public Task<AdapterResult<PackageActionResult>> ExecutePackageActionAsync(AdapterContext context, PackageActionCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<IReadOnlyList<RemoteCargoCompany>>> GetChangeableCargoCompaniesAsync(AdapterContext context, string externalPackageId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<IReadOnlyList<RemotePackageableLine>>> GetPackageableLineItemsAsync(AdapterContext context, string externalLineItemId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<CreateOrderPackageResult>> CreateOrderPackageAsync(AdapterContext context, CreateOrderPackageCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<bool>> CreateCommonLabelAsync(AdapterContext context, CommonLabelRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<CommonLabelDocument>> GetCommonLabelAsync(AdapterContext context, string cargoTrackingNumber, CancellationToken cancellationToken, string format = "ZPL") => throw new NotSupportedException();
        public Task<AdapterResult<StageTestOrderResult>> CreateStageTestOrderAsync(AdapterContext context, string barcode, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    // Gap 1: the question read after a long pause reads from a day before its last success, in Trendyol's two-week windows,
    // over as many runs as it takes, then goes back to its live window.
    [PostgreSqlFact]
    public async Task TheQuestionReadCatchesUpFromItsLastSuccessInTwoWeekWindows()
    {
        var (tenant, connection) = await SeedAsync("TRENDYOL");
        var now = new DateTimeOffset(2026, 11, 29, 9, 0, 0, TimeSpan.Zero);
        await using (var db = fixture.CreateContext())
        {
            db.MarketplaceQuestionSyncStates.Add(new MarketplaceQuestionSyncState { TenantId = tenant.Id, ConnectionId = connection.Id, HistoryImported = true, HistoryStartedAt = now.AddMonths(-6), ProgressStatus = "IDLE", LastSuccessAt = now.AddDays(-40) });
            await db.SaveChangesAsync();
        }
        var port = new RecordingQuestionPort();
        for (var run = 0; run < 3; run++)
            await SyncQuestionsAsync(tenant.Id, connection.Id, port, now);

        Assert.Equal(15, port.Requests.Count);
        Assert.Equal(now.AddDays(-41), port.Requests.Min(x => x.StartDate));
        Assert.All(port.Requests, x => Assert.True(x.EndDate - x.StartDate <= TimeSpan.FromDays(14)));
        var windows = port.Requests.Select(x => (x.StartDate, x.EndDate)).Distinct().OrderBy(x => x.StartDate).ToList();
        Assert.Equal(3, windows.Count);
        Assert.Equal(now, windows[^1].EndDate);
        Assert.All(windows.Zip(windows.Skip(1)), pair => Assert.Equal(pair.First.EndDate, pair.Second.StartDate));
        await using (var db = fixture.CreateContext())
        {
            var cursor = await db.SyncCursors.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ResourceType == MarketplaceQuestionService.CatchUpResource);
            Assert.Null(cursor.LastModifiedWatermark);
            Assert.Equal(now, cursor.LastSuccessAt);
        }

        // Caught up: the next run reads its live window again.
        port.Requests.Clear();
        await SyncQuestionsAsync(tenant.Id, connection.Id, port, now);
        Assert.All(port.Requests, x => Assert.Equal((now.AddDays(-14), now), (x.StartDate!.Value, x.EndDate!.Value)));
    }

    // Gap 2: a Hepsiburada finance read whose last success is older than its 60 days goes back to it (at most 180 days).
    [PostgreSqlFact]
    public async Task AHepsiburadaFinanceReadAfterAGapGoesBackToItsLastSuccess()
    {
        var (tenant, connection) = await SeedAsync("HEPSIBURADA");
        var now = new DateTimeOffset(2026, 11, 29, 9, 0, 0, TimeSpan.Zero);
        await using (var db = fixture.CreateContext())
        {
            db.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = "FINANCE", LastSuccessAt = now.AddDays(-100) });
            await db.SaveChangesAsync();
        }
        var port = new RecordingFinancePort();
        await using (var db = fixture.CreateContext())
        {
            var handler = new MarketplaceHub.Infrastructure.Jobs.Handlers.HepsiburadaFinanceSyncJobHandler(db, port, new FixedClock(now), new ConfigurationBuilder().Build());
            var outcome = await handler.HandleAsync(new JobRequest(tenant.Id, connection.Id, MarketplaceJobTypes.HepsiburadaFinanceSync, "{}", "psv-finance", null), CancellationToken.None);
            Assert.True(outcome.Result.Succeeded, outcome.Result.ErrorSummary);
        }
        Assert.Equal(now.AddDays(-101), port.Windows.Min(x => x.Start));
        Assert.All(port.Windows, x => Assert.True(x.End - x.Start < TimeSpan.FromDays(30)));
    }

    // Gap 5: an automatic delivery retry stopped because the marketplace connection is passive sends nothing and does not
    // use one of the five automatic attempts. Before, the attempt was counted first and the skip recorded after it.
    [PostgreSqlFact]
    public async Task ADeliveryRetryStoppedByAPassiveConnectionUsesNoAttempt()
    {
        var seed = await SeedInvoiceAsync();
        await using (var db = fixture.CreateContext())
        {
            var processor = InvoicingJobProcessorGraph.Create(db, null!, null!, null!, fixture.TimeProvider,
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true", ["FeatureFlags:InvoiceMarketplaceDeliveryWrites"] = "true" }).Build(),
                new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider());
            Assert.True((await processor.ProcessAsync(seed.TenantId, null, InvoicingJobTypes.InvoiceDueScan, "{}", "psv-invoice-scan", CancellationToken.None)).Succeeded);
        }
        await using var check = fixture.CreateContext();
        var invoice = await check.Invoices.AsNoTracking().SingleAsync(x => x.Id == seed.InvoiceId);
        Assert.Equal(InvoiceMarketplaceAutoDeliveryPolicy.ConnectionNotLiveCode, invoice.LastErrorCode);
        Assert.Equal(0, invoice.DeliveryRetryAttempts);
        Assert.Null(invoice.DeliveryRetryNextAt);
        // Only the earlier, dead delivery job: nothing new was queued.
        Assert.Equal(1, await check.IntegrationJobs.CountAsync(x => x.TenantId == seed.TenantId && x.JobType == InvoicingJobTypes.MarketplaceDelivery));
    }

    private async Task<(Guid TenantId, Guid InvoiceId)> SeedInvoiceAsync()
    {
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"psv-inv-{Guid.NewGuid():N}"[..30], DisplayName = "psv-invoice", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var marketplace = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "PRODUCTION", DisplayName = "Trendyol", ExternalStoreId = $"s-{Guid.NewGuid():N}", Status = "DISABLED", DisabledAt = now.AddDays(-2), ApiVersion = "V1", SettingsJson = "{\"externalWritesEnabled\":true}" };
        var provider = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL_EFATURAM", Environment = "PRODUCTION", DisplayName = "E-Faturam", ExternalStoreId = $"e-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "1.0.0" };
        var profile = new LegalEntityProfile { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "profile", ProtectedTaxId = "protected", MaskedTaxId = "E-Faturam", AddressSnapshotJson = "{}", ContactSnapshotJson = "{}", Status = "ACTIVE", CreatedAt = now, UpdatedAt = now };
        var policy = new InvoicePolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProviderConnectionId = provider.Id, TriggerState = "MANUAL_CONFIRMED", PackageScope = "SHIPMENT_PACKAGE", DueRule = "IMMEDIATE", RoundingRule = "LINE_HALF_AWAY_FROM_ZERO", AdjustmentRule = "REJECT_OVER_ONE_KURUS", CreatedAt = now, UpdatedAt = now };
        var order = new Order { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = marketplace.Id, ExternalOrderId = "psv-inv-order", OrderNumber = "PSV-INV-1", Currency = "TRY", GrossAmount = 120m, NetAmount = 120m, OrderedAt = now.AddDays(-3), LastRemoteModifiedAt = now.AddDays(-3), CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "DELIVERED", CreatedAt = now, UpdatedAt = now, Version = 1 }.Derived();
        var package = new ShipmentPackage { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = marketplace.Id, OrderId = order.Id, ExternalPackageId = "psv-inv-package", GrossAmount = 120m, NetAmount = 120m, Status = ShipmentPackageStatus.Delivered, RawStatus = "Delivered", StatusOccurredAt = now.AddDays(-1), MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.NotInvoiced, CreatedAt = now, UpdatedAt = now, Version = 1 };
        var invoice = new Invoice { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = order.Id, OrderFiscalGuarded = true, ProviderConnectionId = provider.Id, LegalEntityProfileId = profile.Id, InvoicePolicyId = policy.Id, InvoiceType = "EARSIVFATURA", SequencePurpose = "SALE", Status = InvoiceStatus.Accepted, Currency = "TRY", TaxExclusiveTotal = 100m, TaxTotal = 20m, PayableTotal = 120m, Note = InvoiceAmounts.TurkishInvoiceNote(120m), IdempotencyKey = $"psv-inv:{Guid.NewGuid():N}", ExternalReference = $"remote-{Guid.NewGuid():N}", InvoiceNumber = $"GIB2026{Random.Shared.NextInt64(100_000_000, 999_999_999)}", IssuedAt = now.AddDays(-3), CreatedAt = now.AddDays(-3), UpdatedAt = now.AddHours(-1), Version = 1 };
        var asset = new FileAsset { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Classification = "INVOICE_DOCUMENT", RelativePath = "psv/invoice.pdf", MimeType = "application/pdf", SizeBytes = 10, Sha256 = new string('B', 64), Status = "ACTIVE", CreatedAt = now };
        var document = new InvoiceDocument { Id = Guid.CreateVersion7(), TenantId = tenant.Id, InvoiceId = invoice.Id, DocumentType = "PDF", FileAssetId = asset.Id, Sha256 = asset.Sha256, PermanentUrl = "https://documents.example.test/psv.pdf", CreatedAt = now };
        // The earlier delivery job used up its retries without sending: the retry needs a delivery.
        var deadDelivery = new IntegrationJob { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = marketplace.Id, JobType = InvoicingJobTypes.MarketplaceDelivery, PayloadJson = JsonSerializer.Serialize(new { invoiceId = invoice.Id }), PayloadVersion = 1, PayloadHash = "psv", JobDedupKey = $"{InvoicingJobTypes.MarketplaceDelivery}:{invoice.Id}:after-document", EffectIdempotencyKey = $"{InvoicingJobTypes.MarketplaceDelivery}:{invoice.Id}:after-document", Status = JobStatus.Dead, AvailableAt = now.AddYears(5), CorrelationId = "psv-dead", CreatedAt = now.AddDays(-2), CompletedAt = now.AddDays(-2), Version = 1 }.Stamped();
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        seededTenants.Add(tenant.Id);
        db.PlatformConnections.AddRange(marketplace, provider);
        db.LegalEntityProfiles.Add(profile);
        db.InvoicePolicies.Add(policy);
        db.Orders.Add(order);
        db.ShipmentPackages.Add(package);
        db.Invoices.Add(invoice);
        db.FileAssets.Add(asset);
        db.InvoiceDocuments.Add(document);
        db.IntegrationJobs.Add(deadDelivery);
        await db.SaveChangesAsync();
        return (tenant.Id, invoice.Id);
    }

    private async Task RecordNoteAsync(Guid tenantId, Guid connectionId, Guid jobId)
    {
        await using var db = fixture.CreateContext();
        await Processor(db).RecordReactivationCatchUpAsync(tenantId, connectionId, jobId, bootstrapJob: true);
    }

    private async Task SyncQuestionsAsync(Guid tenantId, Guid connectionId, IQuestionPort port, DateTimeOffset now)
    {
        await using var db = fixture.CreateContext();
        var result = await new MarketplaceQuestionService(db, port, new FixedClock(now), Microsoft.Extensions.Logging.Abstractions.NullLogger<MarketplaceQuestionService>.Instance)
            .SyncConnectionAsync(tenantId, connectionId, null, CancellationToken.None);
        Assert.Null(result.Error);
    }

    private async Task<Guid> AddJobAsync(Guid tenantId, Guid connectionId, string jobType, string dedupKey, JobStatus status, DateTimeOffset createdAt, string? errorCode = null, DateTimeOffset? completedAt = null)
    {
        var job = new IntegrationJob
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = connectionId,
            JobType = jobType,
            PayloadJson = JsonSerializer.Serialize(new { connectionId }),
            PayloadVersion = 1,
            PayloadHash = "psv",
            JobDedupKey = dedupKey,
            EffectIdempotencyKey = dedupKey,
            Status = status,
            // Far in the future, so a worker test sharing the database never takes these jobs.
            AvailableAt = createdAt.AddYears(5),
            LeaseExpiresAt = status == JobStatus.Leased ? createdAt.AddYears(5) : null,
            LastErrorCode = errorCode,
            CorrelationId = "psv",
            CreatedAt = createdAt,
            CompletedAt = completedAt,
            Version = 1
        }.Stamped();
        await using var db = fixture.CreateContext();
        db.IntegrationJobs.Add(job);
        await db.SaveChangesAsync();
        return job.Id;
    }

    private static string Day(DateTimeOffset value) => value.ToOffset(TurkeyClock.Offset).ToString("dd.MM.yyyy", System.Globalization.CultureInfo.InvariantCulture);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class RecordingQuestionPort : IQuestionPort
    {
        public List<QuestionPollRequest> Requests { get; } = [];

        public Task<AdapterResult<MarketplaceQuestionPage>> ListQuestionsAsync(AdapterContext context, QuestionPollRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(AdapterResult<MarketplaceQuestionPage>.Success(new([], request.Page, 0, 0)));
        }

        public Task<AdapterResult<RemoteMarketplaceQuestion>> GetQuestionAsync(AdapterContext context, string questionId, string kind, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteQuestionAnswerResult>> AnswerQuestionAsync(AdapterContext context, string questionId, string kind, string answer, CancellationToken cancellationToken) => throw new NotSupportedException();
        public QuestionReportCapability ReportCapability(string platformCode) => QuestionReportCapability.Unsupported(platformCode, "test", null);
        public Task<AdapterResult<RemoteQuestionReportResult>> ReportQuestionAsync(AdapterContext context, string questionId, string kind, RemoteQuestionReport report, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class RecordingFinancePort : IHepsiburadaFinancePort
    {
        public List<(DateTimeOffset Start, DateTimeOffset End)> Windows { get; } = [];

        public Task<AdapterResult<RemoteFinanceRecordPage>> GetFinanceRecordsAsync(AdapterContext context, string status, bool byDueDate, DateTimeOffset start, DateTimeOffset end, int offset, CancellationToken cancellationToken)
        {
            Windows.Add((start, end));
            return Task.FromResult(AdapterResult<RemoteFinanceRecordPage>.Success(new RemoteFinanceRecordPage([], 0)));
        }
    }

    private async Task<decimal[]> OnHandAsync(params Guid[] itemIds)
    {
        await using var db = fixture.CreateContext();
        var rows = await db.InventoryItems.AsNoTracking().Where(x => itemIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.OnHand);
        return itemIds.Select(id => rows[id]).ToArray();
    }

    private async Task RunAsync(Guid tenantId, Guid connectionId, bool bootstrap, string payload, IReadOnlyList<RemoteOrder> orders)
    {
        await using var db = fixture.CreateContext();
        var processor = Processor(db);
        processor.BeginNewOrderNotices(bootstrap, payload);
        await processor.UpsertOrders(tenantId, connectionId, orders, CancellationToken.None);
        await processor.RecordNewOrderNoticesAsync(tenantId);
    }

    private MarketplaceJobProcessor Processor(AppDbContext db) =>
        new(db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);

    // An invented one-line, one-package order in the package statuses Pazarama's mapper uses.
    private static RemoteOrder Remote(string number, string sku, DateTimeOffset orderedAt, string status, (decimal Allocated, decimal Cancelled, decimal Shipped, decimal Delivered, decimal Returned) allocation, decimal cancelled = 0m, DateTimeOffset? modifiedAt = null)
    {
        var modified = modifiedAt ?? orderedAt;
        return new RemoteOrder(number, number, orderedAt, modified, "TRY", 100m, 0m, 100m, "{}", "{}", "{}",
            [new RemoteOrderLine($"{number}-1", sku, null, "Deneme Ürünü", 1m, 100m, 20m, status, CancelledQuantity: cancelled)],
            [new RemotePackage($"pkg-{number}", null, status, modified, null, null, [new RemotePackageAllocation($"{number}-1", allocation.Allocated, allocation.Cancelled, allocation.Shipped, allocation.Delivered, allocation.Returned)], 100m, 0m, 100m)],
            "{}");
    }

    private async Task<Guid> AddStockedVariantAsync(Guid tenantId, string sku, decimal onHand)
    {
        var now = fixture.Now;
        await using var db = fixture.CreateContext();
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenantId, Title = sku, Description = "", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenantId, ProductId = product.Id, Sku = sku, SkuNormalized = CatalogKeyNormalizer.Key(sku), OptionSignature = sku, CreatedAt = now, UpdatedAt = now };
        var item = new InventoryItem { Id = Guid.CreateVersion7(), TenantId = tenantId, VariantId = variant.Id, LocationCode = "MAIN", OnHand = onHand, Available = onHand };
        db.Products.Add(product);
        db.ProductVariants.Add(variant);
        db.InventoryItems.Add(item);
        await db.SaveChangesAsync();
        return item.Id;
    }

    private async Task SetStatusAsync(Guid connectionId, string status)
    {
        await using var db = fixture.CreateContext();
        var connection = await db.PlatformConnections.SingleAsync(x => x.Id == connectionId);
        if (status == "DISABLED") connection.DisabledAt = fixture.Now;
        connection.Status = status;
        connection.Version++;
        await db.SaveChangesAsync();
    }

    // A store in normal running: an older order, and an order read that has completed (ORDERS_HOT with LastSuccessAt).
    private async Task CaughtUpStoreAsync(Guid tenantId, Guid connectionId)
    {
        var then = fixture.Now.AddDays(-30);
        await using var db = fixture.CreateContext();
        db.Orders.Add(new Order { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ExternalOrderId = $"old-{Guid.NewGuid():N}", OrderNumber = "OLD-0001", Currency = "TRY", OrderedAt = then, LastRemoteModifiedAt = then, CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "DELIVERED", CreatedAt = then, UpdatedAt = then, Version = 1 }.Derived());
        db.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, ResourceType = NewOrderNoticePolicy.CaughtUpCursor, LastAttemptAt = then, LastSliceAt = then, LastSuccessAt = then });
        await db.SaveChangesAsync();
    }

    private async Task<(Tenant Tenant, PlatformConnection Connection)> SeedAsync(string platformCode)
    {
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"psv-{Guid.NewGuid():N}", DisplayName = "passive-reactivation", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platformCode, Environment = "PRODUCTION", DisplayName = platformCode, ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}" };
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        await db.SaveChangesAsync();
        seededTenants.Add(tenant.Id);
        return (tenant, connection);
    }

    // The tenants this test seeded. Their jobs (dead, blocked, retrying on purpose) are removed afterwards, so the
    // database-wide passes other tests run (the job failure alerts, the catch-up sweep) never meet them.
    private readonly List<Guid> seededTenants = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (seededTenants.Count == 0) return;
        await using var db = fixture.CreateContext();
        var jobIds = await db.IntegrationJobs.Where(row => seededTenants.Contains(row.TenantId)).Select(row => row.Id).ToListAsync();
        await db.JobAttempts.Where(row => seededTenants.Contains(row.TenantId) || jobIds.Contains(row.JobId)).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(row => seededTenants.Contains(row.TenantId)).ExecuteDeleteAsync();
        await db.SyncCursors.Where(row => seededTenants.Contains(row.TenantId) && row.ResourceType == ReactivationCatchUpPolicy.PauseResource).ExecuteDeleteAsync();
    }
}
