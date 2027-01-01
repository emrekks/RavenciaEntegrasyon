using MarketplaceHub.Domain;

namespace MarketplaceHub.Application;

/// <summary>Which fiscal-provider failures leave the outcome of an invoice submission unknown.</summary>
public static class InvoiceSubmissionOutcomePolicy
{
    // The provider adapter could not open a session, so the fiscal request was never sent.
    public const string SignInUnavailableCode = "EFATURAM_SIGNIN_UNAVAILABLE";

    // The waiting submission was cancelled before it ran (WithdrawnInvoiceSubmits): nothing was sent, the owner can send it again.
    public const string WithdrawnCode = "INVOICE_SUBMIT_WITHDRAWN";

    // The provider answered the fiscal request with 2xx but the answer could not be read: it took the request, so the
    // invoice may well exist. Its result is read from the provider (by the UUID the answer carried, when it did);
    // until then the invoice is neither resent nor confirmed absent.
    public const string UnreadableAnswerCode = "EFATURAM_SUBMIT_ANSWER_UNREADABLE";

    // Audit 6 Dec 2026, B14A-04: the creation request's documented 409 InsufficientCreditProblem (type
    // .../gateway/insufficient-credit, title "Credit insufficient"; createEArchive efaturam-api-son.md:1047,
    // createOutgoingEInvoice :1924, the by-file variants :460 and :1293). The documentation lists the type and title only;
    // it does not say whether an invoice was created (:3741-3752 is the partner guide's credit setup: credit must be loaded
    // before invoicing, nothing about this answer; the question is open with the provider). The panel reads it as the
    // provider's refusal of the request: the invoice is Rejected with this code, nothing is retried or read by itself, and
    // the owner sends it again once credit is loaded, always under the same UUID (CanRetryLocalPayloadFailure), so an
    // invoice the provider did keep under it is refused as a duplicate. Because creation is not ruled out, the attempt still
    // counts as possibly issued (InvoiceBillingRules.MayHaveIssued): no redraft under a new UUID, the issue date kept.
    // The adapter maps only this exact type, from the provider's own host, to this code (TrendyolEFaturamErrorMapper.ForSubmission);
    // every other 409 stays an unknown outcome.
    public const string InsufficientCreditCode = "EFATURAM_INSUFFICIENT_CREDIT";

    // A request whose answer was lost, or says nothing certain: the invoice is read by its UUID, never sent again.
    public const string OutcomeUnknownCode = "INVOICE_SUBMISSION_OUTCOME_UNKNOWN";

    // What the panel shows in place of OutcomeUnknownCode, never stored (17 Dec 2026): that code alone does not say whether the invoice can be
    // read back, and its sentence ("kimliği bilinmiyor; oluşmadıysa yeniden gönderebilirsiniz") is true only where it cannot. The attempt's
    // ExternalReference says it for certain: the UUID stored before the request left, by which InvoiceReconcileJob settles the invoice
    // (InvoiceProviderIdentityPolicy.UuidToRead). An attempt from before that carries none and keeps the stored code.
    public const string OutcomeBeingReadCode = "INVOICE_SUBMISSION_OUTCOME_BEING_READ";
    public const string AnswerLostCode = "INVOICE_SUBMISSION_ANSWER_LOST";

    /// <summary>Whether the invoice waits for the read of its last attempt's UUID: a read that answered stores another status or code.</summary>
    public static bool IsBeingRead(InvoiceStatus status, string? lastErrorCode, string? lastAttemptReference) =>
        status == InvoiceStatus.UnknownResult && lastErrorCode == OutcomeUnknownCode && InvoiceProviderIdentityPolicy.UuidToRead(lastAttemptReference) is not null;

    /// <summary>The code an attempt is shown with: being read, or only "its answer was lost" once the invoice tells its own state.</summary>
    public static string? ShownAttemptCode(string? errorCode, string? attemptReference, bool invoiceIsBeingRead) =>
        errorCode != OutcomeUnknownCode || InvoiceProviderIdentityPolicy.UuidToRead(attemptReference) is null ? errorCode
            : invoiceIsBeingRead ? OutcomeBeingReadCode : AnswerLostCode;

