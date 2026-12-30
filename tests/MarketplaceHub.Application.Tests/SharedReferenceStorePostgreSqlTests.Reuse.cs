using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Tenant plan 5.2 (SharedReferenceReuse): a category's fields and values that one workspace read from Hepsiburada serve the others' work for a
// day, so ten workspaces selling in one category ask the one address for them once.
public sealed partial class SharedReferenceStorePostgreSqlTests
{
    private sealed class CategoryPort(string value) : IReferenceDataPort
    {
        public List<string> Reads { get; } = [];

        public Task<AdapterResult<AdapterPageResult<RemoteReferenceItem>>> ReadAsync(AdapterContext context, ReferenceResource resource, AdapterPageRequest page, CancellationToken cancellationToken)
        {
            Reads.Add($"{resource.ResourceType}:{resource.ParentExternalId}");
            RemoteReferenceItem[] items = resource.ResourceType switch
            {
                "CATEGORIES" => [Category("11", "Elbise")],
                "CATEGORY_ATTRIBUTES" => [new("CATEGORY_ATTRIBUTES", "beden", "11", "Beden", "Beden", 0, false, true, "{}", true, false, false)],
                _ => [new("ATTRIBUTE_VALUES", value, "11/beden", value, value, 0, false, true, "{}")]
            };
            return Task.FromResult(AdapterResult<AdapterPageResult<RemoteReferenceItem>>.Success(new(items, null, false, items.Length)));
        }
    }

    private static IConfiguration Sharing(string mode) => new ConfigurationBuilder().AddConfiguration(StoreOnly)
        .AddInMemoryCollection(new Dictionary<string, string?> { [HepsiburadaOptions.CatalogSharingKey] = mode }).Build();

    // What the workspace's work asked the marketplace for.
    private async Task<List<string>> CategoryWorkAsync(AppDbContext db, PlatformConnection connection, string mode, string value = "S", string? payload = null)
    {
        var port = new CategoryPort(value);
        var processor = new MarketplaceJobProcessor(db, null!, port, null!, null!, null!, null!, null!, null!, null!, null!, Sharing(mode), fixture.TimeProvider);
        foreach (var each in payload is null ? ["""{"resourceType":"CATEGORIES"}""", ConnectionReferencePlan.CategoryAttributesPayload(connection.Id, "11", fixture.Now.AddDays(-1))] : new[] { payload })
        {
            var result = await processor.ProcessAsync(connection.TenantId, connection.Id, MarketplaceJobTypes.ReferenceSync, each, "shared-reference-reuse", CancellationToken.None);
            Assert.True(result.Succeeded, $"{result.ErrorCode}: {result.ErrorSummary}");
            db.ChangeTracker.Clear();
        }
        return port.Reads;
    }

    private AppDbContext WithQuotas() => TestDb.New(
        new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")!).Options, fixture.TimeProvider,
        new TenantQueryScope(TestDb.TenantFilterOn, checks: TestDb.Checks, quotas: new TenantQuotas(true, TimeProvider.System)));

    private static readonly string[] Everything = ["CATEGORIES:", "CATEGORY_ATTRIBUTES:11", "ATTRIBUTE_VALUES:11/beden"];

