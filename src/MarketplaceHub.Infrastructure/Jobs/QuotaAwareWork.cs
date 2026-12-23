using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Adapters;
using Microsoft.Extensions.Configuration;

namespace MarketplaceHub.Infrastructure.Jobs;

// Queue phase 3 (28 Nov 2026), quota-aware work. One switch (Worker:QuotaAwareWork:Enabled; read by the worker only, the API
// never runs queued work) turns on three things; off, every one of them is the earlier behaviour:
//   1. Release (QuotaParkDecision, QuotaParking): a just leased job whose quota bucket would keep it waiting in its slot for
//      ReleaseAfter or longer is handed back before its run starts (JobLeaseService.ParkForQuotaAsync: no attempt spent, no
//      backoff, nothing recorded as a failure, its AvailableAt kept) and parked until its token is expected. Nothing of the
//      run has happened then: no lock, no marketplace request, no database write of the processor. Writes, user actions and
//      a job runnable for MaximumPark already are never parked; a wait that only shows once the run has started stays in its
//      slot (the run is never cut off).
//   2. Order (QuotaLines): the requests of this process waiting for one bucket queue for its token, foreground before
//      background, first come first served within each; only the first in line asks the database, the others wait for their
//      turn (before, every waiter woke at the bucket's next token and asked, and one of them won).
//   3. Headroom (QuotaBackgroundShare): background requests of a near-limit bucket may use at most its share of the bucket
//      (a bucket of the same shape scaled by the share, in front of the shared one), so a new-order read or a user action
//      always finds the rest. The shared PostgreSQL bucket stays the only count of the marketplace's limit: nothing here hands
//      out a token it did not take there, and no limit is raised. One worker keeps the headroom bucket in its memory; several
//      copies (Worker:Replicas, second worker A2) keep one between them in PostgreSQL, beside the bucket itself
//      (BackgroundKey): their background requests together use the share once, whichever copy sends them. Until 22 Dec 2026
//      each copy had a bucket of share / copies of its own: a read runs on one copy, so the idle copy's part was lost and the
//      hourly Hepsiburada and Pazarama reads took about twice as long (live: 342 -> 610 s, 94 -> 190 s).
public sealed record QuotaAwareWorkSettings(bool Enabled, TimeSpan ReleaseAfter, TimeSpan MaximumPark, int HotPriorityCeiling, IReadOnlyList<QuotaBackgroundShare> BackgroundShares)
{
    public const string EnabledKey = "Worker:QuotaAwareWork:Enabled";
    // Twice the longest ordinary spacing between two requests (Trendyol's 5 s between stream pages), and the quota-aware
    // leasing's saturation time: a wait this long is a full bucket, not pacing.
    public static readonly TimeSpan DefaultReleaseAfter = TimeSpan.FromSeconds(10);
    // The quota-paced clients' own cap on one token wait (QuotaAwareTimeout.MaximumQuotaWait).
    public static readonly TimeSpan DefaultMaximumPark = TimeSpan.FromMinutes(5);

    // The near-limit buckets of the 27 Nov measurement (peak a minute: Pazarama reads 27/30, Hepsiburada listing 81/100,
    // Trendyol finance 80/100). The share is what background work may use; the rest is kept for foreground work.
    public static readonly IReadOnlyList<QuotaBackgroundShare> DefaultShares =
    [
        new("PazaramaReads", "pazarama:*:reads", 0.8),
        new("HepsiburadaListing", "hepsiburada:*:listing", 0.8),
        new("TrendyolFinance", "trendyol:finance:*", 0.8)
    ];

    public static readonly QuotaAwareWorkSettings Off = new(false, DefaultReleaseAfter, DefaultMaximumPark, JobQuotaHold.DefaultHeldAbovePriority, DefaultShares);

