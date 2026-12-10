using System.Globalization;
using MarketplaceHub.Application;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace MarketplaceHub.Infrastructure.Persistence;

// A line whose one result row says refused although the marketplace took one of its two requests (Pazarama sends price and
// stock apart): which of the two it took, as the pipeline recorded them in LastSent*.
internal readonly record struct OfferLaneVerdict(bool StockTaken, bool PriceTaken);

// Offer write model, phase F1 (the mirror): the model's "confirmed" is written beside the pipeline's own record of what was
// sent (LastSent*), in the same transaction, instead of only afterwards by the background fold. Nothing reads the model to
// decide yet, so what is sent and when stays as it was; F2 moves the readers once the two have been shown to agree.
// - The pipeline saves a polled answer (its offers' LastSent*, its send log rows' results) and calls MirrorJobAsync before it
//   commits: the job's send log rows the model has not folded are folded with the very same code the background fold uses
//   (FoldJobChunkAsync), each marked folded (ShadowResult) in the same transaction, so the background fold never folds them again.
// - Isolated like the shadow: its statements run under a SAVEPOINT with a short lock timeout and a statement timeout. A failure,
//   a lock it cannot take, a row another writer moved meanwhile: the savepoint is rolled back or the rows are left unmarked, the
//   background fold takes them as before, the pipeline's own save goes on untouched. Counted here, never thrown.
// - Held against the pipeline's record in the same transaction: a lane the fold applied a value to whose confirmed value or
//   address differs from LastSent* afterwards is an integration.offer_write_shadow_diffs row (MIRROR_DIVERGED).
// - MarketplaceSync:OfferWriteModel:Mirror (default OFF: the polled answer's save then runs in an explicit transaction, which the
//   owner switches on once, a configuration step) is read again every ten seconds: off, no statement runs and the
//   background fold alone writes the model (F0).
internal sealed partial class OfferWriteShadow
{
    public const string MirrorKey = "MarketplaceSync:OfferWriteModel:Mirror";
    private const string Savepoint = "offer_write_mirror";
    private static readonly TimeSpan MirrorLockTimeout = TimeSpan.FromMilliseconds(500);

    private bool mirrorNow;
    private long mirrorReadAt = long.MinValue / 2;
    private long mirrored, mirrorLeft, mirrorSkipped, mirrorFailures, mirrorDiverged, lastMirrorFailureLog = long.MinValue / 2;

    // A fixed shadow (tests): the mirror is off unless the test turns it on, as it is by default in the process.
    internal bool Mirror { get; init; }

    public bool MirrorEnabled
    {
        get
        {
            if (!Enabled) return false;
            if (configuration is null) return Mirror;
            var now = Environment.TickCount64;
            if (now - Interlocked.Read(ref mirrorReadAt) >= (long)switchRefresh.TotalMilliseconds)
            {
                mirrorNow = configuration.GetValue(MirrorKey, false);
                Interlocked.Exchange(ref mirrorReadAt, now);
            }
            return mirrorNow;
        }
    }

    // Send log rows folded in the pipeline's transaction, rows left for the background fold (another writer moved their offer,
    // or the job's fold lock was not free), saves that ran without a usable transaction, mirrors that failed and were rolled
    // back to their savepoint, and measurement rows (MIRROR_DIVERGED) written.
    public long Mirrored => Interlocked.Read(ref mirrored);
    public long MirrorLeft => Interlocked.Read(ref mirrorLeft);
    public long MirrorSkipped => Interlocked.Read(ref mirrorSkipped);
    public long MirrorFailures => Interlocked.Read(ref mirrorFailures);
    public long MirrorDiverged => Interlocked.Read(ref mirrorDiverged);

