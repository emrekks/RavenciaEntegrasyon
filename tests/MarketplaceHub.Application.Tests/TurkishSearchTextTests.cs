using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The panel's one search rule (TurkishSearchText, 7 Dec 2026): case is ignored the Turkish way and the four i letters are
// one letter, in memory and in the database alike; the customer snapshot search also reads the JSON escapes every stored
// snapshot uses for non-ASCII letters ("ÇAĞLAYAN" is stored as "\u00C7A\u011ELAYAN").
public sealed class TurkishSearchTextTests
{
    // Every Turkish capital with its small letter, and the cross pairs of the dotted and dotless i.
    public static TheoryData<string, string> TurkishPairs => new()
    {
        { "İ", "i" }, { "I", "ı" }, { "I", "i" }, { "İ", "ı" }, { "Ş", "ş" }, { "Ğ", "ğ" }, { "Ü", "ü" }, { "Ö", "ö" }, { "Ç", "ç" }
    };

    [Theory]
    [MemberData(nameof(TurkishPairs))]
    public void Each_pair_has_one_key_both_ways(string upper, string lower)
    {
        Assert.Equal(TurkishSearchText.Key(lower), TurkishSearchText.Key(upper));
        Assert.True(TurkishSearchText.Contains(upper, lower));
        Assert.True(TurkishSearchText.Contains(lower, upper));
        // Mixed with ASCII on both sides.
        Assert.True(TurkishSearchText.Contains($"AB{upper}CD 12", $"b{lower}c"));
        Assert.True(TurkishSearchText.Contains($"ab{lower}cd 12", $"B{upper}C"));
        // The folded LIKE pattern and the database fold of a value meet the same way.
        Assert.Equal(TurkishSearchText.Fold(upper).ToLowerInvariant(), TurkishSearchText.Fold(lower).ToLowerInvariant());
    }

    [Theory]
    [InlineData("ÇAĞLAYAN", "çağlayan")]
    [InlineData("çağlayan", "ÇAĞLAYAN")]
    [InlineData("Şükrü Çağlayan", "ŞÜKRÜ ÇAĞ")]
    [InlineData("İSTANBUL", "istanbul")]
    [InlineData("istanbul", "İSTANBUL")]
    [InlineData("IŞIKLI LAMBA", "ışıklı")]
    [InlineData("Işıklı Lamba", "IŞIK")]
    [InlineData("KIRMIZI Kazak 2XL", "kirmizi kazak 2xl")]
    [InlineData("Gülşen ÖZTÜRK", "öztürk")]
    [InlineData("ĞÜŞİÖÇ ğüşıöç", "ğüşiöç ĞÜŞIÖÇ")]
    public void Names_in_any_case_are_found(string value, string term) => Assert.True(TurkishSearchText.Contains(value, term));

    // The circumflex is optional ("kar" finds "kâr"), É is é on a C-locale database too, and an i written with a combining
    // dot above (as some systems lower-case "İ") is an i.
    [Theory]
    [InlineData("KÂR", "kar")]
    [InlineData("hâlâ", "HALA")]
    [InlineData("İKTİSADÎ", "iktisadi")]
    [InlineData("Û", "u")]
    [InlineData("CAFÉ", "café")]
    [InlineData("COMBINING_DOT_ISTANBUL", "istanbul")]
    [InlineData("istanbul", "COMBINING_DOT_ISTANBUL")]
    public void Circumflex_e_acute_and_the_combining_dot(string value, string term)
    {
        static string Dotted(string text) => text.Replace("COMBINING_DOT_ISTANBUL", "i" + (char)0x307 + "stanbul", StringComparison.Ordinal);
        Assert.True(TurkishSearchText.Contains(Dotted(value), Dotted(term)));
    }

    // A pasted page is read by its first MaximumTermLength characters, never cut through a surrogate pair.
    [Fact]
    public void A_term_is_bounded()
    {
        Assert.Null(TurkishSearchText.Bounded(null));
        Assert.Equal("ışık", TurkishSearchText.Bounded("  ışık  "));
        Assert.Equal(new string('i', TurkishSearchText.MaximumTermLength), TurkishSearchText.Bounded(new string('i', 5000)));
        var pair = new string('a', TurkishSearchText.MaximumTermLength - 1) + "😀";
        Assert.Equal(new string('a', TurkishSearchText.MaximumTermLength - 1), TurkishSearchText.Bounded(pair + "tail"));
        Assert.Equal("ab", TurkishSearchText.Bounded("ab" + new string(' ', 200) + "x"));
        // Every pattern reads the bounded term: a 5 000-letter term makes a pattern of the bounded one.
        Assert.Equal(MarketplaceSalesService.CustomerSnapshotSearchPattern(new string('i', TurkishSearchText.MaximumTermLength)), MarketplaceSalesService.CustomerSnapshotSearchPattern(new string('i', 5000)));
        Assert.Equal(TurkishSearchText.LikePattern(new string('ç', TurkishSearchText.MaximumTermLength)), TurkishSearchText.LikePattern(new string('Ç', 5000)));
        Assert.True(TurkishSearchText.Contains("x" + new string('i', 200), new string('İ', 5000)));
    }

