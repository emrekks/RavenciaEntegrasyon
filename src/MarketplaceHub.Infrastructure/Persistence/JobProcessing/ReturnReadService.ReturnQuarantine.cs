using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace MarketplaceHub.Infrastructure.Persistence;

// The return reads' use of the return quarantine (ReturnQuarantinePolicy; scan 4 Dec 2026, B8). A claim of a read page
// whose own record breaks its storing (a field of the wrong shape) no longer stops the read: what that claim put in the
// change tracker is put back, the claim goes to the quarantine, and the read stores the other claims and moves its cursor
// as before. A claim a read takes resolves its open row; at the start of a claim read the open rows not seen for an hour are
// read again one by one where the marketplace reads a claim by its number. The claim reads of every marketplace (RETURNS)
// use it; the open-claim scans and the return reconciliation keep their own handling.
internal sealed partial class ReturnReadService
{
    // The connection's open quarantine rows, read once per run (a run reads one connection).
    private HashSet<string>? openReturnQuarantine;

    // At most this many quarantined claims are read again by their number at the start of a claim read.
    internal const int QuarantineRereadsPerRun = 10;

    // One claim of a read page: stored as before; one whose record breaks its storing is quarantined instead.
    private async Task IngestReadClaimAsync(Guid tenantId, Guid connectionId, RemoteReturnClaim claim, CancellationToken cancellationToken)
    {
        var claimId = claim.ExternalClaimId.Trim();
        var pendingBefore = PendingEntities(db);
        var storedVersion = await StoredClaimVersionAsync(tenantId, connectionId, claimId, cancellationToken);
        try
        {
            await UpsertReturn(tenantId, connectionId, claim, cancellationToken);
        }
        catch (Exception exception) when (IsClaimRecordFault(exception) && !cancellationToken.IsCancellationRequested)
        {
            PutBackClaimChanges(db, pendingBefore);
            // The claim was stored before the failure (its stock settling failed after the save, say): it is not
            // unreadable; the failure stops the read as it did before.
            if (!QuarantinesAfterFailure(storedVersion, await StoredClaimVersionAsync(tenantId, connectionId, claimId, cancellationToken))) throw;
            TrackSkipped();
            await ReturnQuarantine.NoteAsync(db, tenantId, connectionId, await ConnectionPlatformCode(tenantId, connectionId, cancellationToken), claimId, ReturnQuarantinePolicy.ClaimIngestInvalid, cancellationToken);
            (openReturnQuarantine ??= await ReturnQuarantine.OpenClaimIdsAsync(db, tenantId, connectionId, cancellationToken)).Add(claimId);
            return;
        }
        openReturnQuarantine ??= await ReturnQuarantine.OpenClaimIdsAsync(db, tenantId, connectionId, cancellationToken);
        if (openReturnQuarantine.Remove(claimId))
            await ReturnQuarantine.ResolveAsync(db, tenantId, connectionId, claimId, cancellationToken);
    }

    // A failed claim goes to the quarantine only when nothing of it was stored (its stored row, or its absence, unchanged).
    internal static bool QuarantinesAfterFailure(long? versionBefore, long? versionAfter) => versionBefore == versionAfter;

