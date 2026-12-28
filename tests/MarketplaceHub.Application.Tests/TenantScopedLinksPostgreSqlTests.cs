using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Persistence.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Tenant plan, task 1.6: a row of one tenant cannot name another tenant's row; the database refuses it, whatever the code does.
[Collection("postgres-integration")]
public sealed class TenantScopedLinksPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    // Every foreign key between two tables that hold a tenant carries it, one to one; the tenant's own table and the people are apart.
    [PostgreSqlFact]
    public async Task Every_link_between_two_tenant_tables_carries_the_tenant()
    {
        await using var db = fixture.CreateContext();
        var links = await db.Database.SqlQueryRaw<string>("""
            SELECT c.conrelid::regclass::text || ' ' || c.conname || CASE WHEN c.convalidated AND EXISTS (
                SELECT 1 FROM unnest(c.conkey, c.confkey) AS pair(mine, theirs)
                WHERE pair.mine = child.attnum AND pair.theirs = parent.attnum) THEN ':carries' ELSE ':open' END AS "Value"
            FROM pg_constraint c
            JOIN pg_attribute child ON child.attrelid = c.conrelid AND child.attname = 'TenantId' AND NOT child.attisdropped
            JOIN pg_attribute parent ON parent.attrelid = c.confrelid AND parent.attname = 'TenantId' AND NOT parent.attisdropped
            WHERE c.contype = 'f'
            """).ToListAsync();
        Assert.True(links.Count > 60, $"Only {links.Count} links were read.");
        var open = links.Where(x => x.EndsWith(":open", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList();
        Assert.True(open.Count == 0, $"A link that would accept another tenant's row. Make its key (TenantId, X) over (TenantId, Id), as AddTenantLinkKeys and TenantScopedLinks do: {string.Join(", ", open)}");
    }

    [PostgreSqlFact]
    public async Task Another_tenants_job_is_refused_and_a_deleted_file_empties_only_the_link()
    {
        var (mine, other) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var (job, file, product) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        var now = DateTimeOffset.UtcNow;
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Tenants.AddRange(new Tenant { Id = mine, DisplayName = "A", Code = $"a-{mine:N}" }, new Tenant { Id = other, DisplayName = "B", Code = $"b-{other:N}" });
        await db.SaveChangesAsync();
        db.IntegrationJobs.Add(new IntegrationJob { Id = job, TenantId = mine, JobType = "x", JobDedupKey = $"links:{job:N}", PayloadJson = "{}", PayloadHash = "x", EffectIdempotencyKey = $"links:{job:N}", CorrelationId = "links", CreatedAt = now, AvailableAt = now, MaxAttempts = 1 });
        db.FileAssets.Add(new FileAsset { Id = file, TenantId = mine, Classification = "SIZE_CHART", RelativePath = $"{file:N}.png", MimeType = "image/png", SizeBytes = 1, Sha256 = $"{file:N}", Status = "READY", CreatedAt = now });
        await db.SaveChangesAsync();

        await db.Database.ExecuteSqlAsync($"SAVEPOINT refused");
        db.JobAttempts.Add(new JobAttempt { Id = Guid.CreateVersion7(), TenantId = other, JobId = job, AttemptNumber = 1, StartedAt = now });
        var refused = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, Assert.IsType<PostgresException>(refused.InnerException).SqlState);
        await db.Database.ExecuteSqlAsync($"ROLLBACK TO SAVEPOINT refused");
        db.ChangeTracker.Clear();

        // The database's own rule alone: the card is not needed for it, so its keys are left out of this transaction.
        await db.Database.ExecuteSqlAsync($"ALTER TABLE catalog.product_size_charts DROP CONSTRAINT \"FK_product_size_charts_products_TenantId_ProductId\"");
        db.Set<ProductSizeChart>().Add(new ProductSizeChart { Id = product, TenantId = mine, ProductId = product, FileAssetId = file, LastGeneratedAssetId = file, UpdatedAt = now });
        db.JobAttempts.Add(new JobAttempt { Id = Guid.CreateVersion7(), TenantId = mine, JobId = job, AttemptNumber = 1, StartedAt = now });
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlAsync($"DELETE FROM ops.file_assets WHERE \"TenantId\" = {mine} AND \"Id\" = {file}");
        await db.Database.ExecuteSqlAsync($"DELETE FROM integration.jobs WHERE \"TenantId\" = {mine} AND \"Id\" = {job}");
        var chart = await db.Set<ProductSizeChart>().AsNoTracking().SingleAsync(x => x.Id == product);
        Assert.Equal((mine, null, null), (chart.TenantId, chart.FileAssetId, chart.LastGeneratedAssetId));
        Assert.False(await db.JobAttempts.AnyAsync(x => x.JobId == job));
        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task The_migration_swaps_the_keys_back_and_forth_and_ends_the_same_after_a_stop()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var migration = new TenantScopedLinks();
        async Task RunAsync(IEnumerable<MigrationOperation> operations)
        {
            foreach (var operation in operations.Cast<SqlOperation>()) await db.Database.ExecuteSqlRawAsync(operation.Sql);
        }
        async Task<string> KeysAsync() => string.Join('\n', await db.Database.SqlQueryRaw<string>("""
            SELECT conrelid::regclass::text || ' ' || conname || ' ' || pg_get_constraintdef(oid) AS "Value" FROM pg_constraint
            WHERE contype = 'f' ORDER BY 1
            """).ToListAsync());
        var after = await KeysAsync();
        await RunAsync(migration.DownOperations);
        var before = await KeysAsync();
        Assert.Contains("FOREIGN KEY (\"JobId\") REFERENCES integration.jobs(\"Id\") ON DELETE CASCADE", before, StringComparison.Ordinal);
        Assert.Equal(after.Split('\n').Length, before.Split('\n').Length);
        for (var stop = 1; stop < 9; stop++)
        {
            await RunAsync(migration.UpOperations.Take(stop));
            await RunAsync(migration.UpOperations);
            Assert.Equal(after, await KeysAsync());
            await RunAsync(migration.DownOperations.Take(stop));
            await RunAsync(migration.DownOperations);
            Assert.Equal(before, await KeysAsync());
        }
        await transaction.RollbackAsync();
    }
}
