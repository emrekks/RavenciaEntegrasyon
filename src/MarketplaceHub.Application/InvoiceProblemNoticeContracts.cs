using MarketplaceHub.Domain;

namespace MarketplaceHub.Application;

// "Fatura kesilirken ya da platforma iletilirken sorun olursa geri bildirim alıyor muyum?" (owner, 29 Nov 2026): an invoice
// that went wrong in the background reaches the bell through the same shared rows as the order notices
// (ops.panel_notifications, UserId null, server key "invoice-problem:", listed by GET /notifications/new-orders with a limit
// of its own). Visibility only: a notice never issues, cancels, sends or retries an invoice, and nothing here changes a
// retry schedule or an invoice state.
//
// One notice per invoice and problem state. It is raised by the save that stored the move into that state
// (InvoiceProblemNotices, AppDbContext.SaveChanges): the state read from the invoice row's stored values before the save
// differs from the one after it, so an invoice already in trouble when this shipped is never announced (no backfill) and a
// save that failed or was rolled back announces nothing. While a notice of a state is open, the same state raises no second
// one; after it was closed, a new move into the state raises a new notice (key suffix n+1).
//
// A notice is closed (Severity SUCCESS, title "Fatura Sorunu Çözüldü") only when a later stored save proves its state no
// longer holds: delivered (Completed), issued at the provider (a reference arrived), the result read (UnknownResult left),
// or the invoice cancelled. A move to "being sent again" proves nothing and leaves the notice as it was: its text is about
// what happened at the time it was raised.
public static class InvoiceProblemNoticePolicy
{
    public const string KeyPrefix = "invoice-problem:";
    public const string ActionLabel = "Faturaya Git";
    public const string ResolvedTitle = "Fatura Sorunu Çözüldü";
    public const string Operation = "Fatura takibi";
    // The bell keeps 20 entries per server kind (shared/notifications.ts historyLimit).
    public const int ListLimit = 20;

    public enum State
    {
        // The marketplace refused the delivery, or the issued invoice stopped for review before reaching it, or it was
        // not sent on purpose for a reason the owner can fix (INVOICE_AUTO_DELIVERY_*).
        DeliveryFailed,
        // The automatic delivery attempts are used up (InvoiceDeliveryAutoRetryPolicy) and the invoice is still not there.
        RetriesStopped,
        // The provider's answer was lost and its automatic read did not settle it (not found by the UUID sent).
        ResultUnknown,
        // An issued invoice whose order was cancelled or returned (INVOICE_ADJUSTMENT_REQUIRED).
        AdjustmentRequired,
        // The provider refused the invoice, or the issuing stopped before it (nothing was issued).
        CreationRefused
    }

    public static string StateCode(State state) => state switch
    {
        State.DeliveryFailed => "delivery-failed",
        State.RetriesStopped => "retries-stopped",
        State.ResultUnknown => "result-unknown",
        State.AdjustmentRequired => "adjustment-required",
        _ => "creation-refused"
    };

    // invoice-problem:{invoice}:{state}:{n}; n counts the notices of that invoice and state (the next one is the highest n + 1).
    public static string KeyStem(Guid invoiceId, State state) => $"{KeyPrefix}{invoiceId:N}:{StateCode(state)}:";

    public static string Title(State state) => state switch
    {
        State.DeliveryFailed => "Fatura İletilemedi",
        State.RetriesStopped => "Fatura İletim Denemeleri Durdu",
        State.ResultUnknown => "Fatura Sonucu Belirsiz",
        State.AdjustmentRequired => "Fatura Düzeltme Gerekli",
        _ => "Fatura Oluşturulamadı"
    };

    public static string Severity(State state, string? lastErrorCode) => state switch
    {
        State.ResultUnknown or State.AdjustmentRequired => PanelNotificationSeverities.Warning,
        // Issued, not sent on purpose (the connection's write switch, a missing package): the owner can fix it, nothing failed.
        State.DeliveryFailed when InvoiceMarketplaceAutoDeliveryPolicy.IsSkipCode(lastErrorCode) => PanelNotificationSeverities.Warning,
        _ => PanelNotificationSeverities.Error
    };

    // Codes the submission job retries by itself (sign-in, rate limit, a passing configuration read): not a refusal yet.
    private static readonly HashSet<string> AutomaticallyRetriedCreationCodes = new(StringComparer.Ordinal)
    {
        InvoiceSubmissionOutcomePolicy.SignInUnavailableCode, "EFATURAM_RATE_LIMITED", "EFATURAM_CONFIGURATION_UNAVAILABLE"
    };

