using System.Globalization;

namespace MarketplaceHub.Application;

// The Turkish case suffixes the server's notification texts put after a marketplace name ("Trendyol'dan 3 yeni sipariş
// geldi.", "ilanı N11'de bulunamıyor"), so a sentence names the marketplace inside it instead of in a "Trendyol: " prefix.
// The same rules as the web's dative/locative (src/MarketplaceHub.Web/src/shared/job-outcome.ts): the suffix follows the
// name's last vowel as the name is read aloud ("11" is "on bir", "AVM" is "aveme", "-ify" is "-ifay"), "y" joins a dative
// to a final vowel, a hard final consonant turns "d" into "t". A name without a vowel falls back to "… Platformu".
// The server's texts use the straight apostrophe.
public static class NoticeTurkish
{
    private static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");
    private const string Vowels = "aeıioöuü";
    private const string BackVowels = "aıou";
    private const string HardConsonants = "pçtkfhsş";

    // "Trendyol'a", "Hepsiburada'ya", "N11'e", "PttAVM'ye", "Pazarama'ya", "Shopify'a".
    public static string Dative(string name)
    {
        var spoken = Spoken(name);
        if (LastVowel(spoken) is not { } vowel) return $"{name} Platformuna";
        var buffer = Vowels.Contains(spoken[^1]) ? "y" : "";
        return $"{name}'{buffer}{(BackVowels.Contains(vowel) ? 'a' : 'e')}";
    }

    // "Trendyol'da", "Hepsiburada'da", "N11'de", "PttAVM'de", "Pazarama'da", "Shopify'da".
    public static string Locative(string name)
    {
        var spoken = Spoken(name);
        if (LastVowel(spoken) is not { } vowel) return $"{name} Platformunda";
        return $"{name}'{LocativeSuffix(spoken, vowel)}";
    }

    // "Trendyol'dan", "Hepsiburada'dan", "N11'den", "PttAVM'den", "Pazarama'dan", "Shopify'dan".
    public static string Ablative(string name)
    {
        var spoken = Spoken(name);
        if (LastVowel(spoken) is not { } vowel) return $"{name} Platformundan";
        return $"{name}'{LocativeSuffix(spoken, vowel)}n";
    }

    // A sentence starts with a capital (Turkish casing: "i" becomes "İ").
    public static string Capitalize(string text)
    {
        var trimmed = text.TrimStart();
        return trimmed.Length == 0 ? trimmed : trimmed[..1].ToUpper(Turkish) + trimmed[1..];
    }

    // A quantity as Turkish writes it, without trailing zeros: 2, 1,5.
    public static string Quantity(decimal value) => value.ToString("0.####", Turkish);

    private static string LocativeSuffix(string spoken, char vowel) =>
        $"{(HardConsonants.Contains(spoken[^1]) ? 't' : 'd')}{(BackVowels.Contains(vowel) ? 'a' : 'e')}";

    private static string Spoken(string name)
    {
        var spoken = name.Trim();
        if (spoken.EndsWith("11", StringComparison.Ordinal)) spoken = spoken[..^2] + "onbir";
        else if (spoken.EndsWith("AVM", StringComparison.Ordinal)) spoken = spoken[..^3] + "aveme";
        else if (spoken.EndsWith("ify", StringComparison.OrdinalIgnoreCase)) spoken = spoken[..^3] + "ifay";
        return spoken.ToLower(Turkish);
    }

    private static char? LastVowel(string spoken)
    {
        for (var index = spoken.Length - 1; index >= 0; index--)
            if (Vowels.Contains(spoken[index])) return spoken[index];
        return null;
    }
}
