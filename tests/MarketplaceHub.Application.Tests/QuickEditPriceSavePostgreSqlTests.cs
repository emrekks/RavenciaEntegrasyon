using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;
using static System.FormattableString;

namespace MarketplaceHub.Application.Tests;

// The products page's Toplu Düzenleme (quick edit) Kaydet of panel prices, through the real API pipeline on PostgreSQL
// (owner report 15 Dec 2026: 24 sale prices of an 8-colour × 6-size model took about 16 s to save). A panel price cell
// is the variant's default-price write followed by one offer write per marketplace that follows the panel price; a
// refused default price skips its followers, a refused follower leaves the rest of the cell saved. The class pins what
// such a save leaves: prices and versions, change-log, audit and outbox rows, and every queued marketplace send with
// its dedup key. Invented data, the fixture's own tenant.
[Collection("postgres-integration")]
public sealed class QuickEditPriceSavePostgreSqlTests(ApiEndToEndFixture fixture, Xunit.Abstractions.ITestOutputHelper output) : IClassFixture<ApiEndToEndFixture>
{
    private const string Reason = "Hızlı varyant fiyat düzenleme";
    private static readonly string[] Platforms = ["TRENDYOL", "HEPSIBURADA", "N11", "PAZARAMA", "PTTAVM", "SHOPIFY"];
    private const int Colours = 8;
    private const int Sizes = 6;

    private static AppDbContext NewContext() => TestDb.New(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")).Options);

    // One model: eight colour cards of six sizes, every size listed on every connection at the panel price it follows.
    internal sealed record World(Guid[] Connections, Guid[] Products, Guid[][] Variants, Dictionary<(int Variant, int Connection), Guid> Offers)
    {
        public IEnumerable<Guid> AllVariants => Variants.SelectMany(x => x);
        public int IndexOf(Guid variantId) => Array.IndexOf(AllVariants.ToArray(), variantId);
        public Guid Variant(int index) => AllVariants.ElementAt(index);
    }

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
                DisplayName = $"{platform} hızlı düzenleme testi",
                ExternalStoreId = $"qe{Guid.NewGuid():N}"[..16],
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

    private async Task<World> SeedWorldAsync(Guid[] connections, string code)
    {
        await using var db = NewContext();
        var now = DateTimeOffset.UtcNow;
        var products = new Guid[Colours];
        var variants = new Guid[Colours][];
        var offers = new Dictionary<(int, int), Guid>();
        for (var colour = 0; colour < Colours; colour++)
        {
            var product = new Product { Id = Guid.CreateVersion7(), TenantId = fixture.TenantId, Title = $"Ürün {code} renk {colour}", Description = "Hızlı düzenleme testi", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
            db.Products.Add(product);
            products[colour] = product.Id;
            variants[colour] = new Guid[Sizes];
            for (var size = 0; size < Sizes; size++)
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
                    offers[(colour * Sizes + size, c)] = offer.Id;
                }
            }
        }
        await db.SaveChangesAsync();
        return new(connections, products, variants, offers);
    }

    // What the window saves: 24 sale prices to 725 (the first three sizes of every colour), the list price kept. Cell 5's
    // variant was changed meanwhile (its default price is refused, its followers are not sent); in cell 7 the offer on the
    // fourth connection was (that follower alone is refused).
    internal sealed record Cell(int Variant, long VariantVersion, decimal ListPrice, decimal SalePrice, IReadOnlyList<(int Connection, long OfferVersion)> Followers);

    internal static IReadOnlyList<Cell> Cells(int connections, int sizesPerColour = 3, bool refusals = true) =>
        [.. Enumerable.Range(0, Colours).SelectMany(colour => Enumerable.Range(0, sizesPerColour).Select(size => colour * Sizes + size)).Select((variant, cell) =>
            new Cell(variant, refusals && cell == 5 ? 7 : 1, 900m, 725m, [.. Enumerable.Range(0, connections).Select(c => (c, refusals && cell == 7 && c == 3 ? 9L : 1L))]))];

    internal sealed record StepOutcome(string Step, int Status);