    // The owner's own "Sağlayıcıda Fatura Yok, Yeniden Gönder" puts the invoice in review on purpose.
    public const string OperatorConfirmedNoRemoteInvoiceCode = "OPERATOR_CONFIRMED_NO_REMOTE_INVOICE";

    /// <summary>
    /// The problem state of a sale invoice row, or null. stoppedBeforeProvider: Submit left it Submitting with a code that
    /// proves the provider created nothing (InvoicingBillingService.IsStoppedBeforeProvider).
    /// </summary>
    public static State? Classify(InvoiceStatus status, string? lastErrorCode, string? externalReference, int deliveryRetryAttempts, DateTimeOffset? deliveryRetryNextAt, bool stoppedBeforeProvider)
    {
        var issued = !string.IsNullOrWhiteSpace(externalReference);
        switch (status)
        {
            case InvoiceStatus.AdjustmentRequired:
                return State.AdjustmentRequired;
            case InvoiceStatus.UnknownResult:
                // Unresolved only once the automatic read answered "not found" (the code it records); the lost answer
                // itself is still being read.
                return lastErrorCode is InvoiceProviderIdentityPolicy.NotFoundAtProviderCode or InvoiceProviderIdentityPolicy.UuidNotHonouredCode ? State.ResultUnknown : null;
            case InvoiceStatus.ManualReview when issued:
                return lastErrorCode == InvoiceMarketplaceRetryPolicy.AutomaticRecoveryExhausted ? State.RetriesStopped : State.DeliveryFailed;
            case InvoiceStatus.ManualReview:
                return lastErrorCode == OperatorConfirmedNoRemoteInvoiceCode ? null : State.CreationRefused;
            case InvoiceStatus.Rejected or InvoiceStatus.ValidationFailed:
                return State.CreationRefused;
            case InvoiceStatus.Submitting:
                return stoppedBeforeProvider && lastErrorCode is not null && !AutomaticallyRetriedCreationCodes.Contains(lastErrorCode) ? State.CreationRefused : null;
            case InvoiceStatus.Accepted or InvoiceStatus.MarketplacePending or InvoiceStatus.MarketplaceFailed when issued:
                if (AutomaticAttemptsUsedUp(deliveryRetryAttempts, deliveryRetryNextAt) && !string.IsNullOrWhiteSpace(lastErrorCode)
                    && !InvoiceMarketplaceAutoDeliveryPolicy.IsSkipCode(lastErrorCode)) return State.RetriesStopped;
                if (status == InvoiceStatus.MarketplaceFailed) return State.DeliveryFailed;
                // A server-wide switch that is off is the operator's setting, not a problem of this invoice.
                return InvoiceMarketplaceAutoDeliveryPolicy.IsSkipCode(lastErrorCode) && lastErrorCode != InvoiceMarketplaceAutoDeliveryPolicy.WritesOffCode ? State.DeliveryFailed : null;
            default:
                return null;
        }
    }

    public static bool AutomaticAttemptsUsedUp(int attempts, DateTimeOffset? nextAt) =>
        attempts >= InvoiceDeliveryAutoRetryPolicy.MaxAttempts && nextAt is null;

    /// <summary>Whether a stored save proves the state no longer holds (the notice may be closed), and what proves it.</summary>
    public static string? Resolution(State state, InvoiceStatus status, bool issued, bool becameIssued)
    {
        if (status == InvoiceStatus.Completed && state is not State.AdjustmentRequired) return "Fatura pazaryerine iletildi.";
        if (status is InvoiceStatus.Cancelled) return "Fatura iptal edildi.";
        if (status is InvoiceStatus.CancelledLocal) return "Fatura kaydı kapatıldı.";
        return state switch
        {
            State.ResultUnknown when status != InvoiceStatus.UnknownResult => issued ? "Fatura sonucu okundu: fatura E-Faturam'da kesilmiş." : "Fatura sonucu okundu.",
            State.CreationRefused when becameIssued => "Fatura E-Faturam'da kesildi.",
            _ => null
        };
    }

    public static string Href(string orderNumber) => $"/invoices?tab=ALL&q={Uri.EscapeDataString(orderNumber.Trim())}";

