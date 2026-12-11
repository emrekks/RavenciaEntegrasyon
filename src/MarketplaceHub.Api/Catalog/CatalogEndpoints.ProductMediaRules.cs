using MarketplaceHub.Infrastructure.Persistence;

namespace MarketplaceHub.Api.Catalog;

public static partial class CatalogEndpoints
{
    // The pure rules of the picture writes are ProductMediaRules'; this is the name the API's own tests use.
    internal static string MediaRole(string? value) => ProductMediaRules.MediaRole(value);
}
