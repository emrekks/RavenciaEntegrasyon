using System.Globalization;
using Npgsql;

namespace MarketplaceHub.Infrastructure.Persistence;

// The short lock and statement timeouts the offer write model's writers set inside another writer's transaction (OfferWriteModel's
// mirror, OfferWriteCreated), and the way back to that transaction's own.
internal static class OfferWriteTimeouts
{
    private static readonly TimeSpan LockTimeout = TimeSpan.FromMilliseconds(500);

    public static async Task<(string Lock, string Statement)> SetLocalAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, TimeSpan limit, CancellationToken token)
    {
        var statement = Math.Max(200, (int)limit.TotalMilliseconds);
        await using var batch = new NpgsqlBatch(connection, transaction)
        {
            BatchCommands =
            {
                new NpgsqlBatchCommand("SELECT current_setting('lock_timeout'), current_setting('statement_timeout')"),
                new NpgsqlBatchCommand("SELECT set_config('lock_timeout', @l, true), set_config('statement_timeout', @s, true)")
                {
                    Parameters =
                    {
                        new NpgsqlParameter("l", string.Create(CultureInfo.InvariantCulture, $"{Math.Min((int)LockTimeout.TotalMilliseconds, statement)}ms")),
                        new NpgsqlParameter("s", string.Create(CultureInfo.InvariantCulture, $"{statement}ms"))
                    }
                }
            }
        };
        await using var reader = await batch.ExecuteReaderAsync(token);
        await reader.ReadAsync(token);
        return (reader.GetString(0), reader.GetString(1));
    }

    public static async Task RestoreAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, (string Lock, string Statement) before, CancellationToken token)
    {
        await using var restore = new NpgsqlCommand("SELECT set_config('lock_timeout', @l, true), set_config('statement_timeout', @s, true)", connection, transaction);
        restore.Parameters.AddWithValue("l", before.Lock);
        restore.Parameters.AddWithValue("s", before.Statement);
        await restore.ExecuteNonQueryAsync(token);
    }
}
