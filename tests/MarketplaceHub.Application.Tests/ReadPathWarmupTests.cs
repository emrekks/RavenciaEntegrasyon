using MarketplaceHub.Api.Operations;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The API's read warm-up (ReadPathWarmup): the most polled reads run once after a start, so the first user after a deploy
// is not the one who compiles them (live, 24 h to 16 Dec 2026: 102 of the 160 requests of 300 ms or more were first hits
// after one of 17 starts). It only reads, one read after the other, and nothing it does can fail or delay the start.
public sealed class ReadPathWarmupTests
{
    private static readonly IServiceScopeFactory Scopes = new ServiceCollection().AddScoped(_ => new TenantQueryScope(enforced: true)).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

    private static Func<IServiceProvider, CancellationToken, Task<IReadOnlyList<Guid>>> Tenants(params Guid[] ids) => (_, _) => Task.FromResult<IReadOnlyList<Guid>>(ids);

    [Fact]
    public async Task EveryReadRunsForEveryTenant_InOrder_EachInItsOwnScope()
    {
        var (first, second) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var ran = new List<string>();
        var providers = new HashSet<IServiceProvider>();
        ReadPathWarmup.Read Named(string name) => new(name, (services, tenantId, _) =>
        {
            ran.Add($"{name}:{tenantId:N}");
            providers.Add(services);
            Assert.Equal(tenantId, services.GetRequiredService<TenantQueryScope>().TenantId);
            return Task.CompletedTask;
        });

        var outcome = await ReadPathWarmup.RunAsync(Scopes, Tenants(first, second), [Named("a"), Named("b")], new Recorder(), CancellationToken.None);

        Assert.Equal(new ReadPathWarmup.Outcome(2, 4, 0), outcome);
        Assert.Equal([$"a:{first:N}", $"b:{first:N}", $"a:{second:N}", $"b:{second:N}"], ran);
        Assert.Equal(4, providers.Count);
    }

    [Fact]
    public async Task AFailedReadIsLoggedAndCounted_AndTheOthersStillRun()
    {
        var tenantId = Guid.CreateVersion7();
        var ran = new List<string>();
        var logger = new Recorder();
        ReadPathWarmup.Read[] reads =
        [
            new("broken", (_, _, _) => throw new InvalidOperationException("no database")),
            new("fine", (_, _, _) => { ran.Add("fine"); return Task.CompletedTask; })
        ];

        var outcome = await ReadPathWarmup.RunAsync(Scopes, Tenants(tenantId), reads, logger, CancellationToken.None);

        Assert.Equal(new ReadPathWarmup.Outcome(1, 1, 1), outcome);
        Assert.Equal(["fine"], ran);
        var warning = Assert.Single(logger.Warnings);
        Assert.Contains("broken", warning, StringComparison.Ordinal);
        Assert.Contains(tenantId.ToString(), warning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OnlyTheFirstTenantsAreWarmed_AndNoTenantMeansNoRead()
    {
        var tenants = Enumerable.Range(0, ReadPathWarmup.MaxTenants + 2).Select(_ => Guid.CreateVersion7()).ToArray();
        var ran = 0;
        ReadPathWarmup.Read[] reads = [new("a", (_, _, _) => { ran++; return Task.CompletedTask; })];

        Assert.Equal(new ReadPathWarmup.Outcome(ReadPathWarmup.MaxTenants, ReadPathWarmup.MaxTenants, 0), await ReadPathWarmup.RunAsync(Scopes, Tenants(tenants), reads, new Recorder(), CancellationToken.None));
        Assert.Equal(ReadPathWarmup.MaxTenants, ran);
        Assert.Equal(new ReadPathWarmup.Outcome(0, 0, 0), await ReadPathWarmup.RunAsync(Scopes, Tenants(), reads, new Recorder(), CancellationToken.None));
        Assert.Equal(ReadPathWarmup.MaxTenants, ran);
    }

    [Fact]
    public async Task AStopEndsTheWarmUp_BeforeTheNextRead()
    {
        using var stop = new CancellationTokenSource();
        var ran = new List<string>();
        ReadPathWarmup.Read[] reads =
        [
            new("first", (_, _, _) => { ran.Add("first"); stop.Cancel(); return Task.CompletedTask; }),
            new("second", (_, _, _) => { ran.Add("second"); return Task.CompletedTask; })
        ];

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReadPathWarmup.RunAsync(Scopes, Tenants(Guid.CreateVersion7()), reads, new Recorder(), stop.Token));
        Assert.Equal(["first"], ran);
    }

    // On in production, off on a developer machine and in the test hosts unless the setting says otherwise.
    [Theory]
    [InlineData("Production", null, true)]
    [InlineData("Production", "false", false)]
    [InlineData("Development", null, false)]
    [InlineData("Development", "true", true)]
    public void TheWarmUpRunsInProduction_UnlessTheSettingSaysOtherwise(string environment, string? setting, bool expected)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ReadWarmup:Enabled"] = setting }).Build();
        Assert.Equal(expected, ReadPathWarmup.Enabled(configuration, new Environment(environment)));
    }

    // The reads it runs are the ones the panel polls: the orders summary (page and menu counter), the invoice workspace
    // summary, the product summary, the Hakediş summary, the Genel Bakış panels, the bell, the connections and the first pages.
    [Fact]
    public void TheWarmedReadsAreThePolledSummaries() =>
        Assert.Equal(["orders summary with cards", "orders menu counter", "invoice workspace summary", "product summary", "payouts summary",
            "dashboard performance", "dashboard cancellations", "integration matrix", "nightly check summary", "new order notices", "connections", "orders first page", "products first page"], ReadPathWarmup.Reads.Select(read => read.Name));

    private sealed class Environment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class Recorder : ILogger
    {
        public List<string> Warnings { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Warnings.Add(formatter(state, exception));
        }
    }
}
