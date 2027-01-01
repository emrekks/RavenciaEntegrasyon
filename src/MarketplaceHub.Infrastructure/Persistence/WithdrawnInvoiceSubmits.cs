using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// An invoice whose waiting submission was cancelled (İşlem Takibi's İptal Et, Ayarlar › Veri) before it reached E-Faturam. Without a mark it
// stayed "Gönderiliyor" with no job behind it and nothing could send it again. The mark (InvoiceSubmissionOutcomePolicy.WithdrawnCode) says
// it stopped before the provider, so the owner can send it again himself; nothing sends it by itself.
internal static class WithdrawnInvoiceSubmits
{
    // Before the release of 10 Oct 2026 a submission left its attempt only after E-Faturam answered, so one that died in between left none:
    // for an invoice that old (with some days to spare) no attempt proves nothing.
    private static readonly DateTimeOffset AttemptsSavedFirst = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);

    // The caller saves. job: the cancelled submission, which was waiting, not running (a running one may have left its request behind).
    internal static async Task MarkAsync(AppDbContext db, IntegrationJob job, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (job.JobType != InvoicingJobTypes.InvoiceSubmit) return;
        if (await InvoiceJobLookups.FindInvoice(db, job.TenantId, job.PayloadJson, cancellationToken) is { } invoice) await MarkAsync(db, invoice, job.Id, now, cancellationToken);
    }

    // Before the job list is emptied: every invoice left "Gönderiliyor", one whose submission was stopped included. A running job keeps its own.
    internal static async Task MarkWithoutJobAsync(AppDbContext db, Guid tenantId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        foreach (var invoice in await db.Invoices.Where(x => x.TenantId == tenantId && x.Status == InvoiceStatus.Submitting && x.LastErrorCode == null).ToListAsync(cancellationToken))
            await MarkAsync(db, invoice, null, now, cancellationToken);
    }

    private static async Task MarkAsync(AppDbContext db, Invoice invoice, Guid? cancelledJobId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        // Another state has its own way on, and a code of its own already says why it stopped.
        if (invoice.Status != InvoiceStatus.Submitting || invoice.LastErrorCode is not null || invoice.CreatedAt < AttemptsSavedFirst) return;
        if (await InvoiceBillingRules.MayBeAtProviderAsync(db, invoice, cancellationToken)) return;
        var needle = invoice.Id.ToString();
        if (await db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == invoice.TenantId && x.Id != cancelledJobId
            && (x.JobType == InvoicingJobTypes.InvoiceSubmit || x.JobType == InvoicingJobTypes.StageCapabilityProbe) && x.PayloadJson.Contains(needle)
            && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled), cancellationToken)) return;
        InvoiceStatusTransition.SetErrorCode(invoice, InvoiceSubmissionOutcomePolicy.WithdrawnCode);
        invoice.UpdatedAt = now;
        invoice.BumpVersion();
    }

    // The same for every submission cancelled under this code. The cancel is one statement that only takes waiting jobs, so a job a worker
    // leased meanwhile is not among them; a run that died before its save marks them on its next try.
    internal static async Task MarkCancelledAsync(AppDbContext db, Guid tenantId, string cancelCode, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var jobs = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenantId && x.JobType == InvoicingJobTypes.InvoiceSubmit
            && x.Status == JobStatus.Cancelled && x.LastErrorCode == cancelCode).ToListAsync(cancellationToken);
        foreach (var job in jobs) await MarkAsync(db, job, now, cancellationToken);
    }
}
