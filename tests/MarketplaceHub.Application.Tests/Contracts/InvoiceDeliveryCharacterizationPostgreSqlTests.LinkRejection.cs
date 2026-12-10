using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// The provider-link refusal of a delivery (E-Faturam's permanent URL missing or unusable: nothing is sent and the panel link does not
// take its place) writes the refusal's code on the invoice ALWAYS; only the move to MarketplaceFailed is guarded by what a background
// job may do to the invoice (InvoiceDeliveryGuardPolicy.BackgroundMayMove). An invoice the owner holds in ManualReview (or any status
// the job may not move) keeps its status and shows the reason of the refusal: the owner's rule "a missing provider link stops the
// delivery, no fallback" stays visible. Written against the code before the invoice state's single door (c9175c7cc).
public sealed partial class InvoiceDeliveryCharacterizationPostgreSqlTests
{
    [PostgreSqlTheory]
    // ManualReview never reaches the refusal: an earlier check of the delivery stops it first and leaves the invoice as it was.
    [InlineData(InvoiceStatus.ManualReview, InvoiceStatus.ManualReview, true)]
    [InlineData(InvoiceStatus.UnknownResult, InvoiceStatus.UnknownResult)]
    [InlineData(InvoiceStatus.Ready, InvoiceStatus.Ready)]
    [InlineData(InvoiceStatus.ValidationFailed, InvoiceStatus.ValidationFailed)]
    [InlineData(InvoiceStatus.Submitting, InvoiceStatus.Submitting)]
    [InlineData(InvoiceStatus.MarketplacePending, InvoiceStatus.MarketplaceFailed)]
    [InlineData(InvoiceStatus.MarketplaceFailed, InvoiceStatus.MarketplaceFailed)]
    [InlineData(InvoiceStatus.Submitted, InvoiceStatus.MarketplaceFailed)]
    [InlineData(InvoiceStatus.Accepted, InvoiceStatus.MarketplaceFailed)]
    public async Task AProviderLinkRefusalAlwaysWritesItsCodeAndMovesOnlyWhatABackgroundJobMayMove(InvoiceStatus before, InvoiceStatus after, bool stoppedEarlier = false)
    {
        var refusal = MarketplaceInvoiceLinkPolicy.ProviderLinkRejection(PlatformCodes.Trendyol, "")!.Value;
        Assert.Equal(InvoiceDeliveryGuardPolicy.BackgroundMayMove(before, InvoiceStatus.MarketplaceFailed), after == InvoiceStatus.MarketplaceFailed);
        var w = await World.CreateAsync(fixture, PlatformCodes.Trendyol, [new Spec("lr") { PdfUrl = "", InvoiceStatus = before, InvoiceLastErrorCode = "EARLIER_ERROR" }]);
        await w.StepAsync("url-missing", w.Payload("lr"), Ports([Fresh]));

        await using var check = fixture.CreateContext();
        var invoice = await check.Invoices.AsNoTracking().SingleAsync(x => x.Id == w.Cases["lr"].InvoiceId);
        Assert.Equal((after, stoppedEarlier ? "EARLIER_ERROR" : refusal.Code), (invoice.Status, invoice.LastErrorCode));
    }
}
