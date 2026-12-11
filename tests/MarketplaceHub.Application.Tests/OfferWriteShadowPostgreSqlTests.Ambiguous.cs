using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// AMBIGUOUS lanes (plan of 11 Dec 2026, options E and A and the scan's third number) on PostgreSQL: the live pattern of 11 Dec
// (a scheduled reconcile still out when a manual stock change sends the same value) no longer leaves the lane AMBIGUOUS; a
// deep nightly read that saw an AMBIGUOUS lane's value after its last send makes it trusted; everything else stays as it was.
// Each test also proves that only the model's rows moved: the offer (LastSent*, marks, version), the jobs and the send log are
// byte for byte what they were.
public sealed partial class OfferWriteShadowPostgreSqlTests
{
    // What the pipeline and the marketplace writes rest on, outside the model: the offer row (LastSent*, marks, version), the
    // tenant's jobs and the send log. results: with each row's result, its answer time and the fold's own marks (ShadowResult,
    // the versions it carried, written by the fold as before this change); without them where the test itself answers sends.
    private async Task<string> PipelineSnapshotAsync(Seeded seed, bool results)
    {
        await using var db = fixture.CreateContext();
        var offer = await db.ChannelOffers.AsNoTracking().SingleAsync(x => x.Id == seed.OfferId);
        var jobs = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == seed.TenantId).OrderBy(x => x.Id).Select(x => new { x.Id, x.JobType, x.Status, x.PayloadHash, x.Version }).ToListAsync();
        var sends = await db.PriceStockSendLogs.AsNoTracking().Where(x => x.TenantId == seed.TenantId).OrderBy(x => x.Id).ToListAsync();
        var log = sends.Select(x => new
        {
            x.Id,
            x.JobId,
            x.Trigger,
            x.NewQuantity,
            x.NewSalePrice,
            x.NewListPrice,
            x.Currency,
            x.CreatedAt,
            Result = results ? $"{x.Result}:{x.CompletedAt:O}:{x.ShadowResult}:{x.StockDesiredVersion}:{x.PriceDesiredVersion}" : null
        });
        return JsonSerializer.Serialize(new { offer, jobs, log });
    }

    private async Task<Guid> TriggeredSendAsync(Seeded seed, Guid jobId, decimal quantity, string trigger)
    {
        var id = await SendLogAsync(seed, jobId, quantity, null, PriceStockSendResults.Submitted);
        await using var db = fixture.CreateContext();
        await db.PriceStockSendLogs.Where(x => x.Id == id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Trigger, trigger));
        return id;
    }

    // 11 Dec 2026, 09:03: the scheduled RECONCILE job carries 6 and waits for its answer while the owner's MANUAL_STOCK job sends
    // 6 again. Whichever answer comes first, the lane ends CONFIRMED at 6, nothing due; the overlap is still measured (sameValue).
    [PostgreSqlFact]
    public async Task AReconcileAndAManualChangeSendingOneValueLeaveTheLaneConfirmed()
    {
        foreach (var reconcileFirst in new[] { true, false })
        {
            var seed = await SeedAsync();
            await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
            await SetAvailableAsync(seed, 6m, 4);
            await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
            var reconcile = Guid.CreateVersion7();
            var manual = Guid.CreateVersion7();
            var reconcileRow = await TriggeredSendAsync(seed, reconcile, 6m, "RECONCILE");
            await RecordJobAsync(seed, reconcile);
            var manualRow = await TriggeredSendAsync(seed, manual, 6m, "MANUAL_STOCK");
            await RecordJobAsync(seed, manual);
            var state = await StateAsync(seed);
            Assert.Equal((manual, OfferInFlightPhases.Duplicate, true, false), (state.StockInFlightJobId!.Value, state.StockInFlightPhase, state.StockOverlapPending, state.NeedsSend));
            var overlap = Assert.Single(await DiffsAsync(seed), x => x.Kind == OfferWriteShadowDiffKinds.ShadowInflightOverlap);
            using (var detail = JsonDocument.Parse(overlap.Detail!))
                Assert.True(detail.RootElement.GetProperty("sameValue").GetBoolean());

            var before = await PipelineSnapshotAsync(seed, results: false);
            foreach (var (row, job) in reconcileFirst ? new[] { (reconcileRow, reconcile), (manualRow, manual) } : [(manualRow, manual), (reconcileRow, reconcile)])
            {
                await SettleSendLogAsync(row, PriceStockSendResults.Applied);
                await RecordJobAsync(seed, job);
            }
            state = await StateAsync(seed);
            Assert.Equal((6m, OfferConfirmedStates.Confirmed, 2L, false, false), (state.StockConfirmed!.Value, state.StockConfirmedState, state.StockConfirmedVersion!.Value, state.StockOverlapPending, state.NeedsSend));
            Assert.Null(state.StockInFlightJobId);
            Assert.DoesNotContain(await DiffsAsync(seed), x => x.Kind is OfferWriteShadowDiffKinds.LegacySettledShadowDue or OfferWriteShadowDiffKinds.MirrorDiverged);
            // Only the answers the test itself wrote changed in the send log; the offer and the jobs did not move.
            Assert.Equal(before, await PipelineSnapshotAsync(seed, results: false));
            await using var db = fixture.CreateContext();
            Assert.False(await db.IntegrationJobs.AnyAsync(x => x.TenantId == seed.TenantId));
        }
    }

    // Two sends of different values that overlap stay AMBIGUOUS, as before: the older one may have landed last.
    [PostgreSqlFact]
    public async Task OverlappingSendsOfDifferentValuesStayAmbiguous()
    {
        var seed = await SeedAsync();
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        await SetAvailableAsync(seed, 6m, 4);
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        var reconcile = Guid.CreateVersion7();
        var reconcileRow = await TriggeredSendAsync(seed, reconcile, 6m, "RECONCILE");
        await RecordJobAsync(seed, reconcile);
        await SetAvailableAsync(seed, 7m, 5);
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        var manual = Guid.CreateVersion7();
        var manualRow = await TriggeredSendAsync(seed, manual, 7m, "MANUAL_STOCK");
        await RecordJobAsync(seed, manual);
        Assert.Equal(OfferInFlightPhases.Overlapped, (await StateAsync(seed)).StockInFlightPhase);
        await SettleSendLogAsync(manualRow, PriceStockSendResults.Applied);
        await RecordJobAsync(seed, manual);
        await SettleSendLogAsync(reconcileRow, PriceStockSendResults.Applied);
        await RecordJobAsync(seed, reconcile);
        var state = await StateAsync(seed);
        Assert.Equal((7m, OfferConfirmedStates.Ambiguous, true), (state.StockConfirmed!.Value, state.StockConfirmedState, state.NeedsSend));
        var overlap = Assert.Single(await DiffsAsync(seed), x => x.Kind == OfferWriteShadowDiffKinds.ShadowInflightOverlap);
        using var detail = JsonDocument.Parse(overlap.Detail!);
        Assert.False(detail.RootElement.GetProperty("sameValue").GetBoolean());
    }

    // An AMBIGUOUS stock lane at 7 (confirmed now - 3 h, its last send answered then).
    private async Task<Seeded> AmbiguousAsync(decimal confirmed = 7m)
    {
        var seed = await SeedAsync(available: confirmed, lastSentQuantity: confirmed);
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        var job = Guid.CreateVersion7();
        var row = await SendLogAsync(seed, job, confirmed, null, PriceStockSendResults.Applied);
        await RecordJobAsync(seed, job);
        await using var db = fixture.CreateContext();
        var sentAt = fixture.Now.AddHours(-3);
        await db.PriceStockSendLogs.Where(x => x.Id == row).ExecuteUpdateAsync(set => set.SetProperty(x => x.CreatedAt, sentAt).SetProperty(x => x.CompletedAt, sentAt));
        await db.OfferWriteStates.Where(x => x.OfferId == seed.OfferId).ExecuteUpdateAsync(set => set
            .SetProperty(x => x.StockConfirmedState, OfferConfirmedStates.Ambiguous).SetProperty(x => x.StockConfirmedAt, sentAt).SetProperty(x => x.NeedsSend, true)
            .SetProperty(x => x.CreatedAt, sentAt.AddDays(-1)));
        return seed;
    }

    private static NightlyReadRow Read(Seeded seed, decimal? stock, string outcome = MarketplaceComparisonOutcomes.Same) =>
        new(seed.VariantId, outcome, [new NightlyReadCell(MarketplaceComparisonFields.Stock, outcome, stock, stock, null), new NightlyReadCell(MarketplaceComparisonFields.SalePrice, "SAME", 120m, 120m, null)], null);

    private async Task ObserveReadAsync(Seeded seed, IReadOnlyList<NightlyReadRow> rows, DateTimeOffset? readStartedAt, Guid? run = null)
    {
        await using var db = fixture.CreateContext();
        await Shadow.RecordObservedAsync(db, seed.TenantId, seed.ConnectionId, run ?? Guid.CreateVersion7(), rows, fixture.Now, CancellationToken.None, readStartedAt);
    }

    // The deep nightly read began after the lane's last send and saw 7: the lane is trusted (OBSERVED), its value, version, code
    // and time as they were, nothing due; one VERIFIED row. The scan's third number counts it before and not after.
    [PostgreSqlFact]
    public async Task ADeepReadThatSawTheConfirmedValueAfterTheLastSendClearsAnAmbiguousLane()
    {
        var seed = await AmbiguousAsync();
        var held = await StateAsync(seed);
        await using (var db = fixture.CreateContext())
        {
            var scan = Assert.Single(await OfferWriteMirrorAudit.ScanAsync(db, CancellationToken.None, seed.TenantId));
            Assert.Equal((0L, 0L, 1L), (scan.StockParted, scan.PriceParted, scan.StuckUncertain));
        }
        var before = await PipelineSnapshotAsync(seed, results: true);
        var run = Guid.CreateVersion7();
        await ObserveReadAsync(seed, [Read(seed, 7.00m)], fixture.Now.AddHours(-1), run);

        var state = await StateAsync(seed);
        Assert.Equal((OfferConfirmedStates.Observed, false), (state.StockConfirmedState, state.NeedsSend));
        Assert.Equal((held.StockConfirmed, held.StockConfirmedVersion, held.StockConfirmedCode, held.StockConfirmedAt), (state.StockConfirmed, state.StockConfirmedVersion, state.StockConfirmedCode, state.StockConfirmedAt));
        Assert.Equal((held.PriceConfirmedState, held.PriceConfirmedSale), (state.PriceConfirmedState, state.PriceConfirmedSale));
        var verdict = Assert.Single(await DiffsAsync(seed), x => x.Kind == OfferWriteShadowDiffKinds.AmbiguousVsObserved);
        Assert.Equal($"STOCK:run:{run}", verdict.Fingerprint);
        using (var detail = JsonDocument.Parse(verdict.Detail!))
            Assert.Equal("VERIFIED", detail.RootElement.GetProperty("verdict").GetString());
        Assert.Equal(before, await PipelineSnapshotAsync(seed, results: true));
        await using (var db = fixture.CreateContext())
        {
            var scan = Assert.Single(await OfferWriteMirrorAudit.ScanAsync(db, CancellationToken.None, seed.TenantId));
            Assert.Equal((0L, 0L, 0L), (scan.StockParted, scan.PriceParted, scan.StuckUncertain));
            Assert.False(await db.IntegrationJobs.AnyAsync(x => x.TenantId == seed.TenantId));
        }
    }

    // Each failing condition leaves the lane AMBIGUOUS: another value (a DIFFERENT row: a real difference), no value read, a read
    // that began before the lane's last answer, a send during the read (the race), a second listing, and any read not passed as
    // the deep one (readStartedAt null: the hourly cycle never passes it). The pipeline's record never moves.
    [PostgreSqlFact]
    public async Task AnAmbiguousLaneStaysUnlessTheDeepReadProvesItsValue()
    {
        var seed = await AmbiguousAsync();
        var before = await PipelineSnapshotAsync(seed, results: true);
        var start = fixture.Now.AddHours(-1);
        await ObserveReadAsync(seed, [Read(seed, 7m)], readStartedAt: null);
        await ObserveReadAsync(seed, [Read(seed, 6m, MarketplaceComparisonOutcomes.Different)], start);
        await ObserveReadAsync(seed, [Read(seed, null, MarketplaceComparisonOutcomes.Unreadable)], start);
        await ObserveReadAsync(seed, [Read(seed, 7m)], fixture.Now.AddHours(-4));
        await ObserveReadAsync(seed, [Read(seed, 7m), Read(seed, 7m, MarketplaceComparisonOutcomes.SecondListing)], start);
        Assert.Equal(OfferConfirmedStates.Ambiguous, (await StateAsync(seed)).StockConfirmedState);
        var verdicts = (await DiffsAsync(seed)).Where(x => x.Kind == OfferWriteShadowDiffKinds.AmbiguousVsObserved).ToList();
        using (var detail = JsonDocument.Parse(Assert.Single(verdicts).Detail!))
            Assert.Equal(("DIFFERENT", "7", "6"), (detail.RootElement.GetProperty("verdict").GetString(), detail.RootElement.GetProperty("confirmed").GetString(), detail.RootElement.GetProperty("observed").GetString()));
        Assert.Equal(before, await PipelineSnapshotAsync(seed, results: true));

        // The race: a send of the offer went (here: was answered) after the read began; the read proves nothing.
        var job = Guid.CreateVersion7();
        await SendLogAsync(seed, job, 7m, null, PriceStockSendResults.Applied);
        await using (var db = fixture.CreateContext())
            await db.PriceStockSendLogs.Where(x => x.JobId == job).ExecuteUpdateAsync(set => set
                .SetProperty(x => x.ShadowResult, PriceStockSendResults.Applied).SetProperty(x => x.CompletedAt, start.AddMinutes(10)).SetProperty(x => x.CreatedAt, start.AddMinutes(-5)));
        await ObserveReadAsync(seed, [Read(seed, 7m)], start);
        Assert.Equal(OfferConfirmedStates.Ambiguous, (await StateAsync(seed)).StockConfirmedState);
        // Answered within the 15-minute margin before the read began: a lagging read may not show it yet, so no proof either.
        await using (var db = fixture.CreateContext())
            await db.PriceStockSendLogs.Where(x => x.JobId == job).ExecuteUpdateAsync(set => set.SetProperty(x => x.CompletedAt, start.AddMinutes(-1)));
        await ObserveReadAsync(seed, [Read(seed, 7m)], start);
        Assert.Equal(OfferConfirmedStates.Ambiguous, (await StateAsync(seed)).StockConfirmedState);
        // A send still out (not folded) blocks it as well, until it is answered before the next read.
        await using (var db = fixture.CreateContext())
            await db.PriceStockSendLogs.Where(x => x.JobId == job).ExecuteUpdateAsync(set => set
                .SetProperty(x => x.CreatedAt, start.AddMinutes(-30)).SetProperty(x => x.CompletedAt, start.AddMinutes(-20)).SetProperty(x => x.ShadowResult, (string?)null));
        await ObserveReadAsync(seed, [Read(seed, 7m)], start);
        Assert.Equal(OfferConfirmedStates.Ambiguous, (await StateAsync(seed)).StockConfirmedState);
        await using (var db = fixture.CreateContext())
            await db.PriceStockSendLogs.Where(x => x.JobId == job).ExecuteUpdateAsync(set => set.SetProperty(x => x.ShadowResult, PriceStockSendResults.Applied));
        await ObserveReadAsync(seed, [Read(seed, 7m)], start);
        Assert.Equal(OfferConfirmedStates.Observed, (await StateAsync(seed)).StockConfirmedState);
    }

    // UNKNOWN (and any state but AMBIGUOUS) is never touched by a read, however equal.
    [PostgreSqlFact]
    public async Task AReadNeverTouchesAnUnknownLane()
    {
        var seed = await AmbiguousAsync();
        await using (var db = fixture.CreateContext())
            await db.OfferWriteStates.Where(x => x.OfferId == seed.OfferId).ExecuteUpdateAsync(set => set.SetProperty(x => x.StockConfirmedState, OfferConfirmedStates.Unknown));
        var held = await StateAsync(seed);
        await ObserveReadAsync(seed, [Read(seed, 7m)], fixture.Now.AddHours(-1));
        var state = await StateAsync(seed);
        Assert.Equal((OfferConfirmedStates.Unknown, held.NeedsSend), (state.StockConfirmedState, state.NeedsSend));
        Assert.DoesNotContain(await DiffsAsync(seed), x => x.Kind == OfferWriteShadowDiffKinds.AmbiguousVsObserved);
        await using (var db = fixture.CreateContext())
            Assert.Equal(1L, Assert.Single(await OfferWriteMirrorAudit.ScanAsync(db, CancellationToken.None, seed.TenantId)).StuckUncertain);
        // A lane that became UNKNOWN just now (an uncertain answer, its confirmation hours old) is not stuck yet: its age is
        // that of its last answer in the send log.
        await SendLogAsync(seed, Guid.CreateVersion7(), 7m, null, PriceStockSendResults.Unknown, "PRICE_INVENTORY_LINE_UNCONFIRMED");
        await using (var db = fixture.CreateContext())
            Assert.Equal(0L, Assert.Single(await OfferWriteMirrorAudit.ScanAsync(db, CancellationToken.None, seed.TenantId)).StuckUncertain);
    }

    // Option E compares prices only in one currency: the same numbers sent once in TRY and once in another currency within a
    // day stay an overlap (AMBIGUOUS); in one currency they are a duplicate (CONFIRMED).
    [PostgreSqlFact]
    public async Task SamePricesInTwoCurrenciesStayAnOverlap()
    {
        foreach (var otherCurrency in new[] { "USD", "TRY" })
        {
            var seed = await SeedAsync();
            await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
            var reconcile = Guid.CreateVersion7();
            var manual = Guid.CreateVersion7();
            var first = await TriggeredSendAsync(seed, reconcile, 5m, "RECONCILE");
            var second = await TriggeredSendAsync(seed, manual, 5m, "MANUAL_STOCK");
            await using (var db = fixture.CreateContext())
            {
                await db.PriceStockSendLogs.Where(x => x.Id == first || x.Id == second).ExecuteUpdateAsync(set => set.SetProperty(x => x.NewSalePrice, 120m).SetProperty(x => x.NewListPrice, 150m));
                await db.PriceStockSendLogs.Where(x => x.Id == second).ExecuteUpdateAsync(set => set.SetProperty(x => x.Currency, otherCurrency));
            }
            await RecordJobAsync(seed, reconcile);
            await RecordJobAsync(seed, manual);
            var state = await StateAsync(seed);
            var mixed = otherCurrency != "TRY";
            Assert.Equal((OfferInFlightPhases.Duplicate, mixed ? OfferInFlightPhases.Overlapped : OfferInFlightPhases.Duplicate), (state.StockInFlightPhase, state.PriceInFlightPhase));
            foreach (var (row, job) in new[] { (second, manual), (first, reconcile) })
            {
                await SettleSendLogAsync(row, PriceStockSendResults.Applied);
                await RecordJobAsync(seed, job);
            }
            state = await StateAsync(seed);
            Assert.Equal((OfferConfirmedStates.Confirmed, mixed ? OfferConfirmedStates.Ambiguous : OfferConfirmedStates.Confirmed), (state.StockConfirmedState, state.PriceConfirmedState));
        }
    }

    // A price lane is proved by its sale AND its list price, both read; one of them unread proves nothing.
    [PostgreSqlFact]
    public async Task AnAmbiguousPriceIsClearedOnlyWhenSaleAndListWereReadEqual()
    {
        var seed = await AmbiguousAsync();
        var sentAt = fixture.Now.AddHours(-3);
        await using (var db = fixture.CreateContext())
            await db.OfferWriteStates.Where(x => x.OfferId == seed.OfferId).ExecuteUpdateAsync(set => set
                .SetProperty(x => x.StockConfirmedState, OfferConfirmedStates.Confirmed).SetProperty(x => x.PriceConfirmedState, OfferConfirmedStates.Ambiguous)
                .SetProperty(x => x.PriceConfirmedCode, Barcode).SetProperty(x => x.PriceConfirmedAt, sentAt));
        NightlyReadRow Priced(decimal? list) => new(seed.VariantId, MarketplaceComparisonOutcomes.Same,
            [new NightlyReadCell(MarketplaceComparisonFields.SalePrice, "SAME", 120m, 120m, null), new NightlyReadCell(MarketplaceComparisonFields.ListPrice, list is null ? "UNREADABLE" : "SAME", 150m, list, null)], null);
        var start = fixture.Now.AddHours(-1);
        await ObserveReadAsync(seed, [Priced(null)], start);
        await ObserveReadAsync(seed, [Priced(140m)], start);
        Assert.Equal(OfferConfirmedStates.Ambiguous, (await StateAsync(seed)).PriceConfirmedState);
        await ObserveReadAsync(seed, [Priced(150m)], start);
        var state = await StateAsync(seed);
        Assert.Equal((OfferConfirmedStates.Observed, 120m, 150m), (state.PriceConfirmedState, state.PriceConfirmedSale!.Value, state.PriceConfirmedList!.Value));
    }
}
