using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

internal static class CatalogModelConfiguration
{
    public static void ConfigureCatalogModels(this ModelBuilder builder)
    {
        ConfigureCatalog(builder);
        ConfigureReferencesAndListings(builder);
        builder.ConfigureSharedReferenceModels();
        builder.ConfigureProductTags();
        ConfigureImports(builder);
        ConfigureInventory(builder);
    }

    private static void ConfigureCatalog(ModelBuilder builder)
    {
        builder.Entity<Product>(entity =>
        {
            entity.ToTable("products", "catalog"); entity.HasKey(x => x.Id); entity.HasAlternateKey(x => new { x.TenantId, x.Id });
            entity.Property(x => x.Title).HasMaxLength(320); entity.Property(x => x.TitleOverride).HasMaxLength(320); entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(24);
            entity.Property(x => x.DefaultListPrice).HasPrecision(19, 4); entity.Property(x => x.DefaultSalePrice).HasPrecision(19, 4);
            // KATALOG-14 D5 step C: the description, category, VAT, warranty and delivery days live on the model only. The old
            // card columns are not mapped (Product's creation values are not stored): "Description" takes its column default
            // ('') on an insert, the others stay NULL, and the old products->categories key is gone (20261129..._ModelFieldCopiesUnmapped).
            // The columns themselves are dropped in step C's second release.
            entity.Property(x => x.Version).IsConcurrencyToken(); entity.HasIndex(x => new { x.TenantId, x.Status, x.UpdatedAt });
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Brand>().WithMany().HasForeignKey(x => new { x.TenantId, x.BrandId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
            // KATALOG-14 D5 step B1 stage 2: every card belongs to a model (its brand's model of its code, or its own "#<card id>"),
            // so FamilyId is NOT NULL in the database (20261127111010_ProductFamilyRequired). A save gives a new card its model
            // before the insert (ProductModelLinkCapture.GiveNewCardsModels) and every delete removes the cards before their model.
            // KATALOG-15: the key carries the tenant, so a card can only be linked to a model of its own tenant. ON DELETE RESTRICT
            // (20261127170948_ProductFamilyRestrict, B1 review): deleting a model that still has a card is refused with
            // restrict_violation (ProductModelLinks.DeleteModelsWithoutCardsAsync runs such a delete again); EF never nulls
            // or cascades a tracked card for it.
            entity.Property(x => x.FamilyId).IsRequired();
            entity.HasOne<ProductModel>().WithMany().HasForeignKey(x => new { x.TenantId, x.FamilyId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
            entity.HasIndex(x => x.FamilyId);
        });
        builder.Entity<ProductModel>(entity =>
        {
            entity.ToTable("product_models", "catalog"); entity.HasKey(x => x.Id); entity.HasAlternateKey(x => new { x.TenantId, x.Id });
            entity.Property(x => x.ModelCode).HasMaxLength(160); entity.Property(x => x.ModelCodeKey).HasMaxLength(160);
            entity.Property(x => x.Title).HasMaxLength(320); entity.Property(x => x.TitleColor).HasMaxLength(120);
            entity.Property(x => x.VatRate).HasPrecision(7, 4); entity.Property(x => x.VatInclusion).HasMaxLength(16);
            entity.Property(x => x.Desi).HasPrecision(19, 4);
            entity.Property(x => x.Version).IsConcurrencyToken();
            // One model per brand and model-code key (owner, 17 Nov 2026: "farklı markalar aynı model kodunu kullanabiliyor");
            // cards without a brand are one brand too (NULLS NOT DISTINCT). The code alone is looked up, not unique.
            entity.HasIndex(x => new { x.TenantId, x.BrandId, x.ModelCodeKey }).IsUnique().AreNullsDistinct(false);
            entity.HasIndex(x => new { x.TenantId, x.ModelCodeKey });
            // A model is derived from its cards: when its tenant or brand goes, it goes too; a model that still has a card is
            // refused (products.FamilyId ON DELETE RESTRICT), so its cards are moved or deleted first (PanelFactoryResetInventory).
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<Brand>().WithMany().HasForeignKey(x => new { x.TenantId, x.BrandId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
            // KATALOG-7: the category is a field of the model, not its identity: a deleted category (the Kategoriler reset)
            // only empties the model's CategoryId, and the model keeps its marketplace links and saved attributes. In the
            // database the key is ON DELETE SET NULL ("CategoryId") (PostgreSQL 15+ column list, written by hand in the
            // migration in place of EF's all-column SET NULL, so the tenant column stays).
            entity.HasOne<Category>().WithMany().HasForeignKey(x => new { x.TenantId, x.CategoryId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<ProductModelAttribute>(entity =>
        {
            entity.ToTable("product_model_attributes", "catalog", table => table.HasCheckConstraint("ck_product_model_attributes_exactly_one_value", "num_nonnulls(\"ValueId\",\"TextValue\",\"NumberValue\",\"BooleanValue\")=1"));
            entity.HasKey(x => x.Id); entity.Property(x => x.NumberValue).HasPrecision(19, 4);
            entity.HasIndex(x => new { x.TenantId, x.ModelId, x.AttributeId, x.ValueId }).IsUnique().AreNullsDistinct(false);
            // Derived from the cards: it goes with its model, and with an attribute or value the panel deletes.
            entity.HasOne<ProductModel>().WithMany().HasForeignKey(x => new { x.TenantId, x.ModelId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<AttributeDefinition>().WithMany().HasForeignKey(x => new { x.TenantId, x.AttributeId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<AttributeValue>().WithMany().HasForeignKey(x => new { x.TenantId, x.ValueId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<Category>(entity =>
        {
            entity.ToTable("categories", "catalog"); entity.HasKey(x => x.Id); entity.HasAlternateKey(x => new { x.TenantId, x.Id });
            entity.Property(x => x.Name).HasMaxLength(160); entity.Property(x => x.NormalizedName).HasMaxLength(160); entity.Property(x => x.Path).HasMaxLength(1024);
            entity.Property(x => x.Version).IsConcurrencyToken();
            // NULLS NOT DISTINCT: two root categories (ParentId null) of one name are a duplicate too; PostgreSQL treats NULLs
            // as distinct by default, so the plain unique index let a root category be opened twice.
            entity.HasIndex(x => new { x.TenantId, x.ParentId, x.NormalizedName }).IsUnique().AreNullsDistinct(false);
            entity.HasOne<Category>().WithMany().HasForeignKey(x => new { x.TenantId, x.ParentId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<Brand>(entity =>
        {
            entity.ToTable("brands", "catalog"); entity.HasKey(x => x.Id); entity.HasAlternateKey(x => new { x.TenantId, x.Id });
            entity.Property(x => x.Name).HasMaxLength(160); entity.Property(x => x.NormalizedName).HasMaxLength(160); entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasIndex(x => new { x.TenantId, x.NormalizedName }).IsUnique(); entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<AttributeDefinition>(entity =>
        {
            entity.ToTable("attribute_definitions", "catalog", table => table.HasCheckConstraint("ck_attribute_definition_data_type", "\"DataType\" IN ('TEXT','NUMBER','SINGLE_SELECT','MULTI_SELECT','BOOLEAN')"));
            entity.HasKey(x => x.Id); entity.HasAlternateKey(x => new { x.TenantId, x.Id }); entity.Property(x => x.Code).HasMaxLength(96); entity.Property(x => x.Name).HasMaxLength(160);
            entity.Property(x => x.DataType).HasConversion(value => AttributeDataTypeWire(value), value => ParseAttributeDataType(value)).HasMaxLength(24);
            entity.Property(x => x.SelectionMode).HasMaxLength(24); entity.Property(x => x.Unit).HasMaxLength(32); entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasIndex(x => new { x.TenantId, x.Code }).IsUnique(); entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<AttributeValue>(entity =>
        {
            entity.ToTable("attribute_values", "catalog"); entity.HasKey(x => x.Id); entity.HasAlternateKey(x => new { x.TenantId, x.Id });
            entity.Property(x => x.Value).HasMaxLength(320); entity.Property(x => x.NormalizedValue).HasMaxLength(320); entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasIndex(x => new { x.TenantId, x.AttributeId, x.NormalizedValue }).IsUnique();
            entity.HasOne<AttributeDefinition>().WithMany().HasForeignKey(x => new { x.TenantId, x.AttributeId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<CategoryAttributeRequirement>(entity =>
        {
            entity.ToTable("category_attribute_requirements", "catalog"); entity.HasKey(x => x.Id); entity.Property(x => x.Version).IsConcurrencyToken();
            entity.Property(x => x.IsPanelScoped).HasDefaultValue(false);
            entity.Property(x => x.Role).HasMaxLength(24).HasDefaultValue("ATTRIBUTE");
            entity.HasIndex(x => new { x.TenantId, x.CategoryId, x.AttributeId }).IsUnique();
            entity.HasOne<Category>().WithMany().HasForeignKey(x => new { x.TenantId, x.CategoryId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<AttributeDefinition>().WithMany().HasForeignKey(x => new { x.TenantId, x.AttributeId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<ProductVariant>(entity =>
        {
            entity.ToTable("product_variants", "catalog"); entity.HasKey(x => x.Id); entity.HasAlternateKey(x => new { x.TenantId, x.Id });
            entity.Property(x => x.SortOrder).HasDefaultValue(0);
            entity.Property(x => x.Sku).HasMaxLength(160); entity.Property(x => x.SkuNormalized).HasMaxLength(160); entity.Property(x => x.Barcode).HasMaxLength(160); entity.Property(x => x.BarcodeNormalized).HasMaxLength(160);
            entity.Property(x => x.OptionSignature).HasMaxLength(512); entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(24); entity.Property(x => x.Version).IsConcurrencyToken();
            entity.Property(x => x.Weight).HasPrecision(19, 4); entity.Property(x => x.Width).HasPrecision(19, 4);
            entity.Property(x => x.Height).HasPrecision(19, 4); entity.Property(x => x.Length).HasPrecision(19, 4);
            entity.Property(x => x.CostPrice).HasPrecision(19, 4); entity.Property(x => x.DefaultListPrice).HasPrecision(19, 4);
            entity.Property(x => x.DefaultSalePrice).HasPrecision(19, 4);
            entity.HasIndex(x => new { x.TenantId, x.ProductId, x.SortOrder }); entity.HasIndex(x => new { x.TenantId, x.SkuNormalized }).IsUnique(); entity.HasIndex(x => new { x.TenantId, x.BarcodeNormalized }).IsUnique();
            // Import matching, family and listing reads filter variants by model code (equality or IN); without it each read
            // scanned the table. Built CONCURRENTLY by migration AddProductVariantModelCodeIndex.
            entity.HasIndex(x => new { x.TenantId, x.ModelCode });
            entity.HasOne<Product>().WithMany().HasForeignKey(x => new { x.TenantId, x.ProductId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<ProductAttributeAssignment>(entity =>
        {
            entity.ToTable("product_attribute_assignments", "catalog", table => table.HasCheckConstraint("ck_product_attribute_assignments_exactly_one_value", "num_nonnulls(\"ValueId\",\"TextValue\",\"NumberValue\",\"BooleanValue\")=1"));
            entity.HasKey(x => x.Id); entity.Property(x => x.NumberValue).HasPrecision(19, 4); entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasOne<Product>().WithMany().HasForeignKey(x => new { x.TenantId, x.ProductId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<ProductVariant>().WithMany().HasForeignKey(x => new { x.TenantId, x.VariantId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<AttributeDefinition>().WithMany().HasForeignKey(x => new { x.TenantId, x.AttributeId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<AttributeValue>().WithMany().HasForeignKey(x => new { x.TenantId, x.ValueId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
            // NULLS NOT DISTINCT: a card-level row (VariantId null) or a text/number/yes-no value (ValueId null) is unique too;
            // with distinct nulls the index let the same attribute be stored twice (VERITABANI-DAGITIM-10).
            entity.HasIndex(x => new { x.TenantId, x.ProductId, x.VariantId, x.AttributeId, x.ValueId }).IsUnique().AreNullsDistinct(false);
        });
        builder.Entity<ProductOption>(entity =>
        {
            entity.ToTable("product_options", "catalog"); entity.HasKey(x => x.Id); entity.HasAlternateKey(x => new { x.TenantId, x.Id });
            entity.Property(x => x.Label).HasMaxLength(160); entity.Property(x => x.NormalizedKey).HasMaxLength(160); entity.HasIndex(x => new { x.TenantId, x.ProductId, x.NormalizedKey }).IsUnique();
            entity.HasOne<Product>().WithMany().HasForeignKey(x => new { x.TenantId, x.ProductId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<ProductOptionValue>(entity =>
        {
            entity.ToTable("product_option_values", "catalog"); entity.HasKey(x => x.Id); entity.HasAlternateKey(x => new { x.TenantId, x.Id });
            entity.Property(x => x.Label).HasMaxLength(160); entity.Property(x => x.NormalizedKey).HasMaxLength(160); entity.HasIndex(x => new { x.TenantId, x.OptionId, x.NormalizedKey }).IsUnique();
            entity.HasOne<ProductOption>().WithMany().HasForeignKey(x => new { x.TenantId, x.OptionId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<VariantOptionValue>(entity =>
        {
            entity.ToTable("variant_option_values", "catalog"); entity.HasKey(x => x.Id); entity.HasIndex(x => new { x.TenantId, x.VariantId, x.OptionId }).IsUnique();
            entity.HasOne<ProductVariant>().WithMany().HasForeignKey(x => new { x.TenantId, x.VariantId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<ProductOptionValue>().WithMany().HasForeignKey(x => new { x.TenantId, x.OptionValueId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<ProductSizeChart>(entity =>
        {
            entity.ToTable("product_size_charts", "catalog"); entity.HasKey(x => x.Id);
            entity.HasIndex(x => new { x.TenantId, x.ProductId }).IsUnique();
            entity.Property(x => x.MeasurementsJson).HasColumnType("jsonb");
            entity.HasOne<Product>().WithMany().HasForeignKey(x => new { x.TenantId, x.ProductId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<FileAsset>().WithMany().HasForeignKey(x => x.FileAssetId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne<FileAsset>().WithMany().HasForeignKey(x => x.LastGeneratedAssetId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<ProductModelSizeChart>(entity =>
        {
            entity.ToTable("product_model_size_charts", "catalog"); entity.HasKey(x => x.Id);
            entity.HasIndex(x => new { x.TenantId, x.ModelId }).IsUnique();
            entity.Property(x => x.MeasurementsJson).HasColumnType("jsonb");
            // Derived from the cards' charts: it goes with its model.
            entity.HasOne<ProductModel>().WithMany().HasForeignKey(x => new { x.TenantId, x.ModelId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
            // KATALOG-14 phase D4: the model's chart picture, as a card chart's (a deleted file leaves no chart).
            entity.HasOne<FileAsset>().WithMany().HasForeignKey(x => x.FileAssetId).OnDelete(DeleteBehavior.SetNull);
        });
        builder.Entity<AiUsageLog>(entity =>
        {
            entity.ToTable("ai_usage_logs", "ops"); entity.HasKey(x => x.Id);
            entity.HasIndex(x => new { x.TenantId, x.CreatedAt });
            entity.Property(x => x.Feature).HasMaxLength(48); entity.Property(x => x.SubjectType).HasMaxLength(48);
            entity.Property(x => x.SubjectLabel).HasMaxLength(200); entity.Property(x => x.Model).HasMaxLength(80);
            entity.Property(x => x.Status).HasMaxLength(24); entity.Property(x => x.Error).HasMaxLength(500);
            entity.Property(x => x.CostUsd).HasPrecision(12, 6);
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<ProductMedia>(entity =>
        {
            entity.ToTable("product_media", "catalog"); entity.HasKey(x => x.Id); entity.Property(x => x.MediaRole).HasMaxLength(32); entity.Property(x => x.Status).HasMaxLength(24);
            // NULLS NOT DISTINCT: two card-level pictures (VariantId null) cannot share a place either (VERITABANI-DAGITIM-10);
            // the upload and reorder endpoints already treat the place as unique (temporary negative places while reordering).
            entity.HasIndex(x => new { x.TenantId, x.ProductId, x.VariantId, x.SortOrder }).IsUnique().AreNullsDistinct(false);
            entity.HasOne<Product>().WithMany().HasForeignKey(x => new { x.TenantId, x.ProductId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<ProductVariant>().WithMany().HasForeignKey(x => new { x.TenantId, x.VariantId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<FileAsset>().WithMany().HasForeignKey(x => x.FileAssetId).OnDelete(DeleteBehavior.Restrict);
            // KATALOG-15: as products.FamilyId, tenant-scoped, ON DELETE SET NULL ("FamilyId") in the database.
            entity.HasOne<ProductModel>().WithMany().HasForeignKey(x => new { x.TenantId, x.FamilyId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.SetNull);
            entity.HasIndex(x => x.FamilyId);
        });
    }

    private static void ConfigureReferencesAndListings(ModelBuilder builder)
    {
        builder.Entity<PlatformConnection>(entity =>
        {
            entity.ToTable("platform_connections", "integration"); entity.HasKey(x => x.Id); entity.HasAlternateKey(x => new { x.TenantId, x.Id });
            entity.Property(x => x.PlatformCode).HasMaxLength(64); entity.Property(x => x.Environment).HasMaxLength(24);
            entity.Property(x => x.DisplayName).HasMaxLength(160); entity.Property(x => x.ExternalStoreId).HasMaxLength(256);
            entity.Property(x => x.Status).HasMaxLength(24); entity.Property(x => x.ApiVersion).HasMaxLength(64);
            entity.Property(x => x.LastErrorClass).HasMaxLength(32);
            entity.HasIndex(x => x.PublicId).IsUnique(); entity.HasIndex(x => new { x.TenantId, x.PlatformCode, x.Environment, x.ExternalStoreId }).IsUnique().HasFilter("\"Status\" <> 'DELETED'"); entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<ReferenceSnapshot>(entity =>
        {
            entity.ToTable("reference_snapshots", "integration"); entity.HasKey(x => x.Id); entity.HasAlternateKey(x => new { x.TenantId, x.Id });
            entity.Property(x => x.ResourceType).HasMaxLength(64); entity.Property(x => x.ScopeExternalId).HasMaxLength(512);
            entity.Property(x => x.ContentHash).HasMaxLength(128);
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.ResourceType, x.ScopeExternalId, x.ContentHash }).IsUnique(); entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.ResourceType, x.ScopeExternalId, x.IsCurrent });
            entity.HasOne<PlatformConnection>().WithMany().HasForeignKey(x => new { x.TenantId, x.ConnectionId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<ReferenceItem>(entity =>
        {
            entity.ToTable("reference_items", "integration"); entity.HasKey(x => x.Id); entity.Property(x => x.ResourceType).HasMaxLength(64);
            entity.Property(x => x.ExternalId).HasMaxLength(256); entity.Property(x => x.NormalizedName).HasMaxLength(320);
            entity.Property(x => x.Path).HasMaxLength(1024); entity.Property(x => x.PayloadHash).HasMaxLength(128);
            entity.HasIndex(x => new { x.TenantId, x.SnapshotId, x.ResourceType, x.ExternalId }).IsUnique(); entity.HasIndex(x => new { x.TenantId, x.SnapshotId, x.ParentExternalId });
            // Brand search (BrandReferenceReader.SearchBrandsAsync): name prefixes in byte order, and name fragments
            // through trigrams. Both are built CONCURRENTLY by migration AddBrandReferenceSearchIndexes.
            entity.HasIndex(x => new { x.TenantId, x.SnapshotId, x.NormalizedName }, "IX_reference_items_brand_name_prefix").UseCollation(null!, null!, "C").HasFilter("\"ResourceType\" = 'BRANDS'");
            entity.HasIndex(x => x.NormalizedName, "IX_reference_items_brand_name_trigram").HasMethod("gin").HasOperators("gin_trgm_ops").HasFilter("\"ResourceType\" = 'BRANDS'");
            entity.HasOne<ReferenceSnapshot>().WithMany().HasForeignKey(x => new { x.TenantId, x.SnapshotId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<CatalogMapping>().UseTpcMappingStrategy();
        ConfigureMapping<CategoryMapping>(builder, "category_mappings"); ConfigureMapping<BrandMapping>(builder, "brand_mappings");
        builder.Entity<BrandMapping>().Property(x => x.Source).HasMaxLength(16).HasDefaultValue(MappingSources.Manual);
        ConfigureAttributeMapping(builder); ConfigureAttributeValueMapping(builder);
        builder.Entity<MarketplaceProductLink>(entity =>
        {
            entity.ToTable("marketplace_product_links", "catalog"); entity.HasKey(x => x.Id);
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.ExternalId }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.ProductId }).IsUnique();
            entity.Property(x => x.LastImportedPayloadHash).HasMaxLength(128);
            entity.Property(x => x.SyncStatus).HasMaxLength(32).HasDefaultValue("SYNCED");
            entity.Property(x => x.DirtyFieldsJson).HasColumnType("jsonb"); entity.Property(x => x.LastError).HasMaxLength(1024);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasOne<Product>().WithMany().HasForeignKey(x => new { x.TenantId, x.ProductId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<MarketplaceModelLink>(entity =>
        {
            entity.ToTable("marketplace_model_links", "catalog"); entity.HasKey(x => x.Id);
            entity.Property(x => x.ExternalId).HasMaxLength(256); entity.Property(x => x.ExternalCode).HasMaxLength(256); entity.Property(x => x.Version).IsConcurrencyToken();
            // One listing per model and connection; one marketplace product may hold more than one model (never merged here).
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.ModelId }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.ExternalId });
            entity.HasOne<ProductModel>().WithMany().HasForeignKey(x => new { x.TenantId, x.ModelId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<MarketplaceKnownListingValue>(entity =>
        {
            // MarketplaceKnownListingValues. No key to the connection (as marketplace_model_links): the connection data
            // deletes remove its rows by name. The variant key cascades, so no variant delete (old code included) is held
            // up by it and no row outlives its variant.
            entity.ToTable("marketplace_known_listing_values", "catalog"); entity.HasKey(x => x.Id);
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.VariantId }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.VariantId });
            entity.Property(x => x.TitleSource).HasMaxLength(16); entity.Property(x => x.DescriptionSource).HasMaxLength(16); entity.Property(x => x.DesiSource).HasMaxLength(16);
            entity.Property(x => x.Desi).HasPrecision(19, 4); entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasOne<ProductVariant>().WithMany().HasForeignKey(x => new { x.TenantId, x.VariantId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<MarketplaceVariantLink>(entity =>
        {
            entity.ToTable("marketplace_variant_links", "catalog"); entity.HasKey(x => x.Id);
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.ExternalId }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.VariantId }).IsUnique();
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.Property(x => x.HealthStatus).HasMaxLength(32); entity.Property(x => x.HealthReason).HasMaxLength(200); entity.Property(x => x.LastLookupOutcome).HasMaxLength(16);
            entity.Property(x => x.SaleState).HasMaxLength(16); entity.Property(x => x.SaleStateReason).HasMaxLength(32);
            entity.Property(x => x.PanelSaleRequest).HasMaxLength(16);
            entity.HasOne<ProductVariant>().WithMany().HasForeignKey(x => new { x.TenantId, x.VariantId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<MarketplaceListingState>(entity =>
        {
            entity.ToTable("marketplace_listing_states", "catalog"); entity.HasKey(x => x.Id); entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.VariantId }).IsUnique(); entity.Property(x => x.Version).IsConcurrencyToken();
        });
        builder.Entity<ExternalIdentifierAlias>(entity =>
        {
            entity.ToTable("external_identifier_aliases", "catalog"); entity.HasKey(x => x.Id); entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.EntityType, x.ExternalId }).IsUnique();
        });
        builder.Entity<ChannelListingProfile>(entity =>
        {
            entity.ToTable("channel_listing_profiles", "catalog"); entity.HasKey(x => x.Id); entity.HasAlternateKey(x => new { x.TenantId, x.Id });
            entity.Property(x => x.VatOverride).HasPrecision(7, 4); entity.Property(x => x.Source).HasMaxLength(32);
            entity.Property(x => x.RemoteAttributesJson).HasColumnType("jsonb");
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.ProductId }).IsUnique();
            entity.HasOne<Product>().WithMany().HasForeignKey(x => new { x.TenantId, x.ProductId }).HasPrincipalKey(x => new { x.TenantId, x.Id })
                .OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<ChannelListingVariant>(entity =>
        {
            entity.ToTable("channel_listing_variants", "catalog"); entity.HasKey(x => x.Id);
            entity.HasIndex(x => new { x.TenantId, x.ProfileId, x.VariantId }).IsUnique();
            entity.HasOne<ChannelListingProfile>().WithMany().HasForeignKey(x => new { x.TenantId, x.ProfileId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<ChannelListingAttribute>(entity =>
        {
            entity.ToTable("channel_listing_attributes", "catalog"); entity.HasKey(x => x.Id);
            entity.HasIndex(x => new { x.TenantId, x.ProfileId, x.AttributeId }).IsUnique();
            entity.HasOne<ChannelListingProfile>().WithMany().HasForeignKey(x => new { x.TenantId, x.ProfileId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<ChannelMediaOrder>(entity =>
        {
            entity.ToTable("channel_media_order", "catalog"); entity.HasKey(x => x.Id);
            entity.HasIndex(x => new { x.TenantId, x.ProfileId, x.MediaId, x.SortOrder }).IsUnique();
            entity.HasOne<ChannelListingProfile>().WithMany().HasForeignKey(x => new { x.TenantId, x.ProfileId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
        });
    }

    private static void ConfigureImports(ModelBuilder builder)
    {
        builder.Entity<ProductImportSession>(entity =>
        {
            entity.ToTable("product_import_sessions", "catalog"); entity.HasKey(x => x.Id); entity.HasAlternateKey(x => new { x.TenantId, x.Id });
            entity.Property(x => x.Phase).HasMaxLength(24); entity.Property(x => x.NextCursor).HasMaxLength(2048); entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasIndex(x => new { x.TenantId, x.JobId }).IsUnique(); entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.Phase });
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PlatformConnection>().WithMany().HasForeignKey(x => new { x.TenantId, x.ConnectionId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<ProductImportStagingRecord>(entity =>
        {
            entity.ToTable("product_import_staging_records", "catalog"); entity.HasKey(x => x.Id); entity.HasAlternateKey(x => new { x.TenantId, x.Id });
            entity.Property(x => x.ModelKey).HasMaxLength(256); entity.Property(x => x.ExternalProductId).HasMaxLength(256);
            entity.Property(x => x.SnapshotHash).HasMaxLength(128); entity.Property(x => x.SnapshotJson).HasColumnType("jsonb");
            entity.Property(x => x.State).HasMaxLength(16); entity.Property(x => x.ErrorSummary).HasMaxLength(2_000);
            entity.HasIndex(x => new { x.TenantId, x.JobId, x.State, x.ReceivedOrder }); entity.HasIndex(x => new { x.TenantId, x.JobId, x.ModelKey, x.State });
            entity.HasIndex(x => new { x.TenantId, x.JobId, x.ExternalProductId, x.SnapshotHash }).IsUnique();
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PlatformConnection>().WithMany().HasForeignKey(x => new { x.TenantId, x.ConnectionId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<CatalogStructureRun>(entity =>
        {
            entity.ToTable("catalog_structure_runs", "catalog"); entity.HasKey(x => x.Id); entity.HasAlternateKey(x => new { x.TenantId, x.Id });
            entity.Property(x => x.Mode).HasMaxLength(16); entity.Property(x => x.Status).HasMaxLength(16);
            entity.Property(x => x.ErrorSummary).HasMaxLength(1000); entity.Property(x => x.ReportJson).HasColumnType("jsonb");
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.CreatedAt });
            entity.HasOne<Tenant>().WithMany().HasForeignKey(x => x.TenantId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PlatformConnection>().WithMany().HasForeignKey(x => new { x.TenantId, x.ConnectionId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<ImportSession>(entity =>
        {
            entity.ToTable("import_sessions", "catalog"); entity.HasKey(x => x.Id); entity.HasAlternateKey(x => new { x.TenantId, x.Id });
            entity.Property(x => x.SourceType)
                .HasConversion(value => value.ToString().ToUpperInvariant(), value => Enum.Parse<ImportSourceType>(value, true)).HasMaxLength(24);
            entity.Property(x => x.Status).HasConversion(value => ImportStatusWire(value), value => ParseImportStatus(value)).HasMaxLength(32);
            entity.Property(x => x.Version).IsConcurrencyToken(); entity.HasIndex(x => new { x.TenantId, x.Status });
        });
        builder.Entity<ImportColumnProfile>(entity =>
        {
            entity.ToTable("import_column_profiles", "catalog"); entity.HasKey(x => x.Id); entity.HasAlternateKey(x => new { x.TenantId, x.Id }); entity.Property(x => x.Name).HasMaxLength(160); entity.Property(x => x.Version).IsConcurrencyToken();
        });
        builder.Entity<ImportColumnMapping>(entity =>
        {
            entity.ToTable("import_column_mappings", "catalog"); entity.HasKey(x => x.Id);
            entity.HasIndex(x => new { x.TenantId, x.ProfileId, x.SourceColumn }).IsUnique();
            entity.HasOne<ImportColumnProfile>().WithMany().HasForeignKey(x => new { x.TenantId, x.ProfileId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<ImportStagingRecord>(entity =>
        {
            entity.ToTable("import_staging_records", "catalog"); entity.HasKey(x => x.Id); entity.HasAlternateKey(x => new { x.TenantId, x.Id });
            entity.Property(x => x.RowHash).HasMaxLength(128); entity.Property(x => x.ReviewStatus).HasMaxLength(32);
            entity.HasIndex(x => new { x.TenantId, x.SessionId, x.RowNumber }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.SessionId, x.ExternalRecordId }).IsUnique();
            entity.HasOne<ImportSession>().WithMany().HasForeignKey(x => new { x.TenantId, x.SessionId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<ImportMatchCandidate>(entity =>
        {
            entity.ToTable("import_match_candidates", "catalog"); entity.HasKey(x => x.Id); entity.HasAlternateKey(x => new { x.TenantId, x.Id });
            entity.Property(x => x.MatchRule).HasMaxLength(48); entity.Property(x => x.Status).HasMaxLength(32);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasIndex(x => new { x.TenantId, x.SessionId, x.StagingRecordId, x.VariantId });
        });
        builder.Entity<ImportDecision>(entity =>
        {
            entity.ToTable("import_decisions", "catalog"); entity.HasKey(x => x.Id);
            entity.Property(x => x.Decision).HasConversion<string>().HasMaxLength(16); entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasIndex(x => new { x.TenantId, x.CandidateId }).IsUnique();
            entity.HasOne<ImportMatchCandidate>().WithMany().HasForeignKey(x => new { x.TenantId, x.CandidateId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<FieldProvenance>(entity =>
        {
            entity.ToTable("field_provenance", "catalog"); entity.HasKey(x => x.Id); entity.Property(x => x.FieldName).HasMaxLength(96);
            entity.Property(x => x.ValueHash).HasMaxLength(128);
            entity.HasIndex(x => new { x.TenantId, x.SessionId, x.ProductId, x.VariantId, x.FieldName, x.StagingRecordId }).IsUnique();
        });
    }

    private static void ConfigureInventory(ModelBuilder builder)
    {
        builder.Entity<ConnectionInventoryPolicy>(entity =>
        {
            entity.ToTable("connection_inventory_policies", "inventory"); entity.HasKey(x => x.Id);
            entity.Property(x => x.DefaultSafetyStock).HasPrecision(19, 4); entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId }).IsUnique();
        });
        builder.Entity<InventoryLocation>(entity =>
        {
            entity.ToTable("inventory_locations", "inventory"); entity.HasKey(x => x.Id); entity.HasAlternateKey(x => new { x.TenantId, x.Id });
            entity.Property(x => x.Code).HasMaxLength(64); entity.Property(x => x.Name).HasMaxLength(160);
            entity.Property(x => x.Status).HasMaxLength(24); entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasIndex(x => new { x.TenantId, x.Code }).IsUnique();
        });
        builder.Entity<ConnectionLocationMapping>(entity =>
        {
            entity.ToTable("connection_location_mappings", "inventory"); entity.HasKey(x => x.Id);
            entity.Property(x => x.ExternalLocationId).HasMaxLength(256); entity.Property(x => x.Status).HasMaxLength(24);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.ExternalLocationId }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.LocationId }).IsUnique();
            entity.HasOne<InventoryLocation>().WithMany().HasForeignKey(x => new { x.TenantId, x.LocationId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<InventoryItem>(entity =>
        {
            entity.ToTable("inventory_items", "inventory",
                table =>
                    table.HasCheckConstraint("ck_inventory_items_projection",
                        "\"Reserved\" >= 0 AND \"Available\" = greatest(0,\"OnHand\"-\"Reserved\")"));
            entity.HasKey(x => x.Id); entity.HasAlternateKey(x => new { x.TenantId, x.Id });
            entity.Property(x => x.LocationCode).HasMaxLength(64); entity.Property(x => x.OnHand).HasPrecision(19, 4);
            entity.Property(x => x.Reserved).HasPrecision(19, 4); entity.Property(x => x.Available).HasPrecision(19, 4);
            entity.Property(x => x.ObservedRemoteQuantity).HasPrecision(19, 4); entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasIndex(x => new { x.TenantId, x.VariantId, x.LocationCode }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.Available }); entity.HasIndex(x => new { x.TenantId, x.ObservedRemoteAt });
            entity.HasOne<ProductVariant>().WithMany().HasForeignKey(x => new { x.TenantId, x.VariantId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<StockLedgerEntry>(entity =>
        {
            entity.ToTable("stock_ledger_entries", "inventory"); entity.HasKey(x => x.Id); entity.Property(x => x.QuantityDelta).HasPrecision(19, 4);
            entity.Property(x => x.MovementType).HasMaxLength(48); entity.Property(x => x.SourceType).HasMaxLength(48);
            entity.Property(x => x.IdempotencyKey).HasMaxLength(256); entity.Property(x => x.CorrelationId).HasMaxLength(128);
            entity.HasIndex(x => new { x.TenantId, x.IdempotencyKey }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.InventoryItemId, x.OccurredAt, x.Id });
            entity.HasIndex(x => new { x.TenantId, x.OccurredAt, x.Id }).IsDescending(false, true, true);
            entity.HasIndex(x => new { x.TenantId, x.SourceType, x.SourceId });
            entity.HasOne<InventoryItem>().WithMany().HasForeignKey(x => new { x.TenantId, x.InventoryItemId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<StockReservation>(entity =>
        {
            entity.ToTable("stock_reservations", "inventory", table => table.HasCheckConstraint("ck_stock_reservation_quantity", "\"Quantity\" > 0"));
            entity.HasKey(x => x.Id); entity.Property(x => x.Quantity).HasPrecision(19, 4);
            entity.Property(x => x.Status).HasConversion<string>().HasMaxLength(24); entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasIndex(x => new { x.TenantId, x.SourceType, x.SourceId, x.InventoryItemId }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.Status, x.ExpiresAt });
            entity.HasOne<InventoryItem>().WithMany().HasForeignKey(x => new { x.TenantId, x.InventoryItemId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<ChannelOffer>(entity =>
        {
            entity.ToTable("channel_offers", "inventory",
                table =>
                    {
                        table.HasCheckConstraint("ck_channel_offer_prices",
                        "\"ListPrice\" >= \"SalePrice\" AND \"ListPrice\" >= 0 AND \"SalePrice\" >= 0");
                        table.HasCheckConstraint("ck_channel_offer_currency", "char_length(\"Currency\")=3");
                    });
            entity.HasKey(x => x.Id); entity.HasAlternateKey(x => new { x.TenantId, x.Id });
            entity.Property(x => x.ListPrice).HasPrecision(19, 4); entity.Property(x => x.SalePrice).HasPrecision(19, 4);
            entity.Property(x => x.Currency).HasColumnType("char(3)"); entity.Property(x => x.VatRate).HasPrecision(7, 4);
            entity.Property(x => x.SafetyStock).HasPrecision(19, 4); entity.Property(x => x.LastSentCode).HasMaxLength(256);
            entity.Property(x => x.LastSentQuantity).HasPrecision(19, 4); entity.Property(x => x.LastSentSalePrice).HasPrecision(19, 4);
            entity.Property(x => x.LastSentListPrice).HasPrecision(19, 4); entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.VariantId }).IsUnique();
            entity.HasOne<ProductVariant>().WithMany().HasForeignKey(x => new { x.TenantId, x.VariantId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<ChannelInventoryObservation>(entity =>
        {
            entity.ToTable("channel_inventory_observations", "inventory"); entity.HasKey(x => x.Id);
            entity.Property(x => x.ExternalLocationId).HasMaxLength(256); entity.Property(x => x.Quantity).HasPrecision(19, 4);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.VariantId, x.ExternalLocationId }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.ObservedAt });
            entity.HasOne<ProductVariant>().WithMany().HasForeignKey(x => new { x.TenantId, x.VariantId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<InventoryLocation>().WithMany().HasForeignKey(x => new { x.TenantId, x.LocationId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        });
        builder.Entity<MarketplaceComparisonRun>(entity =>
        {
            entity.ToTable("marketplace_comparison_runs", "catalog"); entity.HasKey(x => x.Id); entity.HasAlternateKey(x => new { x.TenantId, x.Id });
            entity.Property(x => x.Scope).HasMaxLength(16); entity.Property(x => x.Fields).HasMaxLength(512); entity.Property(x => x.ScopeModelIds).HasColumnType("text");
            entity.Property(x => x.Status).HasMaxLength(16); entity.Property(x => x.NextCursor).HasMaxLength(2048); entity.Property(x => x.Error).HasMaxLength(1000);
            entity.Property(x => x.Purpose).HasMaxLength(16);
            entity.Property(x => x.Version).IsConcurrencyToken();
            // A connection's runs of one purpose (the nightly read and proof beside the owner's own; the retention groups by it).
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.Purpose });
            // The runs of a connection, newest first (the screen's list, the "one at a time" check and the retention).
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.CreatedAt });
            // One open run per connection: a second start that slipped past the service's check fails here.
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId }).IsUnique().HasFilter("\"Status\" IN ('PENDING', 'RUNNING')").HasDatabaseName("ux_marketplace_comparison_runs_open");
        });
        builder.Entity<MarketplaceComparisonRow>(entity =>
        {
            entity.ToTable("marketplace_comparison_rows", "catalog"); entity.HasKey(x => x.Id);
            entity.Property(x => x.Outcome).HasMaxLength(32); entity.Property(x => x.Field).HasMaxLength(32); entity.Property(x => x.Direction).HasMaxLength(32);
            entity.Property(x => x.ModelCode).HasMaxLength(256); entity.Property(x => x.Sku).HasMaxLength(256); entity.Property(x => x.Barcode).HasMaxLength(256);
            entity.Property(x => x.Title).HasMaxLength(512); entity.Property(x => x.PanelValue).HasMaxLength(4000); entity.Property(x => x.MarketplaceValue).HasMaxLength(4000);
            entity.Property(x => x.Difference).HasPrecision(19, 4); entity.Property(x => x.Note).HasMaxLength(512); entity.Property(x => x.ExternalCode).HasMaxLength(256); entity.Property(x => x.RelatedVariantIds).HasMaxLength(4000);
            entity.Property(x => x.Brand).HasMaxLength(256); entity.Property(x => x.Colour).HasMaxLength(256); entity.Property(x => x.Size).HasMaxLength(256);
            entity.Property(x => x.Cells).HasColumnType("text"); entity.Property(x => x.DifferingFields).HasMaxLength(512);
            entity.HasIndex(x => new { x.TenantId, x.RunId, x.Outcome, x.Field });
            entity.HasOne<MarketplaceComparisonRun>().WithMany().HasForeignKey(x => new { x.TenantId, x.RunId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<MarketplaceComparisonSamePage>(entity =>
        {
            entity.ToTable("marketplace_comparison_same_pages", "catalog"); entity.HasKey(x => x.Id);
            entity.Property(x => x.Entries).HasColumnType("text");
            entity.HasIndex(x => new { x.TenantId, x.RunId });
            entity.HasOne<MarketplaceComparisonRun>().WithMany().HasForeignKey(x => new { x.TenantId, x.RunId }).HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Cascade);
        });
        builder.Entity<ChannelPriceHistory>(entity =>
        {
            entity.ToTable("channel_price_history", "inventory"); entity.HasKey(x => x.Id); entity.Property(x => x.ListPrice).HasPrecision(19, 4);
            entity.Property(x => x.SalePrice).HasPrecision(19, 4); entity.Property(x => x.Currency).HasColumnType("char(3)");
            entity.HasIndex(x => new { x.TenantId, x.OfferId, x.PriceVersion }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.EffectiveAt, x.Id }).IsDescending(false, true, true);
            entity.HasOne<ChannelOffer>().WithMany().HasForeignKey(x => new { x.TenantId, x.OfferId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id }).OnDelete(DeleteBehavior.Restrict);
        });
    }

    private static void ConfigureMapping<TMapping>(ModelBuilder builder, string tableName) where TMapping : CatalogMapping
    {
        builder.Entity<TMapping>(entity =>
        {
            entity.ToTable(tableName, "catalog"); entity.Property(x => x.ScopeExternalId).HasMaxLength(512);
            entity.Property(x => x.ExternalId).HasMaxLength(256); entity.Property(x => x.Status).HasMaxLength(24);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.LocalId, x.ScopeExternalId }).IsUnique();
        });
    }

    private static void ConfigureAttributeMapping(ModelBuilder builder)
    {
        builder.Entity<AttributeMapping>(entity =>
        {
            entity.ToTable("attribute_mappings", "catalog"); entity.Property(x => x.ScopeExternalId).HasMaxLength(512);
            entity.Property(x => x.ExternalId).HasMaxLength(256); entity.Property(x => x.Status).HasMaxLength(24);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.Property(x => x.Source).HasMaxLength(16).HasDefaultValue(MappingSources.Manual);
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.LocalId, x.ScopeExternalId, x.ExternalId }).IsUnique().HasDatabaseName("UX_attribute_mappings_local_remote_scope");
            // One panel attribute per marketplace field of a category (owner, 17 Dec 2026): two would send two values for one field.
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.ScopeExternalId, x.ExternalId }).IsUnique().HasDatabaseName("UX_attribute_mappings_field");
        });
        builder.Entity<AttributeMappingTemplate>(entity =>
        {
            entity.ToTable("attribute_mapping_templates", "catalog"); entity.HasKey(x => x.Id);
            entity.Property(x => x.ExternalAttributeId).HasMaxLength(256); entity.Property(x => x.Role).HasMaxLength(24); entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.ExternalAttributeId, x.LocalAttributeId }).IsUnique();
        });
        builder.Entity<AttributeValueMappingTemplate>(entity =>
        {
            entity.ToTable("attribute_value_mapping_templates", "catalog"); entity.HasKey(x => x.Id);
            entity.Property(x => x.ExternalAttributeId).HasMaxLength(256); entity.Property(x => x.ExternalValueId).HasMaxLength(256); entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.ExternalAttributeId, x.LocalValueId }).IsUnique();
        });
        builder.Entity<ConnectionAttributeDefault>(entity =>
        {
            entity.ToTable("connection_attribute_defaults", "catalog"); entity.HasKey(x => x.Id);
            entity.Property(x => x.ExternalAttributeId).HasMaxLength(256); entity.Property(x => x.AttributeName).HasMaxLength(256);
            entity.Property(x => x.ExternalValueId).HasMaxLength(256); entity.Property(x => x.ValueName).HasMaxLength(320); entity.Property(x => x.CustomValue).HasMaxLength(320); entity.Property(x => x.SourceField).HasMaxLength(32);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.ExternalAttributeId }).IsUnique();
        });
        builder.Entity<MappingTemplateDismissal>(entity =>
        {
            entity.ToTable("mapping_template_dismissals", "catalog"); entity.HasKey(x => x.Id);
            entity.Property(x => x.Kind).HasMaxLength(16); entity.Property(x => x.ScopeExternalId).HasMaxLength(512);
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.Kind, x.ScopeExternalId, x.LocalId }).IsUnique();
        });
    }

    private static void ConfigureAttributeValueMapping(ModelBuilder builder)
    {
        builder.Entity<AttributeValueMapping>(entity =>
        {
            entity.ToTable("attribute_value_mappings", "catalog"); entity.Property(x => x.ScopeExternalId).HasMaxLength(512);
            entity.Property(x => x.ExternalId).HasMaxLength(256); entity.Property(x => x.Status).HasMaxLength(24);
            entity.Property(x => x.Version).IsConcurrencyToken();
            entity.Property(x => x.Source).HasMaxLength(16).HasDefaultValue(MappingSources.Manual);
            entity.HasIndex(x => new { x.TenantId, x.ConnectionId, x.ScopeExternalId, x.LocalId, x.ExternalId }).IsUnique().HasDatabaseName("UX_attribute_value_mappings_local_remote_scope");
        });
    }

    private static string AttributeDataTypeWire(AttributeDataType value) => value switch
    {
        AttributeDataType.Text => "TEXT",
        AttributeDataType.Number => "NUMBER",
        AttributeDataType.SingleSelect => "SINGLE_SELECT",
        AttributeDataType.MultiSelect => "MULTI_SELECT",
        AttributeDataType.Boolean => "BOOLEAN",
        _ => throw new InvalidOperationException("Unknown attribute data type.")
    };

    private static AttributeDataType ParseAttributeDataType(string value) => value switch
    {
        "TEXT" => AttributeDataType.Text,
        "NUMBER" => AttributeDataType.Number,
        "SINGLE_SELECT" => AttributeDataType.SingleSelect,
        "MULTI_SELECT" => AttributeDataType.MultiSelect,
        "BOOLEAN" => AttributeDataType.Boolean,
        _ => throw new InvalidOperationException("Unknown attribute data type value.")
    };

    private static string ImportStatusWire(ImportSessionStatus value) => value switch
    {
        ImportSessionStatus.Created => "CREATED",
        ImportSessionStatus.Fetching => "FETCHING",
        ImportSessionStatus.Matching => "MATCHING",
        ImportSessionStatus.ReviewRequired => "REVIEW_REQUIRED",
        ImportSessionStatus.ReadyToApply => "READY_TO_APPLY",
        ImportSessionStatus.Applying => "APPLYING",
        ImportSessionStatus.Completed => "COMPLETED",
        ImportSessionStatus.PartiallyCompleted => "PARTIALLY_COMPLETED",
        ImportSessionStatus.Failed => "FAILED",
        ImportSessionStatus.Cancelled => "CANCELLED",
        _ => throw new InvalidOperationException("Unknown import status.")
    };

    private static ImportSessionStatus ParseImportStatus(string value) => value switch
    {
        "CREATED" => ImportSessionStatus.Created,
        "FETCHING" => ImportSessionStatus.Fetching,
        "MATCHING" => ImportSessionStatus.Matching,
        "REVIEW_REQUIRED" => ImportSessionStatus.ReviewRequired,
        "READY_TO_APPLY" => ImportSessionStatus.ReadyToApply,
        "APPLYING" => ImportSessionStatus.Applying,
        "COMPLETED" => ImportSessionStatus.Completed,
        "PARTIALLY_COMPLETED" => ImportSessionStatus.PartiallyCompleted,
        "FAILED" => ImportSessionStatus.Failed,
        "CANCELLED" => ImportSessionStatus.Cancelled,
        _ => throw new InvalidOperationException("Unknown import status value.")
    };
}
