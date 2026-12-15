using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Owner, 15 Dec 2026: a new invoice lists its lines in the marketplace's line order (OrderLineOrdering) and nothing else
// changes. The amounts are still worked out in order line id order, so the package discount's remainder and the rounding
// kuruş land on the same order line as before; only LineSequence and the preview's positions follow the rule. A draft
// stored before (in id order) still passes the last check and is still retried as it is.
public sealed partial class InvoicingWorkspaceWorkflowCharacterizationPostgreSqlTests
{
    // Three kept lines and one cancelled whole, stored so that their ids run against the rule: the id order is the
    // reverse of the rule's. Package: gross 100, discount 10 (3.333.. a line: a remainder), payable 90.01 (one kuruş
    // more than gross less discount: a rounding kuruş, D10).
    private (World World, List<OrderLine> RuleOrder) LineOrderWorld(string code, string[] ruleOrderIds, string cancelledId)
    {
        var world = NewWorld(code, gross: 100m);
        world.Order.GrossAmount = 100m;
        world.Order.DiscountAmount = 10m;
        world.Order.NetAmount = 90.01m;
        world.Package.GrossAmount = 100m;
        world.Package.DiscountAmount = 10m;
        world.Package.NetAmount = 90.01m;
        world.Lines.Clear();
        var prices = new[] { 33.33m, 33.33m, 33.34m };
        var ruleOrder = new List<OrderLine>();
        var tick = 0;
        // Back to front: the last of the rule gets the smallest id.
        foreach (var index in Enumerable.Range(0, ruleOrderIds.Length).Reverse())
        {
            var line = NewLine(world, $"Ürün {ruleOrderIds[index]}", 1m, prices[index]);
            line.Id = Guid.CreateVersion7(fixture.Now.AddMilliseconds(++tick));
            line.ExternalLineId = ruleOrderIds[index];
            world.Lines.Add(line);
            ruleOrder.Insert(0, line);
        }
        var cancelled = NewLine(world, "İptal edilen ürün", 1m, 50m);
        cancelled.Id = Guid.CreateVersion7(fixture.Now.AddMilliseconds(++tick));
        cancelled.ExternalLineId = cancelledId;
        cancelled.CancelledQuantity = 1m;
        world.Lines.Add(cancelled);
        return (world, ruleOrder);
    }

    // What the draft held before 15 Dec 2026: the same calculation with the kept lines in id order.
    private static InvoicePackageCalculation IdOrderCalculation(World world)
    {
        var sources = world.Lines.Where(line => line.OrderedQuantity - line.CancelledQuantity > 0).OrderBy(line => line.Id)
            .Select(line => new InvoicePackageLineSource(line.Id, line.TitleSnapshot, line.Sku, line.OrderedQuantity - line.CancelledQuantity, line.UnitPrice, line.VatRate)).ToArray();
        Assert.True(InvoiceAmounts.TryCalculatePackage(sources, 100m, 10m, 90.01m, out var calculation, out var error), error);
        return calculation!;
    }

    [PostgreSqlTheory]
    [InlineData("numeric", new[] { "7", "30", "120" }, "1")]
    [InlineData("text", new[] { "HB-A1", "HB-a0", "HB-b0" }, "HB-0")]
    public async Task NewDraft_ListsItsLinesInTheRuleOrder_WithTheAmountsOfTheIdOrder(string kind, string[] ruleOrderIds, string cancelledId)
    {
        var (world, ruleOrder) = LineOrderWorld($"wf-line-order-{kind}", ruleOrderIds, cancelledId);
        await WithWorldAsync(world, async () =>
        {
            var expected = IdOrderCalculation(world);
            // The kuruş exists and sits on the line last in id order, which the rule puts first: worked out in the rule's
            // order it would sit on another line, so the amounts below would tell a calculation in the rule's order apart.
            var idLast = expected.Lines[^1];
            Assert.Equal(ruleOrder[0].Id, idLast.OrderLineId);
            Assert.All(expected.Lines.Take(2), line => Assert.Equal(idLast.VatAmount - 0.01m, line.VatAmount));
            var ruleSources = ruleOrder.Select(line => new InvoicePackageLineSource(line.Id, line.TitleSnapshot, line.Sku, 1m, line.UnitPrice, line.VatRate)).ToArray();
            Assert.True(InvoiceAmounts.TryCalculatePackage(ruleSources, 100m, 10m, 90.01m, out var inRuleOrder, out _));
            Assert.NotEqual(expected.Lines.Single(line => line.OrderLineId == idLast.OrderLineId).VatAmount,
                inRuleOrder!.Lines.Single(line => line.OrderLineId == idLast.OrderLineId).VatAmount);

            var row = await RowAsync(world);
            var invoiceId = await RefusedDraftAsync(world);
            var stored = await ReadAsync(db => db.InvoiceLines.AsNoTracking().Where(x => x.InvoiceId == invoiceId).OrderBy(x => x.LineSequence).ToListAsync());
            var invoice = await ReadAsync(db => db.Invoices.AsNoTracking().SingleAsync(x => x.Id == invoiceId));

            // Positions: the rule's order, in the draft (LineSequence 1..n, which the provider payload follows) and the preview.
            Assert.Equal(ruleOrder.Select(line => (Guid?)line.Id), stored.Select(line => line.OrderLineId));
            Assert.Equal([1, 2, 3], stored.Select(line => line.LineSequence));
            Assert.Equal(stored.Select(line => line.DescriptionSnapshot), row.Lines.Select(line => line.Description));
            Assert.Equal(stored.Select(line => (line.Quantity, line.UnitPrice, line.DiscountAmount, line.VatAmount, line.LineTotal)),
                row.Lines.Select(line => (line.Quantity, line.UnitPrice, line.DiscountAmount, line.VatAmount, line.Total)));

            // Amounts: each order line's exactly as the id-order calculation gives it, and the same totals.
            Assert.Equal(expected.Lines.Select(line => (line.OrderLineId, line.Quantity, line.UnitPrice, line.DiscountAmount, line.VatRate, line.VatAmount, line.PayableAmount)).OrderBy(x => x.OrderLineId),
                stored.Select(line => (line.OrderLineId!.Value, line.Quantity, line.UnitPrice, line.DiscountAmount, line.VatRate, line.VatAmount, line.LineTotal)).OrderBy(x => x.Item1));
            Assert.Equal((expected.TaxExclusiveTotal, expected.DiscountTotal, expected.TaxTotal, expected.PayableTotal),
                (invoice.TaxExclusiveTotal, invoice.DiscountTotal, invoice.TaxTotal, invoice.PayableTotal));
            Assert.Equal((expected.TaxExclusiveTotal, expected.DiscountTotal, expected.TaxTotal, expected.PayableTotal),
                (row.TaxExclusiveTotal, row.DiscountTotal, row.TaxTotal, row.PayableTotal));

            // The last check before issuing finds nothing changed.
            await using var db = fixture.CreateContext();
            Assert.Null(await InvoicePreIssueCheck.CheckAsync(db, invoice, CancellationToken.None));
        });
    }

