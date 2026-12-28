using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Outside the installation's own workspace the control started by hand reads a store once an hour (tenant plan 5.4), stopping and
// resuming it included.
public sealed partial class FullStockReconcilePostgreSqlTests
{
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AControlByHand_ReadsTheStoreOnceAnHour(bool host)
    {
        var seed = await SeedAsync();
        await using (var db = fixture.CreateContext()) if (!host) await HostMarker.ForgetAsync(db, seed.Run.Tenant.Id);
        var actor = Guid.NewGuid();
        async Task<ServiceResult<FullStockReconcileStarted>> StartAsync()
        {
            await using var db = fixture.CreateContext();
            return await Service(db, clock: seed.Run.Clock).StartAsync(seed.Run.Tenant.Id, actor, new([seed.Run.Connection.Id], FullStockReconcileModes.Shadow), $"k-{Guid.NewGuid():N}", "test", CancellationToken.None);
        }
        async Task<string?> ResumeAsync(Guid runId)
        {
            await using var db = fixture.CreateContext();
            return (await Service(db, clock: seed.Run.Clock).ResumeAsync(seed.Run.Tenant.Id, actor, runId, "test", CancellationToken.None)).Error?.Code;
        }
        // Stopped while it reads: the read it had started is dropped by Devam Et.
        async Task StopReadingAsync(Guid runId)
        {
            await using var db = fixture.CreateContext();
            await db.FullStockReconcileRuns.Where(x => x.Id == runId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, FullStockReconcilePolicy.Paused).SetProperty(x => x.ReadComparisonRunId, Guid.NewGuid()));
        }

        var run = Assert.Single((await StartAsync()).Value!.Runs).Id;
        await StopReadingAsync(run);
        seed.Run.Clock.Advance(TimeSpan.FromMinutes(20));
        Assert.Equal(host ? null : ManualReadWait.Code, await ResumeAsync(run));
        if (host) return;

        var again = await StartAsync();
        Assert.Contains("son bir saat içinde elle kontrol edildi; 40 dakika sonra", again.Error!.Message, StringComparison.Ordinal);
        seed.Run.Clock.Advance(TimeSpan.FromMinutes(41));
        Assert.Null(await ResumeAsync(run));
        await StopReadingAsync(run);
        Assert.Equal(ManualReadWait.Code, await ResumeAsync(run));
        // Nor does a new start get round the read Devam Et began.
        Assert.Contains("60 dakika sonra", (await StartAsync()).Error!.Message, StringComparison.Ordinal);
        seed.Run.Clock.Advance(TimeSpan.FromMinutes(61));
        Assert.Single((await StartAsync()).Value!.Runs);
    }
}
