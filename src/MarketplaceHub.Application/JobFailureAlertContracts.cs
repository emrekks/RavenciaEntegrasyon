using System.Security.Cryptography;
using System.Text;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Application;

// Queue phase 1A, item 4 (27 Nov 2026): a background job that stops for good reaches the bell, through the same shared
// rows the "Yeni Sipariş" notices use (ops.panel_notifications, UserId null, server key "job-alert:", listed for the
// bell by GET /notifications/new-orders). Raised for: a job that ended DEAD (its tries used up), a job that went to
// MANUAL_REVIEW, and a job BLOCKED for more than a day. One notification per (connection, job type, error code) and
// Istanbul day: ten dead order reads of one store with the same cause are one bell entry. A submission or a status read of an
// invoice (PerInvoiceJobTypes) is one per invoice besides: each is a fiscal document of its own, and they have a daily share of
// their own, so many stopped invoices never silence another job. Raised only for a job the
// problem counters count (OpenJobFailures, scan 2 Dec 2026 WA-2): never for a job whose own retry later succeeded (it
// ends SUCCEEDED, not DEAD), a block of the owner's settings (writes or the connection switched off), a write a newer
// job replaced, a seen job or one a later success of the same target recovered from. No e-mail, no sound.
public static class JobFailureAlertPolicy
{
    public const string KeyPrefix = "job-alert:";
    public const string Category = "JOB";
    public const string ActionLabel = "İşe Git";
    public static readonly TimeSpan BlockedFor = TimeSpan.FromHours(24);

    public enum Kind { Dead, ManualReview, Blocked }

    // The jobs whose alert is one per invoice: whether a fiscal invoice was cut waits on each of them (16 Dec 2026).
    public static readonly IReadOnlyList<string> PerInvoiceJobTypes = [InvoicingJobTypes.InvoiceSubmit, InvoicingJobTypes.InvoiceReconcile];

    /// <summary>
    /// Whether an invoice job in review (PerInvoiceJobTypes) still asks the owner something: "incelemenizi bekliyor" is false of a submission
    /// whose invoice has its answer by now (17 Dec 2026). What the answer itself asks is the invoice's own notice (InvoiceProblemNoticePolicy).
    /// - A submission asks what became of its request: while the invoice is Submitting or its result is unknown.
    /// - A status read asks for the read it could not make: also while a sent invoice, or a cancellation, waits for it.
    /// - An invoice issued while its record moved on (StateChangedCode) has no other notice, whatever its status.
    /// - unannounced: the invoice's own problem state when it has no notice of its own (that one is written after the save and may be lost).
    ///   An unknown result, or an issued invoice that waits for the owner, then has this bell alone.
    /// </summary>
    public static bool ReviewStands(string jobType, string? errorCode, InvoiceStatus invoiceStatus, InvoiceProblemNoticePolicy.State? unannounced) =>
        errorCode?.Trim() == InvoiceSubmissionOutcomePolicy.StateChangedCode
        || unannounced is InvoiceProblemNoticePolicy.State.ResultUnknown or InvoiceProblemNoticePolicy.State.ReviewRequired
        || invoiceStatus is InvoiceStatus.Submitting or InvoiceStatus.UnknownResult
        || jobType == InvoicingJobTypes.InvoiceReconcile && invoiceStatus is (InvoiceStatus.Submitted or InvoiceStatus.CancellationPending);

    // Short enough for the bell's 120-character id: the day and a digest of what makes the alert one. invoiceId: of a job of
    // PerInvoiceJobTypes only; without it the key is the one every other job has.
    public static string ClientKey(Guid? connectionId, string jobType, string? errorCode, DateTimeOffset raisedAt, Guid? invoiceId = null)
    {
        var day = raisedAt.ToOffset(TurkeyClock.Offset).ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{connectionId:N}|{jobType}|{errorCode?.Trim()}{(invoiceId is { } invoice ? $"|{invoice:N}" : "")}")))[..16];
        return $"{KeyPrefix}{day}:{(invoiceId is null ? "" : InvoiceKeyPart)}{digest}";
    }

