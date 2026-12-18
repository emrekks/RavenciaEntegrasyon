using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Incident 18 Dec 2026: a nightly Trendyol brand read got 200 of 824,078 brands and the owner was shown an open problem
// and "Küçülmeyi Onayla" at once. A brand read far below the stored list is now read again later the same day by its
// job's first tries (BrandListShrinkRetry); only the last try raises the shrink issue and blocks the job, and a later
// complete read closes it.
public sealed partial class PostgreSqlTenantIsolationTests
{
    private async Task<Guid> SeedBrandReadJobAsync(Guid tenantId, Guid connectionId, int attemptCount, int maxAttempts)
    {
        var now = DateTimeOffset.UtcNow;
        var job = new IntegrationJob
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = connectionId,
            JobType = MarketplaceJobTypes.ReferenceSync,
            PayloadJson = """{"resourceType":"BRANDS"}""",
            PayloadVersion = 1,
            PayloadHash = "brand-shrink-retry",
            JobDedupKey = $"brand-shrink-retry-{Guid.NewGuid():N}",
            EffectIdempotencyKey = $"effect-{Guid.NewGuid():N}",
            Priority = 1,
            // Never PENDING: the lease tests in the same database take any pending job.
            Status = JobStatus.Blocked,
            AvailableAt = now.AddHours(1),
            AttemptCount = attemptCount,
            MaxAttempts = maxAttempts,
            CorrelationId = $"corr-{Guid.NewGuid():N}",
            CreatedAt = now,
            Version = 1
        };
        await using var db = fixture.CreateContext();
        db.IntegrationJobs.Add(job);
        await db.SaveChangesAsync();
        return job.Id;
    }

    private async Task<JobExecutionResult> SyncBrandListAsJobAsync(Guid tenantId, Guid connectionId, IReadOnlyList<RemoteReferenceItem> items, bool diff, Guid jobId)
    {
        await using var db = fixture.CreateContext();
        var processor = new MarketplaceJobProcessor(db, null!, new PagedBrandPort(items), null!, null!, null!, null!, null!, null!, null!, null!, BrandWriteConfiguration(diff), fixture.TimeProvider);
        return await processor.ProcessAsync(tenantId, connectionId, MarketplaceJobTypes.ReferenceSync, """{"resourceType":"BRANDS"}""", "brand-shrink-retry", CancellationToken.None, jobId);
    }

    private async Task<OperationalIssue?> BrandShrinkIssueAsync(Guid tenantId, Guid connectionId)
    {
        await using var db = fixture.CreateContext();
        return await db.OperationalIssues.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.DedupeKey == $"reference-list-shrank:{connectionId:N}:BRANDS");
    }

    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BrandShrink_TheJobsFirstTriesRetryLaterWithoutAnIssueTheLastBlocksAndACompleteReadClosesIt(bool diff)
    {
        var (tenant, connection) = await SeedBrandDiffTenantAsync(diff ? "brand-shrink-retry-diff" : "brand-shrink-retry-copy");
        try
        {
            var list = DiffBrandList("R", 1_000);
            await SyncBrandListOkAsync(tenant.Id, connection.Id, list, diff);
            var stamps = await BrandRowStampsAsync(tenant.Id);
            // The incident's shape: the first page alone (200 brands) of a list of 1,000.
            RemoteReferenceItem[] firstPageOnly = [.. list.Take(200)];

            // Tries 1 and 2 of 6: retried in 45 minutes, nothing written, no issue for the owner.
            foreach (var attempt in new[] { 1, 2 })
            {
                var retried = await SyncBrandListAsJobAsync(tenant.Id, connection.Id, firstPageOnly, diff, await SeedBrandReadJobAsync(tenant.Id, connection.Id, attempt, 6));
                Assert.Equal(JobCompletionKind.Retry, retried.Kind);
                Assert.Equal("REFERENCE_LIST_SHRANK", retried.ErrorCode);
                Assert.Equal(TimeSpan.FromMinutes(45), retried.RetryAfter);
                Assert.Contains("1.000 kayıt yerine 200 kayıt", retried.ErrorSummary);
                Assert.Contains("45 dakika sonra yeniden okunacak", retried.ErrorSummary);
                Assert.Null(await BrandShrinkIssueAsync(tenant.Id, connection.Id));
                Assert.Equal(stamps, await BrandRowStampsAsync(tenant.Id));
            }

            // A job with a single try is never retried into Dead: it blocks at once.
            var single = await SyncBrandListAsJobAsync(tenant.Id, connection.Id, firstPageOnly, diff, await SeedBrandReadJobAsync(tenant.Id, connection.Id, 1, 1));
            Assert.Equal(JobCompletionKind.Blocked, single.Kind);
            await using (var db = fixture.CreateContext())
                await db.OperationalIssues.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();

            // Try 3: the last of the retries raises the issue and blocks, the stored list stays.
            var blocked = await SyncBrandListAsJobAsync(tenant.Id, connection.Id, firstPageOnly, diff, await SeedBrandReadJobAsync(tenant.Id, connection.Id, 3, 6));
            Assert.Equal(JobCompletionKind.Blocked, blocked.Kind);
            Assert.Equal("REFERENCE_LIST_SHRANK", blocked.ErrorCode);
            Assert.Equal(IssueStatus.Open, (await BrandShrinkIssueAsync(tenant.Id, connection.Id))!.Status);
            Assert.Equal(stamps, await BrandRowStampsAsync(tenant.Id));

            // The next complete read (a retry or the next scheduled one) takes the list and closes the issue: the owner
            // never needs "Küçülmeyi Onayla" for a read that only came back short once.
            var complete = await SyncBrandListAsJobAsync(tenant.Id, connection.Id, list, diff, await SeedBrandReadJobAsync(tenant.Id, connection.Id, 1, 6));
            Assert.True(complete.Succeeded, $"{complete.ErrorCode}: {complete.ErrorSummary}");
            var issue = await BrandShrinkIssueAsync(tenant.Id, connection.Id);
            Assert.Equal(IssueStatus.Resolved, issue!.Status);
            Assert.Equal(OperationalIssueKinds.ResolvedAuto, issue.ResolutionKind);
            await AssertBrandListIsAsync(tenant.Id, connection.Id, list);
        }
        finally
        {
            await using (var db = fixture.CreateContext())
            {
                await db.JobAttempts.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
                await db.IntegrationJobs.Where(row => row.TenantId == tenant.Id).ExecuteDeleteAsync();
            }
            await DeleteBrandDiffTenantAsync(tenant.Id);
        }
    }
}
