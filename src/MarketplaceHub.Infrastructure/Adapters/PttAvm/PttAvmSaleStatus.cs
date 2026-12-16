using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Adapters.PttAvm;

// Opens or closes one product for sale on PTT AVM (AktifYap). The service WSDL (?singleWsdl, read 16 Dec 2026):
// AktifYap(req: AktifUrunRequest {Aktif: boolean, UrunId: int}) answers AktifYapResult: ApiResult {ErrorCode, ErrorMessage,
// Success}, both types in the ePttAVMService namespace. A PTT AVM product carries a whole model family, so every colour
// card under it opens or closes together. The answer is immediate (no tracking id); what PTT AVM then lists is read apart
// (StokKontrolListesi "Aktif"). One product per call; the request takes its token from the product-write bucket.
internal sealed class PttAvmSaleStatus(PttAvmHttpClient client, PttAvmAuthenticationHandler authentication, TimeProvider timeProvider)
{
    internal const string Operation = "AktifYap";

    // {"items":[{"productId":"2000755920","archived":false}]}: archived closes the product for sale, not archived opens it.
    public async Task<AdapterResult<RemoteOperationRef>> SendAsync(AdapterContext context, string payloadJson, CancellationToken cancellationToken)
    {
        if (PttAvmSaleStatusRules.Read(payloadJson) is not { } change)
            return AdapterResult<RemoteOperationRef>.Failure(new(AdapterErrorClass.Validation, PttAvmSaleStatusRules.PayloadInvalidCode,
                "Satışa açma/kapatma isteği hazırlanamadı: PttAVM ürün numarası okunamadı; istek gönderilmedi.", (int)HttpStatusCode.UnprocessableEntity, null, null));
        var load = await authentication.LoadAsync(context.TenantId, context.ConnectionId, cancellationToken);
        return load.Account is null ? PttAvmHttpClient.CredentialFailure<RemoteOperationRef>(load) : await SendAsync(load.Account, change, cancellationToken);
    }

    internal async Task<AdapterResult<RemoteOperationRef>> SendAsync(PttAvmRequestContext account, PttAvmSaleStatusRules.Change change, CancellationToken cancellationToken)
    {
        if (client.WriteBlocked<RemoteOperationRef>(account, "satışa açma/kapatma") is { } blocked) return blocked;
        var result = await client.SendSoapAsync(account, Operation, [new("req", PttAvmSaleStatusRules.RequestXml(change), Raw: true)], cancellationToken);
        if (!result.IsSuccess) return AdapterResult<RemoteOperationRef>.Failure(result.Error!, result.RateLimit);
        return PttAvmSaleStatusRules.Refusal(result.Value!) is { } refusal
            ? AdapterResult<RemoteOperationRef>.Failure(refusal, refusal.RetryAfter is null ? result.RateLimit : new RateLimitMetadata(null, null, refusal.RetryAfter))
            : AdapterResult<RemoteOperationRef>.Success(new(PttAvmSaleStatusRules.OperationId(change), "SALE_STATUS", timeProvider.GetUtcNow()), result.RateLimit);
    }
}

public static class PttAvmSaleStatusRules
{
    public const string PayloadInvalidCode = "PTTAVM_SALE_STATUS_PAYLOAD_INVALID";
    public const string RejectedCode = "PTTAVM_SALE_STATUS_REJECTED";
    public const string UnclearCode = "PTTAVM_SALE_STATUS_UNCLEAR";
    private const string OperationPrefix = "aktif:";

    public sealed record Change(int ProductId, bool Active);

    // UrunId is an xs:int: a text that is not a positive whole number within it names no product.
    public static int? ProductId(string? externalId) =>
        int.TryParse(externalId?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;

    public static string Payload(string productId, bool close) =>
        new JsonObject { ["items"] = new JsonArray(new JsonObject { ["productId"] = productId, ["archived"] = close }) }.ToJsonString();

    // Null unless the payload holds exactly one readable product.
    public static Change? Read(string payloadJson)
    {
        try
        {
            if (JsonNode.Parse(payloadJson) is not JsonObject root || root["items"] is not JsonArray { Count: 1 } items || items[0] is not JsonObject item
                || item["productId"] is not JsonValue id || !id.TryGetValue<string>(out var text) || ProductId(text) is not { } productId
                || item["archived"] is not JsonValue flag || !flag.TryGetValue<bool>(out var close)) return null;
            return new(productId, !close);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException) { return null; }
    }

    // The members of req in the data-contract (alphabetical) order: Aktif, UrunId.
    internal static string RequestXml(Change change) =>
        Member("Aktif", change.Active ? "true" : "false") + Member("UrunId", change.ProductId.ToString(CultureInfo.InvariantCulture));

    private static string Member(string name, string value) => $"""<ept:{name} xmlns:ept="{PttAvmHttpClient.ContractNamespace}">{value}</ept:{name}>""";

    // Null when PTT AVM accepted the request. Only a readable Success=false with PTT AVM's own words is a refusal: an answer
    // without Success, or one that says false while its text says the work was done (SaveInvoince answers that way on
    // success) or names no cause ("Bilinmeyen bir hata oluştu"), leaves the outcome unknown and is never sent again by itself.
    internal static AdapterError? Refusal(XElement result)
    {
        var success = PttAvmHttpClient.ContractValue(result, "Success");
        if (string.Equals(success, "true", StringComparison.OrdinalIgnoreCase)) return null;
        var message = PttAvmHttpClient.ContractValue(result, "ErrorMessage");
        if (PttAvmProductPayloadRules.IsRepeatRequestRefusal(message)) return PttAvmProductPayloadRules.RepeatRequestError((int)HttpStatusCode.TooManyRequests);
        var refused = string.Equals(success, "false", StringComparison.OrdinalIgnoreCase)
            && !(message is not null && (PttAvmHttpClient.IsUnexplainedFault(message) || PttAvmOrderMapper.Fold(message).Contains("gerceklestiril", StringComparison.Ordinal)));
        var said = message ?? PttAvmHttpClient.ContractValue(result, "ErrorCode");
        return refused
            ? new(AdapterErrorClass.Validation, RejectedCode, $"PttAVM satışa açma/kapatma isteğini kabul etmedi: {said ?? "gerekçe verilmedi"}.", (int)HttpStatusCode.UnprocessableEntity, null, null)
            : new(AdapterErrorClass.ContractViolation, UnclearCode, $"PttAVM satışa açma/kapatma isteğine anlaşılmayan bir cevap verdi ({said ?? "boş cevap"}); sonuç belirsiz.", (int)HttpStatusCode.BadGateway, null, null);
    }

    // The accepted call carries its own result: the product it opened or closed ("aktif:2000755920:1").
    internal static string OperationId(Change change) => string.Create(CultureInfo.InvariantCulture, $"{OperationPrefix}{change.ProductId}:{(change.Active ? 1 : 0)}");

    internal static RemoteOperationStatus? Operation(string operationId)
    {
        if (!operationId.StartsWith(OperationPrefix, StringComparison.Ordinal)) return null;
        var parts = operationId[OperationPrefix.Length..].Split(':');
        return parts.Length == 2 && ProductId(parts[0]) is not null
            ? new(operationId, "COMPLETED", [new(parts[0], true, parts[0], null, false)])
            : null;
    }
}
