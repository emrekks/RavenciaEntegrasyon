using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// 07-3: the İşler list's state filter counts a replaced job as İptal. A conditional in the filter becomes a CASE over the status, which no
// index answers (live, 26 Dec 2026: 211 ms and 108,455 blocks for a page, 0.5 ms and 99 blocks written with AND and OR).
public sealed class ReplacedJobsSqlTests
{
    [Theory]
    [InlineData(false, JobStatus.Dead, JobStatus.ManualReview, JobStatus.Blocked)]
    [InlineData(false, JobStatus.Cancelled)]
    [InlineData(true, JobStatus.Leased)]
    [InlineData(true)]
    public void TheStateFilterIsPlainComparisons(bool continuing, params JobStatus[] statuses)
    {
        using var db = DashboardOrderVisibilityTests.MetadataOnlyContext();
        var sql = ReplacedJobs.WithShownStatus(db.IntegrationJobs, statuses, continuing).ToQueryString();
        var where = sql[sql.IndexOf("WHERE", StringComparison.Ordinal)..];
        Assert.DoesNotContain("CASE", where, StringComparison.Ordinal);
        Assert.Contains("\"Status\" = ANY", where, StringComparison.Ordinal);
    }
}
