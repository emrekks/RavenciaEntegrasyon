using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MarketplaceHub.Api.Common;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// What only the installation's own workspace may do (tenant plan 4.1 and 5.4): the owner of any other one is refused by the server.
[Collection("postgres-integration")]
public sealed class HostWorkspaceApiPostgreSqlTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    [PostgreSqlFact]
    public async Task TheServersCopyThePaidDrawingAndTheTrials_AnswerTheInstallationsOwnWorkspaceAlone()
    {
        // Also the installation's administrator, once the session is in another workspace.
        var (client, csrf, _) = await PlatformTenantsPostgreSqlTests.AdministratorAsync(fixture);
        using (client)
        {
            await using var scope = fixture.Host!.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.BootstrapStates.Where(x => x.Key == HostWorkspace.BootstrapKey).ExecuteDeleteAsync();
            var some = Guid.NewGuid();
            (HttpMethod Method, string Path)[] calls =
            [
                (HttpMethod.Get, "/api/v1/settings/offsite-backup"), (HttpMethod.Post, "/api/v1/settings/offsite-backup/run"),
                (HttpMethod.Get, "/api/v1/release-notes/owner"), (HttpMethod.Get, "/api/v1/platform/queue/lanes"), (HttpMethod.Get, "/api/v1/platform/queue/types/failures?jobType=X"),
                (HttpMethod.Get, "/api/v1/settings/ai"), (HttpMethod.Get, "/api/v1/settings/ai/usage"), (HttpMethod.Post, $"/api/v1/products/{some}/size-chart/generate"),
                (HttpMethod.Post, $"/api/v1/connections/{some}/hepsiburada-listing-page-probe"), (HttpMethod.Delete, $"/api/v1/connections/{some}/hepsiburada-listing-page-probe"),
                (HttpMethod.Post, $"/api/v1/invoices/{some}/stage-capability-probe-jobs")
            ];
            foreach (var (method, path) in calls)
                Assert.Equal((path, HttpStatusCode.Forbidden, HostWorkspace.RefusedCode), await SendAsync(client, method, path, csrf));
            var me = await client.GetFromJsonAsync<JsonElement>("/api/v1/auth/me");
            Assert.False(me.GetProperty("hostWorkspace").GetBoolean());
            // Marking a picture of its own as the size chart stays everyone's.
            Assert.NotEqual(HttpStatusCode.Forbidden, (await SendAsync(client, HttpMethod.Get, $"/api/v1/products/{some}/size-chart", csrf)).Status);

            await HostMarker.SetAsync(db, fixture.TenantId);
            foreach (var (method, path) in calls)
                Assert.NotEqual(HostWorkspace.RefusedCode, (await SendAsync(client, method, path, csrf)).Code);
            Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(client, HttpMethod.Get, "/api/v1/release-notes/owner", csrf)).Status);
            // Two of them pay or send: without an Idempotency-Key neither runs (ApiEndpointRulesTests.DeclaredBehindTheHostGate).
            foreach (var path in new[] { $"/api/v1/products/{some}/size-chart/generate", $"/api/v1/invoices/{some}/stage-capability-probe-jobs" })
                Assert.Equal("IDEMPOTENCY_KEY_REQUIRED", (await SendAsync(client, HttpMethod.Post, path, csrf, keyed: false)).Code);
            Assert.True((await client.GetFromJsonAsync<JsonElement>("/api/v1/auth/me")).GetProperty("hostWorkspace").GetBoolean());
            await HostMarker.ForgetAsync(db, fixture.TenantId);
        }
    }

    // A new route beside these is refused too, or this list says why it is not.
    [PostgreSqlFact]
    public void EveryRouteOfTheseAreasAsksForTheInstallationsWorkspace()
    {
        var routes = fixture.Host!.Services.GetServices<EndpointDataSource>().SelectMany(source => source.Endpoints).OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.RoutePattern.RawText is { } path && (path.Contains("/release-notes/owner", StringComparison.Ordinal) || path.Contains("/platform/queue/", StringComparison.Ordinal) || path.Contains("/settings/offsite-backup", StringComparison.Ordinal) || path.Contains("/settings/ai", StringComparison.Ordinal)
                || path.Contains("/size-chart/generate", StringComparison.Ordinal) || path.Contains("hepsiburada-listing-page-probe", StringComparison.Ordinal) || path.Contains("stage-capability-probe-jobs", StringComparison.Ordinal))).ToList();
        Assert.True(routes.Count >= 22, $"{routes.Count} routes found");
        Assert.All(routes, route => Assert.NotNull(route.Metadata.GetMetadata<HostWorkspaceOnly>()));
    }

    private static async Task<(string Path, HttpStatusCode Status, string? Code)> SendAsync(HttpClient client, HttpMethod method, string path, string csrf, bool keyed = true)
    {
        using var request = ApiTestHost.Json(method, path, csrf, new { });
        if (keyed) request.Headers.TryAddWithoutValidation("Idempotency-Key", Guid.NewGuid().ToString());
        request.Headers.TryAddWithoutValidation("If-Match", "\"v1\"");
        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        string? code = null;
        if (!response.IsSuccessStatusCode && body.StartsWith('{')) code = JsonDocument.Parse(body).RootElement.TryGetProperty("code", out var value) ? value.GetString() : null;
        return (path, response.StatusCode, code);
    }
}

