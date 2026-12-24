using System.Globalization;
using System.Text.Json;

namespace MarketplaceHub.Application;

// "Günlük Stok ve Fiyat Özeti" (owner, 24 Dec 2026): what the hourly check's own sends came to yesterday, in one notice each
// morning (bell and phone), with the figures of each store in its Ayrıntı. A report only: it sends and changes nothing.
public static class ReconcileDigestPolicy
{
    public const string KeyPrefix = "stock-check-digest:";
    public const string Title = "Günlük Stok ve Fiyat Özeti";
    public const string Href = "/integrations";
    public const string ActionLabel = "Bağlantılara Git";

    // Istanbul time. The night's checks (01:10-02:25), the listing check (03:00-06:00) and the 05:30 backup are over by then. A
    // worker down in the morning tells it until noon; later the day goes without one.
    public static readonly TimeOnly From = new(8, 30);
    public static readonly TimeOnly Until = new(12, 0);

    // Closed: differences sent and seen closed by a later read. Open: offers whose difference was still there at the day's end.
    public sealed record Store(string Name, int Closed, int Open);

    // The day the notice due now tells (yesterday, Istanbul); null: none is due.
    public static DateOnly? DayDue(DateTimeOffset now)
    {
        var local = now.ToOffset(TurkeyClock.Offset);
        var time = TimeOnly.FromDateTime(local.DateTime);
        return time >= From && time < Until ? DateOnly.FromDateTime(local.DateTime).AddDays(-1) : null;
    }

    public static (DateTimeOffset From, DateTimeOffset To) Window(DateOnly day)
    {
        var start = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TurkeyClock.Offset).ToUniversalTime();
        return (start, start.AddDays(1));
    }

    public static string ClientKey(DateOnly day) => KeyPrefix + day.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    public static string Message(DateOnly day, int closed, int open) =>
        $"Dün ({day.ToString("d MMMM", CultureInfo.GetCultureInfo("tr-TR"))}) {Figures(closed, open, "fark gönderildi ve kapandı", "fark kapanmadı")}.";

    public static string StoreText(Store store) => Figures(store.Closed, store.Open, "fark gönderildi ve kapandı", "fark kapanmadı");

    // The phone's line, from the card's two numbers only (PushText: never from the title or the message).
    public static string? PhoneText(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson)) return null;
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("digest", out var digest) && digest.ValueKind == JsonValueKind.Object
                && Number(digest, "closed") is { } closed && Number(digest, "open") is { } open
                ? $"Dün {Figures(closed, open, "Fark Kapandı", "Fark Kapanmadı")}" : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static int? Number(JsonElement card, string name) =>
        card.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;

    private static string Figures(int closed, int open, string closedWords, string openWords) =>
        string.Join(", ", new[] { closed > 0 ? $"{TurkishNumber.Count(closed)} {closedWords}" : null, open > 0 ? $"{TurkishNumber.Count(open)} {openWords}" : null }.Where(text => text is not null));
}
