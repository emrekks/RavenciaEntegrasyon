using MarketplaceHub.Application;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner, 22 Dec 2026: a problem row says what happened and why once, never every variant with the marketplace's sentence.
public sealed class VariantIssueTextTests
{
    private static string Held(int own, int other) => $"Girdiğiniz {334272400 + own} nolu katalog id MZ067-{other:00} mağaza ürün kodu ve MZ067-{other:00} seller stock kodu ile ürün listenizde mevcuttur.";
    private static List<VariantIssueText.Line> InCatalog(int count) => [.. Enumerable.Range(1, count).Select(i => new VariantIssueText.Line($"MZ066-{i:00}", $"{Held(i, count + 1 - i)}; N11_SKU_REJECTED"))];

    [Fact]
    public void A_reason_every_variant_shares_is_said_once()
    {
        var row = VariantIssueText.RefusedRow("N11", "MZ066", false, 16, 0, InCatalog(16));
        Assert.Equal("N11, MZ066 modelinin 16 varyantının tamamını reddetti: aynı ürünler mağazada MZ067 stok kodlarıyla zaten kayıtlı.", row.Headline);
        Assert.Equal(VariantIssueText.AlreadyInCatalogAdvice, row.NextStep);
        Assert.Equal($" Reddedilen: MZ066-01, MZ066-02, MZ066-03 ve 13 tane daha (aynı ürünler mağazada MZ067 stok kodlarıyla zaten kayıtlı. Öneri: {VariantIssueText.AlreadyInCatalogAdvice})",
            VariantIssueText.Refused(InCatalog(16)));
        Assert.Equal("N11, MZ066-01 varyantını reddetti: aynı ürün mağazada MZ067-01 stok koduyla zaten kayıtlı.",
            VariantIssueText.RefusedRow("N11", "MZ066", false, 1, 0, InCatalog(1)).Headline);
    }

    [Fact]
    public void What_differs_per_variant_does_not_split_a_reason()
    {
        var group = Assert.Single(VariantIssueText.Groups([
            new("MZ021-34", "Aynı barkodlu bir ürününüz bulunduğundan yeni ürün oluşturulamaz. Barkod: MZ021-34"),
            new("MZ021-35", "Aynı barkodlu bir ürününüz bulunduğundan yeni ürün oluşturulamaz. Barkod: MZ021-35")]));
        Assert.Equal("Aynı barkodlu bir ürününüz bulunduğundan yeni ürün oluşturulamaz.", group.Reason);
        // A number they all share stays.
        Assert.Equal("Başlık en az 15 karakter olmalı.", Assert.Single(VariantIssueText.Groups([new("A-1", "Başlık en az 15 karakter olmalı."), new("A-2", "Başlık en az 15 karakter olmalı.")])).Reason);
    }

    [Fact]
    public void Different_reasons_are_grouped_and_counted_two_at_most()
    {
        var lines = Enumerable.Range(1, 12).Select(i => new VariantIssueText.Line($"A-{i}", "MEDIA: 3. görsel açılmıyor."))
            .Concat(Enumerable.Range(1, 4).Select(i => new VariantIssueText.Line($"B-{i}", "Barkod geçersiz.")))
            .Append(new("C-1", "Marka kısıtlı.")).ToList();
        var row = VariantIssueText.RefusedRow("Hepsiburada", "A", true, 24, 2, lines);
        Assert.Equal("Hepsiburada, A modelinin 24 varyantının 17 tanesinde güncellemeyi reddetti: 12 varyant: 3. görsel açılmıyor; 4 varyant: Barkod geçersiz; diğer nedenler İşi Aç'ta. 2 varyantın sonucu henüz bilinmiyor.", row.Headline);
        Assert.Equal(VariantIssueText.OpenJob, row.NextStep);
        Assert.Equal(" Reddedilen: A-1, A-2, A-3 ve 9 tane daha (MEDIA: 3. görsel açılmıyor.); B-1, B-2, B-3 ve 1 tane daha (Barkod geçersiz.); 1 varyantta başka nedenler", VariantIssueText.Refused(lines));
        // A code or an English sentence is not shown on a row; few refused variants are named.
        Assert.Equal("Trendyol, 5 varyantın 2 tanesini (X-1, X-2) reddetti.", VariantIssueText.RefusedRow("Trendyol", null, false, 5, 0, [new("X-1", "REMOTE_LINE_REFUSED"), new("X-2", "REMOTE_LINE_REFUSED")]).Headline);
        Assert.Equal(string.Empty, VariantIssueText.Refused([]));
    }

