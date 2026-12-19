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
