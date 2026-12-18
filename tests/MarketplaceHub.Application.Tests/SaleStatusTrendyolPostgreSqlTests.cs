using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// "Pazaryerinde Satışa Aç / Kapat" on Trendyol (owner, 17 Dec 2026): closing archives the card's barcodes, opening takes them out
// of the archive. The link keeps Trendyol's variantId as its id and the barcode beside it; the request names the barcode, and
// Trendyol answers with a batch whose result is read until it is there.
[Collection("postgres-integration")]
public sealed class SaleStatusTrendyolPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string On = ListingSaleState.OnSale;
    private const string Off = ListingSaleState.OffSale;

    private async Task<(SaleStatusStore Store, List<SaleStatusStore.Card> Cards)> TrendyolAsync(string? state = On, string? reason = null, Func<string, string?>? barcodeOf = null)
    {
        var store = await new SaleStatusStore(fixture, PlatformCodes.Trendyol).OpenAsync();
        return (store, await store.AddModelAsync("MZ036", ["Siyah", "Mavi"], null, state, reason: reason, barcodeOf: barcodeOf ?? (sku => sku)));
    }

    private async Task<List<MarketplaceVariantLink>> LinksAsync(SaleStatusStore store)
    {
        await using var db = fixture.CreateContext();
        return await db.MarketplaceVariantLinks.AsNoTracking().Where(x => x.TenantId == store.TenantId).ToListAsync();
    }

    private async Task<Dictionary<Guid, string>> OffersOf(SaleStatusStore store)
    {
        await using var db = fixture.CreateContext();
        return await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == store.TenantId).ToDictionaryAsync(x => x.VariantId, x => x.Status);
    }

    private async Task<PlatformSaleRequestView?> MarkAsync(SaleStatusStore store, Guid card)
    {
        await using var db = fixture.CreateContext();
        var product = await EffectiveCatalog.Products(db).Where(x => x.Id == card).ToListAsync();
        var variants = await db.ProductVariants.AsNoTracking().Where(x => x.ProductId == card).ToListAsync();
        var views = await new ProductViewBuilder(db, store.Time).BuildProductViewsAsync(store.TenantId, product, variants, CancellationToken.None);
        return views.Single().PlatformStatuses!.Single().SaleRequest;
    }

    // The selected card's barcodes go, never Trendyol's variantIds; the job waits for the batch, then the list shows the archive.
    [PostgreSqlFact]
    public async Task ClosingArchivesTheCardsBarcodesAndWaitsForTheBatch()
    {
        var (store, cards) = await TrendyolAsync();
        store.Port.PendingPolls = 2;
        var barcodes = cards[0].Variants.Select(variant => variant.Sku).Order(StringComparer.Ordinal).ToList();

        var preview = await store.PreviewAsync([cards[0].Id]);
        var job = (await store.AskAsync([cards[0].Id], close: true)).Value;
        var first = await store.RunAsync(job);

        Assert.True(preview.ClosesByArchive);
        Assert.Equal(new SaleStatusDirection(1, 1, 2, 0, 0, 0, 0, null), preview.Close);
        Assert.Equal(1, preview.Open.AlreadyModels);
        Assert.True(first.Continues, first.ErrorSummary);
        Assert.Contains("hazırlanıyor", first.ErrorSummary);
        Assert.Equal(barcodes.Select(code => (code, true)), store.Port.Calls);
        var pending = Assert.Single((await store.PayloadAsync(job)).Units!);
        Assert.Equal(SaleStatusUnitResults.Pending, pending.Result);
        Assert.Equal(barcodes, pending.Sent);
        Assert.All(await LinksAsync(store), link => Assert.Null(link.PanelSaleRequest));
        // Paused before the call: no price or stock goes while Trendyol may be archiving it.
        var paused = await OffersOf(store);
        Assert.All(cards[0].Variants, variant => Assert.Equal("INACTIVE", paused[variant.VariantId]));

        var (done, _) = await store.FinishAsync(job);

        Assert.Equal((JobCompletionKind.Succeeded, null), (done.Kind, done.ErrorCode));
        Assert.Equal(2, store.Port.Calls.Count);
        Assert.Equal(3, store.Port.Polls);
        var links = (await LinksAsync(store)).ToDictionary(link => link.ExternalBarcode!);
        Assert.All(barcodes, code => Assert.Equal((Off, ListingSaleState.Archived, Off), (links[code].SaleState, links[code].SaleStateReason, links[code].PanelSaleRequest)));
        Assert.All(cards[1].Variants, variant => Assert.Null(links[variant.Sku].PanelSaleRequest));
        Assert.Null(await MarkAsync(store, cards[0].Id));
        // A closed product takes no price or stock from the panel (no send may open it behind the owner's back); the other card does.
        await using var db = fixture.CreateContext();
        var offers = await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == store.TenantId).ToDictionaryAsync(x => x.VariantId, x => x.Status);
        Assert.All(cards[0].Variants, variant => Assert.Equal("INACTIVE", offers[variant.VariantId]));
        Assert.All(cards[1].Variants, variant => Assert.Equal("ACTIVE", offers[variant.VariantId]));
        Assert.True(await SaleStatusScope.PausedByPanelAsync(db, store.TenantId, store.Connection.Id, cards[0].Variants[0].VariantId, CancellationToken.None));
    }

    // A variant without stock is not on sale on Trendyol but not archived: opening it changes nothing, closing it does. A block of
    // Trendyol's own (blacklisted) says nothing of the archive, so either request may go.
    [PostgreSqlFact]
    public async Task OnlyAnArchiveIsAClosing()
    {
        var store = await new SaleStatusStore(fixture, PlatformCodes.Trendyol).OpenAsync();
        var empty = await store.AddModelAsync("STOK0", ["Siyah"], null, Off, reason: ListingSaleState.StockZero, barcodeOf: sku => sku);
        var archived = await store.AddModelAsync("ARSIV", ["Siyah"], null, Off, reason: ListingSaleState.Archived, barcodeOf: sku => sku);
        var blocked = await store.AddModelAsync("KARA", ["Siyah"], null, Off, reason: ListingSaleState.Blacklisted, barcodeOf: sku => sku);

        var (stockZero, inArchive, blacklisted) = (await store.PreviewAsync([empty[0].Id]), await store.PreviewAsync([archived[0].Id]), await store.PreviewAsync([blocked[0].Id]));

        Assert.Equal((0, 1, 1, 0), (stockZero.Open.Models, stockZero.Open.AlreadyModels, stockZero.Close.Models, stockZero.Close.AlreadyModels));
        Assert.Equal((1, 0, 0, 1), (inArchive.Open.Models, inArchive.Open.AlreadyModels, inArchive.Close.Models, inArchive.Close.AlreadyModels));
        Assert.Equal((1, 1), (blacklisted.Open.Models, blacklisted.Close.Models));
    }

    // Out of the archive with a stock of 0, Trendyol lists it not on sale: the opening did what it asked, and no mark says otherwise.
    [PostgreSqlFact]
    public async Task AnOpeningOfAProductWithoutStockIsDone()
    {
        var (store, cards) = await TrendyolAsync(Off, ListingSaleState.Archived);
        foreach (var variant in cards[0].Variants) store.Port.OpensWithoutStock.Add(variant.Sku);

        var (done, _) = await store.FinishAsync((await store.AskAsync([cards[0].Id], close: false)).Value);

        Assert.Equal((JobCompletionKind.Succeeded, null), (done.Kind, done.ErrorCode));
        var opened = (await LinksAsync(store)).Where(link => cards[0].Variants.Any(variant => variant.Sku == link.ExternalBarcode)).ToList();
        Assert.All(opened, link => Assert.Equal((Off, ListingSaleState.StockZero, On), (link.SaleState, link.SaleStateReason, link.PanelSaleRequest)));
        Assert.Null(await MarkAsync(store, cards[0].Id));
    }

    // A list that leaves archived products out unless asked: the read asks again with archived=true instead of calling it missing.
    [PostgreSqlFact]
    public async Task AnArchivedProductIsReadWithTheArchiveFilter()
    {
        var (store, cards) = await TrendyolAsync();
        store.Port.HidesArchived = true;

        var (done, _) = await store.FinishAsync((await store.AskAsync([cards[0].Id], close: true)).Value);

        Assert.Equal((JobCompletionKind.Succeeded, null), (done.Kind, done.ErrorCode));
        // The card's barcodes are read together, the second time with status=archived.
        Assert.Equal([false, true], store.Port.ArchivedReads);
        Assert.Equal(2, store.Port.Reads.Count);
    }

    // A read that fails leaves the round without an answer: the next round reads every barcode again, never a mix of two rounds.
    [PostgreSqlFact]
    public async Task AFailedReadLeavesTheRoundOpenAndTheNextRoundReadsAllAgain()
    {
        var (store, cards) = await TrendyolAsync();
        var (named, hidden) = (cards[0].Variants[1].Sku, cards[0].Variants[0].Sku);
        store.Port.NotListedPlain.Add(hidden);
        var fails = 1;
        store.Port.ArchivedReadAnswer = () => fails-- > 0 ? new AdapterError(AdapterErrorClass.TransientNetwork, "TRENDYOL_TIMEOUT", "Trendyol zaman aşımı.", null, null, null) : null;

        var job = (await store.AskAsync([cards[0].Id], close: true)).Value;
        var (done, _) = await store.FinishAsync(job);

        Assert.Equal((JobCompletionKind.Succeeded, null), (done.Kind, done.ErrorCode));
        var both = string.Join(',', new[] { named, hidden }.Order(StringComparer.Ordinal));
        // A round's barcodes are read together: what round one found is not mixed with what round two finds.
        Assert.Equal([both, hidden, both, hidden], store.Port.Reads);
        Assert.Null(Assert.Single((await store.PayloadAsync(job)).Units!).Seen);
    }

    // The other direction pressed while Trendyol still works on the first request: the second waits for that answer before it
    // sends, and the first answer writes no mark on the barcodes the second request owns. Either order.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASecondClickWaitsForTheFirstBatchAndKeepsItsOwnMark(bool closeFirst)
    {
        var (store, cards) = closeFirst ? await TrendyolAsync() : await TrendyolAsync(Off, ListingSaleState.Archived);
        store.Port.PendingPolls = int.MaxValue;
        var first = (await store.AskAsync([cards[0].Id], close: closeFirst)).Value;
        Assert.True((await store.RunAsync(first)).Continues);
        store.Time.Now += TimeSpan.FromSeconds(5);
        var second = (await store.AskAsync([cards[0].Id], close: !closeFirst, "click-2")).Value;
        Assert.NotEqual(first, second);

        var waiting = await store.RunAsync(second);

        Assert.True(waiting.Continues, waiting.ErrorSummary);
        Assert.Contains("önceki isteğin sonucu bekleniyor", waiting.ErrorSummary);
        Assert.Equal(2, store.Port.Calls.Count);

        store.Port.PendingPolls = 0;
        store.Time.Now += TimeSpan.FromSeconds(10);
        await store.FinishAsync(first);
        var asked = (await LinksAsync(store)).Where(link => cards[0].Variants.Any(variant => variant.Sku == link.ExternalBarcode)).ToList();
        Assert.All(asked, link => Assert.Null(link.PanelSaleRequest));

        // An opening after the closing first sends the stock the closing paused; that send is taken here.
        await store.RunAsync(second);
        store.Time.Now += TimeSpan.FromSeconds(30);
        await using (var db = fixture.CreateContext())
            await db.IntegrationJobs.Where(x => x.TenantId == store.TenantId && x.JobType == MarketplaceJobTypes.PriceInventorySync).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Succeeded));
        var (done, _) = await store.FinishAsync(second);

        Assert.Equal((JobCompletionKind.Succeeded, null), (done.Kind, done.ErrorCode));
        Assert.Equal([.. Enumerable.Repeat(closeFirst, 2), .. Enumerable.Repeat(!closeFirst, 2)], store.Port.Calls.Select(call => call.Close));
        var marked = (await LinksAsync(store)).Where(link => cards[0].Variants.Any(variant => variant.Sku == link.ExternalBarcode)).ToList();
        Assert.All(marked, link => Assert.Equal(closeFirst ? On : Off, link.PanelSaleRequest));
    }

    // An older request's unanswered batch holds its barcodes only while that job runs or for PendingWait: a dead job, or one that
    // stopped long ago, never blocks a new request.
    [PostgreSqlTheory]
    [InlineData("DEAD", 0)]
    [InlineData("BLOCKED", 16)]
    public async Task AnOlderBatchNobodyFollowsBlocksNothing(string status, int minutesLater)
    {
        var (store, cards) = await TrendyolAsync();
        store.Port.PendingPolls = 1;
        var first = (await store.AskAsync([cards[0].Id], close: true)).Value;
        Assert.True((await store.RunAsync(first)).Continues);
        await using (var db = fixture.CreateContext())
            await db.IntegrationJobs.Where(x => x.Id == first).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, status == "DEAD" ? JobStatus.Dead : JobStatus.Blocked));
        store.Time.Now += TimeSpan.FromMinutes(minutesLater) + TimeSpan.FromSeconds(5);

        // The same closing again: the old batch is nobody's any more, so this one is sent.
        var second = (await store.AskAsync([cards[0].Id], close: true, "click-2")).Value;
        var (done, _) = await store.FinishAsync(second);

        Assert.NotEqual(first, second);
        Assert.Equal((JobCompletionKind.Succeeded, null), (done.Kind, done.ErrorCode));
        Assert.Equal(4, store.Port.Calls.Count(call => call.Close));
    }

    // The write switch holds new sends only: a batch already at Trendyol is followed to its answer, applied and read back.
    [PostgreSqlFact]
    public async Task ABatchAlreadySentIsFollowedWithTheSwitchOff()
    {
        var (store, cards) = await TrendyolAsync();
        store.Port.PendingPolls = 2;
        var job = (await store.AskAsync([cards[0].Id], close: true)).Value;
        Assert.True((await store.RunAsync(job)).Continues);

        var (done, _) = await store.FinishAsync(job, globalWrites: false);

        Assert.Equal((JobCompletionKind.Succeeded, null), (done.Kind, done.ErrorCode));
        Assert.Equal(2, store.Port.Calls.Count);
        Assert.All((await LinksAsync(store)).Where(link => cards[0].Variants.Any(variant => variant.Sku == link.ExternalBarcode)), link => Assert.Equal(Off, link.PanelSaleRequest));
    }

    // A job that stopped while its batch was unanswered still holds those barcodes: the same click again gets that job, nothing is resent.
    [PostgreSqlFact]
    public async Task AStoppedJobsUnansweredBatchIsNotSentAgain()
    {
        var (store, cards) = await TrendyolAsync();
        store.Port.PendingPolls = int.MaxValue;
        var job = (await store.AskAsync([cards[0].Id], close: true)).Value;
        Assert.True((await store.RunAsync(job)).Continues);
        await using (var db = fixture.CreateContext())
            await db.IntegrationJobs.Where(x => x.Id == job).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Blocked));
        store.Time.Now += TimeSpan.FromSeconds(5);

        var again = await store.AskAsync([cards[0].Id], close: true, "click-2");

        Assert.Equal(job, again.Value);
        Assert.Equal(2, store.Port.Calls.Count);
    }

    // An opening sends what the paused product owes first and unarchives it only once Trendyol took that; a send that does not get
    // through leaves it archived with the reason.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnOpeningSendsWhatItOwesFirst(bool sent)
    {
        var store = await new SaleStatusStore(fixture, PlatformCodes.Trendyol).OpenAsync();
        var cards = await store.AddModelAsync("MZ036", ["Siyah"], null, Off, reason: ListingSaleState.Archived, offerStatus: "INACTIVE", barcodeOf: sku => sku);
        await using (var change = fixture.CreateContext())
            await change.InventoryItems.Where(x => x.TenantId == store.TenantId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.OnHand, 2m).SetProperty(x => x.Available, 2m).SetProperty(x => x.ProjectionVersion, 4));
        var job = (await store.AskAsync([cards[0].Id], close: false)).Value;

        var waiting = await store.RunAsync(job);

        Assert.True(waiting.Continues, waiting.ErrorSummary);
        Assert.Contains("fiyat ve stoğu", waiting.ErrorSummary);
        Assert.Empty(store.Port.Calls);
        store.Time.Now += TimeSpan.FromSeconds(30);
        await using (var end = fixture.CreateContext())
            await end.IntegrationJobs.Where(x => x.TenantId == store.TenantId && x.JobType == MarketplaceJobTypes.PriceInventorySync)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, sent ? JobStatus.Succeeded : JobStatus.Blocked).SetProperty(x => x.LastErrorSummary, sent ? null : "Trendyol fiyat ve stoğu almadı."));
        var (done, _) = await store.FinishAsync(job);

        if (sent)
        {
            Assert.Equal((JobCompletionKind.Succeeded, null), (done.Kind, done.ErrorCode));
            Assert.Equal(cards[0].Variants.Select(variant => (variant.Sku, false)).Order(), store.Port.Calls.Order());
        }
        else
        {
            Assert.Equal((JobCompletionKind.ManualReview, "TRENDYOL_SALE_STATUS_STOCK_NOT_SENT"), (done.Kind, done.ErrorCode));
            Assert.Contains("Trendyol fiyat ve stoğu almadı", done.ErrorSummary);
            // What the opening brought back for its stock is paused again: nothing flows to a barcode that stays archived.
            var paused = await OffersOf(store);
            Assert.All(cards[0].Variants, variant => Assert.Equal("INACTIVE", paused[variant.VariantId]));
            Assert.Empty(store.Port.Calls);
        }
    }

    // Trendyol's own words are kept short in the job and the issue (it lists every failure reason of a barcode).
    [PostgreSqlFact]
    public async Task ALongRefusalIsKeptShort()
    {
        var (store, cards) = await TrendyolAsync();
        var reason = string.Join("; ", Enumerable.Range(1, 40).Select(index => $"Hata nedeni {index}"));
        store.Port.Line = code => new(code, false, null, "x", false, Reasons: [reason]);

        var job = (await store.AskAsync([cards[0].Id], close: true)).Value;
        await store.FinishAsync(job);

        var unit = Assert.Single((await store.PayloadAsync(job)).Units!);
        Assert.All(unit.Refused, item => Assert.Equal(300, item.Message!.Length));
        Assert.EndsWith("…", unit.Message);
    }

    // A barcode longer than Trendyol takes (40) is no code to send: counted, never cut. One barcode on two links of a card goes once;
    // the same barcode on another card is not that card's: the answer marks only the asked card.
    [PostgreSqlFact]
    public async Task BarcodesAreSentOnceAndOnlyTheAskedCardIsMarked()
    {
        var store = await new SaleStatusStore(fixture, PlatformCodes.Trendyol).OpenAsync();
        var shared = await store.AddModelAsync("MZ036", ["Siyah", "Mavi"], null, On, barcodeOf: sku => $"{sku[..6]}{sku[7..]}");
        var once = await store.AddModelAsync("TEK", ["Siyah"], null, On, barcodeOf: sku => sku.Contains("-SL-", StringComparison.Ordinal) ? new string('8', 41) : "TEK-BARKOD");

        var preview = await store.PreviewAsync([shared[0].Id, once[0].Id]);
        var (done, _) = await store.FinishAsync((await store.AskAsync([shared[0].Id, once[0].Id], close: true)).Value);

        Assert.Equal(1, preview.WithoutCodeVariants);
        Assert.Equal((2, 3), (preview.Close.Models, preview.Close.Variants));
        Assert.Equal((JobCompletionKind.Succeeded, null), (done.Kind, done.ErrorCode));
        Assert.Equal(["MZ036-L-", "MZ036-M-", "TEK-BARKOD"], store.Port.Calls.Select(call => call.Code.Length > 8 && call.Code.StartsWith("MZ036", StringComparison.Ordinal) ? call.Code[..8] : call.Code).Order(StringComparer.Ordinal));
        await using var db = fixture.CreateContext();
        var marked = await (from link in db.MarketplaceVariantLinks.AsNoTracking()
                            join variant in db.ProductVariants.AsNoTracking() on link.VariantId equals variant.Id
                            where link.TenantId == store.TenantId && link.PanelSaleRequest != null
                            select variant.ProductId).Distinct().ToListAsync();
        Assert.Equal(new[] { shared[0].Id, once[0].Id }.Order(), marked.Order());
    }

    // An opening Trendyol refuses leaves the product archived: what it brought back for its stock is paused again.
    [PostgreSqlFact]
    public async Task ARefusedOpeningIsPausedAgain()
    {
        var store = await new SaleStatusStore(fixture, PlatformCodes.Trendyol).OpenAsync();
        var cards = await store.AddModelAsync("MZ036", ["Siyah"], null, Off, reason: ListingSaleState.Archived, offerStatus: "INACTIVE", barcodeOf: sku => sku);
        store.Port.Line = code => new(code, false, null, "x", false, Reasons: ["Ürün arşivden çıkarılamadı"]);
        var job = (await store.AskAsync([cards[0].Id], close: false)).Value;
        Assert.True((await store.RunAsync(job)).Continues);
        store.Time.Now += TimeSpan.FromSeconds(30);
        await using (var end = fixture.CreateContext())
            await end.IntegrationJobs.Where(x => x.TenantId == store.TenantId && x.JobType == MarketplaceJobTypes.PriceInventorySync).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Succeeded));

        var (done, _) = await store.FinishAsync(job);

        Assert.Equal((JobCompletionKind.Blocked, "TRENDYOL_SALE_STATUS_REJECTED"), (done.Kind, done.ErrorCode));
        var offers = await OffersOf(store);
        Assert.All(cards[0].Variants, variant => Assert.Equal("INACTIVE", offers[variant.VariantId]));
    }

    // A link without its barcode is never guessed: it is left out and counted, and a card with no barcode at all cannot be asked.
    [PostgreSqlFact]
    public async Task ALinkWithoutItsBarcodeIsLeftOutAndCounted()
    {
        var (store, cards) = await TrendyolAsync(barcodeOf: sku => sku.Contains("-SL-", StringComparison.Ordinal) ? null : sku);
        var bare = await store.AddModelAsync("BARKODSUZ", ["Siyah"], null, On, barcodeOf: _ => null);

        var preview = await store.PreviewAsync([cards[0].Id, bare[0].Id]);
        var (done, _) = await store.FinishAsync((await store.AskAsync([cards[0].Id, bare[0].Id], close: true)).Value);

        Assert.Equal(3, preview.WithoutCodeVariants);
        Assert.Equal((1, 1, 1), (preview.Close.Models, preview.Close.Variants, preview.Close.BlockedModels));
        Assert.Contains("Ürünün Trendyol barkodu panelde yok", preview.Close.BlockedReason);
        Assert.Equal((JobCompletionKind.Succeeded, null), (done.Kind, done.ErrorCode));
        Assert.Equal([(cards[0].Variants.Single(variant => !variant.Sku.Contains("-SL-", StringComparison.Ordinal)).Sku, true)], store.Port.Calls);
    }

    // A batch Trendyol never finishes is not taken for a yes or a no, and is never sent again by itself: every barcode the list then
    // shows archived settles it, a list that still shows it on sale leaves it for review.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABatchThatNeverEndsIsSettledOnlyByTheList(bool tookEffect)
    {
        var (store, cards) = await TrendyolAsync();
        store.Port.PendingPolls = int.MaxValue;
        store.Port.Applies = tookEffect;

        var (done, _) = await store.FinishAsync((await store.AskAsync([cards[0].Id], close: true)).Value);

        (JobCompletionKind Kind, string? Code) expected = tookEffect ? (JobCompletionKind.Succeeded, null) : (JobCompletionKind.ManualReview, "TRENDYOL_SALE_STATUS_RESULT_UNKNOWN");
        Assert.Equal(expected, (done.Kind, done.ErrorCode));
        if (!tookEffect) Assert.Contains("Trendyol panelinden kontrol edin", done.ErrorSummary);
        // Unclear stays paused until the list shows it: on sale there, its price and stock flow again.
        var offers = await OffersOf(store);
        Assert.All(cards[0].Variants, variant => Assert.Equal(tookEffect ? "INACTIVE" : "ACTIVE", offers[variant.VariantId]));
        Assert.Equal(2, store.Port.Calls.Count);
        // An unclear closing counts as asked: nothing may open it behind the owner's back.
        Assert.All((await LinksAsync(store)).Where(link => cards[0].Variants.Any(variant => variant.Sku == link.ExternalBarcode)), link => Assert.Equal(Off, link.PanelSaleRequest));
    }

    // Trendyol names no error code, only its reasons: the owner reads them, and the barcode it took is archived all the same.
    [PostgreSqlFact]
    public async Task ARefusedBarcodeCarriesTrendyolsOwnWords()
    {
        var (store, cards) = await TrendyolAsync();
        var refused = cards[0].Variants[0].Sku;
        store.Port.Line = code => code == refused ? new(code, false, null, "Ürün bulunamadı", false, Reasons: ["Ürün bulunamadı"]) : null;

        var (done, _) = await store.FinishAsync((await store.AskAsync([cards[0].Id], close: true)).Value);

        Assert.Equal((JobCompletionKind.Blocked, "TRENDYOL_SALE_STATUS_PARTIAL_FAILURE"), (done.Kind, done.ErrorCode));
        Assert.Contains("Ürün bulunamadı", done.ErrorSummary);
        var links = (await LinksAsync(store)).ToDictionary(link => link.ExternalBarcode!);
        Assert.Equal((null, Off), (links[refused].PanelSaleRequest, links[cards[0].Variants[1].Sku].PanelSaleRequest));
        // The refused barcode gets its price and stock back; the archived one stays paused.
        var offers = await OffersOf(store);
        Assert.Equal(("ACTIVE", "INACTIVE"), (offers[cards[0].Variants[0].VariantId], offers[cards[0].Variants[1].VariantId]));
    }

    // A product pull that reads a Trendyol listing archived pauses its price and stock as it always did (PTT AVM's keep flowing),
    // and a product write never needs the sale state kept out: Trendyol's updates do not touch the archive.
    [PostgreSqlFact]
    public async Task APullAndAProductWriteKeepTheirTrendyolBehaviour()
    {
        var (store, cards) = await TrendyolAsync();
        await store.FinishAsync((await store.AskAsync([cards[0].Id], close: true, "click-0")).Value);
        var variant = cards[0].Variants[0].VariantId;

        await using var db = fixture.CreateContext();
        Assert.Equal("INACTIVE", await SaleStatusScope.PulledOfferStatusAsync(db, store.TenantId, store.Connection.Id, variant, PlatformCodes.Trendyol, "ACTIVE", closedThere: true, CancellationToken.None));
        Assert.Equal("ACTIVE", await SaleStatusScope.PulledOfferStatusAsync(db, store.TenantId, store.Connection.Id, variant, PlatformCodes.PttAvm, "ACTIVE", closedThere: true, CancellationToken.None));
        Assert.Equal("{}", await SaleStatusScope.KeptSaleStateAsync(db, store.TenantId, store.Connection.Id, cards[0].Id, PlatformCodes.Trendyol, "{}", CancellationToken.None));
    }

    // "Manuel Yeniden Dene" after Trendyol refused a whole batch: the batch's record stays (its answer was read), so the unit goes again
    // under a record of its own (":r1") instead of being stopped as unclear.
    [PostgreSqlFact]
    public async Task AWhollyRefusedBatchIsSentAgainUnderItsOwnRecord()
    {
        var (store, cards) = await TrendyolAsync();
        store.Port.Line = code => new(code, false, null, "x", false, Reasons: ["Ürün arşive alınamadı"]);
        var job = (await store.AskAsync([cards[0].Id], close: true)).Value;
        var (refused, _) = await store.FinishAsync(job);
        store.Port.Line = _ => null;

        var (done, _) = await store.FinishAsync(job);

        Assert.Equal(JobCompletionKind.Blocked, refused.Kind);
        Assert.Equal((JobCompletionKind.Succeeded, null), (done.Kind, done.ErrorCode));
        Assert.Equal(4, store.Port.Calls.Count);
        Assert.Equal(1, Assert.Single((await store.PayloadAsync(job)).Units!).Attempt);
        await using var db = fixture.CreateContext();
        Assert.Equal(2, await db.ExternalEffectRecords.CountAsync(x => x.TenantId == store.TenantId));
        Assert.True(await db.ExternalEffectRecords.AnyAsync(x => x.TenantId == store.TenantId && x.IdempotencyKey.EndsWith(":r1")));
    }

    // "Manuel Yeniden Dene" on a partly refused batch: the refused barcode goes again as a unit of its own (key "-r1"), the
    // archived one is only read.
    [PostgreSqlFact]
    public async Task ARefusedBarcodeOfAPartlyArchivedBatchIsSentAgainOnRetry()
    {
        var (store, cards) = await TrendyolAsync();
        store.Port.ByLine = true;
        var barcodes = cards[0].Variants.Select(variant => variant.Sku).Order(StringComparer.Ordinal).ToList();
        store.Port.Line = code => code == barcodes[0] ? new(code, false, null, "x", false, Reasons: ["Ürün arşive alınamadı"]) : null;
        var job = (await store.AskAsync([cards[0].Id], close: true)).Value;
        var (partly, _) = await store.FinishAsync(job);
        store.Port.Line = _ => null;

        var (done, _) = await store.FinishAsync(job);

        Assert.Equal("TRENDYOL_SALE_STATUS_PARTIAL_FAILURE", partly.ErrorCode);
        Assert.Equal((JobCompletionKind.Succeeded, null), (done.Kind, done.ErrorCode));
        Assert.Equal([barcodes[0], barcodes[1], barcodes[0]], store.Port.Calls.Select(call => call.Code));
        var units = (await store.PayloadAsync(job)).Units!;
        Assert.Equal([($"{cards[0].Id:N}", barcodes[1]), ($"{cards[0].Id:N}-r1", barcodes[0])], units.Select(unit => (unit.Key, string.Join(",", unit.Codes))));
        var offers = await OffersOf(store);
        Assert.All(cards[0].Variants, variant => Assert.Equal("INACTIVE", offers[variant.VariantId]));
    }
}
