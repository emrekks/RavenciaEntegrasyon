using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Infrastructure.Adapters.Http;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Adapters.PttAvm;

// "PttAVM REST okuma denemesi" (owner, 6 Dec 2026): can the documented REST read `POST /api/v1/products/get-by-barcodes`
// (offline doc pttavm-api-son.md, "Barkod Kontrol Bulk", ~lines 344-479) answer per-combination stock with the credential
// the connection holds? That answer (variantListesi[].variantBarkod + miktar + fiyat) is what an hourly PttAVM stock and
// price check needs and what the SOAP reads lack (StokKontrolListesi / GetProductsWithVariants name variants by value only).
//
// The doc documents no token or login call: REST authenticates with the headers Api-Key + access-token (+ X-Correlation-Id),
// whose values the seller panel issues per integrator (Hesap Yönetimi > Entegrasyon Bilgileri, doc "API Key Entegrasyonu"
// ~line 2889); the same note says the old user name / password access keeps working during the transition. The connection
// stores only the SOAP API user name and password, so the probe tries, in this order and stopping at the first answer that
// got past authentication:
//   A1 the documented headers with the stored pair (Api-Key = user name, access-token = password) on integration-api;
//   A2 HTTP Basic with the same pair on integration-api (PttAVM's other REST service, the cargo collection, uses Basic);
//   A3 the documented headers on integrator-core-api.prod.pttavm.com, the host of the doc's own get-by-barcodes curl (~line 2972).
// One request each, the body {"barcodes":[model, variant]}: at most three POST reads, no write endpoint, nothing written to
// the catalogue, offers, the connection, its status or its errors. Each request takes a token from the shared PttAVM read
// bucket (30/min, PttAvmRateLimitHandler) and has a 20 s request timeout inside a 60 s budget for the whole probe. No
// header, credential or token is ever logged or returned; stock and price of the two sample barcodes are.
public sealed class PttAvmRestReadProbe(
    IHttpClientFactory clients,
    PttAvmAuthenticationHandler authentication,
    AppDbContext db,
    TimeProvider timeProvider,
    ILogger<PttAvmRestReadProbe> logger)
{
    internal const string ClientName = "PttAvmRestProbe";
    internal const string Operation = "RestGetByBarcodes";
    internal const string ProbePath = "/api/v1/products/get-by-barcodes";
    // Shorter in the tests only.
    internal TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(20);
    internal TimeSpan ProbeBudget { get; init; } = TimeSpan.FromSeconds(60);
    internal static readonly MarketplaceTransport Transport = new(ClientName, "PTTAVM_REST", "PttAVM REST", PttAvmRateLimitHandler.QuotaAcquiredKey);

    public const string OkWithVariants = "OK_WITH_VARIANTS";
    public const string OkWithoutVariants = "OK_WITHOUT_VARIANTS";
    public const string NotFound = "NOT_FOUND";
    public const string AuthRefused = "AUTH_REFUSED";
    public const string TimedOut = "TIMEOUT";
    public const string Other = "OTHER";
    public const string NotRun = "NOT_RUN";

    internal enum AuthShape { DocumentedHeaders, Basic }

    internal sealed record Attempt(string Label, Uri Host, AuthShape Auth, string Description);

    internal static readonly IReadOnlyList<Attempt> Attempts =
    [
        new("A1", new Uri("https://integration-api.pttavm.com"), AuthShape.DocumentedHeaders, "Belgelenen başlıklar: Api-Key = API kullanıcı adı, access-token = API şifresi"),
        new("A2", new Uri("https://integration-api.pttavm.com"), AuthShape.Basic, "HTTP Basic: API kullanıcı adı ve şifresi"),
        new("A3", new Uri("https://integrator-core-api.prod.pttavm.com"), AuthShape.DocumentedHeaders, "Belgelenen başlıklar, belge ekindeki integrator-core-api adresi")
    ];

    public async Task<PttAvmRestProbeResult> RunAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        var startedAt = timeProvider.GetUtcNow();
        var load = await authentication.LoadAsync(tenantId, connectionId, cancellationToken);
        if (load.Account is null)
            return Logged(connectionId, NotRunResult(startedAt, load.LegacyApiKeyPayload
                ? "Bağlantıda eski API Key / Access Token kaydı var; kullanıcı adı ve şifre kayıtlı değil. Deneme yapılmadı."
                : "Bağlantının şifreli API kullanıcı adı ve şifresi okunamadı. Deneme yapılmadı."));
        var (model, variant) = await SamplesAsync(tenantId, connectionId, cancellationToken);
        if (model is null || variant is null)
            return Logged(connectionId, NotRunResult(startedAt, "Bu bağlantıda en az iki varyantı PttAVM'e bağlı bir model bulunamadı; örnek barkod seçilemedi. Deneme yapılmadı."));
        return Logged(connectionId, await RunAsync(load.Account, model, variant, cancellationToken));
    }

    // Deterministic samples from the panel's links on this connection (read only): the first model code (product link
    // ExternalCode, ordinal order) whose product has at least two variant links here, and that product's first variant
    // barcode (variant link ExternalBarcode, else its stock code), also in ordinal order.
    internal async Task<(string? Model, string? Variant)> SamplesAsync(Guid tenantId, Guid connectionId, CancellationToken cancellationToken)
    {
        var variantLinks = db.MarketplaceVariantLinks.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId)
            .Join(db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId), link => link.VariantId, variant => variant.Id,
                (link, variant) => new { variant.ProductId, link.ExternalBarcode, link.ExternalSku });
        var model = await db.MarketplaceProductLinks.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ExternalCode != null && x.ExternalCode != "")
            .Select(x => new { x.ProductId, Code = x.ExternalCode!, Variants = variantLinks.Count(v => v.ProductId == x.ProductId) })
            .Where(x => x.Variants >= 2)
            .OrderBy(x => x.Code)
            .FirstOrDefaultAsync(cancellationToken);
        if (model is null) return (null, null);
        var codes = await variantLinks.Where(x => x.ProductId == model.ProductId)
            .Select(x => x.ExternalBarcode != null && x.ExternalBarcode != "" ? x.ExternalBarcode : x.ExternalSku)
            .ToListAsync(cancellationToken);
        var variant = codes.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!.Trim())
            .Where(x => !string.Equals(x, model.Code.Trim(), StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .FirstOrDefault();
        return (model.Code.Trim(), variant);
    }

    internal async Task<PttAvmRestProbeResult> RunAsync(PttAvmRequestContext account, string model, string variant, CancellationToken cancellationToken)
    {
        var startedAt = timeProvider.GetUtcNow();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(ProbeBudget);
        var attempts = new List<PttAvmRestProbeAttempt>();
        IReadOnlyList<PttAvmRestProbeSample> samples = [];
        foreach (var shape in Attempts)
        {
            if (budget.IsCancellationRequested)
            {
                attempts.Add(new(shape.Label, shape.Description, "POST", shape.Host.Host, ProbePath, null, TimedOut, 0, 0, [], "Denemenin toplam süresi doldu; istek gönderilmedi."));
                continue;
            }
            var (attempt, read) = await SendAsync(account, shape, model, variant, budget.Token, cancellationToken);
            attempts.Add(attempt);
            if (read.Count > 0 && samples.Count == 0) samples = read;
            // An answer that got past authentication settles the question; the other shapes are not tried.
            if (attempt.Outcome is OkWithVariants or OkWithoutVariants or NotFound) break;
        }
        var verdict = Verdict(attempts);
        return new(verdict, Summary(verdict, attempts, samples, model, variant), model, variant, attempts, samples, startedAt);
    }

    private async Task<(PttAvmRestProbeAttempt Attempt, IReadOnlyList<PttAvmRestProbeSample> Samples)> SendAsync(
        PttAvmRequestContext account, Attempt shape, string model, string variant, CancellationToken budget, CancellationToken caller)
    {
        using var request = BuildRequest(account, shape, model, variant);
        var watch = Stopwatch.StartNew();
        MarketplaceExchange exchange;
        try { exchange = await Transport.SendAsync(clients, request, RequestTimeout, budget); }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        {
            return (new(shape.Label, shape.Description, "POST", shape.Host.Host, ProbePath, null, TimedOut, 0, watch.ElapsedMilliseconds, [], "Denemenin toplam süresi doldu."), []);
        }
        using (exchange)
        {
            var elapsed = watch.ElapsedMilliseconds;
            if (exchange.Error is { } error)
            {
                var outcome = error.Code == "PTTAVM_REST_TIMEOUT" ? TimedOut : Other;
                var note = error.Code switch
                {
                    "PTTAVM_REST_TIMEOUT" => $"{RequestTimeout.TotalSeconds:0} sn içinde yanıt gelmedi.",
                    "PTTAVM_REST_LOCAL_QUOTA_WAIT" => "PttAVM okuma kotası dolu olduğu için istek gönderilmedi.",
                    _ => $"Bağlantı kurulamadı ({Clip(exchange.Exception?.InnerException?.Message ?? exchange.Exception?.Message, account)})."
                };
                return (new(shape.Label, shape.Description, "POST", shape.Host.Host, ProbePath, null, outcome, 0, elapsed, [], note), []);
            }
            var response = exchange.Response!;
            var classified = Classify(response.StatusCode, exchange.Body, response.Content.Headers.ContentType?.MediaType, model, variant, account);
            return (new(shape.Label, shape.Description, "POST", shape.Host.Host, ProbePath, (int)response.StatusCode, classified.Outcome,
                Encoding.UTF8.GetByteCount(exchange.Body), elapsed, classified.Fields, classified.Note), classified.Samples);
        }
    }

    internal static HttpRequestMessage BuildRequest(PttAvmRequestContext account, Attempt shape, string model, string variant)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(shape.Host, ProbePath))
        {
            Content = new StringContent(JsonSerializer.Serialize(new { barcodes = new[] { model, variant } }), Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("X-Correlation-Id", Guid.NewGuid().ToString("D"));
        if (shape.Auth == AuthShape.Basic)
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{account.Username}:{account.Password}")));
        else
        {
            request.Headers.TryAddWithoutValidation("Api-Key", account.Username);
            request.Headers.TryAddWithoutValidation("access-token", account.Password);
        }
        request.Options.Set(PttAvmRateLimitHandler.AccountKeyOption, PttAvmRateLimitHandler.AccountKey(account.Username));
        request.Options.Set(PttAvmRateLimitHandler.OperationKey, Operation);
        return request;
    }

    internal sealed record Classification(string Outcome, IReadOnlyList<string> Fields, IReadOnlyList<PttAvmRestProbeSample> Samples, string? Note);

    // 401/403 refused; 404 not found; a 2xx JSON answer with product rows is OK with or without per-variant codes and stock,
    // an empty list NOT_FOUND; anything else OTHER, with the answer's field names and its message (credentials masked).
    internal static Classification Classify(HttpStatusCode status, string body, string? contentType, string model, string variant, PttAvmRequestContext? account = null)
    {
        JsonDocument? document = null;
        try { document = string.IsNullOrWhiteSpace(body) ? null : JsonDocument.Parse(body); }
        catch (JsonException) { }
        using (document)
        {
            var root = document?.RootElement;
            var message = root is { } r ? Message(r, account) : null;
            if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                return new(AuthRefused, root is { } a ? TopFields(a) : [], [], message ?? NonJsonNote(body, contentType));
            if (status == HttpStatusCode.NotFound)
                return new(NotFound, root is { } n ? TopFields(n) : [], [], message ?? NonJsonNote(body, contentType));
            if ((int)status is < 200 or > 299)
                return new(Other, root is { } o ? TopFields(o) : [], [], message ?? NonJsonNote(body, contentType));
            if (root is not { } json)
                return new(Other, [], [], NonJsonNote(body, contentType) ?? "Boş yanıt.");
            if (Items(json) is not { } items)
                return new(Other, TopFields(json), [], message ?? "Yanıtta ürün listesi yok.");
            if (items.Count == 0) return new(NotFound, TopFields(json), [], message ?? "Ürün listesi boş: örnek barkodlar bulunamadı.");

            var fields = ItemFields(items);
            var withVariants = items.Any(item => VariantList(item).Any(v => Text(v, "variantBarkod") is not null && Number(v, "miktar") is not null));
            IReadOnlyList<PttAvmRestProbeSample> samples = [Sample("MODEL", model, items), Sample("VARIANT", variant, items)];
            return new(withVariants ? OkWithVariants : OkWithoutVariants, fields, samples, null);
        }
    }

    private static List<JsonElement>? Items(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array) return root.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object).ToList();
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (Property(root, "barkod") is not null || Property(root, "urunId") is not null) return [root];
        foreach (var name in new[] { "data", "items", "result", "products", "value", "content" })
            if (Property(root, name) is { } nested && Items(nested) is { } found) return found;
        return null;
    }

    private static PttAvmRestProbeSample Sample(string kind, string barcode, List<JsonElement> items)
    {
        foreach (var item in items)
        {
            var variants = VariantList(item).ToList();
            var matchedVariant = variants.FirstOrDefault(v => Same(Text(v, "variantBarkod"), barcode));
            var own = Same(Text(item, "barkod"), barcode) || Same(Text(item, "urunKodu"), barcode);
            if (!own && matchedVariant.ValueKind == JsonValueKind.Undefined) continue;
            return new(kind, barcode, true, own ? "PRODUCT" : "VARIANT", Text(item, "barkod"),
                Number(item, "miktar"), Number(item, "kdVli"), Number(item, "kdVsiz"), Bool(item, "aktif"),
                variants.Count,
                variants.Count(v => Text(v, "variantBarkod") is not null && Number(v, "miktar") is not null),
                variants.Count(v => Number(v, "fiyat") is not null),
                matchedVariant.ValueKind == JsonValueKind.Undefined ? null : Number(matchedVariant, "miktar"),
                matchedVariant.ValueKind == JsonValueKind.Undefined ? null : Number(matchedVariant, "fiyat"));
        }
        return new(kind, barcode, false, null, null, null, null, null, null, 0, 0, 0, null, null);
    }

    private static IEnumerable<JsonElement> VariantList(JsonElement item) =>
        Property(item, "variantListesi") is { ValueKind: JsonValueKind.Array } list ? list.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object) : [];

    // The non-null fields of the first row, then those of its first variant as variantListesi[].name.
    private static IReadOnlyList<string> ItemFields(List<JsonElement> items)
    {
        var first = items[0];
        var fields = first.EnumerateObject().Where(x => x.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)).Select(x => x.Name).Take(50).ToList();
        if (items.SelectMany(VariantList).FirstOrDefault() is { ValueKind: JsonValueKind.Object } variant)
            fields.AddRange(variant.EnumerateObject().Where(x => x.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)).Select(x => $"variantListesi[].{x.Name}").Take(20));
        return fields;
    }

    private static IReadOnlyList<string> TopFields(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object ? root.EnumerateObject().Select(x => x.Name).Take(20).ToList() : [root.ValueKind.ToString()];

    private static string? Message(JsonElement root, PttAvmRequestContext? account)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        foreach (var name in new[] { "message", "error", "errorMessage", "title", "detail", "errorCode" })
            if (Text(root, name) is { } text) return Clip(text, account);
        return null;
    }

    private static string? NonJsonNote(string body, string? contentType) =>
        string.IsNullOrWhiteSpace(body) ? null : $"JSON olmayan yanıt ({contentType ?? "içerik tipi yok"}).";

    // At most 160 characters, with the stored user name and password masked should an answer echo them.
    internal static string? Clip(string? text, PttAvmRequestContext? account)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var value = text.Trim();
        if (account is not null)
        {
            if (account.Password.Length > 0) value = value.Replace(account.Password, "***", StringComparison.Ordinal);
            if (account.Username.Length > 0) value = value.Replace(account.Username, "***", StringComparison.OrdinalIgnoreCase);
        }
        return value.Length <= 160 ? value : value[..160] + "…";
    }

    private static JsonElement? Property(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        foreach (var property in element.EnumerateObject())
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) return property.Value;
        return null;
    }

    private static string? Text(JsonElement element, string name) => Property(element, name) switch
    {
        { ValueKind: JsonValueKind.String } value when !string.IsNullOrWhiteSpace(value.GetString()) => value.GetString()!.Trim(),
        { ValueKind: JsonValueKind.Number } value => value.GetRawText(),
        _ => null
    };

    private static decimal? Number(JsonElement element, string name) => Property(element, name) switch
    {
        { ValueKind: JsonValueKind.Number } value when value.TryGetDecimal(out var number) => number,
        { ValueKind: JsonValueKind.String } value when decimal.TryParse(value.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var number) => number,
        _ => null
    };

    private static bool? Bool(JsonElement element, string name) => Property(element, name) switch
    {
        { ValueKind: JsonValueKind.True } => true,
        { ValueKind: JsonValueKind.False } => false,
        _ => null
    };

    private static bool Same(string? left, string right) => left is not null && string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);

    private static readonly string[] Ranking = [OkWithVariants, OkWithoutVariants, NotFound, AuthRefused, TimedOut, Other];

    internal static string Verdict(IReadOnlyList<PttAvmRestProbeAttempt> attempts) =>
        attempts.Count == 0 ? NotRun : Ranking.First(outcome => outcome == Other || attempts.Any(x => x.Outcome == outcome));

    internal static string Summary(string verdict, IReadOnlyList<PttAvmRestProbeAttempt> attempts, IReadOnlyList<PttAvmRestProbeSample> samples, string model, string variant)
    {
        var winner = attempts.FirstOrDefault(x => x.Outcome == verdict)?.Label;
        var sample = samples.FirstOrDefault(x => x is { Kind: "VARIANT", Found: true, VariantQuantity: not null });
        var example = sample is null ? ""
            : $" Örnek: {sample.Barcode} stok {sample.VariantQuantity!.Value.ToString(CultureInfo.InvariantCulture)}{(sample.VariantPrice is { } price ? $", fiyat farkı/fiyat {price.ToString(CultureInfo.InvariantCulture)}" : "")}.";
        return verdict switch
        {
            OkWithVariants => $"PttAVM REST okuması çalıştı ({winner}): get-by-barcodes, {model} için varyant barkodu ve stok döndürdü.{example} Varyant bazında saatlik stok ve fiyat kontrolü bu uçla yapılabilir.",
            OkWithoutVariants => $"PttAVM REST yanıt verdi ({winner}) ama varyant barkodu ile stok birlikte gelmedi. Saatlik varyant kontrolü bu yanıtla yapılamaz.",
            NotFound => $"PttAVM REST kimliği kabul etti ({winner}) ama örnek barkodlar ({model}, {variant}) bulunamadı. Saatlik kontrol için bu sonuç yeterli kanıt değil.",
            AuthRefused =>
                $"PttAVM REST, kayıtlı API kullanıcı adı ve şifresini {attempts.Count(x => x.Outcome == AuthRefused)} denemede de reddetti. REST okuması için satıcı panelinin Entegrasyon Bilgileri ekranında entegratöre verilen Api-Key ve token gerekir; saatlik kontrol bu bilgilerle mümkün değil.",
            TimedOut => "PttAVM REST zaman sınırı içinde yanıt vermedi; sonuç belirsiz. Daha sonra yeniden deneyin.",
            _ => "PttAVM REST beklenmeyen bir yanıt verdi; ayrıntı denemelerde. Saatlik kontrol için kanıt yok."
        };
    }

    private static PttAvmRestProbeResult NotRunResult(DateTimeOffset startedAt, string summary) => new(NotRun, summary, null, null, [], [], startedAt);

    private PttAvmRestProbeResult Logged(Guid connectionId, PttAvmRestProbeResult result)
    {
        // Never the request's headers: attempts carry path, status, outcome, size and field names; samples stock and price.
        logger.LogInformation("PTTAVM_REST_PROBE ConnectionId: {ConnectionId}, Verdict: {Verdict}, Model: {Model}, Variant: {Variant}, Attempts: {Attempts}, Samples: {Samples}",
            connectionId, result.Verdict, result.ModelBarcode, result.VariantBarcode, JsonSerializer.Serialize(result.Attempts), JsonSerializer.Serialize(result.Samples));
        return result;
    }
}

