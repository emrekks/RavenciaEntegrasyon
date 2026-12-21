using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Stage 4 (plan 2 Dec 2026): the problem records as one set, and the one count every counter reads. A problem is an issue
// record of a state-derived kind (OperationalIssueKinds.StateDerived) or an offer the automatic send cannot take
// (OFFER_UNSENDABLE) of the tenant, of no connection (a tenant-wide job) or of a connection not deleted. Open: not resolved; it counts while nobody marked it "Görüldü" (owner, 3 Dec 2026).
public static class OperationalProblems
{
    public static readonly string[] Kinds = [.. OperationalIssueKinds.StateDerived, OperationalIssueKinds.OfferUnsendable, OperationalIssueKinds.InvoiceReadFailing, OperationalIssueKinds.ReconcileOpenDiff];

    // "Diğer" (review 3 Dec 2026): the open issues of the older writers (no kind: a held Trendyol price, an order not imported
    // yet, a return, a package move). Listed on request only, never counted: their writers keep their own state.
    public const string OtherKind = "OTHER";

    public static IQueryable<OperationalIssue> Others(AppDbContext db, Guid tenantId)
    {
        var offerPrefix = PriceInventoryOfferIssues.KeyPrefix;
        return db.OperationalIssues.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Kind == null && !x.DedupeKey.StartsWith(offerPrefix)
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
        var groups = await Records(db, tenantId)
            // Open and unseen, open and seen (SeenMarks.IssueUnseen, IssueSeen), closed: one read, grouped.
            .GroupBy(x => new { x.ConnectionId, Resolved = x.Status == IssueStatus.Resolved, Seen = x.AcknowledgedAt != null })
            .Select(group => new { group.Key.ConnectionId, group.Key.Resolved, group.Key.Seen, Count = group.Count() })
            .ToListAsync(cancellationToken);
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
}

public sealed class OperationalProblemService(AppDbContext db) : IOperationalProblemService
{
    public Task<OperationalProblemCountsView> CountsAsync(Guid tenantId, CancellationToken cancellationToken) => OperationalProblems.CountsAsync(db, tenantId, cancellationToken);

    public async Task<OperationalProblemsView> ListAsync(Guid tenantId, OperationalProblemQuery request, CancellationToken cancellationToken)
    {
        var tab = (request.Tab?.Trim().ToLowerInvariant()) switch
        {
            null or "" or "open" => "open",
            "seen" => "seen",
            "history" => "history",
            _ => throw new ArgumentException("tab open, seen ya da history olmalıdır.")
        };
        var kind = request.Kind?.Trim().ToUpperInvariant();
        var other = kind == OperationalProblems.OtherKind;
        if (!string.IsNullOrEmpty(kind) && !other && !OperationalProblems.Kinds.Contains(kind)) throw new ArgumentException("Bilinmeyen sorun türü.");
        var platform = request.Platform?.Trim().ToUpperInvariant();
        var query = other ? OperationalProblems.Others(db, tenantId) : OperationalProblems.Records(db, tenantId);
        query = tab switch
        {
            "open" => query.Where(SeenMarks.IssueUnseen),
            "seen" => query.Where(SeenMarks.IssueSeen),
            _ => query.Where(x => x.Status == IssueStatus.Resolved)
        };
        if (!string.IsNullOrEmpty(kind) && !other) query = query.Where(x => x.Kind == kind);
        if (request.ConnectionId is { } connectionId) query = query.Where(x => x.ConnectionId == connectionId);
        if (!string.IsNullOrEmpty(platform))
            query = query.Where(x => x.ConnectionId != null && db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == x.ConnectionId && connection.PlatformCode == platform));
        var total = await query.CountAsync(cancellationToken);
        var ordered = tab == "history"
            ? query.OrderByDescending(x => x.ResolvedAt).ThenByDescending(x => x.Id)
            : query.OrderByDescending(x => x.LastSeenAt).ThenByDescending(x => x.Id);
        var issues = await ordered.Skip((request.Page - 1) * request.PageSize).Take(request.PageSize).ToListAsync(cancellationToken);
        var items = await DescribeAsync(tenantId, issues, cancellationToken);
        return new OperationalProblemsView(items, request.Page, request.PageSize, total, await OperationalProblems.CountsAsync(db, tenantId, cancellationToken));
    }

