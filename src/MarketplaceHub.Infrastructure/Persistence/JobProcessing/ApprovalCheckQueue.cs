using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Hepsiburada;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The approval check (PRODUCT_APPROVAL_RECONCILE) a card gets after a send, and the pass that finds the cards left without one
// (22 Dec 2026). Live MZ048 on Trendyol, 19 Dec 2026: an update went out twice with the same payload. The first one's check had
// succeeded under the key product-approval:{connection}:{profile}:{payload hash}; the second one set the card back to
// APPROVAL_PENDING and found that finished check by the same key, so nothing followed it: the card said "Onay Bekliyor" for
// good, and as a publication on its way it was also left out of the nightly verification (ListingVerificationRules).
internal static class ApprovalCheckQueue
{
    internal const int MaxAttempts = (7 * 24 * 12) + 1;

    // A card whose last check ended without settling it (stopped by hand, or refused as superseded) is asked again this often.
    internal static readonly TimeSpan FollowUpSpacing = TimeSpan.FromDays(1);

    // An open check with this key is the check; a finished one judged an earlier send and gives up its key, so a repeated send
    // of the same payload is followed like the first. Saved with the caller's changes.
    internal static Task<Jobs.EnqueueResult> EnqueueAsync(AppDbContext db, Guid tenantId, Guid connectionId, ProductApprovalReconciliationJobPayload check, string correlationId,
        CancellationToken cancellationToken, TimeSpan? firstCheckDelay = null, string? keySuffix = null) =>
        Jobs.JobEnqueuer.EnqueueAsync(db, new IntegrationJobRequest(tenantId, connectionId, MarketplaceJobTypes.ProductApprovalReconcile, JsonSerializer.Serialize(check),
            $"{KeyPrefix(connectionId, check.ProfileId)}{check.PayloadHash}{keySuffix}", correlationId, check.StartedAt + (firstCheckDelay ?? TimeSpan.Zero))
        {
            Id = check.JobId,
            Priority = JobPriorityPolicy.For(MarketplaceJobTypes.ProductApprovalReconcile, userInitiated: true),
            MaxAttempts = MaxAttempts,
            CreatedAt = check.StartedAt
        }, JobDedupPolicy.ReuseOpenElseRetire, cancellationToken);

    internal static ProductApprovalReconciliationJobPayload NewCheck(Guid productId, Guid profileId, string payloadHash, DateTimeOffset now, string? externalOperationId, IReadOnlyList<Guid>? notSentVariantIds) =>
        new(Guid.CreateVersion7(), productId, profileId, payloadHash, now, now.AddDays(7), externalOperationId, notSentVariantIds is { Count: > 0 } ? notSentVariantIds : null);

    // The operation a check reads the update's answer by: Hepsiburada's product update trackingId, not the dispatch time upload
    // that ran after it.
    internal static string? OperationIdOf(ProductUpdateJobPayload payload) =>
        payload.ProductOperationId ?? (payload.ExternalOperationId?.StartsWith(HepsiburadaHttpClient.ShippingInfoUploadPrefix, StringComparison.Ordinal) == true ? null : payload.ExternalOperationId);

    // The listing rows that wait for the marketplace's answer about a send. A card can hold one while its own status names something
    // else (a sibling refused, live, or sent again), so the pass looks at the rows as well as at the card.
    internal static readonly string[] WaitingRowStatuses = ["APPROVAL_PENDING", "CREATE_ACCEPTED", ImportAccepted, ProductBatchResultPolicy.ResultUnknownStatus];

    // The card statuses a create or update job writes once the marketplace has the send, and moves on itself. Left behind only by a
    // job that ended without its answer (dead, or stopped by hand): then the state is read like any other.
    internal static readonly string[] SentCardStatuses =
    [
        "BATCH_SUBMITTED", "BATCH_IN_PROGRESS", "IMPORT_SUBMITTED", "IMPORT_IN_PROGRESS", "SHOPIFY_SUBMITTED", "SHOPIFY_IN_PROGRESS",
        "UPDATE_SUBMITTED", "UPDATE_UNAPPROVED_SUBMITTED", "UPDATE_CONTENT_SUBMITTED", "UPDATE_VARIANTS_SUBMITTED", "UPDATE_DELIVERY_SUBMITTED", "UPDATE_IN_PROGRESS"
    ];

    // The card statuses beside which a variant of the card can still wait. A card left for a person (MANUAL_REVIEW, BLOCKED), queued,
    // or being archived is not reopened by a variant of it.
    private static readonly string[] SettledCardStatuses =
        ["LIVE", "PARTIAL_LIVE", "UNKNOWN", "PARTIAL_FAILURE", "PARTIAL_REJECTED", "REJECTED", "CREATE_REJECTED", "UPDATE_REJECTED", "UPDATE_PARTIAL_FAILURE"];