    // An invoice's own alert, and the summary of those: told apart from the other jobs' by the key alone, where they are counted,
    // listed and read.
    public const string InvoiceKeyPart = "invoice:";
    public static bool IsInvoiceKey(string clientKey) =>
        clientKey.StartsWith(KeyPrefix, StringComparison.Ordinal) && clientKey.AsSpan(KeyPrefix.Length).IndexOf(":" + InvoiceKeyPart, StringComparison.Ordinal) == 8;

    // Review of 27 Nov 2026 (D1): at most DailyCap alerts per tenant and Istanbul day; past it ONE summary alert of the day
    // counts the rest ("… ve N iş daha"), so an outage cannot flood the bell.
    public const int DailyCap = 30;
    public const int SummaryKeyLimit = 400;
    public const string SummaryTitle = "Başka İşler de Durdu";
    public const string WaitingSummaryTitle = "Başka İşler de Bekliyor";
    public const string SummaryActionLabel = "İşlem Takibine Git";
    public const string SummaryHref = "/jobs";

    // F4-3: two summaries a day, as the alerts they count have two severities. The jobs that stopped are an ERROR and reach the phone like
    // their own alert would; the ones that only wait are a WARNING and stay in the bell. One summary of both could not do that: a notice
    // rings a phone once, when it is written, so a warning that grew into an error would never have rung.
    public const string SummarySuffix = ":summary";
    private const string WaitingSuffix = ":waiting";
    public static string SummaryKey(string day, bool waiting = false) => $"{KeyPrefix}{day}{(waiting ? WaitingSuffix : "")}{SummarySuffix}";

    /// <summary>What the alerts a summary counts start with: "job-alert:{day}:", or "job-alert:{day}:invoice:" of the invoices' summaries.</summary>
    public static string CountedPrefix(string summaryKey)
    {
        var stem = summaryKey[..^SummarySuffix.Length];
        return (stem.EndsWith(WaitingSuffix, StringComparison.Ordinal) ? stem[..^WaitingSuffix.Length] : stem) + ":";
    }

    // 17 Dec 2026: the invoices' own share of a day, beside DailyCap; the rest of them are counted, by invoice, in a summary of their own.
    public const int InvoiceDailyCap = 10;
    public const string InvoiceSummaryTitle = "Başka Faturaların İşi de Durdu";
    public const string InvoiceWaitingSummaryTitle = "Başka Faturalar da Bekliyor";

    public static string InvoiceSummaryKey(string day, bool waiting = false) => $"{KeyPrefix}{day}:{InvoiceKeyPart.TrimEnd(':')}{(waiting ? WaitingSuffix : "")}{SummarySuffix}";

    public static string InvoiceSummaryMessage(int more, bool waiting = false) =>
        $"Bugün tek tek bildirilen {InvoiceDailyCap} faturanın ardından {(waiting ? $"{more} fatura daha incelemenizi bekliyor" : $"{more} faturanın daha kesimi ya da durum okuması durdu")}; ayrıntılar İşlem Takibi'nde.";

    // The Istanbul day (yyyyMMdd) a key belongs to.
    public static string DayOf(string clientKey) => clientKey.Substring(KeyPrefix.Length, 8);

    public static string SummaryMessage(int more, bool waiting = false) =>
        $"Bugün tek tek bildirilen {DailyCap} işin ardından {more} iş daha {(waiting ? "incelemenizi bekliyor ya da engelli" : "durdu")}; ayrıntılar İşlem Takibi'nde.";

    // Stops that already raise their own notice: a brand list read refused for shrinking (Kuyruk Faz 1B, the
    // "reference-list-shrank:" operational issue waits for the owner's approval). One signal is enough; it would otherwise
    // come back every day, since the next day's read is blocked again until the owner decides.
    public static readonly IReadOnlyList<string> OwnNoticeCodes = ["REFERENCE_LIST_SHRANK"];

    public static string Severity(Kind kind) => kind == Kind.Dead ? PanelNotificationSeverities.Error : PanelNotificationSeverities.Warning;

