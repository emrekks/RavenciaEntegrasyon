using System.Text.Json;
using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Adapters.Hepsiburada;

// What the line items of a Hepsiburada order detail say together (moved from HepsiburadaJsonMapper, 23 Dec 2026): the ones that
// could not be read, and the cargo barcode the lines of one package share.
internal static class HepsiburadaOrderDetailLines
{
    private static string? Text(JsonElement element, params string[] names) => RemoteFields.TextIgnoringCase(element, names);

    // The detail's line items that could not be read (TryMapLine); a cancelled one is named as such, it is no longer sold.
    internal static IReadOnlyList<RemoteUnreadableLine> UnreadableLines(IEnumerable<JsonElement> lineItems) =>
        lineItems
            .Where(item => !HepsiburadaJsonMapper.TryMapLine(item, out _, out _, missingStatus: null))
            .Select(item => new RemoteUnreadableLine(
                Text(item, "id", "Id", "lineItemId", "LineItemId", "orderLineId", "OrderLineId")?.Trim(),
                Text(item, "packageNumber", "PackageNumber")?.Trim(),
                Text(item, "status", "Status", "lineStatus", "LineStatus")?.Contains("cancel", StringComparison.OrdinalIgnoreCase) == true))
            .ToArray();

    // The cargo barcode the order detail's lines of one package carry: a line's "barcode" is its package's cargo barcode
    // and its own product barcode is "productBarcode" (live 4890000001: 62700000000002 and 0000RYP003T13). Taken only
    // when every line names a product barcode that differs from it and all lines agree; otherwise unknown.
    internal static string? LineCargoBarcode(IReadOnlyList<JsonElement> lines)
    {
        string? found = null;
        foreach (var line in lines)
        {
            var barcode = Text(line, "barcode", "Barcode")?.Trim();
            var productBarcode = Text(line, "productBarcode", "ProductBarcode")?.Trim();
            if (string.IsNullOrEmpty(barcode) || string.IsNullOrEmpty(productBarcode) || string.Equals(barcode, productBarcode, StringComparison.Ordinal)) return null;
            if (found is not null && !string.Equals(found, barcode, StringComparison.Ordinal)) return null;
            found = barcode;
        }
        return found;
    }
}