    internal const string ImportAccepted = "IMPORT_ACCEPTED";
    private static readonly string[] WaitingCardStatuses = [.. ProductListingHealth.WaitingStatuses, ImportAccepted];

    // Hepsiburada's check reads the send's trackingId. A send never checked is asked by it this long (the check's own window); after
    // that, or once a check of the send ended, the merchant's listing read answers for the variant.
    private static readonly TimeSpan OperationAnswerWindow = TimeSpan.FromDays(7);
    // A send whose job is gone (retention) has no time left to compare with: a listing read of the last two nights counts.
    private static readonly TimeSpan RecentListingRead = TimeSpan.FromDays(2);

    // Every card that waits for the marketplace with neither a send nor a check still open is given an end (the scheduler's policy
    // pass, every five minutes and at startup): its missing check is queued (a read of the marketplace; nothing is sent), or, on
    // Hepsiburada, what the listing reads already said of its variants is written (no call at all). A card imported from the
    // marketplace's unapproved list has no send behind it: the catalog reads own its state (ImportedApprovalStates); one the
    // panel updated since is followed like the panel's own, by one check per send. Live 10-22 Dec 2026: 15 imported RYP003T sizes
    // on Hepsiburada, updated four times with the same payload, stood at IMPORT_ACCEPTED while every nightly read listed them.
    // Returns how many checks were queued.
    internal static async Task<int> QueueMissingAsync(AppDbContext db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        string[] cardStatuses = [.. WaitingCardStatuses, .. SentCardStatuses];
        var rowStatuses = WaitingRowStatuses;
        var settledCardStatuses = SettledCardStatuses;
        var waiting = await (from profile in db.ChannelListingProfiles.AcrossTenants("ChannelListingProfile@ApprovalCheckQueue.QueueMissingAsync").AsNoTracking()
                             join connection in db.PlatformConnections.AsNoTracking() on new { profile.TenantId, Id = profile.ConnectionId } equals new { connection.TenantId, connection.Id }
                             where (cardStatuses.Contains(profile.ActualStatus) || settledCardStatuses.Contains(profile.ActualStatus)
                                     && db.ChannelListingVariants.Any(row => row.TenantId == profile.TenantId && row.ProfileId == profile.Id && rowStatuses.Contains(row.ActualStatus)))
                                 && (connection.Status == ConnectionStatus.Active || connection.Status == ConnectionStatus.Verified)
                             orderby profile.Id
                             select new WaitingCard(profile.TenantId, profile.ConnectionId, profile.ProductId, profile.Id, profile.ActualStatus,
                                 profile.Source == ChannelListingProfileSource.MarketplaceImport, connection.PlatformCode)).ToListAsync(cancellationToken);
        var queued = 0;
        try
        {
            foreach (var card in waiting)
            {
                using var part = db.ServeTenant(card.TenantId);
                try
                {
                    if (await SettleOrMissingCheckAsync(db, card, now, cancellationToken) is { } check
                        && (await EnqueueAsync(db, card.TenantId, card.ConnectionId, check, $"approval-follow-up:{card.ProfileId:N}", cancellationToken)).Created) queued++;
                    await db.SaveChangesAsync(cancellationToken);
                }
                // The card was sent or judged meanwhile: that write stands, the next pass looks again.
                catch (DbUpdateConcurrencyException) { db.ChangeTracker.Clear(); }
            }
        }
        finally { db.ChangeTracker.Clear(); }
        return queued;
    }

    private sealed record WaitingCard(Guid TenantId, Guid ConnectionId, Guid ProductId, Guid ProfileId, string Status, bool Imported, string PlatformCode);

    private sealed record CardJob(Guid Id, string JobType, JobStatus Status, DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt, string JobDedupKey)
    {
        public bool IsSend => JobType is MarketplaceJobTypes.ProductCreate or MarketplaceJobTypes.ProductUpdate;
        // "product-update:{connection}:{product}:{payload hash}", with ":retired:{id}" behind it once a later job took the key.
        public string? PayloadHash => JobDedupKey.Split(':') is { Length: > 3 } parts ? parts[3] : null;
    }

    private sealed record CardRow(ChannelListingVariant Listing, MarketplaceListingState? State)
    {
        public string? PayloadHash => State?.PayloadHash;
        public bool Waits => WaitingRowStatuses.Contains(Listing.ActualStatus);
    }

