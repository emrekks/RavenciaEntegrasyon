using System.Text.Json;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// "Eşleştirmeyi Dene" (owner, 25 Dec 2026): a product's links the marketplace no longer knows (NOT_FOUND / REJECTED, and those an
// earlier press cut: MarketplaceVariantLinkHealth.CutByLookupRule, never what the owner cut himself) are asked about
// once more, now, by the nightly run's own lookup (LISTING_LOOKUP, ListingVerificationService.RunListingLookups): by the code the link
// holds, never by a copy listing. A code the marketplace holds is healthy again, one it says it does not hold is cut as "Bağlantıyı
// Kopar" cuts it when the request asks for that (cutNotFound; LostLinkRemoval), an answer that is neither leaves the link as it was. For the marketplace only a read, with a
// spacing of its own (ManualLookupDueAt: a quarter of an hour per variant and connection, read from the presses' own jobs); the automatic lookups' stamp on the link (LastLookupAt) is neither moved nor waited for, so their six hours run on as if nobody pressed.
public sealed class LostLinkLookupService(AppDbContext db, TimeProvider timeProvider) : ILostLinkLookupService
{
    internal const string MatchKey = ":match:";

    public Task<ServiceResult<PriceStockLostLinksLookupView>> RequestAsync(Guid tenantId, Guid userId, Guid connectionId, IReadOnlyList<Guid> variantIds, bool cutNotFound,
        string correlationId, CancellationToken cancellationToken) =>
        QueueAsync(tenantId, connectionId, variantIds, ListingVerificationService.ListingLookupPanelSource, correlationId, cancellationToken, userId, cutNotFound);

    // The same press on the variants the marketplace mark counts as "eşleşmedi" (UnmatchedVariants): the job looks for them by the panel's
    // own codes and links what Ürün Eşleme's rules link. Its spacing is its own, read from its own jobs.
    public Task<ServiceResult<PriceStockLostLinksLookupView>> RequestMatchAsync(Guid tenantId, Guid userId, Guid connectionId, IReadOnlyList<Guid> variantIds,
        string correlationId, CancellationToken cancellationToken) =>
        QueueAsync(tenantId, connectionId, variantIds, ListingVerificationService.ListingLookupMatchSource, correlationId, cancellationToken, userId);

    private async Task<ServiceResult<PriceStockLostLinksLookupView>> QueueAsync(Guid tenantId, Guid connectionId, IReadOnlyList<Guid> variantIds, string source,
        string correlationId, CancellationToken cancellationToken, Guid userId, bool cutNotFound = false)
    {
        var matching = source == ListingVerificationService.ListingLookupMatchSource;
        var ids = (variantIds ?? []).Where(id => id != Guid.Empty).Distinct().Order().ToArray();
        if (ids.Length == 0) return Fail("VARIANTS_REQUIRED", "En az bir varyant seçin.", 422);
        if (ids.Length > ListingVerificationPolicy.MaxLookupsPerRun)
            return Fail("TOO_MANY_VARIANTS", $"Bir seferde en çok {ListingVerificationPolicy.MaxLookupsPerRun} varyant aranabilir.", 422);
        var connection = await db.PlatformConnections.AsNoTracking().Where(x => x.TenantId == tenantId && x.Id == connectionId && x.Status != ConnectionStatus.Deleted)
            .Select(x => new { x.PlatformCode, x.Status, x.DisplayName }).SingleOrDefaultAsync(cancellationToken);
        if (connection is null || !ListingVerificationPolicy.Supports(connection.PlatformCode)) return Fail("CONNECTION_NOT_FOUND", "Pazaryeri bağlantısı bulunamadı.", 404);
        if (!ConnectionStatus.IsOperational(connection.Status))
            return Fail("ACTIVE_CONNECTION_REQUIRED", $"{connection.DisplayName} bağlantısı etkin değil; pazaryerine sorulamadı.", 409);

        var now = timeProvider.GetUtcNow();
        var prefix = $"listing-lookup:{connectionId:N}{(matching ? MatchKey : ":panel:")}";
        var dedup = $"{prefix}{TextValues.Sha256Hex(string.Join('|', ids) + (cutNotFound ? "|cut" : ""))}";
        // A closed press keeps the prefix (its key is only retired); the day bounds the read, far above the spacing.
        var since = now.AddDays(-1);
        var presses = await db.IntegrationJobs.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ConnectionId == connectionId && x.JobType == MarketplaceJobTypes.ListingLookup
                && x.JobDedupKey.StartsWith(prefix) && x.CreatedAt > since)
            .Select(x => new { x.Id, x.JobDedupKey, x.Status, x.CreatedAt, x.CompletedAt, x.PayloadJson })
            .ToListAsync(cancellationToken);
        static bool Open(JobStatus status) => status is JobStatus.Pending or JobStatus.Leased or JobStatus.RetryScheduled;
        if (presses.FirstOrDefault(x => x.JobDedupKey == dedup && Open(x.Status)) is { } running)
            return Ok(new(running.Id, ids.Length, 0, 0, running.CreatedAt + ListingVerificationPolicy.ManualLookupSpacing));

