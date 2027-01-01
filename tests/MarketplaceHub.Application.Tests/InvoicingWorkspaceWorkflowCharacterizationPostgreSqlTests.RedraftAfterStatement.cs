using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner, 23 Dec 2026 ("Onayımla Yeniden Açılsın"): an earlier send without a certain result, and the order's receiver or amount
// changed since. Only his "Sağlayıcıda Fatura Yok" and then his new approval close the old draft and send a new one, and the old
// one is read at the provider before, right before the send and every day after it (InvoiceReplacedDraftRead).
public sealed partial class InvoicingWorkspaceWorkflowCharacterizationPostgreSqlTests
{
    private static AdapterResult<InvoiceRemoteStatus> ProviderSays(string canonical, string raw = "10") =>
        AdapterResult<InvoiceRemoteStatus>.Success(new("remote", raw, canonical, null, null, true));

    private static AdapterResult<InvoiceRemoteStatus> ProviderFails(string code) =>
        AdapterResult<InvoiceRemoteStatus>.Failure(new(AdapterErrorClass.Remote5xx, code, "script", null, null, null));

    private static SubmissionPorts OldInvoiceIs(AdapterResult<InvoiceRemoteStatus> answer) => new() { Status = _ => answer };

    private static readonly AdapterResult<InvoiceRemoteStatus> NotAtProvider = ProviderFails(InvoiceProviderIdentityPolicy.NotFoundAtProviderCode);

    private Guid ActorId { get; } = Guid.CreateVersion7();

    // Approved and sent once ten minutes ago with the given result; the order changed afterwards. The old invoice's id.
    private async Task<Guid> UncertainInvoiceOfAChangedOrderAsync(World world, string result, string changed)
    {
        var invoiceId = (await ConfirmOneAsync(world, await RowAsync(world), "first")).InvoiceId!.Value;
        var sentAt = fixture.Now.AddMinutes(-10);
        await using var db = fixture.CreateContext();
        await db.IntegrationJobs.Where(x => x.TenantId == world.Tenant.Id).ExecuteUpdateAsync(x => x.SetProperty(job => job.Status, JobStatus.ManualReview));
        db.InvoiceSubmissionAttempts.Add(new InvoiceSubmissionAttempt
        {
            Id = Guid.CreateVersion7(),
            TenantId = world.Tenant.Id,
            InvoiceId = invoiceId,
            AttemptNumber = 1,
            RequestHash = "h",
            Outcome = result == "credit" ? "FAILED" : "UNKNOWN",
            ErrorCode = result == "credit" ? InvoiceSubmissionOutcomePolicy.InsufficientCreditCode : InvoiceSubmissionOutcomePolicy.OutcomeUnknownCode,
            ExternalReference = InvoiceProviderIdentityPolicy.UuidFor(invoiceId).ToString("D"),
            StartedAt = sentAt,
            CompletedAt = sentAt
        });
        await db.SaveChangesAsync();
        await db.Invoices.Where(x => x.Id == invoiceId).ExecuteUpdateAsync(x => x
            .SetProperty(i => i.Status, result == "credit" ? InvoiceStatus.Rejected : InvoiceStatus.UnknownResult)
            .SetProperty(i => i.LastErrorCode, result == "credit" ? InvoiceSubmissionOutcomePolicy.InsufficientCreditCode : InvoiceProviderIdentityPolicy.NotFoundAtProviderCode)
            .SetProperty(i => i.IssuedAt, sentAt).SetProperty(i => i.UpdatedAt, sentAt));
        if (changed == "receiver")
            await db.Orders.Where(x => x.Id == world.Order.Id).ExecuteUpdateAsync(x => x.SetProperty(o => o.InvoiceAddressSnapshotJson, "{\"city\":\"Bursa\"}"));
        else if (changed == "amount")
        {
            await db.Orders.Where(x => x.Id == world.Order.Id).ExecuteUpdateAsync(x => x.SetProperty(o => o.GrossAmount, 60m).SetProperty(o => o.NetAmount, 60m));
            await db.ShipmentPackages.Where(x => x.Id == world.Package.Id).ExecuteUpdateAsync(x => x.SetProperty(p => p.GrossAmount, 60m).SetProperty(p => p.NetAmount, 60m));
            await db.OrderLines.Where(x => x.OrderId == world.Order.Id).ExecuteUpdateAsync(x => x.SetProperty(l => l.UnitPrice, 60m));
        }
        return invoiceId;
    }

    private async Task StateNoRemoteInvoiceAsync(World world, bool searchedByOrderNumber = false)
    {
        await using var db = fixture.CreateContext();
        var stated = await Service(db, world).ConfirmNoRemoteInvoiceAsync(world.Tenant.Id, world.Order.Id, "stated", CancellationToken.None, searchedByOrderNumber, actorUserId: ActorId);
        Assert.True(stated.Succeeded, stated.Error?.Message);
    }

