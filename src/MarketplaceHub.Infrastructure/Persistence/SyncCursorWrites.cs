using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// ARC-002 (big job 7, step before F4 of the SaveChanges hooks): the one door a sync cursor's position and times are written
// through. AppDbContext's SyncCursorProgress hook reads these fields in the tracker (SyncCursorProgressTracker decides from the
// original and the new value whether the cursor moved); every writer used to assign them directly, ~120 places in ~25 files.
// Each method assigns exactly what its name says, unconditionally and in the caller's order (an equal value is no change for the
// change tracker, as before), so a writer's behaviour does not depend on this class. SyncCursorWriterArchitectureTests fails when
// another file assigns one of the fields: the position fields (OpaqueCursor, LastModifiedWatermark, LastSuccessAt) here, the
// tracker's own outputs (LastCursorAdvancedAt, CursorStagnantSince) in SyncCursorProgressTracker.
internal static class SyncCursorWrites
{
    // Where the next read of the flow starts or goes on (a page cursor, a serialised state, a position; null: nothing to continue).
    public static void SetCursor(SyncCursor cursor, string? opaqueCursor) => cursor.OpaqueCursor = opaqueCursor;

    // The time up to which the flow has read the marketplace (the window's end, its anchor; null: no watermark).
    public static void SetWatermark(SyncCursor cursor, DateTimeOffset? watermark) => cursor.LastModifiedWatermark = watermark;

    // When the flow's last successful run (or the unit this cursor stands for) completed.
    public static void MarkSuccess(SyncCursor cursor, DateTimeOffset? at) => cursor.LastSuccessAt = at;

    // The bulk writes (no tracker, so the SyncCursorProgress hook does not see them): the cursor text of a row that is still at the
    // version the caller read, with the version raised (1 when it took, 0 when another writer was first) ...
    public static Task<int> TrySetCursorAtVersionAsync(IQueryable<SyncCursor> row, long version, string? opaqueCursor, CancellationToken cancellationToken) =>
        row.Where(x => x.Version == version)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.OpaqueCursor, opaqueCursor).SetProperty(x => x.Version, version + 1), cancellationToken);

    // ... and the success time of the selected rows.
    public static Task<int> MarkSuccessAsync(IQueryable<SyncCursor> rows, DateTimeOffset at, CancellationToken cancellationToken) =>
        rows.ExecuteUpdateAsync(set => set.SetProperty(x => x.LastSuccessAt, at), cancellationToken);

    // A finished pass: the cursor is cleared, the watermark moves to the pass's end and the success time is taken, in that order.
    public static void Complete(SyncCursor cursor, DateTimeOffset? watermark, DateTimeOffset? successAt)
    {
        cursor.OpaqueCursor = null;
        cursor.LastModifiedWatermark = watermark;
        cursor.LastSuccessAt = successAt;
    }
}
