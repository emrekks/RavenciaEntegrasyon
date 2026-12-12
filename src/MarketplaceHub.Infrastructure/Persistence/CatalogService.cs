using System.Data;
using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace MarketplaceHub.Infrastructure.Persistence;

// The catalog facade (ICatalogService). The taxonomy (CatalogTaxonomyService) and the product views (ProductViewBuilder) are
// their own classes, built once here over the same DbContext, cursor codec and clock; the product list, editor and publication
// code still live in the partial files.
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

    // Narrow rows for catalog-wide grouping and counting; never saved or shown as they are.
    private static readonly System.Linq.Expressions.Expression<Func<CatalogCard, CatalogCard>> ProductShape = x => new CatalogCard { Id = x.Id, TenantId = x.TenantId, Title = "", Description = "", BrandId = x.BrandId, Status = x.Status, CreatedAt = x.CreatedAt, UpdatedAt = x.UpdatedAt, Version = x.Version, DefaultSalePrice = x.DefaultSalePrice };

    // Ledger sources written by order and return flows; such a movement is stock history that a delete must keep.
    private static readonly string[] OrderMovementSourceTypes = ["ORDER_LINE", "RETURN_CLAIM"];

    private static readonly string[] PendingCatalogWriteJobTypes =
    [
        MarketplaceJobTypes.ProductCreate, MarketplaceJobTypes.ProductUpdate, MarketplaceJobTypes.ProductArchive, MarketplaceJobTypes.ProductApprovalReconcile,
        MarketplaceJobTypes.PriceInventorySync, MarketplaceJobTypes.StockProjectionDispatch
    ];

    // Only a job that will still run counts. Blocked is terminal (a refused publication or bulk price/stock
    // sync stays there for good), so counting it refused the delete forever; such jobs are left as they are.
    private static readonly JobStatus[] PendingJobStatuses = [JobStatus.Pending, JobStatus.Leased, JobStatus.RetryScheduled];

    // Product-scoped job types: the job is about one product (its id in the payload); a job only asks the marketplace
    // (the approval check) writes nothing there, so it may be stopped even while it runs.
    private static readonly string[] ReadOnlyProductJobTypes = [MarketplaceJobTypes.ProductApprovalReconcile];

    // Hepsiburada and Shopify address a variant by their own code (hbSku, variant id); the product editor shows
    // them for every variant of the colour family it edits.
    private static readonly string[] MarketplaceCodePlatforms = [PlatformCodes.Hepsiburada, PlatformCodes.Shopify];

    // Shopify's variant id as a number, from the id itself, its gid or an admin link ending in /variants/{id}.
    private static readonly System.Text.RegularExpressions.Regex ShopifyVariantId = new(@"^(?:gid://shopify/ProductVariant/|.*/variants/)?(\d{1,20})(?:[/?#].*)?$",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));

    internal static readonly string[] ProductFilterPlatformCodes = [PlatformCodes.Trendyol, PlatformCodes.Shopify, PlatformCodes.Hepsiburada, PlatformCodes.N11, PlatformCodes.Pazarama, PlatformCodes.PttAvm];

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

    private static ListingProfileView MapProfile(ChannelListingProfile value) => new(value.Id, value.ProductId, value.ConnectionId, value.TitleOverride, value.DescriptionOverride, value.ExternalCategoryId, value.ExternalBrandId, value.DeliveryTimeDays, value.Enabled, value.DesiredStatus, value.ActualStatus, value.Version);
}
