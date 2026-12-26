using System.Reflection;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// 16 Dec 2026, after an independent review of AdjustmentOrderRead.cs: the link that was held back because the whole order came back, once
// the return is taken back; a delivery job that runs while its order read is still being stored; and an invoice of the units that were
// left after an earlier return.
public sealed partial class PostgreSqlInvoicingDeepAuditTests
{
    // The marketplace dropped the invoice while its order was returned in full; then the return is rejected, or withdrawn (the panel
    // deletes such a claim). The invoice is valid again: its link goes out once, also long after it was issued, and nothing follows.
    [PostgreSqlTheory]
    [InlineData("rejected", InvoiceStatus.AdjustmentRequired, true)]
    [InlineData("rejected", InvoiceStatus.AdjustmentRequired, false)]
    [InlineData("withdrawn", InvoiceStatus.AdjustmentRequired, false)]
    [InlineData("rejected", InvoiceStatus.CancellationRejected, false)]
    public async Task AReturnTakenBack_SendsTheWithheldLinkOnce(string takenBack, InvoiceStatus withheld, bool readFirst)
    {
        var seed = NewDeliveredSeed($"back-{takenBack}-{(int)withheld}-{readFirst}", withheld == InvoiceStatus.CancellationRejected ? withheld : InvoiceStatus.Completed);
        if (withheld == InvoiceStatus.CancellationRejected) seed.Invoice.LastErrorCode = "EFATURAM_REQUEST_REJECTED";
        seed.Invoice.IssuedAt = fixture.Now.AddDays(-20);
        await SeedDeliveredOrderAsync(seed, returnedA: true, returnedB: true);
        try
        {
            await ScanAsync(seed);
            await ReadOrderAsync(seed, "Delivered");
            Assert.Equal((0, withheld), (await RunQueuedDeliveriesAsync(seed), (await InvoiceStateAsync(seed)).Status));

            await TakeReturnBackAsync(seed, takenBack);
            if (readFirst) await ReadOrderAsync(seed, "Delivered");
            await ScanAsync(seed);
            // What runs before the worker takes the job adds nothing.
            await ReadOrderAsync(seed, "Delivered");
            await ScanAsync(seed);
            Assert.Equal(1, await RunQueuedDeliveriesAsync(seed));
            await EndDeliveryJobsAsync(seed);

            Assert.Equal((InvoiceStatus.Completed, null), await InvoiceStateAsync(seed));
            await ScanAsync(seed);
            Assert.Equal((0, (InvoiceStatus.Completed, (string?)null)), (await RunQueuedDeliveriesAsync(seed), await InvoiceStateAsync(seed)));
            await using var db = fixture.CreateContext();
            Assert.Equal(1, await db.IntegrationJobs.CountAsync(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.MarketplaceDelivery));
            Assert.Equal(0, await OpenIssuesAsync(seed));
            Assert.Equal(withheld == InvoiceStatus.CancellationRejected ? [] : ["SUCCESS"],
                await db.PanelNotifications.Where(row => row.TenantId == seed.Tenant.Id).Select(row => row.Severity).ToArrayAsync());
        }
        finally
        {
            await DeleteReadTenantAsync(seed);
        }
    }

