using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Stage 4 (plan 2 Dec 2026): the problem records as one set, and the one count every counter reads. A problem is an issue
// record of a state-derived kind (OperationalIssueKinds.StateDerived) or an offer the automatic send cannot take
// (OFFER_UNSENDABLE) of the tenant, of no connection (a tenant-wide job) or of a connection not deleted. Open: not resolved; it counts while nobody marked it "Görüldü" (owner, 3 Dec 2026).
public static class OperationalProblems
{
    public static readonly string[] Kinds = [.. OperationalIssueKinds.StateDerived, OperationalIssueKinds.OrderLineUnmatched, OperationalIssueKinds.OfferUnsendable, OperationalIssueKinds.InvoiceReadFailing, OperationalIssueKinds.ReconcileOpenDiff,
        OperationalIssueKinds.InvoiceResendFailed];

    // The kinds that keep one record per variant, the variant's id their subject.
    internal static readonly string?[] VariantKinds = [OperationalIssueKinds.ListingMissing, OperationalIssueKinds.OfferUnsendable];

    // "Diğer" (review 3 Dec 2026): the open issues of the older writers (no kind: a held Trendyol price, an order not imported
    // yet, a return, a package move). Listed on request only, never counted: their writers keep their own state. The listings the panel has
    // no product for are not among them: information, listed by themselves (UnmatchedListings).
    public const string OtherKind = "OTHER";

    // C-05: the notice of a run that found listings missing (one per connection) names no product; each of its variants has its own
    // "İlan Bulunamadı" record, which closes when the listing is back, so the notice is not listed beside them.
    private const string MissingListingsNotice = "LISTING_NOT_FOUND";

