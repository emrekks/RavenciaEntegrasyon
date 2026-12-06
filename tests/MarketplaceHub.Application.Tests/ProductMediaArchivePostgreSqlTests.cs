using System.Text.Json;
using MarketplaceHub.Application.Tests.Contracts;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Files;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The picture archive against PostgreSQL (phase 1, 6 Dec 2026): a run archives the due pictures and a second run reads
// nothing again; a capped run resumes where it stopped; a picture added later is picked up; a failure is recorded with its
// reason, attempt and retry time; other bytes from the source never replace version 1; damaged copies are found and
// repaired; records of removed pictures go; the scheduler queues the jobs only when switched on and only when work is due;
// and nothing a marketplace receives or the panel shows changes.
[Collection("postgres-integration")]
public sealed class ProductMediaArchivePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private static readonly ProductMediaArchiveOptions Fast = new(true, 300, TimeSpan.Zero, 400, 100, TimeSpan.FromMinutes(5));

    [PostgreSqlFact]
    public async Task ARun_ArchivesEveryDuePicture_AndASecondRunReadsNothingAgain()
    {
        var (tenant, assets) = await SeedAsync("pma-idem", 3);
        var root = NewRoot();
        var source = new FakeSource(url => Ok(ProductMediaArchiveTests.Jpeg(1200, 1800, (byte)url.AbsoluteUri.GetHashCode())));
        try
        {
            var first = await RunArchiveAsync(tenant.Id, root, source, Fast);
            Assert.Equal((3, 3, 0), (first.Checked, first.Archived, first.Failed));
            await using (var db = fixture.CreateContext())
            {
                var records = await db.FileAssetArchives.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToListAsync();
                Assert.Equal(3, records.Count);
                Assert.All(records, record =>
                {
                    Assert.Equal((1, FileAssetArchiveStatus.Archived, "image/jpeg", 1200, 1800), (record.Version, record.Status, record.MimeType, record.Width, record.Height));
                    Assert.Equal(TimeSpan.Zero, record.FetchedAt!.Value.Offset);
                    Assert.Equal("\"etag\"", record.SourceETag);
                    var bytes = File.ReadAllBytes(Path.Combine(root, record.ArchivePath!));
                    Assert.Equal((record.SizeBytes, record.Sha256), (bytes.LongLength, ProductMediaArchiveStore.Sha256Of(bytes)));
                });
                var summary = await Service(db, root, source, Fast).SummaryAsync(tenant.Id, CancellationToken.None);
                Assert.Equal((3, 3, 0, 0), (summary.Total, summary.Archived, summary.Pending, summary.Failed));
                Assert.Equal(records.Sum(x => x.SizeBytes), summary.Bytes);
            }
            Assert.Equal(3, source.Calls.Count);
            Assert.All(source.Calls, call => Assert.Null(call.IfNoneMatch));

            var second = await RunArchiveAsync(tenant.Id, root, source, Fast);
            Assert.Equal(0, second.Checked);
            Assert.Equal(3, source.Calls.Count);
        }
        finally { await CleanupAsync(tenant.Id, root); }
    }

    [PostgreSqlFact]
    public async Task ACappedRun_ResumesWhereItStopped_AndANewPictureIsPickedUp()
    {
        var (tenant, assets) = await SeedAsync("pma-resume", 3);
        var root = NewRoot();
        var source = new FakeSource(url => Ok(ProductMediaArchiveTests.Jpeg(10, 10, (byte)url.AbsoluteUri.GetHashCode())));
        try
        {
            var capped = Fast with { ArchiveBatch = 2 };
            Assert.Equal(2, (await RunArchiveAsync(tenant.Id, root, source, capped)).Archived);
            Assert.Equal(1, (await RunArchiveAsync(tenant.Id, root, source, capped)).Archived);
            Assert.Equal(0, (await RunArchiveAsync(tenant.Id, root, source, capped)).Checked);
            Assert.Equal(3, source.Calls.Select(x => x.Uri).Distinct().Count());

            // A picture added later (an import, "add by URL") is due on the next run.
            var added = Asset(tenant.Id, "https://cdn.example.com/later/1_org_zoom.jpg");
            await using (var db = fixture.CreateContext())
            {
                db.FileAssets.Add(added);
                await db.SaveChangesAsync();
            }
            var next = await RunArchiveAsync(tenant.Id, root, source, capped);
            Assert.Equal((1, 1), (next.Checked, next.Archived));
            Assert.Equal(new Uri(added.RelativePath), source.Calls[^1].Uri);
        }
        finally { await CleanupAsync(tenant.Id, root); }
    }

    [PostgreSqlFact]
    public async Task AFailure_IsRecordedWithReasonAndRetryTime_AndNotFoundThreeTimesIsSourceGone()
    {
        var (tenant, assets) = await SeedAsync("pma-fail", 2);
        var root = NewRoot();
        var clock = new MutableClock(new DateTimeOffset(fixture.Now.UtcTicks - fixture.Now.UtcTicks % TimeSpan.TicksPerSecond, TimeSpan.Zero));
        var missing = assets[0].RelativePath;
        var source = new FakeSource(url => url.AbsoluteUri == missing
            ? new ImageFetch(ImageFetchStatus.HttpError, 403, null, null, null, null, null)
            : new ImageFetch(ImageFetchStatus.HttpError, 503, null, null, null, null, null));
        try
        {
            var run = await RunArchiveAsync(tenant.Id, root, source, Fast, clock);
            Assert.Equal((2, 0, 2), (run.Checked, run.Archived, run.Failed));
            await using (var db = fixture.CreateContext())
            {
                var records = await db.FileAssetArchives.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToDictionaryAsync(x => x.AssetRef);
                var gone = records[assets[0].Id];
                Assert.Equal((FileAssetArchiveStatus.Failed, ProductMediaArchivePolicy.SourceNotFound, 1), (gone.Status, gone.FailureReason, gone.AttemptCount));
                Assert.Equal(clock.GetUtcNow() + TimeSpan.FromHours(1), gone.NextAttemptAt);
                var busy = records[assets[1].Id];
                Assert.Equal((FileAssetArchiveStatus.Failed, ProductMediaArchivePolicy.SourceError, 1), (busy.Status, busy.FailureReason, busy.AttemptCount));
                Assert.Equal(clock.GetUtcNow() + TimeSpan.FromMinutes(15), busy.NextAttemptAt);
                Assert.Null(gone.ArchivePath);
                var summary = await Service(db, root, source, Fast).SummaryAsync(tenant.Id, CancellationToken.None);
                Assert.Equal(2, summary.Failed);
                Assert.Equal(1, summary.FailedByReason[ProductMediaArchivePolicy.SourceNotFound]);
                Assert.Equal(1, summary.FailedByReason[ProductMediaArchivePolicy.SourceError]);
            }
            // Not due before its time.
            Assert.Equal(0, (await RunArchiveAsync(tenant.Id, root, source, Fast, clock)).Checked);
            clock.Advance(TimeSpan.FromHours(1));
            Assert.Equal(2, (await RunArchiveAsync(tenant.Id, root, source, Fast, clock)).Checked);
            clock.Advance(TimeSpan.FromHours(6));
            var third = await RunArchiveAsync(tenant.Id, root, source, Fast, clock);
            Assert.Equal(1, third.SourceGone);
            await using (var db = fixture.CreateContext())
            {
                var gone = await db.FileAssetArchives.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.AssetRef == assets[0].Id);
                Assert.Equal((FileAssetArchiveStatus.SourceGone, 3, (DateTimeOffset?)null), (gone.Status, gone.AttemptCount, gone.NextAttemptAt));
                Assert.Equal(1, (await Service(db, root, source, Fast).SummaryAsync(tenant.Id, CancellationToken.None)).SourceGone);
            }
        }
        finally { await CleanupAsync(tenant.Id, root); }
    }

    [PostgreSqlFact]
    public async Task OtherBytesFromTheSource_BecomeANewVersion_AndVersionOneStaysAsItWas()
    {
        var (tenant, assets) = await SeedAsync("pma-version", 1);
        var root = NewRoot();
        var original = ProductMediaArchiveTests.Jpeg(1200, 1800, 1);
        var changed = ProductMediaArchiveTests.Jpeg(1000, 1500, 2);
        var serve = original;
        var source = new FakeSource(_ => Ok(serve));
        try
        {
            await RunArchiveAsync(tenant.Id, root, source, Fast);
            FileAssetArchive first;
            await using (var db = fixture.CreateContext())
                first = await db.FileAssetArchives.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);

            // The source still serves the same bytes: nothing changes.
            var same = await RunVerifyAsync(tenant.Id, root, source, Fast);
            Assert.Equal((1, 0, 0), (same.SourcesChecked, same.SourcesChanged, same.SourcesGone));
            Assert.Equal("\"etag\"", source.Calls[^1].IfNoneMatch);

            serve = changed;
            var check = await RunVerifyAsync(tenant.Id, root, source, Fast);
            Assert.Equal(1, check.SourcesChanged);
            // Seen again: no third version.
            await RunVerifyAsync(tenant.Id, root, source, Fast);
            await using (var db = fixture.CreateContext())
            {
                var records = await db.FileAssetArchives.AsNoTracking().Where(x => x.TenantId == tenant.Id).OrderBy(x => x.Version).ToListAsync();
                Assert.Equal([1, 2], records.Select(x => x.Version));
                var head = records[0];
                Assert.Equal((first.Sha256, first.ArchivePath, first.SizeBytes, first.Width), (head.Sha256, head.ArchivePath, head.SizeBytes, head.Width));
                Assert.Equal(original, File.ReadAllBytes(Path.Combine(root, head.ArchivePath!)));
                Assert.NotNull(head.SourceChangedAt);
                Assert.Equal(changed, File.ReadAllBytes(Path.Combine(root, records[1].ArchivePath!)));
                Assert.Equal((1000, 1500), (records[1].Width!.Value, records[1].Height!.Value));
                Assert.Equal(1, (await Service(db, root, source, Fast).SummaryAsync(tenant.Id, CancellationToken.None)).SourceChanged);
            }
        }
        finally { await CleanupAsync(tenant.Id, root); }
    }

    [PostgreSqlFact]
    public async Task TheVerification_FindsDamageAndGoneSources_TheArchiveRepairs_AndRemovedPicturesLoseTheirCopies()
    {
        var (tenant, assets) = await SeedAsync("pma-verify", 3);
        var root = NewRoot();
        var gone = false;
        var source = new FakeSource(url => gone && url.AbsoluteUri == assets[1].RelativePath
            ? new ImageFetch(ImageFetchStatus.HttpError, 404, null, null, null, null, null)
            : Ok(ProductMediaArchiveTests.Jpeg(10, 10, (byte)url.AbsoluteUri.GetHashCode())));
        try
        {
            await RunArchiveAsync(tenant.Id, root, source, Fast);
            Dictionary<Guid, FileAssetArchive> records;
            await using (var db = fixture.CreateContext())
                records = await db.FileAssetArchives.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToDictionaryAsync(x => x.AssetRef);
            File.Delete(Path.Combine(root, records[assets[0].Id].ArchivePath!));
            gone = true;
            // The third picture is removed from the panel (its row purged).
            await using (var db = fixture.CreateContext())
                await db.FileAssets.Where(x => x.Id == assets[2].Id).ExecuteDeleteAsync();

            var verify = await RunVerifyAsync(tenant.Id, root, source, Fast);
            Assert.Equal((1, 1, 1), (verify.Orphans, verify.FilesDamaged, verify.SourcesGone));
            Assert.False(File.Exists(Path.Combine(root, records[assets[2].Id].ArchivePath!)));
            await using (var db = fixture.CreateContext())
            {
                var now = await db.FileAssetArchives.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToDictionaryAsync(x => x.AssetRef);
                Assert.False(now.ContainsKey(assets[2].Id));
                Assert.Equal((FileAssetArchiveStatus.Damaged, ProductMediaArchivePolicy.ArchiveMissing), (now[assets[0].Id].Status, now[assets[0].Id].FailureReason));
                Assert.Equal(FileAssetArchiveStatus.Archived, now[assets[1].Id].Status);
                Assert.NotNull(now[assets[1].Id].SourceGoneAt);
                var summary = await Service(db, root, source, Fast).SummaryAsync(tenant.Id, CancellationToken.None);
                Assert.Equal((2, 1, 1, 1), (summary.Total, summary.Damaged, summary.Archived, summary.ArchivedSourceGone));
            }

            // The archive pass restores the damaged copy from the source (same bytes).
            var repair = await RunArchiveAsync(tenant.Id, root, source, Fast);
            Assert.Equal(1, repair.Repaired);
            await using (var db = fixture.CreateContext())
            {
                var head = await db.FileAssetArchives.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.AssetRef == assets[0].Id);
                Assert.Equal((FileAssetArchiveStatus.Archived, (string?)null), (head.Status, head.FailureReason));
                Assert.Equal(ProductMediaArchiveStore.Check.Ok, await new ProductMediaArchiveStore(root).CheckAsync(tenant.Id, head.ArchivePath!, head.SizeBytes!.Value, head.Sha256!, CancellationToken.None));
            }
        }
        finally { await CleanupAsync(tenant.Id, root); }
    }

    [PostgreSqlFact]
    public async Task TheScheduler_QueuesOnlyWhenSwitchedOn_AndOnlyWhenWorkIsDue()
    {
        var (tenant, _) = await SeedAsync("pma-sched", 1);
        var root = NewRoot();
        try
        {
            var off = new ConfigurationBuilder().Build();
            var on = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ProductMediaArchive:Enabled"] = "true" }).Build();
            await using (var db = fixture.CreateContext())
                Assert.Equal(0, await new ScheduledJobProducer(db, fixture.TimeProvider, off).QueueProductMediaArchiveAsync(fixture.Now, CancellationToken.None, tenant.Id));
            await using (var db = fixture.CreateContext())
            {
                await new ScheduledJobProducer(db, fixture.TimeProvider, on).QueueProductMediaArchiveAsync(fixture.Now, CancellationToken.None, tenant.Id);
                await db.SaveChangesAsync();
            }
            await using (var db = fixture.CreateContext())
            {
                var job = await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
                Assert.Equal((ProductMediaJobTypes.Archive, (Guid?)null, JobPriorityPolicy.Recovery), (job.JobType, job.ConnectionId, job.Priority));
                // While it is open nothing else is queued for the tenant.
                await new ScheduledJobProducer(db, fixture.TimeProvider, on).QueueProductMediaArchiveAsync(fixture.Now.AddMinutes(11), CancellationToken.None, tenant.Id);
                await db.SaveChangesAsync();
                Assert.Equal(1, await db.IntegrationJobs.CountAsync(x => x.TenantId == tenant.Id));
                await db.IntegrationJobs.Where(x => x.TenantId == tenant.Id).ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Succeeded));
            }
            // Archived: the next bucket queues the verification only.
            await RunArchiveAsync(tenant.Id, root, new FakeSource(_ => Ok(ProductMediaArchiveTests.Jpeg(10, 10))), Fast);
            await using (var db = fixture.CreateContext())
            {
                await new ScheduledJobProducer(db, fixture.TimeProvider, on).QueueProductMediaArchiveAsync(fixture.Now.AddHours(7), CancellationToken.None, tenant.Id);
                await db.SaveChangesAsync();
                var types = await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.Status != JobStatus.Succeeded).Select(x => x.JobType).ToListAsync();
                Assert.Equal([ProductMediaJobTypes.Verify], types);
            }
        }
        finally { await CleanupAsync(tenant.Id, root); }
    }

    // Phase 1 changes nothing outside: every marketplace's create, update and price-stock payload and the picture rows the
    // panel reads its picture addresses from are byte for byte the same after the archive and its verification ran.
    [PostgreSqlFact]
    public async Task PublishingPayloadsAndPanelPictures_AreUnchangedByTheArchive()
    {
        var seeded = await ModelComposerGoldenPostgreSqlTests.SeedAsync(fixture, "same");
        var root = NewRoot();
        try
        {
            var before = await ModelComposerGoldenPostgreSqlTests.PayloadsAsync(fixture, seeded);
            var picturesBefore = await PictureRowsAsync(seeded.Tenant.Id);
            var source = new FakeSource(url => Ok(ProductMediaArchiveTests.Jpeg(1200, 1800, (byte)url.AbsoluteUri.GetHashCode())));
            var run = await RunArchiveAsync(seeded.Tenant.Id, root, source, Fast);
            Assert.True(run.Archived > 0);
            await RunVerifyAsync(seeded.Tenant.Id, root, source, Fast);

            Assert.Equal(before, await ModelComposerGoldenPostgreSqlTests.PayloadsAsync(fixture, seeded));
            Assert.Equal(picturesBefore, await PictureRowsAsync(seeded.Tenant.Id));
            Assert.All(before.Where(x => x.Contains("cdn.example.com", StringComparison.Ordinal)), payload => Assert.DoesNotContain("media-archive", payload, StringComparison.Ordinal));
        }
        finally
        {
            await using var db = fixture.CreateContext();
            await db.FileAssetArchives.Where(x => x.TenantId == seeded.Tenant.Id).ExecuteDeleteAsync();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private async Task<string> PictureRowsAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        var assets = await db.FileAssets.AsNoTracking().Where(x => x.TenantId == tenantId).OrderBy(x => x.Id).ToListAsync();
        var media = await db.ProductMedia.AsNoTracking().Where(x => x.TenantId == tenantId).OrderBy(x => x.Id).ToListAsync();
        return JsonSerializer.Serialize(new { assets, media });
    }

    private ProductMediaArchiveService Service(AppDbContext db, string root, IProductMediaSource source, ProductMediaArchiveOptions options, TimeProvider? clock = null) =>
        new(db, new ProductMediaArchiveStore(root), source, clock ?? fixture.TimeProvider, options);

    private async Task<ProductMediaArchiveService.ArchiveRun> RunArchiveAsync(Guid tenantId, string root, IProductMediaSource source, ProductMediaArchiveOptions options, TimeProvider? clock = null)
    {
        await using var db = fixture.CreateContext();
        return await Service(db, root, source, options, clock).ArchiveAsync(tenantId, null, CancellationToken.None);
    }

    private async Task<ProductMediaArchiveService.VerifyRun> RunVerifyAsync(Guid tenantId, string root, IProductMediaSource source, ProductMediaArchiveOptions options)
    {
        await using var db = fixture.CreateContext();
        return await Service(db, root, source, options).VerifyAsync(tenantId, null, CancellationToken.None);
    }

    private static ImageFetch Ok(byte[] bytes) => new(ImageFetchStatus.Ok, 200, bytes, "image/jpeg", "\"etag\"", new DateTimeOffset(2026, 11, 26, 14, 50, 20, TimeSpan.Zero), null);

    private static string NewRoot() => Path.Combine(Path.GetTempPath(), "pma-" + Guid.NewGuid().ToString("N"));

    private FileAsset Asset(Guid tenantId, string url) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        Classification = "PRODUCT_MEDIA_URL",
        RelativePath = url,
        MimeType = "image/jpeg",
        SizeBytes = 0,
        Sha256 = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
        Status = "ACTIVE",
        CreatedAt = fixture.Now
    };

    private async Task<(Tenant Tenant, List<FileAsset> Assets)> SeedAsync(string code, int count)
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}"[..30], DisplayName = code, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };
        var assets = Enumerable.Range(1, count).Select(index => Asset(tenant.Id, $"https://cdn.example.com/{code}/{Guid.NewGuid():N}/{index}_org_zoom.jpg")).ToList();
        await using var db = fixture.CreateContext();
        db.Tenants.Add(tenant);
        db.FileAssets.AddRange(assets);
        await db.SaveChangesAsync();
        return (tenant, assets);
    }

    private async Task CleanupAsync(Guid tenantId, string root)
    {
        await using var db = fixture.CreateContext();
        await db.FileAssetArchives.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.FileAssets.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.AuditLogs.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationOutboxEvents.Where(x => x.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(x => x.Id == tenantId).ExecuteDeleteAsync();
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    private sealed class FakeSource(Func<Uri, ImageFetch> answer) : IProductMediaSource
    {
        public List<(Uri Uri, string? IfNoneMatch)> Calls { get; } = [];

        public Task<ImageFetch> FetchAsync(Uri uri, string? ifNoneMatch, DateTimeOffset? ifModifiedSince, CancellationToken cancellationToken)
        {
            Calls.Add((uri, ifNoneMatch));
            return Task.FromResult(answer(uri));
        }
    }

    private sealed class MutableClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start.ToUniversalTime();
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}
