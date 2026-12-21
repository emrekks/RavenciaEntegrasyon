using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Offer write model, phase F1 (the mirror): the model's confirmed values written in the pipeline's own transaction beside
// LastSent*, isolated under a savepoint, held against LastSent* lane by lane (OfferModelAgreement), and the hourly count of the
// offers without a code. That the mirror changes nothing a job sends or stores is pinned by the price/stock goldens run with it on
// (PriceStockJobGoldenPostgreSqlTests, PriceInventorySyncCharacterizationPostgreSqlTests).
public sealed partial class OfferWriteShadowPostgreSqlTests
{
    private static OfferWriteModel NewMirror() => new(true, null, TimeSpan.FromSeconds(10)) { Mirror = true };

    // The pipeline's save of a polled answer, through the production entry (OfferWriteModelSave, what PriceStockService's
    // SaveResultsAsync calls): the send log row settled and the offer's LastSent* written, then the save with the mirror. The
    // production code opens its transaction and commits; callerTransaction: the caller already holds one (nested), and commits
    // it or not. Returns the send log rows the mirror folded.
    private async Task<int> SaveResultAsync(Seeded seed, Guid job, Guid rowId, string result, OfferWriteModel shadow, decimal? sentQuantity = null, decimal? sentSale = null,
        string? errorCode = null, IReadOnlyDictionary<Guid, OfferLaneVerdict>? verdicts = null, bool commit = true, bool callerTransaction = false, CancellationToken cancellationToken = default, Func<AppDbContext, Task>? afterSave = null)
    {
        await using var db = fixture.CreateContext();
        var folded = await SaveResultOnAsync(db, seed, job, rowId, result, shadow, sentQuantity, sentSale, errorCode, verdicts, commit, callerTransaction, cancellationToken, afterSave);
        return folded;
    }

    private async Task<int> SaveResultOnAsync(AppDbContext db, Seeded seed, Guid job, Guid rowId, string result, OfferWriteModel shadow, decimal? sentQuantity = null, decimal? sentSale = null,
        string? errorCode = null, IReadOnlyDictionary<Guid, OfferLaneVerdict>? verdicts = null, bool commit = true, bool callerTransaction = false, CancellationToken cancellationToken = default, Func<AppDbContext, Task>? afterSave = null)
    {
        await using var scope = callerTransaction ? await db.Database.BeginTransactionAsync() : null;
        var offer = await db.ChannelOffers.SingleAsync(x => x.Id == seed.OfferId);
        var row = await db.PriceStockSendLogs.SingleAsync(x => x.Id == rowId);
        row.Result = result;
        row.ErrorCode = errorCode;
        row.CompletedAt = fixture.Now;
        if (sentQuantity is { } quantity) (offer.LastSentCode, offer.LastSentQuantity, offer.LastSentAt) = (Barcode, quantity, fixture.Now);
        if (sentSale is { } sale) (offer.LastSentCode, offer.LastSentSalePrice, offer.LastSentListPrice, offer.LastSentAt) = (Barcode, sale, 150m, fixture.Now);
        offer.BumpVersion();
        var before = shadow.Mirrored;
        await OfferWriteModelSave.SaveAsync(db, shadow, seed.TenantId, seed.ConnectionId, job, verdicts, cancellationToken);
        if (afterSave is not null) await afterSave(db);
        if (scope is not null && commit) await scope.CommitAsync();
        return (int)(shadow.Mirrored - before);
    }

    // Stock 6 desired (version 2) and its send submitted by `job`, both folded by the background shadow.
    private async Task<Guid> SubmittedAsync(Seeded seed, Guid job, decimal quantity, decimal? sale = null, long projection = 4)
    {
        await SetAvailableAsync(seed, quantity, projection);
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        var row = await SendLogAsync(seed, job, quantity, sale, PriceStockSendResults.Submitted);
        await RecordJobAsync(seed, job);
        return row;
    }

    // The lanes where the model's confirmed value and LastSent* part (OfferModelAgreement), for the seed's tenant.
    private async Task<(long Stock, long Price)> PartedAsync(Seeded seed)
    {
        await using var db = fixture.CreateContext();
        return await OfferModelAgreement.PartedLanesAsync(db, seed.TenantId);
    }

