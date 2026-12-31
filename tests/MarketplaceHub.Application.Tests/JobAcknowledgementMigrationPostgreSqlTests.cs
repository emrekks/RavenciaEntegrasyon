using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The IntegrationJobAcknowledgements migration carries the dashboard's flow marks (integration.failure_acknowledgements)
// over to the failed jobs they covered (JobAcknowledgementCarryOver). Run on a database of its own: migrated to the
// release before, seeded with old marks, migrated up, rerun, migrated down and up again.
[Collection("postgres-integration")]
public sealed class JobAcknowledgementMigrationPostgreSqlTests
{
    private const string Previous = "20261201150733_MarketplaceComparisonNotApproved";

    [PostgreSqlFact]
    public async Task The_old_flow_marks_become_marks_of_exactly_the_failed_jobs_they_covered()
    {
        var baseConnection = new Npgsql.NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION"));
        var database = $"mh_jack_{Guid.NewGuid():N}"[..32];
        var admin = new Npgsql.NpgsqlConnectionStringBuilder(baseConnection.ConnectionString) { Database = "postgres", Pooling = false };
        await Execute(admin.ConnectionString, $"CREATE DATABASE \"{database}\"");
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(new Npgsql.NpgsqlConnectionStringBuilder(baseConnection.ConnectionString) { Database = database, Pooling = false }.ConnectionString).Options;
        try
        {
            await using (var db = TestDb.New(options)) await db.GetService<IMigrator>().MigrateAsync(Previous);

            var now = new DateTimeOffset(2026, 12, 1, 16, 31, 0, TimeSpan.Zero);
            var upTo = now.AddMinutes(-1);
            var owner = Guid.CreateVersion7();
            Guid tenantA = Guid.CreateVersion7(), tenantB = Guid.CreateVersion7(), tenantC = Guid.CreateVersion7();
            var hbA = Connection(tenantA, "HEPSIBURADA");
            var tyA = Connection(tenantA, "TRENDYOL");
            var hbB = Connection(tenantB, "HEPSIBURADA");
            var hbC = Connection(tenantC, "HEPSIBURADA");
            // Tenant A marked Hepsiburada's Ürün and Stok, and Trendyol's Fiyat; tenant B marked Hepsiburada's Ürün; C nothing.
            var covered = Job(hbA, MarketplaceJobTypes.ProductUpdate, JobStatus.Blocked, upTo.AddHours(-2));
            var coveredDead = Job(hbA, MarketplaceJobTypes.ProductCreate, JobStatus.Dead, upTo);
            var coveredReview = Job(hbA, MarketplaceJobTypes.StockReconciliation, JobStatus.ManualReview, now.AddMinutes(-12));
            var sharedType = Job(hbA, MarketplaceJobTypes.PriceInventorySync, JobStatus.Dead, now.AddMinutes(-25));
            var afterMark = Job(hbA, MarketplaceJobTypes.ProductUpdate, JobStatus.Blocked, upTo.AddSeconds(1));
            var succeeded = Job(hbA, MarketplaceJobTypes.ProductUpdate, JobStatus.Succeeded, upTo.AddHours(-1));
            var retrying = Job(hbA, MarketplaceJobTypes.ProductUpdate, JobStatus.RetryScheduled, upTo.AddHours(-1));
            var otherFlow = Job(hbA, MarketplaceJobTypes.ReturnSync, JobStatus.Dead, upTo.AddHours(-1));
            var otherConnection = Job(tyA, MarketplaceJobTypes.ProductUpdate, JobStatus.Dead, upTo.AddHours(-1));
            var tyPrice = Job(tyA, MarketplaceJobTypes.PriceInventorySync, JobStatus.Dead, upTo.AddHours(-1));
            var tenantBJob = Job(hbB, MarketplaceJobTypes.ProductUpdate, JobStatus.Dead, upTo.AddHours(-3));
            var tenantBLate = Job(hbB, MarketplaceJobTypes.ProductUpdate, JobStatus.Dead, upTo.AddHours(-1));
            var tenantCJob = Job(hbC, MarketplaceJobTypes.ProductUpdate, JobStatus.Dead, upTo.AddHours(-1));
            // The model writes these columns; at this migration they do not exist yet, so they are here for the seeding only.
            await using (var db = TestDb.New(options)) await db.Database.ExecuteSqlRawAsync(LaterColumns("ADD COLUMN", " timestamptz", " varchar(24)", " uuid"));
            await using (var seed = TestDb.New(options))
            {
                seed.Tenants.AddRange(Tenant(tenantA, now), Tenant(tenantB, now), Tenant(tenantC, now));
                seed.PlatformConnections.AddRange(hbA, tyA, hbB, hbC);
                seed.IntegrationJobs.AddRange(covered, coveredDead, coveredReview, sharedType, afterMark, succeeded, retrying, otherFlow, otherConnection, tyPrice, tenantBJob, tenantBLate, tenantCJob);
                seed.IntegrationFailureAcknowledgements.AddRange(
                    Mark(hbA, "products", upTo, now, owner),
                    Mark(hbA, "stock", now.AddMinutes(-10), now.AddMinutes(-10), owner),
                    Mark(hbA, "price", now.AddMinutes(-20), now.AddMinutes(-20), owner),
                    Mark(tyA, "price", upTo, now, owner),
                    Mark(hbB, "products", upTo.AddHours(-2), now, owner));
                await seed.SaveChangesAsync();
            }
            await using (var db = TestDb.New(options)) await db.Database.ExecuteSqlRawAsync(LaterColumns("DROP COLUMN", "", "", ""));

            await using (var db = TestDb.New(options)) await db.Database.MigrateAsync();
            var expected = new[] { covered.Id, coveredDead.Id, coveredReview.Id, sharedType.Id, tyPrice.Id, tenantBJob.Id }.Order().ToArray();
            await using (var check = TestDb.New(options))
            {
                var marks = await check.IntegrationJobAcknowledgements.AsNoTracking().ToListAsync();
                Assert.Equal(expected, marks.Select(x => x.JobId).Order().ToArray());
                Assert.All(marks, mark => Assert.Equal(owner, mark.AcknowledgedByUserId));
                Assert.Equal(new[] { tenantA, tenantB }.Order().ToArray(), marks.Select(x => x.TenantId).Distinct().Order().ToArray());
                Assert.DoesNotContain(marks, mark => mark.TenantId == tenantC);
                // Where flows share a job type (Stok and Fiyat both carry the price/stock push), the newest mark wins.
                Assert.Equal(now.AddMinutes(-10), marks.Single(x => x.JobId == sharedType.Id).AcknowledgedAt);
                // Each carried mark holds for its job, as the panel reads it.
                var jobs = await check.IntegrationJobs.AsNoTracking().Where(x => expected.Contains(x.Id)).ToDictionaryAsync(x => x.Id);
                Assert.All(marks, mark => Assert.True(SeenMarks.JobMarkHolds(jobs[mark.JobId], mark)));
                // Nothing else changed: the jobs keep their states.
                Assert.Equal(JobStatus.Blocked, jobs[covered.Id].Status);

                // Rerunning the statement adds nothing.
                await check.Database.ExecuteSqlRawAsync(JobAcknowledgementCarryOver.Sql());
                Assert.Equal(expected.Length, await check.IntegrationJobAcknowledgements.CountAsync());
            }

            // Down drops the new table and keeps the old marks; up again carries them over the same way.
            await using (var db = TestDb.New(options)) await db.GetService<IMigrator>().MigrateAsync(Previous);
            Assert.False(await TableExists(options, "job_acknowledgements"));
            await using (var check = TestDb.New(options)) Assert.Equal(5, await check.IntegrationFailureAcknowledgements.CountAsync());
            await using (var db = TestDb.New(options)) await db.Database.MigrateAsync();
            await using (var check = TestDb.New(options)) Assert.Equal(expected, (await check.IntegrationJobAcknowledgements.Select(x => x.JobId).ToListAsync()).Order().ToArray());

            // An empty old table carries nothing over.
            await using (var db = TestDb.New(options)) await db.GetService<IMigrator>().MigrateAsync(Previous);
            await using (var db = TestDb.New(options)) await db.IntegrationFailureAcknowledgements.ExecuteDeleteAsync();
            await using (var db = TestDb.New(options)) await db.Database.MigrateAsync();
            await using (var check = TestDb.New(options)) Assert.Equal(0, await check.IntegrationJobAcknowledgements.CountAsync());
        }
        finally
        {
            Npgsql.NpgsqlConnection.ClearAllPools();
            await Execute(admin.ConnectionString, $"DROP DATABASE IF EXISTS \"{database}\" WITH (FORCE)");
        }
    }

