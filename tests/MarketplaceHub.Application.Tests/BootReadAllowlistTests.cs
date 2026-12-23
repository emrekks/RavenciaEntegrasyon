using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Text.RegularExpressions;
using MarketplaceHub.Api.Common;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure;
using MarketplaceHub.Infrastructure.Identity;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The panel's first load sends some reads before its own code asks for them (index.html's boot script, shared/boot.ts):
// only the paths of src/MarketplaceHub.Web/src/shared/boot-reads.ts. A read sent ahead may be sent once more by the page
// or not be used at all, so each one must be a plain database read: no marketplace call (quota), no write (a notice
// recorded, something marked seen, a job, a cursor). These tests hold the list to that.
public sealed class BootReadAllowlistTests(ApiRouteProbeHost probe) : IClassFixture<ApiRouteProbeHost>
{
    private static readonly string ListFile = Path.Combine("src", "MarketplaceHub.Web", "src", "shared", "boot-reads.ts");

    // GETs that write only in some states the database test below may not seed: /jobs/attention records its notices in the
    // notification center when there are any (JobEndpoints); /dashboard/bootstrap builds a tenant's missing snapshot
    // (DashboardReadService.BootstrapAsync; the database test sees that one too).
    private static readonly HashSet<string> KnownWritingReads = new(StringComparer.Ordinal) { "/api/v1/jobs/attention", "/api/v1/dashboard/bootstrap" };

    /// <summary>The paths of boot-reads.ts: every '/api/v1/...' literal of its list.</summary>
    internal static IReadOnlyList<string> Paths()
    {
        var text = File.ReadAllText(Path.Combine(TestRepository.Root(), ListFile));
        var list = Regex.Match(text, @"bootReadPaths[^=]*=\s*\[(?<items>[\s\S]*?)\n\]", RegexOptions.CultureInvariant);
        Assert.True(list.Success, $"{ListFile}: the bootReadPaths list was not found");
        return [.. Regex.Matches(list.Groups["items"].Value, @"^\s*'(?<path>[^']*)',", RegexOptions.Multiline | RegexOptions.CultureInvariant).Select(match => match.Groups["path"].Value)];
    }

    [Fact]
    public void EveryBootReadIsOneGetRouteThatIsNoLiveMarketplaceRead()
    {
        var paths = Paths();
        Assert.True(paths.Count >= 10, $"{ListFile} lists {paths.Count} paths");
        var gets = ApiRouteTable.Routes(probe.Host).Where(route => route.Method == "GET").ToList();
        var problems = new List<string>();
        foreach (var path in paths)
        {
            if (!Regex.IsMatch(path, "^/api/v1/[a-z0-9/-]+$", RegexOptions.CultureInvariant)) { problems.Add($"{path}: not a fixed /api/v1 path (no id, query or route value)"); continue; }
            if (path.StartsWith("/api/v1/auth/me", StringComparison.Ordinal) || path.StartsWith("/api/v1/auth/csrf", StringComparison.Ordinal)) problems.Add($"{path}: the sign-in check and the token are never read ahead");
            if (KnownWritingReads.Contains(path)) problems.Add($"{path}: a GET that writes (see KnownWritingReads)");
            var routes = gets.Where(route => string.Equals(route.Pattern.TrimEnd('/'), path, StringComparison.Ordinal)).ToList();
            if (routes.Count != 1) { problems.Add($"{path}: {routes.Count} GET routes"); continue; }
            if (routes[0].Endpoint.Metadata.GetMetadata<LiveMarketplaceReadMetadata>() is not null) problems.Add($"{path}: a live marketplace read");
        }
        Assert.True(problems.Count == 0, $"{ListFile}:\n" + string.Join("\n", problems));
    }

    [Theory]
    [InlineData("INSERT INTO \"panel_notifications\" (\"id\") VALUES (@p0)", true)]
    [InlineData("UPDATE \"user_sessions\" AS u SET \"last_seen_at\" = @p0", true)]
    [InlineData("UPDATE integration.jobs AS i\nSET \"Status\" = @p0\nWHERE i.\"Id\" = @p1", true)]
    [InlineData("UPDATE iam.tenants SET \"Timezone\" = @p0", true)]
    [InlineData("DELETE FROM \"order_quarantine\" WHERE id = @p0", true)]
    [InlineData("WITH moved AS (SELECT 1) INSERT INTO \"jobs\" SELECT * FROM moved", true)]
    [InlineData("MERGE INTO \"x\" USING y ON true WHEN MATCHED THEN DO NOTHING", true)]
    [InlineData("SELECT nextval('jobs_id_seq')", true)]
    [InlineData("SELECT o.\"id\", o.\"updated_at\" FROM \"orders\" AS o WHERE o.\"tenant_id\" = @p0", false)]
    [InlineData("SELECT * FROM \"jobs\" WHERE \"status\" = 'QUEUED' FOR UPDATE SKIP LOCKED", true)]
    public void TheWriteDetectorTellsWritesFromReads(string sql, bool write) => Assert.Equal(write, BootReadCapture.IsWrite(sql));
}