    [PostgreSqlFact]
    public async Task TheMirrorFoldsAJobsResultInThePipelinesTransactionAndTheBackgroundFoldFindsNothingLeft()
    {
        var seed = await SeedAsync();
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        var job = Guid.CreateVersion7();
        var row = await SubmittedAsync(seed, job, 6m);
        Assert.Equal(PriceStockSendResults.Submitted, await ShadowResultAsync(row));
        var mirror = NewMirror();

        Assert.Equal(1, await SaveResultAsync(seed, job, row, PriceStockSendResults.Applied, mirror, sentQuantity: 6m));

        var state = await StateAsync(seed);
        Assert.Null(state.StockInFlightJobId);
        Assert.Equal((6m, OfferConfirmedStates.Confirmed, 2L, Barcode, false), (state.StockConfirmed!.Value, state.StockConfirmedState, state.StockConfirmedVersion!.Value, state.StockConfirmedCode, state.NeedsSend));
        Assert.Equal(PriceStockSendResults.Applied, await ShadowResultAsync(row));
        Assert.Equal((1L, 0L, 0L, 0L, 0L), (mirror.Mirrored, mirror.MirrorLeft, mirror.MirrorSkipped, mirror.MirrorFailures, mirror.MirrorOverBudget));
        // The model and the pipeline's record agree, and the background fold has nothing left to do (the row stays as it is).
        Assert.Equal((0L, 0L), await PartedAsync(seed));
        await RecordJobAsync(seed, job);
        Assert.Equal(state.Version, (await StateAsync(seed)).Version);
    }

    [PostgreSqlFact]
    public async Task ARolledBackSaveLeavesNothingOfTheMirror()
    {
        var seed = await SeedAsync();
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        var job = Guid.CreateVersion7();
        var row = await SubmittedAsync(seed, job, 6m);
        var before = await StateAsync(seed);

        Assert.Equal(1, await SaveResultAsync(seed, job, row, PriceStockSendResults.Applied, NewMirror(), sentQuantity: 6m, commit: false, callerTransaction: true));

        var after = await StateAsync(seed);
        Assert.Equal((before.Version, before.StockInFlightJobId, before.StockConfirmed), (after.Version, after.StockInFlightJobId, after.StockConfirmed));
        Assert.Equal(PriceStockSendResults.Submitted, await ShadowResultAsync(row));
        Assert.Equal(5m, (await OfferAsync(seed)).Sent);
        await using var db = fixture.CreateContext();
        Assert.Equal(PriceStockSendResults.Submitted, await db.PriceStockSendLogs.Where(x => x.Id == row).Select(x => x.Result).SingleAsync());
    }

    [PostgreSqlFact]
    public async Task AMirrorThatFailsIsRolledBackToItsSavepointAndThePipelinesSaveStands()
    {
        var seed = await SeedAsync();
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        var job = Guid.CreateVersion7();
        var row = await SubmittedAsync(seed, job, 6m);
        var mirror = NewMirror();
        await using var holder = new NpgsqlConnection(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION"));
        await holder.OpenAsync();
        await using (var lockTransaction = await holder.BeginTransactionAsync())
        {
            await using (var lockTable = new NpgsqlCommand("LOCK TABLE inventory.offer_write_states IN ACCESS EXCLUSIVE MODE", holder, lockTransaction))
                await lockTable.ExecuteNonQueryAsync();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Assert.Equal(0, await SaveResultAsync(seed, job, row, PriceStockSendResults.Applied, mirror, sentQuantity: 6m));
            // Half a second of lock timeout, never the statement timeout (ten seconds) of the shadow.
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(8), $"{watch.Elapsed}");
            await lockTransaction.RollbackAsync();
        }

        Assert.Equal((0L, 1L), (mirror.Mirrored, mirror.MirrorFailures));
        // What the pipeline saved stands; the model's row was not touched and the result is not marked folded.
        Assert.Equal(6m, (await OfferAsync(seed)).Sent);
        await using (var db = fixture.CreateContext())
            Assert.Equal(PriceStockSendResults.Applied, await db.PriceStockSendLogs.Where(x => x.Id == row).Select(x => x.Result).SingleAsync());
        Assert.Equal(PriceStockSendResults.Submitted, await ShadowResultAsync(row));
        Assert.Equal(job, (await StateAsync(seed)).StockInFlightJobId);
        // The background fold takes it as before the mirror existed.
        await RecordJobAsync(seed, job);
        var state = await StateAsync(seed);
        Assert.Equal((6m, OfferConfirmedStates.Confirmed, PriceStockSendResults.Applied), (state.StockConfirmed!.Value, state.StockConfirmedState, await ShadowResultAsync(row)));
    }

