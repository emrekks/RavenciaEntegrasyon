using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// B13-3: the candidates of an hourly cycle the read has no row of (NO_ROW) because the panel has no listing of them on the
// connection: nothing was there to read, so they are "ilanı yok" and not "okunamadı". A linked one stays unread, and so does
// one an ambiguous listing of the read could be (RelatedVariantIds). Counts and texts only: neither is sent hourly, and both
// are weighed alike when the open-differences record closes (HourlyReconcilePolicy.Unread).
internal static class HourlyNotListed
{
    internal const string Note = "Bu mağazada bağlı ilanı yok.";

    internal static async Task<HashSet<Guid>> UnlinkedAsync(AppDbContext db, FullStockReconcileRun run, Guid comparisonId, NightlyDiffSelection selection, CancellationToken cancellationToken)
    {
        var unlinked = selection.Choices.Where(choice => choice.Kind == NightlyReadKinds.NoRow).Select(choice => choice.VariantId).ToHashSet();
        if (unlinked.Count == 0) return unlinked;
        var ids = unlinked.ToArray();
        unlinked.ExceptWith(await db.MarketplaceVariantLinks.AsNoTracking()
            .Where(x => x.TenantId == run.TenantId && x.ConnectionId == run.ConnectionId && ids.Contains(x.VariantId)).Select(x => x.VariantId).ToListAsync(cancellationToken));
        if (unlinked.Count == 0) return unlinked;
        var related = await db.MarketplaceComparisonRows.AsNoTracking()
            .Where(x => x.TenantId == run.TenantId && x.RunId == comparisonId && x.RelatedVariantIds != null).Select(x => x.RelatedVariantIds!).ToListAsync(cancellationToken);
        unlinked.ExceptWith(related.SelectMany(text => text.Split(',', StringSplitOptions.RemoveEmptyEntries)).Select(Guid.Parse));
        return unlinked;
    }
}
