using MarketplaceHub.Application;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// A reference list read far below the stored list (ReferenceListShrink.RefuseUntrustedAsync) is read again the
// same day before it reaches the owner (incident 18 Dec 2026: Trendyol's page 0 answered 200 of 824,078 brands once, at
// 03:43; the owner was shown an open problem and a "Küçülmeyi Onayla" that was never needed). The job's first tries end in a
// Retry after BackOff, writing nothing and raising nothing; only its last try (Attempts) raises the shrink issue and
// ends blocked. A run outside the queue (no job) is refused at once, as before, and so is a list read inside another job (a
// product import reads a category's fields when they are a day old): that job goes on with the stored list and is not retried for it.
internal static class ReferenceListShrinkRetry
{
    internal const int Attempts = 3;
    internal const int BackOffMinutes = 45;
    internal static readonly TimeSpan BackOff = TimeSpan.FromMinutes(BackOffMinutes);

    // The Retry for this refused read, or null when it is its job's last try (or there is no job): then the caller
    // raises the shrink issue and blocks the job. A try is never planned past the job's MaxAttempts (that would end Dead).
    public static async Task<JobExecutionResult?> RetryAsync(AppDbContext db, Guid tenantId, Guid? jobId, ReferenceListShrink.Label label, int currentCount, int readCount, CancellationToken cancellationToken)
    {
        if (jobId is null) return null;
        var job = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Id == jobId)
            .Select(x => new { x.JobType, x.AttemptCount, x.MaxAttempts })
            .SingleOrDefaultAsync(cancellationToken);
        if (job is null || !job.JobType.EndsWith("_REFERENCE_SYNC", StringComparison.Ordinal) || job.AttemptCount >= Math.Min(Attempts, job.MaxAttempts)) return null;
        return JobExecutionResult.Retry(ReferenceListShrink.Code, Summary(label, currentCount, readCount), BackOff);
    }

    internal static string Summary(ReferenceListShrink.Label label, int currentCount, int readCount)
    {
        var turkish = System.Globalization.CultureInfo.GetCultureInfo("tr-TR");
        return $"{label.List} bu okumada {currentCount.ToString("N0", turkish)} kayıt yerine {readCount.ToString("N0", turkish)} kayıt döndü. "
            + $"Okuma güvenilir sayılmadı, {label.Kept}; liste {BackOffMinutes} dakika sonra yeniden okunacak.";
    }
}
