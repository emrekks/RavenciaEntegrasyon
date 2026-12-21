using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Worker;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Second worker, slice A7: Worker:Replicas (compose MARKETPLACEHUB_WORKER_REPLICAS) gives each worker copy its share of the main
// database pool and of the dispatcher slots; with one copy nothing is added.
public sealed class WorkerReplicasTests
{
    private static IConfiguration Configuration(params (string Key, string? Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(item => item.Key, item => item.Value)).Build();

    [Fact]
    public void OneCopy_AddsNothing_AsBefore()
    {
        Assert.Empty(WorkerReplicas.Overrides(Configuration(("Database:MaxPoolSize", "55"))));
        Assert.Empty(WorkerReplicas.Overrides(Configuration(("Database:MaxPoolSize", "55"), (WorkerReplicas.Key, "1"))));
        Assert.Equal(1, WorkerReplicas.Count(Configuration()));
        Assert.Equal(1, WorkerReplicas.Count(Configuration((WorkerReplicas.Key, "0"))));
        Assert.Equal(WorkerReplicas.Maximum, WorkerReplicas.Count(Configuration((WorkerReplicas.Key, "9"))));
    }

    [Theory]
    [InlineData(55, 2, 28)]
    [InlineData(3, 2, 2)]
    [InlineData(2, 2, 1)]
    [InlineData(1, 2, 1)]
    [InlineData(0, 2, 0)]
    [InlineData(1, 3, 1)]
    public void AShareIsTheTotalDividedRoundedUp_AndNeverZeroWhereTheTotalIsNot(int total, int replicas, int share) =>
        Assert.Equal(share, WorkerReplicas.Share(total, replicas));

    // Two copies on live's settings: each pool 28 (two together 56 where one copy had 55, so the API's pools and the small ones
    // stay under max_connections 150), each copy's dispatcher slots its lane-by-lane share, and its pool still enough for them.
    [Fact]
    public void TwoCopies_EachTakesItsShareOfThePoolAndOfEveryLane()
    {
        var shared = Configuration(("Database:MaxPoolSize", "55"), (WorkerReplicas.Key, "2"));
        var overrides = WorkerReplicas.Overrides(shared);
        Assert.Equal("28", overrides["Database:MaxPoolSize"]);
        var copy = new ConfigurationBuilder().AddConfiguration(shared).AddInMemoryCollection(overrides).Build();
        var whole = DispatcherSettings.Default;
        var share = DispatcherSettings.From(copy);
        foreach (var lane in DispatcherLanes.Names)
        {
            Assert.Equal(WorkerReplicas.Share(whole.ReservedOf(lane), 2), share.ReservedOf(lane));
            Assert.Equal(WorkerReplicas.Share(whole.ShareOf(lane), 2), share.ShareOf(lane));
            // A lane that had a slot keeps one on each copy.
            if (whole.SlotsOf(lane) > 0) Assert.True(share.SlotsOf(lane) >= 1, lane);
        }
        Assert.Equal(20, whole.Total);
        Assert.Equal(12, share.Total);
        Assert.True(WorkerLanes.RequiredPoolSize(share.Total, leaseControlPool: true) <= 28);
    }

    // A2: with several copies each copy's background headroom and the Trendyol fallback windows (the shared limiter unreachable)
    // hold its share; with one copy both are as configured.
    [Fact]
    public void TheProcessLocalSharesAreDividedByTheCopies()
    {
        var one = Configuration();
        var two = Configuration((WorkerReplicas.Key, "2"));
        const string key = "hepsiburada:seller:listing";
        Assert.Equal(0.8, QuotaAwareWorkSettings.From(one, 2).BackgroundShareFor(key));
        Assert.Equal(0.4, QuotaAwareWorkSettings.From(two, 2).BackgroundShareFor(key));
        Assert.Null(QuotaAwareWorkSettings.From(two, 2).BackgroundShareFor("trendyol:orders:seller"));
        var options = Microsoft.Extensions.Options.Options.Create(new MarketplaceHub.Infrastructure.Adapters.Trendyol.TrendyolOptions());
        Assert.Equal(50, new MarketplaceHub.Infrastructure.Adapters.Trendyol.TrendyolResilienceState(options).ProcessShareOf(50));
        Assert.Equal(50, new MarketplaceHub.Infrastructure.Adapters.Trendyol.TrendyolResilienceState(options, null, one).ProcessShareOf(50));
        Assert.Equal(25, new MarketplaceHub.Infrastructure.Adapters.Trendyol.TrendyolResilienceState(options, null, two).ProcessShareOf(50));
        Assert.Equal(1, new MarketplaceHub.Infrastructure.Adapters.Trendyol.TrendyolResilienceState(options, null, two).ProcessShareOf(1));
    }

    // A8: every worker log line carries the copy's name (Replica), so per-process shadow summaries can be told apart and summed.
    [Fact]
    public void EveryWorkerLogLineNamesItsCopy()
    {
        var program = File.ReadAllText(Path.Combine(TestRepository.Root(), "src", "MarketplaceHub.Worker", "Program.cs"));
        Assert.Contains(".Enrich.WithProperty(WorkerReplicas.LogProperty, WorkerReplicas.Name)", program, StringComparison.Ordinal);
        Assert.Equal("Replica", WorkerReplicas.LogProperty);
        Assert.False(string.IsNullOrWhiteSpace(WorkerReplicas.Name));
    }

    [Fact]
    public void WithoutAPoolSetting_TheConnectionStringsPoolIsShared()
    {
        var overrides = WorkerReplicas.Overrides(Configuration((WorkerReplicas.Key, "2"), ("ConnectionStrings:AppDb", "Host=db;Database=x;Username=u;Password=p;Maximum Pool Size=25")));
        Assert.Equal("13", overrides["Database:MaxPoolSize"]);
        Assert.False(WorkerReplicas.Overrides(Configuration((WorkerReplicas.Key, "2"))).ContainsKey("Database:MaxPoolSize"));
    }
}
