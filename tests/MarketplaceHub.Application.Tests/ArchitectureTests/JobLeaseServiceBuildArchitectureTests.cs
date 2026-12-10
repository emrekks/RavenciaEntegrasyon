using Xunit;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// The error text of a finished job is masked where the lease service completes it (JobErrorMask). A lease service built without the mask
// would write a marketplace's quoted keys into the queue, so the production code builds it in exactly one place by hand, with the mask
// (the worker's lease-control pool); every other build is the container's, whose constructor takes the mask as a required parameter.
public sealed class JobLeaseServiceBuildArchitectureTests
{
    [Fact]
    public void The_lease_service_is_built_by_hand_only_by_the_lease_control_pool_and_with_the_error_mask()
    {
        var builds = ArchitectureSource.Files("src")
            .SelectMany(x => x.Code.Split('\n').Select(line => (x.File, Line: line)))
            .Where(x => x.Line.Contains("new JobLeaseService(", StringComparison.Ordinal))
            .ToList();
        var build = Assert.Single(builds);
        Assert.Equal("src/MarketplaceHub.Infrastructure/Persistence/LeaseControlDatabase.cs", build.File);
        Assert.Contains("errorMask", build.Line, StringComparison.Ordinal);
    }

    [Fact]
    public void The_lease_service_takes_the_error_mask_as_a_required_parameter()
    {
        var constructor = Assert.Single(typeof(MarketplaceHub.Infrastructure.Persistence.JobLeaseService).GetConstructors());
        var mask = Assert.Single(constructor.GetParameters(), x => x.ParameterType == typeof(MarketplaceHub.Infrastructure.Persistence.JobErrorMask));
        Assert.False(mask.IsOptional);
    }
}
