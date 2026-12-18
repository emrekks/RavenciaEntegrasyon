using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// QA-007: which golden an update request may rewrite (GoldenUpdatePolicy, a pure rule).
public sealed class GoldenUpdatePolicyTests
{
    private const string Golden = "PriceStockJobs/trendyol-stock-only-change.golden.json";

    [Fact]
    public void NoRequestRewritesNothing()
    {
        Assert.Equal(new GoldenUpdatePolicy.Decision(false, null), GoldenUpdatePolicy.Decide(Golden, null, null, null));
        Assert.Equal(new GoldenUpdatePolicy.Decision(false, null), GoldenUpdatePolicy.Decide(Golden, "  ", "", "true"));
        Assert.Equal(new GoldenUpdatePolicy.Decision(false, null), GoldenUpdatePolicy.Decide(Golden, null, "0", null));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("true")]
    [InlineData("TRUE")]
    [InlineData("all")]
    [InlineData("*")]
    [InlineData(" yes ")]
    [InlineData("PriceStockJobs/x.golden.json,1")]
    [InlineData(",")]
    public void ABlanketValueIsRefusedWithWhatToDo(string list)
    {
        var decision = GoldenUpdatePolicy.Decide(Golden, list, null, null);
        Assert.False(decision.Rewrite);
        Assert.NotNull(decision.Refusal);
        Assert.Contains("MARKETPLACEHUB_UPDATE_GOLDENS_ALL=1", decision.Refusal, StringComparison.Ordinal);
        Assert.Contains("comma separated", decision.Refusal, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Golden, true)]
    [InlineData("Fixtures/" + Golden, true)]
    [InlineData("trendyol-stock-only-change.golden.json", true)]
    [InlineData("PriceStockJobs/", true)]
    [InlineData("PriceStockJobs/trendyol-stock-only-change.golden.delta", true)]
    [InlineData("trendyol-stock-only-change.golden.delta", true)]
    [InlineData("PriceStockJobs\\trendyol-stock-only-change.golden.json", true)]
    [InlineData("N11/x.golden.json, " + Golden + " ;ReadJobs/", true)]
    [InlineData("ReadJobs/", false)]
    [InlineData("PriceStockJobs", false)]
    [InlineData("stock-only-change.golden.json", false)]
    [InlineData("Trendyol/trendyol-stock-only-change.golden.json", false)]
    [InlineData("pricestockjobs/trendyol-stock-only-change.golden.json", false)]
    public void AListRewritesOnlyTheGoldensItNames(string list, bool rewrite) =>
        Assert.Equal(new GoldenUpdatePolicy.Decision(rewrite, null), GoldenUpdatePolicy.Decide(Golden, list, null, null));

    [Fact]
    public void TheWholeSetNeedsItsOwnVariable()
    {
        Assert.Equal(new GoldenUpdatePolicy.Decision(true, null), GoldenUpdatePolicy.Decide(Golden, null, "1", null));
        Assert.Equal(new GoldenUpdatePolicy.Decision(true, null), GoldenUpdatePolicy.Decide(Golden, null, " 1 ", "false"));
        Assert.Equal(new GoldenUpdatePolicy.Decision(false, null), GoldenUpdatePolicy.Decide(Golden, null, "true", null));
    }

    [Theory]
    [InlineData(Golden, null)]
    [InlineData(null, "1")]
    [InlineData("1", null)]
    public void OnCiEveryUpdateRequestFails(string? list, string? all)
    {
        foreach (var ci in new[] { "true", "TRUE", " true " })
        {
            var decision = GoldenUpdatePolicy.Decide(Golden, list, all, ci);
            Assert.False(decision.Rewrite);
            Assert.Contains("refused on CI", decision.Refusal, StringComparison.Ordinal);
        }
    }
}