    // Called by the pipeline after it saved a job's results and before it commits, on its own context's open transaction.
    // Returns how many send log rows it folded.
    public async Task<int> MirrorJobAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid jobId, IReadOnlyDictionary<Guid, OfferLaneVerdict>? verdicts, CancellationToken cancellationToken)
    {
        if (!MirrorEnabled || jobId == Guid.Empty) return 0;
        if (db.Database.CurrentTransaction?.GetDbTransaction() is not NpgsqlTransaction transaction || db.Database.GetDbConnection() is not NpgsqlConnection connection)
        {
            Interlocked.Increment(ref mirrorSkipped);
            return 0;
        }
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await transaction.SaveAsync(Savepoint, cancellationToken);
            var sendRows = await ReadUnfoldedSendRowsAsync(connection, transaction, tenantId, jobId, cancellationToken);
            if (sendRows.Count == 0)
            {
                await transaction.ReleaseAsync(Savepoint, cancellationToken);
                return 0;
            }
            var before = await SetLocalTimeoutsAsync(connection, transaction, cancellationToken);
            var options = new FoldOptions(verdicts, InPipelineTransaction: true);
            var folded = 0;
            var left = 0;
            var diverged = 0;
            var now = DateTimeOffset.UtcNow;
            foreach (var chunk in sendRows.Chunk(Chunk))
            {
                var outcome = await FoldJobChunkAsync(connection, transaction, tenantId, connectionId, jobId, chunk, now, options, cancellationToken);
                folded += outcome.Folded;
                left += outcome.Left.Count;
                diverged += outcome.Diverged;
            }
            await transaction.ReleaseAsync(Savepoint, cancellationToken);
            await RestoreTimeoutsAsync(connection, transaction, before, cancellationToken);
            Interlocked.Add(ref mirrored, folded);
            Interlocked.Add(ref mirrorLeft, left);
            Interlocked.Add(ref mirrorDiverged, diverged);
            return folded;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Back to before the mirror: the pipeline's own rows (written before the savepoint) stand, the model's rows are the
            // background fold's. Rolling back the savepoint also puts the timeouts back.
            Interlocked.Increment(ref mirrorFailures);
            var now = Environment.TickCount64;
            var last = Interlocked.Read(ref lastMirrorFailureLog);
            if (now - last >= 60_000 && Interlocked.CompareExchange(ref lastMirrorFailureLog, now, last) == last)
                logger?.LogWarning(exception, "Offer write mirror failed after {ElapsedMs} ms; the price/stock results are saved and the background fold takes the rows", watch.ElapsedMilliseconds);
            await transaction.RollbackAsync(Savepoint, CancellationToken.None);
            return 0;
        }
    }

    private async Task<(string Lock, string Statement)> SetLocalTimeoutsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        var statement = Math.Max(200, (int)Timeout.TotalMilliseconds);
        await using var batch = new NpgsqlBatch(connection, transaction)
        {
            BatchCommands =
            {
                new NpgsqlBatchCommand("SELECT current_setting('lock_timeout'), current_setting('statement_timeout')"),
                new NpgsqlBatchCommand("SELECT set_config('lock_timeout', @l, true), set_config('statement_timeout', @s, true)")
                {
                    Parameters =
                    {
                        new NpgsqlParameter("l", string.Create(CultureInfo.InvariantCulture, $"{Math.Min((int)MirrorLockTimeout.TotalMilliseconds, statement)}ms")),
                        new NpgsqlParameter("s", string.Create(CultureInfo.InvariantCulture, $"{statement}ms"))
                    }
                }
            }
        };
        await using var reader = await batch.ExecuteReaderAsync(token);
        await reader.ReadAsync(token);
        return (reader.GetString(0), reader.GetString(1));
    }

    private static async Task RestoreTimeoutsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, (string Lock, string Statement) before, CancellationToken token)
    {
        await using var restore = new NpgsqlCommand("SELECT set_config('lock_timeout', @l, true), set_config('statement_timeout', @s, true)", connection, transaction);
        restore.Parameters.AddWithValue("l", before.Lock);
        restore.Parameters.AddWithValue("s", before.Statement);
        await restore.ExecuteNonQueryAsync(token);
    }
}
