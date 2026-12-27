using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Offer write model F4b, review of 20 Dec 2026, through the real composer (Trendyol):
// - a lane AMBIGUOUS behind an older send that never reported (OverlapPending) goes again within the retry bound and waits past
//   it: every send of the offer in the last day counts, whatever its answer, so such a lane is not sent every round;
// - a first price by the model row alone (the model knows no confirmed price, LastSent* does) goes, and the SUBMIT rebuild, which reads
//   no model row, is the same request.
public sealed partial class OfferWriteShadowPostgreSqlTests
{
    // Sends of the seed's offer, the oldest first, a second apart and all within the last day, each by its own job. doubt: the job's
    // recorded choice says the model sent the stock for its doubt alone (OfferModelChoice.DoubtStock); else an ordinary send.
    private async Task AddSendsAsync(Seeded seed, string result, bool doubt, params decimal[] quantities)
    {
        await using var db = fixture.CreateContext();
        // Relative to now, so a later call's sends are newer than an earlier call's.
        var first = DateTimeOffset.UtcNow.AddSeconds(-quantities.Length);
        for (var i = 0; i < quantities.Length; i++)
        {
            var job = Guid.CreateVersion7();
            var payload = new PriceInventoryJobPayload(job, seed.ConnectionId, "POLL", "h", "{}", [], null, null, Automatic: true,
                ModelChoices: doubt ? [new OfferModelChoice(seed.OfferId, true, false, DoubtStock: true)] : null);
            db.IntegrationJobs.Add(new IntegrationJob { Id = job, TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, JobType = MarketplaceJobTypes.PriceInventorySync, PayloadJson = System.Text.Json.JsonSerializer.Serialize(payload), PayloadVersion = 1, PayloadHash = "h", JobDedupKey = $"ows-send:{job:N}", EffectIdempotencyKey = $"ows-send:{job:N}", Status = JobStatus.Succeeded, AvailableAt = fixture.Now, CorrelationId = "ows", CreatedAt = fixture.Now, Version = 1 }.Stamped());
            db.PriceStockSendLogs.Add(new PriceStockSendLog
            {
                Id = Guid.CreateVersion7(),
                TenantId = seed.TenantId,
                ConnectionId = seed.ConnectionId,
                PlatformCode = "TRENDYOL",
                JobId = job,
                VariantId = seed.VariantId,
                OfferId = seed.OfferId,
                Barcode = Barcode,
                NewQuantity = quantities[i],
                Currency = "TRY",
                Trigger = "test",
                Result = result,
                CreatedAt = first.AddSeconds(i)
            });
        }
        await db.SaveChangesAsync();
    }

    [PostgreSqlFact]
    public async Task AnAmbiguousLaneBehindASendThatNeverReportedGoesAgainOnlyWithinTheRetryBound()
    {
        var seed = await SeedAsync(available: 5m);
        await ConfirmModelAsync(seed);
        await using (var db = fixture.CreateContext())
            await db.OfferWriteStates.Where(x => x.OfferId == seed.OfferId).ExecuteUpdateAsync(set => set
                .SetProperty(x => x.StockConfirmedState, OfferConfirmedStates.Ambiguous).SetProperty(x => x.StockOverlapPending, true));

        // F4c: 5 also rode along ordinary sends before it fell into doubt (never counted); then two resends of 5 for its doubt.
        await AddSendsAsync(seed, PriceStockSendResults.Applied, false, 2m, 3m, 4m, 5m, 5m, 5m, 5m);
        await AddSendsAsync(seed, PriceStockSendResults.Applied, true, 5m, 5m);
        var within = await BuildWithAsync(seed, Both);
        Assert.Equal((5m, false), (Assert.Single(within.Draft.Value!.Lines).Quantity, within.Draft.Value.Lines[0].QuantityOmitted));

        // A third resend of 5 that left the lane AMBIGUOUS again: the bound is spent, the lane waits for the nightly read.
        await AddSendsAsync(seed, PriceStockSendResults.Applied, true, 5m);
        Assert.Equal("NO_EXTERNAL_CHANGES", (await BuildWithAsync(seed, Both)).Draft.Error?.Code);
    }

    // The retry bound read fails (the shadow's connection refuses): the build sends nothing for the doubt alone (legacy's answer)
    // and still builds; the failure is counted.
    [PostgreSqlFact]
    public async Task ARetryBoundThatCannotBeReadSendsNothingForTheDoubtAlone()
    {
        var seed = await SeedAsync(available: 5m);
        await ConfirmModelAsync(seed);
        await using (var db = fixture.CreateContext())
            await db.OfferWriteStates.Where(x => x.OfferId == seed.OfferId).ExecuteUpdateAsync(set => set.SetProperty(x => x.StockConfirmedState, OfferConfirmedStates.Unknown));
        // No reason accepted, so the only read the hook fails is the retry bound's.
        var failing = Accepting(null, _ => throw new InvalidOperationException("send log down"));
        var built = await BuildWithAsync(seed, null, given: failing);
        Assert.Equal("NO_EXTERNAL_CHANGES", built.Draft.Error?.Code);
        Assert.Equal(1L, failing.DecisionReadFailures);
    }

    // The model row knows no confirmed price (its baseline was written, LastSent* was not cleared, or the other way round) while
    // LastSent* confirms 120 for the barcode: a first price by the model alone goes with the stock, and the SUBMIT rebuild, which reads
    // no model row, is the queued request.
    [PostgreSqlFact]
    public async Task AFirstPriceByTheModelAlone_GoesTheSameInTheSubmitRebuild()
    {
        var seed = await SeedAsync(available: 5m);
        await ConfirmModelAsync(seed);
        await using (var db = fixture.CreateContext())
        {
            await db.OfferWriteStates.Where(x => x.OfferId == seed.OfferId).ExecuteUpdateAsync(set => set
                .SetProperty(x => x.PriceConfirmedState, OfferConfirmedStates.None).SetProperty(x => x.PriceConfirmedSale, (decimal?)null)
                .SetProperty(x => x.PriceConfirmedList, (decimal?)null).SetProperty(x => x.PriceConfirmedCode, (string?)null));
            await db.InventoryItems.Where(x => x.VariantId == seed.VariantId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Available, 6m).SetProperty(x => x.OnHand, 6m).SetProperty(x => x.ProjectionVersion, 4L));
        }

        var queued = (await BuildWithAsync(seed, Both)).Draft.Value!;
        var line = Assert.Single(queued.Lines);
        Assert.Equal((6m, false, false), (line.Quantity, line.PriceOmitted, line.PriceHeld));

        using var scope = PostgreSqlTenantIsolationFixture.UseService(Accepting(Both));
        await using var after = fixture.CreateContext();
        var rebuilt = await new PriceInventoryComposer(after, new OfferWriteObservations().ForRebuild()).BuildAsync(seed.TenantId, seed.ConnectionId,
            new() { Automatic = true, ReplayModelChoices = queued.ModelChoices ?? [] }, CancellationToken.None);
        Assert.Equal(queued.PayloadHash, rebuilt.Value!.PayloadHash);
    }
}
