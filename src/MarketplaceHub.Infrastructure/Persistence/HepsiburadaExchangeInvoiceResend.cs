using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

/// <summary>
/// Owner decision (6 Nov 2026, ExchangeInvoiceResendPolicy): a Hepsiburada claim closed as an exchange queues one
/// INVOICE_MARKETPLACE_DELIVERY job that sends the order's already delivered invoice link to Hepsiburada again (the same
/// document, no new invoice, no cancellation, no E-Faturam call). One job per claim, kept by its dedup key; a package
/// that is not known for certain, or a closed invoice delivery switch, sends nothing and leaves a note for the owner. An
/// unknown package or a failed send is a counted problem (OperationalIssueKinds.InvoiceResendFailed) that rings the bell once
/// (ExchangeInvoiceResendNotices); the closed switch is the owner's setting, neither counted nor rung (OpenJobFailures.SettingBlockCodes).
/// </summary>
public static class HepsiburadaExchangeInvoiceResend
{
    // Returns true when something was added (a job or a note) and must be saved (ExchangeInvoiceResendNotices.SaveAsync).
    public static async Task<bool> QueueAsync(AppDbContext db, Guid tenantId, ReturnClaim claim, bool externalWritesEnabled, bool invoiceDeliveryWritesEnabled, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // Cheap checks first: this runs on every read of every claim.
        if (claim.Status is not (ReturnClaimStatus.Approved or ReturnClaimStatus.Completed)) return false;
        if (claim.ResolvedWith == ReturnCustomerRequestPolicy.Refund) return false;
        var platformCode = await db.PlatformConnections.AsNoTracking()
            .Where(connection => connection.TenantId == tenantId && connection.Id == claim.ConnectionId)
            .Select(connection => connection.PlatformCode)
            .SingleOrDefaultAsync(cancellationToken);
        if (!string.Equals(platformCode, PlatformCodes.Hepsiburada, StringComparison.OrdinalIgnoreCase)) return false;

        // The claim's own finalizedWith decides; only when it does not say, the panel's own approval that Hepsiburada
        // confirmed (its FinalizedWith is kept as the decision's ReasonCode) speaks for it.
        var panelApprovedWith = claim.ResolvedWith is null
            ? await db.ReturnDecisions.AsNoTracking()
                .Where(decision => decision.TenantId == tenantId && decision.ClaimId == claim.Id && decision.Action == "APPROVE" && decision.Status == "SUCCEEDED")
                .OrderByDescending(decision => decision.CreatedAt)
                .Select(decision => decision.ReasonCode)
                .FirstOrDefaultAsync(cancellationToken)
            : null;
        if (!ExchangeInvoiceResendPolicy.ClosedAsExchange(claim.Status, claim.RawStatus, claim.ResolvedWith, panelApprovedWith)) return false;

        var jobKey = ExchangeInvoiceResendPolicy.JobKey(claim.Id);
        if (db.IntegrationJobs.Local.Any(job => job.TenantId == tenantId && job.JobType == InvoicingJobTypes.MarketplaceDelivery && job.JobDedupKey == jobKey)
            || await db.IntegrationJobs.AsNoTracking().AnyAsync(job => job.TenantId == tenantId && job.JobType == InvoicingJobTypes.MarketplaceDelivery && job.JobDedupKey == jobKey, cancellationToken))
            return false;

        // The order's invoice links Hepsiburada confirmed, of sale invoices that are still valid and have a document link.
        var delivered = await (from state in db.MarketplaceDeliveryStates.AsNoTracking()
                               join invoice in db.Invoices.AsNoTracking() on new { state.TenantId, Id = state.InvoiceId } equals new { invoice.TenantId, invoice.Id }
                               join package in db.ShipmentPackages.AsNoTracking() on new { state.TenantId, Id = state.PackageId!.Value } equals new { package.TenantId, package.Id }
                               where state.TenantId == tenantId
                                   && state.Status == "CONFIRMED"
                                   && invoice.OrderId == claim.OrderId
                                   && invoice.SequencePurpose == "SALE"
                                   && invoice.InvoiceNumber != null
                                   && invoice.Status != InvoiceStatus.Cancelled && invoice.Status != InvoiceStatus.CancellationPending
                                   && invoice.Status != InvoiceStatus.CancellationRejected && invoice.Status != InvoiceStatus.AdjustmentRequired
                                   && invoice.Status != InvoiceStatus.CancelledLocal && invoice.Status != InvoiceStatus.Rejected
                                   && package.ConnectionId == claim.ConnectionId
                                   && db.InvoiceDocuments.Any(document => document.TenantId == tenantId && document.InvoiceId == invoice.Id && document.PermanentUrl != null)
                               select new { InvoiceId = invoice.Id, invoice.InvoiceNumber, PackageId = package.Id, package.ExternalPackageId })
            .ToListAsync(cancellationToken);
        // No invoice yet, or not delivered yet: the normal invoicing and delivery apply later; nothing to send again.
        if (delivered.Count == 0) return false;

        var orderNumber = await db.Orders.AsNoTracking().Where(order => order.TenantId == tenantId && order.Id == claim.OrderId).Select(order => order.OrderNumber).SingleOrDefaultAsync(cancellationToken);
        var claimLineIds = await db.ReturnLines.AsNoTracking().Where(line => line.TenantId == tenantId && line.ClaimId == claim.Id).Select(line => line.OrderLineId).ToListAsync(cancellationToken);
        var claimPackages = claimLineIds.Count == 0 ? [] : await db.PackageLineAllocations.AsNoTracking()
            .Where(allocation => allocation.TenantId == tenantId && claimLineIds.Contains(allocation.OrderLineId))
            .Select(allocation => allocation.PackageId)
            .Distinct()
            .ToListAsync(cancellationToken);
        var targetPackage = ExchangeInvoiceResendPolicy.TargetPackage(delivered.Select(item => item.PackageId).ToList(), claimPackages);
        var targets = targetPackage is { } packageId ? delivered.Where(item => item.PackageId == packageId).DistinctBy(item => item.InvoiceId).ToList() : [];
        if (targets.Count != 1)
        {
            return await NoteAsync(db, claim, orderNumber, ExchangeInvoiceResendPolicy.PackageUnknownCode,
                $"Hepsiburada {claim.ExternalClaimId} numaralı talep değişimle onaylandı (sipariş {orderNumber}); mevcut faturanın hangi pakete yeniden gönderileceği bilinmiyor, fatura gönderilmedi. Hepsiburada panelinden kontrol edin.",
                now, cancellationToken);
        }

        var target = targets[0];
        if (!IntegrationRuntimePolicy.AllowsAutomaticInvoiceMarketplaceDeliveryQueue(externalWritesEnabled, invoiceDeliveryWritesEnabled))
        {
            return await NoteAsync(db, claim, orderNumber, ExchangeInvoiceResendPolicy.DeliveryDisabledCode,
                $"Hepsiburada {claim.ExternalClaimId} numaralı talep değişimle onaylandı (sipariş {orderNumber}, fatura {target.InvoiceNumber}, paket {target.ExternalPackageId}); pazaryerine fatura iletme kapalı olduğu için fatura yeniden gönderilmedi.",
                now, cancellationToken);
        }

        var payload = JsonSerializer.Serialize(new { invoiceId = target.InvoiceId, packageId = target.PackageId, exchangeResendClaimId = claim.Id });
        Jobs.JobEnqueuer.Add(db, new IntegrationJobRequest(tenantId, claim.ConnectionId, InvoicingJobTypes.MarketplaceDelivery, payload, jobKey, $"hb-exchange:{claim.Id:N}", now)
        {
            Priority = JobPriorityPolicy.ForFollowUp(null),
            TriggerType = "system"
        });
        // A note left while the package or the switch stood in the way is settled by the queued job.
        var stale = await FindNoteAsync(db, claim, cancellationToken);
        if (stale is not null && stale.Status != IssueStatus.Resolved)
            IssueRecorder.Close(stale, now);
        return true;
    }

