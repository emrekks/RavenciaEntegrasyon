using System.Linq.Expressions;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// 07-3: a job that sent nothing because a newer job of the same target carries the change (JobLeaseService.SupersededStopCodes) ends
// CANCELLED since 23 Dec 2026. The ones before it are stored as failures; İşlem Takibi reads them as İptal Edildi too: the badge,
// the state filter, the counts, "Tümü Görüldü" and the retry agree. The stored row is not changed.
internal static class ReplacedJobs
{
    private static readonly string[] Codes = OpenJobFailures.ReplacedCodes;
    private static readonly JobStatus[] Failed = OpenJobFailures.FailedStatuses;

    public static readonly Expression<Func<IntegrationJob, bool>> IsReplaced = job => Failed.Contains(job.Status) && job.LastErrorCode != null && Codes.Contains(job.LastErrorCode);

    public static readonly Expression<Func<IntegrationJob, bool>> IsNotReplaced = job => !(Failed.Contains(job.Status) && job.LastErrorCode != null && Codes.Contains(job.LastErrorCode));

    // The status the job screens show.
    public static JobStatus Shown(JobStatus status, string? errorCode) =>
        errorCode is not null && Failed.Contains(status) && Codes.Contains(errorCode, StringComparer.Ordinal) ? JobStatus.Cancelled : status;

    // The jobs shown with one of these statuses. Written with AND and OR alone: a conditional becomes a CASE over the status, which no
    // index answers (ReplacedJobsSqlTests).
    public static IQueryable<IntegrationJob> WithShownStatus(IQueryable<IntegrationJob> jobs, IReadOnlyCollection<JobStatus> statuses, bool continuing)
    {
        const string continueCode = MarketplaceHub.Application.JobExecutionResult.ContinueCode;
        var cancelled = statuses.Contains(JobStatus.Cancelled);
        return jobs.Where(x =>
            (statuses.Contains(x.Status)
                && !(Failed.Contains(x.Status) && x.LastErrorCode != null && Codes.Contains(x.LastErrorCode))
                && !(x.Status == JobStatus.RetryScheduled && x.LastErrorCode == continueCode))
            || (cancelled && Failed.Contains(x.Status) && x.LastErrorCode != null && Codes.Contains(x.LastErrorCode))
            || (continuing && x.Status == JobStatus.RetryScheduled && x.LastErrorCode == continueCode));
    }
}