    // The page's rows with their connection, the newest failed job's code and a missing listing's product, in one query each.
    private async Task<List<OperationalProblemView>> DescribeAsync(Guid tenantId, List<OperationalIssue> issues, CancellationToken cancellationToken)
    {
        var connectionIds = issues.Where(x => x.ConnectionId is not null).Select(x => x.ConnectionId!.Value).Distinct().ToArray();
        var connections = connectionIds.Length == 0 ? [] : await db.PlatformConnections.AsNoTracking()
            .Where(x => x.TenantId == tenantId && connectionIds.Contains(x.Id))
            .Select(x => new { x.Id, x.PlatformCode, x.DisplayName })
            .ToDictionaryAsync(x => x.Id, cancellationToken);
        var jobIds = issues.Where(x => x.LastJobId is not null).Select(x => x.LastJobId!.Value).Distinct().ToArray();
        var codes = jobIds.Length == 0 ? [] : await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && jobIds.Contains(x.Id))
            .Select(x => new { x.Id, x.LastErrorCode })
            .ToDictionaryAsync(x => x.Id, x => x.LastErrorCode, cancellationToken);
        var refusals = await RefusalsAsync(tenantId, issues, codes, connections.ToDictionary(x => x.Key, x => x.Value.PlatformCode), cancellationToken);
        var variantIds = issues.Where(x => VariantKind(x.Kind) && Guid.TryParse(x.Subject, out _)).Select(x => Guid.Parse(x.Subject!)).Distinct().ToArray();
        var variants = variantIds.Length == 0 ? [] : await (
                from variant in db.ProductVariants.AsNoTracking()
                join product in EffectiveCatalog.Products(db) on variant.ProductId equals product.Id
                where variant.TenantId == tenantId && product.TenantId == tenantId && variantIds.Contains(variant.Id)
                select new { variant.Id, ProductId = product.Id, product.Title, variant.Sku, variant.OptionSignature })
            .ToDictionaryAsync(x => x.Id, cancellationToken);
        var links = variantIds.Length == 0 ? [] : await db.MarketplaceVariantLinks.AsNoTracking()
            .Where(x => x.TenantId == tenantId && connectionIds.Contains(x.ConnectionId) && variantIds.Contains(x.VariantId))
            .Select(x => new { x.ConnectionId, x.VariantId, x.HealthStatus })
            .ToListAsync(cancellationToken);
        return issues.Select(issue =>
        {
            var connection = issue.ConnectionId is { } id && connections.TryGetValue(id, out var found) ? found : null;
            var variant = VariantKind(issue.Kind) && Guid.TryParse(issue.Subject, out var variantId) && variants.TryGetValue(variantId, out var known) ? known : null;
            var health = variant is null || issue.Kind != OperationalIssueKinds.ListingMissing ? null : links.FirstOrDefault(x => x.ConnectionId == issue.ConnectionId && x.VariantId == variant.Id)?.HealthStatus;
            var code = issue.LastJobId is { } jobId ? codes.GetValueOrDefault(jobId) : null;
            var refusal = refusals.GetValueOrDefault(issue.Id);
            return new OperationalProblemView(
                issue.Id, issue.ConnectionId, connection?.PlatformCode, connection?.DisplayName, issue.Kind ?? OperationalProblems.OtherKind, issue.Kind is null ? null : issue.Subject, refusal?.Headline ?? Headline(issue, code), issue.Status.ToString(),
                issue.FirstSeenAt, issue.LastSeenAt, issue.OccurrenceCount, issue.ReopenedAt, issue.ResolvedAt, issue.ResolutionKind, issue.AcknowledgedAt, issue.AcknowledgedByName,
                issue.LastJobId, code, variant?.ProductId, variant?.Title, variant is null ? null : PriceStockMonitorService.VariantLabel(variant.OptionSignature), variant?.Sku, health,
                OperationalIssueResolveRules.UserMayResolve(issue),
                refusal?.NextStep ?? (issue.Code == VariantIssueText.ListingPendingCode && issue.Status != IssueStatus.Resolved ? VariantIssueText.ListingPendingNext : null));
        }).ToList();
    }

    // The codes under which a product send was refused, all of it or part of it.
    private static readonly string[] RefusedCodes = ["PRODUCT_BATCH_REJECTED", "PRODUCT_BATCH_PARTIAL_FAILURE", "PRODUCT_UPDATE_REJECTED", "PRODUCT_UPDATE_PARTIAL_FAILURE",
        "HEPSIBURADA_PRODUCT_REJECTED", "HEPSIBURADA_PRODUCT_PARTIAL_REJECTION"];

    // A refused product send reads from its recorded per-variant answers, by issue: the count, the shared reason and what to
    // do. So a row opened before 22 Dec 2026, whose stored text lists the variants and is cut, reads the same as a new one. A
    // send without recorded answers, and a Hepsiburada refusal still to be read again (not final), keep their stored text.
    private async Task<Dictionary<Guid, VariantIssueText.Row>> RefusalsAsync(Guid tenantId, List<OperationalIssue> issues, Dictionary<Guid, string?> codes, Dictionary<Guid, string> platforms, CancellationToken cancellationToken)
    {
        var refused = issues.Where(issue => issue.Kind is OperationalIssueKinds.JobFailed or OperationalIssueKinds.JobPartial && issue.LastJobId is { } jobId
            && codes.GetValueOrDefault(jobId) is { } code && RefusedCodes.Contains(code)
            && !issue.Summary.StartsWith(ProductJobService.ReportedLead, StringComparison.Ordinal)).ToList();
        if (refused.Count == 0) return [];
        var jobIds = refused.Select(issue => issue.LastJobId!.Value).Distinct().ToArray();
        var answers = (await (
                from answer in db.JobVariantResults.AsNoTracking()
                join variant in db.ProductVariants.AsNoTracking() on new { answer.TenantId, Id = answer.VariantId } equals new { variant.TenantId, Id = (Guid?)variant.Id } into variants
                from variant in variants.DefaultIfEmpty()
                where answer.TenantId == tenantId && jobIds.Contains(answer.JobId) && answer.Status != JobVariantResultPolicy.NotSent
                orderby answer.Barcode
                select new { answer.JobId, answer.Barcode, answer.StockCode, answer.Status, answer.Reason, ModelCode = variant == null ? null : variant.ModelCode })
            .ToListAsync(cancellationToken)).ToLookup(answer => answer.JobId);
        var rows = new Dictionary<Guid, VariantIssueText.Row>();
        foreach (var issue in refused)
        {
            var sent = answers[issue.LastJobId!.Value].ToList();
            var lines = sent.Where(answer => answer.Status == JobVariantResultPolicy.Rejected)
                .Select(answer => new VariantIssueText.Line((string.IsNullOrWhiteSpace(answer.StockCode) ? answer.Barcode : answer.StockCode).Trim(), answer.Reason)).ToList();
            if (lines.Count == 0) continue;
            var models = sent.Select(answer => answer.ModelCode?.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var platform = issue.ConnectionId is { } connectionId && platforms.TryGetValue(connectionId, out var platformCode) ? AttentionNoticePolicy.PlatformName(platformCode) : "Pazaryeri";
            rows[issue.Id] = VariantIssueText.RefusedRow(platform, models.Count == 1 ? models[0] : null, issue.Subject == MarketplaceJobTypes.ProductUpdate,
                sent.Count, sent.Count(answer => answer.Status == JobVariantResultPolicy.Pending), lines);
        }
        return rows;
    }

    private static bool VariantKind(string? kind) => kind is OperationalIssueKinds.ListingMissing or OperationalIssueKinds.OfferUnsendable;

    // The record's summary is written Turkish by the issue sync; a row the sync has not rewritten yet still carries a
    // code's text or nothing English (the job kinds read their code again here).
    private static string Headline(OperationalIssue issue, string? code) => issue.Kind switch
    {
        OperationalIssueKinds.JobFailed or OperationalIssueKinds.JobPartial when code is not null && JobErrorMessages.Messages.ContainsKey(code.Trim().ToUpperInvariant())
            => OperationalProblemText.JobReason(issue.Kind, code, null),
        OperationalIssueKinds.JobFailed or OperationalIssueKinds.JobPartial => OperationalProblemText.JobReason(issue.Kind, null, issue.Summary),
        null => OperationalProblemText.Turkish(VariantIssueText.Compact(issue.Summary)) ?? "Ayrıntısı Türkçe kaydedilmemiş bir operasyon kaydı.",
        _ => OperationalProblemText.Turkish(issue.Summary) ?? issue.Summary
    };
}
