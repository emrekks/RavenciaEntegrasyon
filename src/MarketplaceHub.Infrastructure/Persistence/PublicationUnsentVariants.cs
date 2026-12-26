using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Yayınla on a colour card that is already on the marketplace sends only the card's variants not there yet (a size or
// barcode added since), under the card's model code, so the marketplace adds them to the listing it already holds
// (Trendyol: same productMainId; Hepsiburada: same VaryantGroupID; Pazarama: same groupCode). A variant is there when
// it has a link the marketplace still knows (not NOT_FOUND / REJECTED) or a LIVE listing whose link is not broken; a
// variant the marketplace lost goes again. Live 2026-11-05 (MZ021Y-CD on Trendyol): 21 new variants of a matched card
// were never sent because a card with any matched variant was skipped whole. A new colour of a multi-colour card goes
// the same way: Trendyol opens it as a new content of the model (Renk is a slicer), with the pictures it is sent with.
internal static class PublicationUnsentVariants
{
    private static readonly string[] AwaitingOrLive = ["LIVE", "CREATE_ACCEPTED", "APPROVAL_PENDING", "IMPORT_ACCEPTED", ProductBatchResultPolicy.ResultUnknownStatus];

    internal static async Task<HashSet<Guid>> PresentAsync(AppDbContext db, Guid tenantId, Guid connectionId, IReadOnlyCollection<Guid> variantIds, CancellationToken cancellationToken) =>
        (await PresenceAsync(db, tenantId, connectionId, variantIds, cancellationToken)).Present;

    // Present as above; Awaiting: those present only because the marketplace still reviews them (no link it knows, no
    // LIVE listing), which İşlem Takibi names as waiting for approval (review of 2 Dec 2026, item 5b). Unanswered: those present
    // only because their last send ended without an answer (ResultUnknownStatus): not known to wait for an approval (L37-04).
    internal static async Task<(HashSet<Guid> Present, HashSet<Guid> Awaiting, HashSet<Guid> Unanswered)> PresenceAsync(AppDbContext db, Guid tenantId, Guid connectionId, IReadOnlyCollection<Guid> variantIds, CancellationToken cancellationToken)
    {
        if (variantIds.Count == 0) return ([], [], []);
        var links = await db.MarketplaceVariantLinks.AsNoTracking()
            .Where(link => link.TenantId == tenantId && link.ConnectionId == connectionId && variantIds.Contains(link.VariantId))
            .Select(link => new { link.VariantId, link.HealthStatus })
            .ToListAsync(cancellationToken);
        var broken = links.Where(link => MarketplaceVariantLinkHealth.IsBroken(link.HealthStatus)).Select(link => link.VariantId).ToHashSet();
        var present = links.Where(link => !MarketplaceVariantLinkHealth.IsBroken(link.HealthStatus)).Select(link => link.VariantId).ToHashSet();
        // A variant the marketplace accepted and still reviews, or whose answer the approval check still reads, is there
        // too: sent again it would be created twice (scan 2 Dec 2026, UK-2).
        var liveListings = await (from listing in db.ChannelListingVariants.AsNoTracking()
                                  join profile in db.ChannelListingProfiles.AsNoTracking() on new { listing.TenantId, Id = listing.ProfileId } equals new { profile.TenantId, profile.Id }
                                  where listing.TenantId == tenantId && profile.ConnectionId == connectionId && variantIds.Contains(listing.VariantId) && listing.ActualStatus != null && AwaitingOrLive.Contains(listing.ActualStatus)
                                  select new { listing.VariantId, listing.ActualStatus }).ToListAsync(cancellationToken);
        var linked = present.ToHashSet();
        present.UnionWith(liveListings.Where(listing => !broken.Contains(listing.VariantId)).Select(listing => listing.VariantId));
        var live = liveListings.Where(listing => listing.ActualStatus == "LIVE").Select(listing => listing.VariantId).ToHashSet();
        var awaiting = present.Where(variantId => !linked.Contains(variantId) && !live.Contains(variantId)).ToHashSet();
        var unanswered = liveListings.Where(listing => listing.ActualStatus == ProductBatchResultPolicy.ResultUnknownStatus).Select(listing => listing.VariantId).ToHashSet();
        unanswered.IntersectWith(awaiting);
        awaiting.ExceptWith(unanswered);
        return (present, awaiting, unanswered);
    }

    // The card's variants still to send; the whole card when none is there. Null when every variant is there already.
    internal static IReadOnlyList<T>? Unsent<T>(IReadOnlyList<T> cardVariants, Func<T, Guid> id, IReadOnlySet<Guid> present)
    {
        var unsent = cardVariants.Where(variant => !present.Contains(id(variant))).ToList();
        return unsent.Count == 0 ? null : unsent;
    }

    internal static string AllPresentMessage(string marketplaceName) =>
        $"Kartın bütün varyantları {NoticeTurkish.Locative(marketplaceName)} zaten var; gönderilecek yeni varyant yok.";

