namespace MarketplaceHub.Application;

// The end notice of a person's marketplace send (owner, 20 Dec 2026: "sonuçlar bildirim kutusunda olsun, buradan kalksın"):
// Çalışanlar lists a send while it runs (RunningSendPolicy) and its result goes to the bell. The browser that started it follows
// it and writes that result itself (web shared/job-outcome.ts), naming the jobs it told (its payload's settledJobIds); the
// server tells the send when no browser did: the tab was closed or reloaded, the window shut, or the send outlived the
// browser's follow. One notice a send ("send-result:{its first job}"), shared with the tenant, written once
// (RunningSendNotices).
public static class RunningSendNoticePolicy
{
    public const string KeyPrefix = "send-result:";
    public static string NoticeKey(Guid firstJobId) => $"{KeyPrefix}{firstJobId:N}";
    // The bell keeps the newest of them, like the other server notices.
    public const int NoticeListLimit = 20;
    // The field of a browser's notice that names the jobs whose result it told (web notifications.ts).
    public const string ToldJobsField = "settledJobIds";
    // A send is told once both have passed (RunningSendNotices): BrowserFollowsFor since its correlation's last job was queued
    // (the browser follows a send 25 s and 30 min more after that, then writes what it knows; with a margin), and EndedFor
    // since its last job ended (the browser's last read of its jobs and the send of its notice come first).
    public static readonly TimeSpan BrowserFollowsFor = TimeSpan.FromMinutes(35);
    public static readonly TimeSpan EndedFor = TimeSpan.FromMinutes(1);
    // Only sends started within this window are told; an older one is İşlem Takibi's and the job alerts'.
    public static readonly TimeSpan StartedWithin = TimeSpan.FromDays(1);
    // The sends started before the release that brought these notices were told by the browser alone (its notices did not
    // name their jobs yet): never told a second time.
    public static readonly DateTimeOffset StartedFrom = new(2026, 12, 21, 0, 0, 0, TimeSpan.FromHours(3));
    public const int MaximumPerPass = 50;
    // Products named in the payload (the bell's Ayrıntı), the ones not done first; reasons named in the message.
    public const int NamedProducts = 50;
    public const int NamedReasons = 3;
    public const int ReasonLength = 300;
}

public static class RunningSendNoticeText
{
    public enum Result { Done, Partial, Failed, Reported, Cancelled, Replaced, Unknown }

    // One job of the send: what became of it and why it was not done (the job's own text).
    public sealed record JobOutcome(Result Result, string? Reason);

    public sealed record Notice(string Severity, string Title, string Message, string Href, string ActionLabel, int Done, int Failed, int Cancelled);

    // The job's result by its status and its code; partly: some of its variants were refused (its recorded answers).
    public static Result Of(string status, string? errorCode, string? summary, bool someRefused, bool allRefused)
    {
        if (errorCode?.Trim() == SupersededCode && status is "BLOCKED" or "DEAD" or "CANCELLED") return Result.Replaced;
        return status switch
        {
            "SUCCEEDED" => allRefused ? Result.Failed : someRefused ? Result.Partial : EndedUnknown(errorCode) ? Result.Unknown : Result.Done,
            "CANCELLED" => Result.Cancelled,
            "BLOCKED" when summary?.TrimStart().StartsWith(ReportedLead, StringComparison.Ordinal) == true => Result.Reported,
            _ => Result.Failed
        };
    }

    // A job that ended well without learning its result: a create batch that did not list every variant (the approval check
    // reads them), or a sale status request the marketplace took and the panel could not read back.
    private static bool EndedUnknown(string? errorCode) =>
        errorCode?.Trim() is { } code && (code == ProductBatchResultPolicy.IncompleteResultCode || code.EndsWith(SaleStatusUnconfirmedSuffix, StringComparison.Ordinal));

    // SaleStatusJobReport.Quiet: "{platform}_SALE_STATUS_UNCONFIRMED".
    public const string SaleStatusUnconfirmedSuffix = "_SALE_STATUS_UNCONFIRMED";

    private const string UnknownWords = "gönderildi ama sonucu bilinmiyor";

    // An update a newer update of the same product replaced before it reached the marketplace (MarketplaceJobProcessor): the
    // newer one tells the result.
    public const string SupersededCode = "PRODUCT_UPDATE_SUPERSEDED";

    // ProductJobService.HepsiburadaLateRead.ReportedLead: Hepsiburada's refusal that is read again later.
    public const string ReportedLead = "Hepsiburada ret bildirdi";

    private sealed record Words(string Noun, string Done, string NotDone);

    private static Words WordsOf(string operation) => operation switch
    {
        // Sent, not published: the job ends when the marketplace takes the batch, its approval can still be open.
        RunningSendPolicy.Publish => new("Ürün Yayını", "gönderildi", "yayınlanamadı"),
        RunningSendPolicy.Update => new("Ürün Bilgisi Güncellemesi", "güncellendi", "güncellenemedi"),
        RunningSendPolicy.Pictures => new("Görsel Gönderimi", "gönderildi", "gönderilemedi"),
        RunningSendPolicy.Price => new("Fiyat Gönderimi", "gönderildi", "gönderilemedi"),
        RunningSendPolicy.Stock => new("Stok Gönderimi", "gönderildi", "gönderilemedi"),
        RunningSendPolicy.SaleOpen => new("Satışa Açma", "satışa açıldı", "satışa açılamadı"),
        RunningSendPolicy.SaleClose => new("Satışa Kapatma", "satışa kapatıldı", "satışa kapatılamadı"),
        _ => new("Stok ve Fiyat Gönderimi", "gönderildi", "gönderilemedi")
    };

