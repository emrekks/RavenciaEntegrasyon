using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The migration that drops the seven tables of the removed Imports page, through EF's own migrator: empty tables go and come
// back empty with Down(); a row in one of them stops the migration with every table still there.
[Collection("postgres-integration")]
public sealed class DropImportsPageTablesPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Previous = "20261222163240_DropPushApnsCredentials";
    private const string AllTables = "field_provenance,import_column_mappings,import_column_profiles,import_decisions,import_match_candidates,import_sessions,import_staging_records";

    [PostgreSqlFact]
    public async Task TheEmptyTablesGo_AndARowStopsTheMigrationBeforeAnythingIsDropped()
    {
        var profile = Guid.CreateVersion7();
        try
        {
            Assert.Null(await TablesAsync());
            await MigrateAsync(Previous);
            Assert.Equal(AllTables, await TablesAsync());

            await ExecuteAsync($"""INSERT INTO catalog.import_column_profiles ("Id", "TenantId", "Name", "CreatedAt", "Version") VALUES ({profile}, {Guid.CreateVersion7()}, 'p', {fixture.Now}, 1)""");
            var refused = await Assert.ThrowsAsync<PostgresException>(() => MigrateAsync(null));
            Assert.Contains("has rows", refused.MessageText, StringComparison.Ordinal);
            Assert.Equal(AllTables, await TablesAsync());

            await ExecuteAsync($"""DELETE FROM catalog.import_column_profiles WHERE "Id" = {profile}""");
            await MigrateAsync(null);
            Assert.Null(await TablesAsync());
        }
        finally
        {
            if (await TablesAsync() is not null) await ExecuteAsync($"""DELETE FROM catalog.import_column_profiles WHERE "Id" = {profile}""");
            await MigrateAsync(null);
        }
    }

    private async Task MigrateAsync(string? target)
    {
        await using var db = fixture.CreateContext();
        await db.GetService<IMigrator>().MigrateAsync(target);
    }

    private async Task ExecuteAsync(FormattableString sql)
    {
        await using var db = fixture.CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync(sql);
    }

    // Null: none of them.
    private async Task<string?> TablesAsync()
    {
        await using var db = fixture.CreateContext();
        return await db.Database.SqlQuery<string?>($"""
            SELECT string_agg(table_name, ',' ORDER BY table_name COLLATE "C") AS "Value" FROM information_schema.tables
            WHERE table_schema = 'catalog' AND (table_name LIKE 'import\_%' OR table_name = 'field_provenance')
            """).SingleAsync();
    }
}