// The same list against the real pipeline and a database: a signed-in owner reads every path once; each read must run
// queries (the capture sees the request), answer 200 or 304, write nothing and call no marketplace port (every port is a
// counting fake that fails, ApiLiveReadPortCountTests.CountingPort). What it cannot see: a write a read makes only for
// records of a kind not seeded here (each store has an order and a package).
[Collection("postgres-integration")]
public sealed class BootReadAllowlistPostgreSqlTests(BootReadFixture fixture) : IClassFixture<BootReadFixture>
{
    [PostgreSqlFact]
    public async Task EveryBootReadOnlyReadsTheDatabase()
    {
        var (client, _) = await fixture.SignInOwnerAsync();
        using (client)
        {
            var problems = new List<string>();
            foreach (var path in BootReadAllowlistTests.Paths())
            {
                var before = CountingPort.Calls;
                var id = Guid.NewGuid().ToString("N");
                using var request = new HttpRequestMessage(HttpMethod.Get, path);
                request.Headers.Add(BootReadCapture.Header, id);
                request.Headers.Add("Sec-Fetch-Site", "same-origin");
                // The session's idle clock is a pipeline write every request may make (once in five minutes); a background
                // poll leaves it alone, so what is captured is the read's own work.
                request.Headers.Add("X-Background-Poll", "1");
                using var response = await client.SendAsync(request);
                var commands = BootReadCapture.Take(id);
                if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.NotModified)) problems.Add($"{path}: {(int)response.StatusCode}");
                if (commands.Count == 0) problems.Add($"{path}: no database command was seen (the capture did not follow the request)");
                problems.AddRange(commands.Where(BootReadCapture.IsWrite).Select(sql => $"{path} wrote: {sql[..Math.Min(sql.Length, 160)]}"));
                if (CountingPort.Calls != before) problems.Add($"{path} called a marketplace port ({CountingPort.LastMethod})");
            }
            Assert.True(problems.Count == 0, "Reads of src/MarketplaceHub.Web/src/shared/boot-reads.ts that are not plain database reads:\n" + string.Join("\n", problems));
        }
    }
}

/// <summary>The database commands of the requests that carry <see cref="Header"/>, kept per request id.</summary>
public sealed class BootReadCapture : DbCommandInterceptor
{
    public const string Header = "X-Test-Boot-Read";
    private static readonly AsyncLocal<List<string>?> Current = new();
    private static readonly ConcurrentDictionary<string, List<string>> Requests = new(StringComparer.Ordinal);

    // A statement that changes rows, takes a sequence value or locks rows for a change.
    private static readonly Regex Write = new(@"\b(INSERT\s+INTO|UPDATE\s+(ONLY\s+)?[\w"".]+(\s+(AS\s+)?\w+)?\s+SET\b|DELETE\s+FROM|MERGE\s+INTO|TRUNCATE\b|nextval\s*\(|FOR\s+(NO\s+KEY\s+)?UPDATE\b)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool IsWrite(string sql) => Write.IsMatch(sql);

    public static List<string> Take(string id) => Requests.TryRemove(id, out var commands) ? commands : [];

    internal static IStartupFilter StartupFilter() => new Filter();

    private static void Note(DbCommand command)
    {
        var commands = Current.Value;
        if (commands is null) return;
        lock (commands) commands.Add(command.CommandText);
    }

    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result) { Note(command); return result; }
    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default) { Note(command); return ValueTask.FromResult(result); }
    public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result) { Note(command); return result; }
    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) { Note(command); return ValueTask.FromResult(result); }
    public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result) { Note(command); return result; }
    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default) { Note(command); return ValueTask.FromResult(result); }

    // First in the pipeline: the request's commands, session middleware included, are kept under its id.
    private sealed class Filter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, call) =>
            {
                if (context.Request.Headers.TryGetValue(Header, out var id))
                {
                    var commands = new List<string>();
                    Requests[id.ToString()] = commands;
                    Current.Value = commands;
                }
                await call();
            });
            next(app);
        };
    }
}

