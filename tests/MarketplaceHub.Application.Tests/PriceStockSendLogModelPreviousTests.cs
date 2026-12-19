using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Offer write model F3: the send log's previous values read the model's confirmed lanes the way they read LastSent*: a lane
// confirmed at the line's code gives its value, a price known without any code gives the price alone, anything else nothing
// (the log's own last applied values then fill in, as before).
public sealed class PriceStockSendLogModelPreviousTests
{
    private const string Code = "8690000000001";

    private static OfferWriteState Row(string? stockCode, decimal? stock, string? priceCode, decimal? sale, decimal? list) => new()
    {
        OfferId = Guid.NewGuid(),
        StockMode = OfferLaneModes.Send,
        StockConfirmedState = stockCode is null ? OfferConfirmedStates.None : OfferConfirmedStates.Confirmed,
        StockConfirmedCode = stockCode,
        StockConfirmed = stock,
        PriceConfirmedState = sale is null ? OfferConfirmedStates.None : OfferConfirmedStates.Confirmed,
        PriceConfirmedCode = priceCode,
        PriceConfirmedSale = sale,
        PriceConfirmedList = list
    };

    [Fact]
    public void Both_lanes_confirmed_at_the_code_give_every_value()
    {
        Assert.Equal(new PriceStockConfirmedValues(Code, 5m, 120m, 150m), PriceStockSendLogRecorder.ModelConfirmed(Row(Code, 5m, Code, 120m, 150m), Code));
    }

    [Fact]
    public void A_lane_confirmed_at_another_code_gives_nothing_for_it()
    {
        Assert.Equal(new PriceStockConfirmedValues(Code, 5m, null, null), PriceStockSendLogRecorder.ModelConfirmed(Row(Code, 5m, "OTHER", 120m, 150m), Code));
        Assert.Null(PriceStockSendLogRecorder.ModelConfirmed(Row("OTHER", 5m, "OTHER", 120m, 150m), Code));
    }

    [Fact]
    public void A_price_known_without_a_code_gives_the_price_alone()
    {
        Assert.Equal(new PriceStockConfirmedValues(Code, null, 99m, 110m), PriceStockSendLogRecorder.ModelConfirmed(Row(null, null, null, 99m, 110m), Code));
        Assert.Null(PriceStockSendLogRecorder.ModelConfirmed(Row(null, null, null, null, null), Code));
    }
}
