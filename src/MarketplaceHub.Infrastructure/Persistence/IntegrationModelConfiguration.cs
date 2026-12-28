using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace MarketplaceHub.Infrastructure.Persistence;

// The integration schema's model (jobs and their attempts, the inbox, external effects, the outbox, failure marks, the full
// stock reconcile, the price and stock send log and the offer write model) and the catalog's change log, in the order
// AppDbContext.OnModelCreating always configured them.
internal static class IntegrationModelConfiguration
{
    public static void ConfigureIntegrationModels(this ModelBuilder builder)
    {
        ConfigureJobs(builder);
        ConfigureInboxEffectsAndMarks(builder);
        ConfigureFullStockReconcile(builder);
        ConfigurePriceStockWrites(builder);
        builder.ConfigureBackgroundRunModels();
    }

    // Jobs, their attempts, per-variant results, reconciliation catches and read summaries.
    private static void ConfigureJobs(ModelBuilder builder)
    {
        builder.Entity<IntegrationJob>(entity =>
        {
            // ck_jobs_status (VERITABANI-DAGITIM-15): a mistyped status (raw SQL, a hand fix) would leave a job no screen or
            // sweep sees. The list is JobStatusConverter's output; StatusCheckConstraintModelTests keeps them equal.
            entity.ToTable("jobs", "integration", table =>
            {
                table.HasCheckConstraint("ck_job_attempt_bounds", "\"AttemptCount\" >= 0 AND \"MaxAttempts\" > 0 AND \"AttemptCount\" <= \"MaxAttempts\"");
                table.HasCheckConstraint("ck_jobs_status", "\"Status\" IN ('PENDING', 'LEASED', 'RETRY_SCHEDULED', 'BLOCKED', 'MANUAL_REVIEW', 'SUCCEEDED', 'DEAD', 'CANCELLED')");
            });
            entity.HasKey(x => x.Id); entity.HasAlternateKey(x => new { x.TenantId, x.Id });
            entity.Property(x => x.JobType).HasMaxLength(96); entity.Property(x => x.ResourceType).HasMaxLength(48).HasDefaultValue("jobs");
            entity.Property(x => x.OperationType).HasMaxLength(64).HasDefaultValue("execute");
            entity.Property(x => x.TriggerType).HasMaxLength(32).HasDefaultValue("system"); entity.Property(x => x.JobDedupKey).HasMaxLength(256);
            entity.Property(x => x.EffectIdempotencyKey).HasMaxLength(256); entity.Property(x => x.PayloadHash).HasMaxLength(128);
            entity.Property(x => x.Status).HasConversion(JobStatusConverter).HasMaxLength(24);
            entity.Property(x => x.CreatedAt).HasDefaultValueSql("now()").ValueGeneratedOnAdd();
            entity.Property(x => x.MaxAttempts).HasDefaultValue(JobRetryPolicy.DefaultMaxAttempts);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.Property(x => x.ProgressLabel).HasMaxLength(256); entity.Property(x => x.LockGroup).HasMaxLength(48);
            entity.HasIndex(x => new { x.TenantId, x.JobType, x.JobDedupKey }).IsUnique();
            entity.HasIndex(x => new { x.Status, x.Priority, x.AvailableAt, x.CreatedAt });
            // The job list pages a tenant's jobs newest first (CreatedAt DESC, Id DESC). Created CONCURRENTLY by
            // migration AddJobListAndAttemptIndexes.
            entity.HasIndex(x => new { x.TenantId, x.CreatedAt, x.Id }).IsDescending(false, true, true);
            // A connection's later success of a job type (OpenJobFailures' flow recovery, the matrix, the issue sync).
            // Created CONCURRENTLY by migration OperationalIssueLifecycleIndexes.
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.JobType, x.CompletedAt }).HasFilter("\"Status\" = 'SUCCEEDED'").HasDatabaseName("IX_jobs_succeeded_flow");
            // Created CONCURRENTLY by migration AddJobLookupIndexes (live pg_stat_statements, 21 Dec 2026):
            // - the jobs of an external effect's idempotency keys (PriceInventoryEffectSupersession, PublicationJobSupersession,
            //   the manual invoice delivery): 19 ms each, a parallel scan of the whole table;
            // - a key prefix within a job type (StartsWith on JobDedupKey: the activation imports of OrderReadStalls, the full stock
            //   reconcile rounds): the unique index above uses the database collation (en_US), on which LIKE 'prefix%' cannot
            //   range-scan, so each read scanned every job of its types (21-23 ms); text_pattern_ops can;
            // - the jobs of one correlation (JobDetailReader's related jobs): 47 ms each, the whole table.
            entity.HasIndex(x => new { x.TenantId, x.JobType, x.EffectIdempotencyKey }, "IX_jobs_TenantId_JobType_EffectIdempotencyKey");
            entity.HasIndex(x => new { x.TenantId, x.JobType, x.JobDedupKey }, "IX_jobs_TenantId_JobType_JobDedupKey_prefix").HasOperators(null!, null!, "text_pattern_ops");
            entity.HasIndex(x => new { x.TenantId, x.CorrelationId }, "IX_jobs_TenantId_CorrelationId");
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<JobAttempt>(entity =>
        {
            entity.ToTable("job_attempts", "integration"); entity.HasKey(x => x.Id);
            entity.HasIndex(x => new { x.JobId, x.AttemptNumber }).IsUnique();
            // A tenant's recent attempts (connection error history) read by time and joined to their job. It also
            // serves the tenant foreign key, so the former single-column TenantId index is gone.
            entity.HasIndex(x => new { x.TenantId, x.StartedAt }).IncludeProperties(x => x.JobId);
            entity.Property(x => x.Lane).HasMaxLength(40);
            entity.HasOne<IntegrationJob>().WithMany().HasForeignKey(x => new { x.TenantId, x.JobId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<JobVariantResult>(entity =>
        {
            entity.ToTable("job_variant_results", "integration"); entity.HasKey(x => x.Id);
            entity.Property(x => x.Barcode).HasMaxLength(256); entity.Property(x => x.StockCode).HasMaxLength(256);
            entity.Property(x => x.Status).HasMaxLength(24); entity.Property(x => x.Reason).HasMaxLength(2000);
            entity.HasIndex(x => new { x.JobId, x.Barcode }).IsUnique();
            entity.HasIndex(x => x.TenantId);
            entity.HasOne<IntegrationJob>().WithMany().HasForeignKey(x => new { x.TenantId, x.JobId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<ReconciliationCatch>(entity =>
        {
            entity.ToTable("reconciliation_catches", "integration"); entity.HasKey(x => x.Id);
            entity.Property(x => x.Kind).HasMaxLength(16);
            entity.Property(x => x.ExternalId).HasMaxLength(128);
            entity.Property(x => x.JobType).HasMaxLength(80);
            entity.Property(x => x.Source).HasMaxLength(64);
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.InsertedAt });
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(x => x.ConnectionId);
            entity.HasOne<PlatformConnection>().WithMany().HasForeignKey(x => new { x.TenantId, x.ConnectionId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<JobReadSummary>(entity =>
        {
            entity.ToTable("job_read_summaries", "integration"); entity.HasKey(x => x.Id);
            entity.Property(x => x.Kind).HasMaxLength(32);
            entity.HasIndex(x => x.JobId).IsUnique();
            entity.HasIndex(x => x.TenantId);
            entity.HasOne<IntegrationJob>().WithMany().HasForeignKey(x => new { x.TenantId, x.JobId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
    }

    // The inbox, external effects, the outbox and the failure and job marks.
    private static void ConfigureInboxEffectsAndMarks(ModelBuilder builder)
    {
        builder.Entity<InboxMessage>(entity =>
        {
            entity.ToTable("inbox_messages", "integration"); entity.HasKey(x => x.Id);
            entity.HasIndex(x => new { x.TenantId, x.Source, x.ExternalMessageId }).IsUnique();
            // The hourly retention deletes processed rows older than a month.
            entity.HasIndex(x => x.ProcessedAt).HasFilter("\"ProcessedAt\" IS NOT NULL");
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<ExternalEffectRecord>(entity =>
        {
            entity.ToTable("external_effect_records", "integration"); entity.HasKey(x => x.Id);
            entity.HasIndex(x => new { x.TenantId, x.EffectType, x.IdempotencyKey }).IsUnique();
            entity.Property(x => x.Action).HasMaxLength(64); entity.Property(x => x.ExpectedValue).HasMaxLength(256); entity.Property(x => x.Outcome).HasMaxLength(32);
            entity.HasIndex(x => x.CreatedAt).HasFilter("\"CompletedAt\" IS NULL");
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<IntegrationOutboxEvent>(entity =>
        {
            entity.ToTable("outbox_events", "integration"); entity.HasKey(x => x.Id);
            entity.Property(x => x.ResourceType).HasMaxLength(48);
            entity.Property(x => x.OperationType).HasMaxLength(64);
            entity.Property(x => x.AggregateType).HasMaxLength(96);
            entity.Property(x => x.PayloadJson).HasColumnType("jsonb");
            entity.Property(x => x.LastDispatchError).HasMaxLength(512);
            entity.Property(x => x.CreatedAt).HasDefaultValueSql("now()").ValueGeneratedOnAdd();
            entity.HasIndex(x => new { x.PublishedAt, x.NextAttemptAt, x.CreatedAt });
            entity.HasIndex(x => new { x.TenantId, x.CreatedAt });
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<IntegrationFailureAcknowledgement>(entity =>
        {
            entity.ToTable("failure_acknowledgements", "integration"); entity.HasKey(x => x.Id);
            entity.Property(x => x.Flow).HasMaxLength(16); entity.Property(x => x.AcknowledgedByName).HasMaxLength(160);
            // One mark per connection and flow; a later mark moves it forward.
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.Flow }).IsUnique();
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<IntegrationJobAcknowledgement>(entity =>
        {
            entity.ToTable("job_acknowledgements", "integration"); entity.HasKey(x => x.Id);
            entity.Property(x => x.AcknowledgedByName).HasMaxLength(160);
            // One mark per job; it goes with its job (the retention, a reset or a connection's deletion removing it).
            entity.HasIndex(x => x.JobId).IsUnique();
            entity.HasIndex(x => x.TenantId);
            entity.HasOne<IntegrationJob>().WithMany().HasForeignKey(x => new { x.TenantId, x.JobId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
    }

    // The full stock reconcile's runs, schedules and lines.
    private static void ConfigureFullStockReconcile(ModelBuilder builder)
    {
        builder.Entity<FullStockReconcileRun>(entity =>
        {
            entity.ToTable("full_stock_reconcile_runs", "integration"); entity.HasKey(x => x.Id);
            entity.Property(x => x.Status).HasMaxLength(16); entity.Property(x => x.Trigger).HasMaxLength(16);
            entity.Property(x => x.RequestKey).HasMaxLength(100); entity.Property(x => x.PauseReason).HasMaxLength(500);
            entity.Property(x => x.PriceMode).HasMaxLength(16).HasDefaultValue("STOCK"); entity.Property(x => x.PriceHeldReason).HasMaxLength(16);
            // The nightly diff columns (plan of 2 Dec 2026, §5.1): nullable or with a default, so adding them rewrites nothing.
            entity.Property(x => x.Mode).HasMaxLength(8).HasDefaultValue(MarketplaceHub.Application.FullStockReconcileModes.Full);
            entity.Property(x => x.Phase).HasMaxLength(16); entity.Property(x => x.FallbackReason).HasMaxLength(500);
            entity.Property(x => x.VerifyAttempts).HasDefaultValue(0);
            entity.Property(x => x.OutcomeJson).HasColumnType("text");
            entity.Property(x => x.Cycle).HasMaxLength(8); entity.Property(x => x.Breaker).HasMaxLength(32);
            entity.Property(x => x.Version).IsConcurrencyToken();
            // One running or paused run per connection; the same request key names one start.
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId }).IsUnique().HasFilter("\"Status\" IN ('RUNNING', 'PAUSED')").HasDatabaseName("ux_full_stock_reconcile_runs_open");
            entity.HasIndex(x => new { x.TenantId, x.RequestKey });
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.CreatedAt });
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<FullStockReconcileSchedule>(entity =>
        {
            entity.ToTable("full_stock_reconcile_schedules", "integration", table =>
            {
                table.HasCheckConstraint("ck_full_stock_reconcile_schedule",
                    "\"Hour\" BETWEEN 0 AND 23 AND \"Minute\" BETWEEN 0 AND 59 AND \"DayOfWeek\" BETWEEN 0 AND 6 AND \"Frequency\" IN ('OFF', 'DAILY', 'WEEKLY', 'HOURLY', 'EVERY_2_HOURS', 'EVERY_4_HOURS')");
                table.HasCheckConstraint("ck_full_stock_reconcile_schedule_mode", "\"Mode\" IN ('FULL', 'SHADOW', 'DIFF')");
                table.HasCheckConstraint("ck_full_stock_reconcile_schedule_cycle_mode", "\"CycleMode\" IS NULL OR \"CycleMode\" IN ('SHADOW', 'DIFF')");
            });
            entity.Property(x => x.CycleMode).HasMaxLength(8);
            entity.Property(x => x.ClosedFrequency).HasMaxLength(16);
            entity.Property(x => x.ClosedCycleMode).HasMaxLength(8);
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Frequency).HasMaxLength(16);
            entity.Property(x => x.Mode).HasMaxLength(8).HasDefaultValue(MarketplaceHub.Application.FullStockReconcileModes.Full);
            entity.Property(x => x.LastSkipReason).HasMaxLength(300);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId }).IsUnique();
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<FullStockReconcileLine>(entity =>
        {
            entity.ToTable("full_stock_reconcile_lines", "integration"); entity.HasKey(x => x.Id);
            entity.Property(x => x.Unit).HasMaxLength(256); entity.Property(x => x.DiffFields).HasMaxLength(128); entity.Property(x => x.ReadOutcome).HasMaxLength(32);
            entity.Property(x => x.PanelStockAtRead).HasPrecision(19, 4); entity.Property(x => x.MarketStockAtRead).HasPrecision(19, 4);
            entity.Property(x => x.PanelSaleAtRead).HasPrecision(19, 4); entity.Property(x => x.MarketSaleAtRead).HasPrecision(19, 4);
            entity.Property(x => x.PanelListAtRead).HasPrecision(19, 4); entity.Property(x => x.MarketListAtRead).HasPrecision(19, 4);
            entity.Property(x => x.SendResult).HasMaxLength(32); entity.Property(x => x.SendErrorCode).HasMaxLength(128);
            entity.Property(x => x.SentQuantity).HasPrecision(19, 4); entity.Property(x => x.SentSalePrice).HasPrecision(19, 4); entity.Property(x => x.SentListPrice).HasPrecision(19, 4);
            entity.Property(x => x.PriceHeldReason).HasMaxLength(32);
            entity.Property(x => x.VerifyStock).HasPrecision(19, 4); entity.Property(x => x.VerifySale).HasPrecision(19, 4); entity.Property(x => x.VerifyList).HasPrecision(19, 4);
            entity.Property(x => x.Outcome).HasMaxLength(40); entity.Property(x => x.OutcomeNote).HasMaxLength(500);
            // A run's lines by outcome (the morning summary), and one variant's nights, newest first.
            entity.HasIndex(x => new { x.RunId, x.Outcome });
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.VariantId, x.CreatedAt }).IsDescending(false, false, false, true);
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
    }

    // The price and stock send log, the offer write model with its shadow diffs, and the catalog's change log.
    private static void ConfigurePriceStockWrites(ModelBuilder builder)
    {
        builder.Entity<PriceStockSendLog>(entity =>
        {
            entity.ToTable("price_stock_send_log", "integration"); entity.HasKey(x => x.Id);
            entity.Property(x => x.PlatformCode).HasMaxLength(32); entity.Property(x => x.Barcode).HasMaxLength(256); entity.Property(x => x.StockCode).HasMaxLength(256);
            entity.Property(x => x.PreviousQuantity).HasPrecision(19, 4); entity.Property(x => x.NewQuantity).HasPrecision(19, 4);
            entity.Property(x => x.PreviousSalePrice).HasPrecision(19, 4); entity.Property(x => x.NewSalePrice).HasPrecision(19, 4);
            entity.Property(x => x.PreviousListPrice).HasPrecision(19, 4); entity.Property(x => x.NewListPrice).HasPrecision(19, 4);
            entity.Property(x => x.Currency).HasMaxLength(3); entity.Property(x => x.Trigger).HasMaxLength(32); entity.Property(x => x.Result).HasMaxLength(24);
            entity.Property(x => x.ExternalRequestId).HasMaxLength(256); entity.Property(x => x.ErrorCode).HasMaxLength(100); entity.Property(x => x.ErrorMessage).HasMaxLength(500); entity.Property(x => x.ShadowResult).HasMaxLength(24);
            // The log page reads a tenant's rows newest first (also the retention's per-tenant walk); a product's history
            // and a store's rows the same way; the poll finds its job's rows.
            entity.HasIndex(x => new { x.TenantId, x.CreatedAt, x.Id }).IsDescending(false, true, true);
            entity.HasIndex(x => new { x.TenantId, x.VariantId, x.CreatedAt, x.Id }).IsDescending(false, false, true, true);
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.CreatedAt, x.Id }).IsDescending(false, false, true, true);
            entity.HasIndex(x => x.JobId);
            // A submit reads each line's previous values from the offer's own applied rows, newest first (PriceStockSendLogRecorder.AddAsync):
            // before this index it read the connection's whole log (about 19,000 rows) for every request. Created CONCURRENTLY by
            // migration AddPriceStockSendLogOfferIndex.
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.OfferId, x.CreatedAt }).IsDescending(false, false, false, true);
            // The hourly repair pass looks for rows still SUBMITTED across every tenant (PriceStockSendLogRepair); almost
            // none are, so this nearly empty partial index keeps that look off the whole table (PRF-004).
            entity.HasIndex(x => new { x.CreatedAt, x.Id }).HasFilter("\"Result\" = 'SUBMITTED'").HasDatabaseName("IX_price_stock_send_log_Submitted_CreatedAt_Id");
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        // Offer write model, phase F0 (plan of 5 Dec 2026): one row per offer, gone with it (ON DELETE CASCADE, so the raw
        // offer deletes of a product or connection purge need no statement of their own). Written only by its shadow
        // (OfferWriteModel) with raw SQL; the migration sets fillfactor 80 so its frequent updates stay on the page.
        builder.Entity<OfferWriteState>(entity =>
        {
            entity.ToTable("offer_write_states", "inventory"); entity.HasKey(x => x.OfferId);
            entity.Property(x => x.Code).HasMaxLength(256); entity.Property(x => x.PlatformCode).HasMaxLength(32);
            entity.Property(x => x.StockMode).HasMaxLength(32).HasDefaultValue("SEND");
            entity.Property(x => x.StockDesired).HasPrecision(19, 4); entity.Property(x => x.StockInFlightValue).HasPrecision(19, 4); entity.Property(x => x.StockConfirmed).HasPrecision(19, 4);
            entity.Property(x => x.StockSourceStamp).HasMaxLength(200); entity.Property(x => x.StockInFlightPhase).HasMaxLength(16);
            entity.Property(x => x.StockConfirmedState).HasMaxLength(16).HasDefaultValue("NONE"); entity.Property(x => x.StockConfirmedCode).HasMaxLength(256);
            entity.Property(x => x.StockRefusedHash).HasMaxLength(128); entity.Property(x => x.StockLastResult).HasMaxLength(24); entity.Property(x => x.StockLastErrorCode).HasMaxLength(100);
            entity.Property(x => x.PriceDesiredSale).HasPrecision(19, 4); entity.Property(x => x.PriceDesiredList).HasPrecision(19, 4);
            entity.Property(x => x.PriceInFlightSale).HasPrecision(19, 4); entity.Property(x => x.PriceInFlightList).HasPrecision(19, 4);
            entity.Property(x => x.PriceConfirmedSale).HasPrecision(19, 4); entity.Property(x => x.PriceConfirmedList).HasPrecision(19, 4);
            entity.Property(x => x.PriceDesiredHash).HasMaxLength(128); entity.Property(x => x.PriceSourceStamp).HasMaxLength(300); entity.Property(x => x.PriceHoldReason).HasMaxLength(24);
            entity.Property(x => x.PriceInFlightPhase).HasMaxLength(16);
            entity.Property(x => x.PriceConfirmedState).HasMaxLength(16).HasDefaultValue("NONE"); entity.Property(x => x.PriceConfirmedCode).HasMaxLength(256);
            entity.Property(x => x.PriceRefusedHash).HasMaxLength(128); entity.Property(x => x.PriceLastResult).HasMaxLength(24); entity.Property(x => x.PriceLastErrorCode).HasMaxLength(100);
            entity.Property(x => x.ObservedStock).HasPrecision(19, 4); entity.Property(x => x.ObservedSale).HasPrecision(19, 4); entity.Property(x => x.ObservedList).HasPrecision(19, 4);
            entity.Property(x => x.Version).HasDefaultValue(1L);
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.VariantId }).IsUnique();
            // The 15-minute pass and the dispatch (F1) read the due rows; the timeout scan the rows with a send in flight.
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.VariantId }, "IX_offer_write_states_needs_send").HasFilter("\"NeedsSend\"");
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId }, "IX_offer_write_states_in_flight").HasFilter("\"StockInFlightJobId\" IS NOT NULL OR \"PriceInFlightJobId\" IS NOT NULL");
            entity.HasOne<ChannelOffer>().WithMany().HasForeignKey(x => new { x.TenantId, x.OfferId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<ProductChangeEntry>(entity =>
        {
            entity.ToTable("product_change_entries", "catalog"); entity.HasKey(x => x.Id);
            entity.Property(x => x.Kind).HasMaxLength(24); entity.Property(x => x.Source).HasMaxLength(32);
            entity.Property(x => x.PreviousStatus).HasMaxLength(16); entity.Property(x => x.NewStatus).HasMaxLength(16);
            entity.Property(x => x.PreviousSalePrice).HasPrecision(19, 4); entity.Property(x => x.NewSalePrice).HasPrecision(19, 4);
            entity.Property(x => x.PreviousListPrice).HasPrecision(19, 4); entity.Property(x => x.NewListPrice).HasPrecision(19, 4);
            entity.Property(x => x.Note).HasMaxLength(200); entity.Property(x => x.CorrelationId).HasMaxLength(128);
            entity.Property(x => x.Field).HasMaxLength(24); entity.Property(x => x.PreviousValue).HasMaxLength(400); entity.Property(x => x.NewValue).HasMaxLength(400);
            // Ürün Hareketleri reads a tenant's rows newest first; a product's purge goes by product. No foreign keys: a
            // history row never blocks deleting what it names.
            entity.HasIndex(x => new { x.TenantId, x.OccurredAt, x.Id }).IsDescending(false, true, true);
            entity.HasIndex(x => new { x.TenantId, x.ProductId });
        });
    }

    private static readonly ValueConverter<JobStatus, string> JobStatusConverter = new(
        value => value == JobStatus.RetryScheduled ? "RETRY_SCHEDULED" : value == JobStatus.ManualReview ? "MANUAL_REVIEW" : value.ToString().ToUpperInvariant(),
        value => value == "RETRY_SCHEDULED" ? JobStatus.RetryScheduled : value == "MANUAL_REVIEW" ? JobStatus.ManualReview : Enum.Parse<JobStatus>(value, true));
}
