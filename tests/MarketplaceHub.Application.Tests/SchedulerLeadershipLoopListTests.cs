using System.Reflection;
using Microsoft.Extensions.Configuration;
using Xunit;
using WorkerService = MarketplaceHub.Worker.Worker;

namespace MarketplaceHub.Application.Tests;

// Big job 4, F1: which loops the scheduler leader runs, and that a loop's timing survives a restart under a changing leadership.
public sealed class SchedulerLeadershipLoopListTests
{
    // The loops every worker runs (Worker.AddSupportLoops); every other Run*Async loop of the class and of its WorkerUpkeepLoops
    // belongs to the leader.
    // The lease reaper is the leader's since the second worker work (one process counts the rows it cannot reap).
    private static readonly string[] EveryWorkerLoops = ["RunHealthWatchdogAsync", "RunJobNotificationListenerAsync", "RunDueJobWakeAsync"];

    private static readonly string[] LeaderLoops =
    [
        "RunSchedulerAsync", "RunPolicyMaintenanceAsync", "RunTenantReopeningAsync", "RunConnectionOpeningsAsync", "RunConnectedStoreCatchUpAsync", "RunTenantDeletionAsync", "RunLeaseReaperAsync", "RunJobRetentionAsync", "RunIssueRetentionAsync", "RunIssueSyncAsync", "RunWebhookUpkeepAsync",
        "RunLaneWaitAlertsAsync", "RunExternalEffectSweepAsync", "RunJobFailureAlertsAsync", "RunPushNotificationsAsync", "RunProductModelScanAsync", "RunReturnCardColumnsRepairAsync", "RunProductWarrantyRepairAsync"
    ];

