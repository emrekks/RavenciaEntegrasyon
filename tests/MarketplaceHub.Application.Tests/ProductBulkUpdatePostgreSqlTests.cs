using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MarketplaceHub.Api.Security;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The products list's Ürün Bilgilerini Güncelle over a whole filter (owner, 19 Dec 2026), through the real API pipeline on
// PostgreSQL: the readiness of many cards in one request (a draft never goes, a card missing a required field is held back), and the
// update jobs in one request, each item answering exactly as its single request does (same gates, same refusals), so a filter of a
// thousand cards no longer needs a request a card and store. Invented data, the fixture's own tenant.
[Collection("postgres-integration")]
public sealed class ProductBulkUpdatePostgreSqlTests(ApiEndToEndFixture fixture) : IClassFixture<ApiEndToEndFixture>
{
    private static AppDbContext NewContext() => TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")).Options);

    private async Task<(Guid Connection, Guid Active, Guid Draft)> SeedAsync(string code)
    {
        await using var db = NewContext();
        var now = DateTimeOffset.UtcNow;
        var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = fixture.TenantId,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = "TRENDYOL",
            Environment = "PRODUCTION",
            DisplayName = $"Toplu güncelleme {code}",
            ExternalStoreId = $"bu{Guid.NewGuid():N}"[..16],
            Status = "ACTIVE",
            ApiVersion = "V1",
            SettingsJson = "{\"ExternalWritesEnabled\":true}",
            Version = 1
        };
        db.PlatformConnections.Add(connection);
        Product Card(string title, ProductStatus status)
        {
            var product = new Product { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, Title = title, Description = "Toplu güncelleme testi", Status = status, CreatedAt = now, UpdatedAt = now };
            var sku = $"{code}-{Guid.NewGuid():N}"[..20];
            db.Products.Add(product);
            db.ProductVariants.Add(new ProductVariant
            {
                Id = Guid.CreateVersion7(),
                TenantId = fixture.TenantId,
                ProductId = product.Id,
                Sku = sku,
                SkuNormalized = sku.ToUpperInvariant(),
                OptionSignature = "Beden: S",
                DefaultListPrice = 900m,
                DefaultSalePrice = 800m,
                CreatedAt = now,
                UpdatedAt = now
            });
            return product;
        }
        var active = Card($"Açık kart {code}", ProductStatus.Active);
        var draft = Card($"Taslak kart {code}", ProductStatus.Draft);
        await db.SaveChangesAsync();
        return (connection.Id, active.Id, draft.Id);
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(HttpClient client, string csrf, string path, object body, string? key)
    {
        var request = ApiTestHost.Json(HttpMethod.Post, path, csrf, body);
        if (key is not null) request.Headers.Add("Idempotency-Key", key);
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, string.IsNullOrWhiteSpace(text) ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    private Task<int> JobCountAsync() => Task.Run(async () => { await using var db = NewContext(); return await db.IntegrationJobs.CountAsync(job => job.TenantId == fixture.TenantId); });

    [PostgreSqlFact]
    public async Task Readiness_names_each_card_once_in_order_with_its_status_and_the_required_fields_it_misses()
    {
        var (_, active, draft) = await SeedAsync("RD");
        var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Operations);
        signIn.Dispose();
        var unknown = Guid.CreateVersion7();
        var (status, body) = await PostAsync(client, csrf, "/api/v1/products/update-readiness", new { productIds = new[] { draft, active, unknown, draft } }, null);
        Assert.Equal(HttpStatusCode.OK, status);
        var items = body.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal([draft, active], items.Select(item => item.GetProperty("productId").GetGuid()));
        // A draft never goes: no gaps are named for it. The open card misses its brand, category, codes and desi, among others.
        Assert.Equal("DRAFT", items[0].GetProperty("status").GetString());
        Assert.Empty(items[0].GetProperty("gaps").EnumerateArray());
        Assert.Equal("ACTIVE", items[1].GetProperty("status").GetString());
        var gaps = items[1].GetProperty("gaps").EnumerateArray().Select(gap => gap.GetString()).ToList();
        Assert.Contains("Marka", gaps);
        Assert.Contains("Desi", gaps);
        Assert.Contains("Barkod", gaps);

        var (tooMany, refusal) = await PostAsync(client, csrf, "/api/v1/products/update-readiness", new { productIds = Enumerable.Range(0, 501).Select(_ => Guid.CreateVersion7()).ToArray() }, null);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, tooMany);
        Assert.Equal("VALIDATION_FAILED", refusal.GetProperty("code").GetString());
    }

    // Each item answers what its single request answers: the same status and code, and nothing queued for a refused one.
    [PostgreSqlFact]
    public async Task Each_item_answers_as_its_single_request_does()
    {
        var (connection, active, draft) = await SeedAsync("EQ");
        var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Operations);
        signIn.Dispose();
        var jobsBefore = await JobCountAsync();
        var singles = new List<(int Status, string? Code)>();
        foreach (var (path, body) in new (string, object)[]
        {
            ($"/api/v1/products/{draft}/update-jobs", new { connectionId = connection, fields = new[] { "TITLE" } }),
            ($"/api/v1/products/{active}/update-jobs", new { connectionId = connection, fields = new[] { "TITLE" } }),
            ($"/api/v1/products/{active}/connections/{connection}/price-inventory-sync-jobs", new { price = true, stock = false })
        })
        {
            var (status, answer) = await PostAsync(client, csrf, path, body, Guid.NewGuid().ToString());
            singles.Add(((int)status, answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty("code", out var code) ? code.GetString() : null));
        }
        var items = new object[]
        {
            new { productId = draft, connectionId = connection, kind = "PRODUCT", fields = new[] { "TITLE" } },
            new { productId = active, connectionId = connection, kind = "PRODUCT", fields = new[] { "TITLE" } },
            new { productId = active, connectionId = connection, kind = "PRICE_INVENTORY", price = true, stock = false }
        };
        var (bulkStatus, bulk) = await PostAsync(client, csrf, "/api/v1/products/bulk-update-jobs", new { items }, Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.OK, bulkStatus);
        var answers = bulk.GetProperty("items").EnumerateArray().Select(item => (item.GetProperty("status").GetInt32(), item.TryGetProperty("code", out var code) ? code.GetString() : null)).ToList();
        Assert.Equal(singles, answers);
        // The draft is refused before anything is queued, as its single request is; the seeded cards queue nothing at all.
        Assert.True(answers[0].Item1 >= 400);
        Assert.Equal(jobsBefore, await JobCountAsync());
    }

    // Hepsiburada's name and description (owner, 23 Dec 2026): the editor's request sends them alone, so a card without a category mapping
    // goes; the list's request still builds the whole package, which needs the mapping, and queues nothing.
    [PostgreSqlFact]
    public async Task Hepsiburadas_description_goes_alone_from_the_single_request_and_as_the_whole_package_from_the_list()
    {
        var (connection, _, _) = await SeedAsync("HB");
        var card = await SeedSendableCardAsync(connection);
        await using (var db = NewContext())
        {
            await db.PlatformConnections.Where(x => x.Id == connection).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.PlatformCode, "HEPSIBURADA"));
            db.ChannelListingProfiles.Add(new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, ConnectionId = connection, ProductId = card.Product, Enabled = true, DesiredStatus = "LIVE", ActualStatus = "LIVE", Version = 1 });
            await db.SaveChangesAsync();
        }
        using WebApplicationFactory<SessionAuthMiddleware> host = fixture.Host!.WithWebHostBuilder(builder => builder.UseSetting("FeatureFlags:ExternalWrites", "true").UseSetting("Hepsiburada:AuthenticationMode", "BASIC"));
        using var client = host.CreateClient();
        var csrf = await fixture.Host.CsrfAsync(client);
        using var signIn = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/login", csrf, new { email = fixture.Email(MembershipRole.Operations), password = ApiEndToEndFixture.Password }));
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
        var jobsBefore = await JobCountAsync();

        var items = new object[] { new { productId = card.Product, connectionId = connection, kind = "PRODUCT", fields = new[] { "DESCRIPTION" } } };
        var (_, list) = await PostAsync(client, csrf, "/api/v1/products/bulk-update-jobs", new { items }, Guid.NewGuid().ToString());
        Assert.Equal("CATEGORY_MAPPING_REQUIRED", list.GetProperty("items")[0].GetProperty("code").GetString());
        Assert.Equal(jobsBefore, await JobCountAsync());

        var (single, accepted) = await PostAsync(client, csrf, $"/api/v1/products/{card.Product}/update-jobs", new { connectionId = connection, fields = new[] { "DESCRIPTION" } }, Guid.NewGuid().ToString());
        Assert.True(single == HttpStatusCode.Accepted, accepted.ToString());
        Assert.Equal(jobsBefore + 1, await JobCountAsync());
    }

    [PostgreSqlFact]
    public async Task The_whole_body_is_checked_before_any_item_runs()
    {
        var (connection, active, _) = await SeedAsync("VB");
        var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Operations);
        signIn.Dispose();
        var good = new { productId = active, connectionId = connection, kind = "PRODUCT", fields = new[] { "TITLE" } };
        var (noKey, keyAnswer) = await PostAsync(client, csrf, "/api/v1/products/bulk-update-jobs", new { items = new[] { good } }, null);
        Assert.Equal(HttpStatusCode.BadRequest, noKey);
        Assert.Equal("IDEMPOTENCY_KEY_REQUIRED", keyAnswer.GetProperty("code").GetString());
        var (unknownKind, kindAnswer) = await PostAsync(client, csrf, "/api/v1/products/bulk-update-jobs", new { items = new object[] { good, new { productId = active, connectionId = connection, kind = "DELETE" } } }, Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.BadRequest, unknownKind);
        Assert.Equal("INVALID_REQUEST_BODY", kindAnswer.GetProperty("code").GetString());
        var (tooMany, manyAnswer) = await PostAsync(client, csrf, "/api/v1/products/bulk-update-jobs", new { items = Enumerable.Repeat<object>(good, 51).ToArray() }, Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, tooMany);
        Assert.Equal("VALIDATION_FAILED", manyAnswer.GetProperty("code").GetString());
    }

    // A card Trendyol can take a price and stock send of: one variant with a barcode, an offer (199,90 list, 149,90 sale) and 7 in stock.
    private async Task<(Guid Product, Guid Variant)> SeedSendableCardAsync(Guid connectionId)
    {
        await using var db = NewContext();
        var now = DateTimeOffset.UtcNow;
        var code = $"869{Random.Shared.NextInt64(1_000_000_000, 10_000_000_000)}";
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, Title = $"Gönderilecek kart {code}", Description = "Toplu güncelleme testi", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, ProductId = product.Id, Sku = code, SkuNormalized = code, Barcode = code, BarcodeNormalized = code, OptionSignature = "Beden: S", CreatedAt = now, UpdatedAt = now };
        db.Products.Add(product);
        db.ProductVariants.Add(variant);
        db.InventoryItems.Add(new InventoryItem { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 7m, Available = 7m, ProjectionVersion = 1, Version = 1 });
        db.ChannelOffers.Add(new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, ConnectionId = connectionId, VariantId = variant.Id, ListPrice = 199.90m, SalePrice = 149.90m, Currency = "TRY", VatRate = 20m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE", PriceVersion = 1, Version = 1 });
        db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, ConnectionId = connectionId, VariantId = variant.Id, ExternalId = code, ExternalBarcode = code });
        await db.SaveChangesAsync();
        return (product.Id, variant.Id);
    }

    // An accepted item queues the part it picked: the price alone, the stock alone, or both when neither is named.
    [PostgreSqlFact]
    public async Task An_accepted_price_inventory_item_queues_the_part_it_picked_with_that_cards_price_and_stock()
    {
        var (connection, _, _) = await SeedAsync("AC");
        var priceOnly = await SeedSendableCardAsync(connection);
        var stockOnly = await SeedSendableCardAsync(connection);
        var both = await SeedSendableCardAsync(connection);
        // The fixture's host has external writes off; a send is only accepted with them on.
        using WebApplicationFactory<SessionAuthMiddleware> host = fixture.Host!.WithWebHostBuilder(builder => builder.UseSetting("FeatureFlags:ExternalWrites", "true"));
        using var client = host.CreateClient();
        var csrf = await fixture.Host.CsrfAsync(client);
        using var signIn = await client.SendAsync(ApiTestHost.Json(HttpMethod.Post, "/api/v1/auth/login", csrf, new { email = fixture.Email(MembershipRole.Operations), password = ApiEndToEndFixture.Password }));
        Assert.Equal(HttpStatusCode.OK, signIn.StatusCode);
        var items = new object[]
        {
            new { productId = priceOnly.Product, connectionId = connection, kind = "PRICE_INVENTORY", price = true, stock = false },
            new { productId = stockOnly.Product, connectionId = connection, kind = "PRICE_INVENTORY", price = false, stock = true },
            new { productId = both.Product, connectionId = connection, kind = "PRICE_INVENTORY" }
        };

        var (status, body) = await PostAsync(client, csrf, "/api/v1/products/bulk-update-jobs", new { items }, Guid.NewGuid().ToString());

        Assert.Equal(HttpStatusCode.OK, status);
        var answers = body.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal([202, 202, 202], answers.Select(answer => answer.GetProperty("status").GetInt32()));
        foreach (var (answer, card, holdPrice, holdStock) in new[] { (answers[0], priceOnly, false, true), (answers[1], stockOnly, true, false), (answers[2], both, false, false) })
        {
            await using var db = NewContext();
            var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == fixture.TenantId && x.Id == answer.GetProperty("jobId").GetGuid());
            Assert.Equal(MarketplaceJobTypes.PriceInventorySync, job.JobType);
            Assert.Equal(connection, job.ConnectionId);
            var payload = JsonSerializer.Deserialize<PriceInventoryJobPayload>(job.PayloadJson)!;
            Assert.Equal(card.Product, payload.ProductId);
            Assert.Equal((holdPrice, holdStock), (payload.HoldPrice, payload.HoldStock));
            var line = Assert.Single(payload.Lines);
            Assert.Equal(card.Variant, line.VariantId);
            Assert.Equal((149.90m, 199.90m, 7m), (line.SalePrice, line.ListPrice, line.Quantity));
            // The request body carries only the picked part.
            var sent = JsonDocument.Parse(payload.PayloadJson).RootElement.GetProperty("items")[0];
            Assert.Equal(!holdPrice, sent.TryGetProperty("salePrice", out var salePrice));
            if (!holdPrice) Assert.Equal(149.90m, salePrice.GetDecimal());
            Assert.Equal(!holdStock, sent.TryGetProperty("quantity", out var quantity));
            if (!holdStock) Assert.Equal(7m, quantity.GetDecimal());
        }
    }
}