    private Task<long?> StoredClaimVersionAsync(Guid tenantId, Guid connectionId, string claimId, CancellationToken cancellationToken) =>
        db.ReturnClaims.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ExternalClaimId == claimId)
            .Select(x => (long?)x.Version)
            .FirstOrDefaultAsync(cancellationToken);

    // The claims of a page the adapter could not read and that it names: quarantined (their issues are recorded as before).
    private async Task QuarantineReturnPageIssuesAsync(Guid tenantId, Guid connectionId, IReadOnlyList<AdapterPageIssue>? issues, CancellationToken cancellationToken)
    {
        var named = (issues ?? []).Where(issue => ReturnQuarantine.NamesClaim(issue.Identity) && ReturnQuarantinePolicy.Quarantines(issue.Code)).ToList();
        if (named.Count == 0) return;
        await ReturnQuarantine.NotePageIssuesAsync(db, tenantId, connectionId, await ConnectionPlatformCode(tenantId, connectionId, cancellationToken), named, cancellationToken);
        openReturnQuarantine ??= await ReturnQuarantine.OpenClaimIdsAsync(db, tenantId, connectionId, cancellationToken);
        foreach (var issue in named) openReturnQuarantine.Add(issue.Identity.Trim());
    }

    // The open rows not seen for an hour, read again by their number (the database's clock picks them: no job clock is read).
    // A claim read whole is stored and its row resolves; one still unreadable counts another sighting. A marketplace that
    // reads no claim by its number (or a refused, throttled or failed read) ends the pass; the page reads go on as before.
    private async Task RereadQuarantinedClaimsAsync(Guid tenantId, Guid connectionId, string correlationId, CancellationToken cancellationToken)
    {
        var waiting = await db.ReturnQuarantine.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Status != ReturnQuarantinePolicy.Resolved && x.LastSeenAt < DateTimeOffset.UtcNow.AddHours(-1))
            .OrderBy(x => x.LastSeenAt)
            .Select(x => x.ExternalClaimId)
            .Take(QuarantineRereadsPerRun)
            .ToListAsync(cancellationToken);
        foreach (var claimId in waiting)
        {
            AdapterResult<RemoteReturnClaim> result;
            try
            {
                TrackRequest();
                result = await returns.GetAsync(Context(tenantId, connectionId, correlationId, $"return-quarantine-reread:{claimId}"), claimId, cancellationToken);
            }
            catch (NotSupportedException) { return; }
            if (result.IsSuccess)
            {
                TrackReceived();
                await IngestReadClaimAsync(tenantId, connectionId, result.Value!, cancellationToken);
                continue;
            }
            if (result.Error?.Class == AdapterErrorClass.ContractViolation)
            {
                await ReturnQuarantine.NoteAsync(db, tenantId, connectionId, await ConnectionPlatformCode(tenantId, connectionId, cancellationToken), claimId, ReturnQuarantinePolicy.ClaimContractInvalid, cancellationToken);
                continue;
            }
            return;
        }
    }

    // A fault of the claim's own record: a field of the wrong shape or a value out of range (JSON reads, number and date
    // parsing). A database, tracking, concurrency, timeout or cancellation failure is not one: it still stops the read as
    // before. An InvalidOperationException or ArgumentException counts only when System.Text.Json threw it (a JsonElement of
    // another kind, a property read on a non-object). A fault of our own code is not one either (audit COD-008, 6 Dec 2026):
    // a KeyNotFoundException (a dictionary look-up we got wrong) or an ArgumentException our code threw fails the job loudly
    // instead of hiding every claim it hits in the quarantine while the job reports success.
    internal static bool IsClaimRecordFault(Exception exception)
    {
        var source = exception.Source ?? "";
        if (source.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal) || source.StartsWith("Npgsql", StringComparison.Ordinal)) return false;
        return exception switch
        {
            ObjectDisposedException => false,
            // JsonElement.GetProperty on a field the record lacks throws KeyNotFoundException from System.Text.Json: the
            // record's shape (review B5). One from our own dictionaries is our bug.
            InvalidOperationException or ArgumentException or KeyNotFoundException => exception.TargetSite?.DeclaringType?.Namespace?.StartsWith("System.Text.Json", StringComparison.Ordinal) == true,
            System.Text.Json.JsonException or FormatException or OverflowException => true,
            _ => false
        };
    }

    internal sealed record PendingEntry(EntityState State, PropertyValues Values);

    // The entities with unsaved changes before the claim, with their values then (an earlier claim of the same order may
    // have changed them and not saved yet): a failed claim puts them back to exactly that.
    internal static Dictionary<object, PendingEntry> PendingEntities(DbContext db) =>
        db.ChangeTracker.Entries()
            .Where(entry => entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            .ToDictionary(entry => entry.Entity, entry => new PendingEntry(entry.State, entry.CurrentValues.Clone()), ReferenceEqualityComparer.Instance);

    // What the failed claim added or changed in the tracker is put back: entries it added are dropped, entries it changed
    // get the values they had before it (an entry changed before the claim keeps those earlier changes).
    internal static void PutBackClaimChanges(DbContext db, Dictionary<object, PendingEntry> pendingBefore)
    {
        foreach (var entry in db.ChangeTracker.Entries().ToList())
        {
            if (pendingBefore.TryGetValue(entry.Entity, out var before))
            {
                entry.CurrentValues.SetValues(before.Values);
                entry.State = before.State;
                continue;
            }
            switch (entry.State)
            {
                case EntityState.Added:
                    entry.State = EntityState.Detached;
                    break;
                case EntityState.Modified or EntityState.Deleted:
                    entry.CurrentValues.SetValues(entry.OriginalValues);
                    entry.State = EntityState.Unchanged;
                    break;
            }
        }
    }
}
