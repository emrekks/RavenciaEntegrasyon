using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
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
    // Handed the answer body of a refused call by the transport (HepsiburadaHttpClient.SendAsync), so a refusal carries Hepsiburada's words.
    internal static readonly HttpRequestOptionsKey<Action<string?>> RefusedBody = new("ravencia.hepsiburada.refused-body");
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
    // Each listing gets its own answer: a refusal or an unclear answer is that listing's line and the calls go on. Only an error of
    // the call itself (a refused sign-in or access, a quota, the panel's own circuit, a closed switch) stops them, as do two unclear
    // answers in a row (Hepsiburada is not answering): the listings not asked yet are then "not sent" (SaleStatusAnswers.NotSentCode),
    // never unclear, and the job asks them again. Nothing answered yet: the stop is the call's own error.
    internal async Task<AdapterResult<RemoteOperationRef>> SendAsync(HepsiburadaRequestContext account, AdapterContext context, IReadOnlyList<(string Code, bool Close)> changes,
        CancellationToken cancellationToken)
    {
        if (!ExternalWriteGate.AllowsRuntimeWrite(account.Connection, context, ExternalWriteGate.GlobalWritesEnabled(configuration))) return Closed();
        var lines = new List<RemoteOperationLine>();
        RateLimitMetadata? rate = null;
        var unclear = 0;
        for (var index = 0; index < changes.Count; index++)
        {
            var (code, close) = changes[index];
            using var empty = new ByteArrayContent([]);
            string? said = null;
            var result = await client.SendAsync(account, account.ListingBaseAddress, HttpMethod.Post, Path(account, code, close), empty, cancellationToken,
                request => request.Options.Set(RefusedBody, body => said = RefusalText(body)));
            result.Value?.Dispose();
            rate = result.RateLimit ?? rate;
            // The answer has no body ("Success"); a 2xx that is not JSON is the same yes.
            if (result.IsSuccess || result.Error is { Code: "HEPSIBURADA_JSON_INVALID", HttpStatus: >= 200 and < 300 })
            {
                lines.Add(new(code, true, code, null, false, close ? "DEACTIVATED" : "ACTIVATED"));
                unclear = 0;
                continue;
            }
            if (StopsCalls(result.Error!))
            {
                if (lines.Count == 0) return AdapterResult<RemoteOperationRef>.Failure(result.Error!, result.RateLimit);
                var wait = result.Error!.Class == AdapterErrorClass.RateLimit ? result.Error.RetryAfter ?? QuotaWait : (TimeSpan?)null;
                lines.AddRange(changes.Skip(index).Select(rest => SaleStatusAnswers.NotSent(rest.Code, result.Error.SafeMessage, wait)));
                break;
            }
            var line = Line(code, Explained(result.Error!, close, said));
            lines.Add(line);
            unclear = line.Retryable ? unclear + 1 : 0;
            if (unclear >= UnclearInARow)
            {
                lines.AddRange(changes.Skip(index + 1).Select(rest => SaleStatusAnswers.NotSent(rest.Code, "Hepsiburada arka arkaya cevap vermedi", UnclearWait)));
                break;
            }
        }
        return AdapterResult<RemoteOperationRef>.Success(new(SaleStatusAnswers.Of(lines), "SALE_STATUS", timeProvider.GetUtcNow()), rate);
    }

    // As SaleStatusJobService.UnclearInARow between units: two unclear answers in a row and the rest is not sent into the dark.
    internal const int UnclearInARow = 2;
    // How long the job waits before it asks the listings a stop left unsent: a quota without its own Retry-After, unclear answers.
    internal static readonly TimeSpan QuotaWait = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan UnclearWait = TimeSpan.FromMinutes(2);

    // An error of the call itself, not of the listing: every next call would meet it too.
    internal static bool StopsCalls(AdapterError error) =>
        error.Class is AdapterErrorClass.Authentication or AdapterErrorClass.RateLimit or AdapterErrorClass.NotSupported
        || error.Code.EndsWith("EXTERNAL_WRITES_DISABLED", StringComparison.Ordinal) || error.Code == "HEPSIBURADA_INTEGRATOR_NAME_INVALID";

    internal static string Path(HepsiburadaRequestContext account, string code, bool close) =>
        $"listings/merchantid/{Uri.EscapeDataString(account.Connection.ExternalStoreId)}/sku/{Uri.EscapeDataString(code)}/{(close ? "deactivate" : "activate")}";

    // A refusal of the listing (4xx) in the owner's words with Hepsiburada's own (its error body is not documented: what it names is
    // shown as it came); a timeout or a 5xx stays as it came (unclear). An opening's refusal names a stock or price of 0 only as a
    // possible reason: the body need not say so.
    internal static AdapterError Explained(AdapterError error, bool close, string? said = null)
    {
        var http = $"HTTP {error.HttpStatus}{(string.IsNullOrWhiteSpace(said) ? "" : $"; Hepsiburada: {said}")}";
        return error.Class switch
        {
            AdapterErrorClass.NotFound => error with { SafeMessage = $"Hepsiburada bu SKU ile bir listing bulamadı ({http}). SKU eşleşmesini Platformdan Ürün Çek ile yenileyin." },
            AdapterErrorClass.Validation or AdapterErrorClass.BusinessConflict => error with
            {
                SafeMessage = close
                    ? $"Hepsiburada listingi satışa kapatmayı kabul etmedi ({http})."
                    : $"Hepsiburada listingi satışa açmayı kabul etmedi ({http}). Neden stoğun ya da fiyatın 0 olması olabilir: Hepsiburada stoğu ya da fiyatı 0 olan listingi açmaz."
            },
            _ => error
        };
    }

    // What Hepsiburada's refused answer says, made safe: in a JSON body its code and message fields (in an "errors" list too), else a
    // short plain text; links, e-mail addresses, phone numbers (spaced, +90) and token-like strings are masked. An HTML page or nothing
    // readable: null.
    internal static string? RefusalText(string? body)
    {
        if (string.IsNullOrWhiteSpace(body) || body.TrimStart().StartsWith('<')) return null;
        string text;
        try
        {
            using var document = JsonDocument.Parse(body);
            var said = new List<string>();
            Collect(document.RootElement, said, 0);
            text = string.Join(" | ", said.Distinct(StringComparer.OrdinalIgnoreCase));
        }
        catch (JsonException) { text = body; }
        text = Masked(Regex.Replace(text, @"\s+", " ").Trim());
        if (text.Length == 0) return null;
        return text.Length <= 200 ? text : $"{text[..199]}…";
    }

    private static readonly string[] SaidFields = ["code", "errorCode", "message", "error", "detail", "description", "title"];

    private static void Collect(JsonElement element, List<string> said, int depth)
    {
        if (depth > 4 || said.Count >= 8) return;
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray()) Collect(item, said, depth + 1);
            return;
        }
        if (element.ValueKind != JsonValueKind.Object) return;
        foreach (var property in element.EnumerateObject())
        {
            if (said.Count >= 8) return;
            if (SaidFields.Contains(property.Name, StringComparer.OrdinalIgnoreCase) && property.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number
                && property.Value.ToString().Trim() is { Length: > 0 } value)
                said.Add($"{property.Name}={value}");
            else if (property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array) Collect(property.Value, said, depth + 1);
        }
    }

    // Links, e-mail addresses, long token-like strings and phone numbers (ten or more digits, spaced, dashed or with +90) masked.
    internal static string Masked(string text)
    {
        text = Regex.Replace(text, @"(https?://|www\.)\S+", "[link]", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"[\w.+-]+@[\w-]+(\.[\w-]+)+", "[e-posta]");
        text = Regex.Replace(text, @"\b[A-Za-z0-9_\-+/=.]{24,}", "[anahtar]");
        return Regex.Replace(text, @"\+?\d[\d\s().-]{8,}\d", match => match.Value.Count(char.IsDigit) >= 10 ? "[telefon]" : match.Value);
    }

    // One listing's line: a refusal (4xx) is the listing's answer, anything else (a 5xx, a timeout) leaves it unclear.
    internal static RemoteOperationLine Line(string code, AdapterError error) =>
        new(code, false, null, error.Code, error.Class is not (AdapterErrorClass.Validation or AdapterErrorClass.BusinessConflict or AdapterErrorClass.NotFound), error.SafeMessage);

    private static AdapterResult<RemoteOperationRef> Invalid() => AdapterResult<RemoteOperationRef>.Failure(new(AdapterErrorClass.Validation, PayloadInvalidCode,
        "Satışa açma/kapatma isteği hazırlanamadı: Hepsiburada SKU listesi okunamadı (1-100 SKU); istek gönderilmedi.", (int)HttpStatusCode.UnprocessableEntity, null, null));

    private static AdapterResult<RemoteOperationRef> Closed() => AdapterResult<RemoteOperationRef>.Failure(new(AdapterErrorClass.Validation, WritesDisabledCode,
        "Hepsiburada bağlantısında dış yazma kapalı ya da fiyat ve stok yazma izni doğrulanmadı; satışa açma/kapatma isteği gönderilmedi.", (int)HttpStatusCode.Forbidden, null, null));
}
