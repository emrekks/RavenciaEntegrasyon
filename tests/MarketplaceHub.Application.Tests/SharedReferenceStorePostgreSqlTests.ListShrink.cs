using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// 28-2 (24 Dec 2026): the brand list's shrink guard for the category, field and value lists (ReferenceListShrink): a read far below the
// stored list is not taken and sends no mapping to the archive; the same threshold, issue and one-time approval.
public sealed partial class SharedReferenceStorePostgreSqlTests
{
    private const string CategoriesPayload = """{"resourceType":"CATEGORIES"}""";

    private Task<OperationalIssue?> ListShrinkIssueAsync(AppDbContext db, PlatformConnection connection, string resourceType, string scope = "")
    {
        var key = ReferenceListShrink.IssueKey(connection.Id, resourceType, scope);
        return db.OperationalIssues.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == connection.TenantId && x.DedupeKey == key);
    }

    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ListShrink_ACategoryListFarBelowTheStoredOneIsRefused_AndTheOwnersApprovalAppliesItOnce(bool storeOnly)
    {
        var environment = NewEnvironment();
        var configuration = storeOnly ? StoreOnly : Switches();
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (tenant, connection) = await AddAsync(db, NewConnection("shared-ref-shrink", PlatformCodes.Trendyol, environment));
        var tree = Enumerable.Range(0, 300).Select(i => Category($"K{i:D4}", $"Kategori {i}")).ToList();
        Assert.True((await ReadAsync(db, connection, CategoriesPayload, tree, configuration)).Succeeded);
        var snapshot = await CurrentAsync(db, connection, "CATEGORIES");
        var (_, mapping) = await MapCategoryAsync(db, tenant, connection, snapshot.Id, "K0250");

        // 100 of 300 (at most 60 may be missing): nothing is written, the mapping stays on the current list, the owner is told.
        var refused = await ReadAsync(db, connection, CategoriesPayload, tree.Take(100).ToList(), configuration);
        Assert.Equal((JobCompletionKind.Blocked, ReferenceListShrink.Code), (refused.Kind, refused.ErrorCode));
        Assert.Equal((snapshot.Id, 300), ((await CurrentAsync(db, connection, "CATEGORIES")).Id, (await ListAsync(db, environment, "CATEGORIES")).ItemCount));
        Assert.Equal(snapshot.Id, (await MappingAsync(db, tenant.Id, mapping.Id, "CATEGORIES")).SnapshotId);
        var issue = await ListShrinkIssueAsync(db, connection, "CATEGORIES");
        Assert.Equal(IssueStatus.Open, issue!.Status);
        Assert.StartsWith("Kategori listesi 300 kayıttan 100 kayda düştü (%67 eksik).", issue.Summary, StringComparison.Ordinal);
        Assert.Contains("Eşleştirmeler › Kategori Eşleme'de «Küçülmeyi Onayla»", issue.Summary, StringComparison.Ordinal);

        // The approval, by the issue: the next read applies the shrink and uses it up.
        var service = new ReferenceDataService(db, fixture.TimeProvider);
        var shown = Assert.Single((await service.ListShrinksAsync(tenant.Id, connection.Id, CancellationToken.None)).Value!);
        Assert.Equal((issue.Id, "CATEGORIES", null), (shown.Id, shown.ResourceType, shown.ApprovedAt));
        Assert.Null((await service.BrandListShrinkAsync(tenant.Id, connection.Id, CancellationToken.None)).Value);
        Assert.NotNull((await service.ApproveListShrinkAsync(tenant.Id, null, connection.Id, issue.Id, "list-shrink", CancellationToken.None)).Value!.ApprovedAt);
        db.ChangeTracker.Clear();
        Assert.True((await ReadAsync(db, connection, CategoriesPayload, tree.Take(100).ToList(), configuration)).Succeeded);
        Assert.Equal(100, (await ListAsync(db, environment, "CATEGORIES")).ItemCount);
        Assert.Equal(IssueStatus.Resolved, (await ListShrinkIssueAsync(db, connection, "CATEGORIES"))!.Status);
        Assert.NotEqual((await CurrentAsync(db, connection, "CATEGORIES")).Id, (await MappingAsync(db, tenant.Id, mapping.Id, "CATEGORIES")).SnapshotId);
        await transaction.RollbackAsync();
    }

    [PostgreSqlFact]
    public async Task ListShrink_AFieldListAndAValueListAreHeldTheSameWay_ByTheNamesTheOwnerKnows()
    {
        var environment = NewEnvironment();
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (tenant, connection) = await AddAsync(db, NewConnection("shared-ref-shrink-values", PlatformCodes.Trendyol, environment));
        RemoteReferenceItem Field(string id, string name) => new("CATEGORY_ATTRIBUTES", id, "11", name, name, 0, true, true, "{}", true, false, false);
        const string fields = """{"resourceType":"CATEGORY_ATTRIBUTES","parentExternalId":"11"}""";
        const string values = """{"resourceType":"ATTRIBUTE_VALUES","parentExternalId":"11/renk"}""";
        Assert.True((await ReadAsync(db, connection, CategoriesPayload, [Category("11", "Elbise")], StoreOnly)).Succeeded);
        Assert.True((await ReadAsync(db, connection, fields, [Field("beden", "Beden"), Field("renk", "Renk"), Field("kumas", "Kumaş Tipi")], StoreOnly)).Succeeded);
        var colours = Enumerable.Range(0, 200).Select(i => new RemoteReferenceItem("ATTRIBUTE_VALUES", $"v{i}", "11/renk", $"Renk {i}", $"Renk {i}", 0, true, true, "{}")).ToList();
        Assert.True((await ReadAsync(db, connection, values, colours, StoreOnly)).Succeeded);

        Assert.Equal(ReferenceListShrink.Code, (await ReadAsync(db, connection, values, colours.Take(20).ToList(), StoreOnly)).ErrorCode);
        Assert.StartsWith("«Elbise» kategorisindeki «Renk» özelliğinin değer listesi 200 kayıttan 20 kayda düştü", (await ListShrinkIssueAsync(db, connection, "ATTRIBUTE_VALUES", "11/renk"))!.Summary, StringComparison.Ordinal);
        Assert.Equal(200, (await CurrentAsync(db, connection, "ATTRIBUTE_VALUES", "11/renk")).ItemCount);

        // 30 fewer of 200 is within a fifth, so it is taken; then 125 of 170 (45 fewer, under the brand list's floor of 50) is not.
        Assert.True((await ReadAsync(db, connection, values, colours.Take(170).ToList(), StoreOnly)).Succeeded);
        Assert.Equal(ReferenceListShrink.Code, (await ReadAsync(db, connection, values, colours.Take(125).ToList(), StoreOnly)).ErrorCode);
        Assert.Equal(170, (await CurrentAsync(db, connection, "ATTRIBUTE_VALUES", "11/renk")).ItemCount);

        // An empty answer never empties a field list; a short list may lose a few entries (the rule's floor of 5).
        Assert.Equal(ReferenceListShrink.Code, (await ReadAsync(db, connection, fields, [], StoreOnly)).ErrorCode);
        Assert.StartsWith("«Elbise» kategorisinin özellik listesi 3 kayıttan 0 kayda düştü", (await ListShrinkIssueAsync(db, connection, "CATEGORY_ATTRIBUTES", "11"))!.Summary, StringComparison.Ordinal);
        Assert.Equal(2, (await new ReferenceDataService(db, fixture.TimeProvider).ListShrinksAsync(tenant.Id, connection.Id, CancellationToken.None)).Value!.Count);
        Assert.True((await ReadAsync(db, connection, fields, [Field("beden", "Beden"), Field("renk", "Renk")], StoreOnly)).Succeeded);
        Assert.Equal(IssueStatus.Resolved, (await ListShrinkIssueAsync(db, connection, "CATEGORY_ATTRIBUTES", "11"))!.Status);
        await transaction.RollbackAsync();
    }

    // A new connection's cut first read is held against the marketplace's shared list it would replace, as a brand read is.
    [PostgreSqlFact]
    public async Task ListShrink_ACutFirstReadOfASecondConnectionNeverShrinksTheSharedList()
    {
        var environment = NewEnvironment();
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (_, first) = await AddAsync(db, NewConnection("shared-ref-shrink-first", PlatformCodes.Trendyol, environment));
        var tree = Enumerable.Range(0, 300).Select(i => Category($"K{i:D4}", $"Kategori {i}")).ToList();
        Assert.True((await ReadAsync(db, first, CategoriesPayload, tree, StoreOnly)).Succeeded);
        await db.PlatformConnections.Where(x => x.Id == first.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Status, ConnectionStatus.Disabled));
        var (_, second) = await AddAsync(db, NewConnection("shared-ref-shrink-second", PlatformCodes.Trendyol, environment));

        Assert.Equal(ReferenceListShrink.Code, (await ReadAsync(db, second, CategoriesPayload, tree.Take(100).ToList(), StoreOnly)).ErrorCode);
        Assert.Equal(300, (await ListAsync(db, environment, "CATEGORIES")).ItemCount);
        await transaction.RollbackAsync();
    }

    // The first tries of a list job read again later; a list read inside a product import is refused at once and the import is not retried for it.
    [PostgreSqlFact]
    public async Task ListShrink_OnlyAListJobIsReadAgainLater()
    {
        await using var db = fixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (tenant, connection) = await AddAsync(db, NewConnection("shared-ref-shrink-retry", PlatformCodes.Trendyol, NewEnvironment()));
        async Task<JobExecutionResult?> RetryAsync(string jobType)
        {
            var job = MarketplaceHub.Infrastructure.Jobs.JobEnqueuer.Add(db, new IntegrationJobRequest(tenant.Id, connection.Id, jobType, "{}", $"shrink-{Guid.NewGuid():N}", "corr", fixture.Now)
            { MaxAttempts = 6, CreatedAt = fixture.Now });
            job.AttemptCount = 1;
            await db.SaveChangesAsync();
            return await ReferenceListShrinkRetry.RetryAsync(db, tenant.Id, job.Id, new("Kategori listesi", "hiçbir kategori silinmedi", ""), 300, 100, CancellationToken.None);
        }
        var retry = await RetryAsync(MarketplaceJobTypes.HepsiburadaReferenceSync);
        Assert.Equal(JobCompletionKind.Retry, retry!.Kind);
        Assert.Contains("Kategori listesi bu okumada 300 kayıt yerine 100 kayıt döndü.", retry.ErrorSummary, StringComparison.Ordinal);
        Assert.Null(await RetryAsync(MarketplaceJobTypes.ProductSync));
        await transaction.RollbackAsync();
    }
}
