using Xunit;

namespace MarketplaceHub.Application.Tests;

// The no-progress rule of "Stok ve Fiyat Kontrolü" (ReconcileStallPolicy) and the refused values an hourly cycle holds.
public sealed class ReconcileStallPolicyTests
{
    [Theory]
    [InlineData(FullStockReconcilePolicy.Off, null)]
    [InlineData(FullStockReconcilePolicy.Hourly, 4)]
    [InlineData(FullStockReconcilePolicy.Every2Hours, 6)]
    [InlineData(FullStockReconcilePolicy.Every4Hours, 12)]
    [InlineData(FullStockReconcilePolicy.Daily, 30)]
    [InlineData(FullStockReconcilePolicy.Weekly, 174)]
    public void Threshold_FollowsTheSchedule(string frequency, int? hours) =>
        Assert.Equal(hours, (int?)ReconcileStallPolicy.Threshold(frequency)?.TotalHours);

    [Theory]
    [InlineData(null, false)]
    [InlineData(FullStockReconcilePolicy.SkippedOpenRunReason, true)]
    [InlineData(FullStockReconcilePolicy.SkippedQuotaReason, true)]
    [InlineData("Başlatılamadı: TimeoutException", true)]
    [InlineData(FullStockReconcilePolicy.SkippedNothingReason, false)]
    [InlineData("Bağlantı pasif.", false)]
    public void OnlyASlotThatShouldHaveRun_IsAStall(string? reason, bool stall) => Assert.Equal(stall, ReconcileStallPolicy.SkipIsStall(reason));

    [Fact]
    public void AnEndedReason_KeepsTheCause_DropsTheResumeHint_AndSurvivesTheColumn()
    {
        var reason = ReconcileStallPolicy.EndedReason("Parti pazaryerine gönderilemedi: zaman aşımı. Devam Et aynı partiyi yeniden gönderir.", 120);
        Assert.Equal("Parti pazaryerine gönderilemedi: zaman aşımı; 2 saat karar verilmediği için kapatıldı.", reason);
        var cut = ReconcileStallPolicy.EndedReason(new string('x', 500), 120);
        Assert.True(cut.Length <= 500 && ReconcileStallPolicy.EndedBySweep(cut));
        Assert.False(ReconcileStallPolicy.EndedBySweep(FullStockReconcilePolicy.EndedReason));
    }

    private const string Unknown = "930112  tedarikçi id si ve MZ048-01 barkod ile ürün bulunamadı.";
    private const string Closed = "Satışa kapatılan ürünlerin fiyat stoğu güncellenemez.";

    // Only the marketplace's own refusal of the row counts; what was not sent, cut, unclear or refused as a request does not.
    [Theory]
    [InlineData(PriceStockSendResults.Rejected, Unknown, null, true)]
    [InlineData(PriceStockSendResults.Rejected, "ListingNotFound", null, true)]
    [InlineData(PriceStockSendResults.Rejected, Closed, "Trendyol bu fiyatı daha önce reddetti; stok fiyatsız gönderildi.", true)]
    [InlineData(PriceStockSendResults.Rejected, "TRENDYOL_PRICE_REFUSED", "Trendyol X için fiyatı reddetti: Satışa kapatılan ürünlerin fiyat stoğu güncellenemez.", false)]
    [InlineData(PriceStockSendResults.Rejected, "15 dakika boyunca aynı isteği tekrarlı olarak atamazsınız!", null, false)]
    [InlineData(PriceStockSendResults.Rejected, "PRICE_INVENTORY_REJECTED", "Pazar yeri fiyat-stok isteğini satır sonucu vermeden tamamen reddetti; fiyat ve stok değerlerini kontrol edin.", false)]
    [InlineData(PriceStockSendResults.Rejected, "INTERNAL_ERROR", null, false)]
    [InlineData(PriceStockSendResults.Failed, Unknown, null, false)]
    [InlineData(PriceStockSendResults.Failed, "PRICE_INVENTORY_NOT_SENT", null, false)]
    [InlineData(PriceStockSendResults.Failed, "PRICE_INVENTORY_UPLOAD_FAILED", null, false)]
    [InlineData(PriceStockSendResults.Failed, "SHOPIFY_PRICE_ONLY_APPLIED", null, false)]
    [InlineData(PriceStockSendResults.Unknown, Unknown, null, false)]
    public void OnlyAnExplicitRowRefusal_IsOne(string result, string code, string? message, bool isExplicit) =>
        Assert.Equal(isExplicit, RefusedSendPolicy.IsExplicit(result, code, message));

    private static RefusedSendPolicy.Row Sent(decimal? stock, decimal? sale, decimal? list, string code = Closed) => new(PriceStockSendResults.Rejected, code, null, "869", stock, sale, list);

    // Per field: what differs now must have been carried, and what was carried must be unchanged.
    [Fact]
    public void ARefusal_SpeaksOnlyForTheFieldsItCarried()
    {
        Assert.True(RefusedSendPolicy.SameValues(Sent(5, 500, 600), true, true, 5, 500, 600));
        Assert.True(RefusedSendPolicy.SameValues(Sent(5, null, null), true, false, 5, 500, 600));
        Assert.False(RefusedSendPolicy.SameValues(Sent(5, null, null), true, true, 5, 480, 600));
        Assert.False(RefusedSendPolicy.SameValues(Sent(5, null, null), false, true, 5, 480, 600));
        Assert.False(RefusedSendPolicy.SameValues(Sent(null, 500, 600), true, false, 6, 500, 600));
        Assert.False(RefusedSendPolicy.SameValues(Sent(5, 500, 600), true, false, 6, 500, 600));
        Assert.False(RefusedSendPolicy.SameValues(Sent(5, 500, 600), false, true, 5, 450, 600));
        Assert.False(RefusedSendPolicy.SameValues(Sent(5, 500, 600), false, true, 5, 500, 650));
        Assert.False(RefusedSendPolicy.SameValues(Sent(5, 500, 600), false, true, 5, 500, null));
    }

