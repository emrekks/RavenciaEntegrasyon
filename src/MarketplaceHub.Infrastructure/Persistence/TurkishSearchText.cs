using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query.SqlExpressions;

namespace MarketplaceHub.Infrastructure.Persistence;

// The panel's one rule for a text search that ignores case the Turkish way whatever the database locale (O3, 20 Oct 2026;
// every list search, 7 Dec 2026). The live database is en_US: lower('İ') is 'i̇' or 'i' and lower('I') is 'i', never 'ı',
// so ILIKE alone never found "Işıklı" for "ışık" nor "İSTANBUL" for "istanbul"; a C-locale database does not fold "Ş" to
// "ş" either. Both sides are folded the same way before ILIKE: the four i letters (İ I ı i) become "i" and the other
// Turkish capitals (Ş Ğ Ü Ö Ç) their small letter; ILIKE then folds the ASCII letters. In the database:
//   EF.Functions.ILike(TurkishSearchText.Folded(x.Title), TurkishSearchText.LikePattern(term), TurkishSearchText.LikeEscape)
// in memory: TurkishSearchText.Contains(value, term).
internal static class TurkishSearchText
{
    private static readonly (string From, string To)[] Map =
        [
            ("İ", "i"), ("I", "i"), ("ı", "i"), ("Î", "i"), ("î", "i"),
            // An i with a combining dot above (U+0307), as a lower-cased "İ" comes from some systems, is an i.
            ("i\u0307", "i"),
            // The circumflex is optional in Turkish spelling: "kar" finds "kâr", "hala" finds "hâlâ".
            ("Â", "a"), ("â", "a"), ("Û", "u"), ("û", "u"),
            ("Ş", "ş"), ("Ğ", "ğ"), ("Ü", "ü"), ("Ö", "ö"), ("Ç", "ç"),
            // A C-locale database lowers ASCII letters only.
            ("É", "é")
        ];

    private static readonly CultureInfo Turkish = CultureInfo.GetCultureInfo("tr-TR");

    internal const string LikeEscape = "\\";

    // The longest term a list search reads (the commission tariff's 120): a longer one is searched by its first 120
    // characters. Every pattern is built from the bounded term, so a list, its counters and its summary read the same term,
    // and a pasted page of text can no longer make PostgreSQL refuse the expression ("regular expression is too complex")
    // or run it for seconds.
    internal const int MaximumTermLength = 120;

    // The term trimmed and cut to MaximumTermLength, never through a surrogate pair; null stays null.
    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(term))]
    public static string? Bounded(string? term)
    {
        if (term is null) return null;
        term = term.Trim();
        if (term.Length <= MaximumTermLength) return term;
        var length = char.IsHighSurrogate(term[MaximumTermLength - 1]) ? MaximumTermLength - 1 : MaximumTermLength;
        return term[..length].TrimEnd();
    }

    // The term folded like the column (Folded in SQL).
    public static string Fold(string value)
    {
        foreach (var (from, to) in Map) value = value.Replace(from, to, StringComparison.Ordinal);
        return value;
    }

    // "%term%" for ILIKE against a Folded column: the term folded, its LIKE wildcards escaped (a "%" typed is a percent sign).
    public static string LikePattern(string term) => "%" + EscapeLike(Fold(Bounded(term))) + "%";

    internal static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);

    // The in-memory form of the rule: Turkish lower case with the four i letters folded.
    public static string Key(string value) => Fold(value.ToLower(Turkish));

    // Whether the value holds the term under the rule (the term as given: callers trim it).
    public static bool Contains(string? value, string term) => value is not null && Key(value).Contains(Key(Bounded(term)), StringComparison.Ordinal);

    // The column folded like Fold. In a query it is SQL (MapFolded: nested replace() calls); outside one it folds in memory.
    public static string? Folded(string? value) => value is null ? null : Fold(value);

    // A SQL expression folded like Fold, for hand-written statements (ProductActivityService).
    public static string FoldedSql(string column)
    {
        foreach (var (from, to) in Map) column = $"replace({column}, '{from}', '{to}')";
        return column;
    }

    // Registers Folded with the model (AppDbContext.OnModelCreating). A function mapping only: no table, no migration.
    internal static void MapFolded(ModelBuilder builder) =>
        builder.HasDbFunction(typeof(TurkishSearchText).GetMethod(nameof(Folded))!)
            .HasTranslation(arguments =>
            {
                var value = arguments[0];
                foreach (var (from, to) in Map)
                    value = new SqlFunctionExpression("replace",
                        [value, new SqlConstantExpression(from, value.TypeMapping), new SqlConstantExpression(to, value.TypeMapping)],
                        nullable: true, argumentsPropagateNullability: [true, false, false], typeof(string), value.TypeMapping);
                return value;
            });
}
