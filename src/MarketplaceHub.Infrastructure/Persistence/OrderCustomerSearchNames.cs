using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace MarketplaceHub.Infrastructure.Persistence;

// SIPARIS-STOK-9: the order's customer name as the screens show it (OrderSnapshotReader.ResolveCustomerName), kept in
// Order.CustomerSearchName so the Returns search is decided by the database. Every writer of an order's snapshots sets it with a new stamp
// (OrderSnapshots; AppDbContext only checks it). A snapshot write outside the
// tracker brings no new stamp, and the database trigger of migration CustomerSearchName empties the name then, so a name
// is never older than the snapshots it was read from; BackfillAsync fills the empty ones in the maintenance pass.
internal static class OrderCustomerSearchNames
{
    internal const int BackfillBatchSize = 500;
    internal const int BackfillMaxBatchesPerPass = 40;

    private static readonly string[] SnapshotColumns = [nameof(Order.CustomerSnapshotJson), nameof(Order.InvoiceAddressSnapshotJson), nameof(Order.ShipmentAddressSnapshotJson)];

    public static string Resolve(string? customerSnapshotJson, string? invoiceAddressSnapshotJson, string? shipmentAddressSnapshotJson) =>
        OrderSnapshotReader.ResolveCustomerName(customerSnapshotJson ?? "", invoiceAddressSnapshotJson ?? "", shipmentAddressSnapshotJson ?? "");

    // The name and a new stamp from the snapshots the order carries now. Called where the snapshots are written (OrderSnapshots: a new
    // order, or a changed snapshot); AppDbContext no longer fills them in on save, it only checks them (Check).
    public static void Apply(Order order)
    {
        order.CustomerSearchName = Resolve(order.CustomerSnapshotJson, order.InvoiceAddressSnapshotJson, order.ShipmentAddressSnapshotJson);
        order.CustomerSearchStamp = Guid.CreateVersion7();
    }

    // Before a save (the check step OrderCustomerSearchNameCheck): a new order, or one whose snapshots changed, must carry the name its
    // snapshots give and a stamp (a changed order: a new one, or the database trigger empties the name). Throws when it does not: the
    // snapshots were written without OrderSnapshots. An order saved with no snapshot change is not looked at (an empty name stays empty:
    // this context's snapshots may be older than the stored ones, and BackfillAsync fills it only where the snapshots are unchanged).
    public static void Check(ChangeTracker changeTracker)
    {
        foreach (var entry in changeTracker.Entries<Order>())
        {
            var added = entry.State == EntityState.Added;
            if (!added && !(entry.State == EntityState.Modified && SnapshotColumns.Any(column => entry.Property(column).IsModified))) continue;
            var order = entry.Entity;
            var name = Resolve(order.CustomerSnapshotJson, order.InvoiceAddressSnapshotJson, order.ShipmentAddressSnapshotJson);
            var stampKept = !added && order.CustomerSearchStamp is not null && order.CustomerSearchStamp == entry.Property(x => x.CustomerSearchStamp).OriginalValue;
            if (!string.Equals(order.CustomerSearchName, name, StringComparison.Ordinal) || order.CustomerSearchStamp is null || stampKept)
                throw new InvalidOperationException(
                    $"Order {order.Id} ({order.OrderNumber}) was saved with customer search name {order.CustomerSearchName ?? "(none)"} "
                    + $"and a {(stampKept ? "kept" : "missing")} stamp but its snapshots give {name}: write the snapshots through OrderSnapshots "
                    + "(or call OrderCustomerSearchNames.Apply) so the derived columns follow.");
        }
    }

    // Orders without a name (saved before the column, or whose snapshots were written outside the tracker): read in
    // batches, decided in code, and written only where the snapshots are still the ones read (the name stays empty
    // otherwise, for the next pass). Idempotent; returns the number of orders filled in.
    public static async Task<int> BackfillAsync(AppDbContext db, CancellationToken cancellationToken)
    {
        var filled = 0;
        for (var batch = 0; batch < BackfillMaxBatchesPerPass; batch++)
        {
            var rows = await db.Orders.AcrossTenants("Order@OrderCustomerSearchNames.BackfillAsync").AsNoTracking()
                .Where(x => x.CustomerSearchName == null)
                .OrderBy(x => x.Id)
                .Select(x => new { x.Id, x.CustomerSnapshotJson, x.InvoiceAddressSnapshotJson, x.ShipmentAddressSnapshotJson })
                .Take(BackfillBatchSize)
                .ToListAsync(cancellationToken);
            if (rows.Count == 0) break;
            foreach (var row in rows)
            {
                var name = Resolve(row.CustomerSnapshotJson, row.InvoiceAddressSnapshotJson, row.ShipmentAddressSnapshotJson);
                var stamp = Guid.CreateVersion7();
                filled += await db.Orders.AcrossTenants("Order@OrderCustomerSearchNames.BackfillAsync").Where(x => x.Id == row.Id && x.CustomerSearchName == null
                        && x.CustomerSnapshotJson == row.CustomerSnapshotJson && x.InvoiceAddressSnapshotJson == row.InvoiceAddressSnapshotJson && x.ShipmentAddressSnapshotJson == row.ShipmentAddressSnapshotJson)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.CustomerSearchName, name).SetProperty(x => x.CustomerSearchStamp, stamp), cancellationToken);
            }
            if (rows.Count < BackfillBatchSize) break;
        }
        return filled;
    }
}
