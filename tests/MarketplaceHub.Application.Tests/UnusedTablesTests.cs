using System.Text.RegularExpressions;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-016 (audit 6 Dec 2026): integration.reconciliation_runs, integration.reconciliation_differences and ops.feature_flags
// were left from an early design (reconciliation lives in full_stock_reconcile_* and reconciliation_catches; there is no
// automatic invoice flag). Expand-contract step 1: no code reads or writes them, so the next release can drop the tables
// while this one still runs. Only their model mapping and the reset inventories (which leave them alone) name them.
// The release that drops them deletes this test with them.
public sealed partial class UnusedTablesTests
{
    private static readonly string[] Allowed =
    [
        "src/MarketplaceHub.Domain/IntegrationModels.cs", "src/MarketplaceHub.Domain/OperationalModels.cs",
        "src/MarketplaceHub.Infrastructure/Persistence/AppDbContext.cs", "src/MarketplaceHub.Infrastructure/Persistence/MarketplaceModelConfiguration.cs",
        "src/MarketplaceHub.Infrastructure/Persistence/PanelFactoryResetInventory.cs", "src/MarketplaceHub.Infrastructure/Persistence/ConnectionDataInventory.cs",
    ];

    [GeneratedRegex(@"\b(?:reconciliation_runs|reconciliation_differences|feature_flags|ReconciliationRuns|ReconciliationDifferences|ReconciliationRun|ReconciliationDifference|FeatureFlag)\b|\.FeatureFlags\b", RegexOptions.CultureInvariant)]
    private static partial Regex UnusedName();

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
            .Where(x => UnusedName().IsMatch(x.Line))
            .Select(x => $"{x.File}:{x.Number}: {x.Line.Trim()}")
            .ToList();
        Assert.True(uses.Count == 0, "These tables are about to be dropped (ARC-016); nothing may use them:\n" + string.Join("\n", uses));
    }
}
