using System.Collections.Frozen;
using System.Linq.Expressions;
using MarketplaceHub.Application;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// ARC-011 F2 (19 Dec 2026): the tenant whose rows the global tenant filter lets the AppDbContext of one DI scope see. One per scope:
// the API's request scope takes the signed-in request's tenant (ITenantContextAccessor, read when a query runs, so the session lookup
// that runs before the sign-in is known sees no scope); the worker gives a leased job's scope the job's tenant (Use). Every other
// scope (the scheduler, the upkeep loops, start-up, the API's background loops, a context made with `new`) has none, and the filter
// then lets every row through: those paths work exactly as without it (fail-open; F5, TenantIsolationChecks, counts them and refuses them once enforced).
public sealed class TenantQueryScope(bool enforced, ITenantContextAccessor? request = null, TenantIsolationChecks? checks = null, TenantQuotas? quotas = null)
{
    private Guid? tenantId;

    // Database:TenantFilter:Enforce, read at start-up: whether the model carries the filter at all (on by default, EnforcedByDefault). Off, the model has no
    // query filter: the model, the SQL and every result are those of before F2.
    public bool Enforced { get; } = enforced;

    // The write guard and the scope requirement (F5); null where no container made the scope.
    internal TenantIsolationChecks? Checks { get; } = checks;

    // What the workspaces may use; null where no container made the scope.
    internal TenantQuotas? Quotas { get; } = quotas;

    // The scope's tenant, null for none. A request's tenant is kept once known (its claims do not change within the request).
    public Guid? TenantId => tenantId ??= request?.Current?.TenantId;

    // The leased job's tenant, for the job's own scope. A scope serves one tenant: a second, different one is a bug in the caller.
    public void Use(Guid tenant)
    {
        if (tenantId is { } current && current != tenant)
            throw new InvalidOperationException("This DI scope already serves another tenant; a job's scope is opened for its own tenant only (ARC-011).");
        tenantId = tenant;
    }

    // One tenant's part of a loop that serves the tenants one after another in one scope: until the disposal the scope is that tenant's,
    // then nobody's again, as it was. Within a scope that already serves this tenant (a request, a job) it changes nothing; within another
    // tenant's it throws, as Use does.
    public IDisposable Serve(Guid tenant)
    {
        if (TenantId == tenant) return Part.Nothing;
        Use(tenant);
        return new Part(this);
    }

    private sealed class Part(TenantQueryScope? scope) : IDisposable
    {
        internal static readonly Part Nothing = new(null);

        public void Dispose()
        {
            if (scope is null) return;
            scope.tenantId = null;
            scope = null;
        }
    }
}

public static class TenantScopes
{
    // A new DI scope that serves this tenant from its first query on. For work whose tenant is not the caller's: an address that names
    // its tenant itself is opened by whoever holds it, also by a person signed into another workspace, whose request scope hides the rows.
    public static AsyncServiceScope CreateTenantScope(this IServiceScopeFactory scopes, Guid tenant)
    {
        var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<TenantQueryScope>().Use(tenant);
        return scope;
    }

    // The part of a loop over every tenant that works on this one, for its context: `using (db.ServeTenant(tenantId)) { ... }`
    // (TenantQueryScope.Serve). Every query and save of the part sees and may change that tenant's rows only; the read that lists the
    // tenants stands outside it and names itself (TenantQueryFilter.AcrossTenants). A context made with `new` has no scope: nothing changes.
    public static IDisposable? ServeTenant(this AppDbContext db, Guid tenant) => db.TenantScope?.Serve(tenant);

    // The same for what a save starts by itself (a hook): inside a request, a job or a loop's part the scope stays the caller's; a save
    // outside every scope, which may hold rows of several tenants, gives each tenant its own part.
    public static IDisposable? ServeTenantIfNone(this AppDbContext db, Guid tenant) => db.TenantScopeId is null ? db.ServeTenant(tenant) : null;
}

// ARC-011 F2: the global tenant filter. With Database:TenantFilter:Enforce on, every root entity with a TenantId (the kinds "tenant"
// and "tenant-nullable" of TenantEntityInventory.txt) carries one named query filter, Name:
//   scope == null || row.TenantId == scope                          (tenant)
//   scope == null || row.TenantId == null || row.TenantId == scope   (tenant-nullable: the installation's own rows stay visible)
// where scope is TenantQueryScope.TenantId of the context's DI scope, read each time the query runs. With no scope EF drops the whole
// condition (a null parameter is folded before the SQL is made), so the SQL is the one without the filter. The hand-written
// TenantId conditions stay (F4 removes them file by file); the filter is the second line of defence, not the first.
// Raw SQL (Database.SqlQuery, ExecuteSql) is not filtered: its TenantId parameter stays its own guard.
// A read that crosses tenants on purpose passes the filter only through AcrossTenants, naming its registered path; nothing else in
// src may call IgnoreQueryFilters (TenantQueryFilterArchitectureTests).
public static class TenantQueryFilter
{
    // The filter's name (EF 10 named query filters): AcrossTenants ignores this filter only, never another one.
    public const string Name = "Tenant";

