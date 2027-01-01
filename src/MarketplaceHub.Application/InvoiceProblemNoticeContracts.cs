using MarketplaceHub.Domain;

namespace MarketplaceHub.Application;

// "Fatura kesilirken ya da platforma iletilirken sorun olursa geri bildirim alıyor muyum?" (owner, 29 Nov 2026): an invoice
// that went wrong in the background reaches the bell through the same shared rows as the order notices
// (ops.panel_notifications, UserId null, server key "invoice-problem:", listed by GET /notifications/new-orders with a limit
// of its own). Visibility only: a notice never issues, cancels, sends or retries an invoice, and nothing here changes a
// retry schedule or an invoice state.
//
// Classify is the panel's ONE definition of a problem invoice: an invoice that needs the owner (refused or stopped
// delivery, attempts used up, result unknown, review needed, correction needed, proven creation refusal), never one merely
// in transit or one a job retries by itself. The bell notices, the Faturalar row's InvoiceProblem, the Sorunlu Faturalar
// card and the PROBLEM tab all read it (InvoiceProblemNotices, InvoicingBillingService.IsWorkspaceProblem).
//
// One notice per invoice and problem state. It is raised by the save that stored the move into that state
// (InvoiceProblemNotices, AppDbContext.SaveChanges): the state read from the invoice row's stored values before the save
// differs from the one after it, so an invoice already in trouble when this shipped is never announced (no backfill) and a
// save that failed or was rolled back announces nothing. While a notice of a state is open (ERROR or WARNING), the same
// state raises no second one; after it was closed, a new move into the state raises a new notice (key suffix n+1).
//
// A notice is closed only when a later stored save proves its state no longer holds (Closing): delivered (Completed),
// issued at the provider (a reference arrived), refused by the provider on a read, the owner's own "no invoice at the
// provider" statement, or the invoice cancelled. A move to "being sent again" proves nothing and leaves the notice as it
// was: its text is about what happened when it was raised. A closing that leaves the order without an invoice is not
// called solved (INFO, its own title).
public static class InvoiceProblemNoticePolicy
{
    public const string KeyPrefix = "invoice-problem:";
    public const string ActionLabel = "Faturaya Git";
    public const string ResolvedTitle = "Fatura Sorunu Çözüldü";
    public const string Operation = "Fatura takibi";
    // The bell keeps 20 entries per server kind (shared/notifications.ts historyLimit).
    public const int ListLimit = 20;
    // E-Faturam answered a state the panel does not map: the invoice's state at the provider is unknown.
    public const string RemoteStatusMappingRequiredCode = "REMOTE_STATUS_MAPPING_REQUIRED";
    // E-Faturam status 105 "Reddedildi (Yanıt verilenler için)": the buyer answered a commercial invoice with a rejection. The
    // invoice was issued; it is no longer valid, and the panel cuts no new one for the order (no flow for it: the owner settles
    // it with the buyer and adds the new invoice as a manual document). Its rows and notices say so instead of "nothing issued".
    public const string BuyerRejectedCode = "REMOTE_STATUS_105";
    // Its own headline on the bell (Title); the row's one-line reason says "Kesildi, Alıcı Reddetti" (web invoice-review-copy.ts).
    public const string BuyerRejectedTitle = "Fatura Alıcı Tarafından Reddedildi";
    // The refusal of every action that would send it again or close it as cancelled at the provider: E-Faturam holds the
    // invoice (no "no invoice at the provider", no resend) and only an e-Archive is cancelled on its portal (a commercial
    // invoice never reads CANCELLED, efaturam-api-son.md cancelEArchive and status 305).
    public const string BuyerRejectedRefusalCode = "INVOICE_BUYER_REJECTED";
    public const string BuyerRejectedRefusalMessage = "Alıcı bu ticari faturayı reddetti (E-Faturam durumu 105); fatura E-Faturam'da kayıtlı olduğu için yeniden gönderilmez, portalda iptal edilemez ve panel yerine yenisini kesmez. Yeni fatura gerekiyorsa E-Faturam portalında düzenleyip Manuel Fatura Ekle ile siparişe ekleyin.";

    public static bool IsBuyerRejected(InvoiceStatus status, string? lastErrorCode) =>
        status == InvoiceStatus.Rejected && string.Equals(lastErrorCode?.Trim(), BuyerRejectedCode, StringComparison.Ordinal);

    public enum State
    {
        // Issued; the marketplace refused the delivery, or it stopped for a review the owner's "Tekrar Gönder" lifts
        // (InvoiceMarketplaceRetryPolicy.IsDeliveryReview), or it was not sent for a cause the owner must remove
        // (INVOICE_AUTO_DELIVERY_*; sent by itself afterwards only within 14 days of its issue).
        DeliveryFailed,
        // The automatic delivery attempts are used up (InvoiceDeliveryAutoRetryPolicy) and the invoice is still not there.
        RetriesStopped,
        // Whether the provider issued it is not known: the read by the UUID found nothing, E-Faturam answered an unmapped
        // state, or the issuing stopped for review without proof that nothing was issued.
        ResultUnknown,
        // Issued, stopped for a review the owner settles on the marketplace or the provider (no "Tekrar Gönder" for it).
        ReviewRequired,
        // An issued invoice whose order was cancelled or returned (INVOICE_ADJUSTMENT_REQUIRED).
        AdjustmentRequired,
        // Proven not issued: the provider refused it, local validation refused it, or it stopped before the provider.
        CreationRefused
    }