// One request of the probe. Description names the header shape in words, never a header value.
public sealed record PttAvmRestProbeAttempt(string Label, string Description, string Method, string Host, string Path, int? HttpStatus, string Outcome, int ResponseBytes, long ElapsedMs, IReadOnlyList<string> Fields, string? Note);

// What the first answer that listed products said about one sample barcode. MatchedAs: PRODUCT (a row's barkod) or VARIANT
// (a variantListesi[].variantBarkod). VariantsWithCodeAndStock / VariantsWithPrice count the matched row's variant entries.
public sealed record PttAvmRestProbeSample(string Kind, string Barcode, bool Found, string? MatchedAs, string? RowBarcode, decimal? Quantity, decimal? PriceWithVat, decimal? PriceWithoutVat, bool? Active,
    int VariantCount, int VariantsWithCodeAndStock, int VariantsWithPrice, decimal? VariantQuantity, decimal? VariantPrice);

public sealed record PttAvmRestProbeResult(string Verdict, string Summary, string? ModelBarcode, string? VariantBarcode,
    IReadOnlyList<PttAvmRestProbeAttempt> Attempts, IReadOnlyList<PttAvmRestProbeSample> Samples, DateTimeOffset StartedAt)
{
    // The audit log line (512 characters at most): verdict, samples and each attempt's label, status, outcome and size.
    public string AuditReason()
    {
        var attempts = string.Join("; ", Attempts.Select(x => $"{x.Label} {x.Host}{x.Path} {(x.HttpStatus?.ToString(CultureInfo.InvariantCulture) ?? "-")} {x.Outcome} {x.ResponseBytes}B"));
        var samples = string.Join("; ", Samples.Select(x => x.Found
            ? $"{x.Kind} {x.Barcode}: miktar {Show(x.Quantity)} kdvli {Show(x.PriceWithVat)} varyant {x.VariantsWithCodeAndStock}/{x.VariantCount} vmiktar {Show(x.VariantQuantity)} vfiyat {Show(x.VariantPrice)}"
            : $"{x.Kind} {x.Barcode}: yok"));
        var line = $"{Verdict} | model {ModelBarcode ?? "-"} varyant {VariantBarcode ?? "-"} | {attempts}" + (samples.Length > 0 ? $" | {samples}" : Attempts.Count == 0 ? $" | {Summary}" : "");
        return line.Length <= 512 ? line : line[..511] + "…";
    }

    private static string Show(decimal? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "-";
}
