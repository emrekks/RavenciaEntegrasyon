using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The invoice delivery recovery's pure rules: its stored codes, the recovery job key, how a delivery job names its
// invoice and package, and the packages a delivery targets (a query, run by its caller). No I/O of its own.
internal static class InvoiceDeliveryRecoveryRules
{
    public const string DeliverySettledElsewhereCode = "INVOICE_DELIVERY_CONFIRMED_BY_ANOTHER_JOB";

    // The draft's code for an order that holds a manual invoice document (CreateDraftAsync), reused when a refused invoice
    // reads as accepted after one was added (B14A-05 third review).
    public const string ManualDocumentPresentCode = "MANUAL_INVOICE_DOCUMENT_ALREADY_EXISTS";

    internal static bool DeliveryJobCoversPackage(string payloadJson, Guid packageId) =>
        DeliveryJobTarget(payloadJson) is not { } target || target.PackageId is null || target.PackageId == packageId;

    internal static (Guid InvoiceId, Guid? PackageId)? DeliveryJobTarget(string payloadJson)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            var root = document.RootElement;
            if (!root.TryGetProperty("invoiceId", out var invoice) || !invoice.TryGetGuid(out var invoiceId)) return null;
            Guid? packageId = root.TryGetProperty("packageId", out var package) && package.ValueKind == JsonValueKind.String && package.TryGetGuid(out var parsed) ? parsed : null;
            return (invoiceId, packageId);
        }
        catch (JsonException) { return null; }
    }

    // An uncertain delivery on n11, Pazarama or PTT AVM: its resend schedule (UncertainResendDue) and count are its own.
    internal static bool UncertainResendRecovery(string stateStatus, string platformCode) =>
        stateStatus == "UNKNOWN" && InvoiceDeliveryAutoRetryPolicy.RetriesUncertainDelivery(platformCode);

    // The packages an invoice's marketplace delivery targets: a package-level invoice its own package; an order-level
    // one the order's current, non-cancelled packages (MarketplaceSalesService.CurrentShipmentPackages, the set the
    // issuing step checks), so a package a resend or a split replaced is never sent the link. The owner's manual
    // resend (InvoiceJobCommands.EnqueueDeliveryAsync) uses the same set.
    internal static IQueryable<ShipmentPackage> DeliveryTargetPackages(AppDbContext db, Guid tenantId, Invoice invoice)
    {
        var packages = invoice.PackageId is { } packageId
            ? db.ShipmentPackages.AsNoTracking().Where(item => item.TenantId == tenantId && item.Id == packageId)
            : MarketplaceSalesService.CurrentShipmentPackages(db)
                .Where(item => item.TenantId == tenantId && item.OrderId == invoice.OrderId && item.Status != ShipmentPackageStatus.Cancelled);
        return packages.OrderBy(item => item.Id);
    }

    // Whether a package the invoice's delivery targets has no delivery row yet: the row is written when its send begins, so the rows there are
    // do not speak for it. packagesWithRow: the packages of the invoice's rows (null: a row of the whole invoice). A completed invoice misses
    // none: a package a later split added has none to wait for.
    internal static async Task<bool> MissesTargetAsync(AppDbContext db, Guid tenantId, Guid invoiceId, IReadOnlyCollection<Guid?> packagesWithRow, CancellationToken cancellationToken)
    {
        if (packagesWithRow.Contains(null)
            || await db.Invoices.AsNoTracking().SingleOrDefaultAsync(invoice => invoice.TenantId == tenantId && invoice.Id == invoiceId, cancellationToken) is not { } invoice
            || invoice.Status == InvoiceStatus.Completed) return false;
        return (await DeliveryTargetPackages(db, tenantId, invoice).Select(package => package.Id).ToListAsync(cancellationToken)).Any(package => !packagesWithRow.Contains(package));
    }

    internal sealed record RecoveryTargetPackage(Guid Id, Guid OrderId, Guid ConnectionId, ShipmentPackageStatus Status);

    internal static string RecoveryDedupKey(Guid invoiceId, Guid packageId, long stateVersion, long bucket) =>
        $"{InvoicingJobTypes.MarketplaceDelivery}:{invoiceId}:{packageId}:recovery:{stateVersion}:{bucket}";
}
