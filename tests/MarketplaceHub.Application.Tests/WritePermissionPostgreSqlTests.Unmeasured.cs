using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Plan item 6, phase F2 step C: the bindings of the paths the shadow has not measured on live yet (default off). With their switches
// on, the product's "Platformlarda Güncelle" and its manual SUBMIT, and an offer price edit's outbox, give row by row the same outcome
// as with them off (the code a refusal carries included), and WritePermission's decision never differed from the paths' own.
public sealed partial class WritePermissionPostgreSqlTests
{
    private static readonly WriteGateFamily[] UnmeasuredFamilies =
        [WriteGateFamily.PriceChangeEnqueue, WriteGateFamily.PanelSend, WriteGateFamily.PanelSubmit, WriteGateFamily.Publication, WriteGateFamily.InvoiceLink, WriteGateFamily.OrderAction];

    private async Task<string> UnmeasuredRowAsync(GateState state, bool bound, Func<Seed, Task<string>> path)
    {
        var seed = await SeedAsync(state);
        foreach (var family in UnmeasuredFamilies) seed.Run.Settings[WriteGateDecision.SwitchKey(family)] = bound ? "true" : "false";
        var host = WriteGateDecision.Configured;
        WriteGateDecision.Configure(seed.Configuration);
        try { return $"{state} => {await path(seed)}"; }
        finally
        {
            WriteGateDecision.Configure(host);
            await RetireAsync(seed);
        }
    }

    [PostgreSqlTheory]
    [MemberData(nameof(PlatformData))]
    public async Task UnmeasuredGates_SwitchedOn_GiveTheSameOutcomes(string platform)
    {
        var outcomes = new Dictionary<bool, List<string>> { [false] = [], [true] = [] };
        foreach (var bound in new[] { false, true })
        {
            var shadow = new WriteGateShadow(configuration: null, logger: null, enabled: false);
            using var watching = WriteGateShadow.Use(shadow);
            foreach (var state in States(platform).Append(new GateState(platform, Price: false, Stock: null)))
            {
                outcomes[bound].Add(await UnmeasuredRowAsync(state, bound, async seed =>
                {
                    ServiceResult<Guid> queued;
                    await using (var db = fixture.CreateContext(new FrozenClock(Start)))
                        queued = await PanelService(db, seed).EnqueueProductPriceInventorySyncAsync(seed.TenantId, seed.ProductId, seed.ConnectionId, $"wp-{Guid.NewGuid():N}", "wp", CancellationToken.None);
                    if (!queued.Succeeded) return $"panel refused {queued.Error!.Code}";
                    var push = (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).SingleOrDefault();
                    return push is null ? "panel queued nothing" : $"panel {await SubmitAsync(seed, push)}";
                }));
                outcomes[bound].Add(await UnmeasuredRowAsync(state, bound, async seed =>
                {
                    await using (var db = fixture.CreateContext(new FrozenClock(Start)))
                    {
                        var offer = await db.ChannelOffers.FindAsync(seed.OfferId);
                        offer!.SalePrice = 125m;
                        offer.PriceVersion++;
                        await StockProjectionOutbox.EnqueuePriceChangesAsync(db, seed.TenantId, [offer], Start, CancellationToken.None);
                        await db.SaveChangesAsync();
                    }
                    return $"price edit {(await JobsAsync(seed, MarketplaceJobTypes.StockProjectionDispatch)).Count} dispatch";
                }));
            }
            if (bound)
            {
                Assert.True(shadow.BoundCompared > 0, "no unmeasured gate was decided");
                Assert.True(shadow.BoundMismatched == 0, string.Join(Environment.NewLine, shadow.Recent.Select(x => $"{x.Path} {x.Stages} own={x.Own} evaluated={x.Evaluated} [{x.Reasons}]")));
                Assert.Equal(0, shadow.BoundFailures);
                Assert.True(shadow.Paths.GetValueOrDefault("StockProjectionOutbox.EnqueuePriceChangesAsync [bound]").Compared > 0, string.Join(", ", shadow.Paths.Keys));
            }
            else Assert.Equal(0, shadow.BoundCompared);
        }
        Assert.Equal(outcomes[false], outcomes[true]);
    }
}