        var broken = matching ? await UnmatchedVariants.Of(db, tenantId, connectionId).Where(x => ids.Contains(x.Id))
                .Select(x => new { VariantId = x.Id, LastLookupAt = (DateTimeOffset?)null }).ToListAsync(cancellationToken)
            : await new ListingVerificationRules(db).JudgeableVariantLinks(tenantId, connectionId).AsNoTracking()
            .Where(x => ids.Contains(x.VariantId) && (x.HealthStatus == MarketplaceVariantLinkHealth.NotFound || x.HealthStatus == MarketplaceVariantLinkHealth.Rejected
                || x.HealthStatus == MarketplaceVariantLinkHealth.Unlinked && x.HealthReason!.StartsWith(MarketplaceVariantLinkHealth.UnlinkedByLookupReasonPrefix)))
            .Select(x => new { x.VariantId, x.LastLookupAt }).ToListAsync(cancellationToken);
        // Variant → its last press. One still running counts as answered now.
        var pressed = new Dictionary<Guid, (DateTimeOffset RequestedAt, DateTimeOffset AnsweredAt)>();
        foreach (var press in presses.OrderBy(x => x.CreatedAt))
            foreach (var id in ListingVerificationService.AskedByThePress(press.PayloadJson, closed: !Open(press.Status)))
                pressed[id] = (press.CreatedAt, press.CompletedAt ?? now);
        var waiting = new List<DateTimeOffset>();
        var due = new List<Guid>();
        foreach (var link in broken)
        {
            var last = pressed.TryGetValue(link.VariantId, out var press) ? press : ((DateTimeOffset RequestedAt, DateTimeOffset AnsweredAt)?)null;
            if (ListingVerificationPolicy.ManualLookupDueAt(last?.RequestedAt, last?.AnsweredAt, link.LastLookupAt) is { } dueAt && dueAt > now) waiting.Add(dueAt);
            else due.Add(link.VariantId);
        }
        var recent = waiting.Count;
        DateTimeOffset? nextAt = recent > 0 ? waiting.Min() : due.Count > 0 ? now + ListingVerificationPolicy.ManualLookupSpacing : null;
        if (due.Count == 0) return Ok(new(null, 0, recent, ids.Length - broken.Count, nextAt));

        var payload = new ListingVerificationService.ListingLookupJobPayload(connectionId, due, source, AskedVariantIds: due, UserId: userId, CutNotFound: cutNotFound);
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
    internal static string Summary(int found, int notFound, int unknown, int stillCut, bool cut)
    {
        if (found + notFound + unknown + stillCut == 0) return "Aranacak varyant kalmadı; durumları bu arada değişti.";
        var parts = new List<string>();
        if (found > 0) parts.Add($"{TurkishNumber.Count(found)} varyant bulundu, bağlı.");
        if (notFound > 0) parts.Add($"{TurkishNumber.Count(notFound)} varyant bulunamadı{(cut ? notFound == 1 ? ", bağlantısı koparıldı" : ", bağlantıları koparıldı" : "")}.");
        if (stillCut > 0) parts.Add($"{TurkishNumber.Count(stillCut)} varyant yine bulunamadı, {(stillCut == 1 ? "bağlantısı" : "bağlantıları")} kopuk kaldı.");
        if (unknown > 0) parts.Add($"{TurkishNumber.Count(unknown)} varyant için net yanıt gelmedi, bağlantısı olduğu gibi kaldı.");
        return $"Eşleştirme denendi: {string.Join(" ", parts)}";
    }

    private static ServiceResult<PriceStockLostLinksLookupView> Ok(PriceStockLostLinksLookupView view) => ServiceResult<PriceStockLostLinksLookupView>.Ok(view);

    private static ServiceResult<PriceStockLostLinksLookupView> Fail(string code, string message, int status) => ServiceResult<PriceStockLostLinksLookupView>.Fail(code, message, status);
}
