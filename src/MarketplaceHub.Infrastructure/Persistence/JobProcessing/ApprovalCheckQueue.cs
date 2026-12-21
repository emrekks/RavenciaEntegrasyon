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

    // Every panel-made card that waits for approval with neither a send nor a check still open gets a check (the scheduler's
    // policy pass, every five minutes and at startup). It is a read of the marketplace: no state is written here, and nothing is
    // sent. A card imported from the marketplace's unapproved list has no send behind it: the catalog reads own its state
    // (ImportedApprovalStates). Returns how many checks were queued.
    internal static async Task<int> QueueMissingAsync(AppDbContext db, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var waitingStatuses = ProductListingHealth.WaitingStatuses;
        var waiting = await (from profile in db.ChannelListingProfiles.AcrossTenants("ChannelListingProfile@ApprovalCheckQueue.QueueMissingAsync").AsNoTracking()
                             join connection in db.PlatformConnections.AsNoTracking() on new { profile.TenantId, Id = profile.ConnectionId } equals new { connection.TenantId, connection.Id }
                             where waitingStatuses.Contains(profile.ActualStatus) && (profile.Source == null || profile.Source != ChannelListingProfileSource.MarketplaceImport)
                                 && (connection.Status == ConnectionStatus.Active || connection.Status == ConnectionStatus.Verified)
                             orderby profile.Id
                             select new WaitingCard(profile.TenantId, profile.ConnectionId, profile.ProductId, profile.Id)).ToListAsync(cancellationToken);
        var queued = 0;
        try
        {
            foreach (var card in waiting)
            {
                if (await MissingCheckAsync(db, card, now, cancellationToken) is not { } check) continue;
                if ((await EnqueueAsync(db, card.TenantId, card.ConnectionId, check, $"approval-follow-up:{card.ProfileId:N}", cancellationToken)).Created) queued++;
                await db.SaveChangesAsync(cancellationToken);
            }
        }
        finally { db.ChangeTracker.Clear(); }
        return queued;
    }

    private sealed record WaitingCard(Guid TenantId, Guid ConnectionId, Guid ProductId, Guid ProfileId);

    // The check the card lacks: that of its last send (its payload hash, the variants it left out, its operation id). Null while a
    // send or a check is open, and for a day after a check made since that send.
    private static async Task<ProductApprovalReconciliationJobPayload?> MissingCheckAsync(AppDbContext db, WaitingCard card, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var (create, update, archive) = ($"product-create:{card.ConnectionId:N}:{card.ProductId:N}:", $"product-update:{card.ConnectionId:N}:{card.ProductId:N}:", $"product-archive:{card.ConnectionId:N}:{card.ProductId:N}:");
        var approval = KeyPrefix(card.ConnectionId, card.ProfileId);
        var jobs = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == card.TenantId && x.ConnectionId == card.ConnectionId
                && (x.JobType == MarketplaceJobTypes.ProductCreate && x.JobDedupKey.StartsWith(create) || x.JobType == MarketplaceJobTypes.ProductUpdate && x.JobDedupKey.StartsWith(update)
                    || x.JobType == MarketplaceJobTypes.ProductArchive && x.JobDedupKey.StartsWith(archive) || x.JobType == MarketplaceJobTypes.ProductApprovalReconcile && x.JobDedupKey.StartsWith(approval)))
            .OrderByDescending(x => x.CreatedAt)
            .Select(x => new { x.Id, x.JobType, x.Status, x.CreatedAt })
            .ToListAsync(cancellationToken);
        if (jobs.Any(x => x.Status is JobStatus.Pending or JobStatus.Leased or JobStatus.RetryScheduled)) return null;
        var send = jobs.FirstOrDefault(x => x.JobType is MarketplaceJobTypes.ProductCreate or MarketplaceJobTypes.ProductUpdate);
        var lastCheck = jobs.FirstOrDefault(x => x.JobType == MarketplaceJobTypes.ProductApprovalReconcile);
        if (lastCheck is not null && now - lastCheck.CreatedAt < FollowUpSpacing && (send is null || lastCheck.CreatedAt >= send.CreatedAt)) return null;

        var sent = send is null ? null : ReadSend(await db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == card.TenantId && x.Id == send.Id).Select(x => x.PayloadJson).SingleOrDefaultAsync(cancellationToken));
        if (sent is { PayloadHash.Length: > 0 }) return NewCheck(card.ProductId, card.ProfileId, sent.PayloadHash, now, OperationIdOf(sent), sent.NotSentVariantIds);
        // The send's job is gone (retention): its hash is still on the card's listing states, when they agree on one.
        var hashes = await (from listing in db.ChannelListingVariants.AsNoTracking()
                            join state in db.MarketplaceListingStates.AsNoTracking() on new { listing.TenantId, listing.VariantId } equals new { state.TenantId, state.VariantId }
                            where listing.TenantId == card.TenantId && listing.ProfileId == card.ProfileId && state.ConnectionId == card.ConnectionId && state.PayloadHash != null
                            select state.PayloadHash).Distinct().Take(2).ToListAsync(cancellationToken);
        return hashes is [{ Length: > 0 } hash] ? NewCheck(card.ProductId, card.ProfileId, hash, now, null, null) : null;
    }

    // A create's payload has the fields read here under the same names as an update's.
    private static ProductUpdateJobPayload? ReadSend(string? payloadJson)
    {
        try { return string.IsNullOrWhiteSpace(payloadJson) ? null : JsonSerializer.Deserialize<ProductUpdateJobPayload>(payloadJson); }
        catch (JsonException) { return null; }
    }

    private static string KeyPrefix(Guid connectionId, Guid profileId) => $"product-approval:{connectionId:N}:{profileId:N}:";
}
