using System.Text.Json;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Option A of the plan of 11 Dec 2026 through the deep nightly run itself: its read (PlanFromReadAsync) passes when it began,
// and an AMBIGUOUS lane it saw at its confirmed value after the lane's last send is trusted again. The run sends nothing more
// for it, and the offer's LastSent* and marks stay as they were.
public sealed partial class FullStockReconcilePostgreSqlTests
{
    [PostgreSqlFact]
    public async Task Diff_ADeepReadOfTheConfirmedValue_ClearsAnAmbiguousLane_AndSendsNothing()
    {
        var seed = await SeedAsync();
        var port = new Scripted().Port(seed.Run.Connection.PlatformCode);
        Guid offerId;
        string before;
        await using (var db = fixture.CreateContext())
        {
            var offer = await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.TenantId == seed.Run.Tenant.Id && x.ConnectionId == seed.Run.Connection.Id && x.VariantId == seed.Variants["A-M"]);
            offerId = offer.Id;
            before = JsonSerializer.Serialize(offer);
            // A-M's stock lane: 5 confirmed two hours before the read began, AMBIGUOUS (two sends of 5 overlapped, as on 11 Dec).
            db.OfferWriteStates.Add(new OfferWriteState
            {
                OfferId = offer.Id,
                TenantId = seed.Run.Tenant.Id,
                ConnectionId = seed.Run.Connection.Id,
                VariantId = offer.VariantId,
                Code = offer.LastSentCode,
                PlatformCode = seed.Run.Connection.PlatformCode,
                StockMode = OfferLaneModes.Send,
                StockDesired = 5m,
                StockDesiredVersion = 1,
                StockConfirmed = 5m,
                StockConfirmedState = OfferConfirmedStates.Ambiguous,
                StockConfirmedVersion = 1,
                StockConfirmedAt = Start.AddHours(-2),
                StockConfirmedCode = offer.LastSentCode,
                PriceConfirmedState = OfferConfirmedStates.None,
                NeedsSend = true,
                CreatedAt = Start.AddDays(-1),
                UpdatedAt = Start.AddHours(-2)
            });
            await db.SaveChangesAsync();
        }
        var runId = await StartModeAsync(seed, FullStockReconcileModes.Diff);
        await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "read");
        await CompleteComparisonAsync(seed, (await RunRowAsync(runId)).ReadComparisonRunId!.Value, ProofAllClosed);
        Assert.Equal("FULL_STOCK_RECONCILE_COMPLETED", (await RunNextAsync(seed, port, MarketplaceJobTypes.StockReconciliation, "plan"))!.ErrorCode);

        await using var check = fixture.CreateContext();
        var state = await check.OfferWriteStates.AsNoTracking().SingleAsync(x => x.OfferId == offerId);
        Assert.Equal((OfferConfirmedStates.Observed, 5m, 1L, false), (state.StockConfirmedState, state.StockConfirmed!.Value, state.StockConfirmedVersion!.Value, state.NeedsSend));
        Assert.Equal(runId, state.ObservedRunId);
        Assert.Contains(await check.OfferWriteShadowDiffs.AsNoTracking().Where(x => x.OfferId == offerId).ToListAsync(), x => x.Kind == OfferWriteShadowDiffKinds.AmbiguousVsObserved);
        Assert.False(await check.IntegrationJobs.AnyAsync(x => x.TenantId == seed.Run.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync));
        Assert.False(await check.PriceStockSendLogs.AnyAsync(x => x.TenantId == seed.Run.Tenant.Id));
        Assert.Equal(before, JsonSerializer.Serialize(await check.ChannelOffers.AsNoTracking().SingleAsync(x => x.Id == offerId)));
    }
}
