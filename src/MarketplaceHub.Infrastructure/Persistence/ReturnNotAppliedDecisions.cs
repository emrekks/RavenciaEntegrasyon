using MarketplaceHub.Application;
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
    // Open: the newer decision has no outcome yet, so it may still be refused and decide nothing. The older one is not confirmed
    // meanwhile, but its stock choice waits instead of being dropped.
    public sealed record NewerDecision(Guid[]? ReturnLineIds, bool Open);

    // The claim's standing decisions made after a "not applied" one (null lines cover the whole claim); none for any other decision.
    public static async Task<IReadOnlyList<NewerDecision>> NewerAsync(AppDbContext db, ReturnDecision decision, CancellationToken cancellationToken)
    {
        if (decision.Status != "FAILED" || decision.ErrorCode != ReturnPendingStockPolicy.NotAppliedCode) return [];
        var newer = await db.ReturnDecisions.AsNoTracking()
            .Where(x => x.TenantId == decision.TenantId && x.ClaimId == decision.ClaimId && x.Id != decision.Id && x.CreatedAt > decision.CreatedAt
                && (x.Status != "FAILED" || x.ErrorCode == ReturnPendingStockPolicy.NotAppliedCode || x.ErrorCode == ReturnPendingStockPolicy.UnresolvedCode))
            .Select(x => new { x.Id, x.Status, x.ErrorCode, x.ReturnLineIds })
            .ToListAsync(cancellationToken);
        return newer.Select(x =>
        {
            // The outcome this read just gave it counts before it is saved, except on a stored PENDING one: its request may still
            // be on its way, and the marketplace's refusal would replace that outcome.
            var read = x.Status == "PENDING" ? null : db.ReturnDecisions.Local.FirstOrDefault(local => local.Id == x.Id);
            return new NewerDecision(x.ReturnLineIds, IsOpen(read?.Status ?? x.Status, read is null ? x.ErrorCode : read.ErrorCode));
        }).ToList();
    }

    public static async Task<bool> SupersededAsync(AppDbContext db, ReturnDecision decision, CancellationToken cancellationToken) =>
        (await NewerAsync(db, decision, cancellationToken))
            .Any(newer => decision.ReturnLineIds is not { Length: > 0 } own || ReturnDecisionLinePolicy.Overlaps(newer.ReturnLineIds, own));

    // Whether a newer decision's own "Stoğa Ekle" already put units of the line back, whatever became of that decision since (a
    // read can stock it before the refusal of its request arrives). Read after ReturnPendingStock.LockLinesAsync.
    public static async Task<bool> StockedByNewerAsync(AppDbContext db, ReturnDecision decision, Guid returnLineId, CancellationToken cancellationToken)
    {
        var newerKeys = await db.ReturnDecisions.AsNoTracking()
            .Where(x => x.TenantId == decision.TenantId && x.ClaimId == decision.ClaimId && x.Id != decision.Id && x.CreatedAt > decision.CreatedAt)
            .Select(x => x.IdempotencyKey)
            .ToListAsync(cancellationToken);
        if (newerKeys.Count == 0) return false;
        var stockKeys = newerKeys.Select(key => ReturnPendingStock.StockKey(key, returnLineId)).ToArray();
        return await db.ReturnStockDispositions.AsNoTracking().AnyAsync(x => x.TenantId == decision.TenantId && stockKeys.Contains(x.IdempotencyKey), cancellationToken);
    }

    // A decision whose read contradicted it stays in manual review for good: nothing more is expected of it.
    private static bool IsOpen(string status, string? errorCode) =>
        status is not ("SUCCEEDED" or "FAILED") && !(status == "MANUAL_REVIEW" && errorCode == ReturnBulkActionPolicy.ReadbackConflictCode);
}
