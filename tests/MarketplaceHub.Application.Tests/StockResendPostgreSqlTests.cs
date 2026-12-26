using System.Text.Json;
using System.Text.Json.Nodes;
using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Pazarama;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Live 30 Nov 2026: the owner switched the automatic price/stock writes on; the baseline marked every offer as sent at its
// current values without a request (AutomaticPriceStockWrites.MarkCurrentValuesSentAsync), so a marketplace that already
// held another stock kept it, and every send from the panel answered "nothing changed" (the composer builds only offers
// whose marks are not current). "Stok ve Fiyatı Yeniden Gönder" (StockResendPolicy) sends the panel stock of the
// chosen models again. All codes and quantities here are made up; nothing is sent to a marketplace.
[Collection("postgres-integration")]
public sealed class StockResendPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Model = "MZ040RCY";
    private const string OtherModel = "OTH001X";

    private sealed record ConnectionSpec(string Platform, string Status = "ACTIVE", bool Writes = true, bool AutomaticOpen = true);

    // The selected model: two colour cards of two sizes; another model of one card that is never selected.
    private sealed record Seed(Guid TenantId, Dictionary<string, Guid> Connections, Guid CardA, Guid CardB, Guid OtherCard, Dictionary<string, Guid> Variants)
    {
        public Guid[] ModelVariants => [Variants["A-S"], Variants["A-M"], Variants["B-S"], Variants["B-M"]];
    }

    // Panel stock as the window shows it: A-S has one on hand and one reserved (available 0, the oversell case), A-M keeps a
    // safety stock of 2 on every marketplace.
    private static readonly Dictionary<string, (decimal OnHand, decimal Reserved)> Stock = new()
    {
        ["A-S"] = (1, 1),
        ["A-M"] = (5, 0),
        ["B-S"] = (2, 0),
        ["B-M"] = (7, 0),
        ["C-S"] = (4, 0)
    };

    private static readonly Dictionary<string, decimal> Expected = new() { ["A-S"] = 0, ["A-M"] = 3, ["B-S"] = 2, ["B-M"] = 7 };

    private async Task<Seed> SeedAsync(params ConnectionSpec[] specs)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"resend-{Guid.NewGuid():N}"[..30], DisplayName = "resend", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connections = new Dictionary<string, Guid>();
        var variants = new Dictionary<string, Guid>();
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        var connectionRows = specs.Select(spec => new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = spec.Platform,
            Environment = "PRODUCTION",
            DisplayName = $"{spec.Platform} mağaza",
            ExternalStoreId = $"store-{Guid.NewGuid():N}"[..20],
            Status = spec.Status,
            ApiVersion = "V1",
            SettingsJson = spec.Writes ? "{\"ExternalWritesEnabled\":true}" : "{\"ExternalWritesEnabled\":false}",
            Version = 1
        }).ToList();
        db.PlatformConnections.AddRange(connectionRows);
        foreach (var (spec, connection) in specs.Zip(connectionRows))
        {
            connections[spec.Platform] = connection.Id;
            foreach (var policy in new[] { MarketplaceExternalWritePolicies.Price, MarketplaceExternalWritePolicies.Stock, MarketplaceExternalWritePolicies.Manual })
                db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = policy, IntervalSeconds = 0, Enabled = spec.AutomaticOpen || policy == MarketplaceExternalWritePolicies.Manual, UserDefined = true });
        }
        var number = 0;
        Guid Card(string letter, string modelCode)
        {
            var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = $"Kazak {letter}", Description = "Triko", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
            db.Products.Add(product);
            foreach (var (connectionSpec, connection) in specs.Zip(connectionRows).Where(x => x.First.Platform == "PTTAVM"))
                db.MarketplaceProductLinks.Add(new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ProductId = product.Id, ExternalId = $"ptt-{letter}", ExternalCode = modelCode });
            foreach (var size in letter == "C" ? new[] { "S" } : ["S", "M"])
            {
                var key = $"{letter}-{size}";
                var sku = $"{modelCode}-{letter}{size}";
                var barcode = $"86900000{++number:00000}";
                var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = sku, SkuNormalized = sku, Barcode = barcode, BarcodeNormalized = barcode, ModelCode = modelCode, OptionSignature = $"Renk={(letter == "A" ? "Siyah" : letter == "B" ? "Lacivert" : "Gri")}|Beden={size}", SortOrder = size == "S" ? 0 : 1, CreatedAt = now, UpdatedAt = now };
                variants[key] = variant.Id;
                db.ProductVariants.Add(variant);
                var (onHand, reserved) = Stock[key];
                db.InventoryItems.Add(new InventoryItem { Id = Guid.CreateVersion7(), TenantId = tenant.Id, VariantId = variant.Id, LocationCode = "MAIN", OnHand = onHand, Reserved = reserved, Available = onHand - reserved, ProjectionVersion = 3, Version = 1 });
                foreach (var (spec, connection) in specs.Zip(connectionRows))
                {
                    db.ChannelOffers.Add(new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = variant.Id, ListPrice = 600m, SalePrice = 500m, Currency = "TRY", VatRate = 10m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE", PriceVersion = 1, SafetyStock = key == "A-M" ? 2m : 0m, Version = 1 });
                    var externalId = spec.Platform switch { "HEPSIBURADA" => $"HBV{number:0000000}", "N11" => sku, "SHOPIFY" => $"7700{number:000}", _ => barcode };
                    db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = variant.Id, ExternalId = externalId, ExternalBarcode = barcode, ExternalSku = sku, Version = 1 });
                }
            }
            return product.Id;
        }
        var cardA = Card("A", Model);
        var cardB = Card("B", Model);
        var other = Card("C", OtherModel);
        await db.SaveChangesAsync();
        // The baseline of 30 Nov: every offer marked as sent at its current values, nothing sent (LastSentAt stays empty).
        foreach (var (spec, connection) in specs.Zip(connectionRows))
            await AutomaticPriceStockWrites.MarkCurrentValuesSentAsync(db, tenant.Id, connection.Id, spec.Platform, CancellationToken.None);
        await db.SaveChangesAsync();
        return new(tenant.Id, connections, cardA, cardB, other, variants);
    }

    private InventoryService Service(AppDbContext db, TimeProvider? clock = null) =>
        new(db, new CursorCodec(new EphemeralDataProtectionProvider(), TimeProvider.System), clock ?? fixture.TimeProvider,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build());

    private static decimal QuantityOf(Seed seed, PriceInventoryJobPayload payload, string key) => payload.Lines.Single(line => line.VariantId == seed.Variants[key]).Quantity;

    // The finding, pinned: after the baseline, the product's "Platformlarda Güncelle" (stock) and the automatic scan build
    // nothing for an offer that was never sent; the resend sends the panel stock of every variant of the model.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL")]
    [InlineData("HEPSIBURADA")]
    [InlineData("N11")]
    [InlineData("PAZARAMA")]
    [InlineData("PTTAVM")]
    public async Task AfterTheBaseline_TodaysPanelSendSendsNothing_TheResendSendsThePanelStock(string platform)
    {
        var seed = await SeedAsync(new ConnectionSpec(platform));
        var connectionId = seed.Connections[platform];
        await using var db = fixture.CreateContext();
        Assert.True(await db.ChannelOffers.Where(x => x.TenantId == seed.TenantId).AllAsync(x => x.LastSentAt == null && x.LastStockProjectionVersion == 3));

        var panel = await Service(db).EnqueueProductPriceInventorySyncAsync(seed.TenantId, seed.CardA, connectionId, $"k-{Guid.NewGuid():N}", "test", CancellationToken.None, price: platform is "N11" or "PAZARAMA" or "PTTAVM", stock: true);
        Assert.False(panel.Succeeded);
        Assert.Equal("NO_EXTERNAL_CHANGES", panel.Error!.Code);
        var scan = await new PriceInventoryComposer(db).BuildAsync(seed.TenantId, connectionId, new() { Automatic = true }, CancellationToken.None);
        Assert.Equal("NO_EXTERNAL_CHANGES", scan.Error?.Code);

        var resend = await Service(db).EnqueueStockResendAsync(seed.TenantId, null, new([seed.CardA]), $"r-{Guid.NewGuid():N}", "test", CancellationToken.None);

        Assert.True(resend.Succeeded, resend.Error?.Message);
        var queued = Assert.Single(resend.Value!.Jobs);
        Assert.Equal(1, resend.Value.ModelCount);
        var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == queued.JobId);
        Assert.Equal(MarketplaceJobTypes.PriceInventorySync, job.JobType);
        Assert.Equal("user", job.TriggerType);
        var payload = JsonSerializer.Deserialize<PriceInventoryJobPayload>(job.PayloadJson)!;
        Assert.Equal(PriceStockSendTriggers.Resend, payload.Trigger);
        Assert.True(payload.Automatic);
        Assert.Equal(seed.ModelVariants.Order(), payload.Lines.Select(line => line.VariantId).Order());
        foreach (var (key, quantity) in Expected) Assert.Equal(quantity, QuantityOf(seed, payload, key));
        Assert.All(payload.Lines, line => Assert.False(line.QuantityOmitted));
        // The price goes only where the marketplace takes no stock without it.
        Assert.All(payload.Lines, line => Assert.Equal(platform != "PTTAVM", line.PriceOmitted));
    }

    // Characterization: the resend's request is the one the normal composer builds for the same offers once their stock is
    // due (Trendyol, Hepsiburada and Shopify as "Platformlarda Güncelle" with the stock alone; PTT AVM whole, with its
    // price; n11 and Pazarama the same lines with the price held).
    [PostgreSqlTheory]
    [InlineData("TRENDYOL")]
    [InlineData("HEPSIBURADA")]
    [InlineData("N11")]
    [InlineData("PAZARAMA")]
    [InlineData("PTTAVM")]
    [InlineData("SHOPIFY")]
    public async Task ResendPayload_EqualsTheNormalComposersPayloadForTheSameOffers(string platform)
    {
        var seed = await SeedAsync(new ConnectionSpec(platform));
        var connectionId = seed.Connections[platform];
        var hold = StockResendPolicy.HoldsPriceInRequest(platform);
        PriceInventoryDraft resend;
        await using (var db = fixture.CreateContext())
        {
            var build = await new PriceInventoryComposer(db).BuildAsync(seed.TenantId, connectionId,
                new() { Automatic = true, HoldPrice = hold, ResendVariantIds = seed.ModelVariants }, CancellationToken.None);
            Assert.True(build.Succeeded, build.Error?.Message);
            resend = build.Value!;
        }
        await using (var db = fixture.CreateContext())
        {
            // The same offers made due the ordinary way: their stock mark and confirmed values cleared.
            await db.ChannelOffers.Where(x => x.TenantId == seed.TenantId && x.ConnectionId == connectionId && seed.ModelVariants.Contains(x.VariantId))
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastStockProjectionVersion, (long?)null));
            var build = await new PriceInventoryComposer(db).BuildAsync(seed.TenantId, connectionId, new() { ProductId = seed.CardA, Automatic = true, HoldPrice = hold }, CancellationToken.None);
            Assert.True(build.Succeeded, build.Error?.Message);
            var normal = build.Value!;
            Assert.Equal(normal.Lines.Select(line => (line.VariantId, line.Barcode, line.Quantity)), resend.Lines.Select(line => (line.VariantId, line.Barcode, line.Quantity)));
            var expected = platform switch
            {
                "N11" => N11PriceInventoryRules.Payload([.. normal.Lines.Select(line => line with { PriceOmitted = true })]),
                "PAZARAMA" => PazaramaPriceInventoryRules.Payload([.. normal.Lines.Select(line => (line with { PriceOmitted = true }, false, true))]),
                _ => normal.PayloadJson
            };
            Assert.Equal(expected, resend.PayloadJson);
        }
    }

    // Only the selected model goes, and nothing the automatic path considers due changes: no offer mark is written by the
    // preview or the send, and the automatic scan builds the same offers before and after.
    [PostgreSqlFact]
    public async Task Resend_TouchesOnlyTheSelectedModels_AndNoMarks()
    {
        var seed = await SeedAsync(new ConnectionSpec("TRENDYOL"), new ConnectionSpec("N11"));
        await using var db = fixture.CreateContext();
        // The other model's offer is due on Trendyol (a change after the baseline): the automatic path would send it.
        await db.ChannelOffers.Where(x => x.TenantId == seed.TenantId && x.ConnectionId == seed.Connections["TRENDYOL"] && x.VariantId == seed.Variants["C-S"])
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastStockProjectionVersion, 2L));
        var marksBefore = await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == seed.TenantId).OrderBy(x => x.Id).Select(x => new { x.Id, x.LastStockProjectionVersion, x.LastPriceHash, x.Version }).ToListAsync();
        var scanBefore = await new PriceInventoryComposer(db).BuildAsync(seed.TenantId, seed.Connections["TRENDYOL"], new() { Automatic = true }, CancellationToken.None);

        var preview = await Service(db).PreviewStockResendAsync(seed.TenantId, new([seed.CardB]), CancellationToken.None);
        var resend = await Service(db).EnqueueStockResendAsync(seed.TenantId, null, new([seed.CardB]), $"r-{Guid.NewGuid():N}", "test", CancellationToken.None);

        Assert.True(preview.Succeeded, preview.Error?.Message);
        // A selected card is its whole model: card B brings card A.
        Assert.Equal(4, preview.Value!.VariantCount);
        Assert.All(preview.Value.Connections, connection => Assert.DoesNotContain(connection.Variants, row => row.VariantId == seed.Variants["C-S"]));
        Assert.True(resend.Succeeded, resend.Error?.Message);
        foreach (var queued in resend.Value!.Jobs)
        {
            var payload = JsonSerializer.Deserialize<PriceInventoryJobPayload>((await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == queued.JobId)).PayloadJson)!;
            Assert.Equal(seed.ModelVariants.Order(), payload.Lines.Select(line => line.VariantId).Order());
            Assert.Equal(seed.ModelVariants.Order(), payload.ResendVariantIds!.Order());
        }
        var marksAfter = await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == seed.TenantId).OrderBy(x => x.Id).Select(x => new { x.Id, x.LastStockProjectionVersion, x.LastPriceHash, x.Version }).ToListAsync();
        Assert.Equal(marksBefore, marksAfter);
        var scanAfter = await new PriceInventoryComposer(db).BuildAsync(seed.TenantId, seed.Connections["TRENDYOL"], new() { Automatic = true }, CancellationToken.None);
        Assert.Equal(scanBefore.Value!.PayloadJson, scanAfter.Value!.PayloadJson);
        Assert.Equal([seed.Variants["C-S"]], scanAfter.Value.Lines.Select(line => line.VariantId));
    }

    // A passive store, one with its external writes off and one whose automatic writes are off are skipped and named;
    // only the open store gets a job.
    [PostgreSqlFact]
    public async Task Resend_SkipsPassiveAndWritesOffConnections_AndShowsThem()
    {
        var seed = await SeedAsync(new ConnectionSpec("TRENDYOL"), new ConnectionSpec("PAZARAMA", Status: "DISABLED"), new ConnectionSpec("HEPSIBURADA", Writes: false), new ConnectionSpec("N11", AutomaticOpen: false));
        await using var db = fixture.CreateContext();

        var preview = await Service(db).PreviewStockResendAsync(seed.TenantId, new([seed.CardA]), CancellationToken.None);
        var resend = await Service(db).EnqueueStockResendAsync(seed.TenantId, null, new([seed.CardA]), $"r-{Guid.NewGuid():N}", "test", CancellationToken.None);

        Assert.True(preview.Succeeded, preview.Error?.Message);
        var byPlatform = preview.Value!.Connections.ToDictionary(x => x.PlatformCode);
        Assert.True(byPlatform["TRENDYOL"].Eligible);
        Assert.Equal(4, byPlatform["TRENDYOL"].SendCount);
        Assert.All(byPlatform["TRENDYOL"].Variants, row => Assert.Equal(StockResendRowStates.Send, row.State));
        Assert.All(byPlatform["TRENDYOL"].Variants, row => Assert.Null(row.LastSentAt));
        Assert.Equal(0m, byPlatform["TRENDYOL"].Variants.Single(row => row.VariantId == seed.Variants["A-S"]).Quantity);
        foreach (var platform in new[] { "PAZARAMA", "HEPSIBURADA", "N11" })
        {
            Assert.False(byPlatform[platform].Eligible, platform);
            Assert.False(string.IsNullOrWhiteSpace(byPlatform[platform].SkipReason), platform);
            Assert.Empty(byPlatform[platform].Variants);
        }
        Assert.Contains("pasif", byPlatform["PAZARAMA"].SkipReason!);
        Assert.Contains("Otomatik", byPlatform["N11"].SkipReason!);
        Assert.True(resend.Succeeded, resend.Error?.Message);
        Assert.Equal("TRENDYOL", Assert.Single(resend.Value!.Jobs).PlatformCode);
        Assert.Equal(["HEPSIBURADA", "N11", "PAZARAMA"], resend.Value.Skipped.Select(x => x.PlatformCode).Order());
        Assert.Equal(1, await db.IntegrationJobs.CountAsync(x => x.TenantId == seed.TenantId));
    }

    // A variant without a marketplace offer or link is listed as "bağlı değil" and not sent.
    [PostgreSqlFact]
    public async Task Resend_ListsUnlinkedVariants_AndDoesNotSendThem()
    {
        var seed = await SeedAsync(new ConnectionSpec("TRENDYOL"));
        await using var db = fixture.CreateContext();
        await db.MarketplaceVariantLinks.Where(x => x.TenantId == seed.TenantId && x.VariantId == seed.Variants["B-M"]).ExecuteDeleteAsync();

        var preview = await Service(db).PreviewStockResendAsync(seed.TenantId, new([seed.CardA]), CancellationToken.None);

        var rows = Assert.Single(preview.Value!.Connections).Variants;
        Assert.Equal(StockResendRowStates.NotLinked, rows.Single(row => row.VariantId == seed.Variants["B-M"]).State);
        Assert.Equal("Bağlı değil", rows.Single(row => row.VariantId == seed.Variants["B-M"]).Reason);
        Assert.Equal(3, preview.Value.Connections[0].SendCount);
    }

    // Owner, 20 and 21 Dec 2026 (SaleClosedPriceStock, ListingSendHold): a listing Trendyol blacklisted or archived is left out row by
    // row and says why; a stock-zero and an unread listing still go, and the queued job carries none of the held ones.
    [PostgreSqlFact]
    public async Task Resend_LeavesABlacklistedOrArchivedListingOutWithItsReason_AndSendsStockZeroAndUnread()
    {
        var seed = await SeedAsync(new ConnectionSpec("TRENDYOL"));
        await using var db = fixture.CreateContext();
        foreach (var (key, reason) in new[] { ("A-S", ListingSaleState.Blacklisted), ("A-M", ListingSaleState.Archived), ("B-S", ListingSaleState.StockZero) })
            await db.MarketplaceVariantLinks.Where(x => x.TenantId == seed.TenantId && x.VariantId == seed.Variants[key]).ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.SaleState, ListingSaleState.OffSale).SetProperty(x => x.SaleStateReason, reason));

        var preview = await Service(db).PreviewStockResendAsync(seed.TenantId, new([seed.CardA]), CancellationToken.None);

        var connection = Assert.Single(preview.Value!.Connections);
        var blacklisted = connection.Variants.Single(row => row.VariantId == seed.Variants["A-S"]);
        Assert.Equal((StockResendRowStates.NotSent, "Trendyol bu ürünü satışa kapattı (kara liste); güncellenemez."), (blacklisted.State, blacklisted.Reason));
        var archived = connection.Variants.Single(row => row.VariantId == seed.Variants["A-M"]);
        Assert.Equal((StockResendRowStates.NotSent, "Trendyol'da Satışa Kapalı (arşivde); fiyat ve stok gönderilmez."), (archived.State, archived.Reason));
        Assert.All(connection.Variants.Where(row => row.VariantId != seed.Variants["A-S"] && row.VariantId != seed.Variants["A-M"]), row => Assert.Equal(StockResendRowStates.Send, row.State));
        Assert.Equal(2, connection.SendCount);
        var resend = await Service(db).EnqueueStockResendAsync(seed.TenantId, null, new([seed.CardA]), $"r-{Guid.NewGuid():N}", "test", CancellationToken.None);
        Assert.True(resend.Succeeded, resend.Error?.Message);
        var payload = JsonSerializer.Deserialize<PriceInventoryJobPayload>((await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == resend.Value!.Jobs[0].JobId)).PayloadJson)!;
        Assert.Equal(new[] { seed.Variants["B-S"], seed.Variants["B-M"] }.Order(), payload.Lines.Select(line => line.VariantId).Order());
    }

    // The cap: more than StockResendPolicy.MaxModels models in one request are refused before anything is built.
    [PostgreSqlFact]
    public async Task Resend_RefusesMoreModelsThanTheCap()
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"cap-{Guid.NewGuid():N}"[..30], DisplayName = "cap", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var cards = new List<Guid>();
        await using (var seedDb = fixture.CreateContext())
        {
            seedDb.Tenants.Add(tenant);
            for (var index = 0; index <= StockResendPolicy.MaxModels; index++)
            {
                var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = $"Model {index}", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
                seedDb.Products.Add(product);
                var sku = $"CAP{index:000}-S";
                seedDb.ProductVariants.Add(new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = sku, SkuNormalized = sku, Barcode = sku, BarcodeNormalized = sku, ModelCode = $"CAP{index:000}", OptionSignature = sku, CreatedAt = now, UpdatedAt = now });
                cards.Add(product.Id);
            }
            await seedDb.SaveChangesAsync();
        }
        await using var db = fixture.CreateContext();

        var preview = await Service(db).PreviewStockResendAsync(tenant.Id, new(cards), CancellationToken.None);
        var resend = await Service(db).EnqueueStockResendAsync(tenant.Id, null, new(cards), $"r-{Guid.NewGuid():N}", "test", CancellationToken.None);
        var atCap = await Service(db).PreviewStockResendAsync(tenant.Id, new(cards.Take(StockResendPolicy.MaxModels).ToList()), CancellationToken.None);

        Assert.Equal(StockResendPolicy.TooManyModelsCode, preview.Error?.Code);
        Assert.Equal(StockResendPolicy.TooManyModelsCode, resend.Error?.Code);
        Assert.True(atCap.Succeeded, atCap.Error?.Message);
        Assert.Equal(StockResendPolicy.MaxModels, atCap.Value!.ModelCount);
        Assert.False(await db.IntegrationJobs.AnyAsync(x => x.TenantId == tenant.Id));
    }

    // The same click again answers with its own jobs; another click while they are open is refused; once they are done a
    // new request goes.
    [PostgreSqlFact]
    public async Task Resend_IsIdempotentPerRequest_AndRefusesASecondClickWhileOpen()
    {
        var seed = await SeedAsync(new ConnectionSpec("TRENDYOL"), new ConnectionSpec("PTTAVM"));
        await using var db = fixture.CreateContext();
        var key = $"r-{Guid.NewGuid():N}";

        var first = await Service(db).EnqueueStockResendAsync(seed.TenantId, null, new([seed.CardA]), key, "test", CancellationToken.None);
        var again = await Service(db).EnqueueStockResendAsync(seed.TenantId, null, new([seed.CardA]), key, "test", CancellationToken.None);
        var second = await Service(db).EnqueueStockResendAsync(seed.TenantId, null, new([seed.CardA]), $"r-{Guid.NewGuid():N}", "test", CancellationToken.None);

        Assert.True(first.Succeeded, first.Error?.Message);
        Assert.Equal(2, first.Value!.Jobs.Count);
        Assert.True(again.Value!.Replayed);
        Assert.Equal(first.Value.Jobs.Select(x => x.JobId).Order(), again.Value.Jobs.Select(x => x.JobId).Order());
        Assert.Equal(StockResendPolicy.InProgressCode, second.Error?.Code);
        Assert.Equal(409, second.Error!.Status);
        Assert.Equal(2, await db.IntegrationJobs.CountAsync(x => x.TenantId == seed.TenantId));

        await db.IntegrationJobs.Where(x => x.TenantId == seed.TenantId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Succeeded));
        // The key belongs to this model's resend: another model under it is refused, never answered with these jobs.
        var other = await Service(db).EnqueueStockResendAsync(seed.TenantId, null, new([seed.OtherCard]), key, "test", CancellationToken.None);
        Assert.Equal((409, "IDEMPOTENCY_KEY_CONFLICT"), (other.Error!.Status, other.Error.Code));
        var later = await Service(db).EnqueueStockResendAsync(seed.TenantId, null, new([seed.CardA]), $"r-{Guid.NewGuid():N}", "test", CancellationToken.None);
        Assert.True(later.Succeeded, later.Error?.Message);
        Assert.False(later.Value!.Replayed);
        Assert.Equal(4, await db.IntegrationJobs.CountAsync(x => x.TenantId == seed.TenantId));
        Assert.Equal(2, await db.AuditLogs.CountAsync(x => x.TenantId == seed.TenantId && x.Action == "STOCK_RESEND_REQUESTED"));
    }

    // The press is known by the cards it named, not by the variants their model has at that moment: a size added in between leaves it
    // the same press (B23 review, 22 Dec 2026), and one card more makes it another.
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resend_SentAgainAfterASizeWasAdded_IsStillTheSamePress(bool queuedBeforeTheCardsWereKept)
    {
        var seed = await SeedAsync(new ConnectionSpec("TRENDYOL"));
        await using var db = fixture.CreateContext();
        var first = await Service(db).EnqueueStockResendAsync(seed.TenantId, null, new([seed.CardA]), "beden", "test", CancellationToken.None);
        Assert.True(first.Succeeded, first.Error?.Message);
        if (queuedBeforeTheCardsWereKept)
        {
            var job = await db.IntegrationJobs.SingleAsync(x => x.TenantId == seed.TenantId);
            job.PayloadJson = JsonSerializer.Serialize(JsonSerializer.Deserialize<PriceInventoryJobPayload>(job.PayloadJson)! with { ResendProductIds = null });
            await db.SaveChangesAsync();
            // Known by its variants alone, as they still are.
            Assert.True((await Service(db).EnqueueStockResendAsync(seed.TenantId, null, new([seed.CardA]), "beden", "test", CancellationToken.None)).Value?.Replayed);
        }
        else
        {
            db.ProductVariants.Add(new ProductVariant { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ProductId = seed.CardA, Sku = "YENI-BEDEN", SkuNormalized = "YENI-BEDEN", OptionSignature = "Beden=XL", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
            var again = await Service(db).EnqueueStockResendAsync(seed.TenantId, null, new([seed.CardA]), "beden", "test", CancellationToken.None);
            Assert.True(again.Value?.Replayed, again.Error?.Message);
            Assert.Equal(first.Value!.Jobs.Single().JobId, again.Value!.Jobs.Single().JobId);
        }
        var wider = await Service(db).EnqueueStockResendAsync(seed.TenantId, null, new([seed.CardA, seed.OtherCard]), "beden", "test", CancellationToken.None);
        Assert.Equal((409, "IDEMPOTENCY_KEY_CONFLICT"), (wider.Error?.Status, wider.Error?.Code));
        Assert.Equal(1, await db.IntegrationJobs.CountAsync(x => x.TenantId == seed.TenantId));
    }

    // Through the worker: the job waits for an order read that started after it was queued (decision C, as the automatic
    // send does); an order taken off the panel meanwhile is sent at the new quantity (the request is rebuilt, not dropped);
    // the stock goes without the price, the send log names the trigger, and the price mark stays.
    [PostgreSqlFact]
    public async Task ResendJob_WaitsForTheOrderRead_SendsTheCurrentStock_AndLogsTheTrigger()
    {
        var run = new GoldenRun(fixture, "TRENDYOL") { ConnectionSettingsJson = "{\"ExternalWritesEnabled\":true}" };
        run.Settings["FeatureFlags:ExternalWrites"] = "true";
        Guid cardId = Guid.Empty;
        var variantIds = new List<Guid>();
        await run.SeedAsync(db =>
        {
            var product = new Product { Id = run.NewId(), TenantId = run.Tenant.Id, Title = "Kazak", Status = ProductStatus.Active, CreatedAt = JobGolden.Start, UpdatedAt = JobGolden.Start };
            cardId = product.Id;
            db.Products.Add(product);
            foreach (var (size, barcode, available) in new[] { ("S", "869300000001", 0m), ("M", "869300000002", 4m) })
            {
                var variant = new ProductVariant { Id = run.NewId(), TenantId = run.Tenant.Id, ProductId = product.Id, Sku = $"{Model}-{size}", SkuNormalized = $"{Model}-{size}", Barcode = barcode, BarcodeNormalized = barcode, ModelCode = Model, OptionSignature = $"Renk=Siyah|Beden={size}", CreatedAt = JobGolden.Start, UpdatedAt = JobGolden.Start };
                variantIds.Add(variant.Id);
                db.ProductVariants.Add(variant);
                db.InventoryItems.Add(new InventoryItem { Id = run.NewId(), TenantId = run.Tenant.Id, VariantId = variant.Id, LocationCode = "MAIN", OnHand = available, Available = available, ProjectionVersion = 5 });
                db.ChannelOffers.Add(new ChannelOffer { Id = run.NewId(), TenantId = run.Tenant.Id, ConnectionId = run.Connection.Id, VariantId = variant.Id, ListPrice = 600m, SalePrice = 500m, Currency = "TRY", VatRate = 10m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE" });
                db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = run.NewId(), TenantId = run.Tenant.Id, ConnectionId = run.Connection.Id, VariantId = variant.Id, ExternalId = barcode, ExternalBarcode = barcode, ExternalSku = variant.Sku, Version = 1 });
            }
            foreach (var policy in new[] { MarketplaceExternalWritePolicies.Price, MarketplaceExternalWritePolicies.Stock, "ORDERS" })
                db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = run.NewId(), TenantId = run.Tenant.Id, ConnectionId = run.Connection.Id, ResourceType = policy, IntervalSeconds = 0, Enabled = true, UserDefined = true });
            // The last order read finished before the resend was queued.
            db.SyncCursors.Add(new SyncCursor { Id = run.NewId(), TenantId = run.Tenant.Id, ConnectionId = run.Connection.Id, ResourceType = OrderFreshnessGatePolicy.OrderReadCursor, LastAttemptAt = JobGolden.Start.AddMinutes(-2), LastSuccessAt = JobGolden.Start.AddMinutes(-1) });
        });
        string priceHashBefore;
        Guid jobId;
        await using (var db = fixture.CreateContext())
        {
            await AutomaticPriceStockWrites.MarkCurrentValuesSentAsync(db, run.Tenant.Id, run.Connection.Id, "TRENDYOL", CancellationToken.None);
            await db.SaveChangesAsync();
            priceHashBefore = (await db.ChannelOffers.AsNoTracking().FirstAsync(x => x.TenantId == run.Tenant.Id)).LastPriceHash!;
            var queued = await Service(db, new FrozenClock(JobGolden.Start)).EnqueueStockResendAsync(run.Tenant.Id, null, new([cardId]), $"r-{Guid.NewGuid():N}", "test", CancellationToken.None);
            Assert.True(queued.Succeeded, queued.Error?.Message);
            jobId = Assert.Single(queued.Value!.Jobs).JobId;
            await db.IntegrationJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Leased));
        }
        var pushes = new List<string>();
        var port = new GoldenMarketplace();
        port.Answers["inventory.Push"] = args => { pushes.Add((string)args[0]!); return AdapterResult<RemoteOperationRef>.Success(new($"batch-{pushes.Count}", "PRICE_INVENTORY", JobGolden.Start.AddMinutes(1))); };
        port.Answers["products.GetOperation"] = _ => AdapterResult<RemoteOperationStatus>.Success(new("batch-1", "COMPLETED", JsonNode.Parse(pushes[^1])!["items"]!.AsArray().Select(item => new RemoteOperationLine(item!["barcode"]!.GetValue<string>(), true, null, null, false)).ToList()));

        var waiting = await RunAsync(run, port, jobId, "wait");
        Assert.Equal(OrderFreshnessGatePolicy.WaitCode, waiting.ErrorCode);
        Assert.Empty(pushes);

        // An order read ran after the resend was queued, and took one unit of size M off the panel.
        await using (var db = fixture.CreateContext())
        {
            await db.SyncCursors.Where(x => x.TenantId == run.Tenant.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastAttemptAt, JobGolden.Start.AddSeconds(5)).SetProperty(x => x.LastSuccessAt, JobGolden.Start.AddSeconds(10)));
            await db.InventoryItems.Where(x => x.TenantId == run.Tenant.Id && x.VariantId == variantIds[1]).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.OnHand, 3m).SetProperty(x => x.Available, 3m).SetProperty(x => x.ProjectionVersion, 6L));
        }
        JobExecutionResult result = null!;
        for (var index = 0; index < 4; index++)
        {
            result = await RunAsync(run, port, jobId, $"send-{index}");
            if (result.Kind != JobCompletionKind.Retry) break;
        }

        Assert.Equal(JobCompletionKind.Succeeded, result.Kind);
        var sent = Assert.Single(pushes);
        Assert.Equal("{\"items\":[{\"barcode\":\"869300000001\",\"quantity\":0},{\"barcode\":\"869300000002\",\"quantity\":3}]}", sent);
        await using (var check = fixture.CreateContext())
        {
            var log = await check.PriceStockSendLogs.AsNoTracking().Where(x => x.TenantId == run.Tenant.Id).ToListAsync();
            Assert.Equal(2, log.Count);
            Assert.All(log, row => Assert.Equal(PriceStockSendTriggers.Resend, row.Trigger));
            Assert.All(log, row => Assert.Equal(PriceStockSendResults.Applied, row.Result));
            var offers = await check.ChannelOffers.AsNoTracking().Where(x => x.TenantId == run.Tenant.Id).ToListAsync();
            Assert.All(offers, offer => Assert.NotNull(offer.LastSentAt));
            Assert.All(offers, offer => Assert.Equal(priceHashBefore, offer.LastPriceHash));
            Assert.All(offers, offer => Assert.Null(offer.LastSentSalePrice));
            Assert.Equal(3m, offers.Single(x => x.VariantId == variantIds[1]).LastSentQuantity);
            Assert.Equal(6L, offers.Single(x => x.VariantId == variantIds[1]).LastStockProjectionVersion);
        }
    }

    // A card of the selected model's code added after the seed (another brand's, a draft, …) with offers and links on every
    // seeded connection; on PTT AVM its product link names the same model code, so PTT AVM keeps it in the same product.
    private async Task<Guid[]> AddCardAsync(Seed seed, string letter, string? brandName, ProductStatus status, decimal salePrice = 500m)
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = fixture.CreateContext();
        Guid? brandId = null;
        if (brandName is not null)
        {
            var brand = new Brand { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, Name = brandName, NormalizedName = brandName.ToUpperInvariant(), IsActive = true, CreatedAt = now, UpdatedAt = now };
            db.Brands.Add(brand);
            brandId = brand.Id;
        }
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, Title = $"Kazak {letter}", BrandId = brandId, Status = status, CreatedAt = now, UpdatedAt = now };
        db.Products.Add(product);
        var variantIds = new List<Guid>();
        var platforms = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == seed.TenantId).Select(x => new { x.Id, x.PlatformCode }).ToListAsync();
        foreach (var connection in platforms.Where(x => x.PlatformCode == "PTTAVM"))
            db.MarketplaceProductLinks.Add(new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = connection.Id, ProductId = product.Id, ExternalId = $"ptt-{letter}", ExternalCode = Model });
        foreach (var size in new[] { "S", "M" })
        {
            var sku = $"{Model}-{letter}{size}";
            var barcode = $"8691{letter[0] % 100:00}{(size == "S" ? 1 : 2):0000000}";
            var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ProductId = product.Id, Sku = sku, SkuNormalized = sku, Barcode = barcode, BarcodeNormalized = barcode, ModelCode = Model, OptionSignature = $"Renk=Renk{letter}|Beden={size}", SortOrder = size == "S" ? 0 : 1, CreatedAt = now, UpdatedAt = now };
            variantIds.Add(variant.Id);
            db.ProductVariants.Add(variant);
            db.InventoryItems.Add(new InventoryItem { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 6, Available = 6, ProjectionVersion = 3, Version = 1 });
            foreach (var connection in platforms)
            {
                db.ChannelOffers.Add(new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = connection.Id, VariantId = variant.Id, ListPrice = salePrice + 100m, SalePrice = salePrice, Currency = "TRY", VatRate = 10m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE", PriceVersion = 1, Version = 1 });
                db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = connection.Id, VariantId = variant.Id, ExternalId = barcode, ExternalBarcode = barcode, ExternalSku = sku, Version = 1 });
            }
        }
        await db.SaveChangesAsync();
        foreach (var connection in platforms)
            await AutomaticPriceStockWrites.MarkCurrentValuesSentAsync(db, seed.TenantId, connection.Id, connection.PlatformCode, CancellationToken.None);
        await db.SaveChangesAsync();
        return [.. variantIds];
    }

    // Review of 30 Nov 2026 (O1): PTT AVM keeps another brand's card of the same model code in the same product. It rides
    // along only when the owner ticked it in the window: shown as its own block, counted, and without the tick the PTT AVM
    // product is not sent at all; Trendyol (selection only) is unaffected.
    [PostgreSqlFact]
    public async Task PttAvm_RideAlongCardOfAnotherBrand_IsShownCounted_AndSentOnlyWhenConfirmed()
    {
        var seed = await SeedAsync(new ConnectionSpec("TRENDYOL"), new ConnectionSpec("PTTAVM"));
        var other = await AddCardAsync(seed, "D", "Başka Marka", ProductStatus.Active, salePrice: 450m);
        await using var db = fixture.CreateContext();

        var preview = await Service(db).PreviewStockResendAsync(seed.TenantId, new([seed.CardA]), CancellationToken.None);

        Assert.True(preview.Succeeded, preview.Error?.Message);
        Assert.True(preview.Value!.RequiresRideAlongAcknowledgement);
        var ptt = preview.Value.Connections.Single(x => x.PlatformCode == "PTTAVM");
        var card = Assert.Single(ptt.RideAlong!);
        Assert.True(card.OtherBrand);
        Assert.Equal("Başka Marka", card.BrandName);
        Assert.Equal(other.Order(), card.Variants.Select(x => x.VariantId).Order());
        Assert.All(card.Variants, row => Assert.Equal(450m, row.SalePrice));
        Assert.Equal(6, ptt.SendCount);
        Assert.DoesNotContain(ptt.Variants, row => other.Contains(row.VariantId));
        Assert.All(ptt.Variants, row => Assert.Equal(500m, row.SalePrice));
        Assert.Empty(preview.Value.Connections.Single(x => x.PlatformCode == "TRENDYOL").RideAlong!);

        var unconfirmed = await Service(db).EnqueueStockResendAsync(seed.TenantId, null, new([seed.CardA]), $"r-{Guid.NewGuid():N}", "test", CancellationToken.None);
        Assert.True(unconfirmed.Succeeded, unconfirmed.Error?.Message);
        Assert.Equal("TRENDYOL", Assert.Single(unconfirmed.Value!.Jobs).PlatformCode);
        Assert.Contains(unconfirmed.Value.Skipped, x => x.PlatformCode == "PTTAVM" && x.Reason == StockResendPolicy.PttAvmRideAlongMessage);

        await db.IntegrationJobs.Where(x => x.TenantId == seed.TenantId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Succeeded));
        var confirmed = await Service(db).EnqueueStockResendAsync(seed.TenantId, null, new([seed.CardA], AcknowledgeRideAlong: true), $"r-{Guid.NewGuid():N}", "test", CancellationToken.None);
        var pttJob = Assert.Single(confirmed.Value!.Jobs, x => x.PlatformCode == "PTTAVM");
        var payload = JsonSerializer.Deserialize<PriceInventoryJobPayload>((await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == pttJob.JobId)).PayloadJson)!;
        Assert.True(payload.ResendRideAlong);
        Assert.Equal(seed.ModelVariants.Concat(other).Order(), payload.Lines.Select(x => x.VariantId).Order());
        // The worker rebuilds the same request from the payload.
        var again = await new PriceInventoryComposer(db).BuildAsync(seed.TenantId, seed.Connections["PTTAVM"],
            new() { Automatic = true, ResendVariantIds = payload.ResendVariantIds, ResendRideAlong = payload.ResendRideAlong }, CancellationToken.None);
        Assert.Equal(payload.PayloadHash, again.Value!.PayloadHash);
    }

    // O1 (a): a draft card's variants are never sent by a resend. The PTT AVM product that holds one is not sent, even
    // with the tick, and the selected variants say why.
    [PostgreSqlFact]
    public async Task PttAvm_ProductHoldingADraftCard_IsNotSent_AndSaysWhy()
    {
        var seed = await SeedAsync(new ConnectionSpec("PTTAVM"));
        var draft = await AddCardAsync(seed, "E", null, ProductStatus.Draft);
        await using var db = fixture.CreateContext();

        var preview = await Service(db).PreviewStockResendAsync(seed.TenantId, new([seed.CardA], AcknowledgeRideAlong: true), CancellationToken.None);
        var resend = await Service(db).EnqueueStockResendAsync(seed.TenantId, null, new([seed.CardA], AcknowledgeRideAlong: true), $"r-{Guid.NewGuid():N}", "test", CancellationToken.None);

        var ptt = Assert.Single(preview.Value!.Connections);
        Assert.Equal(0, ptt.SendCount);
        Assert.Empty(ptt.RideAlong!);
        Assert.All(ptt.Variants, row => Assert.Equal(StockResendRowStates.NotSent, row.State));
        Assert.All(ptt.Variants, row => Assert.Equal(StockResendPolicy.PttAvmDraftSiblingMessage, row.Reason));
        Assert.DoesNotContain(ptt.Variants, row => draft.Contains(row.VariantId));
        Assert.Equal(StockResendPolicy.NothingToSendCode, resend.Error?.Code);
        Assert.Contains(StockResendPolicy.PttAvmDraftSiblingMessage.TrimEnd('.'), resend.Error!.Message);
        Assert.False(await db.IntegrationJobs.AnyAsync(x => x.TenantId == seed.TenantId));
    }

    // D3: a selected PTT AVM variant held back by a sibling of the same PTT AVM product names that sibling.
    [PostgreSqlFact]
    public async Task PttAvm_SelectedVariantHeldBackByASibling_GetsTheSpecificReason()
    {
        var seed = await SeedAsync(new ConnectionSpec("PTTAVM"));
        await using var db = fixture.CreateContext();
        await db.ChannelOffers.Where(x => x.TenantId == seed.TenantId && x.VariantId == seed.Variants["B-M"]).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SalePrice, 1m).SetProperty(x => x.ListPrice, 1m));

        var preview = await Service(db).PreviewStockResendAsync(seed.TenantId, new([seed.CardA]), CancellationToken.None);

        var rows = Assert.Single(preview.Value!.Connections).Variants;
        Assert.Equal(StockResendPolicy.PttAvmSiblingRefusedMessage([$"{Model}-BM"]), rows.Single(x => x.VariantId == seed.Variants["A-S"]).Reason);
        Assert.Contains("PttAVM", rows.Single(x => x.VariantId == seed.Variants["B-M"]).Reason);
    }

    // D2: an archived colour card of the model is sent like the others (as the automatic path does) and tagged in the window.
    [PostgreSqlFact]
    public async Task ArchivedColourCard_IsSent_AndTaggedInThePreview()
    {
        var seed = await SeedAsync(new ConnectionSpec("TRENDYOL"));
        await using var db = fixture.CreateContext();
        await db.Products.Where(x => x.Id == seed.CardB).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, ProductStatus.Archived));

        var preview = await Service(db).PreviewStockResendAsync(seed.TenantId, new([seed.CardA]), CancellationToken.None);

        var rows = Assert.Single(preview.Value!.Connections).Variants;
        Assert.All(rows.Where(x => x.VariantId == seed.Variants["B-S"] || x.VariantId == seed.Variants["B-M"]), row => { Assert.Equal("ARCHIVED", row.CardStatus); Assert.Equal(StockResendRowStates.Send, row.State); });
        Assert.All(rows.Where(x => x.VariantId == seed.Variants["A-S"]), row => Assert.Null(row.CardStatus));
    }

    // D1: requests with different keys at the same moment queue one set of jobs; the others are refused as running.
    [PostgreSqlFact]
    public async Task ParallelRequests_QueueOneSet_TheOthersAreRefused()
    {
        var seed = await SeedAsync(new ConnectionSpec("TRENDYOL"), new ConnectionSpec("N11"));
        using var start = new SemaphoreSlim(0);
        var tasks = Enumerable.Range(0, 4).Select(index => Task.Run(async () =>
        {
            await using var db = fixture.CreateContext();
            await start.WaitAsync();
            return await Service(db).EnqueueStockResendAsync(seed.TenantId, null, new([seed.CardA]), $"p-{index}-{Guid.NewGuid():N}", "test", CancellationToken.None);
        })).ToList();
        start.Release(4);
        var results = await Task.WhenAll(tasks);

        Assert.Single(results, x => x.Succeeded);
        Assert.All(results.Where(x => !x.Succeeded), x => Assert.Equal(StockResendPolicy.InProgressCode, x.Error!.Code));
        await using var check = fixture.CreateContext();
        Assert.Equal(2, await check.IntegrationJobs.CountAsync(x => x.TenantId == seed.TenantId));
    }

    // ---- "Stok ve Fiyat" (owner, 15 Dec 2026: "stoğu gönderde seçenek olsun, hem fiyat hem stok seçip gönderelim") ----

    private static string RequestHash(string key, params Guid[] chosen) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(chosen.Length == 0 ? key : $"{key}|{string.Join(",", chosen.Order())}")))[..32];

    // Without the price nothing changes: the job keeps the key and the payload a stock resend had before 15 Dec 2026 (no
    // ResendPrice in the JSON, the price held where it was held, the same lines).
    [PostgreSqlTheory]
    [InlineData("TRENDYOL")]
    [InlineData("N11")]
    [InlineData("PTTAVM")]
    public async Task StockOnly_KeepsTheKeyAndThePayloadOfBefore(string platform)
    {
        var seed = await SeedAsync(new ConnectionSpec(platform));
        var connectionId = seed.Connections[platform];
        await using var db = fixture.CreateContext();
        var key = $"r-{Guid.NewGuid():N}";

        var resend = await Service(db).EnqueueStockResendAsync(seed.TenantId, null, new([seed.CardA], IncludePrice: false), key, "test", CancellationToken.None);

        var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == Assert.Single(resend.Value!.Jobs).JobId);
        Assert.Equal($"stock-resend:{RequestHash(key)}:{connectionId:N}", job.JobDedupKey);
        Assert.DoesNotContain("ResendPrice", job.PayloadJson);
        var hold = StockResendPolicy.HoldsPriceInRequest(platform);
        var build = await new PriceInventoryComposer(db).BuildAsync(seed.TenantId, connectionId, new() { Automatic = true, HoldPrice = hold, ResendVariantIds = seed.ModelVariants }, CancellationToken.None);
        var expected = new PriceInventoryJobPayload(job.Id, connectionId, "SUBMIT", build.Value!.PayloadHash, build.Value.PayloadJson, build.Value.Lines, null, null,
            Automatic: true, Trigger: PriceStockSendTriggers.Resend, HoldPrice: hold, ResendVariantIds: seed.ModelVariants.Order().ToList(), ResendKind: StockResendKinds.Stock, ResendProductIds: [seed.CardA]);
        Assert.Equal(JsonSerializer.Serialize(expected), job.PayloadJson);
    }

    // With the price: one job per marketplace whose lines carry the price in force with the stock, built exactly as the
    // owner-started "Stok ve Fiyat Kontrolü" builds its batch (the same composer options), and the preview says so.
    [PostgreSqlTheory]
    [InlineData("TRENDYOL")]
    [InlineData("HEPSIBURADA")]
    [InlineData("N11")]
    [InlineData("PAZARAMA")]
    [InlineData("PTTAVM")]
    [InlineData("SHOPIFY")]
    public async Task WithPrice_EveryLineCarriesThePriceInForce_AsTheFullReconcileBuildsIt(string platform)
    {
        var seed = await SeedAsync(new ConnectionSpec(platform));
        var connectionId = seed.Connections[platform];
        await using var db = fixture.CreateContext();

        var preview = await Service(db).PreviewStockResendAsync(seed.TenantId, new([seed.CardA], IncludePrice: true), CancellationToken.None);
        var resend = await Service(db).EnqueueStockResendAsync(seed.TenantId, null, new([seed.CardA], IncludePrice: true), $"r-{Guid.NewGuid():N}", "test", CancellationToken.None);

        Assert.True(preview.Value!.IncludePrice);
        Assert.Equal(StockResendPolicy.WithPriceNote, preview.Value.PriceNote);
        var shown = Assert.Single(preview.Value.Connections);
        Assert.Equal(4, shown.SendCount);
        Assert.Equal(4, shown.PriceCount);
        // A first-ever price goes too (owner, 5 Dec 2026: only the nightly pass holds a first price; LastSentSalePrice is empty here).
        Assert.All(shown.Variants, row => Assert.Equal(500m, row.SalePrice));
        var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == Assert.Single(resend.Value!.Jobs).JobId);
        var payload = JsonSerializer.Deserialize<PriceInventoryJobPayload>(job.PayloadJson)!;
        Assert.True(payload.ResendPrice);
        Assert.False(payload.HoldPrice);
        Assert.True(payload.Automatic);
        Assert.Equal(PriceStockSendTriggers.Resend, payload.Trigger);
        Assert.All(payload.Lines, line => { Assert.False(line.PriceOmitted); Assert.False(line.PriceHeld); Assert.False(line.QuantityOmitted); });
        var reconcile = await new PriceInventoryComposer(db).BuildAsync(seed.TenantId, connectionId, new() { Automatic = true, ResendVariantIds = seed.ModelVariants, ResendPrice = true }, CancellationToken.None);
        Assert.Equal(reconcile.Value!.PayloadJson, payload.PayloadJson);
        Assert.StartsWith($"stock-resend:{StockResendPolicy.PricePart}", job.JobDedupKey);
    }

    // The price rules of a normal send hold on this path (Trendyol): the saved panel price goes, Özel Fiyat keeps the offer's
    // own price, a price Trendyol refused goes no more (stock alone, with its note), a variant without its Trendyol codes is
    // not sent at all.
    [PostgreSqlFact]
    public async Task WithPrice_KeepsTheOwnersPriceRules()
    {
        var seed = await SeedAsync(new ConnectionSpec("TRENDYOL"));
        var connectionId = seed.Connections["TRENDYOL"];
        await using var db = fixture.CreateContext();
        // A-S: a saved panel price; A-M: the same, but Özel Fiyat on (the offer keeps 500/600).
        await db.ProductVariants.Where(x => x.Id == seed.Variants["A-S"] || x.Id == seed.Variants["A-M"]).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.DefaultSalePrice, 450m).SetProperty(x => x.DefaultListPrice, 550m));
        await db.ChannelOffers.Where(x => x.TenantId == seed.TenantId && x.VariantId == seed.Variants["A-M"]).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.FollowsPanelPrice, (bool?)false));
        // B-S: no Trendyol codes left (link gone).
        await db.MarketplaceVariantLinks.Where(x => x.TenantId == seed.TenantId && x.VariantId == seed.Variants["B-S"]).ExecuteDeleteAsync();
        // B-M: Trendyol refused exactly the price that would go now.
        var line = (await new PriceInventoryComposer(db).BuildAsync(seed.TenantId, connectionId, new() { Automatic = true, ResendVariantIds = [seed.Variants["B-M"]], ResendPrice = true }, CancellationToken.None)).Value!.Lines.Single();
        var fingerprint = TrendyolPriceRefusal.Fingerprint(line.Barcode, line.PriceHash, line.SalePrice, line.ListPrice);
        db.OperationalIssues.Add(new OperationalIssue
        {
            Id = Guid.CreateVersion7(),
            TenantId = seed.TenantId,
            DedupeKey = TrendyolPriceRefusal.Key(connectionId, seed.Variants["B-M"]),
            Code = TrendyolPriceRefusal.Code,
            Summary = TrendyolPriceRefusal.Summary(line.Barcode, line.SalePrice, line.ListPrice, "Fiyat hatalı", fingerprint),
            Status = IssueStatus.Open,
            FirstSeenAt = DateTimeOffset.UtcNow,
            LastSeenAt = DateTimeOffset.UtcNow,
            OccurrenceCount = 1
        });
        await db.SaveChangesAsync();

        var preview = await Service(db).PreviewStockResendAsync(seed.TenantId, new([seed.CardA], IncludePrice: true), CancellationToken.None);
        var resend = await Service(db).EnqueueStockResendAsync(seed.TenantId, null, new([seed.CardA], IncludePrice: true), $"r-{Guid.NewGuid():N}", "test", CancellationToken.None);

        var rows = Assert.Single(preview.Value!.Connections).Variants.ToDictionary(x => x.VariantId);
        Assert.Equal((450m, 550m), (rows[seed.Variants["A-S"]].SalePrice, rows[seed.Variants["A-S"]].ListPrice));
        Assert.Equal((500m, 600m), (rows[seed.Variants["A-M"]].SalePrice, rows[seed.Variants["A-M"]].ListPrice));
        Assert.Equal(StockResendRowStates.NotLinked, rows[seed.Variants["B-S"]].State);
        Assert.Equal(StockResendRowStates.Send, rows[seed.Variants["B-M"]].State);
        Assert.Null(rows[seed.Variants["B-M"]].SalePrice);
        Assert.Equal(TrendyolPriceRefusal.StockOnlyNote, rows[seed.Variants["B-M"]].PriceNote);
        var payload = JsonSerializer.Deserialize<PriceInventoryJobPayload>((await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == Assert.Single(resend.Value!.Jobs).JobId)).PayloadJson)!;
        Assert.DoesNotContain(payload.Lines, x => x.VariantId == seed.Variants["B-S"]);
        var refused = payload.Lines.Single(x => x.VariantId == seed.Variants["B-M"]);
        Assert.True(refused.PriceOmitted && refused.PriceHeld && !refused.QuantityOmitted);
        Assert.Equal(450m, payload.Lines.Single(x => x.VariantId == seed.Variants["A-S"]).SalePrice);
        Assert.Equal(500m, payload.Lines.Single(x => x.VariantId == seed.Variants["A-M"]).SalePrice);
    }

    // The window's choice of marketplaces: only the chosen ones get a job; a chosen one that is closed is refused with its
    // reason, and one that is not the tenant's (another tenant's, or unknown) is refused by name, never sent.
    [PostgreSqlFact]
    public async Task ChosenConnections_OnlyThoseGo_AClosedOrForeignOneIsRefusedWithItsReason()
    {
        var seed = await SeedAsync(new ConnectionSpec("TRENDYOL"), new ConnectionSpec("N11"), new ConnectionSpec("HEPSIBURADA", Writes: false));
        var other = await SeedAsync(new ConnectionSpec("TRENDYOL"));
        var foreign = other.Connections["TRENDYOL"];
        await using var db = fixture.CreateContext();

        var chosen = new[] { seed.Connections["N11"], seed.Connections["HEPSIBURADA"], foreign };
        var resend = await Service(db).EnqueueStockResendAsync(seed.TenantId, null, new([seed.CardA], IncludePrice: true, ConnectionIds: chosen), $"r-{Guid.NewGuid():N}", "test", CancellationToken.None);

        Assert.True(resend.Succeeded, resend.Error?.Message);
        Assert.Equal("N11", Assert.Single(resend.Value!.Jobs).PlatformCode);
        Assert.Contains(resend.Value.Skipped, x => x.ConnectionId == seed.Connections["HEPSIBURADA"] && !string.IsNullOrWhiteSpace(x.Reason));
        Assert.Contains(resend.Value.Skipped, x => x.ConnectionId == foreign && x.Reason == StockResendPolicy.ConnectionNotFoundMessage);
        Assert.DoesNotContain(resend.Value.Skipped, x => x.ConnectionId == seed.Connections["TRENDYOL"]);
        Assert.Equal(1, await db.IntegrationJobs.CountAsync(x => x.TenantId == seed.TenantId));
        Assert.False(await db.IntegrationJobs.AnyAsync(x => x.TenantId == other.TenantId || x.ConnectionId == foreign));
        var onlyForeign = await Service(db).EnqueueStockResendAsync(other.TenantId, null, new([other.CardA], ConnectionIds: [seed.Connections["TRENDYOL"]]), $"r-{Guid.NewGuid():N}", "test", CancellationToken.None);
        Assert.Equal(StockResendPolicy.NothingToSendCode, onlyForeign.Error?.Code);
        Assert.False(await db.IntegrationJobs.AnyAsync(x => x.TenantId == other.TenantId));
    }

    // Review of 15 Dec 2026 (D-1): a marketplace choice that holds only empty ids is not "every marketplace": the preview and
    // the send answer 422 and nothing is queued. An empty id beside a real one is dropped the same way for the build and for
    // the request's key (the same click with or without it is one request).
    [PostgreSqlFact]
    public async Task ChosenConnections_OnlyEmptyIds_AreRefused_NothingIsQueued()
    {
        var seed = await SeedAsync(new ConnectionSpec("TRENDYOL"), new ConnectionSpec("N11"));
        await using var db = fixture.CreateContext();
        var key = $"r-{Guid.NewGuid():N}";

        foreach (var includePrice in new[] { false, true })
        {
            var request = new StockResendRequest([seed.CardA], IncludePrice: includePrice, ConnectionIds: [Guid.Empty, Guid.Empty]);
            var preview = await Service(db).PreviewStockResendAsync(seed.TenantId, request, CancellationToken.None);
            var resend = await Service(db).EnqueueStockResendAsync(seed.TenantId, null, request, key, "test", CancellationToken.None);
            Assert.Equal(("VALIDATION_FAILED", 422, StockResendPolicy.NoMarketplaceChosenMessage), (preview.Error?.Code, preview.Error?.Status, preview.Error?.Message));
            Assert.Equal(("VALIDATION_FAILED", 422, StockResendPolicy.NoMarketplaceChosenMessage), (resend.Error?.Code, resend.Error?.Status, resend.Error?.Message));
        }
        Assert.False(await db.IntegrationJobs.AnyAsync(x => x.TenantId == seed.TenantId));
        Assert.False(await db.AuditLogs.AnyAsync(x => x.TenantId == seed.TenantId));

        var n11 = seed.Connections["N11"];
        var withEmpty = await Service(db).EnqueueStockResendAsync(seed.TenantId, null, new([seed.CardA], ConnectionIds: [Guid.Empty, n11]), key, "test", CancellationToken.None);
        var without = await Service(db).EnqueueStockResendAsync(seed.TenantId, null, new([seed.CardA], ConnectionIds: [n11]), key, "test", CancellationToken.None);
        Assert.True(withEmpty.Succeeded, withEmpty.Error?.Message);
        Assert.Equal("N11", Assert.Single(withEmpty.Value!.Jobs).PlatformCode);
        Assert.True(without.Value!.Replayed);
        Assert.Equal(withEmpty.Value.Jobs[0].JobId, Assert.Single(without.Value.Jobs).JobId);
        Assert.Equal(1, await db.IntegrationJobs.CountAsync(x => x.TenantId == seed.TenantId));
    }

    // Review of 15 Dec 2026 (D-3): n11 keeps the stock of an n11depom SKU itself, so "Stok ve Fiyat" sends its price alone.
    // The window shows no quantity for that line (it showed the panel stock), and the stock-only request leaves it out.
    [PostgreSqlFact]
    public async Task WithPrice_N11DepotSku_ShowsNoQuantity_BecauseOnlyThePriceGoes()
    {
        var seed = await SeedAsync(new ConnectionSpec("N11"));
        await using var db = fixture.CreateContext();
        var depot = seed.Variants["A-S"];
        await db.MarketplaceVariantLinks.Where(x => x.TenantId == seed.TenantId && x.VariantId == depot).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.FulfilledByMarketplace, (bool?)true));
        // The price n11 holds is not the one in force (a depot SKU whose price is current has nothing to send).
        await db.ChannelOffers.Where(x => x.TenantId == seed.TenantId && x.VariantId == depot).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastPriceHash, (string?)null));

        var withPrice = await Service(db).PreviewStockResendAsync(seed.TenantId, new([seed.CardA], IncludePrice: true), CancellationToken.None);
        var stockOnly = await Service(db).PreviewStockResendAsync(seed.TenantId, new([seed.CardA]), CancellationToken.None);
        var resend = await Service(db).EnqueueStockResendAsync(seed.TenantId, null, new([seed.CardA], IncludePrice: true), $"r-{Guid.NewGuid():N}", "test", CancellationToken.None);

        var rows = Assert.Single(withPrice.Value!.Connections).Variants.ToDictionary(x => x.VariantId);
        Assert.Equal(StockResendRowStates.Send, rows[depot].State);
        Assert.Null(rows[depot].Quantity);
        Assert.Equal(500m, rows[depot].SalePrice);
        Assert.Equal(StockResendRowStates.Send, rows[seed.Variants["A-M"]].State);
        Assert.NotNull(rows[seed.Variants["A-M"]].Quantity);
        var line = JsonSerializer.Deserialize<PriceInventoryJobPayload>((await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == Assert.Single(resend.Value!.Jobs).JobId)).PayloadJson)!.Lines.Single(x => x.VariantId == depot);
        Assert.True(line.QuantityOmitted && !line.PriceOmitted);
        Assert.Equal(StockResendRowStates.NotSent, Assert.Single(stockOnly.Value!.Connections).Variants.Single(x => x.VariantId == depot).State);
    }

    // Review of 15 Dec 2026 (D-4): the refusals speak of both kinds of request; the codes are as before.
    [PostgreSqlFact]
    public async Task Refusals_AreWordedForStockAndForStockAndPrice()
    {
        var seed = await SeedAsync(new ConnectionSpec("TRENDYOL", Writes: false));
        await using var db = fixture.CreateContext();

        var nothing = await Service(db).EnqueueStockResendAsync(seed.TenantId, null, new([seed.CardA], IncludePrice: true), $"r-{Guid.NewGuid():N}", "test", CancellationToken.None);

        Assert.Equal((StockResendPolicy.NothingToSendCode, 422), (nothing.Error?.Code, nothing.Error?.Status));
        Assert.StartsWith("Pazaryerine gönderilecek satır yok: ", nothing.Error!.Message);
        Assert.Contains("stok, fiyat ya da ikisi", StockResendPolicy.InProgressMessage);
        Assert.Equal("STOCK_RESEND_IN_PROGRESS", StockResendPolicy.InProgressCode);
        Assert.Equal("STOCK_RESEND_NOTHING_TO_SEND", StockResendPolicy.NothingToSendCode);
    }

    // Keys: a stock-only and a stock-and-price request never answer for each other (same Idempotency-Key), the same click
    // again replays its own jobs, and any open resend refuses another request (409) whatever its kind.
    [PostgreSqlFact]
    public async Task Dedup_SeparatesStockOnlyFromStockAndPrice_AndRefusesWhileOpen()
    {
        var seed = await SeedAsync(new ConnectionSpec("TRENDYOL"));
        await using var db = fixture.CreateContext();
        var key = $"r-{Guid.NewGuid():N}";

        var stock = await Service(db).EnqueueStockResendAsync(seed.TenantId, null, new([seed.CardA]), key, "test", CancellationToken.None);
        var priceWhileOpen = await Service(db).EnqueueStockResendAsync(seed.TenantId, null, new([seed.CardA], IncludePrice: true), key, "test", CancellationToken.None);
        Assert.True(stock.Succeeded, stock.Error?.Message);
        Assert.Equal(StockResendPolicy.InProgressCode, priceWhileOpen.Error?.Code);
        Assert.Equal(409, priceWhileOpen.Error!.Status);

        await db.IntegrationJobs.Where(x => x.TenantId == seed.TenantId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Succeeded));
        var price = await Service(db).EnqueueStockResendAsync(seed.TenantId, null, new([seed.CardA], IncludePrice: true), key, "test", CancellationToken.None);
        var priceAgain = await Service(db).EnqueueStockResendAsync(seed.TenantId, null, new([seed.CardA], IncludePrice: true), key, "test", CancellationToken.None);
        var stockAgain = await Service(db).EnqueueStockResendAsync(seed.TenantId, null, new([seed.CardA]), key, "test", CancellationToken.None);

        Assert.False(price.Value!.Replayed);
        Assert.NotEqual(stock.Value!.Jobs[0].JobId, price.Value.Jobs[0].JobId);
        Assert.True(priceAgain.Value!.Replayed);
        Assert.Equal(price.Value.Jobs[0].JobId, priceAgain.Value.Jobs[0].JobId);
        Assert.True(stockAgain.Value!.Replayed);
        Assert.Equal(stock.Value.Jobs[0].JobId, stockAgain.Value.Jobs[0].JobId);
        var keys = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == seed.TenantId).Select(x => x.JobDedupKey).ToListAsync();
        Assert.Equal(2, keys.Distinct().Count());
        Assert.Contains($"stock-resend:{StockResendPolicy.PricePart}{RequestHash(key)}:{seed.Connections["TRENDYOL"]:N}", keys);
    }

    // ---- "Fiyat" (owner, 18 Dec 2026: "İster tek stok, ister fiyat, ister ikisi de") ----

    // Trendyol takes the price alone: every line carries the price in force and no quantity (the stock held, not settled), the
    // job names its kind and has keys of its own, and the window shows the price pair only and says the stock stays.
    [PostgreSqlFact]
    public async Task PriceOnly_Trendyol_SendsThePriceAlone_TheStockHeld()
    {
        var seed = await SeedAsync(new ConnectionSpec("TRENDYOL"));
        var connectionId = seed.Connections["TRENDYOL"];
        await using var db = fixture.CreateContext();
        var key = $"r-{Guid.NewGuid():N}";

        var preview = await Service(db).PreviewStockResendAsync(seed.TenantId, new([seed.CardA], Kind: StockResendKinds.Price), CancellationToken.None);
        var resend = await Service(db).EnqueueStockResendAsync(seed.TenantId, null, new([seed.CardA], Kind: StockResendKinds.Price), key, "test", CancellationToken.None);

        Assert.True(preview.Succeeded, preview.Error?.Message);
        Assert.Equal((StockResendKinds.Price, true), (preview.Value!.Kind, preview.Value.IncludePrice));
        Assert.Equal((StockResendPolicy.PriceOnlyNote, StockResendPolicy.PriceWarning), (preview.Value.PriceNote, preview.Value.Warning));
        var shown = Assert.Single(preview.Value.Connections);
        Assert.Equal((false, true, StockResendPolicy.PriceAloneStoreNote), (shown.WritesStock, shown.WritesPrice, shown.PriceNote));
        Assert.Equal((4, 4), (shown.SendCount, shown.PriceCount));
        Assert.All(shown.Variants, row => Assert.Equal((StockResendRowStates.Send, (decimal?)null, (decimal?)500m), (row.State, row.Quantity, row.SalePrice)));
        var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == Assert.Single(resend.Value!.Jobs).JobId);
        Assert.Equal($"stock-resend:{StockResendPolicy.PriceOnlyPart}{RequestHash(key)}:{connectionId:N}", job.JobDedupKey);
        var payload = JsonSerializer.Deserialize<PriceInventoryJobPayload>(job.PayloadJson)!;
        Assert.Equal((false, true, true, StockResendKinds.Price), (payload.HoldPrice, payload.HoldStock, payload.ResendPrice, payload.ResendKind));
        Assert.All(payload.Lines, line => Assert.True(line.QuantityOmitted && line.StockHeld && !line.PriceOmitted && line.SalePrice == 500m));
        // The request is the one "Platformlarda Güncelle" with the price alone builds for the same offers, the price mark bypassed.
        var panel = await new PriceInventoryComposer(db).BuildAsync(seed.TenantId, connectionId, new() { Automatic = true, HoldStock = true, ResendVariantIds = seed.ModelVariants, ResendPrice = true }, CancellationToken.None);
        Assert.Equal(panel.Value!.PayloadJson, payload.PayloadJson);
        Assert.DoesNotContain("quantity", payload.PayloadJson, StringComparison.Ordinal);
        Assert.Contains(", fiyat;", (await db.AuditLogs.AsNoTracking().SingleAsync(x => x.TenantId == seed.TenantId)).Reason);
    }

    // Every other marketplace takes no price without its stock: "Fiyat" sends exactly what "Stok ve Fiyat" sends there (the panel
    // stock with the price in force), and the window says so for that store instead of doing it silently.
    [PostgreSqlTheory]
    [InlineData("HEPSIBURADA")]
    [InlineData("N11")]
    [InlineData("PAZARAMA")]
    [InlineData("PTTAVM")]
    [InlineData("SHOPIFY")]
    public async Task PriceOnly_OnAStoreThatNeedsTheStock_SendsThePanelStockWithIt_AndSaysSo(string platform)
    {
        var seed = await SeedAsync(new ConnectionSpec(platform));
        var connectionId = seed.Connections[platform];
        await using var db = fixture.CreateContext();

        var preview = await Service(db).PreviewStockResendAsync(seed.TenantId, new([seed.CardA], Kind: StockResendKinds.Price), CancellationToken.None);
        var resend = await Service(db).EnqueueStockResendAsync(seed.TenantId, null, new([seed.CardA], Kind: StockResendKinds.Price), $"r-{Guid.NewGuid():N}", "test", CancellationToken.None);

        var shown = Assert.Single(preview.Value!.Connections);
        Assert.Equal((true, true), (shown.WritesStock, shown.WritesPrice));
        Assert.Equal(StockResendPolicy.PriceWithStockStoreNote(platform), shown.PriceNote);
        Assert.EndsWith("fiyatı stokla birlikte alır: fiyatla birlikte paneldeki güncel stok da gönderilir.", shown.PriceNote);
        Assert.Equal(StockResendPolicy.PriceWithStockWarning, preview.Value.Warning);
        var payload = JsonSerializer.Deserialize<PriceInventoryJobPayload>((await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == Assert.Single(resend.Value!.Jobs).JobId)).PayloadJson)!;
        Assert.Equal((false, false, true), (payload.HoldPrice, payload.HoldStock, payload.ResendPrice));
        foreach (var (key, quantity) in Expected) Assert.Equal(quantity, QuantityOf(seed, payload, key));
        Assert.All(payload.Lines, line => Assert.False(line.QuantityOmitted));
        var withPrice = await new PriceInventoryComposer(db).BuildAsync(seed.TenantId, connectionId, new() { Automatic = true, ResendVariantIds = seed.ModelVariants, ResendPrice = true }, CancellationToken.None);
        Assert.Equal(withPrice.Value!.PayloadJson, payload.PayloadJson);
    }

    // "Fiyat" passes the same gates: a store whose automatic writes are closed (either policy) or whose external writes are off
    // is skipped with its reason and gets no job; with nothing open the request is refused and nothing is queued.
    [PostgreSqlFact]
    public async Task PriceOnly_TheWriteGatesRefuseAClosedStore()
    {
        var seed = await SeedAsync(new ConnectionSpec("TRENDYOL", AutomaticOpen: false), new ConnectionSpec("N11", Writes: false));
        await using var db = fixture.CreateContext();

        var preview = await Service(db).PreviewStockResendAsync(seed.TenantId, new([seed.CardA], Kind: StockResendKinds.Price), CancellationToken.None);
        var resend = await Service(db).EnqueueStockResendAsync(seed.TenantId, null, new([seed.CardA], Kind: StockResendKinds.Price), $"r-{Guid.NewGuid():N}", "test", CancellationToken.None);

        Assert.All(preview.Value!.Connections, connection => Assert.False(connection.Eligible));
        Assert.Contains(preview.Value.Connections, connection => connection.SkipReason == "Otomatik fiyat-stok yazması kapalı; atlandı.");
        Assert.Equal((StockResendPolicy.NothingToSendCode, 422), (resend.Error?.Code, resend.Error?.Status));
        Assert.DoesNotContain(" · ", resend.Error!.Message, StringComparison.Ordinal);
        Assert.False(await db.IntegrationJobs.AnyAsync(x => x.TenantId == seed.TenantId));
    }

    // A kind that is not one of the three is refused (422) before anything is read or queued; Kind wins over an older web's IncludePrice.
    [PostgreSqlFact]
    public async Task AnUnknownKind_IsRefused_AndTheKindWinsOverIncludePrice()
    {
        var seed = await SeedAsync(new ConnectionSpec("TRENDYOL"));
        await using var db = fixture.CreateContext();

        var unknown = await Service(db).EnqueueStockResendAsync(seed.TenantId, null, new([seed.CardA], Kind: "PRICE_ONLY"), $"r-{Guid.NewGuid():N}", "test", CancellationToken.None);
        var stock = await Service(db).PreviewStockResendAsync(seed.TenantId, new([seed.CardA], IncludePrice: true, Kind: StockResendKinds.Stock), CancellationToken.None);

        Assert.Equal(("VALIDATION_FAILED", 422, StockResendPolicy.UnknownKindMessage), (unknown.Error?.Code, unknown.Error?.Status, unknown.Error?.Message));
        Assert.False(await db.IntegrationJobs.AnyAsync(x => x.TenantId == seed.TenantId));
        Assert.Equal((StockResendKinds.Stock, false), (stock.Value!.Kind, stock.Value.IncludePrice));
        Assert.All(Assert.Single(stock.Value.Connections).Variants, row => Assert.Null(row.SalePrice));
    }

    // "Pazaryerinde Şu An": the newest of a send the marketplace confirmed, the nightly read and the owner's comparison, with its
    // time and source; a LEGACY lane (the panel's own marks) and a variant never read are unknown, never the send marks or 0.
    // "Son gönderilen" reads the model rows only while the offer write model's mirror is on (F4, OfferConfirmedReader). The preview
    // runs under a model of its own, both ways (PostgreSqlTenantIsolationFixture.UseService), so it states which mirror it means
    // (20 Dec 2026: it once took the process-wide model another test's host had configured; that static is gone, each container now
    // holds its own).
    [PostgreSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Preview_ShowsWhatTheMarketplaceIsLastKnownToHold_UnknownStaysUnknown(bool mirror)
    {
        var seed = await SeedAsync(new ConnectionSpec("TRENDYOL"));
        var connectionId = seed.Connections["TRENDYOL"];
        var (t1, t2, t3) = (DateTimeOffset.Parse("2026-12-10T08:00:00Z"), DateTimeOffset.Parse("2026-12-12T21:30:00Z"), DateTimeOffset.Parse("2026-12-14T10:00:00Z"));
        await using (var db = fixture.CreateContext())
        {
            var offers = await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == seed.TenantId).ToDictionaryAsync(x => x.VariantId, x => x.Id);
            OfferWriteState State(string key) => new()
            {
                OfferId = offers[seed.Variants[key]],
                TenantId = seed.TenantId,
                ConnectionId = connectionId,
                VariantId = seed.Variants[key],
                StockMode = OfferLaneModes.Send,
                StockConfirmedState = OfferConfirmedStates.None,
                PriceConfirmedState = OfferConfirmedStates.None,
                CreatedAt = t1,
                UpdatedAt = t1
            };
            // A-S: a confirmed send (3 at t1), then the nightly read saw 5 and 480 TL (t2): the read is newer.
            var sent = State("A-S");
            (sent.StockConfirmed, sent.StockConfirmedState, sent.StockConfirmedAt) = (3m, OfferConfirmedStates.Confirmed, t1);
            (sent.ObservedStock, sent.ObservedSale, sent.ObservedAt) = (5m, 480m, t2);
            // A-M: LEGACY only (seeded from the panel's own marks): unknown. As live, the row is the offer's own LastSent* copied
            // (OfferWriteModel.SeedLegacy), so the offer carries the same marks.
            var legacy = State("A-M");
            (legacy.StockConfirmed, legacy.StockConfirmedState, legacy.StockConfirmedAt, legacy.PriceConfirmedSale, legacy.PriceConfirmedList, legacy.PriceConfirmedState, legacy.PriceConfirmedAt) = (9m, OfferConfirmedStates.Legacy, t1, 500m, 600m, OfferConfirmedStates.Legacy, t1);
            db.OfferWriteStates.AddRange(sent, legacy);
            var legacyOffer = await db.ChannelOffers.SingleAsync(x => x.Id == offers[seed.Variants["A-M"]]);
            (legacyOffer.LastSentQuantity, legacyOffer.LastSentSalePrice, legacyOffer.LastSentListPrice, legacyOffer.LastSentAt) = (9m, 500m, 600m, t1);
            // B-S: the owner's comparison read 4 and 450 TL at t3; a nightly read's row and a failed run say nothing here.
            var run = new MarketplaceComparisonRun
            {
                Id = Guid.CreateVersion7(),
                TenantId = seed.TenantId,
                ConnectionId = connectionId,
                BatchId = Guid.CreateVersion7(),
                Scope = "ALL",
                Fields = "STOCK,SALE_PRICE",
                Status = MarketplaceComparisonStatuses.Completed,
                CreatedAt = t3,
                CompletedAt = t3
            };
            var failed = new MarketplaceComparisonRun
            {
                Id = Guid.CreateVersion7(),
                TenantId = seed.TenantId,
                ConnectionId = connectionId,
                BatchId = Guid.CreateVersion7(),
                Scope = "ALL",
                Fields = "STOCK",
                Status = MarketplaceComparisonStatuses.Failed,
                CreatedAt = t3.AddHours(1)
            };
            db.MarketplaceComparisonRuns.AddRange(run, failed);
            var cells = JsonSerializer.Serialize(new[] { new MarketplaceComparisonCell(MarketplaceComparisonFields.Stock, MarketplaceComparisonOutcomes.Different, "2", "4", null),
                new MarketplaceComparisonCell(MarketplaceComparisonFields.SalePrice, MarketplaceComparisonOutcomes.Different, "500", "450", null) }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            db.MarketplaceComparisonRows.AddRange(
                new MarketplaceComparisonRow { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, RunId = run.Id, Outcome = MarketplaceComparisonOutcomes.Different, Field = MarketplaceComparisonFields.Stock, VariantId = seed.Variants["B-S"], MarketplaceValue = "4", Cells = cells },
                new MarketplaceComparisonRow { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, RunId = failed.Id, Outcome = MarketplaceComparisonOutcomes.Different, Field = MarketplaceComparisonFields.Stock, VariantId = seed.Variants["B-M"], MarketplaceValue = "8" });
            await db.SaveChangesAsync();
        }
        // The live process's mirror is on (compose.production.yaml); a fixed shadow's is off unless set. 10 s for the model read,
        // as the golden tests give it: at the default 3 s a slow runner would fall back to LastSent* without a word. Put in place before
        // the context is made: a context carries the container it was made with.
        using (PostgreSqlTenantIsolationFixture.UseService(new OfferWriteModel(enabled: true, logger: null, timeout: TimeSpan.FromSeconds(10)) { Mirror = mirror }))
        await using (var db = fixture.CreateContext())
        {
            var preview = await Service(db).PreviewStockResendAsync(seed.TenantId, new([seed.CardA], Kind: StockResendKinds.StockAndPrice), CancellationToken.None);

            var rows = Assert.Single(preview.Value!.Connections).Variants.ToDictionary(x => x.VariantId);
            var read = rows[seed.Variants["A-S"]];
            Assert.Equal((5m, t2, StockResendKnownSources.Read), (read.MarketQuantity, read.MarketQuantityAt, read.MarketQuantitySource));
            Assert.Equal((480m, t2, StockResendKnownSources.Read), (read.MarketSalePrice, read.MarketPriceAt, read.MarketPriceSource));
            var legacy = rows[seed.Variants["A-M"]];
            Assert.Equal(((decimal?)null, (DateTimeOffset?)null, (decimal?)null), (legacy.MarketQuantity, legacy.MarketQuantityAt, legacy.MarketSalePrice));
            var compared = rows[seed.Variants["B-S"]];
            Assert.Equal((4m, t3, StockResendKnownSources.Comparison), (compared.MarketQuantity, compared.MarketQuantityAt, compared.MarketQuantitySource));
            Assert.Equal((450m, StockResendKnownSources.Comparison), (compared.MarketSalePrice, compared.MarketPriceSource));
            Assert.Null(rows[seed.Variants["B-M"]].MarketQuantity);
            // The panel's own marks are still there and still not read as the marketplace's value: "Son gönderilen" shows them, the
            // offer's LastSent* with the mirror off and the model row's LEGACY lanes with it on (F4), the same either way.
            Assert.Equal(((decimal?)9m, (decimal?)500m, (decimal?)600m, (DateTimeOffset?)t1), (legacy.LastSentQuantity, legacy.LastSentSalePrice, legacy.LastSentListPrice, legacy.LastSentAt));
        }
    }

    // 24-5: a read counts from when it began, not from when it ended: a send the marketplace confirmed while the whole list was
    // still being read is newer than what the read saw before it. A send confirmed before the read began is older, as before.
    [PostgreSqlTheory]
    [InlineData(2, false, 6)]
    [InlineData(-2, false, 8)]
    [InlineData(2, true, 6)]
    [InlineData(-2, true, 8)]
    public async Task KnownValue_ASendConfirmedWhileTheReadRan_IsNewerThanTheRead(int confirmedMinutesAfterStart, bool nightly, int expected)
    {
        var seed = await SeedAsync(new ConnectionSpec("TRENDYOL"));
        var connectionId = seed.Connections["TRENDYOL"];
        var variantId = seed.Variants["B-M"];
        var began = DateTimeOffset.Parse("2026-12-14T10:00:00Z");
        var ended = began.AddMinutes(12);
        await using (var db = fixture.CreateContext())
        {
            var read = new MarketplaceComparisonRun
            {
                Id = Guid.CreateVersion7(),
                TenantId = seed.TenantId,
                ConnectionId = connectionId,
                BatchId = Guid.CreateVersion7(),
                Scope = "ALL",
                Fields = "STOCK",
                Status = MarketplaceComparisonStatuses.Completed,
                Purpose = nightly ? MarketplaceComparisonPurposes.NightlyRead : MarketplaceComparisonPurposes.Manual,
                CreatedAt = began.AddMinutes(-1),
                StartedAt = began,
                CompletedAt = ended
            };
            var state = new OfferWriteState
            {
                OfferId = await db.ChannelOffers.Where(x => x.TenantId == seed.TenantId && x.VariantId == variantId).Select(x => x.Id).SingleAsync(),
                TenantId = seed.TenantId,
                ConnectionId = connectionId,
                VariantId = variantId,
                StockMode = OfferLaneModes.Send,
                StockConfirmed = 6m,
                StockConfirmedState = OfferConfirmedStates.Confirmed,
                StockConfirmedAt = began.AddMinutes(confirmedMinutesAfterStart),
                PriceConfirmedState = OfferConfirmedStates.None,
                CreatedAt = began,
                UpdatedAt = began
            };
            db.MarketplaceComparisonRuns.Add(read);
            if (nightly)
            {
                var run = new FullStockReconcileRun
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = seed.TenantId,
                    ConnectionId = connectionId,
                    Status = FullStockReconcilePolicy.Completed,
                    Trigger = FullStockReconcilePolicy.ScheduledTrigger,
                    Mode = FullStockReconcileModes.Diff,
                    RequestKey = "known-value",
                    PlannedJson = "[]",
                    ReadComparisonRunId = read.Id,
                    CreatedAt = began.AddMinutes(-1)
                };
                db.FullStockReconcileRuns.Add(run);
                (state.ObservedStock, state.ObservedAt, state.ObservedRunId) = (8m, ended, run.Id);
            }
            else db.MarketplaceComparisonRows.Add(new MarketplaceComparisonRow { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, RunId = read.Id, Outcome = MarketplaceComparisonOutcomes.Different, Field = MarketplaceComparisonFields.Stock, VariantId = variantId, MarketplaceValue = "8" });
            db.OfferWriteStates.Add(state);
            await db.SaveChangesAsync();
        }

        await using var check = fixture.CreateContext();
        var known = (await StockResendKnownValues.ReadAsync(check, seed.TenantId, connectionId, [variantId], CancellationToken.None)).Values[variantId].Stock!;
        Assert.Equal(((decimal)expected, expected == 6 ? began.AddMinutes(confirmedMinutesAfterStart) : began), (known.Value, known.At));
    }

    // Review of 18 Dec 2026 (F3): Hepsiburada's inventory-uploads requires availableStock beside price and the adapter has no
    // price-only upload, so "Platformlarda Güncelle" with the price alone sends the panel stock with it there (one full job,
    // no held stock), while Trendyol still gets the price alone; a held stock on Hepsiburada is refused by the composer, so no
    // line with a price and no stock is ever built for it.
    [PostgreSqlFact]
    public async Task PanelPriceOnly_Hepsiburada_SendsThePanelStockWithIt_AndAHeldStockIsRefused()
    {
        var seed = await SeedAsync(new ConnectionSpec("HEPSIBURADA"), new ConnectionSpec("TRENDYOL"));
        await using var db = fixture.CreateContext();
        // The offers due again (the baseline marked them sent), so the panel send has something to build.
        await db.ChannelOffers.Where(x => x.TenantId == seed.TenantId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastPriceHash, (string?)null).SetProperty(x => x.LastStockProjectionVersion, (long?)null));

        var hepsiburada = await Service(db).EnqueueProductPriceInventorySyncAsync(seed.TenantId, seed.CardA, seed.Connections["HEPSIBURADA"], $"k-{Guid.NewGuid():N}", "test", CancellationToken.None, price: true, stock: false);
        var trendyol = await Service(db).EnqueueProductPriceInventorySyncAsync(seed.TenantId, seed.CardA, seed.Connections["TRENDYOL"], $"k-{Guid.NewGuid():N}", "test", CancellationToken.None, price: true, stock: false);
        var held = await new PriceInventoryComposer(db).BuildAsync(seed.TenantId, seed.Connections["HEPSIBURADA"], new() { ProductId = seed.CardA, HoldStock = true }, CancellationToken.None);

        Assert.True(hepsiburada.Succeeded, hepsiburada.Error?.Message);
        var hbJob = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == hepsiburada.Value);
        var hbPayload = JsonSerializer.Deserialize<PriceInventoryJobPayload>(hbJob.PayloadJson)!;
        Assert.Equal((false, false), (hbPayload.HoldPrice, hbPayload.HoldStock));
        Assert.False(hbJob.JobDedupKey.EndsWith(":price", StringComparison.Ordinal));
        Assert.NotEmpty(hbPayload.Lines);
        Assert.All(hbPayload.Lines, line => Assert.False(line.QuantityOmitted || line.PriceOmitted || line.StockHeld));
        Assert.Contains("AvailableStock", hbPayload.PayloadJson, StringComparison.OrdinalIgnoreCase);
        var tyPayload = JsonSerializer.Deserialize<PriceInventoryJobPayload>((await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == trendyol.Value)).PayloadJson)!;
        Assert.True(tyPayload.HoldStock);
        Assert.All(tyPayload.Lines, line => Assert.True(line.QuantityOmitted && !line.PriceOmitted));
        Assert.Equal("PRICE_INVENTORY_FIELDS_UNSUPPORTED", held.Error?.Code);
    }

    // Through the worker (Trendyol): a stock-and-price job rebuilds its request with the price (RebuildAsync carries
    // ResendPrice), passes the automatic write gates as the stock resend does, sends price and stock in one request, logs the
    // trigger and records the price Trendyol confirmed. With the automatic price policy off the job is blocked: nothing goes.
    // "Fiyat" (18 Dec 2026) takes the same path and the same gates: its rebuild holds the stock (HoldStock), so the one item
    // carries the prices and no quantity, and Trendyol's stock mark stays as it was.
    [PostgreSqlTheory]
    [InlineData(true, null)]
    [InlineData(false, null)]
    [InlineData(true, StockResendKinds.Price)]
    [InlineData(false, StockResendKinds.Price)]
    public async Task WithPriceJob_SendsPriceAndStock_UnderTheAutomaticWriteGates(bool pricePolicyOpen, string? kind)
    {
        var run = new GoldenRun(fixture, "TRENDYOL") { ConnectionSettingsJson = "{\"ExternalWritesEnabled\":true}" };
        run.Settings["FeatureFlags:ExternalWrites"] = "true";
        Guid cardId = Guid.Empty;
        await run.SeedAsync(db =>
        {
            var product = new Product { Id = run.NewId(), TenantId = run.Tenant.Id, Title = "Kazak", Status = ProductStatus.Active, CreatedAt = JobGolden.Start, UpdatedAt = JobGolden.Start };
            cardId = product.Id;
            db.Products.Add(product);
            var variant = new ProductVariant
            {
                Id = run.NewId(),
                TenantId = run.Tenant.Id,
                ProductId = product.Id,
                Sku = $"{Model}-S",
                SkuNormalized = $"{Model}-S",
                Barcode = "869300000011",
                BarcodeNormalized = "869300000011",
                ModelCode = Model,
                OptionSignature = "Renk=Siyah|Beden=S",
                CreatedAt = JobGolden.Start,
                UpdatedAt = JobGolden.Start
            };
            db.ProductVariants.Add(variant);
            db.InventoryItems.Add(new InventoryItem { Id = run.NewId(), TenantId = run.Tenant.Id, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 4, Available = 4, ProjectionVersion = 5 });
            db.ChannelOffers.Add(new ChannelOffer
            {
                Id = run.NewId(),
                TenantId = run.Tenant.Id,
                ConnectionId = run.Connection.Id,
                VariantId = variant.Id,
                ListPrice = 600m,
                SalePrice = 500m,
                Currency = "TRY",
                VatRate = 10m,
                VatInclusion = "INCLUDED",
                RoundingMode = "HALF_EVEN",
                Status = "ACTIVE"
            });
            db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink
            {
                Id = run.NewId(),
                TenantId = run.Tenant.Id,
                ConnectionId = run.Connection.Id,
                VariantId = variant.Id,
                ExternalId = variant.Barcode,
                ExternalBarcode = variant.Barcode,
                ExternalSku = variant.Sku,
                Version = 1
            });
            foreach (var policy in new[] { MarketplaceExternalWritePolicies.Price, MarketplaceExternalWritePolicies.Stock, "ORDERS" })
                db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = run.NewId(), TenantId = run.Tenant.Id, ConnectionId = run.Connection.Id, ResourceType = policy, IntervalSeconds = 0, Enabled = true, UserDefined = true });
            db.SyncCursors.Add(new SyncCursor
            {
                Id = run.NewId(),
                TenantId = run.Tenant.Id,
                ConnectionId = run.Connection.Id,
                ResourceType = OrderFreshnessGatePolicy.OrderReadCursor,
                LastAttemptAt = JobGolden.Start.AddSeconds(5),
                LastSuccessAt = JobGolden.Start.AddSeconds(10)
            });
        });
        Guid jobId;
        await using (var db = fixture.CreateContext())
        {
            await AutomaticPriceStockWrites.MarkCurrentValuesSentAsync(db, run.Tenant.Id, run.Connection.Id, "TRENDYOL", CancellationToken.None);
            await db.SaveChangesAsync();
            var queued = await Service(db, new FrozenClock(JobGolden.Start)).EnqueueStockResendAsync(run.Tenant.Id, null, new([cardId], IncludePrice: true, Kind: kind), $"r-{Guid.NewGuid():N}", "test", CancellationToken.None);
            Assert.True(queued.Succeeded, queued.Error?.Message);
            jobId = Assert.Single(queued.Value!.Jobs).JobId;
            await db.IntegrationJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Leased));
            // The owner closes the automatic price writes after queueing: the job must not send.
            if (!pricePolicyOpen)
                await db.ConnectionSyncPolicies.Where(x => x.TenantId == run.Tenant.Id && x.ResourceType == MarketplaceExternalWritePolicies.Price).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Enabled, false));
        }
        var pushes = new List<string>();
        var port = new GoldenMarketplace();
        port.Answers["inventory.Push"] = args => { pushes.Add((string)args[0]!); return AdapterResult<RemoteOperationRef>.Success(new($"batch-{pushes.Count}", "PRICE_INVENTORY", JobGolden.Start.AddMinutes(1))); };
        port.Answers["products.GetOperation"] = _ => AdapterResult<RemoteOperationStatus>.Success(new("batch-1", "COMPLETED",
            JsonNode.Parse(pushes[^1])!["items"]!.AsArray().Select(item => new RemoteOperationLine(item!["barcode"]!.GetValue<string>(), true, null, null, false)).ToList()));

        JobExecutionResult result = null!;
        for (var index = 0; index < 4; index++)
        {
            result = await RunAsync(run, port, jobId, $"price-{kind}-{pricePolicyOpen}-{index}");
            if (result.Kind != JobCompletionKind.Retry) break;
        }

        if (!pricePolicyOpen)
        {
            Assert.Equal((JobCompletionKind.Blocked, "EXTERNAL_WRITE_POLICY_DISABLED"), (result.Kind, result.ErrorCode));
            Assert.Empty(pushes);
            return;
        }
        Assert.Equal(JobCompletionKind.Succeeded, result.Kind);
        var item = Assert.Single(JsonNode.Parse(Assert.Single(pushes))!["items"]!.AsArray())!;
        if (kind == StockResendKinds.Price) Assert.Null(item["quantity"]);
        else Assert.Equal(4m, item["quantity"]!.GetValue<decimal>());
        Assert.Equal(500m, item["salePrice"]!.GetValue<decimal>());
        Assert.Equal(600m, item["listPrice"]!.GetValue<decimal>());
        await using var check = fixture.CreateContext();
        Assert.All(await check.PriceStockSendLogs.AsNoTracking().Where(x => x.TenantId == run.Tenant.Id).ToListAsync(), row => Assert.Equal(PriceStockSendTriggers.Resend, row.Trigger));
        Assert.Equal(500m, (await check.ChannelOffers.AsNoTracking().SingleAsync(x => x.TenantId == run.Tenant.Id)).LastSentSalePrice);
        if (kind == StockResendKinds.Price)
            Assert.All(await check.PriceStockSendLogs.AsNoTracking().Where(x => x.TenantId == run.Tenant.Id).ToListAsync(), row => Assert.Null(row.NewQuantity));
    }

    private async Task<JobExecutionResult> RunAsync(GoldenRun run, GoldenMarketplace port, Guid jobId, string label)
    {
        string payloadJson;
        await using (var db = fixture.CreateContext())
            payloadJson = await db.IntegrationJobs.Where(x => x.Id == jobId).Select(x => x.PayloadJson).SingleAsync();
        run.Clock.Advance(TimeSpan.FromSeconds(30));
        return await run.RunAsync(label, MarketplaceJobTypes.PriceInventorySync, port, payloadJson, jobId);
    }
}
