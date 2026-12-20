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

    // Compose passes every switch empty unless production.env sets it: missing, empty or unreadable is the switch's code default
    // (Writes and Verify on since 19 Dec 2026, Reads on since 20 Dec); a readable true or false decides.
    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("  ", null)]
    [InlineData("yes", null)]
    [InlineData("1", null)]
    [InlineData("false", false)]
    [InlineData(" False ", false)]
    [InlineData("true", true)]
    [InlineData(" True ", true)]
    public void AReadableValueDecidesAndAnythingElseIsTheCodeDefault(string? value, bool? decided)
    {
        using var db = DashboardOrderVisibilityTests.MetadataOnlyContext();
        foreach (var (key, byDefault) in new[] { (SharedReferenceStore.WritesKey, true), (SharedReferenceVerifier.EnabledKey, true), (SharedReferenceReads.Key, true) })
        {
            var values = new Dictionary<string, string?>();
            if (value is not null) values[key] = value;
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
            Assert.Equal(decided ?? byDefault, SharedReferenceStore.IsOn(configuration, key, byDefault));
        }
        var writes = new ConfigurationBuilder().AddInMemoryCollection(value is null ? [] : new Dictionary<string, string?> { [SharedReferenceStore.WritesKey] = value }).Build();
        Assert.Equal(decided ?? true, SharedReferenceStore.ForRun(db, writes, TimeProvider.System, null) is not null);
        var reads = new ConfigurationBuilder().AddInMemoryCollection(value is null ? [] : new Dictionary<string, string?> { [SharedReferenceReads.Key] = value }).Build();
        Assert.Equal(decided ?? true, SharedReferenceReads.IsOn(reads));
    }

    [Fact]
    public void AllThreeSwitchesAreOnByDefault_AndNoSettingsFileOverridesThem()
    {
        Assert.True(SharedReferenceStore.WritesByDefault);
        Assert.True(SharedReferenceVerifier.OnByDefault);
        Assert.True(SharedReferenceReads.OnByDefault);
        // A service built without configuration (a test, a hand-built one) reads the connection's own lists.
        Assert.False(SharedReferenceReads.IsOn(null));
        // The keys are not in the api's or the worker's settings file (the code default decides; compose passes them empty).
        foreach (var project in new[] { "MarketplaceHub.Worker", "MarketplaceHub.Api" })
        {
            var settings = new ConfigurationBuilder().AddJsonFile(Path.Combine(TestRepository.Root(), "src", project, "appsettings.json")).Build();
            Assert.Null(settings[SharedReferenceStore.WritesKey]);
            Assert.Null(settings[SharedReferenceVerifier.EnabledKey]);
            Assert.Null(settings[SharedReferenceReads.Key]);
        }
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

    // The fill (SharedReferenceBackfill): small lists first, every brand list after every other kind, one order on every pass.
    [Fact]
    public void TheBackfillCopiesSmallListsFirstAndTheBrandListsLast()
    {
        SharedReferenceBackfill.Candidate Of(string platform, string type, int count, string scope = "") => new(Guid.Empty, Guid.Empty, Guid.CreateVersion7(), platform, type, scope, count);
        var ordered = SharedReferenceBackfill.Order([
            Of(PlatformCodes.Trendyol, "BRANDS", 825_743), Of(PlatformCodes.Trendyol, "CATEGORIES", 3_866), Of(PlatformCodes.Pazarama, "BRANDS", 103_779),
            Of(PlatformCodes.Trendyol, "ATTRIBUTE_VALUES", 120, "1/2"), Of(PlatformCodes.Hepsiburada, "CATEGORY_ATTRIBUTES", 30, "9"), Of(PlatformCodes.N11, "ATTRIBUTE_VALUES", 120, "1/1"),
        ]);
        Assert.Equal(["HEPSIBURADA CATEGORY_ATTRIBUTES 30", "N11 ATTRIBUTE_VALUES 120", "TRENDYOL ATTRIBUTE_VALUES 120", "TRENDYOL CATEGORIES 3866", "PAZARAMA BRANDS 103779", "TRENDYOL BRANDS 825743"],
            ordered.Select(x => $"{x.PlatformCode} {x.ResourceType} {x.ItemCount}"));
    }

    // The scheduler's reference read window (06:00-10:00 Istanbul by default, 03:00-07:00 UTC): inside it the fill waits for its end.
    [Theory]
    [InlineData("2026-12-20T02:59:00Z", 6, 4, 0)]
    [InlineData("2026-12-20T03:00:00Z", 6, 4, 240)]
    [InlineData("2026-12-20T06:59:00Z", 6, 4, 1)]
    [InlineData("2026-12-20T07:00:00Z", 6, 4, 0)]
    [InlineData("2026-12-20T10:51:00Z", 6, 4, 0)]
    // A window across midnight (Istanbul 22:00-02:00, UTC 19:00-23:00), seen on both sides of midnight Istanbul.
    [InlineData("2026-12-20T20:30:00Z", 22, 4, 150)]
    [InlineData("2026-12-20T22:30:00Z", 22, 4, 30)]
    [InlineData("2026-12-20T23:00:00Z", 22, 4, 0)]
    public void TheBackfillWaitsOutTheReferenceReadWindow(string now, int startHour, int hours, int minutes) =>
        Assert.Equal(TimeSpan.FromMinutes(minutes), SharedReferenceBackfill.WaitOutsideReadWindow(DateTimeOffset.Parse(now, System.Globalization.CultureInfo.InvariantCulture),
            TimeSpan.FromHours(startHour), TimeSpan.FromHours(hours)));

    [Fact]
    public void TheBackfillWritesOneLine_AWarningOnlyWhenAListFailed()
    {
        var logger = new Lines();
        SharedReferenceBackfill.Report(logger, new(964, 963, 1, 0, 0, 1_018_479), 9);
        var line = Assert.Single(logger.Written);
        Assert.Equal(LogLevel.Information, line.Level);
        Assert.Contains("964 lists to copy, 963 copied (1018479 entries), 1 already equal, 0 skipped, 0 failed", line.Text, StringComparison.Ordinal);

        logger.Written.Clear();
        SharedReferenceBackfill.Report(logger, new(3, 2, 0, 0, 1, 10), 9);
        Assert.Equal(LogLevel.Warning, Assert.Single(logger.Written).Level);
        Assert.Contains("1 failed", logger.Written[0].Text, StringComparison.Ordinal);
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
