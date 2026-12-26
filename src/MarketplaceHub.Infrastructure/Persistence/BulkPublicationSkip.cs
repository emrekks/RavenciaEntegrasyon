using MarketplaceHub.Application;
using MarketplaceHub.Domain;

namespace MarketplaceHub.Infrastructure.Persistence;

// The cards Toplu Yayınla leaves as they are, in one rule for the send (EnqueueBulkPublicationAsync) and for the bulk window's check
// (PublicationReadinessRequest.Bulk): the window called a card ready that the send then passed over, a card with a cut variant and a new
// one (review of 26 Dec 2026). Yayınla of one card is another send: it adds the new variants to a card that is there.
internal static class BulkPublicationSkip
{
    /// <summary>Why the card is passed over (PublicationReadinessStates), or null when it goes. linkHealth: its variants' links there (KnownOnMarketplace); working: PublicationCardStates.Working.</summary>
    public static string? StateOf(string? actualStatus, IReadOnlyCollection<string?> linkHealth, bool productArchived, bool working)
    {
        // A card whose send or approval check still runs is left, whatever its status says: a partly refused card (PARTIAL_FAILURE)
        // still has its accepted variants under review (scan 2 Dec 2026, UK-2).
        if (working || CatalogPublicationService.IsPlatformUpdateInProgress(actualStatus)) return PublicationReadinessStates.InProgress;
        // One with a variant the marketplace no longer knows (Bulunamadı, Kısmen Yayında) goes again, and so does a card the marketplace
        // refused: it is not on it, though an import linked its variants.
        if (linkHealth.Any(health => ProductListingHealth.CountsAsMissing(health, productArchived, actualStatus)) || PublicationResend.Refused(actualStatus)) return null;
        // On this marketplace already: a variant matched there (one the owner cut counts, PublicationUnsentVariants), or live.
        return linkHealth.Count > 0 || actualStatus?.Trim().ToUpperInvariant() is "LIVE" or "ACTIVE" or "ON_SALE" ? PublicationReadinessStates.AlreadyThere : null;
    }
}
