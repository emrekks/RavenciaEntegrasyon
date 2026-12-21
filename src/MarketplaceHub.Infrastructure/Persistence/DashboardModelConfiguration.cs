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
        builder.Entity<DashboardRevenueDaily>(entity =>
        {
            entity.ToTable("revenue_daily", "dashboard"); entity.HasKey(x => new { x.TenantId, x.Day, x.PlatformName, x.Currency });
            entity.Property(x => x.Day).HasColumnType("date"); entity.Property(x => x.PlatformName).HasMaxLength(160); entity.Property(x => x.Currency).HasMaxLength(3);
            entity.HasIndex(x => new { x.TenantId, x.Day });
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<DashboardLowStockProjection>(entity =>
        {
            entity.ToTable("low_stock", "dashboard"); entity.HasKey(x => new { x.TenantId, x.ProductId });
            entity.Property(x => x.Title).HasMaxLength(512); entity.Property(x => x.PrimaryImageUrl).HasMaxLength(1024);
            entity.HasIndex(x => new { x.TenantId, x.TotalStock });
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<DashboardSyncStatusProjection>(entity =>
        {
            entity.ToTable("sync_status", "dashboard"); entity.HasKey(x => new { x.TenantId, x.ResourceType });
            entity.Property(x => x.ResourceType).HasMaxLength(48); entity.Property(x => x.DisplayName).HasMaxLength(96);
            entity.Property(x => x.Kind).HasMaxLength(32); entity.Property(x => x.Status).HasMaxLength(32);
            entity.Property(x => x.LastErrorCode).HasMaxLength(128); entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
    }
}
