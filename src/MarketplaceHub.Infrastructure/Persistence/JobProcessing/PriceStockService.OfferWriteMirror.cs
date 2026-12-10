using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Offer write model, phase F1 (the mirror, OfferWriteShadow.Mirror.cs): the save of a polled answer (the offers' LastSent* and
// marks, the send log rows' results) and the model's fold of those rows commit together, so the model's "confirmed" is written
// beside LastSent* instead of only afterwards. What the answer does to the offers, the issues, the job and the marketplace
// calls is the save it always was; the mirror runs after it under a savepoint and cannot fail it (OfferWriteShadow.MirrorJobAsync).
internal sealed partial class PriceStockService
{
    private async Task SaveResultsAsync(Guid tenantId, Guid connectionId, Guid jobId, IReadOnlyDictionary<Guid, OfferLaneVerdict>? verdicts, CancellationToken cancellationToken)
    {
        if (!shadow.MirrorEnabled)
        {
            await db.SaveChangesAsync(cancellationToken);
            return;
        }
        // The save runs in a transaction of its own anyway; opened here (or the caller's, when one is open) it is the one the
        // mirror writes in, committed once the mirror has run.
        await using var owned = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        await db.SaveChangesAsync(cancellationToken);
        await shadow.MirrorJobAsync(db, tenantId, connectionId, jobId, verdicts, cancellationToken);
        if (owned is not null) await owned.CommitAsync(cancellationToken);
    }
}
