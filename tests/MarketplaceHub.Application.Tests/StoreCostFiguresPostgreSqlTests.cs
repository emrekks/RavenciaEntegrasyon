using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Mağaza Masrafları (integration.store_cost_figures) through the real API and PostgreSQL: who saves, against which version, that one workspace's
// figures are nobody else's, that the reports take them at once, and that they go with the connection.
[Collection("postgres-integration")]
public sealed class StoreCostFiguresPostgreSqlTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    private static AppDbContext NewContext() => TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")).Options);

    private async Task<(HttpClient Client, string Csrf)> SignInAsync(MembershipRole role)
    {
        WebApplicationFactory<SessionAuthMiddleware> host = fixture.Host!;
        var client = host.CreateClient();
        var csrf = await fixture.Host!.CsrfAsync(client);
        using var signIn = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/login", csrf, new { email = fixture.Email(role), password = ApiEndToEndFixture.Password }));
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
        return (client, csrf);
    }

    private static async Task<Guid> StoreAsync(Guid tenantId, string platform, string status = "ACTIVE")
    {
        var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = platform,
            Environment = "PRODUCTION",
            DisplayName = $"{platform} masraf testi",
            ExternalStoreId = $"cf{Guid.NewGuid():N}"[..16],
            Status = status,
            ApiVersion = "V1",
            SettingsJson = "{}",
            Version = 1
        };
        await using var db = NewContext();
        db.PlatformConnections.Add(connection);
        await db.SaveChangesAsync();
        return connection.Id;
    }

    private static async Task<Tenant> TenantAsync()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"cf-{Guid.NewGuid():N}"[..24], DisplayName = "cf", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        await using var db = NewContext();
        db.Tenants.Add(tenant);
        await db.SaveChangesAsync();
        return tenant;
    }

    private static HttpRequestMessage Save(Guid connectionId, string csrf, object body, long? version = null)
    {
        var request = ApiTestHost.Json(HttpMethod.Put, $"/api/v1/connections/{connectionId:D}/cost-figures", csrf, body);
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        if (version is { } seen) request.Headers.TryAddWithoutValidation("If-Match", $"\"v{seen}\"");
        return request;
    }

    private static async Task CleanupAsync(params Guid[] connections)
    {
        await using var db = NewContext();
        await db.StoreCostFigures.Where(x => connections.Contains(x.ConnectionId)).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(x => connections.Contains(x.Id)).ExecuteDeleteAsync();
    }

    [PostgreSqlFact]
    public async Task The_owner_saves_against_the_version_read_and_everyone_signed_in_reads()
    {
        var store = await StoreAsync(fixture.TenantId, "TRENDYOL");
        try
        {
            var (owner, csrf) = await SignInAsync(MembershipRole.Owner);
            var path = $"/api/v1/connections/{store:D}/cost-figures";
            var empty = await owner.GetFromJsonAsync<JsonElement>(path);
            Assert.Equal(("""{"commissionRate":null,"cargo":null,"serviceFee":null,"serviceFeeRate":null,"paysReturnCargo":null,"panel":{"commissionRate":null,"cargo":100,"cargoLearned":false,"serviceFee":13.19,"serviceFeeRate":null},"version":0}"""), empty.GetRawText());

            // Nothing was saved yet: the page sends no If-Match.
            using var first = await owner.SendAsync(Save(store, csrf, new { commissionRate = 15.5m, cargo = 80m, serviceFee = 9.9m, serviceFeeRate = (decimal?)null, paysReturnCargo = false }));
            Assert.Equal((HttpStatusCode.OK, "\"v1\""), (first.StatusCode, first.Headers.ETag!.Tag));
            var saved = await first.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal((15.5m, 80m, 9.9m, false, 1L), (saved.GetProperty("commissionRate").GetDecimal(), saved.GetProperty("cargo").GetDecimal(), saved.GetProperty("serviceFee").GetDecimal(), saved.GetProperty("paysReturnCargo").GetBoolean(), saved.GetProperty("version").GetInt64()));

            // Now there is a version to name, and a stale one is refused.
            using var blind = await owner.SendAsync(Save(store, csrf, new { cargo = 70m }));
            Assert.Equal(HttpStatusCode.PreconditionRequired, blind.StatusCode);
            using var stale = await owner.SendAsync(Save(store, csrf, new { cargo = 70m }, version: 9));
            Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
            using var second = await owner.SendAsync(Save(store, csrf, new { cargo = 70m }, version: 1));
            Assert.Equal((HttpStatusCode.OK, "\"v2\""), (second.StatusCode, second.Headers.ETag!.Tag));

            // Only the owner and administrators write; every signed-in role reads.
            foreach (var role in new[] { MembershipRole.Operations, MembershipRole.Accounting, MembershipRole.ReadOnly })
            {
                var (client, token) = await SignInAsync(role);
                using var refused = await client.SendAsync(Save(store, token, new { cargo = 1m }, version: 2));
                Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
                Assert.Equal(70m, (await client.GetFromJsonAsync<JsonElement>(path)).GetProperty("cargo").GetDecimal());
                Assert.Contains((await client.GetFromJsonAsync<JsonElement>("/api/v1/connections/cost-figures")).GetProperty("items").EnumerateArray(), item => item.GetProperty("connectionId").GetGuid() == store && item.GetProperty("cargo").GetDecimal() == 70m);
            }

            await using var db = NewContext();
            var trail = await db.AuditLogs.AsNoTracking().Where(x => x.TargetId == store.ToString("D") && x.Action == StoreCostFiguresService.Changed).OrderBy(x => x.Id).Select(x => x.Reason).ToListAsync();
            Assert.Equal(["TRENDYOL: mağaza masrafları komisyon tahmin → %15,5; kargo tahmin → 80 ₺; hizmet bedeli tahmin → 9,9 ₺; iade kargosu tahmin → mağazada değil.",
                "TRENDYOL: mağaza masrafları komisyon %15,5 → tahmin; kargo 80 ₺ → 70 ₺; hizmet bedeli 9,9 ₺ → tahmin; iade kargosu mağazada değil → tahmin."], trail);
        }
        finally { await CleanupAsync(store); }
    }

    [PostgreSqlFact]
    public async Task A_figure_of_the_wrong_kind_or_size_and_a_store_that_takes_none_are_refused()
    {
        var other = await TenantAsync();
        var (trendyol, n11, shopify, gone, foreign) = (await StoreAsync(fixture.TenantId, "TRENDYOL"), await StoreAsync(fixture.TenantId, "N11"), await StoreAsync(fixture.TenantId, "SHOPIFY"),
            await StoreAsync(fixture.TenantId, "N11", "DELETED"), await StoreAsync(other.Id, "TRENDYOL"));
        try
        {
            var (owner, csrf) = await SignInAsync(MembershipRole.Owner);
            foreach (var (store, body, field) in new (Guid, object, string)[]
            {
                (trendyol, new { commissionRate = 100m }, "commissionRate"), (trendyol, new { commissionRate = 12.345m }, "commissionRate"), (trendyol, new { cargo = -1m }, "cargo"), (trendyol, new { cargo = 100_000.01m }, "cargo"),
                (trendyol, new { serviceFeeRate = 2m }, "serviceFeeRate"), (n11, new { serviceFee = 5m }, "serviceFee")
            })
            {
                using var refused = await owner.SendAsync(Save(store, csrf, body));
                Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
                Assert.Contains($"\"{field}\"", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }
            using var share = await owner.SendAsync(Save(n11, csrf, new { serviceFeeRate = 1.5m }));
            Assert.Equal(HttpStatusCode.OK, share.StatusCode);
            var panel = (await share.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("panel");
            Assert.Equal((JsonValueKind.Null, 2m), (panel.GetProperty("cargo").ValueKind, panel.GetProperty("serviceFeeRate").GetDecimal()));
            foreach (var store in new[] { shopify, gone, foreign, Guid.CreateVersion7() })
            {
                using var read = await owner.GetAsync($"/api/v1/connections/{store:D}/cost-figures");
                using var write = await owner.SendAsync(Save(store, csrf, new { cargo = 5m }));
                Assert.Equal((HttpStatusCode.NotFound, HttpStatusCode.NotFound), (read.StatusCode, write.StatusCode));
            }
            await using var db = NewContext();
            Assert.False(await db.StoreCostFigures.AnyAsync(x => x.ConnectionId == foreign || x.ConnectionId == shopify || x.ConnectionId == gone));
        }
        finally { await CleanupAsync(trendyol, n11, shopify, gone, foreign); }
    }

    // Two pages that both saw nothing saved: one row, one winner, and the other is told so.
    [PostgreSqlFact]
    public async Task Two_first_saves_at_once_have_one_winner()
    {
        var store = await StoreAsync(fixture.TenantId, "PAZARAMA");
        try
        {
            var (owner, csrf) = await SignInAsync(MembershipRole.Owner);
            var answers = await Task.WhenAll(Enumerable.Range(1, 6).Select(async cargo =>
            {
                using var answer = await owner.SendAsync(Save(store, csrf, new { cargo = (decimal)cargo }));
                return answer.StatusCode;
            }));
            Assert.Single(answers, HttpStatusCode.OK);
            Assert.All(answers.Where(status => status != HttpStatusCode.OK), status => Assert.Contains(status, new[] { HttpStatusCode.PreconditionRequired, HttpStatusCode.PreconditionFailed }));
            await using var db = NewContext();
            Assert.Equal(1, (await db.StoreCostFigures.AsNoTracking().SingleAsync(x => x.ConnectionId == store)).Version);
            Assert.Equal(1, await db.AuditLogs.CountAsync(x => x.TargetId == store.ToString("D") && x.Action == StoreCostFiguresService.Changed));
        }
        finally { await CleanupAsync(store); }
    }

    // The save that passed the check while another one's row was not visible yet hits the key: the usual answer, nothing left on the context.
    [PostgreSqlFact]
    public async Task A_first_save_that_loses_on_the_key_leaves_nothing_behind()
    {
        var tenant = await TenantAsync();
        var store = await StoreAsync(tenant.Id, "PTTAVM");
        try
        {
            await using var first = NewContext();
            await using var second = NewContext();
            await using var open = await first.Database.BeginTransactionAsync();
            Assert.True((await Service(first).SaveAsync(tenant.Id, Guid.CreateVersion7(), store, null, new(null, 60m, null, null, null), "a", CancellationToken.None)).Succeeded);
            var late = Service(second).SaveAsync(tenant.Id, Guid.CreateVersion7(), store, null, new(null, 70m, null, null, null), "b", CancellationToken.None);
            await Task.Delay(300);
            await open.CommitAsync();
            Assert.Equal(412, (await late).Error!.Status);
            Assert.DoesNotContain(second.ChangeTracker.Entries(), entry => entry.State != EntityState.Unchanged);
            await second.SaveChangesAsync();
            await using var db = NewContext();
            Assert.Equal(60m, (await db.StoreCostFigures.AsNoTracking().SingleAsync(x => x.ConnectionId == store)).Cargo);
        }
        finally { await CleanupAsync(store); }
    }

    // Two workspaces with a sale each on Pazarama, which sends no rate: the figures of one change its order's profit and nothing of the other's;
    // its kept report is forgotten; the connection's removal takes them with it.
    [PostgreSqlFact]
    public async Task A_workspaces_figures_cost_its_own_orders_only_and_go_with_the_connection()
    {
        var (mine, theirs) = (await TenantAsync(), await TenantAsync());
        var (store, foreign) = (await StoreAsync(mine.Id, "PAZARAMA"), await StoreAsync(theirs.Id, "PAZARAMA"));
        var at = DateTimeOffset.UtcNow.AddDays(-3);
        await using (var db = NewContext())
        {
            foreach (var (tenant, connection) in new[] { (mine, store), (theirs, foreign) })
            {
                var order = new Order
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenant.Id,
                    ConnectionId = connection,
                    ExternalOrderId = $"cf-{Guid.NewGuid():N}"[..20],
                    OrderNumber = $"cf-{Guid.NewGuid():N}"[..20],
                    Currency = "TRY",
                    GrossAmount = 1000m,
                    NetAmount = 1000m,
                    OrderedAt = at,
                    LastRemoteModifiedAt = at,
                    CustomerSnapshotJson = "{}",
                    ShipmentAddressSnapshotJson = "{}",
                    InvoiceAddressSnapshotJson = "{}",
                    DerivedStatus = "DELIVERED",
                    CreatedAt = at,
                    UpdatedAt = at,
                    Version = 1
                }.Derived();
                db.Orders.Add(order);
                db.OrderLines.Add(new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = order.Id, ExternalLineId = "1", Sku = "CF", TitleSnapshot = "Bluz", SourceSnapshotJson = "{}", OrderedQuantity = 1m, UnitPrice = 1000m, VatRate = 10m, RawStatus = "DELIVERED" });
            }
            await db.SaveChangesAsync();
        }

        async Task<(decimal? Commission, decimal? Cargo)> CostsAsync(Guid tenantId)
        {
            await using var db = NewContext();
            var day = DateOnly.FromDateTime(at.UtcDateTime);
            var page = await new ReportsService(db, TimeProvider.System).OrderProfitabilityAsync(tenantId, new ReportOrderProfitQuery(day.AddDays(-1), day.AddDays(1), null, null, null, false, 0, 50), CancellationToken.None);
            var costs = page.Value!.Items.Single().Costs;
            return (costs.Single(cost => cost.Key == "commission").Amount, costs.Single(cost => cost.Key == "cargo").Amount);
        }

        var (cache, now) = (new ReportCache(), DateTimeOffset.UtcNow);
        string[] keys = [ReportCache.Key(mine.Id, "Europe/Istanbul", default, default, "day", false, null, null), ReportCache.Key(theirs.Id, "Europe/Istanbul", default, default, "day", false, null, null)];
        cache.Set(mine.Id, keys[0], new ReportCache.Entry(Uninitialized<ReportSalesView>(), now, now, now, Closed: false));
        cache.Set(theirs.Id, keys[1], new ReportCache.Entry(Uninitialized<ReportSalesView>(), now, now, now, Closed: false));

        var tariff = await CostsAsync(mine.Id);
        Assert.Null(tariff.Commission);
        await using (var db = NewContext())
        {
            // Nothing sent is no change and writes no row.
            Assert.Equal(0, (await Service(db).SaveAsync(mine.Id, Guid.CreateVersion7(), store, null, new(null, null, null, null, null), "cf", CancellationToken.None)).Value!.Version);
            Assert.False(await db.StoreCostFigures.AnyAsync(x => x.TenantId == mine.Id));
            Assert.Equal(404, (await Service(db).SaveAsync(theirs.Id, Guid.CreateVersion7(), store, null, new(1m, null, null, null, null), "cf", CancellationToken.None)).Error!.Status);
            Assert.True((await Service(db, cache).SaveAsync(mine.Id, Guid.CreateVersion7(), store, null, new(15m, 80m, null, null, null), "cf", CancellationToken.None)).Succeeded);
            Assert.Null(await cache.GetAsync(db, mine.Id, keys[0], CancellationToken.None));
            Assert.NotNull(await cache.GetAsync(db, theirs.Id, keys[1], CancellationToken.None));
            Assert.Equal(store, Assert.Single((await Service(db).ListAsync(mine.Id, CancellationToken.None)).Items).ConnectionId);
            Assert.Empty((await Service(db).ListAsync(theirs.Id, CancellationToken.None)).Items);
        }
        Assert.Equal((150m, 80m), await CostsAsync(mine.Id));
        Assert.Equal(tariff, await CostsAsync(theirs.Id));

        await using (var db = NewContext())
        {
            await db.OrderLines.Where(x => x.TenantId == mine.Id).ExecuteDeleteAsync();
            await db.Orders.Where(x => x.TenantId == mine.Id).ExecuteDeleteAsync();
            await db.PlatformConnections.Where(x => x.Id == store).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, "DELETED"));
            Assert.Empty((await Service(db).ListAsync(mine.Id, CancellationToken.None)).Items);
            Assert.True(await ConnectionLeftovers.PurgeAsync(db, mine.Id, store, CancellationToken.None));
            Assert.False(await db.StoreCostFigures.AnyAsync(x => x.ConnectionId == store));
        }
    }

    // What the store's lines say of its rate, as the empty box shows it: weighed by the sales, Hepsiburada's VAT added.
    [PostgreSqlFact]
    public async Task The_panels_rate_is_the_stores_average_over_its_recent_lines()
    {
        var tenant = await TenantAsync();
        var store = await StoreAsync(tenant.Id, "HEPSIBURADA");
        var at = DateTimeOffset.UtcNow.AddDays(-2);
        await using var db = NewContext();
        foreach (var (price, snapshot) in new[] { (300m, """{"commissionRate":10}"""), (100m, """{"commissionRate":20}"""), (500m, "{}") })
        {
            var order = new Order
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenant.Id,
                ConnectionId = store,
                ExternalOrderId = $"cf-{Guid.NewGuid():N}"[..20],
                OrderNumber = $"cf-{Guid.NewGuid():N}"[..20],
                Currency = "TRY",
                GrossAmount = price,
                NetAmount = price,
                OrderedAt = at,
                LastRemoteModifiedAt = at,
                CustomerSnapshotJson = "{}",
                ShipmentAddressSnapshotJson = "{}",
                InvoiceAddressSnapshotJson = "{}",
                DerivedStatus = "DELIVERED",
                CreatedAt = at,
                UpdatedAt = at,
                Version = 1
            }.Derived();
            db.Orders.Add(order);
            db.OrderLines.Add(new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = order.Id, ExternalLineId = "1", Sku = "CF", TitleSnapshot = "Bluz", SourceSnapshotJson = snapshot, OrderedQuantity = 1m, UnitPrice = price, VatRate = 10m, RawStatus = "DELIVERED" });
        }
        await db.SaveChangesAsync();

        var panel = (await Service(db).GetAsync(tenant.Id, store, CancellationToken.None)).Value!.Panel;

        // (300 x 12 % + 100 x 24 %) / 400.
        Assert.Equal(new StoreCostEstimatesView(15m, null, false, 13.19m, null), panel);
    }

    private static StoreCostFiguresService Service(AppDbContext db, ReportCache? cache = null) => new(db, new ConnectionAuditTrail(db, TimeProvider.System), TimeProvider.System, cache);

    private static T Uninitialized<T>() where T : class => (T)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(T));
}
