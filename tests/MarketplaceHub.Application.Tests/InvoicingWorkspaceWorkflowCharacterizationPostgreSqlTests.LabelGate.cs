using System.Globalization;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using MarketplaceHub.Infrastructure.Adapters.N11;
using MarketplaceHub.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The label gate (LabelInvoiceGate) chooses the invoice as the order list does: the order's own one before a replaced record,
// whichever package each is on.
public sealed partial class InvoicingWorkspaceWorkflowCharacterizationPostgreSqlTests
{
    // The replaced record is on the displayed package, the own invoice on another package or on none. The own invoice still
    // to come holds the label though the closed draft reads as cancelled; the own invoice issued frees it though the record
    // it replaced reads as refused.
    [PostgreSqlTheory]
    [InlineData(false, InvoiceStatus.CancelledLocal, InvoiceStatus.Draft, true)]
    [InlineData(true, InvoiceStatus.CancelledLocal, InvoiceStatus.Draft, true)]
    [InlineData(false, InvoiceStatus.CancelledLocal, InvoiceStatus.Ready, true)]
    [InlineData(true, InvoiceStatus.CancelledLocal, InvoiceStatus.Submitted, true)]
    [InlineData(false, InvoiceStatus.Rejected, InvoiceStatus.Ready, true)]
    [InlineData(true, InvoiceStatus.Rejected, InvoiceStatus.Ready, true)]
    [InlineData(false, InvoiceStatus.Rejected, InvoiceStatus.Completed, false)]
    [InlineData(true, InvoiceStatus.Rejected, InvoiceStatus.Completed, false)]
    public async Task TheLabelGateReadsTheOrdersOwnInvoice_NotAReplacedRecordOnThePackage(bool ownOnAnotherPackage, InvoiceStatus replacedStatus, InvoiceStatus ownStatus, bool held)
    {
        var world = NewWorld("label-own-invoice");
        world.Order.CustomerSnapshotJson = IndividualCustomer.Replace("\"micro\":false", "\"micro\":true", StringComparison.Ordinal);
        OrderCustomerSearchNames.Apply(world.Order);
        var other = NewPackage(world.Tenant.Id, world.Marketplace.Id, world.Order.Id, "label-own-other", 60m);
        other.StatusOccurredAt = world.Package.StatusOccurredAt.AddHours(-1);
        var own = NewInvoice(world, ownStatus, issued: ownStatus is InvoiceStatus.Submitted or InvoiceStatus.Completed);
        own.PackageId = ownOnAnotherPackage ? other.Id : null;
        own.CreatedAt = fixture.Now.AddDays(-2);
        var replaced = NewInvoice(world, replacedStatus, issued: replacedStatus == InvoiceStatus.Rejected);
        (replaced.PackageId, replaced.CreatedAt) = (world.Package.Id, fixture.Now.AddDays(-1));
        (replaced.SequencePurpose, replaced.OrderFiscalGuarded, replaced.IdempotencyKey) = ("REPLACED", false, $"replaced:{replaced.Id:N}");
        await WithWorldAsync(world, async () =>
        {
            await using var db = fixture.CreateContext();
            var expected = held ? LabelInvoiceGatePolicy.MicroExportText : null;
            foreach (var package in new[] { world.Package, other })
                Assert.Equal(expected, await LabelInvoiceGate.BlockReasonAsync(db, db.ShipmentPackages.AsNoTracking(), world.Tenant.Id, world.Order.Id, package.Id, CancellationToken.None));

            var sales = new MarketplaceSalesService(db, new CursorCodec(world.Protection, fixture.TimeProvider), new ConfigurationBuilder().AddInMemoryCollection(OpenWrites).Build(), null!, null!, null!, null!, fixture.TimeProvider);
            var row = Assert.Single((await sales.OrdersAsync(world.Tenant.Id, 50, 1, null, new OrderListQuery(), CancellationToken.None)).Items);
            Assert.Equal((own.Id, held), (row.InvoiceId, LabelInvoiceGatePolicy.IsInvoicePending(row.InvoiceStatus)));
            var printed = await sales.MarkLabelPrintedAsync(world.Tenant.Id, world.Order.Id, CancellationToken.None);
            Assert.Equal(held ? LabelInvoiceGatePolicy.Code : null, printed.Error?.Code);
        }, db =>
        {
            db.ShipmentPackages.Add(other);
            db.Invoices.AddRange(own, replaced);
        });
    }
}
