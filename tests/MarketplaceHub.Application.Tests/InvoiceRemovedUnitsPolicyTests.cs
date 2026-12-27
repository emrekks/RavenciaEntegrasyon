using MarketplaceHub.Domain;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// "İade edilen ürün faturaya dahil edilsin mi?" (owner, 27 Dec 2026): the amount of an invoice holding returned or cancelled units is
// the marketplace's own or the lines' own prices, never a share of a discount.
public sealed class InvoiceRemovedUnitsPolicyTests
{
    private static readonly Guid[] Ids = [.. Enumerable.Range(1, 14).Select(number => new Guid(number, 0, 0, new byte[8]))];

    private static InvoiceRemovalLine Line(int id, decimal price, decimal ordered = 1, decimal cancelled = 0, decimal returned = 0) => new(Ids[id], price, ordered, cancelled, returned);
    private static InvoiceRemovedPart Returned(int id) => new(Ids[id], InvoiceRemovalKind.Returned);
    private static InvoiceRemovedPart Cancelled(int id) => new(Ids[id], InvoiceRemovalKind.Cancelled);
    private static InvoiceOrderTotals Totals(decimal gross, decimal discount = 0) => new(gross, discount, gross - discount);
    private static InvoiceOrderTotals? Amount(InvoiceRemovalLine[] lines, InvoiceRemovedPart[] included, InvoiceOrderTotals totals, InvoiceOrderTotals? order = null, bool elsewhere = false) =>
        InvoiceRemovedUnitsPolicy.Totals(lines, included, totals, order ?? totals, elsewhere);
    private static bool CanInclude(InvoiceRemovedPart part, InvoiceRemovalLine[] lines, InvoiceOrderTotals totals, InvoiceOrderTotals? order = null) =>
        InvoiceRemovedUnitsPolicy.ExactWith(part, lines, [], totals, order ?? totals, false) is not null;

    [Fact]
    public void Only_an_order_that_still_sells_something_is_asked_about()
    {
        Assert.Equal([Returned(0), Cancelled(0), Returned(2)], InvoiceRemovedUnitsPolicy.Parts([Line(0, 10, 3, 1, 1), Line(1, 10), Line(2, 10, returned: 1)]));
        Assert.Empty(InvoiceRemovedUnitsPolicy.Parts([Line(0, 10, returned: 1), Line(1, 10, cancelled: 1)]));
        Assert.Empty(InvoiceRemovedUnitsPolicy.Parts([Line(0, 10, 2)]));
        // More units back than were still ordered are not asked about twice.
        Assert.Equal([Cancelled(0)], InvoiceRemovedUnitsPolicy.Parts([Line(0, 10, 1, 1, 1), Line(1, 10)]));
    }

    [Theory]
    [InlineData(200)] // The totals still hold the returned one.
    [InlineData(100)] // The marketplace has taken it out already.
    public void Without_a_discount_the_lines_prices_are_the_amount(int gross) =>
        Assert.Equal(Totals(200), Amount([Line(0, 100), Line(1, 100, returned: 1)], [Returned(1)], Totals(gross)));

    [Fact]
    public void Without_a_discount_some_can_be_included_and_others_not()
    {
        InvoiceRemovalLine[] lines = [Line(0, 100, 3, 1, 1), Line(1, 40, returned: 1), Line(2, 25, cancelled: 1)];
        foreach (var gross in new[] { 365m, 340m, 240m, 100m, 200m, 140m })
        {
            Assert.Equal(Totals(140), Amount(lines, [Returned(1)], Totals(gross)));
            Assert.Equal(Totals(225), Amount(lines, [Returned(0), Cancelled(2)], Totals(gross)));
            Assert.Equal(Totals(365), Amount(lines, [Returned(0), Cancelled(0), Returned(1), Cancelled(2)], Totals(gross)));
        }
    }

    [Fact]
    public void A_discounted_total_that_still_holds_everything_fits_only_everything()
    {
        InvoiceRemovalLine[] lines = [Line(0, 100), Line(1, 60, returned: 1), Line(2, 40, cancelled: 1)];
        var totals = Totals(200, 20);
        Assert.Equal(totals, Amount(lines, [Returned(1), Cancelled(2)], totals));
        Assert.Null(Amount(lines, [Returned(1)], totals));
        Assert.Null(Amount(lines, [Cancelled(2)], totals));
        // Each can be included, though only together with the other.
        Assert.True(CanInclude(Returned(1), lines, totals) && CanInclude(Cancelled(2), lines, totals));
    }

