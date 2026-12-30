using MarketplaceHub.Domain;
using State = MarketplaceHub.Application.InvoiceProblemNoticePolicy.State;

namespace MarketplaceHub.Application;

// Faturalar › İncelenecekler (owner, 29 Nov 2026: "nedenini açıkça söylemiyor"): the row's explanation card, in plain
// Turkish, of why the row is in the tab (from what the stored data proves) and what the owner does about it. The row's one
// line (the short reason, also the tab's "Fatura Durumu" option) is the web's reviewReasonLabel (invoice-review-copy.ts);
// for a problem state the "why" is the bell notice's own sentence (InvoiceProblemNoticePolicy.Why), so the two cannot drift.
// Only an action the row really offers is named. Never a raw code: an unknown code reads "Ayrıntılar fatura kaydında."
public static class InvoiceReviewReasonTexts
{
    private const string Mark = "Çözüldü Olarak İşaretle";

    private const string CancelEArchive = "faturayı fatura ayrıntısındaki E-Arşiv İptal İsteği Gönder ile panelden iptal edin.";
    private const string EInvoiceWayOut = "e-Fatura panelden iptal edilmez; mevzuata uygun itiraz/iptal sürecini elle yürütün ya da iade faturasını E-Faturam portalında düzenleyin";

    // Said after the row's own explanation when its order also has a set-aside invoice that turned up at E-Faturam.
    private const string AlsoOldInvoice = " Ayrıca bu siparişin eski faturası da E-Faturam'da kesilmiş görünüyor; fazla olanı portalda iptal edin.";

    /// <summary>
    /// The explanation of a reason; null for none. canResend: the row's menu offers "Tekrar Gönder". replacedInvoiceFound: the
    /// order's old invoice was found too (InvoiceReviewPolicy.ReplacedInvoiceFound), whatever the row's own reason is. canUseOldInvoice:
    /// the row's menu offers "Eski Faturayı Kullan". newInvoiceMayExist: the new invoice's own earlier send may have issued it. invoiceType: the document's type, when known.
    /// </summary>
    public static string? Help(string? reason, InvoiceStatus? status, string? lastErrorCode, string? externalReference, bool canResend, bool replacedInvoiceFound = false, bool canUseOldInvoice = true,
        bool newInvoiceMayExist = false, string? invoiceType = null) =>
        OwnHelp(reason, status, lastErrorCode, externalReference, canResend, canUseOldInvoice, newInvoiceMayExist, invoiceType) is { } own
            ? replacedInvoiceFound && reason != InvoiceReviewPolicy.ReplacedInvoiceFound && lastErrorCode != InvoiceReplacedDraftPolicy.FoundCode ? own + AlsoOldInvoice : own
            : null;

    private static string? OwnHelp(string? reason, InvoiceStatus? status, string? lastErrorCode, string? externalReference, bool canResend, bool canUseOldInvoice, bool newInvoiceMayExist,
        string? invoiceType)
    {
        if (reason is null) return null;
        foreach (var state in Enum.GetValues<State>())
        {
            if (InvoiceProblemNoticePolicy.StateCode(state) != reason || status is not { } invoiceStatus) continue;
            var (why, next) = Problem(state, invoiceStatus, lastErrorCode, externalReference, canResend, canUseOldInvoice, newInvoiceMayExist, invoiceType);
            return $"{why} Ne yapmalı: {next}";
        }
        return reason switch
        {
            InvoiceReviewPolicy.ShopifyUnconfirmed =>
                "Shopify siparişi: panelden bu sipariş için fatura kesilmedi ve kayıtlı bir fatura bağlantımız yok; bu yüzden panel siparişin faturalanıp faturalanmadığını bilemiyor. "
                + $"Ne yapmalı: faturayı başka bir yerde kestiyseniz {Mark}'yi seçin; kesmediyseniz İşlemler menüsündeki Fatura Oluştur ile kesin.",
            // "fully-returned" is no review reason since 1 Dec 2026: such an order is in "İptal ve İade" (InvoiceNoInvoiceDuePolicy).
            InvoiceReviewPolicy.ReturnDocument =>
                "Fatura kesildikten sonra siparişin bazı ürünleri iade edildi; kesilen fatura geçerli kalır, iade edilen ürünler için ayrı bir iade belgesi gerekir. "
                + $"Ne yapmalı: iade belgesini E-Faturam portalında düzenleyin, ardından {Mark}'yi seçin.",
            InvoiceReviewPolicy.ReplacedInvoiceFound =>
                "Bu siparişin eski faturası da E-Faturam'da kesilmiş görünüyor; sipariş için iki geçerli fatura olabilir. "
                + $"Ne yapmalı: E-Faturam portalında iki faturayı karşılaştırın ve fazla olanı iptal edin. Panel eski faturanın iptalini günlük kontrolde görünce bu uyarı kalkar; başka türlü çözdüyseniz {Mark}'yi seçin.",
            _ => null
        };
    }

    /// <summary>The explanation of a problem state in its two parts, why and what to do (the second starts in lower case).</summary>
    public static (string Why, string Next) Problem(State state, InvoiceStatus status, string? lastErrorCode, string? externalReference, bool canResend, bool canUseOldInvoice, bool newInvoiceMayExist, string? invoiceType) =>
        (Sentence(InvoiceProblemNoticePolicy.Why(state, status, lastErrorCode, externalReference, PlainReason(lastErrorCode))),
            Next(state, lastErrorCode, canResend, canUseOldInvoice, newInvoiceMayExist, invoiceType));