    public static string StateCode(State state) => state switch
    {
        State.DeliveryFailed => "delivery-failed",
        State.RetriesStopped => "retries-stopped",
        State.ResultUnknown => "result-unknown",
        State.ReviewRequired => "review-required",
        State.AdjustmentRequired => "adjustment-required",
        _ => "creation-refused"
    };

    // invoice-problem:{invoice}:{state}:{n}; n counts the notices of that invoice and state (the next one is the highest n + 1).
    public static string KeyStem(Guid invoiceId, State state) => $"{KeyPrefix}{invoiceId:N}:{StateCode(state)}:";

    /// <summary>Whether a notice's key is one of "Fatura Sonucu Belirsiz" (KeyStem).</summary>
    public static bool IsResultUnknownKey(string clientKey) =>
        clientKey.StartsWith(KeyPrefix, StringComparison.Ordinal) && clientKey.Contains($":{StateCode(State.ResultUnknown)}:", StringComparison.Ordinal);

    public static string Title(State state) => state switch
    {
        State.DeliveryFailed => "Fatura İletilemedi",
        State.RetriesStopped => "Fatura İletim Denemeleri Durdu",
        State.ResultUnknown => "Fatura Sonucu Belirsiz",
        State.ReviewRequired => "Fatura İnceleme Gerekiyor",
        State.AdjustmentRequired => "Fatura Düzeltme Gerekli",
        _ => "Fatura Oluşturulamadı"
    };

    // The bell's headline of a raised notice: the state's, except a commercial invoice the buyer rejected (issued, so never
    // "Oluşturulamadı").
    public static string Title(State state, string? lastErrorCode) =>
        state == State.CreationRefused && string.Equals(lastErrorCode?.Trim(), BuyerRejectedCode, StringComparison.Ordinal) ? BuyerRejectedTitle : Title(state);

    public static string Severity(State state, string? lastErrorCode) => state switch
    {
        State.ResultUnknown or State.AdjustmentRequired or State.ReviewRequired => PanelNotificationSeverities.Warning,
        // Issued, not sent on purpose (a write switch, a missing package): the owner can fix it, nothing failed.
        State.DeliveryFailed when InvoiceMarketplaceAutoDeliveryPolicy.IsSkipCode(lastErrorCode) => PanelNotificationSeverities.Warning,
        _ => PanelNotificationSeverities.Error
    };

    // An open notice reads ERROR or WARNING; a closed one SUCCESS (solved) or INFO (closed, order still without an invoice).
    public static readonly IReadOnlyList<string> OpenSeverities = [PanelNotificationSeverities.Error, PanelNotificationSeverities.Warning];

    // Codes the submission job retries by itself (sign-in, rate limit, a passing configuration read): not a refusal yet.
    private static readonly HashSet<string> AutomaticallyRetriedCreationCodes = new(StringComparer.Ordinal)
    {
        InvoiceSubmissionOutcomePolicy.SignInUnavailableCode, "EFATURAM_RATE_LIMITED", "EFATURAM_CONFIGURATION_UNAVAILABLE"
    };

    /// <summary>
    /// The stops whose own run sent nothing while an earlier send of the order may have issued an invoice, or did: a receiver or amount
    /// changed after an uncertain send, a set-aside draft found (or not readable) at the provider, and a send held until the owner searched the
    /// portal by the order number. The insufficient-credit refusal too: its 409 does not say that nothing was created. They never read as "no
    /// invoice was issued" (InvoiceProblemNotices.MayStillExist), though the resend gates take them. The one list of such codes.
    /// </summary>
    public static readonly IReadOnlySet<string> UncertainResultCodes = new HashSet<string>(StringComparer.Ordinal)
    {
        InvoiceIssuePolicy.PreIssueReceiverUncertainCode, InvoiceReplacedDraftPolicy.FoundCode, InvoiceReplacedDraftPolicy.UnreadCode,
        InvoiceReplacedDraftPolicy.SearchRequiredCode, InvoiceSubmissionOutcomePolicy.InsufficientCreditCode
    };

    // The owner's own "Sağlayıcıda Fatura Yok, Yeniden Gönder" puts the invoice in review on purpose.
    public const string OperatorConfirmedNoRemoteInvoiceCode = "OPERATOR_CONFIRMED_NO_REMOTE_INVOICE";

