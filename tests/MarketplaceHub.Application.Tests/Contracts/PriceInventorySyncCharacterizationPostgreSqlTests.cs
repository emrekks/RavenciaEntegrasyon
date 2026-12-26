using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Pazarama;
using MarketplaceHub.Infrastructure.Adapters.PttAvm;
using MarketplaceHub.Infrastructure.Adapters.Trendyol;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// The safety net for splitting PriceStockService.SyncPriceInventoryOnce (10 Dec 2026), the one method that writes prices and
// stock to the marketplaces (the SUBMIT phase sends the request, the POLL phase reads its answer line by line and moves the
// offers' marks). Invented stores (two to four offers on one marketplace) are sent step by step through the job processor with
// a scripted marketplace (never a real one): stock only, price only, both, nothing changed, first prices (held on a scheduled
// send, sent by an event send), the scheduled price guard, the write switches, refusals, partial failures, unclear and
// rate-limited answers, a repeat request, a price a line refused, offers changed while a batch was polled, a row changed by
// another writer, Özel Fiyat and panel prices, Hepsiburada's listing waits and depot listings, PTT AVM and Pazarama. Every step
// pins the result, every marketplace call (with its idempotency key and body), what each SaveChanges held and whether it ran in
// a transaction, and how many times the job's clock was read; the end pins every row of the tenant (JobGolden.TablesAsync). The
// goldens were written by the code before the split and must not change. Not covered here (other tests pin them): PTT AVM's
// partial sends with their reads before and after the send (PttAvmPartialVariant tests), the stage-only Hepsiburada upload's
// listing, the shadow (PriceStockJobGoldenPostgreSqlTests).
[Collection("postgres-integration")]
public sealed partial class PriceInventorySyncCharacterizationPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly DateTimeOffset Start = JobGolden.Start;
    private const string WritesOn = "{\"ExternalWritesEnabled\":true}";
    private const string Stock = MarketplaceExternalWritePolicies.Stock;
    private const string Price = MarketplaceExternalWritePolicies.Price;

    // A hook for a local statement trace (not committed): an interceptor added to every context a step runs on.
    static partial void ExtraInterceptors(List<IInterceptor> interceptors, string scenario);

    private static readonly string[] ScenarioNames =
    [
        "trendyol-stock-only", "trendyol-price-only", "trendyol-stock-and-price", "trendyol-no-change", "trendyol-superseded-before-submit",
        "trendyol-resend-rebuilt", "trendyol-resend-waits-for-orders", "trendyol-first-price-event-send", "trendyol-first-price-held", "trendyol-resend-guard", "trendyol-write-gates",
        "trendyol-partial-failure", "trendyol-all-rejected", "trendyol-price-refused", "trendyol-transient-error", "trendyol-push-refusals",
        "trendyol-repeat-request", "trendyol-poll-outcomes", "trendyol-poll-superseded", "trendyol-poll-version-conflict", "trendyol-unknown-code-twice",
        "trendyol-price-sources", "trendyol-early-exits", "trendyol-full-batch-withdrawn",
        "hepsiburada-listing-pending", "hepsiburada-depot-and-contract", "hepsiburada-stage-manual", "hepsiburada-stage-manual-writes-on", "n11-automatic-stock-and-price", "pazarama-partial",
        "pttavm-whole-send", "shopify-automatic-price-and-stock", "shopify-stock-only-applied-single-line", "shopify-stock-only-applied-all-lines", "shopify-price-only-applied-single-line"
    ];

    public static TheoryData<string> Scenarios => new(ScenarioNames);

    // Resends, a manual send and a batch withdrawn before its build: no automatic send decision, the model is not consulted.
    private static readonly HashSet<string> TrendyolWithoutAutomaticDecision = new(StringComparer.Ordinal)
    {
        "trendyol-full-batch-withdrawn", "trendyol-repeat-request", "trendyol-resend-guard", "trendyol-resend-rebuilt", "trendyol-resend-waits-for-orders"
    };

    [PostgreSqlTheory]
    [MemberData(nameof(Scenarios))]
    public async Task AScenarioSendsAndStoresTheSameThings(string scenario)
    {
        using var culture = JobGolden.InvariantCulture();
        var w = await Scenario(scenario);
        await w.MatchesAsync($"PriceInventorySync/{scenario}.golden.json");
    }

    // Offer write model, phase F1 (the mirror): every scenario with the mirror on matches its golden but for the transaction its
    // polled answer's save runs in, and the model's confirmed values then equal the pipeline's record (LastSent*) (AssertModelAgreesWithLastSentAsync).
    [PostgreSqlTheory]
    [MemberData(nameof(Scenarios))]
    public async Task AScenarioSendsAndStoresTheSameThingsWithTheMirrorOnAndItAgreesWithLastSent(string scenario)
    {
        using var culture = JobGolden.InvariantCulture();
        var mirror = new OfferWriteModel(true, null, TimeSpan.FromSeconds(10)) { Mirror = true };
        World w;
        using (PostgreSqlTenantIsolationFixture.UseService(mirror)) w = await Scenario(scenario);
        await w.MatchesAsync($"PriceInventorySync/{scenario}.golden.json", mirrorOn: true);
        await AssertModelAgreesWithLastSentAsync(w, scenario);
        Assert.Equal(0L, mirror.MirrorFailures);
        Assert.Equal((0L, 0L), (mirror.MirrorSkipped, mirror.MirrorLeft));
    }

    // The model against LastSent* after a scenario (OfferModelAgreement), as production measured it until the ARC-001 exit:
    // - no lane an answer applied parts from LastSent* in value or address (what the mirror's MIRROR_DIVERGED rows held);
    // - over every lane (the hourly scan's two numbers), nothing parts but the one lane trendyol-repeat-request parts on purpose,
    //   and that parting decides nothing differently (held below with its values):
    //   1. both offers sent and confirmed at 120/150, stock 5. Job 1, a resend of those values, is refused as a repeat: they equal
    //      LastSent*, so the marks settle (UNCHANGED rows). The model seeded its lanes from LastSent* (LEGACY) and keeps them LEGACY,
    //      a repeat refusal proving nothing to it (REPEAT_REFUSED).
    //   2. the scenario writes 99 into PS-2's LastSentSalePrice by hand ("Trendyol last confirmed another price"), past the model.
    //   3. job 2, the same resend, is refused as a repeat: 120 is not LastSent*'s 99, so nothing settles, is logged or is folded; the
    //      resend waits (Blocked here; on live the repeat code is a rate limit and the job goes again after the window).
    //   Left: LastSent* 99/150 beside the model's LEGACY 120/150. A resend asks the model nothing, and an automatic build answers
    //   as legacy: nothing while the marks are current, the price at a new price version (legacy: 99 is not 120; the model holds the
    //   lane idle only as VALUE_EQUALS_LEGACY, never an accepted reason, and its two records disagree, PriceRecordsDisagree).
    //   Nothing went at 99 and nothing was left out.
    private async Task AssertModelAgreesWithLastSentAsync(World w, string scenario)
    {
        await using var db = fixture.CreateContext();
        Assert.Equal((0L, 0L), await OfferModelAgreement.PartedLanesAsync(db, w.TenantId, appliedOnly: true));
        var repeat = scenario == "trendyol-repeat-request";
        Assert.Equal(repeat ? (0L, 1L) : (0L, 0L), await OfferModelAgreement.PartedLanesAsync(db, w.TenantId));
        if (!repeat) return;
        var offer = await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.TenantId == w.TenantId && x.VariantId == w.Variants[1]);
        var state = await db.OfferWriteStates.AsNoTracking().SingleAsync(x => x.TenantId == w.TenantId && x.OfferId == offer.Id);
        var projection = await db.InventoryItems.AsNoTracking().Where(x => x.TenantId == w.TenantId && x.VariantId == offer.VariantId).Select(x => x.ProjectionVersion).SingleAsync();
        const string code = "869200000002";
        Assert.Equal((code, 99m, 150m, 5m), (offer.LastSentCode, offer.LastSentSalePrice!.Value, offer.LastSentListPrice!.Value, offer.LastSentQuantity!.Value));
        Assert.Equal((code, 120m, 150m, OfferConfirmedStates.Legacy, "REPEAT_REFUSED", false),
            (state.PriceConfirmedCode, state.PriceConfirmedSale!.Value, state.PriceConfirmedList!.Value, state.PriceConfirmedState, state.PriceLastResult, state.NeedsSend));
        Assert.False(await db.PriceStockSendLogs.AnyAsync(x => x.TenantId == w.TenantId && x.NewSalePrice == 99m));
        var desired = new OfferDesired(OfferLaneModes.Send, 5m, 150m, 120m, true, null, "s", "p");
        Assert.Equal("VALUE_EQUALS_LEGACY", OfferWriteDecision.LaneReason(OfferWriteModelDecider.Lanes(state, offer, code, desired).Price, code));
        Assert.False(OfferWriteDecision.AcceptableFor(OfferWriteDecision.PriceLane, "VALUE_EQUALS_LEGACY"));
        var rows = new Dictionary<Guid, OfferWriteState> { [offer.Id] = state };
        var both = new HashSet<string>(StringComparer.Ordinal) { OfferWriteDecision.InFlightCarriesValue, OfferWriteDecision.ValueAlreadyConfirmed };
        // The offer as it is left, then at a new price version of the same 120/150 (a panel save): legacy's fields, and the model's the same.
        foreach (var (bump, price) in new[] { (0L, false), (1L, true) })
        {
            offer.PriceVersion += bump;
            var hash = PriceInventoryComposer.StandardPriceHash(offer);
            var legacy = PriceInventorySendPolicy.TrendyolFields(offer, code, 5m, 120m, 150m, hash, projection);
            Assert.Equal(new PriceInventorySendPolicy.SentFields(false, price), legacy);
            Assert.Equal(legacy, OfferWriteModelDecider.ForTest(rows, both).TrendyolFields(offer, code, desired, hash, projection));
        }
    }

    // Offer write model, phase F2, first slice: with Trendyol deciding from the model (and the mirror on, which the switch needs),
    // every scenario sends and stores byte for byte what its golden holds: the model decides only where it agrees with legacy,
    // falls back to legacy elsewhere, and its read runs on its own connection (no statement of the job's context changes).
    [PostgreSqlTheory]
    [MemberData(nameof(Scenarios))]
    public async Task AScenarioSendsAndStoresTheSameThingsWithTrendyolDecidingFromTheModel(string scenario)
    {
        using var culture = JobGolden.InvariantCulture();
        var deciding = new OfferWriteModel(true, null, TimeSpan.FromSeconds(10)) { Mirror = true, DecideFrom = new HashSet<string>(StringComparer.Ordinal) { PlatformCodes.Trendyol } };
        World w;
        using (PostgreSqlTenantIsolationFixture.UseService(deciding)) w = await Scenario(scenario);
        await w.MatchesAsync($"PriceInventorySync/{scenario}.golden.json", mirrorOn: true);
        await AssertModelAgreesWithLastSentAsync(w, scenario);
        Assert.Equal((0L, 0L), (deciding.MirrorFailures, deciding.DecisionReadFailures));
        Assert.Equal(0L, deciding.DecisionNoCode);
        // Only Trendyol builds consult the model.
        var consulted = deciding.DecidedByModel + deciding.DecisionFellBack;
        if (!scenario.StartsWith("trendyol-", StringComparison.Ordinal) || TrendyolWithoutAutomaticDecision.Contains(scenario)) Assert.Equal(0L, consulted);
        // Every other Trendyol scenario has an automatic build that decided per offer: the model path really ran.
        else Assert.True(consulted > 0, $"{scenario}: no offer was decided from the model");
    }

    // F2 slice 3: every platform deciding from the model. Each scenario sends and stores byte for byte what its golden holds, and
    // every scenario with an automatic build really ran the model path (an offer decided by the model or fallen back to legacy).
    [PostgreSqlTheory]
    [MemberData(nameof(Scenarios))]
    public async Task AScenarioSendsAndStoresTheSameThingsWithEveryPlatformDecidingFromTheModel(string scenario)
    {
        using var culture = JobGolden.InvariantCulture();
        var deciding = new OfferWriteModel(true, null, TimeSpan.FromSeconds(10)) { Mirror = true, DecideFrom = AllPlatforms };
        World w;
        using (PostgreSqlTenantIsolationFixture.UseService(deciding)) w = await Scenario(scenario);
        await w.MatchesAsync($"PriceInventorySync/{scenario}.golden.json", mirrorOn: true);
        Assert.Equal((0L, 0L, 0L, 0L), (deciding.MirrorFailures, deciding.DecisionReadFailures, deciding.DecisionNoCode, deciding.DecisionAccepted));
        var consulted = deciding.DecidedByModel + deciding.DecisionFellBack;
        if (WithoutAutomaticDecision.Contains(scenario)) Assert.Equal(0L, consulted);
        else Assert.True(consulted > 0, $"{scenario}: no offer was decided from the model");
    }

    // F2 slice 2: with both acceptable reasons accepted on every platform, every scenario but AcceptanceLeavesOut sends nothing less:
    // its golden holds byte for byte (Trendyol's 15-minute repeat refusal and the scheduled price guard among them) and no offer
    // is left out by an accepted reason.
    [PostgreSqlTheory]
    [MemberData(nameof(ScenariosAcceptanceLeavesAlone))]
    public async Task AScenarioWithEveryReasonAcceptedChangesOnlyTheSendsTheModelLeavesOut(string scenario)
    {
        using var culture = JobGolden.InvariantCulture();
        var accept = AllPlatforms.ToDictionary(platform => platform, _ => $"{OfferWriteDecision.InFlightCarriesValue},{OfferWriteDecision.ValueAlreadyConfirmed}", StringComparer.Ordinal);
        var deciding = new OfferWriteModel(true, null, TimeSpan.FromSeconds(10)) { Mirror = true, DecideFrom = AllPlatforms, Accept = accept };
        World w;
        using (PostgreSqlTenantIsolationFixture.UseService(deciding)) w = await Scenario(scenario);
        Assert.Equal((0L, 0L), (deciding.MirrorFailures, deciding.DecisionReadFailures));
        Assert.Equal(0L, deciding.DecisionAccepted);
        await w.MatchesAsync($"PriceInventorySync/{scenario}.golden.json", mirrorOn: true);
    }


    // The two scenarios that send the same values again after clearing the offers' marks by hand (ClearMarksAsync): the model holds
    // those values confirmed, so an accepted VALUE_ALREADY_CONFIRMED leaves the sends out (with every reason accepted the repeat in
    // trendyol-poll-outcomes builds nothing, and three offers of hepsiburada-depot-and-contract go no more). That case is pinned
    // by OfferWriteShadowPostgreSqlTests.Acceptance; every other scenario sends byte for byte the same with every reason accepted.
    private static readonly string[] AcceptanceLeavesOut = ["trendyol-poll-outcomes", "hepsiburada-depot-and-contract"];

    public static TheoryData<string> ScenariosAcceptanceLeavesAlone => new(ScenarioNames.Except(AcceptanceLeavesOut));
    private static readonly HashSet<string> AllPlatforms = new(StringComparer.Ordinal)
    {
        PlatformCodes.Trendyol, PlatformCodes.Hepsiburada, PlatformCodes.N11, PlatformCodes.Pazarama, PlatformCodes.PttAvm, PlatformCodes.Shopify
    };

    // Scenarios with no automatic send decision (resends, sends from the panel, a batch withdrawn before its build): filled from the run.
    private static readonly HashSet<string> WithoutAutomaticDecision = new(StringComparer.Ordinal)
    {
        "trendyol-full-batch-withdrawn", "trendyol-repeat-request", "trendyol-resend-guard", "trendyol-resend-rebuilt", "trendyol-resend-waits-for-orders",
        "hepsiburada-stage-manual", "hepsiburada-stage-manual-writes-on"
    };

    private Task<World> Scenario(string scenario) => scenario switch
    {
        "trendyol-stock-only" => StockOnly(scenario),
        "trendyol-price-only" => PriceOnly(scenario),
        "trendyol-stock-and-price" => StockAndPrice(scenario),
        "trendyol-no-change" => NoChange(scenario),
        "trendyol-superseded-before-submit" => SupersededBeforeSubmit(scenario),
        "trendyol-resend-rebuilt" => ResendRebuilt(scenario),
        "trendyol-resend-waits-for-orders" => ResendWaitsForOrders(scenario),
        "trendyol-first-price-event-send" => FirstPrice(scenario, hold: false),
        "trendyol-first-price-held" => FirstPrice(scenario, hold: true),
        "trendyol-resend-guard" => ResendGuard(scenario),
        "trendyol-write-gates" => WriteGates(scenario),
        "trendyol-partial-failure" => PollRefusals(scenario, both: false),
        "trendyol-all-rejected" => PollRefusals(scenario, both: true),
        "trendyol-price-refused" => PriceRefused(scenario),
        "trendyol-transient-error" => TransientError(scenario),
        "trendyol-push-refusals" => PushRefusals(scenario),
        "trendyol-repeat-request" => RepeatRequest(scenario),
        "trendyol-poll-outcomes" => PollOutcomes(scenario),
        "trendyol-poll-superseded" => PollSuperseded(scenario),
        "trendyol-poll-version-conflict" => PollVersionConflict(scenario),
        "trendyol-unknown-code-twice" => UnknownCodeTwice(scenario),
        "trendyol-price-sources" => PriceSources(scenario),
        "trendyol-early-exits" => EarlyExits(scenario),
        "trendyol-full-batch-withdrawn" => FullBatchWithdrawn(scenario),
        "hepsiburada-listing-pending" => HepsiburadaListingPending(scenario),
        "hepsiburada-depot-and-contract" => HepsiburadaDepotAndContract(scenario),
        "hepsiburada-stage-manual" => HepsiburadaStageManual(scenario, writesOn: false),
        "hepsiburada-stage-manual-writes-on" => HepsiburadaStageManual(scenario, writesOn: true),
        "n11-automatic-stock-and-price" => N11Automatic(scenario),
        "pazarama-partial" => PazaramaPartial(scenario),
        "pttavm-whole-send" => PttAvmWhole(scenario),
        "shopify-automatic-price-and-stock" => ShopifyAutomatic(scenario),
        "shopify-stock-only-applied-single-line" => ShopifyStockOnlyApplied(scenario, bothLines: false),
        "shopify-stock-only-applied-all-lines" => ShopifyStockOnlyApplied(scenario, bothLines: true),
        "shopify-price-only-applied-single-line" => ShopifyPriceOnlyApplied(scenario),
        _ => throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null)
    };

    // ---- the offers the scenarios start from ----

    // One offer of the store: its stock (available and projection version), its price (list and sale), the marks the last send
    // left (PriceMark: "current" names the offer's own price hash, anything else is kept as written; StockMark the projection
    // version it names) and what the marketplace last confirmed (Sent*), plus the panel price, Özel Fiyat and link state.
    private sealed record Spec(string Sku, string Barcode, decimal Available = 5m, long Projection = 1, decimal List = 150m, decimal Sale = 120m)
    {
        public string? PriceMark { get; init; }
        public long? StockMark { get; init; }
        public string? SentCode { get; init; }
        public decimal? SentQuantity { get; init; }
        public decimal? SentSale { get; init; }
        public decimal? SentList { get; init; }
        public bool? Follows { get; init; }
        public decimal? PanelSale { get; init; }
        public decimal? PanelList { get; init; }
        public string? Health { get; init; }
        public bool? Depot { get; init; }
    }

    private static Spec V1(Func<Spec, Spec>? change = null) => (change ?? (spec => spec))(new("PS-1", "869200000001"));

    private static Spec V2(Func<Spec, Spec>? change = null) => (change ?? (spec => spec))(new("PS-2", "869200000002"));

    // The values the marketplace confirmed for the offer last time, equal to what it carries now (nothing due but what the mark says).
    private static Spec Confirmed(Spec spec) => spec with { PriceMark = "current", StockMark = spec.Projection, SentCode = spec.Barcode, SentQuantity = spec.Available, SentSale = spec.Sale, SentList = spec.List };

    private static Spec StockDue(Spec spec) => Confirmed(spec) with { StockMark = spec.Projection - 1, SentQuantity = spec.Available - 2 };

    private static Spec PriceDue(Spec spec) => Confirmed(spec) with { PriceMark = "OLD-PRICE-MARK", SentSale = spec.Sale - 20, SentList = spec.List - 20 };

    private static PriceInventoryBuildOptions Automatic(bool holdFirstPrices = false) => new() { Automatic = true, HoldFirstPrices = holdFirstPrices };

    // ---- scenarios ----

    private async Task<World> StockOnly(string scenario)
    {
        var w = await World.CreateAsync(fixture, scenario, "TRENDYOL", [StockDue(V1()), Confirmed(V2())], Stock, Price);
        var job = await w.QueueAsync(Automatic(), trigger: PriceStockSendTriggers.StockChange);
        await w.ChainAsync("send", job, Script(poll: n => n == 1 ? InProgress() : Completed(Ok("869200000001"))));
        return w;
    }

    private async Task<World> PriceOnly(string scenario)
    {
        var w = await World.CreateAsync(fixture, scenario, "TRENDYOL", [PriceDue(V1()), Confirmed(V2())], Stock, Price);
        var job = await w.QueueAsync(Automatic(), trigger: PriceStockSendTriggers.PriceEdit);
        await w.ChainAsync("send", job, Script(poll: n => n == 1 ? InProgress() : Completed(Ok("869200000001"))));
        return w;
    }

    private async Task<World> StockAndPrice(string scenario)
    {
        var w = await World.CreateAsync(fixture, scenario, "TRENDYOL", [StockDue(V1()), PriceDue(V2())], Stock, Price);
        var job = await w.QueueAsync(Automatic(), trigger: PriceStockSendTriggers.Automatic);
        await w.ChainAsync("send", job, Script(poll: n => n == 1 ? InProgress() : Completed(Ok("869200000001"), Ok("869200000002"))));
        return w;
    }

    // The job was queued with both offers due; before it runs both marks name the current values: the rebuild has nothing to send.
    private async Task<World> NoChange(string scenario)
    {
        var w = await World.CreateAsync(fixture, scenario, "TRENDYOL", [StockDue(V1()), PriceDue(V2())], Stock, Price);
        var job = await w.QueueAsync(Automatic(), trigger: PriceStockSendTriggers.Automatic);
        await w.EditAsync(async db =>
        {
            foreach (var offer in await db.ChannelOffers.Where(x => x.TenantId == w.TenantId).ToListAsync())
            {
                offer.LastPriceHash = PriceInventoryComposer.CurrentPriceHash("TRENDYOL", offer);
                offer.LastStockProjectionVersion = 1;
            }
        });
        var port = Script();
        await w.StepAsync("nothing-to-send", job, port);
        await w.StepAsync("nothing-to-send-again", job, port);
        return w;
    }

    // A price edited after the job was queued: the request rebuilt at SUBMIT differs from the queued one and is not sent.
    private async Task<World> SupersededBeforeSubmit(string scenario)
    {
        var w = await World.CreateAsync(fixture, scenario, "TRENDYOL", [StockDue(V1()), PriceDue(V2())], Stock, Price);
        var job = await w.QueueAsync(Automatic(), trigger: PriceStockSendTriggers.Automatic);
        await w.EditAsync(async db => await db.ChannelOffers.Where(x => x.TenantId == w.TenantId && x.VariantId == w.Variants[0]).ExecuteUpdateAsync(set => set.SetProperty(x => x.SalePrice, 110m).SetProperty(x => x.PriceVersion, 2L).SetProperty(x => x.Version, x => x.Version + 1)));
        await w.StepAsync("price-edited-meanwhile", job, Script());
        return w;
    }

    // An owner's stock resend whose stock moved while it waited: the request is rebuilt for the same variants and replaces the queued one.
    private async Task<World> ResendRebuilt(string scenario)
    {
        var w = await World.CreateAsync(fixture, scenario, "TRENDYOL", [Confirmed(V1()), Confirmed(V2())], Stock, Price);
        var variants = w.Variants.ToArray();
        var job = await w.QueueAsync(new() { Automatic = true, ResendVariantIds = variants, ResendPrice = true }, trigger: PriceStockSendTriggers.Resend);
        await w.EditAsync(async db => await db.InventoryItems.Where(x => x.TenantId == w.TenantId && x.VariantId == variants[0]).ExecuteUpdateAsync(set => set.SetProperty(x => x.Available, 4m).SetProperty(x => x.OnHand, 4m).SetProperty(x => x.ProjectionVersion, 2L)));
        await w.ChainAsync("resend", job, Script(poll: n => n == 1 ? InProgress() : Completed(Ok("869200000001"), Ok("869200000002"))));
        return w;
    }

    // Decision C: an owner's resend waits (the job is deferred, no attempt used) for an order read that started after it was queued.
    private async Task<World> ResendWaitsForOrders(string scenario)
    {
        var w = await World.CreateAsync(fixture, scenario, "TRENDYOL", [Confirmed(V1()), Confirmed(V2())], Stock, Price);
        await w.AddPolicyAsync("ORDERS");
        await w.EditAsync(db =>
        {
            db.SyncCursors.Add(new SyncCursor { Id = w.Run.NewId(), TenantId = w.TenantId, ConnectionId = w.ConnectionId, ResourceType = OrderFreshnessGatePolicy.OrderReadCursor, LastAttemptAt = Start.AddHours(-1), LastSuccessAt = Start.AddHours(-1) });
            return Task.CompletedTask;
        });
        var job = await w.QueueAsync(new() { Automatic = true, ResendVariantIds = w.Variants.ToArray(), ResendPrice = true }, trigger: PriceStockSendTriggers.Resend);
        await w.StepAsync("orders-not-read-yet", job, Script());
        await w.EditAsync(async db => await db.SyncCursors.Where(x => x.TenantId == w.TenantId).ExecuteUpdateAsync(set => set.SetProperty(x => x.LastAttemptAt, Start.AddMinutes(5)).SetProperty(x => x.LastSuccessAt, Start.AddMinutes(5))));
        await w.ChainAsync("orders-read", job, Script(poll: n => n == 1 ? InProgress() : Completed(Ok("869200000001"), Ok("869200000002"))));
        return w;
    }

    // K1: an event send carries a first-ever price; a scheduled retry (HoldFirstPrices) holds it and sends the stock alone.
    private async Task<World> FirstPrice(string scenario, bool hold)
    {
        var w = await World.CreateAsync(fixture, scenario, "TRENDYOL", [V1(), PriceDue(V2())], Stock, Price);
        var job = await w.QueueAsync(Automatic(hold), trigger: hold ? PriceStockSendTriggers.Reconcile : PriceStockSendTriggers.StockChange);
        await w.ChainAsync("send", job, Script(poll: n => n == 1 ? InProgress() : Completed(Ok("869200000001"), Ok("869200000002"))));
        return w;
    }

    // A scheduled batch checks its prices again when it is sent: the first-ever price is held (and the job's payload saved) before the request goes.
    private async Task<World> ResendGuard(string scenario)
    {
        var w = await World.CreateAsync(fixture, scenario, "TRENDYOL", [V1(), Confirmed(V2()) with { SentSale = 119m }], Stock, Price);
        var variants = w.Variants.ToArray();
        var job = await w.QueueAsync(new() { Automatic = true, ResendVariantIds = variants, ResendPrice = true }, trigger: PriceStockSendTriggers.FullReconcile, edit: payload => payload with { GuardPrices = true });
        await w.ChainAsync("batch", job, Script(poll: n => n == 1 ? InProgress() : Completed(Ok("869200000001"), Ok("869200000002"))));
        return w;
    }

    private async Task<World> WriteGates(string scenario)
    {
        var w = await World.CreateWithAsync(fixture, scenario, "TRENDYOL", [StockDue(V1()), PriceDue(V2())], [], writesOn: false);
        var manual = await w.QueueAsync(new() { ProductId = w.ProductId }, trigger: PriceStockSendTriggers.PanelSend);
        await w.StepAsync("manual-writes-off", manual, Script());
        var automatic = await w.QueueAsync(Automatic(), trigger: PriceStockSendTriggers.Automatic);
        await w.StepAsync("automatic-writes-off", automatic, Script());
        await w.EditAsync(async db => await db.PlatformConnections.Where(x => x.Id == w.ConnectionId).ExecuteUpdateAsync(set => set.SetProperty(x => x.SettingsJson, WritesOn)));
        await w.StepAsync("automatic-no-policies", automatic, Script());
        await w.AddPolicyAsync(Price);
        await w.StepAsync("automatic-price-policy-only", automatic, Script());
        await w.AddPolicyAsync(Stock);
        await w.ChainAsync("automatic-both-policies", automatic, Script(poll: n => n == 1 ? InProgress() : Completed(Ok("869200000001"), Ok("869200000002"))));
        return w;
    }

    private async Task<World> PollRefusals(string scenario, bool both)
    {
        var w = await World.CreateAsync(fixture, scenario, "TRENDYOL", [StockDue(V1()), PriceDue(V2())], Stock, Price);
        var job = await w.QueueAsync(Automatic(), trigger: PriceStockSendTriggers.Automatic);
        await w.ChainAsync("send", job, Script(poll: _ => Completed(both ? Refused("869200000001", "TRENDYOL_BARCODE_LOCKED", "Barkod kilitli") : Ok("869200000001"), Refused("869200000002", "TRENDYOL_SALE_BLOCKED", "Ürün satışa kapalı"))));
        return w;
    }

    // Trendyol refused a price: its stock goes without it until the price changes; a later accepted price closes the refusal.
    private async Task<World> PriceRefused(string scenario)
    {
        var w = await World.CreateAsync(fixture, scenario, "TRENDYOL", [StockDue(V1()), Confirmed(V2())], Stock, Price);
        var refusal = Refused("869200000001", "TRENDYOL_PRICE_INVALID", "Satış fiyatı geçerli değil", reasons: ["Satış fiyatı geçerli değil"]);
        var first = await w.QueueAsync(Automatic(), trigger: PriceStockSendTriggers.StockChange);
        await w.ChainAsync("price-refused", first, Script(poll: _ => Completed(refusal)));
        await w.EditAsync(async db => await db.InventoryItems.Where(x => x.TenantId == w.TenantId && x.VariantId == w.Variants[0]).ExecuteUpdateAsync(set => set.SetProperty(x => x.Available, 6m).SetProperty(x => x.OnHand, 6m).SetProperty(x => x.ProjectionVersion, 2L)));
        var second = await w.QueueAsync(Automatic(), trigger: PriceStockSendTriggers.StockChange);
        await w.ChainAsync("stock-without-price", second, Script(poll: n => n == 1 ? InProgress() : Completed(Ok("869200000001"))));
        await w.EditAsync(async db => await db.ChannelOffers.Where(x => x.TenantId == w.TenantId && x.VariantId == w.Variants[0]).ExecuteUpdateAsync(set => set.SetProperty(x => x.SalePrice, 130m).SetProperty(x => x.PriceVersion, 2L).SetProperty(x => x.Version, x => x.Version + 1)));
        var third = await w.QueueAsync(Automatic(), trigger: PriceStockSendTriggers.PriceEdit);
        await w.ChainAsync("new-price-accepted", third, Script(poll: n => n == 1 ? InProgress() : Completed(Ok("869200000001"))));
        return w;
    }

    // An unclear answer is sent again; the last attempt's unclear answer logs its lines as unknown; the send after it replaces those rows.
    private async Task<World> TransientError(string scenario)
    {
        var w = await World.CreateAsync(fixture, scenario, "TRENDYOL", [StockDue(V1()), PriceDue(V2())], Stock, Price);
        var job = await w.QueueAsync(Automatic(), trigger: PriceStockSendTriggers.Automatic, attempt: 1, maxAttempts: 3);
        AdapterResult<RemoteOperationRef> Unclear(int _) => AdapterResult<RemoteOperationRef>.Failure(GoldenMarketplace.Error(AdapterErrorClass.Remote5xx, "REMOTE_5XX", 503));
        await w.StepAsync("unclear-first-attempt", job, Script(push: Unclear));
        await w.SetAttemptsAsync(job, 3);
        await w.StepAsync("unclear-last-attempt", job, Script(push: Unclear));
        await w.StepAsync("network-cut-last-attempt", job, Script(push: _ => AdapterResult<RemoteOperationRef>.Failure(GoldenMarketplace.Error(AdapterErrorClass.TransientNetwork, "NETWORK_TIMEOUT"))));
        await w.ChainAsync("sent-after-unclear", job, Script(poll: n => n == 1 ? InProgress() : Completed(Ok("869200000001"), Ok("869200000002"))));
        return w;
    }

    private async Task<World> PushRefusals(string scenario)
    {
        var w = await World.CreateAsync(fixture, scenario, "TRENDYOL", [StockDue(V1()), PriceDue(V2())], Stock, Price);
        var job = await w.QueueAsync(Automatic(), trigger: PriceStockSendTriggers.Automatic);
        AdapterResult<RemoteOperationRef> Refuse(AdapterErrorClass errorClass, string code, int status) => AdapterResult<RemoteOperationRef>.Failure(GoldenMarketplace.Error(errorClass, code, status));
        await w.StepAsync("rate-limited", job, Script(push: _ => Refuse(AdapterErrorClass.RateLimit, "TRENDYOL_RATE_LIMIT", 429)));
        await w.StepAsync("validation-refused", job, Script(push: _ => Refuse(AdapterErrorClass.Validation, "TRENDYOL_VALIDATION", 400)));
        await w.StepAsync("authentication-refused", job, Script(push: _ => Refuse(AdapterErrorClass.Authentication, "TRENDYOL_UNAUTHORIZED", 401)));
        await w.StepAsync("business-conflict", job, Script(push: _ => Refuse(AdapterErrorClass.BusinessConflict, "TRENDYOL_CONFLICT", 409)));
        await w.ChainAsync("sent-at-last", job, Script(poll: n => n == 1 ? InProgress() : Completed(Ok("869200000001"), Ok("869200000002"))));
        return w;
    }

    // A resend whose values equal what the marketplace last confirmed: its repeat refusal settles the marks without a request; changed values wait.
    private async Task<World> RepeatRequest(string scenario)
    {
        var w = await World.CreateAsync(fixture, scenario, "TRENDYOL", [Confirmed(V1()), Confirmed(V2())], Stock, Price);
        var variants = w.Variants.ToArray();
        var repeat = Script(push: _ => AdapterResult<RemoteOperationRef>.Failure(GoldenMarketplace.Error(AdapterErrorClass.Validation, TrendyolStockRules.RepeatRequestWaitCode, 400)));
        var settled = await w.QueueAsync(new() { Automatic = true, ResendVariantIds = variants, ResendPrice = true }, trigger: PriceStockSendTriggers.Resend);
        await w.StepAsync("repeat-of-confirmed-values", settled, repeat);
        await w.EditAsync(async db => await db.ChannelOffers.Where(x => x.TenantId == w.TenantId && x.VariantId == variants[1]).ExecuteUpdateAsync(set => set.SetProperty(x => x.LastSentSalePrice, 99m)));
        var waits = await w.QueueAsync(new() { Automatic = true, ResendVariantIds = variants, ResendPrice = true }, trigger: PriceStockSendTriggers.Resend);
        await w.StepAsync("repeat-of-other-values", waits, repeat);
        return w;
    }

    // One job per kind of answer a poll can bring back that is not a plain acceptance: each job is sent and polled on its own.
    private async Task<World> PollOutcomes(string scenario)
    {
        var w = await World.CreateAsync(fixture, scenario, "TRENDYOL", [StockDue(V1()), PriceDue(V2())], Stock, Price);
        // The job is sent (its request taken), something is changed if asked, then its answer is read.
        async Task Job(string label, Func<int, AdapterResult<RemoteOperationStatus>> poll, Func<Guid, Task>? afterSubmit = null)
        {
            await w.ClearMarksAsync();
            var job = await w.QueueAsync(Automatic(), trigger: PriceStockSendTriggers.Automatic);
            await w.StepAsync($"{label}-submit", job, Script());
            if (afterSubmit is not null) await afterSubmit(job);
            w.Clock.Advance(TimeSpan.FromSeconds(30));
            await w.ChainAsync($"{label}-poll", job, Script(poll: poll));
        }
        AdapterResult<RemoteOperationStatus> Status(string status, params RemoteOperationLine[] lines) => AdapterResult<RemoteOperationStatus>.Success(new("batch-golden-1", status, lines));
        await Job("read-fails-retry", n => n == 1 ? AdapterResult<RemoteOperationStatus>.Failure(GoldenMarketplace.Error(AdapterErrorClass.Remote5xx, "REMOTE_5XX", 503)) : Completed(Ok("869200000001"), Ok("869200000002")));
        await Job("read-fails-final", _ => AdapterResult<RemoteOperationStatus>.Failure(GoldenMarketplace.Error(AdapterErrorClass.Validation, "TRENDYOL_BATCH_UNKNOWN", 404)));
        await Job("batch-rejected", _ => Status("REJECTED"));
        await Job("batch-status-unknown", _ => Status("WEIRD"));
        await Job("line-unconfirmed", _ => Completed(Ok("869200000001")));
        await Job("lines-duplicated", _ => Completed(Ok("869200000001")), job => w.EditPayloadAsync(job, payload => payload with { Lines = [payload.Lines[0], payload.Lines[0]] }));
        await Job("offer-missing", _ => Completed(Ok("869200000001")), _ => w.EditAsync(async db => await db.ChannelOffers.Where(x => x.TenantId == w.TenantId && x.VariantId == w.Variants[1]).ExecuteDeleteAsync()));
        await Job("inventory-missing", _ => Completed(Ok("869200000001")), _ => w.EditAsync(async db => await db.InventoryItems.Where(x => x.TenantId == w.TenantId && x.VariantId == w.Variants[0]).ExecuteDeleteAsync()));
        return w;
    }

    // Stock and price edited while the batch was polled: the answer settles what the line carried and the newer values are queued again.
    private async Task<World> PollSuperseded(string scenario)
    {
        var w = await World.CreateAsync(fixture, scenario, "TRENDYOL", [StockDue(V1()), PriceDue(V2())], Stock, Price);
        var job = await w.QueueAsync(Automatic(), trigger: PriceStockSendTriggers.Automatic);
        await w.StepAsync("submit", job, Script());
        await w.EditAsync(async db =>
        {
            await db.InventoryItems.Where(x => x.TenantId == w.TenantId && x.VariantId == w.Variants[0]).ExecuteUpdateAsync(set => set.SetProperty(x => x.Available, 3m).SetProperty(x => x.OnHand, 3m).SetProperty(x => x.ProjectionVersion, 2L));
            await db.ChannelOffers.Where(x => x.TenantId == w.TenantId && x.VariantId == w.Variants[1]).ExecuteUpdateAsync(set => set.SetProperty(x => x.SalePrice, 115m).SetProperty(x => x.PriceVersion, 2L).SetProperty(x => x.Version, x => x.Version + 1));
        });
        w.Clock.Advance(TimeSpan.FromSeconds(30));
        await w.StepAsync("poll-after-edits", job, Script(poll: _ => Completed(Ok("869200000001"), Ok("869200000002"))));
        return w;
    }

    // Another writer changes an offer between the poll's read and its save: the save is refused, nothing of the answer is lost, the poll runs again.
    private async Task<World> PollVersionConflict(string scenario)
    {
        var w = await World.CreateAsync(fixture, scenario, "TRENDYOL", [StockDue(V1()), PriceDue(V2())], Stock, Price);
        var job = await w.QueueAsync(Automatic(), trigger: PriceStockSendTriggers.Automatic);
        await w.StepAsync("submit", job, Script());
        w.Clock.Advance(TimeSpan.FromSeconds(30));
        await w.StepAsync("poll-meets-another-writer", job, Script(poll: _ => Completed(Ok("869200000001"), Ok("869200000002"))), beforeOfferSave: () =>
            w.EditAsync(async db => await db.ChannelOffers.Where(x => x.TenantId == w.TenantId && x.VariantId == w.Variants[0]).ExecuteUpdateAsync(set => set.SetProperty(x => x.Version, x => x.Version + 1))), expectThrow: true);
        w.Clock.Advance(TimeSpan.FromSeconds(30));
        await w.StepAsync("poll-again", job, Script(poll: _ => Completed(Ok("869200000001"), Ok("869200000002"))));
        return w;
    }

    // A code the marketplace does not know: refused once the link is suspect, refused again (a send for that variant alone) it breaks.
    private async Task<World> UnknownCodeTwice(string scenario)
    {
        var w = await World.CreateAsync(fixture, scenario, "TRENDYOL", [StockDue(V1()), PriceDue(V2())], Stock, Price);
        var unknown = Refused("869200000002", "TRENDYOL_BARCODE_NOT_FOUND", "Ürün bulunamadı");
        var first = await w.QueueAsync(Automatic(), trigger: PriceStockSendTriggers.Automatic);
        await w.ChainAsync("refused-once", first, Script(poll: _ => Completed(Ok("869200000001"), unknown)));
        var second = await w.QueueAsync(new() { VariantId = w.Variants[1] }, trigger: PriceStockSendTriggers.PanelSend);
        await w.ChainAsync("refused-twice", second, Script(poll: _ => Completed(unknown)));
        return w;
    }

    // Özel Fiyat on (its own price), the panel price, an offer stored at 0 with a panel price and one without any price in force.
    private async Task<World> PriceSources(string scenario)
    {
        var w = await World.CreateAsync(fixture, scenario, "TRENDYOL",
        [
            V1(s => s with { Follows = false, PanelSale = 90m, PanelList = 100m }),
            V2(s => s with { Follows = null, PanelSale = 250m, PanelList = 280m }),
            new Spec("PS-3", "869200000003") with { List = 0m, Sale = 0m, PanelSale = 60m, PanelList = 70m },
            new Spec("PS-4", "869200000004") with { List = 0m, Sale = 0m }
        ], Stock, Price);
        var job = await w.QueueAsync(Automatic(), trigger: PriceStockSendTriggers.Automatic);
        await w.ChainAsync("send", job, Script(poll: n => n == 1 ? InProgress() : Completed(Ok("869200000001"), Ok("869200000002"), Ok("869200000003"), Ok("869200000004"))));
        return w;
    }

    private async Task<World> EarlyExits(string scenario)
    {
        var w = await World.CreateAsync(fixture, scenario, "TRENDYOL", [StockDue(V1()), PriceDue(V2())], Stock, Price);
        var job = await w.QueueAsync(Automatic(), trigger: PriceStockSendTriggers.Automatic);
        var port = Script();
        await w.StepAsync("payload-not-json", job, port, payloadOverride: "{ not json");
        await w.StepAsync("payload-incomplete", job, port, payloadOverride: "{}");
        string Payload(Func<PriceInventoryJobPayload, PriceInventoryJobPayload> change) => JsonSerializer.Serialize(change(JsonSerializer.Deserialize<PriceInventoryJobPayload>(w.PayloadOf(job))!));
        await w.StepAsync("other-connection", job, port, payloadOverride: Payload(p => p with { ConnectionId = Guid.CreateVersion7() }));
        await w.StepAsync("job-missing", job, port, payloadOverride: Payload(p => p with { JobId = Guid.CreateVersion7() }));
        await w.StepAsync("phase-unknown", job, port, payloadOverride: Payload(p => p with { Phase = "WAIT" }));
        await w.StepAsync("poll-without-operation", job, port, payloadOverride: Payload(p => p with { Phase = "POLL" }));
        await w.StepAsync("lowercase-phase-submits", job, port, payloadOverride: Payload(p => p with { Phase = "submit" }));
        return w;
    }

    // A scheduled full-reconciliation batch whose run is no longer running sends nothing at SUBMIT: cancelled, or paused.
    private async Task<World> FullBatchWithdrawn(string scenario)
    {
        var w = await World.CreateAsync(fixture, scenario, "TRENDYOL", [StockDue(V1()), PriceDue(V2())], Stock, Price);
        var variants = w.Variants.ToArray();
        async Task<Guid> Batch(string status, int cursor)
        {
            var runId = w.Run.NewId();
            w.Run.Known[runId] = $"run-{status}";
            var job = await w.QueueAsync(new() { Automatic = true, ResendVariantIds = variants, ResendPrice = true }, trigger: PriceStockSendTriggers.FullReconcile, batchKey: FullStockReconcilePolicy.BatchDedupKey(runId, cursor));
            await w.EditAsync(async db =>
            {
                db.FullStockReconcileRuns.Add(new FullStockReconcileRun { Id = runId, TenantId = w.TenantId, ConnectionId = w.ConnectionId, Status = status, Trigger = FullStockReconcilePolicy.ManualTrigger, RequestKey = $"golden-{status}", PlannedJson = "[]", PlannedCount = 2, UnitCount = 2, Cursor = cursor, BatchSize = 2, CurrentJobId = job, CurrentJobLines = 2, CreatedAt = Start, UpdatedAt = Start, Version = 1 });
                await Task.CompletedTask;
            });
            return job;
        }
        var cancelled = await Batch(FullStockReconcilePolicy.Cancelled, 0);
        await w.StepAsync("run-cancelled", cancelled, Script());
        var paused = await Batch(FullStockReconcilePolicy.Paused, 2);
        await w.StepAsync("run-paused", paused, Script());
        return w;
    }

    // Hepsiburada: a product waiting for its listing is named instead of a plain success, and the wait closes when the listing shows.
    private async Task<World> HepsiburadaListingPending(string scenario)
    {
        var w = await World.CreateAsync(fixture, scenario, "HEPSIBURADA", [StockDue(V1()), PriceDue(V2())], Stock, Price);
        var job = await w.QueueAsync(Automatic(), trigger: PriceStockSendTriggers.Automatic);
        await w.EditAsync(async db => await db.MarketplaceVariantLinks.Where(x => x.TenantId == w.TenantId).ExecuteUpdateAsync(set => set.SetProperty(x => x.HealthStatus, MarketplaceVariantLinkHealth.ListingPending)));
        await w.StepAsync("listing-pending", job, Script());
        await w.EditAsync(async db => await db.MarketplaceVariantLinks.Where(x => x.TenantId == w.TenantId).ExecuteUpdateAsync(set => set.SetProperty(x => x.HealthStatus, (string?)null)));
        await w.ChainAsync("listing-shown", job, Script(poll: n => n == 1 ? InProgress() : Completed()));
        return w;
    }

    // Hepsiburada's answer lists refused lines alone; a depot listing carries its price alone; an answer naming a line never sent is refused as a contract break; a failed upload leaves its lines unconfirmed.
    private async Task<World> HepsiburadaDepotAndContract(string scenario)
    {
        var w = await World.CreateAsync(fixture, scenario, "HEPSIBURADA", [StockDue(V1(s => s with { Depot = true, StockMark = 0, PriceMark = "OLD-PRICE-MARK", SentSale = 100m })), StockDue(V2())], Stock, Price);
        async Task Job(string label, Func<int, AdapterResult<RemoteOperationStatus>> poll)
        {
            await w.ClearMarksAsync();
            var job = await w.QueueAsync(Automatic(), trigger: PriceStockSendTriggers.Automatic);
            await w.ChainAsync(label, job, Script(poll: poll));
        }
        AdapterResult<RemoteOperationStatus> Status(RemoteOperationStatus status) => AdapterResult<RemoteOperationStatus>.Success(status);
        await Job("one-line-refused", n => n == 1 ? InProgress() : Completed(Refused("PS-2", "HEPSIBURADA_LISTING_REFUSED", "Fiyat sınırı aşıldı")));
        await Job("line-not-sent-named", _ => Completed(Ok("PS-9")));
        await Job("upload-failed-as-a-whole", _ => Status(new("batch-golden-1", "COMPLETED", [], UnlistedLinesUnconfirmed: true)));
        await Job("accepted", n => n == 1 ? InProgress() : Completed());
        return w;
    }

    // A Hepsiburada STAGE connection's manual upload is built from the imported offers and meets the write switches like a
    // PRODUCTION send (owner decision, 10 Dec 2026): refused without calling Hepsiburada while they are off, sent as before with them on.
    private async Task<World> HepsiburadaStageManual(string scenario, bool writesOn)
    {
        var w = await World.CreateWithAsync(fixture, scenario, "HEPSIBURADA", [V1(), V2()], [], writesOn: writesOn, environment: "STAGE");
        var job = await w.QueueStageAsync();
        await w.ChainAsync("stage-upload", job, Script(poll: n => n == 1 ? InProgress() : Completed()));
        return w;
    }

    private async Task<World> N11Automatic(string scenario)
    {
        var w = await World.CreateAsync(fixture, scenario, "N11", [StockDue(V1()), PriceDue(V2())], Stock, Price);
        var job = await w.QueueAsync(Automatic(), trigger: PriceStockSendTriggers.Automatic);
        await w.ChainAsync("send", job, Script(poll: n => n == 1 ? InProgress() : Completed(Ok("869200000001"), Refused("869200000002", "N11_PRICE_LIMIT", "Fiyat sınırı"))));
        return w;
    }

    // Pazarama sends price and stock as two requests: one barcode's price is refused while its stock is taken.
    private async Task<World> PazaramaPartial(string scenario)
    {
        var w = await World.CreateAsync(fixture, scenario, "PAZARAMA", [StockDue(V1()), PriceDue(V2())], Stock, Price);
        var job = await w.QueueAsync(Automatic(), trigger: PriceStockSendTriggers.Automatic);
        await w.ChainAsync("send", job, Script(
            push: _ => AdapterResult<RemoteOperationRef>.Success(new("p:id-p:2|s:id-s:2", "PRICE_INVENTORY", Start.AddMinutes(1))),
            poll: _ => Completed(Ok("869200000001"), new RemoteOperationLine("869200000002", false, null, PazaramaBatchMapper.PriceRejected, false, "Fiyat reddedildi"))));
        return w;
    }

    private async Task<World> PttAvmWhole(string scenario)
    {
        var w = await World.CreateAsync(fixture, scenario, "PTTAVM", [StockDue(V1()), PriceDue(V2())], Stock, Price, Manual);
        var job = await w.QueueAsync(Automatic(), trigger: PriceStockSendTriggers.Automatic, edit: payload => payload with { PttAvmPartialAllowed = [] });
        await w.ChainAsync("automatic", job, Script(poll: n => n == 1 ? InProgress() : Completed(Ok("PS-MODEL"))));
        // The marks cleared (a reset), a user's send goes by the MANUAL_WRITE switch; with it off nothing is sent.
        await w.ClearMarksAsync();
        var manual = await w.QueueAsync(new() { ProductId = w.ProductId }, trigger: PriceStockSendTriggers.PanelSend, edit: payload => payload with { PttAvmPartialAllowed = [] });
        await w.ChainAsync("manual", manual, Script(poll: n => n == 1 ? InProgress() : Completed(Ok("PS-MODEL"))));
        await w.ClearMarksAsync();
        var refused = await w.QueueAsync(new() { ProductId = w.ProductId }, trigger: PriceStockSendTriggers.PanelSend, edit: payload => payload with { PttAvmPartialAllowed = [] });
        await w.StepAsync("manual-switch-off", refused, Script(), setup: () => w.EditAsync(async db => await db.ConnectionSyncPolicies.Where(x => x.TenantId == w.TenantId && x.ResourceType == Manual).ExecuteUpdateAsync(set => set.SetProperty(x => x.Enabled, false))));
        return w;
    }

    private async Task<World> ShopifyAutomatic(string scenario)
    {
        var w = await World.CreateAsync(fixture, scenario, "SHOPIFY", [StockDue(V1()), PriceDue(V2())], Stock, Price);
        var job = await w.QueueAsync(Automatic(), trigger: PriceStockSendTriggers.Automatic);
        await w.ChainAsync("send", job, Script(poll: n => n == 1 ? InProgress() : Completed(Ok("869200000001"), Ok("869200000002"))));
        return w;
    }

    // Shopify wrote the stock and refused the price (SHOPIFY_STOCK_ONLY_APPLIED) on every line the job carried: the stock marks move on, the
    // price marks stay, and the job's result says the stock went through and the price was refused, not that every line was refused.
    private async Task<World> ShopifyStockOnlyApplied(string scenario, bool bothLines)
    {
        static Spec PriceAndStockDue(Spec spec) => Confirmed(spec) with { StockMark = spec.Projection - 1, SentQuantity = spec.Available - 2, PriceMark = "OLD-PRICE-MARK", SentSale = spec.Sale - 20, SentList = spec.List - 20 };
        var w = await World.CreateAsync(fixture, scenario, "SHOPIFY", bothLines ? [PriceAndStockDue(V1()), PriceAndStockDue(V2())] : [PriceAndStockDue(V1())], Stock, Price);
        var job = await w.QueueAsync(Automatic(), trigger: PriceStockSendTriggers.Automatic);
        RemoteOperationLine[] answer = bothLines
            ? [Refused("869200000001", PriceStockService.StockOnlyAppliedCode, "Price must be greater than 0"), Refused("869200000002", PriceStockService.StockOnlyAppliedCode, "Price must be greater than 0")]
            : [Refused("869200000001", PriceStockService.StockOnlyAppliedCode, "Price must be greater than 0")];
        await w.ChainAsync("send", job, Script(poll: n => n == 1 ? InProgress() : Completed(answer)));
        return w;
    }

    // Shopify wrote the price and did not get to the stock (SHOPIFY_PRICE_ONLY_APPLIED) on the only line of the job.
    private async Task<World> ShopifyPriceOnlyApplied(string scenario)
    {
        var w = await World.CreateAsync(fixture, scenario, "SHOPIFY", [Confirmed(V1()) with { StockMark = 0, SentQuantity = 3, PriceMark = "OLD-PRICE-MARK", SentSale = 100, SentList = 130 }], Stock, Price);
        var job = await w.QueueAsync(Automatic(), trigger: PriceStockSendTriggers.Automatic);
        await w.ChainAsync("send", job, Script(poll: n => n == 1 ? InProgress() : Completed(Refused("869200000001", PriceStockService.PriceOnlyAppliedCode, retryable: true))));
        return w;
    }

    private const string Manual = MarketplaceExternalWritePolicies.Manual;

    // ---- scripted marketplace answers ----

    private static RemoteOperationLine Ok(string key) => new(key, true, null, null, false);

    private static RemoteOperationLine Refused(string key, string code, string? status = null, IReadOnlyList<string>? reasons = null, bool retryable = false) => new(key, false, null, code, retryable, status, reasons);

    private static AdapterResult<RemoteOperationStatus> InProgress() => AdapterResult<RemoteOperationStatus>.Success(new("batch-golden-1", "IN_PROGRESS", []));

    private static AdapterResult<RemoteOperationStatus> Completed(params RemoteOperationLine[] lines) => AdapterResult<RemoteOperationStatus>.Success(new("batch-golden-1", "COMPLETED", lines));

    private static AdapterResult<RemoteOperationRef> Submitted() => AdapterResult<RemoteOperationRef>.Success(new("batch-golden-1", "PRICE_INVENTORY", Start.AddMinutes(1)));

    // A marketplace that takes the request (or answers as scripted by the call's number) and answers the poll as scripted.
    private static GoldenMarketplace Script(Func<int, AdapterResult<RemoteOperationRef>>? push = null, Func<int, AdapterResult<RemoteOperationStatus>>? poll = null)
    {
        var port = new GoldenMarketplace();
        int pushes = 0, polls = 0;
        port.Answers["inventory.Push"] = _ => (push ?? (_ => Submitted()))(++pushes);
        port.Answers["products.GetOperation"] = _ => (poll ?? (_ => Completed()))(++polls);
        return port;
    }

    // ---- the store, the job and the runs ----

    private sealed class World
    {
        private PostgreSqlTenantIsolationFixture fixture = null!;
        private string scenario = null!;
        public GoldenRun Run = null!;
        public string Platform = null!;
        public Guid TenantId => Run.Tenant.Id;
        public Guid ConnectionId => Run.Connection.Id;
        public Guid ProductId;
        public List<Guid> Variants { get; } = [];
        public ReadCountingClock Clock { get; } = new(Start);

        public static Task<World> CreateAsync(PostgreSqlTenantIsolationFixture fixture, string scenario, string platform, Spec[] specs, params string[] policies) =>
            CreateWithAsync(fixture, scenario, platform, specs, policies, writesOn: true);

        public static async Task<World> CreateWithAsync(PostgreSqlTenantIsolationFixture fixture, string scenario, string platform, Spec[] specs, string[] policies, bool writesOn, string environment = "PRODUCTION")
        {
            var w = new World { fixture = fixture, scenario = scenario, Platform = platform, Run = new GoldenRun(fixture, platform) { ConnectionSettingsJson = writesOn ? WritesOn : null, Environment = environment } };
            w.Run.Settings["FeatureFlags:ExternalWrites"] = "true";
            await w.Run.SeedAsync(db =>
            {
                var product = new Product { Id = w.Run.NewId(), TenantId = w.TenantId, Title = "Fiyat stok ürünü", Description = "golden", VatRate = platform == "PTTAVM" ? 20m : null, VatInclusion = platform == "PTTAVM" ? "INCLUDED" : null, Status = ProductStatus.Active, CreatedAt = Start, UpdatedAt = Start };
                w.ProductId = product.Id;
                w.Run.Known[product.Id] = "product";
                db.Products.Add(product);
                // PTT AVM prices a product by the product code its import linked.
                if (platform == "PTTAVM")
                {
                    var productLink = new MarketplaceProductLink { Id = w.Run.NewId(), TenantId = w.TenantId, ConnectionId = w.ConnectionId, ProductId = product.Id, ExternalId = "PS-MODEL", ExternalCode = "PS-MODEL" };
                    w.Run.Known[productLink.Id] = "product-link";
                    db.MarketplaceProductLinks.Add(productLink);
                }
                foreach (var spec in specs)
                {
                    var variant = new ProductVariant { Id = w.Run.NewId(), TenantId = w.TenantId, ProductId = product.Id, Sku = spec.Sku, SkuNormalized = spec.Sku, Barcode = spec.Barcode, BarcodeNormalized = spec.Barcode, ModelCode = "PS-MODEL", OptionSignature = $"Renk=Siyah|Beden={spec.Sku[^1]}", DefaultSalePrice = spec.PanelSale, DefaultListPrice = spec.PanelList, CreatedAt = Start, UpdatedAt = Start };
                    w.Run.Known[variant.Id] = $"variant-{spec.Sku}";
                    w.Variants.Add(variant.Id);
                    db.ProductVariants.Add(variant);
                    var inventory = new InventoryItem { Id = w.Run.NewId(), TenantId = w.TenantId, VariantId = variant.Id, LocationCode = "MAIN", OnHand = spec.Available, Available = spec.Available, ProjectionVersion = spec.Projection };
                    var offer = new ChannelOffer { Id = w.Run.NewId(), TenantId = w.TenantId, ConnectionId = w.ConnectionId, VariantId = variant.Id, ListPrice = spec.List, SalePrice = spec.Sale, Currency = "TRY", VatRate = 20m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE", FollowsPanelPrice = spec.Follows };
                    offer.LastPriceHash = spec.PriceMark == "current" ? PriceInventoryComposer.CurrentPriceHash(platform, offer) : spec.PriceMark;
                    offer.LastStockProjectionVersion = spec.StockMark;
                    (offer.LastSentCode, offer.LastSentQuantity, offer.LastSentSalePrice, offer.LastSentListPrice) = (spec.SentCode, spec.SentQuantity, spec.SentSale, spec.SentList);
                    if (spec.SentCode is not null) offer.LastSentAt = Start.AddHours(-1);
                    var externalId = platform switch { "HEPSIBURADA" => $"HBV0000{spec.Sku[^1]}GOLDEN", "SHOPIFY" => $"gid://shopify/ProductVariant/7000{spec.Sku[^1]}", _ => spec.Barcode };
                    var link = new MarketplaceVariantLink { Id = w.Run.NewId(), TenantId = w.TenantId, ConnectionId = w.ConnectionId, VariantId = variant.Id, ExternalId = externalId, ExternalBarcode = spec.Barcode, ExternalSku = spec.Sku, HealthStatus = spec.Health, FulfilledByMarketplace = spec.Depot, Version = 1 };
                    w.Run.Known[inventory.Id] = $"inventory-{spec.Sku}";
                    w.Run.Known[offer.Id] = $"offer-{spec.Sku}";
                    w.Run.Known[link.Id] = $"link-{spec.Sku}";
                    db.InventoryItems.Add(inventory);
                    db.ChannelOffers.Add(offer);
                    db.MarketplaceVariantLinks.Add(link);
                }
                foreach (var policy in policies)
                {
                    var row = new ConnectionSyncPolicy { Id = w.Run.NewId(), TenantId = w.TenantId, ConnectionId = w.ConnectionId, ResourceType = policy, IntervalSeconds = 0, Enabled = true, UserDefined = true };
                    w.Run.Known[row.Id] = $"policy-{policy}";
                    db.ConnectionSyncPolicies.Add(row);
                }
            });
            return w;
        }

        private AppDbContext Context(params IInterceptor[] interceptors) =>
            TestDb.New(PostgreSqlTenantIsolationFixture.WithServices(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")).AddInterceptors(interceptors).Options), new FrozenClock(Start));

        public async Task EditAsync(Func<AppDbContext, Task> change)
        {
            await using var db = Context();
            await change(db);
            await db.SaveChangesAsync();
        }

        public Task AddPolicyAsync(string policy) => EditAsync(db =>
        {
            var row = new ConnectionSyncPolicy { Id = Run.NewId(), TenantId = TenantId, ConnectionId = ConnectionId, ResourceType = policy, IntervalSeconds = 0, Enabled = true, UserDefined = true };
            Run.Known[row.Id] = $"policy-{policy}";
            db.ConnectionSyncPolicies.Add(row);
            return Task.CompletedTask;
        });

        // A reset: no offer's marks name anything, so every offer is due again.
        public Task ClearMarksAsync() => EditAsync(async db =>
        {
            await db.ChannelOffers.Where(x => x.TenantId == TenantId).ExecuteUpdateAsync(set => set.SetProperty(x => x.LastPriceHash, (string?)null).SetProperty(x => x.LastStockProjectionVersion, (long?)null).SetProperty(x => x.Version, x => x.Version + 1));
        });

        public Task SetAttemptsAsync(Guid jobId, int attempts) => EditAsync(async db => await db.IntegrationJobs.Where(x => x.Id == jobId).ExecuteUpdateAsync(set => set.SetProperty(x => x.AttemptCount, attempts)));

        public string PayloadOf(Guid jobId)
        {
            using var db = Context();
            return db.IntegrationJobs.AsNoTracking().Where(x => x.Id == jobId).Select(x => x.PayloadJson).Single();
        }

        public Task EditPayloadAsync(Guid jobId, Func<PriceInventoryJobPayload, PriceInventoryJobPayload> change) => EditAsync(async db =>
        {
            var job = await db.IntegrationJobs.SingleAsync(x => x.Id == jobId);
            job.PayloadJson = JsonSerializer.Serialize(change(JsonSerializer.Deserialize<PriceInventoryJobPayload>(job.PayloadJson)!));
        });

        // The job a send queues: its payload built by the panel's own composer, as the queueing paths build it.
        public async Task<Guid> QueueAsync(PriceInventoryBuildOptions build, string? trigger = null, Func<PriceInventoryJobPayload, PriceInventoryJobPayload>? edit = null, int attempt = 1, int maxAttempts = 5, string? batchKey = null)
        {
            var jobId = Run.NewId();
            Run.Known[jobId] = $"job-{Run.Known.Values.Count(name => name.StartsWith("job", StringComparison.Ordinal)) + 1}";
            await using var db = Context();
            // With a platform deciding from the model (F2; any platform since slice 3) the queued draft is built as the automatic dispatch builds it: a send decision.
            var decisions = OfferWriteModel.Of(db).DecidesFromModel(Platform) ? new OfferWriteObservations() : null;
            var draft = await new PriceInventoryComposer(db, decisions).BuildAsync(TenantId, ConnectionId, build, CancellationToken.None);
            Assert.True(draft.Succeeded, draft.Error?.Code);
            var payload = new PriceInventoryJobPayload(jobId, ConnectionId, "SUBMIT", draft.Value!.PayloadHash, draft.Value.PayloadJson, draft.Value.Lines, null, null, VariantId: build.VariantId, ProductId: build.ProductId,
                Manual: !build.Automatic, Automatic: build.Automatic, Trigger: trigger, HoldPrice: build.HoldPrice, HoldStock: build.HoldStock, ResendVariantIds: build.ResendVariantIds?.ToList(), ResendRideAlong: build.ResendRideAlong,
                ResendPrice: build.ResendPrice, PriceHeldVariantIds: build.PriceHeldVariantIds?.ToList(), PttAvmPartial: draft.Value.PttAvmPartial, PttAvmPartialAllowed: build.PttAvmPartialAllowed?.ToList(), HoldFirstPrices: build.HoldFirstPrices, ResendFulfilledPrice: build.ResendFulfilledPrice);
            payload = edit?.Invoke(payload) ?? payload;
            var json = JsonSerializer.Serialize(payload);
            db.IntegrationJobs.Add(new IntegrationJob
            {
                Id = jobId,
                TenantId = TenantId,
                ConnectionId = ConnectionId,
                JobType = MarketplaceJobTypes.PriceInventorySync,
                PayloadJson = json,
                PayloadVersion = 1,
                PayloadHash = "h",
                JobDedupKey = batchKey ?? $"golden-pi:{jobId:N}",
                EffectIdempotencyKey = $"price-inventory:{jobId:N}",
                Status = JobStatus.Leased,
                AvailableAt = Start,
                CorrelationId = "golden",
                CreatedAt = Start,
                Version = 1,
                AttemptCount = attempt,
                MaxAttempts = maxAttempts,
                TriggerType = build.Automatic ? "system" : "user"
            }.Stamped());
            await db.SaveChangesAsync();
            return jobId;
        }

        // The Hepsiburada STAGE upload as a user sends it: built from the imported offers.
        public async Task<Guid> QueueStageAsync()
        {
            var jobId = Run.NewId();
            Run.Known[jobId] = "job-1";
            await using var db = Context();
            var draft = await new PriceInventoryComposer(db).BuildHepsiburadaStageAsync(TenantId, ConnectionId, CancellationToken.None);
            Assert.True(draft.Succeeded, draft.Error?.Code);
            var payload = new PriceInventoryJobPayload(jobId, ConnectionId, "SUBMIT", draft.Value!.PayloadHash, draft.Value.PayloadJson, draft.Value.Lines, null, null, Manual: true, Trigger: PriceStockSendTriggers.PanelSend);
            db.IntegrationJobs.Add(new IntegrationJob
            {
                Id = jobId,
                TenantId = TenantId,
                ConnectionId = ConnectionId,
                JobType = MarketplaceJobTypes.PriceInventorySync,
                PayloadJson = JsonSerializer.Serialize(payload),
                PayloadVersion = 1,
                PayloadHash = "h",
                JobDedupKey = $"golden-pi:{jobId:N}",
                EffectIdempotencyKey = $"price-inventory:{jobId:N}",
                Status = JobStatus.Leased,
                AvailableAt = Start,
                CorrelationId = "golden",
                CreatedAt = Start,
                Version = 1,
                TriggerType = "user"
            }.Stamped());
            await db.SaveChangesAsync();
            return jobId;
        }

        private MarketplaceJobProcessor Processor(AppDbContext db, GoldenMarketplace port) =>
            new(db, port, port, port, port, port, port, port, port, null!, port, new ConfigurationBuilder().AddInMemoryCollection(Run.Settings).Build(), Clock);

        // One run of the job through the processor with the payload its last run left on it (or the one given), recorded with its
        // result, its marketplace calls, what each SaveChanges held and how often the clock was read. beforeOfferSave runs once,
        // just before the first save that holds a changed offer (another writer's change at the worst moment).
        public async Task StepAsync(string label, Guid jobId, GoldenMarketplace port, Func<Task>? beforeOfferSave = null, bool expectThrow = false, string? payloadOverride = null, Func<Task>? setup = null)
        {
            if (setup is not null) await setup();
            var payloadJson = payloadOverride ?? PayloadOf(jobId);
            var trace = new SaveTrace(beforeOfferSave);
            var interceptors = new List<IInterceptor> { trace };
            ExtraInterceptors(interceptors, $"{scenario}/{label}");
            await using var db = Context([.. interceptors]);
            var reads = Clock.Reads;
            JobExecutionResult? result = null;
            string? thrown = null;
            try
            {
                result = await Processor(db, port).ProcessAsync(TenantId, ConnectionId, MarketplaceJobTypes.PriceInventorySync, payloadJson, $"rjg-{label}", CancellationToken.None, jobId);
            }
            catch (Exception exception) when (expectThrow)
            {
                thrown = exception.GetType().Name;
            }
            Assert.True(expectThrow == (thrown is not null), $"{label}: thrown={thrown}");
            Run.Runs.Add(new { Step = $"{Run.Runs.Count + 1}. {label}", Result = result, Thrown = thrown, Calls = port.Calls.ToList(), Saves = trace.Saves, ClockReads = Clock.Reads - reads });
            port.Calls.Clear();
        }

        // The same job run again by the queue, each time with the payload its last run left on it, until it ends.
        public async Task ChainAsync(string label, Guid jobId, GoldenMarketplace port, int runs = 6)
        {
            for (var index = 0; index < runs; index++)
            {
                if (index > 0) Clock.Advance(TimeSpan.FromSeconds(30));
                var before = Run.Runs.Count;
                await StepAsync($"{label}-{index}", jobId, port);
                if (((dynamic)Run.Runs[before]).Result is JobExecutionResult { Kind: not JobCompletionKind.Retry }) break;
            }
        }

        // mirrorOn: the polled answer's save runs in an explicit transaction (the mirror's), which is the only thing its golden
        // line may say differently; every other line, call and row is compared as it is.
        public async Task MatchesAsync(string golden, bool mirrorOn = false)
        {
            if (mirrorOn)
                foreach (dynamic run in Run.Runs)
                {
                    var saves = (List<string>)run.Saves;
                    for (var index = 0; index < saves.Count; index++)
                        if (saves[index].StartsWith("transaction: ", StringComparison.Ordinal) && saves[index].Contains("PriceStockSendLog", StringComparison.Ordinal))
                            saves[index] = "no-" + saves[index];
                }
            await using var check = fixture.CreateContext();
            JobGolden.Matches(golden, new { Runs = Run.Runs, Tables = await JobGolden.TablesAsync(check, TenantId, Run.Known) }, Run.Known);
        }
    }

    // One second later at every reading (as the goldens' clock does), counted, so a refactor that reads the clock a time more or less shows.
    private sealed class ReadCountingClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;
        public int Reads { get; private set; }
        public void Advance(TimeSpan by) => now += by;

        public override DateTimeOffset GetUtcNow()
        {
            Reads++;
            return now += TimeSpan.FromSeconds(1);
        }
    }

    // What each SaveChanges held, and whether it ran inside a transaction; once, just before the first save that holds a changed offer, a change from another writer.
    private sealed class SaveTrace(Func<Task>? beforeOfferSave) : SaveChangesInterceptor
    {
        private bool done;
        public List<string> Saves { get; } = [];

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var db = eventData.Context!;
            var states = db.ChangeTracker.Entries().Where(x => x.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
                .GroupBy(x => $"{x.State} {x.Metadata.ClrType.Name}").OrderBy(group => group.Key, StringComparer.Ordinal).Select(group => $"{group.Key} x{group.Count()}").ToList();
            Saves.Add($"{(db.Database.CurrentTransaction is null ? "no-transaction" : "transaction")}: {string.Join(", ", states)}");
            if (!done && beforeOfferSave is not null && states.Any(state => state.StartsWith("Modified ChannelOffer ", StringComparison.Ordinal)))
            {
                done = true;
                await beforeOfferSave();
            }
            return result;
        }
    }
}
