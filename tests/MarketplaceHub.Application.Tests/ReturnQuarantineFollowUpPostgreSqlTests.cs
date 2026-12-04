using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Review of 4 Dec 2026 on the return quarantine: a quarantined claim is read again by its number, a failed claim puts back
// only its own tracked changes, the Genel Bakış matrix shows unseen rows on the return flow, and resolved rows age out.
public sealed partial class PostgreSqlTenantIsolationTests
{
    [PostgreSqlFact]
    public async Task ReturnRead_ReadsAQuarantinedClaimAgainByItsNumber_AndResolvesIt()
    {
        var (tenant, connection, _) = await SeedReadGuardConnectionAsync("b8-reread", "N11", "RETURNS");
        try
        {
            await using (var db = fixture.CreateContext())
            {
                await ReturnQuarantine.NoteAsync(db, tenant.Id, connection.Id, "N11", "R-OLD", ReturnQuarantinePolicy.ClaimIngestInvalid, CancellationToken.None);
                await ReturnQuarantine.NoteAsync(db, tenant.Id, connection.Id, "N11", "R-NEW", ReturnQuarantinePolicy.ClaimIngestInvalid, CancellationToken.None);
                // R-OLD was last seen two hours ago; R-NEW just now (it waits for its hour).
                await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE sales.return_quarantine SET "LastSeenAt" = now() - interval '2 hours' WHERE "TenantId" = {tenant.Id} AND "ExternalClaimId" = 'R-OLD'""");
            }
            var port = new QuarantineReturnPort([], []) { ByNumber = { ["R-OLD"] = Claim("R-OLD", "{}") } };

            var result = await RunReadGuardJobAsync(tenant.Id, connection.Id, MarketplaceJobTypes.ReturnSync, returns: port);

            Assert.True(result.Succeeded, result.ErrorSummary);
            Assert.Equal(["R-OLD"], port.ReadByNumber);
            await using var check = fixture.CreateContext();
            var rows = await check.ReturnQuarantine.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToDictionaryAsync(x => x.ExternalClaimId);
            Assert.Equal(ReturnQuarantinePolicy.Resolved, rows["R-OLD"].Status);
            Assert.Equal(ReturnQuarantinePolicy.Waiting, rows["R-NEW"].Status);
        }
        finally { await DeleteReadGuardTenantAsync(tenant.Id); }
    }

    [PostgreSqlFact]
    public async Task AFailedClaimPutsBackOnlyItsOwnTrackedChanges()
    {
        var tenant = NewTenant("b8-putback");
        var connection = NewQuestionConnection(tenant);
        await using (var seed = fixture.CreateContext())
        {
            seed.Tenants.Add(tenant);
            seed.PlatformConnections.Add(connection);
            await seed.SaveChangesAsync();
        }
        try
        {
            await using var db = fixture.CreateContext();
            var earlier = new ReturnQuarantineEntry { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, PlatformCode = "N11", ExternalClaimId = "E-1", ReasonCode = "A", Status = ReturnQuarantinePolicy.Waiting, FirstSeenAt = fixture.Now, LastSeenAt = fixture.Now };
            var untouched = new ReturnQuarantineEntry { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, PlatformCode = "N11", ExternalClaimId = "E-2", ReasonCode = "A", Status = ReturnQuarantinePolicy.Waiting, FirstSeenAt = fixture.Now, LastSeenAt = fixture.Now };
            db.ReturnQuarantine.AttachRange(earlier, untouched);
            earlier.ReasonCode = "EARLIER-CLAIM";
            var before = ReturnReadService.PendingEntities(db);

            // The failing claim changes the earlier claim's entity again, another loaded one, and adds one.
            earlier.ReasonCode = "FAILED-CLAIM";
            untouched.ReasonCode = "FAILED-CLAIM";
            var added = new ReturnQuarantineEntry { Id = Guid.CreateVersion7(), TenantId = tenant.Id, ConnectionId = connection.Id, PlatformCode = "N11", ExternalClaimId = "E-3", ReasonCode = "A", Status = ReturnQuarantinePolicy.Waiting, FirstSeenAt = fixture.Now, LastSeenAt = fixture.Now };
            db.ReturnQuarantine.Add(added);
            ReturnReadService.PutBackClaimChanges(db, before);

            Assert.Equal("EARLIER-CLAIM", earlier.ReasonCode);
            Assert.Equal(EntityState.Modified, db.Entry(earlier).State);
            Assert.Equal("A", untouched.ReasonCode);
            Assert.Equal(EntityState.Unchanged, db.Entry(untouched).State);
            Assert.Equal(EntityState.Detached, db.Entry(added).State);
        }
        finally { await DeleteReadGuardTenantAsync(tenant.Id); }
    }

    [PostgreSqlFact]
    public async Task ReturnQuarantine_ShowsOnTheMatrixReturnFlow_AndResolvedRowsAgeOut()
    {
        var (tenant, connection, _) = await SeedReadGuardConnectionAsync("b8-matrix", "N11", "RETURNS");
        try
        {
            await using (var db = fixture.CreateContext())
            {
                await ReturnQuarantine.NoteAsync(db, tenant.Id, connection.Id, "N11", "M-1", ReturnQuarantinePolicy.ClaimIngestInvalid, CancellationToken.None);
                var row = (await DashboardIntegrationMatrix.QueryAsync(db, tenant.Id, fixture.Now, CancellationToken.None)).Single(x => x.ConnectionId == connection.Id);
                Assert.Equal("bad", row.Cells["returns"].State);
                Assert.Contains("iade talebi içeri alınamadı", row.Issue);

                await ReturnQuarantine.NoteAsync(db, tenant.Id, connection.Id, "N11", "M-OLD", ReturnQuarantinePolicy.ClaimIngestInvalid, CancellationToken.None);
                await ReturnQuarantine.ResolveAsync(db, tenant.Id, connection.Id, "M-OLD", CancellationToken.None);
                await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE sales.return_quarantine SET "ResolvedAt" = now() - interval '91 days' WHERE "TenantId" = {tenant.Id} AND "ExternalClaimId" = 'M-OLD'""");
                await ReturnQuarantine.NoteAsync(db, tenant.Id, connection.Id, "N11", "M-RECENT", ReturnQuarantinePolicy.ClaimIngestInvalid, CancellationToken.None);
                await ReturnQuarantine.ResolveAsync(db, tenant.Id, connection.Id, "M-RECENT", CancellationToken.None);
            }
            await using (var db = fixture.CreateContext())
            {
                var removed = await new JobRetentionService(db, TimeProvider.System).PurgeResolvedReturnQuarantineAsync(ReturnQuarantinePolicy.ResolvedRetention, 5, CancellationToken.None);
                Assert.True(removed >= 1);
                var left = await db.ReturnQuarantine.AsNoTracking().Where(x => x.TenantId == tenant.Id).Select(x => x.ExternalClaimId).OrderBy(x => x).ToListAsync();
                Assert.Equal(["M-1", "M-RECENT"], left);
            }
        }
        finally { await DeleteReadGuardTenantAsync(tenant.Id); }
    }
}
