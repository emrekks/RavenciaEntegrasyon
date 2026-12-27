using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// "İade edilen ürün faturaya dahil edilsin mi?" (owner, 27 Dec 2026): the returned and cancelled units of a partly returned or
// cancelled order stay off its invoice unless he includes them; what he included holds on every way to the invoice, and only while
// those units are the ones he was asked about. The amounts themselves: InvoiceRemovedUnitsPolicyTests.
public sealed partial class InvoicingWorkspaceWorkflowCharacterizationPostgreSqlTests
{
    // Kept 120, returned 60, cancelled 24: the marketplace's totals still hold all 204, less the discount.
    private World RemovedWorld(string code, decimal discount = 0m)
    {
        var world = NewWorld(code);
        world.Lines.Add(NewLine(world, "İade edilen ürün", 1m, 60m));
        world.Lines.Add(NewLine(world, "İptal edilen ürün", 1m, 24m));
        GiveBack(world.Lines[1], 1m);
        world.Lines[2].CancelledQuantity = 1m;
        (world.Order.GrossAmount, world.Order.DiscountAmount, world.Order.NetAmount) = (204m, discount, 204m - discount);
        (world.Package.GrossAmount, world.Package.DiscountAmount, world.Package.NetAmount) = (204m, discount, 204m - discount);
        return world;
    }

    // A Trendyol line that only says its price before the discount, so a discounted total can be made of its lines.
    private static string GrossPrice(decimal price, string more = "") => $"{{\"lineGrossAmount\":{price.ToString(System.Globalization.CultureInfo.InvariantCulture)}{more}}}";

    private static void GiveBack(OrderLine line, decimal units) => line.ReturnedQuantity = line.DeliveredQuantity = line.ShippedQuantity = units;

    private static InvoiceRemovedUnitChoice Include(InvoiceWorkspacePreviewItem row, string kind) => Assert.Single(InvoiceRemovedUnitChoicePolicy.Choices(
        row.RemovedUnits!.Where(units => units.Kind == kind).Select(units => units with { Included = true })));

    private async Task<InvoiceWorkspacePreviewItem> RowIncludingAsync(World world, params InvoiceRemovedUnitChoice[]? choices) =>
        Assert.Single((await PreviewAsync(world, [new(world.Order.Id, world.Package.Id, world.Provider.Id, false, null, choices)])).Value!);

    private async Task<InvoiceWorkspaceConfirmItemResult> ConfirmIncludingAsync(World world, InvoiceWorkspacePreviewItem row, string key, params InvoiceRemovedUnitChoice[]? choices)
    {
        await using var db = fixture.CreateContext();
        var confirmed = await Service(db, world).ConfirmWorkspaceInvoicesAsync(world.Tenant.Id, new InvoiceWorkspacePreviewConfirmRequest(
            [new(row.OrderId, row.PackageId, row.ProviderConnectionId, row.PreviewDigest, false, null, choices)], true), key, $"corr-{key}", CancellationToken.None);
        return Assert.Single(confirmed.Value!.Items);
    }

    private async Task<string[]> InvoicedTitlesAsync(Guid invoiceId) =>
        await ReadAsync(db => db.InvoiceLines.Where(line => line.InvoiceId == invoiceId).OrderBy(line => line.DescriptionSnapshot).Select(line => line.DescriptionSnapshot).ToArrayAsync());

