using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Scan row L22-5: two uploads of the same evidence at the same moment may both be stored (no unique index holds them
// apart). Every later upload of that file still answers with one of them, always the same one, instead of failing.
[Collection("postgres-integration")]
public sealed class ReturnEvidenceStorePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    [PostgreSqlFact]
    public async Task TheSameFileStoredTwice_IsFoundAsTheOldestRecord()
    {
        var now = new DateTimeOffset(2026, 12, 20, 9, 0, 0, TimeSpan.Zero);
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"evidence-{Guid.NewGuid():N}"[..20], DisplayName = "evidence", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var hash = new string('A', 64);
        FileAsset Asset(int seconds) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            Classification = "RETURN_EVIDENCE",
            RelativePath = $"{Guid.NewGuid():N}.pdf",
            MimeType = "application/pdf",
            SizeBytes = 3,
            Sha256 = hash,
            Status = "ACTIVE",
            CreatedAt = now.AddSeconds(seconds)
        };
        var (later, oldest) = (Asset(1), Asset(0));
        try
        {
            await using (var db = fixture.CreateContext())
            {
                db.Tenants.Add(tenant);
                db.FileAssets.AddRange(later, oldest);
                await db.SaveChangesAsync();
            }
            await using (var db = fixture.CreateContext())
            {
                var found = await new ReturnEvidenceStore(db, null!, TimeProvider.System).SaveAsync(tenant.Id, [1, 2, 3], "application/pdf", hash, "kanit.pdf", 1024, CancellationToken.None);
                Assert.Equal(oldest.Id, found.Id);
                Assert.Equal(2, await db.FileAssets.CountAsync(x => x.TenantId == tenant.Id));
            }
        }
        finally
        {
            await using var db = fixture.CreateContext();
            await db.FileAssets.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await db.Tenants.Where(x => x.Id == tenant.Id).ExecuteDeleteAsync();
        }
    }
}
