using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Imports;

// What an order the CSV once filled takes from one Shopify read: the texts the read leaves out, and the file's amounts only
// where the read has none (ShopifyOrderCsvSnapshotPolicy.StandInAmounts). One decision for the order and its lines:
// StandsIn: the kept amounts stand in, so a line read at 0 takes the file's unit price too. Drops: the kept amounts and unit
// prices are over: the marketplace has answered with amounts of its own, or the order has an invoice (its amounts are then
// what the marketplace says, as on an order that never saw a file).
internal sealed record ShopifyOrderCsvFallback(string Customer, string ShipmentAddress, string InvoiceAddress, (decimal Gross, decimal Discount, decimal Net) Amounts, bool StandsIn, bool Drops)
{
    public static async Task<ShopifyOrderCsvFallback> ReadAsync(AppDbContext db, Order order, RemoteOrder remote, CancellationToken cancellationToken)
    {
        var amounts = (Gross: remote.GrossAmount, Discount: remote.DiscountAmount, Net: remote.NetAmount);
        var keepsAmounts = ShopifyOrderCsvSnapshotPolicy.ImportedAmount(order.CustomerSnapshotJson, "netTotal") is not null;
        var invoiced = keepsAmounts && (await InvoicedOrderIdsAsync(db, order.TenantId, [order.Id], cancellationToken)).Count > 0;
        var standIn = invoiced ? null : ShopifyOrderCsvSnapshotPolicy.StandInAmounts(order.CustomerSnapshotJson, remote.Currency, amounts.Gross, amounts.Discount, amounts.Net);
        var drops = invoiced || amounts.Gross != 0m && amounts.Gross == amounts.Net + amounts.Discount;
        var customer = ShopifyOrderCsvSnapshotPolicy.MergeRemoteSnapshot(remote.CustomerSnapshotJson, order.CustomerSnapshotJson);
        return new(
            drops ? ShopifyOrderCsvSnapshotPolicy.WithoutAmounts(customer) : customer,
            ShopifyOrderCsvSnapshotPolicy.MergeRemoteSnapshot(remote.ShipmentAddressSnapshotJson, order.ShipmentAddressSnapshotJson),
            ShopifyOrderCsvSnapshotPolicy.MergeRemoteSnapshot(remote.InvoiceAddressSnapshotJson, order.InvoiceAddressSnapshotJson),
            standIn ?? amounts, standIn is not null, drops);
    }

    public decimal LinePrice(decimal remotePrice, string? lineSnapshot) =>
        StandsIn && remotePrice == 0m ? ShopifyOrderCsvSnapshotPolicy.ImportedAmount(lineSnapshot, "unitPrice") ?? remotePrice : remotePrice;

    public string LineSnapshot(string mergedSnapshot) => Drops ? ShopifyOrderCsvSnapshotPolicy.WithoutAmounts(mergedSnapshot) : mergedSnapshot;

    // The orders that already carry an invoice (a live original invoice or an uploaded manual one).
    public static async Task<HashSet<Guid>> InvoicedOrderIdsAsync(AppDbContext db, Guid tenantId, Guid[] orderIds, CancellationToken cancellationToken) =>
        (await db.Invoices.AsNoTracking()
                .Where(invoice => invoice.TenantId == tenantId && orderIds.Contains(invoice.OrderId) && invoice.OriginalInvoiceId == null
                    && invoice.Status != InvoiceStatus.Cancelled && invoice.Status != InvoiceStatus.CancelledLocal)
                .Select(invoice => invoice.OrderId)
                .Concat(db.ShipmentPackages.AsNoTracking()
                    .Where(package => package.TenantId == tenantId && orderIds.Contains(package.OrderId) && package.ManualInvoiceStatus == "UPLOADED")
                    .Select(package => package.OrderId))
                .Distinct()
                .ToListAsync(cancellationToken))
            .ToHashSet();
}
