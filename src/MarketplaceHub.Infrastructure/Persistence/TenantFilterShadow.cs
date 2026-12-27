using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// Names a flow that reads every tenant's rows on purpose, for the shadow only (it does not pass the global filter): its queries count
// as named "all tenants" reads, not as lost tenant conditions. No production path opens it today, so the named count stays 0.
public static class TenantScope
{
    private static readonly AsyncLocal<string?> Reason = new();

    // The reason of the innermost open AllTenants scope of this flow; null outside one.
    public static string? AllTenantsReason => Reason.Value;

    public static IDisposable AllTenants(string reason)
    {
        var previous = Reason.Value;
        Reason.Value = string.IsNullOrWhiteSpace(reason) ? throw new ArgumentException("An all-tenants scope names its reason.", nameof(reason)) : reason;
        return new Restore(() => Reason.Value = previous);
    }

    private sealed class Restore(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }
}

// ARC-011, F1 (10 Dec 2026): the shadow beside the hand-written TenantId conditions; the global filter (TenantQueryFilter, F2) is the
// second defence. Nothing is changed or refused; when EF starts to compile a query, the shadow reads its tree (TenantFilterAnalyzer)
// and counts the tenant-scoped roots whose chain carries no TenantId condition, by entity and by the code that asked.
// - It measures query SHAPES: EF compiles a shape once and caches it, and the shadow runs only on that compile, so a query that
//   runs a million times costs the shadow nothing after the first run (the time spent is summed: AnalysisMicroseconds). A shape
//   that EF compiles again (a restart, an evicted cache entry) counts again.
// - Nothing is logged but the entity name and the calling path (the method that asked, from the stack of the compile); no query
//   text, no parameter, no row. Each (entity, caller) is sorted against TenantFilterShadowKnownPaths, the one list of legitimate paths
//   (it only classifies; it changes and refuses nothing): a KNOWN pair is counted (a debug line the first time) and a new UNKNOWN pair
//   is written as a warning once, at most MaxWarningsPerMinute a minute.
// - Every exception is caught and counted (Failures); EF is never told. Registered only when Database:TenantFilterShadow:Enabled
//   (default on) is true at start-up; off, no interceptor is added and the shadow costs nothing.
// - A flow inside TenantScope.AllTenants(reason) is counted as a named read (NamedAllTenantsQueries), not as a lost condition.
public sealed class TenantFilterShadow(ILogger<TenantFilterShadow>? logger = null) : IQueryExpressionInterceptor
{
    public const string SwitchKey = "Database:TenantFilterShadow:Enabled";
    private const int MaxWarningsPerMinute = 30;

    // Known: the pair is in TenantFilterShadowKnownPaths (meaningful for an entry that is not a named all-tenants read).
    public sealed record Entry(string Entity, string Caller, string Origin, string? AllTenantsReason, long Shapes, bool Known = false);

    private readonly ConcurrentDictionary<(string Entity, string Caller, string Origin, string? Reason), long> entries = new();
    private long compiled, tenantScoped, knownUnfiltered, unknownUnfiltered, named, failures, analysisTicks;
    // Which (entity, caller) pairs are known paths: the production list; a test may give its own.
    internal Func<string, string, bool> IsKnown { get; init; } = TenantFilterShadowKnownPaths.Contains;

    private long warningWindowStart;
    private int warningsInWindow;

    public long QueriesCompiled => Interlocked.Read(ref compiled);
    public long TenantScopedQueries => Interlocked.Read(ref tenantScoped);

    // Shapes without a TenantId condition that were not named: every pair they hit is a known path / at least one pair is not.
    public long KnownUnfilteredQueries => Interlocked.Read(ref knownUnfiltered);
    public long UnknownUnfilteredQueries => Interlocked.Read(ref unknownUnfiltered);
    public long UnfilteredQueries => KnownUnfilteredQueries + UnknownUnfilteredQueries;
    public long NamedAllTenantsQueries => Interlocked.Read(ref named);
    public long Failures => Interlocked.Read(ref failures);
    public double AnalysisMicroseconds => Interlocked.Read(ref analysisTicks) * 1_000_000.0 / Stopwatch.Frequency;

