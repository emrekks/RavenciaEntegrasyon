namespace MarketplaceHub.Infrastructure.Persistence;

// An issue's summary as the owner reads it. The stored summary keeps the marks the code compares (the "Sorun Yok" values, the
// refused price's fingerprint, the automatic closing's mark); the lists show the words without them. Records are not changed.
internal static class OperationalIssueShownText
{
    private const string AutomaticClose = "Otomatik kapatıldı (";

    public static string Of(string summary) => WithPlainAutomaticClose(WithoutRefusedPriceMark(OfferIssueNoProblem.Shown(summary)));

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