    [PostgreSqlFact]
    public async Task RemovedUnitsStayOffTheInvoiceUnlessIncluded()
    {
        var world = RemovedWorld("removed-default");
        await WithWorldAsync(world, async () =>
        {
            var row = await RowAsync(world);
            Assert.True(row.CanConfirm, row.BlockedReason);
            Assert.Equal((120m, 1), (row.PayableTotal, row.Lines.Count));
            var (back, gone) = (world.Lines[1], world.Lines[2]);
            Assert.Equal(new HashSet<InvoiceRemovedUnits>
            {
                new(back.Id, "RETURNED", back.TitleSnapshot, back.Sku, 1m, 0m, 1m, CanInclude: true),
                new(gone.Id, "CANCELLED", gone.TitleSnapshot, gone.Sku, 1m, 1m, 0m, CanInclude: true)
            }, row.RemovedUnits!.ToHashSet());

            var invoiceId = (await ConfirmOneAsync(world, row, "untouched")).InvoiceId!.Value;
            var invoice = await StoredInvoiceAsync(invoiceId);
            Assert.Equal((120m, null), (invoice.PayableTotal, invoice.RemovedUnitChoicesJson));
            Assert.Equal([world.Lines[0].TitleSnapshot], await InvoicedTitlesAsync(invoiceId));
        });
    }

    [PostgreSqlTheory]
    [InlineData("RETURNED", 180, "İade edilen ürün")]
    [InlineData("CANCELLED", 144, "İptal edilen ürün")]
    public async Task IncludedUnitsAreInvoicedAndThenNeedTheirReturnDocument(string kind, int payable, string title)
    {
        var world = RemovedWorld($"removed-{kind.ToLowerInvariant()}");
        await WithWorldAsync(world, async () =>
        {
            var asked = await RowAsync(world);
            var include = Include(asked, kind);
            var row = await RowIncludingAsync(world, include);
            Assert.True(row.CanConfirm, row.BlockedReason);
            Assert.Equal(((decimal)payable, 2, decimal.Round(payable / 6m, 2)), (row.PayableTotal, row.Lines.Count, row.TaxTotal));
            Assert.Equal(kind, Assert.Single(row.RemovedUnits!, units => units.Included).Kind);
            // The approval is of this very choice.
            Assert.Equal("PREVIEW_STALE", (await ConfirmIncludingAsync(world, row, "without")).Status);
            Assert.Equal("PREVIEW_STALE", (await ConfirmIncludingAsync(world, asked, "unseen", include)).Status);
            Assert.Equal(0, await InvoiceCountAsync(world));

            var confirmed = await ConfirmIncludingAsync(world, row, "included", include);
            Assert.True(confirmed.Status == "QUEUED", confirmed.Message);
            var ports = new SubmissionPorts();
            var sent = await SubmitQueuedAsync(world, confirmed.InvoiceId!.Value, ports);
            Assert.True(sent.Succeeded, $"{sent.ErrorCode}: {sent.ErrorSummary}");
            Assert.Single(ports.Sent);
            var invoice = await StoredInvoiceAsync(confirmed.InvoiceId.Value);
            Assert.Equal([include], InvoiceRemovedUnitChoicePolicy.Read(invoice.RemovedUnitChoicesJson));
            Assert.Equal(payable, invoice.PayableTotal);
            Assert.Contains(title, await InvoicedTitlesAsync(invoice.Id));

            // The invoice holds a unit the order does not: its return document is due at once, and the note does not say the unit
            // came back after the invoice. The invoice stays valid and goes on to the marketplace.
            await using var db = fixture.CreateContext();
            await db.Invoices.Where(x => x.Id == invoice.Id).ExecuteUpdateAsync(x => x.SetProperty(item => item.Status, InvoiceStatus.Accepted));
            Assert.Equal(1, await InvoiceAdjustmentTracking.FlagAdjustmentsAsync(db, world.Tenant.Id, fixture.Now, CancellationToken.None));
            await db.SaveChangesAsync();
            var note = await db.OperationalIssues.AsNoTracking().SingleAsync(issue => issue.TenantId == world.Tenant.Id && issue.Code == InvoiceReturnAdjustmentPolicy.ReturnDocumentRequiredCode);
            Assert.Contains(title, note.Summary, StringComparison.Ordinal);
            Assert.DoesNotContain("kesildikten sonra", note.Summary, StringComparison.Ordinal);
            Assert.Equal(InvoiceStatus.Accepted, (await StoredInvoiceAsync(invoice.Id)).Status);
        });
    }

