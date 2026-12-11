using System.Text.RegularExpressions;
using Xunit;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// Big job 8 (platform profile), ratchet: a marketplace code is written once, as a PlatformCodes constant, and behaviour that
// differs per marketplace as data is read from PlatformProfile. The raw code literals ("TRENDYOL", ...) left in src are
// counted per file and the count may only shrink: a new branch uses the constant or the profile, and a file that is
// converted is lowered here (until then the shrink is only printed, so a branch that converts a file never breaks another
// branch's merge). Adapter folders name their own platform naturally and are not counted.
public sealed partial class PlatformCodeLiteralArchitectureTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [GeneratedRegex("\"(TRENDYOL|HEPSIBURADA|N11|PAZARAMA|PTTAVM|SHOPIFY)\"", RegexOptions.CultureInvariant)]
    private static partial Regex PlatformLiteral();

    internal static int Count(string code) => PlatformLiteral().Count(code);

    [Theory]
    [InlineData("var a = x == \"TRENDYOL\" || y is \"N11\" or \"PTTAVM\";", 3)]
    [InlineData("var a = x == PlatformCodes.Trendyol; // \"TRENDYOL\" in a comment", 0)]
    [InlineData("var a = $\"{x} \\\"N11\\\"\";", 0)]
    [InlineData("var a = \"TRENDYOL_EFATURAM\";", 0)]
    public void The_count_sees_raw_code_literals_only(string source, int expected) => Assert.Equal(expected, Count(ArchitectureSource.Code(source)));

    private static bool Counted(string file) =>
        !file.Contains("/Adapters/", StringComparison.Ordinal) && !file.EndsWith("/PlatformProfile.cs", StringComparison.Ordinal);

    // Raw platform code literals per file (all of src except Migrations and the adapter folders). Lower it when a file is converted.
    // Round 2 (11 Dec 2026) converted the rest of the 1,196. Left: Domain (it cannot see PlatformCodes), texts that name a marketplace
    // ("N11" as a display name), a member named PlatformCodes, and files other work owns (webhooks, full stock reconcile, HTTP client names).
    private static readonly Dictionary<string, int> Baseline = new(StringComparer.Ordinal)
    {
        ["src/MarketplaceHub.Application/InvoiceWorkspaceMarketplacePolicy.cs"] = 6,
        ["src/MarketplaceHub.Application/StockResendContracts.cs"] = 1,
        ["src/MarketplaceHub.Domain/InvoiceAmounts.cs"] = 1,
        ["src/MarketplaceHub.Domain/OrderModels.cs"] = 4,
        ["src/MarketplaceHub.Domain/ReturnDecisionScope.cs"] = 2,
        ["src/MarketplaceHub.Domain/ReturnModels.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/DependencyInjection.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Jobs/Handlers/N11SettlementSyncJobHandler.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/MarketplaceWebhookVerifier.cs"] = 3,
        ["src/MarketplaceHub.Infrastructure/Persistence/FullStockReconcileHourly.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/FullStockReconcileNightly.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/CatalogImportService.ProductImportUpsert.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/ProductJobService.ProductUpdate.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/ReturnReadService.ReturnSync.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/WebhookIngestService.WebhookIngest.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/MarketplaceWebhookService.cs"] = 19,
        ["src/MarketplaceHub.Infrastructure/Persistence/N11ProductPublicationComposer.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/N11ProductUpdateComposer.cs"] = 1,
    };

    [Fact]
    public void The_raw_platform_code_literals_per_file_only_shrink()
    {
        var found = ArchitectureSource.Files("src").Where(file => Counted(file.File)).ToDictionary(file => file.File, file => Count(file.Code), StringComparer.Ordinal);
        found = found.Where(x => x.Value > 0).ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
        var ratchet = ArchitectureSource.Compare(found, Baseline);
        ArchitectureSource.AssertNotGrown(ratchet, nameof(PlatformCodeLiteralArchitectureTests),
            "write a marketplace code as PlatformCodes.<Name> (or read the behaviour from PlatformProfile) instead of a raw \"TRENDYOL\"-style literal; " +
            "the count of raw literals in a file may only shrink.", output);
        output.WriteLine($"Raw platform code literals in src (outside adapters): {found.Values.Sum()} in {found.Count} files.");
    }
}
