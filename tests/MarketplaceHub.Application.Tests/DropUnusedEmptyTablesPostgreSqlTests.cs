using System.Diagnostics;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The migration that drops nine empty tables, through EF's own migrator on a database of its own: the empty tables go and Down() brings
// them back as they were; a row in any one of them stops the migration with every table still there, and so does a transaction that holds a
// table their foreign keys point at, within seconds.
[Collection("postgres-integration")]
public sealed class DropUnusedEmptyTablesPostgreSqlTests
{
    private const string Previous = "20261226143000_RestoreVariantOptionLinks";
    private const string Drop = "20261226150000_DropUnusedEmptyTables";

    private static readonly (string Table, string Values)[] Tables =
    [
        ("catalog.channel_listing_attributes", """("Id", "TenantId", "ProfileId", "AttributeId") VALUES (gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), gen_random_uuid())"""),
        ("catalog.channel_media_order", """("Id", "TenantId", "ProfileId", "MediaId", "SortOrder") VALUES (gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), 0)"""),
        ("catalog.external_identifier_aliases", """("Id", "TenantId", "ConnectionId", "EntityType", "LocalId", "ExternalId", "CreatedAt") VALUES (gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), 'PRODUCT', gen_random_uuid(), 'x', now())"""),
        ("dashboard.low_stock", """("TenantId", "ProductId", "Title", "TotalStock", "UpdatedAt") VALUES (gen_random_uuid(), gen_random_uuid(), 't', 0, now())"""),
        ("dashboard.revenue_daily", """("TenantId", "Day", "PlatformName", "Currency", "Amount", "OrderCount", "UpdatedAt") VALUES (gen_random_uuid(), '2026-01-01', 'p', 'TRY', 0, 0, now())"""),
        ("dashboard.sync_status", """("TenantId", "ResourceType", "DisplayName", "Kind", "Status", "UpdatedAt", "Version") VALUES (gen_random_uuid(), 'r', 'd', 'k', 's', now(), 1)"""),
        ("inventory.channel_inventory_observations", """("Id", "TenantId", "ConnectionId", "VariantId", "ExternalLocationId", "Quantity", "ObservedAt", "Version") VALUES (gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), 'l', 1, now(), 1)"""),
        ("inventory.connection_location_mappings", """("Id", "TenantId", "ConnectionId", "LocationId", "ExternalLocationId", "Status", "Version") VALUES (gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), 'l', 's', 1)"""),
        ("sales.cargo_provider_mappings", """("Id", "TenantId", "ConnectionId", "ExternalProviderId", "ExternalProviderName", "LocalProviderCode", "Status", "Version") VALUES (gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), 'e', 'n', 'c', 's', 1)"""),
    ];

    // The tables the nine point at: DROP TABLE locks them too.
    private static readonly string[] Parents =
        ["iam.tenants", "integration.platform_connections", "catalog.product_variants", "inventory.inventory_locations", "catalog.channel_listing_profiles"];

    [PostgreSqlFact]
    public async Task TheEmptyTablesGoAndComeBackAsTheyWere_AndARowInAnyStopsTheMigrationBeforeAnythingIsDropped()
    {
        var test = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")) { Pooling = false };
        var database = $"mh_drop_{Guid.NewGuid():N}"[..32];
        var admin = new NpgsqlConnectionStringBuilder(test.ConnectionString) { Database = "postgres" }.ConnectionString;
        var own = new NpgsqlConnectionStringBuilder(test.ConnectionString) { Database = database }.ConnectionString;
        await ExecuteAsync(admin, $"CREATE DATABASE \"{database}\"");
        try
        {
            await MigrateAsync(own, Previous);
            var before = await SchemaAsync(own);
            Assert.Equal(Tables.Select(x => x.Table), before.Select(x => x.Split(' ')[0]).Distinct());

            // A row that names nothing: the session leaves the foreign keys unchecked, so each table is filled on its own.
            foreach (var (table, values) in Tables)
            {
                await ExecuteAsync(own, $"SET session_replication_role = replica; INSERT INTO {table} {values}");
                var refused = await Assert.ThrowsAsync<PostgresException>(() => MigrateAsync(own, Drop));
                Assert.Contains("nothing was dropped", refused.MessageText, StringComparison.Ordinal);
                Assert.Equal(before, await SchemaAsync(own));
                await ExecuteAsync(own, $"DELETE FROM {table}");
            }

            // A long transaction on a table they point at, a read is enough: with the deploy's own connection settings (15 seconds) the
            // migration still gives up after 2, as the failure DatabaseMigrator retries, and nothing is dropped.
            foreach (var parent in Parents)
            {
                await using var holder = new NpgsqlConnection(own);
                await holder.OpenAsync();
                await using var held = await holder.BeginTransactionAsync();
                await using (var read = new NpgsqlCommand($"SELECT count(*) FROM {parent}", holder, held)) await read.ExecuteScalarAsync();
                var clock = Stopwatch.StartNew();
                var waited = await Record.ExceptionAsync(() => MigrateAsync(DatabaseMigrator.ForMigrations(own), Drop));
                Assert.True(waited is not null && DatabaseMigrator.IsLockTimeout(waited), $"{parent}: {waited}");
                Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(10));
                Assert.Equal(before, await SchemaAsync(own));
            }

            await MigrateAsync(own, Drop);
            Assert.Empty(await SchemaAsync(own));
            await MigrateAsync(own, Previous);
            Assert.Equal(before, await SchemaAsync(own));
            await MigrateAsync(own, null);
            Assert.Empty(await SchemaAsync(own));
        }
        finally
        {
            await ExecuteAsync(admin, $"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)");
        }
    }

    private static async Task MigrateAsync(string connection, string? target)
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).Options);
        await db.GetService<IMigrator>().MigrateAsync(target);
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    // Every column (type, null, default), constraint and index of the nine tables that exist, whatever the column order.
    private static async Task<List<string>> SchemaAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            WITH t AS (SELECT c.oid, n.nspname || '.' || c.relname AS name FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                       WHERE c.relkind = 'r' AND n.nspname || '.' || c.relname = ANY(@tables))
            SELECT line FROM (
                SELECT t.name || ' column ' || a.attname || ' ' || format_type(a.atttypid, a.atttypmod) || ' ' || a.attnotnull || ' ' || coalesce(pg_get_expr(d.adbin, d.adrelid), '-') AS line
                FROM t JOIN pg_attribute a ON a.attrelid = t.oid AND a.attnum > 0 AND NOT a.attisdropped LEFT JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
                UNION ALL SELECT t.name || ' constraint ' || k.conname || ' ' || pg_get_constraintdef(k.oid) FROM t JOIN pg_constraint k ON k.conrelid = t.oid
                UNION ALL SELECT t.name || ' index ' || pg_get_indexdef(i.indexrelid) FROM t JOIN pg_index i ON i.indrelid = t.oid) x
            ORDER BY line COLLATE "C"
            """, connection);
        command.Parameters.AddWithValue("tables", Tables.Select(x => x.Table).ToArray());
        await using var reader = await command.ExecuteReaderAsync();
        var lines = new List<string>();
        while (await reader.ReadAsync()) lines.Add(reader.GetString(0));
        return lines;
    }
}