    // The provider issued the invoice while its record moved on: only the submission attempt keeps the provider's reference.
    public const string StateChangedCode = "INVOICE_SUBMISSION_STATE_CHANGED";

    public static bool IsBeforeFiscalRequest(string? errorCode) => errorCode is SignInUnavailableCode;

    // A network, 5xx or conflict answer to the fiscal request itself may hide a created invoice, so the
    // submission is not repeated blindly. Nor does a 404 say what became of it: E-Faturam documents none for a creation, so it is
    // read back by the UUID and told to the owner like the others, not left "being sent" in silence (U-7). A failure raised before the request is a plain retryable error.
    public static bool IsOutcomeUnknown(AdapterError error) =>
        error.Code == UnreadableAnswerCode
        || (error.Class is AdapterErrorClass.TransientNetwork or AdapterErrorClass.Remote5xx or AdapterErrorClass.BusinessConflict or AdapterErrorClass.NotFound
            && !IsBeforeFiscalRequest(error.Code));
}

/// <summary>
/// The invoice UUID (ETTN) the panel chooses before it sends an invoice (E-Faturam createEArchive / createOutgoingEInvoice
/// take it in invoiceInfo.invoiceUuid). With it a lost answer is settled by reading that UUID instead of sending again.
/// </summary>
public static class InvoiceProviderIdentityPolicy
{
    // E-Faturam's documented "no such invoice" answer to a status read by UUID (earchive-not-found / outgoing-einvoice-not-found).
    public const string NotFoundAtProviderCode = "EFATURAM_INVOICE_NOT_FOUND_BY_UUID";

    // A read right after the request may not see an invoice that is still being created: "not found" counts only this
    // long after the send.
    public static readonly TimeSpan NotFoundSettleDelay = TimeSpan.FromMinutes(5);

