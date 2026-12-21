using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// A NEW invoice and its preview list their lines in the marketplace's line order (owner, 15 Dec 2026), the same helper
// as the order screens (OrderLineOrdering). Only positions move; the lines themselves stay as they are.
public sealed class InvoiceLineArrangementTests
{
    private static Guid Id(int n) => new($"01900000-0000-7000-8000-{n:D12}");

    private static OrderLine Order(int n, string external) =>
        new() { Id = Id(n), ExternalLineId = external, Sku = "S", TitleSnapshot = "T" + n, RawStatus = "Created" };

    private static InvoicePackageLineCalculation Calc(Guid? id, string name) =>
        new(id ?? Guid.Empty, name, null, 1m, 10m, 0m, 20m, 2m, 12m);

    private static Dictionary<Guid, string> Map(params (int N, string External)[] items) =>
        items.ToDictionary(x => Id(x.N), x => x.External);

    [Fact]
    public void Arrange_SortsByTheMarketplaceLineNumber_NotByIdOrInputOrder()
    {
        var map = Map((1, "30"), (2, "4"), (3, "100"));
        var result = InvoiceLineArrangement.Arrange(new Guid?[] { Id(1), Id(2), Id(3) }, x => x, map);
        // 4 < 30 < 100 by value (not text order, where "100" < "30" < "4").
        Assert.Equal([Id(2), Id(1), Id(3)], result.Select(x => x!.Value));
    }

    [Fact]
    public void Arrange_PutsLinesWithoutAnOrderLine_OrNotInTheMap_Last_InTheirOwnOrder()
    {
        var unknown = Id(9);
        var map = Map((1, "5"), (2, "2"));
        var input = new Guid?[] { null, Id(1), unknown, Id(2), null };
        var result = InvoiceLineArrangement.Arrange(input, x => x, map);
        Assert.Equal([Id(2), Id(1)], result.Take(2).Select(x => x!.Value));
        // Null and unknown order lines share the "no id" slot; the tail follows the order line id (null = empty guid first), stable.
        Assert.Equal(3, result.Count - 2);
        Assert.Contains(unknown, result.Skip(2).Select(x => x ?? Guid.Empty));
        Assert.Equal(2, result.Skip(2).Count(x => x is null));
    }

    [Fact]
    public void Arrange_KeepsTheInputOrder_ForLinesOfTheSameOrderLine()
    {
        var map = Map((1, "1"), (2, "2"));
        var lines = new[] { (Id(2), "b1"), (Id(1), "a"), (Id(2), "b2"), (Id(2), "b3") };
        var result = InvoiceLineArrangement.Arrange(lines, x => x.Item1, map);
        Assert.Equal(["a", "b1", "b2", "b3"], result.Select(x => x.Item2));
    }

    [Fact]
    public void Arrange_OrdersNumberIdsBeforeTextIds_AndTextIdsOrdinally()
    {
        var map = Map((1, "B-2"), (2, "7"), (3, "A-1"), (4, "007"));
        var result = InvoiceLineArrangement.Arrange(new Guid?[] { Id(1), Id(2), Id(3), Id(4) }, x => x, map);
        Assert.Equal([Id(4), Id(2), Id(3), Id(1)], result.Select(x => x!.Value));
    }

    [Fact]
    public void Arrange_OfNothing_IsEmpty_AndDoesNotChangeTheInputList()
    {
        Assert.Empty(InvoiceLineArrangement.Arrange(Array.Empty<Guid?>(), x => x, Map()));
        var input = new List<Guid?> { Id(2), Id(1) };
        var result = InvoiceLineArrangement.Arrange(input, x => x, Map((1, "1"), (2, "2")));
        Assert.Equal([Id(2), Id(1)], input.Select(x => x!.Value));
        Assert.NotSame(input, result);
    }

    [Fact]
    public void Computed_ArrangesByTheOrderLines_AndKeepsEveryLineUnchanged()
    {
        var orderLines = new[] { Order(1, "20"), Order(2, "3"), Order(3, "11") };
        var a = Calc(Id(1), "A");
        var b = Calc(Id(2), "B");
        var c = Calc(Id(3), "C");
        var result = InvoiceLineArrangement.Computed([a, b, c], orderLines);
        Assert.Equal(["B", "C", "A"], result.Select(x => x.Description));
        Assert.Same(a, result[2]);
        Assert.Same(b, result[0]);
        Assert.Same(c, result[1]);
    }

    [Fact]
    public void Returned_ArrangesByTheOrderLines_LikeTheComputedLines()
    {
        var orderLines = new[] { Order(1, "9"), Order(2, "2") };
        var first = new InvoiceReturnedLine(Id(1), "Gömlek", "S1", 2m, 1m);
        var second = new InvoiceReturnedLine(Id(2), "Kazak", "S2", 1m, 1m);
        var result = InvoiceLineArrangement.Returned([first, second], orderLines);
        Assert.Equal([second, first], result);
    }

    [Fact]
    public void ExternalLineIds_MapsEveryOrderLineToItsMarketplaceLineNumber()
    {
        var map = InvoiceLineArrangement.ExternalLineIds([Order(1, "20"), Order(2, "3")]);
        Assert.Equal(2, map.Count);
        Assert.Equal("20", map[Id(1)]);
        Assert.Equal("3", map[Id(2)]);
        Assert.Empty(InvoiceLineArrangement.ExternalLineIds([]));
    }

    [Fact]
    public void ExternalLineIds_LastOneWins_WhenAnIdRepeats()
    {
        var map = InvoiceLineArrangement.ExternalLineIds([Order(1, "1"), Order(1, "2")]);
        Assert.Equal("2", Assert.Single(map).Value);
    }
}
