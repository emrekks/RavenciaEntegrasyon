using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The approval check's answers for variants Trendyol had already approved (22 Dec 2026, live MZ048: a card updated on 19 Dec,
// archived and removed on Trendyol on the 20th). Such a variant holds Trendyol's own numeric variant id and was seen there, so
// an answer that no longer names it says something a first send's silence does not:
//   not found (neither the approved, the unapproved nor the archived list names the barcode): the first time it is only written
//     on the link as a single-code lookup's answer, which already holds its price and stock (ListingSendHold); the second time, at least
//     ConfirmSpacing later (Trendyol moves a product between its lists for some minutes), the link breaks (NOT_FOUND) and the
//     listing's state becomes unknown: the card reads "Bulunamadı", nothing is asked again by this check and nothing is sent.
//   archived: the listing is there and approved, closed to sale. It stays a live listing whose link reads OFF_SALE/ARCHIVED.
// A card of a first send has no such link: its missing barcodes keep the rules of ProductApprovalReconciliationPolicy.
internal static class ApprovedListingAnswers
{
    internal static readonly TimeSpan ConfirmSpacing = TimeSpan.FromMinutes(10);
    // How long the check waits before the second question (longer than ConfirmSpacing, so the second answer counts).
    internal static readonly TimeSpan RecheckDelay = TimeSpan.FromMinutes(15);

    internal const string Pending = "APPROVAL_PENDING";
    internal const string Missing = ImportedListingProfiles.UnknownState;
    internal const string MissingReason = "Trendyol'da bulunamadı (onaylı, onaysız ve arşiv listelerinde yok).";

    internal static async Task<Dictionary<Guid, MarketplaceVariantLink>> LinksAsync(AppDbContext db, Guid tenantId, Guid connectionId, Guid[] variantIds, CancellationToken cancellationToken) =>
        (await db.MarketplaceVariantLinks
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && variantIds.Contains(x.VariantId) && x.LastSeenAt != null
                && (x.HealthStatus == null || x.HealthStatus != MarketplaceVariantLinkHealth.Unlinked))
            .ToListAsync(cancellationToken))
            .Where(x => !ProductApprovalReconciliationPolicy.IsTrendyolPlaceholderId(x.ExternalId))
            .ToDictionary(x => x.VariantId);

    // The listing state the answer settles, written on the link; null: the answer is the check's own to judge.
    internal static string? Settle(MarketplaceVariantLink link, RemotePublicationStatus remote, DateTimeOffset now)
    {
        if (remote.Status == ListingSaleState.Archived && string.Equals(remote.ExternalVariantId, link.ExternalId, StringComparison.Ordinal))
        {
            VariantLinkBookkeeping.ApplySaleStateRead(link, ListingSaleState.OffSale, ListingSaleState.Archived, now);
            return ListingSaleStatePolicy.Live;
        }
        if (remote.Status != MarketplaceListingLookupOutcome.NotFound) return null;
        if (link.HealthStatus == MarketplaceVariantLinkHealth.NotFound) return Missing;
        var askedBefore = ListingSendHold.NotFoundSinceSeen(link);
        // Asked again too soon: the first answer keeps its time, so the next check can confirm it.
        if (askedBefore && now - link.LastLookupAt < ConfirmSpacing) return Pending;
        link.LastLookupAt = now;
        link.LastLookupOutcome = MarketplaceListingLookupOutcome.NotFound;
        if (askedBefore)
        {
            link.HealthStatus = MarketplaceVariantLinkHealth.NotFound;
            link.HealthReason = MarketplaceVariantLinkHealth.NotFoundByLookupReason;
            link.HealthChangedAt = now;
        }
        link.BumpVersion();
        return askedBefore ? Missing : Pending;
    }

    // The missing variants' rows of the job's results: found nowhere is neither approved, refused nor waiting.
    internal static void MarkResults(AppDbContext db, Guid jobId, IReadOnlySet<Guid> missing)
    {
        foreach (var row in db.JobVariantResults.Local.Where(x => x.JobId == jobId && x.VariantId is { } variantId && missing.Contains(variantId)))
            (row.Status, row.Reason) = (JobVariantResultPolicy.NotFound, MissingReason);
    }

    internal static JobExecutionResult AskAgain(int asking) => JobExecutionResult.Retry(JobWaitingPolicy.NotFoundRecheckCode,
        $"Trendyol {TurkishNumber.Count(asking)} varyantı hiçbir listesinde göstermedi; bulunamadığı kesinleşsin diye bir kez daha sorulacak. Bu varyantlara fiyat ve stok gönderilmez.", RecheckDelay);

    internal static JobExecutionResult Ended(int missing) => JobExecutionResult.SuccessWithNote(PublicationJobSupersession.NotFoundCode,
        $"{TurkishNumber.Count(missing)} varyant iki ayrı sorguda da Trendyol'da bulunamadı; Bulunamadı olarak işaretlendi, fiyat ve stok gönderilmez.");
}
