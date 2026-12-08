using Xunit;

namespace MarketplaceHub.Application.Tests;

// B14B-A05 (7 Dec 2026): near Shopify's 25,000-result limit the order read starts a new query from the latest change it
// has seen, but only when that moves the query's start forward; a restart from the same start read the same pages again
// until the page cap stopped the run.
public sealed class ShopifyOrderRestartTests
{
    private static readonly DateTimeOffset From = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Until = new(2026, 12, 7, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void BeforeTheRestartPointTheCursorIsFollowed()
    {
        var next = ShopifyOrderHistoryPolicy.Next(new(From, Until, 10, "c10"), "c11", From.AddDays(2));

        Assert.Equal(new ShopifyOrderHistoryPolicy.ResumableWindow(From, Until, 11, "c11"), next);
    }

    [Fact]
    public void AtTheRestartPointTheQueryStartsAgainFromTheLatestChangeSeen()
    {
        var seen = From.AddDays(2);
        var next = ShopifyOrderHistoryPolicy.Next(new(From, Until, ShopifyOrderHistoryPolicy.PagesBeforeRestart - 1, "c199"), "c200", seen);

        Assert.Equal(new ShopifyOrderHistoryPolicy.ResumableWindow(seen, Until, 0, null), next);
        // A read with no start (a full read) restarts from what it saw.
        Assert.Equal(seen, ShopifyOrderHistoryPolicy.Next(new(null, Until, ShopifyOrderHistoryPolicy.PagesBeforeRestart - 1, "c199"), "c200", seen).From);
    }

    [Fact]
    public void WithoutProgressTheReadKeepsPagingInsteadOfRestartingAtTheSameStart()
    {
        var atLimit = new ShopifyOrderHistoryPolicy.ResumableWindow(From, Until, ShopifyOrderHistoryPolicy.PagesBeforeRestart - 1, "c199");

        Assert.Equal(atLimit with { Pages = ShopifyOrderHistoryPolicy.PagesBeforeRestart, Cursor = "c200" }, ShopifyOrderHistoryPolicy.Next(atLimit, "c200", From));
        Assert.Equal(atLimit with { Pages = ShopifyOrderHistoryPolicy.PagesBeforeRestart, Cursor = "c200" }, ShopifyOrderHistoryPolicy.Next(atLimit, "c200", null));
        // Once a later change shows up the restart happens.
        Assert.Equal(0, ShopifyOrderHistoryPolicy.Next(atLimit with { Pages = 230 }, "c231", From.AddSeconds(1)).Pages);
    }
}
