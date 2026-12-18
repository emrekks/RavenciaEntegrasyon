using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A product's content waits only behind the price and stock sends of its own store (JobPriorityPolicy.ProductContentJobTypes).
public sealed partial class StockDecreaseFirstPostgreSqlTests
{
    // Store A has a backlog of price edits (three queued ten minutes ago, three a minute ago) and an older product update; store B
    // has a product update queued five minutes ago. B's update goes between A's older and newer price edits, as any send of its
    // age would; A's own update waits until A's last price edit has gone.
    [PostgreSqlFact]
    public async Task AProductUpdate_WaitsOnlyBehindItsOwnStoresPriceSends()
    {
        var a = await SeedStoreAsync("PAZARAMA");
        var b = await AddConnectionAsync(a, "PTTAVM");
        var now = DateTimeOffset.UtcNow;
        await using (var db = database.CreateContext())
        {
            void Add(Guid connection, string type, int priority, string key, DateTimeOffset at) =>
                JobEnqueuer.Add(db, new IntegrationJobRequest(a.Tenant.Id, connection, type, "{}", key, "test", at) { Priority = priority, CreatedAt = at });
            var price = JobPriorityPolicy.ForStockSend(StockSendTier.PriceOrIncrease);
            for (var number = 0; number < 3; number++)
            {
                Add(a.Connection.Id, MarketplaceJobTypes.PriceInventorySync, price, $"a-price-old-{number}", now.AddMinutes(-10).AddSeconds(number));
                Add(a.Connection.Id, MarketplaceJobTypes.PriceInventorySync, price, $"a-price-new-{number}", now.AddMinutes(-1).AddSeconds(number));
            }
            Add(a.Connection.Id, MarketplaceJobTypes.ProductUpdate, JobPriorityPolicy.For(MarketplaceJobTypes.ProductUpdate, userInitiated: true), "a-product", now.AddMinutes(-12));
            Add(b.Connection.Id, MarketplaceJobTypes.ProductUpdate, JobPriorityPolicy.For(MarketplaceJobTypes.ProductUpdate, userInitiated: true), "b-product", now.AddMinutes(-5));
            await db.SaveChangesAsync();
        }

        var order = new List<string>();
        while (await LeaseNextWriteAsync() is { } job)
        {
            await using (var db = database.CreateContext()) order.Add(await db.IntegrationJobs.Where(x => x.Id == job.Id).Select(x => x.JobDedupKey).SingleAsync());
            await CompleteAsync(job, JobExecutionResult.Success());
        }
        var lastOldPrice = order.IndexOf("a-price-old-2");
        var firstNewPrice = order.IndexOf("a-price-new-0");
        Assert.InRange(order.IndexOf("b-product"), lastOldPrice + 1, firstNewPrice - 1);
        Assert.Equal("a-product", order[^1]);
        await using var check = database.CreateContext();
        Assert.Equal(JobPriorityPolicy.Default, await check.IntegrationJobs.Where(x => x.JobDedupKey == "b-product").Select(x => x.Priority).SingleAsync());
    }
}
