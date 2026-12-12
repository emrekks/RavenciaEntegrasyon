using System.Text.Json;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Application;

/// <summary>
/// The narrow allowances needed to complete Hepsiburada's SIT certification on a STAGE
/// connection: a test order from an imported hbSku, a manual price/stock upload of the
/// imported offers, and a product import before PRODUCT_WRITE evidence exists. Every rule
/// is false for any other platform or environment, so a PRODUCTION Hepsiburada connection
/// keeps all of its existing gates. None of these allowances opens a write gate: a STAGE
/// connection sends only while the write switches are on, like a PRODUCTION one.
/// </summary>
public static class HepsiburadaStageCertificationPolicy
{
    private const string InventoryUploadPrefix = "LISTING_INVENTORY:";
    private const string ProductUpdatePrefix = "PRODUCT_UPDATE:";

    public static bool IsStageHepsiburada(PlatformConnection connection) =>
        string.Equals(connection.PlatformCode, PlatformCodes.Hepsiburada, StringComparison.OrdinalIgnoreCase)
        && IntegrationRuntimePolicy.IsStage(connection);

    // The evidence a Hepsiburada product import, update or match decision needs: PRICE_WRITE and
    // INVENTORY_WRITE for this store, environment and API version, which every successful connection
    // check records (the import carries price and stock and goes through the same integrator
    // credentials). A separate PRODUCT_WRITE row is not demanded: no check can produce it without
    // writing, so a live store waited on a button that never cleared it (owner decision, 27 Oct 2026).
    // The external write switches still decide whether anything is sent.
    public static string[] PublicationEvidenceCapabilities(PlatformConnection connection) =>
        new[] { MarketplaceCapabilities.PriceWrite, MarketplaceCapabilities.InventoryWrite };

    // A Hepsiburada catalogue SKU (hbSku) starts with "HB", for example HBV0000KSJL98. Imported
    // links that carry the merchant SKU instead do not, and cannot be ordered or uploaded by hbSku.
    public static bool LooksLikeHepsiburadaSku(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var trimmed = value.Trim();
        return trimmed.Length is > 2 and <= 100
            && trimmed.StartsWith("HB", StringComparison.OrdinalIgnoreCase)
            && !trimmed.Any(char.IsWhiteSpace);
    }

    public static string? FirstHepsiburadaSku(IEnumerable<string?> externalIds) =>
        externalIds.Where(LooksLikeHepsiburadaSku).Select(value => value!.Trim()).FirstOrDefault();

    // A price/stock send started from the panel (manual payload) on a STAGE Hepsiburada connection is
    // the SIT inventory upload: it is built from the imported offers and goes to the adapter as a manual operation
    // instead of an automatic write. It meets the same write gates as a PRODUCTION send (the server's switch, the
    // connection's switch, the write policies): with external writes off nothing is sent (owner decision, 10 Dec 2026).
    public static bool IsStagePriceInventoryUpload(PlatformConnection connection, bool manualPayload) =>
        manualPayload && IsStageHepsiburada(connection);

    // The batch or tracking id a job's payload carries (Trendyol batchRequestId, Hepsiburada trackingId or
    // inventoryUploadId, PTT AVM trackingId, Pazarama batch id),
    // without the internal kind prefix, so it can be read back from the job detail. Null when absent.
    public static string? OperationIdForDisplay(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson)) return null;
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!string.Equals(property.Name, "ExternalOperationId", StringComparison.OrdinalIgnoreCase) || property.Value.ValueKind != JsonValueKind.String) continue;
                var value = property.Value.GetString()?.Trim();
                if (string.IsNullOrEmpty(value)) return null;
                // A split Hepsiburada request ("LISTING_SPLIT:{listing}|{stock}") shows both upload ids.
                if (value.StartsWith("LISTING_SPLIT:", StringComparison.Ordinal))
                    value = string.Join(" + ", value["LISTING_SPLIT:".Length..].Split('|').Select(part => part[(part.IndexOf(':') + 1)..]));
                else if (value.StartsWith(InventoryUploadPrefix, StringComparison.Ordinal)) value = value[InventoryUploadPrefix.Length..];
                else if (value.StartsWith("LISTING_STOCK:", StringComparison.Ordinal)) value = value["LISTING_STOCK:".Length..];
                else if (value.StartsWith(ProductUpdatePrefix, StringComparison.Ordinal)) value = value[ProductUpdatePrefix.Length..];
                // PTT AVM tracking ids ("t:{trackingId}"); Pazarama batches ("b:{batchId}:{count}:{lines}") show their batch
                // id, and its "c:{lines}" marker (no remote batch) shows nothing. Trendyol's batchRequestId is plain.
                else if (value.StartsWith("t:", StringComparison.Ordinal)) value = value[2..];
                else if (value.StartsWith("b:", StringComparison.Ordinal)) value = value[2..].Split(':')[0];
                else if (value.StartsWith("c:", StringComparison.Ordinal)) return null;
                return value.Length == 0 ? null : value;
            }
            return null;
        }
        catch (JsonException) { return null; }
    }
}
