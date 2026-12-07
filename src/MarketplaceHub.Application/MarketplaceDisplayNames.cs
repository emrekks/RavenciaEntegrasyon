namespace MarketplaceHub.Application;

/// <summary>
/// The one table of marketplace display names (audit 2026-12-06 COD-009). The code is the stored upper-case platform
/// code; every text that names a marketplace takes it from here, so a new marketplace is added in one place. Callers keep
/// their own fallback for a code that is not listed (some show the code, some a generic word).
/// </summary>
public static class MarketplaceDisplayNames
{
    public const string EFaturamCode = "TRENDYOL_EFATURAM";

    /// <summary>The display name of an exact platform code, or null when the code is not a known marketplace.</summary>
    public static string? Of(string? platformCode) => platformCode switch
    {
        "TRENDYOL" => "Trendyol",
        "HEPSIBURADA" => "Hepsiburada",
        "N11" => "N11",
        "PAZARAMA" => "Pazarama",
        "PTTAVM" => "PttAVM",
        "SHOPIFY" => "Shopify",
        _ => null
    };

    /// <summary>The display name, or <paramref name="fallback"/> when the code is not listed.</summary>
    public static string Of(string? platformCode, string fallback) => Of(platformCode) ?? fallback;
}
