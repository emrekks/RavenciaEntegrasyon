using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Files;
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
                var found = await new ReturnEvidenceStore(db, null!, TimeProvider.System, null!).SaveAsync(tenant.Id, [1, 2, 3], "application/pdf", hash, "kanit.pdf", 1024, CancellationToken.None);
                Assert.Equal(oldest.Id, found.Value!.Id);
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

    private const long Gigabyte = 1024L * 1024 * 1024;

    // Unattached evidence is limited per firm and day: what belongs to a decision, is older than a day, was deleted or is
    // another firm's does not count, and a file stored before is still found when the limit is reached.
    [PostgreSqlFact]
    public async Task UnattachedEvidenceIsLimitedPerFirmAndDay()
    {
        await using var run = await StartAsync();
        var half = Gigabyte / 2;
        var known = run.Asset(half, hash: Sha([7]));
        var attached = run.Asset(half);
        await run.AddAsync(known, attached, run.Asset(Gigabyte, hoursOld: 25), run.Asset(Gigabyte, status: "DELETED"), run.Asset(Gigabyte, tenantId: run.Other.Id));

        // Half of the limit is attached to a decision below; until then both halves count.
        var refused = await run.SaveAsync([1]);
        Assert.Equal(("EVIDENCE_UNATTACHED_LIMIT", 409), (refused.Error!.Code, refused.Error.Status));
        Assert.Contains("1 GB", refused.Error.Message, StringComparison.Ordinal);
        Assert.Contains("iade kararıyla gönderin", refused.Error.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(run.Root, run.Tenant.Id.ToString("N"))));
        Assert.Equal(known.Id, (await run.SaveAsync([7])).Value!.Id);

        await run.AttachAsync(attached);
        var stored = (await run.SaveAsync([1])).Value!;
        Assert.Equal([1], await File.ReadAllBytesAsync(Path.Combine(run.Root, stored.RelativePath)));
    }

    // A last part of the disk stays free; free space that cannot be read refuses nothing.
    [PostgreSqlFact]
    public async Task EvidenceIsNotTakenWhenTheDiskIsNearlyFull()
    {
        await using var run = await StartAsync();
        var refused = await run.SaveAsync([1], free: 5 * Gigabyte);
        Assert.Equal(("EVIDENCE_STORAGE_LOW", 409), (refused.Error!.Code, refused.Error.Status));
        Assert.True((await run.SaveAsync([1], free: 5 * Gigabyte + 1)).Succeeded);
        Assert.True((await run.SaveAsync([2], free: null)).Succeeded);
    }

    private static string Sha(byte[] bytes) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));

    private async Task<Run> StartAsync()
    {
        var run = new Run(fixture);
        await using var db = fixture.CreateContext();
        db.Tenants.AddRange(run.Tenant, run.Other);
        await db.SaveChangesAsync();
        return run;
    }

    private sealed class Run(PostgreSqlTenantIsolationFixture fixture) : IAsyncDisposable
    {
        private static readonly DateTimeOffset Now = new(2027, 1, 2, 9, 0, 0, TimeSpan.Zero);
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "marketplacehub-evidence", Guid.NewGuid().ToString("N"));
        public Tenant Tenant { get; } = NewTenant();
        public Tenant Other { get; } = NewTenant();

        private static Tenant NewTenant() => new() { Id = Guid.CreateVersion7(), Code = $"evidence-{Guid.NewGuid():N}"[..20], DisplayName = "evidence", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = Now, UpdatedAt = Now, Version = 1 };

        public FileAsset Asset(long size, string? hash = null, int hoursOld = 1, string status = "ACTIVE", Guid? tenantId = null) => new()
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId ?? Tenant.Id,
            Classification = "RETURN_EVIDENCE",
            RelativePath = $"{Guid.NewGuid():N}.pdf",
            MimeType = "application/pdf",
            SizeBytes = size,
            Sha256 = hash ?? Sha(Guid.NewGuid().ToByteArray()),
            Status = status,
            CreatedAt = Now.AddHours(-hoursOld)
        };

        public async Task AddAsync(params FileAsset[] assets)
        {
            await using var db = fixture.CreateContext();
            db.FileAssets.AddRange(assets);
            await db.SaveChangesAsync();
        }

        public async Task AttachAsync(FileAsset asset)
        {
            var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = Tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "STAGE", DisplayName = "Kanıt", ExternalStoreId = $"s-{Guid.NewGuid():N}"[..12], Status = "ACTIVE", ApiVersion = "V1" };
            var order = new Order { Id = Guid.CreateVersion7(), TenantId = Tenant.Id, ConnectionId = connection.Id, ExternalOrderId = $"{Guid.NewGuid():N}", OrderNumber = $"{Guid.NewGuid():N}", Currency = "TRY", OrderedAt = Now, CustomerSnapshotJson = "{}", ShipmentAddressSnapshotJson = "{}", InvoiceAddressSnapshotJson = "{}", DerivedStatus = "DELIVERED", CreatedAt = Now, UpdatedAt = Now, Version = 1 };
            var claim = new ReturnClaim { Id = Guid.CreateVersion7(), TenantId = Tenant.Id, ConnectionId = connection.Id, OrderId = order.Id, ExternalClaimId = $"{Guid.NewGuid():N}", Status = ReturnClaimStatus.ActionRequired, RawStatus = "WaitingInAction", CreatedAt = Now, UpdatedAt = Now };
            var decision = new ReturnDecision { Id = Guid.CreateVersion7(), TenantId = Tenant.Id, ClaimId = claim.Id, Action = "REJECT", IdempotencyKey = $"{Guid.NewGuid():N}", Status = "PENDING", ActorUserId = Guid.Empty, CreatedAt = Now };
            await using var db = fixture.CreateContext();
            db.PlatformConnections.Add(connection);
            OrderSnapshots.Derive(order);
            db.Orders.Add(order);
            db.ReturnClaims.Add(claim);
            db.ReturnDecisions.Add(decision);
            db.ReturnEvidence.Add(new ReturnEvidence { Id = Guid.CreateVersion7(), TenantId = Tenant.Id, ClaimId = claim.Id, DecisionId = decision.Id, FileAssetId = asset.Id, EvidenceKind = "REJECTION", Checksum = asset.Sha256, CreatedAt = Now });
            await db.SaveChangesAsync();
        }

        public async Task<ServiceResult<FileAsset>> SaveAsync(byte[] bytes, long? free = 100 * Gigabyte)
        {
            await using var db = fixture.CreateContext();
            var store = new ReturnEvidenceStore(db, new PrivateFileStorage(Root), new Contracts.FrozenClock(Now), new ProductMediaArchiveStore(Root)) { FreeBytes = () => free };
            return await store.SaveAsync(Tenant.Id, bytes, "application/pdf", Sha(bytes), "kanit.pdf", 1024, CancellationToken.None);
        }

        public async ValueTask DisposeAsync()
        {
            Guid[] tenants = [Tenant.Id, Other.Id];
            await using var db = fixture.CreateContext();
            await db.ReturnEvidence.Where(x => tenants.Contains(x.TenantId)).ExecuteDeleteAsync();
            await db.ReturnDecisions.Where(x => tenants.Contains(x.TenantId)).ExecuteDeleteAsync();
            await db.ReturnClaims.Where(x => tenants.Contains(x.TenantId)).ExecuteDeleteAsync();
            await db.Orders.Where(x => tenants.Contains(x.TenantId)).ExecuteDeleteAsync();
            await db.IntegrationOutboxEvents.Where(x => tenants.Contains(x.TenantId)).ExecuteDeleteAsync();
            await db.PlatformConnections.Where(x => tenants.Contains(x.TenantId)).ExecuteDeleteAsync();
            await db.FileAssets.Where(x => tenants.Contains(x.TenantId)).ExecuteDeleteAsync();
            await db.Tenants.Where(x => tenants.Contains(x.Id)).ExecuteDeleteAsync();
            if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
    }
}
