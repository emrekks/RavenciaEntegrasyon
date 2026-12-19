using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The newest-read rule on a link held in memory (PTT AVM's model read, VariantLinkBookkeeping.ApplySaleStateRead), the same as the
// page writes in the database: no older read wins, no read after the owner's request is undone, nothing unknown erases a known state.
public sealed class SaleStateReadRuleTests
{
    private static readonly DateTimeOffset FetchedAt = new(2026, 12, 19, 10, 0, 0, TimeSpan.Zero);

    private static MarketplaceVariantLink Link(string? state, DateTimeOffset? readAt, DateTimeOffset? requestedAt = null) =>
        new() { ExternalId = "TEST-1", SaleState = state, SaleStateReason = state == ListingSaleState.OffSale ? ListingSaleState.BySeller : null, SaleStateReadAt = readAt, PanelSaleRequestedAt = requestedAt };

    [Fact]
    public void A_newer_page_writes_its_state_and_time()
    {
        var link = Link(ListingSaleState.OnSale, FetchedAt.AddHours(-1), FetchedAt.AddHours(-2));
        VariantLinkBookkeeping.ApplySaleStateRead(link, ListingSaleState.OffSale, ListingSaleState.BySeller, FetchedAt);
        Assert.Equal((ListingSaleState.OffSale, ListingSaleState.BySeller, (DateTimeOffset?)FetchedAt), (link.SaleState, link.SaleStateReason, link.SaleStateReadAt));
    }

    [Fact]
    public void An_older_page_or_one_asked_before_the_request_writes_nothing()
    {
        var newer = Link(ListingSaleState.OnSale, FetchedAt.AddMinutes(5));
        VariantLinkBookkeeping.ApplySaleStateRead(newer, ListingSaleState.OffSale, ListingSaleState.BySeller, FetchedAt);
        Assert.Equal((ListingSaleState.OnSale, (DateTimeOffset?)FetchedAt.AddMinutes(5)), (newer.SaleState, newer.SaleStateReadAt));
        var asked = Link(null, null, FetchedAt.AddMinutes(1));
        VariantLinkBookkeeping.ApplySaleStateRead(asked, ListingSaleState.OnSale, null, FetchedAt);
        Assert.Null(asked.SaleState);
    }

    [Fact]
    public void A_read_that_names_nothing_keeps_the_known_state()
    {
        var link = Link(ListingSaleState.OffSale, FetchedAt.AddHours(-3));
        VariantLinkBookkeeping.ApplySaleStateRead(link, null, null, FetchedAt);
        Assert.Equal((ListingSaleState.OffSale, ListingSaleState.BySeller, (DateTimeOffset?)FetchedAt.AddHours(-3)), (link.SaleState, link.SaleStateReason, link.SaleStateReadAt));
    }
}
