using MarketplaceHub.Domain;

namespace MarketplaceHub.Application;

// The bell's words for a Hepsiburada exchange whose delivered invoice could not be sent again (owner, 25 Dec 2026): one more state of the
// invoice problem notices (InvoiceProblemNoticePolicy: its key prefix, severities, action and closed title). It is not one of
// InvoiceProblemNoticePolicy.State: those are read from the invoice's own row, and this invoice stays delivered (Completed); what waits
// is the claim's record (ExchangeInvoiceResendPolicy.IssueKey). The order is the card's subject row, so no text names it.
public static class ExchangeInvoiceResendNoticeTexts
{
    public const string StateCode = "exchange-resend";

    // invoice-problem:{invoice}:exchange-resend:{claim}:{n}: the invoice first, so a stopped job of the invoice is not alerted beside
    // it (JobFailureAlerts); the claim, so two claims of one order never close each other's notice.
    public static string KeyStem(Guid invoiceId, Guid claimId) => $"{InvoiceProblemNoticePolicy.KeyPrefix}{invoiceId:N}{ClaimPart(claimId)}";

    public static string ClaimPart(Guid claimId) => $":{StateCode}:{claimId:N}:";

    // Refused or without an answer: an error. Not sent because the package is not known: a warning, as InvoiceProblemNoticePolicy.Severity
    // reads a skipped delivery. The closed delivery switch rings nothing (the owner's setting).
    public static string Severity(string code) => code == ExchangeInvoiceResendPolicy.FailedCode ? PanelNotificationSeverities.Error : PanelNotificationSeverities.Warning;

    public static string Title(string code) => code == ExchangeInvoiceResendPolicy.FailedCode ? "Değişim Faturası Yeniden Gönderilemedi" : "Değişim Faturası Yeniden Gönderilmedi";

    public static string Message(string code) => code == ExchangeInvoiceResendPolicy.PackageUnknownCode
        ? "İade değişimle kapandı ama mevcut faturanın hangi pakete yeniden gönderileceği bilinmiyor; fatura gönderilmedi. Hepsiburada panelinden kontrol edin; ayrıntı Sorunlar'da."
        : "İade değişimle kapandı ama mevcut fatura Hepsiburada'ya yeniden gönderilemedi. Neden Sorunlar'da yazar; iş İşlem Takibi'nden Manuel Yeniden Dene ile yeniden gönderilebilir, yeni fatura kesilmez.";

    // code: the record's. Sent; no longer due; no problem any more (only the switch is off); or only queued again (what stood in its way
    // is gone, its result is not known yet).
    public static InvoiceProblemNoticePolicy.Closing Closing(string code) => code switch
    {
        ExchangeInvoiceResendPolicy.ResentCode =>
            new(InvoiceProblemNoticePolicy.ResolvedTitle, "Değişimle kapanan iadenin mevcut faturası Hepsiburada'ya yeniden gönderildi.", PanelNotificationSeverities.Success),
        ExchangeInvoiceResendPolicy.NoLongerDueCode =>
            new("Fatura Gönderimi Artık Gerekmiyor", "İadenin, faturanın ya da siparişin durumu değişti; faturanın Hepsiburada'ya yeniden gönderilmesi artık gerekmiyor.", PanelNotificationSeverities.Info),
        ExchangeInvoiceResendPolicy.DeliveryDisabledCode =>
            new("Fatura İletme Kapalı", "Değişimle kapanan iadenin faturasının paketi artık biliniyor; pazaryerine fatura iletme kapalı olduğu için fatura gönderilmedi.", PanelNotificationSeverities.Info),
        _ => new("Fatura Yeniden Gönderime Alındı", "Değişimle kapanan iadenin mevcut faturası Hepsiburada'ya yeniden gönderilmek üzere sıraya alındı.", PanelNotificationSeverities.Info)
    };
}
