using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// ARC-011 F5 (27 Dec 2026): two checks behind the global tenant filter (TenantQueryFilter), each with its own switch, "shadow" (the
// default: it counts and names, nothing is refused) or "enforce" (it also refuses):
//   - the write guard (Database:TenantWriteGuard), a step of every save (SaveHooks.TenantWriteGuard): a row the save adds, changes or
//     deletes belongs to the tenant of the context's DI scope, and the TenantId of a stored row never changes. A scope without a tenant
//     (a loop that serves every tenant) is held to the second rule only. Bulk updates, bulk deletes and raw SQL do not pass a save: the
//     filter and the raw SQL inventory cover those;
//   - the scope requirement (Database:TenantScopeRequired): a query the tenant filter covers runs either in a scope with a tenant or
//     past the filter by its registered name (TenantQueryFilter.AcrossTenants). A query that runs with neither reads every tenant's rows
//     without saying so. EF reads the scope's tenant each time a filtered query runs (AppDbContext.TenantFilterTenantId), so every such
//     run is seen, not only the first compile of its shape (which is all the tenant filter shadow sees).
// Counted per process, by the entity and the method that asked (never an id, a value or a query); the five-minute line of
// TenantIsolationChecksReport is what the switch to "enforce" is judged by. A context made with `new` has no scope and is not seen here;
// AppDbContextConstructionArchitectureTests keeps the list of those.
public sealed class TenantIsolationChecks(bool enforceWrites, bool enforceScope, ILogger<TenantIsolationChecks>? logger = null)
{
    public const string WriteGuardKey = "Database:TenantWriteGuard";
    public const string ScopeRequiredKey = "Database:TenantScopeRequired";

    // Naming a caller reads the stack (tens of microseconds): at most this many a second in each process, the rest is only counted.
    private const int MaxNamedPerSecond = 200;
    private const string NotNamed = "(not named)";

    public enum Finding
    {
        // A row of another tenant than the scope's.
        ForeignRow,
        // A stored row whose TenantId the save changes.
        MovedRow,
        // A filtered query without a tenant and without a registered path.
        UnscopedQuery,
    }

    // Path: Entity@Type.Method for a write, Type.Method for a query (the filter does not know the entity it is asked for).
    public sealed record Entry(Finding Finding, string Path, long Count);

    private readonly ConcurrentDictionary<(Finding Finding, string Path), long> found = new();
    private long rowsChecked, registeredWrites, scopedReads, failures;
    private long namingSecond;
    private int namedInSecond;

    public bool EnforcesWrites { get; } = enforceWrites;
    public bool EnforcesScope { get; } = enforceScope;

    public long RowsChecked => Interlocked.Read(ref rowsChecked);
    public long RegisteredWrites => Interlocked.Read(ref registeredWrites);
    public long ScopedReads => Interlocked.Read(ref scopedReads);
    public long Failures => Interlocked.Read(ref failures);
    public long CountOf(Finding finding) => found.Where(x => x.Key.Finding == finding).Sum(x => x.Value);
    public IReadOnlyList<Entry> Entries => [.. found.Select(x => new Entry(x.Key.Finding, x.Key.Path, x.Value)).OrderByDescending(x => x.Count).ThenBy(x => x.Path, StringComparer.Ordinal)];

    // Only the word "enforce" refuses; anything else counts.
    internal static bool Enforces(string? value) => string.Equals(value?.Trim(), "enforce", StringComparison.OrdinalIgnoreCase);

