using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed partial class InvoicingBillingService
{
    private InvoiceLineResolver? _lineResolver;

    private InvoiceLineResolver LineResolver => _lineResolver ??= new(db, timeProvider, invoiceProvider, _taxProtector);

    private Task<LegalEntityProfile> ProviderManagedProfile(Guid tenantId, Guid providerConnectionId, CancellationToken cancellationToken) => LineResolver.ProviderManagedProfile(tenantId, providerConnectionId, cancellationToken);

    private Task<InvoicePolicy> ManualPackagePolicy(Guid tenantId, Guid providerConnectionId, CancellationToken cancellationToken) => LineResolver.ManualPackagePolicy(tenantId, providerConnectionId, cancellationToken);

    private Task<InvoiceIssueRefusal?> SaleIssueRefusalAsync(Guid tenantId, Invoice invoice, CancellationToken cancellationToken) => LineResolver.SaleIssueRefusalAsync(tenantId, invoice, cancellationToken);
}
