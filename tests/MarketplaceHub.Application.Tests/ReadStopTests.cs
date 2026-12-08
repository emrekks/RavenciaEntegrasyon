using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// B14B-A03 review (7 Dec 2026): Trendyol's RETURN_SYNC and return reconciliation throw when their paged loop ended without
// reaching the list's end, never because a stop arrived after the last page was stored: a finished read stays finished.
public sealed class ReadStopTests
{
    [Fact]
    public void AFinishedReadStaysFinishedWhenTheStopComesAfterItsLastPage()
    {
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();

        ReturnReadService.ThrowIfReadStopped(finished: true, stopped.Token);
        ReturnReadService.ThrowIfReadStopped(finished: true, CancellationToken.None);
    }

    [Fact]
    public void AReadStoppedBeforeItsEndThrows()
    {
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();

        var thrown = Assert.ThrowsAny<OperationCanceledException>(() => ReturnReadService.ThrowIfReadStopped(finished: false, stopped.Token));
        Assert.Equal(stopped.Token, thrown.CancellationToken);
    }
}
