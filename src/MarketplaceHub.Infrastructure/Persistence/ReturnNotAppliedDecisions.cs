using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// A return decision whose answer was unclear and whose claim still waited two minutes later fails as "not applied"
// (ReturnPendingStockPolicy.NotAppliedCode), so the owner may decide again. That verdict is read off the claim, not said by
// the marketplace: one that shows the decision later still confirms it, with its "Stoğa Ekle". Once the owner decided the
// same lines again, the newer decision speaks for them and the older one is neither confirmed nor stocked; one that failed
// outright (refused, as when the first approval had gone through after all, or never sent) decided nothing and replaces nothing.
internal static class ReturnNotAppliedDecisions
{
    // The line sets of the claim's standing decisions made after a "not applied" one (a null set covers the whole claim); none for
    // any other decision.
    public static async Task<IReadOnlyList<Guid[]?>> NewerLineSetsAsync(AppDbContext db, ReturnDecision decision, CancellationToken cancellationToken) =>
        decision.Status != "FAILED" || decision.ErrorCode != ReturnPendingStockPolicy.NotAppliedCode ? []
        : await db.ReturnDecisions.AsNoTracking()
            .Where(x => x.TenantId == decision.TenantId && x.ClaimId == decision.ClaimId && x.Id != decision.Id && x.CreatedAt > decision.CreatedAt
                && (x.Status != "FAILED" || x.ErrorCode == ReturnPendingStockPolicy.NotAppliedCode || x.ErrorCode == ReturnPendingStockPolicy.UnresolvedCode))
            .Select(x => x.ReturnLineIds)
            .ToListAsync(cancellationToken);

    public static async Task<bool> SupersededAsync(AppDbContext db, ReturnDecision decision, CancellationToken cancellationToken) =>
        (await NewerLineSetsAsync(db, decision, cancellationToken))
            .Any(lines => decision.ReturnLineIds is not { Length: > 0 } own || ReturnDecisionLinePolicy.Overlaps(lines, own));
}
