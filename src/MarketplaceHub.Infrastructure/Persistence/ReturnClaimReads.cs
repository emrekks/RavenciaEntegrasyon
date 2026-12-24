using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Reads of the Returns page: whether the store has a marketplace to list returns of, and two of its list views
// (ReturnQueryService.ReturnViewsAsync): when each claim was approved, and which orders are "Kısmen Onaylandı" over all their claims.
internal static class ReturnClaimReads
{
    // A working connection of any marketplace: the panel reads the returns of all six.
    internal static Task<bool> HasOperationalConnectionAsync(AppDbContext db, Guid tenantId, CancellationToken cancellationToken)
    {
        var marketplaces = PlatformProfile.MarketplaceCodes;
        return db.PlatformConnections.AsNoTracking()
            .AnyAsync(x => x.TenantId == tenantId
                && marketplaces.Contains(x.PlatformCode)
                && (x.Status == ConnectionStatus.Active || x.Status == ConnectionStatus.Verified), cancellationToken);
    }

    // The latest succeeded APPROVE decision of each claim; no read for no claims.
    internal static async Task<Dictionary<Guid, DateTimeOffset?>> ApprovedAtAsync(AppDbContext db, Guid tenantId, Guid[] claimIds, CancellationToken cancellationToken) =>
        claimIds.Length == 0
            ? new Dictionary<Guid, DateTimeOffset?>()
            : await db.ReturnDecisions.AsNoTracking()
                .Where(x => x.TenantId == tenantId && claimIds.Contains(x.ClaimId) && x.Action == "APPROVE" && x.Status == "SUCCEEDED")
                .GroupBy(x => x.ClaimId)
                .Select(group => new { ClaimId = group.Key, ApprovedAt = group.Max(decision => decision.CompletedAt) })
                .ToDictionaryAsync(x => x.ClaimId, x => x.ApprovedAt, cancellationToken);

    // "Kısmen Onaylandı" at order level: every claim of the listed orders (also those outside this page), with
    // their lines' own statuses (OrderReturnPartialApprovalPolicy).
    internal static async Task<HashSet<Guid>> PartiallyApprovedOrdersAsync(AppDbContext db, Guid tenantId, Guid[] orderIds, CancellationToken cancellationToken)
    {
        var siblingClaims = orderIds.Length == 0 ? [] : await db.ReturnClaims.AsNoTracking()
            .Where(x => x.TenantId == tenantId && orderIds.Contains(x.OrderId))
            .Select(x => new { x.Id, x.OrderId, x.Status })
            .ToListAsync(cancellationToken);
        var siblingClaimIds = siblingClaims.Select(x => x.Id).ToArray();
        var siblingLineStatuses = siblingClaimIds.Length == 0 ? [] : (await db.ReturnLines.AsNoTracking()
                .Where(x => x.TenantId == tenantId && siblingClaimIds.Contains(x.ClaimId))
                .Select(x => new { x.ClaimId, x.RawStatus })
                .ToListAsync(cancellationToken))
            .GroupBy(x => x.ClaimId)
            .ToDictionary(x => x.Key, x => (IReadOnlyCollection<string?>)x.Select(line => line.RawStatus).ToList());
        return siblingClaims
            .GroupBy(x => x.OrderId)
            .Where(group => OrderReturnPartialApprovalPolicy.IsPartiallyApproved(group.Select(x => (x.Status, siblingLineStatuses.GetValueOrDefault(x.Id) ?? []))))
            .Select(group => group.Key)
            .ToHashSet();
    }
}
