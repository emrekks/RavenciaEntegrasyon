using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// The follow-up jobs of an invoice that the invoice jobs and the invoice due scan queue (a status read, a document fetch, the
// marketplace delivery after the document) and the delivery gate they share. Moved out of InvoicingJobProcessor unchanged
// (slice I-d); the submission, document, status read and cancellation jobs and InvoiceDueScan each get their own from DI (transient, AddInvoicingJobClasses). The
// write-gate label of QueueMarketplaceDeliveryAfterDocument (WriteGateDecision.InvoiceQueueAsync) keeps its old name: it is data.
internal sealed class InvoiceFollowUpJobs(AppDbContext db, TimeProvider timeProvider, IConfiguration configuration)
{
    // Shopify takes the invoice only with the write_orders scope its connection test recorded; the adapter checks the same.
    internal async Task<bool> ShopifyWriteScopeVerifiedAsync(Guid tenantId, PlatformConnection? connection, CancellationToken cancellationToken)
    {
        if (connection is null || !string.Equals(connection.PlatformCode, PlatformCodes.Shopify, StringComparison.OrdinalIgnoreCase)) return false;
        var evidence = await db.PlatformCapabilities.AsNoTracking()
            .Where(item => item.TenantId == tenantId && item.ConnectionId == connection.Id && item.Code == InvoicingCapabilities.InvoiceDeliver)
            .ToListAsync(cancellationToken);
        return evidence.Count == 1 && CapabilityEvidencePolicy.IsVerifiedWriteCapability(evidence[0], connection, InvoicingCapabilities.InvoiceDeliver);
    }

    internal async Task QueueMarketplaceDeliveryAfterDocument(Guid tenantId, Invoice invoice, string? permanentUrl, string correlationId, CancellationToken cancellationToken, string retryKey = "")
    {
        // Only an accepted invoice is delivered; any other status (cancelled, in review...) has its own path. A retry
        // also delivers one whose earlier delivery failed (MarketplaceFailed) or sent nothing (MarketplacePending without
        // a delivery state, InvoiceDeliveryRetryReader), never one in review or being cancelled.
        var retrying = !string.IsNullOrEmpty(retryKey);
        if (!(invoice.Status == InvoiceStatus.Accepted || retrying && invoice.Status is InvoiceStatus.MarketplaceFailed or InvoiceStatus.MarketplacePending)) return;
        var packages = await InvoiceDeliveryRecoveryRules.DeliveryTargetPackages(db, tenantId, invoice).ToListAsync(cancellationToken);
        var marketplaceConnectionIds = packages.Select(item => item.ConnectionId).Distinct().ToArray();
        if (marketplaceConnectionIds.Length == 0)
        {
            RecordAutomaticDeliverySkip(invoice, InvoiceMarketplaceAutoDeliveryPolicy.PackageMissingCode);
            return;
        }
        if (marketplaceConnectionIds.Length > 1)
        {
            InvoiceStatusTransition.Move(invoice, InvoiceStatus.ManualReview, "INVOICE_PACKAGE_CONNECTION_MISMATCH");
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            return;
        }
        var marketplaceConnectionId = marketplaceConnectionIds[0];
        var environments = await db.PlatformConnections.AsNoTracking()
            .Where(connection => connection.TenantId == tenantId && (connection.Id == invoice.ProviderConnectionId || connection.Id == marketplaceConnectionId))
            .Select(connection => new { connection.Id, connection.Environment })
            .ToDictionaryAsync(connection => connection.Id, connection => connection.Environment, cancellationToken);
        environments.TryGetValue(invoice.ProviderConnectionId, out var providerEnvironment);
        environments.TryGetValue(marketplaceConnectionId, out var marketplaceEnvironment);
        if (!InvoiceDeliveryEnvironmentPolicy.IsCompatible(providerEnvironment, marketplaceEnvironment))
        {
            InvoiceStatusTransition.Move(invoice, InvoiceStatus.ManualReview, InvoiceDeliveryEnvironmentPolicy.MismatchErrorCode);
            invoice.UpdatedAt = timeProvider.GetUtcNow();
            invoice.BumpVersion();
            return;
        }
        // Every marketplace with a delivery adapter is gated the same way (InvoiceMarketplaceAutoDeliveryPolicy). The
        // hand-kept INVOICE_DELIVER capability record no longer gates it: a stale "Unknown" (n11 after a credential
        // rotation) silently kept issued invoices off the marketplace.
        var marketplaceConnection = await db.PlatformConnections.AsNoTracking()
            .SingleOrDefaultAsync(connection => connection.TenantId == tenantId && connection.Id == marketplaceConnectionId, cancellationToken);
        // A store that only the closing of the workspace made passive is judged as it will be when it is back: the job waits for it in the queue.
        var status = marketplaceConnection is null ? null : TenantReopening.StatusToComeBackTo(marketplaceConnection);
        var comesBack = status != marketplaceConnection?.Status;
        var skip = marketplaceConnection is null
            ? InvoiceMarketplaceAutoDeliveryPolicy.ConnectionNotLiveCode
            : InvoiceMarketplaceAutoDeliveryPolicy.SkipReason(
                marketplaceConnection.PlatformCode,
                status!,
                marketplaceConnection.Environment,
                marketplaceConnection.SettingsJson,
                configuration.GetValue<bool>("FeatureFlags:ExternalWrites"),
                configuration.GetValue<bool>("FeatureFlags:InvoiceMarketplaceDeliveryWrites"),
                !string.IsNullOrWhiteSpace(permanentUrl),
                await ShopifyWriteScopeVerifiedAsync(tenantId, marketplaceConnection, cancellationToken));
        if (!comesBack) skip = await WriteGateDecision.InvoiceQueueAsync(db, configuration, tenantId, marketplaceConnection, skip, cancellationToken);
        if (skip is not null)
        {
            RecordAutomaticDeliverySkip(invoice, skip);
            return;
        }
        await EnqueueAutomaticJob(tenantId, marketplaceConnectionId, invoice.Id, InvoicingJobTypes.MarketplaceDelivery, retrying ? $"after-document:{retryKey}" : "after-document", correlationId, cancellationToken);
    }

