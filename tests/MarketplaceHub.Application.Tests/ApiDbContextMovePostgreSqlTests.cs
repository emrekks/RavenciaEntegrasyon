using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-004, first move (10 Dec 2026): the read-only and single-table endpoints that took AppDbContext themselves now call a
// service. This class pins what each answers (status, headers that matter, the body with ids and times masked) through the
// real API pipeline on PostgreSQL; it was written and run green against the endpoints that still held the context, and the
// move keeps every line. Every list is also asked with another tenant's rows present (the tenant filter must stay).
[Collection("postgres-integration")]
public sealed partial class ApiDbContextMovePostgreSqlTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    [GeneratedRegex("[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}", RegexOptions.CultureInvariant)]
    private static partial Regex Guids();

    [GeneratedRegex(@"\d{4}-\d\d-\d\dT[\d:.]+(Z|[+-]\d\d:\d\d)", RegexOptions.CultureInvariant)]
    private static partial Regex Times();

    private static string Masked(string body) => Times().Replace(Guids().Replace(body, "<id>"), "<t>");

    private static async Task<string> BodyAsync(HttpResponseMessage response) => Masked(await response.Content.ReadAsStringAsync());

    private static HttpRequestMessage Keyed(HttpMethod method, string path, string csrf, object? body = null, long? ifMatch = null)
    {
        var request = ApiTestHost.Json(method, path, csrf, body);
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        if (ifMatch is { } version) request.Headers.TryAddWithoutValidation("If-Match", $"\"v{version}\"");
        return request;
    }

    private async Task<T> WithDbAsync<T>(Func<AppDbContext, Task<T>> work)
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    private Task WithDbAsync(Func<AppDbContext, Task> work) => WithDbAsync(async db => { await work(db); return 0; });

    private static PlatformConnection Connection(Guid tenantId, string platform, string status = "ACTIVE") => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        PublicId = Guid.CreateVersion7(),
        PlatformCode = platform,
        Environment = "PRODUCTION",
        DisplayName = $"{platform} magaza",
        ExternalStoreId = $"store-{Guid.NewGuid():N}",
        Status = status,
        ApiVersion = "V1",
        SettingsJson = "{}",
        Version = 1
    };

    // Another tenant with its own connection: rows seeded under it must never show up for the fixture's tenant.
    private async Task<(Guid TenantId, PlatformConnection Connection)> OtherTenantAsync(string platform = "TRENDYOL")
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"other-{Guid.NewGuid():N}", DisplayName = "Other", CreatedAt = now, UpdatedAt = now };
        var connection = Connection(tenant.Id, platform);
        await WithDbAsync(async db =>
        {
            db.Tenants.Add(tenant);
            db.PlatformConnections.Add(connection);
            await db.SaveChangesAsync();
        });
        return (tenant.Id, connection);
    }

    private async Task<PlatformConnection> OwnConnectionAsync(string platform = "TRENDYOL", string status = "ACTIVE")
    {
        var connection = Connection(fixture.TenantId, platform, status);
        await WithDbAsync(async db =>
        {
            db.PlatformConnections.Add(connection);
            await db.SaveChangesAsync();
        });
        return connection;
    }

    // The whole appearance answer: the three values that change, the built-in palettes and theme list that do not.
    private static string AppearanceBody(string fontFamily, string fontSize, long version) =>
        $"{{\"settings\":{{\"fontFamily\":\"{fontFamily}\",\"fontSize\":\"{fontSize}\",\"themeMode\":\"dark\",{AppearanceRest},\"version\":{version}}}";

    private const string AppearanceRest = "\"colors\":{\"dark\":{\"bg\":\"#101014\",\"sidebar\":\"#18181f\",\"surface\":\"#18181f\",\"surfaceRaised\":\"#202028\",\"surfaceSoft\":\"#272730\",\"border\":\"#303039\",\"borderStrong\":\"#41414d\",\"ink\":\"#f4f4f7\",\"muted\":\"#aaaab9\",\"subtle\":\"#858595\",\"primary\":\"#8b5cf6\",\"primaryHover\":\"#7c3aed\",\"primarySoft\":\"#302443\",\"accent\":\"#4adea0\",\"accentSoft\":\"#1c332c\",\"warning\":\"#f6c16b\",\"warningSoft\":\"#382f22\",\"danger\":\"#fb858b\",\"dangerSoft\":\"#3c252b\",\"info\":\"#83b4ff\"},\"light\":{\"bg\":\"#d4d9e2\",\"sidebar\":\"#dde1e8\",\"surface\":\"#e5e8ee\",\"surfaceRaised\":\"#ebeef3\",\"surfaceSoft\":\"#d9dde6\",\"border\":\"#bfc6d3\",\"borderStrong\":\"#96a0b4\",\"ink\":\"#1b2232\",\"muted\":\"#4b566c\",\"subtle\":\"#69758d\",\"primary\":\"#5b44d2\",\"primaryHover\":\"#4b36bb\",\"primarySoft\":\"#d8d2f4\",\"accent\":\"#0f7864\",\"accentSoft\":\"#cde4db\",\"warning\":\"#8a560d\",\"warningSoft\":\"#eadab5\",\"danger\":\"#a2344f\",\"dangerSoft\":\"#eacdd5\",\"info\":\"#2f5aa8\"}},\"colorThemes\":[{\"id\":\"default-dark\",\"name\":\"Ravencia — Grafit\",\"builtIn\":true,\"palette\":{\"bg\":\"#101014\",\"sidebar\":\"#18181f\",\"surface\":\"#18181f\",\"surfaceRaised\":\"#202028\",\"surfaceSoft\":\"#272730\",\"border\":\"#303039\",\"borderStrong\":\"#41414d\",\"ink\":\"#f4f4f7\",\"muted\":\"#aaaab9\",\"subtle\":\"#858595\",\"primary\":\"#8b5cf6\",\"primaryHover\":\"#7c3aed\",\"primarySoft\":\"#302443\",\"accent\":\"#4adea0\",\"accentSoft\":\"#1c332c\",\"warning\":\"#f6c16b\",\"warningSoft\":\"#382f22\",\"danger\":\"#fb858b\",\"dangerSoft\":\"#3c252b\",\"info\":\"#83b4ff\"}}]}";

    // ---- Settings › appearance (the other four settings pairs are pinned by ApiEndToEndTests, PlatformUpdateChoiceEndToEndTests, ResendReminderEndToEndTests)

    [PostgreSqlFact]
    public async Task Appearance_IsReadWrittenAndVersionedPerTenant()
    {
        var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Administrator, ownNetwork: true);
        using (client)
        using (signIn)
        {
            // Another tenant's stored appearance must not be read for this one.
            var other = await OtherTenantAsync();
            var now = DateTimeOffset.UtcNow;
            await WithDbAsync(async db =>
            {
                db.TenantSettings.Add(new TenantSetting { TenantId = other.TenantId, Key = "appearance", ValueJson = "{\"fontFamily\":\"arial\",\"fontSize\":\"xl\"}", UpdatedAt = now, Version = 5 });
                await db.SaveChangesAsync();
            });

            using var first = await client.GetAsync("/api/v1/settings/appearance");
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            Assert.Null(first.Headers.ETag);
            var defaults = await BodyAsync(first);
            Assert.Equal(AppearanceBody("inter", "md", 0), defaults);
            Assert.Contains("\"fontFamily\":\"inter\"", defaults, StringComparison.Ordinal);

            using var saved = await client.SendAsync(Keyed(HttpMethod.Put, "/api/v1/settings/appearance", csrf, new { fontFamily = "arial", fontSize = "lg" }));
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            Assert.Equal("\"v1\"", saved.Headers.ETag?.Tag);
            var savedBody = await BodyAsync(saved);
            Assert.Equal(AppearanceBody("arial", "lg", 1), savedBody);

            using var read = await client.GetAsync("/api/v1/settings/appearance");
            Assert.Equal("\"v1\"", read.Headers.ETag?.Tag);
            Assert.Equal(savedBody, await BodyAsync(read));

            using var second = await client.SendAsync(Keyed(HttpMethod.Put, "/api/v1/settings/appearance", csrf, new { fontFamily = "system", fontSize = "sm" }, ifMatch: 1));
            Assert.Equal(HttpStatusCode.OK, second.StatusCode);
            Assert.Equal("\"v2\"", second.Headers.ETag?.Tag);
            Assert.Equal(AppearanceBody("system", "sm", 2), await BodyAsync(second));

            using var stale = await client.SendAsync(Keyed(HttpMethod.Put, "/api/v1/settings/appearance", csrf, new { fontFamily = "arial", fontSize = "lg" }, ifMatch: 1));
            Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
            Assert.Equal("PRECONDITION_FAILED", (await ApiTestHost.ProblemAsync(stale)).GetProperty("code").GetString());
            using var blind = await client.SendAsync(Keyed(HttpMethod.Put, "/api/v1/settings/appearance", csrf, new { fontFamily = "arial", fontSize = "lg" }));
            Assert.Equal((HttpStatusCode)428, blind.StatusCode);
            using var invalid = await client.SendAsync(Keyed(HttpMethod.Put, "/api/v1/settings/appearance", csrf, new { fontFamily = "comic-sans", fontSize = "lg" }, ifMatch: 2));
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            Assert.Equal("APPEARANCE_SETTINGS_INVALID", (await ApiTestHost.ProblemAsync(invalid)).GetProperty("code").GetString());
            using var notObject = await client.SendAsync(Keyed(HttpMethod.Put, "/api/v1/settings/appearance", csrf, new[] { 1 }, ifMatch: 2));
            Assert.Equal(HttpStatusCode.BadRequest, notObject.StatusCode);

            // The other tenant's row is untouched.
            Assert.Equal(5, await WithDbAsync(db => db.TenantSettings.AsNoTracking().Where(x => x.TenantId == other.TenantId && x.Key == "appearance").Select(x => x.Version).SingleAsync()));
        }
    }

    // The store the settings pages use (new with the move): the loser of two saves at once is told (false) and holds no row of its own any more.
    [PostgreSqlFact]
    public async Task TenantSettingStore_TheLoserOfTwoSavesIsToldAndKeepsNoRow()
    {
        await using var firstScope = fixture.Host!.Services.CreateAsyncScope();
        await using var secondScope = fixture.Host.Services.CreateAsyncScope();
        var first = firstScope.ServiceProvider.GetRequiredService<TenantSettingStore>();
        var second = secondScope.ServiceProvider.GetRequiredService<TenantSettingStore>();
        var key = $"store-{Guid.NewGuid():N}";

        // Two first saves: both find nothing and insert; the second hits the primary key.
        Assert.Null(await first.FindForWriteAsync(fixture.TenantId, key, CancellationToken.None));
        Assert.Null(await second.FindForWriteAsync(fixture.TenantId, key, CancellationToken.None));
        Assert.Equal(1, first.Put(null, fixture.TenantId, key, "{\"a\":1}").Version);
        Assert.Equal(1, second.Put(null, fixture.TenantId, key, "{\"a\":2}").Version);
        Assert.True(await first.TrySaveAsync(CancellationToken.None));
        Assert.False(await second.TrySaveAsync(CancellationToken.None));
        Assert.Empty(secondScope.ServiceProvider.GetRequiredService<AppDbContext>().ChangeTracker.Entries<TenantSetting>());

        // Two updates of one version: the second hits the version token.
        var a = await first.FindForWriteAsync(fixture.TenantId, key, CancellationToken.None);
        var b = await second.FindForWriteAsync(fixture.TenantId, key, CancellationToken.None);
        Assert.Equal(1, a!.Version);
        Assert.Equal(1, b!.Version);
        Assert.Equal(2, first.Put(a, fixture.TenantId, key, "{\"a\":3}").Version);
        second.Put(b, fixture.TenantId, key, "{\"a\":4}");
        Assert.True(await first.TrySaveAsync(CancellationToken.None));
        Assert.False(await second.TrySaveAsync(CancellationToken.None));

        var stored = await first.ReadAsync(fixture.TenantId, key, CancellationToken.None);
        Assert.Equal((2, "{\"a\": 3}"), (stored!.Version, stored.ValueJson)); // jsonb spells its own spacing
        Assert.Null(await first.ReadAsync(Guid.NewGuid(), key, CancellationToken.None));
    }

    // ---- Genel Bakış › integration matrix

    [PostgreSqlFact]
    public async Task IntegrationMatrix_ListsOnlyTheTenantsConnections()
    {
        var own = await OwnConnectionAsync("HEPSIBURADA");
        var other = await OtherTenantAsync("N11");
        var (client, _, signIn) = await fixture.SignInAsync(MembershipRole.Administrator, ownNetwork: true);
        var (operations, _, operationsSignIn) = await fixture.SignInAsync(MembershipRole.Operations, ownNetwork: true);
        using (client)
        using (signIn)
        using (operations)
        using (operationsSignIn)
        {
            using var response = await client.GetAsync("/api/v1/dashboard/integration-matrix");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var rows = (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().ToList();
            Assert.Contains(rows, row => row.GetProperty("connectionId").GetGuid() == own.Id);
            Assert.DoesNotContain(rows, row => row.GetProperty("connectionId").GetGuid() == other.Connection.Id);
            var ours = rows.Single(row => row.GetProperty("connectionId").GetGuid() == own.Id);
            Assert.Equal(["connectionId", "platformCode", "displayName", "externalStoreId", "status", "cells", "issue"], ours.EnumerateObject().Select(x => x.Name).ToArray());
            Assert.Equal("HEPSIBURADA", ours.GetProperty("platformCode").GetString());
            Assert.Equal(own.DisplayName, ours.GetProperty("displayName").GetString());
            Assert.Equal(own.ExternalStoreId, ours.GetProperty("externalStoreId").GetString());
            Assert.Equal("ACTIVE", ours.GetProperty("status").GetString());
            Assert.Equal(DashboardIntegrationMatrix.Kinds.Select(kind => kind.Key).Order(StringComparer.Ordinal).ToArray(), ours.GetProperty("cells").EnumerateObject().Select(x => x.Name).Order(StringComparer.Ordinal).ToArray());
            var cell = ours.GetProperty("cells").EnumerateObject().First().Value;
            Assert.Equal(["state", "lastSuccessAt", "lastProblemAt", "nextAttemptAt"], cell.EnumerateObject().Select(x => x.Name).ToArray());
            Assert.Equal(JsonValueKind.Null, ours.GetProperty("issue").ValueKind);

            using var readByOperations = await operations.GetAsync("/api/v1/dashboard/integration-matrix");
            Assert.Equal(HttpStatusCode.OK, readByOperations.StatusCode);
        }
    }

    // ---- Siparişler › Okunamayan Siparişler / İadeler › Okunamayan İadeler

    private static OrderQuarantineEntry OrderRow(Guid tenantId, Guid connectionId, string platform, string externalId, DateTimeOffset at) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        ConnectionId = connectionId,
        PlatformCode = platform,
        ExternalOrderId = externalId,
        ReasonCode = "ORDER_MAPPING_REFUSED",
        Status = OrderQuarantinePolicy.Waiting,
        AttemptCount = 1,
        FirstSeenAt = at,
        LastSeenAt = at
    };

    [PostgreSqlFact]
    public async Task OrderQuarantine_ListCountSeenAndRereadAnswerAsBefore()
    {
        var own = await OwnConnectionAsync("TRENDYOL");
        var other = await OtherTenantAsync();
        var now = DateTimeOffset.UtcNow;
        var waiting = OrderRow(fixture.TenantId, own.Id, "TRENDYOL", $"Q-{Guid.NewGuid():N}", now.AddMinutes(-3));
        var stored = OrderRow(fixture.TenantId, own.Id, "TRENDYOL", $"S-{Guid.NewGuid():N}", now.AddMinutes(-2));
        var foreign = OrderRow(other.TenantId, other.Connection.Id, "TRENDYOL", $"F-{Guid.NewGuid():N}", now.AddMinutes(-1));
        await WithDbAsync(async db =>
        {
            db.OrderQuarantine.AddRange(waiting, stored, foreign);
            db.Orders.Add(new Order
            {
                Id = Guid.CreateVersion7(),
                TenantId = fixture.TenantId,
                ConnectionId = own.Id,
                ExternalOrderId = stored.ExternalOrderId,
                OrderNumber = stored.ExternalOrderId,
                Currency = "TRY",
                OrderedAt = now.AddDays(-1),
                LastRemoteModifiedAt = now.AddDays(-1),
                CustomerSnapshotJson = "{}",
                ShipmentAddressSnapshotJson = "{}",
                InvoiceAddressSnapshotJson = "{}",
                DerivedStatus = "CREATED",
                CreatedAt = now,
                UpdatedAt = now
            }.Derived());
            await db.SaveChangesAsync();
        });
        var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Administrator, ownNetwork: true);
        var (operations, operationsCsrf, operationsSignIn) = await fixture.SignInAsync(MembershipRole.Operations, ownNetwork: true);
        using (client)
        using (signIn)
        using (operations)
        using (operationsSignIn)
        {
            using var count = await client.GetAsync("/api/v1/order-quarantine/count");
            Assert.Equal(HttpStatusCode.OK, count.StatusCode);
            var counts = await count.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(["openCount", "unseenCount"], counts.EnumerateObject().Select(x => x.Name).ToArray());

            using var list = await client.GetAsync("/api/v1/order-quarantine");
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
            var page = await list.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(["items", "openCount", "unseenCount"], page.EnumerateObject().Select(x => x.Name).ToArray());
            var items = page.GetProperty("items").EnumerateArray().ToList();
            Assert.DoesNotContain(items, item => item.GetProperty("id").GetGuid() == foreign.Id);
            Assert.Contains(items, item => item.GetProperty("id").GetGuid() == waiting.Id);
            Assert.Equal(counts.GetProperty("openCount").GetInt32(), page.GetProperty("openCount").GetInt32());
            var row = items.Single(item => item.GetProperty("id").GetGuid() == waiting.Id);
            Assert.Equal(["id", "connectionId", "platformCode", "storeName", "externalOrderId", "reasonCode", "reason", "status", "statusLabel", "attemptCount", "firstSeenAt", "lastSeenAt"],
                row.EnumerateObject().Select(x => x.Name).Take(12).ToArray());
            Assert.Equal(own.DisplayName, row.GetProperty("storeName").GetString());
            Assert.Equal(waiting.ExternalOrderId, row.GetProperty("externalOrderId").GetString());
            using var withResolved = await client.GetAsync("/api/v1/order-quarantine?includeResolved=true");
            Assert.Equal(HttpStatusCode.OK, withResolved.StatusCode);

            using var readByOperations = await operations.GetAsync("/api/v1/order-quarantine");
            Assert.Equal(HttpStatusCode.OK, readByOperations.StatusCode);
            using var countByOperations = await operations.GetAsync("/api/v1/order-quarantine/count");
            Assert.Equal(HttpStatusCode.OK, countByOperations.StatusCode);

            // "Görüldü": needs the key, marks only this tenant's open rows.
            using var keyless = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/order-quarantine/seen", csrf, new { ids = new[] { waiting.Id } }));
            Assert.Equal(HttpStatusCode.BadRequest, keyless.StatusCode);
            Assert.Equal("IDEMPOTENCY_KEY_REQUIRED", (await ApiTestHost.ProblemAsync(keyless)).GetProperty("code").GetString());
            using var empty = await client.SendAsync(Keyed(HttpMethod.Post, "/api/v1/order-quarantine/seen", csrf, new { ids = Array.Empty<Guid>() }));
            Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
            Assert.Equal("ORDER_QUARANTINE_SELECTION_INVALID", (await ApiTestHost.ProblemAsync(empty)).GetProperty("code").GetString());
            using var seen = await client.SendAsync(Keyed(HttpMethod.Post, "/api/v1/order-quarantine/seen", csrf, new { ids = new[] { waiting.Id, foreign.Id } }));
            Assert.Equal(HttpStatusCode.OK, seen.StatusCode);
            Assert.Equal("{\"marked\":1}", await seen.Content.ReadAsStringAsync());
            Assert.NotNull(await WithDbAsync(db => db.OrderQuarantine.AsNoTracking().Where(x => x.Id == waiting.Id).Select(x => x.SeenAt).SingleAsync()));
            Assert.Null(await WithDbAsync(db => db.OrderQuarantine.AsNoTracking().Where(x => x.Id == foreign.Id).Select(x => x.SeenAt).SingleAsync()));
            Assert.Equal(1, await WithDbAsync(db => db.AuditLogs.AsNoTracking().CountAsync(x => x.TenantId == fixture.TenantId && x.Action == OrderQuarantineActions.SeenAction && x.TargetId == waiting.Id.ToString("D"))));
            using var refusedSeen = await operations.SendAsync(Keyed(HttpMethod.Post, "/api/v1/order-quarantine/seen", operationsCsrf, new { ids = new[] { waiting.Id } }));
            Assert.Equal(HttpStatusCode.Forbidden, refusedSeen.StatusCode);

            // "Yeniden Oku": an order the panel already has resolves the row; an unknown row is 404; another tenant's row is 404.
            using var reread = await client.SendAsync(Keyed(HttpMethod.Post, $"/api/v1/order-quarantine/{stored.Id:D}/reread", csrf));
            Assert.Equal(HttpStatusCode.OK, reread.StatusCode);
            var rereadBody = await reread.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(["outcome", "message", "entry", "jobId"], rereadBody.EnumerateObject().Select(x => x.Name).ToArray());
            Assert.Equal(OrderQuarantinePolicy.Resolved, rereadBody.GetProperty("outcome").GetString());
            Assert.Equal($"{stored.ExternalOrderId} numaralı sipariş zaten panelde.", rereadBody.GetProperty("message").GetString());
            Assert.Equal(JsonValueKind.Null, rereadBody.GetProperty("jobId").ValueKind);
            using var missing = await client.SendAsync(Keyed(HttpMethod.Post, $"/api/v1/order-quarantine/{Guid.NewGuid():D}/reread", csrf));
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            Assert.Equal("ORDER_QUARANTINE_NOT_FOUND", (await ApiTestHost.ProblemAsync(missing)).GetProperty("code").GetString());
            using var foreignReread = await client.SendAsync(Keyed(HttpMethod.Post, $"/api/v1/order-quarantine/{foreign.Id:D}/reread", csrf));
            Assert.Equal(HttpStatusCode.NotFound, foreignReread.StatusCode);
            using var keylessReread = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, $"/api/v1/order-quarantine/{waiting.Id:D}/reread", csrf));
            Assert.Equal(HttpStatusCode.BadRequest, keylessReread.StatusCode);
        }
    }

    [PostgreSqlFact]
    public async Task ReturnQuarantine_ListCountAndSeenAnswerAsBefore()
    {
        var own = await OwnConnectionAsync("N11");
        var other = await OtherTenantAsync();
        var now = DateTimeOffset.UtcNow;
        ReturnQuarantineEntry Row(Guid tenantId, Guid connectionId, string claim, DateTimeOffset at) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = connectionId,
            PlatformCode = "N11",
            ExternalClaimId = claim,
            ReasonCode = "RETURN_MAPPING_REFUSED",
            Status = ReturnQuarantinePolicy.Waiting,
            AttemptCount = 2,
            FirstSeenAt = at,
            LastSeenAt = at
        };
        var waiting = Row(fixture.TenantId, own.Id, $"C-{Guid.NewGuid():N}", now.AddMinutes(-3));
        var foreign = Row(other.TenantId, other.Connection.Id, $"F-{Guid.NewGuid():N}", now.AddMinutes(-1));
        await WithDbAsync(async db =>
        {
            db.ReturnQuarantine.AddRange(waiting, foreign);
            await db.SaveChangesAsync();
        });
        var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Administrator, ownNetwork: true);
        var (operations, _, operationsSignIn) = await fixture.SignInAsync(MembershipRole.Operations, ownNetwork: true);
        using (client)
        using (signIn)
        using (operations)
        using (operationsSignIn)
        {
            using var count = await client.GetAsync("/api/v1/return-quarantine/count");
            Assert.Equal(HttpStatusCode.OK, count.StatusCode);
            Assert.Equal(["openCount", "unseenCount"], (await count.Content.ReadFromJsonAsync<JsonElement>()).EnumerateObject().Select(x => x.Name).ToArray());
            using var list = await client.GetAsync("/api/v1/return-quarantine");
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
            var page = await list.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(["items", "openCount", "unseenCount"], page.EnumerateObject().Select(x => x.Name).ToArray());
            var items = page.GetProperty("items").EnumerateArray().ToList();
            Assert.Contains(items, item => item.GetProperty("id").GetGuid() == waiting.Id);
            Assert.DoesNotContain(items, item => item.GetProperty("id").GetGuid() == foreign.Id);
            var row = items.Single(item => item.GetProperty("id").GetGuid() == waiting.Id);
            Assert.Equal(["id", "connectionId", "platformCode", "storeName", "externalClaimId", "reasonCode", "reason", "status", "statusLabel", "attemptCount", "firstSeenAt", "lastSeenAt"],
                row.EnumerateObject().Select(x => x.Name).Take(12).ToArray());
            Assert.Equal(own.DisplayName, row.GetProperty("storeName").GetString());
            using var withResolved = await client.GetAsync("/api/v1/return-quarantine?includeResolved=true");
            Assert.Equal(HttpStatusCode.OK, withResolved.StatusCode);
            using var readByOperations = await operations.GetAsync("/api/v1/return-quarantine");
            Assert.Equal(HttpStatusCode.OK, readByOperations.StatusCode);

            using var keyless = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/return-quarantine/seen", csrf, new { ids = new[] { waiting.Id } }));
            Assert.Equal(HttpStatusCode.BadRequest, keyless.StatusCode);
            using var seen = await client.SendAsync(Keyed(HttpMethod.Post, "/api/v1/return-quarantine/seen", csrf, new { ids = new[] { waiting.Id, foreign.Id } }));
            Assert.Equal(HttpStatusCode.OK, seen.StatusCode);
            Assert.Equal("{\"marked\":1}", await seen.Content.ReadAsStringAsync());
            Assert.Null(await WithDbAsync(db => db.ReturnQuarantine.AsNoTracking().Where(x => x.Id == foreign.Id).Select(x => x.SeenAt).SingleAsync()));
            using var empty = await client.SendAsync(Keyed(HttpMethod.Post, "/api/v1/return-quarantine/seen", csrf, new { ids = Array.Empty<Guid>() }));
            Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        }
    }

    // ---- İşlem Takibi › Görüldü Olarak İşaretle

    [PostgreSqlFact]
    public async Task JobAcknowledgements_MarkAndClearOnlyTheTenantsFailedJobs()
    {
        var own = await OwnConnectionAsync("HEPSIBURADA");
        var other = await OtherTenantAsync();
        var now = DateTimeOffset.UtcNow;
        IntegrationJob Failed(PlatformConnection connection) => new IntegrationJob
        {
            Id = Guid.CreateVersion7(),
            TenantId = connection.TenantId,
            ConnectionId = connection.Id,
            JobType = MarketplaceJobTypes.ProductUpdate,
            PayloadJson = "{}",
            PayloadVersion = 1,
            PayloadHash = "h",
            JobDedupKey = $"move:{Guid.NewGuid():N}",
            EffectIdempotencyKey = $"move:{Guid.NewGuid():N}",
            Status = JobStatus.Blocked,
            LastErrorCode = "PRODUCT_UPDATE_LISTING_STATE_MISSING",
            LastErrorSummary = "Ürün güncelleme kaydı eksik.",
            AvailableAt = now.AddHours(-2),
            CorrelationId = $"move-{Guid.NewGuid():N}",
            CreatedAt = now.AddHours(-3),
            CompletedAt = now.AddHours(-2),
            Version = 1
        }.Stamped();
        var mine = Failed(own);
        var foreign = Failed(other.Connection);
        await WithDbAsync(async db =>
        {
            db.IntegrationJobs.AddRange(mine, foreign);
            await db.SaveChangesAsync();
        });
        var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Administrator, ownNetwork: true);
        var (operations, operationsCsrf, operationsSignIn) = await fixture.SignInAsync(MembershipRole.Operations, ownNetwork: true);
        using (client)
        using (signIn)
        using (operations)
        using (operationsSignIn)
        {
            using var invalid = await client.SendAsync(Keyed(HttpMethod.Post, "/api/v1/jobs/acknowledgements", csrf, new { jobIds = Array.Empty<Guid>() }));
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            Assert.Equal("JOB_ACK_SELECTION_INVALID", (await ApiTestHost.ProblemAsync(invalid)).GetProperty("code").GetString());
            using var keyless = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/jobs/acknowledgements", csrf, new { jobIds = new[] { mine.Id } }));
            Assert.Equal(HttpStatusCode.BadRequest, keyless.StatusCode);
            using var refused = await operations.SendAsync(Keyed(HttpMethod.Post, "/api/v1/jobs/acknowledgements", operationsCsrf, new { jobIds = new[] { mine.Id } }));
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);

            using var marked = await client.SendAsync(Keyed(HttpMethod.Post, "/api/v1/jobs/acknowledgements", csrf, new { jobIds = new[] { mine.Id, foreign.Id } }));
            Assert.Equal(HttpStatusCode.OK, marked.StatusCode);
            Assert.Equal("{\"marked\":1,\"unchanged\":0,\"skipped\":1}", await marked.Content.ReadAsStringAsync());
            using var again = await client.SendAsync(Keyed(HttpMethod.Post, "/api/v1/jobs/acknowledgements", csrf, new { jobIds = new[] { mine.Id } }));
            Assert.Equal("{\"marked\":0,\"unchanged\":1,\"skipped\":0}", await again.Content.ReadAsStringAsync());
            Assert.Equal(0, await WithDbAsync(db => db.IntegrationJobAcknowledgements.AsNoTracking().CountAsync(x => x.JobId == foreign.Id)));

            using var cleared = await client.SendAsync(Keyed(HttpMethod.Post, "/api/v1/jobs/acknowledgements/clear", csrf, new { jobIds = new[] { mine.Id, foreign.Id } }));
            Assert.Equal(HttpStatusCode.OK, cleared.StatusCode);
            Assert.Equal("{\"cleared\":1}", await cleared.Content.ReadAsStringAsync());
            using var clearInvalid = await client.SendAsync(Keyed(HttpMethod.Post, "/api/v1/jobs/acknowledgements/clear", csrf, new { jobIds = (Guid[]?)null }));
            Assert.Equal(HttpStatusCode.BadRequest, clearInvalid.StatusCode);
            Assert.Equal("JOB_ACK_SELECTION_INVALID", (await ApiTestHost.ProblemAsync(clearInvalid)).GetProperty("code").GetString());
        }
    }

    // ---- Katalog › code lookups and product picture content

    private async Task<(Brand Brand, Product Card, ProductVariant Variant, string ModelCode)> SeedCardAsync(Guid tenantId)
    {
        var now = DateTimeOffset.UtcNow;
        var brand = new Brand { Id = Guid.CreateVersion7(), TenantId = tenantId, Name = $"Marka{Guid.NewGuid():N}"[..12], NormalizedName = $"MARKA{Guid.NewGuid():N}"[..12].ToUpperInvariant(), CreatedAt = now, UpdatedAt = now };
        var modelCode = $"MC{Guid.NewGuid():N}"[..12].ToUpperInvariant();
        var card = new Product { Id = Guid.CreateVersion7(), TenantId = tenantId, Title = "Kadın Siyah Etek", Description = "", BrandId = brand.Id, VatRate = 10m, VatInclusion = "INCLUDED", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        var sku = $"SKU-{Guid.NewGuid():N}"[..20].ToUpperInvariant();
        var variant = new ProductVariant
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ProductId = card.Id,
            Sku = sku,
            SkuNormalized = sku,
            Barcode = $"869{Random.Shared.NextInt64(1_000_000_000, 9_999_999_999)}",
            ModelCode = modelCode,
            OptionSignature = "Renk: Siyah",
            Status = ProductStatus.Active,
            CreatedAt = now,
            UpdatedAt = now
        };
        variant.BarcodeNormalized = variant.Barcode;
        await WithDbAsync(async db =>
        {
            db.Brands.Add(brand);
            db.Products.Add(card);
            db.ProductVariants.Add(variant);
            await db.SaveChangesAsync();
        });
        return (brand, card, variant, modelCode);
    }

    [PostgreSqlFact]
    public async Task CatalogCodeLookups_AnswerFromTheTenantsCardsOnly()
    {
        var own = await SeedCardAsync(fixture.TenantId);
        var other = await OtherTenantAsync();
        var foreign = await SeedCardAsync(other.TenantId);
        var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Administrator, ownNetwork: true);
        using (client)
        using (signIn)
        {
            using var taken = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/catalog/variant-codes/taken", csrf, new { codes = new[] { own.Variant.Sku, own.Variant.Barcode, foreign.Variant.Sku, "FREE-CODE-1" } }));
            Assert.Equal(HttpStatusCode.OK, taken.StatusCode);
            var body = await taken.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(["items"], body.EnumerateObject().Select(x => x.Name).ToArray());
            var items = body.GetProperty("items").EnumerateArray().ToList();
            Assert.Equal([own.Variant.Sku, own.Variant.Barcode!], items.Select(x => x.GetProperty("code").GetString()!).ToArray());
            Assert.Equal(["code", "field", "variantId", "productId", "productTitle"], items[0].EnumerateObject().Select(x => x.Name).ToArray());
            Assert.Equal(["sku", "barcode"], items.Select(x => x.GetProperty("field").GetString()!).ToArray());
            Assert.All(items, item => Assert.Equal(own.Variant.Id, item.GetProperty("variantId").GetGuid()));
            Assert.All(items, item => Assert.Equal("Kadın Siyah Etek", item.GetProperty("productTitle").GetString()));

            using var excluded = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/catalog/variant-codes/taken", csrf, new { codes = new[] { own.Variant.Sku }, excludeVariantIds = new[] { own.Variant.Id } }));
            Assert.Equal("{\"items\":[]}", await excluded.Content.ReadAsStringAsync());
            using var none = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/catalog/variant-codes/taken", csrf, new { codes = (string[]?)null }));
            Assert.Equal("{\"items\":[]}", await none.Content.ReadAsStringAsync());

            using var holder = await client.GetAsync($"/api/v1/catalog/model-codes/holder?code={own.ModelCode}&brandId={own.Brand.Id:D}");
            Assert.Equal(HttpStatusCode.OK, holder.StatusCode);
            var holderBody = await holder.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(["taken", "productId", "productTitle", "message"], holderBody.EnumerateObject().Select(x => x.Name).ToArray());
            Assert.True(holderBody.GetProperty("taken").GetBoolean());
            Assert.Equal(own.Card.Id, holderBody.GetProperty("productId").GetGuid());
            Assert.Equal(ModelCodeUniquenessPolicy.Message("Kadın Siyah Etek"), holderBody.GetProperty("message").GetString());
            using var free = await client.GetAsync($"/api/v1/catalog/model-codes/holder?code={foreign.ModelCode}&brandId={own.Brand.Id:D}");
            Assert.Equal("{\"taken\":false,\"productId\":null,\"productTitle\":null,\"message\":null}", await free.Content.ReadAsStringAsync());
            using var tooLong = await client.GetAsync($"/api/v1/catalog/model-codes/holder?code={new string('x', ModelCodeUniquenessPolicy.MaxCodeLength + 1)}");
            Assert.Equal(HttpStatusCode.UnprocessableEntity, tooLong.StatusCode);
            Assert.Equal("VALIDATION_FAILED", (await ApiTestHost.ProblemAsync(tooLong)).GetProperty("code").GetString());
        }
    }

    private static readonly byte[] PngBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4, 5, 6, 7, 8];

    private async Task<FileAsset> SeedFileAsync(Guid tenantId, string classification, string mimeType = "image/png", string name = "foto.png")
    {
        var path = await WithDbAsync(async db =>
        {
            await using var scope = fixture.Host!.Services.CreateAsyncScope();
            var storage = scope.ServiceProvider.GetRequiredService<IPrivateFileStorage>();
            await using var content = new MemoryStream(PngBytes);
            return await storage.SaveAsync(tenantId, $"{Guid.NewGuid():N}.png", mimeType, content, 1024, CancellationToken.None);
        });
        var asset = new FileAsset
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            Classification = classification,
            RelativePath = path,
            OriginalNameSafe = name,
            MimeType = mimeType,
            SizeBytes = PngBytes.Length,
            Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Guid.NewGuid().ToByteArray())),
            Status = "ACTIVE",
            CreatedAt = DateTimeOffset.UtcNow
        };
        await WithDbAsync(async db =>
        {
            db.FileAssets.Add(asset);
            await db.SaveChangesAsync();
        });
        return asset;
    }

    [PostgreSqlFact]
    public async Task ProductMediaContent_IsServedPrivatelyPerTenantAndPubliclyOnlyForLiveProducts()
    {
        var other = await OtherTenantAsync();
        var mine = await SeedFileAsync(fixture.TenantId, "PRODUCT_MEDIA");
        var foreign = await SeedFileAsync(other.TenantId, "PRODUCT_MEDIA");
        var wrongClass = await SeedFileAsync(fixture.TenantId, "RETURN_EVIDENCE");
        var card = await SeedCardAsync(fixture.TenantId);
        var live = await SeedFileAsync(fixture.TenantId, "PRODUCT_MEDIA");
        var draft = await SeedFileAsync(fixture.TenantId, "PRODUCT_MEDIA");
        var draftCard = await SeedCardAsync(fixture.TenantId);
        var connection = await OwnConnectionAsync("N11");
        await WithDbAsync(async db =>
        {
            db.ProductMedia.AddRange(
                new ProductMedia { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, ProductId = card.Card.Id, FileAssetId = live.Id, MediaRole = "GALLERY", SortOrder = 1, Status = "ACTIVE" },
                new ProductMedia { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, ProductId = draftCard.Card.Id, FileAssetId = draft.Id, MediaRole = "GALLERY", SortOrder = 1, Status = "ACTIVE" });
            db.ChannelListingProfiles.Add(new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, ConnectionId = connection.Id, ProductId = card.Card.Id, Enabled = true, DesiredStatus = "LIVE", ActualStatus = "LIVE" });
            await db.SaveChangesAsync();
        });
        var (client, _, signIn) = await fixture.SignInAsync(MembershipRole.Administrator, ownNetwork: true);
        using (client)
        using (signIn)
        using (var anonymous = fixture.Host!.CreateClient())
        {
            using var served = await client.GetAsync($"/api/v1/files/product-media/{mine.Id:D}/content");
            Assert.Equal(HttpStatusCode.OK, served.StatusCode);
            Assert.Equal("image/png", served.Content.Headers.ContentType?.MediaType);
            Assert.Equal(PngBytes, await served.Content.ReadAsByteArrayAsync());
            Assert.NotNull(served.Headers.ETag);
            Assert.Equal("foto.png", served.Content.Headers.ContentDisposition?.FileName ?? served.Content.Headers.ContentDisposition?.FileNameStar);
            Assert.Equal(served.Headers.CacheControl?.ToString(), (await client.GetAsync($"/api/v1/files/product-media/{mine.Id:D}/content")).Headers.CacheControl?.ToString());
            using var notModified = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/files/product-media/{mine.Id:D}/content");
            notModified.Headers.IfNoneMatch.Add(served.Headers.ETag!);
            using var notModifiedResponse = await client.SendAsync(notModified);
            Assert.Equal(HttpStatusCode.NotModified, notModifiedResponse.StatusCode);
            using var foreignResponse = await client.GetAsync($"/api/v1/files/product-media/{foreign.Id:D}/content");
            Assert.Equal(HttpStatusCode.NotFound, foreignResponse.StatusCode);
            using var wrongClassResponse = await client.GetAsync($"/api/v1/files/product-media/{wrongClass.Id:D}/content");
            Assert.Equal(HttpStatusCode.NotFound, wrongClassResponse.StatusCode);
            using var unknown = await client.GetAsync($"/api/v1/files/product-media/{Guid.NewGuid():D}/content");
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

            using var publicLive = await anonymous.GetAsync($"/api/v1/public/product-media/{live.Id:D}/content");
            Assert.Equal(HttpStatusCode.OK, publicLive.StatusCode);
            Assert.Equal("image/png", publicLive.Content.Headers.ContentType?.MediaType);
            Assert.Equal(PngBytes, await publicLive.Content.ReadAsByteArrayAsync());
            Assert.NotNull(publicLive.Headers.ETag);
            using var publicDraft = await anonymous.GetAsync($"/api/v1/public/product-media/{draft.Id:D}/content");
            Assert.Equal(HttpStatusCode.NotFound, publicDraft.StatusCode);
            using var publicUnlinked = await anonymous.GetAsync($"/api/v1/public/product-media/{mine.Id:D}/content");
            Assert.Equal(HttpStatusCode.NotFound, publicUnlinked.StatusCode);
        }
    }

    // ---- Marketplace lookups: shipment document, order finance, connection reads

    [PostgreSqlFact]
    public async Task ShipmentDocumentContent_IsServedForTheTenantsPackagesOnly()
    {
        var own = await OwnConnectionAsync("TRENDYOL");
        var other = await OtherTenantAsync();
        var now = DateTimeOffset.UtcNow;
        async Task<(Guid PackageId, Guid DocumentId)> SeedAsync(Guid tenantId, Guid connectionId)
        {
            var file = await SeedFileAsync(tenantId, "SHIPMENT_LABEL", "application/pdf", "etiket.zpl");
            var order = new Order
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                ConnectionId = connectionId,
                ExternalOrderId = $"O-{Guid.NewGuid():N}",
                OrderNumber = $"N-{Guid.NewGuid():N}",
                Currency = "TRY",
                OrderedAt = now.AddDays(-1),
                LastRemoteModifiedAt = now.AddDays(-1),
                CustomerSnapshotJson = "{}",
                ShipmentAddressSnapshotJson = "{}",
                InvoiceAddressSnapshotJson = "{}",
                DerivedStatus = "CREATED",
                CreatedAt = now,
                UpdatedAt = now
            }.Derived();
            var package = new ShipmentPackage { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, OrderId = order.Id, ExternalPackageId = $"P-{Guid.NewGuid():N}", RawStatus = "Created", StatusOccurredAt = now, CreatedAt = now, UpdatedAt = now };
            var document = new ShipmentDocument { Id = Guid.CreateVersion7(), TenantId = tenantId, ConnectionId = connectionId, PackageId = package.Id, FileAssetId = file.Id, DocumentKind = "LABEL", Format = "ZPL", Source = "TEST", Checksum = "c", CreatedAt = now };
            await WithDbAsync(async db =>
            {
                db.Orders.Add(order);
                db.ShipmentPackages.Add(package);
                db.ShipmentDocuments.Add(document);
                await db.SaveChangesAsync();
            });
            return (package.Id, document.Id);
        }
        var mine = await SeedAsync(fixture.TenantId, own.Id);
        var foreign = await SeedAsync(other.TenantId, other.Connection.Id);
        var (operations, _, operationsSignIn) = await fixture.SignInAsync(MembershipRole.Operations, ownNetwork: true);
        var (readOnly, _, readOnlySignIn) = await fixture.SignInAsync(MembershipRole.ReadOnly, ownNetwork: true);
        using (operations)
        using (operationsSignIn)
        using (readOnly)
        using (readOnlySignIn)
        {
            using var served = await operations.GetAsync($"/api/v1/shipments/{mine.PackageId:D}/documents/{mine.DocumentId:D}/content");
            Assert.Equal(HttpStatusCode.OK, served.StatusCode);
            Assert.Equal("application/pdf", served.Content.Headers.ContentType?.MediaType);
            Assert.Equal(PngBytes, await served.Content.ReadAsByteArrayAsync());
            Assert.Equal("etiket.zpl", served.Content.Headers.ContentDisposition?.FileName);
            Assert.Contains("bytes", served.Headers.AcceptRanges);
            using var foreignResponse = await operations.GetAsync($"/api/v1/shipments/{foreign.PackageId:D}/documents/{foreign.DocumentId:D}/content");
            Assert.Equal(HttpStatusCode.NotFound, foreignResponse.StatusCode);
            Assert.Equal("SHIPMENT_DOCUMENT_NOT_FOUND", (await ApiTestHost.ProblemAsync(foreignResponse)).GetProperty("code").GetString());
            using var mismatched = await operations.GetAsync($"/api/v1/shipments/{Guid.NewGuid():D}/documents/{mine.DocumentId:D}/content");
            Assert.Equal(HttpStatusCode.NotFound, mismatched.StatusCode);
            using var refused = await readOnly.GetAsync($"/api/v1/shipments/{mine.PackageId:D}/documents/{mine.DocumentId:D}/content");
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        }
    }

    [PostgreSqlFact]
    public async Task ConnectionAndOrderLookups_AnswerTheSameRefusalsWithoutCallingTheMarketplace()
    {
        await fixture.AsHostAsync();
        var trendyol = await OwnConnectionAsync("TRENDYOL");
        var n11Inactive = await OwnConnectionAsync("N11", "PASSIVE");
        var other = await OtherTenantAsync("N11");
        var otherHepsiburada = await OtherTenantAsync("HEPSIBURADA");
        var now = DateTimeOffset.UtcNow;
        var order = new Order
        {
            Id = Guid.CreateVersion7(),
            TenantId = fixture.TenantId,
            ConnectionId = trendyol.Id,
            ExternalOrderId = $"O-{Guid.NewGuid():N}",
            OrderNumber = $"N-{Guid.NewGuid():N}",
            Currency = "TRY",
            OrderedAt = now.AddDays(-1),
            LastRemoteModifiedAt = now.AddDays(-1),
            CustomerSnapshotJson = "{}",
            ShipmentAddressSnapshotJson = "{}",
            InvoiceAddressSnapshotJson = "{}",
            DerivedStatus = "CREATED",
            CreatedAt = now,
            UpdatedAt = now
        }.Derived();
        await WithDbAsync(async db =>
        {
            db.Orders.Add(order);
            await db.SaveChangesAsync();
        });
        var (admin, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Administrator, ownNetwork: true);
        var (operations, operationsCsrf, operationsSignIn) = await fixture.SignInAsync(MembershipRole.Operations, ownNetwork: true);
        using (admin)
        using (signIn)
        using (operations)
        using (operationsSignIn)
        {
            async Task Expect(HttpResponseMessage response, HttpStatusCode status, string code)
            {
                using (response)
                {
                    Assert.Equal(status, response.StatusCode);
                    Assert.Equal(code, (await ApiTestHost.ProblemAsync(response)).GetProperty("code").GetString());
                }
            }

            await Expect(await operations.GetAsync($"/api/v1/orders/{Guid.NewGuid():D}/finance"), HttpStatusCode.NotFound, "RESOURCE_NOT_FOUND");
            await Expect(await operations.GetAsync($"/api/v1/orders/{order.Id:D}/finance"), HttpStatusCode.UnprocessableEntity, "ORDER_FINANCE_UNSUPPORTED");

            await Expect(await operations.GetAsync($"/api/v1/connections/{Guid.NewGuid():D}/n11-shipment-templates"), HttpStatusCode.NotFound, "RESOURCE_NOT_FOUND");
            await Expect(await operations.GetAsync($"/api/v1/connections/{trendyol.Id:D}/n11-shipment-templates"), HttpStatusCode.NotFound, "RESOURCE_NOT_FOUND");
            await Expect(await operations.GetAsync($"/api/v1/connections/{other.Connection.Id:D}/n11-shipment-templates"), HttpStatusCode.NotFound, "RESOURCE_NOT_FOUND");
            await Expect(await operations.GetAsync($"/api/v1/connections/{n11Inactive.Id:D}/n11-shipment-templates"), HttpStatusCode.Conflict, "N11_CONNECTION_INACTIVE");

            await Expect(await admin.SendAsync(ApiTestHost.Json(HttpMethod.Post, $"/api/v1/connections/{Guid.NewGuid():D}/pttavm-rest-probe", csrf)), HttpStatusCode.NotFound, "RESOURCE_NOT_FOUND");
            await Expect(await admin.SendAsync(ApiTestHost.Json(HttpMethod.Post, $"/api/v1/connections/{trendyol.Id:D}/pttavm-rest-probe", csrf)), HttpStatusCode.NotFound, "RESOURCE_NOT_FOUND");
            await Expect(await operations.SendAsync(ApiTestHost.Json(HttpMethod.Post, $"/api/v1/connections/{trendyol.Id:D}/pttavm-rest-probe", operationsCsrf)), HttpStatusCode.Forbidden, "PERMISSION_DENIED");
            foreach (var method in new[] { HttpMethod.Post, HttpMethod.Delete })
            {
                await Expect(await admin.SendAsync(ApiTestHost.Json(method, $"/api/v1/connections/{Guid.NewGuid():D}/hepsiburada-listing-page-probe", csrf)), HttpStatusCode.NotFound, "RESOURCE_NOT_FOUND");
                await Expect(await admin.SendAsync(ApiTestHost.Json(method, $"/api/v1/connections/{trendyol.Id:D}/hepsiburada-listing-page-probe", csrf)), HttpStatusCode.NotFound, "RESOURCE_NOT_FOUND");
                // Another workspace's Hepsiburada store: neither tried nor reset, and answered as if it did not exist.
                await Expect(await admin.SendAsync(ApiTestHost.Json(method, $"/api/v1/connections/{otherHepsiburada.Connection.Id:D}/hepsiburada-listing-page-probe", csrf)), HttpStatusCode.NotFound, "RESOURCE_NOT_FOUND");
                await Expect(await operations.SendAsync(ApiTestHost.Json(method, $"/api/v1/connections/{trendyol.Id:D}/hepsiburada-listing-page-probe", operationsCsrf)), HttpStatusCode.Forbidden, "PERMISSION_DENIED");
            }
        }
    }

    // ---- Soru ve Cevap › sync

    [PostgreSqlFact]
    public async Task QuestionSync_QueuesOnlyTheTenantsQuestionStores()
    {
        var own = await OwnConnectionAsync("TRENDYOL");
        var shopify = await OwnConnectionAsync("SHOPIFY");
        var n11 = await OwnConnectionAsync("N11");
        var inactive = await OwnConnectionAsync("TRENDYOL", "PASSIVE");
        var other = await OtherTenantAsync();
        Task<List<Guid>> QueuedAsync() => WithDbAsync(db => db.IntegrationJobs.AsNoTracking().Where(job => job.JobType == MarketplaceJobTypes.QuestionSync || job.JobType == MarketplaceJobTypes.ForPlatform("N11", MarketplaceJobTypes.QuestionSync)).Where(job => job.ConnectionId != null).Select(job => job.ConnectionId!.Value).Distinct().ToListAsync());
        var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Operations, ownNetwork: true);
        using (client)
        using (signIn)
        {
            using var keyless = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/questions/sync", csrf, new { platformCode = "TRENDYOL" }));
            Assert.Equal(HttpStatusCode.BadRequest, keyless.StatusCode);
            Assert.Equal("IDEMPOTENCY_KEY_REQUIRED", (await ApiTestHost.ProblemAsync(keyless)).GetProperty("code").GetString());
            using var badPlatform = await client.SendAsync(Keyed(HttpMethod.Post, "/api/v1/questions/sync", csrf, new { platformCode = "SHOPIFY" }));
            Assert.Equal(HttpStatusCode.BadRequest, badPlatform.StatusCode);
            Assert.Equal("QUESTION_SYNC_PLATFORM_INVALID", (await ApiTestHost.ProblemAsync(badPlatform)).GetProperty("code").GetString());

            using var queued = await client.SendAsync(Keyed(HttpMethod.Post, "/api/v1/questions/sync", csrf, new { platformCode = "TRENDYOL" }));
            Assert.Equal(HttpStatusCode.Accepted, queued.StatusCode);
            var body = await queued.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(["jobs", "queuedConnections", "skippedConnections"], body.EnumerateObject().Select(x => x.Name).ToArray());
            Assert.True(body.GetProperty("queuedConnections").GetInt32() >= 1);
            Assert.Equal(body.GetProperty("jobs").GetArrayLength(), body.GetProperty("queuedConnections").GetInt32());
            // A store the lookup should have left out would be refused by the queue and counted as skipped.
            Assert.Equal(0, body.GetProperty("skippedConnections").GetInt32());
            var named = await QueuedAsync();
            Assert.Contains(own.Id, named);
            Assert.DoesNotContain(n11.Id, named);

            // Without a platform every active question store of the tenant is asked, and nothing else.
            using var all = await client.SendAsync(Keyed(HttpMethod.Post, "/api/v1/questions/sync", csrf, new { }));
            Assert.Equal(HttpStatusCode.Accepted, all.StatusCode);
            Assert.Equal(0, (await all.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("skippedConnections").GetInt32());
            var everyStore = await QueuedAsync();
            Assert.Contains(own.Id, everyStore);
            Assert.Contains(n11.Id, everyStore);
            Assert.DoesNotContain(shopify.Id, everyStore);
            Assert.DoesNotContain(inactive.Id, everyStore);
            Assert.DoesNotContain(other.Connection.Id, everyStore);
        }
    }

    // ---- İadeler › evidence upload

    [PostgreSqlFact]
    public async Task ReturnEvidenceUpload_StoresOnceAndAnswersEveryRefusalAsBefore()
    {
        var pdf = "%PDF-1.4\n"u8.ToArray().Concat(Guid.NewGuid().ToByteArray()).ToArray();
        var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Administrator, ownNetwork: true);
        using (client)
        using (signIn)
        {
            HttpRequestMessage Upload(byte[]? content, string fileName = "kanit.pdf", bool key = true)
            {
                var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/files/return-evidence") { Headers = { { "X-CSRF-TOKEN", csrf } } };
                if (key) request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
                if (content is not null)
                {
                    var form = new MultipartFormDataContent();
                    form.Add(new ByteArrayContent(content), "file", fileName);
                    request.Content = form;
                }
                else request.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
                return request;
            }

            async Task Expect(HttpRequestMessage request, HttpStatusCode status, string code)
            {
                using var response = await client.SendAsync(request);
                Assert.Equal(status, response.StatusCode);
                Assert.Equal(code, (await ApiTestHost.ProblemAsync(response)).GetProperty("code").GetString());
            }

            await Expect(Upload(pdf, key: false), HttpStatusCode.BadRequest, "IDEMPOTENCY_KEY_REQUIRED");
            await Expect(Upload(null), HttpStatusCode.BadRequest, "EVIDENCE_FORM_REQUIRED");
            await Expect(Upload([]), HttpStatusCode.BadRequest, "EVIDENCE_FILE_REQUIRED");
            await Expect(Upload("not a pdf, jpeg or png"u8.ToArray()), HttpStatusCode.UnsupportedMediaType, "EVIDENCE_TYPE_UNSUPPORTED");
            await Expect(Upload(new byte[10 * 1024 * 1024 + 1]), HttpStatusCode.RequestEntityTooLarge, "UPLOAD_TOO_LARGE"); // the request-size guard answers before the endpoint

            using var created = await client.SendAsync(Upload(pdf));
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var body = await created.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(["id", "mimeType", "sizeBytes", "sha256"], body.EnumerateObject().Select(x => x.Name).ToArray());
            var id = body.GetProperty("id").GetGuid();
            Assert.Equal($"/api/v1/files/return-evidence/{id:D}", created.Headers.Location?.ToString());
            Assert.Equal("application/pdf", body.GetProperty("mimeType").GetString());
            Assert.Equal(pdf.Length, body.GetProperty("sizeBytes").GetInt64());
            Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(pdf)), body.GetProperty("sha256").GetString());
            var asset = await WithDbAsync(db => db.FileAssets.AsNoTracking().SingleAsync(x => x.Id == id));
            Assert.Equal((fixture.TenantId, "RETURN_EVIDENCE", "ACTIVE", "kanit.pdf", "application/pdf"), (asset.TenantId, asset.Classification, asset.Status, asset.OriginalNameSafe, asset.MimeType));
            var root = fixture.Host!.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()["Storage:Root"]!;
            Assert.Equal(pdf, await File.ReadAllBytesAsync(Path.Combine(root, asset.RelativePath)));

            // The same bytes again are the same record, not a second file.
            using var again = await client.SendAsync(Upload(pdf, "baska-ad.pdf"));
            Assert.Equal(HttpStatusCode.Created, again.StatusCode);
            Assert.Equal(id, (await again.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid());
            Assert.Equal(1, await WithDbAsync(db => db.FileAssets.AsNoTracking().CountAsync(x => x.TenantId == fixture.TenantId && x.Classification == "RETURN_EVIDENCE" && x.Sha256 == asset.Sha256)));
        }
    }

    // ---- The administrative migrate command resolves the context itself

    [PostgreSqlFact]
    public async Task DatabaseMigrator_MigratesThroughAServiceProvider()
    {
        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var before = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.GetAppliedMigrationsAsync();
        await DatabaseMigrator.MigrateAsync(scope.ServiceProvider, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);
        var after = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.GetAppliedMigrationsAsync();
        Assert.Equal(before, after);
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.GetPendingMigrationsAsync());
    }

    // ---- The API's hourly sweeps (their hosted services are switched off in the test host; these are the steps they run)

    [PostgreSqlFact]
    public async Task ApiIdempotencySweep_RemovesOldUnknownRecordsAndKeepsYoungOnes()
    {
        var now = DateTimeOffset.UtcNow;
        ApiIdempotencyRecord Record(string state, int ageDays) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = fixture.TenantId,
            RouteTemplate = "/api/v1/test",
            IdempotencyKey = Guid.NewGuid().ToString("N"),
            RequestHash = "hash",
            State = state,
            CreatedAt = now.AddDays(-ageDays),
            ExpiresAt = now.AddMinutes(-1)
        };
        var oldUnknown = Record("UNKNOWN", 40);
        var youngUnknown = Record("UNKNOWN", 10);
        await WithDbAsync(async db =>
        {
            db.ApiIdempotencyRecords.AddRange(oldUnknown, youngUnknown);
            await db.SaveChangesAsync();
        });

        await using var scope = fixture.Host!.Services.CreateAsyncScope();
        var (deleted, markedUnknown) = await scope.ServiceProvider.GetRequiredService<ApiIdempotencySweep>().RunAsync(now, CancellationToken.None);

        Assert.True(deleted >= 1);
        Assert.True(markedUnknown >= 1);
        var rows = await WithDbAsync(db => db.ApiIdempotencyRecords.AsNoTracking().Where(x => x.TenantId == fixture.TenantId && (x.Id == oldUnknown.Id || x.Id == youngUnknown.Id)).ToListAsync());
        Assert.Equal([youngUnknown.Id], rows.Select(x => x.Id).ToArray());
    }

    [PostgreSqlFact]
    public async Task LeftoverSweep_RemovesAnUnreferencedOldUploadAndFinishesAReferencedOne()
    {
        var root = fixture.Host!.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()["Storage:Root"]!;
        var directory = Path.Combine(root, fixture.TenantId.ToString("N"));
        Directory.CreateDirectory(directory);
        var now = DateTimeOffset.UtcNow;
        var lost = Path.Combine(directory, $"{Guid.NewGuid():N}.pdf");
        var saved = Path.Combine(directory, $"{Guid.NewGuid():N}.pdf");
        var fresh = Path.Combine(directory, $"{Guid.NewGuid():N}.pdf");
        foreach (var file in new[] { lost, saved, fresh }) await File.WriteAllBytesAsync(file + ".staged", [1]);
        File.SetLastWriteTimeUtc(lost + ".staged", now.UtcDateTime - TimeSpan.FromDays(2));
        File.SetLastWriteTimeUtc(saved + ".staged", now.UtcDateTime - TimeSpan.FromDays(2));
        await WithDbAsync(async db =>
        {
            db.FileAssets.Add(new FileAsset
            {
                Id = Guid.CreateVersion7(),
                TenantId = fixture.TenantId,
                Classification = "RETURN_EVIDENCE",
                RelativePath = $"{fixture.TenantId:N}/{Path.GetFileName(saved)}",
                MimeType = "application/pdf",
                SizeBytes = 1,
                Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Guid.NewGuid().ToByteArray())),
                Status = "ACTIVE",
                CreatedAt = now
            });
            await db.SaveChangesAsync();
        });

        await using var scope = fixture.Host.Services.CreateAsyncScope();
        var sweep = scope.ServiceProvider.GetRequiredService<LeftoverSweep>();
        var removed = await sweep.SweepStagedAsync(now, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);

        Assert.True(removed >= 1);
        Assert.False(File.Exists(lost + ".staged"));
        Assert.True(File.Exists(fresh + ".staged"));
        Assert.True(File.Exists(saved));
        Assert.False(File.Exists(saved + ".staged"));

        // The other steps run on the request-free scope too and answer how many rows they handled.
        Assert.True(await sweep.MarkOrphanFilesAsync(now, CancellationToken.None) >= 0);
        Assert.True(await sweep.PurgeFilesAsync(now, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None) >= 0);
        Assert.True(await sweep.RemoveReplacedKeysAsync(CancellationToken.None) >= 0);
        Assert.True(await sweep.RemoveDeletedConnectionsAsync(CancellationToken.None) >= 0);
        Assert.True(await sweep.RemoveArchiveOrphansAsync(now, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None) >= 0);
    }

    // ---- Health checks: what the three checks read

    [PostgreSqlFact]
    public async Task HealthChecks_ReadTheDatabaseAsBefore()
    {
        var health = fixture.Host!.Services.GetRequiredService<HealthCheckService>();
        var ready = await health.CheckHealthAsync(check => check.Tags.Contains("ready"));
        Assert.Equal(HealthStatus.Healthy, ready.Entries["postgres"].Status);
        Assert.Contains("job-queue", ready.Entries.Keys);

        var own = await OwnConnectionAsync("HEPSIBURADA");
        var now = DateTimeOffset.UtcNow;
        var stale = new IntegrationJob
        {
            Id = Guid.CreateVersion7(),
            TenantId = fixture.TenantId,
            ConnectionId = own.Id,
            JobType = MarketplaceJobTypes.ProductUpdate,
            PayloadJson = "{}",
            PayloadVersion = 1,
            PayloadHash = "h",
            JobDedupKey = $"move:{Guid.NewGuid():N}",
            EffectIdempotencyKey = $"move:{Guid.NewGuid():N}",
            Status = JobStatus.Leased,
            // A real leased row has counted its attempt. Another test's lease reaper on this database would collect it; the
            // measurement below holds its row lock, which the reaper skips (FOR UPDATE SKIP LOCKED) and the count reads through.
            AttemptCount = 1,
            LeaseTokenHash = "lease",
            LeaseExpiresAt = now.AddMinutes(-30),
            AvailableAt = now.AddMinutes(-40),
            CorrelationId = $"move-{Guid.NewGuid():N}",
            CreatedAt = now.AddMinutes(-41),
            Version = 1
        }.Stamped();
        await WithDbAsync(async db =>
        {
            db.IntegrationJobs.Add(stale);
            await db.SaveChangesAsync();
        });
        try
        {
            await using var holdScope = fixture.Host!.Services.CreateAsyncScope();
            var hold = holdScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await using (await hold.Database.BeginTransactionAsync())
            {
                await hold.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM integration.jobs WHERE \"Id\" = {stale.Id} FOR UPDATE");
                var queues = (await health.CheckHealthAsync(check => check.Tags.Contains("queues"))).Entries["job-queue"];
                Assert.Equal(HealthStatus.Degraded, queues.Status);
                var expectedStale = await WithDbAsync(db => db.IntegrationJobs.AsNoTracking().CountAsync(job => job.Status == JobStatus.Leased && job.LeaseExpiresAt < DateTimeOffset.UtcNow.AddMinutes(-5)));
                Assert.Equal(expectedStale, queues.Data["staleLeases"]);
                Assert.True(expectedStale >= 1);
                Assert.Contains("oldestRunnableWaitSeconds", queues.Data.Keys);
            }
        }
        finally
        {
            await WithDbAsync(db => db.IntegrationJobs.Where(job => job.Id == stale.Id).ExecuteDeleteAsync());
        }

        var orderReads = (await health.CheckHealthAsync(check => check.Tags.Contains("order-reads"))).Entries["order-reads"];
        var stalled = await WithDbAsync(db => OrderReadStalls.FindAsync(db, null, DateTimeOffset.UtcNow, CancellationToken.None));
        Assert.Equal(stalled.Count, orderReads.Data["stalledOrderReads"]);
        Assert.Equal(stalled.Count > 0 ? HealthStatus.Degraded : HealthStatus.Healthy, orderReads.Status);
    }
}
