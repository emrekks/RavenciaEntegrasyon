using Xunit;

namespace MarketplaceHub.Application.Tests;

// One name per cargo company for every list filter (owner, 20 Dec 2026: "birden çok ptt, aras vs var, teke indirelim").
public sealed class CargoCompaniesTests
{
    // Every provider name the live packages and return claims hold (read-only SQL, 20 Dec 2026), with the company it is.
    [Theory]
    [InlineData("Aras Kargo", "Aras Kargo")]                       // Hepsiburada, n11, Pazarama
    [InlineData("Aras Kargo Marketplace", "Aras Kargo")]           // Trendyol
    [InlineData("BoxNow", "BoxNow")]                               // Trendyol
    [InlineData("DHL eCommerce", "DHL eCommerce")]                 // Shopify
    [InlineData("FANEX", "FANEX")]                                 // Trendyol returns
    [InlineData("hepsiJET", "HepsiJET")]                           // Hepsiburada
    [InlineData("Kolay Gelsin İade", "Kolay Gelsin")]              // n11 returns
    [InlineData("LOGISTIQ", "LOGISTIQ")]                           // Trendyol
    [InlineData("Other", CargoCompanies.Other)]                    // Shopify: the shop named no company
    [InlineData("ptt", "PTT Kargo")]                               // Shopify
    [InlineData("PTT Kargo", "PTT Kargo")]                         // n11, PTT AVM
    [InlineData("PTT Kargo Marketplace", "PTT Kargo")]             // Trendyol
    [InlineData("PTT Posta", "PTT Kargo")]                         // Shopify
    [InlineData("SHIPA", "SHIPA")]                                 // Trendyol
    [InlineData("Trendyol Express Marketplace", "Trendyol Express")] // Trendyol
    [InlineData("***", null)]                                      // Trendyol, masked
    [InlineData("", null)]                                         // PTT AVM, Shopify, Hepsiburada returns
    [InlineData(null, null)]
    public void Every_live_name_is_one_company(string? stored, string? company) => Assert.Equal(company, CargoCompanies.Name(stored));

    [Theory]
    [InlineData("  aras kargo  ", "Aras Kargo")]
    [InlineData("ARAS KARGO MARKETPLACE", "Aras Kargo")]
    [InlineData("YURTICI KARGO", "Yurtiçi Kargo")]
    [InlineData("Yurtiçi", "Yurtiçi Kargo")]
    [InlineData("DHL Express", "DHL")]
    [InlineData("Diğer", CargoCompanies.Other)]
    [InlineData("Bilinmeyen Firma Marketplace", "Bilinmeyen Firma")]
    public void Case_suffix_and_spelling_do_not_make_another_company(string stored, string company) => Assert.Equal(company, CargoCompanies.Name(stored));

    // A choice is the company name, or an older link's stored name that stands for its company.
    [Theory]
    [InlineData("ptt", "PTT Kargo", true)]
    [InlineData("PTT Posta", "PTT Kargo", true)]
    [InlineData("PTT Kargo Marketplace", "PTT Kargo Marketplace", true)]
    [InlineData("ptt", "PTT Kargo Marketplace", true)]
    [InlineData("Other", CargoCompanies.Other, true)]
    [InlineData("BOXNOW", "BoxNow", true)]
    [InlineData("Aras Kargo", "PTT Kargo", false)]
    [InlineData("DHL eCommerce", "DHL", false)]
    [InlineData("***", "***", false)]
    [InlineData(null, "PTT Kargo", false)]
    [InlineData("ptt", null, false)]
    public void A_stored_name_matches_its_company(string? stored, string? chosen, bool matches) => Assert.Equal(matches, CargoCompanies.Is(stored, chosen));

    private static readonly (string Name, int Orders)[] LiveOrders =
    [
        ("***", 13), ("Aras Kargo", 38), ("Aras Kargo Marketplace", 116), ("BoxNow", 1), ("DHL eCommerce", 1), ("hepsiJET", 82), ("LOGISTIQ", 8),
        ("Other", 9), ("ptt", 1), ("PTT Kargo", 3), ("PTT Kargo Marketplace", 226), ("PTT Posta", 1), ("SHIPA", 2), ("Trendyol Express Marketplace", 2311), ("", 2)
    ];

    [Fact]
    public void The_database_filter_takes_every_stored_name_of_the_company()
    {
        var stored = LiveOrders.Select(row => row.Name).ToArray();
        Assert.Equal(["PTT Kargo", "PTT Kargo Marketplace", "PTT Posta", "ptt"], CargoCompanies.StoredNames("PTT Kargo", stored));
        Assert.Equal(["Aras Kargo", "Aras Kargo Marketplace"], CargoCompanies.StoredNames("Aras Kargo", stored));
        Assert.Equal(["Other"], CargoCompanies.StoredNames(CargoCompanies.Other, stored));
        Assert.Equal(CargoCompanies.StoredNames("PTT Kargo", stored), CargoCompanies.StoredNames("PTT Kargo Marketplace", stored));
        Assert.Empty(CargoCompanies.StoredNames("***", stored));
        Assert.Empty(CargoCompanies.StoredNames("Yurtiçi Kargo", stored));
    }

    // The live Kargo choices of 20 Dec 2026 become one per company, their counts added up (one package per order there).
    [Fact]
    public void The_live_choices_add_up_per_company()
    {
        var choices = LiveOrders.Where(row => CargoCompanies.Name(row.Name) is not null)
            .GroupBy(row => CargoCompanies.Name(row.Name)!).ToDictionary(group => group.Key, group => group.Sum(row => row.Orders));
        Assert.Equal(new Dictionary<string, int>
        {
            ["Aras Kargo"] = 154,
            ["BoxNow"] = 1,
            ["DHL eCommerce"] = 1,
            ["HepsiJET"] = 82,
            ["LOGISTIQ"] = 8,
            [CargoCompanies.Other] = 9,
            ["PTT Kargo"] = 231,
            ["SHIPA"] = 2,
            ["Trendyol Express"] = 2311
        }, choices);
    }
}
