using System.Text.RegularExpressions;
using Xunit;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// ARC-007 F4 (10 Dec 2026): the API never runs a job processor itself. Work an endpoint wants done inside its request goes through
// an inline runner, which adds the job already leased to the request and closes it with the outcome (InlineJobRunner:
// ConnectionTestInlineRunner, InstantOrderReadRunner; the invoice steps use InvoiceInlineRunner, which has its own leasing). So no
// file of the API project names the marketplace or the invoicing processor, as a type or as a parameter: the baseline is 0 and
// there is no list of allowed files. A processor taken by the API again would run work with no job record (İşlem Takibi shows
// nothing, the lease rules are skipped, a second worker could run it too).
public sealed partial class ApiProcessorCallArchitectureTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [GeneratedRegex(@"\b(IMarketplaceJobProcessor|IInvoicingJobProcessor|MarketplaceJobProcessor|InvoicingJobProcessor)\b", RegexOptions.CultureInvariant)]
    private static partial Regex ProcessorName();

    // The sanitised code keeps a plain string's letters; those are text, not a use.
    [GeneratedRegex("\"[^\"\n]*\"", RegexOptions.CultureInvariant)]
    private static partial Regex PlainString();

    internal static Dictionary<string, int> Uses(IEnumerable<(string File, string Code)> files) =>
        files.Select(x => (x.File, Count: ProcessorName().Matches(PlainString().Replace(x.Code, "\"\"")).Count)).Where(x => x.Count > 0).ToDictionary(x => x.File, x => x.Count, StringComparer.Ordinal);

    [Fact]
    public void The_api_names_no_job_processor() =>
        ArchitectureSource.AssertNotGrown(ArchitectureSource.Compare(Uses(ArchitectureSource.Files("src/MarketplaceHub.Api")), new Dictionary<string, int>()), nameof(ApiProcessorCallArchitectureTests),
            "an API endpoint runs work through an inline runner (a job leased to the request), never a job processor (ARC-007).", output);

    [Fact]
    public void The_scan_counts_code_and_not_comments_or_text()
    {
        var found = Uses([("src/MarketplaceHub.Api/New/NewEndpoints.cs", ArchitectureSource.Code("static Task<IResult> Run(IMarketplaceJobProcessor processor) => processor.ProcessAsync(); // IInvoicingJobProcessor\nvar s = \"MarketplaceJobProcessor\";"))]);
        Assert.Equal(1, found["src/MarketplaceHub.Api/New/NewEndpoints.cs"]);
        Assert.Throws<Xunit.Sdk.TrueException>(() => ArchitectureSource.AssertNotGrown(ArchitectureSource.Compare(found, new Dictionary<string, int>()), "Sample", "rule", output));
    }

    // The two runners the API uses are the only way in; they exist and are not processors.
    [Fact]
    public void The_inline_runners_the_api_uses_are_registered_services_of_the_infrastructure()
    {
        var infrastructure = string.Join('\n', ArchitectureSource.Files("src/MarketplaceHub.Infrastructure").Select(x => x.Code));
        Assert.Contains("IConnectionTestInlineRunner, ConnectionTestInlineRunner", infrastructure, StringComparison.Ordinal);
        Assert.Contains("IInstantOrderReadRunner, InstantOrderReadRunner", infrastructure, StringComparison.Ordinal);
    }
}
