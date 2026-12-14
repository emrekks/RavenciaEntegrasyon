using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Pazarama;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// F2 slices 2 and 3 over the same input table: the acceptance switch (only a lane legacy sends and the model holds idle for an
// accepted, acceptable reason is left out; never barred, never without a model row, never a send legacy would not make) and the
// line decision of the five line platforms against their REAL legacy rule (the build's mark check with each platform's own price
// hash: StandardPriceHash, N11PriceHash, Pazarama's PriceHash, PttAvmPriceHash).
public sealed partial class OfferWriteDecisionEquivalenceTests
{
    private static readonly IReadOnlySet<string> Both = new HashSet<string>(StringComparer.Ordinal) { OfferWriteDecision.InFlightCarriesValue, OfferWriteDecision.ValueAlreadyConfirmed };

    private static OfferWriteDecision.Fields LegacyFields(Case c, ChannelOffer offer, OfferDesired desired)
    {
        var call = PriceInventorySendPolicy.TrendyolFields(offer, c.Code, desired.Quantity, desired.SalePrice, desired.ListPrice, CurrentPriceHash, ProjectionVersion);
        return new(call.Quantity, call.Price && desired.PriceKnown);
    }

    [Fact]
    public void An_accepted_reason_only_leaves_out_a_lane_legacy_sends_and_the_model_holds_idle_for_that_reason()
    {
        var accepted = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var c in Cases())
        {
            var offer = Offer(c);
            var desired = Desired(c);
            var legacy = LegacyFields(c, offer, desired);
            var row = Row(c, offer, desired);
            var choice = OfferWriteModelDecider.Decide(row, c.Model == ModelState.Unreadable, offer, c.Code, desired, legacy, Both);
            var barred = OfferWriteModelDecider.Decide(row, c.Model == ModelState.Unreadable, offer, c.Code, desired, legacy, Both, barred: true);
            if (string.IsNullOrWhiteSpace(c.Code)) { Assert.Equal(default, choice.Fields); continue; }
            // Never a send legacy would not make; barred or without a row: the plain decision (legacy where it parts).
            Assert.True((!choice.Fields.Stock || legacy.Stock) && (!choice.Fields.Price || legacy.Price), $"{c}: used {choice.Fields}, legacy {legacy}");
            Assert.Equal(legacy, barred.Fields);
            if (row is null) Assert.Equal(legacy, choice.Fields);
            Assert.Equal(new OfferWriteDecision.Fields(legacy.Stock && !choice.Fields.Stock, legacy.Price && !choice.Fields.Price), choice.Skipped);
            if (choice.Skipped == default) continue;
            var (stock, price) = OfferWriteModelDecider.Lanes(row!, offer, c.Code, desired);
            foreach (var (skipped, laneName, lane) in new[] { (choice.Skipped.Stock, OfferWriteDecision.StockLane, stock), (choice.Skipped.Price, OfferWriteDecision.PriceLane, price) })
            {
                if (!skipped) continue;
                Assert.False(OfferWriteStateMachine.NeedsSend(lane, c.Code), c.ToString());
                var reason = OfferWriteDecision.LaneReason(lane, c.Code);
                // The stock lane only for a value on its way (M2: a confirmed stock is our last send, not the marketplace's value).
                Assert.True(OfferWriteDecision.AcceptableFor(laneName, reason), $"{c}: {laneName} accepted for {reason}");
                accepted[$"{laneName}:{reason}"] = accepted.GetValueOrDefault($"{laneName}:{reason}") + 1;
            }
            // All the parting accepted: the model's answer, named ACCEPTED; another lane still parted: that lane's cause.
            if (choice.FromModel) Assert.StartsWith(OfferWriteDecision.AcceptedPrefix, choice.Cause, StringComparison.Ordinal);
            else Assert.DoesNotContain(OfferWriteDecision.AcceptedPrefix, choice.Cause, StringComparison.Ordinal);
        }
        // The table reaches the stock lane in flight and the price lane both ways; a confirmed stock is never accepted, nor a LEGACY
        // (seeded) value equal to the desired one.
        Assert.True(accepted.GetValueOrDefault("STOCK:IN_FLIGHT_CARRIES_VALUE") > 0 && accepted.GetValueOrDefault("PRICE:VALUE_ALREADY_CONFIRMED") > 0 && accepted.GetValueOrDefault("PRICE:IN_FLIGHT_CARRIES_VALUE") > 0, string.Join(", ", accepted));
        Assert.False(accepted.ContainsKey("STOCK:VALUE_ALREADY_CONFIRMED"));
    }

    [Theory]
    [InlineData("", 0, 0)]
    [InlineData("IN_FLIGHT_CARRIES_VALUE", 1, 0)]
    [InlineData("value_already_confirmed, IN_FLIGHT_CARRIES_VALUE", 2, 0)]
    [InlineData("VALUE_EQUALS_LEGACY;REFUSED UNTRUSTED_AMBIGUOUS,VALUE_ALREADY_CONFIRMED", 1, 3)]
    public void Only_the_two_acceptable_reasons_can_be_accepted(string value, int accepted, int ignored)
    {
        var parsed = OfferWriteDecision.ParseAccepted(value);
        Assert.Equal((accepted, ignored), (parsed.Accepted.Count, parsed.Ignored.Count));
        Assert.All(parsed.Accepted, reason => Assert.Contains(reason, OfferWriteDecision.AcceptableReasons));
    }

    public static TheoryData<string> LinePlatforms => new() { "HEPSIBURADA", "SHOPIFY", "N11", "PAZARAMA", "PTTAVM" };

    // The build's own price mark per platform (the real hash function its mark check compares with).
    private static string LinePriceHash(string platform, ChannelOffer offer) => platform switch
    {
        "N11" => PriceInventoryComposer.N11PriceHash(offer),
        "PTTAVM" => PriceInventoryComposer.PttAvmPriceHash(offer),
        "PAZARAMA" => PazaramaPriceInventoryRules.PriceHash(PriceInventoryComposer.PazaramaPrices(offer).ListPrice, PriceInventoryComposer.PazaramaPrices(offer).SalePrice, offer.PriceVersion),
        _ => PriceInventoryComposer.StandardPriceHash(offer)
    };

    [Theory]
    [MemberData(nameof(LinePlatforms))]
    public void A_line_platform_sends_exactly_the_legacy_lines_and_the_models_answer_where_legacy_is_consistent(string platform)
    {
        var byModel = 0;
        foreach (var c in Cases())
        {
            var offer = Offer(c);
            // The marks as the build reads them: a current price mark is the platform's own hash of the offer.
            if (c.PriceMark == Mark.Current) offer.LastPriceHash = LinePriceHash(platform, offer);
            var legacyDue = !(offer.LastPriceHash == LinePriceHash(platform, offer) && offer.LastStockProjectionVersion == ProjectionVersion);
            var desired = Desired(c);
            var row = Row(c, offer, desired);
            var choice = OfferWriteModelDecider.DecideLine(row, c.Model == ModelState.Unreadable, offer, c.Code, desired, legacyDue);
            if (string.IsNullOrWhiteSpace(c.Code)) { Assert.Equal(default, choice.Fields); continue; }
            Assert.True(choice.Fields.Stock == legacyDue, $"{platform} {c}: used {choice.Fields.Stock}, legacy {legacyDue}");
            if (choice.FromModel) { byModel++; continue; }
            // A due line on a consistent record whose model is synced goes by the model (a price not in force aside: the line still
            // goes for its stock mark there, the model has no price lane to send).
            if (legacyDue && c.Model is ModelState.Synced or ModelState.ConfirmedByModel && Consistent(c) && c.PriceKnown)
                Assert.Fail($"{platform} {c}: consistent and synced, yet {choice.Cause}");
            // With both reasons accepted a line goes no more only where the model holds both lanes idle for them.
            var acceptedChoice = OfferWriteModelDecider.DecideLine(row, c.Model == ModelState.Unreadable, offer, c.Code, desired, legacyDue, Both);
            Assert.True(!acceptedChoice.Fields.Stock || legacyDue, c.ToString());
            if (acceptedChoice.Fields.Stock != legacyDue) Assert.StartsWith(OfferWriteDecision.AcceptedPrefix, acceptedChoice.Cause, StringComparison.Ordinal);
            Assert.Equal(legacyDue, OfferWriteModelDecider.DecideLine(row, false, offer, c.Code, desired, legacyDue, Both, barred: true).Fields.Stock);
        }
        Assert.True(byModel > 1_000, $"{platform}: {byModel} decided by the model");
    }

    // Slice 2's measured counterparts. A repeat of the same values: the model absorbs a line only when every field it carries is
    // in flight with that value or confirmed at it.
    [Fact]
    public void The_repeat_rule_counterpart_absorbs_only_values_in_flight_or_confirmed()
    {
        var c = new Case(Mark.Current, Mark.Current, Sent.Equal, Sent.Equal, Code, true, 5m, ModelState.ConfirmedByModel, Code);
        var offer = Offer(c);
        var row = Row(c, offer, Desired(c))!;
        PriceInventoryPushLine Line(decimal quantity, bool priceOmitted = false) => new(offer.VariantId, offer.Id, Code, quantity, 150m, 120m, "TRY", ProjectionVersion, 1, CurrentPriceHash, PriceOmitted: priceOmitted);
        Assert.Equal("STOCK:VALUE_ALREADY_CONFIRMED,PRICE:VALUE_ALREADY_CONFIRMED", OfferWriteShadow.LineDue(Line(5m), row));
        Assert.Null(OfferWriteShadow.LineDue(Line(6m), row));
        Assert.Equal("STOCK:VALUE_ALREADY_CONFIRMED", OfferWriteShadow.LineDue(Line(5m, priceOmitted: true), row));
        Assert.Equal(OfferWriteDecision.NoModelRow, OfferWriteShadow.LineDue(Line(5m), null));
        var unknown = Row(c with { Model = ModelState.Unknown }, offer, Desired(c))!;
        Assert.Null(OfferWriteShadow.LineDue(Line(5m), unknown));
        var inFlight = Row(c with { Model = ModelState.InFlightCarriesValue }, offer, Desired(c))!;
        Assert.Contains("IN_FLIGHT_CARRIES_VALUE", OfferWriteShadow.LineDue(Line(5m), inFlight), StringComparison.Ordinal);
    }

    // The reconcile's difference: a read value other than the desired one is due unless that value is in flight; an unread variant
    // is due as its lanes are.
    [Fact]
    public void The_reconcile_counterpart_sends_a_read_difference_unless_the_value_is_in_flight()
    {
        var c = new Case(Mark.Current, Mark.Current, Sent.Equal, Sent.Equal, Code, true, 5m, ModelState.ConfirmedByModel, Code);
        var offer = Offer(c);
        var synced = Row(c, offer, Desired(c))!;
        NightlyReadRow Read(decimal stock, string outcome = MarketplaceComparisonOutcomes.Different) => new(offer.VariantId, outcome,
            [new(MarketplaceComparisonFields.Stock, outcome, 5m, stock, null), new(MarketplaceComparisonFields.SalePrice, MarketplaceComparisonOutcomes.Same, 120m, 120m, null)], null);
        Assert.Equal((true, "STOCK_READ_DIFFERS"), OfferWriteShadow.ReconcileDue(Read(4m), synced));
        Assert.Equal((false, "READ_EQUALS_DESIRED"), OfferWriteShadow.ReconcileDue(Read(5m, MarketplaceComparisonOutcomes.Same), synced));
        Assert.Equal((false, "UNREAD_LANE_CONFIRMED"), OfferWriteShadow.ReconcileDue(null, synced));
        Assert.Equal((true, "UNREAD_LANE_DUE"), OfferWriteShadow.ReconcileDue(null, Row(c with { Model = ModelState.Ambiguous }, offer, Desired(c))));
        Assert.Equal((false, OfferWriteDecision.InFlightCarriesValue), OfferWriteShadow.ReconcileDue(Read(4m), Row(c with { Model = ModelState.InFlightCarriesValue }, offer, Desired(c))));
        Assert.Equal((true, OfferWriteDecision.NoModelRow), OfferWriteShadow.ReconcileDue(Read(4m), null));
    }

    // The MODEL_RECONCILE fingerprint takes the values the read saw the way ReconcileDue does: an unreadable cell is no value,
    // so a stale number it carries does not make a second row for the same standing difference.
    [Fact]
    public void The_reconcile_fingerprint_ignores_unreadable_cells_as_the_decision_does()
    {
        var variant = Guid.CreateVersion7();
        NightlyReadRow Read(string stockOutcome, decimal? stock) => new(variant, MarketplaceComparisonOutcomes.Different,
            [new(MarketplaceComparisonFields.Stock, stockOutcome, 5m, stock, null), new(MarketplaceComparisonFields.SalePrice, MarketplaceComparisonOutcomes.Same, 120m, 120m, null)], null);
        Assert.Equal("4/120", OfferWriteShadow.SeenValues(Read(MarketplaceComparisonOutcomes.Different, 4m)));
        Assert.Equal("-/120", OfferWriteShadow.SeenValues(Read(MarketplaceComparisonOutcomes.Unreadable, 4m)));
        Assert.Equal(OfferWriteShadow.SeenValues(Read(MarketplaceComparisonOutcomes.Unreadable, 4m)), OfferWriteShadow.SeenValues(Read(MarketplaceComparisonOutcomes.Unreadable, 7m)));
        Assert.Equal("-", OfferWriteShadow.SeenValues(null));
    }

    // Review of 14 Dec 2026 (M2), the scenario itself on a line platform: 4 sent and confirmed; the marketplace puts a unit back
    // on its own (5 there, never seen by CONFIRMED); the panel goes 5, then the owner takes one: desired 4 = confirmed 4. The
    // build's mark is due, so legacy sends 4; with every reason accepted the line still goes. The same for Trendyol's stock field.
    [Theory]
    [MemberData(nameof(LinePlatforms))]
    public void A_confirmed_stock_never_skips_a_send_even_with_every_reason_accepted(string platform)
    {
        var c = new Case(Mark.Stale, Mark.Current, Sent.Equal, Sent.Equal, Code, true, 4m, ModelState.ConfirmedByModel, Code);
        var offer = Offer(c);
        offer.LastPriceHash = LinePriceHash(platform, offer);
        var row = Row(c, offer, Desired(c))!;
        Assert.Equal(OfferConfirmedStates.Confirmed, OfferWriteShadow.StockLane(row).Confirmed.State);
        var line = OfferWriteModelDecider.DecideLine(row, false, offer, Code, Desired(c), legacyDue: true, Both);
        Assert.True(line.Fields.Stock, $"{platform}: {line.Cause}");
        var trendyol = OfferWriteModelDecider.Decide(row, false, offer, Code, Desired(c), new(true, false), Both);
        Assert.Equal(new OfferWriteDecision.Fields(true, false), trendyol.Fields);
    }

    // A send in flight whose job is over (dead, cancelled, done) is not on its way: the lane is due again (UNKNOWN), never accepted.
    [Fact]
    public void A_send_in_flight_on_an_ended_job_never_stands_for_the_value()
    {
        var c = new Case(Mark.Stale, Mark.Current, Sent.Different, Sent.Equal, Code, true, 5m, ModelState.InFlightCarriesValue, Code);
        var offer = Offer(c);
        var row = Row(c, offer, Desired(c))!;
        var running = OfferWriteModelDecider.Decide(row, false, offer, Code, Desired(c), new(true, false), Both, activeInFlightJobs: new HashSet<Guid> { row.StockInFlightJobId!.Value });
        Assert.Equal(new OfferWriteDecision.Fields(false, false), running.Fields);
        var ended = OfferWriteModelDecider.Decide(row, false, offer, Code, Desired(c), new(true, false), Both, activeInFlightJobs: new HashSet<Guid>());
        Assert.Equal(new OfferWriteDecision.Fields(true, false), ended.Fields);
        Assert.Equal(OfferConfirmedStates.Unknown, OfferWriteModelDecider.Lanes(row, offer, Code, Desired(c), new HashSet<Guid>()).Stock.Confirmed.State);
    }

    // Review of 14 Dec 2026 (M1): a resend (the reconcile's correction) is never decided nor accepted, whatever the switch names. The
    // standard and n11 builds and Trendyol's fields skip the decision for a forced line themselves (!force); Pazarama and PTT AVM
    // pass forced to this one rule.
    [Theory]
    [MemberData(nameof(LinePlatforms))]
    public void A_forced_resend_is_sent_with_every_reason_accepted(string platform)
    {
        var c = new Case(Mark.Stale, Mark.Current, Sent.Equal, Sent.Equal, Code, true, 5m, ModelState.InFlightCarriesValue, Code);
        var offer = Offer(c);
        offer.LastPriceHash = LinePriceHash(platform, offer);
        var row = Row(c, offer, Desired(c))!;
        var decider = OfferWriteModelDecider.ForTest(new Dictionary<Guid, OfferWriteState> { [offer.Id] = row }, Both, new HashSet<Guid> { row.StockInFlightJobId!.Value });
        Assert.False(decider.LineDue(offer, Code, Desired(c), legacyDue: true), $"{platform}: the plain decision accepts here");
        Assert.True(decider.LineDue(offer, Code, Desired(c), legacyDue: true, forced: true), platform);
    }
}
