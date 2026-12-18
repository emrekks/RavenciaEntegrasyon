using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed class StockPricePublishingPolicyTests
{
    private static readonly Guid OrderConnection = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid OtherConnection = Guid.Parse("10000000-0000-0000-0000-000000000002");
    private static readonly Guid UnrelatedConnection = Guid.Parse("10000000-0000-0000-0000-000000000003");
    private static readonly Guid Variant = Guid.Parse("20000000-0000-0000-0000-000000000001");
    private static readonly Guid OtherVariant = Guid.Parse("20000000-0000-0000-0000-000000000002");

    // K1: a stock change reaches every connection selling the variant, at the latest projection version.
    [Fact]
    public void StockChange_FansOutToEveryConnectionWithAnActiveOffer()
    {
        var targets = StockProjectionOutboxPolicy.FanOut(
            [new StockProjectionChange(Variant, 4, "order:a"), new StockProjectionChange(Variant, 5, "order:b")],
            [(OrderConnection, Variant), (OtherConnection, Variant), (UnrelatedConnection, OtherVariant), (OtherConnection, Variant)]);

        Assert.Equal(2, targets.Count);
        Assert.Equal([OrderConnection, OtherConnection], targets.Select(target => target.ConnectionId));
        Assert.All(targets, target => Assert.Equal("order:b", target.SourceEventId));
        Assert.Equal(StockProjectionOutboxPolicy.DedupKey(OtherConnection, Variant, 5), targets[1].DedupKey);
    }

    [Fact]
    public void StockChange_WithoutActiveOffers_QueuesNothing()
    {
        Assert.Empty(StockProjectionOutboxPolicy.FanOut([new StockProjectionChange(Variant, 2, "manual:1")], [(OtherConnection, OtherVariant)]));
    }

    // Owner, 16 Dec 2026: what the marketplace is sent goes ahead when it is less than before; 17 Dec 2026: a sale's decrease
    // ahead of any other. The movements of one save count together, whatever their order in the list: the stock before the
    // first against the stock after the last.
    [Theory]
    [InlineData(5, 4, false, StockSendTier.Decrease, JobPriorityPolicy.Writes)]
    [InlineData(5, 4, true, StockSendTier.Sale, JobPriorityPolicy.Realtime)]
    [InlineData(5, 6, false, StockSendTier.PriceOrIncrease, JobPriorityPolicy.Interactive)]
    [InlineData(5, 6, true, StockSendTier.PriceOrIncrease, JobPriorityPolicy.Interactive)]
    [InlineData(5, 5, true, StockSendTier.PriceOrIncrease, JobPriorityPolicy.Interactive)]
    [InlineData(0, 0, false, StockSendTier.PriceOrIncrease, JobPriorityPolicy.Interactive)]
    public void StockChange_GoesAheadOnlyWhenItLowersTheAvailableStock_ASalesFirst(int before, int after, bool sale, StockSendTier tier, int priority)
    {
        var target = Assert.Single(StockProjectionOutboxPolicy.FanOut([new StockProjectionChange(Variant, 2, "manual:1", before, after, sale)], [(OrderConnection, Variant)]));
        Assert.Equal((tier, priority), (target.Tier, JobPriorityPolicy.ForStockSend(target.Tier)));
        Assert.Equal(tier, JobPriorityPolicy.StockSendTierOf(priority));
    }

    [Theory]
    [InlineData(6, 5, StockSendTier.PriceOrIncrease)]
    [InlineData(6, 4, StockSendTier.Sale)]
    [InlineData(4, 6, StockSendTier.PriceOrIncrease)]
    public void StockChanges_OfOneSaveCountTogether(int between, int after, StockSendTier tier)
    {
        StockProjectionChange[] changes = [new(Variant, 3, "order:b", between, after, Sale: true), new(Variant, 2, "order:a", 5m, between, Sale: true), new(OtherVariant, 9, "order:c", 1m, 0m)];
        Assert.Equal(tier, Assert.Single(StockProjectionOutboxPolicy.FanOut(changes, [(OrderConnection, Variant)])).Tier);
    }

    // A lowering is a sale's when an order made any of the save's movements of the variant; each variant is judged alone.
    [Fact]
    public void StockChanges_OfOneSave_AreASalesDecreaseOnlyForTheVariantAnOrderMoved()
    {
        StockProjectionChange[] changes = [new(Variant, 2, "manual:a", 5m, 4m), new(Variant, 3, "order:b", 4m, 3m, Sale: true), new(OtherVariant, 9, "manual:c", 5m, 1m)];
        var targets = StockProjectionOutboxPolicy.FanOut(changes, [(OrderConnection, Variant), (OrderConnection, OtherVariant)]);
        Assert.Equal([(Variant, StockSendTier.Sale), (OtherVariant, StockSendTier.Decrease)], targets.Select(target => (target.VariantId, target.Tier)).OrderBy(x => x.VariantId));
    }

    // The three tiers keep their order and stay in the hot range of the "yazma" lane; an owner's send (-3) is no tier of its own.
    [Fact]
    public void TheTiers_AreOrderedAndStayInTheWritesLane()
    {
        var priorities = Enum.GetValues<StockSendTier>().Select(JobPriorityPolicy.ForStockSend).ToArray();
        Assert.Equal([JobPriorityPolicy.Realtime, JobPriorityPolicy.Writes, JobPriorityPolicy.Interactive], priorities);
        Assert.All(priorities, priority => Assert.Equal(MarketplaceHub.Infrastructure.Jobs.DispatcherLanes.Writes, MarketplaceHub.Infrastructure.Jobs.DispatcherLanes.LaneFor(MarketplaceJobTypes.PriceInventorySync, priority)));
        Assert.Equal(JobPriorityPolicy.Interactive, JobPriorityPolicy.For(MarketplaceJobTypes.PriceInventorySync, userInitiated: false));
        Assert.Equal(JobPriorityPolicy.Interactive, JobPriorityPolicy.For(MarketplaceJobTypes.StockProjectionDispatch, userInitiated: false));
        Assert.Equal(StockSendTier.PriceOrIncrease, JobPriorityPolicy.StockSendTierOf(JobPriorityPolicy.UserAction));
    }

    // A price edit's or an increase's dispatch or send that has waited PriceSendAging ranks as another decrease when leased;
    // nothing else does, and a younger one keeps its rank.
    [Theory]
    [InlineData(MarketplaceJobTypes.PriceInventorySync, JobPriorityPolicy.Interactive, 15, JobPriorityPolicy.Writes)]
    [InlineData(MarketplaceJobTypes.StockProjectionDispatch, JobPriorityPolicy.Interactive, 16, JobPriorityPolicy.Writes)]
    [InlineData(MarketplaceJobTypes.PriceInventorySync, JobPriorityPolicy.Interactive, 14, JobPriorityPolicy.Interactive)]
    [InlineData(MarketplaceJobTypes.PriceInventorySync, JobPriorityPolicy.Writes, 60, JobPriorityPolicy.Writes)]
    [InlineData(MarketplaceJobTypes.PriceInventorySync, JobPriorityPolicy.UserAction, 60, JobPriorityPolicy.UserAction)]
    [InlineData(MarketplaceJobTypes.ReturnAction, JobPriorityPolicy.Interactive, 60, JobPriorityPolicy.Interactive)]
    [InlineData(MarketplaceJobTypes.ProductUpdate, JobPriorityPolicy.Default, 60, JobPriorityPolicy.Default)]
    public void APriceSendThatWaitedTheAging_RanksAsAnotherDecrease(string jobType, int priority, int waitedMinutes, int rank)
    {
        var now = DateTimeOffset.UnixEpoch.AddDays(1);
        Assert.Equal(rank, JobPriorityPolicy.LeaseRank(jobType, priority, now.AddMinutes(-waitedMinutes), now));
    }

    // A product's content waits behind every price and stock send of its store and stays in the "yazma" lane.
    [Fact]
    public void AProductsContent_IsLeasedAfterThePriceSends_InTheWritesLane()
    {
        foreach (var type in new[] { MarketplaceJobTypes.ProductCreate, MarketplaceJobTypes.ProductUpdate })
        {
            var priority = JobPriorityPolicy.For(type, userInitiated: true);
            Assert.True(priority > JobPriorityPolicy.ForStockSend(StockSendTier.PriceOrIncrease), type);
            Assert.Equal(MarketplaceHub.Infrastructure.Jobs.DispatcherLanes.Writes, MarketplaceHub.Infrastructure.Jobs.DispatcherLanes.LaneFor(type, priority));
        }
    }

    // The one writer says what the available stock was and is; the units reserved count as well, and a stock already at zero
    // cannot go lower.
    [Fact]
    public void TheStockWriter_NamesTheAvailableStockOnEitherSideOfTheMovement()
    {
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=localhost;Database=unused").Options);
        InventoryItem Item(decimal onHand, decimal reserved) => new() { Id = Guid.CreateVersion7(), TenantId = OrderConnection, VariantId = Variant, LocationCode = "MAIN", OnHand = onHand, Reserved = reserved, Available = InventoryProjection.Available(onHand, reserved), ProjectionVersion = 1 };
        StockLedgerSource Source() => new("TEST", "TEST", "test", "test", $"test:{Guid.NewGuid():N}", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, "test");

        var sale = StockMovementWriter.Move(db, Item(5m, 0m), -2m, StockMovementRounding.OnHand, Source());
        Assert.Equal((5m, 3m), (sale.AvailableBefore, sale.AvailableAfter));
        var restock = StockMovementWriter.Move(db, Item(5m, 0m), 1m, StockMovementRounding.None, Source());
        Assert.Equal((5m, 6m), (restock.AvailableBefore, restock.AvailableAfter));
        var count = StockMovementWriter.SetOnHand(db, Item(5m, 0m), 2m, Source());
        Assert.Equal((5m, 2m), (count.AvailableBefore, count.AvailableAfter));
        // A caller that counts the reserved units again first (a manual adjustment): one more on hand, three newly reserved.
        var recounted = Item(5m, 0m);
        recounted.Reserved = 3m;
        var adjusted = StockMovementWriter.Move(db, recounted, 1m, StockMovementRounding.OnHandAndLedger, Source());
        Assert.Equal((5m, 3m), (adjusted.AvailableBefore, adjusted.AvailableAfter));
        var released = StockMovementWriter.ReleaseReserved(Item(5m, 2m), 2m, "release");
        Assert.Equal((3m, 5m), (released.AvailableBefore, released.AvailableAfter));
        var belowZero = StockMovementWriter.Move(db, Item(-1m, 0m), -1m, StockMovementRounding.OnHand, Source());
        Assert.Equal((0m, 0m), (belowZero.AvailableBefore, belowZero.AvailableAfter));
    }

    // K2: these outcomes finish the dispatch instead of blocking it (and stopping the reconcile scan).
    [Theory]
    [InlineData("NO_EXTERNAL_CHANGES", true)]
    [InlineData("LIVE_OFFER_REQUIRED", true)]
    [InlineData("CHANNEL_OFFER_INVALID", true)]
    [InlineData("HEPSIBURADA_LISTING_LINK_REQUIRED", false)]
    [InlineData("INVENTORY_REQUIRED", false)]
    public void StockDispatch_SettledBuildFailures(string code, bool settled)
    {
        Assert.Equal(settled, StockProjectionOutboxPolicy.IsSettledBuildFailure(code));
    }

    // K3: Trendyol's price request carries stock too, so an automatic send needs both policies.
    [Fact]
    public void AutomaticPriceInventorySend_RequiresPriceAndStockPolicies()
    {
        Assert.Equal([MarketplaceExternalWritePolicies.Price, MarketplaceExternalWritePolicies.Stock], PriceInventoryOutboxPolicy.RequiredWritePolicies(manual: false));
        Assert.Empty(PriceInventoryOutboxPolicy.RequiredWritePolicies(manual: true));
    }

    // K4: with the price policy off, a stock dispatch is held and reported instead of failing later.
    [Fact]
    public void StockDispatch_WithPricePolicyOff_IsHeldNotSent()
    {
        Assert.Equal(StockProjectionDispatchDecision.Skip, StockProjectionOutboxPolicy.Decide(stockWriteEnabled: false, priceWriteEnabled: true));
        Assert.Equal(StockProjectionDispatchDecision.HoldForPricePolicy, StockProjectionOutboxPolicy.Decide(stockWriteEnabled: true, priceWriteEnabled: false));
        Assert.Equal(StockProjectionDispatchDecision.Dispatch, StockProjectionOutboxPolicy.Decide(stockWriteEnabled: true, priceWriteEnabled: true));
    }

    // K5: an offer stored without VAT is sent grossed up with its own VAT rate.
    [Fact]
    public void VatExcludedOffer_IsGrossedUpWhenSent()
    {
        Assert.Equal(120.00m, ChannelOfferPricePolicy.Outbound(100m, 20m, "EXCLUDED", "HALF_EVEN"));
        Assert.Equal(100.00m, ChannelOfferPricePolicy.Outbound(100m, 20m, "INCLUDED", "HALF_EVEN"));
        Assert.Equal(110.00m, ChannelOfferPricePolicy.Outbound(100m, 10m, "excluded", null));

        var offer = Offer(listPrice: 150m, salePrice: 100m, vatInclusion: "EXCLUDED", vatRate: 20m);
        Assert.Equal(120.00m, PriceInventoryComposer.OutboundSalePrice(offer));
        Assert.Equal(180.00m, PriceInventoryComposer.OutboundListPrice(offer));
    }

    [Theory]
    [InlineData("HALF_EVEN", 10.12)]
    [InlineData("HALF_UP", 10.13)]
    [InlineData("DOWN", 10.12)]
    [InlineData("CEILING", 10.13)]
    public void OutboundPrice_UsesTheOfferRoundingMode(string roundingMode, double expected)
    {
        Assert.Equal((decimal)expected, ChannelOfferPricePolicy.Outbound(10.125m, 0m, "INCLUDED", roundingMode));
    }

    [Fact]
    public void OfferPricingModes_AreValidated()
    {
        Assert.True(ChannelOfferPricePolicy.IsKnownVatInclusion("EXCLUDED"));
        Assert.False(ChannelOfferPricePolicy.IsKnownVatInclusion("NET"));
        Assert.True(ChannelOfferPricePolicy.IsKnownRoundingMode("half_up"));
        Assert.False(ChannelOfferPricePolicy.IsKnownRoundingMode("BANKERS"));
    }

    // K6: the order shortfall stays reserved whatever the connection's (never applied) reservation
    // policy says; releasing it would raise available stock and oversell on the other marketplaces.
    [Fact]
    public void OrderShortfall_IsReservedEvenWhenThePolicyIsDisabledOrMissing()
    {
        var disabled = new ConnectionInventoryPolicy
        {
            AuthorityMode = InventoryAuthorityPolicy.Central,
            ReservationMode = "DISABLED",
            ReserveOnStatuses = "",
            ReleaseOnStatuses = ""
        };
        Assert.False(OrderInventoryReservationPolicy.IsReservationEnabled(disabled, "Created"));
        Assert.False(OrderInventoryReservationPolicy.IsReservationEnabled(null, "Created"));

        Assert.Equal(2m, OrderInventoryReservationPolicy.ReservedQuantity(2m));
        Assert.Equal(0m, OrderInventoryReservationPolicy.ReservedQuantity(0m));
        Assert.Equal(0m, OrderInventoryReservationPolicy.ReservedQuantity(-1m));
        var at = DateTimeOffset.Parse("2026-10-20T10:00:00Z");
        Assert.Equal(at.AddDays(14), OrderInventoryReservationPolicy.ExpiresAt(at));
    }

    // K7: outbound prices have two decimals and the sent-price marker is taken over them; a price that
    // already had two decimals keeps the marker it had, so no offer is resent because of the change.
    [Fact]
    public void OutboundPrice_HasTwoDecimalsAndKeepsTheExistingMarkerForTwoDecimalPrices()
    {
        var fourDecimals = Offer(listPrice: 120.4567m, salePrice: 99.9951m);
        Assert.Equal(100.00m, PriceInventoryComposer.OutboundSalePrice(fourDecimals));
        Assert.Equal(120.46m, PriceInventoryComposer.OutboundListPrice(fourDecimals));
        Assert.Equal(PriceInventoryComposer.StandardPriceHash(120.46m, 100.00m, 3), PriceInventoryComposer.StandardPriceHash(fourDecimals));

        var twoDecimals = Offer(listPrice: 120.5000m, salePrice: 100.0000m);
        Assert.Equal(PriceInventoryComposer.StandardPriceHash(120.5m, 100m, 3), PriceInventoryComposer.StandardPriceHash(twoDecimals));
    }

    // K8: a value mapping outside the current snapshot is not a fallback any more.
    [Fact]
    public void ValueMapping_OutsideTheCurrentSnapshot_IsNotSent()
    {
        Assert.Null(ProductPublicationComposer.ChooseUsableExternalValue([]));
        Assert.Equal(1393L, ProductPublicationComposer.ChooseUsableExternalValue([
            new AttributeValueMapping { Id = Guid.Parse("01990000-0000-7000-8000-000000000001"), ExternalId = "1393", Status = "VERIFIED", VerifiedAt = DateTimeOffset.Parse("2026-10-01T10:00:00Z") }]));
    }

    // K9: a marketplace price stored on an offer kept without VAT grosses up to the same price, so the
    // marker written at import matches what the next send computes and the price is not pushed back.
    [Theory]
    [InlineData("HALF_EVEN")]
    [InlineData("DOWN")]
    [InlineData("CEILING")]
    public void ImportedGrossPrice_RoundTripsThroughAVatExcludedOffer(string roundingMode)
    {
        var sale = ChannelOfferPricePolicy.StoredFromGross(119.99m, 20m, "EXCLUDED", roundingMode);
        var list = ChannelOfferPricePolicy.StoredFromGross(149.90m, 20m, "EXCLUDED", roundingMode);
        var offer = Offer(listPrice: list, salePrice: sale, vatInclusion: "EXCLUDED", vatRate: 20m, roundingMode: roundingMode);

        Assert.Equal(119.99m, PriceInventoryComposer.OutboundSalePrice(offer));
        Assert.Equal(149.90m, PriceInventoryComposer.OutboundListPrice(offer));
        Assert.Equal(PriceInventoryComposer.StandardPriceHash(149.90m, 119.99m, offer.PriceVersion), PriceInventoryComposer.StandardPriceHash(offer));
        Assert.Equal(119.99m, ChannelOfferPricePolicy.StoredFromGross(119.99m, 20m, "INCLUDED", roundingMode));
    }

    private static ChannelOffer Offer(decimal listPrice, decimal salePrice, string vatInclusion = "INCLUDED", decimal vatRate = 20m, string roundingMode = "HALF_EVEN") => new()
    {
        Id = Guid.Parse("30000000-0000-0000-0000-000000000001"),
        ConnectionId = OrderConnection,
        VariantId = Variant,
        ListPrice = listPrice,
        SalePrice = salePrice,
        Currency = "TRY",
        VatRate = vatRate,
        VatInclusion = vatInclusion,
        RoundingMode = roundingMode,
        Status = "ACTIVE",
        PriceVersion = 3
    };
}
