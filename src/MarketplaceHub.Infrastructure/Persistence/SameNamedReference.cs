using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Which of a marketplace's same-named values a panel name takes. Marketplaces list one name more than once under other ids (22 Dec
// 2026, live: N11 "Uzun Kol" and "Uzun kol"), so a name never decides alone and a name listed twice is never left unmapped for it.
// In this order: the one written exactly like the panel's; the one the connection already uses; one without stray spaces; the
// lowest id, so every run gives the same answer. The panel's own buttons apply the same order (same-named-value.ts).
internal static class SameNamedReference
{
    private static readonly HashSet<string> None = [];

    internal static T Choose<T>(string panelName, IEnumerable<T> candidates, Func<T, string> name, Func<T, string> externalId, IReadOnlySet<string>? used = null) =>
        candidates
            .OrderByDescending(x => string.Equals(name(x).Trim(), panelName.Trim(), StringComparison.Ordinal))
            .ThenByDescending(x => (used ?? None).Contains(externalId(x)))
            .ThenByDescending(x => IsCleanlyWritten(name(x)))
            .ThenBy(externalId, ExternalIds)
            .First();

    // Whole numbers by value ("9" before "10"), anything else byte for byte.
    internal static readonly IComparer<string> ExternalIds = Comparer<string>.Create((left, right) =>
        IsWholeNumber(left) && IsWholeNumber(right) && CompareNumbers(left.TrimStart('0'), right.TrimStart('0')) is var difference and not 0
            ? difference
            : string.CompareOrdinal(left, right));

    private static bool IsCleanlyWritten(string name) =>
        string.Equals(name, string.Join(' ', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), StringComparison.Ordinal);

    private static bool IsWholeNumber(string id) => id.Length > 0 && id.All(char.IsAsciiDigit);

    private static int CompareNumbers(string left, string right) => left.Length != right.Length ? left.Length.CompareTo(right.Length) : string.CompareOrdinal(left, right);

    // A field's values by the key their names are compared with. What the connection already uses for the field is read only when a
    // name is listed more than once.
    internal static async Task<ByName> ReadAsync(AppDbContext db, Guid tenantId, Guid connectionId, string externalAttributeId, IReadOnlyList<ReferenceItem> values, Func<string, string> key, CancellationToken cancellationToken)
    {
        var byKey = values.ToLookup(x => key(x.Name), StringComparer.Ordinal);
        if (byKey.All(group => group.Count() == 1)) return new(byKey, None);
        var suffix = "/" + externalAttributeId;
        var used = await db.AttributeValueMappings.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ScopeExternalId.EndsWith(suffix))
            .Select(x => x.ExternalId).Distinct()
            .ToListAsync(cancellationToken);
        return new(byKey, used.ToHashSet(StringComparer.Ordinal));
    }

    internal sealed class ByName(ILookup<string, ReferenceItem> byKey, IReadOnlySet<string> used)
    {
        public ReferenceItem? Find(string key, string panelName) => byKey.Contains(key) ? Choose(panelName, byKey[key], x => x.Name, x => x.ExternalId, used) : null;
    }
}
