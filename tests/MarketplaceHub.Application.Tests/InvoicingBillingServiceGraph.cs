using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Application.Tests;

// The InvoicingBillingService graph for tests that build the facade by hand: the same wiring the scoped DI registrations make
// (DependencyInjection.AddInvoicingBillingClasses, checked by InvoicingBillingServiceRegistrationTests) over the given
// DbContext, clock and ports: one of each class, the two protectors under their purposes, the review marks reading the
// same workspace reader. The parameters are those of the facade's constructor before its classes came from DI.
internal static class InvoicingBillingServiceGraph
{
    public static InvoicingBillingService Create(
        AppDbContext db,
        CursorCodec cursors,
        IDataProtectionProvider dataProtection,
        IPrivateFileStorage files,
        IConfiguration configuration,
        TimeProvider timeProvider,
        IInvoiceProviderPort invoiceProvider,
        IInvoiceMarketplacePort? marketplace = null)
    {
        var lineResolver = new InvoiceLineResolver(db, timeProvider, invoiceProvider,
            dataProtection.CreateProtector(InvoicingBillingService.TaxIdentityProtectorPurpose));
        var partyProtector = dataProtection.CreateProtector(InvoicingBillingService.PartySnapshotProtectorPurpose);
        var jobCommands = new InvoiceJobCommands(db, files, configuration, timeProvider, lineResolver);
        var linkRevocation = new InvoiceLinkRevocationService(db, timeProvider, marketplace, jobCommands);
        var workspaceReader = new InvoiceWorkspaceReader(db, timeProvider);
        var reviewMarks = new InvoiceReviewMarkService(db, timeProvider, workspaceReader.ReviewCandidatesAsync);
        var returnMoves = new InvoiceReturnMoveService(db, timeProvider);
        var drafts = new InvoiceDraftService(db, timeProvider, invoiceProvider, partyProtector, lineResolver, jobCommands, linkRevocation, workspaceReader);
        var workflow = new InvoiceWorkspaceWorkflow(db, timeProvider, invoiceProvider, partyProtector, jobCommands, drafts, workspaceReader);
        var ownerStatements = new InvoiceOwnerStatements(db, timeProvider, invoiceProvider, jobCommands);
        return new InvoicingBillingService(db, cursors, jobCommands, linkRevocation, workspaceReader, reviewMarks, returnMoves, drafts, workflow, ownerStatements,
            new InvoiceOldInvoiceAdoption(db, timeProvider, invoiceProvider, partyProtector, jobCommands));
    }
}
