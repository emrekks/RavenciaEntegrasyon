using MarketplaceHub.Application;
using MarketplaceHub.Infrastructure.Jobs;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed class JobPriorityPolicyTests
{
    private const int HotLaneCeiling = 2;

    // A product's content (create, update) runs at 3 since 17 Dec 2026, behind every price and stock send; the "yazma" lane of
    // the dispatcher still takes it by its type (StockPricePublishingPolicyTests.AProductsContent_IsLeasedAfterThePriceSends_InTheWritesLane).
    [Theory]
    [InlineData(MarketplaceJobTypes.PriceInventorySync)]
    [InlineData(MarketplaceJobTypes.StockProjectionDispatch)]
    [InlineData(MarketplaceJobTypes.ShipmentAction)]
    [InlineData(MarketplaceJobTypes.CommonLabel)]
    [InlineData(MarketplaceJobTypes.OrderSync)]
    [InlineData(MarketplaceJobTypes.WebhookIngest)]
    public void InteractiveAndWriteJobsRunInTheHotLane(string jobType)
    {
        Assert.InRange(JobPriorityPolicy.For(jobType, userInitiated: true), 0, HotLaneCeiling);
        Assert.InRange(JobPriorityPolicy.For(jobType, userInitiated: false), 0, HotLaneCeiling);
    }

    [Theory]
    [InlineData(MarketplaceJobTypes.ProductSync)]
    [InlineData(MarketplaceJobTypes.CatalogStructureImport)]
    [InlineData(MarketplaceJobTypes.OrderRecoverySync)]
    [InlineData(MarketplaceJobTypes.OrderReconciliation)]
    [InlineData(MarketplaceJobTypes.ProductApprovalReconcile)]
    public void LongRunningJobsStayOutOfTheHotLane(string jobType)
    {
        Assert.True(JobPriorityPolicy.For(jobType, userInitiated: true) > HotLaneCeiling);
    }

    [Theory]
    [InlineData(MarketplaceJobTypes.HepsiburadaOrderRecoverySync)]
    [InlineData(MarketplaceJobTypes.HepsiburadaReturnSync)]
    public void ManualHepsiburadaReadsAreFasterThanScheduledOnes(string jobType)
    {
        Assert.Equal(JobPriorityPolicy.Interactive, JobPriorityPolicy.For(jobType, userInitiated: true));
        Assert.Equal(JobPriorityPolicy.Default, JobPriorityPolicy.For(jobType, userInitiated: false));
    }

    [Fact]
    public void InvoiceDueScanRunsInTheReconciliationLane()
    {
        Assert.Equal(JobPriorityPolicy.Reconciliation, JobPriorityPolicy.For(InvoicingJobTypes.InvoiceDueScan, userInitiated: false));
        Assert.Equal(JobPriorityPolicy.UserAction, JobPriorityPolicy.ForUser(InvoicingJobTypes.ManualOrderInvoiceDelivery));
    }

    [Fact]
    public void BulkUserWorkSharesTheUserLaneButIsLeasedAfterSingleActions()
    {
        // Lower runs first: a single click is leased before any queued bulk job, and bulk work never
        // falls into the initial-data-sync lane (-1).
        Assert.True(JobPriorityPolicy.UserAction < JobPriorityPolicy.BulkUserAction);
        Assert.True(JobPriorityPolicy.BulkUserAction < JobPriorityPolicy.InitialDataSync);
        Assert.Equal("user", WorkerLanes.LaneFor(InvoicingJobTypes.InvoiceSubmit, JobPriorityPolicy.UserAction));
        Assert.Equal("user", WorkerLanes.LaneFor(InvoicingJobTypes.InvoiceSubmit, JobPriorityPolicy.BulkUserAction));
        Assert.Equal("user", WorkerLanes.LaneFor(InvoicingJobTypes.MarketplaceDelivery, JobPriorityPolicy.BulkUserAction));
    }

    [Fact]
    public void ASingleInvoiceRequestKeepsTheUserPriorityAndABulkOneYields()
    {
        Assert.Equal(JobPriorityPolicy.UserAction, InvoiceJobCommands.InvoiceJobPriority(InvoicingJobTypes.InvoiceSubmit));
        Assert.Equal(JobPriorityPolicy.UserAction, InvoiceJobCommands.InvoiceJobPriority(InvoicingJobTypes.MarketplaceDelivery, bulk: false));
        Assert.Equal(JobPriorityPolicy.BulkUserAction, InvoiceJobCommands.InvoiceJobPriority(InvoicingJobTypes.InvoiceSubmit, bulk: true));
        Assert.Equal(JobPriorityPolicy.BulkUserAction, InvoiceJobCommands.InvoiceJobPriority(InvoicingJobTypes.MarketplaceDelivery, bulk: true));
        Assert.Equal(0, InvoiceJobCommands.InvoiceJobPriority(InvoicingJobTypes.InvoiceReconcile, bulk: true));
    }

    [Theory]
    [InlineData(JobPriorityPolicy.UserAction, JobPriorityPolicy.UserAction)]
    [InlineData(JobPriorityPolicy.BulkUserAction, JobPriorityPolicy.BulkUserAction)]
    [InlineData(null, JobPriorityPolicy.BulkUserAction)]
    public void AnInvoiceFollowUpKeepsThePaceOfItsSubmission(int? submitPriority, int expected)
    {
        Assert.Equal(expected, JobPriorityPolicy.ForFollowUp(submitPriority));
    }

    // Every job a user waits for runs in the user lane at -3 when he asks for it; any other job asked from the panel keeps the
    // priority of a requested run (a manual Hepsiburada recovery read is faster than the scheduled one).
    [Theory]
    [InlineData(MarketplaceJobTypes.ShipmentAction)]
    [InlineData(MarketplaceJobTypes.ReturnAction)]
    [InlineData(MarketplaceJobTypes.ReturnBulkAction)]
    [InlineData(MarketplaceJobTypes.CommonLabel)]
    [InlineData(MarketplaceJobTypes.PriceInventorySync)]
    [InlineData(MarketplaceJobTypes.OrderSync)]
    [InlineData(MarketplaceJobTypes.ShopifyOrderSync)]
    [InlineData(MarketplaceJobTypes.HepsiburadaOrderSync)]
    [InlineData(MarketplaceJobTypes.N11OrderSync)]
    [InlineData(MarketplaceJobTypes.PazaramaOrderSync)]
    [InlineData(MarketplaceJobTypes.PttAvmOrderSync)]
    [InlineData(InvoicingJobTypes.InvoiceSubmit)]
    [InlineData(InvoicingJobTypes.MarketplaceDelivery)]
    [InlineData(InvoicingJobTypes.ManualOrderInvoiceDelivery)]
    public void AJobTheUserWaitsFor_RunsInTheUserLane(string jobType)
    {
        Assert.True(JobPriorityPolicy.IsUserAction(jobType));
        Assert.Equal(JobPriorityPolicy.UserAction, JobPriorityPolicy.ForUser(jobType));
    }

    [Fact]
    public void AnyOtherJobAskedFromThePanel_KeepsTheRequestedRunsPriority()
    {
        Assert.False(JobPriorityPolicy.IsUserAction(MarketplaceJobTypes.HepsiburadaOrderRecoverySync));
        Assert.Equal(JobPriorityPolicy.Interactive, JobPriorityPolicy.ForUser(MarketplaceJobTypes.HepsiburadaOrderRecoverySync));
        Assert.Equal(JobPriorityPolicy.Catalog, JobPriorityPolicy.ForUser(MarketplaceJobTypes.ProductSync));
    }

    // Each job type's place in the queue (lower runs first).
    [Theory]
    [InlineData(MarketplaceJobTypes.ReturnSync, JobPriorityPolicy.Interactive)]
    [InlineData(MarketplaceJobTypes.ReturnStatusSync, JobPriorityPolicy.Interactive)]
    [InlineData(MarketplaceJobTypes.ReturnAction, JobPriorityPolicy.Interactive)]
    [InlineData(MarketplaceJobTypes.ReturnBulkAction, JobPriorityPolicy.Interactive)]
    [InlineData(MarketplaceJobTypes.OrderReconciliation, JobPriorityPolicy.Reconciliation)]
    [InlineData(MarketplaceJobTypes.ShopifyOrderReconciliation, JobPriorityPolicy.Reconciliation)]
    [InlineData(MarketplaceJobTypes.ReturnReconciliation, JobPriorityPolicy.Reconciliation)]
    [InlineData(MarketplaceJobTypes.StockReconciliation, JobPriorityPolicy.Reconciliation)]
    [InlineData(MarketplaceJobTypes.ProductArchive, JobPriorityPolicy.Reconciliation)]
    [InlineData(MarketplaceJobTypes.ProductApprovalReconcile, JobPriorityPolicy.Reconciliation)]
    [InlineData(MarketplaceJobTypes.TrendyolFinanceSync, JobPriorityPolicy.Reconciliation)]
    [InlineData(MarketplaceJobTypes.PazaramaFinanceSync, JobPriorityPolicy.Reconciliation)]
    [InlineData(MarketplaceJobTypes.N11SettlementSync, JobPriorityPolicy.Reconciliation)]
    [InlineData(MarketplaceJobTypes.HepsiburadaFinanceSync, JobPriorityPolicy.Reconciliation)]
    [InlineData(MarketplaceJobTypes.ProductSync, JobPriorityPolicy.Catalog)]
    [InlineData(MarketplaceJobTypes.ShopifyProductSync, JobPriorityPolicy.Catalog)]
    [InlineData(MarketplaceJobTypes.HepsiburadaProductSync, JobPriorityPolicy.Catalog)]
    [InlineData(MarketplaceJobTypes.ReferenceSync, JobPriorityPolicy.Catalog)]
    [InlineData(MarketplaceJobTypes.HepsiburadaReferenceSync, JobPriorityPolicy.Catalog)]
    [InlineData(MarketplaceJobTypes.N11ReferenceSync, JobPriorityPolicy.Catalog)]
    [InlineData(MarketplaceJobTypes.PazaramaReferenceSync, JobPriorityPolicy.Catalog)]
    [InlineData(MarketplaceJobTypes.PttAvmReferenceSync, JobPriorityPolicy.Catalog)]
    [InlineData(MarketplaceJobTypes.CatalogStructureImport, JobPriorityPolicy.Catalog)]
    [InlineData(MarketplaceJobTypes.OrderRecoverySync, JobPriorityPolicy.Recovery)]
    [InlineData(MarketplaceJobTypes.ShopifyOrderRecoverySync, JobPriorityPolicy.Recovery)]
    [InlineData(MarketplaceJobTypes.ListingVerify, JobPriorityPolicy.Recovery)]
    [InlineData(MarketplaceJobTypes.ListingLookup, JobPriorityPolicy.Recovery)]
    public void EachJobTypeHasItsPlaceInTheQueue(string jobType, int expected) =>
        Assert.Equal(expected, JobPriorityPolicy.For(jobType, userInitiated: false));

    // A price edit's or an increase's dispatch or send that waited PriceSendAging (15 minutes) is leased as another decrease; a
    // younger one, another job type at the same priority and a decrease or a sale keep their own rank.
    [Fact]
    public void APriceSendThatWaitedFifteenMinutes_IsLeasedAsADecrease()
    {
        var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        var price = JobPriorityPolicy.ForStockSend(StockSendTier.PriceOrIncrease);
        var decrease = JobPriorityPolicy.ForStockSend(StockSendTier.Decrease);

        Assert.Equal(decrease, JobPriorityPolicy.LeaseRank(MarketplaceJobTypes.PriceInventorySync, price, now.AddMinutes(-15), now));
        Assert.Equal(decrease, JobPriorityPolicy.LeaseRank(MarketplaceJobTypes.StockProjectionDispatch, price, now.AddHours(-2), now));
        Assert.Equal(price, JobPriorityPolicy.LeaseRank(MarketplaceJobTypes.PriceInventorySync, price, now.AddMinutes(-15).AddSeconds(1), now));
        Assert.Equal(price, JobPriorityPolicy.LeaseRank(MarketplaceJobTypes.ReturnAction, price, now.AddHours(-2), now));
        Assert.Equal(JobPriorityPolicy.Realtime, JobPriorityPolicy.LeaseRank(MarketplaceJobTypes.PriceInventorySync, JobPriorityPolicy.Realtime, now.AddHours(-2), now));
        Assert.Equal(JobPriorityPolicy.UserAction, JobPriorityPolicy.LeaseRank(MarketplaceJobTypes.PriceInventorySync, JobPriorityPolicy.UserAction, now.AddHours(-2), now));
    }
}
