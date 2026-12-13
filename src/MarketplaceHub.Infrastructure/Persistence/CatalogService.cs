using System.Data;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// The catalog facade (ICatalogService). The taxonomy (CatalogTaxonomyService), the product views (ProductViewBuilder), the
// publication (CatalogPublicationService), the delete (ProductDeleteService), the marketplace codes
// (ProductMarketplaceCodesService), the bulk edits (CatalogBulkEditService), the product list (CatalogProductQueryService) and
// the product editor (ProductEditorReadService, ProductEditorSaveService) are their own classes, built once here over the same
// DbContext, configuration, cursor codec, count cache, logger and clock.
public sealed partial class CatalogService : ICatalogService
{
    private readonly AppDbContext db;
    private readonly CursorCodec cursors;
    private readonly IConfiguration configuration;
    private readonly TimeProvider timeProvider;
    private readonly IMemoryCache countCache;
    private readonly ILogger<CatalogService>? logger;
    private readonly CatalogTaxonomyService _taxonomy;
    private readonly ProductViewBuilder _viewBuilder;
    private readonly CatalogPublicationService _publication;
    private readonly ProductDeleteService _deletes;
    private readonly ProductMarketplaceCodesService _marketplaceCodes;
    private readonly CatalogBulkEditService _bulkEdits;
    private readonly CatalogProductQueryService _productQueries;
    private readonly ProductEditorReadService _editorReads;
    private readonly ProductEditorSaveService _editorSaves;

    public CatalogService(AppDbContext db, CursorCodec cursors, IConfiguration configuration, TimeProvider timeProvider, IMemoryCache countCache, CategoryRequirementsCache? requirementsCache = null, ILogger<CatalogService>? logger = null)
    {
        this.db = db;
        this.cursors = cursors;
        this.configuration = configuration;
        this.timeProvider = timeProvider;
        this.countCache = countCache;
        this.logger = logger;
        _taxonomy = new(db, cursors, timeProvider, requirementsCache);
        _viewBuilder = new(db);
        _publication = new(db, configuration, timeProvider);
        _deletes = new(db, timeProvider);
        _marketplaceCodes = new(db, timeProvider);
        _bulkEdits = new(db, timeProvider);
        _productQueries = new(db, cursors, countCache, _viewBuilder, logger);
        _editorReads = new(db, _viewBuilder);
        _editorSaves = new(db, timeProvider, _deletes, _editorReads);
    }

    public Task<PageResult<CategoryView>> ListCategoriesAsync(Guid tenantId, int limit, string? after, CancellationToken cancellationToken) =>
        _taxonomy.ListCategoriesAsync(tenantId, limit, after, cancellationToken);

    public Task<ServiceResult<CategoryView>> CreateCategoryAsync(Guid tenantId, CreateCategoryCommand command, CancellationToken cancellationToken) =>
        _taxonomy.CreateCategoryAsync(tenantId, command, cancellationToken);

    public Task<ServiceResult<CategoryView>> GetCategoryAsync(Guid tenantId, Guid id, CancellationToken cancellationToken) =>
        _taxonomy.GetCategoryAsync(tenantId, id, cancellationToken);

    public Task<ServiceResult<CategoryView>> UpdateCategoryAsync(Guid tenantId, Guid id, long expectedVersion, UpdateCategoryCommand command, CancellationToken cancellationToken) =>
        _taxonomy.UpdateCategoryAsync(tenantId, id, expectedVersion, command, cancellationToken);

    public Task<PageResult<BrandView>> ListBrandsAsync(Guid tenantId, int limit, string? after, CancellationToken cancellationToken) =>
        _taxonomy.ListBrandsAsync(tenantId, limit, after, cancellationToken);

    public Task<ServiceResult<BrandView>> CreateBrandAsync(Guid tenantId, CreateBrandCommand command, CancellationToken cancellationToken) =>
        _taxonomy.CreateBrandAsync(tenantId, command, cancellationToken);

    public Task<ServiceResult<BrandView>> GetBrandAsync(Guid tenantId, Guid id, CancellationToken cancellationToken) =>
        _taxonomy.GetBrandAsync(tenantId, id, cancellationToken);

    public Task<ServiceResult<BrandView>> UpdateBrandAsync(Guid tenantId, Guid id, long expectedVersion, UpdateBrandCommand command, CancellationToken cancellationToken) =>
        _taxonomy.UpdateBrandAsync(tenantId, id, expectedVersion, command, cancellationToken);

    public Task<PageResult<AttributeView>> ListAttributesAsync(Guid tenantId, int limit, string? after, CancellationToken cancellationToken) =>
        _taxonomy.ListAttributesAsync(tenantId, limit, after, cancellationToken);

    public Task<ServiceResult<AttributeView>> CreateAttributeAsync(Guid tenantId, CreateAttributeCommand command, CancellationToken cancellationToken) =>
        _taxonomy.CreateAttributeAsync(tenantId, command, cancellationToken);

    public Task<ServiceResult<AttributeView>> RenameAttributeAsync(Guid tenantId, Guid attributeId, long expectedVersion, RenameAttributeCommand command, CancellationToken cancellationToken) =>
        _taxonomy.RenameAttributeAsync(tenantId, attributeId, expectedVersion, command, cancellationToken);

