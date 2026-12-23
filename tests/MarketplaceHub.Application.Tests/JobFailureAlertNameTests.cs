using System.Reflection;
using System.Text.RegularExpressions;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The bell names a stopped job as İşlem Takibi titles it (features/operations/job-presentation.ts): no job type falls to the
// nameless "Arka Plan", and a type both sides name reads the same.
public sealed class JobFailureAlertNameTests
{
    private const string Nameless = "Arka Plan";

    [Fact]
    public void Every_job_type_has_a_name_of_its_own()
    {
        var types = new[] { typeof(MarketplaceJobTypes), typeof(InvoicingJobTypes), typeof(PanelJobTypes), typeof(ProductMediaJobTypes) }
            .SelectMany(holder => holder.GetFields(BindingFlags.Public | BindingFlags.Static))
            .Where(field => field.IsLiteral && field.Name != nameof(MarketplaceJobTypes.ActivationBootstrapPrefix))
            .Select(field => (string)field.GetRawConstantValue()!)
            .Concat(MarketplaceHub.Infrastructure.Jobs.DispatcherLanes.ImportJobTypes)
            .Distinct(StringComparer.Ordinal).ToList();
        Assert.True(types.Count > 60, $"Only {types.Count} job types found.");
        Assert.DoesNotContain(types, type => JobFailureAlertPolicy.JobName(type) == Nameless);
    }

    [Fact]
    public void The_bell_and_the_job_list_name_a_job_alike()
    {
        var source = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "MarketplaceHub.Web", "src", "features", "operations", "job-presentation.ts"));
        var titles = Regex.Matches(source, @"\b(?<type>[A-Z0-9]+(?:_[A-Z0-9]+)+): job\(\s*'(?<title>[^']+)'", RegexOptions.CultureInvariant);
        Assert.True(titles.Count > 35, $"Only {titles.Count} titles found; the scan no longer reads the source.");
        Assert.Empty(titles.Where(match => JobFailureAlertPolicy.JobName(match.Groups["type"].Value) != match.Groups["title"].Value)
            .Select(match => $"{match.Groups["type"].Value}: {JobFailureAlertPolicy.JobName(match.Groups["type"].Value)} / {match.Groups["title"].Value}"));
    }

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "MarketplaceHub.sln"))) return directory.FullName;
        throw new InvalidOperationException("MarketplaceHub.sln not found above the test output.");
    }
}
