using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// 16 Dec 2026, the second independent review: what the panel cannot read says nothing about an issued invoice. A return in a status word the
// panel does not know, a return whose units it could not store and an order in review neither take an invoice back, close its notes nor
// send its link, whoever looks: the invoice scan, the order read or the delivery job.
public sealed partial class PostgreSqlInvoicingDeepAuditTests
{
    // The return was accepted and the invoice flagged; then the return reads as something the panel does not know. Nothing moves until a
    // known word comes, which then settles it.
    [PostgreSqlTheory]
    [InlineData("line-word", false)]
    [InlineData("line-word", true)]
    [InlineData("claim-unknown", true)]
    [InlineData("claim-word", true)]
    [InlineData("lines-not-stored", true)]
    [InlineData("quantity-not-said", true)]
    public async Task AReturnThePanelCannotRead_LeavesTheInvoiceUntilAKnownWordComes(string unreadable, bool dropped)
    {
        var seed = NewDeliveredSeed($"unread-{unreadable}-{dropped}", InvoiceStatus.Completed);
        await SeedDeliveredOrderAsync(seed, returnedA: true, returnedB: true);
        try
        {
            await ScanAsync(seed);
            if (dropped) await ReadOrderAsync(seed, "Delivered");
            var flagged = await WhatTheOwnerSeesAsync(seed);
            Assert.StartsWith($"{InvoiceStatus.AdjustmentRequired}/{AdjustmentCode}", flagged, StringComparison.Ordinal);

            await MakeReturnUnreadableAsync(seed, unreadable);
            await ScanAsync(seed);
            if (dropped) await ReadOrderAsync(seed, "Delivered");
            await ScanAsync(seed);
            Assert.Equal((0, flagged), (await RunQueuedDeliveriesAsync(seed), await WhatTheOwnerSeesAsync(seed)));

            if (unreadable is "lines-not-stored" or "quantity-not-said") return;
            await TakeReturnBackAsync(seed, "rejected");
            await ScanAsync(seed);
            Assert.Equal((dropped ? 1 : 0, (InvoiceStatus.Completed, (string?)null)), (await RunQueuedDeliveriesAsync(seed), await InvoiceStateAsync(seed)));
        }
        finally
        {
            await DeleteReadTenantAsync(seed);
        }
    }

    // An unreadable return flags nothing either: the invoice of a kept order stays as it is, and its dropped link waits for the word.
    [PostgreSqlFact]
    public async Task AReturnThePanelCannotRead_FlagsNothingAndKeepsTheDroppedLinkWaiting()
    {
        var seed = NewDeliveredSeed("unread-new", InvoiceStatus.Completed);
        await SeedDeliveredOrderAsync(seed, returnedA: true, returnedB: true);
        try
        {
            await MakeReturnUnreadableAsync(seed, "line-word");
            await ScanAsync(seed);
            await ReadOrderAsync(seed, "Delivered");
            await ScanAsync(seed);
            Assert.Equal((0, "Completed/ issues=[] bells=[]"), (await RunQueuedDeliveriesAsync(seed), await WhatTheOwnerSeesAsync(seed)));

            await TakeReturnBackAsync(seed, "rejected");
            await ReadOrderAsync(seed, "Delivered");
            Assert.Equal((1, (InvoiceStatus.Completed, (string?)null)), (await RunQueuedDeliveriesAsync(seed), await InvoiceStateAsync(seed)));
        }
        finally
        {
            await DeleteReadTenantAsync(seed);
        }
    }

    // The job was queued while the sale stood; the return became unreadable before the worker took it. Nor does a later scan queue another.
    [PostgreSqlFact]
    public async Task AQueuedLink_IsNotSentOnceTheReturnCannotBeRead()
    {
        var seed = NewDeliveredSeed("unread-queued", InvoiceStatus.Completed);
        await SeedDeliveredOrderAsync(seed, returnedA: true, returnedB: true);
        try
        {
            await ScanAsync(seed);
            await ReadOrderAsync(seed, "Delivered");
            await TakeReturnBackAsync(seed, "rejected");
            await ScanAsync(seed);
            await MakeReturnUnreadableAsync(seed, "line-word");
            Assert.Equal(0, await RunQueuedDeliveriesAsync(seed));
            await EndDeliveryJobsAsync(seed);

            await using (var db = fixture.CreateContext())
                await db.MarketplaceDeliveryStates.Where(state => state.TenantId == seed.Tenant.Id).ExecuteUpdateAsync(set => set.SetProperty(state => state.UpdatedAt, fixture.Now.AddHours(-1)));
            await ScanAsync(seed);
            Assert.Equal(0, await RunQueuedDeliveriesAsync(seed));
            await using var check = fixture.CreateContext();
            Assert.Equal(1, await check.IntegrationJobs.CountAsync(job => job.TenantId == seed.Tenant.Id && job.JobType == InvoicingJobTypes.MarketplaceDelivery));
        }
        finally
        {
            await DeleteReadTenantAsync(seed);
        }
    }

