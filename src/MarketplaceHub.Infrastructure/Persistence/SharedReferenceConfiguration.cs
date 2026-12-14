using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// ARC-010 phase 1: the shared reference store's two tables (SharedReferenceModels). No tenant, no connection, no foreign key
// to a tenant table; a list's entries go with the list. Only the keys are indexed: the brand search indexes of
// reference_items come with the readers (phase 3), after an EXPLAIN of the search on this table.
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
        });
    }
}
