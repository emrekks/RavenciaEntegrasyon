using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Persistence;
using Xunit;

namespace MarketplaceHub.Application.Tests;

// What "Platformlarda Güncelle" says per marketplace when nothing goes there (incident 12 Dec 2026, SLR007VCD with only
// Görseller picked): Turkish, no "listing profile", and what the owner does next.
public sealed class ProductUpdateReasonMessagesTests
{
    [Fact]
    public void N11_pictures_say_the_api_does_not_take_them_and_where_to_change_them()
    {
        var message = ProductUpdateFields.NotTakenMessage(PlatformCodes.N11, [ProductUpdateFields.Images]);
        Assert.Equal("N11 API ile görseller güncellenmiyor; bunları N11 satıcı panelinden değiştirin. N11'e API ile yalnız açıklama, kategori özellikleri, KDV oranı ve teslimat süresi gider.", message);
    }

    [Fact]
    public void Pazarama_content_names_the_picked_fields_and_shopify_never_says_it()
    {
        Assert.StartsWith("Pazarama API ile ürün içeriği (açıklama ve görseller) güncellenmiyor;", ProductUpdateFields.NotTakenMessage(PlatformCodes.Pazarama, [ProductUpdateFields.Images, ProductUpdateFields.Description]));
        Assert.Null(ProductUpdateFields.NotTakenMessage(PlatformCodes.Shopify, [ProductUpdateFields.VatRate]));
        Assert.Null(ProductUpdateFields.NotTakenMessage(PlatformCodes.Trendyol, [ProductUpdateFields.Images]));
    }

    [Fact]
    public void Category_mapping_refusal_names_the_category_and_the_screen()
    {
        Assert.Equal("Hepsiburada kategori eşlemesi yok: Eşleştirmeler › Kategori Eşleme › Hepsiburada sekmesinde 'Bluz' kategorisini eşleyin.", CategoryMappingRequirement.Message("Hepsiburada", "Bluz", mapped: false));
        Assert.Contains("güncel değil", CategoryMappingRequirement.Message("PttAVM", "Bluz", mapped: true));
    }

    [Fact]
    public void Missing_record_messages_are_turkish_and_say_what_to_do()
    {
        var ptt = ImportedListingProfiles.MissingPublicationMessage("PttAVM");
        Assert.Contains("PttAVM satıcı panelinden", ptt);
        Assert.Contains("gece bağlantı taramasında", ptt);
        Assert.Contains("bugün panelden güncellenemiyor", ptt);
        Assert.DoesNotContain("güncellenebilir", ptt);
        Assert.Contains("Shopify yönetim panelinden", ShopifyProductPublicationComposer.MissingPublicationMessage);
        Assert.DoesNotContain("listing profile", ShopifyProductPublicationComposer.MissingPublicationMessage, StringComparison.OrdinalIgnoreCase);
    }
}
