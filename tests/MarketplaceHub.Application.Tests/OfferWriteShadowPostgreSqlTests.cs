using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The offer write model's shadow (plan of 5 Dec 2026, phase F0) on PostgreSQL: what it writes from a build's desired values
// and a job's send log rows, the measurement rows, the baseline and the nightly observation, the seeding pass, the cascade
// with raw offer deletes, and that it never writes the offer itself. That it cannot change or fail a job is pinned by the
// price/stock goldens run with a failing shadow (PriceStockJobGoldenPostgreSqlTests).
[Collection("postgres-integration")]
public sealed class OfferWriteShadowPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Barcode = "8690000000771";
    private static readonly OfferWriteShadow Shadow = new(true, null, TimeSpan.FromSeconds(10));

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
    private async Task<OfferWriteObservations> ObserveAsync(Seeded seed, bool decision, Action<OfferWriteObservations, ChannelOffer>? decide = null)
    {
        await using var db = fixture.CreateContext();
        var offer = await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.Id == seed.OfferId);
        var variant = await db.ProductVariants.AsNoTracking().SingleAsync(x => x.Id == seed.VariantId);
        var inventory = await db.InventoryItems.AsNoTracking().SingleAsync(x => x.VariantId == seed.VariantId);
        var cards = await PriceInventoryComposer.CardPanelPricesAsync(db, seed.TenantId, [seed.ProductId], CancellationToken.None);
        var observations = new OfferWriteObservations();
        observations.Begin(seed.TenantId, seed.ConnectionId, "TRENDYOL", decision);
        var desired = OfferDesiredValues.Standard("TRENDYOL", offer, variant, cards, inventory, null);
        observations.Desired(offer, Barcode, desired, inventory.ProjectionVersion, PriceInventoryComposer.StandardPriceHash(offer));
        if (decide is not null) decide(observations, offer);
        else observations.Decided([], [], []);
        return observations;
    }

    private async Task<OfferWriteState> StateAsync(Seeded seed)
    {
        await using var db = fixture.CreateContext();
        return await db.OfferWriteStates.AsNoTracking().SingleAsync(x => x.OfferId == seed.OfferId);
    }

    private async Task<List<OfferWriteShadowDiff>> DiffsAsync(Seeded seed)
    {
        await using var db = fixture.CreateContext();
        return await db.OfferWriteShadowDiffs.AsNoTracking().Where(x => x.TenantId == seed.TenantId).OrderBy(x => x.CreatedAt).ToListAsync();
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

    [PostgreSqlFact]
    public async Task MarksCurrentWithNothingConfirmedIsTheBaselineAndAnUnequalConfirmationIsASeedMismatch()
    {
        var baseline = await SeedAsync(lastSentQuantity: null);
        await RecordDesiredAsync(await ObserveAsync(baseline, decision: false));
        var state = await StateAsync(baseline);
        Assert.Equal((1L, 1L, OfferConfirmedStates.None, false), (state.StockSuppressedThrough!.Value, state.PriceSuppressedThrough!.Value, state.StockConfirmedState, state.NeedsSend));

        var mismatch = await SeedAsync(available: 7m);
        await RecordDesiredAsync(await ObserveAsync(mismatch, decision: false));
        var diff = Assert.Single(await DiffsAsync(mismatch));
        Assert.Equal((OfferWriteShadowDiffKinds.SeedMismatch, "STOCK:seed"), (diff.Kind, diff.Fingerprint));
        Assert.True((await StateAsync(mismatch)).NeedsSend);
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
    public async Task TheFs1TraceIsMeasuredOnceAndAnUncertainResultAfterItToo()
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
            observations.Decided([], [offer.Id], []);
            return observations;
        }
        await RecordDesiredAsync(await ObserveAsync(seed, decision: true, (observations, offer) => Settled(observations, offer)));
        await RecordDesiredAsync(await ObserveAsync(seed, decision: true, (observations, offer) => Settled(observations, offer)));
        var diff = Assert.Single(await DiffsAsync(seed));
        Assert.Equal(OfferWriteShadowDiffKinds.LegacySettledShadowDue, diff.Kind);
        using (var detail = JsonDocument.Parse(diff.Detail!))
        {
            Assert.Equal("STOCK", detail.RootElement.GetProperty("lane").GetString());
            Assert.Equal("SETTLED", detail.RootElement.GetProperty("reason").GetString());
            Assert.Equal("6", detail.RootElement.GetProperty("inFlight").GetString());
        }
        Assert.True((await StateAsync(seed)).NeedsSend);

        // J2 ends uncertain while the pipeline's mark says the current projection was sent (§1.8-1).
        await SettleSendLogAsync(row, PriceStockSendResults.Unknown, "PRICE_INVENTORY_LINE_UNCONFIRMED");
        await RecordJobAsync(seed, j2);
        Assert.Contains(await DiffsAsync(seed), x => x.Kind == OfferWriteShadowDiffKinds.UnknownAfterSettle && x.JobId == j2);
        var state = await StateAsync(seed);
        Assert.Equal((OfferConfirmedStates.Unknown, true), (state.StockConfirmedState, state.NeedsSend));
    }

    [PostgreSqlFact]
    public async Task ThePipelineSendingALaneTheModelHoldsIdleIsMeasured()
    {
        // Nothing changed, yet the pipeline sends the stock (a new version of the same value): the model would not.
        var seed = await SeedAsync();
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        await RecordDesiredAsync(await ObserveAsync(seed, decision: true, (observations, offer) =>
            observations.Decided([new PriceInventoryPushLine(offer.VariantId, offer.Id, Barcode, 5m, 150m, 120m, "TRY", 3, 1, "h", PriceOmitted: true)], [], [])));
        var diff = Assert.Single(await DiffsAsync(seed));
        Assert.Equal(OfferWriteShadowDiffKinds.LegacySentShadowIdle, diff.Kind);
        using var detail = JsonDocument.Parse(diff.Detail!);
        Assert.Equal("VALUE_ALREADY_CONFIRMED", detail.RootElement.GetProperty("reason").GetString());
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
        var off = new OfferWriteShadow(false, null) { ConnectionFactory = _ => { opened++; throw new InvalidOperationException("must not open"); } };
        var observations = await ObserveAsync(seed, decision: true);
        await using (var db = fixture.CreateContext())
        {
            await off.RecordDesiredAsync(db, observations, CancellationToken.None);
            await off.RecordJobAsync(db, seed.TenantId, seed.ConnectionId, Guid.CreateVersion7(), CancellationToken.None);
            await off.RecordBaselineAsync(db, seed.TenantId, seed.ConnectionId, CancellationToken.None);
            await off.RecordObservedAsync(db, seed.TenantId, seed.ConnectionId, Guid.CreateVersion7(), [new NightlyReadRow(seed.VariantId, "SAME", [], null)], fixture.Now, CancellationToken.None);
            Assert.False(await db.OfferWriteStates.AnyAsync(x => x.TenantId == seed.TenantId));
        }
        using (OfferWriteShadow.Use(off))
        await using (var db = fixture.CreateContext())
            Assert.Equal(0, (await OfferWriteStateSeeder.RunAsync(db, TimeSpan.Zero, TimeProvider.System, CancellationToken.None, onlyTenantId: seed.TenantId)).Seeded);
        Assert.Equal((0, 0L), (opened, off.Failures));
    }

    [PostgreSqlFact]
    public async Task AFailingShadowIsCaughtAndCounted()
    {
        var seed = await SeedAsync();
        var failing = new OfferWriteShadow(true, null, TimeSpan.FromMilliseconds(300)) { ConnectionFactory = _ => throw new InvalidOperationException("down") };
        await using var db = fixture.CreateContext();
        await failing.RecordDesiredAsync(db, await ObserveAsync(seed, decision: true), CancellationToken.None);
        await failing.RecordJobAsync(db, seed.TenantId, seed.ConnectionId, Guid.CreateVersion7(), CancellationToken.None);
        await failing.RecordBaselineAsync(db, seed.TenantId, seed.ConnectionId, CancellationToken.None);
        // A cancelled caller is caught as well: the shadow never throws into the job.
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Shadow.RecordDesiredAsync(db, await ObserveAsync(seed, decision: true), cancelled.Token);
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
            db.IntegrationJobs.Add(new IntegrationJob { Id = job, TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, JobType = MarketplaceJobTypes.PriceInventorySync, PayloadJson = payload, PayloadVersion = 1, PayloadHash = "h", JobDedupKey = $"ows:{job:N}", EffectIdempotencyKey = $"ows:{job:N}", Status = JobStatus.RetryScheduled, AvailableAt = fixture.Now, CorrelationId = "ows", CreatedAt = fixture.Now, Version = 1 });
            await db.SaveChangesAsync();
        }
        OfferWriteStateSeeder.Outcome first, second;
        await using (var db = fixture.CreateContext())
            first = await OfferWriteStateSeeder.RunAsync(db, TimeSpan.Zero, TimeProvider.System, CancellationToken.None, batchSize: 1, onlyTenantId: seed.TenantId);
        await using (var db = fixture.CreateContext())
            second = await OfferWriteStateSeeder.RunAsync(db, TimeSpan.Zero, TimeProvider.System, CancellationToken.None, batchSize: 1, onlyTenantId: seed.TenantId);
        Assert.Equal((2, 1, 1), (first.Seeded, first.Mismatches, first.InFlight));
        Assert.Equal(0, second.Seeded);
        var state = await StateAsync(seed);
        Assert.Equal((job, 7m, 1L), (state.StockInFlightJobId!.Value, state.StockInFlightValue!.Value, state.StockInFlightVersion!.Value));
        Assert.False(state.NeedsSend);
        await using (var db = fixture.CreateContext())
        {
            var fresh = await db.OfferWriteStates.AsNoTracking().SingleAsync(x => x.OfferId == secondOffer);
            // Never confirmed and its marks never set: due, as the pipeline would send it.
            Assert.Equal((2m, OfferConfirmedStates.None, true), (fresh.StockDesired!.Value, fresh.StockConfirmedState, fresh.NeedsSend));
        }
        Assert.Contains(await DiffsAsync(seed), x => x.Kind == OfferWriteShadowDiffKinds.SeedMismatch && x.OfferId == seed.OfferId);
    }
}
