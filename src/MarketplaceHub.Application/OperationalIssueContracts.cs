namespace MarketplaceHub.Application;

// Sorun yaşam döngüsü (plan 2 Dec 2026, stage 3): one problem record per connection, kind and subject
// (ops.operational_issues with Kind set). Open: not resolved; a "Görüldü" mark only takes it off the counters. History:
// resolved within the retention (30 days), with how it closed (AUTO, USER, STALE).
public sealed record OperationalIssueView(
    Guid Id,
    Guid? ConnectionId,
    string Kind,
    string? Subject,
    string Code,
    string Summary,
    string Status,
    DateTimeOffset FirstSeenAt,
    DateTimeOffset LastSeenAt,
    int OccurrenceCount,
    DateTimeOffset? ReopenedAt,
    DateTimeOffset? ResolvedAt,
    string? ResolutionKind,
    DateTimeOffset? AcknowledgedAt,
    string? AcknowledgedByName,
    Guid? LastJobId,
    // "Çözüldü İşaretle" is offered: a kind that cannot close by itself, never an invoice (owner, 2 Dec 2026).
    bool CanResolve);

public sealed record OperationalIssuesView(IReadOnlyList<OperationalIssueView> Items, int Page, int PageSize, int TotalCount);

public interface IOperationalIssueService
{
    // A connection's problem records, state "open" (default) or "history", newest first. CONNECTION_NOT_FOUND (404) for
    // another tenant's or a deleted connection.
    Task<ServiceResult<OperationalIssuesView>> ListAsync(Guid tenantId, Guid connectionId, string? state, int page, int pageSize, CancellationToken cancellationToken);
    // "Görüldü" (clear: "Geri Al"). On a job kind it marks (unmarks) the issue's open failed jobs in İşlem Takibi too, so the
    // job and the issue say the same. Never closes or reopens the issue.
    Task<ServiceResult<OperationalIssueView>> AcknowledgeAsync(Guid tenantId, Guid issueId, bool clear, Guid actorUserId, string correlationId, CancellationToken cancellationToken);
    // "Çözüldü İşaretle": only where CanResolve; ISSUE_NOT_RESOLVABLE (409) otherwise. A review job kind marks its jobs seen.
    Task<ServiceResult<OperationalIssueView>> ResolveAsync(Guid tenantId, Guid issueId, Guid actorUserId, string correlationId, CancellationToken cancellationToken);
}

// Stage 4 (plan 2 Dec 2026): İşlem Takibi › Sorunlar, every connection's problem records in one list. Tab "open" (unseen
// open problems: the counters' own rows), "seen" (open, marked "Görüldü") or "history" (closed within the retention).
// Headline is the problem in Turkish (OperationalProblemText): a marketplace's or the server's English sentence is never
// shown; ErrorCode is the newest failed job's code (job kinds). The variant fields name a missing listing's product.
public sealed record OperationalProblemView(
    Guid Id,
    Guid? ConnectionId,
    string? PlatformCode,
    string? ConnectionName,
    string Kind,
    string? Subject,
    string Headline,
    string Status,
    DateTimeOffset FirstSeenAt,
    DateTimeOffset LastSeenAt,
    int OccurrenceCount,
    DateTimeOffset? ReopenedAt,
    DateTimeOffset? ResolvedAt,
    string? ResolutionKind,
    DateTimeOffset? AcknowledgedAt,
    string? AcknowledgedByName,
    Guid? LastJobId,
    string? ErrorCode,
    Guid? ProductId,
    string? ProductTitle,
    string? VariantLabel,
    string? Sku,
    string? LinkHealth,
    bool CanResolve,
    // The row's second line: what to do when it is known, else where the variants' own reasons are (VariantIssueText); null for none.
    string? NextStep,
    string? ModelCode);

