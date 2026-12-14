using System.Collections.Concurrent;
using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using WorkerService = MarketplaceHub.Worker.Worker;

namespace MarketplaceHub.Application.Tests;

// The classes of class splits W5 and W6 on their own: the lane runtime runs a leased job through the run it is handed (no runner,
// no Worker), the runner writes its park and its run end into the one lane runtime the lanes lease with, and the lane wakes read
// the lane runtime's current wake router and end cleanly at the stop.
[Collection(ProcessWideQueueStateCollection.Name)]
public sealed class LaneRuntimeTests
{
    private const string Unreachable = "Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Maximum Pool Size=5;Timeout=1;Command Timeout=1";

    [Fact]
    public async Task TheLanesRunALeasedJobThroughTheRunTheyAreHanded_InTheSlotThatLeasedIt()
    {
        var given = 0;
        var job = new LeasedJob(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), MarketplaceJobTypes.N11OrderSync, "{}", "corr", "token", TimeSpan.Zero, 0, "orders");
        var leases = new ScriptedLeases { Lease = call => call.AttemptStart?.Lane == "hot" && Interlocked.Exchange(ref given, 1) == 0 ? job : null };
        var parts = NewParts(leases, ("Worker:LaneModel", "legacy"));
        var ran = new ConcurrentQueue<(LeasedJob Job, string? Lane, bool Stopping)>();
        var ranOnce = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stopping = new CancellationTokenSource();
        var loops = new List<Task>();

        await parts.Lanes.StartLanesAsync(loops, (leased, token, lane) =>
        {
            ran.Enqueue((leased, lane, token.IsCancellationRequested));
            ranOnce.TrySetResult();
            return Task.CompletedTask;
        }, stopping.Token);
        await ranOnce.Task;
        await stopping.CancelAsync();
        // A slot stopped in its idle wait ends cancelled, one stopped in its poll ends normally: only that every loop ends is pinned.
        await Task.WhenAll(loops).ContinueWith(_ => { }, TaskScheduler.Default).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.All(loops, loop => Assert.True(loop.IsCompleted));

