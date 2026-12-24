using Xunit;
using static MarketplaceHub.Application.RunningSendNoticeText;

namespace MarketplaceHub.Application.Tests;

// The server's end notice of a person's send (owner, 20 Dec 2026): what Çalışanlar's card said (the model or the product count,
// the marketplace, the operation) with the result, the counts, the reasons and the card's own link; no middle dot, no ellipsis.
public sealed class RunningSendNoticeTextTests
{
    private static readonly Guid Card = Guid.Parse("0f3b0000-0000-7000-8000-000000000001");

    [Fact]
    public void A_done_send_of_one_model_is_a_success_leading_to_its_product()
    {
        var notice = For(RunningSendPolicy.Update, "Trendyol", "MZ300", 1, Card, "c-1", [new(Result.Done, null)])!;
        Assert.Equal(("SUCCESS", "Ürün Bilgisi Güncellemesi Tamamlandı", "MZ300, Trendyol: güncellendi.", $"/products/{Card}", "Ürünü Aç"),
            (notice.Severity, notice.Title, notice.Message, notice.Href, notice.ActionLabel));
    }

    [Fact]
    public void A_send_of_several_products_that_went_nowhere_is_an_error_naming_its_reasons_and_leading_to_its_jobs()
    {
        var notice = For(RunningSendPolicy.Publish, "N11", null, 12, null, "0HN:1", [
            new(Result.Failed, "Desi eksik."), new(Result.Failed, "Kategori eşleşmedi"), new(Result.Failed, "Desi eksik"),
            new(Result.Failed, "Marka yok"), new(Result.Failed, "Görsel yok"), new(Result.Replaced, null)
        ])!;
        Assert.Equal(("ERROR", "Ürün Yayını Tamamlanamadı", "12 ürün, N11: 5 kart yayınlanamadı: Desi eksik; Kategori eşleşmedi; Marka yok ve 1 neden daha.", "/jobs?ara=0HN%3A1", "İşlem Takibi"),
            (notice.Severity, notice.Title, notice.Message, notice.Href, notice.ActionLabel));
        Assert.DoesNotContain("·", notice.Message);
        Assert.DoesNotContain("…", notice.Message);
    }

    [Fact]
    public void A_partly_done_send_is_a_warning_with_both_counts()
    {
        var notice = For(RunningSendPolicy.PriceStock, "PttAVM", "MZ300", 1, Card, "c", [new(Result.Done, null), new(Result.Partial, "MZ300-S: fiyat reddedildi"), new(Result.Cancelled, null)])!;
        Assert.Equal(("WARNING", "Stok ve Fiyat Gönderimi Kısmen Tamamlandı", "MZ300, PttAVM: 2 / 3 kart gönderildi (1 kartta bazı varyantlar reddedildi), 1 kart durduruldu: MZ300-S: fiyat reddedildi."),
            (notice.Severity, notice.Title, notice.Message));
    }

    [Fact]
    public void A_stopped_send_and_a_reported_refusal_say_so()
    {
        var stopped = For(RunningSendPolicy.SaleClose, "Pazarama", "MZ300", 1, Card, "c", [new(Result.Cancelled, null)])!;
        Assert.Equal(("INFO", "Satışa Kapatma Durduruldu", "MZ300, Pazarama: durduruldu."), (stopped.Severity, stopped.Title, stopped.Message));
        var reported = For(RunningSendPolicy.Pictures, "Hepsiburada", "SLR007", 1, Card, "c",
            [new(Result.Reported, "Hepsiburada ret bildirdi (tüm varyantlar); sonuç +15 dk ve +1 sa'te yeniden okunacak. Reddedilen: SLR007VCD29 (MEDIA: görsel geçersiz).")])!;
        Assert.Equal(("WARNING", "Hepsiburada Ret Bildirdi", "SLR007, Hepsiburada: Hepsiburada ret bildirdi: Reddedilen: SLR007VCD29 (MEDIA: görsel geçersiz)."),
            (reported.Severity, reported.Title, reported.Message));
    }