    // The hold reads a full check's own send; a held value stays as open as the refusal it repeats.
    [Fact]
    public void AHeldRefusal_IsAFullChecksOwn_AndCountsAsOpen()
    {
        Assert.True(RefusedSendPolicy.RefusedBefore(PriceStockSendTriggers.FullReconcile, Sent(5, 500, 600), true, false, 5, 500, 600));
        Assert.False(RefusedSendPolicy.RefusedBefore(PriceStockSendTriggers.PriceEdit, Sent(5, 500, 600), true, false, 5, 500, 600));
        Assert.False(RefusedSendPolicy.RefusedBefore(PriceStockSendTriggers.FullReconcile, Sent(5, 500, 600, "INTERNAL_ERROR"), true, false, 5, 500, 600));
        Assert.True(NightlyReconcileOutcomes.CountsAsProblem(HourlyDecisions.RefusedHeld, NightlyReadKinds.Different, 2));
        Assert.Equal(("OPEN", HourlyDecisions.Label(HourlyDecisions.RefusedHeld)), (NightlyReconcileOutcomes.Kind(HourlyDecisions.RefusedHeld), NightlyReconcileOutcomes.Label(HourlyDecisions.RefusedHeld)));
    }

    [Fact]
    public void ThePausedBell_SaysWhatItLeftOut()
    {
        Assert.Contains("6 tanesi reddedildi ya da sonucu belirsiz kaldı (yinelenen 30 ret sayılmadı); nedenleri", FullStockReconcilePolicy.PausedMessage(6, 6, 30), StringComparison.Ordinal);
        Assert.DoesNotContain("yinelenen", FullStockReconcilePolicy.PausedMessage(6, 6), StringComparison.Ordinal);
    }

    [Fact]
    public void ARefusalRepeats_OnlyWithTheSameCodeValuesAndReason()
    {
        Assert.True(RefusedSendPolicy.Repeats(Sent(5, 500, 600), Sent(5, 500, 600)));
        Assert.False(RefusedSendPolicy.Repeats(Sent(5, 500, 600), null));
        Assert.False(RefusedSendPolicy.Repeats(Sent(5, 500, 600), Sent(4, 500, 600)));
        Assert.False(RefusedSendPolicy.Repeats(Sent(5, 500, 600), Sent(5, null, null)));
        Assert.False(RefusedSendPolicy.Repeats(Sent(5, 500, 600), Sent(5, 500, 600, Unknown)));
        Assert.False(RefusedSendPolicy.Repeats(Sent(5, 500, 600), Sent(5, 500, 600) with { Result = PriceStockSendResults.Applied }));
        Assert.False(RefusedSendPolicy.Repeats(Sent(5, 500, 600, "INTERNAL_ERROR"), Sent(5, 500, 600, "INTERNAL_ERROR")));
    }

    // A refused raise or price waits; a refused decrease, and always a panel stock of 0, goes every hour.
    [Theory]
    [InlineData(5, 2, HourlyDecisions.RefusedHeld)]
    [InlineData(5, 9, HourlyDecisions.Send)]
    [InlineData(0, 4, HourlyDecisions.Send)]
    public void ARefusedStock_IsNeverHeld_WhenItLowersTheStock(int panel, int market, string expected)
    {
        var choice = new NightlyDiffChoice(Guid.NewGuid(), NightlyReadKinds.Different, $",{MarketplaceComparisonFields.Stock},", null);
        Assert.Equal(expected, HourlyReconcilePolicy.Decide(choice, panel, market, new HourlyFacts(false, 0, true, false, true, RefusedBefore: true)));
    }

    [Fact]
    public void AHeldCycle_DoesNotResetTheNotReflectedCount()
    {
        HourlyHistoryLine Line(string outcome) => new(outcome, 5, 2, 500, 600);
        Assert.Equal(3, HourlyReconcilePolicy.NotReflectedStreak(
            [Line(NightlyReconcileOutcomes.NotReflected), Line(HourlyDecisions.RefusedHeld), Line(NightlyReconcileOutcomes.NotReflected), Line(NightlyReconcileOutcomes.NotReflected)], 5, 500, 600));
    }

    [Theory]
    [InlineData(6, 0, 0, "Son partide gönderilen 6 satırın 6 tanesi reddedildi.")]
    [InlineData(0, 4, 0, "Son partide gönderilen 6 satırın 4 tanesi belirsiz kaldı.")]
    [InlineData(3, 2, 9, "Son partide gönderilen 6 satırın 5 tanesi reddedildi ya da belirsiz kaldı (yinelenen 9 ret sayılmadı).")]
    public void ThePauseReason_NamesWhatHappened(int refused, int unknown, int repeated, string expected) =>
        Assert.Equal(expected, FullStockReconcilePolicy.RefusalPauseReason(6, refused, unknown, repeated));
}
