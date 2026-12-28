using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Tenant plan, task 1.6: 20261228022922_AddTenantLinkKeys builds the (TenantId, Id) keys next to running writers, so it can stop half way.
// Run again it must end the same, whatever the first run left.
[Collection("postgres-integration")]
public sealed class TenantLinkKeysPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Migration = "20261228022922_AddTenantLinkKeys";
    private const string Links = "20261228023907_TenantScopedLinks";
    private static readonly string[] Tables = ["catalog.commission_tariff_rows", "integration.jobs", "ops.panel_notifications", "ops.push_devices"];

    [PostgreSqlFact]
    public async Task The_migration_run_again_after_a_half_run_ends_with_the_same_valid_keys()
    {
        await using var db = fixture.CreateContext();
        // As it was before the links of the release after it (TenantScopedLinks), which need the keys.
        await RunAsync(db, Links, down: true);
        // As a stop left it: two keys made, a third index built but not made the key, the fourth not begun.
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE integration.jobs DROP CONSTRAINT \"AK_jobs_TenantId_Id\"; CREATE UNIQUE INDEX \"UX_jobs_tenant_link\" ON integration.jobs (\"TenantId\", \"Id\")");
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE catalog.commission_tariff_rows DROP CONSTRAINT \"AK_commission_tariff_rows_TenantId_Id\"");
        await RunAsync(db, Migration);
        await AssertKeysAsync(db);
        await RunAsync(db, Migration);
        await AssertKeysAsync(db);
        await RunAsync(db, Links);
    }

    private static async Task RunAsync(AppDbContext db, string id, bool down = false)
    {
        var migrations = db.GetService<IMigrationsAssembly>();
        var migration = migrations.CreateMigration(migrations.Migrations[id], db.Database.ProviderName!);
        foreach (var command in db.GetService<IMigrationsSqlGenerator>().Generate(down ? migration.DownOperations : migration.UpOperations)) await db.Database.ExecuteSqlRawAsync(command.CommandText.Replace("{", "{{", StringComparison.Ordinal).Replace("}", "}}", StringComparison.Ordinal));
    }

    private static async Task AssertKeysAsync(AppDbContext db)
    {
        var keys = await db.Database.SqlQueryRaw<string>("""
            SELECT c.conrelid::regclass::text AS "Value" FROM pg_constraint c JOIN pg_index i ON i.indexrelid = c.conindid
            WHERE c.contype = 'u' AND i.indisvalid AND pg_get_constraintdef(c.oid) = 'UNIQUE ("TenantId", "Id")'
              AND c.conrelid IN ('integration.jobs'::regclass, 'ops.push_devices'::regclass, 'ops.panel_notifications'::regclass, 'catalog.commission_tariff_rows'::regclass)
            """).ToListAsync();
        Assert.Equal(Tables, keys.Order(StringComparer.Ordinal));
        Assert.Empty(await db.Database.SqlQueryRaw<string>("SELECT relname AS \"Value\" FROM pg_class WHERE relname LIKE 'UX\\_%\\_tenant\\_link'").ToListAsync());
    }
}