    [Fact]
    public void At_most_three_codes_are_named()
    {
        Assert.Equal("A, B, C", VariantIssueText.CodeList(["A", "B", "C"]));
        Assert.Equal("A, B, C ve 2 tane daha", VariantIssueText.CodeList(["A", "B", "C", "D", "E"]));
        Assert.Equal("A, B, C ve 29 tane daha", VariantIssueText.CodeList(["A", "B", "C", "D"], 32));
    }

    [Fact]
    public void A_row_stored_before_reads_short_and_a_new_one_stays()
    {
        // The two rows open on live, 22 Dec 2026 (the first cut at 300 characters).
        var cut = ("N11 ürün yayınındaki tüm varyantlar reddedildi. Reddedilen: " + string.Join("; ", InCatalog(16).Select(line => $"{line.Code} ({line.Reason!.Replace("; N11_SKU_REJECTED", "", StringComparison.Ordinal)})")))[..300];
        Assert.Equal($"N11 ürün yayınındaki tüm varyantlar reddedildi. Reddedilen: MZ066-01 (aynı ürün mağazada MZ067-16 stok koduyla zaten kayıtlı. Öneri: {VariantIssueText.AlreadyInCatalogAdvice}); kalan varyantların nedeni İşi Aç'ta",
            VariantIssueText.Compact(cut));
        Assert.Equal("Hepsiburada'da 32 varyant onay bekliyor, satış listesinde henüz yok; fiyat ve stok gönderilmedi: MZ066-02, MZ066-12, MZ066-11 ve 29 tane daha.",
            VariantIssueText.Compact("Hepsiburada: 32 varyant onay bekliyor (ürün eşleşti, satış listesinde henüz yok); fiyat ve stok gönderilmedi: MZ066-02, MZ066-12, MZ066-11, MZ066-15, MZ066-14."));
        Assert.Equal("MAIN stok kaydı olmayan 12 aktif teklif fiyat-stok gönderimine alınmadı: A-1, A-2, A-3 ve 9 tane daha. Bu varyantlar için stok kaydı oluşturun.",
            VariantIssueText.Compact("MAIN stok kaydı olmayan 12 aktif teklif fiyat-stok gönderimine alınmadı: A-1, A-2, A-3, A-4, A-5, A-6, A-7, A-8, A-9, A-10, …. Bu varyantlar için stok kaydı oluşturun."));
        // The update's own cut (" … +N") and a sentence after the list.
        Assert.Equal("Bazıları reddedildi. Reddedilen: S-1, S-2 (Görsel (3.) geçersiz.); kalan varyantların nedeni İşi Aç'ta",
            VariantIssueText.Compact("Bazıları reddedildi. Reddedilen: S-1 (Görsel (3.) geçersiz.); S-2 (Görsel (3.) geçersiz.) … +7"));
        Assert.Equal("2 varyant reddedildi. Reddedilen: S-1, S-2 (Barkod geçersiz.) Kalanı sorgulanıyor.",
            VariantIssueText.Compact("2 varyant reddedildi. Reddedilen: S-1 (Barkod geçersiz.); S-2 (Barkod geçersiz.) Kalanı sorgulanıyor."));
        foreach (var today in new[] { "Yazdı." + VariantIssueText.Refused(InCatalog(16)), "Yazdı." + VariantIssueText.Refused(InCatalog(1)), VariantIssueText.Compact(cut)!, VariantIssueText.ListingPending(32, ["A", "B", "C", "D"]), "Sipariş okunamadı." })
            Assert.Equal(today, VariantIssueText.Compact(today));
        Assert.Null(VariantIssueText.Compact(null));
    }
}
