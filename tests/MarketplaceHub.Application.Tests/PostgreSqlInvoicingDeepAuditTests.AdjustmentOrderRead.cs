using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// 16 Dec 2026: what an order read that shows no invoice does to an issued invoice whose sale ended. The link of an order cancelled or
// returned in full is never sent again and the invoice keeps saying what it waits for; that of a partial return still is
// (owner's rules of 5 Nov 2026). The order reads, the invoice scan and the queued delivery jobs run as they do live.
public sealed partial class PostgreSqlInvoicingDeepAuditTests
{
    private const string AdjustmentCode = InvoiceAdjustmentTracking.AdjustmentRequiredCode;

    // The last case: the e-Arşiv cancellation the owner asked for was refused; the order is returned in full all the same.
    [PostgreSqlTheory]
    [InlineData("cancelled", InvoiceStatus.AdjustmentRequired, AdjustmentCode)]
    [InlineData("returned", InvoiceStatus.AdjustmentRequired, AdjustmentCode)]
    [InlineData("returned", InvoiceStatus.CancellationRejected, "EFATURAM_REQUEST_REJECTED")]
    public async Task AnOrderReadWithoutTheInvoice_LeavesAnInvoiceThatWaitsForItsAdjustment(string ended, InvoiceStatus status, string code)
    {
        var refused = status == InvoiceStatus.CancellationRejected;
        var seed = NewDeliveredSeed($"adjust-{ended}-{(int)status}", refused ? status : InvoiceStatus.Completed);
        if (refused) seed.Invoice.LastErrorCode = code;
        // The panel's own cancelled order: its package is cancelled too (a delivered one refuses the read's "Cancelled" and goes to review).
        if (ended == "cancelled") (seed.Order.DerivedStatus, seed.Package.Status, seed.Package.RawStatus) = ("CANCELLED", ShipmentPackageStatus.Cancelled, "Cancelled");
        var delivered = await SeedDeliveredOrderAsync(seed, returnedA: ended == "returned", returnedB: ended == "returned");
        try
        {
            await ScanAsync(seed);
            Assert.Equal((status, code), await InvoiceStateAsync(seed));

            await ReadOrderAsync(seed, ended == "cancelled" ? "Cancelled" : "Delivered");
            var afterRead = await InvoiceStateAsync(seed);
            var sent = await RunQueuedDeliveriesAsync(seed);

            Assert.Equal((0, (status, code), (status, code)), (sent, afterRead, await InvoiceStateAsync(seed)));
            await AssertTheReadIsRecordedAndNothingIsSentAgainAsync(seed, delivered.Id);
            await using var db = fixture.CreateContext();
            // No other bell entry than the adjustment's: the read raised no "Fatura İletilemedi" beside it.
            Assert.Equal(refused ? [] : ["Fatura Düzeltme Gerekli"], await db.PanelNotifications.Where(row => row.TenantId == seed.Tenant.Id).Select(row => row.Title).ToArrayAsync());
        }
        finally
        {
            await DeleteReadTenantAsync(seed);
        }
    }

    // The return was approved after the last invoice scan (it runs every half hour): the invoice still reads Completed.
    [PostgreSqlFact]
    public async Task AnOrderReadWithoutTheInvoice_DoesNotSendAFullyReturnedOrdersLinkBeforeTheScanFlaggedIt()
    {
        var seed = NewDeliveredSeed("adjust-before-scan", InvoiceStatus.Completed);
        var delivered = await SeedDeliveredOrderAsync(seed, returnedA: true, returnedB: true);
        try
        {
            await ReadOrderAsync(seed, "Delivered");
            Assert.Equal(0, await RunQueuedDeliveriesAsync(seed));
            await AssertTheReadIsRecordedAndNothingIsSentAgainAsync(seed, delivered.Id);

            await ScanAsync(seed);
            Assert.Equal((InvoiceStatus.AdjustmentRequired, AdjustmentCode), await InvoiceStateAsync(seed));
        }
        finally
        {
            await DeleteReadTenantAsync(seed);
        }
    }

    // One read brings both: the package came back and holds no invoice.
    [PostgreSqlFact]
    public async Task AnOrderReadThatBringsTheReturnAndNoInvoice_SendsNoLink()
    {
        var seed = NewDeliveredSeed("adjust-same-read", InvoiceStatus.Completed);
        await SeedDeliveredOrderAsync(seed, returnedA: false, returnedB: false);
        try
        {
            await ReadOrderAsync(seed, "Returned");
            await using (var db = fixture.CreateContext())
                Assert.Equal("RETURNED", (await db.Orders.AsNoTracking().SingleAsync(order => order.Id == seed.Order.Id)).DerivedStatus);
            Assert.Equal(0, await RunQueuedDeliveriesAsync(seed));

            await ScanAsync(seed);
            Assert.Equal((InvoiceStatus.AdjustmentRequired, AdjustmentCode), await InvoiceStateAsync(seed));
        }
        finally
        {
            await DeleteReadTenantAsync(seed);
        }
    }

