using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The cancelled unreadable lines remembered on the order's issue (L03-2), in the 256 characters its Subject holds.
public sealed class SettledUnreadableLinesTests
{
    private static RemoteUnreadableLine[] Cancelled(int count) =>
        [.. Enumerable.Range(1, count).Select(index => new RemoteUnreadableLine($"{index:D8}-0000-0000-0000-000000000000", null, Cancelled: true))];

    [Fact]
    public void AsManyLinesAsFitAreRememberedOneByOne()
    {
        var lines = Cancelled(SettledUnreadableLines.Capacity);
        var subject = SettledUnreadableLines.Of([null]).Subject(lines, []);

        Assert.InRange(subject!.Length, 1, 256);
        var known = SettledUnreadableLines.Of([subject]);
        Assert.Equal(0, known.NewlySettled(lines));
        Assert.Equal(1, known.NewlySettled([.. lines, new("another", null, Cancelled: true)]));
    }

    // Past the capacity the lines are not known one by one, so no cancellation lowers the count (it stays, never too low).
    [Fact]
    public void PastTheCapacityNoCancellationSettlesAnything()
    {
        var subject = SettledUnreadableLines.Of([null]).Subject(Cancelled(SettledUnreadableLines.Capacity + 1), []);

        Assert.InRange(subject!.Length, 1, 256);
        Assert.Equal(0, SettledUnreadableLines.Of([subject]).NewlySettled([new("another", null, Cancelled: true)]));
        Assert.Equal(subject, SettledUnreadableLines.Of([subject]).Subject([], []));
    }

    // Without an issue there is nowhere to remember the line, so it is not settled; another writer's Subject is no list.
    [Fact]
    public void WithoutAnIssueNothingIsSettledAndAForeignSubjectIsNotRead()
    {
        RemoteUnreadableLine[] line = [new("H2", null, Cancelled: true)];
        Assert.Equal(0, SettledUnreadableLines.Of([]).NewlySettled(line));
        Assert.Equal(1, SettledUnreadableLines.Of(["ORDERS"]).NewlySettled(line));
        Assert.Null(SettledUnreadableLines.Of([null]).Subject([], []));
    }
}
