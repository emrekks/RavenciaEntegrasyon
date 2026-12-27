using MarketplaceHub.Application;
using MarketplaceHub.Domain;
using Microsoft.EntityFrameworkCore;

namespace MarketplaceHub.Infrastructure.Persistence;

// The catalogue lookups the API answers without a card of its own (ARC-004): which codes the tenant's cards already hold,
// which card holds a model code, and the picture files behind the two product-picture addresses. Read only.
public sealed class CatalogLookupQueryService(AppDbContext db)
{
    // The stored file of a picture a marketplace may fetch, with the hash its entity tag comes from.
    public sealed record PublicMediaFile(Guid TenantId, string RelativePath, string MimeType, string Sha256);

    // Which of the codes another variant of the tenant holds as a stock code or a barcode; the editor's own variants are left out.
    public Task<List<VariantCodeAvailability.TakenVariantCode>> TakenVariantCodesAsync(Guid tenantId, IReadOnlyList<string> codes, Guid[] excludedVariantIds, CancellationToken cancellationToken) =>
        VariantCodeAvailability.FindAsync(db, db.ProductVariants.Where(variant => variant.TenantId == tenantId && !excludedVariantIds.Contains(variant.Id)), codes, codes, cancellationToken);

    // The card of the tenant that already holds a model code of the brand (none: a blank brand).
    public Task<ModelCodeUniquenessPolicy.Holder?> ModelCodeHolderAsync(Guid tenantId, Guid? brandId, string modelCode, CancellationToken cancellationToken) =>
        ModelCodeOwnership.FindAsync(db, tenantId, brandId, [modelCode], cancellationToken);

    // The tenant of the picture a public address names, null for an unknown one. The address carries no tenant, and whoever opens it may
    // be signed into another workspace: the picture is then read in a scope of its own tenant (FindPublicProductMediaAsync).
    public Task<Guid?> PublicProductMediaTenantAsync(Guid assetId, CancellationToken cancellationToken) =>
        db.FileAssets.AcrossTenants("FileAsset@CatalogLookupQueryService.PublicProductMediaTenantAsync").AsNoTracking()
            .Where(x => x.Id == assetId && x.Classification == "PRODUCT_MEDIA").Select(x => (Guid?)x.TenantId).SingleOrDefaultAsync(cancellationToken);

    // The public address (no sign-in): only an active picture of a card that is not archived and
    // that a marketplace was given (G11): its listing profile is LIVE, or it is linked to a marketplace listing.
    public Task<PublicMediaFile?> FindPublicProductMediaAsync(Guid tenantId, Guid assetId, CancellationToken cancellationToken) =>
        (from media in db.ProductMedia.AsNoTracking()
         join product in EffectiveCatalog.Products(db) on new { media.TenantId, media.ProductId } equals new { product.TenantId, ProductId = product.Id }
         join file in db.FileAssets.AsNoTracking() on new { media.TenantId, FileAssetId = media.FileAssetId } equals new { file.TenantId, FileAssetId = file.Id }
         where media.TenantId == tenantId && media.FileAssetId == assetId && media.Status == "ACTIVE" && product.Status != ProductStatus.Archived
             && file.Classification == "PRODUCT_MEDIA" && file.Status == "ACTIVE" && file.ArchivedAt == null
             // G11: only images a marketplace was given. This address goes out only in publication
             // payloads (ProductPublicationComposer and the platform composers), and the submit and
             // update requests set the product's listing profile LIVE in the same transaction as their
             // job, before the marketplace fetches anything; products linked to a marketplace listing
             // (published or imported) stay readable. A draft never submitted is not served.
             && (db.ChannelListingProfiles.Any(profile => profile.TenantId == media.TenantId && profile.ProductId == media.ProductId && profile.DesiredStatus == "LIVE")
                 || db.MarketplaceProductLinks.Any(link => link.TenantId == media.TenantId && link.ProductId == media.ProductId))
         select new PublicMediaFile(file.TenantId, file.RelativePath, file.MimeType, file.Sha256)).FirstOrDefaultAsync(cancellationToken);

    // The signed-in address: an active stored picture or linked-picture record of the tenant.
    public Task<FileAsset?> FindProductMediaAssetAsync(Guid tenantId, Guid assetId, CancellationToken cancellationToken) =>
        db.FileAssets.AsNoTracking().SingleOrDefaultAsync(
            x => x.TenantId == tenantId && x.Id == assetId && (x.Classification == "PRODUCT_MEDIA" || x.Classification == "PRODUCT_MEDIA_URL") && x.Status == "ACTIVE" && x.ArchivedAt == null,
            cancellationToken);
}