    // Writes that touch another tenant's row, or give a stored row its tenant, on purpose. Key Entity@Type.Method (the method that saves).
    internal static readonly FrozenDictionary<string, string> RegisteredWritePaths = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["TenantMembership@WorkspaceInvitationEndpoints.AcceptAsync"] = "Accepting an invitation adds the person's membership of the inviting workspace, not of the one signed into.",
        ["AuditLog@WorkspaceInvitationEndpoints.AcceptAsync"] = "The answer to an invitation is recorded in the inviting workspace's log.",
        ["AuditLog@WorkspaceInvitationEndpoints.DeclineAsync"] = "The answer to an invitation is recorded in the inviting workspace's log.",
        ["UserSession@WorkspaceInvitationEndpoints.AcceptAsync"] = "A session opened without a workspace, for an invitation, goes on in the workspace it accepts.",
        ["AuditLog@AuthEndpoints.LoginAsync"] = "A person signed into one workspace signs into another: the sign-in is recorded in the one signed into.",
        ["UserSession@AuthEndpoints.LoginAsync"] = "A person signed into one workspace signs into another: the new session is the other workspace's.",
        ["UserSession@AuthEndpoints.RevokeSessionAsync"] = "A person ends a session of their own in another workspace than the one signed into (found by the person).",
        ["UserSession@AuthEndpoints.ChangePasswordAsync"] = "A session opened without a workspace takes the person's own once the forced password change is done.",
        ["UserSession@AuthEndpoints.FinishMfaSignInAsync"] = "A session waits for the second factor without a workspace and takes the chosen one after it.",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    // The save's step; nothing for a context whose scope no container made.
    internal static void CheckWrites(AppDbContext db)
    {
        if (db.TenantChecks is not { } checks) return;
        if (checks.EnforcesWrites) checks.Check(db);
        else checks.Counted(() => checks.Check(db));
    }

    // Counting only: whatever a check runs into, the save and the query it looks at go on.
    private void Counted(Action check)
    {
        try { check(); }
        catch (Exception) { Interlocked.Increment(ref failures); }
    }

    private void Check(AppDbContext db)
    {
        List<(Finding Finding, string Entity)>? broken = null;
        string? caller = null;
        var scope = db.TenantScopeId;
        foreach (var entry in db.ChangeTracker.Entries())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted)) continue;
            if (entry.Metadata.FindProperty(TenantQueryFilter.TenantIdName) is not { } property) continue;
            Interlocked.Increment(ref rowsChecked);
            var tenant = entry.Property(property);
            if (entry.State == EntityState.Modified && tenant.IsModified && !Equals(tenant.OriginalValue, tenant.CurrentValue)) Note(Finding.MovedRow, entry);
            // The installation's own rows (no tenant) stand in sight of every scope, as they do for the filter.
            else if (scope is { } own && tenant.CurrentValue is { } value && !Equals(value, own)) Note(Finding.ForeignRow, entry);
        }
        if (broken is null || !EnforcesWrites) return;
        throw new TenantWriteRefusedException(string.Join(", ", broken.Select(x => $"{x.Finding} {x.Entity}").Distinct(StringComparer.Ordinal)), caller!);

        void Note(Finding finding, EntityEntry entry)
        {
            // Refusing needs the caller's name whatever the budget says (a registered path is let through by it).
            caller ??= EnforcesWrites || MayName() ? Caller(IsSaveFrame) : NotNamed;
            var entity = entry.Metadata.ClrType.Name;
            var path = $"{entity}@{caller}";
            if (RegisteredWritePaths.ContainsKey(path)) { Interlocked.Increment(ref registeredWrites); return; }
            Add(finding, path, EnforcesWrites);
            (broken ??= []).Add((finding, entity));
        }
    }

    // A filtered query is about to run: EF asks for the scope's tenant twice each time it runs, however many filtered tables it has
    // (the counts are of these reads, not of queries).
    internal Guid? OnFilteredQuery(Guid? scope)
    {
        if (scope is not null) { Interlocked.Increment(ref scopedReads); return scope; }
        if (!EnforcesScope)
        {
            Counted(() => Add(Finding.UnscopedQuery, MayName() ? Caller(IsFilterFrame) : NotNamed, refused: false));
            return null;
        }
        var caller = Caller(IsFilterFrame);
        Add(Finding.UnscopedQuery, caller, refused: true);
        throw new TenantScopeMissingException(caller);
    }

    // Each path is written once as it is first seen; refusals are written every time.
    private void Add(Finding finding, string path, bool refused)
    {
        var first = found.AddOrUpdate((finding, path), 1, (_, count) => count + 1) == 1;
        if (refused) logger?.LogError("Tenant isolation: {Finding} refused, asked by {Path}", finding, path);
        else if (first) logger?.LogInformation("Tenant isolation (counting only): {Finding}, asked by {Path}", finding, path);
    }

    private bool MayName()
    {
        var second = Environment.TickCount64 / 1000;
        if (Interlocked.Exchange(ref namingSecond, second) != second) Interlocked.Exchange(ref namedInSecond, 0);
        return Interlocked.Increment(ref namedInSecond) <= MaxNamedPerSecond;
    }

    private static bool IsSaveFrame(Type type, string method) => type == typeof(AppDbContext);
    private static bool IsFilterFrame(Type type, string method) => type == typeof(AppDbContext) && method == $"get_{nameof(AppDbContext.TenantFilterTenantId)}";

    // The innermost method of our own code on the stack, outside this check: the one that asked. EF starts a query and a save on the
    // caller's own stack, before the first wait.
    private static string Caller(Func<Type, string, bool> skipped)
    {
        foreach (var frame in new StackTrace(skipFrames: 1, fNeedFileInfo: false).GetFrames())
        {
            var method = frame.GetMethod();
            if (method?.DeclaringType is not { Namespace: { } space } type || !space.StartsWith("MarketplaceHub.", StringComparison.Ordinal)) continue;
            var outer = type;
            while (outer.DeclaringType is { } declaring) outer = declaring;
            if (outer == typeof(TenantIsolationChecks) || outer == typeof(TenantQueryScope) || TenantFilterShadow.IsSharedRead(outer) || skipped(outer, method.Name)) continue;
            return TenantFilterShadow.Label(method);
        }
        return "(unknown)";
    }
}

