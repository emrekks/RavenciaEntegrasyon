using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

internal static class InvoicingModelConfiguration
{
    public static void ConfigureInvoicingModels(this ModelBuilder builder)
    {
        builder.Entity<FileAsset>().HasAlternateKey(x => new { x.TenantId, x.Id });
        ConfigureInvoices(builder);
        ConfigureManualOrderInvoices(builder);
        ConfigureInvoiceOwnerMarks(builder);
        ConfigureInvoiceSubmissionsAndDeliveries(builder);
    }

    // The issuer, the invoice policy, and the invoice with its lines, parties and documents.
    private static void ConfigureInvoices(ModelBuilder builder)
    {
        builder.Entity<LegalEntityProfile>(entity =>
        {
            entity.ToTable("legal_entity_profiles", "billing");
            entity.HasKey(x => x.Id);
            entity.HasAlternateKey(x => new { x.TenantId, x.Id });
            entity.Property(x => x.Title).HasMaxLength(256);
            entity.Property(x => x.ProtectedTaxId).HasMaxLength(4096);
            entity.Property(x => x.MaskedTaxId).HasMaxLength(32);
            entity.Property(x => x.Status).HasMaxLength(24);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasIndex(x => new { x.TenantId, x.Title, x.Status }).IsUnique();
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<InvoicePolicy>(entity =>
        {
            entity.ToTable("invoice_policies", "billing");
            entity.HasKey(x => x.Id);
            entity.HasAlternateKey(x => new { x.TenantId, x.Id });
            entity.Property(x => x.TriggerState).HasMaxLength(64);
            entity.Property(x => x.PackageScope).HasMaxLength(64);
            entity.Property(x => x.DueRule).HasMaxLength(128);
            entity.Property(x => x.RoundingRule).HasMaxLength(128);
            entity.Property(x => x.AdjustmentRule).HasMaxLength(128);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasIndex(x => new { x.TenantId, x.ProviderConnectionId }).IsUnique();
            entity.HasOne<PlatformConnection>().WithMany().HasForeignKey(x => new { x.TenantId, x.ProviderConnectionId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<Invoice>(entity =>
        {
            // ck_invoices_status (VERITABANI-DAGITIM-15): only InvoiceStatus names; StatusCheckConstraintModelTests keeps the
            // list equal to the enum.
            entity.ToTable("invoices", "billing", table =>
            {
                table.HasCheckConstraint("ck_invoice_totals_nonnegative", "\"TaxExclusiveTotal\" >= 0 AND \"DiscountTotal\" >= 0 AND \"TaxTotal\" >= 0 AND \"PayableTotal\" >= 0");
                table.HasCheckConstraint("ck_invoices_status",
                    "\"Status\" IN ('Draft', 'Validating', 'ValidationFailed', 'Ready', 'Submitting', 'UnknownResult', 'Submitted', 'Accepted', 'Rejected', 'MarketplacePending', 'MarketplaceFailed', 'Completed', 'CancellationPending', 'Cancelled', 'CancellationRejected', 'AdjustmentRequired', 'ManualReview', 'CancelledLocal')");
            });
            entity.HasKey(x => x.Id);
            entity.HasAlternateKey(x => new { x.TenantId, x.Id });
            entity.Property(x => x.InvoiceType).HasMaxLength(64);
            entity.Property(x => x.SequencePurpose).HasMaxLength(64);
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(40);
            entity.Property(x => x.Currency).HasMaxLength(3);
            entity.Property(x => x.TaxExclusiveTotal).HasPrecision(19, 4);
            entity.Property(x => x.DiscountTotal).HasPrecision(19, 4);
            entity.Property(x => x.TaxTotal).HasPrecision(19, 4);
            entity.Property(x => x.PayableTotal).HasPrecision(19, 4);
            entity.Property(x => x.Note).HasMaxLength(512);
            // The column keeps its database default (true) for rows written outside EF. The sentinel is true so an
            // explicit false (the owner left the E-Arşiv internet sale info off, the usual choice) is written as false:
            // with the CLR default as sentinel, EF left a false out of the INSERT and the database default made it true.
            entity.Property(x => x.IncludeInternetSalesInfo).HasDefaultValue(true).HasSentinel(true);
            entity.Property(x => x.OrderFiscalGuarded).HasDefaultValue(false);
            entity.Property(x => x.IdempotencyKey).HasMaxLength(256);
            entity.Property(x => x.ExternalReference).HasMaxLength(256);
            entity.Property(x => x.InvoiceNumber).HasMaxLength(64);
            entity.Property(x => x.EttnUuid).HasMaxLength(64);
            entity.Property(x => x.LastErrorCode).HasMaxLength(96);
            entity.Property(x => x.VatRateChoicesJson).HasColumnType("jsonb");
            entity.Property(x => x.RemovedUnitChoicesJson).HasColumnType("jsonb");
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasIndex(x => new { x.TenantId, x.IdempotencyKey }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.OrderId, x.Status });
            entity.HasIndex(x => new { x.TenantId, x.OrderId })
                .IsUnique()
                .HasDatabaseName("IX_invoices_TenantId_OrderId_ActiveSaleFiscal")
                .HasFilter("\"OrderFiscalGuarded\" = TRUE AND \"OriginalInvoiceId\" IS NULL AND \"SequencePurpose\" = 'SALE'");
            entity.HasIndex(x => new { x.TenantId, x.PackageId })
                .IsUnique()
                .HasDatabaseName("IX_invoices_TenantId_PackageId_ActiveSaleFiscal")
                .HasFilter("\"PackageId\" IS NOT NULL AND \"OriginalInvoiceId\" IS NULL AND \"SequencePurpose\" = 'SALE'");
            // The provider's ETTN and invoice number identify one official invoice: two rows holding the same one would
            // send a return or a cancellation to the wrong order (VERITABANI-DAGITIM-11). Numbers are unique per issuer.
            entity.HasIndex(x => new { x.TenantId, x.EttnUuid })
                .IsUnique()
                .HasDatabaseName("UX_invoices_TenantId_EttnUuid")
                .HasFilter("\"EttnUuid\" IS NOT NULL");
            entity.HasIndex(x => new { x.TenantId, x.LegalEntityProfileId, x.InvoiceNumber })
                .IsUnique()
                .HasDatabaseName("UX_invoices_TenantId_LegalEntityProfileId_InvoiceNumber")
                .HasFilter("\"InvoiceNumber\" IS NOT NULL");
            entity.HasOne<Order>().WithMany().HasForeignKey(x => new { x.TenantId, x.OrderId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ShipmentPackage>().WithMany().HasForeignKey(x => new { x.TenantId, x.PackageId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PlatformConnection>().WithMany().HasForeignKey(x => new { x.TenantId, x.ProviderConnectionId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<LegalEntityProfile>().WithMany().HasForeignKey(x => new { x.TenantId, x.LegalEntityProfileId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<InvoicePolicy>().WithMany().HasForeignKey(x => new { x.TenantId, x.InvoicePolicyId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Invoice>().WithMany().HasForeignKey(x => new { x.TenantId, x.OriginalInvoiceId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<InvoiceLine>(entity =>
        {
            entity.ToTable("invoice_lines", "billing",
                table =>
                    table.HasCheckConstraint("ck_invoice_line_values",
                        "\"LineSequence\" > 0 AND \"Quantity\" > 0 AND \"UnitPrice\" >= 0 AND \"DiscountAmount\" >= 0 AND \"VatRate\" >= 0 AND \"VatAmount\" >= 0 AND \"LineTotal\" >= 0"));
            entity.HasKey(x => x.Id);
            entity.Property(x => x.DescriptionSnapshot).HasMaxLength(1024);
            entity.Property(x => x.SkuSnapshot).HasMaxLength(160);
            entity.Property(x => x.UnitSnapshot).HasMaxLength(32);
            entity.Property(x => x.Quantity).HasPrecision(19, 4);
            entity.Property(x => x.UnitPrice).HasPrecision(19, 4);
            entity.Property(x => x.DiscountAmount).HasPrecision(19, 4);
            entity.Property(x => x.VatRate).HasPrecision(9, 4);
            entity.Property(x => x.VatAmount).HasPrecision(19, 4);
            entity.Property(x => x.LineTotal).HasPrecision(19, 4);
            entity.HasIndex(x => new { x.TenantId, x.InvoiceId, x.LineSequence }).IsUnique();
            entity.HasOne<Invoice>().WithMany().HasForeignKey(x => new { x.TenantId, x.InvoiceId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<OrderLine>().WithMany().HasForeignKey(x => new { x.TenantId, x.OrderLineId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<InvoicePartySnapshot>(entity =>
        {
            entity.ToTable("invoice_party_snapshots", "billing");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Role).HasMaxLength(32);
            entity.Property(x => x.ProtectedContent).HasMaxLength(16384);
            entity.Property(x => x.ContentHash).HasMaxLength(128);
            entity.HasIndex(x => new { x.TenantId, x.InvoiceId, x.Role }).IsUnique();
            entity.HasOne<Invoice>().WithMany().HasForeignKey(x => new { x.TenantId, x.InvoiceId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<InvoiceDocument>(entity =>
        {
            entity.ToTable("invoice_documents", "billing");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.DocumentType).HasMaxLength(32);
            entity.Property(x => x.Sha256).HasMaxLength(128);
            entity.Property(x => x.ExternalDocumentId).HasMaxLength(256);
            entity.Property(x => x.PermanentUrl).HasMaxLength(4096);
            entity.HasIndex(x => new { x.TenantId, x.InvoiceId, x.DocumentType, x.Sha256 }).IsUnique();
            entity.HasOne<Invoice>().WithMany().HasForeignKey(x => new { x.TenantId, x.InvoiceId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<FileAsset>().WithMany().HasForeignKey(x => new { x.TenantId, x.FileAssetId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        });
    }

    // An invoice document the owner gave for an order invoiced outside the panel, and its delivery to each package.
    private static void ConfigureManualOrderInvoices(ModelBuilder builder)
    {
        builder.Entity<ManualOrderInvoiceDocument>(entity =>
        {
            entity.ToTable("manual_order_invoice_documents", "billing");
            entity.HasKey(x => x.Id);
            entity.HasAlternateKey(x => new { x.TenantId, x.Id });
            entity.Property(x => x.InvoiceNumber).HasMaxLength(64);
            entity.Property(x => x.IdempotencyKey).HasMaxLength(256);
            entity.Property(x => x.DocumentType).HasMaxLength(16);
            entity.Property(x => x.DocumentUrl).HasMaxLength(4096);
            entity.Property(x => x.Sha256).HasMaxLength(128);
            entity.Property(x => x.Status).HasMaxLength(24);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasIndex(x => new { x.TenantId, x.OrderId, x.Status }).IsUnique()
                .HasDatabaseName("IX_manual_order_invoice_documents_TenantId_OrderId_Active")
                .HasFilter("\"Status\" = 'ACTIVE'");
            entity.HasIndex(x => new { x.TenantId, x.IdempotencyKey }).IsUnique();
            entity.HasOne<Order>().WithMany().HasForeignKey(x => new { x.TenantId, x.OrderId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ShipmentPackage>().WithMany().HasForeignKey(x => new { x.TenantId, x.PackageId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PlatformConnection>().WithMany().HasForeignKey(x => new { x.TenantId, x.ConnectionId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<FileAsset>().WithMany().HasForeignKey(x => new { x.TenantId, x.FileAssetId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<ManualOrderInvoiceDeliveryState>(entity =>
        {
            entity.ToTable("manual_order_invoice_delivery_states", "billing");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.IdempotencyKey).HasMaxLength(256);
            entity.Property(x => x.RequestHash).HasMaxLength(128);
            entity.Property(x => x.Status).HasMaxLength(32);
            entity.Property(x => x.ExternalReference).HasMaxLength(512);
            entity.Property(x => x.ErrorCode).HasMaxLength(96);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasIndex(x => new { x.TenantId, x.DocumentId, x.PackageId }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.IdempotencyKey }).IsUnique();
            entity.HasOne<ManualOrderInvoiceDocument>().WithMany().HasForeignKey(x => new { x.TenantId, x.DocumentId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PlatformConnection>().WithMany().HasForeignKey(x => new { x.TenantId, x.ConnectionId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ShipmentPackage>().WithMany().HasForeignKey(x => new { x.TenantId, x.PackageId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        });
    }

    // The owner's own marks on Faturalar: a review resolved by hand, an order moved to İadeler by hand.
    private static void ConfigureInvoiceOwnerMarks(ModelBuilder builder)
    {
        // Faturalar › İncelenecekler: the owner's "Çözüldü Olarak İşaretle" (InvoiceReviewMark), one per package. A mark is
        // only about its package (and invoice): it goes with them, it never holds a delete of either back.
        builder.Entity<InvoiceReviewMark>(entity =>
        {
            entity.ToTable("invoice_review_marks", "billing");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.ReasonKey).HasMaxLength(160);
            entity.Property(x => x.Note).HasMaxLength(280);
            entity.Property(x => x.MarkedByName).HasMaxLength(160);
            entity.HasIndex(x => new { x.TenantId, x.PackageId }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.InvoiceId });
            entity.HasOne<ShipmentPackage>().WithMany().HasForeignKey(x => new { x.TenantId, x.PackageId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<Invoice>().WithMany().HasForeignKey(x => new { x.TenantId, x.InvoiceId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
        });

        // Faturalar › İadeler: an order without an invoice the owner moved there by hand (owner, 1 Dec 2026), one per order. It
        // goes with its order and says nothing about any invoice.
        builder.Entity<InvoiceReturnMove>(entity =>
        {
            entity.ToTable("invoice_return_moves", "billing");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.MovedByName).HasMaxLength(160);
            entity.HasIndex(x => new { x.TenantId, x.OrderId }).IsUnique();
            entity.HasOne<Order>().WithMany().HasForeignKey(x => new { x.TenantId, x.OrderId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
        });
    }

    // Each submission attempt to the invoice provider, and each delivery of an invoice to a marketplace with its state.
    private static void ConfigureInvoiceSubmissionsAndDeliveries(ModelBuilder builder)
    {
        builder.Entity<InvoiceSubmissionAttempt>(entity =>
        {
            entity.ToTable("invoice_submission_attempts", "billing");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.RequestHash).HasMaxLength(128);
            entity.Property(x => x.Outcome).HasMaxLength(40);
            entity.Property(x => x.ErrorClass).HasMaxLength(48);
            entity.Property(x => x.ErrorCode).HasMaxLength(96);
            entity.Property(x => x.RemoteRequestId).HasMaxLength(256);
            entity.Property(x => x.ExternalReference).HasMaxLength(256);
            entity.HasIndex(x => new { x.TenantId, x.InvoiceId, x.AttemptNumber }).IsUnique();
            entity.HasOne<Invoice>().WithMany().HasForeignKey(x => new { x.TenantId, x.InvoiceId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<MarketplaceDelivery>(entity =>
        {
            entity.ToTable("marketplace_deliveries", "billing");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.IdempotencyKey).HasMaxLength(256);
            entity.Property(x => x.ExternalIdempotencyKey).HasMaxLength(256);
            entity.Property(x => x.RequestHash).HasMaxLength(128);
            entity.Property(x => x.DeliveryType).HasMaxLength(32);
            entity.Property(x => x.Status).HasMaxLength(40);
            entity.Property(x => x.ExternalReference).HasMaxLength(256);
            entity.Property(x => x.ErrorCode).HasMaxLength(96);
            entity.HasIndex(x => new { x.TenantId, x.IdempotencyKey }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.InvoiceId, x.PackageId, x.AttemptNumber }).IsUnique()
                .HasDatabaseName("IX_marketplace_deliveries_TenantId_InvoiceId_PackageId_AttemptNumber");
            entity.HasOne<Invoice>().WithMany().HasForeignKey(x => new { x.TenantId, x.InvoiceId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PlatformConnection>().WithMany().HasForeignKey(x => new { x.TenantId, x.ConnectionId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ShipmentPackage>().WithMany().HasForeignKey(x => new { x.TenantId, x.PackageId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<MarketplaceDeliveryState>(entity =>
        {
            entity.ToTable("marketplace_delivery_states", "billing");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.ExternalIdempotencyKey).HasMaxLength(256);
            entity.Property(x => x.RequestHash).HasMaxLength(128);
            entity.Property(x => x.DeliveryType).HasMaxLength(32);
            entity.Property(x => x.Status).HasMaxLength(40);
            entity.Property(x => x.ExternalReference).HasMaxLength(256);
            entity.Property(x => x.ErrorCode).HasMaxLength(96);
            entity.Property(x => x.InvoiceLink).HasMaxLength(4096);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasIndex(x => new { x.TenantId, x.InvoiceId, x.PackageId }).IsUnique()
                .HasDatabaseName("IX_marketplace_delivery_states_TenantId_InvoiceId_PackageId");
            entity.HasIndex(x => new { x.TenantId, x.ExternalIdempotencyKey }).IsUnique();
            entity.HasOne<Invoice>().WithMany().HasForeignKey(x => new { x.TenantId, x.InvoiceId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PlatformConnection>().WithMany().HasForeignKey(x => new { x.TenantId, x.ConnectionId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<ShipmentPackage>().WithMany().HasForeignKey(x => new { x.TenantId, x.PackageId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        });
    }
}
