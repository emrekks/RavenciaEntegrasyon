using Xunit;

namespace MarketplaceHub.Application.Tests;

// Tests that start the worker's lanes (or the quota-aware modes) write process-wide queue state: QuotaLines.Shared.Settings,
// QuotaPressure.Shared.Saturation and its Released handlers. They run in this collection, alone and after the parallel ones, so no
// test that reads that state (SharedRateLimiter.WaitAsync over QuotaLines.Shared, the quota hold) sees it change under it.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessWideQueueStateCollection
{
    public const string Name = "process-wide-queue-state";
}
