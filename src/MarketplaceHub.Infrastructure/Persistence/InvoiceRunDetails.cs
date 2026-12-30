using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The invoices of one run as they stand now (BackgroundRunInvoiceView), read when a person opens the run: the end notice in the bell, its
// card in Bildirimler or a running run in Çalışanlar. Read only, and nothing is kept: what a later try, a cancellation or a
// "Çözüldü Olarak İşaretle" changed is told the next time it is opened.
internal static class InvoiceRunDetails
{
    public sealed record Row(BackgroundRunInvoiceView View, Guid? JobId);

    private sealed record Job(Guid Id, string JobType, JobStatus Status, string? LastErrorCode, DateTimeOffset CreatedAt);

    public static async Task<IReadOnlyDictionary<Guid, Row>> ReadAsync(AppDbContext db, Guid tenantId, IReadOnlyList<BackgroundRunItem> items, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (items.Count == 0) return new Dictionary<Guid, Row>();
        // The jobs before the invoices, as the run itself reads them (InvoiceRuns.StatesAsync).
        var jobs = await JobsAsync(db, tenantId, items, cancellationToken);
        var current = await CurrentInvoicesAsync(db, tenantId, items, cancellationToken);
        var ids = current.Values.Distinct().ToArray();
        var invoices = await db.Invoices.AsNoTracking().Where(invoice => invoice.TenantId == tenantId && ids.Contains(invoice.Id))
            .Select(invoice => new
            {
                invoice.Id,
                invoice.OrderId,
                invoice.Status,
                invoice.InvoiceType,
                invoice.LastErrorCode,
                invoice.ExternalReference,
                invoice.DeliveryRetryAttempts,
                invoice.DeliveryRetryNextAt,
                invoice.UpdatedAt,
                invoice.PayableTotal,
                invoice.Currency,
                invoice.InvoiceNumber,
                invoice.IssuedAt,
                MayHaveIssued = db.InvoiceSubmissionAttempts.Where(InvoiceBillingRules.MayHaveIssued).Any(attempt => attempt.TenantId == tenantId && attempt.InvoiceId == invoice.Id),
                // Set aside, and the order holds a document added by hand: nothing of the panel's own is due any more.
                ManualDocument = (invoice.SequencePurpose == "REPLACED" || invoice.Status == InvoiceStatus.CancelledLocal)
                    && db.ManualOrderInvoiceDocuments.Any(document => document.TenantId == tenantId && document.OrderId == invoice.OrderId && document.Status == "ACTIVE"),
                // The Faturalar row's own rule for "Eski Faturayı Kullan" (InvoiceWorkspaceReader): the old invoice is still the one found.
                OldInvoiceFound = db.Invoices.Any(old => old.TenantId == tenantId && old.OrderId == invoice.OrderId && old.SequencePurpose == "REPLACED"
                    && old.Status == InvoiceStatus.ManualReview && old.LastErrorCode == InvoiceReplacedDraftRead.FoundCode)
            }).ToDictionaryAsync(invoice => invoice.Id, cancellationToken);
        var marks = (await db.InvoiceReviewMarks.AsNoTracking().Where(mark => mark.TenantId == tenantId && mark.InvoiceId != null && ids.Contains(mark.InvoiceId.Value))
            .Select(mark => new { mark.InvoiceId, mark.ReasonKey, mark.MarkedAt }).ToListAsync(cancellationToken)).ToLookup(mark => mark.InvoiceId!.Value);

        var due = await InvoiceNoInvoiceDueReader.OrderKindsAsync(db, tenantId, [.. invoices.Values.Select(invoice => invoice.OrderId).Distinct()], cancellationToken);

        return items.ToDictionary(item => item.Id, item =>
        {
            var command = InvoiceRuns.CommandOf(item);
            var invoiceId = current[item.SubjectId];
            var own = jobs[invoiceId].Concat(invoiceId == item.SubjectId ? [] : jobs[item.SubjectId]).ToList();
            var pressed = own.FirstOrDefault(job => job.Id == command.JobId);
            if (!invoices.TryGetValue(invoiceId, out var invoice))
            {
                var gone = InvoiceRunOutcomes.Plain(InvoiceRunOutcomes.Unknown, null);
                return new Row(new(InvoiceRunOutcomes.Unknown, false, command.DeliveryOnly, null, null, null, null, gone?.Reason, gone?.NextStep, null, null), pressed?.Id);
            }
            var problem = InvoiceProblemNotices.StateOf(invoice.Status, invoice.LastErrorCode, invoice.ExternalReference, invoice.DeliveryRetryAttempts, invoice.DeliveryRetryNextAt, invoice.MayHaveIssued);
            // The run closes at its age limit; a try of today on an old run is still a try of today.
            var openJob = own.Any(IsOpen);
            var state = InvoiceRunPolicy.Read(invoice.Status, invoice.LastErrorCode, problem, openJob, openJob ? now : item.CreatedAt, invoice.UpdatedAt, now);
            var kind = due.GetValueOrDefault(invoice.OrderId);
            var outcome = InvoiceRunOutcomes.Of(state, invoice.Status, invoice.LastErrorCode) switch
            {
                _ when invoice.ManualDocument => InvoiceRunOutcomes.ManualDocument,
                InvoiceRunOutcomes.NotIssued or InvoiceRunOutcomes.Withdrawn when kind != NoInvoiceDueKind.None => InvoiceRunOutcomes.NoInvoiceDue,
                var plain => plain
            };
            var done = outcome == InvoiceRunOutcomes.Delivered;
            // An invoice that is still going has no problem to explain yet, whatever its last try answered.
            var (reason, nextStep) = InvoiceRunOutcomes.Settled(outcome, kind) is { } settled ? (settled, null)
                : InvoiceRunPolicy.HasEnded(state) ? Explain(outcome, problem, invoice.Status, invoice.LastErrorCode, invoice.ExternalReference, invoice.MayHaveIssued, invoice.OldInvoiceFound && !invoice.MayHaveIssued, invoice.InvoiceType)
                : (null, null);
            var settledLater = done && !BackgroundRunItemStatuses.IsOpen(item.Status) && item.Status != BackgroundRunItemStatuses.Succeeded;
            var markKey = problem is { } marked ? InvoiceReviewPolicy.ReasonKey(InvoiceProblemNoticePolicy.StateCode(marked), invoice.LastErrorCode) : null;
            var mark = markKey is null ? null : marks[invoice.Id].FirstOrDefault(x => x.ReasonKey == markKey || x.ReasonKey == markKey + InvoiceReviewPolicy.ReplacedInvoiceKeySuffix);
            return new Row(new(outcome, settledLater, command.DeliveryOnly, invoice.PayableTotal, invoice.Currency, invoice.ManualDocument ? null : invoice.InvoiceNumber, invoice.ManualDocument ? null : invoice.IssuedAt, reason, nextStep,
                settledLater ? FirstReason(pressed?.LastErrorCode) : null, mark?.MarkedAt), JobToOpen(own, pressed, done, command.DeliveryOnly)?.Id);
        });
    }

