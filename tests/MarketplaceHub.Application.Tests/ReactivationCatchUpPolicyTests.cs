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

    [Fact]
    public void The_note_names_what_the_catch_up_covered_what_it_could_not_and_the_stopped_writes()
    {
        var activatedAt = Now;
        var pauseStart = new DateTimeOffset(2026, 7, 1, 9, 0, 0, TimeSpan.Zero);
        var coverage = ReactivationCatchUpPolicy.Coverage("TRENDYOL", pauseStart, activatedAt);
        var stopped = new[] { new StoppedWriteGroup("Paket Durumu Gönderimi", 2), new StoppedWriteGroup("Fatura Gönderimi", 1) };

        var message = ReactivationCatchUpPolicy.Message("Trendyol", pauseStart, coverage, stopped);

        Assert.Equal("Trendyol bağlantısı 01.07.2026 tarihinden beri okunmuyordu; etkinleştirmeden sonraki okuma tamamlandı. Aradaki hakedişler okundu. "
            + "Okunamayan dönem: siparişler 01.07.2026–29.08.2026 arası (bu okuma en fazla 29.08.2026 tarihine kadar geri gidebiliyor; pazaryeri panelinden kontrol edin); "
            + "iadeler 01.07.2026–29.08.2026 arası (bu okuma en fazla 29.08.2026 tarihine kadar geri gidebiliyor; pazaryeri panelinden kontrol edin); "
            + "müşteri soruları 01.07.2026–29.08.2026 arası (bu okuma en fazla 29.08.2026 tarihine kadar geri gidebiliyor; pazaryeri panelinden kontrol edin). "
            + "Pasifken durdurulan 3 işlem: Paket Durumu Gönderimi (2), Fatura Gönderimi (1); kendiliğinden yeniden gönderilmez, İşlem Takibi'nden elle Tekrar Gönder gerekir.", message);
        Assert.DoesNotContain(" · ", message);
        Assert.Equal(PanelNotificationSeverities.Warning, ReactivationCatchUpPolicy.Severity(coverage, stopped));

        // A short pause: everything covered, nothing stopped.
        var shortPause = Now.AddDays(-10);
        var covered = ReactivationCatchUpPolicy.Coverage("HEPSIBURADA", shortPause, activatedAt);
        Assert.Equal("Hepsiburada bağlantısı 19.11.2026 tarihinden beri okunmuyordu; etkinleştirmeden sonraki okuma tamamlandı. Aradaki siparişler, iadeler, müşteri soruları ve hakedişler okundu.",
            ReactivationCatchUpPolicy.Message("Hepsiburada", shortPause, covered, []));
        Assert.Equal(PanelNotificationSeverities.Info, ReactivationCatchUpPolicy.Severity(covered, []));
        // Shopify and PTT AVM: orders and returns only.
        Assert.Equal([CatchUpDataKind.Orders, CatchUpDataKind.Returns], ReactivationCatchUpPolicy.Kinds("PTTAVM"));
    }

    [Fact]
    public void The_note_links_to_the_stopped_write_jobs_or_else_to_the_connection()
    {
        var connectionId = Guid.Parse("0196a1b2-0000-7000-8000-000000000001");
        Assert.Equal("/jobs?yon=yazma&statu=BLOCKED&aralik=tum&ara=CONNECTION_INACTIVE&platform=trendyol", ReactivationCatchUpPolicy.Href(connectionId, "TRENDYOL", 2));
        Assert.Equal($"/integrations/{connectionId}", ReactivationCatchUpPolicy.Href(connectionId, "TRENDYOL", 0));
        Assert.True(PanelNotificationPolicy.IsServerKey(ReactivationCatchUpPolicy.ClientKey(connectionId, 7)));
        Assert.Equal(new ReactivationCatchUpNotice.Activation($"activation-bootstrap:{connectionId:N}:7:", 7), ReactivationCatchUpNotice.ActivationOf($"activation-bootstrap:{connectionId:N}:7:orders", connectionId));
        Assert.Null(ReactivationCatchUpNotice.ActivationOf($"manual-initial-sync:{connectionId:N}:key:orders", connectionId));
    }
}
