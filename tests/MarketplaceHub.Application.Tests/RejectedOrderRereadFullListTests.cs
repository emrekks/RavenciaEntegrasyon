using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The re-read list of refused orders at its cap (RejectedOrderRereadPolicy.MaxTracked): an order an open notice names does
// not get on a full list and pushes nothing off it; the owner's own request ("Yeniden Oku") does get on, in the place of the
// entry with the most tries.
public sealed class RejectedOrderRereadFullListTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 14, 12, 0, 0, TimeSpan.Zero);

    // A full list; its last order has used up all but one of its tries.
    private static readonly RejectedOrderRereadPolicy.Entry[] Full =
    [
        .. Enumerable.Range(0, RejectedOrderRereadPolicy.MaxTracked - 1).Select(i => new RejectedOrderRereadPolicy.Entry($"A{i:D3}", 0, Now.AddMinutes(30 + i))),
        new("MOST-TRIES", RejectedOrderRereadPolicy.Delays.Count - 1, Now.AddHours(20))
    ];

    [Fact]
    public void AnOrderANoticeNames_DoesNotGetOnAFullList_AndTheListStaysAsItWas() =>
        Assert.Equal(Full, RejectedOrderRereadPolicy.Seed(Full, ["NEW"], Now));

    [Fact]
    public void WithOnePlaceLeft_OnlyTheFirstNamedOrderGetsOn_DueNow()
    {
        var oneFree = Full[..^1];

        var entries = RejectedOrderRereadPolicy.Seed(oneFree, ["A000", "NEW-1", "NEW-2"], Now);

        Assert.Equal([.. oneFree, new("NEW-1", 0, Now)], entries);
    }

    [Fact]
    public void TheOwnersRequest_TakesThePlaceOfTheEntryWithTheMostTries()
    {
        var entries = RejectedOrderRereadPolicy.Hurry(Full, ["NEW"], Now);

        Assert.Equal([.. Full[..^1], new("NEW", 0, Now)], entries);
    }
}
