using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Offer write model F4b: the retry bound of a lane in doubt counts only the resends of the value it holds now (the sends that carried
// that value after the first one), so ordinary sends of a value that changes during the day never count and a new value starts again.
public sealed partial class OfferWriteDecisionEquivalenceTests
{
    // Sends, the newest first, carrying these stock values (null: a send that left the stock out).
    private static List<OfferSendTrace> Sends(params decimal?[] newestFirst) =>
        [.. newestFirst.Select((quantity, index) => new OfferSendTrace(T0.AddMinutes(-index), quantity, null))];

    private static OfferWriteState StockInDoubt(decimal desired = 5m)
    {
        var c = new Case(Mark.Current, Mark.Current, Sent.Equal, Sent.Equal, Code, true, desired, ModelState.ConfirmedByModel, Code);
        var offer = Offer(c);
        var row = Row(c, offer, Desired(c))!;
        row.StockConfirmedState = OfferConfirmedStates.Unknown;
        return row;
    }

    [Fact]
    public void Ordinary_sends_of_a_value_that_changed_never_count()
    {
        Assert.False(OfferWriteModelDecider.DoubtResendsSpent(StockInDoubt(), Sends(5m, 4m, 3m, 2m, 1m, 0m, 7m)));
        Assert.False(OfferWriteModelDecider.DoubtResendsSpent(StockInDoubt(), Sends()));
    }

    [Fact]
    public void Three_resends_of_the_same_value_after_its_own_send_spend_the_bound()
    {
        Assert.False(OfferWriteModelDecider.DoubtResendsSpent(StockInDoubt(), Sends(5m, 5m, 5m, 4m)));
        Assert.True(OfferWriteModelDecider.DoubtResendsSpent(StockInDoubt(), Sends(5m, 5m, 5m, 5m, 4m)));
        // A send that left the stock out (a price-only line) neither counts nor ends the run.
        Assert.True(OfferWriteModelDecider.DoubtResendsSpent(StockInDoubt(), Sends(5m, null, 5m, 5m, 5m)));
    }

    [Fact]
    public void A_new_value_starts_the_count_again()
    {
        Assert.True(OfferWriteModelDecider.DoubtResendsSpent(StockInDoubt(6m), Sends(6m, 6m, 6m, 6m)));
        Assert.False(OfferWriteModelDecider.DoubtResendsSpent(StockInDoubt(5m), Sends(5m, 5m, 6m, 6m, 6m, 6m)));
    }

    // A send the owner started (Stok ve Fiyatı Gönder, a resend, a full reconcile) of the same value is never counted as a resend.
    [Fact]
    public void A_send_the_owner_started_is_never_counted()
    {
        var owner = new[] { PriceStockSendTriggers.PanelSend, PriceStockSendTriggers.Resend, PriceStockSendTriggers.FullReconcile }
            .Select((trigger, index) => new OfferSendTrace(T0.AddMinutes(-index), 5m, null, trigger)).ToList();
        Assert.False(OfferWriteModelDecider.DoubtResendsSpent(StockInDoubt(), [.. owner, .. Sends(5m, 5m)]));
        Assert.True(OfferWriteModelDecider.DoubtResendsSpent(StockInDoubt(), [.. owner, .. Sends(5m, 5m, 5m, 5m)]));
    }

    // Only the lanes in doubt are judged: a confirmed price lane never holds a stock lane in doubt back.
    [Fact]
    public void Only_the_lanes_in_doubt_are_judged()
    {
        var row = StockInDoubt();
        Assert.Equal(OfferConfirmedStates.Confirmed, row.PriceConfirmedState);
        Assert.False(OfferWriteModelDecider.DoubtResendsSpent(row, Sends(5m, 5m)));
    }
}
