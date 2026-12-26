using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-011 F2: the global tenant filter behind Database:TenantFilter:Enforce (on by default since 21 Dec 2026). Off the model carries no query filter and the
// SQL is the SQL of before; on, every root entity with a TenantId carries the one named filter, and without a scope the SQL is still
// the unfiltered SQL (EF folds the null scope away). No database is needed: models and SQL text only.
public sealed class TenantQueryFilterTests
{
    private const string Connection = "Host=localhost;Port=5432;Database=metadata-only;Username=metadata-only;Password=metadata-only";

    internal static AppDbContext Context(bool enforced, Guid? tenantId = null)
    {
        var scope = new TenantQueryScope(enforced);
        if (tenantId is { } tenant) scope.Use(tenant);
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Connection).Options;
        return enforced ? TestDb.New(options, TimeProvider.System, scope) : TestDb.WithoutTenantFilter(options, "The model with the switch off is what this class compares.", scope);
    }

    // A context made the way the migrator and the lease writes make theirs: with `new` and no scope.
    private static AppDbContext Unscoped() =>
        TestDb.WithoutTenantFilter(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Connection).Options, "A context made without a scope is what the filtered one is compared with.");

    private static int FilterCount(AppDbContext db) => db.Model.GetEntityTypes().Sum(entity => entity.GetDeclaredQueryFilters().Count);

    [Fact]
    public void Off_the_model_carries_no_query_filter_like_a_context_made_without_a_scope()
    {
        using var plain = Unscoped();
        using var off = Context(enforced: false);
        using var offWithScope = Context(enforced: false, Guid.NewGuid());
        Assert.Equal(0, FilterCount(plain));
        Assert.Equal(0, FilterCount(off));
        Assert.Equal(0, FilterCount(offWithScope));
        Assert.False(off.TenantFilterEnforced);
        // The same cached model (one cache entry for "off"): nothing of the filtered model leaks into it.
        Assert.Same(plain.Model, off.Model);
    }

    [Fact]
    public void On_every_root_entity_with_a_TenantId_carries_the_named_filter_and_no_other_entity_does()
    {
        using var on = Context(enforced: true);
        Assert.True(on.TenantFilterEnforced);
        var roots = on.Model.GetEntityTypes().Where(entity => entity.BaseType is null && !entity.IsOwned()).ToList();
        var expected = roots.Where(entity => entity.FindProperty("TenantId") is not null).Select(entity => entity.ClrType.Name).Order(StringComparer.Ordinal).ToList();
        var filtered = roots.Where(entity => entity.FindDeclaredQueryFilter(TenantQueryFilter.Name) is not null).Select(entity => entity.ClrType.Name).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(expected, filtered);
        Assert.Equal(filtered.Count, FilterCount(on));
        // The inventory's tenant kinds are what is covered: "global" never, every "tenant" and "tenant-nullable" root yes.
        var inventory = ArchitectureTests.TenantEntityInventoryTests.Pinned();
        Assert.DoesNotContain(inventory.Where(row => row.Kind == "global").Select(row => row.Name), name => filtered.Contains(name));
        Assert.Contains("Product", filtered);
        Assert.Contains("UserSession", filtered);
        Assert.Contains("CatalogMapping", filtered);
        Assert.DoesNotContain("Tenant", filtered);
        Assert.DoesNotContain("SharedReferenceItem", filtered);
        using var off = Context(enforced: false);
        Assert.NotSame(off.Model, on.Model);
    }

    // The SQL with the switch off is the SQL of a context made the way it was before F2 (`new`, no scope): no filter condition and no filter
    // parameter in any query, a job's scope changes nothing, and a marked read is the same statement. With the switch on but no scope (the
    // scheduler, the upkeep loops, start-up) EF sends the filter with its "no scope" switch set to true ("@ef_filter__… = True OR …"), which
    // PostgreSQL folds away when it plans the statement; the rows are the same (TenantQueryFilterPostgreSqlTests).
    [Fact]
    public void Off_sends_the_SQL_of_before_and_on_without_a_scope_only_adds_a_true_switch()
    {
        var tenant = Guid.NewGuid();
        using var before = Unscoped();
        using var off = Context(enforced: false);
        using var offInAJob = Context(enforced: false, tenant);
        using var onNoScope = Context(enforced: true);
        foreach (var query in Queries(tenant))
        {
            var sql = query(off).ToQueryString();
            Assert.Equal(query(before).ToQueryString(), sql);
            Assert.Equal(sql, query(offInAJob).ToQueryString());
            Assert.DoesNotContain("ef_filter", sql, StringComparison.Ordinal);
            Assert.Contains("ef_filter__", query(onNoScope).ToQueryString(), StringComparison.Ordinal);
            Assert.Contains("='True'", query(onNoScope).ToQueryString(), StringComparison.Ordinal);
        }
        Assert.Equal(off.Products.Where(x => x.Title == "a").ToQueryString(), off.Products.AcrossTenants("Product@ProductModelScan.TenantsAsync").Where(x => x.Title == "a").ToQueryString());
        Assert.Equal(off.Products.Where(x => x.Title == "a").ToQueryString(), onNoScope.Products.AcrossTenants("Product@ProductModelScan.TenantsAsync").Where(x => x.Title == "a").ToQueryString());
    }

    [Fact]
    public void With_a_scope_the_filter_adds_the_tenant_condition_and_a_marked_read_goes_past_it()
    {
        var tenant = Guid.NewGuid();
        using var scoped = Context(enforced: true, tenant);
        using var off = Context(enforced: false);
        var filtered = scoped.Products.Where(x => x.Title == "a").ToQueryString();
        Assert.Contains("\"TenantId\" = @", filtered, StringComparison.Ordinal);
        Assert.NotEqual(off.Products.Where(x => x.Title == "a").ToQueryString(), filtered);
        Assert.Equal(off.Products.Where(x => x.Title == "a").ToQueryString(),
            scoped.Products.AcrossTenants("Product@ProductModelScan.TenantsAsync").Where(x => x.Title == "a").ToQueryString());
        // A tenant-nullable entity keeps the installation's own rows (no tenant) in sight.
        var issues = scoped.OperationalIssues.Where(x => x.Code == "X").ToQueryString();
        Assert.Contains("\"TenantId\" IS NULL", issues, StringComparison.Ordinal);
    }

    private static IEnumerable<Func<AppDbContext, IQueryable<object>>> Queries(Guid tenant) =>
    [
        db => db.Products.Where(x => x.TenantId == tenant).OrderBy(x => x.Id).Select(x => (object)x.Id),
        db => db.IntegrationJobs.Where(x => x.Status == JobStatus.Pending).OrderBy(x => x.CreatedAt).Select(x => (object)x.Id),
        db => db.OperationalIssues.Where(x => x.TenantId == null || x.TenantId == tenant).Select(x => (object)x.Id),
        db => db.Orders.Where(x => x.TenantId == tenant && db.OrderLines.Any(line => line.TenantId == tenant && line.OrderId == x.Id)).Select(x => (object)x.Id),
        db => db.UserSessions.Where(x => x.TokenHash == "t").Select(x => (object)x.Id),
    ];

    [Fact]
    public void The_scope_takes_the_request_tenant_once_known_and_serves_one_tenant()
    {
        var request = new MutableTenantAccessor();
        var scope = new TenantQueryScope(true, request);
        Assert.Null(scope.TenantId);
        var tenant = Guid.NewGuid();
        request.Current = new TenantContext(Guid.NewGuid(), tenant, "OWNER");
        Assert.Equal(tenant, scope.TenantId);
        request.Current = null;
        Assert.Equal(tenant, scope.TenantId);

        var job = new TenantQueryScope(false);
        job.Use(tenant);
        job.Use(tenant);
        Assert.Equal(tenant, job.TenantId);
        Assert.Throws<InvalidOperationException>(() => job.Use(Guid.NewGuid()));
        Assert.Throws<ArgumentException>(() => Enumerable.Empty<Product>().AsQueryable().AcrossTenants(" "));
    }

    // The container reads the switch once and gives every AppDbContext of a scope that scope's TenantQueryScope. Absent, the code
    // default holds: on since 21 Dec 2026.
    [Theory]
    [InlineData(null, true)]
    [InlineData("false", false)]
    [InlineData("true", true)]
    public void The_container_builds_contexts_with_the_switch(string? value, bool enforced)
    {
        var settings = new Dictionary<string, string?>
        {
            ["ConnectionStrings:AppDb"] = Connection,
            ["Security:CredentialKey"] = Convert.ToBase64String(new byte[32]),
            ["MARKETPLACEHUB_ENVIRONMENT"] = "PILOT_LOCAL",
            ["DataProtection:KeysRoot"] = Path.Combine(Path.GetTempPath(), "marketplacehub-tenant-filter-keys"),
            [TenantQueryFilter.SwitchKey] = value,
        };
        var services = new ServiceCollection().AddLogging();
        services.AddMarketplaceInfrastructure(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var tenantScope = scope.ServiceProvider.GetRequiredService<TenantQueryScope>();
        tenantScope.Use(Guid.NewGuid());
        Assert.Equal(enforced, db.TenantFilterEnforced);
        Assert.Equal(tenantScope.TenantId, db.TenantFilterTenantId);
        Assert.Equal(enforced, FilterCount(db) > 0);
    }

    private sealed class MutableTenantAccessor : ITenantContextAccessor
    {
        public TenantContext? Current { get; set; }
    }
}
