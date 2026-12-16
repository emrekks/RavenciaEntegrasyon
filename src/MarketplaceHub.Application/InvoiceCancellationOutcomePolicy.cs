using MarketplaceHub.Domain;

namespace MarketplaceHub.Application;

/// <summary>What a failed e-Archive cancellation request leaves the invoice in, and when it may be requested again.</summary>
public static class InvoiceCancellationOutcomePolicy
{
    // Only the provider's refusal of the request itself (a 400/422 answer, or the write switch being off) is a refusal.
    // A refused session or access, a quota, "not found" or a conflict says nothing about the invoice: the cancellation
    // stays pending and is tried again, and every run reads the provider first, so one cancelled meanwhile is not sent twice.
    public static InvoiceStatus StatusAfterFailure(AdapterErrorClass errorClass) => errorClass switch
    {
        AdapterErrorClass.TransientNetwork or AdapterErrorClass.RateLimit or AdapterErrorClass.Remote5xx
            or AdapterErrorClass.Authentication or AdapterErrorClass.NotFound or AdapterErrorClass.BusinessConflict => InvoiceStatus.CancellationPending,
        AdapterErrorClass.ContractViolation or AdapterErrorClass.InternalBug => InvoiceStatus.ManualReview,
        _ => InvoiceStatus.CancellationRejected
    };

    // A session, access, "not found" or conflict answer stops other jobs of the kind, but a pending cancellation is
    // tried again after a pause rather than left without a job.
    public static bool RetriesLater(AdapterErrorClass errorClass) =>
        errorClass is AdapterErrorClass.Authentication or AdapterErrorClass.NotFound or AdapterErrorClass.BusinessConflict;

    public static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(5);

    // An issued invoice, a refused cancellation, or a pending one whose job has ended (its retries ran out) can be
    // cancelled from the panel; a pending one with a job still running waits for that job.
    public static bool CanRequest(InvoiceStatus status, bool jobRunning) =>
        status is InvoiceStatus.Accepted or InvoiceStatus.Completed or InvoiceStatus.AdjustmentRequired or InvoiceStatus.CancellationRejected
        || status == InvoiceStatus.CancellationPending && !jobRunning;

    // 16 Dec 2026: a cancellation job runs only while the owner's request still stands. An old job run again (İşlem Takibi's
    // "Manuel Yeniden Dene", an automatic retry, an expired lease) must not cancel an invoice that moved on since. The request moved the
    // invoice to CancellationPending; the job's failures leave it there, in CancellationRejected, or in ManualReview, which counts
    // only when the review is proven to come from this very request (reviewFromThisRequest). Every other state is a later fact.
    public static bool RequestStands(InvoiceStatus status, bool reviewFromThisRequest) => status switch
    {
        InvoiceStatus.CancellationPending or InvoiceStatus.CancellationRejected => true,
        InvoiceStatus.ManualReview => reviewFromThisRequest,
        _ => false
    };

    // The job's refusal and the 409 of its retry when the request no longer stands.
    public const string RequestNotStandingCode = "INVOICE_CANCELLATION_NOT_REQUESTED";

    public static string RequestNotStandingMessage(InvoiceStatus status)
    {
        var next = status == InvoiceStatus.ManualReview
            ? " İncelemedeki fatura yalnız siparişi iptal edildiyse veya düzeltme uyarısı açıksa, siparişin fatura menüsündeki Fatura İptal Et ile iptal edilebilir."
            : CanRequest(status, jobRunning: false)
                ? " İptal etmek istiyorsanız siparişin fatura menüsündeki Fatura İptal Et'i kullanın."
                : "";
        return $"Bu faturanın bekleyen bir iptal isteği yok (durumu: {StatusText(status)}); iptal isteği gönderilmedi.{next}";
    }

    // The states before the provider issued anything read as one.
    private static string StatusText(InvoiceStatus status) => status switch
    {
        InvoiceStatus.Submitted => "Gönderildi",
        InvoiceStatus.UnknownResult => "Sonucu Belirsiz",
        InvoiceStatus.Accepted => "Kabul Edildi",
        InvoiceStatus.Rejected => "Reddedildi",
        InvoiceStatus.MarketplacePending => "Pazaryerine Aktarılıyor",
        InvoiceStatus.MarketplaceFailed => "Pazaryeri Aktarımı Başarısız",
        InvoiceStatus.Completed => "Tamamlandı",
        InvoiceStatus.AdjustmentRequired => "Düzeltme Gerekli",
        InvoiceStatus.ManualReview => "İnceleme Bekliyor",
        InvoiceStatus.CancellationPending => "İptal Bekliyor",
        InvoiceStatus.CancellationRejected => "İptal Reddedildi",
        InvoiceStatus.Cancelled or InvoiceStatus.CancelledLocal => "İptal Edildi",
        _ => "Henüz Kesilmedi"
    };

    // Scan A-2: an issued e-Archive (the provider's reference is known) in the owner's review (ManualReview), whose order
    // was cancelled or which the invoice scan flagged for adjustment (its INVOICE_ADJUSTMENT_REQUIRED notice is open), is
    // offered the e-Archive cancellation. Only the owner's click on Fatura İptal Et moves it out of review; nothing does
    // it automatically, and the cancellation job reads the provider first, so an invoice already cancelled there is
    // closed without a second request. The reference alone is no proof of issuing (an unclear submission keeps the UUID
    // its answer named): issuedAtProvider is a submission attempt the provider answered with success, or a document
    // fetched from the provider. IssuedAt is not proof either: it is set when the submission is queued.
    public static bool CanRequestFromReview(InvoiceStatus status, string invoiceType, string? externalReference, bool issuedAtProvider, bool orderCancelled, bool adjustmentNoticeOpen) =>
        status == InvoiceStatus.ManualReview
        && string.Equals(invoiceType, "EARSIVFATURA", StringComparison.Ordinal)
        && !string.IsNullOrWhiteSpace(externalReference)
        && issuedAtProvider
        && (orderCancelled || adjustmentNoticeOpen);
}
