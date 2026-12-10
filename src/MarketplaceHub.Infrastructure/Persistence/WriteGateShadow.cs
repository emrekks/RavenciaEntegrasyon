using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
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
    ShipmentService, ShipmentJob, ReturnService, ReturnJob
}

// One decision the shadow saw differently: what the path decided and what WritePermission says for the same stored state.
internal sealed record WriteGateMismatch(string Path, string Stages, bool Own, bool Evaluated, Guid ConnectionId, string Platform, string Reasons);

// Item 6 of the 9 Dec 2026 plan (WritePermission as the one write gate), phase F1: the shadow comparison. Every send path keeps
// deciding by its own gates; after it has decided, it hands the shadow its decision and the stage(s) of WritePermission that
// stand for it, and the shadow answers the same question from the stored state of the connection (WriteGateSnapshot) and counts
// whether the two agree. Nothing here decides anything: no result of the shadow is ever read by a path, and no marketplace is called.
// - It reads only: the same seven reads as the Yönet window's "Yazma Durumu" (WriteGateSnapshot.LoadAsync), on the caller's
//   context, awaited in place, never inside the caller's own transaction (skipped and counted) and cut by a short budget.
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

    public static void Configure(IConfiguration configuration, ILogger? logger) => configured = new(configuration, logger, enabled: null);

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
    private long compared, mismatched, throttled, skipped, failures;
    private readonly ConcurrentDictionary<(string Path, Guid ConnectionId, bool Own), long> remembered = new();
    private readonly ConcurrentDictionary<string, PathCounts> byPath = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Path, bool Own), (long At, long Suppressed)> lastLogged = new();
    private readonly ConcurrentQueue<WriteGateMismatch> recent = new();

    // configuration: the process's (the switch and the sample are read from it); enabled/sample fixed: a test's.
    public WriteGateShadow(IConfiguration? configuration, ILogger? logger, bool? enabled = null, TimeSpan? sample = null)
    {
        this.configuration = configuration;
        this.logger = logger;
        fixedEnabled = enabled;
        fixedSample = sample;
    }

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

    // The last mismatches (at most fifty), for tests and the shutdown line.
    public IReadOnlyList<WriteGateMismatch> Recent => [.. recent];

    // Per path: decisions compared and different.
    public IReadOnlyDictionary<string, (long Compared, long Mismatched)> Paths =>
        byPath.ToDictionary(x => x.Key, x => (Interlocked.Read(ref x.Value.Compared), Interlocked.Read(ref x.Value.Mismatched)), StringComparer.Ordinal);

    // The path decided ownAllowed (true: its gates let the write on) for the connection; the shadow answers the same question with
    // the stage(s) that stand for the path's gates (all must pass). configuration: the configuration the path read its flags from
    // (the shadow's own when the path has none). Never throws and never changes anything the path reads or writes.
    public async Task CompareAsync(AppDbContext db, IConfiguration? configuration, string path, Guid tenantId, Guid connectionId, bool ownAllowed, CancellationToken cancellationToken, params WriteGateStage[] stages)
    {
        if (!Enabled) return;
        try
        {
            // A failed read would end the caller's transaction too: the shadow does not read inside one.
            if (db.Database.CurrentTransaction is not null) { Interlocked.Increment(ref skipped); return; }
            if (!Due(path, connectionId, ownAllowed)) { Interlocked.Increment(ref throttled); return; }
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(Budget);
            var snapshot = await WriteGateSnapshot.LoadAsync(db, configuration ?? this.configuration ?? NoConfiguration, tenantId, connectionId, budget.Token);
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
        catch (Exception exception)
        {
            // Includes the caller's own cancellation: the path meets it itself at its next await.
            Interlocked.Increment(ref failures);
            if (exception is not OperationCanceledException) LogLimited(("shadow failure", false), () => logger?.LogWarning(exception, "write-gate shadow comparison failed for {Path}; the path is not affected", path));
        }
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

    private void Report(WriteGateMismatch mismatch)
    {
        recent.Enqueue(mismatch);
        while (recent.Count > MaxRecent && recent.TryDequeue(out _)) { }
        LogLimited((mismatch.Path, mismatch.Own), () => logger?.LogWarning("write-gate mismatch {Path} {Stage} {Own} {Evaluated} (connection {ConnectionId}, {Platform}; evaluated reasons: {Reasons})",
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
internal sealed class WriteGateShadowStartup(IConfiguration configuration, ILogger<WriteGateShadowStartup> logger, TimeProvider timeProvider) : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(5);
    private (long Compared, long Mismatched, long Throttled, long Skipped, long Failures) last;

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        WriteGateShadow.Configure(configuration, logger);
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
        var now = (shadow.Compared, shadow.Mismatched, shadow.Throttled, shadow.Skipped, shadow.Failures);
        if (always || now != last)
            logger.LogInformation("Write gate shadow, {Window}: {Compared} decisions compared, {Mismatched} different, {Throttled} left out by the sample, {Skipped} skipped, {Failed} failed (enabled: {Enabled}); paths since start: {Paths}",
                window, now.Compared - last.Compared, now.Mismatched - last.Mismatched, now.Throttled - last.Throttled, now.Skipped - last.Skipped, now.Failures - last.Failures, shadow.Enabled,
                string.Join(", ", shadow.Paths.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => $"{x.Key} {x.Value.Compared}/{x.Value.Mismatched}")));
        last = now;
    }
}
