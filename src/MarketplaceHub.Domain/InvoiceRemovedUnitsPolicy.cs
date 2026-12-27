namespace MarketplaceHub.Domain;

/// <summary>Which units of a line left the sale: cancelled ones or returned ones.</summary>
public enum InvoiceRemovalKind { Cancelled, Returned }

/// <summary>
/// What a line's stored unit price is: before the seller's discount (it adds up to a total's gross) or after it (to the amount paid).
/// HidesDiscount: the line names a discount neither its price nor the totals show.
/// </summary>
public enum InvoicePriceBasis { Unknown, HidesDiscount, BeforeDiscount, AfterDiscount }

/// <summary>An order line with its cancelled and returned units, as the question "faturaya dahil edilsin mi?" sees it.</summary>
/// <param name="PaidAtItsPrice">The line itself, as the marketplace sent it, says the customer paid its stored price for a unit; false when that is not known.</param>
public sealed record InvoiceRemovalLine(Guid OrderLineId, decimal UnitPrice, decimal Ordered, decimal Cancelled, decimal Returned, InvoicePriceBasis Basis = InvoicePriceBasis.Unknown, bool PaidAtItsPrice = false)
{
    public decimal CancelledUnits => Math.Clamp(Cancelled, 0m, Math.Max(0m, Ordered));
    public decimal ReturnedUnits => Math.Clamp(Returned, 0m, Math.Max(0m, Ordered) - CancelledUnits);
    public decimal Units(InvoiceRemovalKind kind) => kind == InvoiceRemovalKind.Cancelled ? CancelledUnits : ReturnedUnits;
}

/// <summary>One removed part of the order: the cancelled or the returned units of one line.</summary>
public readonly record struct InvoiceRemovedPart(Guid OrderLineId, InvoiceRemovalKind Kind);

/// <summary>
/// What a marketplace's totals say of the units that left the sale, as its order mapper builds them. TotalsLeaveCancelledOut: a
/// cancelled unit's price and its discount are in no total while another unit is still sold, so a total never speaks for one.
/// SharesCancelledDiscount, SharesReturnedDiscount: with such units in the order the discount in the totals is a calculated share.
/// CancelledLinesStay: a cancelled line is known to keep the price and the discount it was sold with. Where it can come back with either
/// set to 0, neither the line nor a total made of it says what the customer paid for the unit, and the unit is refused.
/// </summary>
public sealed record InvoiceTotalsReading(bool TotalsLeaveCancelledOut, bool SharesCancelledDiscount, bool SharesReturnedDiscount, bool CancelledLinesStay);

/// <summary>
/// The totals of a sale invoice that holds removed units the owner chose to include (owner, 27 Dec 2026: "ürün dahil edilsin mi
/// diye sorsun"). The amount is the marketplace's own or the lines' own prices, never a share of a discount:
/// <list type="number">
/// <item>Totals of the marketplace that already are the chosen units' (the ones the invoice is worked out from, else the order's
/// own) are used as they are, but only when no other choice of units adds up to the same amount: then it is certain which units
/// the total, and a discount in it, is of.</item>
/// <item>Otherwise the chosen units' prices are the amount, while no discount is known anywhere, every total is the lines' own prices
/// for some of the units, and each included unit is known to have been paid at its price: its own line says so, or a total
/// without a discount can only be right with that unit in it. A discount that left the totals with its unit is seen by neither, so
/// a unit nothing is known of is refused.</item>
/// <item>Otherwise there is no exact amount and the choice is refused.</item>
/// </list>
/// Prices are only compared with a total of their own kind (InvoicePriceBasis): before the discount with the gross, after it with the
/// amount paid. Lines of two kinds, or of an unknown one, are refused. Prices after the discount beside a total that states one are
/// refused as well: the invoice itself adds its lines up to the gross (InvoiceAmounts.TryCalculatePackage), which they do not make.
/// Nothing included is not asked here: that is InvoiceSaleReturnPolicy, unchanged. One object an order: what its totals can be made
/// of is worked out once.
/// </summary>
public sealed class InvoiceRemovedUnitsPolicy
{
    // More parts than this are not tried in every combination (2^n): then only none and all of them explain a total.
    private const int MaximumCombinedParts = 10;
    private const decimal Tolerance = 0.01m;

    private readonly IReadOnlyCollection<InvoiceRemovalLine> lines;
    private readonly IReadOnlyList<InvoiceRemovedPart> parts;
    private readonly InvoiceTotalsReading reading;
    private readonly bool discountElsewhere;
    private readonly InvoicePriceBasis basis;
    private readonly Total? own;
    private readonly Total? order;