    private static (string? Reason, string? NextStep) Explain(string outcome, InvoiceProblemNoticePolicy.State? problem, InvoiceStatus status, string? lastErrorCode, string? externalReference, bool mayHaveIssued,
        bool canUseOldInvoice, string invoiceType)
    {
        if (problem is { } state && outcome is not (InvoiceRunOutcomes.Cancelled or InvoiceRunOutcomes.Cancelling or InvoiceRunOutcomes.CancellationRejected))
        {
            var (why, next) = InvoiceReviewReasonTexts.Problem(state, status, lastErrorCode, externalReference, InvoiceMarketplaceRetryPolicy.CanRetryDelivery(status, lastErrorCode),
                canUseOldInvoice, newInvoiceMayExist: mayHaveIssued, invoiceType);
            return (why, NoticeTurkish.Capitalize(next));
        }
        return InvoiceRunOutcomes.Plain(outcome, lastErrorCode) is { } plain ? (plain.Reason, plain.NextStep) : (null, null);
    }

    // Only a sentence of the reasons tables: a provider's own words or a bare code are İşlem Takibi's.
    private static string? FirstReason(string? code) =>
        code is null ? null : InvoiceProblemNoticePolicy.Reasons.TryGetValue(code.Trim(), out var known) || JobErrorMessages.Messages.TryGetValue(code.Trim(), out known) ? InvoiceRunOutcomes.FirstTry(known) : null;

