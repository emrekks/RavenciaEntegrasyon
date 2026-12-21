using System.Security.Cryptography;
using System.Text;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace MarketplaceHub.Infrastructure.Adapters;

// Queue phase 4, item 2 (28 Nov 2026): the circuit breakers (MarketplaceCircuitBreakerHandler, TrendyolResilienceHandler) kept
// their state in each process's memory. The API and the worker each needed their own five failures to open, a restart in the
// middle of an outage forgot it and sent five more, and after the break each process sent its own probe. This store shares
// the open state and the half-open probe through integration.marketplace_circuits:
// - a process whose circuit opens (or whose probe fails) writes "open until"; one whose probe succeeds clears it;
// - every request reads the shared state from a snapshot of the open rows at most RefreshInterval old (one small query per
//   process every two seconds while requests flow), and a closed local circuit adopts a shared open one;
// - past the break, the probe is claimed in the row (one claim at a time, with a lease), so one request in the API and the
//   worker together goes out; the rest are answered locally like any open circuit.
// The keys are the handlers' own circuit keys (platform host, API family and the hashed account or seller), stored hashed.
// The failure counts stay per process; only the decision (open, probe) is shared. Whenever the database cannot be reached
// the handlers fall back to their own memory, as before (fail open). Worker:Resilience:SharedCircuits=false: not registered.
// "Cannot be reached" is what a command on the data source throws: the store's faults (DatabaseFaults), the cancellation of its
// own command timeout, and a column that does not read as its type.
public interface ISharedCircuitStore
{
    // The circuit's shared open state, or null when it is closed (or unknown).
    ValueTask<SharedCircuitState?> GetAsync(string circuitKey, CancellationToken cancellationToken);

    Task OpenedAsync(string circuitKey, string scope, DateTimeOffset openUntil, bool forQuota, Guid? probeOwner);

    Task ClosedAsync(string circuitKey, Guid? probeOwner);

    // True when this request may be the half-open probe: no other process holds an unexpired claim and the circuit is not
    // open again. A database failure answers true (each process probes on its own, as before).
    Task<bool> TryClaimProbeAsync(string circuitKey, string scope, Guid owner, TimeSpan lease);

    Task ReleaseProbeAsync(string circuitKey, Guid owner);
}

public sealed record SharedCircuitState(DateTimeOffset OpenUntil, bool ForQuota);

public sealed class PostgresSharedCircuitStore(NpgsqlDataSource dataSource, TimeProvider timeProvider, ILogger<PostgresSharedCircuitStore>? logger = null) : ISharedCircuitStore
{
    internal static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(2);
    // An open row is read for this long past its break: a half-open circuit waits for its probe.
    internal static readonly TimeSpan HalfOpenReadWindow = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(2);
    internal const int MaxPoolSize = 3;

    private readonly SemaphoreSlim refresh = new(1, 1);
    private readonly object sync = new();
    private Dictionary<string, SharedCircuitState> snapshot = new(StringComparer.Ordinal);
    private DateTimeOffset snapshotAt = DateTimeOffset.MinValue;
    private DateTimeOffset failureLoggedAt = DateTimeOffset.MinValue;

    internal static string ConnectionStringFor(string connection)
    {
        var builder = new NpgsqlConnectionStringBuilder(connection);
        builder.MaxPoolSize = MaxPoolSize;
        builder.MinPoolSize = Math.Min(builder.MinPoolSize, MaxPoolSize);
        builder.ApplicationName = (string.IsNullOrWhiteSpace(builder.ApplicationName) ? "marketplacehub" : builder.ApplicationName) + "-circuits";
        return builder.ConnectionString;
    }