    /// <summary>
    /// The problem state of a sale invoice, or null (no problem: in transit, retried by a job, or settled).
    /// provenNotIssued: the stored code proves the provider created nothing (InvoiceDeliveryPolicies.IsStoppedBeforeProvider
    /// or CanRetryPreProviderFailure); without it a review without a provider reference is an unknown result, not a refusal.
    /// </summary>
    public static State? Classify(InvoiceStatus status, string? lastErrorCode, string? externalReference, int deliveryRetryAttempts, DateTimeOffset? deliveryRetryNextAt, bool provenNotIssued)
    {
        var issued = !string.IsNullOrWhiteSpace(externalReference);
        // An invoice stopped because every unit of its order was cancelled or returned (InvoiceNoInvoiceDuePolicy codes) is a
        // proven refusal here like any other. It is silent only while its order still needs no invoice, which the order's
        // current data decides, never the code alone (a split package not read yet looks cancelled for a while): the
        // Faturalar row (WorkspaceReviewReason) and the bell (InvoiceProblemNotices) read that.
        switch (status)
        {
            case InvoiceStatus.AdjustmentRequired:
                return State.AdjustmentRequired;
            case InvoiceStatus.UnknownResult:
                // Unresolved only once the automatic read answered "not found" (the code it records); the lost answer
                // itself is still being read.
                return lastErrorCode is InvoiceProviderIdentityPolicy.NotFoundAtProviderCode or InvoiceProviderIdentityPolicy.UuidNotHonouredCode ? State.ResultUnknown : null;
            case InvoiceStatus.ManualReview when issued:
                if (lastErrorCode == InvoiceMarketplaceRetryPolicy.AutomaticRecoveryExhausted) return State.RetriesStopped;
                if (lastErrorCode == RemoteStatusMappingRequiredCode) return State.ResultUnknown;
                return InvoiceMarketplaceRetryPolicy.IsDeliveryReview(status, lastErrorCode) ? State.DeliveryFailed : State.ReviewRequired;
            case InvoiceStatus.ManualReview:
                if (lastErrorCode == OperatorConfirmedNoRemoteInvoiceCode) return null;
                return provenNotIssued ? State.CreationRefused : State.ResultUnknown;
            case InvoiceStatus.Rejected or InvoiceStatus.ValidationFailed:
                return State.CreationRefused;
            case InvoiceStatus.Submitting:
                return provenNotIssued && lastErrorCode is not null && !AutomaticallyRetriedCreationCodes.Contains(lastErrorCode) ? State.CreationRefused : null;
            case InvoiceStatus.Accepted or InvoiceStatus.MarketplacePending or InvoiceStatus.MarketplaceFailed when issued:
                if (AutomaticAttemptsUsedUp(deliveryRetryAttempts, deliveryRetryNextAt) && !string.IsNullOrWhiteSpace(lastErrorCode)
                    && !InvoiceMarketplaceAutoDeliveryPolicy.IsSkipCode(lastErrorCode)) return State.RetriesStopped;
                if (status == InvoiceStatus.MarketplaceFailed) return State.DeliveryFailed;
                // A skipped delivery (a write switch off, a missing package or link, no API) is recorded without a delivery
                // job. Nothing sends it while its cause stands, so it needs the owner (to turn the switch on, fix the
                // connection...); once the cause is gone the never-queued recovery sends it by itself, but only within
                // NeverQueuedRecoveryWindow (14 days) of its issue, after that only a manual send. Any other code here is
                // retried by a job.
                return InvoiceMarketplaceAutoDeliveryPolicy.IsSkipCode(lastErrorCode) ? State.DeliveryFailed : null;
            default:
                return null;
        }
    }

    public static bool AutomaticAttemptsUsedUp(int attempts, DateTimeOffset? nextAt) =>
        attempts >= InvoiceDeliveryAutoRetryPolicy.MaxAttempts && nextAt is null;

    public sealed record Closing(string Title, string Text, string Severity);

    /// <summary>The order is no longer returned or cancelled as a whole: the invoice is valid and needs no adjustment (16 Dec 2026).</summary>
    public static readonly Closing AdjustmentLifted = new(ResolvedTitle, "Siparişin tamamı artık iade ya da iptal değil; fatura geçerli, iptal gerekmiyor.", PanelNotificationSeverities.Success);

    /// <summary>The daily read of a set-aside old invoice works again after days that failed (InvoiceRejectedReplacementWatch).</summary>
    public static readonly Closing WatchReadsAgain = new(ResolvedTitle, "Eski faturanın E-Faturam'daki günlük kontrolü yeniden yapılabiliyor.", PanelNotificationSeverities.Success);

    /// <summary>Whether a stored save proves the state no longer holds (the notice may be closed), and what it says then.</summary>
    public static Closing? Resolution(State state, InvoiceStatus status, string? lastErrorCode, bool becameIssued)
    {
        if (status == InvoiceStatus.Completed && state is not State.AdjustmentRequired)
            return new(ResolvedTitle, "Fatura pazaryerine iletildi.", PanelNotificationSeverities.Success);
        if (status is InvoiceStatus.Cancelled)
            return state == State.AdjustmentRequired
                ? new(ResolvedTitle, "Fatura E-Faturam'da iptal edildi.", PanelNotificationSeverities.Success)
                : new("Fatura İptal Edildi", "Fatura E-Faturam'da iptal edildi; sipariş şu an geçerli faturasız.", PanelNotificationSeverities.Info);
        if (status is InvoiceStatus.CancelledLocal)
            return new("Fatura Kaydı İptal Edildi", "Fatura kaydı iptal edildi; sipariş şu an faturasız.", PanelNotificationSeverities.Info);
        return state switch
        {
            State.ResultUnknown or State.CreationRefused when becameIssued =>
                new(ResolvedTitle, "Fatura sonucu okundu: fatura E-Faturam'da kesilmiş.", PanelNotificationSeverities.Success),
            State.ResultUnknown when status == InvoiceStatus.Rejected =>
                new("Fatura Sonucu Okundu", "Fatura sonucu okundu: E-Faturam faturayı reddetti, fatura kesilmedi.", PanelNotificationSeverities.Info),
            State.ResultUnknown when status == InvoiceStatus.ManualReview && lastErrorCode == OperatorConfirmedNoRemoteInvoiceCode =>
                new("Fatura Yeniden Gönderime Açıldı", "Faturanın E-Faturam'da olmadığını siz onayladınız; yeniden gönderim açıldı, sipariş şu an faturasız.", PanelNotificationSeverities.Info),
            _ => null
        };
    }

    public static string Href(string orderNumber) => $"/invoices?tab=ALL&q={Uri.EscapeDataString(orderNumber.Trim())}";

