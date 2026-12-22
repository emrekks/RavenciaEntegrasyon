using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// "Satışa Aç / Satışa Kapat" on one marketplace (owner, 16 Dec 2026): what a click may queue (SaleStatusService).
[Collection("postgres-integration")]
public sealed class SaleStatusRequestPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string On = ListingSaleState.OnSale;
    private const string Off = ListingSaleState.OffSale;

    // One PTT AVM product carries every colour card: one colour selected opens all three, and the window says how many come along.
    [PostgreSqlFact]
    public async Task OnPttAvmOneCardOpensItsWholeModel()
    {
        var store = await new SaleStatusStore(fixture, PlatformCodes.PttAvm).OpenAsync();
        var cards = await store.AddModelAsync("MZ036", ["Siyah", "Mavi", "Gri"], "2000755920", Off);

        var preview = await store.PreviewAsync([cards[1].Id]);
        var queued = await store.AskAsync([cards[1].Id], close: false);

        Assert.True(preview.Ready);
        Assert.Equal(new SaleStatusDirection(1, 1, 6, 2, 0, 0, 0, null), preview.Open);
        Assert.Equal(new SaleStatusDirection(0, 0, 0, 0, 0, 1, 0, null), preview.Close);
        Assert.True(queued.Succeeded, queued.Error?.Message);
        var payload = await store.PayloadAsync(queued.Value);
        var unit = Assert.Single(payload.Units!);
        Assert.Equal(["2000755920"], unit.Codes);
        Assert.Equal(("MZ036", "MZ036"), (unit.Label, unit.ReadCode));
        Assert.Equal(cards.Select(card => card.Id).Order(), unit.ProductIds);
        await using var db = fixture.CreateContext();
        var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == queued.Value);
        Assert.Equal((MarketplaceJobTypes.ProductArchive, "user", JobPriorityPolicy.Reconciliation), (job.JobType, job.TriggerType, job.Priority));
        var audit = await db.AuditLogs.AsNoTracking().SingleAsync(x => x.TenantId == store.TenantId);
        Assert.Equal((SaleStatusService.AuditAction, store.UserId), (audit.Action, audit.ActorUserId));
        Assert.Contains("1 model, 3 kart, 6 varyant satışa açma istendi", audit.Reason);
    }

    // Pazarama opens and closes barcode by barcode: only the selected card's barcodes go, and its state is never known.
    [PostgreSqlFact]
    public async Task OnPazaramaOnlyTheSelectedCardGoes()
    {
        var store = await new SaleStatusStore(fixture, PlatformCodes.Pazarama).OpenAsync();
        var cards = await store.AddModelAsync("MZ036", ["Siyah", "Mavi"], null, saleState: null);

        var preview = await store.PreviewAsync([cards[1].Id]);
        var queued = await store.AskAsync([cards[1].Id], close: true);

        Assert.Equal(new SaleStatusDirection(1, 1, 2, 0, 0, 0, 0, null), preview.Close);
        Assert.Equal(preview.Close, preview.Open);
        Assert.Equal((false, true, false), (preview.WholeFamily, preview.PausesPriceStock, preview.ReportsSaleState));
        var unit = Assert.Single((await store.PayloadAsync(queued.Value)).Units!);
        Assert.Equal(cards[1].Variants.Select(x => x.Sku).Order(StringComparer.Ordinal), unit.Codes);
    }

    [PostgreSqlTheory]
    [InlineData("PASSIVE", true, true, true, "ACTIVE_CONNECTION_REQUIRED")]
    [InlineData("ACTIVE", false, true, true, "EXTERNAL_WRITES_DISABLED")]
    [InlineData("ACTIVE", true, true, false, "EXTERNAL_WRITES_DISABLED")]
    [InlineData("ACTIVE", true, false, true, "EXTERNAL_WRITE_POLICY_DISABLED")]
    public async Task AStoreThatTakesNoWritesQueuesNothing(string status, bool writes, bool manualWrites, bool globalWrites, string code)
    {
        var store = await new SaleStatusStore(fixture, PlatformCodes.PttAvm).OpenAsync(status, writes, manualWrites);
        var cards = await store.AddModelAsync("MZ036", ["Siyah"], "77", Off);

        var queued = await store.AskAsync([cards[0].Id], close: false, globalWrites: globalWrites);

        Assert.Equal(code, queued.Error?.Code);
        await using var db = fixture.CreateContext();
        Assert.False(await db.IntegrationJobs.AnyAsync(x => x.TenantId == store.TenantId));
        Assert.False(await db.AuditLogs.AnyAsync(x => x.TenantId == store.TenantId));
    }

    // Another tenant's product or store in the request is not there: nothing of it is read, counted or queued.
    [PostgreSqlFact]
    public async Task AnotherTenantsProductsAndStoresAreNeverReached()
    {
        var store = await new SaleStatusStore(fixture, PlatformCodes.PttAvm).OpenAsync();
        var mine = await store.AddModelAsync("MZ036", ["Siyah"], "77", Off);
        var other = await new SaleStatusStore(fixture, PlatformCodes.PttAvm).OpenAsync();
        var theirs = await other.AddModelAsync("BASKA", ["Siyah"], "78", Off);

        Assert.Equal((404, "RESOURCE_NOT_FOUND"), (await store.AskAsync([theirs[0].Id], close: false)).Error is { } unknown ? (unknown.Status, unknown.Code) : default);
        await using (var db = fixture.CreateContext())
            Assert.Equal("SALE_STATUS_UNSUPPORTED", (await store.Service(db).EnqueueAsync(store.TenantId, store.UserId, new([mine[0].Id], other.Connection.Id, false), "click-2", "corr", CancellationToken.None)).Error?.Code);
        await using (var db = fixture.CreateContext())
            Assert.False(await db.IntegrationJobs.AnyAsync(x => x.TenantId == store.TenantId || x.TenantId == other.TenantId));
        var mixed = await store.AskAsync([mine[0].Id, theirs[0].Id], close: false, "click-3");
        Assert.Equal(["77"], (await store.PayloadAsync(mixed.Value)).Units!.SelectMany(unit => unit.Codes));
        // The press again answers with its job; another selection under its key is another request, refused (B23).
        Assert.Equal(mixed.Value, (await store.AskAsync([theirs[0].Id, mine[0].Id], close: false, "click-3")).Value);
        Assert.Equal((409, "IDEMPOTENCY_KEY_CONFLICT"), (await store.AskAsync([mine[0].Id], close: false, "click-3")).Error is { } reused ? (reused.Status, reused.Code) : default);
        Assert.Equal(1, (await store.PreviewAsync([mine[0].Id, theirs[0].Id])).Open.WaitingModels);
    }

    // A list over the limits is refused whole, never cut short.
    [PostgreSqlFact]
    public async Task ATooLongListIsRefusedWhole()
    {
        var store = await new SaleStatusStore(fixture, PlatformCodes.PttAvm).OpenAsync();
        var cards = await store.AddModelAsync("MZ036", ["Siyah"], "77", Off);

        var queued = await store.AskAsync([cards[0].Id, .. Enumerable.Range(0, SaleStatusScope.MaxCards).Select(_ => Guid.CreateVersion7())], close: false);

        Assert.Equal((422, "SALE_STATUS_TOO_MANY"), (queued.Error?.Status, queued.Error?.Code));
        await using var db = fixture.CreateContext();
        Assert.False(await db.IntegrationJobs.AnyAsync(x => x.TenantId == store.TenantId));
    }

    // A link the owner took apart, or one the marketplace no longer knows, names no listing there.
    [PostgreSqlTheory]
    [InlineData(MarketplaceVariantLinkHealth.Unlinked)]
    [InlineData(MarketplaceVariantLinkHealth.NotFound)]
    public async Task ABrokenLinkIsNotAListing(string health)
    {
        var store = await new SaleStatusStore(fixture, PlatformCodes.Pazarama).OpenAsync();
        var cards = await store.AddModelAsync("MZ036", ["Siyah"], null, saleState: null);
        await using (var db = fixture.CreateContext())
            await db.MarketplaceVariantLinks.Where(x => x.VariantId == cards[0].Variants[0].VariantId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.HealthStatus, health));

        var queued = await store.AskAsync([cards[0].Id], close: true);

        Assert.Equal([cards[0].Variants[1].Sku], Assert.Single((await store.PayloadAsync(queued.Value)).Units!).Codes);
    }

    // Deleting one product of a waiting bulk request must not drop the others' request with it.
    [PostgreSqlFact]
    public async Task DeletingAProductDoesNotCancelTheOthersRequest()
    {
        var store = await new SaleStatusStore(fixture, PlatformCodes.PttAvm).OpenAsync();
        var first = await store.AddModelAsync("MDL1", ["Siyah"], "11", Off);
        var second = await store.AddModelAsync("MDL2", ["Siyah"], "12", Off);
        var job = (await store.AskAsync([first[0].Id, second[0].Id], close: false)).Value;

        await using (var db = fixture.CreateContext())
        {
            var deleted = await new ProductDeleteService(db, store.Time).BulkDeleteProductsAsync(store.TenantId, new([first[0].Id]), CancellationToken.None);
            Assert.Equal("PRODUCT_DELETE_BLOCKED", deleted.Error?.Code);
        }
        await using var after = fixture.CreateContext();
        Assert.Equal(JobStatus.Pending, (await after.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == job)).Status);
        // The request ended, however it ended: nothing holds the delete any more.
        await after.IntegrationJobs.Where(x => x.Id == job).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.ManualReview));
        Assert.True((await new ProductDeleteService(after, store.Time).BulkDeleteProductsAsync(store.TenantId, new([first[0].Id]), CancellationToken.None)).Succeeded);
    }

    [PostgreSqlFact]
    public async Task AMarketplaceWithoutTheOperationIsRefused()
    {
        // Every marketplace takes it since 18 Dec 2026; a connection of another kind (the e-invoice provider) does not.
        var store = await new SaleStatusStore(fixture, PlatformCodes.TrendyolEFaturam).OpenAsync();
        var cards = await store.AddModelAsync("MZ036", ["Siyah"], null, Off);

        Assert.Equal("SALE_STATUS_UNSUPPORTED", (await store.AskAsync([cards[0].Id], close: false)).Error?.Code);
        await using var db = fixture.CreateContext();
        Assert.Empty((await store.Service(db).PreviewAsync(store.TenantId, new([cards[0].Id]), CancellationToken.None)).Value!.Connections);
    }

    // Each selected model is counted once, and what cannot change says why.
    [PostgreSqlFact]
    public async Task TheWindowCountsEachModelOnce()
    {
        var store = await new SaleStatusStore(fixture, PlatformCodes.PttAvm).OpenAsync();
        var closed = await store.AddModelAsync("KAPALI", ["Siyah", "Mavi"], "1", Off);
        var selling = await store.AddModelAsync("ACIK", ["Siyah"], "2", On);
        var unknown = await store.AddModelAsync("BILINMEZ", ["Siyah"], "3", null);
        var unlinked = await store.AddModelAsync("BAGSIZ", ["Siyah"], null, null, linked: false);
        var archived = await store.AddModelAsync("ARSIV", ["Siyah"], "5", Off, status: ProductStatus.Archived);
        var unnumbered = await store.AddModelAsync("NUMARASIZ", ["Siyah"], "MZ-NOT-A-NUMBER", Off);
        var all = new[] { closed, selling, unknown, unlinked, archived, unnumbered }.SelectMany(cards => cards).Select(card => card.Id).ToList();

        var preview = await store.PreviewAsync(all);

        Assert.Equal(1, preview.NotLinkedModels);
        Assert.Equal((2, 3, 6, 0), (preview.Open.Models, preview.Open.Cards, preview.Open.Variants, preview.Open.ExtraCards));
        Assert.Equal((1, 2), (preview.Open.AlreadyModels, preview.Open.BlockedModels));
        Assert.Contains("önce panelde satışa açın", preview.Open.BlockedReason);
        Assert.Contains("ürün numarası panelde yok", preview.Open.BlockedReason);
        // Closing: what sells or is unknown changes; a card closed in the panel may be closed there too, but it is already.
        Assert.Equal((2, 2, 1), (preview.Close.Models, preview.Close.AlreadyModels, preview.Close.BlockedModels));
        var nothing = await store.AskAsync([selling[0].Id, unlinked[0].Id, archived[0].Id], close: false);
        Assert.Equal((409, "SALE_STATUS_NOTHING_TO_CHANGE"), (nothing.Error!.Status, nothing.Error.Code));
        Assert.Contains("1 model zaten satışa açık", nothing.Error.Message);
    }

    // The product carries every card of its model code there: a colour the panel keeps as a draft and a card of the same code under
    // another brand open with it too, so the window counts them and the request is kept on them.
    [PostgreSqlFact]
    public async Task OnPttAvmTheWindowCountsEveryCardTheProductCarries()
    {
        var store = await new SaleStatusStore(fixture, PlatformCodes.PttAvm).OpenAsync();
        var cards = await store.AddModelAsync("MZ036", ["Siyah"], "77", Off);
        var draft = await store.AddModelAsync("MZ036", ["Gri"], null, Off, status: ProductStatus.Draft);
        var otherBrand = await store.AddModelAsync("MZ036", ["Kahve"], null, Off, brand: await store.AddBrandAsync("Baska"));
        await store.AddModelAsync("MZ036", ["Turuncu"], "78", Off, brand: await store.AddBrandAsync("Ucuncu"), productCode: "MZ036-X");

        var preview = await store.PreviewAsync([cards[0].Id]);
        // The other brand's card names no number of its own: it goes by the product kept under its code, and both chosen are one request.
        var byCode = await store.PreviewAsync([otherBrand[0].Id]);
        var both = await store.PreviewAsync([otherBrand[0].Id, cards[0].Id]);
        var queued = await store.AskAsync([cards[0].Id], close: false);

        Assert.Equal(new SaleStatusDirection(1, 1, 6, 2, 0, 0, 0, null), preview.Open);
        Assert.Equal(preview.Open, byCode.Open);
        Assert.Equal(new SaleStatusDirection(2, 2, 6, 1, 0, 0, 0, null), both.Open);
        Assert.Equal(cards.Concat(draft).Concat(otherBrand).Select(card => card.Id).Order(), Assert.Single((await store.PayloadAsync(queued.Value)).Units!).ProductIds);
    }

    // One colour may be a PTT AVM product of its own, kept under its variant's barcode: its number says nothing about the model's
    // other colours, so pressing one of those never opens it.
    [PostgreSqlFact]
    public async Task OnPttAvmAColourIsNeverOpenedByAnotherProductsNumber()
    {
        var store = await new SaleStatusStore(fixture, PlatformCodes.PttAvm).OpenAsync();
        var cards = await store.AddModelAsync("KENE01", ["Siyah", "Mavi"], "77", Off, productCode: "KENE01-S");

        var preview = await store.PreviewAsync([cards[1].Id]);
        var other = await store.AskAsync([cards[1].Id], close: false);
        var own = await store.AskAsync([cards[0].Id], close: false, "click-2");

        Assert.Equal((0, 1), (preview.Open.Models, preview.Open.BlockedModels));
        Assert.Equal("SALE_STATUS_NOTHING_TO_CHANGE", other.Error?.Code);
        Assert.Equal([cards[0].Id], Assert.Single((await store.PayloadAsync(own.Value)).Units!).ProductIds);
    }

    // What he confirmed is what goes: a card linked to the product after the window counted it is a new question, not part of the yes.
    [PostgreSqlFact]
    public async Task ARequestThatWouldNowChangeSomethingElseIsNotQueued()
    {
        var store = await new SaleStatusStore(fixture, PlatformCodes.PttAvm).OpenAsync();
        var cards = await store.AddModelAsync("MZ036", ["Siyah", "Mavi"], "77", Off);
        var shown = (await store.PreviewAsync([cards[0].Id])).Open;
        var expected = new SaleStatusExpected(shown.Models, shown.Cards + shown.ExtraCards, shown.Variants);
        await store.AddModelAsync("MZ036", ["Gri"], null, Off);

        var changed = await store.AskAsync([cards[0].Id], close: false, expected: expected);

        Assert.Equal((409, "SALE_STATUS_CHANGED"), (changed.Error?.Status, changed.Error?.Code));
        await using (var db = fixture.CreateContext()) Assert.False(await db.IntegrationJobs.AnyAsync(x => x.TenantId == store.TenantId));
        Assert.True((await store.AskAsync([cards[0].Id], close: false, "click-2", expected: expected with { Cards = 3, Variants = 6 })).Succeeded);
    }

    // A double press answers with the job it queued, another press for the same product with the job on its way; the opposite is a new one.
    [PostgreSqlFact]
    public async Task ADuplicateClickQueuesOneJob()
    {
        var store = await new SaleStatusStore(fixture, PlatformCodes.PttAvm).OpenAsync();
        var cards = await store.AddModelAsync("MZ036", ["Siyah"], "77", Off);

        var first = await store.AskAsync([cards[0].Id], close: false, "click-1");
        var replay = await store.AskAsync([cards[0].Id], close: false, "click-1");
        var second = await store.AskAsync([cards[0].Id], close: false, "click-2");
        Assert.Equal(1, (await store.PreviewAsync([cards[0].Id])).Open.WaitingModels);
        store.Time.Now += TimeSpan.FromSeconds(5);
        var opposite = await store.AskAsync([cards[0].Id], close: true, "click-3");

        Assert.Equal((first.Value, first.Value), (replay.Value, second.Value));
        Assert.True(opposite.Succeeded, opposite.Error?.Message);
        Assert.NotEqual(first.Value, opposite.Value);
        await store.FinishAsync(first.Value);
        await store.FinishAsync(opposite.Value);
        // The press again after the job ended is still the press it was.
        Assert.Equal(first.Value, (await store.AskAsync([cards[0].Id], close: false, "click-1")).Value);
    }
}

