using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Files;
using MarketplaceHub.Infrastructure.Persistence;
using MarketplaceHub.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The picture archive's brakes as its job runs them: a 429 ends the run at once, three transient failures in a row end it,
// and the pictures it did not reach stay due, so the next run goes on with them.
[Collection("postgres-integration")]
public sealed class ProductMediaArchiveBrakePostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    private const int Pictures = 6;
    private static readonly ProductMediaArchiveOptions Fast = new(true, 300, TimeSpan.Zero, 400, 100, TimeSpan.FromMinutes(5));

    [PostgreSqlFact]
    public Task A429EndsTheArchiveJobAtOnce_AndTheNextRunGoesOnWithTheRest() => InWorldAsync(async world =>
    {
        // The second read is refused.
        world.Source.Answer = call => call == 2 ? Http(429) : Picture(call);
        await world.RunJobAsync(ProductMediaJobTypes.Archive);

        Assert.Equal(2, world.Source.Calls.Count);
        var records = await world.RecordsAsync();
        Assert.Equal(2, records.Count);
        var refused = Assert.Single(records, x => x.Status == FileAssetArchiveStatus.Failed);
        Assert.Equal((ProductMediaArchivePolicy.RateLimited, 1, (DateTimeOffset?)world.Clock.GetUtcNow().AddMinutes(15)), (refused.FailureReason, refused.AttemptCount, refused.NextAttemptAt));

        // The refused picture waits for its own time; the four that were never asked are read by the next run.
        world.Source.Answer = Picture;
        await world.ArchiveAsync();
        Assert.Equal(2 + 4, world.Source.Calls.Count);
        Assert.Equal(Pictures - 1, (await world.RecordsAsync()).Count(x => x.Status == FileAssetArchiveStatus.Archived));

        world.Clock.Advance(TimeSpan.FromMinutes(16));
        await world.ArchiveAsync();
        Assert.Equal(world.Source.Calls[1], world.Source.Calls[^1]);
        Assert.All(await world.RecordsAsync(), x => Assert.Equal(FileAssetArchiveStatus.Archived, x.Status));
    });

    [PostgreSqlFact]
    public Task ThreeTransientFailuresInARowEndTheArchiveJob() => InWorldAsync(async world =>
    {
        // A server fault and a broken connection count alike.
        world.Source.Answer = call => call == 2 ? throw new HttpRequestException("connection reset") : Http(503);
        await world.RunJobAsync(ProductMediaJobTypes.Archive);

        Assert.Equal(3, world.Source.Calls.Count);
        Assert.Equal([ProductMediaArchivePolicy.Network, ProductMediaArchivePolicy.SourceError, ProductMediaArchivePolicy.SourceError],
            (await world.RecordsAsync()).Select(x => x.FailureReason!).Order(StringComparer.Ordinal));
    });

    [PostgreSqlFact]
    public Task APictureReadInBetweenStartsTheCountAgain() => InWorldAsync(async world =>
    {
        world.Source.Answer = call => call is 3 or 6 ? Picture(call) : Http(503);
        await world.RunJobAsync(ProductMediaJobTypes.Archive);

        Assert.Equal(Pictures, world.Source.Calls.Count);
        Assert.Equal(2, (await world.RecordsAsync()).Count(x => x.Status == FileAssetArchiveStatus.Archived));
    });

    // The verification asks the sources of archived pictures; its brakes are its own.
    [PostgreSqlTheory]
    [InlineData(429, 1)]
    [InlineData(503, 3)]
    public Task TheVerificationJobStopsAskingToo(int httpStatus, int asked) => InWorldAsync(async world =>
    {
        world.Source.Answer = Picture;
        await world.ArchiveAsync();
        Assert.Equal(Pictures, world.Source.Calls.Count);

        world.Source.Answer = _ => Http(httpStatus);
        await world.RunJobAsync(ProductMediaJobTypes.Verify);

        Assert.Equal(Pictures + asked, world.Source.Calls.Count);
        // A source that does not answer says nothing about the copies.
        Assert.All(await world.RecordsAsync(), x => Assert.Equal((FileAssetArchiveStatus.Archived, (DateTimeOffset?)null), (x.Status, x.SourceGoneAt)));
    });

    private static ImageFetch Http(int status) => new(ImageFetchStatus.HttpError, status, null, null, null, null, null);

    private static ImageFetch Picture(int call) => new(ImageFetchStatus.Ok, 200, ProductMediaArchiveTests.Jpeg(10, 10, (byte)call), "image/jpeg", "\"etag\"", null, null);

    private async Task InWorldAsync(Func<World, Task> story)
    {
        var now = new DateTimeOffset(fixture.Now.UtcTicks - fixture.Now.UtcTicks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"pma-brake-{Guid.NewGuid():N}"[..30], DisplayName = "brake", Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = now, UpdatedAt = now, Version = 1 };
        var root = Path.Combine(Path.GetTempPath(), "pma-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using (var db = fixture.CreateContext())
            {
                db.Tenants.Add(tenant);
                db.FileAssets.AddRange(Enumerable.Range(1, Pictures).Select(index => new FileAsset
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = tenant.Id,
                    Classification = "PRODUCT_MEDIA_URL",
                    RelativePath = $"https://cdn.example.com/brake/{Guid.NewGuid():N}/{index}.jpg",
                    MimeType = "image/jpeg",
                    SizeBytes = 0,
                    Sha256 = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
                    Status = "ACTIVE",
                    CreatedAt = now
                }));
                await db.SaveChangesAsync();
            }
            await story(new World(fixture, tenant.Id, root, new Clock(now)));
        }
        finally
        {
            await using var db = fixture.CreateContext();
            await db.FileAssetArchives.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await db.FileAssets.Where(x => x.TenantId == tenant.Id).ExecuteDeleteAsync();
            await db.Tenants.Where(x => x.Id == tenant.Id).ExecuteDeleteAsync();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private sealed class World(PostgreSqlTenantIsolationFixture fixture, Guid tenantId, string root, Clock clock)
    {
        public Clock Clock => clock;
        public ScriptedSource Source { get; } = new();

        // The run a test is about, as the worker runs its job. Once per test: the runner's tenant lock is a session lock, and a
        // pooled connection gives it up only when it is used again.
        public async Task RunJobAsync(string jobType)
        {
            await using var db = fixture.CreateContext();
            var result = await new ProductMediaArchiveJobRunner(db, Service(db), Fast).RunAsync(tenantId, Guid.NewGuid(), jobType, CancellationToken.None);
            // A run cut short is a finished job: the pictures' own records carry the retry.
            Assert.Equal(JobCompletionKind.Succeeded, result.Kind);
        }

        // The archive runs before or after it, without the job.
        public async Task ArchiveAsync()
        {
            await using var db = fixture.CreateContext();
            await Service(db).ArchiveAsync(tenantId, null, CancellationToken.None);
        }

        private ProductMediaArchiveService Service(AppDbContext db) => new(db, new ProductMediaArchiveStore(root), Source, clock, Fast);

        public async Task<List<FileAssetArchive>> RecordsAsync()
        {
            await using var db = fixture.CreateContext();
            return await db.FileAssetArchives.AsNoTracking().Where(x => x.TenantId == tenantId).ToListAsync();
        }
    }

    // Answers by the number of the read (1, 2, ...) within the current script.
    private sealed class ScriptedSource : IProductMediaSource
    {
        private Func<int, ImageFetch> answer = Picture;
        private int read;

        public Func<int, ImageFetch> Answer { set { answer = value; read = 0; } }
        public List<Uri> Calls { get; } = [];

        public Task<ImageFetch> FetchAsync(Uri uri, string? ifNoneMatch, DateTimeOffset? ifModifiedSince, CancellationToken cancellationToken)
        {
            Calls.Add(uri);
            return Task.FromResult(answer(++read));
        }
    }

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan by) => now += by;
    }
}
