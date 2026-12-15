using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// Ürün etiketleri (15 Dec 2026): the tenant's tags and their links to models. A tag's name is unique per tenant by its key;
// a link is one model and one tag (the key), and goes with either: a model without cards is deleted by the delete paths
// (ProductModelLinks.DeleteCardlessModelsAsync, a reset of Ürünler), a tag by Etiketleri Yönet. Both go with their tenant.
internal static class ProductTagConfiguration
{
    public static void ConfigureProductTags(this ModelBuilder builder)
    {
        builder.Entity<ProductTag>(entity =>
        {
            entity.ToTable("product_tags", "catalog"); entity.HasKey(x => x.Id); entity.HasAlternateKey(x => new { x.TenantId, x.Id });
            entity.Property(x => x.Name).HasMaxLength(80); entity.Property(x => x.NameKey).HasMaxLength(160);
            entity.HasIndex(x => new { x.TenantId, x.NameKey }).IsUnique();
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<ProductModelTag>(entity =>
        {
            entity.ToTable("product_model_tags", "catalog"); entity.HasKey(x => new { x.TenantId, x.ModelId, x.TagId });
            // The tag filter and the counts read the links by tag.
            entity.HasIndex(x => new { x.TenantId, x.TagId, x.ModelId });
            entity.HasOne<ProductModel>().WithMany().HasForeignKey(x => new { x.TenantId, x.ModelId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<ProductTag>().WithMany().HasForeignKey(x => new { x.TenantId, x.TagId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
        });
    }
}
