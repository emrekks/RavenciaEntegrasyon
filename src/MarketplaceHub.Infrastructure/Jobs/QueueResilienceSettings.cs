using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Jobs;

// Queue phase 4 switches (28 Nov 2026), resilience. Each is on by default and written out in appsettings.json (the worker's,
// and the API's for the two the API reads too); off gives the earlier behaviour exactly. Production passes none of them through
// compose, so turning one off is a release (docs/RUNBOOK-KUYRUK-DAGITICI.md, "Kuyruk Faz 4 anahtarları").
//   Worker:Resilience:WideRetryJitter               (API + worker) retries spread wide (JobRetryPolicy.WideDelay); off = 0-20 %
//   Worker:Resilience:SharedCircuits                (API + worker) the circuit breakers' open state and half-open probe are
//                                                   shared through integration.marketplace_circuits; off = per process, in memory
//   Worker:Resilience:LeaseControlPool              (worker) heartbeats, completions and releases go over a small pool of their
//                                                   own (LeaseControlDatabase); off = the jobs' main pool
//   Worker:Resilience:ShutdownHandover              (worker) a marketplace write still running near the shutdown deadline is
//                                                   handed over (ShutdownHandover); off = it is killed, its lease expires
//   Worker:Resilience:ShutdownHandoverAfterSeconds  seconds after the shutdown began, default 25 (5..35; the host waits 40)
public sealed record QueueResilienceSettings(bool WideRetryJitter, bool SharedCircuits, bool LeaseControlPool, bool ShutdownHandover, TimeSpan ShutdownHandoverAfter)
{
    public const string WideRetryJitterKey = "Worker:Resilience:WideRetryJitter";
    public const string SharedCircuitsKey = "Worker:Resilience:SharedCircuits";
    public const string LeaseControlPoolKey = "Worker:Resilience:LeaseControlPool";
    public const string ShutdownHandoverKey = "Worker:Resilience:ShutdownHandover";
    public const string ShutdownHandoverAfterSecondsKey = "Worker:Resilience:ShutdownHandoverAfterSeconds";
    public const int DefaultShutdownHandoverAfterSeconds = 25;
    // Scan of 1 Dec 2026 (D-5): a hand-over before the lease closes (about 15 s into a stop) turns a finished write into an
    // "ambiguous" review; the setting cannot go below that.
    public const int MinimumShutdownHandoverAfterSeconds = 15;

    public static QueueResilienceSettings From(IConfiguration configuration) => new(
        configuration.GetValue(WideRetryJitterKey, true),
        configuration.GetValue(SharedCircuitsKey, true),
        configuration.GetValue(LeaseControlPoolKey, true),
        configuration.GetValue(ShutdownHandoverKey, true),
        TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue(ShutdownHandoverAfterSecondsKey, DefaultShutdownHandoverAfterSeconds), MinimumShutdownHandoverAfterSeconds, 35)));
}
