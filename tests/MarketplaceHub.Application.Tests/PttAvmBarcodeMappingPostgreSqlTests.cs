using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Ürün Eşleme on PTT AVM through its job (owner, 25 Dec 2026): the variants PTT AVM lists by barcode are linked, the ones it does
// not list never, a healthy link stays as it is, and the new link's first price and stock go with the panel's usual send.
[Collection("postgres-integration")]
public sealed class PttAvmBarcodeMappingPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Mapping = """{"mappingOnly":true,"includeArchived":true}""";
    private const string Preview = """{"mappingOnly":true,"includeArchived":true,"mappingPreview":true}""";

    private sealed record Store(Tenant Tenant, PlatformConnection Connection, Product Card, ProductVariant Black, ProductVariant Indigo, ProductVariant Mustard);

    // The panel's MZ015U: Siyah / XL linked and sold on PTT AVM at 500, İndigo / XL (PTT AVM calls it Lacivert) and Hardal / XL unlinked.
    private async Task<Store> SeedAsync(string label, decimal indigoPrice = 500m, decimal indigoStock = 0m)
    {
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"ptt-{label}-{Guid.NewGuid():N}"[..30], DisplayName = label, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = PlatformCodes.PttAvm, Environment = "PRODUCTION", DisplayName = label, ExternalStoreId = $"{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{\"ExternalWritesEnabled\":true}" };
        var card = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "Mini Etek", Description = "ptt", VatRate = 10m, VatInclusion = "INCLUDED", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        ProductVariant Variant(string code, string colour, decimal price) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ProductId = card.Id,
            Sku = code,
            SkuNormalized = code,
            Barcode = code,
            BarcodeNormalized = code,
            ModelCode = "MZ015U",
            OptionSignature = $"Renk: {colour} | Beden: XL",
            DefaultSalePrice = price,
            DefaultListPrice = price,
            CreatedAt = now,
            UpdatedAt = now
        };
        var store = new Store(tenant, connection, card, Variant("MZ015U02", "Siyah", 500m), Variant("MZ015U29", "İndigo", indigoPrice), Variant("MZ015U19", "Hardal", 500m));
        await using var db = fixture.CreateContext();
        db.AddRange(tenant, connection, card, store.Black, store.Indigo, store.Mustard,
            new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = store.Black.Id, ExternalId = "MZ015U02", ExternalBarcode = "MZ015U02", ExternalSku = "MZ015U02", Version = 7 },
            new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ProductId = card.Id, ExternalId = "900015", ExternalCode = "MZ015U", SyncStatus = "SYNCED", Version = 1 },
            new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = store.Black.Id, ListPrice = 500m, SalePrice = 500m, Currency = "TRY", VatRate = 10m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE", LastPriceHash = "SENT", LastStockProjectionVersion = 0 });
        foreach (var (variant, stock) in new[] { (store.Black, 4m), (store.Indigo, indigoStock), (store.Mustard, 6m) })
            db.InventoryItems.Add(new InventoryItem { Id = Guid.CreateVersion7(), TenantId = tenant.Id, VariantId = variant.Id, LocationCode = "MAIN", OnHand = stock, Available = stock });
        await db.SaveChangesAsync();
        return store;
    }

    private static RemoteCatalogVariant Row(string barcode, string name, decimal stock = 3m) =>
        new(barcode, barcode, barcode, "MZ015U", new Dictionary<string, string> { ["Varyant"] = name }, false, 500m, null, 10m, stock, "TRY", "{}");

    private static RemoteCatalogProduct Listing(params RemoteCatalogVariant[] rows) => new("900015", "MZ015U", "Mini Etek", "", null, null, null, null, [], rows, "{}");

    private async Task RunAsync(Store store, string payload, Guid? jobId = null, params RemoteCatalogProduct[] products)
    {
        await using var db = fixture.CreateContext();
        var processor = new MarketplaceJobProcessor(db, null!, new ProductImportGoldenPostgreSqlTests.RefusingReferences(), new ReaddressedOfferMarksCharacterizationPostgreSqlTests.CatalogPage(products),
            null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);
        var result = await processor.ProcessAsync(store.Tenant.Id, store.Connection.Id, MarketplaceJobTypes.ProductSync, payload, $"ptt-map-{Guid.NewGuid():N}", CancellationToken.None, jobId);
        Assert.True(result.Kind == JobCompletionKind.Succeeded, $"{result.Kind} {result.ErrorCode} {result.ErrorSummary}");
    }

    // PTT AVM's rows go by its own ids, not by the link's: while the first send waits, each offer still notes the stock of its own row.
    [PostgreSqlFact]
    public async Task A_mapping_while_the_first_send_waits_notes_each_rows_own_stock()
    {
        var store = await SeedAsync("first-send");
        await using (var db = fixture.CreateContext())
            await db.PlatformConnections.Where(x => x.Id == store.Connection.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.FirstSendState, FirstSendStates.Products));

        await RunAsync(store, Mapping, null, Listing(Row("MZ015U29", "Lacivert / XL", 7m) with { ExternalVariantId = "MZ015U/29", Sku = "PTT-29" }, Row("MZ015U19", "Hardal / XL", 2m) with { ExternalVariantId = "MZ015U/19", Sku = "PTT-19" }));

        await using var after = fixture.CreateContext();
        var offers = await after.ChannelOffers.AsNoTracking().Where(x => x.TenantId == store.Tenant.Id).ToDictionaryAsync(x => x.VariantId);
        Assert.Equal((7m, 2m), (offers[store.Indigo.Id].LastSentQuantity, offers[store.Mustard.Id].LastSentQuantity));
        Assert.All(new[] { store.Indigo, store.Mustard }, variant => Assert.Null(offers[variant.Id].LastSentCode));
    }

    private async Task<Dictionary<Guid, MarketplaceVariantLink>> LinksAsync(Store store)
    {
        await using var db = fixture.CreateContext();
        return await db.MarketplaceVariantLinks.AsNoTracking().Where(x => x.TenantId == store.Tenant.Id).ToDictionaryAsync(x => x.VariantId);
    }

    private async Task<List<string>> WarningsAsync(Store store)
    {
        await using var db = fixture.CreateContext();
        return await db.OperationalIssues.AsNoTracking().Where(x => x.TenantId == store.Tenant.Id && x.Status != IssueStatus.Resolved).Select(x => x.DedupeKey).ToListAsync();
    }

    private static string Warning(Store store, ProductVariant variant) => $"product-mapping-unmatched:{store.Connection.Id}:{variant.Id:N}";

    // The product goes whole with the new variant in it: the lowest price in force is the product price, each variant its
    // difference to it; the new variant goes under PTT AVM's own colour name and its panel stock of 0.
    [PostgreSqlTheory]
    [InlineData(450, 450, 0, 50)]
    [InlineData(500, 500, 0, 0)]
    [InlineData(620, 500, 120, 0)]
    public async Task AListedBarcode_IsLinked_AndTheProductPriceStaysRight(decimal indigoPrice, decimal productPrice, decimal indigoDifference, decimal blackDifference)
    {
        var store = await SeedAsync("floor", indigoPrice);
        await RunAsync(store, Mapping, null, Listing(Row("MZ015U02", "Siyah / XL"), Row("MZ015U29", "Lacivert / XL")));

        var links = await LinksAsync(store);
        Assert.Equal(("MZ015U29", "Renk: Lacivert | Beden: XL"), (links[store.Indigo.Id].ExternalId, links[store.Indigo.Id].ExternalOptionSignature));
        await using var db = fixture.CreateContext();
        var draft = await new PriceInventoryComposer(db).BuildAsync(store.Tenant.Id, store.Connection.Id, new(), CancellationToken.None);
        Assert.True(draft.Succeeded, draft.Error?.Message);
        var item = Assert.Single(PttAvmPriceInventoryRules.Items(draft.Value!.PayloadJson)!);
        Assert.Equal(("MZ015U", (decimal?)productPrice), (item.Barcode, item.PriceWithVat));
        PttAvmPriceInventoryRules.VariantItem Of(string colour) => item.Variants!.Single(variant => variant.Attributes.Contains(new("Renk", colour)));
        Assert.Equal(2, item.Variants!.Count);
        Assert.Equal((0, (decimal?)indigoDifference), (Of("Lacivert").Quantity, Of("Lacivert").Price));
        Assert.Equal((4, (decimal?)blackDifference), (Of("Siyah").Quantity, Of("Siyah").Price));
    }

    [PostgreSqlFact]
    public async Task AVariantPttAvmDoesNotList_IsNeverLinked_AndAHealthyLinkStays()
    {
        var store = await SeedAsync("unlisted");
        var before = (await LinksAsync(store))[store.Black.Id];
        // Black is linked but missing from the list, mustard is unlinked and missing from it.
        await RunAsync(store, Mapping, null, Listing(Row("MZ015U29", "Lacivert / XL")));

        var links = await LinksAsync(store);
        Assert.Equal(new HashSet<Guid> { store.Black.Id, store.Indigo.Id }, links.Keys.ToHashSet());
        Assert.Equal((before.Version, before.ExternalId, before.LastSeenAt, before.HealthStatus), (links[store.Black.Id].Version, links[store.Black.Id].ExternalId, links[store.Black.Id].LastSeenAt, links[store.Black.Id].HealthStatus));
        Assert.Equal([Warning(store, store.Mustard)], await WarningsAsync(store));

        // Listed later: linked, and its warning closes.
        await RunAsync(store, Mapping, null, Listing(Row("MZ015U02", "Siyah / XL"), Row("MZ015U29", "Lacivert / XL"), Row("MZ015U19", "Hardal / XL")));
        links = await LinksAsync(store);
        Assert.Equal((3, (string?)null, before.Version), (links.Count, links[store.Mustard.Id].ExternalOptionSignature, links[store.Black.Id].Version));
        Assert.Empty(await WarningsAsync(store));
    }

    // The risk found on 24 Dec 2026: a product read without its variants linked every variant of the model.
    [PostgreSqlFact]
    public async Task AProductReadWithoutItsVariants_LinksNothing()
    {
        var store = await SeedAsync("unread");
        await RunAsync(store, Mapping, null, Listing(new RemoteCatalogVariant("MZ015U", "MZ015U", "MZ015U", null, new Dictionary<string, string>(), false, 500m, null, 10m, 9m, "TRY", "{}")));
        Assert.Equal([store.Black.Id], (await LinksAsync(store)).Keys);
    }

    [PostgreSqlFact]
    public async Task ABarcodePttAvmListsInTwoProducts_LinksNothing_AndIsReported()
    {
        var store = await SeedAsync("twice");
        var other = new RemoteCatalogProduct("900099", "OTHER", "Başka", "", null, null, null, null, [], [Row("MZ015U29", "Lacivert / XL") with { ModelCode = "OTHER" }], "{}");
        await RunAsync(store, Mapping, null, Listing(Row("MZ015U02", "Siyah / XL"), Row("MZ015U29", "Lacivert / XL")), other);
        Assert.Equal([store.Black.Id], (await LinksAsync(store)).Keys);
        Assert.Contains(Warning(store, store.Indigo), await WarningsAsync(store));
    }

    [PostgreSqlFact]
    public async Task ThePreview_SaysWhatWouldBeLinked_AndWritesNothing()
    {
        var store = await SeedAsync("preview");
        var jobId = await JobAsync(store, Preview);
        await RunAsync(store, Preview, jobId, Listing(Row("MZ015U02", "Siyah / XL"), Row("MZ015U29", "Lacivert / XL"), Row("MZ015U77", "Mor / XL")));

        var link = Assert.Single(await LinksAsync(store)).Value;
        Assert.Equal((store.Black.Id, 7L, (DateTimeOffset?)null), (link.VariantId, link.Version, link.LastSeenAt));
        Assert.Empty(await WarningsAsync(store));
        await using var db = fixture.CreateContext();
        Assert.Equal(1, await db.ChannelOffers.CountAsync(x => x.TenantId == store.Tenant.Id));
        Assert.False(await db.SyncCursors.AnyAsync(x => x.TenantId == store.Tenant.Id && x.ResourceType == "PRODUCTS" && x.LastModifiedWatermark != null));
        Assert.Equal("Eşleme özeti (hiçbir şey değişmedi), Bağlanacak: 1 seçenek (1 model), Zaten bağlı: 1, PttAVM'de yok: 1, Belirsiz: 0, Taslak: 0, Panelde yok: 1, PttAVM'de kapalı ve panelde teklifi yok: 0 (kendiliğinden gönderilmez)", await LabelAsync(jobId));
        Assert.Contains("Bağlanacak (1): MZ015U29 (PttAVM'de Renk: Lacivert, Beden: XL)", await ReadRecordAsync(jobId));
    }

    private async Task<Guid> JobAsync(Store store, string payload)
    {
        var jobId = Guid.CreateVersion7();
        await using var db = fixture.CreateContext();
        db.IntegrationJobs.Add(new IntegrationJob { Id = jobId, TenantId = store.Tenant.Id, ConnectionId = store.Connection.Id, JobType = MarketplaceJobTypes.ProductSync, PayloadJson = payload, PayloadVersion = 1, PayloadHash = "h", JobDedupKey = $"ptt-preview:{jobId:N}", EffectIdempotencyKey = $"ptt-preview:{jobId:N}", Status = JobStatus.Leased, AvailableAt = fixture.Now, CorrelationId = "ptt-preview", CreatedAt = fixture.Now, StartedAt = fixture.Now, AttemptCount = 1, Version = 1 }.Stamped());
        await db.SaveChangesAsync();
        return jobId;
    }

    private async Task<string?> LabelAsync(Guid jobId)
    {
        await using var db = fixture.CreateContext();
        return await db.IntegrationJobs.Where(x => x.Id == jobId).Select(x => x.ProgressLabel).SingleAsync();
    }

    // The texts of the run's only read record (Çekilen Kayıtlar).
    private async Task<string> ReadRecordAsync(Guid jobId)
    {
        await using var db = fixture.CreateContext();
        var records = await db.JobReadSummaries.Where(x => x.JobId == jobId).Select(x => x.RecordsJson).SingleAsync();
        var record = Assert.Single(System.Text.Json.JsonDocument.Parse(records).RootElement.EnumerateArray());
        return string.Join("\n", record.EnumerateObject().Where(field => field.Value.ValueKind == System.Text.Json.JsonValueKind.String).Select(field => field.Value.GetString()));
    }

    // The worker stopped after one model: the summary is counted in memory, so the next start looks at every read model again.
    [PostgreSqlFact]
    public async Task APreviewThatStartsAgain_StillCountsTheModelsItHadLookedAt()
    {
        var store = await SeedAsync("restart");
        var jobId = await JobAsync(store, Preview);
        await using (var db = fixture.CreateContext())
        {
            db.ProductImportSessions.Add(new ProductImportSession { Id = Guid.CreateVersion7(), TenantId = store.Tenant.Id, ConnectionId = store.Connection.Id, JobId = jobId, Phase = "FINALIZING", ReceivedProducts = 1, TotalProducts = 1, PageNumber = 1, CreatedAt = fixture.Now, UpdatedAt = fixture.Now });
            db.ProductImportStagingRecords.Add(new ProductImportStagingRecord
            {
                Id = Guid.CreateVersion7(),
                TenantId = store.Tenant.Id,
                ConnectionId = store.Connection.Id,
                JobId = jobId,
                ModelKey = "MZ015U",
                ExternalProductId = "900015",
                SnapshotHash = "h",
                SnapshotJson = System.Text.Json.JsonSerializer.Serialize(Listing(Row("MZ015U02", "Siyah / XL"), Row("MZ015U29", "Lacivert / XL"))),
                State = "COMPLETED",
                CreatedAt = fixture.Now,
                FinalizedAt = fixture.Now
            });
            await db.SaveChangesAsync();
        }
        await RunAsync(store, Preview, jobId);
        Assert.StartsWith("Eşleme özeti (hiçbir şey değişmedi), Bağlanacak: 1 seçenek (1 model), Zaten bağlı: 1,", await LabelAsync(jobId));
    }

    // PTT AVM takes the price and stock of a product closed for sale, so its new variant goes as the rest of its model does.
    [PostgreSqlTheory]
    [InlineData("ACTIVE", "ACTIVE")]
    [InlineData("INACTIVE", "INACTIVE")]
    [InlineData(null, "INACTIVE")]
    public async Task ANewLinkOfAClosedProduct_TakesTheStatusOfItsModelsOffers(string? family, string expected)
    {
        var store = await SeedAsync("closed");
        await using (var seed = fixture.CreateContext())
        {
            var offers = seed.ChannelOffers.Where(x => x.TenantId == store.Tenant.Id);
            if (family is null) await offers.ExecuteDeleteAsync();
            else await offers.ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, family));
        }
        static RemoteCatalogVariant Closed(RemoteCatalogVariant row) => row with { Archived = true, SaleState = ListingSaleState.OffSale };
        var listing = Listing(Closed(Row("MZ015U02", "Siyah / XL")), Closed(Row("MZ015U29", "Lacivert / XL")));
        // The summary counts the links nothing will send by itself: the model has no offer there to follow.
        var preview = await JobAsync(store, Preview);
        await RunAsync(store, Preview, preview, listing);
        Assert.EndsWith($"teklifi yok: {(family is null ? 1 : 0)} (kendiliğinden gönderilmez)", await LabelAsync(preview));
        await RunAsync(store, Mapping, null, listing);

        Assert.Equal(ListingSaleState.OffSale, (await LinksAsync(store))[store.Indigo.Id].SaleState);
        await using var db = fixture.CreateContext();
        Assert.Equal(expected, await db.ChannelOffers.Where(x => x.TenantId == store.Tenant.Id && x.VariantId == store.Indigo.Id).Select(x => x.Status).SingleAsync());
        var draft = await new PriceInventoryComposer(db).BuildAsync(store.Tenant.Id, store.Connection.Id, new() { Automatic = true }, CancellationToken.None);
        if (expected == "ACTIVE") Assert.Contains(store.Indigo.Id, draft.Value!.Lines.Select(line => line.VariantId));
        else Assert.False(draft.Succeeded);
    }

    // PTT AVM already shows the panel's price and stock: the new variant goes once all the same, or its never confirmed price would
    // keep the whole product out of every nightly run.
    [PostgreSqlFact]
    public async Task ANewLinkEqualToThePanel_StillGoesOnce_AndTheNightlyRunHoldsNothing()
    {
        var store = await SeedAsync("equal", indigoStock: 3m);
        await using (var seed = fixture.CreateContext())
        {
            var black = await seed.ChannelOffers.SingleAsync(x => x.TenantId == store.Tenant.Id);
            (black.LastPriceHash, black.LastStockProjectionVersion) = (PriceInventoryComposer.PttAvmPriceHash(black), await seed.InventoryItems.Where(x => x.VariantId == store.Black.Id).Select(x => x.ProjectionVersion).SingleAsync());
            (black.LastSentCode, black.LastSentQuantity, black.LastSentSalePrice, black.LastSentListPrice) = ("MZ015U02", 4m, 500m, 500m);
            await seed.SaveChangesAsync();
        }
        var listing = Listing(Row("MZ015U02", "Siyah / XL", 4m), Row("MZ015U29", "Lacivert / XL"));
        await RunAsync(store, Mapping, null, listing);
        // Mapped again before the pass came: still not taken as sent.
        await RunAsync(store, Mapping, null, listing);

        await using var db = fixture.CreateContext();
        // "Bekleyen Stok ve Fiyat Gönderimi" (ReconcileStock): the product whole.
        var build = await new PriceInventoryComposer(db).BuildAsync(store.Tenant.Id, store.Connection.Id, new() { Automatic = true, PttAvmPartialAllowed = [] }, CancellationToken.None);
        Assert.True(build.Succeeded, build.Error?.Message);
        Assert.Equal(new HashSet<Guid> { store.Black.Id, store.Indigo.Id }, build.Value!.Lines.Select(line => line.VariantId).ToHashSet());
        async Task<IReadOnlyCollection<Guid>> HeldAtNightAsync() => FullStockReconcileRuns.ScheduledPriceHolds(
            await FullStockReconcileRuns.PlanAsync(db, store.Tenant.Id, store.Connection, CancellationToken.None), PlatformCodes.PttAvm, new ConfigurationBuilder().Build()).Held;
        Assert.Empty(await HeldAtNightAsync());

        foreach (var offer in await db.ChannelOffers.Where(x => x.TenantId == store.Tenant.Id).ToListAsync())
            PriceInventorySendPolicy.RecordSent(offer, build.Value.Lines.Single(line => line.OfferId == offer.Id), fixture.Now);
        await db.SaveChangesAsync();
        Assert.Empty(await HeldAtNightAsync());
    }

    // The variant had an offer before its link: marks a read gave it are no confirmation and go; those of a real send stay.
    [PostgreSqlTheory]
    [InlineData(null)]
    [InlineData("MZ015U29")]
    public async Task ANewLinkOnAnOfferThatWasThere_DropsOnlyMarksNoSendLeft(string? sentCode)
    {
        var store = await SeedAsync("marks");
        await using (var seed = fixture.CreateContext())
        {
            seed.ChannelOffers.Add(new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = store.Tenant.Id, ConnectionId = store.Connection.Id, VariantId = store.Indigo.Id, ListPrice = 500m, SalePrice = 500m, Currency = "TRY", VatRate = 10m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE", PriceVersion = 1, LastPriceHash = "mark", LastStockProjectionVersion = 1, LastSentCode = sentCode });
            await seed.SaveChangesAsync();
        }
        await RunAsync(store, Mapping, null, Listing(Row("MZ015U02", "Siyah / XL"), Row("MZ015U29", "Lacivert / XL")));

        Assert.True((await LinksAsync(store)).ContainsKey(store.Indigo.Id));
        await using var db = fixture.CreateContext();
        var offer = await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.TenantId == store.Tenant.Id && x.VariantId == store.Indigo.Id);
        if (sentCode is null) Assert.Equal(((string?)null, (long?)null, 2L), (offer.LastPriceHash, offer.LastStockProjectionVersion, offer.PriceVersion));
        else Assert.Equal(("mark", (long?)1, 1L, sentCode), (offer.LastPriceHash, offer.LastStockProjectionVersion, offer.PriceVersion, offer.LastSentCode));
    }

    // The owner keeps a draft card off the marketplaces on purpose: its variant is counted and named, not linked and not warned of.
    [PostgreSqlFact]
    public async Task AVariantOfADraftCard_IsNotLinked_AndNotWarnedOf()
    {
        var store = await SeedAsync("draft");
        await using (var seed = fixture.CreateContext())
        {
            var draft = new Product { Id = Guid.CreateVersion7(), TenantId = store.Tenant.Id, Title = "Mini Etek Hardal", Description = "ptt", Status = ProductStatus.Draft, CreatedAt = fixture.Now, UpdatedAt = fixture.Now };
            seed.Products.Add(draft);
            await seed.SaveChangesAsync();
            await seed.ProductVariants.Where(x => x.Id == store.Mustard.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.ProductId, draft.Id));
        }
        var listing = Listing(Row("MZ015U02", "Siyah / XL"), Row("MZ015U29", "Lacivert / XL"), Row("MZ015U19", "Hardal / XL"));
        var jobId = await JobAsync(store, Preview);
        await RunAsync(store, Preview, jobId, listing);
        Assert.Equal("Eşleme özeti (hiçbir şey değişmedi), Bağlanacak: 1 seçenek (1 model), Zaten bağlı: 1, PttAVM'de yok: 0, Belirsiz: 0, Taslak: 1, Panelde yok: 0, PttAVM'de kapalı ve panelde teklifi yok: 0 (kendiliğinden gönderilmez)", await LabelAsync(jobId));
        Assert.Contains("Taslak ürün, bağlanmaz (1): MZ015U19", await ReadRecordAsync(jobId));

        await RunAsync(store, Mapping, null, listing);
        Assert.Equal(new HashSet<Guid> { store.Black.Id, store.Indigo.Id }, (await LinksAsync(store)).Keys.ToHashSet());
        Assert.Empty(await WarningsAsync(store));
    }

    // Tam Katalog Taraması links the variant it recognises by its code: under PTT AVM's own names, as the mapping does.
    [PostgreSqlFact]
    public async Task ACatalogImport_KeepsPttAvmsOwnNamesOnTheLinkItMakes()
    {
        var store = await SeedAsync("import");
        await RunAsync(store, """{"full":true,"includeArchived":true}""", null, Listing(Row("MZ015U02", "Siyah / XL"), Row("MZ015U29", "Lacivert / XL")));
        var links = await LinksAsync(store);
        Assert.Equal("Renk: Lacivert | Beden: XL", links[store.Indigo.Id].ExternalOptionSignature);
        Assert.Null(links[store.Black.Id].ExternalOptionSignature);
    }

    // PTT AVM names two variants alike: a catalog import links only the first, and says why, as Ürün Eşleme does.
    [PostgreSqlFact]
    public async Task ACatalogImport_DoesNotLinkAVariantUnderAnothersName()
    {
        var store = await SeedAsync("import-clash");
        await RunAsync(store, """{"full":true,"includeArchived":true}""", null, Listing(Row("MZ015U02", "Siyah / XL"), Row("MZ015U29", "Siyah / XL")));
        Assert.Equal([store.Black.Id], (await LinksAsync(store)).Keys);
        Assert.Contains(Warning(store, store.Indigo), await WarningsAsync(store));
        // PTT AVM gives it a name of its own: linked, and the warning closes with the next mapping.
        await RunAsync(store, Mapping, null, Listing(Row("MZ015U02", "Siyah / XL"), Row("MZ015U29", "Lacivert / XL")));
        Assert.Equal("Renk: Lacivert | Beden: XL", (await LinksAsync(store))[store.Indigo.Id].ExternalOptionSignature);
        Assert.DoesNotContain(Warning(store, store.Indigo), await WarningsAsync(store));
    }

    [PostgreSqlFact]
    public async Task ALinkKeepsItsName_WhenPttAvmsNewNameIsAnotherVariants()
    {
        var store = await SeedAsync("rename");
        await RunAsync(store, Mapping, null, Listing(Row("MZ015U02", "Siyah / XL"), Row("MZ015U29", "Lacivert / XL")));
        await RunAsync(store, Mapping, null, Listing(Row("MZ015U02", "Siyah / XL"), Row("MZ015U29", "Siyah / XL")));
        Assert.Equal("Renk: Lacivert | Beden: XL", (await LinksAsync(store))[store.Indigo.Id].ExternalOptionSignature);
        Assert.Contains(Warning(store, store.Indigo), await WarningsAsync(store));
        await RunAsync(store, Mapping, null, Listing(Row("MZ015U02", "Siyah / XL"), Row("MZ015U29", "Gece Mavisi / XL")));
        Assert.Equal("Renk: Gece Mavisi | Beden: XL", (await LinksAsync(store))[store.Indigo.Id].ExternalOptionSignature);
        Assert.DoesNotContain(Warning(store, store.Indigo), await WarningsAsync(store));
    }

    // "Bağlantıyı Kopar" and "Bağlantıyı Geri Al" on a link that keeps PTT AVM's own name: no mapping opens the cut link, and the name is
    // there when the owner takes the cut back, so the next sends still name the variant as PTT AVM does.
    [PostgreSqlFact]
    public async Task ACutLink_IsNotOpenedByTheMapping_AndKeepsPttAvmsNameWhenTakenBack()
    {
        var store = await SeedAsync("cut");
        var listing = Listing(Row("MZ015U02", "Siyah / XL"), Row("MZ015U29", "Lacivert / XL"));
        await RunAsync(store, Mapping, null, listing);
        await using (var db = fixture.CreateContext())
        {
            await db.MarketplaceVariantLinks.Where(x => x.VariantId == store.Indigo.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.HealthStatus, MarketplaceVariantLinkHealth.NotFound));
            var service = new PriceStockMonitorService(db, new ConfigurationBuilder().Build(), fixture.TimeProvider);
            Assert.Equal(1, (await service.UnlinkLostLinksAsync(store.Tenant.Id, store.Connection.Id, [store.Indigo.Id], Guid.NewGuid(), "test", CancellationToken.None)).Value!.Removed);
        }
        await RunAsync(store, Mapping, null, listing);
        await RunAsync(store, """{"full":true,"includeArchived":true}""", null, listing);
        var cut = (await LinksAsync(store))[store.Indigo.Id];
        Assert.Equal((MarketplaceVariantLinkHealth.Unlinked, "Renk: Lacivert | Beden: XL"), (cut.HealthStatus, cut.ExternalOptionSignature));
        await using (var db = fixture.CreateContext())
        {
            var draft = await new PriceInventoryComposer(db).BuildAsync(store.Tenant.Id, store.Connection.Id, new(), CancellationToken.None);
            Assert.DoesNotContain(store.Indigo.Id, draft.Value?.Lines.Select(line => line.VariantId) ?? []);
            var service = new PriceStockMonitorService(db, new ConfigurationBuilder().Build(), fixture.TimeProvider);
            Assert.Equal(1, (await service.RelinkLostLinksAsync(store.Tenant.Id, store.Connection.Id, [store.Indigo.Id], Guid.NewGuid(), "test", CancellationToken.None)).Value!.Removed);
        }
        var back = (await LinksAsync(store))[store.Indigo.Id];
        Assert.Equal((MarketplaceVariantLinkHealth.NotFound, "Renk: Lacivert | Beden: XL"), (back.HealthStatus, back.ExternalOptionSignature));
        // PTT AVM still lists it: the next mapping finds it healthy, under the same name.
        await RunAsync(store, Mapping, null, listing);
        var healed = (await LinksAsync(store))[store.Indigo.Id];
        Assert.Equal(((string?)null, "Renk: Lacivert | Beden: XL"), (healed.HealthStatus, healed.ExternalOptionSignature));
    }

    // Two variants of MZ015U go under one name, MZ099 is in order: PTT AVM would refuse the whole request.
    private async Task<(Store Store, Guid Other)> SeedClashAsync(string label)
    {
        var store = await SeedAsync(label);
        await RunAsync(store, Mapping, null, Listing(Row("MZ015U02", "Siyah / XL"), Row("MZ015U29", "Lacivert / XL")));
        await using var db = fixture.CreateContext();
        await db.MarketplaceVariantLinks.Where(x => x.VariantId == store.Indigo.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.ExternalOptionSignature, "Renk: SİYAH | Beden: XL"));
        await db.MarketplaceVariantLinks.Where(x => x.VariantId == store.Black.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.ExternalOptionSignature, "Renk: SİYAH | Beden: XL"));
        await db.ProductVariants.Where(x => x.Id == store.Indigo.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.SortOrder, 1));
        foreach (var policy in new[] { MarketplaceExternalWritePolicies.Stock, MarketplaceExternalWritePolicies.Price })
            db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = store.Tenant.Id, ConnectionId = store.Connection.Id, ResourceType = policy, IntervalSeconds = 0, Enabled = true, UserDefined = true, Version = 1 });
        var card = new Product { Id = Guid.CreateVersion7(), TenantId = store.Tenant.Id, Title = "Bluz", Description = "ptt", VatRate = 10m, VatInclusion = "INCLUDED", Status = ProductStatus.Active, CreatedAt = fixture.Now, UpdatedAt = fixture.Now };
        var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = store.Tenant.Id, ProductId = card.Id, Sku = "MZ09901", SkuNormalized = "MZ09901", Barcode = "MZ09901", BarcodeNormalized = "MZ09901", ModelCode = "MZ099", OptionSignature = "Renk: Bordo | Beden: S", DefaultSalePrice = 300m, DefaultListPrice = 300m, CreatedAt = fixture.Now, UpdatedAt = fixture.Now };
        db.AddRange(card, variant,
            new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = store.Tenant.Id, ConnectionId = store.Connection.Id, VariantId = variant.Id, ExternalId = "MZ09901", Version = 1 },
            new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = store.Tenant.Id, ConnectionId = store.Connection.Id, ProductId = card.Id, ExternalId = "900099", ExternalCode = "MZ099", SyncStatus = "SYNCED", Version = 1 },
            new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = store.Tenant.Id, ConnectionId = store.Connection.Id, VariantId = variant.Id, ListPrice = 300m, SalePrice = 300m, Currency = "TRY", VatRate = 10m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE" },
            new InventoryItem { Id = Guid.CreateVersion7(), TenantId = store.Tenant.Id, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 2m, Available = 2m });
        await db.SaveChangesAsync();
        return (store, variant.Id);
    }

    // "Bekleyen Stok ve Fiyat Gönderimi": the products of the request it queued, which it then takes away as sent.
    private async Task<List<string>> PassAsync(Store store)
    {
        await using var db = fixture.CreateContext();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build();
        var golden = new GoldenMarketplace();
        var processor = new MarketplaceJobProcessor(db, golden, golden, new ReaddressedOfferMarksCharacterizationPostgreSqlTests.CatalogPage([]), golden, golden, golden, golden, golden, null!, golden, configuration, TimeProvider.System);
        var result = await processor.ProcessAsync(store.Tenant.Id, store.Connection.Id, MarketplaceJobTypes.StockReconciliation, "{}", "ptt-clash", CancellationToken.None);
        Assert.True(result.Succeeded, result.ErrorSummary);
        var jobs = db.IntegrationJobs.Where(x => x.TenantId == store.Tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync);
        var payloads = await jobs.Select(x => x.PayloadJson).ToListAsync();
        await jobs.ExecuteDeleteAsync();
        return payloads.SelectMany(payload => PttAvmPriceInventoryRules.Items(System.Text.Json.JsonSerializer.Deserialize<PriceInventoryJobPayload>(payload, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!.PayloadJson)!).Select(item => item.Barcode).Order().ToList();
    }

    [PostgreSqlFact]
    public async Task AProductWithOneNameTwice_StaysOutAlone_AndItsProblemClosesOnceItGoes()
    {
        var (store, other) = await SeedClashAsync("clash");
        Assert.Equal(["MZ099"], await PassAsync(store));
        await using (var db = fixture.CreateContext())
        {
            var issue = await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == store.Tenant.Id && x.Status != IssueStatus.Resolved && x.DedupeKey.StartsWith(PriceInventoryOfferIssues.KeyPrefix));
            Assert.Equal((PriceStockOfferIssueCodes.PttAvmVariantNameRepeated, PriceInventoryOfferIssues.Key(store.Connection.Id, store.Black.Id)), (issue.Code, issue.DedupeKey));
            Assert.Contains("PttAVM'de renk ve beden adı aynı: MZ015U modelinde MZ015U02 ve MZ015U29", issue.Summary);
            Assert.Contains("Her seçeneğin adı farklı olmalı: MZ015U02 ve MZ015U29 için PttAVM'deki adı düzeltip Ürün Eşleme'yi yeniden çalıştır.", issue.Summary);
            // The nightly and hourly checks plan with the same build: the other product alone, this one refused with the same reason.
            var plan = await FullStockReconcileRuns.PlanAsync(db, store.Tenant.Id, store.Connection, CancellationToken.None);
            Assert.Equal([other], plan.Lines.Select(line => line.VariantId));
            Assert.Equal(2, plan.Refused!.Count(refused => refused.Code == PriceStockOfferIssueCodes.PttAvmVariantNameRepeated && refused.IssueVariantId == store.Black.Id));
            // A send of the product from the panel says it instead of going.
            var manual = await new PriceInventoryComposer(db).BuildAsync(store.Tenant.Id, store.Connection.Id, new() { ProductId = store.Card.Id }, CancellationToken.None);
            Assert.Equal(PriceStockOfferIssueCodes.PttAvmVariantNameRepeated, manual.Error?.Code);
            await db.MarketplaceVariantLinks.Where(x => x.VariantId == store.Indigo.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.ExternalOptionSignature, "Renk: Lacivert | Beden: XL"));
        }
        Assert.Equal(["MZ015U", "MZ099"], await PassAsync(store));
        await using var after = fixture.CreateContext();
        Assert.False(await after.OperationalIssues.AnyAsync(x => x.TenantId == store.Tenant.Id && x.Status != IssueStatus.Resolved && x.DedupeKey.StartsWith(PriceInventoryOfferIssues.KeyPrefix)));
    }

    // The advice of the problem's text works: a variant under PTT AVM's own name follows a corrected name with the next mapping, one
    // under the panel's follows the panel's colour.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheRepeatedNamesProblem_SaysTheFixThatWorks(bool fixOnPttAvm)
    {
        var (store, _) = await SeedClashAsync("clash-advice");
        await using (var db = fixture.CreateContext())
        {
            await db.MarketplaceVariantLinks.Where(x => x.VariantId == store.Black.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.ExternalOptionSignature, (string?)null));
            await db.MarketplaceVariantLinks.Where(x => x.VariantId == store.Indigo.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.ExternalOptionSignature, "Renk: Siyah | Beden: XL"));
            var refused = await new PriceInventoryComposer(db).BuildAsync(store.Tenant.Id, store.Connection.Id, new() { ProductId = store.Card.Id }, CancellationToken.None);
            Assert.EndsWith("Her seçeneğin adı farklı olmalı: MZ015U02 için paneldeki rengini ya da bedenini düzelt; MZ015U29 için PttAVM'deki adı düzeltip Ürün Eşleme'yi yeniden çalıştır.", refused.Error!.Message);
            if (!fixOnPttAvm) await db.ProductVariants.Where(x => x.Id == store.Black.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.OptionSignature, "Renk: Füme | Beden: XL"));
        }
        if (fixOnPttAvm) await RunAsync(store, Mapping, null, Listing(Row("MZ015U02", "Siyah / XL"), Row("MZ015U29", "Lacivert / XL")));
        await using var after = fixture.CreateContext();
        var draft = await new PriceInventoryComposer(after).BuildAsync(store.Tenant.Id, store.Connection.Id, new() { ProductId = store.Card.Id }, CancellationToken.None);
        Assert.True(draft.Succeeded, draft.Error?.Message);
        Assert.Equal(new HashSet<Guid> { store.Black.Id, store.Indigo.Id }, draft.Value!.Lines.Select(line => line.VariantId).ToHashSet());
    }

    // The link the problem stands on is cut (the row stays, UNLINKED, as "Bağlantıyı Kopar" leaves it) or broken: no bulk send carries
    // that variant again, its sibling goes alone, so the daily pass closes it.
    [PostgreSqlTheory]
    [InlineData(MarketplaceVariantLinkHealth.Unlinked)]
    [InlineData(MarketplaceVariantLinkHealth.NotFound)]
    [InlineData(MarketplaceVariantLinkHealth.Rejected)]
    public async Task TheRepeatedNamesProblem_ClosesWhenItsLinkIsCutOrBroken(string health)
    {
        var (store, _) = await SeedClashAsync("clash-cut");
        await PassAsync(store);
        await using var db = fixture.CreateContext();
        await OrphanedOperationalIssues.ResolveAsync(db, store.Tenant.Id, fixture.Now, 100, 1, "test", CancellationToken.None);
        var issues = db.OperationalIssues.Where(x => x.TenantId == store.Tenant.Id && x.Code == PriceStockOfferIssueCodes.PttAvmVariantNameRepeated && x.Status != IssueStatus.Resolved);
        Assert.Equal(1, await issues.CountAsync());
        await db.MarketplaceVariantLinks.Where(x => x.VariantId == store.Black.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.HealthStatus, health));
        Assert.Equal(["MZ015U", "MZ099"], await PassAsync(store));
        Assert.Equal(1, await issues.CountAsync());
        await OrphanedOperationalIssues.ResolveAsync(db, store.Tenant.Id, fixture.Now, 100, 1, "test", CancellationToken.None);
        Assert.Equal(0, await issues.CountAsync());
    }

    [PostgreSqlFact]
    public async Task ThePreview_IsRefused_OutsidePttAvmsOwnMapping()
    {
        var store = await SeedAsync("refused");
        await using var db = fixture.CreateContext();
        await db.PlatformConnections.Where(x => x.Id == store.Connection.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.PlatformCode, PlatformCodes.N11));
        var processor = new MarketplaceJobProcessor(db, null!, new ProductImportGoldenPostgreSqlTests.RefusingReferences(), new ReaddressedOfferMarksCharacterizationPostgreSqlTests.CatalogPage([]),
            null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);
        var result = await processor.ProcessAsync(store.Tenant.Id, store.Connection.Id, MarketplaceJobTypes.ProductSync, Preview, "ptt-refused", CancellationToken.None);
        Assert.Equal("PRODUCT_MAPPING_PREVIEW_UNSUPPORTED", result.ErrorCode);
    }
}
