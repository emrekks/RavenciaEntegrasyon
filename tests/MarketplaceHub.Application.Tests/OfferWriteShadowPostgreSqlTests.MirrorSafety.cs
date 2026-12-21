using System.Data.Common;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The mirror's safety (review of the first F1 commit): through the production entry (OfferWriteModelSave), a commit that
// fails, a savepoint it cannot return to, a time budget, the caller's own cancellation, a deadlock error inside it, and SET LOCAL
// that must not outlive it; and the hourly scan's line.
public sealed partial class OfferWriteShadowPostgreSqlTests
{
    private sealed class FailCommitOnce : DbTransactionInterceptor
    {
        public int Failed;

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref Failed, 1) == 0) throw new InvalidOperationException("offer write mirror test: the commit fails");
            return ValueTask.FromResult(result);
        }
    }

    private static async Task<string> TimeoutsAsync(AppDbContext db) =>
        (await db.Database.SqlQuery<string>($"""SELECT current_setting('lock_timeout') || '|' || current_setting('statement_timeout') AS "Value" """).ToListAsync()).Single();

    private static Task RaiseDeadlock(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token) =>
        new NpgsqlCommand("DO $$ BEGIN RAISE EXCEPTION 'deadlock detected' USING ERRCODE = '40P01'; END $$", connection, transaction).ExecuteNonQueryAsync(token);

    private async Task<Guid> ExtraRowCountAsync(Guid jobId)
    {
        await using var db = fixture.CreateContext();
        return Guid.Empty == jobId ? Guid.Empty : await db.PriceStockSendLogs.Where(x => x.JobId == jobId).Select(x => x.Id).SingleOrDefaultAsync();
    }

    [PostgreSqlFact]
    public async Task ACommitThatFailsRaisesLeavesNothingAndTheRetryWritesTheRowsOnce()
    {
        var seed = await SeedAsync();
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        var job = Guid.CreateVersion7();
        var row = await SubmittedAsync(seed, job, 6m);
        var failing = new FailCommitOnce();
        var mirror = NewMirror();
        await using var db = fixture.CreateContextWith(failing);
        var extraJob = Guid.CreateVersion7();
        db.PriceStockSendLogs.Add(new PriceStockSendLog { Id = Guid.CreateVersion7(), TenantId = seed.TenantId, ConnectionId = seed.ConnectionId, PlatformCode = "TRENDYOL", JobId = extraJob, VariantId = seed.VariantId, OfferId = seed.OfferId, Barcode = Barcode, NewQuantity = 6m, Currency = "TRY", Trigger = "STOCK_CHANGE", Result = PriceStockSendResults.Submitted, CreatedAt = fixture.Now });

        await Assert.ThrowsAsync<InvalidOperationException>(() => SaveResultOnAsync(db, seed, job, row, PriceStockSendResults.Applied, mirror, sentQuantity: 6m));

        // Nothing of the save stands, and the context still holds its changes as unsaved (the job runs again and writes them).
        Assert.Equal(5m, (await OfferAsync(seed)).Sent);
        Assert.Equal(PriceStockSendResults.Submitted, await ShadowResultAsync(row));
        Assert.Equal(Guid.Empty, await ExtraRowCountAsync(extraJob));
        Assert.True(db.ChangeTracker.HasChanges());
        await using (var check = fixture.CreateContext())
            Assert.Equal(PriceStockSendResults.Submitted, await check.PriceStockSendLogs.Where(x => x.Id == row).Select(x => x.Result).SingleAsync());

        await OfferWriteModelSave.SaveAsync(db, mirror, seed.TenantId, seed.ConnectionId, job, null, CancellationToken.None);

        Assert.False(db.ChangeTracker.HasChanges());
        Assert.Equal(6m, (await OfferAsync(seed)).Sent);
        Assert.Equal(PriceStockSendResults.Applied, await ShadowResultAsync(row));
        Assert.NotEqual(Guid.Empty, await ExtraRowCountAsync(extraJob));
        var state = await StateAsync(seed);
        Assert.Equal((6m, OfferConfirmedStates.Confirmed), (state.StockConfirmed!.Value, state.StockConfirmedState));
        // Counted when folded: the attempt whose commit failed counted its row too.
        Assert.Equal(2L, mirror.Mirrored);
    }

    [PostgreSqlFact]
    public async Task ANestedSaveFoldsInTheCallersTransactionAndLeavesNoSetLocalBehind()
    {
        var seed = await SeedAsync();
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        var job = Guid.CreateVersion7();
        var row = await SubmittedAsync(seed, job, 6m);
        var mirror = NewMirror();
        string? inside = null;
        string? before = null;
        await using var db = fixture.CreateContext();
        await using (var caller = await db.Database.BeginTransactionAsync())
        {
            before = await TimeoutsAsync(db);
            Assert.Equal(1, await SaveResultOnAsync(db, seed, job, row, PriceStockSendResults.Applied, mirror, sentQuantity: 6m, commit: false, callerTransaction: false, afterSave: async context => inside = await TimeoutsAsync(context)));
            Assert.Same(caller.GetDbTransaction(), db.Database.CurrentTransaction!.GetDbTransaction());
            // Still the caller's: nothing committed yet, and the mirror's rows are in it.
            await using (var other = fixture.CreateContext())
                Assert.Equal(5m, await other.ChannelOffers.Where(x => x.Id == seed.OfferId).Select(x => x.LastSentQuantity!.Value).SingleAsync());
            await caller.CommitAsync();
        }
        Assert.Equal(before, inside);
        Assert.False(db.ChangeTracker.HasChanges());
        Assert.Equal((6m, PriceStockSendResults.Applied), ((await StateAsync(seed)).StockConfirmed!.Value, await ShadowResultAsync(row)));
    }

    [PostgreSqlFact]
    public async Task ADeadlockErrorInsideTheMirrorReturnsToTheSavepointAndKeepsLastSentAndTheTimeouts()
    {
        var seed = await SeedAsync();
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        var job = Guid.CreateVersion7();
        var row = await SubmittedAsync(seed, job, 6m);
        var mirror = new OfferWriteModel(true, null, TimeSpan.FromSeconds(10)) { Mirror = true, MirrorStep = RaiseDeadlock };
        string? before = null;
        string? after = null;
        await using var db = fixture.CreateContext();
        await using (var caller = await db.Database.BeginTransactionAsync())
        {
            before = await TimeoutsAsync(db);
            Assert.Equal(0, await SaveResultOnAsync(db, seed, job, row, PriceStockSendResults.Applied, mirror, sentQuantity: 6m, commit: false, afterSave: async context => after = await TimeoutsAsync(context)));
            await caller.CommitAsync();
        }

        Assert.Equal((1L, 0L, before), (mirror.MirrorFailures, mirror.MirrorOverBudget, after));
        Assert.Equal(6m, (await OfferAsync(seed)).Sent);
        Assert.Equal(PriceStockSendResults.Submitted, await ShadowResultAsync(row));
        await using var check = fixture.CreateContext();
        Assert.Equal(PriceStockSendResults.Applied, await check.PriceStockSendLogs.Where(x => x.Id == row).Select(x => x.Result).SingleAsync());
    }

    [PostgreSqlFact]
    public async Task AMirrorPastItsTimeBudgetIsLeftToTheBackgroundFoldAndTheSaveCommitsAtOnce()
    {
        var seed = await SeedAsync();
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        var job = Guid.CreateVersion7();
        var row = await SubmittedAsync(seed, job, 6m);
        var mirror = new OfferWriteModel(true, null, TimeSpan.FromSeconds(10)) { Mirror = true, MirrorBudget = TimeSpan.FromMilliseconds(150), MirrorStep = (_, _, token) => Task.Delay(TimeSpan.FromSeconds(20), token) };
        var watch = System.Diagnostics.Stopwatch.StartNew();

        Assert.Equal(0, await SaveResultAsync(seed, job, row, PriceStockSendResults.Applied, mirror, sentQuantity: 6m));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"{watch.Elapsed}");
        Assert.Equal((0L, 1L), (mirror.MirrorFailures, mirror.MirrorOverBudget));
        Assert.Equal(6m, (await OfferAsync(seed)).Sent);
        Assert.Equal(PriceStockSendResults.Submitted, await ShadowResultAsync(row));
        await RecordJobAsync(seed, job);
        Assert.Equal(PriceStockSendResults.Applied, await ShadowResultAsync(row));
    }

    [PostgreSqlFact]
    public async Task TheCallersOwnCancellationRaisesAndTheSaveIsRolledBack()
    {
        var seed = await SeedAsync();
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        var job = Guid.CreateVersion7();
        var row = await SubmittedAsync(seed, job, 6m);
        using var cancel = new CancellationTokenSource();
        var mirror = new OfferWriteModel(true, null, TimeSpan.FromSeconds(10)) { Mirror = true, MirrorStep = (_, _, _) => { cancel.Cancel(); return Task.CompletedTask; } };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SaveResultAsync(seed, job, row, PriceStockSendResults.Applied, mirror, sentQuantity: 6m, cancellationToken: cancel.Token));

        Assert.Equal((0L, 0L), (mirror.MirrorFailures, mirror.MirrorOverBudget));
        Assert.Equal(5m, (await OfferAsync(seed)).Sent);
        Assert.Equal(PriceStockSendResults.Submitted, await ShadowResultAsync(row));
    }

    [PostgreSqlFact]
    public async Task AMirrorThatCannotReturnToItsSavepointRaisesAndTheTransactionIsLostWithIt()
    {
        var seed = await SeedAsync();
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        var job = Guid.CreateVersion7();
        var row = await SubmittedAsync(seed, job, 6m);
        // The backend goes away inside the mirror: the rollback to its savepoint cannot happen either.
        var mirror = new OfferWriteModel(true, null, TimeSpan.FromSeconds(10)) { Mirror = true, MirrorStep = (connection, transaction, token) => new NpgsqlCommand("SELECT pg_terminate_backend(pg_backend_pid())", connection, transaction).ExecuteNonQueryAsync(token) };

        var raised = await Assert.ThrowsAsync<InvalidOperationException>(() => SaveResultAsync(seed, job, row, PriceStockSendResults.Applied, mirror, sentQuantity: 6m));

        Assert.Contains("savepoint", raised.Message, StringComparison.Ordinal);
        Assert.Equal(5m, (await OfferAsync(seed)).Sent);
        Assert.Equal(PriceStockSendResults.Submitted, await ShadowResultAsync(row));
    }

    private sealed class Capture : ILogger<OfferWriteCodeScanner>
    {
        public List<(LogLevel Level, string Text)> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Lines.Add((logLevel, formatter(state, exception)));
    }

    private sealed class DbScopes(Func<AppDbContext> create) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new Scope(create());

        private sealed class Scope(AppDbContext db) : IServiceScope, IServiceProvider
        {
            public IServiceProvider ServiceProvider => this;
            public object? GetService(Type serviceType) => serviceType == typeof(AppDbContext) ? db : null;
            public void Dispose() => db.Dispose();
        }
    }

    // The hourly scan's one line counts the offers without a code across every tenant (this one's included) and is never a warning:
    // they are listed for a person to fix, the model never sends them. A scan that cannot read is one warning, never a throw.
    [PostgreSqlFact]
    public async Task TheHourlyScanWritesOneInformationLineWithTheOffersWithoutACode()
    {
        var seed = await SeedAsync();
        await RecordDesiredAsync(await ObserveAsync(seed, decision: false));
        await using (var db = fixture.CreateContext())
            await db.OfferWriteStates.Where(x => x.OfferId == seed.OfferId).ExecuteUpdateAsync(set => set.SetProperty(x => x.Code, (string?)null));
        var log = new Capture();
        await new OfferWriteCodeScanner(new DbScopes(fixture.CreateContext), TimeProvider.System, log).RunOnceAsync(CancellationToken.None);
        var (level, text) = Assert.Single(log.Lines);
        Assert.Equal(LogLevel.Information, level);
        Assert.Matches(@"^Offer write model hourly scan: [1-9]\d* offers without a code \((.*, )?TRENDYOL [1-9]\d*(, .*)?\) in \d+ ms$", text);

        var broken = new Capture();
        await new OfferWriteCodeScanner(new DbScopes(() => throw new InvalidOperationException("database down")), TimeProvider.System, broken).RunOnceAsync(CancellationToken.None);
        Assert.Equal(LogLevel.Warning, Assert.Single(broken.Lines).Level);
    }

    [PostgreSqlFact]
    public void TheHourlyScanLineNamesEachPlatformsCount()
    {
        var log = new Capture();
        OfferWriteCodeScanner.Report(log, [new("HEPSIBURADA", 3178, 9), new("PTTAVM", 3023, 3)], 41);
        Assert.Equal((LogLevel.Information, "Offer write model hourly scan: 12 offers without a code (HEPSIBURADA 9, PTTAVM 3) in 41 ms"), Assert.Single(log.Lines));
    }
}
