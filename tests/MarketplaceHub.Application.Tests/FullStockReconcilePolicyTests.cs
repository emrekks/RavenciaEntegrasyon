using Xunit;

namespace MarketplaceHub.Application.Tests;

// The rules of "Tam Stok Uzlaştırma" that need no database (FullStockReconcilePolicy). Times are fixed values.
public sealed class FullStockReconcilePolicyTests
{
    private static readonly DateTimeOffset Noon = new(2030, 1, 1, 9, 0, 0, TimeSpan.Zero); // 12:00 Istanbul, a Tuesday

    [Fact]
    public void ScheduleOff_IsNeverDue()
    {
        Assert.Null(FullStockReconcilePolicy.DueSlot(FullStockReconcilePolicy.Off, 11, 2, null, Noon));
        Assert.Null(FullStockReconcilePolicy.DueSlot("", 11, 2, null, Noon));
    }

    [Fact]
    public void Daily_IsDueOncePerSlot_AndNotBeforeItsHour()
    {
        var slot = FullStockReconcilePolicy.DueSlot(FullStockReconcilePolicy.Daily, 11, 0, null, Noon);
        Assert.Equal(new DateTimeOffset(2030, 1, 1, 8, 0, 0, TimeSpan.Zero), slot);
        Assert.Null(FullStockReconcilePolicy.DueSlot(FullStockReconcilePolicy.Daily, 11, 0, slot, Noon));
        // 13:00 has not come yet today; yesterday's 13:00 is more than 12 hours ago, so it is not started late.
        Assert.Null(FullStockReconcilePolicy.DueSlot(FullStockReconcilePolicy.Daily, 13, 0, null, Noon));
    }

    [Fact]
    public void Weekly_IsDueOnItsDay()
    {
        Assert.NotNull(FullStockReconcilePolicy.DueSlot(FullStockReconcilePolicy.Weekly, 10, 2, null, Noon));
        Assert.Null(FullStockReconcilePolicy.DueSlot(FullStockReconcilePolicy.Weekly, 10, 3, null, Noon));
    }

    [Fact]
    public void PaceAndPause()
    {
        Assert.Equal(105, FullStockReconcilePolicy.ExpectedMinutes(3100, 500, 15));
        Assert.Equal(0, FullStockReconcilePolicy.ExpectedMinutes(0, 500, 15));
        Assert.Equal(500, FullStockReconcilePolicy.DefaultBatchSize("TRENDYOL"));
        Assert.Equal(250, FullStockReconcilePolicy.DefaultBatchSize("SHOPIFY"));
        Assert.Equal(100, FullStockReconcilePolicy.DefaultBatchSize("PTTAVM"));
        Assert.True(FullStockReconcilePolicy.Paces(0.6, 5, 0.5));
        Assert.False(FullStockReconcilePolicy.Paces(0.6, 4, 0.5));
        Assert.False(FullStockReconcilePolicy.Paces(0.5, 10, 0.5));
    }

    [Fact]
    public void TheConfirmTextAndTheTriggerAreTheOnesShown()
    {
        Assert.Equal("Gönder: 3.140 teklif, 1.949 tanesi 0", FullStockReconcilePolicy.ConfirmText(3140, 1949));
        Assert.Equal("Paneldeki stok pazaryerine yazılır; panelde 0 olan varyant pazaryerinde de 0 olur ve satıştan düşer.", FullStockReconcilePolicy.Warning);
        Assert.Contains(PriceStockSendTriggers.FullReconcile, PriceStockSendTriggers.All);
        Assert.StartsWith(JobFailureAlertPolicy.KeyPrefix, FullStockReconcilePolicy.DoneKey(Guid.NewGuid()), StringComparison.Ordinal);
    }
}