    [PostgreSqlFact]
    public async Task ACategorysFieldsAndValuesReadForOneWorkspaceServeAnothersWorkForADay()
    {
        var environment = NewEnvironment();
        await using var db = WithQuotas();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (owner, own) = await AddAsync(db, NewConnection("reuse-own", PlatformCodes.Hepsiburada, environment));
        var (_, other) = await AddAsync(db, NewConnection("reuse-other", PlatformCodes.Hepsiburada, environment));
        var (_, third) = await AddAsync(db, NewConnection("reuse-third", PlatformCodes.Hepsiburada, environment));
        await HostMarker.SetAsync(db, owner.Id);
        db.ChangeTracker.Clear();

        Assert.Equal(Everything, await CategoryWorkAsync(db, own, "on"));
        var read = await CurrentAsync(db, own, "ATTRIBUTE_VALUES", "11/beden");

        // The other's work asks for its category tree alone; what it took keeps the time it was read at.
        Assert.Equal(Everything[..1], await CategoryWorkAsync(db, other, "on", "XL"));
        var taken = await CurrentAsync(db, other, "ATTRIBUTE_VALUES", "11/beden");
        Assert.Equal((read.ContentHash, 1), (taken.ContentHash, taken.ItemCount));
        Assert.Equal(read.FetchedAt, taken.FetchedAt);
        Assert.Equal(["S"], (await db.ReferenceEntriesOf(other.TenantId).Where(x => x.SnapshotId == taken.Id).ToListAsync()).Select(x => x.ExternalId));

        // Asked for by name on the screen: the marketplace is read.
        Assert.Equal(["ATTRIBUTE_VALUES:11/beden"], await CategoryWorkAsync(db, other, "on", "S", """{"resourceType":"ATTRIBUTE_VALUES","parentExternalId":"11/beden"}"""));

        // A list older than a day serves nobody; read again for one, it serves the next.
        await db.Database.ExecuteSqlAsync($"""UPDATE integration.shared_reference_lists SET "FetchedAt" = "FetchedAt" - interval '25 hours' WHERE "Environment" = {environment}""");
        Assert.Equal(Everything, await CategoryWorkAsync(db, third, "on", "XL"));
        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task TheInstallationsOwnWorkspaceAndEverybodyWithSharingOffReadTheMarketplace()
    {
        var environment = NewEnvironment();
        await using var db = WithQuotas();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (owner, own) = await AddAsync(db, NewConnection("reuse-own", PlatformCodes.Hepsiburada, environment));
        var (_, first) = await AddAsync(db, NewConnection("reuse-first", PlatformCodes.Hepsiburada, environment));
        var (_, off) = await AddAsync(db, NewConnection("reuse-off", PlatformCodes.Hepsiburada, environment));
        await HostMarker.SetAsync(db, owner.Id);
        db.ChangeTracker.Clear();
        Assert.Equal(Everything, await CategoryWorkAsync(db, first, "on"));
        Assert.Equal(Everything, await CategoryWorkAsync(db, off, "off"));
        Assert.Equal(Everything, await CategoryWorkAsync(db, own, "on"));
        await transaction.RollbackAsync();
    }

    // Read again by the marketplace's own connection between the taking and the writing: the store keeps the newer time and version.
    [PostgreSqlFact]
    public async Task AListTakenFromTheStoreNeverMovesItBack()
    {
        var environment = NewEnvironment();
        await using var db = WithQuotas();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (_, connection) = await AddAsync(db, NewConnection("reuse-later", PlatformCodes.Hepsiburada, environment));
        Assert.Equal(Everything, await CategoryWorkAsync(db, connection, "on"));
        var stored = await ListAsync(db, environment, "ATTRIBUTE_VALUES", "11/beden");
        var writer = (await SharedReferenceWriter.ForAsync(db, SharedReferenceStore.ForRun(db, Sharing("on"), fixture.TimeProvider, null), connection.TenantId, connection.Id, "ATTRIBUTE_VALUES", "11/beden", CancellationToken.None))!;
        RemoteReferenceItem[] items = [new("ATTRIBUTE_VALUES", "S", "11/beden", "S", "S", 0, false, true, "")];
        var earlier = stored.FetchedAt.AddHours(-20);
        Assert.True(await writer.WriteAsync(items, stored.ContentHash, "earlier", earlier, CancellationToken.None, reused: true));
        Assert.False(await writer.WriteAsync([items[0] with { Name = "Eski" }], "another", "earlier", earlier, CancellationToken.None, reused: true));
        db.ChangeTracker.Clear();
        var kept = await ListAsync(db, environment, "ATTRIBUTE_VALUES", "11/beden");
        Assert.Equal((stored.ContentHash, stored.FetchedAt, stored.SourceVersion), (kept.ContentHash, kept.FetchedAt, kept.SourceVersion));
        await transaction.RollbackAsync();
    }

    // The marks of one process are read by the others from the limiter's own counts.
    [PostgreSqlFact]
    public async Task TheStateOfTheAddressIsReadFromTheMarksInTheLimitersCounts()
    {
        await using var source = Npgsql.NpgsqlDataSource.Create(Environment.GetEnvironmentVariable("MARKETPLACEHUB_TEST_CONNECTION")!);
        var limiter = new PostgresSharedRateLimiter(source);
        await using var services = new ServiceCollection().AddScoped(_ => fixture.CreateContext()).BuildServiceProvider();
        var address = new HepsiburadaAddress(services.GetRequiredService<IServiceScopeFactory>(), Options.Create(new HepsiburadaOptions { CatalogSharing = "on" }), TimeProvider.System);
        async Task SetAsync(string key, int? minutesAgo)
        {
            await using var db = fixture.CreateContext();
            await db.Database.ExecuteSqlAsync($"""DELETE FROM integration.rate_limit_usage WHERE "Key" = {key}""");
            if (minutesAgo is not { } ago) return;
            await limiter.TryTakeAsync(key, 1_000_000, 1_000_000, CancellationToken.None);
            await db.Database.ExecuteSqlAsync($"""UPDATE integration.rate_limit_usage SET "Minute" = "Minute" - make_interval(mins => {ago}) WHERE "Key" = {key}""");
        }

        foreach (var (asked, refused, state) in new (int?, int?, HepsiburadaAddress.State)[]
        {
            (null, null, new(OwnAsks: false, Slowed: false)), (0, null, new(OwnAsks: true, Slowed: false)), (5, null, new(OwnAsks: false, Slowed: false)),
            (null, 0, new(OwnAsks: false, Slowed: true)), (0, 28, new(OwnAsks: true, Slowed: true)), (0, 32, new(OwnAsks: true, Slowed: false)),
        })
        {
            await SetAsync(HepsiburadaAddress.OwnAskedKey, asked);
            await SetAsync(HepsiburadaAddress.RefusedKey, refused);
            Assert.Equal(state, await address.ReadAsync(CancellationToken.None));
        }
        await SetAsync(HepsiburadaAddress.OwnAskedKey, null);
        await SetAsync(HepsiburadaAddress.RefusedKey, null);
    }
}
