using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace MarketplaceHub.Infrastructure.Persistence;

// KATALOG-14 D5 step C: the desi is the model's; the variants' old "Desi" column is still mapped (EffectiveCatalog reads it
// while a model holds no desi) but no save writes it. A new variant's desi (what it brings to its model, read by
// ProductModelLinks.Capture before this point) is left out of its INSERT (NULL) and put back in memory after the save.
// The cards' model-field columns are not mapped at all, so nothing is held for them.
internal static class ModelFieldCopyHold
{
    internal sealed record Held(List<(EntityEntry Entry, object? Value)> Restore);

    public static Held Before(AppDbContext db)
    {
        var restore = new List<(EntityEntry, object?)>();
        foreach (var entry in db.ChangeTracker.Entries<ProductVariant>().Where(x => x.State == EntityState.Added))
        {
            var property = entry.Property(nameof(ProductVariant.Desi));
            if (property.CurrentValue is null) continue;
            restore.Add((entry, property.CurrentValue));
            property.CurrentValue = null;
        }
        return new Held(restore);
    }

    // After the save (or its failure): the new rows' given desi back in memory, never marked as a change.
    public static void After(Held? held)
    {
        if (held is null) return;
        foreach (var (entry, value) in held.Restore)
        {
            var property = entry.Property(nameof(ProductVariant.Desi));
            property.CurrentValue = value;
            if (entry.State is EntityState.Added or EntityState.Detached) continue;
            property.OriginalValue = value;
            property.IsModified = false;
        }
    }
}
