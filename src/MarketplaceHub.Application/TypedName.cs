using System.Globalization;

namespace MarketplaceHub.Application;

/// <summary>
/// The name of a firm or a person as it was typed, without what nobody sees: control characters (a space takes their place) and Unicode's Format category
/// (direction marks, zero-width characters). A right-to-left mark in a firm's name turned the rest of the top bar around.
/// </summary>
public static class TypedName
{
    public static string Clean(string? value) => new string((value ?? string.Empty)
        .Select(character => char.IsControl(character) ? ' ' : character)
        .Where(character => char.GetUnicodeCategory(character) != UnicodeCategory.Format).ToArray()).Trim();
}
