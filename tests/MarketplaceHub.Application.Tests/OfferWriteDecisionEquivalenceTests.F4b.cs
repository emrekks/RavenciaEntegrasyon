using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Offer write model F4b-F4c: the retry bound of a lane in doubt counts only the sends that carried the lane's present value for its
// doubt alone (DoubtStock/DoubtPrice, from the sending job's ModelChoices), back to a send of another value. Ordinary sends never
// count: a value that changes during the day, the same stock riding along a price change, a send the owner started.
public sealed partial class OfferWriteDecisionEquivalenceTests
{
    // A stock send, the newest first in a list; doubt: the model sent it for its doubt alone.
    private static OfferSendTrace Stock(decimal? quantity, bool doubt = false, string? trigger = null, int minutesAgo = 0) =>
        new(T0.AddMinutes(-minutesAgo), quantity, null, trigger, DoubtStock: doubt);

    private static OfferWriteState InDoubtRow(decimal desired = 5m, bool stock = true, bool price = false)
    {
        var c = new Case(Mark.Current, Mark.Current, Sent.Equal, Sent.Equal, Code, true, desired, ModelState.ConfirmedByModel, Code);
        var offer = Offer(c);
        var row = Row(c, offer, Desired(c))!;
        if (stock) row.StockConfirmedState = OfferConfirmedStates.Unknown;
        if (price) row.PriceConfirmedState = OfferConfirmedStates.Ambiguous;
        return row;
    }

    [Fact]
    public void Ordinary_sends_never_count_only_the_resends_for_the_doubt()
    {
        // The stock 5 rode along three price changes today, then fell into doubt: nothing is spent.
        Assert.False(OfferWriteModelDecider.DoubtResendsSpent(InDoubtRow(), [Stock(5m), Stock(5m), Stock(5m), Stock(5m), Stock(4m)]).Stock);
        Assert.False(OfferWriteModelDecider.DoubtResendsSpent(InDoubtRow(), []).Stock);
        // Two resends for the doubt after them: still within; the third spends the bound.
        Assert.False(OfferWriteModelDecider.DoubtResendsSpent(InDoubtRow(), [Stock(5m, true), Stock(5m, true), Stock(5m), Stock(5m), Stock(5m)]).Stock);
        Assert.True(OfferWriteModelDecider.DoubtResendsSpent(InDoubtRow(), [Stock(5m, true), Stock(5m, true), Stock(5m, true), Stock(5m)]).Stock);
        // A send that left the stock out neither counts nor ends the run.
        Assert.True(OfferWriteModelDecider.DoubtResendsSpent(InDoubtRow(), [Stock(5m, true), Stock(null), Stock(5m, true), Stock(5m, true)]).Stock);
    }

    [Fact]
    public void A_new_value_starts_the_count_again()
    {
        Assert.True(OfferWriteModelDecider.DoubtResendsSpent(InDoubtRow(6m), [Stock(6m, true), Stock(6m, true), Stock(6m, true)]).Stock);
        Assert.False(OfferWriteModelDecider.DoubtResendsSpent(InDoubtRow(5m), [Stock(5m, true), Stock(6m, true), Stock(6m, true), Stock(6m, true)]).Stock);
    }

    // A send the owner started (Stok ve Fiyatı Gönder, a resend, a full reconcile) of the same value is never counted.
    [Fact]
    public void A_send_the_owner_started_is_never_counted()
    {
        var owner = new[] { PriceStockSendTriggers.PanelSend, PriceStockSendTriggers.Resend, PriceStockSendTriggers.FullReconcile }.Select(trigger => Stock(5m, true, trigger)).ToList();
        Assert.False(OfferWriteModelDecider.DoubtResendsSpent(InDoubtRow(), [.. owner, Stock(5m, true), Stock(5m, true)]).Stock);
        Assert.True(OfferWriteModelDecider.DoubtResendsSpent(InDoubtRow(), [.. owner, Stock(5m, true), Stock(5m, true), Stock(5m, true)]).Stock);
    }

    // Per lane: a spent stock lane beside a price lane still within its bound. The offer is still asked (the price), but the stock
    // lane is exhausted: the decision sends the price for its doubt and never the spent stock (no leak through the other lane).
    [Fact]
    public void A_spent_lane_is_not_sent_for_its_doubt_while_the_other_lane_still_is()
    {
        var row = InDoubtRow(stock: true, price: true);
        var spent = OfferWriteModelDecider.DoubtResendsSpent(row, [Stock(5m, true), Stock(5m, true), Stock(5m, true)]);
        Assert.Equal(new OfferWriteDecision.Fields(true, false), spent);
        Assert.True(OfferWriteModelDecider.StillInDoubt(row, spent));
        Assert.False(OfferWriteModelDecider.StillInDoubt(row, new(true, true)));

        var c = new Case(Mark.Current, Mark.Current, Sent.Equal, Sent.Equal, Code, true, 5m, ModelState.ConfirmedByModel, Code);
        var offer = Offer(c);
        var free = OfferWriteModelDecider.Decide(row, false, offer, Code, Desired(c), new(false, false));
        Assert.Equal(new OfferWriteDecision.Fields(true, true), free.Fields);
        var bounded = OfferWriteModelDecider.Decide(row, false, offer, Code, Desired(c), new(false, false), exhausted: spent);
        Assert.Equal(new OfferWriteDecision.Fields(false, true), bounded.Fields);
        Assert.True(OfferWriteModelDecider.DecideLine(row, false, offer, Code, Desired(c), legacyDue: false, exhausted: spent).Fields.Stock);
        Assert.False(OfferWriteModelDecider.DecideLine(row, false, offer, Code, Desired(c), legacyDue: false, exhausted: new(true, true)).Fields.Stock);
    }
}
