using System.Globalization;
using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

public sealed partial class InvoicingJobProcessor
{
    // Shopify takes the invoice only with the write_orders scope its connection test recorded; the adapter checks the same.
    private async Task<bool> ShopifyWriteScopeVerifiedAsync(Guid tenantId, PlatformConnection? connection, CancellationToken cancellationToken)
    {
        if (connection is null || !string.Equals(connection.PlatformCode, PlatformCodes.Shopify, StringComparison.OrdinalIgnoreCase)) return false;
        var evidence = await db.PlatformCapabilities.AsNoTracking()
            .Where(item => item.TenantId == tenantId && item.ConnectionId == connection.Id && item.Code == InvoicingCapabilities.InvoiceDeliver)
            .ToListAsync(cancellationToken);
        return evidence.Count == 1 && CapabilityEvidencePolicy.IsVerifiedWriteCapability(evidence[0], connection, InvoicingCapabilities.InvoiceDeliver);
    }

    private async Task<bool> StageCapabilityProbe(Guid tenantId, Guid connectionId, string payloadJson, string correlationId, CancellationToken cancellationToken)
    {
        var invoice = await FindInvoice(tenantId, payloadJson, cancellationToken);
        var connection = await db.PlatformConnections.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == connectionId && x.PlatformCode == "TRENDYOL_EFATURAM", cancellationToken);
        if (invoice is null || connection is null || !string.Equals(connection.Environment, "STAGE", StringComparison.OrdinalIgnoreCase) || invoice.ProviderConnectionId != connectionId || invoice.InvoiceType != "EARSIVFATURA") return false;
        if (!string.Equals(connection.ExternalStoreId, "Ravencia - Ravencia", StringComparison.Ordinal))
            throw new JobProcessingException(JobExecutionResult.Blocked("STAGE_INVOICE_FIXTURE_REQUIRED", "Canary yalnız sabitlenmiş E-Faturam Stage test hesabında çalışır."));
        if (invoice.Status == InvoiceStatus.Submitting && string.IsNullOrWhiteSpace(invoice.ExternalReference)) await Unchecked(Submit(tenantId, connectionId, payloadJson, correlationId, cancellationToken, true));
        invoice = await FindInvoice(tenantId, payloadJson, cancellationToken);
        if (invoice is null) return false;
        if (invoice.Status == InvoiceStatus.Submitted) await Unchecked(Reconcile(tenantId, connectionId, payloadJson, correlationId, cancellationToken));
        invoice = await FindInvoice(tenantId, payloadJson, cancellationToken);
        if (invoice is null || invoice.Status != InvoiceStatus.Accepted) return false;
        if (!await db.InvoiceDocuments.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id && x.DocumentType == "PDF", cancellationToken)) await Unchecked(FetchDocument(tenantId, connectionId, payloadJson, correlationId, cancellationToken));
        var checksum = await db.InvoiceDocuments.AsNoTracking().Where(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id && x.DocumentType == "PDF").OrderByDescending(x => x.CreatedAt).Select(x => x.Sha256).FirstOrDefaultAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(checksum)) return false;
        var now = timeProvider.GetUtcNow();
        foreach (var code in new[] { InvoicingCapabilities.InvoiceSubmit, InvoicingCapabilities.InvoiceStatusRead, InvoicingCapabilities.InvoiceDocumentRead })
        {
            var capability = await db.PlatformCapabilities.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.Code == code, cancellationToken);
            if (capability is null) continue;
            capability.SupportLevel = CapabilitySupportLevel.Supported;
            capability.SourceUrl = code == InvoicingCapabilities.InvoiceSubmit ? "https://developers.trendyolefaturam.com/OpenApi/eAr%C5%9Fiv/create-e-archive" : code == InvoicingCapabilities.InvoiceStatusRead ? "https://developers.trendyolefaturam.com/OpenApi/eAr%C5%9Fiv/get-e-archive-status" : "https://developers.trendyolefaturam.com/OpenApi/Di%C4%9Fer/get-permanent-document-download-url";
            capability.SourceVersion = "1.0.0"; capability.Environment = connection.Environment; capability.StoreScope = connection.ExternalStoreId;
            capability.EvidenceNote = $"Auditli Stage Test Order E-Arşiv canary submit/status/PDF zinciri başarıyla doğrulandı; private fixture SHA-256 kaydedildi.";
            capability.FixtureChecksum = checksum; capability.VerifiedAt = now; capability.BumpVersion();
            db.AuditLogs.Add(new AuditLog { TenantId = tenantId, Action = "EFATURAM_STAGE_CAPABILITY_PROBE_SUCCEEDED", TargetType = "PlatformCapability", TargetId = capability.Id.ToString("D"), Reason = $"{code}:invoice:{invoice.Id:D}", CorrelationId = correlationId, CreatedAt = now });
        }
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    private async Task<bool> ScanDue(Guid tenantId, CancellationToken cancellationToken)
    {
        // DueAt is the issuing deadline (delivery + InvoiceDueDays), so only sale invoices the provider does not hold yet are overdue.
        var now = timeProvider.GetUtcNow();
        await FillMissingIssueDeadlines(tenantId, cancellationToken);
        var due = await db.Invoices.AsNoTracking().Where(x => x.TenantId == tenantId && x.SequencePurpose == "SALE" && x.ExternalReference == null && x.DueAt != null && x.DueAt < now && x.Status != InvoiceStatus.Cancelled && x.Status != InvoiceStatus.CancelledLocal && x.Status != InvoiceStatus.Rejected).Select(x => x.Id).ToListAsync(cancellationToken);
        foreach (var invoiceId in due)
        {
            var key = $"invoice-due:{invoiceId:N}"; var issue = await db.OperationalIssues.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.DedupeKey == key, cancellationToken);
            if (issue is null) db.OperationalIssues.Add(new OperationalIssue { Id = Guid.CreateVersion7(), TenantId = tenantId, DedupeKey = key, Code = "INVOICE_DUE_REVIEW", Summary = "Vadesi geçen fatura manuel inceleme bekliyor.", Status = IssueStatus.Open, FirstSeenAt = now, LastSeenAt = now, OccurrenceCount = 1 });
            else { issue.LastSeenAt = now; issue.OccurrenceCount++; }
        }
        await InvoiceAdjustmentTracking.FlagAdjustmentsAsync(db, tenantId, now, cancellationToken);
        await QueuePendingMarketplaceDeliveryRecovery(tenantId, now, cancellationToken);
        await QueueDeliveryRetries(tenantId, now, cancellationToken);
        await QueueRejectedReplacementWatch(tenantId, now, cancellationToken);
        await CloseDeliveryJobsSettledElsewhere(tenantId, now, cancellationToken);
        // Catch-up for the cancel paths: stopped delivery jobs of an invoice cancelled for good close here too.
        await InvoiceDeliveryJobHygiene.CloseStoppedJobsOfCancelledInvoicesAsync(db, tenantId, null, now, "invoice-due-scan", cancellationToken);
        await db.SaveChangesAsync(cancellationToken); return true;
    }

    // B14A-05 (second review): a refused invoice (29 / 405) the owner replaced is read once a day (one INVOICE_RECONCILE
    // per Istanbul day, a status read only, never a write) for InvoiceProviderRejectionPolicy.RejectedReplacementWatch
    // after its replacement, then no more. A read that is neither refused nor cancelled raises the owner's alarm
    // (Reconcile, RejectedNowAcceptedCode) and ends the watch, as a cancelled read does.
    // Third review: the watch is chosen from the durable fact, the owner's replacement audit record within the window (in
    // the query), never from the record's error column. A day whose read failed is read again the next day (a failed
    // read does not change a refused record, Reconcile); a read still running is not doubled; and when the reads of
    // RejectedWatchUnreadableDays days in a row failed, the owner is told once (a notice, its operational issue the marker).
    private async Task QueueRejectedReplacementWatch(Guid tenantId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var since = now - InvoiceProviderRejectionPolicy.RejectedReplacementWatch;
        var replacedTargets = await db.AuditLogs.AsNoTracking()
            .Where(log => log.TenantId == tenantId && log.Action == InvoiceProviderRejectionPolicy.ReplacedAuditAction && log.CreatedAt >= since && log.TargetId != null)
            .Select(log => log.TargetId!)
            .Distinct()
            .ToListAsync(cancellationToken);
        var replacedIds = replacedTargets.Select(target => Guid.TryParse(target, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).ToList();
        if (replacedIds.Count == 0) return;
        var candidates = await db.Invoices.AsNoTracking()
            .Where(x => x.TenantId == tenantId && replacedIds.Contains(x.Id) && x.Status == InvoiceStatus.Rejected && x.SequencePurpose == "REPLACED" && x.ExternalReference != null)
            .Select(x => new { x.Id, x.OrderId, x.ProviderConnectionId, x.ExternalReference })
            .ToListAsync(cancellationToken);
        var day = now.ToOffset(TurkeyClock.Offset).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        foreach (var candidate in candidates)
        {
            var prefix = $"{InvoicingJobTypes.InvoiceReconcile}:{candidate.Id}:rejected-watch:";
            var recent = await db.IntegrationJobs.AsNoTracking()
                .Where(job => job.TenantId == tenantId && job.JobType == InvoicingJobTypes.InvoiceReconcile && job.JobDedupKey.StartsWith(prefix))
                .OrderByDescending(job => job.CreatedAt)
                .Select(job => job.Status)
                .Take(InvoiceProviderRejectionPolicy.RejectedWatchUnreadableDays)
                .ToListAsync(cancellationToken);
            if (recent.Count > 0 && recent[0] is JobStatus.Pending or JobStatus.Leased or JobStatus.RetryScheduled) continue;
            if (recent.Count == InvoiceProviderRejectionPolicy.RejectedWatchUnreadableDays && recent.All(status => status != JobStatus.Succeeded))
                await TellOwnerRejectedWatchUnreadable(tenantId, candidate.Id, candidate.OrderId, candidate.ExternalReference, now);
            var dedup = $"{prefix}{day}";
            if (await Jobs.JobEnqueuer.KeyTakenAsync(db, tenantId, InvoicingJobTypes.InvoiceReconcile, dedup, cancellationToken)) continue;
            Jobs.JobEnqueuer.Add(db, new IntegrationJobRequest(tenantId, candidate.ProviderConnectionId, InvoicingJobTypes.InvoiceReconcile,
                JsonSerializer.Serialize(new { invoiceId = candidate.Id }), dedup, $"rejected-watch:{candidate.Id:N}:{day}", now)
            { Priority = JobPriorityPolicy.For(InvoicingJobTypes.InvoiceReconcile, userInitiated: false) });
        }
    }

    // Once per record: its operational issue is the marker (and stays listed), the bell notice says it.
    private async Task TellOwnerRejectedWatchUnreadable(Guid tenantId, Guid invoiceId, Guid orderId, string? externalReference, DateTimeOffset now)
    {
        var key = $"invoice-rejected-watch-unreadable:{invoiceId:N}";
        if (await db.OperationalIssues.AsNoTracking().AnyAsync(issue => issue.TenantId == tenantId && issue.DedupeKey == key)) return;
        db.OperationalIssues.Add(new OperationalIssue
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            DedupeKey = key,
            Code = InvoiceProviderRejectionPolicy.RejectedWatchUnreadableCode,
            Summary = "Yerine yenisi kesilen, E-Faturam'ın reddettiği bir faturanın günlük durum okuması üst üste yapılamadı.",
            Status = IssueStatus.Open,
            FirstSeenAt = now,
            LastSeenAt = now,
            OccurrenceCount = 1
        });
        await db.SaveChangesAsync();
        await InvoiceProblemNotices.RecordAsync(db, [new InvoiceProblemNotices.Change(tenantId, invoiceId, orderId, InvoiceProblemNoticePolicy.State.ResultUnknown,
            InvoiceStatus.Rejected, InvoiceProviderRejectionPolicy.RejectedWatchUnreadableCode, externalReference, [])]);
    }
}
