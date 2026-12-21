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
        Assert.Equal("Parti pazaryerine gönderilemedi: zaman aşımı; 120 dakika karar verilmediği için kapatıldı.", reason);
        var cut = ReconcileStallPolicy.EndedReason(new string('x', 500), 120);
        Assert.True(cut.Length <= 500 && ReconcileStallPolicy.EndedBySweep(cut));
        Assert.False(ReconcileStallPolicy.EndedBySweep(FullStockReconcilePolicy.EndedReason));
    }

    [Fact]
    public void ARefusedValue_IsHeld_UntilThePanelChangesIt()
    {
        Assert.True(HourlyReconcilePolicy.SameAsRefused(5m, 500m, 5m, 500m));
        Assert.True(HourlyReconcilePolicy.SameAsRefused(5m, null, 5m, 500m));
        Assert.False(HourlyReconcilePolicy.SameAsRefused(5m, 500m, 4m, 500m));
        Assert.False(HourlyReconcilePolicy.SameAsRefused(5m, 500m, 5m, 450m));
        var choice = new NightlyDiffChoice(Guid.NewGuid(), NightlyReadKinds.Different, MarketplaceComparisonFields.Stock, null);
        Assert.Equal(HourlyDecisions.Send, HourlyReconcilePolicy.Decide(choice, 5m, 9m, new HourlyFacts(false, 0, true, false, true)));
        Assert.Equal(HourlyDecisions.RefusedHeld, HourlyReconcilePolicy.Decide(choice, 5m, 9m, new HourlyFacts(false, 0, true, false, true, RefusedBefore: true)));
    }
}
