using System.Net;
using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;
using static MarketplaceHub.Application.Tests.IdempotencyTargetKit;

namespace MarketplaceHub.Application.Tests;

// "A key belongs to what it was issued for" through the whole API pipeline in memory (B01, B02, B23, B25 of the review of 22 Dec
// 2026). IdempotencyTargetPostgreSqlTests holds the same rules on the services and the middleware alone.
[Collection("postgres-integration")]
public sealed class IdempotencyTargetApiPostgreSqlTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    private const string Reused = "IDEMPOTENCY_KEY_REUSED";

    private sealed record Reply(int Status, string? Code, JsonElement? Json, bool Replayed);

    private static async Task<Reply> SendAsync(HttpClient client, string csrf, HttpMethod method, string path, string key, object body, CancellationToken token = default)
    {
        using var request = ApiTestHost.Json(method, path, csrf, body);
        request.Headers.Add("Idempotency-Key", key);
        using var response = await client.SendAsync(request, token);
        var text = await response.Content.ReadAsStringAsync(token);
        JsonElement? json = text.StartsWith('{') ? JsonDocument.Parse(text).RootElement.Clone() : null;
        var code = (int)response.StatusCode >= 400 && json is { } problem && problem.TryGetProperty("code", out var value) ? value.GetString() : null;
        return new((int)response.StatusCode, code, json, response.Headers.Contains("Idempotency-Replayed"));
    }

    private async Task<(HttpClient Client, string Csrf)> OpenAsync(WebApplicationFactory<MarketplaceHub.Api.Security.SessionAuthMiddleware>? host = null)
    {
        if (host is null)
        {
            var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Administrator, ownNetwork: true);
            Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
            return (client, csrf);
        }
        var own = host.CreateClient();
        var token = await fixture.Host!.CsrfAsync(own);
        using var login = await own.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/login", token, new { email = fixture.Email(MembershipRole.Administrator), password = ApiEndToEndFixture.Password }));
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        return (own, token);
    }

    private async Task<(ProductVariant A, ProductVariant B)> TwoCardsAsync()
    {
        var a = Card(fixture.TenantId, 5m);
        var b = Card(fixture.TenantId, 3m);
        await using var db = Db();
        db.AddRange(a.Product, a.Variant, a.Item, b.Product, b.Variant, b.Item);
        await db.SaveChangesAsync();
        return (a.Variant, b.Variant);
    }

    private static async Task<(decimal OnHand, int Movements)> StockAsync(Guid variantId)
    {
        await using var db = Db();
        var item = await db.InventoryItems.AsNoTracking().SingleAsync(x => x.VariantId == variantId);
        return (item.OnHand, await db.StockLedgerEntries.CountAsync(x => x.InventoryItemId == item.Id));
    }

    private static Task<Reply> PutStockAsync(HttpClient client, string csrf, Guid variantId, decimal to, decimal from, string key) =>
        SendAsync(client, csrf, HttpMethod.Put, $"/api/v1/inventory/{variantId:D}/on-hand", key, new { onHand = to, expectedOnHand = from, reason = "sayım", sourceEventId = key });

    [PostgreSqlFact]
    public async Task OneStockKeyWritesOneProductAndRefusesTheOther()
    {
        var (a, b) = await TwoCardsAsync();
        var (client, csrf) = await OpenAsync();
        using (client)
        {
            string k1 = Guid.NewGuid().ToString(), k2 = Guid.NewGuid().ToString();
            Assert.Equal(200, (await PutStockAsync(client, csrf, a.Id, 9m, 5m, k1)).Status);
            var again = await PutStockAsync(client, csrf, a.Id, 9m, 5m, k1);
            Assert.Equal((200, true), (again.Status, again.Replayed));
            var other = await PutStockAsync(client, csrf, b.Id, 7m, 3m, k1);
            Assert.Equal((409, Reused), (other.Status, other.Code));
            Assert.Equal(((9m, 1), (3m, 0)), (await StockAsync(a.Id), await StockAsync(b.Id)));
            // The panel's own flow: a new key per write.
            var own = await PutStockAsync(client, csrf, b.Id, 7m, 3m, k2);
            Assert.Equal((200, b.Id), (own.Status, own.Json!.Value.GetProperty("variantId").GetGuid()));
            Assert.Equal((7m, 1), await StockAsync(b.Id));
        }
    }

    // The request's record lives a day, the stock movement stays: the key still answers only for its own product and count.
    [PostgreSqlFact]
    public async Task OneBulkWriteKeyAnswersOnlyForItsOwnRowsAfterItsRecordExpired()
    {
        var (a, b) = await TwoCardsAsync();
        var (client, csrf) = await OpenAsync();
        using (client)
        {
            var key = Guid.NewGuid().ToString();
            async Task<(int Status, string? Code, string? Id)> PostAsync(Guid variant, decimal to, decimal from)
            {
                var reply = await SendAsync(client, csrf, HttpMethod.Post, "/api/v1/variants/bulk-writes", key, new { reason = "sayım", rows = new[] { new { variantId = variant, stock = new { onHand = to, expectedOnHand = from } } } });
                if (reply.Status != 200) return (reply.Status, reply.Code, null);
                var stock = reply.Json!.Value.GetProperty("rows")[0].GetProperty("stock");
                return (stock.GetProperty("status").GetInt32(), stock.GetProperty("code").GetString(), stock.GetProperty("id").GetString());
            }
            Task ExpireAsync() => ForgetRecordsAsync("/api/v1/variants/bulk-writes");

            Assert.Equal((200, null, a.Id.ToString()), await PostAsync(a.Id, 9m, 5m));
            Assert.Equal((409, Reused), await PostAsync(b.Id, 7m, 3m) is var held ? (held.Status, held.Code) : default);
            await ExpireAsync();
            Assert.Equal((409, Reused), await PostAsync(b.Id, 7m, 3m) is var late ? (late.Status, late.Code) : default);
            await ExpireAsync();
            Assert.Equal((200, null, a.Id.ToString()), await PostAsync(a.Id, 9m, 5m));
            Assert.Equal(((9m, 1), (3m, 0)), (await StockAsync(a.Id), await StockAsync(b.Id)));
        }
    }

    private async Task ForgetRecordsAsync(string path)
    {
        await using var db = Db();
        await db.ApiIdempotencyRecords.Where(x => x.TenantId == fixture.TenantId && x.RouteTemplate == path).ExecuteDeleteAsync();
    }

    // Two products under one key at the same moment, on two paths (before: 43 of 45 pairs answered 200 and 500).
    [PostgreSqlFact]
    public async Task TwoProductsWithOneKeyAtTheSameMomentAreOneWriteAndOneCleanRefusal()
    {
        var (client, csrf) = await OpenAsync();
        using (client)
            for (var pair = 0; pair < 15; pair++)
            {
                var (a, b) = await TwoCardsAsync();
                var key = Guid.NewGuid().ToString();
                var replies = await Task.WhenAll(Task.Run(() => PutStockAsync(client, csrf, a.Id, 9m, 5m, key)), Task.Run(() => PutStockAsync(client, csrf, b.Id, 7m, 3m, key)));
                var refused = Assert.Single(replies, reply => reply.Status != 200);
                Assert.Equal((409, Reused), (refused.Status, refused.Code));
                var written = replies[0].Status == 200 ? a : b;
                Assert.Equal(written.Id, replies.Single(reply => reply.Status == 200).Json!.Value.GetProperty("variantId").GetGuid());
                Assert.Equal(written == a ? ((9m, 1), (3m, 0)) : ((5m, 0), (7m, 1)), (await StockAsync(a.Id), await StockAsync(b.Id)));
            }
    }

    [PostgreSqlFact]
    public async Task OneReturnStockKeyDecidesOneReturn()
    {
        ReturnRows a, b;
        await using (var db = Db())
        {
            var connection = Connection(fixture.TenantId, "TRENDYOL");
            db.Add(connection);
            (a, b) = (AddReturn(db, fixture.TenantId, connection.Id, "A", 1m), AddReturn(db, fixture.TenantId, connection.Id, "B", 1m));
            await db.SaveChangesAsync();
        }
        var (client, csrf) = await OpenAsync();
        using (client)
        {
            var key = Guid.NewGuid().ToString();
            Task<Reply> PostAsync(ReturnRows of, string with) =>
                SendAsync(client, csrf, HttpMethod.Post, $"/api/v1/returns/{of.ClaimId:D}/stock-dispositions", with, new { returnLineId = of.LineId, disposition = "PASS", quantity = 1, reason = "kontrol" });
            Assert.Equal((200, 1m), ((await PostAsync(a, key)).Status, (await StockAsync(a.VariantId)).OnHand));
            var other = await PostAsync(b, key);
            Assert.Equal((409, Reused, 0m), (other.Status, other.Code, (await StockAsync(b.VariantId)).OnHand));
            Assert.Equal((200, 1m), ((await PostAsync(b, Guid.NewGuid().ToString())).Status, (await StockAsync(b.VariantId)).OnHand));
        }
    }

    // B01: the bulk change clears the tracked rows as it goes; its record is finished all the same and answers the repeat.
    [PostgreSqlFact]
    public async Task ABulkFieldChangeSentAgainAnswersWithItsResult()
    {
        const string path = "/api/v1/products/bulk-field";
        var (a, _) = await TwoCardsAsync();
        var (client, csrf) = await OpenAsync();
        using (client)
        {
            var key = Guid.NewGuid().ToString();
            var body = new { productIds = new[] { a.ProductId }, field = "desi", value = "3", overwrite = true };
            async Task<(decimal? Desi, long Version, int Audits)> CardAsync()
            {
                await using var db = Db();
                var variant = await db.ProductVariants.AsNoTracking().SingleAsync(x => x.Id == a.Id);
                return ((await EffectiveCatalog.ModelDesiOfCardsAsync(db, fixture.TenantId, [a.ProductId], CancellationToken.None)).GetValueOrDefault(a.ProductId),
                    variant.Version, await db.AuditLogs.CountAsync(x => x.TenantId == fixture.TenantId));
            }

            var first = await SendAsync(client, csrf, HttpMethod.Post, path, key, body);
            var written = await CardAsync();
            Assert.Equal((200, false, (decimal?)3m), (first.Status, first.Replayed, written.Desi));
            Assert.Equal(("COMPLETED", 200, true), await RecordAsync(fixture.TenantId, path));
            var again = await SendAsync(client, csrf, HttpMethod.Post, path, key, body);
            Assert.Equal((200, true, first.Json!.Value.GetRawText()), (again.Status, again.Replayed, again.Json!.Value.GetRawText()));
            Assert.Equal(written, await CardAsync());
        }
    }

    // B01 and B02 on "Bağlantıyı Test Et" (WithServerBudget): the marketplace is asked once, whether or not the browser waited.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AConnectionTestAnswersItsRepeatThoughTheBrowserLeft(bool leavesEarly)
    {
        var port = new GatedConnectionPort();
        using var host = fixture.Host!.WithWebHostBuilder(builder => builder.ConfigureTestServices(services => { services.RemoveAll<IConnectionPort>(); services.AddScoped<IConnectionPort>(_ => port); }));
        var connection = Connection(fixture.TenantId, "TRENDYOL", "DRAFT");
        await using (var db = Db()) { db.Add(connection); await db.SaveChangesAsync(); }
        var (client, csrf) = await OpenAsync(host);
        using (client)
        {
            var path = $"/api/v1/connections/{connection.Id:D}/test-jobs";
            var key = Guid.NewGuid().ToString();
            using var leaves = new CancellationTokenSource();
            var call = SendAsync(client, csrf, HttpMethod.Post, path, key, new { }, leaves.Token);
            await port.Entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
            if (leavesEarly)
            {
                // The test server ends the client's call only once the request ends, so the work is let go after it left.
                leaves.Cancel();
                await Task.Delay(500);
            }
            port.Gate.SetResult();
            if (leavesEarly) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
            else Assert.InRange((await call).Status, 200, 299);
            var record = (State: "", Status: (int?)null, HasBody: false);
            for (var i = 0; i < 50 && record.State is "" or "IN_PROGRESS"; i++) { await Task.Delay(100); record = await RecordAsync(fixture.TenantId, path); }
            Assert.Equal(("COMPLETED", true), (record.State, record.HasBody));
            var again = await SendAsync(client, csrf, HttpMethod.Post, path, key, new { });
            Assert.Equal((record.Status, true, 1), (again.Status, again.Replayed, port.Tests));
            await using var read = Db();
            Assert.Equal(JobStatus.Succeeded, (await read.IntegrationJobs.AsNoTracking().SingleAsync(x => x.ConnectionId == connection.Id)).Status);
        }
    }

    private sealed class GatedConnectionPort : IConnectionPort
    {
        public int Tests;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<AdapterResult<ConnectionIdentity>> TestAsync(AdapterContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Tests);
            Entered.TrySetResult();
            await Gate.Task.WaitAsync(cancellationToken);
            return AdapterResult<ConnectionIdentity>.Success(new("TRENDYOL", "PRODUCTION", "store", "V2", "scope"));
        }

        public Task<AdapterResult<IReadOnlyList<CapabilityEvidence>>> DiscoverCapabilitiesAsync(AdapterContext context, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<IReadOnlyList<CapabilityEvidence>>.Success([]));
    }
}