    public Task<ServiceResult<AttributeView>> DeactivateAttributeAsync(Guid tenantId, Guid attributeId, long expectedVersion, CancellationToken cancellationToken) =>
        _taxonomy.DeactivateAttributeAsync(tenantId, attributeId, expectedVersion, cancellationToken);

    public Task<ServiceResult<AttributeView>> AddAttributeValuesAsync(Guid tenantId, Guid attributeId, IReadOnlyList<CreateAttributeValueCommand> values, CancellationToken cancellationToken) =>
        _taxonomy.AddAttributeValuesAsync(tenantId, attributeId, values, cancellationToken);

    public Task<ServiceResult<IReadOnlyList<Guid>>> UsedAttributeValueIdsAsync(Guid tenantId, Guid attributeId, CancellationToken cancellationToken) =>
        _taxonomy.UsedAttributeValueIdsAsync(tenantId, attributeId, cancellationToken);

    public Task<ServiceResult<AttributeView>> DeactivateAttributeValueAsync(Guid tenantId, Guid attributeId, Guid valueId, CancellationToken cancellationToken) =>
        _taxonomy.DeactivateAttributeValueAsync(tenantId, attributeId, valueId, cancellationToken);

    public Task<ServiceResult<AttributeView>> UpdateAttributeValueAsync(Guid tenantId, Guid attributeId, Guid valueId, long expectedVersion, UpdateAttributeValueCommand command, CancellationToken cancellationToken) =>
        _taxonomy.UpdateAttributeValueAsync(tenantId, attributeId, valueId, expectedVersion, command, cancellationToken);

    public Task<ServiceResult<AttributeView>> ReorderAttributeValuesAsync(Guid tenantId, Guid attributeId, long expectedVersion, ReorderAttributeValuesCommand command, CancellationToken cancellationToken) =>
        _taxonomy.ReorderAttributeValuesAsync(tenantId, attributeId, expectedVersion, command, cancellationToken);

    public Task<ServiceResult<IReadOnlyList<CategoryAttributeRequirementView>>> GetRequirementsAsync(Guid tenantId, Guid categoryId, CancellationToken cancellationToken) =>
        _taxonomy.GetRequirementsAsync(tenantId, categoryId, cancellationToken);

    public Task<ServiceResult<IReadOnlyList<AttributeRequirementCommand>>> ReplaceRequirementsAsync(Guid tenantId, Guid categoryId, long expectedVersion, IReadOnlyList<AttributeRequirementCommand> requirements, CancellationToken cancellationToken) =>
        _taxonomy.ReplaceRequirementsAsync(tenantId, categoryId, expectedVersion, requirements, cancellationToken);

    public Task<ServiceResult<BulkPublicationResult>> EnqueueBulkPublicationAsync(Guid tenantId, Guid userId, BulkPublicationCommand command, string idempotencyKey, string correlationId, CancellationToken cancellationToken) =>
        _publication.EnqueueBulkPublicationAsync(tenantId, userId, command, idempotencyKey, correlationId, cancellationToken);

    public Task<ServiceResult<Guid>> EnqueuePublicationAsync(Guid tenantId, Guid productId, Guid connectionId, string idempotencyKey, string correlationId, CancellationToken cancellationToken) =>
        _publication.EnqueuePublicationAsync(tenantId, productId, connectionId, idempotencyKey, correlationId, cancellationToken);

    public Task<ServiceResult<PublicationEnqueued>> EnqueuePublicationWithSkippedAsync(Guid tenantId, Guid productId, Guid connectionId, string idempotencyKey, string correlationId, CancellationToken cancellationToken) =>
        _publication.EnqueuePublicationWithSkippedAsync(tenantId, productId, connectionId, idempotencyKey, correlationId, cancellationToken);

    public Task<ServiceResult<ProductUpdateQueued>> EnqueueProductUpdateWithNoticesAsync(Guid tenantId, Guid productId, Guid connectionId, string idempotencyKey, string correlationId, CancellationToken cancellationToken,
        IReadOnlyCollection<string>? fields = null, Guid? sendGroupId = null) =>
        _publication.EnqueueProductUpdateWithNoticesAsync(tenantId, productId, connectionId, idempotencyKey, correlationId, cancellationToken, fields, sendGroupId);

    public Task<ServiceResult<Guid>> EnqueuePazaramaSaleStatusAsync(Guid tenantId, Guid connectionId, IReadOnlyList<string> barcodes, bool close, string idempotencyKey, string correlationId, CancellationToken cancellationToken) =>
        _publication.EnqueuePazaramaSaleStatusAsync(tenantId, connectionId, barcodes, close, idempotencyKey, correlationId, cancellationToken);

