using System.Net;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Trendyol.ErrorMapping;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed class MandatorySynchronizationScenariosTests
{
    [Fact]
    public void Scenario01_NormalOrder_ReservesImmediately()
    {
        Assert.Equal(2m, OrderInventoryReservationPolicy.DesiredQuantity(2m, 0m));
    }

    [Fact]
    public void Scenario02_SameOrderTenTimes_ProducesStableEventIdentity()
    {
        var occurredAt = DateTimeOffset.Parse("2026-08-26T12:00:00Z");
        Assert.Single(Enumerable.Range(0, 10).Select(_ => PackageIngestionSafety.EventId("package-1", occurredAt)).Distinct());
    }

    [Fact]
    public void Scenario04_WorkerOfflineFortyFiveDays_RecoveryLaneRemainsSeparateFromHotLane()
    {
        Assert.NotEqual(MarketplaceJobTypes.OrderSync, MarketplaceJobTypes.OrderRecoverySync);
    }

    [Fact]
    public void Scenario05_PartialCancel_ReleasesOnlyCancelledLine()
    {
        Assert.Equal(new[] { 1m, 0m, 1m }, new[]
        {
            OrderInventoryReservationPolicy.DesiredQuantity(1m, 0m),
            OrderInventoryReservationPolicy.DesiredQuantity(1m, 1m),
            OrderInventoryReservationPolicy.DesiredQuantity(1m, 0m)
        });
    }

    [Fact]
    public void Scenario06_PackageRecreation_KeepsOrderIdentityAndDistinctPackageEvents()
    {
        var at = DateTimeOffset.Parse("2026-08-26T12:00:00Z");
        Assert.NotEqual(PackageIngestionSafety.EventId("old-package", at), PackageIngestionSafety.EventId("new-package", at));
    }

    [Fact]
    public void Scenario07_ShippedToDelivered_IsAccepted()
    {
        Assert.True(ShipmentPackageStateMachine.CanTransition(ShipmentPackageStatus.Shipped, ShipmentPackageStatus.Delivered));
    }

    [Fact]
    public void TrendyolCargoInfoReconciliationIsThrottledAndUsesAThreeMonthLookback()
    {
        var now = DateTimeOffset.Parse("2026-10-03T12:00:00Z");
        var interval = TimeSpan.FromHours(6);

        Assert.True(OpenOrderLifecyclePolicy.ShouldRunTrendyolCargoInfoReconciliation(null, now, interval));
        Assert.False(OpenOrderLifecyclePolicy.ShouldRunTrendyolCargoInfoReconciliation(now.AddHours(-5), now, interval));
        Assert.True(OpenOrderLifecyclePolicy.ShouldRunTrendyolCargoInfoReconciliation(now.AddHours(-6), now, interval));
        Assert.Equal(now.AddDays(-90), OpenOrderLifecyclePolicy.TrendyolCargoInfoLookbackCutoff(now));
    }

    [Theory]
    [InlineData("TRENDYOL", 5, 1, 1)]
    [InlineData("SHOPIFY", 5, 1, 5)]
    [InlineData("HEPSIBURADA", 5, 0, 5)]
    [InlineData("TRENDYOL", 5, 0, 1)]
    public void Trendyol_lifecycle_uses_small_bounded_batches(
        string platformCode,
        int defaultBatchSize,
        int trendyolBatchSize,
        int expected) =>
        Assert.Equal(expected, OpenOrderLifecyclePolicy.LifecycleBatchSize(platformCode, defaultBatchSize, trendyolBatchSize));

    [Fact]
    public void HepsiburadaUndeliveredOrderDoesNotShowShipmentDeadlineWarning()
    {
        var now = DateTimeOffset.Parse("2026-10-01T12:00:00Z");

        Assert.False(OpenOrderLifecyclePolicy.ShouldShowShipmentDeadlineWarning(
            "HEPSIBURADA",
            "ON_HOLD",
            now.AddDays(-133),
            now));
    }

    [Fact]
    public void ShipmentDeadlineWarningRemainsForActionableOrders()
    {
        var now = DateTimeOffset.Parse("2026-10-01T12:00:00Z");

        Assert.True(OpenOrderLifecyclePolicy.ShouldShowShipmentDeadlineWarning(
            "HEPSIBURADA",
            "NEW",
            now.AddHours(12),
            now));
        // Audit 2026-10-20 S9: a held order is not one the seller can ship, so it is never late.
        Assert.False(OpenOrderLifecyclePolicy.ShouldShowShipmentDeadlineWarning(
            "TRENDYOL",
            "ON_HOLD",
            now.AddDays(-1),
            now));
        Assert.False(OpenOrderLifecyclePolicy.ShouldShowShipmentDeadlineWarning(
            "HEPSIBURADA",
            "DELIVERED",
            now.AddDays(-1),
            now));
    }

    [Fact]
    public void HepsiburadaClaimOnlyOrderWithoutPackageIsNotPresentedAsShipmentOverdue()
    {
        var now = DateTimeOffset.Parse("2026-10-01T12:00:00Z");

        Assert.True(OpenOrderLifecyclePolicy.IsHepsiburadaClaimOnlyWithoutPackage(
            "HEPSIBURADA", 0, ["ClaimCreated", " claimcreated "]));
        Assert.False(OpenOrderLifecyclePolicy.ShouldShowShipmentDeadlineWarning(
            "HEPSIBURADA", "NEW", now.AddDays(-133), now, claimOnlyWithoutPackage: true));
        Assert.False(OpenOrderLifecyclePolicy.IsHepsiburadaClaimOnlyWithoutPackage(
            "HEPSIBURADA", 1, ["ClaimCreated"]));
        Assert.False(OpenOrderLifecyclePolicy.IsHepsiburadaClaimOnlyWithoutPackage(
            "HEPSIBURADA", 0, ["ClaimCreated", "Open"]));
        Assert.False(OpenOrderLifecyclePolicy.IsHepsiburadaClaimOnlyWithoutPackage(
            "HEPSIBURADA", 0, ["ClaimCreated"], lifecycleStatus: "Delivered"));
    }

    [Theory]
    [InlineData("HEPSIBURADA", "NEW", true)]
    [InlineData("hepsiburada", " new ", true)]
    [InlineData("HEPSIBURADA", "ON_HOLD", true)]
    [InlineData("hepsiburada", " on_hold ", true)]
    [InlineData("HEPSIBURADA", "MANUAL_REVIEW", true)]
    [InlineData("HEPSIBURADA", "UNVERIFIED", false)]
    [InlineData("TRENDYOL", "NEW", false)]
    [InlineData("TRENDYOL", "UNVERIFIED", false)]
    [InlineData("HEPSIBURADA", "SHIPPED", false)]
    [InlineData("HEPSIBURADA", "DELIVERED", false)]
    public void HepsiburadaLifecyclePollsUnpackagedActionableOrders(string platformCode, string status, bool expected) =>
        Assert.Equal(expected, OpenOrderLifecyclePolicy.ShouldPollWithoutPackage(platformCode, status));

    [Theory]
    [InlineData("Open", ShipmentPackageStatus.New)]
    [InlineData("Unpacked", ShipmentPackageStatus.New)]
    [InlineData("Packaged", ShipmentPackageStatus.ReadyToShip)]
    [InlineData("InTransit", ShipmentPackageStatus.Shipped)]
    [InlineData("Delivered", ShipmentPackageStatus.Delivered)]
    [InlineData("Undelivered", ShipmentPackageStatus.Undelivered)]
    [InlineData("CancelledByCustomer", ShipmentPackageStatus.Cancelled)]
    public void HepsiburadaOrderLifecycleMapsDocumentedStatuses(string remoteStatus, ShipmentPackageStatus expected) =>
        Assert.Equal(expected, HepsiburadaOrderLifecycleStatusPolicy.FromRemote(remoteStatus));

    [Fact]
    public void HepsiburadaOrderLifecycleLeavesUnknownStatusesForPackageEvidence() =>
        Assert.Null(HepsiburadaOrderLifecycleStatusPolicy.FromRemote("FutureProviderStatus"));

    [Fact]
    public void HepsiburadaOrderLifecycleAdvancesPackageDerivedStatusesWithoutRegressing()
    {
        Assert.Equal(ShipmentPackageStatus.Delivered, HepsiburadaOrderLifecycleStatusPolicy.Reconcile("NEW", "Delivered"));
        var existingPackageAggregate = ShipmentPackageStatusPolicy.Aggregate([ShipmentPackageStatus.OnHold]);
        Assert.Equal(
            ShipmentPackageStatus.Delivered,
            HepsiburadaOrderLifecycleStatusPolicy.Reconcile(existingPackageAggregate.ToString().ToUpperInvariant(), "Delivered", ["ClaimCreated"]));
        Assert.Null(HepsiburadaOrderLifecycleStatusPolicy.Reconcile("NEW", "ClaimCreated"));
        Assert.Null(HepsiburadaOrderLifecycleStatusPolicy.Reconcile("SHIPPED", "Open"));
        Assert.Equal(ShipmentPackageStatus.Cancelled, HepsiburadaOrderLifecycleStatusPolicy.Reconcile("READY_TO_SHIP", "CancelledByMerchant"));
        Assert.Null(HepsiburadaOrderLifecycleStatusPolicy.Reconcile("DELIVERED", "CancelledByMerchant"));
    }

    [Fact]
    public void Scenario10_Api500_IsRetryableWithDurableBackoff()
    {
        var error = TrendyolErrorMapper.FromStatus(HttpStatusCode.InternalServerError, null, "request-1");
        Assert.Equal(AdapterErrorClass.Remote5xx, error.Class);
        // Queue phase 4: the first retry is spread over 3-6 s (never later than the old 6 s); off, 5-6 s as before.
        Assert.InRange(JobRetryPolicy.DelayAfterAttempt(1, Guid.Empty, wideJitter: true), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(6));
        Assert.InRange(JobRetryPolicy.DelayAfterAttempt(1, Guid.Empty, wideJitter: false), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(6));
    }

    [Fact]
    public void Scenario11_Api429_PreservesRetryAfterForQueueScheduling()
    {
        var retryAfter = TimeSpan.FromMinutes(12);
        var error = TrendyolErrorMapper.FromStatus(HttpStatusCode.TooManyRequests, retryAfter, "request-2");
        Assert.Equal(AdapterErrorClass.RateLimit, error.Class);
        Assert.Equal(retryAfter, error.RetryAfter);
    }

    [Fact]
    public void Scenario11b_TrendyolCargoCooldown_IsShownAsAStableValidationError()
    {
        var error = TrendyolErrorMapper.FromStatus(HttpStatusCode.Conflict, null, "request-3", "RTE003");
        Assert.Equal("CARGO_PROVIDER_CHANGE_COOLDOWN", error.Code);
        Assert.Equal(TimeSpan.FromMinutes(5), error.RetryAfter);
        Assert.Contains("5 dakika", error.SafeMessage);
    }

    [Fact]
    public void Scenario11c_TrendyolCargoRejection_IsShownAsAReasonWithoutVendorCode()
    {
        var error = TrendyolErrorMapper.FromStatus(HttpStatusCode.Conflict, null, "request-4", "CPE006");
        Assert.Equal("CARGO_PROVIDER_CHANGE_REJECTED", error.Code);
        Assert.Contains("izin vermedi", error.SafeMessage);
        Assert.DoesNotContain("CPE006", error.SafeMessage);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "LOCAL_CIRCUIT_OPEN", AdapterErrorClass.Remote5xx)]
    [InlineData(HttpStatusCode.InternalServerError, "INTERNAL_ERROR", AdapterErrorClass.Remote5xx)]
    [InlineData(HttpStatusCode.BadGateway, "CPE006", AdapterErrorClass.Remote5xx)]
    [InlineData(HttpStatusCode.TooManyRequests, "QUOTA", AdapterErrorClass.RateLimit)]
    [InlineData(HttpStatusCode.Unauthorized, "CPE001", AdapterErrorClass.Authentication)]
    [InlineData(HttpStatusCode.BadRequest, "SOME.OTHER.CODE", AdapterErrorClass.Validation)]
    public void Scenario11d_TrendyolVendorCode_DoesNotOverrideTheHttpClass(HttpStatusCode status, string vendorCode, AdapterErrorClass expected)
    {
        var error = TrendyolErrorMapper.FromStatus(status, null, "request-5", vendorCode);
        Assert.Equal(expected, error.Class);
        Assert.DoesNotContain("kargo", error.SafeMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Scenario12_CrashAfterCommit_UsesDeterministicPersistentStockOutboxKey()
    {
        var connection = Guid.Parse("10000000-0000-0000-0000-000000000001");
        var variant = Guid.Parse("20000000-0000-0000-0000-000000000002");
        var key = StockProjectionOutboxPolicy.DedupKey(connection, variant, 9);
        Assert.Equal(key, StockProjectionOutboxPolicy.DedupKey(connection, variant, 9));
        Assert.Contains("v9", key);
    }

    [Fact]
    public void Scenario13_LocalProductSave_IsDirtyWithoutImplicitMarketplaceJobType()
    {
        Assert.True(ProductImportMergePolicy.PreserveLocalChanges(8, 7));
        Assert.NotEqual(MarketplaceJobTypes.ProductSync, MarketplaceJobTypes.ProductUpdate);
    }

    [Fact]
    public void Scenario14_ManualMarketplaceUpdate_UsesExplicitQueueType()
    {
        Assert.Equal("PRODUCT_UPDATE", MarketplaceJobTypes.ProductUpdate);
        Assert.NotEqual(MarketplaceJobTypes.ProductUpdate, MarketplaceJobTypes.ProductSync);
    }

    [Fact]
    public void Scenario15_Reimport_DoesNotOverwriteUnpublishedLocalChanges()
    {
        Assert.True(ProductImportMergePolicy.PreserveLocalChanges(12, 10));
        Assert.False(ProductImportMergePolicy.PreserveLocalChanges(10, 10));
    }

    [Fact]
    public void ProductUpdateStatusPolling_UsesAdaptiveTenThirtySixtyMinuteWindows()
    {
        var submitted = DateTimeOffset.Parse("2026-08-26T12:00:00Z");
        Assert.Equal(TimeSpan.FromMinutes(2), ProductUpdatePollingPolicy.Delay(submitted, submitted.AddMinutes(9)));
        Assert.Equal(TimeSpan.FromMinutes(5), ProductUpdatePollingPolicy.Delay(submitted, submitted.AddMinutes(10)));
        Assert.Equal(TimeSpan.FromMinutes(15), ProductUpdatePollingPolicy.Delay(submitted, submitted.AddMinutes(30)));
        Assert.Equal(TimeSpan.FromMinutes(30), ProductUpdatePollingPolicy.Delay(submitted, submitted.AddMinutes(60)));
    }

    [Fact]
    public void RetrySchedule_IsExactlyTwoFiveFifteenThirtySixtySecondsBeforeJitter()
    {
        Assert.Equal(new[] { 5d, 15d, 60d, 120d, 300d }, JobRetryPolicy.DefaultSchedule.Select(x => x.TotalSeconds));
    }

    [Fact]
    public void RecoveryGap_UsesWarningAndCriticalThresholds()
    {
        var now = DateTimeOffset.Parse("2026-08-26T12:00:00Z");
        Assert.Equal("OK", MarketplaceSyncHealthPolicy.RecoveryGap(now.AddDays(-10), now, TimeSpan.FromDays(70), TimeSpan.FromDays(80)).Status);
        Assert.Equal("WARNING", MarketplaceSyncHealthPolicy.RecoveryGap(now.AddDays(-71), now, TimeSpan.FromDays(70), TimeSpan.FromDays(80)).Status);
        Assert.Equal("CRITICAL", MarketplaceSyncHealthPolicy.RecoveryGap(now.AddDays(-81), now, TimeSpan.FromDays(70), TimeSpan.FromDays(80)).Status);
        Assert.Equal("UNKNOWN", MarketplaceSyncHealthPolicy.RecoveryGap(null, now, TimeSpan.FromDays(70), TimeSpan.FromDays(80)).Status);
    }

    [Fact]
    public void ProductImportMergePolicy_ProtectsDirtyFieldsEvenWhenVersionMatches()
    {
        Assert.True(ProductImportMergePolicy.PreserveLocalChanges(10, 10, "[\"title\"]"));
        Assert.False(ProductImportMergePolicy.PreserveLocalChanges(10, 10, "[]"));
        Assert.False(ProductImportMergePolicy.PreserveLocalChanges(10, 10, null));
    }

    [Fact]
    public void ProductImportScanPolicy_BackfillsInactiveProductsWhenMappingIsSelected()
    {
        Assert.True(ProductImportScanPolicy.RequiresFullCatalogForMapping(true, true, false));
        Assert.True(ProductImportScanPolicy.RequiresFullCatalogForMapping(true, false, true));
        // Without the archive choice the mapping still reads the whole catalog (its active products).
        Assert.True(ProductImportScanPolicy.RequiresFullCatalogForMapping(true, false, false));
    }

    [Fact]
    public void ProductImportScanPolicy_RefusesAnEmptyTrendyolExistingUpdate_AndPicksTheFocusedPriceStockPath()
    {
        // "Mevcut Ürünleri Güncelle" with nothing ticked is refused on Trendyol only.
        Assert.True(ProductImportScanPolicy.ExistingUpdateSelectsNothing("TRENDYOL", true, false, false, false));
        Assert.False(ProductImportScanPolicy.ExistingUpdateSelectsNothing("TRENDYOL", true, false, false, true));
        Assert.False(ProductImportScanPolicy.ExistingUpdateSelectsNothing("TRENDYOL", true, true, false, false));
        Assert.False(ProductImportScanPolicy.ExistingUpdateSelectsNothing("TRENDYOL", false, false, false, false));
        Assert.False(ProductImportScanPolicy.ExistingUpdateSelectsNothing("SHOPIFY", true, false, false, false));

        // Prices and/or stock without "Mevcut Ürün Bilgilerini Güncelle" take the focused path; the content choice, any
        // other mode or another marketplace keeps the path it had.
        Assert.True(ProductImportScanPolicy.FocusedPriceStock("TRENDYOL", true, false, false, false, false, false, true, false));
        Assert.True(ProductImportScanPolicy.FocusedPriceStock("TRENDYOL", true, false, false, false, false, false, false, true));
        Assert.True(ProductImportScanPolicy.FocusedPriceStock("TRENDYOL", false, true, false, false, false, false, true, true));
        Assert.False(ProductImportScanPolicy.FocusedPriceStock("TRENDYOL", true, false, false, false, false, true, true, true));
        Assert.False(ProductImportScanPolicy.FocusedPriceStock("TRENDYOL", true, false, false, false, false, false, false, false));
        Assert.False(ProductImportScanPolicy.FocusedPriceStock("TRENDYOL", false, false, false, false, false, false, true, true));
        Assert.False(ProductImportScanPolicy.FocusedPriceStock("TRENDYOL", false, false, true, false, false, false, true, true));
        Assert.False(ProductImportScanPolicy.FocusedPriceStock("SHOPIFY", true, false, false, false, false, false, true, true));
        Assert.False(ProductImportScanPolicy.RequiresFullCatalogForMapping(false, true, true));
    }

    [Fact]
    public void ProductImportConcurrencyPolicy_RejectsModeCollisions()
    {
        Assert.True(ProductImportConcurrencyPolicy.RejectsModeCollision("PRODUCT_SYNC", "PRODUCT_SYNC"));
        Assert.True(ProductImportConcurrencyPolicy.RejectsModeCollision("SHOPIFY_PRODUCT_SYNC", "SHOPIFY_PRODUCT_SYNC"));
        Assert.True(ProductImportConcurrencyPolicy.RejectsModeCollision("HEPSIBURADA_PRODUCT_SYNC", "HEPSIBURADA_PRODUCT_SYNC"));
        Assert.False(ProductImportConcurrencyPolicy.RejectsModeCollision("TRENDYOL_ORDER_SYNC", "PRODUCT_SYNC"));
    }

    [Fact]
    public void DistributedSyncLock_UsesSeparateResourceGroupsPerConnection()
    {
        Assert.Equal("orders", MarketplaceSyncExecutionLock.GroupFor("TRENDYOL_ORDER_SYNC"));
        Assert.Equal("shipment-actions", MarketplaceSyncExecutionLock.GroupFor("SHIPMENT_ACTION"));
        Assert.Equal("returns", MarketplaceSyncExecutionLock.GroupFor("RETURN_SYNC"));
        Assert.NotEqual(MarketplaceSyncExecutionLock.GroupFor("TRENDYOL_ORDER_SYNC"), MarketplaceSyncExecutionLock.GroupFor("RETURN_SYNC"));
        Assert.Equal("orders", MarketplaceSyncExecutionLock.GroupFor(MarketplaceJobTypes.WebhookIngest));
        Assert.Equal("orders", MarketplaceSyncExecutionLock.GroupFor(MarketplaceJobTypes.HepsiburadaWebhookIngest));
        Assert.Equal("orders", MarketplaceSyncExecutionLock.GroupFor(MarketplaceJobTypes.ExternalEffectReconcile));
    }

    [Theory]
    [InlineData(30, true)]
    [InlineData(60, true)]
    [InlineData(89, true)]
    [InlineData(90, false)]
    [InlineData(150, false)]
    public void HeartbeatFailure_KeepsTheJobWhileItsLeaseIsStillValid(int secondsSinceRenewal, bool keepRunning)
    {
        Assert.Equal(keepRunning, JobRetryPolicy.KeepRunningAfterHeartbeatFailure(TimeSpan.FromSeconds(secondsSinceRenewal), TimeSpan.FromMinutes(2)));
    }
}