    // What the card lacks: null while a send or a check is open, for a day after a check made since the last send, and when the
    // listing reads settled it or are the ones to answer; otherwise the check of the send its waiting variants carry (its payload
    // hash, the variants it left out, its operation id).
    private static async Task<ProductApprovalReconciliationJobPayload?> SettleOrMissingCheckAsync(AppDbContext db, WaitingCard card, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var (create, update, archive) = ($"product-create:{card.ConnectionId:N}:{card.ProductId:N}:", $"product-update:{card.ConnectionId:N}:{card.ProductId:N}:", $"product-archive:{card.ConnectionId:N}:{card.ProductId:N}:");
        var approval = KeyPrefix(card.ConnectionId, card.ProfileId);
        var jobs = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == card.TenantId && x.ConnectionId == card.ConnectionId
                && (x.JobType == MarketplaceJobTypes.ProductCreate && x.JobDedupKey.StartsWith(create) || x.JobType == MarketplaceJobTypes.ProductUpdate && x.JobDedupKey.StartsWith(update)
                    || x.JobType == MarketplaceJobTypes.ProductArchive && x.JobDedupKey.StartsWith(archive) || x.JobType == MarketplaceJobTypes.ProductApprovalReconcile && x.JobDedupKey.StartsWith(approval)))
            .OrderByDescending(x => x.CreatedAt)
            .Select(x => new CardJob(x.Id, x.JobType, x.Status, x.CreatedAt, x.CompletedAt, x.JobDedupKey))
            .ToListAsync(cancellationToken);
        if (jobs.Any(x => x.Status is JobStatus.Pending or JobStatus.Leased or JobStatus.RetryScheduled)) return null;
        var sends = jobs.Where(x => x.IsSend).ToList();
        var lastCheck = jobs.FirstOrDefault(x => x.JobType == MarketplaceJobTypes.ProductApprovalReconcile);
        bool CheckedSince(CardJob send) => lastCheck is not null && lastCheck.CreatedAt >= send.CreatedAt;

        var rows = await (from listing in db.ChannelListingVariants
                          where listing.TenantId == card.TenantId && listing.ProfileId == card.ProfileId
                          join state in db.MarketplaceListingStates.Where(x => x.TenantId == card.TenantId && x.ConnectionId == card.ConnectionId) on listing.VariantId equals state.VariantId into states
                          from state in states.DefaultIfEmpty()
                          select new CardRow(listing, state)).ToListAsync(cancellationToken);
        var open = rows.Where(row => row.Waits).ToList();
        if (OwnCreatedListingLinks.Supports(card.PlatformCode) && !SentCardStatuses.Contains(card.Status))
        {
            open = await SettleByListingReadsAsync(db, card, rows, open, sends, CheckedSince, now, cancellationToken);
            if (open.Count == 0) return null;
        }

        CardJob? send;
        if (SentCardStatuses.Contains(card.Status))
        {
            // Only the card's own newest send, ended, whose payload its variants carry: a card another card's update carries has none.
            send = sends.FirstOrDefault();
            if (send is null || !rows.Any(row => row.PayloadHash == send.PayloadHash)) return null;
        }
        else
        {
            send = sends.FirstOrDefault(x => open.Any(row => row.PayloadHash == x.PayloadHash));
            if (send is null && open.All(row => row.PayloadHash is null)) send = sends.FirstOrDefault();
        }
        if (card.Imported && (send is null || CheckedSince(send))) return null;
        if (lastCheck is not null && now - lastCheck.CreatedAt < FollowUpSpacing && (send is null || CheckedSince(send))) return null;

