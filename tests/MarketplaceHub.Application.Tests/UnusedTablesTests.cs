using System.Text.RegularExpressions;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-016 (audit 6 Dec 2026): ops.feature_flags was left from an early design (there is no automatic invoice flag; the
// server-wide switches are the FeatureFlags configuration section, not this table). No code reads or writes it. Its
// sibling tables integration.reconciliation_runs and integration.reconciliation_differences are gone
// (DropUnusedReconciliationTables). The table still holds one stale row, so a later release drops it; until then only its
// model mapping and the reset inventory (which leaves it alone) name it. The release that drops it deletes this test.
public sealed partial class UnusedTablesTests
{
    private static readonly string[] Allowed =
    [
        "src/MarketplaceHub.Domain/OperationalModels.cs", "src/MarketplaceHub.Infrastructure/Persistence/AppDbContext.cs",
        "src/MarketplaceHub.Infrastructure/Persistence/PanelFactoryResetInventory.cs",
    ];

    [GeneratedRegex(@"\b(?:feature_flags|FeatureFlag)\b|\.FeatureFlags\b", RegexOptions.CultureInvariant)]
    private static partial Regex UnusedName();

    [Fact]
    public void No_code_reads_or_writes_the_unused_table()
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
        Assert.True(uses.Count == 0, "This table is about to be dropped (ARC-016); nothing may use it:\n" + string.Join("\n", uses));
    }
}
