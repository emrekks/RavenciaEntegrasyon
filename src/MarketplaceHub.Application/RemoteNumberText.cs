using System.Globalization;
using System.Text.RegularExpressions;

namespace MarketplaceHub.Application;

/// <summary>
/// How a number a marketplace wrote as text is read, in one place: the mappers read their fields by it (RemoteJson, RemoteFields,
/// Shopify's amounts) and InvoiceIssuePolicy decides by it whether a line's VAT rate was reported. Two rules here would let a rate
/// the mapper could not read (and stored as 0) count as reported.
/// </summary>
public static class RemoteNumberText
{
    private const NumberStyles Plain = NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite | NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;

    // The exact Turkish money shape: a decimal comma with one or two digits after it, dots only as thousands groups.
    private static readonly Regex Turkish = new(@"^-?(\d{1,3}(\.\d{3})+|\d+),\d{1,2}$", RegexOptions.CultureInvariant);
    private static readonly CultureInfo TurkishCulture = CultureInfo.GetCultureInfo("tr-TR");

    /// <summary>"1234.50" (an exponent too). A comma is never read: "20,00" is unknown, not 2000.</summary>
    public static decimal? DotDecimal(string? text) => Read(text, Plain | NumberStyles.AllowExponent);

    /// <summary>As DotDecimal without an exponent: Shopify's Money and Decimal scalars.</summary>
    public static decimal? PlainDecimal(string? text) => Read(text, Plain);

    /// <summary>"130,50", "1.234,50": only the exact Turkish shape. Hepsiburada's mapper reads it after DotDecimal.</summary>
    public static decimal? TurkishMoney(string? text) =>
        text?.Trim() is { Length: > 0 } trimmed && Turkish.IsMatch(trimmed)
        && decimal.TryParse(trimmed, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowThousands, TurkishCulture, out var amount) ? amount : null;

    private static decimal? Read(string? text, NumberStyles styles) => decimal.TryParse(text, styles, CultureInfo.InvariantCulture, out var number) ? number : null;
}