    private static string LaterColumns(string action, string time, string text, string id) =>
        $"ALTER TABLE iam.tenants {action} \"ClosedAt\"{time}, {action} \"SendHeldSince\"{time}, {action} \"SendReleasedAt\"{time}, {action} \"PackageId\"{id}, "
        + $"{action} \"DeletionRequestedAt\"{time}, {action} \"DeletionStartedAt\"{time}, {action} \"DeletedAt\"{time}; "
        + $"ALTER TABLE integration.platform_connections {action} \"StatusBeforeTenantClose\"{text}, {action} \"ReopenState\"{text}, "
        + $"{action} \"ConnectedAt\"{time}, {action} \"OpeningState\"{text}, {action} \"FirstSendState\"{text}, {action} \"FirstSendAt\"{time};";

    private static async Task Execute(string connectionString, string sql)
    {
        await using var connection = new Npgsql.NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<bool> TableExists(DbContextOptions<AppDbContext> options, string table)
    {
        await using var db = TestDb.New(options);
        return await db.Database.SqlQuery<bool>($"SELECT EXISTS (SELECT 1 FROM information_schema.tables WHERE table_schema = 'integration' AND table_name = {table}) AS \"Value\"").SingleAsync();
    }

    private static Tenant Tenant(Guid id, DateTimeOffset now) => new() { Id = id, Code = $"jackm-{Guid.NewGuid():N}", DisplayName = "jackm", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };

    private static IntegrationFailureAcknowledgement Mark(PlatformConnection connection, string flow, DateTimeOffset upTo, DateTimeOffset at, Guid user) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = connection.TenantId,
        ConnectionId = connection.Id,
        Flow = flow,
        AcknowledgedUpTo = upTo,
        AcknowledgedByUserId = user,
        AcknowledgedByName = "Sahip",
        AcknowledgedAt = at
    };