    // The totals hold everything and a discount: without the removed products nothing can be issued, with all of them the totals are the amount.
    [PostgreSqlFact]
    public async Task ADiscountedOrderIsOpenedOnlyByIncludingEverything()
    {
        var world = RemovedWorld("removed-discount", 20.40m);
        await WithWorldAsync(world, async () =>
        {
            var asked = await RowAsync(world);
            Assert.Equal((false, InvoiceRemovedUnitChoicePolicy.IncludeAllNeeded, 0m), (asked.CanConfirm, asked.BlockedReason, asked.PayableTotal));
            Assert.Empty(asked.Lines);
            Assert.Null(asked.Totals);
            Assert.All(asked.RemovedUnits!, units => Assert.True(units.CanInclude && !units.Included));
            Assert.Equal(("BLOCKED", InvoiceRemovedUnitChoicePolicy.IncludeAllNeeded), (await ConfirmIncludingAsync(world, asked, "none") is var none ? (none.Status, none.Message) : default));

            var (back, gone) = (Include(asked, "RETURNED"), Include(asked, "CANCELLED"));
            var half = await RowIncludingAsync(world, back);
            Assert.Equal((false, InvoiceRemovedUnitChoicePolicy.IncludeAllNeeded, 1), (half.CanConfirm, half.BlockedReason, half.RemovedUnits!.Count(units => units.Included)));
            Assert.Empty(half.Lines);
            Assert.Equal("BLOCKED", (await ConfirmIncludingAsync(world, half, "half", back)).Status);
            await using (var db = fixture.CreateContext())
                Assert.Equal(InvoiceSaleReturnPolicy.DiscountNotAllocatableCode, (await Service(db, world).CreateDraftAsync(world.Tenant.Id,
                    new CreateInvoiceCommand(world.Order.Id, world.Package.Id, world.Provider.Id, null, true, false, null, [back]), "removed-half", CancellationToken.None)).Error?.Code);
            Assert.Equal(0, await InvoiceCountAsync(world));

            var all = await RowIncludingAsync(world, back, gone);
            Assert.True(all.CanConfirm, all.BlockedReason);
            Assert.Equal((183.60m, 3), (all.PayableTotal, all.Lines.Count));
            var confirmed = await ConfirmIncludingAsync(world, all, "all", back, gone);
            Assert.True(confirmed.Status == "QUEUED", confirmed.Message);
            var ports = new SubmissionPorts();
            Assert.True((await SubmitQueuedAsync(world, confirmed.InvoiceId!.Value, ports)).Succeeded);
            Assert.Equal(183.60m, (await StoredInvoiceAsync(confirmed.InvoiceId.Value)).PayableTotal);
        });
    }

    // The packages left the cancelled product out of a discounted total: its price in the discount is not known, so it is not offered.
    [PostgreSqlFact]
    public async Task AUnitWithoutAnExactAmountIsShownButNotTaken()
    {
        var world = RemovedWorld("removed-inexact");
        GiveBack(world.Lines[1], 0m);
        (world.Order.GrossAmount, world.Order.DiscountAmount, world.Order.NetAmount) = (180m, 18m, 162m);
        (world.Package.GrossAmount, world.Package.DiscountAmount, world.Package.NetAmount) = (180m, 18m, 162m);
        await WithWorldAsync(world, async () =>
        {
            var row = await RowAsync(world);
            Assert.Equal((true, 162m), (row.CanConfirm, row.PayableTotal));
            var units = Assert.Single(row.RemovedUnits!);
            Assert.Equal((false, InvoiceRemovedUnitChoicePolicy.DiscountReason), (units.CanInclude, units.Reason));
            var include = Include(row, "CANCELLED");
            // Sent all the same: the preview shows it left out, and nothing takes it.
            Assert.False(Assert.Single((await RowIncludingAsync(world, include)).RemovedUnits!).Included);
            await using var db = fixture.CreateContext();
            Assert.Equal(InvoiceIssuePolicy.PreIssueChangedCode, (await Service(db, world).CreateDraftAsync(world.Tenant.Id,
                new CreateInvoiceCommand(world.Order.Id, world.Package.Id, world.Provider.Id, null, true, false, null, [include]), "removed-inexact", CancellationToken.None)).Error?.Code);
            Assert.Equal(0, await InvoiceCountAsync(world));
        });
    }