    // A draft stored before 15 Dec 2026 lists its lines in id order. It still passes the last check, is retried as it is
    // (no redraft, no block) and keeps its own order: nothing rewrites it.
    [PostgreSqlFact]
    public async Task DraftStoredInIdOrder_StillPassesTheLastCheck_AndIsRetriedUnchanged()
    {
        var (world, ruleOrder) = LineOrderWorld("wf-line-order-old", ["7", "30", "120"], "1");
        await WithWorldAsync(world, async () =>
        {
            var invoiceId = await RefusedDraftAsync(world);
            // Put the stored lines back in id order, as the draft service wrote them before (through a free range first:
            // LineSequence is unique per invoice).
            await using (var db = fixture.CreateContext())
            {
                await db.InvoiceLines.Where(x => x.InvoiceId == invoiceId).ExecuteUpdateAsync(x => x.SetProperty(line => line.LineSequence, line => line.LineSequence + 100));
                var byId = await db.InvoiceLines.Where(x => x.InvoiceId == invoiceId).OrderBy(x => x.OrderLineId).Select(x => x.Id).ToListAsync();
                for (var index = 0; index < byId.Count; index++)
                {
                    var lineId = byId[index];
                    var sequence = index + 1;
                    await db.InvoiceLines.Where(x => x.Id == lineId).ExecuteUpdateAsync(x => x.SetProperty(line => line.LineSequence, sequence));
                }
            }
            var before = await ReadAsync(db => db.InvoiceLines.AsNoTracking().Where(x => x.InvoiceId == invoiceId).OrderBy(x => x.LineSequence).ToListAsync());
            Assert.Equal(ruleOrder.Select(line => (Guid?)line.Id).Reverse(), before.Select(line => line.OrderLineId));

            var invoice = await ReadAsync(db => db.Invoices.AsNoTracking().SingleAsync(x => x.Id == invoiceId));
            await using (var db = fixture.CreateContext())
                Assert.Null(await InvoicePreIssueCheck.CheckAsync(db, invoice, CancellationToken.None));

            var row = await RowAsync(world);
            Assert.Equal(("SUBMIT_RETRY", true, (Guid?)invoiceId), (row.NextAction, row.CanConfirm, row.ExistingInvoiceId));
            var result = await ConfirmOneAsync(world, row, "wf-line-order-old");
            Assert.Equal(("QUEUED", "SUBMIT_RETRY", (Guid?)invoiceId), (result.Status, result.Action, result.InvoiceId));
            var after = await ReadAsync(db => db.InvoiceLines.AsNoTracking().Where(x => x.InvoiceId == invoiceId).OrderBy(x => x.LineSequence).ToListAsync());
            Assert.Equal(before.Select(line => (line.Id, line.LineSequence, line.OrderLineId, line.Quantity, line.UnitPrice, line.DiscountAmount, line.VatAmount, line.LineTotal)),
                after.Select(line => (line.Id, line.LineSequence, line.OrderLineId, line.Quantity, line.UnitPrice, line.DiscountAmount, line.VatAmount, line.LineTotal)));
            Assert.False(await ReadAsync(db => db.Invoices.AnyAsync(x => x.TenantId == world.Tenant.Id && x.Id != invoiceId)));
        });
    }
}
