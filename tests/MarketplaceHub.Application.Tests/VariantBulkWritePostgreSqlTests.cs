using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static System.FormattableString;
using World = MarketplaceHub.Application.Tests.QuickEditPriceSavePostgreSqlTests.World;

namespace MarketplaceHub.Application.Tests;

// POST /variants/bulk-writes through the real API pipeline on PostgreSQL (owner report 19 Dec 2026: the Toplu Düzenleme
// Kaydet of one model's panel price, 511 variants over six following marketplaces, took 70 s in 11 requests of 50 cells).
// The bulk write must leave exactly what the per-write path leaves: prices and versions, change-log and audit rows, every
// queued marketplace send with its dedup key, and the same answer per write (version refusals included). The data-change
// outbox announces each card once a save instead of once a write; it is compared by aggregate at its last version.
// Invented data, the fixture's own tenant.
[Collection("postgres-integration")]
public sealed partial class VariantBulkWritePostgreSqlTests(ApiEndToEndFixture fixture, Xunit.Abstractions.ITestOutputHelper output) : IClassFixture<ApiEndToEndFixture>
{
    private const string Reason = "Hızlı varyant fiyat düzenleme";
    private const string StockReason = "Hızlı varyant stok düzenleme";
    private static readonly string[] Platforms = ["TRENDYOL", "HEPSIBURADA", "N11", "PAZARAMA", "PTTAVM", "SHOPIFY"];

    private static AppDbContext NewContext() => TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")).Options);

