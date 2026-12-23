using System.Reflection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The bell names a stopped job as İşlem Takibi titles it: no job type falls to the nameless "Arka Plan".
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
}
