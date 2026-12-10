using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// Write gates, plan item 6 phase F1: the shadow comparisons of the paths that live in files the code-size ratchet does not let
// grow (InvoicingJobProcessor, CatalogService). Each takes the path's own decision, hands it to WriteGateShadow, and returns it
// unchanged, so a call replaces a term of an existing expression and adds no line to the path. None of them decides anything.
internal static class WriteGateShadowHooks
{
    // InvoicingJobProcessor.QueueMarketplaceDeliveryAfterDocument: skip is InvoiceMarketplaceAutoDeliveryPolicy.SkipReason (null:
    // the invoice is queued for delivery). Compared with the InvoiceQueue stage, which takes the document link as ready: a missing
    // link is an item condition that also hides every other reason, so that answer is not compared.
    public static async Task<string?> InvoiceQueueAsync(AppDbContext db, IConfiguration configuration, Guid tenantId, PlatformConnection? connection, string? skip, CancellationToken cancellationToken)
    {
        if (connection is not null && skip != InvoiceMarketplaceAutoDeliveryPolicy.LinkMissingCode)
            await WriteGateShadow.Current.CompareAsync(db, configuration, "InvoicingJobProcessor.QueueMarketplaceDeliveryAfterDocument", tenantId, connection.Id, skip is null, cancellationToken, WriteGateStage.InvoiceQueue);
        return skip;
    }
}
