using MarketplaceHub.Api.Operations;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Files;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The hourly leftover sweep and files the disk will not delete (22 Dec 2026): how much one pass does, the problem record on the
// panel, the picture archive's orphans, and two API copies side by side.
[Collection("postgres-integration")]
public sealed class StuckFilePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    // One failing file made a pass read a second page and purge past its limit.
    [PostgreSqlFact]
    public async Task APass_PurgesNoMoreThanItsLimit_WhenSomeFilesFail()
    {
        var tenant = NewTenant("sf-limit");
        var stuck = NewAsset(tenant.Id, 5 * 24);
        await SeedAsync(tenant, db => db.FileAssets.AddRange([stuck, .. Enumerable.Range(0, 205).Select(_ => NewAsset(tenant.Id, 2))]));
        try
        {
            await using var db = fixture.CreateContext();
            var result = await PurgedFileRetention.SweepAsync(db, new Disk { Refused = { stuck.RelativePath } }, NullLogger.Instance, fixture.Now, CancellationToken.None);
            Assert.Equal((PurgedFileRetention.BatchSize, 1), (result.Purged, result.Failed));
            Assert.Equal(6, await db.FileAssets.CountAsync(x => x.TenantId == tenant.Id));
        }
        finally { await DeleteTenantAsync(tenant.Id); }
    }

    // Every file failing: a pass asks for a bounded number, not for all of them, and the sound file behind them still goes in the end.
    [PostgreSqlFact]
    public async Task APass_IsBounded_WhenEveryFileFails_AndASoundOneBehindThemIsReachedInTheEnd()
    {
        var tenant = NewTenant("sf-bound");
        var stuck = Enumerable.Range(0, 900).Select(_ => NewAsset(tenant.Id, 5 * 24)).ToList();
        var sound = NewAsset(tenant.Id, 1);
        await SeedAsync(tenant, db => db.FileAssets.AddRange([.. stuck, sound]));
        try
        {
            var disk = new Disk();
            disk.Refused.UnionWith(stuck.Select(x => x.RelativePath));
            var most = PurgedFileRetention.BatchSize * PurgedFileRetention.PagesPerPass;
            var passes = 0;
            // The last page takes 200 of the 301 left at random: 60 passes without the sound one do not happen (0.34^60).
            while (disk.Deleted.Count == 0 && passes++ < 60)
            {
                disk.Asked.Clear();
                await using var db = fixture.CreateContext();
                await PurgedFileRetention.SweepAsync(db, disk, NullLogger.Instance, fixture.Now, CancellationToken.None);
                Assert.InRange(disk.Asked.Count, 1, most);
                Assert.Equal(disk.Asked.Count, disk.Asked.Distinct().Count());
            }
            Assert.Equal([sound.RelativePath], disk.Deleted);
        }
        finally { await DeleteTenantAsync(tenant.Id); }
    }

    [PostgreSqlFact]
    public async Task AFileStuckForDays_OpensOneProblem_ThatClosesOnceItIsGone()
    {
        var tenant = NewTenant("sf-issue");
        var other = NewTenant("sf-fresh");
        var stuck = NewAsset(tenant.Id, 4 * 24);
        var alsoStuck = NewAsset(tenant.Id, 5 * 24);
        var fresh = NewAsset(other.Id, 2 * 24);
        await SeedAsync(tenant, db => db.FileAssets.AddRange(stuck, alsoStuck));
        await SeedAsync(other, db => db.FileAssets.Add(fresh));
        try
        {
            var disk = new Disk { Refused = { stuck.RelativePath, alsoStuck.RelativePath, fresh.RelativePath } };
            async Task PurgeAsync(int hours)
            {
                await using var db = fixture.CreateContext();
                await new LeftoverSweep(db, disk, null!).PurgeFilesAsync(fixture.Now.AddHours(hours), NullLogger.Instance, CancellationToken.None);
            }
            await PurgeAsync(0);
            await PurgeAsync(1);
            var issue = Assert.Single(await IssuesAsync(tenant.Id));
            Assert.Equal((StuckFileIssue.Code, IssueStatus.Open, 2), (issue.Code, issue.Status, issue.OccurrenceCount));
            Assert.Contains("dosya klasörünün izinlerini ve diski kontrol ettirin", issue.Summary, StringComparison.Ordinal);
            // Not yet three days: nothing to bother the owner with.
            Assert.Empty(await IssuesAsync(other.Id));

            // One of the two goes: the problem stays while the other is stuck.
            disk.Refused.Remove(stuck.RelativePath);
            await PurgeAsync(2);
            Assert.Equal(IssueStatus.Open, Assert.Single(await IssuesAsync(tenant.Id)).Status);
            disk.Refused.Remove(alsoStuck.RelativePath);
            await PurgeAsync(3);
            Assert.Equal(IssueStatus.Resolved, Assert.Single(await IssuesAsync(tenant.Id)).Status);
        }
        finally { await DeleteTenantAsync(tenant.Id); await DeleteTenantAsync(other.Id); }
    }

    // The archive's copy of a removed picture: a refused delete is not counted, keeps its record and its retry, holds no other
    // record back, and becomes the same problem after three days.
    [PostgreSqlFact]
    public async Task AnArchivedPictureTheDiskWillNotDelete_KeepsItsRecord_AndBecomesAProblem()
    {
        var tenant = NewTenant("sf-archive");
        var root = Directory.CreateTempSubdirectory("stuck-archive-").FullName;
        var folder = Path.Combine(root, tenant.Id.ToString("N"), ProductMediaArchiveStore.Folder);
        // A folder under the file's name cannot be deleted as a file on any system.
        Directory.CreateDirectory(Path.Combine(folder, "stuck.jpg"));
        await File.WriteAllTextAsync(Path.Combine(folder, "sound.jpg"), "x");
        var stuck = NewArchive(tenant.Id, "stuck.jpg");
        var sound = NewArchive(tenant.Id, "sound.jpg");
        var outside = NewArchive(tenant.Id, "../../outside.jpg");
        await SeedAsync(tenant, db => db.FileAssetArchives.AddRange(stuck, sound, outside));
        try
        {
            async Task<int> SweepAsync(int days)
            {
                await using var db = fixture.CreateContext();
                return await new LeftoverSweep(db, new Disk(), new ProductMediaArchiveStore(root)).RemoveArchiveOrphansAsync(fixture.Now.AddDays(days), NullLogger.Instance, CancellationToken.None);
            }
            Assert.Equal(2, await SweepAsync(0));
            Assert.False(File.Exists(Path.Combine(folder, "sound.jpg")));
            await using (var db = fixture.CreateContext())
                Assert.Equal(stuck.Id, (await db.FileAssetArchives.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id)).Id);
            Assert.Empty(await IssuesAsync(tenant.Id));

            Assert.Equal(0, await SweepAsync(2));
            Assert.Empty(await IssuesAsync(tenant.Id));
            Assert.Equal(0, await SweepAsync(4));
            Assert.Equal((StuckFileIssue.Code, IssueStatus.Open), Assert.Single(await IssuesAsync(tenant.Id)) is var open ? (open.Code, open.Status) : default);
            // The purge, which has nothing stuck itself, leaves the archive's problem open.
            await using (var db = fixture.CreateContext())
                await new LeftoverSweep(db, new Disk(), null!).PurgeFilesAsync(fixture.Now.AddDays(4), NullLogger.Instance, CancellationToken.None);
            Assert.Equal(IssueStatus.Open, Assert.Single(await IssuesAsync(tenant.Id)).Status);

            Directory.Delete(Path.Combine(folder, "stuck.jpg"));
            Assert.Equal(1, await SweepAsync(5));
            Assert.Equal(IssueStatus.Resolved, Assert.Single(await IssuesAsync(tenant.Id)).Status);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            await DeleteTenantAsync(tenant.Id);
        }
    }

    // An API rollover runs two copies for a while: the copy that finds the other one sweeping leaves the pass to it.
    [PostgreSqlFact]
    public async Task TwoApiCopies_NeverSweepAtTheSameTime()
    {
        var tenant = NewTenant("sf-copies");
        await SeedAsync(tenant, db => db.FileAssets.Add(NewAsset(tenant.Id, 2)));
        var root = Directory.CreateTempSubdirectory("stuck-copies-").FullName;
        try
        {
            var disk = new Disk();
            var services = new ServiceCollection();
            services.AddScoped(_ => fixture.CreateContext());
            services.AddScoped(provider => new LeftoverSweep(provider.GetRequiredService<AppDbContext>(), disk, new ProductMediaArchiveStore(root)));
            await using var provider = services.BuildServiceProvider();
            using var service = new PurgedFileRetentionService(provider.GetRequiredService<IServiceScopeFactory>(), fixture.TimeProvider, NullLogger<PurgedFileRetentionService>.Instance);
            string connectionString;
            await using (var db = fixture.CreateContext()) connectionString = db.Database.GetConnectionString()!;
            await using (var held = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString))
            {
                await held.OpenAsync();
                await using var command = new NpgsqlCommand($"SELECT pg_advisory_lock({SingleCopyWork.LeftoverSweep})", held);
                await command.ExecuteNonQueryAsync();
                Assert.False(await service.RunPassAsync(CancellationToken.None));
                Assert.Empty(disk.Asked);
            }
            Assert.True(await service.RunPassAsync(CancellationToken.None));
            Assert.Single(disk.Deleted, path => path.StartsWith(tenant.Id.ToString("N"), StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            await DeleteTenantAsync(tenant.Id);
        }
    }

    private async Task<List<OperationalIssue>> IssuesAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        return await db.OperationalIssues.AsNoTracking().Where(x => x.TenantId == tenantId).ToListAsync();
    }

    private Tenant NewTenant(string code) => new() { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}", DisplayName = code, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };

    private FileAsset NewAsset(Guid tenantId, int markedHoursAgo) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        Classification = "INVOICE_DOCUMENT",
        RelativePath = $"{tenantId:N}/{Guid.NewGuid():N}.pdf",
        MimeType = "application/pdf",
        SizeBytes = 10,
        Sha256 = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
        Status = OperationalDataMaintenanceService.PurgePendingStatus,
        CreatedAt = fixture.Now.AddDays(-9),
        ArchivedAt = fixture.Now.AddHours(-markedHoursAgo)
    };

    private FileAssetArchive NewArchive(Guid tenantId, string name) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        AssetRef = Guid.NewGuid(),
        Version = 1,
        Status = FileAssetArchiveStatus.Archived,
        SourceUrl = "https://cdn.example.com/x.jpg",
        ArchivePath = $"{tenantId:N}/{ProductMediaArchiveStore.Folder}/{name}",
        SizeBytes = 1,
        Sha256 = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
        CreatedAt = fixture.Now.AddDays(-30),
        UpdatedAt = fixture.Now.AddDays(-30)
    };

    private async Task SeedAsync(Tenant tenant, Action<AppDbContext> extra)
    {
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        extra(db);
        await db.SaveChangesAsync();
    }

    private async Task DeleteTenantAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.OperationalIssues.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.FileAssetArchives.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.FileAssets.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(row => row.Id == tenantId).ExecuteDeleteAsync();
    }

    private sealed class Disk : IPrivateFileStorage
    {
        public HashSet<string> Refused { get; } = [];
        public List<string> Asked { get; } = [];
        public List<string> Deleted { get; } = [];
        public Task<string> SaveAsync(Guid tenantId, string relativeName, string mimeType, Stream content, long maximumBytes, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<Stream> OpenReadAsync(Guid tenantId, string storedPath, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> DeleteAsync(Guid tenantId, string storedPath, CancellationToken cancellationToken)
        {
            Asked.Add(storedPath);
            if (Refused.Contains(storedPath)) return Task.FromException<bool>(new IOException("disk"));
            Deleted.Add(storedPath);
            return Task.FromResult(true);
        }
    }
}