    // No " · " in a message: the bell shows a message up to its first " · " (notification-describe.ts presentNotification).
    // Only the marketplace and (beside it, StoreName) the store: never a customer. The order number is the card's own subject
    // row (payload subject "#{order}"), so it is left out; orderNumber is given only for a row written without a payload,
    // which has no subject row. "Tekrar Gönder" is
    // named only where the panel offers it (InvoiceMarketplaceRetryPolicy.CanRetryDelivery, or a delivery retry view).
    public static string Message(State state, string platformName, string? orderNumber, InvoiceStatus status, string? lastErrorCode, string? externalReference)
    {
        var resend = InvoiceMarketplaceRetryPolicy.CanRetryDelivery(status, lastErrorCode);
        var why = NoticeWhy(state, status, lastErrorCode, externalReference, Reason(lastErrorCode), Order(platformName, orderNumber));
        var next = state switch
        {
            // No "Tekrar Gönder" here: the same gate that skipped it refuses a manual send while its cause stands.
            State.DeliveryFailed when InvoiceMarketplaceAutoDeliveryPolicy.IsSkipCode(lastErrorCode) =>
                $"Sorun fatura tarihinden sonraki {(int)InvoiceMarketplaceAutoDeliveryPolicy.NeverQueuedRecoveryWindow.TotalDays} gün içinde giderilirse fatura kendiliğinden iletilir; daha sonra giderilirse Faturalar sayfasından elle göndermeniz gerekir.",
            State.DeliveryFailed => $"Faturalar sayfasında inceleyin{(resend ? "; gerekirse Tekrar Gönder ile yeniden iletebilirsiniz, yeni fatura kesilmez." : "; yeni fatura kesilmez.")}",
            State.RetriesStopped => "Pazaryeri panelinde kontrol edin; fatura yoksa Faturalar sayfasından Tekrar Gönder ile iletin.",
            State.ResultUnknown when lastErrorCode == RemoteStatusMappingRequiredCode => "E-Faturam portalında ve Faturalar sayfasında inceleyin.",
            State.ResultUnknown when StoppedAfterUncertainSend(status, externalReference) =>
                "E-Faturam portalında ve Faturalar sayfasında inceleyin; yeniden gönderim yalnız onayınızla yapılır.",
            State.ResultUnknown => "Faturalar sayfasında inceleyin.",
            State.ReviewRequired => "Faturalar sayfasında inceleyin; yeni fatura kesilmez.",
            State.AdjustmentRequired => "Faturalar sayfasında inceleyin.",
            State.CreationRefused when lastErrorCode == BuyerRejectedCode => BuyerRejectedNext,
            _ => "Faturalar sayfasında inceleyin; düzeltildikten sonra yeniden deneyebilirsiniz."
        };
        return $"{why} {next}";
    }

    // An unknown result whose invoice stopped (in review, refused, held before the request), not one whose lost answer is still being read.
    private static bool StoppedAfterUncertainSend(InvoiceStatus status, string? externalReference) =>
        status != InvoiceStatus.UnknownResult && string.IsNullOrWhiteSpace(externalReference);

    // The bell's sentence of Why, with the order as its subject ("TEST-1001 numaralı Hepsiburada siparişinin faturası kesildi
    // ama pazaryerine iletilemedi. Neden: …"): the same facts as Why, which the Faturalar row keeps as it is.
    // "Hepsiburada" (the card shows the order on its subject row), or "TEST-1001 numaralı Hepsiburada" without one.
    private static string Order(string platformName, string? orderNumber) =>
        string.IsNullOrWhiteSpace(orderNumber) ? platformName : $"{orderNumber.Trim()} numaralı {platformName}";

    private static string NoticeWhy(State state, InvoiceStatus status, string? lastErrorCode, string? externalReference, string reason, string order) => state switch
    {
        State.DeliveryFailed when InvoiceMarketplaceAutoDeliveryPolicy.IsSkipCode(lastErrorCode) => $"{order} siparişinin faturası kesildi ama pazaryerine gönderilmedi. Neden: {reason}",
        State.DeliveryFailed => $"{order} siparişinin faturası kesildi ama pazaryerine iletilemedi. Neden: {reason}",
        State.RetriesStopped => $"{order} siparişinin faturasında pazaryerine otomatik iletim denemeleri durdu. Son neden: {reason}",
        State.ResultUnknown when lastErrorCode == RemoteStatusMappingRequiredCode =>
            $"{order} siparişinin faturasının E-Faturam'daki durumu bilinmiyor: E-Faturam durumu panelin tanımadığı bir değerle bildirdi.",
        State.ResultUnknown when StoppedAfterUncertainSend(status, externalReference) =>
            $"{order} siparişinin fatura sonucu belirsiz; E-Faturam'da kesilip kesilmediği bilinmiyor. Neden: {reason}",
        State.ResultUnknown => $"{order} siparişi için E-Faturam'a gönderilen faturanın sonucu otomatik okumada netleşmedi. {reason}",
        State.ReviewRequired => $"{order} siparişinin faturası E-Faturam'da kesildi ve incelemenizi bekliyor. Neden: {reason}",
        State.AdjustmentRequired => $"{order} siparişi fatura kesildikten sonra iptal edildi veya iadesi kabul edildi; e-Arşiv iptali ya da iade belgesi gerekli.",
        State.CreationRefused when lastErrorCode == BuyerRejectedCode => $"{order} siparişinin faturası E-Faturam'da kesildi ama alıcı reddetti. Neden: {reason}",
        _ => $"{order} siparişinin faturası oluşturulamadı, hiçbir fatura kesilmedi. Neden: {reason}"
    };

