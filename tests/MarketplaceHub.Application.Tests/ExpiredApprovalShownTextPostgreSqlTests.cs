using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// An N11 approval check that expired before 25 Dec 2026 is stored asking for the barcode: every screen that reads the
// stored job or attempt text shows today's sentence (stock code), and the records are not changed.
[Collection("postgres-integration")]
public sealed class ExpiredApprovalShownTextPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const string Stored = "N11 ürün onayı 7 gün içinde sonuçlanmadı; ürün bu sürede onaylanmadı ya da N11 listelerinde bulunamadı. Barkodu N11 satıcı panelinden kontrol edip yayın durumunu yeniden sorgulayın.";

    [PostgreSqlFact]
    public async Task Every_screen_shows_a_stored_barcode_sentence_of_n11_with_the_stock_code()
    {
        var tenantId = Guid.CreateVersion7();
        var now = DateTimeOffset.UtcNow;
        var connection = new PlatformConnection
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            PublicId = Guid.CreateVersion7(),
            PlatformCode = "N11",
            DisplayName = "N11",
            ExternalStoreId = $"approval-{Guid.NewGuid():N}",
            ApiVersion = "v1",
            Environment = "PRODUCTION",
            Status = "ACTIVE",
            SettingsJson = "{}",
            Version = 1
        };
        var job = new IntegrationJob
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            ConnectionId = connection.Id,
            JobType = MarketplaceJobTypes.ProductApprovalReconcile,
            PayloadJson = "{}",
            PayloadVersion = 1,
            PayloadHash = "h",
            JobDedupKey = $"approval:{Guid.NewGuid():N}",
            EffectIdempotencyKey = $"approval:{Guid.NewGuid():N}",
            Status = JobStatus.ManualReview,
            AttemptCount = 1,
            LastErrorCode = "PRODUCT_APPROVAL_DEADLINE_EXPIRED",
            LastErrorSummary = Stored,
            AvailableAt = now.AddMinutes(-5),
            CorrelationId = "approval",
            CreatedAt = now.AddMinutes(-5),
            CompletedAt = now.AddMinutes(-4),
            Version = 1
        }.Stamped();
        var attempt = new JobAttempt
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            JobId = job.Id,
            AttemptNumber = 1,
            StartedAt = now.AddMinutes(-5),
            CompletedAt = now.AddMinutes(-4),
            Succeeded = false,
            ErrorCode = job.LastErrorCode,
            ErrorSummary = Stored
        };
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(new Tenant { Id = tenantId, Code = $"approval-{Guid.NewGuid():N}", DisplayName = "approval", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 });
            seed.PlatformConnections.Add(connection);
            seed.IntegrationJobs.Add(job);
            seed.JobAttempts.Add(attempt);
            await seed.SaveChangesAsync();
        }
        try
        {
            await using var db = fixture.CreateContext();
            var jobs = new JobOperationsService(db, TimeProvider.System);
            var detail = (await jobs.GetAsync(tenantId, job.Id, CancellationToken.None)).Value!;
            var failures = await jobs.FailuresAsync(tenantId, job.JobType, TimeSpan.FromHours(24), null, 1, 20, CancellationToken.None);
            var health = (await new ApiHealthSignalsService(db, TimeProvider.System).AttemptsAsync(tenantId, connection.Id, null, 1, 20, CancellationToken.None)).Value!;
            var dashboard = Assert.Single(await DashboardIntegrationMatrix.QueryAsync(db, tenantId, now, CancellationToken.None));

            var expected = ProductApprovalReconciliationPolicy.DeadlineExpiredMessage("N11", now, now.AddDays(7));
            Assert.Equal(expected, detail.Job.LastErrorSummary);
            Assert.Equal(expected, Assert.Single(detail.Attempts).ErrorSummary);
            Assert.Equal(expected, Assert.Single(failures.Groups).Reason);
            Assert.Equal(expected, Assert.Single(failures.Items).Reason);
            Assert.Equal(expected, Assert.Single(health.Items).ErrorSummary);
            Assert.Equal(expected, dashboard.Issue);
            Assert.Equal(Stored, (await db.JobAttempts.AsNoTracking().SingleAsync(x => x.TenantId == tenantId)).ErrorSummary);
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            await cleanup.JobAttempts.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
            await cleanup.IntegrationJobs.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        }
    }
}
