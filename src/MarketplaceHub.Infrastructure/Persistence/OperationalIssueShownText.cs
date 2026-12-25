using System.Globalization;
using System.Text.RegularExpressions;
using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Persistence;

// An issue's summary as the owner reads it. The stored summary keeps the marks the code compares (the "Sorun Yok" values, the
// refused price's fingerprint, the automatic closing's mark); the lists show the words without them. Records are not changed.
internal static class OperationalIssueShownText
{
    private const string AutomaticClose = "Otomatik kapatıldı (";

    public static string Of(string summary) => WithPlainAutomaticClose(WithoutRefusedPriceMark(OfferIssueNoProblem.Shown(summary)));

    // A check that ran out of time was once recorded as Trendyol's for a Hepsiburada card too, and asked for the barcode on
    // N11 and Shopify, which look a product up by stock code: the stored sentence is shown as the connection's marketplace
    // writes it today. A Trendyol connection gets the same words back; an unknown one and any other text stay as they are.
    public static string? ForMarketplace(string? text, string? platformCode) =>
        text is null || MarketplaceDisplayNames.Of(platformCode) is null ? text
            : OldDeadline.Replace(text, match => ProductApprovalReconciliationPolicy.DeadlineExpiredMessage(platformCode,
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(int.Parse(match.Groups["days"].Value, CultureInfo.InvariantCulture))));

    // The barcode sentence: Trendyol's, or one naming a marketplace whose check asks by stock code.
    private static readonly Regex OldDeadline = new(
        @"(?<name>" + string.Join('|', PlatformProfile.All.Where(x => x.ApprovalChecksByStockCode).Select(x => Regex.Escape(x.DisplayName)).Prepend("Trendyol"))
        + @") ürün onayı (?<days>\d{1,4}) gün içinde sonuçlanmadı; ürün bu sürede onaylanmadı ya da \k<name> listelerinde bulunamadı\. Barkodu \k<name> satıcı panelinden kontrol edip yayın durumunu yeniden sorgulayın\.",
        RegexOptions.CultureInvariant);

    // "[reddedilen fiyat: <fingerprint>]" (TrendyolPriceRefusal.Summary) is for the send's own comparison.
    internal static string WithoutRefusedPriceMark(string summary)
    {
        var start = summary.LastIndexOf(TrendyolPriceRefusal.MarkStart, StringComparison.Ordinal);
        var end = start < 0 ? -1 : summary.IndexOf(']', start);
        return end < 0 ? summary : (summary[..start].TrimEnd() + summary[(end + 1)..]).TrimEnd();
    }

    // The automatic closing is appended after a middle dot (OrphanedOperationalIssues.ResolvedMark, which the sweep's query finds);
    // shown, it is a sentence of its own.
    internal static string WithPlainAutomaticClose(string summary)
    {
        var at = summary.LastIndexOf(" · " + AutomaticClose, StringComparison.Ordinal);
        return at < 0 ? summary : $"{summary[..at].TrimEnd().TrimEnd('.')}. {summary[(at + 3)..]}";
    }
}
