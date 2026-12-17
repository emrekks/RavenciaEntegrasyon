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
    }

    [Fact]
    public void The_conflict_message_reads_as_sentences()
    {
        Assert.Equal("Hepsiburada, Tunik kategorisi: 'Kalıp' alanına iki panel özelliği eşli (Kalıp, Kesim). Birini kaldırın.",
            AttributeFieldConflict.Message("Hepsiburada", "Tunik", "Kalıp", ["Kalıp", "Kesim"]));
        Assert.Equal("Hepsiburada, Tunik kategorisi: 'Kalıp' alanı zaten 'Kesim' panel özelliğine eşli. Önce o eşlemeyi kaldırın.",
            AttributeFieldConflict.TakenMessage("Hepsiburada", "Tunik", "Kalıp", "Kesim"));
    }
}
