namespace MarketplaceHub.Application;

public enum InvoiceReturnScope
{
    None,
    // Some of the invoiced goods were returned: the invoice stays and is still delivered; the returned lines need a
    // return document ("İade Belgesi Gerekli").
    Partial,
    // Every invoiced line was returned in full: the invoice is adjusted as before (AdjustmentRequired, then the e-Arşiv
    // cancellation after review), and its delivery stops. The panel never issues a return invoice (owner, 6 Nov 2026).
    Full
}

/// <summary>
/// How much of an issued sale invoice came back through approved returns (owner's rule of 5 Nov 2026): a partial
/// return never blocks the invoice's delivery nor forces a cancellation; it is a separate "to do" on the invoice.
/// </summary>
public static class InvoiceReturnAdjustmentPolicy
{
    public const string ReturnDocumentRequiredCode = "INVOICE_RETURN_DOCUMENT_REQUIRED";

    /// <param name="invoicedQuantities">The invoice's quantity per order line (its lines that name one).</param>
    /// <param name="returnedQuantities">The approved returned quantity per order line.</param>
    /// <param name="hasUnmappedLines">The invoice has lines that name no order line: it is never judged returned in full.</param>
    public static InvoiceReturnScope Classify(IReadOnlyDictionary<Guid, decimal> invoicedQuantities, IReadOnlyDictionary<Guid, decimal> returnedQuantities, bool hasUnmappedLines = false)
    {
        var invoiced = invoicedQuantities.Where(line => line.Value > 0).ToList();
        if (invoiced.Count == 0) return InvoiceReturnScope.None;
        var anyReturned = invoiced.Any(line => returnedQuantities.GetValueOrDefault(line.Key) > 0);
        if (!anyReturned) return InvoiceReturnScope.None;
        return !hasUnmappedLines && invoiced.All(line => returnedQuantities.GetValueOrDefault(line.Key) >= line.Value)
            ? InvoiceReturnScope.Full
            : InvoiceReturnScope.Partial;
    }

    /// <summary>
    /// The units of an invoice line the order no longer sells: what the invoice holds beyond what the customer still keeps (ordered
    /// less cancelled less returned, InvoiceSaleReturns.ReturnedUnitsAsync), never more than it holds. Scan D-1 (13 Nov 2026): a line
    /// cancelled in part after issuing, or a return the marketplace recorded without an approved claim, left the invoice unflagged.
    /// Units cancelled or returned BEFORE the invoice are not on it (InvoiceSaleReturns.Plan) and take nothing off it (16 Dec 2026: 1 of
    /// 2 returned, then the other one invoiced, read as returned in full).
    /// </summary>
    /// <param name="ofOnePackage">An old invoice of one package (Invoice.PackageId): it never held the line's units in the order's other
    /// packages, so they say nothing about an earlier return, and every returned unit counts against it.</param>
    public static decimal RemovedUnits(decimal invoicedQuantity, decimal orderedQuantity, decimal cancelledQuantity, decimal returnedQuantity, bool ofOnePackage = false)
    {
        if (invoicedQuantity <= 0) return 0;
        var ordered = Math.Max(0, orderedQuantity - Math.Max(0, cancelledQuantity));
        var returned = Math.Max(0, returnedQuantity);
        if (ofOnePackage) return Math.Min(invoicedQuantity, Math.Max(0, invoicedQuantity - ordered) + returned);
        return Math.Max(0, invoicedQuantity - Math.Max(0, ordered - returned));
    }

    /// <summary>The cancelled-after-issue part of RemovedUnits.</summary>
    public static decimal CancelledAfterIssue(decimal invoicedQuantity, decimal orderedQuantity, decimal cancelledQuantity) =>
        invoicedQuantity <= 0 ? 0 : Math.Min(invoicedQuantity, Math.Max(0, invoicedQuantity - Math.Max(0, orderedQuantity - Math.Max(0, cancelledQuantity))));
}