    // Statement and approval over a provider that does not know the old invoice: the new invoice's id.
    private async Task<Guid> RedraftedAsync(World world, Guid oldId)
    {
        await StateNoRemoteInvoiceAsync(world);
        var approved = await ConfirmOneAsync(world, await RowAsync(world), "second", OldInvoiceIs(NotAtProvider));
        Assert.Equal(("QUEUED", "SUBMIT_RETRY"), (approved.Status, approved.Action));
        Assert.NotEqual(oldId, approved.InvoiceId);
        return approved.InvoiceId!.Value;
    }

    private async Task<JobExecutionResult> RunAsync(World world, string jobType, Guid invoiceId, SubmissionPorts ports, Guid? connectionId = null)
    {
        await using var db = fixture.CreateContext();
        return await InvoicingJobProcessorGraph.Create(db, ports, ports, new NamedStorage(), fixture.TimeProvider,
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>(OpenWrites) { ["Marketplace:PublicBaseUrl"] = "https://panel.example.test" }).Build(), world.Protection)
            .ProcessAsync(world.Tenant.Id, connectionId ?? world.Provider.Id, jobType, $"{{\"invoiceId\":\"{invoiceId}\"}}", "redraft", CancellationToken.None);
    }

    // Keeps only the name a document would be stored under.
    private sealed class NamedStorage : IPrivateFileStorage
    {
        public Task<string> SaveAsync(Guid tenantId, string relativeName, string mimeType, Stream content, long maximumBytes, CancellationToken cancellationToken) => Task.FromResult(relativeName);
        public Task<Stream> OpenReadAsync(Guid tenantId, string storedPath, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> DeleteAsync(Guid tenantId, string storedPath, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    [PostgreSqlTheory]
    [InlineData("credit", "receiver")]
    [InlineData("credit", "amount")]
    [InlineData("unknown", "receiver")]
    [InlineData("unknown", "amount")]
    public async Task Redraft_OpensOnlyWithTheOwnersStatementAndHisNewApproval_AndSendsTheNewContent(string result, string changed)
    {
        var world = NewWorld($"redraft-{result}-{changed}");
        await WithWorldAsync(world, async () =>
        {
            var oldId = await UncertainInvoiceOfAChangedOrderAsync(world, result, changed);
            var jobsBefore = (await TenantJobsAsync(world, InvoicingJobTypes.InvoiceSubmit)).Count;

            // An approval alone opens nothing, whatever the provider says.
            var early = await ConfirmOneAsync(world, await RowAsync(world), "early", OldInvoiceIs(NotAtProvider));
            Assert.NotEqual("QUEUED", early.Status);
            Assert.Equal([oldId], await ReadAsync(read => read.Invoices.Where(x => x.TenantId == world.Tenant.Id).Select(x => x.Id).ToListAsync()));

            // The statement alone sends and drafts nothing; it says who gave it.
            await StateNoRemoteInvoiceAsync(world);
            Assert.Equal(jobsBefore, (await TenantJobsAsync(world, InvoicingJobTypes.InvoiceSubmit)).Count);
            Assert.Equal(1, await ReadAsync(read => read.Invoices.CountAsync(x => x.TenantId == world.Tenant.Id)));
            var statement = await ReadAsync(read => read.AuditLogs.AsNoTracking().SingleAsync(x => x.TenantId == world.Tenant.Id && x.Action == "EFATURAM_NO_REMOTE_INVOICE_CONFIRMED"));
            Assert.Equal(((Guid?)ActorId, oldId.ToString("D")), (statement.ActorUserId, statement.TargetId));

            var provider = OldInvoiceIs(NotAtProvider);
            var approved = await ConfirmOneAsync(world, await RowAsync(world), "second", provider);
            Assert.Equal(("QUEUED", "SUBMIT_RETRY"), (approved.Status, approved.Action));
            Assert.Equal([InvoiceProviderIdentityPolicy.UuidFor(oldId).ToString("D")], provider.Read);
            var newId = approved.InvoiceId!.Value;
            var old = await StoredInvoiceAsync(oldId);
            Assert.Equal((InvoiceStatus.CancelledLocal, "REPLACED", InvoiceReplacedDraftRead.RedraftedCode, false), (old.Status, old.SequencePurpose, old.LastErrorCode, old.OrderFiscalGuarded));
            Assert.True(await ReadAsync(read => read.AuditLogs.AnyAsync(x => x.TenantId == world.Tenant.Id && x.Action == InvoiceReplacedDraftRead.AuditAction && x.TargetId == oldId.ToString("D"))));

            // The new invoice is sent under its own UUID, with the content he approved, after one more read of the old one.
            var ports = OldInvoiceIs(NotAtProvider);
            var sent = await RunAsync(world, InvoicingJobTypes.InvoiceSubmit, newId, ports);
            Assert.True(sent.Succeeded, $"{sent.ErrorCode}: {sent.ErrorSummary}");
            Assert.Equal([InvoiceProviderIdentityPolicy.UuidFor(oldId).ToString("D")], ports.Read);
            var submission = Assert.Single(ports.Sent);
            Assert.Equal(newId, submission.InvoiceId);
            using var payload = System.Text.Json.JsonDocument.Parse(submission.PayloadJson);
            Assert.Equal(InvoiceProviderIdentityPolicy.UuidFor(newId).ToString("D"), payload.RootElement.GetProperty("InvoiceUuid").GetString());
            Assert.NotEqual(InvoiceProviderIdentityPolicy.UuidFor(oldId), InvoiceProviderIdentityPolicy.UuidFor(newId));
            if (changed == "amount") Assert.Equal(60m, payload.RootElement.GetProperty("PayableTotal").GetDecimal());
            else Assert.Contains("Bursa", payload.RootElement.GetProperty("Order").GetProperty("InvoiceAddressSnapshotJson").GetString(), StringComparison.Ordinal);
        });
    }

    // His word was wrong, too early or cannot be checked now: no second invoice is drafted.
    [PostgreSqlTheory]
    [InlineData("found")]
    [InlineData("unreadable")]
    [InlineData("too-soon")]
    public async Task Redraft_StopsWhenTheProviderDoesNotSayThereIsNoInvoice(string answer)
    {
        var world = NewWorld($"redraft-stop-{answer}");
        await WithWorldAsync(world, async () =>
        {
            var oldId = await UncertainInvoiceOfAChangedOrderAsync(world, "unknown", "receiver");
            await StateNoRemoteInvoiceAsync(world);
            if (answer == "too-soon")
                await using (var db = fixture.CreateContext())
                    await db.InvoiceSubmissionAttempts.Where(x => x.InvoiceId == oldId).ExecuteUpdateAsync(x => x.SetProperty(a => a.StartedAt, fixture.TimeProvider.GetUtcNow().AddMinutes(-3)));
            var stopped = await ConfirmOneAsync(world, await RowAsync(world), "second",
                OldInvoiceIs(answer switch { "found" => ProviderSays("ACCEPTED"), "unreadable" => ProviderFails("EFATURAM_SERVER_ERROR"), _ => NotAtProvider }));
            Assert.Equal(("BLOCKED", (Guid?)oldId), (stopped.Status, stopped.InvoiceId));
            var old = await ReadAsync(read => read.Invoices.AsNoTracking().SingleAsync(x => x.TenantId == world.Tenant.Id));
            Assert.Equal((oldId, "SALE"), (old.Id, old.SequencePurpose));
            if (answer == "found")
            {
                // The old record is that invoice: it takes the provider's reference; the owner's statement no longer opens anything.
                Assert.Equal(InvoiceProviderIdentityPolicy.UuidFor(oldId).ToString("D"), old.ExternalReference);
                Assert.Contains("E-Faturam'da kesilmiş görünüyor", stopped.Message, StringComparison.Ordinal);
                await using var db = fixture.CreateContext();
                Assert.Equal("INVOICE_REMOTE_REFERENCE_EXISTS", (await Service(db, world).ConfirmNoRemoteInvoiceAsync(world.Tenant.Id, world.Order.Id, "again", CancellationToken.None)).Error?.Code);
            }
            else Assert.Equal((InvoiceStatus.ManualReview, InvoiceDeliveryPolicies.OperatorConfirmedNoRemoteInvoiceCode, (string?)null), (old.Status, old.LastErrorCode, old.ExternalReference));
        });
    }

    // K2-5: the panel learned (from another invoice) that E-Faturam keeps its own ids on this connection: "not found" is no proof there, so
    // the way opens only on a statement that says he searched by the order number; the provider's own "found" still stops it.
    [PostgreSqlFact]
    public async Task Redraft_WhereTheProviderKeepsItsOwnIds_RestsOnlyOnTheSearchByOrderNumber()
    {
        var world = NewWorld("redraft-own-ids");
        await WithWorldAsync(world, async () =>
        {
            var oldId = await UncertainInvoiceOfAChangedOrderAsync(world, "unknown", "receiver");
            await StateNoRemoteInvoiceAsync(world);
            await ProviderTurnsOutToKeepItsOwnIdsAsync(world);
            var stopped = await ConfirmOneAsync(world, await RowAsync(world), "second", OldInvoiceIs(NotAtProvider));
            Assert.Equal(("BLOCKED", (Guid?)oldId), (stopped.Status, stopped.InvoiceId));
            Assert.Contains("sipariş numarasıyla", stopped.Message, StringComparison.Ordinal);
            Assert.Equal(1, await ReadAsync(read => read.Invoices.CountAsync(x => x.TenantId == world.Tenant.Id)));

            await RestAsync(oldId);
            await StateNoRemoteInvoiceAsync(world, searchedByOrderNumber: true);
            var approved = await ConfirmOneAsync(world, await RowAsync(world), "third", OldInvoiceIs(NotAtProvider));
            Assert.Equal(("QUEUED", "SUBMIT_RETRY"), (approved.Status, approved.Action));
        });
    }

    private async Task ProviderTurnsOutToKeepItsOwnIdsAsync(World world)
    {
        await using var db = fixture.CreateContext();
        db.OperationalIssues.Add(new OperationalIssue
        {
            Id = Guid.CreateVersion7(),
            TenantId = world.Tenant.Id,
            DedupeKey = InvoiceProviderIdentityPolicy.UuidMismatchIssueKey(world.Provider.Id),
            Code = InvoiceProviderIdentityPolicy.UuidMismatchIssueCode,
            Summary = "test",
            Status = IssueStatus.Resolved,
            FirstSeenAt = fixture.Now,
            LastSeenAt = fixture.Now,
            OccurrenceCount = 1
        });
        await db.SaveChangesAsync();
    }

    // Ten minutes pass and its jobs end: the owner's statement is taken again.
    private async Task RestAsync(Guid invoiceId)
    {
        await using var db = fixture.CreateContext();
        await db.Invoices.Where(x => x.Id == invoiceId).ExecuteUpdateAsync(x => x.SetProperty(i => i.UpdatedAt, fixture.Now.AddMinutes(-10)));
        await db.IntegrationJobs.Where(x => x.PayloadJson.Contains(invoiceId.ToString()) && x.Status == JobStatus.Pending).ExecuteUpdateAsync(x => x.SetProperty(job => job.Status, JobStatus.ManualReview));
    }

    // Second review, B1: the warning comes up after the approval, while the new invoice waits after a stop before its request (days, not
    // minutes). A retry does not send it on the plain statement: only his search by the order number does, given on either record.
    [PostgreSqlFact]
    public async Task Redraft_AWarningLearnedAfterTheApproval_StillStopsTheSend()
    {
        var world = NewWorld("redraft-late-warning");
        await WithWorldAsync(world, async () =>
        {
            var oldId = await UncertainInvoiceOfAChangedOrderAsync(world, "unknown", "receiver");
            var newId = await RedraftedAsync(world, oldId);
            Assert.Equal(InvoiceReplacedDraftRead.UnreadCode, (await RunAsync(world, InvoicingJobTypes.InvoiceSubmit, newId, OldInvoiceIs(ProviderFails("EFATURAM_SERVER_ERROR")))).ErrorCode);
            await ProviderTurnsOutToKeepItsOwnIdsAsync(world);

            Assert.Equal("QUEUED", (await ConfirmOneAsync(world, await RowAsync(world), "third")).Status);
            var held = OldInvoiceIs(NotAtProvider);
            Assert.Equal(InvoiceReplacedDraftRead.SearchRequiredCode, (await RunAsync(world, InvoicingJobTypes.InvoiceSubmit, newId, held)).ErrorCode);
            Assert.Empty(held.Sent);
            Assert.Equal((InvoiceStatus.ManualReview, InvoiceReplacedDraftRead.SearchRequiredCode), await StateAsync(newId));

            await RestAsync(newId);
            await using (var db = fixture.CreateContext())
                Assert.Equal(InvoiceProviderIdentityPolicy.OrderNumberSearchRequiredCode, (await Service(db, world).ConfirmNoRemoteInvoiceAsync(world.Tenant.Id, world.Order.Id, "plain", CancellationToken.None)).Error?.Code);
            await StateNoRemoteInvoiceAsync(world, searchedByOrderNumber: true);
            Assert.Equal("QUEUED", (await ConfirmOneAsync(world, await RowAsync(world), "fourth")).Status);
            var open = OldInvoiceIs(NotAtProvider);
            Assert.True((await RunAsync(world, InvoicingJobTypes.InvoiceSubmit, newId, open)).Succeeded);
            Assert.Equal(newId, Assert.Single(open.Sent).InvoiceId);
        });
    }

    // The same word is needed where nothing changed and the same record is sent again under its own UUID.
    // A credit refusal asks for it too: its plain Tekrar Dene needs no statement anywhere else, but here it could issue a second invoice.
    [PostgreSqlTheory]
    [InlineData("unknown")]
    [InlineData("credit")]
    public async Task Resend_AWarningLearnedAfterTheStatement_StopsTheSameInvoiceToo(string result)
    {
        var world = NewWorld($"resend-late-warning-{result}");
        await WithWorldAsync(world, async () =>
        {
            var invoiceId = await UncertainInvoiceOfAChangedOrderAsync(world, result, "nothing");
            if (result == "unknown") await StateNoRemoteInvoiceAsync(world);
            await ProviderTurnsOutToKeepItsOwnIdsAsync(world);
            Assert.Equal(("QUEUED", (Guid?)invoiceId), await RetriedAsync("second"));
            var held = OldInvoiceIs(NotAtProvider);
            Assert.Equal(InvoiceReplacedDraftRead.SearchRequiredCode, (await RunAsync(world, InvoicingJobTypes.InvoiceSubmit, invoiceId, held)).ErrorCode);
            Assert.Empty(held.Sent);

            await RestAsync(invoiceId);
            await StateNoRemoteInvoiceAsync(world, searchedByOrderNumber: true);
            Assert.Equal(("QUEUED", (Guid?)invoiceId), await RetriedAsync("third"));
            var open = OldInvoiceIs(NotAtProvider);
            Assert.True((await RunAsync(world, InvoicingJobTypes.InvoiceSubmit, invoiceId, open)).Succeeded);
            Assert.Equal(invoiceId, Assert.Single(open.Sent).InvoiceId);

            async Task<(string, Guid?)> RetriedAsync(string key)
            {
                var retried = await ConfirmOneAsync(world, await RowAsync(world), key);
                return (retried.Status, retried.InvoiceId);
            }
        });
    }

    // Second review, B5 and B4: a record closed because E-Faturam called it faulty is read again right before the new invoice goes out. An
    // e-Fatura still faulty lets it go; one that reads as accepted now, and an e-Arşiv whatever its 29 / 405, stop it.
    [PostgreSqlTheory]
    [InlineData("TEMELFATURA", "REJECTED", "405", true)]
    [InlineData("TEMELFATURA", "REJECTED", "29", true)]
    [InlineData("TEMELFATURA", "ACCEPTED", "10", false)]
    [InlineData("EARSIVFATURA", "REJECTED", "405", false)]
    [InlineData("EARSIVFATURA", "REJECTED", "29", false)]
    [InlineData("EARSIVFATURA", "CANCELLED", "305", true)]
    public async Task Redraft_ARecordClosedAsFaulty_IsReadAgainRightBeforeTheSend(string invoiceType, string canonical, string raw, bool goes)
    {
        var world = NewWorld($"redraft-faulty-{invoiceType}-{raw}");
        await WithWorldAsync(world, async () =>
        {
            var oldId = await UncertainInvoiceOfAChangedOrderAsync(world, "unknown", "receiver");
            var newId = await RedraftedAsync(world, oldId);
            await using (var db = fixture.CreateContext())
                await db.Invoices.Where(x => x.Id == oldId).ExecuteUpdateAsync(x => x.SetProperty(i => i.Status, InvoiceStatus.Rejected).SetProperty(i => i.LastErrorCode, "REMOTE_STATUS_405")
                    .SetProperty(i => i.ExternalReference, "old-reference").SetProperty(i => i.InvoiceType, invoiceType));
            var ports = new SubmissionPorts { Status = reference => reference == "old-reference" ? ProviderSays(canonical, raw) : NotAtProvider };
            var run = await RunAsync(world, InvoicingJobTypes.InvoiceSubmit, newId, ports);
            Assert.Equal(goes, run.Succeeded);
            Assert.Equal(goes ? 1 : 0, ports.Sent.Count);
            if (!goes) Assert.Equal((InvoiceStatus.ManualReview, InvoiceReplacedDraftRead.FoundCode), await StateAsync(oldId));
        });
    }

    // Second review, B2 and B3: after a send that may have issued the invoice, no later stop makes the row, the bell or a wholly cancelled
    // order say that none was issued, whatever the last code; the owner's own word does.
    [PostgreSqlTheory]
    [InlineData("credit", InvoiceStatus.Rejected, InvoiceSubmissionOutcomePolicy.InsufficientCreditCode)]
    [InlineData("credit", InvoiceStatus.ManualReview, "MARKETPLACE_INVOICE_PRECHECK_FAILED")]
    [InlineData("unknown", InvoiceStatus.Rejected, "EFATURAM_REQUEST_REJECTED")]
    public async Task AnUncertainSend_IsNeverHiddenByALaterStop(string result, InvoiceStatus status, string code)
    {
        var world = NewWorld($"uncertain-{status}-{result}");
        await WithWorldAsync(world, async () =>
        {
            var invoiceId = await UncertainInvoiceOfAChangedOrderAsync(world, result, "nothing");
            await using (var db = fixture.CreateContext())
            {
                await db.Invoices.Where(x => x.Id == invoiceId).ExecuteUpdateAsync(x => x.SetProperty(i => i.Status, InvoiceStatus.Submitting).SetProperty(i => i.LastErrorCode, (string?)null));
                var invoice = await db.Invoices.SingleAsync(x => x.Id == invoiceId);
                InvoiceStatusTransition.Move(invoice, status, code);
                await db.SaveChangesAsync();
                await db.ShipmentPackages.Where(x => x.Id == world.Package.Id).ExecuteUpdateAsync(x => x.SetProperty(p => p.Status, ShipmentPackageStatus.Cancelled));
            }
            var stem = InvoiceProblemNoticePolicy.KeyStem(invoiceId, InvoiceProblemNoticePolicy.State.ResultUnknown);
            var notice = await ReadAsync(read => read.PanelNotifications.AsNoTracking().SingleAsync(x => x.TenantId == world.Tenant.Id && x.Href!.StartsWith("/invoices")));
            Assert.StartsWith(stem, notice.ClientKey, StringComparison.Ordinal);
            Assert.DoesNotContain("hiçbir fatura kesilmedi", notice.Message, StringComparison.Ordinal);
            var row = await CancelledRowAsync();
            Assert.Equal((null, "result-unknown"), (row.NoInvoiceDue, row.ReviewReason));

            await RestAsync(invoiceId);
            await StateNoRemoteInvoiceAsync(world);
            row = await CancelledRowAsync();
            Assert.Equal(("CANCELLED", null), (row.NoInvoiceDue, row.ReviewReason));

            async Task<InvoiceWorkspaceItemView> CancelledRowAsync()
            {
                await using var read = fixture.CreateContext();
                return Assert.Single((await Service(read, world).WorkspacePageAsync(world.Tenant.Id, new InvoiceWorkspacePageQuery(PageNumber: 1, PageSize: 50, Tab: InvoiceNoInvoiceDuePolicy.CancelledTab), CancellationToken.None)).Items);
            }
        });
    }

    // The old invoice shows up between the approval and the send: the new one is not sent, both are shown, and it goes out only
    // once the provider reads the old one as cancelled.
    [PostgreSqlFact]
    public async Task Redraft_NeverSendsTheNewInvoiceWhileTheOldOneIsAtTheProvider()
    {
        var world = NewWorld("redraft-late");
        await WithWorldAsync(world, async () =>
        {
            var oldId = await UncertainInvoiceOfAChangedOrderAsync(world, "unknown", "receiver");
            var newId = await RedraftedAsync(world, oldId);

            var unreadable = OldInvoiceIs(ProviderFails("EFATURAM_SERVER_ERROR"));
            Assert.Equal(InvoiceReplacedDraftRead.UnreadCode, (await RunAsync(world, InvoicingJobTypes.InvoiceSubmit, newId, unreadable)).ErrorCode);
            Assert.Empty(unreadable.Sent);

            Assert.Equal("QUEUED", (await ConfirmOneAsync(world, await RowAsync(world), "third")).Status);
            var late = OldInvoiceIs(ProviderSays("ACCEPTED"));
            Assert.Equal(InvoiceReplacedDraftRead.FoundCode, (await RunAsync(world, InvoicingJobTypes.InvoiceSubmit, newId, late)).ErrorCode);
            Assert.Empty(late.Sent);
            var (old, fresh) = (await StoredInvoiceAsync(oldId), await StoredInvoiceAsync(newId));
            Assert.Equal((InvoiceStatus.ManualReview, InvoiceReplacedDraftRead.FoundCode, InvoiceProviderIdentityPolicy.UuidFor(oldId).ToString("D")), (old.Status, old.LastErrorCode, old.ExternalReference));
            Assert.Equal((InvoiceStatus.ManualReview, InvoiceReplacedDraftRead.FoundCode, (string?)null), (fresh.Status, fresh.LastErrorCode, fresh.ExternalReference));

            // Once found, "not found" is no proof: one late answer never opens the way. Only the provider's "cancelled" does.
            Assert.Equal("QUEUED", (await ConfirmOneAsync(world, await RowAsync(world), "fourth")).Status);
            var vanished = OldInvoiceIs(NotAtProvider);
            var stopped = await RunAsync(world, InvoicingJobTypes.InvoiceSubmit, newId, vanished);
            Assert.Equal(InvoiceReplacedDraftRead.FoundCode, stopped.ErrorCode);
            Assert.Contains("şimdi bulunamıyor", stopped.ErrorSummary, StringComparison.Ordinal);
            Assert.Empty(vanished.Sent);
            Assert.Equal((InvoiceStatus.ManualReview, InvoiceReplacedDraftRead.FoundCode), await StateAsync(oldId));

            Assert.Equal("QUEUED", (await ConfirmOneAsync(world, await RowAsync(world), "fifth")).Status);
            var cancelled = OldInvoiceIs(ProviderSays("CANCELLED"));
            Assert.True((await RunAsync(world, InvoicingJobTypes.InvoiceSubmit, newId, cancelled)).Succeeded);
            Assert.Equal(newId, Assert.Single(cancelled.Sent).InvoiceId);
            Assert.Equal((InvoiceStatus.Cancelled, null), await StateAsync(oldId));
            Assert.False(await OpenReviewNoticeAsync(world, oldId));
        });
    }

    // The old invoice is issued, then the whole order is cancelled and the new draft stops for that: the order never reads as one
    // that needs no invoice while E-Faturam holds the old one.
    [PostgreSqlFact]
    public async Task Redraft_AnOrderWhoseOldInvoiceIsIssued_NeverReadsAsOneThatNeedsNoInvoice()
    {
        var world = NewWorld("redraft-cancelled-order");
        await WithWorldAsync(world, async () =>
        {
            var oldId = await UncertainInvoiceOfAChangedOrderAsync(world, "unknown", "receiver");
            var newId = await RedraftedAsync(world, oldId);
            Assert.Equal(InvoiceReplacedDraftRead.FoundCode, (await RunAsync(world, InvoicingJobTypes.InvoiceSubmit, newId, OldInvoiceIs(ProviderSays("ACCEPTED")))).ErrorCode);
            await using (var db = fixture.CreateContext())
            {
                await db.Invoices.Where(x => x.Id == newId).ExecuteUpdateAsync(x => x.SetProperty(i => i.LastErrorCode, InvoiceNoInvoiceDuePolicy.CancelledCode));
                await db.ShipmentPackages.Where(x => x.Id == world.Package.Id).ExecuteUpdateAsync(x => x.SetProperty(p => p.Status, ShipmentPackageStatus.Cancelled));
            }
            Assert.Equal((null, "creation-refused"), await CancelledRowAsync());
            await using (var db = fixture.CreateContext())
                await db.Invoices.Where(x => x.Id == oldId).ExecuteUpdateAsync(x => x.SetProperty(i => i.Status, InvoiceStatus.Cancelled).SetProperty(i => i.LastErrorCode, (string?)null));
            Assert.Equal(("CANCELLED", null), await CancelledRowAsync());

            async Task<(string?, string?)> CancelledRowAsync()
            {
                await using var read = fixture.CreateContext();
                var row = Assert.Single((await Service(read, world).WorkspacePageAsync(world.Tenant.Id, new InvoiceWorkspacePageQuery(PageNumber: 1, PageSize: 50, Tab: InvoiceNoInvoiceDuePolicy.CancelledTab), CancellationToken.None)).Items);
                return (row.NoInvoiceDue, row.ReviewReason);
            }
        });
    }

    private async Task<(InvoiceStatus, string?)> StateAsync(Guid invoiceId)
    {
        var invoice = await StoredInvoiceAsync(invoiceId);
        return (invoice.Status, invoice.LastErrorCode);
    }

    private Task<bool> OpenReviewNoticeAsync(World world, Guid invoiceId)
    {
        var stem = InvoiceProblemNoticePolicy.KeyStem(invoiceId, InvoiceProblemNoticePolicy.State.ReviewRequired);
        return ReadAsync(read => read.PanelNotifications.AnyAsync(x => x.TenantId == world.Tenant.Id && x.ClientKey.StartsWith(stem) && x.Severity == PanelNotificationSeverities.Warning));
    }

    // Every day for a month the old invoice is read, by the reference its late answer left too; found, only its own record moves.
    [PostgreSqlFact]
    public async Task Redraft_WatchesTheOldInvoiceDaily_AndNeverWritesTheNewOne()
    {
        var world = NewWorld("redraft-watch");
        await WithWorldAsync(world, async () =>
        {
            var oldId = await UncertainInvoiceOfAChangedOrderAsync(world, "unknown", "amount");
            var newId = await RedraftedAsync(world, oldId);
            Assert.True((await RunAsync(world, InvoicingJobTypes.InvoiceSubmit, newId, OldInvoiceIs(NotAtProvider))).Succeeded);
            var before = await StoredInvoiceAsync(newId);

            await ScanAsync(world, fixture.Now);
            Assert.Single(await WatchJobsAsync(world, oldId));
            Assert.True((await RunAsync(world, InvoicingJobTypes.InvoiceReconcile, oldId, OldInvoiceIs(NotAtProvider))).Succeeded);
            Assert.Equal(InvoiceStatus.CancelledLocal, (await StoredInvoiceAsync(oldId)).Status);

            await using (var db = fixture.CreateContext())
                await db.InvoiceSubmissionAttempts.Where(x => x.InvoiceId == oldId).ExecuteUpdateAsync(x => x.SetProperty(a => a.ExternalReference, "own-reference-7"));
            var late = new SubmissionPorts { Status = reference => reference == "own-reference-7" ? ProviderSays("ACCEPTED") : NotAtProvider };
            Assert.Equal(InvoiceReplacedDraftRead.FoundCode, (await RunAsync(world, InvoicingJobTypes.InvoiceReconcile, oldId, late)).ErrorCode);
            var old = await StoredInvoiceAsync(oldId);
            Assert.Equal((InvoiceStatus.ManualReview, InvoiceReplacedDraftRead.FoundCode, "own-reference-7", "REPLACED"), (old.Status, old.LastErrorCode, old.ExternalReference, old.SequencePurpose));
            Assert.True(await ReadAsync(read => read.PanelNotifications.AnyAsync(x => x.TenantId == world.Tenant.Id && x.Message.Contains("kapatılan eski faturası"))));
            var after = await StoredInvoiceAsync(newId);
            Assert.Equal((before.Status, before.Version, before.ExternalReference, before.InvoiceNumber), (after.Status, after.Version, after.ExternalReference, after.InvoiceNumber));
            Assert.True(await OpenReviewNoticeAsync(world, oldId));
            // K2-4: the new invoice's own row carries the warning in İncelenecekler.
            var warned = Assert.Single((await ReviewTabAsync()).Items);
            Assert.Equal((InvoiceReviewPolicy.ReplacedInvoiceFound, (Guid?)newId), (warned.ReviewReason, warned.InvoiceId));
            Assert.Contains("eski faturası da E-Faturam'da kesilmiş görünüyor", warned.ReviewReasonHelp, StringComparison.Ordinal);

            // Found, it is read on (from the day it was found, whatever the age of the replacement): "not found", and another of its
            // references cancelled, change nothing; its own "cancelled" closes the record and the notice.
            await using (var db = fixture.CreateContext())
                await db.AuditLogs.Where(x => x.TenantId == world.Tenant.Id && x.Action == InvoiceReplacedDraftRead.AuditAction).ExecuteUpdateAsync(x => x.SetProperty(a => a.CreatedAt, fixture.Now.AddDays(-40)));
            await FinishWatchJobsAsync();
            await ScanAsync(world, fixture.Now.AddDays(1));
            Assert.Equal(2, (await WatchJobsAsync(world, oldId)).Count);
            Assert.True((await RunAsync(world, InvoicingJobTypes.InvoiceReconcile, oldId, OldInvoiceIs(NotAtProvider))).Succeeded);
            var otherOnly = new SubmissionPorts { Status = reference => reference == "own-reference-7" ? NotAtProvider : ProviderSays("CANCELLED") };
            Assert.True((await RunAsync(world, InvoicingJobTypes.InvoiceReconcile, oldId, otherOnly)).Succeeded);
            Assert.Equal((InvoiceStatus.ManualReview, InvoiceReplacedDraftRead.FoundCode), await StateAsync(oldId));
            Assert.True((await RunAsync(world, InvoicingJobTypes.InvoiceReconcile, oldId, OldInvoiceIs(ProviderSays("CANCELLED")))).Succeeded);
            Assert.Equal((InvoiceStatus.Cancelled, null), await StateAsync(oldId));
            Assert.False(await OpenReviewNoticeAsync(world, oldId));
            Assert.Empty((await ReviewTabAsync()).Items);
            await FinishWatchJobsAsync();
            await ScanAsync(world, fixture.Now.AddDays(2));
            Assert.Equal(2, (await WatchJobsAsync(world, oldId)).Count);

            // The tests run the reads themselves; the queued rows are only marked done, so the next day's scan is free to queue.
            async Task<InvoiceWorkspacePageView> ReviewTabAsync()
            {
                await using var read = fixture.CreateContext();
                return await Service(read, world).WorkspacePageAsync(world.Tenant.Id, new InvoiceWorkspacePageQuery(PageNumber: 1, PageSize: 50, Tab: InvoiceReviewPolicy.Tab), CancellationToken.None);
            }

            Task<int> FinishWatchJobsAsync() => ReadAsync(read => read.IntegrationJobs.Where(x => x.TenantId == world.Tenant.Id && x.Status == JobStatus.Pending)
                .ExecuteUpdateAsync(x => x.SetProperty(job => job.Status, JobStatus.Succeeded)));
        });
    }
}
