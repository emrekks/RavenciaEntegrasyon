using System.Collections.Concurrent;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// The gate stages of WritePermission.Evaluate a send path decides with (WriteGateDecision). NightlyScheduleSlot and
// HourlyScheduleSlot are the full-reconcile schedule stage for the deep run and for an hourly cycle; ShipmentService,
// ReturnService and PublicationService are the services' stages the Yazma Durumu card reads (no path is bound to them).
internal enum WriteGateStage
{
    ChangeEnqueue, AutomaticDispatch, AutomaticSubmit, CatchUpSchedule, NightlyScheduleSlot, HourlyScheduleSlot,
    PanelSendService, PanelSendSubmit, PublicationService, PublicationSubmit, InvoiceQueue,
    ShipmentService, ShipmentJob, ReturnService, ReturnJob, FullReconcileStart
}

// One decision where a gate's own check and WritePermission's stage differed: what each said for the same rows.
internal sealed record WriteGateMismatch(string Path, string Stages, bool Own, bool Evaluated, Guid ConnectionId, string Platform, string Reasons);

// ARC-012 (plan item 6): every write gate decides by its own check AND WritePermission's stage (WriteGateDecision). This keeps
// the record of those decisions: per path, how many were taken and how many saw the two answers differ. A difference is an Error
// line in either direction ("write-gate mismatch", at most once a minute for each path and direction), an evaluation that threw is
// an Error line too (the own decision stood for that call); the counters are one line every five minutes and one at shutdown
// (WriteGateLogStartup). It reads nothing and decides nothing. The shadow comparison of phase F1 that came before it (a second read
// of the stored state on a connection of its own, sampled) was deleted on 19 Dec 2026 (ARC-012 F4) once every family was bound.
// A static per process (Configure at start-up, Current; a test puts its own in place for one flow with Use).
internal sealed class WriteGateLog
{
    private static readonly TimeSpan LogSpacing = TimeSpan.FromMinutes(1);
    private const int MaxRecent = 50;

    private static WriteGateLog configured = new(logger: null);
    private static readonly AsyncLocal<WriteGateLog?> Scoped = new();

    // The process's log (Configure at start-up); a test can put its own in place for one flow (Use).
    public static WriteGateLog Current => Scoped.Value ?? configured;

    public static void Configure(ILogger? logger) => configured = new(logger);

    internal static IDisposable Use(WriteGateLog log)
    {
        var previous = Scoped.Value;
        Scoped.Value = log;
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
    private long compared, mismatched, failures;
    private readonly ConcurrentDictionary<string, PathCounts> byPath = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Path, bool Own), (long At, long Suppressed)> lastLogged = new();
    private readonly ConcurrentQueue<WriteGateMismatch> recent = new();

    public WriteGateLog(ILogger? logger) => this.logger = logger;

    // Decisions taken (each compared the gate's own check with WritePermission over the same rows), those where the two differed,
    // and evaluations that threw (the gate's own decision stood for that call).
    public long Compared => Interlocked.Read(ref compared);
    public long Mismatched => Interlocked.Read(ref mismatched);
    public long Failures => Interlocked.Read(ref failures);

    // The last mismatches (at most fifty), for tests.
    public IReadOnlyList<WriteGateMismatch> Recent => [.. recent];

    // Per path ("<path> [bound]"): decisions taken and different.
    public IReadOnlyDictionary<string, (long Compared, long Mismatched)> Paths =>
        byPath.ToDictionary(x => x.Key, x => (Interlocked.Read(ref x.Value.Compared), Interlocked.Read(ref x.Value.Mismatched)), StringComparer.Ordinal);

    // One decision of a gate: Own is the gate's own check, Evaluated WritePermission's (the write went only if both were open).
    internal void RecordBound(string path, WriteGateStage stage, bool legacy, bool evaluated, PlatformConnection connection, IReadOnlyList<WritePermissionReason> reasons)
    {
        var label = $"{path} [bound]";
        Interlocked.Increment(ref compared);
        var counts = byPath.GetOrAdd(label, _ => new PathCounts());
        Interlocked.Increment(ref counts.Compared);
        if (legacy == evaluated) return;
        Interlocked.Increment(ref mismatched);
        Interlocked.Increment(ref counts.Mismatched);
        var mismatch = new WriteGateMismatch(label, $"{stage} (gate AND WritePermission decide)", legacy, evaluated, connection.Id, connection.PlatformCode,
            string.Join(",", reasons.Select(x => x.Code).Distinct(StringComparer.Ordinal)));
        recent.Enqueue(mismatch);
        while (recent.Count > MaxRecent && recent.TryDequeue(out _)) { }
        LogLimited((mismatch.Path, mismatch.Own), () => logger?.LogError("write-gate mismatch {Path} {Stage} {Own} {Evaluated} (connection {ConnectionId}, {Platform}; evaluated reasons: {Reasons})",
            mismatch.Path, mismatch.Stages, mismatch.Own ? "open" : "closed", mismatch.Evaluated ? "open" : "closed", mismatch.ConnectionId, mismatch.Platform, mismatch.Reasons));
    }

    internal void ReportBoundFailure(string path, Exception exception)
    {
        Interlocked.Increment(ref failures);
        LogLimited(("bound failure " + path, false), () => logger?.LogError(exception, "WritePermission failed for the bound write gate {Path}; the gate's own decision stands for this call", path));
    }

    // An Error at most once a minute for each key; the lines left out are counted and named in the next one.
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

// Hands the log its logger once the host has one, names which gates WritePermission decides on this process, and says once every
// five minutes (when it changed) and at shutdown how many decisions were taken and how many differed (the proof that a run of zero
// mismatches looked at something).
internal sealed class WriteGateLogStartup(IConfiguration configuration, ILogger<WriteGateLogStartup> logger, TimeProvider timeProvider) : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(5);
    private (long Compared, long Mismatched, long Failures) last;

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        WriteGateLog.Configure(logger);
        // Which gates WritePermission decides on this process, and any switch whose value is not true/false (it counts as off).
        var (effective, unreadable) = WriteGateDecision.Describe(configuration);
        logger.LogInformation("Write gates bound to WritePermission (MarketplaceSync:WriteGates): {Effective}", effective);
        foreach (var typo in unreadable) logger.LogWarning("Write gate switch {Switch} is neither true nor false; the gate's own check alone decides (WritePermission off)", typo);
        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        Summarize(WriteGateLog.Current, "at shutdown", always: true);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(Every, timeProvider, stoppingToken);
                Summarize(WriteGateLog.Current, "last 5 minutes", always: false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private void Summarize(WriteGateLog log, string window, bool always)
    {
        var now = (log.Compared, log.Mismatched, log.Failures);
        if (always || now != last)
            logger.LogInformation("Write gate decisions by WritePermission, {Window}: {Compared} compared with the gates' own checks, {Mismatched} different, "
                + "{Failed} failed (own decision kept); paths since start: {Paths}",
                window, now.Compared - last.Compared, now.Mismatched - last.Mismatched, now.Failures - last.Failures,
                string.Join(", ", log.Paths.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => $"{x.Key} {x.Value.Compared}/{x.Value.Mismatched}")));
        last = now;
    }
}
