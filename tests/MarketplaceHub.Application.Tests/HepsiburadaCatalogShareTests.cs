using System.Net.Http.Headers;
using MarketplaceHub.Application.Tests.QueueReplay;
using MarketplaceHub.Infrastructure.Adapters;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;
using static MarketplaceHub.Application.Tests.HepsiburadaProductUpdateQuotaTests;

namespace MarketplaceHub.Application.Tests;

// Every account's catalog requests count against one quota of the server's IP (tenant plan 5.1 and 5.2): what the workspaces beside the
// installation's own may take of it, and how the quota is handed out.
[Collection("hepsiburada-product-update-gate")]
public sealed class HepsiburadaCatalogShareTests
{
    private static readonly Guid Host = Guid.NewGuid();
    private static readonly Guid[] Others = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];

    [Fact]
    public void TheOthersNeverTakeMoreThanTheirShareAndTheInstallationsReadsGoOn() => Pumped((pump, clock) =>
    {
        using var run = new Run(clock, enforce: true, perMinute: 40);
        var sends = Others.SelectMany(workspace => Enumerable.Range(0, 100).Select(_ => run.SendAsync(Import, workspace))).ToList();
        // The installation's own workspace asks every 0.75 s, 80 a minute, for four minutes.
        var waits = new List<TimeSpan>();
        for (var index = 0; index < 320; index++) clock.Schedule(Start + TimeSpan.FromSeconds(0.75 * index), () => sends.Add(TimedAsync()));
        async Task TimedAsync()
        {
            var asked = clock.GetUtcNow();
            await run.SendAsync(Import, Host);
            waits.Add(clock.GetUtcNow() - asked);
        }

        RunUntil(pump, clock, () => waits.Count == 320 && sends.All(send => send.IsCompleted), TimeSpan.FromMinutes(20));

        Assert.All(sends, send => Assert.True(send.IsCompletedSuccessfully));
        Assert.InRange(waits.Max(), TimeSpan.Zero, TimeSpan.FromSeconds(2));
        Assert.InRange(MostInAMinute([.. run.Sent.Where(send => send.Workspace != Host).Select(send => send.At)]), 50, 60);
        foreach (var workspace in Others) Assert.InRange(MostInAMinute([.. run.Sent.Where(send => send.Workspace == workspace).Select(send => send.At)]), 1, 40);
        Assert.InRange(MostInAMinute([.. run.Sent.Select(send => send.At)]), 100, 180);
    });

    // The product updates pass one gate in each process: a workspace that waits for its own allowance must not stand in it.
    [Fact]
    public void AWorkspaceWaitingForItsAllowanceDoesNotHoldTheProductUpdatesOfTheInstallation() => Pumped((pump, clock) =>
    {
        using var run = new Run(clock, enforce: true, perMinute: 5, updates: "enforce");
        var others = Enumerable.Range(0, 20).Select(_ => run.SendAsync(Upload, Others[0])).ToList();
        Task? own = null;
        clock.Schedule(Start + TimeSpan.FromSeconds(30), () => own = run.SendAsync(Upload, Host));

        RunUntil(pump, clock, () => own is { IsCompleted: true }, TimeSpan.FromMinutes(2));

        Assert.Equal(Start + TimeSpan.FromSeconds(30), Assert.Single(run.Sent, send => send.Workspace == Host).At);
        Assert.Contains(others, send => !send.IsCompleted);
        RunUntil(pump, clock, () => others.All(send => send.IsCompleted), TimeSpan.FromMinutes(10));
        Assert.All(others, send => Assert.True(send.IsCompletedSuccessfully));
    });

    [Fact]
    public void WhileOnlyCountingNobodyWaitsForAShareAndTheLogSaysWhoWouldHave() => Pumped((pump, clock) =>
    {
        using var run = new Run(clock, enforce: false, perMinute: 5);
        var sends = Enumerable.Range(0, 30).Select(_ => run.SendAsync(Import, Others[0])).ToList();
        pump.Drain();
        Assert.All(sends, send => Assert.True(send.IsCompletedSuccessfully));
        Assert.All(run.Sent, send => Assert.Equal(Start, send.At));
        // Once for the workspace's own allowance and once for all workspaces' together.
        Assert.Equal(2, run.Log.Count(line => line.Contains("would have waited", StringComparison.Ordinal)));
    });

    [Fact]
    public void TheInstallationsOwnWorkspaceAsksForTheCommonTokenAlone() => Pumped((pump, clock) =>
    {
        using var run = new Run(clock, enforce: true, perMinute: 5);
        var send = run.SendAsync(Import, Host);
        pump.Drain();
        Assert.True(send.IsCompletedSuccessfully);
        Assert.Equal(["hepsiburada:egress:catalog"], run.Asked);
    });

    [Theory]
    [InlineData("even", 13, 151)]
    [InlineData("burst", 48, 180)]
    public void EvenPacingSpreadsTheCatalogRequests(string pacing, int inFiveSeconds, int inAMinute) => Pumped((pump, clock) =>
    {
        using var run = new Run(clock, enforce: true, perMinute: null, pacing: pacing);
        var sends = Enumerable.Range(0, 400).Select(index => run.SendAsync(Import, index % 2 == 0 ? Host : Others[0])).ToList();
        RunUntil(pump, clock, () => sends.All(send => send.IsCompleted), TimeSpan.FromMinutes(10));
        var at = run.Sent.Select(send => send.At).ToList();
        Assert.Equal(400, at.Count);
        Assert.InRange(at.Max(from => at.Count(other => other >= from && other < from + TimeSpan.FromSeconds(5))), inFiveSeconds - 1, inFiveSeconds);
        Assert.InRange(MostInAMinute(at), 140, inAMinute);
    });

    // What runs on live: both limits at once. A bulk product update stays under its own quota and no request is lost; a read beside it goes on.
    [Fact]
    public void WithBothLimitsOnABulkUpdateStaysUnderItsQuotaAndAReadBesideItGoesOn() => Pumped((pump, clock) =>
    {
        using var run = new Run(clock, enforce: true, perMinute: null, pacing: "even", updates: "enforce");
        var uploads = Enumerable.Range(0, 300).Select(_ => run.SendAsync(Upload, Host)).ToList();
        Task? read = null;
        clock.Schedule(Start + TimeSpan.FromSeconds(30), () => read = run.SendAsync(Import, Host));
        RunUntil(pump, clock, () => read is { IsCompleted: true }, TimeSpan.FromSeconds(33));
        RunUntil(pump, clock, () => uploads.All(send => send.IsCompleted), TimeSpan.FromMinutes(10));
        Assert.All(uploads, send => Assert.True(send.IsCompletedSuccessfully));
        Assert.Equal(301, run.Sent.Count);
        Assert.InRange(MostInAMinute([.. run.Sent.Select(send => send.At)]), 80, 95);
    });

    // Three processes at a third of the rate each stay under the marketplace's limit without the shared limiter.
    [Fact]
    public void WithoutTheSharedLimiterAProcessSpacesItsRequests()
    {
        var (key, now) = ($"local:{Guid.NewGuid():N}", new DateTimeOffset(3000, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var spacing = TimeSpan.FromSeconds(2);
        Assert.Equal([TimeSpan.Zero, spacing, spacing], Enumerable.Range(0, 3).Select(_ => SharedRateLimits.TakeLocalSlot(key, spacing, now)));
        Assert.Equal(TimeSpan.Zero, SharedRateLimits.TakeLocalSlot(key, spacing, now + spacing));
        Assert.Equal(TimeSpan.Zero, SharedRateLimits.TakeLocalSlot(key + ":other", spacing, now));
    }

    // The requests that gave up leave no queue behind them.
    [Fact]
    public void WithoutTheSharedLimiterThoseWhoGaveUpKeepNobodyWaiting() => Pumped((pump, clock) =>
    {
        var (key, shape, sent) = ($"local:{Guid.NewGuid():N}", SharedRateLimits.ForSpacing(TimeSpan.FromSeconds(1)), new List<DateTimeOffset>());
        using var gone = new CancellationTokenSource();
        var given = Enumerable.Range(0, 50).Select(_ => SharedRateLimits.WaitLocallyAsync(key, shape, clock, gone.Token)).ToList();
        pump.Drain();
        gone.Cancel();
        var asked = clock.GetUtcNow();
        async Task SendAsync() { await SharedRateLimits.WaitLocallyAsync(key, shape, clock, CancellationToken.None); sent.Add(clock.GetUtcNow()); }
        var sends = Enumerable.Range(0, 3).Select(_ => SendAsync()).ToList();
        RunUntil(pump, clock, () => sends.All(send => send.IsCompleted), TimeSpan.FromMinutes(1));
        Assert.Equal([3, 6, 9], sent.Select(at => (int)Math.Round((at - asked).TotalSeconds)));
        Assert.Equal(49, given.Count(wait => wait.IsCanceled));
    });

    // A database that is away stops no request, and the next minute's requests do not ask it again.
    [Fact]
    public async Task AnAllowanceThatCannotBeReadStopsNoRequest()
    {
        var asked = 0;
        var services = new ServiceCollection();
        services.AddTestDbContext(options => { asked++; options.UseNpgsql("Host=127.0.0.1;Port=1;Database=none;Username=none;Timeout=1"); });
        await using var provider = services.BuildServiceProvider();
        // The model is built first: its time would run out the read's own, and the refused connection would never be met.
        await using (var scope = provider.CreateAsyncScope()) _ = scope.ServiceProvider.GetRequiredService<AppDbContext>().Model;
        asked = 0;
        var share = new HepsiburadaCatalogShare(provider.GetRequiredService<IServiceScopeFactory>(), new TenantQuotas(true, TimeProvider.System), TimeProvider.System);
        Assert.Empty(await share.BucketsAsync(Host, CancellationToken.None));
        Assert.Empty(await share.BucketsAsync(Host, CancellationToken.None));
        Assert.Equal(1, asked);
    }

    [Fact]
    public void TheQuotaCardNamesTheShares()
    {
        var catalog = new QuotaBucketCatalog(new(), new(), new(), new());
        Assert.Equal(("HEPSIBURADA:CATALOG_WORKSPACES", (double?)WorkspacePackageService.CatalogRequestPool, true), catalog.Describe("hepsiburada:workspaces:catalog") is { } all ? (all.Code, all.LimitPerMinute, all.Shared) : default);
        Assert.Equal(("HEPSIBURADA:CATALOG_WORKSPACE", (double?)null, false), catalog.Describe($"hepsiburada:workspace-{Host:N}:catalog") is { } own ? (own.Code, own.LimitPerMinute, own.Shared) : default);
    }

    private sealed class Share(bool enforce, int? perMinute, TimeProvider clock, ILogger<TenantQuotas> log) : HepsiburadaCatalogShare(null!, new TenantQuotas(enforce, clock, log), clock)
    {
        internal override ValueTask<int?> PerMinuteAsync(Guid workspace, CancellationToken cancellationToken) => ValueTask.FromResult(workspace == Host ? null : perMinute);
    }

    private sealed class Run : HttpMessageHandler, ISharedRateLimiter, ILogger<TenantQuotas>
    {
        private readonly TimeProvider clock;
        private readonly Buckets buckets;
        private readonly HttpMessageInvoker client;

        public Run(TimeProvider clock, bool enforce, int? perMinute, string pacing = "burst", string updates = "shadow")
        {
            (this.clock, buckets) = (clock, new Buckets(clock));
            client = new(new HepsiburadaRateLimitHandler(clock, this, null, Options.Create(new HepsiburadaOptions { CatalogPacing = pacing, ProductUpdateQuota = updates }), new Share(enforce, perMinute, clock, this)) { InnerHandler = this }, disposeHandler: false);
        }

        public List<(Guid Workspace, DateTimeOffset At)> Sent { get; } = [];
        public List<string> Asked { get; } = [];
        public List<string> Log { get; } = [];

        public async Task SendAsync(Uri uri, Guid workspace)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, uri);
            Assert.True(HepsiburadaHttpClient.ApplyAuthentication(request, new(new() { TenantId = workspace, PlatformCode = "HEPSIBURADA", Environment = "PRODUCTION", DisplayName = "Mağaza", ExternalStoreId = "1", ApiVersion = "V1.0", Status = "ACTIVE" }, uri, uri, $"store-{workspace:N}", "x")));
            using var response = await client.SendAsync(request, CancellationToken.None);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.True(request.Options.TryGetValue(HepsiburadaCatalogShare.WorkspaceKey, out var workspace));
            Sent.Add((workspace, clock.GetUtcNow()));
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
        }

        public ValueTask<TimeSpan> TryTakeAsync(string key, double capacity, double tokensPerSecond, CancellationToken cancellationToken)
        {
            Asked.Add(key);
            return buckets.TryTakeAsync(key, capacity, tokensPerSecond, cancellationToken);
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Log.Add(formatter(state, exception));
    }
}
