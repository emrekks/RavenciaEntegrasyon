using MarketplaceHub.Domain;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner, 6 Dec 2026: the bell's server texts read as natural Turkish, the marketplace inside the sentence with its
// suffix, no "Mağaza: " / "Pazaryeri: " prefix, no order number the card already shows.
public sealed class NoticeTurkishTests
{
    [Theory]
    [InlineData("TRENDYOL", "Trendyol'dan", "Trendyol'da", "Trendyol'a")]
    [InlineData("HEPSIBURADA", "Hepsiburada'dan", "Hepsiburada'da", "Hepsiburada'ya")]
    [InlineData("N11", "N11'den", "N11'de", "N11'e")]
    [InlineData("PAZARAMA", "Pazarama'dan", "Pazarama'da", "Pazarama'ya")]
    [InlineData("PTTAVM", "PttAVM'den", "PttAVM'de", "PttAVM'ye")]
    [InlineData("SHOPIFY", "Shopify'dan", "Shopify'da", "Shopify'a")]
    public void EveryMarketplaceTakesItsSuffixes(string platformCode, string ablative, string locative, string dative)
    {
        var name = AttentionNoticePolicy.PlatformName(platformCode);
        Assert.Equal(ablative, NoticeTurkish.Ablative(name));
        Assert.Equal(locative, NoticeTurkish.Locative(name));
        Assert.Equal(dative, NoticeTurkish.Dative(name));
    }

    [Fact]
    public void UnknownNamesFollowVowelHarmonyAndAHardConsonant()
    {
        Assert.Equal(("Teknosa'dan", "Teknosa'da", "Teknosa'ya"), (NoticeTurkish.Ablative("Teknosa"), NoticeTurkish.Locative("Teknosa"), NoticeTurkish.Dative("Teknosa")));
        Assert.Equal(("Amazon'dan", "Amazon'da", "Amazon'a"), (NoticeTurkish.Ablative("Amazon"), NoticeTurkish.Locative("Amazon"), NoticeTurkish.Dative("Amazon")));
        Assert.Equal(("Çiçeksepeti'den", "Çiçeksepeti'de"), (NoticeTurkish.Ablative("Çiçeksepeti"), NoticeTurkish.Locative("Çiçeksepeti")));
        Assert.Equal(("Market'ten", "Market'te", "Market'e"), (NoticeTurkish.Ablative("Market"), NoticeTurkish.Locative("Market"), NoticeTurkish.Dative("Market")));
        Assert.Equal(("XYZ Platformundan", "XYZ Platformunda", "XYZ Platformuna"), (NoticeTurkish.Ablative("XYZ"), NoticeTurkish.Locative("XYZ"), NoticeTurkish.Dative("XYZ")));
        Assert.Equal("İlan bulunamadı.", NoticeTurkish.Capitalize("ilan bulunamadı."));
        Assert.Equal(("2", "1,5"), (NoticeTurkish.Quantity(2.000m), NoticeTurkish.Quantity(1.50m)));
    }

    // JobReadSentence's ablative delegates to NoticeTurkish with the same outputs it always had.
    [Theory]
    [InlineData("Trendyol", "Trendyol'dan")]
    [InlineData("Hepsiburada", "Hepsiburada'dan")]
    [InlineData("N11", "N11'den")]
    [InlineData("Pazarama", "Pazarama'dan")]
    [InlineData("PttAVM", "PttAVM'den")]
    [InlineData("Shopify", "Shopify'dan")]
    [InlineData("E-Faturam", "E-Faturam'dan")]
    [InlineData("Ravencia", "Panelden")]
    public void TheReadSentenceKeepsItsSourceWords(string marketplace, string expected) =>
        Assert.Equal(expected, JobReadSentence.From(marketplace));

    [Theory]
    [InlineData("TRENDYOL", "Trendyol'dan")]
    [InlineData("HEPSIBURADA", "Hepsiburada'dan")]
    [InlineData("N11", "N11'den")]
    [InlineData("PAZARAMA", "Pazarama'dan")]
    [InlineData("PTTAVM", "PttAVM'den")]
    [InlineData("SHOPIFY", "Shopify'dan")]
    public void TheNewOrderNoticeSaysWhereTheOrdersCameFrom(string platformCode, string from)
    {
        var name = AttentionNoticePolicy.PlatformName(platformCode);
        Assert.Equal($"{from} 1 yeni sipariş geldi.", NewOrderNoticePolicy.Message(name, 1));
        Assert.Equal($"{from} 3 yeni sipariş geldi.", NewOrderNoticePolicy.Message(name, 3));
        Assert.DoesNotContain(" · ", NewOrderNoticePolicy.Message(name, 3));
    }

