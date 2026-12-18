using System.Net;
using System.Text.Json.Nodes;
using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Adapters.N11;

// Opens or closes n11 SKUs for sale (SaleStatusContracts) with the product update task, carrying nothing but each SKU's status:
// POST ms/product/tasks/product-update {"payload":{"integrator":…,"skus":[{"stockCode":…,"status":"Suspended"}]}}. "Active" puts
// the product on sale, "Suspended" takes it off sale ("ürünü satıştan çekmek için Suspended yazılır"); every other field is optional
// and a field left out is not changed; at most 1,000 SKUs a task (developer.n11.com "Ürün Bilgisi Güncelleme", read 18 Dec 2026).
// n11 answers with a task id (IN_QUEUE); each SKU's SUCCESS/FAIL is read from the task details, as for any product update, and
// what n11 lists afterwards (status Suspended) is read apart.
public static class N11SaleStatus
{
    public const string PayloadInvalidCode = "N11_SALE_STATUS_PAYLOAD_INVALID";
    public const string Active = "Active";
    public const string Suspended = "Suspended";
    private static readonly SaleStatusPlatform Platform = SaleStatusPlatforms.Of(PlatformCodes.N11)!;

    // The product update the panel's request asks for (the integrator name is added at the send), or null when it cannot be read.
    public static ProductUpdatePublication? Update(string payloadJson)
    {
        if (SaleStatusPlatforms.ReadRequest(Platform, payloadJson) is not { } changes) return null;
        var skus = new JsonArray([.. changes.Select(change => (JsonNode)new JsonObject { ["stockCode"] = change.Code, ["status"] = change.Close ? Suspended : Active })]);
        var body = new JsonObject { ["payload"] = new JsonObject { ["skus"] = skus } }.ToJsonString();
        return new(Guid.Empty, "APPROVED", "", "{}", body, """{"items":[]}""", """{"items":[]}""");
    }

    public static AdapterResult<RemoteOperationRef> Invalid() => AdapterResult<RemoteOperationRef>.Failure(new(AdapterErrorClass.Validation, PayloadInvalidCode,
        "Satışa açma/kapatma isteği hazırlanamadı: N11 stok kodu listesi okunamadı (1-100 stok kodu); istek gönderilmedi.", (int)HttpStatusCode.UnprocessableEntity, null, null));
}
