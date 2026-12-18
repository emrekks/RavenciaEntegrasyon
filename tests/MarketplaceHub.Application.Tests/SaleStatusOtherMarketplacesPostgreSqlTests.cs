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
        // What Shopify's read records for an active product (ListingSaleStateReads): no state, its own status kept beside it.
        await db.MarketplaceVariantLinks.Where(x => x.TenantId == store.TenantId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SaleState, (string?)null).SetProperty(x => x.SaleStateReason, ListingSaleState.ListedActive).SetProperty(x => x.SaleStateReadAt, (DateTimeOffset?)null));
        var product = await EffectiveCatalog.Products(db).Where(x => x.Id == cards[0].Id).ToListAsync();
        var variants = await db.ProductVariants.AsNoTracking().Where(x => x.ProductId == cards[0].Id).ToListAsync();
        var views = await new ProductViewBuilder(db, store.Time).BuildProductViewsAsync(store.TenantId, product, variants, CancellationToken.None);
        Assert.Null(views.Single().PlatformStatuses!.Single().SaleRequest);
        // Listed under another status (UNLISTED) or not read: the card keeps showing the request, as the job leaves it unconfirmed.
        await db.MarketplaceVariantLinks.Where(x => x.TenantId == store.TenantId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SaleStateReason, (string?)null));
        var unlisted = await new ProductViewBuilder(db, store.Time).BuildProductViewsAsync(store.TenantId, product, variants, CancellationToken.None);
        Assert.NotNull(unlisted.Single().PlatformStatuses!.Single().SaleRequest);
    }

    private static RemoteOperationLine Refused(string code, string message) => new(code, false, null, "HEPSIBURADA_REQUEST_REJECTED", false, message);

    private static Guid VariantOf(List<SaleStatusStore.Card> cards, string sku) => cards.SelectMany(card => card.Variants).Single(variant => variant.Sku == sku).VariantId;

    // Hepsiburada answers listing by listing: a refusal of the card's first listing is that listing's own; the next one is still
    // asked in the same call and closed. The refused listing's sends come back (it is still open), the closed one's stay paused.
    [PostgreSqlFact]
    public async Task HepsiburadaARefusedListingDoesNotSpeakForTheCardsOthers()
    {
        var (store, cards) = await ListedAsync(PlatformCodes.Hepsiburada, ListingSaleState.BySeller);
        (store.Port.AnswersAtOnce, store.Port.ByLine) = (true, true);
        var skus = cards[0].Variants.Select(variant => variant.Sku).Order(StringComparer.Ordinal).ToList();
        store.Port.Line = code => code == skus[0] ? Refused(code, "Hepsiburada bu SKU ile bir listing bulamadı (HTTP 404), SKU eşleşmesini Platformdan Ürün Çek ile yenileyin.") : null;

        var (done, _) = await store.FinishAsync((await store.AskAsync([cards[0].Id], close: true)).Value);

        Assert.Equal((JobCompletionKind.Blocked, "HEPSIBURADA_SALE_STATUS_PARTIAL_FAILURE"), (done.Kind, done.ErrorCode));
        Assert.Contains("listing bulamadı", done.ErrorSummary);
        Assert.Equal([(skus[0], true), (skus[1], true)], store.Port.Calls);
        var offers = await OffersOf(store);
        Assert.Equal(("ACTIVE", "INACTIVE"), (offers[VariantOf(cards, skus[0])], offers[VariantOf(cards, skus[1])]));
        Assert.Equal((On, Off), (store.Port.Barcodes[skus[0]].State, store.Port.Barcodes[skus[1]].State));
    }

    // The call stopped after the first listing (a refused sign-in): the rest was "not sent", never unclear, and goes again as a unit of
    // its own under its own record. Refused again, the job stops with that listing's paused sends back; the owner's retry sends it.
    [PostgreSqlFact]
    public async Task HepsiburadaAsksAListingTheCallNeverSentAgainOnItsOwn()
    {
        var (store, cards) = await ListedAsync(PlatformCodes.Hepsiburada, ListingSaleState.BySeller);
        (store.Port.AnswersAtOnce, store.Port.ByLine) = (true, true);
        var skus = cards[0].Variants.Select(variant => variant.Sku).Order(StringComparer.Ordinal).ToList();
        var signInRefused = true;
        store.Port.Line = code => code == skus[1] && store.Port.Calls.Count(call => call.Code == skus[1]) == 1
            ? new RemoteOperationLine(code, false, null, SaleStatusAnswers.NotSentCode, false, "Gönderilmedi: Hepsiburada HTTP 401.") : null;
        store.Port.Answer = code => code == skus[1] && signInRefused ? new AdapterError(AdapterErrorClass.Authentication, "HEPSIBURADA_CREDENTIALS_REJECTED", "Hepsiburada HTTP 401.", 401, null, null) : null;
        var job = (await store.AskAsync([cards[0].Id], close: true)).Value;

        var (stopped, _) = await store.FinishAsync(job);
        var units = (await store.PayloadAsync(job)).Units!;
        var paused = await OffersOf(store);

        Assert.Equal((JobCompletionKind.Blocked, "HEPSIBURADA_CREDENTIALS_REJECTED"), (stopped.Kind, stopped.ErrorCode));
        Assert.Equal([(skus[0], true), (skus[1], true), (skus[1], true)], store.Port.Calls);
        Assert.Equal([(skus[0], SaleStatusUnitResults.Accepted), (skus[1], null)], units.Select(unit => (string.Join(",", unit.Codes), unit.Result)));
        Assert.Equal($"{cards[0].Id:N}-n1", units[1].Key);
        Assert.Equal(("INACTIVE", "ACTIVE"), (paused[VariantOf(cards, skus[0])], paused[VariantOf(cards, skus[1])]));

        signInRefused = false;
        var (done, _) = await store.FinishAsync(job);

        Assert.Equal((JobCompletionKind.Succeeded, null), (done.Kind, done.ErrorCode));
        Assert.Equal((skus[1], true), store.Port.Calls[^1]);
        Assert.Equal(4, store.Port.Calls.Count);
        var offers = await OffersOf(store);
        Assert.All(cards[0].Variants, variant => Assert.Equal("INACTIVE", offers[variant.VariantId]));
        var links = await LinksAsync(store);
        Assert.All(skus, sku => Assert.Equal((Off, Off), (links[sku].SaleState, links[sku].PanelSaleRequest)));
    }

    // A refused opening after its owed stock went: a stock send opens a Hepsiburada listing by itself (FAQ 8), so its offers are paused
    // again only when the list reads the listing closed; read on sale, the sends go on and the owner is told.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HepsiburadaARefusedOpeningIsPausedAgainOnlyWhenTheListReadsItClosed(bool openedByTheStock)
    {
        var (store, cards) = await ListedAsync(PlatformCodes.Hepsiburada, ListingSaleState.BySeller, Off, ListingSaleState.BySeller, offerStatus: "INACTIVE");
        (store.Port.AnswersAtOnce, store.Port.ByLine) = (true, true);
        var skus = cards[0].Variants.Select(variant => variant.Sku).Order(StringComparer.Ordinal).ToList();
        store.Port.Line = code => code == skus[0]
            ? Refused(code, "Hepsiburada listingi satışa açmayı kabul etmedi (HTTP 400); neden stoğun ya da fiyatın 0 olması olabilir, Hepsiburada stoğu ya da fiyatı 0 olan listingi açmaz.")
            : null;
        store.Port.OnCall = () =>
        {
            if (openedByTheStock) store.Port.Barcodes[skus[0]] = (On, null);
        };
        await using (var change = fixture.CreateContext())
            await change.InventoryItems.Where(x => x.TenantId == store.TenantId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.OnHand, 2m).SetProperty(x => x.Available, 2m).SetProperty(x => x.ProjectionVersion, 4));
        var job = (await store.AskAsync([cards[0].Id], close: false)).Value;
        Assert.True((await store.RunAsync(job)).Continues);
        store.Time.Now += TimeSpan.FromSeconds(30);
        await using (var end = fixture.CreateContext())
            await end.IntegrationJobs.Where(x => x.TenantId == store.TenantId && x.JobType == MarketplaceJobTypes.PriceInventorySync).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Succeeded));

        var (done, _) = await store.FinishAsync(job);

        Assert.Equal((JobCompletionKind.Blocked, "HEPSIBURADA_SALE_STATUS_PARTIAL_FAILURE"), (done.Kind, done.ErrorCode));
        var offers = await OffersOf(store);
        Assert.Equal(openedByTheStock ? "ACTIVE" : "INACTIVE", offers[VariantOf(cards, skus[0])]);
        Assert.Equal("ACTIVE", offers[VariantOf(cards, skus[1])]);
        Assert.Equal(openedByTheStock, done.ErrorSummary!.Contains("yine de satışta gösteriyor", StringComparison.Ordinal));
        var unit = Assert.Single((await store.PayloadAsync(job)).Units!);
        Assert.Null(unit.Recheck);
    }

    // A closing Hepsiburada said yes to but the list still shows on sale: resuming its sends would open the listing, so they stay paused
    // and the job goes to review.
    [PostgreSqlFact]
    public async Task HepsiburadaAClosingTheListStillShowsOpenKeepsItsSendsPaused()
    {
        var (store, cards) = await ListedAsync(PlatformCodes.Hepsiburada, ListingSaleState.BySeller);
        (store.Port.AnswersAtOnce, store.Port.Applies) = (true, false);

        var (done, _) = await store.FinishAsync((await store.AskAsync([cards[0].Id], close: true)).Value);

        Assert.Equal((JobCompletionKind.ManualReview, "HEPSIBURADA_SALE_STATUS_NOT_APPLIED"), (done.Kind, done.ErrorCode));
        Assert.Contains("duraklatılmış kaldı", done.ErrorSummary);
        Assert.DoesNotContain(" · ", done.ErrorSummary);
        var offers = await OffersOf(store);
        Assert.All(cards[0].Variants, variant => Assert.Equal("INACTIVE", offers[variant.VariantId]));
        Assert.All(cards[1].Variants, variant => Assert.Equal("ACTIVE", offers[variant.VariantId]));
    }

    // A product write that needs an active offer for every variant says, where some are paused, that the product may be closed for sale
    // there and how to go on.
    [PostgreSqlFact]
    public async Task APausedOfferIsNamedWhenAProductWriteNeedsAnActiveOne()
    {
        var (store, cards) = await ListedAsync(PlatformCodes.Hepsiburada, ListingSaleState.BySeller, Off, ListingSaleState.BySeller, offerStatus: "INACTIVE");
        await using var db = fixture.CreateContext();

        var paused = await SaleStatusScope.OfferRequiredMessageAsync(db, store.TenantId, store.Connection.Id, [.. cards[0].Variants.Select(variant => variant.VariantId)], PlatformCodes.Hepsiburada, "'da",
            CancellationToken.None);
        var missing = await SaleStatusScope.OfferRequiredMessageAsync(db, store.TenantId, store.Connection.Id, [Guid.NewGuid()], PlatformCodes.Hepsiburada, "'da", CancellationToken.None);

        Assert.Equal("Her varyant için etkin Hepsiburada fiyat teklifi gerekir; 2 varyantın teklifi duraklatılmış, ürün Hepsiburada'da satışa kapalı olabilir, önce Pazaryerinde Satışa Aç ile açıp sonra güncelleyin.", paused);
        Assert.Equal("Her varyant için etkin Hepsiburada fiyat teklifi gerekir.", missing);
    }

    // Only a product whose own status reads ACTIVE is open as far as the job's read goes: one listed UNLISTED (or under a status Shopify
    // adds later) is not taken as open, the request stays unconfirmed.
    [PostgreSqlFact]
    public async Task ShopifyAnOpeningListedWithoutAnActiveStatusStaysUnconfirmed()
    {
        var store = await new SaleStatusStore(fixture, PlatformCodes.Shopify).OpenAsync();
        store.Port.ClosedReason = ListingSaleState.Draft;
        (store.Port.AnswersAtOnce, store.Port.OpenUnmarked, store.Port.ListsActive) = (true, true, false);
        var cards = await store.AddModelAsync("MZ036", ["Siyah"], "8123456789012", Off, reason: ListingSaleState.Draft);

        var (done, _) = await store.FinishAsync((await store.AskAsync([cards[0].Id], close: false)).Value);

        Assert.Equal((JobCompletionKind.Succeeded, "SHOPIFY_SALE_STATUS_UNCONFIRMED"), (done.Kind, done.ErrorCode));
    }

    // "Manuel Yeniden Dene" after Hepsiburada refused every listing inside an answered call: the call's record stays, so the unit goes
    // again under a record of its own (Attempt) instead of being stopped as unclear.
    [PostgreSqlFact]
    public async Task HepsiburadaAListingRefusedInsideAnAnswerIsSentAgainWhenTheOwnerRetries()
    {
        var (store, cards) = await ListedAsync(PlatformCodes.Hepsiburada, ListingSaleState.BySeller);
        (store.Port.AnswersAtOnce, store.Port.ByLine) = (true, true);
        store.Port.Line = code => Refused(code, "Hepsiburada listingi satışa kapatmayı kabul etmedi (HTTP 400).");
        var job = (await store.AskAsync([cards[0].Id], close: true)).Value;
        var (refused, _) = await store.FinishAsync(job);
        store.Port.Line = _ => null;

        var (done, _) = await store.FinishAsync(job);

        Assert.Equal((JobCompletionKind.Blocked, "HEPSIBURADA_SALE_STATUS_REJECTED"), (refused.Kind, refused.ErrorCode));
        Assert.Equal((JobCompletionKind.Succeeded, null), (done.Kind, done.ErrorCode));
        Assert.Equal(4, store.Port.Calls.Count);
        Assert.Equal(1, Assert.Single((await store.PayloadAsync(job)).Units!).Attempt);
        var offers = await OffersOf(store);
        Assert.All(cards[0].Variants, variant => Assert.Equal("INACTIVE", offers[variant.VariantId]));
    }

    // An opening whose owed stock already went to the listing (Hepsiburada opens a closed listing on a stock send by itself) and whose
    // own call then meets an error of the call (a refused access, a quota, the panel's circuit): the listing may be on sale, so its
    // brought-back offers stay, and the job and the issue say so.
    private async Task<(SaleStatusStore Store, List<SaleStatusStore.Card> Cards, Guid Job)> OpeningAfterItsStockAsync()
    {
        var (store, cards) = await ListedAsync(PlatformCodes.Hepsiburada, ListingSaleState.BySeller, Off, ListingSaleState.BySeller, offerStatus: "INACTIVE");
        (store.Port.AnswersAtOnce, store.Port.ByLine) = (true, true);
        await using (var change = fixture.CreateContext())
            await change.InventoryItems.Where(x => x.TenantId == store.TenantId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.OnHand, 2m).SetProperty(x => x.Available, 2m).SetProperty(x => x.ProjectionVersion, 4));
        var job = (await store.AskAsync([cards[0].Id], close: false)).Value;
        Assert.True((await store.RunAsync(job)).Continues);
        store.Time.Now += TimeSpan.FromSeconds(30);
        await using (var end = fixture.CreateContext())
            await end.IntegrationJobs.Where(x => x.TenantId == store.TenantId && x.JobType == MarketplaceJobTypes.PriceInventorySync).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Succeeded));
        return (store, cards, job);
    }

    [PostgreSqlTheory]
    [InlineData("HEPSIBURADA_ACCESS_FORBIDDEN")]
    [InlineData("HEPSIBURADA_RATE_LIMITED")]
    [InlineData("HEPSIBURADA_LOCAL_CIRCUIT_OPEN")]
    public async Task HepsiburadaAnOpeningWhoseStockWentKeepsItsSendsWhenItsCallFails(string code)
    {
        var (store, cards, job) = await OpeningAfterItsStockAsync();
        store.Port.Answer = _ => code == "HEPSIBURADA_ACCESS_FORBIDDEN"
            ? new AdapterError(AdapterErrorClass.Authentication, code, "Hepsiburada HTTP 403: erişim reddedildi.", 403, null, null)
            : new AdapterError(AdapterErrorClass.RateLimit, code, "Hepsiburada istek sınırı.", 429, TimeSpan.FromSeconds(5), null);

        var stopped = await store.RunAsync(job);

        Assert.Equal(code == "HEPSIBURADA_ACCESS_FORBIDDEN" ? JobCompletionKind.Blocked : JobCompletionKind.Retry, stopped.Kind);
        Assert.Contains("stok gönderimiyle açılmış olabilir, stok gönderimi sürüyor", stopped.ErrorSummary);
        var offers = await OffersOf(store);
        Assert.All(cards[0].Variants, variant => Assert.Equal("ACTIVE", offers[variant.VariantId]));
        var unit = Assert.Single((await store.PayloadAsync(job)).Units!);
        Assert.Equal((null, 2), (unit.Result, unit.OffersMoved?.Count));
        await using var db = fixture.CreateContext();
        var issues = await db.OperationalIssues.AsNoTracking().Where(x => x.TenantId == store.TenantId && x.Code == "HEPSIBURADA_SALE_STATUS_NOT_SENT_STOCK_SENT").ToListAsync();
        Assert.Equal(2, issues.Count);
        Assert.All(issues, issue => Assert.Contains("stok gönderimiyle açılmış olabilir", issue.Summary));
    }

    // An opening Hepsiburada said yes to for one listing (the list still shows it closed) and refused for another the stock opened:
    // only the asked listing's sends are paused again; the refused one read on sale keeps them, and the job says both.
    [PostgreSqlFact]
    public async Task HepsiburadaOnlyTheAskedListingIsPausedAgainWhenTheListStillShowsItClosed()
    {
        var (store, cards, job) = await OpeningAfterItsStockAsync();
        var skus = cards[0].Variants.Select(variant => variant.Sku).Order(StringComparer.Ordinal).ToList();
        store.Port.Applies = false;
        store.Port.Line = code => code == skus[0] ? Refused(code, "Hepsiburada listingi satışa açmayı kabul etmedi (HTTP 400).") : null;
        store.Port.OnCall = () => store.Port.Barcodes[skus[0]] = (On, null);

        var (done, _) = await store.FinishAsync(job);

        Assert.Equal((JobCompletionKind.ManualReview, "HEPSIBURADA_SALE_STATUS_NOT_APPLIED"), (done.Kind, done.ErrorCode));
        Assert.Contains("hâlâ satışa kapalı gösteriyor", done.ErrorSummary);
        Assert.Contains("yine de satışta gösteriyor", done.ErrorSummary);
        var offers = await OffersOf(store);
        Assert.Equal(("ACTIVE", "INACTIVE"), (offers[VariantOf(cards, skus[0])], offers[VariantOf(cards, skus[1])]));
    }

    // A refused opening whose listing the list never names as on sale or closed by the seller (a price of 0): its sends stay and the
    // job says the state could not be read.
    [PostgreSqlFact]
    public async Task HepsiburadaARefusedOpeningTheListCannotPlaceKeepsItsSendsAndSaysSo()
    {
        var (store, cards, job) = await OpeningAfterItsStockAsync();
        var skus = cards[0].Variants.Select(variant => variant.Sku).Order(StringComparer.Ordinal).ToList();
        store.Port.Line = code => code == skus[0] ? Refused(code, "Hepsiburada listingi satışa açmayı kabul etmedi (HTTP 400).") : null;
        store.Port.OnCall = () => store.Port.Barcodes[skus[0]] = (Off, ListingSaleState.PriceZero);

        var (done, _) = await store.FinishAsync(job);

        Assert.Equal((JobCompletionKind.Blocked, "HEPSIBURADA_SALE_STATUS_PARTIAL_FAILURE"), (done.Kind, done.ErrorCode));
        Assert.Contains("listedeki durumu okunamadı", done.ErrorSummary);
        var offers = await OffersOf(store);
        Assert.All(cards[0].Variants, variant => Assert.Equal("ACTIVE", offers[variant.VariantId]));
        Assert.Equal([skus[0]], Assert.Single((await store.PayloadAsync(job)).Units!).Recheck!);
    }

    // Every listing of an opening refused: the list is read after the same wait as for an accepted one, not at once.
    [PostgreSqlFact]
    public async Task HepsiburadaAWhollyRefusedOpeningIsReadAfterTheUsualWait()
    {
        var (store, cards, job) = await OpeningAfterItsStockAsync();
        store.Port.Line = code => Refused(code, "Hepsiburada listingi satışa açmayı kabul etmedi (HTTP 400).");

        var written = await store.RunAsync(job);
        var reads = store.Port.Reads.Count;

        Assert.True(written.Continues, written.ErrorSummary);
        Assert.Equal(SaleStatusJobService.ReadWaits[0], written.RetryAfter);
        var (done, _) = await store.FinishAsync(job);
        Assert.Equal((JobCompletionKind.Blocked, "HEPSIBURADA_SALE_STATUS_REJECTED"), (done.Kind, done.ErrorCode));
        Assert.True(store.Port.Reads.Count > reads);
        var offers = await OffersOf(store);
        Assert.All(cards[0].Variants, variant => Assert.Equal("INACTIVE", offers[variant.VariantId]));
    }

    // The call stopped on a quota after the first listing: the rest waits the quota's own Retry-After and is never asked in this turn.
    [PostgreSqlFact]
    public async Task HepsiburadaListingsAQuotaLeftUnsentWaitItsRetryAfter()
    {
        var (store, cards) = await ListedAsync(PlatformCodes.Hepsiburada, ListingSaleState.BySeller);
        (store.Port.AnswersAtOnce, store.Port.ByLine) = (true, true);
        var skus = cards[0].Variants.Select(variant => variant.Sku).Order(StringComparer.Ordinal).ToList();
        store.Port.Line = code => code == skus[1] && store.Port.Calls.Count(call => call.Code == skus[1]) == 1
            ? SaleStatusAnswers.NotSent(code, "Hepsiburada istek sınırına ulaşıldı", TimeSpan.FromSeconds(7)) : null;
        var job = (await store.AskAsync([cards[0].Id], close: true)).Value;

        var waiting = await store.RunAsync(job);

        Assert.Equal((JobCompletionKind.Retry, "HEPSIBURADA_SALE_STATUS_NOT_SENT_WAIT", TimeSpan.FromSeconds(7)), (waiting.Kind, waiting.ErrorCode, waiting.RetryAfter));
        Assert.Equal([(skus[0], true), (skus[1], true)], store.Port.Calls);
        var (done, _) = await store.FinishAsync(job);
        Assert.Equal((JobCompletionKind.Succeeded, null), (done.Kind, done.ErrorCode));
        Assert.Equal((skus[1], true), store.Port.Calls[^1]);
        var offers = await OffersOf(store);
        Assert.All(cards[0].Variants, variant => Assert.Equal("INACTIVE", offers[variant.VariantId]));
    }

    // "Manuel Yeniden Dene" on a partly refused card: the refused listing goes again as a unit of its own; the closed one is only read.
    [PostgreSqlFact]
    public async Task HepsiburadaARefusedListingOfAPartlyDoneCardIsSentAgainOnRetry()
    {
        var (store, cards) = await ListedAsync(PlatformCodes.Hepsiburada, ListingSaleState.BySeller);
        (store.Port.AnswersAtOnce, store.Port.ByLine) = (true, true);
        var skus = cards[0].Variants.Select(variant => variant.Sku).Order(StringComparer.Ordinal).ToList();
        store.Port.Line = code => code == skus[0] ? Refused(code, "Hepsiburada listingi satışa kapatmayı kabul etmedi (HTTP 400).") : null;
        var job = (await store.AskAsync([cards[0].Id], close: true)).Value;
        var (partly, _) = await store.FinishAsync(job);
        store.Port.Line = _ => null;

        var (done, _) = await store.FinishAsync(job);

        Assert.Equal("HEPSIBURADA_SALE_STATUS_PARTIAL_FAILURE", partly.ErrorCode);
        Assert.Equal((JobCompletionKind.Succeeded, null), (done.Kind, done.ErrorCode));
        Assert.Equal([(skus[0], true), (skus[1], true), (skus[0], true)], store.Port.Calls);
        var units = (await store.PayloadAsync(job)).Units!;
        Assert.Equal([($"{cards[0].Id:N}", skus[1], SaleStatusUnitResults.Accepted), ($"{cards[0].Id:N}-r1", skus[0], SaleStatusUnitResults.Accepted)],
            units.Select(unit => (unit.Key, string.Join(",", unit.Codes), unit.Result)));
        var offers = await OffersOf(store);
        Assert.All(cards[0].Variants, variant => Assert.Equal("INACTIVE", offers[variant.VariantId]));
    }

    private async Task StockSentAsync(SaleStatusStore store)
    {
        await using var end = fixture.CreateContext();
        await end.IntegrationJobs.Where(x => x.TenantId == store.TenantId && x.JobType == MarketplaceJobTypes.PriceInventorySync).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Succeeded));
    }

    // "Manuel Yeniden Dene" on a partly refused opening: the refused listing's brought-back offers go with it to its own unit, so when its
    // second opening is refused too and the list reads it closed they are paused again; the unit left behind reads the list by a code
    // it still holds.
    [PostgreSqlFact]
    public async Task HepsiburadaARetriedRefusedListingTakesItsOffersAndTheUnitKeepsAReadableCode()
    {
        var (store, cards, job) = await OpeningAfterItsStockAsync();
        var skus = cards[0].Variants.Select(variant => variant.Sku).Order(StringComparer.Ordinal).ToList();
        store.Port.Line = code => code == skus[0] ? Refused(code, "Hepsiburada listingi satışa açmayı kabul etmedi (HTTP 400).") : null;
        store.Port.OnCall = () => store.Port.Barcodes[skus[0]] = (On, null);
        var (partly, _) = await store.FinishAsync(job);
        store.Port.OnCall = () => store.Port.Barcodes[skus[0]] = (Off, ListingSaleState.BySeller);

        await store.RunAsync(job);
        await StockSentAsync(store);
        var (done, _) = await store.FinishAsync(job);

        Assert.Equal("HEPSIBURADA_SALE_STATUS_PARTIAL_FAILURE", partly.ErrorCode);
        Assert.Equal("HEPSIBURADA_SALE_STATUS_PARTIAL_FAILURE", done.ErrorCode);
        var units = (await store.PayloadAsync(job)).Units!;
        Assert.Equal([(skus[1], skus[1]), (skus[0], skus[0])], units.Select(unit => (string.Join(",", unit.Codes), unit.ReadCode)));
        Assert.Equal($"{cards[0].Id:N}-r1", units[1].Key);
        var offers = await OffersOf(store);
        Assert.Equal(("INACTIVE", "ACTIVE"), (offers[VariantOf(cards, skus[0])], offers[VariantOf(cards, skus[1])]));
    }

    // An opening whose owed stock is still queued or being sent after the four-hour wait: given up, but the send may still open the
    // Hepsiburada listing by itself, so its brought-back offers stay and the job says so.
    [PostgreSqlFact]
    public async Task HepsiburadaAnOpeningGivenUpWhileItsStockStillGoesKeepsItsSends()
    {
        var (store, cards) = await ListedAsync(PlatformCodes.Hepsiburada, ListingSaleState.BySeller, Off, ListingSaleState.BySeller, offerStatus: "INACTIVE");
        store.Port.AnswersAtOnce = true;
        await using (var change = fixture.CreateContext())
            await change.InventoryItems.Where(x => x.TenantId == store.TenantId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.OnHand, 2m).SetProperty(x => x.Available, 2m).SetProperty(x => x.ProjectionVersion, 4));
        var job = (await store.AskAsync([cards[0].Id], close: false)).Value;
        Assert.True((await store.RunAsync(job)).Continues);
        store.Time.Now += SaleStatusJobService.StockWait + TimeSpan.FromMinutes(1);

        var (done, _) = await store.FinishAsync(job);

        Assert.Equal((JobCompletionKind.ManualReview, "HEPSIBURADA_SALE_STATUS_STOCK_NOT_SENT"), (done.Kind, done.ErrorCode));
        Assert.Equal($"1 ürünün fiyat ve stok gönderimi dört saatte bitmedi, hâlâ sürüyor; Hepsiburada listingi bu gönderimle kendiliğinden açılabilir: {cards[0].Model}.", done.ErrorSummary);
        Assert.DoesNotContain("gönderilemedi", done.ErrorSummary);
        Assert.Empty(store.Port.Calls);
        var offers = await OffersOf(store);
        Assert.All(cards[0].Variants, variant => Assert.Equal("ACTIVE", offers[variant.VariantId]));
    }

    // "Manuel Yeniden Dene" on a partly refused Pazarama card: the refused barcode goes again as a unit of its own.
    [PostgreSqlFact]
    public async Task PazaramaARefusedBarcodeOfAPartlyDoneCardIsSentAgainOnRetry()
    {
        var store = await new SaleStatusStore(fixture, PlatformCodes.Pazarama).OpenAsync();
        store.Port.ByLine = true;
        var cards = await store.AddModelAsync("MZ036", ["Siyah"], null, On);
        var skus = cards[0].Variants.Select(variant => variant.Sku).Order(StringComparer.Ordinal).ToList();
        store.Port.Line = code => code == skus[0] ? new RemoteOperationLine(code, false, null, "PAZARAMA_REJECTED", false, "Ürün bulunamadı") : null;
        var job = (await store.AskAsync([cards[0].Id], close: true)).Value;
        var (partly, _) = await store.FinishAsync(job);
        store.Port.Line = _ => null;

        var (done, _) = await store.FinishAsync(job);

        Assert.Equal("PAZARAMA_SALE_STATUS_PARTIAL_FAILURE", partly.ErrorCode);
        Assert.Equal(JobCompletionKind.Succeeded, done.Kind);
        Assert.Equal([skus[0], skus[1], skus[0]], store.Port.Calls.Select(call => call.Code));
        var units = (await store.PayloadAsync(job)).Units!;
        Assert.Equal([($"{cards[0].Id:N}", skus[1]), ($"{cards[0].Id:N}-r1", skus[0])], units.Select(unit => (unit.Key, string.Join(",", unit.Codes))));
        var offers = await OffersOf(store);
        Assert.All(cards[0].Variants, variant => Assert.Equal("INACTIVE", offers[variant.VariantId]));
    }
}