    // Totals that add up, with every choice of units they can be the price of.
    private sealed record Total(InvoiceOrderTotals Amounts, IReadOnlyList<IReadOnlyCollection<InvoiceRemovedPart>> Choices);

    /// <param name="totals">The totals the invoice is worked out from (InvoiceAmounts.ResolveOrderTotals).</param>
    /// <param name="orderTotals">The order's own totals, which can still hold units its live packages no longer do.</param>
    /// <param name="discountElsewhere">A cancelled package of the order carried a discount: its units were not sold at the lines' prices.</param>
    public InvoiceRemovedUnitsPolicy(IReadOnlyCollection<InvoiceRemovalLine> lines, InvoiceOrderTotals totals, InvoiceOrderTotals orderTotals, bool discountElsewhere, InvoiceTotalsReading reading)
    {
        (this.lines, this.reading, this.discountElsewhere) = (lines, reading, discountElsewhere);
        parts = Parts(lines);
        // A 0 TL gift adds nothing up, so it need not say what kind of price it is.
        var bases = lines.Where(line => line.UnitPrice != 0).Select(line => line.Basis).Distinct().ToList();
        basis = lines.Any(line => line.Basis == InvoicePriceBasis.HidesDiscount) ? InvoicePriceBasis.HidesDiscount : bases.Count == 1 ? bases[0] : InvoicePriceBasis.Unknown;
        var priced = PricedChoices();
        own = Read(totals, priced);
        order = Read(orderTotals, priced);
        DiscountKnown = discountElsewhere || basis == InvoicePriceBasis.HidesDiscount || own?.Amounts.DiscountAmount > 0 || order?.Amounts.DiscountAmount > 0;
        // An order total that does not add up holds an amount nobody explained; one that was never read says nothing.
        TotalsExplained = PricesAddUp && own?.Choices.Count > 0 && (order is null ? orderTotals.PayableAmount <= 0 : order.Choices.Count > 0);
    }

    public bool DiscountKnown { get; }

    /// <summary>The totals are the lines' own prices for some of the units.</summary>
    public bool TotalsExplained { get; }

    private bool PricesAddUp => basis is InvoicePriceBasis.BeforeDiscount or InvoicePriceBasis.AfterDiscount;

    /// <summary>The parts asked about, in the lines' order; empty unless some unit of the order is still sold.</summary>
    public static IReadOnlyList<InvoiceRemovedPart> Parts(IReadOnlyCollection<InvoiceRemovalLine> lines) =>
        lines.All(line => line.Ordered - line.CancelledUnits - line.ReturnedUnits <= 0) ? [] : [.. lines.SelectMany(line =>
            new[] { InvoiceRemovalKind.Returned, InvoiceRemovalKind.Cancelled }.Where(kind => line.Units(kind) > 0).Select(kind => new InvoiceRemovedPart(line.OrderLineId, kind)))];

    /// <returns>The invoice's totals with these units included; null when they cannot be known exactly.</returns>
    public InvoiceOrderTotals? Totals(IReadOnlyCollection<InvoiceRemovedPart> included)
    {
        var target = PriceOf(included);
        if (target <= 0 || own is null || !PricesAddUp || basis == InvoicePriceBasis.AfterDiscount && DiscountKnown) return null;
        if (!reading.CancelledLinesStay && included.Any(part => part.Kind == InvoiceRemovalKind.Cancelled)) return null;
        foreach (var candidate in new[] { own, order })
        {
            // The order's totals speak for more units than its packages': they cannot hold less discount than those.
            if (candidate is null || Math.Abs(OfItsKind(candidate.Amounts) - target) > Tolerance || candidate.Amounts.DiscountAmount + Tolerance < own.Amounts.DiscountAmount) continue;
            if (Uncertain(candidate.Amounts, included) || candidate.Choices.Count == 0 || !candidate.Choices.All(choice => SameUnits(choice, included))) continue;
            return candidate.Amounts;
        }
        return !DiscountKnown && TotalsExplained && included.All(PaidAtItsPrice) ? new(target, 0m, target) : null;
    }

    /// <summary>Some choice holding this part has an exact amount, the current one with it added tried first; that choice, or null.</summary>
    public IReadOnlyCollection<InvoiceRemovedPart>? ExactWith(InvoiceRemovedPart part, IReadOnlyCollection<InvoiceRemovedPart> included)
    {
        // An exact amount is a total's (its own choice of units) or the prices', which part's alone gives if any holding it does.
        IEnumerable<IReadOnlyCollection<InvoiceRemovedPart>> choices = [included, .. own?.Choices ?? [], .. order?.Choices ?? [], []];
        return choices.Select(choice => choice.Contains(part) ? choice : [.. choice, part]).FirstOrDefault(choice => Totals(choice) is not null);
    }

