using System.Text.Json.Nodes;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// "Pazaryerinde Satışa Aç / Kapat" on Hepsiburada, n11 and Shopify (owner, 18 Dec 2026), through the same service, job and read as
// Trendyol, PTT AVM and Pazarama. Hepsiburada closes listing by listing and opens only after what the listing owes went; n11 closes a
// card's stock codes in one task and opens before its stock goes; Shopify takes the model's one product to a draft and back.
[Collection("postgres-integration")]
public sealed class SaleStatusOtherMarketplacesPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string On = ListingSaleState.OnSale;
    private const string Off = ListingSaleState.OffSale;

    // A store whose list names each code's own state (Hepsiburada's HepsiburadaSku, n11's stock code: the link's own id).
    private async Task<(SaleStatusStore Store, List<SaleStatusStore.Card> Cards)> ListedAsync(string platform, string closedReason, string? state = On, string? reason = null,
        string offerStatus = "ACTIVE")
    {
        var store = await new SaleStatusStore(fixture, platform).OpenAsync();
        store.Port.ClosedReason = closedReason;
        // A Hepsiburada link holds the HepsiburadaSku ("HB…") the price and stock send names beside the merchant SKU.
        var cards = await store.AddModelAsync(platform == PlatformCodes.Hepsiburada ? "HBMZ036" : "MZ036", ["Siyah", "Mavi"], null, state, reason: reason, offerStatus: offerStatus);
        foreach (var variant in cards.SelectMany(card => card.Variants)) store.Port.Barcodes[variant.Sku] = (state, reason);
        // Hepsiburada's price and stock send names the listing by both SKUs (merchantSku beside the HepsiburadaSku).
        await using var db = fixture.CreateContext();
        await db.MarketplaceVariantLinks.Where(x => x.TenantId == store.TenantId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ExternalSku, x => x.ExternalId));
        return (store, cards);
    }

    private async Task<Dictionary<Guid, string>> OffersOf(SaleStatusStore store)
    {
        await using var db = fixture.CreateContext();
        return await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == store.TenantId).ToDictionaryAsync(x => x.VariantId, x => x.Status);
    }

    private async Task<Dictionary<string, MarketplaceVariantLink>> LinksAsync(SaleStatusStore store)
    {
        await using var db = fixture.CreateContext();
        return await db.MarketplaceVariantLinks.AsNoTracking().Where(x => x.TenantId == store.TenantId).ToDictionaryAsync(x => x.ExternalId);
    }

    // Each SKU of the selected card is deactivated, answered at once (no result read); its price and stock pause before the call, and
    // the list's ByMerchant closure confirms it. The other colour card is not touched.
    [PostgreSqlFact]
    public async Task HepsiburadaDeactivatesTheCardsListingsAndPausesTheirPriceAndStock()
    {
        var (store, cards) = await ListedAsync(PlatformCodes.Hepsiburada, ListingSaleState.BySeller);
        store.Port.AnswersAtOnce = true;
        var skus = cards[0].Variants.Select(variant => variant.Sku).Order(StringComparer.Ordinal).ToList();

        var preview = await store.PreviewAsync([cards[0].Id]);
        var (done, _) = await store.FinishAsync((await store.AskAsync([cards[0].Id], close: true)).Value);

        Assert.Equal((false, false, true, "SKU'su"), (preview.WholeFamily, preview.ClosesByArchive, preview.StockBeforeOpening, preview.CodeLabel));
        Assert.Equal(new SaleStatusDirection(1, 1, 2, 0, 0, 0, 0, null), preview.Close);
        Assert.Equal((JobCompletionKind.Succeeded, null), (done.Kind, done.ErrorCode));
        Assert.Equal(skus.Select(sku => (sku, true)), store.Port.Calls);
        Assert.Equal(0, store.Port.Polls);
        var links = await LinksAsync(store);
        Assert.All(skus, sku => Assert.Equal((Off, ListingSaleState.BySeller, Off), (links[sku].SaleState, links[sku].SaleStateReason, links[sku].PanelSaleRequest)));
        var offers = await OffersOf(store);
        Assert.All(cards[0].Variants, variant => Assert.Equal("INACTIVE", offers[variant.VariantId]));
        Assert.All(cards[1].Variants, variant => Assert.Equal("ACTIVE", offers[variant.VariantId]));
    }

    // Hepsiburada opens no listing whose stock or price is 0, and a stock send would open it by itself: what the paused listing owes
    // goes first, the activation after it.
    [PostgreSqlFact]
    public async Task HepsiburadaActivatesOnlyAfterWhatTheListingOwes()
    {
        var (store, cards) = await ListedAsync(PlatformCodes.Hepsiburada, ListingSaleState.BySeller, Off, ListingSaleState.BySeller, offerStatus: "INACTIVE");
        store.Port.AnswersAtOnce = true;
        await using (var change = fixture.CreateContext())
            await change.InventoryItems.Where(x => x.TenantId == store.TenantId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.OnHand, 2m).SetProperty(x => x.Available, 2m).SetProperty(x => x.ProjectionVersion, 4));
        var job = (await store.AskAsync([cards[0].Id], close: false)).Value;

        var waiting = await store.RunAsync(job);

        Assert.True(waiting.Continues, waiting.ErrorSummary);
        Assert.Contains("fiyat ve stoğu", waiting.ErrorSummary);
        Assert.Empty(store.Port.Calls);
        store.Time.Now += TimeSpan.FromSeconds(30);
        await using (var end = fixture.CreateContext())
            await end.IntegrationJobs.Where(x => x.TenantId == store.TenantId && x.JobType == MarketplaceJobTypes.PriceInventorySync).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Succeeded));
        var (done, _) = await store.FinishAsync(job);

        Assert.Equal((JobCompletionKind.Succeeded, null), (done.Kind, done.ErrorCode));
        Assert.Equal(cards[0].Variants.Select(variant => (variant.Sku, false)).Order(), store.Port.Calls.Order());
        var offers = await OffersOf(store);
        Assert.All(cards[0].Variants, variant => Assert.Equal("ACTIVE", offers[variant.VariantId]));
    }

    // n11 takes the card's stock codes in one product update task and works on it first; the list then shows them Suspended. A
    // suspension of n11's own reason (none named) is not the switch's: the window counts it unknown, either way may go.
    [PostgreSqlFact]
    public async Task N11SuspendsTheCardsStockCodesInOneTask()
    {
        var (store, cards) = await ListedAsync(PlatformCodes.N11, ListingSaleState.Suspended);
        store.Port.PendingPolls = 1;

        var (done, _) = await store.FinishAsync((await store.AskAsync([cards[0].Id], close: true)).Value);

        Assert.Equal((JobCompletionKind.Succeeded, null), (done.Kind, done.ErrorCode));
        Assert.Equal(cards[0].Variants.Select(variant => (variant.Sku, true)).Order(), store.Port.Calls.Order());
        Assert.Equal(2, store.Port.Polls);
        var links = await LinksAsync(store);
        Assert.All(cards[0].Variants, variant => Assert.Equal((Off, ListingSaleState.Suspended, Off), (links[variant.Sku].SaleState, links[variant.Sku].SaleStateReason, links[variant.Sku].PanelSaleRequest)));
        var offers = await OffersOf(store);
        Assert.All(cards[0].Variants, variant => Assert.Equal("INACTIVE", offers[variant.VariantId]));
    }

    // n11 opens first and its stock goes right after (not known to take one while suspended): the call is not held for the stock.
    [PostgreSqlFact]
    public async Task N11OpensFirstAndTheStockFollows()
    {
        var (store, cards) = await ListedAsync(PlatformCodes.N11, ListingSaleState.Suspended, Off, ListingSaleState.Suspended, offerStatus: "INACTIVE");

        var job = (await store.AskAsync([cards[0].Id], close: false)).Value;
        await store.RunAsync(job);

        Assert.Equal(cards[0].Variants.Select(variant => (variant.Sku, false)).Order(), store.Port.Calls.Order());
        var (done, _) = await store.FinishAsync(job);
        Assert.Equal((JobCompletionKind.Succeeded, null), (done.Kind, done.ErrorCode));
        var offers = await OffersOf(store);
        Assert.All(cards[0].Variants, variant => Assert.Equal("ACTIVE", offers[variant.VariantId]));
    }

    // Shopify keeps a model as one product: closing either colour takes the whole product (both cards) to a draft, by its number. Its
    // price and stock keep flowing; a product write of a card then goes without "status", so it stays a draft.
    [PostgreSqlFact]
    public async Task ShopifyTakesTheModelsOneProductToADraft()
    {
        var store = await new SaleStatusStore(fixture, PlatformCodes.Shopify).OpenAsync();
        store.Port.ClosedReason = ListingSaleState.Draft;
        store.Port.AnswersAtOnce = true;
        var cards = await store.AddModelAsync("MZ036", ["Siyah", "Mavi"], "8123456789012", null);

        var preview = await store.PreviewAsync([cards[1].Id]);
        var (done, _) = await store.FinishAsync((await store.AskAsync([cards[1].Id], close: true)).Value);

        // Its price and stock never pause, so nothing waits for an opening (StockBeforeOpening is about paused ones).
        Assert.Equal((true, true, false, false, "ürün numarası"), (preview.WholeFamily, preview.ClosesAsDraft, preview.PausesPriceStock, preview.StockBeforeOpening, preview.CodeLabel));
        Assert.Equal(new SaleStatusDirection(1, 1, 4, 1, 0, 0, 0, null), preview.Close);
        Assert.Equal((JobCompletionKind.Succeeded, null), (done.Kind, done.ErrorCode));
        Assert.Equal([("8123456789012", true)], store.Port.Calls);
        Assert.Equal(["8123456789012"], store.Port.Reads);
        Assert.All((await OffersOf(store)).Values, status => Assert.Equal("ACTIVE", status));
        await using var db = fixture.CreateContext();
        var kept = JsonNode.Parse(await SaleStatusScope.KeptSaleStateAsync(db, store.TenantId, store.Connection.Id, cards[0].Id, PlatformCodes.Shopify, """{"title":"MZ036","status":"ACTIVE"}""",
            CancellationToken.None))!.AsObject();
        Assert.False(kept.ContainsKey("status"));
    }

    // Shopify's list names a draft and nothing of an active product: an opening the list shows without a draft is done, and the card
    // shows nothing waiting.
    [PostgreSqlFact]
    public async Task ShopifyOpensTheDraftAndTheListShowsNoDraft()
    {
        var store = await new SaleStatusStore(fixture, PlatformCodes.Shopify).OpenAsync();
        store.Port.ClosedReason = ListingSaleState.Draft;
        store.Port.AnswersAtOnce = true;
        store.Port.OpenUnmarked = true;
        var cards = await store.AddModelAsync("MZ036", ["Siyah"], "8123456789012", Off, reason: ListingSaleState.Draft);

        var (done, _) = await store.FinishAsync((await store.AskAsync([cards[0].Id], close: false)).Value);

        Assert.Equal((JobCompletionKind.Succeeded, null), (done.Kind, done.ErrorCode));
        Assert.Equal([("8123456789012", false)], store.Port.Calls);
        await using var db = fixture.CreateContext();
        // What Shopify's own read records for an active product: no state (ShopifyHttpClient.MapProduct).
        await db.MarketplaceVariantLinks.Where(x => x.TenantId == store.TenantId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SaleState, (string?)null).SetProperty(x => x.SaleStateReason, (string?)null).SetProperty(x => x.SaleStateReadAt, store.Time.Now));
        var product = await EffectiveCatalog.Products(db).Where(x => x.Id == cards[0].Id).ToListAsync();
        var variants = await db.ProductVariants.AsNoTracking().Where(x => x.ProductId == cards[0].Id).ToListAsync();
        var views = await new ProductViewBuilder(db, store.Time).BuildProductViewsAsync(store.TenantId, product, variants, CancellationToken.None);
        Assert.Null(views.Single().PlatformStatuses!.Single().SaleRequest);
    }
}
