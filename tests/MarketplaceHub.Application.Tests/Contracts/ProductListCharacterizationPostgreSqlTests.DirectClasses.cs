using System.Text.Json;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MarketplaceHub.Application.Tests.Contracts;

// CatalogProductQueryService built on its own (K7), not through CatalogService.
public sealed partial class ProductListCharacterizationPostgreSqlTests
{
    private static CatalogProductQueryService QueryService(AppDbContext db, IMemoryCache cache, ILogger<CatalogService>? logger = null) =>
        new(db, new CursorCodec(new EphemeralDataProtectionProvider(), TimeProvider.System), cache, new ProductViewBuilder(db), logger);

    // The class alone answers what the facade answers: every page of the database list equals the in-memory reference,
    // and the summary equals its in-memory reference and the golden. Its rule check is cached in the cache it was given
    // and its warning goes to the logger it was given, under the CatalogService category.
    [PostgreSqlFact]
    public async Task CatalogProductQueryService_ListsAsTheReference_AndUsesTheCacheAndLoggerItWasGiven()
    {
        var seed = await SeedAsync("k7d");
        await using var db = fixture.CreateContext();
        foreach (var (status, search, platform, stock, sort) in Queries)
        {
            var sqlQueries = QueryService(db, new MemoryCache(new MemoryCacheOptions()));
            var memoryQueries = QueryService(db, new MemoryCache(new MemoryCacheOptions()));
            string? sqlAfter = null, memoryAfter = null;
            for (var page = 0; page < 20; page++)
            {
                var sql = await sqlQueries.ListProductsAsync(seed.TenantId, 2, sqlAfter, status, search, platform, stock, sort, sqlPaging: true, CancellationToken.None);
                var memory = await memoryQueries.ListProductsAsync(seed.TenantId, 2, memoryAfter, status, search, platform, stock, sort, sqlPaging: false, CancellationToken.None);
                var label = $"{status}|{search}|{platform}|{stock}|{sort} page {page}";
                Assert.True(JsonSerializer.Serialize(memory.Items) == JsonSerializer.Serialize(sql.Items), label);
                Assert.True((memory.HasMore, memory.TotalCount) == (sql.HasMore, sql.TotalCount), label);
                if (!sql.HasMore) break;
                (sqlAfter, memoryAfter) = (sql.NextCursor, memory.NextCursor);
            }
        }

        var queries = QueryService(db, new MemoryCache(new MemoryCacheOptions()));
        var summary = await queries.ProductSummaryAsync(seed.TenantId, CancellationToken.None);
        Assert.Equal(JsonSerializer.Serialize(await queries.ProductSummaryInMemoryAsync(seed.TenantId, CancellationToken.None)), JsonSerializer.Serialize(summary));
        Assert.Equal(ExpectedSummary, $"{summary.TotalCount}|{summary.ActiveCount}|{summary.OutOfStockCount}|{summary.LowStockCount}|{string.Join(",", summary.Platforms)}|{summary.TotalUnits.ToString(System.Globalization.CultureInfo.InvariantCulture)}");

        await ModelLinkTestStates.PutOnOwnModelAsync(db, seed.TenantId, seed.Cards["LS100 Mavi"]);
        var cache = new MemoryCache(new MemoryCacheOptions());
        var log = new WarningLog();
        var logged = QueryService(db, cache, log);
        Assert.False(await logged.FamilyIdMatchesModelCodeRuleAsync(seed.TenantId, CancellationToken.None));
        Assert.False(await logged.FamilyIdMatchesModelCodeRuleCachedAsync(seed.TenantId, CancellationToken.None));
        Assert.False(await logged.FamilyIdMatchesModelCodeRuleCachedAsync(seed.TenantId, CancellationToken.None));
        Assert.Single(log.Warnings);
        Assert.Equal(1, cache.Count);
        Assert.True(CatalogProductQueryService.TryProductPlatformFilter("ALL:ERROR", out var code, out var state));
        Assert.Equal((CatalogProductQueryService.AllPlatformsFilterCode, "ERROR"), (code, state));
    }

    private sealed class WarningLog : ILogger<CatalogService>
    {
        public List<string> Warnings { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning) Warnings.Add(formatter(state, exception));
        }
    }
}
