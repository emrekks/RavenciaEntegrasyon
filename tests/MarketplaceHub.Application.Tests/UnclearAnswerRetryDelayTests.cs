using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// An unclear price/stock answer is sent again after 30 seconds, and after six minutes on PTT AVM (which refuses the same request within
// five). The platform code is compared without regard to case, like every other PTT AVM check of the send.
public sealed class UnclearAnswerRetryDelayTests
{
    [Theory]
    [InlineData("PTTAVM")]
    [InlineData("pttavm")]
    [InlineData("PttAvm")]
    public void PttAvmWaitsPastItsRepeatWindowWhateverTheCase(string platformCode) =>
        Assert.Equal(TimeSpan.FromMinutes(6), PriceStockService.UnclearAnswerRetryDelay(platformCode));

    [Theory]
    [InlineData("TRENDYOL")]
    [InlineData("HEPSIBURADA")]
    [InlineData("SHOPIFY")]
    public void EveryOtherMarketplaceResendsAfterThirtySeconds(string platformCode) =>
        Assert.Equal(TimeSpan.FromSeconds(30), PriceStockService.UnclearAnswerRetryDelay(platformCode));
}
