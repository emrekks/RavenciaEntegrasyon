using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// The reference half of OrderIngestionService.MergeMarketplaceInvoiceState, moved out verbatim: whether a read's invoice number and
// link apply to the package and, when they do, the merge itself (history row first, then the package fields). Returns whether they
// changed.
internal static class MarketplaceInvoiceReferenceMerge
{
    internal static bool Apply(AppDbContext db, ShipmentPackage package, RemotePackageInvoiceObservation? observation, MarketplaceInvoiceStatus incomingStatus, DateTimeOffset observedAt)
    {
        var applyReferences = incomingStatus != MarketplaceInvoiceStatus.Unknown
            && MarketplaceInvoiceStatePolicy.ShouldApplyReferenceUpdate(
            package.MarketplaceInvoiceSourceUpdatedAt,
            package.MarketplaceInvoiceObservedAt,
            observation?.SourceUpdatedAt,
            observedAt);
        var referenceChanged = false;
        if (applyReferences && incomingStatus == MarketplaceInvoiceStatus.NotInvoiced)
        {
            referenceChanged = package.MarketplaceInvoiceNumber is not null || package.MarketplaceInvoiceUrl is not null;
            if (referenceChanged)
                MarketplaceInvoiceReferenceHistoryRecorder.RecordPreviousReferences(db, package, null, null, observedAt, "ORDER_RECONCILIATION");
            package.MarketplaceInvoiceNumber = null;
            package.MarketplaceInvoiceUrl = null;
        }
        else if (applyReferences)
        {
            var references = MarketplaceInvoiceStatePolicy.MergeReferences(
                package.MarketplaceInvoiceNumber,
                package.MarketplaceInvoiceUrl,
                observation?.InvoiceNumber,
                observation?.InvoiceUrl,
                observation?.ReferencesAreAuthoritative == true);
            var invoiceNumber = references.InvoiceNumber;
            var invoiceUrl = references.InvoiceUrl;
            referenceChanged = !string.Equals(invoiceNumber, package.MarketplaceInvoiceNumber, StringComparison.Ordinal)
                || !string.Equals(invoiceUrl, package.MarketplaceInvoiceUrl, StringComparison.Ordinal);
            if (referenceChanged)
                MarketplaceInvoiceReferenceHistoryRecorder.RecordPreviousReferences(db, package, invoiceNumber, invoiceUrl, observedAt, "ORDER_RECONCILIATION");
            package.MarketplaceInvoiceNumber = invoiceNumber;
            package.MarketplaceInvoiceUrl = invoiceUrl;
        }
        return referenceChanged;
    }
}
