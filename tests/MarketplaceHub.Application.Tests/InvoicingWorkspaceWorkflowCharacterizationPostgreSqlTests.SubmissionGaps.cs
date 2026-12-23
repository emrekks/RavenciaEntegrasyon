using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// From the owner's confirmation to the request the provider gets: a cancelled order issued with "Yine de Kes", a draft whose
// earlier send has no known result and whose receiver changed, and the overdue record of an invoice that was issued in the end.
public sealed partial class InvoicingWorkspaceWorkflowCharacterizationPostgreSqlTests
{
    // Every unit was cancelled while the package itself is still current: confirmed with "Yine de Kes", the whole original sale is
    // sent once; without the acknowledgement on the invoice the last check stops it and nothing is sent.
    [PostgreSqlTheory]
    [InlineData("ack", true)]
    [InlineData("noack", false)]
    public async Task Submit_OfAFullyCancelledOrderSendsTheWholeSaleOnlyWithTheOwnersAcknowledgement(string code, bool acknowledged)
    {
        var world = NewWorld($"sub-cancel-{code}");
        world.Lines[0].CancelledQuantity = 1m;
        await WithWorldAsync(world, async () =>
        {
            var confirmed = await ConfirmOneAsync(world, await RowAsync(world, acknowledge: true), code, acknowledge: true);
            Assert.Equal(("QUEUED", "CREATE_AND_SUBMIT"), (confirmed.Status, confirmed.Action));
            var invoiceId = confirmed.InvoiceId!.Value;
            if (!acknowledged)
                await using (var db = fixture.CreateContext())
                    await db.Invoices.Where(x => x.Id == invoiceId).ExecuteUpdateAsync(x => x.SetProperty(invoice => invoice.NoInvoiceDueAcknowledgedAt, (DateTimeOffset?)null));

            var ports = new SubmissionPorts();
            var result = await SubmitQueuedAsync(world, invoiceId, ports);

            var stored = await StoredInvoiceAsync(invoiceId);
            if (acknowledged)
            {
                Assert.True(result.Succeeded, $"{result.ErrorCode}: {result.ErrorSummary}");
                using var payload = System.Text.Json.JsonDocument.Parse(Assert.Single(ports.Sent).PayloadJson);
                Assert.Equal(120m, payload.RootElement.GetProperty("PayableTotal").GetDecimal());
                Assert.Equal(1m, Assert.Single(payload.RootElement.GetProperty("Lines").EnumerateArray()).GetProperty("Quantity").GetDecimal());
                Assert.Equal((InvoiceStatus.Submitted, 120m), (stored.Status, stored.PayableTotal));
            }
            else
            {
                Assert.Equal((false, InvoiceNoInvoiceDuePolicy.CancelledCode), (result.Succeeded, result.ErrorCode));
                Assert.Empty(ports.Sent);
                Assert.Equal((InvoiceStatus.ManualReview, InvoiceNoInvoiceDuePolicy.CancelledCode), (stored.Status, stored.LastErrorCode));
            }
        });
    }

    // Owner, 23 Dec 2026: a 0 TL gift of the order is a line of the invoice, with its name and 0 TL, and the invoice can be issued.
    [PostgreSqlFact]
    public async Task Submit_OfAnOrderWithAZeroPriceGift_SendsTheGiftAsItsOwnLine()
    {
        var world = NewWorld("sub-gift-line");
        world.Order.InvoiceAddressSnapshotJson = """{"firstName":"Deneme","lastName":"Alıcı","city":"İstanbul","district":"Kadıköy","address1":"Deneme Sokak 1"}""";
        world.Lines.Add(NewLine(world, "Hediye Kese", 1m, 0m));
        await WithWorldAsync(world, async () =>
        {
            var confirmed = await ConfirmOneAsync(world, await RowAsync(world), "gift");
            Assert.Equal(("QUEUED", "CREATE_AND_SUBMIT"), (confirmed.Status, confirmed.Action));
            var ports = new SubmissionPorts();
            Assert.True((await SubmitQueuedAsync(world, confirmed.InvoiceId!.Value, ports)).Succeeded);

            var payload = MarketplaceHub.Infrastructure.Adapters.TrendyolEFaturam.Contracts.TrendyolEFaturamCanonicalPayload.Create(
                new(1, 1, "DAP"), Assert.Single(ports.Sent).PayloadJson);
            using var sent = System.Text.Json.JsonDocument.Parse(payload);
            var gift = Assert.Single(sent.RootElement.GetProperty("invoiceLines").EnumerateArray(), line => line.GetProperty("itemName").GetString() == "Hediye Kese");
            Assert.Equal((0L, 0L, 0L), (gift.GetProperty("totalAmount").GetInt64(), gift.GetProperty("taxAmount").GetInt64(), gift.GetProperty("taxableAmount").GetInt64()));
            Assert.Equal(12000L, sent.RootElement.GetProperty("invoiceTotal").GetProperty("payableAmount").GetInt64());
        });
    }

