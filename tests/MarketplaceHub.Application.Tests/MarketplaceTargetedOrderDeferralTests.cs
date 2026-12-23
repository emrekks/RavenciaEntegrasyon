using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// One order asked for by its number while the connection's order lane is busy, on the marketplaces MarketplaceSyncContentionTests
// leaves out: it waits its turn (the running read may not hold that order); the plain read of the same type still coalesces.
public sealed class MarketplaceTargetedOrderDeferralTests
{
    [Theory]
    [InlineData(MarketplaceJobTypes.N11OrderSync)]
    [InlineData(MarketplaceJobTypes.PttAvmOrderSync)]
    [InlineData(MarketplaceJobTypes.PazaramaOrderSync)]
    public void ASingleOrderRead_IsDeferred_ThePlainReadCoalesces(string jobType)
    {
        var single = MarketplaceSyncExecutionLock.ContentionResult(jobType, "{\"externalOrderId\":\"4730000001\"}");
        Assert.Equal((JobCompletionKind.Retry, "TARGETED_ORDER_SYNC_BUSY", TimeSpan.FromSeconds(30)), (single.Kind, single.ErrorCode, single.RetryAfter));
        Assert.True(single.RefundAttempt);

        var plain = MarketplaceSyncExecutionLock.ContentionResult(jobType, "{}");
        Assert.Equal((JobCompletionKind.Succeeded, MarketplaceSyncExecutionLock.CoalescedCode), (plain.Kind, plain.ErrorCode));
    }
}
