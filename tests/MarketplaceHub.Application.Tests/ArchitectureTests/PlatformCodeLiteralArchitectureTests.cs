using System.Text.RegularExpressions;
using Xunit;

namespace MarketplaceHub.Application.Tests.ArchitectureTests;

// Big job 8 (platform profile), ratchet: a marketplace code is written once, as a PlatformCodes constant, and behaviour that
// differs per marketplace as data is read from PlatformProfile. The raw code literals ("TRENDYOL", ...) left in src are
// counted per file and the count may only shrink: a new branch uses the constant or the profile, and a file that is
// converted is lowered here (until then the shrink is only printed, so a branch that converts a file never breaks another
// branch's merge). Adapter folders name their own platform naturally and are not counted.
public sealed partial class PlatformCodeLiteralArchitectureTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [GeneratedRegex("\"(TRENDYOL|HEPSIBURADA|N11|PAZARAMA|PTTAVM|SHOPIFY)\"", RegexOptions.CultureInvariant)]
    private static partial Regex PlatformLiteral();

    internal static int Count(string code) => PlatformLiteral().Count(code);

    [Theory]
    [InlineData("var a = x == \"TRENDYOL\" || y is \"N11\" or \"PTTAVM\";", 3)]
    [InlineData("var a = x == PlatformCodes.Trendyol; // \"TRENDYOL\" in a comment", 0)]
    [InlineData("var a = $\"{x} \\\"N11\\\"\";", 0)]
    [InlineData("var a = \"TRENDYOL_EFATURAM\";", 0)]
    public void The_count_sees_raw_code_literals_only(string source, int expected) => Assert.Equal(expected, Count(ArchitectureSource.Code(source)));

    private static bool Counted(string file) =>
        !file.Contains("/Adapters/", StringComparison.Ordinal) && !file.EndsWith("/PlatformProfile.cs", StringComparison.Ordinal);

    // Raw platform code literals per file (all of src except Migrations and the adapter folders). Lower it when a file is converted.
    private static readonly Dictionary<string, int> Baseline = new(StringComparer.Ordinal)
    {
        ["src/MarketplaceHub.Api/Invoicing/InvoicingEndpoints.DocumentAndStatusWrites.cs"] = 7,
        ["src/MarketplaceHub.Api/Invoicing/InvoicingEndpoints.ManualDocumentDelivery.cs"] = 4,
        ["src/MarketplaceHub.Api/Invoicing/InvoicingEndpoints.ManualDocuments.cs"] = 2,
        ["src/MarketplaceHub.Api/Marketplace/MarketplaceEndpoints.InstantProcess.cs"] = 1,
        ["src/MarketplaceHub.Api/Marketplace/MarketplaceEndpoints.cs"] = 3,
        ["src/MarketplaceHub.Api/Marketplace/QuestionEndpoints.cs"] = 4,
        ["src/MarketplaceHub.Api/Marketplace/WebhookRouteGate.cs"] = 3,
        ["src/MarketplaceHub.Application/CapabilityEvidencePolicy.cs"] = 8,
        ["src/MarketplaceHub.Application/CatalogContracts.cs"] = 8,
        ["src/MarketplaceHub.Application/CommissionTariffContracts.cs"] = 1,
        ["src/MarketplaceHub.Application/ConnectionDataResetPolicy.cs"] = 6,
        ["src/MarketplaceHub.Application/HepsiburadaStageCertificationPolicy.cs"] = 1,
        ["src/MarketplaceHub.Application/HourlyReconcilePolicy.cs"] = 1,
        ["src/MarketplaceHub.Application/IntegrationRuntimePolicy.cs"] = 17,
        ["src/MarketplaceHub.Application/InventoryImportPolicies.cs"] = 2,
        ["src/MarketplaceHub.Application/InvoiceDeliveryAutoRetryPolicy.cs"] = 3,
        ["src/MarketplaceHub.Application/InvoiceIssuePolicy.cs"] = 6,
        ["src/MarketplaceHub.Application/InvoiceMarketplaceAutoDeliveryPolicy.cs"] = 7,
        ["src/MarketplaceHub.Application/InvoiceWorkspaceMarketplacePolicy.cs"] = 6,
        ["src/MarketplaceHub.Application/InvoiceWorkspacePackagePolicy.cs"] = 1,
        ["src/MarketplaceHub.Application/InvoicingContracts.cs"] = 12,
        ["src/MarketplaceHub.Application/ListingVerificationPolicy.cs"] = 16,
        ["src/MarketplaceHub.Application/MappingConflictRules.cs"] = 1,
        ["src/MarketplaceHub.Application/MarketplaceComparisonPolicy.cs"] = 18,
        ["src/MarketplaceHub.Application/MarketplaceContracts.cs"] = 6,
        ["src/MarketplaceHub.Application/MarketplaceInvoiceCreationPolicy.cs"] = 1,
        ["src/MarketplaceHub.Application/MarketplaceInvoiceReopenPolicy.cs"] = 5,
        ["src/MarketplaceHub.Application/MarketplaceProductContracts.cs"] = 6,
        ["src/MarketplaceHub.Application/MarketplaceSalesContracts.cs"] = 4,
        ["src/MarketplaceHub.Application/MicroExportRule.cs"] = 1,
        ["src/MarketplaceHub.Application/NightlyReconcilePolicy.cs"] = 5,
        ["src/MarketplaceHub.Application/OrderLineVariantMatching.cs"] = 6,
        ["src/MarketplaceHub.Application/OrderReadStallPolicy.cs"] = 6,
        ["src/MarketplaceHub.Application/PanelPriceOfferPolicy.cs"] = 8,
        ["src/MarketplaceHub.Application/PriceInventorySendPolicy.cs"] = 1,
        ["src/MarketplaceHub.Application/ShopifyManualInvoicePolicy.cs"] = 1,
        ["src/MarketplaceHub.Application/StockResendContracts.cs"] = 11,
        ["src/MarketplaceHub.Application/TrendyolAndConnectionPolicies.cs"] = 1,
        ["src/MarketplaceHub.Domain/InvoiceAmounts.cs"] = 1,
        ["src/MarketplaceHub.Domain/OrderModels.cs"] = 4,
        ["src/MarketplaceHub.Domain/ReturnDecisionScope.cs"] = 2,
        ["src/MarketplaceHub.Domain/ReturnModels.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/DependencyInjection.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Imports/ShopifyOrderCsvImportService.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Jobs/Handlers/HepsiburadaFinanceSyncJobHandler.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Jobs/Handlers/N11SettlementSyncJobHandler.cs"] = 3,
        ["src/MarketplaceHub.Infrastructure/Jobs/Handlers/PazaramaFinanceSyncJobHandler.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Jobs/Handlers/TrendyolFinanceSyncJobHandler.cs"] = 3,
        ["src/MarketplaceHub.Infrastructure/Jobs/TrendyolFinanceSyncPlan.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/MarketplacePortRouter.cs"] = 6,
        ["src/MarketplaceHub.Infrastructure/MarketplaceWebhookVerifier.cs"] = 3,
        ["src/MarketplaceHub.Infrastructure/Persistence/AdReportService.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ApiHealthSignalsService.cs"] = 6,
        ["src/MarketplaceHub.Infrastructure/Persistence/AutomaticPriceStockWrites.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/CatalogService.MarketplaceCodes.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/CatalogService.ProductViews.cs"] = 6,
        ["src/MarketplaceHub.Infrastructure/Persistence/CatalogService.PttAvmProductUpdate.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/CatalogService.Publication.cs"] = 38,
        ["src/MarketplaceHub.Infrastructure/Persistence/CatalogService.PublicationJobs.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/CatalogService.cs"] = 8,
        ["src/MarketplaceHub.Infrastructure/Persistence/ConnectionReferencePlan.cs"] = 7,
        ["src/MarketplaceHub.Infrastructure/Persistence/FullStockReconcileHourly.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/FullStockReconcileNightly.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/HepsiburadaExchangeInvoiceResend.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/HepsiburadaOrderVisibility.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/HepsiburadaProductPublicationComposer.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/HepsiburadaProductUpdateComposer.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ImportedListingProfiles.cs"] = 5,
        ["src/MarketplaceHub.Infrastructure/Persistence/InstantNotificationService.cs"] = 41,
        ["src/MarketplaceHub.Infrastructure/Persistence/InventoryService.PttAvmProductPriceInventory.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/InventoryService.StockResend.cs"] = 10,
        ["src/MarketplaceHub.Infrastructure/Persistence/InventoryService.cs"] = 23,
        ["src/MarketplaceHub.Infrastructure/Persistence/InvoiceAdjustmentTracking.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/InvoiceLabelPolicy.cs"] = 9,
        ["src/MarketplaceHub.Infrastructure/Persistence/InvoicingBillingService.Enqueue.cs"] = 3,
        ["src/MarketplaceHub.Infrastructure/Persistence/InvoicingBillingService.WorkspaceLabels.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/InvoicingBillingService.WorkspaceMaterialize.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/InvoicingBillingService.WorkspacePage.cs"] = 3,
        ["src/MarketplaceHub.Infrastructure/Persistence/InvoicingBillingService.WorkspaceSummary.cs"] = 8,
        ["src/MarketplaceHub.Infrastructure/Persistence/InvoicingJobProcessor.Deliver.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/InvoicingJobProcessor.DeliverSinglePackage.cs"] = 8,
        ["src/MarketplaceHub.Infrastructure/Persistence/InvoicingJobProcessor.DeliveryConfirmation.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/InvoicingJobProcessor.ManualOrderDelivery.cs"] = 13,
        ["src/MarketplaceHub.Infrastructure/Persistence/InvoicingJobProcessor.ScanAndWatch.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/InvoicingWorkspaceWorkflow.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobOperationsService.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/ActionJobService.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/CatalogImportService.CatalogStructure.cs"] = 8,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/CatalogImportService.ProductImport.cs"] = 16,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/CatalogImportService.ProductImportMapping.cs"] = 7,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/CatalogImportService.ProductImportUpsert.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/CatalogImportService.ProductImportVariants.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/ConnectionTestService.cs"] = 16,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/InvoiceReconciliationService.cs"] = 3,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/JobWriteSwitches.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/LabelJobService.cs"] = 10,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/ListingVerificationService.cs"] = 3,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/MarketplaceComparisonJob.cs"] = 11,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/MarketplaceJobProcessor.Dispatch.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/OrderIngestionService.OrderIngestion.cs"] = 10,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/OrderReadService.ExchangePackageDiagnostic.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/OrderReadService.OrderLifecycle.cs"] = 4,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/OrderReadService.OrderReconciliation.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/OrderReadService.OrderSync.cs"] = 6,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/OrderReadService.ResendDiagnostic.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/PriceStockService.SyncPriceInventory.cs"] = 7,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/PriceStockService.cs"] = 3,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/ProductJobService.ProductUpdate.cs"] = 9,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/ProductJobService.TrendyolUpdateGroups.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/ReferenceSyncService.References.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/ReturnIngestionService.ReturnIngestion.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/ReturnReadService.ReturnLifecycle.cs"] = 8,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/ReturnReadService.ReturnSync.cs"] = 6,
        ["src/MarketplaceHub.Infrastructure/Persistence/JobProcessing/WebhookIngestService.WebhookIngest.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/LocalReconciliationPolicy.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/MarketplaceComparisonCells.cs"] = 6,
        ["src/MarketplaceHub.Infrastructure/Persistence/MarketplaceComparisonService.cs"] = 6,
        ["src/MarketplaceHub.Infrastructure/Persistence/MarketplaceConnectionService.cs"] = 261,
        ["src/MarketplaceHub.Infrastructure/Persistence/MarketplaceKnownListingValueStore.cs"] = 7,
        ["src/MarketplaceHub.Infrastructure/Persistence/MarketplaceModelLinks.cs"] = 5,
        ["src/MarketplaceHub.Infrastructure/Persistence/MarketplaceQuestionService.cs"] = 33,
        ["src/MarketplaceHub.Infrastructure/Persistence/MarketplaceSalesService.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/MarketplaceWebhookService.cs"] = 19,
        ["src/MarketplaceHub.Infrastructure/Persistence/N11ProductPublicationComposer.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/N11ProductUpdateComposer.cs"] = 3,
        ["src/MarketplaceHub.Infrastructure/Persistence/OfferDesiredValues.cs"] = 6,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalDataMaintenanceService.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/OperationalIssueRetentionService.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OrderQueryService.OrderDetail.cs"] = 8,
        ["src/MarketplaceHub.Infrastructure/Persistence/OrderQueryService.OrderList.cs"] = 6,
        ["src/MarketplaceHub.Infrastructure/Persistence/OrderQueryService.OrderQueries.cs"] = 4,
        ["src/MarketplaceHub.Infrastructure/Persistence/OrderQueueQueries.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/OrderSnapshotReader.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/OrphanedOperationalIssues.cs"] = 12,
        ["src/MarketplaceHub.Infrastructure/Persistence/PanelStockExpectation.cs"] = 4,
        ["src/MarketplaceHub.Infrastructure/Persistence/PazaramaProductPublicationComposer.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/PriceStockMonitorService.cs"] = 6,
        ["src/MarketplaceHub.Infrastructure/Persistence/ProductFieldSources.cs"] = 3,
        ["src/MarketplaceHub.Infrastructure/Persistence/ProductImportRetryPolicy.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/ProductPublicationComposer.cs"] = 4,
        ["src/MarketplaceHub.Infrastructure/Persistence/ProductUpdatePreviewService.cs"] = 3,
        ["src/MarketplaceHub.Infrastructure/Persistence/PttAvmProductPublicationComposer.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/QueueHealthService.cs"] = 6,
        ["src/MarketplaceHub.Infrastructure/Persistence/ReferenceDataService.cs"] = 3,
        ["src/MarketplaceHub.Infrastructure/Persistence/ReferenceSnapshotBackfill.cs"] = 7,
        ["src/MarketplaceHub.Infrastructure/Persistence/ReportBuilder.cs"] = 10,
        ["src/MarketplaceHub.Infrastructure/Persistence/ReportCosts.cs"] = 4,
        ["src/MarketplaceHub.Infrastructure/Persistence/ReportMarketplaceCommissions.cs"] = 6,
        ["src/MarketplaceHub.Infrastructure/Persistence/ReportOrderProfit.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/ReportPlatformCosts.cs"] = 16,
        ["src/MarketplaceHub.Infrastructure/Persistence/ReportPriceAssumptions.cs"] = 12,
        ["src/MarketplaceHub.Infrastructure/Persistence/ReportsService.cs"] = 9,
        ["src/MarketplaceHub.Infrastructure/Persistence/ReturnAuditReader.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ReturnDecisionService.Decisions.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ReturnDecisionService.ReplacementShipped.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/ReturnMarketplaceAmounts.cs"] = 3,
        ["src/MarketplaceHub.Infrastructure/Persistence/ReturnQueryService.ReturnDetail.cs"] = 3,
        ["src/MarketplaceHub.Infrastructure/Persistence/ReturnQueryService.ReturnLabels.cs"] = 7,
        ["src/MarketplaceHub.Infrastructure/Persistence/ReturnQueryService.ReturnList.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/ReturnQueryService.ReturnSummary.cs"] = 2,
        ["src/MarketplaceHub.Infrastructure/Persistence/ReturnQueryService.Returns.cs"] = 8,
        ["src/MarketplaceHub.Infrastructure/Persistence/SalesContext.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/SalesJobService.Jobs.cs"] = 20,
        ["src/MarketplaceHub.Infrastructure/Persistence/ShipmentService.ShipmentActions.cs"] = 13,
        ["src/MarketplaceHub.Infrastructure/Persistence/ShipmentService.Shipments.cs"] = 11,
        ["src/MarketplaceHub.Infrastructure/Persistence/ShopifyListingLinkBackfill.cs"] = 1,
        ["src/MarketplaceHub.Infrastructure/Persistence/TrendyolWriteComposers.cs"] = 26,
        ["src/MarketplaceHub.Infrastructure/Persistence/WritePermission.cs"] = 44,
    };

    [Fact]
    public void The_raw_platform_code_literals_per_file_only_shrink()
    {
        var found = ArchitectureSource.Files("src").Where(file => Counted(file.File)).ToDictionary(file => file.File, file => Count(file.Code), StringComparer.Ordinal);
        found = found.Where(x => x.Value > 0).ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
        var ratchet = ArchitectureSource.Compare(found, Baseline);
        ArchitectureSource.AssertNotGrown(ratchet, nameof(PlatformCodeLiteralArchitectureTests),
            "write a marketplace code as PlatformCodes.<Name> (or read the behaviour from PlatformProfile) instead of a raw \"TRENDYOL\"-style literal; " +
            "the count of raw literals in a file may only shrink.", output);
        output.WriteLine($"Raw platform code literals in src (outside adapters): {found.Values.Sum()} in {found.Count} files.");
    }
}
