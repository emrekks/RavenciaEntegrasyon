using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Typing a store's keys is the whole job (owner, 31 Dec 2026): the save tests them and opens the store (ConnectionOpeningService), its writes come
// on with it (NewStoreWrites), and its first automatic price and stock send waits for its first reads and its owner's look (FirstSendService).
// Through the real API pipeline on PostgreSQL against a scripted marketplace. Invented keys only.
[Collection("postgres-integration")]
public sealed class ConnectionOpeningPostgreSqlTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    private const string Key = "acilis-anahtar-1";
    private const string Secret = "acilis-sifre-1";
    private static readonly string[] Automatic = [MarketplaceExternalWritePolicies.Price, MarketplaceExternalWritePolicies.Stock];

    // The marketplace's answer to the connection test: null passes.
    private sealed class Answer { public AdapterError? Error; }

    private static readonly AdapterError Refused = new(AdapterErrorClass.Authentication, "N11_CREDENTIALS_REJECTED", "N11 bilgileri kabul etmedi.", null, null, null);
    private static readonly AdapterError Down = new(AdapterErrorClass.TransientNetwork, "N11_TIMEOUT", "N11 yanıt vermedi.", null, null, null);

    private WebApplicationFactory<SessionAuthMiddleware> Host(Answer answer) => fixture.Host!.WithWebHostBuilder(builder =>
    {
        builder.UseSetting("FeatureFlags:ExternalWrites", "true");
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IConnectionPort>();
            services.AddScoped<IConnectionPort>(provider => new ScriptedMarketplace(answer, provider.GetRequiredService<AppDbContext>()));
        });
    });

    private static AppDbContext NewContext() => TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")).Options);

    private sealed class Panel(HttpClient client, string csrf) : IDisposable
    {
        public async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(HttpMethod method, string path, object? body = null, long? version = null)
        {
            var request = method == HttpMethod.Get ? new HttpRequestMessage(method, $"/api/v1{path}") : ApiTestHost.Json(method, $"/api/v1{path}", csrf, body ?? new { });
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            if (version is { } v) request.Headers.TryAddWithoutValidation("If-Match", $"\"v{v}\"");
            using var response = await client.SendAsync(request);
            return (response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>());
        }

        public void Dispose() => client.Dispose();
    }

    private async Task<Panel> SignInAsync(WebApplicationFactory<SessionAuthMiddleware> host)
    {
        var client = host.CreateClient();
        var csrf = await fixture.Host!.CsrfAsync(client);
        using var signIn = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/login", csrf, new { email = fixture.Email(MembershipRole.Administrator), password = ApiEndToEndFixture.Password }));
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
        return new(client, csrf);
    }

    private static object NewStore(string storeId) => new { displayName = "Açılış testi", environment = "PRODUCTION", externalStoreId = storeId, apiVersion = "V1", platformCode = "N11", n11AppKey = Key, n11AppSecret = Secret };

    private async Task<Guid> ConnectAsync(Panel panel)
    {
        var (status, body) = await panel.SendAsync(HttpMethod.Post, "/connections", NewStore(NewStoreId()));
        Assert.Equal(HttpStatusCode.Created, status);
        Assert.Equal("ACTIVE", body.GetProperty("status").GetString());
        return body.GetProperty("id").GetGuid();
    }

    private static string NewStoreId() => $"ac{Guid.NewGuid():N}"[..14];

    private async Task AdvanceAsync(WebApplicationFactory<SessionAuthMiddleware> host, Guid connectionId)
    {
        await using var scope = host.Services.GetRequiredService<IServiceScopeFactory>().CreateTenantScope(fixture.TenantId);
        await scope.ServiceProvider.GetRequiredService<ConnectionOpeningService>().AdvanceAsync(fixture.TenantId, connectionId, CancellationToken.None);
    }

    private static async Task<bool> DueAsync(Guid connectionId)
    {
        await using var db = NewContext();
        return (await ConnectionOpeningService.DueAsync(db, CancellationToken.None)).Any(store => store.ConnectionId == connectionId);
    }

    private static async Task<PlatformConnection> StoreAsync(Guid id)
    {
        await using var db = NewContext();
        return await db.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == id);
    }

    private static async Task<Dictionary<string, bool>> SwitchesAsync(Guid id)
    {
        await using var db = NewContext();
        return await db.ConnectionSyncPolicies.AsNoTracking().Where(x => x.ConnectionId == id && x.ResourceType.EndsWith("_WRITE")).ToDictionaryAsync(x => x.ResourceType, x => x.Enabled);
    }

    private static async Task ExecuteAsync(FormattableString sql)
    {
        await using var db = NewContext();
        await db.Database.ExecuteSqlInterpolatedAsync(sql);
    }

    private static Task EndOrdersAsync(Guid id) =>
        ExecuteAsync($"UPDATE integration.jobs SET \"Status\" = 'SUCCEEDED', \"CompletedAt\" = now() WHERE \"ConnectionId\" = {id} AND \"JobDedupKey\" LIKE 'activation-bootstrap:%:orders'");

    private async Task ReadProductsAsync(Guid id, JobStatus status = JobStatus.Succeeded, string payload = "{\"full\":true,\"productLookup\":null}")
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = NewContext();
        var job = IntegrationJobFactory.New(new IntegrationJobRequest(fixture.TenantId, id, MarketplaceJobTypes.ForPlatform("N11", MarketplaceJobTypes.ProductSync), payload, $"open:{Guid.NewGuid():N}", "opening-test", now));
        (job.Status, job.StartedAt, job.CompletedAt) = (status, now.AddMinutes(-1), status == JobStatus.Succeeded ? now.AddMinutes(1) : null);
        db.IntegrationJobs.Add(job);
        await db.SaveChangesAsync();
    }

    // Three products linked to the store: one at another price and stock there, one the same, one that is sold out in the panel only.
    private async Task SeedProductsAsync(Guid connectionId)
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = NewContext();
        foreach (var (name, panel, there, priceThere) in new[] { ("Kazak", 3m, 5m, 450m), ("Bluz", 4m, 4m, 500m), ("Etek", 0m, 2m, 500m) })
        {
            var code = $"8{Random.Shared.NextInt64(100_000_000_000, 999_999_999_999)}";
            var product = new Product { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, Title = name, Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
            var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, ProductId = product.Id, Sku = code, SkuNormalized = code, Barcode = code, BarcodeNormalized = code, ModelCode = code, OptionSignature = "Beden=S", CreatedAt = now, UpdatedAt = now, Version = 1 };
            db.Products.Add(product);
            db.ProductVariants.Add(variant);
            db.InventoryItems.Add(new InventoryItem { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, VariantId = variant.Id, LocationCode = "MAIN", OnHand = panel, Available = panel, ProjectionVersion = 1, ObservedRemoteQuantity = there, ObservedRemoteAt = now });
            db.ChannelOffers.Add(new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, ConnectionId = connectionId, VariantId = variant.Id, ListPrice = 600m, SalePrice = 500m, Currency = "TRY", VatRate = 10m, VatInclusion = "INCLUDED", RoundingMode = "HALF_UP", Status = "ACTIVE", LastSentSalePrice = priceThere });
            db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, ConnectionId = connectionId, VariantId = variant.Id, ExternalId = code, ExternalBarcode = code, ExternalSku = code, Version = 1 });
        }
        await db.SaveChangesAsync();
    }

    private async Task CleanupAsync()
    {
        await using var db = NewContext();
        var tenant = fixture.TenantId;
        await db.FullStockReconcileLines.Where(x => x.TenantId == tenant).ExecuteDeleteAsync();
        await db.FullStockReconcileRuns.Where(x => x.TenantId == tenant).ExecuteDeleteAsync();
        await db.FullStockReconcileSchedules.Where(x => x.TenantId == tenant).ExecuteDeleteAsync();
        await db.JobAttempts.Where(x => x.TenantId == tenant).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(x => x.TenantId == tenant).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(x => x.TenantId == tenant).ExecuteDeleteAsync();
        await db.PanelNotifications.Where(x => x.TenantId == tenant).ExecuteDeleteAsync();
        await db.OperationalIssues.Where(x => x.TenantId == tenant).ExecuteDeleteAsync();
        await db.ChannelPriceHistory.Where(x => x.TenantId == tenant).ExecuteDeleteAsync();
        await db.ChannelOffers.Where(x => x.TenantId == tenant).ExecuteDeleteAsync();
        await db.MarketplaceVariantLinks.Where(x => x.TenantId == tenant).ExecuteDeleteAsync();
        await db.InventoryItems.Where(x => x.TenantId == tenant).ExecuteDeleteAsync();
        await db.ProductVariants.Where(x => x.TenantId == tenant).ExecuteDeleteAsync();
        await db.Products.Where(x => x.TenantId == tenant).ExecuteDeleteAsync();
        await db.ConnectionSyncPolicies.Where(x => x.TenantId == tenant).ExecuteDeleteAsync();
        await db.PlatformCapabilities.Where(x => x.TenantId == tenant).ExecuteDeleteAsync();
        await db.SyncCursors.Where(x => x.TenantId == tenant).ExecuteDeleteAsync();
        await db.PlatformCredentials.Where(x => x.TenantId == tenant).ExecuteDeleteAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM integration.connection_backoffs WHERE \"ConnectionId\" IN (SELECT \"Id\" FROM integration.platform_connections WHERE \"TenantId\" = {tenant})");
        await db.StoreClaims.Where(x => x.TenantId == tenant).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(x => x.TenantId == tenant).ExecuteDeleteAsync();
    }

    [PostgreSqlFact]
    public async Task Right_keys_open_a_new_store_with_its_writes_on_and_its_invoices_off()
    {
        try
        {
            using var host = Host(new());
            using var panel = await SignInAsync(host);
            var (status, body) = await panel.SendAsync(HttpMethod.Post, "/connections", NewStore(NewStoreId()));

            Assert.Equal(HttpStatusCode.Created, status);
            Assert.Equal("ACTIVE", body.GetProperty("status").GetString());
            Assert.True(body.GetProperty("check").GetProperty("passed").GetBoolean());
            Assert.Equal(FirstSendStates.Orders, body.GetProperty("firstSendState").GetString());
            var id = body.GetProperty("id").GetGuid();
            var store = await StoreAsync(id);
            Assert.True(ConnectionSettings.ExternalWritesEnabled(store.SettingsJson));
            Assert.False(MarketplaceInvoiceCreationPolicy.IsEnabled(store.PlatformCode, store.SettingsJson));
            Assert.Null(store.OpeningState);
            // The two automatic sends rest until the first reads are done; the rest is on.
            var switches = await SwitchesAsync(id);
            Assert.All(switches, write => Assert.Equal(!Automatic.Contains(write.Key), write.Value));
            Assert.True(switches.ContainsKey(MarketplaceExternalWritePolicies.Price) && switches.ContainsKey(MarketplaceExternalWritePolicies.Shipment));
            await using var db = NewContext();
            Assert.True(await db.IntegrationJobs.AnyAsync(x => x.ConnectionId == id && x.JobDedupKey.EndsWith(":orders")));
            var audits = await db.AuditLogs.AsNoTracking().Where(x => x.TargetId == id.ToString("D")).Select(x => x.Action).ToListAsync();
            Assert.Contains(ConnectionAuditTrail.Activated, audits);
            Assert.Contains(ConnectionSyncPolicies.WriteSwitchedAuditAction, audits);
        }
        finally { await CleanupAsync(); }
    }

    [PostgreSqlFact]
    public async Task Refused_keys_are_kept_with_the_box_to_correct_and_the_next_save_opens_the_store()
    {
        var answer = new Answer { Error = Refused };
        try
        {
            using var host = Host(answer);
            using var panel = await SignInAsync(host);
            var (status, body) = await panel.SendAsync(HttpMethod.Post, "/connections", NewStore(NewStoreId()));

            Assert.Equal(HttpStatusCode.Created, status);
            Assert.Equal("DRAFT", body.GetProperty("status").GetString());
            var check = body.GetProperty("check");
            Assert.False(check.GetProperty("passed").GetBoolean());
            Assert.Equal([ConnectionCheckFields.Keys], check.GetProperty("fields").EnumerateArray().Select(x => x.GetString()));
            Assert.True(check.GetProperty("retriesItself").GetBoolean());
            Assert.Contains("kabul etmedi", check.GetProperty("message").GetString(), StringComparison.Ordinal);
            var id = body.GetProperty("id").GetGuid();
            Assert.False(ConnectionSettings.ExternalWritesEnabled((await StoreAsync(id)).SettingsJson));
            var (_, read) = await panel.SendAsync(HttpMethod.Get, $"/connections/{id:D}");
            Assert.Equal([ConnectionCheckFields.Keys], read.GetProperty("check").GetProperty("fields").EnumerateArray().Select(x => x.GetString()));

            answer.Error = null;
            var (saved, corrected) = await panel.SendAsync(HttpMethod.Put, $"/connections/{id:D}/credential", new { apiKey = $"{Key}-dogru", apiSecret = Secret }, (await StoreAsync(id)).Version);
            Assert.Equal(HttpStatusCode.OK, saved);
            Assert.Equal("ACTIVE", corrected.GetProperty("status").GetString());
            var store = await StoreAsync(id);
            Assert.Equal(("ACTIVE", FirstSendStates.Orders, true), (store.Status, store.FirstSendState, ConnectionSettings.ExternalWritesEnabled(store.SettingsJson)));
        }
        finally { await CleanupAsync(); }
    }

    // The marketplace was down, or granted the panel its access only later: the retest that passes opens the store, and the bell says so.
    [PostgreSqlFact]
    public async Task A_store_whose_test_passes_later_is_opened_without_its_owner()
    {
        var answer = new Answer { Error = Down };
        try
        {
            using var host = Host(answer);
            using var panel = await SignInAsync(host);
            var (_, body) = await panel.SendAsync(HttpMethod.Post, "/connections", NewStore(NewStoreId()));
            var id = body.GetProperty("id").GetGuid();
            Assert.Empty(body.GetProperty("check").GetProperty("fields").EnumerateArray());
            Assert.True(body.GetProperty("check").GetProperty("retriesItself").GetBoolean());
            Assert.False(await DueAsync(id));

            answer.Error = null;
            await using (var scope = host.Services.GetRequiredService<IServiceScopeFactory>().CreateTenantScope(fixture.TenantId))
                Assert.True((await scope.ServiceProvider.GetRequiredService<IConnectionTestInlineRunner>().RunAsync(fixture.TenantId, id, ActiveIntegrationScope.ConnectionTestJob("N11"), true, "retest", CancellationToken.None)).Succeeded);
            Assert.Equal("VERIFIED", (await StoreAsync(id)).Status);
            Assert.True(await DueAsync(id));
            await AdvanceAsync(host, id);

            Assert.Equal("ACTIVE", (await StoreAsync(id)).Status);
            await using var db = NewContext();
            Assert.Equal(1, await db.PanelNotifications.CountAsync(x => x.TenantId == fixture.TenantId && x.Title == "Açılış testi bağlandı"));
        }
        finally { await CleanupAsync(); }
    }

    [PostgreSqlFact]
    public async Task A_store_its_owner_switched_off_is_not_opened_and_one_connected_before_keeps_its_switches()
    {
        try
        {
            using var host = Host(new());
            using var panel = await SignInAsync(host);
            var id = await ConnectAsync(panel);
            var (off, _) = await panel.SendAsync(HttpMethod.Put, $"/connections/{id:D}/active", new { active = false }, (await StoreAsync(id)).Version);
            Assert.Equal(HttpStatusCode.OK, off);
            Assert.False(await DueAsync(id));
            await AdvanceAsync(host, id);
            Assert.Equal("DISABLED", (await StoreAsync(id)).Status);

            // As every store connected before 31 Dec 2026: no opening state, writes switched off by its owner. Aktifleştir runs the test itself.
            await ExecuteAsync($"UPDATE integration.platform_connections SET \"ConnectedAt\" = NULL, \"OpeningState\" = NULL, \"FirstSendState\" = NULL, \"SettingsJson\" = jsonb_set(\"SettingsJson\"::jsonb, ARRAY['ExternalWritesEnabled'], 'false') WHERE \"Id\" = {id}");
            await ExecuteAsync($"UPDATE integration.connection_sync_policies SET \"Enabled\" = false WHERE \"ConnectionId\" = {id} AND \"ResourceType\" LIKE '%_WRITE'");
            await ExecuteAsync($"UPDATE integration.jobs SET \"CreatedAt\" = now() - interval '2 days' WHERE \"ConnectionId\" = {id}");
            var (on, body) = await panel.SendAsync(HttpMethod.Put, $"/connections/{id:D}/active", new { active = true }, (await StoreAsync(id)).Version);
            Assert.True(on == HttpStatusCode.OK, body.ToString());
            var store = await StoreAsync(id);
            Assert.Equal(("ACTIVE", (string?)null, false), (store.Status, store.FirstSendState, ConnectionSettings.ExternalWritesEnabled(store.SettingsJson)));
            Assert.All(await SwitchesAsync(id), write => Assert.False(write.Value));
        }
        finally { await CleanupAsync(); }
    }

    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_first_send_waits_for_the_reads_and_the_owners_hour_and_then_starts_once(bool reset)
    {
        try
        {
            using var host = Host(new());
            using var panel = await SignInAsync(host);
            var id = await ConnectAsync(panel);
            await SeedProductsAsync(id);
            async Task<string?> StateAsync() { await AdvanceAsync(host, id); return (await StoreAsync(id)).FirstSendState; }

            var (_, monitor) = await panel.SendAsync(HttpMethod.Get, "/price-stock-monitor");
            Assert.True(Assert.Single(monitor.GetProperty("connections").EnumerateArray(), x => x.GetProperty("connectionId").GetGuid() == id).GetProperty("firstSendWaits").GetBoolean());

            // No product read makes up for the orders: what was sold is not in the panel's stock yet.
            await ReadProductsAsync(id);
            Assert.Equal(FirstSendStates.Orders, await StateAsync());
            await ExecuteAsync($"DELETE FROM integration.jobs WHERE \"ConnectionId\" = {id} AND \"JobDedupKey\" LIKE 'open:%'");
            if (reset)
            {
                // Tam Sıfırlama deletes the store's jobs, the opening's order read too: the owner's own Verileri Çek is the first read then.
                await ExecuteAsync($"UPDATE integration.jobs SET \"JobDedupKey\" = {ManualReadWait.InitialSyncPrefix(id) + "1:orders"} WHERE \"ConnectionId\" = {id} AND \"JobDedupKey\" LIKE 'activation-bootstrap:%:orders'");
                Assert.Equal(FirstSendStates.Orders, await StateAsync());
                await ExecuteAsync($"UPDATE integration.jobs SET \"Status\" = 'SUCCEEDED', \"CompletedAt\" = now() WHERE \"ConnectionId\" = {id} AND \"JobDedupKey\" LIKE '%:orders'");
            }
            await EndOrdersAsync(id);
            Assert.Equal(FirstSendStates.Products, await StateAsync());
            // The panel has products, so it matches them itself; here its owner's own reads are what counts.
            await ExecuteAsync($"UPDATE integration.jobs SET \"Status\" = 'CANCELLED' WHERE \"ConnectionId\" = {id} AND \"JobDedupKey\" LIKE 'first-match:%'");
            // One product by its code is not the list, and a list being read is not read.
            await ReadProductsAsync(id, payload: "{\"productLookup\":\"KZK-1\"}");
            Assert.Equal(FirstSendStates.Products, await StateAsync());
            await ReadProductsAsync(id, payload: "{\"productLookup\":null,\"optionsOnly\":true}");
            Assert.Equal(FirstSendStates.Products, await StateAsync());
            await ReadProductsAsync(id, JobStatus.Leased);
            Assert.Equal(FirstSendStates.Products, await StateAsync());
            var resting = await SwitchesAsync(id);
            Assert.All(Automatic, write => Assert.False(resting[write]));

            await ExecuteAsync($"UPDATE integration.jobs SET \"Status\" = 'SUCCEEDED', \"CompletedAt\" = now() + interval '1 minute' WHERE \"ConnectionId\" = {id} AND \"JobDedupKey\" LIKE 'open:%'");
            Assert.Equal(FirstSendStates.Scheduled, await StateAsync());
            var (_, preview) = await panel.SendAsync(HttpMethod.Get, $"/connections/{id:D}/first-send");
            Assert.Equal((2, 1, 2, 1), (preview.GetProperty("products").GetInt32(), preview.GetProperty("priceProducts").GetInt32(), preview.GetProperty("stockProducts").GetInt32(), preview.GetProperty("soldOutProducts").GetInt32()));
            var first = preview.GetProperty("items").EnumerateArray().First();
            Assert.Equal(("Kazak", 450m, 500m, 5m, 3m), (first.GetProperty("productName").GetString(), first.GetProperty("priceBefore").GetDecimal(), first.GetProperty("price").GetDecimal(), first.GetProperty("stockBefore").GetDecimal(), first.GetProperty("stock").GetDecimal()));

            // Not before its time, and not by the switch: it is on already.
            Assert.Equal(FirstSendStates.Scheduled, await StateAsync());
            var (refused, why) = await panel.SendAsync(HttpMethod.Put, $"/connections/{id:D}/sync-policies/PRICE_WRITE", new { intervalSeconds = 300, overlapSeconds = 0, jitterSeconds = 0, enabled = true });
            Assert.Equal((HttpStatusCode.Conflict, FirstSendPolicy.WaitsCode), (refused, why.GetProperty("code").GetString()));
            await using (var db = NewContext())
            {
                Assert.Equal(0, await db.FullStockReconcileRuns.CountAsync(x => x.ConnectionId == id));
                Assert.Equal(1, await db.PanelNotifications.CountAsync(x => x.TenantId == fixture.TenantId && x.Title.StartsWith("Açılış testi: ilk gönderim")));
            }

            await ExecuteAsync($"UPDATE integration.platform_connections SET \"FirstSendAt\" = now() - interval '1 minute' WHERE \"Id\" = {id}");
            Assert.Null(await StateAsync());
            Assert.False(await DueAsync(id));
            var switches = await SwitchesAsync(id);
            Assert.All(Automatic, write => Assert.True(switches[write]));
            await using var read = NewContext();
            Assert.Equal(1, await read.FullStockReconcileRuns.CountAsync(x => x.ConnectionId == id));
        }
        finally { await CleanupAsync(); }
    }

    // Tam Sıfırlama in the hour before the first send takes the store's orders and products with its jobs: both are read again first.
    [PostgreSqlFact]
    public async Task A_store_reset_before_its_first_send_waits_for_its_orders_again()
    {
        try
        {
            using var host = Host(new());
            using var panel = await SignInAsync(host);
            var id = await ConnectAsync(panel);
            await SeedProductsAsync(id);
            async Task<string?> StateAsync() { await AdvanceAsync(host, id); return (await StoreAsync(id)).FirstSendState; }
            await EndOrdersAsync(id);
            await ReadProductsAsync(id);
            await AdvanceAsync(host, id);
            Assert.Equal(FirstSendStates.Scheduled, await StateAsync());

            await ExecuteAsync($"DELETE FROM integration.jobs WHERE \"ConnectionId\" = {id}");
            Assert.Equal(FirstSendStates.Orders, await StateAsync());
            await ReadProductsAsync(id);
            Assert.Equal(FirstSendStates.Orders, await StateAsync());
        }
        finally { await CleanupAsync(); }
    }

    // A price below half or above twice what the store asks now: found with the reading or in the hour after it, only the owner starts the send.
    [PostgreSqlTheory]
    [InlineData(1001, false)]
    [InlineData(249, false)]
    [InlineData(1001, true)]
    public async Task A_first_send_with_a_price_far_off_waits_for_its_owner(int priceThere, bool inTheHour)
    {
        try
        {
            using var host = Host(new());
            using var panel = await SignInAsync(host);
            var id = await ConnectAsync(panel);
            await SeedProductsAsync(id);
            await EndOrdersAsync(id);
            await ReadProductsAsync(id);
            Task PriceThereAsync() => ExecuteAsync($"UPDATE inventory.channel_offers SET \"LastSentSalePrice\" = {priceThere} WHERE \"ConnectionId\" = {id} AND \"LastSentSalePrice\" = 450");
            if (!inTheHour) await PriceThereAsync();
            await AdvanceAsync(host, id);
            Assert.Equal((FirstSendStates.Scheduled, inTheHour), ((await StoreAsync(id)).FirstSendState, (await StoreAsync(id)).FirstSendAt is not null));
            await PriceThereAsync();
            await ExecuteAsync($"UPDATE integration.platform_connections SET \"FirstSendAt\" = now() - interval '1 minute' WHERE \"Id\" = {id} AND \"FirstSendAt\" IS NOT NULL");
            await AdvanceAsync(host, id);
            await AdvanceAsync(host, id);
            Assert.Equal((FirstSendStates.Scheduled, (DateTimeOffset?)null), ((await StoreAsync(id)).FirstSendState, (await StoreAsync(id)).FirstSendAt));
            var switches = await SwitchesAsync(id);
            Assert.All(Automatic, write => Assert.False(switches[write]));
            var (_, preview) = await panel.SendAsync(HttpMethod.Get, $"/connections/{id:D}/first-send");
            Assert.Equal(("1 ürünün fiyatı yarıdan aza düşüyor ya da iki katını aşıyor.", "Kazak"), (preview.GetProperty("hold").GetString(), preview.GetProperty("items").EnumerateArray().First().GetProperty("productName").GetString()));
            await using (var db = NewContext())
                Assert.Equal(1, await db.PanelNotifications.CountAsync(x => x.TenantId == fixture.TenantId && x.Title == "Açılış testi: ilk gönderim onayınızı bekliyor"));

            var (started, _) = await panel.SendAsync(HttpMethod.Post, $"/connections/{id:D}/first-send");
            Assert.Equal(HttpStatusCode.OK, started);
            switches = await SwitchesAsync(id);
            Assert.All(Automatic, write => Assert.True(switches[write]));
        }
        finally { await CleanupAsync(); }
    }

    // Sold out in the panel alone, more than half of what the store sells: more likely a stock the panel does not know than an empty store.
    [PostgreSqlFact]
    public async Task A_first_send_that_would_empty_the_store_waits_for_its_owner()
    {
        try
        {
            using var host = Host(new());
            using var panel = await SignInAsync(host);
            var id = await ConnectAsync(panel);
            for (var round = 0; round < 3; round++) await SeedProductsAsync(id);
            await ExecuteAsync($"UPDATE inventory.inventory_items SET \"OnHand\" = 0, \"Available\" = 0 WHERE \"TenantId\" = {fixture.TenantId} AND \"ObservedRemoteQuantity\" = 5");
            await EndOrdersAsync(id);
            await ReadProductsAsync(id);
            await AdvanceAsync(host, id);
            Assert.Equal((FirstSendStates.Scheduled, (DateTimeOffset?)null), ((await StoreAsync(id)).FirstSendState, (await StoreAsync(id)).FirstSendAt));
            var (_, preview) = await panel.SendAsync(HttpMethod.Get, $"/connections/{id:D}/first-send");
            Assert.Equal("Mağazadaki 9 bedenin 6 tanesi tükenecek.", preview.GetProperty("hold").GetString());
            await using var db = NewContext();
            var notice = await db.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == fixture.TenantId && x.Title == "Açılış testi: ilk gönderim onayınızı bekliyor");
            Assert.Contains("9 bedenin 6 tanesi tükenecek", notice.Message);
            var switches = await SwitchesAsync(id);
            Assert.All(Automatic, write => Assert.False(switches[write]));
        }
        finally { await CleanupAsync(); }
    }

    // Two thirds of the store is sold out there as in the panel: nothing is emptied. What the store itself showed counts, also after another
    // store of the firm was read (the stock card keeps the last read of any store).
    [PostgreSqlFact]
    public async Task A_first_send_of_a_store_sold_out_there_too_starts_by_itself()
    {
        try
        {
            using var host = Host(new());
            using var panel = await SignInAsync(host);
            var id = await ConnectAsync(panel);
            for (var round = 0; round < 3; round++) await SeedProductsAsync(id);
            await ExecuteAsync($"UPDATE inventory.channel_offers o SET \"LastSentQuantity\" = CASE WHEN i.\"ObservedRemoteQuantity\" = 4 THEN 4 ELSE 0 END FROM inventory.inventory_items i WHERE i.\"TenantId\" = {fixture.TenantId} AND o.\"TenantId\" = i.\"TenantId\" AND o.\"VariantId\" = i.\"VariantId\"");
            await ExecuteAsync($"UPDATE inventory.inventory_items SET \"OnHand\" = 0, \"Available\" = 0 WHERE \"TenantId\" = {fixture.TenantId} AND \"ObservedRemoteQuantity\" = 5");
            await EndOrdersAsync(id);
            await ReadProductsAsync(id);
            await ExecuteAsync($"UPDATE inventory.inventory_items SET \"ObservedRemoteAt\" = now() + interval '5 minutes' WHERE \"TenantId\" = {fixture.TenantId}");
            await AdvanceAsync(host, id);
            Assert.Equal((FirstSendStates.Scheduled, true), ((await StoreAsync(id)).FirstSendState, (await StoreAsync(id)).FirstSendAt is not null));
            var (_, preview) = await panel.SendAsync(HttpMethod.Get, $"/connections/{id:D}/first-send");
            Assert.Equal((JsonValueKind.Null, 0), (preview.GetProperty("hold").ValueKind, preview.GetProperty("stockProducts").GetInt32()));
        }
        finally { await CleanupAsync(); }
    }

    // A store connected where the panel has products: no list has to be pulled, so the panel matches it once by itself, after the orders and
    // never beside another read of the firm's products. A list with nothing of the panel's on it counts as read: what is published later goes.
    [PostgreSqlFact]
    public async Task A_store_connected_where_the_panel_has_products_is_matched_by_itself()
    {
        try
        {
            using var host = Host(new());
            using var panel = await SignInAsync(host);
            var id = await ConnectAsync(panel);
            async Task<List<IntegrationJob>> MatchesAsync()
            {
                await AdvanceAsync(host, id);
                await using var db = NewContext();
                return await db.IntegrationJobs.AsNoTracking().Where(x => x.ConnectionId == id && x.JobDedupKey.StartsWith("first-match:")).ToListAsync();
            }
            Task EndAsync(string status) => ExecuteAsync($"UPDATE integration.jobs SET \"Status\" = {status}, \"StartedAt\" = now(), \"CompletedAt\" = now() WHERE \"ConnectionId\" = {id} AND \"JobDedupKey\" LIKE 'first-match:%'");

            // The orders come first; a firm without products has nothing to match.
            Assert.Empty(await MatchesAsync());
            await EndOrdersAsync(id);
            Assert.Empty(await MatchesAsync());
            Assert.Equal(FirstSendStates.Products, (await StoreAsync(id)).FirstSendState);

            var other = await ConnectAsync(panel);
            await SeedProductsAsync(other);
            await ReadProductsAsync(other, JobStatus.Leased);
            Assert.Empty(await MatchesAsync());
            await ExecuteAsync($"UPDATE integration.jobs SET \"Status\" = 'SUCCEEDED', \"CompletedAt\" = now() WHERE \"ConnectionId\" = {other} AND \"JobDedupKey\" LIKE 'open:%'");
            var match = Assert.Single(await MatchesAsync());
            Assert.Equal((MarketplaceJobTypes.ForPlatform("N11", MarketplaceJobTypes.ProductSync), JobStatus.Pending), (match.JobType, match.Status));
            using (var payload = JsonDocument.Parse(match.PayloadJson)) Assert.True(payload.RootElement.GetProperty("mappingOnly").GetBoolean());
            Assert.Single(await MatchesAsync());

            // Cancelled: whoever did it does not want it, not a day later either.
            await EndAsync("CANCELLED");
            await ExecuteAsync($"UPDATE integration.jobs SET \"CreatedAt\" = now() - interval '25 hours' WHERE \"ConnectionId\" = {id} AND \"JobDedupKey\" LIKE 'first-match:%'");
            Assert.Single(await MatchesAsync());
            await ExecuteAsync($"UPDATE integration.jobs SET \"CreatedAt\" = now() WHERE \"ConnectionId\" = {id} AND \"JobDedupKey\" LIKE 'first-match:%'");

            // Failed: again a day later, not at once.
            await EndAsync("DEAD");
            Assert.Single(await MatchesAsync());
            await ExecuteAsync($"UPDATE integration.jobs SET \"CreatedAt\" = now() - interval '25 hours' WHERE \"ConnectionId\" = {id} AND \"JobDedupKey\" LIKE 'first-match:%'");
            Assert.Equal(2, (await MatchesAsync()).Count);

            await EndAsync("SUCCEEDED");
            Assert.Equal(2, (await MatchesAsync()).Count);
            Assert.Equal(FirstSendStates.Products, (await StoreAsync(id)).FirstSendState);
            // Published from the panel afterwards: the store has something to send.
            await SeedProductsAsync(id);
            await AdvanceAsync(host, id);
            Assert.Equal((FirstSendStates.Scheduled, true), ((await StoreAsync(id)).FirstSendState, (await StoreAsync(id)).FirstSendAt is not null));
        }
        finally { await CleanupAsync(); }
    }

    // Another firm's store connected before a store opened by itself (owner, 31 Dec 2026): its writes come on with the first send's steps, once,
    // unless somebody switched a write of it. The installation's own stores are never touched.
    [PostgreSqlTheory]
    [InlineData("untouched")]
    [InlineData("a flow was switched")]
    [InlineData("the store's switch was switched")]
    [InlineData("all writes were stopped")]
    [InlineData("its orders were never read")]
    [InlineData("the installation's own")]
    public async Task A_store_connected_before_gets_what_a_new_one_gets_unless_its_owner_chose(string what)
    {
        var other = Guid.CreateVersion7();
        try
        {
            using var host = Host(new());
            using var panel = await SignInAsync(host);
            var id = await ConnectAsync(panel);
            await ExecuteAsync($"DELETE FROM ops.audit_logs WHERE \"TenantId\" = {fixture.TenantId}");
            await ExecuteAsync($"UPDATE integration.platform_connections SET \"ConnectedAt\" = NULL, \"OpeningState\" = NULL, \"FirstSendState\" = NULL, \"SettingsJson\" = jsonb_set(\"SettingsJson\"::jsonb, ARRAY['ExternalWritesEnabled'], 'false'::jsonb) WHERE \"Id\" = {id}");
            await ExecuteAsync($"UPDATE integration.connection_sync_policies SET \"Enabled\" = false WHERE \"ConnectionId\" = {id} AND \"ResourceType\" LIKE '%_WRITE'");
            await using (var db = NewContext())
            {
                var now = DateTimeOffset.UtcNow;
                db.Tenants.Add(new Tenant { Id = other, Code = $"host-{other:N}"[..24], DisplayName = "Host", CreatedAt = now, UpdatedAt = now });
                await db.SaveChangesAsync();
                await HostMarker.SetAsync(db, what == "the installation's own" ? fixture.TenantId : other);
                if (what == "a flow was switched")
                    db.AuditLogs.Add(new AuditLog { TenantId = fixture.TenantId, Action = ConnectionSyncPolicies.WriteSwitchedAuditAction, TargetType = "PlatformConnection", TargetId = id.ToString("D"), Reason = "N11: STOCK_WRITE kapatıldı.", CorrelationId = "test", CreatedAt = now });
                await db.SaveChangesAsync();
            }
            if (what == "the store's switch was switched")
                foreach (var on in new[] { true, false })
                    Assert.Equal(HttpStatusCode.OK, (await panel.SendAsync(HttpMethod.Patch, $"/connections/{id:D}", new { displayName = "Açılış testi", externalWritesEnabled = on }, (await StoreAsync(id)).Version)).Status);

            async Task<bool> CaughtUpAsync()
            {
                await using var db = NewContext();
                var due = (await ConnectedStoreCatchUp.DueAsync(db, CancellationToken.None)).Any(store => store.ConnectionId == id);
                await using var scope = host.Services.GetRequiredService<IServiceScopeFactory>().CreateTenantScope(fixture.TenantId);
                await scope.ServiceProvider.GetRequiredService<ConnectedStoreCatchUp>().AdvanceAsync(fixture.TenantId, id, CancellationToken.None);
                return due;
            }
            if (what == "all writes were stopped") Assert.Equal(HttpStatusCode.OK, (await panel.SendAsync(HttpMethod.Post, "/price-stock-monitor/emergency-stop")).Status);
            // As on live: its orders were read as it was opened, its products by the matching run.
            await SeedProductsAsync(id);
            if (what != "its orders were never read") await EndOrdersAsync(id);
            await ReadProductsAsync(id, payload: "{\"full\":true,\"mappingOnly\":true,\"productLookup\":null}");
            var before = await StoreAsync(id);
            Assert.Equal(what != "the installation's own", await CaughtUpAsync());
            var store = await StoreAsync(id);
            if (what != "untouched")
            {
                Assert.Equal((before.Version, before.SettingsJson, (string?)null), (store.Version, store.SettingsJson, store.FirstSendState));
                Assert.All(await SwitchesAsync(id), write => Assert.False(write.Value));
                return;
            }
            Assert.Equal((FirstSendStates.Orders, true, false), (store.FirstSendState, ConnectionSettings.ExternalWritesEnabled(store.SettingsJson), MarketplaceInvoiceCreationPolicy.IsEnabled("N11", store.SettingsJson)));
            var switches = await SwitchesAsync(id);
            Assert.All(Automatic, write => Assert.False(switches[write]));
            Assert.True(switches[MarketplaceExternalWritePolicies.Shipment]);
            Assert.False(await CaughtUpAsync());
            Assert.True(await DueAsync(id));

            // Its orders and products were read before: the next step is the owner's look at what changes.
            await AdvanceAsync(host, id);
            Assert.Equal(FirstSendStates.Scheduled, (await StoreAsync(id)).FirstSendState);
        }
        finally
        {
            await using (var db = NewContext())
            {
                await HostMarker.ForgetAsync(db, other);
                await HostMarker.ForgetAsync(db, fixture.TenantId);
                await db.Tenants.Where(x => x.Id == other).ExecuteDeleteAsync();
            }
            await CleanupAsync();
        }
    }

    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_owner_starts_the_first_send_at_once_or_calls_it_off(bool start)
    {
        try
        {
            using var host = Host(new());
            using var panel = await SignInAsync(host);
            var id = await ConnectAsync(panel);
            await SeedProductsAsync(id);
            var (early, _) = await panel.SendAsync(HttpMethod.Post, $"/connections/{id:D}/first-send");
            Assert.Equal(HttpStatusCode.Conflict, early);
            await EndOrdersAsync(id);
            await ReadProductsAsync(id);
            await AdvanceAsync(host, id);
            Assert.Equal(FirstSendStates.Scheduled, (await StoreAsync(id)).FirstSendState);

            if (start)
            {
                var (status, _) = await panel.SendAsync(HttpMethod.Post, $"/connections/{id:D}/first-send");
                Assert.Equal(HttpStatusCode.OK, status);
            }
            else
            {
                await using var policies = NewContext();
                var row = await policies.ConnectionSyncPolicies.AsNoTracking().SingleAsync(x => x.ConnectionId == id && x.ResourceType == MarketplaceExternalWritePolicies.Price);
                var (status, body) = await panel.SendAsync(HttpMethod.Put, $"/connections/{id:D}/sync-policies/PRICE_WRITE", new { intervalSeconds = row.IntervalSeconds, overlapSeconds = row.OverlapSeconds, jitterSeconds = row.JitterSeconds, enabled = false }, row.Version);
                Assert.True(status == HttpStatusCode.OK, body.ToString());
                await StaysOffAsync(host, id);

                // On again it waits as before: never the half-read stock, and never what changed while it was off left out.
                var (on, answer) = await panel.SendAsync(HttpMethod.Put, $"/connections/{id:D}/sync-policies/PRICE_WRITE", new { intervalSeconds = row.IntervalSeconds, overlapSeconds = row.OverlapSeconds, jitterSeconds = row.JitterSeconds, enabled = true }, row.Version + 1);
                Assert.True(on == HttpStatusCode.OK, answer.ToString());
                Assert.False(answer.GetProperty("enabled").GetBoolean());
                Assert.Equal(FirstSendStates.Orders, (await StoreAsync(id)).FirstSendState);
                await AdvanceAsync(host, id);
                Assert.Equal(FirstSendStates.Scheduled, (await StoreAsync(id)).FirstSendState);
                await ExecuteAsync($"UPDATE integration.platform_connections SET \"FirstSendAt\" = now() - interval '1 minute' WHERE \"Id\" = {id}");
                await AdvanceAsync(host, id);
            }
            Assert.Null((await StoreAsync(id)).FirstSendState);
            var switches = await SwitchesAsync(id);
            Assert.All(Automatic, write => Assert.True(switches[write]));
            await using var db = NewContext();
            Assert.Equal(1, await db.FullStockReconcileRuns.CountAsync(x => x.ConnectionId == id));
        }
        finally { await CleanupAsync(); }
    }

    // Tüm Otomatik Yazmaları Durdur and the store's own write switch stop a first send that still waits: its two rows are off already.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stopping_all_writes_stops_a_first_send_that_still_waits(bool emergency)
    {
        try
        {
            using var host = Host(new());
            using var panel = await SignInAsync(host);
            var id = await ConnectAsync(panel);
            await SeedProductsAsync(id);
            await EndOrdersAsync(id);
            await ReadProductsAsync(id);
            await AdvanceAsync(host, id);
            Assert.Equal(FirstSendStates.Scheduled, (await StoreAsync(id)).FirstSendState);

            var (status, body) = emergency
                ? await panel.SendAsync(HttpMethod.Post, "/price-stock-monitor/emergency-stop", new { })
                : await panel.SendAsync(HttpMethod.Patch, $"/connections/{id:D}", new { displayName = "Açılış testi", externalWritesEnabled = false }, (await StoreAsync(id)).Version);
            Assert.True(status == HttpStatusCode.OK, body.ToString());
            if (emergency) Assert.Equal((1, 0), (body.GetProperty("connectionsStopped").GetInt32(), body.GetProperty("policiesDisabled").GetInt32()));
            await StaysOffAsync(host, id);

            // The store's writes on again start nothing; the automatic sends on again wait, and the first send still knows every change.
            if (!emergency) Assert.Equal(HttpStatusCode.OK, (await panel.SendAsync(HttpMethod.Patch, $"/connections/{id:D}", new { displayName = "Açılış testi", externalWritesEnabled = true }, (await StoreAsync(id)).Version)).Status);
            await StaysOffAsync(host, id);
            await using var policies = NewContext();
            var rows = await policies.ConnectionSyncPolicies.AsNoTracking().Where(x => x.ConnectionId == id && Automatic.Contains(x.ResourceType)).Select(x => new { resourceType = x.ResourceType, version = x.Version }).ToListAsync();
            var (on, answer) = await panel.SendAsync(HttpMethod.Put, $"/connections/{id:D}/external-write-group", new { enabled = true, policies = rows });
            Assert.True(on == HttpStatusCode.OK, answer.ToString());
            await AdvanceAsync(host, id);
            var (_, preview) = await panel.SendAsync(HttpMethod.Get, $"/connections/{id:D}/first-send");
            Assert.Equal((FirstSendStates.Scheduled, 1, 2), (preview.GetProperty("state").GetString(), preview.GetProperty("priceProducts").GetInt32(), preview.GetProperty("stockProducts").GetInt32()));
        }
        finally { await CleanupAsync(); }
    }

    // Its hour passes, and the scheduler looks at it: nothing starts.
    private async Task StaysOffAsync(WebApplicationFactory<SessionAuthMiddleware> host, Guid id)
    {
        await ExecuteAsync($"UPDATE integration.platform_connections SET \"FirstSendAt\" = now() - interval '1 minute' WHERE \"Id\" = {id}");
        Assert.False(await DueAsync(id));
        await AdvanceAsync(host, id);
        Assert.Equal(FirstSendStates.Off, (await StoreAsync(id)).FirstSendState);
        var switches = await SwitchesAsync(id);
        Assert.All(Automatic, write => Assert.False(switches[write]));
        await using var db = NewContext();
        Assert.Equal(0, await db.FullStockReconcileRuns.CountAsync(x => x.ConnectionId == id));
    }

    // A wrong store number is corrected in place while nothing was read with it; afterwards the store stays the one it is.
    [PostgreSqlFact]
    public async Task The_store_number_can_be_corrected_until_the_first_passed_test()
    {
        var answer = new Answer { Error = new(AdapterErrorClass.Validation, "N11_STORE_MISMATCH", "Mağaza numarası bu anahtarın mağazası değil.", null, null, null) };
        try
        {
            using var host = Host(answer);
            using var panel = await SignInAsync(host);
            var (_, body) = await panel.SendAsync(HttpMethod.Post, "/connections", NewStore(NewStoreId()));
            Assert.Equal([ConnectionCheckFields.Store], body.GetProperty("check").GetProperty("fields").EnumerateArray().Select(x => x.GetString()));
            Assert.True(body.GetProperty("storeIdEditable").GetBoolean());
            var (id, right) = (body.GetProperty("id").GetGuid(), NewStoreId());

            var (corrected, view) = await panel.SendAsync(HttpMethod.Patch, $"/connections/{id:D}", new { displayName = "Açılış testi", externalStoreId = right }, (await StoreAsync(id)).Version);
            Assert.True(corrected == HttpStatusCode.OK, view.ToString());
            Assert.Equal(right, (await StoreAsync(id)).ExternalStoreId);

            answer.Error = null;
            var (saved, _) = await panel.SendAsync(HttpMethod.Put, $"/connections/{id:D}/credential", new { apiKey = Key, apiSecret = Secret }, (await StoreAsync(id)).Version);
            Assert.Equal(HttpStatusCode.OK, saved);
            var (late, _) = await panel.SendAsync(HttpMethod.Patch, $"/connections/{id:D}", new { displayName = "Açılış testi", externalStoreId = NewStoreId() }, (await StoreAsync(id)).Version);
            Assert.NotEqual(HttpStatusCode.OK, late);
            Assert.Equal((right, "ACTIVE"), ((await StoreAsync(id)).ExternalStoreId, (await StoreAsync(id)).Status));
        }
        finally { await CleanupAsync(); }
    }

    private sealed class ScriptedMarketplace(Answer answer, AppDbContext db) : IConnectionPort
    {
        public async Task<AdapterResult<ConnectionIdentity>> TestAsync(AdapterContext context, CancellationToken cancellationToken)
        {
            if (answer.Error is { } error) return AdapterResult<ConnectionIdentity>.Failure(error);
            var connection = await db.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == context.ConnectionId, cancellationToken);
            return AdapterResult<ConnectionIdentity>.Success(new(connection.PlatformCode, connection.Environment, connection.ExternalStoreId, connection.ApiVersion, "scope"));
        }

        public async Task<AdapterResult<IReadOnlyList<CapabilityEvidence>>> DiscoverCapabilitiesAsync(AdapterContext context, CancellationToken cancellationToken)
        {
            var connection = await db.PlatformConnections.AsNoTracking().SingleAsync(x => x.Id == context.ConnectionId, cancellationToken);
            return AdapterResult<IReadOnlyList<CapabilityEvidence>>.Success([.. new[] { MarketplaceCapabilities.ConnectionTest, MarketplaceCapabilities.ProductRead, MarketplaceCapabilities.OrderRead }
                .Select(code => new CapabilityEvidence(code, "SUPPORTED", connection.ApiVersion, connection.Environment, connection.ExternalStoreId, "https://example.test", "test", null, null, "Sahte pazaryeri kanıtı.", null, DateTimeOffset.UtcNow))]);
        }
    }
}
