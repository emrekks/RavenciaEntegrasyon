using System.Diagnostics;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// What stands beside a request never stops it (SideRead).
public sealed class SideReadTests
{
    [Fact]
    public async Task AReadThatHearsNoTokenIsLeftBehindAfterTwoSeconds()
    {
        var never = new TaskCompletionSource<int>();
        var asked = Stopwatch.StartNew();
        Assert.Equal((false, 0), await SideRead.TryAsync("Mute", _ => never.Task, logger: null, CancellationToken.None));
        Assert.InRange(asked.Elapsed, TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task OnlyADatabaseFaultIsKeptToItself()
    {
        Assert.Equal((false, 0), await SideRead.TryAsync<int>("Away", _ => throw new InvalidOperationException("away"), logger: null, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => SideRead.TryAsync<int>("Wrong", _ => throw new ArgumentException("wrong"), logger: null, CancellationToken.None));
        using var gone = new CancellationTokenSource();
        gone.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SideRead.TryAsync("Gone", time => Task.Delay(-1, time).ContinueWith(_ => 1, time), logger: null, gone.Token));
    }
}
