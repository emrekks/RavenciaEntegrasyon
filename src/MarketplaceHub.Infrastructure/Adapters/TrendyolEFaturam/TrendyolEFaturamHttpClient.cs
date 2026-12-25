using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Adapters.Http;
using MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam.Contracts;
using MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam.ErrorMapping;
using MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam.Mapping;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam;

public sealed class TrendyolEFaturamHttpClient(
    IHttpClientFactory clients,
    TrendyolEFaturamAuthenticationHandler authentication,
    IConfiguration configuration,
    Microsoft.Extensions.Options.IOptions<TrendyolEFaturamOptions> options,
    SafeRemoteDocumentDownloader documents,
    TimeProvider timeProvider,
    ILogger<TrendyolEFaturamHttpClient> logger,
    TrendyolEFaturamTokenCache tokens,
    TrendyolEFaturamTaxpayerCache taxpayers) : IInvoiceProviderPort
{
    private const string ConnectionProbeInvoiceUuid = "00000000-0000-0000-0000-000000000000";
    private readonly TrendyolEFaturamOptions _options = options.Value;
    private TimeSpan RequestTimeout => _options.Timeout > TimeSpan.Zero && _options.Timeout <= TimeSpan.FromMinutes(2) ? _options.Timeout : TimeSpan.FromSeconds(30);
    private bool GlobalWritesEnabled => ExternalWriteGate.GlobalWritesEnabled(configuration);

    public async Task<AdapterResult<ConnectionIdentity>> TestConnectionAsync(AdapterContext context, CancellationToken cancellationToken)
    {
        var configured = await authentication.LoadAsync(context.TenantId, context.ConnectionId, cancellationToken);
        if (configured is null) return AdapterResult<ConnectionIdentity>.Failure(TrendyolEFaturamErrorMapper.Configuration());
        // A connection test proves the stored credential, so it always signs in again.
        var access = await AcquireAccess(configured, cancellationToken, reuseCachedToken: false);
        if (!access.IsSuccess) return AdapterResult<ConnectionIdentity>.Failure(access.Error!, access.RateLimit);

        // A successful sign-in only proves that the portal account exists. API_USER access can
        // still be missing, in which case every invoice operation is rejected with 401. Probe a
        // non-existent document through a read-only protected endpoint so the connection is not
        // marked VERIFIED until the freshly issued token is accepted by the invoice API.
        var protectedApiProbe = await SendAuthorized(
            configured,
            access.Value!.AccessToken,
            HttpMethod.Get,
            TrendyolEFaturamEndpoints.EArchiveStatus(ConnectionProbeInvoiceUuid),
            null,
            cancellationToken);
        if (!protectedApiProbe.IsSuccess
            && protectedApiProbe.Error?.HttpStatus is not (404 or 409))
            return AdapterResult<ConnectionIdentity>.Failure(protectedApiProbe.Error!, protectedApiProbe.RateLimit);

        return AdapterResult<ConnectionIdentity>.Success(new(
            "TRENDYOL_EFATURAM",
            configured.Connection.Environment,
            configured.Connection.ExternalStoreId,
            "1.0.0",
            $"company:{access.Value!.CompanyId};user:{access.Value.UserId};model:API_USER"), access.RateLimit);
    }

    public async Task<AdapterResult<InvoiceSubmissionResult>> SubmitAsync(AdapterContext context, InvoiceSubmission submission, CancellationToken cancellationToken)
    {
        var configured = await authentication.LoadAsync(context.TenantId, context.ConnectionId, cancellationToken);
        if (configured is null) return AdapterResult<InvoiceSubmissionResult>.Failure(TrendyolEFaturamErrorMapper.Configuration());
        if (!CanWrite(configured, context)) return AdapterResult<InvoiceSubmissionResult>.Failure(TrendyolEFaturamErrorMapper.Unsupported("E-Faturam dış gönderim izinleri kapalı."));
        var access = await AcquireAccess(configured, cancellationToken);
        if (!access.IsSuccess) return AdapterResult<InvoiceSubmissionResult>.Failure(access.Error!, access.RateLimit);
        string officialPayload;
        // The active integration authenticates the business' own portal account directly.
        // PARTNER is reserved for marketplace customerSignIn/sub-customer sessions; the
        // provider's direct-account E-Archive example uses PORTAL for this sign-in model.
        try
        {
            officialPayload = TrendyolEFaturamCanonicalPayload.Create(
                new(access.Value!.CompanyId, access.Value.UserId, null, "PORTAL"),
                submission.PayloadJson);
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or FormatException)
        {
            return AdapterResult<InvoiceSubmissionResult>.Failure(PayloadRefusal(exception));
        }
        var endpoint = submission.InvoiceType == "EARSIVFATURA" ? TrendyolEFaturamEndpoints.CreateEArchive : TrendyolEFaturamEndpoints.CreateOutgoingInvoice;
        // The invoice gateway does not reliably consume chunked JsonContent bodies and answers
        // with "Failed to read request" before model validation. ByteArrayContent provides an
        // exact Content-Length and the same application/json media type as the official curl
        // example, while preserving the already validated canonical payload byte-for-byte.
        using var payload = new ByteArrayContent(Encoding.UTF8.GetBytes(officialPayload));
        payload.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        var response = await SendAuthorized(configured, access.Value!.AccessToken, HttpMethod.Post, endpoint, payload, cancellationToken);
        if (!response.IsSuccess) return AdapterResult<InvoiceSubmissionResult>.Failure(TrendyolEFaturamErrorMapper.ForSubmission(response.Error!), response.RateLimit);
        try { return AdapterResult<InvoiceSubmissionResult>.Success(TrendyolEFaturamJsonMapper.OutgoingInvoice(response.Value!.Body, response.Value.RemoteRequestId), response.RateLimit); }
        catch (JsonException)
        {
            // A 2xx answer means the provider took the request; one that cannot be read leaves the invoice's existence
            // unknown, never failed. The UUID it does carry comes back with the error so the invoice can be read by it.
            return new(false, TrendyolEFaturamJsonMapper.PartialOutgoingInvoice(response.Value!.Body, response.Value.RemoteRequestId),
                TrendyolEFaturamErrorMapper.UnreadableSubmissionAnswer(response.Value.RemoteRequestId), response.RateLimit);
        }
    }

    public async Task<AdapterResult<InvoiceRemoteStatus>> QueryStatusAsync(AdapterContext context, ExternalInvoiceReference reference, CancellationToken cancellationToken)
    {
        var configured = await authentication.LoadAsync(context.TenantId, context.ConnectionId, cancellationToken);
        if (configured is null) return AdapterResult<InvoiceRemoteStatus>.Failure(TrendyolEFaturamErrorMapper.Configuration());
        var access = await AcquireAccess(configured, cancellationToken);
        if (!access.IsSuccess) return AdapterResult<InvoiceRemoteStatus>.Failure(access.Error!, access.RateLimit);
        var uuid = reference.EttnUuid ?? reference.ExternalReference;
        // Both statuses are documented UUID reads: E-Archive "get-e-archive-status" and outgoing E-Invoice
        // "get-outgoing-e-invoice-status" (developers.trendyolefaturam.com/OpenApi). An E-Invoice is issued only to a
        // buyer the taxpayer lookup found registered (EInvoiceRecipientPolicy); reading one only reports its state.
        var response = await SendAuthorized(configured, access.Value!.AccessToken, HttpMethod.Get, TrendyolEFaturamEndpoints.Status(reference.InvoiceType, uuid), null, cancellationToken);
        // Only the documented earchive-not-found / outgoing-einvoice-not-found problem means "no invoice with this
        // UUID"; a bare 404 (a moved path) stays an ordinary error.
        if (!response.IsSuccess && response.Error is { HttpStatus: 404 } notFound && TrendyolEFaturamProblemDetails.IsInvoiceNotFound(notFound.RemoteRequestId))
            return AdapterResult<InvoiceRemoteStatus>.Failure(new(AdapterErrorClass.NotFound, InvoiceProviderIdentityPolicy.NotFoundAtProviderCode,
                "E-Faturam bu kimlikle bir fatura bulamadı.", 404, null, notFound.RemoteRequestId), response.RateLimit);
        if (!response.IsSuccess) return AdapterResult<InvoiceRemoteStatus>.Failure(response.Error!, response.RateLimit);
        try { return AdapterResult<InvoiceRemoteStatus>.Success(TrendyolEFaturamJsonMapper.InvoiceStatus(response.Value!.Body, reference.ExternalReference, uuid), response.RateLimit); }
        catch (JsonException) { return AdapterResult<InvoiceRemoteStatus>.Failure(TrendyolEFaturamErrorMapper.Contract(), response.RateLimit); }
    }

    public async Task<AdapterResult<RemoteInvoiceDocument>> GetDocumentAsync(AdapterContext context, ExternalInvoiceReference reference, string documentKind, CancellationToken cancellationToken)
    {
        var configured = await authentication.LoadAsync(context.TenantId, context.ConnectionId, cancellationToken);
        if (configured is null) return AdapterResult<RemoteInvoiceDocument>.Failure(TrendyolEFaturamErrorMapper.Configuration());
        if (!string.Equals(documentKind, "PDF", StringComparison.OrdinalIgnoreCase)) return AdapterResult<RemoteInvoiceDocument>.Failure(TrendyolEFaturamErrorMapper.Unsupported("Yalnız PDF belge akışı doğrulandı."));
        var providerType = reference.InvoiceType == "EARSIVFATURA" ? "EARCHIVE" : reference.InvoiceType is "TEMELFATURA" or "TICARIFATURA" ? "EINVOICE" : null;
        if (providerType is null) return AdapterResult<RemoteInvoiceDocument>.Failure(TrendyolEFaturamErrorMapper.Contract());
        var documentUuid = reference.EttnUuid ?? reference.ExternalReference;
        var access = await AcquireAccess(configured, cancellationToken);
        if (!access.IsSuccess) return AdapterResult<RemoteInvoiceDocument>.Failure(access.Error!, access.RateLimit);
        var response = await SendAuthorized(configured, access.Value!.AccessToken, HttpMethod.Post, TrendyolEFaturamEndpoints.PermanentDocumentUrl,
            JsonContent.Create(new { companyId = access.Value.CompanyId, documentUuid, documentType = providerType, fileExtension = "pdf" }), cancellationToken, "text/plain");
        if (!response.IsSuccess) return AdapterResult<RemoteInvoiceDocument>.Failure(response.Error!, response.RateLimit);
        string permanentUrl;
        try { permanentUrl = TrendyolEFaturamJsonMapper.PermanentDocumentUrl(response.Value!.Body); }
        catch (JsonException) { return AdapterResult<RemoteInvoiceDocument>.Failure(TrendyolEFaturamErrorMapper.Contract(), response.RateLimit); }
        try
        {
            var download = await documents.DownloadPdfAsync(permanentUrl, cancellationToken);
            if (download.RemoteStatus is { } status) return AdapterResult<RemoteInvoiceDocument>.Failure(TrendyolEFaturamErrorMapper.FromStatus(status, null, null));
            if (!download.Succeeded && SafeRemoteDocumentDownloader.IsDocumentNotReady(download.ErrorCode))
                return AdapterResult<RemoteInvoiceDocument>.Failure(new(AdapterErrorClass.TransientNetwork, download.ErrorCode!, "E-Faturam belgesi henüz PDF olarak hazır değil; yeniden denenecek.", null, TimeSpan.FromMinutes(2), null));
            if (!download.Succeeded) return AdapterResult<RemoteInvoiceDocument>
                .Failure(new(AdapterErrorClass.ContractViolation, download.ErrorCode ?? "EFATURAM_DOCUMENT_REJECTED",
                    "E-Faturam belge adresi veya PDF içeriği güvenlik doğrulamasını geçemedi.", null, null, null));
            // The URL E-Faturam answered is the permanent one the marketplaces get (MarketplaceInvoiceLinkPolicy); where a
            // redirect led is not kept, it may be a short-lived storage address. The download above verified it.
            return AdapterResult<RemoteInvoiceDocument>.Success(new("PDF", "application/pdf", $"invoice-{documentUuid}.pdf", download.Content!, documentUuid, permanentUrl), response.RateLimit);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return AdapterResult<RemoteInvoiceDocument>
            .Failure(new(AdapterErrorClass.TransientNetwork, "EFATURAM_DOCUMENT_TIMEOUT", "E-Faturam belgesi zaman aşımı nedeniyle indirilemedi.",
                null, TimeSpan.FromSeconds(5), null));
        }
        catch (Exception exception) when (exception is HttpRequestException or SocketException)
        {
            return AdapterResult<RemoteInvoiceDocument>
            .Failure(new(AdapterErrorClass.TransientNetwork, "EFATURAM_DOCUMENT_NETWORK_ERROR", "E-Faturam belgesi indirilemedi.", null,
                TimeSpan.FromSeconds(5), null));
        }
    }

    public async Task<AdapterResult<InvoiceCancellationResult>> CancelAsync(AdapterContext context, InvoiceCancellation command, CancellationToken cancellationToken)
    {
        var configured = await authentication.LoadAsync(context.TenantId, context.ConnectionId, cancellationToken);
        if (configured is null) return AdapterResult<InvoiceCancellationResult>.Failure(TrendyolEFaturamErrorMapper.Configuration());
        if (!CanWrite(configured, context)) return AdapterResult<InvoiceCancellationResult>.Failure(TrendyolEFaturamErrorMapper.Unsupported("E-Faturam dış gönderim izinleri kapalı."));
        var access = await AcquireAccess(configured, cancellationToken);
        if (!access.IsSuccess) return AdapterResult<InvoiceCancellationResult>.Failure(access.Error!, access.RateLimit);
        var uuid = command.EttnUuid ?? command.ExternalReference;
        var response = await SendAuthorized(configured, access.Value!.AccessToken, HttpMethod.Post, TrendyolEFaturamEndpoints.CancelEArchive, JsonContent.Create(new { invoiceUuid = uuid, companyId = access.Value.CompanyId }), cancellationToken);
        if (!response.IsSuccess) return AdapterResult<InvoiceCancellationResult>.Failure(response.Error!, response.RateLimit);
        return AdapterResult<InvoiceCancellationResult>.Success(new(command.ExternalReference, "CANCELLATION_SUBMITTED", "PENDING", false), response.RateLimit);
    }

    public async Task<EInvoiceTaxpayerLookup> LookupTaxpayerAsync(AdapterContext context, string taxId, bool fresh, CancellationToken cancellationToken)
    {
        if (!(taxId.Length is 10 or 11 && taxId.All(char.IsAsciiDigit))) return EInvoiceTaxpayerLookup.Unknown(InvoiceIssuePolicy.RecipientTaxIdInvalidCode);
        if (!fresh && taxpayers.TryGet(context.ConnectionId, taxId, out var cached)) return cached;
        var configured = await authentication.LoadAsync(context.TenantId, context.ConnectionId, cancellationToken);
        if (configured is null) return EInvoiceTaxpayerLookup.Unknown(TrendyolEFaturamErrorMapper.Configuration().Code);
        var lookup = await LookupTaxpayer(configured, taxId, cancellationToken);
        taxpayers.Set(context.ConnectionId, taxId, lookup);
        return lookup;
    }

    public EInvoiceTaxpayerLookup? CachedTaxpayer(Guid connectionId, string taxId) =>
        taxpayers.TryGet(connectionId, taxId, out var cached) ? cached : null;

    internal async Task<EInvoiceTaxpayerLookup> LookupTaxpayer(TrendyolEFaturamRequestContext configured, string taxId, CancellationToken cancellationToken)
    {
        var access = await AcquireAccess(configured, cancellationToken);
        if (!access.IsSuccess) return EInvoiceTaxpayerLookup.Unknown(access.Error!.Code);
        var response = await SendAuthorized(configured, access.Value!.AccessToken, HttpMethod.Get, TrendyolEFaturamEndpoints.TaxPayers(taxId), null, cancellationToken);
        EInvoiceTaxpayerLookup lookup;
        // Null without a readable list: how many rows the answer held, so a stop can be explained without anyone's identity.
        TrendyolEFaturamJsonMapper.TaxpayerRowCounts? rows = null;
        if (!response.IsSuccess)
            // Of the failures only the documented tax-payer-not-found problem means "not a taxpayer"; a bare 404 (a moved path) does not.
            lookup = response.Error is { HttpStatus: 404, RemoteRequestId: TrendyolEFaturamProblemDetails.TaxPayerNotFoundReference }
                ? EInvoiceTaxpayerLookup.NotRegistered()
                : EInvoiceTaxpayerLookup.Unknown(response.Error!.Code);
        else
        {
            try
            {
                lookup = TrendyolEFaturamJsonMapper.TaxPayers(response.Value!.Body, taxId, timeProvider.GetUtcNow(), out var counts);
                rows = counts;
            }
            catch (JsonException) { lookup = EInvoiceTaxpayerLookup.Unknown(TrendyolEFaturamErrorMapper.Contract().Code); }
        }
        logger.LogInformation(
            "E-Faturam taxpayer lookup. State={State} InvoiceAliases={InvoiceAliases} PostBoxTypes={PostBoxTypes} "
            + "Rows={Rows} DeletedRows={DeletedRows} InvoiceRows={InvoiceRows} DespatchRows={DespatchRows} SenderRows={SenderRows} ErrorCode={ErrorCode} RemoteRequestId={RemoteRequestId}",
            lookup.State,
            lookup.InvoiceAliases.Count,
            string.Join(",", lookup.InvoiceAliases.Select(alias => alias.PostBoxType ?? "-").Distinct()),
            rows?.Total,
            rows?.Deleted,
            rows?.Invoice,
            rows?.DespatchAdvice,
            rows?.Sender,
            lookup.ErrorCode,
            response.IsSuccess ? response.Value!.RemoteRequestId : response.Error!.RemoteRequestId);
        return lookup;
    }

    internal Task<AdapterResult<TrendyolEFaturamAccessContext>> AcquireAccess(TrendyolEFaturamRequestContext context, CancellationToken cancellationToken, bool reuseCachedToken = true)
    {
        if (!reuseCachedToken) tokens.Forget(context.CredentialId);
        return tokens.GetAsync(context.CredentialId, token => SignInForAccess(context, token), cancellationToken);
    }

    // A sign-in that timed out, failed on the network or got a 5xx/409 never reached the fiscal endpoint.
    // It gets its own retryable code so a submission is not mistaken for one whose outcome is unknown.
    internal static AdapterError SignInFailure(AdapterError error) =>
        error.Class is AdapterErrorClass.TransientNetwork or AdapterErrorClass.Remote5xx or AdapterErrorClass.BusinessConflict
            ? new(AdapterErrorClass.TransientNetwork, InvoiceSubmissionOutcomePolicy.SignInUnavailableCode,
                "E-Faturam oturumu açılamadı; fatura isteği gönderilmedi. İşlem otomatik olarak yeniden denenecek.",
                error.HttpStatus, error.RetryAfter ?? TimeSpan.FromSeconds(30), error.RemoteRequestId)
            : error;

    private async Task<AdapterResult<TrendyolEFaturamAccessContext>> SignInForAccess(TrendyolEFaturamRequestContext context, CancellationToken cancellationToken)
    {
        var login = await SignIn(context, context.Credential.Email!, context.Credential.Password!, cancellationToken);
        if (!login.IsSuccess) return AdapterResult<TrendyolEFaturamAccessContext>.Failure(SignInFailure(login.Error!), login.RateLimit);
        if (!TrendyolEFaturamDirectAccountAccess.TryRead(login.Value!, out var access))
            return AdapterResult<TrendyolEFaturamAccessContext>.Failure(new(
                AdapterErrorClass.ContractViolation,
                "EFATURAM_SIGNIN_SCOPE_MISSING",
                "E-Faturam oturumu tekil firma ve kullanıcı kapsamı döndürmedi.",
                null, null, null), login.RateLimit);
        var now = timeProvider.GetUtcNow();
        logger.LogInformation(
            "E-Faturam access token metadata. IssuedAt={IssuedAt} NotBefore={NotBefore} ExpiresAt={ExpiresAt} Issuer={Issuer} Audience={Audience} HasInvoiceCreatePrivilege={HasInvoiceCreatePrivilege} HasInvoiceReadPrivilege={HasInvoiceReadPrivilege}",
            access.IssuedAt,
            access.NotBefore,
            access.ExpiresAt,
            access.Issuer,
            access.Audience,
            access.HasInvoiceCreatePrivilege,
            access.HasInvoiceReadPrivilege);
        if (access.ExpiresAt is { } expiresAt && expiresAt <= now)
            return AdapterResult<TrendyolEFaturamAccessContext>.Failure(new(
                AdapterErrorClass.Authentication,
                "EFATURAM_ACCESS_TOKEN_EXPIRED",
                "E-Faturam sign-in yanıtında süresi dolmuş bir access token döndürdü.",
                401, null, null), login.RateLimit);
        if (access.NotBefore is { } notBefore && notBefore > now)
        {
            var wait = notBefore - now;
            if (wait > TimeSpan.FromSeconds(15))
                return AdapterResult<TrendyolEFaturamAccessContext>.Failure(new(
                    AdapterErrorClass.Authentication,
                    "EFATURAM_ACCESS_TOKEN_NOT_ACTIVE",
                    "E-Faturam sign-in yanıtındaki access token henüz geçerli değil.",
                    401, null, null), login.RateLimit);
            await Task.Delay(wait, timeProvider, cancellationToken);
        }
        return AdapterResult<TrendyolEFaturamAccessContext>.Success(access, login.RateLimit);
    }

    private async Task<AdapterResult<string>> SignIn(TrendyolEFaturamRequestContext context, string email, string password, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(context.BaseAddress, TrendyolEFaturamEndpoints.SignIn)) { Content = JsonContent.Create(new { email, password }) };
        request.Headers.Accept.ParseAdd("application/json");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(RequestTimeout);
        try
        {
            using var response = await clients.CreateClient("TrendyolEFaturam").SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            var retryAfter = RetryAfterHeader.Delay(response.Headers.RetryAfter, timeProvider.GetUtcNow());
            var rate = new RateLimitMetadata(null, response.Headers.RetryAfter?.Date, retryAfter);
            var remoteId = response.Headers.TryGetValues("x-request-id", out var ids) ? ids.FirstOrDefault() : null;
            if (!response.IsSuccessStatusCode)
                return AdapterResult<string>.Failure(await GatewayBlockAsync(response, remoteId, linked.Token) ?? TrendyolEFaturamErrorMapper.FromStatus(response.StatusCode, retryAfter, remoteId), rate);
            if (!response.Headers.TryGetValues("x-access-token", out var tokens) || string.IsNullOrWhiteSpace(tokens.FirstOrDefault())) return AdapterResult<string>.Failure(TrendyolEFaturamErrorMapper.Contract(), rate);
            return AdapterResult<string>.Success(tokens.First(), rate);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return AdapterResult<string>
            .Failure(new(AdapterErrorClass.TransientNetwork, "EFATURAM_TIMEOUT", "E-Faturam bağlantı isteği zaman aşımına uğradı.", null,
                TimeSpan.FromSeconds(5), null));
        }
        catch (HttpRequestException) { return AdapterResult<string>.Failure(new(AdapterErrorClass.TransientNetwork, "EFATURAM_NETWORK_ERROR", "E-Faturam ağına güvenli bağlantı kurulamadı.", null, TimeSpan.FromSeconds(5), null)); }
    }
    private bool CanWrite(TrendyolEFaturamRequestContext configured, AdapterContext context) =>
        (IntegrationRuntimePolicy.IsManualStage(configured.Connection, context) || IntegrationRuntimePolicy.IsProduction(configured.Connection))
        && GlobalWritesEnabled && configured.ExternalWritesEnabled;

    internal async Task<AdapterResult<AuthorizedResponse>> SendAuthorized(TrendyolEFaturamRequestContext context, string token, HttpMethod method,
        string endpoint, HttpContent? content, CancellationToken cancellationToken, string acceptMediaType = "application/json")
    {
        using var request = new HttpRequestMessage(method, new Uri(context.BaseAddress, endpoint)) { Content = content };
        request.Headers.Accept.ParseAdd(acceptMediaType);
        // The public API contract documents x-access-token, while the provider's current Stage
        // portal sends the same access token as Authorization: Bearer for protected invoice API
        // calls. Send both equivalent representations so direct API_USER traffic remains
        // compatible with the documented gateway and the provider's own active client.
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.TryAddWithoutValidation("x-access-token", token);
        request.Headers.TryAddWithoutValidation("Accept-Language", "tr");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(RequestTimeout);
        try
        {
            using var response = await clients.CreateClient("TrendyolEFaturam").SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            var retryAfter = RetryAfterHeader.Delay(response.Headers.RetryAfter, timeProvider.GetUtcNow());
            var rate = new RateLimitMetadata(null, response.Headers.RetryAfter?.Date, retryAfter);
            var remoteId = response.Headers.TryGetValues("x-request-id", out var ids) ? ids.FirstOrDefault() : null;
            if (!response.IsSuccessStatusCode)
            {
                // The cached token was refused; the next operation signs in again.
                if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized) tokens.Forget(context.CredentialId);
                // D11: a 403 HTML page is the gateway's temporary block, as on every other adapter: the request did not
                // reach E-Faturam (no invoice can exist from it) and is retried later, never a refusal of the account.
                if (await GatewayBlockAsync(response, remoteId, linked.Token) is { } gatewayBlock)
                    return AdapterResult<AuthorizedResponse>.Failure(gatewayBlock, rate);
                // Y4: the problem body is read even when the gateway sent an x-request-id. Its type decides the outcome
                // (tax-payer-not-found → not registered, earchive-not-found → no such invoice, application-mismatch),
                // so it is the reference kept; the request id stays only when the body names no problem.
                remoteId = await TrendyolEFaturamProblemDetails.TryReadReferenceAsync(response.Content, linked.Token) ?? remoteId;
                return AdapterResult<AuthorizedResponse>.Failure(TrendyolEFaturamErrorMapper.FromAuthorizedStatus(response.StatusCode, retryAfter, remoteId), rate);
            }
            // R7: the body is read with ResponseHeadersRead, so the read itself keeps it under the response limit; a larger
            // one fails as a network error instead of filling memory.
            return AdapterResult<AuthorizedResponse>.Success(new(await response.Content.ReadBoundedStringAsync(linked.Token), remoteId), rate);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return AdapterResult<AuthorizedResponse>
            .Failure(new(AdapterErrorClass.TransientNetwork, "EFATURAM_TIMEOUT", "E-Faturam isteği zaman aşımına uğradı.", null,
                TimeSpan.FromSeconds(5), null));
        }
        catch (HttpRequestException) { return AdapterResult<AuthorizedResponse>.Failure(new(AdapterErrorClass.TransientNetwork, "EFATURAM_NETWORK_ERROR", "E-Faturam ağına güvenli bağlantı kurulamadı.", null, TimeSpan.FromSeconds(5), null)); }
    }

    // A request the panel could not write: nothing was sent. The buyer's country is told by its own code (L06-5), the rest by the general one.
    internal static AdapterError PayloadRefusal(Exception exception) => exception.Message == InvoiceIssuePolicy.RecipientCountryUnknownCode
        ? new(AdapterErrorClass.Validation, InvoiceIssuePolicy.RecipientCountryUnknownCode, InvoiceIssuePolicy.RecipientCountryUnknown.Message, null, null, null)
        : new(AdapterErrorClass.Validation, "EFATURAM_FISCAL_PAYLOAD_INVALID", exception.Message, null, null, null);

    internal sealed record AuthorizedResponse(string Body, string? RemoteRequestId);

    // The gateway block of a 403 HTML page (MarketplaceErrorRules.GatewayBlocked), or null. The body is buffered (at most
    // 64 KiB) so a JSON problem body can still be read after this look; a larger or broken body is no gateway page.
    private static async Task<AdapterError?> GatewayBlockAsync(HttpResponseMessage response, string? remoteId, CancellationToken cancellationToken)
    {
        if (response.StatusCode != System.Net.HttpStatusCode.Forbidden) return null;
        try
        {
            await response.Content.LoadIntoBufferAsync(64 * 1024, cancellationToken);
            var body = await response.Content.ReadBufferedStringAsync(cancellationToken);
            return MarketplaceErrorRules.GatewayBlocked(response.StatusCode, body, "E-Faturam", "EFATURAM", remoteId);
        }
        catch (HttpRequestException) { return null; }
        catch (IOException) { return null; }
    }
}
