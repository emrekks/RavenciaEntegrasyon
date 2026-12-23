using System.Globalization;

namespace MarketplaceHub.Infrastructure.Persistence;

// A share (0.125) as the report notes write it: "%12,5". The process has no culture of its own, so the comma is asked for here.
internal static class ReportPercent
{
    private static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");

    public static string Of(decimal share) => "%" + (share * 100).ToString("N1", Turkish);
}
