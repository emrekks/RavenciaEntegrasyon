using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// Write gates, plan item 6 phase F1: the shadow comparisons of the paths that live in files the code-size ratchet does not let
// grow (InvoicingJobProcessor, CatalogService). Each takes the path's own decision, hands it to WriteGateShadow, and returns it
// unchanged (unless its family's switch is on: phase F2, WriteGateDecision), so a call replaces a term of an existing expression.
internal static class WriteGateShadowHooks
{
    private const string InvoicePath = "InvoicingJobProcessor.QueueMarketplaceDeliveryAfterDocument";

    // InvoicingJobProcessor.QueueMarketplaceDeliveryAfterDocument: skip is InvoiceMarketplaceAutoDeliveryPolicy.SkipReason (null:
    // the invoice is queued for delivery). Compared with the InvoiceQueue stage, which takes the document link as ready: a missing
    // link is an item condition that also hides every other reason, so that answer is not compared. With the InvoiceLink switch on
    // (default off) the stage must also pass; a refusal keeps the policy's own code.
    public static async Task<string?> InvoiceQueueAsync(AppDbContext db, IConfiguration configuration, Guid tenantId, PlatformConnection? connection, string? skip, CancellationToken cancellationToken)
    {
        if (connection is null || skip == InvoiceMarketplaceAutoDeliveryPolicy.LinkMissingCode) return skip;
        await WriteGateShadow.Current.CompareAsync(db, configuration, InvoicePath, tenantId, connection.Id, skip is null, cancellationToken, WriteGateStage.InvoiceQueue);
        var verdict = await WriteGateDecision.DecideByIdAsync(db, configuration, WriteGateFamily.InvoiceLink, InvoicePath, WriteGateStage.InvoiceQueue, tenantId, connection.Id, skip is null, cancellationToken);
        return verdict.Allowed ? null : skip ?? WriteGateDecision.InvoiceSkip(verdict.Reasons);
    }
}
