using MarketplaceHub.Api.Security;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner, 1 Dec 2026: five Hepsiburada PRODUCT_UPDATE jobs blocked on 30 Nov by a bug fixed since kept Entegrasyon Durumu's
// Ürün cell "Hata Var" (and the row in "N konu dikkatinizi bekliyor") for a week, with nothing left for him to do.
// "Görüldü Olarak İşaretle" marks a flow's failures as seen up to the newest one shown: they no longer count, a later
// failure does again, a retry still running stays late, and nothing else (another flow, store or tenant) changes.
[Collection("postgres-integration")]
public sealed class IntegrationFailureAcknowledgementPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task A_mark_hides_the_seen_failures_of_its_flow_only_and_a_later_failure_shows_again()
    {
        var now = DateTimeOffset.UtcNow;
        var tenantId = Guid.CreateVersion7();
        var otherTenantId = Guid.CreateVersion7();
        var marked = Connection(tenantId, "HEPSIBURADA", "A Hepsiburada");
        var neighbour = Connection(tenantId, "HEPSIBURADA", "B Hepsiburada");
        var foreign = Connection(otherTenantId, "HEPSIBURADA", "C Hepsiburada");
        var userId = Guid.CreateVersion7();
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.AddRange(Tenant(tenantId, now), Tenant(otherTenantId, now));
            seed.PlatformConnections.AddRange(marked, neighbour, foreign);
            seed.IntegrationJobs.AddRange(
                Failed(marked, MarketplaceJobTypes.ProductUpdate, now.AddDays(-1)), Failed(marked, MarketplaceJobTypes.ProductUpdate, now.AddDays(-1).AddMinutes(5)),
                Failed(marked, MarketplaceJobTypes.HepsiburadaReturnSync, now.AddHours(-3)),
                Failed(neighbour, MarketplaceJobTypes.ProductUpdate, now.AddDays(-1)),
                Failed(foreign, MarketplaceJobTypes.ProductUpdate, now.AddDays(-1)));
            await seed.SaveChangesAsync();
        }
        try
        {
            var before = await MatrixAsync(tenantId, now);
            var products = before[marked.Id].Cells["products"];
            Assert.Equal("bad", products.State);
            Assert.Equal(now.AddDays(-1).AddMinutes(5), products.LastFailureAt!.Value, TimeSpan.FromMilliseconds(1));
            Assert.NotNull(before[marked.Id].Issue);

            await using (var db = fixture.CreateContext())
            {
                var result = await IntegrationFailureAcknowledgements.AcknowledgeAsync(db, tenantId, userId,
                    new DashboardIntegrationAcknowledgeCommand(marked.Id, [new("products", products.LastFailureAt!.Value)]), now, "test", CancellationToken.None);
                Assert.True(result.Succeeded);
                Assert.Equal(1, result.Value!.Acknowledged);
            }

            var after = await MatrixAsync(tenantId, now);
            var seen = after[marked.Id].Cells["products"];
            // The cell shows what is left: no success in the window, so no data, never "Hata Var".
            Assert.Equal("off", seen.State);
            Assert.Null(seen.LastFailureAt);
            Assert.NotNull(seen.Acknowledged);
            // The other flow of the same store is not covered by the mark.
            Assert.Equal("bad", after[marked.Id].Cells["returns"].State);
            Assert.Equal("bad", after[neighbour.Id].Cells["products"].State);
            Assert.Equal("bad", (await MatrixAsync(otherTenantId, now))[foreign.Id].Cells["products"].State);

            await using (var db = fixture.CreateContext())
            {
                await IntegrationFailureAcknowledgements.AcknowledgeAsync(db, tenantId, userId,
                    new DashboardIntegrationAcknowledgeCommand(marked.Id, [new("returns", after[marked.Id].Cells["returns"].LastFailureAt!.Value)]), now, "test", CancellationToken.None);
                Assert.Equal(1, await db.AuditLogs.CountAsync(x => x.TenantId == tenantId && x.Action == IntegrationFailureAcknowledgements.AuditAction && x.TargetId == marked.Id.ToString("D") && x.Reason.StartsWith("returns")));
            }
            var quiet = await MatrixAsync(tenantId, now);
            // Nothing of the store needs a look any more: no cell in error and no issue (the row leaves the counter).
            Assert.DoesNotContain(quiet[marked.Id].Cells.Values, cell => cell.State == "bad");
            Assert.Null(quiet[marked.Id].Issue);
            Assert.NotNull(quiet[neighbour.Id].Issue);

            // A failure after the mark is red again; a retry still running stays late (a live state no mark hides).
            await using (var seed = fixture.CreateContext())
            {
                seed.IntegrationJobs.Add(Failed(marked, MarketplaceJobTypes.ProductUpdate, now.AddMinutes(-1), JobStatus.RetryScheduled, "HTTP_503"));
                await seed.SaveChangesAsync();
            }
            Assert.Equal("warn", (await MatrixAsync(tenantId, now))[marked.Id].Cells["products"].State);
            await using (var seed = fixture.CreateContext())
            {
                seed.IntegrationJobs.Add(Failed(marked, MarketplaceJobTypes.ProductUpdate, now.AddSeconds(-10)));
                await seed.SaveChangesAsync();
            }
            var again = await MatrixAsync(tenantId, now);
            Assert.Equal("bad", again[marked.Id].Cells["products"].State);
            Assert.NotNull(again[marked.Id].Cells["products"].LastFailureAt);
            Assert.NotNull(again[marked.Id].Issue);
        }
        finally
        {
            await using var cleanup = fixture.CreateContext();
            Guid[] tenants = [tenantId, otherTenantId];
            await cleanup.IntegrationJobs.Where(x => tenants.Contains(x.TenantId)).ExecuteDeleteAsync();
            await cleanup.IntegrationFailureAcknowledgements.Where(x => tenants.Contains(x.TenantId)).ExecuteDeleteAsync();
        }
    }

    [PostgreSqlFact]
    public async Task A_mark_of_another_tenants_connection_or_of_an_unknown_flow_is_refused()
    {
        var now = DateTimeOffset.UtcNow;
        var tenantId = Guid.CreateVersion7();
        var otherTenantId = Guid.CreateVersion7();
        var foreign = Connection(otherTenantId, "TRENDYOL", "Foreign");
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.AddRange(Tenant(tenantId, now), Tenant(otherTenantId, now));
            seed.PlatformConnections.Add(foreign);
            await seed.SaveChangesAsync();
        }
        await using var db = fixture.CreateContext();
        var refused = await IntegrationFailureAcknowledgements.AcknowledgeAsync(db, tenantId, Guid.CreateVersion7(), new(foreign.Id, [new("products", now)]), now, "test", CancellationToken.None);
        Assert.Equal(404, refused.Error!.Status);
        var unknown = await IntegrationFailureAcknowledgements.AcknowledgeAsync(db, otherTenantId, Guid.CreateVersion7(), new(foreign.Id, [new("webhook", now)]), now, "test", CancellationToken.None);
        Assert.Equal("INTEGRATION_ACK_FLOW_INVALID", unknown.Error!.Code);
        Assert.False(await db.IntegrationFailureAcknowledgements.AnyAsync(x => x.ConnectionId == foreign.Id));
    }

    private async Task<Dictionary<Guid, DashboardIntegrationRowView>> MatrixAsync(Guid tenantId, DateTimeOffset now)
    {
        await using var db = fixture.CreateContext();
        return (await DashboardIntegrationMatrix.QueryAsync(db, tenantId, now, CancellationToken.None)).ToDictionary(x => x.ConnectionId);
    }

    private static Tenant Tenant(Guid id, DateTimeOffset now) => new() { Id = id, Code = $"ack-{Guid.NewGuid():N}", DisplayName = "ack", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };

    private static IntegrationJob Failed(PlatformConnection connection, string type, DateTimeOffset at, JobStatus status = JobStatus.Blocked, string code = "PRODUCT_UPDATE_LISTING_STATE_MISSING") => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = connection.TenantId,
        ConnectionId = connection.Id,
        JobType = type,
        PayloadJson = "{}",
        PayloadVersion = 1,
        PayloadHash = "h",
        JobDedupKey = $"ack:{Guid.NewGuid():N}",
        EffectIdempotencyKey = $"ack:{Guid.NewGuid():N}",
        Status = status,
        LastErrorCode = code,
        LastErrorSummary = "Ürün güncelleme kaydı eksik.",
        AvailableAt = at,
        CorrelationId = "test",
        CreatedAt = at.AddMinutes(-1),
        CompletedAt = status == JobStatus.RetryScheduled ? null : at,
        Version = 1
    };

    private static PlatformConnection Connection(Guid tenantId, string platform, string name) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        PublicId = Guid.CreateVersion7(),
        PlatformCode = platform,
        Environment = "PRODUCTION",
        DisplayName = name,
        ExternalStoreId = $"store-{Guid.NewGuid():N}",
        Status = "ACTIVE",
        ApiVersion = "V1",
        SettingsJson = "{}",
        Version = 1
    };
}

// "Görüldü Olarak İşaretle" is the owner's and administrators' statement; every other role gets 403.
public sealed class IntegrationFailureAcknowledgementRoleTests
{
    [Fact]
    public void Only_the_owner_and_administrators_may_mark()
    {
        var roles = RoleAuthorizationMiddleware.RolesFor("POST", "/api/v1/dashboard/integration-acknowledgements")!;
        Assert.Contains("OWNER", roles);
        Assert.Contains("ADMINISTRATOR", roles);
        Assert.DoesNotContain("OPERATIONS", roles);
        Assert.DoesNotContain("ACCOUNTING", roles);
        Assert.DoesNotContain("READONLY", roles);
    }
}
