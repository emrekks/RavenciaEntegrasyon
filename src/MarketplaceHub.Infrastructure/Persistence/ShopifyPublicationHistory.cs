using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Adapters.Shopify;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// What the panel's own sends say about a Shopify product's Online Store publication. A product the owner hid stays hidden
// (L05-5), so a product already in Shopify is published only when the panel itself left its publication half done; and a
// status check calls a product hidden only when no send can still be on its way to the store's answers. Read from the jobs,
// which every worker sees; a sent product create is never purged (JobRetentionService.EffectGuardJobTypes).
internal static class ShopifyPublicationHistory
{
    // Shopify may answer from before a publication for a while.
    internal static readonly TimeSpan SettleTime = TimeSpan.FromMinutes(10);

    // The payload to send, marked to finish the publication when the product's last stopped one was never finished. Only
    // Shopify's productSet names a handle; another marketplace's payload comes back as it is, without a read.
    internal static async Task<string> WithUnfinishedPublicationAsync(AppDbContext db, Guid tenantId, Guid connectionId, string payloadJson, CancellationToken cancellationToken) =>
        await UnfinishedAsync(db, tenantId, connectionId, payloadJson, cancellationToken)
            ? ShopifyHttpClient.MarkPublishOnly(payloadJson, ShopifyHttpClient.FinishPublicationKey)
            : payloadJson;

    // Whether a send of this product (its handle: every colour card of the family) stopped at the publication and nothing
    // finished it since: no send Shopify accepted, and no check of its card that found the product visible.
    private static async Task<bool> UnfinishedAsync(AppDbContext db, Guid tenantId, Guid connectionId, string payloadJson, CancellationToken cancellationToken)
    {
        if (Handle(payloadJson) is not { } handle) return false;
        var stopped = (await ShopifyPublishOnlyFailure.StoppedAttempts(db, tenantId)
                .Join(Creates(db, tenantId, connectionId), attempt => attempt.JobId, job => job.Id, (attempt, job) => new { At = attempt.CompletedAt ?? attempt.StartedAt, job.PayloadJson })
                .ToListAsync(cancellationToken))
            .Select(x => (x.At, Send: ShopifyFamilySend.Read(x.PayloadJson)))
            .Where(x => x.Send is not null && Handle(x.Send.PayloadJson) == handle)
            .ToList();
        if (stopped.Count == 0) return false;
        var since = stopped.Max(x => x.At);
        if ((await AcceptedSinceAsync(db, tenantId, connectionId, since, cancellationToken)).Any(send => Handle(send.PayloadJson) == handle)) return false;
        var checks = stopped.Select(x => $"product-approval:{connectionId:N}:{x.Send!.ProfileId:N}:").Distinct(StringComparer.Ordinal).ToList();
        var visible = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.JobType == MarketplaceJobTypes.ProductApprovalReconcile
                && x.Status == JobStatus.Succeeded && x.CompletedAt > since && x.LastErrorCode != ProductApprovalReconciler.ShopifyHiddenCode)
            .Select(x => x.JobDedupKey)
            .ToListAsync(cancellationToken);
        return !visible.Any(key => checks.Any(prefix => key.StartsWith(prefix, StringComparison.Ordinal)));
    }

    // Whether a send that carried one of these SKUs was accepted within SettleTime.
    internal static async Task<bool> SentLatelyAsync(AppDbContext db, Guid tenantId, Guid connectionId, IReadOnlyCollection<string> skus, DateTimeOffset now, CancellationToken cancellationToken) =>
        (await AcceptedSinceAsync(db, tenantId, connectionId, now - SettleTime, cancellationToken))
            .Any(send => ShopifyHttpClient.DecodeCompletedLines(send.ExternalOperationId)?.Any(line => skus.Contains(line.ExternalKey, StringComparer.OrdinalIgnoreCase)) != false);

    private static IQueryable<IntegrationJob> Creates(AppDbContext db, Guid tenantId, Guid connectionId) =>
        db.IntegrationJobs.AsNoTracking().Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.JobType == MarketplaceJobTypes.ProductCreate);

    // The sends Shopify accepted after this time (a job that is done was done after it).
    private static async Task<List<ProductPublicationJobPayload>> AcceptedSinceAsync(AppDbContext db, Guid tenantId, Guid connectionId, DateTimeOffset since, CancellationToken cancellationToken) =>
        (await Creates(db, tenantId, connectionId).Where(x => x.CompletedAt == null || x.CompletedAt >= since).Select(x => x.PayloadJson).ToListAsync(cancellationToken))
            .Select(ShopifyFamilySend.Read).OfType<ProductPublicationJobPayload>()
            .Where(send => send.SubmittedAt > since && send.ExternalOperationId?.StartsWith("shopify-completed:", StringComparison.Ordinal) == true)
            .ToList();

    private static string? Handle(string payloadJson)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return ShopifyHttpClient.TextValue(document.RootElement, "handle");
        }
        catch (JsonException) { return null; }
    }
}
