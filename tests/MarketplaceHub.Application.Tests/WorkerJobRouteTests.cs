using System.Reflection;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Worker;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-006 (audit 6 Dec 2026): the worker routes every job type the panel defines to exactly one runner, and the invoice types
// come from InvoicingJobTypes.All instead of a hand-written copy in the worker.
public sealed class WorkerJobRouteTests
{
    private static IEnumerable<string> Constants(Type holder) => holder.GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(field => field is { IsLiteral: true } && field.FieldType == typeof(string))
        .Select(field => (string)field.GetRawConstantValue()!);

    public static TheoryData<string> DefinedJobTypes()
    {
        var data = new TheoryData<string>();
        foreach (var jobType in MarketplaceJobTypes.ProcessorJobTypes.Concat(InvoicingJobTypes.All).Concat(Constants(typeof(InvoicingJobTypes)))
                     .Concat(JobTypeRegistry.WritingJobTypes).Concat(JobTypeRegistry.OrderReadSyncJobTypes).Concat(JobTypeRegistry.ProductCatalogSyncJobTypes)
                     .Concat(JobTypeRegistry.ListingVerificationJobTypes).Concat(JobTypeRegistry.ProductMediaArchiveJobTypes)
                     .Append(PanelJobTypes.FactoryReset).Append("IMPORT_PREVIEW").Append("IMPORT_APPLY")
                     .Distinct(StringComparer.Ordinal))
            data.Add(jobType);
        return data;
    }

    [Theory]
    [MemberData(nameof(DefinedJobTypes))]
    public void EveryDefinedJobTypeHasExactlyOneRoute(string jobType)
    {
        var route = Worker.Worker.RouteOf(jobType);
        Assert.NotNull(route);
        var claims = new[]
        {
            jobType is "IMPORT_PREVIEW" or "IMPORT_APPLY", jobType == PanelJobTypes.FactoryReset, ProductMediaJobTypes.IsProductMediaJob(jobType),
            MarketplaceJobTypes.IsMarketplaceProcessorJob(jobType), InvoicingJobTypes.IsInvoicingJob(jobType)
        };
        Assert.Equal(1, claims.Count(claim => claim));
    }

    [Fact]
    public void TheInvoiceRouteIsEveryInvoiceJobTypeConstant()
    {
        Assert.Equal(Constants(typeof(InvoicingJobTypes)).Order(StringComparer.Ordinal), InvoicingJobTypes.All.Order(StringComparer.Ordinal));
        Assert.All(InvoicingJobTypes.All, jobType => Assert.Equal(Worker.Worker.JobRoute.Invoicing, Worker.Worker.RouteOf(jobType)));
    }

    [Fact]
    public void AnUnknownTypeHasNoRoute() => Assert.Null(Worker.Worker.RouteOf("NOT_A_JOB_TYPE"));

    // The bool path's generic refusal names the job type; a named refusal keeps its own code.
    [Fact]
    public void TheGenericRefusalNamesTheJobType()
    {
        var generic = MarketplaceHub.Infrastructure.Persistence.MarketplaceJobProcessor.BoolPathRejected(MarketplaceJobTypes.ReferenceSync);
        Assert.Equal(JobCompletionKind.Blocked, generic.Kind);
        Assert.Equal("F3_JOB_REJECTED", generic.ErrorCode);
        Assert.Contains(MarketplaceJobTypes.ReferenceSync, generic.ErrorSummary);
        var run = new MarketplaceHub.Infrastructure.Persistence.JobRunContext();
        Assert.False(run.Rejected("REFERENCE_SCOPE_INVALID", "x"));
        Assert.Equal("REFERENCE_SCOPE_INVALID", run.Rejection!.ErrorCode);
        Assert.Equal(JobCompletionKind.Blocked, run.Rejection.Kind);
    }
}
