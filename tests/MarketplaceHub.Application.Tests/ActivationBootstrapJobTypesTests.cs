using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The stall judgement looks the activation import jobs up by these types as well as by the key prefix (OrderReadStalls).
public sealed class ActivationBootstrapJobTypesTests
{
    // Every job type the activation plan can queue (whatever the Hepsiburada catalog switch) and the reference read's follow-up
    // (same type as the tree read) are in the list: a new type in the plan reaches the stall judgement too.
    [Fact]
    public void The_lookup_names_every_job_type_the_activation_import_can_queue()
    {
        var listed = ActivationBootstrapJobTypes.All;
        foreach (var platform in OrderReadStallPolicy.MarketplacePlatforms)
            foreach (var withCatalog in new[] { true, false })
            {
                var queued = MarketplaceConnectionService.CreateInitialDataSyncPlan(platform, Guid.NewGuid(), withCatalog).Select(x => x.JobType);
                Assert.All(queued, type => Assert.Contains(type, listed));
                Assert.Contains(MarketplaceJobTypes.ForPlatform(platform, MarketplaceJobTypes.ReferenceSync), listed);
            }
        Assert.Equal(listed.Distinct(StringComparer.Ordinal).Count(), listed.Length);
        Assert.All(listed, type => Assert.Contains(type, MarketplaceJobTypes.ProcessorJobTypes));
        // Not a list that means "everything": the lookup would be as wide as before.
        Assert.True(listed.Length < MarketplaceJobTypes.ProcessorJobTypes.Count / 3);
    }
}