    public IReadOnlyList<Entry> Entries => [.. entries.Select(x => new Entry(x.Key.Entity, x.Key.Caller, x.Key.Origin, x.Key.Reason, x.Value, IsKnown(x.Key.Entity, x.Key.Caller)))
        .OrderBy(x => x.Entity, StringComparer.Ordinal).ThenBy(x => x.Caller, StringComparer.Ordinal)];

    // The shapes that lost their tenant condition and were not named.
    public IReadOnlyList<Entry> UnnamedEntries => [.. Entries.Where(x => x.AllTenantsReason is null)];

    // Of those, the pairs no TenantFilterShadowKnownPaths entry names: what is looked at.
    public IReadOnlyList<Entry> UnknownEntries => [.. UnnamedEntries.Where(x => !x.Known)];

    public Expression QueryCompilationStarting(Expression queryExpression, QueryExpressionEventData eventData)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            Interlocked.Increment(ref compiled);
            var result = TenantFilterAnalyzer.Analyze(queryExpression);
            var roots = result.Unfiltered;
            if (result.TenantScopedRoots > 0) Interlocked.Increment(ref tenantScoped);
            if (roots.Count > 0)
            {
                var reason = TenantScope.AllTenantsReason;
                var (caller, origin) = Caller();
                var anyUnknown = false;
                foreach (var entity in roots.Distinct(StringComparer.Ordinal))
                {
                    var first = entries.AddOrUpdate((entity, caller, origin, reason), 1, (_, count) => count + 1) == 1;
                    if (reason is not null) continue;
                    var known = IsKnown(entity, caller);
                    anyUnknown |= !known;
                    if (first) Report(entity, caller, known);
                }
                if (reason is not null) Interlocked.Increment(ref named);
                else if (anyUnknown) Interlocked.Increment(ref unknownUnfiltered);
                else Interlocked.Increment(ref knownUnfiltered);
            }
        }
        catch (Exception)
        {
            Interlocked.Increment(ref failures);
        }
        finally
        {
            Interlocked.Add(ref analysisTicks, Stopwatch.GetTimestamp() - started);
        }
        return queryExpression;
    }

    // A known path is only counted (and said once at debug level); an unknown one is the warning.
    private void Report(string entity, string caller, bool known)
    {
        if (logger is null) return;
        if (known)
        {
            if (logger.IsEnabled(LogLevel.Debug)) logger.LogDebug("Tenant filter shadow: a query on {Entity} without a TenantId condition on a known path, asked by {Caller}", entity, caller);
            return;
        }
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref warningWindowStart) > 60_000)
        {
            Interlocked.Exchange(ref warningWindowStart, now);
            Interlocked.Exchange(ref warningsInWindow, 0);
        }
        if (Interlocked.Increment(ref warningsInWindow) > MaxWarningsPerMinute) return;
        logger.LogWarning("Tenant filter shadow: a query on {Entity} was compiled without a TenantId condition, asked by {Caller}", entity, caller);
    }

    // The publish check's shared reads only pass a query on: the method that wrote it is the one judged, by its own name, as in a send.
    internal static bool IsSharedRead(Type type) =>
        type == typeof(PublicationSharedReads) || type == typeof(PublicationSharedReadExtensions) || type.DeclaringType is { } outer && IsSharedRead(outer);

    // The method that asked for the query: the innermost frame of the stack in one of our own assemblies, outside this shadow, with the
    // compiler's names for async state machines and lambdas turned back into the method's own.
    internal static (string Label, string Origin) Caller()
    {
        // The innermost frame of ours is the code that wrote the query. (A continuation can run inside the frame of the async method it
        // awaited; so the innermost frame, not the first one outside the tests, is the right one.)
        foreach (var frame in new StackTrace(skipFrames: 1, fNeedFileInfo: false).GetFrames())
        {
            var method = frame.GetMethod();
            var type = method?.DeclaringType;
            if (method is null || type is null || type.Namespace is null || !type.Namespace.StartsWith("MarketplaceHub.", StringComparison.Ordinal) || type == typeof(TenantFilterShadow) || IsSharedRead(type)) continue;
            return (Label(method), type.Assembly.GetName().Name ?? "");
        }
        return ("(unknown)", "");
    }

    internal static string Label(MethodBase method)
    {
        var type = method.DeclaringType!;
        var name = method.Name;
        while (type.DeclaringType is { } outer && (type.Name.StartsWith('<') || type.Name.Contains("DisplayClass", StringComparison.Ordinal)))
        {
            // "<ListAsync>d__3" (async state machine) or a closure class whose method is "<ListAsync>b__0_1".
            if (OwnName(type.Name.StartsWith('<') ? type.Name : name) is { } own) name = own;
            type = outer;
        }
        if (OwnName(name) is { } plain) name = plain;
        return $"{type.Name}.{name}";
    }

    // The method's own name in a compiler name, however deep: "<ListAsync>d__3" and an async lambda's "<<ListAsync>b__0>d" give "ListAsync"
    // (the second gave "<ListAsync" until 13 Dec 2026, a key the known path list cannot hold); null for "<>c" or a plain name.
    private static string? OwnName(string compiled) =>
        compiled.TrimStart('<') is var rest && rest.Length < compiled.Length && rest.IndexOf('>', StringComparison.Ordinal) is var end and > 0 ? rest[..end] : null;
}

