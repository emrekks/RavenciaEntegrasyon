using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The offer write model's writer (plan of 5 Dec 2026; the shadow of phase F0) on PostgreSQL: what it writes from a build's desired
// values and a job's send log rows, the model's own answer (OfferWriteDecision) and its decision counters, the baseline and the
// nightly observation, the seeding pass, the cascade with raw offer deletes, and that it never writes the offer itself. Since the
// ARC-001 exit (20 Dec 2026) no measurement row is written: what the rows used to show is held here by the model's state. That it
// cannot change or fail a job is pinned by the price/stock goldens run with a failing shadow (PriceStockJobGoldenPostgreSqlTests).
[Collection("postgres-integration")]
public sealed partial class OfferWriteShadowPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Barcode = "8690000000771";
    private static readonly OfferWriteModel Shadow = new(true, null, TimeSpan.FromSeconds(10));

    private sealed record Seeded(Guid TenantId, Guid ConnectionId, Guid ProductId, Guid VariantId, Guid OfferId);

    // A Trendyol offer of 120 TL whose 5 pieces Trendyol confirmed for the barcode (marks current, projection 3).
    private async Task<Seeded> SeedAsync(decimal available = 5m, decimal? lastSentQuantity = 5m, bool marksCurrent = true)
    {
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"ows-{Guid.NewGuid():N}"[..20], DisplayName = "offer write shadow", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "PRODUCTION", DisplayName = "Trendyol", ExternalStoreId = "store-ows", Status = "ACTIVE", ApiVersion = "V1" };
        var product = new Product { Id = Guid.CreateVersion7(), TenantId = tenant.Id, Title = "Gölge ürünü", Description = "test", Status = ProductStatus.Active, CreatedAt = now, UpdatedAt = now };
        var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ProductId = product.Id, Sku = "OWS-1", SkuNormalized = "OWS-1", Barcode = Barcode, BarcodeNormalized = Barcode, OptionSignature = "Beden=M", CreatedAt = now, UpdatedAt = now };
        var inventory = new InventoryItem { Id = Guid.CreateVersion7(), TenantId = tenant.Id, VariantId = variant.Id, LocationCode = "MAIN", OnHand = available, Available = available, ProjectionVersion = 3 };
        var offer = new ChannelOffer
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = connection.Id,
            VariantId = variant.Id,
            ListPrice = 150m,
            SalePrice = 120m,
            Currency = "TRY",
            VatRate = 20m,
            VatInclusion = "INCLUDED",
            RoundingMode = "HALF_EVEN",
            Status = "ACTIVE",
            LastSentCode = lastSentQuantity is null ? null : Barcode,
            LastSentQuantity = lastSentQuantity,
            LastSentSalePrice = lastSentQuantity is null ? null : 120m,
            LastSentListPrice = lastSentQuantity is null ? null : 150m,
            LastSentAt = lastSentQuantity is null ? null : now
        };
        if (marksCurrent)
        {
            offer.LastStockProjectionVersion = 3;
            offer.LastPriceHash = PriceInventoryComposer.CurrentPriceHash("TRENDYOL", offer);
        }
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.PlatformConnections.Add(connection);
        db.Products.Add(product);
        db.ProductVariants.Add(variant);
        db.InventoryItems.Add(inventory);
        db.ChannelOffers.Add(offer);
        db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, VariantId = variant.Id, ExternalId = Barcode, ExternalBarcode = Barcode, Version = 1 });
        await db.SaveChangesAsync();
        return new(tenant.Id, connection.Id, product.Id, variant.Id, offer.Id);
    }

    // One build's observation of the offer as the composer makes it, with the pipeline's decision.
    private async Task<OfferWriteObservations> ObserveAsync(Seeded seed, bool decision, Action<OfferWriteObservations, ChannelOffer>? decide = null, string code = Barcode)
    {
        await using var db = fixture.CreateContext();
        var offer = await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.Id == seed.OfferId);
        var variant = await db.ProductVariants.AsNoTracking().SingleAsync(x => x.Id == seed.VariantId);
        var inventory = await db.InventoryItems.AsNoTracking().SingleAsync(x => x.VariantId == seed.VariantId);
        var cards = await PriceInventoryComposer.CardPanelPricesAsync(db, seed.TenantId, [seed.ProductId], CancellationToken.None);
        var observations = new OfferWriteObservations();
        observations.Begin(seed.TenantId, seed.ConnectionId, "TRENDYOL", decision);
        var desired = OfferDesiredValues.Standard("TRENDYOL", offer, variant, cards, inventory, null);
        observations.Desired(offer, code, desired, inventory.ProjectionVersion, PriceInventoryComposer.StandardPriceHash(offer));
        if (decide is not null) decide(observations, offer);
        else observations.Decided([], []);
        return observations;
    }

    private async Task<OfferWriteState> StateAsync(Seeded seed)
    {
        await using var db = fixture.CreateContext();
        return await db.OfferWriteStates.AsNoTracking().SingleAsync(x => x.OfferId == seed.OfferId);
    }

    // The model's own answer for the offer as its row stands (what a build deciding from the model asks): whether each lane is due,
    // and each lane's reason (OfferWriteDecision.LaneReason: VALUE_EQUALS_LEGACY, IN_FLIGHT_OTHER_VALUE, UNTRUSTED_UNKNOWN, …).
    private async Task<(bool StockDue, bool PriceDue, string StockReason, string PriceReason)> ModelAnswerAsync(Seeded seed)
    {
        var state = await StateAsync(seed);
        var (stock, price, code) = (OfferWriteModel.StockLane(state), OfferWriteModel.PriceLane(state), state.Code ?? "");
        var due = OfferWriteDecision.Model(stock, price, state.Code);
        return (due.Stock, due.Price, OfferWriteDecision.LaneReason(stock, code), OfferWriteDecision.LaneReason(price, code));
    }

    private async Task<(long Version, string? Hash, long? Stock, decimal? Sent)> OfferAsync(Seeded seed)
    {
        await using var db = fixture.CreateContext();
        return await db.ChannelOffers.AsNoTracking().Where(x => x.Id == seed.OfferId).Select(x => new ValueTuple<long, string?, long?, decimal?>(x.Version, x.LastPriceHash, x.LastStockProjectionVersion, x.LastSentQuantity)).SingleAsync();
    }

    private async Task SetAvailableAsync(Seeded seed, decimal available, long projectionVersion)
    {
        await using var db = fixture.CreateContext();
        await db.InventoryItems.Where(x => x.VariantId == seed.VariantId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Available, available).SetProperty(x => x.OnHand, available).SetProperty(x => x.ProjectionVersion, projectionVersion));
    }

    private async Task<Guid> SendLogAsync(Seeded seed, Guid jobId, decimal? quantity, decimal? sale, string result, string? errorCode = null)
    {
        var id = Guid.CreateVersion7();
        await using var db = fixture.CreateContext();
        db.PriceStockSendLogs.Add(new PriceStockSendLog { Id = id, TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, PlatformCode = "TRENDYOL", JobId = jobId, VariantId = seed.VariantId, OfferId = seed.OfferId, Barcode = Barcode, NewQuantity = quantity, NewSalePrice = sale, NewListPrice = sale is null ? null : 150m, Currency = "TRY", Trigger = "STOCK_CHANGE", Result = result, ErrorCode = errorCode, CreatedAt = fixture.Now, CompletedAt = result == PriceStockSendResults.Submitted ? null : fixture.Now });
        await db.SaveChangesAsync();
        return id;
    }

    private async Task SettleSendLogAsync(Guid rowId, string result, string? errorCode = null)
    {
        await using var db = fixture.CreateContext();
        await db.PriceStockSendLogs.Where(x => x.Id == rowId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Result, result).SetProperty(x => x.ErrorCode, errorCode).SetProperty(x => x.CompletedAt, fixture.Now));
    }

    private async Task RecordDesiredAsync(OfferWriteObservations observations)
    {
        await using var db = fixture.CreateContext();
        await Shadow.RecordDesiredAsync(db, observations, CancellationToken.None);
    }

    private async Task RecordJobAsync(Seeded seed, Guid jobId)
    {
        await using var db = fixture.CreateContext();
        await Shadow.RecordJobAsync(db, seed.TenantId, seed.ConnectionId, jobId, CancellationToken.None);
    }

    [PostgreSqlFact]
    public async Task DesiredValuesAreSeededFromThePipelinesRecordAndMoveOnlyWithTheirValue()
    {
        var seed = await SeedAsync();
        var offerBefore = await OfferAsync(seed);
        var failures = Shadow.Failures;
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        var state = await StateAsync(seed);
        Assert.Equal((5m, 1L, OfferConfirmedStates.Legacy, 5m, Barcode), (state.StockDesired!.Value, state.StockDesiredVersion, state.StockConfirmedState, state.StockConfirmed!.Value, state.StockConfirmedCode));
        Assert.Equal((120m, 150m, OfferConfirmedStates.Legacy), (state.PriceDesiredSale!.Value, state.PriceDesiredList!.Value, state.PriceConfirmedState));
        Assert.False(state.NeedsSend);
        Assert.Equal(Barcode, state.Code);
        // The same values again: no write (the row's version stays).
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        Assert.Equal(state.Version, (await StateAsync(seed)).Version);
        // A new value is a new version and due; a projection bump keeping it is no new version.
        await SetAvailableAsync(seed, 6m, 4);
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        state = await StateAsync(seed);
        Assert.Equal((6m, 2L, true), (state.StockDesired!.Value, state.StockDesiredVersion, state.NeedsSend));
        await SetAvailableAsync(seed, 6m, 5);
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        Assert.Equal(2L, (await StateAsync(seed)).StockDesiredVersion);
        // The shadow never writes the offer (its Version, marks and confirmed values stay).
        Assert.Equal(offerBefore, await OfferAsync(seed));
        Assert.Equal(failures, Shadow.Failures);
    }

    // FS-1's trace at seeding: the marks say sent while the value last confirmed (LastSent*) is not the desired one. The lane keeps
    // the LEGACY value it was given and is due for its own reason (VALUE_DIFFERS), whatever the marks say; the price is not.
    [PostgreSqlFact]
    public async Task MarksCurrentWithNothingConfirmedIsTheBaselineAndAnUnequalConfirmationIsDue()
    {
        var baseline = await SeedAsync(lastSentQuantity: null);
        await RecordDesiredAsync(await ObserveAsync(baseline, decision: false));
        var state = await StateAsync(baseline);
        Assert.Equal((1L, 1L, OfferConfirmedStates.None, false), (state.StockSuppressedThrough!.Value, state.PriceSuppressedThrough!.Value, state.StockConfirmedState, state.NeedsSend));
        Assert.Equal((false, false, "BASELINE", "BASELINE"), await ModelAnswerAsync(baseline));

        var mismatch = await SeedAsync(available: 7m);
        await RecordDesiredAsync(await ObserveAsync(mismatch, decision: false));
        state = await StateAsync(mismatch);
        Assert.Equal((7m, 5m, OfferConfirmedStates.Legacy, 0L, true), (state.StockDesired!.Value, state.StockConfirmed!.Value, state.StockConfirmedState, state.StockConfirmedVersion!.Value, state.NeedsSend));
        Assert.Equal((true, false, "VALUE_DIFFERS", "VALUE_EQUALS_LEGACY"), await ModelAnswerAsync(mismatch));
    }

    [PostgreSqlFact]
    public async Task AJobsSendLogFoldsIntoTheLanesAndTheOfferCanStillBeSaved()
    {
        var seed = await SeedAsync();
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        await SetAvailableAsync(seed, 6m, 4);
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        // The panel holds the offer for an edit while the shadow writes.
        await using var panel = fixture.CreateContext();
        var edited = await panel.ChannelOffers.SingleAsync(x => x.Id == seed.OfferId);

        var job = Guid.CreateVersion7();
        var row = await SendLogAsync(seed, job, 6m, 120m, PriceStockSendResults.Submitted);
        await RecordJobAsync(seed, job);
        var state = await StateAsync(seed);
        Assert.Equal((job, 2L, 6m, OfferInFlightPhases.Submitted), (state.StockInFlightJobId!.Value, state.StockInFlightVersion!.Value, state.StockInFlightValue!.Value, state.StockInFlightPhase));
        Assert.False(state.NeedsSend);
        await using (var db = fixture.CreateContext())
            Assert.Equal((2L, 1L), await db.PriceStockSendLogs.Where(x => x.Id == row).Select(x => new ValueTuple<long, long>(x.StockDesiredVersion!.Value, x.PriceDesiredVersion!.Value)).SingleAsync());

        await SettleSendLogAsync(row, PriceStockSendResults.Applied);
        await RecordJobAsync(seed, job);
        state = await StateAsync(seed);
        Assert.Null(state.StockInFlightJobId);
        Assert.Equal((6m, OfferConfirmedStates.Confirmed, 2L, false), (state.StockConfirmed!.Value, state.StockConfirmedState, state.StockConfirmedVersion!.Value, state.NeedsSend));

        // A separate table: the panel's save of the offer meets no concurrency conflict.
        edited.SafetyStock = 1m;
        edited.Version++;
        await panel.SaveChangesAsync();
    }

    [PostgreSqlFact]
    public async Task TheFs1TraceKeepsTheLaneDueAndAnUncertainResultAfterItToo()
    {
        // C=5; 6 goes with J2; an order makes it 5 again and the pipeline settles 5 without a request (FS-1).
        var seed = await SeedAsync();
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        await SetAvailableAsync(seed, 6m, 4);
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        var j2 = Guid.CreateVersion7();
        var row = await SendLogAsync(seed, j2, 6m, null, PriceStockSendResults.Submitted);
        await RecordJobAsync(seed, j2);
        await SetAvailableAsync(seed, 5m, 5);
        await using (var db = fixture.CreateContext())
            await db.ChannelOffers.Where(x => x.Id == seed.OfferId).ExecuteUpdateAsync(set => set.SetProperty(x => x.LastStockProjectionVersion, 5L));
        OfferWriteObservations Settled(OfferWriteObservations observations, ChannelOffer offer)
        {
            observations.Decided([], [offer.Id]);
            return observations;
        }
        await RecordDesiredAsync(await ObserveAsync(seed, decision: true, (observations, offer) => Settled(observations, offer)));
        var settled = await StateAsync(seed);
        await RecordDesiredAsync(await ObserveAsync(seed, decision: true, (observations, offer) => Settled(observations, offer)));
        // The settle moved nothing of the model: 5 is wanted (version 3), 6 is still on its way with J2, so the lane stays due
        // (another value in flight, never the one wanted); the same build again writes nothing.
        var state = await StateAsync(seed);
        Assert.Equal(settled.Version, state.Version);
        Assert.Equal((5m, 3L, j2, 6m, true), (state.StockDesired!.Value, state.StockDesiredVersion, state.StockInFlightJobId!.Value, state.StockInFlightValue!.Value, state.NeedsSend));
        Assert.Equal((true, "IN_FLIGHT_OTHER_VALUE"), ((await ModelAnswerAsync(seed)).StockDue, (await ModelAnswerAsync(seed)).StockReason));

        // J2 ends uncertain while the pipeline's mark says the current projection was sent (§1.8-1): the lane is in doubt and due.
        await SettleSendLogAsync(row, PriceStockSendResults.Unknown, "PRICE_INVENTORY_LINE_UNCONFIRMED");
        await RecordJobAsync(seed, j2);
        state = await StateAsync(seed);
        Assert.Null(state.StockInFlightJobId);
        Assert.Equal((OfferConfirmedStates.Unknown, true), (state.StockConfirmedState, state.NeedsSend));
        Assert.Equal((true, "UNTRUSTED_UNKNOWN"), ((await ModelAnswerAsync(seed)).StockDue, (await ModelAnswerAsync(seed)).StockReason));
    }

    // Nothing changed, yet the pipeline would send the stock again (its mark cleared): the model holds the lane idle, the value it
    // took from LastSent* being the one wanted. A build deciding from the model meets the parting: with no accepted reason the
    // offer falls back to legacy (the line goes as before) and is counted as such, never as a model decision.
    [PostgreSqlFact]
    public async Task ThePipelineSendingALaneTheModelHoldsIdleFallsBackToLegacyAndIsCounted()
    {
        var seed = await SeedAsync();
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        Assert.Equal((false, false, "VALUE_EQUALS_LEGACY", "VALUE_EQUALS_LEGACY"), await ModelAnswerAsync(seed));
        await using (var db = fixture.CreateContext())
            await db.ChannelOffers.Where(x => x.Id == seed.OfferId).ExecuteUpdateAsync(set => set.SetProperty(x => x.LastStockProjectionVersion, (long?)null));

        var deciding = Accepting(null);
        var (draft, accepted) = await BuildWithAsync(seed, null, given: deciding);
        var line = Assert.Single(draft.Value!.Lines);
        Assert.Equal((5m, false, false), (line.Quantity, line.QuantityOmitted, line.PriceOmitted));
        Assert.Equal((0L, 1L, 0L, 0L, 0L), (deciding.DecidedByModel, deciding.DecisionFellBack, deciding.DecisionNoCode, deciding.DecisionReadFailures, accepted));
    }

    [PostgreSqlFact]
    public async Task TheBaselineAndTheNightlyObservationTouchOnlyTheirOwnFields()
    {
        var seed = await SeedAsync();
        await SetAvailableAsync(seed, 8m, 4);
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        Assert.True((await StateAsync(seed)).NeedsSend);
        await using (var db = fixture.CreateContext())
        {
            await Shadow.RecordBaselineAsync(db, seed.TenantId, seed.ConnectionId, CancellationToken.None);
            await Shadow.RecordObservedAsync(db, seed.TenantId, seed.ConnectionId, Guid.CreateVersion7(),
                [new NightlyReadRow(seed.VariantId, "DIFFERENT", [new NightlyReadCell(MarketplaceComparisonFields.Stock, "DIFFERENT", 8m, 4m, null), new NightlyReadCell(MarketplaceComparisonFields.SalePrice, "SAME", 120m, 120m, null)], null)],
                fixture.Now, CancellationToken.None);
        }
        var state = await StateAsync(seed);
        Assert.Equal((1L, OfferConfirmedStates.None, false), (state.StockSuppressedThrough!.Value, state.StockConfirmedState, state.NeedsSend));
        Assert.Equal((4m, 120m), (state.ObservedStock!.Value, state.ObservedSale!.Value));
        Assert.Null(state.ObservedList);
        // A new value after the baseline goes.
        await SetAvailableAsync(seed, 9m, 5);
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        Assert.True((await StateAsync(seed)).NeedsSend);
    }

    [PostgreSqlFact]
    public async Task OffTheShadowOpensNoConnectionAtAll()
    {
        var seed = await SeedAsync();
        var opened = 0;
        var off = new OfferWriteModel(false, null) { ConnectionFactory = _ => { opened++; throw new InvalidOperationException("must not open"); } };
        var observations = await ObserveAsync(seed, decision: true);
        await using (var db = fixture.CreateContext())
        {
            await off.RecordDesiredAsync(db, observations, CancellationToken.None);
            await off.RecordJobAsync(db, seed.TenantId, seed.ConnectionId, Guid.CreateVersion7(), CancellationToken.None);
            await off.RecordBaselineAsync(db, seed.TenantId, seed.ConnectionId, CancellationToken.None);
            await off.RecordObservedAsync(db, seed.TenantId, seed.ConnectionId, Guid.CreateVersion7(), [new NightlyReadRow(seed.VariantId, "SAME", [], null)], fixture.Now, CancellationToken.None);
            Assert.False(await db.OfferWriteStates.AnyAsync(x => x.TenantId == seed.TenantId));
        }
        using (PostgreSqlTenantIsolationFixture.UseService(off))
        await using (var db = fixture.CreateContext())
            Assert.Equal(0, (await OfferWriteStateSeeder.RunAsync(db, TimeSpan.Zero, TimeProvider.System, CancellationToken.None, onlyTenantId: seed.TenantId)).Seeded);
        Assert.Equal((0, 0L), (opened, off.Failures));
    }

    [PostgreSqlFact]
    public async Task AFailingShadowIsCaughtAndCounted()
    {
        var seed = await SeedAsync();
        var failing = new OfferWriteModel(true, null, TimeSpan.FromMilliseconds(300)) { ConnectionFactory = _ => throw new InvalidOperationException("down") };
        await using var db = fixture.CreateContext();
        await failing.RecordDesiredAsync(db, await ObserveAsync(seed, decision: true), CancellationToken.None);
        await failing.RecordJobAsync(db, seed.TenantId, seed.ConnectionId, Guid.CreateVersion7(), CancellationToken.None);
        await failing.RecordBaselineAsync(db, seed.TenantId, seed.ConnectionId, CancellationToken.None);
        // A cancelled caller is caught as well: the shadow never throws into the job.
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var counting = new OfferWriteModel(true, null);
        await counting.RecordDesiredAsync(db, await ObserveAsync(seed, decision: true), cancelled.Token);
        Assert.Equal((1L, 0L), (counting.Cancelled, counting.Failures));
        Assert.Equal(3, failing.Failures);
    }

    [PostgreSqlFact]
    public async Task ARawOfferDeleteTakesItsStateAlong()
    {
        var seed = await SeedAsync();
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        await using var db = fixture.CreateContext();
        // As a product or variant purge deletes offers (CatalogService, ConnectionLeftovers): raw SQL, no statement for the state.
        await db.Database.ExecuteSqlInterpolatedAsync($"""DELETE FROM inventory.channel_price_history WHERE "TenantId" = {seed.TenantId} AND "OfferId" = {seed.OfferId}; DELETE FROM inventory.channel_offers WHERE "TenantId" = {seed.TenantId} AND "Id" = {seed.OfferId};""");
        Assert.False(await db.OfferWriteStates.AnyAsync(x => x.OfferId == seed.OfferId));
    }

    [PostgreSqlFact]
    public async Task SeedingSeedsOnceTakesTheSendInFlightAndResumesWhereItStopped()
    {
        var seed = await SeedAsync(available: 7m);
        Guid secondOffer;
        var job = Guid.CreateVersion7();
        await using (var db = fixture.CreateContext())
        {
            // A second offer of the store, and a price/stock job of the first waiting for its result (POLL).
            var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ProductId = seed.ProductId, Sku = "OWS-2", SkuNormalized = "OWS-2", Barcode = "8690000000772", BarcodeNormalized = "8690000000772", OptionSignature = "Beden=L", CreatedAt = fixture.Now, UpdatedAt = fixture.Now };
            var offer = new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, VariantId = variant.Id, ListPrice = 150m, SalePrice = 120m, Currency = "TRY", VatRate = 20m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE" };
            secondOffer = offer.Id;
            db.ProductVariants.Add(variant);
            db.InventoryItems.Add(new InventoryItem { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 2m, Available = 2m, ProjectionVersion = 1 });
            db.ChannelOffers.Add(offer);
            var line = new PriceInventoryPushLine(seed.VariantId, seed.OfferId, Barcode, 7m, 150m, 120m, "TRY", 3, 1, "h", PriceOmitted: true);
            var payload = JsonSerializer.Serialize(new PriceInventoryJobPayload(job, seed.ConnectionId, "POLL", "h", "{}", [line], "batch-ows", fixture.Now.AddMinutes(-1), Automatic: true));
            db.IntegrationJobs.Add(new IntegrationJob { Id = job, TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, JobType = MarketplaceJobTypes.PriceInventorySync, PayloadJson = payload, PayloadVersion = 1, PayloadHash = "h", JobDedupKey = $"ows:{job:N}", EffectIdempotencyKey = $"ows:{job:N}", Status = JobStatus.RetryScheduled, AvailableAt = fixture.Now, CorrelationId = "ows", CreatedAt = fixture.Now, Version = 1 }.Stamped());
            await db.SaveChangesAsync();
        }
        OfferWriteStateSeeder.Outcome first, second;
        using var inline = PostgreSqlTenantIsolationFixture.UseService(Shadow);
        await using (var db = fixture.CreateContext())
            first = await OfferWriteStateSeeder.RunAsync(db, TimeSpan.Zero, TimeProvider.System, CancellationToken.None, batchSize: 1, onlyTenantId: seed.TenantId);
        await using (var db = fixture.CreateContext())
            second = await OfferWriteStateSeeder.RunAsync(db, TimeSpan.Zero, TimeProvider.System, CancellationToken.None, batchSize: 1, onlyTenantId: seed.TenantId);
        Assert.Equal((2, 1), (first.Seeded, first.InFlight));
        Assert.Equal(0, second.Seeded);
        var state = await StateAsync(seed);
        Assert.Equal((job, 7m, 1L), (state.StockInFlightJobId!.Value, state.StockInFlightValue!.Value, state.StockInFlightVersion!.Value));
        // The marks say sent while the value last confirmed (5) is not the desired one (7): the lane keeps 5 as LEGACY, and the
        // send of 7 in flight carries the wanted value, so nothing more is due.
        Assert.Equal((7m, 5m, OfferConfirmedStates.Legacy), (state.StockDesired!.Value, state.StockConfirmed!.Value, state.StockConfirmedState));
        Assert.False(state.NeedsSend);
        Assert.Equal("IN_FLIGHT_CARRIES_VALUE", (await ModelAnswerAsync(seed)).StockReason);
        await using (var db = fixture.CreateContext())
        {
            var fresh = await db.OfferWriteStates.AsNoTracking().SingleAsync(x => x.OfferId == secondOffer);
            // Never confirmed and its marks never set, but it has no marketplace code (no link, never sent): F2's no-code rule
            // (owner, 13 Dec 2026) holds it not due, as the pipeline, which builds no line without a code, never sends it either.
            Assert.Equal((2m, OfferConfirmedStates.None, (string?)null, false), (fresh.StockDesired!.Value, fresh.StockConfirmedState, fresh.Code, fresh.NeedsSend));
        }
    }

    // Review of 5 Dec 2026: a job's rows are read again after each of its runs; a result already folded is never folded twice.
    [PostgreSqlFact]
    public async Task EachSendLogResultIsFoldedOnceWhileAnotherJobSendsTheSameOffer()
    {
        var seed = await SeedAsync();
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        await SetAvailableAsync(seed, 6m, 4);
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        // J1 carries 6 and is polled for a while; its runs fold its rows again and again.
        var j1 = Guid.CreateVersion7();
        var j1Row = await SendLogAsync(seed, j1, 6m, null, PriceStockSendResults.Submitted);
        await RecordJobAsync(seed, j1);
        await RecordJobAsync(seed, j1);
        Assert.Equal(PriceStockSendResults.Submitted, await ShadowResultAsync(j1Row));
        await SettleSendLogAsync(j1Row, PriceStockSendResults.Applied);
        await RecordJobAsync(seed, j1);
        var confirmed = await StateAsync(seed);
        Assert.Equal((6m, OfferConfirmedStates.Confirmed, 2L), (confirmed.StockConfirmed!.Value, confirmed.StockConfirmedState, confirmed.StockConfirmedVersion!.Value));
        // An order makes it 5; J2 goes. J1 runs once more (a late run): nothing of it is folded again.
        await SetAvailableAsync(seed, 5m, 5);
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        var j2 = Guid.CreateVersion7();
        await SendLogAsync(seed, j2, 5m, null, PriceStockSendResults.Submitted);
        await RecordJobAsync(seed, j2);
        var before = await StateAsync(seed);
        await RecordJobAsync(seed, j1);
        var after = await StateAsync(seed);
        Assert.Equal(before.Version, after.Version);
        Assert.Equal((OfferConfirmedStates.Confirmed, j2, OfferInFlightPhases.Submitted), (after.StockConfirmedState, after.StockInFlightJobId!.Value, after.StockInFlightPhase));
        // Neither an overlap (J1's send was over when J2 went) nor a late result over a newer one: the confirmation stays J1's 6.
        Assert.Equal((false, 6m, 2L), (after.StockOverlapPending, after.StockConfirmed!.Value, after.StockConfirmedVersion!.Value));
    }

    [PostgreSqlFact]
    public async Task AnUncertainResultIsNotFoldedAgainOverANewerConfirmation()
    {
        var seed = await SeedAsync();
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        await SetAvailableAsync(seed, 6m, 4);
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        var j1 = Guid.CreateVersion7();
        await SendLogAsync(seed, j1, 6m, null, PriceStockSendResults.Unknown, "PRICE_INVENTORY_LINE_UNCONFIRMED");
        await RecordJobAsync(seed, j1);
        Assert.Equal(OfferConfirmedStates.Unknown, (await StateAsync(seed)).StockConfirmedState);
        var j2 = Guid.CreateVersion7();
        var j2Row = await SendLogAsync(seed, j2, 6m, null, PriceStockSendResults.Submitted);
        await RecordJobAsync(seed, j2);
        await SettleSendLogAsync(j2Row, PriceStockSendResults.Applied);
        await RecordJobAsync(seed, j2);
        await RecordJobAsync(seed, j1);
        var state = await StateAsync(seed);
        Assert.Equal((6m, OfferConfirmedStates.Confirmed, false), (state.StockConfirmed!.Value, state.StockConfirmedState, state.NeedsSend));
    }

    // Plan event 9: a send in flight past its window is given up only once its job is over.
    [PostgreSqlFact]
    public async Task ASendWhoseJobIsStillActiveIsNotGivenUp()
    {
        var seed = await SeedAsync();
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        await SetAvailableAsync(seed, 6m, 4);
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        var job = Guid.CreateVersion7();
        await SendLogAsync(seed, job, 6m, null, PriceStockSendResults.Submitted);
        await RecordJobAsync(seed, job);
        await using (var db = fixture.CreateContext())
        {
            db.IntegrationJobs.Add(new IntegrationJob { Id = job, TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, JobType = MarketplaceJobTypes.PriceInventorySync, PayloadJson = "{}", PayloadVersion = 1, PayloadHash = "h", JobDedupKey = $"ows:{job:N}", EffectIdempotencyKey = $"ows:{job:N}", Status = JobStatus.RetryScheduled, AvailableAt = fixture.Now, CorrelationId = "ows", CreatedAt = fixture.Now, Version = 1 }.Stamped());
            await db.SaveChangesAsync();
            await db.OfferWriteStates.Where(x => x.OfferId == seed.OfferId).ExecuteUpdateAsync(set => set.SetProperty(x => x.StockInFlightAt, DateTimeOffset.UtcNow.AddHours(-10)));
        }
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        Assert.Equal(job, (await StateAsync(seed)).StockInFlightJobId);
        await using (var db = fixture.CreateContext())
            await db.IntegrationJobs.Where(x => x.Id == job).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, JobStatus.Dead));
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        var state = await StateAsync(seed);
        Assert.Null(state.StockInFlightJobId);
        Assert.Equal((OfferConfirmedStates.Unknown, true), (state.StockConfirmedState, state.NeedsSend));
    }

    // A lane quiet only because its LEGACY value (LastSent*) equals the wanted one is idle with that very reason, never "confirmed".
    // A nightly read that sees another value only observes it: the LEGACY value, its state and the lane's answer stay.
    [PostgreSqlFact]
    public async Task AQuietLaneOnLegacyIsIdleForThatReasonAndTheNightlyReadOnlyObservesIt()
    {
        var seed = await SeedAsync();
        var failures = Shadow.Failures;
        await RecordDesiredAsync(await ObserveAsync(seed, decision: true));
        Assert.Equal((false, false, "VALUE_EQUALS_LEGACY", "VALUE_EQUALS_LEGACY"), await ModelAnswerAsync(seed));
        var run = Guid.CreateVersion7();
        await using (var db = fixture.CreateContext())
            await Shadow.RecordObservedAsync(db, seed.TenantId, seed.ConnectionId, run,
                [new NightlyReadRow(seed.VariantId, "DIFFERENT", [new NightlyReadCell(MarketplaceComparisonFields.Stock, "DIFFERENT", 5m, 4m, null), new NightlyReadCell(MarketplaceComparisonFields.SalePrice, "SAME", 120m, 120m, null)], null)],
                fixture.Now, CancellationToken.None);
        var state = await StateAsync(seed);
        Assert.Equal((4m, 120m, run), (state.ObservedStock!.Value, state.ObservedSale!.Value, state.ObservedRunId!.Value));
        Assert.Equal((5m, OfferConfirmedStates.Legacy, 120m, OfferConfirmedStates.Legacy), (state.StockConfirmed!.Value, state.StockConfirmedState, state.PriceConfirmedSale!.Value, state.PriceConfirmedState));
        Assert.Equal((false, false, "VALUE_EQUALS_LEGACY", "VALUE_EQUALS_LEGACY"), await ModelAnswerAsync(seed));
        Assert.Equal(failures, Shadow.Failures);
    }

    // What a read saw belongs to the address it saw: a changed barcode clears it (28 Dec 2026: a first-ever Pazarama price is compared with
    // it). A variant's second listing is never what is recorded, whichever row comes first.
    [PostgreSqlFact]
    public async Task AReadsObservationIsTheComparedListingsAndGoesWithAChangedAddress()
    {
        var seed = await SeedAsync();
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        static NightlyReadRow Row(Guid variant, string outcome, decimal price) => new(variant, outcome, [new NightlyReadCell(MarketplaceComparisonFields.SalePrice, "DIFFERENT", 120m, price, null)], null);
        await using (var db = fixture.CreateContext())
            await Shadow.RecordObservedAsync(db, seed.TenantId, seed.ConnectionId, Guid.CreateVersion7(),
                [Row(seed.VariantId, MarketplaceComparisonOutcomes.SecondListing, 90m), Row(seed.VariantId, MarketplaceComparisonOutcomes.Different, 110m)], fixture.Now, CancellationToken.None);
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        Assert.Equal(110m, (await StateAsync(seed)).ObservedSale);

        await RecordDesiredAsync(await ObserveAsync(seed, decision: false, code: "8690000009999"));
        var moved = await StateAsync(seed);
        Assert.Equal(("8690000009999", null, null, null), (moved.Code, moved.ObservedSale, moved.ObservedAt, moved.ObservedRunId));
    }

    // Pazarama's read also matches a listing by stock code: only one carrying the offer's own barcode is what the offer shows.
    [PostgreSqlTheory]
    [InlineData("8690000009999", false)]
    [InlineData(null, false)]
    [InlineData(Barcode, true)]
    public async Task APazaramaReadOfAnotherBarcodesListingIsNotRecorded(string? readCode, bool recorded)
    {
        var seed = await SeedAsync();
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        await using (var db = fixture.CreateContext())
        {
            await db.OfferWriteStates.Where(x => x.OfferId == seed.OfferId).ExecuteUpdateAsync(set => set.SetProperty(x => x.PlatformCode, "PAZARAMA"));
            await Shadow.RecordObservedAsync(db, seed.TenantId, seed.ConnectionId, Guid.CreateVersion7(),
                [new(seed.VariantId, MarketplaceComparisonOutcomes.Different, [new NightlyReadCell(MarketplaceComparisonFields.SalePrice, "DIFFERENT", 120m, 110m, null)], null, readCode)], fixture.Now, CancellationToken.None);
        }
        Assert.Equal(recorded ? 110m : null, (await StateAsync(seed)).ObservedSale);
    }

    // A decision build seen again with nothing changed writes nothing (the row's version stays) and never the offer; with no
    // measurement left there is nothing else a repeated build could write.
    [PostgreSqlFact]
    public async Task ARepeatedDecisionBuildWritesNothingAndNeverTheOffer()
    {
        var seed = await SeedAsync();
        var offerBefore = await OfferAsync(seed);
        await RecordDesiredAsync(await ObserveAsync(seed, decision: true));
        var first = await StateAsync(seed);
        await RecordDesiredAsync(await ObserveAsync(seed, decision: true));
        await RecordDesiredAsync(await ObserveAsync(seed, decision: true));
        var again = await StateAsync(seed);
        Assert.Equal((first.Version, first.StockDesiredVersion, first.PriceDesiredVersion, first.NeedsSend, first.UpdatedAt),
            (again.Version, again.StockDesiredVersion, again.PriceDesiredVersion, again.NeedsSend, again.UpdatedAt));
        Assert.Equal(offerBefore, await OfferAsync(seed));
    }

    // A fold that fails after reading its rows and before it commits leaves no row behind, is counted, and the next build writes it.
    [PostgreSqlFact]
    public async Task AFoldThatFailsBeforeItsCommitLeavesNothingAndTheNextBuildWritesIt()
    {
        var seed = await SeedAsync();
        var failing = new OfferWriteModel(true, null, TimeSpan.FromSeconds(10)) { BeforeWrite = () => throw new InvalidOperationException("the fold fails after reading its rows") };
        await using (var db = fixture.CreateContext())
            await failing.RecordDesiredAsync(db, await ObserveAsync(seed, decision: true), CancellationToken.None);
        Assert.Equal(1L, failing.Failures);
        await using (var db = fixture.CreateContext())
            Assert.False(await db.OfferWriteStates.AnyAsync(x => x.OfferId == seed.OfferId));
        await RecordDesiredAsync(await ObserveAsync(seed, decision: true));
        Assert.Equal((5m, OfferConfirmedStates.Legacy, false), ((await StateAsync(seed)).StockDesired!.Value, (await StateAsync(seed)).StockConfirmedState, (await StateAsync(seed)).NeedsSend));
    }

    [PostgreSqlFact]
    public async Task ARowAnotherWriterMovedIsFoldedOnceMore()
    {
        var seed = await SeedAsync();
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        await SetAvailableAsync(seed, 6m, 4);
        var bumped = 0;
        var racing = new OfferWriteModel(true, null, TimeSpan.FromSeconds(10))
        {
            BeforeWrite = async () =>
            {
                if (bumped++ > 0) return;
                await using var other = fixture.CreateContext();
                await other.OfferWriteStates.Where(x => x.OfferId == seed.OfferId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Version, x => x.Version + 1));
            }
        };
        await using (var db = fixture.CreateContext())
            await racing.RecordDesiredAsync(db, await ObserveAsync(seed, decision: false), CancellationToken.None);
        Assert.Equal((1L, 0L, 0L), (racing.Retried, racing.Conflicts, racing.Failures));
        Assert.Equal((6m, 2L), ((await StateAsync(seed)).StockDesired!.Value, (await StateAsync(seed)).StockDesiredVersion));
    }

    [PostgreSqlFact]
    public async Task InTheBackgroundTheCallerDoesNotWaitForTheShadow()
    {
        var seed = await SeedAsync();
        using var hold = new ManualResetEventSlim(false);
        var background = new OfferWriteModel(true, null, TimeSpan.FromSeconds(10), background: true)
        {
            ConnectionFactory = _ =>
            {
                hold.Wait(TimeSpan.FromSeconds(20));
                return new NpgsqlConnection(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION"));
            }
        };
        Task call;
        await using (var db = fixture.CreateContext())
            call = background.RecordDesiredAsync(db, await ObserveAsync(seed, decision: false), CancellationToken.None);
        Assert.True(call.IsCompletedSuccessfully);
        await using (var db = fixture.CreateContext())
            Assert.False(await db.OfferWriteStates.AnyAsync(x => x.OfferId == seed.OfferId));
        hold.Set();
        await background.DrainAsync();
        Assert.Equal(0L, background.Failures);
        Assert.Equal(5m, (await StateAsync(seed)).StockDesired);
    }

    // COD-011: a fold still held up when the worker stops is cut after the shutdown bound and counted (F1's criteria read the
    // count); one that finishes within the bound is not.
    [PostgreSqlFact]
    public async Task AtShutdownAFoldThatDoesNotFinishInTimeIsCountedAsCut()
    {
        var seed = await SeedAsync();
        using var hold = new ManualResetEventSlim(false);
        var background = new OfferWriteModel(true, null, TimeSpan.FromSeconds(10), background: true)
        {
            ConnectionFactory = _ =>
            {
                hold.Wait(TimeSpan.FromSeconds(20));
                return new NpgsqlConnection(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION"));
            }
        };
        await using (var db = fixture.CreateContext())
            await background.RecordDesiredAsync(db, await ObserveAsync(seed, decision: false), CancellationToken.None);
        Assert.Equal(1, await background.DrainAtShutdownAsync(TimeSpan.FromMilliseconds(200)));
        Assert.Equal(1L, background.CutAtShutdown);
        hold.Set();
        await background.DrainAsync();
        Assert.Equal(0, await background.DrainAtShutdownAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal((1L, 0L), (background.CutAtShutdown, background.Failures));
    }

    [PostgreSqlFact]
    public async Task SeedingGoesOnPastAFailingBatch()
    {
        var seed = await SeedAsync();
        await using (var db = fixture.CreateContext())
        {
            var variant = new ProductVariant { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ProductId = seed.ProductId, Sku = "OWS-3", SkuNormalized = "OWS-3", Barcode = "8690000000773", BarcodeNormalized = "8690000000773", OptionSignature = "Beden=XL", CreatedAt = fixture.Now, UpdatedAt = fixture.Now };
            db.ProductVariants.Add(variant);
            db.InventoryItems.Add(new InventoryItem { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, VariantId = variant.Id, LocationCode = "MAIN", OnHand = 1m, Available = 1m, ProjectionVersion = 1 });
            db.ChannelOffers.Add(new ChannelOffer { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, VariantId = variant.Id, ListPrice = 150m, SalePrice = 120m, Currency = "TRY", VatRate = 20m, VatInclusion = "INCLUDED", RoundingMode = "HALF_EVEN", Status = "ACTIVE" });
            await db.SaveChangesAsync();
        }
        var calls = 0;
        var flaky = new OfferWriteModel(true, null, TimeSpan.FromSeconds(10))
        {
            ConnectionFactory = _ => calls++ == 0 ? throw new TimeoutException("first batch times out") : new NpgsqlConnection(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION"))
        };
        OfferWriteStateSeeder.Outcome first, second;
        using var inline = PostgreSqlTenantIsolationFixture.UseService(Shadow);
        using (PostgreSqlTenantIsolationFixture.UseService(flaky))
        {
            await using (var db = fixture.CreateContext())
                first = await OfferWriteStateSeeder.RunAsync(db, TimeSpan.Zero, TimeProvider.System, CancellationToken.None, batchSize: 1, onlyTenantId: seed.TenantId);
            await using (var db = fixture.CreateContext())
                second = await OfferWriteStateSeeder.RunAsync(db, TimeSpan.Zero, TimeProvider.System, CancellationToken.None, batchSize: 1, onlyTenantId: seed.TenantId);
        }
        Assert.Equal((1, 1), (first.Seeded, first.FailedBatches));
        Assert.Equal((1, 0), (second.Seeded, second.FailedBatches));
    }

    private async Task<string?> ShadowResultAsync(Guid rowId)
    {
        await using var db = fixture.CreateContext();
        return await db.PriceStockSendLogs.Where(x => x.Id == rowId).Select(x => x.ShadowResult).SingleAsync();
    }

    // The switch is read again while the process runs: turning it off stops the shadow without a restart.
    [PostgreSqlFact]
    public void TheSwitchIsReadAgainWhileTheProcessRuns()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [OfferWriteModel.SwitchKey] = "true" }).Build();
        var shadow = OfferWriteModel.ForConfiguration(configuration, null, TimeSpan.Zero);
        Assert.True(shadow.Enabled);
        Assert.True(shadow.Background);
        configuration[OfferWriteModel.SwitchKey] = "false";
        Assert.False(shadow.Enabled);
        configuration[OfferWriteModel.SwitchKey] = "true";
        Assert.True(shadow.Enabled);
        Assert.True(OfferWriteModel.ForConfiguration(new ConfigurationBuilder().Build(), null).Enabled);
    }
}
