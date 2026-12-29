using System.Globalization;
using System.Text;

namespace MarketplaceHub.Application;

/// <summary>
/// The name of a firm or a person as it was typed, without what nobody sees: control characters and line separators (a space takes their
/// place) and Unicode's Format category (direction marks, zero-width characters, tags). A right-to-left mark in a firm's name turned the
/// rest of the top bar around.
/// </summary>
public static class TypedName
{
    public static string Clean(string? value)
    {
        var kept = new StringBuilder();
        foreach (var character in (value ?? string.Empty).EnumerateRunes())
            switch (Rune.GetUnicodeCategory(character))
            {
                case UnicodeCategory.Format: break;
                case UnicodeCategory.Control or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator: kept.Append(' '); break;
                default: kept.Append(character); break;
            }
        return kept.ToString().Trim();
    }
}
