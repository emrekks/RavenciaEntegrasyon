using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-012 phase F3 (19 Dec 2026): the families bound after the F2 measurement (the product's "Platformlarda Güncelle" and its manual
// SUBMIT, an offer price edit's outbox). Bound by default (their switches empty), they give row by row the same outcome as with their
// switches off (the code a refusal carries included), and WritePermission's decision never differed from the paths' own.
public sealed partial class WritePermissionPostgreSqlTests
{
    private static readonly WriteGateFamily[] PanelFamilies = [WriteGateFamily.PriceChangeEnqueue, WriteGateFamily.PanelSend, WriteGateFamily.PanelSubmit];

    private async Task<string> PanelRowAsync(WriteGateLog decisions, GateState state, bool bound, Func<Seed, Task<string>> path)
    {
        var seed = await SeedAsync(state);
        // Empty is the code default (bound); false leaves the family to its own gates.
        foreach (var family in PanelFamilies) seed.Run.Settings[WriteGateDecision.SwitchKey(family)] = bound ? "" : "false";
        // The outbox reads its switches through its context from the container (WriteGateSwitches.Of): this flow's contexts carry one
        // holding the row's configuration and the test's decision log (WriteGateLog.Of), as the host's contexts carry the host's.
        using var services = new ServiceCollection().AddSingleton(new WriteGateSwitches(seed.Configuration)).AddSingleton(decisions).BuildServiceProvider();
        using var flow = PostgreSqlTenantIsolationFixture.UseServices(services);
        try { return $"{state} => {await path(seed)}"; }
        finally { await RetireAsync(seed); }
    }

    [PostgreSqlTheory]
    [MemberData(nameof(PlatformData))]
    public async Task PanelGates_BoundByDefault_GiveTheSameOutcomes(string platform)
    {
        var outcomes = new Dictionary<bool, List<string>> { [false] = [], [true] = [] };
        foreach (var bound in new[] { false, true })
        {
            var decisions = new WriteGateLog(logger: null);
            foreach (var state in States(platform).Append(new GateState(platform, Price: false, Stock: null)))
            {
                outcomes[bound].Add(await PanelRowAsync(decisions, state, bound, async seed =>
                {
                    ServiceResult<Guid> queued;
                    await using (var db = fixture.CreateContext(new FrozenClock(Start)))
                        queued = await PanelService(db, seed).EnqueueProductPriceInventorySyncAsync(seed.TenantId, seed.ProductId, seed.ConnectionId, $"wp-{Guid.NewGuid():N}", "wp", CancellationToken.None);
                    if (!queued.Succeeded) return $"panel refused {queued.Error!.Code}";
                    var push = (await JobsAsync(seed, MarketplaceJobTypes.PriceInventorySync)).SingleOrDefault();
                    return push is null ? "panel queued nothing" : $"panel {await SubmitAsync(seed, push)}";
                }));
                outcomes[bound].Add(await PanelRowAsync(decisions, state, bound, async seed =>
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
                Assert.True(decisions.Compared > 0, "no panel gate was decided");
                Assert.True(decisions.Mismatched == 0, string.Join(Environment.NewLine, decisions.Recent.Select(x => $"{x.Path} {x.Stages} own={x.Own} evaluated={x.Evaluated} [{x.Reasons}]")));
                Assert.Equal(0, decisions.Failures);
                foreach (var path in new[] { "StockProjectionOutbox.EnqueuePriceChangesAsync [bound]", "InventoryService.EnqueueProductPriceInventorySyncAsync [bound]" })
                    Assert.True(decisions.Paths.GetValueOrDefault(path).Compared > 0, $"{path} was never decided: {string.Join(", ", decisions.Paths.Keys)}");
                // Shopify has no panel send (its update goes as a publication), so it never reaches a manual SUBMIT.
                if (platform != "SHOPIFY")
                    Assert.True(decisions.Paths.GetValueOrDefault("PriceStockService.SubmitGate (manual) [bound]").Compared > 0, string.Join(", ", decisions.Paths.Keys));
            }
            else Assert.Equal(0, decisions.Compared);
        }
        Assert.Equal(outcomes[false], outcomes[true]);
    }
}
