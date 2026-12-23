using System.Globalization;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// L33-K: the amounts in the partial send's reasons are written the Turkish way ("199,90 TL") whatever culture the process runs with.
public sealed class PttAvmPartialVariantTextCultureTests
{
    [Theory]
    [InlineData("")]
    [InlineData("tr-TR")]
    public void The_amounts_read_the_same_under_every_culture(string culture)
    {
        var product = new PttAvmPartialProduct("PS-MODEL", [Guid.NewGuid()], SentQuantity: 4, FamilyQuantity: 14, PreviousFamilyQuantity: 15, SentCodes: ["PS-MODEL/1"]);
        PttAvmProductStockRead Read(decimal price, decimal difference, decimal? withoutVat = null, decimal? vatRate = null) =>
            new(15m, price, [new("PS-MODEL/1", difference, 0m)], withoutVat, vatRate);

        var before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            Assert.Contains("199,90 TL'den 209,50 TL'ye", PttAvmPartialVariantPolicy.Judge(product, Read(199.9m, 0m), Read(209.5m, 0m)).Reason, StringComparison.Ordinal);
            Assert.Contains("(100,50 TL, %7,5 → 110,25 TL, %8)", PttAvmPartialVariantPolicy.Judge(product, Read(0m, 0m, 100.5m, 7.5m), Read(0m, 0m, 110.25m, 8m)).Reason, StringComparison.Ordinal);
            Assert.Contains("(10,50 → 12,00 TL)", PttAvmPartialVariantPolicy.Judge(product, Read(120m, 10.5m), Read(120m, 12m)).Reason, StringComparison.Ordinal);
        }
        finally { CultureInfo.CurrentCulture = before; }
    }
}
