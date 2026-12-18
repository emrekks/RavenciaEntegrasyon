using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// 18 Dec 2026: "Küçülmeyi Onayla" was pressed for a Trendyol brand read the reader itself had cut short (200 of 824,078).
// While that approval lives, the next brand read may apply a shrink once. "Onayı Geri Al" takes it back: the issue is
// Open again and the next short read is refused as before. An approval never lets a read the reader judged incomplete
// (a failed page, pages that do not fit together) write anything: such a read throws before the shrink rule is asked.
public sealed partial class PostgreSqlTenantIsolationTests
{
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BrandShrinkApproval_NeverAppliesToAnIncompleteReadAndCanBeTakenBack(bool diff)
    {
        var (tenant, connection) = await SeedBrandDiffTenantAsync(diff ? "brand-shrink-revoke-diff" : "brand-shrink-revoke-copy");
        try
        {
            var list = DiffBrandList("R", 1_000);
            await SyncBrandListOkAsync(tenant.Id, connection.Id, list, diff);
            var stamps = await BrandRowStampsAsync(tenant.Id);
            var snapshot = (await CurrentBrandListAsync(tenant.Id, connection.Id)).Current;

            // No shrink issue: nothing to take back (404, the approval's own code), nothing written.
            await using (var db = fixture.CreateContext())
            {
                var none = await new ReferenceDataService(db, fixture.TimeProvider).RevokeBrandListShrinkApprovalAsync(tenant.Id, null, connection.Id, "revoke-none", CancellationToken.None);
                Assert.False(none.Succeeded);
                Assert.Equal("BRAND_LIST_SHRINK_NOT_FOUND", none.Error!.Code);
                Assert.Equal(404, none.Error.Status);
            }

            // A short read is refused and raises the issue; the owner approves it.
            RemoteReferenceItem[] shrunk = [.. list.Take(200)];
            Assert.Equal("REFERENCE_LIST_SHRANK", (await SyncBrandListAsync(tenant.Id, connection.Id, new PagedBrandPort(shrunk), diff)).ErrorCode);
            await using (var db = fixture.CreateContext())
                Assert.True((await new ReferenceDataService(db, fixture.TimeProvider).ApproveBrandListShrinkAsync(tenant.Id, null, connection.Id, "revoke-approve", CancellationToken.None)).Succeeded);
            Assert.True(ReferenceSyncService.IsLiveShrinkApproval(await BrandShrinkIssueAsync(tenant.Id, connection.Id), DateTimeOffset.UtcNow));

            // With the approval live, a read the reader judged incomplete writes nothing and leaves the approval unused:
            // the pages did not fit together (TrendyolReferencePaging) or a page failed.
            var inconsistent = await SyncBrandListAsync(tenant.Id, connection.Id, new PagedBrandPort(shrunk, pageSize: 100, failAtPage: 1, failure: TrendyolReferencePaging.InconsistentError()), diff);
            Assert.False(inconsistent.Succeeded);
            Assert.Equal(TrendyolReferencePaging.InconsistentCode, inconsistent.ErrorCode);
            var failed = await SyncBrandListAsync(tenant.Id, connection.Id, new PagedBrandPort(shrunk, pageSize: 100, failAtPage: 1), diff);
            Assert.False(failed.Succeeded);
            Assert.Equal(stamps, await BrandRowStampsAsync(tenant.Id));
            var unchanged = await CurrentBrandListAsync(tenant.Id, connection.Id);
            Assert.Equal(snapshot.Id, unchanged.Current.Id);
            Assert.Equal(snapshot.ContentHash, unchanged.Current.ContentHash);
            Assert.Equal(1_000, unchanged.Items.Count);
            Assert.Equal(IssueStatus.Acknowledged, (await BrandShrinkIssueAsync(tenant.Id, connection.Id))!.Status);

            // "Onayı Geri Al": the issue is Open again, the approval is no longer live, audited once.
            await using (var db = fixture.CreateContext())
            {
                var revoked = await new ReferenceDataService(db, fixture.TimeProvider).RevokeBrandListShrinkApprovalAsync(tenant.Id, null, connection.Id, "revoke-1", CancellationToken.None);
                Assert.True(revoked.Succeeded);
                Assert.Null(revoked.Value!.ApprovedAt);
                Assert.Null(revoked.Value.ApprovalExpiresAt);
                Assert.Equal(1_000, revoked.Value.CurrentCount);
            }
            var issue = await BrandShrinkIssueAsync(tenant.Id, connection.Id);
            Assert.Equal(IssueStatus.Open, issue!.Status);
            Assert.False(ReferenceSyncService.IsLiveShrinkApproval(issue, DateTimeOffset.UtcNow));

            // Taken back twice: the same view, nothing written again.
            await using (var db = fixture.CreateContext())
            {
                var again = await new ReferenceDataService(db, fixture.TimeProvider).RevokeBrandListShrinkApprovalAsync(tenant.Id, null, connection.Id, "revoke-2", CancellationToken.None);
                Assert.True(again.Succeeded);
                Assert.Null(again.Value!.ApprovedAt);
            }
            await using (var db = fixture.CreateContext())
            {
                Assert.Equal(1, await db.AuditLogs.AsNoTracking().CountAsync(x => x.TenantId == tenant.Id && x.Action == "REFERENCE_LIST_SHRINK_APPROVAL_REVOKED" && x.TargetId == connection.Id.ToString()));
                Assert.Equal(IssueStatus.Open, (await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.DedupeKey == ReferenceSyncService.BrandListShrankIssueKey(connection.Id))).Status);
            }

            // The next short read is refused again: the list stays whole.
            Assert.Equal("REFERENCE_LIST_SHRANK", (await SyncBrandListAsync(tenant.Id, connection.Id, new PagedBrandPort(shrunk), diff)).ErrorCode);
            Assert.Equal(stamps, await BrandRowStampsAsync(tenant.Id));
            Assert.Equal(1_000, (await CurrentBrandListAsync(tenant.Id, connection.Id)).Items.Count);
        }
        finally
        {
            await DeleteBrandDiffTenantAsync(tenant.Id);
        }
    }
}
