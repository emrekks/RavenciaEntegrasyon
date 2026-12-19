using System.Globalization;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// Ürün etiketleri: the tag name rule (owner, 16 Dec 2026: "Şal" and "Sal" are separate tags). Two names are one tag only when
// they differ by letter case (the Turkish pairs İ/i and I/ı), by white space at the ends or repeated inside, or by Unicode
// normalisation form; every other difference (an accent, a punctuation mark, a symbol) makes another tag. And the list's tag
// filter as GET /products reads it. The key tests run under tr-TR, the invariant culture and en-US: the key never reads the culture.
public sealed class ProductTagPolicyTests
{
    private static readonly string[] Cultures = ["tr-TR", "", "en-US"];

    private static void UnderEveryCulture(Action assert)
    {
        var (culture, ui) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
        try
        {
            foreach (var name in Cultures)
            {
                CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(name);
                assert();
            }
        }
        finally
        {
            (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (culture, ui);
        }
    }

    [Theory]
    [InlineData("Penye Bluz", "penye bluz")]
    [InlineData("PENYE BLUZ", "Penye Bluz")]
    [InlineData("Şal", "ŞAL")]
    [InlineData("şal", "ŞAL")]
    [InlineData("Kış", "KIŞ")]
    [InlineData("IŞIK", "ışık")]
    [InlineData("İnce Kumaş", "ince kumaş")]
    [InlineData("İNCE KUMAŞ", "ince kumaş")]
    [InlineData("İ", "i")]
    [InlineData("I", "ı")]
    [InlineData("ÇĞÖÜ", "çğöü")]
    [InlineData("Café", "CAFÉ")]
    [InlineData("  Yazlık   Ürün ", "Yazlık Ürün")]
    [InlineData("Yazlık\t  Ürün", "yazlık ürün")]
    // Unicode normalisation form: "Ş" as one character and as "S" + a combining cedilla, "İ" as "I" + a combining dot above.
    [InlineData("Şal", "Şal")]
    [InlineData("şal", "ŞAL")]
    [InlineData("İnce", "İnce")]
    // What a lower-casing outside Turkish makes of "İ": "i" + a combining dot above, which looks like "i".
    [InlineData("İnce", "i̇nce")]
    public void Names_that_differ_only_in_case_spacing_or_normalisation_form_share_one_key(string left, string right) =>
        UnderEveryCulture(() => Assert.Equal(ProductTagNamePolicy.Key(left), ProductTagNamePolicy.Key(right)));

    [Theory]
    [InlineData("Şal", "Sal")]
    [InlineData("Kış", "Kis")]
    [InlineData("Kış", "Kiş")]
    [InlineData("Kış", "Kıs")]
    [InlineData("Gömlek", "Gomlek")]
    [InlineData("Gömlek", "Gömlekler")]
    [InlineData("Çanta", "Canta")]
    [InlineData("Ürün", "Urun")]
    [InlineData("Yağmurluk", "Yagmurluk")]
    [InlineData("Café", "Cafe")]
    // The Turkish pairs are İ/i and I/ı: "I" is not "i" and "İ" is not "ı", in either case.
    [InlineData("I", "i")]
    [InlineData("I", "İ")]
    [InlineData("ı", "i")]
    [InlineData("ı", "İ")]
    [InlineData("ISLAK", "islak")]
    [InlineData("MINI", "mini")]
    // Punctuation and symbols count.
    [InlineData("40+", "40")]
    [InlineData("40+", "40-")]
    [InlineData("Penye-Bluz", "Penye Bluz")]
    [InlineData("Penye Bluz", "PenyeBluz")]
    [InlineData("İndirim %20", "İndirim 20")]
    [InlineData("Yaz/Kış", "Yaz Kış")]
    [InlineData("A.B", "AB")]
    [InlineData("Bluz!", "Bluz")]
    public void Names_that_differ_in_a_letter_an_accent_or_a_punctuation_mark_keep_different_keys(string left, string right) =>
        UnderEveryCulture(() => Assert.NotEqual(ProductTagNamePolicy.Key(left), ProductTagNamePolicy.Key(right)));

    [Fact]
    public void The_key_is_the_same_text_under_every_culture()
    {
        var keys = new List<string>();
        UnderEveryCulture(() => keys.Add(string.Join('|', new[] { "Iğdır ilçesi", "İNCE ışık", "Şal 40+", "Café" }.Select(ProductTagNamePolicy.Key))));
        Assert.Equal("IĞDIR İLÇESİ|İNCE IŞIK|ŞAL 40+|CAFÉ", keys[0]);
        Assert.All(keys, key => Assert.Equal(keys[0], key));
    }

    // What the migration ProductTagNameKeyExact rests on: the new key is finer than the key the tags were stored with
    // (CatalogKeyNormalizer.Key). Two names the new key reads as one were one under the old key too, so tags that were
    // unique by the old key stay unique by the new one; and a new key, read as a name, has the old key of the name it came
    // from, so it never lands on the old key another tag still holds.
    [Fact]
    public void The_key_is_finer_than_the_catalogue_key_the_tags_were_stored_with()
    {
        string[] names =
        [
            "Şal", "ŞAL", "şal", "Sal", "SAL", "Şal", "Kış", "KIŞ", "kış", "Kis", "KİS", "kis", "Kiş", "Kıs", "I", "ı", "İ", "i", "i̇", "İ",
            "40+", "40", "40-", "4 0", "Penye Bluz", "PENYE-BLUZ", "penye  bluz", "Penye_Bluz", "PenyeBluz", "Café", "CAFE", "café", "CAFÉ",
            "Straße", "STRASSE", "ΟΔΟΣ", "οδος", "οδοσ", "Ёлка", "ЁЛКА", "елка", "İndirim %20", "indirim 20", "INDIRIM-20", "A.B", "AB", "a b", "A-B", "a_b"
        ];
        static string Old(string name) => CatalogKeyNormalizer.Key(ProductTagNamePolicy.Display(name));
        foreach (var left in names)
        {
            Assert.Equal(Old(left), CatalogKeyNormalizer.Key(ProductTagNamePolicy.Key(left)));
            foreach (var right in names)
                if (ProductTagNamePolicy.Key(left) == ProductTagNamePolicy.Key(right)) Assert.True(Old(left) == Old(right), $"{left} / {right}");
        }
    }

    [Fact]
    public void The_key_of_a_longest_name_fits_its_column()
    {
        // One UTF-16 unit in, at most one out: the key is never longer than the stored name (60; the column holds 80); the key's holds 160.
        foreach (var name in new[] { new string('ş', ProductTagNamePolicy.MaxLength), new string('i', ProductTagNamePolicy.MaxLength), string.Concat(Enumerable.Repeat("ß+", ProductTagNamePolicy.MaxLength / 2)) })
            Assert.Equal(ProductTagNamePolicy.MaxLength, ProductTagNamePolicy.Key(name).Length);
    }

    [Fact]
    public void The_name_is_kept_as_typed_trimmed_with_single_spaces() =>
        Assert.Equal("Penye Bluz", ProductTagNamePolicy.Display("  Penye \t  Bluz  "));

    [Theory]
    [InlineData(null, "Etiket adı boş olamaz.")]
    [InlineData("   ", "Etiket adı boş olamaz.")]
    [InlineData("Penye\u0001Bluz", "Etiket adında görünmeyen karakter olamaz.")]
    public void A_name_that_cannot_be_a_tag_says_why(string? name, string problem) =>
        Assert.Equal(problem, ProductTagNamePolicy.Problem(name));

    // Kept after 16 Dec 2026: punctuation counts for the key, but a name of punctuation or symbols alone is still no tag.
    [Theory]
    [InlineData("+")]
    [InlineData("!!! ---")]
    [InlineData("% & /")]
    [InlineData("★★★")]
    public void A_name_without_a_letter_or_a_digit_is_refused(string name) =>
        Assert.Equal("Etiket adı en az bir harf veya rakam içermeli.", ProductTagNamePolicy.Problem(name));

    // A zero-width space, a joiner, a byte order mark or a direction mark (Unicode category Format) cannot be seen, and it
    // counts for the key as every character does: a name holding one would be a second tag that looks the same as the first.
    // Trim() leaves them at the ends too.
    [Fact]
    public void An_invisible_character_inside_a_word_cannot_make_a_second_tag_of_the_same_look()
    {
        Assert.NotEqual(ProductTagNamePolicy.Key("Bluz"), ProductTagNamePolicy.Key("Bl​uz"));
        Assert.Equal("Etiket adında görünmeyen karakter olamaz.", ProductTagNamePolicy.Problem("Bl​uz"));
        Assert.Null(ProductTagNamePolicy.Problem("Bluz"));
    }

    [Theory]
    [InlineData("Penye​Bluz")]
    [InlineData("​Penye Bluz")]
    [InlineData("Penye Bluz​")]
    [InlineData("Penye‍Bluz")]
    [InlineData("﻿Penye Bluz")]
    [InlineData("Penye Bluz﻿")]
    [InlineData("Penye‮Bluz")]
    [InlineData("Penye‎Bluz")]
    [InlineData("Penye­Bluz")]
    [InlineData("Penye⁠Bluz")]
    public void A_name_with_an_invisible_format_character_is_refused(string name) =>
        Assert.Equal("Etiket adında görünmeyen karakter olamaz.", ProductTagNamePolicy.Problem(name));

    [Theory]
    [InlineData("Kış Sezonu")]
    [InlineData("İndirim %20")]
    [InlineData("Çağla Yeşili & Şık")]
    [InlineData("Penye Bluz")]
    [InlineData("40+")]
    [InlineData("Yaz/Kış (2026)")]
    public void A_plain_turkish_name_is_a_tag(string name)
    {
        Assert.Null(ProductTagNamePolicy.Problem(name));
        Assert.Equal(name, ProductTagNamePolicy.Display(name));
    }

    [Fact]
    public void The_stored_name_is_in_composed_form_so_its_length_is_what_is_seen()
    {
        Assert.Equal("Şal", ProductTagNamePolicy.Display("Şal"));
        Assert.Null(ProductTagNamePolicy.Problem(string.Concat(Enumerable.Repeat("ş", ProductTagNamePolicy.MaxLength))));
        // Half a surrogate pair is no text: refused, never an exception. A whole pair (an emoji) is kept as it is.
        Assert.Equal("Etiket adında görünmeyen karakter olamaz.", ProductTagNamePolicy.Problem("Bluz\uD83D"));
        Assert.Equal(ProductTagNamePolicy.Key("Bluz 🔥"), ProductTagNamePolicy.Key("BLUZ 🔥"));
        Assert.Null(ProductTagNamePolicy.Problem("Bluz 🔥"));
    }

    [Fact]
    public void A_name_may_be_sixty_characters_long_and_no_longer()
    {
        Assert.Equal(60, ProductTagNamePolicy.MaxLength);
        Assert.Null(ProductTagNamePolicy.Problem(new string('a', ProductTagNamePolicy.MaxLength)));
        Assert.Equal("Etiket adı en fazla 60 karakter olabilir.", ProductTagNamePolicy.Problem(new string('a', ProductTagNamePolicy.MaxLength + 1)));
        // The length is the stored name's: spaces folded away do not count.
        Assert.Null(ProductTagNamePolicy.Problem("  " + new string('a', ProductTagNamePolicy.MaxLength) + "   "));
    }

    [Fact]
    public void The_list_filter_reads_ids_and_any_or_all()
    {
        var first = Guid.CreateVersion7();
        var second = Guid.CreateVersion7();
        Assert.Null(ProductTagFilter.Parse(null, "all"));
        Assert.Null(ProductTagFilter.Parse(" , ", null));
        var any = ProductTagFilter.Parse($"{first}, {second},{first}", null)!;
        Assert.Equal([first, second], any.TagIds);
        Assert.False(any.MatchAll);
        Assert.True(ProductTagFilter.Parse($"{first},{second}", "ALL")!.MatchAll);
        Assert.False(ProductTagFilter.Parse($"{first}", "any")!.MatchAll);
        // The count cache keys any and all apart and does not depend on the order the ids were sent in.
        Assert.Equal(ProductTagFilter.Parse($"{first},{second}", null)!.CacheKey, ProductTagFilter.Parse($"{second},{first}", null)!.CacheKey);
        Assert.NotEqual(ProductTagFilter.Parse($"{first},{second}", "all")!.CacheKey, ProductTagFilter.Parse($"{first},{second}", null)!.CacheKey);
    }

    [Fact]
    public void Etiketsiz_is_the_none_token_alone_or_beside_tags_and_keys_its_own_count()
    {
        var first = Guid.CreateVersion7();
        var alone = ProductTagFilter.Parse(" NONE ", null)!;
        Assert.True(alone.Untagged);
        Assert.Empty(alone.TagIds);
        var beside = ProductTagFilter.Parse($"{first},none,none", "all")!;
        Assert.True(beside.Untagged);
        Assert.True(beside.MatchAll);
        Assert.Equal([first], beside.TagIds);
        Assert.False(ProductTagFilter.Parse($"{first}", null)!.Untagged);
        Assert.NotEqual(ProductTagFilter.Parse($"{first},none", null)!.CacheKey, ProductTagFilter.Parse($"{first}", null)!.CacheKey);
        Assert.Equal(ProductTagFilter.Parse($"none,{first}", null)!.CacheKey, ProductTagFilter.Parse($"{first},none", null)!.CacheKey);
    }

    [Fact]
    public void A_filter_that_is_not_ids_or_asks_too_many_tags_is_refused()
    {
        Assert.Throws<ArgumentException>(() => ProductTagFilter.Parse("penye", null));
        Assert.Throws<ArgumentException>(() => ProductTagFilter.Parse($"{Guid.CreateVersion7()}", "some"));
        Assert.Throws<ArgumentException>(() => ProductTagFilter.Parse(string.Join(',', Enumerable.Repeat(0, ProductTagNamePolicy.MaxTagsPerFilter + 1).Select(_ => Guid.CreateVersion7())), null));
    }
}
