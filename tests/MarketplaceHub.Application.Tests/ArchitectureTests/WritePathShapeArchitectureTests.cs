using System.Text.RegularExpressions;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;
using Xunit.Abstractions;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// P7 of the 9 Dec 2026 review (COD-004 and the Version++ count): two baselines that may only shrink.
// - PriceInventoryComposer.BuildAsync took fifteen parameters; what a build is for now travels in PriceInventoryBuildOptions,
//   so a new option is a property there, not another parameter.
// - A loaded row moves to its next concurrency version through ConcurrencyVersion.BumpVersion; code writes no `.Version++`,
//   `.Version += 1` or `x.Version = x.Version + 1` of its own. An increment inside ExecuteUpdate (SetProperty) runs in SQL
//   and is not counted.
public sealed partial class WritePathShapeArchitectureTests(ITestOutputHelper output)
{
    // The most parameters any BuildAsync overload of the composer has (9 Dec 2026: tenant, connection, options, token).
    private const int ComposerParameterBaseline = 4;

    [Fact]
    public void The_price_and_stock_composer_takes_no_more_parameters()
    {
        var most = typeof(PriceInventoryComposer).GetMethods().Where(x => x.Name == nameof(PriceInventoryComposer.BuildAsync)).Max(x => x.GetParameters().Length);
        if (most < ComposerParameterBaseline) output.WriteLine($"PriceInventoryComposer.BuildAsync takes {most} parameters (baseline {ComposerParameterBaseline}): lower the baseline.");
        Assert.True(most <= ComposerParameterBaseline,
            $"PriceInventoryComposer.BuildAsync takes {most} parameters (baseline {ComposerParameterBaseline}): add the new option to PriceInventoryBuildOptions instead.");
    }

    // row.Version++, ++row.Version, row.Version += 1, row.Version = row.Version + 1 (any receiver).
    [GeneratedRegex(@"\.Version\s*(?:\+\+|\+=\s*1\b)|\+\+\s*[\w.]+\.Version\b|(?<row>\b[\w.]+)\.Version\s*=\s*\k<row>\.Version\s*\+\s*1\b", RegexOptions.CultureInvariant)]
    private static partial Regex HandIncrement();

    internal static Dictionary<string, int> Increments(IEnumerable<(string File, string Code)> files) =>
        files.Select(x => (x.File, Count: HandIncrement().Matches(x.Code).Count)).Where(x => x.Count > 0).ToDictionary(x => x.File, x => x.Count, StringComparer.Ordinal);

    // Hand-written increments per file, 9 Dec 2026 (may only shrink): the helper itself.
    private static readonly Dictionary<string, int> Allowed = new(StringComparer.Ordinal)
    {
        ["src/MarketplaceHub.Domain/ConcurrencyVersion.cs"] = 1,
    };

    [Fact]
    public void No_new_hand_written_version_increment() =>
        ArchitectureSource.AssertNotGrown(ArchitectureSource.Compare(Increments(ArchitectureSource.Files("src")), Allowed), nameof(WritePathShapeArchitectureTests),
            "move a loaded row to its next version with row.BumpVersion() (ConcurrencyVersion) instead of writing the increment.", output);

    [Theory]
    [InlineData("order.Version++;", 1)]
    [InlineData("if (changed) { state.ActualStatus = \"LIVE\"; row.Offer.Version++; }", 1)]
    [InlineData("++job.Version;", 1)]
    [InlineData("run.Version += 1;", 1)]
    [InlineData("run.Version = run.Version + 1;", 1)]
    [InlineData("offer.PriceVersion++; user.SessionVersion++; item.ProjectionVersion++;", 0)]
    [InlineData("await q.ExecuteUpdateAsync(s => s.SetProperty(x => x.Version, x => x.Version + 1), ct);", 0)]
    [InlineData("row.BumpVersion(); // row.Version++", 0)]
    public void The_scanner_counts_hand_written_increments(string source, int expected) =>
        Assert.Equal(expected, HandIncrement().Matches(ArchitectureSource.Code(source)).Count);

    [Fact]
    public void A_new_hand_written_increment_is_refused()
    {
        var files = new[] { ("src/MarketplaceHub.Infrastructure/Persistence/CatalogService.cs", ArchitectureSource.Code("product.Version++;")) };
        Assert.Single(ArchitectureSource.Compare(Increments(files), Allowed).Grown);
    }

    // The helper adds one and nothing else, once per call.
    [Fact]
    public void BumpVersion_adds_one()
    {
        var row = new Row { Version = 7 };
        row.BumpVersion();
        Assert.Equal(8, row.Version);
        row.BumpVersion();
        Assert.Equal(9, row.Version);
    }

    private sealed class Row : IConcurrencyVersioned
    {
        public long Version { get; set; }
    }
}
