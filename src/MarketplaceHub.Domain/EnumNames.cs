namespace MarketplaceHub.Domain;

// Reads an enum from outside text (an API command or query value, an import cell): a defined NAME in any case, surrounding
// blanks allowed. Enum.TryParse alone would also take a number ("7", "-1") or a comma list ("Csv, Xlsx"), and an undefined
// value could be written or a filter other than the one named applied. Columns this panel writes itself are not read here.
public static class EnumNames
{
    public static bool TryParse<TEnum>(string? value, out TEnum result) where TEnum : struct, Enum
    {
        var name = value?.Trim();
        if (name is { Length: > 0 } && Enum.GetNames<TEnum>().Contains(name, StringComparer.OrdinalIgnoreCase))
            return Enum.TryParse(name, true, out result);
        result = default;
        return false;
    }
}
