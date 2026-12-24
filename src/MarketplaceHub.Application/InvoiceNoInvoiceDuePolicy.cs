using MarketplaceHub.Domain;

namespace MarketplaceHub.Application;

/// <summary>Why no sale invoice is due for an order: every unit cancelled, or every unit returned before it was invoiced.</summary>
public enum NoInvoiceDueKind
{
    None,
    Cancelled,
    Returned
}

/// <summary>
/// Owner's rule of 1 Dec 2026: "Tüm ürünler iptal edildiyse veya iade edildiyse ve fatura kesilmediyse İncelenecekler'e
/// girmesin. Faturayı da kestirmeden önce uyarsın." and "İptal ve İade siparişler sekmesi yap, onları oraya koy".
///
/// The panel's one definition of an order that needs no sale invoice: every line cancelled (the order cancelled, no current
/// package left that is not cancelled, or every line's ordered quantity cancelled), or every unit still ordered returned
/// (InvoiceSaleReturnPolicy, from the stored return evidence only: an unknown return state is no return), AND no invoice
/// issued or on its way (none at all, or one proven never created at the provider, and no invoice the marketplace already
/// holds). İncelenecekler, its red card and the bell leave these out (NeedsNoInvoice).
///
/// Owner, 1 Dec 2026 evening ("İptaller ve İadeler ayrı kategoriler altında yönetilmelidir"), the Faturalar classes:
/// - İptaller (CancelledTab): every order whose every line is cancelled (OrderKind Cancelled), invoiced or not.
/// - İadeler (ReturnsTab): an order with an invoice (issued, or one the marketplace holds) and returned units, chip
///   "Tam İade" / "Kısmi İade"; and an order the owner moved there by hand (InvoiceReturnMove).
/// - A returned order with no invoice stays in Fatura Bekliyor with the chip "Tam İptal" / "Kısmi İptal" (without an
///   invoice a return is a cancellation of the sale). A partly cancelled order stays there too, its cancelled lines shown
///   struck through and left out of every amount (InvoiceSaleReturnPolicy.WithoutCancelledUnits).
///
/// Issuing a fully cancelled or fully returned order needs the owner's explicit acknowledgement on the request (the warning
/// "Bu Sipariş İçin Fatura Gerekmiyor"): the invoice then covers the whole original sale (every line at its ordered quantity,
/// the order's own totals). Nothing automatic ever issues these. Owner, 23 Dec 2026: an order whose every package was cancelled
/// is never invoiced, acknowledged or not (InvoiceNoInvoiceDueReader.EveryPackageCancelledAsync).
/// </summary>
public static class InvoiceNoInvoiceDuePolicy
{
    public const string ReturnedCode = InvoiceSaleReturnPolicy.FullyReturnedCode;
    public const string CancelledCode = "INVOICE_ORDER_FULLY_CANCELLED";
    public const string CancelledMessage = "Siparişin bütün ürünleri iptal edildi; yine de fatura kesmek için uyarıyı onaylamanız gerekir.";

    // The same code when every package was cancelled (InvoiceNoInvoiceDueReader.EveryPackageCancelledAsync): no way on is offered.
    public const string CancelledForGoodMessage = "Sipariş iptal edildi; iptal edilen siparişe fatura kesilmez.";
    // What the stored code says for either kind.
    public const string CancelledReason = "Siparişin bütün ürünleri iptal edildi. Fatura kesilmedi.";

    // The row label of a fully cancelled order with nothing issued (status-labels.ts reads the same value). A returned order
    // keeps its own label in Fatura Bekliyor and says what happened in its chip (ReturnChip).
    public const string CancelledLabel = "IPTAL_EDILDI";

    // The Faturalar tabs; LegacyTab is the single "İptal ve İade" tab of the afternoon of 1 Dec 2026 (old links open İptaller).
    public const string CancelledTab = "CANCELLED";
    public const string ReturnsTab = "RETURNS";
    public const string LegacyTab = "CANCELLED_RETURNED";

    /// <summary>
    /// The row's return chip: "TAM_IADE" / "KISMI_IADE" with an invoice, "TAM_IPTAL" / "KISMI_IPTAL" with none proven issued;
    /// null without returned units or while it is not known whether an invoice exists (never inferred).
    /// </summary>
    public static string? ReturnChip(InvoiceSaleReturnScope scope, bool hasInvoice, bool nothingIssued) => scope switch
    {
        InvoiceSaleReturnScope.None => null,
        _ when hasInvoice => scope == InvoiceSaleReturnScope.Full ? "TAM_IADE" : "KISMI_IADE",
        _ when nothingIssued => scope == InvoiceSaleReturnScope.Full ? "TAM_IPTAL" : "KISMI_IPTAL",
        _ => null
    };

