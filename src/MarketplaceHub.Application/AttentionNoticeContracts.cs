namespace MarketplaceHub.Application;

// Background states that need the owner's eye and that no screen action produced, for the notification center
// (audit 2026-11-06 Y2, owner: "bildirim merkezinde de gözüksün"). Each notice stands while its cause stands: the panel
// keeps one entry per Key, updates it in place while Revision stays the same, raises it again (unread) when Revision
// changes, and removes it once the notice is no longer listed (the read succeeded, the card was settled).
public sealed record AttentionNoticeView(
    string Key,
    string Revision,
    string Code,
    string Title,
    string Message,
    Guid ConnectionId,
    string PlatformCode,
    string StoreName,
    string? ResourceType,
    int FailureCount,
    DateTimeOffset? LastAttemptAt,
    DateTimeOffset? SinceAt,
    string? LastError,
    IReadOnlyList<AttentionNoticeItemView> Items);

// A record a notice is about: a product card with the barcodes it concerns.
public sealed record AttentionNoticeItemView(Guid? ProductId, string Label, IReadOnlyList<string> Barcodes);

public interface IAttentionNoticeService
{
    Task<IReadOnlyList<AttentionNoticeView>> ListAsync(Guid tenantId, CancellationToken cancellationToken);
}

public static class AttentionNoticePolicy
{
    public const string SyncCursorFailingCode = "SYNC_CURSOR_FAILING";
    public const string ApprovalDeadlineExpiredCode = "PRODUCT_APPROVAL_DEADLINE_EXPIRED";