    /// <summary>
    /// Why an invoice is in its problem state, from its stored fields: the Faturalar row's explanation
    /// (InvoiceReviewReasonTexts). Starts in lower case. The bell says the same facts with the order as the subject
    /// (NoticeWhy); keep the two in step.
    /// </summary>
    public static string Why(State state, InvoiceStatus status, string? lastErrorCode, string? externalReference, string reason) => state switch
    {
        State.DeliveryFailed when InvoiceMarketplaceAutoDeliveryPolicy.IsSkipCode(lastErrorCode) => $"fatura kesildi ama pazaryerine gönderilmedi. Neden: {reason}",
        State.DeliveryFailed => $"fatura kesildi ama pazaryerine iletilemedi. Neden: {reason}",
        State.RetriesStopped => $"faturanın pazaryerine otomatik iletim denemeleri durdu. Son neden: {reason}",
        State.ResultUnknown when lastErrorCode == RemoteStatusMappingRequiredCode =>
            "E-Faturam faturanın durumunu panelin tanımadığı bir değerle bildirdi; faturanın E-Faturam'daki durumu bilinmiyor.",
        State.ResultUnknown when StoppedAfterUncertainSend(status, externalReference) =>
            $"fatura sonucu belirsiz; E-Faturam'da kesilip kesilmediği bilinmiyor. Neden: {reason}",
        State.ResultUnknown => $"E-Faturam'a gönderilen faturanın sonucu otomatik okumada netleşmedi. {reason}",
        State.ReviewRequired => $"fatura E-Faturam'da kesildi ve incelemenizi bekliyor. Neden: {reason}",
        State.AdjustmentRequired => "sipariş fatura kesildikten sonra iptal edildi veya iadesi kabul edildi; e-Arşiv iptali ya da iade belgesi gerekli.",
        State.CreationRefused when lastErrorCode == BuyerRejectedCode => $"fatura E-Faturam'da kesildi ama alıcı reddetti. Neden: {reason}",
        _ => $"fatura oluşturulamadı, hiçbir fatura kesilmedi. Neden: {reason}"
    };

    // What the owner does about a commercial invoice the buyer rejected (BuyerRejectedCode): the bell's and the row's sentence.
    public const string BuyerRejectedNext = "Alıcıyla görüşün; yeni bir fatura gerekiyorsa E-Faturam portalında düzenleyip Faturalar sayfasında İşlemler menüsündeki Manuel Fatura Ekle ile bu siparişe ekleyin. Panel bu sipariş için yeni fatura kesmez.";

    public static string ResolvedMessage(State state, string platformName, string? orderNumber, string resolution) =>
        $"{Order(platformName, orderNumber)} siparişinin önceki fatura bildirimi ({Title(state)}) artık geçerli değil; {Lowered(resolution)}";

    // A resolution sentence continued after "; " (owner, 18 Dec 2026: one flowing sentence): its first letter in lower case,
    // unless it opens a name written in capitals ("E-Faturam").
    private static string Lowered(string text) =>
        text.Length > 1 && char.IsUpper(text[0]) && char.IsLower(text[1]) ? text[..1].ToLower(System.Globalization.CultureInfo.GetCultureInfo("tr-TR")) + text[1..] : text;


    /// <summary>
    /// The Turkish reason of an invoice error code. The panel's one reasons table is the web's invoice-failure-reasons.ts
    /// (invoiceFailureReason); these entries are copied from it word for word and a test keeps them equal
    /// (InvoiceProblemNoticeTests.ServerReasonsMatchTheWebTable). An unknown code reads neutrally with the code beside it.
    /// </summary>
    public static string Reason(string? code)
    {
        var key = code?.Trim() ?? string.Empty;
        if (Reasons.TryGetValue(key, out var text)) return text;
        return key.Length == 0 ? "Ayrıntılar için faturayı açın." : $"Fatura işlemi tamamlanamadı ({key}).";
    }