        var sent = send is null ? null : ReadSend(await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == card.TenantId && x.Id == send.Id).Select(x => x.PayloadJson).SingleOrDefaultAsync(cancellationToken));
        if (sent is { PayloadHash.Length: > 0 })
        {
            // A variant another send carries is not this check's to judge (it would end the check as superseded).
            var ofAnotherSend = rows.Where(row => row.PayloadHash is { } hash && hash != sent.PayloadHash && row.State!.ActualStatus != ListingSaleStatePolicy.Live);
            Guid[] notSent = [.. (sent.NotSentVariantIds ?? []).Union(ofAnotherSend.Select(row => row.Listing.VariantId))];
            return NewCheck(card.ProductId, card.ProfileId, sent.PayloadHash, now, OperationIdOf(sent), notSent);
        }
        // The send's job is gone (retention): its hash is still on the card's listing states, when they agree on one.
        var hashes = (open.Count > 0 ? open : rows).Select(row => row.PayloadHash).Where(hash => !string.IsNullOrEmpty(hash)).Distinct(StringComparer.Ordinal).Take(2).ToList();
        return hashes is [{ } only] ? NewCheck(card.ProductId, card.ProfileId, only, now, null, null) : null;
    }

    // Hepsiburada's accepted variants whose link a listing read has judged since their send: listed among the merchant's listings
    // under the link's own code (a healthy link with a sale state read after the send), the variant is live; a link found
    // nowhere (missed by the scan and by the single-code lookup) or removed by the owner, its state is unknown and the card reads
    // "Bulunamadı" by its links. Neither yet: the next nightly listing verification answers. A variant without a link, or one
    // Hepsiburada itself said is in review (APPROVAL_PENDING), is left to the check. Returns the rows still open for a check.
    // No price is recorded here (CreatedOfferPrices): this pass reads no listing, only the link's health and sale state, which name no
    // price. The listing verification that shows the variant at its create's price records it, before this pass or after it.
    private static async Task<List<CardRow>> SettleByListingReadsAsync(AppDbContext db, WaitingCard card, List<CardRow> rows, List<CardRow> open, List<CardJob> sends,
        Func<CardJob, bool> checkedSince, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var variantIds = open.Select(row => row.Listing.VariantId).ToArray();
        var links = await db.MarketplaceVariantLinks.AsNoTracking()
            .Where(x => x.TenantId == card.TenantId && x.ConnectionId == card.ConnectionId && variantIds.Contains(x.VariantId))
            .ToDictionaryAsync(x => x.VariantId, cancellationToken);
        var left = new List<CardRow>();
        var changed = false;
        foreach (var row in open)
        {
            var send = sends.FirstOrDefault(x => x.PayloadHash == row.PayloadHash);
            var sentAt = send is null ? now - RecentListingRead : send.CompletedAt ?? send.CreatedAt;
            if (row.Listing.ActualStatus is not (ImportAccepted or "CREATE_ACCEPTED") || !links.TryGetValue(row.Listing.VariantId, out var link)
                || send is not null && !checkedSince(send) && now - sentAt < OperationAnswerWindow)
            {
                left.Add(row);
                continue;
            }
            var next = MarketplaceVariantLinkHealth.IsBroken(link.HealthStatus) || link.HealthStatus == MarketplaceVariantLinkHealth.Unlinked ? ImportedListingProfiles.UnknownState
                : link.HealthStatus is null && link.SaleStateReadAt > sentAt ? ListingSaleStatePolicy.Live
                : null;
            if (next is null) continue;
            row.Listing.ActualStatus = next;
            row.Listing.RejectionCode = null;
            if (row.State is { } state)
            {
                state.ActualStatus = ListingSaleStatePolicy.AfterUpdate(state.ActualStatus, next);
                state.LastRejectionCode = null;
                state.BumpVersion();
            }
            changed = true;
        }
        // The card's own status follows once none of its variants waits; one that names a refusal or a failure keeps it.
        var cardNext = WaitingCardStatuses.Contains(card.Status) && !rows.Any(row => row.Waits) ? SettledCardStatus([.. rows.Select(row => row.Listing.ActualStatus)]) : null;
        if (!changed && cardNext is null) return left;
        var profile = await db.ChannelListingProfiles.SingleAsync(x => x.TenantId == card.TenantId && x.Id == card.ProfileId, cancellationToken);
        if (cardNext is not null && profile.ActualStatus == card.Status)
        {
            profile.ActualStatus = cardNext;
            profile.LastRejectionCode = rows.Select(row => row.Listing.RejectionCode).FirstOrDefault(code => !string.IsNullOrWhiteSpace(code));
        }
        // Always moved on, so a send that took the card meanwhile makes this save give way.
        profile.BumpVersion();
        return left;
    }

    // The card's status over variants none of which waits; null when they say nothing this pass can sum up.
    internal static string? SettledCardStatus(IReadOnlyCollection<string> rowStatuses)
    {
        if (rowStatuses.Count == 0) return null;
        var refused = rowStatuses.Count(status => status is "REJECTED" or "CREATE_REJECTED" or "UPDATE_REJECTED");
        if (rowStatuses.Contains("MANUAL_REVIEW")) return "MANUAL_REVIEW";
        if (refused > 0) return refused == rowStatuses.Count ? "REJECTED" : "PARTIAL_REJECTED";
        if (rowStatuses.Any(status => status is not (ListingSaleStatePolicy.Live or ImportedListingProfiles.UnknownState))) return null;
        return rowStatuses.Contains(ListingSaleStatePolicy.Live) ? ListingSaleStatePolicy.Live : ImportedListingProfiles.UnknownState;
    }

    // A create's payload has the fields read here under the same names as an update's.
    private static ProductUpdateJobPayload? ReadSend(string? payloadJson)
    {
        try { return string.IsNullOrWhiteSpace(payloadJson) ? null : JsonSerializer.Deserialize<ProductUpdateJobPayload>(payloadJson); }
        catch (JsonException) { return null; }
    }

    private static string KeyPrefix(Guid connectionId, Guid profileId) => $"product-approval:{connectionId:N}:{profileId:N}:";
}
