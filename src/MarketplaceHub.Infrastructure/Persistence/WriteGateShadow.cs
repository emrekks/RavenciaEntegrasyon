using System.Collections.Concurrent;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// The gate stages of WritePermission.Evaluate that a send path can decide on its own (WriteGateShadow compares the path's decision
// with the stage). NightlyScheduleSlot and HourlyScheduleSlot are the full-reconcile schedule stage for the deep run and for an
// hourly cycle.
internal enum WriteGateStage
{
    ChangeEnqueue, AutomaticDispatch, AutomaticSubmit, CatchUpSchedule, NightlyScheduleSlot, HourlyScheduleSlot,
    PanelSendService, PanelSendSubmit, PublicationService, PublicationSubmit, InvoiceQueue,
    ShipmentService, ShipmentJob, ReturnService, ReturnJob, FullReconcileStart
}

// Opens the context the shadow reads with: a fresh one on a connection of its own, and what closes it (the service scope).
internal delegate (AppDbContext Db, IAsyncDisposable Owner) WriteGateContextSource();

// One decision the shadow saw differently: what the path decided and what WritePermission says for the same stored state.
internal sealed record WriteGateMismatch(string Path, string Stages, bool Own, bool Evaluated, Guid ConnectionId, string Platform, string Reasons);

// Item 6 of the 9 Dec 2026 plan (WritePermission as the one write gate), phase F1: the shadow comparison. Every send path keeps
// deciding by its own gates; after it has decided, it hands the shadow its decision and the stage(s) of WritePermission that
// stand for it, and the shadow answers the same question from the stored state of the connection (WriteGateSnapshot) and counts
// whether the two agree. Nothing here decides anything: no result of the shadow is ever read by a path, and no marketplace is called.
// - It reads only: the same seven reads as the Yönet window's "Yazma Durumu" (WriteGateSnapshot.LoadAsync), on a context and
//   connection of its OWN (a short-lived service scope opened for each comparison; the path's connection is never touched: a worker
//   job holds a session-level advisory lock on it), awaited in place and cut by a short budget. At most two comparisons read at
//   once; a third is skipped, never waited for, so a storm cannot use up the pool. A caller with an open transaction is compared
//   after its commit (Deferred, 14 Dec 2026: the API's blind spot): a connection of its own does not see uncommitted changes.
// - It samples: one comparison per path, connection and decision a minute (SampleSeconds), so a hot path (a dispatch per stock
//   change) costs seven reads a minute and not seven per call. The same decision on the same path is not looked at again within
//   the sample, a changed decision is looked at at once.
// - Every exception is caught and counted (Failures); the path is never told. A mismatch is a warning at most once a minute for
//   each path and direction ("write-gate mismatch"), the counters are one line every five minutes (WriteGateShadowStartup).
// - MarketplaceSync:WriteGateShadow:Enabled (default on) is read again every ten seconds: off, it runs no query at all. Before the
//   host configures it (a test that builds a service by hand) it is off.
internal sealed class WriteGateShadow
{
    public const string SwitchKey = "MarketplaceSync:WriteGateShadow:Enabled";
    public const string SampleKey = "MarketplaceSync:WriteGateShadow:SampleSeconds";
    public static readonly TimeSpan DefaultSample = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan SwitchRefresh = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan LogSpacing = TimeSpan.FromMinutes(1);
    private const int MaxRemembered = 5_000;
    private const int MaxRecent = 50;
    private static readonly IConfiguration NoConfiguration = new ConfigurationBuilder().Build();

    private static WriteGateShadow configured = new(configuration: null, logger: null, enabled: false);
    private static readonly AsyncLocal<WriteGateShadow?> Scoped = new();

    // The process's shadow (Configure at start-up); a test can put its own in place for one flow (Use).
    public static WriteGateShadow Current => Scoped.Value ?? configured;

    public static void Configure(IConfiguration configuration, ILogger? logger, WriteGateContextSource? source) => configured = new(configuration, logger, enabled: null, source: source);

    internal static IDisposable Use(WriteGateShadow shadow)
    {
        var previous = Scoped.Value;
        Scoped.Value = shadow;
        return new Restore(() => Scoped.Value = previous);
    }

