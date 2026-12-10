using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Persistence;

// The job types a dedup key with the activation-bootstrap prefix can belong to. Only QueueActivationBootstrapAsync (the
// activation import plan: reference lists, the order recovery read, the returns read) and the reference read's own
// follow-ups (their keys extend the tree read's key, same job type) ever create such a key, so the plan is the single
// source of this list. A query that asks "does the connection have an activation import job" names these types as well as
// the prefix: the jobs index (TenantId, JobType, JobDedupKey) then answers it, where the prefix alone (a LIKE on the key,
// which that index cannot serve under a language collation) read the whole jobs table once per connection.
internal static class ActivationBootstrapJobTypes
{
    public static readonly string[] All = [.. OrderReadStallPolicy.MarketplacePlatforms
        .SelectMany(platform => MarketplaceConnectionService.CreateInitialDataSyncPlan(platform, Guid.Empty, includeHepsiburadaCatalog: true)
            .Select(item => item.JobType)
            .Append(MarketplaceJobTypes.ForPlatform(platform, MarketplaceJobTypes.ReferenceSync)))
        .Distinct(StringComparer.Ordinal)
        .Order(StringComparer.Ordinal)];
}
