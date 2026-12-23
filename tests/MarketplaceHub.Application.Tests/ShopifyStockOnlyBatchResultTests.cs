using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A batch none of whose lines was taken whole stops BLOCKED. When every refused line is one Shopify wrote the stock of and refused the price of
// (SHOPIFY_STOCK_ONLY_APPLIED), it has its own code and text instead of "every line refused"; it stays Blocked and counts as refused values, so
// its lifecycle and the automatic send rule are those of PRICE_INVENTORY_REJECTED.
public sealed class ShopifyStockOnlyBatchResultTests
{
    [Theory]
    [InlineData(1, 1)]
    [InlineData(3, 3)]
    public void A_batch_whose_every_refused_line_got_its_stock_says_so_and_stays_blocked(int refused, int stockOnly)
    {
        var result = PriceStockService.RefusedBatchResult(refused, stockOnly, "op-1");

        Assert.Equal((JobCompletionKind.Blocked, "PRICE_INVENTORY_PRICE_REFUSED_STOCK_WRITTEN", "Pazar yeri stoğu yazdı, fiyatı reddetti.", "op-1"), (result.Kind, result.ErrorCode, result.ErrorSummary, result.RemoteRequestId));
    }

    [Theory]
    [InlineData(2, 0)]
    [InlineData(3, 1)]
    public void Any_other_refusal_keeps_the_old_code_and_text(int refused, int stockOnly)
    {
        var result = PriceStockService.RefusedBatchResult(refused, stockOnly, "op-1");

        Assert.Equal((JobCompletionKind.Blocked, "PRICE_INVENTORY_REJECTED", "Pazaryeri fiyat-stok gönderimindeki bütün satırları reddetti."), (result.Kind, result.ErrorCode, result.ErrorSummary));
    }

    [Fact]
    public void The_new_code_counts_as_refused_values_and_has_its_own_message()
    {
        Assert.True(PriceInventoryOutboxPolicy.RefusedValues("PRICE_INVENTORY_PRICE_REFUSED_STOCK_WRITTEN"));
        Assert.True(PriceInventoryOutboxPolicy.RefusedValues("PRICE_INVENTORY_REJECTED"));
        Assert.Equal("Pazaryeri stoğu yazdı, fiyatı reddetti; reddedilen fiyat ve sebebi işin ayrıntısında. Fiyatı düzeltip yeniden gönderin.",
            JobErrorMessages.Display("PRICE_INVENTORY_PRICE_REFUSED_STOCK_WRITTEN", "Pazar yeri stoğu yazdı, fiyatı reddetti."));
    }
}