    private static IntegrationJob Job(PlatformConnection connection, string type, JobStatus status, DateTimeOffset endedAt) => new IntegrationJob
    {
        Id = Guid.CreateVersion7(),
        TenantId = connection.TenantId,
        ConnectionId = connection.Id,
        JobType = type,
        PayloadJson = "{}",
        PayloadVersion = 1,
        PayloadHash = "h",
        JobDedupKey = $"jackm:{Guid.NewGuid():N}",
        EffectIdempotencyKey = $"jackm:{Guid.NewGuid():N}",
        Status = status,
        LastErrorCode = status == JobStatus.Succeeded ? null : "SOME_ERROR",
        AvailableAt = endedAt,
        CorrelationId = "test",
        CreatedAt = endedAt.AddMinutes(-1),
        CompletedAt = status is JobStatus.RetryScheduled ? null : endedAt,
        Version = 1
    }.Stamped();

    private static PlatformConnection Connection(Guid tenantId, string platform) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        PublicId = Guid.CreateVersion7(),
        PlatformCode = platform,
        Environment = "PRODUCTION",
        DisplayName = platform,
        ExternalStoreId = $"store-{Guid.NewGuid():N}",
        Status = "ACTIVE",
        ApiVersion = "V1",
        SettingsJson = "{}",
        Version = 1
    };
}
