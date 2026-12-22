using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The problem rows of refused product sends, worded from the job's recorded per-variant answers (OperationalProblemService
// lists the problems; this reads the answers behind them).
internal static class RefusedSendRows
{
    // The codes under which a product send was refused, all of it or part of it.
    private static readonly string[] RefusedCodes = ["PRODUCT_BATCH_REJECTED", "PRODUCT_BATCH_PARTIAL_FAILURE", "PRODUCT_UPDATE_REJECTED", "PRODUCT_UPDATE_PARTIAL_FAILURE",
        "HEPSIBURADA_PRODUCT_REJECTED", "HEPSIBURADA_PRODUCT_PARTIAL_REJECTION"];

    // A refused product send reads from its recorded per-variant answers, by issue: the count, the shared reason and what to
    // do. So a row opened before 22 Dec 2026, whose stored text lists the variants and is cut, reads the same as a new one. A
    // send without recorded answers, and a Hepsiburada refusal still to be read again (not final), keep their stored text.
    public static async Task<Dictionary<Guid, VariantIssueText.Row>> ReadAsync(AppDbContext db, Guid tenantId, List<OperationalIssue> issues,
        Dictionary<Guid, string?> codes, Dictionary<Guid, string> platforms, CancellationToken cancellationToken)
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
}
