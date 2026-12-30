using MarketplaceHub.Domain;

namespace MarketplaceHub.Application;

/// <summary>
/// One invoice of a run as it stands NOW, for the opened notice and Çalışanlar: the end notice keeps what the run came to, while an
/// invoice it could not issue may have been issued since. Outcome: InvoiceRunOutcomes. SettledLater: the run ended without it and it is
/// done by now. Reason and NextStep: the Faturalar row's own words (InvoiceReviewReasonTexts); FirstReason: why the run's own try
/// stopped, only when it was settled later. MarkedAt: the owner marked the problem as solved ("Çözüldü Olarak İşaretle").
/// </summary>
public sealed record BackgroundRunInvoiceView(string Outcome, bool SettledLater, bool DeliveryOnly, decimal? Amount, string? Currency, string? InvoiceNumber, DateTimeOffset? IssuedAt,
    string? Reason, string? NextStep, string? FirstReason, DateTimeOffset? MarkedAt);

public static class InvoiceRunOutcomes
{
    public const string Issuing = "ISSUING";
    public const string AwaitingProvider = "AWAITING_PROVIDER";
    public const string Delivering = "DELIVERING";
    public const string Delivered = "DELIVERED";
    public const string IssuedNotDelivered = "ISSUED_NOT_DELIVERED";
    public const string NotIssued = "NOT_ISSUED";
    public const string BuyerRejected = "BUYER_REJECTED";
    public const string AdjustmentRequired = "ADJUSTMENT_REQUIRED";
    public const string Cancelling = "CANCELLING";
    public const string CancellationRejected = "CANCELLATION_REJECTED";
    public const string Cancelled = "CANCELLED";
    public const string Withdrawn = "WITHDRAWN";
    /// <summary>The record was set aside and the order's invoice is a document added by hand (Manuel Fatura Ekle).</summary>
    public const string ManualDocument = "MANUAL_DOCUMENT";
    /// <summary>Not issued, and the order needs none now (InvoiceNoInvoiceDuePolicy).</summary>
    public const string NoInvoiceDue = "NO_INVOICE_DUE";
    public const string DeliveryUnconfirmed = "DELIVERY_UNCONFIRMED";
    public const string Unknown = "UNKNOWN";

    /// <summary>
    /// The outcome of a stored invoice; status null: the record is gone. A cancellation, a later return and a buyer's rejection have words of
    /// their own here: the run's state counts them with the undelivered ones, which would be untrue of an invoice that had arrived.
    /// </summary>
    public static string Of(InvoiceRunState state, InvoiceStatus? status, string? lastErrorCode) => status switch
    {
        InvoiceStatus.Cancelled => Cancelled,
        InvoiceStatus.CancellationPending => Cancelling,
        InvoiceStatus.CancellationRejected => CancellationRejected,
        InvoiceStatus.AdjustmentRequired => AdjustmentRequired,
        { } known when InvoiceProblemNoticePolicy.IsBuyerRejected(known, lastErrorCode) => BuyerRejected,
        _ => state switch
        {
            InvoiceRunState.Issuing => Issuing,
            InvoiceRunState.AwaitingProvider => AwaitingProvider,
            InvoiceRunState.Delivering => Delivering,
            InvoiceRunState.Delivered => Delivered,
            InvoiceRunState.IssuedNotDelivered => IssuedNotDelivered,
            InvoiceRunState.NotIssued => NotIssued,
            InvoiceRunState.Withdrawn => Withdrawn,
            InvoiceRunState.IssuedUnsettled => DeliveryUnconfirmed,
            _ => Unknown
        }
    };

    /// <summary>Why and what to do for an outcome without a problem state (InvoiceProblemNoticePolicy.Classify gives none); null: the outcome says it all.</summary>
    public static (string Reason, string NextStep)? Plain(string outcome, string? lastErrorCode) => outcome switch
    {
        NotIssued when lastErrorCode == InvoiceProblemNoticePolicy.OperatorConfirmedNoRemoteInvoiceCode =>
            ("Faturanın E-Faturam'da olmadığını siz onayladınız; sipariş şu an faturasız.", "Faturalar sayfasında önizlemeyi onaylayarak faturayı yeniden kesin."),
        NotIssued => ("Fatura kesilmedi; sipariş şu an faturasız.", "Faturalar sayfasında inceleyin."),
        Withdrawn => ("Fatura kaydı iptal edildi; sipariş şu an faturasız.", "Fatura gerekiyorsa Faturalar sayfasından yeniden kesin."),
        CancellationRejected => ("E-Faturam faturanın iptal isteğini reddetti; fatura geçerliliğini koruyor.",
            "Fatura ayrıntısındaki E-Arşiv İptalini Yeniden İste ile yeniden isteyin ya da iade faturasını E-Faturam portalında düzenleyin."),
        DeliveryUnconfirmed => ("Fatura kesildi; pazaryerine iletildiği doğrulanamadı.", "Pazaryerinin satıcı panelinde faturaya bakın; yeni fatura kesilmez."),
        Unknown => ("Fatura işlemi sonuçlanmadı; kesilip kesilmediği bilinmiyor.", "E-Faturam portalında ve Faturalar sayfasında inceleyin."),
        _ => null
    };

    /// <summary>
    /// Why the first try of an invoice settled since had stopped: the reason's first sentence. What follows it tells what to do then
    /// ("oluşmadıysa yeniden gönderebilirsiniz"), which is no longer true of an issued invoice. "T.C. kimlik" ends no sentence.
    /// </summary>
    public static string FirstTry(string reason)
    {
        for (var end = reason.IndexOf(". ", StringComparison.Ordinal); end > 0; end = reason.IndexOf(". ", end + 1, StringComparison.Ordinal))
            if (!char.IsUpper(reason[end - 1])) return reason[..(end + 1)];
        return reason;
    }

    /// <summary>Why nothing is left to do for an invoice that was not issued, or was set aside.</summary>
    public static string? Settled(string outcome, NoInvoiceDueKind due) => outcome switch
    {
        ManualDocument => "Panelin fatura kaydı kenara alındı; siparişin faturası artık elle eklenen belge.",
        NoInvoiceDue => due == NoInvoiceDueKind.Returned ? "Siparişin bütün ürünleri iade edildi; fatura kesilmedi, kesilmesi de gerekmiyor." : "Siparişin bütün ürünleri iptal edildi; fatura kesilmedi, kesilmesi de gerekmiyor.",
        _ => null
    };
}