// The one problem count every counter reads (OperationalProblems.CountsAsync): Open is the unseen open problems (the Sorun
// cell, the "N Konu Bekliyor" pill, the menu badge, the Sorunlar window's Açık tab), Seen the open ones marked
// "Görüldü"; per connection the same two, so Sorunlu Bağlantı is the connections with Open > 0. Invoice reviews and the
// unreadable orders keep their own counters and are not in it.
public sealed record OperationalProblemCountsView(int Open, int Seen, int History, IReadOnlyList<ConnectionProblemCountView> Connections);

public sealed record ConnectionProblemCountView(Guid ConnectionId, int Open, int Seen);

// TotalCount: the rows of the whole list, one for a product's sizes under Açık and Görülenler (Items then holds each of the page's rows with all
// its records, so it can be longer than PageSize); the records under Geçmiş and Diğer.
public sealed record OperationalProblemsView(IReadOnlyList<OperationalProblemView> Items, int Page, int PageSize, int TotalCount, OperationalProblemCountsView Counts);

public sealed record OperationalProblemQuery(string? Tab, string? Platform, string? Kind, Guid? ConnectionId, int Page, int PageSize);

// What waits on another screen and is not in the count above: refused prices and stocks (the send log), stock differences (the comparison) and invoices
// (Faturalar). The Admin Paneli has none of it: it is the shop's work (ShopWork). Title names the store and the number; Href opens the list it counts.
public sealed record ProblemElsewhereView(string Kind, Guid ConnectionId, string PlatformCode, string Title, int Count, DateTimeOffset? Since, string Href);

public interface IOperationalProblemService
{
    Task<IReadOnlyList<ProblemElsewhereView>> ElsewhereAsync(Guid tenantId, CancellationToken cancellationToken);
    Task<OperationalProblemsView> ListAsync(Guid tenantId, OperationalProblemQuery query, CancellationToken cancellationToken);
    Task<OperationalProblemCountsView> CountsAsync(Guid tenantId, CancellationToken cancellationToken);
}

// The Turkish words of a problem (owner, 3 Dec 2026: the server's English sentence is not shown). A text counts as
// Turkish when it carries a Turkish letter; any other text (a marketplace's or the framework's English message) is left out.
public static class OperationalProblemText
{
    private const string TurkishLetters = "çğıöşüÇĞİÖŞÜ";

    public static string? Turkish(string? text)
    {
        var trimmed = text?.Trim();
        return string.IsNullOrEmpty(trimmed) || !IsTurkish(trimmed) ? null : VariantIssueText.Shorten(trimmed, 300);
    }

    public static bool IsTurkish(string text) => text.IndexOfAny(TurkishLetters.ToCharArray()) >= 0;

    // A failed job's reason: the code's Turkish text (JobErrorMessages), else the job's own summary when it is Turkish, else
    // the kind's plain sentence. The code itself stays on the row (ErrorCode), never in the sentence.
    public static string JobReason(string kind, string? code, string? summary)
    {
        if (code is not null && JobErrorMessages.Messages.TryGetValue(code.Trim().ToUpperInvariant(), out var known)) return known;
        return Turkish(JobErrorMessages.Display(null, summary)) ?? (kind == MarketplaceHub.Domain.OperationalIssueKinds.JobPartial
            ? "İş kısmen tamamlandı ve kararınızı bekliyor; ayrıntısı İşi Aç'ta."
            : "İş tamamlanamadı; pazaryerinin ya da panelin yanıtı İşi Aç'ta.");
    }

    // The class of a read's error: its code (the text before a ':'), upper case, at most 128 characters; null for none.
    public static string? ErrorClass(string? lastError)
    {
        var text = lastError?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        var colon = text.IndexOf(':');
        var code = (colon > 0 ? text[..colon] : text).Trim().ToUpperInvariant();
        return code.Length > 128 ? code[..128] : code;
    }

    // A failing read: what fails and how many times in a row, the last error only when it is Turkish.
    public static string SyncFailing(string resourceType, int failures, string? lastError)
    {
        var reason = Turkish(lastError);
        return $"{AttentionNoticePolicy.ResourceLabel(resourceType)} art arda {failures} kez başarısız oldu{(reason is null ? "" : $" (son hata: {reason.TrimEnd('.')})")}.";
    }
}