    private sealed class Restore(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    private sealed class PathCounts
    {
        public long Compared, Mismatched;
    }

    private readonly ILogger? logger;
    private readonly IConfiguration? configuration;
    private readonly bool? fixedEnabled;
    private readonly TimeSpan? fixedSample;
    private bool enabledNow;
    private long enabledReadAt = long.MinValue / 2;
    private readonly WriteGateContextSource? source;
    private readonly SemaphoreSlim readers;
    private long compared, mismatched, throttled, skipped, failures, timedOut, deferred;
    private readonly ConcurrentDictionary<(string Path, Guid ConnectionId, bool Own), long> remembered = new();
    private readonly ConcurrentDictionary<string, PathCounts> byPath = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Path, bool Own), (long At, long Suppressed)> lastLogged = new();
    private readonly ConcurrentQueue<WriteGateMismatch> recent = new();

    // configuration: the process's (the switch and the sample are read from it); enabled/sample fixed: a test's.
    public WriteGateShadow(IConfiguration? configuration, ILogger? logger, bool? enabled = null, TimeSpan? sample = null, WriteGateContextSource? source = null, int maxReaders = 2, TimeSpan? budget = null)
    {
        this.configuration = configuration;
        this.logger = logger;
        fixedEnabled = enabled;
        fixedSample = sample;
        this.source = source;
        readers = new SemaphoreSlim(Math.Max(1, maxReaders));
        this.budget = budget ?? Budget;
    }

    private readonly TimeSpan budget;

    public bool Enabled
    {
        get
        {
            if (fixedEnabled is { } fixedValue) return fixedValue;
            if (configuration is null) return false;
            var now = Environment.TickCount64;
            if (now - Interlocked.Read(ref enabledReadAt) >= (long)SwitchRefresh.TotalMilliseconds)
            {
                enabledNow = configuration.GetValue(SwitchKey, true);
                Interlocked.Exchange(ref enabledReadAt, now);
            }
            return enabledNow;
        }
    }

    private TimeSpan Sample => fixedSample ?? TimeSpan.FromSeconds(Math.Clamp(configuration?.GetValue(SampleKey, (int)DefaultSample.TotalSeconds) ?? (int)DefaultSample.TotalSeconds, 0, 3_600));

    // Decisions compared, compared and found different, left out by the sample, left out (the caller's transaction was open, the
    // connection is gone), and failed (caught; the timeout included).
    public long Compared => Interlocked.Read(ref compared);
    public long Mismatched => Interlocked.Read(ref mismatched);
    public long Throttled => Interlocked.Read(ref throttled);
    public long Skipped => Interlocked.Read(ref skipped);
    public long Failures => Interlocked.Read(ref failures);
    // Reads cut by the budget (the path was not waiting on anything of its own: the shadow has its own connection).
    public long TimedOut => Interlocked.Read(ref timedOut);
    // Decisions taken inside an open transaction, put off to its commit (then compared, sampled or skipped like any other).
    public long Deferred => Interlocked.Read(ref deferred);

    // A deferred comparison whose transaction rolled back or ended without the async commit: nothing to compare.
    internal void DropDeferred(int count) => Interlocked.Add(ref skipped, count);

    // Phase F2, the roles swapped: the decisions of the gates WritePermission decides (WriteGateDecision), each compared in place with
    // the gate's own composed check over the same rows; those different; and evaluations that threw (the write was refused).
    public long BoundCompared => Interlocked.Read(ref boundCompared);
    public long BoundMismatched => Interlocked.Read(ref boundMismatched);
    public long BoundFailures => Interlocked.Read(ref boundFailures);
    private long boundCompared, boundMismatched, boundFailures;

    // Counted under "<path> [bound]" with the other paths; a difference is a "write-gate mismatch" Error line, where Own is the
    // gate's own check and Evaluated is WritePermission's (the write went only if both were open). Reads nothing; runs with the shadow off too.
    internal void RecordBound(string path, WriteGateStage stage, bool legacy, bool evaluated, PlatformConnection connection, IReadOnlyList<WritePermissionReason> reasons)
    {
        var label = $"{path} [bound]";
        Interlocked.Increment(ref boundCompared);
        var counts = byPath.GetOrAdd(label, _ => new PathCounts());
        Interlocked.Increment(ref counts.Compared);
        if (legacy == evaluated) return;
        Interlocked.Increment(ref boundMismatched);
        Interlocked.Increment(ref counts.Mismatched);
        Report(new(label, $"{stage} (gate AND WritePermission decide)", legacy, evaluated, connection.Id, connection.PlatformCode, string.Join(",", reasons.Select(x => x.Code).Distinct(StringComparer.Ordinal))), LogLevel.Error);
    }

    internal void ReportBoundFailure(string path, Exception exception)
    {
        Interlocked.Increment(ref boundFailures);
        LogLimited(("bound failure " + path, false), () => logger?.LogError(exception, "WritePermission failed for the bound write gate {Path}; the gate's own decision stands for this call", path));
    }

