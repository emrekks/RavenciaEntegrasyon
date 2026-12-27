using MarketplaceHub.Domain;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// "İade edilen ürün faturaya dahil edilsin mi?" (owner, 27 Dec 2026): the amount of an invoice holding returned or cancelled units is
// the marketplace's own or the lines' own prices, never a share of a discount.
public sealed class InvoiceRemovedUnitsPolicyTests
{
    private static readonly Guid[] Ids = [.. Enumerable.Range(1, 14).Select(number => new Guid(number, 0, 0, new byte[8]))];

    private static readonly InvoiceTotalsReading Plain = new(false, false, false, true);

    // plain: the line itself says it was sold without a discount. The price is the one before the discount unless a test says otherwise.
    private static InvoiceRemovalLine Line(int id, decimal price, decimal ordered = 1, decimal cancelled = 0, decimal returned = 0, bool plain = false) => new(Ids[id], price, ordered, cancelled, returned, InvoicePriceBasis.BeforeDiscount, plain);
    private static InvoiceRemovedPart Returned(int id) => new(Ids[id], InvoiceRemovalKind.Returned);
    private static InvoiceRemovedPart Cancelled(int id) => new(Ids[id], InvoiceRemovalKind.Cancelled);
    private static InvoiceOrderTotals Totals(decimal gross, decimal discount = 0) => new(gross, discount, gross - discount);
    private static InvoiceOrderTotals? Amount(InvoiceRemovalLine[] lines, InvoiceRemovedPart[] included, InvoiceOrderTotals totals, InvoiceOrderTotals? order = null, bool elsewhere = false, InvoiceTotalsReading? reading = null) =>
        new InvoiceRemovedUnitsPolicy(lines, totals, order ?? totals, elsewhere, reading ?? Plain).Totals(included);
    private static bool CanInclude(InvoiceRemovedPart part, InvoiceRemovalLine[] lines, InvoiceOrderTotals totals, InvoiceOrderTotals? order = null) =>
        new InvoiceRemovedUnitsPolicy(lines, totals, order ?? totals, false, Plain).ExactWith(part, []) is not null;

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
    [InlineData(200, false, true)] // The totals still hold the returned one, without a discount.
    [InlineData(100, true, true)] // The marketplace has taken it out already; its line says it had no discount.
    [InlineData(100, false, false)] // Its discount, if it had one, left the totals with it.
    public void Without_a_discount_the_lines_prices_are_the_amount(int gross, bool plain, bool known)
    {
        Assert.Equal(known ? Totals(200) : null, Amount([Line(0, 100), Line(1, 100, returned: 1, plain: plain)], [Returned(1)], Totals(gross)));
        Assert.Equal(known ? Totals(200) : null, Amount([Line(0, 100), Line(1, 100, cancelled: 1, plain: plain)], [Cancelled(1)], Totals(gross)));
    }

    // Review of 27 Dec 2026: the order says 150, its live packages 100, and no choice of its units costs 150.
    [Fact]
    public void An_order_total_no_choice_explains_refuses_the_prices()
    {
        InvoiceRemovalLine[] lines = [Line(0, 100), Line(1, 100, cancelled: 1, plain: true)];
        Assert.Equal(Totals(200), Amount(lines, [Cancelled(1)], Totals(100)));
        Assert.Null(Amount(lines, [Cancelled(1)], Totals(100), Totals(150)));
        Assert.False(CanInclude(Cancelled(1), lines, Totals(100), Totals(150)));
        Assert.False(new InvoiceRemovedUnitsPolicy(lines, Totals(100), Totals(150), false, Plain).TotalsExplained);
    }

    // A total of the kept and the returned one could be of the kept and the cancelled one: only a marketplace that takes cancelled units out settles it.
    [Fact]
    public void A_total_two_choices_explain_is_proof_of_neither()
    {
        InvoiceRemovalLine[] lines = [Line(0, 100), Line(1, 100, returned: 1), Line(2, 100, cancelled: 1)];
        Assert.Null(Amount(lines, [Returned(1)], Totals(200)));
        Assert.Null(Amount(lines, [Cancelled(2)], Totals(200)));
        var leavesOut = Plain with { TotalsLeaveCancelledOut = true };
        Assert.Equal(Totals(200), Amount(lines, [Returned(1)], Totals(200), reading: leavesOut));
        Assert.Null(Amount(lines, [Cancelled(2)], Totals(200), reading: leavesOut));
        Assert.Equal(Totals(200, 20), Amount(lines, [Returned(1)], Totals(200, 20), reading: leavesOut));
    }

    [Fact]
    public void A_shared_out_discount_is_no_amount()
    {
        InvoiceRemovalLine[] back = [Line(0, 100), Line(1, 60, returned: 1)], gone = [Line(0, 100), Line(1, 60, cancelled: 1)];
        var (sharesReturned, sharesCancelled) = (Plain with { SharesReturnedDiscount = true }, Plain with { SharesCancelledDiscount = true });
        Assert.Null(Amount(back, [Returned(1)], Totals(160, 16), reading: sharesReturned));
        Assert.Equal(Totals(160, 16), Amount(back, [Returned(1)], Totals(160, 16), reading: sharesCancelled));
        Assert.Null(Amount(gone, [Cancelled(1)], Totals(160, 16), reading: sharesCancelled));
        Assert.Equal(Totals(160), Amount(back, [Returned(1)], Totals(160), reading: sharesReturned));
    }

