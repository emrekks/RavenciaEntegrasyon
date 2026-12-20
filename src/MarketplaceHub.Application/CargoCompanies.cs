using System.Globalization;

namespace MarketplaceHub.Application;

// The cargo company as one name whatever marketplace wrote it: Trendyol adds " Marketplace" ("PTT Kargo Marketplace"),
// Shopify writes "ptt" or "PTT Posta", n11 and Hepsiburada "PTT Kargo". Every list that names or filters by the company
// uses it (the Siparişler, İadeler and Faturalar filters and their counts, the order cards, the reports); the stored
// names stay as the marketplace wrote them and each row still shows its own.
public static class CargoCompanies
{
    public const string Other = "Diğer";

    private static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");

    // The first word the folded name contains decides ("dhl ecommerce" before "dhl").
    private static readonly (string Word, string Company)[] Companies =
    [
        ("trendyol express", "Trendyol Express"), ("hepsijet", "HepsiJET"), ("ptt", "PTT Kargo"), ("aras", "Aras Kargo"),
        ("yurtici", "Yurtiçi Kargo"), ("mng", "MNG Kargo"), ("surat", "Sürat Kargo"), ("kolay gelsin", "Kolay Gelsin"),
        ("sendeo", "Sendeo"), ("ups", "UPS"), ("dhl ecommerce", "DHL eCommerce"), ("dhl", "DHL"), ("fedex", "FedEx"),
        ("fanex", "FANEX"), ("logistiq", "LOGISTIQ")
    ];

    // Null for no company ("", a masked "***"); "Other" (Shopify, the shop named none) is Diğer. An unlisted company keeps
    // its own name without the suffix.
    public static string? Name(string? raw)
    {
        var name = raw?.Trim();
        if (string.IsNullOrEmpty(name) || name.All(character => character == '*')) return null;
        if (name.EndsWith(" Marketplace", StringComparison.OrdinalIgnoreCase)) name = name[..^" Marketplace".Length].TrimEnd();
        var folded = name.ToLower(Turkish).Replace('ı', 'i').Replace('ç', 'c').Replace('ş', 's').Replace('ğ', 'g').Replace('ü', 'u').Replace('ö', 'o');
        foreach (var (word, company) in Companies)
            if (folded.Contains(word, StringComparison.Ordinal)) return company;
        return folded is "other" or "diger" ? Other : name;
    }

    // Whether a stored name is the chosen company's. The choice is a company name, or a stored name (an older link) that
    // stands for its company; an unlisted company matches whatever its case ("BoxNow", "BOXNOW").
    public static bool Is(string? stored, string? chosen) =>
        Name(stored) is { } company && Name(chosen) is { } wanted && string.Equals(company, wanted, StringComparison.OrdinalIgnoreCase);

    // The stored names a database filter matches for the chosen company, out of the names the rows hold.
    public static string[] StoredNames(string chosen, IEnumerable<string?> stored) =>
        [.. stored.OfType<string>().Where(name => Is(name, chosen)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
}