    //   Worker:QuotaAwareWork:Enabled                    default false in code, true in the worker's appsettings.json
    //   Worker:QuotaAwareWork:ReleaseAfterSeconds        default 10 (3..120)
    //   Worker:QuotaAwareWork:MaximumParkSeconds         default 300 (30..900)
    //   Worker:QuotaAwareWork:BackgroundShare:<Name>     default 0.8 (0.5..1; 1 = no headroom for that bucket)
    public static QuotaAwareWorkSettings From(IConfiguration configuration, int hotPriorityCeiling) => new(
        configuration.GetValue(EnabledKey, false),
        TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("Worker:QuotaAwareWork:ReleaseAfterSeconds", 10), 3, 120)),
        TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("Worker:QuotaAwareWork:MaximumParkSeconds", 300), 30, 900)),
        hotPriorityCeiling,
        [.. DefaultShares.Select(share => share with { Share = Math.Clamp(configuration.GetValue($"Worker:QuotaAwareWork:BackgroundShare:{share.Name}", share.Share), 0.5, 1.0) })])
    {
        Replicas = Math.Clamp(configuration.GetValue("Worker:Replicas", 1), 1, 4)
    };

    // How many worker copies share the buckets (Worker:Replicas, 1..4; second worker A2). One: the headroom buckets are kept in
    // this process; more: in PostgreSQL, one for every copy together.
    public int Replicas { get; init; } = 1;

    // The share background work may use of this bucket, over every worker copy together (null: all of it).
    public double? BackgroundShareFor(string key) => BackgroundShares.FirstOrDefault(share => share.Share < 1 && share.Matches(key))?.Share;

    // The headroom bucket: the shared bucket's shape scaled by the share.
    public static (double Capacity, double TokensPerSecond) BackgroundShape((double Capacity, double TokensPerSecond) bucket, double share) =>
        (Math.Max(1, Math.Floor(bucket.Capacity * share)), Math.Max(0.000001, bucket.TokensPerSecond * share));

    // The headroom bucket's key in the shared limiter (several copies). It counts leave to ask, not requests: the request itself
    // is counted under the bucket's own key as always, the only one the quota card reads (JobQuotaScope records no other).
    public static string BackgroundKey(string key) => key + ":background-share";

    // Background work: above the hot priority ceiling and writing nothing (a write keeps its path and timing).
    // A user's work (TriggerType "user": a refresh or a read the user started, whatever its priority) is foreground too.
    public bool IsBackground(string jobType, int priority, string? triggerType = null) =>
        priority > HotPriorityCeiling && !JobTypeRegistry.IsShutdownProtected(jobType) && !IsUserTriggered(triggerType);

    public static bool IsUserTriggered(string? triggerType) => string.Equals(triggerType, UserTrigger, StringComparison.OrdinalIgnoreCase);

    // IntegrationJob.TriggerType of work a user started.
    public const string UserTrigger = "user";
}

// A bucket key pattern; '*' stands for any run of characters (the account, host and seller parts of the key).
public sealed record QuotaBackgroundShare(string Name, string Pattern, double Share)
{
    public bool Matches(string key)
    {
        var parts = Pattern.Split('*');
        if (!key.StartsWith(parts[0], StringComparison.Ordinal)) return false;
        var at = parts[0].Length;
        for (var index = 1; index < parts.Length; index++)
        {
            var last = index == parts.Length - 1;
            if (last) return key.Length - at >= parts[index].Length && key.EndsWith(parts[index], StringComparison.Ordinal);
            var found = key.IndexOf(parts[index], at, StringComparison.Ordinal);
            if (found < 0) return false;
            at = found + parts[index].Length;
        }
        return at == key.Length;
    }
}

// The requests of this process waiting for a token, one line per bucket key (see QuotaAwareWorkSettings, item 2 and 3).
public sealed class QuotaLines
{
    public static QuotaLines Shared { get; } = new();

    internal const int MaximumLines = 10_000;
    private static readonly TimeSpan MaximumDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan MinimumDelay = TimeSpan.FromMilliseconds(10);

    private readonly object gate = new();
    private readonly Dictionary<string, Line> lines = new(StringComparer.Ordinal);
    private long sequence;
    private volatile QuotaAwareWorkSettings settings = QuotaAwareWorkSettings.Off;

    // Set once by the worker at start; Off (the default, and the API's) keeps SharedRateLimits.WaitAsync's earlier loop.
    public QuotaAwareWorkSettings Settings
    {
        get => settings;
        set => settings = value;
    }

    public bool Enabled => settings.Enabled;

    // How many times the database was asked for a token through the lines (tests).
    internal long Asks { get; private set; }