    [Fact]
    public void TheCancelledNoticeSaysWhatWasCancelledAndWhatHappenedToStock()
    {
        // Whole only.
        Assert.Equal("1 Trendyol siparişi iptal edildi ve 1 adet ürün stoğa geri eklendi.", CancelledOrderNoticePolicy.Message("Trendyol", 1, 0, 1m, 0));
        Assert.Equal("3 Trendyol siparişi iptal edildi ve 4 adet ürün stoğa geri eklendi.", CancelledOrderNoticePolicy.Message("Trendyol", 3, 0, 4.000m, 0));
        Assert.Equal("1 N11 siparişi iptal edildi ve stok değişmedi.", CancelledOrderNoticePolicy.Message("N11", 1, 0, 0m, 0));
        Assert.Equal("2 PttAVM siparişi iptal edildi.", CancelledOrderNoticePolicy.Message("PttAVM", 2, 0, null, 0));
        // Partial only.
        Assert.Equal("1 Hepsiburada siparişinde kısmi iptal var ve 2 adet ürün stoğa geri eklendi.", CancelledOrderNoticePolicy.Message("Hepsiburada", 0, 1, 2m, 0));
        Assert.Equal("2 Pazarama siparişinde kısmi iptal var ve stok değişmedi.", CancelledOrderNoticePolicy.Message("Pazarama", 0, 2, 0m, 0));
        Assert.Equal("1 Shopify siparişinde kısmi iptal var.", CancelledOrderNoticePolicy.Message("Shopify", 0, 1, null, 0));
        // Mixed: the stock clause after a semicolon.
        Assert.Equal("2 Trendyol siparişi iptal edildi, 1 siparişte kısmi iptal var ve 3 adet ürün stoğa geri eklendi.", CancelledOrderNoticePolicy.Message("Trendyol", 2, 1, 3m, 0));
        Assert.Equal("2 Trendyol siparişi iptal edildi, 1 siparişte kısmi iptal var ve stok değişmedi.", CancelledOrderNoticePolicy.Message("Trendyol", 2, 1, 0m, 0));
        Assert.Equal("2 Trendyol siparişi iptal edildi, 1 siparişte kısmi iptal var.", CancelledOrderNoticePolicy.Message("Trendyol", 2, 1, null, 0));
        Assert.Equal("1 Trendyol siparişi iptal edildi ve 1,5 adet ürün stoğa geri eklendi.", CancelledOrderNoticePolicy.Message("Trendyol", 1, 0, 1.50m, 0));
        // The invoice tail stays as it was.
        Assert.Equal("1 Trendyol siparişi iptal edildi ve stok değişmedi; kesilmiş faturası için e-Arşiv iptali veya iade faturası gerekiyor.", CancelledOrderNoticePolicy.Message("Trendyol", 1, 0, 0m, 1));
        Assert.Equal("3 Trendyol siparişi iptal edildi ve 2 adet ürün stoğa geri eklendi; 2 siparişin kesilmiş faturası için e-Arşiv iptali veya iade faturası gerekiyor.", CancelledOrderNoticePolicy.Message("Trendyol", 3, 0, 2m, 2));
    }

    [Fact]
    public void JobAlertsAndOtherBellTextsCarryNoNamePrefix()
    {
        Assert.Equal($"{JobFailureAlertPolicy.JobName(MarketplaceJobTypes.OrderSync)} işi denemeleri bittiği için durdu. Neden: Pazaryeri, yanıt vermedi",
            JobFailureAlertPolicy.Message(JobFailureAlertPolicy.Kind.Dead, MarketplaceJobTypes.OrderSync, "Pazaryeri · yanıt vermedi"));
        Assert.Equal("ORD-1 numaralı sipariş içeri alınamadı. Neden: Hepsiburada sipariş kaydı eksik ya da okunamıyor. Panel siparişi numarasıyla yeniden okuyacak.",
            OrderQuarantinePolicy.Message("ORD-1", "HEPSIBURADA_ORDER_CONTRACT_INVALID"));
        // A package number conflict waits for the owner: no re-read is promised.
        Assert.Equal("ORD-1 numaralı sipariş içeri alınamadı. Neden: Siparişin paket numarası başka bir siparişe ait görünüyor; panel bunu kendiliğinden yeniden okumaz, elle inceleme gerekir.",
            OrderQuarantinePolicy.Message("ORD-1", OrderQuarantinePolicy.PackageIdConflict));
        Assert.Equal("Stok ve fiyat kontrolü bitti ve 1.200 teklifin stoğu ve fiyatı gönderildi: 1.190 uygulandı, 6 reddedildi, 4 belirsiz.", FullStockReconcilePolicy.DoneMessage(1200, 1190, 6, 4));
        Assert.StartsWith("Stok ve fiyat kontrolü eksik bitti ve 3 teklif", FullStockReconcilePolicy.IncompleteMessage(3), StringComparison.Ordinal);
        Assert.StartsWith("Stok ve fiyat kontrolü iptal edildi (neden: Durduruldu); 2 teklif", FullStockReconcilePolicy.CancelledMessage("Durduruldu.", 2, 5), StringComparison.Ordinal);
        Assert.StartsWith("Stok ve fiyat kontrolü duraklatıldı;", FullStockReconcilePolicy.PausedMessage(10, 4), StringComparison.Ordinal);
        Assert.StartsWith("Bu gecenin planında 40 teklifin fiyatı beklenenden fazla", FullStockReconcilePolicy.PriceGuardMessage(40, 0.5), StringComparison.Ordinal);
        Assert.StartsWith("7 teklifin fiyatı ilk kez gidecek", FullStockReconcilePolicy.PttHeldMessage(7), StringComparison.Ordinal);
        Assert.Equal("5 teklifin fiyatı onayınızı bekliyor: ilk kez gidecek fiyat kendiliğinden gönderilmez, stoklar gönderilir. Fiyat, ürünün panelde fiyatı değişince gider; Tam Gönderim ise yalnız bunları değil, mağazanın bütün stok ve fiyatlarını gönderir.", FullStockReconcilePolicy.RetryFirstPriceMessage(5));
    }
}