    private static object OfferBody(Guid variantId, decimal list, decimal sale) => new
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
        followsPanelPrice = true
    };

    private static HttpRequestMessage Versioned(HttpMethod method, string path, string csrf, object body, long version)
    {
        var request = ApiTestHost.Json(method, path, csrf, body);
        request.Headers.TryAddWithoutValidation("If-Match", $"\"v{version}\"");
        return request;
    }

    // Today's save: one request per write, in the window's order, each awaited before the next.
    private static async Task<(List<StepOutcome> Outcomes, int Requests)> SaveOneRequestPerWriteAsync(HttpClient client, string csrf, World world, IReadOnlyList<Cell> cells)
    {
        var outcomes = new List<StepOutcome>();
        var requests = 0;
        foreach (var cell in cells)
        {
            var variantId = world.Variant(cell.Variant);
            requests++;
            using var panel = await client.SendAsync(Versioned(HttpMethod.Patch, $"/api/v1/variants/{variantId:D}/default-prices", csrf, new { listPrice = cell.ListPrice, salePrice = cell.SalePrice, reason = Reason }, cell.VariantVersion));
            outcomes.Add(new($"panel:{cell.Variant}", (int)panel.StatusCode));
            if (!panel.IsSuccessStatusCode) continue;
            foreach (var (connection, version) in cell.Followers)
            {
                requests++;
                using var offer = await client.SendAsync(Versioned(HttpMethod.Patch, $"/api/v1/channel-offers/{world.Offers[(cell.Variant, connection)]:D}", csrf, OfferBody(variantId, cell.ListPrice, cell.SalePrice), version));
                outcomes.Add(new($"offer:{cell.Variant}:{connection}", (int)offer.StatusCode));
            }
        }
        return (outcomes, requests);
    }

    private static object BatchBody(World world, IReadOnlyList<Cell> cells) => new
    {
        cells = cells.Select(cell => new
        {
            variantPrice = new { variantId = world.Variant(cell.Variant), expectedVersion = cell.VariantVersion, listPrice = cell.ListPrice, salePrice = cell.SalePrice, reason = Reason },
            offers = cell.Followers.Select(follower => new { offerId = world.Offers[(cell.Variant, follower.Connection)], expectedVersion = follower.OfferVersion, command = OfferBody(world.Variant(cell.Variant), cell.ListPrice, cell.SalePrice) })
        })
    };

    // The window's save now: every cell in one request, under one Idempotency-Key.
    private static async Task<(List<StepOutcome> Outcomes, string Body)> SaveInOneRequestAsync(HttpClient client, string csrf, World world, IReadOnlyList<Cell> cells, string key)
    {
        var request = ApiTestHost.Json(HttpMethod.Post, "/api/v1/variants/price-writes", csrf, BatchBody(world, cells));
        request.Headers.Add("Idempotency-Key", key);
        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        var outcomes = new List<StepOutcome>();
        foreach (var (cell, result) in cells.Zip(document.RootElement.GetProperty("cells").EnumerateArray()))
        {
            outcomes.Add(new($"panel:{cell.Variant}", result.GetProperty("variantPrice").GetProperty("status").GetInt32()));
            foreach (var (follower, offer) in cell.Followers.Zip(result.GetProperty("offers").EnumerateArray()))
                outcomes.Add(new($"offer:{cell.Variant}:{follower.Connection}", offer.GetProperty("status").GetInt32()));
        }
        return (outcomes, body);
    }

    // Everything the save left, with ids replaced by their place in the world (variant index, connection index), so two
    // worlds saved two ways compare equal when they were saved alike.
    internal static async Task<List<string>> SnapshotAsync(Guid tenantId, World world)
    {
        await using var db = NewContext();
        var variantIds = world.AllVariants.ToArray();
        var lines = new List<string>();
        var variants = await db.ProductVariants.AsNoTracking().Where(x => variantIds.Contains(x.Id)).ToListAsync();
        lines.AddRange(variants.Select(x => Invariant($"variant {world.IndexOf(x.Id)} list={x.DefaultListPrice:0.00} sale={x.DefaultSalePrice:0.00} v{x.Version}")).Order());
        var products = await db.Products.AsNoTracking().Where(x => world.Products.Contains(x.Id)).ToListAsync();
        lines.AddRange(products.Select(x => Invariant($"product {Array.IndexOf(world.Products, x.Id)} v{x.Version} list={x.DefaultListPrice} sale={x.DefaultSalePrice}")).Order());
        var offers = await db.ChannelOffers.AsNoTracking().Where(x => variantIds.Contains(x.VariantId)).ToListAsync();
        string Place(Guid variantId, Guid connectionId) => $"{world.IndexOf(variantId)}@{Array.IndexOf(world.Connections, connectionId)}";
        lines.AddRange(offers.Select(x => Invariant($"offer {Place(x.VariantId, x.ConnectionId)} list={x.ListPrice:0.00} sale={x.SalePrice:0.00} v{x.Version} p{x.PriceVersion} follows={x.FollowsPanelPrice} stockMark={x.LastStockProjectionVersion}")).Order());
        var offerIds = offers.ToDictionary(x => x.Id);
        var history = await db.ChannelPriceHistory.AsNoTracking().Where(x => offerIds.Keys.Contains(x.OfferId)).ToListAsync();
        lines.AddRange(history.Select(x => Invariant($"price-history {Place(offerIds[x.OfferId].VariantId, offerIds[x.OfferId].ConnectionId)} p{x.PriceVersion} list={x.ListPrice:0.00} sale={x.SalePrice:0.00} {x.Reason} {x.ActorSource.Split(':')[0]}")).Order());
        var changes = await db.ProductChangeEntries.AsNoTracking().Where(x => x.VariantId != null && variantIds.Contains(x.VariantId.Value)).ToListAsync();
        lines.AddRange(changes.Select(x => Invariant($"change {world.IndexOf(x.VariantId!.Value)} {x.Kind} {x.Field} {x.PreviousListPrice}/{x.PreviousSalePrice}->{x.NewListPrice}/{x.NewSalePrice} {x.Source}")).Order());
        var targets = variantIds.Select(x => x.ToString("D")).ToArray();
        var audits = await db.AuditLogs.AsNoTracking().Where(x => x.TenantId == tenantId && x.TargetId != null && targets.Contains(x.TargetId)).ToListAsync();
        lines.AddRange(audits.Select(x => Invariant($"audit {world.IndexOf(Guid.Parse(x.TargetId!))} {x.Action} {x.Reason?.Split(':')[0]}")).Order());
        var aggregates = variantIds.Concat(world.Products).Concat(offerIds.Keys).ToArray();
        var outbox = await db.IntegrationOutboxEvents.AsNoTracking().Where(x => x.TenantId == tenantId && x.AggregateId != null && aggregates.Contains(x.AggregateId.Value)).ToListAsync();
        string Aggregate(Guid id) => offerIds.TryGetValue(id, out var offer) ? $"offer {Place(offer.VariantId, offer.ConnectionId)}" : world.Products.Contains(id) ? $"product {Array.IndexOf(world.Products, id)}" : $"variant {world.IndexOf(id)}";
        lines.AddRange(outbox.Select(x => Invariant($"outbox {x.ResourceType} {x.OperationType} {x.AggregateType} {Aggregate(x.AggregateId!.Value)} v{x.AggregateVersion}")).Order());
        var jobs = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenantId && world.Connections.Contains(x.ConnectionId!.Value)).ToListAsync();
        foreach (var job in jobs.Where(x => variantIds.Any(id => x.PayloadJson.Contains(id.ToString("D"), StringComparison.Ordinal))).OrderBy(x => x.JobDedupKey, StringComparer.Ordinal))
        {
            using var payload = JsonDocument.Parse(job.PayloadJson);
            var variantId = payload.RootElement.GetProperty("variantId").GetGuid();
            var offer = offers.Single(x => x.VariantId == variantId && x.ConnectionId == job.ConnectionId);
            // The key and the source event are the ones the outbox's price-change rule gives this offer at its stored versions.
            var keyIsPriceChangeKey = job.JobDedupKey == StockProjectionOutboxPolicy.PriceChangeDedupKey(offer.ConnectionId, offer.VariantId, offer.PriceVersion, offer.Version);
            var sourceIsPriceEvent = payload.RootElement.GetProperty("sourceEventId").GetString() == $"price:{offer.Id:N}:p{offer.PriceVersion}";
            lines.Add(Invariant($"job {job.JobType} {Place(variantId, job.ConnectionId!.Value)} key-ok={keyIsPriceChangeKey} source-ok={sourceIsPriceEvent} {job.Status} prio={job.Priority} max={job.MaxAttempts}"));
        }
        return [.. lines.Order(StringComparer.Ordinal)];
    }

    // Characterisation (before the one-request save): what a 24-cell Kaydet over six following marketplaces leaves.
    [PostgreSqlFact]
    public async Task OneRequestPerWrite_SavesEveryCellAndQueuesOneSendPerRepricedOffer()
    {
        var connections = await SeedConnectionsAsync();
        var world = await SeedWorldAsync(connections, "QE-A");
        var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Operations);
        signIn.Dispose();
        var cells = Cells(connections.Length);

        var (outcomes, requests) = await SaveOneRequestPerWriteAsync(client, csrf, world, cells);

        // 24 default prices (one refused) and 23 × 6 followers (one refused): 162 requests, one after another.
        Assert.Equal(24 + 23 * 6, requests);
        Assert.Equal(["panel:8"], outcomes.Where(x => x.Status == 412 && x.Step.StartsWith("panel", StringComparison.Ordinal)).Select(x => x.Step));
        Assert.Equal(["offer:13:3"], outcomes.Where(x => x.Status == 412 && x.Step.StartsWith("offer", StringComparison.Ordinal)).Select(x => x.Step));
        Assert.All(outcomes.Where(x => x.Status != 412), x => Assert.Equal(200, x.Status));

        var snapshot = await SnapshotAsync(fixture.TenantId, world);
        Assert.Equal(23, snapshot.Count(x => x.StartsWith("variant ", StringComparison.Ordinal) && x.Contains("sale=725.00 v2", StringComparison.Ordinal)));
        Assert.Contains("variant 8 list=900.00 sale=800.00 v1", snapshot);
        // Every colour card's version moved once per saved size (three, the refused one's card two); no card price (several sizes).
        Assert.Equal(7, snapshot.Count(x => x.StartsWith("product ", StringComparison.Ordinal) && x.Contains(" v4 list= sale=", StringComparison.Ordinal)));
        Assert.Single(snapshot, x => x.StartsWith("product 1 v3 ", StringComparison.Ordinal));
        Assert.Equal(23 * 6 - 1, snapshot.Count(x => x.StartsWith("offer ", StringComparison.Ordinal) && x.Contains("sale=725.00 v2 p2 follows=True", StringComparison.Ordinal)));
        Assert.Equal(23 * 6 - 1, snapshot.Count(x => x.StartsWith("price-history ", StringComparison.Ordinal)));
        Assert.Equal(23, snapshot.Count(x => x.StartsWith("change ", StringComparison.Ordinal)));
        Assert.Equal(23, snapshot.Count(x => x.StartsWith("audit ", StringComparison.Ordinal) && x.Contains("VARIANT_DEFAULT_PRICE_CHANGED", StringComparison.Ordinal)));
        // The marketplace sends: one STOCK_PROJECTION_DISPATCH per repriced offer, keyed by the offer's price version.
        var jobs = snapshot.Where(x => x.StartsWith("job ", StringComparison.Ordinal)).ToList();
        Assert.Equal(23 * 6 - 1, jobs.Count);
        Assert.All(jobs, job => Assert.StartsWith($"job {MarketplaceJobTypes.StockProjectionDispatch} ", job));
        Assert.All(jobs, job => Assert.Contains("key-ok=True source-ok=True", job));
        Assert.DoesNotContain(jobs, job => job.Contains(" 8@", StringComparison.Ordinal) || job.Contains(" 13@3 ", StringComparison.Ordinal));
    }

    // The one-request save leaves exactly what one request per write leaves (same answers per write, same rows, the same
    // queued sends with the same keys), and a repeat under the same key replays the answer without writing again.
    [PostgreSqlFact]
    public async Task OneRequest_LeavesWhatOneRequestPerWriteLeaves()
    {
        var connections = await SeedConnectionsAsync();
        var perWrite = await SeedWorldAsync(connections, "QE-B");
        var batched = await SeedWorldAsync(connections, "QE-C");
        var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Operations);
        signIn.Dispose();
        var cells = Cells(connections.Length);

        var (expectedOutcomes, _) = await SaveOneRequestPerWriteAsync(client, csrf, perWrite, cells);
        var key = $"quick-edit-prices:{Guid.NewGuid():N}";
        var (outcomes, body) = await SaveInOneRequestAsync(client, csrf, batched, cells, key);

        Assert.Equal(expectedOutcomes, outcomes);
        var expected = await SnapshotAsync(fixture.TenantId, perWrite);
        var actual = await SnapshotAsync(fixture.TenantId, batched);
        Assert.Equal(expected, actual);
        Assert.Equal(23 * 6 - 1, actual.Count(x => x.StartsWith("job ", StringComparison.Ordinal)));

        var (replayed, replayBody) = await SaveInOneRequestAsync(client, csrf, batched, cells, key);
        Assert.Equal(outcomes, replayed);
        Assert.Equal(body, replayBody);
        Assert.Equal(actual, await SnapshotAsync(fixture.TenantId, batched));

        // A new key (the next Kaydet) runs every write again: the ones already applied are refused as changed meanwhile, none is
        // applied twice and no second send is queued.
        var (again, _) = await SaveInOneRequestAsync(client, csrf, batched, cells, $"quick-edit-prices:{Guid.NewGuid():N}");
        Assert.All(again.Where(x => x.Step != "offer:13:3"), x => Assert.Equal(412, x.Status));
        Assert.Equal(actual, await SnapshotAsync(fixture.TenantId, batched));
    }

    // One Kaydet both ways, 24 and 48 cells over six marketplaces: the same rows, in one request instead of seven a cell and with
    // fewer SQL commands (each request reads its session again). Counted, not timed.
    [PostgreSqlFact]
    public async Task OneRequest_SendsFewerSqlCommandsThanOneRequestPerWrite()
    {
        var connections = await SeedConnectionsAsync();
        var commands = new SqlCommandCounter();
        var (host, client, csrf) = await commands.SignInAsync(fixture, MembershipRole.Operations);
        using var _ = host;
        foreach (var sizes in new[] { 3, 6 })
        {
            var cells = Cells(connections.Length, sizes, refusals: false);
            var perWrite = await SeedWorldAsync(connections, $"QE-T{sizes}");
            var batched = await SeedWorldAsync(connections, $"QE-U{sizes}");
            commands.Take();
            var (_, requests) = await SaveOneRequestPerWriteAsync(client, csrf, perWrite, cells);
            var perWriteCommands = commands.Take();
            await SaveInOneRequestAsync(client, csrf, batched, cells, $"quick-edit-prices:{Guid.NewGuid():N}");
            var batchedCommands = commands.Take();
            output.WriteLine(Invariant($"{cells.Count} cells: {requests} requests {perWriteCommands} commands; one request {batchedCommands} commands"));
            Assert.Equal(cells.Count * 7, requests);
            // At least one command less for every request saved.
            Assert.True(batchedCommands < perWriteCommands, Invariant($"one request {batchedCommands} commands, {requests} requests {perWriteCommands}"));
            Assert.Equal(await SnapshotAsync(fixture.TenantId, perWrite), await SnapshotAsync(fixture.TenantId, batched));
        }
    }

    // The body is checked whole before any write runs: a missing cell or offer refuses the request and nothing is saved.
    [PostgreSqlFact]
    public async Task AMissingCellOrOffer_RefusesTheRequestBeforeAnyWrite()
    {
        var connections = await SeedConnectionsAsync();
        var world = await SeedWorldAsync(connections, "QE-N");
        var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Operations);
        signIn.Dispose();
        var before = await SnapshotAsync(fixture.TenantId, world);
        var cell = new { variantPrice = new { variantId = world.Variant(0), expectedVersion = 1, listPrice = 900m, salePrice = 725m, reason = Reason }, offers = new object?[] { new { offerId = world.Offers[(0, 0)], expectedVersion = 1, command = OfferBody(world.Variant(0), 900m, 725m) } } };
        foreach (var body in new object[] { new { cells = new object?[] { cell, null } }, new { cells = new object?[] { cell, new { variantPrice = (object?)null, offers = new object?[] { null } } } } })
        {
            var request = ApiTestHost.Json(HttpMethod.Post, "/api/v1/variants/price-writes", csrf, body);
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("INVALID_REQUEST_BODY", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        }
        Assert.Equal(before, await SnapshotAsync(fixture.TenantId, world));
    }

    // A write without a version answers as the single request without If-Match does (428), and nothing is saved by it.
    [PostgreSqlFact]
    public async Task AWriteWithoutAVersion_AnswersPreconditionRequired()
    {
        var connections = await SeedConnectionsAsync();
        var world = await SeedWorldAsync(connections, "QE-V");
        var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Operations);
        signIn.Dispose();
        var before = await SnapshotAsync(fixture.TenantId, world);
        var (outcomes, body) = await SaveInOneRequestAsync(client, csrf, world, [new Cell(0, 0, 900m, 725m, [])], $"quick-edit-prices:{Guid.NewGuid():N}");
        Assert.Equal([new StepOutcome("panel:0", 428)], outcomes);
        Assert.Contains("PRECONDITION_REQUIRED", body, StringComparison.Ordinal);
        Assert.Equal(before, await SnapshotAsync(fixture.TenantId, world));
    }

    // Another tenant's variant or offer named in the batch answers not found, as the single requests do, and stays untouched.
    [PostgreSqlFact]
    public async Task AnotherTenantsIds_AnswerNotFoundAndStayUntouched()
    {
        var now = DateTimeOffset.UtcNow;
        var other = new Tenant { Id = Guid.CreateVersion7(), Code = $"qe-other-{Guid.NewGuid():N}", DisplayName = "Başka kiracı", CreatedAt = now, UpdatedAt = now };
        var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = other.Id,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = "N11",
            Environment = "PRODUCTION",
            DisplayName = "Başka kiracı N11",
            ExternalStoreId = $"qo{Guid.NewGuid():N}"[..16],
            Status = "ACTIVE",
            ApiVersion = "V1",
            SettingsJson = "{\"ExternalWritesEnabled\":true}",
            Version = 1
        };
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = other.Id, Title = "Başka kiracı ürünü", Description = "Test", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        var sku = $"QO-{Guid.NewGuid():N}"[..20];
        var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = other.Id, ProductId = product.Id, Sku = sku, SkuNormalized = sku.ToUpperInvariant(), OptionSignature = "x", DefaultListPrice = 900m, DefaultSalePrice = 800m, CreatedAt = now, UpdatedAt = now };
        var offer = new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = other.Id, ConnectionId = connection.Id, VariantId = variant.Id, ListPrice = 900m, SalePrice = 800m, Currency = "TRY", VatRate = 20m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE", FollowsPanelPrice = true, PriceVersion = 1, Version = 1 };
        await using (var seed = NewContext())
        {
            seed.Tenants.Add(other);
            seed.PlatformConnections.Add(connection);
            seed.Products.Add(product);
            seed.ProductVariants.Add(variant);
            seed.ChannelOffers.Add(offer);
            await seed.SaveChangesAsync();
        }
        var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Operations);
        signIn.Dispose();

        using var singlePanel = await client.SendAsync(Versioned(HttpMethod.Patch, $"/api/v1/variants/{variant.Id:D}/default-prices", csrf, new { listPrice = 900m, salePrice = 725m, reason = Reason }, 1));
        using var singleOffer = await client.SendAsync(Versioned(HttpMethod.Patch, $"/api/v1/channel-offers/{offer.Id:D}", csrf, OfferBody(variant.Id, 900m, 725m), 1));
        var singlePanelCode = (await singlePanel.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString();
        var singleOfferCode = (await singleOffer.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString();
        var request = ApiTestHost.Json(HttpMethod.Post, "/api/v1/variants/price-writes", csrf, new
        {
            cells = new object[]
            {
                new { variantPrice = new { variantId = variant.Id, expectedVersion = 1, listPrice = 900m, salePrice = 725m, reason = Reason }, offers = Array.Empty<object>() },
                new { variantPrice = (object?)null, offers = new[] { new { offerId = offer.Id, expectedVersion = 1, command = OfferBody(variant.Id, 900m, 725m) } } }
            }
        });
        request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var answer = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("cells");
        var panel = answer[0].GetProperty("variantPrice");
        var written = answer[1].GetProperty("offers")[0];
        Assert.Equal(((int)singlePanel.StatusCode, singlePanelCode), (panel.GetProperty("status").GetInt32(), panel.GetProperty("code").GetString()));
        Assert.Equal(((int)singleOffer.StatusCode, singleOfferCode), (written.GetProperty("status").GetInt32(), written.GetProperty("code").GetString()));
        Assert.Equal(404, panel.GetProperty("status").GetInt32());
        Assert.Equal(404, written.GetProperty("status").GetInt32());

        await using var db = NewContext();
        var storedVariant = await db.ProductVariants.AsNoTracking().SingleAsync(x => x.Id == variant.Id);
        var storedOffer = await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.Id == offer.Id);
        Assert.Equal((800m, 1L), (storedVariant.DefaultSalePrice!.Value, storedVariant.Version));
        Assert.Equal((800m, 1L, 1L), (storedOffer.SalePrice, storedOffer.Version, storedOffer.PriceVersion));
        Assert.False(await db.IntegrationJobs.AnyAsync(x => x.TenantId == other.Id));
    }

    // Satış ve Liste Fiyatı (owner, 15 Dec 2026): both prices of a variant go in its one panel write and each following offer's
    // one write, so changing both queues exactly as many sends as changing one (one per changed offer), each offer sent once
    // at its final pair of prices.
    [PostgreSqlFact]
    public async Task BothPricesInOneCell_QueueOneSendPerOfferCarryingBoth()
    {
        var connections = await SeedConnectionsAsync();
        var saleOnly = await SeedWorldAsync(connections, "QE-S");
        var both = await SeedWorldAsync(connections, "QE-L");
        var (client, csrf, signIn) = await fixture.SignInAsync(MembershipRole.Operations);
        signIn.Dispose();
        var saleCells = Cells(connections.Length, refusals: false);
        var bothCells = saleCells.Select(cell => cell with { ListPrice = 950m }).ToList();

        var (saleOutcomes, _) = await SaveInOneRequestAsync(client, csrf, saleOnly, saleCells, $"quick-edit-prices:{Guid.NewGuid():N}");
        var (bothOutcomes, _) = await SaveInOneRequestAsync(client, csrf, both, bothCells, $"quick-edit-prices:{Guid.NewGuid():N}");
        Assert.All(saleOutcomes.Concat(bothOutcomes), x => Assert.Equal(200, x.Status));

        var saleSnapshot = await SnapshotAsync(fixture.TenantId, saleOnly);
        var bothSnapshot = await SnapshotAsync(fixture.TenantId, both);
        var saleJobs = saleSnapshot.Where(x => x.StartsWith("job ", StringComparison.Ordinal)).ToList();
        var bothJobs = bothSnapshot.Where(x => x.StartsWith("job ", StringComparison.Ordinal)).ToList();
        Assert.Equal(24 * 6, bothJobs.Count);
        Assert.Equal(saleJobs, bothJobs);
        Assert.Equal(24 * 6, bothSnapshot.Count(x => x.StartsWith("offer ", StringComparison.Ordinal) && x.Contains("list=950.00 sale=725.00 v2 p2", StringComparison.Ordinal)));
        Assert.Equal(24 * 6, bothSnapshot.Count(x => x.StartsWith("price-history ", StringComparison.Ordinal) && x.Contains("p2 list=950.00 sale=725.00", StringComparison.Ordinal)));
        Assert.Equal(24, bothSnapshot.Count(x => x.StartsWith("variant ", StringComparison.Ordinal) && x.Contains("list=950.00 sale=725.00 v2", StringComparison.Ordinal)));
        Assert.Equal(24, bothSnapshot.Count(x => x.StartsWith("change ", StringComparison.Ordinal)));
        Assert.Equal(24, bothSnapshot.Count(x => x.StartsWith("change ", StringComparison.Ordinal) && System.Text.RegularExpressions.Regex.IsMatch(x, @"900(\.0+)?/800(\.0+)?->950(\.0+)?/725(\.0+)? ")));
    }
}