    // The open notes: "İade Belgesi Gerekli" of a partial return, the adjustment notice of an invoice in the owner's review.
    [PostgreSqlTheory]
    [InlineData(InvoiceStatus.Completed, InvoiceReturnAdjustmentPolicy.ReturnDocumentRequiredCode)]
    [InlineData(InvoiceStatus.ManualReview, AdjustmentCode)]
    public async Task AReturnThePanelCannotRead_ClosesNoNote(InvoiceStatus status, string code)
    {
        var seed = NewDeliveredSeed($"unread-note-{(int)status}", status);
        if (status == InvoiceStatus.ManualReview) seed.Invoice.LastErrorCode = "PLATFORM_INVOICE_ALREADY_PRESENT";
        await SeedDeliveredOrderAsync(seed, returnedA: true, returnedB: status == InvoiceStatus.ManualReview);
        try
        {
            await ScanAsync(seed);
            var noted = await WhatTheOwnerSeesAsync(seed);
            Assert.Contains($"issues=[{code}:", noted, StringComparison.Ordinal);

            await MakeReturnUnreadableAsync(seed, "line-word");
            await ScanAsync(seed);
            Assert.Equal(noted, await WhatTheOwnerSeesAsync(seed));
        }
        finally
        {
            await DeleteReadTenantAsync(seed);
        }
    }

    // One of two returned products becomes unreadable: the note that names both is not rewritten to the other one.
    [PostgreSqlFact]
    public async Task AReturnThePanelCannotRead_LeavesTheNoteOfTheOtherProductsAsItIs()
    {
        var seed = NewDeliveredSeed("unread-one-of-two", InvoiceStatus.Completed);
        var lines = new[] { NewOrderLine(seed, "A", 40m), NewOrderLine(seed, "B", 40m), NewOrderLine(seed, "C", 40m) };
        await SeedAsync(seed, db =>
        {
            AddDelivered(db, seed, NewDeliveryState(seed, "CONFIRMED"));
            db.OrderLines.AddRange(lines);
            db.InvoiceLines.AddRange(lines.Select((line, index) => NewInvoiceLine(seed, line, index + 1)));
            AddApprovedReturn(db, seed, (lines[0], 1m), (lines[1], 2m));
        });
        try
        {
            await ScanAsync(seed);
            var note = await ReturnNoteAsync(seed);
            Assert.Contains("2 ürünün iadesi kabul edildi (line-", note, StringComparison.Ordinal);
            await using (var db = fixture.CreateContext())
                await db.ReturnLines.Where(line => line.TenantId == seed.Tenant.Id && line.OrderLineId == lines[1].Id).ExecuteUpdateAsync(set => set.SetProperty(line => line.RawStatus, "RefundInProgress"));
            await ScanAsync(seed);
            Assert.Equal(note, await ReturnNoteAsync(seed));
        }
        finally
        {
            await DeleteReadTenantAsync(seed);
        }
    }

    // The marketplace calls a delivered package cancelled and shows no invoice, in one read: the panel refuses that status and puts the order
    // in review. No link goes out, whatever the order said before.
    [PostgreSqlTheory]
    [InlineData("DELIVERED", InvoiceStatus.Completed)]
    [InlineData("CANCELLED", InvoiceStatus.AdjustmentRequired)]
    public async Task AReadThatCallsADeliveredPackageCancelled_SendsNoLink(string orderStatus, InvoiceStatus status)
    {
        var seed = NewDeliveredSeed($"cancel-conflict-{orderStatus}", status);
        seed.Order.DerivedStatus = orderStatus;
        if (status == InvoiceStatus.AdjustmentRequired) seed.Invoice.LastErrorCode = AdjustmentCode;
        await SeedDeliveredOrderAsync(seed, returnedA: false, returnedB: false);
        try
        {
            var before = await InvoiceStateAsync(seed);
            await ReadOrderAsync(seed, "Cancelled");
            await ScanAsync(seed);
            Assert.Equal((0, before), (await RunQueuedDeliveriesAsync(seed), await InvoiceStateAsync(seed)));
        }
        finally
        {
            await DeleteReadTenantAsync(seed);
        }
    }

