using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace MarketplaceHub.Infrastructure.Telemetry;

// Metrics and traces with the platform's own APIs: readable with dotnet-counters / dotnet-trace in a
// container today, and by an OpenTelemetry exporter once one is added (meter and source "MarketplaceHub").
public static class MarketplaceHubTelemetry
{
    public const string Name = "MarketplaceHub";

    public static readonly ActivitySource Source = new(Name);
    public static readonly Meter Meter = new(Name);

    public static readonly Counter<long> JobsCompleted = Meter.CreateCounter<long>(
        "marketplacehub.jobs.completed", unit: "{job}", description: "Jobs finished, by job type and outcome.");
    public static readonly Histogram<double> JobDuration = Meter.CreateHistogram<double>(
        "marketplacehub.jobs.duration", unit: "s", description: "How long a job ran, by job type and outcome.");
    // Time between a job becoming runnable and its lease: a free slot, its connection's lock group (another
    // job of the group running) or a quota backoff. Quota waits inside a running job count in jobs.duration
    // but not in marketplace.request.duration, so the two together tell lock waits from quota waits.
    public static readonly Histogram<double> JobQueueWait = Meter.CreateHistogram<double>(
        "marketplacehub.jobs.queue_wait", unit: "s", description: "How long a runnable job waited before its lease, by job type.");
    public static readonly Counter<long> JobLockContention = Meter.CreateCounter<long>(
        "marketplacehub.jobs.lock_contention", unit: "{job}", description: "Leased jobs that found their connection lock group busy, by job type, group and result.");
    // KUYRUK-10: sync policies a scheduler pass skipped because scheduling them threw (the others were still scheduled).
    public static readonly Counter<long> ScheduledPolicyFailures = Meter.CreateCounter<long>(
        "marketplacehub.scheduler.policy_failures", unit: "{policy}", description: "Sync policies skipped by a scheduler pass because scheduling them failed.");
    // Scheduler leadership (big job 4, F1): the worker holding the PostgreSQL advisory lock runs the scheduler and the upkeep loops.
    public static readonly Counter<long> SchedulerLeadershipChanges = Meter.CreateCounter<long>(
        "marketplacehub.scheduler.leadership.changes", unit: "{change}", description: "Scheduler leadership taken or lost by this worker, by event (acquired, lost).");
    // How long no worker led the scheduler, as this worker saw it when it took the lock over (an upper bound within its own polling step).
    public static readonly Histogram<double> SchedulerLeaderlessGap = Meter.CreateHistogram<double>(
        "marketplacehub.scheduler.leaderless", unit: "s", description: "How long the scheduler had no leader before this worker took the lock.");
    // KUYRUK-5: the worker's periodic maintenance loops (retention, sweep, webhook upkeep, ...), by loop and outcome.
    public static readonly Histogram<double> MaintenancePassDuration = Meter.CreateHistogram<double>(
        "marketplacehub.maintenance.pass.duration", unit: "s", description: "How long a worker maintenance pass ran, by loop and outcome.");
    public static readonly Counter<long> MaintenancePassFailures = Meter.CreateCounter<long>(
        "marketplacehub.maintenance.pass.failures", unit: "{pass}", description: "Worker maintenance passes that failed, by loop.");
    // ARC-002: the steps AppDbContext.SaveChangesAsync runs besides the write (SaveHooks.Pipeline), by step name; the count is the calls.
    public static readonly Histogram<double> SaveHookDuration = Meter.CreateHistogram<double>(
        "marketplacehub.persistence.save_hook.duration", unit: "s", description: "How long a SaveChanges hook step ran, by hook (step name).");
    // ARC-002: runs of a SaveChanges step that took longer than its budget (SaveHookPolicies), by step name.
    public static readonly Counter<long> SaveHookOverBudget = Meter.CreateCounter<long>(
        "marketplacehub.persistence.save_hook.over_budget", unit: "{run}", description: "Runs of a SaveChanges hook step that took longer than its budget, by hook (step name).");
    public static readonly Counter<long> MarketplaceRequests = Meter.CreateCounter<long>(
        "marketplacehub.marketplace.requests", unit: "{request}", description: "Requests sent to a marketplace, by client and status.");
    public static readonly Histogram<double> MarketplaceRequestDuration = Meter.CreateHistogram<double>(
        "marketplacehub.marketplace.request.duration", unit: "s", description: "Round trip of a marketplace request (after quota waits), by client and status.");
}

// Innermost handler of each marketplace client: counts the requests that really leave the server and
// times their round trip; local circuit-breaker answers and quota waits are outside it.
public sealed class MarketplaceRequestMetricsHandler(string client) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        string status = "error";
        try
        {
            var response = await base.SendAsync(request, cancellationToken);
            status = ((int)response.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return response;
        }
        catch (OperationCanceledException)
        {
            status = "cancelled";
            throw;
        }
        finally
        {
            var tags = new TagList { { "client", client }, { "method", request.Method.Method }, { "status", status } };
            MarketplaceHubTelemetry.MarketplaceRequests.Add(1, tags);
            MarketplaceHubTelemetry.MarketplaceRequestDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds, tags);
        }
    }
}
