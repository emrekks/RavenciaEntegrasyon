using System.Text.RegularExpressions;
using MarketplaceHub.Domain;
using Xunit;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// O7 / ARC-014 (audit 6 Dec 2026): a connection's status is a string column. New code compares with ConnectionStatus's
// constants and asks ConnectionStatus.IsOperational; the literal comparisons that exist are counted per file; a count
// that grows fails, one that drops is printed (lower it). They are not rewritten in bulk: most sit inside EF queries, where a constant translates the
// same, and a mass edit is risk without gain).
public sealed partial class ConnectionStatusArchitectureTests(Xunit.Abstractions.ITestOutputHelper output)
{
    // A connection's status compared with a literal: connection.Status == "ACTIVE", x.ConnectionStatus != "VERIFIED",
    // connection.Status is "DISABLED" or …, string.Equals(connection.Status, "ACTIVE", …).
    [GeneratedRegex(@"\b\w*[cC]onnection\w*\??\.Status\s*(?:==|!=|is\s+(?:not\s+)?\(?)\s*""[A-Z_]+""|\b\w*[cC]onnection\w*\??\.Status\s*,\s*""[A-Z_]+""|\b\w*ConnectionStatus\s*(?:==|!=)\s*""[A-Z_]+""", RegexOptions.CultureInvariant)]
    private static partial Regex NamedComparison();

    // Inside a statement that queries PlatformConnections: x.Status == "ACTIVE" on the lambda's row.
    [GeneratedRegex(@"\b\w+\.Status\s*(?:==|!=)\s*""(?:DRAFT|VERIFIED|ACTIVE|DISABLED|HIDDEN|DELETED)""", RegexOptions.CultureInvariant)]
    private static partial Regex RowComparison();

    internal static int Count(string code) =>
        NamedComparison().Matches(code).Count
        + code.Split(';').Where(statement => statement.Contains(".PlatformConnections", StringComparison.Ordinal))
            .Sum(statement => RowComparison().Matches(statement).Count(match => !NamedComparison().IsMatch(match.Value)));

    internal static Dictionary<string, int> Comparisons(IEnumerable<(string File, string Code)> files) =>
        files.Select(x => (x.File, Count: Count(x.Code))).Where(x => x.Count > 0).ToDictionary(x => x.File, x => x.Count, StringComparer.Ordinal);

