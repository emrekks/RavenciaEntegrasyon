using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// L16-2: the jobs a scheduled check queued shared one fixed correlation id with every check of every connection, so a job's
// detail read them all with their payloads (live: 7,867 jobs, 81 MB) and counted them as its own. Each run's jobs now carry the
// run's own id. Made-up codes and values.
public sealed partial class FullStockReconcilePostgreSqlTests
{
    [PostgreSqlFact]
    public async Task AScheduledRunsJobs_AreRelatedToTheirOwnRunOnly()
    {
        var seed = await SeedAsync();
        await PriceKnownAsync(seed, "A-S", "A-M", "B-S");
        await AddScheduleAsync(seed, FullStockReconcilePolicy.Hourly, FullStockReconcileModes.Diff);
        // Two cycles an hour apart; the first finds a difference and sends it.
        var first = await HourAsync(seed, [new("A-S", 0, 0), new("A-M", 5, 5, MarketSale: 480m), new("B-S", 3, 3)]);
        await DrainAsync(seed, new Scripted().Port("TRENDYOL"), first.Id);
        var second = await HourAsync(seed, EverythingRead);

        await using var db = fixture.CreateContext();
        var service = new JobOperationsService(db, seed.Run.Clock);
        foreach (var run in new[] { first, second })
        {
            var prefix = $"{FullStockReconcilePolicy.DedupPrefix}{run.Id:N}:";
            var jobs = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == seed.Run.Tenant.Id && x.JobDedupKey.StartsWith(prefix)).ToListAsync();
            Assert.Contains(jobs, job => job.JobType == MarketplaceJobTypes.StockReconciliation);
            Assert.Equal(run == first, jobs.Any(job => job.JobType == MarketplaceJobTypes.PriceInventorySync));
            // The schedule's round carries the run's id; what it queues carries the round's on (the worker runs a job under its
            // own id, this harness under a label, so the later jobs are given it here).
            Assert.Equal(FullStockReconcilePolicy.RunCorrelation(run.Id), jobs.OrderBy(job => job.CreatedAt).ThenBy(job => job.Id).First().CorrelationId);
            await db.IntegrationJobs.Where(x => x.TenantId == seed.Run.Tenant.Id && x.JobDedupKey.StartsWith(prefix)).ExecuteUpdateAsync(set => set.SetProperty(x => x.CorrelationId, FullStockReconcilePolicy.RunCorrelation(run.Id)));
            foreach (var job in jobs) Assert.Equal(jobs.Count, (await service.GetAsync(seed.Run.Tenant.Id, job.Id, CancellationToken.None)).Value!.Job.BatchCount);
        }

        // Jobs of before carry the fixed id, which names no run: such a job stands alone.
        var old = await db.IntegrationJobs.Where(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.StockReconciliation).ToListAsync();
        foreach (var job in old) job.CorrelationId = "full-stock-schedule";
        await db.SaveChangesAsync();
        Assert.True(old.Count > 1);
        Assert.Equal(1, (await service.GetAsync(seed.Run.Tenant.Id, old[0].Id, CancellationToken.None)).Value!.Job.BatchCount);
    }
}
