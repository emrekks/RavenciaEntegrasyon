using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// ARC-010 phase 1: the shared reference store's two tables (SharedReferenceModels). No tenant, no connection, no foreign key
// to a tenant table; a list's entries go with the list. Besides the keys, the brand search indexes of reference_items
// come with the readers (phase 3, migration AddSharedReferenceBrandSearchIndexes).
internal static class SharedReferenceConfiguration
{
    public static void ConfigureSharedReferenceModels(this ModelBuilder builder)
    {
        builder.Entity<SharedReferenceList>(entity =>
        {
            entity.ToTable("shared_reference_lists", "integration"); entity.HasKey(x => x.Id);
            entity.Property(x => x.PlatformCode).HasMaxLength(64); entity.Property(x => x.Environment).HasMaxLength(24);
            entity.Property(x => x.Region).HasMaxLength(16); entity.Property(x => x.ResourceType).HasMaxLength(64);
            entity.Property(x => x.ScopeExternalId).HasMaxLength(512); entity.Property(x => x.ContentHash).HasMaxLength(128);
            entity.HasIndex(x => new { x.PlatformCode, x.Environment, x.Region, x.ResourceType, x.ScopeExternalId }, "IX_shared_reference_lists_key").IsUnique();
        });
        builder.Entity<SharedReferenceItem>(entity =>
        {
            entity.ToTable("shared_reference_items", "integration"); entity.HasKey(x => new { x.ListId, x.ExternalId });
            entity.Property(x => x.ExternalId).HasMaxLength(256); entity.Property(x => x.NormalizedName).HasMaxLength(320);
            entity.Property(x => x.Path).HasMaxLength(1024); entity.Property(x => x.PayloadHash).HasMaxLength(128);
            entity.HasOne<SharedReferenceList>().WithMany().HasForeignKey(x => x.ListId).OnDelete(DeleteBehavior.Cascade);
            // The brand picker's two search indexes (phase 3, BrandReferenceReader.cs), as on reference_items: a name prefix in
            // byte order within one list, and a name fragment through trigrams (narrowed to the list by the key). Not partial: an entry
            // has no kind of its own (its list has), and the other kinds add ~120k short names.
            entity.HasIndex(x => new { x.ListId, x.NormalizedName }, "IX_shared_reference_items_name_prefix").UseCollation(null!, "C");
            entity.HasIndex(x => x.NormalizedName, "IX_shared_reference_items_name_trigram").HasMethod("gin").HasOperators("gin_trgm_ops");
        });
    }
}
