using System.Text.RegularExpressions;
using Xunit;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// ARC-002 (CatalogListGenerationBump): the product list keeps its model-code rule check per tenant under an in-process generation
// (CatalogListGenerations); the generation must move whenever this process writes a card or a variant, or the list answers from a
// stale check (and groups by the stored links when they no longer follow the rule) until the cache lifetime ends. A save moves it in
// its two steps (the rule, CatalogListGenerations.Bump(ChangeTracker), stays with the counter; AppDbContext only hands it the
// tracker and the tenants back after the write: CatalogListGenerationSavePostgreSqlTests pins the counts). A write past the save
// (ExecuteUpdate/ExecuteDelete, raw SQL on catalog.products or catalog.product_variants) is seen by no step, so:
//   - every file holding such a write moves the generation itself (a file of SQL statements: the file that runs them);
//   - today's writers are named, so a new one is reviewed (where does it move the generation, and after its commit?).
public sealed partial class CatalogListGenerationDoorArchitectureTests
{
    private const string P = "src/MarketplaceHub.Infrastructure/Persistence/";
    private const string Context = P + "AppDbContext.cs";
    private const string Door = P + "CatalogListGenerations.cs";

    private static readonly HashSet<string> CardTables = new(StringComparer.Ordinal) { "Product", "ProductVariant", "catalog.products", "catalog.product_variants" };

    // A file whose SQL text another file runs: that file moves the generation.
    private static readonly Dictionary<string, string> RunBy = new(StringComparer.Ordinal)
    {
        [P + "PanelFactoryResetInventory.cs"] = P + "PanelFactoryResetService.cs",
    };

    // Today's writers of cards or variants past the save, and where each moves the generation.
    private static readonly Dictionary<string, string> Writers = new(StringComparer.Ordinal)
    {
        [P + "ModelMirror.cs"] = "MirrorAsync, after the brand write (the titles it writes are not read by the rule); inside the save's transaction",
        [P + "OperationalDataMaintenanceService.cs"] = "DeleteProductsAsync after its statement, and after the commit of the connection delete and of the full reset",
        [P + "PanelFactoryResetInventory.cs"] = "PanelFactoryResetService.RunAsync after the last delete group has been saved (no transaction)",
        [P + "ProductDeleteService.cs"] = "PurgeProductRowsAsync after its statement, and DeleteProductsAsync after the commit",
        [P + "ProductSaveVariantWrites.cs"] = "DeleteVariantRows after its statement, and ProductEditorSaveService.UpdateProductAsync after the variant purge's commit",
        [P + "ProductModelLinks.cs"] = "the model-link writes move it themselves (the whole-tenant and the save's link runs)",
    };

    [GeneratedRegex(@"\bCatalogListGenerations\s*\.\s*Bump\s*\(")]
    private static partial Regex BumpCall();

    // The files that write cards or variants past the save (the bypass scan of HookedTableBulkWriteArchitectureTests, kept to the two tables).
    internal static List<string> CardWriters(IEnumerable<(string File, string Text)> sources) =>
        [.. HookedTableBulkWriteArchitectureTests.Bypasses(sources, HookedTableBulkWriteArchitectureTests.RepositoryHooks(), HookedTableBulkWriteArchitectureTests.DbSets(),
                HookedTableBulkWriteArchitectureTests.Tables())
            .Counts.Keys.Where(key => CardTables.Contains(key[(key.IndexOf('|', StringComparison.Ordinal) + 1)..]))
            .Select(key => key[..key.IndexOf('|', StringComparison.Ordinal)]).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    // The writers that do not move the generation (in their own code, or in the code that runs their statements).
    internal static List<string> Offenders(IReadOnlyList<(string File, string Text)> sources)
    {
        var code = sources.ToDictionary(x => x.File, x => ArchitectureSource.Code(x.Text), StringComparer.Ordinal);
        return [.. CardWriters(sources).Where(file => !BumpCall().IsMatch(code.GetValueOrDefault(RunBy.GetValueOrDefault(file, file)) ?? ""))];
    }

    [Fact]
    public void The_rule_stays_with_the_counter_and_the_context_only_hands_it_the_save()
    {
        var sources = ArchitectureSource.Files("src").ToDictionary(x => x.File, x => x.Code, StringComparer.Ordinal);
        var context = sources[Context];
        Assert.Single(Regex.Matches(context, @"\bCatalogListGenerations\s*\.\s*Bump\s*\(\s*ChangeTracker\s*\)"));
        Assert.Single(Regex.Matches(context, @"\bCatalogListGenerations\s*\.\s*Bump\s*\(\s*catalogTenants\s*\)"));
        Assert.Equal(2, BumpCall().Matches(context).Count);
        Assert.DoesNotMatch(@"\bCatalogListGenerations\s*\.\s*Of\b", context);
        // The rule (which entries move which tenants) is the counter's own.
        Assert.Matches(@"Product\s+product\s*=>.*ProductVariant\s+variant\s*=>", sources[Door]);
    }

    [Fact]
    public void Every_writer_of_cards_or_variants_past_the_save_moves_the_generation()
    {
        var offenders = Offenders([.. HookedTableBulkWriteArchitectureTests.Sources()]);
        Assert.True(offenders.Count == 0,
            "A bulk or raw SQL write of catalog.products or catalog.product_variants skips the save's CatalogListGenerationBump steps: call "
            + $"CatalogListGenerations.Bump(tenantId) after the write (and after the commit of a transaction the writer owns): {string.Join(", ", offenders)}");
    }

    [Fact]
    public void Todays_writers_of_cards_or_variants_past_the_save_are_named()
    {
        Assert.Equal(Writers.Keys.Order(StringComparer.Ordinal), CardWriters(HookedTableBulkWriteArchitectureTests.Sources()));
        Assert.All(Writers.Values, where => Assert.False(string.IsNullOrWhiteSpace(where)));
    }

    // The guard on samples: a bulk write of each table without a move of the generation fails; with one, or a write of another table, passes.
    [Theory]
    [InlineData("await db.Products.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.BrandId, brandId), ct);", true)]
    [InlineData("await db.ProductVariants.Where(x => x.Id == id).ExecuteDeleteAsync(ct);", true)]
    [InlineData("await db.Database.ExecuteSqlRawAsync(\"DELETE FROM catalog.product_variants WHERE false\");", true)]
    [InlineData("await db.Database.ExecuteSqlRawAsync(\"UPDATE catalog.products SET \\\"BrandId\\\" = NULL\");", true)]
    [InlineData("await db.Products.Where(x => x.Id == id).ExecuteDeleteAsync(ct);\nCatalogListGenerations.Bump(tenantId);", false)]
    [InlineData("await db.Orders.Where(x => x.Id == id).ExecuteDeleteAsync(ct);", false)]
    // A move only named in a comment is no move.
    [InlineData("await db.Products.Where(x => x.Id == id).ExecuteDeleteAsync(ct);\n// CatalogListGenerations.Bump(tenantId);", true)]
    public void The_guard_fails_a_writer_that_does_not_move_the_generation(string code, bool fails)
    {
        var offenders = Offenders([("src/Example.cs", code)]);
        Assert.Equal(fails ? ["src/Example.cs"] : [], offenders);
    }
}
