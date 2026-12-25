using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Adapters.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MarketplaceHub.Infrastructure.Adapters.Pazarama;

// Pazarama REST adapter (isortagimapi.pazarama.com). Every call carries an OAuth2
// client-credentials token from isortagimgiris.pazarama.com; every answer is wrapped in
// {data, success, messageCode, message, userMessage}. The flows follow the phases in
// docs/PAZARAMA-ENTEGRASYON-PLANI.md; phase 1 is the connection test and read-only probe.
public sealed partial class PazaramaHttpClient(
    IHttpClientFactory clients,
    PazaramaAuthenticationHandler authentication,
    PazaramaTokenCache tokens,
    IOptions<PazaramaOptions> options,
    TimeProvider timeProvider,
    ILogger<PazaramaHttpClient> logger,
    IConfiguration configuration)
    : IConnectionPort
{
    internal const string ClientName = "Pazarama";
    private const string DocumentationHost = "https://isortagim.pazarama.com/auth/integration/";
    internal const string ApprovedProducts = "product/products/approved";
    internal const string Brands = "brand/getBrands";
    internal const string Orders = "order/getOrdersForApi";
    // Pazarama works in Turkey time; order dates are sent as plain dates.
    private readonly PazaramaOptions settings = options.Value;

    // Every Pazarama write goes through this gate: the server-wide switch, the connection switch,
    // a production connection that was verified or activated. Callers above check the same switches
    // when they queue work; this keeps a write from leaving even when a caller forgets.
    internal AdapterResult<T>? WriteBlocked<T>(PazaramaRequestContext account, string what)
    {
        var connection = account.Connection;
        var allowed = ExternalWriteGate.AllowsProductionWrite(connection, ExternalWriteGate.GlobalWritesEnabled(configuration));
        return allowed
            ? null
            : Failure<T>(AdapterErrorClass.Validation, "PAZARAMA_EXTERNAL_WRITES_DISABLED", $"Pazarama bağlantısında dış yazma kapalı; {what} gönderilmedi.", HttpStatusCode.Forbidden);
    }

    internal static bool ConnectionWritesEnabled(string settingsJson) => ExternalWriteGate.ConnectionWritesEnabled(settingsJson);

    public async Task<AdapterResult<ConnectionIdentity>> TestAsync(AdapterContext context, CancellationToken cancellationToken)
    {
        var account = await authentication.LoadAsync(context.TenantId, context.ConnectionId, cancellationToken);
        return account is null ? CredentialMissing<ConnectionIdentity>() : await TestAsync(account, cancellationToken);
    }

    // The approved product list answers with the seller's own products, so a valid token
    // and a usable seller account are proven by one page of size 1.
    internal async Task<AdapterResult<ConnectionIdentity>> TestAsync(PazaramaRequestContext account, CancellationToken cancellationToken)
    {
        var result = await SendAsync(account, HttpMethod.Get, $"{ApprovedProducts}?Size=1", cancellationToken);
        if (!result.IsSuccess) return AdapterResult<ConnectionIdentity>.Failure(result.Error!, result.RateLimit);
        using var document = result.Value!;
        if (!Data(document.RootElement, out _))
            return Failure<ConnectionIdentity>(AdapterErrorClass.ContractViolation, "PAZARAMA_CONNECTION_CONTRACT_INVALID", "Pazarama ürün listesi yanıtı beklenen yapıda değil.", HttpStatusCode.BadGateway);
        var connection = account.Connection;
        return AdapterResult<ConnectionIdentity>.Success(
            new("PAZARAMA", connection.Environment, connection.ExternalStoreId, connection.ApiVersion, connection.ExternalStoreId),
            result.RateLimit);
    }

    public async Task<AdapterResult<IReadOnlyList<CapabilityEvidence>>> DiscoverCapabilitiesAsync(AdapterContext context, CancellationToken cancellationToken)
    {
        var account = await authentication.LoadAsync(context.TenantId, context.ConnectionId, cancellationToken);
        return account is null ? CredentialMissing<IReadOnlyList<CapabilityEvidence>>() : await DiscoverCapabilitiesAsync(account, cancellationToken);
    }

    // Read-only probe: the product page of the connection test, one page of the last day's
    // orders and one brand. Write capabilities stay UNKNOWN until a controlled first write on
    // the live store records their evidence.
    internal async Task<AdapterResult<IReadOnlyList<CapabilityEvidence>>> DiscoverCapabilitiesAsync(PazaramaRequestContext account, CancellationToken cancellationToken)
    {
        var connection = await TestAsync(account, cancellationToken);
        if (!connection.IsSuccess) return AdapterResult<IReadOnlyList<CapabilityEvidence>>.Failure(connection.Error!, connection.RateLimit);
        var identity = connection.Value!;
        var now = timeProvider.GetUtcNow();

        var orders = await SendAsync(account, HttpMethod.Post, Orders, cancellationToken, Json(OrderProbeBody(now)));
        var ordersReadable = orders.IsSuccess && Data(orders.Value!.RootElement, out _);
        orders.Value?.Dispose();
        var refunds = await SendAsync(account, HttpMethod.Post, Refunds, cancellationToken, Json(RefundBody(now.AddDays(-1), now, 1, 1)));
        var refundsReadable = refunds.IsSuccess && Data(refunds.Value!.RootElement, out _);
        refunds.Value?.Dispose();
        var questions = await SendAsync(account, HttpMethod.Post, QuestionSearch, cancellationToken, Json(PazaramaQuestionMapper.SearchBody(new QuestionPollRequest("PRODUCT", "WAITING_FOR_ANSWER", null, null, 1, 1), 0)));
        var questionsReadable = questions.IsSuccess && Data(questions.Value!.RootElement, out _);
        questions.Value?.Dispose();
        var brands = await SendAsync(account, HttpMethod.Get, $"{Brands}?Page=1&Size=1", cancellationToken);
        var referencesReadable = brands.IsSuccess && Data(brands.Value!.RootElement, out _);
        brands.Value?.Dispose();

        IReadOnlyList<CapabilityEvidence> evidence =
        [
            new(MarketplaceCapabilities.ConnectionTest, "SUPPORTED", identity.ApiVersion, identity.Environment, identity.ExternalStoreId,
                DocumentationHost + "token-alma", "rest", null, null, "Pazarama token alındı ve onaylı ürün listesi salt okunur yanıt verdi.", null,
                now),
            new(MarketplaceCapabilities.ProductRead, "SUPPORTED", identity.ApiVersion, identity.Environment, identity.ExternalStoreId,
                DocumentationHost + "onayli-onaysiz-urun-listeleme", "rest", null, null, "Onaylı ürünler salt okunur listelendi.", null, now),
            new(MarketplaceCapabilities.OrderRead, ordersReadable ? "SUPPORTED" : "UNKNOWN", identity.ApiVersion, identity.Environment, identity.ExternalStoreId, DocumentationHost + "siparisler", "rest", null, null,
                ordersReadable ? "Son günün siparişleri salt okunur listelendi." : $"Sipariş listeleme denemesi tamamlanamadı ({orders.Error?.Code ?? "PAZARAMA_CONTRACT_INVALID"}); yetenek UNKNOWN bırakıldı.", null, now),
            new(MarketplaceCapabilities.ReturnRead, refundsReadable ? "SUPPORTED" : "UNKNOWN", identity.ApiVersion, identity.Environment, identity.ExternalStoreId, DocumentationHost + "iadeler", "rest", null, null,
                refundsReadable ? "Son günün iade talepleri salt okunur listelendi." : $"İade listeleme denemesi tamamlanamadı ({refunds.Error?.Code ?? "PAZARAMA_CONTRACT_INVALID"}); yetenek UNKNOWN bırakıldı.", null, now),
            new(MarketplaceCapabilities.QuestionRead, questionsReadable ? "SUPPORTED" : "UNKNOWN", identity.ApiVersion, identity.Environment, identity.ExternalStoreId, DocumentationHost + "saticiya-sorulan-urun-soru-ve-cevap", "rest", null, null,
                questionsReadable ? "Cevap bekleyen müşteri soruları salt okunur listelendi." : $"Soru listeleme denemesi tamamlanamadı ({questions.Error?.Code ?? "PAZARAMA_CONTRACT_INVALID"}); yetenek UNKNOWN bırakıldı.", null, now),
            new(MarketplaceCapabilities.ReferenceRead, referencesReadable ? "SUPPORTED" : "UNKNOWN", identity.ApiVersion, identity.Environment, identity.ExternalStoreId, DocumentationHost + "brand-marka", "rest", null, null,
                referencesReadable ? "Marka listesi salt okunur okundu." : $"Marka listesi okunamadı ({brands.Error?.Code ?? "PAZARAMA_CONTRACT_INVALID"}); yetenek UNKNOWN bırakıldı.", null, now)
        ];
        return AdapterResult<IReadOnlyList<CapabilityEvidence>>.Success(evidence, connection.RateLimit ?? orders.RateLimit);
    }

    // Pazarama returns orders before endDate (that day is excluded), so the probe asks for
    // yesterday through tomorrow in Turkey time.
    internal static object OrderProbeBody(DateTimeOffset now)
    {
        var today = now.ToOffset(TurkeyTime.Offset).Date;
        return new { pageSize = 1, pageNumber = 1, startDate = Day(today.AddDays(-1)), endDate = Day(today.AddDays(1)) };
    }

    internal static string Day(DateTime value) => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private async Task<AdapterResult<JsonDocument>> SendAsync(PazaramaRequestContext account, HttpMethod method, string path, CancellationToken cancellationToken, HttpContent? content = null, TimeSpan? timeoutOverride = null)
    {
        var body = content is null ? null : await content.ReadAsStringAsync(cancellationToken);
        var mediaType = content?.Headers.ContentType?.MediaType;
        for (var attempt = 0; ; attempt++)
        {
            var token = await tokens.GetAsync(account.CredentialId, ct => IssueTokenAsync(account, ct), cancellationToken);
            if (!token.IsSuccess) return AdapterResult<JsonDocument>.Failure(token.Error!);

            using var request = new HttpRequestMessage(method, new Uri(settings.BaseAddress, path));
            if (body is not null) request.Content = new StringContent(body, Encoding.UTF8, mediaType ?? "application/json");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Options.Set(PazaramaRateLimitHandler.AccountKeyOption, PazaramaRateLimitHandler.SellerKey(account.ClientId));
            // The request timeout starts when the quota token is taken; the wait for it has its own, longer cap.
            var requestTimeout = timeoutOverride ?? (settings.Timeout > TimeSpan.Zero && settings.Timeout < TimeSpan.FromMinutes(2) ? settings.Timeout : TimeSpan.FromSeconds(30));
            using var exchange = await Transport.SendAsync(clients, request, requestTimeout, cancellationToken);
            if (exchange.Error is { } transportError)
            {
                if (exchange.Exception is { } exception) logger.LogWarning(exception, "Pazarama API isteği başarısız. ConnectionId: {ConnectionId}", account.Connection.Id);
                return AdapterResult<JsonDocument>.Failure(transportError);
            }
            var response = exchange.Response!;
            var text = exchange.Body;
            var retryAfter = RetryAfterHeader.Delay(response.Headers.RetryAfter, timeProvider.GetUtcNow());
            var rate = retryAfter is null ? null : new RateLimitMetadata(null, null, retryAfter);
            // A token revoked by "Yeni API Key Üret" in the seller panel is answered with 401; one
            // fresh token is tried before the credentials count as rejected.
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                tokens.Forget(account.CredentialId);
                continue;
            }
            if (!response.IsSuccessStatusCode)
            {
                var error = LocalCircuitResponse.Refusal(response, "PAZARAMA", "Pazarama") ?? Error(response.StatusCode, text, retryAfter, PazaramaErrorAdvice.IsProductRequest(path));
                // The answer's outline (field names or "JSON değil", its type and size, never its values) tells a gateway
                // or address block (an HTML page) from an API refusal when Pazarama sends no readable message.
                logger.LogWarning("Pazarama API isteği reddedildi. ConnectionId: {ConnectionId}, Path: {Path}, Status: {Status}, Code: {Code}, Message: {Message}, Body: {BodyShape} ({ContentType}, {BodyLength} bayt)",
                    account.Connection.Id, request.RequestUri!.AbsolutePath, (int)response.StatusCode, error.Code, error.SafeMessage, ShapeOf(text),
                    response.Content.Headers.ContentType?.MediaType ?? "içerik tipi yok", text.Length);
                return AdapterResult<JsonDocument>.Failure(error, rate);
            }
            JsonDocument document;
            try { document = JsonDocument.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text); }
            catch (JsonException)
            {
                return AdapterResult<JsonDocument>.Failure(new(AdapterErrorClass.ContractViolation, "PAZARAMA_JSON_INVALID", "Pazarama geçerli JSON yanıtı vermedi.", (int)response.StatusCode, null, null), rate);
            }
            if (EnvelopeError(document.RootElement, PazaramaErrorAdvice.IsProductRequest(path)) is { } refused)
            {
                document.Dispose();
                // "Listelenecek veri bulunamadı" is Pazarama's empty list (the brand list's end page): not a warning.
                logger.Log(RefusalLogLevel(refused),
                    "Pazarama isteği reddetti. ConnectionId: {ConnectionId}, Path: {Path}, Code: {Code}, Message: {Message}", account.Connection.Id,
                    request.RequestUri!.AbsolutePath, refused.Code, refused.SafeMessage);
                return AdapterResult<JsonDocument>.Failure(refused, rate);
            }
            return AdapterResult<JsonDocument>.Success(document, rate);
        }
    }

    // The Pazarama send step (MarketplaceTransport: quota-aware timeout with the same five-minute quota cap the inline
    // copy had, transport errors PAZARAMA_*).
    internal static readonly MarketplaceTransport Transport = new(ClientName, "PAZARAMA", "Pazarama", PazaramaRateLimitHandler.QuotaAcquiredKey);

    // A passing answer of the token service is asked again twice, a few seconds apart, inside the single token flight
    // (17 Nov 2026 from 22:27Z: an empty 200 and 504s for every token request, right after the order service answered
    // "İşleminiz şu anda gerçekleştirilemiyor"); then the job goes back to the queue (Remote5xx is a Retry).
    internal static readonly TimeSpan[] DefaultTokenRetryDelays = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5)];
    internal IReadOnlyList<TimeSpan> TokenRetryDelays { get; init; } = DefaultTokenRetryDelays;

    private Task<PazaramaToken> IssueTokenAsync(PazaramaRequestContext account, CancellationToken cancellationToken) =>
        IssueWithRetriesAsync(attempt => IssueTokenOnceAsync(account, attempt, cancellationToken), delay => Task.Delay(delay, timeProvider, cancellationToken), TokenRetryDelays);

    internal static async Task<PazaramaToken> IssueWithRetriesAsync(Func<int, Task<PazaramaToken>> once, Func<TimeSpan, Task> wait, IReadOnlyList<TimeSpan> delays)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await once(attempt + 1);
            if (token.IsSuccess || attempt >= delays.Count || !IsRetriedTokenFailure(token.Error)) return token;
            await wait(delays[attempt]);
        }
    }

    // Asked again at once: a 5xx or an empty answer, and a connection that failed. A timeout already waited its full
    // time and a quota or gateway refusal names its own wait, so they go straight back to the job.
    internal static bool IsRetriedTokenFailure(AdapterError? error) =>
        error is not null && (error.Class == AdapterErrorClass.Remote5xx || error.Class == AdapterErrorClass.TransientNetwork && error.Code != "PAZARAMA_TIMEOUT");

    // OAuth2 client credentials: Basic clientId:clientSecret, form grant_type and scope.
    private async Task<PazaramaToken> IssueTokenOnceAsync(PazaramaRequestContext account, int attempt, CancellationToken cancellationToken)
    {
        if (N11CredentialFormat.Normalize(account.ClientId) is null || N11CredentialFormat.Normalize(account.ClientSecret) is null)
            return new(null, TimeSpan.Zero,
                new(AdapterErrorClass.Authentication, "PAZARAMA_CREDENTIAL_FORMAT_INVALID",
                    "Kayıtlı Pazarama Client Id veya Client Secret değerinde geçersiz karakter var. Değerleri Pazarama satıcı panelindeki Hesabım → Entegrasyon Bilgileri ekranından yeniden kopyalayıp kaydedin.",
                    422, null, null));
        using var request = new HttpRequestMessage(HttpMethod.Post, settings.TokenAddress)
        {
            Content = new FormUrlEncodedContent([new("grant_type", "client_credentials"), new("scope", settings.Scope)])
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{account.ClientId}:{account.ClientSecret}")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(settings.Timeout > TimeSpan.Zero && settings.Timeout < TimeSpan.FromMinutes(2) ? settings.Timeout : TimeSpan.FromSeconds(30));
            // The token call waits for no quota token, so a cancellation the caller did not ask for is a timeout.
            CallerCancellation.Mark(request, cancellationToken);
            using var response = await clients.CreateBoundedClient(ClientName).SendAsync(request, timeout.Token);
            var text = await response.Content.ReadBoundedStringAsync(timeout.Token);
            var token = TokenResponse(response.StatusCode, text);
            // The answer's outline (field names, the OAuth error code, its type and size; never a value that could be a
            // token) tells an empty answer from an unknown envelope or a refusal.
            if (!token.IsSuccess)
                logger.LogWarning("Pazarama token alınamadı. ConnectionId: {ConnectionId}, Attempt: {Attempt}, Status: {Status}, Code: {Code}, OAuthError: {OAuthError}, Message: {Message}, Body: {BodyShape} ({ContentType}, {BodyLength} bayt)",
                    account.Connection.Id, attempt, (int)response.StatusCode, token.Error?.Code, OAuthError(text) ?? "yok", token.Error?.SafeMessage,
                        ShapeOf(text), response.Content.Headers.ContentType?.MediaType ?? "içerik tipi yok", Encoding.UTF8.GetByteCount(text));
            return token;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Pazarama token isteği zaman aşımına uğradı. ConnectionId: {ConnectionId}, Attempt: {Attempt}", account.Connection.Id, attempt);
            return new(null, TimeSpan.Zero, new(AdapterErrorClass.TransientNetwork, "PAZARAMA_TIMEOUT", "Pazarama oturum servisi zaman aşımına uğradı.", null, TimeSpan.FromSeconds(15), null));
        }
        catch (HttpRequestException exception)
        {
            logger.LogWarning(exception, "Pazarama token isteği başarısız. ConnectionId: {ConnectionId}, Attempt: {Attempt}", account.Connection.Id, attempt);
            return new(null, TimeSpan.Zero, new(AdapterErrorClass.TransientNetwork, "PAZARAMA_NETWORK_ERROR", "Pazarama oturum servisine bağlanılamadı.", null, TimeSpan.FromSeconds(15), null));
        }
    }

    // The OAuth error code of a refused token request (invalid_client, invalid_scope…): a fixed word, never a secret.
    internal static string? OAuthError(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
            return Member(document.RootElement, "error") is { ValueKind: JsonValueKind.String } code ? code.GetString() is { Length: > 0 and <= 64 } value ? value : null : null;
        }
        catch (JsonException) { return null; }
    }

    // A 2xx with nothing in it: no body, "{}", "[]" or "null". The token service said nothing about the credentials.
    internal static bool IsEmptyAnswer(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return true;
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Null
                || root.ValueKind == JsonValueKind.Object && !root.EnumerateObject().Any()
                || root.ValueKind == JsonValueKind.Array && root.GetArrayLength() == 0;
        }
        catch (JsonException) { return false; }
    }

    // Standard OAuth answers {access_token, expires_in, token_type}; Pazarama's token service wraps
    // its answer in the shared {data, success, userMessage} envelope. Both shapes are read, with the
    // field names matched case-insensitively (accessToken / access_token, expiresIn / expires_in).
    internal static PazaramaToken TokenResponse(HttpStatusCode status, string body)
    {
        string? accessToken = null, error = null, userMessage = null;
        var expiresIn = TimeSpan.FromHours(1);
        var successFalse = false;
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                ReadToken(root, ref accessToken, ref expiresIn);
                if (Member(root, "data") is { ValueKind: JsonValueKind.Object } data) ReadToken(data, ref accessToken, ref expiresIn);
                else if (Member(root, "data") is { ValueKind: JsonValueKind.String } dataText && accessToken is null) accessToken = dataText.GetString();
                error = Member(root, "error") is { ValueKind: JsonValueKind.String } code ? code.GetString() : null;
                successFalse = Member(root, "success") is { ValueKind: JsonValueKind.False };
                userMessage = Text(root, "userMessage") ?? Text(root, "message");
            }
        }
        catch (JsonException) { }
        if ((int)status is >= 200 and < 300 && !string.IsNullOrWhiteSpace(accessToken) && !successFalse) return new(accessToken, expiresIn, null);
        // The token service behind the same gateway: a 403 that is an HTML page never reached it (see Error()).
        if (status == HttpStatusCode.Forbidden && LooksLikeHtml(body))
            return new(null, TimeSpan.Zero,
                new(AdapterErrorClass.RateLimit, "PAZARAMA_GATEWAY_BLOCKED",
                    "Pazarama'nın güvenlik geçidi oturum isteğini engelledi (API yerine HTML sayfa döndü). Geçici olabilir; 15 dakika sonra yeniden denenir. Sürerse Pazarama destekten sunucu adresinin izinli listeye alınmasını isteyin.",
                    (int)status, TimeSpan.FromMinutes(15), null));
        // success:false with Pazarama's "try later" words is its busy answer, as on the order service (SaysTryLater): the
        // service could not answer now, which says nothing about the key.
        if (successFalse && SaysTryLater(userMessage))
            return new(null, TimeSpan.Zero,
                new(AdapterErrorClass.Remote5xx, "PAZARAMA_TOKEN_REMOTE_ERROR",
                    $"Pazarama oturum servisi şu an yanıt veremediğini bildirdi ({userMessage}); işlem yeniden denenecek.", (int)status,
                    TimeSpan.FromSeconds(60), null));
        // A refusal of the key is only an OAuth refusal (invalid_client, unauthorized_client), a 401/403, or success:false
        // whose words say the key is wrong (SaysCredentialsRefused).
        if (error is "invalid_client" or "unauthorized_client" || status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden || successFalse && SaysCredentialsRefused(userMessage))
            return new(null, TimeSpan.Zero, new(AdapterErrorClass.Authentication, "PAZARAMA_CREDENTIALS_REJECTED", userMessage is null
                ? "Pazarama Client Id ve Client Secret çiftini kabul etmedi. Pazarama satıcı panelinde Hesabım → Entegrasyon Bilgileri'ndeki güncel değerleri girin; orada yeni anahtar üretildiyse eskisi geçersiz olur."
                : $"Pazarama Client Id ve Client Secret çiftini kabul etmedi: {userMessage}", (int)status, null, null));
        if (error == "invalid_scope")
            return new(null, TimeSpan.Zero,
                new(AdapterErrorClass.Authentication, "PAZARAMA_SCOPE_DENIED",
                    "Pazarama bu API hesabına entegrasyon (merchantgatewayapi.fullaccess) yetkisi vermiyor. Pazarama destekle API erişimini açtırın.",
                    (int)status, null, null));
        if ((int)status == 429)
            return new(null, TimeSpan.Zero, new(AdapterErrorClass.RateLimit, "PAZARAMA_RATE_LIMITED", "Pazarama oturum servisi istek sınırına ulaştı; biraz sonra yeniden denenecek.", 429, TimeSpan.FromSeconds(60), null));
        // The token service's own server error keeps a token code: OpenOrderReadTally counts a token that could not be had
        // as the connection's failure, unlike one order's 5xx (seen 17 Nov: 504s between the empty answers).
        if ((int)status >= 500)
            return new(null, TimeSpan.Zero, new(AdapterErrorClass.Remote5xx, "PAZARAMA_TOKEN_REMOTE_ERROR", "Pazarama oturum servisi geçici olarak hata veriyor; işlem yeniden denenecek.", (int)status, TimeSpan.FromSeconds(30), null));
        // success:false whose words are neither busy nor a refusal ("Oturum bilgileriniz alınamadı", or no message) does
        // not say the key is wrong: unknown stays unknown. Not a credentials refusal (that would hold the connection and
        // show the key as rejected) but the token contract question (manual review that a later successful read of the
        // same series closes, ScheduledReadSupersession), with Pazarama's words.
        if (successFalse && error is null)
            return new(null, TimeSpan.Zero, new(AdapterErrorClass.ContractViolation, "PAZARAMA_TOKEN_INVALID", userMessage is null
                ? "Pazarama oturum servisi token vermedi ve nedenini söylemedi (success:false, mesaj yok); anahtar reddi sayılmadı."
                : $"Pazarama oturum servisi token vermedi: {userMessage}. Bu mesaj anahtarın yanlış olduğunu söylemiyor; anahtar reddi sayılmadı.", (int)status, null, null));
        // An empty 2xx says nothing about the credentials or the contract: it came with 504s during a Pazarama outage
        // (17 Nov 2026) and is retried like a 5xx. An answer with fields but no token stays a contract question below.
        if ((int)status is >= 200 and < 300 && IsEmptyAnswer(body))
            return new(null, TimeSpan.Zero,
                new(AdapterErrorClass.Remote5xx, "PAZARAMA_TOKEN_REMOTE_ERROR",
                    "Pazarama oturum servisi boş yanıt verdi (token yok); geçici bir Pazarama arızası sayılır, işlem yeniden denenecek.",
                    (int)status, TimeSpan.FromSeconds(60), null));
        // A 2xx that is an HTML page came from a gateway or maintenance page in front of the token service, not from it.
        if ((int)status is >= 200 and < 300 && LooksLikeHtml(body))
            return new(null, TimeSpan.Zero,
                new(AdapterErrorClass.Remote5xx, "PAZARAMA_TOKEN_REMOTE_ERROR",
                    "Pazarama oturum servisi token yerine HTML sayfa döndü; geçici bir Pazarama arızası sayılır, işlem yeniden denenecek.",
                    (int)status, TimeSpan.FromSeconds(60), null));
        // Anything else stays the contract question, a 400 with no body included: a 400 refuses the request as sent (no
        // outage seen on Pazarama looked like it), and with no body it does not say whether the key, the form or the
        // scope was refused, so it is neither retried as a passing error nor taken as a refused key.
        return new(null, TimeSpan.Zero, new(AdapterErrorClass.ContractViolation, "PAZARAMA_TOKEN_INVALID", $"Pazarama oturum servisi beklenen token yanıtını vermedi (yanıt alanları: {ShapeOf(body)}).", (int)status, null, null));
    }

    // A success:false token answer is a refused key only when it plainly says so; in doubt it stays unknown
    // (PAZARAMA_TOKEN_INVALID), because a wrong "refused" holds the connection while a wrong "unknown" only waits for a
    // review. It says so when one clause (text between . , ; : ! ? or a line break) names the key as a phrase (client
    // id, client secret, istemci kimliği, api key, api anahtarı, kimlik bilgi, kullanıcı adı, şifre, parola, secret,
    // credential) and refuses it (geçersiz, hatalı, yanlış, invalid, wrong, incorrect, reddedildi, eşleşmiyor), or the
    // text says "bad credentials", "yetkisiz" or "unauthorized". A text that names a service fault anywhere (servis,
    // service, gateway, unreachable, ulaşılamıyor, zaman aşımı, timeout, in progress, yakında) is never a refused key:
    // "Bad gateway, credential service unreachable", "Kimlik bilgisi doğrulama servisi hatalı yanıt verdi". A lone
    // "client", "istemci" or "anahtar", "Access denied" and "Erişim reddedildi" stay unknown too.
    // Matched in Turkish (İ/ı: "GEÇERSİZ İSTEMCİ KİMLİĞİ", "YETKİSİZ") and invariant lower case ("INVALID CLIENT ID").
    private static readonly string[] CredentialPhrases = ["client id", "client_id", "clientid", "client secret", "client_secret", "clientsecret",
        "istemci kimliği", "istemci kimligi", "istemci id", "istemci anahtarı", "api key", "apikey", "api anahtar", "kimlik bilgi", "credential",
        "kullanıcı adı", "username", "şifre", "parola", "password", "secret"];
    private static readonly string[] RefusalWords = ["geçersiz", "hatalı", "yanlış", "invalid", "wrong", "incorrect", "reddedildi", "eşleşmiyor"];
    private static readonly string[] PlainRefusals = ["bad credentials", "yetkisiz", "unauthorized"];
    private static readonly string[] ServiceFaultWords = ["servis", "service", "gateway", "unreachable", "ulaşılamıyor", "zaman aşımı", "timeout", "in progress", "yakında"];
    private static readonly char[] ClauseBreaks = ['.', ',', ';', ':', '!', '?', '\n', '…'];
    private static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");

    internal static bool SaysCredentialsRefused(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return false;
        string[] forms = [message.ToLower(Turkish), message.ToLowerInvariant()];
        static bool Has(string text, string[] words) => words.Any(word => text.Contains(word, StringComparison.Ordinal));
        if (forms.Any(form => Has(form, ServiceFaultWords))) return false;
        if (forms.Any(form => Has(form, PlainRefusals))) return true;
        return forms.Any(form => form.Split(ClauseBreaks).Any(clause => Has(clause, CredentialPhrases) && Has(clause, RefusalWords)));
    }

    private static void ReadToken(JsonElement element, ref string? accessToken, ref TimeSpan expiresIn)
    {
        foreach (var name in new[] { "access_token", "accessToken", "token", "jwtToken" })
            if (accessToken is null && Member(element, name) is { ValueKind: JsonValueKind.String } value && !string.IsNullOrWhiteSpace(value.GetString())) accessToken = value.GetString();
        foreach (var name in new[] { "expires_in", "expiresIn", "expiresInSeconds" })
            if (Member(element, name) is { ValueKind: JsonValueKind.Number } expires && expires.TryGetInt32(out var seconds) && seconds > 0) expiresIn = TimeSpan.FromSeconds(seconds);
    }

    private static JsonElement? Member(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        foreach (var property in element.EnumerateObject())
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) return property.Value;
        return null;
    }

    // Field names of an unexpected answer (never their values), so the next failure names what
    // Pazarama really sends without leaking a token.
    internal static string ShapeOf(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return document.RootElement.ValueKind.ToString();
            var names = new List<string>();
            foreach (var property in document.RootElement.EnumerateObject())
            {
                names.Add(property.Name);
                if (property.Value.ValueKind == JsonValueKind.Object) names.AddRange(property.Value.EnumerateObject().Select(child => property.Name + "." + child.Name));
            }
            return names.Count == 0 ? "boş" : string.Join(", ", names.Take(20));
        }
        catch (JsonException) { return "JSON değil"; }
    }

    // Field names of an answer that did not have the expected shape (never the values).
    internal static string ShapeOf(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return element.ValueKind.ToString();
        var names = new List<string>();
        foreach (var property in element.EnumerateObject())
        {
            names.Add(property.Name + (property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array ? ":" + property.Value.ValueKind : ""));
            if (property.Value.ValueKind == JsonValueKind.Object) names.AddRange(property.Value.EnumerateObject().Select(child => property.Name + "." + child.Name));
        }
        return names.Count == 0 ? "boş" : string.Join(", ", names.Take(20));
    }

    internal static AdapterError Error(HttpStatusCode status, string body, TimeSpan? retryAfter, bool productRequest = true)
    {
        var remote = RemoteMessage(body);
        // The shared status table (MarketplaceErrorRules.FromStatus), Pazarama's words; its 403 is its own (below).
        return MarketplaceErrorRules.FromStatus("PAZARAMA", "Pazarama", status, body, retryAfter, new(
            CredentialsRejected: "Pazarama erişimi reddetti. Pazarama satıcı panelinde Hesabım → Entegrasyon Bilgileri'ndeki güncel Client Id ve Client Secret değerlerini girin.",
            RateLimited: "Pazarama istek sınırına ulaşıldı; işlem biraz sonra yeniden denenecek.",
            NotFound: remote is null ? "Pazarama istenen kaydı bulamadı." : $"Pazarama kaydı bulamadı: {remote}",
            RemoteTimeout: "Pazarama isteği kendi tarafında zaman aşımına uğrattı; işlem yeniden denenecek.",
            Conflict: remote is null ? "Pazarama isteği kaydın mevcut durumuyla çakıştığı için reddetti." : $"Pazarama isteği reddetti: {PazaramaErrorAdvice.WithAdvice(remote, productRequest)}",
            RemoteError: "Pazarama servisi geçici olarak hata veriyor; işlem yeniden denenecek.",
            RequestRejected: remote is null ? "Pazarama isteği reddetti." : $"Pazarama isteği reddetti: {PazaramaErrorAdvice.WithAdvice(remote, productRequest)}"),
            overrides: forbidden => forbidden == HttpStatusCode.Forbidden ? Forbidden(forbidden, body, remote) : null);
    }

    // Pazarama's own 403, which differs from the shared table (MarketplaceErrorTableTests lists it).
    private static AdapterError Forbidden(HttpStatusCode status, string body, string? remote) =>
        // A 403 that is an HTML page (seen live: 15 KB of text/html, no JSON) never reached Pazarama's API; its
        // security gateway blocked the call, which comes and goes (one call passes, the next is blocked). The job
        // keeps its attempt and the connection waits a quarter hour, as it does for a quota refusal. Pazarama's own
        // wording, and only when the page names no API message.
        remote is null && LooksLikeHtml(body)
            ? new(AdapterErrorClass.RateLimit, "PAZARAMA_GATEWAY_BLOCKED",
                "Pazarama'nın güvenlik geçidi isteği engelledi (API yerine HTML sayfa döndü). Geçici olabilir; okumalar 15 dakika sonra yeniden denenir. Sürerse Pazarama destekten sunucu adresinin izinli listeye alınmasını isteyin.", (int)status, TimeSpan.FromMinutes(15), null)
            // 403 comes with a token Pazarama has just issued: the credentials are valid, Pazarama itself is refusing
            // the account's API access (permission withdrawn or a fault on its side). Its own words are kept, and the
            // connection waits instead of asking again every minute.
            : new(AdapterErrorClass.Authentication, "PAZARAMA_ACCESS_DENIED", remote is null
                ? "Pazarama bu hesabın API erişimini reddetti (403). Client Id ve Client Secret geçerli; erişimi Pazarama destek açar. Okumalar 15 dakika sonra yeniden denenir."
                : $"Pazarama bu hesabın API erişimini reddetti (403): {remote}. Client Id ve Client Secret geçerli; erişimi Pazarama destek açar. Okumalar 15 dakika sonra yeniden denenir.", (int)status, TimeSpan.FromMinutes(15), null);

    // "İşleminiz şu anda gerçekleştirilemiyor. Lütfen daha sonra tekrar deneyiniz." in a success=false envelope is
    // Pazarama saying it is busy, not refusing the request: seen live on order/getOrdersForApi on 28 Oct 23:25 and on
    // 5 and 6 Nov 00:07-00:11 Istanbul time, each read passing on the next run. Retried like a server error (before
    // 6 Nov 2026 it was a refusal, PAZARAMA_REQUEST_REJECTED).
    internal static bool SaysTryLater(string? message) =>
        message is not null && (message.Contains("daha sonra tekrar dene", StringComparison.OrdinalIgnoreCase)
            || message.Contains("şu anda gerçekleştirilemiyor", StringComparison.OrdinalIgnoreCase));

    // The shared test (MarketplaceErrorRules); Pazarama keeps its own wording for the gateway block above.
    internal static bool LooksLikeHtml(string body) => MarketplaceErrorRules.LooksLikeHtml(body);

    // An empty list answered as a refusal (PazaramaReferenceMapper.IsNoDataRefusal) is logged at Debug; any other refusal
    // stays a warning.
    internal static LogLevel RefusalLogLevel(AdapterError refused) =>
        PazaramaReferenceMapper.IsNoDataRefusal(refused) ? LogLevel.Debug : LogLevel.Warning;

    // A 200 answer can still say success=false; userMessage is meant for the seller.
    internal static AdapterError? EnvelopeError(JsonElement root, bool productRequest = true)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("success", out var success) || success.ValueKind != JsonValueKind.False) return null;
        var message = Text(root, "userMessage") ?? Text(root, "message");
        var code = Text(root, "messageCode");
        if (SaysTryLater(message))
            return new(AdapterErrorClass.Remote5xx, "PAZARAMA_REMOTE_BUSY", $"Pazarama şu an işlemi yapamadığını bildirdi ({message}); işlem biraz sonra yeniden denenecek.", null, TimeSpan.FromSeconds(60), null);
        return new(AdapterErrorClass.Validation, "PAZARAMA_REQUEST_REJECTED",
            message is null ? code is null ? "Pazarama isteği reddetti." : $"Pazarama isteği reddetti (kod {code})." : $"Pazarama isteği reddetti: {PazaramaErrorAdvice.WithAdvice(message, productRequest)}",
            null, null, null);
    }

    internal static string? RemoteMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            foreach (var name in new[] { "userMessage", "message", "title", "detail", "error" })
                if (Text(root, name) is { } text) return text;
            if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Object)
            {
                var joined = string.Join(" ", errors.EnumerateObject()
                    .SelectMany(entry => entry.Value.ValueKind == JsonValueKind.Array ? entry.Value.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()) : [])
                    .Where(x => !string.IsNullOrWhiteSpace(x)));
                if (!string.IsNullOrWhiteSpace(joined)) return Trim(joined);
            }
            return null;
        }
        catch (JsonException) { return null; }
    }

    // The useful part of the envelope; Pazarama sends data as an object, an array or a scalar.
    internal static bool Data(JsonElement root, out JsonElement data)
    {
        data = default;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var value) || value.ValueKind is JsonValueKind.Undefined) return false;
        data = value;
        return true;
    }

    internal static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private static string? Text(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.String) return null;
        var text = value.GetString();
        return string.IsNullOrWhiteSpace(text) || text.Trim() == "null" ? null : Trim(text);
    }

    private static string Trim(string value)
    {
        var text = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return text.Length <= 300 ? text : text[..300];
    }

    private static AdapterResult<T> CredentialMissing<T>() =>
        Failure<T>(AdapterErrorClass.Authentication, "PAZARAMA_CREDENTIAL_INVALID", "Pazarama bağlantısı veya şifreli API bilgileri eksik ya da geçersiz.", HttpStatusCode.Unauthorized);

    internal static AdapterResult<T> Failure<T>(AdapterErrorClass @class, string code, string message, HttpStatusCode? status = null) =>
        AdapterResult<T>.Failure(new(@class, code, message, status is null ? null : (int)status, null, null));
}
