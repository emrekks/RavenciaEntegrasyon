using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// ORDER_LINE_VARIANT_UNMATCHED: a sale whose code no panel variant answers takes nothing from the stock. One record per code of a
// connection, written by the rematch pass of the order reads alone (OrderIngestionService.RematchUnmatchedOrderLines), which closes it
// once the code matches or no line has it any more. Since 26 Dec 2026 it is a counted problem of its own kind (ORDER_LINE_UNMATCHED);
// before, it had none and stood under "Diğer", uncounted.
internal static class UnmatchedOrderLineNotices
{
    public const string IssueCode = "ORDER_LINE_VARIANT_UNMATCHED";
    public const string KeyPrefix = "order-line-variant-unmatched:";

    public static string ConnectionPrefix(Guid connectionId) => $"{KeyPrefix}{connectionId:N}:";

    // How long a new store may leave its products unread before its unmatched sales count.
    public static readonly TimeSpan ProductsWithin = TimeSpan.FromDays(3);

    // A new store's orders are read before its products, so at first no code has a variant to match: a record for each of them told the
    // owner to create variants the product import brings anyway (31 Dec 2026). Until its products are read the pass matches and stays silent.
    public static Task<bool> WaitForProductsAsync(AppDbContext db, Guid tenantId, Guid connectionId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var since = now - ProductsWithin;
        return db.PlatformConnections.AnyAsync(x => x.TenantId == tenantId && x.Id == connectionId && x.ConnectedAt > since
            && (x.FirstSendState == FirstSendStates.Orders || x.FirstSendState == FirstSendStates.Products), cancellationToken);
    }

    // What a pass saw of one code: the shown code, the sentence, and when the panel first had the newest order with it.
    public sealed record Sighting(string Key, string? Code, string Summary, DateTimeOffset NewestOrderAt);

    // A pass that finds the same lines again only keeps the record alive, at most hourly; a new order with the code changes its
    // sentence, and one the panel got after the owner's "Görüldü" makes it count again. The bell rings when the record opens or opens
    // again (OperationalIssueAlerts), never for another order of an open one.
    // passStartedAt: the start of a rematch pass read in several batches; a record this pass sees is marked seen in it, so the
    // pass's last batch does not resolve it.
    // openOnly: a record that is open is kept, none is opened (WaitForProductsAsync).
    public static async Task RecordAsync(AppDbContext db, Guid tenantId, Guid connectionId, Sighting seen, DateTimeOffset now, DateTimeOffset? passStartedAt, CancellationToken cancellationToken, bool openOnly = false)
    {
        var issue = db.OperationalIssues.Local.FirstOrDefault(x => x.TenantId == tenantId && x.DedupeKey == seen.Key)
            ?? await db.OperationalIssues.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.DedupeKey == seen.Key, cancellationToken);
        if (openOnly && issue is null or { Status: IssueStatus.Resolved }) return;
        if (issue is null)
        {
            issue = new OperationalIssue
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                DedupeKey = seen.Key,
                Code = IssueCode,
                Summary = seen.Summary,
                Status = IssueStatus.Open,
                FirstSeenAt = now,
                LastSeenAt = now,
                OccurrenceCount = 1
            };
            Describe(issue, connectionId, seen.Code);
            db.OperationalIssues.Add(issue);
            return;
        }
        // An open record from before the kind takes it here, already announced: it is no news for the bell.
        if (issue.Kind is null && issue.Status != IssueStatus.Resolved) issue.NotifiedOpenCount = issue.OpenCount;
        Describe(issue, connectionId, seen.Code);
        if (issue.AcknowledgedAt is { } markedAt && seen.NewestOrderAt > markedAt) SeenMarks.Clear(issue);
        var resolved = issue.Status == IssueStatus.Resolved;
        if (resolved) IssueRecorder.Reopen(issue, now);
        if (resolved || !string.Equals(issue.Summary, seen.Summary, StringComparison.Ordinal))
        {
            issue.ResolvedAt = null;
            issue.Summary = seen.Summary;
            issue.LastSeenAt = now;
            issue.OccurrenceCount++;
        }
        else if (now - issue.LastSeenAt >= TimeSpan.FromHours(1) || passStartedAt is { } started && issue.LastSeenAt < started) issue.LastSeenAt = now;
    }

    private static void Describe(OperationalIssue issue, Guid connectionId, string? code)
    {
        issue.Code = IssueCode;
        issue.Kind = OperationalIssueKinds.OrderLineUnmatched;
        issue.ConnectionId = connectionId;
        var subject = string.IsNullOrWhiteSpace(code) ? "Kodsuz Ürün" : code.Trim();
        issue.Subject = subject.Length > 256 ? subject[..256] : subject;
    }
}
