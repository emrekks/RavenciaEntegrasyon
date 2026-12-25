using System.Globalization;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The 31 to 100 desi prices are the ones of docs/kargo-tarifeleri, every row of them, and the reports use them.
public sealed class ReportHeavyParcelTariffTests
{
    private static List<string[]> Rows(string file) => File.ReadAllLines(Path.Combine(TestRepository.Root(), "docs", "kargo-tarifeleri", file))
        .Where(line => line.Length > 0 && line[0] != '#').Select(line => line.Split('\t')).ToList();

    private static decimal Price(string text) => decimal.Parse(text, CultureInfo.InvariantCulture);

    [Fact]
    public void The_tables_hold_every_listed_price()
    {
        foreach (var (file, tables) in new[] { ("n11-2026-10-24.tsv", ReportHeavyParcelTariff.N11), ("pazarama-2026-10-07.tsv", ReportHeavyParcelTariff.Pazarama) })
        {
            var rows = Rows(file);
            foreach (var (carrier, (table, perDesi)) in tables)
            {
                var column = Array.FindIndex(rows[0], name => string.Equals(name, carrier, StringComparison.OrdinalIgnoreCase));
                Assert.Equal(Enumerable.Range(31, 70).Select(desi => Price(rows.Single(row => row[0] == $"{desi}")[column])), table);
                var more = rows.Single(row => row[0].StartsWith('+'))[column];
                Assert.Equal(more == "-" ? null : Price(more), perDesi);
            }
        }
        var ptt = Rows("pttavm-2026-03-27.tsv");
        Assert.Equal(Enumerable.Range(31, 70).Select(desi => Price(ptt.Single(row => row[0] == $"{desi - 1}-{desi}")[1])), ReportHeavyParcelTariff.PttAvm.Table);
    }

    [Theory]
    [InlineData("N11", 50, "Aras Kargo", 635.98, false)]
    [InlineData("N11", 99, "Aras Kargo", 1251.91, false)]
    // From 100 desi on n11, above it on Pazarama, a heavy parcel charge comes on top: an assumption.
    [InlineData("N11", 100, "Aras Kargo", 1264.48, true)]
    [InlineData("N11", 110, "Aras Kargo", 1390.18, true)]
    [InlineData("PAZARAMA", 100, "Aras Kargo", 1165.84, false)]
    [InlineData("PAZARAMA", 31, "PTT Kargo", 605.89, false)]
    [InlineData("PAZARAMA", 101, "PTT Kargo", 2196.76, true)]
    [InlineData("PAZARAMA", 101, "Aras Kargo", 1176.85, true)]
    public void A_parcel_over_30_desi_takes_its_own_price(string platform, int desi, string carrier, decimal price, bool assumed)
    {
        Assert.Equal(price * 1.0235m * 1.2m, ReportPlatformCosts.For(platform, 900m, 0m, false, desi, carrier).Cargo);
        Assert.Equal(assumed, ReportPlatformCosts.UnstatedDesi(platform, desi, carrier));
    }

    [Fact]
    public void A_heavy_ptt_avm_parcel_takes_the_contract_price_up_to_100_desi()
    {
        Assert.Equal(199.90m, ReportPlatformCosts.For("PTTAVM", 900m, 0m, false, 31m, null).Cargo);
        Assert.Equal(1019.64m, ReportPlatformCosts.For("PTTAVM", 900m, 0m, false, 99.5m, null).Cargo);
        Assert.False(ReportPlatformCosts.UnstatedDesi("PTTAVM", 100m, null));
        Assert.True(ReportPlatformCosts.UnstatedDesi("PTTAVM", 101m, null));
        Assert.False(ReportPlatformCosts.UnstatedDesi("PTTAVM", 5m, null));
    }
}