    internal async Task WaitAsync(ISharedRateLimiter limiter, string key, (double Capacity, double TokensPerSecond) bucket, TimeProvider clock, QuotaPressure pressure, CancellationToken cancellationToken)
    {
        var scope = JobQuotaScope.Current;
        scope?.Record(key);
        var background = scope?.Background == true;
        var share = background ? settings.BackgroundShareFor(key) : null;
        Line line;
        var me = new Waiter(background ? 1 : 0);
        lock (gate)
        {
            line = LineFor(key, clock.GetUtcNow());
            line.Interval = TimeSpan.FromSeconds(1 / Math.Max(0.001, bucket.TokensPerSecond));
            me.Sequence = ++sequence;
            line.Waiters.Add(me);
            if (ReferenceEquals(line.Waiters.Min, me)) me.Turn.TrySetResult();
        }
        QuotaPressure.Waiter? pressureWaiter = null;
        long? waitStarted = null;
        var shareTaken = share is null;
        try
        {
            while (true)
            {
                Task turn;
                lock (gate) turn = me.Turn.Task;
                if (!turn.IsCompleted)
                {
                    // Behind others in the line: this request waits for a token as much as the one asking.
                    waitStarted ??= clock.GetTimestamp();
                    pressureWaiter ??= pressure.BeginWait(key, clock.GetUtcNow());
                    await turn.WaitAsync(cancellationToken);
                }
                var now = clock.GetUtcNow();
                TimeSpan wait;
                if (!shareTaken)
                {
                    var headroom = QuotaAwareWorkSettings.BackgroundShape(bucket, share!.Value);
                    if (settings.Replicas > 1)
                    {
                        wait = await limiter.TryTakeAsync(QuotaAwareWorkSettings.BackgroundKey(key), headroom.Capacity, headroom.TokensPerSecond, cancellationToken);
                        shareTaken = wait <= TimeSpan.Zero;
                        // A foreground request that came in during that round trip asks for the bucket's token first.
                        if (shareTaken && LostTurn(line, me)) continue;
                    }
                    else
                    {
                        lock (gate) wait = line.TakeShare(headroom, now);
                        shareTaken = wait <= TimeSpan.Zero;
                    }
                }
                else wait = TimeSpan.Zero;
                if (shareTaken)
                {
                    lock (gate) Asks++;
                    wait = await limiter.TryTakeAsync(key, bucket.Capacity, bucket.TokensPerSecond, cancellationToken);
                    if (wait <= TimeSpan.Zero) return;
                    lock (gate) line.NextTokenAt = now + wait;
                }
                waitStarted ??= clock.GetTimestamp();
                pressureWaiter ??= pressure.BeginWait(key, now);
                await Task.Delay(wait < MinimumDelay ? MinimumDelay : wait > MaximumDelay ? MaximumDelay : wait, clock, cancellationToken);
                LostTurn(line, me);
            }
        }
        finally
        {
            lock (gate)
            {
                var first = ReferenceEquals(line.Waiters.Min, me);
                line.Waiters.Remove(me);
                if (first) line.Waiters.Min?.Turn.TrySetResult();
                if (line.Waiters.Count == 0) line.IdleSince = clock.GetUtcNow();
            }
            pressureWaiter?.End(clock.GetUtcNow());
            if (waitStarted is { } started) JobQuotaScope.RecordTokenWait(clock.GetElapsedTime(started));
        }
    }

    // Whether a foreground request came in meanwhile and is first in line now: this one then waits for its turn again.
    private bool LostTurn(Line line, Waiter me)
    {
        lock (gate)
        {
            if (ReferenceEquals(line.Waiters.Min, me)) return false;
            if (me.Turn.Task.IsCompleted) me.Turn = Waiter.NewTurn();
            return true;
        }
    }

    // How long a request of this process for these buckets would wait for its last token if it asked now: for each bucket with
    // a line, the first in line's expected token plus one token interval for each request ahead of it (a background request
    // also behind the foreground ones, at its share's slower interval). Zero for a bucket nobody here waits for: what the
    // database would answer is not asked (asking would take a token).
    public TimeSpan PredictedWait(IEnumerable<string> keys, bool background, DateTimeOffset now)
    {
        var longest = TimeSpan.Zero;
        var waiterClass = background ? 1 : 0;
        lock (gate)
            foreach (var key in keys)
            {
                if (!lines.TryGetValue(key, out var line) || line.Waiters.Count == 0) continue;
                var ahead = line.Waiters.Count(waiter => waiter.Class <= waiterClass);
                if (ahead == 0) continue;
                var interval = line.Interval;
                if (background && settings.BackgroundShareFor(key) is { } share) interval = TimeSpan.FromTicks((long)(interval.Ticks / share));
                var first = line.NextTokenAt > now ? line.NextTokenAt - now : TimeSpan.Zero;
                var wait = first + interval * ahead;
                if (wait > longest) longest = wait;
            }
        return longest;
    }

