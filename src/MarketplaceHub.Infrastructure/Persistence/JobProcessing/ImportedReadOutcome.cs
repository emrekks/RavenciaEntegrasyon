using MarketplaceHub.Application;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// What a run's read list says about a listing it wrote: new, or an update of a card the panel had.
internal static class ImportedReadOutcome
{
    // alreadyLinked is known only in the runs that read the panel's links beforehand (new only, existing only). A run that updates
    // existing products without it tells by the link itself: one added in this unit of work is a new listing, one that was there is not.
    public static string Of(AppDbContext db, Guid connectionId, RemoteCatalogProduct snapshot, bool changed, bool alreadyLinked, bool updatesExisting)
    {
        if (!changed) return JobReadOutcomes.Unchanged;
        if (alreadyLinked) return JobReadOutcomes.Updated;
        var externalId = CatalogAttributeService.Short(snapshot.ExternalProductId, 256);
        return updatesExisting && db.MarketplaceProductLinks.Local.Any(link => link.ConnectionId == connectionId && link.ExternalId == externalId && db.Entry(link).State != EntityState.Added)
            ? JobReadOutcomes.Updated : JobReadOutcomes.New;
    }
}
