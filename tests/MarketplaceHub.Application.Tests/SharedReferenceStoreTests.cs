using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// ARC-010 phase 1: which lists the shared reference store takes, its switches, and that its tables stand outside the tenant filter
// on purpose (global data: no TenantId, so the tenant filter shadow never counts a query on them; TenantEntityInventory says why).
public sealed class SharedReferenceStoreTests
{
    [Theory]
    [InlineData(PlatformCodes.Trendyol)]
    [InlineData(PlatformCodes.Hepsiburada)]
    [InlineData(PlatformCodes.N11)]
    [InlineData(PlatformCodes.Pazarama)]
    [InlineData(PlatformCodes.PttAvm)]
    public void TheMarketplacesPublicListsAreShared(string platform)
    {
        foreach (var type in new[] { "BRANDS", "CATEGORIES", "CATEGORY_ATTRIBUTES", "ATTRIBUTE_VALUES" })
            Assert.True(SharedReferenceScopes.IsShared(platform, type), $"{platform} {type}");
        Assert.False(SharedReferenceScopes.IsShared(platform, "ORDERS"));
    }

    [Theory]
    [InlineData(PlatformCodes.Shopify)]
    [InlineData(PlatformCodes.TrendyolEFaturam)]
    [InlineData("UNKNOWN")]
    public void AStoresOwnListOrAnIntegrationWithoutListsIsNotShared(string platform)
    {
        foreach (var type in new[] { "BRANDS", "CATEGORIES", "CATEGORY_ATTRIBUTES", "ATTRIBUTE_VALUES" })
            Assert.False(SharedReferenceScopes.IsShared(platform, type), $"{platform} {type}");
    }

    [Fact]
    public void TheCopyIsOnByDefaultAndTheSwitchTurnsItOff_TheVerifierIsOffByDefault()
    {
        using var db = DashboardOrderVisibilityTests.MetadataOnlyContext();
        Assert.NotNull(SharedReferenceStore.ForRun(db, new ConfigurationBuilder().Build(), TimeProvider.System, null));
        var off = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [SharedReferenceStore.WritesKey] = "false" }).Build();
        Assert.Null(SharedReferenceStore.ForRun(db, off, TimeProvider.System, null));
        Assert.False(ConfigurationBinder.GetValue(new ConfigurationBuilder().Build(), SharedReferenceVerifier.EnabledKey, false));
    }

    [Fact]
    public void TheWorkerShipsTheCopyOnAndTheVerifierOff()
    {
        // The keys are not in the worker's settings file (the code defaults decide); a release that adds them flips them.
        var settings = new ConfigurationBuilder().AddJsonFile(Path.Combine(TestRepository.Root(), "src", "MarketplaceHub.Worker", "appsettings.json")).Build();
        Assert.True(settings.GetValue(SharedReferenceStore.WritesKey, true));
        Assert.False(settings.GetValue(SharedReferenceVerifier.EnabledKey, false));
    }

    [Fact]
    public void TheSharedTablesAreGlobalDataOutsideTheTenantFilter()
    {
        using var db = DashboardOrderVisibilityTests.MetadataOnlyContext();
        foreach (var type in new[] { typeof(SharedReferenceList), typeof(SharedReferenceItem) })
        {
            var entity = db.Model.FindEntityType(type)!;
            Assert.False(TenantFilterAnalyzer.IsTenantScoped(entity), type.Name);
            Assert.DoesNotContain(entity.GetProperties(), x => x.Name.EndsWith("ConnectionId", StringComparison.Ordinal));
        }
        Assert.Contains(ArchitectureTests.TenantEntityInventoryTests.Pinned(), x => x.Name == nameof(SharedReferenceList) && x.Kind == "global");
        Assert.Contains(ArchitectureTests.TenantEntityInventoryTests.Pinned(), x => x.Name == nameof(SharedReferenceItem) && x.Kind == "global");
    }

    [Fact]
    public void TheVerifierWarnsOnlyWhenAListDiffers()
    {
        var logger = new Lines();
        var id = Guid.CreateVersion7();
        SharedReferenceVerifier.Report(logger, [new(id, id, PlatformCodes.Trendyol, "PRODUCTION", "BRANDS", "", SharedReferenceVerifier.Outcome.Equal, 3, 3, 0, 0),
            new(id, id, PlatformCodes.Trendyol, "PRODUCTION", "ATTRIBUTE_VALUES", "1/2", SharedReferenceVerifier.Outcome.Missing, 2, 0, 2, 0)], 5);
        var line = Assert.Single(logger.Written);
        Assert.Equal(LogLevel.Information, line.Level);
        Assert.Contains("2 connection lists compared, 1 equal, 1 not in the store yet, 0 different", line.Text, StringComparison.Ordinal);

        logger.Written.Clear();
        SharedReferenceVerifier.Report(logger, [new(id, id, PlatformCodes.N11, "PRODUCTION", "CATEGORIES", "", SharedReferenceVerifier.Outcome.Different, 2, 3, 1, 2)], 5);
        Assert.Equal([LogLevel.Warning, LogLevel.Warning], logger.Written.Select(x => x.Level));
        Assert.Contains("1 entries only in the connection list, 2 only in the shared list", logger.Written[1].Text, StringComparison.Ordinal);
    }

    private sealed class Lines : ILogger
    {
        public List<(LogLevel Level, string Text)> Written { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => NullLogger.Instance.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Written.Add((logLevel, formatter(state, exception)));
    }
}