    public static string Title(Kind kind) => kind switch
    {
        Kind.Dead => "Arka Plan İşi Durdu",
        Kind.ManualReview => "İş İnceleme Bekliyor",
        _ => "İş Bir Gündür Engelli"
    };

    // "Sipariş Çekimi işi denemeleri bittiği için durdu. Neden: …". The store and marketplace are not repeated: the card
    // shows them on its own line (StoreName, PlatformCode). No " · " in it: the bell shows a message up to its first " · ".
    public static string Message(Kind kind, string jobType, string reason, string? dedupKey = null)
    {
        var what = kind switch
        {
            Kind.Dead => "denemeleri bittiği için durdu",
            Kind.ManualReview => "incelemenizi bekliyor",
            _ => "bir günden uzun süredir engelli"
        };
        var text = $"{JobName(jobType, dedupKey)} işi {what}. Neden: {reason.Replace(" · ", ", ", StringComparison.Ordinal).Trim()}";
        return text.Length > 600 ? text[..600] : text;
    }

    // The job's own page in İşlem Takibi (the search finds it by its id, as the bell's other job links do).
    public static string Href(Guid jobId) => $"{JobHref}{jobId:D}";
    private const string JobHref = "/jobs?ara=";

    /// <summary>The job an alert's link opens; null for any other link.</summary>
    public static Guid? JobOf(string href) => href.StartsWith(JobHref, StringComparison.Ordinal) && Guid.TryParse(href.AsSpan(JobHref.Length), out var jobId) ? jobId : null;

    // The reason as İşlem Takibi words it: the code's Turkish text, else the job's own summary, else the code.
    public static string Reason(string? errorCode, string? errorSummary)
    {
        if (errorCode is not null && JobErrorMessages.Messages.TryGetValue(errorCode.Trim(), out var known)) return known;
        var summary = VariantIssueText.Compact(errorSummary?.Trim());
        if (!string.IsNullOrEmpty(summary)) return VariantIssueText.Shorten(summary, 300);
        return string.IsNullOrWhiteSpace(errorCode) ? "Neden kaydedilmedi" : errorCode.Trim();
    }

    public const string FullStockRoundName = "Stok ve Fiyat Kontrolü Turu";

    // The job's Turkish name as İşlem Takibi titles it (features/operations/job-presentation.ts, without the platform).
    // A round of "Stok ve Fiyat Kontrolü" is a STOCK_RECONCILIATION job too; its key tells it from the retry pass.
    public static string JobName(string jobType, string? dedupKey = null)
    {
        var type = jobType.ToUpperInvariant();
        if (type == "STOCK_RECONCILIATION" && dedupKey?.StartsWith(FullStockReconcilePolicy.DedupPrefix, StringComparison.Ordinal) == true) return FullStockRoundName;
        if (Names.TryGetValue(type, out var name)) return name;
        if (type.EndsWith("_REFERENCE_SYNC", StringComparison.Ordinal)) return "Kategori ve Marka Listeleri";
        if (type.EndsWith("_ORDER_RECOVERY_SYNC", StringComparison.Ordinal)) return "Sipariş Geçmişi Taraması";
        if (type.EndsWith("_ORDER_STATUS_SYNC", StringComparison.Ordinal)) return "Açık Sipariş Takibi";
        if (type.EndsWith("_ORDER_INVOICE_RECONCILIATION", StringComparison.Ordinal)) return "Fatura Durumu Takibi";
        if (type.EndsWith("_ORDER_RECONCILIATION", StringComparison.Ordinal)) return "Sipariş Kontrolü";
        if (type.EndsWith("_ORDER_SYNC", StringComparison.Ordinal)) return "Sipariş Çekimi";
        if (type.EndsWith("_WEBHOOK_INGEST", StringComparison.Ordinal)) return "Anlık Sipariş Bildirimi";
        if (type.EndsWith("_RETURN_SYNC", StringComparison.Ordinal)) return "İade Çekimi";
        if (type.EndsWith("_PRODUCT_SYNC", StringComparison.Ordinal)) return "Ürünler";
        if (type.EndsWith("_CONNECTION_TEST", StringComparison.Ordinal)) return "Bağlantı Testi";
        if (type.EndsWith("_FINANCE_SYNC", StringComparison.Ordinal) || type.EndsWith("_SETTLEMENT_SYNC", StringComparison.Ordinal)) return "Hakediş Kayıtları";
        return "Arka Plan";
    }

