using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Faturalar › İadeler › Sıralama "En Yeni / En Eski İade Onayları" (owner, 9 Dec 2026: "İade onay tarihine göre diye de
// seçenek olsun"). A row's date is its order's latest return approval: of the order's approved or completed claims, the
// latest ReturnClaim.ApprovedAt, the date the Returns page sorts its "En Yeni Onay" by (ReturnCardColumns.ApprovedAt: the
// claim's last successful approval, else its last change). An order without one (no claim approved, or none known) has no
// date and comes last in either direction; no date is made up for it.
public sealed partial class InvoicingBillingService
{
    internal const string ReturnApprovedDescSort = "RETURN_APPROVED_DESC";
    internal const string ReturnApprovedAscSort = "RETURN_APPROVED_ASC";

    // The sorted pool of the workspace page: the return approval sorts read the approvals of the pool's orders, every other
    // sort is OrderWorkspaceCandidates.
    private async Task<IEnumerable<WorkspaceCandidate>> OrderWorkspacePoolAsync(Guid tenantId, List<WorkspaceCandidate> pool, string sort, CancellationToken cancellationToken)
    {
        if (sort is not (ReturnApprovedDescSort or ReturnApprovedAscSort)) return OrderWorkspaceCandidates(pool, sort);
        var approvals = await LatestReturnApprovalsAsync(tenantId, pool.Select(candidate => candidate.Order.Id).Distinct().ToArray(), cancellationToken);
        DateTimeOffset? Approval(WorkspaceCandidate candidate) => approvals.TryGetValue(candidate.Order.Id, out var at) ? at : null;
        var withDateFirst = pool.OrderBy(candidate => Approval(candidate) is null);
        // Ties (the packages of one order, or the same instant) fall back to the package id, as every other sort.
        return (sort == ReturnApprovedDescSort ? withDateFirst.ThenByDescending(Approval) : withDateFirst.ThenBy(Approval))
            .ThenBy(candidate => candidate.Package.Id);
    }

    // The latest return approval of each order that has one. The claim's ApprovedAt is filled on every save of the claim;
    // a claim whose card columns are not filled yet (TabGroup null) is dated as the Returns page dates it then
    // (ReturnQueryService.ReturnSortKeys). Live, 9 Dec 2026: 357 claims, a 0.4 ms read without an order index.
    private async Task<Dictionary<Guid, DateTimeOffset>> LatestReturnApprovalsAsync(Guid tenantId, Guid[] orderIds, CancellationToken cancellationToken)
    {
        if (orderIds.Length == 0) return [];
        var rows = await db.ReturnClaims.AsNoTracking()
            .Where(claim => claim.TenantId == tenantId && orderIds.Contains(claim.OrderId))
            .Select(claim => new
            {
                claim.OrderId,
                ApprovedAt = claim.TabGroup != null
                    ? claim.ApprovedAt
                    : claim.Status == ReturnClaimStatus.Approved || claim.Status == ReturnClaimStatus.Completed
                        ? db.ReturnDecisions.Where(decision => decision.TenantId == tenantId && decision.ClaimId == claim.Id && decision.Action == "APPROVE" && decision.Status == "SUCCEEDED")
                            .Max(decision => decision.CompletedAt) ?? claim.LastRemoteModifiedAt
                        : null
            })
            .Where(row => row.ApprovedAt != null)
            .ToListAsync(cancellationToken);
        return rows.GroupBy(row => row.OrderId).ToDictionary(group => group.Key, group => group.Max(row => row.ApprovedAt!.Value));
    }
}
