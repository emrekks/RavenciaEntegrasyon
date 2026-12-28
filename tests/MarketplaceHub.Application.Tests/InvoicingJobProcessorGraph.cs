using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace MarketplaceHub.Application.Tests;

// The InvoicingJobProcessor graph for tests that build the processor by hand: the same wiring the DI registrations make
// (DependencyInjection.AddInvoicingJobClasses, checked by InvoicingJobProcessorRegistrationTests) over the given DbContext,
// clock, configuration and ports: the due scan, the submission, the document, the status read and the cancellation each with a follow-up jobs
// object of their own, the due scan with its refused-and-replaced watch, the marketplace delivery and its send over one confirmation, the stage
// probe over the processor's own submission, status read and document jobs. The parameters are those of the processor's (and the due scan's)
// constructor before.
internal static class InvoicingJobProcessorGraph
{
    public static InvoicingJobProcessor Create(AppDbContext db, IInvoiceProviderPort provider, IInvoiceMarketplacePort marketplace, IPrivateFileStorage files,
        TimeProvider timeProvider, IConfiguration configuration, IDataProtectionProvider dataProtection)
    {
        InvoiceFollowUpJobs FollowUps() => new(db, timeProvider, configuration);
        var reconcile = new InvoiceReconcileJob(db, provider, timeProvider, FollowUps());
        var submission = new InvoiceSubmissionJob(db, provider, marketplace, timeProvider, dataProtection, FollowUps());
        var documentFetch = new InvoiceDocumentFetchJob(db, provider, files, timeProvider, FollowUps());
        return new(db, provider, timeProvider, DueScan(db, timeProvider, configuration), new ManualOrderInvoiceDelivery(db, marketplace, timeProvider),
            MarketplaceDelivery(db, marketplace, timeProvider, configuration, dataProtection), reconcile, new InvoiceCancellationJob(db, provider, timeProvider, FollowUps()),
            submission, documentFetch, new InvoiceStageProbeJob(db, timeProvider, submission, reconcile, documentFetch),
            new StoreClaims(db, new TokenHasher(new byte[32]), dataProtection, configuration, timeProvider, NullLogger<StoreClaims>.Instance));
    }

    private static MarketplaceInvoiceDelivery MarketplaceDelivery(AppDbContext db, IInvoiceMarketplacePort marketplace, TimeProvider timeProvider, IConfiguration configuration, IDataProtectionProvider dataProtection)
    {
        var confirmation = new InvoiceDeliveryConfirmation(db, marketplace, timeProvider);
        return new(db, marketplace, timeProvider, configuration, dataProtection, confirmation, new InvoiceDeliverySend(db, marketplace, timeProvider, confirmation));
    }

    public static InvoiceDueScan DueScan(AppDbContext db, TimeProvider timeProvider, IConfiguration configuration) =>
        new(db, timeProvider, configuration, new InvoiceRejectedReplacementWatch(db), new InvoiceFollowUpJobs(db, timeProvider, configuration));
}