    // A partial return: the link is sent again and the returned goods' "İade Belgesi Gerekli" stays. An invoice that waits for its
    // adjustment although the order still sells part of it (flagged before 5 Nov 2026, or a return that shrank since) is sent too.
    [PostgreSqlTheory]
    [InlineData(InvoiceStatus.Completed)]
    [InlineData(InvoiceStatus.AdjustmentRequired)]
    public async Task AnOrderReadWithoutTheInvoice_SendsAPartlyReturnedOrdersLinkAgainAndKeepsItsReturnNote(InvoiceStatus status)
    {
        var seed = NewDeliveredSeed($"adjust-partial-{(int)status}", status);
        if (status == InvoiceStatus.AdjustmentRequired) seed.Invoice.LastErrorCode = AdjustmentCode;
        await SeedDeliveredOrderAsync(seed, returnedA: true, returnedB: false);
        try
        {
            await ScanAsync(seed);

            await ReadOrderAsync(seed, "Delivered");
            Assert.Equal(1, await RunQueuedDeliveriesAsync(seed));
            Assert.Equal((InvoiceStatus.Completed, null), await InvoiceStateAsync(seed));

            await ScanAsync(seed);
            Assert.Equal((InvoiceStatus.Completed, null), await InvoiceStateAsync(seed));
            await using var db = fixture.CreateContext();
            var notes = await InvoiceAdjustmentTracking.ReturnDocumentNotesAsync(db, seed.Tenant.Id, [seed.Invoice.Id], CancellationToken.None);
            Assert.Contains("line-A", notes[seed.Invoice.Id], StringComparison.Ordinal);
        }
        finally
        {
            await DeleteReadTenantAsync(seed);
        }
    }

    // E-Faturam 105: the buyer rejected the delivered commercial invoice. It is no valid invoice any more; its link is not sent again
    // and the row keeps saying "Alıcı Reddetti".
    [PostgreSqlFact]
    public async Task AnOrderReadWithoutTheInvoice_LeavesARefusedInvoiceRefused()
    {
        var seed = NewDeliveredSeed("adjust-refused", InvoiceStatus.Rejected);
        seed.Invoice.LastErrorCode = InvoiceProblemNoticePolicy.BuyerRejectedCode;
        var delivered = await SeedDeliveredOrderAsync(seed, returnedA: false, returnedB: false);
        try
        {
            await ReadOrderAsync(seed, "Delivered");
            var afterRead = await InvoiceStateAsync(seed);
            var sent = await RunQueuedDeliveriesAsync(seed);

            Assert.Equal((0, (InvoiceStatus.Rejected, InvoiceProblemNoticePolicy.BuyerRejectedCode), (InvoiceStatus.Rejected, InvoiceProblemNoticePolicy.BuyerRejectedCode)), (sent, afterRead, await InvoiceStateAsync(seed)));
            await AssertTheReadIsRecordedAndNothingIsSentAgainAsync(seed, delivered.Id);
        }
        finally
        {
            await DeleteReadTenantAsync(seed);
        }
    }

    // A delivered invoice of two lines (A: one unit, B: two), and the approved return of the named ones.
    private async Task<MarketplaceDeliveryState> SeedDeliveredOrderAsync(Seed seed, bool returnedA, bool returnedB)
    {
        var lines = new[] { (Line: NewOrderLine(seed, "A", 40m), Returned: returnedA), (Line: NewOrderLine(seed, "B", 40m), Returned: returnedB) };
        var delivered = NewDeliveryState(seed, "CONFIRMED");
        delivered.InvoiceLink = DeliveredLink(seed);
        await SeedAsync(seed, db =>
        {
            AddDelivered(db, seed, delivered);
            db.OrderLines.AddRange(lines.Select(item => item.Line));
            db.InvoiceLines.AddRange(lines.Select((item, index) => NewInvoiceLine(seed, item.Line, index + 1)));
            if (lines.Any(item => item.Returned)) AddApprovedReturn(db, seed, [.. lines.Where(item => item.Returned).Select(item => (item.Line, item.Line.OrderedQuantity))]);
        });
        return delivered;
    }

    private void AddApprovedReturn(AppDbContext db, Seed seed, params (OrderLine Line, decimal Quantity)[] units)
    {
        var claim = new ReturnClaim { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ConnectionId = seed.Marketplace.Id, OrderId = seed.Order.Id, ExternalClaimId = $"claim-{Guid.NewGuid():N}", Status = ReturnClaimStatus.Approved, RawStatus = "Accepted", LastRemoteModifiedAt = fixture.Now, CreatedAt = fixture.Now, UpdatedAt = fixture.Now };
        db.ReturnClaims.Add(claim);
        db.ReturnLines.AddRange(units.Select(item => new ReturnLine { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, ClaimId = claim.Id, OrderLineId = item.Line.Id, ExternalLineId = item.Line.ExternalLineId, Quantity = item.Quantity, RawStatus = "Accepted" }));
    }

