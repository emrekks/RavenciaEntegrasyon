using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// A path that reads every tenant's rows on purpose names itself: queries compiled inside the scope are counted as named
// "all tenants" reads (with the reason) and not as queries that lost their tenant condition. It changes nothing for the query.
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

// ARC-011, F1 (10 Dec 2026): the shadow of a tenant filter that does not exist yet. EF is handed no global query filter and
// nothing is changed or refused; when EF starts to compile a query, the shadow reads its expression tree (TenantFilterAnalyzer)
// and counts the tenant-scoped roots whose chain carries no TenantId condition, by entity and by the code that asked.
// - It measures query SHAPES: EF compiles a shape once and caches it, and the shadow runs only on that compile, so a query that
//   runs a million times costs the shadow nothing after the first run (the time spent is summed: AnalysisMicroseconds). A shape
//   that EF compiles again (a restart, an evicted cache entry) counts again.
// - Nothing is logged but the entity name and the calling path (the method that asked, from the stack of the compile); no query
//   text, no parameter, no row. A warning is written once for each new (entity, caller) and at most MaxWarningsPerMinute a minute.
// - Every exception is caught and counted (Failures); EF is never told. Registered only when Database:TenantFilterShadow:Enabled
//   (default on) is true at start-up; off, no interceptor is added and the shadow costs nothing.
// - A flow inside TenantScope.AllTenants(reason) is counted as a named read (NamedAllTenants), not as a lost condition.
public sealed class TenantFilterShadow(ILogger<TenantFilterShadow>? logger = null) : IQueryExpressionInterceptor
{
    public const string SwitchKey = "Database:TenantFilterShadow:Enabled";
    private const int MaxWarningsPerMinute = 30;

    public sealed record Entry(string Entity, string Caller, string Origin, string? AllTenantsReason, long Shapes);

    private readonly ConcurrentDictionary<(string Entity, string Caller, string Origin, string? Reason), long> entries = new();
    private long compiled, tenantScoped, unfiltered, named, failures, analysisTicks;
    private long warningWindowStart;
    private int warningsInWindow;

    public long QueriesCompiled => Interlocked.Read(ref compiled);
    public long TenantScopedQueries => Interlocked.Read(ref tenantScoped);
    public long UnfilteredQueries => Interlocked.Read(ref unfiltered);
    public long NamedAllTenantsQueries => Interlocked.Read(ref named);
    public long Failures => Interlocked.Read(ref failures);
    public double AnalysisMicroseconds => Interlocked.Read(ref analysisTicks) * 1_000_000.0 / Stopwatch.Frequency;

    public IReadOnlyList<Entry> Entries => [.. entries.Select(x => new Entry(x.Key.Entity, x.Key.Caller, x.Key.Origin, x.Key.Reason, x.Value)).OrderBy(x => x.Entity, StringComparer.Ordinal).ThenBy(x => x.Caller, StringComparer.Ordinal)];

    // The shapes that lost their tenant condition and were not named.
    public IReadOnlyList<Entry> UnnamedEntries => [.. Entries.Where(x => x.AllTenantsReason is null)];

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
                if (reason is null) Interlocked.Increment(ref unfiltered);
                else Interlocked.Increment(ref named);
                foreach (var entity in roots.Distinct(StringComparer.Ordinal))
                    if (entries.AddOrUpdate((entity, caller, origin, reason), 1, (_, count) => count + 1) == 1 && reason is null) Warn(entity, caller);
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

    private void Warn(string entity, string caller)
    {
        if (logger is null) return;
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref warningWindowStart) > 60_000)
        {
            Interlocked.Exchange(ref warningWindowStart, now);
            Interlocked.Exchange(ref warningsInWindow, 0);
        }
        if (Interlocked.Increment(ref warningsInWindow) > MaxWarningsPerMinute) return;
        logger.LogWarning("Tenant filter shadow: a query on {Entity} was compiled without a TenantId condition, asked by {Caller}", entity, caller);
    }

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
            if (method is null || type is null || type.Namespace is null || !type.Namespace.StartsWith("MarketplaceHub.", StringComparison.Ordinal) || type == typeof(TenantFilterShadow)) continue;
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
            var candidate = type.Name.StartsWith('<') ? type.Name : name;
            var end = candidate.IndexOf('>', StringComparison.Ordinal);
            if (candidate.StartsWith('<') && end > 1) name = candidate[1..end];
            type = outer;
        }
        if (name.StartsWith('<') && name.IndexOf('>', StringComparison.Ordinal) is var close and > 1) name = name[1..close];
        return $"{type.Name}.{name}";
    }
}

// The five-minute line of the shadow, and the one at shutdown: how many query shapes were compiled, how many of them lost their
// tenant condition, how many were named all-tenants reads, what the analysis cost in total.
internal sealed class TenantFilterShadowStartup(TenantFilterShadow shadow, ILogger<TenantFilterShadowStartup> logger, TimeProvider timeProvider) : Microsoft.Extensions.Hosting.BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(5);
    private (long Compiled, long Unfiltered, long Named, long Failures) last;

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
        var now = (shadow.QueriesCompiled, shadow.UnfilteredQueries, shadow.NamedAllTenantsQueries, shadow.Failures);
        if (always || now != last)
            logger.LogInformation("Tenant filter shadow, {Window}: {Compiled} query shapes compiled, {Unfiltered} without a TenantId condition, {Named} named all-tenants reads, "
                + "{Failed} failed; since start {TotalUnfiltered} unfiltered shapes in {Distinct} (entity, caller) pairs, analysis {Microseconds:F0} microseconds in total; pairs: {Pairs}",
                window, now.QueriesCompiled - last.Compiled, now.UnfilteredQueries - last.Unfiltered, now.NamedAllTenantsQueries - last.Named, now.Failures - last.Failures,
                shadow.UnfilteredQueries, shadow.UnnamedEntries.Count, shadow.AnalysisMicroseconds, string.Join(", ", shadow.UnnamedEntries.Take(40).Select(x => $"{x.Entity}@{x.Caller} {x.Shapes}")));
        last = (now.QueriesCompiled, now.UnfilteredQueries, now.NamedAllTenantsQueries, now.Failures);
    }
}
