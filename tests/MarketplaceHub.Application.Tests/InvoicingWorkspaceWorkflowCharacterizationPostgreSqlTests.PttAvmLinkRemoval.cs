using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// PTT AVM has no service to delete an invoice link: the panel only says how to have it removed there, asks PTT AVM nothing
// and leaves the open removal as it is.
public sealed partial class InvoicingWorkspaceWorkflowCharacterizationPostgreSqlTests
{
    private sealed class UntouchedMarketplace : IInvoiceMarketplacePort
    {
        public int Calls { get; private set; }

        public Task<AdapterResult<InvoiceDeliveryResult>> DeliverAsync(AdapterContext context, InvoiceDeliveryCommand command, CancellationToken cancellationToken) => Called<InvoiceDeliveryResult>();
        public Task<AdapterResult<InvoiceDeliveryStatus>> QueryDeliveryAsync(AdapterContext context, ExternalInvoiceDeliveryReference reference, CancellationToken cancellationToken) => Called<InvoiceDeliveryStatus>();
        public Task<AdapterResult<InvoiceLinkRevocationResult>> RevokeLinkAsync(AdapterContext context, InvoiceLinkRevocationCommand command, CancellationToken cancellationToken) => Called<InvoiceLinkRevocationResult>();

        private Task<AdapterResult<T>> Called<T>()
        {
            Calls++;
            return Task.FromResult(AdapterResult<T>.Failure(new(AdapterErrorClass.NotSupported, "NOT_EXPECTED", "Beklenmeyen çağrı.", null, null, null)));
        }
    }

    [PostgreSqlFact]
    public async Task InvoiceLinkRevocationService_OnPttAvm_OnlySaysHowToRemoveTheLinkThere()
    {
        var world = NewWorld("direct-link-pttavm", "PTTAVM");
        var invoice = NewInvoice(world, InvoiceStatus.Cancelled);
        var open = DeliveryState(world, world.Package, invoice.Id, MarketplaceInvoiceLinkRevocationPolicy.Required, minutesAgo: 30);
        await WithWorldAsync(world, async () =>
        {
            await using var db = fixture.CreateContext();
            var marketplace = new UntouchedMarketplace();
            var service = new InvoiceLinkRevocationService(db, fixture.TimeProvider, marketplace, JobCommands(db, world));
            var view = Assert.Single(await service.LinkRevocationViewsAsync(await db.Invoices.AsNoTracking().SingleAsync(x => x.Id == invoice.Id), CancellationToken.None));
            Assert.Equal((MarketplaceInvoiceLinkRevocationPolicy.Manual, false), (view.Mode, view.CanAct));

            var refused = await service.RevokeMarketplaceLinkAsync(world.Tenant.Id, invoice.Id, open.Id, "k1", "c", CancellationToken.None);
            Assert.Equal((MarketplaceInvoiceLinkRevocationPolicy.UnsupportedCode, 422), RefusalOf(refused));
            Assert.Equal(view.Instructions, refused.Error!.Message);
            Assert.StartsWith("PttAVM fatura linkini silme servisi sunmuyor.", refused.Error.Message, StringComparison.Ordinal);

            Assert.Equal(0, marketplace.Calls);
            var stored = await ReadAsync(read => read.MarketplaceDeliveryStates.AsNoTracking().SingleAsync(x => x.Id == open.Id));
            Assert.Equal((MarketplaceInvoiceLinkRevocationPolicy.Required, 1L), (stored.Status, stored.Version));
        }, db =>
        {
            db.Invoices.Add(invoice);
            db.MarketplaceDeliveryStates.Add(open);
        });
    }
}