    // Called under the lock. Past MaximumLines the lines nobody waits in go, the longest idle first, down to 80 % (a dropped
    // line's headroom bucket starts full again).
    private Line LineFor(string key, DateTimeOffset now)
    {
        if (lines.TryGetValue(key, out var line)) return line;
        if (lines.Count >= MaximumLines)
            foreach (var idle in lines.Where(item => item.Value.Waiters.Count == 0).OrderBy(item => item.Value.IdleSince).Take(lines.Count - (MaximumLines * 4 / 5)).Select(item => item.Key).ToList())
                lines.Remove(idle);
        lines[key] = line = new Line { IdleSince = now };
        return line;
    }

    internal int LineCount
    {
        get { lock (gate) return lines.Count; }
    }

    // How many requests wait in a bucket's line now (tests).
    internal int WaitingIn(string key)
    {
        lock (gate) return lines.TryGetValue(key, out var line) ? line.Waiters.Count : 0;
    }

    private sealed class Line
    {
        public SortedSet<Waiter> Waiters { get; } = new(WaiterOrder.Instance);
        public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(1);
        public DateTimeOffset NextTokenAt { get; set; }
        public DateTimeOffset IdleSince { get; set; }
        private double shareTokens = -1;
        private DateTimeOffset shareUpdated;

        // The background headroom of the only worker copy (QuotaAwareWorkSettings.BackgroundShape). Takes one of its tokens
        // (zero) or says how long until one is there, without taking it.
        public TimeSpan TakeShare((double Capacity, double TokensPerSecond) headroom, DateTimeOffset now)
        {
            var (capacity, rate) = headroom;
            if (shareTokens < 0)
            {
                shareTokens = capacity;
                shareUpdated = now;
            }
            var elapsed = now > shareUpdated ? (now - shareUpdated).TotalSeconds : 0;
            shareTokens = Math.Min(capacity, shareTokens + elapsed * rate);
            shareUpdated = now > shareUpdated ? now : shareUpdated;
            if (shareTokens >= 1)
            {
                shareTokens -= 1;
                return TimeSpan.Zero;
            }
            return TimeSpan.FromSeconds((1 - shareTokens) / rate);
        }
    }

    private sealed class Waiter(int waiterClass)
    {
        public int Class { get; } = waiterClass;
        public long Sequence { get; set; }
        public TaskCompletionSource Turn { get; set; } = NewTurn();
        public static TaskCompletionSource NewTurn() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class WaiterOrder : IComparer<Waiter>
    {
        public static readonly WaiterOrder Instance = new();

        public int Compare(Waiter? left, Waiter? right) =>
            ReferenceEquals(left, right) ? 0
            : left is null ? -1
            : right is null ? 1
            : left.Class != right.Class ? left.Class.CompareTo(right.Class)
            : left.Sequence.CompareTo(right.Sequence);
    }
}

// The jobs this worker parked for their quota, each until the moment its token is expected (see QuotaAwareWorkSettings, item
// 1). The lease reads Now (JobQuotaPark); Ended fires once a park ran out, so the lanes lease the job without waiting for a poll.
// Process-wide memory like QuotaPressure: a restart forgets the parks, and the jobs are simply leased again (and parked again
// if their quota is still full). With more than one worker copy a park is also recorded in integration.job_quota_parks
// (JobQuotaParks), which every copy's lease keeps off until the park ends, a restarted copy's too. At most MaximumParked jobs at once; past it a job is not parked and runs in its slot.
public sealed class QuotaParking(TimeProvider clock)
{
    internal const int MaximumParked = 10_000;

    private readonly object gate = new();
    private readonly Dictionary<Guid, DateTimeOffset> parked = [];
    private ITimer? timer;
    private DateTimeOffset? timerAt;

    public event Action? Ended;

    public bool Park(Guid jobId, DateTimeOffset until)
    {
        lock (gate)
        {
            var now = clock.GetUtcNow();
            Expire(now);
            if (until <= now || (parked.Count >= MaximumParked && !parked.ContainsKey(jobId))) return false;
            parked[jobId] = until;
            Schedule(now);
            // How often each job was parked, kept a day (QuotaParkDecision.MaximumParksPerJob), at most MaximumParked jobs.
            if (parks.Count >= MaximumParked && !parks.ContainsKey(jobId))
                foreach (var old in parks.Where(item => item.Value.Last < now - TimeSpan.FromDays(1) || !parked.ContainsKey(item.Key)).OrderBy(item => item.Value.Last)
                    .Take(Math.Max(1, parks.Count - (MaximumParked * 4 / 5))).Select(item => item.Key).ToList())
                    parks.Remove(old);
            parks[jobId] = (parks.TryGetValue(jobId, out var counted) ? counted.Count + 1 : 1, now);
            return true;
        }
    }

