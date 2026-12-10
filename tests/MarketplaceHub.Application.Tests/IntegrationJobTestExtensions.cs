using MarketplaceHub.Domain;

namespace MarketplaceHub.Application.Tests;

internal static class IntegrationJobTestExtensions
{
    // An order a test builds by hand gets the columns derived from its snapshots, as the writers do (OrderSnapshots). AppDbContext
    // refuses a new order or a changed snapshot whose derived columns do not follow (ARC-002 F3/F4), where it once filled them in on save.
    public static Order Derived(this Order order)
    {
        MarketplaceHub.Infrastructure.Persistence.OrderSnapshots.Derive(order);
        return order;
    }

    // A job a test builds by hand gets its resource, operation and trigger type from its job type, as IntegrationJobFactory.New does
    // for the jobs the panel builds. AppDbContext refuses a job added without them (ARC-002 F2), where it once filled them in on save.
    public static IntegrationJob Stamped(this IntegrationJob job)
    {
        IntegrationJobMetadataPolicy.Stamp(job);
        return job;
    }
}
