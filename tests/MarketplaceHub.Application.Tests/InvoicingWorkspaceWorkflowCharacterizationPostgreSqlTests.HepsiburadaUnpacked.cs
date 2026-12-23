using MarketplaceHub.Domain;
using Xunit;

namespace MarketplaceHub.Application.Tests;

public sealed partial class InvoicingWorkspaceWorkflowCharacterizationPostgreSqlTests
{
    // A Hepsiburada order cancelled after its package was broken up: no invoice until the owner says so, whichever way the
    // panel learned of the break.
    [PostgreSqlTheory]
    [InlineData(ShipmentPackageSupersession.LocallyUnpackedRawStatus)]
    [InlineData("Unpacked")]
    public async Task Preview_OfAHepsiburadaOrderCancelledAfterItsPackageWasBrokenUpIsBlockedUntilTheOwnerAcknowledges(string rawStatus)
    {
        var world = NewWorld("wf-preview-hb-unpacked", "HEPSIBURADA");
        world.Lines[0].CancelledQuantity = 1m;
        world.Order.DerivedStatus = "CANCELLED";
        world.Package.Status = ShipmentPackageStatus.Cancelled;
        world.Package.RawStatus = rawStatus;
        await WithWorldAsync(world, async () =>
        {
            var blocked = await RowAsync(world);
            Assert.Equal((false, InvoiceNoInvoiceDuePolicy.CancelledMessage, "CANCELLED", false), (blocked.CanConfirm, blocked.BlockedReason, blocked.NoInvoiceDue, blocked.NoInvoiceDueAcknowledged));
            if (rawStatus == ShipmentPackageSupersession.LocallyUnpackedRawStatus) return;
            var whole = await RowAsync(world, acknowledge: true);
            Assert.True(whole.CanConfirm, whole.BlockedReason);
            Assert.Equal(("CANCELLED", true, 120m), (whole.NoInvoiceDue, whole.NoInvoiceDueAcknowledged, whole.PayableTotal));
        });
    }
}
