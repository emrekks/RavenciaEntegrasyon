using MarketplaceHub.Application;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace MarketplaceHub.Infrastructure.Persistence;

// The return reads' use of the return quarantine (ReturnQuarantinePolicy; scan 4 Dec 2026, B8). A claim of a read page
// whose own record breaks its storing (a field of the wrong shape) no longer stops the read: what that claim put in the
// change tracker is put back, the claim goes to the quarantine, and the read stores the other claims and moves its cursor
// as before. A claim a read takes resolves its open row. The claim reads of every marketplace (RETURNS) use it; the
// open-claim scans and the return reconciliation keep their own handling.
internal sealed partial class ReturnReadService
{
    // The connection's open quarantine rows, read once per run (a run reads one connection).
    private HashSet<string>? openReturnQuarantine;

    // One claim of a read page: stored as before; one whose record breaks its storing is quarantined instead.
    private async Task IngestReadClaimAsync(Guid tenantId, Guid connectionId, RemoteReturnClaim claim, CancellationToken cancellationToken)
    {
        var pendingBefore = PendingEntities();
        try
        {
            await UpsertReturn(tenantId, connectionId, claim, cancellationToken);
        }
        catch (Exception exception) when (IsClaimRecordFault(exception) && !cancellationToken.IsCancellationRequested)
        {
            PutBackClaimChanges(pendingBefore);
            TrackSkipped();
            await ReturnQuarantine.NoteAsync(db, tenantId, connectionId, await ConnectionPlatformCode(tenantId, connectionId, cancellationToken), claim.ExternalClaimId, ReturnQuarantinePolicy.ClaimIngestInvalid, cancellationToken);
            (openReturnQuarantine ??= await ReturnQuarantine.OpenClaimIdsAsync(db, tenantId, connectionId, cancellationToken)).Add(claim.ExternalClaimId.Trim());
            return;
        }
        openReturnQuarantine ??= await ReturnQuarantine.OpenClaimIdsAsync(db, tenantId, connectionId, cancellationToken);
        if (openReturnQuarantine.Remove(claim.ExternalClaimId.Trim()))
            await ReturnQuarantine.ResolveAsync(db, tenantId, connectionId, claim.ExternalClaimId, cancellationToken);
    }

    // The claims of a page the adapter could not read and that it names: quarantined (their issues are recorded as before).
    private async Task QuarantineReturnPageIssuesAsync(Guid tenantId, Guid connectionId, IReadOnlyList<AdapterPageIssue>? issues, CancellationToken cancellationToken)
    {
        var named = (issues ?? []).Where(issue => ReturnQuarantine.NamesClaim(issue.Identity) && ReturnQuarantinePolicy.Quarantines(issue.Code)).ToList();
        if (named.Count == 0) return;
        await ReturnQuarantine.NotePageIssuesAsync(db, tenantId, connectionId, await ConnectionPlatformCode(tenantId, connectionId, cancellationToken), named, cancellationToken);
        openReturnQuarantine ??= await ReturnQuarantine.OpenClaimIdsAsync(db, tenantId, connectionId, cancellationToken);
        foreach (var issue in named) openReturnQuarantine.Add(issue.Identity.Trim());
    }

    // A fault of the claim's own record (a field of the wrong shape, a value out of range). A database, concurrency or
    // cancellation failure is not one: it still stops the read as before.
    internal static bool IsClaimRecordFault(Exception exception) =>
        exception is System.Text.Json.JsonException or FormatException or OverflowException or KeyNotFoundException or ArgumentException
        || exception is InvalidOperationException and not ObjectDisposedException;

    // The entities with unsaved changes before the claim (as the tracker last saw them; read without a change scan, so a
    // long read pays no scan per claim).
    private HashSet<object> PendingEntities()
    {
        var detect = db.ChangeTracker.AutoDetectChangesEnabled;
        db.ChangeTracker.AutoDetectChangesEnabled = false;
        try
        {
            return db.ChangeTracker.Entries().Where(entry => entry.State is not (EntityState.Unchanged or EntityState.Detached))
                .Select(entry => entry.Entity).ToHashSet(ReferenceEqualityComparer.Instance);
        }
        finally { db.ChangeTracker.AutoDetectChangesEnabled = detect; }
    }

    // What the failed claim added or changed in the tracker is put back: entries it added are dropped, entries it changed
    // get their loaded values back. Entries with changes from before the claim (the run's cursor) keep them.
    private void PutBackClaimChanges(HashSet<object> pendingBefore)
    {
        foreach (var entry in db.ChangeTracker.Entries().ToList())
        {
            if (pendingBefore.Contains(entry.Entity)) continue;
            switch (entry.State)
            {
                case EntityState.Added:
                    entry.State = EntityState.Detached;
                    break;
                case EntityState.Modified or EntityState.Deleted:
                    RestoreLoaded(entry);
                    break;
            }
        }
    }

    private static void RestoreLoaded(EntityEntry entry)
    {
        entry.CurrentValues.SetValues(entry.OriginalValues);
        entry.State = EntityState.Unchanged;
    }
}