    public static IQueryable<OperationalIssue> Others(AppDbContext db, Guid tenantId)
    {
        var offerPrefix = PriceInventoryOfferIssues.KeyPrefix;
        return db.OperationalIssues.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Kind == null && x.Code != MissingListingsNotice && x.Code != OrphanedOperationalIssues.MappingUnmatchedCode && !x.DedupeKey.StartsWith(offerPrefix)
                && (x.ConnectionId == null || db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == x.ConnectionId && connection.Status != "DELETED")));
    }

    // An invoice job's failure or review is not a problem here (owner: invoice reviews stay out of the problem counter): the
    // Faturalar screen counts the invoice itself (InvoiceProblemNoticePolicy.Classify), so it is never counted twice.
    private static readonly string[] InvoiceJobTypes = OperationalIssueResolveRules.InvoiceJobTypes;

    public static IQueryable<OperationalIssue> Records(AppDbContext db, Guid tenantId) =>
        db.OperationalIssues.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Kind != null && Kinds.Contains(x.Kind)
                && !((x.Kind == OperationalIssueKinds.JobFailed || x.Kind == OperationalIssueKinds.JobPartial) && x.Subject != null && InvoiceJobTypes.Contains(x.Subject))
                && (x.ConnectionId == null || db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == x.ConnectionId && connection.Status != "DELETED")));

    // The rows the counters count: open and unseen.
    public static IQueryable<OperationalIssue> Counted(AppDbContext db, Guid tenantId) =>
        Records(db, tenantId).Where(SeenMarks.IssueUnseen);

    public static async Task<OperationalProblemCountsView> CountsAsync(AppDbContext db, Guid tenantId, CancellationToken cancellationToken)
    {
        var perVariant = VariantKinds;
        var groups = await Records(db, tenantId).Where(x => x.Status == IssueStatus.Resolved || !perVariant.Contains(x.Kind))
            // Open and unseen, open and seen (SeenMarks.IssueUnseen, IssueSeen), closed: one read, grouped.
            .GroupBy(x => new { x.ConnectionId, Resolved = x.Status == IssueStatus.Resolved, Seen = x.AcknowledgedAt != null })
            .Select(group => new { group.Key.ConnectionId, group.Key.Resolved, group.Key.Seen, Count = group.Count() })
            .ToListAsync(cancellationToken);
        // One product's sizes are one problem (ListRowsAsync); the closed ones stay counted as records.
        groups.AddRange((await ListRowsAsync(db, tenantId, Records(db, tenantId).Where(x => x.Status != IssueStatus.Resolved && perVariant.Contains(x.Kind)), cancellationToken))
            .Select(row => new { row[0].ConnectionId, Resolved = false, row[0].Seen, Count = 1 }));
        var open = groups.Where(x => !x.Resolved && !x.Seen).Sum(x => x.Count);
        var seen = groups.Where(x => !x.Resolved && x.Seen).Sum(x => x.Count);
        var history = groups.Where(x => x.Resolved).Sum(x => x.Count);
        var connections = groups.Where(x => !x.Resolved && x.ConnectionId is not null)
            .GroupBy(x => x.ConnectionId!.Value)
            .Select(group => new ConnectionProblemCountView(group.Key, group.Where(x => !x.Seen).Sum(x => x.Count), group.Where(x => x.Seen).Sum(x => x.Count)))
            .OrderBy(x => x.ConnectionId)
            .ToList();
        return new OperationalProblemCountsView(open, seen, history, connections);
    }

    internal sealed record ListedIssue(Guid Id, Guid? ConnectionId, string? Kind, string? Subject, string Summary, bool Seen, bool Reopened);

    // The open problems as the list's rows, newest first: the sizes of one product with the same problem on a store are one row
    // (owner, L52-R1), at the place of its newest record, by the list's own key (problem-groups.ts groupProblems): the shown sentence
    // without the size's stock code, and whether the row reads Yeniden Açıldı (a seen one reads Görüldü either way). The sentence, not
    // the code: a listing not found and one refused share the code. A variant the panel no longer has is a row by itself.
    internal static async Task<List<List<ListedIssue>>> ListRowsAsync(AppDbContext db, Guid tenantId, IQueryable<OperationalIssue> open, CancellationToken cancellationToken)
    {
        var issues = await open.OrderByDescending(x => x.LastSeenAt).ThenByDescending(x => x.Id)
            .Select(x => new ListedIssue(x.Id, x.ConnectionId, x.Kind, x.Subject, x.Summary, x.AcknowledgedAt != null, x.AcknowledgedAt == null && x.ReopenedAt != null)).ToListAsync(cancellationToken);
        static Guid? VariantOf(ListedIssue issue) => VariantKinds.Contains(issue.Kind) && Guid.TryParse(issue.Subject, out var id) ? id : null;
        var variantIds = issues.Select(VariantOf).OfType<Guid>().Distinct().ToArray();
        var productOf = variantIds.Length == 0 ? [] : await db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && variantIds.Contains(x.Id))
            .Select(x => new { x.Id, x.ProductId, x.Sku }).ToDictionaryAsync(x => x.Id, cancellationToken);
        return [.. issues
            .GroupBy(x => VariantOf(x) is { } id && productOf.TryGetValue(id, out var variant)
                ? (x.ConnectionId, x.Kind, x.Seen, x.Reopened, About: variant.ProductId, Sentence: WithoutSku(OperationalProblemService.Sentence(x.Summary), variant.Sku))
                : (x.ConnectionId, x.Kind, x.Seen, x.Reopened, About: x.Id, Sentence: ""))
            .Select(row => row.ToList())];
    }

    // problem-groups.ts withoutSku.
    private static string WithoutSku(string sentence, string sku) =>
        sku.Length == 0 ? sentence : sentence.Replace($"'{sku}': ", "", StringComparison.Ordinal).Replace(sku, "…", StringComparison.Ordinal);
}

public sealed class OperationalProblemService(AppDbContext db) : IOperationalProblemService
{
    public Task<OperationalProblemCountsView> CountsAsync(Guid tenantId, CancellationToken cancellationToken) => OperationalProblems.CountsAsync(db, tenantId, cancellationToken);

