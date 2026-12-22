using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The server's choice between same-named marketplace values; the panel's own buttons follow the same order (same-named-value.ts).
public sealed class SameNamedReferenceTests
{
    [Theory]
    [InlineData("Uzun Kol", "", "8855331:Uzun kol|4258418:Uzun Kol", "4258418")] // written the same
    [InlineData("Uzun kol", "4258418", "8855331:Uzun kol|4258418:Uzun Kol", "8855331")] // before the store's own use
    [InlineData("UZUN KOL", "8855331", "8855331:Uzun kol|4258418:Uzun Kol", "8855331")] // the store's own use
    [InlineData("Pembe", "", "20000009:Pembe|9000008:Pembe", "9000008")] // the lowest id, by number
    [InlineData("Siyah", "", " Siyah: Siyah|Siyah:Siyah", "Siyah")] // the clean one
    public void Chooses(string panelName, string used, string candidates, string expected)
    {
        var values = candidates.Split('|').Select(x => x.Split(':')).ToList();
        foreach (var order in new[] { values, values.AsEnumerable().Reverse() })
            Assert.Equal(expected, SameNamedReference.Choose(panelName, order, x => x[1], x => x[0], new HashSet<string> { used })[0]);
    }
}