    [PostgreSqlFact]
    public async Task AJobWhoseFoldLockIsHeldIsLeftToTheBackgroundFoldWithoutWaiting()
    {
        var seed = await SeedAsync();
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        var job = Guid.CreateVersion7();
        var row = await SubmittedAsync(seed, job, 6m);
        var mirror = NewMirror();
        await using var other = new NpgsqlConnection(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION"));
        await other.OpenAsync();
        await using (var hold = new NpgsqlCommand("SELECT pg_advisory_lock(hashtextextended(@key, 0))", other))
        {
            hold.Parameters.AddWithValue("key", $"offer-write-shadow:{job:N}");
            await hold.ExecuteNonQueryAsync();
        }
        Assert.Equal(0, await SaveResultAsync(seed, job, row, PriceStockSendResults.Applied, mirror, sentQuantity: 6m));
        await using (var release = new NpgsqlCommand("SELECT pg_advisory_unlock_all()", other))
            await release.ExecuteNonQueryAsync();

        Assert.Equal((0L, 1L, 0L), (mirror.Mirrored, mirror.MirrorLeft, mirror.MirrorFailures));
        Assert.Equal(PriceStockSendResults.Submitted, await ShadowResultAsync(row));
        Assert.Equal(6m, (await OfferAsync(seed)).Sent);
        await RecordJobAsync(seed, job);
        Assert.Equal(PriceStockSendResults.Applied, await ShadowResultAsync(row));
    }

    // The model confirms what the line carried, from the send log, never what LastSent* says: a pipeline that recorded another value
    // leaves the two parted (no row measures it any more; OfferModelAgreement shows it) and its own save stands.
    [PostgreSqlFact]
    public async Task AModelValueKeepsWhatTheLineCarriedWhenLastSentSaysOtherwiseAndTheSaveStands()
    {
        var seed = await SeedAsync();
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        var job = Guid.CreateVersion7();
        var row = await SubmittedAsync(seed, job, 6m);
        var mirror = NewMirror();

        // The pipeline recorded 7 as sent although the line carried 6.
        Assert.Equal(1, await SaveResultAsync(seed, job, row, PriceStockSendResults.Applied, mirror, sentQuantity: 7m));

        var state = await StateAsync(seed);
        Assert.Equal((6m, OfferConfirmedStates.Confirmed, Barcode), (state.StockConfirmed!.Value, state.StockConfirmedState, state.StockConfirmedCode));
        Assert.Equal((1L, 0L), (mirror.Mirrored, mirror.MirrorFailures));
        Assert.Equal(7m, (await OfferAsync(seed)).Sent);
        Assert.Equal((1L, 0L), await PartedAsync(seed));
    }

    [PostgreSqlFact]
    public async Task APazaramaLineWhoseStockWasTakenAndPriceRefusedConfirmsTheStockOnlyThroughTheMirror()
    {
        // The line's one result row says refused (its price was), while the pipeline recorded the stock as sent (LastSent*).
        async Task<(Seeded Seed, Guid Job, Guid Row)> Setup()
        {
            var seed = await SeedAsync();
            await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
            var job = Guid.CreateVersion7();
            var row = await SubmittedAsync(seed, job, 6m, sale: 120m);
            return (seed, job, row);
        }
        var (background, backgroundJob, backgroundRow) = await Setup();
        // Before the mirror: the background fold only has the row, so it holds the stock refused and parts from LastSent*.
        await SaveResultAsync(background, backgroundJob, backgroundRow, PriceStockSendResults.Rejected, new OfferWriteModel(true, null) { Mirror = false }, sentQuantity: 6m, errorCode: "PAZARAMA_PRICE_REJECTED");
        await RecordJobAsync(background, backgroundJob);
        var before = await StateAsync(background);
        Assert.Equal((5m, OfferConfirmedStates.Legacy), (before.StockConfirmed!.Value, before.StockConfirmedState));
        Assert.Equal(1L, (await PartedAsync(background)).Stock);

        var (seed, job, row) = await Setup();
        var verdicts = new Dictionary<Guid, OfferLaneVerdict> { [seed.OfferId] = new(StockTaken: true, PriceTaken: false) };
        Assert.Equal(1, await SaveResultAsync(seed, job, row, PriceStockSendResults.Rejected, NewMirror(), sentQuantity: 6m, errorCode: "PAZARAMA_PRICE_REJECTED", verdicts: verdicts));
        var state = await StateAsync(seed);
        Assert.Equal((6m, OfferConfirmedStates.Confirmed), (state.StockConfirmed!.Value, state.StockConfirmedState));
        Assert.Equal("REJECTED", state.PriceLastResult);
        Assert.Null(state.PriceInFlightJobId);
        Assert.Equal(0L, (await PartedAsync(seed)).Stock);
    }

    [PostgreSqlFact]
    public async Task AnOlderResultAfterANewerOneKeepsTheNewerValueInDoubt()
    {
        // Job A submitted 6, job B 7 while A was in flight; B reports first, then A: the pipeline records the older value last
        // (every marketplace since 6 Dec), the model keeps 7 (B's version) on purpose and holds it in doubt: A may have landed last.
        var seed = await SeedAsync();
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        var jobA = Guid.CreateVersion7();
        var rowA = await SubmittedAsync(seed, jobA, 6m);
        var jobB = Guid.CreateVersion7();
        var rowB = await SubmittedAsync(seed, jobB, 7m, projection: 5);
        var mirror = NewMirror();

        Assert.Equal(1, await SaveResultAsync(seed, jobB, rowB, PriceStockSendResults.Applied, mirror, sentQuantity: 7m));
        var afterB = await StateAsync(seed);
        Assert.Equal(1, await SaveResultAsync(seed, jobA, rowA, PriceStockSendResults.Applied, mirror, sentQuantity: 6m));

        var state = await StateAsync(seed);
        Assert.Equal((7m, OfferConfirmedStates.Ambiguous, afterB.StockConfirmedVersion), (state.StockConfirmed!.Value, state.StockConfirmedState, state.StockConfirmedVersion));
        Assert.Equal((true, "UNTRUSTED_AMBIGUOUS"), ((await ModelAnswerAsync(seed)).StockDue, (await ModelAnswerAsync(seed)).StockReason));
        Assert.Equal((2L, 0L), (mirror.Mirrored, mirror.MirrorFailures));
    }

    [PostgreSqlFact]
    public async Task TheMirrorRunsNothingWhileItsSwitchIsOffAndNeedsATransaction()
    {
        var seed = await SeedAsync();
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        var job = Guid.CreateVersion7();
        var row = await SubmittedAsync(seed, job, 6m);
        // Off (the default): the save is the pipeline's own and the model is the background fold's.
        var off = new OfferWriteModel(true, null, TimeSpan.FromSeconds(10));
        Assert.Equal(0, await SaveResultAsync(seed, job, row, PriceStockSendResults.Applied, off, sentQuantity: 6m));
        Assert.Equal(PriceStockSendResults.Submitted, await ShadowResultAsync(row));
        Assert.Equal((0L, 0L, 0L), (off.Mirrored, off.MirrorSkipped, off.MirrorFailures));

        // On, but the save ran without a transaction: nothing to join, counted.
        var on = NewMirror();
        await using (var db = fixture.CreateContext())
            Assert.Equal(0, await on.MirrorJobAsync(db, seed.TenantId, seed.ConnectionId, job, null, CancellationToken.None));
        Assert.Equal(1L, on.MirrorSkipped);
        Assert.Equal(PriceStockSendResults.Submitted, await ShadowResultAsync(row));
        await RecordJobAsync(seed, job);
        Assert.Equal(PriceStockSendResults.Applied, await ShadowResultAsync(row));
    }

    [PostgreSqlFact]
    public void TheMirrorSwitchIsOnByDefaultAndReadAgainWhileTheProcessRuns()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();
        var shadow = OfferWriteModel.ForConfiguration(configuration, null, TimeSpan.Zero);
        Assert.True(shadow.MirrorEnabled);
        configuration[OfferWriteModel.MirrorKey] = "false";
        Assert.False(shadow.MirrorEnabled);
        configuration[OfferWriteModel.MirrorKey] = "true";
        Assert.True(shadow.MirrorEnabled);
        configuration[OfferWriteModel.SwitchKey] = "false";
        Assert.False(shadow.MirrorEnabled);
        configuration[OfferWriteModel.SwitchKey] = "true";
        configuration[OfferWriteModel.MirrorKey] = "false";
        Assert.False(shadow.MirrorEnabled);
    }