    // Derived from the invoice's own id, so it exists before anything is sent and never changes: every attempt of one
    // invoice carries the same UUID (the provider refuses a second invoice under one ETTN), a new invoice row a new one.
    // Version 4 layout, for a provider that validates the UUID version.
    public static Guid UuidFor(Guid invoiceId)
    {
        Span<byte> bytes = stackalloc byte[16];
        invoiceId.TryWriteBytes(bytes, bigEndian: true, out _);
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x40);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes, bigEndian: true);
    }

    // The UUID an uncertain attempt sent (kept on the attempt before the request). An attempt from before this carries
    // none: nothing can be read by it and the operator checks the provider portal.
    public static string? UuidToRead(string? attemptReference) =>
        Guid.TryParse(attemptReference, out var uuid) ? uuid.ToString("D") : null;

    public static bool NotFoundIsSettled(DateTimeOffset attemptStartedAt, DateTimeOffset now) => now - attemptStartedAt >= NotFoundSettleDelay;

    // Scan D-2 (13 Nov 2026): the provider answered a submission with a reference other than the UUID the panel sent, so
    // it does not keep our UUID on that connection. A later "not found by UUID" there proves nothing: the invoice may
    // exist under the provider's own reference. The connection gets a lasting warning (UuidMismatchIssueCode) and such a
    // not-found is recorded as UuidNotHonouredCode, which asks for a portal search by order number before any resend.
    public const string UuidMismatchIssueCode = "INVOICE_PROVIDER_UUID_MISMATCH";
    public const string UuidNotHonouredCode = "EFATURAM_UUID_NOT_HONOURED";

    public const string UuidMismatchIssuePrefix = "invoice-provider-uuid-mismatch:";

    public static string UuidMismatchIssueKey(Guid providerConnectionId) => $"{UuidMismatchIssuePrefix}{providerConnectionId:N}";

    // Whether the reference the provider answered is the UUID that was sent. No reference at all is no mismatch.
    public static bool Matches(string sentUuid, string? answeredReference)
    {
        if (string.IsNullOrWhiteSpace(answeredReference)) return true;
        return Guid.TryParse(sentUuid, out var sent) && Guid.TryParse(answeredReference, out var answered)
            ? sent == answered
            : string.Equals(sentUuid.Trim(), answeredReference.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    // Scan D-2: on such a connection the "no invoice at the provider" confirmation opens a resend only when the operator
    // states they searched the provider portal by the order number (the documented API has no such search).
    public const string OrderNumberSearchRequiredCode = "INVOICE_ORDER_NUMBER_SEARCH_REQUIRED";

    public static string OrderNumberSearchRequiredMessage(string orderNumber) =>
        $"E-Faturam bu bağlantıda faturaları kendi kimliğiyle kaydediyor; panel faturanın kesilmediğini bilemez. E-Faturam portalında {orderNumber} sipariş numarasıyla arayın ve fatura yoksa bunu onaylayarak yeniden gönderimi açın.";

    public static string UuidMismatchSummary(string? invoiceNumber, string sentUuid, string answeredReference) =>
        $"E-Faturam {invoiceNumber ?? "bir"} faturasını panelin gönderdiği kimlikle ({sentUuid}) değil kendi kimliğiyle ({answeredReference}) kaydetti. "
        + "Bu bağlantıda yanıtı kaybolan bir faturanın kimlikle bulunamaması kesilmediğini göstermez: yeniden göndermeden önce E-Faturam portalında sipariş numarasıyla arayın.";
}

/// <summary>
/// Audit 6 Dec 2026, B14A-05: when an invoice the provider refused may be set aside so the order can be invoiced anew.
/// Only on the owner's own action ("Sağlayıcı Reddetti, Yeni Fatura Kes", InvoicingBillingService.ReplaceCancelledInvoiceAsync),
/// never by a job, and only when a status read made at that moment answers one of the two E-Faturam statuses that say no
/// valid document exists (efaturam-api-son.md:3516-3530): 29 "Döküman Hatası" and 405 "Hatalı". 105 "Reddedildi (Yanıt
/// verilenler için)" is the buyer's reply to a commercial invoice that was issued and delivered, so it is not one of them;
/// neither is any other status. For an e-Archive the read's gibStatus must also say it was never reported: the
/// documentation lists only REPORTED and READY_TO_BE_REPORTED (efaturam-api-son.md:365, :1103), both of which mean the
/// document is or will be with the tax authority, and a missing or other value is unknown; so every e-Archive answer
/// refuses (the owner cancels it in the portal and uses "Portalda İptal Ettim"). The e-Invoice status read carries no
/// gibStatus (only gibStatusCode, undocumented values) and is decided on its status alone. That 29 and 405 are final is
/// not documented (open with the provider): a replaced record is read daily for RejectedReplacementWatch (B14A-05 second
/// review), and a read of it that is neither refused nor cancelled goes to the owner as RejectedNowAcceptedCode. The
/// refused record keeps its UUID; the new invoice is a new record with its own UUID.
/// </summary>
public static class InvoiceProviderRejectionPolicy
{
    public const string NotReissuableCode = "INVOICE_PROVIDER_REJECTION_NOT_REISSUABLE";
    // A replaced refused record the provider now reads as valid (or as anything but refused or cancelled): two valid
    // invoices may exist for the order.
    public const string RejectedNowAcceptedCode = "REMOTE_REJECTED_NOW_ACCEPTED";
    // The audit action of the owner's replacement; its time starts the daily watch.
    public const string ReplacedAuditAction = "INVOICE_REPLACED_AFTER_PROVIDER_REJECTION";
    // How long a replaced refused invoice is read once a day. The documentation gives no finality for 29 / 405 and no
    // reporting window; 30 days covers the month in which the replacement was made and its e-Archive reports, at one
    // status read per record and day (the documentation states no read limit; the adapter backs off on 429).
    public static readonly TimeSpan RejectedReplacementWatch = TimeSpan.FromDays(30);
    // Days in a row whose watch read failed before the owner is told once (third review): the watch never ends quietly.
    public const int RejectedWatchUnreadableDays = 3;
    public const string RejectedWatchUnreadableCode = "INVOICE_REJECTED_WATCH_UNREADABLE";

    public static bool AllowsReissue(string canonicalStatus, string? rawStatus, string? gibStatus, string invoiceType) =>
        string.Equals(canonicalStatus, "REJECTED", StringComparison.Ordinal) && rawStatus?.Trim() is "29" or "405"
        && (invoiceType != "EARSIVFATURA" || GibStatusAllowsReissue(gibStatus));

    // The documented gibStatus values (REPORTED, READY_TO_BE_REPORTED) both put the document with the tax authority; a
    // missing or undocumented value is unknown. None of them allows a second invoice.
    private static bool GibStatusAllowsReissue(string? gibStatus) => gibStatus?.Trim().ToUpperInvariant() switch
    {
        "REPORTED" => false,
        "READY_TO_BE_REPORTED" => false,
        _ => false
    };

    public static string NotReissuableMessage(string? rawStatus, string? gibStatus, string invoiceType) =>
        invoiceType == "EARSIVFATURA" && rawStatus?.Trim() is "29" or "405"
            ? gibStatus?.Trim().ToUpperInvariant() switch
            {
                "REPORTED" => "E-Faturam bu e-Arşivi GİB'e raporlanmış gösteriyor; kayıt değiştirilmedi ve yeni fatura kesimi açılmadı. E-Faturam portalında kontrol edin; iptal ettiyseniz “Portalda İptal Ettim, Yeni Fatura Kes”i kullanın.",
                "READY_TO_BE_REPORTED" => "E-Faturam bu e-Arşivi GİB'e raporlanmak üzere bekliyor gösteriyor; kayıt değiştirilmedi ve yeni fatura kesimi açılmadı. E-Faturam portalında kontrol edin; iptal ettiyseniz “Portalda İptal Ettim, Yeni Fatura Kes”i kullanın.",
                _ =>
                    "E-Faturam bu e-Arşivin GİB rapor durumunu bildirmedi; durum bilinmediği için kayıt değiştirilmedi ve yeni fatura kesimi açılmadı. E-Faturam portalında kontrol edin; iptal ettiyseniz “Portalda İptal Ettim, Yeni Fatura Kes”i kullanın."
            }
            : $"E-Faturam bu faturayı şu an geçersiz belge (29 Döküman Hatası veya 405 Hatalı) olarak göstermiyor (durum {rawStatus?.Trim() ?? "bilinmiyor"}); kayıt değiştirilmedi ve yeni fatura kesimi açılmadı.";

    public static string NowAcceptedRefusal =>
        "E-Faturam bu faturayı artık geçerli gösteriyor; yeni fatura kesimi açılmadı. Faturanın durumu E-Faturam'dan yeniden okunuyor ve fatura kabul edilmiş olarak devam edecek.";
}

/// <summary>The codes around a draft set aside on the owner's "Sağlayıcıda Fatura Yok" (InvoiceReplacedDraftRead).</summary>
public static class InvoiceReplacedDraftPolicy
{
    public const string FoundCode = "INVOICE_REPLACED_DRAFT_AT_PROVIDER";
    public const string UnreadCode = "INVOICE_REPLACED_DRAFT_UNREAD";
    // Where the provider keeps its own ids, "not found" proves nothing: nothing is sent until the owner says he searched by the order number.
    public const string SearchRequiredCode = "INVOICE_SEARCH_REQUIRED_BEFORE_SEND";
    public const string WatchUnreadableCode = "INVOICE_REPLACED_DRAFT_WATCH_UNREADABLE";
}

/// <summary>
/// Audit 6 Dec 2026, B14A-06 (independent review): the issue date of a resend under a UUID an earlier attempt may have
/// used to create the invoice (InvoiceBillingRules.MayHaveIssued). The status reads carry no issue date, so the panel
/// cannot learn which date a created invoice holds. Same Istanbul day: the earlier stamp is kept, so the document and the
/// date sent to the marketplace agree whichever attempt created it. An older stamp is neither kept (a backdated invoice)
/// nor replaced (a second date for one UUID): nothing is sent, the invoice waits for the owner (EarlierAttemptDateReviewCode,
/// or EarlierCreditRefusalDateReviewCode when every such attempt was an insufficient-credit refusal). His "Sağlayıcıda
/// Fatura Yok" clears a stamp of an earlier day whenever it is given, and the next send is dated when it goes. If a read
/// then finds the invoice under the UUID (the owner was wrong: an earlier attempt of another day had issued it), the
/// panel cannot learn the document's date (no read carries it): the invoice goes to the owner (IssueDateUnverifiedCode)
/// instead of sending a possibly wrong date to the marketplace.
/// </summary>
public static class InvoiceIssueDatePolicy
{
    public const string EarlierAttemptDateReviewCode = "INVOICE_EARLIER_ATTEMPT_DATE_REVIEW";
    public const string EarlierCreditRefusalDateReviewCode = "INVOICE_EARLIER_CREDIT_REFUSAL_DATE_REVIEW";
    public const string IssueDateUnverifiedCode = "INVOICE_ISSUE_DATE_UNVERIFIED";
    private static readonly TimeSpan IstanbulOffset = TurkeyClock.Offset;

    public static bool KeepsEarlierStamp(bool earlierAttemptMayHaveIssued, DateTimeOffset? issuedAt, DateTimeOffset now) =>
        earlierAttemptMayHaveIssued && issuedAt is { } stamp && IstanbulDay(stamp) == IstanbulDay(now);

    public static bool NeedsOwnerReview(bool earlierAttemptMayHaveIssued, DateTimeOffset? issuedAt, DateTimeOffset now) =>
        earlierAttemptMayHaveIssued && issuedAt is { } stamp && IstanbulDay(stamp) != IstanbulDay(now);

    public static bool IsEarlierDay(DateTimeOffset value, DateTimeOffset now) => IstanbulDay(value) < IstanbulDay(now);

    public static bool SameDay(DateTimeOffset first, DateTimeOffset second) => IstanbulDay(first) == IstanbulDay(second);

    // creditRefusalOnly: every earlier attempt that counts was an insufficient-credit refusal (an answer, not a lost one).
    public static string ReviewCode(bool creditRefusalOnly) => creditRefusalOnly ? EarlierCreditRefusalDateReviewCode : EarlierAttemptDateReviewCode;

    public static string ReviewMessage(DateTimeOffset issuedAt, bool creditRefusalOnly = false) =>
        (creditRefusalOnly
            ? $"Bu faturanın {Day(issuedAt)} tarihli önceki gönderimini E-Faturam kontör yetersiz diyerek reddetti; belgeler bu yanıtın faturanın hiç oluşmadığı anlamına gelip gelmediğini söylemiyor. "
            : $"Bu faturanın {Day(issuedAt)} tarihli önceki gönderiminin sonucu kesinleşmedi; fatura o tarihle E-Faturam'da kesilmiş olabilir. ")
        + "Fatura eski ya da yeni tarihle yeniden gönderilmedi. E-Faturam portalında kontrol edin; fatura yoksa “Sağlayıcıda Fatura Yok, Yeniden Gönder” ile bugünün tarihiyle yeniden gönderimi açın.";

    public const string IssueDateUnverifiedMessage =
        "Fatura E-Faturam'da bulundu, ancak başka bir günde yapılmış önceki bir gönderimle kesilmiş olabilir; E-Faturam okumaları fatura tarihini vermediği için panelin tarihi doğrulanamadı. Pazaryerine tarih gönderilmedi. E-Faturam portalında faturanın tarihini kontrol edin.";

    private static string Day(DateTimeOffset value) => IstanbulDay(value).ToString("dd.MM.yyyy", System.Globalization.CultureInfo.InvariantCulture);

    private static DateOnly IstanbulDay(DateTimeOffset value) => DateOnly.FromDateTime(value.ToOffset(IstanbulOffset).DateTime);
}
