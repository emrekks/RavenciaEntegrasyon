using Xunit;

namespace MarketplaceHub.Application.Tests;

// Ürün etiketleri: the tag name rule (shown as typed, one key for case, the Turkish İ/ı/I/i, accents and punctuation) and the
// list's tag filter as GET /products reads it.
public sealed class ProductTagPolicyTests
{
    [Theory]
    [InlineData("Penye Bluz", "penye bluz")]
    [InlineData("PENYE BLUZ", "Penye-Bluz")]
    [InlineData("İnce Kumaş", "ince kumas")]
    [InlineData("IŞIK", "ışık")]
    [InlineData("ışık", "isik")]
    [InlineData("İ", "i")]
    [InlineData("I", "ı")]
    [InlineData("  Yazlık   Ürün ", "yazlik urun")]
    public void Names_that_differ_only_in_case_turkish_letters_accents_or_spacing_share_one_key(string left, string right) =>
        Assert.Equal(ProductTagNamePolicy.Key(left), ProductTagNamePolicy.Key(right));

    [Fact]
    public void Different_names_keep_different_keys() =>
        Assert.NotEqual(ProductTagNamePolicy.Key("Gömlek"), ProductTagNamePolicy.Key("Gömlekler"));

    [Fact]
    public void The_name_is_kept_as_typed_trimmed_with_single_spaces() =>
        Assert.Equal("Penye Bluz", ProductTagNamePolicy.Display("  Penye \t  Bluz  "));

    [Theory]
    [InlineData(null, "Etiket adı boş olamaz.")]
    [InlineData("   ", "Etiket adı boş olamaz.")]
    [InlineData("!!! ---", "Etiket adı en az bir harf veya rakam içermeli.")]
    [InlineData("Penye\u0001Bluz", "Etiket adında görünmeyen karakter olamaz.")]
    public void A_name_that_cannot_be_a_tag_says_why(string? name, string problem) =>
        Assert.Equal(problem, ProductTagNamePolicy.Problem(name));

    // A zero-width space, a joiner, a byte order mark or a direction mark (Unicode category Format) cannot be seen, and the
    // key reads it as a separator ("Bl<U+200B>uz" keys BL-UZ, "Bluz" keys BLUZ): a name holding one would be a second tag
    // that looks the same as the first. Trim() leaves them at the ends too.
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
    public void A_plain_turkish_name_is_a_tag(string name)
    {
        Assert.Null(ProductTagNamePolicy.Problem(name));
        Assert.Equal(name, ProductTagNamePolicy.Display(name));
    }

    [Fact]
    public void A_name_may_be_forty_characters_long_and_no_longer()
    {
        Assert.Null(ProductTagNamePolicy.Problem(new string('a', ProductTagNamePolicy.MaxLength)));
        Assert.Equal("Etiket adı en fazla 40 karakter olabilir.", ProductTagNamePolicy.Problem(new string('a', ProductTagNamePolicy.MaxLength + 1)));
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
    public void A_filter_that_is_not_ids_or_asks_too_many_tags_is_refused()
    {
        Assert.Throws<ArgumentException>(() => ProductTagFilter.Parse("penye", null));
        Assert.Throws<ArgumentException>(() => ProductTagFilter.Parse($"{Guid.CreateVersion7()}", "some"));
        Assert.Throws<ArgumentException>(() => ProductTagFilter.Parse(string.Join(',', Enumerable.Range(0, ProductTagNamePolicy.MaxTagsPerFilter + 1).Select(_ => Guid.CreateVersion7())), null));
    }
}
