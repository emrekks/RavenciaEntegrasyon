using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Reads, for issued sale invoices, whether the document fetch or the marketplace delivery still has to be retried
// (InvoiceDeliveryAutoRetryPolicy) and the state the invoice screens show. The scheduler, the manual "Tekrar Dene", the
// invoice detail and the invoice workspace all read it here, so they never disagree.
internal static class InvoiceDeliveryRetryReader
{
    // Need: what the scheduler does (None when only the owner may send it again); OwnerNeed: what the owner's "Tekrar
    // Gönder" does. An entry exists when either is not None.
    internal sealed record Entry(Guid InvoiceId, InvoiceDeliveryRetryNeed Need, bool HasActiveJob, InvoiceDeliveryRetryView View, InvoiceDeliveryRetryNeed OwnerNeed = InvoiceDeliveryRetryNeed.None)
    {
        public InvoiceDeliveryRetryNeed EffectiveOwnerNeed => OwnerNeed != InvoiceDeliveryRetryNeed.None ? OwnerNeed : Need;
    }

    public static async Task<IReadOnlyDictionary<Guid, Entry>> LoadAsync(AppDbContext db, Guid tenantId, IReadOnlyCollection<Guid> invoiceIds, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (invoiceIds.Count == 0) return new Dictionary<Guid, Entry>();
        var ids = invoiceIds.Distinct().ToArray();
        var invoices = await db.Invoices.AsNoTracking()
            .Where(invoice => invoice.TenantId == tenantId && ids.Contains(invoice.Id)
                && invoice.SequencePurpose == "SALE" && invoice.OriginalInvoiceId == null
                && invoice.ExternalReference != null
                && (invoice.Status == InvoiceStatus.Accepted || invoice.Status == InvoiceStatus.MarketplaceFailed || invoice.Status == InvoiceStatus.MarketplacePending
                    || invoice.Status == InvoiceStatus.ManualReview && invoice.LastErrorCode == InvoiceMarketplaceRetryPolicy.AutomaticRecoveryExhausted))
            .Select(invoice => new { invoice.Id, invoice.OrderId, invoice.Status, invoice.LastErrorCode, invoice.IssuedAt, invoice.CreatedAt, invoice.UpdatedAt, invoice.DeliveryRetryAttempts, invoice.DeliveryRetryNextAt })
            .ToListAsync(cancellationToken);
        if (invoices.Count == 0) return new Dictionary<Guid, Entry>();
        var candidateIds = invoices.Select(invoice => invoice.Id).ToArray();
        // A cancelled order's issued invoice is never sent again (scan A-2): it waits for its e-Arşiv cancellation
        // (InvoiceAdjustmentTracking moves it to AdjustmentRequired at the next invoice scan).
        var orderIds = invoices.Select(invoice => invoice.OrderId).Distinct().ToArray();
        var cancelledOrders = (await db.Orders.AsNoTracking()
                .Where(order => order.TenantId == tenantId && orderIds.Contains(order.Id) && (order.DerivedStatus == "CANCELLED" || order.DerivedStatus == "CANCELED"))
                .Select(order => order.Id).ToListAsync(cancellationToken))
            .ToHashSet();
        var documented = (await db.InvoiceDocuments.AsNoTracking()
                .Where(document => document.TenantId == tenantId && candidateIds.Contains(document.InvoiceId) && document.PermanentUrl != null)
                .Select(document => document.InvoiceId).Distinct().ToListAsync(cancellationToken))
            .ToHashSet();
        var stateRows = await db.MarketplaceDeliveryStates.AsNoTracking()
            .Where(state => state.TenantId == tenantId && candidateIds.Contains(state.InvoiceId))
            .Select(state => new { state.InvoiceId, state.Status, state.ConnectionId, state.PackageId }).ToListAsync(cancellationToken);
        var states = stateRows.ToLookup(state => state.InvoiceId, state => state.Status);
        // n11, Pazarama and PTT AVM settle an uncertain delivery by sending it again (report item 11).
        var stateConnectionIds = stateRows.Select(state => state.ConnectionId).Distinct().ToArray();
        var uncertainRetriedConnections = stateConnectionIds.Length == 0 ? [] : (await db.PlatformConnections.AsNoTracking()
                .Where(connection => connection.TenantId == tenantId && stateConnectionIds.Contains(connection.Id))
                .Select(connection => new { connection.Id, connection.PlatformCode }).ToListAsync(cancellationToken))
            .Where(connection => InvoiceDeliveryAutoRetryPolicy.RetriesUncertainDelivery(connection.PlatformCode))
            .Select(connection => connection.Id).ToHashSet();
        var uncertainRetried = stateRows.GroupBy(state => state.InvoiceId)
            .ToDictionary(group => group.Key, group => group.All(state => uncertainRetriedConnections.Contains(state.ConnectionId)));
        // Every invoice job is keyed "{type}:{invoiceId}:..." (InvoiceJobCommands.AddJob, EnqueueAutomaticJob,
        // the delivery recovery), so the key prefix finds an invoice's fetch and delivery jobs. All candidates' jobs are
        // read in one query and handed out by their prefix.
        var prefixOwners = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var candidateId in candidateIds)
        {
            prefixOwners[$"{InvoicingJobTypes.InvoiceDocumentFetch}:{candidateId}:"] = candidateId;
            prefixOwners[$"{InvoicingJobTypes.MarketplaceDelivery}:{candidateId}:"] = candidateId;
            prefixOwners[$"{InvoicingJobTypes.InvoiceReconcile}:{candidateId}:"] = candidateId;
        }
        var jobPrefixes = prefixOwners.Keys.ToArray();
        var jobRows = await db.IntegrationJobs.AsNoTracking()
            .Where(job => job.TenantId == tenantId && jobPrefixes.Any(prefix => job.JobDedupKey.StartsWith(prefix)))
            .Select(job => new { job.JobDedupKey, job.JobType, job.Status, job.CreatedAt, job.PayloadJson })
            .ToListAsync(cancellationToken);
        var jobsByInvoice = jobRows
            .Select(job => (Owner: OwnerOf(job.JobDedupKey, prefixOwners), Job: job))
            .Where(row => row.Owner is not null)
            .ToLookup(row => row.Owner!.Value, row => row.Job);
        var entries = new Dictionary<Guid, Entry>();
        foreach (var invoice in invoices)
        {
            var jobs = jobsByInvoice[invoice.Id].ToList();
            var hasActiveJob = jobs.Any(job => job.Status is JobStatus.Pending or JobStatus.Leased or JobStatus.RetryScheduled);
            // An Accepted or MarketplaceFailed invoice is retried only after a delivery that failed retryably: the latest
            // delivery job used up its retries (Dead). One that was refused (Blocked: a missing package, a refused
            // precondition) or stopped for review stays with the owner, as the never-queued recovery leaves it. A
            // MarketplacePending one that sent nothing is retried once its latest delivery job ended, however it ended.
            var latestDeliveryJob = jobs.Where(job => job.JobType == InvoicingJobTypes.MarketplaceDelivery)
                .OrderByDescending(job => job.CreatedAt).Select(job => (JobStatus?)job.Status).FirstOrDefault();
            var latestEnded = latestDeliveryJob is { } latest && latest is not (JobStatus.Pending or JobStatus.Leased or JobStatus.RetryScheduled);
            var deliveryStates = states[invoice.Id].ToArray();
            var retriesUncertain = uncertainRetried.GetValueOrDefault(invoice.Id);
            var orderCancelled = cancelledOrders.Contains(invoice.OrderId);
            var need = InvoiceDeliveryAutoRetryPolicy.Need(invoice.Status, true, documented.Contains(invoice.Id),
                deliveryStates, latestEnded, invoice.LastErrorCode, latestDeliveryJobDead: latestDeliveryJob == JobStatus.Dead, uncertainRetried: retriesUncertain, orderCancelled: orderCancelled);
            // A link the closing of the tenant left unsent is the owner's to send.
            if (need == InvoiceDeliveryRetryNeed.Deliver && InvoiceDeliveryJobHygiene.StoppedByClosing(jobs.Where(job => job.JobType == InvoicingJobTypes.MarketplaceDelivery).Select(job => (job.Status, job.PayloadJson, job.CreatedAt))).Count > 0)
                need = InvoiceDeliveryRetryNeed.None;
            // The owner's "Tekrar Gönder" stands for an issued invoice that did not reach the marketplace: a failed one
            // (also one the marketplace refused), a pending one that sent nothing once its delivery job ended, and on n11,
            // Pazarama and PTT AVM a pending one whose delivery is uncertain. An Accepted one keeps the scheduler's path
            // (its first delivery may still be on its way).
            // Also one the automatic recovery put in review once its attempts ran out (review 2 Dec 2026).
            // Confirmed rows do not stand in its way while another package has none (the delivery stopped before it): that one is still unsent.
            var ownerStates = deliveryStates.Length > 0 && deliveryStates.All(state => state == "CONFIRMED")
                && await InvoiceDeliveryRecoveryRules.MissesTargetAsync(db, tenantId, invoice.Id, [.. stateRows.Where(state => state.InvoiceId == invoice.Id).Select(state => state.PackageId)], cancellationToken)
                ? [] : deliveryStates;
            var ownerNeed = invoice.Status == InvoiceStatus.MarketplaceFailed || invoice.Status == InvoiceStatus.MarketplacePending && latestEnded
                || invoice.Status == InvoiceStatus.ManualReview && invoice.LastErrorCode == InvoiceMarketplaceRetryPolicy.AutomaticRecoveryExhausted && !hasActiveJob
                ? InvoiceDeliveryAutoRetryPolicy.Need(invoice.Status, true, documented.Contains(invoice.Id), ownerStates, latestEnded, invoice.LastErrorCode, owner: true, uncertainRetried: retriesUncertain, orderCancelled: orderCancelled)
                : InvoiceDeliveryRetryNeed.None;
            if (need == InvoiceDeliveryRetryNeed.None && ownerNeed == InvoiceDeliveryRetryNeed.None) continue;
            var view = InvoiceDeliveryAutoRetryPolicy.Describe(invoice.DeliveryRetryAttempts, invoice.DeliveryRetryNextAt,
                invoice.IssuedAt ?? invoice.CreatedAt, invoice.UpdatedAt, hasActiveJob, need != InvoiceDeliveryRetryNeed.None ? need : ownerNeed,
                invoice.LastErrorCode, now, ScheduledJobProducer.InvoiceDueScanIntervalSeconds, automatic: need != InvoiceDeliveryRetryNeed.None);
            entries[invoice.Id] = new(invoice.Id, need, hasActiveJob, view, ownerNeed);
        }
        return entries;
    }

    // The invoice whose "{type}:{invoiceId}:" prefix opens the key: the key up to and including its second colon.
    private static Guid? OwnerOf(string dedupKey, IReadOnlyDictionary<string, Guid> prefixOwners)
    {
        var first = dedupKey.IndexOf(':');
        var second = first < 0 ? -1 : dedupKey.IndexOf(':', first + 1);
        return second >= 0 && prefixOwners.TryGetValue(dedupKey[..(second + 1)], out var owner) ? owner : null;
    }

    // A fetch of the stored invoice's document, keyed per attempt so an earlier fetch (the one after acceptance, a
    // previous retry) never blocks it. The key travels in the payload: the delivery that follows the document is keyed
    // by it too (InvoiceDocumentFetchJob).
    public static IntegrationJob NewDocumentFetchJob(Invoice invoice, string retryKey, int priority, string correlationId, DateTimeOffset now, string triggerType = "system")
    {
        var payload = JsonSerializer.Serialize(new { invoiceId = invoice.Id, deliveryRetryKey = retryKey });
        var dedup = $"{InvoicingJobTypes.InvoiceDocumentFetch}:{invoice.Id}:{retryKey}";
        return IntegrationJobFactory.New(new IntegrationJobRequest(invoice.TenantId, invoice.ProviderConnectionId, InvoicingJobTypes.InvoiceDocumentFetch, payload, dedup, correlationId, now)
        {
            Priority = priority,
            TriggerType = triggerType
        });
    }

    // Records an automatic attempt: the count goes up and the next one is scheduled, or none after the last.
    public static void RecordAutomaticAttempt(Invoice invoice, DateTimeOffset now)
    {
        InvoiceStatusTransition.CountDeliveryAttempt(invoice);
        InvoiceStatusTransition.SetDeliveryRetryNextAt(invoice, InvoiceDeliveryAutoRetryPolicy.DelayAfter(invoice.DeliveryRetryAttempts) is { } delay ? now + delay : null);
    }

    // A manual retry starts the count again; the automatic attempts follow it after the first wait.
    public static void RecordManualAttempt(Invoice invoice, DateTimeOffset now)
    {
        InvoiceStatusTransition.SetDeliveryRetry(invoice, 0, now + InvoiceDeliveryAutoRetryPolicy.DelayAfter(1)!.Value);
    }

    internal static string ReadRetryKey(string payloadJson)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("deliveryRetryKey", out var value)
                && value.ValueKind == JsonValueKind.String
                    ? value.GetString() ?? string.Empty
                    : string.Empty;
        }
        catch (JsonException) { return string.Empty; }
    }
}