    // The marketplace never dropped the link, or the delivery had not ended: the invoice goes back to what its delivery says, nothing is sent.
    [PostgreSqlTheory]
    [InlineData("CONFIRMED", null, InvoiceStatus.Completed)]
    [InlineData("SUBMITTED", null, InvoiceStatus.MarketplacePending)]
    [InlineData("FAILED", "TRENDYOL_VALIDATION_FAILED", InvoiceStatus.MarketplaceFailed)]
    [InlineData(null, null, InvoiceStatus.Accepted)]
    public async Task AReturnTakenBack_PutsTheInvoiceBackWhereItsDeliveryStands(string? delivery, string? code, InvoiceStatus expected)
    {
        var seed = NewDeliveredSeed($"back-state-{delivery ?? "none"}", InvoiceStatus.AdjustmentRequired);
        seed.Invoice.LastErrorCode = AdjustmentCode;
        seed.Invoice.IssuedAt = fixture.Now.AddDays(-20);
        var state = await SeedDeliveredOrderAsync(seed, returnedA: true, returnedB: true);
        try
        {
            await using (var db = fixture.CreateContext())
            {
                if (delivery is null) await db.MarketplaceDeliveryStates.Where(row => row.Id == state.Id).ExecuteDeleteAsync();
                else await db.MarketplaceDeliveryStates.Where(row => row.Id == state.Id).ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, delivery).SetProperty(row => row.ErrorCode, code));
            }
            // While the return stands the invoice keeps waiting for its adjustment.
            await ScanAsync(seed);
            Assert.Equal((InvoiceStatus.AdjustmentRequired, AdjustmentCode), await InvoiceStateAsync(seed));

