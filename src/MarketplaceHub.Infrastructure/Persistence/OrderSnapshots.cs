using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// ARC-002 (big job 7, F3/F4): the one place an order's customer, shipment address and invoice address snapshots are written on a
// tracked order. The columns derived from them (BuyerType, the customer search name with its stamp) follow the snapshot in the same
// call, so no SaveChanges hook has to find the change in the tracker: AppDbContext only checks that they agree
// (OrderBuyerTypes.Check, OrderCustomerSearchNames.Check). OrderSnapshotWriterArchitectureTests fails when another file assigns a snapshot of an order.
internal static class OrderSnapshots
{
    // Sets the snapshots that are given (null: left as they are) and really differ from the order's; when one changed, the derived columns
    // are refreshed (a new search stamp included, even when the name comes out the same: the old hook did too). Returns whether any
    // snapshot changed.
    // A snapshot with the same content but another key order or spacing is no change (SyncNoOpWrites.SameJson): the order merges
    // (order reads, the invoice check) put such a value back to the stored one and write nothing (live 10 Nov 2026: ~220 orders rewritten
    // an hour), and a new stamp set here would survive that and make the order a write again. exactText: the writers no SyncNoOpWrites
    // pass follows (the Shopify CSV import, the Hepsiburada address event) compared the text itself and still do.
    public static bool Write(Order order, string? customer = null, string? shipmentAddress = null, string? invoiceAddress = null, bool exactText = false)
    {
        var changed = false;
        if (Differs(order.CustomerSnapshotJson, customer, exactText)) { order.CustomerSnapshotJson = customer!; changed = true; }
        if (Differs(order.ShipmentAddressSnapshotJson, shipmentAddress, exactText)) { order.ShipmentAddressSnapshotJson = shipmentAddress!; changed = true; }
        if (Differs(order.InvoiceAddressSnapshotJson, invoiceAddress, exactText)) { order.InvoiceAddressSnapshotJson = invoiceAddress!; changed = true; }
        if (changed) Derive(order);
        return changed;
    }

    private static bool Differs(string current, string? given, bool exactText) =>
        given is not null && (exactText ? !string.Equals(current, given, StringComparison.Ordinal) : !SyncNoOpWrites.SameJson(current, given));

    // The derived columns of the snapshots the order carries now: for a new order, or after a snapshot was set.
    public static void Derive(Order order)
    {
        OrderBuyerTypes.Apply(order);
        OrderCustomerSearchNames.Apply(order);
    }
}
