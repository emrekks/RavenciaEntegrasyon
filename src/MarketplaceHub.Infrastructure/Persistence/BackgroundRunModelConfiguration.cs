using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The background runs (BackgroundRun, BackgroundRunItem) of ops: a bulk return decision and its returns, the invoices the owner confirmed. Read as
// db.Set<BackgroundRun>() and db.Set<BackgroundRunItem>() (AppDbContext keeps no property of its own for them).
internal static class BackgroundRunModelConfiguration
{
    public static void ConfigureBackgroundRunModels(this ModelBuilder builder)
    {
        builder.Entity<BackgroundRun>(entity =>
        {
            // A background run (a bulk return decision) and its items; the Çalışanlar tab reads a tenant's running ones.
            entity.ToTable("background_runs", "ops", table => table.HasCheckConstraint("ck_background_runs_status", "\"Status\" IN ('RUNNING','COMPLETED')"));
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Kind).HasMaxLength(40); entity.Property(x => x.Title).HasMaxLength(200); entity.Property(x => x.Status).HasMaxLength(20);
            entity.Property(x => x.ResultJson).HasColumnType("text");
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasIndex(x => new { x.TenantId, x.Status, x.CreatedAt });
            // The items name their run with their tenant (a composite key): an item can never hang under another tenant's run.
            entity.HasAlternateKey(x => new { x.TenantId, x.Id });
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<BackgroundRunItem>(entity =>
        {
            entity.ToTable("background_run_items", "ops", table => table.HasCheckConstraint("ck_background_run_items_status", "\"Status\" IN ('QUEUED','RUNNING','SUCCEEDED','FAILED','UNKNOWN')"));
            entity.HasKey(x => x.Id);
            entity.Property(x => x.SubjectType).HasMaxLength(40); entity.Property(x => x.Label).HasMaxLength(120); entity.Property(x => x.PlatformCode).HasMaxLength(40);
            entity.Property(x => x.CommandJson).HasColumnType("text"); entity.Property(x => x.SnapshotJson).HasColumnType("text");
            entity.Property(x => x.Status).HasMaxLength(20); entity.Property(x => x.ErrorCode).HasMaxLength(100); entity.Property(x => x.Message).HasMaxLength(500);
            entity.Property(x => x.StockAdded).HasPrecision(18, 3);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasIndex(x => new { x.TenantId, x.RunId, x.SubjectId }).IsUnique();
            // One open item per subject: a return never sits in two running bulk decisions (the endpoint inserts with ON CONFLICT).
            entity.HasIndex(x => new { x.TenantId, x.SubjectType, x.SubjectId }).IsUnique().HasFilter(BackgroundRunItemStatuses.OpenSqlFilter).HasDatabaseName(BackgroundRunItemStatuses.OpenSubjectIndex);
            entity.HasIndex(x => new { x.TenantId, x.Status });
            // No key to the jobs (JobId): the job retention removes old jobs on its own schedule.
            entity.HasOne<BackgroundRun>().WithMany().HasForeignKey(x => new { x.TenantId, x.RunId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
    }
}