    // The order as the marketplace answers it once the package holds no invoice, read and saved as an order job does (alone, or as a
    // page of orders). worker: what the worker does as soon as the read queues a delivery.
    private async Task ReadOrderAsync(Seed seed, string packageStatus, bool page = false, Func<Task>? worker = null)
    {
        var remote = RemoteWithoutTheInvoice(seed, packageStatus);
        await using var db = fixture.CreateContext();
        IInvoicingBillingService billing = NewBillingService(db, OpenWrites);
        if (worker is not null) billing = WorkerTakesTheDeliveryAtOnce.Over(billing, worker);
        var service = new OrderIngestionService(db, new IssueRecorder(db), new SyncCursorStore(db), fixture.TimeProvider, billing, new JobRunContext());
        if (page) await service.UpsertOrders(seed.Tenant.Id, seed.Marketplace.Id, [remote], CancellationToken.None);
        else Assert.True(await service.UpsertOrder(seed.Tenant.Id, seed.Marketplace.Id, remote, CancellationToken.None));
    }

    private RemoteOrder RemoteWithoutTheInvoice(Seed seed, string packageStatus)
    {
        var readAt = fixture.TimeProvider.GetUtcNow();
        var cancelled = packageStatus == "Cancelled";
        var returned = packageStatus == "Returned";
        (string Id, decimal Quantity)[] lines = [("A", 1m), ("B", 2m)];
        return new RemoteOrder(seed.Order.ExternalOrderId, seed.Order.OrderNumber, seed.Order.OrderedAt, readAt, "TRY", 120m, 0m, 120m, "{}", "{}", "{}",
            [.. lines.Select(line => new RemoteOrderLine(line.Id, $"SKU-{line.Id}", $"86800000000{line.Id}", $"line-{line.Id}", line.Quantity, 40m, 20m, packageStatus, """{"vatRate":20}""", CancelledQuantity: cancelled ? line.Quantity : 0m))],
            [new RemotePackage(seed.Package.ExternalPackageId!, null, packageStatus, readAt, "YKMP", null,
                [.. lines.Select(line => cancelled
                    ? new RemotePackageAllocation(line.Id, line.Quantity, line.Quantity, 0m, 0m, 0m)
                    : new RemotePackageAllocation(line.Id, line.Quantity, 0m, line.Quantity, line.Quantity, returned ? line.Quantity : 0m))],
                GrossAmount: 120m, NetAmount: 120m, Invoice: new RemotePackageInvoiceObservation("NotInvoiced", null, null, readAt))],
            "{}");
    }

    // The half-hourly invoice scan.
    private async Task ScanAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        Assert.True((await NewProcessor(db, null, OpenWrites).ProcessAsync(seed.Tenant.Id, null, InvoicingJobTypes.InvoiceDueScan, "{}", "adjust-scan", CancellationToken.None)).Succeeded);
    }

    // Runs the delivery jobs waiting for the invoice; how many links they sent.
    private async Task<int> RunQueuedDeliveriesAsync(Seed seed)
    {
        List<IntegrationJob> jobs;
        await using (var db = fixture.CreateContext())
            jobs = await db.IntegrationJobs.AsNoTracking().Where(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.MarketplaceDelivery && job.Status == JobStatus.Pending).ToListAsync();
        var marketplace = new AcceptingMarketplace(seed);
        foreach (var job in jobs)
        {
            await using var db = fixture.CreateContext();
            await NewProcessor(db, marketplace, OpenWrites).ProcessAsync(seed.Tenant.Id, job.ConnectionId, job.JobType, job.PayloadJson, job.CorrelationId, CancellationToken.None);
        }
        return marketplace.Sent;
    }

    // A package without an invoice that takes the link it is sent.
    private sealed class AcceptingMarketplace(Seed seed) : IInvoiceMarketplacePort
    {
        public int Sent { get; private set; }

        public Task<AdapterResult<InvoiceDeliveryResult>> DeliverAsync(AdapterContext context, InvoiceDeliveryCommand command, CancellationToken cancellationToken)
        {
            Sent++;
            return Task.FromResult(AdapterResult<InvoiceDeliveryResult>.Success(new(command.ExternalPackageId, "INVOICED", true, seed.Invoice.InvoiceNumber, DeliveredLink(seed))));
        }

        public Task<AdapterResult<InvoiceDeliveryStatus>> QueryDeliveryAsync(AdapterContext context, ExternalInvoiceDeliveryReference reference, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<InvoiceDeliveryStatus>.Success(new(reference.ExternalReference, "NOT_INVOICED", true)));
    }
}