    // The test helper the goldens use for "the model agrees with LastSent*" counts what it must: another writer's LastSent* the model
    // was not told of is a parting on both lanes, a send in flight is none (the lane waits for its result).
    [PostgreSqlFact]
    public async Task TheAgreementCheckCountsTheLanesWhereLastSentWasWrittenByAnotherWriterAndTheModelWasNotTold()
    {
        var seed = await SeedAsync();
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        Assert.Equal((0L, 0L), await PartedAsync(seed));

        // An import (or the panel price pass) writes the confirmed values straight into LastSent*: the model's row keeps the old ones.
        await using (var db = fixture.CreateContext())
            await db.ChannelOffers.Where(x => x.Id == seed.OfferId).ExecuteUpdateAsync(set => set
                .SetProperty(x => x.LastSentQuantity, 9m).SetProperty(x => x.LastSentSalePrice, 99m));
        Assert.Equal((1L, 1L), await PartedAsync(seed));

        // A send in flight is not a parting: the lane is waiting for its result.
        await using (var db = fixture.CreateContext())
            await db.OfferWriteStates.Where(x => x.OfferId == seed.OfferId).ExecuteUpdateAsync(set => set
                .SetProperty(x => x.StockInFlightJobId, Guid.CreateVersion7()).SetProperty(x => x.PriceInFlightJobId, Guid.CreateVersion7()));
        Assert.Equal((0L, 0L), await PartedAsync(seed));
    }

