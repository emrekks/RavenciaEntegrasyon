using MarketplaceHub.Infrastructure.Jobs.Handlers;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A connection made active again after a pause (owner, 29 Nov 2026): how far each read goes back, and the bell note.
public sealed class ReactivationCatchUpPolicyTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 29, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_finance_read_goes_back_to_its_last_success_after_a_gap_but_never_past_180_days()
    {
        Assert.Equal(Now.AddDays(-60), FinanceGapPolicy.Since(Now, 60, null));
        Assert.Equal(Now.AddDays(-60), FinanceGapPolicy.Since(Now, 60, Now.AddHours(-6)));
        Assert.Equal(Now.AddDays(-101), FinanceGapPolicy.Since(Now, 60, Now.AddDays(-100)));
        Assert.Equal(Now.AddDays(-180), FinanceGapPolicy.Since(Now, 60, Now.AddDays(-400)));
    }

    [Fact]
    public void The_question_read_catches_up_from_its_last_success_in_windows_trendyol_accepts()
    {
        var liveStart = Now.AddDays(-14);
        Assert.Null(MarketplaceQuestionService.CatchUpStart("TRENDYOL", Now.AddMinutes(-5), liveStart, Now));
        Assert.Null(MarketplaceQuestionService.CatchUpStart("TRENDYOL", null, liveStart, Now));
        Assert.Equal(Now.AddDays(-41), MarketplaceQuestionService.CatchUpStart("TRENDYOL", Now.AddDays(-40), liveStart, Now));
        // Never past the panel's question history: three months, Hepsiburada one.
        Assert.Equal(Now.AddMonths(-3), MarketplaceQuestionService.CatchUpStart("N11", Now.AddDays(-200), liveStart, Now));
        Assert.Equal(Now.AddMonths(-1), MarketplaceQuestionService.CatchUpStart("HEPSIBURADA", Now.AddDays(-200), Now.AddDays(-7), Now));

        var windows = MarketplaceQuestionService.CatchUpWindows("TRENDYOL", Now.AddDays(-41), Now);
        Assert.Equal(3, windows.Count);
        Assert.All(windows, window => Assert.True(window.End - window.Start <= TimeSpan.FromDays(14)));
        Assert.Equal((Now.AddDays(-41), Now), (windows[0].Start, windows[^1].End));
        Assert.Equal([(Now.AddDays(-41), Now)], MarketplaceQuestionService.CatchUpWindows("PAZARAMA", Now.AddDays(-41), Now));
    }

    [Fact]
    public void The_n11_history_read_walks_again_once_after_a_gap_longer_than_its_list()
    {
        var lookback = new DateOnly(2026, 10, 15);
        var before = Now.AddDays(-100);
        Assert.True(N11SettlementSyncJobHandler.RewalkAfterGap(before, lookback, before));
        Assert.True(N11SettlementSyncJobHandler.RewalkAfterGap(before, lookback, null));
        // A slice of the walk ran since: not started again.
        Assert.False(N11SettlementSyncJobHandler.RewalkAfterGap(before, lookback, Now));
        // No gap.
        Assert.False(N11SettlementSyncJobHandler.RewalkAfterGap(Now.AddHours(-6), lookback, Now.AddHours(-6)));
        Assert.False(N11SettlementSyncJobHandler.RewalkAfterGap(null, lookback, null));
    }

    private static CatchUpPart Part(string platform, CatchUpDataKind kind, CatchUpReadState state, DateTimeOffset pauseStart) =>
        new(kind, state, pauseStart, ReactivationCatchUpPolicy.OldestReadable(platform, kind, Now));

    // (a) Every read ended successfully; the pause was longer than three of the lookbacks.
    [Fact]
    public void The_note_of_a_finished_catch_up_names_what_was_read_what_no_read_reaches_and_the_stopped_writes()
    {
        var pause = new DateTimeOffset(2026, 7, 1, 9, 0, 0, TimeSpan.Zero);
        var parts = new[] { CatchUpDataKind.Orders, CatchUpDataKind.Returns, CatchUpDataKind.Questions, CatchUpDataKind.Payouts }
            .Select(kind => Part("TRENDYOL", kind, CatchUpReadState.Read, pause)).ToList();
        var stopped = new[] { new StoppedWriteGroup("Paket Durumu Gönderimi", 2), new StoppedWriteGroup("Fatura Gönderimi", 1) };

        Assert.Equal("Trendyol bağlantısı 01.07.2026 tarihinden beri pasifti; etkinleştirmeden sonraki okumalar: "
            + "siparişler 29.08.2026 sonrası okundu, 01.07.2026–29.08.2026 arası okunamadı (bu okuma 29.08.2026 öncesine gidemiyor; pazaryeri panelinden kontrol edin); "
            + "iadeler 29.08.2026 sonrası okundu, 01.07.2026–29.08.2026 arası okunamadı (bu okuma 29.08.2026 öncesine gidemiyor; pazaryeri panelinden kontrol edin); "
            + "müşteri soruları 29.08.2026 sonrası okundu, 01.07.2026–29.08.2026 arası okunamadı (bu okuma 29.08.2026 öncesine gidemiyor; pazaryeri panelinden kontrol edin); "
            + "hakedişler okundu. "
            + "Pasifken durdurulan 3 yazma işi (Paket Durumu Gönderimi: 2, Fatura Gönderimi: 1) kendiliğinden yeniden gönderilmez; "
            + "İşlem Takibi'nde Durduruldu durumunda CONNECTION_INACTIVE koduyla listelenen bu işleri elle Tekrar Gönder ile gönderin (listede aynı pazaryerinin başka mağazalarının ya da daha eski dönemlerin işleri de görünebilir).",
            ReactivationCatchUpPolicy.Message("Trendyol", parts, stopped));
        Assert.Equal((ReactivationCatchUpPolicy.DoneTitle, PanelNotificationSeverities.Warning), (ReactivationCatchUpPolicy.Title(parts), ReactivationCatchUpPolicy.Severity(parts, stopped)));

        // A short pause, everything read, nothing stopped: information.
        var shortPause = Now.AddDays(-10);
        var covered = new[] { CatchUpDataKind.Orders, CatchUpDataKind.Returns, CatchUpDataKind.Questions, CatchUpDataKind.Payouts }
            .Select(kind => Part("HEPSIBURADA", kind, CatchUpReadState.Read, shortPause)).ToList();
        Assert.Equal("Hepsiburada bağlantısı 19.11.2026 tarihinden beri pasifti; etkinleştirmeden sonraki okumalar: siparişler okundu; iadeler okundu; müşteri soruları okundu; hakedişler okundu.",
            ReactivationCatchUpPolicy.Message("Hepsiburada", covered, []));
        Assert.Equal((ReactivationCatchUpPolicy.DoneTitle, PanelNotificationSeverities.Info), (ReactivationCatchUpPolicy.Title(covered), ReactivationCatchUpPolicy.Severity(covered, [])));
    }

    // (b) A read failed and (c) parts still running: never "okundu" for them, a warning, and a title that does not say done.
    [Fact]
    public void A_failed_or_running_read_is_named_as_such()
    {
        var pause = Now.AddDays(-10);
        var failed = new[]
        {
            Part("PAZARAMA", CatchUpDataKind.Orders, CatchUpReadState.Failed, pause),
            Part("PAZARAMA", CatchUpDataKind.Returns, CatchUpReadState.Failed, pause),
            Part("PAZARAMA", CatchUpDataKind.Questions, CatchUpReadState.Read, pause),
            Part("PAZARAMA", CatchUpDataKind.Payouts, CatchUpReadState.Running, pause)
        };
        Assert.Equal("Pazarama bağlantısı 19.11.2026 tarihinden beri pasifti; etkinleştirmeden sonraki okumalar: siparişler okunamadı (İşlem Takibi'nden yeniden başlatın); iadeler okunamadı (İşlem Takibi'nden yeniden başlatın); müşteri soruları okundu; hakedişler sıradaki finans okumasında tamamlanacak.",
            ReactivationCatchUpPolicy.Message("Pazarama", failed, []));
        Assert.Equal((ReactivationCatchUpPolicy.FailedTitle, PanelNotificationSeverities.Warning), (ReactivationCatchUpPolicy.Title(failed), ReactivationCatchUpPolicy.Severity(failed, [])));

        var running = new[] { Part("N11", CatchUpDataKind.Orders, CatchUpReadState.Read, pause), Part("N11", CatchUpDataKind.Questions, CatchUpReadState.Running, pause) };
        Assert.Equal("N11 bağlantısı 19.11.2026 tarihinden beri pasifti; etkinleştirmeden sonraki okumalar: siparişler okundu; müşteri soruları hâlâ okunuyor.", ReactivationCatchUpPolicy.Message("N11", running, []));
        Assert.Equal((ReactivationCatchUpPolicy.RunningTitle, PanelNotificationSeverities.Warning), (ReactivationCatchUpPolicy.Title(running), ReactivationCatchUpPolicy.Severity(running, [])));
    }

    // Pazarama's finance read asks only about orders the panel holds: it reaches no further than the order read.
    [Fact]
    public void Payouts_reach_as_far_as_their_read_does()
    {
        Assert.Equal(Now.AddMonths(-3), ReactivationCatchUpPolicy.OldestReadable("PAZARAMA", CatchUpDataKind.Payouts, Now));
        Assert.Equal(Now.AddDays(-180), ReactivationCatchUpPolicy.OldestReadable("HEPSIBURADA", CatchUpDataKind.Payouts, Now));
        Assert.Null(ReactivationCatchUpPolicy.OldestReadable("TRENDYOL", CatchUpDataKind.Payouts, Now));
        Assert.Null(ReactivationCatchUpPolicy.OldestReadable("N11", CatchUpDataKind.Payouts, Now));
    }

    [Fact]
    public void The_note_links_to_the_stopped_write_jobs_or_else_to_the_connection()
    {
        var connectionId = Guid.Parse("0196a1b2-0000-7000-8000-000000000001");
        Assert.Equal("/jobs?yon=yazma&statu=BLOCKED&aralik=tum&ara=CONNECTION_INACTIVE&platform=trendyol", ReactivationCatchUpPolicy.Href(connectionId, "TRENDYOL", 2));
        Assert.Equal($"/integrations?baglanti={connectionId}", ReactivationCatchUpPolicy.Href(connectionId, "TRENDYOL", 0));
        Assert.True(PanelNotificationPolicy.IsServerKey(ReactivationCatchUpPolicy.ClientKey(connectionId, 7)));
        Assert.Equal(7, ReactivationCatchUpNotice.VersionOf($"activation-bootstrap:{connectionId:N}:7:orders", connectionId));
        Assert.Equal(7, ReactivationCatchUpNotice.VersionOf($"activation-reads:{connectionId:N}:7:questions", connectionId));
        Assert.Null(ReactivationCatchUpNotice.VersionOf($"manual-initial-sync:{connectionId:N}:key:orders", connectionId));
        // Shopify and PTT AVM get no question or finance read; a test store gets no finance read.
        Assert.Empty(MarketplaceConnectionService.ActivationReads("PTTAVM", "PRODUCTION", connectionId));
        Assert.Equal(["questions"], MarketplaceConnectionService.ActivationReads("TRENDYOL", "SANDBOX", connectionId).Select(x => x.KeySuffix));
        Assert.Equal(["questions", "finance"], MarketplaceConnectionService.ActivationReads("PAZARAMA", "PRODUCTION", connectionId).Select(x => x.KeySuffix));
    }
}
