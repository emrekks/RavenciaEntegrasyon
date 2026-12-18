using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The owner's -3 sends a decrease raises are chosen in the database (StockDecreaseFirst.OwnerSendsCarryingStock).
public sealed partial class StockDecreaseFirstPostgreSqlTests
{
    // One owner's send whose payload is no longer JSON (it names the variant, so only the JSON check keeps it from the cast) never
    // stops a decrease: the sale's dispatch still runs and raises the owner's valid send, and a stopped decrease hands its place
    // on; the malformed one is skipped and keeps -3.
    [PostgreSqlFact]
    public async Task AMalformedOwnersSend_IsSkipped_AndTheDecreasesStillRaiseTheOthers()
    {
        var store = await SeedStoreAsync("PAZARAMA");
        await SellAsync(store, 1m);
        var owners = await OwnerSendsAsync(store);
        var broken = Guid.CreateVersion7();
        var at = DateTimeOffset.UtcNow.AddMinutes(-1);
        await using (var db = database.CreateContext())
        {
            var payload = $"{{\"Lines\":[{{\"VariantId\":\"{store.Variant.Id:D}\",\"QuantityOmitted\":false";
            JobEnqueuer.Add(db, new IntegrationJobRequest(store.Tenant.Id, store.Connection.Id, MarketplaceJobTypes.PriceInventorySync, payload, $"owner:{broken:N}", "owner-send", at)
            {
                Id = broken,
                Priority = JobPriorityPolicy.UserAction,
                TriggerType = "user",
                CreatedAt = at
            });
            await db.SaveChangesAsync();
        }

        var dispatch = await LeaseNextWriteAsync();
        Assert.Equal(MarketplaceJobTypes.StockProjectionDispatch, dispatch?.JobType);
        await RunAsync(dispatch!);
        await using (var db = database.CreateContext())
        {
            var stopped = new IntegrationJob
            {
                Id = Guid.CreateVersion7(),
                TenantId = store.Tenant.Id,
                ConnectionId = store.Connection.Id,
                JobType = MarketplaceJobTypes.PriceInventorySync,
                PayloadJson = "{}",
                PayloadHash = "-",
                JobDedupKey = "stopped",
                EffectIdempotencyKey = "stopped",
                CorrelationId = "stopped",
                Priority = JobPriorityPolicy.Realtime,
                CreatedAt = at.AddMinutes(-5)
            };
            await StockDecreaseFirst.RaiseReplacementsAsync(db, stopped, [new PriceInventoryPushLine(store.Variant.Id, store.Offer.Id, store.Variant.Barcode!, 9m, 150m, 120m, "TRY", 2, 1, "hash")], CancellationToken.None);
        }

        await using var check = database.CreateContext();
        var priorities = await check.IntegrationJobs.AsNoTracking().Where(x => x.Id == owners.Id || x.Id == broken).ToDictionaryAsync(x => x.Id, x => x.Priority);
        Assert.Equal((JobPriorityPolicy.Realtime, JobPriorityPolicy.UserAction), (priorities[owners.Id], priorities[broken]));
    }
}
