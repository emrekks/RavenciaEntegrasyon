using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Whether the owner's cancellation request behind an INVOICE_CANCELLATION job still stands (InvoiceCancellationOutcomePolicy.RequestStands):
// asked by the job before it sends anything, and by JobOperationsService.RetryAsync before it queues the job again.
internal static class InvoiceCancellationRequests
{
    // Null while the request stands; otherwise why nothing is sent, in plain words.
    public static async Task<string?> RefusalAsync(AppDbContext db, Invoice invoice, string correlationId, CancellationToken cancellationToken) =>
        InvoiceCancellationOutcomePolicy.RequestStands(invoice.Status,
            invoice.Status == InvoiceStatus.ManualReview && await ReviewCameFromAsync(db, invoice, correlationId, cancellationToken))
            ? null
            : InvoiceCancellationOutcomePolicy.RequestNotStandingMessage(invoice.Status);

    // The retry of a stopped job: null for any other job, and for one whose invoice cannot be found (the job names that itself).
    public static async Task<ServiceError?> RetryRefusalAsync(AppDbContext db, IntegrationJob job, CancellationToken cancellationToken) =>
        job.JobType == InvoicingJobTypes.InvoiceCancellation
            && await InvoiceJobLookups.FindInvoice(db, job.TenantId, job.PayloadJson, cancellationToken) is { } invoice
            && await RefusalAsync(db, invoice, job.CorrelationId, cancellationToken) is { } refusal
            ? new(InvoiceCancellationOutcomePolicy.RequestNotStandingCode, refusal, 409)
            : null;

    // The review comes from this request when the invoice's last change was saved by a finished run of the request's own job, under
    // the code that run ended with. Every later change of an invoice moves UpdatedAt past that run. The job's and the invoice's codes
    // alone would not do: a submission can leave the same code. What cannot be proven (the run's lease ran out before its end was
    // recorded, something was read into the invoice since) is the owner's review, not this request's.
    private static async Task<bool> ReviewCameFromAsync(AppDbContext db, Invoice invoice, string correlationId, CancellationToken cancellationToken)
    {
        if (invoice.LastErrorCode is not { } code) return false;
        var (changedAt, needle) = (invoice.UpdatedAt.ToUniversalTime(), invoice.Id.ToString());
        return await (from job in db.IntegrationJobs.AsNoTracking()
                      join attempt in db.JobAttempts.AsNoTracking() on job.Id equals attempt.JobId
                      where job.TenantId == invoice.TenantId && job.JobType == InvoicingJobTypes.InvoiceCancellation
                          && job.CorrelationId == correlationId && job.PayloadJson.Contains(needle)
                          && attempt.TenantId == invoice.TenantId && attempt.ErrorCode == code
                          && attempt.StartedAt <= changedAt && attempt.CompletedAt >= changedAt
                      select attempt.Id).AnyAsync(cancellationToken);
    }
}
