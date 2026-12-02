using System.Text.Json;
using System.Xml.Linq;
using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner, 2 Dec 2026: a PTT AVM stock change sends the changed variant alone, without prices, and the first sends check
// themselves on PTT AVM (PttAvmPartialVariantPolicy). A price change, a send from the panel and a full reconciliation go
// whole; an unproven check sends the family whole at once, an unsafe one also turns partial sends off for the connection.
[Collection("postgres-integration")]
public sealed class PttAvmPartialVariantPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Model = "PS-MODEL";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed record Seeded(Guid TenantId, Guid ConnectionId, Guid ProductId, Guid Small, Guid Medium, Guid Large);

    // One model of three sizes, every variant last confirmed by PTT AVM at 5 pieces and 120 TL under its own code; the small
    // one has sold one since (4 left, a new stock projection).
    private async Task<Seeded> SeedAsync(string name, Action<AppDbContext, Seeded>? extra = null)
    {
        var now = DateTimeOffset.UtcNow;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"ptt-partial-{name}-{Guid.NewGuid():N}"[..40], DisplayName = name, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "PTTAVM", Environment = "PRODUCTION", DisplayName = "PTT AVM", ExternalStoreId = "store-1", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{\"ExternalWritesEnabled\":true}", Version = 1 };
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "Model", Description = "partial", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        var ids = new List<Guid>();
        await using (var db = fixture.CreateContext())
        {
            db.Tenants.Add(tenant);
            db.PlatformConnections.Add(connection);
            db.Products.Add(product);
            db.MarketplaceProductLinks.Add(new MarketplaceProductLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ProductId = product.Id, ExternalId = "1523", ExternalCode = Model });
            foreach (var policy in new[] { MarketplaceExternalWritePolicies.Stock, MarketplaceExternalWritePolicies.Price })
                db.ConnectionSyncPolicies.Add(new ConnectionSyncPolicy { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, ResourceType = policy, IntervalSeconds = 0, Enabled = true, UserDefined = true, Version = 1 });
            foreach (var size in new[] { "S", "M", "L" })
            {
                var code = $"PS-{size}";
                var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = code, SkuNormalized = code, Barcode = code, BarcodeNormalized = code, ModelCode = Model, OptionSignature = $"Renk=Siyah|Beden={size}", CreatedAt = now, UpdatedAt = now };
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
            var seeded = new Seeded(tenant.Id, connection.Id, product.Id, ids[0], ids[1], ids[2]);
            extra?.Invoke(db, seeded);
            await db.SaveChangesAsync();
            return seeded;
        }
    }

    private async Task<PriceInventoryDraft> BuildAsync(Seeded seeded, bool automatic = true, Guid? productId = null, IReadOnlyCollection<Guid>? resend = null)
    {
        await using var db = fixture.CreateContext();
        var build = await new PriceInventoryComposer(db).BuildAsync(seeded.TenantId, seeded.ConnectionId, CancellationToken.None, productId: productId, automatic: automatic, resendVariantIds: resend, resendRideAlong: resend is not null, resendPrice: resend is not null);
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
        // One line, the sold variant, recorded without a price; the request names the product it checks.
        var line = Assert.Single(draft.Lines);
        Assert.Equal((seeded.Small, "PS-S", Model, 4m, true), (line.VariantId, line.Barcode, line.ExternalVariantId, line.Quantity, line.PriceOmitted));
        var partial = Assert.Single(draft.PttAvmPartial!);
        Assert.Equal((Model, 4, 14, (int?)15), (partial.ProductCode, partial.SentQuantity, partial.FamilyQuantity, partial.PreviousFamilyQuantity));
        Assert.Equal([seeded.Small], partial.SentVariantIds);
    }

    [PostgreSqlFact]
    public async Task APriceChange_APanelSendAndAFullReconciliation_GoWhole()
    {
        var priced = await SeedAsync("price", (db, seeded) =>
        {
            var offer = db.ChannelOffers.Local.Single(x => x.VariantId == seeded.Medium);
            offer.ListPrice = 130m; offer.SalePrice = 130m;
        });
        AssertWhole(await BuildAsync(priced), 120m);

        var panel = await SeedAsync("panel");
        AssertWhole(await BuildAsync(panel, automatic: false, productId: panel.ProductId), 120m);

        var full = await SeedAsync("full");
        AssertWhole(await BuildAsync(full, resend: [full.Small]), 120m);
    }

    [PostgreSqlFact]
    public async Task AConnectionFoundUnsafe_SendsEveryFamilyWhole()
    {
        var seeded = await SeedAsync("unsafe", (db, s) => db.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = s.TenantId, ConnectionId = s.ConnectionId, ResourceType = PttAvmPartialVariantPolicy.StateResource, LastErrorAt = DateTimeOffset.UtcNow, LastError = "test", Version = 1 }));

        AssertWhole(await BuildAsync(seeded), 120m);
    }

    private static void AssertWhole(PriceInventoryDraft draft, decimal productPrice)
    {
        var item = Assert.Single(PttAvmPriceInventoryRules.Items(draft.PayloadJson)!);
        Assert.Equal(productPrice, item.PriceWithVat);
        Assert.Equal(3, item.Variants!.Count);
        Assert.All(item.Variants, variant => Assert.NotNull(variant.Price));
        Assert.Equal(3, draft.Lines.Count);
        Assert.All(draft.Lines, line => Assert.False(line.PriceOmitted));
        Assert.Null(draft.PttAvmPartial);
    }

    [PostgreSqlFact]
    public async Task ACheckThatHolds_LogsOneLineAndCountsTowardsTheChecks()
    {
        var seeded = await SeedAsync("verified");
        var port = new CheckPort(new(15m, ["PS-MODEL/1", "PS-MODEL/2"]), new(14m, ["PS-MODEL/1", "PS-MODEL/2"]));

        var (submit, poll) = await SendAsync(seeded, port);

        Assert.True(submit.Kind == JobCompletionKind.Retry, submit.ErrorSummary);
        Assert.True(poll.Succeeded, poll.ErrorSummary);
        Assert.Null(poll.ErrorCode);
        Assert.Equal(2, port.Reads);
        await using var db = fixture.CreateContext();
        var log = await db.PriceStockSendLogs.AsNoTracking().Where(x => x.TenantId == seeded.TenantId).ToListAsync();
        Assert.Equal((seeded.Small, 4m, (decimal?)null, PriceStockSendResults.Applied), (Assert.Single(log).VariantId, Assert.Single(log).NewQuantity, Assert.Single(log).NewSalePrice, Assert.Single(log).Result));
        var state = await StateAsync(db, seeded);
        Assert.Null(state.LastErrorAt);
        Assert.Equal(1, PttAvmPartialVariantState.Parse(state.OpaqueCursor).Verified);
        Assert.Equal(1, await db.IntegrationJobs.CountAsync(x => x.TenantId == seeded.TenantId && x.JobType == MarketplaceJobTypes.PriceInventorySync));
        // The offer's stock mark moved on; its confirmed price stays.
        var offer = await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.TenantId == seeded.TenantId && x.VariantId == seeded.Small);
        Assert.Equal((2L, 4m), (offer.LastStockProjectionVersion, offer.LastSentQuantity!.Value));
    }

    [PostgreSqlFact]
    public async Task ACheckThatFails_SendsTheFamilyWholeAndTurnsPartialSendsOff()
    {
        var seeded = await SeedAsync("failed");
        // PTT AVM set the product's stock to the variant sent (4), not to every variant's (14).
        var port = new CheckPort(new(15m, ["PS-MODEL/1"]), new(4m, ["PS-MODEL/1"]));

        var (_, poll) = await SendAsync(seeded, port);

        Assert.Equal(JobCompletionKind.ManualReview, poll.Kind);
        Assert.Equal(PttAvmPartialVariantPolicy.UnsafeCode, poll.ErrorCode);
        await using var db = fixture.CreateContext();
        Assert.Single(await db.PriceStockSendLogs.AsNoTracking().Where(x => x.TenantId == seeded.TenantId).ToListAsync());
        var state = await StateAsync(db, seeded);
        Assert.NotNull(state.LastErrorAt);
        Assert.Contains("14", state.LastError, StringComparison.Ordinal);
        var whole = await FallbackAsync(db, seeded);
        Assert.Equal([seeded.Small], whole.ResendVariantIds);
        Assert.True(whole.ResendRideAlong);
        var item = Assert.Single(PttAvmPriceInventoryRules.Items(whole.PayloadJson)!);
        Assert.Equal((120m, 3), (item.PriceWithVat!.Value, item.Variants!.Count));
        // Every send of the connection goes whole from now on: the next stock change (one medium sold) carries the family.
        var medium = await db.InventoryItems.SingleAsync(x => x.TenantId == seeded.TenantId && x.VariantId == seeded.Medium);
        medium.Available = 4m; medium.OnHand = 4m; medium.ProjectionVersion = 2; medium.Version++;
        await db.SaveChangesAsync();
        AssertWhole(await BuildAsync(seeded), 120m);
    }

    [PostgreSqlFact]
    public async Task ACheckThatCannotBeRead_SendsTheFamilyWholeAndLeavesTheMark()
    {
        var seeded = await SeedAsync("unreadable");
        var port = new CheckPort(new(15m, ["PS-MODEL/1"]), null);

        var (_, poll) = await SendAsync(seeded, port);

        Assert.True(poll.Succeeded, poll.ErrorSummary);
        Assert.Equal(PttAvmPartialVariantPolicy.UnverifiedCode, poll.ErrorCode);
        await using var db = fixture.CreateContext();
        Assert.Single(await db.PriceStockSendLogs.AsNoTracking().Where(x => x.TenantId == seeded.TenantId).ToListAsync());
        // Counted as one unproven check (of three before a pause), not as a verified one.
        var counters = PttAvmPartialVariantState.Parse((await StateAsync(db, seeded)).OpaqueCursor);
        Assert.Equal((0, 1, (DateTimeOffset?)null), (counters.Verified, counters.Unproven, counters.PausedAt));
        var whole = await FallbackAsync(db, seeded);
        Assert.Equal(3, Assert.Single(PttAvmPriceInventoryRules.Items(whole.PayloadJson)!).Variants!.Count);
        // Nothing turned partial sends off: the next stock change of another family would still go alone.
        Assert.False(await db.SyncCursors.AnyAsync(x => x.TenantId == seeded.TenantId && x.LastErrorAt != null));
    }

    [PostgreSqlFact]
    public async Task PastTheFirstChecks_OnlyEveryFiftiethSendIsChecked()
    {
        var seeded = await SeedAsync("sampled", (db, s) => db.SyncCursors.Add(new SyncCursor { Id = Guid.CreateVersion7(), TenantId = s.TenantId, ConnectionId = s.ConnectionId, ResourceType = PttAvmPartialVariantPolicy.StateResource, OpaqueCursor = new PttAvmPartialVariantState(20, 3).ToJson(), Version = 1 }));
        var port = new CheckPort(null, null);

        var (_, poll) = await SendAsync(seeded, port);

        Assert.True(poll.Succeeded, poll.ErrorSummary);
        Assert.Null(poll.ErrorCode);
        Assert.Equal(0, port.Reads);
        await using var db = fixture.CreateContext();
        Assert.Equal(new PttAvmPartialVariantState(20, 4), PttAvmPartialVariantState.Parse((await StateAsync(db, seeded)).OpaqueCursor));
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

    // Review of 2 Dec 2026: the third unproven check in a row pauses partial sends (one notice, the job's code); the next
    // order goes as one whole request, without reads.
    [PostgreSqlFact]
    public async Task ThreeUnprovenChecks_PausePartialSendsAndTheNextOrderGoesWholeOnce()
    {
        var seeded = await SeedAsync("pause", WithState(new(Unproven: 2)));

        var (_, poll) = await SendAsync(seeded, new CheckPort(new(15m, ["PS-MODEL/1"]), null));

        // Nothing for the owner to decide: a success with its code, and one bell notice.
        Assert.True(poll.Succeeded, poll.ErrorSummary);
        Assert.Equal(PttAvmPartialVariantPolicy.PausedCode, poll.ErrorCode);
        await using (var db = fixture.CreateContext())
        {
            var notice = await db.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == seeded.TenantId);
            Assert.Equal((PriceStockService.PausedNoticeMessage, (Guid?)null), (notice.Message, notice.UserId));
            var state = await StateAsync(db, seeded);
            Assert.Null(state.LastErrorAt);
            var counters = PttAvmPartialVariantState.Parse(state.OpaqueCursor);
            Assert.NotNull(counters.PausedAt);
            Assert.True(counters.Unproven >= 3);
            await FallbackAsync(db, seeded);
        }
        await SellMediumAsync(seeded);
        var next = new CheckPort(null, null);
        var (_, nextPoll) = await SendAsync(seeded, next);
        Assert.True(nextPoll.Succeeded, nextPoll.ErrorSummary);
        Assert.Null(nextPoll.ErrorCode);
        Assert.Equal(0, next.Reads);
        var whole = Assert.Single(PttAvmPriceInventoryRules.Items(Assert.Single(next.Pushes))!);
        Assert.Equal((120m, 3), (whole.PriceWithVat!.Value, whole.Variants!.Count));
        await using var check = fixture.CreateContext();
        Assert.Equal(3, await check.IntegrationJobs.CountAsync(x => x.TenantId == seeded.TenantId));
        Assert.Equal(1, await check.PanelNotifications.CountAsync(x => x.TenantId == seeded.TenantId));
    }

    // A week into the pause one try goes again: a check that holds ends the pause.
    [PostgreSqlFact]
    public async Task AWeekIntoThePause_OneTryGoesAndAHoldingCheckEndsThePause()
    {
        var seeded = await SeedAsync("trial", WithState(new(Unproven: 3, PausedAt: DateTimeOffset.UtcNow.AddDays(-8))));
        var draft = await BuildAsync(seeded);
        Assert.NotNull(draft.PttAvmPartial);

        var port = new CheckPort(new(15m, ["PS-MODEL/1"]), new(14m, ["PS-MODEL/1"]));
        var (_, poll) = await SendAsync(seeded, port);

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
        var port = new CheckPort(new(15m, ["PS-MODEL/1"]), null);

        var (submit, poll) = await SendAsync(seeded, port);

        Assert.Equal(JobCompletionKind.Retry, submit.Kind);
        Assert.True(poll.Succeeded, poll.ErrorSummary);
        Assert.Equal(PttAvmPartialVariantPolicy.PausedCode, poll.ErrorCode);
        await using var db = fixture.CreateContext();
        var counters = PttAvmPartialVariantState.Parse((await StateAsync(db, seeded)).OpaqueCursor);
        Assert.True(counters.PausedAt > DateTimeOffset.UtcNow.AddMinutes(-5));
        Assert.True(counters.Unproven >= 3);
        Assert.False(PttAvmPartialVariantPolicy.PartialAllowed(counters, DateTimeOffset.UtcNow));
        Assert.False(await db.PanelNotifications.AnyAsync(x => x.TenantId == seeded.TenantId));
    }

    // PTT AVM's stock also changes outside the panel: the product stock moved exactly as the sent variant did (5 → 4).
    [PostgreSqlFact]
    public async Task AStockChangedOutsideThePanel_IsVerifiedByTheChangeSent()
    {
        var seeded = await SeedAsync("difference");
        var port = new CheckPort(new(30m, ["PS-MODEL/1"]), new(29m, ["PS-MODEL/1"]));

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
        var port = new CheckPort(null, null, PttAvmPartialVariantPolicy.NotListedCode);

        var (_, poll) = await SendAsync(seeded, port);

        Assert.True(poll.Succeeded, poll.ErrorSummary);
        Assert.Equal(1, port.Reads);
        var sent = Assert.Single(PttAvmPriceInventoryRules.Items(Assert.Single(port.Pushes))!);
        Assert.Equal((120m, 3), (sent.PriceWithVat!.Value, sent.Variants!.Count));
        await using var db = fixture.CreateContext();
        Assert.Contains(Model, PttAvmPartialVariantState.Parse((await StateAsync(db, seeded)).OpaqueCursor).ExcludedProducts!);
        Assert.Equal(3, await db.PriceStockSendLogs.CountAsync(x => x.TenantId == seeded.TenantId));
        await SellMediumAsync(seeded);
        AssertWhole(await BuildAsync(seeded), 120m);
    }

    // The automatic job a stock change queues, run through its submit and its poll.
    private async Task<(JobExecutionResult Submit, JobExecutionResult Poll)> SendAsync(Seeded seeded, CheckPort port)
    {
        var draft = await BuildAsync(seeded);
        var jobId = Guid.CreateVersion7();
        var payload = JsonSerializer.Serialize(new PriceInventoryJobPayload(jobId, seeded.ConnectionId, "SUBMIT", draft.PayloadHash, draft.PayloadJson, draft.Lines, null, null, seeded.Small, Automatic: true, Trigger: PriceStockSendTriggers.Order, PttAvmPartial: draft.PttAvmPartial));
        await using (var db = fixture.CreateContext())
        {
            db.IntegrationJobs.Add(new IntegrationJob { Id = jobId, TenantId = seeded.TenantId, ConnectionId = seeded.ConnectionId, JobType = MarketplaceJobTypes.PriceInventorySync, PayloadJson = payload, PayloadVersion = 1, PayloadHash = "h", JobDedupKey = $"ptt-partial:{jobId:N}", EffectIdempotencyKey = $"price-inventory:{jobId:N}", Status = JobStatus.Leased, AvailableAt = DateTimeOffset.UtcNow, CorrelationId = "ptt-partial", CreatedAt = DateTimeOffset.UtcNow, Version = 1 });
            await db.SaveChangesAsync();
        }
        var submit = await RunAsync(seeded, port, jobId);
        string pollPayload;
        await using (var db = fixture.CreateContext())
            pollPayload = (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == jobId)).PayloadJson;
        Assert.Contains("\"Phase\":\"POLL\"", pollPayload, StringComparison.Ordinal);
        var poll = await RunAsync(seeded, port, jobId, pollPayload);
        return (submit, poll);
    }

    private async Task<JobExecutionResult> RunAsync(Seeded seeded, CheckPort port, Guid jobId, string? payloadJson = null)
    {
        await using var db = fixture.CreateContext();
        payloadJson ??= (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.Id == jobId)).PayloadJson;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["FeatureFlags:ExternalWrites"] = "true" }).Build();
        var processor = new MarketplaceJobProcessor(db, port.Golden, port.Golden, port.Golden, port, port.Golden, port.Golden, port.Golden, port.Golden, null!, port.Golden, configuration, TimeProvider.System);
        return await processor.ProcessAsync(seeded.TenantId, seeded.ConnectionId, MarketplaceJobTypes.PriceInventorySync, payloadJson, "ptt-partial", CancellationToken.None, jobId);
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

    // The price/stock push and its tracking answer (accepted for the product), and the two reads of the check.
    private sealed class CheckPort(PttAvmProductStockRead? before, PttAvmProductStockRead? after, string failureCode = "PTTAVM_RATE_LIMITED") : IInventoryPricePort, IPttAvmProductStockPort
    {
        public GoldenMarketplace Golden { get; } = Answering();
        public int Reads { get; private set; }
        public List<string> Pushes { get; } = [];

        private static GoldenMarketplace Answering()
        {
            var golden = new GoldenMarketplace();
            golden.Answers["products.GetOperation"] = args => AdapterResult<RemoteOperationStatus>.Success(new((string)args[0]!, "COMPLETED", [new(Model, true, "1523", null, false, "Completed")]));
            return golden;
        }

        public Task<AdapterResult<RemoteOperationRef>> PushPriceAndInventoryAsync(AdapterContext context, string payloadJson, CancellationToken cancellationToken)
        {
            Pushes.Add(payloadJson);
            return Task.FromResult(AdapterResult<RemoteOperationRef>.Success(new("t:track-1", "PRICE_STOCK_UPDATE", DateTimeOffset.UtcNow)));
        }

        public Task<AdapterResult<PttAvmProductStockRead>> ReadProductStockAsync(AdapterContext context, string productBarcode, CancellationToken cancellationToken)
        {
            var read = Reads++ == 0 ? before : after;
            return Task.FromResult(read is null
                ? AdapterResult<PttAvmProductStockRead>.Failure(GoldenMarketplace.Error(AdapterErrorClass.RateLimit, failureCode, 429))
                : AdapterResult<PttAvmProductStockRead>.Success(read));
        }
    }
}
