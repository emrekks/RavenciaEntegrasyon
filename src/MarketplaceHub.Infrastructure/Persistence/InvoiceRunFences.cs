using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// 12 Dec 2026: what keeps two runs of one invoice job (a run that froze past its lease and the run that took the job over)
// from writing the provider twice, and what tidies up after such a pair (InvoicingJobProcessor's Submit, InvoiceCancellationJob and InvoiceReconcileJob).
internal static class InvoiceRunFences
{
    // The note of a submission job whose invoice another run of it already issued.
    public const string AlreadySubmittedCode = "INVOICE_ALREADY_SUBMITTED";
    public const string AlreadySubmittedSummary = "Fatura başka bir işlemle gönderilmiş; yeniden gönderilmedi.";

    // A submission job whose invoice is no longer Submitting and was not issued by another run: a refusal, in plain words.
    public static JobExecutionResult StateMismatch() => JobExecutionResult.Blocked("INVOICE_SUBMIT_STATE_MISMATCH",
        "Fatura gönderilmedi: fatura artık gönderilmeyi bekleyen durumda değil. Faturanın durumunu Faturalar sayfasından kontrol edin.");

    // The closing code of a submission attempt left STARTED by a run that lost to a later, accepted attempt of the same invoice.
    public const string SupersededAttemptCode = "INVOICE_SUBMISSION_SUPERSEDED";

    // The audit row saved right before an e-Archive cancellation request leaves (Cancel's fence).
    public const string CancellationRequestSentAction = "EFATURAM_CANCELLATION_REQUEST_SENT";

    // How long a cancellation request without an outcome save counts as possibly still in flight. Longer than a lease
    // (JobRetryPolicy.DefaultLeaseDuration, 2 minutes) many times over; after it a run of the job asks the provider again.
    public static readonly TimeSpan CancellationInFlightWindow = TimeSpan.FromMinutes(10);

    // The states of an invoice the provider accepted for creation and that went on from there as it should: sent and
    // awaiting the provider's acceptance, accepted, on its way to or on the marketplace, or delivery refused there (an
    // issued invoice; the delivery has its own notice). Review, unknown results, refusals, cancellations and adjustments are
    // not "issued by another run".
    public static bool IsIssuedState(InvoiceStatus status) =>
        status is InvoiceStatus.Submitted or InvoiceStatus.Accepted or InvoiceStatus.MarketplacePending or InvoiceStatus.MarketplaceFailed or InvoiceStatus.Completed;

    // Issued: one of those states, the provider's reference on the invoice, and a submission attempt the provider answered
    // with success (the proof of issuing InvoiceCancellationOutcomePolicy.CanRequestFromReview uses too).
    public static async Task<bool> IssuedByAnotherRunAsync(AppDbContext db, Guid tenantId, Invoice invoice, CancellationToken cancellationToken) =>
        IsIssuedState(invoice.Status) && !string.IsNullOrWhiteSpace(invoice.ExternalReference)
        && await db.InvoiceSubmissionAttempts.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id && x.Outcome == "SUCCEEDED", cancellationToken);

    // A run that lost the submission to another run can leave its attempt STARTED for good. Once the invoice is issued
    // (IsIssuedState, with the provider's reference) and a later attempt of it was accepted, such an attempt is closed as
    // UNKNOWN (its own answer was never recorded; the invoice exists under the same UUID either way) with SupersededAttemptCode.
    // Nothing else of the invoice changes; an invoice in any other state keeps its attempts as they are.
    public static async Task CloseSupersededStartedAttemptsAsync(AppDbContext db, TimeProvider clock, Guid tenantId, Invoice invoice, CancellationToken cancellationToken)
    {
        if (!IsIssuedState(invoice.Status) || string.IsNullOrWhiteSpace(invoice.ExternalReference)) return;
        var attempts = await db.InvoiceSubmissionAttempts.AsNoTracking().Where(x => x.TenantId == tenantId && x.InvoiceId == invoice.Id)
            .Select(x => new { x.Id, x.Outcome, x.AttemptNumber }).ToListAsync(cancellationToken);
        var lastAccepted = attempts.Where(x => x.Outcome == "SUCCEEDED").Select(x => (int?)x.AttemptNumber).Max();
        var candidates = attempts.Where(x => x.Outcome == "STARTED" && x.AttemptNumber < lastAccepted).Select(x => x.Id).ToArray();
        if (candidates.Length == 0) return;
        // Locked and read again: an attempt another writer closed meanwhile (its own run's answer, the owner's statement)
        // keeps that outcome; only one still STARTED is closed here.
        await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        var stillStarted = await db.InvoiceSubmissionAttempts.FromSqlInterpolated($"""
            SELECT * FROM billing.invoice_submission_attempts
            WHERE "TenantId" = {tenantId} AND "Id" = ANY({candidates}) AND "Outcome" = 'STARTED'
            FOR UPDATE
            """).ToListAsync(cancellationToken);
        var now = clock.GetUtcNow();
        foreach (var attempt in stillStarted)
        {
            attempt.Outcome = "UNKNOWN";
            attempt.ErrorCode = SupersededAttemptCode;
            attempt.CompletedAt = now;
        }
        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
    }

    // Whether a cancellation request of this invoice went out and no outcome was saved since: every outcome save moves the
    // invoice's UpdatedAt past the request's trace (the trace save itself leaves UpdatedAt as it was).
    public static Task<bool> CancellationRequestInFlightAsync(AppDbContext db, Invoice invoice, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var target = invoice.Id.ToString("D");
        var lastOutcome = invoice.UpdatedAt.ToUniversalTime();
        var windowStart = now.Add(-CancellationInFlightWindow).ToUniversalTime();
        return db.AuditLogs.AsNoTracking().AnyAsync(x => x.TenantId == invoice.TenantId && x.Action == CancellationRequestSentAction
            && x.TargetType == "Invoice" && x.TargetId == target && x.CreatedAt > lastOutcome && x.CreatedAt > windowStart, cancellationToken);
    }

    // Cancel's fence, right before the provider's cancellation call. A run that took the job over while an earlier run's
    // request may still be in flight (CancellationRequestInFlightAsync) waits as a pending cancellation does. Otherwise this
    // request's trace is saved with a move of the invoice's version, so a run that read the invoice before another run's trace
    // or outcome (it froze past its lease) fails on the version and sends nothing.
    public static async Task FenceCancellationRequestAsync(AppDbContext db, Invoice invoice, string correlationId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (await CancellationRequestInFlightAsync(db, invoice, now, cancellationToken))
            throw new JobProcessingException(JobExecutionResult.Retry("INVOICE_CANCELLATION_REMOTE_PENDING", "E-Arşiv iptal isteği henüz nihai duruma ulaşmadı.", TimeSpan.FromMinutes(2)));
        db.AuditLogs.Add(new AuditLog
        {
            TenantId = invoice.TenantId,
            Action = CancellationRequestSentAction,
            TargetType = "Invoice",
            TargetId = invoice.Id.ToString("D"),
            Reason = "efaturam-cancellation-request",
            CorrelationId = correlationId,
            CreatedAt = now
        });
        invoice.BumpVersion();
        await db.SaveChangesAsync(cancellationToken);
    }
}