            await TakeReturnBackAsync(seed, "rejected");
            await ScanAsync(seed);
            Assert.Equal((expected, code), await InvoiceStateAsync(seed));
            Assert.Equal(0, await RunQueuedDeliveriesAsync(seed));
        }
        finally
        {
            await DeleteReadTenantAsync(seed);
        }
    }

    // What the panel does not take back by itself: an invoice in the owner's review keeps its status and only loses the notice that asked for its
    // cancellation; an invoice with a line that names no order line, or of an order whose own state is in review, cannot be measured.
    [PostgreSqlTheory]
    [InlineData(InvoiceStatus.ManualReview, "rejected", "")]
    [InlineData(InvoiceStatus.ManualReview, "withdrawn", "")]
    [InlineData(InvoiceStatus.AdjustmentRequired, "rejected", "line")]
    [InlineData(InvoiceStatus.AdjustmentRequired, "rejected", "order")]
    public async Task AReturnTakenBack_LeavesTheOwnersAndTheUnmeasurableInvoice(InvoiceStatus status, string takenBack, string unmeasurable)
    {
        var seed = NewDeliveredSeed($"back-left-{(int)status}-{takenBack}-{unmeasurable}", status);
        if (unmeasurable == "order") (seed.Order.DerivedStatus, seed.Package.Status) = ("MANUAL_REVIEW", ShipmentPackageStatus.ManualReview);
        seed.Invoice.LastErrorCode = status == InvoiceStatus.ManualReview ? "PLATFORM_INVOICE_ALREADY_PRESENT" : AdjustmentCode;
        var before = (status, (string?)seed.Invoice.LastErrorCode);
        await SeedDeliveredOrderAsync(seed, returnedA: true, returnedB: true);
        try
        {
            if (unmeasurable == "line")
                await using (var db = fixture.CreateContext())
                    await db.InvoiceLines.Where(line => line.TenantId == seed.Tenant.Id && line.LineSequence == 2).ExecuteUpdateAsync(set => set.SetProperty(line => line.OrderLineId, (Guid?)null));
            await ScanAsync(seed);
            // L06-1: the waiting invoice whose returns are all known gets the record it lacks; it stays open while the invoice waits.
            Assert.Equal(status == InvoiceStatus.ManualReview || unmeasurable == "order" ? 1 : 0, await OpenIssuesAsync(seed));

            await TakeReturnBackAsync(seed, takenBack);
            await ScanAsync(seed);
            Assert.Equal((unmeasurable == "order" ? 1 : 0, before), (await OpenIssuesAsync(seed), await InvoiceStateAsync(seed)));
            Assert.Equal(0, await RunQueuedDeliveriesAsync(seed));
        }
        finally
        {
            await DeleteReadTenantAsync(seed);
        }
    }

    // The worker takes a queued delivery at once, before the read that queued it has ended. A read that brings the return with "no invoice"
    // sends nothing; one that brings only "no invoice" sends the link, and the read itself is stored either way.
    [PostgreSqlTheory]
    [InlineData("Returned", false, 0)]
    [InlineData("Returned", true, 0)]
    [InlineData("Delivered", false, 1)]
    [InlineData("Delivered", true, 1)]
    public async Task ADeliveryJobThatRunsDuringItsOrderRead_SeesWhatTheReadBrought(string packageStatus, bool page, int sends)
    {
        var seed = NewDeliveredSeed($"during-{packageStatus}-{page}", InvoiceStatus.Completed);
        await SeedDeliveredOrderAsync(seed, returnedA: false, returnedB: false);
        try
        {
            var sent = 0;
            await ReadOrderAsync(seed, packageStatus, page, async () => sent += await RunQueuedDeliveriesAsync(seed));
            Assert.Equal(sends, sent);

            await using (var db = fixture.CreateContext())
                Assert.Equal(packageStatus.ToUpperInvariant(), (await db.Orders.AsNoTracking().SingleAsync(order => order.Id == seed.Order.Id)).DerivedStatus);
            await ScanAsync(seed);
            Assert.Equal(sends == 0 ? (InvoiceStatus.AdjustmentRequired, AdjustmentCode) : (InvoiceStatus.Completed, null), await InvoiceStateAsync(seed));
        }
        finally
        {
            await DeleteReadTenantAsync(seed);
        }
    }

    // Hepsiburada's order check looks at the packages' invoices first and stores the order, with its return, right after: the same holds.
    [PostgreSqlTheory]
    [InlineData("Returned", 0)]
    [InlineData("Delivered", 1)]
    public async Task ADeliveryJobThatRunsDuringTheHepsiburadaOrderCheck_SeesWhatTheReadBrought(string packageStatus, int sends)
    {
        var seed = NewDeliveredSeed($"during-hb-{packageStatus}", InvoiceStatus.Completed, "HEPSIBURADA");
        // Read last before the day the check leaves an invoiced package alone.
        seed.Package.MarketplaceInvoiceObservedAt = fixture.Now.AddDays(-2);
        await SeedDeliveredOrderAsync(seed, returnedA: false, returnedB: false);
        try
        {
            var sent = 0;
            await using (var db = fixture.CreateContext())
            {
                var orders = Answering<IOrderPort>(nameof(IOrderPort.GetAsync), () => Task.FromResult(AdapterResult<RemoteOrder>.Success(RemoteWithoutTheInvoice(seed, packageStatus))));
                var missing = Answering<IHepsiburadaInvoiceStatusPort>(nameof(IHepsiburadaInvoiceStatusPort.ListMissingInvoicePackagesAsync),
                    () => Task.FromResult(AdapterResult<AdapterPageResult<RemoteMissingInvoicePackage>>.Success(new([], null, false, 0))));
                var processor = new MarketplaceJobProcessor(db, null!, null!, null!, null!, orders, missing, null!, null!, null!, null!,
                    new ConfigurationBuilder().Build(), fixture.TimeProvider, WorkerTakesTheDeliveryAtOnce.Over(NewBillingService(db, OpenWrites), async () => sent += await RunQueuedDeliveriesAsync(seed)));
                var result = await processor.ProcessAsync(seed.Tenant.Id, seed.Marketplace.Id, MarketplaceJobTypes.HepsiburadaOrderInvoiceReconciliation, "{}", "during-hb", CancellationToken.None);
                Assert.True(result.Succeeded, $"{result.ErrorCode}: {result.ErrorSummary}");
            }

            Assert.Equal(sends, sent);
            await ScanAsync(seed);
            Assert.Equal(sends == 0 ? (InvoiceStatus.AdjustmentRequired, AdjustmentCode) : (InvoiceStatus.Completed, null), await InvoiceStateAsync(seed));
        }
        finally
        {
            await using (var db = fixture.CreateContext())
                await db.SyncCursors.Where(row => row.TenantId == seed.Tenant.Id).ExecuteDeleteAsync();
            await DeleteReadTenantAsync(seed);
        }
    }

    // Two units ordered, one came back before the invoice: the invoice holds the one that was kept and is valid. Only that one's return
    // ends it.
    [PostgreSqlFact]
    public async Task AnInvoiceOfTheUnitsLeftAfterAnEarlierReturn_IsNotCalledReturned()
    {
        var seed = NewDeliveredSeed("earlier-return", InvoiceStatus.Completed);
        var line = NewOrderLine(seed, "B", 40m);
        var invoiceLine = NewInvoiceLine(seed, line, 1);
        invoiceLine.Quantity = 1m;
        var delivered = NewDeliveryState(seed, "CONFIRMED");
        delivered.InvoiceLink = DeliveredLink(seed);
        await SeedAsync(seed, db =>
        {
            AddDelivered(db, seed, delivered);
            db.OrderLines.Add(line);
            db.InvoiceLines.Add(invoiceLine);
            AddApprovedReturn(db, seed, (line, 1m));
        });
        try
        {
            await ScanAsync(seed);
            Assert.Equal((InvoiceStatus.Completed, null), await InvoiceStateAsync(seed));
            await using (var db = fixture.CreateContext())
                Assert.Equal(0, await db.OperationalIssues.CountAsync(issue => issue.TenantId == seed.Tenant.Id));
            await ReadOrderWithoutTheInvoiceAsync(seed, "B", 2m);
            Assert.Equal((1, (InvoiceStatus.Completed, (string?)null)), (await RunQueuedDeliveriesAsync(seed), await InvoiceStateAsync(seed)));

            await using (var db = fixture.CreateContext())
            {
                AddApprovedReturn(db, seed, (line, 1m));
                await db.SaveChangesAsync();
            }
            await ScanAsync(seed);
            Assert.Equal((InvoiceStatus.AdjustmentRequired, AdjustmentCode), await InvoiceStateAsync(seed));
        }
        finally
        {
            await DeleteReadTenantAsync(seed);
        }
    }

    // The same beside another product: the earlier return is not on the note, the later one is; a note the old measure left open closes.
    [PostgreSqlFact]
    public async Task AnEarlierReturnOfOneProduct_IsNotOnTheReturnNote()
    {
        var seed = NewDeliveredSeed("earlier-return-note", InvoiceStatus.Completed);
        var (lineA, lineB) = (NewOrderLine(seed, "A", 40m), NewOrderLine(seed, "B", 40m));
        var invoiceLineB = NewInvoiceLine(seed, lineB, 2);
        invoiceLineB.Quantity = 1m;
        await SeedAsync(seed, db =>
        {
            AddDelivered(db, seed, NewDeliveryState(seed, "CONFIRMED"));
            db.OrderLines.AddRange(lineA, lineB);
            db.InvoiceLines.AddRange(NewInvoiceLine(seed, lineA, 1), invoiceLineB);
            AddApprovedReturn(db, seed, (lineB, 1m));
            db.OperationalIssues.Add(new OperationalIssue
            {
                Id = Guid.CreateVersion7(),
                TenantId = seed.Tenant.Id,
                DedupeKey = InvoiceAdjustmentTracking.ReturnDocumentIssueKey(seed.Invoice.Id),
                Code = InvoiceReturnAdjustmentPolicy.ReturnDocumentRequiredCode,
                Summary = "1 ürünün iadesi kabul edildi (line-B).",
                Status = IssueStatus.Open,
                FirstSeenAt = fixture.Now,
                LastSeenAt = fixture.Now,
                OccurrenceCount = 1
            });
        });
        try
        {
            await ScanAsync(seed);
            Assert.Equal("", await ReturnNoteAsync(seed));

            await using (var db = fixture.CreateContext())
            {
                AddApprovedReturn(db, seed, (lineA, 1m));
                await db.SaveChangesAsync();
            }
            await ScanAsync(seed);
            Assert.Contains("1 ürünün iadesi kabul edildi (line-A)", await ReturnNoteAsync(seed), StringComparison.Ordinal);
            Assert.Equal((InvoiceStatus.Completed, null), await InvoiceStateAsync(seed));
        }
        finally
        {
            await DeleteReadTenantAsync(seed);
        }
    }

    private async Task<int> OpenIssuesAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        return await db.OperationalIssues.CountAsync(issue => issue.TenantId == seed.Tenant.Id && issue.Status != IssueStatus.Resolved);
    }

    private async Task<string> ReturnNoteAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        return (await InvoiceAdjustmentTracking.ReturnDocumentNotesAsync(db, seed.Tenant.Id, [seed.Invoice.Id], CancellationToken.None)).GetValueOrDefault(seed.Invoice.Id) ?? "";
    }

    private async Task TakeReturnBackAsync(Seed seed, string how)
    {
        await using var db = fixture.CreateContext();
        if (how == "withdrawn")
        {
            await db.ReturnLines.Where(line => line.TenantId == seed.Tenant.Id).ExecuteDeleteAsync();
            await db.ReturnClaims.Where(claim => claim.TenantId == seed.Tenant.Id).ExecuteDeleteAsync();
            return;
        }
        await db.ReturnLines.Where(line => line.TenantId == seed.Tenant.Id).ExecuteUpdateAsync(set => set.SetProperty(line => line.RawStatus, "Rejected"));
        await db.ReturnClaims.Where(claim => claim.TenantId == seed.Tenant.Id).ExecuteUpdateAsync(set => set.SetProperty(claim => claim.Status, ReturnClaimStatus.Rejected).SetProperty(claim => claim.RawStatus, "Rejected"));
    }

    // The jobs RunQueuedDeliveriesAsync ran have ended, as the worker leaves them.
    private async Task EndDeliveryJobsAsync(Seed seed)
    {
        await using var db = fixture.CreateContext();
        await db.IntegrationJobs.Where(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.MarketplaceDelivery && job.Status == JobStatus.Pending)
            .ExecuteUpdateAsync(set => set.SetProperty(job => job.Status, JobStatus.Succeeded));
    }

    // A port that answers one method; any other call fails the test.
    private static T Answering<T>(string method, Func<object> answer) where T : class
    {
        var port = DispatchProxy.Create<T, OneAnswer>();
        ((OneAnswer)(object)port).Set(method, answer);
        return port;
    }

    public class OneAnswer : DispatchProxy
    {
        private string method = "";
        private Func<object> answer = null!;

        public void Set(string name, Func<object> result) => (method, answer) = (name, result);

        protected override object? Invoke(MethodInfo? called, object?[]? args) =>
            called!.Name == method ? answer() : throw new NotSupportedException(called.Name);
    }

    // The billing service of an order read whose queued delivery the worker takes at once.
    public class WorkerTakesTheDeliveryAtOnce : DispatchProxy
    {
        private IInvoicingBillingService inner = null!;
        private Func<Task> worker = null!;

        public static IInvoicingBillingService Over(IInvoicingBillingService inner, Func<Task> worker)
        {
            var proxy = Create<IInvoicingBillingService, WorkerTakesTheDeliveryAtOnce>();
            var self = (WorkerTakesTheDeliveryAtOnce)(object)proxy;
            (self.inner, self.worker) = (inner, worker);
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            var result = method!.Invoke(inner, args);
            return method.Name == nameof(IInvoicingBillingService.EnqueueDeliveryAsync) ? ThenWork((Task<ServiceResult<Guid>>)result!) : result;
        }

        private async Task<ServiceResult<Guid>> ThenWork(Task<ServiceResult<Guid>> queued)
        {
            var result = await queued;
            await worker();
            return result;
        }
    }
}