    // The operation in the bell's Ayrıntı ("İşlem").
    public static string Operation(string operation) => WordsOf(operation).Noun;

    // Null when there is nothing to tell: every job was replaced by a newer one, which tells its own result.
    // subject: the model the send is about (Çalışanlar's card), else null with products its count; productId: the card to open.
    public static Notice? For(string operation, string platformName, string? subject, int products, Guid? productId, string correlationId, IReadOnlyList<JobOutcome> jobs)
    {
        var counted = jobs.Where(job => job.Result != Result.Replaced).ToList();
        if (counted.Count == 0) return null;
        var words = WordsOf(operation);
        var done = counted.Count(job => job.Result is Result.Done or Result.Partial);
        var partial = counted.Count(job => job.Result == Result.Partial);
        var failed = counted.Where(job => job.Result is Result.Failed or Result.Reported).ToList();
        var cancelled = counted.Count(job => job.Result == Result.Cancelled);
        var unknown = counted.Count(job => job.Result == Result.Unknown);
        var reportedOnly = failed.Count > 0 && failed.All(job => job.Result == Result.Reported) && done == 0;

        var parts = new List<string>();
        if (counted.Count == 1)
        {
            parts.Add(done == 1 ? partial == 1 ? $"kısmen {words.Done}" : words.Done : unknown == 1 ? UnknownWords : cancelled == 1 ? "durduruldu" : reportedOnly ? "Hepsiburada ret bildirdi" : words.NotDone);
        }
        else
        {
            if (done > 0) parts.Add($"{done} / {counted.Count} kart {words.Done}{(partial > 0 ? $" ({partial} kartta bazı varyantlar reddedildi)" : "")}");
            if (failed.Count > 0) parts.Add($"{failed.Count} kart {(reportedOnly ? "için Hepsiburada ret bildirdi" : words.NotDone)}");
            if (unknown > 0) parts.Add($"{unknown} kart {UnknownWords}");
            if (cancelled > 0) parts.Add($"{cancelled} kart durduruldu");
        }
        // A reported refusal's text leads with the report and the reads to come; its reason is what follows that sentence.
        var reasons = Reasons(counted.Where(job => job.Result is Result.Failed or Result.Reported or Result.Partial)
            .Select(job => job.Result == Result.Reported ? AfterFirstSentence(job.Reason) : job.Reason));
        var lead = subject ?? (products > 1 ? $"{products} ürün" : "Ürün");
        var message = $"{lead}, {platformName}: {string.Join(", ", parts)}{(reasons.Length > 0 ? $": {reasons}" : "")}.";

        var title = reportedOnly ? "Hepsiburada Ret Bildirdi"
            : unknown > 0 && failed.Count == 0 && done == 0 ? $"{words.Noun} Sonucu Bilinmiyor"
            : failed.Count == 0 && partial == 0 && unknown == 0 ? done == 0 ? $"{words.Noun} Durduruldu" : $"{words.Noun} Tamamlandı"
            : done > 0 ? $"{words.Noun} Kısmen Tamamlandı" : $"{words.Noun} Tamamlanamadı";
        var severity = reportedOnly ? PanelNotificationSeverities.Warning
            : unknown > 0 && failed.Count == 0 && done == 0 ? PanelNotificationSeverities.Info
            : failed.Count == 0 && partial == 0 && unknown == 0 ? done == 0 ? PanelNotificationSeverities.Info : PanelNotificationSeverities.Success
            : done > 0 ? PanelNotificationSeverities.Warning : PanelNotificationSeverities.Error;
        // The card's own links (Çalışanlar): the product of a send about one model, else the send's jobs in İşlem Takibi.
        var (href, action) = productId is { } id ? ($"/products/{id}", "Ürünü Aç") : ($"/jobs?ara={Uri.EscapeDataString(correlationId)}", "İşlem Takibi");
        return new(severity, title, Fit(message), href, action, done, failed.Count, cancelled);
    }

    // "neden 1; neden 2; neden 3 ve 2 neden daha": each once, cut at a word without a trailing ellipsis.
    private static string Reasons(IEnumerable<string?> reasons)
    {
        var unique = reasons.Select(reason => reason?.Trim().TrimEnd('.', ' ') ?? "").Where(reason => reason.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        var shown = unique.Take(RunningSendNoticePolicy.NamedReasons).Select(reason => Cut(reason, RunningSendNoticePolicy.ReasonLength));
        var rest = unique.Count - RunningSendNoticePolicy.NamedReasons;
        return string.Join("; ", shown) + (rest > 0 ? $" ve {rest} neden daha" : "");
    }

    private static string? AfterFirstSentence(string? text)
    {
        var value = text?.Trim() ?? "";
        var end = value.IndexOf(". ", StringComparison.Ordinal);
        return end < 0 ? value : value[(end + 2)..];
    }

    private static string Cut(string text, int length)
    {
        if (text.Length <= length) return text;
        var space = text.LastIndexOf(' ', length);
        return text[..(space > length / 2 ? space : length)].TrimEnd(',', ';', ':', ' ');
    }

    private static string Fit(string message) =>
        message.Length <= PanelNotificationPolicy.MaximumMessageLength ? message : Cut(message, PanelNotificationPolicy.MaximumMessageLength - 1) + ".";
}
