namespace MarketplaceHub.Domain;

// The one order of an order's lines on every screen that lists them (order list, order detail, returns, the cancelled
// order notice's product list), in memory after the read: the database is not asked to sort by it (a numeric cast of a
// text line id would fail in PostgreSQL).
//   1. Lines whose ExternalLineId is a whole number (ASCII digits only; no sign, space or other digit) first, by its
//      value. Any length: the digits are compared by length after the leading zeros, then digit by digit, so an id too
//      long for a long sorts by its value too. Equal values ("7", "007") follow ordinal order.
//   2. Then the other ids (Hepsiburada and Pazarama text ids, an empty id) by ordinal order.
//   3. Then the line's own Id. A missing id (a return line without its order line) comes after every line.
// OrderLine.Id alone was no order: version 7 ids of lines stored in the same millisecond are random, and on Trendyol
// the Id order differed from the marketplace's line numbers in 127 of 184 multi-line orders (30 days to 15 Dec 2026).
// A NEW invoice lists its lines in this order too (InvoiceLineArrangement, 15 Dec 2026): its amounts are still worked
// out with the lines in id order and only the positions move; a stored draft or an issued invoice keeps its saved order.
public static class OrderLineOrdering
{
    public static IComparer<string?> ExternalLineIdComparer { get; } = new LineIdComparer();

    public static IOrderedEnumerable<OrderLine> InLineOrder(this IEnumerable<OrderLine> lines) =>
        lines.OrderBy(line => line.ExternalLineId, ExternalLineIdComparer).ThenBy(line => line.Id);

    // Rows that each stand for an order line (a return line), in their order line's order; a row whose order line is
    // missing goes last. Rows of the same order line, and rows without one, keep the order they came in (the sort is
    // stable): the readers hand them over in the database's id order, so every reader of a claim's lines (the returns
    // list, its search, the return detail) takes the same first line.
    public static IOrderedEnumerable<T> InLineOrder<T>(this IEnumerable<T> rows, Func<T, OrderLine?> orderLine) =>
        rows.InLineOrder(row => orderLine(row)?.ExternalLineId, row => orderLine(row)?.Id);

    // The same, for rows that carry their order line's ExternalLineId and Id themselves (null: no order line).
    public static IOrderedEnumerable<T> InLineOrder<T>(this IEnumerable<T> rows, Func<T, string?> externalLineId, Func<T, Guid?> orderLineId) =>
        rows.OrderBy(externalLineId, ExternalLineIdComparer).ThenBy(row => orderLineId(row) ?? Guid.Empty);

    public static int Compare(string? left, string? right)
    {
        if (left is null || right is null) return left is null ? right is null ? 0 : 1 : -1;
        var leftNumber = IsWholeNumber(left);
        var rightNumber = IsWholeNumber(right);
        if (leftNumber != rightNumber) return leftNumber ? -1 : 1;
        if (leftNumber)
        {
            var leftDigits = left.AsSpan().TrimStart('0');
            var rightDigits = right.AsSpan().TrimStart('0');
            if (leftDigits.Length != rightDigits.Length) return leftDigits.Length < rightDigits.Length ? -1 : 1;
            var byValue = leftDigits.SequenceCompareTo(rightDigits);
            if (byValue != 0) return Math.Sign(byValue);
        }
        return Math.Sign(string.CompareOrdinal(left, right));
    }

    private static bool IsWholeNumber(string value)
    {
        if (value.Length == 0) return false;
        foreach (var character in value)
            if (!char.IsAsciiDigit(character)) return false;
        return true;
    }

    private sealed class LineIdComparer : IComparer<string?>
    {
        public int Compare(string? x, string? y) => OrderLineOrdering.Compare(x, y);
    }
}