    [Fact]
    public void A_discounted_total_that_left_the_cancelled_ones_out_fits_the_returned_one()
    {
        InvoiceRemovalLine[] lines = [Line(0, 100), Line(1, 60, returned: 1), Line(2, 40, cancelled: 1)];
        var packages = Totals(160, 16);
        Assert.Equal(packages, Amount(lines, [Returned(1)], packages));
        Assert.Null(Amount(lines, [Cancelled(2)], packages));
        Assert.Null(Amount(lines, [Returned(1), Cancelled(2)], packages));
        Assert.False(CanInclude(Cancelled(2), lines, packages));
        // The order's own totals still hold the cancelled one: they are the amount for all of them.
        var order = Totals(200, 20);
        Assert.Equal(order, Amount(lines, [Returned(1), Cancelled(2)], packages, order));
        Assert.Null(Amount(lines, [Cancelled(2)], packages, order));
        // An order total with less discount than its packages contradicts them.
        Assert.Null(Amount(lines, [Returned(1), Cancelled(2)], packages, Totals(200, 5)));
    }

    // The marketplace took one of two equally priced products out of a discounted total; which one is not known.
    [Fact]
    public void A_discounted_total_that_fits_two_choices_fits_neither()
    {
        InvoiceRemovalLine[] lines = [Line(0, 100), Line(1, 50, returned: 1), Line(2, 50, cancelled: 1)];
        Assert.Null(Amount(lines, [Returned(1)], Totals(150, 15)));
        Assert.Null(Amount(lines, [Cancelled(2)], Totals(150, 15)));
        // Units of one line are the same product: either choice is the same invoice.
        Assert.Equal(Totals(200, 15), Amount([Line(0, 100, 3, 1, 1)], [Returned(0)], Totals(200, 15)));
        // Without a discount the amount is the same whichever it was.
        Assert.Equal(Totals(150), Amount(lines, [Returned(1)], Totals(150)));
    }

    [Fact]
    public void A_discount_known_anywhere_forbids_the_lines_prices()
    {
        InvoiceRemovalLine[] lines = [Line(0, 100), Line(1, 60, cancelled: 1)];
        Assert.Equal(Totals(160), Amount(lines, [Cancelled(1)], Totals(100)));
        Assert.Null(Amount(lines, [Cancelled(1)], Totals(100), elsewhere: true));
        Assert.Null(Amount(lines, [Cancelled(1)], Totals(100), new(100, 10, 90)));
        // Stated only as a lower amount to pay, or an amount that does not add up.
        Assert.Null(Amount(lines, [Cancelled(1)], Totals(100), new(100, 0, 90)));
        Assert.Null(Amount(lines, [Cancelled(1)], Totals(100), new(100, 5, 80)));
        // An order total that was never read says nothing.
        Assert.Equal(Totals(160), Amount(lines, [Cancelled(1)], Totals(100), new(0, 0, 0)));
    }

    [Fact]
    public void Totals_the_products_do_not_explain_are_refused()
    {
        InvoiceRemovalLine[] lines = [Line(0, 100), Line(1, 60, returned: 1)];
        Assert.Null(Amount(lines, [Returned(1)], Totals(129.90m)));
        Assert.Null(Amount(lines, [Returned(1)], new(160, 10, 160)));
        Assert.Null(Amount(lines, [Returned(1)], new(0, 0, 0)));
        Assert.False(CanInclude(Returned(1), lines, Totals(129.90m)));
    }

    [Fact]
    public void A_gift_changes_no_amount()
    {
        InvoiceRemovalLine[] lines = [Line(0, 100), Line(1, 0, returned: 1), Line(2, 50, returned: 1)];
        Assert.Equal(Totals(150, 15), Amount(lines, [Returned(2)], Totals(150, 15)));
        Assert.Equal(Totals(150, 15), Amount(lines, [Returned(1), Returned(2)], Totals(150, 15)));
        Assert.Null(Amount(lines, [Returned(1)], Totals(150, 15)));
        Assert.Equal(Totals(100, 10), Amount(lines, [Returned(1)], Totals(100, 10)));
    }

    [Fact]
    public void Prices_are_rounded_per_line_as_the_invoice_rounds_them() =>
        Assert.Equal(Totals(13.34m), Amount([Line(0, 3.335m), Line(1, 3.333m, 3, 0, 2)], [Returned(1)], Totals(6.67m)));

    // Too many parts to try every choice: a discounted amount is certain only for all of them; prices alone stay exact.
    [Fact]
    public void Many_removed_lines_stay_exact_or_refused()
    {
        InvoiceRemovalLine[] lines = [Line(0, 1000), .. Enumerable.Range(1, 12).Select(id => Line(id, id, returned: 1))];
        var parts = InvoiceRemovedUnitsPolicy.Parts(lines).ToArray();
        Assert.Equal(Totals(1078, 78), Amount(lines, parts, Totals(1078, 78)));
        Assert.Null(Amount(lines, [.. parts.Skip(1)], Totals(1077, 77)));
        Assert.Equal(Totals(1077), Amount(lines, [.. parts.Skip(1)], Totals(1078)));
        Assert.True(CanInclude(Returned(5), lines, Totals(1078, 78)));
    }
}
