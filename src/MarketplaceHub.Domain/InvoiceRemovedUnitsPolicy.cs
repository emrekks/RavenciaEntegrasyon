namespace MarketplaceHub.Domain;

/// <summary>Which units of a line left the sale: cancelled ones or returned ones.</summary>
public enum InvoiceRemovalKind { Cancelled, Returned }

/// <summary>An order line with its cancelled and returned units, as the question "faturaya dahil edilsin mi?" sees it.</summary>
public sealed record InvoiceRemovalLine(Guid OrderLineId, decimal UnitPrice, decimal Ordered, decimal Cancelled, decimal Returned)
{
    public decimal CancelledUnits => Math.Clamp(Cancelled, 0m, Math.Max(0m, Ordered));
    public decimal ReturnedUnits => Math.Clamp(Returned, 0m, Math.Max(0m, Ordered) - CancelledUnits);
    public decimal Units(InvoiceRemovalKind kind) => kind == InvoiceRemovalKind.Cancelled ? CancelledUnits : ReturnedUnits;
}

/// <summary>One removed part of the order: the cancelled or the returned units of one line.</summary>
public readonly record struct InvoiceRemovedPart(Guid OrderLineId, InvoiceRemovalKind Kind);

/// <summary>
/// The totals of a sale invoice that holds removed units the owner chose to include (owner, 27 Dec 2026: "ürün dahil edilsin mi
/// diye sorsun"). The amount is the marketplace's own or the lines' own prices, never a share of a discount:
/// <list type="number">
/// <item>Totals of the marketplace that already are the chosen units' (the ones the invoice is worked out from, else the order's
/// own) are used as they are. With a discount in them only when no other choice of units adds up to the same amount, so it is
/// certain which units that discount was given for.</item>
/// <item>Otherwise only while no discount is known anywhere and the totals are the lines' own prices for some of the units: the
/// chosen units' prices are the amount, to the kuruş.</item>
/// <item>Otherwise there is no exact amount and the choice is refused.</item>
/// </list>
/// Nothing included is not asked here: that is InvoiceSaleReturnPolicy, unchanged.
/// </summary>
public static class InvoiceRemovedUnitsPolicy
{
    // More parts than this are not tried in every combination (2^n): then only none, all, one kind or the choice itself.
    private const int MaximumCombinedParts = 10;
    private const decimal Tolerance = 0.01m;

    /// <summary>The parts asked about, in the lines' order; empty unless some unit of the order is still sold.</summary>
    public static IReadOnlyList<InvoiceRemovedPart> Parts(IReadOnlyCollection<InvoiceRemovalLine> lines) =>
        lines.All(line => line.Ordered - line.CancelledUnits - line.ReturnedUnits <= 0) ? [] : [.. lines.SelectMany(line =>
            new[] { InvoiceRemovalKind.Returned, InvoiceRemovalKind.Cancelled }.Where(kind => line.Units(kind) > 0).Select(kind => new InvoiceRemovedPart(line.OrderLineId, kind)))];

    /// <param name="totals">The totals the invoice is worked out from (InvoiceAmounts.ResolveOrderTotals).</param>
    /// <param name="orderTotals">The order's own totals, which can still hold units its live packages no longer do.</param>
    /// <param name="discountElsewhere">A cancelled package of the order carried a discount: its units were not sold at the lines' prices.</param>
    /// <returns>The invoice's totals; null when they cannot be known exactly.</returns>
    public static InvoiceOrderTotals? Totals(IReadOnlyCollection<InvoiceRemovalLine> lines, IReadOnlyCollection<InvoiceRemovedPart> included, InvoiceOrderTotals totals, InvoiceOrderTotals orderTotals, bool discountElsewhere)
    {
        var target = Gross(lines, included);
        if (target <= 0) return null;
        var parts = Parts(lines);
        var choices = Combinations(parts, included);
        // Not every combination was tried: only "all of them" is still certain to be the one choice of its amount.
        var certain = parts.Count <= MaximumCombinedParts || parts.All(included.Contains);
        var own = Normal(totals);
        var order = Normal(orderTotals);
        if (own is null) return null;
        foreach (var candidate in new[] { own, order })
        {
            // The order's totals speak for more units than its packages': they cannot hold less discount than those.
            if (candidate is null || Math.Abs(candidate.GrossAmount - target) > Tolerance || candidate.DiscountAmount + Tolerance < own.DiscountAmount) continue;
            if (candidate.DiscountAmount == 0 || certain && Explained(lines, choices, candidate.GrossAmount).All(choice => SameUnits(lines, choice, included)))
                return candidate;
        }
        // An order total that does not add up holds an amount nobody explained, like a discount; one that was never read says nothing.
        var orderHasOther = order is null ? orderTotals.PayableAmount > 0 : order.DiscountAmount > 0;
        var onlyPrices = !discountElsewhere && own.DiscountAmount == 0 && !orderHasOther && Explained(lines, choices, own.GrossAmount).Any();
        return onlyPrices ? new(target, 0m, target) : null;
    }