// The five-minute line of the shadow, and the one at shutdown: how many query shapes were compiled, how many of them lost their tenant
// condition (and how many of those were on known paths and how many not), how many were named all-tenants reads, what the analysis cost
// in total, and the names of the unknown (entity, caller) pairs (at most MaxPairsListed). "Unknown = 0" is what the exit condition reads.
internal sealed class TenantFilterShadowStartup(TenantFilterShadow shadow, ILogger<TenantFilterShadowStartup> logger, TimeProvider timeProvider) : Microsoft.Extensions.Hosting.BackgroundService
{
    // The tick, and the longest silence: a line is written when something changed, and at least once an hour even when nothing did, so
    // no line for an hour means the shadow is not running, not that it saw nothing. (A test may shorten both.)
    internal TimeSpan Every { get; init; } = TimeSpan.FromMinutes(5);
    internal TimeSpan Heartbeat { get; init; } = TimeSpan.FromHours(1);
    private DateTimeOffset lastWritten = timeProvider.GetUtcNow();
    internal const int MaxPairsListed = 40;
    private (long Compiled, long Known, long Unknown, long Named, long Failures) last;

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        Summarize("at shutdown", always: true);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(Every, timeProvider, stoppingToken);
                Summarize("last 5 minutes", always: false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private void Summarize(string window, bool always)
    {
        var now = (Compiled: shadow.QueriesCompiled, Known: shadow.KnownUnfilteredQueries, Unknown: shadow.UnknownUnfilteredQueries, Named: shadow.NamedAllTenantsQueries, Failures: shadow.Failures);
        var due = timeProvider.GetUtcNow() - lastWritten >= Heartbeat;
        if (always || due || now != last)
        {
            lastWritten = timeProvider.GetUtcNow();
            var unknown = shadow.UnknownEntries;
            logger.LogInformation("Tenant filter shadow, {Window}: {Compiled} query shapes compiled, {Unfiltered} without a TenantId condition ({Known} known, {Unknown} unknown), "
                + "{Named} named all-tenants reads, {Failed} failed; since start {TotalUnfiltered} unfiltered shapes ({TotalKnown} known, {TotalUnknown} unknown) in {Distinct} (entity, caller) pairs, "
                + "{UnknownPairs} of them unknown, analysis {Microseconds:F0} microseconds in total; unknown pairs: {Pairs}",
                window, now.Compiled - last.Compiled, now.Known + now.Unknown - last.Known - last.Unknown, now.Known - last.Known, now.Unknown - last.Unknown,
                now.Named - last.Named, now.Failures - last.Failures, now.Known + now.Unknown, now.Known, now.Unknown, shadow.UnnamedEntries.Count,
                unknown.Count, shadow.AnalysisMicroseconds, unknown.Count == 0 ? "none" : string.Join(", ", unknown.Take(MaxPairsListed).Select(x => $"{x.Entity}@{x.Caller} {x.Shapes}")));
        }
        last = now;
    }
}
