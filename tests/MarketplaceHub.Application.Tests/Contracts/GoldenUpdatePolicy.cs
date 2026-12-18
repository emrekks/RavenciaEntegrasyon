namespace MarketplaceHub.Application.Tests.Contracts;

// QA-007 (audit 6 Dec 2026): which golden a run may rewrite. MARKETPLACEHUB_UPDATE_GOLDENS=1 used to rewrite every golden
// that differed, so a wording change slipped into 41 golden commits unread. Now the variable names the goldens to rewrite,
// comma separated, each as its path under Fixtures/ ("PriceStockJobs/trendyol-stock-only-change.golden.json"), its file
// name, or a folder ending in '/' ("ReadJobs/"). "1", "true", "all" and the like are refused: regenerating every golden
// takes MARKETPLACEHUB_UPDATE_GOLDENS_ALL=1, said on purpose. Any update request fails on CI (CI=true), where nobody reads
// the rewritten files. Every rewritten golden is printed (ContractFixture).
internal static class GoldenUpdatePolicy
{
    public const string ListVariable = "MARKETPLACEHUB_UPDATE_GOLDENS";
    public const string AllVariable = "MARKETPLACEHUB_UPDATE_GOLDENS_ALL";

    private static readonly HashSet<string> BlanketValues = new(StringComparer.OrdinalIgnoreCase) { "1", "true", "yes", "on", "all", "*", "." };

    public sealed record Decision(bool Rewrite, string? Refusal);

    public static Decision Decide(string goldenPath, string? list, string? all, string? ci)
    {
        var listed = !string.IsNullOrWhiteSpace(list);
        var everything = all?.Trim() == "1";
        if (!listed && !everything) return new(false, null);
        if (string.Equals(ci?.Trim(), "true", StringComparison.OrdinalIgnoreCase))
            return new(false, $"Golden updates are refused on CI (CI=true): regenerate locally with {ListVariable}=<golden paths>, read the diff, commit it.");
        if (everything) return new(true, null);
        var entries = Entries(list!);
        var blanket = entries.FirstOrDefault(BlanketValues.Contains);
        if (blanket is not null || entries.Count == 0)
            return new(false, $"{ListVariable}={list!.Trim()} would rewrite every differing golden unread. Name the goldens to rewrite, comma separated (a path under Fixtures/, a file name, or a folder ending in '/'), e.g. {ListVariable}=PriceStockJobs/trendyol-stock-only-change.golden.json; to regenerate the whole set on purpose use {AllVariable}=1.");
        return new(entries.Any(entry => Selects(entry, goldenPath)), null);
    }

    public static IReadOnlyList<string> Entries(string list) =>
        [.. list.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(entry => entry.Replace('\\', '/'))];

    private static bool Selects(string entry, string goldenPath)
    {
        var path = goldenPath.Replace('\\', '/');
        if (entry.StartsWith("Fixtures/", StringComparison.Ordinal)) entry = entry["Fixtures/".Length..];
        // A golden stored as changes (GoldenStore) may be named by its stored file too.
        if (entry.EndsWith(GoldenStore.DeltaSuffix, StringComparison.Ordinal)) entry = entry[..^GoldenStore.DeltaSuffix.Length] + GoldenStore.FullSuffix;
        if (entry.EndsWith('/')) return path.StartsWith(entry, StringComparison.Ordinal);
        return string.Equals(entry, path, StringComparison.Ordinal)
            || (!entry.Contains('/', StringComparison.Ordinal) && string.Equals(entry, path[(path.LastIndexOf('/') + 1)..], StringComparison.Ordinal));
    }
}
