using MarketplaceHub.Worker;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-008: one failing cleanup of the hourly job retention pass no longer skips the cleanups after it.
public sealed class MaintenanceStepsTests
{
    private static MaintenanceStep Step(string name, Func<Task> run, bool tolerated = false) => new(name, run, tolerated);

    [Fact]
    public async Task AFailingStepIsReportedByNameAndTheStepsAfterItStillRun()
    {
        var ran = new List<string>();
        var cleared = 0;
        var failure = await Assert.ThrowsAsync<MaintenanceStepsFailedException>(() => MaintenanceSteps.RunEachAsync(
            NullLogger.Instance,
            "Job retention",
            [
                Step("jobs", () => { ran.Add("jobs"); return Task.CompletedTask; }),
                Step("send-log", () => throw new InvalidOperationException("relation does not exist")),
                Step("realtime-outbox", () => { ran.Add("realtime-outbox"); return Task.CompletedTask; }),
                Step("audit-logs", async () => { await Task.Yield(); throw new TimeoutException(); }),
                Step("order-status-history", () => { ran.Add("order-status-history"); return Task.CompletedTask; }),
            ],
            () => cleared++,
            CancellationToken.None));

        Assert.Equal(["jobs", "realtime-outbox", "order-status-history"], ran);
        Assert.Equal(["send-log", "audit-logs"], failure.FailedSteps);
        Assert.Equal(2, cleared);
        Assert.Contains("2 of 5 step(s) failed: send-log, audit-logs", failure.Message);
    }

    // The send log repair keeps its earlier nature (review B7, 7 Dec 2026): its failure is logged, the pass is not failed.
    [Fact]
    public async Task ATolerantStepsFailureDoesNotFailThePass()
    {
        var ran = 0;
        var cleared = 0;
        await MaintenanceSteps.RunEachAsync(NullLogger.Instance, "Job retention",
            [Step("send-log-repair", () => throw new InvalidOperationException("x"), tolerated: true), Step("b", () => { ran++; return Task.CompletedTask; })],
            () => cleared++, CancellationToken.None);
        Assert.Equal((1, 1), (ran, cleared));
    }

    [Fact]
    public async Task APassWithoutFailuresEndsQuietly()
    {
        var ran = 0;
        await MaintenanceSteps.RunEachAsync(NullLogger.Instance, "Job retention",
            [Step("a", () => { ran++; return Task.CompletedTask; }), Step("b", () => { ran++; return Task.CompletedTask; })],
            null, CancellationToken.None);
        Assert.Equal(2, ran);
    }

    [Fact]
    public async Task StoppingTheWorkerEndsThePassAtOnce()
    {
        using var stopping = new CancellationTokenSource();
        var ran = new List<string>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MaintenanceSteps.RunEachAsync(NullLogger.Instance, "Job retention",
            [
                Step("a", () => { stopping.Cancel(); stopping.Token.ThrowIfCancellationRequested(); return Task.CompletedTask; }),
                Step("b", () => { ran.Add("b"); return Task.CompletedTask; }),
            ],
            null, stopping.Token));
        Assert.Empty(ran);
    }

    // The worker's actual pass: these 18 steps in this order, the send log repair the only tolerated one.
    [Fact]
    public void TheJobRetentionPassRunsItsEighteenStepsInOrder()
    {
        Assert.Equal(
        [
            "jobs", "webhook-inbox", "quota-usage", "effect-records", "send-log", "send-log-repair", "offer-write-shadow",
            "reconciliation-catches", "return-quarantine", "panel-notifications", "realtime-outbox", "comparisons", "reference-lists",
            "audit-logs", "ai-usage-logs", "channel-price-history", "product-change-entries", "order-status-history"
        ], MarketplaceHub.Worker.WorkerUpkeepLoops.JobRetentionSteps);
        Assert.Equal(["send-log-repair"], MarketplaceHub.Worker.WorkerUpkeepLoops.TolerantJobRetentionSteps);
    }
}
