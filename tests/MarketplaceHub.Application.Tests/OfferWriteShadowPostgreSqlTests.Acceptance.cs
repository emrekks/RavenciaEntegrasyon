using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Offer write model F2, slice 2: the acceptance switch through the real composer (Trendyol). Exactly the send an accepted reason
// covers disappears, nothing is settled for it (its mark stays due), and nothing else changes: another reason, an ignored name,
// a held price or the switch empty send as legacy does.
public sealed partial class OfferWriteShadowPostgreSqlTests
{
    private static OfferWriteModel Accepting(string? accept, Func<CancellationToken, Task>? guards = null, TimeSpan? timeout = null) => new(true, null, timeout ?? TimeSpan.FromSeconds(10))
    {
        BeforeAcceptGuards = guards,
        Mirror = true,
        DecideFrom = new HashSet<string>(StringComparer.Ordinal) { "TRENDYOL" },
        Accept = accept is null ? new Dictionary<string, string>() : new Dictionary<string, string> { ["TRENDYOL"] = accept }
    };

    private async Task<(ServiceResult<PriceInventoryDraft> Draft, long Accepted)> BuildWithAsync(Seeded seed, string? accept, IReadOnlyCollection<Guid>? heldPrices = null, OfferWriteModel? given = null)
    {
        var shadow = given ?? Accepting(accept);
        using var scope = PostgreSqlTenantIsolationFixture.UseService(shadow);
        await using var db = fixture.CreateContext();
        var draft = await new PriceInventoryComposer(db, new OfferWriteObservations()).BuildAsync(seed.TenantId, seed.ConnectionId, new() { Automatic = true, PriceHeldVariantIds = heldPrices }, CancellationToken.None);
        return (draft, shadow.DecisionAccepted);
    }

    private async Task ConfirmModelAsync(Seeded seed)
    {
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        await using var db = fixture.CreateContext();
        await db.OfferWriteStates.Where(x => x.OfferId == seed.OfferId).ExecuteUpdateAsync(set => set
            .SetProperty(x => x.StockConfirmedState, OfferConfirmedStates.Confirmed).SetProperty(x => x.PriceConfirmedState, OfferConfirmedStates.Confirmed));
    }

    private async Task<long?> StockMarkAsync(Seeded seed)
    {
        await using var db = fixture.CreateContext();
        return await db.ChannelOffers.AsNoTracking().Where(x => x.Id == seed.OfferId).Select(x => x.LastStockProjectionVersion).SingleAsync();
    }

    // Review of 14 Dec 2026 (M2): a confirmed stock is our last applied send, not the marketplace's value today (its own stock
    // changes never reach CONFIRMED). The model confirmed 5, the stock mark is due (legacy sends 5 again): with every reason accepted
    // the stock still goes, exactly as legacy sends it.
    [PostgreSqlFact]
    public async Task AConfirmedStockIsNeverAcceptedTheStockStillGoes()
    {
        var seed = await SeedAsync(available: 5m);
        await ConfirmModelAsync(seed);
        await using (var db = fixture.CreateContext())
            await db.ChannelOffers.Where(x => x.Id == seed.OfferId).ExecuteUpdateAsync(set => set.SetProperty(x => x.LastStockProjectionVersion, (long?)null));

        var legacy = await BuildWithAsync(seed, null);
        var line = Assert.Single(legacy.Draft.Value!.Lines);
        Assert.Equal((5m, false, false), (line.Quantity, line.QuantityOmitted, line.PriceOmitted));
        foreach (var accept in new[] { "", OfferWriteDecision.ValueAlreadyConfirmed, $"{OfferWriteDecision.ValueAlreadyConfirmed},{OfferWriteDecision.InFlightCarriesValue}", "VALUE_EQUALS_LEGACY,BOGUS" })
        {
            var same = await BuildWithAsync(seed, accept);
            Assert.Equal((legacy.Draft.Value.PayloadJson, 0L), (same.Draft.Value!.PayloadJson, same.Accepted));
        }
    }

    // The price lane keeps VALUE_ALREADY_CONFIRMED: the model confirmed 120/150 and the price mark is cleared (legacy sends the same
    // price again). Accepted, exactly that send disappears and nothing is settled; another reason, a held price or the switch
    // empty send as legacy does.
    [PostgreSqlFact]
    public async Task AnAcceptedConfirmedPriceLeavesOutOnlyThatSendAndSettlesNothing()
    {
        var seed = await SeedAsync(available: 5m);
        await ConfirmModelAsync(seed);
        await using (var db = fixture.CreateContext())
            await db.ChannelOffers.Where(x => x.Id == seed.OfferId).ExecuteUpdateAsync(set => set.SetProperty(x => x.LastPriceHash, (string?)null));

        var legacy = await BuildWithAsync(seed, null);
        var line = Assert.Single(legacy.Draft.Value!.Lines);
        Assert.Equal((true, false, 120m), (line.QuantityOmitted, line.PriceOmitted, line.SalePrice));
        foreach (var accept in new[] { "", OfferWriteDecision.InFlightCarriesValue, "VALUE_EQUALS_LEGACY,REFUSED,BOGUS" })
        {
            var same = await BuildWithAsync(seed, accept);
            Assert.Equal((legacy.Draft.Value.PayloadJson, 0L), (same.Draft.Value!.PayloadJson, same.Accepted));
        }
        var held = await BuildWithAsync(seed, OfferWriteDecision.ValueAlreadyConfirmed, [seed.VariantId]);
        Assert.Equal(0L, held.Accepted);

        var accepted = await BuildWithAsync(seed, $"{OfferWriteDecision.ValueAlreadyConfirmed},{OfferWriteDecision.InFlightCarriesValue}");
        Assert.Equal(("NO_EXTERNAL_CHANGES", 1L), (accepted.Draft.Error?.Code, accepted.Accepted));
        await using (var db = fixture.CreateContext())
            Assert.Null(await db.ChannelOffers.AsNoTracking().Where(x => x.Id == seed.OfferId).Select(x => x.LastPriceHash).SingleAsync());
    }

