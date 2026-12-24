using MarketplaceHub.Application;

namespace MarketplaceHub.Api.Marketplace;

public static class MarketplaceConnectionTestDispatchPolicy
{
    public static (bool IsMarketplace, string JobType) Resolve(string? platformCode) =>
        (ActiveIntegrationScope.IsMarketplace(platformCode), ActiveIntegrationScope.ConnectionTestJob(platformCode));
}
