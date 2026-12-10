using MarketplaceHub.Domain;

namespace MarketplaceHub.Application.Tests;

internal static class IntegrationJobTestExtensions
{
    // A job a test builds by hand gets its resource, operation and trigger type from its job type, as IntegrationJobFactory.New does
    // for the jobs the panel builds. AppDbContext refuses a job added without them (ARC-002 F2), where it once filled them in on save.
    public static IntegrationJob Stamped(this IntegrationJob job)
    {
        IntegrationJobMetadataPolicy.Stamp(job);
        return job;
    }
}