    public static readonly IReadOnlyDictionary<string, string> Reasons = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["EFATURAM_FISCAL_PAYLOAD_INVALID"] = "Fatura bilgileri sağlayıcının istediği biçimde değil.",
        ["EFATURAM_REQUEST_REJECTED"] = "E-Faturam isteği reddetti.",
        ["EFATURAM_APPLICATION_NOT_ACTIVE"] = "E-Faturam fatura uygulaması bu hesap için aktif değil.",
        [InvoiceSubmissionOutcomePolicy.InsufficientCreditCode] = "E-Faturam isteği kontör bakiyesi yetersiz diyerek reddetti.",
        [InvoiceIssueDatePolicy.EarlierAttemptDateReviewCode] = "Önceki gönderimin sonucu kesinleşmedi; fatura o günün tarihiyle E-Faturam’da kesilmiş olabilir. Fatura bugünün tarihiyle yeniden gönderilmedi; E-Faturam portalında kontrol edin.",
        [InvoiceIssueDatePolicy.EarlierCreditRefusalDateReviewCode] = "Önceki gönderimi E-Faturam kontör yetersiz diyerek reddetti; belgeler faturanın hiç oluşmadığını söylemiyor. Fatura bugünün tarihiyle yeniden gönderilmedi; E-Faturam portalında kontrol edin.",
        [InvoiceIssueDatePolicy.IssueDateUnverifiedCode] = "Fatura E-Faturam’da bulundu ama başka bir günde yapılmış önceki bir gönderimle kesilmiş olabilir; fatura tarihi doğrulanamadığı için pazaryerine gönderilmedi; pazaryerine fatura yükleme süresi işlemeye devam ediyor.",
        [InvoiceProviderRejectionPolicy.RejectedWatchUnreadableCode] = "Yerine yenisi kesilen, E-Faturam’ın reddettiği faturanın günlük durum okuması üç gündür yapılamadı; E-Faturam bu faturayı geçerli göstermeye başlarsa panel bunu göremeyebilir. E-Faturam portalında kontrol edin.",
        ["MANUAL_INVOICE_DOCUMENT_ALREADY_EXISTS"] = "E-Faturam faturayı geçerli gösteriyor ama siparişte manuel fatura belgesi ya da yüklendi işareti var; fatura pazaryerine gönderilmedi. İki belgeyi karşılaştırın.",
        [InvoiceProviderRejectionPolicy.RejectedNowAcceptedCode] = "E-Faturam daha önce reddettiği bu faturayı şimdi geçerli gösteriyor; sipariş için iki geçerli fatura olabilir. E-Faturam portalında kontrol edin.",
        ["INVOICE_DELIVERY_PACKAGE_SNAPSHOT_INVALID"] = "E-Arşiv için kayıtlı kargo firması veya gönderim tarihi okunamadı; fatura gönderilmedi.",
        ["EFATURAM_AUTHENTICATION_FAILED"] = "E-Faturam kimlik doğrulamasını kabul etmedi.",
        ["EFATURAM_ACCESS_TOKEN_REJECTED"] = "E-Faturam erişim anahtarını reddetti.",
        ["EFATURAM_INVOICE_CREATE_PRIVILEGE_MISSING"] = "Bu hesapta fatura oluşturma yetkisi bulunmuyor.",
        ["EFATURAM_CARRIER_CATALOG_MISS"] = "Kargo firmasının fatura bilgisi sağlayıcıya tanımlı değil.",
        ["HEPSIBURADA_INVOICE_DELIVERY_REPEATED_500"] = "Fatura oluşturuldu; Hepsiburada belge iletiminde tekrarlanan sunucu hatası verdi.",
        ["INVOICE_DELIVERY_RECOVERY_EXHAUSTED"] = "Fatura kesildi; pazaryerine iletimi otomatik denemelerle doğrulanamadı ve denemeler durdu.",
        ["INVOICE_DELIVERY_ENVIRONMENT_MISMATCH"] = "Fatura sağlayıcısı ve pazaryeri farklı ortamlarda. Platform iletimi engellendi.",
        ["REMOTE_INVOICE_REJECTED"] = "Pazaryeri faturayı reddetti.",
        ["REMOTE_STATUS_105"] = "E-Faturam durumu 105 (Reddedildi): alıcı ticari faturaya ret yanıtı verdi; fatura geçerli sayılmaz.",
        ["INVOICE_PROVIDER_IDENTITY_TAKEN"] = "E-Faturam bu faturaya panelde başka bir faturada kayıtlı olan bir fatura numarası veya ETTN verdi; fatura yeniden gönderilmedi. İki faturayı E-Faturam portalında karşılaştırın.",
        ["EFATURAM_UUID_NOT_HONOURED"] = "E-Faturam bu bağlantıda faturaları kendi kimliğiyle kaydediyor; panelin kimliğiyle bulunamaması faturanın kesilmediğini göstermez. Yeniden göndermeden önce E-Faturam portalında sipariş numarasıyla arayın; aksi halde müşteriye ikinci fatura gider.",
        ["EFATURAM_INVOICE_NOT_FOUND_BY_UUID"] = "E-Faturam bu faturanın kimliğiyle kayıt bulamadı; fatura kesilmemiş görünüyor. Yeniden göndermeden önce E-Faturam portalından kontrol edin; yeniden gönderim onayınızla yapılır.",
        ["PTTAVM_INVOICE_LINK_REPLACE_IN_SELLER_PANEL"] = "PttAVM’de sipariş önceki (iptal edilen) faturayla işaretli; yeni fatura linki API ile gönderilmedi. Linki PttAVM satıcı panelinde eskisinin yerine yükleyip “Pazaryerinde Gördüm, Tamamla”yı seçin.",
        ["REMOTE_INVOICE_NOT_PRESENT"] = "Pazaryeri iletilen faturayı göstermedi; iletim yeniden denenecek.",
        ["INVOICE_DOCUMENT_MISSING_NOT_DELIVERED"] = "Belge alınamadı; fatura pazaryerine iletilmedi.",
        ["INVOICE_PROVIDER_LINK_MISSING"] = "E-Faturam’ın doğrulanmış kalıcı belge linki yok; fatura linki pazaryerine gönderilmedi. Tekrar Gönder ile yeniden deneyebilirsiniz.",
        ["INVOICE_PROVIDER_LINK_INVALID"] = "E-Faturam’ın kalıcı belge linki pazaryerinin link kuralına uymuyor; fatura linki gönderilmedi ve panel linkine geçilmedi.",
        ["DOCUMENT_CONTENT_TYPE_INVALID"] = "Belge alınamadı: E-Faturam PDF yerine başka bir yanıt verdi.",
        ["DOCUMENT_PDF_SIGNATURE_INVALID"] = "Belge alınamadı: E-Faturam yanıtı geçerli bir PDF değil.",
        ["PLATFORM_INVOICE_ALREADY_PRESENT"] = "Pazaryerinde bu pakete ait bir fatura zaten görünüyor; üzerine yazılmadı. Pazaryeri panelinde kontrol edin.",
        ["MARKETPLACE_INVOICE_IDENTITY_MISMATCH"] = "Pazaryeri bir fatura gösteriyor ama bu faturayla eşleştirilemedi. Pazaryeri panelinde kontrol edin.",
        ["DELIVERY_RETRY_PAYLOAD_CHANGED"] = "Önceki iletim sonucu belirsiz kaldı ve fatura bilgisi değişti. Pazaryeri panelinde kontrol edin.",
        ["HEPSIBURADA_INVOICE_DELIVERY_READBACK_MISSING"] = "Hepsiburada isteği aldı ama faturayı henüz göstermiyor. Birkaç dakika içinde yeniden kontrol edilir.",
        ["HEPSIBURADA_REMOTE_ERROR"] = "Hepsiburada fatura iletimini kabul etmedi.",
        ["PLATFORM_INVOICE_STATUS_NOT_CLEAR"] = "Pazaryeri fatura durumunu net bildirmedi. Pazaryeri panelinde kontrol edin.",
        ["REMOTE_INVOICE_NUMBER_MISMATCH"] = "Pazaryerinde bu faturayla eşleştirilemeyen bir fatura görünüyor. Pazaryeri panelinde kontrol edin.",
        ["HEPSIBURADA_INVOICE_ALREADY_PRESENT"] = "Hepsiburada pakette zaten bir fatura gösteriyor; üzerine yazılmadı.",
        ["EINVOICE_RECIPIENT_REQUIRES_EFATURA"] = "Alıcı e-Fatura mükellefi; e-Arşiv kesilemez. Önizlemeyi yeniden açın; mükellef sorgusu faturayı e-Fatura olarak hazırlar.",
        ["EINVOICE_RECIPIENT_REVIEW_REQUIRED"] = "Alıcı bir şirket ve e-Fatura mükellef sorgusu yapılamadı; türü bilinmeyen fatura kesilmedi.",
        ["EINVOICE_TARGET_ALIAS_UNRESOLVED"] = "Alıcı e-Fatura mükellefi ancak birden fazla etiketi var ve varsayılan etiket seçilemedi; fatura kesilmedi.",
        ["EINVOICE_TAXPAYER_CONFLICT"] = "Pazaryeri alıcıyı e-Fatura mükellefi bildirdi, mükellef sorgusu bulamadı; fatura kesilmedi.",
        ["EINVOICE_TAXPAYER_STATUS_CHANGED"] = "Alıcının e-Fatura mükellefiyeti fatura hazırlandıktan sonra değişti; fatura gönderilmedi.",
        ["INVOICE_EXPORT_FLOW_REQUIRED"] = "Mikro ihracat veya TRY dışı sipariş; yurt içi e-Arşiv kesilemez.",
        ["INVOICE_MICRO_EXPORT_UNKNOWN"] = "Siparişin mikro ihracat mı yurt içi mi olduğu açık değil; fatura türü tahmin edilmedi ve fatura kesilmedi.",
        ["ORDER_LINE_VAT_RATE_UNKNOWN"] = "KDV Oranı Bilinmiyor: pazaryeri bir ürün satırının KDV oranını bildirmedi ve ürün kartında da KDV oranı yok; fatura kesilmedi.",
        ["ORDER_LINE_VAT_RATE_CONFLICT"] = "KDV Oranı Uyuşmuyor: pazaryerinin bir ürün satırı için bildirdiği KDV oranı paneldekinden farklı; fatura, sen oranı seçene kadar bekliyor.",
        ["ORDER_LINE_UNREADABLE"] = "Okunamayan Ürün Satırı: siparişin bir paketinde en az bir ürün satırı okunamadı; satırları eksik siparişe fatura kesilmedi.",
        ["INVOICE_PRE_ISSUE_ORDER_CHANGED"] = "Fatura kesilmeden önceki son kontrolde sipariş onaydan sonra değişmiş bulundu; fatura kesilmedi ve yeniden onayınızı bekliyor.",
        ["INVOICE_PRE_ISSUE_RECEIVER_UNCERTAIN"] = "Faturanın alıcısı ya da tutarı onaydan sonra değişti; önceki gönderimin sonucu kesinleşmediği için panel bu faturayı kendiliğinden yeni bilgilerle kesmez.",
        [InvoiceReplacedDraftPolicy.FoundCode] = "E-Faturam’da bu siparişin kapatılan eski faturası da kesilmiş görünüyor; sipariş için iki geçerli fatura olabilir.",
        [InvoiceReplacedDraftPolicy.UnreadCode] = "Bu siparişin kapatılan eski faturasının E-Faturam’da olup olmadığı okunamadı; yeni fatura gönderilmedi.",
        [InvoiceReplacedDraftPolicy.SearchRequiredCode] = "E-Faturam bu bağlantıda faturaları kendi kimliğiyle kaydediyor; önceki gönderimin fatura oluşturup oluşturmadığını panel okuyamaz. Fatura gönderilmedi.",
        [InvoiceReplacedDraftPolicy.WatchUnreadableCode] = "Yerine yenisi hazırlanan eski faturanın E-Faturam’daki günlük kontrolü üç gündür yapılamadı; eski fatura sonradan görünürse panel bunu göremeyebilir. E-Faturam portalında kontrol edin.",
        ["INVOICE_ORDER_FULLY_RETURNED"] = "Siparişin bütün ürünleri iade edildi. Satış faturası kesilmesi gerekmez. Yine de kesmek için uyarıyı onaylamanız gerekir.",
        ["INVOICE_ORDER_FULLY_CANCELLED"] = "Siparişin bütün ürünleri iptal edildi. Fatura kesilmedi.",
        ["INVOICE_DISCOUNT_NOT_ALLOCATABLE"] = "İndirim satırlara dağıtılamadı, tutar doğrulanamıyor; fatura kesilmedi.",
        ["HEPSIBURADA_INVOICE_INFO_MISSING"] = "Hepsiburada siparişin bazı kalemlerinde fatura bilgisi vermedi; fatura linki gönderilmedi.",
        ["EFATURAM_RECIPIENT_TAX_ID_INVALID"] = "Alıcının vergi numarası veya T.C. kimlik numarası geçersiz (kontrol hanesi tutmuyor).",
        ["EFATURAM_RECIPIENT_KIND_UNKNOWN"] = "Hepsiburada alıcının bireysel mi kurumsal mı olduğunu açıkça bildirmedi; alıcı türü belirsiz olduğu için fatura kesilmedi.",
        ["EFATURAM_RECIPIENT_PLACEHOLDER_FOR_CORPORATE"] = "Siparişte geçerli bir şirket vergi numarası var ama fatura 11111111111 ile kesilecekti; yanlış alıcıya fatura kesilmedi.",
        ["EFATURAM_RECIPIENT_COUNTRY_UNKNOWN"] = "Fatura adresi Türkiye dışında; fatura Türkiye yazılarak kesilmez.",
        ["EFATURAM_OPERATION_FORBIDDEN"] = "E-Faturam hesabı bu işlem için yetkili değil; fatura oluşturulmadı.",
        [InvoiceSubmissionOutcomePolicy.WithdrawnCode] = "Bekleyen gönderim iptal edildi; E-Faturam’a hiçbir şey gitmedi.",
        ["CAPABILITY_NOT_VERIFIED"] = "E-Faturam dış gönderim izni kapalı; fatura oluşturulmadı.",
        ["INVOICE_ADJUSTMENT_REQUIRED"] = "Sipariş fatura kesildikten sonra iptal edildi veya iadesi kabul edildi; e-Arşiv iptali ya da iade faturası gerekli.",
        ["INVOICE_AUTO_DELIVERY_PLATFORM_UNSUPPORTED"] = "Pazaryerine gönderilmedi: bu pazaryeri fatura iletimi için API sunmuyor. Faturayı pazaryeri panelinden yükleyin.",
        ["INVOICE_AUTO_DELIVERY_LINK_MISSING"] = "Pazaryerine gönderilmedi: E-Faturam belge linkini henüz vermedi.",
        ["INVOICE_AUTO_DELIVERY_WRITES_OFF"] = "Pazaryerine gönderilmedi: sunucuda pazaryerine fatura iletme anahtarı kapalı.",
        ["INVOICE_SUBMISSION_OUTCOME_UNKNOWN"] = "Sağlayıcıya gönderim sonucu alınamadı. Faturanın kimliği bilinmiyor: E-Faturam portalından kontrol edin; oluşmadıysa yeniden gönderebilirsiniz.",
        [InvoiceSubmissionOutcomePolicy.OutcomeBeingReadCode] = "Gönderimin yanıtı alınamadı; fatura kesilmiş olabilir. Sonucu E-Faturam’dan faturanın kimliğiyle kontrol ediliyor; kontrol bitmeden yeniden kesmeyin.",
        [InvoiceSubmissionOutcomePolicy.AnswerLostCode] = "Bu gönderimin yanıtı alınamadı; sonucu için faturanın güncel durumuna bakın.",
        ["INVOICE_SUBMISSION_CANCELLED"] = "Gönderim sırasında bağlantı kesildi. Sonuç E-Faturam’dan faturanın kimliğiyle okunuyor; kimliği olmayan eski bir gönderimse E-Faturam portalından kontrol edin.",
        ["INVOICE_SUBMISSION_TRANSPORT_UNKNOWN"] = "Sağlayıcıdan yanıt alınamadı. Sonuç E-Faturam’dan faturanın kimliğiyle okunuyor; kimliği olmayan eski bir gönderimse E-Faturam portalından kontrol edin.",
        ["INVOICE_SUBMISSION_SUPERSEDED"] = "Bu deneme sonuçlanmadan fatura başka bir denemeyle gönderildi; bu deneme için yapılacak bir şey yok.",
        ["INVOICE_ADJUSTMENT_FLOW_UNAVAILABLE"] = "Panel iade ya da düzeltme faturası kesmez.",
        ["INVOICE_RETURN_DOCUMENT_REQUIRED"] = "Faturadaki ürünlerin bir kısmı iade edildi; iade edilen ürünler için iade belgesi gerekli.",
        ["INVOICE_AUTO_DELIVERY_CONNECTION_NOT_LIVE"] = "Pazaryerine gönderilmedi: pazaryeri bağlantısı aktif bir canlı bağlantı değil.",
        ["INVOICE_AUTO_DELIVERY_CONNECTION_WRITES_OFF"] = "Pazaryerine gönderilmedi: pazaryeri bağlantısında dış yazma kapalı. Entegrasyonlar sayfasından açabilirsiniz.",
        ["INVOICE_AUTO_DELIVERY_PACKAGE_MISSING"] = "Pazaryerine gönderilmedi: siparişin gönderilecek etkin paketi bulunamadı.",
        ["INVOICE_AUTO_DELIVERY_SHOPIFY_SCOPE_MISSING"] = "Pazaryerine gönderilmedi: Shopify bağlantısında sipariş yazma izni (write_orders) doğrulanmadı. Bağlantıyı yeniden test edin."
    };
}
