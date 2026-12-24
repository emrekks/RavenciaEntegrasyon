using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner, 2 Dec 2026: a PTT AVM stock change sends the changed variant alone, without prices, and every such product checks
// itself on PTT AVM (PttAvmPartialVariantPolicy). Review of 2 Dec 2026: the checks read PTT AVM through the real SOAP client
// (synthetic answers shaped like StokKontrolListesi and GetProductsWithVariants), the trial carries one partial product per
// request, one checked request is on its way per connection, a price that moved or a record that went is unsafe, a read
// after the send that fails is read again later (never a second write on no evidence), and the catch-up scan goes whole.
[Collection("postgres-integration")]
public sealed class PttAvmPartialVariantPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Model = "PS-MODEL";
    private const string Model2 = "PS-MODEL2";
    private static readonly string[] Sizes = ["S", "M", "L"];
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed record Seeded(Guid TenantId, Guid ConnectionId, Guid ProductId, Guid Small, Guid Medium, Guid Large, Guid? Small2 = null);

    // One model of three sizes (two with secondModel), every variant last confirmed by PTT AVM at 5 pieces and 120 TL under its
    // own code ("{model}/{n}", as GetProductsWithVariants names its records); the small one has sold one since (4 left).
    private async Task<Seeded> SeedAsync(string name, Action<AppDbContext, Seeded>? extra = null, bool secondModel = false)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"ptt-partial-{name}-{Guid.NewGuid():N}"[..40], DisplayName = name, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "PTTAVM", Environment = "PRODUCTION", DisplayName = "PTT AVM", ExternalStoreId = "store-1", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{\"ExternalWritesEnabled\":true}", Version = 1 };
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        foreach (var policy in new[] { MarketplaceExternalWritePolicies.Stock, MarketplaceExternalWritePolicies.Price })
            db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = policy, IntervalSeconds = 0, Enabled = true, UserDefined = true, Version = 1 });
        var products = new List<(Guid Product, List<Guid> Variants)>();
        foreach (var model in secondModel ? new[] { Model, Model2 } : [Model])
        {
            var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = model, Description = "partial", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
            db.Products.Add(product);
            db.MarketplaceProductLinks.Add(new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ProductId = product.Id, ExternalId = model == Model ? "1523" : "1524", ExternalCode = model });
            var ids = new List<Guid>();
            for (var index = 0; index < Sizes.Length; index++)
            {
                var size = Sizes[index];
                var sku = $"{model}-{size}";
                var code = $"{model}/{index + 1}";
                var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = sku, SkuNormalized = sku, Barcode = sku, BarcodeNormalized = sku, ModelCode = model, OptionSignature = $"Renk=Siyah|Beden={size}", CreatedAt = now, UpdatedAt = now };
                ids.Add(variant.Id);
                var sold = size == "S";
                var inventory = new InventoryItem { Id = Guid.CreateVersion7(), TenantId = tenant.Id, VariantId = variant.Id, LocationCode = "MAIN", OnHand = sold ? 4m : 5m, Available = sold ? 4m : 5m, ProjectionVersion = sold ? 2 : 1, Version = 1 };
                var offer = new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = variant.Id, ListPrice = 120m, SalePrice = 120m, Currency = "TRY", VatRate = 20m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE", PriceVersion = 1, Version = 1 };
                offer.LastPriceHash = PriceInventoryComposer.PttAvmPriceHash(offer);
                offer.LastStockProjectionVersion = 1;
                offer.LastSentCode = code;
                offer.LastSentQuantity = 5m;
                offer.LastSentSalePrice = PriceInventoryComposer.PttAvmPriceInForce(offer, variant, new Dictionary<Guid, (decimal? Sale, decimal? List)>());
                offer.LastSentListPrice = offer.LastSentSalePrice;
                db.ProductVariants.Add(variant);
                db.InventoryItems.Add(inventory);
                db.ChannelOffers.Add(offer);
                db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = variant.Id, ExternalId = code, Version = 1 });
            }
            products.Add((product.Id, ids));
        }
        var seeded = new Seeded(tenant.Id, connection.Id, products[0].Product, products[0].Variants[0], products[0].Variants[1], products[0].Variants[2], secondModel ? products[1].Variants[0] : null);
        extra?.Invoke(db, seeded);
        await db.SaveChangesAsync();
        return seeded;
    }

    private async Task<PriceInventoryDraft> BuildAsync(Seeded seeded, bool automatic = true, Guid? productId = null, IReadOnlyCollection<Guid>? resend = null, Guid? variantId = null)
    {
        await using var db = fixture.CreateContext();
        var build = await new PriceInventoryComposer(db).BuildAsync(seeded.TenantId, seeded.ConnectionId, new() { VariantId = variantId, ProductId = productId, Automatic = automatic, ResendVariantIds = resend, ResendRideAlong = resend is not null, ResendPrice = resend is not null }, CancellationToken.None);
        Assert.True(build.Succeeded, build.Error?.Message);
        return build.Value!;
    }

    [PostgreSqlFact]
    public async Task AStockChange_SendsTheChangedVariantAloneWithoutAnyPrice()
    {
        var seeded = await SeedAsync("format");

        var draft = await BuildAsync(seeded);

        var item = Assert.Single(PttAvmPriceInventoryRules.Items(draft.PayloadJson)!);
        Assert.Equal(new PttAvmPriceInventoryRules.Item(Model, null, null, null, [new([new("Renk", "Siyah"), new("Beden", "S")], 4, null)]), item);
        Assert.DoesNotContain("price", draft.PayloadJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("vatRate", draft.PayloadJson, StringComparison.OrdinalIgnoreCase);
        var request = XElement.Parse($"<root>{PttAvmPriceInventoryRules.ItemsXml([item])}</root>").Elements().Single();
        Assert.Equal(["Barcode", "Variants"], request.Elements().Select(x => x.Name.LocalName));
        Assert.Equal(["Attributes", "Quantity"], request.Descendants().First(x => x.Name.LocalName == "Variant").Elements().Select(x => x.Name.LocalName));
        // One line, the sold variant, recorded without a price; the request names the product it checks and the record sent.
        var line = Assert.Single(draft.Lines);
        Assert.Equal((seeded.Small, $"{Model}/1", Model, 4m, true), (line.VariantId, line.Barcode, line.ExternalVariantId, line.Quantity, line.PriceOmitted));
        var partial = Assert.Single(draft.PttAvmPartial!);
        Assert.Equal((Model, 4, 14, (int?)15), (partial.ProductCode, partial.SentQuantity, partial.FamilyQuantity, partial.PreviousFamilyQuantity));
        Assert.Equal([seeded.Small], partial.SentVariantIds);
        Assert.Equal([$"{Model}/1"], partial.SentCodes);
    }

    [PostgreSqlFact]
    public async Task APriceChange_APanelSendAndAFullReconciliation_GoWhole()
    {
        var priced = await SeedAsync("price", (db, seeded) =>
        {
            var offer = db.ChannelOffers.Local.Single(x => x.VariantId == seeded.Medium);
            offer.ListPrice = 130m; offer.SalePrice = 130m;
        });
        AssertWhole(await BuildAsync(priced), 120m, mediumDifference: 10m);

        var panel = await SeedAsync("panel");
        AssertWhole(await BuildAsync(panel, automatic: false, productId: panel.ProductId), 120m);

        var full = await SeedAsync("full");
        AssertWhole(await BuildAsync(full, resend: [full.Small]), 120m);
    }

    // COD-007 (audit of 6 Dec 2026): whether partial sends are paused is judged by the clock the build is given (the job's),
    // not the machine's: the same pause sends the family whole before its end and partially after it.
    [PostgreSqlFact]
    public async Task APartialSendPause_IsJudgedByTheBuildsClock()
    {
        var pausedUntil = new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var seeded = await SeedAsync("clock", (db, s) => db.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = s.TenantId, ConnectionId = s.ConnectionId, ResourceType = PttAvmPartialVariantPolicy.StateResource, OpaqueCursor = new PttAvmPartialVariantState(PausedUntil: pausedUntil).ToJson(), Version = 1 }));
        async Task<PriceInventoryDraft> BuildAtAsync(DateTimeOffset now)
        {
            await using var db = fixture.CreateContext();
            var build = await new PriceInventoryComposer(db, timeProvider: new FrozenClock(now)).BuildAsync(seeded.TenantId, seeded.ConnectionId, new() { Automatic = true }, CancellationToken.None);
            Assert.True(build.Succeeded, build.Error?.Message);
            return build.Value!;
        }

        AssertWhole(await BuildAtAsync(pausedUntil.AddMinutes(-1)), 120m);
        Assert.Single((await BuildAtAsync(pausedUntil.AddMinutes(1))).PttAvmPartial!);
    }

    [PostgreSqlFact]
    public async Task AConnectionFoundUnsafe_SendsEveryFamilyWhole()
    {
        var seeded = await SeedAsync("unsafe", (db, s) => db.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = s.TenantId, ConnectionId = s.ConnectionId, ResourceType = PttAvmPartialVariantPolicy.StateResource, LastErrorAt = DateTimeOffset.UtcNow, LastError = "test", Version = 1 }));

        AssertWhole(await BuildAsync(seeded), 120m);
    }

    private static void AssertWhole(PriceInventoryDraft draft, decimal productPrice, decimal mediumDifference = 0m)
    {
        var item = Assert.Single(PttAvmPriceInventoryRules.Items(draft.PayloadJson)!);
        AssertWholeItem(item, productPrice, [0m, mediumDifference, 0m]);
        Assert.Equal(3, draft.Lines.Count);
        Assert.All(draft.Lines, line => Assert.False(line.PriceOmitted));
        Assert.Null(draft.PttAvmPartial);
    }

    // The family with its price and every variant (S, M, L) with its difference and the panel's stock (S sold one: 4, 5, 5).
    private static void AssertWholeItem(PttAvmPriceInventoryRules.Item item, decimal productPrice = 120m, decimal[]? differences = null)
    {
        Assert.Equal(productPrice, item.PriceWithVat);
        var bySize = item.Variants!.ToDictionary(x => x.Attributes.Single(a => a.Definition == "Beden").Value);
        Assert.Equal([4, 5, 5], Sizes.Select(size => bySize[size].Quantity));
        Assert.Equal(differences ?? [0m, 0m, 0m], Sizes.Select(size => bySize[size].Price!.Value));
    }

    // PTT AVM before the send: the panel's last total (15), 120 TL, three records without a difference.
    private static readonly ShopProduct Before = new(Model, 15m);
    private static readonly ShopProduct After = new(Model, 14m);

    [PostgreSqlFact]
    public async Task UnchangedAfterThePartialSend_IsVerifiedThroughTheSoapReads()
    {
        var seeded = await SeedAsync("verified");
        var port = new PttPort(Shop(Before), Shop(After));

        var (submit, poll) = await SendAsync(seeded, port);

        Assert.True(submit.Kind == JobCompletionKind.Retry, submit.ErrorSummary);
        Assert.True(poll.Succeeded, poll.ErrorSummary);
        Assert.Null(poll.ErrorCode);
        Assert.Equal(2, port.Reads);
        // Each read asked the product list for the model and the variant list once.
        Assert.Equal(2, port.Calls.Count(x => x == "StokKontrolListesi"));
        Assert.Equal(2, port.Calls.Count(x => x == PttAvmHttpClient.ProductsWithVariants));
        Assert.Null(Assert.Single(PttAvmPriceInventoryRules.Items(Assert.Single(port.Pushes))!).PriceWithVat);
        await using var db = fixture.CreateContext();
        var log = Assert.Single(await db.PriceStockSendLogs.AsNoTracking().Where(x => x.TenantId == seeded.TenantId).ToListAsync());
        Assert.Equal((seeded.Small, 4m, (decimal?)null, PriceStockSendResults.Applied), (log.VariantId, log.NewQuantity, log.NewSalePrice, log.Result));
        var state = await StateAsync(db, seeded);
        Assert.Null(state.LastErrorAt);
        var counters = PttAvmPartialVariantState.Parse(state.OpaqueCursor);
        Assert.Equal((1, 1, (Guid?)null), (counters.Verified, counters.Streak, counters.CheckJobId));
        Assert.Equal(1, await db.IntegrationJobs.CountAsync(x => x.TenantId == seeded.TenantId && x.JobType == MarketplaceJobTypes.PriceInventorySync));
        // The offer's stock mark moved on; its confirmed price stays.
        var offer = await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.TenantId == seeded.TenantId && x.VariantId == seeded.Small);
        Assert.Equal((2L, 4m), (offer.LastStockProjectionVersion, offer.LastSentQuantity!.Value));
    }

    // 3 Dec 2026: the live shape (KDVli 0, KDVsiz and KDVOran set, value records with a Limit) is a read the check can judge:
    // the changed variant goes alone without a price and the check holds on the price without VAT and the product stock.
    [PostgreSqlFact]
    public async Task TheLiveShape_SendsTheChangedVariantAloneAndIsVerified()
    {
        var seeded = await SeedAsync("live-shape");
        var port = new PttPort(Shop(Before with { Live = true, Limit = 5m }), Shop(After with { Live = true, Limit = 5m }));

        var (_, poll) = await SendAsync(seeded, port);

        Assert.True(poll.Succeeded, poll.ErrorSummary);
        Assert.Null(poll.ErrorCode);
        var item = Assert.Single(PttAvmPriceInventoryRules.Items(Assert.Single(port.Pushes))!);
        Assert.Null(item.PriceWithVat);
        Assert.Single(item.Variants!);
        await using var db = fixture.CreateContext();
        var state = await StateAsync(db, seeded);
        Assert.Null(state.LastErrorAt);
        var counters = PttAvmPartialVariantState.Parse(state.OpaqueCursor);
        Assert.Equal((1, 1, (Guid?)null, (PttAvmPartialFallback?)null), (counters.Verified, counters.Streak, counters.CheckJobId, counters.LastFallback));
    }

    // The same shape with the price without VAT moved by the send: unsafe for good, the family goes whole at once.
    [PostgreSqlFact]
    public async Task TheLiveShapeWithAMovedPriceWithoutVat_IsUnsafe()
    {
        var seeded = await SeedAsync("live-shape-price");
        var port = new PttPort(Shop(Before with { Live = true }), Shop(After with { Live = true, Price = 108m }));

        var (_, poll) = await SendAsync(seeded, port);

        Assert.Equal(PttAvmPartialVariantPolicy.UnsafeCode, poll.ErrorCode);
        await using var db = fixture.CreateContext();
        Assert.NotNull((await StateAsync(db, seeded)).LastErrorAt);
    }

    [PostgreSqlFact]
    public async Task AProductStockAtTheSentVariant_IsUnsafeAndGoesWholeAtOnce()
    {
        var seeded = await SeedAsync("failed");
        // PTT AVM set the product's stock to the variant sent (4), not to every variant's (14).
        var port = new PttPort(Shop(Before), Shop(After with { Quantity = 4m }));

        var (_, poll) = await SendAsync(seeded, port);

        Assert.Equal(JobCompletionKind.ManualReview, poll.Kind);
        Assert.Equal(PttAvmPartialVariantPolicy.UnsafeCode, poll.ErrorCode);
        await using var db = fixture.CreateContext();
        Assert.Contains("14", (await StateAsync(db, seeded)).LastError, StringComparison.Ordinal);
        await AssertUnsafeFallbackAsync(db, seeded);
        // Every send of the connection goes whole from now on: the next stock change (one medium sold) carries the family.
        var medium = await db.InventoryItems.SingleAsync(x => x.TenantId == seeded.TenantId && x.VariantId == seeded.Medium);
        medium.Available = 4m; medium.OnHand = 4m; medium.ProjectionVersion = 2; medium.Version++;
        await db.SaveChangesAsync();
        var next = Assert.Single(PttAvmPriceInventoryRules.Items((await BuildAsync(seeded)).PayloadJson)!);
        Assert.Equal((120m, 3), (next.PriceWithVat!.Value, next.Variants!.Count));
    }

    // Review of 2 Dec 2026: a record not sent is gone after the send (PTT AVM dropped the zero-stock variant).
    [PostgreSqlFact]
    public async Task AnUnsentVariantMissingAfterTheSend_IsUnsafeAndGoesWholeWithThePanelsValues()
    {
        var seeded = await SeedAsync("record-gone");
        var port = new PttPort(Shop(Before), Shop(After with { Records = [1, 2] }));

        var (_, poll) = await SendAsync(seeded, port);

        Assert.Equal((JobCompletionKind.ManualReview, PttAvmPartialVariantPolicy.UnsafeCode), (poll.Kind, poll.ErrorCode));
        Assert.Contains("listeden düştü", poll.ErrorSummary, StringComparison.Ordinal);
        await using var db = fixture.CreateContext();
        await AssertUnsafeFallbackAsync(db, seeded);
    }

    // Review of 2 Dec 2026: PTT AVM changed a record's price difference while nothing sent a price (one record held 10 TL):
    // unsafe. Review of 3 Dec 2026: a family the panel prices apart never goes partially, so the panel's prices are one here.
    [PostgreSqlFact]
    public async Task APriceDifferenceThatChangedWithoutBeingSent_IsUnsafeAndGoesWholeAtOnce()
    {
        var seeded = await SeedAsync("difference-moved");
        var port = new PttPort(Shop(Before with { Differences = [0m, 0m, 10m] }), Shop(After with { Differences = [0m, 0m, 0m] }));

        var (_, poll) = await SendAsync(seeded, port);

        Assert.Equal((JobCompletionKind.ManualReview, PttAvmPartialVariantPolicy.UnsafeCode), (poll.Kind, poll.ErrorCode));
        Assert.Contains("fiyat farkı", poll.ErrorSummary, StringComparison.Ordinal);
        await using var db = fixture.CreateContext();
        var whole = await AssertUnsafeFallbackAsync(db, seeded, checkItem: false);
        AssertWholeItem(Assert.Single(PttAvmPriceInventoryRules.Items(whole.PayloadJson)!), 120m);
    }

    [PostgreSqlFact]
    public async Task AProductPriceThatChangedWithoutBeingSent_IsUnsafe()
    {
        var seeded = await SeedAsync("price-moved");
        var port = new PttPort(Shop(Before), Shop(After with { Price = 99.90m }));

        var (_, poll) = await SendAsync(seeded, port);

        Assert.Equal(PttAvmPartialVariantPolicy.UnsafeCode, poll.ErrorCode);
        await using var db = fixture.CreateContext();
        await AssertUnsafeFallbackAsync(db, seeded);
    }

    // 94-1: the write switch went off between the send and its answer. The answer is judged, but no whole send is queued that the
    // switch would block, and nothing says it is on its way.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WritesSwitchedOffBeforeTheAnswer_QueueNoWholeSendAndSaySo(bool unsafeAnswer)
    {
        var seeded = await SeedAsync("writes-off");
        var port = unsafeAnswer ? new PttPort(Shop(Before), Shop(After with { Quantity = 4m })) : new PttPort(Shop(Unexplained), Shop(UnexplainedAfter));
        var jobId = await QueueAsync(seeded);
        await RunAsync(seeded, port, jobId);
        await using var db = fixture.CreateContext();
        await db.PlatformConnections.Where(x => x.Id == seeded.ConnectionId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SettingsJson, "{\"ExternalWritesEnabled\":false}"));

        var poll = await RunAsync(seeded, port, jobId);

        Assert.Equal(unsafeAnswer ? PttAvmPartialVariantPolicy.UnsafeCode : PttAvmPartialVariantPolicy.UnverifiedCode, poll.ErrorCode);
        Assert.Equal(jobId, (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seeded.TenantId && x.JobType == MarketplaceJobTypes.PriceInventorySync)).Id);
        string[] said = [poll.ErrorSummary!, .. await db.PanelNotifications.AsNoTracking().Where(x => x.TenantId == seeded.TenantId).Select(x => x.Message).ToListAsync()];
        Assert.Equal(unsafeAnswer ? 2 : 1, said.Length);
        Assert.All(said, text => Assert.Contains("yeniden gönderilmedi", text, StringComparison.Ordinal));
        Assert.All(said, text => Assert.DoesNotContain("yeniden gönderiliyor", text, StringComparison.Ordinal));
    }

    // Owner, 16 Dec 2026: a stock decrease goes ahead of the queue, a sale's ahead of any other (17 Dec 2026). The whole send that
    // follows an unproven partial one carries the same lowered stock, so it keeps that send's place: a sale's, another
    // decrease's, or in the queue for an increase.
    [PostgreSqlTheory]
    [InlineData(JobPriorityPolicy.Realtime)]
    [InlineData(JobPriorityPolicy.Writes)]
    [InlineData(JobPriorityPolicy.Interactive)]
    public async Task TheWholeSendAfterAnUnprovenPartialOne_KeepsItsPlaceInTheQueue(int priority)
    {
        var seeded = await SeedAsync("place-kept");
        var port = new PttPort(Shop(Before), Shop(After with { Quantity = 4m }));
        var jobId = await QueueAsync(seeded);
        await using var db = fixture.CreateContext();
        await db.IntegrationJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Priority, priority));

        await RunAsync(seeded, port, jobId);
        Assert.Equal(PttAvmPartialVariantPolicy.UnsafeCode, (await RunAsync(seeded, port, jobId)).ErrorCode);

        await FallbackAsync(db, seeded);
        Assert.Equal(priority, await db.IntegrationJobs.Where(x => x.TenantId == seeded.TenantId && x.JobType == MarketplaceJobTypes.PriceInventorySync && x.Id != jobId).Select(x => x.Priority).SingleAsync());
    }

    // The unsafe outcome: the mark for good, the family whole with the panel's stock and prices, one owner notice and one issue.
    private async Task<PriceInventoryJobPayload> AssertUnsafeFallbackAsync(AppDbContext db, Seeded seeded, bool checkItem = true)
    {
        var state = await StateAsync(db, seeded);
        Assert.NotNull(state.LastErrorAt);
        Assert.Null(PttAvmPartialVariantState.Parse(state.OpaqueCursor).CheckJobId);
        Assert.Single(await db.PriceStockSendLogs.AsNoTracking().Where(x => x.TenantId == seeded.TenantId).ToListAsync());
        var whole = await FallbackAsync(db, seeded);
        Assert.Equal([seeded.Small], whole.ResendVariantIds);
        Assert.True(whole.ResendRideAlong);
        if (checkItem) AssertWholeItem(Assert.Single(PttAvmPriceInventoryRules.Items(whole.PayloadJson)!));
        var notice = await db.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == seeded.TenantId);
        Assert.Equal((PttAvmWholeResend.UnsafeNotice([Model], goes: true), (Guid?)null), (notice.Message, notice.UserId));
        Assert.Contains("tüm varyant listesiyle", notice.Message, StringComparison.Ordinal);
        var issue = await db.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == seeded.TenantId && x.Code == PttAvmPartialVariantPolicy.UnsafeCode);
        Assert.Equal(IssueStatus.Open, issue.Status);
        return whole;
    }

    // Review of 2 Dec 2026: the read after the send fails (PTT AVM answers 503): the job waits and reads again later, nothing
    // is written a second time; the later read holds.
    [PostgreSqlFact]
    public async Task AReadAfterTheSendThatFails_IsReadAgainLaterWithoutASecondWrite()
    {
        var seeded = await SeedAsync("read-again");
        var port = new PttPort(Shop(Before), Down, Shop(After));

        var jobId = await QueueAsync(seeded);
        var submit = await RunAsync(seeded, port, jobId);
        var wait = await RunAsync(seeded, port, jobId);

        Assert.Equal(JobCompletionKind.Retry, submit.Kind);
        Assert.Equal((JobCompletionKind.Retry, PttAvmPartialVariantPolicy.VerifyPendingCode, true), (wait.Kind, wait.ErrorCode, wait.RefundAttempt));
        Assert.Equal(TimeSpan.FromMinutes(2), wait.RetryAfter);
        await using (var db = fixture.CreateContext())
        {
            // Nothing recorded yet: no log settled, the offer's stock mark where it was, the lease still held.
            Assert.Equal(PriceStockSendResults.Submitted, (await db.PriceStockSendLogs.AsNoTracking().SingleAsync(x => x.TenantId == seeded.TenantId)).Result);
            Assert.Equal(1L, (await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.TenantId == seeded.TenantId && x.VariantId == seeded.Small)).LastStockProjectionVersion);
            Assert.Equal(jobId, PttAvmPartialVariantState.Parse((await StateAsync(db, seeded)).OpaqueCursor).CheckJobId);
        }
        var poll = await RunAsync(seeded, port, jobId);

        Assert.True(poll.Succeeded, poll.ErrorSummary);
        Assert.Null(poll.ErrorCode);
        Assert.Single(port.Pushes);
        await using var check = fixture.CreateContext();
        Assert.Equal(1, await check.IntegrationJobs.CountAsync(x => x.TenantId == seeded.TenantId));
        Assert.Equal(1, PttAvmPartialVariantState.Parse((await StateAsync(check, seeded)).OpaqueCursor).Verified);
    }

    // A read after the send that never comes: the result is unknown, counted as unproven (the trial starts over), and the
    // product goes whole at once with the panel's values (delta review of 2 Dec 2026: never left without evidence); the owner
    // sees one bell notice.
    [PostgreSqlFact]
    public async Task AReadAfterTheSendThatNeverComes_SendsTheProductWholeAndSaysSoOnce()
    {
        var seeded = await SeedAsync("read-never", WithState(new(Verified: 2, Streak: 2)));
        var port = new PttPort(Shop(Before), Down);

        var (waits, poll) = await SendUntilSettledAsync(seeded, port);

        Assert.Equal(PttAvmPartialVariantPolicy.VerifyReadsMax, waits.Count);
        Assert.Equal([2d, 4d, 8d, 16d], waits.Select(x => x.RetryAfter!.Value.TotalMinutes));
        Assert.True(poll.Succeeded, poll.ErrorSummary);
        Assert.Equal(PttAvmPartialVariantPolicy.UnverifiedCode, poll.ErrorCode);
        Assert.Contains("Sonuç bilinmiyor", poll.ErrorSummary, StringComparison.Ordinal);
        Assert.Single(port.Pushes);
        await using var db = fixture.CreateContext();
        AssertWholeItem(Assert.Single(PttAvmPriceInventoryRules.Items((await FallbackAsync(db, seeded)).PayloadJson)!));
        var counters = PttAvmPartialVariantState.Parse((await StateAsync(db, seeded)).OpaqueCursor);
        Assert.Equal((2, 0, 1, (Guid?)null), (counters.Verified, counters.Streak, counters.Unproven, counters.CheckJobId));
        Assert.Null((await StateAsync(db, seeded)).LastErrorAt);
        var notice = await db.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == seeded.TenantId);
        Assert.Equal(PttAvmWholeResend.UnknownNotice([Model], goes: true), notice.Message);
    }

    // Delta review of 2 Dec 2026: another job sent a variant of the family between the two reads, or the family's stock moved
    // in the panel: a stock that misses the family total (here even the zeroing signature) proves nothing; the product goes
    // whole, the connection is not marked unsafe and nothing counts against it.
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFamilyThatMovedBetweenTheReads_GoesWholeWithoutTheUnsafeMark(bool otherSend)
    {
        var seeded = await SeedAsync(otherSend ? "moved-send" : "moved-ledger");
        var port = new PttPort(Shop(Before), Shop(After with { Quantity = 4m }));
        var jobId = await QueueAsync(seeded);
        await RunAsync(seeded, port, jobId);
        await using (var db = fixture.CreateContext())
        {
            if (otherSend)
                db.PriceStockSendLogs.Add(new PriceStockSendLog { Id = Guid.CreateVersion7(), TenantId = seeded.TenantId, ConnectionId = seeded.ConnectionId, PlatformCode = "PTTAVM", JobId = Guid.CreateVersion7(), VariantId = seeded.Medium, OfferId = Guid.CreateVersion7(), Barcode = $"{Model}/2", NewQuantity = 5m, NewSalePrice = 120m, Currency = "TRY", Trigger = PriceStockSendTriggers.PanelSend, Result = PriceStockSendResults.Applied, CreatedAt = DateTimeOffset.UtcNow });
            else
            {
                var item = await db.InventoryItems.SingleAsync(x => x.TenantId == seeded.TenantId && x.VariantId == seeded.Medium);
                db.StockLedgerEntries.Add(new StockLedgerEntry { Id = Guid.CreateVersion7(), TenantId = seeded.TenantId, InventoryItemId = item.Id, MovementType = "ORDER", QuantityDelta = -1m, SourceType = "ORDER", SourceId = "o-1", SourceEventId = $"e-{Guid.NewGuid():N}", IdempotencyKey = $"k-{Guid.NewGuid():N}", OccurredAt = DateTimeOffset.UtcNow, RecordedAt = DateTimeOffset.UtcNow, CorrelationId = "ptt-partial" });
            }
            await db.SaveChangesAsync();
        }

        var poll = await RunAsync(seeded, port, jobId);

        Assert.True(poll.Succeeded, poll.ErrorSummary);
        Assert.Equal(PttAvmPartialVariantPolicy.UnverifiedCode, poll.ErrorCode);
        await using var check = fixture.CreateContext();
        Assert.Null((await StateAsync(check, seeded)).LastErrorAt);
        var counters = PttAvmPartialVariantState.Parse((await StateAsync(check, seeded)).OpaqueCursor);
        Assert.Equal((0, 0, (Guid?)null), (counters.Unproven, counters.Streak, counters.CheckJobId));
        AssertWholeItem(Assert.Single(PttAvmPriceInventoryRules.Items((await FallbackAsync(check, seeded)).PayloadJson)!));
        Assert.False(await check.PanelNotifications.AnyAsync(x => x.TenantId == seeded.TenantId));
    }

    // Delta review of 2 Dec 2026: a job sent again (an unclear first answer) keeps its checks only while it still holds the
    // lease; another job holds it now, so the request goes whole.
    [PostgreSqlFact]
    public async Task ARetriedJobThatLostTheLease_GoesWhole()
    {
        var seeded = await SeedAsync("lost-lease");
        var port = new PttPort(Shop(Before), Shop(After));
        var jobId = await QueueAsync(seeded);
        await RunAsync(seeded, port, jobId);
        var other = await QueueAsync(seeded);
        await using (var db = fixture.CreateContext())
        {
            var job = await db.IntegrationJobs.SingleAsync(x => x.Id == jobId);
            var payload = JsonSerializer.Deserialize<PriceInventoryJobPayload>(job.PayloadJson, Web)!;
            Assert.NotNull(payload.PttAvmChecks);
            job.PayloadJson = JsonSerializer.Serialize(payload with { Phase = "SUBMIT", ExternalOperationId = null, SubmittedAt = null });
            await db.SaveChangesAsync();
            await PttAvmPartialStateStore.UpdateAsync(db, seeded.TenantId, seeded.ConnectionId, state => state with { CheckJobId = other, CheckUntil = DateTimeOffset.UtcNow.AddHours(1) }, CancellationToken.None);
        }

        var again = await RunAsync(seeded, port, jobId);

        Assert.Equal(JobCompletionKind.Retry, again.Kind);
        Assert.Equal(2, port.Pushes.Count);
        AssertWholeItem(Assert.Single(PttAvmPriceInventoryRules.Items(port.Pushes[1])!));
    }

    // Sends the queued job and polls it until it is settled; the waits for a read after the send come back apart.
    private async Task<(List<JobExecutionResult> Waits, JobExecutionResult Poll)> SendUntilSettledAsync(Seeded seeded, PttPort port)
    {
        var jobId = await QueueAsync(seeded);
        await RunAsync(seeded, port, jobId);
        var waits = new List<JobExecutionResult>();
        JobExecutionResult poll;
        while ((poll = await RunAsync(seeded, port, jobId)).ErrorCode == PttAvmPartialVariantPolicy.VerifyPendingCode) waits.Add(poll);
        return (waits, poll);
    }

    // Review of 2 Dec 2026: the read before the send fails: the product goes whole, never partially and unchecked.
    [PostgreSqlFact]
    public async Task AReadBeforeTheSendThatFails_SendsTheProductWhole()
    {
        var seeded = await SeedAsync("before-down");
        var port = new PttPort(Down);

        var (_, poll) = await SendAsync(seeded, port);

        Assert.True(poll.Succeeded, poll.ErrorSummary);
        Assert.Equal(1, port.Reads);
        AssertWholeItem(Assert.Single(PttAvmPriceInventoryRules.Items(Assert.Single(port.Pushes))!));
        await using var db = fixture.CreateContext();
        Assert.Equal(3, await db.PriceStockSendLogs.CountAsync(x => x.TenantId == seeded.TenantId));
        Assert.Null(PttAvmPartialVariantState.Parse((await StateAsync(db, seeded)).OpaqueCursor).CheckJobId);
    }

    // A read before the send that lacks the product price proves nothing to compare against: the product goes whole.
    [PostgreSqlFact]
    public async Task AReadBeforeTheSendWithoutThePrice_SendsTheProductWhole()
    {
        var seeded = await SeedAsync("before-no-price");
        var port = new PttPort(Shop(Before with { Price = 0m }));

        await SendAsync(seeded, port);

        AssertWholeItem(Assert.Single(PttAvmPriceInventoryRules.Items(Assert.Single(port.Pushes))!));
    }

    // 3 Dec 2026: variant records answered without their price difference send the product whole, as before, and the reason
    // is kept on the job (payload and note) and on the connection's state row; the counters stay as they were.
    [PostgreSqlFact]
    public async Task AReadBeforeTheSendWithoutPriceDifferences_GoesWholeAndSaysWhy()
    {
        var seeded = await SeedAsync("before-no-difference");
        var port = new PttPort(Shop(Before with { NoDifferences = true }));

        var (_, poll) = await SendAsync(seeded, port);

        Assert.True(poll.Succeeded, poll.ErrorSummary);
        Assert.Equal(PttAvmReadFallbackReasons.NoteCode, poll.ErrorCode);
        Assert.Contains($"{Model} {PttAvmReadFallbackReasons.PriceDifferenceMissing}, kayıt 3/3, boş fiyat farkı 3, KDVli present, Miktar present", poll.ErrorSummary, StringComparison.Ordinal);
        AssertWholeItem(Assert.Single(PttAvmPriceInventoryRules.Items(Assert.Single(port.Pushes))!));
        await using var db = fixture.CreateContext();
        var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seeded.TenantId && x.JobType == MarketplaceJobTypes.PriceInventorySync);
        var payload = JsonSerializer.Deserialize<PriceInventoryJobPayload>(job.PayloadJson, Web)!;
        Assert.Null(payload.PttAvmPartial);
        Assert.Null(payload.PttAvmChecks);
        Assert.Equal(new PttAvmReadFallback(Model, PttAvmReadFallbackReasons.PriceDifferenceMissing, null, 3, 3, 3, PttAvmReadValueStates.Present, PttAvmReadValueStates.Present, 3, false,
            "Aktif:set,Barkod:set,KDVOran:set,KDVli:set,Miktar:set,RowCount:set,UrunAdi:set,UrunId:set,VariantListesi:nil",
            "Limit:zero,PriceDifference:nil,Quantity:zero,VariantId:set,VariantName:set", 3), Assert.Single(payload.PttAvmReadFallbacks!));
        var row = await StateAsync(db, seeded);
        var state = PttAvmPartialVariantState.Parse(row.OpaqueCursor);
        Assert.Equal(PttAvmReadFallbackReasons.PriceDifferenceMissing, state.LastFallback?.Reason);
        Assert.Equal(Model, state.LastFallback?.Product);
        Assert.Equal(new PttAvmPartialVariantState(LastFallback: state.LastFallback), state);
        Assert.Null(row.LastErrorAt);
    }

    // PTT AVM's stock also changes outside the panel: the product stock moved exactly as the sent variant did (5 → 4).
    [PostgreSqlFact]
    public async Task AStockChangedOutsideThePanel_IsVerifiedByTheChangeSent()
    {
        var seeded = await SeedAsync("difference");
        var port = new PttPort(Shop(Before with { Quantity = 30m }), Shop(After with { Quantity = 29m }));

        var (_, poll) = await SendAsync(seeded, port);

        Assert.True(poll.Succeeded, poll.ErrorSummary);
        Assert.Null(poll.ErrorCode);
        await using var db = fixture.CreateContext();
        Assert.Equal(1, PttAvmPartialVariantState.Parse((await StateAsync(db, seeded)).OpaqueCursor).Verified);
    }

    // The product list does not hold the model: no partial request goes for it, the family goes whole at once and from then on.
    [PostgreSqlFact]
    public async Task AProductTheListDoesNotHold_NeverGetsAPartialRequest()
    {
        var seeded = await SeedAsync("not-listed");
        var port = new PttPort(Shop());

        var (_, poll) = await SendAsync(seeded, port);

        Assert.True(poll.Succeeded, poll.ErrorSummary);
        Assert.Equal(1, port.Reads);
        AssertWholeItem(Assert.Single(PttAvmPriceInventoryRules.Items(Assert.Single(port.Pushes))!));
        await using var db = fixture.CreateContext();
        Assert.Contains(Model, PttAvmPartialVariantState.Parse((await StateAsync(db, seeded)).OpaqueCursor).ExcludedProducts!);
        Assert.Equal(3, await db.PriceStockSendLogs.CountAsync(x => x.TenantId == seeded.TenantId));
        await SellMediumAsync(seeded);
        var next = await BuildAsync(seeded);
        Assert.Null(next.PttAvmPartial);
        Assert.Equal((120m, 3), (Assert.Single(PttAvmPriceInventoryRules.Items(next.PayloadJson)!).PriceWithVat!.Value, next.Lines.Count));
    }

    // Review of 2 Dec 2026: during the trial a request carries one product partially, every other product whole with prices.
    [PostgreSqlFact]
    public async Task DuringTheTrial_ARequestCarriesOneProductPartiallyAndTheRestWhole()
    {
        var seeded = await SeedAsync("trial-one", secondModel: true);
        var port = new PttPort(Shop(Before, Before with { Code = Model2 }), Shop(After, After with { Code = Model2 }));

        var (_, poll) = await SendAsync(seeded, port, wholeConnection: true);

        Assert.True(poll.Succeeded, poll.ErrorSummary);
        var items = PttAvmPriceInventoryRules.Items(Assert.Single(port.Pushes))!;
        Assert.Equal(2, items.Count);
        // One product partial (no price), the other whole with its prices; only the partial one was read, before and after.
        var partialItem = Assert.Single(items, x => x.PriceWithVat is null);
        AssertWholeItem(Assert.Single(items, x => x.PriceWithVat is not null));
        Assert.Equal([partialItem.Barcode, partialItem.Barcode], port.StockListBarcodes);
        await using var db = fixture.CreateContext();
        Assert.Equal(1, PttAvmPartialVariantState.Parse((await StateAsync(db, seeded)).OpaqueCursor).Streak);
    }

    // After the trial a request carries up to three products partially, and every one of them is checked, not only the first.
    [PostgreSqlFact]
    public async Task AfterTheTrial_EveryPartialProductOfARequestIsChecked()
    {
        var seeded = await SeedAsync("after-trial", WithState(new(Verified: 3, Streak: 3)), secondModel: true);
        // The second model's records are gone after the send: the check of the first product alone would miss it.
        var port = new PttPort(Shop(Before, Before with { Code = Model2 }), Shop(After, After with { Code = Model2, Records = [1] }));

        var (_, poll) = await SendAsync(seeded, port, wholeConnection: true);

        var items = PttAvmPriceInventoryRules.Items(Assert.Single(port.Pushes))!;
        Assert.Equal(2, items.Count);
        Assert.All(items, item => Assert.Null(item.PriceWithVat));
        Assert.Equal([Model, Model, Model2, Model2], port.StockListBarcodes.Order(StringComparer.Ordinal));
        Assert.Equal(PttAvmPartialVariantPolicy.UnsafeCode, poll.ErrorCode);
        Assert.Contains(Model2, poll.ErrorSummary, StringComparison.Ordinal);
        await using var db = fixture.CreateContext();
        // Both products the request carried partially go whole again.
        var whole = await FallbackAsync(db, seeded);
        Assert.Equal(2, PttAvmPriceInventoryRules.Items(whole.PayloadJson)!.Count);
    }

    // Review of 2 Dec 2026: two jobs at once; the second cannot take the connection's check lease and goes whole.
    [PostgreSqlFact]
    public async Task TwoJobsAtOnce_OnlyOneSendsPartially()
    {
        var seeded = await SeedAsync("two-jobs");
        var port = new PttPort(Shop(Before), Shop(After));
        var first = await QueueAsync(seeded);
        var second = await QueueAsync(seeded);

        var firstSubmit = await RunAsync(seeded, port, first);
        var secondSubmit = await RunAsync(seeded, port, second);

        Assert.Equal((JobCompletionKind.Retry, JobCompletionKind.Retry), (firstSubmit.Kind, secondSubmit.Kind));
        Assert.Equal(2, port.Pushes.Count);
        Assert.Null(Assert.Single(PttAvmPriceInventoryRules.Items(port.Pushes[0])!).PriceWithVat);
        AssertWholeItem(Assert.Single(PttAvmPriceInventoryRules.Items(port.Pushes[1])!));
        Assert.Equal(1, port.Reads);
        await using var db = fixture.CreateContext();
        var secondPayload = JsonSerializer.Deserialize<PriceInventoryJobPayload>((await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == second)).PayloadJson, Web)!;
        Assert.Null(secondPayload.PttAvmChecks);
        Assert.Equal(first, PttAvmPartialVariantState.Parse((await StateAsync(db, seeded)).OpaqueCursor).CheckJobId);
    }

    // A lease left by a job that ended without settling does not hold the next one back.
    [PostgreSqlFact]
    public async Task ALeaseOfAJobThatEnded_IsTakenOver()
    {
        var ended = Guid.CreateVersion7();
        var seeded = await SeedAsync("lease-ended", WithState(new(CheckJobId: ended, CheckUntil: DateTimeOffset.UtcNow.AddHours(4))));
        var port = new PttPort(Shop(Before), Shop(After));

        var (_, poll) = await SendAsync(seeded, port);

        Assert.True(poll.Succeeded, poll.ErrorSummary);
        Assert.Null(Assert.Single(PttAvmPriceInventoryRules.Items(Assert.Single(port.Pushes))!).PriceWithVat);
    }

    // Review of 2 Dec 2026: the catch-up scan is a resend of what did not go: on PTT AVM always whole, never read.
    [PostgreSqlFact]
    public async Task TheCatchUpScan_NeverSendsPartially()
    {
        var seeded = await SeedAsync("catch-up");
        var port = new PttPort(Shop(Before), Shop(After));

        var scan = await ProcessAsync(seeded, port, MarketplaceJobTypes.StockReconciliation, "{}", null);

        Assert.True(scan.Succeeded, scan.ErrorSummary);
        Guid jobId;
        await using (var db = fixture.CreateContext())
        {
            var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seeded.TenantId && x.JobType == MarketplaceJobTypes.PriceInventorySync);
            var payload = JsonSerializer.Deserialize<PriceInventoryJobPayload>(job.PayloadJson, Web)!;
            Assert.Null(payload.PttAvmPartial);
            Assert.Equal([], payload.PttAvmPartialAllowed!);
            Assert.Equal(PriceStockSendTriggers.Reconcile, payload.Trigger);
            jobId = job.Id;
            job.Status = JobStatus.Leased;
            db.Update(job);
            await db.SaveChangesAsync();
        }
        var submit = await RunAsync(seeded, port, jobId);
        Assert.Equal(JobCompletionKind.Retry, submit.Kind);
        AssertWholeItem(Assert.Single(PttAvmPriceInventoryRules.Items(Assert.Single(port.Pushes))!));
        Assert.Equal(0, port.Reads);
    }

    // Review of 2 Dec 2026: a partial job queued before the connection was found unsafe goes whole when it is sent, instead of
    // ending as superseded and leaving the stock to the catch-up scan.
    [PostgreSqlFact]
    public async Task AQueuedPartialJobThatMeetsTheUnsafeMark_GoesWholeInsteadOfBeingDropped()
    {
        var seeded = await SeedAsync("queued-unsafe");
        var port = new PttPort(Shop(Before), Shop(After));
        var jobId = await QueueAsync(seeded);
        await using (var db = fixture.CreateContext())
        {
            // An earlier attempt of the job had taken the check lease (delta review: the fallback gives it back).
            db.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = seeded.TenantId, ConnectionId = seeded.ConnectionId, ResourceType = PttAvmPartialVariantPolicy.StateResource, LastErrorAt = DateTimeOffset.UtcNow, LastError = "test", OpaqueCursor = new PttAvmPartialVariantState(CheckJobId: jobId, CheckUntil: DateTimeOffset.UtcNow.AddHours(4)).ToJson(), Version = 1 });
            await db.SaveChangesAsync();
        }

        var submit = await RunAsync(seeded, port, jobId);
        await using (var db = fixture.CreateContext())
            Assert.Null(PttAvmPartialVariantState.Parse((await StateAsync(db, seeded)).OpaqueCursor).CheckJobId);
        var poll = await RunAsync(seeded, port, jobId);

        Assert.Equal(JobCompletionKind.Retry, submit.Kind);
        Assert.Equal("PRICE_INVENTORY_BATCH_PENDING", submit.ErrorCode);
        Assert.True(poll.Succeeded, poll.ErrorSummary);
        Assert.Null(poll.ErrorCode);
        AssertWholeItem(Assert.Single(PttAvmPriceInventoryRules.Items(Assert.Single(port.Pushes))!));
        Assert.Equal(0, port.Reads);
        await using var check = fixture.CreateContext();
        Assert.Equal(3, await check.PriceStockSendLogs.CountAsync(x => x.TenantId == seeded.TenantId && x.Result == PriceStockSendResults.Applied));
        Assert.False(await check.OperationalIssues.AnyAsync(x => x.TenantId == seeded.TenantId));
    }

    // Review of 2 Dec 2026: the unsafe finding does not replace the job's own review of a line PTT AVM did not answer; both stay.
    [PostgreSqlFact]
    public async Task AnUnsafeFindingBesideAnUnconfirmedLine_KeepsBoth()
    {
        var seeded = await SeedAsync("both-reviews", WithState(new(ExcludedProducts: [Model2])), secondModel: true);
        // The second model is off the partial path, so the partial product is the first one whatever order the products come in.
        // PTT AVM's tracking answer names the partial model only; the second model's line stays unconfirmed.
        var port = new PttPort(Shop(Before), Shop(After with { Quantity = 4m })) { Answered = [Model] };

        var (_, poll) = await SendAsync(seeded, port, wholeConnection: true);

        Assert.Equal((JobCompletionKind.ManualReview, "PRICE_INVENTORY_LINES_UNCONFIRMED"), (poll.Kind, poll.ErrorCode));
        Assert.Contains("kalıcı olarak kapatıldı", poll.ErrorSummary, StringComparison.Ordinal);
        await using var db = fixture.CreateContext();
        Assert.NotNull((await StateAsync(db, seeded)).LastErrorAt);
        Assert.True(await db.OperationalIssues.AnyAsync(x => x.TenantId == seeded.TenantId && x.Code == PttAvmPartialVariantPolicy.UnsafeCode && x.Status == IssueStatus.Open));
        Assert.True(await db.OperationalIssues.AnyAsync(x => x.TenantId == seeded.TenantId && x.Code == "PTTAVM_TRACKING_LINE_MISSING" && x.Status == IssueStatus.Open));
        Assert.Equal(1, await db.PanelNotifications.CountAsync(x => x.TenantId == seeded.TenantId));
    }

    private static Action<AppDbContext, Seeded> WithState(PttAvmPartialVariantState state) => (db, s) =>
        db.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = s.TenantId, ConnectionId = s.ConnectionId, ResourceType = PttAvmPartialVariantPolicy.StateResource, OpaqueCursor = state.ToJson(), Version = 1 });

    private async Task SellMediumAsync(Seeded seeded)
    {
        await using var db = fixture.CreateContext();
        var medium = await db.InventoryItems.SingleAsync(x => x.TenantId == seeded.TenantId && x.VariantId == seeded.Medium);
        medium.Available = 4m; medium.OnHand = 4m; medium.ProjectionVersion = 2; medium.Version++;
        await db.SaveChangesAsync();
    }

    // An unexplained change: PTT AVM held 9 before (not the panel's total) and 7 after (two less where one was sent).
    private static readonly ShopProduct Unexplained = new(Model, 9m);
    private static readonly ShopProduct UnexplainedAfter = new(Model, 7m);

    // Review of 2 Dec 2026: the third unproven check in a row pauses partial sends (one notice, the job's code); the next
    // order goes as one whole request, without reads.
    [PostgreSqlFact]
    public async Task ThreeUnprovenChecks_PausePartialSendsAndTheNextOrderGoesWholeOnce()
    {
        var seeded = await SeedAsync("pause", WithState(new(Unproven: 2)));

        // A result left unknown counts as unproven (an unexplained stock difference no longer does).
        var (_, poll) = await SendUntilSettledAsync(seeded, new PttPort(Shop(Before), Down));

        // Nothing for the owner to decide: a success with its code, and one pause notice (beside the unknown result's).
        Assert.True(poll.Succeeded, poll.ErrorSummary);
        Assert.Equal(PttAvmPartialVariantPolicy.PausedCode, poll.ErrorCode);
        await using (var db = fixture.CreateContext())
        {
            var notice = await db.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == seeded.TenantId && x.Message == PriceStockService.PausedNoticeMessage);
            Assert.Null(notice.UserId);
            var state = await StateAsync(db, seeded);
            Assert.Null(state.LastErrorAt);
            var counters = PttAvmPartialVariantState.Parse(state.OpaqueCursor);
            Assert.NotNull(counters.PausedAt);
            Assert.True(counters.Unproven >= 3);
            await FallbackAsync(db, seeded);
        }
        await SellMediumAsync(seeded);
        var next = new PttPort(Down);
        var (_, nextPoll) = await SendAsync(seeded, next);
        Assert.True(nextPoll.Succeeded, nextPoll.ErrorSummary);
        Assert.Null(nextPoll.ErrorCode);
        Assert.Equal(0, next.Reads);
        var whole = Assert.Single(PttAvmPriceInventoryRules.Items(Assert.Single(next.Pushes))!);
        Assert.Equal((120m, 3), (whole.PriceWithVat!.Value, whole.Variants!.Count));
        await using var check = fixture.CreateContext();
        Assert.Equal(3, await check.IntegrationJobs.CountAsync(x => x.TenantId == seeded.TenantId));
        Assert.Equal(1, await check.PanelNotifications.CountAsync(x => x.TenantId == seeded.TenantId && x.Message == PriceStockService.PausedNoticeMessage));
    }

    // A week into the pause one try goes again: a check that holds ends the pause.
    [PostgreSqlFact]
    public async Task AWeekIntoThePause_OneTryGoesAndAHoldingCheckEndsThePause()
    {
        var seeded = await SeedAsync("trial", WithState(new(Unproven: 3, PausedAt: DateTimeOffset.UtcNow.AddDays(-8))));
        var draft = await BuildAsync(seeded);
        Assert.NotNull(draft.PttAvmPartial);

        var (_, poll) = await SendAsync(seeded, new PttPort(Shop(Before), Shop(After)));

        Assert.True(poll.Succeeded, poll.ErrorSummary);
        Assert.Null(poll.ErrorCode);
        await using var db = fixture.CreateContext();
        var counters = PttAvmPartialVariantState.Parse((await StateAsync(db, seeded)).OpaqueCursor);
        Assert.Equal((0, (DateTimeOffset?)null, 1), (counters.Unproven, counters.PausedAt, counters.Verified));
    }

    [PostgreSqlFact]
    public async Task AWeekIntoThePause_AnUnprovenTryPausesAgainWithoutANewNotice()
    {
        var seeded = await SeedAsync("trial-again", WithState(new(Unproven: 3, PausedAt: DateTimeOffset.UtcNow.AddDays(-8))));

        var (_, poll) = await SendUntilSettledAsync(seeded, new PttPort(Shop(Before), Down));

        Assert.True(poll.Succeeded, poll.ErrorSummary);
        Assert.Equal(PttAvmPartialVariantPolicy.PausedCode, poll.ErrorCode);
        await using var db = fixture.CreateContext();
        var counters = PttAvmPartialVariantState.Parse((await StateAsync(db, seeded)).OpaqueCursor);
        Assert.True(counters.PausedAt > DateTimeOffset.UtcNow.AddMinutes(-5));
        Assert.True(counters.Unproven >= 3);
        Assert.False(PttAvmPartialVariantPolicy.PartialAllowed(counters, DateTimeOffset.UtcNow));
        Assert.False(await db.PanelNotifications.AnyAsync(x => x.TenantId == seeded.TenantId && x.Message == PriceStockService.PausedNoticeMessage));
    }

    // Delta review of 2 Dec 2026: an unexplained stock difference PTT AVM answered sends the family whole and starts the
    // trial over, but does not count towards a pause.
    [PostgreSqlFact]
    public async Task AnUnexplainedDifference_GoesWholeWithoutCountingTowardsAPause()
    {
        var seeded = await SeedAsync("unexplained", WithState(new(Unproven: 2, Verified: 2, Streak: 2)));

        var (_, poll) = await SendAsync(seeded, new PttPort(Shop(Unexplained), Shop(UnexplainedAfter)));

        Assert.Equal(PttAvmPartialVariantPolicy.UnverifiedCode, poll.ErrorCode);
        await using var db = fixture.CreateContext();
        var counters = PttAvmPartialVariantState.Parse((await StateAsync(db, seeded)).OpaqueCursor);
        Assert.Equal((2, 0, (DateTimeOffset?)null), (counters.Unproven, counters.Streak, counters.PausedAt));
        await FallbackAsync(db, seeded);
    }

    // Review of 3 Dec 2026: an inconclusive result never repeats without end. The third in a row (no check holding between
    // them) pauses partial sends for a day with one bell notice; meanwhile every family goes whole.
    [PostgreSqlFact]
    public async Task ThreeInconclusiveResultsInARow_PausePartialSendsForADay()
    {
        var seeded = await SeedAsync("inconclusive-pause", WithState(new(Verified: 2, Streak: 2, Inconclusive: 2)));

        var (_, poll) = await SendAsync(seeded, new PttPort(Shop(Unexplained), Shop(UnexplainedAfter)));

        Assert.True(poll.Succeeded, poll.ErrorSummary);
        Assert.Contains("24 saat", poll.ErrorSummary, StringComparison.Ordinal);
        await using var db = fixture.CreateContext();
        var row = await StateAsync(db, seeded);
        Assert.Null(row.LastErrorAt);
        var counters = PttAvmPartialVariantState.Parse(row.OpaqueCursor);
        Assert.Equal((0, (DateTimeOffset?)null), (counters.Inconclusive, counters.PausedAt));
        Assert.InRange(counters.PausedUntil!.Value, DateTimeOffset.UtcNow.AddHours(23), DateTimeOffset.UtcNow.AddHours(25));
        Assert.Equal(1, await db.PanelNotifications.CountAsync(x => x.TenantId == seeded.TenantId && x.Message == PriceStockService.InconclusivePausedNoticeMessage));
        // The family went whole again, and while paused no stock change goes partially.
        await FallbackAsync(db, seeded);
        Assert.False(PttAvmPartialVariantPolicy.PartialAllowed(counters, DateTimeOffset.UtcNow));
    }

    // Review of 3 Dec 2026: a family whose variants are priced apart goes whole with its prices (a priceless request could
    // reset a combination's price difference, which the value records cannot show), and the reason is kept on the job.
    [PostgreSqlFact]
    public async Task AFamilyWithDifferentPrices_GoesWholeAndSaysWhy()
    {
        var seeded = await SeedAsync("mixed-prices", (db, s) =>
        {
            var offer = db.ChannelOffers.Local.Single(x => x.VariantId == s.Medium);
            offer.ListPrice = 130m; offer.SalePrice = 130m;
            offer.LastPriceHash = PriceInventoryComposer.PttAvmPriceHash(offer);
            offer.LastSentSalePrice = 130m; offer.LastSentListPrice = 130m;
        });

        var draft = await BuildAsync(seeded, variantId: seeded.Small);
        AssertWhole(draft, 120m, mediumDifference: 10m);
        Assert.Null(draft.PttAvmPartial);
        Assert.Equal([Model], draft.PttAvmMixedPrices);

        var port = new PttPort(Shop(Before));
        var (_, poll) = await SendAsync(seeded, port);
        Assert.Equal(PttAvmReadFallbackReasons.NoteCode, poll.ErrorCode);
        Assert.Contains($"{Model} {PttAvmReadFallbackReasons.MixedPrices}", poll.ErrorSummary, StringComparison.Ordinal);
        Assert.Equal(0, port.Reads);
        await using var db = fixture.CreateContext();
        var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == seeded.TenantId && x.JobType == MarketplaceJobTypes.PriceInventorySync);
        var payload = JsonSerializer.Deserialize<PriceInventoryJobPayload>(job.PayloadJson, Web)!;
        Assert.Equal(PttAvmReadFallbackReasons.MixedPrices, Assert.Single(payload.PttAvmReadFallbacks!).Reason);
    }

    // Review of 2 Dec 2026: jobs of the connection writing the state at the same moment lose none of each other's changes,
    // and the unsafe mark set among them stays.
    [PostgreSqlFact]
    public async Task ConcurrentStateWrites_LoseNoExclusionAndNeverTheUnsafeMark()
    {
        var seeded = await SeedAsync("concurrent-state");
        var codes = Enumerable.Range(0, 16).Select(index => $"P{index:00}").ToList();

        await Task.WhenAll(codes.Select(async (code, index) =>
        {
            await using var db = fixture.CreateContext();
            if (index == 7) await PttAvmPartialStateStore.MarkUnsafeAsync(db, seeded.TenantId, seeded.ConnectionId, "unsafe", DateTimeOffset.UtcNow, CancellationToken.None);
            await PttAvmPartialStateStore.UpdateAsync(db, seeded.TenantId, seeded.ConnectionId, state => PttAvmPartialVariantPolicy.Exclude(state, code), CancellationToken.None);
        }));

        await using var check = fixture.CreateContext();
        var (unsafeMarked, state) = await PttAvmPartialStateStore.ReadAsync(check, seeded.TenantId, seeded.ConnectionId, CancellationToken.None);
        Assert.True(unsafeMarked);
        Assert.Equal(codes, state.ExcludedProducts!.Order(StringComparer.Ordinal));
    }

    private async Task<Guid> QueueAsync(Seeded seeded, bool wholeConnection = false)
    {
        Guid? scope = wholeConnection ? null : seeded.Small;
        var draft = await BuildAsync(seeded, variantId: scope);
        var jobId = Guid.CreateVersion7();
        var payload = JsonSerializer.Serialize(new PriceInventoryJobPayload(jobId, seeded.ConnectionId, "SUBMIT", draft.PayloadHash, draft.PayloadJson, draft.Lines, null, null, scope, Automatic: true, Trigger: PriceStockSendTriggers.Order, PttAvmPartial: draft.PttAvmPartial));
        await using var db = fixture.CreateContext();
        db.IntegrationJobs.Add(new IntegrationJob { Id = jobId, TenantId = seeded.TenantId, ConnectionId = seeded.ConnectionId, JobType = MarketplaceJobTypes.PriceInventorySync, PayloadJson = payload, PayloadVersion = 1, PayloadHash = "h", JobDedupKey = $"ptt-partial:{jobId:N}", EffectIdempotencyKey = $"price-inventory:{jobId:N}", Status = JobStatus.Leased, AvailableAt = DateTimeOffset.UtcNow, CorrelationId = "ptt-partial", CreatedAt = DateTimeOffset.UtcNow, Version = 1 }.Stamped());
        await db.SaveChangesAsync();
        return jobId;
    }

    // The automatic job a stock change queues (scoped to the sold variant's product, or the whole connection), run through its
    // submit and its poll.
    private async Task<(JobExecutionResult Submit, JobExecutionResult Poll)> SendAsync(Seeded seeded, PttPort port, bool wholeConnection = false)
    {
        var jobId = await QueueAsync(seeded, wholeConnection);
        var submit = await RunAsync(seeded, port, jobId);
        string pollPayload;
        await using (var db = fixture.CreateContext())
            pollPayload = (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == jobId)).PayloadJson;
        Assert.Contains("\"Phase\":\"POLL\"", pollPayload, StringComparison.Ordinal);
        var poll = await RunAsync(seeded, port, jobId);
        return (submit, poll);
    }

    private async Task<JobExecutionResult> RunAsync(Seeded seeded, PttPort port, Guid jobId)
    {
        string payloadJson;
        await using (var db = fixture.CreateContext())
            payloadJson = (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == jobId)).PayloadJson;
        return await ProcessAsync(seeded, port, MarketplaceJobTypes.PriceInventorySync, payloadJson, jobId);
    }

    private async Task<JobExecutionResult> ProcessAsync(Seeded seeded, PttPort port, string jobType, string payloadJson, Guid? jobId)
    {
        await using var db = fixture.CreateContext();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build();
        var processor = new MarketplaceJobProcessor(db, port.Golden, port.Golden, port.Golden, port, port.Golden, port.Golden, port.Golden, port.Golden, null!, port.Golden, configuration, TimeProvider.System);
        return await processor.ProcessAsync(seeded.TenantId, seeded.ConnectionId, jobType, payloadJson, "ptt-partial", CancellationToken.None, jobId);
    }

    private static Task<SyncCursor> StateAsync(AppDbContext db, Seeded seeded) =>
        db.SyncCursors.AsNoTracking().SingleAsync(x => x.TenantId == seeded.TenantId && x.ConnectionId == seeded.ConnectionId && x.ResourceType == PttAvmPartialVariantPolicy.StateResource);

    private static async Task<PriceInventoryJobPayload> FallbackAsync(AppDbContext db, Seeded seeded)
    {
        var jobs = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == seeded.TenantId && x.JobType == MarketplaceJobTypes.PriceInventorySync).OrderBy(x => x.CreatedAt).ToListAsync();
        Assert.Equal(2, jobs.Count);
        var payload = JsonSerializer.Deserialize<PriceInventoryJobPayload>(jobs[1].PayloadJson, Web)!;
        Assert.Equal(PriceStockSendTriggers.Order, payload.Trigger);
        Assert.Null(payload.PttAvmPartial);
        return payload;
    }

    // What PTT AVM holds for one product: its stock (Miktar), its VAT-inclusive price (KDVli) and its variant records (by
    // VariantId, each with its price difference and stock; live the record stock is 0).
    // Live: the shape PTT AVM answered on 3 Dec 2026 (KDVli 0, the price as KDVsiz with KDVOran; records with a Limit).
    private sealed record ShopProduct(string Code, decimal Quantity, decimal Price = 120m, int[]? Records = null, decimal[]? Differences = null, decimal[]? Stocks = null, bool NoDifferences = false, bool Live = false, decimal Limit = 0m);

    // A shop answering every read with these products; one it does not hold is not in the product list.
    private static Func<string, string, HttpResponseMessage> Shop(params ShopProduct[] products) => (operation, body) => operation switch
    {
        "StokKontrolListesi" => Ok(StockListAnswer(products.FirstOrDefault(product => body.Contains($">{product.Code}<", StringComparison.Ordinal)))),
        "GetProductsWithVariants" => Ok(VariantListAnswer(products)),
        _ => new HttpResponseMessage(HttpStatusCode.NotFound)
    };

    // PTT AVM answering 503 with an empty body.
    private static readonly Func<string, string, HttpResponseMessage> Down = (_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("", Encoding.UTF8, "text/xml") };

    private static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/xml") };

    private static string Number(decimal value) => value.ToString(CultureInfo.InvariantCulture);

    private static string StockListAnswer(ShopProduct? product) => $"""
        <s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body><StokKontrolListesiResponse xmlns="http://tempuri.org/">
        <StokKontrolListesiResult xmlns:a="http://schemas.datacontract.org/2004/07/ePttAVMService" xmlns:i="http://www.w3.org/2001/XMLSchema-instance">{(product is null ? "" : $"""
        <a:StokKontrolDetay><a:Aktif>true</a:Aktif><a:Barkod>{product.Code}</a:Barkod><a:KDVOran>20</a:KDVOran>{(product.Live ? $"<a:KDVli>0</a:KDVli><a:KDVsiz>{Number(decimal.Round(product.Price / 1.2m, 2))}</a:KDVsiz>" : $"<a:KDVli>{Number(product.Price)}</a:KDVli>")}<a:Miktar>{Number(product.Quantity)}</a:Miktar><a:RowCount>1</a:RowCount><a:UrunAdi>Model</a:UrunAdi><a:UrunId>1523</a:UrunId><a:VariantListesi i:nil="true"/></a:StokKontrolDetay>
        """)}</StokKontrolListesiResult></StokKontrolListesiResponse></s:Body></s:Envelope>
        """;

    private static string VariantListAnswer(IEnumerable<ShopProduct> products)
    {
        var xml = new StringBuilder("""<s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body><GetProductsWithVariantsResponse xmlns="http://tempuri.org/"><GetProductsWithVariantsResult xmlns:a="http://schemas.datacontract.org/2004/07/ePttAVMService.New" xmlns:i="http://www.w3.org/2001/XMLSchema-instance"><a:ProductsWithVariants>""");
        foreach (var product in products)
        {
            xml.Append($"<a:ProductWithVariants><a:ProductBarcode>{product.Code}</a:ProductBarcode><a:Variants>");
            foreach (var id in product.Records ?? [1, 2, 3])
                xml.Append($"<a:Variant><a:Limit>{Number(product.Limit)}</a:Limit>{(product.NoDifferences ? "<a:PriceDifference i:nil=\"true\"/>" : $"<a:PriceDifference>{Number(product.Differences?[id - 1] ?? 0m)}</a:PriceDifference>")}<a:Quantity>{Number(product.Stocks?[id - 1] ?? 0m)}</a:Quantity><a:VariantId>{id}</a:VariantId><a:VariantName>Siyah / {Sizes[id - 1]}</a:VariantName></a:Variant>");
            xml.Append("</a:Variants></a:ProductWithVariants>");
        }
        return xml.Append("</a:ProductsWithVariants><a:TotalPage>1</a:TotalPage></GetProductsWithVariantsResult></GetProductsWithVariantsResponse></s:Body></s:Envelope>").ToString();
    }

    // The price/stock push and its tracking answer are faked at the port; the checks go through the real SOAP client against
    // the scripted answers: the n-th read (before, after, a later read) is answered by reads[n] (the last one from then on).
    private sealed class PttPort : IInventoryPricePort, IPttAvmProductStockPort
    {
        private readonly Func<string, string, HttpResponseMessage>[] reads;
        private readonly PttAvmHttpClient client;
        private int phase;

        public PttPort(params Func<string, string, HttpResponseMessage>[] reads)
        {
            this.reads = reads;
            client = new PttAvmHttpClient(new SingleClientFactory(new ScriptHandler(this)), null!, Options.Create(new PttAvmOptions()), TimeProvider.System,
                NullLogger<PttAvmHttpClient>.Instance, new ConfigurationBuilder().Build());
            Golden = new GoldenMarketplace();
            Golden.Answers["products.GetOperation"] = args => AdapterResult<RemoteOperationStatus>.Success(new((string)args[0]!, "COMPLETED",
                (Answered ?? [Model, Model2]).Select(code => new RemoteOperationLine(code, true, "1523", null, false, "Completed")).ToList()));
        }

        public GoldenMarketplace Golden { get; }
        // The products PTT AVM's tracking answer names (null: both models).
        public string[]? Answered { get; init; }
        public int Reads { get; private set; }
        public List<string> Pushes { get; } = [];
        public List<string> Calls { get; } = [];
        public List<string> StockListBarcodes { get; } = [];

        public Task<AdapterResult<RemoteOperationRef>> PushPriceAndInventoryAsync(AdapterContext context, string payloadJson, CancellationToken cancellationToken)
        {
            Pushes.Add(payloadJson);
            return Task.FromResult(AdapterResult<RemoteOperationRef>.Success(new("t:track-1", "PRICE_STOCK_UPDATE", DateTimeOffset.UtcNow)));
        }

        public Task<AdapterResult<IReadOnlyList<PttAvmProductStockResult>>> ReadProductStocksAsync(AdapterContext context, IReadOnlyList<string> productBarcodes, CancellationToken cancellationToken)
        {
            phase = Math.Min(Reads++, reads.Length - 1);
            var account = new PttAvmRequestContext(new PlatformConnection { Id = context.ConnectionId, PlatformCode = "PTTAVM", Environment = "PRODUCTION", Status = "ACTIVE", DisplayName = "PTT AVM", ExternalStoreId = "store-1", ApiVersion = "V1", SettingsJson = "{}" }, "user", "secret");
            return client.ReadProductStocksAsync(account, productBarcodes, cancellationToken);
        }

        private sealed class ScriptHandler(PttPort port) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var operation = request.Headers.GetValues("SOAPAction").Single().Trim('"')[PttAvmHttpClient.SoapActionPrefix.Length..];
                var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
                port.Calls.Add(operation);
                if (operation == "StokKontrolListesi")
                    port.StockListBarcodes.Add(XDocument.Parse(body).Descendants(XName.Get("SearchBarkod", PttAvmHttpClient.ServiceNamespace)).Single().Value);
                return port.reads[port.phase](operation, body);
            }
        }

        private sealed class SingleClientFactory(HttpMessageHandler handler) : IHttpClientFactory
        {
            public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
        }
    }
}
