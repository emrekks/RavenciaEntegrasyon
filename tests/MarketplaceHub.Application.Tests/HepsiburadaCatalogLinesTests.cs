using MarketplaceHub.Infrastructure.Jobs;
using Xunit;
using static MarketplaceHub.Application.Tests.HepsiburadaProductUpdateQuotaTests;

namespace MarketplaceHub.Application.Tests;

// The catalog quota as the worker waits for it (QuotaLines, on there and off in the API): one line for the tokens, and the places on the way
// (HepsiburadaCatalogPlaces) for whoever is first in it.
[Collection(ProcessWideQueueStateCollection.Name)]
public sealed class HepsiburadaCatalogLinesTests
{
    [Fact]
    public void InTheWorkersLinesNoRequestOfABusyInstallationWaitsLong() =>
        WithLines(() => HepsiburadaCatalogShareTests.FiftyWorkspaces(ownLongest: TimeSpan.FromSeconds(5)));

    // Every read is answered with a redirect, and what it leads to stands in the same line: the ones waiting there never wait for those that wait
    // behind them.
    [Fact]
    public void ReadsThatAreRedirectedDoNotHoldEachOtherUp() => WithLines(() => Pumped((pump, clock) =>
    {
        using var run = new HepsiburadaCatalogShareTests.Run(clock, enforce: true, perMinute: 40, pacing: "even", updates: "enforce", sharing: "on") { Moves = true, Latency = TimeSpan.FromSeconds(1) };
        var sends = Enumerable.Range(0, 30).Select(_ => run.SendAsync(Import, HepsiburadaCatalogShareTests.Host, method: HttpMethod.Get)).ToList();
        RunUntil(pump, clock, () => sends.All(send => send.IsCompleted), TimeSpan.FromMinutes(5));
        Assert.All(sends, send => Assert.True(send.IsCompletedSuccessfully));
        Assert.Equal(60, run.Sent.Count);
        Assert.InRange(MostInAMinute([.. run.Sent.Select(send => send.At)]), 50, 151);
    }));

    private static void WithLines(Action body)
    {
        var before = QuotaLines.Shared.Settings;
        QuotaLines.Shared.Settings = before with { Enabled = true };
        try { body(); }
        finally { QuotaLines.Shared.Settings = before; }
    }
}
