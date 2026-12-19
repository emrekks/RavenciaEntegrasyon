using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Offer write model, phase F1 (the mirror, OfferWriteModel.InTransaction.cs): the save of a polled answer (the offers' LastSent* and
// marks, the send log rows' results) and the model's fold of those rows commit together, so the model's "confirmed" is written
// beside LastSent* instead of only afterwards. What the answer does to the offers, the issues, the job and the marketplace
// calls is the save it always was; the mirror runs after it under a savepoint (OfferWriteModel.MirrorJobAsync).
// - Switch off: the plain save, nothing else.
// - On: the save runs in a transaction opened here (or the caller's, when one is open), the mirror folds in it, then the commit.
//   The tracked changes are accepted only once the rows are really committed (a commit that fails leaves them changed, so the
//   next try of the job writes them again), or, in the caller's own transaction, once the mirror has run, as the plain save
//   accepts them when it returns. A commit that fails raises as the save's own failure would have.
internal static class OfferWriteModelSave
{
    public static async Task SaveAsync(AppDbContext db, OfferWriteModel shadow, Guid tenantId, Guid connectionId, Guid jobId, IReadOnlyDictionary<Guid, OfferLaneVerdict>? verdicts, CancellationToken cancellationToken)
    {
        if (!shadow.MirrorEnabled)
        {
            await db.SaveChangesAsync(cancellationToken);
            return;
        }
        await using var owned = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, cancellationToken);
        await shadow.MirrorJobAsync(db, tenantId, connectionId, jobId, verdicts, cancellationToken);
        if (owned is not null) await owned.CommitAsync(cancellationToken);
        db.ChangeTracker.AcceptAllChanges();
    }
}
