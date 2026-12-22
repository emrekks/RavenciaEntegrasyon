using System.Text.RegularExpressions;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ops.push_apns_credentials held an APNs key per tenant; the key is the installation's (ApnsKey). Expand-contract step 1: no code reads
// or writes the table, so the next release can drop it while this one still runs. Only its model mapping and the factory reset's
// inventory (which leaves it alone) name it. The release that drops it deletes this test.
public sealed partial class UnusedTablesTests
{
    private static readonly string[] Allowed =
    [
        "src/MarketplaceHub.Domain/PushModels.cs", "src/MarketplaceHub.Infrastructure/Persistence/AppDbContext.cs",
        "src/MarketplaceHub.Infrastructure/Persistence/PushModelConfiguration.cs", "src/MarketplaceHub.Infrastructure/Persistence/PanelFactoryResetInventory.cs",
    ];

    [GeneratedRegex(@"\b(?:push_apns_credentials|PushApnsCredentials?)\b", RegexOptions.CultureInvariant)]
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
        Assert.True(uses.Count == 0, "This table is about to be dropped; nothing may use it:\n" + string.Join("\n", uses));
    }
}