    private static bool IsOpen(Job job) => job.Status is JobStatus.Pending or JobStatus.Leased or JobStatus.RetryScheduled;

    // The job that tells where the invoice stands: of a finished invoice the one that did it (a later try, not the refused one), of one that
    // is going on the open one, of a stopped one the last that stopped.
    private static Job? JobToOpen(IReadOnlyList<Job> own, Job? pressed, bool done, bool deliveryOnly)
    {
        var newest = own.OrderByDescending(job => job.CreatedAt).ToList();
        if (done)
        {
            var type = deliveryOnly ? InvoicingJobTypes.MarketplaceDelivery : InvoicingJobTypes.InvoiceSubmit;
            return newest.FirstOrDefault(job => job.JobType == type && job.Status == JobStatus.Succeeded) ?? newest.FirstOrDefault(job => job.Status == JobStatus.Succeeded) ?? pressed;
        }
        return newest.FirstOrDefault(IsOpen) ?? newest.FirstOrDefault(job => job.Status is JobStatus.Dead or JobStatus.ManualReview or JobStatus.Blocked) ?? pressed ?? newest.FirstOrDefault();
    }

    // The chain's jobs of the invoices since the run began (and the pressed ones, queued a moment before it), by invoice.
    private static async Task<ILookup<Guid, Job>> JobsAsync(AppDbContext db, Guid tenantId, IReadOnlyList<BackgroundRunItem> items, CancellationToken cancellationToken)
    {
        var pressed = items.Select(item => InvoiceRuns.CommandOf(item).JobId).OfType<Guid>().ToArray();
        var since = items.Min(item => item.CreatedAt);
        var rows = await db.IntegrationJobs.AsNoTracking()
            .Where(job => job.TenantId == tenantId && InvoiceRuns.ChainJobTypes.Contains(job.JobType) && (job.CreatedAt >= since || pressed.Contains(job.Id)))
            .Select(job => new { job.PayloadJson, Job = new Job(job.Id, job.JobType, job.Status, job.LastErrorCode, job.CreatedAt) }).ToListAsync(cancellationToken);
        return rows.Select(row => (Invoice: InvoiceRuns.InvoiceOf(row.PayloadJson), row.Job)).Where(row => row.Invoice is not null).ToLookup(row => row.Invoice!.Value, row => row.Job);
    }

    // The order's invoice of today: a record set aside or cancelled in the panel gave its place to another, which is what the order has: a newer draft, or
    // the older invoice found at E-Faturam and taken back ("Eski Faturayı Kullan"). A draft of today carries no package.
    private static async Task<Dictionary<Guid, Guid>> CurrentInvoicesAsync(AppDbContext db, Guid tenantId, IReadOnlyList<BackgroundRunItem> items, CancellationToken cancellationToken)
    {
        var subjects = items.Select(item => item.SubjectId).Distinct().ToArray();
        var replaced = await db.Invoices.AsNoTracking()
            .Where(old => old.TenantId == tenantId && subjects.Contains(old.Id) && (old.Status == InvoiceStatus.CancelledLocal || old.SequencePurpose != "SALE"))
            .Select(old => new
            {
                old.Id,
                Current = db.Invoices.Where(x => x.TenantId == tenantId && x.OrderId == old.OrderId && (x.PackageId == old.PackageId || x.PackageId == null) && x.Id != old.Id && x.SequencePurpose == "SALE" && x.OriginalInvoiceId == null
                    && x.Status != InvoiceStatus.CancelledLocal).OrderByDescending(x => x.CreatedAt).Select(x => (Guid?)x.Id).FirstOrDefault()
            }).ToListAsync(cancellationToken);
        var current = subjects.ToDictionary(id => id);
        foreach (var row in replaced)
            if (row.Current is { } taken) current[row.Id] = taken;
        return current;
    }
}
