using System.Globalization;

namespace MarketplaceHub.Application;

// A whole number as Turkish writes it in the panel's texts: "3.407". The process runs without a culture of its own (invariant:
// "3,407"), so a text never leaves the grouping to ":N0" alone. The separators are named here, not read from the machine's
// culture data. For texts only: never for a value sent to a marketplace.
public static class TurkishNumber
{
    private static readonly NumberFormatInfo Format = NumberFormatInfo.ReadOnly(new NumberFormatInfo { NumberGroupSeparator = ".", NumberDecimalSeparator = "," });

    public static string Count(int value) => value.ToString("N0", Format);
}
