using Xunit;

namespace MarketplaceHub.Application.Tests;

// The no-progress rule of "Stok ve Fiyat Kontrolü" (ReconcileStallPolicy).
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
}
