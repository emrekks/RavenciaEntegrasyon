using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Offer write model, phases F2-F4: the Trendyol send decision taken from the model. Proof over the whole input table (every
// combination below, 32,076 cases), with no reason accepted: a lane goes when the model holds it due (F4, owner 20 Dec 2026: a
// confirmation not known is not a confirmation) or legacy sends it, so nothing legacy would send is skipped; save the documented
// no-code rule; where the legacy record is consistent (its marks agree with LastSent*) and the model holds what the mirror keeps,
// the answer IS the model's; and every parting names one documented cause.
public sealed partial class OfferWriteDecisionEquivalenceTests
{
    private const string Code = "8690000000001";
    private const string CurrentPriceHash = "price-now";
    private const long ProjectionVersion = 7;
    private static readonly DateTimeOffset T0 = new(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);

    public enum Mark { Current, Stale, Null }
    public enum Sent { Equal, Different, None }
    public enum ModelState { Synced, InFlightCarriesValue, InFlightOtherValue, Ambiguous, Unknown, RefusedPrice, Baselined, NoRow, Unreadable, StoredFirstPriceHold, ConfirmedByModel }

    private sealed record Case(Mark StockMark, Mark PriceMark, Sent Quantity, Sent Price, string? LastCode, bool PriceKnown, decimal Desired, ModelState Model, string Code)
    {
        public override string ToString() => $"stockMark={StockMark} priceMark={PriceMark} qty={Quantity} price={Price} lastCode={LastCode ?? "null"} known={PriceKnown} desired={Desired} model={Model} code='{Code}'";
    }

    private static IEnumerable<Case> Cases()
    {
        foreach (var stockMark in Enum.GetValues<Mark>())
            foreach (var priceMark in Enum.GetValues<Mark>())
                foreach (var quantity in Enum.GetValues<Sent>())
                    foreach (var price in Enum.GetValues<Sent>())
                        foreach (var lastCode in new string?[] { Code, "OTHER-CODE", null })
                            foreach (var known in new[] { true, false })
                                // 5: an ordinary stock; 0: sold out (a zero is a value like any other, never "nothing").
                                foreach (var desired in new[] { 5m, 0m })
                                    foreach (var model in Enum.GetValues<ModelState>())
                                        foreach (var code in new[] { Code, "", " " })
                                            yield return new(stockMark, priceMark, quantity, price, lastCode, known, desired, model, code);
    }

    // Desired values: the one source (OfferDesiredValues) gives both answers the same values; a panel price in force (Özel Fiyat or
    // the variant's panel price) is a known price, no price in force is PriceKnown false.
    private static OfferDesired Desired(Case c) => new(OfferLaneModes.Send, c.Desired, 150m, 120m, c.PriceKnown, null, "s", "p");

    private static ChannelOffer Offer(Case c) => new()
    {
        Id = Guid.Parse("0193b1d2-0000-7000-8000-000000000001"),
        VariantId = Guid.Parse("0193b1d2-0000-7000-8000-000000000002"),
        Currency = "TRY",
        VatInclusion = "INCLUDED",
        RoundingMode = "HALF_EVEN",
        Status = "ACTIVE",
        LastStockProjectionVersion = c.StockMark switch { Mark.Current => ProjectionVersion, Mark.Stale => ProjectionVersion - 1, _ => null },
        LastPriceHash = c.PriceMark switch { Mark.Current => CurrentPriceHash, Mark.Stale => "price-before", _ => null },
        LastSentCode = c.LastCode,
        LastSentQuantity = c.Quantity switch { Sent.Equal => c.Desired, Sent.Different => c.Desired + 3, _ => null },
        LastSentSalePrice = c.Price switch { Sent.Equal => 120m, Sent.Different => 99m, _ => null },
        LastSentListPrice = c.Price switch { Sent.Equal => 150m, Sent.Different => 140m, _ => null },
        LastSentAt = c.LastCode is null && c.Quantity == Sent.None && c.Price == Sent.None ? null : T0.AddHours(-1)
    };

    // The model row the mirror keeps for this legacy record (seeded from LastSent* as LEGACY), then the model-only states.
    private static OfferWriteState? Row(Case c, ChannelOffer offer, OfferDesired desired)
    {
        if (c.Model is ModelState.NoRow or ModelState.Unreadable) return null;
        var row = OfferWriteShadow.NewRow(Guid.Empty, Guid.Empty, "TRENDYOL", offer.Id, offer.VariantId, T0);
        _ = OfferWriteShadow.SeedLegacy(row, desired, c.StockMark == Mark.Current, c.PriceMark == Mark.Current, offer.LastSentCode, offer.LastSentQuantity,
            offer.LastSentSalePrice, offer.LastSentListPrice, offer.LastSentAt, T0).ToList();
        row.Code = offer.LastSentCode ?? (string.IsNullOrWhiteSpace(c.Code) ? null : c.Code);
        var stock = OfferWriteShadow.StockLane(row);
        var price = OfferWriteShadow.PriceLane(row);
        var job = Guid.Parse("0193b1d2-0000-7000-8000-0000000000aa");
        switch (c.Model)
        {
            case ModelState.InFlightCarriesValue:
                stock = OfferWriteStateMachine.Submit(stock, job, stock.DesiredVersion, OfferLaneValue.Stock(c.Desired), T0);
                if (price.Desired is { } wanted) price = OfferWriteStateMachine.Submit(price, job, price.DesiredVersion, wanted, T0);
                break;
            case ModelState.InFlightOtherValue:
                stock = OfferWriteStateMachine.Submit(stock, job, 0, OfferLaneValue.Stock(c.Desired + 11), T0);
                price = OfferWriteStateMachine.Submit(price, job, 0, OfferLaneValue.Price(77m, 88m), T0);
                break;
            case ModelState.Ambiguous:
                stock = stock with { Confirmed = stock.Confirmed with { State = OfferConfirmedStates.Ambiguous } };
                price = price with { Confirmed = price.Confirmed with { State = OfferConfirmedStates.Ambiguous } };
                break;
            case ModelState.Unknown:
                stock = stock with { Confirmed = stock.Confirmed with { State = OfferConfirmedStates.Unknown } };
                price = price with { Confirmed = price.Confirmed with { State = OfferConfirmedStates.Unknown } };
                break;
            case ModelState.RefusedPrice:
                price = price with { RefusedHash = price.DesiredHash };
                break;
            case ModelState.Baselined:
                stock = stock with { SuppressedThrough = stock.DesiredVersion };
                price = price with { SuppressedThrough = price.DesiredVersion };
                break;
            case ModelState.StoredFirstPriceHold:
                // The last fold held the first price (FIRST_PRICE): the hold is the build's own, applied after the decision.
                price = price with { HoldReason = OfferHoldReasons.FirstPrice };
                break;
            case ModelState.ConfirmedByModel:
                // The marketplace confirmed the LastSent* values to the model itself (a send of this model applied, not a seed).
                stock = stock.Confirmed.State == OfferConfirmedStates.Legacy ? stock with { Confirmed = stock.Confirmed with { State = OfferConfirmedStates.Confirmed } } : stock;
                price = price.Confirmed.State == OfferConfirmedStates.Legacy ? price with { Confirmed = price.Confirmed with { State = OfferConfirmedStates.Confirmed } } : price;
                break;
        }
        OfferWriteShadow.Apply(row, stock, price, false);
        return row;
    }

    // The legacy record is consistent when each mark agrees with what LastSent* holds: current only for the desired value at
    // this code, cleared only with nothing sent for that field.
    private static bool Consistent(Case c)
    {
        bool Lane(Mark mark, Sent sent) => mark switch
        {
            Mark.Current => sent == Sent.Equal && c.LastCode == Code,
            Mark.Null => sent == Sent.None,
            _ => sent != Sent.Equal || c.LastCode != Code
        };
        return Lane(c.StockMark, c.Quantity) && (!c.PriceKnown || Lane(c.PriceMark, c.Price)) && !(c.LastCode is null && c.Quantity != Sent.None);
    }

    private static readonly string[] DocumentedLaneReasons =
    [
        "VALUE_ALREADY_CONFIRMED", "VALUE_EQUALS_LEGACY", "VALUE_DIFFERS", "CODE_DIFFERS", "IN_FLIGHT_CARRIES_VALUE", "IN_FLIGHT_OTHER_VALUE",
        "UNTRUSTED_NONE", "UNTRUSTED_UNKNOWN", "UNTRUSTED_AMBIGUOUS", "REFUSED", "BASELINE"
    ];

    [Fact]
    public void A_lane_goes_when_the_model_or_legacy_sends_it_and_the_answer_is_the_models_wherever_legacy_is_consistent_and_the_model_synced()
    {
        var cases = 0;
        var byModel = 0;
        var causes = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var c in Cases())
        {
            cases++;
            var offer = Offer(c);
            var desired = Desired(c);
            var legacyCall = PriceInventorySendPolicy.TrendyolFields(offer, c.Code, desired.Quantity, desired.SalePrice, desired.ListPrice, CurrentPriceHash, ProjectionVersion);
            var legacy = new OfferWriteDecision.Fields(legacyCall.Quantity, legacyCall.Price && desired.PriceKnown);
            var choice = OfferWriteModelDecider.Decide(Row(c, offer, desired), c.Model == ModelState.Unreadable, offer, c.Code, desired, legacy);

            if (string.IsNullOrWhiteSpace(c.Code))
            {
                // The one documented exception: no code, no send (NeedsSend), whatever legacy says.
                Assert.True(choice is { FromModel: true, Cause: OfferWriteDecision.NoCode } && choice.Fields == default, c.ToString());
                continue;
            }
            if (c.Model is ModelState.NoRow or ModelState.Unreadable)
            {
                Assert.True(choice.Fields == legacy, $"{c}: used {choice.Fields}, legacy {legacy}");
                Assert.Equal(c.Model == ModelState.NoRow ? OfferWriteDecision.NoModelRow : OfferWriteDecision.ModelUnreadable, choice.Cause);
                continue;
            }
            var model = choice.Model!.Value;
            // F4b: beyond legacy, only the lanes the model holds due for their doubt (UNKNOWN, AMBIGUOUS) go.
            var (stockLane, priceLane) = OfferWriteModelDecider.Lanes(Row(c, offer, desired)!, offer, c.Code, desired);
            var due = OfferWriteDecision.DoubtDue(model, stockLane, priceLane, c.Code);
            Assert.True(choice.Fields == new OfferWriteDecision.Fields(legacy.Stock || due.Stock, legacy.Price || due.Price), $"{c}: used {choice.Fields}, legacy {legacy}, model {model}");
            Assert.Equal(choice.Fields == model, choice.FromModel);
            Assert.Equal(model == legacy, choice.Cause is null);
            if (choice.Cause is null) { byModel++; continue; }
            causes[choice.Cause] = causes.GetValueOrDefault(choice.Cause) + 1;
            Assert.True(c.Model is not (ModelState.Synced or ModelState.StoredFirstPriceHold or ModelState.ConfirmedByModel) || !Consistent(c), $"{c}: consistent and synced, yet {choice.Cause}");
            var reason = choice.Cause!.Split(':')[1];
            Assert.Contains(reason, DocumentedLaneReasons);
        }
        Assert.True(cases >= 32_076, $"{cases} cases");
        Assert.True(byModel > 1_000, $"{byModel} decided by the model");
        // Each model-only state shows up as its own cause (the table reaches them all).
        foreach (var reason in new[] { "IN_FLIGHT_CARRIES_VALUE", "UNTRUSTED_AMBIGUOUS", "UNTRUSTED_UNKNOWN", "REFUSED", "BASELINE", "VALUE_EQUALS_LEGACY", "VALUE_ALREADY_CONFIRMED" })
            Assert.Contains(causes.Keys, cause => cause.EndsWith(":" + reason, StringComparison.Ordinal));
    }

    [Fact]
    public void A_consistent_record_with_a_synced_model_is_always_decided_by_the_model()
    {
        var consistent = Cases().Where(c => c.Code == Code && c.Model == ModelState.Synced && Consistent(c)).ToList();
        Assert.NotEmpty(consistent);
        foreach (var c in consistent)
        {
            var offer = Offer(c);
            var desired = Desired(c);
            var legacyCall = PriceInventorySendPolicy.TrendyolFields(offer, c.Code, desired.Quantity, desired.SalePrice, desired.ListPrice, CurrentPriceHash, ProjectionVersion);
            var legacy = new OfferWriteDecision.Fields(legacyCall.Quantity, legacyCall.Price && desired.PriceKnown);
            var choice = OfferWriteModelDecider.Decide(Row(c, offer, desired), false, offer, c.Code, desired, legacy);
            Assert.True(choice.FromModel, $"{c}: {choice.Cause}");
        }
    }

    // K1 (owner, 5 Dec 2026: the event-driven send keeps sending the first price, only the nightly and 15-minute passes hold it):
    // the hold is the build's own, applied after the decision the same way for both answers, so a FIRST_PRICE the last fold stored
    // on the row never changes the model's answer.
    [Fact]
    public void A_stored_first_price_hold_does_not_change_the_answer()
    {
        foreach (var c in Cases().Where(c => c.Model == ModelState.Synced && c.Code == Code))
        {
            var offer = Offer(c);
            var desired = Desired(c);
            var legacy = new OfferWriteDecision.Fields(true, desired.PriceKnown);
            var synced = OfferWriteModelDecider.Decide(Row(c, offer, desired), false, offer, c.Code, desired, legacy);
            var held = OfferWriteModelDecider.Decide(Row(c with { Model = ModelState.StoredFirstPriceHold }, offer, desired), false, offer, c.Code, desired, legacy);
            Assert.Equal(synced.Model, held.Model);
        }
    }

    [Fact]
    public void Legacy_mode_is_exactly_the_old_call()
    {
        foreach (var c in Cases().Where(c => c.Model == ModelState.Synced))
        {
            var offer = Offer(c);
            var desired = Desired(c);
            Assert.Equal(PriceInventorySendPolicy.TrendyolFields(offer, c.Code, desired.Quantity, desired.SalePrice, desired.ListPrice, CurrentPriceHash, ProjectionVersion),
                OfferWriteModelDecider.Legacy.TrendyolFields(offer, c.Code, desired, CurrentPriceHash, ProjectionVersion));
        }
        Assert.False(OfferWriteModelDecider.Legacy.DecidesFromModel);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void An_offer_without_a_code_is_never_due_in_the_model(string? code)
    {
        var lane = OfferWriteStateMachine.Desire(OfferLane.Empty(), OfferLaneModes.Send, OfferLaneValue.Stock(5), "5");
        Assert.True(OfferWriteStateMachine.NeedsSend(lane, Code));
        Assert.False(OfferWriteStateMachine.NeedsSend(lane, code));
        Assert.False(OfferWriteStateMachine.Claim(lane, code, Guid.NewGuid(), T0).Claimed);
    }

    [Fact]
    public void The_switch_reads_MODEL_per_platform_only_while_the_mirror_is_on()
    {
        var on = new OfferWriteShadow(true, null) { Mirror = true, DecideFrom = new HashSet<string>(StringComparer.Ordinal) { "TRENDYOL" } };
        Assert.True(on.DecidesFromModel("trendyol"));
        Assert.False(on.DecidesFromModel("HEPSIBURADA"));
        Assert.False(new OfferWriteShadow(true, null) { Mirror = false, DecideFrom = on.DecideFrom }.DecidesFromModel("TRENDYOL"));
        Assert.False(new OfferWriteShadow(false, null) { Mirror = true, DecideFrom = on.DecideFrom }.DecidesFromModel("TRENDYOL"));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [OfferWriteShadow.MirrorKey] = "true",
            [$"{OfferWriteShadow.DecideFromKey}:TRENDYOL"] = "model",
            [$"{OfferWriteShadow.DecideFromKey}:N11"] = "LEGACY"
        }).Build();
        var configured = OfferWriteShadow.ForConfiguration(config, null);
        Assert.True(configured.DecidesFromModel("TRENDYOL"));
        Assert.False(configured.DecidesFromModel("N11"));
        Assert.True(OfferWriteShadow.ForConfiguration(new ConfigurationBuilder().Build(), null).DecidesFromModel("TRENDYOL"));
    }

    // F3: an empty or missing switch is the code's default (OfferWriteShadow.ModelByDefault); LEGACY, or any other value, turns a
    // platform back to the legacy decision.
    [Fact]
    public void An_empty_switch_takes_the_code_default_and_LEGACY_turns_a_platform_back()
    {
        foreach (var platform in PlatformProfile.All.Select(profile => profile.Code))
        {
            var mirrorOnly = new Dictionary<string, string?> { [OfferWriteShadow.MirrorKey] = "true" };
            var empty = new Dictionary<string, string?>(mirrorOnly) { [$"{OfferWriteShadow.DecideFromKey}:{platform}"] = " " };
            var legacy = new Dictionary<string, string?>(mirrorOnly) { [$"{OfferWriteShadow.DecideFromKey}:{platform}"] = "legacy" };
            var typo = new Dictionary<string, string?>(mirrorOnly) { [$"{OfferWriteShadow.DecideFromKey}:{platform}"] = "MODLE" };
            var byDefault = OfferWriteShadow.ModelByDefault.Contains(platform);
            Assert.Equal(byDefault, OfferWriteShadow.ForConfiguration(new ConfigurationBuilder().AddInMemoryCollection(mirrorOnly).Build(), null).DecidesFromModel(platform));
            Assert.Equal(byDefault, OfferWriteShadow.ForConfiguration(new ConfigurationBuilder().AddInMemoryCollection(empty).Build(), null).DecidesFromModel(platform));
            Assert.False(OfferWriteShadow.ForConfiguration(new ConfigurationBuilder().AddInMemoryCollection(legacy).Build(), null).DecidesFromModel(platform));
            Assert.False(OfferWriteShadow.ForConfiguration(new ConfigurationBuilder().AddInMemoryCollection(typo).Build(), null).DecidesFromModel(platform));
        }
        Assert.Equal(new[] { PlatformCodes.Trendyol, PlatformCodes.N11, PlatformCodes.Shopify, PlatformCodes.Hepsiburada, PlatformCodes.Pazarama, PlatformCodes.PttAvm }.Order(StringComparer.Ordinal), OfferWriteShadow.ModelByDefault.Order(StringComparer.Ordinal));
    }

    // F4 (owner, 20 Dec 2026: "Evet, göndermesin"): an empty or missing Accept switch accepts both reasons on every platform; NONE
    // accepts none (the way back); a fixed test shadow keeps its own (empty) list.
    [Fact]
    public void An_empty_accept_switch_accepts_both_reasons_and_NONE_turns_them_off()
    {
        foreach (var platform in PlatformProfile.All.Select(profile => profile.Code))
        {
            var empty = OfferWriteShadow.ForConfiguration(new ConfigurationBuilder().Build(), null);
            Assert.Equal(new[] { OfferWriteDecision.InFlightCarriesValue, OfferWriteDecision.ValueAlreadyConfirmed }.Order(StringComparer.Ordinal), empty.AcceptedReasons(platform).Order(StringComparer.Ordinal));
            var none = OfferWriteShadow.ForConfiguration(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [$"{OfferWriteShadow.AcceptKey}:{platform}"] = "none" }).Build(), null);
            Assert.Empty(none.AcceptedReasons(platform));
            var one = OfferWriteShadow.ForConfiguration(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [$"{OfferWriteShadow.AcceptKey}:{platform}"] = OfferWriteDecision.InFlightCarriesValue }).Build(), null);
            Assert.Equal(new[] { OfferWriteDecision.InFlightCarriesValue }, one.AcceptedReasons(platform));
        }
        Assert.Empty(new OfferWriteShadow(true, null).AcceptedReasons(PlatformCodes.Trendyol));
    }

    // F4: the confirmed values the readers use, from the model row (each lane at its own code) or, without one, LastSent*.
    [Fact]
    public void The_confirmed_values_come_from_the_model_row_lane_by_lane_and_from_LastSent_without_one()
    {
        var c = new Case(Mark.Current, Mark.Current, Sent.Equal, Sent.Equal, Code, true, 5m, ModelState.ConfirmedByModel, Code);
        var offer = Offer(c);
        var row = Row(c, offer, Desired(c))!;
        row.StockConfirmedAt = T0;
        row.PriceConfirmedAt = T0.AddMinutes(1);
        var model = OfferConfirmed.Of(row, offer);
        Assert.Equal(((decimal?)5m, (decimal?)120m, (decimal?)150m, (DateTimeOffset?)T0.AddMinutes(1), false), (model.QuantityAt(Code), model.SaleAt(Code), model.ListAt(Code), model.At, model.InFlight));
        Assert.Null(model.SaleAt("OTHER-CODE"));
        row.PriceConfirmedCode = "OTHER-CODE";
        Assert.Equal(((decimal?)5m, (decimal?)null), (OfferConfirmed.Model(row).QuantityAt(Code), OfferConfirmed.Model(row).SaleAt(Code)));
        row.StockInFlightJobId = Guid.NewGuid();
        Assert.True(OfferConfirmed.Model(row).InFlight);
        var legacy = OfferConfirmed.Of(null, offer);
        Assert.Equal(((decimal?)5m, (decimal?)120m, (decimal?)150m, offer.LastSentAt), (legacy.QuantityAt(Code), legacy.SaleAt(Code), legacy.ListAt(Code), legacy.At));
        Assert.Null(OfferConfirmed.Legacy(null, 5m, 120m, 150m, null).SaleAt(Code));
    }
}
