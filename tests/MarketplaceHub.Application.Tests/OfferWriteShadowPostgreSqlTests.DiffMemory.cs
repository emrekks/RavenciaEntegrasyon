using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The shadow does not ask the database again for a measurement row of a lasting condition it has seen committed
// (OfferWriteDiffMemory): the same IDLE_ON_LEGACY row came back on every build and the unique index dropped it, one round trip
// each. A new fingerprint is still written at once, a fold that failed is tried again, and the shadow's states and the offer
// are the same with and without the memory (nothing it skips can reach a send).
public sealed partial class OfferWriteShadowPostgreSqlTests
{
    private static OfferWriteShadow NewShadow(OfferWriteDiffMemory? memory = null, Func<Task>? beforeWrite = null) =>
        new(true, null, TimeSpan.FromSeconds(10)) { DiffMemory = memory ?? new OfferWriteDiffMemory(), BeforeWrite = beforeWrite };

    private async Task RecordWithAsync(OfferWriteShadow shadow, OfferWriteObservations observations)
    {
        await using var db = fixture.CreateContext();
        await shadow.RecordDesiredAsync(db, observations, CancellationToken.None);
    }

    [PostgreSqlFact]
    public async Task ALastingConditionIsNotWrittenAgainWhileTheShadowRemembersItAndNeverChangesTheStateOrTheOffer()
    {
        var seed = await SeedAsync();
        var offerBefore = await OfferAsync(seed);
        var remembering = NewShadow();
        await RecordWithAsync(remembering, await ObserveAsync(seed, decision: true));
        var first = await DiffsAsync(seed);
        Assert.Contains(first, x => x.Kind == OfferWriteShadowDiffKinds.IdleOnLegacy && x.Fingerprint == "STOCK:LEGACY_EQUALS_DESIRED:v1:LEGACY");
        Assert.Contains(first, x => x.Kind == OfferWriteShadowDiffKinds.IdleOnLegacy && x.Fingerprint == "PRICE:LEGACY_EQUALS_DESIRED:v1:LEGACY");
        var stateAfterFirst = await StateAsync(seed);

        // The rows go (the retention, a hand clean-up); the same build again asks the database for nothing: they stay gone.
        await using (var db = fixture.CreateContext())
            await db.OfferWriteShadowDiffs.Where(x => x.TenantId == seed.TenantId).ExecuteDeleteAsync();
        await RecordWithAsync(remembering, await ObserveAsync(seed, decision: true));
        Assert.Empty(await DiffsAsync(seed));
        Assert.True(remembering.DiffMemory.Skipped >= 2);

        // A shadow with no memory (a restarted process) writes them again, and states and offer are the same either way.
        await RecordWithAsync(NewShadow(), await ObserveAsync(seed, decision: true));
        var again = await DiffsAsync(seed);
        Assert.Equal(first.Select(x => (x.Kind, x.Fingerprint)).Order(), again.Select(x => (x.Kind, x.Fingerprint)).Order());
        var stateAfterRestart = await StateAsync(seed);
        Assert.Equal((stateAfterFirst.Version, stateAfterFirst.StockDesiredVersion, stateAfterFirst.PriceDesiredVersion, stateAfterFirst.NeedsSend),
            (stateAfterRestart.Version, stateAfterRestart.StockDesiredVersion, stateAfterRestart.PriceDesiredVersion, stateAfterRestart.NeedsSend));
        Assert.Equal(offerBefore, await OfferAsync(seed));
    }

    [PostgreSqlFact]
    public async Task ANewFingerprintIsWrittenAtOnceEvenWhileTheOldOnesAreRemembered()
    {
        var seed = await SeedAsync();
        var shadow = NewShadow();
        await RecordWithAsync(shadow, await ObserveAsync(seed, decision: true));
        Assert.DoesNotContain(await DiffsAsync(seed), x => x.Fingerprint.Contains(":v2:", StringComparison.Ordinal));
        // The desired stock moves (version 2): the pipeline sent nothing, the model holds the lane due: a different row.
        await SetAvailableAsync(seed, 6m, 4);
        await RecordWithAsync(shadow, await ObserveAsync(seed, decision: true));
        var rows = await DiffsAsync(seed);
        Assert.Contains(rows, x => x.Kind == OfferWriteShadowDiffKinds.LegacySettledShadowDue && x.Fingerprint.StartsWith("STOCK:", StringComparison.Ordinal) && x.Fingerprint.Contains(":v2:", StringComparison.Ordinal));
        // The v1 rows are still the only ones of their kind: nothing was written twice.
        Assert.Equal(rows.Count, rows.Select(x => (x.Kind, x.Fingerprint)).Distinct().Count());
    }

    [PostgreSqlFact]
    public async Task AFoldThatFailedBeforeItsCommitLeavesNothingRemembered()
    {
        var seed = await SeedAsync();
        var memory = new OfferWriteDiffMemory();
        var failing = NewShadow(memory, () => throw new InvalidOperationException("the fold fails after reading its rows"));
        await RecordWithAsync(failing, await ObserveAsync(seed, decision: true));
        Assert.Equal(1L, failing.Failures);
        Assert.Empty(await DiffsAsync(seed));
        Assert.Equal(0, memory.Count);
        // The next build, on the same memory, still writes them.
        await RecordWithAsync(NewShadow(memory), await ObserveAsync(seed, decision: true));
        Assert.Contains(await DiffsAsync(seed), x => x.Kind == OfferWriteShadowDiffKinds.IdleOnLegacy);
        Assert.True(memory.Count >= 2);
    }
}