    private static readonly IReadOnlyDictionary<string, string> Names = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["ORDER_STATUS_SYNC"] = "Açık Sipariş Takibi",
        ["ORDER_RECONCILIATION"] = "Sipariş Kontrolü",
        ["ORDER_INVOICE_RECONCILIATION"] = "Fatura Durumu Takibi",
        ["TRENDYOL_ORDER_CARGO_INFO_RECONCILIATION"] = "Kargo Bilgisi Takibi",
        ["SHIPMENT_ACTION"] = "Paket Durumu Gönderimi",
        ["TRENDYOL_COMMON_LABEL"] = "Kargo Etiketi",
        ["PRODUCT_SYNC"] = "Ürünler",
        ["PRODUCT_CREATE"] = "Ürün Oluşturma",
        ["PRODUCT_UPDATE"] = "Ürün Güncelleme",
        ["PRODUCT_ARCHIVE"] = "Ürün Satış Durumu",
        ["PRODUCT_APPROVAL_RECONCILE"] = "Ürün Onay Durumu",
        ["LISTING_VERIFY"] = "Yayın Kontrolü",
        ["LISTING_LOOKUP"] = "Varyant Arama",
        ["PRICE_INVENTORY_SYNC"] = "Fiyat ve Stok Gönderimi",
        ["STOCK_PROJECTION_DISPATCH"] = "Stok Gönderim Hazırlığı",
        ["STOCK_RECONCILIATION"] = "Bekleyen Stok ve Fiyat Gönderimi",
        ["RETURN_SYNC"] = "İade Çekimi",
        ["RETURN_STATUS_SYNC"] = "Açık İade Takibi",
        ["RETURN_RECONCILIATION"] = "İade Kontrolü",
        ["RETURN_ACTION"] = "İade Kararı",
        ["RETURN_BULK_ACTION"] = "Toplu İade Kararı",
        ["EXTERNAL_EFFECT_RECONCILE"] = "Gönderim Doğrulaması",
        ["MARKETPLACE_QUESTION_SYNC"] = "Müşteri Soruları",
        ["TRENDYOL_FINANCE_SYNC"] = "Cari Hesap Ekstresi",
        ["PAZARAMA_FINANCE_SYNC"] = "Finans Hareketleri",
        ["CATALOG_STRUCTURE_IMPORT"] = "Ürün Yapısı",
        ["INVOICE_SUBMIT"] = "Fatura Kesimi",
        ["INVOICE_RECONCILE"] = "Fatura Durumu",
        ["INVOICE_DOCUMENT_FETCH"] = "Fatura Belgesi",
        ["INVOICE_MARKETPLACE_DELIVERY"] = "Fatura Gönderimi",
        ["MANUAL_ORDER_INVOICE_DELIVERY"] = "Fatura Gönderimi (Elle)",
        ["INVOICE_CANCELLATION"] = "Fatura İptali",
        ["INVOICE_DUE_SCAN"] = "Fatura Süre Takibi",
        ["PRODUCT_MEDIA_ARCHIVE"] = "Görsel Arşivi",
        ["PRODUCT_MEDIA_ARCHIVE_VERIFY"] = "Görsel Arşivi Denetimi",
        ["MARKETPLACE_COMPARISON"] = "Pazaryeri Karşılaştırması",
        ["CONNECTION_FULL_RESET"] = "Bağlantı Tam Sıfırlama",
        ["PANEL_FACTORY_RESET"] = "Panel Verisi Sıfırlama",
        ["TRENDYOL_CAPABILITY_PROBE"] = "Yetki Kontrolü",
        ["EFATURAM_STAGE_CAPABILITY_PROBE"] = "Test Ortamı Yetki Kontrolü",
        ["TRENDYOL_STAGE_TEST_ORDER"] = "Test Siparişi"
    };
}
