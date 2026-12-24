using System.Text.Json;

namespace MarketplaceHub.Infrastructure.Persistence;

// 28-3: what the open-return follow-up (ReturnReadService.SyncHepsiburadaOpenReturns) keeps of its pass in its cursor row.
internal static class HepsiburadaFollowUpNote
{
    // The length of sync_cursors' cursor column.
    private const int CursorTextLimit = 4096;

    // The pass's diagnosis text: every claim while it fits the cursor column, otherwise the counts and as many of the
    // unresolved claims as fit. It is only a note, so a long list never fails the pass that already stored its claims.
    internal static string Text(DateTimeOffset at, IReadOnlyCollection<string> open, IReadOnlyDictionary<string, List<string>> seen, IReadOnlyCollection<string> unresolved)
    {
        var note = JsonSerializer.Serialize(new { at, open, seen, unresolved });
        for (var kept = unresolved.Count; note.Length > CursorTextLimit; kept /= 2)
            note = JsonSerializer.Serialize(new { at, openCount = open.Count, seenCount = seen.ToDictionary(x => x.Key, x => x.Value.Count), unresolvedCount = unresolved.Count, unresolved = unresolved.Take(kept) });
        return note;
    }
}