    // The last mismatches (at most fifty), for tests and the shutdown line.
    public IReadOnlyList<WriteGateMismatch> Recent => [.. recent];

    // Per path: decisions compared and different.
    public IReadOnlyDictionary<string, (long Compared, long Mismatched)> Paths =>
        byPath.ToDictionary(x => x.Key, x => (Interlocked.Read(ref x.Value.Compared), Interlocked.Read(ref x.Value.Mismatched)), StringComparer.Ordinal);

    // The path decided ownAllowed (true: its gates let the write on) for the connection; the shadow answers the same question with
    // the stage(s) that stand for the path's gates (all must pass). configuration: the configuration the path read its flags from
    // (the shadow's own when the path has none). Never throws and never changes anything the path reads or writes.
    public async Task CompareAsync(AppDbContext? db, IConfiguration? configuration, string path, Guid tenantId, Guid connectionId, bool ownAllowed, CancellationToken cancellationToken, params WriteGateStage[] stages)
    {
        if (!Enabled) return;
        if (source is null) { Interlocked.Increment(ref skipped); return; }
        // The path's context is only asked whether a transaction is open; it is never queried. A connection of the shadow's own
        // would not see the transaction's uncommitted changes, so the comparison waits for the commit (WriteGateShadowCommits)
        // and then reads the committed state; a rollback drops it, and a context without the commit hook skips it.
        if (db?.Database.CurrentTransaction is { } open)
        {
            if (WriteGateShadowCommits.Defer(db, open, this, token => CompareAsync(null, configuration, path, tenantId, connectionId, ownAllowed, token, stages))) Interlocked.Increment(ref deferred);
            else Interlocked.Increment(ref skipped);
            return;
        }
        // No waiting: at the limit the comparison is skipped (before the sample remembers it, so it is looked at next time).
        if (!readers.Wait(0)) { Interlocked.Increment(ref skipped); return; }
        using var limit = new CancellationTokenSource(budget);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        try
        {
            if (!Due(path, connectionId, ownAllowed)) { Interlocked.Increment(ref throttled); return; }
            WriteGateSnapshot? snapshot;
            var (shadowDb, owner) = source();
            try { snapshot = await WriteGateSnapshot.LoadAsync(shadowDb, configuration ?? this.configuration ?? NoConfiguration, tenantId, connectionId, linked.Token); }
            finally { await owner.DisposeAsync(); }
            if (snapshot is null) { Interlocked.Increment(ref skipped); return; }
            var results = stages.Select(stage => (Stage: stage, Result: WritePermission.EvaluateStage(snapshot, stage))).ToList();
            var evaluated = results.All(x => x.Result.Passes);
            Interlocked.Increment(ref compared);
            var counts = byPath.GetOrAdd(path, _ => new PathCounts());
            Interlocked.Increment(ref counts.Compared);
            if (evaluated == ownAllowed) return;
            Interlocked.Increment(ref mismatched);
            Interlocked.Increment(ref counts.Mismatched);
            Report(new(path, string.Join("+", stages), ownAllowed, evaluated, connectionId, snapshot.Connection.PlatformCode,
                string.Join(",", results.SelectMany(x => x.Result.Reasons).Select(x => x.Code).Distinct(StringComparer.Ordinal))));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The caller's own cancellation: the path meets it itself at its next await.
            Interlocked.Increment(ref skipped);
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            Interlocked.Increment(ref timedOut);
            LogLimited(("shadow timeout", false), () => logger?.LogWarning("write-gate shadow read for {Path} was cut after {Budget} ms; the path is not affected", path, (int)budget.TotalMilliseconds));
        }
        catch (Exception exception)
        {
            Interlocked.Increment(ref failures);
            LogLimited(("shadow failure", false), () => logger?.LogWarning(exception, "write-gate shadow comparison failed for {Path}; the path is not affected", path));
        }
        finally { readers.Release(); }
    }

    // Whether this decision of this path on this connection is looked at now: not if the same decision was looked at within the
    // sample. The memory is cut when it grows past a few thousand keys (a comparison more, never a missed one).
    private bool Due(string path, Guid connectionId, bool own)
    {
        var sample = Sample;
        if (sample <= TimeSpan.Zero) return true;
        var now = Environment.TickCount64;
        if (remembered.Count > MaxRemembered) remembered.Clear();
        var key = (path, connectionId, own);
        var due = true;
        remembered.AddOrUpdate(key, now, (_, at) =>
        {
            due = now - at >= (long)sample.TotalMilliseconds;
            return due ? now : at;
        });
        return due;
    }

