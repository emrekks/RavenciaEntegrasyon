namespace MarketplaceHub.Application;

/// <summary>Which fiscal-provider failures leave the outcome of an invoice submission unknown.</summary>
public static class InvoiceSubmissionOutcomePolicy
{
    // The provider adapter could not open a session, so the fiscal request was never sent.
    public const string SignInUnavailableCode = "EFATURAM_SIGNIN_UNAVAILABLE";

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
    // counts as possibly issued (InvoicingBillingService.MayHaveIssued): no redraft under a new UUID, the issue date kept.
    // The adapter maps only this exact type, from the provider's own host, to this code (TrendyolEFaturamErrorMapper.ForSubmission);
    // every other 409 stays an unknown outcome.
    public const string InsufficientCreditCode = "EFATURAM_INSUFFICIENT_CREDIT";

    public static bool IsBeforeFiscalRequest(string? errorCode) => errorCode is SignInUnavailableCode;

    // A network, 5xx or conflict answer to the fiscal request itself may hide a created invoice, so the
    // submission is not repeated blindly. A failure raised before the request is a plain retryable error.
    public static bool IsOutcomeUnknown(AdapterError error) =>
        error.Code == UnreadableAnswerCode
        || (error.Class is AdapterErrorClass.TransientNetwork or AdapterErrorClass.Remote5xx or AdapterErrorClass.BusinessConflict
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

    public static string UuidMismatchIssueKey(Guid providerConnectionId) => $"invoice-provider-uuid-mismatch:{providerConnectionId:N}";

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
/// neither is any other status, nor an e-Archive the read shows already reported to the tax authority (gibStatus
/// REPORTED). That 29 and 405 are final is not documented (open question with the provider); a later read of such a
/// record that answers ACCEPTED goes to the owner as RejectedNowAcceptedCode, never silently. The refused record keeps
/// its UUID; the new invoice is a new record with its own UUID.
/// </summary>
public static class InvoiceProviderRejectionPolicy
{
    public const string NotReissuableCode = "INVOICE_PROVIDER_REJECTION_NOT_REISSUABLE";
    // A record the panel holds as refused that the provider now reads as accepted: two valid invoices may exist.
    public const string RejectedNowAcceptedCode = "REMOTE_REJECTED_NOW_ACCEPTED";

    public static bool AllowsReissue(string canonicalStatus, string? rawStatus, string? gibStatus = null) =>
        string.Equals(canonicalStatus, "REJECTED", StringComparison.Ordinal) && rawStatus?.Trim() is "29" or "405"
        && !string.Equals(gibStatus?.Trim(), "REPORTED", StringComparison.OrdinalIgnoreCase);

    public static string NotReissuableMessage(string? rawStatus, string? gibStatus = null) =>
        string.Equals(gibStatus?.Trim(), "REPORTED", StringComparison.OrdinalIgnoreCase)
            ? "E-Faturam bu e-Arşivi GİB'e raporlanmış gösteriyor; kayıt değiştirilmedi ve yeni fatura kesimi açılmadı. E-Faturam portalında kontrol edin."
            : $"E-Faturam bu faturayı şu an geçersiz belge (29 Döküman Hatası veya 405 Hatalı) olarak göstermiyor (durum {rawStatus?.Trim() ?? "bilinmiyor"}); kayıt değiştirilmedi ve yeni fatura kesimi açılmadı.";
}

/// <summary>
/// Audit 6 Dec 2026, B14A-06 (independent review): the issue date of a resend under a UUID an earlier attempt may have
/// used to create the invoice (InvoicingBillingService.MayHaveIssued). The status reads carry no issue date, so the panel
/// cannot learn which date a created invoice holds. Same Istanbul day: the earlier stamp is kept, so the document and the
/// date sent to the marketplace agree whichever attempt created it. An older stamp is neither kept (a backdated invoice)
/// nor replaced (a second date for one UUID): nothing is sent, the invoice waits for the owner (EarlierAttemptDateReviewCode).
/// His "Sağlayıcıda Fatura Yok" from there clears the old stamp, and the next send is dated when it goes.
/// </summary>
public static class InvoiceIssueDatePolicy
{
    public const string EarlierAttemptDateReviewCode = "INVOICE_EARLIER_ATTEMPT_DATE_REVIEW";
    private static readonly TimeSpan IstanbulOffset = TurkeyClock.Offset;

    public static bool KeepsEarlierStamp(bool earlierAttemptMayHaveIssued, DateTimeOffset? issuedAt, DateTimeOffset now) =>
        earlierAttemptMayHaveIssued && issuedAt is { } stamp && IstanbulDay(stamp) == IstanbulDay(now);

    public static bool NeedsOwnerReview(bool earlierAttemptMayHaveIssued, DateTimeOffset? issuedAt, DateTimeOffset now) =>
        earlierAttemptMayHaveIssued && issuedAt is { } stamp && IstanbulDay(stamp) != IstanbulDay(now);

    public static string ReviewMessage(DateTimeOffset issuedAt) =>
        $"Bu faturanın {IstanbulDay(issuedAt).ToString("dd.MM.yyyy", System.Globalization.CultureInfo.InvariantCulture)} tarihli önceki gönderiminin sonucu kesinleşmedi; fatura o tarihle E-Faturam'da kesilmiş olabilir. "
        + "Fatura eski ya da yeni tarihle yeniden gönderilmedi. E-Faturam portalında kontrol edin; fatura yoksa “Sağlayıcıda Fatura Yok, Yeniden Gönder” ile bugünün tarihiyle yeniden gönderimi açın.";

    private static DateOnly IstanbulDay(DateTimeOffset value) => DateOnly.FromDateTime(value.ToOffset(IstanbulOffset).DateTime);
}