    [Fact]
    public void A_send_whose_result_is_unknown_never_reads_as_done()
    {
        var published = For(RunningSendPolicy.Publish, "Trendyol", "MZ300", 1, Card, "c", [new(Result.Unknown, null)])!;
        Assert.Equal(("INFO", "Ürün Yayını Sonucu Bilinmiyor", "MZ300, Trendyol: gönderildi ama sonucu bilinmiyor.", 0), (published.Severity, published.Title, published.Message, published.Done));
        var opened = For(RunningSendPolicy.SaleOpen, "Pazarama", "MZ300", 1, Card, "c", [new(Result.Unknown, null), new(Result.Unknown, null)])!;
        Assert.Equal(("INFO", "Satışa Açma Sonucu Bilinmiyor", "MZ300, Pazarama: 2 kart gönderildi ama sonucu bilinmiyor."), (opened.Severity, opened.Title, opened.Message));
        var mixed = For(RunningSendPolicy.Publish, "Trendyol", "MZ300", 1, Card, "c", [new(Result.Done, null), new(Result.Unknown, null)])!;
        Assert.Equal(("WARNING", "Ürün Yayını Kısmen Tamamlandı", "MZ300, Trendyol: 1 / 2 kart gönderildi, 1 kart gönderildi ama sonucu bilinmiyor."), (mixed.Severity, mixed.Title, mixed.Message));
        var refused = For(RunningSendPolicy.Publish, "Trendyol", "MZ300", 1, Card, "c", [new(Result.Failed, "Desi eksik."), new(Result.Unknown, null)])!;
        Assert.Equal(("ERROR", "Ürün Yayını Tamamlanamadı", "MZ300, Trendyol: 1 kart yayınlanamadı, 1 kart gönderildi ama sonucu bilinmiyor: Desi eksik."), (refused.Severity, refused.Title, refused.Message));
    }

    // A create job ends when the marketplace takes the batch; its approval can still be open, so the send is told as sent.
    [Fact]
    public void A_done_publish_says_sent_and_never_published()
    {
        var one = For(RunningSendPolicy.Publish, "Trendyol", "MZ300", 1, Card, "c", [new(Result.Done, null)])!;
        Assert.Equal(("SUCCESS", "Ürün Yayını Tamamlandı", "MZ300, Trendyol: gönderildi."), (one.Severity, one.Title, one.Message));
        var partly = For(RunningSendPolicy.Publish, "Trendyol", "MZ300", 1, Card, "c", [new(Result.Partial, "MZ300-S: reddedildi")])!;
        Assert.Equal("MZ300, Trendyol: kısmen gönderildi: MZ300-S: reddedildi.", partly.Message);
    }

    [Fact]
    public void A_send_every_job_of_which_a_newer_update_replaced_is_not_told()
    {
        Assert.Null(For(RunningSendPolicy.Update, "Trendyol", "MZ300", 1, Card, "c", [new(Result.Replaced, null), new(Result.Replaced, null)]));
    }

    [Theory]
    [InlineData("SUCCEEDED", null, null, false, false, Result.Done)]
    [InlineData("SUCCEEDED", null, null, true, false, Result.Partial)]
    [InlineData("SUCCEEDED", null, null, true, true, Result.Failed)]
    [InlineData("SUCCEEDED", "PRODUCT_BATCH_RESULT_INCOMPLETE", null, false, false, Result.Unknown)]
    [InlineData("SUCCEEDED", "PAZARAMA_SALE_STATUS_UNCONFIRMED", null, false, false, Result.Unknown)]
    [InlineData("SUCCEEDED", "PRICE_INVENTORY_LINES_SUPERSEDED", null, false, false, Result.Done)]
    [InlineData("BLOCKED", "PRODUCT_UPDATE_REJECTED", "Hepsiburada ret bildirdi (tüm varyantlar).", false, false, Result.Reported)]
    [InlineData("BLOCKED", "PRODUCT_UPDATE_REJECTED", "Reddedildi.", false, false, Result.Failed)]
    [InlineData("DEAD", null, null, false, false, Result.Failed)]
    [InlineData("MANUAL_REVIEW", null, null, false, false, Result.Failed)]
    [InlineData("CANCELLED", null, null, false, false, Result.Cancelled)]
    [InlineData("CANCELLED", "PRODUCT_UPDATE_SUPERSEDED", null, false, false, Result.Replaced)]
    public void A_jobs_result_is_read_from_its_status_its_code_and_its_answers(string status, string? code, string? summary, bool someRefused, bool allRefused, Result expected) =>
        Assert.Equal(expected, Of(status, code, summary, someRefused, allRefused));
}