    // No " · " in a message: the bell shows a message up to its first " · " (notification-describe.ts presentNotification).
    // Only the order number, the marketplace and (beside it, StoreName) the store: never a customer.
    public static string Message(State state, string platformName, string orderNumber, string? lastErrorCode)
    {
        var subject = $"{platformName} siparişi {orderNumber.Trim()}";
        var reason = Reason(lastErrorCode);
        return state switch
        {
            State.DeliveryFailed when InvoiceMarketplaceAutoDeliveryPolicy.IsSkipCode(lastErrorCode) =>
                $"{subject}: fatura kesildi ama pazaryerine gönderilmedi. Neden: {reason} Faturalar sayfasında inceleyin; sorun giderilince Tekrar Gönder ile iletebilirsiniz.",
            State.DeliveryFailed =>
                $"{subject}: fatura kesildi ama pazaryerine iletilemedi. Neden: {reason} Faturalar sayfasında inceleyin; gerekirse Tekrar Gönder ile yeniden iletebilirsiniz. Yeni fatura kesilmez.",
            State.RetriesStopped =>
                $"{subject}: faturanın pazaryerine otomatik iletim denemeleri durdu. Son neden: {reason} Pazaryeri panelinde kontrol edin; fatura yoksa Faturalar sayfasından Tekrar Gönder ile iletin.",
            State.ResultUnknown =>
                $"{subject}: E-Faturam'a gönderilen faturanın sonucu otomatik okumada netleşmedi. {reason} Faturalar sayfasında inceleyin.",
            State.AdjustmentRequired =>
                $"{subject}: sipariş fatura kesildikten sonra iptal edildi veya iadesi kabul edildi; e-Arşiv iptali ya da iade belgesi gerekli. Faturalar sayfasında inceleyin.",
            _ =>
                $"{subject}: fatura oluşturulamadı, hiçbir fatura kesilmedi. Neden: {reason} Faturalar sayfasında inceleyin; düzeltildikten sonra yeniden deneyebilirsiniz."
        };
    }

