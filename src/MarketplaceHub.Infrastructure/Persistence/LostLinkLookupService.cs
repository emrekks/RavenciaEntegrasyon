using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// "Eşleştirmeyi Dene" (owner, 25 Dec 2026): a product's links the marketplace no longer knows (NOT_FOUND / REJECTED) are asked about
// once more, now, by the nightly run's own lookup (LISTING_LOOKUP, ListingVerificationService.RunListingLookups): by the code the link
// holds, never by a copy listing. A code the marketplace holds is healthy again, any other answer leaves the link as it was. Only a
// read, and never more often than the lookups' own spacing: a code asked within LookupSpacing (the night included) is not asked again.
public sealed class LostLinkLookupService(AppDbContext db, TimeProvider timeProvider) : ILostLinkLookupService
{
    public async Task<ServiceResult<PriceStockLostLinksLookupView>> RequestAsync(Guid tenantId, Guid connectionId, IReadOnlyList<Guid> variantIds,
        string correlationId, CancellationToken cancellationToken)
    {
        var ids = (variantIds ?? []).Where(id => id != Guid.Empty).Distinct().Order().ToArray();
        if (ids.Length == 0) return Fail("VARIANTS_REQUIRED", "En az bir varyant seçin.", 422);
        if (ids.Length > ListingVerificationPolicy.MaxLookupsPerRun)
            return Fail("TOO_MANY_VARIANTS", $"Bir seferde en çok {ListingVerificationPolicy.MaxLookupsPerRun} varyant aranabilir.", 422);
        var connection = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId && x.Status != "DELETED")
            .Select(x => new { x.PlatformCode, x.Status, x.DisplayName }).SingleOrDefaultAsync(cancellationToken);
        if (connection is null || !ListingVerificationPolicy.Supports(connection.PlatformCode)) return Fail("CONNECTION_NOT_FOUND", "Pazaryeri bağlantısı bulunamadı.", 404);
        if (connection.Status is not ("ACTIVE" or "VERIFIED"))
            return Fail("ACTIVE_CONNECTION_REQUIRED", $"{connection.DisplayName} bağlantısı etkin değil; pazaryerine sorulamadı.", 409);

        var dedup = $"listing-lookup:{connectionId:N}:panel:{TextValues.Sha256Hex(string.Join('|', ids))}";
        var open = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.JobType == MarketplaceJobTypes.ListingLookup && x.JobDedupKey == dedup
                && (x.Status == JobStatus.Pending || x.Status == JobStatus.Leased || x.Status == JobStatus.RetryScheduled))
            .Select(x => (Guid?)x.Id).FirstOrDefaultAsync(cancellationToken);
        if (open is { } running) return Ok(new(running, ids.Length, 0, 0, null));

        var now = timeProvider.GetUtcNow();
        var broken = await new ListingVerificationRules(db).JudgeableVariantLinks(tenantId, connectionId).AsNoTracking()
            .Where(x => ids.Contains(x.VariantId) && (x.HealthStatus == MarketplaceVariantLinkHealth.NotFound || x.HealthStatus == MarketplaceVariantLinkHealth.Rejected))
            .Select(x => new { x.VariantId, x.LastLookupAt }).ToListAsync(cancellationToken);
        var due = broken.Where(x => ListingVerificationPolicy.LookupDue(x.LastLookupAt, now)).Select(x => x.VariantId).ToList();
        var recent = broken.Count - due.Count;
        var nextAt = recent == 0 ? null : broken.Where(x => !ListingVerificationPolicy.LookupDue(x.LastLookupAt, now)).Min(x => x.LastLookupAt) + ListingVerificationPolicy.LookupSpacing;
        if (due.Count == 0) return Ok(new(null, 0, recent, ids.Length - broken.Count, nextAt));

        var payload = new ListingVerificationService.ListingLookupJobPayload(connectionId, due, ListingVerificationService.ListingLookupPanelSource);
        try
        {
            var enqueued = await JobEnqueuer.EnqueueAsync(db, new IntegrationJobRequest(tenantId, connectionId, MarketplaceJobTypes.ListingLookup, JsonSerializer.Serialize(payload), dedup, correlationId, now)
            {
                Priority = JobPriorityPolicy.For(MarketplaceJobTypes.ListingLookup, userInitiated: true),
                TriggerType = "user",
                CreatedAt = now
            }, JobDedupPolicy.ReuseOpenElseRetire, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return Ok(new(enqueued.JobId, due.Count, recent, ids.Length - broken.Count, nextAt));
        }
        catch (DbUpdateException)
        {
            // The same press at the same moment queued it first.
            db.ChangeTracker.Clear(); db.ForgetGivenModelFields();
            return Fail("LOST_LINKS_CHANGED", "Bu varyantlar için az önce bir arama başlatıldı; biraz sonra yeniden deneyin.", 409);
        }
    }

    // The job's own sentence, shown as the result of the press.
    internal static string Summary(int found, int notFound, int unknown)
    {
        if (found + notFound + unknown == 0) return "Aranacak varyant kalmadı; durumları bu arada değişti.";
        var parts = new List<string> { $"{TurkishNumber.Count(found)} varyant bulundu", $"{TurkishNumber.Count(notFound)} varyant bulunamadı" };
        if (unknown > 0) parts.Add($"{TurkishNumber.Count(unknown)} varyant için net yanıt gelmedi");
        return $"Eşleştirme denendi: {string.Join(", ", parts)}.";
    }

    private static ServiceResult<PriceStockLostLinksLookupView> Ok(PriceStockLostLinksLookupView view) => ServiceResult<PriceStockLostLinksLookupView>.Ok(view);

    private static ServiceResult<PriceStockLostLinksLookupView> Fail(string code, string message, int status) => ServiceResult<PriceStockLostLinksLookupView>.Fail(code, message, status);
}
