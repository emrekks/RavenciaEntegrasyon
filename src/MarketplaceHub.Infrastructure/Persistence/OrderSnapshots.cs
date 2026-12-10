using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// ARC-002 (big job 7, F3/F4): the one place an order's customer, shipment address and invoice address snapshots are written on a
// tracked order. The columns derived from them (BuyerType, the customer search name with its stamp) follow the snapshot in the same
// call, so no SaveChanges hook has to find the change in the tracker: AppDbContext only checks that they agree
// (OrderBuyerTypes.Check, OrderCustomerSearchNames.Check). OrderSnapshotWriterArchitectureTests fails when another file assigns a snapshot of an order.
internal static class OrderSnapshots
{
    // Sets the snapshots that are given (null: left as they are) and differ from the order's; when one changed, the derived columns are
    // refreshed. Returns whether any snapshot changed.
    public static bool Write(Order order, string? customer = null, string? shipmentAddress = null, string? invoiceAddress = null)
    {
        var changed = false;
        if (customer is not null && !string.Equals(order.CustomerSnapshotJson, customer, StringComparison.Ordinal)) { order.CustomerSnapshotJson = customer; changed = true; }
        if (shipmentAddress is not null && !string.Equals(order.ShipmentAddressSnapshotJson, shipmentAddress, StringComparison.Ordinal)) { order.ShipmentAddressSnapshotJson = shipmentAddress; changed = true; }
        if (invoiceAddress is not null && !string.Equals(order.InvoiceAddressSnapshotJson, invoiceAddress, StringComparison.Ordinal)) { order.InvoiceAddressSnapshotJson = invoiceAddress; changed = true; }
        if (changed) Derive(order);
        return changed;
    }

    // The derived columns of the snapshots the order carries now: for a new order, or after a snapshot was set.
    public static void Derive(Order order)
    {
        OrderBuyerTypes.Apply(order);
        OrderCustomerSearchNames.Apply(order);
    }
}