    public static string ResolvedMessage(State state, string platformName, string orderNumber, string resolution) =>
        $"{platformName} siparişi {orderNumber.Trim()}: {resolution} Önceki bildirim ({Title(state)}) artık geçerli değil.";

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
        ["EFATURAM_AUTHENTICATION_FAILED"] = "E-Faturam kimlik doğrulamasını kabul etmedi.",
        ["EFATURAM_ACCESS_TOKEN_REJECTED"] = "E-Faturam erişim anahtarını reddetti.",
        ["EFATURAM_INVOICE_CREATE_PRIVILEGE_MISSING"] = "Bu hesapta fatura oluşturma yetkisi bulunmuyor.",
        ["EFATURAM_CARRIER_CATALOG_MISS"] = "Kargo firmasının fatura bilgisi sağlayıcıya tanımlı değil.",
        ["HEPSIBURADA_INVOICE_DELIVERY_REPEATED_500"] = "Fatura oluşturuldu; Hepsiburada belge iletiminde tekrarlanan sunucu hatası verdi.",
        ["INVOICE_DELIVERY_RECOVERY_EXHAUSTED"] = "Fatura kesildi; pazaryerine iletimi otomatik denemelerle doğrulanamadı ve denemeler durdu.",
        ["INVOICE_DELIVERY_ENVIRONMENT_MISMATCH"] = "Fatura sağlayıcısı ve pazaryeri farklı ortamlarda. Platform iletimi engellendi.",
        ["REMOTE_INVOICE_REJECTED"] = "Pazaryeri faturayı reddetti.",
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
        ["ONE_TIME_INVOICE_DELIVERY_ALREADY_ATTEMPTED"] = "Önceki iletim belirsiz kaldı; ikinci kez otomatik gönderilmedi. Pazaryeri panelinde kontrol edin.",
        ["EINVOICE_RECIPIENT_REQUIRES_EFATURA"] = "Alıcı e-Fatura mükellefi; e-Arşiv kesilemez. Önizlemeyi yeniden açın; mükellef sorgusu faturayı e-Fatura olarak hazırlar.",
        ["EINVOICE_RECIPIENT_REVIEW_REQUIRED"] = "Alıcı bir şirket ve e-Fatura mükellef sorgusu yapılamadı; türü bilinmeyen fatura kesilmedi.",
        ["EINVOICE_TARGET_ALIAS_UNRESOLVED"] = "Alıcı e-Fatura mükellefi ancak birden fazla etiketi var ve varsayılan etiket seçilemedi; fatura kesilmedi.",
        ["EINVOICE_TAXPAYER_CONFLICT"] = "Pazaryeri alıcıyı e-Fatura mükellefi bildirdi, mükellef sorgusu bulamadı; fatura kesilmedi.",
        ["EINVOICE_TAXPAYER_STATUS_CHANGED"] = "Alıcının e-Fatura mükellefiyeti fatura hazırlandıktan sonra değişti; fatura gönderilmedi.",
        ["INVOICE_EXPORT_FLOW_REQUIRED"] = "Mikro ihracat veya TRY dışı sipariş; yurt içi e-Arşiv kesilemez.",
        ["INVOICE_MICRO_EXPORT_UNKNOWN"] = "Siparişin mikro ihracat mı yurt içi mi olduğu açık değil; fatura türü tahmin edilmedi ve fatura kesilmedi.",
        ["ORDER_LINE_VAT_RATE_UNKNOWN"] = "KDV Oranı Bilinmiyor: pazaryeri bir ürün satırının KDV oranını bildirmedi ve ürün kartında da KDV oranı yok; fatura kesilmedi.",
        ["ORDER_LINE_UNREADABLE"] = "Okunamayan Ürün Satırı: siparişin bir paketinde en az bir ürün satırı okunamadı; satırları eksik siparişe fatura kesilmedi.",
        ["INVOICE_PRE_ISSUE_ORDER_CHANGED"] = "Fatura kesilmeden önceki son kontrolde sipariş onaydan sonra değişmiş bulundu; fatura kesilmedi ve yeniden onayınızı bekliyor.",
        ["HEPSIBURADA_INVOICE_INFO_MISSING"] = "Hepsiburada siparişin bazı kalemlerinde fatura bilgisi vermedi; fatura linki gönderilmedi.",
        ["EFATURAM_RECIPIENT_TAX_ID_INVALID"] = "Alıcının vergi numarası veya T.C. kimlik numarası geçersiz (kontrol hanesi tutmuyor).",
        ["EFATURAM_RECIPIENT_KIND_UNKNOWN"] = "Hepsiburada alıcının bireysel mi kurumsal mı olduğunu açıkça bildirmedi; alıcı türü belirsiz olduğu için fatura kesilmedi.",
        ["EFATURAM_RECIPIENT_PLACEHOLDER_FOR_CORPORATE"] = "Siparişte geçerli bir şirket vergi numarası var ama fatura 11111111111 ile kesilecekti; yanlış alıcıya fatura kesilmedi.",
        ["EFATURAM_OPERATION_FORBIDDEN"] = "E-Faturam hesabı bu işlem için yetkili değil; fatura oluşturulmadı.",
        ["CAPABILITY_NOT_VERIFIED"] = "E-Faturam dış gönderim izni kapalı; fatura oluşturulmadı.",
        ["INVOICE_ADJUSTMENT_REQUIRED"] = "Sipariş fatura kesildikten sonra iptal edildi veya iadesi kabul edildi; e-Arşiv iptali ya da iade faturası gerekli.",
        ["INVOICE_AUTO_DELIVERY_PLATFORM_UNSUPPORTED"] = "Pazaryerine gönderilmedi: bu pazaryeri fatura iletimi için API sunmuyor. Faturayı pazaryeri panelinden yükleyin.",
        ["INVOICE_AUTO_DELIVERY_LINK_MISSING"] = "Pazaryerine gönderilmedi: E-Faturam belge linkini henüz vermedi.",
        ["INVOICE_AUTO_DELIVERY_CONNECTION_NOT_LIVE"] = "Pazaryerine gönderilmedi: pazaryeri bağlantısı aktif bir canlı bağlantı değil.",
        ["INVOICE_AUTO_DELIVERY_CONNECTION_WRITES_OFF"] = "Pazaryerine gönderilmedi: pazaryeri bağlantısında dış yazma kapalı. Entegrasyonlar sayfasından açabilirsiniz.",
        ["INVOICE_AUTO_DELIVERY_PACKAGE_MISSING"] = "Pazaryerine gönderilmedi: siparişin gönderilecek etkin paketi bulunamadı.",
        ["INVOICE_AUTO_DELIVERY_SHOPIFY_SCOPE_MISSING"] = "Pazaryerine gönderilmedi: Shopify bağlantısında sipariş yazma izni (write_orders) doğrulanmadı. Bağlantıyı yeniden test edin."
    };
}
