using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MarketplaceHub.Infrastructure.Persistence;

// Second worker, slice A1 (PLAN-OLCEK 11 Dec 2026): work that one worker copy at a time does when several run on one database
// (the start-up passes and the periodic rebuilds that are not jobs and not the scheduler leader's loops). The copy that takes a
// PostgreSQL session advisory lock runs the work; a copy that finds the lock held skips this run, because it is being done right
// now. The lock sits on an unpooled connection of its own, held for the run only: closing it, or the process dying, frees it on
// the server at once, and no pooled connection is ever handed on still holding it.
//   - With one worker the lock is always free: the work runs exactly as before (one extra short connection per run).
//   - Not PostgreSQL (tests on another provider) or no connection string: the work runs, as before.
//   - A failure to take the lock (the database unreachable) is thrown to the caller, which logs it as it logged the work's own
//     failure; the work would have failed on the same database anyway.
// The keys are eight ASCII letters each, next to the scheduler's "RVSCHEDU", the realtime outbox's "RVAVENCI" and the Drive
// copy's "OFFSITE1".
public static class SingleCopyWork
{
    public const long DashboardSnapshots = 0x5256444153484244L;   // "RVDASHBD": DashboardSnapshotRefresher, every tick
    public const long MediaRenditions = 0x52564D4544494152L;      // "RVMEDIAR": ProductMediaRenditionBackfill, once a start
    public const long OfferWriteSeed = 0x52564F4653454544L;       // "RVOFSEED": OfferWriteStateSeeder, once a start
    public const long OfferWriteCodeScan = 0x52564F465343414EL;   // "RVOFSCAN": OfferWriteCodeScanner, hourly
    public const long SharedReferenceFill = 0x5256524546424B46L;  // "RVREFBKF": SharedReferenceBackfillService, once a start
    public const long ProductModelAlign = 0x52564D4F44414C4EL;    // "RVMODALN": the worker's start-up model alignment
    public const long LeftoverSweep = 0x52564C4546544F56L;        // "RVLEFTOV": the API's hourly leftover sweep

    internal const string ApplicationName = "marketplacehub-single-copy";
    private const string TryLockSql = "SELECT pg_try_advisory_lock(@key)";

    // Runs the work unless another copy holds the key's lock. True: it ran here; false: another copy is doing it now.
    public static Task<bool> TryRunAsync(AppDbContext db, long key, Func<CancellationToken, Task> work, CancellationToken cancellationToken) =>
        TryRunAsync(db.Database.IsNpgsql() ? db.Database.GetConnectionString() : null, key, work, cancellationToken);

    public static async Task<bool> TryRunAsync(string? connectionString, long key, Func<CancellationToken, Task> work, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            await work(cancellationToken);
            return true;
        }
        var builder = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false, ApplicationName = ApplicationName };
        await using var connection = new NpgsqlConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using (var command = new NpgsqlCommand(TryLockSql, connection))
        {
            command.Parameters.AddWithValue("key", key);
            if (await command.ExecuteScalarAsync(cancellationToken) is not true) return false;
        }
        // Closing the unpooled connection (the await using above) ends its session and with it the lock.
        await work(cancellationToken);
        return true;
    }
}
