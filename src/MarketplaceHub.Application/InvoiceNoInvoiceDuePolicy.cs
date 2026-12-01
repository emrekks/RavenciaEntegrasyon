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
/// holds). The Faturalar "İptal ve İade" tab lists exactly these rows, its count counts them, and İncelenecekler, its red
/// card and the bell leave them out. A partly cancelled or returned order is not one of them (its invoice covers the units
/// kept, owner's rule of 5 Nov 2026), and neither is an order whose invoice was issued before everything came back (that
/// is the İADE / cancellation question, still in İncelenecekler).
///
/// Issuing one anyway needs the owner's explicit acknowledgement on the request (the warning "Bu Sipariş İçin Fatura
/// Gerekmiyor"): a fully returned order is then invoiced for the whole sale; a fully cancelled order cannot be invoiced at
/// all, it has no unit left to invoice. Nothing automatic ever issues these.
/// </summary>
public static class InvoiceNoInvoiceDuePolicy
{
    public const string ReturnedCode = InvoiceSaleReturnPolicy.FullyReturnedCode;
    public const string CancelledCode = "INVOICE_ORDER_FULLY_CANCELLED";
    public const string CancelledMessage = "Siparişin bütün ürünleri iptal edildi; faturalanacak ürün kalmadığı için satış faturası kesilmez.";

    // The row labels the Faturalar lists show for them (status-labels.ts reads the same values).
    public const string ReturnedLabel = "IADE_EDILDI_FATURA_KESILMEZ";
    public const string CancelledLabel = "IPTAL_EDILDI_FATURA_KESILMEZ";

    // The Faturalar tab ("İptal ve İade") and the wire value of a kind.
    public const string Tab = "CANCELLED_RETURNED";

    public static string? Wire(NoInvoiceDueKind kind) => kind switch
    {
        NoInvoiceDueKind.Cancelled => "CANCELLED",
        NoInvoiceDueKind.Returned => "RETURNED",
        _ => null
    };

    public static string? Label(NoInvoiceDueKind kind) => kind switch
    {
        NoInvoiceDueKind.Cancelled => CancelledLabel,
        NoInvoiceDueKind.Returned => ReturnedLabel,
        _ => null
    };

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
    /// shows an invoice on the order or the seller marked one uploaded by hand.
    /// </summary>
    public static bool NothingIssued(InvoiceStatus? invoiceStatus, string? externalReference, string? invoiceNumber, bool provenNotIssued, bool marketplaceHoldsInvoice)
    {
        if (marketplaceHoldsInvoice) return false;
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
