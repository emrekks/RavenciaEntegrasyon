using System.Text.Json;

namespace MarketplaceHub.Application;

// How many records a notice tells. Value null: not known (the text then carries no number). AtLeast: the real number may be higher.
// Partial: how many of the records are partial cancellations.
public readonly record struct PushCount(int? Value, bool AtLeast = false, int Partial = 0)
{
    public static readonly PushCount Unknown = new(null);

    // The total of several notices of one kind and store. A notice whose number is not known stands for at least one record.
    public static PushCount Sum(IReadOnlyCollection<PushCount> counts)
    {
        ArgumentNullException.ThrowIfNull(counts);
        return counts.Count == 1 ? counts.First() : new(counts.Sum(count => count.Value ?? 1), counts.Any(count => count.AtLeast || count.Value is null), counts.Sum(count => count.Partial));
    }
}

// The one line a phone shows for a server notice. It is read on a locked screen, so it is built from the kind, the platform, the store
// and a number only, never from the notice's Title or Message: those can hold an order number or a marketplace's error text.
public static class PushText
{
    // The notices list at most this many records (NewOrderNotice.MaximumItems); a full list may stand for more.
    private const int FullList = 50;

    // workspace: its name, told where a notice names no platform and no store.
    // resultUnknown: the invoice may have been issued, so the phone does not call it an error.
    public static string Body(string kind, string? platformCode, string? storeName, string workspace, PushCount count, bool resultUnknown = false) =>
        $"{Source(platformCode, storeName) ?? workspace}: {(resultUnknown ? InvoiceProblemNoticePolicy.Title(InvoiceProblemNoticePolicy.State.ResultUnknown) : Subject(kind, count))}";

    // Many different notices at once, told as one.
    public static string ManyBody(string workspace, int notices) => $"{workspace}: {notices} Yeni Bildirim";

    // A line of fixed words, or one the notice's kind builds from its card's own numbers (AdminNoticePolicy.PhoneWords, ReconcileDigestPolicy.PhoneText).
    public static string PanelBody(string workspace, string words) => $"{workspace}: {words}";

    // From the notice's own card: "subject" is one record, "items" is a list of them. Anything else is not guessed.
    public static PushCount CountOf(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson)) return PushCount.Unknown;
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return PushCount.Unknown;
            if (document.RootElement.TryGetProperty("subject", out var subject) && subject.ValueKind == JsonValueKind.Object) return new(1, Partial: IsPartial(subject) ? 1 : 0);
            if (!document.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return PushCount.Unknown;
            var number = items.GetArrayLength();
            return number == 0 ? PushCount.Unknown : new(number, number >= FullList, items.EnumerateArray().Count(IsPartial));
        }
        catch (JsonException)
        {
            return PushCount.Unknown;
        }
    }

    private static bool IsPartial(JsonElement record) =>
        record.ValueKind == JsonValueKind.Object && record.TryGetProperty("label", out var label) && label.ValueKind == JsonValueKind.String
        && label.GetString()!.EndsWith(CancelledOrderNoticePolicy.PartialLabelSuffix, StringComparison.Ordinal);

    private static string? Source(string? platformCode, string? storeName)
    {
        var platform = string.IsNullOrWhiteSpace(platformCode) ? null : AttentionNoticePolicy.PlatformName(platformCode.Trim());
        var store = string.IsNullOrWhiteSpace(storeName) ? null : storeName.Trim();
        if (platform is null) return store;
        if (store is null) return platform;
        return store.StartsWith(platform, StringComparison.OrdinalIgnoreCase) ? store : $"{platform} {store}";
    }

    // A job error and an unreadable order are fixed words; invoice errors carry a number only when several notices are told as one.
    private static string Subject(string kind, PushCount count) => kind switch
    {
        PushKinds.NewOrders => Numbered(count, "Yeni Sipariş"),
        PushKinds.CancelledOrders => Cancellations(count),
        PushKinds.JobErrors => "İşlem Hatası",
        PushKinds.InvoiceErrors => count.Value > 1 ? Numbered(count, "Fatura Hatası") : "Fatura Hatası",
        PushKinds.OrderQuarantine => "Okunamayan Sipariş",
        PushKinds.StockCheckDigest => ReconcileDigestPolicy.Title,
        _ => "Yeni Bildirim"
    };

    // A partial cancellation is not a cancelled order: it is told as "Kısmi İptal", beside the whole ones.
    private static string Cancellations(PushCount count)
    {
        if (count.Value is not { } number || count.Partial == 0) return Numbered(count, "Sipariş İptal Edildi");
        var partial = Numbered(count with { Value = count.Partial }, "Kısmi İptal");
        return count.Partial >= number ? partial : $"{Numbered(count with { Value = number - count.Partial }, "Sipariş İptal Edildi")}, {partial}";
    }

    private static string Numbered(PushCount count, string words) => count.Value is { } number ? $"{number}{(count.AtLeast ? "+" : "")} {words}" : words;
}
