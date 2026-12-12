using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed partial class InvoicingBillingService
{
    private InvoiceLinkRevocationService? _linkRevocation;

    private InvoiceLinkRevocationService LinkRevocation => _linkRevocation ??= new(db, timeProvider, marketplace, JobCommands);

    public Task<ServiceResult<MarketplaceLinkRevocationView>> RevokeMarketplaceLinkAsync(Guid tenantId, Guid invoiceId, Guid deliveryStateId, string idempotencyKey, string correlationId, CancellationToken cancellationToken) =>
        LinkRevocation.RevokeMarketplaceLinkAsync(tenantId, invoiceId, deliveryStateId, idempotencyKey, correlationId, cancellationToken);

    private Task<IReadOnlyList<MarketplaceLinkRevocationView>> LinkRevocationViewsAsync(Invoice invoice, CancellationToken cancellationToken) => LinkRevocation.LinkRevocationViewsAsync(invoice, cancellationToken);
}
