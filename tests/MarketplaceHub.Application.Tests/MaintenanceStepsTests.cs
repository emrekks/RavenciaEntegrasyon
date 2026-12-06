using MarketplaceHub.Worker;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-008: one failing cleanup of the hourly job retention pass no longer skips the cleanups after it.
public sealed class MaintenanceStepsTests
{
    [Fact]
    public async Task AFailingStepIsReportedAndTheStepsAfterItStillRun()
    {
        var ran = new List<string>();
        var cleared = 0;
        var failure = await Assert.ThrowsAsync<MaintenanceStepsFailedException>(() => MaintenanceSteps.RunEachAsync(
            NullLogger.Instance,
            "Job retention",
            [
                ("jobs", () => { ran.Add("jobs"); return Task.CompletedTask; }),
                ("send-log", () => throw new InvalidOperationException("relation does not exist")),
                ("realtime-outbox", () => { ran.Add("realtime-outbox"); return Task.CompletedTask; }),
                ("audit-logs", async () => { await Task.Yield(); throw new TimeoutException(); }),
                ("order-status-history", () => { ran.Add("order-status-history"); return Task.CompletedTask; }),
            ],
            () => cleared++,
            CancellationToken.None));

        Assert.Equal(["jobs", "realtime-outbox", "order-status-history"], ran);
        Assert.Equal(["send-log", "audit-logs"], failure.FailedSteps);
        Assert.Equal(2, cleared);
        Assert.Contains("2 of 5 step(s) failed", failure.Message);
    }

    [Fact]
    public async Task APassWithoutFailuresEndsQuietly()
    {
        var ran = 0;
        await MaintenanceSteps.RunEachAsync(NullLogger.Instance, "Job retention",
            [("a", () => { ran++; return Task.CompletedTask; }), ("b", () => { ran++; return Task.CompletedTask; })],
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
                ("a", () => { stopping.Cancel(); stopping.Token.ThrowIfCancellationRequested(); return Task.CompletedTask; }),
                ("b", () => { ran.Add("b"); return Task.CompletedTask; }),
            ],
            null, stopping.Token));
        Assert.Empty(ran);
    }
}