    // More units back after the approval: nothing is sent, no other way sends it, and the question comes again.
    [PostgreSqlFact]
    public async Task UnitsChangedAfterTheApprovalStopTheIssueAndAskAgain()
    {
        var world = RemovedWorld("removed-changed");
        world.Lines[1].OrderedQuantity = 2m;
        (world.Lines[1].UnitPrice, world.Lines[1].SourceSnapshotJson) = (30m, GrossPrice(30m, ",\"vatRate\":20"));
        world.Lines[1].ShippedQuantity = world.Lines[1].DeliveredQuantity = 2m;
        await WithWorldAsync(world, async () =>
        {
            var include = Include(await RowAsync(world), "RETURNED");
            var row = await RowIncludingAsync(world, include);
            Assert.Equal(180m, row.PayableTotal);
            Assert.Equal(1m, include.ReturnedQuantity);
            var invoiceId = (await ConfirmIncludingAsync(world, row, "first", include)).InvoiceId!.Value;
            await using (var db = fixture.CreateContext())
                await db.OrderLines.Where(line => line.Id == world.Lines[1].Id).ExecuteUpdateAsync(x => x.SetProperty(line => line.ReturnedQuantity, 2m));

            var ports = new SubmissionPorts();
            var stopped = await SubmitQueuedAsync(world, invoiceId, ports);
            Assert.Equal((false, InvoiceIssuePolicy.PreIssueChangedCode), (stopped.Succeeded, stopped.ErrorCode));
            Assert.Empty(ports.Sent);
            var waiting = await StoredInvoiceAsync(invoiceId);
            Assert.Equal(InvoiceStatus.ManualReview, waiting.Status);
            await using (var db = fixture.CreateContext())
                Assert.Equal(InvoiceIssuePolicy.PreIssueChangedCode, (await Service(db, world).EnqueueSubmitAsync(world.Tenant.Id, invoiceId, waiting.Version, "removed-resend", "corr-resend", CancellationToken.None)).Error?.Code);

            // The kept choice was made on one unit: it does not stand for two.
            var again = await RowAsync(world);
            Assert.Equal((true, 120m, "SUBMIT_RETRY"), (again.CanConfirm, again.PayableTotal, again.NextAction));
            Assert.All(again.RemovedUnits!, units => Assert.False(units.Included));
            var both = Include(again, "RETURNED");
            Assert.Equal(2m, both.ReturnedQuantity);
            Assert.Equal(180m, (await RowIncludingAsync(world, both)).PayableTotal);
        });
    }

    // Stopped for another reason and unsent: its preview opens with what he had included, and he can leave it out now.
    [PostgreSqlFact]
    public async Task AnUnsentInvoiceKeepsItsChoiceUntilHeMakesAnother()
    {
        var world = RemovedWorld("removed-kept");
        await WithWorldAsync(world, async () =>
        {
            var include = Include(await RowAsync(world), "RETURNED");
            var invoiceId = (await ConfirmIncludingAsync(world, await RowIncludingAsync(world, include), "first", include)).InvoiceId!.Value;
            await using (var db = fixture.CreateContext())
                await db.Invoices.Where(x => x.Id == invoiceId).ExecuteUpdateAsync(x => x.SetProperty(item => item.Status, InvoiceStatus.ManualReview).SetProperty(item => item.LastErrorCode, "PLATFORM_INVOICE_STATUS_NOT_CLEAR"));

            var kept = await RowIncludingAsync(world, null);
            Assert.Equal((180m, "SUBMIT_RETRY"), (kept.PayableTotal, kept.NextAction));
            Assert.Equal("RETURNED", Assert.Single(kept.RemovedUnits!, units => units.Included).Kind);

            var left = await RowIncludingAsync(world);
            Assert.Equal(120m, left.PayableTotal);
            var redrafted = await ConfirmIncludingAsync(world, left, "second");
            Assert.True(redrafted.Status == "QUEUED", redrafted.Message);
            Assert.NotEqual(invoiceId, redrafted.InvoiceId);
            Assert.Equal((120m, null), (await StoredInvoiceAsync(redrafted.InvoiceId!.Value) is var stored ? (stored.PayableTotal, stored.RemovedUnitChoicesJson) : default));
        });
    }