    // The same from a read of the package alone (Trendyol's invoice check), which stores no status: the order's own read decides. Returned, and
    // UnDeliveredAndReturned (the parcel came back to the seller), are the same as cancelled here.
    [PostgreSqlTheory]
    [InlineData("Cancelled")]
    [InlineData("Returned")]
    [InlineData("UnDeliveredAndReturned")]
    public async Task APackageReadThatCallsThePackageCancelledOrReturned_SendsNoLink(string packageStatus)
    {
        var seed = NewDeliveredSeed($"cancel-package-read-{packageStatus}", InvoiceStatus.Completed);
        await SeedDeliveredOrderAsync(seed, returnedA: false, returnedB: false);
        try
        {
            await ReadPackageAloneAsync(seed, packageStatus);
            Assert.Equal((0, (InvoiceStatus.Completed, (string?)null)), (await RunQueuedDeliveriesAsync(seed), await InvoiceStateAsync(seed)));
        }
        finally
        {
            await DeleteReadTenantAsync(seed);
        }
    }

    // A PARTIAL return is not that: its package is still Delivered and the sale stands, so the link the marketplace dropped goes out again
    // (owner, 5 Nov 2026). This pins the other side of the Returned rule above.
    [PostgreSqlFact]
    public async Task APackageReadOfAPartialReturn_StillSendsTheLink()
    {
        var seed = NewDeliveredSeed("partial-package-read", InvoiceStatus.Completed);
        await SeedDeliveredOrderAsync(seed, returnedA: true, returnedB: false);
        try
        {
            await ReadPackageAloneAsync(seed, "Delivered");
            Assert.Equal((1, (InvoiceStatus.Completed, (string?)null)), (await RunQueuedDeliveriesAsync(seed), await InvoiceStateAsync(seed)));
        }
        finally
        {
            await DeleteReadTenantAsync(seed);
        }
    }

    private async Task ReadPackageAloneAsync(Seed seed, string packageStatus)
    {
        await using var db = fixture.CreateContext();
        var service = new OrderIngestionService(db, new IssueRecorder(db), new SyncCursorStore(db), fixture.TimeProvider, NewBillingService(db, OpenWrites), new JobRunContext());
        await service.MergeMarketplaceInvoiceState(await db.ShipmentPackages.SingleAsync(package => package.Id == seed.Package.Id), RemoteWithoutTheInvoice(seed, packageStatus).Packages[0], CancellationToken.None, "reconciliation");
        await db.SaveChangesAsync();
    }

