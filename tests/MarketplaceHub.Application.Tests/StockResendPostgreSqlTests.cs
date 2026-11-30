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
// whose marks are not current). "Stoğu Pazaryerlerine Yeniden Gönder" (StockResendPolicy) sends the panel stock of the
// chosen models again. All codes and quantities here are made up; nothing is sent to a marketplace.
[Collection("postgres-integration")]
public sealed class StockResendPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Model = "MZ040RCY";
    private const string OtherModel = "OTH001X";
    private static readonly string[] Platforms = ["TRENDYOL", "HEPSIBURADA", "N11", "PAZARAMA", "PTTAVM", "SHOPIFY"];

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
        var scan = await new PriceInventoryComposer(db).BuildAsync(seed.TenantId, connectionId, CancellationToken.None, automatic: true);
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
            var build = await new PriceInventoryComposer(db).BuildAsync(seed.TenantId, connectionId, CancellationToken.None, automatic: true, holdPrice: hold, resendVariantIds: seed.ModelVariants);
            Assert.True(build.Succeeded, build.Error?.Message);
            resend = build.Value!;
        }
        await using (var db = fixture.CreateContext())
        {
            // The same offers made due the ordinary way: their stock mark and confirmed values cleared.
            await db.ChannelOffers.Where(x => x.TenantId == seed.TenantId && x.ConnectionId == connectionId && seed.ModelVariants.Contains(x.VariantId))
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastStockProjectionVersion, (long?)null));
            var build = await new PriceInventoryComposer(db).BuildAsync(seed.TenantId, connectionId, CancellationToken.None, productId: seed.CardA, automatic: true, holdPrice: hold);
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
        var scanBefore = await new PriceInventoryComposer(db).BuildAsync(seed.TenantId, seed.Connections["TRENDYOL"], CancellationToken.None, automatic: true);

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
        var scanAfter = await new PriceInventoryComposer(db).BuildAsync(seed.TenantId, seed.Connections["TRENDYOL"], CancellationToken.None, automatic: true);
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
        var later = await Service(db).EnqueueStockResendAsync(seed.TenantId, null, new([seed.CardA]), $"r-{Guid.NewGuid():N}", "test", CancellationToken.None);
        Assert.True(later.Succeeded, later.Error?.Message);
        Assert.False(later.Value!.Replayed);
        Assert.Equal(4, await db.IntegrationJobs.CountAsync(x => x.TenantId == seed.TenantId));
        Assert.Equal(2, await db.AuditLogs.CountAsync(x => x.TenantId == seed.TenantId && x.Action == "STOCK_RESEND_REQUESTED"));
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

    private async Task<JobExecutionResult> RunAsync(GoldenRun run, GoldenMarketplace port, Guid jobId, string label)
    {
        string payloadJson;
        await using (var db = fixture.CreateContext())
            payloadJson = await db.IntegrationJobs.Where(x => x.Id == jobId).Select(x => x.PayloadJson).SingleAsync();
        run.Clock.Advance(TimeSpan.FromSeconds(30));
        return await run.RunAsync(label, MarketplaceJobTypes.PriceInventorySync, port, payloadJson, jobId);
    }
}