    // Literal comparisons of a connection's status per file, 7 Dec 2026 (may only shrink).
    private static readonly Dictionary<string, int> Allowed = new(StringComparer.Ordinal)
    {
        ["src/MarketplaceHub.Api/Catalog/CatalogEndpoints.ProductMediaOrder.cs"] = 2,
        ["src/MarketplaceHub.Api/Marketplace/MarketplaceEndpoints.cs"] = 1,
        ["src/MarketplaceHub.Api/Marketplace/QuestionEndpoints.cs"] = 2,
        ["src/MarketplaceHub.Api/Marketplace/WebhookRouteGate.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/AdReportService.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/ApiHealthSignalsService.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/AttentionNoticeService.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/CatalogService.MarketplaceCodes.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/CatalogService.ProductList.cs"] = 12,
        ["src/MarketplaceHub.Infrastructure/Persistence/CatalogService.ProductViews.cs"] = 4,
        ["src/MarketplaceHub.Infrastructure/Persistence/CommissionTariffService.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ConnectionCredentialSave.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ConnectionReferencePlan.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ExternalEffectSweep.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/FullStockReconcileRuns.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/FullStockReconcileService.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/InstantNotificationService.cs"] = 23,
        ["src/MarketplaceHub.Infrastructure/Persistence/InventoryService.PanelPriceOffers.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/InventoryService.PttAvmProductPriceInventory.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/InventoryService.StockResend.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/InventoryService.cs"] = 6,
        ["src/MarketplaceHub.Infrastructure/Persistence/InvoicingBillingService.cs"] = 4,
        ["src/MarketplaceHub.Infrastructure/Persistence/InvoicingBillingService.Drafts.cs"] = 4,
        ["src/MarketplaceHub.Infrastructure/Persistence/InvoicingBillingService.Enqueue.cs"] = 5,
        ["src/MarketplaceHub.Infrastructure/Persistence/InvoicingBillingService.WorkspaceMaterialize.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/InvoicingBillingService.WorkspacePage.cs"] = 4,
        ["src/MarketplaceHub.Infrastructure/Persistence/InvoicingBillingService.WorkspaceSummary.cs"] = 7,
        ["src/MarketplaceHub.Infrastructure/Persistence/InvoicingJobProcessor.cs"] = 3,
        ["src/MarketplaceHub.Infrastructure/Persistence/InvoicingJobProcessor.DeliveryRecovery.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/CatalogImportService.CatalogStructure.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/CatalogImportService.ProductImport.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/ConnectionTestService.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/LabelInvoiceGate.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/ManualResendService.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/MarketplaceComparisonService.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/MarketplaceConnectionService.cs"] = 15,
        ["src/MarketplaceHub.Infrastructure/Persistence/MarketplaceJobProcessor.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/MarketplaceQuestionService.cs"] = 14,
        ["src/MarketplaceHub.Infrastructure/Persistence/MarketplaceWebhookService.cs"] = 4,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.FullReset.cs"] = 3,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalIssueAlerts.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalIssueService.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalIssueSync.cs"] = 3,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalProblemService.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/OrderQueryService.OrderDetail.cs"] = 8,
        ["src/MarketplaceHub.Infrastructure/Persistence/OrderQueryService.OrderList.cs"] = 28,
        ["src/MarketplaceHub.Infrastructure/Persistence/OrderQueryService.OrderQueries.cs"] = 6,
        ["src/MarketplaceHub.Infrastructure/Persistence/OrderQueueQueries.cs"] = 4,
        ["src/MarketplaceHub.Infrastructure/Persistence/OrderReadStalls.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/OrphanedOperationalIssues.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/PanelFactoryResetService.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/PriceStockMonitorService.cs"] = 3,
        ["src/MarketplaceHub.Infrastructure/Persistence/ProductTransferService.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/PromotionOfferService.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ReferenceDataService.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/ReferenceSnapshotBackfill.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/ReportsService.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/ReturnDecisionService.Decisions.cs"] = 4,
        ["src/MarketplaceHub.Infrastructure/Persistence/ReturnQueryService.ReturnDetail.cs"] = 6,
        ["src/MarketplaceHub.Infrastructure/Persistence/ReturnQueryService.ReturnLabels.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/ReturnQueryService.Returns.cs"] = 4,
        ["src/MarketplaceHub.Infrastructure/Persistence/SalesContext.cs"] = 4,
        ["src/MarketplaceHub.Infrastructure/Persistence/SalesJobService.Jobs.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/ScheduledJobProducer.cs"] = 10,
        ["src/MarketplaceHub.Infrastructure/Persistence/ShipmentService.Shipments.cs"] = 8,
        ["src/MarketplaceHub.Infrastructure/Persistence/StockProjectionOutbox.cs"] = 7,
    };

    [Fact]
    public void No_new_literal_comparison_of_a_connection_status() =>
        ArchitectureSource.AssertNotGrown(ArchitectureSource.Compare(Comparisons(ArchitectureSource.Files("src")), Allowed), nameof(ConnectionStatusArchitectureTests),
            "compare a connection's status with ConnectionStatus.Active/Verified/… or ask ConnectionStatus.IsOperational instead of a literal (ARC-014).", output);

    [Theory]
    [InlineData("if (connection.Status == \"ACTIVE\") Go();", 1)]
    [InlineData("if (connection?.Status is not (\"DISABLED\" or \"HIDDEN\")) Go();", 1)]
    [InlineData("var ok = string.Equals(connection.Status, \"VERIFIED\", StringComparison.OrdinalIgnoreCase);", 1)]
    [InlineData("var rows = await db.PlatformConnections.Where(x => x.Status == \"ACTIVE\" || x.Status == \"VERIFIED\").ToListAsync();", 2)]
    [InlineData("var rows = await db.ChannelOffers.Where(x => x.Status == \"ACTIVE\").ToListAsync();", 0)]
    [InlineData("if (connection.Status == ConnectionStatus.Active) Go(); // connection.Status == \"ACTIVE\"", 0)]
    public void The_scanner_counts_literal_comparisons_of_a_connection_status(string source, int expected) =>
        Assert.Equal(expected, Count(ArchitectureSource.Code(source)));

    [Fact]
    public void A_new_literal_comparison_is_refused()
    {
        var files = new[] { ("src/MarketplaceHub.Infrastructure/Persistence/StockProjectionOutbox.cs", ArchitectureSource.Code(string.Join("\n", Enumerable.Repeat("if (connection.Status == \"ACTIVE\") Go();", 8)))) };
        Assert.Single(ArchitectureSource.Compare(Comparisons(files), Allowed).Grown);
    }

    [Theory]
    [InlineData("ACTIVE", true)]
    [InlineData("VERIFIED", true)]
    [InlineData("active", true)]
    [InlineData("DRAFT", false)]
    [InlineData("DISABLED", false)]
    [InlineData("HIDDEN", false)]
    [InlineData("DELETED", false)]
    [InlineData(null, false)]
    public void IsOperational_is_active_or_verified(string? status, bool operational)
    {
        Assert.Equal(operational, ConnectionStatus.IsOperational(status));
        if (status is null) return;
        var connection = new PlatformConnection { Id = Guid.CreateVersion7(), TenantId = Guid.CreateVersion7(), PublicId = Guid.CreateVersion7(), PlatformCode = "TRENDYOL", Environment = "PRODUCTION", DisplayName = "t", ExternalStoreId = "1", Status = status, ApiVersion = "V2", SettingsJson = "{}", Version = 1 };
        Assert.Equal(operational, ConnectionStatus.IsOperational(connection));
    }

    // The constants are the values the code writes (MarketplaceConnectionService, ConnectionCredentialSave).
    [Fact]
    public void The_constants_are_the_stored_values() =>
        Assert.Equal(["DRAFT", "VERIFIED", "ACTIVE", "DISABLED", "HIDDEN", "DELETED"],
            new[] { ConnectionStatus.Draft, ConnectionStatus.Verified, ConnectionStatus.Active, ConnectionStatus.Disabled, ConnectionStatus.Hidden, ConnectionStatus.Deleted });
}
