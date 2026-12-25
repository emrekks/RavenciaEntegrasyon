using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The variants "Eşleştirmeyi Dene" may look for on a connection that has no link for them, and what it tells the owner.
internal static class UnmatchedVariants
{
    internal const string NothingLeft = "Aranacak varyant kalmadı; durumları bu arada değişti.";

    // Active variants without a link of any state there (one the owner cut has one, UNLINKED) and with no publication on its way. A
    // draft card is kept off the marketplaces on purpose, so its variants are never linked.
    internal static IQueryable<ProductVariant> Of(AppDbContext db, Guid tenantId, Guid connectionId)
    {
        var inFlight = MarketplaceVariantLinkHealth.PublicationInFlightStatuses;
        return db.ProductVariants.AsNoTracking().Where(variant => variant.TenantId == tenantId && variant.Status != ProductStatus.Archived
            && !db.MarketplaceVariantLinks.Any(link => link.TenantId == tenantId && link.ConnectionId == connectionId && link.VariantId == variant.Id)
            && db.Products.Any(card => card.TenantId == tenantId && card.Id == variant.ProductId && card.Status != ProductStatus.Draft && card.Status != ProductStatus.Archived)
            && !db.ChannelListingVariants.Any(listing => listing.TenantId == tenantId && listing.VariantId == variant.Id
                && db.ChannelListingProfiles.Any(profile => profile.TenantId == tenantId && profile.Id == listing.ProfileId && profile.ConnectionId == connectionId
                    && (inFlight.Contains(listing.ActualStatus) || inFlight.Contains(profile.ActualStatus)))));
    }

    internal static string Summary(string platform, IReadOnlyList<ProductVariant> asked, ModelMatchRun match, IReadOnlyDictionary<Guid, string> withoutOffer, int paused)
    {
        var there = NoticeTurkish.Locative(ListingVerificationPolicy.PlatformName(platform));
        var left = asked.Where(variant => !match.Linked.Contains(variant.Id) && match.Left.ContainsKey(variant.Id)).ToList();
        var missing = asked.Count - match.Linked.Count - left.Count;
        // Hepsiburada is asked by the stock code alone.
        if (missing == asked.Count) return $"Eşleştirme denendi: {there} bu ürün {(match.OwnCodesOnly ? "stok koduyla " : "")}bulunamadı.";
        var parts = new List<string> { $"{TurkishNumber.Count(match.Linked.Count)} varyant bağlandı" };
        if (missing > 0) parts.Add($"{TurkishNumber.Count(missing)} varyant {there} {(match.OwnCodesOnly ? "bu stok koduyla " : "")}bulunamadı");
        if (left.Count > 0) parts.Add($"{TurkishNumber.Count(left.Count)} varyant bağlanmadı");
        // Every send starts from the offer: without one nothing goes.
        var offers = (withoutOffer.Count == 0 ? "" : $" {TurkishNumber.Count(withoutOffer.Count)} varyantın teklifi açılamadı, stok ve fiyat gitmez: {Reasons(asked, withoutOffer)}."
                + " Düzeltip Entegrasyonlar'da Otomatik Dış Yazmalar altındaki Eksik Teklifleri Aç'a bas.")
            + (paused == 0 ? "" : $" {TurkishNumber.Count(paused)} varyantın teklifi kapalı; stok ve fiyatı kendiliğinden gönderilmez.");
        return CatalogImportService.Short($"Eşleştirme denendi: {string.Join(", ", parts)}.{(left.Count > 0 ? $" Nedeni: {Reasons(left, match.Left)}." : "")}{offers}", 1000);
    }

    // Each reason once, with the first stock codes it holds for.
    private static string Reasons(IEnumerable<ProductVariant> variants, IReadOnlyDictionary<Guid, string> why) => string.Join("; ", variants.Where(variant => why.ContainsKey(variant.Id))
        .GroupBy(variant => why[variant.Id]).OrderByDescending(group => group.Count()).Take(3)
        .Select(group => $"{string.Join(", ", group.Take(3).Select(variant => variant.Sku))}{(group.Count() > 3 ? $" ve {TurkishNumber.Count(group.Count() - 3)} varyant daha" : "")}: {group.Key}"));
}