/// <summary>A tenant with an owner and one store of every marketplace (an order and a package each), on the API with counting ports and the capture.</summary>
public sealed class BootReadFixture : IAsyncLifetime
{
    private const string Password = "Ravencia-Test-Pass#2026";
    private readonly string? connectionString = Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION");
    private readonly string run = Guid.NewGuid().ToString("N")[..12];
    private readonly Guid tenantId = Guid.CreateVersion7();

    public ApiTestHost? Host { get; private set; }
    private string Email => $"owner-boot-{run}@example.invalid";

    public async Task InitializeAsync()
    {
        if (string.IsNullOrWhiteSpace(connectionString)) return;
        await using (var migrate = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connectionString).Options))
            await migrate.Database.MigrateAsync();
        Host = new CaptureHost(connectionString);
        await using var scope = Host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var now = DateTimeOffset.UtcNow;
        db.Tenants.Add(new Tenant { Id = tenantId, Code = $"boot-{run}", DisplayName = $"Boot {run}", CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();
        var user = new ApplicationUser { Id = Guid.CreateVersion7(), UserName = Email, Email = Email, DisplayName = "Boot Owner", ForcePasswordChange = false, CreatedAt = now, UpdatedAt = now };
        Assert.True((await users.CreateAsync(user, Password)).Succeeded);
        db.UserSecurities.Add(new UserSecurity { UserId = user.Id, TotpState = TotpState.Disabled });
        db.TenantMemberships.Add(new TenantMembership { Id = Guid.CreateVersion7(), TenantId = tenantId, UserId = user.Id, Role = MembershipRole.Owner, CreatedAt = now, UpdatedAt = now });
        foreach (var platform in InvoiceWorkspaceMarketplacePolicy.PlatformCodes)
        {
            var (connectionId, orderId) = (Guid.CreateVersion7(), Guid.CreateVersion7());
            var tag = $"{platform.ToLowerInvariant()}-{run}";
            db.PlatformConnections.Add(new PlatformConnection { Id = connectionId, TenantId = tenantId, PublicId = Guid.CreateVersion7(), PlatformCode = platform, Environment = "PRODUCTION", DisplayName = $"{platform} {run}", ExternalStoreId = $"store-{tag}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}", Version = 1 });
            db.Orders.Add(new Order { Id = orderId, TenantId = tenantId, ConnectionId = connectionId, ExternalOrderId = $"o-{tag}", OrderNumber = $"o-{tag}", Currency = "TRY", GrossAmount = 100m, NetAmount = 100m, OrderedAt = now.AddDays(-2), LastRemoteModifiedAt = now.AddDays(-2), CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "NEW", CreatedAt = now.AddDays(-2), UpdatedAt = now, Version = 1 }.Derived());
            db.ShipmentPackages.Add(new ShipmentPackage { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, OrderId = orderId, ExternalPackageId = $"p-{tag}", GrossAmount = 100m, NetAmount = 100m, Status = ShipmentPackageStatus.New, RawStatus = "open", StatusOccurredAt = now.AddDays(-2), MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Unknown, CreatedAt = now.AddDays(-2), UpdatedAt = now, Version = 1 });
        }
        await db.SaveChangesAsync();
    }

    public async Task<(HttpClient Client, string Csrf)> SignInOwnerAsync()
    {
        var client = Host!.ClientFromOwnNetwork();
        var csrf = await Host.CsrfAsync(client);
        using var signIn = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/login", csrf, new { email = Email, password = Password }));
        signIn.EnsureSuccessStatusCode();
        return (client, csrf);
    }

    public Task DisposeAsync()
    {
        Host?.Dispose();
        return Task.CompletedTask;
    }

    // Every marketplace port a counting fake that fails (as ApiLiveReadPortCountTests' host), the capture on AppDbContext.
    private sealed class CaptureHost(string connectionString) : ApiTestHost(connectionString)
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services =>
            {
                var ports = typeof(MarketplacePortRouter).GetInterfaces().Where(type => type.Name.EndsWith("Port", StringComparison.Ordinal))
                    .Concat([typeof(ITrendyolFinancePort), typeof(IHepsiburadaFinancePort), typeof(IN11SettlementPort)]).Distinct().ToList();
                foreach (var port in ports)
                {
                    foreach (var registered in services.Where(descriptor => descriptor.ServiceType == port).ToList()) services.Remove(registered);
                    services.AddScoped(port, _ => CountingPort.Create(port));
                }
                services.ConfigureDbContext<AppDbContext>(options => options.AddInterceptors(new BootReadCapture()));
                services.AddTransient<IStartupFilter>(_ => BootReadCapture.StartupFilter());
            });
        }
    }
}
