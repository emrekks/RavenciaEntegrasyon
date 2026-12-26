using System.Text.Json;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// 28-3: what the open-return follow-up (ReturnReadService.SyncHepsiburadaOpenReturns) keeps of its pass in its cursor row.
// L92-2: "undecided" is also evidence: the open claims this pass itself saw still waiting for a decision (UndecidedAt).
internal static class HepsiburadaFollowUpNote
{
    // The length of sync_cursors' cursor column.
    private const int CursorTextLimit = 4096;

    // Hepsiburada can list a claim under its old status a moment longer (SyncHepsiburadaOpenReturns): what a pass saw is taken
    // as true only for this long before the pass began.
    internal static readonly TimeSpan ListLag = TimeSpan.FromMinutes(15);

    internal static bool IsUndecided(ReturnClaimStatus status) => status is ReturnClaimStatus.Requested or ReturnClaimStatus.AwaitingShipment
        or ReturnClaimStatus.InTransit or ReturnClaimStatus.ActionRequired or ReturnClaimStatus.Disputed or ReturnClaimStatus.Suspended;

    // The pass's text: every claim while it fits the cursor column, otherwise the counts and as many of the unresolved and
    // undecided claims as fit (a claim left out is unknown). A long list never fails the pass that already stored its claims.
    // at is the moment the pass began, before its first request.
    internal static string Text(DateTimeOffset at, IReadOnlyCollection<string> open, IReadOnlyDictionary<string, List<string>> seen, IReadOnlyCollection<string> unresolved)
    {
        var listedUndecided = seen.Values.SelectMany(items => items).Where(IsListedUndecided).ToHashSet(StringComparer.Ordinal);
        var undecided = open.Where(id => listedUndecided.Any(item => item.LastIndexOf(':') == id.Length && item.StartsWith(id, StringComparison.Ordinal))).ToArray();
        var note = JsonSerializer.Serialize(new { at, open, seen, unresolved, undecided });
        for (var kept = Math.Max(unresolved.Count, undecided.Length); note.Length > CursorTextLimit; kept /= 2)
            note = JsonSerializer.Serialize(new { at, openCount = open.Count, seenCount = seen.ToDictionary(x => x.Key, x => x.Value.Count), unresolvedCount = unresolved.Count, unresolved = unresolved.Take(kept), undecided = undecided.Take(kept) });
        return note;
    }

    // The latest moment at which the claim was certainly still undecided by the last finished pass; null when that pass did not
    // see it waiting (or the text is another version's).
    internal static DateTimeOffset? UndecidedAt(string? note, string externalClaimId)
    {
        if (string.IsNullOrWhiteSpace(note)) return null;
        try
        {
            using var json = JsonDocument.Parse(note);
            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("undecided", out var undecided) && undecided.ValueKind == JsonValueKind.Array
                && undecided.EnumerateArray().Any(id => id.ValueKind == JsonValueKind.String && id.ValueEquals(externalClaimId))
                && json.RootElement.TryGetProperty("at", out var at) && at.TryGetDateTimeOffset(out var began)
                    ? began.ToUniversalTime() - ListLag
                    : null;
        }
        catch (JsonException) { return null; }
    }

    // An item of seen: "claim id:the claim's own status word".
    private static bool IsListedUndecided(string item) => IsUndecided(MarketplaceReturnStatus.Canonicalize(item[(item.LastIndexOf(':') + 1)..]));
}