    // On by code default since 21 Dec 2026 (owner's decision of 19 Dec: on through the code default after a clean shadow window; the
    // shadow had no unknown pair in the api or the worker since 20 Dec 02:19Z). The one-line way back is the setting itself:
    // MARKETPLACEHUB_TENANT_FILTER_ENFORCE=false in production.env and a redeploy (docs/RUNBOOK-GERI-ALMA.md, "Kiracı filtresi").
    public const string SwitchKey = "Database:TenantFilter:Enforce";
    public const bool EnforcedByDefault = true;

    internal const string TenantIdName = "TenantId";
    private static readonly string[] Names = [Name];

    // Adds the filter to every root entity type with a TenantId; called by AppDbContext.OnModelCreating only when the switch is on.
    // The scope is read through the context (EF turns the context's member into a query parameter evaluated per execution).
    internal static void Apply(ModelBuilder builder, AppDbContext context)
    {
        var scope = Expression.Property(Expression.Constant(context), nameof(AppDbContext.TenantFilterTenantId));
        var noTenant = Expression.Constant(null, typeof(Guid?));
        foreach (var entity in builder.Model.GetEntityTypes().Where(entity => entity.BaseType is null && !entity.IsOwned()).ToList())
        {
            if (entity.FindProperty(TenantIdName) is not { } property) continue;
            if ((Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType) != typeof(Guid))
                throw new InvalidOperationException($"{entity.ClrType.Name}.TenantId is not a Guid; the tenant filter cannot cover it (ARC-011).");
            var row = Expression.Parameter(entity.ClrType, "row");
            Expression tenant = property.PropertyInfo is { } info
                ? Expression.Property(row, info)
                : Expression.Call(typeof(EF), nameof(EF.Property), [property.ClrType], row, Expression.Constant(TenantIdName));
            if (tenant.Type != typeof(Guid?)) tenant = Expression.Convert(tenant, typeof(Guid?));
            Expression own = Expression.Equal(tenant, scope);
            if (property.IsNullable) own = Expression.OrElse(Expression.Equal(tenant, noTenant), own);
            builder.Entity(entity.ClrType).HasQueryFilter(Name, Expression.Lambda(Expression.OrElse(Expression.Equal(scope, noTenant), own), row));
        }
    }

    // The one way past the filter. `paths` name the read as Entity@Type.Method (a query built in one place and run by several callers
    // names each, as the shadow does) and must be registered (IsRegistered): a known path of the tenant filter shadow that reads every
    // tenant or comes before the tenant (TenantFilterShadowKnownPaths, categories AllTenants and BeforeTenant), or a Crossings entry
    // below. The reason is the registry's; TenantQueryFilterArchitectureTests holds every call to it. EF ignores the filter for the
    // whole query, its subqueries included. With the switch off it changes no SQL (there is no filter to ignore).
    public static IQueryable<T> AcrossTenants<T>(this IQueryable<T> query, params string[] paths) where T : class
    {
        if (paths.Length == 0 || paths.Any(string.IsNullOrWhiteSpace)) throw new ArgumentException("A read past the tenant filter names its registered path.", nameof(paths));
        return query.IgnoreQueryFilters(Names);
    }

