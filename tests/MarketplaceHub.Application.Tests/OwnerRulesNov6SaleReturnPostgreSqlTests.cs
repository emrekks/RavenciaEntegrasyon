using System.Text.Json;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner's rule of 6 Nov 2026 for sale invoices not issued yet, on a real database: an order returned in full gets no
// invoice and leaves the workspace's lists of work; a partly returned order is drafted for its kept units only; an
// open claim keeps its units on the invoice; returns after the approval stop the issue at the last check.
[Collection("postgres-integration")]
public sealed class OwnerRulesNov6SaleReturnPostgreSqlTests(PostgreSqlTenantIsolationFixture fixture) : IClassFixture<PostgreSqlTenantIsolationFixture>
{
    // Scan 25 Nov 2026 C-6: one package that cannot be invoiced no longer fails a preview of several with 422; it is a
    // blocked row with its reason and the confirmation never sends it.
    [PostgreSqlFact]
    public async Task APreviewOfSeveralPackagesShowsTheOneThatCannotBeInvoicedAsABlockedRow()
    {
        var seed = NewSeed("c6-preview", gross: 300m, discount: 0m);
        var line = NewLine(seed, "Tam iade ürünü", 3m, 100m);
        var claim = NewClaim(seed, ReturnClaimStatus.Approved, "Accepted");
        await SeedAsync(seed, db =>
        {
            db.OrderLines.Add(line);
            db.ReturnClaims.Add(claim);
            db.ReturnLines.Add(NewReturnLine(seed, claim, line, 3m, "Accepted"));
        });
        try
        {
            await using var db = fixture.CreateContext();
            var missing = Guid.CreateVersion7();
            var preview = await NewBillingService(db).PreviewWorkspaceInvoicesAsync(seed.Tenant.Id,
                new InvoiceWorkspacePreviewRequest([new(seed.Order.Id, seed.Package.Id, seed.Provider.Id), new(missing, Guid.CreateVersion7(), seed.Provider.Id)], true), CancellationToken.None);

            Assert.True(preview.Succeeded, preview.Error?.Message);
            Assert.Equal(2, preview.Value!.Count);
            var returned = preview.Value[0];
            Assert.False(returned.CanConfirm);
            Assert.Equal("Tüm ürünler iade edildi, fatura kesilmez.", returned.BlockedReason);
            Assert.Equal(seed.Order.OrderNumber, returned.OrderNumber);
            Assert.Empty(returned.Lines);
            Assert.False(preview.Value[1].CanConfirm);
            Assert.False(string.IsNullOrWhiteSpace(preview.Value[1].BlockedReason));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task AnOrderEveryUnitOfWhichCameBackGetsNoSaleInvoiceAndLeavesTheListsOfWork()
    {
        // Delivered, its order status not RETURNED: only the approved claim says every unit came back (live: 23 such
        // Trendyol orders without an invoice on 6 Nov 2026).
        var seed = NewSeed("nov6-full", gross: 300m, discount: 0m);
        var line = NewLine(seed, "Tam iade ürünü", 3m, 100m);
        var claim = NewClaim(seed, ReturnClaimStatus.Approved, "Accepted");
        await SeedAsync(seed, db =>
        {
            db.OrderLines.Add(line);
            db.ReturnClaims.Add(claim);
            db.ReturnLines.Add(NewReturnLine(seed, claim, line, 3m, "Accepted"));
        });

        try
        {
            await using var db = fixture.CreateContext();
            var service = NewBillingService(db);
            var preview = await service.PreviewWorkspaceInvoicesAsync(seed.Tenant.Id,
                new InvoiceWorkspacePreviewRequest([new(seed.Order.Id, seed.Package.Id, seed.Provider.Id)], true), CancellationToken.None);
            var draft = await service.CreateDraftAsync(seed.Tenant.Id,
                new CreateInvoiceCommand(seed.Order.Id, seed.Package.Id, seed.Provider.Id, null, true), "nov6-full", CancellationToken.None);

            // Owner, 1 Dec 2026: alone it is a blocked row too, naming why, so the panel asks "Bu Sipariş İçin Fatura Gerekmiyor".
            Assert.True(preview.Succeeded, preview.Error?.Message);
            var blocked = Assert.Single(preview.Value!);
            Assert.Equal(("RETURNED", false, false, "Tüm ürünler iade edildi, fatura kesilmez."), (blocked.NoInvoiceDue, blocked.NoInvoiceDueAcknowledged, blocked.CanConfirm, blocked.BlockedReason));
            Assert.Equal(InvoiceSaleReturnPolicy.FullyReturnedCode, draft.Error?.Code);
            Assert.Equal(422, draft.Error?.Status);

            var uninvoiced = await service.WorkspacePageAsync(seed.Tenant.Id, new InvoiceWorkspacePageQuery(Tab: "UNINVOICED"), CancellationToken.None);
            var invoiced = await service.WorkspacePageAsync(seed.Tenant.Id, new InvoiceWorkspacePageQuery(Tab: "INVOICED"), CancellationToken.None);
            var all = await service.WorkspacePageAsync(seed.Tenant.Id, new InvoiceWorkspacePageQuery(Tab: "ALL"), CancellationToken.None);
            var summary = await service.WorkspaceSummaryAsync(seed.Tenant.Id, CancellationToken.None);
            // Owner, 1 Dec 2026 evening: without an invoice it stays in Fatura Bekliyor as "Tam İptal" (and can be invoiced
            // after the warning); it is no review item and not in İadeler until the owner moves it there.
            var item = Assert.Single(uninvoiced.Items);
            Assert.Empty(invoiced.Items);
            Assert.Equal(item.PackageId, Assert.Single(all.Items).PackageId);
            Assert.True(item.CanCreateInvoice);
            Assert.Equal(("FATURA_BEKLIYOR", "TAM_IPTAL", "RETURNED", false), (item.InvoiceStatus, item.ReturnChip, item.NoInvoiceDue, item.MovedToReturns));
            // "Fatura Durumu" offers the chip and filters by it (server side, so the page count follows).
            Assert.Contains("CHIP:TAM_IPTAL", uninvoiced.InvoiceStatuses);
            var chipRows = await service.WorkspacePageAsync(seed.Tenant.Id, new InvoiceWorkspacePageQuery(Tab: "UNINVOICED", InvoiceStatus: "CHIP:TAM_IPTAL"), CancellationToken.None);
            Assert.Equal(item.PackageId, Assert.Single(chipRows.Items).PackageId);
            var otherChip = await service.WorkspacePageAsync(seed.Tenant.Id, new InvoiceWorkspacePageQuery(Tab: "UNINVOICED", InvoiceStatus: "CHIP:KISMI_IPTAL"), CancellationToken.None);
            Assert.Empty(otherChip.Items);
            Assert.Equal("FULL", item.SaleReturnScope);
            Assert.Equal(3m, Assert.Single(item.Lines!).ReturnedQuantity);
            Assert.Equal(1, summary.UninvoicedCount);
            Assert.Null(item.ReviewReason);
            var review = await service.WorkspacePageAsync(seed.Tenant.Id, new InvoiceWorkspacePageQuery(Tab: "REVIEW"), CancellationToken.None);
            Assert.Empty(review.Items);
            Assert.Equal((0, 0, 0), (review.ReviewCount, review.ReturnsCount, review.CancelledCount));

            // "İadeler'e Taşı": the owner moves it to İadeler by hand (audited); "Geri Al" brings it back.
            async Task<InvoiceWorkspacePageView> Tab(string tab)
            {
                await using var read = fixture.CreateContext();
                return await NewBillingService(read).WorkspacePageAsync(seed.Tenant.Id, new InvoiceWorkspacePageQuery(Tab: tab), CancellationToken.None);
            }
            var owner = Guid.CreateVersion7();
            await using (var write = fixture.CreateContext())
                Assert.Equal(new InvoiceReturnMoveResult(1, 0), (await NewBillingService(write).MoveToReturnsAsync(seed.Tenant.Id, owner, new([seed.Order.Id]), undo: false, "corr-move", CancellationToken.None)).Value);
            var moved = Assert.Single((await Tab(InvoiceNoInvoiceDuePolicy.ReturnsTab)).Items);
            Assert.Equal((true, "TAM_IPTAL"), (moved.MovedToReturns, moved.ReturnChip));
            Assert.Empty((await Tab("UNINVOICED")).Items);
            await using (var write = fixture.CreateContext())
                Assert.Equal(new InvoiceReturnMoveResult(1, 0), (await NewBillingService(write).MoveToReturnsAsync(seed.Tenant.Id, owner, new([seed.Order.Id]), undo: true, "corr-undo", CancellationToken.None)).Value);
            Assert.Empty((await Tab(InvoiceNoInvoiceDuePolicy.ReturnsTab)).Items);
            Assert.Single((await Tab("UNINVOICED")).Items);
            await using (var check = fixture.CreateContext())
                Assert.Equal(["INVOICE_RETURN_MOVED", "INVOICE_RETURN_MOVE_UNDONE"], (await check.AuditLogs.AsNoTracking().Where(x => x.TenantId == seed.Tenant.Id && x.ActorUserId == owner).OrderBy(x => x.CreatedAt).Select(x => x.Action).ToListAsync()));

            await using (var verification = fixture.CreateContext())
                Assert.False(await verification.Invoices.AnyAsync(invoice => invoice.TenantId == seed.Tenant.Id));

            // With the owner's "Yine de Kes" the preview and the draft cover the whole sale, and the acknowledgement stays on
            // the invoice: the last check before issuing lets the returns through, but only for this invoice.
            var acknowledgedPreview = await service.PreviewWorkspaceInvoicesAsync(seed.Tenant.Id,
                new InvoiceWorkspacePreviewRequest([new(seed.Order.Id, seed.Package.Id, seed.Provider.Id, AcknowledgeNoInvoiceDue: true)], true), CancellationToken.None);
            var shown = Assert.Single(acknowledgedPreview.Value!);
            Assert.Equal(("RETURNED", true, 300m), (shown.NoInvoiceDue, shown.NoInvoiceDueAcknowledged, shown.PayableTotal));
            Assert.Empty(shown.ReturnedLines ?? []);
            var acknowledged = await service.CreateDraftAsync(seed.Tenant.Id,
                new CreateInvoiceCommand(seed.Order.Id, seed.Package.Id, seed.Provider.Id, null, true, AcknowledgeNoInvoiceDue: true), "nov6-full-ack", CancellationToken.None);
            Assert.True(acknowledged.Succeeded, acknowledged.Error?.Message);
            Assert.Equal(300m, acknowledged.Value!.PayableTotal);
            await using (var verification = fixture.CreateContext())
            {
                var invoice = await verification.Invoices.AsNoTracking().SingleAsync(x => x.Id == acknowledged.Value.Id);
                Assert.NotNull(invoice.NoInvoiceDueAcknowledgedAt);
                Assert.NotEqual(InvoiceSaleReturnPolicy.FullyReturnedCode, (await InvoicePreIssueCheck.CheckAsync(verification, invoice, CancellationToken.None))?.Code);
            }
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // Review 1 Dec 2026 (money): a partly returned order whose totals still hold the returned unit and carry a discount no
    // line explains is refused ("İndirim satırlara dağıtılamadı"): the share rule gave 135 for 250 − 25 with one 100 unit
    // back, but which line carried the 25 is unknown. Nothing is drafted; the row shows the marketplace's own amount.
    [PostgreSqlFact]
    public async Task APartlyReturnedOrderWithAnUnplacedDiscountIsRefusedNotGuessed()
    {
        var seed = NewSeed("dec1-partial-discount", gross: 250m, discount: 25m);
        var first = NewLine(seed, "Kısmi iade ürünü", 2m, 100m);
        var second = NewLine(seed, "Kalan ürün", 1m, 50m);
        var claim = NewClaim(seed, ReturnClaimStatus.Approved, "Accepted");
        await SeedAsync(seed, db =>
        {
            db.OrderLines.AddRange(first, second);
            db.ReturnClaims.Add(claim);
            db.ReturnLines.Add(NewReturnLine(seed, claim, first, 1m, "Accepted"));
        });
        try
        {
            await using var db = fixture.CreateContext();
            var service = NewBillingService(db);
            var previewed = await service.PreviewWorkspaceInvoicesAsync(seed.Tenant.Id,
                new InvoiceWorkspacePreviewRequest([new(seed.Order.Id, seed.Package.Id, seed.Provider.Id)], true), CancellationToken.None);
            // Nothing to approve and no amount shown as it stands. Since 27 Dec 2026 it is a row and no refusal: including the returned unit
            // can open it (InvoicingWorkspaceWorkflowCharacterizationPostgreSqlTests.RemovedUnits).
            var asked = Assert.Single(previewed.Value!);
            Assert.Equal((false, 0m, 0), (asked.CanConfirm, asked.PayableTotal, asked.Lines.Count));
            var draft = await service.CreateDraftAsync(seed.Tenant.Id,
                new CreateInvoiceCommand(seed.Order.Id, seed.Package.Id, seed.Provider.Id, null, true), "dec1-partial-discount", CancellationToken.None);
            Assert.Equal((InvoiceSaleReturnPolicy.DiscountNotAllocatableCode, 422), (draft.Error?.Code, draft.Error?.Status));
            var item = Assert.Single((await service.WorkspacePageAsync(seed.Tenant.Id, new InvoiceWorkspacePageQuery(Tab: "UNINVOICED"), CancellationToken.None)).Items);
            Assert.Equal(225m, item.Amount);
            Assert.Equal(InvoiceSaleReturnPolicy.DiscountNotAllocatableCode, item.IssueBlockCode);
            Assert.False(await db.Invoices.AnyAsync(invoice => invoice.TenantId == seed.Tenant.Id));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // A cancelled line and a discount: A 100 with its own 20 discount, B 100 cancelled, the marketplace's totals still 200/20/180.
    // The share rule issued 90; the truth is 80; the line data cannot tell, so nothing is issued.
    [PostgreSqlFact]
    public async Task APartlyCancelledOrderWithAnUnplacedDiscountIsRefusedNotGuessed()
    {
        var seed = NewSeed("dec1-pcan-discount", gross: 200m, discount: 20m);
        var kept = NewLine(seed, "İndirimli kalan ürün", 1m, 100m);
        var gone = NewLine(seed, "İptal edilen ürün", 1m, 100m);
        gone.CancelledQuantity = 1m;
        await SeedAsync(seed, db => db.OrderLines.AddRange(kept, gone));
        try
        {
            await using var db = fixture.CreateContext();
            var service = NewBillingService(db);
            var asked = Assert.Single((await service.PreviewWorkspaceInvoicesAsync(seed.Tenant.Id,
                new InvoiceWorkspacePreviewRequest([new(seed.Order.Id, seed.Package.Id, seed.Provider.Id)], true), CancellationToken.None)).Value!);
            Assert.Equal((false, 0m, 0), (asked.CanConfirm, asked.PayableTotal, asked.Lines.Count));
            Assert.Equal(InvoiceSaleReturnPolicy.DiscountNotAllocatableCode, (await service.CreateDraftAsync(seed.Tenant.Id,
                new CreateInvoiceCommand(seed.Order.Id, seed.Package.Id, seed.Provider.Id, null, true), "dec1-pcan-discount", CancellationToken.None)).Error?.Code);
            // Fatura Bekleyen says why before anyone tries, and no record was created for it.
            var row = Assert.Single((await service.WorkspacePageAsync(seed.Tenant.Id, new InvoiceWorkspacePageQuery(Tab: "UNINVOICED"), CancellationToken.None)).Items);
            Assert.Equal(InvoiceSaleReturnPolicy.DiscountNotAllocatableCode, row.IssueBlockCode);
            Assert.False(await db.Invoices.AnyAsync(invoice => invoice.TenantId == seed.Tenant.Id));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task APartlyReturnedOrderIsDraftedForItsKeptUnitsOnly()
    {
        // Three items: a line of 2 with 1 returned and kept 1, and a line of 1 kept; 250, no discount: the kept units, exact.
        var seed = NewSeed("nov6-partial", gross: 250m, discount: 0m);
        var first = NewLine(seed, "Kısmi iade ürünü", 2m, 100m);
        var second = NewLine(seed, "Kalan ürün", 1m, 50m);
        var claim = NewClaim(seed, ReturnClaimStatus.Approved, "Accepted");
        await SeedAsync(seed, db =>
        {
            db.OrderLines.AddRange(first, second);
            db.ReturnClaims.Add(claim);
            db.ReturnLines.Add(NewReturnLine(seed, claim, first, 1m, "Accepted"));
        });

        try
        {
            await using var db = fixture.CreateContext();
            var service = NewBillingService(db);
            var previewed = await service.PreviewWorkspaceInvoicesAsync(seed.Tenant.Id,
                new InvoiceWorkspacePreviewRequest([new(seed.Order.Id, seed.Package.Id, seed.Provider.Id)], true), CancellationToken.None);
            Assert.True(previewed.Succeeded, previewed.Error?.Message);
            var preview = Assert.Single(previewed.Value!);
            Assert.Equal(150m, preview.PayableTotal);
            Assert.Equal([1m, 1m], preview.Lines.Select(line => line.Quantity));
            var returned = Assert.Single(preview.ReturnedLines!);
            Assert.Equal(("Kısmi iade ürünü", 2m, 1m), (returned.Description, returned.Quantity, returned.ReturnedQuantity));
            // Still to invoice, with the returned item named.
            var uninvoiced = await service.WorkspacePageAsync(seed.Tenant.Id, new InvoiceWorkspacePageQuery(Tab: "UNINVOICED"), CancellationToken.None);
            var item = Assert.Single(uninvoiced.Items);
            Assert.True(item.CanCreateInvoice);
            Assert.Equal("PARTIAL", item.SaleReturnScope);
            Assert.Equal("İade edilen ürünler, fatura önizlemesinde dahil etmezsen faturaya girmez: Kısmi iade ürünü (1 adet).", item.SaleReturnNote);
            Assert.Equal([1m, 0m], item.Lines!.OrderByDescending(line => line.UnitPrice).Select(line => line.ReturnedQuantity));
            // The amount column shows what the invoice will carry: the kept units' total, not the order's 250.
            Assert.Equal(150m, item.Amount);
            Assert.Null(item.IssueBlockCode);

            var draft = await service.CreateDraftAsync(seed.Tenant.Id,
                new CreateInvoiceCommand(seed.Order.Id, seed.Package.Id, seed.Provider.Id, null, true), "nov6-partial", CancellationToken.None);
            Assert.True(draft.Succeeded, draft.Error?.Message);
            Assert.Equal(preview.PayableTotal, draft.Value!.PayableTotal);
            Assert.Equal(preview.TaxTotal, draft.Value.TaxTotal);
            await using var verification = fixture.CreateContext();
            var lines = await verification.InvoiceLines.Where(line => line.TenantId == seed.Tenant.Id).OrderBy(line => line.LineSequence).ToListAsync();
            // The lines follow the order lines' id order, which a version 7 id does not fix within one millisecond.
            Assert.Equal([(first.Id, 1m), (second.Id, 1m)], lines.Select(line => (line.OrderLineId!.Value, line.Quantity)).OrderBy(line => line.Value == second.Id));
            Assert.Equal(150m, lines.Sum(line => line.LineTotal));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task AnOpenOrRejectedClaimKeepsItsUnitsOnTheInvoice()
    {
        var seed = NewSeed("nov6-open", gross: 300m, discount: 0m);
        var line = NewLine(seed, "Açık talep ürünü", 3m, 100m);
        var open = NewClaim(seed, ReturnClaimStatus.Requested, "Created");
        var rejected = NewClaim(seed, ReturnClaimStatus.Rejected, "Rejected");
        await SeedAsync(seed, db =>
        {
            db.OrderLines.Add(line);
            db.ReturnClaims.AddRange(open, rejected);
            db.ReturnLines.AddRange(NewReturnLine(seed, open, line, 1m, "Created"), NewReturnLine(seed, rejected, line, 1m, "Rejected"));
        });

        try
        {
            await using var db = fixture.CreateContext();
            var previewed = await NewBillingService(db).PreviewWorkspaceInvoicesAsync(seed.Tenant.Id,
                new InvoiceWorkspacePreviewRequest([new(seed.Order.Id, seed.Package.Id, seed.Provider.Id)], true), CancellationToken.None);
            Assert.True(previewed.Succeeded, previewed.Error?.Message);
            var preview = Assert.Single(previewed.Value!);
            Assert.Equal(300m, preview.PayableTotal);
            Assert.Equal(3m, Assert.Single(preview.Lines).Quantity);
            Assert.Empty(preview.ReturnedLines!);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // Scan D-1 (13 Nov 2026): an issued invoice whose order lost units another way than an approved claim (a line the
    // marketplace cancelled in part after issuing, or returned units the marketplace recorded on the line) gets the
    // same follow-up: a note for part of it, AdjustmentRequired when nothing of it is left.
    [PostgreSqlFact]
    public async Task AnIssuedInvoiceIsFlaggedWhenItsLineIsCancelledInPartOrReturnedWithoutAClaim()
    {
        var seed = NewSeed("d1-partial-cancel", gross: 300m, discount: 0m);
        var line = NewLine(seed, "Kısmen iptal edilen ürün", 3m, 100m);
        await SeedAsync(seed, db => db.OrderLines.Add(line));

        try
        {
            Guid invoiceId;
            await using (var db = fixture.CreateContext())
            {
                var draft = await NewBillingService(db).CreateDraftAsync(seed.Tenant.Id,
                    new CreateInvoiceCommand(seed.Order.Id, seed.Package.Id, seed.Provider.Id, null, true), "d1-partial-cancel", CancellationToken.None);
                Assert.True(draft.Succeeded, draft.Error?.Message);
                invoiceId = draft.Value!.Id;
            }
            await using (var db = fixture.CreateContext())
                await db.Invoices.Where(invoice => invoice.Id == invoiceId).ExecuteUpdateAsync(setter => setter
                    .SetProperty(invoice => invoice.Status, InvoiceStatus.Accepted)
                    .SetProperty(invoice => invoice.ExternalReference, "remote-d1")
                    .SetProperty(invoice => invoice.InvoiceNumber, "GIB2026000000101"));
            await using (var db = fixture.CreateContext())
                Assert.Equal(0, await InvoiceAdjustmentTracking.FlagAdjustmentsAsync(db, seed.Tenant.Id, fixture.Now, CancellationToken.None));

            // One of the three units is cancelled after issuing: a note, the invoice keeps its status.
            await using (var db = fixture.CreateContext())
                await db.OrderLines.Where(item => item.Id == line.Id).ExecuteUpdateAsync(setter => setter.SetProperty(item => item.CancelledQuantity, 1m));
            await using (var db = fixture.CreateContext())
            {
                Assert.Equal(1, await InvoiceAdjustmentTracking.FlagAdjustmentsAsync(db, seed.Tenant.Id, fixture.Now, CancellationToken.None));
                await db.SaveChangesAsync();
                var note = await db.OperationalIssues.AsNoTracking().SingleAsync(issue => issue.TenantId == seed.Tenant.Id);
                Assert.Equal(InvoiceReturnAdjustmentPolicy.ReturnDocumentRequiredCode, note.Code);
                Assert.Contains("1 adet iptal", note.Summary);
                Assert.Equal(InvoiceStatus.Accepted, (await db.Invoices.AsNoTracking().SingleAsync(invoice => invoice.Id == invoiceId)).Status);
            }

            // The two kept units come back on the marketplace (no claim): nothing of the invoice is left.
            await using (var db = fixture.CreateContext())
                await db.OrderLines.Where(item => item.Id == line.Id).ExecuteUpdateAsync(setter => setter.SetProperty(item => item.ShippedQuantity, 2m).SetProperty(item => item.DeliveredQuantity, 2m).SetProperty(item => item.ReturnedQuantity, 2m));
            await using (var db = fixture.CreateContext())
            {
                Assert.Equal(1, await InvoiceAdjustmentTracking.FlagAdjustmentsAsync(db, seed.Tenant.Id, fixture.Now, CancellationToken.None));
                await db.SaveChangesAsync();
                Assert.Equal(InvoiceStatus.AdjustmentRequired, (await db.Invoices.AsNoTracking().SingleAsync(invoice => invoice.Id == invoiceId)).Status);
            }
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // L06-1: an invoice that still waits in AdjustmentRequired has its open record. One the age rule closed, or that is gone, comes back
    // as it stood: with its "Görüldü", its open count and no bell notice. One the owner closed (USER, or the mark under İncelenecekler)
    // stays closed, and a second pass changes nothing.
    [PostgreSqlFact]
    public async Task AnInvoiceWaitingForAdjustmentGetsItsClosedOrLostRecordBackOnceUnlessTheOwnerClosedIt()
    {
        var seed = NewSeed("l06-1-note", gross: 300m, discount: 0m);
        await SeedAsync(seed, db => db.OrderLines.Add(NewLine(seed, "İptal edilen ürün", 3m, 100m)));
        try
        {
            Guid invoiceId;
            await using (var db = fixture.CreateContext())
            {
                var draft = await NewBillingService(db).CreateDraftAsync(seed.Tenant.Id,
                    new CreateInvoiceCommand(seed.Order.Id, seed.Package.Id, seed.Provider.Id, null, true), "l06-1-note", CancellationToken.None);
                Assert.True(draft.Succeeded, draft.Error?.Message);
                invoiceId = draft.Value!.Id;
            }
            await using (var db = fixture.CreateContext())
            {
                await db.Invoices.Where(invoice => invoice.Id == invoiceId).ExecuteUpdateAsync(setter => setter
                    .SetProperty(invoice => invoice.Status, InvoiceStatus.AdjustmentRequired)
                    .SetProperty(invoice => invoice.ExternalReference, "remote-l06")
                    .SetProperty(invoice => invoice.InvoiceNumber, "GIB2026000000106"));
                await db.Orders.Where(order => order.Id == seed.Order.Id).ExecuteUpdateAsync(setter => setter.SetProperty(order => order.DerivedStatus, "CANCELLED"));
            }

            async Task<int> PassAsync(DateTimeOffset at)
            {
                await using var db = fixture.CreateContext();
                var restored = await InvoiceAdjustmentTracking.KeepAdjustmentNotesOpenAsync(db, seed.Tenant.Id, at, CancellationToken.None);
                await db.SaveChangesAsync();
                Assert.False(await db.PanelNotifications.AnyAsync(row => row.TenantId == seed.Tenant.Id));
                return restored;
            }
            async Task<OperationalIssue> NoteAsync()
            {
                await using var db = fixture.CreateContext();
                return await db.OperationalIssues.AsNoTracking().SingleAsync(issue => issue.TenantId == seed.Tenant.Id && issue.Code == InvoiceAdjustmentTracking.AdjustmentRequiredCode);
            }
            async Task CloseAsync(string? kind)
            {
                await using var db = fixture.CreateContext();
                await db.OperationalIssues.Where(issue => issue.TenantId == seed.Tenant.Id).ExecuteUpdateAsync(setter => setter
                    .SetProperty(issue => issue.Status, IssueStatus.Resolved).SetProperty(issue => issue.ResolvedAt, fixture.Now)
                    .SetProperty(issue => issue.ResolutionKind, kind).SetProperty(issue => issue.AcknowledgedAt, fixture.Now));
            }

            // No record at all: it is written, once.
            Assert.Equal(1, await PassAsync(fixture.Now));
            var written = await NoteAsync();
            Assert.Equal(IssueStatus.Open, written.Status);
            Assert.Contains("iptal edildi. GIB2026000000106 faturası için", written.Summary);
            Assert.Equal(0, await PassAsync(fixture.Now.AddMinutes(1)));

            // Closed for its age.
            await CloseAsync(OperationalIssueKinds.ResolvedStale);
            Assert.Equal(1, await PassAsync(fixture.Now.AddMinutes(2)));
            var restored = await NoteAsync();
            Assert.Equal((IssueStatus.Open, null, null), (restored.Status, restored.ResolutionKind, restored.ResolvedAt));
            Assert.Equal((written.Id, written.OpenCount, written.OccurrenceCount, written.ReopenedAt), (restored.Id, restored.OpenCount, restored.OccurrenceCount, restored.ReopenedAt));
            Assert.NotNull(restored.AcknowledgedAt);
            Assert.Equal(0, await PassAsync(fixture.Now.AddMinutes(3)));

            // Closed by the owner.
            await CloseAsync(OperationalIssueKinds.ResolvedUser);
            Assert.Equal(0, await PassAsync(fixture.Now.AddMinutes(4)));
            Assert.Equal(IssueStatus.Resolved, (await NoteAsync()).Status);

            // Marked handled under İncelenecekler before the mark wrote who closed the record: closed or gone, it stays away.
            await CloseAsync(null);
            await using (var db = fixture.CreateContext())
            {
                db.InvoiceReviewMarks.Add(new InvoiceReviewMark
                {
                    Id = Guid.CreateVersion7(),
                    TenantId = seed.Tenant.Id,
                    PackageId = seed.Package.Id,
                    InvoiceId = invoiceId,
                    ReasonKey = "adjustment-required:remote-l06",
                    MarkedByUserId = Guid.CreateVersion7(),
                    MarkedAt = fixture.Now
                });
                await db.SaveChangesAsync();
            }
            Assert.Equal(0, await PassAsync(fixture.Now.AddMinutes(5)));
            Assert.Equal(IssueStatus.Resolved, (await NoteAsync()).Status);
        }
        finally
        {
            await using (var db = fixture.CreateContext()) await db.InvoiceReviewMarks.Where(mark => mark.TenantId == seed.Tenant.Id).ExecuteDeleteAsync();
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // Owner, 6 Nov 2026: an exchange the customer asked for but Hepsiburada closed with a refund (raw status Refunded)
    // is a return: the refunded unit leaves the sale invoice. Decided by how the claim closed, not by the request.
    [PostgreSqlFact]
    public async Task AnExchangeClaimClosedWithARefundIsAReturnForTheInvoice()
    {
        var seed = NewSeed("nov6-exchange-refunded", gross: 300m, discount: 0m);
        var line = NewLine(seed, "İadeye dönen değişim", 3m, 100m);
        var claim = NewClaim(seed, ReturnClaimStatus.Completed, "Refunded");
        claim.CustomerRequest = ReturnCustomerRequestPolicy.Change;
        await SeedAsync(seed, db =>
        {
            db.OrderLines.Add(line);
            db.ReturnClaims.Add(claim);
            db.ReturnLines.Add(NewReturnLine(seed, claim, line, 1m, "Refunded"));
        });

        try
        {
            await using var db = fixture.CreateContext();
            var previewed = await NewBillingService(db).PreviewWorkspaceInvoicesAsync(seed.Tenant.Id,
                new InvoiceWorkspacePreviewRequest([new(seed.Order.Id, seed.Package.Id, seed.Provider.Id)], true), CancellationToken.None);
            Assert.True(previewed.Succeeded, previewed.Error?.Message);
            var preview = Assert.Single(previewed.Value!);
            Assert.Equal(200m, preview.PayableTotal);
            Assert.Single(preview.ReturnedLines!);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // Owner, 6 Nov 2026: "Değişimde bir şey değişmiyor, satış devam etmiş oluyor." An approved exchange claim keeps its
    // units on the sale invoice, and an issued invoice gets no return-document note for it; a refund claim does.
    [PostgreSqlFact]
    public async Task AnApprovedExchangeClaimIsNoReturnForTheInvoice()
    {
        var seed = NewSeed("nov6-exchange", gross: 300m, discount: 0m);
        // Only Hepsiburada's exchanges take no units back (ReturnCustomerRequestPolicy.ExchangeNoReturnPlatform, 18 Nov 2026).
        seed.Marketplace.PlatformCode = ReturnCustomerRequestPolicy.ExchangeNoReturnPlatform;
        var line = NewLine(seed, "Değişim ürünü", 3m, 100m);
        var exchange = NewClaim(seed, ReturnClaimStatus.Approved, "Accepted");
        exchange.CustomerRequest = ReturnCustomerRequestPolicy.Change;
        await SeedAsync(seed, db =>
        {
            db.OrderLines.Add(line);
            db.ReturnClaims.Add(exchange);
            db.ReturnLines.Add(NewReturnLine(seed, exchange, line, 3m, "Accepted"));
        });

        try
        {
            Guid invoiceId;
            await using (var db = fixture.CreateContext())
            {
                var service = NewBillingService(db);
                var previewed = await service.PreviewWorkspaceInvoicesAsync(seed.Tenant.Id,
                    new InvoiceWorkspacePreviewRequest([new(seed.Order.Id, seed.Package.Id, seed.Provider.Id)], true), CancellationToken.None);
                Assert.True(previewed.Succeeded, previewed.Error?.Message);
                var preview = Assert.Single(previewed.Value!);
                Assert.Equal(300m, preview.PayableTotal);
                Assert.Empty(preview.ReturnedLines!);
                var item = Assert.Single((await service.WorkspacePageAsync(seed.Tenant.Id, new InvoiceWorkspacePageQuery(Tab: "UNINVOICED"), CancellationToken.None)).Items);
                Assert.Null(item.SaleReturnScope);
                Assert.Equal(300m, item.Amount);
                var draft = await service.CreateDraftAsync(seed.Tenant.Id,
                    new CreateInvoiceCommand(seed.Order.Id, seed.Package.Id, seed.Provider.Id, null, true), "nov6-exchange", CancellationToken.None);
                Assert.True(draft.Succeeded, draft.Error?.Message);
                invoiceId = draft.Value!.Id;
            }

            // Issued since: the exchange asks for no return document; a refund of one unit does.
            await using (var db = fixture.CreateContext())
                await db.Invoices.Where(invoice => invoice.Id == invoiceId).ExecuteUpdateAsync(setter => setter
                    .SetProperty(invoice => invoice.Status, InvoiceStatus.Accepted)
                    .SetProperty(invoice => invoice.ExternalReference, "remote-nov6-exchange")
                    .SetProperty(invoice => invoice.InvoiceNumber, "GIB2026000000099"));
            await using (var db = fixture.CreateContext())
            {
                Assert.Equal(0, await InvoiceAdjustmentTracking.FlagAdjustmentsAsync(db, seed.Tenant.Id, fixture.Now, CancellationToken.None));
                await db.SaveChangesAsync();
            }
            var refund = NewClaim(seed, ReturnClaimStatus.Approved, "Accepted");
            refund.CustomerRequest = ReturnCustomerRequestPolicy.Refund;
            await using (var db = fixture.CreateContext())
            {
                db.ReturnClaims.Add(refund);
                db.ReturnLines.Add(NewReturnLine(seed, refund, line, 1m, "Accepted"));
                await db.SaveChangesAsync();
            }
            await using (var db = fixture.CreateContext())
            {
                Assert.Equal(1, await InvoiceAdjustmentTracking.FlagAdjustmentsAsync(db, seed.Tenant.Id, fixture.Now, CancellationToken.None));
                await db.SaveChangesAsync();
                Assert.Equal(InvoiceReturnAdjustmentPolicy.ReturnDocumentRequiredCode,
                    (await db.OperationalIssues.AsNoTracking().SingleAsync(issue => issue.TenantId == seed.Tenant.Id)).Code);
            }
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task AReturnedPackageOfAMultiPackageOrderLeavesOnlyItsUnitsOut()
    {
        var seed = NewSeed("nov6-package", gross: 150m, discount: 0m, packageGross: 100m);
        var kept = NewLine(seed, "Teslim edilen ürün", 1m, 100m);
        var back = NewLine(seed, "İade paketi ürünü", 1m, 50m);
        var returnedPackage = NewPackage(seed, "nov6-package-returned", 50m, ShipmentPackageStatus.Returned);
        await SeedAsync(seed, db =>
        {
            db.OrderLines.AddRange(kept, back);
            db.ShipmentPackages.Add(returnedPackage);
            db.PackageLineAllocations.AddRange(NewAllocation(seed, seed.Package, kept), NewAllocation(seed, returnedPackage, back));
        });

        try
        {
            await using var db = fixture.CreateContext();
            var previewed = await NewBillingService(db).PreviewWorkspaceInvoicesAsync(seed.Tenant.Id,
                new InvoiceWorkspacePreviewRequest([new(seed.Order.Id, seed.Package.Id, seed.Provider.Id)], true), CancellationToken.None);
            Assert.True(previewed.Succeeded, previewed.Error?.Message);
            var preview = Assert.Single(previewed.Value!);
            Assert.Equal(100m, preview.PayableTotal);
            Assert.Equal("Teslim edilen ürün", Assert.Single(preview.Lines).Description);
            Assert.Equal("İade paketi ürünü", Assert.Single(preview.ReturnedLines!).Description);
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    [PostgreSqlFact]
    public async Task ReturnsApprovedAfterTheDraftStopTheIssueAtTheLastCheck()
    {
        var seed = NewSeed("nov6-last-check", gross: 300m, discount: 0m);
        var line = NewLine(seed, "Son kontrol ürünü", 3m, 100m);
        await SeedAsync(seed, db => db.OrderLines.Add(line));

        try
        {
            Guid invoiceId;
            await using (var db = fixture.CreateContext())
            {
                var draft = await NewBillingService(db).CreateDraftAsync(seed.Tenant.Id,
                    new CreateInvoiceCommand(seed.Order.Id, seed.Package.Id, seed.Provider.Id, null, true), "nov6-last-check", CancellationToken.None);
                Assert.True(draft.Succeeded, draft.Error?.Message);
                Assert.Equal(300m, draft.Value!.PayableTotal);
                invoiceId = draft.Value.Id;
            }

            // One unit is returned after the approval: the remainder is never issued on its own, the owner is asked.
            var partial = NewClaim(seed, ReturnClaimStatus.Approved, "Accepted");
            await using (var db = fixture.CreateContext())
            {
                db.ReturnClaims.Add(partial);
                db.ReturnLines.Add(NewReturnLine(seed, partial, line, 1m, "Accepted"));
                await db.SaveChangesAsync();
            }
            await using (var db = fixture.CreateContext())
            {
                var invoice = await db.Invoices.AsNoTracking().SingleAsync(item => item.Id == invoiceId);
                var refusal = await InvoicePreIssueCheck.CheckAsync(db, invoice, CancellationToken.None);
                Assert.Equal(InvoiceIssuePolicy.PreIssueChangedCode, refusal?.Code);
                Assert.Contains("onaylanan 300,00 yerine şimdi 200,00", refusal!.Message);
            }

            // Then the rest comes back too: the order is returned in full and nothing is issued.
            var rest = NewClaim(seed, ReturnClaimStatus.Approved, "Accepted");
            await using (var db = fixture.CreateContext())
            {
                db.ReturnClaims.Add(rest);
                db.ReturnLines.Add(NewReturnLine(seed, rest, line, 2m, "Accepted"));
                await db.SaveChangesAsync();
            }
            await using (var db = fixture.CreateContext())
            {
                var invoice = await db.Invoices.AsNoTracking().SingleAsync(item => item.Id == invoiceId);
                Assert.Equal(InvoiceSaleReturnPolicy.FullyReturnedCode, (await InvoicePreIssueCheck.CheckAsync(db, invoice, CancellationToken.None))?.Code);
                var submit = await NewBillingService(db).EnqueueSubmitAsync(seed.Tenant.Id, invoice.Id, invoice.Version, "nov6-submit", "nov6-submit", CancellationToken.None);
                Assert.Equal(InvoiceSaleReturnPolicy.FullyReturnedCode, submit.Error?.Code);
                Assert.Equal("Tüm ürünler iade edildi, fatura kesilmez.", submit.Error?.Message);
                // Owner, 1 Dec 2026: the automatic paths never record an acknowledgement, so the job's last check keeps
                // refusing it.
                Assert.Null(invoice.NoInvoiceDueAcknowledgedAt);
            }
            // Only the owner's "Yine de Kes" stored on the invoice lets it through, for the whole sale it was approved for.
            await using (var db = fixture.CreateContext())
            {
                var invoice = await db.Invoices.SingleAsync(item => item.Id == invoiceId);
                invoice.NoInvoiceDueAcknowledgedAt = fixture.Now;
                await db.SaveChangesAsync();
                Assert.Null(await InvoicePreIssueCheck.CheckAsync(db, invoice, CancellationToken.None));
            }
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // Owner, 1 Dec 2026 evening: a partly cancelled order stays in Fatura Bekliyor; the cancelled line is listed (struck
    // through on screen) but left out of the count and of every amount: the row, the preview and the invoice. Totals that
    // still hold the cancelled line lose it; totals the marketplace already lowered are used as they are (never twice).
    [PostgreSqlTheory]
    [InlineData(300, 300)]
    [InlineData(100, 100)]
    public async Task APartlyCancelledOrderCountsOnlyTheLinesLeft(int orderGross, int packageGross)
    {
        var seed = NewSeed($"dec1-pcan-{orderGross}", gross: orderGross, discount: 0m, packageGross: packageGross);
        var kept = NewLine(seed, "Kalan ürün", 1m, 100m);
        var gone = NewLine(seed, "İptal edilen ürün", 1m, 200m);
        gone.CancelledQuantity = 1m;
        await SeedAsync(seed, db => db.OrderLines.AddRange(kept, gone));
        try
        {
            await using var db = fixture.CreateContext();
            var service = NewBillingService(db);
            var row = Assert.Single((await service.WorkspacePageAsync(seed.Tenant.Id, new InvoiceWorkspacePageQuery(Tab: "UNINVOICED"), CancellationToken.None)).Items);
            Assert.Equal((100m, 1, (string?)null), (row.Amount, row.ProductCount, row.ReturnChip));
            Assert.Equal([(1m, 0m), (0m, 1m)], row.Lines!.Select(line => (line.Quantity, line.CancelledQuantity)));
            var preview = Assert.Single((await service.PreviewWorkspaceInvoicesAsync(seed.Tenant.Id,
                new InvoiceWorkspacePreviewRequest([new(seed.Order.Id, seed.Package.Id, seed.Provider.Id)], true), CancellationToken.None)).Value!);
            Assert.Equal((100m, "Kalan ürün"), (preview.PayableTotal, Assert.Single(preview.Lines).Description));
            var draft = await service.CreateDraftAsync(seed.Tenant.Id, new CreateInvoiceCommand(seed.Order.Id, seed.Package.Id, seed.Provider.Id, null, true), $"dec1-pcan-{orderGross}", CancellationToken.None);
            Assert.True(draft.Succeeded, draft.Error?.Message);
            Assert.Equal(100m, draft.Value!.PayableTotal);
            await using var check = fixture.CreateContext();
            Assert.Null(await InvoicePreIssueCheck.CheckAsync(check, await check.Invoices.AsNoTracking().SingleAsync(x => x.Id == draft.Value.Id), CancellationToken.None));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    // Owner, 1 Dec 2026 evening: an order whose every line was cancelled is listed in İptaller only, never in İncelenecekler;
    // with every package cancelled it is never invoiced, not even with the owner's acknowledgement (owner, 23 Dec 2026).
    [PostgreSqlFact]
    public async Task AFullyCancelledOrderIsListedInIptallerAndNeverInvoiced()
    {
        var seed = NewSeed("dec1-cancel", gross: 300m, discount: 0m);
        seed.Order.DerivedStatus = "CANCELLED";
        seed.Package.Status = ShipmentPackageStatus.Cancelled;
        var line = NewLine(seed, "İptal ürünü", 3m, 100m);
        line.CancelledQuantity = 3m;
        await SeedAsync(seed, db => db.OrderLines.Add(line));
        try
        {
            await using var db = fixture.CreateContext();
            var service = NewBillingService(db);
            var refused = Assert.Single((await service.PreviewWorkspaceInvoicesAsync(seed.Tenant.Id,
                new InvoiceWorkspacePreviewRequest([new(seed.Order.Id, seed.Package.Id, seed.Provider.Id)], true), CancellationToken.None)).Value!);
            Assert.Equal(("CANCELLED", false, InvoiceNoInvoiceDuePolicy.CancelledForGoodMessage), (refused.NoInvoiceDue, refused.CanConfirm, refused.BlockedReason));
            var refusedDraft = await service.CreateDraftAsync(seed.Tenant.Id,
                new CreateInvoiceCommand(seed.Order.Id, seed.Package.Id, seed.Provider.Id, null, true), "dec1-cancel-no", CancellationToken.None);
            Assert.Equal((InvoiceNoInvoiceDuePolicy.CancelledCode, 422), (refusedDraft.Error?.Code, refusedDraft.Error?.Status));

            var tab = await service.WorkspacePageAsync(seed.Tenant.Id, new InvoiceWorkspacePageQuery(Tab: InvoiceNoInvoiceDuePolicy.CancelledTab), CancellationToken.None);
            var row = Assert.Single(tab.Items);
            Assert.Equal(("CANCELLED", InvoiceNoInvoiceDuePolicy.CancelledLabel, (string?)null, (string?)null), (row.NoInvoiceDue, row.InvoiceStatus, row.ReviewReason, row.InvoiceProblem));
            var shownLine = Assert.Single(row.Lines!);
            Assert.Equal((0m, 3m), (shownLine.Quantity, shownLine.CancelledQuantity));
            Assert.Equal(300m, row.Amount);
            Assert.Equal((1, 0), (tab.CancelledCount, tab.ReturnsCount));
            Assert.Equal([InvoiceNoInvoiceDuePolicy.CancelledLabel], tab.InvoiceStatuses);
            var review = await service.WorkspacePageAsync(seed.Tenant.Id, new InvoiceWorkspacePageQuery(Tab: "REVIEW"), CancellationToken.None);
            Assert.Equal((0, 0), (review.Items.Count, review.ReviewCount));
            // As before, a cancelled package is in no other list; the old tab names open İptaller / Tümü.
            foreach (var other in new[] { "ALL", "UNINVOICED", "INVOICED", "DUE_SOON", InvoiceNoInvoiceDuePolicy.ReturnsTab, "HIDDEN" })
                Assert.Empty((await service.WorkspacePageAsync(seed.Tenant.Id, new InvoiceWorkspacePageQuery(Tab: other), CancellationToken.None)).Items);
            Assert.Single((await service.WorkspacePageAsync(seed.Tenant.Id, new InvoiceWorkspacePageQuery(Tab: InvoiceNoInvoiceDuePolicy.LegacyTab), CancellationToken.None)).Items);
            Assert.False(await db.Invoices.AnyAsync(invoice => invoice.TenantId == seed.Tenant.Id));

            // Every package is cancelled: "Yine de Kes" opens nothing, neither the preview nor a draft.
            var acknowledged = Assert.Single((await service.PreviewWorkspaceInvoicesAsync(seed.Tenant.Id,
                new InvoiceWorkspacePreviewRequest([new(seed.Order.Id, seed.Package.Id, seed.Provider.Id, AcknowledgeNoInvoiceDue: true)], true), CancellationToken.None)).Value!);
            Assert.Equal(("CANCELLED", true, false, InvoiceNoInvoiceDuePolicy.CancelledForGoodMessage),
                (acknowledged.NoInvoiceDue, acknowledged.NoInvoiceDueForGood, acknowledged.CanConfirm, acknowledged.BlockedReason));
            var draft = await service.CreateDraftAsync(seed.Tenant.Id,
                new CreateInvoiceCommand(seed.Order.Id, seed.Package.Id, seed.Provider.Id, null, true, AcknowledgeNoInvoiceDue: true), "dec1-cancel-ack", CancellationToken.None);
            Assert.Equal((InvoiceNoInvoiceDuePolicy.CancelledCode, InvoiceNoInvoiceDuePolicy.CancelledForGoodMessage), (draft.Error?.Code, draft.Error?.Message));
            Assert.False(await db.Invoices.AnyAsync(invoice => invoice.TenantId == seed.Tenant.Id));
        }
        finally
        {
            await DeleteTenantAsync(seed.Tenant.Id);
        }
    }

    private InvoicingBillingService NewBillingService(AppDbContext db)
    {
        var dataProtection = new EphemeralDataProtectionProvider();
        return InvoicingBillingServiceGraph.Create(db, new CursorCodec(dataProtection, fixture.TimeProvider), dataProtection, null!,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build(), fixture.TimeProvider, null!);
    }

    private sealed record Seed(Tenant Tenant, PlatformConnection Marketplace, PlatformConnection Provider, Order Order, ShipmentPackage Package);

    private Seed NewSeed(string code, decimal gross, decimal discount, decimal? packageGross = null)
    {
        var tenant = new Tenant
        {
            Id = Guid.CreateVersion7(),
            Code = $"{code}-{Guid.NewGuid():N}",
            DisplayName = code,
            Status = RecordStatus.Active,
            Timezone = "Europe/Istanbul",
            CreatedAt = fixture.Now,
            UpdatedAt = fixture.Now,
            Version = 1
        };
        var marketplace = NewConnection(tenant.Id, "TRENDYOL", "seller-nov6");
        var provider = NewConnection(tenant.Id, "TRENDYOL_EFATURAM", "efaturam-nov6");
        var order = new Order
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenant.Id,
            ConnectionId = marketplace.Id,
            ExternalOrderId = $"{code}-order",
            OrderNumber = $"{code}-order",
            Currency = "TRY",
            GrossAmount = gross,
            DiscountAmount = discount,
            NetAmount = gross - discount,
            OrderedAt = fixture.Now.AddDays(-5),
            LastRemoteModifiedAt = fixture.Now.AddDays(-5),
            CustomerSnapshotJson = "{\"customerFirstName\":\"Test\",\"customerLastName\":\"Müşteri\",\"micro\":false}",
            ShipmentAddressSnapshotJson = "{}",
            InvoiceAddressSnapshotJson = "{}",
            DerivedStatus = "DELIVERED",
            CreatedAt = fixture.Now,
            UpdatedAt = fixture.Now,
            Version = 1
        }.Derived();
        var seed = new Seed(tenant, marketplace, provider, order, null!);
        var packageAmount = packageGross ?? gross;
        var package = NewPackage(seed, $"{code}-package", packageAmount, ShipmentPackageStatus.Delivered);
        package.DiscountAmount = packageGross is null ? discount : 0m;
        package.NetAmount = packageAmount - package.DiscountAmount;
        return seed with { Package = package };
    }

    private static PlatformConnection NewConnection(Guid tenantId, string platformCode, string storeId) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        PublicId = Guid.CreateVersion7(),
        PlatformCode = platformCode,
        Environment = "PRODUCTION",
        DisplayName = $"{platformCode} 6 Kasım testi",
        ExternalStoreId = storeId,
        Status = "ACTIVE",
        ApiVersion = platformCode == "TRENDYOL_EFATURAM" ? "1.0.0" : "V1",
        SettingsJson = platformCode == "TRENDYOL" ? """{"PanelInvoices":true}""" : "{}"
    };

    private ShipmentPackage NewPackage(Seed seed, string externalId, decimal amount, ShipmentPackageStatus status) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = seed.Tenant.Id,
        ConnectionId = seed.Marketplace.Id,
        OrderId = seed.Order.Id,
        ExternalPackageId = externalId,
        GrossAmount = amount,
        NetAmount = amount,
        CargoProviderExternalId = "YKMP",
        Status = status,
        RawStatus = status.ToString(),
        StatusOccurredAt = fixture.Now.AddDays(-2),
        MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.NotInvoiced,
        CreatedAt = fixture.Now,
        UpdatedAt = fixture.Now,
        Version = 1
    };

    private static OrderLine NewLine(Seed seed, string title, decimal quantity, decimal unitPrice) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = seed.Tenant.Id,
        OrderId = seed.Order.Id,
        ExternalLineId = $"line-{Guid.NewGuid():N}",
        Sku = $"SKU-{Guid.NewGuid():N}"[..12],
        TitleSnapshot = title,
        OrderedQuantity = quantity,
        UnitPrice = unitPrice,
        VatRate = 20m,
        SourceSnapshotJson = JsonSerializer.Serialize(new { vatRate = 20, lineGrossAmount = unitPrice }),
        RawStatus = "Delivered"
    };

    private static PackageLineAllocation NewAllocation(Seed seed, ShipmentPackage package, OrderLine line) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = seed.Tenant.Id,
        PackageId = package.Id,
        OrderLineId = line.Id,
        AllocatedQuantity = line.OrderedQuantity,
        SourceEventId = $"nov6:{package.Id:N}:1"
    };

    private ReturnClaim NewClaim(Seed seed, ReturnClaimStatus status, string rawStatus) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = seed.Tenant.Id,
        ConnectionId = seed.Marketplace.Id,
        OrderId = seed.Order.Id,
        ExternalClaimId = $"claim-{Guid.NewGuid():N}",
        Status = status,
        RawStatus = rawStatus,
        LastRemoteModifiedAt = fixture.Now.AddDays(-1),
        CreatedAt = fixture.Now,
        UpdatedAt = fixture.Now,
        Version = 1
    };

    private static ReturnLine NewReturnLine(Seed seed, ReturnClaim claim, OrderLine line, decimal quantity, string rawStatus) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = seed.Tenant.Id,
        ClaimId = claim.Id,
        OrderLineId = line.Id,
        ExternalLineId = $"claim-line-{Guid.NewGuid():N}",
        Quantity = quantity,
        RawStatus = rawStatus
    };

    private async Task SeedAsync(Seed seed, Action<AppDbContext> extra)
    {
        await using var db = fixture.CreateContext();
        db.Tenants.Add(seed.Tenant);
        db.PlatformConnections.AddRange(seed.Marketplace, seed.Provider);
        db.Orders.Add(seed.Order);
        db.ShipmentPackages.Add(seed.Package);
        extra(db);
        await db.SaveChangesAsync();
    }

    private async Task DeleteTenantAsync(Guid tenantId)
    {
        await using var db = fixture.CreateContext();
        await db.IntegrationOutboxEvents.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.IntegrationJobs.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.AuditLogs.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OperationalIssues.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.InvoiceSubmissionAttempts.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.InvoicePartySnapshots.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.InvoiceLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Invoices.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.InvoicePolicies.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.LegalEntityProfiles.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ReturnClaims.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PackageLineAllocations.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.ShipmentPackages.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.OrderLines.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Orders.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.PlatformConnections.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        // The invoice problem notices its invoices raised (InvoiceProblemNotices) hold the tenant row.
        await db.PanelNotifications.Where(row => row.TenantId == tenantId).ExecuteDeleteAsync();
        await db.Tenants.Where(row => row.Id == tenantId).ExecuteDeleteAsync();
    }
}