// Not InvalidOperationException, which many handlers take for a database fault they may go on from (DatabaseFaults.IsStoreFault): a
// refusal is a bug in the caller and goes up to the job or the host that logs it.
public sealed class TenantWriteRefusedException(string what, string caller)
    : Exception($"TENANT_WRITE_REFUSED: the save was refused before anything was written ({what}), asked by {caller}.");

public sealed class TenantScopeMissingException(string caller)
    : Exception($"TENANT_SCOPE_MISSING: a query on tenant rows ran without a tenant and without a registered all-tenants path, asked by {caller}.");

// The checks' line every five minutes (when something changed, at least once an hour) and at shutdown: what each one counted since the
// process started and the paths it found, the most frequent first.
internal sealed class TenantIsolationChecksReport(TenantIsolationChecks checks, ILogger<TenantIsolationChecksReport> logger, TimeProvider timeProvider) : Microsoft.Extensions.Hosting.BackgroundService
{
    internal const int MaxPathsListed = 60;
    internal TimeSpan Every { get; init; } = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Heartbeat = TimeSpan.FromHours(1);
    private DateTimeOffset writtenAt = timeProvider.GetUtcNow();
    private (long Foreign, long Moved, long Unscoped, long Failures) written;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(Every, timeProvider, stoppingToken);
                Write(always: false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        Write(always: true);
    }

    private void Write(bool always)
    {
        var now = (checks.CountOf(TenantIsolationChecks.Finding.ForeignRow), checks.CountOf(TenantIsolationChecks.Finding.MovedRow), checks.CountOf(TenantIsolationChecks.Finding.UnscopedQuery), checks.Failures);
        if (!always && now == written && timeProvider.GetUtcNow() - writtenAt < Heartbeat) return;
        (written, writtenAt) = (now, timeProvider.GetUtcNow());
        var entries = checks.Entries;
        logger.LogInformation("Tenant isolation checks since start: write guard {WriteMode}, {Rows} rows checked, {Foreign} of another tenant, {Moved} moved to another tenant, {Registered} on registered paths; "
            + "scope requirement {ScopeMode}, {Scoped} filter reads with a tenant, {Unscoped} without one or a registered path; {Failed} checks failed; {Paths} paths: {List}",
            checks.EnforcesWrites ? "enforce" : "shadow", checks.RowsChecked, now.Item1, now.Item2, checks.RegisteredWrites,
            checks.EnforcesScope ? "enforce" : "shadow", checks.ScopedReads, now.Item3, now.Item4, entries.Count,
            entries.Count == 0 ? "none" : string.Join(", ", entries.Take(MaxPathsListed).Select(x => $"{x.Finding} {x.Path} {x.Count}")));
    }
}
