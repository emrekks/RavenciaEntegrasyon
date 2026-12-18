using MarketplaceHub.Application;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;

namespace MarketplaceHub.Infrastructure.Persistence;

// What the Faturalar rows' "Fatura Alıcısı" reads beyond the database (InvoiceWorkspacePageRows): the invoice provider, only for
// the answers earlier taxpayer lookups left (IInvoiceProviderPort.CachedTaxpayer, never a new lookup), and the protector of the
// receiver an issued invoice froze, to show it as "Faturadaki Alıcı".
internal sealed class InvoiceRecipientReads(IInvoiceProviderPort provider,
    [FromKeyedServices(InvoicingBillingService.PartySnapshotProtectorPurpose)] IDataProtector partyProtector)
{
    public IInvoiceProviderPort Provider { get; } = provider;
    public IDataProtector PartyProtector { get; } = partyProtector;
}
