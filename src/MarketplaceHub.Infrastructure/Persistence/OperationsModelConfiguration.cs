using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The ops tables (audit log, notifications, issues, files, idempotency keys) and the sales quarantines (AppDbContext.OnModelCreating).
internal static class OperationsModelConfiguration
{
    public static void ConfigureOperationsModels(this ModelBuilder builder)
    {
        builder.Entity<AuditLog>(entity =>
        {
            entity.ToTable("audit_logs", "ops"); entity.HasKey(x => x.Id); entity.Property(x => x.Id).UseIdentityAlwaysColumn();
            entity.Property(x => x.Action).HasMaxLength(96); entity.Property(x => x.Reason).HasMaxLength(512);
        });
        builder.Entity<PanelNotification>(entity =>
        {
            entity.ToTable("panel_notifications", "ops"); entity.HasKey(x => x.Id); entity.HasAlternateKey(x => new { x.TenantId, x.Id });
            entity.Property(x => x.ClientKey).HasMaxLength(120); entity.Property(x => x.Severity).HasMaxLength(16); entity.Property(x => x.Category).HasMaxLength(24);
            entity.Property(x => x.Title).HasMaxLength(200); entity.Property(x => x.Message).HasMaxLength(2000); entity.Property(x => x.Href).HasMaxLength(500);
            entity.Property(x => x.ActionLabel).HasMaxLength(80); entity.Property(x => x.PlatformCode).HasMaxLength(32); entity.Property(x => x.StoreName).HasMaxLength(160);
            // The bell's id of the notification: a repeat send updates the same row. The center reads a tenant's rows
            // newest first; the retention removes rows by age.
            entity.HasIndex(x => new { x.TenantId, x.ClientKey }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.CreatedAt, x.Id }).IsDescending(false, true, true);
            entity.HasIndex(x => x.CreatedAt);
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<PanelNotificationUserState>(entity =>
        {
            // One row per shared notice and person; it goes with its notice (retention, resets).
            entity.ToTable("panel_notification_user_states", "ops"); entity.HasKey(x => new { x.NotificationId, x.UserId });
            entity.HasIndex(x => new { x.TenantId, x.UserId });
            entity.HasOne<PanelNotification>().WithMany().HasForeignKey(x => new { x.TenantId, x.NotificationId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<OrderQuarantineEntry>(entity =>
        {
            entity.ToTable("order_quarantine", "sales"); entity.HasKey(x => x.Id);
            entity.Property(x => x.PlatformCode).HasMaxLength(32); entity.Property(x => x.ExternalOrderId).HasMaxLength(256);
            entity.Property(x => x.ReasonCode).HasMaxLength(96); entity.Property(x => x.Status).HasMaxLength(24);
            // One row per marketplace order (OrderQuarantine.NoteAsync upserts on it); the list reads a tenant's rows by state.
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.ExternalOrderId }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.Status, x.LastSeenAt });
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<ReturnQuarantineEntry>(entity =>
        {
            entity.ToTable("return_quarantine", "sales"); entity.HasKey(x => x.Id);
            entity.Property(x => x.PlatformCode).HasMaxLength(32); entity.Property(x => x.ExternalClaimId).HasMaxLength(256);
            entity.Property(x => x.ReasonCode).HasMaxLength(96); entity.Property(x => x.Status).HasMaxLength(24);
            // One row per marketplace claim (ReturnQuarantine.NoteAsync upserts on it); the list reads a tenant's rows by state.
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.ExternalClaimId }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.Status, x.LastSeenAt });
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<OperationalIssue>(entity =>
        {
            entity.ToTable("operational_issues", "ops"); entity.HasKey(x => x.Id);
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(24); entity.HasIndex(x => new { x.TenantId, x.DedupeKey }).IsUnique();
            entity.Property(x => x.Kind).HasMaxLength(32); entity.Property(x => x.Subject).HasMaxLength(256); entity.Property(x => x.ResolutionKind).HasMaxLength(16);
            entity.Property(x => x.AcknowledgedByName).HasMaxLength(256); entity.Property(x => x.AcknowledgedStateCode).HasMaxLength(128);
            // PostgreSQL's xmin as the concurrency token (no column of its own): the issue sync never overwrites an owner's
            // "Görüldü" or close saved after it read the record (OperationalIssueSync), nor the owner one the sync saved.
            entity.Property<uint>("xmin").IsRowVersion();
            // A connection's problems by kind (the issue sync and the connection's issue list). Created CONCURRENTLY by migration OperationalIssueLifecycleIndexes.
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.Kind, x.Status });
        });
        builder.Entity<FileAsset>(entity =>
        {
            entity.ToTable("file_assets", "ops"); entity.HasKey(x => x.Id);
            entity.Property(x => x.Classification).HasMaxLength(48); entity.Property(x => x.RelativePath).HasMaxLength(512);
            entity.Property(x => x.OriginalNameSafe).HasMaxLength(256); entity.Property(x => x.MimeType).HasMaxLength(128);
            entity.Property(x => x.Status).HasMaxLength(24);
            entity.HasIndex(x => new { x.TenantId, x.RelativePath }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.Sha256, x.Classification });
            // The picture archive's per-tenant reads (the scheduler's "has linked pictures", the due and summary queries).
            entity.HasIndex(x => new { x.TenantId, x.Classification, x.Status });
            // K11: one active upload per image content, so a parallel upload of the same picture fails on save and reuses
            // the first one (CatalogEndpoints) instead of storing a second asset. Live had no duplicates when it was added.
            entity.HasIndex(x => new { x.TenantId, x.Sha256 }, "UX_file_assets_active_product_media_sha256").IsUnique().HasFilter("\"Classification\" = 'PRODUCT_MEDIA' AND \"ArchivedAt\" IS NULL");
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<FileAssetArchive>(entity =>
        {
            entity.ToTable("file_asset_archives", "ops", table => table.HasCheckConstraint("ck_file_asset_archives_status", "\"Status\" IN ('ARCHIVED','FAILED','SOURCE_GONE','DAMAGED')"));
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Status).HasMaxLength(16); entity.Property(x => x.SourceUrl).HasMaxLength(512); entity.Property(x => x.ArchivePath).HasMaxLength(256);
            entity.Property(x => x.Sha256).HasMaxLength(64); entity.Property(x => x.MimeType).HasMaxLength(32); entity.Property(x => x.SourceETag).HasMaxLength(256);
            entity.Property(x => x.FailureReason).HasMaxLength(48);
            // One record per asset and version; the archive and verification passes read an asset's version 1 by it.
            entity.HasIndex(x => new { x.TenantId, x.AssetRef, x.Version }).IsUnique();
            // The passes' queues: due retries, the oldest verified files, the oldest checked sources.
            entity.HasIndex(x => new { x.TenantId, x.Status, x.NextAttemptAt });
            entity.HasIndex(x => new { x.TenantId, x.LastVerifiedAt });
            entity.HasIndex(x => new { x.TenantId, x.LastSourceCheckAt });
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<ApiIdempotencyRecord>(entity =>
        {
            entity.ToTable("api_idempotency_records", "ops"); entity.HasKey(x => x.Id);
            entity.Property(x => x.RouteTemplate).HasMaxLength(256); entity.Property(x => x.IdempotencyKey).HasMaxLength(256);
            entity.Property(x => x.RequestHash).HasMaxLength(128); entity.Property(x => x.State).HasMaxLength(24); entity.Property(x => x.ResponseBody).HasColumnType("text");
            entity.HasIndex(x => new { x.TenantId, x.RouteTemplate, x.IdempotencyKey }).IsUnique(); entity.HasIndex(x => x.ExpiresAt);
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
    }
}
