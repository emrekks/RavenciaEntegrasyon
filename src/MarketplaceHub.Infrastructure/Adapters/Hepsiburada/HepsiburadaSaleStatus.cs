using System.Net;
using MarketplaceHub.Application;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Adapters.Hepsiburada;

// Opens or closes Hepsiburada listings for sale (SaleStatusContracts): POST listings/merchantid/{merchantId}/sku/{HepsiburadaSku}/
// deactivate or /activate, one listing a call (offline hepsiburada-api-son.md "Listing Satışa Açma/Kapatma" and the OpenAPI
// operations deactivateListing / activateListing, ~5889: path merchantId (uuid) and sku, header User-Agent, answer 200 "Success"
// without a body). The answer is the result: each listing's line rides in the operation id (SaleStatusAnswers), and what Hepsiburada
// lists afterwards (isSalable, deactivationReasons ByMerchant) is read apart. Hepsiburada opens no listing whose stock or price is 0
// ("Stok ve fiyat bilgisi 0 olan listingler bu endpoint üzerinden satışa açılamaz"). The calls take their tokens from the listing
// bucket (100 a minute, HepsiburadaRateLimitHandler).
internal sealed class HepsiburadaSaleStatus(HepsiburadaHttpClient client, HepsiburadaAuthenticationHandler authentication, IConfiguration configuration, TimeProvider timeProvider)
{
    internal const string PayloadInvalidCode = "HEPSIBURADA_SALE_STATUS_PAYLOAD_INVALID";
    internal const string WritesDisabledCode = "HEPSIBURADA_EXTERNAL_WRITES_DISABLED";
    private static readonly SaleStatusPlatform Platform = SaleStatusPlatforms.Of(PlatformCodes.Hepsiburada)!;

    public async Task<AdapterResult<RemoteOperationRef>> SendAsync(AdapterContext context, string payloadJson, CancellationToken cancellationToken)
    {
        if (SaleStatusPlatforms.ReadRequest(Platform, payloadJson) is not { } changes) return Invalid();
        var account = await authentication.LoadAsync(context.TenantId, context.ConnectionId, cancellationToken);
        if (account is null)
            return AdapterResult<RemoteOperationRef>.Failure(new(AdapterErrorClass.Authentication, "HEPSIBURADA_CREDENTIAL_INVALID", "Hepsiburada bağlantı bilgileri bulunamadı.", (int)HttpStatusCode.Unauthorized, null, null));
        // The listing service's writes: the same store-scoped evidence as its price and stock upload.
        if (!await authentication.HasVerifiedWriteEvidenceAsync(account.Connection, cancellationToken, MarketplaceCapabilities.PriceWrite, MarketplaceCapabilities.InventoryWrite)) return Closed();
        return await SendAsync(account, context, changes, cancellationToken);
    }

    // The calls, once the request was read and the store's evidence is there; the write switches are asked here, right before them.
    internal async Task<AdapterResult<RemoteOperationRef>> SendAsync(HepsiburadaRequestContext account, AdapterContext context, IReadOnlyList<(string Code, bool Close)> changes,
        CancellationToken cancellationToken)
    {
        if (!ExternalWriteGate.AllowsRuntimeWrite(account.Connection, context, ExternalWriteGate.GlobalWritesEnabled(configuration))) return Closed();
        var lines = new List<RemoteOperationLine>();
        RateLimitMetadata? rate = null;
        foreach (var (code, close) in changes)
        {
            using var empty = new ByteArrayContent([]);
            var result = await client.SendAsync(account, account.ListingBaseAddress, HttpMethod.Post, Path(account, code, close), empty, cancellationToken);
            result.Value?.Dispose();
            rate = result.RateLimit ?? rate;
            // The answer has no body ("Success"); a 2xx that is not JSON is the same yes.
            if (result.IsSuccess || result.Error is { Code: "HEPSIBURADA_JSON_INVALID", HttpStatus: >= 200 and < 300 })
            {
                lines.Add(new(code, true, code, null, false, close ? "DEACTIVATED" : "ACTIVATED"));
                continue;
            }
            var error = Explained(result.Error!, close);
            // Nothing was done yet: the call's own error is the answer (a refused sign-in stops the job, a quota waits).
            if (lines.Count == 0) return AdapterResult<RemoteOperationRef>.Failure(error, result.RateLimit);
            lines.Add(Line(code, error));
        }
        return AdapterResult<RemoteOperationRef>.Success(new(SaleStatusAnswers.Of(lines), "SALE_STATUS", timeProvider.GetUtcNow()), rate);
    }

    internal static string Path(HepsiburadaRequestContext account, string code, bool close) =>
        $"listings/merchantid/{Uri.EscapeDataString(account.Connection.ExternalStoreId)}/sku/{Uri.EscapeDataString(code)}/{(close ? "deactivate" : "activate")}";

    // A refusal of the listing (4xx) in the owner's words; a quota answer, a timeout or a 5xx stays as it came (unclear).
    internal static AdapterError Explained(AdapterError error, bool close) => error.Class switch
    {
        AdapterErrorClass.NotFound => error with { SafeMessage = $"Hepsiburada bu SKU ile bir listing bulamadı (HTTP {error.HttpStatus}); SKU eşleşmesini Platformdan Ürün Çek ile yenileyin." },
        AdapterErrorClass.Validation or AdapterErrorClass.BusinessConflict => error with
        {
            SafeMessage = close
                ? $"Hepsiburada listingi satışa kapatmayı kabul etmedi (HTTP {error.HttpStatus})."
                : $"Hepsiburada listingi satışa açmayı kabul etmedi (HTTP {error.HttpStatus}); stoğu ya da fiyatı 0 olan listing açılamaz."
        },
        _ => error
    };

    // One listing's line after an earlier one went through: a refusal is the listing's answer, anything else leaves it unclear.
    internal static RemoteOperationLine Line(string code, AdapterError error) =>
        new(code, false, null, error.Code, error.Class is not (AdapterErrorClass.Validation or AdapterErrorClass.BusinessConflict or AdapterErrorClass.NotFound), error.SafeMessage);

    private static AdapterResult<RemoteOperationRef> Invalid() => AdapterResult<RemoteOperationRef>.Failure(new(AdapterErrorClass.Validation, PayloadInvalidCode,
        "Satışa açma/kapatma isteği hazırlanamadı: Hepsiburada SKU listesi okunamadı (1-100 SKU); istek gönderilmedi.", (int)HttpStatusCode.UnprocessableEntity, null, null));

    private static AdapterResult<RemoteOperationRef> Closed() => AdapterResult<RemoteOperationRef>.Failure(new(AdapterErrorClass.Validation, WritesDisabledCode,
        "Hepsiburada bağlantısında dış yazma kapalı ya da fiyat ve stok yazma izni doğrulanmadı; satışa açma/kapatma isteği gönderilmedi.", (int)HttpStatusCode.Forbidden, null, null));
}
