using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Where the asked cards stand on one store, read together for a readiness read (each was a handful of statements a card): the listing
// record, the cut links, the product link and, on Trendyol, whether it still reviews or refused one of the card's variants. The questions are the
// send's own (CatalogPublicationService: approval check, running write, unapproved import), and so are the answers.
internal sealed class PublicationCardStates
{
    private sealed record Listing(Guid ProfileId, string? ActualStatus, string? Source);

    private readonly PlatformConnection connection;
    private readonly HashSet<(Guid, Guid)> writes;
    private readonly HashSet<(Guid, Guid)> checks;
    private readonly Dictionary<Guid, Listing> listings;
    private readonly Dictionary<Guid, string> links;
    private readonly HashSet<Guid> heldCards;
    private readonly HashSet<Guid> cutCards;
    private readonly ILookup<Guid, string?>? bulkLinks;

    private PublicationCardStates(PlatformConnection connection, (HashSet<(Guid, Guid)> Writes, HashSet<(Guid, Guid)> Checks) running,
        Dictionary<Guid, Listing> listings, Dictionary<Guid, string> links, HashSet<Guid> heldCards, HashSet<Guid> cutCards, ILookup<Guid, string?>? bulkLinks)
    {
        this.connection = connection;
        (writes, checks) = running;
        this.listings = listings;
        this.links = links;
        this.heldCards = heldCards;
        this.cutCards = cutCards;
        this.bulkLinks = bulkLinks;
    }

    /// <summary>bulk: Toplu Yayınla's own question too (BulkSkip).</summary>
    public static async Task<PublicationCardStates> LoadAsync(AppDbContext db, PlatformConnection connection, (HashSet<(Guid, Guid)> Writes, HashSet<(Guid, Guid)> Checks) running,
        IReadOnlyCollection<Guid> productIds, IReadOnlyCollection<ProductVariant> variants, bool bulk, CancellationToken cancellationToken)
    {
        var (tenantId, connectionId) = (connection.TenantId, connection.Id);
        var listings = await db.ChannelListingProfiles.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && productIds.Contains(x.ProductId))
            .Select(x => new { x.ProductId, Listing = new Listing(x.Id, x.ActualStatus, x.Source) })
            .ToDictionaryAsync(x => x.ProductId, x => x.Listing, cancellationToken);
        var cut = await PublicationUnsentVariants.WhollyCutCardsAsync(db, tenantId, connectionId, productIds, variants, cancellationToken);
        var cardOf = variants.Where(variant => productIds.Contains(variant.ProductId)).ToDictionary(variant => variant.Id, variant => variant.ProductId);
        var bulkLinks = !bulk ? null : (await db.MarketplaceVariantLinks.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && cardOf.Keys.Contains(x.VariantId)).KnownOnMarketplace(db, tenantId)
            .Select(x => new { x.VariantId, x.HealthStatus }).ToListAsync(cancellationToken)).ToLookup(x => cardOf[x.VariantId], x => x.HealthStatus);
        if (!CatalogPublicationService.KeepsUnapprovedList(connection.PlatformCode)) return new(connection, running, listings, [], [], cut, bulkLinks);
        var links = await db.MarketplaceProductLinks.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && productIds.Contains(x.ProductId))
            .Select(x => new { x.ProductId, x.ExternalId })
            .ToDictionaryAsync(x => x.ProductId, x => x.ExternalId, cancellationToken);
        var held = await ProductUpdateComposer.HeldVariantIdsAsync(db, tenantId, connectionId, cardOf.Keys, cancellationToken);
        return new(connection, running, listings, links, [.. held.Select(id => cardOf[id])], cut, bulkLinks);
    }

    /// <summary>A write of the card still runs there, or its approval check does (PTT AVM's check never holds a card).</summary>
    public bool InProgress(Guid productId) => Working((writes, checks), connection.PlatformCode, connection.Id, productId, listings.GetValueOrDefault(productId)?.ProfileId);

    internal static bool Working((HashSet<(Guid, Guid)> Writes, HashSet<(Guid, Guid)> Checks) running, string platformCode, Guid connectionId, Guid productId, Guid? profileId) =>
        running.Writes.Contains((connectionId, productId))
        || profileId is { } id && running.Checks.Contains((connectionId, id)) && CatalogPublicationService.ApprovalCheckHolds(platformCode);

    /// <summary>What Toplu Yayınla passes the card over for (BulkPublicationSkip); null when it goes, or when the question is Yayınla's.</summary>
    public string? BulkSkip(CatalogCard card) => bulkLinks is null ? null
        : BulkPublicationSkip.StateOf(listings.GetValueOrDefault(card.Id)?.ActualStatus, [.. bulkLinks[card.Id]], card.Status == ProductStatus.Archived, InProgress(card.Id));

    public bool Listed(Guid productId) => listings.GetValueOrDefault(productId)?.ActualStatus is "LIVE" or "ACTIVE" or "ON_SALE";

    /// <summary>Every variant of the card was cut from the store ("Bağlantıyı Kopar"): the send refuses it before anything is composed.</summary>
    public bool WhollyCut(Guid productId) => cutCards.Contains(productId);

    /// <summary>A Trendyol card Yayınla sends as an update of its unapproved listing (IsTrendyolUnapprovedImportAsync).</summary>
    public bool TrendyolUnapproved(Guid productId)
    {
        if (!CatalogPublicationService.KeepsUnapprovedList(connection.PlatformCode)) return false;
        var link = links.GetValueOrDefault(productId);
        if (ProductUpdateComposer.ApprovedContentId(link) is not null) return false;
        return link is not null && listings.GetValueOrDefault(productId)?.Source == ChannelListingProfileSource.MarketplaceImport || heldCards.Contains(productId);
    }
}
