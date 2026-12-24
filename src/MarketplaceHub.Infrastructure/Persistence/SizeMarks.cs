using System.Text;
using MarketplaceHub.Application;

namespace MarketplaceHub.Infrastructure.Persistence;

// The marks that tell two sizes apart and that the shared key drops (CatalogKeyNormalizer): 36" (inch) is not 36, 90+ is not 90,
// 36½ is not 36. Only these; a space, a dash or an accent never makes another value, and a mark elsewhere ("Pamuk + Keten",
// "%100 Pamuk") says nothing.
internal static class SizeMarks
{
    // The marks of a name, in order; empty for a name without any.
    public static string Of(string? name)
    {
        if (string.IsNullOrEmpty(name)) return "";
        var marks = new StringBuilder();
        for (var index = 0; index < name.Length; index++)
        {
            var previous = index > 0 ? name[index - 1] : ' ';
            var mark = name[index] switch
            {
                '"' or '″' or '”' or '“' when char.IsDigit(previous) => '"',
                '\'' when char.IsDigit(previous) && index + 1 < name.Length && name[index + 1] == '\'' => '"',
                '+' when char.IsLetterOrDigit(previous) && (index + 1 == name.Length || !char.IsLetterOrDigit(name[index + 1])) => '+',
                '½' or '¼' or '¾' or '<' or '>' => name[index],
                _ => '\0'
            };
            if (mark != '\0') marks.Append(mark);
        }
        return marks.ToString();
    }

    public static bool Same(string? left, string? right) => string.Equals(Of(left), Of(right), StringComparison.Ordinal);

    // The shared key and the marks: one string for the names that are one value.
    public static string ValueKey(string name) => $"{CatalogKeyNormalizer.Key(name, 320)}\n{Of(name)}";
}
