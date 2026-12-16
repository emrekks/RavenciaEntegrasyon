using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Application.Tests;

// The InvoicingJobProcessor graph for tests that build the processor by hand: the same wiring the DI registrations make
// (DependencyInjection.AddInvoicingJobClasses, checked by InvoicingJobProcessorRegistrationTests) over the given DbContext,
// clock, configuration and ports: the processor, its due scan, status read and cancellation each with a follow-up jobs object of their own, the due
// scan with its refused-and-replaced watch, the marketplace delivery and its send over one confirmation. The parameters are those of the processor's (and the due scan's) constructor before.
internal static class InvoicingJobProcessorGraph
{
    public static InvoicingJobProcessor Create(AppDbContext db, IInvoiceProviderPort provider, IInvoiceMarketplacePort marketplace, IPrivateFileStorage files,
        TimeProvider timeProvider, IConfiguration configuration, IDataProtectionProvider dataProtection) =>
        new(db, provider, marketplace, files, timeProvider, dataProtection, new InvoiceFollowUpJobs(db, timeProvider, configuration),
            DueScan(db, timeProvider, configuration), new ManualOrderInvoiceDelivery(db, marketplace, timeProvider),
            MarketplaceDelivery(db, marketplace, timeProvider, configuration, dataProtection),
            new InvoiceReconcileJob(db, provider, timeProvider, new InvoiceFollowUpJobs(db, timeProvider, configuration)),
            new InvoiceCancellationJob(db, provider, timeProvider, new InvoiceFollowUpJobs(db, timeProvider, configuration)));

    private static MarketplaceInvoiceDelivery MarketplaceDelivery(AppDbContext db, IInvoiceMarketplacePort marketplace, TimeProvider timeProvider, IConfiguration configuration, IDataProtectionProvider dataProtection)
    {
        var confirmation = new InvoiceDeliveryConfirmation(db, marketplace, timeProvider);
        return new(db, marketplace, timeProvider, configuration, dataProtection, confirmation, new InvoiceDeliverySend(db, marketplace, timeProvider, confirmation), new OneTimeInvoiceDeliveryAuthority(db));
    }

    public static InvoiceDueScan DueScan(AppDbContext db, TimeProvider timeProvider, IConfiguration configuration) =>
        new(db, timeProvider, configuration, new InvoiceRejectedReplacementWatch(db), new InvoiceFollowUpJobs(db, timeProvider, configuration));
}