    // The invoice stays Accepted; the code tells the invoice screen (and the orders list, IssuedInvoiceNotOnPlatform)
    // that it was not sent to the marketplace and why. A later delivery clears it.
    private void RecordAutomaticDeliverySkip(Invoice invoice, string code)
    {
        InvoiceStatusTransition.SetErrorCode(invoice, code);
        invoice.UpdatedAt = timeProvider.GetUtcNow();
        invoice.BumpVersion();
    }

    internal async Task EnqueueAutomaticJob(Guid tenantId, Guid connectionId, Guid invoiceId, string jobType, string suffix, string correlationId, CancellationToken cancellationToken)
    {
        var dedup = DedupKey(jobType, invoiceId, suffix);
        // The key first, then the delivery hold, then the priority lookup: a key already taken costs no further query.
        if (await Jobs.JobEnqueuer.KeyTakenAsync(db, tenantId, jobType, dedup, cancellationToken)) return;
        // At most one delivery job of an invoice waits, runs or sits in review at a time, whatever key started it: a
        // later trigger adds none next to it. The owner's own retry (its key carries "delivery-retry:manual:") is not held
        // by a job in review, only by one that still runs.
        if (jobType == InvoicingJobTypes.MarketplaceDelivery
            && await InvoiceDeliveryJobHygiene.AutomaticDeliveryHeldAsync(db, tenantId, invoiceId, null,
                reviewHolds: !suffix.Contains(":delivery-retry:manual:", StringComparison.Ordinal), cancellationToken)) return;
        // Status check, document and marketplace delivery follow a submission the user waits for, so they run in
        // the user lane, at the pace of that submission: a single click's chain stays ahead of a bulk confirmation,
        // and a bulk (or scheduler-started) chain yields to single user actions.
        var needle = invoiceId.ToString();
        var submitPriority = await db.IntegrationJobs.AsNoTracking()
            .Where(job => job.TenantId == tenantId && job.JobType == InvoicingJobTypes.InvoiceSubmit && job.PayloadJson.Contains(needle))
            .OrderByDescending(job => job.CreatedAt)
            .Select(job => (int?)job.Priority)
            .FirstOrDefaultAsync(cancellationToken);
        AddAutomaticJob(tenantId, connectionId, invoiceId, jobType, suffix, correlationId, submitPriority);
    }

    // The job alone, without the lookups above (InvoiceSubmissionJob.QueueStatusRead, when they fail): a key already taken is then
    // refused by the unique index at the save, and an unknown pace (null) is the bulk one.
    internal void AddAutomaticJob(Guid tenantId, Guid connectionId, Guid invoiceId, string jobType, string suffix, string correlationId, int? submitPriority) =>
        Jobs.JobEnqueuer.Add(db, new IntegrationJobRequest(tenantId, connectionId, jobType, JsonSerializer.Serialize(new { invoiceId }), DedupKey(jobType, invoiceId, suffix), correlationId, timeProvider.GetUtcNow())
        { Priority = JobPriorityPolicy.ForFollowUp(submitPriority), TriggerType = "user" });

    private static string DedupKey(string jobType, Guid invoiceId, string suffix) => $"{jobType}:{invoiceId}:{suffix}";
}
