using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// R3 (owner, 16 Dec 2026): a product he closed on one marketplace from the panel stays closed there. No publication, product
// update, price or stock send or product pull opens it or brings its paused sends back; only his own "Satışa Aç" does.
[Collection("postgres-integration")]
public sealed class SaleStatusKeptClosedPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string On = ListingSaleState.OnSale;
    private const string Off = ListingSaleState.OffSale;

    private static string ProductPayload(string barcode) => PttAvmProductPayloadRules.Payload(new(barcode, "Ürün", "Açıklama", "123", barcode, 100m, 10m, 5, 1m, ["https://cdn.example.com/1.jpg"]));

    private static string RequestOf(string payloadJson) => PttAvmProductPayloadRules.ItemsXml(PttAvmProductPayloadRules.Read(payloadJson, out _)!);

    // The publication's request is the one that says Active=true. The owner's closing takes it out, for any colour card of the model.
    [PostgreSqlFact]
    public async Task APublicationDoesNotReopenWhatTheOwnerClosed()
    {
        var store = await new SaleStatusStore(fixture, PlatformCodes.PttAvm).OpenAsync();
        var cards = await store.AddModelAsync("MZ036", ["Siyah", "Mavi"], "77", On);
        await store.FinishAsync((await store.AskAsync([cards[0].Id], close: true)).Value);

        var result = await store.PublishAsync(cards[1].Id, ProductPayload("MZ036-NEW"));

        Assert.Equal((JobCompletionKind.Retry, "PRODUCT_BATCH_PENDING"), (result.Kind, result.ErrorCode));
        var request = RequestOf(Assert.Single(store.Port.Created));
        Assert.DoesNotContain("Active", request, StringComparison.Ordinal);
        Assert.Contains("<ept:Barcode>MZ036-NEW</ept:Barcode>", request);

        // Opened again by the owner: the next publication is as it always was.
        store.Time.Now += TimeSpan.FromMinutes(1);
        await store.FinishAsync((await store.AskAsync([cards[0].Id], close: false, "click-2")).Value);
        await store.PublishAsync(cards[0].Id, ProductPayload("MZ036-NEXT"));
        Assert.Contains("<ept:Active>true</ept:Active>", RequestOf(store.Port.Created[1]));
    }

    // PTT AVM itself lists it closed and the owner asked for nothing: today's request, which opens it.
    [PostgreSqlFact]
    public async Task AProductPttAvmClosedByItselfIsPublishedAsBefore()
    {
        var store = await new SaleStatusStore(fixture, PlatformCodes.PttAvm).OpenAsync();
        var cards = await store.AddModelAsync("MZ036", ["Siyah"], "77", Off);

        await store.PublishAsync(cards[0].Id, ProductPayload("MZ036-NEW"));

        Assert.Contains("<ept:Active>true</ept:Active>", RequestOf(Assert.Single(store.Port.Created)));
    }

    // Neither "Platformlarda Güncelle" nor a price or stock send says anything about the sale.
    [Fact]
    public void TheOtherPttAvmWritesNeverNameTheSaleState()
    {
        var update = PttAvmProductUpdateRules.ItemsXml(new("MZ036", [ProductUpdateFields.Title], Name: "Ürün"), [new("V1", "Siyah", "M", 5)]);
        var stock = PttAvmPriceInventoryRules.ItemsXml([new("MZ036", 100m, 10m, 5)]);

        Assert.DoesNotContain("Active", update, StringComparison.Ordinal);
        Assert.DoesNotContain("Active", stock, StringComparison.Ordinal);
        Assert.DoesNotContain("Aktif", stock, StringComparison.Ordinal);
    }

    // Pazarama's list does not say that a product is closed, so a pull reads it as any other: its paused sends stay paused.
    [PostgreSqlFact]
    public async Task APazaramaPullDoesNotResumeAClosedProduct()
    {
        var store = await new SaleStatusStore(fixture, PlatformCodes.Pazarama).OpenAsync();
        var closed = await store.AddModelAsync("KAPALI", ["Siyah"], null, saleState: null);
        var paused = await store.AddModelAsync("BASKA", ["Siyah"], null, saleState: null, offerStatus: "INACTIVE");
        await store.FinishAsync((await store.AskAsync([closed[0].Id], close: true)).Value);

        List<RemoteCatalogProduct> list = [.. closed.Concat(paused).Select(card => new RemoteCatalogProduct($"group:{card.Model}", card.Model, card.Model, "", null, "Ravencia", null, null, [],
            [.. card.Variants.Select(x => new RemoteCatalogVariant(x.Sku, x.Sku, x.Sku, card.Model, new Dictionary<string, string> { ["Renk"] = card.Color, ["Beden"] = x.Sku.Contains("SM", StringComparison.Ordinal) ? "M" : "L" }, false, 120m, 120m, 10m, 5m, "TRY", "{}", []))], "{}"))];
        var result = await store.ImportAsync(list, """{"existingOnly":true,"updateExistingProducts":false,"updatePrices":true,"updateStock":true}""");

        Assert.True(result.Kind is JobCompletionKind.Succeeded, $"{result.Kind} {result.ErrorCode} {result.ErrorSummary}");
        Assert.All(await OffersAsync(store, closed[0]), status => Assert.Equal("INACTIVE", status));
        // An offer nobody closed from the panel follows the marketplace's list as before.
        Assert.All(await OffersAsync(store, paused[0]), status => Assert.Equal("ACTIVE", status));
    }

    // PTT AVM takes price and stock while closed: a product pull that reads the product closed does not stop them, so a product he opens
    // again on PTT AVM's own panel still gets its stock. An offer that was passive stays passive until an opening from here.
    [PostgreSqlFact]
    public async Task APttAvmPullDoesNotStopTheStockOfAClosedProduct()
    {
        var store = await new SaleStatusStore(fixture, PlatformCodes.PttAvm).OpenAsync();
        var closed = await store.AddModelAsync("KAPALI", ["Siyah"], "77", Off);
        var paused = await store.AddModelAsync("BASKA", ["Siyah"], "78", Off, offerStatus: "INACTIVE");

        List<RemoteCatalogProduct> list = [.. closed.Concat(paused).Select((card, index) => new RemoteCatalogProduct($"{77 + index}", card.Model, card.Model, "", null, "Ravencia", null, null, [],
            [.. card.Variants.Select(x => new RemoteCatalogVariant(x.Sku, x.Sku, x.Sku, card.Model, new Dictionary<string, string> { ["Renk"] = card.Color, ["Beden"] = x.Sku.Contains("SM", StringComparison.Ordinal) ? "M" : "L" },
                true, 120m, 120m, 10m, 5m, "TRY", "{}", [], SaleState: Off))], "{}"))];
        var result = await store.ImportAsync(list, """{"existingOnly":true,"includeArchived":true,"updateExistingProducts":false,"updatePrices":true,"updateStock":true}""");

        Assert.True(result.Kind is JobCompletionKind.Succeeded, $"{result.Kind} {result.ErrorCode} {result.ErrorSummary}");
        Assert.All(await OffersAsync(store, closed[0]), status => Assert.Equal("ACTIVE", status));
        Assert.All(await OffersAsync(store, paused[0]), status => Assert.Equal("INACTIVE", status));
    }

    private async Task<List<string>> OffersAsync(SaleStatusStore store, SaleStatusStore.Card card)
    {
        var ids = card.Variants.Select(x => x.VariantId).ToArray();
        await using var db = fixture.CreateContext();
        return await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == store.TenantId && ids.Contains(x.VariantId)).Select(x => x.Status).ToListAsync();
    }
}