    // The hourly count of the ACTIVE offers without a marketplace code (OfferWriteCodeScan), the one number of the old mirror scan
    // that stays: an offer whose model row has no code (or a blank one) counts, one with a code does not, a passive offer never.
    [PostgreSqlFact]
    public async Task TheHourlyScanCountsTheActiveOffersWithoutACode()
    {
        var seed = await SeedAsync();
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        async Task<OfferWriteCodeScan.Row> ScanAsync()
        {
            await using var db = fixture.CreateContext();
            return Assert.Single(await OfferWriteCodeScan.ScanAsync(db, CancellationToken.None, seed.TenantId));
        }
        Assert.Equal(new OfferWriteCodeScan.Row("TRENDYOL", 1, 0), await ScanAsync());
        foreach (var code in new string?[] { null, " " })
        {
            await using (var db = fixture.CreateContext())
                await db.OfferWriteStates.Where(x => x.OfferId == seed.OfferId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Code, code));
            Assert.Equal(new OfferWriteCodeScan.Row("TRENDYOL", 1, 1), await ScanAsync());
        }
        await using (var db = fixture.CreateContext())
        {
            await db.ChannelOffers.Where(x => x.Id == seed.OfferId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, "PASSIVE"));
            Assert.Empty(await OfferWriteCodeScan.ScanAsync(db, CancellationToken.None, seed.TenantId));
        }
    }
}
