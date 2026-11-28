namespace MarketplaceHub.Domain;

public static class JobRetryPolicy
{
    // About eight and a half minutes over the five retries, so a job outlasts a marketplace outage
    // of several minutes instead of failing for good within two.
    private static readonly TimeSpan[] DefaultRetryDelays =
    [
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(15),
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(5)
    ];

    public const int DefaultMaxAttempts = 6;
    public static readonly TimeSpan DefaultLeaseDuration = TimeSpan.FromMinutes(2);

    public static IReadOnlyList<TimeSpan> DefaultSchedule => DefaultRetryDelays;

    public static TimeSpan HeartbeatInterval(TimeSpan leaseDuration)
    {
        if (leaseDuration <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(leaseDuration));
        return TimeSpan.FromTicks(leaseDuration.Ticks / 4);
    }

    // A heartbeat that fails (a database blip) is not a lost lease: the job keeps running while its
    // lease would still be valid at the next heartbeat.
    public static bool KeepRunningAfterHeartbeatFailure(TimeSpan sinceLastRenewal, TimeSpan leaseDuration) =>
        sinceLastRenewal + HeartbeatInterval(leaseDuration) < leaseDuration;

    // Queue phase 4 (Jobs:WideRetryJitter:Enabled, shipped on): the process's setting, applied once at startup by
    // AddMarketplaceInfrastructure (API and worker). Off: the 0-20 % jitter below, as before.
    public static bool WideJitter { get; private set; } = true;

    public static void UseWideJitter(bool enabled) => WideJitter = enabled;

    public static TimeSpan DelayAfterAttempt(int attemptCount, Guid jobId) => DelayAfterAttempt(attemptCount, jobId, WideJitter);

    public static TimeSpan DelayAfterAttempt(int attemptCount, Guid jobId, bool wideJitter)
    {
        if (attemptCount <= 0) throw new ArgumentOutOfRangeException(nameof(attemptCount));
        var baseDelay = DefaultRetryDelays[Math.Min(attemptCount - 1, DefaultRetryDelays.Length - 1)];
        if (wideJitter) return WideDelay(attemptCount, baseDelay, jobId);
        var jitterPercent = JitterPercent(jobId);
        return baseDelay + TimeSpan.FromTicks(baseDelay.Ticks * jitterPercent / 100);
    }

    // Queue phase 4: jobs failing together in a marketplace outage retried within a fifth of the step (12 s for the minute
    // step) and hit the recovering marketplace as one wave. The spread is now wide, from a hash of the job id AND the
    // attempt (a job does not keep the same place in every wave):
    //   first retry   60-120 % of 5 s (3-6 s): never later than the old 6 s, so a user's job is not slower;
    //   later retries 100-200 % of the step, at most 3 minutes above it (15-30 s, 1-2 min, 2-4 min, 5-8 min). Never earlier
    //                 than the step, so the chain still outlasts an outage of the old eight and a half minutes at least,
    //                 with the same number of attempts.
    public static readonly TimeSpan MaximumWideJitter = TimeSpan.FromMinutes(3);

    private static TimeSpan WideDelay(int attemptCount, TimeSpan baseDelay, Guid jobId)
    {
        var fraction = WideJitterPermille(jobId, attemptCount);
        if (attemptCount == 1) return TimeSpan.FromTicks(baseDelay.Ticks * (600 + (fraction * 600 / 1000)) / 1000);
        var spread = baseDelay < MaximumWideJitter ? baseDelay : MaximumWideJitter;
        return baseDelay + TimeSpan.FromTicks(spread.Ticks * fraction / 1000);
    }

    // 0-999 from a hash of the whole job id and the attempt number.
    public static int WideJitterPermille(Guid jobId, int attemptCount)
    {
        var hash = 2166136261u;
        foreach (var value in jobId.ToByteArray()) hash = (hash ^ value) * 16777619u;
        foreach (var value in BitConverter.GetBytes(attemptCount)) hash = (hash ^ value) * 16777619u;
        // A final avalanche: FNV's low bits follow the last bytes too closely for adjacent attempt numbers.
        hash ^= hash >> 16; hash *= 0x7feb352du; hash ^= hash >> 15; hash *= 0x846ca68bu; hash ^= hash >> 16;
        return (int)(hash % 1000);
    }

    // 0-20 % from a hash of the whole job id. The first byte alone is part of a UUIDv7's timestamp, so jobs
    // created within the same few seconds used to get the same jitter and retried together.
    public static int JitterPercent(Guid jobId)
    {
        var hash = 2166136261u;
        foreach (var value in jobId.ToByteArray()) hash = (hash ^ value) * 16777619u;
        return (int)(hash % 21);
    }
}

public static class InvoiceDeliveryRetryPolicy
{
    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(10),
        TimeSpan.FromMinutes(30)
    ];

    public static TimeSpan DelayAfterAttempt(int attemptCount, TimeSpan? providerRetryAfter = null)
    {
        if (attemptCount <= 0) throw new ArgumentOutOfRangeException(nameof(attemptCount));

        var policyDelay = RetryDelays[Math.Min(attemptCount - 1, RetryDelays.Length - 1)];
        return providerRetryAfter is { } requested && requested > policyDelay
            ? requested
            : policyDelay;
    }
}