    /// <summary>Some choice holding this part has an exact amount, the current one with it added tried first; that choice, or null.</summary>
    public static IReadOnlyCollection<InvoiceRemovedPart>? ExactWith(InvoiceRemovedPart part, IReadOnlyCollection<InvoiceRemovalLine> lines, IReadOnlyCollection<InvoiceRemovedPart> included,
        InvoiceOrderTotals totals, InvoiceOrderTotals orderTotals, bool discountElsewhere) =>
        Combinations(Parts(lines), [.. included.Append(part).Distinct()]).FirstOrDefault(choice => choice.Contains(part) && Totals(lines, choice, totals, orderTotals, discountElsewhere) is not null);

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

    private static decimal Quantity(InvoiceRemovalLine line, IReadOnlyCollection<InvoiceRemovedPart> included) =>
        line.Ordered - line.CancelledUnits - line.ReturnedUnits
        + (included.Contains(new(line.OrderLineId, InvoiceRemovalKind.Cancelled)) ? line.CancelledUnits : 0m)
        + (included.Contains(new(line.OrderLineId, InvoiceRemovalKind.Returned)) ? line.ReturnedUnits : 0m);

    private static decimal Gross(IEnumerable<InvoiceRemovalLine> lines, IReadOnlyCollection<InvoiceRemovedPart> included) =>
        lines.Sum(line => MoneyRounding.Round(Math.Max(0m, Quantity(line, included)) * line.UnitPrice));

    private static IEnumerable<IReadOnlyCollection<InvoiceRemovedPart>> Explained(IReadOnlyCollection<InvoiceRemovalLine> lines, IEnumerable<IReadOnlyCollection<InvoiceRemovedPart>> choices, decimal gross) =>
        choices.Where(choice => Math.Abs(Gross(lines, choice) - gross) <= Tolerance);

    // The same units on the invoice; a 0 TL gift carries no amount, so it does not tell two choices apart.
    private static bool SameUnits(IEnumerable<InvoiceRemovalLine> lines, IReadOnlyCollection<InvoiceRemovedPart> one, IReadOnlyCollection<InvoiceRemovedPart> other) =>
        lines.All(line => line.UnitPrice == 0 || Quantity(line, one) == Quantity(line, other));

    // The current choice first, then all, none, the returned ones, the cancelled ones, then every other one while they are few.
    private static List<IReadOnlyCollection<InvoiceRemovedPart>> Combinations(IReadOnlyList<InvoiceRemovedPart> parts, IReadOnlyCollection<InvoiceRemovedPart> current)
    {
        List<IReadOnlyCollection<InvoiceRemovedPart>> choices =
            [current, parts, [], [.. parts.Where(part => part.Kind == InvoiceRemovalKind.Returned)], [.. parts.Where(part => part.Kind == InvoiceRemovalKind.Cancelled)]];
        if (parts.Count <= MaximumCombinedParts)
            for (var mask = 1; mask < 1 << parts.Count; mask++)
                choices.Add([.. parts.Where((_, index) => (mask & 1 << index) != 0)]);
        return choices;
    }
}