    // The included product's VAT rate is unknown: the approval closes, the question stays, and "Çıkar" opens it again (review, 27 Dec 2026).
    [PostgreSqlTheory]
    [InlineData(0)]
    [InlineData(20)]
    public async Task AnIncludedProductWithoutAVatRateKeepsTheQuestion(int discount)
    {
        var world = RemovedWorld($"removed-vat-{discount}", discount);
        foreach (var line in world.Lines.Skip(1)) (line.VatRate, line.SourceSnapshotJson) = (0m, GrossPrice(line.UnitPrice));
        await WithWorldAsync(world, async () =>
        {
            var asked = await RowAsync(world);
            Assert.Equal((discount == 0, 2), (asked.CanConfirm, asked.RemovedUnits?.Count));
            var choices = InvoiceRemovedUnitChoicePolicy.Choices(asked.RemovedUnits!.Select(units => units with { Included = true }));
            var row = await RowIncludingAsync(world, choices);
            Assert.Equal((false, InvoiceRemovedUnitChoicePolicy.IncludedVatRateUnknown), (row.CanConfirm, row.BlockedReason));
            Assert.All(row.RemovedUnits!, units => Assert.True(units.CanInclude && units.Included));
            Assert.Empty(row.Lines);
            var refused = await ConfirmIncludingAsync(world, row, "rateless", choices);
            Assert.Equal(("BLOCKED", InvoiceRemovedUnitChoicePolicy.IncludedVatRateUnknown), (refused.Status, refused.Message));
            await using (var db = fixture.CreateContext())
                Assert.Equal(InvoiceIssuePolicy.LineVatRateUnknownCode, (await Service(db, world).CreateDraftAsync(world.Tenant.Id,
                    new CreateInvoiceCommand(world.Order.Id, world.Package.Id, world.Provider.Id, null, true, false, null, choices), "rateless-draft", CancellationToken.None)).Error?.Code);
            Assert.Equal(discount == 0, (await RowIncludingAsync(world)).CanConfirm);
        });

        // A product that is sold for certain has none: as before, the order is stopped and nothing is asked.
        var sold = RemovedWorld($"removed-vat-sold-{discount}", discount);
        (sold.Lines[0].VatRate, sold.Lines[0].SourceSnapshotJson) = (0m, GrossPrice(sold.Lines[0].UnitPrice));
        await WithWorldAsync(sold, async () => Assert.Equal((false, null), (await RowAsync(sold) is var row ? (row.CanConfirm, row.RemovedUnits) : default)));
    }

    // An order stopped for another reason is not asked, and an order returned in full keeps its own warning.
    [PostgreSqlFact]
    public async Task NothingIsAskedWhereNoChoiceOpensTheInvoice()
    {
        var stopped = RemovedWorld("removed-stopped");
        stopped.Package.MarketplaceInvoiceStatus = MarketplaceInvoiceStatus.Invoiced;
        await WithWorldAsync(stopped, async () => Assert.Null((await RowAsync(stopped)).RemovedUnits));

        var whole = RemovedWorld("removed-whole");
        GiveBack(whole.Lines[0], 1m);
        await WithWorldAsync(whole, async () =>
        {
            Assert.Equal("RETURNED", (await RowAsync(whole)).NoInvoiceDue);
            var acknowledged = await RowAsync(whole, acknowledge: true);
            Assert.True(acknowledged.CanConfirm, acknowledged.BlockedReason);
            Assert.Null(acknowledged.RemovedUnits);
            Assert.Equal(180m, acknowledged.PayableTotal);
        });
    }
}
