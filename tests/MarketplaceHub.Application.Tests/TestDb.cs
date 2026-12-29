using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace MarketplaceHub.Application.Tests;

// ARC-011 F2, 86-3: the one place a test gets an AppDbContext it makes itself. Its model carries the global tenant filter as on live
// (TenantQueryFilter, on by code default): without a tenant every row is seen, as by the worker's loops; with one only that tenant's rows,
// as by a signed-in request or a leased job. A test that is about the model without the filter asks for it by name and says why
// (WithoutTenantFilter). TestDbContextArchitectureTests fails for a context made any other way, so a new test has the filter too.
internal static class TestDb
{
    private const int MinimumReasonLength = 15;

    // The switch's own variable, which the API test hosts read too, turns the filter off for a run: Database__TenantFilter__Enforce=false
    // (docs/RUNBOOK-GERI-ALMA.md, 16).
    internal static readonly bool TenantFilterOn = bool.TryParse(Environment.GetEnvironmentVariable("Database__TenantFilter__Enforce"), out var enforced) ? enforced : TenantQueryFilter.EnforcedByDefault;

    // ARC-011 F5: a save of our code that writes another tenant's row, or moves one, fails here before live counts it. The scope
    // requirement only counts: a test's own contexts have no tenant.
    internal static readonly TenantIsolationChecks Checks = new(enforceWrites: true, enforceScope: false);

    internal static AppDbContext New(DbContextOptions<AppDbContext> options, TimeProvider? clock = null) =>
        new(options, clock ?? TimeProvider.System, new TenantQueryScope(TenantFilterOn, checks: Checks));

    // The context of one tenant's request or job; what it sees is the point of the test, so the run's switch does not turn it off.
    internal static AppDbContext NewFor(Guid tenantId, DbContextOptions<AppDbContext> options, TimeProvider? clock = null)
    {
        var scope = new TenantQueryScope(enforced: true, checks: Checks);
        scope.Use(tenantId);
        return New(options, clock, scope);
    }

    // The context of a scope the test holds itself (a container's, or one given its tenant later).
    internal static AppDbContext New(DbContextOptions<AppDbContext> options, TimeProvider? clock, TenantQueryScope scope) =>
        scope.Enforced || !TenantFilterOn ? new(options, clock ?? TimeProvider.System, scope)
            : throw new ArgumentException("This scope leaves the tenant filter out of the model; use TestDb.WithoutTenantFilter and say why (ARC-011).", nameof(scope));

    // The named way out: the model without the filter, for a test about that model (what `new AppDbContext(options)` gives the migrator and
    // the lease writes, or a scope with the switch off). `reason` is read by whoever meets the call.
    internal static AppDbContext WithoutTenantFilter(DbContextOptions<AppDbContext> options, string reason, TenantQueryScope? scope = null)
    {
        if (reason.Trim().Length < MinimumReasonLength) throw new ArgumentException("Say why this test runs without the tenant filter (ARC-011).", nameof(reason));
        if (scope is null) return new(options);
        return scope.Enforced ? throw new ArgumentException("This scope puts the tenant filter in the model.", nameof(scope)) : new(options, TimeProvider.System, scope);
    }

    // A container's context as the host registers it: one tenant scope per DI scope, which LeasedJobRunner gives the job's tenant.
    internal static IServiceCollection AddTestDb(this IServiceCollection services, DbContextOptions<AppDbContext> options) => services
        .AddScoped(_ => new TenantQueryScope(TenantFilterOn, checks: Checks))
        .AddScoped(provider => New(options, provider.GetService<TimeProvider>(), provider.GetRequiredService<TenantQueryScope>()));

    // For a container with scripted services and no context: a lease write opens its job's tenant scope all the same (LaneRuntime.LeaseWriteAsync).
    internal static IServiceCollection AddTestTenantScope(this IServiceCollection services) => services.AddScoped(_ => new TenantQueryScope(TenantFilterOn, checks: Checks));

    // The same through EF's AddDbContext, for a test about what a context reads from its own container.
    internal static IServiceCollection AddTestDbContext(this IServiceCollection services, Action<DbContextOptionsBuilder> configure)
    {
        services.TryAddSingleton(TimeProvider.System);
        return services.AddScoped(_ => new TenantQueryScope(TenantFilterOn, checks: Checks)).AddDbContext<AppDbContext>(configure);
    }
}