    // Reads that cross tenants on purpose while a tenant scope may be set, and that the shadow never lists because it sees a TenantId
    // in them (it counts any TenantId reference as a filter): a person's own rows across the workspaces they belong to, and the
    // installation's own reads made inside a signed-in request. Key Entity@Type.Method (the method that builds the query).
    internal static readonly FrozenDictionary<string, string> Crossings = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["BootstrapState@AlertEmailSettingsService.HostTenantQuery"] = "The tenant the server was bootstrapped with, whose alert e-mail settings the host uses.",
        ["BootstrapState@OffsiteBackupSettingsService.HostTenantAsync"] = "The tenant the server was bootstrapped with, whose settings the installation's backup uses, whichever tenant asks.",
        ["IntegrationJob@JobLeaseService.TryLeaseAsync"] = "The lease takes the next runnable job of any tenant (the worker's lanes; its SQL locks the row, so no filter may wrap it); an inline run names its own job.",
        ["PlatformConnection@ConnectionOpeningService.DueAsync"] = "The scheduler leader walks every open tenant's new stores that wait to be opened or for their first send; each is served in a scope of its tenant.",
        ["PlatformConnection@ConnectedStoreCatchUp.DueAsync"] = "The scheduler leader walks the other firms' stores connected before a store opened by itself; each is served in a scope of its tenant.",
        ["IntegrationJob@OrderReadStalls.ActivationImportsAsync"] = "The activation imports of the connections JudgeAsync listed, of every tenant when the health probe asks for the installation.",
        ["OperationalIssue@LaneWaitMonitor.OpenAlertsAsync"] = "The open lane alerts of every firm for the Admin Paneli's queue screen, each named with its firm.",
        ["PlatformConnection@WebhookRouteLookup.ActiveRouteTenantAsync"] = "A webhook address (public id and route token) names its tenant before any is known.",
        ["PlatformConnection@OrderReadStalls.JudgeAsync"] = "The order read health probe judges every tenant's connections when it is asked for the whole installation (no tenant given).",
        ["PushDevice@PushDeviceStore.RegisterAsync"] = "A phone has one owner: registering it takes it from whichever user and workspace had it.",
        ["StoreClaim@StoreClaims.UsedElsewhereAsync"] = "Whether another tenant connected this store first: the answer is yes or no, never whose it is.",
        ["TenantInvitation@WorkspaceInvitationEndpoints.ListAsync"] = "A person's own invitations come from other workspaces than the one signed into (filtered by the person).",
        ["TenantMembership@AuthEndpoints.ActiveTenantMemberships"] = "A person's own memberships across workspaces, to choose the workspace at sign-in (filtered by the person).",
        ["TenantMembership@HostWorkspace.HasMemberAsync"] = "Whether an account also works in the installation's own workspace: another workspace's administration does not reset its password or second factor.",
        ["TenantMembership@UserManagementEndpoints.ListAsync"] = "Which of this workspace's people also belong to another: their sign-ins there are not told here.",
        ["TenantMembership@UserManagementEndpoints.SharedAccountAsync"] = "Whether the account also belongs to another workspace: the other workspaces' memberships, on purpose.",
        ["TenantMembership@WorkspaceInvitationEndpoints.AcceptAsync"] = "Accepting adds a membership of the inviting workspace, not of the one signed into; the check reads that workspace.",
        ["TenantQuota@TenantQuotas.OwnAsync"] = "One workspace's own limits by its id, asked by the lanes' shares, which weigh every workspace's running jobs, and by the Admin Paneli in the installation's own workspace.",
        ["TenantSetting@AlertEmailSettingsService.HostSettingQuery"] = "The installation's alert e-mail settings are the bootstrapped tenant's, read whichever tenant or loop asks.",
        ["TenantSetting@PlatformContact.RowAsync"] = "How the installation's administrator is reached: one public text in the installation's own workspace, read whoever asks.",
        ["TenantSetting@TenantSecurityPolicy.RequiresMfaOfUserAsync"] = "The two-factor switch of each workspace a person is an owner or administrator of (the workspaces read just before, filtered by the person).",
        ["UserSession@OperationsSessionCheck.ValidSessions"] = "The realtime watcher checks the sessions behind every open connection, whatever their workspace.",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    // Whether a path may pass the filter.
    internal static bool IsRegistered(string path) => Crossings.ContainsKey(path)
        || TenantFilterShadowKnownPaths.Paths.TryGetValue(path, out var known)
            && known.Category is TenantFilterShadowKnownPaths.AllTenants or TenantFilterShadowKnownPaths.BeforeTenant;

    // EF caches one model per key: with this factory the filtered and the unfiltered model are two entries, so contexts with the switch
    // on and off can live in one process (the tests) and the unfiltered model is exactly the model of before F2.
    internal sealed class ModelCacheKeyFactory : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) => (context.GetType(), context is AppDbContext { TenantFilterEnforced: true }, designTime);
    }
}

// ARC-011 F2 (21 Dec 2026): one start-up line in each process saying whether the global tenant filter is in the model, so the live switch
// can be read from the logs (the read-only checks cannot read a container's environment): "Tenant filter (ARC-011 F2) is on" or "is off".
internal sealed class TenantQueryFilterStartup(bool enforced, ILogger<TenantQueryFilterStartup> logger) : Microsoft.Extensions.Hosting.IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (enforced)
            logger.LogInformation("Tenant filter (ARC-011 F2) is on: requests and jobs see only their own tenant's rows; unscoped loops see every row; back: {Key}=false and a redeploy", TenantQueryFilter.SwitchKey);
        else
            logger.LogWarning("Tenant filter (ARC-011 F2) is off ({Key}=false): queries rely on their own TenantId conditions only", TenantQueryFilter.SwitchKey);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