    // 6 is on its way in a send whose job is still queued; legacy sends 6 a second time. Accepted, the second send is left out
    // (nothing settled). The same send in flight on a job that is over (dead, cancelled) is not on its way: 6 goes.
    [PostgreSqlFact]
    public async Task AnAcceptedInFlightValueLeavesTheSecondSendOutOnlyWhileItsJobRuns()
    {
        var seed = await SeedAsync(available: 5m);
        await ConfirmModelAsync(seed);
        var job = Guid.CreateVersion7();
        await using (var db = fixture.CreateContext())
        {
            db.IntegrationJobs.Add(new IntegrationJob { Id = job, TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, JobType = MarketplaceJobTypes.PriceInventorySync, PayloadJson = "{}", PayloadVersion = 1, PayloadHash = "h", JobDedupKey = $"ows-acc:{job:N}", EffectIdempotencyKey = $"ows-acc:{job:N}", Status = JobStatus.Pending, AvailableAt = fixture.Now, CorrelationId = "ows", CreatedAt = fixture.Now, Version = 1 }.Stamped());
            await db.SaveChangesAsync();
            await db.InventoryItems.Where(x => x.VariantId == seed.VariantId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Available, 6m).SetProperty(x => x.OnHand, 6m).SetProperty(x => x.ProjectionVersion, 4L));
            await db.OfferWriteStates.Where(x => x.OfferId == seed.OfferId).ExecuteUpdateAsync(set => set
                .SetProperty(x => x.StockInFlightJobId, job).SetProperty(x => x.StockInFlightValue, 6m).SetProperty(x => x.StockInFlightVersion, 2L)
                .SetProperty(x => x.StockInFlightPhase, OfferInFlightPhases.Submitted).SetProperty(x => x.StockInFlightAt, fixture.Now.ToUniversalTime()));
        }
        var legacy = await BuildWithAsync(seed, null);
        Assert.Equal((6m, false), (Assert.Single(legacy.Draft.Value!.Lines).Quantity, legacy.Draft.Value.Lines[0].QuantityOmitted));
        var other = await BuildWithAsync(seed, OfferWriteDecision.ValueAlreadyConfirmed);
        Assert.Equal((legacy.Draft.Value.PayloadJson, 0L), (other.Draft.Value!.PayloadJson, other.Accepted));
        var accepted = await BuildWithAsync(seed, OfferWriteDecision.InFlightCarriesValue);
        Assert.Equal(("NO_EXTERNAL_CHANGES", 1L), (accepted.Draft.Error?.Code, accepted.Accepted));
        Assert.Equal(3L, await StockMarkAsync(seed));

        foreach (var ended in new[] { JobStatus.Dead, JobStatus.Cancelled, JobStatus.Succeeded })
        {
            await using (var db = fixture.CreateContext())
                await db.IntegrationJobs.Where(x => x.Id == job).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, ended));
            var over = await BuildWithAsync(seed, OfferWriteDecision.InFlightCarriesValue);
            Assert.Equal((legacy.Draft.Value.PayloadJson, 0L), (over.Draft.Value!.PayloadJson, over.Accepted));
        }
    }

    // Re-review of 14 Dec 2026: the guards an accepted reason needs (open price refusals, the in-flight jobs' states) are read on the
    // shadow's own connection with its timeout. A read that fails or runs past it fails open toward sending: that build accepts no
    // reason, so with both reasons listed the request is byte for byte legacy's, and the build itself does not fail.
    [PostgreSqlFact]
    public async Task AGuardReadThatFailsOrTimesOutAcceptsNothingAndTheBuildSendsAsLegacy()
    {
        var seed = await SeedAsync(available: 5m);
        await ConfirmModelAsync(seed);
        await using (var db = fixture.CreateContext())
            await db.ChannelOffers.Where(x => x.Id == seed.OfferId).ExecuteUpdateAsync(set => set.SetProperty(x => x.LastPriceHash, (string?)null));
        var both = $"{OfferWriteDecision.ValueAlreadyConfirmed},{OfferWriteDecision.InFlightCarriesValue}";
        var legacy = await BuildWithAsync(seed, null);
        Assert.Single(legacy.Draft.Value!.Lines);
        // The same build with the guards readable accepts (the price line goes no more): the failing reads below change exactly that.
        Assert.Equal(1L, (await BuildWithAsync(seed, both)).Accepted);

        var failing = Accepting(both, _ => throw new InvalidOperationException("guards down"));
        var failed = await BuildWithAsync(seed, both, given: failing);
        Assert.Equal((legacy.Draft.Value.PayloadJson, 0L, 1L), (failed.Draft.Value!.PayloadJson, failed.Accepted, failing.DecisionReadFailures));

        var hanging = Accepting(both, token => Task.Delay(TimeSpan.FromSeconds(30), token), TimeSpan.FromMilliseconds(300));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var timedOut = await BuildWithAsync(seed, both, given: hanging);
        Assert.Equal((legacy.Draft.Value.PayloadJson, 0L, 1L), (timedOut.Draft.Value!.PayloadJson, timedOut.Accepted, hanging.DecisionReadFailures));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"{watch.Elapsed}");
    }
}
