using System.Net;
using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam.ErrorMapping;

internal static class TrendyolEFaturamErrorMapper
{
    public static AdapterError FromStatus(HttpStatusCode status, TimeSpan? retryAfter, string? remoteRequestId) => status switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new(AdapterErrorClass.Authentication, "EFATURAM_AUTHENTICATION_FAILED", "E-Faturam kimlik doğrulaması başarısız.", (int)status, null, remoteRequestId),
        HttpStatusCode.TooManyRequests => new(AdapterErrorClass.RateLimit, "EFATURAM_RATE_LIMITED", "E-Faturam hız sınırı yanıtı verdi.", 429, retryAfter, remoteRequestId),
        HttpStatusCode.NotFound => new(AdapterErrorClass.NotFound, "EFATURAM_RESOURCE_NOT_FOUND", "E-Faturam kaynağı bulunamadı.", 404, null, remoteRequestId),
        HttpStatusCode.Conflict => new(AdapterErrorClass.BusinessConflict, "EFATURAM_CONFLICT", "E-Faturam aynı işleme ilişkin çakışma bildirdi.", 409, null, remoteRequestId),
        // A 408 says E-Faturam stopped waiting, not that it refused: on an invoice creation the invoice may exist. It is
        // a timeout (outcome unknown, InvoiceSubmissionOutcomePolicy), read back by the invoice's own UUID, never resent blind.
        HttpStatusCode.RequestTimeout =>
            new(AdapterErrorClass.TransientNetwork, "EFATURAM_REMOTE_TIMEOUT",
                "E-Faturam isteği kendi tarafında zaman aşımına uğrattı; sonuç faturanın kimliğiyle sorgulanacak.", 408, retryAfter
                ?? TimeSpan.FromSeconds(30), remoteRequestId),
        // L30-2: a redirect is not followed for a POST (MarketplaceRedirectHandler), so the invoice's request was sent once and the answer
        // says neither "created" nor "refused": an unknown outcome, read back by the UUID. On a sign-in it is a plain retry (SignInFailure).
        >= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest =>
            new(AdapterErrorClass.TransientNetwork, "EFATURAM_REDIRECTED",
                "E-Faturam isteği başka bir adrese yönlendirdi; istek o adrese gönderilmedi.", (int)status, retryAfter
                ?? TimeSpan.FromMinutes(5), remoteRequestId),
        >= HttpStatusCode.InternalServerError => new(AdapterErrorClass.Remote5xx, "EFATURAM_SERVER_ERROR", "E-Faturam geçici sunucu hatası verdi.", (int)status, retryAfter, remoteRequestId),
        _ => new(AdapterErrorClass.Validation, "EFATURAM_REQUEST_REJECTED", "E-Faturam isteği reddetti.", (int)status, null, remoteRequestId)
    };

    public static AdapterError FromAuthorizedStatus(
        HttpStatusCode status,
        TimeSpan? retryAfter,
        string? remoteRequestId) =>
        string.Equals(remoteRequestId, TrendyolEFaturamProblemDetails.ApplicationMismatchReference, StringComparison.Ordinal)
            ? new(
                AdapterErrorClass.BusinessConflict,
                "EFATURAM_APPLICATION_NOT_ACTIVE",
                "E-Faturam, gönderen hesabın fatura uygulamasını bu işlem için aktif görmüyor. Stage hesabında ilgili E-Arşiv/E-Fatura API hizmeti sağlayıcı tarafından etkinleştirilmelidir.",
                (int)status,
                null,
                remoteRequestId)
            :
        status switch
        {
            HttpStatusCode.Unauthorized =>
                new(AdapterErrorClass.Authentication, "EFATURAM_ACCESS_TOKEN_REJECTED",
                    "E-Faturam girişi başarılı, ancak sağlayıcı sign-in yanıtındaki taze JWT tokenını korumalı fatura API'sinde geçersiz veya süresi dolmuş olarak reddetti.",
                    401, null, remoteRequestId),
            HttpStatusCode.Forbidden => new(AdapterErrorClass.Authentication, "EFATURAM_OPERATION_FORBIDDEN", "E-Faturam hesabı bu işlemi yapmaya yetkili değil.", 403, null, remoteRequestId),
            _ => FromStatus(status, retryAfter, remoteRequestId)
        };

    // The answer to an invoice creation request (createEArchive / createOutgoingEInvoice). A 409 is an unknown outcome
    // (InvoiceSubmissionOutcomePolicy) except the documented InsufficientCreditProblem, read as the provider's refusal of
    // the request (B14A-04; the docs do not say whether an invoice was created, see InvoiceSubmissionOutcomePolicy.InsufficientCreditCode).
    // The owner sends it again, under the same UUID, once credit is loaded.
    // Any other 409, including invoice-id-already-exists and invoice-cant-be-used (the UUID is already taken, so an
    // invoice may exist), and a 409 without that exact problem type, is left as it is.
    public static AdapterError ForSubmission(AdapterError error) =>
        error is { HttpStatus: 409, RemoteRequestId: TrendyolEFaturamProblemDetails.InsufficientCreditReference }
            ? new(AdapterErrorClass.Validation, InvoiceSubmissionOutcomePolicy.InsufficientCreditCode,
                "E-Faturam fatura isteğini kontör bakiyesi yetersiz diyerek reddetti. Kontör yükledikten sonra faturayı Faturalar sayfasından aynı kimlikle yeniden gönderin.",
                409, null, error.RemoteRequestId)
            : error;

    public static AdapterError Configuration() => new(AdapterErrorClass.Authentication, "EFATURAM_CONFIGURATION_UNAVAILABLE", "E-Faturam bağlantısı veya şifreli credential kullanılamıyor.", null, null, null);
    public static AdapterError Unsupported(string message) => new(AdapterErrorClass.NotSupported, "CAPABILITY_NOT_VERIFIED", message, null, null, null);
    public static AdapterError UnreadableSubmissionAnswer(string? remoteRequestId) => new(AdapterErrorClass.ContractViolation, InvoiceSubmissionOutcomePolicy.UnreadableAnswerCode,
        "E-Faturam fatura isteğini kabul etti ancak yanıtı okunamadı; faturanın oluşup oluşmadığı E-Faturam'dan okunana kadar yeniden gönderilmez.", null, null, remoteRequestId);
    public static AdapterError Contract() => new(AdapterErrorClass.ContractViolation, "EFATURAM_CONTRACT_INVALID", "E-Faturam yanıtı beklenen biçimde değil.", null, null, null);
}
