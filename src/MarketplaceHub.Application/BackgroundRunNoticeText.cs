using System.Globalization;

namespace MarketplaceHub.Application;

// The one end notice of a bulk return decision ("background-run:{id}"): how many returns were decided, which ones could not
// be and why, and the ones whose outcome is still being checked. The message holds 2000 characters: at most
// BackgroundRunPolicy.NoticeNamedItems orders are named, the rest counted.
public static class BackgroundRunNoticeText
{
    public sealed record ItemOutcome(Guid SubjectId, string Label, string Status, string? Message, decimal? StockAdded);

    public sealed record Notice(string Severity, string Title, string Message, string Href, string ActionLabel, int Succeeded, int Failed, int Unknown, decimal StockAdded);

    private static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");

    public static Notice ForReturns(bool approve, IReadOnlyList<ItemOutcome> items)
    {
        var succeeded = items.Count(item => item.Status == BackgroundRunItemStatuses.Succeeded);
        var failed = items.Where(item => item.Status == BackgroundRunItemStatuses.Failed).ToList();
        var unknown = items.Count(item => item.Status == BackgroundRunItemStatuses.Unknown);
        var stock = items.Where(item => item.Status == BackgroundRunItemStatuses.Succeeded).Sum(item => item.StockAdded ?? 0m);
        var done = approve ? "onaylandı" : "reddedildi";
        var notDone = approve ? "onaylanamadı" : "reddedilemedi";
        var what = approve ? "Toplu İade Kabulü" : "Toplu İade Reddi";
        // One flowing sentence (owner, 18 Dec 2026): "3 iade onaylandı ve stok 3 adet artırıldı.", "1 iade onaylandı, 1 iade
        // onaylanamadı: #2 (neden); 1 iadenin sonucu doğrulanıyor."
        var parts = new List<string>();
        if (succeeded > 0)
            parts.Add($"{succeeded} iade {done}{(approve && stock > 0 ? $" ve stok {stock.ToString("0.###", Turkish)} adet artırıldı" : "")}");
        if (failed.Count > 0) parts.Add($"{failed.Count} iade {notDone}: {Named(failed)}");
        var message = string.Join(", ", parts);
        if (unknown > 0) message += $"{(message.Length > 0 ? "; " : "")}{unknown} iadenin sonucu doğrulanıyor";
        message = Fit(message.Length > 0 ? NoticeTurkish.Capitalize(message) + "." : "");
        var title = failed.Count == 0 ? $"{what} Tamamlandı" : succeeded > 0 || unknown > 0 ? $"{what} Kısmen Tamamlandı" : $"{what} Tamamlanamadı";
        var severity = failed.Count > 0 ? PanelNotificationSeverities.Error : unknown > 0 ? PanelNotificationSeverities.Warning : PanelNotificationSeverities.Success;
        var href = failed.Count > 0 ? "/returns?status=ACTION_REQUIRED" : approve ? "/returns?status=APPROVED" : "/returns?status=REJECTED";
        return new(severity, title, message, href, "İadelere Git", succeeded, failed.Count, unknown, stock);
    }

    // "#123 (neden), #456 (neden) ve 3 iade daha"
    private static string Named(IReadOnlyList<ItemOutcome> failed)
    {
        var named = failed.Take(BackgroundRunPolicy.NoticeNamedItems)
            .Select(item => string.IsNullOrWhiteSpace(item.Message) ? item.Label : $"{item.Label} ({item.Message.Trim().TrimEnd('.', ' ')})");
        var rest = failed.Count - BackgroundRunPolicy.NoticeNamedItems;
        return string.Join(", ", named) + (rest > 0 ? $" ve {rest} iade daha" : "");
    }

    private static string Fit(string message) =>
        message.Length <= PanelNotificationPolicy.MaximumMessageLength ? message : message[..(PanelNotificationPolicy.MaximumMessageLength - 1)] + "…";
}
