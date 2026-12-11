using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed partial class InvoicingBillingService
{
    private InvoiceLineResolver? _lineResolver;

    private InvoiceLineResolver LineResolver => _lineResolver ??= new(db, timeProvider, invoiceProvider, _taxProtector);

    private static bool TryResolvePackageInvoiceLines(IReadOnlyList<OrderLine> sourceLines, IReadOnlyList<PackageLineAllocation> allocationEvents, Guid selectedPackageId, int activePackageCount,
        out List<OrderLine> invoiceLines, out Dictionary<Guid, decimal>? quantities, out string? error) =>
        InvoiceLineResolver.TryResolvePackageInvoiceLines(sourceLines, allocationEvents, selectedPackageId, activePackageCount, out invoiceLines, out quantities, out error);

    internal static PackageLineAllocation[] LatestAllocations(IEnumerable<PackageLineAllocation> allocationEvents) => InvoiceLineResolver.LatestAllocations(allocationEvents);

    internal static bool TryResolveWholeOrderInvoiceLines(IReadOnlyList<OrderLine> sourceLines, IReadOnlyList<PackageLineAllocation> allocationEvents, IReadOnlyCollection<Guid> activePackageIds,
        out List<OrderLine> invoiceLines, out string? error) =>
        InvoiceLineResolver.TryResolveWholeOrderInvoiceLines(sourceLines, allocationEvents, activePackageIds, out invoiceLines, out error);

    private Task<LegalEntityProfile> ProviderManagedProfile(Guid tenantId, Guid providerConnectionId, CancellationToken cancellationToken) => LineResolver.ProviderManagedProfile(tenantId, providerConnectionId, cancellationToken);

    private Task<InvoicePolicy> ManualPackagePolicy(Guid tenantId, Guid providerConnectionId, CancellationToken cancellationToken) => LineResolver.ManualPackagePolicy(tenantId, providerConnectionId, cancellationToken);

    private Task<InvoiceIssueRefusal?> SaleIssueRefusalAsync(Guid tenantId, Invoice invoice, CancellationToken cancellationToken) => LineResolver.SaleIssueRefusalAsync(tenantId, invoice, cancellationToken);
}
