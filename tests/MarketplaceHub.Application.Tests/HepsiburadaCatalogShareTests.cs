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
    internal static readonly Guid Host = Guid.NewGuid();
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
        Assert.InRange(MostInAMinute([.. run.Sent.Select(send => send.At)]), 60, 68);
    });

    // What the installation's own workspace leaves unused goes to those who wait, and comes back with its first request: that one never waits.
    [Fact]
    public void WhileTheInstallationAsksForNothingItsShareIsLentAndItsFirstRequestTakesItBack() => Pumped((pump, clock) =>
    {
        using var run = new Run(clock, enforce: true, perMinute: 40, pacing: "even", sharing: "on");
        var ends = Start + TimeSpan.FromMinutes(20);
        var senders = Others.SelectMany(workspace => Enumerable.Range(0, 3).Select(_ => SendOneAfterAnotherAsync(run, clock, workspace, ends))).ToList();
        var returns = Start + TimeSpan.FromMinutes(10);
        var waits = new List<TimeSpan>();
        // The installation comes back after ten minutes and asks 80 a minute for five.
        for (var index = 0; index < 400; index++) clock.Schedule(returns + TimeSpan.FromSeconds(0.75 * index), () => senders.Add(TimedAsync(run, clock, Host, waits)));

        RunUntil(pump, clock, () => clock.GetUtcNow() >= ends && senders.All(sender => sender.IsCompleted), TimeSpan.FromMinutes(30));

        List<DateTimeOffset> OfTheOthers(TimeSpan from, TimeSpan to) => [.. run.Sent.Where(send => send.Workspace != Host && send.At >= Start + from && send.At < Start + to).Select(send => send.At)];
        Assert.InRange(MostInAMinute(OfTheOthers(TimeSpan.Zero, TimeSpan.FromMinutes(10))), 100, 120);
        // Ten seconds later at the latest the others are back at their share.
        Assert.InRange(MostInAMinute(OfTheOthers(TimeSpan.FromMinutes(10.5), TimeSpan.FromMinutes(15))), 40, 60);
        Assert.Equal(400, waits.Count);
        Assert.InRange(waits.Max(), TimeSpan.Zero, TimeSpan.FromSeconds(3));
        Assert.InRange(MostInAMinute([.. run.Sent.Select(send => send.At)]), 100, 151);
        // Quiet again for three minutes: lent again.
        Assert.InRange(MostInAMinute(OfTheOthers(TimeSpan.FromMinutes(18.5), TimeSpan.FromMinutes(20))), 90, 120);
    });

    // A refusal says the real quota is lower than the documented one: everybody asks at half the pace for half an hour, then as before.
    [Fact]
    public void AfterARefusalOfTheQuotaTheAddressAsksAtHalfItsPaceForHalfAnHour() => Pumped((pump, clock) =>
    {
        using var run = new Run(clock, enforce: true, perMinute: null, pacing: "even", sharing: "on");
        var ends = Start + TimeSpan.FromMinutes(50);
        clock.Schedule(Start + TimeSpan.FromMinutes(5), () => run.RefuseNext = true);
        var senders = Enumerable.Range(0, 5).Select(_ => SendOneAfterAnotherAsync(run, clock, Host, ends)).ToList();

        RunUntil(pump, clock, () => clock.GetUtcNow() >= ends && senders.All(sender => sender.IsCompleted), TimeSpan.FromMinutes(60));

        int Most(double from, double to) => MostInAMinute([.. run.Sent.Where(send => send.At >= Start + TimeSpan.FromMinutes(from) && send.At < Start + TimeSpan.FromMinutes(to)).Select(send => send.At)]);
        Assert.InRange(Most(0, 5), 145, 151);
        Assert.InRange(Most(5.5, 34.5), 70, 76);
        Assert.InRange(Most(36, 50), 145, 151);
    });

    // How many workspaces the one address serves: fifty very busy ones (each 50 catalog requests an hour, ten hours a day: some ninety products
    // created) while the installation's own shop asks 80 a minute without a pause. Nobody waits long and nothing piles up. (As the worker waits,
    // first come first served: HepsiburadaCatalogLinesTests.)
    [Fact]
    public void FiftyVeryBusyWorkspacesFitBesideAnInstallationThatNeverPauses() => FiftyWorkspaces(ownLongest: null);

    internal static void FiftyWorkspaces(TimeSpan? ownLongest) => Pumped((pump, clock) =>
    {
        using var run = new Run(clock, enforce: true, perMinute: 20, pacing: "even", sharing: "on");
        var (own, others, sends) = (new List<TimeSpan>(), new List<TimeSpan>(), new List<Task>());
        for (var index = 0; index < 4800; index++) clock.Schedule(Start + TimeSpan.FromSeconds(0.75 * index), () => sends.Add(TimedAsync(run, clock, Host, own)));
        // Each creates a product (six requests, one after another) every seven minutes or so.
        var random = new Random(20261230);
        foreach (var workspace in Enumerable.Range(0, 50).Select(_ => Guid.NewGuid()))
            for (var product = 0; product < 8; product++)
                clock.Schedule(Start + TimeSpan.FromMinutes((7.5 * product) + (7.5 * random.NextDouble())), () => sends.Add(ProductAsync(workspace)));
        async Task ProductAsync(Guid workspace) { for (var request = 0; request < 6; request++) await TimedAsync(run, clock, workspace, others); }

        RunUntil(pump, clock, () => own.Count == 4800 && others.Count == 2400, TimeSpan.FromMinutes(75));

        Assert.Equal((4800, 2400), (own.Count, others.Count));
        Assert.All(sends, send => Assert.True(send.IsCompletedSuccessfully));
        Assert.InRange(MostInAMinute([.. run.Sent.Select(send => send.At)]), 100, 151);
        Assert.InRange(own.Order().ElementAt(own.Count * 95 / 100), TimeSpan.Zero, TimeSpan.FromSeconds(3));
        if (ownLongest is { } longest) Assert.InRange(own.Max(), TimeSpan.Zero, longest);
        Assert.InRange(others.Order().ElementAt(others.Count * 95 / 100), TimeSpan.Zero, TimeSpan.FromSeconds(20));
        Assert.InRange(run.Sent.Max(send => send.At) - Start, TimeSpan.FromMinutes(55), TimeSpan.FromMinutes(63));
    });

    [Fact]
    public void WithSharingOffNothingIsMarkedAndNothingIsLent() => Pumped((pump, clock) =>
    {
        using var run = new Run(clock, enforce: true, perMinute: 40, pacing: "even");
        var ends = Start + TimeSpan.FromMinutes(5);
        run.RefuseNext = true;
        var senders = Others.Select(workspace => SendOneAfterAnotherAsync(run, clock, workspace, ends)).ToList();
        RunUntil(pump, clock, () => clock.GetUtcNow() >= ends && senders.All(sender => sender.IsCompleted), TimeSpan.FromMinutes(10));
        // The installation asks for nothing, and still the others keep to their own share.
        Assert.InRange(MostInAMinute([.. run.Sent.Select(send => send.At)]), 40, 60);
        Assert.DoesNotContain(run.Asked, key => key is HepsiburadaAddress.OwnAskedKey or HepsiburadaAddress.RefusedKey);
    });

    // Everything that can come together in one minute, whichever moment it is counted from: the tokens of it, what six processes had on its way
    // before (HepsiburadaCatalogPlaces; of an update also the one that waits for its catalog token), and what processes that lost the shared limiter
    // send beside it. The address stays under both documented quotas.
    [Fact]
    public void NothingTogetherEverReachesTheDocumentedQuotas()
    {
        const int processes = 6;
        static int Within(TimeSpan time, TimeSpan spacing) => 1 + (int)Math.Floor(time / spacing);
        static int Beside(TimeSpan spacing) => processes * (int)Math.Ceiling(TimeSpan.FromMinutes(1) / spacing);
        var minute = TimeSpan.FromMinutes(1);
        Assert.Equal(151, Within(minute, HepsiburadaRateLimitHandler.CatalogEvenSpacing));
        Assert.Equal(67, Within(minute, HepsiburadaRateLimitHandler.ProductUpdateEvenSpacing));
        Assert.Equal(175, Within(minute, HepsiburadaRateLimitHandler.CatalogEvenSpacing) + processes * HepsiburadaCatalogPlaces.AtOnce + Beside(HepsiburadaRateLimitHandler.CatalogFallbackSpacing));
        Assert.Equal(97, Within(minute, HepsiburadaRateLimitHandler.ProductUpdateEvenSpacing) + processes * (1 + HepsiburadaCatalogPlaces.AtOnce) + Beside(HepsiburadaRateLimitHandler.ProductUpdateFallbackSpacing));
    }

    // The way to Hepsiburada is blocked for half a minute and then lets everything through at once, while six processes have work without end.
    // Without the places what was held up arrives on top of the next minute's.
    [Theory]
    [InlineData(true, 0, 151, 175)]
    [InlineData(true, 1, 151, 175)]
    [InlineData(true, 3, 151, 175)]
    [InlineData(true, 6, 151, 175)]
    [InlineData(false, 0, 181, 300)]
    public void WhatABlockedWayHoldsUpNeverArrivesOnTopOfAFullMinute(bool withPlaces, int latency, int least, int most) => Pumped((pump, clock) =>
    {
        SharedRateLimits.ForgetLocalSlots();
        var ends = Start + TimeSpan.FromMinutes(5);
        using var run = new Run(clock, enforce: true, perMinute: 40, pacing: "even", updates: "enforce", sharing: "on", processes: 6, places: withPlaces) { Latency = TimeSpan.FromSeconds(latency), Blocked = (Start + TimeSpan.FromMinutes(2), Start + TimeSpan.FromMinutes(2.5)) };
        var senders = Enumerable.Range(0, 120).Select(job => SendOneAfterAnotherAsync(run, clock, job % 4 == 0 ? Others[job % 3] : Host, ends, job % 6)).ToList();
        RunUntil(pump, clock, () => senders.All(sender => sender.IsCompleted), TimeSpan.FromMinutes(20));
        Assert.All(senders, sender => Assert.True(sender.IsCompletedSuccessfully));
        Assert.InRange(MostInAMinute([.. run.Sent.Select(send => send.At)]), least, most);
        // Afterwards the address is used as before.
        Assert.InRange(run.Sent.Count(send => send.At >= Start + TimeSpan.FromMinutes(3.5) && send.At < Start + TimeSpan.FromMinutes(4.5)), 140, 151);
    });

    // Sent, and given up without an answer: it may still arrive, so its place stays taken for a minute. One that gives up earlier leaves nothing behind.
    [Fact]
    public void ARequestGivenUpKeepsItsPlaceForAMinute() => Pumped((pump, clock) =>
    {
        using var run = new Run(clock, enforce: true, perMinute: 40, pacing: "even", sharing: "on") { Blocked = (Start, Start + TimeSpan.FromSeconds(30)) };
        using var givesUp = new CancellationTokenSource();
        var given = Enumerable.Range(0, 5).Select(_ => run.SendAsync(Import, Host, giveUp: givesUp.Token)).ToList();
        clock.Schedule(Start + TimeSpan.FromSeconds(20), givesUp.Cancel);
        Task? next = null;
        clock.Schedule(Start + TimeSpan.FromSeconds(31), () => next = run.SendAsync(Import, Host));
        RunUntil(pump, clock, () => next is { IsCompleted: true }, TimeSpan.FromMinutes(5));
        Assert.All(given, send => Assert.True(send.IsCanceled));
        Assert.Equal(Start + TimeSpan.FromSeconds(80), Assert.Single(run.Sent).At);
    });

    // Answers take ten seconds: twenty jobs of others keep two of the process's places, and the installation's requests one after another find the third.
    [Fact]
    public void SlowAnswersToTheOthersLeaveTheInstallationsRequestsAWay() => Pumped((pump, clock) =>
    {
        var ends = Start + TimeSpan.FromMinutes(5);
        using var run = new Run(clock, enforce: true, perMinute: 40, pacing: "even", sharing: "on") { Latency = TimeSpan.FromSeconds(10) };
        var senders = Enumerable.Range(0, 20).Select(job => SendOneAfterAnotherAsync(run, clock, Others[job % 3], ends)).ToList();
        var own = new List<TimeSpan>();
        for (var index = 0; index < 12; index++) clock.Schedule(Start + TimeSpan.FromSeconds(30 + (20 * index)), () => senders.Add(TimedAsync(run, clock, Host, own)));
        RunUntil(pump, clock, () => clock.GetUtcNow() >= ends && senders.All(sender => sender.IsCompleted), TimeSpan.FromMinutes(15));
        Assert.Equal(12, own.Count);
        Assert.InRange(own.Max(), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(11.5));
        Assert.All(senders, sender => Assert.True(sender.IsCompletedSuccessfully));
    });

    // Nor do their requests that are given up without an answer, one after another.
    [Fact]
    public void RequestsOfTheOthersThatTimeOutLeaveTheInstallationsRequestsAWay() => Pumped((pump, clock) =>
    {
        var ends = Start + TimeSpan.FromMinutes(5);
        using var run = new Run(clock, enforce: true, perMinute: 40, pacing: "even", sharing: "on") { Blocked = (Start, ends), BlocksOnly = workspace => workspace != Host };
        async Task OtherAsync(Guid workspace)
        {
            while (clock.GetUtcNow() < ends)
            {
                using var givesUp = new CancellationTokenSource(TimeSpan.FromSeconds(30), clock);
                try { await run.SendAsync(Import, workspace, giveUp: givesUp.Token); }
                catch (OperationCanceledException) { }
            }
        }
        var senders = Enumerable.Range(0, 12).Select(job => OtherAsync(Others[job % 3])).ToList();
        var own = new List<TimeSpan>();
        for (var index = 0; index < 25; index++) clock.Schedule(Start + TimeSpan.FromSeconds(10 + (10 * index)), () => senders.Add(TimedAsync(run, clock, Host, own)));
        RunUntil(pump, clock, () => clock.GetUtcNow() >= ends && senders.All(sender => sender.IsCompleted), TimeSpan.FromMinutes(15));
        Assert.Equal(25, own.Count);
        Assert.InRange(own.Max(), TimeSpan.Zero, TimeSpan.FromSeconds(1.5));
    });

    // The shared limiter fails for two seconds while requests wait: they go on with it when it is back, not after places taken meanwhile.
    [Fact]
    public void AShortFailureOfTheSharedLimiterHoldsNobodyBackAfterwards() => Pumped((pump, clock) =>
    {
        SharedRateLimits.ForgetLocalSlots();
        using var run = new Run(clock, enforce: true, perMinute: 40, pacing: "even", updates: "enforce", sharing: "on") { Down = (Start + TimeSpan.FromSeconds(1), Start + TimeSpan.FromSeconds(3)) };
        var sends = Enumerable.Range(0, 20).Select(_ => run.SendAsync(Import, Host)).ToList();
        clock.Schedule(Start + TimeSpan.FromSeconds(2), () => sends.AddRange([run.SendAsync(Import, Host), run.SendAsync(Upload, Host), run.SendAsync(Upload, Host), run.SendAsync(Import, Others[0])]));
        RunUntil(pump, clock, () => sends.Count == 24 && sends.All(send => send.IsCompleted), TimeSpan.FromMinutes(5));
        Assert.All(sends, send => Assert.True(send.IsCompletedSuccessfully));
        Assert.InRange(run.Sent.Max(send => send.At), Start, Start + TimeSpan.FromSeconds(25));
    });

    // It stays away: the process keeps its spacing, a crowd of others leaves the installation's own every second place, and updates leave a minute apart.
    [Fact]
    public void WhileTheSharedLimiterIsAwayTheInstallationsRequestsFindTheirPlaceBesideACrowd() => Pumped((pump, clock) =>
    {
        SharedRateLimits.ForgetLocalSlots();
        var ends = Start + TimeSpan.FromMinutes(10);
        using var run = new Run(clock, enforce: true, perMinute: 40, pacing: "even", updates: "enforce", sharing: "on") { Down = (Start, ends) };
        var others = Others.SelectMany(workspace => Enumerable.Range(0, 12).Select(_ => run.SendAsync(Import, workspace))).ToList();
        var (own, sends) = (new List<TimeSpan>(), new List<Task>());
        for (var index = 0; index < 3; index++) clock.Schedule(Start + TimeSpan.FromMinutes(1 + 3 * index), () => sends.AddRange([TimedAsync(run, clock, Host, own), run.SendAsync(Upload, Host)]));

        RunUntil(pump, clock, () => clock.GetUtcNow() >= ends, TimeSpan.FromMinutes(11));
        Assert.InRange(MostInAMinute([.. run.Sent.Select(send => send.At).Where(at => at < ends)]), 1, 2);
        Assert.Equal(3, own.Count);
        Assert.InRange(own.Max(), TimeSpan.Zero, TimeSpan.FromMinutes(2));
        var updates = run.Updates.Where(at => at < ends).ToList();
        Assert.InRange(updates.Count, 2, 3);
        Assert.All(updates.Zip(updates.Skip(1)), pair => Assert.True(pair.Second - pair.First >= HepsiburadaRateLimitHandler.ProductUpdateFallbackSpacing));

        RunUntil(pump, clock, () => others.All(send => send.IsCompleted) && sends.All(send => send.IsCompleted), TimeSpan.FromMinutes(20));
        Assert.All(others.Concat(sends), send => Assert.True(send.IsCompletedSuccessfully));
    });

    // One job: each request after the answer to the one before.
    internal static async Task SendOneAfterAnotherAsync(Run run, TimeProvider clock, Guid workspace, DateTimeOffset ends, int process = 0)
    {
        while (clock.GetUtcNow() < ends) await run.SendAsync(Import, workspace, process);
    }

    private static async Task TimedAsync(Run run, TimeProvider clock, Guid workspace, List<TimeSpan> waits)
    {
        var asked = clock.GetUtcNow();
        await run.SendAsync(Import, workspace);
        waits.Add(clock.GetUtcNow() - asked);
    }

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
        Assert.Equal(default, await share.PlaceAsync(Host, CancellationToken.None));
        Assert.Equal(default, await share.PlaceAsync(Host, CancellationToken.None));
        Assert.Equal(1, asked);
    }

    [Fact]
    public void TheQuotaCardNamesTheShares()
    {
        var catalog = new QuotaBucketCatalog(new(), new(), new(), new());
        Assert.Equal(("HEPSIBURADA:CATALOG_WORKSPACES", (double?)WorkspacePackageService.CatalogRequestPool, true), catalog.Describe("hepsiburada:workspaces:catalog") is { } all ? (all.Code, all.LimitPerMinute, all.Shared) : default);
        // While the installation's unused share may be lent the most they take is twice as much.
        var lent = new QuotaBucketCatalog(new(), new(), new(), new(), new() { CatalogSharing = "on" });
        Assert.Equal(2d * WorkspacePackageService.CatalogRequestPool, lent.Describe("hepsiburada:workspaces:catalog")?.LimitPerMinute);
        Assert.Equal(("HEPSIBURADA:CATALOG_WORKSPACE", (double?)null, false), catalog.Describe($"hepsiburada:workspace-{Host:N}:catalog") is { } own ? (own.Code, own.LimitPerMinute, own.Shared) : default);
    }

    private sealed class Share(bool enforce, int? perMinute, TimeProvider clock, ILogger<TenantQuotas> log) : HepsiburadaCatalogShare(null!, new TenantQuotas(enforce, clock, log), clock)
    {
        internal override ValueTask<Place> PlaceAsync(Guid workspace, CancellationToken cancellationToken) => ValueTask.FromResult(new Place(workspace == Host ? null : perMinute, IsOwn: workspace == Host));
    }

    // Elapsed time passes on the simulated clock too.
    private sealed class Stamps(TimeProvider clock) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => clock.GetUtcNow();
        public override long GetTimestamp() => GetUtcNow().UtcTicks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    }

    // The marks as the limiter's own counts would show them.
    private sealed class Address(Run run, string sharing, TimeProvider clock) : HepsiburadaAddress(null!, Options.Create(new HepsiburadaOptions { CatalogSharing = sharing }), new Stamps(clock))
    {
        internal override Task<State> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(new State(Lately(OwnAskedKey, QuietAfter), Lately(RefusedKey, SlowFor)));

        private bool Lately(string key, TimeSpan time) => run.AskedAt.TryGetValue(key, out var at) && run.Now - at <= time;
    }

    internal sealed class Run : HttpMessageHandler, ISharedRateLimiter, ILogger<TenantQuotas>
    {
        private readonly TimeProvider clock;
        private readonly Buckets buckets;
        private readonly HttpMessageInvoker[] clients;

        public Run(TimeProvider clock, bool enforce, int? perMinute, string pacing = "burst", string updates = "shadow", string sharing = "off", int processes = 1, bool places = true)
        {
            (this.clock, buckets) = (clock, new Buckets(clock));
            clients = [.. Enumerable.Range(0, processes).Select(_ => new HttpMessageInvoker(new HepsiburadaRateLimitHandler(clock, this, null, Options.Create(new HepsiburadaOptions { CatalogPacing = pacing, ProductUpdateQuota = updates }), new Share(enforce, perMinute, clock, this),
                new Address(this, sharing, clock), places ? new HepsiburadaCatalogPlaces(clock) : null)
            { InnerHandler = new MarketplaceRedirectHandler(this) }, disposeHandler: false))];
        }

        public List<(Guid Workspace, DateTimeOffset At)> Sent { get; } = [];
        public List<DateTimeOffset> Updates { get; } = [];
        public List<string> Asked { get; } = [];
        public Dictionary<string, DateTimeOffset> AskedAt { get; } = [];
        public List<string> Log { get; } = [];
        public bool RefuseNext { get; set; }
        public DateTimeOffset Now => clock.GetUtcNow();
        private const string MovedTo = "/product/moved";
        // The shared limiter cannot be reached from the first to the second.
        public (DateTimeOffset From, DateTimeOffset To)? Down { get; init; }

        // How long an answer takes.
        public TimeSpan Latency { get; init; }
        // What is sent meanwhile arrives at its end.
        public (DateTimeOffset From, DateTimeOffset To)? Blocked { get; init; }
        public Func<Guid, bool> BlocksOnly { get; init; } = _ => true;

        // The catalog reads that are answered with a redirect to another address of the catalog.
        public bool Moves { get; init; }

        public async Task SendAsync(Uri uri, Guid workspace, int process = 0, HttpMethod? method = null, CancellationToken giveUp = default)
        {
            using var request = new HttpRequestMessage(method ?? HttpMethod.Post, uri);
            Assert.True(HepsiburadaHttpClient.ApplyAuthentication(request, new(new() { TenantId = workspace, PlatformCode = "HEPSIBURADA", Environment = "PRODUCTION", DisplayName = "Mağaza", ExternalStoreId = "1", ApiVersion = "V1.0", Status = "ACTIVE" }, uri, uri, $"store-{workspace:N}", "x")));
            using var response = await clients[process].SendAsync(request, giveUp);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var moved = request.RequestUri!.AbsolutePath == MovedTo;
            Assert.True(request.Options.TryGetValue(HepsiburadaCatalogShare.WorkspaceKey, out var workspace) || moved);
            if (Blocked is { } blocked && BlocksOnly(workspace) && Now >= blocked.From && Now < blocked.To) await Task.Delay(blocked.To - Now, clock, cancellationToken);
            Sent.Add((workspace, clock.GetUtcNow()));
            if (Latency > TimeSpan.Zero) await Task.Delay(Latency, clock, cancellationToken);
            if (request.RequestUri == Upload) Updates.Add(clock.GetUtcNow());
            var refused = RefuseNext;
            RefuseNext = false;
            if (Moves && !moved && request.Method == HttpMethod.Get) return new HttpResponseMessage(System.Net.HttpStatusCode.Redirect) { Headers = { Location = new(MovedTo, UriKind.Relative) } };
            return new HttpResponseMessage(refused ? System.Net.HttpStatusCode.TooManyRequests : System.Net.HttpStatusCode.OK);
        }

        public ValueTask<TimeSpan> TryTakeAsync(string key, double capacity, double tokensPerSecond, CancellationToken cancellationToken)
        {
            if (Down is { } down && Now >= down.From && Now < down.To) throw new InvalidOperationException("database down");
            Asked.Add(key);
            AskedAt[key] = clock.GetUtcNow();
            return buckets.TryTakeAsync(key, capacity, tokensPerSecond, cancellationToken);
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Log.Add(formatter(state, exception));
    }
}
