using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The dashboard schema's projections (AppDbContext.OnModelCreating).
internal static class DashboardModelConfiguration
{
    public static void ConfigureDashboardModels(this ModelBuilder builder)
    {
        builder.Entity<DashboardSnapshot>(entity =>
        {
            entity.ToTable("snapshot", "dashboard"); entity.HasKey(x => x.TenantId);
            entity.Property(x => x.PendingByPlatformJson).HasColumnType("jsonb");
            entity.Property(x => x.RecentJobCount).HasDefaultValue(0);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
    }
}
