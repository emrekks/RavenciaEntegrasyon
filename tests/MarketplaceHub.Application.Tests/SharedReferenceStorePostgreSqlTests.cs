using System.Data.Common;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-010 phase 1: a reference read stores its list on the connection exactly as before AND copies it into the marketplace's
// shared list in the same transaction (SharedReferenceStore); the verifier compares the two (SharedReferenceVerifier). Each test
// runs inside a rolled-back transaction, on an environment name of its own, so no other test's lists share its key. The shadow
// fixture fails the class when the store or the verifier asked a tenant-scoped entity without its TenantId condition.
[Collection("postgres-integration")]
public sealed class SharedReferenceStorePostgreSqlTests(PostgreSqlTenantIsolationShadowFixture fixture) : IClassFixture<PostgreSqlTenantIsolationShadowFixture>
{
    private static RemoteReferenceItem Category(string id, string name, string? parent = null, bool leaf = true) => new("CATEGORIES", id, parent, name, name, parent is null ? 0 : 1, leaf, true, $$"""{"id":"{{id}}"}""");

    private static RemoteReferenceItem Brand(string id, string name) => new("BRANDS", id, null, name, name, 0, false, true, $$"""{"id":"{{id}}","name":"{{name}}"}""");

    private static IConfiguration Switches(bool brandDiff = true, bool writes = true) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        [ReferenceWriteSwitches.BrandDiffWritesKey] = brandDiff ? "true" : "false",
        [SharedReferenceStore.WritesKey] = writes ? "true" : "false",
    }).Build();

    private static string NewEnvironment() => $"T{Guid.NewGuid():N}"[..20];

    private (Tenant Tenant, PlatformConnection Connection) NewConnection(string code, string platform, string environment)
    {
        var tenant = new Tenant { Id = Guid.CreateVersion7(), Code = $"{code}-{Guid.NewGuid():N}", DisplayName = code, Status = RecordStatus.Active, Timezone = "Europe/Istanbul", CreatedAt = fixture.Now, UpdatedAt = fixture.Now, Version = 1 };
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = tenant.Id, PublicId = Guid.CreateVersion7(), PlatformCode = platform, Environment = environment, DisplayName = "Ortak referans testi", ExternalStoreId = $"store-{Guid.NewGuid():N}", Status = "ACTIVE", ApiVersion = "V1", SettingsJson = "{}" };
        return (tenant, connection);
    }

    private static async Task<(Tenant Tenant, PlatformConnection Connection)> AddAsync(AppDbContext db, (Tenant Tenant, PlatformConnection Connection) pair)
    {
        db.Tenants.Add(pair.Tenant);
        db.PlatformConnections.Add(pair.Connection);
        await db.SaveChangesAsync();
        return pair;
    }

    private async Task SyncAsync(AppDbContext db, PlatformConnection connection, string payload, IReadOnlyList<RemoteReferenceItem> items, IConfiguration? configuration = null)
    {
        var processor = new MarketplaceJobProcessor(db, null!, new ListPort(items), null!, null!, null!, null!, null!, null!, null!, null!, configuration ?? Switches(), fixture.TimeProvider);
        var result = await processor.ProcessAsync(connection.TenantId, connection.Id, MarketplaceJobTypes.ReferenceSync, payload, "shared-reference", CancellationToken.None);
        Assert.True(result.Succeeded, $"{result.ErrorCode}: {result.ErrorSummary}");
        db.ChangeTracker.Clear();
    }

    internal sealed record SharedRow(string ExternalId, string? ParentExternalId, string Name, string NormalizedName, string PayloadHash);

    private static Task<List<SharedRow>> SharedRowsAsync(AppDbContext db, string environment, string resourceType, string scope = "") =>
        db.Database.SqlQuery<SharedRow>($"""
            SELECT i."ExternalId", i."ParentExternalId", i."Name", i."NormalizedName", i."PayloadHash"
            FROM integration.shared_reference_items i JOIN integration.shared_reference_lists l ON l."Id" = i."ListId"
            WHERE l."Environment" = {environment} AND l."ResourceType" = {resourceType} AND l."ScopeExternalId" = {scope}
            ORDER BY i."ExternalId"
            """).ToListAsync();

    private static Task<List<SharedReferenceList>> SharedListsAsync(AppDbContext db, string environment) =>
        db.Set<SharedReferenceList>().AsNoTracking().Where(x => x.Environment == environment).OrderBy(x => x.ResourceType).ThenBy(x => x.ScopeExternalId).ToListAsync();

    // (ctid, xmin) of every shared entry of the environment: equal before and after means not an entry was written.
    private static Task<string> SharedStampsAsync(AppDbContext db, string environment) =>
        db.Database.SqlQuery<string>($"""
            SELECT coalesce(string_agg(i."ExternalId" || ':' || i.ctid::text || ':' || i.xmin::text, ',' ORDER BY i."ExternalId"), '') AS "Value"
            FROM integration.shared_reference_items i JOIN integration.shared_reference_lists l ON l."Id" = i."ListId" WHERE l."Environment" = {environment}
            """).SingleAsync();

    [PostgreSqlFact]
    public async Task ACategoryReadIsCopiedAsItsListAnUnchangedReadWritesNothingAndAChangedOneOnlyItsDifference()
    {
        var environment = NewEnvironment();
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (tenant, connection) = await AddAsync(db, NewConnection("shared-ref-tree", PlatformCodes.Trendyol, environment));

        RemoteReferenceItem[] tree = [Category("1", "Giyim", leaf: false), Category("11", "Elbise", "1"), Category("12", "Gömlek", "1")];
        await SyncAsync(db, connection, """{"resourceType":"CATEGORIES"}""", tree);
        var lists = await SharedListsAsync(db, environment);
        var list = Assert.Single(lists);
        Assert.Equal((PlatformCodes.Trendyol, "CATEGORIES", "", ""), (list.PlatformCode, list.ResourceType, list.ScopeExternalId, list.Region));
        var snapshot = await db.ReferenceSnapshots.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ResourceType == "CATEGORIES" && x.IsCurrent);
        Assert.Equal((snapshot.ContentHash, 3), (list.ContentHash, list.ItemCount));
        var own = await db.ReferenceItems.AsNoTracking().Where(x => x.TenantId == tenant.Id && x.SnapshotId == snapshot.Id).OrderBy(x => x.ExternalId).ToListAsync();
        Assert.Equal(own.Select(x => new SharedRow(x.ExternalId, x.ParentExternalId, x.Name, x.NormalizedName, x.PayloadHash)), await SharedRowsAsync(db, environment, "CATEGORIES"));

        // The same list again: not an entry written.
        var stamps = await SharedStampsAsync(db, environment);
        await SyncAsync(db, connection, """{"resourceType":"CATEGORIES"}""", tree);
        Assert.Equal(stamps, await SharedStampsAsync(db, environment));

        // One renamed, one gone, one new: the shared list follows; the untouched entry is not rewritten.
        var before = stamps.Split(',').Single(x => x.StartsWith("1:", StringComparison.Ordinal));
        await SyncAsync(db, connection, """{"resourceType":"CATEGORIES"}""", [Category("1", "Giyim", leaf: false), Category("11", "Elbise ve Tulum", "1"), Category("13", "Etek", "1")]);
        var rows = await SharedRowsAsync(db, environment, "CATEGORIES");
        Assert.Equal(["1", "11", "13"], rows.Select(x => x.ExternalId));
        Assert.Equal("Elbise ve Tulum", rows.Single(x => x.ExternalId == "11").Name);
        Assert.Equal(before, (await SharedStampsAsync(db, environment)).Split(',').Single(x => x.StartsWith("1:", StringComparison.Ordinal)));
        Assert.Single(await SharedListsAsync(db, environment));

        // A field list is a list of its own, keyed by its category.
        await SyncAsync(db, connection, """{"resourceType":"CATEGORY_ATTRIBUTES","parentExternalId":"11"}""",
            [new("CATEGORY_ATTRIBUTES", "beden", "11", "Beden", "Beden", 0, true, true, "{}", true, false, false)]);
        Assert.Equal(["CATEGORIES:", "CATEGORY_ATTRIBUTES:11"], (await SharedListsAsync(db, environment)).Select(x => $"{x.ResourceType}:{x.ScopeExternalId}"));

        var verified = await SharedReferenceVerifier.VerifyAsync(db, CancellationToken.None, tenant.Id);
        Assert.Equal(2, verified.Count);
        Assert.All(verified, x => Assert.Equal(SharedReferenceVerifier.Outcome.Equal, x.Outcome));
        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task ABrandListIsCopiedOnTheFullCopyAndOnTheDiffPathAndTheVerifierFindsThemEqual()
    {
        var environment = NewEnvironment();
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (tenant, connection) = await AddAsync(db, NewConnection("shared-ref-brand", PlatformCodes.Pazarama, environment));
        var brands = Enumerable.Range(0, 250).Select(i => Brand($"B{i:D4}", $"Marka {i}")).ToList();

        // The first list goes through the full-copy path.
        await SyncAsync(db, connection, """{"resourceType":"BRANDS"}""", brands);
        Assert.Equal(250, (await SharedRowsAsync(db, environment, "BRANDS")).Count);

        // A changed list on the diff path: one renamed, one gone, one new.
        var next = brands.Where(x => x.ExternalId != "B0007").Select(x => x.ExternalId == "B0003" ? Brand("B0003", "Yeni Ad") : x).Append(Brand("B9999", "Eklenen")).ToList();
        await SyncAsync(db, connection, """{"resourceType":"BRANDS"}""", next, Switches(brandDiff: true));
        var rows = await SharedRowsAsync(db, environment, "BRANDS");
        Assert.Equal(250, rows.Count);
        Assert.DoesNotContain(rows, x => x.ExternalId == "B0007");
        Assert.Equal(("Yeni Ad", "YENI AD"), (rows.Single(x => x.ExternalId == "B0003").Name, rows.Single(x => x.ExternalId == "B0003").NormalizedName));
        Assert.Contains(rows, x => x.ExternalId == "B9999");

        // And once more on the full-copy path (References:BrandDiffWrites=false).
        await SyncAsync(db, connection, """{"resourceType":"BRANDS"}""", brands, Switches(brandDiff: false));
        Assert.Equal(brands.Select(x => x.ExternalId).Order(StringComparer.Ordinal), (await SharedRowsAsync(db, environment, "BRANDS")).Select(x => x.ExternalId));

        var verified = Assert.Single(await SharedReferenceVerifier.VerifyAsync(db, CancellationToken.None, tenant.Id));
        Assert.Equal((SharedReferenceVerifier.Outcome.Equal, 250, 250, 0, 0), (verified.Outcome, verified.ConnectionEntries, verified.SharedEntries, verified.OnlyInConnection, verified.OnlyInShared));
        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task AShopifyListIsTheStoresOwnAndIsNotShared_AndTheSwitchTurnsTheCopyOff()
    {
        var environment = NewEnvironment();
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (_, shopify) = await AddAsync(db, NewConnection("shared-ref-shopify", PlatformCodes.Shopify, environment));
        await SyncAsync(db, shopify, """{"resourceType":"CATEGORIES"}""", [Category("Elbise", "Elbise")]);
        Assert.Empty(await SharedListsAsync(db, environment));

        var (tenant, n11) = await AddAsync(db, NewConnection("shared-ref-off", PlatformCodes.N11, environment));
        await SyncAsync(db, n11, """{"resourceType":"CATEGORIES"}""", [Category("5", "Ayakkabı")], Switches(writes: false));
        Assert.Empty(await SharedListsAsync(db, environment));
        Assert.True(await db.ReferenceItems.AnyAsync(x => x.TenantId == tenant.Id && x.ExternalId == "5"));
        var missing = Assert.Single(await SharedReferenceVerifier.VerifyAsync(db, CancellationToken.None, tenant.Id));
        Assert.Equal(SharedReferenceVerifier.Outcome.Missing, missing.Outcome);
        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task TwoConnectionsOfOneMarketplaceShareOneListAndTheVerifierShowsWhereTheyDiffer()
    {
        var environment = NewEnvironment();
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (first, a) = await AddAsync(db, NewConnection("shared-ref-a", PlatformCodes.Hepsiburada, environment));
        var (second, b) = await AddAsync(db, NewConnection("shared-ref-b", PlatformCodes.Hepsiburada, environment));
        RemoteReferenceItem[] older = [Category("1", "Giyim"), Category("2", "Ev")];
        RemoteReferenceItem[] newer = [Category("1", "Giyim"), Category("2", "Ev ve Yaşam"), Category("3", "Spor")];
        await SyncAsync(db, a, """{"resourceType":"CATEGORIES"}""", older);
        await SyncAsync(db, b, """{"resourceType":"CATEGORIES"}""", newer);

        Assert.Single(await SharedListsAsync(db, environment));
        Assert.Equal(["1", "2", "3"], (await SharedRowsAsync(db, environment, "CATEGORIES")).Select(x => x.ExternalId));
        var ofA = Assert.Single(await SharedReferenceVerifier.VerifyAsync(db, CancellationToken.None, first.Id));
        Assert.Equal((SharedReferenceVerifier.Outcome.Different, 2, 3, 1, 2), (ofA.Outcome, ofA.ConnectionEntries, ofA.SharedEntries, ofA.OnlyInConnection, ofA.OnlyInShared));
        Assert.Equal(SharedReferenceVerifier.Outcome.Equal, Assert.Single(await SharedReferenceVerifier.VerifyAsync(db, CancellationToken.None, second.Id)).Outcome);

        // The first connection reads the newer list too: nothing is written to the store, both agree.
        var stamps = await SharedStampsAsync(db, environment);
        await SyncAsync(db, a, """{"resourceType":"CATEGORIES"}""", newer);
        Assert.Equal(stamps, await SharedStampsAsync(db, environment));
        Assert.Equal(SharedReferenceVerifier.Outcome.Equal, Assert.Single(await SharedReferenceVerifier.VerifyAsync(db, CancellationToken.None, first.Id)).Outcome);
        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task AFailedCopyLeavesTheReadAndTheConnectionsListAsWithoutTheStore()
    {
        var environment = NewEnvironment();
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (tenant, connection) = await AddAsync(db, NewConnection("shared-ref-fail", PlatformCodes.PttAvm, environment));
        // Every new shared entry is refused (inside this test's transaction only; the rollback removes the constraint).
        await db.Database.ExecuteSqlRawAsync("""ALTER TABLE integration.shared_reference_items ADD CONSTRAINT "CK_test_refuse" CHECK (false) NOT VALID""");

        await SyncAsync(db, connection, """{"resourceType":"CATEGORIES"}""", [Category("7", "Kitap"), Category("8", "Müzik")]);

        // The connection's list is stored and current; the copy left nothing behind, its list row included.
        var snapshot = await db.ReferenceSnapshots.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ResourceType == "CATEGORIES" && x.IsCurrent);
        Assert.Equal(2, await db.ReferenceItems.CountAsync(x => x.TenantId == tenant.Id && x.SnapshotId == snapshot.Id));
        Assert.Empty(await SharedListsAsync(db, environment));
        // The transaction is still healthy: the read's later statements and this one run.
        Assert.Equal(SharedReferenceVerifier.Outcome.Missing, Assert.Single(await SharedReferenceVerifier.VerifyAsync(db, CancellationToken.None, tenant.Id)).Outcome);
        await transaction.RollbackAsync();
    }

    // Off ("false" in production.env), the three write paths of a reference read send exactly what they sent before the store
    // existed: no statement names a shared table and no savepoint of the copy is taken. Missing, empty or unreadable is the
    // code default since 19 Dec 2026, on: the same as "true".
    [PostgreSqlFact]
    public async Task SwitchedOff_TheThreeReadPathsSendNoStatementSavepointOrLockOfTheStore()
    {
        var on = await TraceThreePathsAsync("true");
        Assert.Contains(on.Statements, x => x.Contains("FOR UPDATE", StringComparison.Ordinal) && x.Contains("shared_reference_lists", StringComparison.Ordinal));
        foreach (var byDefault in new string?[] { null, "", "yes" })
        {
            var same = await TraceThreePathsAsync(byDefault);
            Assert.Equal((on.Statements.Count, on.Savepoints), (same.Statements.Count, same.Savepoints));
        }
        var off = await TraceThreePathsAsync("false");
        Assert.DoesNotContain(off.Statements, x => x.Contains("shared_reference", StringComparison.OrdinalIgnoreCase));
        // The statements are those of the run with the copy on, less exactly the copy's own (every one of which names a shared
        // table), and the savepoints one fewer per read: the copy's savepoint, one per path (the category tree, the first brand
        // list stored whole, the changed list on the diff path, the full copy again).
        Assert.Equal(on.Statements.Where(x => !x.Contains("shared_reference", StringComparison.Ordinal)).Count(), off.Statements.Count);
        Assert.Equal(on.Savepoints - 4, off.Savepoints);
    }

    // Phase 3, brands: with References:SharedStore:Reads on, the brand picker reads the shared list, but only while it holds
    // exactly the connection's current list (same ContentHash and count); otherwise, and with the switch off, the connection's own.
    // The answers name the connection's snapshot either way. A name changed in the shared rows alone shows which table answered.
    [PostgreSqlFact]
    public async Task ReadsOn_TheBrandPickerReadsTheSharedListOnlyWhileItHoldsTheConnectionsList()
    {
        var environment = NewEnvironment();
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (tenant, connection) = await AddAsync(db, NewConnection("shared-ref-reads", PlatformCodes.Trendyol, environment));
        var brands = Enumerable.Range(0, 30).Select(i => Brand($"B{i:D4}", $"Marka {i}")).Append(Brand("K1", "Koton")).Append(Brand("K2", "Kotonella")).ToList();
        await SyncAsync(db, connection, """{"resourceType":"BRANDS"}""", brands);
        var snapshot = await db.ReferenceSnapshots.AsNoTracking().SingleAsync(x => x.TenantId == tenant.Id && x.ResourceType == "BRANDS" && x.IsCurrent);

        var off = new ReferenceDataService(db, fixture.TimeProvider, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [SharedReferenceReads.Key] = "false" }).Build());
        // No value is the code default since 20 Dec 2026: on.
        var byDefault = new ReferenceDataService(db, fixture.TimeProvider, new ConfigurationBuilder().Build());
        var on = new ReferenceDataService(db, fixture.TimeProvider, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [SharedReferenceReads.Key] = "true" }).Build());
        async Task<string> Answers(ReferenceDataService service)
        {
            var summary = (await service.BrandSummaryAsync(tenant.Id, connection.Id, CancellationToken.None)).Value!;
            var first = (await service.SearchBrandsAsync(tenant.Id, connection.Id, null, 5, CancellationToken.None)).Value!;
            var prefix = (await service.SearchBrandsAsync(tenant.Id, connection.Id, "kot", 10, CancellationToken.None)).Value!;
            var fragment = (await service.SearchBrandsAsync(tenant.Id, connection.Id, "ARKA 2", 10, CancellationToken.None)).Value!;
            var id = (await service.SearchBrandsAsync(tenant.Id, connection.Id, "B0007", 10, CancellationToken.None)).Value!;
            var lookup = (await service.LookupBrandsAsync(tenant.Id, connection.Id, ["K2", "B0003", "YOK"], CancellationToken.None)).Value!;
            Assert.All(new[] { summary, first, prefix, fragment, id, lookup }, x => Assert.Equal((snapshot.Id, snapshot.ItemCount), (x.SnapshotId, x.ItemCount)));
            return string.Join(" | ", new[] { first, prefix, fragment, id, lookup }.Select(x => string.Join(",", x.Items.Select(i => $"{i.ExternalId}={i.Name}"))));
        }

        // The store holds the connection's list: both switches give the same answers.
        var own = await Answers(off);
        Assert.Contains("K1=Koton,K2=Kotonella", own, StringComparison.Ordinal);
        Assert.Equal(own, await Answers(on));

        // A name changed in the shared rows only: Reads on answers from them, off from the connection.
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE integration.shared_reference_items i SET "Name" = 'Koton Ortak'
            FROM integration.shared_reference_lists l WHERE l."Id" = i."ListId" AND l."Environment" = {environment} AND i."ExternalId" = 'K1'
            """);
        Assert.Equal(own, await Answers(off));
        var before = SharedReferenceReads.Current;
        Assert.Equal(own.Replace("K1=Koton,", "K1=Koton Ortak,", StringComparison.Ordinal), await Answers(on));
        Assert.Equal(own.Replace("K1=Koton,", "K1=Koton Ortak,", StringComparison.Ordinal), await Answers(byDefault));
        // Each of the six answers decided once per service: twelve from the shared store, none back to the connection.
        Assert.Equal((12L, 0L), (SharedReferenceReads.Current.Shared - before.Shared, SharedReferenceReads.Current.Fallback - before.Fallback));

        // The shared list no longer holds the connection's list (another hash): Reads on falls back to the connection's own.
        await db.Database.ExecuteSqlInterpolatedAsync($"""UPDATE integration.shared_reference_lists SET "ContentHash" = 'ANOTHER' WHERE "Environment" = {environment}""");
        before = SharedReferenceReads.Current;
        Assert.Equal(own, await Answers(on));
        Assert.Equal((0L, 6L), (SharedReferenceReads.Current.Shared - before.Shared, SharedReferenceReads.Current.OtherList - before.OtherList));
        await transaction.RollbackAsync();
    }

    private async Task<StoreTrace> TraceThreePathsAsync(string? writes)
    {
        var trace = new StoreTrace();
        var environment = NewEnvironment();
        await using var db = fixture.CreateContextWith(trace);
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (_, connection) = await AddAsync(db, NewConnection("shared-ref-off", PlatformCodes.Trendyol, environment));
        IConfiguration Settings(bool diff)
        {
            var values = new Dictionary<string, string?> { [ReferenceWriteSwitches.BrandDiffWritesKey] = diff ? "true" : "false" };
            if (writes is not null) values[SharedReferenceStore.WritesKey] = writes;
            return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        }
        var brands = Enumerable.Range(0, 120).Select(i => Brand($"B{i:D4}", $"Marka {i}")).ToList();
        trace.Clear();
        // SyncReferences.
        await SyncAsync(db, connection, """{"resourceType":"CATEGORIES"}""", [Category("1", "Giyim")], Settings(diff: true));
        // SyncBrandReferences (the first list is stored whole), then SyncBrandReferencesByDiffAsync, then the full copy again.
        await SyncAsync(db, connection, """{"resourceType":"BRANDS"}""", brands, Settings(diff: true));
        await SyncAsync(db, connection, """{"resourceType":"BRANDS"}""", [.. brands.Skip(1), Brand("B9999", "Yeni")], Settings(diff: true));
        await SyncAsync(db, connection, """{"resourceType":"BRANDS"}""", brands, Settings(diff: false));
        await transaction.RollbackAsync();
        return trace;
    }

    private sealed class StoreTrace : DbTransactionInterceptor, IDbCommandInterceptor
    {
        public List<string> Statements { get; } = [];
        public int Savepoints { get; private set; }

        public void Clear()
        {
            Statements.Clear();
            Savepoints = 0;
        }

        public override ValueTask<InterceptionResult> CreatingSavepointAsync(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            Savepoints++;
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult CreatingSavepoint(DbTransaction transaction, TransactionEventData eventData, InterceptionResult result)
        {
            Savepoints++;
            return result;
        }

        InterceptionResult<DbDataReader> IDbCommandInterceptor.ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result) { Statements.Add(command.CommandText); return result; }
        ValueTask<InterceptionResult<DbDataReader>> IDbCommandInterceptor.ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken) { Statements.Add(command.CommandText); return ValueTask.FromResult(result); }
        InterceptionResult<int> IDbCommandInterceptor.NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result) { Statements.Add(command.CommandText); return result; }
        ValueTask<InterceptionResult<int>> IDbCommandInterceptor.NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken) { Statements.Add(command.CommandText); return ValueTask.FromResult(result); }
        InterceptionResult<object> IDbCommandInterceptor.ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result) { Statements.Add(command.CommandText); return result; }
        ValueTask<InterceptionResult<object>> IDbCommandInterceptor.ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken) { Statements.Add(command.CommandText); return ValueTask.FromResult(result); }
    }

    private sealed class ListPort(IReadOnlyList<RemoteReferenceItem> items) : IReferenceDataPort
    {
        public Task<AdapterResult<AdapterPageResult<RemoteReferenceItem>>> ReadAsync(AdapterContext context, ReferenceResource resource, AdapterPageRequest page, CancellationToken cancellationToken)
        {
            var index = string.IsNullOrEmpty(page.Cursor) ? 0 : int.Parse(page.Cursor);
            var slice = items.Skip(index * page.Limit).Take(page.Limit).ToList();
            var hasMore = (index + 1) * page.Limit < items.Count;
            return Task.FromResult(AdapterResult<AdapterPageResult<RemoteReferenceItem>>.Success(new(slice, hasMore ? (index + 1).ToString() : null, hasMore, items.Count)));
        }
    }
}
