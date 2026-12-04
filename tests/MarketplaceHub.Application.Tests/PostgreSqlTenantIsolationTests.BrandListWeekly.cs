using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Scan 4 Dec 2026 (B9): a brand list read whole that comes back much shorter than the stored one is not taken on the
// full-copy path either (References:BrandDiffWrites=false): the stored list stays current, the shrink issue opens, the job
// is blocked with its cause and no staging snapshot is left behind.
public sealed partial class PostgreSqlTenantIsolationTests
{
    [PostgreSqlFact]
    public async Task BrandFullCopy_ASuspiciousShrinkKeepsTheStoredListAndRaisesTheIssue()
    {
        var (tenant, connection) = await SeedBrandDiffTenantAsync("brand-full-shrink");
        try
        {
            var list = DiffBrandList("F", 1_000);
            await SyncBrandListOkAsync(tenant.Id, connection.Id, list, diff: false);
            var before = (await CurrentBrandListAsync(tenant.Id, connection.Id)).Current;
            var stamps = await BrandRowStampsAsync(tenant.Id);

            // 30 % fewer brands, one new among them.
            RemoteReferenceItem[] shrunk = [.. list.Take(700), DiffBrand("F8888888", "Yeni")];
            var shrink = await SyncBrandListAsync(tenant.Id, connection.Id, new PagedBrandPort(shrunk), diff: false);

            Assert.Equal(JobCompletionKind.Blocked, shrink.Kind);
            Assert.Equal("REFERENCE_LIST_SHRANK", shrink.ErrorCode);
            Assert.Equal(stamps, await BrandRowStampsAsync(tenant.Id));
            var after = (await CurrentBrandListAsync(tenant.Id, connection.Id)).Current;
            Assert.Equal(before.Id, after.Id);
            Assert.Equal(before.ContentHash, after.ContentHash);
            Assert.Equal(1_000, after.ItemCount);
            Assert.Equal(1, await CountBrandSnapshotsAsync(tenant.Id));
            await using var db = fixture.CreateContext();
            var issue = await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.DedupeKey == $"reference-list-shrank:{connection.Id:N}:BRANDS");
            Assert.Equal(IssueStatus.Open, issue.Status);

            // A small, believable change (one brand gone, one added) is still taken on this path.
            RemoteReferenceItem[] small = [.. list.Skip(1), DiffBrand("F7777777", "Başka")];
            await SyncBrandListOkAsync(tenant.Id, connection.Id, small, diff: false);
            Assert.Equal(1_000, (await CurrentBrandListAsync(tenant.Id, connection.Id)).Current.ItemCount);
            Assert.Equal(IssueStatus.Resolved, (await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.Id == issue.Id)).Status);
        }
        finally
        {
            await DeleteBrandDiffTenantAsync(tenant.Id);
        }
    }
}
