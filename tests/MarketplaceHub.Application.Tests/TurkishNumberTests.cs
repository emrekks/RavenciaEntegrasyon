using System.Globalization;
using MarketplaceHub.Domain;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// L32-4: a count in the panel's texts is grouped with a dot whatever culture the process runs with (the server's is invariant).
public sealed class TurkishNumberTests
{
    [Theory]
    [InlineData(0, "0")]
    [InlineData(999, "999")]
    [InlineData(1000, "1.000")]
    [InlineData(1234567, "1.234.567")]
    [InlineData(-5, "-5")]
    [InlineData(-1234, "-1.234")]
    public void A_count_is_grouped_with_a_dot(int value, string expected)
    {
        foreach (var culture in new[] { "", "en-US", "tr-TR" })
            Assert.Equal(expected, Under(culture, () => TurkishNumber.Count(value)));
    }

    [Fact]
    public void The_texts_with_a_count_write_it_the_Turkish_way()
    {
        Assert.Equal("Trendyol: 3.407 ürün pazaryerinde bulunamadı.", Under("", () => ListingVerificationPolicy.NotFoundSummary("TRENDYOL", 3407, 3407)));
        Assert.Equal("Trendyol: 1.200 ürün (3.407 varyant) pazaryerinde bulunamadı.", Under("", () => ListingVerificationPolicy.NotFoundSummary("TRENDYOL", 1200, 3407)));
        Assert.StartsWith("Sonuç güvenilir değil: bağlı 12.000 varyantın yalnız 1.020 tanesi okumada bulundu", Under("", () => MarketplaceComparisonPolicy.LowMatchWarning(1020, 12000)!), StringComparison.Ordinal);
        string[] codes = [.. Enumerable.Range(1, 1210).Select(index => $"SC-{index:0000}")];
        Assert.EndsWith(" ve 1.200 ürün daha.", Under("", () => SaleClosedPriceStock.ListNote("TRENDYOL", codes)), StringComparison.Ordinal);
        Assert.EndsWith(" ve 1.190 ürün daha.", Under("", () => ListingSendHold.SkippedNote("TRENDYOL", [.. codes.Select(code => (code, ListingSaleState.Archived, (DateTimeOffset?)null))])), StringComparison.Ordinal);
    }

    private static string Under(string culture, Func<string> text)
    {
        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        try { return text(); }
        finally { CultureInfo.CurrentCulture = before; }
    }
}
