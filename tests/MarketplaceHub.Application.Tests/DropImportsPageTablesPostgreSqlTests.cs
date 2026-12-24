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
    private const string Previous = "20261223171433_MakeChannelOfferVatNullable";
    private const string AllTables = "field_provenance,import_column_mappings,import_column_profiles,import_decisions,import_match_candidates,import_sessions,import_staging_records";

    [PostgreSqlTheory]
    [InlineData("import_sessions", """
        INSERT INTO catalog.import_sessions ("Id", "TenantId", "SourceType", "Status", "TotalRows", "ValidRows", "ErrorRows", "ReviewRows", "CreatedAt", "UpdatedAt", "Version")
        VALUES (gen_random_uuid(), gen_random_uuid(), 't', 't', 0, 0, 0, 0, now(), now(), 1)
        """)]
    [InlineData("import_column_profiles", """
        INSERT INTO catalog.import_column_profiles ("Id", "TenantId", "Name", "CreatedAt", "Version")
        VALUES (gen_random_uuid(), gen_random_uuid(), 'p', now(), 1)
        """)]
    [InlineData("import_column_mappings", """
        ALTER TABLE catalog.import_column_mappings DROP CONSTRAINT "FK_import_column_mappings_import_column_profiles_TenantId_Prof~";
        INSERT INTO catalog.import_column_mappings ("Id", "TenantId", "ProfileId", "SortOrder", "SourceColumn", "TargetField")
        VALUES (gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), 0, 's', 't')
        """)]
    [InlineData("import_staging_records", """
        ALTER TABLE catalog.import_staging_records DROP CONSTRAINT "FK_import_staging_records_import_sessions_TenantId_SessionId";
        INSERT INTO catalog.import_staging_records ("Id", "TenantId", "SessionId", "RowNumber", "RowHash", "RawJson", "SafeValuesJson", "ValidationErrorsJson", "ReviewStatus")
        VALUES (gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), 1, 'h', 'r', 's', 'e', 't')
        """)]
    [InlineData("import_match_candidates", """
        INSERT INTO catalog.import_match_candidates ("Id", "TenantId", "SessionId", "StagingRecordId", "MatchRule", "SafeSummary", "Status", "Version")
        VALUES (gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), 'r', 's', 't', 1)
        """)]
    [InlineData("import_decisions", """
        ALTER TABLE catalog.import_decisions DROP CONSTRAINT "FK_import_decisions_import_match_candidates_TenantId_Candidate~";
        INSERT INTO catalog.import_decisions ("Id", "TenantId", "CandidateId", "ActorUserId", "Decision", "DecidedAt", "Version")
        VALUES (gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), 'd', now(), 1)
        """)]
    [InlineData("field_provenance", """
        INSERT INTO catalog.field_provenance ("Id", "TenantId", "SessionId", "StagingRecordId", "ProductId", "FieldName", "ValueHash", "AppliedAt")
        VALUES (gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), 'f', 'h', now())
        """)]
    public async Task TheEmptyTablesGo_AndARowStopsTheMigrationBeforeAnythingIsDropped(string table, string oneRow)
    {
        var delete = $"DELETE FROM catalog.{table}";
        try
        {
            Assert.Null(await TablesAsync());
            await MigrateAsync(Previous);
            Assert.Equal(AllTables, await TablesAsync());

            await ExecuteAsync(oneRow);
            var refused = await Assert.ThrowsAsync<PostgresException>(() => MigrateAsync(null));
            Assert.Contains("has rows", refused.MessageText, StringComparison.Ordinal);
            Assert.Equal(AllTables, await TablesAsync());

            await ExecuteAsync(delete);
            await MigrateAsync(null);
            Assert.Null(await TablesAsync());
        }
        finally
        {
            if (await TablesAsync() is not null) await ExecuteAsync(delete);
            await MigrateAsync(null);
        }
    }

    private async Task MigrateAsync(string? target)
    {
        await using var db = fixture.CreateContext();
        await db.GetService<IMigrator>().MigrateAsync(target);
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var db = fixture.CreateContext();
        await db.Database.ExecuteSqlRawAsync(sql);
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
