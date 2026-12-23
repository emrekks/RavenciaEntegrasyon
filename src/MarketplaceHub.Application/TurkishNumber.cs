using System.Globalization;

namespace MarketplaceHub.Application;

// A whole number as Turkish writes it in the panel's texts: "3.407". The process runs without a culture of its own (invariant:
// "3,407"), so a text never leaves the grouping to ":N0" alone. The separators are named here, not read from the machine's
// culture data. For texts only: never for a value sent to a marketplace.
public static class TurkishNumber
{
    private static readonly NumberFormatInfo Format = NumberFormatInfo.ReadOnly(new NumberFormatInfo { NumberGroupSeparator = ".", NumberDecimalSeparator = "," });

    public static string Count(int value) => value.ToString("N0", Format);

    // An amount with its two kuruş digits: "199,90" (nothing for no amount).
    public static string Amount(decimal? value) => value is { } amount ? amount.ToString("0.00", Format) : "";

    // A rate with the digits it has: "7,5", "8".
    public static string Rate(decimal? value) => value is { } rate ? rate.ToString("0.##", Format) : "";
}
