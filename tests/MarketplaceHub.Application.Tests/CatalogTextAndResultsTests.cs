using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The catalog's shared text helpers and failure answers (CatalogText, CatalogResults), called directly: they hold today's
// behaviour, which CatalogService and its partial files rely on.
public sealed class CatalogTextAndResultsTests
{
    [Theory]
    [InlineData("abc_01", "ABC-01")]
    [InlineData(" ABC 01 ", "ABC-01")]
    [InlineData("Gümüş", "GUMUS")]
    [InlineData("--a//b--", "A-B")]
    [InlineData("   ", "")]
    public void Normalize_is_the_shared_catalog_key(string value, string expected) =>
        Assert.Equal(expected, CatalogText.Normalize(value));

    [Fact]
    public void Normalize_stops_at_160_characters_and_NormalizeValue_at_320()
    {
        var value = new string('a', 400);
        Assert.Equal(new string('A', 160), CatalogText.Normalize(value));
        Assert.Equal(new string('A', 320), CatalogText.NormalizeValue(value));
    }

    [Theory]
    [InlineData(" 869-01 ", "869-01")]
    [InlineData("abc_01", "ABC-01")]
    [InlineData("   ", null)]
    [InlineData("--", null)]
    [InlineData(null, null)]
    public void NormalizeBarcode_is_the_key_or_null_when_nothing_is_left(string? value, string? expected) =>
        Assert.Equal(expected, CatalogText.NormalizeBarcode(value));

    [Theory]
    [InlineData("abc_01", new[] { "ABC-01", "ABC_01" })]
    [InlineData("ABC-01", new[] { "ABC-01" })]
    [InlineData("   ", new string[0])]
    [InlineData(null, new string[0])]
    public void LookupKeys_gives_the_shared_key_first_then_the_older_stored_forms(string? value, string[] expected) =>
        Assert.Equal(expected, CatalogText.LookupKeys(value));

    [Fact]
    public void LookupKeys_cuts_the_folded_forms_at_the_maximum_but_not_the_old_panel_form() =>
        Assert.Equal(["ABC", "ABCDEF"], CatalogText.LookupKeys("abcdef", 3));

    [Theory]
    [InlineData(" renk ", "RENK")]
    [InlineData("web_color", "WEB_COLOR")]
    public void NormalizeCode_only_trims_and_upper_cases(string value, string expected) =>
        Assert.Equal(expected, CatalogText.NormalizeCode(value));

    [Theory]
    [InlineData("OPTION", "OPTION")]
    [InlineData(" option ", "OPTION")]
    [InlineData("ATTRIBUTE", "ATTRIBUTE")]
    [InlineData("other", "ATTRIBUTE")]
    [InlineData(null, "ATTRIBUTE")]
    public void NormalizeRequirementRole_is_option_or_attribute(string? value, string expected) =>
        Assert.Equal(expected, CatalogText.NormalizeRequirementRole(value));

    [Fact]
    public void EscapeLike_escapes_the_backslash_first_then_the_wildcards()
    {
        Assert.Equal("50\\%\\_a\\\\b", CatalogText.EscapeLike("50%_a\\b"));
        Assert.Equal("\\", CatalogText.LikeEscape);
    }

