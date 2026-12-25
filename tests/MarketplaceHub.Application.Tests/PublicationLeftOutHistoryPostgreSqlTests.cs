using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// 21-6: what the panel's sends prove Trendyol may hold. A send that never left the panel proves nothing; one that may have left counts.
[Collection("postgres-integration")]
public sealed class PublicationLeftOutHistoryPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlTheory]
    [InlineData(JobStatus.Cancelled, 0, null, false)]
    [InlineData(JobStatus.Blocked, 1, "EXTERNAL_WRITES_DISABLED", false)]
    [InlineData(JobStatus.Cancelled, 1, "CANCELLED_BY_USER", true)]
    [InlineData(JobStatus.Blocked, 2, "EXTERNAL_WRITES_DISABLED", true)]
    [InlineData(JobStatus.Blocked, 1, "PRODUCT_BATCH_REJECTED", true)]
    [InlineData(JobStatus.Pending, 0, null, true)]
    public async Task OnlyASendThatMayHaveLeftCounts(JobStatus status, int attempts, string? code, bool counts)
    {
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"left-out-{Guid.NewGuid():N}", DisplayName = "left-out", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "PRODUCTION", DisplayName = "Trendyol", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}" };
        var product = Guid.CreateVersion7();
        IntegrationJob Create(string hash, string attributeId, JobStatus jobStatus, int attemptCount, string? errorCode)
        {
            var id = Guid.CreateVersion7();
            var key = $"product-create:{connection.Id:N}:{product:N}:{hash}";
            var items = $$"""{"items":[{"attributes":[{"attributeId":{{attributeId}},"attributeValueId":1}]}]}""";
            return new IntegrationJob { Id = id, TenantId = tenant.Id, ConnectionId = connection.Id, JobType = MarketplaceJobTypes.ProductCreate, PayloadJson = JsonSerializer.Serialize(new ProductPublicationJobPayload(id, product, Guid.CreateVersion7(), "SUBMIT", hash, items, null, null)), PayloadVersion = 1, PayloadHash = hash, JobDedupKey = key, EffectIdempotencyKey = key, Priority = 10, Status = jobStatus, AttemptCount = attemptCount, LastErrorCode = errorCode, AvailableAt = now, MaxAttempts = 10, CorrelationId = "left-out", CreatedAt = now.AddDays(-1), Version = 1 }.Stamped();
        }
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(connection);
            seed.IntegrationJobs.AddRange(Create("delivered", "10", JobStatus.Succeeded, 1, null), Create("asked", "635", status, attempts, code));
            await seed.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        var history = await PublicationLeftOutHistory.ReadAsync(db, tenant.Id, connection.Id, product, now, CancellationToken.None);
        await db.IntegrationJobs.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();

        Assert.True(history.Known);
        Assert.Contains("10", history.HeldFieldIds);
        Assert.Equal(counts, history.HeldFieldIds.Contains("635"));
    }

    // An approved product's update keeps the whole card beside the requests it sends: only the content request's list went out.
    // Mode null: a kept job that does not say which request it sent; what it may have carried counts, but proves no delivery.
    [PostgreSqlTheory]
    [InlineData("APPROVED", Pictures, true, true, false)]
    [InlineData("APPROVED", Pictures, false, false, false)]
    [InlineData("APPROVED", Attributes, false, true, true)]
    [InlineData("UNAPPROVED", Nothing, false, true, true)]
    [InlineData(null, Pictures, false, false, true)]
    public async Task AnUpdateCountsOnlyForTheListItSent(string? mode, string content, bool created, bool known, bool held)
    {
        var now = fixture.Now;
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"left-out-{Guid.NewGuid():N}", DisplayName = "left-out", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "PRODUCTION", DisplayName = "Trendyol", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}" };
        var product = Guid.CreateVersion7();
        IntegrationJob Sent(string jobType, string prefix, object payload)
        {
            var key = $"{prefix}:{connection.Id:N}:{product:N}:hash";
            return new IntegrationJob { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, JobType = jobType, PayloadJson = JsonSerializer.Serialize(payload), PayloadVersion = 1, PayloadHash = "hash", JobDedupKey = key, EffectIdempotencyKey = key, Priority = 10, Status = JobStatus.Succeeded, AttemptCount = 1, AvailableAt = now, MaxAttempts = 10, CorrelationId = "left-out", CreatedAt = now.AddDays(-1), Version = 1 }.Stamped();
        }
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(connection);
            if (created)
                seed.IntegrationJobs.Add(Sent(MarketplaceJobTypes.ProductCreate, "product-create", new ProductPublicationJobPayload(Guid.NewGuid(), product, Guid.NewGuid(), "SUBMIT", "hash", Attributes.Replace("635", "10", StringComparison.Ordinal), null, null)));
            seed.IntegrationJobs.Add(Sent(MarketplaceJobTypes.ProductUpdate, "product-update", new ProductUpdateJobPayload(Guid.NewGuid(), product, Guid.NewGuid(), "POLL_CONTENT", mode!, "hash", Attributes, content, Nothing, Nothing, null, null)));
            await seed.SaveChangesAsync();
        }

        await using var db = fixture.CreateContext();
        var history = await PublicationLeftOutHistory.ReadAsync(db, tenant.Id, connection.Id, product, now, CancellationToken.None);
        await db.IntegrationJobs.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();

        Assert.Equal((known, held), (history.Known, history.HeldFieldIds.Contains("635")));
    }

    private const string Nothing = """{"items":[]}""";
    private const string Pictures = """{"items":[{"barcode":"1","images":[{"url":"https://example.test/1.jpg"}]}]}""";
    private const string Attributes = """{"items":[{"barcode":"1","attributes":[{"attributeId":635,"attributeValueId":1}]}]}""";
}