    private static WorkerService NewWorker(params (string Key, string Value)[] values) =>
        QuotaAwareWorkTests.NewWorker(new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(item => item.Key, item => (string?)item.Value)).Build());

    [Fact]
    public void TheLeaderRunsEveryOneOfItsLoops()
    {
        var names = NewWorker().SchedulerLoops().Select(loop => loop.Name).ToArray();
        Assert.Equal(LeaderLoops, names);
    }

    [Fact]
    public void EveryRunLoopOfTheWorkerIsEitherTheLeadersOrOneEveryWorkerRuns()
    {
        // A new Run*Async loop that is wired in neither list would never start (or would start on every worker): this fails until it is placed.
        // The upkeep loops live in WorkerUpkeepLoops (class split W1), the scheduler's own two in SchedulerLeaderLoops (W4), the lane wait alerts, the
        // reaper and the watchdog in LaneRuntime and the two wakes in LaneWakeLoops (W6); the worker lists them as its own.
        Type[] owners = [typeof(WorkerService), typeof(MarketplaceHub.Worker.WorkerUpkeepLoops), typeof(MarketplaceHub.Worker.SchedulerLeaderLoops), typeof(MarketplaceHub.Worker.LaneRuntime),
            typeof(MarketplaceHub.Worker.LaneWakeLoops)];
        var declared = owners.SelectMany(type => type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
            .Where(method => method.Name.StartsWith("Run", StringComparison.Ordinal) && method.Name.EndsWith("Async", StringComparison.Ordinal)
                && !method.IsStatic && method.ReturnType == typeof(Task)
                && method.GetParameters() is [{ ParameterType: var only }] && only == typeof(CancellationToken)))
            .Select(method => method.Name)
            .Distinct()
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(EveryWorkerLoops.Concat(LeaderLoops).Order(StringComparer.Ordinal), declared);
    }

    // Second worker A6: the leader's progress pulse limit (SchedulerLeadership.Pulse).
    [Fact]
    public void TheProgressTimeoutIsTenMinutesByDefault_ClampedAndOffAtZero()
    {
        static TimeSpan Read(string? value) => MarketplaceHub.Worker.SchedulerLeadershipSettings.From(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Worker:Leadership:ProgressTimeoutSeconds"] = value }).Build()).ProgressTimeout;
        Assert.Equal(TimeSpan.FromMinutes(10), Read(null));
        Assert.Equal(TimeSpan.FromSeconds(60), Read("5"));
        Assert.Equal(TimeSpan.FromHours(1), Read("99999"));
        Assert.Equal(TimeSpan.Zero, Read("0"));
    }

    [Fact]
    public void SwitchedOffLoopsAreLeftOut_AndAWorkerWithoutTheSchedulerHasNone()
    {
        var reduced = NewWorker(("Worker:JobRetention:Enabled", "false"), ("Worker:IssueSync:Enabled", "false"), ("Worker:ProductModelScan:Enabled", "false"), ("Worker:Push:Enabled", "false"))
            .SchedulerLoops().Select(loop => loop.Name).ToArray();
        Assert.Equal(LeaderLoops.Except(["RunJobRetentionAsync", "RunIssueSyncAsync", "RunProductModelScanAsync", "RunPushNotificationsAsync"]), reduced);
        Assert.Empty(NewWorker(("Worker:EnableScheduler", "false")).SchedulerLoops());
    }

    [Fact]
    public void ALoopThatRanRecently_DoesNotStartItsFirstPassDelayAgain()
    {
        var now = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var memory = new MarketplaceHub.Worker.PeriodicMemory();
        var period = TimeSpan.FromMinutes(30);
        // Never seen: what the loop asks for (its first-pass delay, or none for a loop whose first pass is one period away).
        Assert.Equal(TimeSpan.FromMinutes(10), memory.Remaining("scan", TimeSpan.FromMinutes(10), period, now));
        Assert.Null(memory.Remaining("periodFirst", null, period, now));
        // Ran ten seconds ago: twenty-nine minutes fifty seconds are left of the period, not the first-pass delay again.
        memory.Record("scan", now - TimeSpan.FromSeconds(10));
        Assert.Equal(TimeSpan.FromMinutes(29) + TimeSpan.FromSeconds(50), memory.Remaining("scan", TimeSpan.FromMinutes(10), period, now));
        Assert.Equal(TimeSpan.FromMinutes(29) + TimeSpan.FromSeconds(50), memory.Remaining("scan", null, period, now));
        // Last ran longer ago than a period: it is due at once.
        memory.Record("daily", now - TimeSpan.FromHours(30));
        Assert.Equal(TimeSpan.Zero, memory.Remaining("daily", TimeSpan.FromMinutes(30), TimeSpan.FromHours(24), now));
        // A loop that is not named is never remembered.
        memory.Record("unnamed", now);
        Assert.Null(memory.Remaining("unnamed", null, period, now));
    }

    [Fact]
    public void ALoopThatNeverRan_GoesOnWithWhatIsLeftOfItsFirstWait()
    {
        var now = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var memory = new MarketplaceHub.Worker.PeriodicMemory();
        // First start: the loop's own wait. The leadership ends four minutes into a ten-minute wait; the next one waits the six that are left.
        Assert.Equal(TimeSpan.FromMinutes(10), memory.Remaining("model-scan", TimeSpan.FromMinutes(10), TimeSpan.FromHours(24), now));
        Assert.Equal(TimeSpan.FromMinutes(6), memory.Remaining("model-scan", TimeSpan.FromMinutes(10), TimeSpan.FromHours(24), now + TimeSpan.FromMinutes(4)));
        // A loop whose first pass is a period away counts the period.
        Assert.Null(memory.Remaining("reaper", null, TimeSpan.FromMinutes(5), now));
        Assert.Equal(TimeSpan.FromMinutes(1), memory.Remaining("reaper", null, TimeSpan.FromMinutes(5), now + TimeSpan.FromMinutes(4)));
        // Past its wait: due at once. Once a pass ran, the last pass counts, not the first start.
        Assert.Equal(TimeSpan.Zero, memory.Remaining("model-scan", TimeSpan.FromMinutes(10), TimeSpan.FromHours(24), now + TimeSpan.FromMinutes(30)));
        memory.Record("model-scan", now + TimeSpan.FromMinutes(31));
        Assert.Equal(TimeSpan.FromHours(24) - TimeSpan.FromMinutes(1), memory.Remaining("model-scan", TimeSpan.FromMinutes(10), TimeSpan.FromHours(24), now + TimeSpan.FromMinutes(32)));
    }

    [Fact]
    public void AWallClockThatJumps_NeverMakesALoopWaitLongerThanItsPeriodOrNegative()
    {
        var now = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var period = TimeSpan.FromMinutes(30);
        var memory = new MarketplaceHub.Worker.PeriodicMemory();
        memory.Record("scan", now);
        // The clock was set back an hour: the last pass lies in the future, the wait is capped at the period.
        Assert.Equal(period, memory.Remaining("scan", null, period, now - TimeSpan.FromHours(1)));
        // The clock jumped forward a day: due at once.
        Assert.Equal(TimeSpan.Zero, memory.Remaining("scan", null, period, now + TimeSpan.FromDays(1)));
        // The same for a loop that never ran: its first start lies in the future after a step back, the wait is capped.
        memory.Remaining("fresh", TimeSpan.FromMinutes(10), period, now);
        Assert.Equal(TimeSpan.FromMinutes(10), memory.Remaining("fresh", TimeSpan.FromMinutes(10), period, now - TimeSpan.FromHours(1)));
        Assert.Equal(TimeSpan.Zero, memory.Remaining("fresh", TimeSpan.FromMinutes(10), period, now + TimeSpan.FromDays(1)));
    }

    [Fact]
    public async Task ARestartedLoop_GoesOnFromItsLastPassInsteadOfRunningAgainOrStartingOver()
    {
        var memory = new MarketplaceHub.Worker.PeriodicMemory();
        memory.Use();
        var passes = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
        using var stopping = new CancellationTokenSource();
        Task Loop(string name, TimeSpan? first, TimeSpan period) => MarketplaceHub.Worker.WorkerPeriodic.RunPeriodicAsync(first, period,
            _ => { passes.AddOrUpdate(name, 1, (_, count) => count + 1); return Task.CompletedTask; }, _ => { }, stopping.Token, name);

        // "daily" ran a moment ago: a restart must not run it again (its period is a day).
        memory.Record("daily", DateTimeOffset.UtcNow);
        // "overdue" last ran two days ago: a restart runs it at once although its first-pass delay is ten minutes.
        memory.Record("overdue", DateTimeOffset.UtcNow - TimeSpan.FromDays(2));
        var loops = new[]
        {
            Loop("daily", TimeSpan.Zero, TimeSpan.FromDays(1)),
            Loop("overdue", TimeSpan.FromMinutes(10), TimeSpan.FromDays(1)),
            Loop("fresh", TimeSpan.Zero, TimeSpan.FromDays(1))
        };

        var until = DateTime.UtcNow.AddSeconds(20);
        while ((!passes.ContainsKey("overdue") || !passes.ContainsKey("fresh")) && DateTime.UtcNow < until) await Task.Delay(20);
        Assert.Equal(1, passes.GetValueOrDefault("overdue"));
        Assert.Equal(1, passes.GetValueOrDefault("fresh"));
        // The same time that let the other loops run through their passes: "daily" has not run.
        Assert.Equal(0, passes.GetValueOrDefault("daily"));

        await stopping.CancelAsync();
        await Task.WhenAll(loops).WaitAsync(TimeSpan.FromSeconds(10));
        // A pass that ran is remembered for the next restart.
        Assert.True(memory.Remaining("fresh", null, TimeSpan.FromDays(1), DateTimeOffset.UtcNow) > TimeSpan.FromHours(23));
    }
}