    /// <summary>"Fatura Durumu" filter values for the return chips: "CHIP:TAM_IPTAL" lists the rows whose chip is TAM_IPTAL.</summary>
    public const string ReturnChipFilterPrefix = "CHIP:";

    public static string ReturnChipFilter(string chip) => ReturnChipFilterPrefix + chip;

    /// <summary>In İadeler: returned units and an invoice, or the owner's hand move.</summary>
    public static bool InReturns(InvoiceSaleReturnScope scope, bool hasInvoice, bool movedByHand) =>
        movedByHand || scope != InvoiceSaleReturnScope.None && hasInvoice;

    public static string? Wire(NoInvoiceDueKind kind) => kind switch
    {
        NoInvoiceDueKind.Cancelled => "CANCELLED",
        NoInvoiceDueKind.Returned => "RETURNED",
        _ => null
    };

    /// <summary>The order has an invoice: one issued at the provider (its reference or number stored), or one the marketplace
    /// shows / the seller marked uploaded. An invoice in flight or of unknown outcome is not one (and not "none" either).</summary>
    public static bool HasInvoice(string? externalReference, string? invoiceNumber, bool marketplaceHoldsInvoice) =>
        marketplaceHoldsInvoice || !string.IsNullOrWhiteSpace(externalReference) || !string.IsNullOrWhiteSpace(invoiceNumber);

    /// <summary>What the order's lines and packages say, before looking at any invoice.</summary>
    /// <param name="orderStatus">The order's derived status.</param>
    /// <param name="hasCurrentActivePackage">A current package of the order that is not cancelled exists.</param>
    /// <param name="lines">The order's lines with their units still ordered and returned (InvoiceSaleReturns.Units).</param>
    public static NoInvoiceDueKind OrderKind(string? orderStatus, bool hasCurrentActivePackage, IReadOnlyCollection<InvoiceLineUnits> lines) =>
        OrderKind(orderStatus, hasCurrentActivePackage, lines.Count > 0 && lines.All(line => line.ActiveQuantity <= 0), InvoiceSaleReturnPolicy.Classify(lines));

    /// <summary>The same rule from its parts: everyLineCancelled (the order has lines and none is still ordered) and the
    /// order's return scope (InvoiceSaleReturnPolicy.Classify of its lines).</summary>
    public static NoInvoiceDueKind OrderKind(string? orderStatus, bool hasCurrentActivePackage, bool everyLineCancelled, InvoiceSaleReturnScope returnScope)
    {
        if (!DashboardMetricPolicy.IsInvoiceEligibleOrder(orderStatus) || !hasCurrentActivePackage || everyLineCancelled)
            return NoInvoiceDueKind.Cancelled;
        return returnScope == InvoiceSaleReturnScope.Full ? NoInvoiceDueKind.Returned : NoInvoiceDueKind.None;
    }

    /// <summary>
    /// No invoice issued and none on its way. invoiceStatus null: no sale invoice record. provenNotIssued: the stored code
    /// proves the provider created nothing (InvoiceProblemNotices.ProvenNotIssued). marketplaceHoldsInvoice: the marketplace
    /// shows an invoice on the order or the seller marked one uploaded by hand. mayStillExist: an earlier send may have issued it, whatever
    /// the record's last code says (InvoiceProblemNotices.MayStillExist).
    /// </summary>
    public static bool NothingIssued(InvoiceStatus? invoiceStatus, string? externalReference, string? invoiceNumber, bool provenNotIssued, bool marketplaceHoldsInvoice, bool mayStillExist = false)
    {
        if (marketplaceHoldsInvoice || mayStillExist) return false;
        if (invoiceStatus is not { } status) return true;
        if (!string.IsNullOrWhiteSpace(externalReference) || !string.IsNullOrWhiteSpace(invoiceNumber)) return false;
        return status switch
        {
            InvoiceStatus.Draft or InvoiceStatus.Ready or InvoiceStatus.ValidationFailed or InvoiceStatus.Rejected or InvoiceStatus.CancelledLocal => true,
            // Stopped before the provider, or a review whose code proves nothing was created; anything else may be in flight.
            InvoiceStatus.Submitting or InvoiceStatus.ManualReview => provenNotIssued,
            _ => false
        };
    }

    public static NoInvoiceDueKind Kind(NoInvoiceDueKind orderKind, bool nothingIssued) => nothingIssued ? orderKind : NoInvoiceDueKind.None;

    /// <summary>A refusal that stopped an invoice because its order needs none (no problem for the bell or İncelenecekler).</summary>
    public static bool IsNoInvoiceDueCode(string? code) => code?.Trim() is ReturnedCode or CancelledCode;
}
