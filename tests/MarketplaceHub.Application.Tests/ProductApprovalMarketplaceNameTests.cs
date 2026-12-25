using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A Hepsiburada card's expired approval check read "Trendyol ürün onayı … Barkodu …" on Sorunlar (25 Dec 2026): a text names
// its own marketplace and its own key, and an unknown marketplace is never given another one's name.
public sealed class ProductApprovalMarketplaceNameTests
{
    private static readonly DateTimeOffset Started = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private const string StoredTrendyolText = "Trendyol ürün onayı 7 gün içinde sonuçlanmadı; ürün bu sürede onaylanmadı ya da Trendyol listelerinde bulunamadı. Barkodu Trendyol satıcı panelinden kontrol edip yayın durumunu yeniden sorgulayın.";

    [Fact]
    public void An_expired_hepsiburada_check_names_hepsiburada_its_stock_code_and_its_own_screen()
    {
        var message = ProductApprovalReconciliationPolicy.DeadlineExpiredMessage("HEPSIBURADA", Started, Started.AddDays(7));

        Assert.StartsWith("Hepsiburada ürün onayı 7 gün içinde sonuçlanmadı", message, StringComparison.Ordinal);
        Assert.Contains("Stok kodunu Merchant Panel > Aksiyon Bekleyen Ürünler'den", message, StringComparison.Ordinal);
        Assert.DoesNotContain("Trendyol", message, StringComparison.Ordinal);
        Assert.DoesNotContain("Barkod", message, StringComparison.Ordinal);
        Assert.Equal(message, OperationalProblemText.Turkish(message));
    }

    [Theory]
    [InlineData("TRENDYOL", "Trendyol", "Barkodu")]
    [InlineData("N11", "N11", "Stok kodunu")]
    [InlineData("PAZARAMA", "Pazarama", "Barkodu")]
    [InlineData("PTTAVM", "PttAVM", "Barkodu")]
    [InlineData("SHOPIFY", "Shopify", "Stok kodunu")]
    [InlineData("YENI_PAZAR", "Pazaryeri", "Barkodu")]
    [InlineData(null, "Pazaryeri", "Barkodu")]
    public void An_expired_check_names_its_own_marketplace_and_key(string? platformCode, string name, string key)
    {
        var message = ProductApprovalReconciliationPolicy.DeadlineExpiredMessage(platformCode, Started, Started.AddDays(7));

        Assert.StartsWith($"{name} ürün onayı", message, StringComparison.Ordinal);
        Assert.Contains($"{key} {name} satıcı panelinden", message, StringComparison.Ordinal);
        if (name != "Trendyol") Assert.DoesNotContain("Trendyol", message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_stored_trendyol_sentence_is_shown_as_the_connections_own_marketplace()
    {
        var shown = OperationalIssueShownText.ForMarketplace(StoredTrendyolText, "HEPSIBURADA");

        Assert.Equal(ProductApprovalReconciliationPolicy.DeadlineExpiredMessage("HEPSIBURADA", Started, Started.AddDays(7)), shown);
    }

    [Theory]
    [InlineData("TRENDYOL")]
    [InlineData("YENI_PAZAR")]
    [InlineData(null)]
    public void A_trendyol_or_unknown_connection_keeps_the_stored_sentence(string? platformCode) =>
        Assert.Equal(StoredTrendyolText, OperationalIssueShownText.ForMarketplace(StoredTrendyolText, platformCode));

    [Theory]
    [InlineData("N11", "N11")]
    [InlineData("SHOPIFY", "Shopify")]
    public void A_stored_barcode_sentence_of_a_stock_code_marketplace_is_shown_with_the_stock_code(string platformCode, string name)
    {
        var shown = OperationalIssueShownText.ForMarketplace(StoredBarcodeText(name), platformCode);

        Assert.Contains($"{name} ürün onayı", shown, StringComparison.Ordinal);
        Assert.Contains("Stok kodunu", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("Barkod", shown, StringComparison.Ordinal);
        Assert.Equal(ProductApprovalReconciliationPolicy.DeadlineExpiredMessage(platformCode, Started, Started.AddDays(7)), shown);
    }

    [Theory]
    [InlineData("TRENDYOL", "Trendyol")]
    [InlineData("PAZARAMA", "Pazarama")]
    [InlineData("PTTAVM", "PttAVM")]
    public void A_stored_sentence_of_a_barcode_marketplace_is_shown_as_it_is(string platformCode, string name) =>
        Assert.Equal(StoredBarcodeText(name), OperationalIssueShownText.ForMarketplace(StoredBarcodeText(name), platformCode));

    private static string StoredBarcodeText(string name) => StoredTrendyolText.Replace("Trendyol", name, StringComparison.Ordinal);

    [Theory]
    [InlineData("PAZARAMA", "Pazarama ürün güncelleme sonucu bekleniyor.")]
    [InlineData("TRENDYOL", "Trendyol ürün güncelleme sonucu bekleniyor.")]
    [InlineData("HEPSIBURADA", "Hepsiburada ürün güncelleme sonucu bekleniyor.")]
    [InlineData("N11", "N11 ürün güncelleme görevinin sonucu bekleniyor.")]
    public void A_waiting_product_update_names_its_own_marketplace(string platformCode, string expected) =>
        Assert.Equal(expected, ProductJobService.ProductUpdatePendingMessage(platformCode));
}
