using System.Net;
using System.Text.Json;
using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Adapters.Trendyol;

// "Satışa Aç / Satışa Kapat" on Trendyol is its archive (owner, 17 Dec 2026): PUT product/sellers/{id}/products/archive-state with
// {"items":[{"barcode":"…","archived":true}]}, archived true closes, false opens; at most 1,000 items a request, a barcode of at most
// 40 characters; the answer is a batchRequestId whose result (getBatchRequestResult) names each barcode SUCCESS or FAILED with its
// failureReasons. Source: offline trendyol-api-son.md "Ürün Arşivleme (archiveProducts)" and its sample answer. An archived product
// is hidden on Trendyol and not deleted; the approved v2 list carries "archived" per variant and filters archived ones with
// status=archived (the status filter takes archived, blacklisted, locked, onSale, notOnSale: "Ürün Filtreleme - Onaylı Ürün v2",
// offline trendyol-api-son.md ~10139-10360; the archived=true parameter belonged to the v1 filterProducts).
internal static class TrendyolArchiveState
{
    internal const int MaxItems = 1000;
    internal const int MaxBarcodeLength = SaleStatusPlatforms.TrendyolMaxBarcodeLength;
    internal const string PayloadInvalidCode = "TRENDYOL_SALE_STATUS_PAYLOAD_INVALID";

    // Null when the request is one Trendyol's archive takes: 1-1,000 items, each exactly a barcode and the archived flag. Anything
    // else is refused here and never sent.
    internal static Task<AdapterResult<RemoteOperationRef>>? Refusal(string payloadJson) =>
        Valid(payloadJson) ? null : Task.FromResult(AdapterResult<RemoteOperationRef>.Failure(new(AdapterErrorClass.Validation, PayloadInvalidCode,
            "Trendyol satışa açma/kapatma isteği hazırlanamadı (1-1.000 barkod, her biri en çok 40 karakter); istek gönderilmedi.", (int)HttpStatusCode.UnprocessableEntity, null, null)));

    internal static bool Valid(string payloadJson)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("items", out var items)
                || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() is < 1 or > MaxItems) return false;
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || item.EnumerateObject().Count() != 2) return false;
                if (!item.TryGetProperty("barcode", out var barcode) || barcode.ValueKind != JsonValueKind.String
                    || barcode.GetString()!.Trim() is not { Length: > 0 and <= MaxBarcodeLength }) return false;
                if (!item.TryGetProperty("archived", out var archived) || archived.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
            }
            return true;
        }
        catch (JsonException) { return false; }
    }

    // A sale-status read's own filters on the approved v2 list: archived products only (ProductReadFilter.ArchivedOnly), and several
    // barcodes in one read (ProductReadFilter.Barcodes, the "barcodes" parameter repeated, as the OpenAPI array query parameter of the
    // same family is sent; at most 50). Never on the list of products awaiting approval.
    internal static IEnumerable<string> Query(ProductReadFilter filter, bool pendingApproval) => pendingApproval ? [] :
        [.. filter.ArchivedOnly ? ["status=archived"] : Array.Empty<string>(), .. (filter.Barcodes ?? []).Take(SaleStatusPlatforms.TrendyolReadBatch).Select(code => "barcodes=" + Uri.EscapeDataString(code.Trim()))];
}
