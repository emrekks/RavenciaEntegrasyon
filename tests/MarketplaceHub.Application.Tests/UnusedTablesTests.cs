using System.Text.RegularExpressions;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The seven tables of the removed Imports page (/imports), three of the dashboard schema (the dashboard computes these figures
// itself) and the listing attributes' (the values are kept elsewhere). Expand-contract step 1: no code reads or writes them, so a
// later release can drop them while this one still runs. Only their model mapping and the reset inventories name them. The release
// that drops them deletes this test.
public sealed partial class UnusedTablesTests
{
    private static readonly string[] Allowed =
    [
        "src/MarketplaceHub.Domain/ImportModels.cs", "src/MarketplaceHub.Infrastructure/Persistence/AppDbContext.cs",
        "src/MarketplaceHub.Infrastructure/Persistence/CatalogModelConfiguration.cs", "src/MarketplaceHub.Infrastructure/Persistence/PanelFactoryResetInventory.cs",
        "src/MarketplaceHub.Infrastructure/Persistence/ConnectionDataInventory.cs", "src/MarketplaceHub.Infrastructure/Persistence/DashboardModelConfiguration.cs",
        "src/MarketplaceHub.Domain/DashboardModels.cs", "src/MarketplaceHub.Domain/CatalogModels.cs",
    ];

    [GeneratedRegex(@"\b(?:import_(?:sessions|column_profiles|column_mappings|staging_records|match_candidates|decisions)|field_provenance|ImportSessions|ImportColumn(?:Profile|Mapping)s?|ImportStagingRecords?|ImportMatchCandidates?|ImportDecisions?|FieldProvenance)\b|(?:<|\bnew )ImportSession\b", RegexOptions.CultureInvariant)]
    private static partial Regex UnusedName();

    [GeneratedRegex(@"\bdashboard\W{1,3}(?:revenue_daily|low_stock|sync_status)\b|\bchannel_listing_attributes\b|\bDashboard(?:RevenueDaily|LowStockProjections?|SyncStatusProjections?)\b|\bChannelListingAttributes?\b", RegexOptions.CultureInvariant)]
    private static partial Regex UnusedReadModelName();

    [Fact]
    public void No_code_reads_or_writes_the_unused_tables()
    {
        var root = TestRepository.Root();
        var separator = Path.DirectorySeparatorChar;
        var uses = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{separator}obj{separator}", StringComparison.Ordinal) && !file.Contains($"{separator}bin{separator}", StringComparison.Ordinal)
                && !file.Contains($"{separator}Migrations{separator}", StringComparison.Ordinal))
            .Select(file => (File: Path.GetRelativePath(root, file).Replace('\\', '/'), Lines: File.ReadAllLines(file)))
            .Where(x => !Allowed.Contains(x.File, StringComparer.Ordinal))
            .SelectMany(x => x.Lines.Select((line, index) => (x.File, Number: index + 1, Line: line)))
            .Where(x => UnusedName().IsMatch(x.Line) || UnusedReadModelName().IsMatch(x.Line))
            .Select(x => $"{x.File}:{x.Number}: {x.Line.Trim()}")
            .ToList();
        Assert.True(uses.Count == 0, "These tables are about to be dropped; nothing may use them:\n" + string.Join("\n", uses));
    }
}
