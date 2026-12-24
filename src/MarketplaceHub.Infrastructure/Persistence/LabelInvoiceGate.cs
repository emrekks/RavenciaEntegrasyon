using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using static MarketplaceHub.Infrastructure.Persistence.InvoiceLabelPolicy;

namespace MarketplaceHub.Infrastructure.Persistence;

// SK-1: the order screen's "no cargo label before the invoice" (LabelInvoiceGatePolicy) on the server. The answer is the
// one the order list gives the row (OrderQueryService.OrdersAsync): the export state of the one rule (MicroExportRule, with
// the connection's platform whatever its status, as the list reads it) and the invoice label of the package the label is
// for (a common-label job's own package; for "label printed" the order's displayed package, SelectDisplayPackage), with the
// list's invoice choice (that package's invoice, else any package's, else the order's; a replaced record on any package only
// while the order has no invoice of its own) and its delivery evidence. It reads only the orders, their packages and
// invoices, not the whole order detail, and a batch of orders (a bulk print) in one read per table.
internal static class LabelInvoiceGate
{
    // Null: the label may be printed.
    public static async Task<string?> BlockReasonAsync(AppDbContext db, IQueryable<ShipmentPackage> currentPackages, Guid tenantId, Guid orderId, Guid? packageId, CancellationToken cancellationToken) =>
        (await BlockReasonsAsync(db, currentPackages, tenantId, [orderId], packageId is { } id ? new Dictionary<Guid, Guid> { [orderId] = id } : null, cancellationToken))
            .GetValueOrDefault(orderId);

    // The orders whose label must wait, each with its reason; an order missing here may be printed. packageIds names the
    // package a label is for (else the order's displayed package is judged).
    public static async Task<IReadOnlyDictionary<Guid,
        string>> BlockReasonsAsync(AppDbContext db, IQueryable<ShipmentPackage> currentPackages, Guid tenantId, IReadOnlyCollection<Guid> orderIds,
            IReadOnlyDictionary<Guid, Guid>? packageIds, CancellationToken cancellationToken)
    {
        var ids = orderIds.Distinct().ToArray();
        var blocked = new Dictionary<Guid, string>();
        if (ids.Length == 0) return blocked;
        var orders = (await db.Orders.AsNoTracking().Where(x => x.TenantId == tenantId && ids.Contains(x.Id))
                .Select(x => new { x.Id, x.StoreFrontCode, x.CustomerSnapshotJson, PlatformCode = db.PlatformConnections.Where(c => c.TenantId == x.TenantId && c.Id == x.ConnectionId).Select(c => c.PlatformCode).FirstOrDefault() })
                .ToListAsync(cancellationToken))
            .Select(order => (order.Id, order.CustomerSnapshotJson, order.PlatformCode, MicroExportRule.Classify(order.PlatformCode, order.StoreFrontCode, order.CustomerSnapshotJson).State))
            .Where(order => order.State != MicroExportState.Domestic)
            .ToList();
        if (orders.Count == 0) return blocked;
        var held = orders.Select(order => order.Id).ToArray();

        var packagesByOrder = (await currentPackages.Where(x => x.TenantId == tenantId && held.Contains(x.OrderId)).OrderByDescending(x => x.StatusOccurredAt).ToListAsync(cancellationToken))
            .ToLookup(x => x.OrderId);
        var invoicesByOrder = (await db.Invoices.AsNoTracking()
                .Where(x => x.TenantId == tenantId && held.Contains(x.OrderId) && x.OriginalInvoiceId == null
                    && db.PlatformConnections.Any(connection => connection.TenantId == tenantId && connection.Id == x.ProviderConnectionId && (connection.Status == "ACTIVE" || connection.Status == "VERIFIED")))
                .OrderBy(x => x.SequencePurpose == "REPLACED").ThenByDescending(x => x.CreatedAt)
                .ToListAsync(cancellationToken))
            .ToLookup(x => x.OrderId);
        var invoiceIds = invoicesByOrder.SelectMany(group => group).Where(x => x.SequencePurpose == "SALE").Select(x => x.Id).ToArray();
        var states = invoiceIds.Length == 0 ? [] : await db.MarketplaceDeliveryStates.AsNoTracking().Where(x => x.TenantId == tenantId && invoiceIds.Contains(x.InvoiceId))
            .Select(x => new DeliveryState(x.InvoiceId, x.PackageId, x.Status, x.UpdatedAt)).ToListAsync(cancellationToken);
        var attempts = invoiceIds.Length == 0 ? [] : await db.MarketplaceDeliveries.AsNoTracking().Where(x => x.TenantId == tenantId && invoiceIds.Contains(x.InvoiceId) && x.Status == "CONFIRMED")
            .Select(x => new DeliveryAttempt(x.InvoiceId, x.PackageId)).ToListAsync(cancellationToken);

        foreach (var order in orders)
        {
            var packages = packagesByOrder[order.Id].Where(package => !OrderQueryService.IsShopifyRemainderPackage(order.PlatformCode, package.ExternalPackageId)).ToList();
            var package = packageIds is not null && packageIds.TryGetValue(order.Id, out var id) ? packages.FirstOrDefault(x => x.Id == id) : SelectDisplayPackage(packages, order.PlatformCode);
            var invoices = invoicesByOrder[order.Id].ToList();
            // The own invoices sort first: a replaced record counts only when the first one is a replaced record too.
            Invoice? ForPackage(Guid candidate) => invoices.FirstOrDefault(x => x.PackageId == candidate && (x.SequencePurpose == "REPLACED") == (invoices[0].SequencePurpose == "REPLACED"));
            var invoice = (package is not null ? ForPackage(package.Id) : null)
                ?? packages.Select(x => ForPackage(x.Id)).FirstOrDefault(x => x is not null)
                ?? invoices.FirstOrDefault();
            var confirmed = invoice is not null && invoice.SequencePurpose == "SALE" && DeliveryConfirmed(invoice, packages, states, attempts);
            var label = PackageInvoiceLabel(package, invoice, order.CustomerSnapshotJson, packages.Select(x => x.RawStatus), order.PlatformCode, confirmed);
            if (LabelInvoiceGatePolicy.BlockReason(label, order.State) is { } reason) blocked[order.Id] = reason;
        }
        return blocked;
    }

    private sealed record DeliveryState(Guid InvoiceId, Guid? PackageId, string Status, DateTimeOffset UpdatedAt);
    private sealed record DeliveryAttempt(Guid InvoiceId, Guid? PackageId);

    // The list's evidence that an invoice reached the marketplace for every package it covers.
    private static bool DeliveryConfirmed(Invoice invoice, IReadOnlyList<ShipmentPackage> packages, IReadOnlyList<DeliveryState> states, IReadOnlyList<DeliveryAttempt> attempts)
    {
        var targets = invoice.PackageId is { } target
            ? packages.Where(package => package.Id == target).ToArray()
            : packages.Where(package => package.Status != ShipmentPackageStatus.Cancelled).ToArray();
        var confirmedIds = targets.Where(package => MarketplaceInvoiceDeliveryEvidencePolicy.HasConfirmedDelivery(
                states.Where(state => state.InvoiceId == invoice.Id && state.PackageId == package.Id).OrderByDescending(state => state.UpdatedAt).Select(state => state.Status).FirstOrDefault(),
                attempts.Any(attempt => attempt.InvoiceId == invoice.Id && attempt.PackageId == package.Id)))
            .Select(package => package.Id).ToArray();
        return MarketplaceInvoiceDeliveryEvidencePolicy.AllTargetsConfirmed(targets.Select(package => package.Id), confirmedIds);
    }
}
