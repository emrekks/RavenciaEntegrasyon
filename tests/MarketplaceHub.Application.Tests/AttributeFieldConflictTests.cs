using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// The messages of a panel attribute on several marketplace fields (owner, 17 Dec 2026).
public sealed class AttributeFieldConflictTests
{
    private static ServiceResult<string> Refused(string message) => ServiceResult<string>.Fail("ATTRIBUTE_VALUE_MAPPING_REQUIRED", message, 422);

    [Fact]
    public void A_field_refusal_names_the_field_only_when_the_attribute_feeds_several_and_the_message_does_not_name_it()
    {
        Assert.Equal("'Kesim Kalıbı' alanı: 'Relaxed' değeri eşlenmemiş.", AttributeFieldConflict.ForField<string, int>(Refused("'Relaxed' değeri eşlenmemiş."), "Kesim Kalıbı", severalFields: true).Error!.Message);
        Assert.Equal("'Kalıp' serbest değer kabul etmiyor.", AttributeFieldConflict.ForField<string, int>(Refused("'Kalıp' serbest değer kabul etmiyor."), "Kalıp", severalFields: true).Error!.Message);
        Assert.Equal("'Relaxed' değeri eşlenmemiş.", AttributeFieldConflict.ForField<string, int>(Refused("'Relaxed' değeri eşlenmemiş."), "Kalıp", severalFields: false).Error!.Message);
        // PublicationValueRefusal names the field with its value.
        var named = PublicationValueRefusal.Unmapped("Hepsiburada", "Kesim Kalıbı", "Relaxed");
        Assert.Equal(named, AttributeFieldConflict.ForField<string, int>(Refused(named), "Kesim Kalıbı", severalFields: true).Error!.Message);
    }

    [Fact]
    public void The_conflict_message_reads_as_sentences()
    {
        Assert.Equal("Hepsiburada, Tunik kategorisi: 'Kalıp' alanına iki panel özelliği eşli (Kalıp, Kesim). Birini kaldırın.",
            AttributeFieldConflict.Message("Hepsiburada", "Tunik", "Kalıp", ["Kalıp", "Kesim"]));
        Assert.Equal("Hepsiburada, Tunik kategorisi: 'Kalıp' alanı zaten 'Kesim' panel özelliğine eşli. Önce o eşlemeyi kaldırın.",
            AttributeFieldConflict.TakenMessage("Hepsiburada", "Tunik", "Kalıp", "Kesim"));
    }

    // The composers' defensive check (the database already keeps one attribute per field): field ids compared exactly, as the
    // index compares them, and the attributes listed by name, then id, whatever order the mappings came in.
    [Fact]
    public void Find_compares_field_ids_exactly_and_the_refusal_lists_attributes_by_name_then_id()
    {
        var (fit, cut, other) = (Guid.Parse("00000000-0000-0000-0000-000000000002"), Guid.Parse("00000000-0000-0000-0000-000000000001"), Guid.Parse("00000000-0000-0000-0000-000000000003"));
        AttributeMapping Mapping(Guid localId, string field) => new() { LocalId = localId, ExternalId = field, Status = "VERIFIED", ScopeExternalId = "12095591" };
        Assert.Null(AttributeFieldConflict.Find([Mapping(fit, "kalip"), Mapping(cut, "KALIP"), Mapping(fit, "kesim")]));
        var conflict = AttributeFieldConflict.Find([Mapping(fit, "zeta"), Mapping(other, "kalip"), Mapping(cut, "kalip"), Mapping(fit, "kalip"), Mapping(cut, "zeta")]);
        Assert.Equal("kalip", conflict!.Key);

        var remote = new[] { new ReferenceItem { ExternalId = "kalip", Name = "Kalıp", NormalizedName = "KALIP", Path = "Kalıp", ResourceType = "CATEGORY_ATTRIBUTES", PayloadHash = "h" } };
        var refusal = AttributeFieldConflict.Refusal<int>("Hepsiburada", "Tunik", "12095591", "kalip", remote, [(other, "Kesim"), (fit, "Kalıp"), (cut, "Kesim")]);
        Assert.Equal((409, AttributeFieldConflict.Code), (refusal.Error!.Status, refusal.Error.Code));
        Assert.Equal("Hepsiburada, Tunik kategorisi: 'Kalıp' alanına 3 panel özelliği eşli (Kalıp, Kesim, Kesim). Birini kaldırın.", refusal.Error.Message);
        Assert.Equal([fit.ToString(), cut.ToString(), other.ToString()], refusal.Error.FieldErrors![AttributeFieldConflict.LocalAttributesKey]);
        Assert.Equal(["kalip"], refusal.Error.FieldErrors[AttributeFieldConflict.ExternalAttributeKey]);
        Assert.Equal(["12095591"], refusal.Error.FieldErrors[AttributeFieldConflict.CategoryKey]);
    }
}
