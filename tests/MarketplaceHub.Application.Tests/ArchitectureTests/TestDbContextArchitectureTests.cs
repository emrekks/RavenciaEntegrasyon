using System.Reflection;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// 86-3 (26 Dec 2026): the tests' contexts carry the tenant filter as live does. Some 55 test files made their own AppDbContext without it, so a
// query the filter breaks or changes passed there. Every context a test makes now comes from TestDb, which puts the filter in the model;
// TestDb.WithoutTenantFilter is the named way out. The compiled tests are read, not their text: `new AppDbContext(...)`, a target-typed
// `=> new(...)` and one inside a lambda or an async method are the same instruction.
public sealed class TestDbContextArchitectureTests
{
    private static readonly string[] Makers = ["AddDbContext", "AddDbContextPool", "AddDbContextFactory", "AddPooledDbContextFactory", "CreateInstance", "GetServiceOrCreateInstance"];

    private static bool MakesAContext(MethodBase called) =>
        called is ConstructorInfo { DeclaringType: var type } && type == typeof(AppDbContext)
        || called is MethodInfo { IsGenericMethod: true } method && Makers.Contains(method.Name, StringComparer.Ordinal) && method.GetGenericArguments().Contains(typeof(AppDbContext));

    private static List<string> Offenders(params Type[] except) =>
        [.. IlCalls.Of(typeof(TestDbContextArchitectureTests).Assembly).Where(call => MakesAContext(call.Called) && !except.Contains(IlCalls.Outer(call.Caller)))
            .Select(call => IlCalls.Where(call.Caller)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    [Fact]
    public void Every_context_a_test_makes_itself_comes_from_TestDb()
    {
        var offenders = Offenders(typeof(TestDb), typeof(Shapes));
        Assert.True(offenders.Count == 0, "These tests make an AppDbContext without the tenant filter that is on in production (ARC-011 F2): use TestDb.New(options), "
            + "TestDb.NewFor(tenantId, options) or services.AddTestDb(options); a test about the model without the filter uses TestDb.WithoutTenantFilter(options, \"why\"):\n    "
            + string.Join("\n    ", offenders));
    }

    // Each way to write it is seen by the scan (an empty scan would pass the test above).
    [Fact]
    public void The_scan_sees_every_way_to_make_a_context()
    {
        var seen = Offenders(typeof(TestDb));
        Assert.Equal(["Shapes.Activated", "Shapes.InAContainer", "Shapes.InALambda", "Shapes.InAnAsyncMethod", "Shapes.Plain", "Shapes.TargetTyped"],
            seen.Where(name => name.StartsWith("Shapes.", StringComparison.Ordinal)));
    }

    [Fact]
    public void The_helpers_contexts_carry_the_filter_and_only_the_named_way_out_does_not()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql("Host=localhost;Database=model-only").Options;
        using var plain = TestDb.New(options);
        Assert.Equal(TestDb.TenantFilterOn, plain.TenantFilterEnforced);
        Assert.Null(plain.TenantFilterTenantId);
        var tenant = Guid.NewGuid();
        using var scoped = TestDb.NewFor(tenant, options);
        Assert.True(scoped.TenantFilterEnforced);
        Assert.Equal(tenant, scoped.TenantFilterTenantId);
        using var off = TestDb.WithoutTenantFilter(options, "the way out itself is under test");
        Assert.False(off.TenantFilterEnforced);
        Assert.Throws<ArgumentException>(() => TestDb.WithoutTenantFilter(options, "why not"));

        foreach (var services in new[] { new ServiceCollection().AddTestDb(options), new ServiceCollection().AddTestDbContext(builder => builder.UseNpgsql("Host=localhost;Database=model-only")) })
        {
            using var container = services.BuildServiceProvider();
            using var scope = container.CreateScope();
            scope.ServiceProvider.GetRequiredService<TenantQueryScope>().Use(tenant);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal((TestDb.TenantFilterOn, (Guid?)tenant), (db.TenantFilterEnforced, db.TenantFilterTenantId));
        }
    }
}

// Never run: the shapes TestDbContextArchitectureTests' scan must see.
internal static class Shapes
{
    internal static AppDbContext Plain(DbContextOptions<AppDbContext> options) { var db = new AppDbContext(options); return db; }

    internal static AppDbContext TargetTyped(DbContextOptions<AppDbContext> options) => new(options, TimeProvider.System);

    internal static Func<AppDbContext> InALambda(DbContextOptions<AppDbContext> options) => () => new AppDbContext(options);

    internal static async Task InAnAsyncMethod(DbContextOptions<AppDbContext> options)
    {
        await using var db = new AppDbContext(options);
        await db.SaveChangesAsync();
    }

    internal static void InAContainer(IServiceCollection services) => services.AddDbContext<AppDbContext>();

    internal static AppDbContext Activated(IServiceProvider services) => ActivatorUtilities.CreateInstance<AppDbContext>(services);
}