    // Sistem Ayarları › Google Drive Yedeği: the off-site copy has stopped (an invalid Google authorization, or failed runs
    // that already sent the owner an alert e-mail). One notice per failure streak; it goes once a copy succeeds again.
    public const string OffsiteBackupFailingCode = "OFFSITE_BACKUP_FAILING";
    public const string OffsiteBackupKey = "offsite-backup";
    public const string OffsiteBackupTitle = "Google Drive Yedeği Gönderilemiyor";
    public const string OffsiteBackupHref = "/settings?tab=offsite";
    public static string OffsiteBackupRevision(DateTimeOffset failingSince) => failingSince.ToUniversalTime().ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture);
    // The bell's id for the notice (shared/notifications.ts attentionNotification): the center keeps one row for both.
    public static string OffsiteBackupClientKey(DateTimeOffset failingSince) => $"attention:{OffsiteBackupKey}:{OffsiteBackupRevision(failingSince)}";

    // The notification center's row for a listed notice, recorded by the server for the whole tenant (the browsers may not
    // write attention keys, PanelNotificationPolicy.IsServerKey). Same key, title, message and target as the bell's
    // (shared/notifications.ts attentionNotification), so the bell and the center name it alike.
    public static PanelNotificationInput CenterInput(AttentionNoticeView notice)
    {
        var expired = notice.Code == ApprovalDeadlineExpiredCode;
        var backup = notice.Code == OffsiteBackupFailingCode;
        var (href, label) = expired
            ? notice.Items is [{ ProductId: { } productId }] ? ($"/products/{productId}", "Ürüne Git") : ($"/jobs?ara={ApprovalDeadlineExpiredCode}", "İşlem Takibine Git")
            : backup ? (OffsiteBackupHref, "Ayarlara Git") : ($"/integrations?baglanti={notice.ConnectionId}&sekme=akis", "Entegrasyona Git");
        var key = $"attention:{notice.Key}:{notice.Revision}";
        return new PanelNotificationInput(key.Length > PanelNotificationPolicy.MaximumClientKeyLength ? key[..PanelNotificationPolicy.MaximumClientKeyLength] : key,
            PanelNotificationSeverities.Error, PanelNotificationCategories.Attention, notice.Title.Length > 80 ? notice.Title[..80] : notice.Title, notice.Message,
            Href: href, ActionLabel: label, PlatformCode: backup ? null : notice.PlatformCode.ToUpperInvariant(), StoreName: backup ? null : notice.StoreName,
            // A growing count makes a notice unread again (ServerNotices.MergeAsync). The backup's message already says how many runs failed, and
            // the next failed one is no news: it stays read.
            Count: backup ? 1 : Math.Max(1, notice.FailureCount), Shared: true);
    }

    // Three failed runs in a row make a read worth a notice: one or two are usually a passing marketplace hiccup.
    public const int ConsecutiveFailureThreshold = 3;

    // A streak whose last failure is older than this belongs to a read no longer scheduled; it is not raised.
    public static readonly TimeSpan StaleFailureAge = TimeSpan.FromDays(14);

    public static bool IsFailing(int consecutiveFailures, DateTimeOffset? lastErrorAt, DateTimeOffset now) =>
        consecutiveFailures >= ConsecutiveFailureThreshold
        && lastErrorAt is { } errorAt && now - errorAt <= StaleFailureAge;

    // The approval check of an expired card has its own notice naming the products; the cursor streak behind it is
    // not raised a second time.
    public static bool CoveredByOwnNotice(string resourceType, string? lastError) =>
        string.Equals(resourceType, "PRODUCT_APPROVAL", StringComparison.Ordinal)
        && string.Equals(lastError?.Trim(), ApprovalDeadlineExpiredCode, StringComparison.Ordinal);

    // Cursors of a write or of a single user action: their failures are reported on the action itself (the card, the
    // package, the connection test), not as a failing read.
    private static readonly HashSet<string> ActionResources = new(StringComparer.Ordinal)
    {
        "CONNECTION_TEST", "PRODUCT_CREATE", "PRODUCT_UPDATE", "PRODUCT_ARCHIVE", "PRICE_INVENTORY", "STOCK_PROJECTION",
        "SHIPMENT_ACTION", "RETURN_ACTION", "COMMON_LABEL", "CAPABILITY_PROBE", "STAGE_TEST_ORDER"
    };

    // A reconciliation tier's own cursor (ReconciliationTierPolicy) repeats its flow's shared cursor: the shared one alone
    // raises the failing-read issue and notice, so one fault is reported once.
    public static bool IsReadResource(string resourceType) => !ActionResources.Contains(resourceType) && !ReconciliationTierPolicy.IsTierPolicy(resourceType);

    public static string ResourceLabel(string resourceType) => resourceType switch
    {
        "ORDERS_HOT" => "Sipariş çekimi",
        "STOCK_CHECK_HOURLY" => "Stok ve fiyat kontrolü",
        "ORDERS_RECOVERY" => "Sipariş geçmişi taraması",
        "ORDER_LIFECYCLE" => "Açık sipariş takibi",
        "ORDER_RECONCILIATION" => "Sipariş kontrolü",
        "ORDER_CARGO_INFO_RECONCILIATION" => "Kargo bilgisi takibi",
        "ORDER_INVOICE_RECONCILIATION" => "Fatura durumu takibi",
        "RETURNS" => "İade çekimi",
        "RETURN_LIFECYCLE" => "Açık iade takibi",
        "RETURN_RECONCILIATION" => "İade kontrolü",
        "ORDER_RECONCILE_SHORT" => "Güncel Sipariş Kontrolü",
        "ORDER_RECONCILE_MEDIUM" => "Sipariş Kontrolü (Orta Kademe)",
        "ORDER_RECONCILE_DAILY" => "Geniş Sipariş Kontrolü",
        "RETURN_RECONCILE_SHORT" => "Güncel İade Kontrolü",
        "RETURN_RECONCILE_MEDIUM" => "İade Kontrolü (Orta Kademe)",
        "RETURN_RECONCILE_DAILY" => "Geniş İade Kontrolü",
        "QUESTIONS" => "Müşteri sorusu okuma",
        "REFERENCE_DATA" => "Kategori ve marka listeleri",
        "PRODUCTS" => "Ürün çekimi",
        "PRODUCT_APPROVAL" => "Ürün onay kontrolü",
        "STOCK_RECONCILIATION" => "Bekleyen stok ve fiyat gönderimi",
        "FINANCE" => "Cari hesap ve masraf çekimi",
        "N11_SETTLEMENT_BACKFILL" => "N11 geçmiş hakediş okuması",
        "WEBHOOK_INGEST" or "WEBHOOK_INGEST_RETURNS" => "Anlık bildirim işleme",
        "LISTING_VERIFY" => "Yayın kontrolü",
        "LISTING_LOOKUP" => "İlan arama",
        "MARKETPLACE_COMPARISON" => "Pazaryeri Karşılaştırması",
        "QUESTION_ANSWER_RECONCILIATION" => "Soru cevabı doğrulaması",
        _ => resourceType
    };

    public const string FailingTitle = "Senkronizasyon Art Arda Başarısız";

    public static string FailingMessage(string resourceType, int failures, string? lastError) =>
        $"{ResourceLabel(resourceType)} art arda {failures} kez başarısız oldu{(string.IsNullOrWhiteSpace(lastError) ? "" : $" (son hata: {lastError.Trim().TrimEnd('.')})")}; bu bildirim ilk başarılı çalışmada kendiliğinden kalkar.";

    public static string ExpiredTitle(string marketplaceName) => $"{marketplaceName} Onayı Sonuçlanmadı";

    public static string ExpiredMessage(string marketplaceName, int products) =>
        $"{products} ürünün {marketplaceName} onayı kontrol süresi içinde sonuçlanmadı ve onaylandığı ya da reddedildiği bilinmiyor; barkodları {marketplaceName} satıcı panelinden kontrol edip ürün kartından yayın durumunu yeniden sorgulayın.";

    public static string PlatformName(string platformCode) => MarketplaceDisplayNames.Of(platformCode.ToUpperInvariant(), platformCode);
}
