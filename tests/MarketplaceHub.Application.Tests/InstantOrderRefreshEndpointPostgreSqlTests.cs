using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-007 F2 (9 Dec 2026): POST /orders/{id}/instant-process ("İşleme Al" on an order with no package yet) reads the order from
// the marketplace inside the request, stores it, and goes on with the picking action. Through the real API pipeline on PostgreSQL
// against a scripted marketplace. F0 pinned today's answers (status, body, what the read leaves in the panel's tables, no job row);
// F2 keeps every answer and adds the job row of the read. External writes are off in this host: the picking itself is refused
// after the read, so no marketplace write is ever attempted here. Invented order numbers only.
[Collection("postgres-integration")]
public sealed class InstantOrderRefreshEndpointPostgreSqlTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    public enum Outcome { Found, Timeout, Refused, RefusedQuoting, TimeoutQuoting }

    private const string SavedKey = "kayitli-anahtar-77ZQ";
    private const string SavedSecret = "kayitli-sifre-77ZQ-XY";

    private sealed class Calls
    {
        public int Gets;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? Gate;
    }

    private static readonly TokenHasher Hasher = new(Encoding.UTF8.GetBytes("instant-order-lease-key-32-bytes!!!"));

    private static JobLeaseService Leases(AppDbContext db) => JobLeases.For(db, Hasher, TimeProvider.System);

    private WebApplicationFactory<SessionAuthMiddleware> Host(Outcome outcome, Calls calls, RemoteOrder? order) => fixture.Host!.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
    {
        services.RemoveAll<IOrderPort>();
        services.AddScoped<IOrderPort>(_ => new ScriptedOrderPort(outcome, calls, order));
    }));

    private async Task<(HttpClient Client, string Csrf)> SignInAsync(WebApplicationFactory<SessionAuthMiddleware> host, MembershipRole role)
    {
        var client = host.CreateClient();
        var csrf = await fixture.Host!.CsrfAsync(client);
        using var signIn = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/login", csrf, new { email = fixture.Email(role), password = ApiEndToEndFixture.Password }));
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
        return (client, csrf);
    }

    private static HttpRequestMessage InstantRequest(Guid orderId, string csrf, bool key = true)
    {
        var request = ApiTestHost.Json(HttpMethod.Post, $"/api/v1/orders/{orderId:D}/instant-process", csrf);
        if (key) request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return request;
    }

    private static AppDbContext NewContext() => TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")).Options);

    private sealed record Seed(Guid ConnectionId, Guid OrderId, string OrderNumber);

    // A Pazarama store (instant picking exists for Trendyol, N11 and Pazarama) and an order of it that holds no package yet.
    private async Task<Seed> SeedAsync(bool withPackage = false)
    {
        var now = DateTimeOffset.UtcNow;
        var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = fixture.TenantId,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = "PAZARAMA",
            Environment = "PRODUCTION",
            DisplayName = "Pazarama anında işleme testi",
            ExternalStoreId = $"io{Guid.NewGuid():N}"[..16],
            Status = "ACTIVE",
            ApiVersion = "V1",
            SettingsJson = "{}",
            Version = 1
        };
        var number = $"IO-{Guid.NewGuid():N}"[..14];
        var order = new Order
        {
            Id = Guid.CreateVersion7(),
            TenantId = fixture.TenantId,
            ConnectionId = connection.Id,
            ExternalOrderId = number,
            OrderNumber = number,
            Currency = "TRY",
            OrderedAt = now.AddMinutes(-30),
            LastRemoteModifiedAt = now.AddMinutes(-30),
            CustomerSnapshotJson = "{}",
            ShipmentAddressSnapshotJson = "{}",
            InvoiceAddressSnapshotJson = "{}",
            DerivedStatus = "NEW",
            CreatedAt = now.AddMinutes(-30),
            UpdatedAt = now.AddMinutes(-30),
            Version = 1
        }.Derived();
        await using var db = NewContext();
        db.PlatformConnections.Add(connection);
        db.Orders.Add(order);
        if (withPackage)
            db.ShipmentPackages.Add(new ShipmentPackage { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, ConnectionId = connection.Id, OrderId = order.Id, ExternalPackageId = $"pkg-{number}", RawStatus = "Created", Status = ShipmentPackageStatus.New, Version = 1 });
        await db.SaveChangesAsync();
        return new(connection.Id, order.Id, number);
    }

    // An invented one-line, one-package order as Pazarama's mapper stores it.
    private static RemoteOrder Remote(string number)
    {
        var now = DateTimeOffset.UtcNow;
        var lineId = Guid.NewGuid().ToString();
        return new RemoteOrder(number, number, now.AddMinutes(-30), now.AddMinutes(-1), "TRY", 100m, 0m, 100m, "{}", "{}", "{}",
            [new RemoteOrderLine(lineId, "SKU-INSTANT", null, "Deneme Ürünü", 1m, 100m, 20m, "Created")],
            [new RemotePackage($"pkg-{number}", null, "Created", now.AddMinutes(-1), null, null, [new RemotePackageAllocation(lineId, 1m, 0m, 0m, 0m, 0m)], 100m, 0m, 100m)],
            "{}");
    }

    private async Task CleanupAsync(Seed seed)
    {
        await using var db = NewContext();
        var orderIds = await db.Orders.Where(x => x.ConnectionId == seed.ConnectionId).Select(x => x.Id).ToListAsync();
        await db.JobAttempts.Where(x => db.IntegrationJobs.Any(job => job.Id == x.JobId && job.ConnectionId == seed.ConnectionId)).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(x => x.TenantId == fixture.TenantId && db.IntegrationJobs.Any(job => job.ConnectionId == seed.ConnectionId && x.AggregateId == job.Id)).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(x => x.ConnectionId == seed.ConnectionId).ExecuteDeleteAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.connection_backoffs WHERE \"ConnectionId\" = {seed.ConnectionId}");
        await db.OrderStatusHistory.Where(x => orderIds.Contains(x.OrderId)).ExecuteDeleteAsync();
        await db.PackageLineAllocations.Where(x => db.ShipmentPackages.Any(package => package.Id == x.PackageId && package.ConnectionId == seed.ConnectionId)).ExecuteDeleteAsync();
        await db.ShipmentPackages.Where(x => x.ConnectionId == seed.ConnectionId).ExecuteDeleteAsync();
        await db.OrderFinancialAllocations.Where(x => orderIds.Contains(x.OrderId)).ExecuteDeleteAsync();
        await db.OrderLines.Where(x => orderIds.Contains(x.OrderId)).ExecuteDeleteAsync();
        await db.Orders.Where(x => x.ConnectionId == seed.ConnectionId).ExecuteDeleteAsync();
        await db.SyncCursors.Where(x => x.ConnectionId == seed.ConnectionId).ExecuteDeleteAsync();
        await db.OperationalIssues.Where(x => x.ConnectionId == seed.ConnectionId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(x => x.Id == seed.ConnectionId).ExecuteDeleteAsync();
    }

    // What a read leaves in the panel's own tables for one store (the tenant-wide counts are read as before and after).
    internal sealed record Footprint(int Orders, int Lines, int Packages, int Allocations, int History, int Jobs, int Attempts, string Cursors, string? ConnectionError);

    internal static async Task<Footprint> FootprintAsync(Guid connectionId)
    {
        await using var db = NewContext();
        var orderIds = await db.Orders.AsNoTracking().Where(x => x.ConnectionId == connectionId).Select(x => x.Id).ToListAsync();
        // Sorted here, ordinally: the database's own ordering of "_" against letters depends on its collation.
        var cursors = (await db.SyncCursors.AsNoTracking().Where(x => x.ConnectionId == connectionId).Select(x => x.ResourceType).ToListAsync()).Order(StringComparer.Ordinal).ToList();
        return new(orderIds.Count,
            await db.OrderLines.CountAsync(x => orderIds.Contains(x.OrderId)),
            await db.ShipmentPackages.CountAsync(x => x.ConnectionId == connectionId),
            await db.PackageLineAllocations.CountAsync(x => db.ShipmentPackages.Any(package => package.Id == x.PackageId && package.ConnectionId == connectionId)),
            await db.OrderStatusHistory.CountAsync(x => orderIds.Contains(x.OrderId)),
            await db.IntegrationJobs.CountAsync(x => x.ConnectionId == connectionId),
            await db.JobAttempts.CountAsync(x => db.IntegrationJobs.Any(job => job.Id == x.JobId && job.ConnectionId == connectionId)),
            string.Join(',', cursors),
            await db.PlatformConnections.AsNoTracking().Where(x => x.Id == connectionId).Select(x => x.LastErrorCode).SingleAsync());
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(WebApplicationFactory<SessionAuthMiddleware> host, Guid orderId, MembershipRole role = MembershipRole.Administrator)
    {
        var (client, csrf) = await SignInAsync(host, role);
        using (client)
        {
            using var response = await client.SendAsync(InstantRequest(orderId, csrf));
            return (response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>());
        }
    }

    // The read stored the order's package and line; the picking then stopped at the closed write switch, so nothing was sent.
    [PostgreSqlFact]
    public async Task An_order_without_a_package_is_read_in_the_request_then_the_picking_is_refused_while_writes_are_off()
    {
        var seed = await SeedAsync();
        var calls = new Calls();
        try
        {
            using var host = Host(Outcome.Found, calls, Remote(seed.OrderNumber));
            var (status, body) = await PostAsync(host, seed.OrderId);

            Assert.Equal(HttpStatusCode.UnprocessableEntity, status);
            Assert.Equal("EXTERNAL_WRITES_DISABLED", body.GetProperty("code").GetString());
            Assert.Equal(1, calls.Gets);
            var footprint = await FootprintAsync(seed.ConnectionId);
            Assert.Equal((1, 1, 1), (footprint.Orders, footprint.Lines, footprint.Packages));
            await AssertJobAsync(seed, JobStatus.Succeeded, null);
            // The read keeps the order-read cursor (and the line re-match one) as every order read does.
            Assert.Equal(("ORDERS_HOT,ORDER_LINE_REMATCH", null), (footprint.Cursors, footprint.ConnectionError));
        }
        finally { await CleanupAsync(seed); }
    }

    [PostgreSqlFact]
    public async Task An_order_that_already_has_a_new_package_is_not_read_again()
    {
        var seed = await SeedAsync(withPackage: true);
        var calls = new Calls();
        try
        {
            using var host = Host(Outcome.Found, calls, Remote(seed.OrderNumber));
            var (status, body) = await PostAsync(host, seed.OrderId);

            Assert.Equal(HttpStatusCode.UnprocessableEntity, status);
            Assert.Equal("PICKING_LINES_REQUIRED", body.GetProperty("code").GetString());
            Assert.Equal(0, calls.Gets);
            Assert.Equal(0, (await FootprintAsync(seed.ConnectionId)).Jobs);
        }
        finally { await CleanupAsync(seed); }
    }

    [PostgreSqlTheory]
    [InlineData(Outcome.Timeout, HttpStatusCode.ServiceUnavailable, "PAZARAMA_TIMEOUT")]
    [InlineData(Outcome.Refused, HttpStatusCode.UnprocessableEntity, "PAZARAMA_CREDENTIALS_REJECTED")]
    public async Task A_refused_or_timed_out_marketplace_read_answers_with_its_code_and_stores_nothing(Outcome outcome, HttpStatusCode expected, string code)
    {
        var seed = await SeedAsync();
        var calls = new Calls();
        try
        {
            using var host = Host(outcome, calls, null);
            var (status, body) = await PostAsync(host, seed.OrderId);

            Assert.Equal(expected, status);
            Assert.Equal(code, body.GetProperty("code").GetString());
            Assert.Equal(1, calls.Gets);
            var footprint = await FootprintAsync(seed.ConnectionId);
            Assert.Equal((1, 0, 0), (footprint.Orders, footprint.Lines, footprint.Packages));
            await AssertJobAsync(seed, outcome == Outcome.Refused ? JobStatus.Blocked : JobStatus.Dead, code);
            // A refused or failed read is counted on the order-read cursor, and refused keys show on the connection, as for any order read.
            Assert.Equal(("ORDERS_HOT", outcome == Outcome.Refused ? code : null), (footprint.Cursors, footprint.ConnectionError));
        }
        finally { await CleanupAsync(seed); }
    }

    // A marketplace's refusal can quote the keys it was sent: the answer keeps the text as it came, the job, its attempt and every
    // event keep it with the store's saved keys masked.
    [PostgreSqlTheory]
    [InlineData(Outcome.RefusedQuoting)]
    [InlineData(Outcome.TimeoutQuoting)]
    public async Task The_saved_keys_are_masked_in_the_queue_when_the_marketplace_quotes_them_and_not_in_the_answer(Outcome outcome)
    {
        var seed = await SeedAsync();
        var calls = new Calls();
        try
        {
            using var host = Host(outcome, calls, null);
            var protector = host.Services.GetRequiredService<IDataProtectionProvider>().CreateProtector("MarketplaceHub.PlatformCredential.v1");
            await using (var setup = NewContext())
            {
                setup.PlatformCredentials.Add(new PlatformCredential
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = fixture.TenantId,
                    ConnectionId = seed.ConnectionId,
                    CredentialType = "BASIC",
                    ProtectedPayload = BoundSecret.ProtectForConnection(protector, fixture.TenantId, seed.ConnectionId, JsonSerializer.Serialize(new { apiKey = SavedKey, apiSecret = SavedSecret })),
                    MaskedHint = "***"
                });
                await setup.SaveChangesAsync();
            }

            var (_, body) = await PostAsync(host, seed.OrderId);

            Assert.Contains(SavedSecret, body.GetProperty("title").GetString(), StringComparison.Ordinal);
            await using var db = NewContext();
            var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.ConnectionId == seed.ConnectionId);
            Assert.Contains(InlineRunSecrets.Mask, job.LastErrorSummary, StringComparison.Ordinal);
            var texts = new List<string> { JsonSerializer.Serialize(job) };
            texts.AddRange((await db.JobAttempts.AsNoTracking().Where(x => x.JobId == job.Id).ToListAsync()).Select(item => JsonSerializer.Serialize(item)));
            texts.AddRange((await db.IntegrationOutboxEvents.AsNoTracking().Where(x => x.TenantId == fixture.TenantId).ToListAsync()).Select(item => JsonSerializer.Serialize(item)));
            texts.AddRange((await db.AuditLogs.AsNoTracking().Where(x => x.TenantId == fixture.TenantId).ToListAsync()).Select(item => JsonSerializer.Serialize(item)));
            Assert.All(texts, text =>
            {
                Assert.DoesNotContain(SavedKey, text, StringComparison.Ordinal);
                Assert.DoesNotContain(SavedSecret, text, StringComparison.Ordinal);
            });
        }
        finally
        {
            await using var db = NewContext();
            await db.PlatformCredentials.Where(x => x.ConnectionId == seed.ConnectionId).ExecuteDeleteAsync();
            await CleanupAsync(seed);
        }
    }

    // The orders lock is taken by another job of the store (a scheduled read, a webhook): the targeted read is answered busy
    // (503) without a marketplace call, as it always was.
    [PostgreSqlFact]
    public async Task A_busy_orders_lock_answers_the_targeted_read_busy_and_asks_the_marketplace_nothing()
    {
        var seed = await SeedAsync();
        var calls = new Calls();
        try
        {
            await using var holder = NewContext();
            await using var held = await MarketplaceSyncExecutionLock.TryAcquireAsync(holder, seed.ConnectionId, MarketplaceJobTypes.ForPlatform("PAZARAMA", MarketplaceJobTypes.OrderSync), CancellationToken.None);
            Assert.NotNull(held);
            using var host = Host(Outcome.Found, calls, Remote(seed.OrderNumber));
            var (status, body) = await PostAsync(host, seed.OrderId);

            Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
            Assert.Equal("TARGETED_ORDER_SYNC_BUSY", body.GetProperty("code").GetString());
            // Nothing runs it later, so neither the answer nor the cancelled job says it is waiting.
            Assert.Contains("işleme alınmadı", body.GetRawText(), StringComparison.Ordinal);
            Assert.DoesNotContain("bekliyor", body.GetRawText(), StringComparison.Ordinal);
            Assert.Equal(0, calls.Gets);
            var footprint = await FootprintAsync(seed.ConnectionId);
            Assert.Equal((1, 0, 0), (footprint.Orders, footprint.Lines, footprint.Packages));
            await AssertBusyJobAsync(seed);
        }
        finally { await CleanupAsync(seed); }
    }

    [PostgreSqlFact]
    public async Task An_unknown_order_is_a_404_and_the_request_needs_its_idempotency_key_and_an_operations_role()
    {
        var calls = new Calls();
        using var host = Host(Outcome.Found, calls, null);
        var (client, csrf) = await SignInAsync(host, MembershipRole.Administrator);
        using (client)
        {
            using var missing = await client.SendAsync(InstantRequest(Guid.NewGuid(), csrf));
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            using var keyless = await client.SendAsync(InstantRequest(Guid.NewGuid(), csrf, key: false));
            Assert.Equal("IDEMPOTENCY_KEY_REQUIRED", (await ApiTestHost.ProblemAsync(keyless)).GetProperty("code").GetString());
        }
        var (readOnly, readOnlyCsrf) = await SignInAsync(host, MembershipRole.ReadOnly);
        using (readOnly)
        {
            using var refused = await readOnly.SendAsync(InstantRequest(Guid.NewGuid(), readOnlyCsrf));
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Equal("PERMISSION_DENIED", (await ApiTestHost.ProblemAsync(refused)).GetProperty("code").GetString());
        }
        Assert.Equal(0, calls.Gets);
    }

    private static IntegrationJob ScheduledRead(Guid tenantId, Guid connectionId, string orderNumber, string key, string trigger = "scheduled")
    {
        var job = IntegrationJobFactory.New(new IntegrationJobRequest(tenantId, connectionId, "PAZARAMA_ORDER_SYNC", JsonSerializer.Serialize(new { connectionId, externalOrderId = orderNumber, full = false }), key, "scheduled-read", DateTimeOffset.UtcNow.AddSeconds(-1))
        { TriggerType = trigger, Priority = 0, MaxAttempts = 3 });
        return job;
    }

    // The click and the store's scheduled order reads take turns: while the click's job is leased (it holds the store's "orders"
    // group) a scheduled read of the store is not leased; once it ends the scheduled read is leasable at once. The click, in turn,
    // finds a scheduled read that is running (it holds the orders lock) and is answered busy without a marketplace call, leaving
    // that read untouched.
    [PostgreSqlFact]
    public async Task The_click_and_a_scheduled_order_read_take_turns_without_starving_each_other()
    {
        var seed = await SeedAsync();
        try
        {
            Guid first, second;
            await using (var setup = NewContext())
            {
                var a = ScheduledRead(fixture.TenantId, seed.ConnectionId, seed.OrderNumber, $"scheduled:orders:{seed.ConnectionId:N}:1");
                var b = ScheduledRead(fixture.TenantId, seed.ConnectionId, seed.OrderNumber, $"scheduled:orders:{seed.ConnectionId:N}:2");
                setup.IntegrationJobs.AddRange(a, b);
                await setup.SaveChangesAsync();
                (first, second) = (a.Id, b.Id);
            }

            // 1) A scheduled read is running (leased, and it holds the orders lock) when the click arrives: the click is answered
            //    busy without a marketplace call, and the running read is left untouched; its turn then ends normally.
            await using (var workerContext = NewContext())
            {
                var leased = await Leases(workerContext).TryLeaseAsync(JobRetryPolicy.DefaultLeaseDuration, null, null, CancellationToken.None, null, first);
                Assert.NotNull(leased);
                await using var holder = NewContext();
                await using var held = await MarketplaceSyncExecutionLock.TryAcquireAsync(holder, seed.ConnectionId, "PAZARAMA_ORDER_SYNC", CancellationToken.None);
                Assert.NotNull(held);
                var calls = new Calls();
                using var busyHost = Host(Outcome.Found, calls, Remote(seed.OrderNumber));
                var (status, body) = await PostAsync(busyHost, seed.OrderId);
                Assert.Equal((HttpStatusCode.ServiceUnavailable, "TARGETED_ORDER_SYNC_BUSY", 0), (status, body.GetProperty("code").GetString(), calls.Gets));
                await using var verify = NewContext();
                var running = await verify.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == first);
                Assert.Equal((JobStatus.Leased, 1), (running.Status, running.AttemptCount));
                Assert.True(await Leases(workerContext).CompleteAsync(leased.Id, leased.LeaseToken, JobExecutionResult.Success(), CancellationToken.None));
            }

            // 2) The click runs (its read waits at the marketplace): the next scheduled read cannot be leased meanwhile (the click's
            //    job holds the store's orders group), and is leasable once the click ends.
            var gated = new Calls { Gate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
            using (var host = Host(Outcome.Found, gated, Remote(seed.OrderNumber)))
            {
                var (client, csrf) = await SignInAsync(host, MembershipRole.Administrator);
                using (client)
                {
                    var click = client.SendAsync(InstantRequest(seed.OrderId, csrf));
                    await gated.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
                    await using (var workerDb = NewContext())
                        Assert.Null(await Leases(workerDb).TryLeaseAsync(JobRetryPolicy.DefaultLeaseDuration, null, null, CancellationToken.None, null, second));
                    gated.Gate!.SetResult();
                    using var response = await click;
                    Assert.Equal("EXTERNAL_WRITES_DISABLED", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
                }
            }

            await using var after = NewContext();
            Assert.NotNull(await Leases(after).TryLeaseAsync(JobRetryPolicy.DefaultLeaseDuration, null, null, CancellationToken.None, null, second));
            Assert.Equal([JobStatus.Cancelled, JobStatus.Succeeded], await after.IntegrationJobs.AsNoTracking().Where(x => x.ConnectionId == seed.ConnectionId && x.JobDedupKey.StartsWith(InstantOrderReadRunner.KeyPrefix)).OrderBy(x => x.CreatedAt).Select(x => x.Status).ToListAsync());
        }
        finally { await CleanupAsync(seed); }
    }

    // A failed click is no problem record, but a manual "Siparişleri Yenile" read that dies and a scheduled one still are.
    [PostgreSqlFact]
    public async Task Only_the_clicks_own_failed_read_is_left_out_of_the_open_job_failures()
    {
        var seed = await SeedAsync();
        try
        {
            using (var host = Host(Outcome.Timeout, new Calls(), null))
                await PostAsync(host, seed.OrderId);
            await using var db = NewContext();
            var manual = ScheduledRead(fixture.TenantId, seed.ConnectionId, seed.OrderNumber, $"pazarama_order_sync:{seed.ConnectionId}:manual", trigger: "user");
            var scheduled = ScheduledRead(fixture.TenantId, seed.ConnectionId, seed.OrderNumber, $"scheduled:orders:{seed.ConnectionId:N}:2");
            foreach (var failed in new[] { manual, scheduled })
            {
                failed.Status = JobStatus.Dead;
                failed.CompletedAt = DateTimeOffset.UtcNow;
                failed.LastErrorCode = "PAZARAMA_TIMEOUT";
                db.IntegrationJobs.Add(failed);
            }
            await db.SaveChangesAsync();

            var open = await OpenJobFailures.Query(db, fixture.TenantId, includeAcknowledged: true).Where(x => x.ConnectionId == seed.ConnectionId).Select(x => x.Id).ToListAsync();
            Assert.Equal(new[] { manual.Id, scheduled.Id }.Order(), open.Order());
            Assert.Equal(1, await db.IntegrationJobs.CountAsync(x => x.ConnectionId == seed.ConnectionId && x.JobDedupKey.StartsWith(InstantOrderReadRunner.KeyPrefix) && x.Status == JobStatus.Dead));
        }
        finally { await CleanupAsync(seed); }
    }

    // A server that dies mid-read (here: a request that never returns, its lease then expired) leaves the job to the reaper; the
    // worker, which cannot lease it before, then runs the read again with the real processor, and the order is stored once.
    [PostgreSqlFact]
    public async Task A_server_that_dies_mid_read_leaves_the_read_to_the_worker_which_stores_the_order_once()
    {
        var seed = await SeedAsync();
        try
        {
            var hanging = new HangingProcessor();
            using var shutdown = new CancellationTokenSource();
            await using var apiDb = NewContext();
            var runner = new InstantOrderReadRunner(apiDb, Leases(apiDb), hanging, TimeProvider.System, new EphemeralDataProtectionProvider(), NullLogger<InstantOrderReadRunner>.Instance);
            var jobType = MarketplaceJobTypes.ForPlatform("PAZARAMA", MarketplaceJobTypes.OrderSync);
            var payload = JsonSerializer.Serialize(new { connectionId = seed.ConnectionId, externalOrderId = seed.OrderNumber, full = false });
            var request = runner.RunAsync(fixture.TenantId, seed.ConnectionId, jobType, payload, "crash-read", shutdown.Token);
            await hanging.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));

            await using var db = NewContext();
            var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.ConnectionId == seed.ConnectionId);
            Assert.Equal((JobStatus.Leased, 1), (job.Status, job.AttemptCount));
            // Born leased: the worker's general lease, with no job id, cannot take it.
            await using (var workerDb = NewContext())
            {
                var general = await Leases(workerDb).TryLeaseAsync(JobRetryPolicy.DefaultLeaseDuration, null, null, CancellationToken.None, jobType);
                Assert.True(general is null || general.Id != job.Id);
            }

            await db.IntegrationJobs.Where(x => x.Id == job.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.LeaseExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
            var worker = Leases(db);
            Assert.True(await worker.ReapExpiredAsync(CancellationToken.None) >= 1);
            await db.IntegrationJobs.Where(x => x.Id == job.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.AvailableAt, DateTimeOffset.UtcNow.AddSeconds(-1)));
            db.ChangeTracker.Clear();
            var leased = await worker.TryLeaseAsync(JobRetryPolicy.DefaultLeaseDuration, null, null, CancellationToken.None, null, job.Id);
            Assert.NotNull(leased);
            var calls = new Calls();
            var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, new ScriptedOrderPort(Outcome.Found, calls, Remote(seed.OrderNumber)), null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), TimeProvider.System);
            var result = await processor.ProcessAsync(leased.TenantId, leased.ConnectionId, leased.JobType, leased.PayloadJson, leased.CorrelationId, CancellationToken.None, leased.Id);
            Assert.True(result.Succeeded, result.ErrorSummary);
            Assert.True(await worker.CompleteAsync(leased.Id, leased.LeaseToken, result, CancellationToken.None));

            db.ChangeTracker.Clear();
            Assert.Equal((JobStatus.Succeeded, 2), ((await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == job.Id)) is var done ? (done.Status, done.AttemptCount) : default));
            var footprint = await FootprintAsync(seed.ConnectionId);
            Assert.Equal((1, 1, 1, 1), (footprint.Orders, footprint.Lines, footprint.Packages, calls.Gets));

            // The dead server's late completion is fenced.
            shutdown.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
            Assert.Equal(JobStatus.Succeeded, (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == job.Id)).Status);
        }
        finally { await CleanupAsync(seed); }
    }

    // The request's budget runs out or the server shuts down mid-read: the exception goes on (the budget's own 503), the job goes
    // back to the queue for the worker with its try back; an unexpected failure is raised too and uses one of the two tries.
    [PostgreSqlFact]
    public async Task A_read_cut_short_by_the_server_returns_to_the_queue_and_an_unexpected_failure_is_still_raised()
    {
        var seed = await SeedAsync();
        try
        {
            var jobType = MarketplaceJobTypes.ForPlatform("PAZARAMA", MarketplaceJobTypes.OrderSync);
            foreach (var (failure, code, attempts) in new (Exception, string, int)[] { (new OperationCanceledException(), "INLINE_BUDGET_EXHAUSTED", 0), (new InvalidOperationException("boom"), "INLINE_EXECUTION_FAILED", 1) })
            {
                await using var apiDb = NewContext();
                var runner = new InstantOrderReadRunner(apiDb, Leases(apiDb), new FailingProcessor(failure), TimeProvider.System, new EphemeralDataProtectionProvider(), NullLogger<InstantOrderReadRunner>.Instance);
                await Assert.ThrowsAsync(failure.GetType(), () => runner.RunAsync(fixture.TenantId, seed.ConnectionId, jobType, "{}", "cut-short-read", CancellationToken.None));
                await using var db = NewContext();
                var job = await db.IntegrationJobs.AsNoTracking().OrderByDescending(x => x.CreatedAt).FirstAsync(x => x.ConnectionId == seed.ConnectionId);
                Assert.Equal((JobStatus.RetryScheduled, code, attempts), (job.Status, job.LastErrorCode, job.AttemptCount));
                if (code == InlineJobRunner.FaultCode) Assert.Equal("Geçici bir sunucu hatası oluştu.", job.LastErrorSummary);
            }
        }
        finally { await CleanupAsync(seed); }
    }

    private sealed class FailingProcessor(Exception failure) : IMarketplaceJobProcessor
    {
        public Task<JobExecutionResult> ProcessAsync(Guid tenantId, Guid? connectionId, string jobType, string payloadJson, string correlationId, CancellationToken cancellationToken, Guid? jobId = null) => throw failure;
    }

    private sealed class HangingProcessor : IMarketplaceJobProcessor
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<JobExecutionResult> ProcessAsync(Guid tenantId, Guid? connectionId, string jobType, string payloadJson, string correlationId, CancellationToken cancellationToken, Guid? jobId = null)
        {
            Entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return JobExecutionResult.Success();
        }
    }

    // The read is safe to run twice (a worker taking it over after the server died, a scheduled read of the same order): the
    // second run adds no order, line, package, allocation, history row, notification, stock movement or reservation and no
    // "created" event; the only thing it touches is the order's and package's UpdatedAt/Version (a refresh event for the panel).
    [PostgreSqlFact]
    public async Task Reading_the_same_order_twice_leaves_the_same_rows_notices_stock_and_created_events()
    {
        var seed = await SeedAsync();
        Guid productId = Guid.Empty, variantId = Guid.Empty, itemId = Guid.Empty;
        try
        {
            // A catalogue variant with the line's SKU and stock on hand, so the read has stock to move.
            await using (var setup = NewContext())
            {
                var now = DateTimeOffset.UtcNow;
                var product = new Product { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, Title = "Anında işleme ürünü", Description = "Test", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
                var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, ProductId = product.Id, Sku = "SKU-INSTANT", SkuNormalized = "SKU-INSTANT", ModelCode = $"IO-{seed.OrderNumber}", OptionSignature = $"IO-{seed.OrderNumber}", CreatedAt = now, UpdatedAt = now };
                var item = new InventoryItem { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 5m, Available = 5m };
                setup.Products.Add(product);
                setup.ProductVariants.Add(variant);
                setup.InventoryItems.Add(item);
                await setup.SaveChangesAsync();
                (productId, variantId, itemId) = (product.Id, variant.Id, item.Id);
            }

            var remote = Remote(seed.OrderNumber);
            var jobType = MarketplaceJobTypes.ForPlatform("PAZARAMA", MarketplaceJobTypes.OrderSync);
            var payload = JsonSerializer.Serialize(new { connectionId = seed.ConnectionId, externalOrderId = seed.OrderNumber, full = false });
            async Task RunOnceAsync()
            {
                await using var db = NewContext();
                var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, new ScriptedOrderPort(Outcome.Found, new Calls(), remote), null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), TimeProvider.System);
                var result = await processor.ProcessAsync(fixture.TenantId, seed.ConnectionId, jobType, payload, "replay", CancellationToken.None);
                Assert.True(result.Succeeded, result.ErrorSummary);
            }

            await RunOnceAsync();
            var first = await FootprintAsync(seed.ConnectionId);
            var firstTenant = await TenantCountsAsync(itemId);
            await RunOnceAsync();
            var second = await FootprintAsync(seed.ConnectionId);
            var secondTenant = await TenantCountsAsync(itemId);

            Assert.Equal((1, 1, 1), (first.Orders, first.Lines, first.Packages));
            // The first read moved stock for the matched line (one unit); the second must not move it again.
            Assert.Equal((2, 4m), (firstTenant.Ledger, firstTenant.OnHand));
            Assert.Equal(first, second);
            Assert.Equal(firstTenant with { UpdatedEvents = 0 }, secondTenant with { UpdatedEvents = 0 });
            // Only the order and its package are refreshed (an "updated" event each at most); nothing else is announced again.
            Assert.InRange(secondTenant.UpdatedEvents - firstTenant.UpdatedEvents, 0, 2);
        }
        finally
        {
            await CleanupAsync(seed);
            await using var db = NewContext();
            await db.StockLedgerEntries.Where(x => x.InventoryItemId == itemId).ExecuteDeleteAsync();
            await db.StockReservations.Where(x => x.InventoryItemId == itemId).ExecuteDeleteAsync();
            await db.InventoryItems.Where(x => x.Id == itemId).ExecuteDeleteAsync();
            await db.ProductVariants.Where(x => x.Id == variantId).ExecuteDeleteAsync();
            await db.Products.Where(x => x.Id == productId).ExecuteDeleteAsync();
        }
    }

    // Notices and events of the whole tenant (this class runs one test at a time on its tenant); the stock rows are those of one
    // inventory item.
    internal sealed record TenantCounts(int Notices, int CreatedEvents, int UpdatedEvents, int Ledger, int Reservations, decimal OnHand);

    private async Task<TenantCounts> TenantCountsAsync(Guid itemId)
    {
        await using var db = NewContext();
        return new(await db.PanelNotifications.CountAsync(x => x.TenantId == fixture.TenantId),
            await db.IntegrationOutboxEvents.CountAsync(x => x.TenantId == fixture.TenantId && x.ResourceType != "jobs" && x.OperationType == "created"),
            await db.IntegrationOutboxEvents.CountAsync(x => x.TenantId == fixture.TenantId && x.ResourceType != "jobs" && x.OperationType == "updated"),
            await db.StockLedgerEntries.CountAsync(x => x.InventoryItemId == itemId),
            await db.StockReservations.CountAsync(x => x.InventoryItemId == itemId),
            await db.InventoryItems.Where(x => x.Id == itemId).Select(x => x.OnHand).SingleAsync());
    }

    // ARC-007 F2: the read is one job of the connection (it was none before), added already leased to the request for one try and
    // closed with the read's own outcome; once closed, no lease finds it, the worker's included. It is no open problem record.
    private async Task AssertJobAsync(Seed seed, JobStatus status, string? errorCode)
    {
        await using var db = NewContext();
        var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.ConnectionId == seed.ConnectionId);
        Assert.Equal(("PAZARAMA_ORDER_SYNC", status, errorCode), (job.JobType, job.Status, job.LastErrorCode));
        Assert.Equal(("user", 1, InlineJobRunnerAttempts, -3), (job.TriggerType, job.AttemptCount, job.MaxAttempts, job.Priority));
        Assert.StartsWith(InstantOrderReadRunner.KeyPrefix, job.JobDedupKey, StringComparison.Ordinal);
        Assert.Equal((null, true), (job.LockGroup, job.CompletedAt is not null && job.LeaseTokenHash is null));
        Assert.Contains(seed.OrderNumber, job.PayloadJson, StringComparison.Ordinal);
        var attempt = await db.JobAttempts.AsNoTracking().SingleAsync(x => x.JobId == job.Id);
        Assert.Equal((status == JobStatus.Succeeded, true), (attempt.Succeeded, attempt.CompletedAt is not null));
        Assert.Null(await Leases(db).TryLeaseAsync(JobRetryPolicy.DefaultLeaseDuration, null, null, CancellationToken.None, null, job.Id));
        Assert.DoesNotContain(job.Id, await OpenJobFailures.Query(db, fixture.TenantId, includeAcknowledged: true).Select(x => x.Id).ToListAsync());
    }

    private const int InlineJobRunnerAttempts = 2;

    // A store whose orders lock is busy: the read did not start, the job is cancelled with the busy answer and holds no attempt.
    private async Task AssertBusyJobAsync(Seed seed)
    {
        await using var db = NewContext();
        var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.ConnectionId == seed.ConnectionId);
        Assert.Equal((JobStatus.Cancelled, "TARGETED_ORDER_SYNC_BUSY", 0), (job.Status, job.LastErrorCode, job.AttemptCount));
        Assert.Equal(InstantOrderReadRunner.BusySummary, job.LastErrorSummary);
        Assert.Equal(0, await db.JobAttempts.CountAsync(x => x.JobId == job.Id));
    }

    private sealed class ScriptedOrderPort(Outcome outcome, Calls calls, RemoteOrder? order) : IOrderPort
    {
        public Task<AdapterResult<AdapterPageResult<RemoteOrder>>> PollAsync(AdapterContext context, OrderPollWindow window, AdapterPageRequest page, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<AdapterResult<RemoteOrder>> GetAsync(AdapterContext context, string externalOrderId, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref calls.Gets);
            calls.Entered.TrySetResult();
            if (calls.Gate is { } gate) gate.Task.Wait(cancellationToken);
            return Task.FromResult(outcome switch
            {
                Outcome.Timeout => AdapterResult<RemoteOrder>.Failure(new(AdapterErrorClass.TransientNetwork, "PAZARAMA_TIMEOUT", "Pazaryeri zamanında yanıt vermedi.", null, null, null)),
                Outcome.Refused => AdapterResult<RemoteOrder>.Failure(new(AdapterErrorClass.Authentication, "PAZARAMA_CREDENTIALS_REJECTED", "API anahtarı hatalı.", 401, null, null)),
                Outcome.RefusedQuoting => AdapterResult<RemoteOrder>.Failure(new(AdapterErrorClass.Authentication, "PAZARAMA_CREDENTIALS_REJECTED", $"Anahtar {SavedKey} ve şifre {SavedSecret} kabul edilmedi.", 401, null, null)),
                Outcome.TimeoutQuoting => AdapterResult<RemoteOrder>.Failure(new(AdapterErrorClass.TransientNetwork, "PAZARAMA_TIMEOUT", $"Zaman aşımı: {SavedKey} / {SavedSecret} isteği yanıtsız kaldı.", null, null, null)),
                _ => AdapterResult<RemoteOrder>.Success(order!, null)
            });
        }

        public Task<AdapterResult<PackageActionResult>> ExecutePackageActionAsync(AdapterContext context, PackageActionCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<IReadOnlyList<RemoteCargoCompany>>> GetChangeableCargoCompaniesAsync(AdapterContext context, string externalPackageId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<IReadOnlyList<RemotePackageableLine>>> GetPackageableLineItemsAsync(AdapterContext context, string externalLineItemId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<CreateOrderPackageResult>> CreateOrderPackageAsync(AdapterContext context, CreateOrderPackageCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<bool>> CreateCommonLabelAsync(AdapterContext context, CommonLabelRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<CommonLabelDocument>> GetCommonLabelAsync(AdapterContext context, string cargoTrackingNumber, CancellationToken cancellationToken, string format = "ZPL") => throw new NotSupportedException();
        public Task<AdapterResult<StageTestOrderResult>> CreateStageTestOrderAsync(AdapterContext context, string barcode, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
