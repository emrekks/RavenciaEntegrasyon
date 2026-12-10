using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// OrderSnapshots.Write: the one writer of an order's snapshots (ARC-002 F3/F4). Content that is equal under SyncNoOpWrites.SameJson is no
// change: nothing is assigned and the derived columns and the stamp stay as they are, so the order merges can put an equal value back
// and write nothing (live 10 Nov 2026).
public sealed class OrderSnapshotsTests
{
    private const string Customer = """{"customerFirstName":"Ayşe","customerLastName":"Yılmaz"}""";
    private const string CustomerReordered = """{ "customerLastName": "Yılmaz",   "customerFirstName": "Ayşe" }""";

    private static Order NewOrder() => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = Guid.CreateVersion7(),
        ConnectionId = Guid.CreateVersion7(),
        ExternalOrderId = "o",
        OrderNumber = "o",
        Currency = "TRY",
        CustomerSnapshotJson = Customer,
        ShipmentAddressSnapshotJson = "{}",
        InvoiceAddressSnapshotJson = "{}",
        DerivedStatus = "NEW"
    };

    [Fact]
    public void AnEqualSnapshotInAnotherKeyOrderChangesNothing()
    {
        var order = NewOrder();
        OrderSnapshots.Derive(order);
        var (buyer, name, stamp) = (order.BuyerType, order.CustomerSearchName, order.CustomerSearchStamp);

        Assert.False(OrderSnapshots.Write(order, customer: CustomerReordered, shipmentAddress: "{ }", invoiceAddress: "{}"));

        Assert.Equal(Customer, order.CustomerSnapshotJson);
        Assert.Equal("{}", order.ShipmentAddressSnapshotJson);
        Assert.Equal((buyer, name, stamp), (order.BuyerType, order.CustomerSearchName, order.CustomerSearchStamp));
    }

    [Fact]
    public void ARealChangeSetsTheSnapshotAndRefreshesTheDerivedColumnsWithANewStampEvenWhenTheNameStaysTheSame()
    {
        var order = NewOrder();
        OrderSnapshots.Derive(order);
        var stamp = order.CustomerSearchStamp;

        Assert.True(OrderSnapshots.Write(order, customer: """{"customerFirstName":"Ayşe","customerLastName":"Yılmaz","note":"x"}"""));

        Assert.Equal("Ayşe Yılmaz", order.CustomerSearchName);
        Assert.NotEqual(stamp, order.CustomerSearchStamp);
        Assert.Contains("note", order.CustomerSnapshotJson, StringComparison.Ordinal);
    }

    // The writers no SyncNoOpWrites follows (the Shopify CSV import, the Hepsiburada address event) compare the text itself.
    [Fact]
    public void WithExactTextAnotherFormatIsAChange()
    {
        var order = NewOrder();
        OrderSnapshots.Derive(order);

        Assert.True(OrderSnapshots.Write(order, customer: CustomerReordered, exactText: true));

        Assert.Equal(CustomerReordered, order.CustomerSnapshotJson);
    }
}
