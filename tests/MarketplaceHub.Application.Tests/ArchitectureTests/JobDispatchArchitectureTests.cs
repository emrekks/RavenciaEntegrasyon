using System.Runtime.CompilerServices;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// ARC-006 (P10, 9 Dec 2026): the marketplace processor decides what runs a job type from one table, JobRoutes. A job type
// added to MarketplaceJobTypes.ProcessorJobTypes without a row (or a row for a type the worker never sends) turns this red.
public sealed class JobDispatchArchitectureTests
{
    private static readonly IJobHandler[] Classes = [.. typeof(MarketplaceJobProcessor).Assembly.GetTypes()
        .Where(type => typeof(IJobHandler).IsAssignableFrom(type) && type is { IsAbstract: false, IsInterface: false })
        .Select(type => (IJobHandler)RuntimeHelpers.GetUninitializedObject(type))];

    [Fact]
    public void TheTableHasExactlyOneRowPerProcessorJobType()
    {
        Assert.Equal(MarketplaceJobTypes.ProcessorJobTypes.Count, MarketplaceJobTypes.ProcessorJobTypes.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(MarketplaceJobTypes.ProcessorJobTypes.Order(StringComparer.Ordinal), MarketplaceJobProcessor.RoutedJobTypes.Order(StringComparer.Ordinal));
    }

    // A row names the class that really runs the type: a run handler that lists it, or the IJobHandler class that handles it.
    [Fact]
    public void EveryRowNamesTheClassThatDeclaresTheType()
    {
        var processor = new MarketplaceJobProcessor(null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!,
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), TimeProvider.System);
        Assert.All(MarketplaceJobProcessor.RoutedJobTypes, jobType =>
        {
            var runner = MarketplaceJobProcessor.RunnerOf(jobType);
            Assert.NotNull(runner);
            var declaring = processor.RunJobHandlers.Where(handler => handler.JobTypes.Contains(jobType)).Select(handler => handler.GetType())
                .Concat(Classes.Where(handler => handler.Handles(jobType)).Select(handler => handler.GetType()))
                .ToList();
            Assert.Equal([runner], declaring);
        });
    }

    // The processor asks its IJobHandler classes before the table's steps, so each class handles exactly one routed type, the
    // one whose row names it, and no type outside the table.
    [Fact]
    public void EachHandlerClassHandlesOnlyItsOwnRow()
    {
        var known = MarketplaceJobTypes.ProcessorJobTypes.Append("NOT_A_JOB_TYPE").ToList();
        Assert.All(Classes, handler =>
        {
            var handled = known.Where(handler.Handles).ToList();
            var single = Assert.Single(handled);
            Assert.Equal(handler.GetType(), MarketplaceJobProcessor.RunnerOf(single));
        });
    }

    [Fact]
    public void AnUnknownTypeHasNoRow() => Assert.Null(MarketplaceJobProcessor.RunnerOf("NOT_A_JOB_TYPE"));
}