    // Opens (or refreshes) the claim's note for the owner; false when there is nothing to save or ring: the same note is open and its bell
    // rang. An open note is a counted problem of the claim's connection and order, except the closed switch's; one that closed and opens
    // again is a new occurrence (IssueRecorder.Reopen).
    public static async Task<bool> NoteAsync(AppDbContext db, ReturnClaim claim, string? orderNumber, string code, string summary, DateTimeOffset now, CancellationToken cancellationToken, bool resolved = false)
    {
        var key = ExchangeInvoiceResendPolicy.IssueKey(claim.Id);
        var issue = await FindNoteAsync(db, claim, cancellationToken);
        var status = resolved ? IssueStatus.Resolved : IssueStatus.Open;
        var problem = !resolved && code != ExchangeInvoiceResendPolicy.DeliveryDisabledCode;
        // A refusal still stands while the switch is off: it stays the problem it is.
        if (!resolved && !problem && issue is { Status: not IssueStatus.Resolved, Code: ExchangeInvoiceResendPolicy.FailedCode }) return false;
        var kind = problem ? OperationalIssueKinds.InvoiceResendFailed : null;
        if (issue is not null && issue.Status == status && issue.Code == code && issue.Summary == summary && (resolved || issue.Kind == kind))
            return problem && issue.NotifiedOpenCount < issue.OpenCount;
        if (issue is null)
        {
            issue = new OperationalIssue { Id = Guid.CreateVersion7(), TenantId = claim.TenantId, DedupeKey = key, Code = code, Summary = summary, Status = status, FirstSeenAt = now };
            db.OperationalIssues.Add(issue);
        }
        else if (!resolved && issue.Status == IssueStatus.Resolved)
        {
            IssueRecorder.Reopen(issue, now);
        }
        issue.Code = code;
        issue.Summary = summary;
        issue.LastSeenAt = now;
        issue.OccurrenceCount++;
        if (resolved)
        {
            IssueRecorder.Close(issue, now);
            return true;
        }
        // A sent link that was never a problem stays a plain record: only an open problem takes the kind.
        issue.Status = status;
        issue.ResolvedAt = null;
        issue.Kind = kind;
        issue.ConnectionId = claim.ConnectionId;
        issue.Subject = orderNumber;
        return true;
    }

    // No re-send is due any more (the caller's reason): an open note closes with it. Nothing to close: false.
    internal static async Task<bool> CloseNoLongerDueAsync(AppDbContext db, ReturnClaim claim, string reason, TimeProvider clock, CancellationToken cancellationToken)
    {
        var note = await FindNoteAsync(db, claim, cancellationToken);
        if (note is null || note.Status == IssueStatus.Resolved) return false;
        note.Code = ExchangeInvoiceResendPolicy.NoLongerDueCode;
        note.Summary = $"Artık gerekmiyor: {reason}";
        IssueRecorder.Close(note, clock.GetUtcNow());
        return true;
    }

    internal static async Task<OperationalIssue?> FindNoteAsync(AppDbContext db, ReturnClaim claim, CancellationToken cancellationToken)
    {
        var key = ExchangeInvoiceResendPolicy.IssueKey(claim.Id);
        return db.OperationalIssues.Local.FirstOrDefault(item => item.TenantId == claim.TenantId && item.DedupeKey == key)
            ?? await db.OperationalIssues.SingleOrDefaultAsync(item => item.TenantId == claim.TenantId && item.DedupeKey == key, cancellationToken);
    }
}
