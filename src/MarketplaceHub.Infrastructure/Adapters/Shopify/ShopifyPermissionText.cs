namespace MarketplaceHub.Infrastructure.Adapters.Shopify;

// The words of a permission Shopify refused, as the adapter's errors write them and the connection test reads them back.
internal static class ShopifyPermissionText
{
    internal const string AccessDenied = "Shopify erişim izni reddedildi";
    internal const string MissingScope = "Shopify API izni eksik";

    // Whether a failed probe's note (it quotes the error's own text) names a refused permission. Any other failure (quota,
    // timeout, server fault, unreadable answer) says nothing about the app's permissions.
    internal static bool IsIn(string? evidenceNote) => evidenceNote is not null
        && (evidenceNote.Contains(AccessDenied, StringComparison.Ordinal) || evidenceNote.Contains(MissingScope, StringComparison.Ordinal));
}
