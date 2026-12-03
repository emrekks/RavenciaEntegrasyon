using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using static MarketplaceHub.Infrastructure.Persistence.InvoiceLabelPolicy;

namespace MarketplaceHub.Infrastructure.Persistence;

// SK-1: the order screen's "no cargo label before the invoice" (LabelInvoiceGatePolicy) on the server. The answer is the
// one the order list gives the row (OrderQueryService.OrdersAsync): the export state of the one rule (MicroExportRule, with
// the connection's platform whatever its status, as the list reads it) and the invoice label of the package the label is
// for (a common-label job's own package; for "label printed" the order's displayed package, SelectDisplayPackage), with the
// list's invoice choice (that package's invoice, else any package's, else the order's) and its delivery evidence. It reads
// only the order, its packages and invoices, not the whole order detail.
internal static class LabelInvoiceGate
{
    // Null: the label may be printed.
    public static async Task<string?> BlockReasonAsync(AppDbContext db, IQueryable<ShipmentPackage> currentPackages, Guid tenantId, Guid orderId, Guid? packageId, CancellationToken cancellationToken)
    {
        var order = await db.Orders.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == orderId)
            .Select(x => new { x.StoreFrontCode, x.CustomerSnapshotJson, PlatformCode = db.PlatformConnections.Where(c => c.TenantId == x.TenantId && c.Id == x.ConnectionId).Select(c => c.PlatformCode).FirstOrDefault() })
            .SingleOrDefaultAsync(cancellationToken);
        if (order is null) return null;
        var exportState = MicroExportRule.Classify(order.PlatformCode, order.StoreFrontCode, order.CustomerSnapshotJson).State;
        if (exportState == MicroExportState.Domestic) return null;

        var packages = (await currentPackages.Where(x => x.TenantId == tenantId && x.OrderId == orderId).OrderByDescending(x => x.StatusOccurredAt).ToListAsync(cancellationToken))
            .Where(package => !OrderQueryService.IsShopifyRemainderPackage(order.PlatformCode, package.ExternalPackageId))
            .ToList();
        var package = packageId is { } id ? packages.FirstOrDefault(x => x.Id == id) : SelectDisplayPackage(packages, order.PlatformCode);
        var invoices = await db.Invoices.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.OrderId == orderId && x.OriginalInvoiceId == null
                && db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == x.ProviderConnectionId && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")))
            .OrderByDescending(x => x.CreatedAt)
            .ToListAsync(cancellationToken);
        Invoice? ForPackage(Guid candidate) => invoices.FirstOrDefault(x => x.PackageId == candidate);
        var invoice = (package is not null ? ForPackage(package.Id) : null)
            ?? packages.Select(x => ForPackage(x.Id)).FirstOrDefault(x => x is not null)
            ?? invoices.FirstOrDefault();
        var confirmed = invoice is not null && invoice.SequencePurpose == "SALE" && await DeliveryConfirmedAsync(db, tenantId, invoice, packages, cancellationToken);
        var label = PackageInvoiceLabel(package, invoice, order.CustomerSnapshotJson, packages.Select(x => x.RawStatus), order.PlatformCode, confirmed);
        return LabelInvoiceGatePolicy.BlockReason(label, exportState);
    }

    // The list's evidence that an invoice reached the marketplace for every package it covers.
    private static async Task<bool> DeliveryConfirmedAsync(AppDbContext db, Guid tenantId, Invoice invoice, IReadOnlyList<ShipmentPackage> packages, CancellationToken cancellationToken)
    {
        var targets = invoice.PackageId is { } target
            ? packages.Where(package => package.Id == target).ToArray()
            : packages.Where(package => package.Status != ShipmentPackageStatus.Cancelled).ToArray();
        var states = await db.MarketplaceDeliveryStates.AsNoTracking().Where(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id)
            .Select(x => new { x.PackageId, x.Status, x.UpdatedAt }).ToListAsync(cancellationToken);
        var attempts = await db.MarketplaceDeliveries.AsNoTracking().Where(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id && x.Status == "CONFIRMED")
            .Select(x => x.PackageId).ToListAsync(cancellationToken);
        var confirmedIds = targets.Where(package => MarketplaceInvoiceDeliveryEvidencePolicy.HasConfirmedDelivery(
                states.Where(state => state.PackageId == package.Id).OrderByDescending(state => state.UpdatedAt).Select(state => state.Status).FirstOrDefault(),
                attempts.Contains(package.Id)))
            .Select(package => package.Id).ToArray();
        return MarketplaceInvoiceDeliveryEvidencePolicy.AllTargetsConfirmed(targets.Select(package => package.Id), confirmedIds);
    }
}
