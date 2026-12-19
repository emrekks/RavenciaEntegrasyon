using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Identity;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-011 F2 with the switch ON: a full tenant isolation scenario against PostgreSQL. Two tenants, A and B, hold the same kinds of rows;
// a context scoped to A sees, finds, joins, counts, updates and deletes A's rows only, whatever the query forgets to say; the installation's
// own rows (no tenant) stay in sight; a marked read (AcrossTenants) and a context without a scope see both, exactly as with the switch off.
// The API host with the switch on scopes each request to its signed-in tenant, and a person's own sessions across workspaces stay one list.
[Collection("postgres-integration")]
public sealed class TenantQueryFilterPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private sealed record Seeded(Tenant A, Tenant B, Guid ProductA, Guid ProductB, Guid VariantA, Guid VariantB, Guid IssueA, Guid IssueB, Guid IssueNone);

    private AppDbContext Context(bool enforced, Guid? tenant = null)
    {
        var scope = new TenantQueryScope(enforced);
        if (tenant is { } id) scope.Use(id);
        return new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(PostgreSqlTenantIsolationFixture.ConnectionString()).Options, TimeProvider.System, scope);
    }

    private static Tenant NewTenant(string code) => new()
    {
        Id = Guid.CreateVersion7(),
        Code = $"{code}-{Guid.NewGuid():N}",
        DisplayName = code,
        Status = RecordStatus.Active,
        Timezone = "Europe/Istanbul",
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        Version = 1
    };

    private async Task<Seeded> SeedAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var (a, b) = (NewTenant("filter-a"), NewTenant("filter-b"));
        var seeded = new Seeded(a, b, Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        await using var db = fixture.CreateContext();
        db.Tenants.AddRange(a, b);
        foreach (var (tenant, product, variant) in new[] { (a, seeded.ProductA, seeded.VariantA), (b, seeded.ProductB, seeded.VariantB) })
        {
            db.Products.Add(new Product { Id = product, TenantId = tenant.Id, Title = $"filter {tenant.Code}", Description = "", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now, Version = 1 });
            db.ProductVariants.Add(new ProductVariant { Id = variant, TenantId = tenant.Id, ProductId = product, SortOrder = 0, Sku = $"SKU-{variant:N}", SkuNormalized = $"SKU-{variant:N}", OptionSignature = "-", CreatedAt = now, UpdatedAt = now, Version = 1 });
        }
        OperationalIssue Issue(Guid id, Guid? tenant) => new() { Id = id, TenantId = tenant, DedupeKey = $"filter-{id:N}", Code = "TENANT_FILTER_TEST", Summary = "x", Status = IssueStatus.Open, FirstSeenAt = now, LastSeenAt = now, OccurrenceCount = 1 };
        db.OperationalIssues.AddRange(Issue(seeded.IssueA, a.Id), Issue(seeded.IssueB, b.Id), Issue(seeded.IssueNone, null));
        await db.SaveChangesAsync();
        return seeded;
    }

    [PostgreSqlFact]
    public async Task A_scoped_context_sees_finds_joins_and_writes_only_its_own_tenants_rows()
    {
        var s = await SeedAsync();
        Guid[] products = [s.ProductA, s.ProductB];
        Guid[] variants = [s.VariantA, s.VariantB];
        Guid[] issues = [s.IssueA, s.IssueB, s.IssueNone];

        await using (var db = Context(enforced: true, s.A.Id))
        {
            // Queries that carry no tenant condition at all.
            Assert.Equal(new[] { s.ProductA }, await db.Products.Where(x => products.Contains(x.Id)).Select(x => x.Id).ToListAsync());
            Assert.Null(await db.Products.FindAsync(s.ProductB));
            Assert.Null(await db.Products.SingleOrDefaultAsync(x => x.Id == s.ProductB));
            Assert.Equal(1, await db.ProductVariants.CountAsync(x => variants.Contains(x.Id)));
            Assert.False(await db.ProductVariants.AnyAsync(x => x.Id == s.VariantB));
            // Joins and subqueries: the inner side is filtered too.
            var joined = await (from product in db.Products
                                join variant in db.ProductVariants on product.Id equals variant.ProductId
                                where products.Contains(product.Id)
                                select variant.Id).ToListAsync();
            Assert.Equal(new[] { s.VariantA }, joined);
            Assert.Equal(new[] { s.ProductA }, await db.Products.Where(x => products.Contains(x.Id) || db.ProductVariants.Any(v => v.Id == s.VariantB && v.ProductId == x.Id)).Select(x => x.Id).ToListAsync());
            // The installation's own issue (no tenant) stays visible beside A's; B's does not.
            Assert.Equal(new[] { s.IssueA, s.IssueNone }.Order(), (await db.OperationalIssues.Where(x => issues.Contains(x.Id)).Select(x => x.Id).ToListAsync()).Order());
            // Bulk writes reach A's rows only.
            Assert.Equal(1, await db.Products.Where(x => products.Contains(x.Id)).ExecuteUpdateAsync(x => x.SetProperty(p => p.Title, "touched")));
            Assert.Equal(2, await db.OperationalIssues.Where(x => issues.Contains(x.Id)).ExecuteUpdateAsync(x => x.SetProperty(i => i.Summary, "touched")));
            // A marked read goes past the filter, as with the switch off.
            Assert.Equal(2, await db.Products.AcrossTenants("Product@ProductModelScan.TenantsAsync").CountAsync(x => products.Contains(x.Id)));
        }

        await using (var db = Context(enforced: true, s.B.Id))
        {
            Assert.Equal(new[] { s.ProductB }, await db.Products.Where(x => products.Contains(x.Id)).Select(x => x.Id).ToListAsync());
            Assert.Null(await db.Products.FindAsync(s.ProductA));
            Assert.Equal(1, await db.OperationalIssues.Where(x => x.Id == s.IssueB || x.Id == s.IssueA).ExecuteDeleteAsync());
        }

        // Without a scope (the scheduler, the upkeep loops) and with the switch off: every row, as before F2.
        await using (var db = Context(enforced: true))
        {
            Assert.Equal(2, await db.Products.CountAsync(x => products.Contains(x.Id)));
            Assert.Equal(2, await db.OperationalIssues.CountAsync(x => issues.Contains(x.Id)));
        }
        await using (var db = Context(enforced: false, s.A.Id))
        {
            Assert.Equal(2, await db.Products.CountAsync(x => products.Contains(x.Id)));
            Assert.Equal(1, await db.Products.CountAsync(x => products.Contains(x.Id) && x.Title == "touched"));
            Assert.Equal(new[] { s.IssueA, s.IssueNone }.Order(), (await db.OperationalIssues.Where(x => issues.Contains(x.Id)).Select(x => x.Id).ToListAsync()).Order());
        }
    }

    // The same answers with the switch off and with it on but no scope: the rows and their order.
    [PostgreSqlFact]
    public async Task Off_and_on_without_a_scope_return_the_same_rows()
    {
        var s = await SeedAsync();
        Guid[] products = [s.ProductA, s.ProductB];
        await using var off = Context(enforced: false);
        await using var on = Context(enforced: true);
        async Task<string> Read(AppDbContext db) => JsonSerializer.Serialize(new
        {
            Products = await db.Products.Where(x => products.Contains(x.Id)).OrderBy(x => x.Id).Select(x => new { x.Id, x.TenantId, x.Title }).ToListAsync(),
            Variants = await (from product in db.Products
                              join variant in db.ProductVariants on product.Id equals variant.ProductId
                              where products.Contains(product.Id)
                              orderby variant.Id
                              select new { variant.Id, variant.TenantId }).ToListAsync(),
            Issues = await db.OperationalIssues.Where(x => x.Code == "TENANT_FILTER_TEST" && (x.Id == s.IssueA || x.Id == s.IssueB || x.Id == s.IssueNone)).OrderBy(x => x.Id).Select(x => x.Id).ToListAsync(),
        });
        Assert.Equal(await Read(off), await Read(on));
    }

    // The API with the switch on: each request's context is scoped to the signed-in tenant (the session lookup before it is not), and a
    // person who belongs to two workspaces still sees and ends the sessions of both.
    [PostgreSqlFact]
    public async Task The_API_scopes_each_request_to_its_tenant_and_keeps_a_persons_own_sessions_across_workspaces()
    {
        var s = await SeedAsync();
        using var host = new TenantFilterApiTestHost(PostgreSqlTenantIsolationFixture.ConnectionString());
        const string password = "Ravencia-Filter-Pass#2026";
        var email = $"filter-{Guid.NewGuid():N}@example.invalid";
        var now = DateTimeOffset.UtcNow;
        await using (var setup = host.Services.CreateAsyncScope())
        {
            var db = setup.ServiceProvider.GetRequiredService<AppDbContext>();
            var users = setup.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = new ApplicationUser { Id = Guid.CreateVersion7(), UserName = email, Email = email, DisplayName = "Filter", ForcePasswordChange = false, CreatedAt = now, UpdatedAt = now };
            Assert.True((await users.CreateAsync(user, password)).Succeeded);
            db.UserSecurities.Add(new UserSecurity { UserId = user.Id, TotpState = TotpState.Disabled });
            db.TenantMemberships.AddRange(
                new TenantMembership { Id = Guid.CreateVersion7(), TenantId = s.A.Id, UserId = user.Id, Role = MembershipRole.Owner, CreatedAt = now, UpdatedAt = now },
                new TenantMembership { Id = Guid.CreateVersion7(), TenantId = s.B.Id, UserId = user.Id, Role = MembershipRole.Owner, CreatedAt = now, UpdatedAt = now });
            await db.SaveChangesAsync();
        }

        async Task<HttpClient> SignInAsync(Guid tenant)
        {
            var client = host.ClientFromOwnNetwork();
            var csrf = await host.CsrfAsync(client);
            using var signIn = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/login", csrf, new { email, password, tenantId = tenant }));
            Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
            return client;
        }

        using var inA = await SignInAsync(s.A.Id);
        using var inB = await SignInAsync(s.B.Id);
        using var me = await inA.GetAsync("/api/v1/auth/me");
        Assert.Equal(s.A.Id, (await me.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("tenantId").GetGuid());
        // The session list is the person's, across both workspaces (a marked crossing), with the filter on.
        using var sessions = await inA.GetAsync("/api/v1/auth/sessions");
        Assert.Equal(HttpStatusCode.OK, sessions.StatusCode);
        Assert.Equal(2, (await sessions.Content.ReadFromJsonAsync<JsonElement>()).GetArrayLength());

        // The request scope's context: what a request signed into A reads, even without a tenant condition.
        await using (var request = host.Services.CreateAsyncScope())
        {
            var accessor = request.ServiceProvider.GetRequiredService<IHttpContextAccessor>();
            accessor.HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()), new Claim("tenant_id", s.A.Id.ToString()), new Claim(ClaimTypes.Role, "OWNER")], "test"))
            };
            try
            {
                var db = request.ServiceProvider.GetRequiredService<AppDbContext>();
                Assert.True(db.TenantFilterEnforced);
                Assert.Equal(new[] { s.ProductA }, await db.Products.Where(x => x.Id == s.ProductA || x.Id == s.ProductB).Select(x => x.Id).ToListAsync());
            }
            finally
            {
                accessor.HttpContext = null;
            }
        }

        // A worker job's scope (LeasedJobRunner: TenantQueryScope.Use with the leased job's tenant) reads B's rows only.
        await using (var job = host.Services.CreateAsyncScope())
        {
            job.ServiceProvider.GetRequiredService<TenantQueryScope>().Use(s.B.Id);
            var db = job.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal(new[] { s.ProductB }, await db.Products.Where(x => x.Id == s.ProductA || x.Id == s.ProductB).Select(x => x.Id).ToListAsync());
        }
    }

    private sealed class TenantFilterApiTestHost(string connectionString) : ApiTestHost(connectionString)
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting(TenantQueryFilter.SwitchKey, "true");
        }
    }
}
