using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Plan item 6 (14 Dec 2026), the API's blind spot: a decision taken inside an open transaction (a stock edit's outbox runs inside
// InventoryService's serializable transaction) was skipped by the shadow (427 on live, 10-13 Dec). It is now compared once the
// transaction has committed, on the shadow's own connection (WriteGateShadowCommits); a rollback drops it; a context without the
// commit hook still skips it (Shadow_SamplesPerDecision_AndSkipsInsideATransaction).
// Since 19 Dec 2026 the outbox is bound (ARC-012 F3) and decides in place; the deferral stays for the paths not bound yet.
public sealed partial class WritePermissionPostgreSqlTests
{
    [PostgreSqlFact]
    public async Task Shadow_InsideATransaction_ComparesAfterTheCommit_AndDropsARollback()
    {
        var seed = await SeedAsync(new GateState("N11"));
        var shadow = new WriteGateShadow(seed.Configuration, null, enabled: true, sample: TimeSpan.Zero, source: OwnSource());
        await using (var db = fixture.CreateContextWith(WriteGateShadowCommits.Instance))
        {
            await using (var transaction = await db.Database.BeginTransactionAsync())
            {
                await shadow.CompareAsync(db, seed.Configuration, "p", seed.TenantId, seed.ConnectionId, true, CancellationToken.None, WriteGateStage.AutomaticDispatch);
                Assert.Equal(1, shadow.Deferred);
                Assert.Equal(0, shadow.Compared + shadow.Skipped);
                await transaction.CommitAsync();
            }
            await WriteGateShadowCommits.DrainAsync();
            Assert.Equal(1, shadow.Compared);
            Assert.Equal(0, shadow.Mismatched);
            // A decision that would differ, in a transaction that rolls back: it took no effect, so it is never compared.
            await using (var transaction = await db.Database.BeginTransactionAsync())
            {
                await shadow.CompareAsync(db, seed.Configuration, "p", seed.TenantId, seed.ConnectionId, false, CancellationToken.None, WriteGateStage.AutomaticDispatch);
                await transaction.RollbackAsync();
            }
            await WriteGateShadowCommits.DrainAsync();
            Assert.Equal(1, shadow.Compared);
            Assert.Equal(0, shadow.Mismatched);
            Assert.Equal(1, shadow.Skipped);
            Assert.Equal(2, shadow.Deferred);
        }
        await RetireAsync(seed);
    }

    // A transaction disposed without a commit or rollback event leaves nothing behind: its comparison never runs on a later
    // transaction's commit, even when the provider hands the same transaction object out again.
    [PostgreSqlFact]
    public async Task Shadow_ATransactionDisposedWithoutCommit_NeverComparesOnALaterCommit()
    {
        var seed = await SeedAsync(new GateState("N11"));
        var shadow = new WriteGateShadow(seed.Configuration, null, enabled: true, sample: TimeSpan.Zero, source: OwnSource());
        await using (var db = fixture.CreateContextWith(WriteGateShadowCommits.Instance))
        {
            await using (await db.Database.BeginTransactionAsync())
                // A decision that would differ (the stage is open): if it ran later it would be a false mismatch.
                await shadow.CompareAsync(db, seed.Configuration, "stale", seed.TenantId, seed.ConnectionId, false, CancellationToken.None, WriteGateStage.AutomaticDispatch);
            await using (var next = await db.Database.BeginTransactionAsync())
            {
                await shadow.CompareAsync(db, seed.Configuration, "fresh", seed.TenantId, seed.ConnectionId, true, CancellationToken.None, WriteGateStage.AutomaticDispatch);
                await next.CommitAsync();
            }
            await WriteGateShadowCommits.DrainAsync();
        }
        Assert.Equal(2, shadow.Deferred);
        Assert.Equal(1, shadow.Compared);
        Assert.Equal(0, shadow.Mismatched);
        Assert.False(shadow.Paths.ContainsKey("stale"), string.Join(", ", shadow.Paths.Keys));
        await RetireAsync(seed);
    }

    // The real API path: a stock edit (InventoryService.AdjustAsync, a serializable transaction) queues its dispatch through the
    // outbox inside the transaction. The outbox is bound (ChangeEnqueue): it decides with WritePermission in place, over the rows its
    // own check read inside the transaction, so nothing waits for the commit; no difference, and the edit's own result and dispatch
    // are as they were.
    [PostgreSqlTheory]
    [InlineData("N11", true)]
    [InlineData("TRENDYOL", true)]
    [InlineData("N11", false)]
    public async Task Bound_AStockEditsOutbox_DecidesInPlaceInsideItsTransaction(string platform, bool stockWrites)
    {
        var seed = await SeedAsync(new GateState(platform, Stock: stockWrites));
        var (shadow, log) = Watch(seed);
        await using (var db = fixture.CreateContextWith(WriteGateShadowCommits.Instance))
        {
            var edited = await PanelService(db, seed).AdjustAsync(seed.TenantId, Guid.NewGuid(), seed.VariantId, new(1m, "Yazma kapısı testi", $"wp-{Guid.NewGuid():N}"), $"wp-{Guid.NewGuid():N}", "wp", CancellationToken.None);
            Assert.True(edited.Succeeded, edited.Error?.Code);
        }
        await WriteGateShadowCommits.DrainAsync();
        Assert.Equal(0, shadow.Deferred);
        Assert.Equal(0, shadow.Skipped);
        Assert.True(shadow.Paths.TryGetValue("StockProjectionOutbox.EnqueueAsync [bound]", out var counts) && counts.Compared >= 1, string.Join(", ", shadow.Paths.Keys));
        Assert.Equal(0, shadow.Mismatched + shadow.BoundMismatched);
        Assert.DoesNotContain(log.Lines, x => x.Message.StartsWith("write-gate mismatch", StringComparison.Ordinal));
        Assert.Equal(stockWrites ? 1 : 0, (await JobsAsync(seed, MarketplaceJobTypes.StockProjectionDispatch)).Count);
        await RetireAsync(seed);
    }
}
