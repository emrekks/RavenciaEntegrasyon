using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Persistence;

// A trackingId answer that says nothing of a size its file carried.
internal static class HepsiburadaMissingLines
{
    public const string Status = "SONUÇ HENÜZ YOK";

    // The answer with a line of its own for each size Hepsiburada left out: no result yet (Retryable), so that size waits for the
    // next read within the check's deadline while the others get what was said of them. An answer that is broken otherwise (no line
    // at all, a code this check did not send, a code twice) comes back as it is and goes to review.
    public static List<RemoteOperationLine> AsWaiting(List<RemoteOperationLine> lines, IReadOnlyCollection<string> expectedSkus)
    {
        var expected = expectedSkus.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var answered = lines.Select(line => line.ExternalKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (lines.Count == 0 || answered.Count != lines.Count || !answered.IsSubsetOf(expected) || expected.Any(string.IsNullOrWhiteSpace)) return lines;
        return [.. lines, .. expected.Where(sku => !answered.Contains(sku)).Select(sku => new RemoteOperationLine(sku, false, null, null, true, Status))];
    }
}