    private async Task<Guid[]> SeedConnectionsAsync()
    {
        await using var db = NewContext();
        var ids = new List<Guid>();
        foreach (var platform in Platforms)
        {
            var connection = new PlatformConnection
            {
                Id = Guid.CreateVersion7(),
                TenantId = fixture.TenantId,
                PublicId = Guid.CreateVersion7(),
                PlatformCode = platform,
                Environment = "PRODUCTION",
                DisplayName = $"{platform} toplu yazım testi",
                ExternalStoreId = $"vb{Guid.NewGuid():N}"[..16],
                Status = "ACTIVE",
                ApiVersion = "V1",
                SettingsJson = "{\"ExternalWritesEnabled\":true}",
                Version = 1
            };
            db.PlatformConnections.Add(connection);
            foreach (var resourceType in new[] { MarketplaceExternalWritePolicies.Price, MarketplaceExternalWritePolicies.Stock })
                db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, ConnectionId = connection.Id, ResourceType = resourceType, IntervalSeconds = 0, Enabled = true, Version = 1 });
            ids.Add(connection.Id);
        }
        await db.SaveChangesAsync();
        return [.. ids];
    }

    // One model of colours × sizes, every size listed on every connection at the panel price it follows (as MZ056 on live).
    private async Task<World> SeedWorldAsync(Guid[] connections, string code, int colours, int sizes)
    {
        await using var db = NewContext();
        var now = DateTimeOffset.UtcNow;
        var products = new Guid[colours];
        var variants = new Guid[colours][];
        var offers = new Dictionary<(int, int), Guid>();
        for (var colour = 0; colour < colours; colour++)
        {
            var product = new Product { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, Title = $"Ürün {code} renk {colour}", Description = "Toplu yazım testi", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
            db.Products.Add(product);
            products[colour] = product.Id;
            variants[colour] = new Guid[sizes];
            for (var size = 0; size < sizes; size++)
            {
                var sku = $"{code}-{colour}-{size}-{Guid.NewGuid():N}"[..24];
                var barcode = $"869{Guid.NewGuid().ToString("N")[..10]}";
                var variant = new ProductVariant
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = fixture.TenantId,
                    ProductId = product.Id,
                    Sku = sku,
                    SkuNormalized = sku.ToUpperInvariant(),
                    Barcode = barcode,
                    BarcodeNormalized = barcode.ToUpperInvariant(),
                    OptionSignature = $"{colour}-{size}",
                    DefaultListPrice = 900m,
                    DefaultSalePrice = 800m,
                    CreatedAt = now,
                    UpdatedAt = now
                };
                db.ProductVariants.Add(variant);
                db.InventoryItems.Add(new InventoryItem { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 5m, Available = 5m, ProjectionVersion = 1, Version = 1 });
                variants[colour][size] = variant.Id;
                for (var c = 0; c < connections.Length; c++)
                {
                    var offer = new ChannelOffer
                    {
                        Id = Guid.CreateVersion7(),
                        TenantId = fixture.TenantId,
                        ConnectionId = connections[c],
                        VariantId = variant.Id,
                        ListPrice = 900m,
                        SalePrice = 800m,
                        Currency = "TRY",
                        VatRate = 20m,
                        VatInclusion = "INCLUDED",
                        RoundingMode = "HALF_EVEN",
                        Status = "ACTIVE",
                        FollowsPanelPrice = true,
                        PriceVersion = 1,
                        Version = 1
                    };
                    db.ChannelOffers.Add(offer);
                    offers[(colour * sizes + size, c)] = offer.Id;
                }
            }
        }
        await db.SaveChangesAsync();
        return new(connections, products, variants, offers);
    }

    // The window's Değeri Yaz 925 / 925 over every variant. stale: variants changed meanwhile (their panel price is refused, their
    // followers not sent); staleOffers: offers changed meanwhile (that follower alone is refused).
    private sealed record Cell(int Variant, long VariantVersion, decimal ListPrice, decimal SalePrice, IReadOnlyList<(int Connection, long OfferVersion)> Followers);

    private static List<Cell> Cells(World world, IReadOnlySet<int>? stale = null, IReadOnlySet<(int, int)>? staleOffers = null) =>
        [.. Enumerable.Range(0, world.AllVariants.Count()).Select(variant => new Cell(variant, stale?.Contains(variant) == true ? 7 : 1, 925m, 925m,
            [.. Enumerable.Range(0, world.Connections.Length).Select(c => (c, staleOffers?.Contains((variant, c)) == true ? 9L : 1L))]))];

    private static object OfferBody(Guid variantId, decimal list, decimal sale, bool follows = true) => new
    {
        connectionId = "",
        variantId,
        listPrice = list,
        salePrice = sale,
        currency = "TRY",
        vatRate = 20m,
        vatInclusion = "INCLUDED",
        roundingMode = "HALF_EVEN",
        safetyStock = 0m,
        status = "ACTIVE",
        reason = Reason,
        followsPanelPrice = follows
    };

    private sealed record StepOutcome(string Step, int Status);

    // The save of before: POST /variants/price-writes, 50 cells a request (the window's priceWritesCellLimit), one after another.
    private static async Task<(List<StepOutcome> Outcomes, int Requests)> SaveThroughPriceWritesAsync(HttpClient client, string csrf, World world, IReadOnlyList<Cell> cells)
    {
        var outcomes = new List<StepOutcome>();
        var requests = 0;
        foreach (var chunk in cells.Chunk(50))
        {
            requests++;
            var request = ApiTestHost.Json(HttpMethod.Post, "/api/v1/variants/price-writes", csrf, new
            {
                cells = chunk.Select(cell => new
                {
                    variantPrice = new { variantId = world.Variant(cell.Variant), expectedVersion = cell.VariantVersion, listPrice = cell.ListPrice, salePrice = cell.SalePrice, reason = Reason },
                    offers = cell.Followers.Select(follower => new { offerId = world.Offers[(cell.Variant, follower.Connection)], expectedVersion = follower.OfferVersion, command = OfferBody(world.Variant(cell.Variant), cell.ListPrice, cell.SalePrice) })
                })
            });
            request.Headers.Add("Idempotency-Key", $"quick-edit-prices:{Guid.NewGuid():N}");
            using var response = await client.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, body);
            using var document = JsonDocument.Parse(body);
            foreach (var (cell, result) in chunk.Zip(document.RootElement.GetProperty("cells").EnumerateArray()))
            {
                outcomes.Add(new($"panel:{cell.Variant}", result.GetProperty("variantPrice").GetProperty("status").GetInt32()));
                foreach (var (follower, offer) in cell.Followers.Zip(result.GetProperty("offers").EnumerateArray()))
                    outcomes.Add(new($"offer:{cell.Variant}:{follower.Connection}", offer.GetProperty("status").GetInt32()));
            }
        }
        return (outcomes, requests);
    }

    private static object BulkRows(World world, IReadOnlyList<Cell> cells) => new
    {
        reason = Reason,
        rows = cells.Select(cell => new
        {
            variantId = world.Variant(cell.Variant),
            panelPrice = new { expectedVersion = cell.VariantVersion, listPrice = cell.ListPrice, salePrice = cell.SalePrice },
            offers = cell.Followers.Select(follower => new { offerId = world.Offers[(cell.Variant, follower.Connection)], expectedVersion = follower.OfferVersion, command = OfferBody(world.Variant(cell.Variant), cell.ListPrice, cell.SalePrice) })
        })
    };

    private static async Task<(JsonElement Rows, string Body)> PostBulkAsync(HttpClient client, string csrf, object body, string key)
    {
        var request = ApiTestHost.Json(HttpMethod.Post, "/api/v1/variants/bulk-writes", csrf, body);
        request.Headers.Add("Idempotency-Key", key);
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        using var document = JsonDocument.Parse(text);
        return (document.RootElement.GetProperty("rows").Clone(), text);
    }

    // The new save: every cell in one request.
    private static async Task<(List<StepOutcome> Outcomes, string Body)> SaveThroughBulkWritesAsync(HttpClient client, string csrf, World world, IReadOnlyList<Cell> cells, string key)
    {
        var (rows, body) = await PostBulkAsync(client, csrf, BulkRows(world, cells), key);
        var outcomes = new List<StepOutcome>();
        foreach (var (cell, row) in cells.Zip(rows.EnumerateArray()))
        {
            outcomes.Add(new($"panel:{cell.Variant}", row.GetProperty("panelPrice").GetProperty("status").GetInt32()));
            foreach (var (follower, offer) in cell.Followers.Zip(row.GetProperty("offers").EnumerateArray()))
                outcomes.Add(new($"offer:{cell.Variant}:{follower.Connection}", offer.GetProperty("status").GetInt32()));
        }
        return (outcomes, body);
    }

    // The save's rows (QuickEditPriceSavePostgreSqlTests.SnapshotAsync) with the data-change outbox read per aggregate at its
    // last version: one save of many writes announces a card once, the per-write path once per write.
    private static async Task<List<string>> SnapshotAsync(Guid tenantId, World world)
    {
        var lines = await QuickEditPriceSavePostgreSqlTests.SnapshotAsync(tenantId, world);
        var outbox = lines.Where(line => line.StartsWith("outbox ", StringComparison.Ordinal))
            .Select(line => Regex.Match(line, "^(?<head>.*) v(?<version>[0-9]*)$"))
            .GroupBy(match => match.Groups["head"].Value)
            .Select(group => $"{group.Key} v{group.Max(match => long.TryParse(match.Groups["version"].Value, out var version) ? version : 0)}");
        return [.. lines.Where(line => !line.StartsWith("outbox ", StringComparison.Ordinal)).Concat(outbox).Order(StringComparer.Ordinal)];
    }

    // 20 colours × 19 sizes (380 variants, more than MZ056's 363) at 925 / 925 over six following marketplaces: 2.660 writes.
    // Three variants were changed meanwhile and two offers: the answers, rows and queued sends equal the 50-cell path's, the
    // bulk write sends fewer SQL commands than it has variants (nothing is read or saved per variant), and a repeat under the same key replays the answer without writing again.
    [PostgreSqlFact]
    public async Task ThreeHundredEightyVariants_LeaveWhatThePerWritePathLeaves_WithoutACommandPerVariant()
    {
        var connections = await SeedConnectionsAsync();
        var perWrite = await SeedWorldAsync(connections, "VB-A", 20, 19);
        var bulk = await SeedWorldAsync(connections, "VB-B", 20, 19);
        var commands = new SqlCommandCounter();
        var (host, client, csrf) = await commands.SignInAsync(fixture, MembershipRole.Operations);
        using var _ = host;
        var stale = new HashSet<int> { 7, 150, 379 };
        var staleOffers = new HashSet<(int, int)> { (20, 3), (200, 5) };
        var cells = Cells(perWrite, stale, staleOffers);

        commands.Take();
        var (expectedOutcomes, requests) = await SaveThroughPriceWritesAsync(client, csrf, perWrite, cells);
        var perWriteCommands = commands.Take();
        var key = $"bulk-writes:{Guid.NewGuid():N}";
        var (outcomes, body) = await SaveThroughBulkWritesAsync(client, csrf, bulk, cells, key);
        var bulkCommands = commands.Take();
        output.WriteLine(Invariant($"{cells.Count} variants, {cells.Count * 7} writes: price-writes {requests} requests {perWriteCommands} commands; bulk-writes 1 request {bulkCommands} commands"));

        Assert.Equal(8, requests);
        Assert.Equal(expectedOutcomes, outcomes);
        Assert.Equal(["panel:150", "panel:379", "panel:7"], outcomes.Where(x => x.Status == 412 && x.Step.StartsWith("panel", StringComparison.Ordinal)).Select(x => x.Step).Order(StringComparer.Ordinal));
        Assert.Equal(["offer:200:5", "offer:20:3"], outcomes.Where(x => x.Status == 412 && x.Step.StartsWith("offer", StringComparison.Ordinal)).Select(x => x.Step).Order(StringComparer.Ordinal));
        Assert.All(outcomes.Where(x => x.Status != 412), x => Assert.Equal(200, x.Status));
        var expected = await SnapshotAsync(fixture.TenantId, perWrite);
        var actual = await SnapshotAsync(fixture.TenantId, bulk);
        Assert.Equal(expected, actual);
        Assert.Equal(377, actual.Count(x => x.StartsWith("variant ", StringComparison.Ordinal) && x.Contains("list=925.00 sale=925.00 v2", StringComparison.Ordinal)));
        Assert.Equal(377 * 6 - 2, actual.Count(x => x.StartsWith("price-history ", StringComparison.Ordinal)));
        Assert.Equal(377 * 6 - 2, actual.Count(x => x.StartsWith($"job {MarketplaceJobTypes.StockProjectionDispatch} ", StringComparison.Ordinal) && x.Contains("key-ok=True source-ok=True", StringComparison.Ordinal)));
        Assert.Equal(377, actual.Count(x => x.StartsWith("change ", StringComparison.Ordinal)));
        Assert.Equal(377, actual.Count(x => x.StartsWith("audit ", StringComparison.Ordinal)));
        Assert.True(bulkCommands < cells.Count, Invariant($"bulk {bulkCommands} commands for {cells.Count} variants, per write {perWriteCommands}"));

        var (replayed, replayBody) = await SaveThroughBulkWritesAsync(client, csrf, bulk, cells, key);
        Assert.Equal(outcomes, replayed);
        Assert.Equal(body, replayBody);
        Assert.Equal(actual, await SnapshotAsync(fixture.TenantId, bulk));

        // The next Kaydet (a new key) runs every write again: those applied are refused as changed meanwhile, none is applied
        // twice and no second send is queued.
        var (again, _) = await SaveThroughBulkWritesAsync(client, csrf, bulk, cells, $"bulk-writes:{Guid.NewGuid():N}");
        Assert.All(again.Where(x => x.Step is not ("offer:20:3" or "offer:200:5")), x => Assert.Equal(412, x.Status));
        Assert.Equal(actual, await SnapshotAsync(fixture.TenantId, bulk));
    }

    // 1.020 variants (60 colours × 17 sizes) over six marketplaces, 7.140 writes in the window's requests of 500 variants (the
    // request limit, VariantBulkWriteService.MaxWrites): the time a very large Toplu Düzenleme Kaydet takes now (printed), every
    // write saved and sent once.
    [PostgreSqlFact]
    public async Task AThousandVariants_AreWrittenInThreeRequests()
    {
        var connections = await SeedConnectionsAsync();
        var world = await SeedWorldAsync(connections, "VB-K", 60, 17);
        var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Operations);
        signIn.Dispose();
        var cells = Cells(world);
        var clock = Stopwatch.StartNew();
        var outcomes = new List<StepOutcome>();
        foreach (var chunk in cells.Chunk(VariantBulkWriteService.MaxWrites / 7))
            outcomes.AddRange((await SaveThroughBulkWritesAsync(client, csrf, world, chunk, $"bulk-writes:{Guid.NewGuid():N}")).Outcomes);
        output.WriteLine(Invariant($"{cells.Count} variants, {cells.Count * 7} writes: bulk-writes {cells.Chunk(VariantBulkWriteService.MaxWrites / 7).Count()} requests {clock.Elapsed.TotalMilliseconds:0} ms"));
        Assert.Equal(cells.Count * 7, outcomes.Count);
        Assert.All(outcomes, x => Assert.Equal(200, x.Status));
        var snapshot = await SnapshotAsync(fixture.TenantId, world);
        Assert.Equal(cells.Count * 6, snapshot.Count(x => x.StartsWith($"job {MarketplaceJobTypes.StockProjectionDispatch} ", StringComparison.Ordinal) && x.Contains("key-ok=True source-ok=True", StringComparison.Ordinal)));
    }

    // Partial outcome: each write stands or falls alone, as before. A refused price (sale 0), a variant of another
    // card named for an offer, an offer at a stale version and a missing version are answered with the single request's code;
    // every other write of the request is saved.
    [PostgreSqlFact]
    public async Task RefusedWrites_LeaveTheOthersSaved()
    {
        var connections = await SeedConnectionsAsync();
        var world = await SeedWorldAsync(connections, "VB-P", 2, 3);
        var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Operations);
        signIn.Dispose();
        object Offer(int variant, int connection, long version = 1, decimal sale = 925m) => new { offerId = world.Offers[(variant, connection)], expectedVersion = version, command = OfferBody(world.Variant(variant), 925m, sale, follows: sale > 0m) };
        var body = new
        {
            reason = Reason,
            rows = new object[]
            {
                new { variantId = world.Variant(0), panelPrice = new { expectedVersion = 1, listPrice = 925m, salePrice = 925m }, offers = new[] { Offer(0, 0), Offer(0, 1, version: 4) } },
                new { variantId = world.Variant(1), panelPrice = new { expectedVersion = 1, listPrice = 925m, salePrice = 0m }, offers = new[] { Offer(1, 0) } },
                new { variantId = world.Variant(2), panelPrice = (object?)null, offers = new[] { Offer(3, 0), Offer(2, 0), Offer(2, 1, sale: 0m) } },
                new { variantId = world.Variant(4), panelPrice = new { expectedVersion = 0, listPrice = 925m, salePrice = 925m }, offers = new[] { Offer(4, 0) } },
                new { variantId = world.Variant(5), panelPrice = new { expectedVersion = 1, listPrice = 925m, salePrice = 925m }, offers = new[] { Offer(5, 2) } }
            }
        };
        var (rows, _) = await PostBulkAsync(client, csrf, body, $"bulk-writes:{Guid.NewGuid():N}");
        string Code(JsonElement result) => $"{result.GetProperty("status").GetInt32()}:{(result.GetProperty("code").ValueKind == JsonValueKind.String ? result.GetProperty("code").GetString() : "")}";
        Assert.Equal("200:", Code(rows[0].GetProperty("panelPrice")));
        Assert.Equal(["200:", "412:CONCURRENCY_CONFLICT"], rows[0].GetProperty("offers").EnumerateArray().Select(Code));
        Assert.Equal("422:VALIDATION_FAILED", Code(rows[1].GetProperty("panelPrice")));
        Assert.Empty(rows[1].GetProperty("offers").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, rows[2].GetProperty("panelPrice").ValueKind);
        Assert.Equal(["404:RESOURCE_NOT_FOUND", "200:", "422:VALIDATION_FAILED"], rows[2].GetProperty("offers").EnumerateArray().Select(Code));
        // The refused one asked for Özel Fiyat without an amount (sale 0, followsPanelPrice false).
        Assert.Equal("428:PRECONDITION_REQUIRED", Code(rows[3].GetProperty("panelPrice")));
        Assert.Empty(rows[3].GetProperty("offers").EnumerateArray());
        Assert.Equal("200:", Code(rows[4].GetProperty("panelPrice")));
        Assert.Equal(["200:"], rows[4].GetProperty("offers").EnumerateArray().Select(Code));

        var snapshot = await SnapshotAsync(fixture.TenantId, world);
        Assert.Equal(["variant 0 list=925.00 sale=925.00 v2", "variant 1 list=900.00 sale=800.00 v1", "variant 2 list=900.00 sale=800.00 v1", "variant 3 list=900.00 sale=800.00 v1", "variant 4 list=900.00 sale=800.00 v1", "variant 5 list=925.00 sale=925.00 v2"],
            snapshot.Where(x => x.StartsWith("variant ", StringComparison.Ordinal)));
        Assert.Equal(["offer 0@0 ", "offer 2@0 ", "offer 5@2 "], snapshot.Where(x => x.StartsWith("offer ", StringComparison.Ordinal) && x.Contains("sale=925.00 v2 p2", StringComparison.Ordinal)).Select(x => x[..10]));
        Assert.Equal(3, snapshot.Count(x => x.StartsWith("job ", StringComparison.Ordinal)));
    }

    // The body is checked whole before any write: a missing row, offer or command, an empty row or a row without a variant
    // refuses the request and nothing is saved.
    [PostgreSqlFact]
    public async Task AMalformedBody_IsRefusedBeforeAnyWrite()
    {
        var connections = await SeedConnectionsAsync();
        var world = await SeedWorldAsync(connections, "VB-N", 1, 2);
        var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Operations);
        signIn.Dispose();
        var before = await SnapshotAsync(fixture.TenantId, world);
        var good = new { variantId = world.Variant(0), panelPrice = new { expectedVersion = 1, listPrice = 925m, salePrice = 925m }, offers = Array.Empty<object>() };
        foreach (var (body, status, code) in new (object, HttpStatusCode, string)[]
        {
            (new { reason = Reason, rows = new object?[] { good, null } }, HttpStatusCode.BadRequest, "INVALID_REQUEST_BODY"),
            (new { reason = Reason, rows = new object?[] { good, new { variantId = world.Variant(1), offers = new object?[] { null } } } }, HttpStatusCode.BadRequest, "INVALID_REQUEST_BODY"),
            (new { reason = Reason, rows = new object?[] { good, new { variantId = Guid.Empty, panelPrice = new { expectedVersion = 1, listPrice = 925m, salePrice = 925m } } } }, HttpStatusCode.BadRequest, "INVALID_REQUEST_BODY"),
            (new { reason = Reason, rows = new object?[] { good, new { variantId = world.Variant(1) } } }, HttpStatusCode.UnprocessableEntity, "VALIDATION_FAILED"),
            (new { reason = Reason, rows = Array.Empty<object>() }, HttpStatusCode.UnprocessableEntity, "VALIDATION_FAILED"),
            // Over the request limit (the window splits at the same one): refused whole.
            (new { reason = Reason, rows = Enumerable.Range(0, VariantBulkWriteService.MaxRows + 1).Select(index => new { variantId = world.Variant(index % 2), stock = new { onHand = 1m, expectedOnHand = 5m } }) },
                HttpStatusCode.UnprocessableEntity, "VALIDATION_FAILED")
        })
        {
            var request = ApiTestHost.Json(HttpMethod.Post, "/api/v1/variants/bulk-writes", csrf, body);
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            using var response = await client.SendAsync(request);
            Assert.Equal(status, response.StatusCode);
            Assert.Contains(code, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        Assert.Equal(before, await SnapshotAsync(fixture.TenantId, world));
    }

    // Stock rows: each the single write's compare-and-set (PUT /inventory/{variantId}/on-hand) against the on-hand the screen
    // read. The bulk write leaves the items, ledger rows and queued stock sends the single writes leave; a row whose stock
    // moved meanwhile is refused alone (409 STOCK_CHANGED); the same request again under its key writes nothing twice.
    [PostgreSqlFact]
    public async Task StockRows_LeaveWhatTheSingleStockWritesLeave()
    {
        var connections = await SeedConnectionsAsync();
        var single = await SeedWorldAsync(connections, "VB-S", 4, 5);
        var bulk = await SeedWorldAsync(connections, "VB-T", 4, 5);
        var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Operations);
        signIn.Dispose();
        // Every variant to 12 from the 5 read, but variant 6 was read as 4 (its stock moved since): refused, as the single write is.
        decimal Expected(int variant) => variant == 6 ? 4m : 5m;
        var singleStatuses = new List<int>();
        foreach (var variant in Enumerable.Range(0, 20))
        {
            var request = ApiTestHost.Json(HttpMethod.Put, $"/api/v1/inventory/{single.Variant(variant):D}/on-hand", csrf, new { onHand = 12m, expectedOnHand = Expected(variant), reason = StockReason, sourceEventId = Guid.NewGuid().ToString() });
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            using var response = await client.SendAsync(request);
            singleStatuses.Add((int)response.StatusCode);
        }
        var key = $"bulk-writes:{Guid.NewGuid():N}";
        var body = new { reason = StockReason, rows = Enumerable.Range(0, 20).Select(variant => new { variantId = bulk.Variant(variant), stock = new { onHand = 12m, expectedOnHand = Expected(variant) } }) };
        var (rows, answer) = await PostBulkAsync(client, csrf, body, key);
        Assert.Equal(singleStatuses, rows.EnumerateArray().Select(row => row.GetProperty("stock").GetProperty("status").GetInt32()));
        Assert.Equal("STOCK_CHANGED", rows[6].GetProperty("stock").GetProperty("code").GetString());
        Assert.Equal(await StockSnapshotAsync(single), await StockSnapshotAsync(bulk));

        var (_, replayed) = await PostBulkAsync(client, csrf, body, key);
        Assert.Equal(answer, replayed);
        var after = await StockSnapshotAsync(bulk);
        Assert.Equal(19, after.Count(x => x.StartsWith("ledger ", StringComparison.Ordinal)));
        // A new key runs the rows again: the stock is already 12, so nothing moves and nothing more is queued.
        var (again, _) = await PostBulkAsync(client, csrf, body, $"bulk-writes:{Guid.NewGuid():N}");
        Assert.All(again.EnumerateArray().Where((_, index) => index != 6), row => Assert.Equal(200, row.GetProperty("stock").GetProperty("status").GetInt32()));
        Assert.Equal(after, await StockSnapshotAsync(bulk));
    }

    // Scan 1 Jan 2027: stock rows cleared in Ayarlar > Veri made every stock typed afterwards "Kayıt bulunamadı". The typed stock opens the row
    // again, in the single write and in the bulk one; a variant that is no one's here still has nothing to write to.
    [PostgreSqlFact]
    public async Task AStockTypedForAVariantWithoutItsStockRow_OpensTheRow()
    {
        var world = await SeedWorldAsync(await SeedConnectionsAsync(), "VB-M", 1, 3);
        var ids = world.AllVariants.ToArray();
        await using (var db = NewContext()) Assert.Equal(3, await db.InventoryItems.Where(x => ids.Contains(x.VariantId)).ExecuteDeleteAsync());
        var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Operations);
        signIn.Dispose();
        async Task<int> Set(Guid variant, decimal onHand, decimal expected)
        {
            var request = ApiTestHost.Json(HttpMethod.Put, $"/api/v1/inventory/{variant:D}/on-hand", csrf, new { onHand, expectedOnHand = expected, reason = StockReason, sourceEventId = Guid.NewGuid().ToString() });
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            using var response = await client.SendAsync(request);
            return (int)response.StatusCode;
        }
        // Typed over a stock the screen read before: refused, and no row at 0 stays behind to be sent to the stores.
        Assert.Equal(409, await Set(ids[0], 7m, 5m));
        var (stale, _) = await PostBulkAsync(client, csrf, new { reason = StockReason, rows = new[] { new { variantId = ids[1], stock = new { onHand = 8m, expectedOnHand = 5m } } } }, $"bulk-writes:{Guid.NewGuid():N}");
        Assert.Equal(409, stale[0].GetProperty("stock").GetProperty("status").GetInt32());
        await using (var db = NewContext()) Assert.False(await db.InventoryItems.AnyAsync(x => ids.Contains(x.VariantId)));
        Assert.Equal((200, 404), (await Set(ids[0], 7m, 0m), await Set(Guid.NewGuid(), 7m, 0m)));
        var body = new { reason = StockReason, rows = new[] { new { variantId = ids[1], stock = new { onHand = 8m, expectedOnHand = 0m } }, new { variantId = ids[2], stock = new { onHand = 9m, expectedOnHand = 0m } } } };
        var (rows, _) = await PostBulkAsync(client, csrf, body, $"bulk-writes:{Guid.NewGuid():N}");
        Assert.All(rows.EnumerateArray(), row => Assert.Equal(200, row.GetProperty("stock").GetProperty("status").GetInt32()));

        await using var read = NewContext();
        var items = await read.InventoryItems.AsNoTracking().Where(x => ids.Contains(x.VariantId)).ToDictionaryAsync(x => x.VariantId);
        Assert.Equal([("MAIN", 7m), ("MAIN", 8m), ("MAIN", 9m)], ids.Select(id => (items[id].LocationCode, items[id].OnHand)));
        Assert.Equal(3, (await StockSnapshotAsync(world)).Count(x => x.StartsWith("ledger ", StringComparison.Ordinal)));
    }

    // Review of L43-2: 5 read, "take 1" gives 4, and an order brought the stock to 4 meanwhile. A count typed as 4 is there
    // already; the amount is not applied, so it is refused and counted again (3), in the bulk write and in the single one.
    [PostgreSqlFact]
    public async Task AnAmountTakenOff_IsRefused_WhenAnOrderBroughtTheStockToThatVeryNumber()
    {
        var world = await SeedWorldAsync(await SeedConnectionsAsync(), "VB-R", 1, 3);
        var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Operations);
        signIn.Dispose();
        async Task<string> Set(Guid variant, decimal onHand, decimal expected, bool relative)
        {
            var request = ApiTestHost.Json(HttpMethod.Put, $"/api/v1/inventory/{variant:D}/on-hand", csrf, new { onHand, expectedOnHand = expected, reason = StockReason, sourceEventId = Guid.NewGuid().ToString(), relative });
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            using var response = await client.SendAsync(request);
            return $"{(int)response.StatusCode} {(response.IsSuccessStatusCode ? "" : JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString())}".TrimEnd();
        }
        foreach (var variant in world.AllVariants) Assert.Equal("200", await Set(variant, 4m, 5m, relative: false));

        Assert.Equal("409 STOCK_CHANGED", await Set(world.Variant(0), 4m, 5m, relative: true));
        Assert.Equal("200", await Set(world.Variant(0), 4m, 5m, relative: false));
        Assert.Equal("200", await Set(world.Variant(0), 3m, 4m, relative: true));

        object Row(int variant, decimal onHand, decimal expected, bool relative) => new { variantId = world.Variant(variant), stock = new { onHand, expectedOnHand = expected, relative } };
        var (rows, _) = await PostBulkAsync(client, csrf, new { reason = StockReason, rows = new[] { Row(1, 4m, 5m, true), Row(2, 4m, 5m, false) } }, $"bulk-writes:{Guid.NewGuid():N}");
        Assert.Equal([409, 200], rows.EnumerateArray().Select(row => row.GetProperty("stock").GetProperty("status").GetInt32()));
        Assert.Equal("STOCK_CHANGED", rows[0].GetProperty("stock").GetProperty("code").GetString());
        // The same amount sent again under its key after it was written is that write's answer, never a refusal.
        var again = new { reason = StockReason, rows = new[] { Row(1, 3m, 4m, true) } };
        var key = $"bulk-writes:{Guid.NewGuid():N}";
        foreach (var _attempt in Enumerable.Range(0, 2))
        {
            var (written, _) = await PostBulkAsync(client, csrf, again, key);
            Assert.Equal(200, written[0].GetProperty("stock").GetProperty("status").GetInt32());
        }
        await using var db = NewContext();
        var ids = world.AllVariants.ToArray();
        var stock = await db.InventoryItems.AsNoTracking().Where(x => ids.Contains(x.VariantId)).ToDictionaryAsync(x => x.VariantId, x => x.OnHand);
        Assert.Equal([3m, 3m, 4m], ids.Select(id => stock[id]));
    }

    private async Task<List<string>> StockSnapshotAsync(World world)
    {
        await using var db = NewContext();
        var variantIds = world.AllVariants.ToArray();
        var lines = new List<string>();
        var items = await db.InventoryItems.AsNoTracking().Where(x => variantIds.Contains(x.VariantId)).ToListAsync();
        lines.AddRange(items.Select(x => Invariant($"item {world.IndexOf(x.VariantId)} onHand={x.OnHand:0} available={x.Available:0} v{x.Version} p{x.ProjectionVersion}")));
        var itemIds = items.ToDictionary(x => x.Id, x => world.IndexOf(x.VariantId));
        var ledger = await db.StockLedgerEntries.AsNoTracking().Where(x => itemIds.Keys.Contains(x.InventoryItemId)).ToListAsync();
        lines.AddRange(ledger.Select(x => Invariant($"ledger {itemIds[x.InventoryItemId]} {x.MovementType} {x.QuantityDelta:0} {x.SourceType} {x.SourceId}")));
        var jobs = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == fixture.TenantId && world.Connections.Contains(x.ConnectionId!.Value)).ToListAsync();
        foreach (var job in jobs.Where(x => variantIds.Any(id => x.PayloadJson.Contains(id.ToString("D"), StringComparison.Ordinal))))
        {
            using var payload = JsonDocument.Parse(job.PayloadJson);
            var variant = world.IndexOf(payload.RootElement.GetProperty("variantId").GetGuid());
            var manual = payload.RootElement.GetProperty("sourceEventId").GetString()?.StartsWith("manual:", StringComparison.Ordinal) == true;
            lines.Add(Invariant($"job {job.JobType} {variant}@{Array.IndexOf(world.Connections, job.ConnectionId!.Value)} manual={manual} {job.Status} prio={job.Priority} max={job.MaxAttempts}"));
        }
        return [.. lines.Order(StringComparer.Ordinal)];
    }
}
