using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

internal sealed partial class ProductJobService
{
    // externalCode: the parent barcode a PTT AVM family's create request named (null elsewhere). PTT AVM takes a product with
    // variants' price and stock by it alone, so a link without one gets it here; a code already kept is never replaced.
    internal async Task UpsertMarketplaceProductLink(Guid tenantId, Guid connectionId, Guid productId, string externalProductId, string? externalCode, CancellationToken cancellationToken)
    {
        var productLink = await db.MarketplaceProductLinks.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ProductId == productId, cancellationToken);
        if (productLink is null)
            db.MarketplaceProductLinks.Add(new MarketplaceProductLink
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                ConnectionId = connectionId,
                ProductId = productId,
                ExternalId = externalProductId,
                ExternalCode = externalCode,
                Version = 1
            });
        else if (externalCode is not null && string.IsNullOrWhiteSpace(productLink.ExternalCode) && string.Equals(productLink.ExternalId, externalProductId, StringComparison.Ordinal))
        {
            productLink.ExternalCode = externalCode;
            productLink.BumpVersion();
        }
    }

    // A Trendyol placeholder link (the unapproved list's model code) takes the approved content's id, or is dropped when
    // that content belongs to a sibling card of the model.
    internal async Task ReplacePlaceholderProductLink(Guid tenantId, Guid linkId, string? contentId, CancellationToken cancellationToken)
    {
        var link = await TenantOwnedRows.ProductLink(db, tenantId, linkId).SingleAsync(cancellationToken);
        if (contentId is null)
        {
            db.MarketplaceProductLinks.Remove(link);
            return;
        }
        link.ExternalId = contentId;
        link.BumpVersion();
    }

    internal async Task MarkProductLinkPublished(Guid tenantId, Guid connectionId, Guid productId, CancellationToken cancellationToken)
    {
        var link = db.MarketplaceProductLinks.Local.SingleOrDefault(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ProductId == productId)
            ?? await db.MarketplaceProductLinks.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.ProductId == productId, cancellationToken);
        if (link is null) return;
        var productVersion = await db.Products.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == productId).Select(x => x.Version).SingleAsync(cancellationToken);
        link.LastPublishedProductVersion = productVersion;
        link.LastPublishedAt = timeProvider.GetUtcNow();
        link.SyncStatus = "SYNCED";
        link.DirtyFieldsJson = null;
        link.LastError = null;
        link.BumpVersion();
    }

    // The marketplace answered the variant live: its link exists and reads healthy again, whatever a scan or a refused
    // price/stock line said before (the panel trusts a broken link over a live listing).
    // A Trendyol placeholder link (the barcode, from the unapproved list) takes the variantId the approval answered.
    // listingPending (Hepsiburada create approval): the product matched but its listing may not be on the listing service
    // yet, so a new link starts LISTING_PENDING and one already waiting keeps waiting; a listing read clears it (MarkSeen).
    internal async Task UpsertMarketplaceVariantLink(Guid tenantId, Guid connectionId, Guid variantId, string externalVariantId, CancellationToken cancellationToken, bool replacePlaceholder = false, bool listingPending = false)
    {
        var now = timeProvider.GetUtcNow();
        var variantLink = db.MarketplaceVariantLinks.Local.FirstOrDefault(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.VariantId == variantId)
            ?? await db.MarketplaceVariantLinks.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.VariantId == variantId, cancellationToken);
        if (variantLink is null)
        {
            db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                ConnectionId = connectionId,
                VariantId = variantId,
                ExternalId = externalVariantId,
                LastSeenAt = now,
                Version = 1,
                HealthStatus = listingPending ? MarketplaceVariantLinkHealth.ListingPending : null,
                HealthReason = listingPending ? MarketplaceVariantLinkHealth.ListingPendingReason : null,
                HealthChangedAt = listingPending ? now : null
            });
            return;
        }
        if (listingPending && variantLink.HealthStatus == MarketplaceVariantLinkHealth.ListingPending) return;
        // A link of this new product that price/stock refusals made SUSPECT or REJECTED (ListingNotFound before its listing
        // existed: live 1 Dec 2026, three RYP003T sizes) and that was never seen live waits for its listing again instead of
        // being sent and refused once more. A link ever seen live heals as before.
        if (listingPending && variantLink.HealthStatus is MarketplaceVariantLinkHealth.Suspect or MarketplaceVariantLinkHealth.Rejected
            && !await LinkEverConfirmedLiveAsync(variantLink, cancellationToken))
        {
            HepsiburadaListingPendingPolicy.MarkPending(variantLink, now);
            return;
        }
        if (replacePlaceholder && !string.Equals(variantLink.ExternalId, externalVariantId, StringComparison.Ordinal) && ProductApprovalReconciliationPolicy.IsTrendyolPlaceholderId(variantLink.ExternalId))
        {
            variantLink.ExternalId = externalVariantId;
            MarketplaceVariantLinkHealth.MarkSeen(variantLink, now, revive: true);
            variantLink.BumpVersion();
            return;
        }
        HealLiveLink(variantLink, now);
    }

    // Whether the marketplace ever showed this link live: a listing read recorded its sale state, a lookup found it, or a
    // price/stock line to it was applied. Such a link is never put back to waiting for its listing.
    internal async Task<bool> LinkEverConfirmedLiveAsync(MarketplaceVariantLink link, CancellationToken cancellationToken) =>
        link.SaleStateReadAt is not null
        || link.LastLookupOutcome == MarketplaceListingLookupOutcome.Found
        || await db.PriceStockSendLogs.AsNoTracking().AnyAsync(x => x.TenantId == link.TenantId && x.ConnectionId == link.ConnectionId && x.VariantId == link.VariantId && x.Result == PriceStockSendResults.Applied, cancellationToken);

    private void HealLiveLink(MarketplaceVariantLink link, DateTimeOffset now)
    {
        var wasBroken = link.HealthStatus is not null;
        MarketplaceVariantLinkHealth.MarkSeen(link, now, revive: true);
        if (wasBroken && db.Entry(link).State != EntityState.Added) link.BumpVersion();
    }

    // A listing variant the marketplace answered live. Its existing link is healed; a Shopify publication without a link
    // gets one (Shopify keeps no import link for panel publications) under the variant id Shopify answered, or, until
    // Shopify names it, under a placeholder that carries the listing's codes and is never sent as a variant id.
    internal async Task EnsureLiveListingLink(Guid tenantId, Guid connectionId, ChannelListingVariant listing, string? remoteVariantId, bool createIfMissing, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var remoteId = string.IsNullOrWhiteSpace(remoteVariantId) ? null : Short(remoteVariantId, 256);
        var link = db.MarketplaceVariantLinks.Local.FirstOrDefault(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.VariantId == listing.VariantId)
            ?? await db.MarketplaceVariantLinks.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.VariantId == listing.VariantId, cancellationToken);
        if (link is null)
        {
            if (!createIfMissing) return;
            var own = string.IsNullOrWhiteSpace(listing.ExternalSku) ? listing.ExternalBarcode : listing.ExternalSku;
            var code = remoteId ?? (string.IsNullOrWhiteSpace(own) ? null : MarketplaceVariantLinkHealth.ListingPlaceholderPrefix + Short(own, 240));
            if (code is null || await ExternalIdTaken(tenantId, connectionId, code, null, cancellationToken)) return;
            db.MarketplaceVariantLinks.Add(new MarketplaceVariantLink
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                ConnectionId = connectionId,
                VariantId = listing.VariantId,
                ExternalId = code,
                ExternalSku = string.IsNullOrWhiteSpace(listing.ExternalSku) ? null : Short(listing.ExternalSku, 160),
                ExternalBarcode = string.IsNullOrWhiteSpace(listing.ExternalBarcode) ? null : Short(listing.ExternalBarcode, 160),
                LastSeenAt = now,
                HealthChangedAt = now,
                Version = 1
            });
            return;
        }
        if (remoteId is not null && MarketplaceVariantLinkHealth.IsListingPlaceholder(link.ExternalId) && !await ExternalIdTaken(tenantId, connectionId, remoteId, link.Id, cancellationToken))
        {
            link.ExternalId = remoteId;
            link.BumpVersion();
        }
        HealLiveLink(link, now);
    }

    // Shopify answers a variant as a gid ("gid://shopify/ProductVariant/44791234567890"); the links keep the numeric id an
    // import stores. Anything else is not a Shopify variant id.
    internal static string? ShopifyVariantIdOrNull(string? value)
    {
        var id = value?.Trim();
        if (string.IsNullOrEmpty(id)) return null;
        const string prefix = "gid://shopify/ProductVariant/";
        if (id.StartsWith(prefix, StringComparison.Ordinal)) id = id[prefix.Length..];
        return id.Length > 0 && id.All(char.IsAsciiDigit) ? id : null;
    }

    // onlyPayloadHash: a create job writes only the variants it sent (those carrying its payload hash); a variant already
    // live from an earlier publication of the card keeps its state when only its refused siblings are sent again.
    // notSent: the variants the job left out of its send (ProductUpdateJobPayload.NotSentVariantIds); they keep their state.
    private async Task<JobExecutionResult> MarkPublicationResult(Guid tenantId, Guid connectionId, ChannelListingProfile profile, string status,
        string? rejectionCode, JobExecutionResult result, CancellationToken cancellationToken, string? onlyPayloadHash = null,
        bool keepLiveStates = false, IReadOnlyCollection<Guid>? notSent = null)
    {
        // A newer send of the card carries every variant now: this job's outcome is its own, the card's status the newer
        // send's (scan 2 Dec 2026, UK-1).
        if (onlyPayloadHash is null || !await AnotherSendOwnsProfile(tenantId, connectionId, profile.Id, onlyPayloadHash, cancellationToken))
        {
            profile.ActualStatus = status;
            profile.LastRejectionCode = SafeCode(rejectionCode);
            profile.BumpVersion();
        }
        await SetListingStatus(tenantId, connectionId, profile.Id, status, rejectionCode, cancellationToken, onlyPayloadHash, keepLiveStates, notSent);
        await db.SaveChangesAsync(cancellationToken);
        return result;
    }

    // Every sent variant of the card carries another send's payload hash, none this one's.
    private async Task<bool> AnotherSendOwnsProfile(Guid tenantId, Guid connectionId, Guid profileId, string payloadHash, CancellationToken cancellationToken)
    {
        var variantIds = db.ChannelListingVariants.Where(x => x.TenantId == tenantId && x.ProfileId == profileId).Select(x => x.VariantId);
        var hashes = await db.MarketplaceListingStates.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && variantIds.Contains(x.VariantId) && x.PayloadHash != null)
            .Select(x => x.PayloadHash!)
            .ToListAsync(cancellationToken);
        return hashes.Count > 0 && !hashes.Contains(payloadHash, StringComparer.Ordinal);
    }

    // A product update's outcome on the card and its listing rows; a variant on sale keeps its LIVE state, so its price
    // and stock keep going out (ListingSaleStatePolicy.AfterUpdate). A variant the update left out is not touched.
    private Task<JobExecutionResult> MarkUpdateResult(Guid tenantId, Guid connectionId, ChannelListingProfile profile, string status,
        string? rejectionCode, JobExecutionResult result, CancellationToken cancellationToken, IReadOnlyCollection<Guid>? notSent = null) =>
        MarkPublicationResult(tenantId, connectionId, profile, status, rejectionCode, result, cancellationToken, keepLiveStates: true, notSent: notSent);

    private async Task SetListingStatus(Guid tenantId, Guid connectionId, Guid profileId, string status, string? rejectionCode,
        CancellationToken cancellationToken, string? onlyPayloadHash = null, bool keepLiveStates = false, IReadOnlyCollection<Guid>? notSent = null)
    {
        var listings = await db.ChannelListingVariants.Where(x => x.TenantId == tenantId && x.ProfileId == profileId).ToListAsync(cancellationToken);
        if (notSent is { Count: > 0 })
            listings = listings.Where(listing => !notSent.Contains(listing.VariantId)).ToList();
        var variantIds = listings.Select(x => x.VariantId).ToArray();
        var states = await db.MarketplaceListingStates.Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && variantIds.Contains(x.VariantId)).ToDictionaryAsync(x => x.VariantId, cancellationToken);
        if (onlyPayloadHash is not null)
            listings = listings.Where(listing => !states.TryGetValue(listing.VariantId, out var sent) || string.Equals(sent.PayloadHash, onlyPayloadHash, StringComparison.Ordinal)).ToList();
        foreach (var listing in listings)
        {
            listing.ActualStatus = status;
            listing.RejectionCode = SafeCode(rejectionCode);
            if (states.TryGetValue(listing.VariantId, out var state))
            {
                state.ActualStatus = keepLiveStates
                ? ListingSaleStatePolicy.AfterUpdate(state.ActualStatus, status) : status; state.LastRejectionCode = SafeCode(rejectionCode);
                state.BumpVersion();
            }
        }
    }

    internal static string? SafeCode(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim()[..Math.Min(256, value.Trim().Length)];

    // A refused line's reasons as the marketplace wrote them: every failure reason (Trendyol), the line's status text
    // (n11, Pazarama) and its error code.
    internal static string? LineReason(RemoteOperationLine line) =>
        line.Succeeded ? null : JobVariantResultPolicy.Reason([.. line.Reasons ?? [], line.Status, line.ErrorCode]);

    // Replaces the job's per-variant answer with this run's listing outcome; the caller's SaveChanges stores it. With a
    // publication hash, a listing another publication left (a live variant not sent again) is not this job's.
    internal async Task RecordJobVariantResults(Guid tenantId, Guid jobId, string jobType, IEnumerable<ChannelListingVariant> listings,
        IReadOnlyDictionary<Guid, string?>? reasons, CancellationToken cancellationToken, string? payloadHash = null, IReadOnlyDictionary<Guid,
        MarketplaceListingState>? states = null, IReadOnlyDictionary<Guid, string>? notSent = null)
    {
        await db.JobVariantResults.Where(x => x.TenantId == tenantId && x.JobId == jobId).ExecuteDeleteAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var listing in listings)
        {
            if (payloadHash is not null && states is not null && states.TryGetValue(listing.VariantId, out var state)
                && !string.Equals(state.PayloadHash, payloadHash, StringComparison.Ordinal)) continue;
            var barcode = (listing.ExternalBarcode ?? listing.ExternalSku)?.Trim();
            if (string.IsNullOrWhiteSpace(barcode) || !seen.Add(barcode)) continue;
            var notSentReason = notSent?.GetValueOrDefault(listing.VariantId);
            var status = notSentReason is not null ? JobVariantResultPolicy.NotSent : JobVariantResultPolicy.StatusFor(jobType, listing.ActualStatus);
            var reason = notSentReason is not null ? notSentReason
                : status is JobVariantResultPolicy.Rejected or JobVariantResultPolicy.Pending
                ? JobVariantResultPolicy.Reason([reasons?.GetValueOrDefault(listing.VariantId) ?? listing.RejectionCode])
                : null;
            db.JobVariantResults.Add(new JobVariantResult
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId,
                JobId = jobId,
                VariantId = listing.VariantId,
                Barcode = barcode[..Math.Min(256, barcode.Length)],
                StockCode = SafeCode(listing.ExternalSku),
                Status = status,
                Reason = reason,
                RecordedAt = now
            });
        }
    }
}