    // The marketplace cancelled the order and its only package: with "Yine de Kes" that package is read at the marketplace and the whole
    // sale is sent once; an invoice the marketplace holds for it, or a missing acknowledgement, still stops it.
    [PostgreSqlTheory]
    [InlineData("sent", true, "NotInvoiced", null)]
    [InlineData("held", true, "Invoiced", "PLATFORM_INVOICE_ALREADY_PRESENT")]
    [InlineData("noack", false, "NotInvoiced", "MARKETPLACE_INVOICE_PRECHECK_FAILED")]
    public async Task Submit_OfAnOrderWhosePackageIsCancelledReadsThatPackage_OnlyWithTheOwnersAcknowledgement(string code, bool acknowledged, string marketplaceSays, string? stop)
    {
        var world = NewWorld($"sub-cancelled-package-{code}");
        world.Order.DerivedStatus = "CANCELLED";
        (world.Package.Status, world.Package.RawStatus) = (ShipmentPackageStatus.Cancelled, "Cancelled");
        world.Lines[0].CancelledQuantity = 1m;
        await WithWorldAsync(world, async () =>
        {
            var confirmed = await ConfirmOneAsync(world, await RowAsync(world, acknowledge: true), code, acknowledge: true);
            Assert.Equal(("QUEUED", "CREATE_AND_SUBMIT"), (confirmed.Status, confirmed.Action));
            var invoiceId = confirmed.InvoiceId!.Value;
            if (!acknowledged)
                await using (var db = fixture.CreateContext())
                    await db.Invoices.Where(x => x.Id == invoiceId).ExecuteUpdateAsync(x => x.SetProperty(invoice => invoice.NoInvoiceDueAcknowledgedAt, (DateTimeOffset?)null));

            var ports = new SubmissionPorts { MarketplaceSays = marketplaceSays };
            var result = await SubmitQueuedAsync(world, invoiceId, ports);

            Assert.Equal((stop is null, stop), (result.Succeeded, result.ErrorCode));
            Assert.Equal(stop is null ? 1 : 0, ports.Sent.Count);
            Assert.Equal((stop is null ? InvoiceStatus.Submitted : InvoiceStatus.ManualReview, stop), ((await StoredInvoiceAsync(invoiceId)).Status, (await StoredInvoiceAsync(invoiceId)).LastErrorCode));
            if (stop is null)
                Assert.Contains("120", System.Text.Json.JsonDocument.Parse(ports.Sent[0].PayloadJson).RootElement.GetProperty("PayableTotal").GetRawText(), StringComparison.Ordinal);
        });
    }

    // A draft whose earlier send has no known result, of which only the receiver changed since: confirming it never makes a second
    // fiscal invoice of the order under another identity, and never sends the receiver the owner no longer sees: it stops and says what changed.
    [PostgreSqlFact]
    public async Task Confirm_ARetryAfterAnUnknownResultWithOnlyAChangedReceiverStops_AndStaysTheSameInvoice()
    {
        var world = NewWorld("sub-receiver");
        await WithWorldAsync(world, async () =>
        {
            var invoiceId = await RefusedDraftAsync(world);
            await using (var db = fixture.CreateContext())
            {
                await db.Invoices.Where(x => x.Id == invoiceId).ExecuteUpdateAsync(x => x.SetProperty(invoice => invoice.Status, InvoiceStatus.ManualReview)
                    .SetProperty(invoice => invoice.LastErrorCode, InvoiceDeliveryPolicies.OperatorConfirmedNoRemoteInvoiceCode));
                await db.Orders.Where(x => x.Id == world.Order.Id).ExecuteUpdateAsync(x => x.SetProperty(order => order.InvoiceAddressSnapshotJson, "{\"city\":\"Bursa\"}"));
                db.InvoiceSubmissionAttempts.Add(new InvoiceSubmissionAttempt { Id = Guid.CreateVersion7(), TenantId = world.Tenant.Id, InvoiceId = invoiceId, AttemptNumber = 1, RequestHash = "h", Outcome = "UNKNOWN", StartedAt = fixture.Now, CompletedAt = fixture.Now });
                await db.SaveChangesAsync();
            }

            var confirmed = await ConfirmOneAsync(world, await RowAsync(world), "sub-receiver");
            Assert.Equal(("BLOCKED", "REVIEW", (Guid?)invoiceId), (confirmed.Status, confirmed.Action, confirmed.InvoiceId));
            Assert.StartsWith("Fatura alıcısının adresi onaylanandan farklı.", confirmed.Message, StringComparison.Ordinal);
            Assert.Empty(await TenantJobsAsync(world, InvoicingJobTypes.InvoiceSubmit));
            Assert.Equal([invoiceId], await ReadAsync(read => read.Invoices.Where(x => x.TenantId == world.Tenant.Id).Select(x => x.Id).ToListAsync()));
            Assert.Equal("SALE", (await StoredInvoiceAsync(invoiceId)).SequencePurpose);
            Assert.False(await ReadAsync(read => read.AuditLogs.AnyAsync(x => x.TenantId == world.Tenant.Id && x.Action == "INVOICE_UNSENT_DRAFT_REDRAFTED")));
        });
    }

