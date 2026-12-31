using MarketplaceHub.Domain;

namespace MarketplaceHub.Application;

// What a catalog page says about the sale state of one linked variant (ListingSaleState). The link is matched to the
// page's variants by the closest code first: the marketplace's own variant id, then the barcode, then the stock code
// (Trendyol gives several variants one stockCode, so a stock code alone may name more than one). A match that names
// different states is unknown; no match leaves the stored state as it is.
public sealed record ListingSaleStateRead(string? State, string? Reason);

public static class ListingSaleStateReads
{
    public static ListingSaleStateRead? For(string externalId, string? externalBarcode, string? externalSku, IReadOnlyCollection<RemoteCatalogVariant> variants)
    {
        var matches = Matching(externalId, externalBarcode, externalSku, variants);
        if (matches.Count == 0) return null;
        // A closing keeps its reason; a product listed without a state whose own status names it active (Shopify ACTIVE) keeps that
        // as its reason (ListingSaleState.ListedActive), which only the sale-status switch reads.
        var reads = matches.Select(variant => new ListingSaleStateRead(variant.SaleState, variant.SaleState == ListingSaleState.OffSale ? variant.SaleStateReason
            : variant.SaleState is null && variant.ListedActive == true ? ListingSaleState.ListedActive : null)).Distinct().ToList();
        return reads.Count == 1 ? reads[0] : new ListingSaleStateRead(null, null);
    }

    // The rows of a read that are the link's: by its id, else its barcode, else its stock code.
    public static IReadOnlyList<RemoteCatalogVariant> Matching(string externalId, string? externalBarcode, string? externalSku, IReadOnlyCollection<RemoteCatalogVariant> variants)
    {
        var id = Clean(externalId);
        var barcode = Clean(externalBarcode);
        var sku = Clean(externalSku);
        List<RemoteCatalogVariant> matches = id is null ? [] : variants.Where(variant => Same(variant.ExternalVariantId, id)).ToList();
        // Trendyol can list more than one barcode under one variantId (live 9 Dec 2026, one of them on sale, the barcodes
        // spread over pages): a listing under the link's id with another barcode is not the link's and says nothing of it.
        if (barcode is not null && matches.Count > 0)
            return matches.Where(variant => Clean(variant.Barcode) is not { } code || string.Equals(code, barcode, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0)
            matches = variants.Where(variant => Clean(variant.Barcode) is { } code && (Same(code, barcode) || Same(code, id))).ToList();
        if (matches.Count == 0)
            matches = variants.Where(variant => Clean(variant.Sku) is { } code && (Same(code, sku) || Same(code, id))).ToList();
        return matches;
    }

    // A link an import writes takes the sale state its page named. The page's sale states are recorded (MarkVariantLinksSeen)
    // before the import makes its links, so a first import after a reset left every new link unknown until the next
    // catalog read (live 14 Nov 2026: 3,162 n11, 3,137 Hepsiburada, 3,103 Pazarama links made 09:05-09:11, none with a
    // sale state). Unknown stays unknown.
    public static void ApplyToNewLink(MarketplaceVariantLink link, string? state, string? reason, DateTimeOffset now)
    {
        link.SaleState = state;
        link.SaleStateReason = state == ListingSaleState.OffSale ? reason : null;
        link.SaleStateReadAt = state is null ? null : now;
    }

    private static string? Clean(string? code) =>
        string.IsNullOrWhiteSpace(code) || MarketplaceVariantLinkHealth.IsListingPlaceholder(code) ? null : code.Trim();

    private static bool Same(string? left, string? right) =>
        left is not null && right is not null && string.Equals(left.Trim(), right, StringComparison.Ordinal);
}
