using System.Text.RegularExpressions;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Nine empty tables: three of the dashboard schema (the dashboard computes these figures itself), the listing attributes (the values are
// kept elsewhere), the listings' picture order, the external code aliases, the cargo company and the depot mappings of a connection (no
// screen or job ever wrote them) and the stock an import saw per depot (written, never read). Expand-contract step 1: no code reads or
// writes them, so the next release can drop them while this one still runs. Only their model mapping and the reset inventories name them
// (PanelFactoryResetInventory.DroppedByTheNextRelease). The release that drops them deletes this test.
public sealed partial class UnusedTablesTests
{
    private static readonly string[] Allowed =
    [
        "src/MarketplaceHub.Infrastructure/Persistence/AppDbContext.cs",
        "src/MarketplaceHub.Infrastructure/Persistence/CatalogModelConfiguration.cs", "src/MarketplaceHub.Infrastructure/Persistence/PanelFactoryResetInventory.cs",
        "src/MarketplaceHub.Infrastructure/Persistence/ConnectionDataInventory.cs", "src/MarketplaceHub.Infrastructure/Persistence/DashboardModelConfiguration.cs",
        "src/MarketplaceHub.Infrastructure/Persistence/MarketplaceModelConfiguration.cs",
        "src/MarketplaceHub.Domain/DashboardModels.cs", "src/MarketplaceHub.Domain/CatalogModels.cs", "src/MarketplaceHub.Domain/InventoryModels.cs", "src/MarketplaceHub.Domain/ShipmentModels.cs",
    ];

    [GeneratedRegex(@"\bdashboard\W{1,3}(?:revenue_daily|low_stock|sync_status)\b|\b(?:channel_listing_attributes|channel_media_order|external_identifier_aliases|cargo_provider_mappings|connection_location_mappings|channel_inventory_observations)\b|\b(?:ChannelMediaOrders?|ExternalIdentifierAlias(?:es)?|CargoProviderMappings?|ConnectionLocationMappings?|ChannelInventoryObservations?)\b|\bDashboard(?:RevenueDaily|LowStockProjections?|SyncStatusProjections?)\b|\bChannelListingAttributes?\b", RegexOptions.CultureInvariant)]
    private static partial Regex UnusedTableName();

    [Fact]
    public void No_code_reads_or_writes_the_unused_tables()
    {
        var root = TestRepository.Root();
        var separator = Path.DirectorySeparatorChar;
        var uses = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{separator}obj{separator}", StringComparison.Ordinal) && !file.Contains($"{separator}bin{separator}", StringComparison.Ordinal)
                && !file.Contains($"{separator}Migrations{separator}", StringComparison.Ordinal))
            .Select(file => (File: Path.GetRelativePath(root, file).Replace('\\', '/'), Lines: File.ReadAllLines(file)))
            .Where(x => !Allowed.Contains(x.File, StringComparer.Ordinal))
            .SelectMany(x => x.Lines.Select((line, index) => (x.File, Number: index + 1, Line: line)))
            .Where(x => UnusedTableName().IsMatch(x.Line))
            .Select(x => $"{x.File}:{x.Number}: {x.Line.Trim()}")
            .ToList();
        Assert.True(uses.Count == 0, "These tables are about to be dropped; nothing may use them:\n" + string.Join("\n", uses));
    }
}