    [Theory]
    [InlineData(" x ", "x")]
    [InlineData("   ", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void NullTrim_trims_and_turns_blank_into_null(string? value, string? expected) =>
        Assert.Equal(expected, CatalogText.NullTrim(value));

    [Fact]
    public void Signature_puts_colour_before_size_and_is_a_dash_when_empty()
    {
        Assert.Equal("Renk: Mavi | beden: XL", CatalogText.Signature(new Dictionary<string, string> { ["beden"] = "XL", ["Renk"] = "Mavi" }));
        Assert.Equal("-", CatalogText.Signature(null));
        Assert.Equal("-", CatalogText.Signature(new Dictionary<string, string>()));
        Assert.Equal("-", CatalogText.Signature(new Dictionary<string, string> { ["Renk"] = "  " }));
    }

    [Theory]
    [InlineData("TEXT", AttributeDataType.Text)]
    [InlineData(" number ", AttributeDataType.Number)]
    [InlineData("single_select", AttributeDataType.SingleSelect)]
    [InlineData("MULTI_SELECT", AttributeDataType.MultiSelect)]
    [InlineData("Boolean", AttributeDataType.Boolean)]
    public void TryAttributeType_reads_the_wire_names(string value, AttributeDataType expected)
    {
        Assert.True(CatalogText.TryAttributeType(value, out var result));
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("SingleSelect")]
    [InlineData("DATE")]
    [InlineData("")]
    public void TryAttributeType_refuses_any_other_text(string value) =>
        Assert.False(CatalogText.TryAttributeType(value, out _));

    [Theory]
    [InlineData("Active", ProductStatus.Active)]
    [InlineData("archived", ProductStatus.Archived)]
    [InlineData("DRAFT", ProductStatus.Draft)]
    [InlineData(" Active ", ProductStatus.Active)]
    public void TryProductStatus_reads_a_status_name_in_any_case(string value, ProductStatus expected)
    {
        Assert.True(CatalogText.TryProductStatus(value, out var result));
        Assert.Equal(expected, result);
    }

    // Only a defined name: a number (defined or not) and a comma list (Enum.TryParse's flag syntax) are refused too.
    [Theory]
    [InlineData("PUBLISHED")]
    [InlineData("")]
    [InlineData("1")]
    [InlineData("7")]
    [InlineData("-1")]
    [InlineData("Archived, Active")]
    [InlineData("Active,Active")]
    public void TryProductStatus_refuses_an_unknown_name(string value)
    {
        Assert.False(CatalogText.TryProductStatus(value, out var result));
        Assert.Equal(default, result);
    }

    [Theory]
    [InlineData(null, true, null)]
    [InlineData("ACTIVE", true, ProductStatus.Active)]
    [InlineData(" archived ", true, ProductStatus.Archived)]
    [InlineData("Draft", true, ProductStatus.Draft)]
    [InlineData("PUBLISHED", false, null)]
    [InlineData("", false, null)]
    [InlineData("2", false, null)]
    public void TryParseEditorStatus_keeps_null_and_reads_only_the_three_names(string? value, bool accepted, ProductStatus? expected)
    {
        Assert.Equal(accepted, CatalogText.TryParseEditorStatus(value, out var status));
        Assert.Equal(expected, status);
        Assert.Equal("Durum ACTIVE, ARCHIVED veya DRAFT olmalıdır.", CatalogText.StatusInvalidMessage);
    }

    [Theory]
    [InlineData("abcdef", 3, "abc")]
    [InlineData("abc", 3, "abc")]
    [InlineData("ab", 3, "ab")]
    [InlineData("", 0, "")]
    public void Truncate_keeps_at_most_the_given_length(string value, int length, string expected) =>
        Assert.Equal(expected, CatalogText.Truncate(value, length));

    [Fact]
    public void Invalid_is_a_422_validation_failure_naming_the_field()
    {
        var error = CatalogResults.Invalid<string>("name", "Ad boş olamaz.").Error!;
        Assert.Equal(("VALIDATION_FAILED", "Ad boş olamaz.", 422), (error.Code, error.Message, error.Status));
        Assert.Equal(["Ad boş olamaz."], error.FieldErrors!["name"]);
        Assert.Single(error.FieldErrors);
    }

    [Fact]
    public void NotFound_Conflict_and_Precondition_carry_their_code_and_status()
    {
        var notFound = CatalogResults.NotFound<string>().Error!;
        Assert.Equal(("RESOURCE_NOT_FOUND", "Kayıt bulunamadı.", 404), (notFound.Code, notFound.Message, notFound.Status));
        Assert.Null(notFound.FieldErrors);

        var conflict = CatalogResults.Conflict<string>("BRAND_DUPLICATE", "Bu marka zaten var.").Error!;
        Assert.Equal(("BRAND_DUPLICATE", "Bu marka zaten var.", 409), (conflict.Code, conflict.Message, conflict.Status));
        Assert.Null(conflict.FieldErrors);

        var stale = CatalogResults.Precondition<string>(7).Error!;
        Assert.Equal(("CONCURRENCY_CONFLICT", "Kayıt siz düzenlerken başka bir işlemle güncellendi. Sayfayı yenileyip tekrar deneyin.", 412), (stale.Code, stale.Message, stale.Status));
    }

    [Fact]
    public void CodeConflict_is_a_409_naming_each_code_and_its_card()
    {
        var variantId = Guid.CreateVersion7();
        var productId = Guid.CreateVersion7();
        var taken = new[] { new VariantCodeAvailability.TakenVariantCode("SKU-1", "sku", variantId, productId, "Elbise") };
        var result = CatalogResults.CodeConflict<string>("SKU_CONFLICT_REVIEW_REQUIRED", "Stok kodu başka bir üründe kullanılıyor", taken);
        Assert.Null(result.Value);
        var error = result.Error!;
        Assert.Equal(("SKU_CONFLICT_REVIEW_REQUIRED", 409), (error.Code, error.Status));
        Assert.Equal("Stok kodu başka bir üründe kullanılıyor: SKU-1 ('Elbise' ürününde).", error.Message);
        Assert.Equal(["sku\tSKU-1\tElbise"], error.FieldErrors!["variantCodeConflicts"]);
    }
}