    // The unreadable orders and returns are left out: their own link, for the owner and the administrators, stands beside the list.
    private static readonly string[] ElsewhereKinds =
        [PlatformProblemKinds.PriceStockRejected, PlatformProblemKinds.PriceRejected, PlatformProblemKinds.StockRejected, PlatformProblemKinds.StockDifference, PlatformProblemKinds.InvoiceProblem];

    public async Task<IReadOnlyList<ProblemElsewhereView>> ElsewhereAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var tenant = await db.Tenants.AsNoTracking().SingleAsync(row => row.Id == tenantId, cancellationToken);
        var judged = await PlatformTenantProblems.ReadAsync(db, tenant, null, TimeProvider.System.GetUtcNow(), cancellationToken, countOnly: true);
        return [.. judged.Problems.Where(problem => ElsewhereKinds.Contains(problem.Kind) && problem.ConnectionId is not null)
            .Select(problem => (Problem: problem, Text: PlatformTenantNotices.Of(problem.Kind, problem.ConnectionId, problem.PlatformCode, problem.Count, problem.Code)!))
            .Select(row => new ProblemElsewhereView(row.Problem.Kind, row.Problem.ConnectionId!.Value, row.Problem.PlatformCode!, row.Text.Title, row.Problem.Count, row.Problem.Since, row.Text.Href))];
    }

    public async Task<OperationalProblemsView> ListAsync(Guid tenantId, OperationalProblemQuery request, CancellationToken cancellationToken)
    {
        var tab = (request.Tab?.Trim().ToLowerInvariant()) switch
        {
            null or "" or "open" => "open",
            "seen" => "seen",
            "history" => "history",
            _ => throw new RequestArgumentException("tab open, seen ya da history olmalıdır.")
        };
        var kind = request.Kind?.Trim().ToUpperInvariant();
        var other = kind == OperationalProblems.OtherKind;
        var unmatched = kind == UnmatchedListingNoticePolicy.ListKind;
        // The records without a kind: their store is in the key, and they are paged one by one.
        var unkinded = other || unmatched;
        if (!string.IsNullOrEmpty(kind) && !unkinded && !OperationalProblems.Kinds.Contains(kind)) throw new RequestArgumentException("Bilinmeyen sorun türü.");
        var platform = request.Platform?.Trim().ToUpperInvariant();
        var query = unmatched ? UnmatchedListings.Records(db, tenantId) : other ? OperationalProblems.Others(db, tenantId) : OperationalProblems.Records(db, tenantId);
        query = tab switch
        {
            "open" => query.Where(SeenMarks.IssueUnseen),
            "seen" => query.Where(SeenMarks.IssueSeen),
            _ => query.Where(x => x.Status == IssueStatus.Resolved)
        };
        if (!string.IsNullOrEmpty(kind) && !unkinded) query = query.Where(x => x.Kind == kind);
        if (request.ConnectionId is { } connectionId) query = unkinded ? OtherIssueConnections.Of(query, [connectionId]) : query.Where(x => x.ConnectionId == connectionId);
        if (!string.IsNullOrEmpty(platform) && unkinded)
            query = OtherIssueConnections.Of(query, await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.PlatformCode == platform).Select(x => x.Id).ToListAsync(cancellationToken));
        else if (!string.IsNullOrEmpty(platform))
            query = query.Where(x => x.ConnectionId != null && db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == x.ConnectionId && connection.PlatformCode == platform));
        var (issues, total) = await PageAsync(query, tab, unkinded, tenantId, request, cancellationToken);
        var items = await DescribeAsync(tenantId, issues, cancellationToken);
        return new OperationalProblemsView(items, request.Page, request.PageSize, total, await OperationalProblems.CountsAsync(db, tenantId, cancellationToken));
    }

    // The page's records. Açık and Görülenler page the list's rows, so a product's sizes are never split between two pages and the total is the
    // tab's own number; Geçmiş and Diğer page their records.
    private async Task<(List<OperationalIssue> Issues, int Total)> PageAsync(IQueryable<OperationalIssue> query, string tab, bool unkinded, Guid tenantId, OperationalProblemQuery request, CancellationToken cancellationToken)
    {
        var skip = (request.Page - 1) * request.PageSize;
        if (tab == "history" || unkinded)
        {
            var ordered = tab == "history"
                ? query.OrderByDescending(x => x.ResolvedAt).ThenByDescending(x => x.Id)
                : query.OrderByDescending(x => x.LastSeenAt).ThenByDescending(x => x.Id);
            return (await ordered.Skip(skip).Take(request.PageSize).ToListAsync(cancellationToken), await query.CountAsync(cancellationToken));
        }
        var rows = await OperationalProblems.ListRowsAsync(db, tenantId, query, cancellationToken);
        var ids = rows.Skip(skip).Take(request.PageSize).SelectMany(row => row).Select(x => x.Id).ToArray();
        var found = ids.Length == 0 ? [] : await query.Where(x => ids.Contains(x.Id)).ToDictionaryAsync(x => x.Id, cancellationToken);
        return ([.. ids.Where(found.ContainsKey).Select(id => found[id])], rows.Count);
    }

    // The page's rows with their connection, the newest failed job's code and a missing listing's product, in one query each.
    private async Task<List<OperationalProblemView>> DescribeAsync(Guid tenantId, List<OperationalIssue> issues, CancellationToken cancellationToken)
    {
        var stores = await OtherIssueConnections.ReadAsync(db, tenantId, issues, cancellationToken);
        var connectionIds = stores.Values.Distinct().ToArray();
        var connections = connectionIds.Length == 0 ? [] : await db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == tenantId && connectionIds.Contains(x.Id))
            .Select(x => new { x.Id, x.PlatformCode, x.DisplayName })
            .ToDictionaryAsync(x => x.Id, cancellationToken);
        var jobIds = issues.Where(x => x.LastJobId is not null).Select(x => x.LastJobId!.Value).Distinct().ToArray();
        var codes = jobIds.Length == 0 ? [] : await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && jobIds.Contains(x.Id))
            .Select(x => new { x.Id, x.LastErrorCode })
            .ToDictionaryAsync(x => x.Id, x => x.LastErrorCode, cancellationToken);
        var refusals = await RefusedSendRows.ReadAsync(db, tenantId, issues, codes, connections.ToDictionary(x => x.Key, x => x.Value.PlatformCode), cancellationToken);
        var named = await OtherIssueVariants.ReadAsync(db, tenantId, issues, cancellationToken);
        Guid? VariantOf(OperationalIssue issue) => VariantKind(issue.Kind) && Guid.TryParse(issue.Subject, out var id) ? id : named.GetValueOrDefault(issue.Id)?.VariantId;
        var variantIds = issues.Select(VariantOf).OfType<Guid>().Distinct().ToArray();
        var variants = variantIds.Length == 0 ? [] : await (
                from variant in db.ProductVariants.AsNoTracking()
                join product in EffectiveCatalog.Products(db) on variant.ProductId equals product.Id
                where variant.TenantId == tenantId && product.TenantId == tenantId && variantIds.Contains(variant.Id)
                select new { variant.Id, ProductId = product.Id, product.Title, variant.Sku, variant.ModelCode, variant.OptionSignature })
            .ToDictionaryAsync(x => x.Id, cancellationToken);
        var links = variantIds.Length == 0 ? [] : await db.MarketplaceVariantLinks.AsNoTracking()
            .Where(x => x.TenantId == tenantId && connectionIds.Contains(x.ConnectionId) && variantIds.Contains(x.VariantId))
            .Select(x => new { x.ConnectionId, x.VariantId, x.HealthStatus })
            .ToListAsync(cancellationToken);
        return issues.Select(issue =>
        {
            var connection = stores.TryGetValue(issue.Id, out var id) && connections.TryGetValue(id, out var found) ? found : null;
            var variant = VariantOf(issue) is { } variantId && variants.TryGetValue(variantId, out var known) ? known : null;
            var health = variant is null || issue.Kind != OperationalIssueKinds.ListingMissing ? null : links.FirstOrDefault(x => x.ConnectionId == issue.ConnectionId && x.VariantId == variant.Id)?.HealthStatus;
            var code = issue.LastJobId is { } jobId ? codes.GetValueOrDefault(jobId) : null;
            var (headline, nextStep) = Text(issue, code, refusals.GetValueOrDefault(issue.Id));
            var unmatched = issue.Kind is null && issue.Code == OrphanedOperationalIssues.MappingUnmatchedCode;
            // A listing without a panel product: its own title, and the code to look for among the products.
            var listing = unmatched && variant is null && issue.Status != IssueStatus.Resolved ? UnmatchedListings.Read(issue.Summary) : null;
            return new OperationalProblemView(
                issue.Id, connection?.Id ?? issue.ConnectionId, connection?.PlatformCode, connection?.DisplayName,
                unmatched ? UnmatchedListingNoticePolicy.ListKind : issue.Kind ?? OperationalProblems.OtherKind, issue.Kind is null ? null : issue.Subject,
                OperationalIssueShownText.ForMarketplace(listing?.Sentence ?? headline, connection?.PlatformCode)!, issue.Status.ToString(),
                issue.FirstSeenAt, issue.LastSeenAt, issue.OccurrenceCount, issue.ReopenedAt, issue.ResolvedAt, issue.ResolutionKind, issue.AcknowledgedAt, issue.AcknowledgedByName,
                issue.LastJobId, code, variant?.ProductId, variant?.Title ?? listing?.Title, variant is null ? null : PriceStockMonitorService.VariantLabel(variant.OptionSignature),
                variant is null ? null : named.GetValueOrDefault(issue.Id)?.Code ?? variant.Sku, health,
                OperationalIssueResolveRules.UserMayResolve(issue),
                nextStep, variant?.ModelCode ?? listing?.Code);
        }).ToList();
    }

    private static bool VariantKind(string? kind) => OperationalProblems.VariantKinds.Contains(kind);

    // What the row says and what to do next: a refused send's own sentence first, else the record's text; a product waiting
    // for its Hepsiburada listing says when it is sent again.
    private static (string Headline, string? NextStep) Text(OperationalIssue issue, string? code, VariantIssueText.Row? refusal)
    {
        var waitsForListing = issue.Code == VariantIssueText.ListingPendingCode && issue.Status != IssueStatus.Resolved;
        return (refusal?.Headline ?? Headline(issue, code), refusal?.NextStep ?? (waitsForListing ? VariantIssueText.ListingPendingNext : null));
    }

    // The record's summary is written Turkish by the issue sync; a row the sync has not rewritten yet still carries a
    // code's text or nothing English (the job kinds read their code again here).
    private static string Headline(OperationalIssue issue, string? code) => issue.Kind switch
    {
        OperationalIssueKinds.JobFailed or OperationalIssueKinds.JobPartial when code is not null && JobErrorMessages.Messages.ContainsKey(code.Trim().ToUpperInvariant())
            => OperationalProblemText.JobReason(issue.Kind, code, null),
        OperationalIssueKinds.JobFailed or OperationalIssueKinds.JobPartial => OperationalProblemText.JobReason(issue.Kind, null, issue.Summary),
        // The row names the model above the sentence.
        OperationalIssueKinds.StockShortfall => StockShortfallNotices.ModelSentence,
        null => OperationalProblemText.Turkish(VariantIssueText.Compact(OperationalIssueShownText.Of(issue.Summary))) ?? "Ayrıntısı Türkçe kaydedilmemiş bir operasyon kaydı.",
        _ => Sentence(issue.Summary)
    };

    // The sentence of a kind that keeps its own summary (the variant kinds among them).
    internal static string Sentence(string summary) => OperationalProblemText.Turkish(OperationalIssueShownText.Of(summary)) ?? OperationalIssueShownText.Of(summary);
}
