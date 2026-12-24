using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// The order list's "Fatura Türü" filter (moved from OrderQueryService, 23 Dec 2026).
internal static class OrderBuyerTypeFilter
{
    internal static IQueryable<Order> ApplyInvoiceTypeFilter(IQueryable<Order> query, OrderListQuery options)
    {
        var invoiceType = options.InvoiceType?.Trim().ToUpperInvariant();
        // The buyer kind stored on the order by the invoice's own rule (OrderBuyerTypes), the value the row label shows:
        // Kurumsal is every corporate buyer, "Kurumsal (Vergi No Yok)" one without a tax number and "Kurumsal (Vergi No
        // Belirsiz)" one whose tax number was sent but cannot be used. An order the backfill has not reached yet (BuyerType
        // null, minutes after the column is cleared) matches no kind.
        if (invoiceType == "KURUMSAL")
            query = query.Where(x => x.BuyerType == OrderBuyerTypeView.Corporate || x.BuyerType == OrderBuyerTypeView.CorporateTaxIdMissing
                || x.BuyerType == OrderBuyerTypeView.CorporateTaxIdUnclear);
        else if (invoiceType == "KURUMSAL_VERGI_NO_YOK")
            query = query.Where(x => x.BuyerType == OrderBuyerTypeView.CorporateTaxIdMissing);
        else if (invoiceType == "KURUMSAL_VERGI_NO_BELIRSIZ")
            query = query.Where(x => x.BuyerType == OrderBuyerTypeView.CorporateTaxIdUnclear);
        else if (invoiceType == "BIREYSEL")
            query = query.Where(x => x.BuyerType == OrderBuyerTypeView.Individual);
        return query;
    }
}
