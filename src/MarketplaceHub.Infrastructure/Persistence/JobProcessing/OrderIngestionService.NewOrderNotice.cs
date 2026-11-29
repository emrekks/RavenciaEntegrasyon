using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace MarketplaceHub.Infrastructure.Persistence;

internal sealed partial class OrderIngestionService
{
    // An order this read made actionable (NewOrderNoticePolicy.BecameActionable) joins the run's "Yeni Sipariş" notice,
    // unless its store has not caught up (StoreCaughtUpAsync), and only once this run's own save stored it (NotePending).
    private async Task NoteNewlyActionableOrderAsync(Guid tenantId, Guid connectionId, Order order, CancellationToken cancellationToken)
    {
        if (await StoreCaughtUpAsync(tenantId, connectionId, cancellationToken)) NotePending(connectionId, order, JobRunContext.OrderNoticeKind.New, [order]);
    }

    // An order this read cancelled, whole or in part (CancelledOrderNoticePolicy), joins the run's "Sipariş İptal Edildi"
    // notice under the same rules. A partial cancellation is written to the lines, so they must be stored too.
    private async Task NoteCancelledOrderAsync(Guid tenantId, Guid connectionId, Order order, IReadOnlyList<OrderLine> lines, bool whole, CancellationToken cancellationToken)
    {
        if (!await StoreCaughtUpAsync(tenantId, connectionId, cancellationToken)) return;
        NotePending(connectionId, order, whole ? JobRunContext.OrderNoticeKind.Cancelled : JobRunContext.OrderNoticeKind.PartlyCancelled, whole ? [order] : [order, .. lines]);
    }

    // Review of 28 Nov 2026: two runs reading the same change at once both saw it, the loser's save failed on the order's
    // concurrency token, and both announced it (the stored state the end-of-run check reads was the winner's). A transition
    // is therefore only pending until a save of this context succeeds with every row it touched written (Unchanged after
    // SavedChanges); a failed save leaves the rows modified and the note is never confirmed. A note whose rows this run did
    // not change at all is not this run's write and is dropped.
    private bool savedChangesWatched;

    private void NotePending(Guid connectionId, Order order, JobRunContext.OrderNoticeKind kind, IReadOnlyList<object> entities)
    {
        if (!entities.Any(entity => db.Entry(entity).State is EntityState.Added or EntityState.Modified)) return;
        run.PendingOrderNotices.Add(new JobRunContext.PendingOrderNotice(connectionId, order.Id, kind, entities));
        if (savedChangesWatched) return;
        savedChangesWatched = true;
        db.SavedChanges += ConfirmPendingOrderNotices;
    }

    private void ConfirmPendingOrderNotices(object? sender, SavedChangesEventArgs eventArgs)
    {
        for (var index = run.PendingOrderNotices.Count - 1; index >= 0; index--)
        {
            var note = run.PendingOrderNotices[index];
            if (!note.Entities.All(entity => db.Entry(entity).State == EntityState.Unchanged)) continue;
            run.PendingOrderNotices.RemoveAt(index);
            if (note.Kind == JobRunContext.OrderNoticeKind.New) run.NoteNewOrder(note.ConnectionId, note.OrderId);
            else run.NoteCancelledOrder(note.ConnectionId, note.OrderId, whole: note.Kind == JobRunContext.OrderNoticeKind.Cancelled);
        }
    }

    // Whether the store's order read has completed once since its cursor was (re)created: not a new store, nor the sliced
    // re-import after Tam Sıfırlama or a deleted connection. Read from the stored cursor once per store and run, before the
    // run's own completion is recorded. A failed read only leaves the order unannounced.
    // A connection made active again after a pause keeps its cursor (and its old LastSuccessAt), so it also counts as
    // catching up until the activation's full order read has ended successfully, or else until an order read completed
    // after the activation (owner, 29 Nov 2026): otherwise a read after a failed or still-running catch-up announced
    // every order and cancellation of the pause. The cursor's data position is not touched.
    private async Task<bool> StoreCaughtUpAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        if (run.NewOrderNoticeCaughtUp.TryGetValue(connectionId, out var caughtUp)) return caughtUp;
        try
        {
            var lastCompleted = await db.SyncCursors.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ResourceType == NewOrderNoticePolicy.CaughtUpCursor && x.LastSuccessAt != null)
                .Select(x => x.LastSuccessAt)
                .FirstOrDefaultAsync(cancellationToken);
            caughtUp = lastCompleted is { } completed && !await ReactivationCatchingUpAsync(tenantId, connectionId, completed, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            caughtUp = false;
        }
        run.NewOrderNoticeCaughtUp[connectionId] = caughtUp;
        return caughtUp;
    }

    // True while the latest activation after the store's last completed order read has a full order read that has not
    // ended successfully (queued, running, failed or stopped).
    private async Task<bool> ReactivationCatchingUpAsync(Guid tenantId, Guid connectionId, DateTimeOffset lastCompleted, CancellationToken cancellationToken)
    {
        var prefix = $"{MarketplaceJobTypes.ActivationBootstrapPrefix}{connectionId:N}:";
        var latest = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.JobDedupKey.StartsWith(prefix)
                && x.JobDedupKey.EndsWith(":orders") && x.CreatedAt > lastCompleted)
            .OrderByDescending(x => x.CreatedAt)
            .Select(x => (JobStatus?)x.Status)
            .FirstOrDefaultAsync(cancellationToken);
        return latest is { } status && status != JobStatus.Succeeded;
    }
}