        var run = Assert.Single(ran);
        Assert.Same(job, run.Job);
        Assert.Matches("^hot#[123]$", run.Lane);
        Assert.False(run.Stopping);
        // Each lane of the legacy model started its own slots, one loop each.
        Assert.Equal(WorkerLanes.All(2).Sum(lane => lane.DefaultSlots), loops.Count);
        Assert.Empty(leases.Completed);
    }

    [Fact]
    public async Task TheRunnerWritesItsParkAndItsRunEndIntoTheLaneRuntimeTheLanesLeaseWith()
    {
        var leases = new ScriptedLeases();
        var parts = NewParts(leases, ("Worker:QuotaAwareWork:Enabled", "true"));
        var job = new LeasedJob(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), MarketplaceJobTypes.N11OrderSync, "{}", "corr", "token", LockGroup: "orders");

        await parts.Runner.ExecuteLeasedJobAsync(job, CancellationToken.None);

        Assert.Equal(["complete"], leases.Calls);
        Assert.Equal(1, parts.Lanes.WaitLedger.RunEndCount);
        // The park the lane runtime keeps is the one the next lease skips.
        Assert.True(parts.Lanes.QuotaParkingForTests.Park(job.Id, DateTimeOffset.UtcNow.AddMinutes(1)));
        Assert.Equal(1, parts.Lanes.ParksOf(job.Id));
        var lease = await parts.Lanes.LeaseNextAsync(null, null, CancellationToken.None);
        Assert.Null(lease);
        Assert.Contains(job.Id, Assert.Single(leases.Leases).QuotaPark!.JobIds);
    }

    [Fact]
    public async Task TheWakesReadTheLaneRuntimesWakeRouter_AndTheListenerEndsAtTheStop()
    {
        var log = new WorkerLogLines();
        var parts = NewParts(new ScriptedLeases(), log, ("Worker:LaneModel", "legacy"));
        var before = parts.Lanes.WakeRouter;
        using var stopping = new CancellationTokenSource();
        var loops = new List<Task>();
        await parts.Lanes.StartLanesAsync(loops, (_, _, _) => Task.CompletedTask, stopping.Token);
        Assert.NotSame(before, parts.Lanes.WakeRouter);

        var listener = parts.Wakes.RunJobNotificationListenerAsync(stopping.Token);
        await log.WhenLogged(message => message == "Job notification listener failed; lanes keep polling while it reconnects");
        await stopping.CancelAsync();
        await listener.WaitAsync(TimeSpan.FromSeconds(60));
        await Task.WhenAll(loops).ContinueWith(_ => { }, TaskScheduler.Default).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.True(listener.IsCompletedSuccessfully);
    }

    // The Worker checks the single-job settings (read once, by the lane runtime) before anything starts.
    [Theory]
    [InlineData("not-a-job-id", null, "false", "Worker:SingleJobId must be a valid job identifier.")]
    [InlineData(null, MarketplaceJobTypes.ProductApprovalReconcile, "false", "Worker:SingleJobType can only be used together with Worker:SingleJobId.")]
    [InlineData("00000000-0000-0000-0000-000000000001", MarketplaceJobTypes.ProductApprovalReconcile, "true",
        "Single-job mode requires the scheduler disabled and the product approval reconciliation job type.")]
    [InlineData("00000000-0000-0000-0000-000000000001", MarketplaceJobTypes.OrderSync, "false",
        "Single-job mode requires the scheduler disabled and the product approval reconciliation job type.")]
    public async Task AWrongSingleJobSettingStopsTheWorkerBeforeAnythingStarts(string? id, string? type, string scheduler, string message)
    {
        var leases = new ScriptedLeases();
        var log = new WorkerLogLines();
        List<(string, string)> values = [("Worker:EnableScheduler", scheduler)];
        if (id is not null) values.Add(("Worker:SingleJobId", id));
        if (type is not null) values.Add(("Worker:SingleJobType", type));
        var parts = NewParts(leases, log, [.. values]);

        await parts.Worker.StartAsync(CancellationToken.None);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => parts.Worker.ExecuteTask!);

        Assert.Equal(message, failure.Message);
        Assert.Empty(leases.Calls);
        Assert.Empty(log.Lines);
    }

    // Single-job mode: the one job is leased by its id, nothing of the lanes starts, and the host is stopped after it.
    [Fact]
    public async Task SingleJobModeLeasesItsJobByIdAndStopsTheHost()
    {
        var id = Guid.NewGuid();
        var leases = new ScriptedLeases();
        var log = new WorkerLogLines();
        var lifetime = new CountingWorkerLifetime();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Unreachable).Options;
        var services = new ServiceCollection().AddScoped(_ => new AppDbContext(options)).AddSingleton<IJobLeaseService>(leases).BuildServiceProvider();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Worker:HealthFile"] = Path.Combine(Path.GetTempPath(), $"mh-lane-runtime-{Guid.NewGuid():N}"),
            ["Worker:EnableScheduler"] = "false",
            ["Worker:SingleJobId"] = $" {id} ",
            ["Worker:SingleJobType"] = MarketplaceJobTypes.ProductApprovalReconcile,
        }).Build();
        var worker = WorkerGraph.Create(services.GetRequiredService<IServiceScopeFactory>(), log, configuration, lifetime);

        await worker.StartAsync(CancellationToken.None);
        await worker.ExecuteTask!;

        Assert.Equal(["lease"], leases.Calls);
        var call = Assert.Single(leases.Leases);
        Assert.Equal((id, MarketplaceJobTypes.ProductApprovalReconcile), (call.OnlyJobId, call.OnlyJobType));
        Assert.Equal([$"Single approval reconciliation job {id} was not available to lease"], log.Messages);
        Assert.Equal(1, lifetime.Stops);
    }

    private static WorkerGraph.Parts NewParts(ScriptedLeases leases, params (string Key, string Value)[] values) => NewParts(leases, new WorkerLogLines(), values);

    private static WorkerGraph.Parts NewParts(ScriptedLeases leases, ILogger<WorkerService> log, params (string Key, string Value)[] values)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Unreachable).Options;
        var services = new ServiceCollection()
            .AddScoped(_ => new AppDbContext(options))
            .AddSingleton<IJobLeaseService>(leases)
            .AddSingleton<IMarketplaceJobProcessor>(new ScriptedProcessor(_ => Task.FromResult(JobExecutionResult.Success())))
            .BuildServiceProvider();
        var settings = new Dictionary<string, string?>
        {
            ["Worker:HealthFile"] = Path.Combine(Path.GetTempPath(), $"mh-lane-runtime-{Guid.NewGuid():N}"),
        };
        foreach (var (key, value) in values) settings[key] = value;
        return WorkerGraph.CreateParts(services.GetRequiredService<IServiceScopeFactory>(), log, new ConfigurationBuilder().AddInMemoryCollection(settings).Build(), new CountingWorkerLifetime());
    }
}