// How often a marketplace is read, and pressed for a read, outside the installation's own workspace (tenant plan 5.4).
[Collection("postgres-integration")]
public sealed class ReadPacePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task AWorkspaceSwitchesAFlowButNeverPacesIt()
    {
        await WithStoreAsync("TRENDYOL", async (tenantId, connectionId) =>
        {
            async Task<(string? Code, ConnectionSyncPolicy Row)> SaveAsync(Func<ConnectionSyncPolicy, UpdateSyncPolicyCommand> change)
            {
                await using var db = fixture.CreateContext();
                var row = await db.ConnectionSyncPolicies.AsNoTracking().SingleAsync(x => x.ConnectionId == connectionId && x.ResourceType == "ORDERS");
                var saved = await new ConnectionSyncPolicies(db, fixture.TimeProvider, new ConfigurationBuilder().Build()).UpsertSyncPolicyAsync(tenantId, connectionId, "ORDERS", row.Version, change(row), CancellationToken.None);
                await using var check = fixture.CreateContext();
                return (saved.Error?.Code, await check.ConnectionSyncPolicies.AsNoTracking().SingleAsync(x => x.Id == row.Id));
            }

            foreach (var change in new Func<ConnectionSyncPolicy, UpdateSyncPolicyCommand>[]
            {
                row => new(60, row.OverlapSeconds, row.JitterSeconds, true), row => new(row.IntervalSeconds, row.OverlapSeconds + 60, row.JitterSeconds, true),
                row => new(row.IntervalSeconds, row.OverlapSeconds, row.JitterSeconds + 1, true), row => new(row.IntervalSeconds, row.OverlapSeconds, row.JitterSeconds, true, ResetToDefault: true)
            })
            {
                var (code, row) = await SaveAsync(change);
                Assert.Equal(("SYNC_CADENCE_LOCKED", 300, true), (code, row.IntervalSeconds, row.Enabled));
            }
            foreach (var enabled in new[] { false, true })
            {
                var (code, row) = await SaveAsync(row => new(row.IntervalSeconds, row.OverlapSeconds, row.JitterSeconds, enabled));
                Assert.Equal((null, 300, enabled), (code, row.IntervalSeconds, row.Enabled));
            }

            await using (var db = fixture.CreateContext()) await HostMarker.SetAsync(db, tenantId);
            var (allowed, paced) = await SaveAsync(row => new(120, row.OverlapSeconds, row.JitterSeconds, true));
            Assert.Equal((null, 120), (allowed, paced.IntervalSeconds));
        });
    }

    // Pressed twice, the open read is the answer; once it is done the next press waits out the flow's own interval, whichever button it is.
    [PostgreSqlFact]
    public async Task AFlowIsNotReadAgainByHandBeforeItsInterval()
    {
        await WithStoreAsync("TRENDYOL", async (tenantId, connectionId) =>
        {
            var first = await RunNowAsync(tenantId, connectionId, "ORDERS");
            Assert.Null(first.Error);
            Assert.Equal(first.Value, (await RunNowAsync(tenantId, connectionId, "ORDERS")).Value);
            Assert.Equal(first.Value, (await SyncOrdersAsync(tenantId, connectionId, null)).Value);

            await SettleAsync(first.Value, JobStatus.Succeeded, TimeSpan.FromMinutes(2));
            foreach (var refused in new[] { await RunNowAsync(tenantId, connectionId, "ORDERS"), await SyncOrdersAsync(tenantId, connectionId, null) })
            {
                Assert.Equal((ManualReadWait.Code, 409), (refused.Error?.Code, refused.Error!.Status));
                Assert.Equal("read-pace az önce okundu; 3 dakika sonra yeniden okunabilir.", refused.Error.Message);
            }
            // One order by its number is no flow read: it neither waits nor makes the next press wait.
            var one = await SyncOrdersAsync(tenantId, connectionId, "TY-1");
            Assert.Null(one.Error);
            await SettleAsync(one.Value, JobStatus.Succeeded, TimeSpan.Zero);
            // Another flow of the store has its own wait.
            Assert.Null((await RunNowAsync(tenantId, connectionId, "QUESTIONS")).Error);

            await SettleAsync(first.Value, JobStatus.Succeeded, TimeSpan.FromMinutes(5.1));
            Assert.Null((await RunNowAsync(tenantId, connectionId, "ORDERS")).Error);
        });
    }

    [PostgreSqlTheory]
    [InlineData(JobStatus.Dead)]
    [InlineData(JobStatus.Cancelled)]
    public async Task AReadThatFailedDoesNotMakeTheNextPressWait(JobStatus status)
    {
        await WithStoreAsync("TRENDYOL", async (tenantId, connectionId) =>
        {
            var first = await RunNowAsync(tenantId, connectionId, "ORDERS");
            await SettleAsync(first.Value, status, TimeSpan.FromSeconds(5));
            var again = await RunNowAsync(tenantId, connectionId, "ORDERS");
            Assert.Null(again.Error);
            Assert.NotEqual(first.Value, again.Value);
        });
    }

    // Flows without a short interval wait an hour; the three reconciliations share a job type but not their wait.
    [PostgreSqlFact]
    public async Task ASlowReadWaitsAnHour_EachReconciliationItsOwn()
    {
        await WithStoreAsync("TRENDYOL", async (tenantId, connectionId) =>
        {
            foreach (var flow in new[] { "ORDER_RECONCILE_SHORT", "ORDER_RECONCILE_DAILY", "REFERENCE_DATA" })
            {
                var first = await RunNowAsync(tenantId, connectionId, flow);
                Assert.True(first.Error is null, $"{flow}: {first.Error?.Code}");
                await SettleAsync(first.Value, JobStatus.Succeeded, TimeSpan.FromMinutes(59));
                Assert.Equal((flow, ManualReadWait.Code), (flow, (await RunNowAsync(tenantId, connectionId, flow)).Error?.Code));
                await SettleAsync(first.Value, JobStatus.Succeeded, TimeSpan.FromMinutes(61));
                Assert.Null((await RunNowAsync(tenantId, connectionId, flow)).Error);
            }
        });
    }

    [PostgreSqlFact]
    public async Task TheInstallationsOwnWorkspacePressesAsItAlwaysHas()
    {
        await WithStoreAsync("TRENDYOL", async (tenantId, connectionId) =>
        {
            await using (var db = fixture.CreateContext()) await HostMarker.SetAsync(db, tenantId);
            var first = await RunNowAsync(tenantId, connectionId, "ORDERS");
            await SettleAsync(first.Value, JobStatus.Succeeded, TimeSpan.FromSeconds(1));
            var again = await RunNowAsync(tenantId, connectionId, "ORDERS");
            Assert.Null(again.Error);
            Assert.NotEqual(first.Value, again.Value);
        });
    }

    // The worker reads every question whatever kind is asked for, so another kind is not another read.
    [PostgreSqlFact]
    public async Task QuestionsWaitWhateverKindIsAskedFor()
    {
        await WithStoreAsync("TRENDYOL", async (tenantId, connectionId) =>
        {
            var first = await SalesAsync(service => service.EnqueueQuestionSyncAsync(tenantId, connectionId, "PRODUCT", "read-pace", CancellationToken.None));
            Assert.Null(first.Error);
            Assert.Equal(first.Value, (await SalesAsync(service => service.EnqueueQuestionSyncAsync(tenantId, connectionId, "ORDER", "read-pace", CancellationToken.None))).Value);
            await SettleAsync(first.Value, JobStatus.Succeeded, TimeSpan.FromSeconds(5));
            foreach (var kind in new[] { null, "PRODUCT", "ORDER", "x1" })
                Assert.Equal(ManualReadWait.Code, (await SalesAsync(service => service.EnqueueQuestionSyncAsync(tenantId, connectionId, kind, "read-pace", CancellationToken.None))).Error?.Code);
        });
    }

    // Another firm's one long job would hold a background read back, and an open refresh is what the scheduled read waits for: both buttons
    // queue its questions as short work. The installation's own keep their place behind the returns.
    [PostgreSqlFact]
    public async Task AnotherFirmsRefreshedQuestionsAreShortWork()
    {
        await WithStoreAsync("TRENDYOL", async (tenantId, connectionId) =>
        {
            async Task<int[]> PrioritiesAsync()
            {
                var priorities = new List<int>();
                foreach (var press in new Func<Task<ServiceResult<Guid>>>[]
                {
                    () => RunNowAsync(tenantId, connectionId, "QUESTIONS"),
                    () => SalesAsync(service => service.EnqueueQuestionSyncAsync(tenantId, connectionId, null, "read-pace", CancellationToken.None))
                })
                {
                    var queued = await press();
                    Assert.Null(queued.Error);
                    await using var db = fixture.CreateContext();
                    priorities.Add(await db.IntegrationJobs.Where(job => job.Id == queued.Value).Select(job => job.Priority).SingleAsync());
                    await db.IntegrationJobs.Where(job => job.Id == queued.Value).ExecuteDeleteAsync();
                }
                return [.. priorities];
            }

            var own = JobPriorityPolicy.ForUser(MarketplaceJobTypes.QuestionSync);
            await using (var db = fixture.CreateContext()) await HostMarker.SetAsync(db, tenantId);
            Assert.All(await PrioritiesAsync(), priority => Assert.Equal(own, priority));
            await WithStoreAsync("TRENDYOL", async (hostId, _) =>
            {
                await using (var db = fixture.CreateContext()) await HostMarker.SetAsync(db, hostId);
                Assert.All(await PrioritiesAsync(), priority => Assert.Equal(JobPriorityPolicy.Interactive, priority));
            });
        });
    }

    // İade Senkronizasyonu reads everything: the smaller read of a "Şimdi Çalıştır" still open is not its answer, and once it has read, the wait holds for both.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL")]
    [InlineData("HEPSIBURADA")]
    public async Task AFullReturnsReadIsNotAnsweredByASmallerOne(string platform)
    {
        await WithStoreAsync(platform, async (tenantId, connectionId) =>
        {
            Task<ServiceResult<Guid>> FullAsync() => SalesAsync(service => service.EnqueueReturnSyncAsync(tenantId, connectionId, "read-pace", CancellationToken.None));
            var small = await RunNowAsync(tenantId, connectionId, "RETURNS");
            var full = await FullAsync();
            Assert.Null(full.Error);
            Assert.NotEqual(small.Value, full.Value);
            Assert.Equal(full.Value, (await FullAsync()).Value);
            await SettleAsync(small.Value, JobStatus.Succeeded, TimeSpan.FromSeconds(5));
            await SettleAsync(full.Value, JobStatus.Succeeded, TimeSpan.FromSeconds(5));
            Assert.Equal(ManualReadWait.Code, (await FullAsync()).Error?.Code);
            Assert.Equal(ManualReadWait.Code, (await RunNowAsync(tenantId, connectionId, "RETURNS")).Error?.Code);
        });
    }

    // Verileri Çek reads the lists and every order: once an hour, and its lists count for the lists' own button.
    [PostgreSqlFact]
    public async Task ReadingEverythingAgainWaitsAnHour()
    {
        await WithStoreAsync("TRENDYOL", async (tenantId, connectionId) =>
        {
            await using (var db = fixture.CreateContext())
            {
                db.PlatformCredentials.Add(new PlatformCredential { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, CredentialType = "API", ProtectedPayload = "x", MaskedHint = "x", CreatedAt = fixture.Now });
                await db.SaveChangesAsync();
            }
            async Task<ServiceResult<Guid>> ReadAllAsync(string key)
            {
                await using var db = fixture.CreateContext();
                var protection = new EphemeralDataProtectionProvider();
                var version = await db.PlatformConnections.Where(x => x.Id == connectionId).Select(x => x.Version).SingleAsync();
                return await new MarketplaceConnectionService(db, new CursorCodec(protection, fixture.TimeProvider), protection, fixture.TokenHasher, fixture.TimeProvider, new ConfigurationBuilder().Build())
                    .EnqueueInitialDataSyncAsync(tenantId, connectionId, key, version, "read-pace", CancellationToken.None);
            }
            async Task OrdersEndedAsync(JobStatus status, string? code)
            {
                await using var db = fixture.CreateContext();
                await db.IntegrationJobs.Where(x => x.TenantId == tenantId && x.JobDedupKey.EndsWith(":orders")).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, status).SetProperty(x => x.LastErrorCode, code));
            }
            async Task EndAllAsync(JobStatus status, TimeSpan ago)
            {
                await using var db = fixture.CreateContext();
                foreach (var id in await db.IntegrationJobs.Where(x => x.TenantId == tenantId).Select(x => x.Id).ToListAsync()) await SettleAsync(id, status, ago);
            }
            Assert.Null((await ReadAllAsync("k1")).Error);
            await EndAllAsync(JobStatus.Dead, TimeSpan.FromMinutes(1));
            Assert.Null((await ReadAllAsync("k1b")).Error);
            // The lists came, the orders did not, or their read was folded into another one: it can be asked for again.
            await EndAllAsync(JobStatus.Succeeded, TimeSpan.FromMinutes(1));
            await OrdersEndedAsync(JobStatus.Succeeded, MarketplaceSyncExecutionLock.CoalescedCode);
            Assert.Null((await ReadAllAsync("k1c")).Error);
            await EndAllAsync(JobStatus.Succeeded, TimeSpan.FromMinutes(1));
            await OrdersEndedAsync(JobStatus.Dead, "REMOTE_ERROR");
            Assert.Null((await ReadAllAsync("k2")).Error);
            await EndAllAsync(JobStatus.Succeeded, TimeSpan.FromMinutes(20));
            await OrdersEndedAsync(JobStatus.Succeeded, null);
            // The same press again is answered, before the wait is looked at.
            Assert.Null((await ReadAllAsync("k2")).Error);
            Assert.Contains("40 dakika sonra", (await ReadAllAsync("k3")).Error!.Message, StringComparison.Ordinal);
            Assert.Equal(ManualReadWait.Code, (await RunNowAsync(tenantId, connectionId, "REFERENCE_DATA")).Error?.Code);
            await EndAllAsync(JobStatus.Succeeded, TimeSpan.FromMinutes(61));
            Assert.Null((await ReadAllAsync("k4")).Error);
        });
    }

    // One order's invoice check opens the same job type as the flow: it is not the flow's read.
    [PostgreSqlFact]
    public async Task OneOrdersInvoiceCheckIsNotTheFlowsRead()
    {
        await WithStoreAsync("TRENDYOL", async (tenantId, connectionId) =>
        {
            var flow = await RunNowAsync(tenantId, connectionId, "ORDER_INVOICE_RECONCILIATION");
            Assert.Null(flow.Error);
            await using (var db = fixture.CreateContext())
                await db.IntegrationJobs.Where(x => x.Id == flow.Value).ExecuteUpdateAsync(set => set.SetProperty(x => x.JobDedupKey, "workspace-invoice-check:x")
                    .SetProperty(x => x.PayloadJson, "{\"targetOrderId\":\"0199\",\"batchSize\":1}"));
            var second = await RunNowAsync(tenantId, connectionId, "ORDER_INVOICE_RECONCILIATION");
            Assert.Null(second.Error);
            Assert.NotEqual(flow.Value, second.Value);
        });
    }

    // Pazaryeri Karşılaştırması reads the whole store whatever it is asked to compare: once an hour, unless it did not finish.
    [PostgreSqlFact]
    public async Task AComparisonWaitsAnHour()
    {
        await WithStoreAsync("TRENDYOL", async (tenantId, connectionId) =>
        {
            async Task<ServiceResult<MarketplaceComparisonStarted>> CompareAsync()
            {
                await using var db = fixture.CreateContext();
                return await new MarketplaceComparisonService(db, fixture.TimeProvider).StartAsync(tenantId, Guid.NewGuid(), new([connectionId], [MarketplaceComparisonFields.Stock]), Guid.NewGuid().ToString(), "read-pace", CancellationToken.None);
            }
            async Task EndAsync(string status, TimeSpan ago)
            {
                await using var db = fixture.CreateContext();
                var at = DateTimeOffset.UtcNow - ago;
                await db.IntegrationJobs.Where(x => x.TenantId == tenantId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, JobStatus.Succeeded));
                await db.MarketplaceComparisonRuns.Where(x => x.TenantId == tenantId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, status).SetProperty(x => x.CreatedAt, at));
            }
            Assert.Null((await CompareAsync()).Error);
            await EndAsync(MarketplaceComparisonStatuses.Failed, TimeSpan.FromMinutes(1));
            Assert.Null((await CompareAsync()).Error);
            await EndAsync(MarketplaceComparisonStatuses.Completed, TimeSpan.FromMinutes(20));
            var refused = await CompareAsync();
            Assert.Equal((409, ManualReadWait.Code), (refused.Error!.Status, refused.Error.Code));
            Assert.Contains("40 dakika sonra", refused.Error.Message, StringComparison.Ordinal);
            await EndAsync(MarketplaceComparisonStatuses.Completed, TimeSpan.FromMinutes(61));
            Assert.Null((await CompareAsync()).Error);
        });
    }

    // Two people press at the same moment: one job.
    [PostgreSqlFact]
    public async Task TwoPressesAtOnceOpenOneRead()
    {
        await WithStoreAsync("TRENDYOL", async (tenantId, connectionId) =>
        {
            var presses = await Task.WhenAll(Enumerable.Range(0, 4).Select(index => index % 2 == 0 ? RunNowAsync(tenantId, connectionId, "ORDERS") : SyncOrdersAsync(tenantId, connectionId, null)));
            Assert.All(presses, press => Assert.Null(press.Error));
            Assert.Single(presses.Select(press => press.Value).Distinct());
        });
    }

    [PostgreSqlFact]
    public async Task TheStockAndPriceControl_IsSwitchedAndMoved_NeverPaced()
    {
        await WithStoreAsync("TRENDYOL", async (tenantId, connectionId) =>
        {
            await using (var seed = fixture.CreateContext())
            {
                seed.FullStockReconcileSchedules.Add(new FullStockReconcileSchedule
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenantId,
                    ConnectionId = connectionId,
                    Frequency = FullStockReconcilePolicy.Every2Hours,
                    Hour = 1,
                    Minute = 0,
                    DayOfWeek = 1,
                    Mode = FullStockReconcileModes.Diff,
                    CycleMode = FullStockReconcileModes.Diff,
                    UpdatedAt = fixture.Now
                });
                await seed.SaveChangesAsync();
            }
            async Task<(string? Code, FullStockReconcileSchedule Row)> SaveAsync(FullStockReconcileScheduleCommand command)
            {
                await using var db = fixture.CreateContext();
                var saved = await new FullStockReconcileService(db, fixture.TimeProvider, new ConfigurationBuilder().Build()).SetScheduleAsync(tenantId, null, connectionId, command, CancellationToken.None);
                await using var check = fixture.CreateContext();
                return (saved.Error?.Code, await check.FullStockReconcileSchedules.AsNoTracking().SingleAsync(x => x.ConnectionId == connectionId));
            }

            foreach (var command in new FullStockReconcileScheduleCommand[]
            {
                new(FullStockReconcilePolicy.Hourly, 1, 1, 0), new(FullStockReconcilePolicy.Every2Hours, 1, 1, 0, FullStockReconcileModes.Full), new(FullStockReconcilePolicy.Every2Hours, 1, 1, 0, null, FullStockReconcileModes.Shadow)
            })
                Assert.Equal(("SYNC_CADENCE_LOCKED", FullStockReconcilePolicy.Every2Hours), ((await SaveAsync(command)) is var refused ? (refused.Code, refused.Row.Frequency) : default));

            Assert.Equal((null, FullStockReconcilePolicy.Off), await SaveAsync(new(FullStockReconcilePolicy.Off, 1, 1, 0)) is var closed ? (closed.Code, closed.Row.Frequency) : default);
            Assert.Equal("SYNC_CADENCE_LOCKED", (await SaveAsync(new(FullStockReconcilePolicy.Daily, 1, 1, 0))).Code);
            var (code, row) = await SaveAsync(new(FullStockReconcilePolicy.Every2Hours, 3, 1, 15));
            Assert.Equal((null, FullStockReconcilePolicy.Every2Hours, FullStockReconcileModes.Diff, FullStockReconcileModes.Diff, 3, 15), (code, row.Frequency, row.Mode, row.CycleMode, row.Hour, row.Minute));
        });
    }

    private async Task<ServiceResult<Guid>> RunNowAsync(Guid tenantId, Guid connectionId, string flow)
    {
        await using var db = fixture.CreateContext();
        return await new ScheduledJobProducer(db, fixture.TimeProvider, new ConfigurationBuilder().Build()).RunNowAsync(tenantId, connectionId, flow, "read-pace", CancellationToken.None);
    }

    private Task<ServiceResult<Guid>> SyncOrdersAsync(Guid tenantId, Guid connectionId, string? orderNumber) =>
        SalesAsync(service => service.EnqueueOrderSyncAsync(tenantId, connectionId, orderNumber, false, "read-pace", CancellationToken.None));

    private async Task<ServiceResult<Guid>> SalesAsync(Func<MarketplaceSalesService, Task<ServiceResult<Guid>>> press)
    {
        await using var db = fixture.CreateContext();
        return await press(new MarketplaceSalesService(db, new CursorCodec(new EphemeralDataProtectionProvider(), fixture.TimeProvider), new ConfigurationBuilder().Build(), null!, null!, null!, null!, fixture.TimeProvider));
    }

    private async Task SettleAsync(Guid jobId, JobStatus status, TimeSpan ago)
    {
        await using var db = fixture.CreateContext();
        var at = DateTimeOffset.UtcNow - ago;
        await db.IntegrationJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, status).SetProperty(x => x.CreatedAt, at).SetProperty(x => x.CompletedAt, at));
    }

    private async Task WithStoreAsync(string platform, Func<Guid, Guid, Task> run)
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"pace-{Guid.NewGuid():N}"[..20], DisplayName = "read-pace", CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };
        var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = platform,
            Environment = "PRODUCTION",
            DisplayName = "read-pace",
            ExternalStoreId = Guid.NewGuid().ToString("N"),
            Status = "ACTIVE",
            ApiVersion = "V1",
            SettingsJson = "{}"
        };
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(connection);
            seed.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = "ORDERS", IntervalSeconds = 300, OverlapSeconds = 600, JitterSeconds = 0, Enabled = true, Version = 1 });
            await seed.SaveChangesAsync();
        }
        try { await run(tenant.Id, connection.Id); }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await HostMarker.ForgetAsync(cleanup, tenant.Id);
            await cleanup.MarketplaceComparisonRuns.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.IntegrationJobs.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.FullStockReconcileSchedules.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.ConnectionSyncPolicies.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.IntegrationOutboxEvents.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.OperationalIssues.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.AuditLogs.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.PlatformCredentials.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.PlatformConnections.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await cleanup.Tenants.Where(x => x.Id == tenant.Id).ExecuteDeleteAsync();
        }
    }
}
