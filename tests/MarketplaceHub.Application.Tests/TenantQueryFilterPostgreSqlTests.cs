using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using MarketplaceHub.Api.Security;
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
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(PostgreSqlTenantIsolationFixture.ConnectionString()).Options;
        return enforced ? TestDb.New(options, TimeProvider.System, scope) : TestDb.WithoutTenantFilter(options, "The switch off is one side of the comparison this class makes.", scope);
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

    // ARC-011 (21 Dec 2026, before the switch went on): the locked raw reads that job scopes run without AcrossTenants
    // (BackgroundRuns.TryCompleteAsync, InvoiceRunFences, ProductJobService's related jobs, PriceStockMonitorService's link unlock)
    // are "SELECT * ... FOR UPDATE" roots. With the filter EF wraps them in a subquery with the tenant condition; PostgreSQL accepts a
    // locking clause inside a sub-SELECT, so a scoped context still locks and reads its own tenant's rows, and without a scope every row.
    [PostgreSqlFact]
    public async Task A_locked_raw_read_runs_under_the_filter_with_and_without_a_scope()
    {
        var s = await SeedAsync();
        Guid[] variants = [s.VariantA, s.VariantB];
        async Task<List<Guid>> LockedAsync(AppDbContext db)
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            var rows = await db.ProductVariants.FromSqlInterpolated($"""
                SELECT * FROM catalog.product_variants
                WHERE "Id" = ANY({variants})
                FOR UPDATE
                """).ToListAsync();
            await transaction.RollbackAsync();
            return rows.Select(x => x.Id).Order().ToList();
        }
        await using (var db = Context(enforced: true, s.A.Id)) Assert.Equal(new[] { s.VariantA }, await LockedAsync(db));
        await using (var db = Context(enforced: true)) Assert.Equal(variants.Order().ToList(), await LockedAsync(db));
        await using (var db = Context(enforced: false)) Assert.Equal(variants.Order().ToList(), await LockedAsync(db));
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

        // Under the write guard (enforced in this host) the person still ends a session of B from A, and signs into B while signed into A,
        // where the notice of a sign-in from a new device is B's.
        var idInB = (await (await inB.GetAsync("/api/v1/auth/sessions")).Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().Single(x => x.GetProperty("current").GetBoolean()).GetProperty("id").GetGuid();
        using var ended = await inA.SendAsync(ApiTestHost.Json(HttpMethod.Post, $"/api/v1/auth/sessions/{idInB}/revoke", await host.CsrfAsync(inA)));
        Assert.Equal(HttpStatusCode.NoContent, ended.StatusCode);
        using var again = ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/login", await host.CsrfAsync(inA), new { email, password, tenantId = s.B.Id });
        again.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0) Firefox/140.0");
        using var switched = await inA.SendAsync(again);
        Assert.Equal(HttpStatusCode.OK, switched.StatusCode);
        await using (var read = host.Services.CreateAsyncScope())
        {
            var db = read.ServiceProvider.GetRequiredService<AppDbContext>();
            var latest = await db.UserSessions.Where(x => x.TenantId == s.B.Id).OrderByDescending(x => x.IssuedAt).FirstAsync();
            Assert.Equal(SessionState.Revoked, (await db.UserSessions.SingleAsync(x => x.Id == idInB)).State);
            Assert.Equal(s.B.Id, (await db.PanelNotifications.SingleAsync(x => x.ClientKey == $"{NewSignInNotice.KeyPrefix}new-device:{latest.Id:N}")).TenantId);
        }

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

    // ARC-011 (20 Dec 2026): the worker's lease writes (heartbeat, release, park, shutdown mark) go over the lease pool (LeaseControlDatabase).
    // Its contexts have no tenant scope, so with the switch on the pool's model carries no filter and no write loses its job; what fences a
    // write to its own tenant is its own condition (the leased job's tenant, given with its id). A write named with another tenant finds no
    // job and changes nothing, while a context scoped to that other tenant does not see the job at all.
    [PostgreSqlFact]
    public async Task The_lease_pool_has_no_tenant_scope_and_each_lease_write_is_fenced_by_its_own_tenant()
    {
        var s = await SeedAsync();
        var now = DateTimeOffset.UtcNow;
        LeasedJob Lease(AppDbContext db) => JobLeases.For(db, fixture.TokenHasher, TimeProvider.System)
            .AddLeased(new IntegrationJobRequest(s.A.Id, null, MarketplaceJobTypes.ReturnSync, "{}", $"lease-pool:{Guid.NewGuid():N}", "test", now), JobRetryPolicy.DefaultLeaseDuration);
        LeasedJob first, second, third;
        await using (var db = Context(enforced: true, s.A.Id))
        {
            (first, second, third) = (Lease(db), Lease(db), Lease(db));
            await db.SaveChangesAsync();
        }
        await using (var scopedToB = Context(enforced: true, s.B.Id))
            Assert.False(await scopedToB.IntegrationJobs.AnyAsync(x => x.Id == first.Id));

        var pool = new LeaseControlDatabase(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(PostgreSqlTenantIsolationFixture.ConnectionString()).Options,
            fixture.TokenHasher, TimeProvider.System, JobLeases.Mask(), new TenantQuotas(enforces: false, TimeProvider.System));
        async Task<bool> WriteAsync(Func<IJobLeaseService, Task<bool>> write)
        {
            await using var control = pool.Open();
            Assert.False(control.Context.TenantFilterEnforced);
            return await write(control.Jobs);
        }
        var extension = TimeSpan.FromMinutes(2);
        async Task<(JobStatus, DateTimeOffset?, DateTimeOffset?, int, long, string?)> StateAsync()
        {
            await using var db = fixture.CreateContext();
            var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == first.Id);
            var attempt = await db.JobAttempts.AsNoTracking().SingleAsync(x => x.JobId == first.Id);
            return (job.Status, job.HeartbeatAt, job.LeaseExpiresAt, job.AttemptCount, job.Version, attempt.ErrorCode);
        }
        var before = await StateAsync();
        Assert.Equal(JobStatus.Leased, before.Item1);
        // Named with B's tenant: no job, nothing written.
        Assert.False(await WriteAsync(jobs => jobs.HeartbeatAsync(s.B.Id, first.Id, first.LeaseToken, extension, CancellationToken.None)));
        Assert.False(await WriteAsync(jobs => jobs.MarkShutdownHandoverAsync(s.B.Id, first.Id, first.LeaseToken, TimeSpan.FromSeconds(30), CancellationToken.None)));
        Assert.False(await WriteAsync(jobs => jobs.ParkForQuotaAsync(s.B.Id, first.Id, first.LeaseToken, CancellationToken.None)));
        Assert.False(await WriteAsync(jobs => jobs.ReleaseAsync(s.B.Id, first.Id, first.LeaseToken, CancellationToken.None)));
        Assert.Equal(before, await StateAsync());
        // Named with its own tenant: each write lands.
        Assert.True(await WriteAsync(jobs => jobs.HeartbeatAsync(s.A.Id, first.Id, first.LeaseToken, extension, CancellationToken.None)));
        Assert.True(await WriteAsync(jobs => jobs.ParkForQuotaAsync(s.A.Id, first.Id, first.LeaseToken, CancellationToken.None)));
        Assert.True(await WriteAsync(jobs => jobs.MarkShutdownHandoverAsync(s.A.Id, second.Id, second.LeaseToken, TimeSpan.FromSeconds(30), CancellationToken.None)));
        Assert.True(await WriteAsync(jobs => jobs.ReleaseAsync(s.A.Id, third.Id, third.LeaseToken, CancellationToken.None)));
        await using (var db = fixture.CreateContext())
        {
            var states = await db.IntegrationJobs.AsNoTracking().Where(x => x.Id == first.Id || x.Id == second.Id || x.Id == third.Id).ToDictionaryAsync(x => x.Id, x => x.Status);
            Assert.Equal((JobStatus.Pending, JobStatus.Leased, JobStatus.RetryScheduled), (states[first.Id], states[second.Id], states[third.Id]));
            Assert.Equal(MarketplaceHub.Infrastructure.Jobs.ShutdownHandover.Code, (await db.JobAttempts.AsNoTracking().SingleAsync(x => x.JobId == second.Id)).ErrorCode);
        }
    }

    // ARC-011 (20 Dec 2026): the worker's diagnostic command (efaturam-connection-test, a process of its own) names its connection by the
    // public id before any tenant is known: with the switch on, the marked read finds it even from another tenant's scope, and the rest of
    // the run is scoped to the connection's tenant (the provider is called while the scope serves that tenant only).
    [PostgreSqlFact]
    public async Task The_e_invoice_connection_test_command_finds_its_connection_and_runs_in_its_tenant_with_the_switch_on()
    {
        var s = await SeedAsync();
        var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = s.A.Id,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = "TRENDYOL_EFATURAM",
            Environment = "PRODUCTION",
            DisplayName = "E-Faturam",
            ExternalStoreId = $"efaturam-{Guid.NewGuid():N}"[..30],
            Status = "ACTIVE",
            ApiVersion = "V1"
        };
        await using (var db = fixture.CreateContext())
        {
            db.PlatformConnections.Add(connection);
            await db.SaveChangesAsync();
        }
        await using (var scopedToB = Context(enforced: true, s.B.Id))
        {
            Assert.Null(await scopedToB.PlatformConnections.AsNoTracking().FirstOrDefaultAsync(x => x.PublicId == connection.PublicId));
            Assert.Equal(connection.Id, (await MarketplaceHub.Worker.EfaturamConnectionTest.FindAsync(scopedToB, connection.PublicId, CancellationToken.None))?.Id);
        }

        var calls = new List<(Guid Context, Guid? Scope)>();
        var services = new ServiceCollection();
        services.AddScoped(_ => new TenantQueryScope(enforced: true));
        services.AddScoped(provider => TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(PostgreSqlTenantIsolationFixture.ConnectionString()).Options,
            TimeProvider.System, provider.GetRequiredService<TenantQueryScope>()));
        services.AddScoped<IInvoiceProviderPort>(provider => new RecordingProvider(provider.GetRequiredService<TenantQueryScope>(), calls));
        await using var root = services.BuildServiceProvider();
        var output = new StringWriter();
        await MarketplaceHub.Worker.EfaturamConnectionTest.RunAsync(root, connection.PublicId, output, CancellationToken.None);
        Assert.Contains("\"success\":true", output.ToString(), StringComparison.Ordinal);
        Assert.Equal([(s.A.Id, (Guid?)s.A.Id)], calls);
    }

    private sealed class RecordingProvider(TenantQueryScope scope, List<(Guid Context, Guid? Scope)> calls) : IInvoiceProviderPort
    {
        public Task<AdapterResult<ConnectionIdentity>> TestConnectionAsync(AdapterContext context, CancellationToken cancellationToken)
        {
            calls.Add((context.TenantId, scope.TenantId));
            return Task.FromResult(AdapterResult<ConnectionIdentity>.Success(new ConnectionIdentity("TRENDYOL_EFATURAM", "PRODUCTION", "store", "V1", "scope")));
        }

        public Task<AdapterResult<InvoiceSubmissionResult>> SubmitAsync(AdapterContext context, InvoiceSubmission submission, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<InvoiceRemoteStatus>> QueryStatusAsync(AdapterContext context, ExternalInvoiceReference reference, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteInvoiceDocument>> GetDocumentAsync(AdapterContext context, ExternalInvoiceReference reference, string documentKind, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<InvoiceCancellationResult>> CancelAsync(AdapterContext context, InvoiceCancellation command, CancellationToken cancellationToken) => throw new NotSupportedException();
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
