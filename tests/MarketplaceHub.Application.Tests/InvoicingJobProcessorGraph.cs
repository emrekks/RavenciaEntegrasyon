using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Application.Tests;

// The InvoicingJobProcessor graph for tests that build the processor by hand: the same wiring the DI registrations make
// (DependencyInjection.AddInvoicingJobClasses, checked by InvoicingJobProcessorRegistrationTests) over the given DbContext,
// clock, configuration and ports: the processor and its due scan each with a follow-up jobs object of their own, the due
// scan with its refused-and-replaced watch. The parameters are those of the processor's (and the due scan's) constructor before.
internal static class InvoicingJobProcessorGraph
{
    public static InvoicingJobProcessor Create(AppDbContext db, IInvoiceProviderPort provider, IInvoiceMarketplacePort marketplace, IPrivateFileStorage files,
        TimeProvider timeProvider, IConfiguration configuration, IDataProtectionProvider dataProtection) =>
        new(db, provider, marketplace, files, timeProvider, configuration, dataProtection, new InvoiceFollowUpJobs(db, timeProvider, configuration),
            DueScan(db, timeProvider, configuration), new ManualOrderInvoiceDelivery(db, marketplace, timeProvider));

    public static InvoiceDueScan DueScan(AppDbContext db, TimeProvider timeProvider, IConfiguration configuration) =>
        new(db, timeProvider, configuration, new InvoiceRejectedReplacementWatch(db), new InvoiceFollowUpJobs(db, timeProvider, configuration));
}
