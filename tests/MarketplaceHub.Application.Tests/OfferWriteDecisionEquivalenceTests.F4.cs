using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Offer write model F4, review of 20 Dec 2026: a lane in doubt goes even where the marks say "sent" (within the retry bound),
// the SUBMIT rebuild replays the decision the job was queued with, and the hourly round's K3 counts a send on its way only while
// its job runs.
public sealed partial class OfferWriteDecisionEquivalenceTests
{
    // HB: a stock send ended UNKNOWN, the marks are current (legacy skips the line). In doubt and within the bound, the line goes;
    // out of the bound (not in the set), it waits for the nightly read; Trendyol goes on to its fields the same way.
    [Theory]
    [MemberData(nameof(LinePlatforms))]
    public void A_line_in_doubt_goes_even_with_its_marks_current_within_the_retry_bound(string platform)
    {
        var c = new Case(Mark.Current, Mark.Current, Sent.Equal, Sent.Equal, Code, true, 5m, ModelState.Unknown, Code);
        var offer = Offer(c);
        offer.LastPriceHash = LinePriceHash(platform, offer);
        var row = Row(c, offer, Desired(c))!;
        Assert.True(OfferWriteModelDecider.InDoubt(row));
        var rows = new Dictionary<Guid, OfferWriteState> { [offer.Id] = row };
        var within = OfferWriteModelDecider.ForTest(rows, new HashSet<string>(), uncertainOffers: new HashSet<Guid> { offer.Id });
        Assert.True(within.LineDue(offer, Code, Desired(c), legacyDue: false), platform);
        Assert.True(within.LineDue(offer, Code, Desired(c), legacyDue: false, fieldLevel: true), platform);
        Assert.False(within.LineDue(offer, Code, Desired(c), legacyDue: false, forced: true), platform);
        var spent = OfferWriteModelDecider.ForTest(rows, new HashSet<string>());
        Assert.False(spent.LineDue(offer, Code, Desired(c), legacyDue: false), platform);
        Assert.False(spent.LineDue(offer, Code, Desired(c), legacyDue: false, fieldLevel: true), platform);
        // A confirmed lane is not in doubt: nothing is asked of it while its marks are current.
        Assert.False(OfferWriteModelDecider.InDoubt(Row(c with { Model = ModelState.ConfirmedByModel }, offer, Desired(c))!));
    }

    // The decision differs from legacy (a price left out for an accepted reason): it is handed to the composer, and a replay of it
    // gives the same fields and holds the offer back again; an offer with no recorded choice is legacy's in the replay.
    [Fact]
    public void A_choice_that_differs_from_legacy_is_recorded_and_replayed_the_same()
    {
        var c = new Case(Mark.Current, Mark.Null, Sent.Equal, Sent.Equal, Code, true, 5m, ModelState.ConfirmedByModel, Code);
        var offer = Offer(c);
        var row = Row(c, offer, Desired(c))!;
        var composer = new PriceInventoryComposer(null!);
        var decider = OfferWriteModelDecider.ForTest(new Dictionary<Guid, OfferWriteState> { [offer.Id] = row }, Both, composer: composer);
        var fields = decider.TrendyolFields(offer, Code, Desired(c), CurrentPriceHash, ProjectionVersion);
        Assert.Equal(new PriceInventorySendPolicy.SentFields(false, false), fields);
        Assert.True(decider.HoldsBack(offer.Id));
        var recorded = Assert.Single(composer.modelChoices.Values);
        Assert.Equal(new OfferModelChoice(offer.Id, false, false, false, true), recorded);

        var replay = OfferWriteModelDecider.Replay(composer.modelChoices);
        Assert.True(replay.LineDue(offer, Code, Desired(c), legacyDue: false, fieldLevel: true));
        Assert.Equal(fields, replay.TrendyolFields(offer, Code, Desired(c), CurrentPriceHash, ProjectionVersion));
        Assert.True(replay.HoldsBack(offer.Id));
        var other = Offer(c);
        other.Id = Guid.NewGuid();
        var desired = Desired(c);
        Assert.Equal(PriceInventorySendPolicy.TrendyolFields(other, Code, desired.Quantity, desired.SalePrice, desired.ListPrice, CurrentPriceHash, ProjectionVersion),
            replay.TrendyolFields(other, Code, Desired(c), CurrentPriceHash, ProjectionVersion));
        Assert.True(replay.LineDue(other, Code, Desired(c), legacyDue: true));
        Assert.False(replay.HoldsBack(other.Id));
    }