    public Task<ServiceResult<Guid>> RequestPublicationStatusRefreshAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken) =>
        _publication.RequestPublicationStatusRefreshAsync(tenantId, productId, connectionId, cancellationToken);

    public Task<ServiceResult<PublicationStatusView>> GetPublicationStatusAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken) =>
        _publication.GetPublicationStatusAsync(tenantId, productId, connectionId, cancellationToken);

    public Task<ServiceResult<ProductDeleteResult>> DeleteProductAsync(Guid tenantId, Guid id, long expectedVersion, CancellationToken cancellationToken, Guid? actorUserId = null, string? correlationId = null, bool mayDeleteLive = true) =>
        _deletes.DeleteProductAsync(tenantId, id, expectedVersion, cancellationToken, actorUserId, correlationId, mayDeleteLive);

    public Task<ServiceResult<ProductDeleteResult>> BulkDeleteProductsAsync(Guid tenantId, BulkProductDeleteCommand command, CancellationToken cancellationToken, Guid? actorUserId = null, string? correlationId = null, bool mayDeleteLive = true) =>
        _deletes.BulkDeleteProductsAsync(tenantId, command, cancellationToken, actorUserId, correlationId, mayDeleteLive);

    public Task<ServiceResult<ProductDeletePreview>> PreviewProductDeleteAsync(Guid tenantId, BulkProductDeleteCommand command, CancellationToken cancellationToken) =>
        _deletes.PreviewProductDeleteAsync(tenantId, command, cancellationToken);

    public Task<ServiceResult<ProductMarketplaceCodesView>> GetProductMarketplaceCodesAsync(Guid tenantId, Guid id, CancellationToken cancellationToken) =>
        _marketplaceCodes.GetProductMarketplaceCodesAsync(tenantId, id, cancellationToken);

    public Task<ServiceResult<ProductMarketplaceCodesView>> UpdateProductMarketplaceCodesAsync(Guid tenantId, Guid id, UpdateMarketplaceCodesCommand command, CancellationToken cancellationToken) =>
        _marketplaceCodes.UpdateProductMarketplaceCodesAsync(tenantId, id, command, cancellationToken);

    public Task<ServiceResult<BulkProductStatusResult>> BulkSetStatusAsync(Guid tenantId, BulkProductStatusCommand command, CancellationToken cancellationToken, Guid? actorUserId = null, string? correlationId = null) =>
        _bulkEdits.BulkSetStatusAsync(tenantId, command, cancellationToken, actorUserId, correlationId);

    public Task<ServiceResult<BulkProductFieldResult>> BulkSetFieldAsync(Guid tenantId, BulkProductFieldCommand command, CancellationToken cancellationToken, Guid? actorUserId = null, string? correlationId = null) =>
        _bulkEdits.BulkSetFieldAsync(tenantId, command, cancellationToken, actorUserId, correlationId);

    public Task<PageResult<ProductView>> ListProductsAsync(Guid tenantId, int limit, string? after, string? status, string? search, string? platform, string? stock, string? sort, CancellationToken cancellationToken) =>
        _productQueries.ListProductsAsync(tenantId, limit, after, status, search, platform, stock, sort, cancellationToken);

    public Task<ProductSummaryView> ProductSummaryAsync(Guid tenantId, CancellationToken cancellationToken) =>
        _productQueries.ProductSummaryAsync(tenantId, cancellationToken);

    public Task<ServiceResult<ProductView>> CreateProductAsync(Guid tenantId, CreateProductCommand command, CancellationToken cancellationToken, Guid? actorUserId = null, string? correlationId = null) =>
        _editorSaves.CreateProductAsync(tenantId, command, cancellationToken, actorUserId, correlationId);

    public Task<ServiceResult<ProductView>> GetProductAsync(Guid tenantId, Guid id, CancellationToken cancellationToken) =>
        _editorReads.GetProductAsync(tenantId, id, cancellationToken);

    public Task<ServiceResult<ProductView>> UpdateProductAsync(Guid tenantId, Guid id, long expectedVersion, UpdateProductCommand command,
        CancellationToken cancellationToken, Guid? actorUserId = null, string? correlationId = null, bool mayDeleteLive = true) =>
        _editorSaves.UpdateProductAsync(tenantId, id, expectedVersion, command, cancellationToken, actorUserId, correlationId, mayDeleteLive);

    public Task<ServiceResult<VariantDefaultPricesView>> UpdateVariantDefaultPricesAsync(Guid tenantId, Guid userId, Guid variantId, long expectedVersion,
        UpdateVariantDefaultPricesCommand command, string correlationId, CancellationToken cancellationToken) =>
        _editorSaves.UpdateVariantDefaultPricesAsync(tenantId, userId, variantId, expectedVersion, command, correlationId, cancellationToken);

    public Task<ServiceResult<ListingProfileView>> GetListingProfileAsync(Guid tenantId, Guid productId, Guid connectionId, CancellationToken cancellationToken) =>
        _editorReads.GetListingProfileAsync(tenantId, productId, connectionId, cancellationToken);

    public Task<ServiceResult<ListingProfileView>> UpsertListingProfileAsync(Guid tenantId, Guid productId, Guid connectionId, long? expectedVersion, UpsertListingProfileCommand command, CancellationToken cancellationToken) =>
        _editorSaves.UpsertListingProfileAsync(tenantId, productId, connectionId, expectedVersion, command, cancellationToken);
}
