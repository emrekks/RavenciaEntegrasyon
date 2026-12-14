using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Offer write model F2, slice 2: the acceptance switch through the real composer (Trendyol). Exactly the send an accepted reason
// covers disappears, nothing is settled for it (its mark stays due), and nothing else changes: another reason, an ignored name,
// a held price or the switch empty send as legacy does.
public sealed partial class OfferWriteShadowPostgreSqlTests
{
    private static OfferWriteShadow Accepting(string? accept) => new(true, null, TimeSpan.FromSeconds(10))
    {
        Mirror = true,
        DecideFrom = new HashSet<string>(StringComparer.Ordinal) { "TRENDYOL" },
        Accept = accept is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["TRENDYOL"] = accept }
    };

    private async Task<(ServiceResult<PriceInventoryDraft> Draft, long Accepted)> BuildWithAsync(Seeded seed, string? accept, IReadOnlyCollection<Guid>? heldPrices = null)
    {
        var shadow = Accepting(accept);
        using var scope = OfferWriteShadow.Use(shadow);
        await using var db = fixture.CreateContext();
        var draft = await new PriceInventoryComposer(db, new OfferWriteObservations()).BuildAsync(seed.TenantId, seed.ConnectionId, new() { Automatic = true, PriceHeldVariantIds = heldPrices }, CancellationToken.None);
        return (draft, shadow.DecisionAccepted);
    }

    private async Task ConfirmModelAsync(Seeded seed)
    {
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        await using var db = fixture.CreateContext();
        await db.OfferWriteStates.Where(x => x.OfferId == seed.OfferId).ExecuteUpdateAsync(set => set
            .SetProperty(x => x.StockConfirmedState, OfferConfirmedStates.Confirmed).SetProperty(x => x.PriceConfirmedState, OfferConfirmedStates.Confirmed));
    }

    private async Task<long?> StockMarkAsync(Seeded seed)
    {
        await using var db = fixture.CreateContext();
        return await db.ChannelOffers.AsNoTracking().Where(x => x.Id == seed.OfferId).Select(x => x.LastStockProjectionVersion).SingleAsync();
    }

    // The marketplace confirmed 5 to the model; the stock mark was cleared (legacy sends 5 again, the price riding along).
    [PostgreSqlFact]
    public async Task AnAcceptedValueAlreadyConfirmedLeavesOutOnlyThatSendAndSettlesNothing()
    {
        var seed = await SeedAsync(available: 5m);
        await ConfirmModelAsync(seed);
        await using (var db = fixture.CreateContext())
            await db.ChannelOffers.Where(x => x.Id == seed.OfferId).ExecuteUpdateAsync(set => set.SetProperty(x => x.LastStockProjectionVersion, (long?)null));

        var legacy = await BuildWithAsync(seed, null);
        Assert.True(legacy.Draft.Succeeded, legacy.Draft.Error?.Code);
        var line = Assert.Single(legacy.Draft.Value!.Lines);
        Assert.Equal((5m, false, false), (line.Quantity, line.QuantityOmitted, line.PriceOmitted));

        // Not accepted: another reason, a name that cannot be accepted, the switch empty: the same request as legacy.
        foreach (var accept in new[] { "", OfferWriteDecision.InFlightCarriesValue, "VALUE_EQUALS_LEGACY,REFUSED,BOGUS" })
        {
            var same = await BuildWithAsync(seed, accept);
            Assert.Equal((legacy.Draft.Value.PayloadJson, 0L), (same.Draft.Value!.PayloadJson, same.Accepted));
        }
        // A held price bars the offer from any accepted reason.
        var held = await BuildWithAsync(seed, OfferWriteDecision.ValueAlreadyConfirmed, [seed.VariantId]);
        Assert.Equal((false, 0L), (Assert.Single(held.Draft.Value!.Lines).QuantityOmitted, held.Accepted));

        var accepted = await BuildWithAsync(seed, OfferWriteDecision.ValueAlreadyConfirmed);
        Assert.Equal(("NO_EXTERNAL_CHANGES", 1L), (accepted.Draft.Error?.Code, accepted.Accepted));
        // Left out, never settled: the mark still says the stock was not sent.
        Assert.Null(await StockMarkAsync(seed));
    }

    // 6 is on its way in a send still out (the model's lane in flight with it); legacy sends 6 a second time.
    [PostgreSqlFact]
    public async Task AnAcceptedInFlightValueLeavesTheSecondSendOut()
    {
        var seed = await SeedAsync(available: 5m);
        await ConfirmModelAsync(seed);
        var job = Guid.CreateVersion7();
        await using (var db = fixture.CreateContext())
        {
            await db.InventoryItems.Where(x => x.VariantId == seed.VariantId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Available, 6m).SetProperty(x => x.OnHand, 6m).SetProperty(x => x.ProjectionVersion, 4L));
            await db.OfferWriteStates.Where(x => x.OfferId == seed.OfferId).ExecuteUpdateAsync(set => set
                .SetProperty(x => x.StockInFlightJobId, job).SetProperty(x => x.StockInFlightValue, 6m).SetProperty(x => x.StockInFlightVersion, 2L)
                .SetProperty(x => x.StockInFlightPhase, OfferInFlightPhases.Submitted).SetProperty(x => x.StockInFlightAt, fixture.Now.ToUniversalTime()));
        }
        var legacy = await BuildWithAsync(seed, null);
        Assert.Equal((6m, false), (Assert.Single(legacy.Draft.Value!.Lines).Quantity, legacy.Draft.Value.Lines[0].QuantityOmitted));
        var other = await BuildWithAsync(seed, OfferWriteDecision.ValueAlreadyConfirmed);
        Assert.Equal((legacy.Draft.Value.PayloadJson, 0L), (other.Draft.Value!.PayloadJson, other.Accepted));
        var accepted = await BuildWithAsync(seed, OfferWriteDecision.InFlightCarriesValue);
        Assert.Equal(("NO_EXTERNAL_CHANGES", 1L), (accepted.Draft.Error?.Code, accepted.Accepted));
        Assert.Equal(3L, await StockMarkAsync(seed));
    }
}
