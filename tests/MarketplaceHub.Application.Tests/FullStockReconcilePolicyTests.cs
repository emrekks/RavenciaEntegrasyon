using Xunit;

namespace MarketplaceHub.Application.Tests;

// The rules of "Stok ve Fiyat Kontrolü" that need no database (FullStockReconcilePolicy). Times are fixed values.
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

    // 2 Dec 2026: the gap is the minimum gap or the hourly cap's spacing; Kalan Süre follows the run's own pace once two
    // batches have finished, the assumed pace before.
    [Fact]
    public void PaceFollowsTheGapAndTheRunsOwnPace()
    {
        Assert.Equal(TimeSpan.FromSeconds(60), FullStockReconcilePolicy.BatchGap(60, 60));
        Assert.Equal(TimeSpan.FromSeconds(180), FullStockReconcilePolicy.BatchGap(60, 20));
        Assert.Equal(TimeSpan.FromSeconds(300), FullStockReconcilePolicy.BatchGap(60, 12));
        Assert.Equal(TimeSpan.FromSeconds(600), FullStockReconcilePolicy.BatchGap(600, 60));
        Assert.Equal(4, FullStockReconcilePolicy.MinutesPerBatch(TimeSpan.FromSeconds(60)));
        // 3,100 offers in batches of 500 at five minutes a batch: 7 batches, 35 minutes (before: 7 x 15 = 105).
        Assert.Equal(35, FullStockReconcilePolicy.ExpectedMinutes(3100, 500, 5));
        // Before two batches have finished: the assumed pace for what is left.
        Assert.Equal(30, FullStockReconcilePolicy.RemainingMinutes(3100, 500, 500, TimeSpan.FromMinutes(20), 5));
        // After two: 1,000 units in 8 minutes leave 2,100 units, 16.8 minutes, 17.
        Assert.Equal(17, FullStockReconcilePolicy.RemainingMinutes(3100, 1000, 500, TimeSpan.FromMinutes(8), 5));
        Assert.Equal(0, FullStockReconcilePolicy.RemainingMinutes(3100, 3100, 500, TimeSpan.FromMinutes(8), 5));
        // Per marketplace (owner, 2 Dec 2026: "pazaryerine göre biraz daha pay bırakıp güvenli yap").
        Assert.Equal((500, 30, 120), (FullStockReconcilePolicy.DefaultBatchSize("TRENDYOL"), FullStockReconcilePolicy.DefaultMinGapSecondsFor("TRENDYOL"), FullStockReconcilePolicy.DefaultMaxBatchesPerHour("TRENDYOL")));
        Assert.Equal((1000, 60, 60), (FullStockReconcilePolicy.DefaultBatchSize("PAZARAMA"), FullStockReconcilePolicy.DefaultMinGapSecondsFor("PAZARAMA"), FullStockReconcilePolicy.DefaultMaxBatchesPerHour("PAZARAMA")));
        Assert.Equal((200, 120, 30), (FullStockReconcilePolicy.DefaultBatchSize("PTTAVM"), FullStockReconcilePolicy.DefaultMinGapSecondsFor("PTTAVM"), FullStockReconcilePolicy.DefaultMaxBatchesPerHour("PTTAVM")));
        Assert.Equal((250, 180, 20), (FullStockReconcilePolicy.DefaultBatchSize("SHOPIFY"), FullStockReconcilePolicy.DefaultMinGapSecondsFor("SHOPIFY"), FullStockReconcilePolicy.DefaultMaxBatchesPerHour("SHOPIFY")));
    }

    // The default daily times are staggered before the nightly listing check (03:00 Istanbul) and a slot missed by more than
    // two hours is not started late.
    [Fact]
    public void DailyDefaultsAreStaggered_AndALateSlotWaits()
    {
        var times = FullStockReconcileRunsPlatforms.Select(FullStockReconcilePolicy.DefaultTime).ToList();
        Assert.Equal(times.Count, times.Distinct().Count());
        Assert.All(times, time => Assert.InRange(time.Hour * 60 + time.Minute, 60, 179));
        var at = new DateTimeOffset(2030, 1, 1, 22, 40, 0, TimeSpan.Zero); // 01:40 Istanbul, 2 Jan
        Assert.Equal(new DateTimeOffset(2030, 1, 1, 22, 10, 0, TimeSpan.Zero), FullStockReconcilePolicy.DueSlot(FullStockReconcilePolicy.Daily, 1, 0, null, at, 10));
        Assert.Null(FullStockReconcilePolicy.DueSlot(FullStockReconcilePolicy.Daily, 1, 0, null, at.AddHours(3), 10));
    }

    private static readonly string[] FullStockReconcileRunsPlatforms = ["TRENDYOL", "HEPSIBURADA", "N11", "PAZARAMA", "PTTAVM", "SHOPIFY"];

    // Owner, 2 Jan 2027: only an absurd price waits, each judged alone: below half or above twice what the marketplace asks, or no price.
    [Theory]
    [InlineData(1000, 1030, false)]
    [InlineData(1000, 700, false)]
    [InlineData(1000, 500, false)]
    [InlineData(1000, 499, true)]
    [InlineData(1000, 2000, false)]
    [InlineData(1000, 2001, true)]
    [InlineData(1000, 0, true)]
    [InlineData(0, 1000, true)]
    public void AbsurdPrice_IsBelowHalfOrAboveTwice_OrNoPrice(int before, int price, bool absurd) => Assert.Equal(absurd, FullStockReconcilePolicy.AbsurdPrice(before, price));

    // Compared with what the run read; the last confirmed price stands in, and a first-ever price without either goes.
    [Fact]
    public void PriceBefore_IsTheReadPrice_ElseTheConfirmedOne()
    {
        Assert.Equal(900m, FullStockReconcilePolicy.PriceBefore(900m, 500m));
        Assert.Equal(500m, FullStockReconcilePolicy.PriceBefore(null, 500m));
        Assert.Equal(500m, FullStockReconcilePolicy.PriceBefore(0m, 500m));
        Assert.Null(FullStockReconcilePolicy.PriceBefore(null, null));
        Assert.False(FullStockReconcilePolicy.AbsurdPrice(null, 500m));
        Assert.True(FullStockReconcilePolicy.AbsurdPrice(null, 0m));
    }

    [Fact]
    public void PriceGuardMessage_NamesTheProductsWithBothPrices()
    {
        var items = new[] { new FarPriceItem("Kazak", "KZK-1", 1500m, 150m, false), new FarPriceItem("", "KZK-2", 300m, 900m, true) };
        Assert.Equal("Örnek Mağaza mağazasında 3 seçeneğin panel fiyatı pazaryerindekinin yarısından az ya da iki katından çok. Kontrol bu fiyatları göndermedi; stoklar ve öteki fiyatlar gitti. "
            + "Seçeneğin stoğu değişince (örneğin bir satışta) panel fiyatı da gidebilir. "
            + "Kazak (KZK-1): pazaryerinde 1500,00 TL, panelde 150,00 TL; KZK-2: liste fiyatı pazaryerinde 300,00 TL, panelde 900,00 TL; ve 1 seçenek daha. "
            + "Fiyat yanlışsa beklemeden panelde düzeltin; doğruysa ürünü Platformlarda Güncelle ile gönderin.", FullStockReconcilePolicy.PriceGuardMessage("Örnek Mağaza", 3, items, ptt: false));
        Assert.Contains("Kontrol bu ürünleri göndermedi, ötekiler gitti. Ürünün stoğu değişince panel fiyatıyla birlikte gidebilir. ", FullStockReconcilePolicy.PriceGuardMessage("PttAVM", 2, items, ptt: true), StringComparison.Ordinal);
        // The longest one fits the bell's message (2,000 characters).
        var longest = Enumerable.Repeat(new FarPriceItem(new string('a', 81), new string('b', 120), 123456.78m, 1234567.89m, true), 5).ToArray();
        Assert.True(FullStockReconcilePolicy.PriceGuardMessage(new string('m', 160), 3000, longest, ptt: false).Length <= 2000);
    }

    [Fact]
    public void RunOfBatch_ReadsTheRunFromTheBatchKey()
    {
        var run = Guid.CreateVersion7();
        Assert.Equal(run, FullStockReconcilePolicy.RunOfBatchKey(FullStockReconcilePolicy.BatchDedupKey(run, 500)));
        Assert.Null(FullStockReconcilePolicy.RunOfBatchKey("price-inventory:x"));
        Assert.Null(FullStockReconcilePolicy.RunOfBatchKey(FullStockReconcilePolicy.DedupPrefix));
    }

    // The product file's guard: more changes than the limit or one change above the share.
    [Fact]
    public void PriceGuard()
    {
        Assert.False(FullStockReconcilePolicy.PriceGuardTrips(50, 0.3, 50, 0.3));
        Assert.True(FullStockReconcilePolicy.PriceGuardTrips(51, 0, 50, 0.3));
        Assert.True(FullStockReconcilePolicy.PriceGuardTrips(1, 0.31, 50, 0.3));
    }

    [Fact]
    public void PaceAndPause()
    {
        Assert.Equal(105, FullStockReconcilePolicy.ExpectedMinutes(3100, 500, 15));
        Assert.Equal(0, FullStockReconcilePolicy.ExpectedMinutes(0, 500, 15));
        Assert.Equal(500, FullStockReconcilePolicy.DefaultBatchSize("TRENDYOL"));
        Assert.Equal(250, FullStockReconcilePolicy.DefaultBatchSize("SHOPIFY"));
        Assert.Equal(200, FullStockReconcilePolicy.DefaultBatchSize("PTTAVM"));
        Assert.True(FullStockReconcilePolicy.Paces(0.6, 5, 0.5));
        Assert.False(FullStockReconcilePolicy.Paces(0.6, 4, 0.5));
        Assert.False(FullStockReconcilePolicy.Paces(0.5, 10, 0.5));
    }

    [Fact]
    public void TheConfirmTextAndTheTriggerAreTheOnesShown()
    {
        Assert.Equal("Gönder: 3.140 teklif, 1.949 tanesi 0 stok", FullStockReconcilePolicy.ConfirmText(3140, 1949));
        Assert.Equal("Gönder: 3.099 teklif, 1.895 tanesi 0 stok, 167 fiyat değişiyor", FullStockReconcilePolicy.ConfirmText(3099, 1895, 167));
        // "Panel doğru": the button says where prices go.
        Assert.Equal("Gönder: 3.099 teklif, 1.895 tanesi 0 stok; 160 teklifin fiyatı panel fiyatına çıkacak, 7 teklifin fiyatı panel fiyatına inecek, ilk kez gönderilecek: 209",
            FullStockReconcilePolicy.ConfirmText(3099, 1895, 160, 7, 209));
        Assert.Equal("Gönder: 3 teklif, 0 tanesi 0 stok", FullStockReconcilePolicy.ConfirmText(3, 0, 0, 0, 0));
        Assert.Equal("Paneldeki stok pazaryerine yazılır; panelde 0 olan varyant pazaryerinde de 0 olur ve satıştan düşer.", FullStockReconcilePolicy.Warning);
        Assert.Contains(PriceStockSendTriggers.FullReconcile, PriceStockSendTriggers.All);
        Assert.StartsWith(JobFailureAlertPolicy.KeyPrefix, FullStockReconcilePolicy.DoneKey(Guid.NewGuid()), StringComparison.Ordinal);
    }

    // Scan of 2 Dec 2026 (unverified item 5): a batch cancelled by anything but the job list (an emergency stop, a connection
    // made passive) does not end its run saying the owner cancelled it from İşlem Takibi.
    [Fact]
    public void ACancelledBatch_EndsItsRunWithTheCancellationsOwnReason()
    {
        Assert.Equal("Partinin işi İşlem Takibi’nden iptal edildi.", FullStockReconcilePolicy.CancelledBatchReason("CANCELLED_BY_OPERATOR", "İş kullanıcı tarafından iptal edildi."));
        Assert.Equal("Partinin işi iptal edildi: Tüm otomatik yazmalar acil durdurmayla kapatıldı.", FullStockReconcilePolicy.CancelledBatchReason("AUTOMATIC_WRITES_STOPPED", "Tüm otomatik yazmalar acil durdurmayla kapatıldı."));
        Assert.Equal("Partinin işi iptal edildi.", FullStockReconcilePolicy.CancelledBatchReason(null, null));
    }

    // FS-2 (scan of 2 Dec 2026): a batch built again from the same cursor after a rewind keeps the batch's job key but gets
    // a send record key of its own, so it never finds the record a dead batch left open and passes for one already sent.
    [Fact]
    public void ABatchBuiltAgainFromTheSameCursor_HasASendRecordKeyOfItsOwn()
    {
        var run = Guid.NewGuid();
        var dead = FullStockReconcilePolicy.BatchEffectKey(run, 500, Guid.NewGuid());
        var again = FullStockReconcilePolicy.BatchEffectKey(run, 500, Guid.NewGuid());

        Assert.NotEqual(dead, again);
        Assert.StartsWith(FullStockReconcilePolicy.BatchDedupKey(run, 500) + ":", again, StringComparison.Ordinal);
        Assert.True(again.Length <= 256);
    }
}
