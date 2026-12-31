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
    public async Task AFailure_IsRecordedWithReasonAndRetryTime_NotFoundThreeTimesIsSourceGone_AndAWeeklyRecheckBringsItBack()
    {
        var (tenant, assets) = await SeedAsync("pma-fail", 2);
        var root = NewRoot();
        var clock = new MutableClock(new DateTimeOffset(fixture.Now.UtcTicks - fixture.Now.UtcTicks % TimeSpan.TicksPerSecond, TimeSpan.Zero));
        var missing = assets[0].RelativePath;
        var back = false;
        var source = new FakeSource(url => url.AbsoluteUri == missing
            ? (back ? Ok(ProductMediaArchiveTests.Jpeg(10, 10)) : new ImageFetch(ImageFetchStatus.HttpError, 404, null, null, null, null, null))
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
                Assert.Equal((FileAssetArchiveStatus.SourceGone, 3, (DateTimeOffset?)(clock.GetUtcNow() + TimeSpan.FromDays(7))), (gone.Status, gone.AttemptCount, gone.NextAttemptAt));
                Assert.Equal(1, (await Service(db, root, source, Fast).SummaryAsync(tenant.Id, CancellationToken.None)).SourceGone);
            }
            // SOURCE_GONE is not final: a week later the address is asked again, and once it answers the picture is archived.
            back = true;
            clock.Advance(TimeSpan.FromDays(7));
            Assert.Equal(1, (await RunArchiveAsync(tenant.Id, root, source, Fast, clock)).Archived);
            await using (var db = fixture.CreateContext())
            {
                var recovered = await db.FileAssetArchives.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.AssetRef == assets[0].Id);
                Assert.Equal((FileAssetArchiveStatus.Archived, (string?)null), (recovered.Status, recovered.FailureReason));
                Assert.NotNull(recovered.ArchivePath);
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
        // The changed picture comes with its own ETag (a new origin object); other bytes under the same ETag are edge noise.
        var source = new FakeSource(_ => serve == original ? Ok(serve) : Ok(serve) with { ETag = "\"etag-2\"" });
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
                // A later version is checked like version 1: its damaged file is found (and not "repaired" over version 1).
                File.Delete(Path.Combine(root, records[1].ArchivePath!));
            }
            await RunVerifyAsync(tenant.Id, root, source, Fast with { VerifySourceBatch = 0 });
            await using (var db = fixture.CreateContext())
            {
                var damagedVersion = await db.FileAssetArchives.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.Version == 2);
                Assert.Equal((FileAssetArchiveStatus.Damaged, ProductMediaArchivePolicy.ArchiveMissing, (DateTimeOffset?)null), (damagedVersion.Status, damagedVersion.FailureReason, damagedVersion.NextAttemptAt));
                Assert.Equal(FileAssetArchiveStatus.Archived, (await db.FileAssetArchives.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.Version == 1)).Status);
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

    // Review A1/B1: a wave of 403s with no address of the host known to work (or one that is refused too) stops the run; the
    // pictures are recorded as SOURCE_FORBIDDEN with a retry (never "gone"), so they never stay at the head of the queue, and
    // once the source serves again every picture is archived. A 403 between good answers is about that picture.
    [PostgreSqlFact]
    public async Task AWaveOf403s_RecordsThePictures_StopsWhenTheHostRefuses_AndTheyAreArchivedOnceItServesAgain()
    {
        var (tenant, assets) = await SeedAsync("pma-403", 8);
        var root = NewRoot();
        var blocked = true;
        var clock = new MutableClock(new DateTimeOffset(fixture.Now.UtcTicks - fixture.Now.UtcTicks % TimeSpan.TicksPerSecond, TimeSpan.Zero));
        var source = new FakeSource(_ => blocked ? new ImageFetch(ImageFetchStatus.HttpError, 403, null, null, null, null, null) : Ok(ProductMediaArchiveTests.Jpeg(10, 10)));
        try
        {
            var wave = await RunArchiveAsync(tenant.Id, root, source, Fast, clock);
            Assert.Equal((5, 5, ProductMediaArchiveService.StopForbidden, true), (wave.Checked, wave.Failed, wave.StopReason, wave.HostBlocked));
            // The next run reads the three never-tried ones (the recorded five wait for their retry): no head-of-queue lock.
            var next = await RunArchiveAsync(tenant.Id, root, source, Fast, clock);
            Assert.Equal((3, 3), (next.Checked, next.Failed));
            await using (var db = fixture.CreateContext())
            {
                var records = await db.FileAssetArchives.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToListAsync();
                Assert.Equal(8, records.Count);
                Assert.All(records, record => Assert.Equal((FileAssetArchiveStatus.Failed, ProductMediaArchivePolicy.SourceForbidden), (record.Status, record.FailureReason)));
            }
            blocked = false;
            clock.Advance(TimeSpan.FromMinutes(15));
            var recovered = await RunArchiveAsync(tenant.Id, root, source, Fast, clock);
            Assert.Equal(8, recovered.Archived);


            // One picture refused among good ones: recorded as SOURCE_FORBIDDEN with a retry, not gone.
            var (other, pictures) = await SeedAsync("pma-403b", 3);
            var refusedOne = pictures[1].RelativePath;
            var mixed = new FakeSource(url => url.AbsoluteUri == refusedOne ? new ImageFetch(ImageFetchStatus.HttpError, 403, null, null, null, null, null) : Ok(ProductMediaArchiveTests.Jpeg(10, 10)));
            try
            {
                var run = await RunArchiveAsync(other.Id, root, mixed, Fast);
                Assert.Equal((2, 1), (run.Archived, run.Failed));
                await using var db = fixture.CreateContext();
                var record = await db.FileAssetArchives.AsNoTracking().SingleAsync(x => x.TenantId == other.Id && x.AssetRef == pictures[1].Id);
                Assert.Equal((FileAssetArchiveStatus.Failed, ProductMediaArchivePolicy.SourceForbidden), (record.Status, record.FailureReason));
                Assert.NotNull(record.NextAttemptAt);
            }
            finally { await CleanupAsync(other.Id, root); }
        }
        finally { await CleanupAsync(tenant.Id, root); }
    }

    // Review A2 and A4: a source that never finishes its body is cut off by the per-picture limit and recorded as NETWORK; an
    // exception nobody expected is recorded as UNEXPECTED_ANSWER; neither fails the run, and the next pictures are archived.
    [PostgreSqlFact]
    public async Task AStalledBody_AndAnUnexpectedException_AreRecordedPerPicture_AndTheRunGoesOn()
    {
        var (tenant, assets) = await SeedAsync("pma-stall", 3);
        var root = NewRoot();
        var stalled = assets[2].RelativePath;
        var odd = assets[1].RelativePath;
        var source = new FakeSource(url => url.AbsoluteUri == odd ? throw new UriFormatException("bad Location") : Ok(ProductMediaArchiveTests.Jpeg(10, 10)))
        {
            Stall = url => url.AbsoluteUri == stalled
        };
        try
        {
            var started = DateTimeOffset.UtcNow;
            ProductMediaArchiveService.ArchiveRun run;
            await using (var db = fixture.CreateContext())
                run = await new ProductMediaArchiveService(db, new ProductMediaArchiveStore(root), source, fixture.TimeProvider, Fast) { PictureTimeout = TimeSpan.FromMilliseconds(300) }
                    .ArchiveAsync(tenant.Id, null, CancellationToken.None);
            Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(30));
            Assert.Equal((3, 1, 2, false), (run.Checked, run.Archived, run.Failed, run.Stopped));
            await using (var db = fixture.CreateContext())
            {
                var records = await db.FileAssetArchives.AsNoTracking().Where(x => x.TenantId == tenant.Id).ToDictionaryAsync(x => x.AssetRef);
                Assert.Equal(ProductMediaArchivePolicy.Network, records[assets[2].Id].FailureReason);
                Assert.Equal(ProductMediaArchivePolicy.UnexpectedAnswer, records[assets[1].Id].FailureReason);
                Assert.NotNull(records[assets[1].Id].NextAttemptAt);
                Assert.Equal(FileAssetArchiveStatus.Archived, records[assets[0].Id].Status);
            }
            // The failed ones are no longer first in the queue: a picture added now is read first.
            var added = Asset(tenant.Id, "https://cdn.example.com/after-odd/1_org_zoom.jpg");
            await using (var db = fixture.CreateContext()) { db.FileAssets.Add(added); await db.SaveChangesAsync(); }
            var next = await RunArchiveAsync(tenant.Id, root, source, Fast);
            Assert.Equal((1, 1), (next.Checked, next.Archived));
        }
        finally { await CleanupAsync(tenant.Id, root); }
    }

    // An edge copy under the original's MD5 ETag is not archived (EDGE_VARIANT, retried); the original itself is.
    [PostgreSqlFact]
    public async Task AnEdgeCopy_IsNotArchived_TheOriginalIs()
    {
        var tenant = (await SeedAsync("pma-edge", 0)).Tenant;
        // The MD5 rule holds on the CDN where it was checked.
        var picture = Asset(tenant.Id, $"https://cdn.dsmcdn.com/ty1/prod/{Guid.NewGuid():N}/1_org_zoom.jpg");
        await using (var seed = fixture.CreateContext()) { seed.FileAssets.Add(picture); await seed.SaveChangesAsync(); }
        var root = NewRoot();
        var original = ProductMediaArchiveTests.Jpeg(1200, 1800, 1);
        var etag = $"W/\"{Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(original))}\"";
        var edge = true;
        var clock = new MutableClock(new DateTimeOffset(fixture.Now.UtcTicks - fixture.Now.UtcTicks % TimeSpan.TicksPerSecond, TimeSpan.Zero));
        var source = new FakeSource(_ => (edge ? Ok(ProductMediaArchiveTests.Jpeg(1200, 1800, 7)) : Ok(original)) with { ETag = etag });
        try
        {
            var first = await RunArchiveAsync(tenant.Id, root, source, Fast, clock);
            Assert.Equal((0, 1), (first.Archived, first.Failed));
            await using (var db = fixture.CreateContext())
                Assert.Equal(ProductMediaArchivePolicy.EdgeVariant, (await db.FileAssetArchives.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id)).FailureReason);
            edge = false;
            clock.Advance(TimeSpan.FromMinutes(15));
            Assert.Equal(1, (await RunArchiveAsync(tenant.Id, root, source, Fast, clock)).Archived);
            await using (var db = fixture.CreateContext())
            {
                var head = await db.FileAssetArchives.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
                Assert.Equal(original, await File.ReadAllBytesAsync(Path.Combine(root, head.ArchivePath!)));
            }
            // An edge copy on a later source check is no change and no new version.
            edge = true;
            var verify = await RunVerifyAsync(tenant.Id, root, source, Fast);
            Assert.Equal((1, 0, 1), (verify.SourcesChecked, verify.SourcesChanged, verify.EdgeDifferences));
            await using (var db = fixture.CreateContext())
                Assert.Equal(1, await db.FileAssetArchives.CountAsync(x => x.TenantId == tenant.Id));
        }
        finally { await CleanupAsync(tenant.Id, root); }
    }

    // Review A3: after a reset removed every picture row, the tenant still gets its verification (it has archive records),
    // which removes more than one batch of orphans in one run; the API's hourly sweep removes them as well, switched on or off.
    [PostgreSqlFact]
    public async Task OrphansOfATenantWithNoPicturesLeft_AreQueuedAndRemovedCompletely()
    {
        var (tenant, _) = await SeedAsync("pma-orph", 0);
        var root = NewRoot();
        try
        {
            var store = new ProductMediaArchiveStore(root);
            var bytes = ProductMediaArchiveTests.Jpeg(4, 4);
            var sha = ProductMediaArchiveStore.Sha256Of(bytes);
            await using (var db = fixture.CreateContext())
            {
                for (var index = 0; index < 1_200; index++)
                {
                    var assetRef = Guid.NewGuid();
                    string? path = null;
                    if (index < 3)
                    {
                        path = ProductMediaArchiveStore.RelativePath(tenant.Id, assetRef, sha, "image/jpeg");
                        await store.WriteAsync(tenant.Id, path, bytes, CancellationToken.None);
                    }
                    db.FileAssetArchives.Add(new FileAssetArchive
                    {
                        Id = Guid.CreateVersion7(),
                        TenantId = tenant.Id,
                        AssetRef = assetRef,
                        Version = 1,
                        Status = FileAssetArchiveStatus.Archived,
                        SourceUrl = "https://cdn.example.com/x.jpg",
                        ArchivePath = path,
                        SizeBytes = path is null ? null : bytes.Length,
                        Sha256 = path is null ? null : sha,
                        CreatedAt = fixture.Now,
                        UpdatedAt = fixture.Now
                    });
                }
                await db.SaveChangesAsync();
            }
            var on = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ProductMediaArchive:Enabled"] = "true" }).Build();
            await using (var db = fixture.CreateContext())
            {
                Assert.Equal(1, await new ScheduledJobProducer(db, fixture.TimeProvider, on).QueueProductMediaArchiveAsync(fixture.Now, CancellationToken.None, tenant.Id));
                await db.SaveChangesAsync();
                Assert.Equal(ProductMediaJobTypes.Verify, (await db.IntegrationJobs.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id)).JobType);
            }
            var verify = await RunVerifyAsync(tenant.Id, root, new FakeSource(_ => throw new InvalidOperationException("no reads")), Fast);
            Assert.Equal(1_200, verify.Orphans);
            await using (var db = fixture.CreateContext())
                Assert.Equal(0, await db.FileAssetArchives.CountAsync(x => x.TenantId == tenant.Id));
            Assert.Empty(Directory.Exists(Path.Combine(root, tenant.Id.ToString("N"), "media-archive")) ? Directory.GetFiles(Path.Combine(root, tenant.Id.ToString("N"), "media-archive")) : []);

            // The sweep's own path (no tenant filter, whatever the switch says).
            await using (var db = fixture.CreateContext())
            {
                db.FileAssetArchives.Add(new FileAssetArchive { Id = Guid.CreateVersion7(), TenantId = tenant.Id, AssetRef = Guid.NewGuid(), Version = 1, Status = FileAssetArchiveStatus.Failed, SourceUrl = "https://cdn.example.com/y.jpg", CreatedAt = fixture.Now, UpdatedAt = fixture.Now });
                await db.SaveChangesAsync();
            }
            await using (var db = fixture.CreateContext())
            {
                Assert.True((await ProductMediaArchiveService.RemoveOrphansAsync(db, store, null, 500, fixture.Now, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None)).Removed >= 1);
                Assert.Equal(0, await db.FileAssetArchives.CountAsync(x => x.TenantId == tenant.Id));
            }
        }
        finally { await CleanupAsync(tenant.Id, root); }
    }

    // Review O3: a version-1 record another run wrote first (unique key) is kept and nothing is counted twice.
    [PostgreSqlFact]
    public async Task ARecordAnotherRunWroteFirst_IsKept_AndNotCounted()
    {
        var (tenant, assets) = await SeedAsync("pma-race", 1);
        var root = NewRoot();
        var source = new FakeSource(_ => Ok(ProductMediaArchiveTests.Jpeg(10, 10)));
        // The other run saves its record just before this one saves (after this one last looked).
        var other = new FileAssetArchive { Id = Guid.CreateVersion7(), TenantId = tenant.Id, AssetRef = assets[0].Id, Version = 1, Status = FileAssetArchiveStatus.Failed, FailureReason = "OTHER_RUN", AttemptCount = 1, SourceUrl = assets[0].RelativePath, NextAttemptAt = fixture.Now.AddHours(1), CreatedAt = fixture.Now, UpdatedAt = fixture.Now };
        var interceptor = new BeforeSave(() =>
        {
            using var otherRun = fixture.CreateContext();
            otherRun.FileAssetArchives.Add(other);
            otherRun.SaveChanges();
        });
        try
        {
            ProductMediaArchiveService.ArchiveRun run;
            await using (var racing = fixture.CreateContextWith(interceptor))
                run = await Service(racing, root, source, Fast).ArchiveAsync(tenant.Id, null, CancellationToken.None);
            Assert.Equal((1, 0, false), (run.Checked, run.Archived, run.Stopped));
            await using var db = fixture.CreateContext();
            Assert.Equal("OTHER_RUN", (await db.FileAssetArchives.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id)).FailureReason);
        }
        finally { await CleanupAsync(tenant.Id, root); }
    }

    // The disk floor: nothing is read or written while the files disk is below it, and the job says so.
    [PostgreSqlFact]
    public async Task BelowTheDiskFloor_NothingIsReadOrWritten()
    {
        var (tenant, _) = await SeedAsync("pma-disk", 2);
        var root = NewRoot();
        var source = new FakeSource(_ => Ok(ProductMediaArchiveTests.Jpeg(10, 10)));
        try
        {
            var run = await RunArchiveAsync(tenant.Id, root, source, Fast with { MinFreeBytes = long.MaxValue });
            Assert.Equal((0, true, ProductMediaArchiveService.StopDiskLow), (run.Checked, run.Stopped, run.StopReason));
            Assert.Empty(source.Calls);
            await using var db = fixture.CreateContext();
            var runner = new ProductMediaArchiveJobRunner(db, new ProductMediaArchiveService(db, new ProductMediaArchiveStore(root), source, fixture.TimeProvider, Fast with { MinFreeBytes = long.MaxValue }), Fast with { MinFreeBytes = long.MaxValue });
            var result = await runner.RunAsync(tenant.Id, Guid.NewGuid(), ProductMediaJobTypes.Archive, CancellationToken.None);
            Assert.Equal((true, ProductMediaArchiveJobRunner.DiskLowCode), (result.Succeeded, result.ErrorCode));
        }
        finally { await CleanupAsync(tenant.Id, root); }
    }

    // Review O4: one archive job of a tenant at a time, held by an advisory lock; a second one waits without an attempt.
    [PostgreSqlFact]
    public async Task ASecondArchiveJobOfTheTenant_IsDeferredWhileTheFirstHoldsTheLock()
    {
        var (tenant, _) = await SeedAsync("pma-lock", 1);
        var root = NewRoot();
        try
        {
            await using var holder = new Npgsql.NpgsqlConnection(fixture.CreateContext().Database.GetConnectionString());
            await holder.OpenAsync();
            await using (var command = new Npgsql.NpgsqlCommand("SELECT pg_advisory_lock(@class, @key)", holder))
            {
                command.Parameters.AddWithValue("class", 0x4D415243);
                command.Parameters.AddWithValue("key", ProductMediaArchiveJobRunner.LockKey(tenant.Id));
                await command.ExecuteScalarAsync();
            }
            await using var db = fixture.CreateContext();
            var source = new FakeSource(_ => Ok(ProductMediaArchiveTests.Jpeg(10, 10)));
            var runner = new ProductMediaArchiveJobRunner(db, new ProductMediaArchiveService(db, new ProductMediaArchiveStore(root), source, fixture.TimeProvider, Fast), Fast);
            var result = await runner.RunAsync(tenant.Id, Guid.NewGuid(), ProductMediaJobTypes.Archive, CancellationToken.None);
            Assert.Equal((JobCompletionKind.Retry, ProductMediaArchiveJobRunner.BusyCode, true), (result.Kind, result.ErrorCode, result.RefundAttempt));
            Assert.Empty(source.Calls);
        }
        finally { await CleanupAsync(tenant.Id, root); }
    }

    // Review O5: the archive gives its catalogue-lane slot back when a product read or link check waits.
    [PostgreSqlFact]
    public async Task TheArchive_YieldsWhenACatalogueJobWaits()
    {
        var (tenant, _) = await SeedAsync("pma-yield", 25);
        var root = NewRoot();
        try
        {
            await using (var db = fixture.CreateContext())
            {
                Infrastructure.Jobs.JobEnqueuer.Add(db, new IntegrationJobRequest(tenant.Id, null, MarketplaceJobTypes.ProductSync, "{}", $"pma-yield-{Guid.NewGuid():N}", "pma-yield", fixture.Now.AddMinutes(-1)));
                await db.SaveChangesAsync();
            }
            var run = await RunArchiveAsync(tenant.Id, root, new FakeSource(_ => Ok(ProductMediaArchiveTests.Jpeg(10, 10))), Fast);
            Assert.Equal((20, ProductMediaArchiveService.StopYield), (run.Checked, run.StopReason));
        }
        finally { await CleanupAsync(tenant.Id, root); }
    }

    // A damaged copy comes back from the backup store first, without asking the source.
    [PostgreSqlFact]
    public async Task ADamagedCopy_IsRestoredFromTheBackupStore_WithoutARequest()
    {
        var (tenant, assets) = await SeedAsync("pma-bkp", 1);
        var root = NewRoot();
        var backup = NewRoot();
        var bytes = ProductMediaArchiveTests.Jpeg(10, 10);
        var source = new FakeSource(_ => Ok(bytes));
        try
        {
            await RunArchiveAsync(tenant.Id, root, source, Fast);
            FileAssetArchive head;
            await using (var db = fixture.CreateContext())
                head = await db.FileAssetArchives.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(backup, "media-archive", head.ArchivePath!))!);
            File.Copy(Path.Combine(root, head.ArchivePath!), Path.Combine(backup, "media-archive", head.ArchivePath!));
            File.Delete(Path.Combine(root, head.ArchivePath!));
            await RunVerifyAsync(tenant.Id, root, source, Fast with { VerifySourceBatch = 0 });
            var calls = source.Calls.Count;
            ProductMediaArchiveService.ArchiveRun run;
            await using (var db = fixture.CreateContext())
                run = await new ProductMediaArchiveService(db, new ProductMediaArchiveStore(root, backup), source, fixture.TimeProvider, Fast).ArchiveAsync(tenant.Id, null, CancellationToken.None);
            Assert.Equal((1, 1), (run.Repaired, run.RepairedFromBackup));
            Assert.Equal(calls, source.Calls.Count);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(Path.Combine(root, head.ArchivePath!)));
        }
        finally
        {
            await CleanupAsync(tenant.Id, root);
            if (Directory.Exists(backup)) Directory.Delete(backup, recursive: true);
        }
    }

    // With the switch off, the scheduler's whole pass queues no archive job for anyone.
    [PostgreSqlFact]
    public async Task TheWholeSchedulerPass_QueuesNoArchiveJob_WhileSwitchedOff()
    {
        var (tenant, _) = await SeedAsync("pma-off", 2);
        try
        {
            await using (var db = fixture.CreateContext())
                await new ScheduledJobProducer(db, fixture.TimeProvider, new ConfigurationBuilder().Build()).EnqueueDueAsync(CancellationToken.None);
            await using (var db = fixture.CreateContext())
                Assert.False(await db.IntegrationJobs.AnyAsync(x => x.TenantId == tenant.Id && (x.JobType == ProductMediaJobTypes.Archive || x.JobType == ProductMediaJobTypes.Verify)));
        }
        finally { await CleanupAsync(tenant.Id, NewRoot()); }
    }

    // Review B1: five pictures Trendyol deleted (403 forever) sit at the head of the queue; an address the archive already
    // holds answers, so they are recorded and the run goes on to the pictures behind them.
    [PostgreSqlFact]
    public async Task FivePermanently403PicturesAtTheHead_AreRecorded_AndThePicturesBehindThemAreArchived()
    {
        var (tenant, assets) = await SeedAsync("pma-head", 1);
        var root = NewRoot();
        var deleted = new HashSet<string>(StringComparer.Ordinal);
        var source = new FakeSource(url => deleted.Contains(url.AbsoluteUri) ? new ImageFetch(ImageFetchStatus.HttpError, 403, null, null, null, null, null) : Ok(ProductMediaArchiveTests.Jpeg(10, 10)));
        try
        {
            Assert.Equal(1, (await RunArchiveAsync(tenant.Id, root, source, Fast)).Archived);
            await using (var db = fixture.CreateContext())
            {
                // Three good pictures, then five deleted ones newer than them (read first).
                for (var index = 0; index < 8; index++)
                {
                    var picture = Asset(tenant.Id, $"https://cdn.example.com/pma-head/{Guid.NewGuid():N}/{index}.jpg");
                    picture.CreatedAt = fixture.Now.AddMinutes(index + 1);
                    if (index >= 3) deleted.Add(picture.RelativePath);
                    db.FileAssets.Add(picture);
                }
                await db.SaveChangesAsync();
            }
            var run = await RunArchiveAsync(tenant.Id, root, source, Fast);
            Assert.Equal((8, 3, 5, false, false), (run.Checked, run.Archived, run.Failed, run.HostBlocked, run.Stopped));
            // The probe asked the archived address conditionally.
            Assert.Contains(source.Calls, call => call.Uri.AbsoluteUri == assets[0].RelativePath && call.IfNoneMatch == "\"etag\"");
        }
        finally { await CleanupAsync(tenant.Id, root); }
    }

    // Review B4: on cdn.dsmcdn.com only edge copies for six tries: the largest one is kept as NOT_VERIFIED_ORIGINAL
    // (counted); the verification keeps asking and puts the verified original in its place when it comes. Edge copies do
    // not stop a run. Another host's ETag is not taken for an MD5.
    [PostgreSqlFact]
    public async Task EdgeCopiesOnly_AreKeptAsNotVerified_AfterSixTries_AndReplacedByTheOriginalWhenItComes()
    {
        var tenant = (await SeedAsync("pma-unver", 0)).Tenant;
        var root = NewRoot();
        var original = ProductMediaArchiveTests.Jpeg(1200, 1800, 1);
        var etag = $"W/\"{Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(original))}\"";
        var asset = Asset(tenant.Id, $"https://cdn.dsmcdn.com/ty1/prod/{Guid.NewGuid():N}/1_org_zoom.jpg");
        var others = Enumerable.Range(0, 4).Select(index => Asset(tenant.Id, $"https://cdn.dsmcdn.com/ty1/prod/{Guid.NewGuid():N}/{index}_org_zoom.jpg")).ToList();
        await using (var db = fixture.CreateContext()) { db.FileAssets.Add(asset); db.FileAssets.AddRange(others); await db.SaveChangesAsync(); }
        var edgeOnly = true;
        var clock = new MutableClock(new DateTimeOffset(fixture.Now.UtcTicks - fixture.Now.UtcTicks % TimeSpan.TicksPerSecond, TimeSpan.Zero));
        // Every address answers an edge copy at first.
        var source = new FakeSource(_ => edgeOnly
            ? Ok(ProductMediaArchiveTests.Jpeg(1200, 1800, 9)) with { ETag = etag }
            : Ok(original) with { ETag = etag });
        try
        {
            var first = await RunArchiveAsync(tenant.Id, root, source, Fast, clock);
            Assert.Equal((5, 0, 5, false), (first.Checked, first.Archived, first.Failed, first.Stopped));
            for (var attempt = 2; attempt <= 6; attempt++)
            {
                clock.Advance(TimeSpan.FromHours(25));
                await RunArchiveAsync(tenant.Id, root, source, Fast, clock);
            }
            await using (var db = fixture.CreateContext())
            {
                var head = await db.FileAssetArchives.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.AssetRef == asset.Id);
                Assert.Equal((FileAssetArchiveStatus.Archived, (bool?)false, 1200), (head.Status, head.OriginalVerified, head.Width ?? 0));
                Assert.True((await Service(db, root, source, Fast, clock).SummaryAsync(tenant.Id, CancellationToken.None)).NotVerifiedOriginal >= 1);
            }
            edgeOnly = false;
            var verify = await RunVerifyAsync(tenant.Id, root, source, Fast);
            Assert.True(verify.Upgraded >= 1);
            await using (var db = fixture.CreateContext())
            {
                var head = await db.FileAssetArchives.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.AssetRef == asset.Id);
                Assert.Equal((bool?)true, head.OriginalVerified);
                Assert.Equal(original, await File.ReadAllBytesAsync(Path.Combine(root, head.ArchivePath!)));
                Assert.Single(Directory.GetFiles(Path.Combine(root, tenant.Id.ToString("N"), "media-archive"), $"{asset.Id:N}-*"));
            }

            // On another host an MD5-looking ETag means nothing: the answer is archived as it is (OriginalVerified unknown).
            var elsewhere = Asset(tenant.Id, $"https://cdn.example.com/other/{Guid.NewGuid():N}.jpg");
            await using (var db = fixture.CreateContext()) { db.FileAssets.Add(elsewhere); await db.SaveChangesAsync(); }
            edgeOnly = true;
            Assert.Equal(1, (await RunArchiveAsync(tenant.Id, root, source, Fast, clock)).Archived);
            await using (var db = fixture.CreateContext())
                Assert.Null((await db.FileAssetArchives.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.AssetRef == elsewhere.Id)).OriginalVerified);
        }
        finally { await CleanupAsync(tenant.Id, root); }
    }

    // The advisory lock's connection dropped: the run stops instead of working on beside another one.
    [PostgreSqlFact]
    public async Task ARunWhoseLockIsLost_Stops()
    {
        var (tenant, _) = await SeedAsync("pma-lost", 25);
        var root = NewRoot();
        try
        {
            ProductMediaArchiveService.ArchiveRun run;
            await using (var db = fixture.CreateContext())
                run = await new ProductMediaArchiveService(db, new ProductMediaArchiveStore(root), new FakeSource(_ => Ok(ProductMediaArchiveTests.Jpeg(10, 10))), fixture.TimeProvider, Fast)
                { LockAlive = _ => Task.FromResult(false) }.ArchiveAsync(tenant.Id, null, CancellationToken.None);
            Assert.Equal((20, ProductMediaArchiveService.StopLockLost), (run.Checked, run.StopReason));
        }
        finally { await CleanupAsync(tenant.Id, root); }
    }

    // A catalogue job that has waited for hours is held by something else: it does not cut every archive run short.
    [PostgreSqlFact]
    public async Task ACatalogueJobWaitingForHours_DoesNotThrottleTheArchive()
    {
        var (tenant, _) = await SeedAsync("pma-stale", 25);
        var root = NewRoot();
        try
        {
            await using (var db = fixture.CreateContext())
            {
                Infrastructure.Jobs.JobEnqueuer.Add(db, new IntegrationJobRequest(tenant.Id, null, MarketplaceJobTypes.ProductSync, "{}", $"pma-stale-{Guid.NewGuid():N}", "pma-stale", fixture.Now.AddHours(-3)));
                await db.SaveChangesAsync();
            }
            var run = await RunArchiveAsync(tenant.Id, root, new FakeSource(_ => Ok(ProductMediaArchiveTests.Jpeg(10, 10))), Fast);
            Assert.Equal((25, false), (run.Archived, run.Stopped));
        }
        finally { await CleanupAsync(tenant.Id, root); }
    }

    // Review N1: 150 copies kept without a verified original take at most half of a verification's source checks, the
    // least recently asked first; the verified originals' checks go on beside them.
    [PostgreSqlFact]
    public async Task UnverifiedCopies_TakeAtMostHalfTheSourceChecks_AndBothGroupsAdvance()
    {
        var tenant = (await SeedAsync("pma-half", 0)).Tenant;
        var root = NewRoot();
        try
        {
            var unverified = new List<Guid>();
            var verified = new List<Guid>();
            await using (var db = fixture.CreateContext())
            {
                for (var index = 0; index < 210; index++)
                {
                    var asset = Asset(tenant.Id, $"https://cdn.dsmcdn.com/ty1/half/{Guid.NewGuid():N}.jpg");
                    db.FileAssets.Add(asset);
                    var isUnverified = index < 150;
                    (isUnverified ? unverified : verified).Add(asset.Id);
                    db.FileAssetArchives.Add(new FileAssetArchive
                    {
                        Id = Guid.CreateVersion7(),
                        TenantId = tenant.Id,
                        AssetRef = asset.Id,
                        Version = 1,
                        Status = FileAssetArchiveStatus.Archived,
                        SourceUrl = asset.RelativePath,
                        SourceETag = "\"e\"",
                        OriginalVerified = isUnverified ? false : true,
                        CreatedAt = fixture.Now,
                        UpdatedAt = fixture.Now
                    });
                }
                await db.SaveChangesAsync();
            }
            var source = new FakeSource(_ => new ImageFetch(ImageFetchStatus.NotModified, 304, null, null, "\"e\"", null, null));
            var options = Fast with { VerifyFileBatch = 0, VerifySourceBatch = 100 };
            Assert.Equal(100, (await RunVerifyAsync(tenant.Id, root, source, options)).SourcesChecked);
            await RunVerifyAsync(tenant.Id, root, source, options);
            await using (var db = fixture.CreateContext())
            {
                var checkedRecords = await db.FileAssetArchives.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.LastSourceCheckAt != null).Select(x => x.AssetRef).ToListAsync();
                Assert.Equal(100, checkedRecords.Count(unverified.Contains));
                Assert.Equal(60, checkedRecords.Count(verified.Contains));
            }
        }
        finally { await CleanupAsync(tenant.Id, root); }
    }

    // Review small holes (a) and (b): after six tries the edge copy in hand is kept even if a larger one was seen once; a
    // damaged copy kept without a verified original is replaced by the original when it comes under the same ETag.
    [PostgreSqlFact]
    public async Task TheEdgeCopyInHandIsKept_AndADamagedUnverifiedCopyIsReplacedByTheOriginal()
    {
        var tenant = (await SeedAsync("pma-hand", 0)).Tenant;
        var root = NewRoot();
        var original = ProductMediaArchiveTests.Jpeg(1200, 1800, 1);
        var etag = $"W/\"{Convert.ToHexStringLower(System.Security.Cryptography.MD5.HashData(original))}\"";
        var asset = Asset(tenant.Id, $"https://cdn.dsmcdn.com/ty1/hand/{Guid.NewGuid():N}.jpg");
        await using (var db = fixture.CreateContext()) { db.FileAssets.Add(asset); await db.SaveChangesAsync(); }
        var reads = 0;
        var serveOriginal = false;
        // A large edge copy first, then only smaller ones.
        var source = new FakeSource(_ => serveOriginal ? Ok(original) with { ETag = etag }
            : Ok(reads++ == 0 ? ProductMediaArchiveTests.Jpeg(1500, 2250, 3) : ProductMediaArchiveTests.Jpeg(600, 900, 4)) with { ETag = etag });
        var clock = new MutableClock(new DateTimeOffset(fixture.Now.UtcTicks - fixture.Now.UtcTicks % TimeSpan.TicksPerSecond, TimeSpan.Zero));
        try
        {
            for (var attempt = 1; attempt <= 6; attempt++)
            {
                await RunArchiveAsync(tenant.Id, root, source, Fast, clock);
                clock.Advance(TimeSpan.FromHours(25));
            }
            FileAssetArchive head;
            await using (var db = fixture.CreateContext())
                head = await db.FileAssetArchives.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
            Assert.Equal((FileAssetArchiveStatus.Archived, (bool?)false, 600), (head.Status, head.OriginalVerified, head.Width ?? 0));

            // The kept copy is damaged; the original arrives under the same ETag: it takes the copy's place.
            File.Delete(Path.Combine(root, head.ArchivePath!));
            await RunVerifyAsync(tenant.Id, root, source, Fast with { VerifySourceBatch = 0 });
            serveOriginal = true;
            var run = await RunArchiveAsync(tenant.Id, root, source, Fast);
            Assert.Equal(1, run.Repaired);
            await using (var db = fixture.CreateContext())
            {
                var replaced = await db.FileAssetArchives.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
                Assert.Equal((FileAssetArchiveStatus.Archived, (bool?)true), (replaced.Status, replaced.OriginalVerified));
                Assert.Equal(original, await File.ReadAllBytesAsync(Path.Combine(root, replaced.ArchivePath!)));
            }
        }
        finally { await CleanupAsync(tenant.Id, root); }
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

    // The record of a removed picture whose file the disk would not delete: the verify run tries the delete again but never checks
    // it as a copy, so the time of its first refusal (the stuck-file problem counts from it) stays.
    [PostgreSqlFact]
    public async Task AVerifyRun_LeavesARefusedOrphanRecordAsItIs()
    {
        var (tenant, _) = await SeedAsync("pma-refused", 0);
        var root = NewRoot();
        var path = $"{tenant.Id:N}/{ProductMediaArchiveStore.Folder}/stuck.jpg";
        // A folder under the file's name cannot be deleted as a file on any system.
        Directory.CreateDirectory(Path.Combine(root, path));
        var refusedAt = fixture.Now.AddDays(-2);
        refusedAt = new DateTimeOffset(refusedAt.Ticks - refusedAt.Ticks % TimeSpan.TicksPerSecond, refusedAt.Offset);
        try
        {
            await using (var db = fixture.CreateContext())
            {
                db.FileAssetArchives.Add(new FileAssetArchive
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenant.Id,
                    AssetRef = Guid.NewGuid(),
                    Version = 1,
                    Status = FileAssetArchiveStatus.Archived,
                    SourceUrl = "https://cdn.example.com/x.jpg",
                    ArchivePath = path,
                    SizeBytes = 1,
                    Sha256 = new string('0', 64),
                    FailureReason = ProductMediaArchiveService.DeleteRefused,
                    LastAttemptAt = refusedAt,
                    CreatedAt = refusedAt,
                    UpdatedAt = refusedAt
                });
                await db.SaveChangesAsync();
            }

            await RunVerifyAsync(tenant.Id, root, new FakeSource(_ => throw new InvalidOperationException("no reads")), Fast);

            await using var check = fixture.CreateContext();
            var record = await check.FileAssetArchives.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id);
            Assert.Equal((ProductMediaArchiveService.DeleteRefused, FileAssetArchiveStatus.Archived, refusedAt), (record.FailureReason, record.Status, record.UpdatedAt));
        }
        finally
        {
            await using var db = fixture.CreateContext();
            await db.FileAssetArchives.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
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
        // The archive makes way for a catalogue job of any tenant: one another test class of the same database left waiting would stop
        // the runs here.
        await db.IntegrationJobs.Where(x => (x.Status == JobStatus.Pending || x.Status == JobStatus.RetryScheduled)
                && x.JobType != ProductMediaJobTypes.Archive && x.JobType != ProductMediaJobTypes.Verify)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Status, JobStatus.Succeeded));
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
        // Addresses whose body never finishes (the read waits until it is cancelled).
        public Func<Uri, bool>? Stall { get; init; }

        public async Task<ImageFetch> FetchAsync(Uri uri, string? ifNoneMatch, DateTimeOffset? ifModifiedSince, CancellationToken cancellationToken)
        {
            Calls.Add((uri, ifNoneMatch));
            if (Stall?.Invoke(uri) == true) await Task.Delay(Timeout.Infinite, cancellationToken);
            return answer(uri);
        }
    }

    // Runs once, right before the first save that adds an archive record.
    private sealed class BeforeSave(Action action) : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        private bool _done;

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!_done && eventData.Context!.ChangeTracker.Entries<FileAssetArchive>().Any(entry => entry.State == EntityState.Added))
            {
                _done = true;
                action();
            }
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class MutableClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start.ToUniversalTime();
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}
