using MarketplaceHub.Infrastructure.Persistence;

namespace MarketplaceHub.Api.Catalog;

public static partial class CatalogEndpoints
{
    // The pure rules of the picture writes are ProductMediaRules'; this is the name the API's own tests use.
    internal static string MediaRole(string? value) => ProductMediaRules.MediaRole(value);

    // The codes ProductMediaWriteService answers with on these routes. The endpoints pass them on as they are, and ApiErrorCatalog
    // (so the OpenAPI document) lists them: "PRODUCT_MEDIA_CHANGED", "PRODUCT_MEDIA_DELETE_LIMIT", "PRODUCT_MEDIA_NOT_FOUND",
    // "PRODUCT_MEDIA_RECONCILE_INVALID", "PRODUCT_MEDIA_REORDER_INVALID", "PRODUCT_MEDIA_REORDER_STALE", "PRODUCT_MEDIA_URL_CONFLICT",
    // "PRODUCT_MEDIA_URL_INVALID".
}