    // A discount given in shares is no amount of the marketplace's; and a cancelled unit whose package had a discount is not in a total without one.
    private bool Uncertain(InvoiceOrderTotals amounts, IReadOnlyCollection<InvoiceRemovedPart> included) => amounts.DiscountAmount > 0
        ? parts.Any(part => part.Kind == InvoiceRemovalKind.Cancelled ? reading.SharesCancelledDiscount : reading.SharesReturnedDiscount)
        : discountElsewhere && included.Any(part => part.Kind == InvoiceRemovalKind.Cancelled);

    // Where a cancellation can set a line's discount to 0, a line with cancelled units says nothing of its returned ones, and a total made of it neither.
    private bool PaidAtItsPrice(InvoiceRemovedPart part) => lines.First(line => line.OrderLineId == part.OrderLineId) is { } line
        && (line.UnitPrice == 0 || (reading.CancelledLinesStay || line.CancelledUnits == 0)
            && (line.PaidAtItsPrice || new[] { own, order }.Any(total => total is { Amounts.DiscountAmount: 0m, Choices.Count: > 0 } && total.Choices.All(choice => choice.Contains(part)))));

    // The total the lines' prices add up to.
    private decimal OfItsKind(InvoiceOrderTotals amounts) => basis == InvoicePriceBasis.AfterDiscount ? amounts.PayableAmount : amounts.GrossAmount;

    private Total? Read(InvoiceOrderTotals totals, IReadOnlyList<(IReadOnlyCollection<InvoiceRemovedPart> Choice, decimal Price)> priced) =>
        Normal(totals) is not { } amounts ? null : new(amounts, [.. priced.Where(item => Math.Abs(item.Price - OfItsKind(amounts)) <= Tolerance).Select(item => item.Choice)]);

    // Gross, discount and payable that fit each other; null when they do not say what the units cost.
    private static InvoiceOrderTotals? Normal(InvoiceOrderTotals totals)
    {
        var payable = MoneyRounding.Round(totals.PayableAmount);
        var discount = Math.Max(0m, MoneyRounding.Round(totals.DiscountAmount));
        var gross = totals.GrossAmount > 0 ? MoneyRounding.Round(totals.GrossAmount) : payable + discount;
        if (payable <= 0) return null;
        if (discount == 0 && gross - payable > Tolerance) discount = gross - payable;
        return Math.Abs(gross - discount - payable) > Tolerance ? null : new(gross, discount, payable);
    }

    // Every choice of units a total can hold, with its price.
    private List<(IReadOnlyCollection<InvoiceRemovedPart> Choice, decimal Price)> PricedChoices()
    {
        InvoiceRemovedPart[] held = [.. parts.Where(part => part.Kind == InvoiceRemovalKind.Returned || !reading.TotalsLeaveCancelledOut)];
        IEnumerable<int> masks = held.Length <= MaximumCombinedParts ? Enumerable.Range(0, 1 << held.Length) : [];
        IEnumerable<InvoiceRemovedPart[]> choices = held.Length > MaximumCombinedParts ? [[], held] : masks.Select(mask => held.Where((_, index) => (mask & 1 << index) != 0).ToArray());
        return [.. choices.Select(choice => ((IReadOnlyCollection<InvoiceRemovedPart>)choice, PriceOf(choice)))];
    }

    private static decimal Quantity(InvoiceRemovalLine line, IReadOnlyCollection<InvoiceRemovedPart> included) =>
        line.Ordered - line.CancelledUnits - line.ReturnedUnits
        + (line.CancelledUnits > 0 && included.Contains(new(line.OrderLineId, InvoiceRemovalKind.Cancelled)) ? line.CancelledUnits : 0m)
        + (line.ReturnedUnits > 0 && included.Contains(new(line.OrderLineId, InvoiceRemovalKind.Returned)) ? line.ReturnedUnits : 0m);

    private decimal PriceOf(IReadOnlyCollection<InvoiceRemovedPart> included) => lines.Sum(line => MoneyRounding.Round(Math.Max(0m, Quantity(line, included)) * line.UnitPrice));

    // The same units on the invoice; a 0 TL gift carries no amount, so it does not tell two choices apart.
    private bool SameUnits(IReadOnlyCollection<InvoiceRemovedPart> one, IReadOnlyCollection<InvoiceRemovedPart> other) =>
        lines.All(line => line.UnitPrice == 0 || Quantity(line, one) == Quantity(line, other));
}