    [Theory]
    [InlineData("CAGLAYAN", "çağlayan")]
    [InlineData("Sukru", "şükrü")]
    [InlineData("ÇAĞLAYAN", "caglayan")]
    [InlineData(null, "a")]
    public void Different_letters_stay_different(string? value, string term) => Assert.False(TurkishSearchText.Contains(value, term));

    [Fact]
    public void The_like_pattern_folds_the_term_and_escapes_its_wildcards()
    {
        Assert.Equal("%i\\%ş\\_\\\\ç%", TurkishSearchText.LikePattern("İ%Ş_\\Ç"));
        // The ASCII letters are left to ILIKE.
        Assert.Equal("%çAğLAYAN%", TurkishSearchText.LikePattern("ÇAĞLAYAN"));
        var sql = TurkishSearchText.FoldedSql("x");
        Assert.StartsWith(string.Concat(Enumerable.Repeat("replace(", 16)) + "x, 'İ', 'i')", sql, StringComparison.Ordinal);
        Assert.EndsWith(", 'Ç', 'ç'), 'É', 'é')", sql, StringComparison.Ordinal);
    }

    private static readonly string[] StoredNames = ["ŞÜKRÜ ÇAĞLAYAN", "Şükrü Çağlayan", "şükrü çağlayan", "İSTANBUL", "IŞIK", "Işıklı", "ĞÖÜ Öztürk", "Kelvin K"];

    private static readonly string[] Terms =
        ["çağlayan", "Çağlayan", "ÇAĞLAYAN", "çAğLaYaN", "şükrü", "ŞÜKRÜ", "istanbul", "İstanbul", "ISTANBUL", "ıstanbul", "ışık", "işik", "IŞIK", "ışıklı", "ğöü", "ĞÖÜ ÖZ", "öztürk", "caglayan", "sukru", "kelvin k"];

    // The reported defect: the stored snapshot is System.Text.Json's default output, which escapes every non-ASCII letter,
    // and a search for "çağlayan" never found "ÇAĞLAYAN" there. Each stored name in each spelling (escaped as stored,
    // and unescaped) is found exactly when the in-memory rule finds it.
    [Fact]
    public void The_customer_snapshot_search_reads_escaped_and_plain_snapshots_like_the_in_memory_rule()
    {
        var relaxed = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        var compared = 0;
        foreach (var name in StoredNames)
        {
            var escaped = JsonSerializer.Serialize(new { customerFirstName = name, city = "Kadıköy" });
            var plain = JsonSerializer.Serialize(new { customerFirstName = name, city = "Kadıköy" }, relaxed);
            if (name.Any(letter => letter > 127)) Assert.Contains("\\u", escaped, StringComparison.Ordinal);
            foreach (var term in Terms)
            {
                var pattern = MarketplaceSalesService.CustomerSnapshotSearchPattern(term)!;
                var expected = TurkishSearchText.Contains(name, term) || TurkishSearchText.Contains("Kadıköy", term);
                // Matched case-sensitively, as the provider sends Regex.IsMatch without options (~).
                Assert.True(expected == Regex.IsMatch(escaped, pattern), $"'{term}' in {escaped}: {expected} expected");
                Assert.True(expected == Regex.IsMatch(plain, pattern), $"'{term}' in {plain}: {expected} expected");
                // The looser needle the database checks first never drops a snapshot the keyed pattern matches.
                var needle = MarketplaceSalesService.CustomerSnapshotSearchNeedle(term)!;
                Assert.True(!expected || Regex.IsMatch(escaped, needle) && Regex.IsMatch(plain, needle), $"needle '{term}'");
                compared++;
            }
        }
        Assert.Equal(StoredNames.Length * Terms.Length, compared);
    }

    [Fact]
    public void The_customer_snapshot_search_still_skips_escaped_email_fields_and_reads_json_short_escapes()
    {
        var snapshot = JsonSerializer.Serialize(new { customerEmail = "çağlayan@example.com", buyerMail = "ŞÜKRÜ@example.com", note = "a\"b\\c/d" });
        Assert.DoesNotMatch(MarketplaceSalesService.CustomerSnapshotSearchPattern("çağlayan")!, snapshot);
        Assert.DoesNotMatch(MarketplaceSalesService.CustomerSnapshotSearchPattern("şükrü")!, snapshot);
        Assert.Matches(MarketplaceSalesService.CustomerSnapshotSearchPattern("a\"b\\c/d")!, snapshot);
        // A term never matches inside an escape: "e" or "c7" are not in "ç" written escaped.
        var escapedC = JsonSerializer.Serialize(new { customerFirstName = "ç" });
        Assert.DoesNotMatch(MarketplaceSalesService.CustomerSnapshotSearchPattern("e")!, escapedC);
        Assert.DoesNotMatch(MarketplaceSalesService.CustomerSnapshotSearchPattern("c7")!, escapedC);
        Assert.Matches(MarketplaceSalesService.CustomerSnapshotSearchPattern("Ç")!, escapedC);
        // A term that cannot be sent (a NUL, a lone surrogate) has no pattern: the snapshot is not searched.
        Assert.Null(MarketplaceSalesService.CustomerSnapshotSearchPattern("a\0b"));
        Assert.Null(MarketplaceSalesService.CustomerSnapshotSearchPattern("a\ud800"));
        Assert.Null(MarketplaceSalesService.CustomerSnapshotSearchPattern("   "));
    }
}