    // Approved, then the buyer is corrected on the marketplace before the submission runs (a first run, an automatic retry and a retry from
    // İşlem Takibi all pass this check): nothing is sent, and the owner's next approval drafts the invoice with the receiver he sees.
    [PostgreSqlFact]
    public async Task Submit_StopsWhenTheReceiverChangedSinceTheApproval_AndTheNextApprovalSendsTheNewOne()
    {
        var world = NewWorld("sub-corrected");
        await WithWorldAsync(world, async () =>
        {
            var approved = (await ConfirmOneAsync(world, await RowAsync(world), "first")).InvoiceId!.Value;
            await using (var db = fixture.CreateContext())
                await db.Orders.Where(x => x.Id == world.Order.Id).ExecuteUpdateAsync(x => x.SetProperty(order => order.InvoiceAddressSnapshotJson,
                    "{\"firstName\":\"Örnek\",\"lastName\":\"Alıcı\",\"city\":\"Bursa\",\"district\":\"Nilüfer\",\"address\":\"Deneme Sokak 1\"}"));

            var ports = new SubmissionPorts();
            var stopped = await SubmitQueuedAsync(world, approved, ports);
            Assert.Equal((JobCompletionKind.Blocked, InvoiceIssuePolicy.PreIssueChangedCode), (stopped.Kind, stopped.ErrorCode));
            Assert.Contains("Fatura alıcısının", stopped.ErrorSummary, StringComparison.Ordinal);
            Assert.DoesNotContain("Bursa", stopped.ErrorSummary, StringComparison.Ordinal);
            Assert.Empty(ports.Sent);
            var waiting = await StoredInvoiceAsync(approved);
            Assert.Equal((InvoiceStatus.ManualReview, InvoiceIssuePolicy.PreIssueChangedCode), (waiting.Status, waiting.LastErrorCode));

            var again = await ConfirmOneAsync(world, await RowAsync(world), "second");
            Assert.Equal(("QUEUED", "SUBMIT_RETRY"), (again.Status, again.Action));
            Assert.NotEqual((Guid?)approved, again.InvoiceId);
            var job = (await TenantJobsAsync(world, InvoicingJobTypes.InvoiceSubmit)).Single(x => x.Id == again.JobId);
            await using (var db = fixture.CreateContext())
                Assert.True((await InvoicingJobProcessorGraph.Create(db, ports, ports, null!, fixture.TimeProvider, new ConfigurationBuilder().AddInMemoryCollection(OpenWrites).Build(), world.Protection)
                    .ProcessAsync(world.Tenant.Id, job.ConnectionId, job.JobType, job.PayloadJson, "submission-gaps", CancellationToken.None)).Succeeded);
            using var payload = System.Text.Json.JsonDocument.Parse(Assert.Single(ports.Sent).PayloadJson);
            Assert.Contains("Bursa", payload.RootElement.GetProperty("Order").GetProperty("InvoiceAddressSnapshotJson").GetString(), StringComparison.Ordinal);
        });
    }

    // The queued submission as the worker runs it, over scripted ports: nothing leaves the test.
    private async Task<JobExecutionResult> SubmitQueuedAsync(World world, Guid invoiceId, SubmissionPorts ports)
    {
        var job = Assert.Single(await TenantJobsAsync(world, InvoicingJobTypes.InvoiceSubmit));
        Assert.Contains(invoiceId.ToString(), job.PayloadJson, StringComparison.Ordinal);
        await using var db = fixture.CreateContext();
        var processor = InvoicingJobProcessorGraph.Create(db, ports, ports, null!, fixture.TimeProvider, new ConfigurationBuilder().AddInMemoryCollection(OpenWrites).Build(), world.Protection);
        return await processor.ProcessAsync(world.Tenant.Id, job.ConnectionId, job.JobType, job.PayloadJson, "submission-gaps", CancellationToken.None);
    }

