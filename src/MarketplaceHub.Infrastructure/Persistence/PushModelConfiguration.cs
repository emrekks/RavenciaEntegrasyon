using MarketplaceHub.Domain;
using MarketplaceHub.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The push notification tables of schema ops (AppDbContext.OnModelCreating): phones, each user's kind switches, the notices the
// sender has claimed with their deliveries, and the tenant's APNs key.
internal static class PushModelConfiguration
{
    public static void ConfigurePushModels(this ModelBuilder builder)
    {
        builder.Entity<PushDevice>(entity =>
        {
            entity.ToTable("push_devices", "ops", table => table.HasCheckConstraint("ck_push_devices_environment", "\"Environment\" IN ('PRODUCTION','SANDBOX')"));
            entity.HasKey(x => x.Id);
            entity.Property(x => x.DeviceToken).HasMaxLength(200); entity.Property(x => x.Environment).HasMaxLength(16); entity.Property(x => x.LastErrorCode).HasMaxLength(64);
            // One owner per phone (PushDeviceStore.RegisterAsync).
            entity.HasIndex(x => new { x.DeviceToken, x.Environment }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.UserId });
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<PushKindPreference>(entity =>
        {
            entity.ToTable("push_kind_preferences", "ops"); entity.HasKey(x => new { x.TenantId, x.UserId, x.Kind });
            entity.Property(x => x.Kind).HasMaxLength(32);
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<PushClaim>(entity =>
        {
            entity.ToTable("push_claims", "ops"); entity.HasKey(x => x.NotificationId);
            entity.HasOne<PanelNotification>().WithOne().HasForeignKey<PushClaim>(x => x.NotificationId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<PushDelivery>(entity =>
        {
            entity.ToTable("push_deliveries", "ops", table => table.HasCheckConstraint("ck_push_deliveries_state", "\"State\" IN ('PENDING','SENDING','SENT','DROPPED')"));
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Kind).HasMaxLength(32); entity.Property(x => x.Body).HasMaxLength(500); entity.Property(x => x.Href).HasMaxLength(500);
            entity.Property(x => x.State).HasMaxLength(16); entity.Property(x => x.LastErrorCode).HasMaxLength(64);
            entity.HasIndex(x => new { x.NotificationId, x.DeviceId }).IsUnique();
            // The sender's queue.
            entity.HasIndex(x => x.NextAttemptAt).HasFilter("\"State\" = 'PENDING'");
            entity.HasOne<PanelNotification>().WithMany().HasForeignKey(x => x.NotificationId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<PushDevice>().WithMany().HasForeignKey(x => x.DeviceId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<PushApnsCredential>(entity =>
        {
            entity.ToTable("push_apns_credentials", "ops"); entity.HasKey(x => x.TenantId);
            entity.Property(x => x.KeyId).HasMaxLength(10); entity.Property(x => x.TeamId).HasMaxLength(10); entity.Property(x => x.ProtectedPrivateKey).HasMaxLength(4096);
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
    }
}
