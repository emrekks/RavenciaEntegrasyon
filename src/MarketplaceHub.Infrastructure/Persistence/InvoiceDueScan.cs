using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Persistence;

// The invoice due scan (INVOICE_DUE_SCAN): issuing deadlines and overdue issues, the adjustment flags, the marketplace delivery
// recovery and retries, the refused-and-replaced watch, and the closing of delivery jobs that have nothing left to do. Moved
// out of InvoicingJobProcessor unchanged (slice I-d); DI builds it (AddInvoicingJobClasses) on the scope's context, clock and configuration.
// Everything is tracked and stored by ScanDue's one last save, except the deadlines (a guarded ExecuteUpdate) and the job
// hygiene's guarded updates.
internal sealed class InvoiceDueScan(AppDbContext db, TimeProvider timeProvider, IConfiguration configuration, InvoiceRejectedReplacementWatch rejectedReplacementWatch,
    InvoiceFollowUpJobs followUpJobs)
{
    internal async Task<bool> ScanDue(Guid tenantId, CancellationToken cancellationToken)
    {
        // DueAt is the issuing deadline (delivery + InvoiceDueDays), so only sale invoices the provider does not hold yet are overdue.
        var now = timeProvider.GetUtcNow();
        await FillMissingIssueDeadlines(tenantId, cancellationToken);
        var due = await db.Invoices.AsNoTracking().Where(x => x.TenantId == tenantId && x.SequencePurpose == "SALE" && x.ExternalReference == null && x.DueAt != null && x.DueAt < now
            && x.Status != InvoiceStatus.Cancelled && x.Status != InvoiceStatus.CancelledLocal && x.Status != InvoiceStatus.Rejected).Select(x => x.Id).ToListAsync(cancellationToken);
        foreach (var invoiceId in due)
        {
            var key = $"invoice-due:{invoiceId:N}"; var issue = await db.OperationalIssues.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.DedupeKey == key, cancellationToken);
            if (issue is null) db.OperationalIssues.Add(new OperationalIssue
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                DedupeKey = key,
                Code = "INVOICE_DUE_REVIEW",
                Summary = "Vadesi geçen fatura manuel inceleme bekliyor.",
                Status = IssueStatus.Open,
                FirstSeenAt = now,
                LastSeenAt = now,
                OccurrenceCount = 1
            });
            else
            {
                if (issue.Status == IssueStatus.Resolved) IssueRecorder.Reopen(issue, now);
                issue.LastSeenAt = now;
                issue.OccurrenceCount++;
            }
        }
        // Issued, cancelled or given more time since: the warning goes with its reason, not a month later.
        var dueKeys = due.Select(invoiceId => $"invoice-due:{invoiceId:N}").ToArray();
        foreach (var settled in await db.OperationalIssues.Where(x => x.TenantId == tenantId && x.Code == "INVOICE_DUE_REVIEW" && x.Status != IssueStatus.Resolved
                     && x.DedupeKey.StartsWith("invoice-due:") && !dueKeys.Contains(x.DedupeKey)).ToListAsync(cancellationToken))
            IssueRecorder.Close(settled, now);
        await InvoiceAdjustmentTracking.FlagAdjustmentsAsync(db, tenantId, now, cancellationToken);
        await QueueLinksDueAgain(tenantId, now, cancellationToken);
        await InvoiceAdjustmentTracking.KeepAdjustmentNotesOpenAsync(db, tenantId, now, cancellationToken);
        await QueuePendingMarketplaceDeliveryRecovery(tenantId, now, cancellationToken);
        await QueueDeliveryRetries(tenantId, now, cancellationToken);
        var watchNotices = await rejectedReplacementWatch.QueueRejectedReplacementWatch(tenantId, now, cancellationToken);
        await CloseDeliveryJobsSettledElsewhere(tenantId, now, cancellationToken);
        // Catch-up for the cancel paths: stopped delivery jobs of an invoice cancelled for good close here too.
        await InvoiceDeliveryJobHygiene.CloseStoppedJobsOfCancelledInvoicesAsync(db, tenantId, null, now, "invoice-due-scan", cancellationToken);
        await db.SaveChangesAsync(cancellationToken); await InvoiceProblemNotices.RecordAsync(db, watchNotices); return true;
    }

    // The link an order read held back because the whole order had come back goes out once the return is taken back (16 Dec 2026). Here and
    // not in the read: this scan moved the invoice to AdjustmentRequired, sees every invoice whether its order is read again or not, and
    // queues at most one delivery job (EnqueueAutomaticJob). No 14-day window: the invoice was delivered before, as for the read's own
    // redelivery. With a write switch off the invoice waits for the recovery below, as any dropped link.
    private async Task QueueLinksDueAgain(Guid tenantId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var dropped = await InvoiceAdjustmentTracking.LiftAdjustmentsAsync(db, tenantId, now, cancellationToken);
        if (!IntegrationRuntimePolicy.AllowsAutomaticInvoiceMarketplaceDeliveryQueue(
                configuration.GetValue<bool>("FeatureFlags:ExternalWrites"),
                configuration.GetValue<bool>("FeatureFlags:InvoiceMarketplaceDeliveryWrites"))) return;
        foreach (var invoice in dropped)
        {
            var permanentUrl = await db.InvoiceDocuments.AsNoTracking()
                .Where(document => document.TenantId == tenantId && document.InvoiceId == invoice.Id && document.PermanentUrl != null)
                .OrderByDescending(document => document.CreatedAt).Select(document => document.PermanentUrl).FirstOrDefaultAsync(cancellationToken);
            await followUpJobs.QueueMarketplaceDeliveryAfterDocument(tenantId, invoice, permanentUrl, $"invoice-due-again:{invoice.Id:N}", cancellationToken, $"due-again:{invoice.Version}");
        }
    }

    // A delivery job that stopped for review (or gave up) while another job of the same invoice confirmed the
    // delivery has nothing left to do: it is closed here instead of waiting for an operator. Only targets whose
    // delivery state is CONFIRMED count (the job's package, or every package of an invoice-level job). The stopped
    // jobs are read newest first, a page at a time, so a backlog of older unsettled ones cannot keep new ones open;
    // each closed job raises its "jobs" event so the job screens show it closed. A Hepsiburada exchange re-send is not one of them
    // (16 Dec 2026): its package was CONFIRMED before the job was made, so that does not say the re-send arrived; it stays with the owner.
    private async Task CloseDeliveryJobsSettledElsewhere(Guid tenantId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        const int pageSize = 200;
        const int maximumPages = 10;
        var since = now.AddDays(-30);
        // Waiting jobs of an invoice that went to review, was cancelled or got its delivery confirmed by any path (a
        // marketplace read, another job) are closed too; the job run closes them at once, this catches the rest.
        var waitingInvoiceIds = (await db.IntegrationJobs.AsNoTracking()
                .Where(job => job.TenantId == tenantId && job.JobType == InvoicingJobTypes.MarketplaceDelivery
                    && (job.Status == JobStatus.Pending || job.Status == JobStatus.RetryScheduled))
                .OrderBy(job => job.CreatedAt)
                .Select(job => job.PayloadJson)
                .Take(500)
                .ToListAsync(cancellationToken))
            .Select(payload => InvoiceDeliveryRecoveryRules.DeliveryJobTarget(payload)?.InvoiceId)
            .OfType<Guid>()
            .Distinct()
            .ToList();
        foreach (var invoiceId in waitingInvoiceIds)
            await InvoiceDeliveryJobHygiene.CloseWaitingJobsAsync(db, tenantId, invoiceId, now, cancellationToken);
        (DateTimeOffset CreatedAt, Guid Id)? before = null;
        for (var page = 0; page < maximumPages; page++)
        {
            var query = db.IntegrationJobs
                .Where(job => job.TenantId == tenantId && job.JobType == InvoicingJobTypes.MarketplaceDelivery
                    && (job.Status == JobStatus.ManualReview || job.Status == JobStatus.Blocked || job.Status == JobStatus.Dead)
                    && job.CreatedAt >= since && !job.JobDedupKey.StartsWith(ExchangeInvoiceResendPolicy.JobKeyPrefix));
            if (before is { } position)
                query = query.Where(job => job.CreatedAt < position.CreatedAt || job.CreatedAt == position.CreatedAt && job.Id.CompareTo(position.Id) < 0);
            var stopped = await query.OrderByDescending(job => job.CreatedAt).ThenByDescending(job => job.Id).Take(pageSize).ToListAsync(cancellationToken);
            if (stopped.Count == 0) return;
            await CloseSettledDeliveryJobs(tenantId, stopped, now, cancellationToken);
            if (stopped.Count < pageSize) return;
            before = (stopped[^1].CreatedAt, stopped[^1].Id);
        }
    }

    private async Task CloseSettledDeliveryJobs(Guid tenantId, List<IntegrationJob> stopped, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var targets = stopped.Select(job => (Job: job, Target: InvoiceDeliveryRecoveryRules.DeliveryJobTarget(job.PayloadJson))).Where(x => x.Target is not null).ToList();
        var invoiceIds = targets.Select(x => x.Target!.Value.InvoiceId).Distinct().ToArray();
        var states = (await db.MarketplaceDeliveryStates.AsNoTracking()
                .Where(state => state.TenantId == tenantId && invoiceIds.Contains(state.InvoiceId))
                .Select(state => new { state.InvoiceId, state.PackageId, state.Status }).ToListAsync(cancellationToken))
            .ToLookup(state => state.InvoiceId);
        foreach (var (job, target) in targets)
        {
            var invoiceStates = states[target!.Value.InvoiceId].ToList();
            var settled = target.Value.PackageId is { } packageId
                ? invoiceStates.Any(state => state.PackageId == packageId && state.Status == "CONFIRMED")
                : invoiceStates.Count > 0 && invoiceStates.All(state => state.Status == "CONFIRMED")
                    && !await InvoiceDeliveryRecoveryRules.MissesTargetAsync(db, tenantId, target.Value.InvoiceId, [.. invoiceStates.Select(state => state.PackageId)], cancellationToken);
            if (!settled) continue;
            Jobs.JobStateMachine.Cancel(db, job, now, InvoiceDeliveryRecoveryRules.DeliverySettledElsewhereCode, "Fatura pazaryerine başka bir işle iletildi ve doğrulandı; bu iş otomatik kapatıldı.", Jobs.JobEvent.Publish);
        }
    }

    // A draft made before its packages were delivered has no issuing deadline; once a package is delivered the deadline
    // is set here (only DueAt: it is derived, so the invoice's version and the operator's If-Match stay as they are).
    private async Task FillMissingIssueDeadlines(Guid tenantId, CancellationToken cancellationToken)
    {
        var open = await db.Invoices.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.SequencePurpose == "SALE" && x.ExternalReference == null && x.DueAt == null
                && x.Status != InvoiceStatus.Cancelled && x.Status != InvoiceStatus.CancelledLocal && x.Status != InvoiceStatus.Rejected)
            .Select(x => new { x.Id, x.OrderId, x.PackageId }).ToListAsync(cancellationToken);
        if (open.Count == 0) return;
        var orderIds = open.Select(x => x.OrderId).Distinct().ToArray();
        var packages = (await db.ShipmentPackages.AsNoTracking()
                .Where(x => x.TenantId == tenantId && orderIds.Contains(x.OrderId) && x.Status != ShipmentPackageStatus.Cancelled)
                .Select(x => new { x.Id, x.OrderId, x.Status, x.StatusOccurredAt }).ToListAsync(cancellationToken))
            .ToLookup(x => x.OrderId);
        foreach (var invoice in open)
        {
            var dueAt = InvoiceWorkspaceLabels.InvoiceIssueDueAt(packages[invoice.OrderId]
                .Where(x => invoice.PackageId == null || x.Id == invoice.PackageId)
                .Select(x => (x.Status, x.StatusOccurredAt)));
            if (dueAt is null) continue;
            await db.Invoices.Where(x => x.TenantId == tenantId && x.Id == invoice.Id && x.DueAt == null)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.DueAt, dueAt), cancellationToken);
        }
    }

    // The invoices whose dropped link is not to be sent now (DroppedLinkAsync): no delivery job is queued only to be refused, and no attempt
    // is used up, while what the order says cannot be read.
    private async Task<HashSet<Guid>> HeldDroppedLinksAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        var dropped = await db.Invoices.AsNoTracking()
            .Where(invoice => invoice.TenantId == tenantId && invoice.SequencePurpose == "SALE" && (invoice.Status == InvoiceStatus.MarketplacePending || invoice.Status == InvoiceStatus.MarketplaceFailed)
                && db.MarketplaceDeliveryStates.Any(state => state.TenantId == tenantId && state.InvoiceId == invoice.Id && state.Status == "REVOKED"))
            .ToListAsync(cancellationToken);
        var held = new HashSet<Guid>();
        foreach (var invoice in dropped)
            if (await InvoiceAdjustmentTracking.DroppedLinkAsync(db, invoice, cancellationToken) != DroppedLink.Due) held.Add(invoice.Id);
        return held;
    }

    private async Task QueuePendingMarketplaceDeliveryRecovery(Guid tenantId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!IntegrationRuntimePolicy.AllowsAutomaticInvoiceMarketplaceDeliveryQueue(
                configuration.GetValue<bool>("FeatureFlags:ExternalWrites"),
                configuration.GetValue<bool>("FeatureFlags:InvoiceMarketplaceDeliveryWrites"))) return;

        var deliveryPlatforms = InvoiceMarketplaceAutoDeliveryPolicy.DeliveryPlatformCodes;
        var heldBack = await HeldDroppedLinksAsync(tenantId, cancellationToken);
        var candidates = await (from state in db.MarketplaceDeliveryStates.AsNoTracking()
                                join invoice in db.Invoices.AsNoTracking()
                                    on new { state.TenantId, Id = state.InvoiceId } equals new { invoice.TenantId, invoice.Id }
                                join package in db.ShipmentPackages.AsNoTracking()
                                    on new { state.TenantId, Id = state.PackageId!.Value } equals new { package.TenantId, package.Id }
                                join connection in db.PlatformConnections.AsNoTracking()
                                    on new { package.TenantId, Id = package.ConnectionId } equals new { connection.TenantId, connection.Id }
                                where invoice.TenantId == tenantId
                                    && invoice.SequencePurpose == "SALE"
                                    && (invoice.Status == InvoiceStatus.MarketplacePending || invoice.Status == InvoiceStatus.MarketplaceFailed)
                                    && (state.Status == "REVOKED" || state.Status == "UNKNOWN" || state.Status == "CONFIRMATION_RETRYABLE" || state.Status == "RETRYABLE_FAILURE")
                                    && state.UpdatedAt <= now.AddMinutes(-2) && !heldBack.Contains(invoice.Id)
                                    && connection.Status == "ACTIVE"
                                    && connection.Environment == "PRODUCTION"
                                    && deliveryPlatforms.Contains(connection.PlatformCode)
                                    && db.InvoiceDocuments.Any(document => document.TenantId == invoice.TenantId && document.InvoiceId == invoice.Id && document.PermanentUrl != null)
                                select new
                                {
                                    invoice.Id,
                                    PackageId = package.Id,
                                    ConnectionId = package.ConnectionId,
                                    StateVersion = state.Version,
                                    StateStatus = state.Status,
                                    StateErrorCode = state.ErrorCode,
                                    StateUpdatedAt = state.UpdatedAt,
                                    connection.PlatformCode,
                                    invoice.DeliveryRetryAttempts,
                                    invoice.DeliveryRetryNextAt,
                                    IssuedAt = invoice.IssuedAt ?? invoice.CreatedAt
                                }).ToListAsync(cancellationToken);
        // An uncertain delivery on n11, Pazarama or PTT AVM is queued only when its resend is due (report item 11), so the
        // recovery does not add a job every five minutes that would only wait, nor any once the resends are used up.
        // Once those resends are used up (or the 14-day window has passed) the invoice goes to review like every other
        // exhausted recovery below; it used to wait silently with no try left and no bell (scan 2 Dec 2026, SF-6).
        var exhaustedRecoveries = new HashSet<Guid>();
        candidates = candidates.Where(candidate =>
        {
            if (candidate.StateStatus != "UNKNOWN"
                || !InvoiceDeliveryAutoRetryPolicy.RetriesUncertainDelivery(candidate.PlatformCode)
                || candidate.StateErrorCode == InvoiceDeliveryAutoRetryPolicy.OwnerRetryCode) return true;
            var due = InvoiceDeliveryAutoRetryPolicy.UncertainResendDue(candidate.DeliveryRetryAttempts, candidate.StateUpdatedAt, candidate.IssuedAt, now);
            if (due == InvoiceDeliveryAutoRetryPolicy.UncertainResend.Exhausted) exhaustedRecoveries.Add(candidate.Id);
            return due == InvoiceDeliveryAutoRetryPolicy.UncertainResend.Now;
        }).ToList();
        // Every other recovery is an automatic attempt, on every marketplace (scan 13 Nov 2026): Trendyol and Shopify used
        // to be queued every five minutes for as long as the delivery stayed open. Each waits for its backoff, and once the
        // attempts or the 14-day window are used up the invoice goes to review, where only the owner's "Tekrar Gönder"
        // sends it. The uncertain resend above keeps its own count in the delivery job.
        candidates = candidates.Where(candidate =>
        {
            if (InvoiceDeliveryRecoveryRules.UncertainResendRecovery(candidate.StateStatus, candidate.PlatformCode)) return true;
            var due = InvoiceDeliveryAutoRetryPolicy.RecoveryDue(candidate.DeliveryRetryAttempts, candidate.DeliveryRetryNextAt, candidate.IssuedAt, now);
            if (due == InvoiceDeliveryAutoRetryPolicy.AutomaticRecovery.Exhausted) exhaustedRecoveries.Add(candidate.Id);
            return due == InvoiceDeliveryAutoRetryPolicy.AutomaticRecovery.Now;
        }).ToList();
        // One exhausted package holds the whole invoice: it goes to review below.
        candidates = candidates.Where(candidate => !exhaustedRecoveries.Contains(candidate.Id)).ToList();

        var bucket = now.ToUnixTimeSeconds() / 300;
        // Sale invoices are order level (PackageId null): their targets are the order's non-cancelled packages,
        // resolved the same way EnqueueDeliveryAsync does, and they must all sit on one marketplace connection.
        // Only invoices issued within the recovery window (14 days), so an old invoice is never sent by surprise, and only
        // those that never had a delivery job: one that ran and stopped before a delivery state was written (a missing
        // package, a refused precondition) is left to the user instead of being queued again every five minutes.
        var issuedSince = now - InvoiceMarketplaceAutoDeliveryPolicy.NeverQueuedRecoveryWindow;
        var acceptedNeverDelivered = await db.Invoices.AsNoTracking()
            .Where(invoice => invoice.TenantId == tenantId
                && invoice.SequencePurpose == "SALE"
                && invoice.Status == InvoiceStatus.Accepted
                && invoice.UpdatedAt <= now.AddMinutes(-2)
                && (invoice.IssuedAt ?? invoice.CreatedAt) >= issuedSince
                && !db.MarketplaceDeliveryStates.Any(state => state.TenantId == invoice.TenantId && state.InvoiceId == invoice.Id)
                && !db.IntegrationJobs.Any(job => job.TenantId == invoice.TenantId && job.JobType == InvoicingJobTypes.MarketplaceDelivery
                    && job.PayloadJson.Contains(invoice.Id.ToString()))
                && db.InvoiceDocuments.Any(document => document.TenantId == invoice.TenantId && document.InvoiceId == invoice.Id && document.PermanentUrl != null))
            .Select(invoice => new { invoice.Id, invoice.OrderId, invoice.PackageId })
            .ToListAsync(cancellationToken);
        // The targets, the deliverable connections and the active and earlier delivery jobs are read in a few set
        // queries instead of several queries per invoice.
        var neverOrderIds = acceptedNeverDelivered.Select(invoice => invoice.OrderId).Distinct().ToArray();
        var neverPackageIds = acceptedNeverDelivered.Where(invoice => invoice.PackageId != null).Select(invoice => invoice.PackageId!.Value).Distinct().ToArray();
        // As DeliveryTargetPackages: an order-level invoice targets the order's current packages (one a resend or a
        // split replaced is left out), a package-level invoice its own package.
        var orderTargetPackages = neverOrderIds.Length == 0 ? [] : await MarketplaceSalesService.CurrentShipmentPackages(db)
            .Where(package => package.TenantId == tenantId && neverOrderIds.Contains(package.OrderId))
            .Select(package => new InvoiceDeliveryRecoveryRules.RecoveryTargetPackage(package.Id, package.OrderId, package.ConnectionId, package.Status)).ToListAsync(cancellationToken);
        var ownTargetPackages = neverPackageIds.Length == 0 ? [] : await db.ShipmentPackages.AsNoTracking()
            .Where(package => package.TenantId == tenantId && neverPackageIds.Contains(package.Id))
            .Select(package => new InvoiceDeliveryRecoveryRules.RecoveryTargetPackage(package.Id, package.OrderId, package.ConnectionId, package.Status)).ToListAsync(cancellationToken);
        // The same gate as the delivery after the document (InvoiceMarketplaceAutoDeliveryPolicy): the documents read
        // above all have their link, and the server switches were checked at the top.
        var liveConnections = await db.PlatformConnections.AsNoTracking()
            .Where(connection => connection.TenantId == tenantId
                && connection.Status == "ACTIVE"
                && connection.Environment == "PRODUCTION"
                && deliveryPlatforms.Contains(connection.PlatformCode))
            .ToListAsync(cancellationToken);
        var deliverableConnections = new HashSet<Guid>();
        foreach (var connection in liveConnections)
        {
            if (InvoiceMarketplaceAutoDeliveryPolicy.SkipReason(connection.PlatformCode, connection.Status, connection.Environment, connection.SettingsJson,
                    true, true, true, await followUpJobs.ShopifyWriteScopeVerifiedAsync(tenantId, connection, cancellationToken)) is null)
                deliverableConnections.Add(connection.Id);
        }
        // A job stopped for the owner's review holds its package too (InvoiceDeliveryJobHygiene): the recovery does not
        // add a job every five minutes next to it, each stopping on the same cause (live 13 Oct 2026).
        var activeDeliveryJobs = await db.IntegrationJobs.AsNoTracking()
            .Where(job => job.TenantId == tenantId && job.JobType == InvoicingJobTypes.MarketplaceDelivery
                && (job.Status == JobStatus.Pending || job.Status == JobStatus.Leased || job.Status == JobStatus.RetryScheduled || job.Status == JobStatus.ManualReview))
            .Select(job => new ActiveDelivery(job.JobDedupKey, job.PayloadJson, job.Status)).ToListAsync(cancellationToken);
        var stoppedByClosing = await InvoiceDeliveryJobHygiene.StoppedByClosingAsync(db, tenantId, null, cancellationToken);
        var neverQueued = new List<(Guid InvoiceId, Guid ConnectionId)>();
        foreach (var invoice in acceptedNeverDelivered)
        {
            var targetConnections = (invoice.PackageId == null ? orderTargetPackages : ownTargetPackages)
                .Where(package => invoice.PackageId == null
                    ? package.OrderId == invoice.OrderId && package.Status != ShipmentPackageStatus.Cancelled
                    : package.Id == invoice.PackageId.Value)
                .Select(package => package.ConnectionId).Distinct().ToList();
            if (targetConnections.Count == 1 && deliverableConnections.Contains(targetConnections[0]))
                neverQueued.Add((invoice.Id, targetConnections[0]));
        }
        foreach (var undelivered in neverQueued)
        {
            // Every delivery job is keyed "{type}:{invoiceId}:...", so the key prefix finds it.
            var keyPrefix = $"{InvoicingJobTypes.MarketplaceDelivery}:{undelivered.InvoiceId}:";
            if (activeDeliveryJobs.Any(job => job.JobDedupKey.StartsWith(keyPrefix, StringComparison.Ordinal))) continue;
            await followUpJobs.EnqueueAutomaticJob(tenantId, undelivered.ConnectionId, undelivered.InvoiceId, InvoicingJobTypes.MarketplaceDelivery, $"never-queued:{bucket}", "scheduler-delivery-recovery", cancellationToken);
        }

        await QueueMissedPackages(tenantId, now, bucket, deliverableConnections, exhaustedRecoveries, heldBack, activeDeliveryJobs, stoppedByClosing, cancellationToken);

        // An exhausted recovery goes to review once no delivery job of the invoice runs or waits (its last attempt may
        // still settle it).
        foreach (var invoiceId in exhaustedRecoveries)
        {
            var keyPrefix = $"{InvoicingJobTypes.MarketplaceDelivery}:{invoiceId}:";
            if (activeDeliveryJobs.Any(job => job.JobDedupKey.StartsWith(keyPrefix, StringComparison.Ordinal))) continue;
            var exhausted = await db.Invoices.SingleOrDefaultAsync(invoice => invoice.TenantId == tenantId && invoice.Id == invoiceId, cancellationToken);
            if (exhausted is null || exhausted.Status is not (InvoiceStatus.MarketplacePending or InvoiceStatus.MarketplaceFailed)) continue;
            InvoiceStatusTransition.Move(exhausted, InvoiceStatus.ManualReview, InvoiceMarketplaceRetryPolicy.AutomaticRecoveryExhausted);
            InvoiceStatusTransition.SetDeliveryRetryNextAt(exhausted, null);
            exhausted.UpdatedAt = now;
            exhausted.BumpVersion();
        }

        var recoveryKeys = candidates.Select(candidate => InvoiceDeliveryRecoveryRules.RecoveryDedupKey(candidate.Id, candidate.PackageId, candidate.StateVersion, bucket)).ToArray();
        var queuedRecoveryKeys = recoveryKeys.Length == 0 ? [] : (await db.IntegrationJobs.AsNoTracking()
            .Where(job => job.TenantId == tenantId && job.JobType == InvoicingJobTypes.MarketplaceDelivery && recoveryKeys.Contains(job.JobDedupKey))
            .Select(job => job.JobDedupKey).ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);
        var countedRecoveries = new HashSet<Guid>();
        foreach (var candidate in candidates)
        {
            var payload = JsonSerializer.Serialize(new { invoiceId = candidate.Id, packageId = candidate.PackageId });
            // A running or waiting delivery job that covers this package settles it itself: an invoice-level job
            // ({"invoiceId"} only, every package) or a job of this very package. A job of another package of the
            // same invoice does not, so it no longer holds this package's recovery back. A job whose payload
            // cannot be read is taken as covering the whole invoice.
            var keyPrefix = $"{InvoicingJobTypes.MarketplaceDelivery}:{candidate.Id}:";
            if (activeDeliveryJobs.Any(job => job.JobDedupKey.StartsWith(keyPrefix, StringComparison.Ordinal)
                && InvoiceDeliveryJobHygiene.Holds(job.Status, job.PayloadJson, candidate.PackageId, reviewHolds: true))
                // A link that was sent and waits only for its confirmation is read on; the stopped job then holds the invoice's other packages.
                || candidate.StateStatus != "CONFIRMATION_RETRYABLE" && InvoiceDeliveryJobHygiene.Holds(stoppedByClosing[candidate.Id], candidate.PackageId)) continue;

            var dedup = InvoiceDeliveryRecoveryRules.RecoveryDedupKey(candidate.Id, candidate.PackageId, candidate.StateVersion, bucket);
            if (!queuedRecoveryKeys.Add(dedup)) continue;

            Jobs.JobEnqueuer.Add(db, new IntegrationJobRequest(tenantId, candidate.ConnectionId, InvoicingJobTypes.MarketplaceDelivery, payload, dedup,
                $"invoice-delivery-recovery:{candidate.Id:N}:{candidate.PackageId:N}", now)
            {
                // A recovery nobody clicked: it yields to single user actions in the user lane.
                Priority = InvoiceJobCommands.InvoiceJobPriority(InvoicingJobTypes.MarketplaceDelivery, bulk: true)
            });
            // One automatic attempt per invoice and pass; the uncertain resend counts its own in the delivery job.
            if (!InvoiceDeliveryRecoveryRules.UncertainResendRecovery(candidate.StateStatus, candidate.PlatformCode) && countedRecoveries.Add(candidate.Id)
                && await db.Invoices.SingleOrDefaultAsync(invoice => invoice.TenantId == tenantId && invoice.Id == candidate.Id, cancellationToken) is { } counted)
                InvoiceDeliveryRetryReader.RecordAutomaticAttempt(counted, now);
        }
    }

    private sealed record ActiveDelivery(string JobDedupKey, string PayloadJson, JobStatus Status);

    // An order-level invoice whose delivery stopped on its first package: once that one is confirmed, the package the job never reached has
    // no delivery row, so the recovery above, which reads the rows, could not see it and the invoice waited for good (scan 1 Jan 2027).
    // Each missed package gets a job of its own under the recovery's rules: the same attempts and backoff, the same holds. One issued more than
    // 14 days ago is not sent: it goes to review with the exhausted recoveries. A package whose last delivery job was refused is the owner's.
    private async Task QueueMissedPackages(Guid tenantId, DateTimeOffset now, long bucket, HashSet<Guid> deliverableConnections, HashSet<Guid> exhaustedRecoveries, HashSet<Guid> heldBack,
        IReadOnlyCollection<ActiveDelivery> activeDeliveryJobs, ILookup<Guid, Guid?> stoppedByClosing, CancellationToken cancellationToken)
    {
        var waiting = await db.Invoices
            .Where(invoice => invoice.TenantId == tenantId && invoice.SequencePurpose == "SALE" && invoice.PackageId == null
                && (invoice.Status == InvoiceStatus.MarketplacePending || invoice.Status == InvoiceStatus.MarketplaceFailed)
                && invoice.UpdatedAt <= now.AddMinutes(-2) && !heldBack.Contains(invoice.Id)
                && db.MarketplaceDeliveryStates.Any(state => state.TenantId == tenantId && state.InvoiceId == invoice.Id)
                && !db.MarketplaceDeliveryStates.Any(state => state.TenantId == tenantId && state.InvoiceId == invoice.Id && state.Status != "CONFIRMED")
                && db.InvoiceDocuments.Any(document => document.TenantId == tenantId && document.InvoiceId == invoice.Id && document.PermanentUrl != null))
            .ToListAsync(cancellationToken);
        if (waiting.Count == 0) return;
        foreach (var invoice in waiting)
        {
            // An adjustment flagged earlier in this scan is not saved yet: the query above still read the old status.
            if (invoice.Status is not (InvoiceStatus.MarketplacePending or InvoiceStatus.MarketplaceFailed)) continue;
            var delivered = await db.MarketplaceDeliveryStates.AsNoTracking().Where(state => state.TenantId == tenantId && state.InvoiceId == invoice.Id).Select(state => state.PackageId).ToListAsync(cancellationToken);
            if (delivered.Contains(null)) continue;
            var targets = await InvoiceDeliveryRecoveryRules.DeliveryTargetPackages(db, tenantId, invoice).Select(package => new { package.Id, package.ConnectionId }).ToListAsync(cancellationToken);
            // As the delivery itself: every package on one marketplace connection, and that one open for the send.
            if (targets.Select(package => package.ConnectionId).Distinct().Count() != 1 || !deliverableConnections.Contains(targets[0].ConnectionId)) continue;
            var keyPrefix = $"{InvoicingJobTypes.MarketplaceDelivery}:{invoice.Id}:";
            var missed = targets.Where(package => !delivered.Contains(package.Id)
                && !activeDeliveryJobs.Any(job => job.JobDedupKey.StartsWith(keyPrefix, StringComparison.Ordinal) && InvoiceDeliveryJobHygiene.Holds(job.Status, job.PayloadJson, package.Id, reviewHolds: true))
                && !InvoiceDeliveryJobHygiene.Holds(stoppedByClosing[invoice.Id], package.Id)).ToList();
            if (missed.Count == 0) continue;
            var ended = await db.IntegrationJobs.AsNoTracking()
                .Where(job => job.TenantId == tenantId && job.JobType == InvoicingJobTypes.MarketplaceDelivery && job.JobDedupKey.StartsWith(keyPrefix))
                .OrderByDescending(job => job.CreatedAt).ThenByDescending(job => job.Id).Select(job => new { job.Status, job.PayloadJson }).ToListAsync(cancellationToken);
            missed.RemoveAll(package => ended.FirstOrDefault(job => InvoiceDeliveryRecoveryRules.DeliveryJobCoversPackage(job.PayloadJson, package.Id))?.Status == JobStatus.Blocked);
            if (missed.Count == 0) continue;
            var due = InvoiceDeliveryAutoRetryPolicy.RecoveryDue(invoice.DeliveryRetryAttempts, invoice.DeliveryRetryNextAt, invoice.IssuedAt ?? invoice.CreatedAt, now);
            if (due == InvoiceDeliveryAutoRetryPolicy.AutomaticRecovery.Exhausted) exhaustedRecoveries.Add(invoice.Id);
            if (due != InvoiceDeliveryAutoRetryPolicy.AutomaticRecovery.Now) continue;
            foreach (var package in missed)
                Jobs.JobEnqueuer.Add(db, new IntegrationJobRequest(tenantId, package.ConnectionId, InvoicingJobTypes.MarketplaceDelivery,
                    JsonSerializer.Serialize(new { invoiceId = invoice.Id, packageId = package.Id }),
                    InvoiceDeliveryRecoveryRules.RecoveryDedupKey(invoice.Id, package.Id, 0, bucket),
                    $"invoice-delivery-recovery:{invoice.Id:N}:{package.Id:N}", now)
                {
                    Priority = InvoiceJobCommands.InvoiceJobPriority(InvoicingJobTypes.MarketplaceDelivery, bulk: true)
                });
            InvoiceDeliveryRetryReader.RecordAutomaticAttempt(invoice, now);
        }
    }

    // Issued sale invoices whose document was never stored, or whose delivery job ended without delivering it, are
    // tried again with backoff (InvoiceDeliveryAutoRetryPolicy): a fetch of the stored invoice's document, then its
    // delivery, each under this attempt's own key. The delivery job's state machine still decides whether anything is
    // written, so a package already STARTED, SUBMITTED or CONFIRMED is never sent twice. No invoice is issued here.
    private async Task QueueDeliveryRetries(Guid tenantId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // At most this many retries are queued per scan. The candidates are read page by page in id order (a stable
        // keyset cursor) until that many are queued or none are left, so candidates that need nothing (a delivery
        // skipped on purpose, a stored document) never hold back the ones behind them.
        const int batchSize = 50;
        const int pageSize = 200;
        var issuedSince = now - InvoiceDeliveryAutoRetryPolicy.Window;
        var settledBefore = now - InvoiceDeliveryAutoRetryPolicy.SettleDelay;
        var deliveryAllowed = IntegrationRuntimePolicy.AllowsAutomaticInvoiceMarketplaceDeliveryQueue(
            configuration.GetValue<bool>("FeatureFlags:ExternalWrites"),
            configuration.GetValue<bool>("FeatureFlags:InvoiceMarketplaceDeliveryWrites"));
        var queued = 0;
        Guid? afterId = null;
        while (queued < batchSize)
        {
            var pageIds = await DeliveryRetryCandidates(tenantId, now, issuedSince, settledBefore, afterId)
                .OrderBy(invoice => invoice.Id)
                .Select(invoice => invoice.Id)
                .Take(pageSize)
                .ToListAsync(cancellationToken);
            if (pageIds.Count == 0) return;
            afterId = pageIds[^1];
            var entries = await InvoiceDeliveryRetryReader.LoadAsync(db, tenantId, pageIds, now, cancellationToken);
            foreach (var invoiceId in pageIds)
            {
                if (queued >= batchSize) return;
                if (!entries.TryGetValue(invoiceId, out var entry)) continue;
                if (entry.HasActiveJob || entry.Need == InvoiceDeliveryRetryNeed.None || entry.View.State != InvoiceDeliveryAutoRetryPolicy.Scheduled) continue;
                if (entry.Need == InvoiceDeliveryRetryNeed.Deliver && !deliveryAllowed) continue;
                await QueueDeliveryRetry(tenantId, entry, now, cancellationToken);
                queued++;
            }
            if (pageIds.Count < pageSize) return;
        }
    }

    private async Task QueueDeliveryRetry(Guid tenantId, InvoiceDeliveryRetryReader.Entry entry, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var invoice = await db.Invoices.SingleAsync(item => item.TenantId == tenantId && item.Id == entry.InvoiceId, cancellationToken);
        var (attemptsBefore, nextBefore) = (invoice.DeliveryRetryAttempts, invoice.DeliveryRetryNextAt);
        InvoiceDeliveryRetryReader.RecordAutomaticAttempt(invoice, now);
        var retryKey = $"delivery-retry:{invoice.DeliveryRetryAttempts}:{now.ToUnixTimeSeconds()}";
        var correlationId = $"invoice-delivery-retry:{invoice.Id:N}:{invoice.DeliveryRetryAttempts}";
        // A retry nobody clicked: it yields to single user actions in the user lane.
        var priority = InvoiceJobCommands.InvoiceJobPriority(InvoicingJobTypes.MarketplaceDelivery, bulk: true);
        if (entry.Need == InvoiceDeliveryRetryNeed.FetchDocument)
            db.IntegrationJobs.Add(InvoiceDeliveryRetryReader.NewDocumentFetchJob(invoice, retryKey, priority, correlationId, now));
        else
        {
            var permanentUrl = await db.InvoiceDocuments.AsNoTracking()
                .Where(document => document.TenantId == tenantId && document.InvoiceId == invoice.Id && document.PermanentUrl != null)
                .OrderByDescending(document => document.CreatedAt).Select(document => document.PermanentUrl).FirstAsync(cancellationToken);
            await followUpJobs.QueueMarketplaceDeliveryAfterDocument(tenantId, invoice, permanentUrl, correlationId, cancellationToken, retryKey);
            // A delivery not queued because the marketplace connection is passive (or not live) sent nothing: it does not use
            // one of the automatic attempts (owner, 29 Nov 2026). The skip itself stays as before (its code on the invoice,
            // no automatic attempt after it; the owner's "Tekrar Gönder" sends it).
            if (invoice.LastErrorCode == InvoiceMarketplaceAutoDeliveryPolicy.ConnectionNotLiveCode
                && !db.IntegrationJobs.Local.Any(job => job.TenantId == tenantId && job.JobType == InvoicingJobTypes.MarketplaceDelivery && job.PayloadJson.Contains(invoice.Id.ToString())))
                InvoiceStatusTransition.SetDeliveryRetry(invoice, attemptsBefore, nextBefore);
        }
    }

    // The issued sale invoices a delivery retry may be due for, after the keyset cursor (afterId) when one is given.
    private IQueryable<Invoice> DeliveryRetryCandidates(Guid tenantId, DateTimeOffset now, DateTimeOffset issuedSince, DateTimeOffset settledBefore, Guid? afterId)
    {
        var query = db.Invoices.AsNoTracking()
            .Where(invoice => invoice.TenantId == tenantId
                && invoice.SequencePurpose == "SALE" && invoice.OriginalInvoiceId == null
                && invoice.ExternalReference != null
                && (invoice.Status == InvoiceStatus.Accepted || invoice.Status == InvoiceStatus.MarketplaceFailed
                    // A pending invoice only when nothing was sent (no delivery state): one waiting for its confirmation
                    // is the delivery job's and must not take this batch's places.
                    || invoice.Status == InvoiceStatus.MarketplacePending
                        && !db.MarketplaceDeliveryStates.Any(state => state.TenantId == invoice.TenantId && state.InvoiceId == invoice.Id))
                && (invoice.IssuedAt ?? invoice.CreatedAt) >= issuedSince
                && invoice.UpdatedAt <= settledBefore
                && invoice.DeliveryRetryAttempts < InvoiceDeliveryAutoRetryPolicy.MaxAttempts
                && (invoice.DeliveryRetryNextAt == null || invoice.DeliveryRetryNextAt <= now));
        return afterId is { } after ? query.Where(invoice => invoice.Id.CompareTo(after) > 0) : query;
    }
}
