using System.Net;
using MarketplaceHub.Api.Operations;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-011, F1: the shadow in the real host, on real data of two tenants. (The API and tenant isolation test classes also run with the
// shadow on and fail at their end when it saw a query of our own code that no TenantFilterShadowKnownPaths entry names.)
[Collection("postgres-integration")]
public sealed class TenantFilterShadowHostPostgreSqlTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    private async Task<(Guid First, Guid Second)> TwoTenantsWithABrandEachAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var tenants = new[] { Guid.CreateVersion7(), Guid.CreateVersion7() };
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        foreach (var id in tenants)
        {
            db.Tenants.Add(new Tenant { Id = id, Code = $"shadow-{id:N}", DisplayName = "Shadow", CreatedAt = now, UpdatedAt = now });
            db.Brands.Add(new Brand { Id = Guid.CreateVersion7(), TenantId = id, Name = $"Marka{id:N}"[..12], NormalizedName = $"MARKA{id:N}"[..12].ToUpperInvariant(), CreatedAt = now, UpdatedAt = now });
        }
        await db.SaveChangesAsync();
        return (tenants[0], tenants[1]);
    }

    [PostgreSqlFact]
    public async Task A_query_that_lost_its_tenant_condition_is_counted_and_still_returns_what_it_returned()
    {
        var (first, second) = await TwoTenantsWithABrandEachAsync();
        var shadow = TenantFilterShadowTestSupport.Shared;
        var before = shadow.UnfilteredQueries;
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        // The filtered query sees one tenant; the one written without the condition sees both: the shadow counts it, changes nothing.
        var filtered = await db.Brands.AsNoTracking().Where(x => x.TenantId == first && x.Name != "unused-name-a").Select(x => x.TenantId).ToListAsync();
        var unfiltered = await db.Brands.AsNoTracking().Where(x => x.Name != "unused-name-b").Select(x => x.TenantId).ToListAsync();

        Assert.Equal([first], filtered);
        Assert.Contains(first, unfiltered);
        Assert.Contains(second, unfiltered);
        Assert.Equal(before + 1, shadow.UnfilteredQueries);
        var entry = Assert.Single(shadow.Entries, x => x.Caller.Contains(nameof(A_query_that_lost_its_tenant_condition_is_counted_and_still_returns_what_it_returned), StringComparison.Ordinal));
        Assert.Equal(("Brand", "MarketplaceHub.Application.Tests", null), (entry.Entity, entry.Origin, entry.AllTenantsReason));
        Assert.Equal(0L, shadow.Failures);
        // Our own tests' queries are not judged by the known-paths list.
        Assert.DoesNotContain(TenantFilterShadowTestSupport.Unknown(shadow), x => x.StartsWith("Brand@", StringComparison.Ordinal));
    }

    [PostgreSqlFact]
    public async Task Switched_off_the_host_has_no_shadow_and_answers_the_same()
    {
        using var off = fixture.Host!.WithWebHostBuilder(builder => builder.UseSetting(TenantFilterShadow.SwitchKey, "false"));
        Assert.Null(off.Services.GetService<TenantFilterShadow>());
        Assert.Null(off.Services.GetService<IEnumerable<Microsoft.Extensions.Hosting.IHostedService>>()?.FirstOrDefault(x => x.GetType().Name == "TenantFilterShadowStartup"));

        var (clientOff, _, signInOff) = await SignInAsync(off);
        var (clientOn, _, signInOn) = await fixture.SignInAsync(MembershipRole.Administrator, ownNetwork: true);
        using (clientOff)
        using (signInOff)
        using (clientOn)
        using (signInOn)
        {
            using var withoutShadow = await clientOff.GetAsync("/api/v1/dashboard/integration-matrix");
            using var withShadow = await clientOn.GetAsync("/api/v1/dashboard/integration-matrix");
            Assert.Equal((HttpStatusCode.OK, HttpStatusCode.OK), (withoutShadow.StatusCode, withShadow.StatusCode));
            Assert.Equal(await withShadow.Content.ReadAsStringAsync(), await withoutShadow.Content.ReadAsStringAsync());
        }
    }

    // The API's own background services and what one pass of each reads. The test hosts start none of these passes (three loops are left
    // out, the warm-up is on in production only, the session watcher waits for an open connection), so the shadow never saw their queries
    // here: the warm-up's tenant list reached live as an unknown pair (16 Dec 2026, a warning at every API start). Null: no query of ours
    // (a raw catalogue read, a LISTEN, counters). The clock given to a sweep is far in the past, so its queries run and find nothing.
    private static readonly DateTimeOffset LongAgo = DateTimeOffset.UnixEpoch;
    private static readonly Dictionary<string, Func<IServiceProvider, Task>?> BackgroundReads = new(StringComparer.Ordinal)
    {
        ["ReadPathWarmup"] = async services =>
        {
            var outcome = await ReadPathWarmup.RunAsync(services.GetRequiredService<IServiceScopeFactory>(), ReadPathWarmup.TenantsAsync, ReadPathWarmup.Reads, NullLogger.Instance, CancellationToken.None);
            Assert.True(outcome is { Tenants: > 0, Failed: 0 } && outcome.Succeeded == outcome.Tenants * ReadPathWarmup.Reads.Count, outcome.ToString());
        },
        ["OperationsRealtimeBroadcaster"] = async services =>
        {
            var outbox = services.GetRequiredService<OperationsRealtimeOutbox>();
            await outbox.ReadDueEventsAsync(LongAgo, CancellationToken.None);
            await outbox.MarkPublishedAsync(Guid.Empty, [], LongAgo, CancellationToken.None);
            await outbox.RecordFailureAsync(Guid.Empty, [], LongAgo, new InvalidOperationException("test"), CancellationToken.None);
        },
        ["OperationsHubSessionWatcher"] = services => services.GetRequiredService<OperationsSessionCheck>().ValidAsync([], LongAgo, CancellationToken.None),
        ["ApiIdempotencyRetentionService"] = services => services.GetRequiredService<ApiIdempotencySweep>().RunAsync(LongAgo, CancellationToken.None),
        ["PurgedFileRetentionService"] = async services =>
        {
            var sweep = services.GetRequiredService<LeftoverSweep>();
            await sweep.MarkOrphanFilesAsync(LongAgo, CancellationToken.None);
            await sweep.PurgeFilesAsync(LongAgo, NullLogger.Instance, CancellationToken.None);
            await sweep.RemoveReplacedKeysAsync(CancellationToken.None);
            await sweep.RemoveDeletedConnectionsAsync(CancellationToken.None);
            await sweep.SweepStagedAsync(LongAgo, NullLogger.Instance, CancellationToken.None);
            await sweep.RemoveArchiveOrphansAsync(LongAgo, NullLogger.Instance, CancellationToken.None);
        },
        ["ApnsKeyCheck"] = null,
        ["DatabaseRoleCheck"] = null,
        ["CategoryRequirementsChangeListener"] = null,
        ["TenantFilterShadowStartup"] = null,
        ["TenantQueryFilterStartup"] = null,
        ["TenantIsolationChecksReport"] = null,
        ["OfferWriteShadowStartup"] = null,
        ["WriteGateLogStartup"] = null,
        ["SharedReferenceReadsLog"] = null
    };

    [PostgreSqlFact]
    public void Every_background_service_of_the_api_has_its_reads_in_the_shadow_check()
    {
        var registered = fixture.Host!.Services.GetServices<IHostedService>().Select(x => x.GetType())
            .Where(x => x.Namespace?.StartsWith("MarketplaceHub.", StringComparison.Ordinal) == true)
            .Concat(ApiTestHost.BackgroundLoopsLeftOut.OfType<Type>()).Select(x => x.Name).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        Assert.Equal(BackgroundReads.Keys.Order(StringComparer.Ordinal), registered);
    }

    [PostgreSqlFact]
    public async Task No_background_service_of_the_api_reads_without_a_tenant_condition_that_is_not_declared()
    {
        var shadow = TenantFilterShadowTestSupport.Shared;
        var store = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = fixture.TenantId,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = "TRENDYOL",
            Environment = "STAGE",
            DisplayName = "Shadow",
            ExternalStoreId = $"s-{Guid.NewGuid():N}"[..12],
            Status = "ACTIVE",
            ApiVersion = "V1"
        };
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.PlatformConnections.Add(store);
        await db.SaveChangesAsync();
        // F5: nor in a scope without a tenant.
        var checks = fixture.Host.Services.GetRequiredService<TenantIsolationChecks>();
        var findings = checks.Entries.ToDictionary(x => (x.Finding, x.Path), x => x.Count);
        try
        {
            var before = TenantFilterShadowTestSupport.UnknownEntries(shadow).Select(TenantFilterShadowAudit.Key).ToHashSet(StringComparer.Ordinal);
            foreach (var run in BackgroundReads.Values.OfType<Func<IServiceProvider, Task>>())
            {
                await using var pass = fixture.Host.Services.CreateAsyncScope();
                await run(pass.ServiceProvider);
            }
            Assert.Equal([], TenantFilterShadowTestSupport.UnknownEntries(shadow).Select(TenantFilterShadowAudit.Key).Where(x => !before.Contains(x)).Distinct(StringComparer.Ordinal));
            Assert.Equal([], checks.Entries.Where(x => x.Count > findings.GetValueOrDefault((x.Finding, x.Path))).Select(x => $"{x.Finding} {x.Path}"));
            // The shadow did look at them: the warm-up's tenant list and a sweep, each on its declared path.
            Assert.All(shadow.UnnamedEntries.Where(x => x.Caller is "ReadWarmupTenants.ListAsync" or "ApiIdempotencyRetention.SweepAsync"), x => Assert.True(x.Known));
            Assert.Contains(shadow.UnnamedEntries, x => x is { Entity: "PlatformConnection", Caller: "ReadWarmupTenants.ListAsync" });
            Assert.Contains(shadow.UnnamedEntries, x => x is { Entity: "ApiIdempotencyRecord", Caller: "ApiIdempotencyRetention.SweepAsync" });
            Assert.Equal(0L, shadow.Failures);
        }
        finally
        {
            await db.PlatformConnections.Where(x => x.TenantId == fixture.TenantId && x.Id == store.Id).ExecuteDeleteAsync();
        }
    }

    // The dispatcher settles one tenant's events at a time: given another tenant's event id too, it leaves that one alone.
    [PostgreSqlFact]
    public async Task The_realtime_outbox_settles_only_the_events_of_its_tenant()
    {
        var (first, second) = await TwoTenantsWithABrandEachAsync();
        var now = DateTimeOffset.UtcNow;
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var outbox = scope.ServiceProvider.GetRequiredService<OperationsRealtimeOutbox>();
        IntegrationOutboxEvent Event(Guid tenantId) => new() { Id = Guid.CreateVersion7(), TenantId = tenantId, ResourceType = "jobs", OperationType = "updated", AggregateType = "Test", PayloadJson = "{}", CreatedAt = now, NextAttemptAt = now.AddHours(1) };
        var (sent, failed, other) = (Event(first), Event(first), Event(second));
        db.IntegrationOutboxEvents.AddRange(sent, failed, other);
        await db.SaveChangesAsync();
        try
        {
            await outbox.MarkPublishedAsync(first, [sent.Id, other.Id], now, CancellationToken.None);
            await outbox.RecordFailureAsync(first, [failed.Id, other.Id], now, new InvalidOperationException("hub down"), CancellationToken.None);

            var rows = await db.IntegrationOutboxEvents.AsNoTracking().Where(x => x.TenantId == first || x.TenantId == second).ToDictionaryAsync(x => x.Id);
            Assert.Equal((true, 1, null), (rows[sent.Id].PublishedAt is not null, rows[sent.Id].DispatchAttempts, rows[sent.Id].LastDispatchError));
            Assert.Equal((false, 1, "hub down"), (rows[failed.Id].PublishedAt is not null, rows[failed.Id].DispatchAttempts, rows[failed.Id].LastDispatchError));
            Assert.Equal((false, 0, null), (rows[other.Id].PublishedAt is not null, rows[other.Id].DispatchAttempts, rows[other.Id].LastDispatchError));
        }
        finally
        {
            await db.IntegrationOutboxEvents.Where(x => x.TenantId == first || x.TenantId == second).ExecuteDeleteAsync();
        }
    }

    private async Task<(HttpClient Client, string Csrf, HttpResponseMessage SignIn)> SignInAsync(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<MarketplaceHub.Api.Security.SessionAuthMiddleware> host)
    {
        var client = host.CreateClient();
        var csrf = await fixture.Host!.CsrfAsync(client);
        var signIn = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/login", csrf, new { email = fixture.Email(MembershipRole.Administrator), password = ApiEndToEndFixture.Password }));
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
        return (client, csrf, signIn);
    }
}
