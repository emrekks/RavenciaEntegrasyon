using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The lists show an issue's summary without the marks the code keeps in it for its own comparisons.
public sealed class OperationalIssueShownTextTests
{
    [Fact]
    public void A_refused_price_is_shown_without_its_fingerprint()
    {
        var stored = TrendyolPriceRefusal.Summary("8680000000017", 199.90m, 249.90m, "Fiyat alt sınırın altında.", "0123456789abcdef");
        var shown = OperationalIssueShownText.Of(stored);

        Assert.Equal("0123456789abcdef", TrendyolPriceRefusal.FingerprintOf(stored));
        Assert.DoesNotContain("0123456789abcdef", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("[", shown, StringComparison.Ordinal);
        Assert.EndsWith("değişene kadar gönderilmeyecek.", shown, StringComparison.Ordinal);
    }

    [Fact]
    public void An_automatic_closing_is_shown_as_a_sentence_of_its_own()
    {
        var stored = "Varyant pazaryerinde bulunamadı." + OrphanedOperationalIssues.ResolvedMark + "günlük bakım): konu artık yok — kayıt silindi";
        var shown = OperationalIssueShownText.Of(stored);

        Assert.Equal("Varyant pazaryerinde bulunamadı. Otomatik kapatıldı (sistem, günlük bakım): konu artık yok — kayıt silindi", shown);
    }

    [Fact]
    public void A_refused_price_closed_automatically_loses_both_marks()
    {
        var stored = TrendyolPriceRefusal.Summary("8680000000017", 199.90m, 249.90m, "Fiyat alt sınırın altında.", "0123456789abcdef")
            + OrphanedOperationalIssues.ResolvedMark + "günlük bakım): konu artık yok — kayıt silindi";
        var shown = OperationalIssueShownText.Of(stored);

        Assert.DoesNotContain(" · ", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("reddedilen fiyat", shown, StringComparison.Ordinal);
        Assert.Contains("gönderilmeyecek. Otomatik kapatıldı (sistem, günlük bakım)", shown, StringComparison.Ordinal);
    }

    [Fact]
    public void A_summary_without_a_mark_is_shown_as_it_is() =>
        Assert.Equal("Sipariş okunamadı.", OperationalIssueShownText.Of("Sipariş okunamadı."));

    // The process runs without a culture: a count in a text is written the Turkish way all the same.
    [Fact]
    public void Counts_in_job_texts_are_written_the_Turkish_way()
    {
        Assert.StartsWith("3.407 varyant iki ayrı sorguda", ApprovedListingAnswers.Ended(3407).ErrorSummary, StringComparison.Ordinal);
        Assert.StartsWith("Trendyol 3.407 varyantı", ApprovedListingAnswers.AskAgain(3407).ErrorSummary, StringComparison.Ordinal);
    }
}

// The report notes write a share with a comma, whatever the process's culture.
public sealed class ReportPercentTests
{
    [Theory]
    [InlineData(0.125, "%12,5")]
    [InlineData(1, "%100,0")]
    [InlineData(0, "%0,0")]
    public void A_share_is_written_with_a_comma(double share, string expected) => Assert.Equal(expected, ReportPercent.Of((decimal)share));
}
