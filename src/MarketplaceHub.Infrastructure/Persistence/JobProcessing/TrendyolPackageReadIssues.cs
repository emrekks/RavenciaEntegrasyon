using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The issues of the Trendyol reads that ask package by package (the cargo check, and the package fallback of a read by order
// number), for a package Trendyol sends but the panel cannot read (RefusedOrders.PackageError).
internal static class TrendyolPackageReadIssues
{
    internal static string CargoCheckKey(Guid connectionId, string externalPackageId) => $"trendyol-cargo-info:{connectionId}:{externalPackageId}";

    internal static bool IsUnreadable(AdapterError? error) => error?.Code == RefusedOrders.IssueCode;

    // Under the key a page's refusal of the package has, so the read that takes the package closes it (OrderRefusalNotes).
    internal static Task NoteUnreadableAsync(IssueRecorder issues, Guid tenantId, Guid connectionId, string externalPackageId, AdapterError error, DateTimeOffset now, CancellationToken cancellationToken) =>
        issues.RecordAsync(tenantId, $"order-contract:{connectionId}:{externalPackageId}:{error.Code}", error.Code, error.SafeMessage, now, cancellationToken);

    // A failed cargo check's issue whose package the check no longer reads (delivered before the look-back, or its cargo came
    // with another read) has no next read to close it.
    internal static async Task CloseLeftCargoChecksAsync(AppDbContext db, Guid tenantId, Guid connectionId, DateTimeOffset now, IQueryable<string> checkedPackageIds, CancellationToken cancellationToken)
    {
        var prefix = CargoCheckKey(connectionId, "");
        var open = await db.OperationalIssues
            .Where(issue => issue.TenantId == tenantId && issue.Status != IssueStatus.Resolved && issue.DedupeKey.StartsWith(prefix))
            .ToListAsync(cancellationToken);
        if (open.Count == 0) return;
        // Asked on its own: the packages' query is untracked, and inside the issues' query it would make them untracked too.
        var ids = open.Select(issue => issue.DedupeKey[prefix.Length..]).ToList();
        var stillChecked = await checkedPackageIds.Where(id => ids.Contains(id)).ToListAsync(cancellationToken);
        foreach (var issue in open.Where(issue => !stillChecked.Contains(issue.DedupeKey[prefix.Length..]))) IssueRecorder.Close(issue, now);
    }
}
