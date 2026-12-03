namespace MarketplaceHub.Application;

// No cargo label before the invoice (scan 2 Dec 2026, SK-1): a micro-export order (its export invoice first) and an order
// whose export state the one rule cannot tell (MicroExportRule, Unknown: its invoice waits for the owner's review) get no
// common-label job and are not marked as label printed while their invoice still has to be issued. The same condition as
// the order screen's (order-page-helpers.tsx labelBlockedByInvoiceReason): the invoice label is one of the four "invoice
// still to come" states, and the order is a micro export or of unknown export state. A domestic order is never held.
public static class LabelInvoiceGatePolicy
{
    public const string Code = "LABEL_BLOCKED_BY_INVOICE";
    public const string MicroExportText = "Mikro ihracat faturası kesilmeden kargo etiketi yazdırılamaz.";
    public const string UnknownExportText = "Siparişin ihracat durumu belirlenemedi; fatura incelenmeden kargo etiketi yazdırılamaz.";

    public static readonly IReadOnlyList<string> PendingInvoiceStatuses = ["FATURA_BEKLIYOR", "FATURA_INCELENECEK", "FATURA_REDDEDILDI", "FATURA_ISLENIYOR"];

    public static bool IsInvoicePending(string? invoiceStatus) => invoiceStatus is not null && PendingInvoiceStatuses.Contains(invoiceStatus.Trim());

    // Null: the label may be printed.
    public static string? BlockReason(string? invoiceStatus, MicroExportState exportState)
    {
        if (!IsInvoicePending(invoiceStatus)) return null;
        return exportState switch
        {
            MicroExportState.MicroExport => MicroExportText,
            MicroExportState.Unknown => UnknownExportText,
            _ => null
        };
    }
}

// A bulk print's record (POST /orders/label-printed): the orders whose labels were printed together, at most Maximum.
public sealed record LabelsPrintedCommand(IReadOnlyList<Guid>? OrderIds)
{
    public const int Maximum = 500;
}

// Marked: the orders now carrying the print (marked before or now); Refused: those the server holds (LabelInvoiceGatePolicy),
// each with its code and reason. An order the tenant does not have is in neither.
public sealed record LabelsPrintedResult(int Marked, IReadOnlyList<LabelPrintRefusal> Refused);

public sealed record LabelPrintRefusal(Guid OrderId, string Code, string Message);