    // The variants of a card the owner cut from the store ("Bağlantıyı Kopar", UNLINKED) count as there: the same codes sent again could
    // open them a second time. Whole card cut: Yayınla refuses it before anything is composed, on every marketplace (owner decision,
    // 25 Dec 2026), and says who cut it instead of "zaten var". Partly cut: Trendyol, Hepsiburada, n11 and Pazarama leave the cut
    // variants out; PttAVM and Shopify take the model as one product, so a send of its other variants, or of a sibling card, may carry
    // the cut ones again. sendRefused: the rest of the card is there.
    internal static async Task<ServiceError?> CutRefusalAsync(AppDbContext db, Guid tenantId, Guid productId, Guid connectionId, bool sendRefused, CancellationToken cancellationToken)
    {
        var variants = db.ProductVariants.AsNoTracking().Where(x => x.TenantId == tenantId && x.ProductId == productId && x.Status != ProductStatus.Archived);
        var reasons = await db.MarketplaceVariantLinks.AsNoTracking().Where(link => link.TenantId == tenantId && link.ConnectionId == connectionId
            && link.HealthStatus == MarketplaceVariantLinkHealth.Unlinked && variants.Any(x => x.Id == link.VariantId)).Select(link => link.HealthReason).ToListAsync(cancellationToken);
        var cut = reasons.Count;
        if (cut == 0) return null;
        var whole = cut == await variants.CountAsync(cancellationToken);
        if (!whole && !sendRefused) return null;
        var platformCode = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId).Select(x => x.PlatformCode).SingleOrDefaultAsync(cancellationToken);
        var name = ListingVerificationPolicy.PlatformName(platformCode ?? "");
        var said = whole ? $"Bu ürünün {name} bağlantısını sen kopardın." : $"Bu ürünün {cut} varyantının {name} bağlantısını sen kopardın; öteki varyantlar zaten orada.";
        // Cut by "Eşleştirmeyi Dene", not by the owner's hand.
        if (reasons.All(reason => MarketplaceVariantLinkHealth.IsCutByLookup(MarketplaceVariantLinkHealth.Unlinked, reason)))
            said = $"{(whole ? "Bu ürün" : $"Bu ürünün {cut} varyantı")} {NoticeTurkish.Locative(name)} bulunamadı, bağlantısı koparıldı.";
        return new ServiceError("PRODUCT_ALREADY_LIVE", $"{said} Yeniden bağlamak için platform menüsünden Bağlantıyı Geri Al'ı kullan.", 409);
    }

    // The cards CutRefusalAsync refuses whole, of many at once (the publish check): every variant that is not archived is cut there.
    internal static async Task<HashSet<Guid>> WhollyCutCardsAsync(AppDbContext db, Guid tenantId, Guid connectionId, IReadOnlyCollection<Guid> productIds, IEnumerable<ProductVariant> variants, CancellationToken cancellationToken)
    {
        var cards = variants.Where(variant => productIds.Contains(variant.ProductId) && variant.Status != ProductStatus.Archived).ToLookup(variant => variant.ProductId, variant => variant.Id);
        var ids = cards.SelectMany(card => card).ToArray();
        var cut = (await db.MarketplaceVariantLinks.AsNoTracking()
            .Where(link => link.TenantId == tenantId && link.ConnectionId == connectionId && link.HealthStatus == MarketplaceVariantLinkHealth.Unlinked && ids.Contains(link.VariantId))
            .Select(link => link.VariantId).ToListAsync(cancellationToken)).ToHashSet();
        return [.. cards.Where(card => card.All(cut.Contains)).Select(card => card.Key)];
    }

    internal const string NewColourPicturesRequiredCode = "NEW_COLOUR_PICTURES_REQUIRED";

    // The colours a send adds to a card already on the marketplace (no present variant of that colour) whose variants
    // have no pictures of their own. Such a variant would go out with the card's general gallery, every colour's
    // pictures, and on Trendyol open a new colour content with them (live 11.11.2026, RYP006 Mürdüm: a new colour of a
    // multi-colour card opens as its own content under the model code, with the pictures it is sent with). Empty when
    // nothing is present yet (a first send) or every new colour has pictures of its own.
    internal static IReadOnlyList<Guid> NewColourVariantsWithoutPictures(IReadOnlyDictionary<Guid, string> colourByVariant, IReadOnlySet<Guid> present, IEnumerable<Guid> sent, Func<Guid, bool> hasOwnPictures)
    {
        if (present.Count == 0) return [];
        var presentColours = present.Select(id => colourByVariant.GetValueOrDefault(id)).OfType<string>().Select(ColourKey).ToHashSet(StringComparer.Ordinal);
        return [.. sent.Where(id => colourByVariant.TryGetValue(id, out var colour) && !presentColours.Contains(ColourKey(colour)) && !hasOwnPictures(id))];
    }

    internal static string NewColourPicturesRequiredMessage(string colour) =>
        $"Yeni renk ({colour.Trim()}) varyantının kendi görseli yok; gönderilirse kartın bütün renklerinin görselleriyle açılır. Varyanta kendi renk görsellerini atayıp tekrar yayınlayın.";

    private static string ColourKey(string colour) => colour.Trim().ToLower(System.Globalization.CultureInfo.GetCultureInfo("tr-TR"));
}
