using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The panel's settings the platform administrator may change from inside a firm's panel (SupportSettings; owner, 1 Jan 2027): each change is in
// the firm's history under his name, the firm is told nothing, and the invoice switches stay the firm's.
public sealed partial class SupportSessionPostgreSqlTests
{
    private static readonly (HttpStatusCode, string?) Refused = (HttpStatusCode.Forbidden, SupportSessionMiddleware.RefusedCode);

    [PostgreSqlFact]
    public async Task HeChangesASetting_UnderHisOwnName_AndTheFirmIsToldNothing()
    {
        var (firm, _) = await SeedFirmAsync();
        var store = await SeedStoreAsync(firm, PlatformCodes.Trendyol, "Örnek Mağaza");
        var (client, csrf, codes) = await StartAsync();
        fixture.Host!.Services.GetRequiredService<IConfiguration>()["FeatureFlags:ExternalWrites"] = "true";
        using (client)
        {
            var administrator = (await MeAsync(client)).GetProperty("id").GetGuid();
            Assert.Equal(HttpStatusCode.NoContent, (await EnterAsync(client, csrf, firm, codes[0])).Status);
            var connection = $"/api/v1/connections/{store}";

            Assert.Equal((HttpStatusCode.OK, null), await ChangeAsync(client, csrf, HttpMethod.Patch, connection, new { displayName = "Örnek Mağaza", externalWritesEnabled = true }, 1));
            Assert.Equal((HttpStatusCode.OK, null), await ChangeAsync(client, csrf, HttpMethod.Put, $"{connection}/external-write-group", new { enabled = true, policies = new[] { new { resourceType = "PRICE_WRITE", version = 1 }, new { resourceType = "STOCK_WRITE", version = 1 } } }));
            Assert.Equal((HttpStatusCode.OK, null), await ChangeAsync(client, csrf, HttpMethod.Put, $"{connection}/sync-policies/ORDERS", new { intervalSeconds = 480, overlapSeconds = 300, jitterSeconds = 0, enabled = false }, 1));
            Assert.Equal((HttpStatusCode.OK, null), await ChangeAsync(client, csrf, HttpMethod.Put, $"{connection}/cost-figures", new { commissionRate = 21.5m, cargo = 90m }));
            // Saved again as it is, and one from an old page: nothing changed, nothing is recorded.
            Assert.Equal(HttpStatusCode.OK, (await ChangeAsync(client, csrf, HttpMethod.Put, $"{connection}/cost-figures", new { commissionRate = 21.5m, cargo = 90m }, 1)).Status);
            Assert.Equal(HttpStatusCode.PreconditionFailed, (await ChangeAsync(client, csrf, HttpMethod.Put, $"{connection}/sync-policies/ORDERS", new { intervalSeconds = 480, overlapSeconds = 300, jitterSeconds = 0, enabled = true }, 1)).Status);

            await InFirmAsync(firm, async db =>
            {
                var rows = await db.AuditLogs.AsNoTracking().Where(row => row.TenantId == firm && row.Action == TenantLifecycleService.SupportSettingChangedAction).OrderBy(row => row.Id).ToListAsync();
                Assert.Equal(
                [
                    "Örnek Mağaza: Dış Yazma kapalı iken açık oldu.",
                    "Örnek Mağaza: Fiyat Gönderimleri kapalı iken açık oldu; Stok Gönderimleri kapalı iken açık oldu; Stok ve Fiyat Kontrolü kapalı iken açık (01:10) oldu.",
                    "Örnek Mağaza: Sipariş Çekimi açık (8 dk) iken kapalı oldu.",
                    "Örnek Mağaza: Komisyon boş iken %21,5 oldu; Kargo boş iken 90 ₺ oldu."
                ], rows.Select(row => row.Reason));
                // Whatever else the changes wrote in the firm's history has his name too, and the firm's own people none of it.
                Assert.All(await db.AuditLogs.AsNoTracking().Where(row => row.TenantId == firm).ToListAsync(), row => Assert.Equal(administrator, row.ActorUserId));
                Assert.False(await db.PanelNotifications.AnyAsync(row => row.TenantId == firm));
                Assert.Equal(1, await db.TenantMemberships.CountAsync(row => row.TenantId == firm));
            });
            Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(client, HttpMethod.Post, End, csrf)).Status);
            var detail = await client.GetFromJsonAsync<JsonElement>($"/api/v1/platform/tenants/{firm}");
            Assert.Equal("4 ayar işlemi yaptı, 1 dakika kaldı.", detail.GetProperty("history")[0].GetProperty("reason").GetString());
        }
    }

    // A new store's automatic price and stock change only what its first send waits for; a flow the panel no longer shows is told by its code. A
    // passive store he opens reads again, and the firm gets no catch-up note of it.
    [PostgreSqlFact]
    public async Task ANewStoresSending_AndAPassiveStoreHeOpens_AreRecorded_AndTheFirmIsToldNothing()
    {
        var (firm, _) = await SeedFirmAsync();
        var store = await SeedStoreAsync(firm, PlatformCodes.Trendyol, "Örnek Mağaza");
        await InFirmAsync(firm, async db =>
        {
            var row = await db.PlatformConnections.SingleAsync(row => row.Id == store);
            (row.SettingsJson, row.FirstSendState) = ("{\"ExternalWritesEnabled\":true}", FirstSendStates.Off);
            db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = firm, ConnectionId = store, ResourceType = "RETURN_RECONCILE_MEDIUM", IntervalSeconds = 900, OverlapSeconds = 300, Enabled = true });
            await db.SaveChangesAsync();
        });
        var (client, csrf, codes) = await StartAsync();
        fixture.Host!.Services.GetRequiredService<IConfiguration>()["FeatureFlags:ExternalWrites"] = "true";
        using (client)
        {
            Assert.Equal(HttpStatusCode.NoContent, (await EnterAsync(client, csrf, firm, codes[0])).Status);
            var connection = $"/api/v1/connections/{store}";
            async Task SwitchAsync(bool enabled)
            {
                var (price, stock) = (0L, 0L);
                await InFirmAsync(firm, async db =>
                {
                    var rows = await db.ConnectionSyncPolicies.AsNoTracking().Where(row => row.ConnectionId == store).ToDictionaryAsync(row => row.ResourceType, row => row.Version);
                    (price, stock) = (rows["PRICE_WRITE"], rows["STOCK_WRITE"]);
                });
                Assert.Equal((HttpStatusCode.OK, null), await ChangeAsync(client, csrf, HttpMethod.Put, $"{connection}/external-write-group", new { enabled, policies = new[] { new { resourceType = "PRICE_WRITE", version = price }, new { resourceType = "STOCK_WRITE", version = stock } } }));
            }

            await SwitchAsync(true);
            await SwitchAsync(false);
            Assert.Equal((HttpStatusCode.OK, null), await ChangeAsync(client, csrf, HttpMethod.Put, $"{connection}/sync-policies/RETURN_RECONCILE_MEDIUM", new { intervalSeconds = 900, overlapSeconds = 300, jitterSeconds = 0, enabled = false }, 1));
            await InFirmAsync(firm, async db =>
            {
                var row = await db.PlatformConnections.SingleAsync(row => row.Id == store);
                (row.Status, row.DisabledAt, row.LastSuccessAt) = (ConnectionStatus.Disabled, DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow);
                await db.SaveChangesAsync();
            });
            var version = 0L;
            await InFirmAsync(firm, async db => version = (await db.PlatformConnections.AsNoTracking().SingleAsync(row => row.Id == store)).Version);
            Assert.Equal((HttpStatusCode.OK, null), await ChangeAsync(client, csrf, HttpMethod.Put, $"{connection}/active", new { active = true }, version));

            await InFirmAsync(firm, async db =>
            {
                var told = await db.AuditLogs.AsNoTracking().Where(row => row.TenantId == firm && row.Action == TenantLifecycleService.SupportSettingChangedAction).OrderBy(row => row.Id).Select(row => row.Reason!).ToListAsync();
                Assert.Equal(4, told.Count);
                Assert.Contains("Yeni Mağazanın Otomatik Fiyat ve Stok Gönderimi kapalı iken açık (ilk okumalardan sonra) oldu", told[0]);
                Assert.Contains("Yeni Mağazanın Otomatik Fiyat ve Stok Gönderimi açık (ilk okumalardan sonra) iken kapalı oldu", told[1]);
                Assert.Contains("RETURN_RECONCILE_MEDIUM açık (15 dk) iken kapalı oldu", told[2]);
                Assert.Contains("Durum Pasif iken Aktif oldu", told[3]);
                Assert.NotNull((await db.SyncCursors.AsNoTracking().SingleAsync(row => row.ConnectionId == store && row.ResourceType == ReactivationCatchUpPolicy.PauseResource)).LastSuccessAt);
                Assert.False(await db.PanelNotifications.AnyAsync(row => row.TenantId == firm));
            });
            await SendAsync(client, HttpMethod.Post, End, csrf);
        }
    }

    // How the firm issues its invoices stays its own, whichever way it is asked; so does every store that is not this firm's.
    [PostgreSqlFact]
    public async Task TheInvoiceSwitches_AndAnotherFirmsStore_StayClosed()
    {
        var ((firm, _), (other, _)) = (await SeedFirmAsync(), await SeedFirmAsync());
        var store = await SeedStoreAsync(firm, PlatformCodes.Trendyol, "Örnek Mağaza");
        var provider = await SeedStoreAsync(firm, PlatformCodes.TrendyolEFaturam, "Örnek Fatura");
        var foreign = await SeedStoreAsync(other, PlatformCodes.Trendyol, "Başka Mağaza");
        var own = await SeedStoreAsync(fixture.TenantId, PlatformCodes.Trendyol, "Kendi Mağazam");
        var (client, csrf, codes) = await StartAsync();
        using (client)
        {
            Assert.Equal(HttpStatusCode.NoContent, (await EnterAsync(client, csrf, firm, codes[0])).Status);
            var connection = $"/api/v1/connections/{store}";
            Assert.Equal(Refused, await ChangeAsync(client, csrf, HttpMethod.Patch, connection, new { displayName = "Örnek Mağaza", invoiceCreationEnabled = false }, 1));
            Assert.Equal(Refused, await ChangeAsync(client, csrf, HttpMethod.Patch, connection, new { displayName = "Örnek Mağaza", invoiceTrackingEnabled = false }, 1));
            foreach (var flow in new[] { "ORDER_INVOICE_RECONCILIATION", "order_invoice_reconciliation", "%20ORDER_INVOICE_RECONCILIATION%20" })
                Assert.Equal(Refused, await ChangeAsync(client, csrf, HttpMethod.Put, $"{connection}/sync-policies/{flow}", new { intervalSeconds = 900, overlapSeconds = 0, jitterSeconds = 0, enabled = true }, 1));
            Assert.Equal(Refused, await ChangeAsync(client, csrf, HttpMethod.Patch, $"/api/v1/connections/{provider}", new { displayName = "Yeni", externalWritesEnabled = true }, 1));
            Assert.Equal(Refused, await ChangeAsync(client, csrf, HttpMethod.Put, $"/api/v1/connections/{provider}/active", new { active = false }, 1));
            foreach (var stranger in new[] { foreign, own })
                Assert.Equal((HttpStatusCode.NotFound, "RESOURCE_NOT_FOUND"), await ChangeAsync(client, csrf, HttpMethod.Patch, $"/api/v1/connections/{stranger}", new { displayName = "Yeni" }, 1));
            Assert.Equal(Refused, await ChangeAsync(client, csrf, HttpMethod.Post, $"{connection}/sync-policies/ORDERS/runs", new { }));
            Assert.Equal(Refused, await ChangeAsync(client, csrf, HttpMethod.Post, $"{connection}/first-send", new { }));
            foreach (var tenant in new[] { firm, other, fixture.TenantId })
                await InFirmAsync(tenant, async db =>
                {
                    Assert.False(await db.AuditLogs.AnyAsync(row => row.TenantId == tenant && row.Action == TenantLifecycleService.SupportSettingChangedAction));
                    Assert.True(await db.PlatformConnections.Where(row => row.TenantId == tenant && (row.Id == store || row.Id == provider || row.Id == foreign || row.Id == own)).AllAsync(row => row.Version == 1));
                });
            await SendAsync(client, HttpMethod.Post, End, csrf);
        }
    }

    // Only a setting that has to ask the marketplace reaches it; with any other a request that would go out is stopped.
    [PostgreSqlFact]
    public async Task ASettingThatAsksNobodySendsNothing()
    {
        using var client = fixture.Host!.Services.GetRequiredService<IHttpClientFactory>().CreateClient("TrendyolEFaturamDocument");
        using (SupportView.Change(asks: false))
        {
            Assert.True(SupportView.Refused(await Assert.ThrowsAnyAsync<Exception>(() => client.GetAsync("https://example.invalid/"))));
            Assert.False(SupportView.IsOpen);
        }
        Assert.False(SupportView.Refused(await Assert.ThrowsAnyAsync<Exception>(() => client.GetAsync("https://example.invalid/"))));
        Assert.Equal(["POST /api/v1/connections/{id:guid}/test-jobs", "PUT /api/v1/connections/{id:guid}/active", "PUT /api/v1/connections/{id:guid}/credential"],
            SupportSettings.Open.Where(row => row.Value.Asks).Select(row => row.Key).Order(StringComparer.Ordinal));
    }

    private async Task<Guid> SeedStoreAsync(Guid firm, string platform, string name)
    {
        var id = Guid.CreateVersion7();
        await InFirmAsync(firm, async db =>
        {
            db.PlatformConnections.Add(new PlatformConnection { Id = id, TenantId = firm, PublicId = Guid.CreateVersion7(), PlatformCode = platform, Environment = "PRODUCTION", DisplayName = name, ExternalStoreId = $"store-{id:N}", Status = "ACTIVE", ApiVersion = "V1", LastTestedAt = DateTimeOffset.UtcNow, LastSuccessAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
            db.PlatformCredentials.Add(new PlatformCredential { Id = Guid.CreateVersion7(), TenantId = firm, ConnectionId = id, CredentialType = "BASIC", ProtectedPayload = "protected", MaskedHint = "***1", CreatedAt = DateTimeOffset.UtcNow, Version = 1 });
            db.PlatformCapabilities.Add(new PlatformCapability { Id = Guid.CreateVersion7(), TenantId = firm, ConnectionId = id, Code = MarketplaceCapabilities.ConnectionTest, SupportLevel = CapabilitySupportLevel.Supported, ApiVersion = "V1", Environment = "PRODUCTION", StoreScope = $"store-{id:N}", Version = 1 });
            await db.SaveChangesAsync();
            if (platform != PlatformCodes.Trendyol) return;
            foreach (var (flow, enabled) in new[] { ("ORDERS", true), ("PRICE_WRITE", false), ("STOCK_WRITE", false), ("ORDER_INVOICE_RECONCILIATION", false) })
                db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = firm, ConnectionId = id, ResourceType = flow, IntervalSeconds = flow == "ORDERS" ? 480 : 900, OverlapSeconds = 300, Enabled = enabled });
            await db.SaveChangesAsync();
        });
        return id;
    }

    private Task<(HttpStatusCode Status, string? Code)> ChangeAsync(HttpClient client, string csrf, HttpMethod method, string path, object body, long? version = null)
    {
        var request = ApiTestHost.Json(method, path, csrf, body);
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        if (version is { } seen) request.Headers.TryAddWithoutValidation("If-Match", $"\"v{seen}\"");
        return SendAsync(client, request);
    }
}
