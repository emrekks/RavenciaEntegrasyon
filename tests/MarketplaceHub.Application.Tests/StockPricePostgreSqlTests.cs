using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Stock, price and publishing behaviour that needs the real schema (audit 2026-10-19, section 4.3).
[Collection("postgres-integration")]
public sealed class StockPricePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>, IAsyncLifetime
{
    // Jobs these tests queue (dispatches, price/stock pushes) stay PENDING; the lease tests in the same
    // database take any pending job, so every test removes the jobs of the tenants it created.
    private static readonly System.Collections.Concurrent.ConcurrentBag<Guid> CreatedTenants = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        var tenantIds = CreatedTenants.ToArray();
        if (tenantIds.Length == 0) return;
        await using var db = fixture.CreateContext();
        await db.JobAttempts.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(x => tenantIds.Contains(x.TenantId)).ExecuteDeleteAsync();
    }

    // W-3: a channel offer with a sale price of zero is refused, on create and on update; a sale price equal to the
    // list price is a valid offer (every marketplace takes listPrice >= salePrice).
    [PostgreSqlFact]
    public async Task ChannelOffer_RefusesAZeroSalePriceAndTakesOneEqualToTheListPrice()
    {
        var tenant = NewTenant("offer-zero-sale");
        var trendyol = NewConnection(tenant, "TRENDYOL");
        var (product, variant) = NewVariant(tenant, "ZERO-1", "8690000000801");
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(trendyol);
            seed.Products.Add(product);
            seed.ProductVariants.Add(variant);
            await seed.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        var service = new InventoryService(db, new CursorCodec(new EphemeralDataProtectionProvider(), TimeProvider.System), fixture.TimeProvider, new ConfigurationBuilder().Build());
        UpsertChannelOfferCommand Create(decimal list, decimal sale) => new(trendyol.Id, variant.Id, list, sale, "TRY", 20m, "INCLUDED", "HALF_EVEN", 0m, "ACTIVE", "Toplu ürün fiyat düzenleme");

        var zero = await service.UpsertOfferAsync(tenant.Id, Guid.CreateVersion7(), Create(799.90m, 0m), CancellationToken.None);
        Assert.False(zero.Succeeded);
        Assert.True(zero.Error!.FieldErrors!.ContainsKey("salePrice"));
        Assert.False(await db.ChannelOffers.AsNoTracking().AnyAsync(x => x.TenantId == tenant.Id));

        var equal = await service.UpsertOfferAsync(tenant.Id, Guid.CreateVersion7(), Create(799.90m, 799.90m), CancellationToken.None);
        Assert.True(equal.Succeeded, equal.Error?.Message);
        Assert.Equal(799.90m, equal.Value!.SalePrice);

        var zeroUpdate = await service.UpdateOfferAsync(tenant.Id, Guid.CreateVersion7(), equal.Value.Id, equal.Value.Version, new(799.90m, 0m, "TRY", 20m, "INCLUDED", "HALF_EVEN", 0m, "ACTIVE", "Toplu ürün fiyat düzenleme"), CancellationToken.None);
        Assert.False(zeroUpdate.Succeeded);
        Assert.Equal(799.90m, (await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.Id == equal.Value.Id)).SalePrice);
    }

    // "Özel Fiyat" is stored per offer: a create or update that carries it stores it, one without it (null) keeps the
    // stored choice, a choice alone (same prices) is stored without a new version or price, and the product view the
    // editor and the quick edit read carries it per channel. Null stays null until someone chooses.
    [PostgreSqlFact]
    public async Task ChannelOffer_StoresThePanelPriceChoiceAndTheProductViewCarriesIt()
    {
        var tenant = NewTenant("offer-follows-panel");
        var trendyol = NewConnection(tenant, "TRENDYOL");
        var hepsiburada = NewConnection(tenant, "HEPSIBURADA");
        var (product, variant) = NewVariant(tenant, "FOLLOW-1", "8690000000811");
        var (_, second) = NewVariant(tenant, "FOLLOW-2", "8690000000812", product.Id);
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.AddRange(trendyol, hepsiburada);
            seed.Products.Add(product);
            seed.ProductVariants.AddRange(variant, second);
            await seed.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        var service = new InventoryService(db, new CursorCodec(new EphemeralDataProtectionProvider(), TimeProvider.System), fixture.TimeProvider, new ConfigurationBuilder().Build());
        var userId = Guid.CreateVersion7();
        var custom = await service.UpsertOfferAsync(tenant.Id, userId, new(trendyol.Id, variant.Id, 999m, 899m, "TRY", 20m, "INCLUDED", "HALF_EVEN", 0m, "ACTIVE", "Özel fiyat", FollowsPanelPrice: false), CancellationToken.None);
        Assert.True(custom.Succeeded, custom.Error?.Message);
        Assert.False(custom.Value!.FollowsPanelPrice);
        var unchosen = await service.UpsertOfferAsync(tenant.Id, userId, new(hepsiburada.Id, variant.Id, 500m, 500m, "TRY", 20m, "INCLUDED", "HALF_EVEN", 0m, "ACTIVE", "İlk fiyat"), CancellationToken.None);
        Assert.Null(unchosen.Value!.FollowsPanelPrice);

        // A price edit without the choice keeps the stored one.
        var edited = await service.UpdateOfferAsync(tenant.Id, userId, custom.Value.Id, custom.Value.Version, new(1099m, 999m, "TRY", 20m, "INCLUDED", "HALF_EVEN", 0m, "ACTIVE", "Fiyat"), CancellationToken.None);
        Assert.True(edited.Succeeded, edited.Error?.Message);
        Assert.False(edited.Value!.FollowsPanelPrice);
        Assert.Equal(999m, edited.Value.SalePrice);

        // The choice alone: stored, with the offer's version and price version as they were.
        var followed = await service.UpdateOfferAsync(tenant.Id, userId, edited.Value.Id, edited.Value.Version, new(1099m, 999m, "TRY", 20m, "INCLUDED", "HALF_EVEN", 0m, "ACTIVE", "Ana fiyatla satılır", FollowsPanelPrice: true), CancellationToken.None);
        Assert.True(followed.Succeeded, followed.Error?.Message);
        Assert.True(followed.Value!.FollowsPanelPrice);
        Assert.Equal(edited.Value.Version, followed.Value.Version);
        Assert.Equal(edited.Value.PriceVersion, followed.Value.PriceVersion);
        var stored = await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.Id == custom.Value.Id);
        Assert.True(stored.FollowsPanelPrice);
        Assert.Equal(999m, stored.SalePrice);

        // Özel Fiyat on without its amount is refused with the field's name, on every path that can store it (owner, 23 Dec
        // 2026), and the stored choice stays as it was: the old price never becomes the store's own by the choice alone.
        var bare = await service.SetOfferPanelFollowAsync(tenant.Id, new(hepsiburada.Id, [variant.Id, second.Id], false), CancellationToken.None);
        var zeroEdit = await service.UpdateOfferAsync(tenant.Id, userId, unchosen.Value.Id, unchosen.Value.Version, new(0m, 0m, "TRY", 20m, "INCLUDED", "HALF_EVEN", 0m, "ACTIVE", "Tutarsız", FollowsPanelPrice: false), CancellationToken.None);
        var zeroCreate = await service.UpsertOfferAsync(tenant.Id, userId, new(hepsiburada.Id, second.Id, 0m, 0m, "TRY", 20m, "INCLUDED", "HALF_EVEN", 0m, "ACTIVE", "Tutarsız", FollowsPanelPrice: false), CancellationToken.None);
        foreach (var error in new[] { bare.Error, zeroEdit.Error, zeroCreate.Error })
        {
            Assert.Equal(422, error!.Status);
            Assert.Contains("salePrice", error.FieldErrors!.Keys);
        }
        Assert.Equal("Özel Fiyat açmak için tutar yazın.", bare.Error!.FieldErrors!["salePrice"].Single());
        Assert.Null((await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.Id == unchosen.Value.Id)).FollowsPanelPrice);

        // Turned on with the same amount: the choice alone is stored, no new version.
        var turnedOn = await service.UpdateOfferAsync(tenant.Id, userId, unchosen.Value.Id, unchosen.Value.Version, new(500m, 500m, "TRY", 20m, "INCLUDED", "HALF_EVEN", 0m, "ACTIVE", "Özel fiyat", FollowsPanelPrice: false), CancellationToken.None);
        Assert.True(turnedOn.Succeeded, turnedOn.Error?.Message);
        Assert.False(turnedOn.Value!.FollowsPanelPrice);
        Assert.Equal(unchosen.Value.Version, turnedOn.Value.Version);

        // Turning it off needs no amount: Trendyol's offer back to its own first, then off for both variants; the variant
        // without an offer there gets none, and price and version stay.
        var own = await service.UpdateOfferAsync(tenant.Id, userId, edited.Value.Id, edited.Value.Version, new(1099m, 999m, "TRY", 20m, "INCLUDED", "HALF_EVEN", 0m, "ACTIVE", "Özel fiyat", FollowsPanelPrice: false), CancellationToken.None);
        Assert.False(own.Value!.FollowsPanelPrice);
        var off = await service.SetOfferPanelFollowAsync(tenant.Id, new(trendyol.Id, [variant.Id, second.Id], true), CancellationToken.None);
        Assert.True(off.Succeeded, off.Error?.Message);
        Assert.Equal(1, off.Value!.UpdatedCount);
        var trendyolOffer = await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.Id == custom.Value.Id);
        Assert.True(trendyolOffer.FollowsPanelPrice);
        Assert.Equal(own.Value.Version, trendyolOffer.Version);
        Assert.Equal(999m, trendyolOffer.SalePrice);
        Assert.False(await db.ChannelOffers.AsNoTracking().AnyAsync(x => x.TenantId == tenant.Id && x.VariantId == second.Id));
        Assert.Equal(0, (await service.SetOfferPanelFollowAsync(tenant.Id, new(trendyol.Id, [variant.Id], true), CancellationToken.None)).Value!.UpdatedCount);
        Assert.False((await service.SetOfferPanelFollowAsync(tenant.Id, new(trendyol.Id, [], true), CancellationToken.None)).Succeeded);
        // Another tenant's connection is refused.
        Assert.False((await service.SetOfferPanelFollowAsync(Guid.CreateVersion7(), new(hepsiburada.Id, [variant.Id], true), CancellationToken.None)).Succeeded);

        await using var readDb = fixture.CreateContext();
        var catalog = CatalogServiceGraph.Create(readDb, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider, new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()));
        var view = (await catalog.GetProductAsync(tenant.Id, product.Id, CancellationToken.None)).Value!;
        var statuses = view.Variants.Single(x => x.Id == variant.Id).PlatformStatuses!;
        Assert.True(statuses.Single(x => x.ConnectionId == trendyol.Id).FollowsPanelPrice);
        Assert.False(statuses.Single(x => x.ConnectionId == hepsiburada.Id).FollowsPanelPrice);
        Assert.Null(view.Variants.Single(x => x.Id == second.Id).PlatformStatuses!.Single(x => x.ConnectionId == trendyol.Id).FollowsPanelPrice);
    }

    // K1: a stock count set by hand reaches every connection with an ACTIVE offer for the variant.
    [PostgreSqlFact]
    public async Task ManualStockCount_QueuesADispatchForEveryConnectionSellingTheVariant()
    {
        var tenant = NewTenant("stock-fan-out");
        var trendyol = NewConnection(tenant, "TRENDYOL", writesEnabled: true);
        var n11 = NewConnection(tenant, "N11", writesEnabled: true);
        var pazarama = NewConnection(tenant, "PAZARAMA", writesEnabled: true);
        var passive = NewConnection(tenant, "HEPSIBURADA", writesEnabled: true);
        passive.Status = "PASSIVE";
        // Writes off: the dispatch would send nothing, so none is queued (audit 2026-10-20 Q7).
        var writesOff = NewConnection(tenant, "HEPSIBURADA");
        // Decision A: master switch on but the automatic price/stock policies off (one of them, or no rows): none either.
        var policiesOff = NewConnection(tenant, "PTTAVM", writesEnabled: true);
        var priceOff = NewConnection(tenant, "SHOPIFY", writesEnabled: true);
        var noPolicyRows = NewConnection(tenant, "TRENDYOL", writesEnabled: true);
        var (product, variant) = NewVariant(tenant, "FAN-1", "8690000000011");
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.AddRange(trendyol, n11, pazarama, passive, writesOff, policiesOff, priceOff, noPolicyRows);
            seed.Products.Add(product);
            seed.ProductVariants.Add(variant);
            seed.InventoryItems.Add(NewInventory(tenant, variant, 5m));
            seed.ChannelOffers.AddRange(NewOffer(tenant, trendyol, variant), NewOffer(tenant, n11, variant), NewOffer(tenant, pazarama, variant, status: "INACTIVE"), NewOffer(tenant, passive, variant), NewOffer(tenant, writesOff, variant), NewOffer(tenant, policiesOff, variant), NewOffer(tenant, priceOff, variant), NewOffer(tenant, noPolicyRows, variant));
            foreach (var open in new[] { trendyol, n11, pazarama, passive, writesOff }) seed.ConnectionSyncPolicies.AddRange(AutomaticWritePolicies(tenant, open));
            seed.ConnectionSyncPolicies.AddRange(AutomaticWritePolicies(tenant, policiesOff, enabled: false));
            seed.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = priceOff.Id, ResourceType = MarketplaceExternalWritePolicies.Stock, IntervalSeconds = 0, Enabled = true, Version = 1 });
            seed.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = priceOff.Id, ResourceType = MarketplaceExternalWritePolicies.Price, IntervalSeconds = 0, Enabled = false, Version = 1 });
            await seed.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        var service = new InventoryService(db, new CursorCodec(new EphemeralDataProtectionProvider(), TimeProvider.System), fixture.TimeProvider, new ConfigurationBuilder().Build());
        var result = await service.SetOnHandAsync(tenant.Id, Guid.CreateVersion7(), variant.Id, new StockSetCommand(8m, 5m, "Sayım farkı", "count-1"), $"count-{Guid.NewGuid():N}", "stock-fan-out", CancellationToken.None);

        Assert.True(result.Succeeded, result.Error?.Message);
        var dispatchConnections = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenant.Id && x.JobType == MarketplaceJobTypes.StockProjectionDispatch)
            .Select(x => x.ConnectionId)
            .ToListAsync();
        Assert.Equal(new Guid?[] { trendyol.Id, n11.Id }.OrderBy(x => x), dispatchConnections.OrderBy(x => x));
    }

    // 24 Nov 2026: the N11, Pazarama and PttAVM checks moved into functions the orphaned-issue pass calls too. The automatic
    // build still leaves out the same offers with the same codes and, word for word, the same sentences as before the move
    // (written out here as they were in the composer, not built from the new functions).
    [PostgreSqlFact]
    public async Task TheN11PazaramaAndPttAvmRefusalsKeepTheirCodesAndSentences()
    {
        var tenant = NewTenant("send-refusals-golden");
        var n11 = NewConnection(tenant, "N11");
        var pazarama = NewConnection(tenant, "PAZARAMA");
        var ptt = NewConnection(tenant, "PTTAVM");
        var products = new List<Product>();
        var variants = new List<ProductVariant>();
        var offers = new List<ChannelOffer>();
        var links = new List<MarketplaceVariantLink>();
        ProductVariant Add(PlatformConnection connection, string sku, string code, Action<ChannelOffer>? offer = null, Guid? productId = null, string modelCode = "MODEL-1")
        {
            var (product, variant) = NewVariant(tenant, sku, $"86900{variants.Count:D8}", productId);
            variant.ModelCode = modelCode;
            if (productId is null) products.Add(product);
            variants.Add(variant);
            var row = NewOffer(tenant, connection, variant);
            offer?.Invoke(row);
            offers.Add(row);
            links.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = variant.Id, ExternalId = code });
            return variant;
        }
        var n1 = Add(n11, "GLD-N1", "GLD-N1", offer => offer.Currency = "USD");
        var p1 = Add(pazarama, "GLD-P1", "GLD-P1", offer => offer.Currency = "USD");
        var p2 = Add(pazarama, "GLD-P2", new string('A', 101));
        // No price in force, a price change and no stock change: the third Pazarama refusal.
        var p3 = Add(pazarama, "GLD-P3", "GLD-P3", offer => { offer.ListPrice = 0m; offer.SalePrice = 0m; offer.LastStockProjectionVersion = 1; });
        var t1 = Add(ptt, "GLD-T1", "GLD-T1", offer => offer.Currency = "USD", modelCode: "M-T1");
        var t2 = Add(ptt, "GLD-T2", new string('C', 251), modelCode: "M-T2");
        // A PttAVM product with variants (linked by its model code) whose variants carry no colour or size.
        var t3 = Add(ptt, "GLD-T3", "GLD-T3");
        var t4 = Add(ptt, "GLD-T4", "GLD-T4", productId: t3.ProductId);
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.AddRange(n11, pazarama, ptt);
            seed.Products.AddRange(products);
            seed.ProductVariants.AddRange(variants);
            seed.InventoryItems.AddRange(variants.Select(variant => NewInventory(tenant, variant, 5m)));
            seed.ChannelOffers.AddRange(offers);
            seed.MarketplaceVariantLinks.AddRange(links);
            seed.MarketplaceProductLinks.Add(new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = ptt.Id, ProductId = t3.ProductId, ExternalId = "PTT-GLD", ExternalCode = "MODEL-1", Version = 1 });
            await seed.SaveChangesAsync();
        }

        async Task<List<(Guid, string, string)>> RefusedAsync(PlatformConnection connection)
        {
            await using var db = fixture.CreateContext();
            var composer = new PriceInventoryComposer(db);
            await composer.BuildAsync(tenant.Id, connection.Id, new() { Automatic = true }, CancellationToken.None);
            return composer.InvalidOffers.Select(x => (x.VariantId, x.Code, x.Message)).OrderBy(x => x.Message, StringComparer.Ordinal).ToList();
        }
        List<(Guid, string, string)> Expected(params (Guid, string, string)[] rows) => rows.OrderBy(x => x.Item3, StringComparer.Ordinal).ToList();

        Assert.Equal(Expected((n1.Id, "CHANNEL_OFFER_INVALID", "'GLD-N1' için N11 teklifinde TRY para birimi ve sıfırdan büyük satış fiyatı gerekir.")), await RefusedAsync(n11));
        Assert.Equal(Expected(
            (p1.Id, "CHANNEL_OFFER_INVALID", "'GLD-P1' için Pazarama teklifinde TRY para birimi ve sıfırdan büyük satış fiyatı gerekir."),
            (p2.Id, "PAZARAMA_BARCODE_INVALID", "'GLD-P2' için Pazarama barkodu boş veya 100 karakterden uzun."),
            (p3.Id, "CHANNEL_OFFER_INVALID", "'GLD-P3' için Pazarama teklifinde TRY para birimi ve sıfırdan büyük satış fiyatı gerekir.")), await RefusedAsync(pazarama));
        Assert.Equal(Expected(
            (t1.Id, "CHANNEL_OFFER_INVALID", "'GLD-T1' için PttAVM teklifinde TRY para birimi ve 1'den büyük satış fiyatı gerekir."),
            (t2.Id, "CHANNEL_OFFER_INVALID", "'GLD-T2' için PttAVM kodu boş veya 250 karakterden uzun."),
            (t3.Id, "CHANNEL_OFFER_INVALID", "'GLD-T3' PttAVM'de MODEL-1 ürününün varyantı; PttAVM varyantı renk ve beden değeriyle tanır, bu varyantta renk veya beden seçeneği yok. Fiyat ve stok gönderilmedi."),
            (t4.Id, "CHANNEL_OFFER_INVALID", "'GLD-T4' PttAVM'de MODEL-1 ürününün varyantı; PttAVM varyantı renk ve beden değeriyle tanır, bu varyantta renk veya beden seçeneği yok. Fiyat ve stok gönderilmedi.")), await RefusedAsync(ptt));
    }

    // Scan 1 Jan 2027: one Hepsiburada stock code with a space, or one written on two listings, had the whole file of 500 refused. Those
    // listings stay out with their reason, the others go.
    [PostgreSqlFact]
    public async Task AHepsiburadaCodeItsFileCannotCarry_StaysOut_AndTheOthersGo()
    {
        var tenant = NewTenant("hb-code-invalid");
        var hepsiburada = NewConnection(tenant, "HEPSIBURADA");
        string[] listed = ["HBC-1", "HBC 2", "HBC-SAME", "hbc-same"];
        var cards = listed.Select((_, index) => NewVariant(tenant, $"PANEL-{index}", $"86911{index:D8}")).ToArray();
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(hepsiburada);
            seed.Products.AddRange(cards.Select(card => card.Product));
            seed.ProductVariants.AddRange(cards.Select(card => card.Variant));
            seed.InventoryItems.AddRange(cards.Select(card => NewInventory(tenant, card.Variant, 5m)));
            seed.ChannelOffers.AddRange(cards.Select(card => NewOffer(tenant, hepsiburada, card.Variant)));
            seed.MarketplaceVariantLinks.AddRange(cards.Select((card, index) => new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = hepsiburada.Id, VariantId = card.Variant.Id, ExternalId = $"HBCV0000HBC{index}", ExternalSku = listed[index] }));
            await seed.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        var composer = new PriceInventoryComposer(db);
        var built = await composer.BuildAsync(tenant.Id, hepsiburada.Id, new() { Automatic = true }, CancellationToken.None);

        Assert.True(built.Succeeded, built.Error?.Message);
        Assert.Equal(["HBC-1"], built.Value!.Lines.Select(line => line.MerchantSku));
        Assert.Equal(cards[1..].Select(card => (card.Variant.Id, "HEPSIBURADA_LISTING_CODE_INVALID")).OrderBy(x => x.Id), composer.InvalidOffers.Select(x => (x.VariantId, x.Code)).OrderBy(x => x.VariantId));
        Assert.True(PriceStockOfferIssueCodes.IsOfferProblem("HEPSIBURADA_LISTING_CODE_INVALID"));

        // A stock change of one of the two alone meets the other listing of its code too.
        var single = new PriceInventoryComposer(db);
        var alone = await single.BuildAsync(tenant.Id, hepsiburada.Id, new() { Automatic = true, VariantId = cards[2].Variant.Id }, CancellationToken.None);
        Assert.False(alone.Succeeded);
        Assert.Equal(cards[2].Variant.Id, Assert.Single(single.InvalidOffers).VariantId);
    }

    // K2: a candidate whose offer cannot be sent no longer stops the reconcile scan.
    [PostgreSqlFact]
    public async Task StockReconcile_ContinuesPastACandidateWithAnInvalidOffer()
    {
        var tenant = NewTenant("stock-reconcile-continue");
        var n11 = NewConnection(tenant, "N11", writesEnabled: true);
        var (product, invalid) = NewVariant(tenant, "REC-1", "8690000000028");
        var valid = NewVariant(tenant, "REC-2", "8690000000035", product.Id).Variant;
        var now = fixture.Now;
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(n11);
            seed.ConnectionSyncPolicies.AddRange(AutomaticWritePolicies(tenant, n11));
            seed.Products.Add(product);
            seed.ProductVariants.AddRange(invalid, valid);
            var invalidInventory = NewInventory(tenant, invalid, 4m);
            invalidInventory.ReconciledAt = now.AddHours(-10);
            var validInventory = NewInventory(tenant, valid, 6m);
            validInventory.ReconciledAt = now.AddHours(-5);
            seed.InventoryItems.AddRange(invalidInventory, validInventory);
            seed.ChannelOffers.AddRange(NewOffer(tenant, n11, invalid, currency: "USD"), NewOffer(tenant, n11, valid));
            seed.MarketplaceVariantLinks.AddRange(
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = n11.Id, VariantId = invalid.Id, ExternalId = "REC-1" },
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = n11.Id, VariantId = valid.Id, ExternalId = "REC-2" });
            await seed.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, WritesOnConfiguration(), fixture.TimeProvider);
        var result = await processor.ProcessAsync(tenant.Id, n11.Id, MarketplaceJobTypes.StockReconciliation, "{\"lookbackHours\":1}", "stock-reconcile-continue", CancellationToken.None);

        Assert.True(result.Succeeded, result.ErrorSummary);
        var pushes = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync).Select(x => x.PayloadJson).ToListAsync();
        Assert.Single(pushes);
        Assert.Contains(valid.Id.ToString(), pushes[0], StringComparison.OrdinalIgnoreCase);
        Assert.True(await db.OperationalIssues.AsNoTracking().AnyAsync(x => x.TenantId == tenant.Id && x.Code == "CHANNEL_OFFER_INVALID"));
    }

    // Owner, 24 Nov 2026: an offer issue marked "Sorun Yok" leaves the list with an audit record and stays closed while the
    // send refuses the same values again; once the offer's values change and it is still refused, it opens again. The mark
    // sends nothing and changes no offer.
    [PostgreSqlFact]
    public async Task AnOfferMarkedNoProblem_StaysClosedOnTheSameValues_AndOpensAgainWhenTheyChange()
    {
        var tenant = NewTenant("offer-no-problem");
        var n11 = NewConnection(tenant, "N11", writesEnabled: true);
        var (product, invalid) = NewVariant(tenant, "NOP-1", "8690000000042");
        var valid = NewVariant(tenant, "NOP-2", "8690000000059", product.Id).Variant;
        var owner = Guid.CreateVersion7();
        var offer = NewOffer(tenant, n11, invalid, currency: "USD");
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(n11);
            seed.ConnectionSyncPolicies.AddRange(AutomaticWritePolicies(tenant, n11));
            seed.Products.Add(product);
            seed.ProductVariants.AddRange(invalid, valid);
            seed.InventoryItems.AddRange(NewInventory(tenant, invalid, 4m), NewInventory(tenant, valid, 6m));
            seed.ChannelOffers.AddRange(offer, NewOffer(tenant, n11, valid));
            seed.MarketplaceVariantLinks.AddRange(
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = n11.Id, VariantId = invalid.Id, ExternalId = "NOP-1" },
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = n11.Id, VariantId = valid.Id, ExternalId = "NOP-2" });
            await seed.SaveChangesAsync();
        }
        var key = $"stock-projection-offer-invalid:{n11.Id:N}:{invalid.Id:N}";
        async Task ReconcileAsync()
        {
            await using var db = fixture.CreateContext();
            // The push the previous pass queued is out of the way, so the next pass builds again.
            await db.IntegrationJobs.Where(x => x.TenantId == tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync).ExecuteDeleteAsync();
            var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, WritesOnConfiguration(), fixture.TimeProvider);
            var result = await processor.ProcessAsync(tenant.Id, n11.Id, MarketplaceJobTypes.StockReconciliation, "{\"lookbackHours\":1}", "offer-no-problem", CancellationToken.None);
            Assert.True(result.Succeeded, result.ErrorSummary);
        }
        async Task<OperationalIssue> IssueAsync()
        {
            await using var db = fixture.CreateContext();
            return await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.DedupeKey == key);
        }

        await ReconcileAsync();
        Assert.Equal(IssueStatus.Open, (await IssueAsync()).Status);

        await using (var db = fixture.CreateContext())
        {
            var service = new PriceStockMonitorService(db, WritesOnConfiguration(), fixture.TimeProvider);
            var marked = await service.MarkOffersNoProblemAsync(tenant.Id, n11.Id, [invalid.Id, valid.Id], owner, "mark-1", CancellationToken.None);
            Assert.True(marked.Succeeded, marked.Error?.Message);
            Assert.Equal(new PriceStockOfferNoProblemView(1, 1), marked.Value);
            // A repeat finds it closed and writes nothing more.
            Assert.Equal(new PriceStockOfferNoProblemView(0, 2), (await service.MarkOffersNoProblemAsync(tenant.Id, n11.Id, [invalid.Id, valid.Id], owner, "mark-2", CancellationToken.None)).Value);
            var list = await service.InvalidOffersAsync(tenant.Id, n11.Id, null, null, 1, 50, CancellationToken.None);
            Assert.Equal(0, list.Value!.TotalCount);
            // Another tenant's connection is not found.
            Assert.Equal("CONNECTION_NOT_FOUND", (await service.MarkOffersNoProblemAsync(Guid.CreateVersion7(), n11.Id, [invalid.Id], owner, "mark-3", CancellationToken.None)).Error!.Code);
            var audit = await db.AuditLogs.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.Action == "OFFER_ISSUE_MARKED_NO_PROBLEM");
            Assert.Equal(owner, audit.ActorUserId);
            Assert.Equal((await IssueAsync()).Id.ToString("D"), audit.TargetId);
            // Nothing about the offer changed.
            var stored = await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.Id == offer.Id);
            Assert.Equal((offer.Currency, offer.ListPrice, offer.SalePrice, offer.Version), (stored.Currency, stored.ListPrice, stored.SalePrice, stored.Version));
            await db.OperationalIssues.Where(x => x.TenantId == tenant.Id && x.DedupeKey == key).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastSeenAt, fixture.Now.AddDays(-40)));
        }
        var markedIssue = await IssueAsync();
        Assert.Equal(IssueStatus.Resolved, markedIssue.Status);
        Assert.Contains(" Sorun Yok olarak işaretlendi", markedIssue.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain(" · ", markedIssue.Summary, StringComparison.Ordinal);

        // The send refuses the same values again: the issue stays closed and is only seen again.
        await ReconcileAsync();
        var seenAgain = await IssueAsync();
        Assert.Equal(IssueStatus.Resolved, seenAgain.Status);
        Assert.Equal(markedIssue.Summary, seenAgain.Summary);
        Assert.True(seenAgain.LastSeenAt > fixture.Now.AddDays(-1));

        // The offer's list price changes and it is still refused (USD): the issue opens again with the send's summary.
        await using (var db = fixture.CreateContext())
            await db.ChannelOffers.Where(x => x.Id == offer.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ListPrice, offer.ListPrice + 10m).SetProperty(x => x.Version, x => x.Version + 1));
        await ReconcileAsync();
        var reopened = await IssueAsync();
        Assert.Equal(IssueStatus.Open, reopened.Status);
        Assert.DoesNotContain("Sorun Yok", reopened.Summary, StringComparison.Ordinal);
    }

    // Review of 24 Nov 2026: a barcode refusal is marked on the barcode the check looked at, not only on the prices. A new
    // barcode that is still refused opens the row again; the same barcode keeps it closed.
    [PostgreSqlFact]
    public async Task ABarcodeRefusalMarkedNoProblem_OpensAgainWhenTheBarcodeChangesAndIsStillRefused()
    {
        var tenant = NewTenant("offer-no-problem-barcode");
        var pazarama = NewConnection(tenant, "PAZARAMA", writesEnabled: true);
        var (product, invalid) = NewVariant(tenant, "NOB-1", "8690000000080");
        var valid = NewVariant(tenant, "NOB-2", "8690000000097", product.Id).Variant;
        var linkId = Guid.CreateVersion7();
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(pazarama);
            seed.ConnectionSyncPolicies.AddRange(AutomaticWritePolicies(tenant, pazarama));
            seed.Products.Add(product);
            seed.ProductVariants.AddRange(invalid, valid);
            seed.InventoryItems.AddRange(NewInventory(tenant, invalid, 4m), NewInventory(tenant, valid, 6m));
            seed.ChannelOffers.AddRange(NewOffer(tenant, pazarama, invalid), NewOffer(tenant, pazarama, valid));
            seed.MarketplaceVariantLinks.AddRange(
                new MarketplaceVariantLink { Id = linkId, TenantId = tenant.Id, ConnectionId = pazarama.Id, VariantId = invalid.Id, ExternalId = new string('A', 101) },
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = pazarama.Id, VariantId = valid.Id, ExternalId = "NOB-2" });
            await seed.SaveChangesAsync();
        }
        var key = $"stock-projection-offer-invalid:{pazarama.Id:N}:{invalid.Id:N}";
        async Task ReconcileAsync()
        {
            await using var db = fixture.CreateContext();
            await db.IntegrationJobs.Where(x => x.TenantId == tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync).ExecuteDeleteAsync();
            var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, WritesOnConfiguration(), fixture.TimeProvider);
            var result = await processor.ProcessAsync(tenant.Id, pazarama.Id, MarketplaceJobTypes.StockReconciliation, "{\"lookbackHours\":1}", "offer-no-problem-barcode", CancellationToken.None);
            Assert.True(result.Succeeded, result.ErrorSummary);
        }
        async Task<OperationalIssue> IssueAsync()
        {
            await using var db = fixture.CreateContext();
            return await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.DedupeKey == key);
        }

        await ReconcileAsync();
        Assert.Equal(("PAZARAMA_BARCODE_INVALID", IssueStatus.Open), ((await IssueAsync()).Code, (await IssueAsync()).Status));
        await using (var db = fixture.CreateContext())
            Assert.Equal(1, (await new PriceStockMonitorService(db, WritesOnConfiguration(), fixture.TimeProvider).MarkOffersNoProblemAsync(tenant.Id, pazarama.Id, [invalid.Id], Guid.CreateVersion7(), "mark", CancellationToken.None)).Value!.Marked);

        await ReconcileAsync();
        Assert.Equal(IssueStatus.Resolved, (await IssueAsync()).Status);

        // Another barcode, still too long: the prices did not change, the row comes back.
        await using (var db = fixture.CreateContext())
            await db.MarketplaceVariantLinks.Where(x => x.Id == linkId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ExternalId, new string('B', 101)));
        await ReconcileAsync();
        var reopened = await IssueAsync();
        Assert.Equal(("PAZARAMA_BARCODE_INVALID", IssueStatus.Open), (reopened.Code, reopened.Status));
    }

    // Review of 24 Nov 2026: a PttAVM code refusal marked "Sorun Yok" stays closed on the same code and opens again on a
    // new code that is still refused; a mark written before the "v2:" shape (prices only) keeps it closed on a new code.
    [PostgreSqlFact]
    public async Task APttAvmCodeRefusalMarkedNoProblem_OpensAgainOnANewCode_AndAnOldShapeMarkKeepsItClosed()
    {
        var tenant = NewTenant("offer-no-problem-ptt-code");
        var ptt = NewConnection(tenant, "PTTAVM", writesEnabled: true);
        var (marked, oldMarked) = (NewVariant(tenant, "NOT-1", "8690000000103"), NewVariant(tenant, "NOT-2", "8690000000110"));
        marked.Variant.ModelCode = "M-NOT-1";
        oldMarked.Variant.ModelCode = "M-NOT-2";
        var markedLink = new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = ptt.Id, VariantId = marked.Variant.Id, ExternalId = new string('A', 251) };
        var oldLink = new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = ptt.Id, VariantId = oldMarked.Variant.Id, ExternalId = new string('B', 251) };
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(ptt);
            seed.ConnectionSyncPolicies.AddRange(AutomaticWritePolicies(tenant, ptt));
            seed.Products.AddRange(marked.Product, oldMarked.Product);
            seed.ProductVariants.AddRange(marked.Variant, oldMarked.Variant);
            seed.InventoryItems.AddRange(NewInventory(tenant, marked.Variant, 4m), NewInventory(tenant, oldMarked.Variant, 4m));
            seed.ChannelOffers.AddRange(NewOffer(tenant, ptt, marked.Variant), NewOffer(tenant, ptt, oldMarked.Variant));
            seed.MarketplaceVariantLinks.AddRange(markedLink, oldLink);
            await seed.SaveChangesAsync();
        }
        string Key(ProductVariant variant) => $"stock-projection-offer-invalid:{ptt.Id:N}:{variant.Id:N}";
        async Task ReconcileAsync()
        {
            await using var db = fixture.CreateContext();
            await db.IntegrationJobs.Where(x => x.TenantId == tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync).ExecuteDeleteAsync();
            var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, WritesOnConfiguration(), fixture.TimeProvider);
            var result = await processor.ProcessAsync(tenant.Id, ptt.Id, MarketplaceJobTypes.StockReconciliation, "{\"lookbackHours\":1}", "offer-no-problem-ptt-code", CancellationToken.None);
            Assert.True(result.Succeeded, result.ErrorSummary);
        }
        async Task<IssueStatus> StatusAsync(ProductVariant variant)
        {
            await using var db = fixture.CreateContext();
            var key = Key(variant);
            return (await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.DedupeKey == key)).Status;
        }

        await ReconcileAsync();
        Assert.Equal((IssueStatus.Open, IssueStatus.Open), (await StatusAsync(marked.Variant), await StatusAsync(oldMarked.Variant)));
        await using (var db = fixture.CreateContext())
        {
            Assert.Equal(1, (await new PriceStockMonitorService(db, WritesOnConfiguration(), fixture.TimeProvider).MarkOffersNoProblemAsync(tenant.Id, ptt.Id, [marked.Variant.Id], Guid.CreateVersion7(), "mark", CancellationToken.None)).Value!.Marked);
            // A mark as the first version wrote it: the prices alone, no "v2:".
            var offer = await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.VariantId == oldMarked.Variant.Id);
            var oldShape = OfferIssueNoProblem.Mark(OfferIssueNoProblem.Fingerprint("CHANNEL_OFFER_INVALID", offer.Currency, offer.ListPrice, offer.SalePrice));
            var oldKey = Key(oldMarked.Variant);
            await db.OperationalIssues.Where(x => x.TenantId == tenant.Id && x.DedupeKey == oldKey)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, IssueStatus.Resolved).SetProperty(x => x.Summary, x => x.Summary + oldShape));
        }

        // The same codes: both stay closed.
        await ReconcileAsync();
        Assert.Equal((IssueStatus.Resolved, IssueStatus.Resolved), (await StatusAsync(marked.Variant), await StatusAsync(oldMarked.Variant)));

        // New codes, still too long: the current mark opens again; the old-shape mark has no code in it and stays closed.
        await using (var db = fixture.CreateContext())
        {
            await db.MarketplaceVariantLinks.Where(x => x.Id == markedLink.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ExternalId, new string('C', 251)));
            await db.MarketplaceVariantLinks.Where(x => x.Id == oldLink.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ExternalId, new string('D', 251)));
        }
        await ReconcileAsync();
        Assert.Equal((IssueStatus.Open, IssueStatus.Resolved), (await StatusAsync(marked.Variant), await StatusAsync(oldMarked.Variant)));
    }

    // The retention keeps a "Sorun Yok" mark while its offer exists (also after a month with the writes off), and removes
    // it once the offer is gone, like any resolved issue.
    [PostgreSqlFact]
    public async Task TheRetentionKeepsANoProblemMarkWhileItsOfferExists()
    {
        var tenant = NewTenant("offer-no-problem-retention");
        var n11 = NewConnection(tenant, "N11");
        var (product, kept) = NewVariant(tenant, "NOR-1", "8690000000066");
        var gone = NewVariant(tenant, "NOR-2", "8690000000073", product.Id).Variant;
        var old = fixture.Now.AddDays(-60);
        OperationalIssue Marked(ProductVariant variant, bool mark) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            DedupeKey = $"stock-projection-offer-invalid:{n11.Id:N}:{variant.Id:N}",
            Code = "CHANNEL_OFFER_INVALID",
            Summary = "test" + (mark ? " · Sorun Yok olarak işaretlendi [değerler: 0123456789abcdef]" : ""),
            Status = IssueStatus.Resolved,
            FirstSeenAt = old,
            LastSeenAt = old,
            ResolvedAt = old,
            OccurrenceCount = 1
        };
        var keptIssue = Marked(kept, true);
        var goneIssue = Marked(gone, true);
        var plainIssue = Marked(kept, false);
        plainIssue.DedupeKey = $"stock-projection-offer-invalid:{n11.Id:N}:{Guid.CreateVersion7():N}";
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(n11);
            seed.Products.Add(product);
            seed.ProductVariants.AddRange(kept, gone);
            seed.ChannelOffers.Add(NewOffer(tenant, n11, kept, currency: "USD"));
            seed.OperationalIssues.AddRange(keptIssue, goneIssue, plainIssue);
            await seed.SaveChangesAsync();
        }
        await using (var db = fixture.CreateContext())
            await new OperationalIssueRetentionService(db, fixture.TimeProvider).DeleteResolvedAsync(TimeSpan.FromDays(30), CancellationToken.None);
        await using var check = fixture.CreateContext();
        var left = await check.OperationalIssues.AsNoTracking().Where(x => x.TenantId == tenant.Id).Select(x => x.Id).ToListAsync();
        Assert.Equal([keptIssue.Id], left);
    }


    // K-2: "update prices and stock" takes the marketplace number read at the page read. An order the panel took from
    // stock after that read is not in the number, so it comes off again; an order held as a reservation from before
    // the read is already off the number, so it is added back (its reservation takes it later). The change is a
    // stock ledger row and a dispatch to the connections selling the variant.
    [PostgreSqlFact]
    public async Task CatalogStockUpdate_CountsOrdersAfterTheReadAndReservationsBeforeIt()
    {
        var tenant = NewTenant("catalog-stock-orders");
        var shopify = NewConnection(tenant, "SHOPIFY", writesEnabled: true);
        var (product, ordered) = NewVariant(tenant, "K2-ORDERED", "8690000000501");
        var reserved = NewVariant(tenant, "K2-RESERVED", "8690000000502", product.Id).Variant;
        var orderedInventory = NewInventory(tenant, ordered, 10m);
        orderedInventory.ProjectionVersion = 2;
        orderedInventory.Version = 2;
        var reservedInventory = NewInventory(tenant, reserved, 0m);
        reservedInventory.Reserved = 2m;
        reservedInventory.ProjectionVersion = 3;
        reservedInventory.Version = 3;
        var reservationSource = Guid.CreateVersion7().ToString("D");
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(shopify);
            seed.ConnectionSyncPolicies.AddRange(AutomaticWritePolicies(tenant, shopify));
            seed.Products.Add(product);
            seed.ProductVariants.AddRange(ordered, reserved);
            seed.InventoryItems.AddRange(orderedInventory, reservedInventory);
            seed.ChannelOffers.AddRange(NewOffer(tenant, shopify, ordered), NewOffer(tenant, shopify, reserved));
            seed.MarketplaceProductLinks.Add(new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = shopify.Id, ProductId = product.Id, ExternalId = "k2-product", LastImportedProductVersion = product.Version, SyncStatus = "SYNCED", Version = 1 });
            seed.MarketplaceVariantLinks.AddRange(
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = shopify.Id, VariantId = ordered.Id, ExternalId = "k2-ordered" },
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = shopify.Id, VariantId = reserved.Id, ExternalId = "k2-reserved" });
            // Two units of an order the panel could not take from stock an hour ago: held as a reservation.
            seed.StockReservations.Add(new StockReservation { Id = Guid.CreateVersion7(), TenantId = tenant.Id, InventoryItemId = reservedInventory.Id, SourceType = "ORDER_LINE", SourceId = reservationSource, Quantity = 2m, Status = ReservationStatus.Active, Version = 1 });
            seed.StockLedgerEntries.Add(new StockLedgerEntry { Id = Guid.CreateVersion7(), TenantId = tenant.Id, InventoryItemId = reservedInventory.Id, MovementType = "ORDER_RESERVED", QuantityDelta = -2m, SourceType = "ORDER_LINE", SourceId = reservationSource, SourceEventId = $"k2:{reservationSource}", IdempotencyKey = $"k2-reserved:{reservationSource}", OccurredAt = DateTimeOffset.UtcNow.AddHours(-1), RecordedAt = DateTimeOffset.UtcNow.AddHours(-1), CorrelationId = "k2" });
            await seed.SaveChangesAsync();
        }

        RemoteCatalogVariant Remote(string id, string sku, string barcode, decimal stock) => new(id, sku, barcode, null, new Dictionary<string, string>(), false, 120m, 150m, 20m, stock, "TRY", "{}");
        var port = new CatalogReadPort(
            new RemoteCatalogProduct("k2-product", null, "Ürün", "", null, null, null, null, [], [Remote("k2-ordered", "K2-ORDERED", "8690000000501", 12m), Remote("k2-reserved", "K2-RESERVED", "8690000000502", 8m)], "{}"),
            async () =>
            {
                // While the page is being read, an order takes two units of the first variant from stock in the panel.
                await using var orders = fixture.CreateContext();
                var item = await orders.InventoryItems.SingleAsync(x => x.Id == orderedInventory.Id);
                item.OnHand -= 2m;
                item.Available = item.OnHand;
                item.ProjectionVersion++;
                item.Version++;
                var source = Guid.CreateVersion7().ToString("D");
                orders.StockLedgerEntries.Add(new StockLedgerEntry { Id = Guid.CreateVersion7(), TenantId = tenant.Id, InventoryItemId = item.Id, MovementType = "ORDER_RECEIVED", QuantityDelta = -2m, SourceType = "ORDER_LINE", SourceId = source, SourceEventId = $"k2:{source}", IdempotencyKey = $"k2-received:{source}", OccurredAt = DateTimeOffset.UtcNow, RecordedAt = DateTimeOffset.UtcNow, CorrelationId = "k2" });
                await orders.SaveChangesAsync();
            });

        await using (var db = fixture.CreateContext())
        {
            var processor = new MarketplaceJobProcessor(db, null!, null!, port, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);
            var result = await processor.ProcessAsync(tenant.Id, shopify.Id, MarketplaceJobTypes.ShopifyProductSync, "{\"full\":true,\"updateExistingProducts\":false,\"updateExistingPricesAndStock\":true}", "catalog-stock-orders", CancellationToken.None);
            Assert.True(result.Succeeded, result.ErrorSummary);
        }

        await using var check = fixture.CreateContext();
        var orderedAfter = await check.InventoryItems.AsNoTracking().SingleAsync(x => x.Id == orderedInventory.Id);
        var reservedAfter = await check.InventoryItems.AsNoTracking().SingleAsync(x => x.Id == reservedInventory.Id);
        Assert.Equal(10m, orderedAfter.OnHand);
        Assert.Equal(10m, orderedAfter.Available);
        Assert.Equal(10m, reservedAfter.OnHand);
        Assert.Equal(8m, reservedAfter.Available);
        var imports = await check.StockLedgerEntries.AsNoTracking()
            .Where(x => x.TenantId == tenant.Id && x.MovementType == MarketplaceStockImportPolicy.MovementType)
            .ToDictionaryAsync(x => x.InventoryItemId, x => x.QuantityDelta);
        Assert.Equal(2m, imports[orderedInventory.Id]);
        Assert.Equal(10m, imports[reservedInventory.Id]);
        var dispatched = await check.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenant.Id && x.JobType == MarketplaceJobTypes.StockProjectionDispatch)
            .Select(x => x.PayloadJson)
            .ToListAsync();
        Assert.Contains(dispatched, payload => payload.Contains(ordered.Id.ToString(), StringComparison.OrdinalIgnoreCase));
        Assert.Contains(dispatched, payload => payload.Contains(reserved.Id.ToString(), StringComparison.OrdinalIgnoreCase));
    }

    // "Update Prices" and "Update Stock" are separate choices: each overwrites only its own value on an existing
    // variant. A job queued before the split carries the single legacy flag, which still stands for both.
    [PostgreSqlTheory]
    [InlineData("{\"full\":true,\"updateExistingProducts\":false,\"updatePrices\":true,\"updateStock\":false}", true, false)]
    [InlineData("{\"full\":true,\"updateExistingProducts\":false,\"updatePrices\":false,\"updateStock\":true}", false, true)]
    [InlineData("{\"full\":true,\"updateExistingProducts\":false,\"updatePrices\":true,\"updateStock\":true}", true, true)]
    [InlineData("{\"full\":true,\"updateExistingProducts\":false}", false, false)]
    [InlineData("{\"full\":true,\"updateExistingProducts\":false,\"updateExistingPricesAndStock\":true}", true, true)]
    [InlineData("{\"full\":true,\"updateExistingProducts\":false,\"updateExistingPricesAndStock\":false}", false, false)]
    public async Task CatalogImport_AppliesPricesAndStockIndependently(string payload, bool pricesChange, bool stockChanges)
    {
        var tenant = NewTenant("catalog-price-stock-split");
        var shopify = NewConnection(tenant, "SHOPIFY", writesEnabled: true);
        var (product, variant) = NewVariant(tenant, "SPLIT-1", "8690000000601");
        var inventory = NewInventory(tenant, variant, 10m);
        var offer = NewOffer(tenant, shopify, variant);
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(shopify);
            seed.ConnectionSyncPolicies.AddRange(AutomaticWritePolicies(tenant, shopify));
            seed.Products.Add(product);
            seed.ProductVariants.Add(variant);
            seed.InventoryItems.Add(inventory);
            seed.ChannelOffers.Add(offer);
            seed.MarketplaceProductLinks.Add(new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = shopify.Id, ProductId = product.Id, ExternalId = "split-product", LastImportedProductVersion = product.Version, SyncStatus = "SYNCED", Version = 1 });
            seed.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = shopify.Id, VariantId = variant.Id, ExternalId = "split-variant" });
            await seed.SaveChangesAsync();
        }

        var remote = new RemoteCatalogVariant("split-variant", "SPLIT-1", "8690000000601", null, new Dictionary<string, string>(), false, 90m, 100m, 20m, 7m, "TRY", "{}");
        var port = new CatalogReadPort(new RemoteCatalogProduct("split-product", null, "Ürün", "", null, null, null, null, [], [remote], "{}"), () => Task.CompletedTask);
        await using (var db = fixture.CreateContext())
        {
            var processor = new MarketplaceJobProcessor(db, null!, null!, port, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);
            var result = await processor.ProcessAsync(tenant.Id, shopify.Id, MarketplaceJobTypes.ShopifyProductSync, payload, "catalog-price-stock-split", CancellationToken.None);
            Assert.True(result.Succeeded, result.ErrorSummary);
        }

        await using var check = fixture.CreateContext();
        var inventoryAfter = await check.InventoryItems.AsNoTracking().SingleAsync(x => x.Id == inventory.Id);
        var offerAfter = await check.ChannelOffers.AsNoTracking().SingleAsync(x => x.Id == offer.Id);
        Assert.Equal(stockChanges ? 7m : 10m, inventoryAfter.OnHand);
        Assert.Equal(pricesChange ? 90m : 120m, offerAfter.SalePrice);
    }

    private sealed class CatalogReadPort(RemoteCatalogProduct snapshot, Func<Task> duringRead) : IProductPort
    {
        public async Task<AdapterResult<AdapterPageResult<RemoteCatalogProduct>>> ListCatalogAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken)
        {
            await duringRead();
            return AdapterResult<AdapterPageResult<RemoteCatalogProduct>>.Success(new([snapshot], null, false, 1));
        }

        public Task<AdapterResult<AdapterPageResult<RemoteProduct>>> ListAsync(AdapterContext context, AdapterPageRequest page, ProductReadFilter filter, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> CreateAsync(AdapterContext context, ProductPublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateUnapprovedAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedContentAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedVariantsAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> UpdateApprovedDeliveryAsync(AdapterContext context, ProductUpdatePublication publication, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationStatus>> GetOperationAsync(AdapterContext context, string externalOperationId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemotePublicationStatus>> GetPublicationStatusAsync(AdapterContext context, string barcode, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteOperationRef>> ArchiveAsync(AdapterContext context, string payloadJson, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    // Q-1/K-1: a price/stock job of the same values that ended without getting them through no longer counts as
    // sent. The reconcile scan retires its key and queues them again (at once after a pre-send stop, an hour after
    // any other failure), while a job still queued is left alone and no second one is opened beside it.
    [PostgreSqlFact]
    public async Task StockReconcile_SendsTheValuesAgainAfterTheirJobFailed()
    {
        var tenant = NewTenant("stock-reconcile-failed-push");
        var n11 = NewConnection(tenant, "N11", writesEnabled: true);
        var (product, variant) = NewVariant(tenant, "RET-1", "8690000000042");
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(n11);
            seed.ConnectionSyncPolicies.AddRange(AutomaticWritePolicies(tenant, n11));
            seed.Products.Add(product);
            seed.ProductVariants.Add(variant);
            seed.InventoryItems.Add(NewInventory(tenant, variant, 2m));
            seed.ChannelOffers.Add(NewOffer(tenant, n11, variant));
            seed.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = n11.Id, VariantId = variant.Id, ExternalId = "RET-1" });
            await seed.SaveChangesAsync();
        }

        async Task<List<IntegrationJob>> ScanAsync()
        {
            await using var db = fixture.CreateContext();
            var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, WritesOnConfiguration(), fixture.TimeProvider);
            var result = await processor.ProcessAsync(tenant.Id, n11.Id, MarketplaceJobTypes.StockReconciliation, "{\"lookbackHours\":1}", "stock-reconcile-failed-push", CancellationToken.None);
            Assert.True(result.Succeeded, result.ErrorSummary);
            return await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync).OrderBy(x => x.CreatedAt).ToListAsync();
        }
        async Task EndAsync(Guid jobId, JobStatus status, string code, TimeSpan ago)
        {
            await using var db = fixture.CreateContext();
            await db.IntegrationJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Status, status).SetProperty(x => x.LastErrorCode, code).SetProperty(x => x.CompletedAt, DateTimeOffset.UtcNow - ago));
        }

        var first = Assert.Single(await ScanAsync());
        // Queued: the next scan finds it and opens nothing beside it.
        Assert.Equal(first.Id, Assert.Single(await ScanAsync()).Id);

        // Blocked before the send because the stock policy was off; the policy is on again.
        await EndAsync(first.Id, JobStatus.Blocked, "EXTERNAL_WRITE_POLICY_DISABLED", TimeSpan.FromMinutes(5));
        var afterBlock = await ScanAsync();
        Assert.Equal(2, afterBlock.Count);
        Assert.Equal($"{first.JobDedupKey}:retired:{first.Id:N}", afterBlock.Single(x => x.Id == first.Id).JobDedupKey);
        var second = afterBlock.Single(x => x.Id != first.Id);
        Assert.Equal(first.JobDedupKey, second.JobDedupKey);
        Assert.Equal(JobStatus.Pending, second.Status);

        // Dead after its retries ten minutes ago: the scan waits out the hour before it sends again.
        await EndAsync(second.Id, JobStatus.Dead, "REMOTE_5XX", TimeSpan.FromMinutes(10));
        Assert.Equal(2, (await ScanAsync()).Count);
        await EndAsync(second.Id, JobStatus.Dead, "REMOTE_5XX", TimeSpan.FromHours(2));
        var afterDead = await ScanAsync();
        Assert.Equal(3, afterDead.Count);
        Assert.Single(afterDead, x => x.JobDedupKey == first.JobDedupKey && x.Status == JobStatus.Pending);
    }

    // Q-1/K-1: the panel's send returns a queued job of the same values, but queues them again when their job failed.
    [PostgreSqlFact]
    public async Task PanelPriceStockSend_QueuesAgainAfterAFailedJobOfTheSameValues()
    {
        var tenant = NewTenant("panel-send-failed-push");
        var n11 = NewConnection(tenant, "N11", writesEnabled: true);
        var (product, variant) = NewVariant(tenant, "PAN-1", "8690000000059");
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(n11);
            seed.Products.Add(product);
            seed.ProductVariants.Add(variant);
            seed.InventoryItems.Add(NewInventory(tenant, variant, 7m));
            seed.ChannelOffers.Add(NewOffer(tenant, n11, variant));
            seed.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = n11.Id, VariantId = variant.Id, ExternalId = "PAN-1" });
            await seed.SaveChangesAsync();
        }

        async Task<Guid> SendAsync()
        {
            await using var db = fixture.CreateContext();
            var service = new InventoryService(db, new CursorCodec(new EphemeralDataProtectionProvider(), TimeProvider.System), fixture.TimeProvider, WritesOnConfiguration());
            var result = await service.EnqueuePriceInventorySyncAsync(tenant.Id, n11.Id, $"send-{Guid.NewGuid():N}", "panel-send-failed-push", CancellationToken.None);
            Assert.True(result.Succeeded, result.Error?.Message);
            return result.Value;
        }

        var first = await SendAsync();
        Assert.Equal(first, await SendAsync());

        await using (var db = fixture.CreateContext())
            await db.IntegrationJobs.Where(x => x.Id == first).ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Status, JobStatus.Dead).SetProperty(x => x.LastErrorCode, "REMOTE_5XX").SetProperty(x => x.CompletedAt, DateTimeOffset.UtcNow));
        var second = await SendAsync();

        Assert.NotEqual(first, second);
        await using var check = fixture.CreateContext();
        var jobs = await check.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.JobType == MarketplaceJobTypes.PriceInventorySync).ToDictionaryAsync(x => x.Id);
        Assert.Equal($"{jobs[second].JobDedupKey}:retired:{first:N}", jobs[first].JobDedupKey);
        Assert.Equal(JobStatus.Pending, jobs[second].Status);
    }

    // PTT AVM keeps a product with variants by its model code and names each variant by its colour and size: the send
    // is one product with the changed variants, priced from the lowest variant with each variant's difference. A
    // product without variants goes by its own code with its stock, and an old option-id link is not sent.
    [PostgreSqlFact]
    public async Task PttAvmPriceStock_SendsAProductWithItsVariantsByColourAndSize()
    {
        var tenant = NewTenant("pttavm-model-variant");
        var pttAvm = NewConnection(tenant, "PTTAVM", writesEnabled: true);
        var (product, small) = NewVariant(tenant, "FK4530-S", "8690000000097", vatRate: 20m);
        var medium = NewVariant(tenant, "FK4530-M", "8690000000103", product.Id).Variant;
        small.OptionSignature = "Renk: Lacivert | Beden: S";
        medium.OptionSignature = "Renk: Lacivert | Beden: M";
        var (single, singleVariant) = NewVariant(tenant, "QU2410121", "QU2410121", vatRate: 20m);
        var (stale, staleVariant) = NewVariant(tenant, "OLD-1", "8690000000110", vatRate: 20m);
        var mediumOffer = NewOffer(tenant, pttAvm, medium);
        mediumOffer.SalePrice = 130m;
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(pttAvm);
            seed.Products.AddRange(product, single, stale);
            seed.ProductVariants.AddRange(small, medium, singleVariant, staleVariant);
            seed.InventoryItems.AddRange(NewInventory(tenant, small, 4m), NewInventory(tenant, medium, 2m), NewInventory(tenant, singleVariant, 3m), NewInventory(tenant, staleVariant, 1m));
            seed.ChannelOffers.AddRange(NewOffer(tenant, pttAvm, small), mediumOffer, NewOffer(tenant, pttAvm, singleVariant), NewOffer(tenant, pttAvm, staleVariant));
            seed.MarketplaceVariantLinks.AddRange(
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = pttAvm.Id, VariantId = small.Id, ExternalId = "FK4530-S" },
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = pttAvm.Id, VariantId = medium.Id, ExternalId = "FK4530-M" },
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = pttAvm.Id, VariantId = singleVariant.Id, ExternalId = "QU2410121" },
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = pttAvm.Id, VariantId = staleVariant.Id, ExternalId = "OLD/7101" });
            seed.MarketplaceProductLinks.AddRange(
                new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = pttAvm.Id, ProductId = product.Id, ExternalId = "1523598789", ExternalCode = "FK4530" },
                new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = pttAvm.Id, ProductId = single.Id, ExternalId = "1523598790", ExternalCode = "QU2410121" });
            await seed.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        var draft = await new PriceInventoryComposer(db).BuildAsync(tenant.Id, pttAvm.Id, new(), CancellationToken.None);

        Assert.True(draft.Succeeded, draft.Error?.Message);
        var items = PttAvmPriceInventoryRules.Items(draft.Value!.PayloadJson)!;
        Assert.Equal(2, items.Count);
        var model = items.Single(x => x.Barcode == "FK4530");
        Assert.Equal(120.00m, model.PriceWithVat);
        Assert.Null(model.Quantity);
        Assert.Equal(2, model.Variants!.Count);
        Assert.Contains(new PttAvmPriceInventoryRules.VariantItem([new("Renk", "Lacivert"), new("Beden", "S")], 4, 0m), model.Variants);
        Assert.Contains(new PttAvmPriceInventoryRules.VariantItem([new("Renk", "Lacivert"), new("Beden", "M")], 2, 10m), model.Variants);
        Assert.Equal(new PttAvmPriceInventoryRules.Item("QU2410121", 120.00m, 20m, 3), items.Single(x => x.Barcode == "QU2410121"));
        // Each line is one variant (its own code) and answers under the product's PTT AVM barcode.
        var lines = draft.Value.Lines.ToDictionary(x => x.VariantId);
        Assert.Equal(("FK4530-S", "FK4530"), (lines[small.Id].Barcode, lines[small.Id].ExternalVariantId));
        Assert.Equal(("QU2410121", "QU2410121"), (lines[singleVariant.Id].Barcode, lines[singleVariant.Id].ExternalVariantId));
        Assert.False(lines.ContainsKey(staleVariant.Id));
        Assert.DoesNotContain("/7101", draft.Value.PayloadJson, StringComparison.Ordinal);
        // The one left out is named with its reason; its change waited without a word before (scan of 22 Dec 2026, 24-1).
        Assert.Equal((staleVariant.Id, PriceStockOfferIssueCodes.PttAvmProductCodeMissing), Assert.Single(draft.Value.InvalidOffers.Select(x => (x.VariantId, x.Code))));
    }

    // L94-T: a product link without a PTT AVM code, or with an empty one, names no product. Its variants wait, one issue per product
    // that says why, and they are never sent without a barcode or mixed with another such product; a product without variants still
    // goes by its own code, and the products that have a code are sent as before.
    [PostgreSqlTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task PttAvmPriceStock_AProductLinkWithoutACode_WaitsWithItsReason(string? code)
    {
        var tenant = NewTenant("pttavm-codeless");
        var pttAvm = NewConnection(tenant, "PTTAVM", writesEnabled: true);
        var (first, firstSmall) = NewVariant(tenant, "FK8000-S", "8690000000401", vatRate: 20m);
        var firstMedium = NewVariant(tenant, "FK8000-M", "8690000000402", first.Id).Variant;
        var (second, secondSmall) = NewVariant(tenant, "FK8100-S", "8690000000411", vatRate: 20m);
        var secondMedium = NewVariant(tenant, "FK8100-M", "8690000000412", second.Id).Variant;
        var (single, singleVariant) = NewVariant(tenant, "FK8200", "8690000000421", vatRate: 20m);
        var (named, namedVariant) = NewVariant(tenant, "FK8300", "8690000000431", vatRate: 20m);
        ProductVariant[] variants = [firstSmall, firstMedium, secondSmall, secondMedium, singleVariant, namedVariant];
        foreach (var variant in variants) variant.OptionSignature = $"Renk: Siyah | Beden: {(variant.Sku.EndsWith("-M", StringComparison.Ordinal) ? "M" : "S")}";
        (firstMedium.SortOrder, secondMedium.SortOrder) = (1, 1);
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(pttAvm);
            seed.Products.AddRange(first, second, single, named);
            seed.ProductVariants.AddRange(variants);
            foreach (var variant in variants)
            {
                seed.InventoryItems.Add(NewInventory(tenant, variant, 3m));
                seed.ChannelOffers.Add(NewOffer(tenant, pttAvm, variant));
                seed.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = pttAvm.Id, VariantId = variant.Id, ExternalId = variant.Sku });
            }
            foreach (var (product, externalId, externalCode) in new[] { (first, "1523600001", code), (second, "1523600002", code), (single, "1523600003", code), (named, "1523600004", "FK8300") })
                seed.MarketplaceProductLinks.Add(new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = pttAvm.Id, ProductId = product.Id, ExternalId = externalId, ExternalCode = externalCode });
            await seed.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        var draft = await new PriceInventoryComposer(db).BuildAsync(tenant.Id, pttAvm.Id, new() { Automatic = true }, CancellationToken.None);

        Assert.True(draft.Succeeded, draft.Error?.Message);
        Assert.Equal(["FK8200", "FK8300"], PttAvmPriceInventoryRules.Items(draft.Value!.PayloadJson)!.Select(x => x.Barcode).Order(StringComparer.Ordinal));
        Assert.Equal(new[] { singleVariant.Id, namedVariant.Id }.Order(), draft.Value.Lines.Select(x => x.VariantId).Order());
        Assert.Equal(new[] { firstSmall.Id, secondSmall.Id }.Order(), draft.Value.InvalidOffers.Select(x => x.VariantId).Order());
        Assert.All(draft.Value.InvalidOffers, x => Assert.Equal(PriceStockOfferIssueCodes.PttAvmProductCodeMissing, x.Code));
    }

    // A PTT AVM model variant that cannot be named (no colour or size), and a model whose variant stocks add up to more
    // than PTT AVM holds, are reported as offers that cannot be sent instead of being dropped without a word (audit C4).
    [PostgreSqlFact]
    public async Task PttAvmPriceStock_ReportsModelVariantsItCannotSend()
    {
        var tenant = NewTenant("pttavm-model-unsendable");
        var pttAvm = NewConnection(tenant, "PTTAVM", writesEnabled: true);
        var (named, small) = NewVariant(tenant, "FK7000-S", "8690000000301");
        var unnamed = NewVariant(tenant, "FK7000-X", "8690000000302", named.Id).Variant;
        small.OptionSignature = "Renk: Siyah | Beden: S";
        unnamed.OptionSignature = "Model: Klasik";
        var (large, first) = NewVariant(tenant, "FK7100-S", "8690000000311");
        var second = NewVariant(tenant, "FK7100-M", "8690000000312", large.Id).Variant;
        first.OptionSignature = "Renk: Mavi | Beden: S";
        second.OptionSignature = "Renk: Mavi | Beden: M";
        foreach (var variant in new[] { small, unnamed }) variant.ModelCode = "FK7000";
        foreach (var variant in new[] { first, second }) variant.ModelCode = "FK7100";
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(pttAvm);
            seed.Products.AddRange(named, large);
            seed.ProductVariants.AddRange(small, unnamed, first, second);
            seed.InventoryItems.AddRange(NewInventory(tenant, small, 4m), NewInventory(tenant, unnamed, 2m), NewInventory(tenant, first, 6000m), NewInventory(tenant, second, 5000m));
            seed.ChannelOffers.AddRange(NewOffer(tenant, pttAvm, small), NewOffer(tenant, pttAvm, unnamed), NewOffer(tenant, pttAvm, first), NewOffer(tenant, pttAvm, second));
            seed.MarketplaceVariantLinks.AddRange(
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = pttAvm.Id, VariantId = small.Id, ExternalId = "FK7000-S" },
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = pttAvm.Id, VariantId = unnamed.Id, ExternalId = "FK7000-X" },
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = pttAvm.Id, VariantId = first.Id, ExternalId = "FK7100-S" },
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = pttAvm.Id, VariantId = second.Id, ExternalId = "FK7100-M" });
            seed.MarketplaceProductLinks.AddRange(
                new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = pttAvm.Id, ProductId = named.Id, ExternalId = "1523599001", ExternalCode = "FK7000" },
                new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = pttAvm.Id, ProductId = large.Id, ExternalId = "1523599002", ExternalCode = "FK7100" });
            await seed.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        var automatic = await new PriceInventoryComposer(db).BuildAsync(tenant.Id, pttAvm.Id, new() { Automatic = true }, CancellationToken.None);

        Assert.True(automatic.Succeeded, automatic.Error?.Message);
        var item = Assert.Single(PttAvmPriceInventoryRules.Items(automatic.Value!.PayloadJson)!);
        Assert.Equal("FK7000", item.Barcode);
        Assert.Equal(new PttAvmPriceInventoryRules.VariantItem([new("Renk", "Siyah"), new("Beden", "S")], 4, 0m), Assert.Single(item.Variants!));
        Assert.Equal([small.Id], automatic.Value.Lines.Select(line => line.VariantId).ToArray());
        var invalid = automatic.Value.InvalidOffers.ToDictionary(x => x.VariantId);
        Assert.Equal(new[] { unnamed.Id, first.Id, second.Id }.Order(), invalid.Keys.Order());
        Assert.All(invalid.Values, x => Assert.Equal("CHANNEL_OFFER_INVALID", x.Code));
        Assert.Contains("renk", invalid[unnamed.Id].Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("9999", invalid[first.Id].Message, StringComparison.Ordinal);

        // A send from the panel is refused with the reason instead of reporting nothing to send.
        var panel = await new PriceInventoryComposer(db).BuildAsync(tenant.Id, pttAvm.Id, new() { ProductId = large.Id }, CancellationToken.None);
        Assert.False(panel.Succeeded);
        Assert.Equal("CHANNEL_OFFER_INVALID", panel.Error!.Code);
        Assert.Contains("9999", panel.Error.Message, StringComparison.Ordinal);
    }

    // An imported Trendyol variant has no listing rows; its price and stock go by the barcode Trendyol holds,
    // which differs from the panel's when the seller keyed it differently there.
    [PostgreSqlFact]
    public async Task ImportedTrendyolVariant_IsSentByTheMarketplaceBarcode()
    {
        var tenant = NewTenant("imported-trendyol-codes");
        var trendyol = NewConnection(tenant, "TRENDYOL", writesEnabled: true);
        var (product, variant) = NewVariant(tenant, "IMP-1", "8690000000110");
        var withoutCodes = NewVariant(tenant, "IMP-2", "8690000000127", product.Id).Variant;
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(trendyol);
            seed.Products.Add(product);
            seed.ProductVariants.AddRange(variant, withoutCodes);
            seed.InventoryItems.AddRange(NewInventory(tenant, variant, 3m), NewInventory(tenant, withoutCodes, 3m));
            seed.ChannelOffers.AddRange(NewOffer(tenant, trendyol, variant), NewOffer(tenant, trendyol, withoutCodes));
            seed.MarketplaceVariantLinks.AddRange(
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = trendyol.Id, VariantId = variant.Id, ExternalId = "777001", ExternalBarcode = "TY-BARKOD-1", ExternalSku = "TY-STOK-1" },
                // Linked before the codes were kept: nothing to address it by until the next import.
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = trendyol.Id, VariantId = withoutCodes.Id, ExternalId = "777002" });
            await seed.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        var draft = await new PriceInventoryComposer(db).BuildAsync(tenant.Id, trendyol.Id, new(), CancellationToken.None);

        Assert.True(draft.Succeeded, draft.Error?.Message);
        var line = Assert.Single(draft.Value!.Lines);
        Assert.Equal(variant.Id, line.VariantId);
        Assert.Equal("TY-BARKOD-1", line.Barcode);
    }

    // Shopify addresses a variant by its own id: an imported variant without a barcode is still sent, keyed by it.
    [PostgreSqlFact]
    public async Task ImportedShopifyVariant_IsSentByItsVariantId()
    {
        var tenant = NewTenant("imported-shopify-variant-id");
        var shopify = NewConnection(tenant, "SHOPIFY", writesEnabled: true);
        var (product, withoutBarcode) = NewVariant(tenant, "SHP-1", "8690000000165");
        var withBarcode = NewVariant(tenant, "SHP-2", "8690000000172", product.Id).Variant;
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(shopify);
            seed.Products.Add(product);
            seed.ProductVariants.AddRange(withoutBarcode, withBarcode);
            seed.InventoryItems.AddRange(NewInventory(tenant, withoutBarcode, 2m), NewInventory(tenant, withBarcode, 5m));
            seed.ChannelOffers.AddRange(NewOffer(tenant, shopify, withoutBarcode), NewOffer(tenant, shopify, withBarcode));
            seed.MarketplaceVariantLinks.AddRange(
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = shopify.Id, VariantId = withoutBarcode.Id, ExternalId = "44791234567890", ExternalSku = "SHP-1" },
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = shopify.Id, VariantId = withBarcode.Id, ExternalId = "44791234567891", ExternalBarcode = "SH-BARKOD-2", ExternalSku = "SHP-2" });
            await seed.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        var draft = await new PriceInventoryComposer(db).BuildAsync(tenant.Id, shopify.Id, new(), CancellationToken.None);

        Assert.True(draft.Succeeded, draft.Error?.Message);
        var lines = draft.Value!.Lines.ToDictionary(x => x.VariantId);
        Assert.Equal("44791234567890", lines[withoutBarcode.Id].Barcode);
        Assert.Equal("44791234567890", lines[withoutBarcode.Id].ExternalVariantId);
        Assert.Equal("SH-BARKOD-2", lines[withBarcode.Id].Barcode);
        Assert.Equal("44791234567891", lines[withBarcode.Id].ExternalVariantId);
        Assert.Contains("\"variantId\":\"44791234567890\"", draft.Value.PayloadJson, StringComparison.Ordinal);
    }

    // The product editor lists the Hepsiburada and Shopify codes of each variant.
    [PostgreSqlFact]
    public async Task ProductMarketplaceCodes_ListTheHepsiburadaAndShopifyCodesOfEachVariant()
    {
        var tenant = NewTenant("product-marketplace-codes");
        var hepsiburada = NewConnection(tenant, "HEPSIBURADA");
        var shopify = NewConnection(tenant, "SHOPIFY");
        var trendyol = NewConnection(tenant, "TRENDYOL");
        var (product, small) = NewVariant(tenant, "CODE-S", "8690000000189");
        var medium = NewVariant(tenant, "CODE-M", "8690000000196", product.Id).Variant;
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.AddRange(hepsiburada, shopify, trendyol);
            seed.Products.Add(product);
            seed.ProductVariants.AddRange(small, medium);
            seed.MarketplaceVariantLinks.AddRange(
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = hepsiburada.Id, VariantId = small.Id, ExternalId = "HBCV00001ABCD", ExternalSku = "CODE-S" },
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = shopify.Id, VariantId = small.Id, ExternalId = "44791234567892" },
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = trendyol.Id, VariantId = medium.Id, ExternalId = "999" });
            await seed.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        var service = CatalogServiceGraph.Create(db, new CursorCodec(new EphemeralDataProtectionProvider(), TimeProvider.System), new ConfigurationBuilder().Build(), fixture.TimeProvider, new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()));
        var result = await service.GetProductMarketplaceCodesAsync(tenant.Id, product.Id, CancellationToken.None);

        Assert.True(result.Succeeded, result.Error?.Message);
        Assert.Equal(new[] { "HEPSIBURADA", "SHOPIFY" }, result.Value!.Connections.Select(x => x.PlatformCode));
        var smallCodes = result.Value.Variants.Single(x => x.VariantId == small.Id).Codes;
        Assert.Equal("HBCV00001ABCD", smallCodes.Single(x => x.ConnectionId == hepsiburada.Id).ExternalId);
        Assert.Equal("44791234567892", smallCodes.Single(x => x.ConnectionId == shopify.Id).ExternalId);
        // A Trendyol link is not a Hepsiburada or Shopify code.
        Assert.Empty(result.Value.Variants.Single(x => x.VariantId == medium.Id).Codes);
    }

    // Codes typed in the product editor: a changed code starts without the marketplace's barcode and stock code (the
    // next import reads them), two variants may hand a code over in one save, a code another product's variant holds is
    // refused with that variant's stock code, and an empty code removes the link.
    // An uploaded tariff is stored once per file and period, its rows match panel variants by barcode, and it
    // is deleted with its rows.
    [PostgreSqlFact]
    public async Task CommissionTariff_UploadListRowsAndDelete()
    {
        var tenant = NewTenant("commission-tariff");
        var trendyol = NewConnection(tenant, "TRENDYOL");
        var shopify = NewConnection(tenant, "SHOPIFY");
        var (product, variant) = NewVariant(tenant, "RYP00101", "RYP00101");
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.AddRange(trendyol, shopify);
            seed.Products.Add(product);
            seed.ProductVariants.Add(variant);
            await seed.SaveChangesAsync();
        }
        string[] headers = ["ÜRÜN İSMİ", "BARKOD", "SATICI STOK KODU", "1.Fiyat Alt Limit", "2.Fiyat Üst Limiti", "2.Fiyat Alt Limit", "3.Fiyat Üst Limiti", "3.Fiyat Alt Limit", "4.Fiyat Üst Limiti", "Tarih aralığı (7 Gün)", "1.KOMİSYON", "2.KOMİSYON", "3.KOMİSYON", "4.KOMİSYON", "KOMİSYONA ESAS FİYAT", "GÜNCEL KOMİSYON", "GÜNCEL TSF"];
        var file = CommissionTariffTests.Xlsx(headers,
        [
            ["Bluz", "RYP00101", "RYP00101", "470.64", "470.63", "435.98", "435.97", "388.64", "388.63", "22 Ekim 08.00-29 Ekim 07.59", "21.5", "20.6", "19.4", "17.5", "519.75", "21.5", "525.0"],
            ["Etek", "NOTINPANEL", "NOTINPANEL", "300", "299.99", "250", "249.99", "200", "199.99", "22 Ekim 08.00-29 Ekim 07.59", "20", "19", "18", "17", "260", "19", "270"]
        ]);
        var clock = new FixedClock(new DateTimeOffset(2026, 10, 23, 9, 0, 0, TimeSpan.Zero));

        Guid tariffId;
        await using (var db = fixture.CreateContext())
        {
            var service = new CommissionTariffService(db, clock);
            var uploaded = await service.UploadAsync(tenant.Id, null, trendyol.Id, "tarife.xlsx", new MemoryStream(file), "test", CancellationToken.None);
            Assert.True(uploaded.Succeeded, uploaded.Error?.Message);
            var tariff = Assert.Single(uploaded.Value!.Tariffs);
            Assert.Equal(2, uploaded.Value.ImportedRows);
            Assert.False(uploaded.Value.AlreadyUploaded);
            Assert.Equal(1, tariff.MatchedRowCount);
            Assert.True(tariff.IsCurrent);
            tariffId = tariff.Id;

            var refused = await service.UploadAsync(tenant.Id, null, shopify.Id, "tarife.xlsx", new MemoryStream(file), "test", CancellationToken.None);
            Assert.Equal("COMMISSION_TARIFF_PLATFORM_UNSUPPORTED", refused.Error?.Code);
        }
        await using (var db = fixture.CreateContext())
        {
            var service = new CommissionTariffService(db, clock);
            var again = await service.UploadAsync(tenant.Id, null, trendyol.Id, "kopya.xlsx", new MemoryStream(file), "test", CancellationToken.None);
            Assert.True(again.Value!.AlreadyUploaded);
            Assert.Equal(tariffId, Assert.Single(again.Value.Tariffs).Id);

            var rows = await service.RowsAsync(tenant.Id, trendyol.Id, tariffId, "ryp", 0, 50, new CommissionTariffRowFilter(null, null), CancellationToken.None);
            var row = Assert.Single(rows.Value!.Items);
            Assert.Equal(1, row.CurrentTier);
            Assert.Equal(21.5m, row.CurrentBandRate);
            Assert.Equal(470.63m, row.NextLowerBand?.Max);
            Assert.True(row.MatchesPanel);
            Assert.Equal(4, row.Bands.Count);
        }
        await using (var db = fixture.CreateContext())
        {
            var deleted = await new CommissionTariffService(db, clock).DeleteAsync(tenant.Id, null, trendyol.Id, tariffId, "test", CancellationToken.None);
            Assert.True(deleted.Succeeded);
            Assert.False(await db.CommissionTariffRows.AnyAsync(x => x.TariffId == tariffId));
        }
    }

    // The tariff list is filtered by the file's name, barcode, model code, stock range, category and brand; the same file
    // uploaded again fills the category, brand and stock of rows stored before they were read.
    [PostgreSqlFact]
    public async Task CommissionTariff_FiltersByTheFilesFactsAndFillsThemOnReupload()
    {
        var tenant = NewTenant("commission-filter");
        var trendyol = NewConnection(tenant, "TRENDYOL");
        var (product, variant) = NewVariant(tenant, "RYP00101", "RYP00101", vatRate: 10m); // the profit takes the model's rate; the offer holds another
        variant.CostPrice = 300m;
        var billedAt = new DateTimeOffset(2026, 10, 20, 9, 0, 0, TimeSpan.Zero);
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(trendyol);
            seed.Products.Add(product);
            seed.ProductVariants.Add(variant);
            // Its offer's VAT rate and a cargo invoice of the store billing a parcel at 98,34 (the store's cargo tariff).
            seed.ChannelOffers.Add(new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = trendyol.Id, VariantId = variant.Id, ListPrice = 500m, SalePrice = 465.92m, Currency = "TRY", VatRate = 0m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE" });
            seed.MarketplaceFinanceTransactions.Add(new MarketplaceFinanceTransaction { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = trendyol.Id, PlatformCode = "TRENDYOL", Source = "OTHER_FINANCIALS", ExternalId = "KRG-1", RequestedType = "DeductionInvoices", Category = MarketplaceFinanceCategories.Cargo, TransactionDate = billedAt, RawJson = "{}", FirstSeenAt = billedAt, UpdatedAt = billedAt });
            seed.MarketplaceCargoInvoiceItems.Add(new MarketplaceCargoInvoiceItem { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = trendyol.Id, InvoiceSerialNumber = "KRG-1", LineNo = 1, ShipmentPackageType = "Gönderi Kargo Bedeli", OrderNumber = "o-1", Amount = 98.34m, RawJson = "{}", FetchedAt = billedAt });
            await seed.SaveChangesAsync();
        }
        string[] headers = ["ÜRÜN İSMİ", "BARKOD", "MODEL KODU", "KATEGORİ", "MARKA", "STOK", "1.Fiyat Alt Limit", "Tarih aralığı (7 Gün)", "1.KOMİSYON", "KOMİSYONA ESAS FİYAT"];
        var file = CommissionTariffTests.Xlsx(headers,
        [
            ["Anne Penye Bluz", "RYP00101", "RYP001", "Bluz", "Ravencia", "11.0", "470.64", "22 Ekim 08.00-29 Ekim 07.59", "21.5", "519.75"],
            ["Viskon Bluz", "MZ005S10", "MZ005S", "Bluz", "Ravencia", "0.0", "470.64", "22 Ekim 08.00-29 Ekim 07.59", "21.5", "791.01"],
            ["Uzun Etek", "ETK001", "ETK", "Etek", "Başka", "40.0", "300", "22 Ekim 08.00-29 Ekim 07.59", "20", "320"]
        ]);
        var clock = new FixedClock(new DateTimeOffset(2026, 10, 23, 9, 0, 0, TimeSpan.Zero));
        Guid tariffId;
        await using (var db = fixture.CreateContext())
        {
            tariffId = Assert.Single((await new CommissionTariffService(db, clock).UploadAsync(tenant.Id, null, trendyol.Id, "tarife.xlsx", new MemoryStream(file), "test", CancellationToken.None)).Value!.Tariffs).Id;
            // As a tariff stored before the facts were read.
            await db.CommissionTariffRows.Where(x => x.TariffId == tariffId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Category, (string?)null).SetProperty(x => x.Brand, (string?)null).SetProperty(x => x.Stock, (decimal?)null));
        }
        await using (var db = fixture.CreateContext())
        {
            var service = new CommissionTariffService(db, clock);
            Assert.True((await service.UploadAsync(tenant.Id, null, trendyol.Id, "tarife.xlsx", new MemoryStream(file), "test", CancellationToken.None)).Value!.AlreadyUploaded);
            var facets = (await service.FacetsAsync(tenant.Id, trendyol.Id, tariffId, CancellationToken.None)).Value!;
            Assert.Equal(["Bluz", "Etek"], facets.Categories);
            Assert.Equal(["Başka", "Ravencia"], facets.Brands);

            async Task<string[]> Barcodes(CommissionTariffRowFilter filter) =>
                (await service.RowsAsync(tenant.Id, trendyol.Id, tariffId, null, 0, 50, filter, CancellationToken.None)).Value!.Items.Select(x => x.Barcode).Order().ToArray();
            Assert.Equal(["MZ005S10", "RYP00101"], await Barcodes(new(null, null, Category: "Bluz")));
            Assert.Equal(["ETK001"], await Barcodes(new(null, null, Brand: "Başka")));
            Assert.Equal(["RYP00101"], await Barcodes(new(null, null, Name: "penye")));
            Assert.Equal(["MZ005S10"], await Barcodes(new(null, null, ModelCode: "mz005")));
            Assert.Equal(["RYP00101"], await Barcodes(new(null, null, Barcode: "ryp001")));
            // The 7-day view's exact barcodes: only those rows, not ones that merely contain them.
            Assert.Equal(["ETK001", "RYP00101"], await Barcodes(new(null, null, Barcodes: ["RYP00101", "ETK001", "YOK"])));
            Assert.Empty(await Barcodes(new(null, null, Barcodes: ["RYP001"])));
            Assert.Equal(["ETK001", "RYP00101"], await Barcodes(new(null, null, MinStock: 1)));
            Assert.Equal(["MZ005S10", "RYP00101"], await Barcodes(new(null, null, MaxStock: 11)));
            // Fiyat Aralığı: RYP00101 in band 1 is 519,75 at %21,5 (111,75) over a 300 cost, 98,34 cargo, 13,19 fee, 4,73
            // withholding tax and −17,24 net VAT, leaving 8,98 (%2,99 of the cost); the rows without a cost never meet a profit range.
            Assert.Equal(["RYP00101"], await Barcodes(new(null, null, ProfitTier: 1, MinProfit: 5)));
            Assert.Empty(await Barcodes(new(null, null, ProfitTier: 1, MinProfit: 10)));
            Assert.Equal(["RYP00101"], await Barcodes(new(null, null, ProfitTier: 1, MinShare: 2.5m, MaxShare: 3)));
            Assert.Empty(await Barcodes(new(null, null, ProfitTier: 1, MaxShare: 2.5m)));
            // Models in the order a header asks for; the same order reversed, and by price.
            async Task<string[]> Models(string sort, bool descending) =>
                (await service.RowsAsync(tenant.Id, trendyol.Id, tariffId, null, 0, 50, new(null, null, Sort: sort, Descending: descending), CancellationToken.None)).Value!.Items.Select(x => x.ModelCode!).ToArray();
            Assert.Equal(["RYP001", "ETK", "MZ005S"], await Models("name", false));
            Assert.Equal(["MZ005S", "ETK", "RYP001"], await Models("name", true));
            Assert.Equal(["MZ005S", "RYP001", "ETK"], await Models("price", true));
            Assert.Equal(11m, (await service.RowsAsync(tenant.Id, trendyol.Id, tariffId, "RYP00101", 0, 50, new(null, null), CancellationToken.None)).Value!.Items.Single().Stock);

            // The panel's own stock of the variant comes before the file's, in the list and in the stock range.
            db.InventoryItems.Add(new InventoryItem { Id = Guid.CreateVersion7(), TenantId = tenant.Id, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 25m, Available = 25m });
            await db.SaveChangesAsync();
            Assert.Equal(25m, (await service.RowsAsync(tenant.Id, trendyol.Id, tariffId, "RYP00101", 0, 50, new(null, null), CancellationToken.None)).Value!.Items.Single().Stock);
            Assert.Equal(["RYP00101"], await Barcodes(new(null, null, MinStock: 20, MaxStock: 30)));
        }
    }

    // Trendyol's two-period file is a tariff for each period (its own rates, the sale's commission from the period it
    // falls in), the seller's picks are saved per period and replaced as a whole, the Excel is the uploaded Trendyol
    // workbook with both periods' saved picks' prices in YENİ TSF and their period in Tarife Seçimi (written again from the
    // rows when the file is not kept, kept again when the same file is uploaded), and the picks go with the tariff.
    [PostgreSqlFact]
    public async Task CommissionTariff_PicksAreSavedAndTheExcelIsTrendyolsFileWithThem()
    {
        var tenant = NewTenant("commission-picks");
        var trendyol = NewConnection(tenant, "TRENDYOL");
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(trendyol);
            await seed.SaveChangesAsync();
        }
        var file = TrendyolTariffWorkbookTests.Workbook(("Bluz M", "RYP00101", TrendyolTariffWorkbookTests.Period3, null), ("Bluz XL", "RYP00103", TrendyolTariffWorkbookTests.Period3, "999"),
            ("Etek", "ETK001", TrendyolTariffWorkbookTests.Period3, null));
        var clock = new FixedClock(TrendyolTariffWorkbookTests.Now);
        Guid tariffId, tariff4Id;
        Dictionary<string, Guid> rowIds, rowIds4;
        await using (var db = fixture.CreateContext())
        {
            var uploaded = await new CommissionTariffService(db, clock).UploadAsync(tenant.Id, null, trendyol.Id, "930112.xlsx", new MemoryStream(file), "test", CancellationToken.None);
            Assert.True(uploaded.Succeeded, uploaded.Error?.Message);
            Assert.Equal(6, uploaded.Value!.ImportedRows);
            Assert.Equal(2, uploaded.Value.Tariffs.Count);
            tariffId = uploaded.Value.Tariffs[0].Id;
            tariff4Id = uploaded.Value.Tariffs[1].Id;
            // The 3-day period is the current one on 30 Oct; both are one file's periods.
            Assert.Equal(("3 Gün", true, (Guid?)tariffId), (uploaded.Value.Tariffs[0].PeriodLabel, uploaded.Value.Tariffs[0].IsCurrent, uploaded.Value.Tariffs[0].GroupId));
            Assert.Equal(("4 Gün", false, (Guid?)tariffId), (uploaded.Value.Tariffs[1].PeriodLabel, uploaded.Value.Tariffs[1].IsCurrent, uploaded.Value.Tariffs[1].GroupId));
            var listed = (await new CommissionTariffService(db, clock).ListAsync(tenant.Id, trendyol.Id, CancellationToken.None)).Value!;
            Assert.Equal(2, listed.Count);
            Assert.All(listed, x => Assert.Equal(tariffId, x.GroupId));
            rowIds = await db.CommissionTariffRows.Where(x => x.TariffId == tariffId).ToDictionaryAsync(x => x.Barcode, x => x.Id);
            rowIds4 = await db.CommissionTariffRows.Where(x => x.TariffId == tariff4Id).ToDictionaryAsync(x => x.Barcode, x => x.Id);
            Assert.True(await db.CommissionTariffSourceFiles.AnyAsync(x => x.TariffId == tariffId));

            // Each period's rows show its own rates.
            var service = new CommissionTariffService(db, clock);
            var row4 = (await service.RowsAsync(tenant.Id, trendyol.Id, tariff4Id, "RYP00101", 0, 50, new CommissionTariffRowFilter(null, null), CancellationToken.None)).Value!.Items.Single();
            Assert.Equal([21.5m, 15.8m, 14.4m, 12.8m], row4.Bands.Select(x => x.Rate));
            var row3 = (await service.RowsAsync(tenant.Id, trendyol.Id, tariffId, "RYP00101", 0, 50, new CommissionTariffRowFilter(null, null), CancellationToken.None)).Value!.Items.Single();
            Assert.Equal([21.5m, 20.6m, 19.6m, 18.3m], row3.Bands.Select(x => x.Rate));

        }

        await using (var db = fixture.CreateContext())
        {
            var service = new CommissionTariffService(db, clock);
            var empty = (await service.SelectionAsync(tenant.Id, trendyol.Id, tariffId, CancellationToken.None)).Value!;
            Assert.Null(empty.Bulk);
            Assert.Empty(empty.Choices);
            Assert.Null(empty.UpdatedAt);

            // First a band for one row, then the whole state again: band 4 for every row, a price of the seller's own for
            // RYP00101 and RYP00103 left out; a row of no tariff is dropped.
            Assert.True((await service.SaveSelectionAsync(tenant.Id, null, trendyol.Id, tariffId, new("", null, [new(rowIds["ETK001"], 2, null)]), CancellationToken.None)).Succeeded);
            var saved = await service.SaveSelectionAsync(tenant.Id, null, trendyol.Id, tariffId, new("tier", 4,
                [new(rowIds["RYP00101"], null, 401.004m), new(rowIds["RYP00103"], null, null), new(Guid.NewGuid(), 1, null)]), CancellationToken.None);
            Assert.True(saved.Succeeded, saved.Error?.Message);
            Assert.Equal(("tier", 4), (saved.Value!.Bulk, saved.Value.Tier));
            Assert.Equal(2, saved.Value.Choices.Count);
            Assert.Equal(401m, saved.Value.Choices.Single(x => x.RowId == rowIds["RYP00101"]).Price);
            Assert.Equal(TrendyolTariffWorkbookTests.Now, saved.Value.UpdatedAt);
            Assert.Equal("COMMISSION_TARIFF_EXPORT_INVALID", (await service.SaveSelectionAsync(tenant.Id, null, trendyol.Id, tariffId, new("tier", 9, []), CancellationToken.None)).Error?.Code);
            Assert.Equal("RESOURCE_NOT_FOUND", (await service.SaveSelectionAsync(tenant.Id, null, Guid.NewGuid(), tariffId, new(null, null, []), CancellationToken.None)).Error?.Code);
        }

        await using (var db = fixture.CreateContext())
        {
            var service = new CommissionTariffService(db, clock);
            var loaded = (await service.SelectionAsync(tenant.Id, trendyol.Id, tariffId, CancellationToken.None)).Value!;
            Assert.Equal(("tier", 4, 2), (loaded.Bulk, loaded.Tier, loaded.Choices.Count));
            Assert.DoesNotContain(loaded.Choices, x => x.RowId == rowIds["ETK001"]);

            // No picks in the request: the saved ones are written into the uploaded workbook.
            var export = (await service.ExportAsync(tenant.Id, trendyol.Id, tariffId, new(null, null, null), CancellationToken.None)).Value!;
            Assert.True(export.FromSourceFile);
            Assert.Equal(2, export.Rows);
            var table = Infrastructure.Imports.ImportFileReader.ReadXlsxTable(new MemoryStream(export.Content), 10_000_000);
            var price = table.Headers.ToList().IndexOf("YENİ TSF (FİYAT GÜNCELLE)");
            var choice = table.Headers.ToList().IndexOf("Tarife Seçimi");
            (string, string) Picked(string barcode) { var cells = table.Rows.Single(x => x.Cells[1] == barcode).Cells; return (cells.ElementAtOrDefault(price) ?? "", cells.ElementAtOrDefault(choice) ?? ""); }
            Assert.Equal(("401.00", "3 Günlük Fiyat"), Picked("RYP00101"));
            Assert.Equal(("", ""), Picked("RYP00103"));
            Assert.Equal(("400.10", "3 Günlük Fiyat"), Picked("ETK001"));

            // A tariff stored before files were kept: the workbook is written again from its rows, and the same file
            // uploaded again is kept.
            await db.CommissionTariffSourceFiles.Where(x => x.TariffId == tariffId || x.TariffId == tariff4Id).ExecuteDeleteAsync();
            var rebuilt = (await service.ExportAsync(tenant.Id, trendyol.Id, tariffId, new(null, null, null), CancellationToken.None)).Value!;
            Assert.False(rebuilt.FromSourceFile);
            Assert.Equal(2, rebuilt.Rows);
            Assert.Contains("KomisyonTarifeleriÜrünleri", TrendyolTariffWorkbookTests.Part(rebuilt.Content, "xl/workbook.xml"), StringComparison.Ordinal);
            Assert.True((await service.UploadAsync(tenant.Id, null, trendyol.Id, "930112.xlsx", new MemoryStream(file), "test", CancellationToken.None)).Value!.AlreadyUploaded);
            Assert.True(await db.CommissionTariffSourceFiles.AnyAsync(x => x.TariffId == tariffId));
            Assert.True(await db.CommissionTariffSourceFiles.AnyAsync(x => x.TariffId == tariff4Id));

            // The 4-day period's own picks, saved apart: RYP00101 at the same 401 (both periods: "7 Günlük Fiyat"), RYP00103
            // in its 3. band (4 days only) and ETK001 in its 2. band at 464,62 where the 3-day pick is 400,10 (a conflict).
            Assert.True((await service.SaveSelectionAsync(tenant.Id, null, trendyol.Id, tariff4Id, new(null, null,
                [new(rowIds4["RYP00101"], null, 401m), new(rowIds4["RYP00103"], 3, null), new(rowIds4["ETK001"], 2, null)]), CancellationToken.None)).Succeeded);
            Assert.Equal(2, (await service.SelectionAsync(tenant.Id, trendyol.Id, tariffId, CancellationToken.None)).Value!.Choices.Count);
            Assert.Equal(3, (await service.SelectionAsync(tenant.Id, trendyol.Id, tariff4Id, CancellationToken.None)).Value!.Choices.Count);
            static (string, string) PickedIn(CommissionTariffExportFile file, string barcode)
            {
                var read = Infrastructure.Imports.ImportFileReader.ReadXlsxTable(new MemoryStream(file.Content), 10_000_000);
                var cells = read.Rows.Single(x => x.Cells[1] == barcode).Cells;
                return (cells.ElementAtOrDefault(read.Headers.ToList().IndexOf("YENİ TSF (FİYAT GÜNCELLE)")) ?? "", cells.ElementAtOrDefault(read.Headers.ToList().IndexOf("Tarife Seçimi")) ?? "");
            }
            var from3 = (await service.ExportAsync(tenant.Id, trendyol.Id, tariffId, new(null, null, null), CancellationToken.None)).Value!;
            Assert.Equal((3, 1, true), (from3.Rows, from3.Conflicts, from3.FromSourceFile));
            Assert.Equal(("401.00", "7 Günlük Fiyat"), PickedIn(from3, "RYP00101"));
            Assert.Equal(("432.26", "4 Günlük Fiyat"), PickedIn(from3, "RYP00103"));
            Assert.Equal(("400.10", "3 Günlük Fiyat"), PickedIn(from3, "ETK001"));
            var from4 = (await service.ExportAsync(tenant.Id, trendyol.Id, tariff4Id, new(null, null, null), CancellationToken.None)).Value!;
            Assert.Equal((3, 1), (from4.Rows, from4.Conflicts));
            Assert.Equal(("464.62", "4 Günlük Fiyat"), PickedIn(from4, "ETK001"));
            Assert.Equal(("401.00", "7 Günlük Fiyat"), PickedIn(from4, "RYP00101"));
            Assert.Equal(from3.FileName, from4.FileName);

            // Taking every pick back leaves nothing to write.
            await service.SaveSelectionAsync(tenant.Id, null, trendyol.Id, tariff4Id, new(null, null, []), CancellationToken.None);
            await service.SaveSelectionAsync(tenant.Id, null, trendyol.Id, tariffId, new(null, null, []), CancellationToken.None);
            Assert.Equal(0, (await service.ExportAsync(tenant.Id, trendyol.Id, tariffId, new(null, null, null), CancellationToken.None)).Value!.Rows);
            await service.SaveSelectionAsync(tenant.Id, null, trendyol.Id, tariffId, new("amount", null, [new(rowIds["ETK001"], 1, null)]), CancellationToken.None);
        }

        await using (var db = fixture.CreateContext())
        {
            Assert.True((await new CommissionTariffService(db, clock).DeleteAsync(tenant.Id, null, trendyol.Id, tariffId, "test", CancellationToken.None)).Succeeded);
            // The file's other period goes with it.
            Assert.False(await db.CommissionTariffs.AnyAsync(x => x.Id == tariff4Id));
            Assert.False(await db.CommissionTariffPicks.AnyAsync(x => x.TariffId == tariffId));
            Assert.False(await db.CommissionTariffSelections.AnyAsync(x => x.TariffId == tariffId));
            Assert.False(await db.CommissionTariffSourceFiles.AnyAsync(x => x.TariffId == tariffId));
        }
    }

    // Validity days picked by the seller: an upload with days stores the two-period file with them as its outer bounds
    // (the boundary between the periods and the file's own period texts kept), the same file again is the same tariff,
    // the days can be changed later for the whole file or one period (never over the other), each change is audited,
    // and the Excel of the picks still names the file's own period length.
    [PostgreSqlFact]
    public async Task CommissionTariff_ValidityDaysPickedOnUploadAndChangedLater()
    {
        var tenant = NewTenant("commission-validity");
        var trendyol = NewConnection(tenant, "TRENDYOL");
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(trendyol);
            await seed.SaveChangesAsync();
        }
        var file = TrendyolTariffWorkbookTests.Workbook(("Bluz M", "RYP00101", TrendyolTariffWorkbookTests.Period3, null), ("Etek", "ETK001", TrendyolTariffWorkbookTests.Period3, null));
        var clock = new FixedClock(TrendyolTariffWorkbookTests.Now);
        var istanbul = TimeSpan.FromHours(3);
        var boundary = new DateTimeOffset(2026, 11, 1, 8, 0, 0, istanbul).ToUniversalTime();
        Guid tariffId, tariff4Id;
        await using (var db = fixture.CreateContext())
        {
            var service = new CommissionTariffService(db, clock);
            // Days that leave the boundary between the periods outside are refused, nothing stored.
            var refused = await service.UploadAsync(tenant.Id, null, trendyol.Id, "930112.xlsx", new MemoryStream(file), new CommissionTariffValidDays(new(2026, 11, 2), new(2026, 11, 6)), "test", CancellationToken.None);
            Assert.Equal("COMMISSION_TARIFF_PERIOD_INVALID", refused.Error?.Code);
            Assert.False(await db.CommissionTariffs.AnyAsync(x => x.TenantId == tenant.Id));

            var uploaded = await service.UploadAsync(tenant.Id, null, trendyol.Id, "930112.xlsx", new MemoryStream(file), new CommissionTariffValidDays(new(2026, 10, 28), new(2026, 11, 6)), "test", CancellationToken.None);
            Assert.True(uploaded.Succeeded, uploaded.Error?.Message);
            Assert.Equal(2, uploaded.Value!.Tariffs.Count);
            (tariffId, tariff4Id) = (uploaded.Value.Tariffs[0].Id, uploaded.Value.Tariffs[1].Id);
            // The picked days with the file's clock: 28 Ekim 08:00 to 6 Kasım 07:59 Istanbul.
            Assert.Equal((new DateTimeOffset(2026, 10, 28, 5, 0, 0, TimeSpan.Zero), boundary), (uploaded.Value.Tariffs[0].PeriodStart, uploaded.Value.Tariffs[0].PeriodEnd));
            Assert.Equal((boundary, new DateTimeOffset(2026, 11, 6, 5, 0, 0, TimeSpan.Zero)), (uploaded.Value.Tariffs[1].PeriodStart, uploaded.Value.Tariffs[1].PeriodEnd));
            // The file's own period beside the picked one.
            Assert.Equal((new DateTimeOffset(2026, 10, 29, 5, 0, 0, TimeSpan.Zero), boundary), (uploaded.Value.Tariffs[0].FilePeriodStart, uploaded.Value.Tariffs[0].FilePeriodEnd));
            Assert.Equal(TrendyolTariffWorkbookTests.Period3, uploaded.Value.Tariffs[0].PeriodText);

        }
        await using (var db = fixture.CreateContext())
        {
            var service = new CommissionTariffService(db, clock);
            // The same file again (without days) is the stored tariff, not a second one.
            var again = await service.UploadAsync(tenant.Id, null, trendyol.Id, "930112.xlsx", new MemoryStream(file), "test", CancellationToken.None);
            Assert.True(again.Value!.AlreadyUploaded);
            Assert.Equal([tariffId, tariff4Id], again.Value.Tariffs.Select(x => x.Id));
            Assert.Equal(2, await db.CommissionTariffs.CountAsync(x => x.TenantId == tenant.Id));

            // The whole file to 29 Ekim – 4 Kasım.
            var whole = await service.UpdatePeriodAsync(tenant.Id, null, trendyol.Id, tariff4Id, new(new(2026, 10, 29), new(2026, 11, 4)), true, "test", CancellationToken.None);
            Assert.True(whole.Succeeded, whole.Error?.Message);
            Assert.Equal(new DateTimeOffset(2026, 10, 29, 5, 0, 0, TimeSpan.Zero), whole.Value![0].PeriodStart);
            Assert.Equal(boundary, whole.Value[0].PeriodEnd);
            Assert.Equal(new DateTimeOffset(2026, 11, 4, 5, 0, 0, TimeSpan.Zero), whole.Value[1].PeriodEnd);

            // One period alone, with its file's clock: up to 31 Ekim 07:59 is fine, up to 2 Kasım runs over the 4-day period.
            Assert.True((await service.UpdatePeriodAsync(tenant.Id, null, trendyol.Id, tariffId, new(new(2026, 10, 27), new(2026, 10, 31)), false, "test", CancellationToken.None)).Succeeded);
            Assert.Equal("COMMISSION_TARIFF_PERIOD_INVALID", (await service.UpdatePeriodAsync(tenant.Id, null, trendyol.Id, tariffId, new(new(2026, 10, 27), new(2026, 11, 2)), false, "test", CancellationToken.None)).Error?.Code);
            Assert.Equal("COMMISSION_TARIFF_PERIOD_INVALID", (await service.UpdatePeriodAsync(tenant.Id, null, trendyol.Id, tariffId, new(new(2026, 10, 31), new(2026, 10, 27)), false, "test", CancellationToken.None)).Error?.Code);
            Assert.Equal("RESOURCE_NOT_FOUND", (await service.UpdatePeriodAsync(tenant.Id, null, trendyol.Id, Guid.NewGuid(), new(new(2026, 10, 27), new(2026, 10, 31)), false, "test", CancellationToken.None)).Error?.Code);
            Assert.Equal(new DateTimeOffset(2026, 10, 31, 8, 0, 0, istanbul).ToUniversalTime(), (await db.CommissionTariffs.AsNoTracking().SingleAsync(x => x.Id == tariffId)).PeriodEnd);
            Assert.Equal(2, await db.AuditLogs.CountAsync(x => x.TenantId == tenant.Id && x.Action == "COMMISSION_TARIFF_PERIOD_CHANGED"));

            // The Excel still writes the file's own 3-day choice although the period now covers 4 days.
            var rowId = await db.CommissionTariffRows.Where(x => x.TariffId == tariffId && x.Barcode == "ETK001").Select(x => x.Id).SingleAsync();
            Assert.True((await service.SaveSelectionAsync(tenant.Id, null, trendyol.Id, tariffId, new(null, null, [new(rowId, 4, null)]), CancellationToken.None)).Succeeded);
            var export = (await service.ExportAsync(tenant.Id, trendyol.Id, tariffId, new(null, null, null), CancellationToken.None)).Value!;
            var table = Infrastructure.Imports.ImportFileReader.ReadXlsxTable(new MemoryStream(export.Content), 10_000_000);
            var cells = table.Rows.Single(x => x.Cells[1] == "ETK001" && x.Cells.Contains(TrendyolTariffWorkbookTests.Period3)).Cells;
            Assert.Equal("3 Günlük Fiyat", cells.ElementAtOrDefault(table.Headers.ToList().IndexOf("Tarife Seçimi")));
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [PostgreSqlFact]
    public async Task ProductMarketplaceCodes_SaveTypedCodes()
    {
        var tenant = NewTenant("product-marketplace-codes-save");
        var hepsiburada = NewConnection(tenant, "HEPSIBURADA");
        var shopify = NewConnection(tenant, "SHOPIFY");
        var (product, small) = NewVariant(tenant, "SAVE-S", "8690000000302");
        var medium = NewVariant(tenant, "SAVE-M", "8690000000319", product.Id).Variant;
        var (otherProduct, other) = NewVariant(tenant, "OTHER-S", "8690000000326");
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.AddRange(hepsiburada, shopify);
            seed.Products.AddRange(product, otherProduct);
            seed.ProductVariants.AddRange(small, medium, other);
            seed.MarketplaceVariantLinks.AddRange(
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = hepsiburada.Id, VariantId = small.Id, ExternalId = "HBCV00001ABCD", ExternalSku = "SAVE-S", ExternalBarcode = "8690000000302" },
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = hepsiburada.Id, VariantId = other.Id, ExternalId = "HBCV0000OTHER", ExternalSku = "OTHER-S" });
            // What Hepsiburada was last known to show for each linked listing.
            seed.MarketplaceKnownListingValues.AddRange(
                new MarketplaceKnownListingValue { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = hepsiburada.Id, VariantId = small.Id, Title = "Eski ilan", TitleSource = "IMPORT", TitleReadAt = fixture.Now },
                new MarketplaceKnownListingValue { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = hepsiburada.Id, VariantId = other.Id, Title = "Öteki ilan", TitleSource = "IMPORT", TitleReadAt = fixture.Now });
            await seed.SaveChangesAsync();
        }
        CatalogService Service(AppDbContext context) => CatalogServiceGraph.Create(context, new CursorCodec(new EphemeralDataProtectionProvider(), TimeProvider.System), new ConfigurationBuilder().Build(), fixture.TimeProvider, new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()));

        await using (var db = fixture.CreateContext())
        {
            var saved = await Service(db).UpdateProductMarketplaceCodesAsync(tenant.Id, product.Id, new([
                new(small.Id, hepsiburada.Id, " HBCV00001NEW1 "),
                new(medium.Id, hepsiburada.Id, "HBCV00001ABCD"),
                new(small.Id, shopify.Id, "gid://shopify/ProductVariant/44791234567899"),
                new(medium.Id, shopify.Id, "")]), CancellationToken.None);

            Assert.True(saved.Succeeded, saved.Error?.Message);
            var codes = saved.Value!.Variants.ToDictionary(x => x.VariantId, x => x.Codes.ToDictionary(code => code.ConnectionId));
            Assert.Equal("HBCV00001NEW1", codes[small.Id][hepsiburada.Id].ExternalId);
            Assert.Null(codes[small.Id][hepsiburada.Id].ExternalSku);
            Assert.Equal("HBCV00001ABCD", codes[medium.Id][hepsiburada.Id].ExternalId);
            Assert.Equal("44791234567899", codes[small.Id][shopify.Id].ExternalId);
            Assert.False(codes[medium.Id].ContainsKey(shopify.Id));
            // Small now names another listing: the old listing's known values went; the untouched variant keeps its own.
            Assert.Equal([other.Id], await db.MarketplaceKnownListingValues.Where(x => x.TenantId == tenant.Id).Select(x => x.VariantId).ToListAsync());
        }

        await using (var db = fixture.CreateContext())
        {
            var refused = await Service(db).UpdateProductMarketplaceCodesAsync(tenant.Id, product.Id, new([new(medium.Id, hepsiburada.Id, "HBCV0000OTHER")]), CancellationToken.None);

            Assert.Equal("MARKETPLACE_CODE_IN_USE", refused.Error?.Code);
            Assert.Contains("OTHER-S", refused.Error!.Message, StringComparison.Ordinal);
            Assert.True(refused.Error.FieldErrors!.ContainsKey(ProductMarketplaceCodesService.MarketplaceCodeField(medium.Id, hepsiburada.Id)));
        }

        await using (var db = fixture.CreateContext())
        {
            var cleared = await Service(db).UpdateProductMarketplaceCodesAsync(tenant.Id, product.Id, new([new(small.Id, hepsiburada.Id, "  ")]), CancellationToken.None);

            Assert.True(cleared.Succeeded, cleared.Error?.Message);
            Assert.DoesNotContain(cleared.Value!.Variants.Single(x => x.VariantId == small.Id).Codes, code => code.ConnectionId == hepsiburada.Id);
            Assert.Equal("HBCV00001ABCD", cleared.Value.Variants.Single(x => x.VariantId == medium.Id).Codes.Single(code => code.ConnectionId == hepsiburada.Id).ExternalId);
        }
    }

    // K-3: a variant's marketplace code typed anew (a changed Shopify variant id, a first code where none was) makes
    // its offer on that connection unsent; the offer of a code left as it was keeps its marks.
    [PostgreSqlFact]
    public async Task ProductMarketplaceCodes_ChangedCodeMakesTheOfferUnsent()
    {
        var tenant = NewTenant("marketplace-code-unsent");
        var shopify = NewConnection(tenant, "SHOPIFY");
        var (product, changed) = NewVariant(tenant, "MOVE-S", "8690000000601");
        var added = NewVariant(tenant, "MOVE-M", "8690000000602", product.Id).Variant;
        var kept = NewVariant(tenant, "MOVE-L", "8690000000603", product.Id).Variant;
        ChannelOffer SentOffer(ProductVariant variant)
        {
            var offer = NewOffer(tenant, shopify, variant);
            offer.LastPriceHash = "SENT";
            offer.LastStockProjectionVersion = 1;
            return offer;
        }
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(shopify);
            seed.Products.Add(product);
            seed.ProductVariants.AddRange(changed, added, kept);
            seed.ChannelOffers.AddRange(SentOffer(changed), SentOffer(added), SentOffer(kept));
            seed.MarketplaceVariantLinks.AddRange(
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = shopify.Id, VariantId = changed.Id, ExternalId = "44791234560001" },
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = shopify.Id, VariantId = kept.Id, ExternalId = "44791234560003" });
            await seed.SaveChangesAsync();
        }

        await using (var db = fixture.CreateContext())
        {
            var service = CatalogServiceGraph.Create(db, new CursorCodec(new EphemeralDataProtectionProvider(), TimeProvider.System), new ConfigurationBuilder().Build(), fixture.TimeProvider, new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()));
            var saved = await service.UpdateProductMarketplaceCodesAsync(tenant.Id, product.Id, new([
                new(changed.Id, shopify.Id, "44791234560009"),
                new(added.Id, shopify.Id, "44791234560002"),
                new(kept.Id, shopify.Id, "44791234560003")]), CancellationToken.None);
            Assert.True(saved.Succeeded, saved.Error?.Message);
        }

        await using var check = fixture.CreateContext();
        var offers = await check.ChannelOffers.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToDictionaryAsync(x => x.VariantId);
        Assert.Null(offers[changed.Id].LastPriceHash);
        Assert.Null(offers[changed.Id].LastStockProjectionVersion);
        Assert.Null(offers[added.Id].LastPriceHash);
        Assert.Null(offers[added.Id].LastStockProjectionVersion);
        Assert.Equal("SENT", offers[kept.Id].LastPriceHash);
        Assert.Equal(1, offers[kept.Id].LastStockProjectionVersion);
    }

    // K-3: any save that points a link elsewhere (an import or rekey changing its id or a held code, or moving it to
    // another variant) makes the offers of the old and new variant unsent. A health update, a placeholder taking the
    // marketplace's own id, a first code recorded, and marks the same save writes itself all leave the marks.
    // ARC-002 F5a: this writes the links by hand and never calls ChannelOfferSendMarks.SettleAsync, so it pins the save's transitional
    // fallback: a link no writer settled is still settled by the save, as before (ReaddressedOfferMarksCharacterizationPostgreSqlTests pins the writer's call).
    [PostgreSqlFact]
    public async Task VariantLinkReaddressed_MakesTheOfferUnsentInTheSameSave()
    {
        var tenant = NewTenant("link-readdressed");
        var hepsiburada = NewConnection(tenant, "HEPSIBURADA");
        var product = NewVariant(tenant, "LINK-0", "8690000000700").Product;
        var variants = Enumerable.Range(1, 7).Select(index => NewVariant(tenant, $"LINK-{index}", $"869000000070{index}", product.Id).Variant).ToArray();
        var (rekeyed, moved, movedTo, barcodeChanged, healthOnly, placeholder, seeded) = (variants[0], variants[1], variants[2], variants[3], variants[4], variants[5], variants[6]);
        MarketplaceVariantLink Link(ProductVariant variant, string externalId, string? barcode = null) =>
            new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = hepsiburada.Id, VariantId = variant.Id, ExternalId = externalId, ExternalBarcode = barcode };
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(hepsiburada);
            seed.Products.Add(product);
            seed.ProductVariants.AddRange(variants);
            foreach (var variant in variants)
            {
                var offer = NewOffer(tenant, hepsiburada, variant);
                offer.LastPriceHash = "SENT";
                offer.LastStockProjectionVersion = 4;
                seed.ChannelOffers.Add(offer);
            }
            seed.MarketplaceVariantLinks.AddRange(
                Link(rekeyed, "LINK-1"), Link(moved, "HBCV0000MOVED"), Link(barcodeChanged, "HBCV0000BARC", "8690000000704"),
                Link(healthOnly, "HBCV0000HEALTH"), Link(placeholder, MarketplaceVariantLinkHealth.ListingPlaceholderPrefix + "LINK-6"), Link(seeded, "HBCV0000SEED"));
            await seed.SaveChangesAsync();
        }

        await using (var db = fixture.CreateContext())
        {
            var links = await db.MarketplaceVariantLinks.Where(x => x.TenantId == tenant.Id).ToDictionaryAsync(x => x.VariantId);
            links[rekeyed.Id].ExternalId = "HBCV0000REKEY";
            links[moved.Id].VariantId = movedTo.Id;
            links[barcodeChanged.Id].ExternalBarcode = "8690000000799";
            links[healthOnly.Id].LastSeenAt = DateTimeOffset.UtcNow;
            links[healthOnly.Id].ExternalBarcode = "8690000000705";
            links[placeholder.Id].ExternalId = "HBCV0000PLACE";
            links[seeded.Id].ExternalId = "HBCV0000SEED2";
            var seededOffer = await db.ChannelOffers.SingleAsync(x => x.TenantId == tenant.Id && x.VariantId == seeded.Id);
            seededOffer.LastPriceHash = "SEEDED";
            seededOffer.LastStockProjectionVersion = 5;
            await db.SaveChangesAsync();
            Assert.Equal(1, db.ReaddressedOfferMarksFallbacks);
        }

        await using var check = fixture.CreateContext();
        var offers = await check.ChannelOffers.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToDictionaryAsync(x => x.VariantId);
        foreach (var unsent in new[] { rekeyed, moved, movedTo, barcodeChanged })
        {
            Assert.Null(offers[unsent.Id].LastPriceHash);
            Assert.Null(offers[unsent.Id].LastStockProjectionVersion);
        }
        Assert.Equal("SENT", offers[healthOnly.Id].LastPriceHash);
        Assert.Equal("SENT", offers[placeholder.Id].LastPriceHash);
        Assert.Equal(4, offers[placeholder.Id].LastStockProjectionVersion);
        Assert.Equal("SEEDED", offers[seeded.Id].LastPriceHash);
        Assert.Equal(5, offers[seeded.Id].LastStockProjectionVersion);

        // Removing a link leaves its offer without the address the marks named.
        await using (var db = fixture.CreateContext())
        {
            db.MarketplaceVariantLinks.Remove(await db.MarketplaceVariantLinks.SingleAsync(x => x.TenantId == tenant.Id && x.VariantId == healthOnly.Id));
            await db.SaveChangesAsync();
            Assert.Equal(1, db.ReaddressedOfferMarksFallbacks);
        }
        Assert.Null((await check.ChannelOffers.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.VariantId == healthOnly.Id)).LastPriceHash);
    }

    // A PTT AVM product with variants is kept by its model code and lists only its colour and size values: the
    // panel variants of the model are linked by their own stock codes (PTT AVM's variant stock codes), an earlier
    // option-id link is rewritten, and a variant whose size PTT AVM does not list stays unlinked and is reported.
    [PostgreSqlFact]
    public async Task PttAvmModelMapping_LinksTheModelsPanelVariantsByTheirStockCodes()
    {
        var tenant = NewTenant("pttavm-model-codes");
        var pttAvm = NewConnection(tenant, "PTTAVM");
        var (product, small) = NewVariant(tenant, "M1-S", "8690000000203");
        var medium = NewVariant(tenant, "M1-M", "8690000000210", product.Id).Variant;
        var large = NewVariant(tenant, "M1-L", "8690000000227", product.Id).Variant;
        small.OptionSignature = "Renk: Lacivert | Beden: S";
        medium.OptionSignature = "Renk: Lacivert | Beden: M";
        large.OptionSignature = "Renk: Lacivert | Beden: L";
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(pttAvm);
            seed.Products.Add(product);
            seed.ProductVariants.AddRange(small, medium, large);
            seed.MarketplaceVariantLinks.AddRange(
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = pttAvm.Id, VariantId = medium.Id, ExternalId = "MODEL-1/7102" },
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = pttAvm.Id, VariantId = large.Id, ExternalId = "MODEL-1/7103" });
            await seed.SaveChangesAsync();
        }
        RemoteCatalogVariant Option(string id, string value) => new($"MODEL-1/{id}", $"MODEL-1-{value}", null, "MODEL-1", new Dictionary<string, string> { ["Varyant"] = value }, false, 100m, null, 20m, 1m, "TRY", "{}");
        var snapshot = new RemoteCatalogProduct("900001", "MODEL-1", "Mini Etek", "", null, null, null, null, [], [Option("7100", "Lacivert"), Option("7101", "S"), Option("7102", "M")], "{}");

        await using var db = fixture.CreateContext();
        var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);
        var map = typeof(CatalogImportService).GetMethod("MapExistingCatalogProduct", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var mapped = await (Task<bool>)map.Invoke(processor.CatalogImport, [tenant.Id, pttAvm.Id, snapshot, false, CancellationToken.None, true, true, false, null, "PTTAVM", true])!;
        await db.SaveChangesAsync();

        Assert.True(mapped);
        var links = await db.MarketplaceVariantLinks.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.ConnectionId == pttAvm.Id).ToDictionaryAsync(x => x.VariantId);
        Assert.Equal("M1-S", links[small.Id].ExternalId);
        Assert.Equal("8690000000203", links[small.Id].ExternalBarcode);
        Assert.Equal("M1-M", links[medium.Id].ExternalId);
        Assert.Equal("M1-M", links[medium.Id].ExternalSku);
        // PTT AVM lists no size L for the model: the old option-id link is removed and the variant is reported.
        Assert.False(links.ContainsKey(large.Id));
        Assert.True(await db.OperationalIssues.AsNoTracking().AnyAsync(x => x.TenantId == tenant.Id && x.Code == "PRODUCT_MAPPING_UNMATCHED" && x.Summary.Contains("bu renk/beden yok: L")));
        var productLink = await db.MarketplaceProductLinks.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ConnectionId == pttAvm.Id);
        Assert.Equal("900001", productLink.ExternalId);
        Assert.Equal("MODEL-1", productLink.ExternalCode);
    }

    // The panel keeps one model as a product per colour (as Trendyol lists it) while PTT AVM keeps it as one product:
    // every variant is linked, and price and stock go as one product with all of the model's variants.
    [PostgreSqlFact]
    public async Task PttAvmModelSplitByColour_IsMappedAndSentAsOneProduct()
    {
        var tenant = NewTenant("pttavm-colour-products");
        var pttAvm = NewConnection(tenant, "PTTAVM", writesEnabled: true);
        var (navy, navyXl) = NewVariant(tenant, "MZDT002ECD05", "MZDT002ECD05");
        var (black, blackXl) = NewVariant(tenant, "MZDT002ECD09", "MZDT002ECD09");
        navyXl.ModelCode = blackXl.ModelCode = "MZDT002ECD";
        navyXl.OptionSignature = "Renk: Lacivert | Beden: XL";
        blackXl.OptionSignature = "Renk: Siyah | Beden: XL";
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(pttAvm);
            seed.Products.AddRange(navy, black);
            seed.ProductVariants.AddRange(navyXl, blackXl);
            seed.InventoryItems.AddRange(NewInventory(tenant, navyXl, 2m), NewInventory(tenant, blackXl, 3m));
            seed.ChannelOffers.AddRange(NewOffer(tenant, pttAvm, navyXl), NewOffer(tenant, pttAvm, blackXl));
            await seed.SaveChangesAsync();
        }
        RemoteCatalogVariant Option(string id, string value) => new($"MZDT002ECD/{id}", $"MZDT002ECD-{value}", null, "MZDT002ECD", new Dictionary<string, string> { ["Varyant"] = value }, false, 120m, null, 20m, 0m, "TRY", "{}");
        var snapshot = new RemoteCatalogProduct("1533250134", "MZDT002ECD", "Tunik", "", null, null, null, null, [], [Option("1", "Lacivert"), Option("2", "Siyah"), Option("3", "XL")], "{}");

        await using (var db = fixture.CreateContext())
        {
            var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);
            var map = typeof(CatalogImportService).GetMethod("MapExistingCatalogProduct", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            Assert.True(await (Task<bool>)map.Invoke(processor.CatalogImport, [tenant.Id, pttAvm.Id, snapshot, false, CancellationToken.None, true, true, false, null, "PTTAVM", true])!);
            await db.SaveChangesAsync();
        }

        await using var check = fixture.CreateContext();
        var links = await check.MarketplaceVariantLinks.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.ConnectionId == pttAvm.Id).ToDictionaryAsync(x => x.VariantId, x => x.ExternalId);
        Assert.Equal("MZDT002ECD05", links[navyXl.Id]);
        Assert.Equal("MZDT002ECD09", links[blackXl.Id]);
        var draft = await new PriceInventoryComposer(check).BuildAsync(tenant.Id, pttAvm.Id, new(), CancellationToken.None);
        Assert.True(draft.Succeeded, draft.Error?.Message);
        var item = Assert.Single(PttAvmPriceInventoryRules.Items(draft.Value!.PayloadJson)!);
        Assert.Equal("MZDT002ECD", item.Barcode);
        Assert.Equal(2, item.Variants!.Count);
        // A send started from one colour's product covers the whole model.
        var single = await new PriceInventoryComposer(check).BuildAsync(tenant.Id, pttAvm.Id, new() { VariantId = blackXl.Id }, CancellationToken.None);
        Assert.Equal(2, Assert.Single(PttAvmPriceInventoryRules.Items(single.Value!.PayloadJson)!).Variants!.Count);
    }

    // B-10 (25 Nov 2026): mapping a PTT AVM product again keeps its existing link's sync state (here: panel edits waiting
    // to be sent); it was set back to MAPPED, so the panel lost that the product had changes to send.
    [PostgreSqlFact]
    public async Task PttAvmMappingAgain_KeepsTheExistingLinksSyncStatus()
    {
        var tenant = NewTenant("pttavm-map-again");
        var pttAvm = NewConnection(tenant, "PTTAVM", writesEnabled: true);
        var (navy, navyXl) = NewVariant(tenant, "MZDT003ECD05", "MZDT003ECD05");
        navyXl.ModelCode = "MZDT003ECD";
        navyXl.OptionSignature = "Renk: Lacivert | Beden: XL";
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(pttAvm);
            seed.Products.Add(navy);
            seed.ProductVariants.Add(navyXl);
            await seed.SaveChangesAsync();
        }
        RemoteCatalogVariant Option(string id, string value) => new($"MZDT003ECD/{id}", $"MZDT003ECD-{value}", null, "MZDT003ECD", new Dictionary<string, string> { ["Varyant"] = value }, false, 120m, null, 20m, 0m, "TRY", "{}");
        var snapshot = new RemoteCatalogProduct("1533250135", "MZDT003ECD", "Tunik", "", null, null, null, null, [], [Option("1", "Lacivert"), Option("3", "XL")], "{}");
        async Task MapAsync()
        {
            await using var db = fixture.CreateContext();
            var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);
            var map = typeof(CatalogImportService).GetMethod("MapExistingCatalogProduct", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            Assert.True(await (Task<bool>)map.Invoke(processor.CatalogImport, [tenant.Id, pttAvm.Id, snapshot, false, CancellationToken.None, true, true, false, null, "PTTAVM", true])!);
            await db.SaveChangesAsync();
        }

        await MapAsync();
        await using (var edit = fixture.CreateContext())
            await edit.MarketplaceProductLinks.Where(x => x.TenantId == tenant.Id && x.ConnectionId == pttAvm.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(x => x.SyncStatus, "LOCAL_CHANGES_PENDING"));
        await MapAsync();

        await using var check = fixture.CreateContext();
        var link = await check.MarketplaceProductLinks.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ConnectionId == pttAvm.Id);
        Assert.Equal("LOCAL_CHANGES_PENDING", link.SyncStatus);
    }

    // Y5: a Trendyol listing found only by its model code binds to the panel variant of its own colour and size; a model
    // kept as one card per colour never gives the listing an arbitrary card, and a colour the panel lacks stays unbound.
    [PostgreSqlFact]
    public async Task TrendyolModelCodeMapping_TakesOnlyTheVariantOfTheListingsColourAndSize()
    {
        var tenant = NewTenant("ty-model-colour");
        var trendyol = NewConnection(tenant, "TRENDYOL");
        var (navy, navyS) = NewVariant(tenant, "MZ100-LAC-S", "8690000000401");
        var (black, blackS) = NewVariant(tenant, "MZ100-SYH-S", "8690000000402");
        navyS.ModelCode = blackS.ModelCode = "MZ100";
        navyS.OptionSignature = "Renk: Lacivert | Beden: S";
        blackS.OptionSignature = "Renk: Siyah | Beden: S";
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(trendyol);
            seed.Products.AddRange(navy, black);
            seed.ProductVariants.AddRange(navyS, blackS);
            await seed.SaveChangesAsync();
        }
        RemoteCatalogVariant Remote(string id, string color) => new(id, $"TY-{id}", $"TY{id}", "MZ100", new Dictionary<string, string> { ["Renk"] = color, ["Beden"] = "S" }, false, 100m, null, 20m, 1m, "TRY", "{}");
        async Task<bool> Map(RemoteCatalogProduct snapshot)
        {
            await using var db = fixture.CreateContext();
            var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);
            var map = typeof(CatalogImportService).GetMethod("MapExistingCatalogProduct", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var mapped = await (Task<bool>)map.Invoke(processor.CatalogImport, [tenant.Id, trendyol.Id, snapshot, false, CancellationToken.None, false, false, false, null, "N11", false])!;
            await db.SaveChangesAsync();
            return mapped;
        }

        // One listing whose colours are two panel cards: no card is picked and nothing is linked.
        Assert.False(await Map(new RemoteCatalogProduct("TY-MIXED", "MZ100", "Tunik", "", null, null, null, null, [], [Remote("701", "Lacivert"), Remote("702", "Siyah")], "{}")));
        // The navy listing: the navy variant and card.
        Assert.True(await Map(new RemoteCatalogProduct("TY-NAVY", "MZ100", "Lacivert Tunik", "", null, null, null, null, [], [Remote("703", "Lacivert")], "{}")));
        // A colour the panel does not hold: the model's only cards are other colours, nothing is bound.
        Assert.False(await Map(new RemoteCatalogProduct("TY-BORDO", "MZ100", "Bordo Tunik", "", null, null, null, null, [], [Remote("704", "Bordo")], "{}")));

        await using var check = fixture.CreateContext();
        var variantLink = Assert.Single(await check.MarketplaceVariantLinks.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.ConnectionId == trendyol.Id).ToListAsync());
        Assert.Equal((navyS.Id, "703"), (variantLink.VariantId, variantLink.ExternalId));
        var productLink = await check.MarketplaceProductLinks.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ConnectionId == trendyol.Id);
        Assert.Equal((navy.Id, "TY-NAVY"), (productLink.ProductId, productLink.ExternalId));
        var issues = await check.OperationalIssues.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.Code == "PRODUCT_MAPPING_UNMATCHED").Select(x => x.DedupeKey).ToListAsync();
        Assert.Contains($"product-mapping-unmatched:{trendyol.Id}:TY-MIXED", issues);
        Assert.Contains($"product-mapping-unmatched:{trendyol.Id}:704", issues);
    }

    // Live MZ035YNC (owner, 14 Nov 2026): Shopify keeps the model as one product with every colour and size, the panel
    // keeps one card per colour. Each Shopify variant names its panel variant by barcode and stock code, so the mapping
    // links every variant without a product link and leaves no review issue; before, the whole product counted as
    // "Çakışma" and nothing was linked (Shopify had 150 variant links against ~3,000 on the other marketplaces).
    [PostgreSqlFact]
    public async Task ShopifyModelKeptAsOneProduct_LinksEveryColourCardsVariants()
    {
        var tenant = NewTenant("shopify-colour-cards");
        var shopify = NewConnection(tenant, "SHOPIFY");
        string[] colours = ["Açık Kahverengi", "Bordo", "Gri"];
        string[] sizes = ["L", "XL", "2XL"];
        var cards = new List<Product>();
        var variants = new List<ProductVariant>();
        for (var c = 0; c < colours.Length; c++)
        {
            Guid? cardId = null;
            for (var s = 0; s < sizes.Length; s++)
            {
                var code = $"MZ035YNC-{c * 3 + s + 1:00}";
                var (card, variant) = NewVariant(tenant, code, code, cardId);
                variant.ModelCode = "MZ035YNC";
                variant.OptionSignature = $"Renk: {colours[c]} | Beden: {sizes[s]}";
                if (cardId is null) { cards.Add(card); cardId = card.Id; }
                variants.Add(variant);
            }
        }
        var staleIssueKey = $"product-mapping-unmatched:{shopify.Id}:10372109271124";
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(shopify);
            seed.Products.AddRange(cards);
            seed.ProductVariants.AddRange(variants);
            seed.OperationalIssues.Add(new OperationalIssue { Id = Guid.CreateVersion7(), TenantId = tenant.Id, DedupeKey = staleIssueKey, Code = "PRODUCT_MAPPING_UNMATCHED", Summary = "Pazar yeri ürününün varyantları panelde 3 ayrı ürüne (renk kartlarına) düştü", Status = IssueStatus.Open, FirstSeenAt = DateTimeOffset.UtcNow, LastSeenAt = DateTimeOffset.UtcNow, OccurrenceCount = 1 });
            await seed.SaveChangesAsync();
        }
        var remoteVariants = variants.Select((variant, index) => new RemoteCatalogVariant($"gid-{4700 + index}", variant.Sku, variant.Barcode, null,
            new Dictionary<string, string> { ["Renk"] = colours[index / 3], ["Beden"] = sizes[index % 3] }, false, 899m, null, 10m, 2m, "TRY", "{}")).ToList();
        var snapshot = new RemoteCatalogProduct("10372109271124", null, "Kışlık Yonca Yaprak Desenli Taşlı Yırtmaçlı Likralı Kadın Anne Penye Bluz", "", null, null, null, null, [], remoteVariants, "{}");

        await using (var db = fixture.CreateContext())
        {
            var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);
            var map = typeof(CatalogImportService).GetMethod("MapExistingCatalogProduct", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            Assert.True(await (Task<bool>)map.Invoke(processor.CatalogImport, [tenant.Id, shopify.Id, snapshot, true, CancellationToken.None, false, false, false, null, "N11", false])!);
            await db.SaveChangesAsync();
            // Model Kaydı Faz 2: what the import run does after its save: the Shopify product becomes the model's listing.
            await MarketplaceModelLinks.RecordAsync(db, tenant.Id, shopify.Id, [(snapshot.ExternalProductId, [.. remoteVariants.Select(x => x.ExternalVariantId)])], DateTimeOffset.UtcNow, CancellationToken.None);
        }

        await using var check = fixture.CreateContext();
        var familyIds = await check.Products.AsNoTracking().Where(x => x.TenantId == tenant.Id).Select(x => x.FamilyId).Distinct().ToListAsync();
        var modelLink = await check.MarketplaceModelLinks.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ConnectionId == shopify.Id);
        Assert.Equal((Assert.Single(familyIds), "10372109271124"), ((Guid?)modelLink.ModelId, modelLink.ExternalId));
        var links = await check.MarketplaceVariantLinks.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.ConnectionId == shopify.Id).ToDictionaryAsync(x => x.VariantId, x => x.ExternalId);
        Assert.Equal(variants.Count, links.Count);
        for (var i = 0; i < variants.Count; i++) Assert.Equal($"gid-{4700 + i}", links[variants[i].Id]);
        // No colour card is picked for the Shopify product.
        Assert.False(await check.MarketplaceProductLinks.AsNoTracking().AnyAsync(x => x.TenantId == tenant.Id && x.ConnectionId == shopify.Id));
        var issue = await check.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.DedupeKey == staleIssueKey);
        Assert.Equal(IssueStatus.Resolved, issue.Status);
    }

    // A PTT AVM product without variants is kept by the product's own code, which may differ from its panel model code.
    [PostgreSqlFact]
    public async Task PttAvmMapping_LinksAProductWithoutVariantsByItsOwnCode()
    {
        var tenant = NewTenant("pttavm-single-code");
        var pttAvm = NewConnection(tenant, "PTTAVM");
        var (product, variant) = NewVariant(tenant, "QU2410121", "QU2410121");
        variant.ModelCode = "QUAC241012";
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(pttAvm);
            seed.Products.Add(product);
            seed.ProductVariants.Add(variant);
            await seed.SaveChangesAsync();
        }
        var remote = new RemoteCatalogVariant("QU2410121", "QU2410121", "QU2410121", null, new Dictionary<string, string>(), false, 499m, null, 10m, 3m, "TRY", "{}");
        var snapshot = new RemoteCatalogProduct("900002", "QU2410121", "Bluz", "", null, null, null, null, [], [remote], "{}");

        await using var db = fixture.CreateContext();
        var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);
        var map = typeof(CatalogImportService).GetMethod("MapExistingCatalogProduct", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var mapped = await (Task<bool>)map.Invoke(processor.CatalogImport, [tenant.Id, pttAvm.Id, snapshot, false, CancellationToken.None, true, true, false, null, "PTTAVM", true])!;
        await db.SaveChangesAsync();

        Assert.True(mapped);
        Assert.Equal("QU2410121", (await db.MarketplaceVariantLinks.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ConnectionId == pttAvm.Id)).ExternalId);
        Assert.Equal("QU2410121", (await db.MarketplaceProductLinks.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ConnectionId == pttAvm.Id)).ExternalCode);
    }

    // An import keeps the marketplace's barcode and stock code on the links it read, whatever code paired them.
    [PostgreSqlFact]
    public async Task ProductImport_RecordsTheMarketplaceCodesOnItsLinks()
    {
        var tenant = NewTenant("import-link-codes");
        var trendyol = NewConnection(tenant, "TRENDYOL");
        var (product, variant) = NewVariant(tenant, "PANEL-STOK", "8690000000158");
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(trendyol);
            seed.Products.Add(product);
            seed.ProductVariants.Add(variant);
            seed.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = trendyol.Id, VariantId = variant.Id, ExternalId = "888001" });
            await seed.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);
        var record = typeof(VariantLinkBookkeeping).GetMethod("RecordVariantLinkCodes", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var remote = new RemoteCatalogVariant("888001", " TY-STOK ", "TY-BARKOD", null, new Dictionary<string, string>(), false, 100m, 120m, 20m, 2m, "TRY", "{}");
        var snapshots = new List<RemoteCatalogProduct> { new("p-1", null, "Ürün", "", null, null, null, null, [], [remote], "{}") };
        await (Task)record.Invoke(processor.VariantLinks, [tenant.Id, trendyol.Id, snapshots, CancellationToken.None, false])!;
        await db.SaveChangesAsync();

        var link = await db.MarketplaceVariantLinks.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ConnectionId == trendyol.Id);
        Assert.Equal("TY-BARKOD", link.ExternalBarcode);
        Assert.Equal("TY-STOK", link.ExternalSku);
        Assert.Equal(2, link.Version);
    }

    // A link the mapping re-keyed in memory (old id → variant code) is still found by its stored id; recording the
    // read codes passes over it instead of failing the whole product.
    [PostgreSqlFact]
    public async Task ProductImport_LinkCodesSkipALinkReKeyedInTheSameBatch()
    {
        var tenant = NewTenant("import-link-rekeyed");
        var pttAvm = NewConnection(tenant, "PTTAVM");
        var (product, variant) = NewVariant(tenant, "M1-S", "8690000000203");
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(pttAvm);
            seed.Products.Add(product);
            seed.ProductVariants.Add(variant);
            seed.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = pttAvm.Id, VariantId = variant.Id, ExternalId = "MODEL-1/7101" });
            await seed.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        var link = await db.MarketplaceVariantLinks.SingleAsync(x => x.TenantId == tenant.Id && x.ConnectionId == pttAvm.Id);
        link.ExternalId = "M1-S";
        var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);
        var record = typeof(VariantLinkBookkeeping).GetMethod("RecordVariantLinkCodes", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var remote = new RemoteCatalogVariant("MODEL-1/7101", "MODEL-1-S", null, "MODEL-1", new Dictionary<string, string> { ["Varyant"] = "S" }, false, 100m, null, 20m, 1m, "TRY", "{}");
        var snapshots = new List<RemoteCatalogProduct> { new("900001", "MODEL-1", "Etek", "", null, null, null, null, [], [remote], "{}") };

        await (Task)record.Invoke(processor.VariantLinks, [tenant.Id, pttAvm.Id, snapshots, CancellationToken.None, false])!;

        Assert.Equal("M1-S", link.ExternalId);
        Assert.Null(link.ExternalSku);
    }

    // An order line names the variant by the marketplace's codes; a link holding them finds the panel variant
    // even when the panel's barcode and stock code differ.
    [PostgreSqlFact]
    public async Task OrderLine_ResolvesThroughTheConnectionsVariantLinkCodes()
    {
        var tenant = NewTenant("order-line-link-codes");
        var n11 = NewConnection(tenant, "N11");
        var other = NewConnection(tenant, "PAZARAMA");
        var (product, linked) = NewVariant(tenant, "PANEL-1", "8690000000134");
        var panelMatch = NewVariant(tenant, "N11-STOK-9", "8690000000141", product.Id).Variant;
        var order = new Order { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = n11.Id, ExternalOrderId = "n11-link-codes", OrderNumber = "n11-link-codes", Currency = "TRY", OrderedAt = fixture.Now, LastRemoteModifiedAt = fixture.Now, CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "NEW", CreatedAt = fixture.Now, UpdatedAt = fixture.Now }.Derived();
        OrderLine Line(string externalLineId, string sku, string barcode) => new() { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = order.Id, ExternalLineId = externalLineId, Sku = sku, Barcode = barcode, TitleSnapshot = "Ürün", OrderedQuantity = 1m, UnitPrice = 100m, VatRate = 20m, RawStatus = "Created" };
        var linkedLine = Line("line-1", "N11-STOK-9", "N11-BARKOD-9");
        var panelLine = Line("line-2", "PANEL-ONLY", "8690000000141");
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.AddRange(n11, other);
            seed.Products.Add(product);
            seed.ProductVariants.AddRange(linked, panelMatch);
            seed.MarketplaceVariantLinks.AddRange(
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = n11.Id, VariantId = linked.Id, ExternalId = "N11-STOK-9", ExternalBarcode = "N11-BARKOD-9", ExternalSku = "N11-STOK-9" },
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = other.Id, VariantId = panelMatch.Id, ExternalId = "N11-BARKOD-9" });
            seed.Orders.Add(order);
            seed.OrderLines.AddRange(linkedLine, panelLine);
            await seed.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);
        Assert.Equal(2, (await processor.RematchUnmatchedOrderLines(tenant.Id, n11.Id, CancellationToken.None)).Matched);

        await using var verify = fixture.CreateContext();
        // The n11 stock code is also a panel SKU of another variant; the n11 link wins on its own connection.
        Assert.Equal(linked.Id, (await verify.OrderLines.AsNoTracking().SingleAsync(x => x.Id == linkedLine.Id)).VariantId);
        // A code no link of this connection names still resolves by the panel's codes.
        Assert.Equal(panelMatch.Id, (await verify.OrderLines.AsNoTracking().SingleAsync(x => x.Id == panelLine.Id)).VariantId);
    }

    // Owner decision (30 Oct 2026), no reservations: an order line that cannot take its units from physical stock leaves
    // stock at zero, holds no reservation and keeps the units as its shortfall (an informational issue), whatever the
    // connection's inventory policy says.
    [PostgreSqlFact]
    public async Task OrderShortfall_IsNotReservedUnderADisabledOrMissingInventoryPolicy()
    {
        var tenant = NewTenant("reservation-unconditional");
        var withDisabledPolicy = NewConnection(tenant, "TRENDYOL");
        var withoutPolicy = NewConnection(tenant, "N11");
        var (product, disabledVariant) = NewVariant(tenant, "RES-1", "8690000000073");
        var missingVariant = NewVariant(tenant, "RES-2", "8690000000080", product.Id).Variant;
        var disabledInventory = NewInventory(tenant, disabledVariant, 0m);
        var missingInventory = NewInventory(tenant, missingVariant, 0m);
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.AddRange(withDisabledPolicy, withoutPolicy);
            seed.ConnectionInventoryPolicies.Add(new ConnectionInventoryPolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = withDisabledPolicy.Id, AuthorityMode = InventoryAuthorityPolicy.Central, ReservationMode = "DISABLED", ReserveOnStatuses = "", ReleaseOnStatuses = "" });
            seed.Products.Add(product);
            seed.ProductVariants.AddRange(disabledVariant, missingVariant);
            seed.InventoryItems.AddRange(disabledInventory, missingInventory);
            await seed.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);
        var project = typeof(MarketplaceJobProcessor).GetMethod("ProjectOrderReservations", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        foreach (var (connection, variant) in new[] { (withDisabledPolicy, disabledVariant), (withoutPolicy, missingVariant) })
        {
            var line = new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = Guid.CreateVersion7(), VariantId = variant.Id, ExternalLineId = $"line-{variant.Sku}", Sku = variant.Sku, TitleSnapshot = variant.Sku, OrderedQuantity = 2m, RawStatus = "Created" };
            await (Task)project.Invoke(processor, [tenant.Id, connection.Id, new List<(OrderLine, DateTimeOffset)> { (line, fixture.Now) }, CancellationToken.None])!;
        }
        await db.SaveChangesAsync();

        foreach (var inventory in new[] { disabledInventory, missingInventory })
        {
            Assert.False(await db.StockReservations.AsNoTracking().AnyAsync(x => x.TenantId == tenant.Id && x.InventoryItemId == inventory.Id));
            var item = await db.InventoryItems.AsNoTracking().SingleAsync(x => x.Id == inventory.Id);
            Assert.Equal((0m, 0m, 0m), (item.OnHand, item.Reserved, item.Available));
            Assert.Equal(2m, await db.StockLedgerEntries.AsNoTracking().Where(x => x.InventoryItemId == inventory.Id && x.MovementType == OrderInventoryStockPolicy.ShortfallMovementType).SumAsync(x => x.QuantityDelta));
            Assert.False(await db.StockLedgerEntries.AsNoTracking().AnyAsync(x => x.InventoryItemId == inventory.Id && x.MovementType == "ORDER_RECEIVED"));
        }
        Assert.Equal(2, await db.OperationalIssues.AsNoTracking().CountAsync(x => x.TenantId == tenant.Id && x.Code == "STOCK_ORDER_CONSUMPTION_BLOCKED" && x.Status != IssueStatus.Resolved));
    }

    // Owner decision (30 Oct 2026): an order line takes its units from stock the first time it is read, also when the
    // order is already shipped or delivered by then (before, its shipped units became the baseline and stock never
    // moved). Read again it takes nothing more; a cancellation gives back what it took. A line of the time before
    // order-time deduction (an ORDER_SHIPPED row) keeps that shipment as its baseline.
    [PostgreSqlFact]
    public async Task OrderLineFirstReadShipped_TakesItsUnitsFromStockOnce()
    {
        var tenant = NewTenant("first-read-shipped");
        var trendyol = NewConnection(tenant, "TRENDYOL");
        var (product, variant) = NewVariant(tenant, "FRS-1", "8690000000097");
        var legacyVariant = NewVariant(tenant, "FRS-2", "8690000000103", product.Id).Variant;
        var inventory = NewInventory(tenant, variant, 3m);
        var legacyInventory = NewInventory(tenant, legacyVariant, 3m);
        var legacyLineId = Guid.CreateVersion7();
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(trendyol);
            seed.Products.Add(product);
            seed.ProductVariants.AddRange(variant, legacyVariant);
            seed.InventoryItems.AddRange(inventory, legacyInventory);
            seed.StockLedgerEntries.Add(new StockLedgerEntry { Id = Guid.CreateVersion7(), TenantId = tenant.Id, InventoryItemId = legacyInventory.Id, MovementType = "ORDER_SHIPPED", QuantityDelta = -1m, SourceType = "ORDER_LINE", SourceId = legacyLineId.ToString("D"), SourceEventId = "legacy", IdempotencyKey = $"legacy:{legacyLineId:N}", OccurredAt = fixture.Now, RecordedAt = fixture.Now, CorrelationId = "legacy" });
            await seed.SaveChangesAsync();
        }

        var project = typeof(MarketplaceJobProcessor).GetMethod("ProjectOrderReservations", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var line = new OrderLine { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OrderId = Guid.CreateVersion7(), VariantId = variant.Id, ExternalLineId = "shipped-line", Sku = variant.Sku, TitleSnapshot = variant.Sku, OrderedQuantity = 1m, ShippedQuantity = 1m, RawStatus = "Shipped" };
        var legacyLine = new OrderLine { Id = legacyLineId, TenantId = tenant.Id, OrderId = Guid.CreateVersion7(), VariantId = legacyVariant.Id, ExternalLineId = "legacy-line", Sku = legacyVariant.Sku, TitleSnapshot = legacyVariant.Sku, OrderedQuantity = 1m, ShippedQuantity = 1m, DeliveredQuantity = 1m, RawStatus = "Delivered" };
        for (var read = 0; read < 2; read++)
        {
            await using var db = fixture.CreateContext();
            var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, new ConfigurationBuilder().Build(), fixture.TimeProvider);
            await (Task)project.Invoke(processor, [tenant.Id, trendyol.Id, new List<(OrderLine, DateTimeOffset)> { (line, fixture.Now.AddMinutes(read)), (legacyLine, fixture.Now.AddMinutes(read)) }, CancellationToken.None])!;
            await db.SaveChangesAsync();
        }
        await using var check = fixture.CreateContext();
        var item = await check.InventoryItems.AsNoTracking().SingleAsync(x => x.Id == inventory.Id);
        Assert.Equal((2m, 2m), (item.OnHand, item.Available));
        Assert.Equal(-1m, await check.StockLedgerEntries.AsNoTracking().Where(x => x.InventoryItemId == inventory.Id && x.MovementType == "ORDER_RECEIVED").SumAsync(x => x.QuantityDelta));
        Assert.Equal(3m, (await check.InventoryItems.AsNoTracking().SingleAsync(x => x.Id == legacyInventory.Id)).OnHand);
    }

    // K10: a barcode another product already lists on the same connection is refused before create.
    [PostgreSqlFact]
    public async Task Publication_RefusesABarcodeAnotherProductUsesOnTheSameConnection()
    {
        var tenant = NewTenant("barcode-duplicate");
        var trendyol = NewConnection(tenant, "TRENDYOL");
        var otherStore = NewConnection(tenant, "TRENDYOL");
        var (listedProduct, listedVariant) = NewVariant(tenant, "DUP-OLD", "8690000000042");
        var (newProduct, newVariant) = NewVariant(tenant, "DUP-NEW", "8690000000042-B");
        var profile = new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = trendyol.Id, ProductId = listedProduct.Id, Enabled = true, DesiredStatus = "LIVE", ActualStatus = "LIVE" };
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.AddRange(trendyol, otherStore);
            seed.Products.AddRange(listedProduct, newProduct);
            seed.ProductVariants.AddRange(listedVariant, newVariant);
            seed.ChannelListingProfiles.Add(profile);
            seed.ChannelListingVariants.Add(new ChannelListingVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProfileId = profile.Id, VariantId = listedVariant.Id, ExternalBarcode = "8690000000042", DesiredStatus = "LIVE", ActualStatus = "LIVE" });
            await seed.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        Assert.Equal("8690000000042", await ProductPublicationComposer.ConnectionDuplicateAsync(db, tenant.Id, trendyol.Id, [newVariant.Id], ["8690000000042"], [], CancellationToken.None));
        // The product's own listing, and another store of the same seller, are not duplicates.
        Assert.Null(await ProductPublicationComposer.ConnectionDuplicateAsync(db, tenant.Id, trendyol.Id, [listedVariant.Id], ["8690000000042"], [], CancellationToken.None));
        Assert.Null(await ProductPublicationComposer.ConnectionDuplicateAsync(db, tenant.Id, otherStore.Id, [newVariant.Id], ["8690000000042"], [], CancellationToken.None));
    }

    // T2-D29: the connection-wide check ignores case and counts the barcodes an import linked to another variant.
    [PostgreSqlFact]
    public async Task Publication_RefusesABarcodeInAnotherCaseOrHeldByAnImportedLink()
    {
        var tenant = NewTenant("barcode-duplicate-case");
        var trendyol = NewConnection(tenant, "TRENDYOL");
        var (listedProduct, listedVariant) = NewVariant(tenant, "DUPC-OLD", "AB-1000-X");
        var (importedProduct, importedVariant) = NewVariant(tenant, "DUPC-IMP", "local-imported");
        // Its own stored barcode differs (the panel keeps barcodes unique case-insensitively); the code it would publish is checked.
        var (newProduct, newVariant) = NewVariant(tenant, "DUPC-NEW", "local-new");
        var profile = new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = trendyol.Id, ProductId = listedProduct.Id, Enabled = true, DesiredStatus = "LIVE", ActualStatus = "LIVE" };
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(trendyol);
            seed.Products.AddRange(listedProduct, importedProduct, newProduct);
            seed.ProductVariants.AddRange(listedVariant, importedVariant, newVariant);
            seed.ChannelListingProfiles.Add(profile);
            seed.ChannelListingVariants.Add(new ChannelListingVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProfileId = profile.Id, VariantId = listedVariant.Id, ExternalBarcode = "AB-1000-X", DesiredStatus = "LIVE", ActualStatus = "LIVE" });
            // An import linked another local variant to the marketplace's "IMP-77" (no panel publication of it).
            seed.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = trendyol.Id, VariantId = importedVariant.Id, ExternalId = "998877", ExternalBarcode = "IMP-77" });
            await seed.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        Assert.Equal("AB-1000-X", await ProductPublicationComposer.ConnectionDuplicateAsync(db, tenant.Id, trendyol.Id, [newVariant.Id], ["ab-1000-x"], [], CancellationToken.None));
        Assert.Equal("IMP-77", await ProductPublicationComposer.ConnectionDuplicateAsync(db, tenant.Id, trendyol.Id, [newVariant.Id], ["imp-77"], [], CancellationToken.None));
        // The imported variant itself publishing its own code is no duplicate.
        Assert.Null(await ProductPublicationComposer.ConnectionDuplicateAsync(db, tenant.Id, trendyol.Id, [importedVariant.Id], ["IMP-77"], [], CancellationToken.None));
    }

    // K11: an active offer without a MAIN stock row is reported instead of silently skipped.
    [PostgreSqlFact]
    public async Task PriceInventoryBuild_ReportsAnOfferWithoutInventory()
    {
        var tenant = NewTenant("inventory-required");
        var n11 = NewConnection(tenant, "N11");
        var (product, withoutInventory) = NewVariant(tenant, "INV-0", "8690000000059");
        var withInventory = NewVariant(tenant, "INV-1", "8690000000066", product.Id).Variant;
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(n11);
            seed.Products.Add(product);
            seed.ProductVariants.AddRange(withoutInventory, withInventory);
            seed.InventoryItems.Add(NewInventory(tenant, withInventory, 2m));
            seed.ChannelOffers.AddRange(NewOffer(tenant, n11, withoutInventory), NewOffer(tenant, n11, withInventory));
            seed.MarketplaceVariantLinks.AddRange(
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = n11.Id, VariantId = withoutInventory.Id, ExternalId = "INV-0" },
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = n11.Id, VariantId = withInventory.Id, ExternalId = "INV-1" });
            await seed.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        var composer = new PriceInventoryComposer(db);
        var single = await composer.BuildAsync(tenant.Id, n11.Id, new() { VariantId = withoutInventory.Id }, CancellationToken.None);
        Assert.False(single.Succeeded);
        Assert.Equal("INVENTORY_REQUIRED", single.Error!.Code);

        var all = await composer.BuildAsync(tenant.Id, n11.Id, new(), CancellationToken.None);
        Assert.True(all.Succeeded, all.Error?.Message);
        Assert.Equal([withInventory.Id], all.Value!.Lines.Select(x => x.VariantId));
        Assert.Equal(["INV-0"], all.Value.MissingInventorySkus);
    }

    // A model family is one Shopify product: publishing the brown card sends the black card's variants too, under
    // one handle with Renk and Beden, each colour's variants showing its card's first image; the brown card's job
    // records only its own variants.
    [PostgreSqlFact]
    public async Task ShopifyPublication_SendsTheWholeModelFamilyAsOneProduct()
    {
        var tenant = NewTenant("shopify-family");
        var shopify = NewConnection(tenant, "SHOPIFY", writesEnabled: true);
        var (black, blackL) = NewVariant(tenant, "FAM-S-L", "8690000000301");
        var blackXl = NewVariant(tenant, "FAM-S-XL", "8690000000302", black.Id).Variant;
        var (brown, brownL) = NewVariant(tenant, "FAM-K-L", "8690000000303");
        var brownXl = NewVariant(tenant, "FAM-K-XL", "8690000000304", brown.Id).Variant;
        black.Title = brown.Title = "Yonca Bluz";
        var category = new Category { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Name = "Bluz", NormalizedName = $"BLUZ-{Guid.NewGuid():N}", Path = "Bluz", IsLeaf = true, IsActive = true, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow, Version = 1 };
        var productTypes = new ReferenceSnapshot { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = shopify.Id, ResourceType = "CATEGORIES", ScopeExternalId = "", SourceVersion = "2026-10", ContentHash = $"hash-{Guid.NewGuid():N}", FetchedAt = DateTimeOffset.UtcNow, IsCurrent = true, ItemCount = 1 };
        var now = DateTimeOffset.UtcNow;
        black.CreatedAt = now.AddMinutes(-5);
        brown.CreatedAt = now;
        blackXl.SortOrder = brownXl.SortOrder = 1;
        var variants = new[] { blackL, blackXl, brownL, brownXl };
        var rows = new List<object>();
        foreach (var (product, colour, cardVariants) in new[] { (black, "Siyah", new[] { blackL, blackXl }), (brown, "Kahverengi", new[] { brownL, brownXl }) })
        {
            var size = new ProductOption { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Label = "Beden", NormalizedKey = "BEDEN", SortOrder = 0 };
            var colourOption = new ProductOption { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Label = "Renk", NormalizedKey = "RENK", SortOrder = 1 };
            var colourValue = new ProductOptionValue { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OptionId = colourOption.Id, Label = colour, NormalizedKey = colour.ToUpperInvariant(), SortOrder = 0 };
            rows.AddRange([size, colourOption, colourValue]);
            for (var index = 0; index < cardVariants.Length; index++)
            {
                var sizeLabel = index == 0 ? "L" : "XL";
                var sizeValue = new ProductOptionValue { Id = Guid.CreateVersion7(), TenantId = tenant.Id, OptionId = size.Id, Label = sizeLabel, NormalizedKey = sizeLabel, SortOrder = index };
                rows.AddRange([sizeValue,
                    new VariantOptionValue { Id = Guid.CreateVersion7(), TenantId = tenant.Id, VariantId = cardVariants[index].Id, OptionId = size.Id, OptionValueId = sizeValue.Id },
                    new VariantOptionValue { Id = Guid.CreateVersion7(), TenantId = tenant.Id, VariantId = cardVariants[index].Id, OptionId = colourOption.Id, OptionValueId = colourValue.Id }]);
            }
            var asset = new FileAsset { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Classification = "PRODUCT_MEDIA_URL", RelativePath = $"https://cdn.example.com/{colour}.jpg", MimeType = "image/jpeg", Sha256 = Guid.NewGuid().ToString("N"), Status = "ACTIVE", CreatedAt = now };
            rows.AddRange([asset, new ProductMedia { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, FileAssetId = asset.Id, MediaRole = "GALLERY", SortOrder = 0, Status = "ACTIVE" }]);
        }
        var profile = new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = shopify.Id, ProductId = brown.Id, Enabled = true, DesiredStatus = "DRAFT", ActualStatus = "DRAFT" };
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(shopify);
            seed.Products.AddRange(black, brown);
            seed.GiveModelCategory(black, category.Id);
            seed.GiveModelCategory(brown, category.Id);
            seed.ProductVariants.AddRange(variants);
            seed.AddRange(rows);
            seed.InventoryItems.AddRange(variants.Select(variant => NewInventory(tenant, variant, 3m)));
            seed.ChannelOffers.AddRange(variants.Select(variant => NewOffer(tenant, shopify, variant)));
            seed.ChannelListingProfiles.Add(profile);
            seed.Categories.Add(category);
            seed.ReferenceSnapshots.Add(productTypes);
            seed.ReferenceItems.Add(new ReferenceItem { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = shopify.Id, SnapshotId = productTypes.Id, ResourceType = "CATEGORIES", ExternalId = "Kadın Bluz", Name = "Kadın Bluz", NormalizedName = "KADIN BLUZ", Path = "Kadın Bluz", IsLeaf = true, IsActive = true, PayloadHash = "payload-kadin-bluz" });
            seed.CategoryMappings.Add(new CategoryMapping { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = shopify.Id, SnapshotId = productTypes.Id, LocalId = category.Id, ExternalId = "Kadın Bluz", Status = "VERIFIED", VerifiedAt = DateTimeOffset.UtcNow, Version = 1 });
            await seed.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        var draft = await new ShopifyProductPublicationComposer(db, new ConfigurationBuilder().Build()).BuildAsync(tenant.Id, brown.Id, shopify.Id, CancellationToken.None);

        Assert.True(draft.Succeeded, draft.Error?.Message);
        Assert.Equal([brownL.Id, brownXl.Id], draft.Value!.Variants.Select(variant => variant.VariantId));
        using var payload = System.Text.Json.JsonDocument.Parse(draft.Value.PayloadJson);
        var root = payload.RootElement;
        Assert.StartsWith($"{tenant.Code}-model-", root.GetProperty("handle").GetString(), StringComparison.Ordinal);
        Assert.Equal(tenant.DisplayName, root.GetProperty("vendor").GetString());
        Assert.Equal(["FAM-S-L", "FAM-S-XL", "FAM-K-L", "FAM-K-XL"], root.GetProperty("variants").EnumerateArray().Select(variant => variant.GetProperty("sku").GetString()));
        var options = root.GetProperty("productOptions").EnumerateArray().ToArray();
        // The panel sorts Beden first; Shopify gets Renk first so its admin groups the variant list by colour.
        // The product type is the one the panel category is mapped to on this store (owner decision 14 Nov 2026).
        Assert.Equal("Kadın Bluz", root.GetProperty("productType").GetString());
        Assert.Equal(["Renk", "Beden"], options.Select(option => option.GetProperty("name").GetString()));
        Assert.Equal([1, 2], options.Select(option => option.GetProperty("position").GetInt32()));
        Assert.Equal(["Siyah", "Kahverengi"], options[0].GetProperty("values").EnumerateArray().Select(value => value.GetProperty("name").GetString()));
        Assert.Equal("https://cdn.example.com/Kahverengi.jpg", root.GetProperty("variants")[2].GetProperty("file").GetProperty("originalSource").GetString());
        Assert.Equal(2, root.GetProperty("files").GetArrayLength());
        var metafields = root.GetProperty("metafields").EnumerateArray().ToDictionary(item => item.GetProperty("key").GetString()!, item => item.GetProperty("value").GetString());
        Assert.Equal(black.Id.ToString("D"), metafields["ravencia_product_id"]);
        Assert.StartsWith("model:", metafields["ravencia_family_key"], StringComparison.Ordinal);
        Assert.Equal(draft.Value.PayloadHash, metafields["payload_hash"]);
    }

    // A PTT AVM model family of two colour cards (Siyah, Kahverengi) with two sizes each, ready to send but without a
    // PTT AVM price: the price comes from the cards' Trendyol offers, as in a bulk publication.
    // The connection's "Manuel Dış Yazmalar" switch (MANUAL_WRITE) is on unless the test says otherwise. Without
    // `tradedElsewhere` no marketplace has priced the cards and their model has no VAT rate: they hold a general price (499, list 599).
    private async Task<(Tenant Tenant, PlatformConnection PttAvm, Product Black, Product Brown, ProductVariant[] Variants)> SeedPttAvmFamilyAsync(string code, bool manualWritesEnabled = true, bool tradedElsewhere = true)
    {
        var tenant = NewTenant(code);
        var pttAvm = NewConnection(tenant, "PTTAVM", writesEnabled: true);
        var trendyol = NewConnection(tenant, "TRENDYOL");
        var now = DateTimeOffset.UtcNow;
        var category = new Category { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Name = "Bluz", NormalizedName = "BLUZ", Path = "Bluz", IsLeaf = true, IsActive = true, CreatedAt = now, UpdatedAt = now, Version = 1 };
        var snapshot = new ReferenceSnapshot { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = pttAvm.Id, ResourceType = "CATEGORIES", ScopeExternalId = "", SourceVersion = "categories-v1", ContentHash = "hash-categories-v1", FetchedAt = now, IsCurrent = true, ItemCount = 1 };
        var leaf = new ReferenceItem { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = pttAvm.Id, SnapshotId = snapshot.Id, ResourceType = "CATEGORIES", ExternalId = "1632", Name = "Bluz", NormalizedName = "BLUZ", Path = "Bluz", PayloadHash = "h", IsActive = true, IsLeaf = true };
        var mapping = new CategoryMapping { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = pttAvm.Id, SnapshotId = snapshot.Id, LocalId = category.Id, ExternalId = "1632", Status = "VERIFIED", VerifiedAt = now, Version = 1 };
        var rows = new List<object>();
        var variants = new List<ProductVariant>();
        Product Card(string colour, string prefix, DateTimeOffset createdAt)
        {
            var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "Yonca Bluz", Description = "Penye bluz", VatRate = tradedElsewhere ? 20m : null, VatInclusion = tradedElsewhere ? "INCLUDED" : null, CategoryId = category.Id, Status = ProductStatus.Active, CreatedAt = createdAt, UpdatedAt = createdAt, DefaultSalePrice = tradedElsewhere ? null : 499m, DefaultListPrice = tradedElsewhere ? null : 599m };
            foreach (var (size, index) in new[] { ("L", 0), ("XL", 1) })
            {
                var sku = $"{prefix}-{size}-{Guid.NewGuid():N}"[..20];
                var barcode = $"mz053{prefix.ToLowerInvariant()}{size.ToLowerInvariant()}";
                variants.Add(new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = sku, SkuNormalized = sku.ToUpperInvariant(), Barcode = barcode, BarcodeNormalized = barcode.ToUpperInvariant(), ModelCode = "MZ053TCD", OptionSignature = $"Renk: {colour} | Beden: {size}", Desi = 1m, SortOrder = index, CreatedAt = createdAt, UpdatedAt = createdAt });
            }
            var asset = new FileAsset { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Classification = "PRODUCT_MEDIA_URL", RelativePath = $"https://cdn.example.com/{colour}.jpg", MimeType = "image/jpeg", Sha256 = Guid.NewGuid().ToString("N"), Status = "ACTIVE", CreatedAt = createdAt };
            rows.AddRange([asset, new ProductMedia { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, FileAssetId = asset.Id, MediaRole = "GALLERY", SortOrder = 0, Status = "ACTIVE" }]);
            return product;
        }
        var black = Card("Siyah", "SYH", now.AddMinutes(-5));
        var brown = Card("Kahverengi", "KHV", now);
        await using var seed = fixture.CreateContext();
        seed.Tenants.Add(tenant);
        seed.PlatformConnections.AddRange(pttAvm, trendyol);
        seed.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = pttAvm.Id, ResourceType = MarketplaceExternalWritePolicies.Manual, IntervalSeconds = 0, Enabled = manualWritesEnabled, Version = 1 });
        seed.Categories.Add(category);
        seed.ReferenceSnapshots.Add(snapshot);
        seed.ReferenceItems.Add(leaf);
        seed.CategoryMappings.Add(mapping);
        seed.Products.AddRange(black, brown);
        seed.ProductVariants.AddRange(variants);
        seed.AddRange(rows);
        seed.InventoryItems.AddRange(variants.Select(variant => NewInventory(tenant, variant, 3m)));
        if (tradedElsewhere) seed.ChannelOffers.AddRange(variants.Select(variant => NewOffer(tenant, trendyol, variant)));
        await seed.SaveChangesAsync();
        return (tenant, pttAvm, black, brown, [.. variants]);
    }

    private CatalogService NewCatalogService(AppDbContext db) =>
        CatalogServiceGraph.Create(db, null!, WritesOnConfiguration(), fixture.TimeProvider, new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()));

    // Live 2026-10-29: a bulk publication of MZ053TCD's eight colour cards to PTT AVM priced and queued one card at a
    // time; the family request needs every card's PTT AVM price, so seven cards were refused (CHANNEL_OFFER_REQUIRED)
    // and only the last went out, carrying all 24 variants. Every card is now priced first, and every card is queued.
    [PostgreSqlFact]
    public async Task BulkPublication_QueuesEveryColourCardOfAPttAvmFamily()
    {
        var (tenant, pttAvm, black, brown, variants) = await SeedPttAvmFamilyAsync("pttavm-bulk-family");

        await using var db = fixture.CreateContext();
        var result = await NewCatalogService(db).EnqueueBulkPublicationAsync(tenant.Id, Guid.CreateVersion7(), new BulkPublicationCommand([black.Id, brown.Id], [pttAvm.Id]), $"bulk-{Guid.NewGuid():N}", "trace", CancellationToken.None);

        Assert.True(result.Succeeded, result.Error?.Message);
        Assert.Empty(result.Value!.Failed);
        Assert.Equal(2, result.Value.Queued);
        var jobs = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.JobType == MarketplaceJobTypes.ProductCreate).ToListAsync();
        Assert.Equal(2, jobs.Count);
        Assert.Contains(jobs, job => job.JobDedupKey.StartsWith($"product-create:{pttAvm.Id:N}:{black.Id:N}:", StringComparison.Ordinal));
        Assert.Contains(jobs, job => job.JobDedupKey.StartsWith($"product-create:{pttAvm.Id:N}:{brown.Id:N}:", StringComparison.Ordinal));
        // Every card records its own variants on PTT AVM; the request of each carries the whole family.
        var listed = await db.ChannelListingVariants.AsNoTracking().Where(x => x.TenantId == tenant.Id).Select(x => x.VariantId).ToListAsync();
        Assert.Equal(variants.Select(x => x.Id).Order(), listed.Order());
        Assert.All(jobs, job => Assert.Equal(4, PttAvmProductPayloadRules.Read(PttAvmFamilySend.Read(job.PayloadJson)!.PayloadJson, out _)!.Variants!.Count));
    }

    // B01: the run clears the tracked rows between cards; its idempotency record was lost with them and its repeat was answered
    // "çakışma". The record is finished now: the same key answers with the result and queues nothing more.
    [PostgreSqlFact]
    public async Task BulkPublication_SentAgainWithItsKeyAnswersWithItsResultAndQueuesNothingMore()
    {
        const string path = "/api/v1/products/bulk-publication-jobs";
        var (tenant, pttAvm, black, brown, _) = await SeedPttAvmFamilyAsync("pttavm-bulk-again");
        var runs = 0;
        async Task<IdempotencyTargetKit.Answer> SendAsync()
        {
            await using var db = fixture.CreateContext();
            return await IdempotencyTargetKit.SendAsync(db, tenant.Id, path, "K1", async http =>
            {
                runs++;
                var result = await NewCatalogService(db).EnqueueBulkPublicationAsync(tenant.Id, IdempotencyTargetKit.UserId, new BulkPublicationCommand([black.Id, brown.Id], [pttAvm.Id]), "K1", "trace", CancellationToken.None);
                await Microsoft.AspNetCore.Http.HttpResponseJsonExtensions.WriteAsJsonAsync(http.Response, result.Value);
            });
        }
        async Task<int> JobsAsync() { await using var db = fixture.CreateContext(); return await db.IntegrationJobs.CountAsync(x => x.TenantId == tenant.Id && x.JobType == MarketplaceJobTypes.ProductCreate); }

        var first = await SendAsync();
        Assert.Equal((200, 2), (first.Status, await JobsAsync()));
        Assert.Equal(("COMPLETED", 200, true), await IdempotencyTargetKit.RecordAsync(tenant.Id, path));
        var again = await SendAsync();
        Assert.Equal((200, first.Body, 1, 2), (again.Status, again.Body, runs, await JobsAsync()));
    }

    // With PTT AVM's "Manuel Dış Yazmalar" switch off, a bulk publication queues nothing for PTT AVM and says why.
    [PostgreSqlFact]
    public async Task BulkPublication_ToPttAvmIsRefusedWhileItsManualWriteSwitchIsOff()
    {
        var (tenant, pttAvm, black, brown, _) = await SeedPttAvmFamilyAsync("pttavm-bulk-manual-off", manualWritesEnabled: false);

        await using var db = fixture.CreateContext();
        var result = await NewCatalogService(db).EnqueueBulkPublicationAsync(tenant.Id, Guid.CreateVersion7(), new BulkPublicationCommand([black.Id, brown.Id], [pttAvm.Id]), $"bulk-{Guid.NewGuid():N}", "trace", CancellationToken.None);

        Assert.True(result.Succeeded, result.Error?.Message);
        Assert.Equal(0, result.Value!.Queued);
        Assert.NotEmpty(result.Value.Failed);
        Assert.All(result.Value.Failed, failure =>
        {
            Assert.Equal(PttAvmManualWritePolicy.DisabledCode, failure.Code);
            Assert.Equal(PttAvmManualWritePolicy.DisabledMessage, failure.Message);
        });
        Assert.False(await db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == tenant.Id && x.JobType == MarketplaceJobTypes.ProductCreate));
    }

    // PTT AVM sends the family as one product, so a selected card goes with its family's other cards, as in the editor.
    [PostgreSqlFact]
    public async Task BulkPublication_OfOneCardOfAPttAvmFamilyQueuesTheWholeFamily()
    {
        var (tenant, pttAvm, black, brown, _) = await SeedPttAvmFamilyAsync("pttavm-bulk-one-card");

        await using var db = fixture.CreateContext();
        var result = await NewCatalogService(db).EnqueueBulkPublicationAsync(tenant.Id, Guid.CreateVersion7(), new BulkPublicationCommand([brown.Id], [pttAvm.Id]), $"bulk-{Guid.NewGuid():N}", "trace", CancellationToken.None);

        Assert.True(result.Succeeded, result.Error?.Message);
        Assert.Empty(result.Value!.Failed);
        Assert.Equal(2, result.Value.Queued);
        var profiles = await db.ChannelListingProfiles.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.ConnectionId == pttAvm.Id).ToListAsync();
        Assert.Equal(new[] { black.Id, brown.Id }.Order(), profiles.Select(x => x.ProductId).Order());
        Assert.All(profiles, profile => Assert.Equal("QUEUED", profile.ActualStatus));
    }

    // Live 2026-10-30: MZ036YNC and MZ050YNC held a general price (1099) but no marketplace had priced them, so no offer
    // carried a VAT and the bulk send refused both on all six marketplaces ("genel fiyat veya KDV bilgisi yok") while the
    // editor sent them with its KDV Oranı. The VAT now comes from the product card: without one the refusal says to set
    // it on the card (a VatRate an older caller still sends is ignored); with the card's KDV Oranı and KDV Dahil mi they
    // go out at the general price with that VAT.
    [PostgreSqlFact]
    public async Task BulkPublication_OfCardsPricedNowhereUsesTheProductCardsVat()
    {
        var (tenant, pttAvm, black, brown, variants) = await SeedPttAvmFamilyAsync("pttavm-bulk-unpriced", tradedElsewhere: false);

        await using var db = fixture.CreateContext();
        var refused = await NewCatalogService(db).EnqueueBulkPublicationAsync(tenant.Id, Guid.CreateVersion7(), new BulkPublicationCommand([black.Id, brown.Id], [pttAvm.Id], VatRate: 10m), $"bulk-{Guid.NewGuid():N}", "trace", CancellationToken.None);
        Assert.True(refused.Succeeded, refused.Error?.Message);
        Assert.Equal(0, refused.Value!.Queued);
        Assert.Equal(2, refused.Value.Failed.Count);
        Assert.All(refused.Value.Failed, failure => Assert.Equal(("VAT_RATE_REQUIRED", "Ürün kartında KDV oranı yok; ürünü açıp KDV Oranı seçip kaydedin."), (failure.Code, failure.Message)));
        Assert.False(await db.ChannelOffers.AsNoTracking().AnyAsync(x => x.TenantId == tenant.Id));

        // KATALOG-14 phase D5b: the VAT is the model's (the readers read the model).
        await db.ProductModels.Where(x => x.TenantId == tenant.Id).ExecuteUpdateAsync(x => x.SetProperty(p => p.VatRate, 10m).SetProperty(p => p.VatInclusion, "EXCLUDED"));
        db.ChangeTracker.Clear();
        var result = await NewCatalogService(db).EnqueueBulkPublicationAsync(tenant.Id, Guid.CreateVersion7(), new BulkPublicationCommand([black.Id, brown.Id], [pttAvm.Id]), $"bulk-{Guid.NewGuid():N}", "trace", CancellationToken.None);
        Assert.True(result.Succeeded, result.Error?.Message);
        Assert.Empty(result.Value!.Failed);
        Assert.Equal(2, result.Value.Queued);
        var offers = await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToListAsync();
        Assert.Equal(variants.Select(x => x.Id).Order(), offers.Select(x => x.VariantId).Order());
        Assert.All(offers, offer => Assert.Equal((pttAvm.Id, 499m, 599m, 10m, "EXCLUDED", "TRY"), (offer.ConnectionId, offer.SalePrice, offer.ListPrice, offer.VatRate, offer.VatInclusion, offer.Currency)));
    }

    // The cards' Trendyol offers hold 20 % but the model none: theirs is not taken, nothing is opened or sent.
    [PostgreSqlFact]
    public async Task BulkPublication_NeverTakesTheVatOfASiblingOffer()
    {
        var (tenant, pttAvm, black, brown, _) = await SeedPttAvmFamilyAsync("pttavm-bulk-sibling-vat");
        await using (var setup = fixture.CreateContext())
        {
            await setup.ProductModels.Where(x => x.TenantId == tenant.Id).ExecuteUpdateAsync(x => x.SetProperty(p => p.VatRate, (decimal?)null));
        }

        await using var db = fixture.CreateContext();
        var result = await NewCatalogService(db).EnqueueBulkPublicationAsync(tenant.Id, Guid.CreateVersion7(), new BulkPublicationCommand([black.Id, brown.Id], [pttAvm.Id]), $"bulk-{Guid.NewGuid():N}", "trace", CancellationToken.None);

        Assert.True(result.Succeeded, result.Error?.Message);
        Assert.Equal(0, result.Value!.Queued);
        Assert.All(result.Value.Failed, failure => Assert.Equal("VAT_RATE_REQUIRED", failure.Code));
        Assert.Equal(2, result.Value.Failed.Count);
        Assert.False(await db.ChannelOffers.AsNoTracking().AnyAsync(x => x.TenantId == tenant.Id && x.ConnectionId == pttAvm.Id));
    }

    // The product card's KDV Oranı comes before the VAT of the card's offer on another marketplace (Trendyol, 20%), and
    // that existing offer is left as it was.
    [PostgreSqlFact]
    public async Task BulkPublication_PrefersTheProductCardsVatOverAnotherMarketplacesOffer()
    {
        var (tenant, pttAvm, black, brown, variants) = await SeedPttAvmFamilyAsync("pttavm-bulk-card-vat");
        await using (var setup = fixture.CreateContext())
        {
            // KATALOG-14 phase D5b: the VAT is the model's (the readers read the model).
            await setup.ProductModels.Where(x => x.TenantId == tenant.Id).ExecuteUpdateAsync(x => x.SetProperty(p => p.VatRate, 10m).SetProperty(p => p.VatInclusion, "INCLUDED"));
        }

        await using var db = fixture.CreateContext();
        var result = await NewCatalogService(db).EnqueueBulkPublicationAsync(tenant.Id, Guid.CreateVersion7(), new BulkPublicationCommand([black.Id, brown.Id], [pttAvm.Id]), $"bulk-{Guid.NewGuid():N}", "trace", CancellationToken.None);

        Assert.True(result.Succeeded, result.Error?.Message);
        Assert.Empty(result.Value!.Failed);
        var offers = await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToListAsync();
        Assert.All(offers.Where(x => x.ConnectionId == pttAvm.Id), offer => Assert.Equal((10m, "INCLUDED", 120m, 150m), (offer.VatRate, offer.VatInclusion, offer.SalePrice, offer.ListPrice)));
        Assert.Equal(variants.Length, offers.Count(x => x.ConnectionId == pttAvm.Id));
        Assert.All(offers.Where(x => x.ConnectionId != pttAvm.Id), offer => Assert.Equal(20m, offer.VatRate));
    }

    // Quick edit "Panel Ana Fiyatı": the variant's own price changes (and the card price of a single-variant card), the
    // product version moves so an open editor cannot save the old price back, an audit row is written, and nothing is
    // queued for a marketplace. A stale version, a zero sale price, list < sale and three decimals are refused.
    [PostgreSqlFact]
    public async Task VariantDefaultPrices_ChangeOnlyThePanelPrice()
    {
        var tenant = NewTenant("variant-default-price");
        var other = NewTenant("variant-default-price-other");
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.AddRange(tenant, other);
            await seed.SaveChangesAsync();
        }
        await using var db = fixture.CreateContext();
        var service = NewCatalogService(db);
        var userId = Guid.CreateVersion7();
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var multi = await service.CreateProductAsync(tenant.Id, new CreateProductCommand("Ana Fiyat Bluz", "Açıklama", null, null, [new CreateVariantCommand($"AF-S-{suffix}", null, null, DefaultListPrice: 200m, DefaultSalePrice: 150m), new CreateVariantCommand($"AF-M-{suffix}", null, null, DefaultListPrice: 200m, DefaultSalePrice: 150m)], DefaultListPrice: 200m, DefaultSalePrice: 150m, VatRate: 10m, VatInclusion: "INCLUDED"), CancellationToken.None);
        Assert.True(multi.Succeeded, multi.Error?.Message);
        var single = await service.CreateProductAsync(tenant.Id, new CreateProductCommand("Ana Fiyat Tek", "Açıklama", null, null, [new CreateVariantCommand($"AF-T-{suffix}", null, null, DefaultListPrice: 90m, DefaultSalePrice: 80m)], DefaultListPrice: 90m, DefaultSalePrice: 80m, VatRate: 10m, VatInclusion: "INCLUDED"), CancellationToken.None);
        Assert.True(single.Succeeded, single.Error?.Message);
        var target = multi.Value!.Variants[0];
        var sibling = multi.Value.Variants[1];
        db.ChangeTracker.Clear();

        Assert.Equal(422, (await service.UpdateVariantDefaultPricesAsync(tenant.Id, userId, target.Id, target.Version, new(100m, 0m), "c", CancellationToken.None)).Error!.Status);
        Assert.Equal(422, (await service.UpdateVariantDefaultPricesAsync(tenant.Id, userId, target.Id, target.Version, new(100m, 120m), "c", CancellationToken.None)).Error!.Status);
        Assert.Equal(422, (await service.UpdateVariantDefaultPricesAsync(tenant.Id, userId, target.Id, target.Version, new(100.005m, 90m), "c", CancellationToken.None)).Error!.Status);
        Assert.Equal(404, (await service.UpdateVariantDefaultPricesAsync(other.Id, userId, target.Id, target.Version, new(100m, 90m), "c", CancellationToken.None)).Error!.Status);
        Assert.Equal(412, (await service.UpdateVariantDefaultPricesAsync(tenant.Id, userId, target.Id, target.Version + 1, new(100m, 90m), "c", CancellationToken.None)).Error!.Status);

        var changed = await service.UpdateVariantDefaultPricesAsync(tenant.Id, userId, target.Id, target.Version, new(250m, 199.9m, "Hızlı düzenleme"), "corr-1", CancellationToken.None);
        Assert.True(changed.Succeeded, changed.Error?.Message);
        Assert.Equal((250m, 199.9m, target.Version + 1), (changed.Value!.DefaultListPrice, changed.Value.DefaultSalePrice, changed.Value.Version));
        db.ChangeTracker.Clear();
        var storedProduct = await db.Products.AsNoTracking().SingleAsync(x => x.Id == multi.Value.Id);
        Assert.Equal((200m, 150m), (storedProduct.DefaultListPrice, storedProduct.DefaultSalePrice));
        Assert.True(storedProduct.Version > multi.Value.Version);
        Assert.Equal(changed.Value.ProductVersion, storedProduct.Version);
        var storedSibling = await db.ProductVariants.AsNoTracking().SingleAsync(x => x.Id == sibling.Id);
        Assert.Equal((200m, 150m, sibling.Version), (storedSibling.DefaultListPrice, storedSibling.DefaultSalePrice, storedSibling.Version));
        var stale = await service.UpdateProductAsync(tenant.Id, multi.Value.Id, multi.Value.Version, new UpdateProductCommand("Ana Fiyat Bluz", "Açıklama", null, null), CancellationToken.None);
        Assert.Equal(412, stale.Error!.Status);
        var audit = await db.AuditLogs.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.TargetId == target.Id.ToString("D"));
        Assert.Equal(("VARIANT_DEFAULT_PRICE_CHANGED", userId, "corr-1"), (audit.Action, audit.ActorUserId, audit.CorrelationId));
        Assert.Contains("199.90", audit.Reason);

        var singleVariant = single.Value!.Variants[0];
        var singleChanged = await service.UpdateVariantDefaultPricesAsync(tenant.Id, userId, singleVariant.Id, singleVariant.Version, new(95m, 85m), "corr-2", CancellationToken.None);
        Assert.True(singleChanged.Succeeded, singleChanged.Error?.Message);
        db.ChangeTracker.Clear();
        var singleProduct = await db.Products.AsNoTracking().SingleAsync(x => x.Id == single.Value.Id);
        Assert.Equal((95m, 85m), (singleProduct.DefaultListPrice, singleProduct.DefaultSalePrice));

        Assert.False(await db.ChannelOffers.AnyAsync(x => x.TenantId == tenant.Id));
        Assert.False(await db.IntegrationJobs.AnyAsync(x => x.TenantId == tenant.Id));
    }

    // The editor saves KDV Oranı and KDV Dahil mi on the product card; an update that leaves them out keeps them, and a
    // rate outside 0-100 is refused.
    [PostgreSqlFact]
    public async Task Product_CarriesItsVatThroughCreateAndUpdate()
    {
        var tenant = NewTenant("product-card-vat");
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            await seed.SaveChangesAsync();
        }
        await using var db = fixture.CreateContext();
        var service = NewCatalogService(db);
        var sku = $"VAT-{Guid.NewGuid():N}"[..16];

        var refused = await service.CreateProductAsync(tenant.Id, new CreateProductCommand("KDV Bluz", "Açıklama", null, null, [new CreateVariantCommand(sku, null, null)], VatRate: 120m, VatInclusion: "INCLUDED"), CancellationToken.None);
        Assert.False(refused.Succeeded);

        // KDV Oranı and KDV Dahil mi are required on a new card.
        var withoutRate = await service.CreateProductAsync(tenant.Id, new CreateProductCommand("KDV Bluz", "Açıklama", null, null, [new CreateVariantCommand(sku, null, null)], VatInclusion: "INCLUDED"), CancellationToken.None);
        Assert.Equal((422, "KDV oranı zorunludur."), (withoutRate.Error!.Status, withoutRate.Error.FieldErrors!["vatRate"][0]));
        var withoutInclusion = await service.CreateProductAsync(tenant.Id, new CreateProductCommand("KDV Bluz", "Açıklama", null, null, [new CreateVariantCommand(sku, null, null)], VatRate: 10m), CancellationToken.None);
        Assert.Equal(422, withoutInclusion.Error!.Status);
        Assert.True(withoutInclusion.Error.FieldErrors!.ContainsKey("vatInclusion"));

        var created = await service.CreateProductAsync(tenant.Id, new CreateProductCommand("KDV Bluz", "Açıklama", null, null, [new CreateVariantCommand(sku, null, null)], VatRate: 20m, VatInclusion: "excluded"), CancellationToken.None);
        Assert.True(created.Succeeded, created.Error?.Message);
        Assert.Equal((20m, "EXCLUDED"), (created.Value!.VatRate, created.Value.VatInclusion));

        db.ChangeTracker.Clear();
        var kept = await service.UpdateProductAsync(tenant.Id, created.Value.Id, created.Value.Version, new UpdateProductCommand("KDV Bluz", "Açıklama", null, null), CancellationToken.None);
        Assert.True(kept.Succeeded, kept.Error?.Message);
        Assert.Equal((20m, "EXCLUDED"), (kept.Value!.VatRate, kept.Value.VatInclusion));

        db.ChangeTracker.Clear();
        var changed = await service.UpdateProductAsync(tenant.Id, created.Value.Id, kept.Value.Version, new UpdateProductCommand("KDV Bluz", "Açıklama", null, null, VatRate: 10m, VatInclusion: "INCLUDED"), CancellationToken.None);
        Assert.True(changed.Succeeded, changed.Error?.Message);
        Assert.Equal((10m, "INCLUDED"), (changed.Value!.VatRate, changed.Value.VatInclusion));

        // A draft with no VAT cannot go on sale until one is chosen; then it keeps it. The VAT is
        // its model's (KATALOG-14 phase D5 B2: the card's copy column is not read), so the model's is the unknown one.
        db.ChangeTracker.Clear();
        await db.ProductModels.Where(x => x.Id == db.Products.Where(p => p.Id == created.Value.Id).Select(p => p.FamilyId).Single())
            .ExecuteUpdateAsync(x => x.SetProperty(m => m.VatRate, (decimal?)null).SetProperty(m => m.VatInclusion, (string?)null));
        var unknown = await db.Products.AsNoTracking().SingleAsync(x => x.Id == created.Value.Id);
        var blocked = await service.UpdateProductAsync(tenant.Id, unknown.Id, unknown.Version, new UpdateProductCommand("KDV Bluz", "Açıklama", null, null), CancellationToken.None);
        Assert.Equal((422, "KDV oranı zorunludur."), (blocked.Error!.Status, blocked.Error.FieldErrors!["vatRate"][0]));
        db.ChangeTracker.Clear();
        var noInclusion = await service.UpdateProductAsync(tenant.Id, unknown.Id, unknown.Version, new UpdateProductCommand("KDV Bluz", "Açıklama", null, null, VatRate: 20m), CancellationToken.None);
        Assert.True(noInclusion.Error!.FieldErrors!.ContainsKey("vatInclusion"));
        db.ChangeTracker.Clear();
        var chosen = await service.UpdateProductAsync(tenant.Id, unknown.Id, unknown.Version, new UpdateProductCommand("KDV Bluz", "Açıklama", null, null, VatRate: 1m, VatInclusion: "INCLUDED"), CancellationToken.None);
        Assert.True(chosen.Succeeded, chosen.Error?.Message);
        Assert.Equal((1m, "INCLUDED"), (chosen.Value!.VatRate, chosen.Value.VatInclusion));
    }

    // Owner (17 Nov 2026, "farklı markalar aynı model kodunu kullanabiliyor"): a model is its brand and its code. "Yeni Ürün"
    // of Lavian with a code Ravencia holds is opened as Lavian's own model; the same brand and code is still refused.
    [PostgreSqlFact]
    public async Task NewProduct_WithACodeAnotherBrandHolds_IsOpened_TheSameBrandIsStillRefused()
    {
        var tenant = NewTenant("model-code-brand");
        var now = DateTimeOffset.UtcNow;
        var ravencia = new Brand { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Name = "Ravencia", NormalizedName = "RAVENCIA", IsActive = true, CreatedAt = now, UpdatedAt = now, Version = 1 };
        var lavian = new Brand { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Name = "Lavian", NormalizedName = "LAVIAN", IsActive = true, CreatedAt = now, UpdatedAt = now, Version = 1 };
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.Brands.AddRange(ravencia, lavian);
            await seed.SaveChangesAsync();
        }
        await using var db = fixture.CreateContext();
        var service = NewCatalogService(db);
        var suffix = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var code = $"KENE{suffix}";

        var held = await service.CreateProductAsync(tenant.Id, new CreateProductCommand("Kadın Kot Etek", "Açıklama", ravencia.Id, null, [new CreateVariantCommand($"{code}-R1", null, code)], VatRate: 10m, VatInclusion: "INCLUDED"), CancellationToken.None);
        Assert.True(held.Succeeded, held.Error?.Message);
        db.ChangeTracker.Clear();
        var other = await service.CreateProductAsync(tenant.Id, new CreateProductCommand("Kadın Mavi Kot Etek", "Açıklama", lavian.Id, null, [new CreateVariantCommand($"{code}-L1", null, code)], VatRate: 10m, VatInclusion: "INCLUDED"), CancellationToken.None);
        Assert.True(other.Succeeded, other.Error?.Message);
        db.ChangeTracker.Clear();
        var same = await service.CreateProductAsync(tenant.Id, new CreateProductCommand("Kadın Siyah Kot Etek", "Açıklama", ravencia.Id, null, [new CreateVariantCommand($"{code}-R2", null, code)], VatRate: 10m, VatInclusion: "INCLUDED"), CancellationToken.None);
        Assert.Equal((409, ModelCodeUniquenessPolicy.ConflictCode), (same.Error!.Status, same.Error.Code));

        var models = await db.ProductModels.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToListAsync();
        Assert.Equal(2, models.Count);
        Assert.Equal(new Guid?[] { ravencia.Id, lavian.Id }.Order(), models.Select(x => x.BrandId).Order());
        Assert.All(models, model => Assert.Equal(code, model.ModelCodeKey));
        Assert.Null(await ModelCodeOwnership.FindAsync(db, tenant.Id, null, [code], CancellationToken.None));
        Assert.Equal(held.Value!.Id, (await ModelCodeOwnership.FindAsync(db, tenant.Id, ravencia.Id, [code], CancellationToken.None))?.ProductId);
    }

    // A model code belongs to one product: "Yeni Ürün" (a draft too) may not take one the catalog holds, whatever its case
    // or separators; the holder's editor (an update adding a colour), a colour card an import wrote next to it and a card
    // without a model code are not stopped.
    [PostgreSqlFact]
    public async Task NewProduct_WithAModelCodeTheCatalogHolds_IsRefused_FamilySaveImportAndUpdateAreNot()
    {
        var tenant = NewTenant("model-code-unique");
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            await seed.SaveChangesAsync();
        }
        await using var db = fixture.CreateContext();
        var service = NewCatalogService(db);
        var suffix = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var modelCode = $"MZ{suffix}-CD";

        var created = await service.CreateProductAsync(tenant.Id, new CreateProductCommand("Kadın Bluz Siyah", "Açıklama", null, null, [new CreateVariantCommand($"{modelCode}-01", null, modelCode)], VatRate: 10m, VatInclusion: "INCLUDED"), CancellationToken.None);
        Assert.True(created.Succeeded, created.Error?.Message);

        // The same code in another spelling: refused with the holder's name, before the stock codes are looked at.
        db.ChangeTracker.Clear();
        var second = await service.CreateProductAsync(tenant.Id, new CreateProductCommand("Kadın Bluz Beyaz", "Açıklama", null, null, [new CreateVariantCommand($"{modelCode}-01", null, $" mz{suffix.ToLowerInvariant()} cd ")], VatRate: 10m, VatInclusion: "INCLUDED"), CancellationToken.None);
        Assert.Equal((409, ModelCodeUniquenessPolicy.ConflictCode), (second.Error!.Status, second.Error.Code));
        Assert.Equal(ModelCodeUniquenessPolicy.Message("Kadın Bluz Siyah"), second.Error.Message);
        Assert.Equal(ModelCodeUniquenessPolicy.Message("Kadın Bluz Siyah"), second.Error.FieldErrors![ModelCodeUniquenessPolicy.Field][0]);

        // Taslak Olarak Kaydet follows the same rule; a draft without a model code is free.
        db.ChangeTracker.Clear();
        var draft = await service.CreateProductAsync(tenant.Id, new CreateProductCommand("Taslak", "", null, null, [new CreateVariantCommand($"{modelCode}-90", null, modelCode.ToLowerInvariant())], Status: "DRAFT"), CancellationToken.None);
        Assert.Equal(ModelCodeUniquenessPolicy.ConflictCode, draft.Error!.Code);
        db.ChangeTracker.Clear();
        var noModelCode = await service.CreateProductAsync(tenant.Id, new CreateProductCommand("Taslak", "", null, null, [new CreateVariantCommand($"NOMC-{suffix}", null, "  ")], Status: "DRAFT"), CancellationToken.None);
        Assert.True(noModelCode.Succeeded, noModelCode.Error?.Message);
        Assert.Equal(2, await db.Products.CountAsync(x => x.TenantId == tenant.Id));

        // A colour card an import writes next to it (straight to the catalog, not through the create path) is kept.
        var now = DateTimeOffset.UtcNow;
        var importedCard = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "Kadın Bluz Beyaz", Description = "", VatRate = 10m, VatInclusion = "INCLUDED", CreatedAt = now, UpdatedAt = now };
        db.Products.Add(importedCard);
        db.ProductVariants.Add(new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = importedCard.Id, Sku = $"{modelCode}-02", SkuNormalized = $"{modelCode}-02", ModelCode = modelCode, OptionSignature = "Renk: Beyaz", CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();

        // The holder's editor adds a new colour or size with the same model code: an update, never stopped.
        db.ChangeTracker.Clear();
        var familySave = await service.UpdateProductAsync(tenant.Id, created.Value!.Id, created.Value.Version, new UpdateProductCommand("Kadın Bluz Siyah", "Açıklama", null, null, VariantsToCreate: [new CreateVariantCommand($"{modelCode}-03", null, modelCode)], VatRate: 10m, VatInclusion: "INCLUDED"), CancellationToken.None);
        Assert.True(familySave.Succeeded, familySave.Error?.Message);
        Assert.Equal(3, await db.ProductVariants.CountAsync(x => x.TenantId == tenant.Id && x.ModelCode == modelCode));

        // Scan C-9: another product's editor changing its model code to this one would merge the two products (Shopify
        // and PTT AVM send a family as one product): refused. A new code no product holds is saved.
        db.ChangeTracker.Clear();
        var trousers = await service.CreateProductAsync(tenant.Id, new CreateProductCommand("Erkek Pantolon", "Açıklama", null, null, [new CreateVariantCommand($"PN{suffix}-01", null, $"PN{suffix}")], VatRate: 10m, VatInclusion: "INCLUDED"), CancellationToken.None);
        Assert.True(trousers.Succeeded, trousers.Error?.Message);
        var trousersVariant = await db.ProductVariants.AsNoTracking().SingleAsync(x => x.ProductId == trousers.Value!.Id);
        db.ChangeTracker.Clear();
        var merged = await service.UpdateProductAsync(tenant.Id, trousers.Value!.Id, trousers.Value.Version, new UpdateProductCommand("Erkek Pantolon", "Açıklama", null, null,
            VariantUpdates: [new UpdateVariantCommand(trousersVariant.Id, trousersVariant.Sku, null, modelCode.ToLowerInvariant())], VatRate: 10m, VatInclusion: "INCLUDED"), CancellationToken.None);
        Assert.Equal((409, ModelCodeUniquenessPolicy.ChangeConflictCode), (merged.Error!.Status, merged.Error.Code));
        db.ChangeTracker.Clear();
        var renamed = await service.UpdateProductAsync(tenant.Id, trousers.Value.Id, trousers.Value.Version, new UpdateProductCommand("Erkek Pantolon", "Açıklama", null, null,
            VariantUpdates: [new UpdateVariantCommand(trousersVariant.Id, trousersVariant.Sku, null, $"PN{suffix}-YENI")], VatRate: 10m, VatInclusion: "INCLUDED"), CancellationToken.None);
        Assert.True(renamed.Succeeded, renamed.Error?.Message);
    }

    // Live 2026-11-01 (MZ021Y-CD): Varyantları Oluştur on the Mavi card saved the new rows of every colour on the Mavi
    // card. A new row goes to the family card of its own colour, with its options and stock there. Live 2026-11-06
    // (MZ028IH): a colour without a card in a family of several cards (Zümrüt on nine cards) was refused; it now gets its
    // own card in the same save, with the opened card's fields, its title in the new colour and the card Renk attribute
    // set to the new colour. A row repeating one the family holds is refused.
    [PostgreSqlFact]
    public async Task FamilySave_PutsNewRowsOnTheCardOfTheirColour_AndOpensACardForANewColour()
    {
        var tenant = NewTenant("family-colour-cards");
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            await seed.SaveChangesAsync();
        }
        await using var db = fixture.CreateContext();
        var service = NewCatalogService(db);
        var suffix = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var modelCode = $"FC{suffix}";
        static Dictionary<string, string> Options(string color, string size) => new() { ["Renk"] = color, ["Beden"] = size };

        var mavi = await service.CreateProductAsync(tenant.Id, new CreateProductCommand("Bluz Mavi", "Açıklama", null, null, [new CreateVariantCommand($"{modelCode}-M-L", null, modelCode, Options("Mavi", "L"))], VatRate: 10m, VatInclusion: "INCLUDED"), CancellationToken.None);
        Assert.True(mavi.Succeeded, mavi.Error?.Message);
        var now = DateTimeOffset.UtcNow;
        var bordo = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "Bluz Bordo", Description = "", Status = ProductStatus.Active, VatRate = 10m, VatInclusion = "INCLUDED", CreatedAt = now, UpdatedAt = now };
        db.Products.Add(bordo);
        db.ProductVariants.Add(new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = bordo.Id, Sku = $"{modelCode}-B-L", SkuNormalized = $"{modelCode}-B-L", ModelCode = modelCode, OptionSignature = "Renk: Bordo | Beden: L", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now });
        await db.SaveChangesAsync();

        var colorAttribute = await service.CreateAttributeAsync(tenant.Id, new CreateAttributeCommand($"renk-{suffix}", "Renk", "SINGLE_SELECT", "SINGLE", null, [new("Mavi", 0), new("Haki", 1)]), CancellationToken.None);
        var fabricAttribute = await service.CreateAttributeAsync(tenant.Id, new CreateAttributeCommand($"kumas-{suffix}", "Kumaş", "SINGLE_SELECT", "SINGLE", null, [new("Triko", 0)]), CancellationToken.None);
        Assert.True(colorAttribute.Succeeded && fabricAttribute.Succeeded);
        var cardAttributes = new List<ProductAttributeCommand>
        {
            new(colorAttribute.Value!.Id, colorAttribute.Value.Values.Single(x => x.Value == "Mavi").Id, null, null, null, 0),
            new(fabricAttribute.Value!.Id, fabricAttribute.Value.Values.Single().Id, null, null, null, 1)
        };

        // The same colour and size the family holds (another spelling) is not added twice; nothing is written.
        db.ChangeTracker.Clear();
        var duplicate = await service.UpdateProductAsync(tenant.Id, mavi.Value!.Id, mavi.Value.Version, new UpdateProductCommand("Bluz Mavi", "Açıklama", null, null,
            VariantsToCreate: [new CreateVariantCommand($"{modelCode}-B-L2", null, modelCode, Options("BORDO", "l"))], VatRate: 10m, VatInclusion: "INCLUDED"), CancellationToken.None);
        Assert.Equal((422, "VARIANT_OPTIONS_DUPLICATE"), (duplicate.Error!.Status, duplicate.Error.Code));

        // A new colour's rows must carry the family model code, or they would not join the family.
        db.ChangeTracker.Clear();
        var otherCode = await service.UpdateProductAsync(tenant.Id, mavi.Value.Id, mavi.Value.Version, new UpdateProductCommand("Bluz Mavi", "Açıklama", null, null,
            VariantsToCreate: [new CreateVariantCommand($"{modelCode}-H-S", null, "BASKA", Options("Haki", "S"))], VatRate: 10m, VatInclusion: "INCLUDED"), CancellationToken.None);
        Assert.Equal(422, otherCode.Error!.Status);
        db.ChangeTracker.Clear();
        Assert.Equal(2, await db.ProductVariants.CountAsync(x => x.TenantId == tenant.Id));
        Assert.Equal(2, await db.Products.CountAsync(x => x.TenantId == tenant.Id));

        var withNewColour = await service.UpdateProductAsync(tenant.Id, mavi.Value.Id, mavi.Value.Version, new UpdateProductCommand("Bluz Mavi", "Açıklama", null, null, Attributes: cardAttributes,
            VariantsToCreate: [new CreateVariantCommand($"{modelCode}-B-XL", null, modelCode, Options("Bordo", "XL")), new CreateVariantCommand($"{modelCode}-H-L", null, modelCode, Options("Haki", "L"), OnHand: 4m), new CreateVariantCommand($"{modelCode}-H-XL", null, modelCode, Options("haki", "XL"))],
            VatRate: 10m, VatInclusion: "INCLUDED", WarrantyMonths: 6, DeliveryDays: 3, DefaultSalePrice: 500m, DefaultListPrice: 600m), CancellationToken.None);
        Assert.True(withNewColour.Succeeded, withNewColour.Error?.Message);
        db.ChangeTracker.Clear();
        var hakiCard = await EffectiveCatalog.Products(db).SingleAsync(x => x.TenantId == tenant.Id && x.Id != mavi.Value.Id && x.Id != bordo.Id);
        // The opened Mavi card was created as a draft, so the new card takes that status.
        Assert.Equal(("Bluz Haki", "Açıklama", ProductStatus.Draft, 10m, "INCLUDED", 6, 3, 500m, 600m), (hakiCard.Title, hakiCard.Description, hakiCard.Status, hakiCard.VatRate, hakiCard.VatInclusion, hakiCard.WarrantyMonths, hakiCard.DeliveryDays, hakiCard.DefaultSalePrice, hakiCard.DefaultListPrice));
        Assert.Null(hakiCard.TrendyolWebColorValueId);
        var hakiRows = await db.ProductVariants.Where(x => x.TenantId == tenant.Id && x.ProductId == hakiCard.Id).OrderBy(x => x.Sku).ToListAsync();
        Assert.Equal([$"{modelCode}-H-L", $"{modelCode}-H-XL"], hakiRows.Select(x => x.Sku));
        Assert.Equal(4m, (await db.InventoryItems.SingleAsync(x => x.TenantId == tenant.Id && x.VariantId == hakiRows[0].Id)).OnHand);
        Assert.Equal(bordo.Id, (await db.ProductVariants.SingleAsync(x => x.TenantId == tenant.Id && x.Sku == $"{modelCode}-B-XL")).ProductId);
        var hakiOptions = await (from value in db.VariantOptionValues where hakiRows.Select(x => x.Id).Contains(value.VariantId) join option in db.ProductOptions on value.OptionId equals option.Id select option.ProductId).ToListAsync();
        Assert.NotEmpty(hakiOptions);
        Assert.All(hakiOptions, productId => Assert.Equal(hakiCard.Id, productId));
        var hakiAttributes = await db.ProductAttributeAssignments.Where(x => x.TenantId == tenant.Id && x.ProductId == hakiCard.Id && x.VariantId == null).ToListAsync();
        Assert.Equal(colorAttribute.Value.Values.Single(x => x.Value == "Haki").Id, hakiAttributes.Single(x => x.AttributeId == colorAttribute.Value.Id).ValueId);
        Assert.Equal(fabricAttribute.Value.Values.Single().Id, hakiAttributes.Single(x => x.AttributeId == fabricAttribute.Value.Id).ValueId);
        Assert.Contains(withNewColour.Value!.Variants, variant => variant.ProductId == hakiCard.Id);

        var saved = await service.UpdateProductAsync(tenant.Id, mavi.Value.Id, withNewColour.Value.Version, new UpdateProductCommand("Bluz Mavi", "Açıklama", null, null,
            VariantsToCreate: [new CreateVariantCommand($"{modelCode}-B-2XL", null, modelCode, Options("bordo", "2XL"), OnHand: 2m), new CreateVariantCommand($"{modelCode}-M-XL", null, modelCode, Options("Mavi", "XL")), new CreateVariantCommand($"{modelCode}-H-2XL", null, modelCode, Options("Haki", "2XL"))], VatRate: 10m, VatInclusion: "INCLUDED"), CancellationToken.None);
        Assert.True(saved.Succeeded, saved.Error?.Message);
        db.ChangeTracker.Clear();
        Assert.Equal(hakiCard.Id, (await db.ProductVariants.SingleAsync(x => x.TenantId == tenant.Id && x.Sku == $"{modelCode}-H-2XL")).ProductId);
        Assert.Equal(3, await db.Products.CountAsync(x => x.TenantId == tenant.Id));
        db.ChangeTracker.Clear();
        var bordoXl = await db.ProductVariants.SingleAsync(x => x.TenantId == tenant.Id && x.Sku == $"{modelCode}-B-2XL");
        var maviXl = await db.ProductVariants.SingleAsync(x => x.TenantId == tenant.Id && x.Sku == $"{modelCode}-M-XL");
        Assert.Equal((bordo.Id, mavi.Value.Id), (bordoXl.ProductId, maviXl.ProductId));
        Assert.Equal(ProductStatus.Active, bordoXl.Status);
        var bordoXlOption = await (from value in db.VariantOptionValues where value.VariantId == bordoXl.Id join option in db.ProductOptions on value.OptionId equals option.Id select option.ProductId).ToListAsync();
        Assert.All(bordoXlOption, productId => Assert.Equal(bordo.Id, productId));
        Assert.Equal(2m, (await db.InventoryItems.SingleAsync(x => x.TenantId == tenant.Id && x.VariantId == bordoXl.Id)).OnHand);
        Assert.Contains(saved.Value!.Variants, variant => variant.Id == bordoXl.Id && variant.ProductId == bordo.Id);
    }

    // Açılış Stoğu: a new card's and an added variant's first stock is saved with the variant together with its opening
    // ledger row (IMPORT_OPENING from the editor, the user named); no stock writes no row; a negative stock is refused.
    [PostgreSqlFact]
    public async Task NewVariantStock_IsWrittenWithItsOpeningLedgerRow()
    {
        var tenant = NewTenant("opening-stock");
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            await seed.SaveChangesAsync();
        }
        await using var db = fixture.CreateContext();
        var service = NewCatalogService(db);
        var userId = Guid.CreateVersion7();
        var suffix = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();

        var refused = await service.CreateProductAsync(tenant.Id, new CreateProductCommand("Açılış Bluz", "Açıklama", null, null, [new CreateVariantCommand($"AO-X-{suffix}", null, null, OnHand: -1m)], VatRate: 10m, VatInclusion: "INCLUDED"), CancellationToken.None, userId, "opening-refused");
        Assert.Equal(422, refused.Error!.Status);

        db.ChangeTracker.Clear();
        var created = await service.CreateProductAsync(tenant.Id, new CreateProductCommand("Açılış Bluz", "Açıklama", null, null,
            [new CreateVariantCommand($"AO-S-{suffix}", null, null, OnHand: 7m), new CreateVariantCommand($"AO-M-{suffix}", null, null, OnHand: 0m)], VatRate: 10m, VatInclusion: "INCLUDED"), CancellationToken.None, userId, "opening-create");
        Assert.True(created.Succeeded, created.Error?.Message);
        db.ChangeTracker.Clear();
        var added = await service.UpdateProductAsync(tenant.Id, created.Value!.Id, created.Value.Version, new UpdateProductCommand("Açılış Bluz", "Açıklama", null, null,
            VariantsToCreate: [new CreateVariantCommand($"AO-L-{suffix}", null, null, OnHand: 3m)], VatRate: 10m, VatInclusion: "INCLUDED"), CancellationToken.None, userId, "opening-update");
        Assert.True(added.Succeeded, added.Error?.Message);

        var stock = await (from item in db.InventoryItems.AsNoTracking()
                           join variant in db.ProductVariants.AsNoTracking() on item.VariantId equals variant.Id
                           where item.TenantId == tenant.Id
                           select new { variant.Sku, item.Id, item.OnHand, item.Available }).ToDictionaryAsync(x => x.Sku);
        Assert.Equal((7m, 7m), (stock[$"AO-S-{suffix}"].OnHand, stock[$"AO-S-{suffix}"].Available));
        Assert.Equal(0m, stock[$"AO-M-{suffix}"].OnHand);
        Assert.Equal(3m, stock[$"AO-L-{suffix}"].OnHand);
        var ledger = await db.StockLedgerEntries.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToListAsync();
        Assert.Equal(2, ledger.Count);
        Assert.All(ledger, row =>
        {
            Assert.Equal(ProductActivityTypes.ImportOpening, row.MovementType);
            Assert.Equal(OpeningStockLedger.EditorSourceType, row.SourceType);
            Assert.Equal(userId, row.ActorUserId);
            Assert.Equal(ProductActivitySources.Editor, ProductActivityPolicy.LedgerSource(row.MovementType, row.SourceType, row.SourceId));
        });
        Assert.Equal(7m, ledger.Single(x => x.InventoryItemId == stock[$"AO-S-{suffix}"].Id).QuantityDelta);
        Assert.Equal(3m, ledger.Single(x => x.InventoryItemId == stock[$"AO-L-{suffix}"].Id).QuantityDelta);
        Assert.Equal("opening-update", ledger.Single(x => x.InventoryItemId == stock[$"AO-L-{suffix}"].Id).CorrelationId);
    }

    // Taslak Olarak Kaydet: a draft is saved without its KDV, stays a draft without it, goes on sale only with every rule
    // met, is never sent nor flipped by the bulk status change, and a card on sale never goes back to draft.
    [PostgreSqlFact]
    public async Task Draft_IsSavedIncompleteNeverSentAndCompletedOnlyFromItsEditor()
    {
        var tenant = NewTenant("product-draft");
        var now = DateTimeOffset.UtcNow;
        var brand = new Brand { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Name = "Ravencia", NormalizedName = "RAVENCIA", CreatedAt = now, UpdatedAt = now };
        var category = new Category { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Name = "Bluz", NormalizedName = "BLUZ", Path = "Bluz", CreatedAt = now, UpdatedAt = now };
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.Brands.Add(brand);
            seed.Categories.Add(category);
            await seed.SaveChangesAsync();
        }
        await using var db = fixture.CreateContext();
        var service = NewCatalogService(db);
        var sku = $"DRF-{Guid.NewGuid():N}"[..16];

        var draft = await service.CreateProductAsync(tenant.Id, new CreateProductCommand("Taslak Bluz", "", null, null, [new CreateVariantCommand(sku, null, null)], Status: "DRAFT"), CancellationToken.None);
        Assert.True(draft.Succeeded, draft.Error?.Message);
        Assert.Equal("DRAFT", draft.Value!.Status);
        Assert.Null(draft.Value.VatRate);

        // The stock codes stay unique on a draft too.
        var clash = await service.CreateProductAsync(tenant.Id, new CreateProductCommand("Taslak Bluz 2", "", null, null, [new CreateVariantCommand(sku, null, null)], Status: "DRAFT"), CancellationToken.None);
        Assert.Equal("SKU_CONFLICT_REVIEW_REQUIRED", clash.Error!.Code);

        db.ChangeTracker.Clear();
        var kept = await service.UpdateProductAsync(tenant.Id, draft.Value.Id, draft.Value.Version, new UpdateProductCommand("Taslak Bluz", "", null, null, Status: "DRAFT"), CancellationToken.None);
        Assert.True(kept.Succeeded, kept.Error?.Message);
        Assert.Equal("DRAFT", kept.Value!.Status);

        Assert.Equal(ProductDraftPolicy.SendBlockedCode, (await service.EnqueuePublicationAsync(tenant.Id, draft.Value.Id, Guid.NewGuid(), "draft-publish", "draft", CancellationToken.None)).Error!.Code);
        Assert.Equal(ProductDraftPolicy.SendBlockedCode, (await service.EnqueueProductUpdateWithNoticesAsync(tenant.Id, draft.Value.Id, Guid.NewGuid(), "draft-update", "draft", CancellationToken.None)).Error!.Code);
        db.ChangeTracker.Clear();
        Assert.True((await service.BulkSetStatusAsync(tenant.Id, new BulkProductStatusCommand([draft.Value.Id], "ACTIVE"), CancellationToken.None)).Succeeded);
        Assert.Equal(ProductStatus.Draft, (await db.Products.AsNoTracking().SingleAsync(x => x.Id == draft.Value.Id)).Status);
        Assert.Equal(0, (await service.ProductSummaryAsync(tenant.Id, CancellationToken.None)).OutOfStockCount);

        db.ChangeTracker.Clear();
        var withoutVat = await service.UpdateProductAsync(tenant.Id, draft.Value.Id, kept.Value.Version, new UpdateProductCommand("Taslak Bluz", "", null, null, Status: "ACTIVE"), CancellationToken.None);
        Assert.Equal((422, "KDV oranı zorunludur."), (withoutVat.Error!.Status, withoutVat.Error.FieldErrors!["vatRate"][0]));
        // KDV given, the editor's required fields still missing: refused with each field named, the card stays a draft.
        db.ChangeTracker.Clear();
        var incomplete = await service.UpdateProductAsync(tenant.Id, draft.Value.Id, kept.Value.Version, new UpdateProductCommand("Taslak Bluz", "Açıklama", null, null, Status: "ACTIVE", VatRate: 10m, VatInclusion: "INCLUDED"), CancellationToken.None);
        Assert.Equal((422, ProductRequiredFields.Code), (incomplete.Error!.Status, incomplete.Error.Code));
        // The draft was created without a warranty, which stays empty (15 Nov 2026: 0 and empty differ), so it is named too.
        Assert.Equal("Zorunlu alanları doldurun: Marka, Panel Kategorisi, Model Kodu, Barkod, Desi, Garanti Süresi, Liste Fiyatı, Satış Fiyatı.", incomplete.Error.Message);
        Assert.Equal("Marka zorunludur.", incomplete.Error.FieldErrors!["brandId"][0]);
        Assert.Equal(ProductStatus.Draft, (await db.Products.AsNoTracking().SingleAsync(x => x.Id == draft.Value.Id)).Status);
        db.ChangeTracker.Clear();
        var draftVariant = await db.ProductVariants.AsNoTracking().SingleAsync(x => x.ProductId == draft.Value.Id);
        var completed = await service.UpdateProductAsync(tenant.Id, draft.Value.Id, kept.Value.Version, new UpdateProductCommand("Taslak Bluz", "Açıklama", brand.Id, category.Id, Status: "ACTIVE", VatRate: 10m, VatInclusion: "INCLUDED",
            DefaultListPrice: 120m, DefaultSalePrice: 100m, WarrantyMonths: 0, VariantUpdates: [new UpdateVariantCommand(draftVariant.Id, sku, $"{sku}B", "DRF-MODEL", Desi: 1m)]), CancellationToken.None);
        Assert.True(completed.Succeeded, completed.Error?.Message);
        Assert.Equal("ACTIVE", completed.Value!.Status);
        Assert.All(await db.ProductVariants.AsNoTracking().Where(x => x.ProductId == draft.Value.Id).ToListAsync(), variant => Assert.Equal(ProductStatus.Active, variant.Status));

        db.ChangeTracker.Clear();
        var backToDraft = await service.UpdateProductAsync(tenant.Id, draft.Value.Id, completed.Value.Version, new UpdateProductCommand("Taslak Bluz", "Açıklama", null, null, Status: "DRAFT"), CancellationToken.None);
        Assert.Equal((409, ProductDraftPolicy.DraftNotAllowedCode), (backToDraft.Error!.Status, backToDraft.Error.Code));
    }

    // A colour card no marketplace has priced takes its model's VAT, and a
    // card deleted since the list loaded it is reported on its own while the rest still goes out. The general price
    // matches the sibling's (PTT AVM sells a family's variants at one price).
    [PostgreSqlFact]
    public async Task BulkPublication_TakesTheModelsVatAndReportsADeletedCardWithoutRefusingTheOthers()
    {
        var (tenant, pttAvm, black, _, variants) = await SeedPttAvmFamilyAsync("pttavm-bulk-family-vat");
        var blackVariantIds = variants.Where(x => x.ProductId == black.Id).Select(x => x.Id).ToList();
        await using (var setup = fixture.CreateContext())
        {
            await setup.ChannelOffers.Where(x => x.TenantId == tenant.Id && blackVariantIds.Contains(x.VariantId)).ExecuteDeleteAsync();
            await setup.Products.Where(x => x.Id == black.Id).ExecuteUpdateAsync(x => x.SetProperty(p => p.DefaultSalePrice, 120m).SetProperty(p => p.DefaultListPrice, 150m));
        }
        var deletedId = Guid.CreateVersion7();

        await using var db = fixture.CreateContext();
        var result = await NewCatalogService(db).EnqueueBulkPublicationAsync(tenant.Id, Guid.CreateVersion7(), new BulkPublicationCommand([black.Id, deletedId], [pttAvm.Id]), $"bulk-{Guid.NewGuid():N}", "trace", CancellationToken.None);

        Assert.True(result.Succeeded, result.Error?.Message);
        var failure = Assert.Single(result.Value!.Failed);
        Assert.Equal((deletedId, "PRODUCT_NOT_FOUND"), (failure.ProductId, failure.Code));
        Assert.Equal(2, result.Value.Queued);
        // A publication the user started says so on its job (it read "scheduled" before).
        var publishJobs = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.JobType == MarketplaceJobTypes.ProductCreate).ToListAsync();
        Assert.Equal(2, publishJobs.Count);
        Assert.All(publishJobs, job => Assert.Equal("user", job.TriggerType));
        var blackOffers = await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.ConnectionId == pttAvm.Id && blackVariantIds.Contains(x.VariantId)).ToListAsync();
        Assert.Equal(2, blackOffers.Count);
        Assert.All(blackOffers, offer => Assert.Equal((120m, 150m, 20m), (offer.SalePrice, offer.ListPrice, offer.VatRate)));
    }

    // A card the family's finished send carried without a job of its own (the MZ053TCD state on live) is taken into
    // that send by the status refresh, which then reads its variants from PTT AVM; a card the latest send left out is not.
    [PostgreSqlFact]
    public async Task StatusRefresh_TakesAPttAvmCardTheFamilysSendCarriedIntoThatSend()
    {
        var (tenant, pttAvm, black, brown, variants) = await SeedPttAvmFamilyAsync("pttavm-refresh-family");
        var now = DateTimeOffset.UtcNow;
        const string hash = "149B5C8920DCEF01D4691A5AD5E3827D9DAE4EE7898208968EEC266F175D372A";
        var blackProfile = new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = pttAvm.Id, ProductId = black.Id, Enabled = true, DesiredStatus = "LIVE", ActualStatus = "LIVE", Version = 3 };
        var brownProfile = new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = pttAvm.Id, ProductId = brown.Id, Enabled = true, DesiredStatus = "DRAFT", ActualStatus = "UNKNOWN", Version = 1 };
        var blackVariants = variants.Where(x => x.ProductId == black.Id).ToArray();
        var familyPayload = PttAvmProductPayloadRules.Payload(new PttAvmProductPayloadRules.ProductDraft("MZ053TCD", "Yonca Bluz", "Penye bluz", "1632", "MZ053TCD", 120m, 20m, 12, 1m, ["https://cdn.example.com/Siyah.jpg"],
            [.. variants.Select(x => new PttAvmProductPayloadRules.VariantDraft(x.Barcode!, x.OptionSignature!.Contains("Siyah") ? "Siyah" : "Kahverengi", x.OptionSignature.EndsWith("XL", StringComparison.Ordinal) ? "XL" : "L", 3))]));
        var sendId = Guid.CreateVersion7();
        var sendPayload = System.Text.Json.JsonSerializer.Serialize(new ProductPublicationJobPayload(sendId, black.Id, blackProfile.Id, "POLL", hash, familyPayload, "t:6ae35b6f", now.AddMinutes(-30)));
        await using (var seed = fixture.CreateContext())
        {
            seed.ChannelListingProfiles.AddRange(blackProfile, brownProfile);
            foreach (var variant in blackVariants)
            {
                seed.ChannelListingVariants.Add(new ChannelListingVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProfileId = blackProfile.Id, VariantId = variant.Id, ExternalSku = variant.Sku, ExternalBarcode = variant.Barcode, DesiredStatus = "LIVE", ActualStatus = "LIVE" });
                seed.MarketplaceListingStates.Add(new MarketplaceListingState { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = pttAvm.Id, VariantId = variant.Id, DesiredStatus = "LIVE", ActualStatus = "LIVE", PayloadHash = hash, Version = 2 });
            }
            var dedup = $"product-create:{pttAvm.Id:N}:{black.Id:N}:{hash}";
            seed.IntegrationJobs.Add(new IntegrationJob { Id = sendId, TenantId = tenant.Id, ConnectionId = pttAvm.Id, JobType = MarketplaceJobTypes.ProductCreate, PayloadJson = sendPayload, PayloadVersion = 1, PayloadHash = "job-hash", JobDedupKey = dedup, EffectIdempotencyKey = $"{dedup}:key", Priority = 10, Status = JobStatus.Succeeded, AvailableAt = now.AddMinutes(-31), MaxAttempts = 10, CorrelationId = "bulk", CreatedAt = now.AddMinutes(-31), CompletedAt = now.AddMinutes(-29), Version = 3 }.Stamped());
            await seed.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        var refreshed = await NewCatalogService(db).RequestPublicationStatusRefreshAsync(tenant.Id, black.Id, pttAvm.Id, CancellationToken.None);

        Assert.True(refreshed.Succeeded, refreshed.Error?.Message);
        db.ChangeTracker.Clear();
        var brownVariantIds = variants.Where(x => x.ProductId == brown.Id).Select(x => x.Id).ToArray();
        var listings = await db.ChannelListingVariants.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.ProfileId == brownProfile.Id).ToListAsync();
        Assert.Equal(brownVariantIds.Order(), listings.Select(x => x.VariantId).Order());
        Assert.All(listings, listing => Assert.Equal("BATCH_SUBMITTED", listing.ActualStatus));
        var states = await db.MarketplaceListingStates.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.ConnectionId == pttAvm.Id && brownVariantIds.Contains(x.VariantId)).ToListAsync();
        Assert.Equal(2, states.Count);
        Assert.All(states, state => Assert.Equal((hash, "BATCH_SUBMITTED"), (state.PayloadHash, state.ActualStatus)));
        Assert.Equal("BATCH_SUBMITTED", (await db.ChannelListingProfiles.AsNoTracking().SingleAsync(x => x.Id == brownProfile.Id)).ActualStatus);
        // The check that reads PTT AVM is queued for both cards; the send's result answers nothing by itself.
        var checks = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile).Select(x => x.JobDedupKey).ToListAsync();
        Assert.Contains($"product-approval:{pttAvm.Id:N}:{brownProfile.Id:N}:{hash}", checks);
        Assert.Contains(checks, key => key.StartsWith($"product-approval:{pttAvm.Id:N}:{blackProfile.Id:N}:{hash}", StringComparison.Ordinal));
    }

    // J7 (15 Nov 2026) scenario: switching a store's external writes off cancels its waiting automatic write jobs and tells
    // the job screens with one bulk "jobs" event for all of them (K2), not one per job and not none.
    [PostgreSqlFact]
    public async Task J7_SwitchingExternalWritesOffCancelsTheWaitingWritesWithOneBulkJobEvent()
    {
        var tenant = NewTenant("j7-writes-off");
        var trendyol = NewConnection(tenant, "TRENDYOL", writesEnabled: true);
        var now = DateTimeOffset.UtcNow;
        IntegrationJob Write(JobStatus status)
        {
            var id = Guid.CreateVersion7();
            return new IntegrationJob { Id = id, TenantId = tenant.Id, ConnectionId = trendyol.Id, JobType = MarketplaceJobTypes.PriceInventorySync, PayloadJson = "{}", PayloadVersion = 1, PayloadHash = "h", JobDedupKey = $"j7-write:{id:N}", EffectIdempotencyKey = $"j7-write:{id:N}", Priority = 10, Status = status, AvailableAt = now.AddHours(1), MaxAttempts = 5, CorrelationId = "j7", CreatedAt = now, Version = 1 }.Stamped();
        }
        var waiting = new[] { Write(JobStatus.Pending), Write(JobStatus.RetryScheduled) };
        var finished = Write(JobStatus.Succeeded);
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(trendyol);
            seed.IntegrationJobs.AddRange([.. waiting, finished]);
            await seed.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        var service = NewConnectionService(db);
        var current = await service.GetAsync(tenant.Id, trendyol.Id, CancellationToken.None);
        Assert.True(current.Succeeded, current.Error?.Message);
        var updated = await service.UpdateAsync(tenant.Id, trendyol.Id, current.Value!.Version, new UpdateConnectionCommand(trendyol.DisplayName, ExternalWritesEnabled: false), CancellationToken.None);

        Assert.True(updated.Succeeded, updated.Error?.Message);
        db.ChangeTracker.Clear();
        var statuses = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToDictionaryAsync(x => x.Id, x => x.Status);
        Assert.All(waiting, job => Assert.Equal(JobStatus.Cancelled, statuses[job.Id]));
        Assert.Equal(JobStatus.Succeeded, statuses[finished.Id]);
        await AssertOneBulkCancelEventAsync(db, tenant.Id, 2);
    }

    // J7 (15 Nov 2026) scenario: activating a store again cancels its waiting scheduled reads (the activation's first
    // import replaces them) with one bulk "jobs" event.
    [PostgreSqlFact]
    public async Task J7_ActivatingAStoreAgainCancelsItsScheduledReadsWithOneBulkJobEvent()
    {
        var tenant = NewTenant("j7-reactivate");
        var trendyol = NewConnection(tenant, "TRENDYOL");
        var now = DateTimeOffset.UtcNow;
        trendyol.Status = "DISABLED";
        trendyol.DisabledAt = now.AddHours(-2);
        trendyol.LastSuccessAt = now.AddHours(-1);
        var scheduledId = Guid.CreateVersion7();
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(trendyol);
            seed.PlatformCapabilities.Add(new PlatformCapability { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = trendyol.Id, Code = MarketplaceCapabilities.ConnectionTest, SupportLevel = CapabilitySupportLevel.Supported, Environment = trendyol.Environment, StoreScope = trendyol.ExternalStoreId, ApiVersion = "V1", VerifiedAt = now.AddHours(-1), Version = 1 });
            seed.IntegrationJobs.Add(new IntegrationJob { Id = scheduledId, TenantId = tenant.Id, ConnectionId = trendyol.Id, JobType = MarketplaceJobTypes.OrderSync, PayloadJson = "{}", PayloadVersion = 1, PayloadHash = "h", JobDedupKey = $"scheduled:orders:{trendyol.Id:N}:1", EffectIdempotencyKey = $"j7-scheduled:{scheduledId:N}", Priority = 10, Status = JobStatus.Pending, AvailableAt = now.AddHours(1), MaxAttempts = 5, CorrelationId = "j7", CreatedAt = now, Version = 1 }.Stamped());
            await seed.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        var service = NewConnectionService(db);
        var current = await service.GetAsync(tenant.Id, trendyol.Id, CancellationToken.None);
        Assert.True(current.Succeeded, current.Error?.Message);
        var activated = await service.SetActiveAsync(tenant.Id, trendyol.Id, current.Value!.Version, true, CancellationToken.None);

        Assert.True(activated.Succeeded, activated.Error?.Message);
        db.ChangeTracker.Clear();
        Assert.Equal(JobStatus.Cancelled, (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == scheduledId)).Status);
        await AssertOneBulkCancelEventAsync(db, tenant.Id, 1);
    }

    private MarketplaceConnectionService NewConnectionService(AppDbContext db)
    {
        var dataProtection = new EphemeralDataProtectionProvider();
        return new MarketplaceConnectionService(db, new CursorCodec(dataProtection, fixture.TimeProvider), dataProtection, fixture.TokenHasher, fixture.TimeProvider,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build());
    }

    private static async Task AssertOneBulkCancelEventAsync(AppDbContext db, Guid tenantId, int count)
    {
        var bulk = await db.IntegrationOutboxEvents.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ResourceType == MarketplaceHub.Infrastructure.Jobs.JobStateMachine.JobEventResource && x.OperationType == MarketplaceHub.Infrastructure.Jobs.JobStateMachine.BulkOperation)
            .Select(x => x.PayloadJson).ToListAsync();
        using var payload = System.Text.Json.JsonDocument.Parse(Assert.Single(bulk));
        Assert.Equal("CANCELLED", payload.RootElement.GetProperty("status").GetString());
        Assert.Equal(count, payload.RootElement.GetProperty("count").GetInt32());
        await db.IntegrationOutboxEvents.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
    }

    // J7 (15 Nov 2026) scenario: the status refresh of a card whose approval check is still waiting asks that check again
    // (Requeue) and tells the job screens with one "jobs" event for that job.
    [PostgreSqlFact]
    public async Task J7_StatusRefreshAsksTheWaitingApprovalCheckAgainAndPublishesItsJobEvent()
    {
        var tenant = NewTenant("j7-refresh-requeue");
        var trendyol = NewConnection(tenant, "TRENDYOL");
        var (product, variant) = NewVariant(tenant, "J7-REQ", "8690000007001");
        var now = DateTimeOffset.UtcNow;
        const string hash = "J7HASH";
        var profile = new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = trendyol.Id, ProductId = product.Id, Enabled = true, DesiredStatus = "LIVE", ActualStatus = "APPROVAL_PENDING", Version = 1 };
        var checkId = Guid.CreateVersion7();
        var dedup = $"product-approval:{trendyol.Id:N}:{profile.Id:N}:{hash}";
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(trendyol);
            seed.Products.Add(product);
            seed.ProductVariants.Add(variant);
            seed.ChannelListingProfiles.Add(profile);
            seed.ChannelListingVariants.Add(new ChannelListingVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProfileId = profile.Id, VariantId = variant.Id, ExternalSku = variant.Sku, ExternalBarcode = variant.Barcode, DesiredStatus = "LIVE", ActualStatus = "APPROVAL_PENDING" });
            seed.MarketplaceListingStates.Add(new MarketplaceListingState { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = trendyol.Id, VariantId = variant.Id, DesiredStatus = "LIVE", ActualStatus = "APPROVAL_PENDING", PayloadHash = hash, Version = 1 });
            seed.IntegrationJobs.Add(new IntegrationJob { Id = checkId, TenantId = tenant.Id, ConnectionId = trendyol.Id, JobType = MarketplaceJobTypes.ProductApprovalReconcile, PayloadJson = "{}", PayloadVersion = 1, PayloadHash = "h", JobDedupKey = dedup, EffectIdempotencyKey = $"{dedup}:key", Priority = 10, Status = JobStatus.RetryScheduled, AvailableAt = now.AddHours(2), MaxAttempts = 50, CorrelationId = "j7", CreatedAt = now.AddHours(-1), Version = 1 }.Stamped());
            await seed.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        var refreshed = await NewCatalogService(db).RequestPublicationStatusRefreshAsync(tenant.Id, product.Id, trendyol.Id, CancellationToken.None);

        Assert.True(refreshed.Succeeded, refreshed.Error?.Message);
        Assert.Equal(checkId, refreshed.Value);
        db.ChangeTracker.Clear();
        var check = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == checkId);
        Assert.Equal(JobStatus.Pending, check.Status);
        var events = await db.IntegrationOutboxEvents.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.ResourceType == MarketplaceHub.Infrastructure.Jobs.JobStateMachine.JobEventResource).ToListAsync();
        var jobEvent = Assert.Single(events);
        Assert.Equal(checkId, jobEvent.AggregateId);
        Assert.Contains("\"PENDING\"", jobEvent.PayloadJson, StringComparison.Ordinal);
        await db.IntegrationOutboxEvents.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
    }

    // J7 (15 Nov 2026) scenario: a PTT AVM card sent again closes its waiting approval check (PRODUCT_APPROVAL_SUPERSEDED)
    // and tells the job screens with that job's "jobs" event.
    [PostgreSqlFact]
    public async Task J7_APttAvmCardSentAgainClosesItsWaitingApprovalCheckAndPublishesItsJobEvent()
    {
        var (tenant, pttAvm, black, _, _) = await SeedPttAvmFamilyAsync("j7-pttavm-superseded");
        var now = DateTimeOffset.UtcNow;
        // The first send creates the card's profile and offers; it finished, and its approval check still waits.
        await using (var first = fixture.CreateContext())
        {
            var sent = await NewCatalogService(first).EnqueueBulkPublicationAsync(tenant.Id, Guid.CreateVersion7(), new BulkPublicationCommand([black.Id], [pttAvm.Id]), $"bulk-{Guid.NewGuid():N}", "trace", CancellationToken.None);
            Assert.True(sent.Succeeded && sent.Value!.Failed.Count == 0, sent.Error?.Message);
            await first.IntegrationJobs.Where(x => x.TenantId == tenant.Id && x.JobType == MarketplaceJobTypes.ProductCreate)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Succeeded).SetProperty(x => x.CompletedAt, now));
            await first.IntegrationOutboxEvents.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
        }
        await using var lookup = fixture.CreateContext();
        var profile = await lookup.ChannelListingProfiles.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ConnectionId == pttAvm.Id && x.ProductId == black.Id);
        var checkId = Guid.CreateVersion7();
        var dedup = $"product-approval:{pttAvm.Id:N}:{profile.Id:N}:OLDHASH";
        await using (var seed = fixture.CreateContext())
        {
            seed.IntegrationJobs.Add(new IntegrationJob { Id = checkId, TenantId = tenant.Id, ConnectionId = pttAvm.Id, JobType = MarketplaceJobTypes.ProductApprovalReconcile, PayloadJson = "{}", PayloadVersion = 1, PayloadHash = "h", JobDedupKey = dedup, EffectIdempotencyKey = $"{dedup}:key", Priority = 10, Status = JobStatus.RetryScheduled, AvailableAt = now.AddHours(2), MaxAttempts = 50, CorrelationId = "j7", CreatedAt = now.AddHours(-1), Version = 1 }.Stamped());
            await seed.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        var result = await NewCatalogService(db).EnqueuePublicationAsync(tenant.Id, black.Id, pttAvm.Id, $"send-{Guid.NewGuid():N}", "trace", CancellationToken.None);

        Assert.True(result.Succeeded, result.Error?.Message);
        db.ChangeTracker.Clear();
        var check = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == checkId);
        Assert.Equal(JobStatus.Cancelled, check.Status);
        Assert.Equal("PRODUCT_APPROVAL_SUPERSEDED", check.LastErrorCode);
        var checkEvents = await db.IntegrationOutboxEvents.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.ResourceType == MarketplaceHub.Infrastructure.Jobs.JobStateMachine.JobEventResource
            && x.AggregateId == checkId).Select(x => x.PayloadJson).ToListAsync();
        Assert.Contains(checkEvents, payload => payload.Contains("CANCELLED", StringComparison.Ordinal));
        await db.IntegrationOutboxEvents.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
    }

    // Review of 2 Dec 2026, item 4: Toplu Yayınla leaves a card whose approval check runs, but not on PTT AVM, where a send
    // retires the waiting check and goes again whole (as Yayınla does).
    [PostgreSqlFact]
    public async Task BulkPublication_SendsAPttAvmCardAgainThoughItsApprovalCheckWaits()
    {
        var (tenant, pttAvm, black, _, _) = await SeedPttAvmFamilyAsync("pttavm-bulk-waiting-check");
        var now = DateTimeOffset.UtcNow;
        await using (var first = fixture.CreateContext())
        {
            var sent = await NewCatalogService(first).EnqueueBulkPublicationAsync(tenant.Id, Guid.CreateVersion7(), new BulkPublicationCommand([black.Id], [pttAvm.Id]), $"bulk-{Guid.NewGuid():N}", "trace", CancellationToken.None);
            Assert.True(sent.Succeeded && sent.Value!.Failed.Count == 0, sent.Error?.Message);
            await first.IntegrationJobs.Where(x => x.TenantId == tenant.Id && x.JobType == MarketplaceJobTypes.ProductCreate)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Succeeded).SetProperty(x => x.CompletedAt, now));
            await first.ChannelListingProfiles.Where(x => x.TenantId == tenant.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ActualStatus, "PARTIAL_FAILURE"));
        }
        await using (var seed = fixture.CreateContext())
        {
            var profile = await seed.ChannelListingProfiles.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ConnectionId == pttAvm.Id && x.ProductId == black.Id);
            var dedup = $"product-approval:{pttAvm.Id:N}:{profile.Id:N}:OLDHASH";
            seed.IntegrationJobs.Add(new IntegrationJob { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = pttAvm.Id, JobType = MarketplaceJobTypes.ProductApprovalReconcile, PayloadJson = "{}", PayloadVersion = 1, PayloadHash = "h", JobDedupKey = dedup, EffectIdempotencyKey = $"{dedup}:key", Priority = 10, Status = JobStatus.RetryScheduled, AvailableAt = now.AddHours(2), MaxAttempts = 50, CorrelationId = "review4", CreatedAt = now.AddHours(-1), Version = 1 }.Stamped());
            await seed.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        var again = await NewCatalogService(db).EnqueueBulkPublicationAsync(tenant.Id, Guid.CreateVersion7(), new BulkPublicationCommand([black.Id], [pttAvm.Id]), $"bulk-{Guid.NewGuid():N}", "trace", CancellationToken.None);

        Assert.True(again.Succeeded, again.Error?.Message);
        Assert.Equal(0, again.Value!.Skipped);
        Assert.Empty(again.Value.Failed);
        // The whole send waits again beside the finished first one (as many jobs), and the waiting check is retired.
        db.ChangeTracker.Clear();
        var sends = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.JobType == MarketplaceJobTypes.ProductCreate).Select(x => x.Status).ToListAsync();
        var firstSends = sends.Count(status => status == JobStatus.Succeeded);
        Assert.True(firstSends > 0);
        Assert.Equal((firstSends, firstSends * 2), (sends.Count(status => status == JobStatus.Pending), sends.Count));
        var check = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile);
        Assert.Equal((JobStatus.Cancelled, "PRODUCT_APPROVAL_SUPERSEDED"), (check.Status, check.LastErrorCode));
        await db.IntegrationOutboxEvents.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
    }

    [PostgreSqlFact]
    public async Task StatusRefresh_LeavesAPttAvmCardTheFamilysLatestSendDidNotCarry()
    {
        var (tenant, pttAvm, black, brown, variants) = await SeedPttAvmFamilyAsync("pttavm-refresh-uncarried");
        var now = DateTimeOffset.UtcNow;
        const string hash = "AB12";
        var blackVariants = variants.Where(x => x.ProductId == black.Id).ToArray();
        var blackOnly = PttAvmProductPayloadRules.Payload(new PttAvmProductPayloadRules.ProductDraft("MZ053TCD", "Yonca Bluz", "Penye bluz", "1632", "MZ053TCD", 120m, 20m, 6, 1m, ["https://cdn.example.com/Siyah.jpg"],
            [.. blackVariants.Select(x => new PttAvmProductPayloadRules.VariantDraft(x.Barcode!, "Siyah", x.OptionSignature!.EndsWith("XL", StringComparison.Ordinal) ? "XL" : "L", 3))]));
        var sendId = Guid.CreateVersion7();
        var dedup = $"product-create:{pttAvm.Id:N}:{black.Id:N}:{hash}";
        await using (var seed = fixture.CreateContext())
        {
            seed.ChannelListingProfiles.Add(new ChannelListingProfile { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = pttAvm.Id, ProductId = brown.Id, Enabled = true, DesiredStatus = "DRAFT", ActualStatus = "UNKNOWN", Version = 1 });
            seed.IntegrationJobs.Add(new IntegrationJob { Id = sendId, TenantId = tenant.Id, ConnectionId = pttAvm.Id, JobType = MarketplaceJobTypes.ProductCreate, PayloadJson = System.Text.Json.JsonSerializer.Serialize(new ProductPublicationJobPayload(sendId, black.Id, Guid.CreateVersion7(), "POLL", hash, blackOnly, "t:only-black", now.AddMinutes(-30))), PayloadVersion = 1, PayloadHash = "job-hash", JobDedupKey = dedup, EffectIdempotencyKey = $"{dedup}:key", Priority = 10, Status = JobStatus.Succeeded, AvailableAt = now.AddMinutes(-31), MaxAttempts = 10, CorrelationId = "bulk", CreatedAt = now.AddMinutes(-31), CompletedAt = now.AddMinutes(-29), Version = 3 }.Stamped());
            await seed.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        var refreshed = await NewCatalogService(db).RequestPublicationStatusRefreshAsync(tenant.Id, brown.Id, pttAvm.Id, CancellationToken.None);

        Assert.Equal("PUBLICATION_STATE_REQUIRED", refreshed.Error?.Code);
        Assert.False(await db.ChannelListingVariants.AsNoTracking().AnyAsync(x => x.TenantId == tenant.Id));
        Assert.False(await db.IntegrationJobs.AsNoTracking().AnyAsync(x => x.TenantId == tenant.Id && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile));
    }

    // Trendyol refuses an identical request for 15 minutes and allows 30 price requests a minute per barcode: a line
    // carries only what differs from the values Trendyol last confirmed, and a new version with the same values is
    // recorded as sent without a request.
    [PostgreSqlFact]
    public async Task Trendyol_SendsOnlyTheValuesThatDifferFromTheLastConfirmed()
    {
        var tenant = NewTenant("trendyol-last-sent");
        var trendyol = NewConnection(tenant, "TRENDYOL", writesEnabled: true);
        var (product, same) = NewVariant(tenant, "LS-A", "8690000000301");
        var stockOnly = NewVariant(tenant, "LS-B", "8690000000302", product.Id).Variant;
        var priceOnly = NewVariant(tenant, "LS-C", "8690000000303", product.Id).Variant;
        var never = NewVariant(tenant, "LS-D", "8690000000304", product.Id).Variant;
        var offers = new[] { same, stockOnly, priceOnly, never }.ToDictionary(x => x.Id, x => NewOffer(tenant, trendyol, x));
        var currentHash = PriceInventoryComposer.StandardPriceHash(offers[same.Id]);
        void Confirmed(Guid variantId, string? priceHash, long? projection, string code, decimal quantity, decimal sale)
        {
            var offer = offers[variantId];
            (offer.LastPriceHash, offer.LastStockProjectionVersion) = (priceHash, projection);
            (offer.LastSentCode, offer.LastSentQuantity, offer.LastSentSalePrice, offer.LastSentListPrice, offer.LastSentAt) = (code, quantity, sale, 150m, DateTimeOffset.UtcNow);
        }
        Confirmed(same.Id, currentHash, 1, "TY-A", 3m, 120m);
        Confirmed(stockOnly.Id, currentHash, 1, "TY-B", 1m, 120m);
        Confirmed(priceOnly.Id, "OLD-PRICE", 2, "TY-C", 3m, 100m);
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(trendyol);
            seed.Products.Add(product);
            seed.ProductVariants.AddRange(same, stockOnly, priceOnly, never);
            foreach (var variant in new[] { same, stockOnly, priceOnly, never })
            {
                var inventory = NewInventory(tenant, variant, 3m);
                inventory.ProjectionVersion = 2;
                seed.InventoryItems.Add(inventory);
            }
            seed.ChannelOffers.AddRange(offers.Values);
            seed.MarketplaceVariantLinks.AddRange(
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = trendyol.Id, VariantId = same.Id, ExternalId = "ty-ls-a", ExternalBarcode = "TY-A" },
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = trendyol.Id, VariantId = stockOnly.Id, ExternalId = "ty-ls-b", ExternalBarcode = "TY-B" },
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = trendyol.Id, VariantId = priceOnly.Id, ExternalId = "ty-ls-c", ExternalBarcode = "TY-C" },
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = trendyol.Id, VariantId = never.Id, ExternalId = "ty-ls-d", ExternalBarcode = "TY-D" });
            await seed.SaveChangesAsync();
        }

        await using (var db = fixture.CreateContext())
        {
            var draft = await new PriceInventoryComposer(db).BuildAsync(tenant.Id, trendyol.Id, new(), CancellationToken.None);

            Assert.True(draft.Succeeded, draft.Error?.Message);
            var lines = draft.Value!.Lines.ToDictionary(x => x.VariantId);
            Assert.False(lines.ContainsKey(same.Id));
            // Owner rule of 18 Nov 2026: the price goes with every stock line, even when Trendyol confirmed the same price.
            Assert.Equal((false, false), (lines[stockOnly.Id].QuantityOmitted, lines[stockOnly.Id].PriceOmitted));
            Assert.Equal((true, false), (lines[priceOnly.Id].QuantityOmitted, lines[priceOnly.Id].PriceOmitted));
            Assert.Equal((false, false), (lines[never.Id].QuantityOmitted, lines[never.Id].PriceOmitted));
            using var payload = System.Text.Json.JsonDocument.Parse(draft.Value.PayloadJson);
            var items = payload.RootElement.GetProperty("items").EnumerateArray().ToDictionary(x => x.GetProperty("barcode").GetString()!);
            Assert.False(items.ContainsKey("TY-A"));
            Assert.True(items["TY-B"].TryGetProperty("salePrice", out _) && items["TY-B"].TryGetProperty("quantity", out _));
            Assert.False(items["TY-C"].TryGetProperty("quantity", out _));
            Assert.True(items["TY-D"].TryGetProperty("quantity", out _) && items["TY-D"].TryGetProperty("salePrice", out _));
        }

        await using var check = fixture.CreateContext();
        var settled = await check.ChannelOffers.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.VariantId == same.Id);
        Assert.Equal((currentHash, (long?)2), (settled.LastPriceHash, settled.LastStockProjectionVersion));
        // The next send finds nothing left to say about it.
        var again = await new PriceInventoryComposer(check).BuildAsync(tenant.Id, trendyol.Id, new() { VariantId = same.Id }, CancellationToken.None);
        Assert.Equal("NO_EXTERNAL_CHANGES", again.Error?.Code);
    }

    // n11depom keeps the stock of the SKUs it stores: n11 takes their price only.
    [PostgreSqlFact]
    public async Task N11DepotSku_GoesWithoutQuantityAndAStockChangeAloneSendsNothing()
    {
        var tenant = NewTenant("n11-depot");
        var n11 = NewConnection(tenant, "N11", writesEnabled: true);
        var (product, depotPriced) = NewVariant(tenant, "N11-D1", "8690000000401");
        var depotStockOnly = NewVariant(tenant, "N11-D2", "8690000000402", product.Id).Variant;
        var seller = NewVariant(tenant, "N11-S1", "8690000000403", product.Id).Variant;
        var stockOnlyOffer = NewOffer(tenant, n11, depotStockOnly);
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(n11);
            seed.Products.Add(product);
            seed.ProductVariants.AddRange(depotPriced, depotStockOnly, seller);
            seed.InventoryItems.AddRange(NewInventory(tenant, depotPriced, 4m), NewInventory(tenant, depotStockOnly, 4m), NewInventory(tenant, seller, 4m));
            seed.ChannelOffers.AddRange(NewOffer(tenant, n11, depotPriced), stockOnlyOffer, NewOffer(tenant, n11, seller));
            seed.MarketplaceVariantLinks.AddRange(
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = n11.Id, VariantId = depotPriced.Id, ExternalId = "N11-D1", FulfilledByMarketplace = true },
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = n11.Id, VariantId = depotStockOnly.Id, ExternalId = "N11-D2", FulfilledByMarketplace = true },
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = n11.Id, VariantId = seller.Id, ExternalId = "N11-S1", FulfilledByMarketplace = false });
            await seed.SaveChangesAsync();
        }
        // The stock-only depot SKU already has its current price at n11.
        await using (var mark = fixture.CreateContext())
        {
            var offer = await mark.ChannelOffers.SingleAsync(x => x.Id == stockOnlyOffer.Id);
            var sale = N11PriceInventoryRules.Price(PriceInventoryComposer.OutboundSalePrice(offer));
            var list = Math.Max(N11PriceInventoryRules.Price(PriceInventoryComposer.OutboundListPrice(offer)), sale);
            offer.LastPriceHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(FormattableString.Invariant($"{list:0.00}|{sale:0.00}|TRY|{offer.PriceVersion}"))));
            await mark.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        var draft = await new PriceInventoryComposer(db).BuildAsync(tenant.Id, n11.Id, new(), CancellationToken.None);

        Assert.True(draft.Succeeded, draft.Error?.Message);
        var lines = draft.Value!.Lines.ToDictionary(x => x.VariantId);
        Assert.True(lines[depotPriced.Id].QuantityOmitted);
        Assert.False(lines[seller.Id].QuantityOmitted);
        Assert.False(lines.ContainsKey(depotStockOnly.Id));
        using var payload = System.Text.Json.JsonDocument.Parse(draft.Value.PayloadJson);
        var skus = payload.RootElement.GetProperty("payload").GetProperty("skus").EnumerateArray().ToDictionary(x => x.GetProperty("stockCode").GetString()!);
        Assert.False(skus["N11-D1"].TryGetProperty("quantity", out _));
        Assert.Equal(4, skus["N11-S1"].GetProperty("quantity").GetInt32());
        var settled = await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.Id == stockOnlyOffer.Id);
        Assert.Equal(1, settled.LastStockProjectionVersion);
    }

    // T2-D30: a listing the marketplace closed to sale keeps its publication state, so its price and stock are composed
    // exactly as an open one's (the sale state is shown, never a send rule).
    [PostgreSqlFact]
    public async Task ASaleStateNeverChangesWhichVariantsGetPriceAndStock()
    {
        var tenant = NewTenant("sale-state");
        var n11 = NewConnection(tenant, "N11", writesEnabled: true);
        var (product, closed) = NewVariant(tenant, "N11-OFF", "8690000000501");
        var open = NewVariant(tenant, "N11-ON", "8690000000502", product.Id).Variant;
        var unknown = NewVariant(tenant, "N11-UNK", "8690000000503", product.Id).Variant;
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(n11);
            seed.Products.Add(product);
            seed.ProductVariants.AddRange(closed, open, unknown);
            seed.InventoryItems.AddRange(NewInventory(tenant, closed, 4m), NewInventory(tenant, open, 4m), NewInventory(tenant, unknown, 4m));
            seed.ChannelOffers.AddRange(NewOffer(tenant, n11, closed), NewOffer(tenant, n11, open), NewOffer(tenant, n11, unknown));
            seed.MarketplaceVariantLinks.AddRange(
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = n11.Id, VariantId = closed.Id, ExternalId = "N11-OFF", SaleState = ListingSaleState.OffSale, SaleStateReason = ListingSaleState.BySeller },
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = n11.Id, VariantId = open.Id, ExternalId = "N11-ON", SaleState = ListingSaleState.OnSale },
                new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = n11.Id, VariantId = unknown.Id, ExternalId = "N11-UNK" });
            await seed.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        var draft = await new PriceInventoryComposer(db).BuildAsync(tenant.Id, n11.Id, new(), CancellationToken.None);

        Assert.True(draft.Succeeded, draft.Error?.Message);
        var lines = draft.Value!.Lines.ToDictionary(x => x.VariantId);
        Assert.Equal(3, lines.Count);
        Assert.All(new[] { closed.Id, open.Id, unknown.Id }, id => Assert.Equal((false, false), (lines[id].QuantityOmitted, lines[id].PriceOmitted)));
    }

    private static IConfiguration WritesOnConfiguration() =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build();

    // Owner decision A: automatic price/stock sends need both write policies switched on (a missing row is off).
    private static IEnumerable<ConnectionSyncPolicy> AutomaticWritePolicies(Tenant tenant, PlatformConnection connection, bool enabled = true) =>
        new[] { MarketplaceExternalWritePolicies.Price, MarketplaceExternalWritePolicies.Stock }
            .Select(resourceType => new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = resourceType, IntervalSeconds = 0, Enabled = enabled, Version = 1 });

    private static Tenant NewTenant(string code)
    {
        var tenant = NewTenantRow(code);
        CreatedTenants.Add(tenant.Id);
        return tenant;
    }

    private static Tenant NewTenantRow(string code) => new()
    {
        Id = Guid.CreateVersion7(),
        Code = $"{code}-{Guid.NewGuid():N}",
        DisplayName = code,
        Status = RecordStatus.Active,
        Timezone = "Europe/Istanbul",
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        Version = 1
    };

    private static PlatformConnection NewConnection(Tenant tenant, string platformCode, bool writesEnabled = false) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant.Id,
        PublicId = Guid.CreateVersion7(),
        PlatformCode = platformCode,
        Environment = "PRODUCTION",
        DisplayName = $"{platformCode} stok testi",
        ExternalStoreId = $"store-{Guid.NewGuid():N}",
        Status = "ACTIVE",
        ApiVersion = "V1",
        SettingsJson = writesEnabled ? "{\"ExternalWritesEnabled\":true}" : "{}"
    };

    private static (Product Product, ProductVariant Variant) NewVariant(Tenant tenant, string sku, string barcode, Guid? productId = null, decimal? vatRate = null)
    {
        var now = DateTimeOffset.UtcNow;
        var product = new Product { Id = productId ?? Guid.CreateVersion7(), TenantId = tenant.Id, Title = $"Ürün {sku}", Description = "Stok testi", VatRate = vatRate, VatInclusion = vatRate is null ? null : "INCLUDED", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        var variant = new ProductVariant
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ProductId = product.Id,
            Sku = sku,
            SkuNormalized = sku.ToUpperInvariant(),
            Barcode = barcode,
            BarcodeNormalized = barcode.ToUpperInvariant(),
            ModelCode = "MODEL-1",
            OptionSignature = sku,
            CreatedAt = now,
            UpdatedAt = now
        };
        return (product, variant);
    }

    private static InventoryItem NewInventory(Tenant tenant, ProductVariant variant, decimal onHand) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant.Id,
        VariantId = variant.Id,
        LocationCode = "MAIN",
        OnHand = onHand,
        Available = onHand
    };

    private static ChannelOffer NewOffer(Tenant tenant, PlatformConnection connection, ProductVariant variant, string status = "ACTIVE", string currency = "TRY") => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenant.Id,
        ConnectionId = connection.Id,
        VariantId = variant.Id,
        ListPrice = 150m,
        SalePrice = 120m,
        Currency = currency,
        VatRate = 20m,
        VatInclusion = "INCLUDED",
        RoundingMode = "HALF_EVEN",
        Status = status
    };
}