    private static string Next(State state, string? lastErrorCode, bool canResend, bool canUseOldInvoice, bool newInvoiceMayExist, string? invoiceType) => state switch
    {
        State.DeliveryFailed when InvoiceMarketplaceAutoDeliveryPolicy.IsSkipCode(lastErrorCode) =>
            $"nedeni giderin. Sorun fatura tarihinden sonraki {(int)InvoiceMarketplaceAutoDeliveryPolicy.NeverQueuedRecoveryWindow.TotalDays} gün içinde giderilirse fatura kendiliğinden iletilir; daha sonra giderilirse elle göndermeniz gerekir. Yeni fatura kesilmez.",
        State.DeliveryFailed =>
            $"pazaryerinin satıcı panelinde faturaya bakın. Orada görüyorsanız {Mark}'yi seçin{(canResend ? "; yoksa İşlemler menüsündeki Tekrar Gönder ile yeniden iletin" : "")}. Yeni fatura kesilmez.",
        State.RetriesStopped =>
            $"pazaryerinin satıcı panelinde faturaya bakın. Orada görüyorsanız {Mark}'yi seçin{(canResend ? "; yoksa İşlemler menüsündeki Tekrar Gönder ile iletin" : "; yoksa nedenini giderin")}.",
        // The new invoice was sent once too and its result is not known either: which of the two stands is not the panel's guess.
        State.ResultUnknown when lastErrorCode == InvoiceReplacedDraftPolicy.FoundCode && newInvoiceMayExist =>
            "yeni fatura da gönderilmiş olabilir; önce E-Faturam portalında iki faturaya bakın. Fazla olanı portalda iptal edin, sonra Tekrar Dene'yi seçin. Eski fatura iptal görünmeden yenisi gönderilmez.",
        // The old invoice is no longer the one found (cancelled since): nothing to use, the panel reads it again before the send.
        State.ResultUnknown when lastErrorCode == InvoiceReplacedDraftPolicy.FoundCode && !canUseOldInvoice =>
            "Tekrar Dene'yi seçin; panel göndermeden önce eski faturaya yeniden bakar. Eski fatura iptal görünmeden yenisi gönderilmez.",
        State.ResultUnknown when lastErrorCode == InvoiceReplacedDraftPolicy.FoundCode =>
            "eski fatura işinizi görüyorsa İşlemler menüsündeki Eski Faturayı Kullan'ı seçin; geçersizse E-Faturam portalında iptal edip Tekrar Dene'yi seçin. Eski fatura iptal görünmeden yenisi gönderilmez.",
        State.ResultUnknown when lastErrorCode == InvoiceReplacedDraftPolicy.UnreadCode =>
            "birkaç dakika sonra Tekrar Dene'yi seçin; panel eski faturaya yeniden bakar.",
        State.ResultUnknown when lastErrorCode == InvoiceReplacedDraftPolicy.SearchRequiredCode =>
            "E-Faturam portalında sipariş numarasıyla arayın. Fatura yoksa İşlemler menüsündeki “Sağlayıcıda Fatura Yok, Yeniden Gönder”i, ardından Tekrar Dene'yi seçin.",
        State.ResultUnknown when lastErrorCode == InvoiceSubmissionOutcomePolicy.InsufficientCreditCode =>
            "E-Faturam portalında faturayı arayın. Yoksa hesabınıza kontör yükleyip Tekrar Dene'yi seçin.",
        State.ResultUnknown =>
            $"E-Faturam portalında faturayı arayın. Kesilmişse {Mark}'yi seçin; kesilmemişse yeniden gönderim yalnız sizin onayınızla açılır.",
        State.ReviewRequired =>
            $"faturayı ve nedenini kontrol edin; gerekeni yaptıysanız {Mark}'yi seçin. Yeni fatura kesilmez.",
        // The panel cancels an e-Arşiv only (InvoiceJobCommands.AllowedActions: CANCEL, the invoice page's button). An e-Fatura reads as
        // on its own page (invoice-failure-reasons.ts adjustmentRequiredText); an unknown type gets both ways.
        State.AdjustmentRequired => invoiceType?.Trim().ToUpperInvariant() switch
        {
            "EARSIVFATURA" => $"{CancelEArchive} Bu düğme görünmüyorsa E-Faturam portalında faturayı iptal edin ya da iade faturasını düzenleyin, ardından {Mark}'yi seçin.",
            "TEMELFATURA" or "TICARIFATURA" => $"{EInvoiceWayOut}, ardından {Mark}'yi seçin.",
            _ => $"belge e-Arşiv ise {CancelEArchive} {EInvoiceWayOut}, ardından {Mark}'yi seçin."
        },
        State.CreationRefused when lastErrorCode == InvoiceProblemNoticePolicy.BuyerRejectedCode =>
            char.ToLower(InvoiceProblemNoticePolicy.BuyerRejectedNext[0], System.Globalization.CultureInfo.GetCultureInfo("tr-TR")) + InvoiceProblemNoticePolicy.BuyerRejectedNext[1..],
        _ =>
            "nedenini düzeltin, ardından İşlemler menüsünden faturayı yeniden deneyin."
    };

    // The reasons table's sentence, never the bare code of an unknown one.
    private static string PlainReason(string? code) =>
        InvoiceProblemNoticePolicy.Reasons.TryGetValue(code?.Trim() ?? string.Empty, out var text) ? text : "Ayrıntılar fatura kaydında.";

    private static string Sentence(string text) => text.Length == 0 ? text : char.ToUpper(text[0], System.Globalization.CultureInfo.GetCultureInfo("tr-TR")) + text[1..];
}