    // ARC-001 exit review (20 Dec 2026): a price is left out as VALUE_ALREADY_CONFIRMED only while both records of the confirmed
    // price agree. A send of the model's own confirmed 120/150 at the code; then "Fiyat ve Stokları Güncelle" read 99/140 on the
    // marketplace (changed there by hand or by a campaign) and wrote it into LastSent* at that code without telling the model
    // (CatalogImportService.UpsertCatalogOfferAndInventory). The owner sets the panel price back to 120 (a new price version):
    // legacy sends it (99 is not 120), the model holds it confirmed and, before this guard, left it out while the marketplace
    // showed 99. A confirmation the other record contradicts is not known, so the price goes; the stock lane keeps its own answer.
    [Fact]
    public void A_price_whose_two_records_disagree_is_never_left_out_as_already_confirmed()
    {
        var c = new Case(Mark.Current, Mark.Stale, Sent.Equal, Sent.Equal, Code, true, 5m, ModelState.ConfirmedByModel, Code);
        (ChannelOffer Offer, Dictionary<Guid, OfferWriteState> Rows) Seeded(OfferDesired desired, decimal sale, decimal list)
        {
            var offer = Offer(c);
            var row = Row(c, offer, desired)!;
            Assert.Equal((120m, 150m, OfferConfirmedStates.Confirmed), (row.PriceConfirmedSale!.Value, row.PriceConfirmedList!.Value, row.PriceConfirmedState));
            (offer.LastSentSalePrice, offer.LastSentListPrice) = (sale, list);
            return (offer, new Dictionary<Guid, OfferWriteState> { [offer.Id] = row });
        }
        PriceInventorySendPolicy.SentFields Fields(ChannelOffer offer, Dictionary<Guid, OfferWriteState> rows, out bool heldBack)
        {
            var decider = OfferWriteModelDecider.ForTest(rows, Both);
            var fields = decider.TrendyolFields(offer, Code, Desired(c), CurrentPriceHash, ProjectionVersion);
            heldBack = decider.HoldsBack(offer.Id);
            return fields;
        }

        // The import's 99/140, or its list price alone: the price goes, nothing is held back.
        foreach (var (sale, list) in new[] { (99m, 140m), (120m, 140m) })
        {
            var (offer, rows) = Seeded(Desired(c), sale, list);
            Assert.True(PriceInventorySendPolicy.TrendyolFields(offer, Code, 5m, 120m, 150m, CurrentPriceHash, ProjectionVersion).Price);
            Assert.Equal((new PriceInventorySendPolicy.SentFields(false, true), false), (Fields(offer, rows, out var heldBack), heldBack));
        }
        // Both records agree and the mark was cleared (legacy sends): the confirmed price is left out, the owner's rule as before.
        var (agreed, agreedRows) = Seeded(Desired(c), 120m, 150m);
        agreed.LastPriceHash = null;
        Assert.Equal((new PriceInventorySendPolicy.SentFields(false, false), true), (Fields(agreed, agreedRows, out var agreedHeld), agreedHeld));

        // A line build whose stock lane cannot send (a Hepsiburada depot listing) is decided by its price lane alone: it goes too.
        var depot = Desired(c) with { StockMode = OfferLaneModes.NotApplicableDepot };
        var (line, lineRows) = Seeded(depot, 99m, 140m);
        Assert.True(OfferWriteModelDecider.ForTest(lineRows, Both).LineDue(line, Code, depot, legacyDue: true));
        var (lineAgreed, lineAgreedRows) = Seeded(depot, 120m, 150m);
        Assert.False(OfferWriteModelDecider.ForTest(lineAgreedRows, Both).LineDue(lineAgreed, Code, depot, legacyDue: true));
    }

    // K3 (review of 20 Dec 2026): a send on its way counts as a send now only while its job is queued, running or retrying; a
    // record left by a job that is over falls back to the last confirmation; an offer without a model row keeps LastSentAt.
    [Fact]
    public void The_hourly_round_counts_a_send_on_its_way_only_while_its_job_runs()
    {
        var c = new Case(Mark.Current, Mark.Current, Sent.Equal, Sent.Equal, Code, true, 5m, ModelState.InFlightCarriesValue, Code);
        var offer = Offer(c);
        var row = Row(c, offer, Desired(c))!;
        row.StockConfirmedAt = T0.AddHours(-2);
        row.PriceConfirmedAt = T0.AddHours(-3);
        var now = T0.AddMinutes(5);
        Assert.Equal(now, FullStockReconcileHourly.LastSendAt(row, T0, new HashSet<Guid> { row.StockInFlightJobId!.Value }, now));
        Assert.Equal(T0.AddHours(-2), FullStockReconcileHourly.LastSendAt(row, T0, new HashSet<Guid>(), now));
        Assert.Equal(T0.AddHours(-1), FullStockReconcileHourly.LastSendAt(null, T0.AddHours(-1), new HashSet<Guid>(), now));
    }
}
