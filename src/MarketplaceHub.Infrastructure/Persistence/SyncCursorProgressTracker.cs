using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace MarketplaceHub.Infrastructure.Persistence;

// ARC-002: the progress rule of a sync cursor. Its position (OpaqueCursor, LastModifiedWatermark, LastSuccessAt) is written only
// through SyncCursorWrites; its two stamps (LastCursorAdvancedAt, CursorStagnantSince) only here. The stamps compare the value a
// save writes with the value stored, and the rule reads counts the writer sets after the position (the sync completion sets
// LastReceivedCount after MarkSuccess), so the rule runs once per save, over the final values, from AppDbContext's
// SyncCursorProgress step (Settle); evaluating it at each door call would stamp other values. SyncCursorProgressDoorArchitectureTests
// keeps the rule here and every position write in the door.
public static class SyncCursorProgressTracker
{
    // Resources no schedule runs: the product import starts only from the panel (PRODUCT_SYNC_MANUAL_ONLY), so the time
    // since its last run says nothing about a stuck cursor and it is never marked stagnant (audit 2026-11-06 O2).
    public static bool IsManualOnly(string? resourceType) => string.Equals(resourceType, "PRODUCTS", StringComparison.Ordinal);

    // The save step (SaveHooks.SyncCursorProgress): every cursor row the save adds or changes, against its stored values.
    internal static void Settle(ChangeTracker changeTracker, DateTimeOffset now)
    {
        foreach (var entry in changeTracker.Entries<SyncCursor>().Where(x => x.State is EntityState.Added or EntityState.Modified))
        {
            if (entry.State == EntityState.Added)
            {
                TrackAddition(entry.Entity, now);
                continue;
            }

            TrackModification(
                entry.Entity,
                entry.Property(x => x.OpaqueCursor).OriginalValue,
                entry.Property(x => x.LastModifiedWatermark).OriginalValue,
                entry.Property(x => x.LastSuccessAt).OriginalValue,
                now);
        }
    }

    // A new row that starts with a cursor or a watermark has just advanced (AppDbContext: SyncCursorProgress, a row added in the save).
    public static void TrackAddition(SyncCursor cursor, DateTimeOffset now)
    {
        if (cursor.LastCursorAdvancedAt is null
            && (!string.IsNullOrWhiteSpace(cursor.OpaqueCursor) || cursor.LastModifiedWatermark is not null))
        {
            cursor.LastCursorAdvancedAt = now;
        }
    }

    public static void TrackModification(
        SyncCursor cursor,
        string? previousOpaqueCursor,
        DateTimeOffset? previousLastModifiedWatermark,
        DateTimeOffset? previousLastSuccessAt,
        DateTimeOffset now)
    {
        Track(cursor, previousOpaqueCursor, previousLastModifiedWatermark, previousLastSuccessAt, now);
        if (IsManualOnly(cursor.ResourceType)) cursor.CursorStagnantSince = null;
    }

    private static void Track(
        SyncCursor cursor,
        string? previousOpaqueCursor,
        DateTimeOffset? previousLastModifiedWatermark,
        DateTimeOffset? previousLastSuccessAt,
        DateTimeOffset now)
    {
        var cursorAdvanced = !string.IsNullOrWhiteSpace(cursor.OpaqueCursor)
            && !string.Equals(previousOpaqueCursor, cursor.OpaqueCursor, StringComparison.Ordinal);
        var watermarkAdvanced = cursor.LastModifiedWatermark is { } currentWatermark
            && (previousLastModifiedWatermark is null || currentWatermark > previousLastModifiedWatermark.Value);
        var successfulRunAdvanced = cursor.LastSuccessAt is { } currentSuccessAt
            && (previousLastSuccessAt is null || currentSuccessAt > previousLastSuccessAt.Value);

        if (cursorAdvanced || watermarkAdvanced)
        {
            cursor.LastCursorAdvancedAt = now;
            cursor.CursorStagnantSince = null;
            return;
        }

        if (!successfulRunAdvanced) return;

        // A sync can persist its cursor before RecordSyncCompletion persists
        // LastSuccessAt. Do not mark that same successful run stagnant on the
        // second save when it already advanced the cursor after its attempt began.
        var cursorAdvancedDuringRun = cursor.LastAttemptAt is { } attemptAt
            && cursor.LastCursorAdvancedAt is { } advancedAt
            && advancedAt >= attemptAt;
        if (cursorAdvancedDuringRun)
        {
            cursor.CursorStagnantSince = null;
            return;
        }

        if (string.IsNullOrWhiteSpace(cursor.OpaqueCursor) && cursor.LastModifiedWatermark is null) return;
        if (cursor.LastReceivedCount > 0)
            cursor.CursorStagnantSince ??= now;
        else
            cursor.CursorStagnantSince = null;
    }
}