// The job (SaleStatusJobService): one call per product, resumable, honest about what the marketplace then lists, and never
// selling from a stale stock after an opening.
[Collection("postgres-integration")]
public sealed class SaleStatusJobPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string On = ListingSaleState.OnSale;
    private const string Off = ListingSaleState.OffSale;
    private static readonly AdapterError Timeout = new(AdapterErrorClass.TransientNetwork, "PTTAVM_TIMEOUT", "PttAVM zaman aşımına uğradı.", null, null, null);
    private static readonly AdapterError Refusal = new(AdapterErrorClass.Validation, "PTTAVM_SALE_STATUS_REJECTED", "PttAVM satışa açma/kapatma isteğini kabul etmedi: Ürün onaylı değil.", 422, null, null);
    private static readonly AdapterError Quota = new(AdapterErrorClass.RateLimit, "PTTAVM_RATE_LIMITED", "PttAVM istek sınırına ulaşıldı.", 429, TimeSpan.FromSeconds(30), null);

    private async Task<(SaleStatusStore Store, List<SaleStatusStore.Card> Cards)> PttAvmAsync(string? state = Off, string offerStatus = "ACTIVE")
    {
        var store = await new SaleStatusStore(fixture, PlatformCodes.PttAvm).OpenAsync();
        return (store, await store.AddModelAsync("MZ036", ["Siyah", "Mavi"], "2000755920", state, offerStatus: offerStatus));
    }

    private async Task<List<MarketplaceVariantLink>> LinksAsync(SaleStatusStore store)
    {
        await using var db = fixture.CreateContext();
        return await db.MarketplaceVariantLinks.AsNoTracking().Where(x => x.TenantId == store.TenantId).ToListAsync();
    }

    private async Task<PlatformSaleRequestView?> MarkAsync(SaleStatusStore store, Guid card)
    {
        await using var db = fixture.CreateContext();
        var product = await EffectiveCatalog.Products(db).Where(x => x.Id == card).ToListAsync();
        var variants = await db.ProductVariants.AsNoTracking().Where(x => x.ProductId == card).ToListAsync();
        var views = await new ProductViewBuilder(db, store.Time).BuildProductViewsAsync(store.TenantId, product, variants, CancellationToken.None);
        return views.Single().PlatformStatuses!.Single().SaleRequest;
    }

    // R4: a yes is only a yes. The shown state waits for the list, and meanwhile the mark says the request is being checked.
    [PostgreSqlFact]
    public async Task AnAcceptedOpeningShowsOnlyAfterTheListSaysSo()
    {
        var (store, cards) = await PttAvmAsync();
        var job = (await store.AskAsync([cards[0].Id], close: false)).Value;

        var sent = await store.RunAsync(job);

        Assert.True(sent.Continues, sent.ErrorSummary);
        Assert.Equal([("2000755920", false)], store.Port.Calls);
        Assert.Empty(store.Port.Reads);
        Assert.All(await LinksAsync(store), link => Assert.Equal((Off, On), (link.SaleState, link.PanelSaleRequest)));
        Assert.Equal((On, PanelSaleRequests.Checking), (await MarkAsync(store, cards[1].Id)) is { } mark ? (mark.Request, mark.Outcome) : default);

        var (done, _) = await store.FinishAsync(job);

        Assert.Equal((JobCompletionKind.Succeeded, null), (done.Kind, done.ErrorCode));
        Assert.Equal(["MZ036"], store.Port.Reads);
        Assert.Single(store.Port.Calls);
        Assert.All(await LinksAsync(store), link => Assert.Equal(On, link.SaleState));
        Assert.Null(await MarkAsync(store, cards[1].Id));
    }

    [PostgreSqlFact]
    public async Task AYesTheListDoesNotShowIsSaidExactlySo()
    {
        var (store, cards) = await PttAvmAsync();
        store.Port.Applies = false;
        var job = (await store.AskAsync([cards[0].Id], close: false)).Value;

        var (done, _) = await store.FinishAsync(job);

        Assert.Equal((JobCompletionKind.ManualReview, "PTTAVM_SALE_STATUS_NOT_APPLIED"), (done.Kind, done.ErrorCode));
        Assert.Contains("PttAVM isteği kabul etti ama 1 ürünü hâlâ satışa kapalı gösteriyor: MZ036", done.ErrorSummary);
        Assert.Equal(3, store.Port.Reads.Count);
        Assert.Single(store.Port.Calls);
        Assert.All(await LinksAsync(store), link => Assert.Equal(Off, link.SaleState));
        Assert.Equal(PanelSaleRequests.Different, (await MarkAsync(store, cards[0].Id))?.Outcome);
        // A later change on the marketplace itself is not this request's outcome any more.
        store.Time.Now += TimeSpan.FromDays(2);
        await using (var db = fixture.CreateContext())
            await db.MarketplaceVariantLinks.Where(x => x.TenantId == store.TenantId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SaleStateReadAt, store.Time.Now));
        Assert.Null(await MarkAsync(store, cards[0].Id));
    }

    [PostgreSqlFact]
    public async Task ARefusalShowsTheMarketplacesOwnWords()
    {
        var (store, cards) = await PttAvmAsync();
        store.Port.Answer = _ => Refusal;
        var job = (await store.AskAsync([cards[0].Id], close: false)).Value;

        var (done, runs) = await store.FinishAsync(job);

        Assert.Equal((JobCompletionKind.Blocked, "PTTAVM_SALE_STATUS_REJECTED", 1), (done.Kind, done.ErrorCode, runs));
        Assert.Contains("Ürün onaylı değil", done.ErrorSummary);
        Assert.Empty(store.Port.Reads);
        Assert.All(await LinksAsync(store), link => Assert.Null(link.PanelSaleRequest));
        await using var db = fixture.CreateContext();
        Assert.False(await db.ExternalEffectRecords.AnyAsync(x => x.TenantId == store.TenantId));
        Assert.Contains("MZ036", (await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == store.TenantId)).Summary);
    }

    // A timeout may have gone through: it is never sent again, and only the list can settle it.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnUnclearAnswerIsSettledByTheListOrLeftForReview(bool tookEffect)
    {
        var (store, cards) = await PttAvmAsync(On);
        (store.Port.Answer, store.Port.AppliesUnclear) = (_ => Timeout, tookEffect);
        var job = (await store.AskAsync([cards[0].Id], close: true)).Value;

        var (done, _) = await store.FinishAsync(job);
        await store.RunAsync(job);

        Assert.Single(store.Port.Calls);
        // R3: the product may be closed, so nothing may open it meanwhile.
        Assert.All(await LinksAsync(store), link => Assert.Equal(Off, link.PanelSaleRequest));
        await using var db = fixture.CreateContext();
        var effect = await db.ExternalEffectRecords.AsNoTracking().SingleAsync(x => x.TenantId == store.TenantId);
        var issue = await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == store.TenantId);
        if (tookEffect)
        {
            Assert.Equal(JobCompletionKind.Succeeded, done.Kind);
            Assert.Equal((true, ExternalEffectReconcilePolicy.AppliedOutcome, IssueStatus.Resolved), (effect.CompletedAt is not null, effect.Outcome, issue.Status));
            return;
        }
        Assert.Equal((JobCompletionKind.ManualReview, "PTTAVM_SALE_STATUS_RESULT_UNKNOWN"), (done.Kind, done.ErrorCode));
        Assert.Contains("yeniden gönderilmedi", done.ErrorSummary);
        Assert.Equal((null, IssueStatus.Open), (effect.CompletedAt, issue.Status));
    }

    // Resumable: the second product meets the quota; the first is not asked again when the job comes back.
    [PostgreSqlFact]
    public async Task AJobThatStoppedAsksOnlyTheRest()
    {
        var store = await new SaleStatusStore(fixture, PlatformCodes.PttAvm).OpenAsync();
        var products = new List<Guid>();
        foreach (var number in new[] { "11", "12", "13" }) products.AddRange((await store.AddModelAsync($"MDL{number}", ["Siyah"], number, Off)).Select(card => card.Id));
        var full = true;
        store.Port.Answer = code => code == "12" && full ? Quota : null;
        var job = (await store.AskAsync(products, close: false)).Value;

        var stopped = await store.RunAsync(job);
        full = false;
        var (done, _) = await store.FinishAsync(job);

        Assert.Equal((JobCompletionKind.Retry, "PTTAVM_RATE_LIMITED", true), (stopped.Kind, stopped.ErrorCode, stopped.RefundAttempt));
        Assert.Equal(JobCompletionKind.Succeeded, done.Kind);
        Assert.Equal(["11", "12", "12", "13"], store.Port.Calls.Select(call => call.Code));
    }

    // The worker stopped right after a call: its record is there, its answer is not. That product is not asked again, the rest is.
    [PostgreSqlFact]
    public async Task ACallWhoseAnswerWasLostIsNotRepeated()
    {
        var store = await new SaleStatusStore(fixture, PlatformCodes.PttAvm).OpenAsync();
        var first = await store.AddModelAsync("MDL1", ["Siyah"], "11", Off);
        var second = await store.AddModelAsync("MDL2", ["Siyah"], "12", Off);
        var job = (await store.AskAsync([first[0].Id, second[0].Id], close: false)).Value;
        await using (var db = fixture.CreateContext())
        {
            var key = await db.IntegrationJobs.AsNoTracking().Where(x => x.Id == job).Select(x => x.EffectIdempotencyKey).SingleAsync();
            db.ExternalEffectRecords.Add(new ExternalEffectRecord { Id = Guid.CreateVersion7(), TenantId = store.TenantId, EffectType = MarketplaceJobTypes.ProductArchive, IdempotencyKey = $"{key}:11", CreatedAt = store.Time.Now });
            await db.SaveChangesAsync();
        }

        var (done, _) = await store.FinishAsync(job);

        Assert.Equal(["12"], store.Port.Calls.Select(call => call.Code));
        Assert.Equal("PTTAVM_SALE_STATUS_RESULT_UNKNOWN", done.ErrorCode);
        Assert.Contains("MDL1", done.ErrorSummary);
        Assert.DoesNotContain("MDL2", done.ErrorSummary);
    }

    [PostgreSqlFact]
    public async Task AMarketplaceThatDoesNotAnswerIsNotAskedForTheRest()
    {
        var store = await new SaleStatusStore(fixture, PlatformCodes.PttAvm).OpenAsync();
        var products = new List<Guid>();
        foreach (var number in new[] { "11", "12", "13", "14" }) products.AddRange((await store.AddModelAsync($"MDL{number}", ["Siyah"], number, Off)).Select(card => card.Id));
        store.Port.Answer = _ => Timeout;
        var job = (await store.AskAsync(products, close: false)).Value;

        var (done, _) = await store.FinishAsync(job);

        Assert.Equal(["11", "12"], store.Port.Calls.Select(call => call.Code));
        Assert.Equal("PTTAVM_SALE_STATUS_RESULT_UNKNOWN", done.ErrorCode);
        Assert.Contains("kalan 2 ürün gönderilmedi", done.ErrorSummary);
    }

    // "Manuel Yeniden Dene" on an ended job: what was refused is asked again, an unclear product is only read once more.
    [PostgreSqlFact]
    public async Task StartingAnEndedJobAgainAsksOnlyWhatWasNeverApplied()
    {
        var store = await new SaleStatusStore(fixture, PlatformCodes.PttAvm).OpenAsync();
        var products = new List<Guid>();
        foreach (var number in new[] { "11", "12", "13" }) products.AddRange((await store.AddModelAsync($"MDL{number}", ["Siyah"], number, Off)).Select(card => card.Id));
        store.Port.Answer = code => code == "12" ? Refusal : code == "13" ? Timeout : null;
        var job = (await store.AskAsync(products, close: false)).Value;
        var (first, _) = await store.FinishAsync(job);
        var reads = store.Port.Reads.Count;
        store.Port.Answer = _ => null;

        var (second, _) = await store.FinishAsync(job);

        Assert.Equal("PTTAVM_SALE_STATUS_RESULT_UNKNOWN", first.ErrorCode);
        Assert.Equal(["11", "12", "13", "12"], store.Port.Calls.Select(call => call.Code));
        Assert.True(store.Port.Reads.Count > reads);
        Assert.Equal("PTTAVM_SALE_STATUS_RESULT_UNKNOWN", second.ErrorCode);
        Assert.DoesNotContain("MDL12", second.ErrorSummary);
        Assert.Equal(On, store.Port.Models["12"].State);
    }

    // A refused sign-in is the store's, not the product's: the job stops there, calls no product refused and goes on from it later.
    [PostgreSqlFact]
    public async Task ARefusedSignInStopsTheJobWithoutRefusingTheProducts()
    {
        var store = await new SaleStatusStore(fixture, PlatformCodes.PttAvm).OpenAsync();
        var products = new List<Guid>();
        foreach (var number in new[] { "11", "12", "13" }) products.AddRange((await store.AddModelAsync($"MDL{number}", ["Siyah"], number, Off)).Select(card => card.Id));
        store.Port.Answer = code => code == "12" ? new(AdapterErrorClass.Authentication, "PTTAVM_CREDENTIALS_REJECTED", "PttAVM kullanıcı adı veya şifresi reddedildi.", 401, null, null) : null;
        var job = (await store.AskAsync(products, close: false)).Value;

        var (stopped, _) = await store.FinishAsync(job);

        Assert.Equal((JobCompletionKind.Blocked, "PTTAVM_CREDENTIALS_REJECTED"), (stopped.Kind, stopped.ErrorCode));
        Assert.Equal(["11", "12"], store.Port.Calls.Select(call => call.Code));
        Assert.Equal([SaleStatusUnitResults.Accepted, null, null], (await store.PayloadAsync(job)).Units!.Select(unit => unit.Result));
        store.Port.Answer = _ => null;
        await store.FinishAsync(job);
        Assert.Equal(["11", "12", "12", "13"], store.Port.Calls.Select(call => call.Code));
    }

    // PTT AVM's five-minute wait for a repeated request did not run: it goes again after it, and the store's other work goes on meanwhile.
    [PostgreSqlFact]
    public async Task ARepeatedRequestWaitsWithoutHoldingTheStore()
    {
        var (store, cards) = await PttAvmAsync();
        store.Port.Answer = _ => PttAvmProductPayloadRules.RepeatRequestError(429);
        var job = (await store.AskAsync([cards[0].Id], close: false)).Value;

        var waiting = await store.RunAsync(job);
        store.Port.Answer = _ => null;
        var (done, _) = await store.FinishAsync(job);

        Assert.Equal((JobCompletionKind.Retry, false, true), (waiting.Kind, waiting.BackOffConnection, waiting.RefundAttempt));
        Assert.Equal((JobCompletionKind.Succeeded, 2), (done.Kind, store.Port.Calls.Count));
    }

    // A full read quota is waited out: the product is read afterwards, not given up as unread.
    [PostgreSqlFact]
    public async Task AFullReadQuotaIsWaitedOut()
    {
        var (store, cards) = await PttAvmAsync();
        var job = (await store.AskAsync([cards[0].Id], close: false)).Value;
        await store.RunAsync(job);
        store.Port.ReadAnswer = () => Quota;
        var waiting = await store.RunAsync(job);
        store.Port.ReadAnswer = () => null;
        var (done, runs) = await store.FinishAsync(job);

        Assert.Equal((JobCompletionKind.Retry, "PTTAVM_RATE_LIMITED"), (waiting.Kind, waiting.ErrorCode));
        Assert.Equal((JobCompletionKind.Succeeded, null, 1), (done.Kind, done.ErrorCode, runs));
    }

    // The list could not be read: accepted is all that is known, and all that is said.
    [PostgreSqlFact]
    public async Task AnOpeningWhoseListCannotBeReadIsNotCalledDone()
    {
        var (store, cards) = await PttAvmAsync();
        store.Port.ReadAnswer = () => Timeout;
        var job = (await store.AskAsync([cards[0].Id], close: false)).Value;

        var (done, _) = await store.FinishAsync(job);

        Assert.Equal((JobCompletionKind.Succeeded, "PTTAVM_SALE_STATUS_UNCONFIRMED"), (done.Kind, done.ErrorCode));
        Assert.Contains("yeni durumu okunamadı", done.ErrorSummary);
        Assert.Single(store.Port.Calls);
        Assert.Equal(PanelSaleRequests.Checking, (await MarkAsync(store, cards[0].Id))?.Outcome);
    }

    // The owner's last click decides: a bulk opening still running leaves the product he closed meanwhile.
    [PostgreSqlFact]
    public async Task ALaterRequestTakesTheProductOver()
    {
        var store = await new SaleStatusStore(fixture, PlatformCodes.PttAvm).OpenAsync();
        var first = await store.AddModelAsync("MDL1", ["Siyah"], "11", Off);
        var second = await store.AddModelAsync("MDL2", ["Siyah"], "12", Off);
        var opening = (await store.AskAsync([first[0].Id, second[0].Id], close: false)).Value;
        store.Time.Now += TimeSpan.FromSeconds(1);
        var closing = (await store.AskAsync([second[0].Id], close: true)).Value;

        await store.FinishAsync(closing);
        var (done, _) = await store.FinishAsync(opening);

        Assert.Equal(JobCompletionKind.Succeeded, done.Kind);
        Assert.Equal([("12", true), ("11", false)], store.Port.Calls);
        Assert.Equal(Off, store.Port.Models["12"].State);
    }

    [PostgreSqlFact]
    public async Task TheWriteSwitchIsAskedAgainByTheJob()
    {
        var (store, cards) = await PttAvmAsync();
        var job = (await store.AskAsync([cards[0].Id], close: false)).Value;

        var off = await store.RunAsync(job, globalWrites: false);
        await using (var db = fixture.CreateContext())
            await db.ConnectionSyncPolicies.Where(x => x.TenantId == store.TenantId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Enabled, false));
        var manualOff = await store.RunAsync(job);

        Assert.Equal((JobCompletionKind.Blocked, "EXTERNAL_WRITES_DISABLED"), (off.Kind, off.ErrorCode));
        Assert.Equal((JobCompletionKind.Blocked, PttAvmManualWritePolicy.DisabledCode), (manualOff.Kind, manualOff.ErrorCode));
        Assert.Empty(store.Port.Calls);
    }

    // R5, the owner's real use: 85 models with PTT AVM's write quota (one call in 15 s). The job gives its place back every
    // minute, so a sale's stock waits for one call at most, and the whole takes about 25 minutes.
    [PostgreSqlFact]
    public async Task EightyFiveModelsGoInShortSlices()
    {
        var store = await new SaleStatusStore(fixture, PlatformCodes.PttAvm).OpenAsync();
        var products = new List<Guid>();
        for (var index = 0; index < 85; index++) products.AddRange((await store.AddModelAsync($"MDL{index:000}", ["Siyah"], $"{1000 + index}", Off)).Select(card => card.Id));
        store.Port.OnCall = () => store.Time.Now += TimeSpan.FromSeconds(15);
        var job = (await store.AskAsync(products, close: false)).Value;
        var started = store.Time.Now;
        var longest = TimeSpan.Zero;
        while ((await store.PayloadAsync(job)).WrittenAt is null)
        {
            var sliceStart = store.Time.Now;
            var slice = await store.RunAsync(job);
            Assert.True(slice.Continues, slice.ErrorSummary);
            longest = store.Time.Now - sliceStart > longest ? store.Time.Now - sliceStart : longest;
            store.Time.Now += slice.RetryAfter!.Value;
        }
        var written = store.Time.Now - started;
        var (done, _) = await store.FinishAsync(job);

        Assert.Equal(JobCompletionKind.Succeeded, done.Kind);
        Assert.Equal(85, store.Port.Calls.Select(call => call.Code).Distinct().Count());
        Assert.Equal(85, store.Port.Calls.Count);
        Assert.InRange(longest, TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(75));
        Assert.InRange(written, TimeSpan.FromMinutes(21), TimeSpan.FromMinutes(24));
    }

    // R2 on PTT AVM: a closed product keeps taking price and stock, so closing pauses nothing and an opening owes nothing.
    [PostgreSqlFact]
    public async Task OnPttAvmPriceAndStockKeepFlowingWhileClosed()
    {
        var (store, cards) = await PttAvmAsync(On);
        await store.FinishAsync((await store.AskAsync([cards[0].Id], close: true)).Value);
        await ChangeStockAsync(store, cards[0].Variants[0].VariantId, 2);

        await using var db = fixture.CreateContext();
        Assert.All(await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == store.TenantId).ToListAsync(), offer => Assert.Equal("ACTIVE", offer.Status));
        var due = await new PriceInventoryComposer(db).BuildAsync(store.TenantId, store.Connection.Id, new() { Automatic = true }, CancellationToken.None);
        Assert.True(due.Succeeded, due.Error?.Message);
        Assert.Equal(2m, due.Value!.Lines.Single(line => line.VariantId == cards[0].Variants[0].VariantId).Quantity);
    }

    [PostgreSqlFact]
    public async Task AnOpeningWithNothingDueSendsNoPriceOrStock()
    {
        var (store, cards) = await PttAvmAsync();

        await store.FinishAsync((await store.AskAsync([cards[0].Id], close: false)).Value);

        Assert.Empty(await StockSendsAsync(store));
    }

    // An offer an import made passive while the product was closed (its updates stopped): PTT AVM takes price and stock while
    // closed, so they go first, whatever the marks say, and the product is opened only once PTT AVM holds them.
    [PostgreSqlFact]
    public async Task OnPttAvmTheStockGoesBeforeTheOpening()
    {
        var (store, cards) = await PttAvmAsync(Off, offerStatus: "INACTIVE");
        var other = await store.AddModelAsync("HAZIR", ["Siyah"], "78", Off);
        var job = (await store.AskAsync([cards[0].Id, other[0].Id], close: false)).Value;

        var waiting = await store.RunAsync(job);

        // A product that owes nothing does not wait for the other one's stock.
        Assert.True(waiting.Continues, waiting.ErrorSummary);
        Assert.Contains("1 ürünün fiyat ve stoğu", waiting.ErrorSummary);
        Assert.Equal([("78", false)], store.Port.Calls);
        var send = Assert.Single(await StockSendsAsync(store));
        Assert.True(send.Manual);
        Assert.Equal(4, send.Lines.Count);
        Assert.All(send.Lines, line => Assert.Equal(5m, line.Quantity));
        Assert.True((await store.RunAsync(job)).Continues);
        Assert.Single(await StockSendsAsync(store));
        Assert.Single(store.Port.Calls);

        await EndStockSendAsync(store, JobStatus.Succeeded);
        var (done, _) = await store.FinishAsync(job);

        Assert.Equal((JobCompletionKind.Succeeded, null), (done.Kind, done.ErrorCode));
        Assert.Equal([("78", false), ("2000755920", false)], store.Port.Calls);
    }

    // Its price and stock did not get through: it stays closed, the owner is told why, and starting the job again sends them anew.
    [PostgreSqlFact]
    public async Task OnPttAvmAProductWhoseStockDidNotGetThroughStaysClosed()
    {
        var (store, cards) = await PttAvmAsync(Off, offerStatus: "INACTIVE");
        var job = (await store.AskAsync([cards[0].Id], close: false)).Value;
        await store.RunAsync(job);
        await EndStockSendAsync(store, JobStatus.Blocked, "PttAVM fiyat-stok isteğini reddetti: Ürün kilitli.");

        var (done, _) = await store.FinishAsync(job);

        Assert.Empty(store.Port.Calls);
        Assert.Equal((JobCompletionKind.ManualReview, "PTTAVM_SALE_STATUS_STOCK_NOT_SENT"), (done.Kind, done.ErrorCode));
        Assert.Contains("1 ürün açılmadı", done.ErrorSummary);
        Assert.Contains("MZ036; nedeni: PttAVM fiyat-stok isteğini reddetti: Ürün kilitli", done.ErrorSummary);
        Assert.All(await LinksAsync(store), link => Assert.Null(link.PanelSaleRequest));

        Assert.True((await store.RunAsync(job)).Continues);
        Assert.Equal(2, (await StockSendsAsync(store)).Count);
        await EndStockSendAsync(store, JobStatus.Succeeded);
        await store.FinishAsync(job);
        Assert.Equal([("2000755920", false)], store.Port.Calls);
    }

    // A sale while the send waited: the newer values take its place, and the opening waits for those.
    [PostgreSqlFact]
    public async Task OnPttAvmTheOpeningWaitsForTheStockThatReplacedTheFirstSend()
    {
        var (store, cards) = await PttAvmAsync(Off, offerStatus: "INACTIVE");
        var job = (await store.AskAsync([cards[0].Id], close: false)).Value;
        await store.RunAsync(job);
        await ChangeStockAsync(store, cards[0].Variants[0].VariantId, 1);
        await EndStockSendAsync(store, JobStatus.Cancelled, "Fiyat veya stok yeni bir sürüme geçti.", "PRICE_INVENTORY_SUPERSEDED");

        Assert.True((await store.RunAsync(job)).Continues);

        Assert.Empty(store.Port.Calls);
        var second = (await StockSendsAsync(store))[1];
        Assert.Equal(1m, second.Lines.Single(line => line.VariantId == cards[0].Variants[0].VariantId).Quantity);
    }

    // A sale while PTT AVM's answer was on its way: the send succeeded (PRICE_INVENTORY_LINES_SUPERSEDED), but with the stock from
    // before the sale. The sale's stock goes first too.
    [PostgreSqlFact]
    public async Task OnPttAvmASaleDuringTheSendGoesBeforeTheOpeningToo()
    {
        var (store, cards) = await PttAvmAsync(Off, offerStatus: "INACTIVE");
        var job = (await store.AskAsync([cards[0].Id], close: false)).Value;
        await store.RunAsync(job);
        await ChangeStockAsync(store, cards[0].Variants[0].VariantId, 0);
        await EndStockSendAsync(store, JobStatus.Succeeded, "Pazar yeri tüm satırları aldı; 1 satırın stoğu değişti.", "PRICE_INVENTORY_LINES_SUPERSEDED");

        Assert.True((await store.RunAsync(job)).Continues);

        Assert.Empty(store.Port.Calls);
        var sends = await StockSendsAsync(store);
        Assert.Equal(2, sends.Count);
        Assert.Equal(0m, sends[1].Lines.Single(line => line.VariantId == cards[0].Variants[0].VariantId).Quantity);
        await EndStockSendAsync(store, JobStatus.Succeeded);
        await store.FinishAsync(job);
        Assert.Equal([("2000755920", false)], store.Port.Calls);
    }

    // The write switch went off while the opening waited: both jobs stopped. Started again hours later with the switch on, the send
    // is queued anew; its old end and its old wait are not this run's answer.
    [PostgreSqlFact]
    public async Task OnPttAvmAnOpeningStartedAgainSendsItsStockAnew()
    {
        var (store, cards) = await PttAvmAsync(Off, offerStatus: "INACTIVE");
        var job = (await store.AskAsync([cards[0].Id], close: false)).Value;
        await store.RunAsync(job);
        await EndStockSendAsync(store, JobStatus.Blocked, "Dış yazma kapalı olduğu için fiyat-stok gönderimi çalıştırılmadı.", "EXTERNAL_WRITES_DISABLED");
        Assert.Equal("EXTERNAL_WRITES_DISABLED", (await store.RunAsync(job, globalWrites: false)).ErrorCode);
        store.Time.Now += TimeSpan.FromHours(5);
        await using (var db = fixture.CreateContext())
            await db.IntegrationJobs.Where(x => x.Id == job).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.RetriedAt, store.Time.Now));

        var again = await store.RunAsync(job);

        Assert.True(again.Continues, again.ErrorSummary);
        Assert.Equal(2, (await StockSendsAsync(store)).Count);
        await EndStockSendAsync(store, JobStatus.Succeeded);
        await store.FinishAsync(job);
        Assert.Equal([("2000755920", false)], store.Port.Calls);
    }

    // A product published from the panel has no PTT AVM barcode here until a product pull. A product with variants is sent by that
    // barcode only, so the build leaves it out as "no change" although its stock changed: it is not opened over that.
    [PostgreSqlFact]
    public async Task OnPttAvmAProductWhoseStockCannotBeSentStaysClosed()
    {
        var (store, cards) = await PttAvmAsync();
        await using (var db = fixture.CreateContext())
            await db.MarketplaceProductLinks.Where(x => x.TenantId == store.TenantId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.ExternalCode, (string?)null));
        await ChangeStockAsync(store, cards[1].Variants[0].VariantId, 0);

        var (done, _) = await store.FinishAsync((await store.AskAsync([cards[0].Id], close: false)).Value);

        Assert.Empty(store.Port.Calls);
        Assert.Equal((JobCompletionKind.ManualReview, "PTTAVM_SALE_STATUS_STOCK_NOT_SENT"), (done.Kind, done.ErrorCode));
        Assert.Contains("Platformdan Ürün Çek", done.ErrorSummary);
        // With nothing owed the missing barcode holds nothing back.
        await using (var db = fixture.CreateContext())
            await db.ChannelOffers.Where(x => x.TenantId == store.TenantId && x.VariantId == cards[1].Variants[0].VariantId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.LastStockProjectionVersion, 4));
        await store.FinishAsync((await store.AskAsync([cards[0].Id], close: false, "click-2")).Value);
        Assert.Equal([("2000755920", false)], store.Port.Calls);
    }

    // A send that never ends does not hold the opening for ever: after four hours the product is given up, still closed, and he is told.
    [PostgreSqlFact]
    public async Task OnPttAvmAnOpeningDoesNotWaitForItsStockForEver()
    {
        var (store, cards) = await PttAvmAsync(Off, offerStatus: "INACTIVE");
        var job = (await store.AskAsync([cards[0].Id], close: false)).Value;
        await store.RunAsync(job);
        store.Time.Now += SaleStatusJobService.StockWait;
        Assert.True((await store.RunAsync(job)).Continues);
        store.Time.Now += TimeSpan.FromMinutes(1);

        var (done, _) = await store.FinishAsync(job);

        Assert.Empty(store.Port.Calls);
        Assert.Equal((JobCompletionKind.ManualReview, "PTTAVM_SALE_STATUS_STOCK_NOT_SENT"), (done.Kind, done.ErrorCode));
        Assert.Contains("gönderim dört saatte bitmedi", done.ErrorSummary);
    }

    // He closes the product while its opening waits for the stock: the closing goes at once and the opening ends without a call.
    [PostgreSqlFact]
    public async Task OnPttAvmAClosingDoesNotWaitAndEndsTheWaitingOpening()
    {
        var (store, cards) = await PttAvmAsync(state: null, offerStatus: "INACTIVE");
        var opening = (await store.AskAsync([cards[0].Id], close: false)).Value;
        Assert.True((await store.RunAsync(opening)).Continues);
        store.Time.Now += TimeSpan.FromSeconds(5);

        await store.RunAsync((await store.AskAsync([cards[0].Id], close: true, "click-2")).Value);
        var ended = await store.RunAsync(opening);

        Assert.Equal([("2000755920", true)], store.Port.Calls);
        Assert.Equal((JobCompletionKind.Succeeded, "SALE_STATUS_SUPERSEDED"), (ended.Kind, ended.ErrorCode));
    }

    // Two unclear answers in a row are told by when they came: a product that waited for its stock is asked after later ones of the list.
    [PostgreSqlFact]
    public async Task OnPttAvmTwoUnclearAnswersInARowStopTheRestInWhateverOrderTheyCame()
    {
        var store = await new SaleStatusStore(fixture, PlatformCodes.PttAvm).OpenAsync();
        var products = new List<Guid>();
        foreach (var (model, number, offers) in new[] { ("MDL1", "11", "INACTIVE"), ("MDL2", "12", "ACTIVE"), ("MDL3", "13", "ACTIVE"), ("MDL4", "14", "INACTIVE") })
            products.AddRange((await store.AddModelAsync(model, ["Siyah"], number, Off, offerStatus: offers)).Select(card => card.Id));
        store.Port.Answer = code => code == "12" ? null : Timeout;
        store.Port.OnCall = () => store.Time.Now += TimeSpan.FromSeconds(1);
        var job = (await store.AskAsync(products, close: false)).Value;
        await store.RunAsync(job);
        await EndStockSendAsync(store, JobStatus.Succeeded);

        await store.RunAsync(job);

        Assert.Equal(["12", "13", "11"], store.Port.Calls.Select(call => call.Code));
        Assert.Equal(SaleStatusUnitResults.NotSent, (await store.PayloadAsync(job)).Units!.Single(unit => unit.Label == "MDL4").Result);
    }

    // R2 on Pazarama: its updates stop with the closing (as before), so what changed meanwhile goes with the opening, before any
    // automatic round and whether or not the automatic writes are on.
    [PostgreSqlFact]
    public async Task OnPazaramaTheStockThatMovedWhileClosedGoesWithTheOpening()
    {
        var store = await new SaleStatusStore(fixture, PlatformCodes.Pazarama).OpenAsync();
        var cards = await store.AddModelAsync("MZ036", ["Siyah"], null, saleState: null);
        var variant = cards[0].Variants[0];
        var (closed, _) = await store.FinishAsync((await store.AskAsync([cards[0].Id], close: true)).Value);
        await ChangeStockAsync(store, variant.VariantId, 1);
        await using (var db = fixture.CreateContext())
        {
            Assert.All(await db.ChannelOffers.AsNoTracking().Where(x => x.TenantId == store.TenantId).ToListAsync(), offer => Assert.Equal("INACTIVE", offer.Status));
            Assert.False((await new PriceInventoryComposer(db).BuildAsync(store.TenantId, store.Connection.Id, new() { Automatic = true }, CancellationToken.None)).Succeeded);
        }
        Assert.Empty(await StockSendsAsync(store));

        store.Time.Now += TimeSpan.FromHours(1);
        var (opened, _) = await store.FinishAsync((await store.AskAsync([cards[0].Id], close: false, "click-2")).Value);

        var send = Assert.Single(await StockSendsAsync(store));
        Assert.Equal(1m, send.Lines.Single(line => line.VariantId == variant.VariantId).Quantity);
        // Pazarama's list never says whether a product is on sale: the panel says that, once, instead of claiming a result.
        Assert.All([closed, opened], result => Assert.Equal((JobCompletionKind.Succeeded, "PAZARAMA_SALE_STATUS_UNCONFIRMED"), (result.Kind, result.ErrorCode)));
        Assert.Equal(2, store.Port.Reads.Count);
        Assert.Equal(PanelSaleRequests.Unreported, (await MarkAsync(store, cards[0].Id))?.Outcome);
        await using var after = fixture.CreateContext();
        Assert.All(await after.ChannelOffers.AsNoTracking().Where(x => x.TenantId == store.TenantId).ToListAsync(), offer => Assert.Equal("ACTIVE", offer.Status));
    }

    // One Pazarama answer may hold a yes, a no and an unclear barcode: each keeps its own.
    [PostgreSqlFact]
    public async Task OnPazaramaEachBarcodeKeepsItsOwnAnswer()
    {
        var store = await new SaleStatusStore(fixture, PlatformCodes.Pazarama).OpenAsync();
        var cards = await store.AddModelAsync("MZ036", ["Siyah", "Mavi"], null, saleState: null);
        var (accepted, refused, unclear) = (cards[0].Variants[0].Sku, cards[0].Variants[1].Sku, cards[1].Variants[0].Sku);
        store.Port.Line = code => code == refused ? new(code, false, null, "PAZARAMA_SALE_STATUS_REJECTED", false, "Ürün bulunamadı")
            : code == unclear ? new(code, false, null, "PAZARAMA_SALE_STATUS_UNCERTAIN", true, null) : null;

        var (done, _) = await store.FinishAsync((await store.AskAsync(cards.Select(card => card.Id), close: true)).Value);

        Assert.Equal((JobCompletionKind.ManualReview, "PAZARAMA_SALE_STATUS_RESULT_UNKNOWN"), (done.Kind, done.ErrorCode));
        Assert.Contains("Ürün bulunamadı", done.ErrorSummary);
        await using var db = fixture.CreateContext();
        var offers = await (from offer in db.ChannelOffers.AsNoTracking()
                            join variant in db.ProductVariants.AsNoTracking() on offer.VariantId equals variant.Id
                            where offer.TenantId == store.TenantId
                            select new { variant.Sku, offer.Status }).ToDictionaryAsync(x => x.Sku, x => x.Status);
        // A closing pauses the stock before the call; a refused barcode gets it back, an unclear one stays paused until the list shows it.
        Assert.Equal(("INACTIVE", "ACTIVE", "INACTIVE"), (offers[accepted], offers[refused], offers[unclear]));
        var links = (await LinksAsync(store)).ToDictionary(link => link.ExternalId);
        Assert.Equal((Off, null, Off), (links[accepted].PanelSaleRequest, links[refused].PanelSaleRequest, links[unclear].PanelSaleRequest));
    }

    private async Task ChangeStockAsync(SaleStatusStore store, Guid variantId, decimal quantity)
    {
        await using var db = fixture.CreateContext();
        await db.InventoryItems.Where(x => x.TenantId == store.TenantId && x.VariantId == variantId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.OnHand, quantity).SetProperty(x => x.Available, quantity).SetProperty(x => x.ProjectionVersion, x => x.ProjectionVersion + 1));
    }

    // The worker's end of the open price and stock sends, half a minute later: a send queued after it has a later creation time.
    private async Task EndStockSendAsync(SaleStatusStore store, JobStatus status, string? summary = null, string? code = null)
    {
        store.Time.Now += TimeSpan.FromSeconds(30);
        await using var db = fixture.CreateContext();
        await db.IntegrationJobs.Where(x => x.TenantId == store.TenantId && x.JobType == MarketplaceJobTypes.PriceInventorySync && x.Status == JobStatus.Pending)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, status).SetProperty(x => x.LastErrorSummary, summary).SetProperty(x => x.LastErrorCode, code));
    }

    private async Task<List<PriceInventoryJobPayload>> StockSendsAsync(SaleStatusStore store)
    {
        await using var db = fixture.CreateContext();
        var jobs = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == store.TenantId && x.JobType == MarketplaceJobTypes.PriceInventorySync).OrderBy(x => x.CreatedAt).ToListAsync();
        Assert.All(jobs, job => Assert.Equal(JobPriorityPolicy.UserAction, job.Priority));
        return [.. jobs.Select(job => System.Text.Json.JsonSerializer.Deserialize<PriceInventoryJobPayload>(job.PayloadJson)!)];
    }
}