    // What the panel can read of the claims of one order (InvoiceSaleMeasure.Clear). The return of line A is accepted in every shape (and of line B
    // unless said otherwise); the shape then changes one claim or line. Clear false: what the order says cannot be read, so nothing moves.
    [PostgreSqlTheory]
    [InlineData("other-claim-unreadable", false)]
    [InlineData("claim-unknown-no-lines", false)]
    [InlineData("claim-unknown-known-line-word", false)]
    [InlineData("stored-line-with-open-quantity-notice", true)]
    [InlineData("unstored-line-notice-open", false)]
    [InlineData("unstored-line-notice-closed-for-age", false)]
    [InlineData("unstored-line-notice-closed-by-its-read", true)]
    [InlineData("exchange-in-unknown-word", true)]
    [InlineData("issue-created-raw", true)]
    [InlineData("partial-pending-open", true)]
    public async Task TheClaimsOfAnOrder_AreReadClearOnlyWhenEveryReturnCanBeRead(string shape, bool clear)
    {
        var seed = NewDeliveredSeed($"claim-shape-{shape}", InvoiceStatus.Completed);
        await SeedDeliveredOrderAsync(seed, returnedA: true, returnedB: shape != "stored-line-with-open-quantity-notice");
        try
        {
            await using (var db = fixture.CreateContext())
            {
                var claim = await db.ReturnClaims.SingleAsync(x => x.TenantId == seed.Tenant.Id);
                var lines = await db.ReturnLines.Where(x => x.TenantId == seed.Tenant.Id).ToListAsync();
                switch (shape)
                {
                    case "other-claim-unreadable":
                        AddApprovedReturn(db, seed, (await db.OrderLines.FirstAsync(x => x.OrderId == seed.Order.Id), 1m));
                        await db.SaveChangesAsync();
                        await db.ReturnLines.Where(x => x.TenantId == seed.Tenant.Id && x.ClaimId != claim.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.RawStatus, "RefundInProgress"));
                        break;
                    // The claim itself reads Unknown: with no line, and with a line word the panel does know.
                    case "claim-unknown-no-lines": db.ReturnLines.RemoveRange(lines); claim.Status = ReturnClaimStatus.Unknown; claim.RawStatus = "X"; break;
                    case "claim-unknown-known-line-word": foreach (var line in lines) line.RawStatus = "WaitingInAction"; claim.Status = ReturnClaimStatus.Unknown; claim.RawStatus = "X"; break;
                    // The quantity notice of a line that is stored is not a missing line.
                    case "stored-line-with-open-quantity-notice":
                        db.OperationalIssues.Add(new OperationalIssue { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, DedupeKey = ReturnIngestionService.ReturnLineQuantityIssueKey(claim.ConnectionId, claim.ExternalClaimId, lines[0].ExternalLineId), Code = "RETURN_LINE_QUANTITY_UNKNOWN", Summary = "x", Status = IssueStatus.Open, FirstSeenAt = fixture.Now, LastSeenAt = fixture.Now, OccurrenceCount = 1 });
                        break;
                    // V8a-3: a missing line's notice closed only for its age says nothing new; retention keeps that row, and only that one.
                    case "unstored-line-notice-open":
                    case "unstored-line-notice-closed-for-age":
                    case "unstored-line-notice-closed-by-its-read":
                        var kind = shape.EndsWith("age", StringComparison.Ordinal) ? OperationalIssueKinds.ResolvedStale : shape.EndsWith("read", StringComparison.Ordinal) ? OperationalIssueKinds.ResolvedAuto : null;
                        var seenAt = fixture.Now.AddDays(-70);
                        db.OperationalIssues.Add(new OperationalIssue { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, DedupeKey = ReturnIngestionService.ReturnLineUnlinkedIssueKey(claim.ConnectionId, claim.ExternalClaimId, "not-stored"), Code = ReturnIngestionService.ReturnLineUnlinkedCode, Summary = "x", Status = kind is null ? IssueStatus.Open : IssueStatus.Resolved, ResolutionKind = kind, ResolvedAt = kind is null ? null : seenAt, FirstSeenAt = seenAt, LastSeenAt = seenAt, OccurrenceCount = 1 });
                        await db.SaveChangesAsync();
                        // The pass runs over every tenant: taken back, so the other tests' records stay.
                        await using (var transaction = await db.Database.BeginTransactionAsync())
                        {
                            await new OperationalIssueRetentionService(db, fixture.TimeProvider).DeleteResolvedAsync(TimeSpan.FromDays(30), CancellationToken.None);
                            Assert.Equal(!clear, await db.OperationalIssues.AsNoTracking().AnyAsync(issue => issue.TenantId == seed.Tenant.Id && issue.Code == ReturnIngestionService.ReturnLineUnlinkedCode));
                            await transaction.RollbackAsync();
                        }
                        break;
                    case "exchange-in-unknown-word": foreach (var line in lines) line.RawStatus = "ExchangeShipped"; claim.ResolvedWith = "CHANGE"; break;
                    case "issue-created-raw": foreach (var line in lines) line.RawStatus = "Rejected"; claim.Status = ReturnClaimStatus.Rejected; claim.RawStatus = "ISSUE_CREATED"; break;
                    case "partial-pending-open": foreach (var line in lines) line.RawStatus = null; claim.Status = ReturnClaimStatus.ActionRequired; claim.RawStatus = "PARTIAL_LINE_DECISION_PENDING"; break;
                }
                await db.SaveChangesAsync();
            }
            await using var check = fixture.CreateContext();
            var sale = await InvoiceSaleMeasure.ReadAsync(check, await check.Invoices.SingleAsync(x => x.Id == seed.Invoice.Id), CancellationToken.None);
            Assert.Equal(clear, sale.Clear);
        }
        finally
        {
            await DeleteReadTenantAsync(seed);
        }
    }

    // An order in review for a status word the panel does not know: its dropped link waits, and goes out with the read that knows the status.
    [PostgreSqlTheory]
    [InlineData(InvoiceStatus.Completed)]
    [InlineData(InvoiceStatus.MarketplacePending)]
    public async Task AnOrderInReview_KeepsItsDroppedLinkWaiting(InvoiceStatus status)
    {
        var seed = NewDeliveredSeed($"order-review-{(int)status}", status);
        (seed.Order.DerivedStatus, seed.Package.Status, seed.Package.RawStatus) = ("MANUAL_REVIEW", ShipmentPackageStatus.ManualReview, "SomethingNew");
        await SeedDeliveredOrderAsync(seed, returnedA: false, returnedB: false);
        try
        {
            await ReadOrderAsync(seed, "SomethingNew");
            await using (var db = fixture.CreateContext())
            {
                Assert.Equal("MANUAL_REVIEW", (await db.Orders.AsNoTracking().SingleAsync(order => order.Id == seed.Order.Id)).DerivedStatus);
                await db.MarketplaceDeliveryStates.Where(state => state.TenantId == seed.Tenant.Id).ExecuteUpdateAsync(set => set.SetProperty(state => state.UpdatedAt, fixture.Now.AddHours(-1)));
            }
            await ScanAsync(seed);
            Assert.Equal((0, status), (await RunQueuedDeliveriesAsync(seed), (await InvoiceStateAsync(seed)).Status));

            await ReadOrderAsync(seed, "Delivered");
            Assert.Equal((1, (InvoiceStatus.Completed, (string?)null)), (await RunQueuedDeliveriesAsync(seed), await InvoiceStateAsync(seed)));
        }
        finally
        {
            await DeleteReadTenantAsync(seed);
        }
    }

    // A full return that shrinks to a partial one: the scan that takes the invoice back opens "İade Belgesi Gerekli" itself.
    [PostgreSqlFact]
    public async Task AFullReturnThatBecomesPartial_GetsItsReturnNoteInTheSameScan()
    {
        var seed = NewDeliveredSeed("full-to-partial", InvoiceStatus.Completed);
        await SeedDeliveredOrderAsync(seed, returnedA: true, returnedB: true);
        try
        {
            await ScanAsync(seed);
            await ReadOrderAsync(seed, "Delivered");
            await using (var db = fixture.CreateContext())
            {
                var lineB = await db.OrderLines.Where(line => line.TenantId == seed.Tenant.Id && line.ExternalLineId == "B").Select(line => line.Id).SingleAsync();
                await db.ReturnLines.Where(line => line.TenantId == seed.Tenant.Id && line.OrderLineId == lineB).ExecuteUpdateAsync(set => set.SetProperty(line => line.RawStatus, "Rejected"));
            }
            await ScanAsync(seed);
            var note = await ReturnNoteAsync(seed);
            Assert.Contains("1 ürünün iadesi kabul edildi (line-A)", note, StringComparison.Ordinal);
            Assert.Equal((1, (InvoiceStatus.Completed, (string?)null)), (await RunQueuedDeliveriesAsync(seed), await InvoiceStateAsync(seed)));
            await EndDeliveryJobsAsync(seed);

            await ScanAsync(seed);
            Assert.Equal((note.Replace(OnItsWay, Delivered, StringComparison.Ordinal), 1), (await ReturnNoteAsync(seed), await OpenIssuesAsync(seed)));
        }
        finally
        {
            await DeleteReadTenantAsync(seed);
        }
    }

    // The order read is stored and the process ends before its dropped link is settled: the order's next read (the job's own retry, the
    // next page, the invoice check) sends it. The invoice scan leaves a completed invoice alone.
    [PostgreSqlFact]
    public async Task AnOrderReadThatEndsBeforeItsLinkIsSettled_IsGoneOnWithByTheNextRead()
    {
        var seed = NewDeliveredSeed("stop-between", InvoiceStatus.Completed);
        await SeedDeliveredOrderAsync(seed, returnedA: false, returnedB: false);
        try
        {
            await using (var db = fixture.CreateContextWith(new StopAfterFirstSave()))
            {
                var service = new OrderIngestionService(db, new IssueRecorder(db), new SyncCursorStore(db), fixture.TimeProvider, NewBillingService(db, OpenWrites), new JobRunContext());
                await Assert.ThrowsAsync<IOException>(() => service.UpsertOrder(seed.Tenant.Id, seed.Marketplace.Id, RemoteWithoutTheInvoice(seed, "Delivered"), CancellationToken.None));
            }
            await ScanAsync(seed);
            Assert.Equal((0, InvoiceStatus.Completed), (await RunQueuedDeliveriesAsync(seed), (await InvoiceStateAsync(seed)).Status));

            await ReadOrderAsync(seed, "Delivered");
            Assert.Equal((1, (InvoiceStatus.Completed, (string?)null)), (await RunQueuedDeliveriesAsync(seed), await InvoiceStateAsync(seed)));
        }
        finally
        {
            await DeleteReadTenantAsync(seed);
        }
    }

    private sealed class StopAfterFirstSave : SaveChangesInterceptor
    {
        private bool saved;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            saved ? throw new IOException("the process ends here") : base.SavingChangesAsync(eventData, result, cancellationToken);

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            saved |= result > 0;
            return base.SavedChangesAsync(eventData, result, cancellationToken);
        }
    }

    // The invoice's state, its open notes and the bell, as one text.
    private async Task<string> WhatTheOwnerSeesAsync(Seed seed)
    {
        var (status, code) = await InvoiceStateAsync(seed);
        await using var db = fixture.CreateContext();
        var issues = await db.OperationalIssues.AsNoTracking().Where(issue => issue.TenantId == seed.Tenant.Id && issue.Status != IssueStatus.Resolved && !issue.DedupeKey.StartsWith("return-line-"))
            .OrderBy(issue => issue.DedupeKey).Select(issue => $"{issue.Code}: {issue.Summary}").ToListAsync();
        var bells = await db.PanelNotifications.AsNoTracking().Where(row => row.TenantId == seed.Tenant.Id).OrderBy(row => row.ClientKey).Select(row => $"{row.Severity} {row.Title}").ToListAsync();
        return $"{status}/{code} issues=[{string.Join("; ", issues)}] bells=[{string.Join("; ", bells)}]";
    }

    // line-word: the claim stays Approved, its lines get a word the panel does not know. claim-unknown: the claim itself reads Unknown.
    // claim-word: a claim the panel holds as rejected, whose lines say nothing, gets such a word. lines-not-stored, quantity-not-said: an
    // accepted claim with a line the panel could not store (ReturnIngestionService.UpsertReturnLineAsync).
    private async Task MakeReturnUnreadableAsync(Seed seed, string how)
    {
        const string word = "RefundInProgress";
        await using var db = fixture.CreateContext();
        var claims = db.ReturnClaims.Where(claim => claim.TenantId == seed.Tenant.Id);
        var lines = db.ReturnLines.Where(line => line.TenantId == seed.Tenant.Id);
        switch (how)
        {
            case "line-word":
                await lines.ExecuteUpdateAsync(set => set.SetProperty(line => line.RawStatus, word));
                break;
            case "claim-unknown":
                await lines.ExecuteUpdateAsync(set => set.SetProperty(line => line.RawStatus, (string?)null));
                await claims.ExecuteUpdateAsync(set => set.SetProperty(claim => claim.Status, ReturnClaimStatus.Unknown).SetProperty(claim => claim.RawStatus, word));
                break;
            case "claim-word":
                await lines.ExecuteUpdateAsync(set => set.SetProperty(line => line.RawStatus, (string?)null));
                await claims.ExecuteUpdateAsync(set => set.SetProperty(claim => claim.Status, ReturnClaimStatus.Rejected).SetProperty(claim => claim.RawStatus, word));
                break;
            case "lines-not-stored":
                await lines.ExecuteDeleteAsync();
                break;
            default:
                var claim = await claims.SingleAsync();
                var missing = await lines.FirstAsync(line => line.Quantity == 2m);
                await lines.Where(line => line.Id == missing.Id).ExecuteDeleteAsync();
                var now = fixture.TimeProvider.GetUtcNow();
                db.OperationalIssues.Add(new OperationalIssue { Id = Guid.CreateVersion7(), TenantId = seed.Tenant.Id, DedupeKey = $"return-line-quantity:{claim.ConnectionId:N}:{claim.ExternalClaimId}:{missing.ExternalLineId}", Code = "RETURN_LINE_QUANTITY_UNKNOWN", Summary = "adet bilinmiyor", Status = IssueStatus.Open, FirstSeenAt = now, LastSeenAt = now, OccurrenceCount = 1 });
                await db.SaveChangesAsync();
                break;
        }
    }
}