    // How often this process parked the job (zero once a day has passed since its last park).
    public int ParksOf(Guid jobId)
    {
        lock (gate)
            return parks.TryGetValue(jobId, out var counted) && counted.Last >= clock.GetUtcNow() - TimeSpan.FromDays(1) ? counted.Count : 0;
    }

    private readonly Dictionary<Guid, (int Count, DateTimeOffset Last)> parks = [];

    // A park whose hand-back was refused (the lease was no longer this worker's): it never happened.
    public void Unpark(Guid jobId)
    {
        lock (gate)
        {
            parked.Remove(jobId);
            if (parks.TryGetValue(jobId, out var counted))
            {
                if (counted.Count <= 1) parks.Remove(jobId);
                else parks[jobId] = (counted.Count - 1, counted.Last);
            }
        }
    }

    public JobQuotaPark Now(DateTimeOffset now)
    {
        lock (gate)
        {
            Expire(now);
            return parked.Count == 0 ? JobQuotaPark.None : new JobQuotaPark([.. parked.Keys]);
        }
    }

    public int Count
    {
        get { lock (gate) return parked.Count; }
    }

    // Called under the lock.
    private void Expire(DateTimeOffset now)
    {
        foreach (var done in parked.Where(item => item.Value <= now).Select(item => item.Key).ToList()) parked.Remove(done);
    }

    // Called under the lock: one timer, at the earliest park's end.
    private void Schedule(DateTimeOffset now)
    {
        if (parked.Count == 0) return;
        var next = parked.Values.Min();
        if (timerAt == next) return;
        timer?.Dispose();
        timerAt = next;
        timer = clock.CreateTimer(_ => Fire(), null, next > now ? next - now : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }

    private void Fire()
    {
        bool ended;
        lock (gate)
        {
            var before = parked.Count;
            var now = clock.GetUtcNow();
            Expire(now);
            ended = parked.Count < before;
            timer?.Dispose();
            timer = null;
            timerAt = null;
            if (parked.Count > 0)
            {
                // A timer that fired a little early finds the park still on and is set again for the rest.
                var next = parked.Values.Min();
                timerAt = next;
                timer = clock.CreateTimer(_ => Fire(), null, next > now ? next - now : TimeSpan.FromMilliseconds(1), Timeout.InfiniteTimeSpan);
            }
        }
        if (ended) Ended?.Invoke();
    }
}

// Whether a job just leased is parked before its run, and for how long (null: it runs now, in its slot).
public static class QuotaParkDecision
{
    // A job parked this many times already waits in its slot (review of 28 Nov: no lease and hand-back churn).
    public const int MaximumParksPerJob = 3;

    // parksSoFar: how often this process parked the job already (QuotaParking.ParksOf).
    public static TimeSpan? For(QuotaAwareWorkSettings settings, QuotaLines lines, QuotaPressure pressure, LeasedJob job, DateTimeOffset now, int parksSoFar = 0)
    {
        if (!settings.Enabled || job.ConnectionId is not { } connection || parksSoFar >= MaximumParksPerJob) return null;
        // A write keeps its path and timing; a user's action keeps its slot (its lanes are reserved for it), and so does any
        // work a user started (TriggerType "user"), whatever priority its type gives it (a reference refresh gets 5).
        if (JobTypeRegistry.IsShutdownProtected(job.JobType) || job.Priority <= JobPriorityPolicy.BulkUserAction
            || QuotaAwareWorkSettings.IsUserTriggered(job.TriggerType)) return null;
        // No starvation: a job runnable for the maximum park already runs in its slot as before.
        if (job.EligibleAt is { } eligible && now - eligible >= settings.MaximumPark) return null;
        var keys = pressure.LearnedKeys(connection, job.JobType);
        if (keys.Count == 0) return null;
        var wait = lines.PredictedWait(keys, settings.IsBackground(job.JobType, job.Priority, job.TriggerType), now);
        if (wait < settings.ReleaseAfter) return null;
        return wait > settings.MaximumPark ? settings.MaximumPark : wait;
    }
}
