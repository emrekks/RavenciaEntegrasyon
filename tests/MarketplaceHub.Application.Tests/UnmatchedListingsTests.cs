using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed class UnmatchedListingsTests
{
    [Theory]
    [InlineData("Pazar yeri varyantı eşleşmedi: stok kodu AB-1, barkod yok, model kodu AB, Renk: Siyah, Beden: XL (Penye Bluz (2'li)). Panelde aynı stok kodu, barkod veya model kodu yok.",
        "Penye Bluz (2'li)", "AB", "Stok kodu AB-1, barkod yok, model kodu AB, Renk: Siyah, Beden: XL. Panelde aynı stok kodu, barkod veya model kodu yok.")]
    [InlineData("Pazar yeri varyantı eşleşmedi: stok kodu AB-1, barkod AB-1, model kodu yok,  · Saten Etek. Panelde aynı stok kodu, barkod veya model kodu yok.",
        "Saten Etek", "AB-1", "Stok kodu AB-1, barkod AB-1, model kodu yok. Panelde aynı stok kodu, barkod veya model kodu yok.")]
    [InlineData("Pazar yeri varyantı eşleşmedi: stok kodu AB-1, panel varyantı AB-2 zaten X9 stok koduna bağlı (Saten Etek).", "Saten Etek", "AB-1", "Stok kodu AB-1, panel varyantı AB-2 zaten X9 stok koduna bağlı.")]
    [InlineData("Hepsiburada ürünü panelde eşleşmedi: barkod 868, stok kodu AB-1, model kodu AB (Saten Etek). Birden fazla panel ürünü aday çıktı.", "Saten Etek", "AB", "Barkod 868, stok kodu AB-1, model kodu AB. Birden fazla panel ürünü aday çıktı.")]
    public void ARecordNamesItsListingAndTheCodeToLookFor(string summary, string title, string code, string sentence) =>
        Assert.Equal(new UnmatchedListings.Listing(title, code, sentence), UnmatchedListings.Read(summary));

    [Theory]
    [InlineData("PttAVM ürün kodu X panelde yok: aynı model kodu veya stok kodu bulunamadı (Bluz).")]
    [InlineData("Pazar yeri ürününün varyantları panelde 8 ayrı ürüne düştü; ürün bağlantısı seçilmedi (Bluz).")]
    [InlineData("Pazar yeri varyantı eşleşmedi: stok kodu AB-1")]
    public void ASentenceOfAnotherFormIsShownAsItIs(string summary) => Assert.Null(UnmatchedListings.Read(summary));
}
