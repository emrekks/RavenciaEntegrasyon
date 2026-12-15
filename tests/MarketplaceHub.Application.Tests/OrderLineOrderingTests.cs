using MarketplaceHub.Domain;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The one order of an order's lines on the order and return screens (OrderLineOrdering).
public sealed class OrderLineOrderingTests
{
    private static OrderLine Line(string externalLineId, Guid? id = null) => new()
    {
        Id = id ?? Guid.CreateVersion7(),
        ExternalLineId = externalLineId,
        Sku = "S",
        TitleSnapshot = "T",
        RawStatus = "Created"
    };

    private static string[] Ordered(params string[] externalLineIds) =>
        [.. externalLineIds.Select(id => Line(id)).InLineOrder().Select(line => line.ExternalLineId)];

    [Fact]
    public void NumericIds_SortByValueNotByText()
    {
        Assert.Equal(["2", "10", "100", "3389562511"], Ordered("100", "3389562511", "10", "2"));
    }

    [Fact]
    public void TextIds_SortOrdinal()
    {
        // Hepsiburada / Pazarama ids: ordinal, so upper case before lower case and no culture rules.
        Assert.Equal(["B-2", "a-1", "b-1", "ç-1"], Ordered("b-1", "ç-1", "a-1", "B-2"));
    }

    [Fact]
    public void MixedIds_NumbersFirstThenText()
    {
        Assert.Equal(["9", "12", "1a", "A", "x9"], Ordered("x9", "A", "12", "1a", "9"));
    }

    [Fact]
    public void SignsSpacesAndNonAsciiDigits_AreText()
    {
        // Only ASCII digits make a number: "-5", "+5", " 5" and Arabic-Indic "٥" are text, after every number.
        Assert.Equal(["5", "50", " 5", "+5", "-5", "٥"], Ordered("-5", "٥", "50", " 5", "+5", "5"));
    }

    [Fact]
    public void DigitsTooLongForLong_SortByValueToo()
    {
        var huge = "99999999999999999999999"; // > long.MaxValue (9223372036854775807)
        var bigger = "100000000000000000000000";
        var longMax = long.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(["7", longMax, huge, bigger, "a"], Ordered("a", bigger, huge, "7", longMax));
    }

    [Fact]
    public void LeadingZeros_CountByValue_EqualValuesOrdinal()
    {
        Assert.Equal(["0", "000", "007", "7", "08", "10"], Ordered("10", "7", "08", "000", "007", "0"));
    }

    [Fact]
    public void SameKey_FallsBackToId()
    {
        var first = new Guid("01900000-0000-7000-8000-000000000001");
        var second = new Guid("01900000-0000-7000-8000-000000000002");
        var lines = new[] { Line("5", second), Line("5", first), Line("abc", second), Line("abc", first) };
        Assert.Equal([("5", first), ("5", second), ("abc", first), ("abc", second)],
            lines.InLineOrder().Select(line => (line.ExternalLineId, line.Id)));
    }

    [Fact]
    public void EmptyId_IsText_FirstAmongTexts()
    {
        Assert.Equal(["3", "", "a"], Ordered("a", "", "3"));
    }

    [Fact]
    public void Empty_And_Single()
    {
        Assert.Empty(Array.Empty<OrderLine>().InLineOrder());
        Assert.Equal(["x"], Ordered("x"));
    }

    [Fact]
    public void Compare_IsAntisymmetric_AndNullLast()
    {
        string?[] keys = [null, "", "0", "00", "1", "10", "99999999999999999999", "a", "A", "-1"];
        foreach (var left in keys)
            foreach (var right in keys)
                Assert.Equal(-OrderLineOrdering.Compare(left, right), OrderLineOrdering.Compare(right, left));
        Assert.True(OrderLineOrdering.Compare(null, "z") > 0);
        Assert.True(OrderLineOrdering.Compare("1", null) < 0);
        Assert.Equal(0, OrderLineOrdering.Compare(null, null));
    }

    [Fact]
    public void Rows_FollowTheirOrderLine_MissingOrderLineLast()
    {
        var one = Line("1");
        var two = Line("2");
        var rowA = (Id: new Guid("01900000-0000-7000-8000-00000000000a"), Line: (OrderLine?)two);
        var rowB = (Id: new Guid("01900000-0000-7000-8000-00000000000b"), Line: (OrderLine?)null);
        var rowC = (Id: new Guid("01900000-0000-7000-8000-00000000000c"), Line: (OrderLine?)one);
        var rowD = (Id: new Guid("01900000-0000-7000-8000-00000000000d"), Line: (OrderLine?)one);
        // Rows of the same order line keep the order they came in (the readers hand them over in the database's id order).
        var ordered = new[] { rowB, rowD, rowA, rowC }.InLineOrder(row => row.Line).Select(row => row.Id);
        Assert.Equal([rowD.Id, rowC.Id, rowA.Id, rowB.Id], ordered);
        // The overload over carried keys gives the same order.
        var carried = new[] { rowB, rowD, rowA, rowC }.InLineOrder(row => row.Line?.ExternalLineId, row => row.Line?.Id).Select(row => row.Id);
        Assert.Equal(ordered, carried);
    }

    // Rows that carry their order line's keys themselves: the same ExternalLineId falls back to the order line's Id, and a
    // row without an order line (no keys) comes after every row.
    [Fact]
    public void CarriedKeys_SameExternalLineId_FallsBackToTheOrderLineId_MissingLast()
    {
        var first = new Guid("01900000-0000-7000-8000-000000000001");
        var second = new Guid("01900000-0000-7000-8000-000000000002");
        (string Name, string? ExternalLineId, Guid? OrderLineId)[] rows =
        [
            ("no order line", null, null),
            ("second", "5", second),
            ("first", "5", first),
            ("earlier line", "4", second)
        ];
        Assert.Equal(["earlier line", "first", "second", "no order line"],
            rows.InLineOrder(row => row.ExternalLineId, row => row.OrderLineId).Select(row => row.Name));
    }
}