    // A shadow-only gate's difference is a Warning; a bound gate's (either direction: with the AND-bind a "legacy closed, WritePermission open"
    // one is harmless but a real signal) is an Error, so /prod-logs errors shows it. Both rate-limited the same way.
    private void Report(WriteGateMismatch mismatch, LogLevel level = LogLevel.Warning)
    {
        recent.Enqueue(mismatch);
        while (recent.Count > MaxRecent && recent.TryDequeue(out _)) { }
        LogLimited((mismatch.Path, mismatch.Own), () => logger?.Log(level, "write-gate mismatch {Path} {Stage} {Own} {Evaluated} (connection {ConnectionId}, {Platform}; evaluated reasons: {Reasons})",
            mismatch.Path, mismatch.Stages, mismatch.Own ? "open" : "closed", mismatch.Evaluated ? "open" : "closed", mismatch.ConnectionId, mismatch.Platform, mismatch.Reasons));
    }

    // A warning at most once a minute for each key; the lines left out are counted and named in the next one.
    private void LogLimited((string, bool) key, Action log)
    {
        var now = Environment.TickCount64;
        var write = false;
        lastLogged.AddOrUpdate(key, _ => { write = true; return (now, 0); }, (_, state) =>
        {
            if (now - state.At >= (long)LogSpacing.TotalMilliseconds) { write = true; return (now, 0); }
            return (state.At, state.Suppressed + 1);
        });
        if (write) log();
    }
}

// Hands the shadow its logger once the host has one, and says once every five minutes how much it compared (the proof that a
// run of zero mismatches looked at something), and once at shutdown.
internal sealed class WriteGateShadowStartup(IConfiguration configuration, ILogger<WriteGateShadowStartup> logger, TimeProvider timeProvider, IServiceScopeFactory scopes) : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(5);
    private (long Compared, long Mismatched, long Throttled, long Skipped, long Failures, long TimedOut, long Deferred) last;

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        // Each comparison opens its own service scope, so its context and connection are never a path's.
        WriteGateShadow.Configure(configuration, logger, () =>
        {
            var scope = scopes.CreateAsyncScope();
            return (scope.ServiceProvider.GetRequiredService<AppDbContext>(), scope);
        });
        // Phase F2: which gates WritePermission decides on this process, and any switch whose value is not true/false (it counts as off).
        var (effective, unreadable) = WriteGateDecision.Describe(configuration);
        logger.LogInformation("Write gates bound to WritePermission (MarketplaceSync:WriteGates): {Effective}", effective);
        foreach (var typo in unreadable) logger.LogWarning("Write gate switch {Switch} is neither true nor false; the gate's own check alone decides (WritePermission off)", typo);
        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        Summarize(WriteGateShadow.Current, "at shutdown", always: true);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(Every, timeProvider, stoppingToken);
                Summarize(WriteGateShadow.Current, "last 5 minutes", always: false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private void Summarize(WriteGateShadow shadow, string window, bool always)
    {
        var now = (shadow.Compared, shadow.Mismatched, shadow.Throttled, shadow.Skipped, shadow.Failures, shadow.TimedOut, shadow.Deferred);
        if (always || now != last)
            logger.LogInformation("Write gate shadow, {Window}: {Compared} decisions compared, {Mismatched} different, {Throttled} left out by the sample, "
                + "{Skipped} skipped, {Failed} failed, {TimedOut} timed out, {Deferred} deferred to a commit (enabled: {Enabled}); paths since start: {Paths}",
                window, now.Compared - last.Compared, now.Mismatched - last.Mismatched, now.Throttled - last.Throttled, now.Skipped - last.Skipped, now.Failures - last.Failures,
                now.TimedOut - last.TimedOut, now.Deferred - last.Deferred, shadow.Enabled,
                string.Join(", ", shadow.Paths.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => $"{x.Key} {x.Value.Compared}/{x.Value.Mismatched}")));
        last = now;
        var bound = (shadow.BoundCompared, shadow.BoundMismatched, shadow.BoundFailures);
        if (always || bound != lastBound)
            logger.LogInformation("Write gate decisions by WritePermission, {Window}: {Compared} compared with the gates' own checks, {Mismatched} different, {Failed} failed (refused)",
                window, bound.BoundCompared - lastBound.BoundCompared, bound.BoundMismatched - lastBound.BoundMismatched, bound.BoundFailures - lastBound.BoundFailures);
        lastBound = bound;
    }

    private (long BoundCompared, long BoundMismatched, long BoundFailures) lastBound;
}
