using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// A Hepsiburada listing the panel created itself whose approval was never read (owner, 21 Dec 2026). Live: on 1 Dec 2026 the
// RYP003T 2XL sizes were created on Hepsiburada (RYP003T-04, -08, -16, -20, -28 accepted; -12 answered with Hepsiburada's
// documented "Can not update product in matched or in catalog progress status"); the status answer named their hbSku with an empty
// productStatus, so no approval was read, no link was made, five approval checks went to review and every nightly comparison since
// listed the six merchantSkus as on Hepsiburada without a panel match. A listing read (the nightly listing verification) that sees,
// on the merchant's own listings, a listing whose merchantSku is exactly the stock code the panel created it with confirms that
// create: the link is written as a successful approval read writes it (ExternalId = the hbSku), the listing row and its state
// become LIVE, and the approval checks of the cards whose every listed variant now has its link close as settled by the read.
// This is no matching by likeness, and nothing is sent: the variant goes by the normal price/stock rules from then on.
// Only when everything is unambiguous:
// - the listing row is the panel's own create on this connection: CREATE_ACCEPTED, or refused only with Hepsiburada's catalog
//   process text (HepsiburadaListingPendingPolicy: the product is already in its matched or catalog process), or left in review
//   by an approval check that ended without an answer (its deadline passed, or the send's trackingId was gone);
// - the variant has no link on the connection, and no link of the connection holds the hbSku;
// - exactly one such listing row of the connection carries the stock code, and the page names exactly one hbSku for it;
// - the listing is approved (not on a pending-approval list) and its id looks like a Hepsiburada SKU.
internal static class OwnCreatedListingLinks
{
    public const string SettledCode = "PRODUCT_APPROVAL_SETTLED_BY_READ";
    public const string SettledSummary = "Hepsiburada ürün listesinde panelin oluşturduğu stok kodu görüldü ve bağlandı; onay kontrolü kapatıldı.";
    private const string CatalogProcessText = "CAN NOT UPDATE PRODUCT IN MATCHED OR IN CATALOG PROGRESS STATUS";

    public static bool Supports(string? platformCode) => PlatformProfile.TryOfIgnoreCase(platformCode)?.LinksOwnCreatedListingsOnRead == true;

    // Whether a listing row is the panel's own create the marketplace took (or holds in its catalog process).
    public static bool IsOwnCreate(string? actualStatus, string? rejectionCode) =>
        actualStatus == "CREATE_ACCEPTED"
        // Its approval check ended with no answer: the create is as unread as before, and a listing read may still show it.
        || actualStatus == "MANUAL_REVIEW" && rejectionCode is "PRODUCT_APPROVAL_DEADLINE_EXPIRED" or "HEPSIBURADA_TRACKING_ID_REQUIRED"
        || actualStatus == "CREATE_REJECTED" && rejectionCode?.ToUpperInvariant().Contains(CatalogProcessText, StringComparison.Ordinal) == true;

    // The page's merchantSku → hbSku, only where the page names exactly one hbSku for the stock code.
    public static IReadOnlyDictionary<string, string> UniqueListings(IReadOnlyList<RemoteCatalogProduct> page)
    {
        var pairs = page.Where(product => !product.IsPendingApproval)
            .SelectMany(product => product.Variants)
            .Select(variant => (Sku: variant.Sku?.Trim(), HbSku: variant.ExternalVariantId?.Trim()))
            .Where(pair => !string.IsNullOrEmpty(pair.Sku) && HepsiburadaStageCertificationPolicy.LooksLikeHepsiburadaSku(pair.HbSku)
                && !string.Equals(pair.Sku, pair.HbSku, StringComparison.OrdinalIgnoreCase))
            .GroupBy(pair => pair.Sku!, StringComparer.Ordinal)
            .Where(group => group.Select(pair => pair.HbSku!).Distinct(StringComparer.Ordinal).Count() == 1)
            .ToDictionary(group => group.Key, group => group.First().HbSku!, StringComparer.Ordinal);
        return pairs;
    }