    // An overdue sale invoice that was issued later is no longer seen by the scan, so its record closes with the stale pass; one
    // still not issued is seen again and stays open.
    [PostgreSqlFact]
    public async Task DueScan_NoLongerSeesAnIssuedInvoice_SoItsOverdueRecordClosesAsStale()
    {
        var world = NewWorld("due-close");
        var now = ScanNow();
        Invoice Overdue()
        {
            var invoice = NewInvoice(world, InvoiceStatus.Draft, issued: false);
            invoice.OrderFiscalGuarded = false;
            invoice.DueAt = now.AddDays(-1);
            return invoice;
        }
        var issued = Overdue();
        var waiting = Overdue();
        await WithWorldAsync(world, async () =>
        {
            await DueScanAsync(world, now, WritesOff);
            await using (var db = fixture.CreateContext())
                await db.Invoices.Where(x => x.Id == issued.Id).ExecuteUpdateAsync(x => x.SetProperty(invoice => invoice.Status, InvoiceStatus.Completed)
                    .SetProperty(invoice => invoice.ExternalReference, $"remote-{issued.Id:N}"));
            var later = now.AddDays(31);
            await DueScanAsync(world, later, WritesOff);
            Task<OperationalIssue> RecordAsync(Invoice invoice) => ReadAsync(read => read.OperationalIssues.AsNoTracking().SingleAsync(x => x.TenantId == world.Tenant.Id && x.DedupeKey == $"invoice-due:{invoice.Id:N}"));
            Assert.Equal((now, 1), ((await RecordAsync(issued)).LastSeenAt, (await RecordAsync(issued)).OccurrenceCount));
            Assert.Equal((later, 2), ((await RecordAsync(waiting)).LastSeenAt, (await RecordAsync(waiting)).OccurrenceCount));

            // The stale pass runs over every tenant: a transaction taken back keeps the other tests' records as they are.
            await using var pass = fixture.CreateContext();
            await using var transaction = await pass.Database.BeginTransactionAsync();
            await new OperationalIssueRetentionService(pass, new WatchClock(later)).ResolveStaleAsync(TimeSpan.FromDays(30), CancellationToken.None);
            var closed = await pass.OperationalIssues.AsNoTracking().Where(x => x.TenantId == world.Tenant.Id).ToDictionaryAsync(x => x.DedupeKey);
            Assert.Equal((IssueStatus.Resolved, OperationalIssueKinds.ResolvedStale, (DateTimeOffset?)later),
                (closed[$"invoice-due:{issued.Id:N}"].Status, closed[$"invoice-due:{issued.Id:N}"].ResolutionKind, closed[$"invoice-due:{issued.Id:N}"].ResolvedAt));
            Assert.Equal(IssueStatus.Open, closed[$"invoice-due:{waiting.Id:N}"].Status);
            await transaction.RollbackAsync();
        }, db => db.Invoices.AddRange(issued, waiting));
    }

    // The provider and the marketplace of a submission: the marketplace holds no invoice, the provider issues what it is sent.
    private sealed class SubmissionPorts : IInvoiceProviderPort, IInvoiceMarketplacePort
    {
        public List<InvoiceSubmission> Sent { get; } = [];
        public string MarketplaceSays { get; init; } = "NotInvoiced";

        public Task<AdapterResult<InvoiceDeliveryStatus>> QueryDeliveryAsync(AdapterContext context, ExternalInvoiceDeliveryReference reference, CancellationToken cancellationToken) =>
            Task.FromResult(AdapterResult<InvoiceDeliveryStatus>.Success(new(reference.ExternalReference, MarketplaceSays, true)));

        public Task<AdapterResult<InvoiceSubmissionResult>> SubmitAsync(AdapterContext context, InvoiceSubmission submission, CancellationToken cancellationToken)
        {
            Sent.Add(submission);
            var uuid = InvoiceProviderIdentityPolicy.UuidFor(submission.InvoiceId).ToString("D");
            return Task.FromResult(AdapterResult<InvoiceSubmissionResult>.Success(new(uuid, NextInvoiceNumber(), uuid, "ACCEPTED", "remote-submit")));
        }

        public Task<EInvoiceTaxpayerLookup> LookupTaxpayerAsync(AdapterContext context, string taxId, bool fresh, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<InvoiceDeliveryResult>> DeliverAsync(AdapterContext context, InvoiceDeliveryCommand command, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<InvoiceRemoteStatus>> QueryStatusAsync(AdapterContext context, ExternalInvoiceReference reference, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<ConnectionIdentity>> TestConnectionAsync(AdapterContext context, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<RemoteInvoiceDocument>> GetDocumentAsync(AdapterContext context, ExternalInvoiceReference reference, string documentKind, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<AdapterResult<InvoiceCancellationResult>> CancelAsync(AdapterContext context, InvoiceCancellation command, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