    // SHA-256 of the handler's key: a key can name a seller id or an account hash, never needed in clear here.
    internal static string StoredKey(string circuitKey) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(circuitKey)))[..32];

    public async ValueTask<SharedCircuitState?> GetAsync(string circuitKey, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        bool stale;
        lock (sync) stale = now - snapshotAt >= RefreshInterval || now < snapshotAt;
        // One refresh at a time; the others use the snapshot they have (at most a refresh older).
        if (stale && await refresh.WaitAsync(0, CancellationToken.None))
        {
            try { await RefreshAsync(now); }
            finally { refresh.Release(); }
        }
        lock (sync) return snapshot.TryGetValue(StoredKey(circuitKey), out var state) ? state : null;
    }

    private async Task RefreshAsync(DateTimeOffset now)
    {
        try
        {
            using var timeout = new CancellationTokenSource(CommandTimeout);
            await using var command = dataSource.CreateCommand("""
                SELECT "CircuitKey", "OpenUntil", "OpenedForQuota" FROM integration.marketplace_circuits
                WHERE "OpenUntil" IS NOT NULL AND "OpenUntil" > @since
                """);
            command.Parameters.AddWithValue("since", (now - HalfOpenReadWindow).ToUniversalTime());
            var rows = new Dictionary<string, SharedCircuitState>(StringComparer.Ordinal);
            await using (var reader = await command.ExecuteReaderAsync(timeout.Token))
                while (await reader.ReadAsync(timeout.Token))
                    rows[reader.GetString(0)] = new SharedCircuitState(reader.GetFieldValue<DateTimeOffset>(1), reader.GetBoolean(2));
            lock (sync)
            {
                snapshot = rows;
                snapshotAt = now;
            }
        }
        catch (Exception exception) when (DatabaseFaults.IsStoreFault(exception) || exception is OperationCanceledException or InvalidCastException)
        {
            // Unknown is not open: the last snapshot is dropped and the handlers use their own memory until a read works.
            lock (sync)
            {
                snapshot = new Dictionary<string, SharedCircuitState>(StringComparer.Ordinal);
                snapshotAt = now;
            }
            Failed("read", exception, now);
        }
    }

    public async Task OpenedAsync(string circuitKey, string scope, DateTimeOffset openUntil, bool forQuota, Guid? probeOwner)
    {
        var key = StoredKey(circuitKey);
        var now = timeProvider.GetUtcNow();
        lock (sync)
            if (!snapshot.TryGetValue(key, out var known) || known.OpenUntil < openUntil) snapshot[key] = new SharedCircuitState(openUntil, forQuota);
        await ExecuteAsync("open", """
            INSERT INTO integration.marketplace_circuits ("CircuitKey", "Scope", "OpenUntil", "OpenedForQuota", "OpenedAt", "Opens", "UpdatedAt")
            VALUES (@key, @scope, @until, @quota, @now, 1, @now)
            ON CONFLICT ("CircuitKey") DO UPDATE SET
                "Scope" = EXCLUDED."Scope",
                "OpenedForQuota" = CASE WHEN EXCLUDED."OpenUntil" >= coalesce(marketplace_circuits."OpenUntil", '-infinity') THEN EXCLUDED."OpenedForQuota" ELSE marketplace_circuits."OpenedForQuota" END,
                "OpenedAt" = CASE WHEN marketplace_circuits."OpenUntil" IS NULL THEN EXCLUDED."OpenedAt" ELSE marketplace_circuits."OpenedAt" END,
                "Opens" = marketplace_circuits."Opens" + CASE WHEN marketplace_circuits."OpenUntil" IS NULL THEN 1 ELSE 0 END,
                "OpenUntil" = GREATEST(coalesce(marketplace_circuits."OpenUntil", '-infinity'), EXCLUDED."OpenUntil"),
                "ProbeUntil" = CASE WHEN marketplace_circuits."ProbeOwner" = @owner THEN NULL ELSE marketplace_circuits."ProbeUntil" END,
                "ProbeOwner" = CASE WHEN marketplace_circuits."ProbeOwner" = @owner THEN NULL ELSE marketplace_circuits."ProbeOwner" END,
                "UpdatedAt" = EXCLUDED."UpdatedAt"
            """, command =>
        {
            command.Parameters.AddWithValue("key", key);
            command.Parameters.AddWithValue("scope", Scope(scope));
            command.Parameters.AddWithValue("until", openUntil.ToUniversalTime());
            command.Parameters.AddWithValue("quota", forQuota);
            command.Parameters.AddWithValue("now", now.ToUniversalTime());
            command.Parameters.Add(new NpgsqlParameter("owner", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)probeOwner ?? DBNull.Value });
        }, now);
    }

    // A success closes the shared circuit, unless another process opened it for a quota wait that still runs (a 429 with
    // Retry-After is the marketplace's own instruction, a success elsewhere does not lift it).
    public async Task ClosedAsync(string circuitKey, Guid? probeOwner)
    {
        var key = StoredKey(circuitKey);
        var now = timeProvider.GetUtcNow();
        lock (sync)
            if (snapshot.TryGetValue(key, out var known) && (!known.ForQuota || known.OpenUntil <= now)) snapshot.Remove(key);
        await ExecuteAsync("close", """
            UPDATE integration.marketplace_circuits SET
                "OpenUntil" = NULL, "OpenedForQuota" = false, "ClosedAt" = @now, "UpdatedAt" = @now,
                "ProbeUntil" = CASE WHEN "ProbeOwner" = @owner THEN NULL ELSE "ProbeUntil" END,
                "ProbeOwner" = CASE WHEN "ProbeOwner" = @owner THEN NULL ELSE "ProbeOwner" END
            WHERE "CircuitKey" = @key AND "OpenUntil" IS NOT NULL AND (NOT "OpenedForQuota" OR "OpenUntil" <= @now)
            """, command =>
        {
            command.Parameters.AddWithValue("key", key);
            command.Parameters.AddWithValue("now", now.ToUniversalTime());
            command.Parameters.Add(new NpgsqlParameter("owner", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)probeOwner ?? DBNull.Value });
        }, now);
        // Scan of 1 Dec 2026 (D-4): a probe claimed while another process had already closed the circuit is given back too;
        // left, it kept the circuit shut for its whole lease if the circuit opened again.
        if (probeOwner is not null)
            await ExecuteAsync("release-probe", """
                UPDATE integration.marketplace_circuits SET "ProbeUntil" = NULL, "ProbeOwner" = NULL, "UpdatedAt" = @now
                WHERE "CircuitKey" = @key AND "ProbeOwner" = @owner AND "OpenUntil" IS NULL
                """, command =>
            {
                command.Parameters.AddWithValue("key", key);
                command.Parameters.AddWithValue("now", now.ToUniversalTime());
                command.Parameters.Add(new NpgsqlParameter("owner", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = probeOwner.Value });
            }, now);
    }

    public async Task<bool> TryClaimProbeAsync(string circuitKey, string scope, Guid owner, TimeSpan lease)
    {
        var now = timeProvider.GetUtcNow();
        try
        {
            using var timeout = new CancellationTokenSource(CommandTimeout);
            await using var command = dataSource.CreateCommand("""
                INSERT INTO integration.marketplace_circuits ("CircuitKey", "Scope", "ProbeOwner", "ProbeUntil", "Probes", "UpdatedAt")
                VALUES (@key, @scope, @owner, @until, 1, @now)
                ON CONFLICT ("CircuitKey") DO UPDATE SET
                    "ProbeOwner" = EXCLUDED."ProbeOwner", "ProbeUntil" = EXCLUDED."ProbeUntil",
                    "Probes" = marketplace_circuits."Probes" + 1, "UpdatedAt" = EXCLUDED."UpdatedAt"
                WHERE (marketplace_circuits."OpenUntil" IS NULL OR marketplace_circuits."OpenUntil" <= @now)
                  AND (marketplace_circuits."ProbeUntil" IS NULL OR marketplace_circuits."ProbeUntil" <= @now)
                RETURNING 1
                """);
            command.Parameters.AddWithValue("key", StoredKey(circuitKey));
            command.Parameters.AddWithValue("scope", Scope(scope));
            command.Parameters.AddWithValue("owner", owner);
            command.Parameters.AddWithValue("until", (now + lease).ToUniversalTime());
            command.Parameters.AddWithValue("now", now.ToUniversalTime());
            return await command.ExecuteScalarAsync(timeout.Token) is not null;
        }
        catch (Exception exception) when (DatabaseFaults.IsStoreFault(exception) || exception is OperationCanceledException or InvalidCastException)
        {
            Failed("probe", exception, now);
            return true;
        }
    }

    public Task ReleaseProbeAsync(string circuitKey, Guid owner) =>
        ExecuteAsync("release", """
            UPDATE integration.marketplace_circuits SET "ProbeOwner" = NULL, "ProbeUntil" = NULL, "UpdatedAt" = @now
            WHERE "CircuitKey" = @key AND "ProbeOwner" = @owner
            """, command =>
        {
            command.Parameters.AddWithValue("key", StoredKey(circuitKey));
            command.Parameters.AddWithValue("owner", owner);
            command.Parameters.AddWithValue("now", timeProvider.GetUtcNow().ToUniversalTime());
        }, timeProvider.GetUtcNow());

    private async Task ExecuteAsync(string what, string sql, Action<NpgsqlCommand> bind, DateTimeOffset now)
    {
        try
        {
            using var timeout = new CancellationTokenSource(CommandTimeout);
            await using var command = dataSource.CreateCommand(sql);
            bind(command);
            await command.ExecuteNonQueryAsync(timeout.Token);
        }
        catch (Exception exception) when (DatabaseFaults.IsStoreFault(exception) || exception is OperationCanceledException or InvalidCastException)
        {
            Failed(what, exception, now);
        }
    }

    private static string Scope(string scope) => scope.Length > 160 ? scope[..160] : scope;

    // Logged once a minute: while the database is down every request would log it.
    private void Failed(string what, Exception exception, DateTimeOffset now)
    {
        lock (sync)
        {
            if (now - failureLoggedAt < TimeSpan.FromMinutes(1) && now >= failureLoggedAt) return;
            failureLoggedAt = now;
        }
        logger?.LogWarning(exception, "Shared circuit {What} failed; the circuit breakers use this process's own state until the database answers (logged once a minute)", what);
    }
}