    // Links the panel's own creates the page shows; returns the variants linked (saved).
    public static async Task<IReadOnlyList<Guid>> LinkAsync(AppDbContext db, Guid tenantId, Guid connectionId, string? platformCode, IReadOnlyList<RemoteCatalogProduct> page,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!Supports(platformCode)) return [];
        var listed = UniqueListings(page);
        if (listed.Count == 0) return [];
        var skus = listed.Keys.ToArray();
        var rows = await (from listing in db.ChannelListingVariants
                          join profile in db.ChannelListingProfiles on new { listing.TenantId, listing.ProfileId } equals new { profile.TenantId, ProfileId = profile.Id }
                          where listing.TenantId == tenantId && profile.ConnectionId == connectionId && listing.ExternalSku != null && skus.Contains(listing.ExternalSku)
                          select new { Listing = listing, profile.ProductId })
            .ToListAsync(cancellationToken);
        if (rows.Count == 0) return [];
        var variantIds = rows.Select(x => x.Listing.VariantId).Distinct().ToArray();
        var hbSkus = listed.Values.ToArray();
        var linked = (await db.MarketplaceVariantLinks.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && (variantIds.Contains(x.VariantId) || hbSkus.Contains(x.ExternalId)))
                .Select(x => new { x.VariantId, x.ExternalId }).ToListAsync(cancellationToken));
        var linkedVariants = linked.Select(x => x.VariantId).ToHashSet();
        var takenIds = linked.Select(x => x.ExternalId).ToHashSet(StringComparer.Ordinal);
        var made = new List<Guid>();
        var created = new List<(Guid ProductId, string PayloadHash, Guid VariantId, string HbSku)>();
        foreach (var group in rows.GroupBy(x => x.Listing.ExternalSku!.Trim(), StringComparer.Ordinal))
        {
            // Exactly one listing row of the connection with that stock code (any status), and it is the panel's own create.
            if (group.Select(x => x.Listing.VariantId).Distinct().Count() != 1 || group.Count() != 1) continue;
            var listing = group.Single().Listing;
            if (!IsOwnCreate(listing.ActualStatus, listing.RejectionCode) || linkedVariants.Contains(listing.VariantId)) continue;
            if (!listed.TryGetValue(group.Key, out var hbSku) || takenIds.Contains(hbSku)) continue;
            db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                ConnectionId = connectionId,
                VariantId = listing.VariantId,
                ExternalId = hbSku,
                LastSeenAt = now,
                Version = 1
            });
            listing.ActualStatus = "LIVE";
            listing.DesiredStatus = "LIVE";
            listing.RejectionCode = null;
            var state = await db.MarketplaceListingStates.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.VariantId == listing.VariantId, cancellationToken);
            if (state is not null)
            {
                state.ActualStatus = "LIVE";
                state.LastRejectionCode = null;
                state.BumpVersion();
                if (state.PayloadHash is { } payloadHash) created.Add((group.Single().ProductId, payloadHash, listing.VariantId, hbSku));
            }
            takenIds.Add(hbSku);
            linkedVariants.Add(listing.VariantId);
            made.Add(listing.VariantId);
        }
        if (made.Count == 0) return [];
        await using (var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(cancellationToken) : null)
        {
            await db.SaveChangesAsync(cancellationToken);
            foreach (var send in created.GroupBy(x => (x.ProductId, x.PayloadHash)))
                await CreatedOfferPrices.RecordAsync(db, tenantId, connectionId, send.Key.ProductId, send.Key.PayloadHash, [.. send.Select(x => CreatedOfferPrices.Listed(x.VariantId, x.HbSku, page))], cancellationToken);
            if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        }
        await CloseSettledApprovalChecksAsync(db, tenantId, connectionId, [.. rows.Where(x => made.Contains(x.Listing.VariantId)).Select(x => x.Listing.ProfileId).Distinct()], now, cancellationToken);
        return made;
    }

    // An approval check of a card the read just linked, left in review, blocked or waiting, whose every listed variant now has its
    // link on the connection: nothing is left for it to answer.
    internal static async Task<int> CloseSettledApprovalChecksAsync(AppDbContext db, Guid tenantId, Guid connectionId, IReadOnlyList<Guid> profileIds, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (profileIds.Count == 0) return 0;
        var settled = new List<Guid>();
        foreach (var profileId in profileIds)
        {
            var open = await db.ChannelListingVariants.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ProfileId == profileId)
                .AnyAsync(x => !db.MarketplaceVariantLinks.Any(link => link.TenantId == tenantId && link.ConnectionId == connectionId && link.VariantId == x.VariantId), cancellationToken);
            if (!open) settled.Add(profileId);
        }
        if (settled.Count == 0) return 0;
        var jobs = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile
                && (x.Status == JobStatus.ManualReview || x.Status == JobStatus.Blocked || x.Status == JobStatus.RetryScheduled || x.Status == JobStatus.Dead))
            .Select(x => new { x.Id, x.Status, x.PayloadJson, x.LastErrorCode })
            .ToListAsync(cancellationToken);
        var closed = 0;
        foreach (var job in jobs)
        {
            ProductApprovalReconciliationJobPayload? payload;
            try { payload = JsonSerializer.Deserialize<ProductApprovalReconciliationJobPayload>(job.PayloadJson); }
            catch (JsonException) { continue; }
            if (payload is null || !settled.Contains(payload.ProfileId)) continue;
            closed += await Jobs.JobStateMachine.CancelWhereAsync(
                db.IntegrationJobs.Where(x => x.TenantId == tenantId && x.Id == job.Id && x.Status == job.Status && x.LastErrorCode == job.LastErrorCode),
                now, SettledCode, SettledSummary, keepEarlierCompletedAt: true, cancellationToken);
        }
        if (closed > 0) await Jobs.JobStateMachine.PublishBulkAsync(db, new Dictionary<Guid, int> { [tenantId] = closed }, now, JobStatus.Cancelled, cancellationToken);
        return closed;
    }
}