    [Fact]
    public void Without_a_discount_some_can_be_included_and_others_not()
    {
        InvoiceRemovalLine[] lines = [Line(0, 100, 3, 1, 1, true), Line(1, 40, returned: 1, plain: true), Line(2, 25, cancelled: 1, plain: true)];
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
        // Without a discount in the total the other one can still have had one; unless its line says it had none.
        Assert.Null(Amount(lines, [Returned(1)], Totals(150)));
        Assert.Equal(Totals(150), Amount([lines[0], lines[1] with { PaidAtItsPrice = true }, lines[2]], [Returned(1)], Totals(150)));
    }

    [Fact]
    public void A_discount_known_anywhere_forbids_the_lines_prices()
    {
        InvoiceRemovalLine[] lines = [Line(0, 100), Line(1, 60, cancelled: 1, plain: true)];
        Assert.Equal(Totals(160), Amount(lines, [Cancelled(1)], Totals(100)));
        Assert.Null(Amount(lines, [Cancelled(1)], Totals(100), elsewhere: true));
        // An order total without that discount does not hold the unit's own amount either.
        Assert.Null(Amount(lines, [Cancelled(1)], Totals(100), Totals(160), elsewhere: true));
        Assert.Equal(Totals(160, 10), Amount(lines, [Cancelled(1)], Totals(100), Totals(160, 10), elsewhere: true));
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

    // Review of 27 Dec 2026: 3 x 66.67 paid and a cancelled 100 add up to the 300 the kept ones cost before their discount.
    [Fact]
    public void Prices_are_only_compared_with_a_total_of_their_kind()
    {
        static InvoiceRemovalLine As(InvoicePriceBasis basis, InvoiceRemovalLine line) => line with { Basis = basis };
        InvoiceRemovalLine[] Lines(InvoicePriceBasis kept, InvoicePriceBasis gone) => [As(kept, Line(0, 66.67m, 3)), As(gone, Line(1, 100, cancelled: 1, plain: true))];
        var (before, after) = (InvoicePriceBasis.BeforeDiscount, InvoicePriceBasis.AfterDiscount);
        Assert.Null(Amount(Lines(after, after), [Cancelled(1)], Totals(300, 100)));
        // Without a discount anywhere both kinds are the same amount.
        Assert.Equal(Totals(300.01m), Amount(Lines(after, after), [Cancelled(1)], Totals(200.01m)));
        Assert.Equal(Totals(300.01m), Amount(Lines(before, before), [Cancelled(1)], Totals(200.01m)));
        foreach (var other in new[] { InvoicePriceBasis.Unknown, InvoicePriceBasis.HidesDiscount, before })
        {
            Assert.Null(Amount(Lines(after, other), [Cancelled(1)], Totals(200.01m)));
            Assert.Null(Amount(Lines(other, after), [Cancelled(1)], Totals(200.01m)));
        }
        Assert.True(new InvoiceRemovedUnitsPolicy(Lines(before, InvoicePriceBasis.HidesDiscount), Totals(200.01m), Totals(200.01m), false, Plain).DiscountKnown);
        Assert.False(new InvoiceRemovedUnitsPolicy(Lines(after, before), Totals(200.01m), Totals(200.01m), false, Plain).TotalsExplained);
        // A gift need not say what kind of price it is.
        Assert.Equal(Totals(200), Amount([Line(0, 100), Line(1, 100, returned: 1), As(InvoicePriceBasis.Unknown, Line(2, 0))], [Returned(1)], Totals(200)));
    }

    // Where a cancelled line can come back with its discount or its price set to 0, nothing tells what was paid for the unit.
    [Fact]
    public void A_cancelled_unit_is_refused_where_its_line_may_have_been_emptied()
    {
        var emptied = Plain with { CancelledLinesStay = false };
        InvoiceRemovalLine[] lines = [Line(0, 100), Line(1, 60, 2, 1, 1, true), Line(2, 0, cancelled: 1, plain: true), Line(3, 40, returned: 1, plain: true)];
        Assert.Null(Amount(lines, [Cancelled(1)], Totals(260), reading: emptied));
        Assert.Null(Amount(lines, [Cancelled(2)], Totals(260), reading: emptied));
        Assert.Null(Amount(lines, InvoiceRemovedUnitsPolicy.Parts(lines).ToArray(), Totals(260), reading: emptied));
        Assert.Equal(Totals(140), Amount(lines, [Returned(3)], Totals(100), reading: emptied));
        Assert.Null(Amount(lines, [Returned(1)], Totals(100), reading: emptied));
        Assert.Equal(Totals(160), Amount(lines, [Returned(1)], Totals(100)));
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
        Assert.Equal(Totals(13.34m), Amount([Line(0, 3.335m), Line(1, 3.333m, 3, 0, 2, true)], [Returned(1)], Totals(6.67m)));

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

    // Asked about in the confirm's transaction (review, 27 Dec 2026: 0.8 s with ten parts, as every total was explained anew for each choice).
    [Fact]
    public void Ten_removed_lines_are_worked_out_at_once()
    {
        InvoiceRemovalLine[] lines = [Line(0, 1000), .. Enumerable.Range(1, 10).Select(id => Line(id, 10 + id, returned: 1)), Line(11, 5), Line(12, 7)];
        var parts = InvoiceRemovedUnitsPolicy.Parts(lines).ToArray();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (var run = 0; run < 10; run++)
        {
            var policy = new InvoiceRemovedUnitsPolicy(lines, Totals(1040, 40), Totals(1040, 40), false, Plain);
            Assert.All(parts, part => Assert.Null(policy.ExactWith(part, [])));
        }
        Assert.True(watch.ElapsedMilliseconds < 1000, $"{watch.ElapsedMilliseconds / 10} ms an order");
    }
}
